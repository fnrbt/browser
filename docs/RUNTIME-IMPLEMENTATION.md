# Runtime Implementation Guide

This document explains the core runtime system components: QuoteLang, TypedPtr, JsValue tagging, builtins, and intrinsics.

## Overview

The runtime compiles JavaScript to native x64 code through several stages:
```
JS Source → AST → HighLang IR → ANF → CPS → LowIR → x64 Machine Code
```

Low-level runtime operations (array allocation, promise handling, etc.) are written in **QuoteLang** - F# quotations that compile through the same IR pipeline to native code.

## JsValue: 3-Bit Tagged Values

All JavaScript values are represented as 64-bit integers with 3-bit type tags in the low bits:

```
Tag   Binary  Meaning
─────────────────────────────────
000   0b000   Heap pointer (8-byte aligned)
001   0b001   Smi (small integer, upper 61 bits hold int29)
010   0b010   null
011   0b011   undefined
100   0b100   false
101   0b101   true
110   0b110   reserved
111   0b111   reserved
```

**Key files:**
- `js/Value/Tagged.fs` - Tag constants and operations

**Smi encoding:** Small integers fit in upper 61 bits: `(value << 3) | 0b001`

**Heap pointers:** No tag bits needed since heap is 8-byte aligned (low 3 bits always 0).

## QuoteLang: Embedded DSL for Runtime Code

QuoteLang uses F# quotations (`<@ ... @>`) to write runtime functions. The quotation compiler recognizes special marker functions and compiles them to IR operations.

**Key files:**
- `compiler/QuoteLang/QuoteLang.fs` - Marker functions
- `compiler/QuoteLang/Compile.fs` - Quotation compiler

### Marker Functions

These functions have dummy F# implementations but are recognized by the compiler:

```fsharp
// Memory access
allocPtr()           // Read allocation pointer
allocPtrSet(addr)    // Set allocation pointer, returns old value
load32i(addr)        // Load 32-bit value from address
load64i(addr)        // Load 64-bit value from address
store32i(addr, val)  // Store 32-bit value
store64i(addr, val)  // Store 64-bit value

// Memory barrier (for lock-free structures)
memBarrier()         // Emits mfence instruction
```

### Example Builtin

```fsharp
define "__promise_create" <@ fun (unitVar0: int64) ->
    let baseAddr = allocPtr()
    allocPtrSet (baseAddr + PromiseSize) |> ignore
    let p: Ptr<PromiseHeader> = ptr baseAddr
    (p .*-> fun h -> h.State) *<- StatePending
    (p .*-> fun h -> h.Value) *<- 0
    (p .*-> fun h -> h.Continuation) *<- 0L
    baseAddr
@>
```

## TypedPtr: Type-Safe Memory Access

TypedPtr provides compile-time type safety for pointer operations. The phantom type tracks what the pointer points to, enabling field access by name.

**Key file:** `compiler/QuoteLang/TypedPtr.fs`

### Core Types

```fsharp
type Ptr<'T> = Ptr of int64    // Typed pointer
type Arr<'T> = Arr of int64 * int64  // Base + length
```

### Operators

```fsharp
p .*-> (fun x -> x.Field)   // Get field pointer
arr .@. idx                  // Get element pointer
p *<- value                  // Store through pointer
deref p                      // Load through pointer
```

### Struct Definitions

TypedPtr uses F# structs with explicit layout to define heap structures:

```fsharp
[<Struct; StructLayout(LayoutKind.Sequential, Pack=4)>]
type JsArrayHeader =
    val mutable Tag: int32
    val mutable Length: int32

[<Struct; StructLayout(LayoutKind.Sequential, Pack=4)>]
type JsArrayElem =
    val mutable Value: int32  // Compressed pointer
```

The compiler resolves field offsets at compile time using reflection.

## Builtins vs Intrinsics

**This is a critical distinction:**

### Builtins (compile once, call by address)

- **What:** Functions compiled once during initialization
- **How called:** `call [address]` - indirect call to fixed address
- **When to use:** Any runtime function (array ops, promise ops, etc.)
- **Location:** `js/Runtime/BuiltinRegistry.fs`

```fsharp
// Registered during initialize()
define "__arr_push" <@ fun (arr: int64) (value: int64) ->
    let hdr = JsArray.header arr
    let oldLen = int64 (JsArray.length hdr)
    let elemPtr = JsArray.elemsN hdr (oldLen + 1L) .@. oldLen
    (elemPtr .*-> fun e -> e.Value) *<- int32 value
    JsArray.setLength hdr (int32 (oldLen + 1L))
    value
@>
```

### Intrinsics (inline IR templates)

- **What:** IR snippets that get inlined at every call site
- **How called:** Directly substituted into caller's IR
- **When to use:** Only for things that MUST be inlined (mfence, maybe smi checks)
- **Why so restricted:** Inlining bloats code. Most "fast" operations should be builtins.

**Currently only truly necessary intrinsic:**
```fsharp
memBarrier()  // Emits mfence - cannot be a call
```

### Why Builtins are Preferred

1. **Code size:** Builtin bodies exist once; calls are just `call addr`
2. **Instruction cache:** Less code = better cache utilization
3. **Maintenance:** Change builtin once, all callers updated
4. **Function inlining** is the compiler's job, not ours

### Common Mistake

"This operation is used frequently, let's make it an intrinsic for speed!"

**Wrong.** Frequent use means MORE call sites means MORE code bloat from inlining. Make it a builtin. Modern CPUs predict indirect calls extremely well.

## Compilation Pipeline

### Builtins are compiled at startup:

```
QuoteLang quotation
    ↓ compileTypedQuotation
HighLang.Expr
    ↓ ANF transformation
ANF.Expr
    ↓ CPS conversion
CPS.Expr
    ↓ Linearity analysis
Linear.Expr
    ↓ Lower to LowIR
LowIR.Expr
    ↓ Code generation
x64 bytes
    ↓ JIT write
Executable memory address
```

### User code calls builtins:

```fsharp
// In JsToIR, array.push(x) becomes:
HL.Call("__arr_push", [arrayExpr; valueExpr])

// In LowCodeGen, this becomes:
call [builtin_address]
```

## Current Builtins

**Promise operations:**
- `__promise_create` - Allocate new promise
- `__promise_get_state` - Get promise state
- `__promise_get_value` - Get resolved value
- `__promise_set_continuation` - Set then callback
- `__promise_get_continuation` - Get then callback

**Array operations:**
- `__small_arr_alloc` - Allocate array with length
- `__arr_shape` - Get array tag (small vs large)
- `__arr_len` - Get array length
- `__arr_alloc` - Allocate array
- `__arr_get` - Get element by index
- `__arr_set` - Set element by index
- `__small_arr_set_len` - Set array length
- `__arr_push` - Push element, return new length
- `__arr_pop` - Pop element, return it

**Equality:**
- `__strict_eq` - Reference equality (=== for primitives)

## Adding a New Builtin

1. Add definition in `BuiltinRegistry.initialize()`:
```fsharp
define "__my_builtin" <@ fun (arg1: int64) (arg2: int64) ->
    // Implementation using QuoteLang markers
    let result = ...
    result
@>
```

2. Use in JS-to-IR translation (`JsToIR.fs`):
```fsharp
| MyOperation(a, b) ->
    HL.Call("__my_builtin", [compileExpr a; compileExpr b])
```

## Heap Layout

**Array (small, tag=0):**
```
[tag:4][length:4][elem0:4][elem1:4]...
```

**Object:**
```
[shapeId:4][slot0:4][slot1:4]...
```

**String:**
```
[tag:4][length:4][char0:1][char1:1]...
```

Elements/slots store **compressed pointers** (32-bit) with sign extension on load.

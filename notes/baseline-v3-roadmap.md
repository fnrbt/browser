# Baseline V3 Roadmap

## Goal

Build a clean AST-direct baseline JIT that does minimal analysis, relies on shared runtime
objects/environments/ICs for dynamic behavior, and does not depend on the old HL/CPS path or
runtime-exec bring-up scaffolding.

The old baseline implementation reference tree has been removed from the
product repository. Baseline work should target the supported V4 path.

## Non-goals

- No continuation of source-shape batch recognizers as the main strategy.
- No runtime-exec resurrection.
- No hidden fallback back into HL/CPS for baseline-v3 entry points.

## Architectural Rules

1. Input is parsed JS AST from `Js.Lang.Ast`.
2. Baseline-v3 compiles directly from AST; no HL/CPS dependency.
3. Dynamic behavior lives in runtime helpers and ICs, not compiler pattern matching.
4. Fast paths must be generic:
   - locals
   - globals
   - named get/set
   - computed get/set
   - plain call
   - method call
   - construct
5. Hard cases go through shared slow paths:
   - proxies
   - accessors
   - megamorphic property access
   - reflective operations
   - exotic coercions
6. Hidden engine state must use non-observable mechanisms already established in shared runtime.

## Runtime Model

Baseline-v3 should operate over the existing shared runtime substrate:

- tagged values
- heap objects
- shapes / hidden classes
- function table
- runtime context
- shared builtin registry

It should not invent a second semantic universe.

## Locked V3 Decisions

These are the current working decisions for v3. They should be treated as the default
architecture unless benchmarking or semantics force a change.

### Environments

- Use flat closure environments, matching the optimizing path's runtime model.
- Baseline analysis should stay cheap:
  - lexical binding resolution
  - free-variable collection
  - captured+mutable classification
- No general escape analysis in baseline.
- Captured mutable bindings use boxes/cells.
- Captured immutable bindings may be stored by value in the flat env.
- Chained environment objects are reserved for hard semantic cases such as `with` and
  direct `eval`, not the ordinary baseline path.

### Call ABI

Use one fixed JS call frame shape:

- `[RBP+16]` = `thisArg`
- `[RBP+24]` = `argc`
- `[RBP+32]` = flat env pointer / closure env
- `[RBP+40]` = first user arg

Top-level script entry should still pass the script `thisArg` explicitly. Normal
functions push a fresh lexical `this`. Arrow functions inherit lexical `this`.

### Optimizing GC Safepoints

For the optimizing JIT, use precise stack-root metadata as the primary GC contract.

- Shared heap/value format remains the same across baseline-v3 and optimizing tiers.
- The hard part is live activation state, not JS value translation.
- At GC-capable safepoints, all live JS values must have rooted stack homes.
- Native-only intermediates must not be reported as GC roots.
- Stack maps are authoritative for:
  - rooted stack slots
  - fixed frame state
- Do not require precise register-root maps as the first implementation step.
- Instead, spill any live JS-valued registers to rooted stack slots before the safepoint.

Why this is the default:

- simpler collector/compiler contract
- easier OSR and async handoff story
- easier deopt/live-state reconstruction
- lower correctness risk while the optimizing allocator and OSR protocol are still moving

Planned sequencing:

1. precise stack maps only
2. safepoint-time spilling of live JS registers into rooted stack slots
3. optional later addition of precise JS register-root maps where it is worth the complexity

### Inline Caches

Baseline-v3 should rely on ICs rather than source-pattern matching.

Planned tier-1 IC categories:

- named get
- named set
- element get
- element set
- call
- construct

Each site should be:

- one inline fast path for the common monomorphic case
- one shared native slow path

### Slow-path Boundary

The ordinary v3 path should remain simple. These cases may go through explicit slow
paths or delayed implementation without contaminating the common path:

- direct `eval`
- `with`
- proxies
- accessors
- reflective property operations
- megamorphic property access
- uncommon module/host semantics

## Milestones

### M0. Scaffold

- Add `js/Compile/BaselineJIT3.fs`
- Add compile-time flag / entry-point branch in `Compile.fs`
- Keep old baseline files out of the active path
- Tree may remain unrunnable during this phase

### M1. Minimal AST pipeline

Implement a tiny end-to-end compiler for:

- literals
- `this`
- variable reads / writes
- `var` / `let` / `const`
- block statements
- expression statements
- return
- simple function declarations / expressions

Output:

- machine code via the existing assembler/backend infrastructure
- direct script entry and direct function entry

Validation:

- tiny local probes only

### M2. Scope and environments

Implement:

- function-local slots
- block-local slots
- hoisted `var`
- closure capture slots
- minimal environment / capture representation

Validation:

- closure probes
- hoist / shadowing probes

### M3. Property access core

Implement generic baseline fast paths and slow paths for:

- named get
- named set
- computed get
- computed set
- delete

Required runtime hooks:

- named get slow path
- named set slow path
- computed get slow path
- computed set slow path

Required ICs:

- monomorphic named get/set ICs first
- computed access may start slow-only if needed

Validation:

- plain object probes
- shape transition probes
- accessor / setter probes

### M4. Calls and construction

Implement:

- plain calls
- method calls with correct `this`
- `new`
- constructor return selection

Required ICs:

- call IC
- method-call IC
- construct IC

Validation:

- function/method probes
- constructor probes
- `RegExp` / `Array` / simple custom ctor probes

### M5. Control flow

Implement:

- `if`
- `while`
- `do/while`
- `for`
- `break` / `continue`
- labels

Validation:

- loop probes
- nested label probes

### M6. Exceptions

Implement:

- `throw`
- `try/catch`
- `try/finally`
- `try/catch/finally`

Validation:

- targeted exception probes

### M7. Objects, arrays, literals

Implement direct AST lowering for:

- object literals
- array literals
- spreads only when explicitly supported
- function install patterns through ordinary lowering, not source-pattern batching

Validation:

- literal probes
- object/array semantics probes

### M8. Startup-focused IC/runtime tightening

Once semantics are in place, optimize the generic baseline path by improving:

- property metadata caching
- IC fast paths
- temp/scratch slot reuse
- frame layout
- runtime helper ABI costs

This phase should replace the need for source-pattern batching.

### M9. Bring-up ladder

Use this order:

1. tiny AST probes
2. reduced compat fixtures
3. YouTube reduced player
4. next compat rungs
5. full watch page

## Immediate Next Steps

1. Wire `BaselineJIT3.fs` into `js/Js.fsproj`
2. Add a disabled compile entry branch in `Compile.fs`
3. Define baseline-v3 compiler state and script-entry skeleton
4. Implement M1 literal / local / return subset
5. Add focused probes before attempting YouTube

# Project Layout

## Current State (files migrated, compiling)

The files are migrated and building. The engine/ files are currently flat.
The js/Dom/ files are WIP (excluded from build - reference non-existent modules).

## Proposed Final Layout

```
browser/
├── lib/                          # Reusable standalone libraries
│   ├── BinStruct/               # Poke-inspired bidirectional binary codec
│   │   ├── Codec.fs
│   │   ├── TypedCodec.fs
│   │   └── BinStruct.fsproj
│   │
│   └── Asm/                     # x86-64 assembler and JIT infrastructure
│       ├── X64Codec.fs          # Instruction encoding
│       ├── Backend.fs           # Backend abstraction
│       ├── BackendInterface.fs
│       ├── StructuredAsm.fs     # Structured assembly representation
│       ├── StructuredV2.fs
│       ├── Jit.fs               # JIT compilation
│       ├── Memory.fs            # Executable memory allocation
│       ├── BinaryWriter.fs
│       ├── Encoding.fs
│       └── Asm.fsproj
│
├── engine/                       # Browser layout engine
│   ├── Dom/
│   │   ├── MutableDom.fs        # Mutable DOM with dirty tracking
│   │   └── Query.fs             # Element selectors/queries
│   │
│   ├── Parse/
│   │   ├── HtmlParser.fs
│   │   └── CssParser.fs
│   │
│   ├── Style/
│   │   ├── Style.fs
│   │   ├── Units.fs             # px, em, rem, vw resolution
│   │   └── Cascade.fs           # CSS cascade, specificity, inheritance
│   │
│   ├── Layout/
│   │   ├── BoxModel.fs
│   │   ├── TextLayout.fs
│   │   ├── IncrementalLayout.fs # Cached layout by NodeId
│   │   └── DamageTracker.fs     # Diff tracking for repaint
│   │
│   ├── Render/
│   │   ├── DrawOp.fs            # Backend-agnostic draw operations
│   │   ├── Paint.fs
│   │   ├── Transition.fs        # CSS animations
│   │   ├── Svg.fs
│   │   └── SvgPath.fs
│   │
│   ├── Backend/
│   │   ├── SkiaBackend.fs       # Native (SkiaSharp → PNG)
│   │   └── CanvasBackend.fs     # Web (HTML5 Canvas)
│   │
│   ├── Interactive.fs           # Event handling
│   ├── BrowserApp.fs            # Fable/web entry
│   ├── Program.fs               # .NET/native entry
│   └── Engine.fsproj
│
├── js/                           # JavaScript runtime and compiler
│   ├── Lang/
│   │   ├── Ast.fs
│   │   ├── Lexer.fs
│   │   └── Parser.fs
│   │
│   ├── Value/
│   │   ├── JsTypes.fs
│   │   └── Tagged.fs
│   │
│   ├── Object/
│   │   ├── Shape.fs
│   │   └── JsObject.fs
│   │
│   ├── IR/
│   │   ├── Types.fs
│   │   ├── HighLang.fs
│   │   ├── LowIR.fs
│   │   ├── LinearCps.fs
│   │   ├── LinearCodeGen.fs
│   │   ├── LowCodeGen.fs
│   │   ├── StructLayout.fs
│   │   ├── TypedPtr.fs
│   │   ├── QuoteLang.fs
│   │   ├── NamedFunctions.fs
│   │   └── QuotationCompiler.fs
│   │
│   ├── Compile/
│   │   ├── JsToIR.fs
│   │   ├── RuntimeFunctions.fs
│   │   └── Compile.fs
│   │
│   ├── Runtime/
│   │   ├── Heap.fs
│   │   ├── Gc.fs
│   │   ├── Builtins.fs
│   │   ├── Globals.fs
│   │   ├── Intrinsics.fs
│   │   ├── TypedRuntime.fs
│   │   └── Context.fs
│   │
│   ├── IC/
│   │   └── PropertyIC.fs        # Inline caches
│   │
│   ├── Dom/
│   │   ├── DomBuiltins.fs
│   │   ├── DomIntrinsics.fs
│   │   └── SharedMemory.fs
│   │
│   ├── prelude.js
│   └── Js.fsproj
│
├── wasm/                         # WebAssembly codec
│   ├── WasmCodec.Core.fs
│   ├── WasmCodec.Extended.fs
│   ├── WasmCodec.SIMD.fs
│   ├── WasmCodec.Atomic.fs
│   ├── WasmCodec.fs
│   └── Wasm.fsproj
│
├── wasm-engine/                  # WASM → IR → native compiler
│   ├── WasmParser.fs
│   ├── WasmAst.fs
│   ├── WasmGen.fs
│   ├── WasmToIR.fs
│   ├── Compile.fs
│   └── WasmEngine.fsproj
│
├── tests/                        # Test HTML files
│   └── *.html
│
├── docs/                         # Architecture documentation
│   └── *.md
│
└── Browser.sln                   # Solution file
```

## Key Design Decisions

1. **lib/** - Standalone reusable libraries with no dependencies on other project code
   - `BinStruct` - Generic binary codec, can be used anywhere
   - `Asm` - x64 assembler, shared by js/ and wasm-engine/

2. **engine/** - The HTML/CSS layout engine, organized by pipeline stage
   - Dom → Parse → Style → Layout → Render → Backend

3. **js/** - JavaScript runtime, organized by domain
   - Lang (parsing) → IR (compilation) → Runtime (execution)

4. **wasm/** and **wasm-engine/** - Kept separate
   - wasm/ is just the codec (read/write WASM binary format)
   - wasm-engine/ is the compiler (WASM → IR → native)

## Project References

```
BinStruct.fsproj  (standalone)
     ↑
Asm.fsproj        (references BinStruct)
     ↑
   ┌─┴──────┐
   │        │
Js.fsproj  WasmEngine.fsproj
   │
   ↓
Engine.fsproj     (references Js for DOM integration)
```

## Current Status

**Building:**
- lib/BinStruct - Standalone binary codec
- lib/Asm - x64 assembler/JIT (depends on BinStruct)
- wasm/ - WASM binary codec (depends on BinStruct)
- js/ - JavaScript runtime (depends on Asm) - *Dom/ excluded*
- wasm-engine/ - WASM compiler (depends on Wasm, Js)
- engine/ - Browser layout engine (depends on WasmEngine, Js)

**TODO:**
- [ ] Reorganize engine/ files into subdirectories (Dom/, Parse/, Style/, etc.)
- [ ] Fix js/Dom/ files (need MemoryIntrinsics, ImperativeToLinearCps modules)
- [ ] Rename namespaces from `Js.*` to project-specific names for lib/ components

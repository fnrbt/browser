# Project Layout

```
browser/
├── lib/
│   └── BinStruct/               # Poke-inspired bidirectional binary codec
│
├── compiler/                     # HighLang → machine code
│   ├── Asm/                     # x86-64 assembler and JIT
│   │   ├── X64Codec.fs          # Instruction encoding
│   │   ├── Backend.fs           # Code emission
│   │   ├── Jit.fs               # JIT compilation
│   │   └── Memory.fs            # Executable memory
│   │
│   ├── IR/                      # Intermediate representations
│   │   ├── Types.fs             # Width types, basic IR types
│   │   ├── HighLang.fs          # Expression-oriented high-level IR
│   │   ├── LowIR.fs             # Low-level IR (closer to machine)
│   │   ├── LinearCps.fs         # CPS transformation
│   │   ├── StructLayout.fs      # Struct memory layout
│   │   └── TypedPtr.fs          # Typed pointer abstraction
│   │
│   ├── CodeGen/                 # Code generation
│   │   ├── LinearCodeGen.fs     # LinearCps → machine code
│   │   └── LowCodeGen.fs        # LowIR → machine code
│   │
│   ├── QuoteLang.fs             # F# quotations → HighLang
│   ├── QuotationCompiler.fs     # Quotation compilation pipeline
│   └── Compiler.fsproj
│
├── js/                           # JavaScript → HighLang
│   ├── Lang/                    # JS parsing
│   │   ├── Ast.fs
│   │   ├── Lexer.fs
│   │   └── Parser.fs
│   │
│   ├── Value/                   # JS value representation
│   ├── Object/                  # JS object model
│   ├── Runtime/                 # JS runtime (heap, GC, builtins)
│   ├── IC/                      # Inline caches
│   │
│   ├── Compile/
│   │   ├── QuoteLang.fs         # JS-specific quotation intrinsics
│   │   ├── JsToIR.fs            # JS AST → HighLang
│   │   └── Compile.fs           # Orchestration
│   │
│   └── Js.fsproj
│
├── wasm/                         # WebAssembly → HighLang
│   ├── WasmCodec.*.fs           # WASM binary codec
│   ├── WasmAst.fs               # WASM AST
│   ├── WasmParser.fs            # Binary → AST
│   ├── WasmToIR.fs              # WASM → HighLang
│   ├── WasmGen.fs               # Code generation helpers
│   ├── Compile.fs               # Orchestration
│   └── Wasm.fsproj
│
├── engine/                       # Browser layout engine
│   ├── Dom, MutableDom          # DOM representation
│   ├── HtmlParser, CssParser    # Parsing
│   ├── Cascade, Style, Units    # CSS cascade and styling
│   ├── BoxModel, Layout         # Layout algorithms
│   ├── DrawOp, Paint            # Rendering abstraction
│   ├── SkiaBackend              # Native (SkiaSharp)
│   ├── CanvasBackend            # Web (HTML5 Canvas)
│   └── Engine.fsproj
│
├── tests/                        # Test HTML files
├── docs/                         # Architecture documentation
└── Browser.slnx
```

## Compilation Flow

```
                    ┌─────────────┐
                    │  HighLang   │  ← Shared IR
                    └──────┬──────┘
                           │
        ┌──────────────────┼──────────────────┐
        │                  │                  │
        ▼                  ▼                  ▼
   ┌─────────┐       ┌───────────┐      ┌──────────┐
   │   js/   │       │  wasm/    │      │ compiler/│
   │ JsToIR  │       │ WasmToIR  │      │ QuoteLang│
   └────┬────┘       └─────┬─────┘      └────┬─────┘
        │                  │                 │
        ▼                  ▼                 ▼
   ┌─────────┐       ┌───────────┐      ┌──────────┐
   │ JS AST  │       │ WASM AST  │      │F# Quotat.│
   └────┬────┘       └─────┬─────┘      └──────────┘
        │                  │
        ▼                  ▼
   ┌─────────┐       ┌───────────┐
   │ JS text │       │ WASM bytes│
   └─────────┘       └───────────┘
```

## Project References

```
BinStruct      (standalone lib)
    ↑
compiler/Asm   (→ BinStruct)
    ↑
Compiler       (→ Asm)
    ↑
  ┌─┴───┐
  │     │
 Js    Wasm   (→ Compiler)
  │     │
  └──┬──┘
     ↓
  Engine      (→ Js, Wasm)
```

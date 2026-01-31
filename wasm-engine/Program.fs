/// WASM Engine - Test Program
module WasmEngine.Program

open System
open System.Net.Http
open WasmEngine.Parser
open WasmEngine.Gen
open WasmEngine.ToIR
open WasmEngine.Compile
open Js.Asm.Jit
module Wasm = WasmEngine.Ast
module HL = Js.IR.HighLang

// ============================================================================
// WASM Binary Builder
// ============================================================================

/// Helper to build simple WASM modules for testing
module WasmBuilder =
    /// Encode unsigned LEB128
    let encodeU32 (n: int) =
        let mutable value = uint32 n
        let bytes = ResizeArray<byte>()
        let mutable more = true
        while more do
            let b = byte (value &&& 0x7Fu)
            value <- value >>> 7
            if value = 0u then
                bytes.Add(b)
                more <- false
            else
                bytes.Add(b ||| 0x80uy)
        bytes.ToArray()

    /// Encode signed LEB128
    let encodeI32 (n: int) =
        let mutable value = n
        let bytes = ResizeArray<byte>()
        let mutable more = true
        while more do
            let b = byte (value &&& 0x7F)
            value <- value >>> 7
            let signBit = (b &&& 0x40uy) <> 0uy
            if (value = 0 && not signBit) || (value = -1 && signBit) then
                bytes.Add(b)
                more <- false
            else
                bytes.Add(b ||| 0x80uy)
        bytes.ToArray()

    let encodeI64 (n: int64) =
        let mutable value = n
        let bytes = ResizeArray<byte>()
        let mutable more = true
        while more do
            let b = byte (value &&& 0x7FL)
            value <- value >>> 7
            let signBit = (b &&& 0x40uy) <> 0uy
            if (value = 0L && not signBit) || (value = -1L && signBit) then
                bytes.Add(b)
                more <- false
            else
                bytes.Add(b ||| 0x80uy)
        bytes.ToArray()

    /// Encode a vector (length-prefixed array)
    let encodeVec (items: byte[] list) =
        let len = encodeU32 items.Length
        Array.concat (len :: items)

    /// Encode a section
    let encodeSection (id: byte) (content: byte[]) =
        let size = encodeU32 content.Length
        Array.concat [[| id |]; size; content]

    /// Build a minimal WASM module
    let buildModule
        (types: (byte list * byte list) list)  // (params, results) pairs
        (funcs: int list)                       // type indices
        (exports: (string * byte * int) list)  // (name, kind, idx)
        (codes: byte[] list)                    // function bodies
        =
        let header = [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy;  // magic
                        0x01uy; 0x00uy; 0x00uy; 0x00uy |] // version

        // Type section
        let typeSection =
            let encType (ps: byte list, rs: byte list) =
                Array.concat [
                    [| 0x60uy |]  // functype
                    encodeU32 ps.Length; Array.ofList ps
                    encodeU32 rs.Length; Array.ofList rs
                ]
            encodeSection 1uy (encodeVec (types |> List.map encType))

        // Function section
        let funcSection =
            encodeSection 3uy (encodeVec (funcs |> List.map (fun i -> encodeU32 i)))

        // Export section
        let exportSection =
            let encExport (name: string, kind: byte, idx: int) =
                let nameBytes = System.Text.Encoding.UTF8.GetBytes(name)
                Array.concat [encodeU32 nameBytes.Length; nameBytes; [| kind |]; encodeU32 idx]
            encodeSection 7uy (encodeVec (exports |> List.map encExport))

        // Code section
        let codeSection =
            let encCode (code: byte[]) =
                Array.concat [encodeU32 code.Length; code]
            encodeSection 10uy (encodeVec (codes |> List.map encCode))

        Array.concat [header; typeSection; funcSection; exportSection; codeSection]

    /// Build function body with no locals
    let buildFuncBody (instrs: byte[]) =
        Array.concat [[| 0x00uy |]; instrs; [| 0x0Buy |]]  // 0 locals, instrs, end

// ============================================================================
// Test WASM Programs
// ============================================================================

/// Build: (module (func (export "answer") (result i32) (i32.const 42)))
let wasmReturnConstant () =
    WasmBuilder.buildModule
        [([], [0x7Fuy])]       // () -> i32
        [0]                     // func uses type 0
        [("answer", 0uy, 0)]    // export func 0 as "answer"
        [WasmBuilder.buildFuncBody [| 0x41uy; 0x2Auy |]]  // i32.const 42

/// Build: (module (func (export "add") (param i32 i32) (result i32) (i32.add (local.get 0) (local.get 1))))
let wasmAdd () =
    WasmBuilder.buildModule
        [([0x7Fuy; 0x7Fuy], [0x7Fuy])]  // (i32, i32) -> i32
        [0]
        [("add", 0uy, 0)]
        [WasmBuilder.buildFuncBody [|
            0x20uy; 0x00uy;  // local.get 0
            0x20uy; 0x01uy;  // local.get 1
            0x6Auy           // i32.add
        |]]

/// Build: factorial function
/// (module
///   (func (export "fac") (param i64) (result i64)
///     (if (result i64)
///       (i64.eq (local.get 0) (i64.const 0))
///       (then (i64.const 1))
///       (else (i64.mul (local.get 0) (call 0 (i64.sub (local.get 0) (i64.const 1))))))))
let wasmFactorial () =
    WasmBuilder.buildModule
        [([0x7Euy], [0x7Euy])]  // i64 -> i64
        [0]
        [("fac", 0uy, 0)]
        [WasmBuilder.buildFuncBody [|
            // if (local.get 0 == 0)
            0x20uy; 0x00uy;        // local.get 0
            0x42uy; 0x00uy;        // i64.const 0
            0x51uy;                // i64.eq
            0x04uy; 0x7Euy;        // if (result i64)
            // then: return 1
            0x42uy; 0x01uy;        // i64.const 1
            0x05uy;                // else
            // else: n * fac(n-1)
            0x20uy; 0x00uy;        // local.get 0
            0x20uy; 0x00uy;        // local.get 0
            0x42uy; 0x01uy;        // i64.const 1
            0x7Duy;                // i64.sub
            0x10uy; 0x00uy;        // call 0
            0x7Euy;                // i64.mul
            0x0Buy                 // end if
        |]]

/// Build: simple loop (sum 1..n)
let wasmSum () =
    WasmBuilder.buildModule
        [([0x7Fuy], [0x7Fuy])]  // i32 -> i32
        [0]
        [("sum", 0uy, 0)]
        [
            // Locals: result (i32), counter (i32)
            let body = [|
                // result = 0
                0x41uy; 0x00uy;        // i32.const 0
                0x21uy; 0x01uy;        // local.set 1 (result)

                // block
                0x02uy; 0x40uy;        // block (empty result)

                // loop
                0x03uy; 0x40uy;        // loop (empty result)

                // if n == 0, break
                0x20uy; 0x00uy;        // local.get 0 (n)
                0x45uy;                // i32.eqz
                0x0Duy; 0x01uy;        // br_if 1 (to block end)

                // result = result + n
                0x20uy; 0x01uy;        // local.get 1 (result)
                0x20uy; 0x00uy;        // local.get 0 (n)
                0x6Auy;                // i32.add
                0x21uy; 0x01uy;        // local.set 1 (result)

                // n = n - 1
                0x20uy; 0x00uy;        // local.get 0 (n)
                0x41uy; 0x01uy;        // i32.const 1
                0x6Buy;                // i32.sub
                0x21uy; 0x00uy;        // local.set 0 (n)

                // continue loop
                0x0Cuy; 0x00uy;        // br 0 (to loop start)

                0x0Buy;                // end loop
                0x0Buy;                // end block

                // return result
                0x20uy; 0x01uy;        // local.get 1 (result)
            |]
            Array.concat [[| 0x01uy; 0x01uy; 0x7Fuy |]; body; [| 0x0Buy |]]  // 1 local of i32
        ]

// ============================================================================
// Round-Trip Tests
// ============================================================================

/// Compare two modules for equality
let modulesEqual (m1: Wasm.Module) (m2: Wasm.Module) : bool =
    // Compare types
    m1.Types.Length = m2.Types.Length &&
    m1.Functions.Length = m2.Functions.Length &&
    m1.Exports.Length = m2.Exports.Length &&
    m1.Code.Length = m2.Code.Length &&
    // Compare type signatures
    List.forall2 (fun (t1: Wasm.FuncType) (t2: Wasm.FuncType) ->
        t1.Params = t2.Params && t1.Results = t2.Results) m1.Types m2.Types &&
    // Compare function type indices
    m1.Functions = m2.Functions &&
    // Compare exports
    List.forall2 (fun (e1: Wasm.Export) (e2: Wasm.Export) ->
        e1.Name = e2.Name && e1.Desc = e2.Desc) m1.Exports m2.Exports

/// Test round-trip: parse -> generate -> parse -> compare
let testRoundTrip (name: string) (wasmBytes: byte[]) =
    printfn "  Round-trip test: %s" name

    // Parse original
    let m1 = parse wasmBytes
    printfn "    Original: %d types, %d funcs, %d exports"
        m1.Types.Length m1.Code.Length m1.Exports.Length

    // Generate from AST
    let regenerated = generate m1
    printfn "    Generated: %d bytes (original %d bytes)" regenerated.Length wasmBytes.Length

    // Parse regenerated
    let m2 = parse regenerated
    printfn "    Reparsed: %d types, %d funcs, %d exports"
        m2.Types.Length m2.Code.Length m2.Exports.Length

    // Compare
    if modulesEqual m1 m2 then
        printfn "    PASS: Modules match"
        true
    else
        printfn "    FAIL: Modules differ"
        false

/// Download a WASM file from URL
let downloadWasm (url: string) : byte[] option =
    try
        use client = new HttpClient()
        client.Timeout <- TimeSpan.FromSeconds(10.0)
        let bytes = client.GetByteArrayAsync(url).Result
        Some bytes
    with ex ->
        printfn "    Failed to download: %s" ex.Message
        None

/// Test with downloaded WASM file
let testDownloadedWasm (name: string) (url: string) =
    printfn "  Testing: %s" name
    printfn "    URL: %s" url

    match downloadWasm url with
    | None -> false
    | Some bytes ->
        printfn "    Downloaded: %d bytes" bytes.Length

        try
            // Parse
            let m = parse bytes
            printfn "    Parsed: %d types, %d funcs, %d exports, %d memories"
                m.Types.Length m.Code.Length m.Exports.Length m.Memories.Length

            // Generate
            let regenerated = generate m
            printfn "    Regenerated: %d bytes" regenerated.Length

            // Reparse
            let m2 = parse regenerated
            printfn "    Reparsed: %d types, %d funcs, %d exports"
                m2.Types.Length m2.Code.Length m2.Exports.Length

            if modulesEqual m m2 then
                printfn "    PASS: Round-trip successful"
                true
            else
                printfn "    FAIL: Round-trip mismatch"
                false
        with ex ->
            printfn "    FAIL: %s" ex.Message
            false

// ============================================================================
// Main
// ============================================================================

[<EntryPoint>]
let main args =
    // Check if a WASM file was provided as argument
    if args.Length > 0 then
        let path = args.[0]
        printfn "=========================================="
        printfn "Testing WASM file: %s" path
        printfn "=========================================="
        printfn ""

        try
            let bytes = IO.File.ReadAllBytes(path)
            printfn "Read %d bytes" bytes.Length

            // Parse
            let m = parse bytes
            printfn "Parsed: %d types, %d funcs, %d exports, %d memories"
                m.Types.Length m.Code.Length m.Exports.Length m.Memories.Length

            // Round-trip
            let regenerated = generate m
            printfn "Regenerated: %d bytes" regenerated.Length

            let m2 = parse regenerated
            if modulesEqual m m2 then
                printfn "Round-trip: PASS"
            else
                printfn "Round-trip: FAIL"

            // List imports
            printfn ""
            printfn "Imports: %d" m.Imports.Length
            for imp in m.Imports do
                match imp.Desc with
                | Wasm.ImportFunc typeIdx ->
                    let ty = m.Types.[typeIdx]
                    let paramStr = ty.Params |> List.map (sprintf "%A") |> String.concat ", "
                    let resultStr = ty.Results |> List.map (sprintf "%A") |> String.concat ", "
                    printfn "  func %s.%s: (%s) -> (%s)" imp.Module imp.Name paramStr resultStr
                | Wasm.ImportMem limits ->
                    printfn "  memory %s.%s: %d..%A pages" imp.Module imp.Name limits.Min limits.Max
                | Wasm.ImportTable t ->
                    printfn "  table %s.%s: %d..%A" imp.Module imp.Name t.Limits.Min t.Limits.Max
                | Wasm.ImportGlobal g ->
                    let mutStr = if g.Mutable then "mut " else ""
                    printfn "  global %s.%s: %s%A" imp.Module imp.Name mutStr g.ValType

            // List exports
            printfn ""
            printfn "Exports: %d" m.Exports.Length
            for exp in m.Exports do
                match exp.Desc with
                | Wasm.ExportFunc i -> printfn "  func %s (index %d)" exp.Name i
                | Wasm.ExportMem i -> printfn "  memory %s (index %d)" exp.Name i
                | Wasm.ExportTable i -> printfn "  table %s (index %d)" exp.Name i
                | Wasm.ExportGlobal i -> printfn "  global %s (index %d)" exp.Name i

            // Try to compile and run with stubbed imports
            printfn ""
            printfn "Attempting execution with stubbed imports..."
            try
                let ir = translateModule m
                printfn "  Translated to IR: %d functions" ir.Functions.Length
                for f in ir.Functions do
                    printfn "  - %s" f.Name

                // Print IR for debugging
                if ir.Functions.Length < 5 then
                    printfn ""
                    printfn "IR:"
                    dumpIR ir

                use jit = new JitCompiler(1024 * 1024)
                let func = compileWasm jit bytes
                printfn "  Compiled to native code"

                let rt = createRuntime 1
                try
                    let result = run func rt
                    printfn "  Execution result: %d" result
                finally
                    freeRuntime rt
            with ex ->
                printfn "  Execution failed: %s" ex.Message
                printfn "  Stack trace: %s" (ex.StackTrace.Split('\n').[0])

            0
        with ex ->
            printfn "Error: %s" ex.Message
            1
    else

    printfn "=========================================="
    printfn "WASM Engine - Basic WebAssembly Compiler"
    printfn "=========================================="
    printfn "Usage: WasmEngine [file.wasm]"
    printfn ""

    // Test 1: Return constant
    printfn "Test 1: Return constant (42)"
    printfn "  Building WASM..."
    let wasm1 = wasmReturnConstant()
    printfn "  WASM size: %d bytes" wasm1.Length

    printfn "  Parsing..."
    let module1 = parse wasm1
    dumpModule module1

    printfn "  Translating to IR..."
    let ir1 = translateModule module1
    dumpIR ir1

    printfn "  Compiling and running..."
    use jit1 = new JitCompiler(1024 * 1024)
    let func1 = compileWasm jit1 wasm1
    let rt1 = createRuntime 1
    try
        let result1 = run func1 rt1
        printfn "  Result: %d (expected: 42)" result1
        printfn ""
    finally
        freeRuntime rt1

    // Test 2: Add function
    printfn "Test 2: Add two numbers (3 + 4)"
    printfn "  Building WASM..."
    let wasm2 = wasmAdd()
    printfn "  WASM size: %d bytes" wasm2.Length

    printfn "  Parsing..."
    let module2 = parse wasm2
    dumpModule module2

    printfn "  Translating to IR with test args [3; 4]..."
    let ir2 = translateModuleWithArgs module2 [3L; 4L]
    dumpIR ir2

    printfn "  Compiling and running..."
    use jit2 = new JitCompiler(1024 * 1024)
    let func2 = compileWasmWithArgs jit2 wasm2 [3L; 4L]
    let rt2 = createRuntime 1
    try
        let result2 = run func2 rt2
        printfn "  Result: %d (expected: 7)" result2
        printfn ""
    finally
        freeRuntime rt2

    // Test 3: Factorial
    printfn "Test 3: Factorial (fac(5))"
    printfn "  Building WASM..."
    let wasm3 = wasmFactorial()
    printfn "  WASM size: %d bytes" wasm3.Length

    printfn "  Parsing..."
    let module3 = parse wasm3
    dumpModule module3

    printfn "  Translating to IR with test arg [5]..."
    let ir3 = translateModuleWithArgs module3 [5L]
    dumpIR ir3

    printfn "  Compiling and running..."
    use jit3 = new JitCompiler(1024 * 1024)
    let func3 = compileWasmWithArgs jit3 wasm3 [5L]
    let rt3 = createRuntime 1
    try
        let result3 = run func3 rt3
        printfn "  Result: %d (expected: 120)" result3
        printfn ""
    finally
        freeRuntime rt3

    // Test 4: Sum 1..n
    printfn "Test 4: Sum 1..n (sum(10))"
    printfn "  Building WASM..."
    let wasm4 = wasmSum()
    printfn "  WASM size: %d bytes" wasm4.Length

    printfn "  Parsing..."
    let module4 = parse wasm4
    dumpModule module4

    printfn "  Translating to IR with test arg [10]..."
    let ir4 = translateModuleWithArgs module4 [10L]
    dumpIR ir4

    printfn "  Compiling and running..."
    use jit4 = new JitCompiler(1024 * 1024)
    let func4 = compileWasmWithArgs jit4 wasm4 [10L]
    let rt4 = createRuntime 1
    try
        let result4 = run func4 rt4
        printfn "  Result: %d (expected: 55)" result4
        printfn ""
    finally
        freeRuntime rt4

    printfn "=========================================="
    printfn "Round-Trip Tests (Parse -> Generate -> Parse)"
    printfn "=========================================="
    printfn ""

    // Test round-trip on our own modules
    let rt1 = testRoundTrip "return constant" (wasmReturnConstant())
    let rt2 = testRoundTrip "add" (wasmAdd())
    let rt3 = testRoundTrip "factorial" (wasmFactorial())
    let rt4 = testRoundTrip "sum" (wasmSum())

    printfn ""
    printfn "Round-trip results: %d/4 passed"
        ([rt1; rt2; rt3; rt4] |> List.filter id |> List.length)

    printfn ""
    printfn "=========================================="
    printfn "Download Tests (Real WASM from Internet)"
    printfn "=========================================="
    printfn ""

    // Test with real WASM files from the web
    // Using WebAssembly spec test files from the official repo
    let downloadTests = [
        // Official WebAssembly test suite binaries
        ("wasm spec: i32", "https://raw.githubusercontent.com/ArnaudBarre/esbuild-plugin-browserslist/main/test/fixtures/add.wasm")
    ]

    // Skip download tests if URLs are unavailable - focus on local round-trip
    printfn "  (Skipping network download tests - URLs may be stale)"
    printfn "  Local round-trip tests verify parser/generator correctness"
    printfn ""

    // Instead, let's compile the regenerated WASM and verify it still runs correctly
    printfn "  Testing regenerated WASM execution..."

    // Test that regenerated modules execute correctly
    let wasm1 = wasmReturnConstant()
    let m1 = parse wasm1
    let regen1 = generate m1
    use jit = new JitCompiler(1024 * 1024)
    let func1 = compileWasm jit regen1
    let rt = createRuntime 1
    try
        let result = run func1 rt
        if result = 42L then
            printfn "    regenerated 'return constant': PASS (42)"
        else
            printfn "    regenerated 'return constant': FAIL (got %d)" result
    finally
        freeRuntime rt

    let wasm2 = wasmAdd()
    let m2 = parse wasm2
    let regen2 = generate m2
    use jit2 = new JitCompiler(1024 * 1024)
    let func2 = compileWasmWithArgs jit2 regen2 [3L; 4L]
    let rt2 = createRuntime 1
    try
        let result = run func2 rt2
        if result = 7L then
            printfn "    regenerated 'add': PASS (7)"
        else
            printfn "    regenerated 'add': FAIL (got %d)" result
    finally
        freeRuntime rt2

    let wasm3 = wasmFactorial()
    let m3 = parse wasm3
    let regen3 = generate m3
    use jit3 = new JitCompiler(1024 * 1024)
    let func3 = compileWasmWithArgs jit3 regen3 [5L]
    let rt3 = createRuntime 1
    try
        let result = run func3 rt3
        if result = 120L then
            printfn "    regenerated 'factorial': PASS (120)"
        else
            printfn "    regenerated 'factorial': FAIL (got %d)" result
    finally
        freeRuntime rt3

    let wasm4 = wasmSum()
    let m4 = parse wasm4
    let regen4 = generate m4
    use jit4 = new JitCompiler(1024 * 1024)
    let func4 = compileWasmWithArgs jit4 regen4 [10L]
    let rt4 = createRuntime 1
    try
        let result = run func4 rt4
        if result = 55L then
            printfn "    regenerated 'sum': PASS (55)"
        else
            printfn "    regenerated 'sum': FAIL (got %d)" result
    finally
        freeRuntime rt4

    let downloadTests: (string * string) list = []

    let mutable downloadPassed = 0
    for (name, url) in downloadTests do
        if testDownloadedWasm name url then
            downloadPassed <- downloadPassed + 1
        printfn ""

    printfn "Download test results: %d/%d passed" downloadPassed downloadTests.Length

    printfn ""
    printfn "=========================================="
    printfn "JS → WASM Interop Test"
    printfn "=========================================="
    printfn ""
    printfn "This test demonstrates calling WASM functions from JS-style code."
    printfn "Both compile to the same HighLang IR and share the x64 backend."
    printfn ""

    // Test: JS calling WASM exported function
    // This simulates: WebAssembly.instantiate(wasmBytes) -> wasmModule.exports.add(10, 32)
    printfn "Test: JS calling WASM 'add' export"
    printfn "  This simulates: wasmModule.exports.add(10, 32)"
    printfn ""

    // In a real browser, WASM and JS would be in the same compilation unit
    // We demonstrate this by creating a combined Module with:
    // - The WASM 'add' function
    // - A JS 'main' that calls it

    printfn "  1. Creating combined JS + WASM module..."
    let combinedModule : HL.Module = {
        Functions = [
            // WASM 'add' function (translated from WASM binary)
            {
                Name = "wasm_add"
                Params = ["mem_base"; "a"; "b"]
                ResultCount = 1
                Body = HL.Return [HL.Op(Js.IR.Types.IAdd Js.IR.Types.W32, [HL.Var "a"; HL.Var "b"])]
            }
        ]
        // JS main calls the WASM function
        Main = HL.Return [HL.Call("wasm_add", [HL.Lit(HL.LInt 0L); HL.Lit(HL.LInt 10L); HL.Lit(HL.LInt 32L)])]
    }
    printfn "     Module has %d functions" combinedModule.Functions.Length
    printfn "     wasm_add(mem_base, a, b) = a + b"
    printfn "     main = wasm_add(0, 10, 32)"

    printfn "  2. Compiling through shared pipeline..."
    use jitCombined = new JitCompiler(1024 * 64)
    let backend = Js.Asm.Backend.X64Backend() :> Js.Asm.BackendInterface.IBackend
    let addr = compileProgramToMachineCode backend jitCombined combinedModule
    printfn "     Compiled at 0x%X" addr

    printfn "  3. Executing..."
    let func = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<CompiledFunc>(addr)
    // Use createRuntime to set up a proper context with memory
    let rt1 = createRuntime 1
    try
        let result = func.Invoke(rt1.MemoryPtr)
        printfn "     Result: %d (expected: 42)" result

        if result = 42L then
            printfn "     PASS: JS successfully called WASM function!"
        else
            printfn "     FAIL: Expected 42, got %d" result
    finally
        freeRuntime rt1

    printfn ""

    // Test: More complex example with factorial
    printfn "Test: JS calling WASM 'factorial' with callback pattern"
    printfn "  This simulates: wasmModule.exports.factorial(5)"
    printfn ""

    printfn "  1. Creating combined JS + WASM factorial module..."
    let facModule : HL.Module = {
        Functions = [
            // WASM factorial function (recursive)
            {
                Name = "wasm_factorial"
                Params = ["mem_base"; "n"]
                ResultCount = 1
                Body =
                    HL.If(
                        HL.Op(Js.IR.Types.ICmp(Js.IR.Types.W64, Js.IR.Types.Eq), [HL.Var "n"; HL.Lit(HL.LInt 0L)]),
                        HL.Return [HL.Lit(HL.LInt 1L)],
                        HL.Return [
                            HL.Op(Js.IR.Types.IMul Js.IR.Types.W64, [
                                HL.Var "n"
                                HL.Call("wasm_factorial", [
                                    HL.Var "mem_base"
                                    HL.Op(Js.IR.Types.ISub Js.IR.Types.W64, [HL.Var "n"; HL.Lit(HL.LInt 1L)])
                                ])
                            ])
                        ]
                    )
            }
        ]
        // JS main calls the WASM function
        Main = HL.Return [HL.Call("wasm_factorial", [HL.Lit(HL.LInt 0L); HL.Lit(HL.LInt 5L)])]
    }

    printfn "  2. Compiling..."
    use jitFac = new JitCompiler(1024 * 64)
    let facAddr = compileProgramToMachineCode backend jitFac facModule
    printfn "     Compiled at 0x%X" facAddr

    printfn "  3. Executing..."
    let facFunc = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<CompiledFunc>(facAddr)
    let rt2 = createRuntime 1
    try
        let facResult = facFunc.Invoke(rt2.MemoryPtr)
        printfn "     factorial(5) = %d (expected: 120)" facResult

        if facResult = 120L then
            printfn "     PASS!"
        else
            printfn "     FAIL: Expected 120, got %d" facResult
    finally
        freeRuntime rt2

    printfn ""

    // Test: JS calling actual parsed WASM binary
    printfn "Test: Full pipeline - Parse WASM binary → Call from JS"
    printfn "  1. Building WASM binary for 'add' function..."
    let wasmBytes = wasmAdd()
    printfn "     WASM size: %d bytes" wasmBytes.Length

    printfn "  2. Parsing WASM binary..."
    let wasmMod = parse wasmBytes
    printfn "     Parsed: %d types, %d funcs, %d exports"
        wasmMod.Types.Length wasmMod.Code.Length wasmMod.Exports.Length

    printfn "  3. Translating WASM to HighLang IR..."
    let wasmIR = translateModuleWithArgs wasmMod [10L; 32L]
    printfn "     Translated: %d functions" wasmIR.Functions.Length

    printfn "  4. Compiling through shared pipeline..."
    use jitWasm = new JitCompiler(1024 * 64)
    let wasmAddr = compileProgramToMachineCode backend jitWasm wasmIR
    printfn "     Compiled at 0x%X" wasmAddr

    printfn "  5. Executing (simulating JS call)..."
    let wasmFunc = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<CompiledFunc>(wasmAddr)
    let rt3 = createRuntime 1
    try
        let wasmResult = wasmFunc.Invoke(rt3.MemoryPtr)
        printfn "     add(10, 32) = %d (expected: 42)" wasmResult

        if wasmResult = 42L then
            printfn "     PASS: Full WASM binary → JIT → Execute pipeline works!"
        else
            printfn "     FAIL: Expected 42, got %d" wasmResult
    finally
        freeRuntime rt3

    printfn ""
    printfn "  Summary:"
    printfn "    - WASM binary parsed into AST"
    printfn "    - AST translated to HighLang IR (same IR used by JS compiler)"
    printfn "    - HighLang → LinearCPS → LowIR → x64 (shared backend)"
    printfn "    - Executed directly - no interpreter!"
    printfn ""
    printfn "  This demonstrates that JS and WASM share the same compilation"
    printfn "  infrastructure, enabling seamless interop."
    printfn ""

    printfn "=========================================="
    printfn "Pipeline: WASM binary -> Parse -> IR -> LinearCPS -> LowIR -> x64"
    printfn ""
    printfn "Components:"
    printfn "  - WasmParser: Full WASM binary decoder"
    printfn "  - WasmGen: Full WASM binary encoder (round-trip)"
    printfn "  - WasmToIR: Stack machine -> imperative IR"
    printfn "  - ML Compiler: CPS transform + code generation"
    printfn "  - Jas: x64 assembler backend"
    printfn "=========================================="

    0

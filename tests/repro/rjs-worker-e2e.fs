module RjsWorkerE2E

open System
open System.Runtime.InteropServices

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then
        passed <- passed + 1
        printfn "PASS: %s" name
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let runEntry (entry: nativeint) : int64 =
    let func = Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(entry)
    let raw = Js.Compile.Compile.runWithHeapNamed "rjs-worker-e2e" func
    let ex = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ExceptionValue)
    if ex <> 0L then
        Js.Runtime.Context.writeCtx64 (int Js.Runtime.Context.ContextOffsets.ExceptionValue) 0L
        failwithf "Uncaught JS exception value: 0x%X" ex
    raw

let decodeSmiOrF64 (v: int64) : float =
    let jv = Js.Value.Tagged.JsValue.FromBits(int32 v)
    if jv.IsSmi then float (jv.ToSmi())
    elif jv.IsDouble then jv.AsDouble
    else Double.NaN

let decodeString (v: int64) : string =
    let jv = Js.Value.Tagged.JsValue.FromBits(int32 v)
    if jv.IsString then
        Js.Runtime.Heap.get().ReadString(jv.ToPointer())
    else
        sprintf "<non-string 0x%X>" v

[<EntryPoint>]
let main _ =
    // 0. Env flag gating
    Environment.SetEnvironmentVariable("RBT_USE_RJS_WORKER", null)
    check "isEnabled false when unset" (not (App.RjsWorkerClient.isEnabled()))
    Environment.SetEnvironmentVariable("RBT_USE_RJS_WORKER", "1")
    check "isEnabled true when RBT_USE_RJS_WORKER=1" (App.RjsWorkerClient.isEnabled())

    // Initialize real JS runtime & JIT executable slab (loads snapshot if present in app/bin/Debug/net10.0)
    Environment.CurrentDirectory <- "/home/dave/Dev/browser/app/bin/Debug/net10.0"
    let jit = Js.Program.ensureJitInitialized()

    try
        // 1. Classic script: function + object literal + loop (first compile -> ResetCachesSent=true)
        let src1 =
            "function add(a, b) { return a + b; }\n" +
            "var o = { x: 20, y: 22 };\n" +
            "var sum = 0;\n" +
            "for (var i = 0; i < 4; i++) { sum = add(sum, o.x + o.y); }\n" +
            "sum;\n"
        let entry1 = App.RjsWorkerClient.compilePageScript jit src1
        let stats1 = App.RjsWorkerClient.lastCompileStats().Value
        printfn "[1] code=%dB rodata=%dB perm=%dB funcs=%d syms=%d ics=%d shapes=%d props=%d relocs=%d reset=%b entry=0x%X"
            stats1.CodeBytes stats1.RoDataBytes stats1.PermBytes stats1.FuncSlots stats1.NameSymbols stats1.IcSlots stats1.Shapes stats1.ShapeProps stats1.Relocs stats1.ResetCachesSent stats1.EntryVa
        check "compile1 reset=true" stats1.ResetCachesSent
        check "compile1 code>0" (stats1.CodeBytes > 0)
        check "compile1 rodata>0" (stats1.RoDataBytes > 0)
        check "compile1 perm>0" (stats1.PermBytes > 0)
        check "compile1 funcs>0" (stats1.FuncSlots > 0)
        check "compile1 shapes>0" (stats1.Shapes > 0)
        check "compile1 ics>0" (stats1.IcSlots > 0)
        check "compile1 syms>0" (stats1.NameSymbols > 0)
        check "compile1 relocs>0" (stats1.Relocs > 0)
        check "compile1 entry in jit" (jit.ContainsExecAddress(int64 entry1))
        let res1 = runEntry entry1
        check (sprintf "exec1 sum === 168 (got %A)" (decodeSmiOrF64 res1)) (decodeSmiOrF64 res1 = 168.0)

        // 2. Second compile reusing persistent --loop worker (ResetCachesSent=false)
        //    Reuses global `add` and object `o` from compile 1!
        let src2 = "add(o.x, o.y) + sum;\n"
        let entry2 = App.RjsWorkerClient.compilePageScript jit src2
        let stats2 = App.RjsWorkerClient.lastCompileStats().Value
        printfn "[2] code=%dB rodata=%dB perm=%dB funcs=%d syms=%d ics=%d shapes=%d relocs=%d reset=%b entry=0x%X"
            stats2.CodeBytes stats2.RoDataBytes stats2.PermBytes stats2.FuncSlots stats2.NameSymbols stats2.IcSlots stats2.Shapes stats2.Relocs stats2.ResetCachesSent stats2.EntryVa
        check "compile2 reset=false (persistent loop)" (not stats2.ResetCachesSent)
        check "compile2 entry > compile1 entry" (stats2.EntryVa > stats1.EntryVa)
        let res2 = runEntry entry2
        check (sprintf "exec2 add(o.x,o.y)+sum === 210 (got %A)" (decodeSmiOrF64 res2)) (decodeSmiOrF64 res2 = 210.0)

        // 3. Function.prototype.toString() reads 16B FuncTable.meta + UTF-16 RoDataBytes
        let src3 = "add.toString();\n"
        let entry3 = App.RjsWorkerClient.compilePageScript jit src3
        let res3 = runEntry entry3
        let fnStr = decodeString res3
        printfn "[3] add.toString() = %A" fnStr
        check "exec3 add.toString() contains function body" (fnStr.Contains("return a + b"))

        // 4. Multi-block overflow shape (> 30 properties)
        let bigObjProps = [ for i in 0 .. 34 -> sprintf "p%d: %d" i i ] |> String.concat ", "
        let src4 = sprintf "var big = { %s }; big.p0 + big.p34;\n" bigObjProps
        let entry4 = App.RjsWorkerClient.compilePageScript jit src4
        let stats4 = App.RjsWorkerClient.lastCompileStats().Value
        printfn "[4] big-shape code=%dB shapes=%d props=%d" stats4.CodeBytes stats4.Shapes stats4.ShapeProps
        let res4 = runEntry entry4
        check (sprintf "exec4 big.p0+big.p34 === 34 (got %A)" (decodeSmiOrF64 res4)) (decodeSmiOrF64 res4 = 34.0)

        // 5. ResetCaches flag when client cache state resets
        App.RjsWorkerClient.resetCacheState()
        let entry5 = App.RjsWorkerClient.compilePageScript jit "var z = 7; z * 6;\n"
        let stats5 = App.RjsWorkerClient.lastCompileStats().Value
        check "compile5 reset=true after resetCacheState" stats5.ResetCachesSent
        let res5 = runEntry entry5
        check (sprintf "exec5 z*6 === 42 (got %A)" (decodeSmiOrF64 res5)) (decodeSmiOrF64 res5 = 42.0)

        // 6. ES module graph compile & execute
        let modInputs : App.RjsWorkerClient.ModuleInput[] = [|
            { Url = "https://example.test/math.js"
              BaseUrl = "https://example.test/"
              Source = "export function mulAdd(a, b, c) { return a * b + c; }\n" }
            { Url = "https://example.test/entry.js"
              BaseUrl = "https://example.test/"
              Source = "import { mulAdd } from './math.js';\nexport const answer = mulAdd(6, 6, 6);\nglobalThis.__rjs_esm_answer = answer;\n" }
        |]
        let edges : App.RjsWorkerClient.ModuleEdgeInput[] = [|
            { ImporterIdx = 1; TargetIdx = 0; Specifier = "./math.js" }
        |]
        let entry6 = App.RjsWorkerClient.compileModuleGraph jit false modInputs edges 1
        let stats6 = App.RjsWorkerClient.lastCompileStats().Value
        printfn "[6] esm code=%dB rodata=%dB perm=%dB funcs=%d shapes=%d ics=%d relocs=%d"
            stats6.CodeBytes stats6.RoDataBytes stats6.PermBytes stats6.FuncSlots stats6.Shapes stats6.IcSlots stats6.Relocs
        let res6 = runEntry entry6
        let jv6 = Js.Value.Tagged.JsValue.FromBits(int32 res6)
        check "exec6 esm returned object" jv6.IsObject
        let entry6Read = App.RjsWorkerClient.compilePageScript jit "globalThis.__rjs_esm_answer;\n"
        let ansRaw = runEntry entry6Read
        printfn "[6] esm answer raw=0x%X val=%A" ansRaw (decodeSmiOrF64 ansRaw)
        check (sprintf "exec6 esm answer === 42 (got %A)" (decodeSmiOrF64 ansRaw)) (decodeSmiOrF64 ansRaw = 42.0)
    finally
        App.RjsWorkerClient.shutdown()

    printfn "=== rjs-worker-e2e: %d passed, %d failed ===" passed failed
    if failed > 0 then 1 else 0

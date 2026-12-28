module RjsWorkerE2E

open System
open System.Runtime.InteropServices
open App.RjsSharedHost
open Platform.RjsAbi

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
    Environment.SetEnvironmentVariable("RBT_USE_RJS_WORKER", "0")
    check "worker can be disabled" (not (isEnabled()))
    Environment.SetEnvironmentVariable("RBT_USE_RJS_WORKER", "1")
    check "worker can be enabled" (isEnabled())

    // Initialize real JS runtime & JIT executable slab (loads snapshot if present in app/bin/Debug/net10.0)
    let jit = Js.Program.ensureJitInitialized()

    try
        // 1. Classic script: function + object literal + loop (first compile -> ResetCachesSent=true)
        let src1 =
            "function add(a, b) { return a + b; }\n" +
            "var o = { x: 20, y: 22 };\n" +
            "var sum = 0;\n" +
            "for (var i = 0; i < 4; i++) { sum = add(sum, o.x + o.y); }\n" +
            "sum;\n"
        let session = withPageSession id
        check "first request resets caches" session.FirstCompile
        let entry1 = compilePageSource src1
        check "code installed" (session.CodeVaCursor > session.Seed.CodeVaCursor)
        check "source installed" (session.DataVaCursor > session.Seed.DataVaCursor)
        check "permanent constants installed" (session.PermFreeCursor > session.Seed.PermFreeCursor)
        check "function slots installed" (session.NextFuncIdx > session.Seed.NextFuncIdx)
        check "shapes installed" (session.NextShapeCounter > session.Seed.NextShapeCounter)
        check "IC slots installed" (session.NextIcSlotIndex > session.Seed.NextIcSlotIndex)
        check "names installed" (session.NextSymbolId > session.Seed.NextSymbolId)
        check "compile1 entry in jit" (jit.ContainsExecAddress(int64 entry1))
        let res1 = runEntry entry1
        check (sprintf "exec1 sum === 168 (got %A)" (decodeSmiOrF64 res1)) (decodeSmiOrF64 res1 = 168.0)

        // 2. Second compile reusing persistent --loop worker (ResetCachesSent=false)
        //    Reuses global `add` and object `o` from compile 1!
        let src2 = "add(o.x, o.y) + sum;\n"
        let entry2 = compilePageSource src2
        check "same session" (withPageSession (fun s -> obj.ReferenceEquals(s, session) && not s.FirstCompile))
        check "compile2 entry > compile1 entry" (entry2 > entry1)
        let res2 = runEntry entry2
        check (sprintf "exec2 add(o.x,o.y)+sum === 210 (got %A)" (decodeSmiOrF64 res2)) (decodeSmiOrF64 res2 = 210.0)

        // 3. Function.prototype.toString() reads 16B FuncTable.meta + UTF-16 RoDataBytes
        let src3 = "add.toString();\n"
        let entry3 = compilePageSource src3
        let res3 = runEntry entry3
        let fnStr = decodeString res3
        printfn "[3] add.toString() = %A" fnStr
        check "exec3 add.toString() contains function body" (fnStr.Contains("return a + b"))

        // 4. Multi-block overflow shape
        let bigObjProps = [ for i in 0 .. 60 -> sprintf "p%d: %d" i i ] |> String.concat ", "
        let src4 = sprintf "var big = { %s }; big.p0 + big.p60;\n" bigObjProps
        let entry4 = compilePageSource src4
        let res4 = runEntry entry4
        check (sprintf "exec4 big.p0+big.p60 === 60 (got %A)" (decodeSmiOrF64 res4)) (decodeSmiOrF64 res4 = 60.0)

        // 5. A navigation starts from the runtime image, not the previous page's seed.
        Js.Program.newWorldFromRuntimeImage ()
        check "new world resets caches" (withPageSession (fun s -> not (obj.ReferenceEquals(s, session)) && s.FirstCompile))
        let entry5 = compilePageSource "var z = 7; typeof add === 'undefined' ? z * 6 : -1;\n"
        let res5 = runEntry entry5
        check (sprintf "exec5 z*6 === 42 (got %A)" (decodeSmiOrF64 res5)) (decodeSmiOrF64 res5 = 42.0)

        // 6. ES module graph compile & execute
        let source name (text: string) : RjsModuleEntry =
            let url = "https://example.test/" + name
            { Url = url; BaseUrl = url; SourceUtf8 = Text.Encoding.UTF8.GetBytes text
              SourceId = 0; ShmSourceOffset = 0; ShmSourceLength = 0 }
        let modInputs = [|
            source "math.js" "export function mulAdd(a, b, c) { return a * b + c; }\n"
            source "entry.js" "import { mulAdd } from './math.js';\nexport const answer = mulAdd(6, 6, 6);\nglobalThis.__rjs_esm_answer = answer;\n"
        |]
        let edges = [| { ImporterIdx = 1; TargetIdx = 0; Specifier = "./math.js" } |]
        let entry6 = compilePageModules false modInputs edges 1
        let res6 = runEntry entry6
        let jv6 = Js.Value.Tagged.JsValue.FromBits(int32 res6)
        check "exec6 esm returned object" jv6.IsObject
        let entry6Read = compilePageSource "globalThis.__rjs_esm_answer;\n"
        let ansRaw = runEntry entry6Read
        printfn "[6] esm answer raw=0x%X val=%A" ansRaw (decodeSmiOrF64 ansRaw)
        check (sprintf "exec6 esm answer === 42 (got %A)" (decodeSmiOrF64 ansRaw)) (decodeSmiOrF64 ansRaw = 42.0)
    finally
        App.RjsWorkerClient.shutdown()

    printfn "=== rjs-worker-e2e: %d passed, %d failed ===" passed failed
    if failed > 0 then 1 else 0

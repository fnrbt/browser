/// Regression tests for the JS runtime (heap, arrays, prototypes, etc.)
/// These run actual JS code through the JIT and check results.
module App.Sim.JsRuntimeTests

module Id = Js.IR.Ident
module Linearity = Js.IR.Linearity

type TestResult = { Name: string; Passed: bool; Message: string }

let mutable private results: TestResult list = []

let private test (name: string) (code: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let result = Js.Program.run code
        let resultStr = Js.Runtime.LegacyManagedRuntime.valueToString result
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testPageScript (name: string) (code: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let result = Js.Program.runPageScript code
        let resultStr = Js.Runtime.LegacyManagedRuntime.valueToString result
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testStrictBaselineV4 (name: string) (code: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_MANAGED_BOUNDARY_STRICT"
           "JS_BASELINE_V4"
           "JS_BASELINE_USE_JSIR"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED"
           "JS_BASELINE_V3" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_USE_JSIR", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V3", null)
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            let result = Js.Program.run code
            let resultStr = Js.Runtime.LegacyManagedRuntime.valueToString result
            if resultStr = expected then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
                printfn "FAIL: expected %s, got %s" expected resultStr
        with ex ->
            results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
            printfn "ERROR: %s" ex.Message
    finally
        for (key, value) in saved do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()

let private testStrictBaselineV4GlobalAfterRun (name: string) (code: string) (globalName: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_MANAGED_BOUNDARY_STRICT"
           "JS_BASELINE_V4"
           "JS_BASELINE_USE_JSIR"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED"
           "JS_BASELINE_V3" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_USE_JSIR", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V3", null)
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            Js.Program.run code |> ignore
            let result = Js.Runtime.LegacyManagedRuntime.getGlobalProperty globalName
            let resultStr = Js.Runtime.LegacyManagedRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 result))
            if resultStr = expected then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
                printfn "FAIL: expected %s, got %s" expected resultStr
        with ex ->
            results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
            printfn "ERROR: %s" ex.Message
    finally
        for (key, value) in saved do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()


let private testGlobalAfterRun (name: string) (code: string) (globalName: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.Program.run code |> ignore
        let result = Js.Runtime.LegacyManagedRuntime.getGlobalProperty globalName
        let resultStr = Js.Runtime.LegacyManagedRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 result))
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testGlobalAfterPageScript (name: string) (code: string) (globalName: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.Program.runPageScript code |> ignore
        let result = Js.Runtime.LegacyManagedRuntime.getGlobalProperty globalName
        let resultStr = Js.Runtime.LegacyManagedRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 result))
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testNativeObjectAfterPageScript (name: string) (code: string) (globalName: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.Program.ensureJitInitialized() |> ignore
        Js.Compile.BridgeClass.syncHeapFromContext()
        let ptr = Js.Runtime.Heap.get().AllocObject(8)
        Js.Compile.BridgeClass.syncAllocPtr()
        let objBits = int64 (int32 (int64 ptr - int64 Js.Value.Tagged.heapBase))
        Js.Runtime.LegacyManagedRuntime.setNamedPropertySafe objBits "pre" (int64 (Js.Value.Tagged.mkSmi 11))
        Js.Runtime.LegacyManagedRuntime.setGlobalPropertySafe globalName objBits
        Js.Program.runPageScript code |> ignore
        let result = Js.Runtime.LegacyManagedRuntime.getGlobalProperty "__native_shape_result"
        let resultStr = Js.Runtime.LegacyManagedRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 result))
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testHighOffsetAfterMinorGc () =
    let name = "high-offset heap refs work after minor GC"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.Program.ensureJitInitialized() |> ignore
        if int64 (Js.Runtime.Heap.get().FromSpaceBase() - Js.Value.Tagged.heapBase) >= 0x20000000L then
            Js.Compile.Compile.forceMinorGcForTesting() |> ignore
        Js.Program.runPageScript """
            globalThis.__highObj = {
                x: 41,
                m: function(a) { return this.x + a; }
            };
            Object.defineProperty(globalThis.__highObj, 'z', {
                get: function() { return this.x + 1; },
                set: function(v) { this.x = v; }
            });
            globalThis.__highFn = function(a, b) { return a + b + globalThis.__highObj.x; };
        """ |> ignore
        Js.Compile.Compile.forceMinorGcForTesting() |> ignore
        let objBits = Js.Runtime.LegacyManagedRuntime.getGlobalProperty "__highObj" |> Js.Runtime.LegacyManagedRuntime.normalizeForwardedHeapValue
        let fnBits = Js.Runtime.LegacyManagedRuntime.getGlobalProperty "__highFn" |> Js.Runtime.LegacyManagedRuntime.normalizeForwardedHeapValue
        let crossedOldGuard = objBits >= 0x20000000L || fnBits >= 0x20000000L
        Js.Program.runPageScript """
            globalThis.__highObj.z = 50;
            globalThis.__highResult = String(globalThis.__highObj.z) + '|' +
                String(globalThis.__highObj.m(2)) + '|' +
                String(globalThis.__highFn.apply(null, [3, 4]));
        """ |> ignore
        let resultBits = Js.Runtime.LegacyManagedRuntime.getGlobalProperty "__highResult"
        let result = Js.Runtime.LegacyManagedRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 resultBits))
        if crossedOldGuard && result = "51|52|57" then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let msg = sprintf "crossed=%b obj=0x%X fn=0x%X result=%s" crossedOldGuard (uint64 objBits) (uint64 fnBits) result
            results <- results @ [{ Name = name; Passed = false; Message = msg }]
            printfn "FAIL: %s" msg
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testPublishedRuntimeConstructor () =
    let name = "published runtime constructor is ordinary JS"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let jit = Js.Program.ensureJitInitialized()
        let objectProtoBits = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ObjectProtoAddr)
        let runtimeClass =
            Js.Runtime.ObjectDef.createRuntimeClass
                jit
                "__RuntimeCtorProbe"
                (fun () -> objectProtoBits)
                (Some 8)
                []
        ignore (Js.Runtime.ObjectDef.publishRuntimeClassDataPropertyConstructor1 jit "__RuntimeCtorProbe" runtimeClass "value")
        Js.Program.runPageScript "var x = new __RuntimeCtorProbe('ok'); globalThis.__runtimeCtorProbeResult = typeof __RuntimeCtorProbe + '|' + String(x.value) + '|' + String(x instanceof __RuntimeCtorProbe) + '|' + String(__RuntimeCtorProbe.prototype.constructor === __RuntimeCtorProbe);" |> ignore
        let resultBits = Js.Runtime.LegacyManagedRuntime.getGlobalProperty "__runtimeCtorProbeResult"
        let resultStr = Js.Runtime.LegacyManagedRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 resultBits))
        let expected = "function|ok|true|true"
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testStrictBaselineV4SourcePreventDefault () =
    let name = "strict v4 source preventDefault stays jit-owned"
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_MANAGED_BOUNDARY_STRICT"
           "JS_BASELINE_V4"
           "JS_BASELINE_USE_JSIR"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED"
           "JS_BASELINE_V3" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_USE_JSIR", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V3", null)
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            let jit = Js.Program.ensureJitInitialized()
            let methodBits = Js.Runtime.ObjectDef.defineMethodValueFromSource jit "(function() { this.defaultPrevented = true; })"
            Js.Runtime.LegacyManagedRuntime.setGlobalPropertySafe "__sourcePreventDefaultProbe" methodBits
            let result = Js.Program.run "var ev = { defaultPrevented: false }; __sourcePreventDefaultProbe.call(ev); ev.defaultPrevented"
            let resultStr = Js.Runtime.LegacyManagedRuntime.valueToString result
            if resultStr = "true" then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected true, got %s" resultStr }]
                printfn "FAIL: expected true, got %s" resultStr
        with ex ->
            results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
            printfn "ERROR: %s" ex.Message
    finally
        for (key, value) in saved do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()

let private testGlobalPromiseValueAfterRun (name: string) (code: string) (globalName: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.Program.run code |> ignore
        let promiseBits = Js.Runtime.LegacyManagedRuntime.getGlobalProperty globalName |> Js.Runtime.LegacyManagedRuntime.normalizeForwardedHeapValue
        let raw = int32 promiseBits
        if raw <> 0 && Js.Value.Tagged.isHeap raw then
            let ptr = nativeint (int64 Js.Value.Tagged.heapBase + int64 raw)
            let marker = System.Runtime.InteropServices.Marshal.ReadInt32(ptr + 32n)
            let valueBits = int64 (System.Runtime.InteropServices.Marshal.ReadInt32(ptr + 12n))
            let resultStr =
                if marker = Js.Runtime.Promise.PromiseMarkerVal then
                    Js.Runtime.LegacyManagedRuntime.valueToString (Js.Value.Tagged.JsValue.FromBits(int32 valueBits))
                else "<not-promise>"
            if resultStr = expected then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
                printfn "FAIL: expected %s, got %s" expected resultStr
        else
            results <- results @ [{ Name = name; Passed = false; Message = "global was not a promise" }]
            printfn "FAIL: global was not a promise"
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let rec private linearityExprExists predicate expr =
    predicate expr
    ||
    match expr with
    | Linearity.LLetVal(_, _, body)
    | Linearity.LLetPrim(_, _, _, body)
    | Linearity.LLetDup(_, _, _, body)
    | Linearity.LDrop(_, body)
    | Linearity.LLetLoad(_, _, _, body)
    | Linearity.LStore(_, _, _, body)
    | Linearity.LLetAllocBox(_, _, body)
    | Linearity.LLetLoadBox(_, _, body)
    | Linearity.LStoreBox(_, _, body)
    | Linearity.LLetMakeClosure(_, _, _, body)
    | Linearity.LLetEnvGet(_, _, _, body)
    | Linearity.LLetJsPropGet(_, _, _, body)
    | Linearity.LJsPropSet(_, _, _, body)
    | Linearity.LLetJsPropGetDyn(_, _, _, body)
    | Linearity.LJsPropSetDyn(_, _, _, body)
    | Linearity.LLetJsArrayGet(_, _, _, body)
    | Linearity.LJsArraySet(_, _, _, body)
    | Linearity.LLetJsNewArray(_, _, body)
    | Linearity.LLetJsNewObject(_, _, body)
    | Linearity.LLetFuncAddr(_, _, body)
    | Linearity.LLetICGet(_, _, _, _, body)
    | Linearity.LLetAwait(_, _, _, _, body)
    | Linearity.LCall(_, _, _, body)
    | Linearity.LCallIndirect(_, _, _, body)
    | Linearity.LClosureCall(_, _, _, body) -> linearityExprExists predicate body
    | Linearity.LLetCont(_, _, _, contBody, body) -> linearityExprExists predicate contBody || linearityExprExists predicate body
    | Linearity.LIf(_, thn, els) -> linearityExprExists predicate thn || linearityExprExists predicate els
    | Linearity.LTry(body, catches, catchAll) ->
        linearityExprExists predicate body
        || (catches |> List.exists (fun (_, _, h) -> linearityExprExists predicate h))
        || (catchAll |> Option.exists (linearityExprExists predicate))
    | Linearity.LAppCont _ | Linearity.LThrow _ | Linearity.LRethrow _ | Linearity.LHalt _ -> false

let private linearityContainsDrop id expr =
    linearityExprExists (function Linearity.LDrop(v, _) when v = id -> true | _ -> false) expr

let private linearityContainsBuiltin name expr =
    linearityExprExists (function Linearity.LLetPrim(_, Linearity.LBuiltin n, [], _) when n = name -> true | _ -> false) expr

let private testLinearityDropSubstitution () =
    let name = "rejected OSR substitutes dropped cont param"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let target = Id.gen "osrTarget"
        let rejected = Id.gen "osrRejected"
        let exnParam = Id.gen "osrExn"
        let droppedParam = Id.gen "osrDropped"
        let awaitVar = Id.gen "osrAwait"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let resumeCont = Id.gen "osrResumeCont"
        let outcomeTag = Id.gen "osrOutcomeTag"
        let resumeValue = Id.gen "osrResumeValue"
        let targetBody =
            Linearity.LLetCont(
                rejected,
                [exnParam; droppedParam],
                Linearity.OneShot,
                Linearity.LDrop(droppedParam, Linearity.LHalt(Linearity.LVar exnParam)),
                Linearity.LLetAwait(awaitVar, Linearity.LConst 3L, asyncPromise, resumeCont, Linearity.LHalt(Linearity.LVar awaitVar)))
        let prog = {
            Linearity.Functions = []
            Linearity.Main = Linearity.LLetCont(target, [], Linearity.AwaitResume, targetBody, Linearity.LHalt(Linearity.LConst 3L))
        }
        let rewritten =
            Linearity.makeAwaitResumeOsrProgram {
                ContName = target
                OutcomeTagParam = outcomeTag
                RejectedOutcomeTagBits = 5L
                ResumeValueParam = resumeValue
                ThrowMarkerBits = 7L
                RejectedContName = Some rejected
            } prog
        let rec rejectedBranchHasStaleDrop = function
            | Linearity.LIf(_, thn, els) -> linearityContainsDrop droppedParam thn || rejectedBranchHasStaleDrop els
            | Linearity.LLetVal(_, _, body)
            | Linearity.LLetPrim(_, _, _, body)
            | Linearity.LLetDup(_, _, _, body)
            | Linearity.LDrop(_, body)
            | Linearity.LLetLoad(_, _, _, body)
            | Linearity.LStore(_, _, _, body)
            | Linearity.LLetAllocBox(_, _, body)
            | Linearity.LLetLoadBox(_, _, body)
            | Linearity.LStoreBox(_, _, body)
            | Linearity.LLetMakeClosure(_, _, _, body)
            | Linearity.LLetEnvGet(_, _, _, body)
            | Linearity.LLetJsPropGet(_, _, _, body)
            | Linearity.LJsPropSet(_, _, _, body)
            | Linearity.LLetJsPropGetDyn(_, _, _, body)
            | Linearity.LJsPropSetDyn(_, _, _, body)
            | Linearity.LLetJsArrayGet(_, _, _, body)
            | Linearity.LJsArraySet(_, _, _, body)
            | Linearity.LLetJsNewArray(_, _, body)
            | Linearity.LLetJsNewObject(_, _, body)
            | Linearity.LLetFuncAddr(_, _, body)
            | Linearity.LLetICGet(_, _, _, _, body)
            | Linearity.LLetAwait(_, _, _, _, body)
            | Linearity.LCall(_, _, _, body)
            | Linearity.LCallIndirect(_, _, _, body)
            | Linearity.LClosureCall(_, _, _, body) -> rejectedBranchHasStaleDrop body
            | Linearity.LLetCont(_, _, _, contBody, body) -> rejectedBranchHasStaleDrop contBody || rejectedBranchHasStaleDrop body
            | Linearity.LTry(body, catches, catchAll) ->
                rejectedBranchHasStaleDrop body
                || (catches |> List.exists (fun (_, _, h) -> rejectedBranchHasStaleDrop h))
                || (catchAll |> Option.exists rejectedBranchHasStaleDrop)
            | Linearity.LAppCont _ | Linearity.LThrow _ | Linearity.LRethrow _ | Linearity.LHalt _ -> false
        if rejectedBranchHasStaleDrop rewritten.Main then
            results <- results @ [{ Name = name; Passed = false; Message = "rejected branch still drops substituted continuation parameter" }]
            printfn "FAIL: rejected branch still drops substituted continuation parameter"
        else
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityPreservesMatchedCatchPop () =
    let name = "await OSR preserves matched catch pop"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let target = Id.gen "osrTarget"
        let handler = Id.gen "osrHandler"
        let awaitVar = Id.gen "osrAwait"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let resumeCont = Id.gen "osrResumeCont"
        let outcomeTag = Id.gen "osrOutcomeTag"
        let resumeValue = Id.gen "osrResumeValue"
        let pushTmp = Id.gen "osrPushCatch"
        let popTmp = Id.gen "osrPopCatch"
        let pushCatchName = "push_catch:" + Id.toLabel handler
        let targetBody =
            Linearity.LLetCont(
                handler,
                [],
                Linearity.OneShot,
                Linearity.LHalt(Linearity.LConst 3L),
                Linearity.LLetAwait(
                    awaitVar,
                    Linearity.LConst 3L,
                    asyncPromise,
                    resumeCont,
                    Linearity.LLetPrim(
                        pushTmp,
                        Linearity.LBuiltin pushCatchName,
                        [],
                        Linearity.LLetPrim(
                            popTmp,
                            Linearity.LBuiltin "pop_catch",
                            [],
                            Linearity.LDrop(popTmp, Linearity.LHalt(Linearity.LVar awaitVar))))))
        let prog = {
            Linearity.Functions = []
            Linearity.Main = Linearity.LLetCont(target, [], Linearity.AwaitResume, targetBody, Linearity.LHalt(Linearity.LConst 3L))
        }
        let rewritten =
            Linearity.makeAwaitResumeOsrProgram {
                ContName = target
                OutcomeTagParam = outcomeTag
                RejectedOutcomeTagBits = 5L
                ResumeValueParam = resumeValue
                ThrowMarkerBits = 7L
                RejectedContName = None
            } prog
        let hasPush = linearityContainsBuiltin pushCatchName rewritten.Main
        let hasPop = linearityContainsBuiltin "pop_catch" rewritten.Main
        if hasPush && hasPop then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message = sprintf "matched catch push/pop was not preserved: push=%b pop=%b" hasPush hasPop
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityDropsStaleCatchPop () =
    let name = "await OSR drops stale catch pop"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let target = Id.gen "osrTarget"
        let awaitVar = Id.gen "osrAwait"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let resumeCont = Id.gen "osrResumeCont"
        let outcomeTag = Id.gen "osrOutcomeTag"
        let resumeValue = Id.gen "osrResumeValue"
        let popTmp = Id.gen "osrPopCatch"
        let targetBody =
            Linearity.LLetAwait(
                awaitVar,
                Linearity.LConst 3L,
                asyncPromise,
                resumeCont,
                Linearity.LLetPrim(
                    popTmp,
                    Linearity.LBuiltin "pop_catch",
                    [],
                    Linearity.LDrop(popTmp, Linearity.LHalt(Linearity.LVar awaitVar))))
        let prog = {
            Linearity.Functions = []
            Linearity.Main = Linearity.LLetCont(target, [], Linearity.AwaitResume, targetBody, Linearity.LHalt(Linearity.LConst 3L))
        }
        let rewritten =
            Linearity.makeAwaitResumeOsrProgram {
                ContName = target
                OutcomeTagParam = outcomeTag
                RejectedOutcomeTagBits = 5L
                ResumeValueParam = resumeValue
                ThrowMarkerBits = 7L
                RejectedContName = None
            } prog
        if linearityContainsBuiltin "pop_catch" rewritten.Main then
            results <- results @ [{ Name = name; Passed = false; Message = "stale catch pop was preserved" }]
            printfn "FAIL: stale catch pop was preserved"
        else
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let runAll () =
    results <- []
    printfn ""
    printfn "JS Runtime Regression Tests"
    printfn "==========================="

    printfn ""
    printfn "--- Runtime class publication ---"

    testPublishedRuntimeConstructor()
    testStrictBaselineV4SourcePreventDefault()

    printfn ""
    printfn "--- Array.unshift heap safety ---"

    // Regression: unshift used to write beyond array capacity, corrupting adjacent heap objects
    test "unshift preserves adjacent object prototype"
        "var proto = { stateText: function() { return 'ok'; }, other: function() { return 1; } }; var obj = Object.create(proto); obj.x = 1; var arr = []; for (var i = 0; i < 20; i++) { arr.unshift({ tag: 'tag' + i, children: [] }); if (typeof obj.stateText !== 'function') { throw 'CORRUPT at ' + i; } } typeof obj.stateText"
        "function"

    test "unshift preserves class methods"
        "function C() { this.x = 1; } C.prototype.m1 = function() { return 1; }; C.prototype.m2 = function() { return 2; }; C.prototype.m3 = function() { return 3; }; C.prototype.m4 = function() { return 4; }; C.prototype.m5 = function() { return 5; }; var obj = new C(); var arr = []; for (var i = 0; i < 20; i++) { arr.unshift({v:i}); } typeof obj.m5"
        "function"

    test "unshift returns correct length"
        "var a = [1,2,3]; a.unshift(0)"
        "4"

    test "unshift prepends element"
        "var a = [2,3]; a.unshift(1); a[0]"
        "1"

    test "unshift preserves existing elements"
        "var a = [2,3]; a.unshift(1); a[1] + ',' + a[2]"
        "2,3"

    test "unshift multiple times"
        "var a = []; for (var i = 5; i >= 1; i--) a.unshift(i); a.join(',')"
        "1,2,3,4,5"

    test "unshift with objects"
        "var a = []; a.unshift({x:1}); a.unshift({x:2}); a[0].x + ',' + a[1].x"
        "2,1"

    test "unshift interleaved with push"
        "var a = [3]; a.unshift(1); a.push(5); a.unshift(0); a.push(6); a.join(',')"
        "0,1,3,5,6"

    printfn ""
    printfn "--- Array.push heap safety ---"

    test "push grows array correctly"
        "var a = []; for (var i = 0; i < 100; i++) a.push(i); a.length"
        "100"

    test "push preserves adjacent objects"
        "var obj = {x:1,y:2,z:3}; var a = []; for (var i = 0; i < 50; i++) a.push(i); obj.x + obj.y + obj.z"
        "6"

    printfn ""
    printfn "--- Class prototype integrity ---"

    test "class with many methods"
        "function BigClass() { this.x = 1; } for (var i = 0; i < 30; i++) { BigClass.prototype['m' + i] = (function(n) { return function() { return n; }; })(i); } var obj = new BigClass(); typeof obj.m0 + ',' + typeof obj.m15 + ',' + typeof obj.m29"
        "function,function,function"

    test "function expression prototype methods"
        "var C = function() { this.x = 1; }; C.prototype.m = function() { return this.x + 1; }; var obj = new C(); typeof obj.m + ',' + obj.m()"
        "function,2"

    test "member constructor prototype methods"
        "var ns = {}; ns.C = function() { this.x = 1; }; ns.C.prototype.m = function() { return this.x + 2; }; var obj = new ns.C(); typeof obj.m + ',' + obj.m()"
        "function,3"

    testPageScript "Array length constructor and assignment"
        "Array(576).length + ',' + (function(){var a=[]; a.length=576; return a.length})() + ',' + (function(){var a=[]; a[575]=1; return a.length})()"
        "576,576,576"

    testPageScript "Map constructor accepts array iterator"
        "var k = {x: 1}; var m = new Map([[k, 'v']][Symbol.iterator]()); m.get(k) + ',' + m.size"
        "v,1"

    testPageScript "accessor setter assignment invokes setter"
        "var hit = 'no'; var obj = {}; Object.defineProperty(obj, 'x', { get: function(){ return 'get'; }, set: function(v){ hit = 'set:' + v; } }); obj.x = 7; hit"
        "set:7"

    testPageScript "Function.apply throw reaches caller catch"
        "function g(){ throw Error('x'); } var out; try { g.apply(null, []); out = 'after'; } catch(e) { out = 'caught:' + e.name; } out"
        "caught:Error"

    testPageScript "Function.call throw reaches caller catch"
        "function g(){ throw Error('x'); } var out; try { g.call(null); out = 'after'; } catch(e) { out = 'caught:' + e.name; } out"
        "caught:Error"

    testPageScript "Function.apply with arguments throw reaches catch"
        "function g(){ throw Error('x'); } function f(){ var out; try { g.apply(null, arguments); out = 'after'; } catch(e) { out = 'caught:' + e.name; } return out; } f('a')"
        "caught:Error"

    testPageScript "Function.apply return inside try catches throw"
        "function g(){ throw Error('x'); } function f(){ try { return g.apply(null, []); } catch(e) { return 'caught:' + e.name; } } f()"
        "caught:Error"

    testPageScript "Function.apply return with arguments catches throw"
        "function g(){ throw Error('x'); } function f(){ try { return g.apply(null, arguments); } catch(e) { return 'caught:' + e.name; } } f('a')"
        "caught:Error"

    testPageScript "returned closure direct global call catches throw"
        "function yq(){ throw Error('boom'); } function fk(){ return function(){ try { return yq(); } catch(b) { } }; } var r = fk()(); 'after:' + r"
        "after:undefined"

    testPageScript "function expression direct global call catches throw"
        "function yq(){ throw Error('boom'); } var f = function(){ try { return yq(); } catch(b) { } }; var r = f(); 'after:' + r"
        "after:undefined"

    testPageScript "function expression catch return catches throw"
        "function yq(){ throw Error('boom'); } var f = function(){ try { return yq(); } catch(b) { return 'caught:' + b.name; } }; f()"
        "caught:Error"

    testPageScript "returned closure primitive throw catches throw"
        "function yq(){ throw 'boom'; } function fk(){ return function(){ try { return yq(); } catch(b) { } }; } var r = fk()(); 'after:' + r"
        "after:undefined"

    testPageScript "local closure direct captured call catches throw"
        "function yq(){ throw Error('boom'); } function fk(a){ function inner(){ try { return a(); } catch(b) { } } return inner(); } var r = fk(yq); 'after:' + r"
        "after:undefined"

    testPageScript "captured Function.apply catches throw"
        "function yq(){ throw Error('boom'); } function fk(a){ return function(){ try { return a.apply(this, arguments); } catch(b) { } }; } var r = fk(yq)('mm_is'); 'after:' + r"
        "after:undefined"

    testPageScript "captured direct call catches throw"
        "function yq(){ throw Error('boom'); } function fk(a){ return function(){ try { return a(); } catch(b) { } }; } var r = fk(yq)('mm_is'); 'after:' + r"
        "after:undefined"

    testPageScript "captured function value stays callable"
        "function yq(){ return 7; } function fk(a){ return function(){ return typeof a + ':' + typeof a.apply + ':' + a(); }; } fk(yq)()"
        "function:function:7"

    testPageScript "function declaration typeof is function"
        "function yq(){ return 7; } typeof yq + ':' + yq()"
        "function:7"

    testPageScript "function parameter typeof is function"
        "function yq(){ return 7; } function fk(a){ return typeof a + ':' + a(); } fk(yq)"
        "function:7"

    testPageScript "swallowed apply throw continues caller"
        "var yterr = true; function ek(e){} function fk(a){ return a && yterr ? function(){ try { return a.apply(this, arguments); } catch(b) { ek(b); } } : a; } function yq(){ throw Error('boom'); } function er(a,b,c){ return fk(yq)(a,b,c); } var r = er('mm_is'); 'after:' + r"
        "after:undefined"

    testPageScript "Number constructor does not recurse through unary plus"
        "var f=function(){ for(var a=Number(this), b=[], c=a; c<arguments.length; c++) b[c-a]=arguments[c]; return b }; var r=f.apply(0, ['x','y']); Number(0) + ':' + r.length + ':' + r[0] + ':' + r[1]"
        "0:2:x:y"

    testPageScript "Array forEach callback returns after managed invocation"
        "var out = ''; ['x'].forEach(function(v, i){ out += i + ':' + v; }); out"
        "0:x"

    testPageScript "missing global function call throws ReferenceError"
        "(function(){ var out; try { missingGlobalFunction(); out = 'after'; } catch(e) { out = 'caught:' + e.name; } return out; })()"
        "caught:ReferenceError"

    testPageScript "closure env preserves more than six boxed captures"
        "(function(_){ var a=1,b=2,c=3,d=4,e=5,f=6,g=7; function sum(){ return a+b+c+d+e+f+g; } _.fn=function(){ return typeof _.z + ':' + sum(); }; _.z = {}; return _.fn(); })({})"
        "object:28"

    printfn ""
    printfn "--- Promise microtask ordering ---"

    testGlobalAfterPageScript "pending promise then runs after resolver stack"
        "var order = ''; var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); p.then(function(){ globalThis.__promise_order = order + 'then'; }); resolveP(); order = order + 'after';"
        "__promise_order"
        "afterthen"

    testGlobalAfterPageScript "deferred wrapper callback is not overwritten by resolver stack"
        "function Deferred(){ var self = this; this.promise = new Promise(function(resolve){ self.resolve = resolve; }); } var d = new Deferred(); d.promise.then(function(){ globalThis.__deferred_done = 'done'; }); d.resolve(); globalThis.__deferred_done = globalThis.__deferred_done || 'not-yet';"
        "__deferred_done"
        "done"

    testGlobalAfterPageScript "late then on already-resolved promise runs"
        "var resolveReady; var ready = new Promise(function(resolve){ resolveReady = resolve; }); resolveReady('ready'); ready.then(function(value){ globalThis.__late_then_ready = value; });"
        "__late_then_ready"
        "ready"

    testGlobalAfterPageScript "promise then throw reaches rejection continuation"
        "Promise.resolve().then(function(){ throw new Error('boom'); }).then(null, function(e){ globalThis.__promise_throw_rejected = e && e.name; });"
        "__promise_throw_rejected"
        "Error"

    testGlobalAfterPageScript "promise catch handles rejected promise"
        "Promise.reject('boom').catch(function(e){ globalThis.__promise_catch_rejected = e; });"
        "__promise_catch_rejected"
        "boom"

    printfn ""
    printfn "--- High-offset heap refs ---"

    testHighOffsetAfterMinorGc()

    printfn ""
    printfn "--- Native object shape transitions ---"

    testNativeObjectAfterPageScript "page script add preserves native-shaped properties"
        "globalThis.__nativeShapeCarrier.added = 22; globalThis.__native_shape_result = String(globalThis.__nativeShapeCarrier.pre) + ',' + String(globalThis.__nativeShapeCarrier.added);"
        "__nativeShapeCarrier"
        "11,22"

    printfn ""
    printfn "--- Baseline V3 function escape analysis ---"

    testPageScript "function declaration escapes through object property"
        "function f(){ var x = 4; function g(){ return x + 1; } var o = {}; o.m = g; return o.m(); } f()"
        "5"

    testPageScript "function declaration escapes through array index"
        "function f(){ var x = 6; function g(){ return x + 1; } var a = []; a[0] = g; return a[0](); } f()"
        "7"

    testPageScript "function declaration escapes through object literal"
        "function f(){ var x = 8; function g(){ return x + 1; } var o = { m: g }; return o.m(); } f()"
        "9"

    testPageScript "function object property access preserves declaration"
        "function f(){ function g(){ return 3; } g.extra = function(){ return g() + 4; }; return g.extra(); } f()"
        "7"

    testPageScript "escaped function declaration preserves rebinding box"
        "function f(){ var x = 1; function g(){ return x; } var o = { m: g }; x = 5; return o.m(); } f()"
        "5"

    testPageScript "escaped function captures read-only parameter"
        "function f(x){ function g(){ return x + 2; } var o = { m: g }; return o.m(); } f(5)"
        "7"

    testPageScript "multiple escaped closures share captured var box"
        "function f(){ var x = 1; function inc(){ x = x + 1; return x; } function get(){ return x; } var o = { inc: inc, get: get }; return o.inc() + ',' + o.get(); } f()"
        "2,2"

    testPageScript "escaped nested function captures outer function declaration"
        "function f(){ function base(){ return 3; } function g(){ return base() + 4; } var a = [g]; return a[0](); } f()"
        "7"

    testPageScript "captured parameter rebinding visible through escape"
        "function f(x){ function g(){ return x; } var o = { m: g }; x = x + 4; return o.m(); } f(3)"
        "7"

    testPageScript "object literal escape preserves independent captured locals"
        "function f(){ var x = 2; var y = 5; function a(){ return x; } function b(){ return y; } var o = { a: a, b: b }; x = 4; return o.a() + o.b(); } f()"
        "9"

    testPageScript "same-body property reference does not poison sibling function"
        "function f(){ function g(){ return 2; } function h(){ return g.value + g(); } g.value = 4; return h(); } f()"
        "6"

    printfn ""
    printfn "--- Baseline V3 control-flow semantics ---"

    testPageScript "logical and preserves left call result before test"
        "var x = 0; function f(){ x = x + 1; return x; } f() && f()"
        "2"

    testPageScript "logical or preserves left call result before test"
        "var x = 0; function f(){ x = x + 1; return x; } f() || f()"
        "1"

    testPageScript "nullish coalesce preserves left call result before test"
        "var x = 0; function f(){ x = x + 1; return x; } f() ?? f()"
        "1"

    testPageScript "labeled break exits nested loop only to label"
        "var s = ''; outer: for (var i = 0; i < 3; i = i + 1) { for (var j = 0; j < 3; j = j + 1) { if (i === 1 && j === 1) break outer; s = s + i + j; } } s"
        "00010210"

    testPageScript "labeled continue resumes outer loop"
        "var s = ''; outer: for (var i = 0; i < 3; i = i + 1) { for (var j = 0; j < 3; j = j + 1) { if (j === 1) continue outer; s = s + i + j; } } s"
        "001020"

    test "Object.create preserves prototype chain"
        "var base = { a: function() { return 1; }, b: function() { return 2; } }; var child = Object.create(base); child.c = 3; child.a() + child.b() + child.c"
        "6"

    printfn ""
    printfn "--- Symbol property keys ---"

    test "getOwnPropertySymbols returns symbol keys"
        "var s1 = Symbol('a'); var s2 = Symbol('b'); var obj = {}; obj[s1] = 'v1'; obj[s2] = 'v2'; obj.normal = 'v3'; Object.getOwnPropertySymbols(obj).length"
        "2"

    test "getOwnPropertySymbols values accessible"
        "var s = Symbol('x'); var obj = {}; obj[s] = 'hello'; var syms = Object.getOwnPropertySymbols(obj); obj[syms[0]]"
        "hello"

    test "Object.keys excludes symbol properties"
        "var s = Symbol('x'); var obj = { a: 1 }; obj[s] = 2; Object.keys(obj).join(',')"
        "a"

    test "Object.keys preserves internal-looking string keys"
        "var obj = {}; obj['@@s123'] = 1; Object.keys(obj).join(',')"
        "@@s123"

    test "Object.keys preserves huge internal-looking string keys"
        "var obj = {}; obj['@@s999999999999999999999999'] = 1; Object.keys(obj).join(',')"
        "@@s999999999999999999999999"

    test "symbol computed property in object literal"
        "var s = Symbol('k'); var obj = { [s]: 'val' }; obj[s]"
        "val"

    testPageScript "typeof Symbol.iterator is symbol"
        "typeof Symbol.iterator"
        "symbol"

    testPageScript "YouTube Symbol iterator guard skips delete"
        "var before = typeof Array.prototype.entries; if ('undefined' == typeof Symbol || 'undefined' == typeof Symbol.iterator) { delete Array.prototype.entries; } before + ',' + typeof Array.prototype.entries"
        "function,function"

    testPageScript "delete Array.prototype.entries completes"
        "var saved = Array.prototype.entries; var result = delete Array.prototype.entries; var after = typeof Array.prototype.entries; Array.prototype.entries = saved; String(result) + ',' + after + ',' + typeof Array.prototype.entries"
        "true,undefined,function"

    printfn ""
    printfn "--- String.split with regex capture groups ---"

    test "split with regex capture group"
        "'display:flex'.split(/:([^]+)/).join(',')"
        "display,flex,"

    test "split with regex capture group multiple"
        "'a1b2c'.split(/([0-9])/).join(',')"
        "a,1,b,2,c"

    printfn ""
    printfn "--- var hoisting (declaration without initializer) ---"

    // Regression: var x; without initializer was overwriting previously assigned value
    test "var without init doesn't clobber assignment"
        "function f() { q = 42; var q; return q; } f()"
        "42"

    test "var without init in ternary pattern"
        "function f() { typeof Date == 'function' ? (q = Date) : 0; var q; return typeof q; } f()"
        "function"

    test "multiple var without init"
        "function f() { a = 1; b = 2; c = a + b; var a, b, c; return c; } f()"
        "3"

    test "var with init still works"
        "function f() { var x = 10; return x; } f()"
        "10"

    printfn ""
    printfn "--- Baseline V3 OSR linearity ---"
    testLinearityDropSubstitution ()
    testLinearityPreservesMatchedCatchPop ()
    testLinearityDropsStaleCatchPop ()

    if System.Environment.GetEnvironmentVariable("JS_BASELINE_V3_AWAIT_OSR_SCAFFOLD") = "1"
       && System.Environment.GetEnvironmentVariable("JS_BASELINE_V3_OSR_PROMISE_RESUME_SCAFFOLD") = "1" then
        let prevBaseline = Js.Compile.Compile.useBaselineJIT
        let prevBaselineV3 = System.Environment.GetEnvironmentVariable("JS_BASELINE_V3")
        Js.Compile.Compile.useBaselineJIT <- true
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V3", "1")
        printfn ""
        printfn "--- baseline-v3 await OSR scaffold ---"
        testGlobalPromiseValueAfterRun "async await resolves scaffold promise"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 2; var y = await p; return x + y; } globalThis.__osr_async_promise = f(); resolveP(5);"
            "__osr_async_promise"
            "7"
        testGlobalAfterRun "async await scaffold promise then observes value"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 2; var y = await p; return x + y; } f().then(function(v){ globalThis.__osr_async_then = v; }); resolveP(5);"
            "__osr_async_then"
            "7"
        testGlobalAfterRun "async return await resumes through OSR"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ return await p; } f().then(function(v){ globalThis.__osr_return_await = v; }); resolveP(9);"
            "__osr_return_await"
            "9"
        testGlobalAfterRun "async await assigned value return"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var y = await p; return y; } f().then(function(v){ globalThis.__osr_assign_return = v; }); resolveP(11);"
            "__osr_assign_return"
            "11"
        testGlobalAfterRun "async await multiply local"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 3; let y = await p; return x * y; } f().then(function(v){ globalThis.__osr_mul = v; }); resolveP(4);"
            "__osr_mul"
            "12"
        testGlobalAfterRun "async await rejection propagates"
            "var rejectP; var p = new Promise(function(resolve, reject){ rejectP = reject; }); async function f(){ var y = await p; return y; } f().then(null, function(e){ globalThis.__osr_rejected = e; }); rejectP(13);"
            "__osr_rejected"
            "13"
        testGlobalAfterRun "async rejected statement await enters catch"
            "var rejectP; var p = new Promise(function(resolve, reject){ rejectP = reject; }); async function f(){ try { await p; return 1; } catch(e) { return e + 1; } } f().then(function(v){ globalThis.__osr_rejected_stmt_catch = v; }, function(e){ globalThis.__osr_rejected_stmt_catch = 1000 + e; }); rejectP(7);"
            "__osr_rejected_stmt_catch"
            "8"
        testGlobalAfterRun "async rejected expression await enters catch"
            "var rejectP; var p = new Promise(function(resolve, reject){ rejectP = reject; }); async function f(){ try { return 1 + await p; } catch(e) { return e + 2; } } f().then(function(v){ globalThis.__osr_rejected_expr_catch = v; }, function(e){ globalThis.__osr_rejected_expr_catch = 1000 + e; }); rejectP(7);"
            "__osr_rejected_expr_catch"
            "9"
        testGlobalAfterRun "async finally return overrides rejected expression await"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { return 1 + await p; } finally { return 99; } } f().then(function(v){ globalThis.__osr_rejected_expr_finally_return = v; }, function(e){ globalThis.__osr_rejected_expr_finally_return = 1000 + e; }); rejectP(7);"
            "__osr_rejected_expr_finally_return"
            "99"
        testGlobalAfterRun "async rejected call argument await enters catch"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); function g(a,b,c){ return a + b + c; } async function f(){ try { return g(1, await p, 3); } catch(e) { return e + 4; } } f().then(function(v){ globalThis.__osr_rejected_call_arg_catch = v; }, function(e){ globalThis.__osr_rejected_call_arg_catch = 1000 + e; }); rejectP(7);"
            "__osr_rejected_call_arg_catch"
            "11"
        testGlobalAfterRun "async finally return overrides rejected method argument await"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); var o = { base: 1, m: function(a,b){ return this.base + a + b; } }; async function f(){ try { return o.m(2, await p); } finally { return 99; } } f().then(function(v){ globalThis.__osr_rejected_method_arg_finally = v; }, function(e){ globalThis.__osr_rejected_method_arg_finally = 1000 + e; }); rejectP(7);"
            "__osr_rejected_method_arg_finally"
            "99"
        testGlobalAfterRun "async rejected array literal await enters catch"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { return [1, await p, 3][1]; } catch(e) { return e + 5; } } f().then(function(v){ globalThis.__osr_rejected_array_catch = v; }, function(e){ globalThis.__osr_rejected_array_catch = 1000 + e; }); rejectP(7);"
            "__osr_rejected_array_catch"
            "12"
        testGlobalAfterRun "async rejected object key await enters catch"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { return ({ [await p]: 7 }).x; } catch(e) { return e + 6; } } f().then(function(v){ globalThis.__osr_rejected_object_key_catch = v; }, function(e){ globalThis.__osr_rejected_object_key_catch = 1000 + e; }); rejectP(7);"
            "__osr_rejected_object_key_catch"
            "13"
        testGlobalAfterRun "async post-await throw rejects"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var y = await p; throw y; } f().then(null, function(e){ globalThis.__osr_thrown = e; }); resolveP(17);"
            "__osr_thrown"
            "17"
        testGlobalAfterRun "async await uses parameter after resume"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(a){ var y = await p; return a + y; } f(6).then(function(v){ globalThis.__osr_param = v; }); resolveP(7);"
            "__osr_param"
            "13"
        testGlobalAfterRun "async await in loop resumes escaped continuation"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var sum = 1; for (var i = 0; i < 3; i = i + 1) { var y = await p; sum = sum + y; } return sum; } f().then(function(v){ globalThis.__osr_loop = v; }); resolveP(5);"
            "__osr_loop"
            "16"
        testGlobalAfterRun "async two awaits reuse canonical pending value"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var y = await p; var z = await p; return y + z; } f().then(function(v){ globalThis.__osr_two_awaits = v; }); resolveP(5);"
            "__osr_two_awaits"
            "10"
        testGlobalAfterRun "async await in binary expression unwinds safely"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var a = 1; return a + await p; } f().then(function(v){ globalThis.__osr_await_expr = v; }); resolveP(6);"
            "__osr_await_expr"
            "7"
        testGlobalAfterRun "async await in call argument resumes from canonical stack"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); function g(a,b,c){ return a + b + c; } async function f(){ return g(1, await p, 3); } f().then(function(v){ globalThis.__osr_await_call_arg = v; }); resolveP(6);"
            "__osr_await_call_arg"
            "10"
        testGlobalAfterRun "async await in new argument resumes from canonical stack"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); function C(a,b){ this.v = a + b; } async function f(){ return (new C(1, await p)).v; } f().then(function(v){ globalThis.__osr_await_new_arg = v; }); resolveP(6);"
            "__osr_await_new_arg"
            "7"
        testGlobalAfterRun "async await in method argument resumes receiver and callee"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); var o = { base: 1, m: function(a,b){ return this.base + a + b; } }; async function f(){ return o.m(2, await p); } f().then(function(v){ globalThis.__osr_await_method_arg = v; }); resolveP(6);"
            "__osr_await_method_arg"
            "9"
        testGlobalAfterRun "async await as computed index uses canonical stack"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var o = { k: 7 }; return o[await p]; } f().then(function(v){ globalThis.__osr_await_index = v; }); resolveP('k');"
            "__osr_await_index"
            "7"
        testGlobalAfterRun "async await in array literal uses canonical builder"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ return [1, await p, 3][1]; } f().then(function(v){ globalThis.__osr_await_array = v; }); resolveP(6);"
            "__osr_await_array"
            "6"
        testGlobalAfterRun "async await in object literal uses canonical builder"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ return ({ x: await p }).x; } f().then(function(v){ globalThis.__osr_await_object = v; }); resolveP(6);"
            "__osr_await_object"
            "6"
        testGlobalAfterRun "async await in object literal computed key uses canonical builder"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ return ({ [await p]: 7 }).x; } f().then(function(v){ globalThis.__osr_await_object_key = v; }); resolveP('x');"
            "__osr_await_object_key"
            "7"
        testGlobalAfterRun "async distinct awaits continue through canonical stack"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var r2; var p2 = new Promise(function(resolve){ r2 = resolve; }); async function f(){ var a = await p1; var b = await p2; return a + b; } f().then(function(v){ globalThis.__osr_distinct_awaits = v; }); r1(2); r2(3);"
            "__osr_distinct_awaits"
            "5"
        testGlobalAfterRun "async two awaits in expression use descriptor order"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var r2; var p2 = new Promise(function(resolve){ r2 = resolve; }); async function f(){ return (await p1) + (await p2); } f().then(function(v){ globalThis.__osr_two_await_expr = v; }); r1(2); r2(8);"
            "__osr_two_await_expr"
            "10"
        testGlobalAfterRun "async repeated pending awaits use resume descriptor"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ return (await p) + (await p); } f().then(function(v){ globalThis.__osr_repeated_pending_awaits = v; }); resolveP(5);"
            "__osr_repeated_pending_awaits"
            "10"
        testGlobalAfterRun "async two parameter awaits use descriptor origins"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var r2; var p2 = new Promise(function(resolve){ r2 = resolve; }); async function f(a,b){ return (await a) + (await b); } f(p1,p2).then(function(v){ globalThis.__osr_two_param_awaits = v; }); r1(2); r2(8);"
            "__osr_two_param_awaits"
            "10"
        testGlobalAfterRun "async await in catch keeps catch binding origin"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { throw 1; } catch(e) { return await p + e; } } f().then(function(v){ globalThis.__osr_catch_await = v; }); resolveP(7);"
            "__osr_catch_await"
            "8"
        testGlobalAfterRun "async mutation after await uses canonical resume"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 1; x = x + await p; return x; } f().then(function(v){ globalThis.__osr_mutate_after_await = v; }); resolveP(4);"
            "__osr_mutate_after_await"
            "5"
        testGlobalAfterRun "async return await in finally preserves completion"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { return await p; } finally { globalThis.__osr_finally_flag = 1; } } f().then(function(v){ globalThis.__osr_finally_result = v + globalThis.__osr_finally_flag; }); resolveP(42);"
            "__osr_finally_result"
            "43"
        testGlobalAfterRun "async finally return overrides awaited return"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { return await p; } finally { return 99; } } f().then(function(v){ globalThis.__osr_finally_override = v; }); resolveP(42);"
            "__osr_finally_override"
            "99"
        testGlobalAfterRun "async finally throw overrides awaited return"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { return await p; } finally { throw 99; } } f().then(function(v){ globalThis.__osr_finally_throw = 1000 + v; }, function(e){ globalThis.__osr_finally_throw = e; }); resolveP(42);"
            "__osr_finally_throw"
            "99"
        testGlobalAfterRun "async throw await in finally preserves throw completion"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { throw await p; } finally { globalThis.__osr_throw_finally_flag = 1; } } f().then(function(v){ globalThis.__osr_throw_finally = 1000 + v; }, function(e){ globalThis.__osr_throw_finally = e + globalThis.__osr_throw_finally_flag; }); resolveP(7);"
            "__osr_throw_finally"
            "8"
        testGlobalAfterRun "async finally return overrides throw await"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { throw await p; } finally { return 99; } } f().then(function(v){ globalThis.__osr_throw_finally_override = v; }, function(e){ globalThis.__osr_throw_finally_override = 1000 + e; }); resolveP(7);"
            "__osr_throw_finally_override"
            "99"
        testGlobalAfterRun "async finally undefined return overrides throw await"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { throw await p; } finally { return undefined; } } f().then(function(v){ globalThis.__osr_throw_finally_undef = (v === undefined ? 1 : 2); }, function(e){ globalThis.__osr_throw_finally_undef = 1000 + e; }); resolveP(7);"
            "__osr_throw_finally_undef"
            "1"
        testGlobalAfterRun "async rejected throw await runs finally"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { throw await p; } finally { globalThis.__osr_rejected_throw_finally_flag = 1; } } f().then(function(v){ globalThis.__osr_rejected_throw_finally = 1000 + v; }, function(e){ globalThis.__osr_rejected_throw_finally = e + globalThis.__osr_rejected_throw_finally_flag; }); rejectP(7);"
            "__osr_rejected_throw_finally"
            "8"
        testGlobalAfterRun "async rejected return await runs finally"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { return await p; } finally { globalThis.__osr_rejected_return_finally_flag = 1; } } f().then(function(v){ globalThis.__osr_rejected_return_finally = 1000 + v; }, function(e){ globalThis.__osr_rejected_return_finally = e + globalThis.__osr_rejected_return_finally_flag; }); rejectP(7);"
            "__osr_rejected_return_finally"
            "8"
        testGlobalAfterRun "async finally return overrides rejected statement await"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { await p; } finally { return 99; } } f().then(function(v){ globalThis.__osr_rejected_stmt_finally_return = v; }, function(e){ globalThis.__osr_rejected_stmt_finally_return = 1000 + e; }); rejectP(7);"
            "__osr_rejected_stmt_finally_return"
            "99"
        testGlobalAfterRun "async rejected statement await runs finally"
            "var flag = 0; var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { await p; } finally { flag = 1; } } f().then(function(v){ globalThis.__osr_rejected_stmt_finally = 1000 + v; }, function(e){ globalThis.__osr_rejected_stmt_finally = e + flag; }); rejectP(7);"
            "__osr_rejected_stmt_finally"
            "8"
        testGlobalAfterRun "async rejected statement await runs globalThis finally"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { await p; } finally { globalThis.__osr_rejected_stmt_global_finally_flag = 1; } } f().then(function(v){ globalThis.__osr_rejected_stmt_global_finally = 1000 + v; }, function(e){ globalThis.__osr_rejected_stmt_global_finally = e + globalThis.__osr_rejected_stmt_global_finally_flag; }); rejectP(7);"
            "__osr_rejected_stmt_global_finally"
            "8"
        testGlobalAfterRun "async finally return overrides rejected return await"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { return await p; } finally { return 99; } } f().then(function(v){ globalThis.__osr_rejected_return_finally_return = v; }, function(e){ globalThis.__osr_rejected_return_finally_return = 1000 + e; }); rejectP(7);"
            "__osr_rejected_return_finally_return"
            "99"
        testGlobalAfterRun "async finally throw overrides rejected return await"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { return await p; } finally { throw 99; } } f().then(function(v){ globalThis.__osr_rejected_return_finally_throw = 1000 + v; }, function(e){ globalThis.__osr_rejected_return_finally_throw = e; }); rejectP(7);"
            "__osr_rejected_return_finally_throw"
            "99"
        testGlobalAfterRun "async finally return overrides rejected throw await"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { throw await p; } finally { return 99; } } f().then(function(v){ globalThis.__osr_rejected_throw_finally_return = v; }, function(e){ globalThis.__osr_rejected_throw_finally_return = 1000 + e; }); rejectP(7);"
            "__osr_rejected_throw_finally_return"
            "99"
        testGlobalAfterRun "async finally throw overrides rejected throw await"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { throw await p; } finally { throw 99; } } f().then(function(v){ globalThis.__osr_rejected_throw_finally_throw = 1000 + v; }, function(e){ globalThis.__osr_rejected_throw_finally_throw = e; }); rejectP(7);"
            "__osr_rejected_throw_finally_throw"
            "99"
        testGlobalAfterRun "async finally throw overrides throw await"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { throw await p; } finally { throw 99; } } f().then(function(v){ globalThis.__osr_throw_finally_throw = 1000 + v; }, function(e){ globalThis.__osr_throw_finally_throw = e; }); resolveP(7);"
            "__osr_throw_finally_throw"
            "99"
        testGlobalAfterRun "async nested finally preserves throw completion"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { try { throw await p; } finally { globalThis.__osr_nested_a = 1; } } finally { globalThis.__osr_nested_b = 2; } } f().then(function(v){ globalThis.__osr_nested_throw = 1000 + v; }, function(e){ globalThis.__osr_nested_throw = e + globalThis.__osr_nested_a + globalThis.__osr_nested_b; }); resolveP(7);"
            "__osr_nested_throw"
            "10"
        testGlobalAfterRun "async nested finally return override"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { try { return await p; } finally { globalThis.__osr_nested_return_a = 1; } } finally { return 99; } } f().then(function(v){ globalThis.__osr_nested_return = v + globalThis.__osr_nested_return_a; }, function(e){ globalThis.__osr_nested_return = 1000 + e; }); resolveP(7);"
            "__osr_nested_return"
            "100"
        testGlobalAfterRun "async rejected nested finally preserves throw completion"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { try { throw await p; } finally { globalThis.__osr_rejected_nested_a = 1; } } finally { globalThis.__osr_rejected_nested_b = 2; } } f().then(function(v){ globalThis.__osr_rejected_nested_throw = 1000 + v; }, function(e){ globalThis.__osr_rejected_nested_throw = e + globalThis.__osr_rejected_nested_a + globalThis.__osr_rejected_nested_b; }); rejectP(7);"
            "__osr_rejected_nested_throw"
            "10"
        testGlobalAfterRun "async nested finally throw override"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { try { throw await p; } finally { throw 8; } } finally { throw 99; } } f().then(function(v){ globalThis.__osr_nested_throw_override = 1000 + v; }, function(e){ globalThis.__osr_nested_throw_override = e; }); resolveP(7);"
            "__osr_nested_throw_override"
            "99"
        testGlobalAfterRun "async rejected nested finally throw override"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { try { throw await p; } finally { throw 8; } } finally { throw 99; } } f().then(function(v){ globalThis.__osr_rejected_nested_throw_override = 1000 + v; }, function(e){ globalThis.__osr_rejected_nested_throw_override = e; }); rejectP(7);"
            "__osr_rejected_nested_throw_override"
            "99"
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V3", prevBaselineV3)

    printfn ""
    printfn "--- Strict v4 object descriptor builtins ---"

    testStrictBaselineV4 "strict v4 defineProperty data descriptors"
        "var v = {}; Object.defineProperty(v, 'x', { value: 5 }); var dx = Object.getOwnPropertyDescriptor(v, 'x'); var o = { a: 1, b: 2 }; Object.defineProperty(o, 'hidden', { value: 5, enumerable: false, writable: true, configurable: true }); Object.defineProperty(o, 'a', { enumerable: false }); var keys = Object.keys(o); var dh = Object.getOwnPropertyDescriptor(o, 'hidden'); var da = Object.getOwnPropertyDescriptor(o, 'a'); v.x + ':' + Object.keys(v).length + ':' + dx.enumerable + ':' + dx.writable + ':' + dx.configurable + '|' + o.hidden + ':' + keys.length + ':' + keys[0] + ':' + dh.enumerable + ':' + dh.writable + ':' + dh.configurable + ':' + da.enumerable + ':' + da.writable + ':' + da.configurable + ':' + o.a + ':' + o.b"
        "5:0:false:false:false|5:1:b:false:true:true:false:true:true:1:2"

    testStrictBaselineV4 "strict v4 Reflect.defineProperty descriptors"
        "var o = {}; var ok = Reflect.defineProperty(o, 'x', { value: 5 }); var d = Object.getOwnPropertyDescriptor(o, 'x'); ok + ':' + o.x + ':' + Object.keys(o).length + ':' + d.enumerable + ':' + d.writable + ':' + d.configurable"
        "true:5:0:false:false:false"

    testStrictBaselineV4 "strict v4 delete helpers stay jit-owned"
        "var o = { a: 1, b: 2, c: 3, d: 4, e: 5 }; var r = []; r.push(delete o.a); r.push(delete o['b']); r.push(Reflect.deleteProperty(o, 'c')); r.push(objDeleteByNameOp(o, 'd')); r.push(objDeleteByKeyOp(o, 'e')); r.push(Object.keys(o).join(',')); r.join(':')"
        "true:true:true:true:true:"

    testStrictBaselineV4 "strict v4 instanceof helper stays jit-owned"
        "function C() {} var c = new C(); var f = function() {}; jsInstanceOfOp([], Array) + ':' + jsInstanceOfOp(f, Function) + ':' + jsInstanceOfOp(c, C) + ':' + ([] instanceof Array)"
        "true:true:true:true"

    testStrictBaselineV4 "strict v4 for-in helper stays jit-owned"
        "var proto = { inherited: 11 }; Object.defineProperty(proto, 'hidden', { value: 13, enumerable: false }); var child = Object.create(proto, { own: { value: 7, enumerable: true } }); var direct = forInKeysIter(child).join(','); var loop = ''; for (var k in child) { loop = loop + k + ':' + child[k] + ';'; } direct + '|' + loop"
        "own,inherited|own:7;inherited:11;"

    testStrictBaselineV4 "strict v4 Proxy placeholder stays jit-owned"
        "var target = { a: 1 }; var proxy = new Proxy(target, {}); (proxy === target) + ':' + proxy.a"
        "true:1"

    testStrictBaselineV4 "strict v4 Object.defineProperties stays jit-owned"
        "var proto = { p: 3 }; var o = Object.create(proto); var target = {}; Object.setPrototypeOf(target, proto); var ret = Object.defineProperties(o, { x: { value: 7, enumerable: true }, y: { value: 9, enumerable: false } }); var dx = Object.getOwnPropertyDescriptor(o, 'x'); var dy = Object.getOwnPropertyDescriptor(o, 'y'); var r = []; r.push(ret === o); r.push(o.p); r.push(target.p); r.push(o.x); r.push(Object.keys(o).join(',')); r.push(dx.enumerable); r.push(dy.enumerable); r.join(':')"
        "true:3:3:7:x:true:false"

    testStrictBaselineV4 "strict v4 assign skips non-enumerables"
        "var target = { a: 1 }; var source1 = { b: 2 }; var source2 = { a: 3, c: 4 }; Reflect.defineProperty(source2, 'hidden', { value: 5, enumerable: false, writable: true, configurable: true }); var result = Object.assign(target, source1, source2, null, undefined); var keys = Object.keys(source2); var desc = Object.getOwnPropertyDescriptor(source2, 'hidden'); (result === target) + ':' + target.a + ':' + target.b + ':' + target.c + ':' + target.hidden + ':' + keys.length + ':' + keys[0] + ':' + keys[1] + ':' + desc.enumerable + ':' + desc.writable + ':' + desc.configurable"
        "true:3:2:4:undefined:2:a:c:false:true:true"

    testStrictBaselineV4 "strict v4 Object keys values entries stay jit-owned"
        "var o = { a: 1, b: 2 }; Object.defineProperty(o, 'hidden', { value: 3, enumerable: false }); var keys = Object.keys(o); var values = Object.values(o); var entries = Object.entries(o); keys.join(',') + '|' + values.join(',') + '|' + entries[0][0] + ':' + entries[0][1] + ':' + entries[1][0] + ':' + entries[1][1] + ':' + Object.keys(null).length"
        "a,b|1,2|a:1:b:2:0"

    testStrictBaselineV4 "strict v4 Object create prototype statics stay jit-owned"
        "var proto = { inherited: 11 }; var child = Object.create(proto, { own: { value: 7, enumerable: true } }); var nil = Object.create(null); (Object.getPrototypeOf(child) === proto) + ':' + child.inherited + ':' + child.own + ':' + Object.keys(child).join(',') + ':' + (Object.getPrototypeOf(nil) === null)"
        "true:11:7:own:true"

    testStrictBaselineV4 "strict v4 Object constructor stays jit-owned"
        "var a = Object(); a.x = 5; var b = { y: 7 }; var c = Object(b); var d = new Object(); d.z = 9; a.x + ':' + (c === b) + ':' + d.z"
        "5:true:9"

    testStrictBaselineV4 "strict v4 String and Boolean constructors stay jit-owned"
        "'[' + String() + ']:' + String(12) + ':' + String(false) + ':' + String(null) + ':' + String(undefined) + '|' + Boolean() + ':' + Boolean(0) + ':' + Boolean(1) + ':' + Boolean(null) + ':' + Boolean(false) + ':' + Boolean(true) + ':' + Boolean(String()) + ':' + Boolean('x')"
        "[]:12:false:null:undefined|false:false:true:false:false:true:false:true"

    testStrictBaselineV4 "strict v4 Function constructor stays jit-owned"
        "var f = Function('return 1'); typeof f + ':' + f() + ':' + (Function.prototype.constructor === Function) + ':' + Function.prototype.call.call(function(){ return 'ok'; }, null)"
        "function:undefined:true:ok"

    testStrictBaselineV4 "strict v4 String.fromCharCode stays jit-owned"
        "var empty = String.fromCharCode(); var s = String.fromCharCode(65, 66, 67); var wrap = String.fromCharCode(65536 + 65); var nan = String.fromCharCode(NaN); var inf = String.fromCharCode(Infinity); var neg = String.fromCharCode(-1); empty.length + ':' + s + ':' + wrap + ':' + nan.charCodeAt(0) + ':' + inf.charCodeAt(0) + ':' + neg.charCodeAt(0)"
        "0:ABC:A:0:0:65535"

    testStrictBaselineV4 "strict v4 Symbol runtime stays jit-owned"
        "var a = Symbol('a'); var b = Symbol.for('b'); var b2 = Symbol.for('b'); var u = Symbol(undefined); var n = Symbol(null); var obj = {}; obj[a] = 7; obj[Symbol.iterator] = 9; typeof a + ':' + a.toString() + ':' + a.description + ':' + Symbol.keyFor(b) + ':' + (b === b2) + ':' + (Symbol.keyFor(a) === undefined) + ':' + u.toString() + ':' + n.description + ':' + obj[a] + ':' + obj[Symbol.iterator] + ':' + Object.getOwnPropertySymbols(obj).length + ':' + Symbol.prototype[Symbol.toStringTag]"
        "symbol:Symbol(a):a:b:true:true:Symbol():null:7:9:2:Symbol"

    testStrictBaselineV4 "strict v4 URI globals stay jit-owned"
        "var e = String.fromCharCode(233); var encoded = encodeURIComponent('a b/?' + e); var decoded = decodeURIComponent('a%20b%2F%3F%C3%A9'); var uri = encodeURI('https://x.test/a b?x=1&y=' + e + '#z'); var duri = decodeURI('https://x.test/a%20b?x=1%26y=2#z'); encoded + '|' + decoded.slice(0, 5) + ':' + decoded.charCodeAt(5) + '|' + uri + '|' + duri + '|' + encodeURIComponent()"
        "a%20b%2F%3F%C3%A9|a b/?:233|https://x.test/a%20b?x=1&y=%C3%A9#z|https://x.test/a b?x=1%26y=2#z|undefined"

    testStrictBaselineV4 "strict v4 array keys values entries"
        "var a = [10,20]; var k = a.keys(); var v = a.values(); var e = a.entries(); typeof Array.prototype.entries + ':' + k.length + ':' + k[0] + ':' + k[1] + ':' + v[0] + ':' + v[1] + ':' + e.length + ':' + e[0][0] + ':' + e[0][1] + ':' + e[1][0] + ':' + e[1][1]"
        "function:2:0:1:10:20:2:0:10:1:20"

    testStrictBaselineV4 "strict v4 Array.of stays jit-owned"
        "var of = Array.of(1, 'x', true); Array.isArray(of) + ':' + of.length + ':' + of[0] + ':' + of[1] + ':' + of[2]"
        "true:3:1:x:true"

    testStrictBaselineV4 "strict v4 Array constructor stays jit-owned"
        "var a = Array(3); var b = Array(1, 'x'); var c = new Array(2); var d = Array('q'); var r = []; r.push(Array.isArray(a)); r.push(a.length); r.push(b.length); r.push(b[0]); r.push(b[1]); r.push(Array.isArray(c)); r.push(c.length); r.push(d.length); r.push(d[0]); r.push(Array.prototype.constructor === Array); r.join(':')"
        "true:3:2:1:x:true:2:1:q:true"

    testStrictBaselineV4 "strict v4 array symbol iterator"
        "var it = [10,20][Symbol.iterator](); var a = it.next(); var b = it.next(); var c = it.next(); a.value + ':' + a.done + ':' + b.value + ':' + b.done + ':' + c.value + ':' + c.done + ':' + (it[Symbol.iterator]() === it)"
        "10:false:20:false:undefined:true:true"

    testStrictBaselineV4 "strict v4 for-of helper stays jit-owned"
        "var obj = {}; obj[Symbol.iterator] = function() { var i = 0; return { next: function() { i = i + 1; if (i <= 3) return { value: i, done: false }; return { value: undefined, done: true }; } }; }; var s = 0; for (var x of obj) { s = s + x; } var text = ''; for (var ch of 'ab') { text = text + ch; } s + ':' + text"
        "6:ab"

    testStrictBaselineV4 "strict v4 RegExp constructor and prototype stay jit-owned"
        "var m = /(\\d+)-(\\d+)/.exec('2024-01'); var re = /a/g; var one = re.exec('ba'); var afterOne = re.lastIndex; var two = re.exec('ba'); m[2] + ':' + /a/i.test('A') + ':' + /a/i.source + ':' + /a/i.flags + ':' + /a/i.toString() + ':' + one[0] + ':' + afterOne + ':' + (two === null) + ':' + re.lastIndex"
        "01:true:a:i:/a/i:a:2:true:0"

    testStrictBaselineV4 "strict v4 String regex methods stay jit-owned"
        "var m = 'hello 123'.match(/(\\d+)/); var g = 'aaa'.match(/a/g); var s = 'hello world'.search(/world/); var r = 'hello world'.replace(/o/g, '0'); var c = 'abc123def'.replace(/(\\d+)/, function(x, y, i, whole) { return y + ':' + i + ':' + whole.length; }); var p = 'a1b2c'.split(/([0-9])/).join(','); m[1] + ':' + g.length + ':' + s + ':' + r + ':' + c + ':' + p"
        "123:3:6:hell0 w0rld:abc123:3:9def:a,1,b,2,c"

    testStrictBaselineV4 "strict v4 Number and parse globals stay jit-owned"
        "Number() + ':' + Number(undefined) + ':' + Number(null) + ':' + Number(false) + ':' + Number(true) + ':' + Number('42') + ':' + Number.isNaN(NaN) + ':' + Number.isNaN('x') + ':' + Number.isFinite(42) + ':' + Number.isFinite('42') + ':' + isNaN('x') + ':' + isFinite('42') + ':' + parseInt('ff', 16) + ':' + (parseFloat('3.5px') * 2) + ':' + (255).toString(16) + ':' + (12).toFixed(2)"
        "0:NaN:0:0:1:42:true:false:true:false:true:true:255:7:ff:12.00"

    testStrictBaselineV4 "strict v4 Math object stays jit-owned"
        "Math.abs(-3) + ':' + Math.floor(3.9) + ':' + Math.ceil(3.1) + ':' + Math.round(3.5) + ':' + Math.max(1, 5, 3) + ':' + Math.min(1, -2, 3) + ':' + Math.pow(2, 8) + ':' + Math.sqrt(16) + ':' + Math.imul(2, 3) + ':' + Math.clz32(1) + ':' + (Math.E > 2) + ':' + (Math.floor(Math.random()) === 0)"
        "3:3:4:4:5:-2:256:4:6:31:true:true"

    testStrictBaselineV4 "strict v4 console object stays jit-owned"
        "typeof console.log + ':' + (console.log() === undefined) + ':' + typeof console.warn + ':' + typeof console.error"
        "function:true:function:function"

    testStrictBaselineV4 "strict v4 performance object stays jit-owned"
        "typeof performance.now + ':' + (performance.now() >= 0) + ':' + typeof performance.mark + ':' + performance.mark() + ':' + performance.getEntries().length + ':' + (performance.timing.navigationStart >= 0)"
        "function:true:function:undefined:0:true"

    testStrictBaselineV4 "strict v4 Date object stays jit-owned"
        "typeof Date + ':' + (Date.now() > 0) + ':' + (new Date(0).getUTCFullYear()) + ':' + (new Date(Date.UTC(2020,0,2,3,4,5,6)).toISOString()) + ':' + Date.parse('1970-01-02T00:00:00.000Z')"
        "function:true:1970:2020-01-02T03:04:05.006Z:86400000"

    testStrictBaselineV4 "strict v4 core prototype methods"
        "Object.prototype.toString.call(undefined) + '|' + Object.prototype.toString.call(null) + '|' + Object.prototype.toString.call([1]) + '|' + Object.prototype.toString.call(function(){}) + '|' + Object.prototype.toString.call('x') + '|' + Object.prototype.toString.call(3) + '|' + Object.prototype.toString.call(true) + '|' + Object.prototype.toString.call({}) + '|' + Boolean.prototype.toString.call(false) + ':' + Boolean.prototype.valueOf.call(true)"
        "[object Undefined]|[object Null]|[object Array]|[object Function]|[object String]|[object Number]|[object Boolean]|[object Object]|false:true"

    testStrictBaselineV4 "strict v4 map set callbacks and iterators"
        "var k = {x:1}; var m = new Map([[k,'v']][Symbol.iterator]()); m.set('n', 2); var out = m.get(k) + ':' + m.size; m.forEach(function(v, key, self) { if (self === m && key === 'n') out = out + ':' + v; }); var e = m.entries().next().value; var s = new Set([1,1,2]); var sv = ''; s.forEach(function(v, key, self) { if (self === s) sv = sv + v + key; }); out + ':' + e[1] + ':' + s.size + ':' + sv + ':' + s.values().next().value"
        "v:2:2:v:2:1122:1"

    testStrictBaselineV4 "strict v4 weak collections"
        "var a = {x:1}, b = {x:2}; var wm = new WeakMap([[a,'a']][Symbol.iterator]()); wm.set(b, 'b'); var out = wm.get(a) + ':' + wm.get(b) + ':' + wm.has(a) + ':' + wm.delete(a) + ':' + wm.has(a) + ':' + (wm.get({}) === undefined); var ws = new WeakSet([a,b][Symbol.iterator]()); ws.delete(a); out + ':' + ws.has(a) + ':' + ws.has(b)"
        "a:b:true:true:false:true:false:true"

    testStrictBaselineV4GlobalAfterRun "strict v4 MessageChannel callback dispatch"
        "var ch = new MessageChannel(); globalThis.__message_channel_result = 'before'; ch.port1.onmessage = function(e) { globalThis.__message_channel_result = globalThis.__message_channel_result + ':' + e.data + ':' + (this === ch.port1) + ':' + (e.target === ch.port1); }; ch.port2.postMessage('ping'); globalThis.__message_channel_result = globalThis.__message_channel_result + ':after';"
        "__message_channel_result"
        "before:after:ping:true:true"

    testStrictBaselineV4GlobalAfterRun "strict v4 reportError dispatch"
        "globalThis.__strict_report_error_result = 'unset'; console.error = function(e) { globalThis.__strict_report_error_result = e && e.message ? e.message : e; }; reportError(new Error('boom'));"
        "__strict_report_error_result"
        "boom"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise then callback dispatch"
        "var order = 'start'; var resolveP; var p = new Promise(function(resolve) { resolveP = resolve; }); p.then(function(v) { globalThis.__strict_promise_then_result = order + ':' + v; }); resolveP('ok'); order = 'after';"
        "__strict_promise_then_result"
        "after:ok"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise catch callback dispatch"
        "Promise.reject('bad').catch(function(e) { globalThis.__strict_promise_catch_result = e; });"
        "__strict_promise_catch_result"
        "bad"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise handler throw rejects child"
        "Promise.resolve('start').then(function() { throw new Error('boom'); }).catch(function(e) { globalThis.__strict_promise_throw_result = e && e.message; });"
        "__strict_promise_throw_result"
        "boom"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise unhandled rejection dispatch"
        "globalThis.__strict_promise_unhandled = 'none'; globalThis.dispatchEvent = function(ev) { globalThis.__strict_promise_unhandled = ev.type + ':' + (ev.reason && ev.reason.message || ev.reason) + ':' + ev.defaultPrevented; ev.preventDefault(); globalThis.__strict_promise_unhandled = globalThis.__strict_promise_unhandled + ':' + ev.defaultPrevented; }; Promise.reject(new Error('boom'));"
        "__strict_promise_unhandled"
        "unhandledrejection:boom:false:true"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise handled rejection suppresses unhandled"
        "globalThis.__strict_promise_handled = 'clean'; globalThis.dispatchEvent = function() { globalThis.__strict_promise_handled = 'leaked'; }; Promise.reject('handled').then(null, function(e) { globalThis.__strict_promise_handled = globalThis.__strict_promise_handled + ':' + e; });"
        "__strict_promise_handled"
        "clean:handled"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise static combinators"
        "var resolveLater; var later = new Promise(function(resolve) { resolveLater = resolve; }); function done() { if (globalThis.__strict_promise_all !== undefined && globalThis.__strict_promise_race !== undefined && globalThis.__strict_promise_allsettled !== undefined && globalThis.__strict_promise_any !== undefined && globalThis.__strict_promise_any_empty !== undefined) globalThis.__strict_promise_combined = globalThis.__strict_promise_all + '|' + globalThis.__strict_promise_race + '|' + globalThis.__strict_promise_allsettled + '|' + globalThis.__strict_promise_any + '|' + globalThis.__strict_promise_any_empty; } Promise.all([Promise.resolve(1), later, 3]).then(function(v) { globalThis.__strict_promise_all = v[0] + ':' + v[1] + ':' + v[2]; done(); }); Promise.race([later, Promise.resolve('fast')]).then(function(v) { globalThis.__strict_promise_race = v; done(); }); Promise.allSettled([Promise.resolve('a'), Promise.reject('b'), 'c']).then(function(v) { globalThis.__strict_promise_allsettled = v[0].status + ':' + v[0].value + ':' + v[1].status + ':' + v[1].reason + ':' + v[2].value; done(); }); Promise.any([Promise.reject('x'), Promise.resolve('y')]).then(function(v) { globalThis.__strict_promise_any = v; done(); }); Promise.any([]).catch(function(e) { globalThis.__strict_promise_any_empty = e.name + ':' + e.message; done(); }); resolveLater(2);"
        "__strict_promise_combined"
        "1:2:3|fast|fulfilled:a:rejected:b:c|y|AggregateError:All promises were rejected"

    testStrictBaselineV4GlobalAfterRun "strict v4 dynamic import wrapper stays jit-owned"
        "globalThis.__strict_dynamic_import = 'unset'; import('placeholder').then(function(v) { globalThis.__strict_dynamic_import = v === undefined ? 'resolved' : 'unexpected'; });"
        "__strict_dynamic_import"
        "resolved"

    // Summary
    let passed = results |> List.filter (fun r -> r.Passed) |> List.length
    let failed = results |> List.filter (fun r -> not r.Passed) |> List.length
    let total = results.Length
    printfn ""
    printfn "=========================================="
    printfn " Results: %d/%d passed, %d failed" passed total failed
    printfn "=========================================="

    if failed > 0 then
        printfn ""
        printfn "Failed tests:"
        for r in results do
            if not r.Passed then
                printfn "  - %s: %s" r.Name r.Message

    failed = 0

/// Regression tests for the JS runtime (heap, arrays, prototypes, etc.)
/// These run actual JS code through the JIT and check results.
module App.Sim.JsRuntimeTests

module Id = Js.IR.Ident
module Linearity = Js.IR.Linearity
module Low = Js.IR.LowIR
module JIR = Js.Compile.JsIR

type TestResult = { Name: string; Passed: bool; Message: string }

let mutable private results: TestResult list = []

let private test (name: string) (code: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let resultStr = Js.Program.runToString code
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
        let resultStr = Js.Program.runPageScriptToString code
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testNativeString (name: string) (run: unit -> string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let resultStr = run()
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testFnApplyBadTraceSnapshotTarget () =
    testNativeString
        "fn_apply bad trace callback is snapshot-patched"
        (fun () ->
            let targets = Js.Compile.Compile.snapshotExternalCallTargets()
            let resolved = Js.Compile.Compile.tryResolveSnapshotExternalCallTarget "compile:fn_apply_bad_trace"
            let hasTarget =
                targets
                |> Array.exists (fun (key, addr) ->
                    key = "compile:fn_apply_bad_trace" && addr <> 0L && resolved = Some addr)
            string hasTarget)
        "True"

let private testSnapshotRelocatesWhenSavedExecBaseOccupied () =
    testNativeString
        "JIT snapshot reload relocates occupied exec base"
        (fun () ->
            let tempDir =
                System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(),
                    "browser-snapshot-reloc-" + System.Guid.NewGuid().ToString("N"))
            try
                System.IO.Directory.CreateDirectory(tempDir) |> ignore
                let jit = Js.Program.ensureJitInitialized()
                let currentBase =
                    jit.Segments
                    |> Seq.head
                    |> fun seg -> int64 seg.ExecPtr
                let snapPath = System.IO.Path.Combine(tempDir, "runtime.snap")
                let repoRoot = System.IO.Directory.GetCurrentDirectory()
                Js.Runtime.Snapshot.save snapPath jit repoRoot |> ignore
                let loaded = Js.Runtime.Snapshot.load snapPath repoRoot
                let loadedBase =
                    loaded.Jit.Segments
                    |> Seq.head
                    |> fun seg -> int64 seg.ExecPtr
                string (currentBase <> 0L && loadedBase <> 0L && loadedBase <> currentBase)
            finally
                try Js.Program.resetEngineForTesting() with _ -> ()
                try
                    if System.IO.Directory.Exists(tempDir) then
                        System.IO.Directory.Delete(tempDir, true)
                with _ -> ())
        "True"

let private testStrictBaselineV4 (name: string) (code: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_MANAGED_BOUNDARY_STRICT"
           "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            let resultStr = Js.Program.runToString code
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

let private testStrictBaselineV4StackCache (name: string) (code: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_MANAGED_BOUNDARY_STRICT"
           "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED"
           "JS_BASELINE_V4_STACK_CACHE" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_STACK_CACHE", "1")
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            let resultStr = Js.Program.runToString code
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

let private testStrictBaselineV4RestoresActiveFunctionDiagnostic () =
    let name = "strict v4 active function diagnostic restores caller"
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_MANAGED_BOUNDARY_STRICT"
           "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            Js.Program.runToString "function leaf(){ return 1; } function mid(){ return leaf() + 1; } mid();" |> ignore
            let currentFt =
                Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.CurrentBaselineFtIdx)
            if currentFt = -1L then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                let message = sprintf "expected active ft -1 after script return, got %d" currentFt
                results <- results @ [{ Name = name; Passed = false; Message = message }]
                printfn "FAIL: %s" message
        with ex ->
            results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
            printfn "ERROR: %s" ex.Message
    finally
        for (key, value) in saved do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()

let private testStrictBaselineV4PerfMaxCore
    (name: string)
    (code: string)
    (expected: string)
    (maxIcSlowGet: int64 option)
    (maxObjSetProp: int64 option)
    (maxObjGetByName: int64 option)
    =
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_MANAGED_BOUNDARY_STRICT"
           "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED"
           "JS_BASELINE_V4_MONOIC"
           "JS_BASELINE_V4_GLOBAL_IC" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    let prevCounters = Js.Runtime.Builtins.builtinPerfCountersEnabled()
    try
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_MONOIC", null)
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_GLOBAL_IC", null)
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            ignore (Js.Program.runToString "undefined")
            Js.Runtime.Builtins.resetBuiltinPerfCounters()
            Js.Runtime.Builtins.setBuiltinPerfCountersEnabled true
            let resultStr = Js.Program.runToString code
            let counters = Js.Runtime.Builtins.readBuiltinPerfCounters()
            let icOk =
                match maxIcSlowGet with
                | Some maxValue -> counters.IcSlowGet <= maxValue
                | None -> true
            let setOk =
                match maxObjSetProp with
                | Some maxValue -> counters.ObjSetProp <= maxValue
                | None -> true
            let getOk =
                match maxObjGetByName with
                | Some maxValue -> counters.ObjGetByName <= maxValue
                | None -> true
            if resultStr = expected && icOk && setOk && getOk then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                let message =
                    sprintf
                        "expected %s, got %s; ic_slow_get=%d, obj_set_prop=%d, obj_get_by_name=%d [DIAG calls=%d base=%x slot=%x end=%x]"
                        expected
                        resultStr
                        counters.IcSlowGet
                        counters.ObjSetProp
                        counters.ObjGetByName
                        counters.ICPopulateOwnDataCalls
                        counters.ICPopulateOwnDataShapeScanSteps
                        counters.ICPopulateOwnDataDynAttempts
                        counters.ICPopulateOwnDataDynProbes
                results <- results @ [{ Name = name; Passed = false; Message = message }]
                printfn "FAIL: %s" message
        with ex ->
            results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
            printfn "ERROR: %s" ex.Message
    finally
        Js.Runtime.Builtins.setBuiltinPerfCountersEnabled prevCounters
        for (key, value) in saved do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()

let private testStrictBaselineV4PerfMax (name: string) (code: string) (expected: string) (maxIcSlowGet: int64 option) (maxObjSetProp: int64 option) =
    testStrictBaselineV4PerfMaxCore name code expected maxIcSlowGet maxObjSetProp None

let private testStrictBaselineV4PerfMaxGet (name: string) (code: string) (expected: string) (maxIcSlowGet: int64 option) (maxObjGetByName: int64 option) =
    testStrictBaselineV4PerfMaxCore name code expected maxIcSlowGet None maxObjGetByName

let private testStrictBaselineV4GlobalAfterRun (name: string) (code: string) (globalName: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_MANAGED_BOUNDARY_STRICT"
           "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            Js.Program.runToString code |> ignore
            let resultStr = Js.Program.globalPropertyToString globalName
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

let private testStrictBaselineV4DeferredBodiesCore (forceLazyCallbackGc: bool) (name: string) (code: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_MANAGED_BOUNDARY_STRICT"
           "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED"
           "JS_BASELINE_V4_DEFER_BODIES"
           "JS_BASELINE_V4_DEFER_BODY_THRESHOLD"
           "JS_LAZY_THRESHOLD"
           "JS_BASELINE_V4_LAZY_FORCE_GC_IN_CALLBACK"
           "JS_FAIL_ENVGET_WITHOUT_ENV" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", null)
            System.Environment.SetEnvironmentVariable("JS_LAZY_THRESHOLD", null)
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_LAZY_FORCE_GC_IN_CALLBACK", if forceLazyCallbackGc then "1" else null)
            System.Environment.SetEnvironmentVariable("JS_FAIL_ENVGET_WITHOUT_ENV", "1")
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            let resultStr = Js.Program.runToString code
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

let private testStrictBaselineV4DeferredBodies (name: string) (code: string) (expected: string) =
    testStrictBaselineV4DeferredBodiesCore false name code expected

let private testStrictBaselineV4DeferredBodiesWithCallbackGc (name: string) (code: string) (expected: string) =
    testStrictBaselineV4DeferredBodiesCore true name code expected

let private testStrictBaselineV4BoundInvokerRefreshesAcrossReset () =
    testNativeString
        "strict v4 bound invoker funcidx refreshes across reset"
        (fun () ->
            let keys =
                [| "JS_MANAGED_BOUNDARY_STRICT"
                   "JS_BASELINE_V4"
                   "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
            let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
            let prevBaseline = Js.Compile.Compile.useBaselineJIT
            try
                System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
                System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
                System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
                Js.Compile.Compile.useBaselineJIT <- true
                Js.Program.resetEngineForTesting()
                let first =
                    Js.Program.runToString "(function add(a,b){ return a + b; }).bind(null, 2)(3)"
                Js.Program.resetEngineForTesting()
                let second =
                    Js.Program.runToString "(function mul(a,b){ return a * b; }).bind(null, 4)(5)"
                first + ":" + second
            finally
                for key, value in saved do
                    System.Environment.SetEnvironmentVariable(key, value)
                Js.Compile.Compile.useBaselineJIT <- prevBaseline
                Js.Program.resetEngineForTesting())
        "5:20"


let private testGlobalAfterRun (name: string) (code: string) (globalName: string) (expected: string) =
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.Program.runToString code |> ignore
        let resultStr = Js.Program.globalPropertyToString globalName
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
        Js.Program.runPageScriptForEffects code
        let resultStr = Js.Program.globalPropertyToString globalName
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
        let objBits =
            Js.Runtime.ObjectDef.defineObjectRaw {
                DebugName = Some "native-shape-carrier"
                Prototype = Some (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ObjectProtoAddr))
                SlotCapacity = Some 8
                Properties = [
                    { Name = "pre"
                      Value = int64 (Js.Value.Tagged.mkSmi 11)
                      Flags = Js.Runtime.ObjectDef.PropertyFlags.data }
                ]
            }
        Js.Runtime.ObjectDef.publishGlobal globalName objBits
        Js.Program.runPageScriptForEffects code
        let resultStr = Js.Program.globalPropertyToString "__native_shape_result"
        if resultStr = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected resultStr }]
            printfn "FAIL: expected %s, got %s" expected resultStr
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testRuntimeShapeTransitionCacheReuse () =
    let name = "runtime shape transitions are side-table cached"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        ignore (Js.Program.runPageScriptToString "0")
        let shapeBefore = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount)
        let transitionBefore = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeTransitionCount)
        let resultStr =
            Js.Program.runPageScriptToString """
                (function(){
                    var sum = 0;
                    for (var i = 0; i < 200; i++) {
                        var o = {};
                        o.__shapeCacheAlpha_20260524 = i;
                        o.__shapeCacheBeta_20260524 = i + 1;
                        o.__shapeCacheGamma_20260524 = i + 2;
                        sum += o.__shapeCacheAlpha_20260524 + o.__shapeCacheBeta_20260524 + o.__shapeCacheGamma_20260524;
                    }
                    return sum;
                })()
            """
        let shapeAfter = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount)
        let transitionAfter = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeTransitionCount)
        let shapeDelta = shapeAfter - shapeBefore
        let transitionDelta = transitionAfter - transitionBefore
        if resultStr = "60300" && shapeDelta <= 32L && transitionDelta >= 3L then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let msg =
                sprintf
                    "expected result=60300, shapeDelta<=32, transitionDelta>=3; got result=%s shapeDelta=%d transitionDelta=%d"
                    resultStr
                    shapeDelta
                    transitionDelta
            results <- results @ [{ Name = name; Passed = false; Message = msg }]
            printfn "FAIL: %s" msg
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testNamedParentFanoutAddsUseMap () =
    let name = "named parent fanout new props switch to map"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        ignore (Js.Program.runPageScriptToString "0")
        let objectCount = 160
        let objectStatements =
            [ 0 .. objectCount - 1 ]
            |> List.map (fun i ->
                sprintf "var o%d={}; o%d.p%d=%d; sum+=o%d.p%d; last=o%d;" i i i i i i i)
            |> String.concat "\n"
        let code =
            "var sum=0; var last=null;\n"
            + objectStatements
            + "\nglobalThis.__namedFanoutResult=String(sum)+':'"
            + "+String(last.p159)+':'"
            + "+String(Object.keys(last).indexOf('p159')>=0?1:0);"
        let timing = Js.Program.runPageScriptForEffectsTimed code
        let resultStr = Js.Program.globalPropertyToString "__namedFanoutResult"
        let transitionExecDelta = timing.ShapeTransitionsAfterExec - timing.ShapeTransitionsAfterCompile
        let shapeExecDelta = timing.ShapeAfterExec - timing.ShapeAfterCompile
        if resultStr = "12720:159:1" && transitionExecDelta <= 48L && shapeExecDelta <= 64L then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let msg =
                sprintf
                    "expected result=12720:159:1, exec transitions<=48, exec shapes<=64; got result=%s transitions=%d shapes=%d"
                    resultStr
                    transitionExecDelta
                    shapeExecDelta
            results <- results @ [{ Name = name; Passed = false; Message = msg }]
            printfn "FAIL: %s" msg
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testFunctionComputedStaticsUseMapShapeBudget () =
    let name = "function computed statics stay map-backed before named statics"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        ignore (Js.Program.runPageScriptToString "0")
        let shapeBefore = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount)
        let resultStr =
            Js.Program.runPageScriptToString """
                (function(){
                    var total = 0;
                    function Base() {}
                    for (var i = 0; i < 80; i++) {
                        function C() {}
                        var key = 'dyn_' + i;
                        C[key] = i;
                        C.superClass_ = Base.prototype;
                        total += C[key];
                        if (C.superClass_ === Base.prototype) total += 1;
                    }
                    return total;
                })()
            """
        let shapeAfter = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount)
        let shapeDelta = shapeAfter - shapeBefore
        if resultStr = "3240" && shapeDelta <= 8L then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            results <- results @ [
                { Name = name
                  Passed = false
                  Message = sprintf "expected result=3240 and shapeDelta<=8; got result=%s shapeDelta=%d" resultStr shapeDelta }
            ]
            printfn "FAIL: expected result=3240 and shapeDelta<=8; got result=%s shapeDelta=%d" resultStr shapeDelta
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testDynMapDefinePropertyDescriptorShapeBudget () =
    let name = "dyn-map defineProperty descriptors do not churn shapes"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        ignore (Js.Program.runPageScriptToString "0")
        let code = """
            var o = {};
            o['seed' + 0] = 1;
            for (var i = 0; i < 20; i++) {
                Object.defineProperty(o, 'p' + i, {
                    value: i,
                    enumerable: false,
                    writable: true,
                    configurable: true
                });
            }
            var d = Object.getOwnPropertyDescriptor(o, 'p19');
            var names = Object.getOwnPropertyNames(o);
            var entries = Object.entries(o).map(function(e) { return e[0] + '=' + e[1]; }).sort();
            var copy = Object.assign({}, o);
            globalThis.__dynMapDefinePropertyResult = [
                Object.keys(o).join(','),
                String(names.length),
                String(names.indexOf('p19') >= 0),
                String(d.value),
                String(d.enumerable),
                String(d.writable),
                String(d.configurable),
                Object.values(o).join(','),
                entries.join(','),
                String(copy.p19),
                String(copy.seed0)
            ].join(':');
        """
        let timing = Js.Program.runPageScriptForEffectsTimed code
        let resultStr = Js.Program.globalPropertyToString "__dynMapDefinePropertyResult"
        let shapeExecDelta = timing.ShapeAfterExec - timing.ShapeAfterCompile
        if resultStr = "seed0:21:true:19:false:true:true:1:seed0=1:undefined:1" && shapeExecDelta <= 64L then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let msg =
                sprintf
                    "expected descriptors/enumeration result and exec shapes<=64; got result=%s shapes=%d"
                    resultStr
                    shapeExecDelta
            results <- results @ [{ Name = name; Passed = false; Message = msg }]
            printfn "FAIL: %s" msg
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testHighOffsetAfterMinorGc () =
    let name = "high-offset heap refs work after minor GC"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.Program.ensureJitInitialized() |> ignore
        let crossesHighOffsetGuard () =
            int64 (Js.Runtime.Heap.get().FromSpaceBase() - Js.Value.Tagged.heapBase) >= 0x20000000L
        if crossesHighOffsetGuard() then
            Js.Compile.Compile.forceMinorGcForTesting() |> ignore
        Js.Program.runPageScriptForEffects """
            globalThis.__highObj = {
                x: 41,
                m: function(a) { return this.x + a; }
            };
            Object.defineProperty(globalThis.__highObj, 'z', {
                get: function() { return this.x + 1; },
                set: function(v) { this.x = v; }
            });
            globalThis.__highFn = function(a, b) { return a + b + globalThis.__highObj.x; };
        """
        Js.Compile.Compile.forceMinorGcForTesting() |> ignore
        Js.Program.runPageScriptForEffects """
            globalThis.__highObj.z = 50;
            globalThis.__highResult = String(globalThis.__highObj.z) + '|' +
                String(globalThis.__highObj.m(2)) + '|' +
                String(globalThis.__highFn.apply(null, [3, 4]));
        """
        let result = Js.Program.globalPropertyToString "__highResult"
        let crossedHighGuard = crossesHighOffsetGuard()
        if crossedHighGuard && result = "51|52|57" then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let msg = sprintf "crossed=%b result=%s" crossedHighGuard result
            results <- results @ [{ Name = name; Passed = false; Message = msg }]
            printfn "FAIL: %s" msg
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testStrictBaselineV4PreventDefaultBuiltin () =
    let name = "strict v4 preventDefault builtin stays jit-owned"
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_MANAGED_BOUNDARY_STRICT"
           "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            let jit = Js.Program.ensureJitInitialized()
            let methodBits = Js.Runtime.ObjectDef.defineEventPreventDefaultMethodValue jit
            Js.Runtime.ObjectDef.publishGlobal "__sourcePreventDefaultProbe" methodBits
            let resultStr = Js.Program.runToString "var ev = { defaultPrevented: false }; __sourcePreventDefaultProbe.call(ev); ev.defaultPrevented"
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

let rec private linearityExprExists predicate expr =
    predicate expr
    ||
    match expr with
    | Linearity.LLetVal(_, _, body)
    | Linearity.LLetPrim(_, _, _, body)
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
    | Linearity.LPushCatch(_, body)
    | Linearity.LPopCatch body
    | Linearity.LCall(_, _, _, body)
    | Linearity.LCallIndirect(_, _, _, body)
    | Linearity.LJsCall(_, _, _, body)
    | Linearity.LJsCallIndirect(_, _, _, body)
    | Linearity.LJsClosureCall(_, _, _, body) | Linearity.LInternalClosureCall(_, _, _, body) | Linearity.LFSharpClosureCall(_, _, _, body) -> linearityExprExists predicate body
    | Linearity.LLetCont(_, _, _, contBody, body) -> linearityExprExists predicate contBody || linearityExprExists predicate body
    | Linearity.LIfJsBool(_, thn, els) | Linearity.LIfRawBool(_, thn, els) -> linearityExprExists predicate thn || linearityExprExists predicate els
    | Linearity.LTry(body, catches, catchAll) ->
        linearityExprExists predicate body
        || (catches |> List.exists (fun (_, _, h) -> linearityExprExists predicate h))
        || (catchAll |> Option.exists (linearityExprExists predicate))
    | Linearity.LAppCont _ | Linearity.LThrow _ | Linearity.LRethrow _ | Linearity.LHalt _ -> false

let private linearityContainsBuiltin name expr =
    linearityExprExists (function Linearity.LLetPrim(_, Linearity.BuiltinName n, _, _) when n = name -> true | _ -> false) expr

/// Catch pushes/pops are structured IR nodes, not builtin calls: assert on the
/// nodes the real pipeline emits.
let private linearityContainsPushCatch expr =
    linearityExprExists (function Linearity.LPushCatch _ -> true | _ -> false) expr

let private linearityContainsPopCatch expr =
    linearityExprExists (function Linearity.LPopCatch _ -> true | _ -> false) expr

let private testLinearityRejectedResumeUsesExplicitExceptionValue () =
    let name = "rejected await OSR uses explicit exception value"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let target = Id.gen "osrTarget"
        let rejected = Id.gen "osrRejected"
        let exnValue = Id.gen "osrExnValue"
        let awaitVar = Id.gen "osrAwait"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let resumeCont = Id.gen "osrResumeCont"
        let targetBody =
            Linearity.LLetCont(
                rejected,
                [],
                Linearity.OneShot,
                Linearity.LLetPrim(exnValue, Linearity.LBuiltin "load_exn_value", [], Linearity.LHalt(Linearity.LVar exnValue)),
                Linearity.LLetAwait(awaitVar, Linearity.LConst 3L, asyncPromise, resumeCont, Linearity.LHalt(Linearity.LVar awaitVar)))
        let prog = {
            Linearity.Functions = []
            Linearity.Main = Linearity.LLetCont(target, [], Linearity.AwaitResume, targetBody, Linearity.LHalt(Linearity.LConst 3L))
        }
        Js.IR.FrameState.clear()
        Js.IR.FrameState.setAwaitRejectedContinuation awaitVar rejected
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        Js.IR.FrameState.clear()
        if linearityContainsBuiltin "load_exn_value" rewritten.Main || linearityContainsBuiltin "store_exn_value" rewritten.Main then
            let message = "rejected resume still uses ambient exception state"
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
        else
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityAwaitResumeClosureCallsUseFnApply () =
    let name = "await resume closure calls use fn_apply"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let target = Id.gen "osrTarget"
        let callback = Id.gen "osrCallback"
        let awaitVar = Id.gen "osrAwait"
        let callResult = Id.gen "osrCallResult"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let resumeCont = Id.gen "osrResumeCont"
        let prog = {
            Linearity.Functions = []
            Linearity.Main =
                Linearity.LLetCont(
                    target,
                    [],
                    Linearity.AwaitResume,
                    Linearity.LLetAwait(
                        awaitVar,
                        Linearity.LConst 3L,
                        asyncPromise,
                        resumeCont,
                        Linearity.LJsClosureCall(
                            callResult,
                            Linearity.LVar callback,
                            [Linearity.LConst 3L; Linearity.LVar awaitVar],
                            Linearity.LHalt(Linearity.LVar callResult))),
                    Linearity.LHalt(Linearity.LConst 3L))
        }
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        let hasFnApply = linearityContainsBuiltin "fn_apply" rewritten.Main
        let hasDirectClosureCall =
            linearityExprExists
                (function
                    | Linearity.LJsClosureCall _ | Linearity.LInternalClosureCall _ | Linearity.LFSharpClosureCall _ -> true
                    | _ -> false)
                rewritten.Main
        if hasFnApply && not hasDirectClosureCall then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message = sprintf "fn_apply=%b directClosureCall=%b" hasFnApply hasDirectClosureCall
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityAwaitResumeCapturesVisibleAsyncRejectByOrigin () =
    let name = "await resume captures visible async reject by origin"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let outer = Id.gen "osrOuter"
        let target = Id.gen "osrTarget"
        let envParam = Id.gen "env"
        let asyncReject = Id.gen "osrAsyncReject"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let asyncResolve = Id.gen "osrAsyncResolve"
        let promise = Id.gen "osrPromise"
        let awaitVar = Id.gen "osrAwait"
        let targetBody =
            Linearity.LLetAwait(
                awaitVar,
                Linearity.LVar promise,
                asyncPromise,
                target,
                Linearity.LHalt(Linearity.LVar awaitVar))
        let prog = {
            Linearity.Functions = []
            Linearity.Main =
                Linearity.LLetCont(
                    outer,
                    [asyncReject],
                    Linearity.OneShot,
                    Linearity.LLetCont(
                        target,
                        [envParam],
                        Linearity.AwaitResume,
                        targetBody,
                        Linearity.LLetMakeClosure(
                            target,
                            target,
                            [Linearity.LVar asyncPromise; Linearity.LVar asyncResolve; Linearity.LVar promise],
                            Linearity.LHalt(Linearity.LConst 3L))),
                    Linearity.LHalt(Linearity.LConst 3L))
        }
        Js.IR.FrameState.clear()
        Js.IR.FrameState.set asyncReject Js.IR.FrameState.FrameAsyncReject
        let infos = Linearity.collectAwaitResumeInfos prog
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        Js.IR.FrameState.clear()
        let descriptorHasAsyncReject =
            infos
            |> List.exists (fun info ->
                info.ContName = target
                && (info.ClosureCaptureOrigins |> List.exists ((=) Js.IR.FrameState.FrameAsyncReject)))
        let rec closureCapturesAsyncReject = function
            | Linearity.LLetMakeClosure(_, f, captures, _) when f = target ->
                captures |> List.exists (function Linearity.LVar id -> id = asyncReject | _ -> false)
            | Linearity.LLetVal(_, _, body)
            | Linearity.LLetPrim(_, _, _, body)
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
            | Linearity.LJsClosureCall(_, _, _, body) | Linearity.LInternalClosureCall(_, _, _, body) | Linearity.LFSharpClosureCall(_, _, _, body) -> closureCapturesAsyncReject body
            | Linearity.LLetCont(_, _, _, contBody, body) -> closureCapturesAsyncReject contBody || closureCapturesAsyncReject body
            | Linearity.LIfJsBool(_, thn, els) | Linearity.LIfRawBool(_, thn, els) -> closureCapturesAsyncReject thn || closureCapturesAsyncReject els
            | Linearity.LTry(body, catches, catchAll) ->
                closureCapturesAsyncReject body
                || (catches |> List.exists (fun (_, _, handler) -> closureCapturesAsyncReject handler))
                || (catchAll |> Option.exists closureCapturesAsyncReject)
            | Linearity.LAppCont _ | Linearity.LThrow _ | Linearity.LRethrow _ | Linearity.LHalt _ -> false
        let closureHasAsyncReject = closureCapturesAsyncReject rewritten.Main
        let hasFnApply = linearityContainsBuiltin "fn_apply" rewritten.Main
        let hasRawPromiseReject = linearityContainsBuiltin "promise_reject" rewritten.Main
        if descriptorHasAsyncReject && closureHasAsyncReject && hasFnApply && not hasRawPromiseReject then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message =
                sprintf
                    "descriptorReject=%b closureReject=%b fnApply=%b rawPromiseReject=%b"
                    descriptorHasAsyncReject
                    closureHasAsyncReject
                    hasFnApply
                    hasRawPromiseReject
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityAwaitResumeSynthesizesEnvForRequiredCapture () =
    let name = "await resume synthesizes env for required capture"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let outer = Id.gen "osrOuter"
        let target = Id.gen "osrTarget"
        let asyncReject = Id.gen "osrAsyncReject"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let asyncResolve = Id.gen "osrAsyncResolve"
        let promise = Id.gen "osrPromise"
        let awaitVar = Id.gen "osrAwait"
        let targetBody =
            Linearity.LLetAwait(
                awaitVar,
                Linearity.LVar promise,
                asyncPromise,
                target,
                Linearity.LHalt(Linearity.LVar awaitVar))
        let prog = {
            Linearity.Functions = []
            Linearity.Main =
                Linearity.LLetCont(
                    outer,
                    [asyncReject],
                    Linearity.OneShot,
                    Linearity.LLetCont(
                        target,
                        [],
                        Linearity.AwaitResume,
                        targetBody,
                        Linearity.LLetMakeClosure(
                            target,
                            target,
                            [Linearity.LVar asyncPromise; Linearity.LVar asyncResolve; Linearity.LVar promise],
                            Linearity.LHalt(Linearity.LConst 3L))),
                    Linearity.LHalt(Linearity.LConst 3L))
        }
        Js.IR.FrameState.clear()
        Js.IR.FrameState.set asyncReject Js.IR.FrameState.FrameAsyncReject
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        let mutable targetEnvParam = None
        let mutable envGetSlot = None
        let mutable closureSlot = None
        let rec walk expr =
            match expr with
            | Linearity.LLetCont(n, pars, Linearity.AwaitResume, contBody, body) when n = target ->
                match pars with
                | envParam :: _ ->
                    match Js.IR.FrameState.tryGet envParam with
                    | Some Js.IR.FrameState.FrameEnv -> targetEnvParam <- Some envParam
                    | _ -> ()
                | [] -> ()
                walk contBody
                walk body
            | Linearity.LLetMakeClosure(_, f, captures, body) when f = target ->
                closureSlot <-
                    captures
                    |> List.tryFindIndex (function Linearity.LVar id -> id = asyncReject | _ -> false)
                walk body
            | Linearity.LLetEnvGet(v, env, slot, body) when v = asyncReject ->
                match targetEnvParam with
                | Some envParam when env = envParam -> envGetSlot <- Some slot
                | _ -> ()
                walk body
            | Linearity.LLetVal(_, _, body)
            | Linearity.LLetPrim(_, _, _, body)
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
            | Linearity.LJsClosureCall(_, _, _, body) | Linearity.LInternalClosureCall(_, _, _, body) | Linearity.LFSharpClosureCall(_, _, _, body) -> walk body
            | Linearity.LLetCont(_, _, _, contBody, body) ->
                walk contBody
                walk body
            | Linearity.LIfJsBool(_, thn, els) | Linearity.LIfRawBool(_, thn, els) ->
                walk thn
                walk els
            | Linearity.LTry(body, catches, catchAll) ->
                walk body
                catches |> List.iter (fun (_, _, handler) -> walk handler)
                catchAll |> Option.iter walk
            | Linearity.LAppCont _ | Linearity.LThrow _ | Linearity.LRethrow _ | Linearity.LHalt _ -> ()
        walk rewritten.Main
        let ok =
            match targetEnvParam, envGetSlot, closureSlot with
            | Some _, Some envSlot, Some capSlot -> envSlot = capSlot
            | _ -> false
        Js.IR.FrameState.clear()
        if ok then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message = sprintf "envParam=%b envGetSlot=%A closureSlot=%A" targetEnvParam.IsSome envGetSlot closureSlot
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityAwaitResumePropagatesRequiredCaptureThroughEscapingBoundary () =
    let name = "await resume propagates capture through escaping boundary"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let outer = Id.gen "osrOuter"
        let loop = Id.gen "osrLoop"
        let target = Id.gen "osrTarget"
        let loopEnv = Id.gen "env"
        let targetEnv = Id.gen "env"
        let asyncReject = Id.gen "osrAsyncReject"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let asyncResolve = Id.gen "osrAsyncResolve"
        let promise = Id.gen "osrPromise"
        let awaitVar = Id.gen "osrAwait"
        let targetBody =
            Linearity.LLetAwait(
                awaitVar,
                Linearity.LVar promise,
                asyncPromise,
                target,
                Linearity.LHalt(Linearity.LVar awaitVar))
        let prog = {
            Linearity.Functions = []
            Linearity.Main =
                Linearity.LLetCont(
                    outer,
                    [asyncReject],
                    Linearity.OneShot,
                    Linearity.LLetCont(
                        loop,
                        [loopEnv],
                        Linearity.Escaping,
                        Linearity.LLetCont(
                            target,
                            [targetEnv],
                            Linearity.AwaitResume,
                            targetBody,
                            Linearity.LLetMakeClosure(
                                target,
                                target,
                                [Linearity.LVar loop; Linearity.LVar asyncPromise; Linearity.LVar promise],
                                Linearity.LHalt(Linearity.LConst 3L))),
                        Linearity.LLetMakeClosure(
                            loop,
                            loop,
                            [Linearity.LVar asyncPromise; Linearity.LVar asyncResolve; Linearity.LVar promise],
                            Linearity.LHalt(Linearity.LConst 3L))),
                    Linearity.LHalt(Linearity.LConst 3L))
        }
        Js.IR.FrameState.clear()
        Js.IR.FrameState.set asyncReject Js.IR.FrameState.FrameAsyncReject
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        let mutable loopCaptureSlot = None
        let mutable loopEnvGetSlot = None
        let mutable targetCapturesReject = false
        let rec walk inLoop expr =
            match expr with
            | Linearity.LLetCont(n, _, Linearity.Escaping, contBody, body) when n = loop ->
                walk true contBody
                walk inLoop body
            | Linearity.LLetMakeClosure(_, f, captures, body) when f = loop ->
                loopCaptureSlot <-
                    captures
                    |> List.tryFindIndex (function Linearity.LVar id -> id = asyncReject | _ -> false)
                walk inLoop body
            | Linearity.LLetMakeClosure(_, f, captures, body) when f = target ->
                targetCapturesReject <-
                    captures |> List.exists (function Linearity.LVar id -> id = asyncReject | _ -> false)
                walk inLoop body
            | Linearity.LLetEnvGet(v, env, slot, body) when inLoop && v = asyncReject && env = loopEnv ->
                loopEnvGetSlot <- Some slot
                walk inLoop body
            | Linearity.LLetVal(_, _, body)
            | Linearity.LLetPrim(_, _, _, body)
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
            | Linearity.LJsClosureCall(_, _, _, body) | Linearity.LInternalClosureCall(_, _, _, body) | Linearity.LFSharpClosureCall(_, _, _, body) -> walk inLoop body
            | Linearity.LLetCont(_, _, _, contBody, body) ->
                walk inLoop contBody
                walk inLoop body
            | Linearity.LIfJsBool(_, thn, els) | Linearity.LIfRawBool(_, thn, els) ->
                walk inLoop thn
                walk inLoop els
            | Linearity.LTry(body, catches, catchAll) ->
                walk inLoop body
                catches |> List.iter (fun (_, _, handler) -> walk inLoop handler)
                catchAll |> Option.iter (walk inLoop)
            | Linearity.LAppCont _ | Linearity.LThrow _ | Linearity.LRethrow _ | Linearity.LHalt _ -> ()
        walk false rewritten.Main
        let ok =
            match loopCaptureSlot, loopEnvGetSlot with
            | Some captureSlot, Some envSlot -> captureSlot = envSlot && targetCapturesReject
            | _ -> false
        Js.IR.FrameState.clear()
        if ok then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message = sprintf "loopCaptureSlot=%A loopEnvGetSlot=%A targetCapturesReject=%b" loopCaptureSlot loopEnvGetSlot targetCapturesReject
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityEscapingPlainAwaitDoesNotRequestAsyncRejectCapture () =
    let name = "escaping plain await does not request async reject capture"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let outer = Id.gen "osrOuter"
        let loop = Id.gen "osrLoop"
        let loopEnv = Id.gen "env"
        let asyncReject = Id.gen "osrAsyncReject"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let promise = Id.gen "osrPromise"
        let awaitVar = Id.gen "osrAwait"
        let resume = Id.gen "osrResume"
        let prog = {
            Linearity.Functions = []
            Linearity.Main =
                Linearity.LLetCont(
                    outer,
                    [asyncReject],
                    Linearity.OneShot,
                    Linearity.LLetCont(
                        loop,
                        [loopEnv],
                        Linearity.Escaping,
                        Linearity.LLetAwait(
                            awaitVar,
                            Linearity.LVar promise,
                            asyncPromise,
                            resume,
                            Linearity.LHalt(Linearity.LVar awaitVar)),
                        Linearity.LLetMakeClosure(
                            loop,
                            loop,
                            [Linearity.LVar asyncPromise; Linearity.LVar promise],
                            Linearity.LHalt(Linearity.LConst 3L))),
                    Linearity.LHalt(Linearity.LConst 3L))
        }
        Js.IR.FrameState.clear()
        Js.IR.FrameState.set asyncReject Js.IR.FrameState.FrameAsyncReject
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        let loopCapturesReject, loopLoadsReject =
            match rewritten.Main with
            | Linearity.LLetCont(
                _,
                _,
                Linearity.OneShot,
                Linearity.LLetCont(
                    n,
                    _,
                    Linearity.Escaping,
                    contBody,
                    Linearity.LLetMakeClosure(_, f, captures, _)),
                _) when n = loop && f = loop ->
                let capturesReject = captures |> List.exists (function Linearity.LVar id -> id = asyncReject | _ -> false)
                let loadsReject =
                    match contBody with
                    | Linearity.LLetEnvGet(v, env, _, _) when v = asyncReject && env = loopEnv -> true
                    | _ -> false
                capturesReject, loadsReject
            | _ -> true, true
        Js.IR.FrameState.clear()
        if not loopCapturesReject && not loopLoadsReject then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message = sprintf "loopCapturesReject=%b loopLoadsReject=%b" loopCapturesReject loopLoadsReject
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityAwaitResumePayloadlessThrowRejectsOriginalValue () =
    let name = "await resume payloadless throw keeps rejected value"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let outer = Id.gen "osrOuter"
        let target = Id.gen "osrTarget"
        let rejected = Id.gen "osrRejected"
        let envParam = Id.gen "env"
        let asyncReject = Id.gen "osrAsyncReject"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let promise = Id.gen "osrPromise"
        let awaitVar = Id.gen "osrAwait"
        let targetBody =
            Linearity.LLetCont(
                rejected,
                [],
                Linearity.OneShot,
                Linearity.LThrow(-1, [Linearity.LConst 0L]),
                Linearity.LLetAwait(
                    awaitVar,
                    Linearity.LVar promise,
                    asyncPromise,
                    target,
                    Linearity.LHalt(Linearity.LVar awaitVar)))
        let prog = {
            Linearity.Functions = []
            Linearity.Main =
                Linearity.LLetCont(
                    outer,
                    [asyncReject],
                    Linearity.OneShot,
                    Linearity.LLetCont(
                        target,
                        [envParam],
                        Linearity.AwaitResume,
                        targetBody,
                        Linearity.LLetMakeClosure(
                            target,
                            target,
                            [Linearity.LVar asyncPromise; Linearity.LVar promise],
                            Linearity.LHalt(Linearity.LConst 3L))),
                    Linearity.LHalt(Linearity.LConst 3L))
        }
        Js.IR.FrameState.clear()
        Js.IR.FrameState.set asyncReject Js.IR.FrameState.FrameAsyncReject
        Js.IR.FrameState.setAwaitRejectedContinuation awaitVar rejected
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        Js.IR.FrameState.clear()
        let rec fnApplyUsesConstArg valueConsts arrayConsts expr =
            let continueWith = fnApplyUsesConstArg valueConsts arrayConsts
            match expr with
            | Linearity.LLetVal(v, Linearity.LConst bits, body) ->
                fnApplyUsesConstArg (Map.add v bits valueConsts) arrayConsts body
            | Linearity.LLetPrim(_, Linearity.LBuiltin "fn_apply", [_; _; Linearity.LVar arr], body) ->
                match Map.tryFind arr arrayConsts with
                | Some (Some _) -> true
                | _ -> continueWith body
            | Linearity.LLetVal(_, _, body)
            | Linearity.LLetPrim(_, _, _, body)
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
            | Linearity.LLetJsNewObject(_, _, body)
            | Linearity.LLetFuncAddr(_, _, body)
            | Linearity.LLetICGet(_, _, _, _, body)
            | Linearity.LLetAwait(_, _, _, _, body)
            | Linearity.LCall(_, _, _, body)
            | Linearity.LCallIndirect(_, _, _, body)
            | Linearity.LJsClosureCall(_, _, _, body) | Linearity.LInternalClosureCall(_, _, _, body) | Linearity.LFSharpClosureCall(_, _, _, body) -> continueWith body
            | Linearity.LLetJsNewArray(arr, [Linearity.LConst bits], body) ->
                fnApplyUsesConstArg valueConsts (Map.add arr (Some bits) arrayConsts) body
            | Linearity.LLetJsNewArray(arr, [Linearity.LVar id], body) ->
                let constArg = Map.tryFind id valueConsts
                fnApplyUsesConstArg valueConsts (Map.add arr constArg arrayConsts) body
            | Linearity.LLetJsNewArray(_, _, body) -> continueWith body
            | Linearity.LLetCont(_, _, _, contBody, body) -> continueWith contBody || continueWith body
            | Linearity.LIfJsBool(_, thn, els) | Linearity.LIfRawBool(_, thn, els) -> continueWith thn || continueWith els
            | Linearity.LTry(body, catches, catchAll) ->
                continueWith body
                || (catches |> List.exists (fun (_, _, handler) -> continueWith handler))
                || (catchAll |> Option.exists continueWith)
            | Linearity.LAppCont _ | Linearity.LThrow _ | Linearity.LRethrow _ | Linearity.LHalt _ -> false
        let hasFnApply = linearityContainsBuiltin "fn_apply" rewritten.Main
        let usesConst = fnApplyUsesConstArg Map.empty Map.empty rewritten.Main
        if hasFnApply && not usesConst then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message = sprintf "fnApply=%b constRejectArg=%b" hasFnApply usesConst
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityAwaitResumeBranchesFreshenContinuationBodies () =
    let name = "await OSR branches freshen continuation bodies"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let target = Id.gen "osrTarget"
        let rejected = Id.gen "osrRejected"
        let rejectedInner = Id.gen "osrRejectedInner"
        let fulfilledInner = Id.gen "osrFulfilledInner"
        let exnValue = Id.gen "osrExnValue"
        let fulfilledValue = Id.gen "osrFulfilledValue"
        let awaitVar = Id.gen "osrAwait"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let resumeCont = Id.gen "osrResumeCont"
        let targetBody =
            Linearity.LLetCont(
                rejected,
                [],
                Linearity.OneShot,
                Linearity.LLetPrim(
                    exnValue,
                    Linearity.LBuiltin "load_exn_value",
                    [],
                    Linearity.LLetCont(
                        rejectedInner,
                        [exnValue],
                        Linearity.OneShot,
                        Linearity.LHalt(Linearity.LVar exnValue),
                        Linearity.LAppCont(rejectedInner, [Linearity.LVar exnValue]))),
                Linearity.LLetAwait(
                    awaitVar,
                    Linearity.LConst 3L,
                    asyncPromise,
                    resumeCont,
                    Linearity.LLetCont(
                        fulfilledInner,
                        [fulfilledValue],
                        Linearity.OneShot,
                        Linearity.LHalt(Linearity.LVar fulfilledValue),
                        Linearity.LAppCont(fulfilledInner, [Linearity.LVar awaitVar]))))
        let prog = {
            Linearity.Functions = []
            Linearity.Main = Linearity.LLetCont(target, [], Linearity.AwaitResume, targetBody, Linearity.LHalt(Linearity.LConst 3L))
        }
        Js.IR.FrameState.clear()
        Js.IR.FrameState.setAwaitRejectedContinuation awaitVar rejected
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        Js.IR.FrameState.clear()
        let rec collectContNames = function
            | Linearity.LLetCont(name, _, _, contBody, body) ->
                name :: (collectContNames contBody @ collectContNames body)
            | Linearity.LLetVal(_, _, body)
            | Linearity.LLetPrim(_, _, _, body)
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
            | Linearity.LJsClosureCall(_, _, _, body) | Linearity.LInternalClosureCall(_, _, _, body) | Linearity.LFSharpClosureCall(_, _, _, body) -> collectContNames body
            | Linearity.LIfJsBool(_, thn, els) | Linearity.LIfRawBool(_, thn, els) -> collectContNames thn @ collectContNames els
            | Linearity.LTry(body, catches, catchAll) ->
                collectContNames body
                @ (catches |> List.collect (fun (_, _, handler) -> collectContNames handler))
                @ (catchAll |> Option.map collectContNames |> Option.defaultValue [])
            | Linearity.LAppCont _ | Linearity.LThrow _ | Linearity.LRethrow _ | Linearity.LHalt _ -> []
        let awaitResumeBody =
            match rewritten.Main with
            | Linearity.LLetCont(n, _, Linearity.AwaitResume, contBody, _) when n = target -> Some contBody
            | _ -> None
        match awaitResumeBody with
        | Some contBody ->
            let duplicates =
                collectContNames contBody
                |> List.groupBy id
                |> List.filter (fun (_, items) -> items.Length > 1)
            if List.isEmpty duplicates then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                let message =
                    duplicates
                    |> List.map (fun (id, items) -> sprintf "%s:%d" (Id.toLabel id) items.Length)
                    |> String.concat ","
                results <- results @ [{ Name = name; Passed = false; Message = "duplicate continuation bodies: " + message }]
                printfn "FAIL: duplicate continuation bodies: %s" message
        | None ->
            let message = "missing await-resume continuation"
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityAwaitResumeInlinesExternalOneShotContinuationChain () =
    let name = "await OSR inlines external one-shot continuation chain"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.IR.FrameState.clear()
        let target = Id.gen "osrTarget"
        let outer1 = Id.gen "osrOuter1"
        let outer2 = Id.gen "osrOuter2"
        let outer1Param = Id.gen "osrOuter1Param"
        let outer2Param = Id.gen "osrOuter2Param"
        let captured = Id.gen "osrCaptured"
        let awaitVar = Id.gen "osrAwait"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let resumeCont = Id.gen "osrResumeCont"
        let targetBody =
            Linearity.LLetAwait(
                awaitVar,
                Linearity.LConst 3L,
                asyncPromise,
                resumeCont,
                Linearity.LAppCont(outer1, [Linearity.LVar awaitVar]))
        let targetInstall =
            Linearity.LLetMakeClosure(target, target, [], Linearity.LHalt(Linearity.LVar target))
        let targetDef =
            Linearity.LLetCont(target, [], Linearity.AwaitResume, targetBody, targetInstall)
        let outer1Def =
            Linearity.LLetCont(
                outer1,
                [outer1Param],
                Linearity.OneShot,
                Linearity.LAppCont(outer2, [Linearity.LVar outer1Param]),
                targetDef)
        let outer2Def =
            Linearity.LLetCont(
                outer2,
                [outer2Param],
                Linearity.OneShot,
                Linearity.LHalt(Linearity.LVar captured),
                outer1Def)
        let prog = {
            Linearity.Functions = []
            Linearity.Main =
                Linearity.LLetVal(
                    captured,
                    Linearity.LConst 11L,
                    outer2Def)
        }
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        Js.IR.LowerToLowIR.lowerProgram rewritten true false |> ignore
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = true; Message = "" }]
        printfn "PASS"
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityPreservesMatchedCatchPop () =
    let name = "await OSR preserves matched catch pop"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        // A catch push/pop pair that both live in the resumed region must survive
        // the slice: the resumed frame still enters and leaves that handler.
        let target = Id.gen "osrTarget"
        let handler = Id.gen "osrHandler"
        let awaitVar = Id.gen "osrAwait"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let resumeCont = Id.gen "osrResumeCont"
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
                    Linearity.LPushCatch(
                        handler,
                        Linearity.LPopCatch(Linearity.LHalt(Linearity.LVar awaitVar)))))
        let prog = {
            Linearity.Functions = []
            Linearity.Main = Linearity.LLetCont(target, [], Linearity.AwaitResume, targetBody, Linearity.LHalt(Linearity.LConst 3L))
        }
        Js.IR.FrameState.clear()
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        Js.IR.FrameState.clear()
        let hasPush = linearityContainsPushCatch rewritten.Main
        let hasPop = linearityContainsPopCatch rewritten.Main
        if hasPush && hasPop then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message = sprintf "matched catch push/pop was not preserved: push=%b pop=%b" hasPush hasPop
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityDropsStaleCatchPop () =
    let name = "await OSR drops stale catch pop"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        // The matching push ran BEFORE the suspend, so it is not in the resumed
        // region. Replaying its pop would unwind a handler the resumed frame
        // never pushed, so the slice must drop it.
        let target = Id.gen "osrTarget"
        let awaitVar = Id.gen "osrAwait"
        let asyncPromise = Id.gen "osrAsyncPromise"
        let resumeCont = Id.gen "osrResumeCont"
        let targetBody =
            Linearity.LLetAwait(
                awaitVar,
                Linearity.LConst 3L,
                asyncPromise,
                resumeCont,
                Linearity.LPopCatch(Linearity.LHalt(Linearity.LVar awaitVar)))
        let prog = {
            Linearity.Functions = []
            Linearity.Main = Linearity.LLetCont(target, [], Linearity.AwaitResume, targetBody, Linearity.LHalt(Linearity.LConst 3L))
        }
        Js.IR.FrameState.clear()
        let rewritten = Linearity.makeAwaitResumeMicrotaskProgram prog
        Js.IR.FrameState.clear()
        if linearityContainsPopCatch rewritten.Main then
            results <- results @ [{ Name = name; Passed = false; Message = "stale catch pop was preserved" }]
            printfn "FAIL: stale catch pop was preserved"
        else
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLinearityAwaitResumeOutcomeParamAbi () =
    let name = "await OSR outcome params stay compact"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let findAwaitResumeParams target expr =
            let rec loop = function
                | Linearity.LLetCont(n, pars, Linearity.AwaitResume, _, _) when n = target -> Some pars
                | Linearity.LLetVal(_, _, body)
                | Linearity.LLetPrim(_, _, _, body)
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
                | Linearity.LJsClosureCall(_, _, _, body) | Linearity.LInternalClosureCall(_, _, _, body) | Linearity.LFSharpClosureCall(_, _, _, body) -> loop body
                | Linearity.LLetCont(_, _, _, contBody, body) ->
                    match loop contBody with Some found -> Some found | None -> loop body
                | Linearity.LIfJsBool(_, thn, els) | Linearity.LIfRawBool(_, thn, els) ->
                    match loop thn with Some found -> Some found | None -> loop els
                | Linearity.LTry(body, catches, catchAll) ->
                    match loop body with
                    | Some found -> Some found
                    | None ->
                        catches
                        |> List.tryPick (fun (_, _, h) -> loop h)
                        |> Option.orElseWith (fun () -> catchAll |> Option.bind loop)
                | Linearity.LAppCont _ | Linearity.LThrow _ | Linearity.LRethrow _ | Linearity.LHalt _ -> None
            loop expr
        let makeProg target pars userParam =
            let awaitVar = Id.gen "osrAwait"
            let asyncPromise = Id.gen "osrAsyncPromise"
            let resumeCont = Id.gen "osrResumeCont"
            let resumeBody =
                match userParam with
                | Some user ->
                    let result = Id.gen "osrResult"
                    Linearity.LLetPrim(
                        result,
                        Linearity.LOp(Js.IR.Types.IAdd Js.IR.Types.W64),
                        [Linearity.LVar awaitVar; Linearity.LVar user],
                        Linearity.LHalt(Linearity.LVar result))
                | None ->
                    Linearity.LHalt(Linearity.LVar awaitVar)
            {
                Linearity.Functions = []
                Linearity.Main =
                    Linearity.LLetCont(
                        target,
                        pars,
                        Linearity.AwaitResume,
                        Linearity.LLetAwait(awaitVar, Linearity.LConst 3L, asyncPromise, resumeCont, resumeBody),
                        Linearity.LHalt(Linearity.LConst 3L))
            }
        let isEnvParam p =
            match Js.IR.FrameState.tryGet p with
            | Some Js.IR.FrameState.FrameEnv -> true
            | _ -> false
        let noEnvTarget = Id.gen "osrTarget"
        let noEnvUser = Id.gen "osrUser"
        Js.IR.FrameState.clear()
        Js.IR.FrameState.set noEnvUser (Js.IR.FrameState.FrameEval 0)
        let noEnvRewritten = Linearity.makeAwaitResumeMicrotaskProgram (makeProg noEnvTarget [noEnvUser] (Some noEnvUser))
        let envTarget = Id.gen "osrTarget"
        let envParam = Id.gen "env"
        let envUser = Id.gen "osrUser"
        Js.IR.FrameState.set envParam Js.IR.FrameState.FrameEnv
        Js.IR.FrameState.set envUser (Js.IR.FrameState.FrameEval 1)
        let envRewritten = Linearity.makeAwaitResumeMicrotaskProgram (makeProg envTarget [envParam; envUser] (Some envUser))
        match findAwaitResumeParams noEnvTarget noEnvRewritten.Main, findAwaitResumeParams envTarget envRewritten.Main with
        | Some [noEnvEnv; noEnvState; noEnvValue], Some [envParam'; envState; envValue] when
            isEnvParam noEnvEnv
            && noEnvEnv <> noEnvUser
            && noEnvState <> noEnvUser
            && noEnvValue <> noEnvUser
            && noEnvState <> noEnvValue
            && envParam' = envParam
            && envState <> envParam
            && envState <> envUser
            && envValue <> envParam
            && envValue <> envUser
            && envState <> envValue ->
            Js.IR.FrameState.clear()
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        | noEnvPars, envPars ->
            Js.IR.FrameState.clear()
            let message = sprintf "unexpected params noEnv=%A env=%A" noEnvPars envPars
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        Js.IR.FrameState.clear()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testLoweredAwaitResumeClosureCarriesEnvCallMeta () =
    let name = "lowered await resume closure carries env call meta"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let target = Id.gen "osrTarget"
        let envParam = Id.gen "env"
        let stateParam = Id.gen "osrState"
        let valueParam = Id.gen "osrValue"
        let prog = {
            Linearity.Functions = []
            Linearity.Main =
                Linearity.LLetCont(
                    target,
                    [envParam; stateParam; valueParam],
                    Linearity.AwaitResume,
                    Linearity.LHalt(Linearity.LVar valueParam),
                    Linearity.LLetMakeClosure(target, target, [], Linearity.LHalt(Linearity.LVar target)))
        }
        let rec callMetaStores = function
            | Low.HeapStore(_, _, offset, Low.Lit value, body) when offset = Js.IR.LowerToLowIR.ClosureLayout.CallMetaOffset ->
                value :: callMetaStores body
            | Low.LetAtom(_, _, body)
            | Low.LetPrim(_, _, _, body)
            | Low.Call(_, _, _, body)
            | Low.CallIndirect(_, _, _, body)
            | Low.CallDirect(_, _, _, body)
            | Low.JsCall(_, _, _, _, body)
            | Low.JsCallIndirect(_, _, _, _, body)
            | Low.LetAllocPtr(_, body)
            | Low.SetAllocPtr(_, body)
            | Low.LetLoad(_, _, _, body)
            | Low.Store(_, _, _, body)
            | Low.LetPtrAdd(_, _, _, body)
            | Low.LetHeapLoad(_, _, _, _, body)
            | Low.HeapStore(_, _, _, _, body)
            | Low.LetICGet(_, _, _, _, body)
            | Low.LetJsArgCount(_, body)
            | Low.LetJsArgsBase(_, body)
            | Low.LetJsPropGet(_, _, _, body)
            | Low.LetJsPropGetDyn(_, _, _, body)
            | Low.JsPropSet(_, _, _, body)
            | Low.JsPropSetDyn(_, _, _, body)
            | Low.LetJsArrayGet(_, _, _, body)
            | Low.JsArraySet(_, _, _, body)
            | Low.LetJsNewArray(_, _, body)
            | Low.LetJsNewObject(_, _, body)
            | Low.LetFuncAddr(_, _, body)
            | Low.Label(_, body)
            | Low.PushCatch(_, body)
            | Low.PopCatch(body) ->
                callMetaStores body
            | Low.CaseJsBool(_, thn, els) | Low.CaseRawBool(_, thn, els) ->
                callMetaStores thn @ callMetaStores els
            | Low.MultiLabel blocks ->
                blocks |> List.collect (fun (_, _, body) -> callMetaStores body)
            | Low.Loop(_, _, _, body, after) ->
                callMetaStores body @ callMetaStores after
            | Low.PushCatchFrame(_, _, body, after) ->
                callMetaStores body @ callMetaStores after
            | Low.Return _
            | Low.Goto _
            | Low.Throw _
            | Low.ThrowWithUnwind _ ->
                []
        let lowered = Js.IR.LowerToLowIR.lowerProgram prog true false
        let expectedPayload = (2L <<< 1) ||| 1L
        let expectedCallMeta = ((-(expectedPayload + 1L)) <<< 3) ||| 1L
        let metas = callMetaStores lowered.Main
        if List.contains expectedCallMeta metas then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message = sprintf "expected env call meta %d in %A" expectedCallMeta metas
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testJsIrAwaitCatchControlOrdinals () =
    let name = "JSIR await catch controls use canonical ordinals"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let source = """
        async function canonical(a, b) {
          try {
            return (1 + await a) + (2 + await b);
          } catch (e) {
            return e;
          }
        }
        """
        let ast = Js.Lang.Parser.parse source
        let jsir = Js.Compile.JsAstToJsIR.compileProgram ast
        let sitesByFunction = Js.Compile.JsIRFrameState.collectAwaitSites jsir
        match Map.tryFind "canonical" sitesByFunction with
        | Some sites ->
            let catchControls =
                sites
                |> List.map (fun site ->
                    site.Safepoint.ControlStack
                    |> List.choose (function Js.IR.FrameState.FrameCatch slot -> Some slot | _ -> None))
            if sites.Length = 2 && catchControls = [[0]; [0]] then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                let message = sprintf "expected two await sites with catch[0], got count=%d controls=%A" sites.Length catchControls
                results <- results @ [{ Name = name; Passed = false; Message = message }]
                printfn "FAIL: %s" message
        | None ->
            results <- results @ [{ Name = name; Passed = false; Message = "missing canonical function sites" }]
            printfn "FAIL: missing canonical function sites"
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testJsIrAwaitCatchDoesNotCatchOwnHandler () =
    let name = "JSIR await catch control excludes catch body"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let source = """
        async function canonical(a, b) {
          try {
            return await a;
          } catch (e) {
            return await b;
          }
        }
        """
        let ast = Js.Lang.Parser.parse source
        let jsir = Js.Compile.JsAstToJsIR.compileProgram ast
        let sitesByFunction = Js.Compile.JsIRFrameState.collectAwaitSites jsir
        match Map.tryFind "canonical" sitesByFunction with
        | Some [trySite; catchSite] ->
            let tryControls =
                trySite.Safepoint.ControlStack
                |> List.choose (function Js.IR.FrameState.FrameCatch slot -> Some slot | _ -> None)
            let catchControls =
                catchSite.Safepoint.ControlStack
                |> List.choose (function Js.IR.FrameState.FrameCatch slot -> Some slot | _ -> None)
            if tryControls = [0] && catchControls = [] then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                let message = sprintf "expected try catch[0] and handler no self-catch, got try=%A handler=%A" tryControls catchControls
                results <- results @ [{ Name = name; Passed = false; Message = message }]
                printfn "FAIL: %s" message
        | Some sites ->
            let message = sprintf "expected two sites, got %d" sites.Length
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
        | None ->
            results <- results @ [{ Name = name; Passed = false; Message = "missing canonical function sites" }]
            printfn "FAIL: missing canonical function sites"
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testJsIrAwaitMetadataMatchesByFunctionIdentity () =
    let name = "JSIR await metadata matches function identity"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let source = """
        async function optionalCallAwait(p) {
          class Sender {
            async send(cb) {
              var f = { text: async function() { return await p; } };
              cb?.(await f.text());
              return 'sent';
            }
          }
          var got = '';
          var result = await (new Sender()).send(function(v) { got = v; });
          return result + ':' + got;
        }
        """
        let ast = Js.Lang.Parser.parse source
        let jsir = Js.Compile.JsAstToJsIR.compileProgram ast
        let scopes = Js.Compile.JsIRFrameState.collectFunctionFrameMetadataScopesForCps jsir
        let sitesByFunction = Js.Compile.JsIRFrameState.collectAwaitSites jsir
        let sites =
            sitesByFunction
            |> Seq.collect (fun kv -> kv.Value)
            |> Seq.sortBy (fun site -> site.SiteId)
            |> Seq.toList
        // Every safepoint is attributed to the JsIR FuncId that actually owns it.
        let scopeOwners =
            scopes
            |> List.collect (fun scope ->
                scope.AwaitSafepoints |> List.map (fun sp -> sp.SiteId, Some scope.FuncId, sp.Pending))
            |> List.sortBy (fun (siteId, _, _) -> siteId)
        let expectedOwners =
            sites |> List.map (fun site -> site.SiteId, site.FunctionOrdinal, site.Safepoint.Pending)
        Js.IR.FrameState.seedFunctionFrameMetadataScopes scopes
        // Lookup is by site id, so each site resolves to its own frame regardless of
        // which scope is current and of any walk/emission order.
        let resolved =
            sites
            |> List.map (fun site ->
                Js.IR.FrameState.enterFunctionFrameMetadataScope [site.SiteId]
                Js.IR.FrameState.tryAwaitSafepointForSite site.SiteId
                |> Option.map (fun sp -> sp.SiteId, sp.Pending))
        let expectedResolved = sites |> List.map (fun site -> Some(site.SiteId, site.Safepoint.Pending))
        // A single emitted body may never carry sites of two different JsIR functions.
        let siteOfEachFunction =
            sites
            |> List.groupBy (fun site -> site.FunctionOrdinal)
            |> List.map (fun (_, group) -> (List.head group).SiteId)
        let crossFunctionRejected =
            match siteOfEachFunction with
            | a :: b :: _ ->
                try
                    Js.IR.FrameState.enterFunctionFrameMetadataScope [a; b]
                    false
                with _ -> true
            | _ -> false
        Js.IR.FrameState.clearSeededMetadata()
        if scopeOwners = expectedOwners && resolved = expectedResolved && crossFunctionRejected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message =
                sprintf
                    "owners=%A expected=%A resolved=%A expectedResolved=%A crossFunctionRejected=%b"
                    scopeOwners expectedOwners resolved expectedResolved crossFunctionRejected
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        Js.IR.FrameState.clearSeededMetadata()
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testJsIrAwaitSitesHaveCanonicalFunctionOrdinals () =
    let name = "JSIR await sites carry canonical function ordinals"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let source = """
        var f = async function(a) { return await a; };
        var box = { m: async function(b) { return await b; } };
        """
        let ast = Js.Lang.Parser.parse source
        let jsir = Js.Compile.JsAstToJsIR.compileProgram ast
        let sites =
            Js.Compile.JsIRFrameState.collectAwaitSites jsir
            |> Seq.collect (fun kv -> kv.Value)
            |> Seq.sortBy (fun site -> site.SiteId)
            |> Seq.toList
        let ordinals = sites |> List.choose (fun site -> site.FunctionOrdinal)
        if sites.Length = 2 && ordinals = [1; 2] then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let message =
                sprintf
                    "expected two canonical function ordinals [1;2], got sites=%A"
                    (sites |> List.map (fun site -> site.SiteId, site.FunctionName, site.FunctionOrdinal, site.Ordinal))
            results <- results @ [{ Name = name; Passed = false; Message = message }]
            printfn "FAIL: %s" message
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private testJsIrNonScopingSeqKeepsClassDesugarInFunctionScope () =
    let name = "JSIR SSeq class desugar stays function-scoped"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let source = """
        async function optionalCallAwait(p) {
          class Sender {
            async send() {
              return await p;
            }
          }
          var result = await (new Sender()).send();
          return result;
        }
        """
        let ast = Js.Lang.Parser.parse source
        let jsir = Js.Compile.JsAstToJsIR.compileProgram ast
        let optionalFn =
            jsir.Body
            |> List.tryPick (function
                | JIR.SFunctionDecl("optionalCallAwait", fn) -> Some fn
                | _ -> None)
        let isSenderDecl = function
            | JIR.SFunctionDecl("Sender", _) -> true
            | _ -> false
        match optionalFn with
        | Some fn ->
            let hasArtificialSenderBlock =
                fn.Body
                |> List.exists (function
                    | JIR.SBlock body -> body |> List.exists isSenderDecl
                    | _ -> false)
            let hasSameScopeSender =
                fn.Body |> List.exists isSenderDecl
            let hasLaterResultDecl =
                fn.Body
                |> List.exists (function
                    | JIR.SVarDecl decls -> decls |> List.exists (fun decl -> decl.Name = "result")
                    | _ -> false)
            if hasSameScopeSender && hasLaterResultDecl && not hasArtificialSenderBlock then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                let message =
                    sprintf
                        "expected Sender and result at function scope, got sameScope=%b result=%b artificialBlock=%b body=%A"
                        hasSameScopeSender
                        hasLaterResultDecl
                        hasArtificialSenderBlock
                        (fn.Body |> List.map (function
                            | JIR.SFunctionDecl(n, _) -> "fn:" + n
                            | JIR.SVarDecl decls -> "var:" + (decls |> List.map (fun d -> d.Name) |> String.concat ",")
                            | JIR.SBlock body -> sprintf "block:%d" body.Length
                            | other -> sprintf "%A" other))
                results <- results @ [{ Name = name; Passed = false; Message = message }]
                printfn "FAIL: %s" message
        | None ->
            results <- results @ [{ Name = name; Passed = false; Message = "missing optionalCallAwait" }]
            printfn "FAIL: missing optionalCallAwait"
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private withBaselineAwaitOsrEnv (forceDefer: bool) (work: unit -> string) =
    let envKeys =
        [ "JS_BASELINE_V4"
          "JS_BASELINE_V4_FAIL_UNSUPPORTED"
          "JS_BASELINE_AWAIT_OSR_SCAFFOLD"
          "JS_BASELINE_OSR_PROMISE_RESUME_SCAFFOLD"
          "JS_BASELINE_V4_DEFER_BODIES"
          "JS_BASELINE_V4_DEFER_BODY_THRESHOLD"
          "JS_BASELINE_EXEC_TIMEOUT_MS" ]
    let savedEnv = envKeys |> List.map (fun key -> key, System.Environment.GetEnvironmentVariable(key))
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_AWAIT_OSR_SCAFFOLD", "1")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_OSR_PROMISE_RESUME_SCAFFOLD", "1")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", if forceDefer then "1" else "0")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", null)
        System.Environment.SetEnvironmentVariable("JS_BASELINE_EXEC_TIMEOUT_MS", "30000")
        Js.Compile.Compile.useBaselineJIT <- true
        work()
    finally
        for key, value in savedEnv do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline

let private testBaselineAwaitOsrDescriptorsStayLazyForUnusedDeferredBody () =
    testNativeString
        "baseline await descriptors stay lazy for unused deferred body"
        (fun () ->
            withBaselineAwaitOsrEnv true (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                let filler = String.replicate 4000 "keep = keep + 1;\n"
                let code =
                    "var fired = 1; globalThis.__lazy_unused_async_seen = 'unset';\n" +
                    "async function unused(){ var keep = 0;\n" +
                    filler +
                    "var y = await Promise.resolve(1); return y + keep; }\n" +
                    "globalThis.__lazy_unused_async_seen = fired;"
                Js.Program.runPageScriptForEffects code
                let result = Js.Program.globalPropertyToString "__lazy_unused_async_seen"
                sprintf
                    "%s:%d:%d"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorCount())
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount())))
        "1:0:0"

let private testBaselineAwaitOsrDescriptorsMaterializeForInvokedAwait () =
    testNativeString
        "baseline await descriptors materialize for invoked await"
        (fun () ->
            withBaselineAwaitOsrEnv false (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                Js.Program.runToString
                    "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); globalThis.__lazy_osr_value = 'pending'; async function f(){ var x = 2; var y = await p; return x + y; } f().then(function(v){ globalThis.__lazy_osr_value = v; }); resolveP(5);"
                |> ignore
                let result = Js.Program.globalPropertyToString "__lazy_osr_value"
                sprintf
                    "%s:%b:%b"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorCount() > 0)
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)))
        "7:true:true"

let private testBaselineAwaitOsrAnonymousFunctionExpressionResumesByCanonicalOrdinal () =
    testNativeString
        "baseline await OSR anonymous function expression resumes by canonical ordinal"
        (fun () ->
            withBaselineAwaitOsrEnv false (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                Js.Program.runToString
                    ("var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                     "globalThis.__anonymous_osr_value = 'pending';\n" +
                     "var f = async function(){ var x = 2; var y = await p; return x + y; };\n" +
                     "f().then(function(v){ globalThis.__anonymous_osr_value = v; });\n" +
                     "resolveP(5);")
                |> ignore
                sprintf
                    "%s:%b:%b"
                    (Js.Program.globalPropertyToString "__anonymous_osr_value")
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorCount() > 0)
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)))
        "7:true:true"

let private testBaselineAwaitOsrOnlySuspendsPendingAwait () =
    testNativeString
        "baseline await OSR only suspends pending await"
        (fun () ->
            withBaselineAwaitOsrEnv false (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                Js.Program.runToString
                    ("var originalSetContinuation = Promise.__setContinuationAny;\n" +
                     "var continuationCalls = 0;\n" +
                     "Promise.__setContinuationAny = function(p, c) { continuationCalls = continuationCalls + 1; return originalSetContinuation.call(Promise, p, c); };\n" +
                     "globalThis.__resolved_await_osr_suspends = 'pending';\n" +
                     "async function f(){ var x = 2; var y = await Promise.resolve(5); return x + y; }\n" +
                     "f().then(function(v){ globalThis.__resolved_await_osr_suspends = v + ':' + continuationCalls; });")
                |> ignore
                sprintf
                    "%s:%b"
                    (Js.Program.globalPropertyToString "__resolved_await_osr_suspends")
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)))
        "7:0:true"

let private testBaselineAwaitOsrBuiltinCall4WordClearsOnProcessReset () =
    testNativeString
        "baseline await OSR builtin4 word clears on process reset"
        (fun () ->
            withBaselineAwaitOsrEnv false (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                Js.Program.runToString
                    "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); globalThis.__await_osr_recache = 'pending'; async function f(){ var x = 2; var y = await p; return x + y; } f().then(function(v){ globalThis.__await_osr_recache = v; }); resolveP(5);"
                |> ignore
                let before = Js.Compile.BaselineV4.builtinCall4WordAddressForTesting()
                Js.Compile.BaselineV4.resetProcessLocalCachesForTesting()
                let after = Js.Compile.BaselineV4.builtinCall4WordAddressForTesting()
                sprintf "%s:%b:%b"
                    (Js.Program.globalPropertyToString "__await_osr_recache")
                    (before <> 0L)
                    (after = 0L)))
        "7:true:true"

let private testBaselineAwaitOsrLowSettleUsesContextReactionDrain () =
    testNativeString
        "baseline await OSR low settle uses context reaction drain"
        (fun () ->
            withBaselineAwaitOsrEnv false (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                Js.Program.runToString
                    ("var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                     "globalThis.__await_osr_context_drain = 'pending';\n" +
                     "async function f(){ var x = 2; var y = await p; return x + y; }\n" +
                     "f().then(function(v){ globalThis.__await_osr_context_drain = v; });\n" +
                     "resolveP(5);")
                |> ignore
                let result = Js.Program.globalPropertyToString "__await_osr_context_drain"
                sprintf
                    "%s:%b:%b"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorCount() > 0)
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)))
        "7:true:true"

let private testBaselineAwaitOsrDescriptorsMaterializePerCanonicalAwaitSite () =
    testNativeString
        "baseline await descriptors materialize per canonical await site"
        (fun () ->
            withBaselineAwaitOsrEnv false (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                Js.Program.runToString
                    "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var r2; var p2 = new Promise(function(resolve){ r2 = resolve; }); async function f(){ var a = await p1; var b = await p2; return a * 10 + b; } f().then(function(v){ globalThis.__canonical_site_resume = v; }); r1(2); r2(3);"
                |> ignore
                let result = Js.Program.globalPropertyToString "__canonical_site_resume"
                let descriptors = Js.Compile.BaselineOsr.getAwaitResumeDescriptorsSnapshotForTesting()
                let maxUserParams =
                    descriptors
                    |> List.map (fun descriptor -> descriptor.ContinuationUserParamCount)
                    |> List.sortDescending
                    |> List.tryHead
                    |> Option.defaultValue 0
                let siteIds =
                    descriptors
                    |> List.choose (fun descriptor -> descriptor.CanonicalSiteId)
                    |> List.sort
                    |> List.map string
                    |> String.concat ","
                let ordinals =
                    descriptors
                    |> List.choose (fun descriptor -> descriptor.CanonicalSiteOrdinal)
                    |> List.sort
                    |> List.map string
                    |> String.concat ","
                sprintf
                    "%s:%d:%d:%b:%s:%s"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorCount())
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount())
                    (maxUserParams <= 2)
                    siteIds
                    ordinals))
        "23:2:2:true:1,2:0,1"

let private testBaselineEntryClearsStalePendingExceptionBeforeDeferredHoist () =
    testNativeString
        "baseline entry clears stale pending exception before deferred hoist"
        (fun () ->
            withBaselineAwaitOsrEnv true (fun () ->
                Js.Runtime.Context.writeCtx64
                    (int Js.Runtime.Context.ContextOffsets.ExceptionValue)
                    (int64 Js.Value.Tagged.jsUndefined)
                let code =
                    "async function unused(){ var keep = 1; var y = await Promise.resolve(1); return y + keep; }\n" +
                    "globalThis.__stale_exception_deferred_hoist = typeof Promise + ':' + typeof Promise.resolve;"
                Js.Program.runPageScriptForEffects code
                Js.Program.globalPropertyToString "__stale_exception_deferred_hoist"))
        "function:function"

let private testBaselineAwaitOsrDescriptorMaterializationSlicesLargeSource () =
    testNativeString
        "baseline await descriptor materialization slices large source"
        (fun () ->
            withBaselineAwaitOsrEnv true (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                let filler = String.replicate 120 "keep = keep + 1;\n"
                let unused =
                    [ 1 .. 120 ]
                    |> List.map (fun i ->
                        sprintf
                            "async function unused%d(){ var keep = %d;\n%svar y = await Promise.resolve(1); return y + keep; }\n"
                            i
                            i
                            filler)
                    |> String.concat ""
                let code =
                    unused +
                    "var p = Promise.resolve(5); async function used(){ var y = await p; return y; } used(); globalThis.__lazy_slice_seen = 1;"
                Js.Program.runPageScriptForEffects code
                let result = Js.Program.globalPropertyToString "__lazy_slice_seen"
                let originalNodes, materializedNodes = Js.Compile.Compile.awaitResumeDescriptorNodeCountsForTesting()
                let cpsFunctions = Js.Compile.Compile.awaitResumeDescriptorCpsFunctionCountForTesting()
                let loweredFunctions = Js.Compile.Compile.awaitResumeDescriptorLoweredFunctionCountForTesting()
                sprintf
                    "%s:%b:%b:%b:%b:%b"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)
                    (originalNodes > 10000)
                    (materializedNodes * 2 < originalNodes)
                    (cpsFunctions > 0 && cpsFunctions < 20)
                    (loweredFunctions > 0 && loweredFunctions < 20)))
        "1:true:true:true:true:true"

let private testBaselineAwaitOsrDescriptorMaterializationSupportsHeapNumberLiterals () =
    testNativeString
        "baseline await descriptor materialization supports heap number literals"
        (fun () ->
            withBaselineAwaitOsrEnv true (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                let filler = String.replicate 120 "keep = keep + 1;\n"
                let unused =
                    [ 1 .. 120 ]
                    |> List.map (fun i ->
                        sprintf
                            "async function unusedFloat%d(){ var keep = %d;\n%svar y = await Promise.resolve(1); return y + keep + 0.25; }\n"
                            i
                            i
                            filler)
                    |> String.concat ""
                let code =
                    unused +
                    "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                    "async function usedFloat(){ var a = 0.5; var b = -0.25; var c = 268435456.5; var d = 0.000001; var y = await p; return a + b + c + d + y; }\n" +
                    "usedFloat(); globalThis.__lazy_float_slice_seen = 1;"
                Js.Program.runPageScriptForEffects code
                let result = Js.Program.globalPropertyToString "__lazy_float_slice_seen"
                let originalNodes, materializedNodes = Js.Compile.Compile.awaitResumeDescriptorNodeCountsForTesting()
                let cpsFunctions = Js.Compile.Compile.awaitResumeDescriptorCpsFunctionCountForTesting()
                let loweredFunctions = Js.Compile.Compile.awaitResumeDescriptorLoweredFunctionCountForTesting()
                sprintf
                    "%s:%b:%b:%b:%b:%b"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)
                    (originalNodes > 10000)
                    (materializedNodes * 4 < originalNodes)
                    (cpsFunctions > 0 && cpsFunctions < 20)
                    (loweredFunctions > 0 && loweredFunctions < 20)))
        "1:true:true:true:true:true"

let private testBaselineAwaitOsrDescriptorMaterializationSlicesLargeTargetFunction () =
    testNativeString
        "baseline await descriptor materialization slices large target function"
        (fun () ->
            withBaselineAwaitOsrEnv true (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                let filler = String.replicate 4000 "keep = keep + 1;\n"
                let code =
                    "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                    "async function usedLargeTarget(){ var keep = 0;\n" +
                    filler +
                    "var y = await p; globalThis.__large_target_resume_seen = y; return y + keep; }\n" +
                    "usedLargeTarget(); globalThis.__large_target_slice_seen = 1;"
                Js.Program.runPageScriptForEffects code
                let result = Js.Program.globalPropertyToString "__large_target_slice_seen"
                let originalNodes, materializedNodes = Js.Compile.Compile.awaitResumeDescriptorNodeCountsForTesting()
                let cpsFunctions = Js.Compile.Compile.awaitResumeDescriptorCpsFunctionCountForTesting()
                let loweredFunctions = Js.Compile.Compile.awaitResumeDescriptorLoweredFunctionCountForTesting()
                sprintf
                    "%s:%b:%b:%b:%b:%b"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)
                    (originalNodes > 10000)
                    (materializedNodes * 2 < originalNodes)
                    (cpsFunctions > 0 && cpsFunctions < 20)
                    (loweredFunctions > 0 && loweredFunctions < 20)))
        "1:true:true:true:true:true"

let private testBaselineAwaitOsrDescriptorMaterializationPreservesTailAfterNestedAwait () =
    testNativeString
        "baseline await descriptor materialization preserves tail after nested await"
        (fun () ->
            withBaselineAwaitOsrEnv true (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                let tailCount = 20
                let tail = String.replicate tailCount "tail = tail + 1;\n"
                let code =
                    "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                    "var resolveQ; var q = new Promise(function(resolve){ resolveQ = resolve; });\n" +
                    "async function usedAwaitWindow(){ var y = await p; var z = await q; var tail = 0;\n" +
                    tail +
                    "return y + z + tail; }\n" +
                    "usedAwaitWindow(); globalThis.__await_window_slice_seen = 1;"
                Js.Program.runPageScriptForEffects code
                let result = Js.Program.globalPropertyToString "__await_window_slice_seen"
                let cpsFunctions = Js.Compile.Compile.awaitResumeDescriptorCpsFunctionCountForTesting()
                let loweredFunctions = Js.Compile.Compile.awaitResumeDescriptorLoweredFunctionCountForTesting()
                sprintf
                    "%s:%b:%b:%b"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)
                    (cpsFunctions > 0 && cpsFunctions < 20)
                    (loweredFunctions > 0 && loweredFunctions < 20)))
        "1:true:true:true"

let private testBaselineAwaitOsrDescriptorMaterializationSlicesExpressionWindow () =
    testNativeString
        "baseline await descriptor materialization slices sequence prefix"
        (fun () ->
            withBaselineAwaitOsrEnv true (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                let prefix = String.replicate 2000 "keep = keep + 1, "
                let code =
                    "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                    "async function usedExpressionWindow(){ var keep = 0; return (" +
                    prefix +
                    "await p, " +
                    "keep); }\n" +
                    "usedExpressionWindow(); globalThis.__expr_window_slice_seen = 1;"
                Js.Program.runPageScriptForEffects code
                let result = Js.Program.globalPropertyToString "__expr_window_slice_seen"
                let originalNodes, materializedNodes = Js.Compile.Compile.awaitResumeDescriptorNodeCountsForTesting()
                let cpsFunctions = Js.Compile.Compile.awaitResumeDescriptorCpsFunctionCountForTesting()
                let loweredFunctions = Js.Compile.Compile.awaitResumeDescriptorLoweredFunctionCountForTesting()
                sprintf
                    "%s:%b:%b:%b:%b:%b"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)
                    (originalNodes > 10000)
                    (materializedNodes * 8 < originalNodes)
                    (cpsFunctions > 0 && cpsFunctions < 20)
                    (loweredFunctions > 0 && loweredFunctions < 20)))
        "1:true:true:true:true:true"

let private testBaselineAwaitOsrDescriptorMaterializationSlicesAncestorFunction () =
    testNativeString
        "baseline await descriptor materialization slices ancestor function"
        (fun () ->
            withBaselineAwaitOsrEnv true (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                let filler = String.replicate 1000 "outerKeep = outerKeep + 1;\n"
                let code =
                    "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                    "function outer(){ var outerKeep = 0;\n" +
                    filler +
                    "async function inner(){ var y = await p; return y; }\n" +
                    filler +
                    "inner(); }\n" +
                    "outer(); globalThis.__ancestor_slice_seen = 1;"
                Js.Program.runPageScriptForEffects code
                let result = Js.Program.globalPropertyToString "__ancestor_slice_seen"
                let originalNodes, materializedNodes = Js.Compile.Compile.awaitResumeDescriptorNodeCountsForTesting()
                let cpsFunctions = Js.Compile.Compile.awaitResumeDescriptorCpsFunctionCountForTesting()
                let loweredFunctions = Js.Compile.Compile.awaitResumeDescriptorLoweredFunctionCountForTesting()
                sprintf
                    "%s:%b:%b:%b:%b:%b"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)
                    (originalNodes > 8000)
                    (materializedNodes * 4 < originalNodes)
                    (cpsFunctions > 0 && cpsFunctions < 20)
                    (loweredFunctions > 0 && loweredFunctions < 20)))
        "1:true:true:true:true:true"

let private testBaselineAwaitOsrDescriptorMaterializationSlicesAncestorContainers () =
    testNativeString
        "baseline await descriptor materialization slices ancestor containers"
        (fun () ->
            withBaselineAwaitOsrEnv true (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                let filler = String.replicate 700 "outerKeep = outerKeep + 1;\n"
                let code =
                    "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                    "function outer(){ var outerKeep = 0;\n" +
                    "if (outerKeep === 0) {\n" +
                    filler +
                    "async function inner(){ var y = await p; return y; }\n" +
                    filler +
                    "inner();\n" +
                    "} else {\n" +
                    filler +
                    "}\n" +
                    "}\n" +
                    "outer(); globalThis.__ancestor_container_slice_seen = 1;"
                Js.Program.runPageScriptForEffects code
                let result = Js.Program.globalPropertyToString "__ancestor_container_slice_seen"
                let originalNodes, materializedNodes = Js.Compile.Compile.awaitResumeDescriptorNodeCountsForTesting()
                let cpsFunctions = Js.Compile.Compile.awaitResumeDescriptorCpsFunctionCountForTesting()
                let loweredFunctions = Js.Compile.Compile.awaitResumeDescriptorLoweredFunctionCountForTesting()
                sprintf
                    "%s:%b:%b:%b:%b:%b"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)
                    (originalNodes > 10000)
                    (materializedNodes * 8 < originalNodes)
                    (cpsFunctions > 0 && cpsFunctions < 20)
                    (loweredFunctions > 0 && loweredFunctions < 20)))
        "1:true:true:true:true:true"

let private testBaselineAwaitOsrDescriptorMaterializationSlicesCallArgumentWindow () =
    testNativeString
        "baseline await descriptor materialization slices call argument window"
        (fun () ->
            withBaselineAwaitOsrEnv true (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                let prefixArgs = String.replicate 400 "keep = keep + 1, "
                let code =
                    "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                    "function sink(){ return 1; }\n" +
                    "async function usedCallArgumentWindow(){ var keep = 0; return sink(" +
                    prefixArgs +
                    "await p, " +
                    "keep); }\n" +
                    "usedCallArgumentWindow(); globalThis.__call_arg_window_slice_seen = 1;"
                Js.Program.runPageScriptForEffects code
                let result = Js.Program.globalPropertyToString "__call_arg_window_slice_seen"
                let originalNodes, materializedNodes = Js.Compile.Compile.awaitResumeDescriptorNodeCountsForTesting()
                let cpsFunctions = Js.Compile.Compile.awaitResumeDescriptorCpsFunctionCountForTesting()
                let loweredFunctions = Js.Compile.Compile.awaitResumeDescriptorLoweredFunctionCountForTesting()
                let codeSize = Js.Compile.Compile.awaitResumeDescriptorCodeSizeForTesting()
                let descriptors = Js.Compile.BaselineOsr.getAwaitResumeDescriptorsSnapshotForTesting()
                let maxUserParams =
                    descriptors
                    |> List.map (fun descriptor -> descriptor.ContinuationUserParamCount)
                    |> List.sortDescending
                    |> List.tryHead
                    |> Option.defaultValue 0
                sprintf
                    "%s:%b:%b:%b:%b:%b:%b:%b"
                    result
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() > 0)
                    (originalNodes > 2000)
                    (materializedNodes < originalNodes)
                    (cpsFunctions > 0 && cpsFunctions < 20)
                    (loweredFunctions > 0 && loweredFunctions < 20)
                    (codeSize > 0 && codeSize < 1000000)
                    (maxUserParams <= 2)))
        "1:true:true:true:true:true:true:true"

let private testBaselineAwaitOsrDescriptorCapturesEvalOperandsByFrameOrigin () =
    testNativeString
        "baseline await descriptor captures eval operands by frame origin"
        (fun () ->
            withBaselineAwaitOsrEnv false (fun () ->
                Js.Compile.BaselineOsr.clearAwaitResumeDescriptors()
                Js.Program.runToString
                    ("var r1; var p1 = new Promise(function(resolve){ r1 = resolve; });\n" +
                     "var r2; var p2 = new Promise(function(resolve){ r2 = resolve; });\n" +
                     "var r3; var p3 = new Promise(function(resolve){ r3 = resolve; });\n" +
                     "function sink(a, b, c){ return String(a) + ':' + String(b) + ':' + String(c); }\n" +
                     "async function f1(){ return sink('A', await p1, 'C'); }\n" +
                     "async function f2(){ var base = 40; return base + await p2; }\n" +
                     "async function f3(){ var obj = {}; var key = 'x'; obj[key] = await p3; return obj[key]; }\n" +
                     "f1().then(function(v){ globalThis.__osr_eval_operand_call = v; });\n" +
                     "f2().then(function(v){ globalThis.__osr_eval_operand_binary = v; });\n" +
                     "f3().then(function(v){ globalThis.__osr_eval_operand_write = v; });\n" +
                     "r1('B'); r2(2); r3('Z');")
                |> ignore
                let descriptors = Js.Compile.BaselineOsr.getAwaitResumeDescriptorsSnapshotForTesting()
                let frameEvalCaptureCount =
                    descriptors
                    |> List.filter (fun descriptor ->
                        descriptor.CaptureOrigins
                        |> List.exists (function
                            | Js.IR.FrameState.FrameEval _ -> true
                            | _ -> false))
                    |> List.length
                sprintf
                    "%b:%b"
                    (frameEvalCaptureCount >= 3)
                    (Js.Compile.BaselineOsr.getAwaitResumeDescriptorMaterializationCount() >= 3)))
        "true:true"

let private testMicrotaskThrowAfterTopLevelReturnUsesFreshEntryFrame () =
    testNativeString
        "microtask throw after top-level return uses fresh entry frame"
        (fun () ->
            try
                try Js.Program.resetEngineForTesting() with _ -> ()
                try
                    Js.Program.runPageScriptForEffects
                        "queueMicrotask(function(){ var x = undefined.nope; }); globalThis.__microtask_throw_scheduled = 1;"
                    "no-error"
                with ex ->
                    if ex.Message.Contains("Uncaught JavaScript exception") then "caught"
                    else "other:" + ex.GetType().Name
            finally
                try Js.Program.resetEngineForTesting() with _ -> ())
        "caught"

let private runBaselineOsrLinearityPrelude () =
    testLinearityRejectedResumeUsesExplicitExceptionValue ()
    testLinearityAwaitResumeClosureCallsUseFnApply ()
    testLinearityAwaitResumeCapturesVisibleAsyncRejectByOrigin ()
    testLinearityAwaitResumeSynthesizesEnvForRequiredCapture ()
    testLinearityAwaitResumePropagatesRequiredCaptureThroughEscapingBoundary ()
    testLinearityEscapingPlainAwaitDoesNotRequestAsyncRejectCapture ()
    testLinearityAwaitResumePayloadlessThrowRejectsOriginalValue ()
    testLinearityAwaitResumeBranchesFreshenContinuationBodies ()
    testLinearityAwaitResumeInlinesExternalOneShotContinuationChain ()
    testLinearityPreservesMatchedCatchPop ()
    testLinearityDropsStaleCatchPop ()
    testLinearityAwaitResumeOutcomeParamAbi ()
    testLoweredAwaitResumeClosureCarriesEnvCallMeta ()
    testJsIrAwaitCatchControlOrdinals ()
    testJsIrAwaitCatchDoesNotCatchOwnHandler ()
    testJsIrAwaitMetadataMatchesByFunctionIdentity ()
    testJsIrAwaitSitesHaveCanonicalFunctionOrdinals ()
    testJsIrNonScopingSeqKeepsClassDesugarInFunctionScope ()

let runAll () =
    results <- []
    printfn ""
    printfn "JS Runtime Regression Tests"
    printfn "==========================="

    printfn ""
    printfn "--- JIT-owned bootstrap method probes ---"

    testStrictBaselineV4PreventDefaultBuiltin()

    printfn ""
    printfn "--- Baseline V4 strict equality and JS condition regressions ---"

    testStrictBaselineV4 "strict v4 script smoke does not crash"
        "1 + 1"
        "2"

    testStrictBaselineV4 "strict v4 equality handles strings and immediates"
        "var a = 'media:' + 'await'; var b = 'media:await'; [a === b, a !== b, false === false, null === null, undefined === undefined, NaN === NaN].join(',')"
        "true,false,true,true,true,false"

    testStrictBaselineV4 "strict v4 equality fast path preserves generic cases"
        "(function(){var o={};var p={};var f=function(){};var g=function(){};var s1='poly'+'mer';var s2='polymer';var n=NaN;var z=-0;return [o===o,o===p,f===f,f===g,s1===s2,s1!==s2,n===n,z===0,undefined!==null,true!==false,1==='1'].join(',');})()"
        "true,false,true,false,true,false,false,true,true,true,false"

    testStrictBaselineV4 "strict v4 equality fast path ignores stale stack high bits"
        "var a = new Uint8Array([1,2,3,4]); var total = 0; var i = 0; for (; i !== a.length; i = i + 1) { if (i > 16) throw Error('stuck'); total = total + a[i]; } total + ':' + i"
        "10:4"

    testStrictBaselineV4 "strict v4 equality fast path keeps numeric heap cases slow"
        "var one = 0.5 + 0.5; var frac = 0.5 + 0.6; var empty = ''.slice(0, 0); var two = 'bc'.slice(0, 2); [1 === one, 1 !== frac, 1 !== '1', 1 !== {}, empty === '', 'a' !== two].join(',')"
        "true,true,true,true,true,true"

    testStrictBaselineV4 "strict v4 typeof literal equality fast path"
        "(function(){ function f(){}; var s = Symbol('s'); var checks = [typeof missingTypeofFastPath === 'undefined', typeof f === 'function', 'function' === typeof f, typeof f !== 'object', typeof null == 'object', 'undefined' != typeof f, typeof true === 'boolean', typeof 1 === 'number', typeof 'x' === 'string', typeof s === 'symbol', typeof {} === 'object']; return checks.join(':'); })()"
        "true:true:true:true:true:true:true:true:true:true:true"

    testStrictBaselineV4 "strict v4 JS conditions treat zero as false"
        "var out = ''; for (var mi = 0; mi < 3; mi = mi + 1) { out = out + (mi ? ',' : '') + mi; } out"
        "0,1,2"

    testStrictBaselineV4StackCache "strict v4 stack cache preserves heap logical results"
        "function fParam(q){return q||7} function fLocal(){var q=function q(){}; return q||7} function sParam(q){return q||7} var fn=function fn(){}; var obj={x:1}; [typeof fParam(fn), fParam(fn)===fn, typeof fParam(obj), fParam(obj)===obj, typeof fLocal(), fLocal()!==7, typeof sParam('x'), sParam('x')].join(':')"
        "function:true:object:true:function:true:string:x"

    testStrictBaselineV4StackCache "strict v4 stack cache preserves setPrototypeOf polyfill value"
        "var called=false,bad=false,root={Object:{setPrototypeOf:function nativeSetProto(){}}},oN=root.Object.setPrototypeOf; function Fk4(obj,key,desc){called=true; bad=desc.value!==oN; obj[key]=desc.value} function ScH(q,D){var V=root; q=q.split('.'); for(var m=0;m<q.length-1;m++){var b=q[m]; if(!(b in V))return; V=V[b]} q=q[q.length-1]; m=V[q]; D=D(m); D!=m&&D!=null&&Fk4(V,q,{configurable:!0,writable:!0,value:D})} ScH('Object.setPrototypeOf',function(q){return q||oN}); (called?'called':'ok')+':'+typeof root.Object.setPrototypeOf+':'+String(root.Object.setPrototypeOf===oN)+':'+String(bad)"
        "ok:function:true:false"

    testStrictBaselineV4StackCache "strict v4 stack cache returns assignment expression from call"
        "var X9; function e5D(){ return Promise.resolve(true); } function IpD(){ if (X9 !== void 0) return X9; return X9 = e5D().then(function(R){ return R; }); } var p = IpD().then(function(K){ return K ? 'ok' : 'bad'; }); typeof p.then + ':' + String(X9 && typeof X9.then)"
        "function:function"

    testStrictBaselineV4 "strict v4 postfix decrement returns previous value"
        "var out=[]; var w=10,c=0; for(; w--; ) c++; out.push(c+'|'+w); w=1; c=0; for(; w--; ) c++; out.push(c+'|'+w); w=0; c=0; for(; w--; ) c++; out.push(c+'|'+w); out.join(',')"
        "10|-1,1|-1,0|-1"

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

    test "push appends all arguments"
        "var a = [0]; var r = a.push(1,2,3); r + ':' + a.length + ':' + a.join(',')"
        "4:4:0,1,2,3"

    testPageScript "push apply appends all arguments"
        "var a = [0]; var r = Array.prototype.push.apply(a, [1,2,3]); r + ':' + a.length + ':' + a.join(',')"
        "4:4:0,1,2,3"

    test "push with no arguments returns length"
        "var a = [1,2]; var r = a.push(); r + ':' + a.length + ':' + a.join(',')"
        "2:2:1,2"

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

    testStrictBaselineV4 "strict v4 named function expression self binding"
        "var f = function named(){ return named === f; }; String(f()) + ':' + typeof named"
        "true:undefined"

    testStrictBaselineV4 "strict v4 named function expression recursion"
        "var f = function fact(n){ return n <= 1 ? 1 : n * fact(n - 1); }; f(5)"
        "120"

    testStrictBaselineV4 "strict v4 named function expression captures self"
        "var f = function named(){ return function(){ return named === f; }(); }; String(f()) + ':' + typeof named"
        "true:undefined"

    testStrictBaselineV4 "strict v4 named function expression shadows self"
        "var a = function f(f){ return String(f === undefined) + ':' + typeof f; }; var b = function g(){ var g; return String(g === undefined) + ':' + typeof g; }; a() + '|' + b()"
        "true:undefined|true:undefined"

    testStrictBaselineV4 "strict v4 named function expression property self reference"
        "var outer = function m(){ function t(){}; t.gamma = m; return t; }(); typeof outer.gamma + ':' + outer.gamma.name + ':' + String(outer.gamma(1).gamma === outer.gamma) + ':' + typeof m"
        "function:m:true:undefined"

    test "member constructor prototype methods"
        "var ns = {}; ns.C = function() { this.x = 1; }; ns.C.prototype.m = function() { return this.x + 2; }; var obj = new ns.C(); typeof obj.m + ',' + obj.m()"
        "function,3"

    testStrictBaselineV4 "strict v4 optional property method call preserves receiver"
        "(function(){ 'use strict'; var mod = { D: 'base', getId: function(){ return this.D; } }; var missing = null; return mod?.getId() + ':' + String(missing?.getId()); })()"
        "base:undefined"

    testStrictBaselineV4 "strict v4 optional computed method call preserves receiver"
        "(function(){ 'use strict'; var mod = { D: 'base', getId: function(){ return this.D; } }; var key = 'getId'; var missing = null; return mod?.[key]() + ':' + String(missing?.[key]()); })()"
        "base:undefined"

    testStrictBaselineV4 "strict v4 optional call on member preserves receiver"
        "(function(){ 'use strict'; var mod = { D: 'base', getId: function(){ return this.D; } }; return mod.getId?.() + ':' + String(mod.missing?.()); })()"
        "base:undefined"

    testStrictBaselineV4 "strict v4 sloppy plain calls substitute global this"
        "(function(){ function sloppy(){ return this === globalThis; } function strictU(){ 'use strict'; return this === undefined; } function strictN(){ 'use strict'; return this === null; } return [sloppy(), sloppy.call(null), sloppy.call(undefined), strictU(), strictN.call(null)].join(':'); })()"
        "true:true:true:true:true"

    testPageScript "Array length constructor and assignment"
        "Array(576).length + ',' + (function(){var a=[]; a.length=576; return a.length})() + ',' + (function(){var a=[]; a[575]=1; return a.length})()"
        "576,576,576"

    testPageScript "Map constructor accepts array iterator"
        "var k = {x: 1}; var m = new Map([[k, 'v']][Symbol.iterator]()); m.get(k) + ',' + m.size"
        "v,1"

    testPageScript "Map and Set inherited has methods keep distinct IC guards"
        "var s=new Set(); s.add('design:type'); s.has.name; var m=new Map(); function KJ(){}; m.set('design:type', KJ); [m.has === Map.prototype.has, m.has('design:type'), Map.prototype.has.call(m,'design:type'), m.get('design:type')===KJ].join(':')"
        "true:true:true:true"

    testPageScript "Map backed module registration stores derived class expression"
        "(function(){ var registry=new Map; function register(name, ctor){ registry.get(name); registry.set(name, ctor); } var captured=3; class Base{ constructor(x){ this.base=x; } show(){ return 'base'; } } register('embed', class extends Base{ constructor(x){ super(x); this.local=captured; } create(){ return this.base + this.local; } }); var C=registry.get('embed'); var inst=new C(4); return [typeof C, inst instanceof Base, inst.create(), registry.size, registry.has('embed')].join(':'); })()"
        "function:true:7:1:true"

    testPageScript "YouTube module cleanup rest forEach deletes spread filter keys"
        "(function(){ var state={D:Object.create(null)}; state.D.sy1=true; state.D.base=true; state.D.extra=true; var hits=[]; function eh(a,...b){ b.forEach(c=>{ delete a.D[c]; hits.push(c); }); } var deps=['sy1','base','skip']; eh(state,...deps.filter(c=>c!=='skip')); return [Array.isArray(deps), hits.join('|'), String(state.D.sy1), String(state.D.base), String(state.D.extra)].join(':'); })()"
        "true:sy1|base:undefined:undefined:true"

    testPageScript "YouTube module cleanup method receiver calls rest forEach helper"
        "(function(){ var state={D:Object.create(null), order:[]}; state.D.base=true; state.D.video=true; function eh(a,...b){ b.forEach(c=>{ delete a.D[c]; a.order.push(c); }); } var Sr={ee:function(a){ eh(this,a); }}; Sr.ee.call(state,'base'); Sr.ee.call(state,'video'); return [state.order.join('|'), String(state.D.base), String(state.D.video), typeof state.order.forEach].join(':'); })()"
        "base|video:undefined:undefined:function"

    testPageScript "YouTube module cleanup apply forwards concat args into rest forEach"
        "(function(){ var state={D:{a:true,b:true,c:true}}; var hits=[]; function eh(a,...b){ b.forEach(function(c){ delete a.D[c]; hits.push(c); }); } var keys=['a','b','drop'].filter(function(c){ return c !== 'drop'; }); eh.apply(null,[state].concat(keys)); return [hits.join('|'), String(state.D.a), String(state.D.b), String(state.D.c)].join(':'); })()"
        "a|b:undefined:undefined:true"

    testStrictBaselineV4DeferredBodies "deferred v4 module cleanup rest forEach deletes spread filter keys"
        "var state={D:Object.create(null),order:[]}; state.D.sy1=true; state.D.base=true; state.D.keep=true; function eh(a,...b){ b.forEach(c=>{ delete a.D[c]; a.order.push(c); }); } var c0=compiledCountNative(); var deps=['sy1','base','skip'].filter(c=>c!=='skip'); eh(state,...deps); var c1=compiledCountNative(); [String(c1>c0), state.order.join('|'), String(state.D.sy1), String(state.D.base), String(state.D.keep)].join(':')"
        "true:sy1|base:undefined:undefined:true"

    testStrictBaselineV4DeferredBodies "deferred v4 module cleanup apply forwards concat args into rest forEach"
        "var state={D:{a:true,b:true,c:true},order:[]}; function eh(a,...b){ b.forEach(function(c){ delete a.D[c]; a.order.push(c); }); } var keys=['a','b','drop'].filter(function(c){ return c !== 'drop'; }); var c0=compiledCountNative(); eh.apply(null,[state].concat(keys)); var c1=compiledCountNative(); [String(c1>c0), state.order.join('|'), String(state.D.a), String(state.D.b), String(state.D.c)].join(':')"
        "true:a|b:undefined:undefined:true"

    testStrictBaselineV4DeferredBodies "deferred v4 module loader error path spreads captured let array"
        "'use strict'; var state={B:0,J:[['sy1','base','loaded']],D:{sy1:true,base:true,loaded:true},order:[],errors:[],Y:{ob:true},o:{},v:{}}; state.Sa=function(x){ return { isLoaded:function(){ return x==='loaded'; }, onError:function(e){ state.errors.push(x+':'+e); } }; }; function Zf(y,b,v,opts){ opts.onError(500,'fail'); } function eh(a,...b){ b.forEach(c=>{ delete a.D[c]; a.order.push(c); }); } function ah(a){ for(;a.B<Infinity&&a.J.length>0;){ let b=a.J.shift().filter(c=>!a.Sa(c).isLoaded()); if(b.length>0){ a.B++; let c=()=>{ a.B--; c=()=>{}; }; let d=0,fh=[]; let e=()=>{ if(Object.keys(a.o).length>0&&!a.Y.ob) throw Error('W'); Zf(a.Y,b,a.v,{onError:(f,h)=>{ var k=fh[d++]; k!==void 0?setTimeout(()=>{e()},k):(eh(a,...b),c(),b.forEach(l=>{ l=a.Sa(l); if(!l.isLoaded()) l.onError('Wj'); })); }}); }; e(); } } } var c0=compiledCountNative(); ah(state); var c1=compiledCountNative(); [String(c1>c0), state.order.join('|'), String(state.D.sy1), String(state.D.base), String(state.D.loaded), state.errors.join('|'), String(state.B)].join(':')"
        "true:sy1|base:undefined:undefined:true:sy1:Wj|base:Wj:0"

    testStrictBaselineV4DeferredBodies "deferred v4 assigned module cleanup helper initializes rest array"
        "'use strict'; var state={B:0,J:[['sy1','base','loaded']],D:{sy1:true,base:true,loaded:true},order:[],errors:[],Y:{ob:true},o:{},v:{}}; state.Sa=function(x){ return { isLoaded:function(){ return x==='loaded'; }, onError:function(e){ state.errors.push(x+':'+e); } }; }; var Zf=function(y,b,v,opts){ opts.onError(500,'fail'); }; var eh=function(a,...b){ b.forEach(c=>{ delete a.D[c]; a.order.push(c); }); }; var ah=function(a){ for(;a.B<Infinity&&a.J.length>0;){ let b=a.J.shift().filter(c=>!a.Sa(c).isLoaded()); if(b.length>0){ a.B++; let c=()=>{ a.B--; c=()=>{}; }; let d=0,fh=[]; let e=()=>{ if(Object.keys(a.o).length>0&&!a.Y.ob) throw Error('W'); Zf(a.Y,b,a.v,{onError:(f,h)=>{ var k=fh[d++]; k!==void 0?setTimeout(()=>{e()},k):(eh(a,...b),c(),b.forEach(l=>{ l=a.Sa(l); if(!l.isLoaded()) l.onError('Wj'); })); }}); }; e(); } } }; var c0=compiledCountNative(); ah(state); var c1=compiledCountNative(); [String(c1>c0), state.order.join('|'), String(state.D.sy1), String(state.D.base), String(state.D.loaded), state.errors.join('|'), String(state.B)].join(':')"
        "true:sy1|base:undefined:undefined:true:sy1:Wj|base:Wj:0"

    testStrictBaselineV4DeferredBodies "deferred v4 class ee method calls assigned rest cleanup helper"
        "'use strict'; var eh=function(a,...b){ b.forEach(c=>{ delete a.D[c]; a.order.push(c); }); }; class Base{}; class Module{ constructor(id){ this.id=id; } getId(){ return this.id; } onLoad(fn){ fn(); return null; } } class Sr extends Base{ constructor(){ super(); this.v=new Map; this.D=Object.create(null); this.order=[]; this.j=this.Sa('base'); } Sa(a){ var b=this.v.get(a); b||(b=new Module(a),this.v.set(a,b)); return b; } gh(a){ return !!this.D[a]; } ee(){ if(this.j){ var a=this.j.getId(), b=[]; this.j.onLoad(()=>null); this.j=null; (!this.gh(a)||a==='synthetic_module_overhead')&&this.v.delete(a); eh(this,a); } } } var c0=compiledCountNative(); var s=new Sr; s.D.base=true; s.ee(); var c1=compiledCountNative(); [String(c1>c0), s.order.join('|'), String(s.D.base), String(s.v.has('base')), String(s.j===null)].join(':')"
        "true:base:undefined:true:true"

    testStrictBaselineV4DeferredBodies "deferred v4 class super in try for tail spread"
        "'use strict'; function Base(){} Base.prototype.Iq=function(name){ return name + ':' + Array.prototype.slice.call(arguments,1).join(','); }; class K extends Base{ constructor(){ super(); this.B=new Map; } Iq(name,...args){ if(this.B.has(name)) return this.B.get(name).push(args), true; var ok=false; try{ for(args=[args], this.B.set(name,args); args.length;) ok = super.Iq(name, ...args.shift()) === 'ready:a,b'; } finally { this.B.delete(name); } return ok; } } var c0=compiledCountNative(); var k=new K; var c1=compiledCountNative(); var out=k.Iq('ready','a','b'); var c2=compiledCountNative(); [String(c1>c0), String(c2>c1), String(out)].join(':')"
        "true:true:true"

    testStrictBaselineV4DeferredBodies "deferred v4 spread method call preserves outer this receiver"
        "'use strict'; class H{ constructor(){ this.state={A:{tag:'inner', Iq:function(name,value){ return this.tag + ':' + name + ':' + value; }}}; } run(name,...args){ return this.state.A.Iq(name, ...args); } } var c0=compiledCountNative(); var h=new H; var c1=compiledCountNative(); var out=h.run('ready','a'); var c2=compiledCountNative(); [String(c1>c0), String(c2>c1), out].join(':')"
        "true:true:inner:ready:a"

    testStrictBaselineV4DeferredBodies "deferred v4 spread index method call preserves outer this receiver"
        "'use strict'; class H{ constructor(){ this.key='Iq'; this.state={A:{tag:'inner', Iq:function(name,value){ return this.tag + ':' + name + ':' + value; }}}; } run(name,...args){ return this.state.A[this.key](name, ...args); } } var c0=compiledCountNative(); var h=new H; var c1=compiledCountNative(); var out=h.run('ready','a'); var c2=compiledCountNative(); [String(c1>c0), String(c2>c1), out].join(':')"
        "true:true:inner:ready:a"

    testStrictBaselineV4DeferredBodies "deferred v4 rest materializes for grandchild spread helper"
        "'use strict'; function Iq(name,value){ return name + ':' + value; } function run(name,...args){ return (function(){ return Reflect.apply(Iq, null, [name, ...args]); })(); } var c0=compiledCountNative(); var out=run('ready','a'); var c1=compiledCountNative(); [String(c1>c0), out].join(':')"
        "true:ready:a"

    testStrictBaselineV4DeferredBodies "deferred v4 rest cleanup array survives forced gc before forEach"
        "'use strict'; var eh=function(a,...b){ __forceMinorGC(); b.forEach(c=>{ delete a.D[c]; a.order.push(c); }); }; var s={D:Object.create(null),order:[]}; s.D.base=true; var c0=compiledCountNative(); eh(s,'base'); var c1=compiledCountNative(); [String(c1>c0), s.order.join('|'), String(s.D.base)].join(':')"
        "true:base:undefined"

    testPageScript "QuoteLang strict equality matches split string keys"
        "var arr='_noAccessors attached beforeRegister constructor created detached ready registered properties observers'.split(' '); var s=new Set(arr); [arr.indexOf('constructor'), arr.includes('constructor'), s.has('constructor'), s.has(arr[3]), arr[3] === 'constructor'].join(':')"
        "3:true:true:true:true"

    testStrictBaselineV4 "strict v4 string split result keeps Array.prototype push"
        "(function(){ 'use strict'; var a='Int8 Uint8'.split(' '); var r=a.push('BigInt64','BigUint64'); return [Array.isArray(a), typeof a.push, r, a.length, a.join('|')].join(':'); })()"
        "true:function:4:4:Int8|Uint8|BigInt64|BigUint64"

    testPageScript "QuoteLang Map uses string content key equality"
        "var key='constructor sentinel'.split(' ')[0]; var m=new Map([[key, 7]]); [m.get('constructor'), m.has('constructor')].join(':')"
        "7:true"

    testPageScript "QuoteLang Map string index tracks overwrite delete and special names"
        "var m=new Map(); for(var i=0;i<120;i=i+1)m.set('k'+i,i); m.set('k50',500); m.delete('k1'); m.delete('k50'); m.set('__proto__',7); m.set('constructor',8); var tail=Array.from(m.keys()).slice(-2).join('|'); [m.get('k99'), m.has('k1'), m.has('k50'), m.get('__proto__'), m.get('constructor'), tail, m.size].join(':')"
        "99:false:false:7:8:__proto__|constructor:120"

    testPageScript "QuoteLang Set string index tracks delete and special names"
        "var s=new Set(); for(var i=0;i<120;i=i+1)s.add('k'+i); s.add('k50'); s.delete('k1'); s.delete('k50'); s.add('__proto__'); s.add('constructor'); var tail=Array.from(s).slice(-2).join('|'); [s.has('k99'), s.has('k1'), s.has('k50'), s.has('__proto__'), s.has('constructor'), tail, s.size].join(':')"
        "true:false:false:true:true:__proto__|constructor:120"

    testPageScript "QuoteLang collection internals avoid public property storage"
        "var m=new Map(); var mapOwn=Object.prototype.hasOwnProperty.call(m,'__qlMapKeys'); m.__qlMapKeys='bad'; m.set('a',1); var s=new Set(); var setOwn=Object.prototype.hasOwnProperty.call(s,'__qlSetItems'); s.__qlSetItems='bad'; s.add('x'); var wm=new WeakMap(); var k={}; wm.__qlWeakMapKeys='bad'; wm.set(k,2); var it=[10][Symbol.iterator](); it.__qlIteratorIndex=99; var n=it.next(); [mapOwn,setOwn,m.get('a'),m.__qlMapKeys,s.has('x'),s.__qlSetItems,wm.get(k),n.value,n.done].join(':')"
        "false:false:1:bad:true:bad:2:10:false"

    testNativeString "QuoteLang hidden shapes compact sparse slot ids"
        Js.Program.runHiddenShapeSelfTestForTesting
        "41:7:9:41:104:undefined:public:88:public-fn"

    testStrictBaselineV4 "strict v4 collection backing arrays mark old-to-young writes"
        "function churn(){var junk=[]; for(var i=0;i<4096;i=i+1) junk.push({v:i}); return junk.length;} var warm={}; var m=new Map(); var wm=new WeakMap(); m.set(warm,{warm:1}); wm.set(warm,{warm:2}); __forceMinorGC(); var mk={id:'map'}; var mv={answer:42}; var wk={id:'weak'}; var wv={answer:43}; m.set(mk,mv); wm.set(wk,wv); __forceMinorGC(); churn(); __forceMinorGC(); churn(); __forceMinorGC(); var gotM=m.get(mk); var gotW=wm.get(wk); [m.has(mk),gotM===mv,gotM&&gotM.answer,wm.has(wk),gotW===wv,gotW&&gotW.answer].join(':')"
        "true:true:42:true:true:43"

    testStrictBaselineV4 "strict v4 reflect-style metadata survives collection GC"
        "function churn(){var junk=[]; for(var i=0;i<4096;i=i+1) junk.push({v:i}); return junk.length;} var store=new WeakMap(); store.set({},new Map()); __forceMinorGC(); function setMeta(k,v,target,prop){var targetMap=store.get(target); if(!targetMap){targetMap=new Map(); store.set(target,targetMap);} var propMap=targetMap.get(prop); if(!propMap){propMap=new Map(); targetMap.set(prop,propMap);} propMap.set(k,v);} function getMeta(k,target,prop){var targetMap=store.get(target); var propMap=targetMap&&targetMap.get(prop); return propMap&&propMap.get(k);} var proto={}; function Type(){} setMeta('design:type',Type,proto,'field'); __forceMinorGC(); churn(); __forceMinorGC(); churn(); __forceMinorGC(); var got=getMeta('design:type',proto,'field'); [got===Type,typeof got].join(':')"
        "true:function"

    testStrictBaselineV4 "strict v4 WeakMap object index tracks overwrite delete and GC"
        "function churn(){var junk=[]; for(var i=0;i<4096;i=i+1) junk.push({v:i}); return junk.length;} var wm=new WeakMap(); var keys=[]; for(var i=0;i<96;i=i+1){keys[i]={i:i}; wm.set(keys[i],'v'+i);} wm.set(keys[25],'x25'); wm.delete(keys[2]); wm.delete(keys[25]); wm.set(keys[25],'y25'); __forceMinorGC(); churn(); __forceMinorGC(); [wm.get(keys[95]), wm.has(keys[2]), wm.get(keys[25]), wm.get({}) === undefined].join(':')"
        "v95:false:y25:true"

    testStrictBaselineV4 "strict v4 Map and Set object indexes track overwrite delete and GC"
        "function churn(){var junk=[]; for(var i=0;i<4096;i=i+1) junk.push({v:i}); return junk.length;} var keys=[]; var m=new Map(); var s=new Set(); for(var i=0;i<96;i=i+1){keys[i]={i:i}; m.set(keys[i],'v'+i); s.add(keys[i]);} m.set(keys[25],'x25'); m.delete(keys[2]); m.delete(keys[25]); m.set(keys[25],'y25'); s.delete(keys[2]); s.delete(keys[25]); s.add(keys[25]); __forceMinorGC(); churn(); __forceMinorGC(); [m.get(keys[95]), m.has(keys[2]), m.get(keys[25]), m.get({}) === undefined, s.has(keys[95]), s.has(keys[2]), s.has(keys[25]), s.has({}), m.size, s.size].join(':')"
        "v95:false:y25:true:true:false:true:false:95:95"

    testPageScript "Reflect-style metadata has/get survives shared has IC"
        "var s=new Set(); s.add('design:type'); s.has.name; var store=new WeakMap(); function setMeta(k,v,target,prop){var targetMap=store.get(target); if(!targetMap){targetMap=new Map(); store.set(target,targetMap);} var propMap=targetMap.get(prop); if(!propMap){propMap=new Map(); targetMap.set(prop,propMap);} propMap.set(k,v);} function getMeta(k,target,prop){var targetMap=store.get(target); var propMap=targetMap&&targetMap.get(prop); return propMap&&propMap.has(k)?propMap.get(k):void 0;} var proto={}; function Type(){} setMeta('design:type',Type,proto,'field'); var got=getMeta('design:type',proto,'field'); [got===Type,typeof got].join(':')"
        "true:function"

    testPageScript "Polymer copy guard preserves generated constructor"
        "var skip=new Set('_noAccessors attached beforeRegister constructor created detached ready registered properties observers'.split(' ')); function Base(){} Base.finalize=function(){return 'ok'}; function Original(){} Original.prototype.foo=function(){return 1}; function Generated(){} Generated.prototype=Object.create(Base.prototype); Generated.prototype.constructor=Generated; Object.setPrototypeOf(Generated, Base); function copy(R,U){ for (var names=Object.getOwnPropertyNames(R), i=0; i<names.length; i++) { var k=names[i]; if (!skip.has(k)) { var d=Object.getOwnPropertyDescriptor(R,k); if (d) { d.configurable=true; Object.defineProperty(U,k,d); } } } } copy(Original.prototype, Generated.prototype); var g=Object.create(Generated.prototype); [skip.has('constructor'), Object.getOwnPropertyNames(Original.prototype).join(','), Generated.prototype.constructor === Generated, g.constructor === Generated, typeof g.constructor.finalize, g.foo()].join(':')"
        "true:constructor,foo:true:true:function:1"

    testPageScript "Polymer copied constructor preserves static finalizer inheritance"
        "function CkD(p){ function F(){} F.prototype = p; return new F; } function K(R,U){ R.prototype = CkD(U.prototype); R.prototype.constructor = R; Object.setPrototypeOf(R,U); R.superClass_ = U.prototype; } function HTMLElement(){} function Data(){} K(Data, HTMLElement); Data.finalize = function(){ return 'ok'; }; function Base(){ this._initializeProperties(); return this; } K(Base, Data); Base.prototype._initializeProperties = function(){ this.hit = this.constructor.finalize(); }; function Source(){} K(Source, Base); Source.prototype.foo = function(){ return 1; }; function Generated(){ return Base.apply(this, arguments) || this; } K(Generated, Base); for (var names = Object.getOwnPropertyNames(Source.prototype), i = 0; i < names.length; i++) { Object.defineProperty(Generated.prototype, names[i], Object.getOwnPropertyDescriptor(Source.prototype, names[i])); } Object.defineProperty(Generated.prototype, 'constructor', Object.getOwnPropertyDescriptor(Source.prototype, 'constructor')); var el = {}; Object.setPrototypeOf(el, Generated.prototype); Base.call(el); [el.hit, el.constructor === Source, typeof Source.finalize, String(Object.getOwnPropertyDescriptor(Generated, 'finalize')), el.foo()].join(':')"
        "ok:true:function:undefined:1"

    testPageScript "accessor setter assignment invokes setter"
        "var hit = 'no'; var obj = {}; Object.defineProperty(obj, 'x', { get: function(){ return 'get'; }, set: function(v){ hit = 'set:' + v; } }); obj.x = 7; hit"
        "set:7"

    testPageScript "accessor backing names are not own properties"
        "var g=function(){return 3}; var s=function(v){}; var o={}; Object.defineProperty(o,'x',{get:g,set:s,enumerable:true,configurable:true}); var d=Object.getOwnPropertyDescriptor(o,'x'); [d.get===g,d.set===s,o.x,Object.prototype.hasOwnProperty.call(o,'__get_x'),Object.prototype.hasOwnProperty.call(o,'__set_x'),Object.getOwnPropertyNames(o).join(',')].join(':')"
        "true:true:3:false:false:x"

    testPageScript "setter-only descriptor uses hidden setter"
        "var hit='none'; var s=function(v){hit='set:'+v}; var o={}; Object.defineProperty(o,'x',{set:s,configurable:true}); var d=Object.getOwnPropertyDescriptor(o,'x'); o.x=9; [d.set===s,String(d.get),hit,String(o.x),Object.prototype.hasOwnProperty.call(o,'__set_x')].join(':')"
        "true:undefined:set:9:undefined:false"

    testPageScript "inherited accessor setter uses receiver"
        "var proto={}; Object.defineProperty(proto,'x',{set:function(v){this.flag=v},configurable:true}); var child=Object.create(proto); child.x=4; [child.flag,Object.prototype.hasOwnProperty.call(child,'x'),Object.prototype.hasOwnProperty.call(proto,'__set_x')].join(':')"
        "4:false:false"

    testPageScript "function object accessor setter uses hidden setter"
        "var hit='none'; function F(){} var s=function(v){hit='set:'+v}; Object.defineProperty(F,'template',{get:function(){return 'g'},set:s,configurable:true}); F.template=12; var d=Object.getOwnPropertyDescriptor(F,'template'); [F.template,hit,d.set===s,Object.prototype.hasOwnProperty.call(F,'__set_template')].join(':')"
        "g:set:12:true:false"

    testPageScript "object literal accessor setter uses hidden setter"
        "var hit='none'; var o={get x(){return 'g'},set x(v){hit='set:'+v}}; o.x=6; var d=Object.getOwnPropertyDescriptor(o,'x'); [o.x,hit,typeof d.get,typeof d.set,Object.prototype.hasOwnProperty.call(o,'__set_x')].join(':')"
        "g:set:6:function:function:false"

    testPageScript "crowded prototype accessor setters stay visible"
        "(function(){var proto={}; var hit='none'; for (var i=0;i<16;i=i+1){ Object.defineProperty(proto, 'p'+i, { get:function(){return 1}, set:function(v){}, configurable:true }); } Object.defineProperty(proto, 'x', { get:function(){return 'g'}, set:function(v){hit='set:'+v}, configurable:true }); var d=Object.getOwnPropertyDescriptor(proto,'x'); var child=Object.create(proto); child.x=9; return [typeof d.get, typeof d.set, child.x, hit, Object.prototype.hasOwnProperty.call(child,'x'), Object.getOwnPropertyNames(proto).indexOf('x')>=0].join(':');})()"
        "function:function:g:set:9:false:true"

    testPageScript "crowded prototype accessor setters survive minor GC"
        "(function(){var proto={}; var hit='none'; for (var i=0;i<16;i=i+1){ Object.defineProperty(proto, 'p'+i, { get:function(){return 1}, set:function(v){}, configurable:true }); } Object.defineProperty(proto, 'x', { get:function(){return 'g'}, set:function(v){hit='set:'+v}, configurable:true }); __forceMinorGC(); var d=Object.getOwnPropertyDescriptor(proto,'x'); var child=Object.create(proto); child.x=9; return [typeof d.get, typeof d.set, child.x, hit, Object.prototype.hasOwnProperty.call(child,'x')].join(':');})()"
        "function:function:g:set:9:false"

    testPageScript "getOwnPropertyDescriptor sees dynamic-map data property"
        "var o={}; Object.defineProperty(o,'shadowRoot',{get:function(){return 2},configurable:true}); var k='attachShadow'; o[k]=function(){return 1}; var d=Object.getOwnPropertyDescriptor(o,k); [Object.getOwnPropertyNames(o).join(','),d&&d.value===o.attachShadow,typeof (d&&d.value),d&&d.writable,d&&d.enumerable,d&&d.configurable].join(':')"
        "shadowRoot,attachShadow:true:function:true:true:true"

    testStrictBaselineV4 "strict v4 named write IC keeps inherited setter live"
        "(function(){var count=0; var proto={}; Object.defineProperty(proto,'x',{set:function(v){count=count+v},configurable:true}); var o=Object.create(proto); function write(v){o.x=v;} write(1); write(2); write(3); return count + ':' + Object.prototype.hasOwnProperty.call(o,'x');})()"
        "6:false"

    testStrictBaselineV4 "strict v4 named write IC skips non-writable own data"
        "(function(){var o={}; Object.defineProperty(o,'x',{value:1,writable:false,configurable:true}); function write(v){o.x=v;} write(2); write(3); return o.x;})()"
        "1"

    testStrictBaselineV4 "strict v4 named write IC keeps own data live across GC"
        "(function(){function churn(){var junk=[]; for(var i=0;i<4096;i=i+1) junk.push({v:i}); return junk.length;} var o={}; function write(v){o.x=v;} write(1); churn(); __forceMinorGC(); write(2); return o.x;})()"
        "2"

    testStrictBaselineV4PerfMax "strict v4 named write IC caches dynamic-map fields"
        "(function(){var o={base:1}; var k='dyn'+'Key'; o[k]=0; function write(v){o.dynKey=v;} for(var i=0;i<50000;i=i+1){write(i);} return o.dynKey+':'+Object.keys(o).sort().join(',');})()"
        "49999:base,dynKey"
        None
        (Some 64L)

    testStrictBaselineV4PerfMax "strict v4 computed write IC caches dynamic-map fields"
        "(function(){var o={base:1}; var k='dyn'+'Key'; o[k]=0; function write(v){o[k]=v;} for(var i=0;i<50000;i=i+1){write(i);} return o.dynKey+':'+Object.keys(o).sort().join(',');})()"
        "49999:base,dynKey"
        None
        (Some 64L)

    testStrictBaselineV4 "strict v4 computed write IC checks runtime key"
        "(function(){var o={}; var a='a', b='b'; function write(k,v){o[k]=v;} write(a,1); write(b,2); write(a,3); return o.a+':'+o.b+':'+Object.keys(o).sort().join(',');})()"
        "3:2:a,b"

    testStrictBaselineV4PerfMax "strict v4 computed write IC tolerates key churn"
        "(function(){var o={}; function write(k,v){o[k]=v;} for(var i=0;i<2000;i=i+1){write('k'+i,i);} write('hot',0); for(var j=0;j<1000;j=j+1){write('hot',j);} return o.k0+':'+o.k1999+':'+o.hot+':'+Object.keys(o).length;})()"
        "0:1999:999:2001"
        None
        (Some 2600L)

    testStrictBaselineV4PerfMax "strict v4 named read IC slots are site-local"
        "(function(){var a={x:1,a:1}; var b={y:1,x:2}; function ra(){return a.x;} function rb(){return b.x;} var s=0; for(var i=0;i<200;i=i+1){s=s+ra()+rb();} return s;})()"
        "600"
        (Some 12L)
        None

    testStrictBaselineV4PerfMaxGet "strict v4 named read IC handles polymorphic own data shapes"
        "(function(){function cb(){return 1;} var jobs=[]; for(var i=0;i<4;i=i+1){var o={}; if(i&1)o.preA=i; if(i&2)o.preB=i; o.callback=cb; o.removed=false; jobs.push(o);} function scan(){var s=0; for(var i=0;i<jobs.length;i=i+1){var j=jobs[i]; if(!j.removed)s=s+j.callback();} return s;} var total=0; for(var k=0;k<4000;k=k+1) total=total+scan(); return total;})()"
        "16000"
        (Some 64L)
        (Some 64L)

    testStrictBaselineV4PerfMax "strict v4 named write IC slots are site-local"
        "(function(){var a={x:0,a:1}; var b={y:1,x:0}; function wa(v){a.x=v;} function wb(v){b.x=v;} for(var i=0;i<200;i=i+1){wa(i); wb(i+1);} return a.x + ':' + b.x;})()"
        "199:200"
        (Some 12L)
        (Some 30L)

    testStrictBaselineV4PerfMaxGet "strict v4 global binding read IC caches data slots"
        "(function(){globalThis.__gic=1; function r(){return __gic;} var s=0; for(var i=0;i<50000;i=i+1){s=s+r();} __gic=2; s=s+r(); delete globalThis.__gic; return s;})()"
        "50002"
        (Some 16L)
        (Some 16L)

    testStrictBaselineV4 "strict v4 global binding read IC invokes accessors"
        "(function(){var c=0; Object.defineProperty(globalThis,'__gicAcc',{get:function(){c=c+1;return 3;}, configurable:true}); function r(){return __gicAcc;} var s=0; for(var i=0;i<4;i=i+1){s=s+r();} delete globalThis.__gicAcc; return s+':'+c;})()"
        "12:4"

    testPageScript "Function.apply throw reaches caller catch"
        "function g(){ throw Error('x'); } var out; try { g.apply(null, []); out = 'after'; } catch(e) { out = 'caught:' + e.name; } out"
        "caught:Error"

    testPageScript "Function.call throw reaches caller catch"
        "function g(){ throw Error('x'); } var out; try { g.call(null); out = 'after'; } catch(e) { out = 'caught:' + e.name; } out"
        "caught:Error"

    testPageScript "Function.apply with arguments throw reaches catch"
        "function g(){ throw Error('x'); } function f(){ var out; try { g.apply(null, arguments); out = 'after'; } catch(e) { out = 'caught:' + e.name; } return out; } f('a')"
        "caught:Error"

    testPageScript "Function.apply non-callable target throws TypeError"
        "var out=''; try { Function.prototype.apply.call(3, null, []); out='no'; } catch(e) { out = e && e.name ? e.name : String(e); } out"
        "TypeError"

    testFnApplyBadTraceSnapshotTarget()
    testSnapshotRelocatesWhenSavedExecBaseOccupied()

    testPageScript "Function.apply follows forwarded indexed args array"
        "function capture(){return arguments.length + ':' + arguments[0] + ':' + arguments[8];} var a=[]; for (var i=0;i<9;i++) a[i]=i+1; capture.apply(null,a)"
        "9:1:9"

    testPageScript "Function.apply preserves forwarded decorator args"
        "function zG(){for(var R=Number(this),U=[],b=R;b<arguments.length;b++)U[b-R]=arguments[b];return U} function Ku(R){return R instanceof Array?R:Array.prototype.slice.call(R)} function c53(R){return function(){var U=zG.apply(0,arguments);return function(b,Q,l){return R.apply(null,Ku(U))(b,Q,l)}}} function gjB(){var R=zG.apply(0,arguments);if(R.length===0)throw Error('fe');return function(U,b){return b+'('+R.join(',')+')'}} function qP(){return c53(gjB).apply(null,Ku(zG.apply(0,arguments)))} var f=qP('icon','active','defaultToFilled','size','targetContainer','isAttached','isDarkTheme','gradientColor','iconFilter'); f({}, 'handlePropertyChange', {})"
        "handlePropertyChange(icon,active,defaultToFilled,size,targetContainer,isAttached,isDarkTheme,gradientColor,iconFilter)"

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

    testStrictBaselineV4 "strict v4 function own apply overrides prototype fast path"
        "function f(){}; f.apply = function(){ return 'own:' + this.name; }; f.apply()"
        "own:f"

    testStrictBaselineV4 "strict v4 Function.prototype apply mutation stays live"
        "var old = Function.prototype.apply; Function.prototype.apply = function(){ return 'proto:' + this.name; }; function f(){}; var r = f.apply(null, []); Function.prototype.apply = old; r"
        "proto:f"

    testStrictBaselineV4 "strict v4 Function.prototype getter still invokes"
        "Object.defineProperty(Function.prototype, '__ytProbe', { configurable: true, get: function(){ return 'get:' + this.name; } }); function f(){}; var r = f.__ytProbe; delete Function.prototype.__ytProbe; r"
        "get:f"

    testStrictBaselineV4PerfMaxGet "strict v4 function prototype IC caches apply reads"
        "(function(){function f(){} var s=0; for(var i=0;i<50000;i=i+1){ if(typeof f.apply === 'function') s=s+1; } return s;})()"
        "50000"
        (Some 12L)
        (Some 12L)

    testStrictBaselineV4 "strict v4 function prototype IC misses after static proto install"
        "(function(){function A(){} A.apply=function(){ return this === B ? 'static' : 'bad'; }; function B(){} var before=typeof B.apply; Object.setPrototypeOf(B,A); return before + ':' + B.apply();})()"
        "function:static"

    testStrictBaselineV4 "strict v4 function prototype read still creates constructor link"
        "function C(){}; var p = C.prototype; String(p.constructor === C) + ':' + String(Object.getPrototypeOf(p) === Object.prototype)"
        "true:true"

    testStrictBaselineV4 "strict v4 function lazy prototype preserves existing statics"
        "function F(){}; F.x = 1; var p1 = F.prototype; var p2 = F.prototype; var d = Object.getOwnPropertyDescriptor(F, 'prototype'); var dx = Object.getOwnPropertyDescriptor(F, 'x'); (p1 === p2) + ':' + Object.getOwnPropertyNames(F).join(',') + ':' + F.x + ':' + (d && d.value === p1) + ':' + (dx && dx.value)"
        "true:prototype,x:1:true:1"

    testStrictBaselineV4PerfMaxGet "strict v4 function companion IC caches lazy prototype"
        "(function(){function F(){} F.x=1; var p=F.prototype; var s=0; for(var i=0;i<50000;i=i+1){ if(F.prototype===p)s=s+1; } return s;})()"
        "50000"
        (Some 8L)
        (Some 8L)

    testStrictBaselineV4PerfMaxGet "strict v4 function companion method IC caches statics"
        "(function(){function F(){} F.m=function(){return 1;}; var s=0; for(var i=0;i<50000;i=i+1){ s=s+F.m(); } return s;})()"
        "50000"
        (Some 8L)
        (Some 8L)

    testStrictBaselineV4 "strict v4 function computed statics enumerate and assign"
        "function F(){}; var k = 'dyn_' + 7; F[k] = 11; F.named = 13; var keys = Object.keys(F).sort().join(','); var copy = Object.assign({}, F); (keys.indexOf(k) >= 0) + ':' + copy[k] + ':' + copy.named + ':' + F[k]"
        "true:11:13:11"

    testFunctionComputedStaticsUseMapShapeBudget()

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

    testPageScript "missing global function ReferenceError exposes binding name"
        "(function(){ try { missingFunctionReferenceDiagnostic(); return 'after'; } catch(e) { return e.name + ':' + e.missingGlobalName; } })()"
        "ReferenceError:missingFunctionReferenceDiagnostic"

    testPageScript "missing global read ReferenceError exposes binding name"
        "(function(){ try { missingReferenceDiagnostic; return 'after'; } catch(e) { return e.name + ':' + e.missingGlobalName; } })()"
        "ReferenceError:missingReferenceDiagnostic"

    testPageScript "typeof missing global read stays undefined"
        "(function(){ try { return typeof missingTypeofReferenceDiagnostic; } catch(e) { return e.name + ':' + e.missingGlobalName; } })()"
        "undefined"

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

    testGlobalAfterPageScript "promise executor arrow captures constructor this resolver"
        "class Deferred { constructor(){ this.promise = new Promise((resolve, reject) => { this.resolve = resolve; this.reject = reject; }); } } var d = new Deferred(); var surface = typeof d.resolve + ':' + typeof d.reject; d.promise.then(function(value){ globalThis.__arrow_deferred_done = surface + ':' + value; }); d.resolve('ok');"
        "__arrow_deferred_done"
        "function:function:ok"

    testStrictBaselineV4DeferredBodies "deferred v4 promise executor arrow captures constructor this"
        "'use strict'; class Deferred { constructor(){ this.promise = new Promise((resolve, reject) => { this.resolve = resolve; this.reject = reject; }); } } var c0 = compiledCountNative(); var d = new Deferred(); var c1 = compiledCountNative(); var surface = typeof d.resolve + ':' + typeof d.reject; d.resolve('ok'); surface + ':' + String(c1 > c0)"
        "function:function:true"

    testPageScript "nested arrow captures nearest ordinary function this"
        "var outer = { x: 1, m: function(){ return (function(){ return (() => this.x)(); }).call({ x: 3 }); } }; outer.m()"
        "3"

    testGlobalAfterPageScript "late then on already-resolved promise runs"
        "var resolveReady; var ready = new Promise(function(resolve){ resolveReady = resolve; }); resolveReady('ready'); ready.then(function(value){ globalThis.__late_then_ready = value; });"
        "__late_then_ready"
        "ready"

    testGlobalAfterPageScript "Promise.withResolvers returns controlled capability"
        "var cap = Promise.withResolvers(); var surface = typeof Promise.withResolvers + ':' + typeof cap.promise + ':' + typeof cap.resolve + ':' + typeof cap.reject; cap.promise.then(function(value){ globalThis.__promise_with_resolvers = surface + ':' + value; }); cap.resolve('ok');"
        "__promise_with_resolvers"
        "function:object:function:function:ok"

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

    testPageScript "static object literal duplicate slots survive transition"
        "var o = { a: 1, b: 2, a: 3 }; o.c = 4; String(o.a) + ',' + String(o.b) + ',' + String(o.c) + ',' + Object.keys(o).join('|')"
        "3,2,4,a|b|c"

    testPageScript "large shape sibling transitions stay isolated"
        "function makeBase(){ var o = {}; for (var i = 0; i < 45; i++) o['p' + i] = i; return o; } var a = makeBase(); var b = makeBase(); a.ax = 1; b.by = 2; String(a.by) + ',' + String(b.ax) + ',' + String(a.ax) + ',' + String(b.by) + ',' + String(Object.keys(a).length) + ',' + String(Object.keys(b).length)"
        "undefined,undefined,1,2,46,46"

    testPageScript "large shape chain preserves keys"
        "var o = {}; for (var i = 0; i < 300; i++) o['p' + i] = i; String(o.p0 + o.p299) + ',' + String(Object.keys(o).length)"
        "299,300"

    let globalHoistBatch prefix =
        [ 1 .. 180 ]
        |> List.map (fun i -> sprintf "function %s%d(){ return %d; }\n" prefix i i)
        |> String.concat ""

    testPageScript "global hoist pressure preserves core globals"
        (globalHoistBatch "__globalHoistA" +
         globalHoistBatch "__globalHoistB" +
         "typeof Promise + ':' + typeof Promise.resolve + ':' + typeof Array.isArray")
        "function:function:function"

    testRuntimeShapeTransitionCacheReuse()
    testNamedParentFanoutAddsUseMap()
    testDynMapDefinePropertyDescriptorShapeBudget()

    printfn ""
    printfn "--- Baseline function escape analysis ---"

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

    testStrictBaselineV4DeferredBodies "deferred v4 body compiles on first call"
        "var holder = (function(){ var seed = 40; function cold(n){ function nested(m){ return seed + n + m; } return nested(0); } return { cold: cold }; })(); var c0 = compiledCountNative(); var fn = holder.cold; var c1 = compiledCountNative(); var out = fn(2); var c2 = compiledCountNative(); String((c1 - c0) === 0) + ',' + String((c2 - c1) > 0) + ',' + String(out)"
        "true,true,42"

    testStrictBaselineV4DeferredBodiesWithCallbackGc "deferred v4 first call refreshes forwarded frame"
        "var holder = (function(){ var seed = { v: 5 }; return { x: 10, cold: function(a, b){ return this.x + ':' + a.v + ':' + b.v + ':' + seed.v + ':' + (this === holder) + ':' + (a.keep === holder); } }; })(); var a = { v: 1, keep: holder }; var b = { v: 2 }; holder.cold(a, b)"
        "10:1:2:5:true:true"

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
    printfn "--- Baseline control-flow semantics ---"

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

    testStrictBaselineV4 "strict v4 heap number relational does not compare allocation order"
        "var a = Date.now(); var b = a + 13.666667; var c = a + 1; [a < b, a <= b, c < b, c >= b, (a + 100) >= b, (b - a) > 13, (b - a) < 14].join(':')"
        "true:true:true:false:true:true:true"

    testStrictBaselineV4 "strict v4 relational unordered comparisons are false"
        "[undefined >= 0, undefined <= 0, NaN >= 0, NaN <= 0, NaN < 0, NaN > 0, null >= 0, null <= 0].join(':')"
        "false:false:false:false:false:false:true:true"

    testStrictBaselineV4 "strict v4 omitted media slice length falls back to range length"
        "class Rz{constructor(R,K){this.start=R;this.end=K;this.length=K-R+1}} class AN{constructor(x,A){this.range=x;this.A=A>=0?A:this.range?this.range.length:NaN}} var r=new Rz(0,629); var a=new AN(r, void 0); a.A + ':' + r.length"
        "630:630"

    testStrictBaselineV4RestoresActiveFunctionDiagnostic()

    testStrictBaselineV4 "strict v4 YouTube scheduler deadline drain loop"
        "var hits = []; function R(a) { a.g = 0; } function O(a) { a(); } function na(a) {} function U(a) { return false; } function V(a, b, c) { a.C && a.m === 4 && a.g || R(a); a.l = true; b = Date.now() + (b || a.o); for (var d = a.i[5]; d.length;) { var e = d.shift(), f = a.h[e]; delete a.h[e]; if (f) try { f(c); } catch (ta) {} } for (d = a.i[4]; d.length;) c = d.shift(), e = a.h[c], delete a.h[c], e && O(e); d = a.G ? 0 : 1; d = a.j > d ? a.j : d; if (!(Date.now() >= b)) { do { a: { c = a; e = d; for (f = 3; f >= e; f--) for (var v = c.i[f]; v.length;) { var ca = v.shift(), da = c.h[ca]; delete c.h[ca]; if (da) { c = da; break a; } } c = null; } c && O(c); } while (c && Date.now() < b); } a.l = false; na(a); a.o = 13.666667; U(a) && a.start(); } var s = { i: [[], [], [], [4, 17], [], []], h: { 4: function() { hits.push(4); }, 17: function() { hits.push(17); } }, G: false, j: 0, C: true, m: 3, g: 1, l: false, o: 13.666667 }; V(s, void 0, 123); hits.join(',') + '|' + s.i[3].length"
        "4,17|0"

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
    printfn "--- Computed primitive property keys ---"

    testPageScript "computed undefined and null keys round-trip"
        "var o = {}; o[undefined] = 41; var p = {}; p[null] = 42; [o[undefined], o['undefined'], p[null], p['null']].join(',')"
        "41,41,42,42"

    testPageScript "computed boolean keys round-trip"
        "var o = {}; o[true] = 't'; o[false] = 'f'; [o[true], o['true'], o[false], o['false']].join(',')"
        "t,t,f,f"

    testPageScript "computed primitive delete uses string key"
        "var o = {}; o[undefined] = 1; o[null] = 2; delete o[undefined]; [String(o['undefined']), o['null']].join(',')"
        "undefined,2"

    testPageScript "YouTube observer set map accepts undefined component name"
        "var VYP = {}; function uIa(R,U){ VYP[R] != null || (VYP[R] = new Set); VYP[R].add(U); return VYP[R].has(U) + ':' + typeof VYP[R].add; } uIa(undefined, 'observer') + '|' + uIa(null, 'observer')"
        "true:function|true:function"

    printfn ""
    printfn "--- String.split with regex capture groups ---"

    test "split with regex capture group"
        "'display:flex'.split(/:([^]+)/).join(',')"
        "display,flex,"

    test "split with regex capture group multiple"
        "'a1b2c'.split(/([0-9])/).join(',')"
        "a,1,b,2,c"

    testPageScript "unicode property number escapes"
        "/\\p{N}/u.test('5') + ':' + /\\P{N}/u.test('5') + ':' + /\\P{N}/u.test('x') + ':' + /\\p{N}/u.test('\\u0661')"
        "true:false:true:true"

    testPageScript "XRegExp unicode token parser captures property"
        "var m = /\\\\([pP])(?:{(\\^?)([^}]*)}|([A-Za-z]))/.exec('\\\\P{N}'); [m[0], m[1], m[2], m[3], m[4]].join(',')"
        "\\P{N},P,,N,"

    testPageScript "regex literal brace at group start"
        "var a = /(?:{(\\^?)([^}]*)}|([A-Za-z]))/.exec('{N}'); var b = /(?:a|{2})/.exec('{2}'); [a[0], a[1], a[2], a[3], b[0]].join(',')"
        "{N},,N,,{2}"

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

    testPageScript "async function returns promise before pending await"
        "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var y = await p; return y + 1; } var r = f(); String(!!r && typeof r.then === 'function') + ':' + String(resolveP !== undefined)"
        "true:true"
    testMicrotaskThrowAfterTopLevelReturnUsesFreshEntryFrame ()

    printfn ""
    printfn "--- Baseline OSR linearity ---"
    Js.Program.resetEngineForTesting()
    runBaselineOsrLinearityPrelude ()
    // Synthetic Linearity/JSIR tests touch process-local compiler state.
    // Runtime descriptor materialization must start from compiler-owned
    // per-program frame metadata and fresh lowering callbacks.
    Js.Program.resetEngineForTesting()
    testBaselineAwaitOsrDescriptorsStayLazyForUnusedDeferredBody ()
    testBaselineAwaitOsrDescriptorsMaterializeForInvokedAwait ()
    testBaselineAwaitOsrAnonymousFunctionExpressionResumesByCanonicalOrdinal ()
    testBaselineAwaitOsrOnlySuspendsPendingAwait ()
    testBaselineAwaitOsrBuiltinCall4WordClearsOnProcessReset ()
    testBaselineAwaitOsrLowSettleUsesContextReactionDrain ()
    testBaselineAwaitOsrDescriptorsMaterializePerCanonicalAwaitSite ()
    testBaselineEntryClearsStalePendingExceptionBeforeDeferredHoist ()
    testBaselineAwaitOsrDescriptorMaterializationSlicesLargeSource ()
    testBaselineAwaitOsrDescriptorMaterializationSupportsHeapNumberLiterals ()
    testBaselineAwaitOsrDescriptorMaterializationSlicesLargeTargetFunction ()
    testBaselineAwaitOsrDescriptorMaterializationPreservesTailAfterNestedAwait ()
    testBaselineAwaitOsrDescriptorMaterializationSlicesExpressionWindow ()
    testBaselineAwaitOsrDescriptorMaterializationSlicesAncestorFunction ()
    testBaselineAwaitOsrDescriptorMaterializationSlicesAncestorContainers ()
    testBaselineAwaitOsrDescriptorMaterializationSlicesCallArgumentWindow ()
    testBaselineAwaitOsrDescriptorCapturesEvalOperandsByFrameOrigin ()

    if System.Environment.GetEnvironmentVariable("JS_BASELINE_AWAIT_OSR_SCAFFOLD") = "1"
       && System.Environment.GetEnvironmentVariable("JS_BASELINE_OSR_PROMISE_RESUME_SCAFFOLD") = "1" then
        let prevBaseline = Js.Compile.Compile.useBaselineJIT
        let prevBaselineV4 = System.Environment.GetEnvironmentVariable("JS_BASELINE_V4")
        Js.Compile.Compile.useBaselineJIT <- true
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
        printfn ""
        printfn "--- baseline await OSR scaffold ---"
        testGlobalAfterRun "async await resolves scaffold promise"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 2; var y = await p; return x + y; } f().then(function(v){ globalThis.__osr_async_promise_value = v; }); resolveP(5);"
            "__osr_async_promise_value"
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
        testGlobalAfterRun "async awaited expression statement preserves call"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var seen = ''; function cb(v){ seen = v; } cb(await p); return 'done:' + seen; } f().then(function(v){ globalThis.__osr_expr_stmt_call = v; }); resolveP('ok');"
            "__osr_expr_stmt_call"
            "done:ok"
        testGlobalAfterRun "async awaited optional call preserves local box"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var seen = ''; function cb(v){ seen = v; } cb?.(await p); return 'done:' + seen; } f().then(function(v){ globalThis.__osr_optional_expr_stmt_call = v; }); resolveP('ok');"
            "__osr_optional_expr_stmt_call"
            "done:ok"
        testGlobalAfterRun "async awaited expression statement preserves assignment"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var obj = {}; obj.x = await p; return obj.x; } f().then(function(v){ globalThis.__osr_expr_stmt_assign = v; }); resolveP(17);"
            "__osr_expr_stmt_assign"
            "17"
        testGlobalAfterRun "async sequence head side effect survives await lowering"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var seen = 0; (seen = 5, await p); return seen; } f().then(function(v){ globalThis.__osr_sequence_head = v; }); resolveP(1);"
            "__osr_sequence_head"
            "5"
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
        testGlobalAfterRun "async rejected expression catch chains cleanly"
            "var rejectP; var p = new Promise(function(resolve, reject){ rejectP = reject; }); async function f(){ try { return 1 + await p; } catch(e) { return e + 2; } } f().then(function(v){ return v + 1; }, function(e){ return 1000 + e; }).then(function(v){ globalThis.__osr_rejected_expr_catch_chain = v; }, function(e){ globalThis.__osr_rejected_expr_catch_chain = 2000 + e; }); rejectP(7);"
            "__osr_rejected_expr_catch_chain"
            "10"
        testGlobalAfterRun "async rejected statement catch clears queued microtask"
            "var rejectP; var p = new Promise(function(resolve, reject){ rejectP = reject; }); async function f(){ try { await p; return 1; } catch(e) { return e + 1; } } f().then(function(v){ queueMicrotask(function(){ globalThis.__osr_rejected_stmt_catch_microtask = v + 1; }); }, function(e){ globalThis.__osr_rejected_stmt_catch_microtask = 1000 + e; }); rejectP(7);"
            "__osr_rejected_stmt_catch_microtask"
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
        testGlobalAfterRun "async await in call argument preserves nested callee"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function outer(){ var got = ''; var f = { text: async function(){ return await p; } }; function cb(v){ got = v; } cb(await f.text()); return got; } outer().then(function(v){ globalThis.__osr_await_nested_callee = v; }); resolveP('ok');"
            "__osr_await_nested_callee"
            "ok"
        testGlobalAfterRun "async await in optional call argument preserves callee"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function outer(){ var got = ''; var f = { text: async function(){ return await p; } }; function cb(v){ got = v; } cb?.(await f.text()); return got; } outer().then(function(v){ globalThis.__osr_await_optional_nested_callee = v; }); resolveP('ok');"
            "__osr_await_optional_nested_callee"
            "ok"
        testGlobalAfterRun "async await in call argument preserves pre-await callee side effect"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); var order = ''; function getCb(){ order = order + 'G'; return function(v){ order = order + 'C' + v; }; } async function f(){ getCb()(await p); return order; } f().then(function(v){ globalThis.__osr_await_call_eval_order = v; }); order = order + 'S'; resolveP('ok');"
            "__osr_await_call_eval_order"
            "GSCok"
        testGlobalAfterRun "async await captures multiple pre-await result slots in order"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); var n = 0; function next(){ n = n + 1; return n; } async function outer(){ function cb(a,b,c){ return '' + a + ':' + b + ':' + c + ':' + n; } return cb(next(), next(), await p); } outer().then(function(v){ globalThis.__osr_await_multi_result_slots = v; }); resolveP('ok');"
            "__osr_await_multi_result_slots"
            "1:2:ok:2"
        testGlobalAfterRun "async await keeps pre-await local operand by stack slot"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); var setX; async function outer(){ var x = 'old'; setX = function(v){ x = v; }; function cb(a,b,c){ return a + '|' + b + '|' + c; } return cb(x, await p, x); } outer().then(function(v){ globalThis.__osr_await_local_stack_slot = v; }); setX('new'); resolveP('mid');"
            "__osr_await_local_stack_slot"
            "old|mid|new"
        testGlobalAfterRun "async await returned async promise preserves value"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function outer(){ var f = { text: async function(){ return await p; } }; async function send(cb){ cb(await f.text()); return 'sent'; } var got = ''; return await send(function(v){ got = v; }) + ':' + got; } outer().then(function(v){ globalThis.__osr_nested_async_return = v; }); resolveP('ok');"
            "__osr_nested_async_return"
            "sent:ok"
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
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", prevBaselineV4)

    printfn ""
    printfn "--- Strict v4 object descriptor builtins ---"

    testStrictBaselineV4 "strict v4 defineProperty data descriptors"
        "var v = {}; Object.defineProperty(v, 'x', { value: 5 }); var dx = Object.getOwnPropertyDescriptor(v, 'x'); var o = { a: 1, b: 2 }; Object.defineProperty(o, 'hidden', { value: 5, enumerable: false, writable: true, configurable: true }); Object.defineProperty(o, 'a', { enumerable: false }); var keys = Object.keys(o); var dh = Object.getOwnPropertyDescriptor(o, 'hidden'); var da = Object.getOwnPropertyDescriptor(o, 'a'); v.x + ':' + Object.keys(v).length + ':' + dx.enumerable + ':' + dx.writable + ':' + dx.configurable + '|' + o.hidden + ':' + keys.length + ':' + keys[0] + ':' + dh.enumerable + ':' + dh.writable + ':' + dh.configurable + ':' + da.enumerable + ':' + da.writable + ':' + da.configurable + ':' + o.a + ':' + o.b"
        "5:0:false:false:false|5:1:b:false:true:true:false:true:true:1:2"

    testStrictBaselineV4 "strict v4 defineProperty writable-only new descriptor"
        "var o = {}; Object.defineProperty(o, 'x', { value: 1, writable: true }); o.x = 2; var d = Object.getOwnPropertyDescriptor(o, 'x'); [o.x, d.writable, d.enumerable, d.configurable, Object.keys(o).length].join(':')"
        "2:true:false:false:0"

    testStrictBaselineV4 "strict v4 Reflect.defineProperty descriptors"
        "var o = {}; var ok = Reflect.defineProperty(o, 'x', { value: 5 }); var d = Object.getOwnPropertyDescriptor(o, 'x'); ok + ':' + o.x + ':' + Object.keys(o).length + ':' + d.enumerable + ':' + d.writable + ':' + d.configurable"
        "true:5:0:false:false:false"

    testStrictBaselineV4 "strict v4 delete helpers stay jit-owned"
        "var o = { a: 1, b: 2, c: 3, d: 4, e: 5 }; var r = []; r.push(delete o.a); r.push(delete o['b']); r.push(Reflect.deleteProperty(o, 'c')); r.push(objDeleteByNameOp(o, 'd')); r.push(objDeleteByKeyOp(o, 'e')); r.push(Object.keys(o).join(',')); r.join(':')"
        "true:true:true:true:true:"

    testStrictBaselineV4 "strict v4 instanceof helper stays jit-owned"
        "function C() {} var c = new C(); var f = function() {}; jsInstanceOfOp([], Array) + ':' + jsInstanceOfOp(f, Function) + ':' + jsInstanceOfOp(c, C) + ':' + ([] instanceof Array)"
        "true:true:true:true"

    testStrictBaselineV4 "strict v4 instanceof primitive left sides are false"
        "function C() {} var u; ('x' instanceof C) + ':' + (42 instanceof C) + ':' + (true instanceof C) + ':' + (null instanceof C) + ':' + (u instanceof C) + ':' + jsInstanceOfOp('#543005', C)"
        "false:false:false:false:false:false"

    testStrictBaselineV4 "strict v4 for-in helper stays jit-owned"
        "var proto = { inherited: 11 }; Object.defineProperty(proto, 'hidden', { value: 13, enumerable: false }); var child = Object.create(proto, { own: { value: 7, enumerable: true } }); var direct = forInKeysIter(child).join(','); var loop = ''; for (var k in child) { loop = loop + k + ':' + child[k] + ';'; } direct + '|' + loop"
        "own,inherited|own:7;inherited:11;"

    testStrictBaselineV4 "strict v4 Proxy placeholder stays jit-owned"
        "var target = { a: 1 }; var proxy = new Proxy(target, {}); (proxy === target) + ':' + proxy.a"
        "true:1"

    testStrictBaselineV4 "strict v4 Object.defineProperties stays jit-owned"
        "var proto = { p: 3 }; var o = Object.create(proto); var target = {}; Object.setPrototypeOf(target, proto); var ret = Object.defineProperties(o, { x: { value: 7, enumerable: true }, y: { value: 9, enumerable: false } }); var dx = Object.getOwnPropertyDescriptor(o, 'x'); var dy = Object.getOwnPropertyDescriptor(o, 'y'); var r = []; r.push(ret === o); r.push(o.p); r.push(target.p); r.push(o.x); r.push(Object.keys(o).join(',')); r.push(dx.enumerable); r.push(dy.enumerable); r.join(':')"
        "true:3:3:7:x:true:false"

    testStrictBaselineV4 "strict v4 Object.setPrototypeOf links function constructors"
        "function A(){} A.answer = 42; function B(){} var ret = Object.setPrototypeOf(B, A); var p0 = Object.getPrototypeOf(B) === A; var p1 = B.__proto__ === A; var p2 = B.answer; var p3 = ret === B; Object.setPrototypeOf(B, null); [p0, p1, p2, p3, Object.getPrototypeOf(B) === null].join(':')"
        "true:true:42:true:true"

    testStrictBaselineV4 "strict v4 function inherited statics are not own properties"
        "function A(){} A.answer = 42; Object.defineProperty(A, 'observedAttributes', { configurable: true, get: function(){ return ['x']; } }); function B(){} Object.setPrototypeOf(B, A); [B.answer, B.observedAttributes[0], 'answer' in B, Object.prototype.hasOwnProperty.call(B, 'answer'), String(Object.getOwnPropertyDescriptor(B, 'answer')), Object.keys(B).indexOf('__proto__'), Object.getOwnPropertyNames(B).indexOf('__proto__'), Object.prototype.hasOwnProperty.call(B, '__proto__'), String(Object.getOwnPropertyDescriptor(B, '__proto__'))].join(':')"
        "42:x:true:false:undefined:-1:-1:false:undefined"

    testStrictBaselineV4 "strict v4 Polymer-style function inheritance chain"
        "function CkD(p){ function F(){} F.prototype = p; return new F; } function K(R, U){ R.prototype = CkD(U.prototype); R.prototype.constructor = R; Object.setPrototypeOf(R, U); R.superClass_ = U.prototype; } function A(){} A.prototype.connectedCallback = function(){ return 'a'; }; function B(){ return A.apply(this, arguments) || this; } K(B, A); function C(){ return B.apply(this, arguments) || this; } K(C, B); function D(){ return C.apply(this, arguments) || this; } K(D, C); var U = D; for (var i = 0; i < 3; i++) U = Object.getPrototypeOf(U); var before = typeof U.prototype.connectedCallback; var deleted = delete U.prototype.connectedCallback; [U === A, before, deleted, typeof A.prototype.connectedCallback, Object.getPrototypeOf(D) === C, Object.getPrototypeOf(C) === B, Object.getPrototypeOf(B) === A].join(':')"
        "true:function:true:undefined:true:true:true"

    testStrictBaselineV4 "strict v4 defineProperties preserves lazy function prototype"
        "function Base(){} Object.defineProperties(Base, { x: { configurable: true, enumerable: true, value: 1 } }); var p = Base.prototype; var d = Object.getOwnPropertyDescriptor(Base, 'prototype'); [Base.x, p.constructor === Base, d.value === p, Object.getOwnPropertyNames(p).join(',')].join(':')"
        "1:true:true:constructor"

    testStrictBaselineV4 "strict v4 function accessor descriptors stay visible"
        "function Base(){} Object.defineProperties(Base, { observedAttributes: { configurable: true, enumerable: true, get: function(){ return ['data-x']; } } }); function Mid(){} Mid.prototype = Object.create(Base.prototype); Mid.prototype.constructor = Mid; function Leaf(){} Leaf.prototype = Object.create(Mid.prototype); Leaf.prototype.constructor = Leaf; var direct = Object.getOwnPropertyDescriptor(Base, 'observedAttributes'); var find = function(R){ for (; R;) { var d = Object.getOwnPropertyDescriptor(R, 'observedAttributes'); if (d) return d.get; R = Object.getPrototypeOf(R.prototype).constructor; } return function(){ return []; }; }; [typeof direct.get, direct.enumerable, direct.configurable, Base.observedAttributes[0], find(Leaf).call(Leaf)[0]].join(':')"
        "function:true:true:data-x:data-x"

    testStrictBaselineV4 "strict v4 assign skips non-enumerables"
        "var target = { a: 1 }; var source1 = { b: 2 }; var source2 = { a: 3, c: 4 }; Reflect.defineProperty(source2, 'hidden', { value: 5, enumerable: false, writable: true, configurable: true }); var result = Object.assign(target, source1, source2, null, undefined); var keys = Object.keys(source2); var desc = Object.getOwnPropertyDescriptor(source2, 'hidden'); (result === target) + ':' + target.a + ':' + target.b + ':' + target.c + ':' + target.hidden + ':' + keys.length + ':' + keys[0] + ':' + keys[1] + ':' + desc.enumerable + ':' + desc.writable + ':' + desc.configurable"
        "true:3:2:4:undefined:2:a:c:false:true:true"

    testStrictBaselineV4 "strict v4 Object freeze seal statics return targets"
        "var a = { x: 1 }; var b = { y: 2 }; var c = { z: 3 }; var sealed = Object.seal(a); var frozen = Object.freeze(b); var prevented = Object.preventExtensions(c); [sealed === a, frozen === b, prevented === c, typeof sealed, Object.prototype.toString.call(sealed), sealed.x, frozen.y, prevented.z, Object.seal(5), Object.freeze(6), Object.preventExtensions(7)].join(':')"
        "true:true:true:object:[object Object]:1:2:3:5:6:7"

    testStrictBaselineV4 "strict v4 Object keys values entries stay jit-owned"
        "var o = { a: 1, b: 2 }; Object.defineProperty(o, 'hidden', { value: 3, enumerable: false }); var keys = Object.keys(o); var values = Object.values(o); var entries = Object.entries(o); keys.join(',') + '|' + values.join(',') + '|' + entries[0][0] + ':' + entries[0][1] + ':' + entries[1][0] + ':' + entries[1][1] + ':' + Object.keys(null).length"
        "a,b|1,2|a:1:b:2:0"

    testStrictBaselineV4 "strict v4 template substitution coerces before method read"
        "function f(z){var D=[];if(z)for(let [Q,T]of Object.entries(z)){z=Q;var E=T;if(E===void 0)continue;E=typeof E==='boolean'?`${+E}`:`${E}`.replace(/[:,=]/g,'_');D.push(`${z}.${E}`)}return D.join(';')} f({a:0,b:'x:y=z',c:true,d:void 0})"
        "a.0;b.x_y_z;c.1"

    testStrictBaselineV4 "strict v4 Closure template arrays keep raw through freeze"
        "var a=['<x>']; a.raw=a; Object.freeze(a); Object.freeze(a.raw); [Array.isArray(a),Array.isArray(a.raw),a.raw===a,a.length,a.raw.length,a[0],a.raw[0],Object.isFrozen(a),Object.isFrozen(a.raw)].join(':')"
        "true:true:true:1:1:<x>:<x>:true:true"

    testStrictBaselineV4 "strict v4 Closure substitution helper slices arguments with primitive apply receiver"
        "function SJ(){for(var l=Number(this),f=[],e=l;e<arguments.length;e++)f[e-l]=arguments[e];return f} function caller(){return SJ.apply(1,arguments)} var r0=caller(['<x>']); var r2=caller(['<x>'],'a','b'); [Array.isArray(r0),r0.length,Array.isArray(r2),r2.length,r2[0],r2[1]].join(':')"
        "true:0:true:2:a:b"

    testStrictBaselineV4 "strict v4 Polymer html literal validation accepts Closure prebuilt template arrays"
        "function dp(l){l.raw=l;Object.freeze(l);Object.freeze(l.raw);return l} function SJ(){for(var l=Number(this),f=[],e=l;e<arguments.length;e++)f[e-l]=arguments[e];return f} function hRF(l,f){if(!Array.isArray(l)||!Array.isArray(l.raw)||f.length!==l.length-1)throw new TypeError('Ud');return 'ok'} function NuX(l){var f=SJ.apply(1,arguments);return hRF(l,f)+':'+l[0]+':'+f.length} var z=dp(['<iron-iconset-svg></iron-iconset-svg>']); NuX(z)"
        "ok:<iron-iconset-svg></iron-iconset-svg>:0"

    testStrictBaselineV4 "strict v4 Object create prototype statics stay jit-owned"
        "var proto = { inherited: 11 }; var child = Object.create(proto, { own: { value: 7, enumerable: true } }); var nil = Object.create(null); (Object.getPrototypeOf(child) === proto) + ':' + child.inherited + ':' + child.own + ':' + Object.keys(child).join(',') + ':' + (Object.getPrototypeOf(nil) === null)"
        "true:11:7:own:true"

    testStrictBaselineV4 "strict v4 Object constructor stays jit-owned"
        "var a = Object(); a.x = 5; var b = { y: 7 }; var c = Object(b); var d = new Object(); d.z = 9; a.x + ':' + (c === b) + ':' + d.z"
        "5:true:9"

    testStrictBaselineV4 "strict v4 String and Boolean constructors stay jit-owned"
        "'[' + String() + ']:' + String(12) + ':' + String(false) + ':' + String(null) + ':' + String(undefined) + '|' + Boolean() + ':' + Boolean(0) + ':' + Boolean(1) + ':' + Boolean(null) + ':' + Boolean(false) + ':' + Boolean(true) + ':' + Boolean(String()) + ':' + Boolean('x')"
        "[]:12:false:null:undefined|false:false:true:false:false:true:false:true"

    testStrictBaselineV4 "strict v4 String prototype toString preserves primitive string"
        "var url = '//www.google.com/js/th/hf.js'; url.toString() + '|' + String.prototype.toString.call(url) + '|' + String.prototype.valueOf.call(url)"
        "//www.google.com/js/th/hf.js|//www.google.com/js/th/hf.js|//www.google.com/js/th/hf.js"

    testStrictBaselineV4 "strict v4 strings preserve length past 64k"
        "var chunk=''; for(var j=0;j<1024;j=j+1) chunk+='b'; var s='start:'; for(var i=0;i<128;i=i+1) s+=chunk; s+=':end'; [s.length, s.slice(0,6), s.slice(s.length-4), s.charCodeAt(70000)].join(':')"
        "131082:start:::end:98"

    // --- Tiered shape + per-object dynamic map (runtime/non-interned keys) ---
    // NOTE (v1 enumeration order): keys enumerate shape-props-first, then dynamic-map
    // keys (hash order within the map) — NOT fully interleaved spec insertion order.
    // True interleaved insertion order needs a unified ordered backing store across
    // both tiers; it is a documented follow-up. These tests therefore assert membership
    // + values order-independently (the v1 guarantee), not exact key order.
    testStrictBaselineV4 "strict v4 dynamic map shape+map enumerate membership and values"
        "var o={}; o.a=1; o['x'+1]=2; o.b=3; o['y'+1]=4; Object.keys(o).sort().join(',')+'|'+o.x1+'|'+o.y1+'|'+o.a+'|'+o.b"
        "a,b,x1,y1|2|4|1|3"

    testStrictBaselineV4 "strict v4 dynamic map many runtime keys roundtrip"
        "var m={}; for(var i=0;i<500;i++) m['k'+i]=i; var s=0; for(var i=0;i<500;i++) s+=m['k'+i]; s+'|'+Object.keys(m).length"
        "124750|500"

    testStrictBaselineV4 "strict v4 dynamic map overwrite delete hasOwn in"
        "var m={}; var k='a'+'b'; m[k]=1; m[k]=2; var r1=m[k]; delete m[k]; var r2=m[k]; m['c'+1]=9; r1+'|'+r2+'|'+m.hasOwnProperty('c1')+'|'+('c1' in m)+'|'+('zz' in m)"
        "2|undefined|true|true|false"

    testStrictBaselineV4 "strict v4 dynamic map live count follows delete and restore"
        "var m={}; var k='dyn'+1; m[k]=1; var before=Object.keys(m).length; delete m[k]; var after=Object.keys(m).length; m[k]=3; [before, after, m[k], Object.keys(m).length, Object.keys(m).join(',')].join(':')"
        "1:0:3:1:dyn1"

    testStrictBaselineV4 "strict v4 dynamic map JSON.stringify includes map keys"
        "var m={}; m.a=1; m['b'+1]=2; JSON.stringify(m)"
        "{\"a\":1,\"b1\":2}"

    testStrictBaselineV4PerfMaxGet "strict v4 computed length avoids generic name lookup"
        "(function(){var a=[1,2,3,4]; var t='abcd'; var k='len'+'gth'; var s=0; for(var i=0;i<4000;i=i+1){s=s+a[k]+t[k];} return s;})()"
        "32000"
        (Some 16L)
        (Some 16L)

    testStrictBaselineV4 "strict v4 dynamic map for-in iterates map keys"
        "var m={}; m['p'+1]=1; m['p'+2]=2; var ks=[]; for(var k in m) ks.push(k); ks.sort(); var s=''; for(var i=0;i<ks.length;i++) s+=ks[i]+'='+m[ks[i]]+';'; s"
        "p1=1;p2=2;"

    testStrictBaselineV4 "strict v4 dynamic map mixed named-shape and computed-map props"
        "var m={}; m.foo=1; m['bar'+1]=2; m.baz=3; m.foo+'|'+m.bar1+'|'+m.baz+'|'+Object.keys(m).sort().join(',')"
        "1|2|3|bar1,baz,foo"

    testStrictBaselineV4PerfMaxGet "strict v4 named read IC caches dynamic-map fields"
        "(function(){var o={base:1}; var k='dyn'+'Key'; o[k]=7; function r(){return o.dynKey;} var s=0; for(var i=0;i<50000;i=i+1){s=s+r();} return s+':'+Object.keys(o).sort().join(',');})()"
        "350000:base,dynKey"
        (Some 64L)
        (Some 64L)

    testStrictBaselineV4PerfMaxGet "strict v4 named read IC scans same-shape dynamic-map entries"
        "(function(){var blockers=['p22','p31']; function make(n,v){var o={base:1}; for(var i=0;i<n;i=i+1){o[blockers[i]]=i;} var k='dyn'; o[k+'Key']=v; return o;} var a=make(0,1), b=make(1,2), c=make(2,3); function r(o){return o.dynKey;} var s=0; for(var i=0;i<3000;i=i+1){s=s+r(a)+r(b)+r(c);} return s;})()"
        "18000"
        (Some 96L)
        (Some 96L)

    testStrictBaselineV4PerfMaxGet "strict v4 named read IC reuses dynamic-map buckets across shapes"
        "(function(){function make(n,v){var o={base:1}; if(n>0)o.a=1; if(n>1)o.b=2; if(n>2)o.c=3; if(n>3)o.d=4; if(n>4)o.e=5; var k='dyn'; o[k+'Key']=v; return o;} var xs=[make(0,1),make(1,2),make(2,3),make(3,4),make(4,5),make(5,6)]; function r(o){return o.dynKey;} var s=0; for(var i=0;i<3000;i=i+1){for(var j=0;j<xs.length;j=j+1){s=s+r(xs[j]);}} return s;})()"
        "63000"
        (Some 128L)
        (Some 128L)

    testStrictBaselineV4PerfMaxGet "strict v4 named read IC hash-probes dynamic-map buckets"
        "(function(){var blockers=['p22','p31','p44','p80','p97']; function make(n,v){var o={base:1}; for(var i=0;i<n;i=i+1){o[blockers[i]]=i;} var k='dyn'; o[k+'Key']=v; return o;} var xs=[make(0,1),make(1,2),make(2,3),make(3,4),make(4,5),make(5,6)]; function r(o){return o.dynKey;} var s=0; for(var i=0;i<3000;i=i+1){for(var j=0;j<xs.length;j=j+1){s=s+r(xs[j]);}} return s;})()"
        "63000"
        (Some 160L)
        (Some 160L)

    testStrictBaselineV4 "strict v4 named read IC misses deleted dynamic-map fields"
        "(function(){var o={}; var k='dyn'+'Key'; o[k]=1; function r(){return o.dynKey;} var a=r(); delete o[k]; var b=r(); o[k]=3; var c=r(); return String(a)+':'+String(b)+':'+String(c);})()"
        "1:undefined:3"

    testStrictBaselineV4PerfMaxGet "strict v4 named read IC caches prototype dynamic-map fields"
        "(function(){var proto={base:1}; var k='dyn'+'Proto'; proto[k]=2; var o={own:1}; Object.setPrototypeOf(o, proto); function r(){return o.dynProto;} var s=0; for(var i=0;i<4000;i=i+1){s=s+r();} proto.dynProto=3; for(var j=0;j<4000;j=j+1){s=s+r();} proto[k]=4; for(var n=0;n<4000;n=n+1){s=s+r();} return s+':'+Object.keys(proto).sort().join(',');})()"
        "36000:base,dynProto"
        (Some 64L)
        (Some 64L)

    testStrictBaselineV4PerfMaxGet "strict v4 global IC caches dynamic-map bindings"
        "(function(){globalThis['dynGlobalICField']=3; var s=0; for(var i=0;i<4000;i=i+1){s=s+dynGlobalICField;} return s;})()"
        "12000"
        (Some 32L)
        (Some 32L)

    testStrictBaselineV4 "strict v4 typeof global IC keeps missing globals undefined"
        "(function(){return typeof missingTypeofICGlobal;})()"
        "undefined"

    testStrictBaselineV4PerfMaxGet "strict v4 typeof global IC caches dynamic-map bindings"
        "(function(){globalThis['dynTypeofICField']=3; var s=0; for(var i=0;i<4000;i=i+1){if(typeof dynTypeofICField==='number')s=s+1;} return s;})()"
        "4000"
        (Some 32L)
        (Some 32L)

    testStrictBaselineV4PerfMaxGet "strict v4 method IC caches dynamic-map methods"
        "(function(){var o={seed:5}; var k='run'+'It'; o[k]=function(){return this.seed;}; function call(){return o.runIt();} var s=0; for(var i=0;i<50000;i=i+1){s=s+call();} return s;})()"
        "250000"
        (Some 64L)
        (Some 64L)

    testStrictBaselineV4PerfMaxGet "strict v4 method IC scans same-shape dynamic-map entries"
        "(function(){var blockers=['p2','p17']; function make(n,v){var o={seed:v}; for(var i=0;i<n;i=i+1){o[blockers[i]]=i;} var k='run'; o[k+'It']=function(){return this.seed;}; return o;} var a=make(0,10), b=make(1,20), c=make(2,30); function call(o){return o.runIt();} var s=0; for(var i=0;i<3000;i=i+1){s=s+call(a)+call(b)+call(c);} return s;})()"
        "180000"
        (Some 96L)
        (Some 96L)

    testStrictBaselineV4PerfMaxGet "strict v4 method IC reuses dynamic-map buckets across shapes"
        "(function(){function make(n,v){var o={seed:v}; if(n>0)o.a=1; if(n>1)o.b=2; if(n>2)o.c=3; if(n>3)o.d=4; if(n>4)o.e=5; var k='run'; o[k+'It']=function(){return v;}; return o;} var xs=[make(0,10),make(1,20),make(2,30),make(3,40),make(4,50),make(5,60)]; function call(o){return o.runIt();} var s=0; for(var i=0;i<3000;i=i+1){for(var j=0;j<xs.length;j=j+1){s=s+call(xs[j]);}} return s;})()"
        "630000"
        (Some 128L)
        (Some 128L)

    testStrictBaselineV4PerfMaxGet "strict v4 method IC hash-probes dynamic-map buckets"
        "(function(){var blockers=['p2','p17','p39','p53','p66']; function make(n,v){var o={seed:v}; for(var i=0;i<n;i=i+1){o[blockers[i]]=i;} var k='run'; o[k+'It']=function(){return v;}; return o;} var xs=[make(0,10),make(1,20),make(2,30),make(3,40),make(4,50),make(5,60)]; function call(o){return o.runIt();} var s=0; for(var i=0;i<3000;i=i+1){for(var j=0;j<xs.length;j=j+1){s=s+call(xs[j]);}} return s;})()"
        "630000"
        (Some 160L)
        (Some 160L)

    testStrictBaselineV4 "strict v4 large array past 64k element read write length"
        "var a=[]; for(var i=0;i<70000;i++) a.push(i*2); a.length+'|'+a[0]+'|'+a[69999]+'|'+a[40000]+'|'+a[12345]"
        "70000|0|139998|80000|24690"

    testStrictBaselineV4 "strict v4 large array past 64k holds object elements across gc"
        "var a=[]; for(var i=0;i<70000;i++) a.push({v:i}); (a[0].v+a[1].v+a[69999].v)+'|'+a.length"
        "70000|70000"

    testStrictBaselineV4 "strict v4 new Array past 64k has correct length and element access"
        "var a=new Array(70000); a[0]=5; a[69999]=7; a[35000]=9; a.length+'|'+a[0]+'|'+a[69999]+'|'+a[35000]"
        "70000|5|7|9"

    testStrictBaselineV4 "strict v4 large array past 64k named expandos use per-object map"
        "var a=[]; for(var i=0;i<70000;i++) a.push(i); a.foo='hi'; a.bar=42; a.length+'|'+a.foo+'|'+a.bar+'|'+a[69999]"
        "70000|hi|42|69999"

    testStrictBaselineV4PerfMaxGet "strict v4 string method IC caches primitive prototype"
        "(function(){var sum=0; function hot(v){return v.startsWith('data-') ? 1 : 0;} for(var i=0;i<200;i=i+1){sum=sum+hot('data-x')+hot('prop:x');} return sum;})()"
        "200"
        (Some 12L)
        (Some 60L)

    testStrictBaselineV4 "strict v4 string method IC invalidates on prototype write"
        "(function(){var s='data-x'; function hot(){return s.startsWith('data');} var before=String(hot())+':'+String(hot()); String.prototype.startsWith=function(p){return 'patched:'+p;}; return before+':'+hot();})()"
        "true:true:patched:data"

    testStrictBaselineV4 "strict v4 Function constructor stays jit-owned"
        "var f = Function('return 1'); typeof f + ':' + f() + ':' + (Function.prototype.constructor === Function) + ':' + Function.prototype.call.call(function(){ return 'ok'; }, null)"
        "function:undefined:true:ok"

    testStrictBaselineV4 "strict v4 eval global is inert dynamic source surface"
        "(function(){ var e = eval; var probe = { toString: function(){ globalThis.__eval_toString = 'called'; return 'globalThis.__eval_ran=1'; } }; return [typeof eval, eval('1+1') === undefined, (0, eval)('globalThis.__eval_ran=1') === undefined, e(probe) === undefined, String(globalThis.__eval_ran), String(globalThis.__eval_toString), e === globalThis.eval].join(':'); })()"
        "function:true:true:true:undefined:undefined:true"

    testStrictBaselineV4 "strict v4 bound constructors from bind.apply allocate target receiver"
        "function C(a,b){ this.a = a; this.b = b; } var B = Function.prototype.bind.apply(C, [null, 1]); var o = new B(2); [o instanceof C, Object.getPrototypeOf(o) === C.prototype, o.a, o.b].join(':')"
        "true:true:1:2"

    testStrictBaselineV4 "strict v4 bound constructors from bind.apply keep prebound args"
        "function C(a,b){ this.a = a; this.b = b; } var o = new (Function.prototype.bind.apply(C, [null, 3, 4])); [o instanceof C, Object.getPrototypeOf(o) === C.prototype, o.a, o.b].join(':')"
        "true:true:3:4"

    testStrictBaselineV4 "strict v4 Reflect.construct unwraps bound constructors"
        "function C(a,b){ this.a = a; this.b = b; } var B = C.bind(null, 5); var o = Reflect.construct(B, [6]); [o instanceof C, Object.getPrototypeOf(o) === C.prototype, o.a, o.b].join(':')"
        "true:true:5:6"

    testStrictBaselineV4 "strict v4 bound calls still ignore call receiver"
        "function f(){ 'use strict'; return this === null; } var g = f.bind(null); g.call({x:1})"
        "true"
    testStrictBaselineV4BoundInvokerRefreshesAcrossReset()

    testStrictBaselineV4 "strict v4 String.fromCharCode stays jit-owned"
        "var empty = String.fromCharCode(); var s = String.fromCharCode(65, 66, 67); var wrap = String.fromCharCode(65536 + 65); var nan = String.fromCharCode(NaN); var inf = String.fromCharCode(Infinity); var neg = String.fromCharCode(-1); empty.length + ':' + s + ':' + wrap + ':' + nan.charCodeAt(0) + ':' + inf.charCodeAt(0) + ':' + neg.charCodeAt(0)"
        "0:ABC:A:0:0:65535"

    testStrictBaselineV4 "strict v4 Symbol runtime stays jit-owned"
        "var a = Symbol('a'); var b = Symbol.for('b'); var b2 = Symbol.for('b'); var u = Symbol(undefined); var n = Symbol(null); var obj = {}; obj[a] = 7; obj[Symbol.iterator] = 9; typeof a + ':' + a.toString() + ':' + a.description + ':' + Symbol.keyFor(b) + ':' + (b === b2) + ':' + (Symbol.keyFor(a) === undefined) + ':' + u.toString() + ':' + n.description + ':' + obj[a] + ':' + obj[Symbol.iterator] + ':' + Object.getOwnPropertySymbols(obj).length + ':' + Symbol.prototype[Symbol.toStringTag]"
        "symbol:Symbol(a):a:b:true:true:Symbol():null:7:9:2:Symbol"

    testStrictBaselineV4 "strict v4 URI globals stay jit-owned"
        "var e = String.fromCharCode(233); var encoded = encodeURIComponent('a b/?' + e); var decoded = decodeURIComponent('a%20b%2F%3F%C3%A9'); var uri = encodeURI('https://x.test/a b?x=1&y=' + e + '#z'); var duri = decodeURI('https://x.test/a%20b?x=1%26y=2#z'); encoded + '|' + decoded.slice(0, 5) + ':' + decoded.charCodeAt(5) + '|' + uri + '|' + duri + '|' + encodeURIComponent()"
        "a%20b%2F%3F%C3%A9|a b/?:233|https://x.test/a%20b?x=1&y=%C3%A9#z|https://x.test/a b?x=1%26y=2#z|undefined"

    testStrictBaselineV4 "strict v4 legacy unescape global stays jit-owned"
        "var s = unescape('a%20b%2F%u00E9%25%zz'); [typeof unescape, s, s.charCodeAt(4), unescape()].join('|')"
        "function|a b/é%%zz|233|undefined"

    testStrictBaselineV4 "strict v4 JSON parse long unescaped strings"
        """var text = ''; for (var i = 0; i < 8192; i++) text += 'x'; var parsed = JSON.parse('{"program":"' + text + '","tail":"ok"}'); parsed.program.length + ':' + parsed.program.charCodeAt(8191) + ':' + parsed.tail"""
        "8192:120:ok"

    testStrictBaselineV4 "strict v4 JSON parse escaped string runs"
        """var parsed = JSON.parse('{"a":"abc\\ndef","b":"x\\/y","u":"\\u0041","q":"\\\""}'); parsed.a.charCodeAt(3) + ':' + parsed.a.length + ':' + parsed.b + ':' + parsed.u + ':' + parsed.q"""
        "10:7:x/y:A:\""

    testStrictBaselineV4 "strict v4 array keys values entries"
        "var a = [10,20]; var k = a.keys(); var v = a.values(); var e = a.entries(); typeof Array.prototype.entries + ':' + k.length + ':' + k[0] + ':' + k[1] + ':' + v[0] + ':' + v[1] + ':' + e.length + ':' + e[0][0] + ':' + e[0][1] + ':' + e[1][0] + ':' + e[1][1]"
        "function:2:0:1:10:20:2:0:10:1:20"

    testStrictBaselineV4 "strict v4 Array.of stays jit-owned"
        "var of = Array.of(1, 'x', true); Array.isArray(of) + ':' + of.length + ':' + of[0] + ':' + of[1] + ':' + of[2]"
        "true:3:1:x:true"

    testStrictBaselineV4 "strict v4 Array constructor stays jit-owned"
        "var a = Array(3); var b = Array(1, 'x'); var c = new Array(2); var d = Array('q'); var r = []; r.push(Array.isArray(a)); r.push(a.length); r.push(b.length); r.push(b[0]); r.push(b[1]); r.push(Array.isArray(c)); r.push(c.length); r.push(d.length); r.push(d[0]); r.push(Array.prototype.constructor === Array); r.join(':')"
        "true:3:2:1:x:true:2:1:q:true"

    testStrictBaselineV4 "strict v4 inline array read maps holes to undefined"
        "var a = Array(2); a[1] = 4; [String(a[0]), a[0] === undefined, Object.keys(a).join(','), a[1]].join(':')"
        "undefined:true:1:4"

    testStrictBaselineV4 "strict v4 sparse array callbacks skip holes"
        "var calls = 0, seen = ''; var a = Array(3); var m = a.map(function(v, i) { calls++; seen += i + ':' + v + ';'; return 1; }); var fe = 0; a.forEach(function() { fe++; }); var f = a.filter(function() { calls += 100; return true; }); var some = a.some(function() { calls += 1000; return true; }); var every = a.every(function() { calls += 10000; return false; }); [calls, seen, m.length, Object.keys(m).join(','), fe, f.length, some, every, Object.keys(a).join(',')].join(':')"
        "0::3::0:0:false:true:"

    testStrictBaselineV4 "strict v4 sparse concat map preserves holes"
        "var calls = 0, seen = ''; var a = Array(3).concat('x'); var r = a.map(function(v, i) { calls++; seen += i + ':' + v + ';'; return v + '!'; }); calls + ':' + seen + ':' + a.length + ':' + Object.keys(a).join(',') + ':' + Object.keys(r).join(',') + ':' + r[3]"
        "1:3:x;:4:3:3:x!"

    testStrictBaselineV4 "strict v4 explicit undefined array element is present"
        "var calls = 0; var a = [undefined]; var m = a.map(function(v) { calls++; return v === undefined ? 'u' : 'bad'; }); calls + ':' + Object.keys(a).join(',') + ':' + Object.keys(m).join(',') + ':' + m[0] + ':' + a.indexOf(undefined) + ':' + Array(1).indexOf(undefined) + ':' + Array(1).includes(undefined)"
        "1:0:0:u:0:-1:true"

    testStrictBaselineV4 "strict v4 sparse array reduce skips holes"
        "var a = Array(2).concat([3]); var calls = 0; var r = a.reduce(function(acc, v, i) { calls++; return acc + v + i; }, 10); var b = Array(2).concat([3, 4]); var calls2 = 0; var r2 = b.reduce(function(acc, v, i) { calls2++; return acc + v + i; }); calls + ':' + r + ':' + calls2 + ':' + r2"
        "1:15:1:10"

    testStrictBaselineV4 "strict v4 sparse slice reverse and flat preserve holes"
        "var a = Array(2).concat(['x']); var s = a.slice(0, 3); var before = Object.keys(s).join(','); s.reverse(); var fmCalls = 0; var fm = a.flatMap(function(v) { fmCalls++; return Array(1).concat(v); }); var fl = [Array(1).concat('y')].flat(); before + ':' + Object.keys(s).join(',') + ':' + s[0] + ':' + s.length + ':' + fmCalls + ':' + fm.length + ':' + Object.keys(fm).join(',') + ':' + fm[0] + ':' + fl.length + ':' + Object.keys(fl).join(',') + ':' + fl[0]"
        "2:0:x:3:1:1:0:x:1:0:y"

    testStrictBaselineV4 "strict v4 Array sort default lexicographic"
        "var a = [10, 2, 1]; a.sort(); a.join(',')"
        "1,10,2"

    testStrictBaselineV4 "strict v4 Array sort comparator is nlogn"
        "var n = 256; var a = []; for (var i = 0; i < n; i++) a[i] = n - i; var calls = 0; a.sort(function(a, b) { calls++; return a - b; }); a[0] + ':' + a[n - 1] + ':' + (calls > 0) + ':' + (calls < 5000)"
        "1:256:true:true"

    testStrictBaselineV4 "strict v4 Array sort reversed comparator"
        "var a = [1, 2, 3, 4, 5]; a.sort(function(R, U) { return R < U ? 1 : -1; }); a.join(',')"
        "5,4,3,2,1"

    testStrictBaselineV4 "strict v4 Array sort preserves undefined before holes"
        "var a = Array(3); a[1] = 'b'; a[2] = undefined; a.sort(); Object.keys(a).join(',') + ':' + a.length + ':' + a[0] + ':' + (a[1] === undefined)"
        "0,1:3:b:true"

    testStrictBaselineV4 "strict v4 Uint8Array sparse zero fill"
        "var a = new Uint8Array(100000); a.length + ':' + a.byteLength + ':' + a[0] + ':' + a[99999] + ':' + (a[100000] === undefined)"
        "100000:100000:0:0:true"

    testStrictBaselineV4 "strict v4 Uint8Array writes materialize elements"
        "var a = new Uint8Array(4); a[2] = 5; a[0] + ':' + a[2] + ':' + a.length"
        "0:5:4"

    testStrictBaselineV4 "strict v4 typed array metadata names are not internal surface"
        "var buf = new ArrayBuffer(4); var fake = {}; fake.buffer = buf; fake.length = 4; fake.byteOffset = 0; fake.__typedArrayBytesPerElement = 1; fake[0] = 7; var view = new Uint8Array(buf); [fake[0], view[0], Object.prototype.hasOwnProperty.call(fake, '0'), ('__typedArrayBytesPerElement' in view), ('__typedArrayCtorName' in view), ('__typedArrayToStringTag' in view), Object.prototype.toString.call(view)].join(':')"
        "7:0:true:false:false:false:[object Uint8Array]"

    testStrictBaselineV4 "strict v4 Uint8Array set copies source values"
        "var a = new Uint8Array(3); a.set([7,8,9]); a[0] + ':' + a[1] + ':' + a[2]"
        "7:8:9"

    testStrictBaselineV4 "strict v4 Uint8Array set stays non-enumerable"
        "var a = new Uint8Array(2); typeof a.set + ':' + Object.getOwnPropertyDescriptor(a, 'set').enumerable"
        "function:false"

    testStrictBaselineV4 "strict v4 Uint16Array uses element byte width"
        "var a = new Uint16Array(32768); a[1] = 0x1234; a[32767] = 0xffff; function clear(R) { for (var U = R.length; --U >= 0;) R[U] = 0; } clear(a); a[0] + ':' + a[1] + ':' + a[32767] + ':' + a.length + ':' + a.byteLength"
        "0:0:0:32768:65536"

    testStrictBaselineV4PerfMaxGet "strict v4 typed array indexed access avoids named metadata lookups"
        "(function(){var a=new Uint8Array(32); var s=0; for(var i=0;i<2000;i=i+1){var j=i&31; a[j]=j; s=s+a[j];} return s+':'+a.length+':'+a[31];})()"
        "30872:32:31"
        (Some 128L)
        (Some 256L)

    testStrictBaselineV4PerfMaxGet "strict v4 ordinary numeric misses avoid named lookup"
        "(function(){var o={named:1}; var total=0; for(var i=0;i<2000;i=i+1){ total=total+(o[i]===undefined?1:0); } return total;})()"
        "2000"
        (Some 16L)
        (Some 16L)

    testStrictBaselineV4 "strict v4 ordinary numeric reads preserve numeric properties"
        "(function(){var own={}; Object.defineProperty(own,'1',{value:'own',configurable:true}); var proto={}; proto[2]='proto'; var o=Object.create(proto); o[3]='dyn'; Object.defineProperty(o,'4',{get:function(){return 'get'},configurable:true}); var s='abc'; return [own[1],o[2],o[3],o[4],s[1]].join(':');})()"
        "own:proto:dyn:get:b"

    testStrictBaselineV4 "strict v4 typed arrays share ArrayBuffer backing bytes"
        "var a = new Uint16Array(4); var d = new DataView(a.buffer); a[1] = 0x1234; var before = d.getUint16(2, true); d.setUint32(4, 0x01020304, true); before + ':' + a[2] + ':' + a.byteOffset + ':' + a.byteLength + ':' + ArrayBuffer.isView(a) + ':' + ArrayBuffer.isView(a.buffer)"
        "4660:772:0:8:true:false"

    testStrictBaselineV4 "strict v4 Uint16Array copies array-like sources"
        "var a = new Uint16Array([1, 258, 65535]); a.length + ':' + a.byteLength + ':' + a[0] + ':' + a[1] + ':' + a[2]"
        "3:6:1:258:65535"

    testStrictBaselineV4 "strict v4 typed array subarray shares backing"
        "var b = new ArrayBuffer(8); var a = new Uint8Array(b); for (var i = 0; i < a.length; i++) a[i] = i + 1; var s = a.subarray(2, 5); s[0] = 99; [s.length, s.byteOffset, s.byteLength, s[0], a[2], s.buffer === b, ArrayBuffer.isView(s)].join(':')"
        "3:2:3:99:99:true:true"

    testStrictBaselineV4 "strict v4 typed array slice copies backing"
        "var a = new Uint8Array([1, 2, 3, 4]); var s = a.slice(1, 3); s[0] = 99; [s.length, s.byteOffset, s.byteLength, s[0], a[1], s.buffer === a.buffer].join(':')"
        "2:0:2:99:2:false"

    testStrictBaselineV4 "strict v4 ArrayBuffer slice copies backing"
        "var b = new ArrayBuffer(6); var a = new Uint8Array(b); for (var i = 0; i < a.length; i++) a[i] = i + 1; var s = b.slice(1, -1); var v = new Uint8Array(s); v[0] = 99; [s.byteLength, v.length, v[0], v[2], a[1], Object.prototype.toString.call(s), s === b].join(':')"
        "4:4:99:4:2:[object ArrayBuffer]:false"

    testStrictBaselineV4 "strict v4 typed array set honors offset and overlap"
        "var a = new Uint8Array([1, 2, 3, 4]); var b = new Uint8Array(6); b.set(a.subarray(1, 3), 2); a.set(a.subarray(0, 3), 1); [b[0], b[2], b[3], a[0], a[1], a[2], a[3]].join(':')"
        "0:2:3:1:1:2:3"

    testStrictBaselineV4 "strict v4 typed array object toString tags"
        "var a = new Uint16Array(2); var d = new DataView(a.buffer); [Object.prototype.toString.call(a.buffer), Object.prototype.toString.call(a), Object.prototype.toString.call(d), '__arrayBufferToStringTag' in a.buffer].join(':')"
        "[object ArrayBuffer]:[object Uint16Array]:[object DataView]:false"

    testStrictBaselineV4 "strict v4 postincrement returns old numeric value"
        "(function(){var x='2'; var y=x++; var log=[]; var obj={p:'3'}; function base(){ log.push('base'); return obj; } var a=base().p++; var b=obj.p; var arr=[10,20]; var keyObj={v:0}; function key(){ log.push('key'); return keyObj.v++; } var c=arr[key()]++; return [y,x,typeof y,a,b,c,arr[0],arr[1],keyObj.v,log.join(',')].join(':');})()"
        "2:3:number:3:4:10:11:20:1:base,key"

    testStrictBaselineV4 "strict v4 DataView reader uses old property postincrement offset"
        "(function(){var u=new Uint8Array([26,69,223,163]); var d=new DataView(u.buffer); var R={S:d,pos:0}; function QR(R){return R.S.getUint8(R.pos++);} var a=QR(R), b=QR(R), c=QR(R); return [a,b,c,R.pos].join(':');})()"
        "26:69:223:3"

    testStrictBaselineV4 "strict v4 ArrayBuffer DataView uint storage"
        "var b = new ArrayBuffer(12); var d = new DataView(b); d.setUint8(0, 18); d.setUint32(1, 0x3456789a, true); d.setUint32(5, 0x01020304); [typeof ArrayBuffer, typeof DataView, b.byteLength, d.byteLength, d.getUint8(0), d.getUint32(1, true), d.getUint32(5), d instanceof DataView, ArrayBuffer.isView(d)].join(':')"
        "function:function:12:12:18:878082202:16909060:true:true"

    testStrictBaselineV4 "strict v4 DataView invalid constructor range throws"
        "var out = []; try { new DataView(new ArrayBuffer(4), 5); out.push('after'); } catch (e) { out.push(e && e.name); } try { new DataView(new ArrayBuffer(4), 1, 4); out.push('after2'); } catch (e) { out.push(e && e.name); } out.join(':')"
        "RangeError:RangeError"

    testStrictBaselineV4 "strict v4 DataView getUint8 out of bounds throws"
        "var d = new DataView(new ArrayBuffer(4)); var out = []; try { d.getUint8(4); out.push('after'); } catch (e) { out.push(e && e.name); } try { d.getUint8(-1); out.push('after2'); } catch (e) { out.push(e && e.name); } out.join(':')"
        "RangeError:RangeError"

    testStrictBaselineV4 "strict v4 DataView signed integer reads"
        "var b = new ArrayBuffer(10); var d = new DataView(b); d.setUint8(0, 255); d.setUint8(1, 128); d.setUint32(2, 0x80000001); d.setUint32(6, 0x7fffffff, true); [d.getInt8(0), d.getInt8(1), d.getInt32(2), d.getInt32(6, true)].join(':')"
        "-1:-128:-2147483647:2147483647"

    testStrictBaselineV4 "strict v4 DataView signed and uint16 writers"
        "var b = new ArrayBuffer(8); var d = new DataView(b); var u = new Uint8Array(b); d.setUint16(0, 0x1234); d.setInt16(2, -2, true); d.setInt32(4, -3); [u[0], u[1], u[2], u[3], u[4], u[5], u[6], u[7], d.getInt16(2, true), d.getInt32(4)].join(':')"
        "18:52:254:255:255:255:255:253:-2:-3"

    testStrictBaselineV4 "strict v4 DataView float writers expose uint words"
        "var d = new DataView(new ArrayBuffer(8)); d.setFloat64(0, 1, true); var f = new DataView(new ArrayBuffer(4)); f.setFloat32(0, 1, true); [d.getUint32(0, true), d.getUint32(4, true), f.getUint32(0, true)].join(':')"
        "0:1072693248:1065353216"

    testStrictBaselineV4 "strict v4 DataView float readers"
        "var d = new DataView(new ArrayBuffer(8)); d.setFloat64(0, 1, true); var f = new DataView(new ArrayBuffer(4)); f.setFloat32(0, 1, true); [d.getFloat64(0, true), f.getFloat32(0, true)].join(':')"
        "1:1"

    testStrictBaselineV4 "strict v4 DataView shares Uint8Array backing object"
        "var a = new Uint8Array(4); var d = new DataView(a.buffer); d.setUint32(0, 0x01020304); a[0] + ':' + a[1] + ':' + a[2] + ':' + a[3] + ':' + (a instanceof Uint8Array)"
        "1:2:3:4:true"

    testStrictBaselineV4 "strict v4 array symbol iterator"
        "var it = [10,20][Symbol.iterator](); var a = it.next(); var b = it.next(); var c = it.next(); a.value + ':' + a.done + ':' + b.value + ':' + b.done + ':' + c.value + ':' + c.done + ':' + (it[Symbol.iterator]() === it)"
        "10:false:20:false:undefined:true:true"

    testStrictBaselineV4 "strict v4 Array.from maps iterable arrays"
        "var a = Array.from([1,2,3], function(x){ return x * 2; }); a.join(',')"
        "2,4,6"

    testStrictBaselineV4 "strict v4 Array.from copies sparse array holes as undefined"
        "var a = [1,,3]; var b = Array.from(a); [b.length, b[0], b[1] === undefined, b[2], 1 in b].join(':')"
        "3:1:true:3:true"

    testStrictBaselineV4 "strict v4 Array.from honors Array prototype iterator override"
        "Array.prototype[Symbol.iterator] = function(){ var done = false; return { next: function(){ if (done) return { done: true }; done = true; return { value: 99, done: false }; } }; }; Array.from([1,2,3]).join(',')"
        "99"

    testStrictBaselineV4 "strict v4 Array.from copies array-like objects"
        "var a = Array.from({0:'a',1:'b',length:2}); a.join('')"
        "ab"

    testStrictBaselineV4 "strict v4 array spread uses iterable values"
        "var a = [0, ...[1,2], 3]; a.join(',')"
        "0,1,2,3"

    testStrictBaselineV4 "strict v4 for-of helper stays jit-owned"
        "var obj = {}; obj[Symbol.iterator] = function() { var i = 0; return { next: function() { i = i + 1; if (i <= 3) return { value: i, done: false }; return { value: undefined, done: true }; } }; }; var s = 0; for (var x of obj) { s = s + x; } var text = ''; for (var ch of 'ab') { text = text + ch; } s + ':' + text"
        "6:ab"

    testStrictBaselineV4 "strict v4 RegExp constructor and prototype stay jit-owned"
        "var m = /(\\d+)-(\\d+)/.exec('2024-01'); var re = /a/g; var one = re.exec('ba'); var afterOne = re.lastIndex; var two = re.exec('ba'); m[2] + ':' + /a/i.test('A') + ':' + /a/i.source + ':' + /a/i.flags + ':' + /a/i.toString() + ':' + one[0] + ':' + afterOne + ':' + (two === null) + ':' + re.lastIndex"
        "01:true:a:i:/a/i:a:2:true:0"

    // --- Regex behavior oracle (lock current semantics before any engine rewrite) ---
    testStrictBaselineV4 "strict v4 regex test anchors alternation"
        "String(/abc/.test('xabcy'))+'|'+String(/^abc$/.test('abc'))+'|'+String(/^abc$/.test('abcd'))+'|'+String(/a|b|c/.test('zzc'))"
        "true|true|false|true"

    testStrictBaselineV4 "strict v4 regex replace global and callback"
        "'a1b2c3'.replace(/\\d/g,'#')+'|'+'The cat'.replace(/(\\w)(\\w*)/g,function(m,a,b){return a.toUpperCase()+b;})"
        "a#b#c#|The Cat"

    testStrictBaselineV4 "strict v4 regex split and match-global"
        "'a,b,,c'.split(/,/).join('|')+'|'+'a1b2'.match(/\\d/g).join('')"
        "a|b||c|12"

    testStrictBaselineV4 "strict v4 regex exec groups and char classes"
        "/(\\d+)-(\\d+)/.exec('x12-34y').slice(0,3).join(',')+'|'+/[a-z]+/.exec('123abc456')[0]+'|'+/a{2,3}/.exec('aaaa')[0]+'|'+'foobar'.match(/o+/)[0]"
        "12-34,12,34|abc|aaa|oo"

    testStrictBaselineV4 "strict v4 regex backreference and word boundary"
        "String(/(ab)\\1/.test('abab'))+'|'+String(/\\bcat\\b/.test('the cat sat'))+'|'+String(/\\bcat\\b/.test('category'))"
        "true|true|false"

    testStrictBaselineV4 "strict v4 regex lookahead survives alternation shifts"
        "String(/^a(?!b)z|^c/.test('az'))+'|'+String(/^a(?!b)z|^c/.test('abz'))+'|'+String(/^a(?!b)z|^c/.test('c'))"
        "true|false|true"

    testStrictBaselineV4 "strict v4 regex youtube host label bound"
        "String(/^([A-Za-z0-9-]{1,63}\\.)*googlevideo\\.com\\//.test('rr1---sn-bvvbaxivnuxqjvm-a5nl.googlevideo.com/'))+'|'+String(/^([A-Za-z0-9-]{1,63}\\.)*googlevideo\\.com\\//.test('googlevideo.com/'))"
        "true|true"

    testStrictBaselineV4 "strict v4 regex closure URL parser handles long media query"
        "var Kb=RegExp('^(?:([^:/?#.]+):)?(?://(?:([^\\\\/?#]*)@)?([^\\\\/?#]*?)(?::([0-9]+))?(?=[\\\\/?#]|$))?([^?#]+)?(?:\\\\?([^#]*))?(?:#([\\\\s\\\\S]*))?$'); var q=''; for(var i=0;i<1200;i++) q+='x'; var u='https://rr1---sn-bvvbaxivnuxqjvm-a5nl.googlevideo.com/videoplayback?x='+q; var m=u.match(Kb); String(!!m)+':' +(m&&m[3])+':' +(m&&m[5])+':' +(m&&m[6].length)"
        "true:rr1---sn-bvvbaxivnuxqjvm-a5nl.googlevideo.com:/videoplayback:1202"

    testStrictBaselineV4 "strict v4 signed right shift preserves negative smi results"
        "var U=3; var a=3-6; [a >> 4, a >>> 4, U-6>>4<3, Number('-3') >> 4].join('|')"
        "-1|268435455|true|-1"

    testStrictBaselineV4 "strict v4 regex lastIndex advances under global flag"
        "var r=/a/g; r.test('aaa'); var i1=r.lastIndex; r.test('aaa'); var i2=r.lastIndex; i1+','+i2"
        "1,2"

    testStrictBaselineV4 "strict v4 RegExp expando props use native side table"
        "var proto = Object.create(RegExp.prototype); proto.protoValue = 13; var r = /a/g; r.xregexp = { source: r.source }; r['computed'] = 7; r.__proto__ = proto; r.lastIndex = 1; var m = r.exec('ba'); r.source = 'shadow'; var lit = /b/i; lit['xregexp'] = { source: lit.source }; lit['__proto__'] = proto; Object.prototype.toString.call(r) + ':' + r.source + ':' + r.flags + ':' + r.xregexp.source + ':' + r.computed + ':' + r.protoValue + ':' + (r instanceof RegExp) + ':' + m[0] + ':' + m.index + ':' + r.lastIndex + ':' + Object.prototype.toString.call(lit) + ':' + lit.source + ':' + lit.flags + ':' + lit.xregexp.source + ':' + lit.protoValue"
        "[object RegExp]:a:g:a:7:13:true:a:undefined:2:[object RegExp]:b:i:b:13"

    testStrictBaselineV4 "strict v4 XRegExp-style RegExp mutation keeps brand"
        "var proto = Object.create(RegExp.prototype); proto.extra = function() { return this.xregexp.source; }; function isRegExp(x) { return Object.prototype.toString.call(x) === '[object RegExp]'; } function tag(k) { if (!isRegExp(k)) throw new TypeError('Type RegExp expected'); k.xregexp = { captureNames: null }; if (k.__proto__) k.__proto__ = proto; k.xregexp.source = k.source; if (!isRegExp(k)) throw new TypeError('Type RegExp expected'); return k; } var r = tag(/ab/g); Object.prototype.toString.call(r) + ':' + r.source + ':' + r.flags + ':' + r.xregexp.source + ':' + r.extra() + ':' + (r instanceof RegExp)"
        "[object RegExp]:ab:g:ab:ab:true"

    testStrictBaselineV4 "strict v4 RegExp large alternation scratch isolation"
        "var parts = []; for (var i = 0; i < 400; i++) parts.push('p' + i); parts.push('\\u00ba'); var r = new RegExp('^(?:' + parts.join('|') + ')$'); r.test('p399') + ':' + r.test('\\u00ba') + ':' + r.test('missing')"
        "true:true:false"

    testStrictBaselineV4 "strict v4 RegExp grouped alternation scratch isolation"
        "var parts = []; for (var i = 0; i < 300; i++) parts.push('(?:x' + i + '|y' + i + ')'); var r = new RegExp('^(?:' + parts.join('|') + ')$'); r.test('y299') + ':' + r.test('x0') + ':' + r.test('z299')"
        "true:true:false"

    testStrictBaselineV4 "strict v4 String regex methods stay jit-owned"
        "var m = 'hello 123'.match(/(\\d+)/); var g = 'aaa'.match(/a/g); var s = 'hello world'.search(/world/); var r = 'hello world'.replace(/o/g, '0'); var c = 'abc123def'.replace(/(\\d+)/, function(x, y, i, whole) { return y + ':' + i + ':' + whole.length; }); var p = 'a1b2c'.split(/([0-9])/).join(','); m[1] + ':' + g.length + ':' + s + ':' + r + ':' + c + ':' + p"
        "123:3:6:hell0 w0rld:abc123:3:9def:a,1,b,2,c"

    testStrictBaselineV4 "strict v4 Number and parse globals stay jit-owned"
        "Number() + ':' + Number(undefined) + ':' + Number(null) + ':' + Number(false) + ':' + Number(true) + ':' + Number('42') + ':' + Number.isNaN(NaN) + ':' + Number.isNaN('x') + ':' + Number.isFinite(42) + ':' + Number.isFinite('42') + ':' + isNaN('x') + ':' + isFinite('42') + ':' + parseInt('ff', 16) + ':' + (parseFloat('3.5px') * 2) + ':' + (255).toString(16) + ':' + (12).toFixed(2)"
        "0:NaN:0:0:1:42:true:false:true:false:true:true:255:7:ff:12.00"

    testStrictBaselineV4 "strict v4 BigInt compatibility surface stays jit-owned"
        "var gr = BigInt(Number.MIN_SAFE_INTEGER); var hr = BigInt(Number.MAX_SAFE_INTEGER); var mask = Number(BigInt.asUintN(64, BigInt(4294967295)) & BigInt(255)); var shifted = String(BigInt(1) << BigInt(4) | BigInt(3)); typeof BigInt + ':' + typeof BigInt.prototype + ':' + typeof BigInt.asIntN + ':' + typeof BigInt.asUintN + ':' + String(BigInt(0)) + ':' + Number(BigInt.asIntN(64, BigInt(-5))) + ':' + mask + ':' + shifted + ':' + String(BigInt(0) >= gr && BigInt(0) <= hr)"
        "function:object:function:function:0:-5:255:19:true"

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

    testStrictBaselineV4 "strict v4 Date parses timezone offsets"
        "var a=['1970-01-01T06:30:04.000+06:30','1970-01-01T02:31:03.000+02:30','1969-12-31T23:00:05.000-01:00','1970-01-01T08:00:08.000+08:00']; a.map(function(s){ return Date.parse(s)/1000 + ':' + (new Date(s).getTime()/1000) + ':' + ((new Date(s)-new Date(0))/1000); }).join('|')"
        "4:4:4|63:63:63|5:5:5|8:8:8"

    testStrictBaselineV4 "strict v4 Error stack is nonempty"
        "var e = Error('boom'); var t = new TypeError('bad'); [typeof e.stack, e.stack.indexOf('Error: boom') === 0, t.stack.indexOf('TypeError: bad') === 0, Error().stack.indexOf('Error') === 0].join(':')"
        "string:true:true:true"

    testStrictBaselineV4 "strict v4 core prototype methods"
        "Object.prototype.toString.call(undefined) + '|' + Object.prototype.toString.call(null) + '|' + Object.prototype.toString.call([1]) + '|' + Object.prototype.toString.call(function(){}) + '|' + Object.prototype.toString.call('x') + '|' + Object.prototype.toString.call(3) + '|' + Object.prototype.toString.call(true) + '|' + Object.prototype.toString.call({}) + '|' + Object.prototype.toString.call(/a/) + '|' + Boolean.prototype.toString.call(false) + ':' + Boolean.prototype.valueOf.call(true)"
        "[object Undefined]|[object Null]|[object Array]|[object Function]|[object String]|[object Number]|[object Boolean]|[object Object]|[object RegExp]|false:true"

    testStrictBaselineV4 "strict v4 instanceof rejects unrelated prototypes"
        "(Object.create(null) instanceof Map) + ':' + (Object.create(null) instanceof Object) + ':' + ({} instanceof Map) + ':' + ({} instanceof Object) + ':' + ([] instanceof Map) + ':' + ([] instanceof Array) + ':' + (new Map() instanceof Map) + ':' + (function(){} instanceof Function)"
        "false:false:false:true:false:true:true:true"

    testStrictBaselineV4 "strict v4 map set callbacks and iterators"
        "var k = {x:1}; var m = new Map([[k,'v']][Symbol.iterator]()); var direct = new Map([['d','direct']]); m.set('n', 2); var out = m.get(k) + ':' + m.size; m.forEach(function(v, key, self) { if (self === m && key === 'n') out = out + ':' + v; }); var e = m.entries().next().value; var s = new Set([1,1,2]); var sv = ''; s.forEach(function(v, key, self) { if (self === s) sv = sv + v + key; }); out + ':' + e[1] + ':' + s.size + ':' + sv + ':' + s.values().next().value + ':' + direct.get('d')"
        "v:2:2:v:2:1122:1:direct"

    testStrictBaselineV4 "strict v4 Array.from consumes map and custom iterators"
        "var m = new Map(); m.set('a', 1); m.set('b', 2); var entries = Array.from(m); var customIter = {}; customIter[Symbol.iterator] = function(){ var i = 0; return { next: function(){ i++; return i <= 2 ? { value: i, done: false } : { value: undefined, done: true }; } }; }; var mapped = Array.from(m.values(), function(v, i){ return v + i; }).join(','); [Array.from(m.keys()).join(','), Array.from(m.values()).join(','), entries[0][0] + entries[0][1] + ',' + entries[1][0] + entries[1][1], Array.from(customIter).join(','), mapped].join('|')"
        "a,b|1,2|a1,b2|1,2|1,3"

    testStrictBaselineV4 "strict v4 weak collections"
        "var a = {x:1}, b = {x:2}; var wm = new WeakMap([[a,'a']][Symbol.iterator]()); wm.set(b, 'b'); var c = Object.seal({}), d = Object.seal({}); var direct = new WeakMap([[c,2],[d,3]]); var conform = direct.get(c) + ':' + direct.get(d); direct.delete(c); direct.set(d,4); conform = conform + ':' + (!direct.has(c)) + ':' + direct.get(d); var out = wm.get(a) + ':' + wm.get(b) + ':' + wm.has(a) + ':' + wm.delete(a) + ':' + wm.has(a) + ':' + (wm.get({}) === undefined); var ws = new WeakSet([a,b][Symbol.iterator]()); ws.delete(a); out + ':' + ws.has(a) + ':' + ws.has(b) + ':' + conform"
        "a:b:true:true:false:true:false:true:2:3:true:4"

    testStrictBaselineV4GlobalAfterRun "strict v4 queueMicrotask checkpoint survives reset"
        "globalThis.__strict_qm_checkpoint = 'before'; queueMicrotask(function() { globalThis.__strict_qm_checkpoint = globalThis.__strict_qm_checkpoint + ':first'; queueMicrotask(function() { globalThis.__strict_qm_checkpoint = globalThis.__strict_qm_checkpoint + ':nested'; }); }); globalThis.__strict_qm_checkpoint = globalThis.__strict_qm_checkpoint + ':after';"
        "__strict_qm_checkpoint"
        "before:after:first:nested"

    testStrictBaselineV4GlobalAfterRun "strict v4 queueMicrotask survives minor GC before checkpoint"
        "globalThis.__strict_qm_gc = 'before'; queueMicrotask(function() { globalThis.__strict_qm_gc = globalThis.__strict_qm_gc + ':microtask'; }); globalThis.__strict_qm_gc = globalThis.__strict_qm_gc + ':queued'; __forceMinorGC(); globalThis.__strict_qm_gc = globalThis.__strict_qm_gc + ':aftergc';"
        "__strict_qm_gc"
        "before:queued:aftergc:microtask"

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

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise reaction survives minor GC before checkpoint"
        "globalThis.__strict_promise_gc = 'before'; Promise.resolve('ok').then(function(v) { globalThis.__strict_promise_gc = globalThis.__strict_promise_gc + ':' + v; }); globalThis.__strict_promise_gc = globalThis.__strict_promise_gc + ':queued'; __forceMinorGC(); globalThis.__strict_promise_gc = globalThis.__strict_promise_gc + ':aftergc';"
        "__strict_promise_gc"
        "before:queued:aftergc:ok"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise catch callback dispatch"
        "Promise.reject('bad').catch(function(e) { globalThis.__strict_promise_catch_result = e; });"
        "__strict_promise_catch_result"
        "bad"

    // An exception that leaves a function called through fn_apply_protected (here a
    // promise reaction) must unwind to the protected caller. It used to return into
    // the code after the `throw` (baseline) or after the throwing call (optimizing).
    testStrictBaselineV4GlobalAfterRun "strict v4 protected call: throw does not resume the thrower"
        "globalThis.__pt_b4 = ''; function a() { globalThis.__pt_b4 = globalThis.__pt_b4 + 'a'; throw 'x'; globalThis.__pt_b4 = globalThis.__pt_b4 + '!after-throw'; } Promise.resolve(0).then(function() { a(); globalThis.__pt_b4 = globalThis.__pt_b4 + '!after-call'; }).then(function() { globalThis.__pt_b4 = globalThis.__pt_b4 + ':fulfilled'; }, function(e) { globalThis.__pt_b4 = globalThis.__pt_b4 + ':rejected ' + e; });"
        "__pt_b4"
        "a:rejected x"

    testGlobalAfterRun "protected call: throw unwinds past the throwing call (optimizing tier)"
        "globalThis.__pt_hl = ''; function a(n) { globalThis.__pt_hl = globalThis.__pt_hl + 'a'; if (n > 0) { throw 'x'; } return n; } Promise.resolve(1).then(function(n) { a(n); globalThis.__pt_hl = globalThis.__pt_hl + '!after-call'; }).then(function() { globalThis.__pt_hl = globalThis.__pt_hl + ':fulfilled'; }, function(e) { globalThis.__pt_hl = globalThis.__pt_hl + ':rejected ' + e; });"
        "__pt_hl"
        "a:rejected x"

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

    // Regression: a static combinator that subscribes to a *promise* member must
    // settle. The combinators subscribe to each member via the member's own `.then`
    // (generic fn_apply dispatch); previously they issued a direct QuoteLang call to
    // the method-registered `promiseThen` with locally-defined capturing closures as
    // arguments, which mis-bound the receiver (args shifted left, `item` dropped) so
    // the member subscription never fired and the combinator never settled. Each of
    // these has at least one already-resolved promise member — with the old bug the
    // `.then` reaction below never ran and the global stayed `unset`.
    testStrictBaselineV4GlobalAfterRun "strict v4 Promise.all with promise member settles"
        "globalThis.__combo_all_member = 'unset'; Promise.all([Promise.resolve(1), 2]).then(function(v) { globalThis.__combo_all_member = v[0] + ',' + v[1]; });"
        "__combo_all_member"
        "1,2"
    testStrictBaselineV4GlobalAfterRun "strict v4 Promise.race with promise member settles"
        "globalThis.__combo_race_member = 'unset'; Promise.race([Promise.resolve('fast')]).then(function(v) { globalThis.__combo_race_member = v; });"
        "__combo_race_member"
        "fast"
    testStrictBaselineV4GlobalAfterRun "strict v4 Promise.allSettled with promise members settles"
        "globalThis.__combo_settled_member = 'unset'; Promise.allSettled([Promise.resolve('a'), Promise.reject('b')]).then(function(v) { globalThis.__combo_settled_member = v[0].status + ':' + v[0].value + ':' + v[1].status + ':' + v[1].reason; });"
        "__combo_settled_member"
        "fulfilled:a:rejected:b"
    testStrictBaselineV4GlobalAfterRun "strict v4 Promise.any with promise members settles"
        "globalThis.__combo_any_member = 'unset'; Promise.any([Promise.reject('x'), Promise.resolve('y')]).then(function(v) { globalThis.__combo_any_member = v; });"
        "__combo_any_member"
        "y"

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

let runSnapshotRelocationOnly () =
    results <- []
    printfn ""
    printfn "JS Runtime Snapshot Relocation Test"
    printfn "==================================="
    testFnApplyBadTraceSnapshotTarget()
    testSnapshotRelocatesWhenSavedExecBaseOccupied()
    results |> List.forall (fun r -> r.Passed)

// TEMP DIAG: fast loop for the two failing named-write IC perf tests only.
let runNamedWriteICDiagOnly () =
    results <- []
    printfn ""
    printfn "Named Write IC Diag"
    printfn "==================="
    testStrictBaselineV4PerfMax "strict v4 named write IC caches dynamic-map fields"
        "(function(){var o={base:1}; var k='dyn'+'Key'; o[k]=0; function write(v){o.dynKey=v;} for(var i=0;i<50000;i=i+1){write(i);} return o.dynKey+':'+Object.keys(o).sort().join(',');})()"
        "49999:base,dynKey"
        None
        (Some 64L)
    testStrictBaselineV4PerfMax "strict v4 named write IC slots are site-local"
        "(function(){var a={x:0,a:1}; var b={y:1,x:0}; function wa(v){a.x=v;} function wb(v){b.x=v;} for(var i=0;i<200;i=i+1){wa(i); wb(i+1);} return a.x + ':' + b.x;})()"
        "199:200"
        (Some 12L)
        (Some 30L)
    printfn "[DIAG-MANAGED] allocBase=%x allocCount=%d ctxICDataBase=%x ctxICSlotCount=%d wordImmR9=%x wordReloadR9=%x"
        (Js.Compile.IcSlots.getICDataBase())
        (Js.Compile.IcSlots.getICSlotCount())
        (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ICDataBase))
        (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ICSlotCount))
        (System.Runtime.InteropServices.Marshal.ReadInt64(nativeint Js.Runtime.Builtins.icWriteDiagImmAddr))
        (System.Runtime.InteropServices.Marshal.ReadInt64(nativeint Js.Runtime.Builtins.icWriteDiagReloadAddr))
    printfn "[DIAG-MANAGED2] rsiAtCall=%x r13AtCall=%x"
        (System.Runtime.InteropServices.Marshal.ReadInt64(nativeint Js.Runtime.Builtins.icWriteDiagReloadAddr))
        (System.Runtime.InteropServices.Marshal.ReadInt64(nativeint Js.Runtime.Builtins.icWriteDiagR13Addr))
    results |> List.forall (fun r -> r.Passed)

let runAwaitOsrLazyOnly () =
    results <- []
    printfn ""
    printfn "JS Runtime Await OSR Lazy Descriptor Tests"
    printfn "=========================================="
    // Mirror the full runtime suite boundary: the synthetic Linearity/JSIR
    // prelude touches process-local compiler state, and descriptor
    // materialization must still start cleanly after the following reset.
    Js.Program.resetEngineForTesting()
    runBaselineOsrLinearityPrelude()
    Js.Program.resetEngineForTesting()
    testBaselineAwaitOsrDescriptorsStayLazyForUnusedDeferredBody()
    testBaselineAwaitOsrDescriptorsMaterializeForInvokedAwait()
    testBaselineAwaitOsrAnonymousFunctionExpressionResumesByCanonicalOrdinal()
    testBaselineAwaitOsrOnlySuspendsPendingAwait()
    testBaselineAwaitOsrBuiltinCall4WordClearsOnProcessReset()
    testBaselineAwaitOsrLowSettleUsesContextReactionDrain()
    testBaselineAwaitOsrDescriptorsMaterializePerCanonicalAwaitSite()
    testBaselineEntryClearsStalePendingExceptionBeforeDeferredHoist()
    testBaselineAwaitOsrDescriptorMaterializationSlicesLargeSource()
    testBaselineAwaitOsrDescriptorMaterializationSupportsHeapNumberLiterals()
    testBaselineAwaitOsrDescriptorMaterializationSlicesLargeTargetFunction()
    testBaselineAwaitOsrDescriptorMaterializationPreservesTailAfterNestedAwait()
    testBaselineAwaitOsrDescriptorMaterializationSlicesExpressionWindow()
    testBaselineAwaitOsrDescriptorMaterializationSlicesAncestorFunction()
    testBaselineAwaitOsrDescriptorMaterializationSlicesAncestorContainers()
    testBaselineAwaitOsrDescriptorMaterializationSlicesCallArgumentWindow()
    testBaselineAwaitOsrDescriptorCapturesEvalOperandsByFrameOrigin()
    results |> List.forall (fun r -> r.Passed)

let runAwaitOsrScaffoldOnly () =
    results <- []
    printfn ""
    printfn "JS Runtime Await OSR Scaffold Tests"
    printfn "==================================="
    let keys =
        [| "JS_BASELINE_AWAIT_OSR_SCAFFOLD"
           "JS_BASELINE_OSR_PROMISE_RESUME_SCAFFOLD"
           "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        System.Environment.SetEnvironmentVariable("JS_BASELINE_AWAIT_OSR_SCAFFOLD", "1")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_OSR_PROMISE_RESUME_SCAFFOLD", "1")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
        Js.Compile.Compile.useBaselineJIT <- true
        Js.Program.resetEngineForTesting()
        testGlobalAfterRun "async await resolves scaffold promise"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ var x = 2; var y = await p; return x + y; } f().then(function(v){ globalThis.__osr_async_promise_value = v; }); resolveP(5);"
            "__osr_async_promise_value"
            "7"
        testGlobalAfterRun "async await in call argument resumes from canonical stack"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); function add(a,b){ return a+b; } async function f(){ return add(1, await p); } f().then(function(v){ globalThis.__osr_call_arg = v; }); resolveP(6);"
            "__osr_call_arg"
            "7"
        testGlobalAfterRun "async await anonymous function expression resumes"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); var f = async function(){ var x = 2; var y = await p; return x + y; }; f().then(function(v){ globalThis.__osr_anon_expr = v; }); resolveP(5);"
            "__osr_anon_expr"
            "7"
        testGlobalAfterRun "async await in object literal computed key uses canonical builder"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ return ({ [await p]: 7 }).x; } f().then(function(v){ globalThis.__osr_await_object_key = v; }); resolveP('x');"
            "__osr_await_object_key"
            "7"
        testGlobalAfterRun "async return await in finally preserves completion"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ try { return await p; } finally { globalThis.__osr_finally_flag = 1; } } f().then(function(v){ globalThis.__osr_finally_result = v + globalThis.__osr_finally_flag; }); resolveP(42);"
            "__osr_finally_result"
            "43"
        testGlobalAfterRun "async rejected statement await enters catch"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); async function f(){ try { await p; return 1; } catch(e) { return e + 2; } } f().then(function(v){ globalThis.__osr_rejected_stmt = v; }); rejectP(5);"
            "__osr_rejected_stmt"
            "7"
        testGlobalAfterRun "async distinct awaits continue through canonical stack"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var r2; var p2 = new Promise(function(resolve){ r2 = resolve; }); async function f(){ var a = await p1; var b = await p2; return a + b; } f().then(function(v){ globalThis.__osr_distinct_awaits = v; }); r1(2); r2(3);"
            "__osr_distinct_awaits"
            "5"
        testGlobalAfterRun "async await in array literal preserves canonical eval slots"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ return [1, (await p) + 2, 4][1]; } f().then(function(v){ globalThis.__osr_array_literal = v; }); resolveP(6);"
            "__osr_array_literal"
            "8"
        testGlobalAfterRun "async await in conditional arm preserves canonical eval slots"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ return true ? (await p) + 1 : 0; } f().then(function(v){ globalThis.__osr_conditional_arm = v; }); resolveP(9);"
            "__osr_conditional_arm"
            "10"
        testGlobalAfterRun "async await in computed property read preserves canonical eval slots"
            "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); async function f(){ return ({ a: 1, b: 2 })[await p] + 5; } f().then(function(v){ globalThis.__osr_computed_read = v; }); resolveP('b');"
            "__osr_computed_read"
            "7"
        testGlobalAfterRun "async rejected await in call argument enters catch"
            "var rejectP; var p = new Promise(function(resolve,reject){ rejectP = reject; }); function add(a,b){ return a+b; } async function f(){ try { return add(1, await p); } catch(e) { return e + 3; } } f().then(function(v){ globalThis.__osr_rejected_call_arg = v; }); rejectP(4);"
            "__osr_rejected_call_arg"
            "7"
        // A `try` entered *after* a suspension point: the resume continuation carries the
        // push_catch, so its handler must survive slicing. Every case below used to fail to
        // compile with "push_catch references unknown handler continuation".
        testGlobalAfterRun "async try entered after an await catches a rejected inner await"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var rej; var p2 = new Promise(function(resolve,reject){ rej = reject; }); async function f(){ var y = await p1; try { await p2; return 'no'; } catch(e) { return 'c' + y + e; } } f().then(function(v){ globalThis.__osr_try_after_await = v; }); r1(1); rej(2);"
            "__osr_try_after_await"
            "c12"
        testGlobalAfterRun "async try entered after an await catches a synchronous throw"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); async function f(){ var y = await p1; try { throw 4; } catch(e) { return e + y; } } f().then(function(v){ globalThis.__osr_sync_throw_after_await = v; }); r1(3);"
            "__osr_sync_throw_after_await"
            "7"
        testGlobalAfterRun "async throw after an inner await is caught by its enclosing try"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var r2; var p2 = new Promise(function(resolve){ r2 = resolve; }); async function f(){ var y = await p1; try { var t = await p2; throw t + 1; } catch(e) { return e + y; } } f().then(function(v){ globalThis.__osr_throw_after_inner_await = v; }); r1(1); r2(5);"
            "__osr_throw_after_inner_await"
            "7"
        testGlobalAfterRun "async try after an await falls through to the code after the catch"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var rej; var p2 = new Promise(function(resolve,reject){ rej = reject; }); async function f(){ var y = await p1; var out = 0; try { await p2; } catch(e) { out = e + y; } return out + 1; } f().then(function(v){ globalThis.__osr_try_after_await_tail = v; }); r1(1); rej(5);"
            "__osr_try_after_await_tail"
            "7"
        testGlobalAfterRun "async await inside the catch block of a try entered after an await"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var r2; var p2 = new Promise(function(resolve){ r2 = resolve; }); async function f(){ var y = await p1; try { throw 2; } catch(e) { var v = await p2; return v + e + y; } } f().then(function(v){ globalThis.__osr_await_in_catch = v; }); r1(1); r2(4);"
            "__osr_await_in_catch"
            "7"
        testGlobalAfterRun "async nested try after an await routes the rethrow to the outer catch"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var rej; var p2 = new Promise(function(resolve,reject){ rej = reject; }); async function f(){ var y = await p1; try { try { await p2; } catch(e) { throw e + y; } } catch(e2) { return e2 + 1; } } f().then(function(v){ globalThis.__osr_nested_try_rethrow = v; }); r1(1); rej(5);"
            "__osr_nested_try_rethrow"
            "7"
        testGlobalAfterRun "async nested try blocks each containing an await"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var rej; var p2 = new Promise(function(resolve,reject){ rej = reject; }); async function f(){ var out = 0; try { var y = await p1; try { await p2; } catch(e) { out = e + y; } throw out; } catch(e) { return e + 1; } } f().then(function(v){ globalThis.__osr_nested_try_each_await = v; }); r1(1); rej(5);"
            "__osr_nested_try_each_await"
            "7"
        // RequireObjectCoercible in the resume continuation. A function that BOTH
        // reads a property AND suspends on await is compiled through the HL/CPS
        // descriptor recompile; a non-optional read on a nullish receiver there
        // must throw a TypeError the surrounding try/catch sees (it silently
        // returned undefined before this fix — "got:undefined", catch never ran).
        // This read+await combination is exactly what regressed the tree when the
        // prior fix's throwing builtin failed to lower in the descriptor path;
        // reverting the JsPropGet coercible lowering makes these FAIL to compile.
        testGlobalAfterRun "async null property read after an await throws a catchable TypeError"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); async function f(){ var y = await p1; var o = null; try { return 'got:' + o.boom; } catch(e) { return 'caught:' + e.constructor.name + y; } } f().then(function(v){ globalThis.__osr_null_read_after_await = v; }); r1(1);"
            "__osr_null_read_after_await"
            "caught:TypeError1"
        testGlobalAfterRun "async undefined computed read after an await throws a catchable TypeError"
            "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); async function f(){ var y = await p1; var u; try { return u[y]; } catch(e) { return e.constructor.name; } } f().then(function(v){ globalThis.__osr_undef_read_after_await = v; }); r1('k');"
            "__osr_undef_read_after_await"
            "TypeError"
        // await inside a loop inside a try/catch, where the catch reads a variable the
        // try reassigns across the await (`sum += await`). The catch handler read the
        // post-await SSA temp, defined only in the await's resumeBody (discarded at
        // lowering) => "used but not defined". Regression for the await-OSR slicer.
        testGlobalAfterRun "async await in a loop inside a try/catch resumes each iteration"
            "async function f(){ var sum = 0; for (var i = 0; i < 3; i++) { try { sum += await Promise.resolve(i); if (i === 2) throw 0; } catch(e) { sum += 10; } } return 'sum=' + sum; } f().then(function(v){ globalThis.__osr_await_loop_try = v; });"
            "__osr_await_loop_try"
            "sum=13"
        // try/finally with an await, then a further await in the tail. The finally/tail
        // await-resume references a temp bound in a scope the sliced resume must dominate.
        testGlobalAfterRun "async try/finally await then a second tail await"
            "async function f(){ var out = ''; try { out += 'try' + await Promise.resolve(1); } finally { out += ';fin'; } out += ';end' + await Promise.resolve(2); return out; } f().then(function(v){ globalThis.__osr_finally_then_await = v; });"
            "__osr_finally_then_await"
            "try1;fin;end2"
        // await inside a loop with no try: baseline sanity for the loop-resume slicer.
        testGlobalAfterRun "async await inside a loop with no try resumes each iteration"
            "async function f(){ var sum = 0; for (var i = 0; i < 3; i++) { sum += await Promise.resolve(i); } return 'd=' + sum; } f().then(function(v){ globalThis.__osr_await_loop_notry = v; });"
            "__osr_await_loop_notry"
            "d=3"
    finally
        for (key, value) in saved do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()
    results |> List.forall (fun r -> r.Passed)

let runStrictEventLoopOnly () =
    results <- []
    printfn ""
    printfn "JS Runtime Strict Event Loop Tests"
    printfn "=================================="
    testStrictBaselineV4GlobalAfterRun "strict v4 queueMicrotask checkpoint survives reset"
        "globalThis.__strict_qm_checkpoint = 'before'; queueMicrotask(function() { globalThis.__strict_qm_checkpoint = globalThis.__strict_qm_checkpoint + ':first'; queueMicrotask(function() { globalThis.__strict_qm_checkpoint = globalThis.__strict_qm_checkpoint + ':nested'; }); }); globalThis.__strict_qm_checkpoint = globalThis.__strict_qm_checkpoint + ':after';"
        "__strict_qm_checkpoint"
        "before:after:first:nested"
    testStrictBaselineV4GlobalAfterRun "strict v4 queueMicrotask survives minor GC before checkpoint"
        "globalThis.__strict_qm_gc = 'before'; queueMicrotask(function() { globalThis.__strict_qm_gc = globalThis.__strict_qm_gc + ':microtask'; }); globalThis.__strict_qm_gc = globalThis.__strict_qm_gc + ':queued'; __forceMinorGC(); globalThis.__strict_qm_gc = globalThis.__strict_qm_gc + ':aftergc';"
        "__strict_qm_gc"
        "before:queued:aftergc:microtask"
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
    testStrictBaselineV4GlobalAfterRun "strict v4 Promise reaction survives minor GC before checkpoint"
        "globalThis.__strict_promise_gc = 'before'; Promise.resolve('ok').then(function(v) { globalThis.__strict_promise_gc = globalThis.__strict_promise_gc + ':' + v; }); globalThis.__strict_promise_gc = globalThis.__strict_promise_gc + ':queued'; __forceMinorGC(); globalThis.__strict_promise_gc = globalThis.__strict_promise_gc + ':aftergc';"
        "__strict_promise_gc"
        "before:queued:aftergc:ok"
    testStrictBaselineV4GlobalAfterRun "strict v4 Promise catch callback dispatch"
        "Promise.reject('bad').catch(function(e) { globalThis.__strict_promise_catch_result = e; });"
        "__strict_promise_catch_result"
        "bad"
    results |> List.forall (fun r -> r.Passed)

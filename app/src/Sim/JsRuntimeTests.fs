/// Regression tests for the JS runtime (heap, arrays, prototypes, etc.)
/// These run actual JS code through the JIT and check results.
module App.Sim.JsRuntimeTests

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
        "JIT snapshot reload relocates a private copy when its image address is taken"
        (fun () ->
            let tempDir =
                System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(),
                    "browser-snapshot-reloc-" + System.Guid.NewGuid().ToString("N"))
            try
                System.IO.Directory.CreateDirectory(tempDir) |> ignore
                let jit = Js.Program.ensureJitInitialized()
                let currentBase = jit.CodeRanges |> Array.head |> fst |> int64
                let snapPath = System.IO.Path.Combine(tempDir, "runtime.snap")
                Js.Runtime.Snapshot.save snapPath jit |> ignore
                let loaded = Js.Runtime.Snapshot.load snapPath
                // This process holds the image's addresses, so the load must fall back
                // to private segments (never a second shared image) and relocate.
                let loadedBase = loaded.Jit.CodeRanges |> Array.head |> fst |> int64
                let privateCopy = loaded.Jit.SharedImages.Length = 0
                string (currentBase <> 0L && loadedBase <> 0L && loadedBase <> currentBase && privateCopy)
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
        [| "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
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
        [| "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED"
           "JS_BASELINE_V4_STACK_CACHE" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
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
        [| "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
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
        [| "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    let prevCounters = Js.Runtime.Builtins.builtinPerfCountersEnabled()
    try
        try
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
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
        [| "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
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
        [| "JS_BASELINE_V4"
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

let private testStrictBaselineV4DeferredModuleGraph () =
    let name = "strict v4 deferred module bodies preserve exports, closures, and import.meta"
    printf "  %-50s " name
    System.Console.Out.Flush()
    let keys =
        [| "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED"
           "JS_BASELINE_V4_DEFER_BODIES"
           "JS_BASELINE_V4_DEFER_BODY_THRESHOLD"
           "JS_LAZY_THRESHOLD"
           "JS_FAIL_ENVGET_WITHOUT_ENV" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", "0")
            System.Environment.SetEnvironmentVariable("JS_LAZY_THRESHOLD", null)
            System.Environment.SetEnvironmentVariable("JS_FAIL_ENVGET_WITHOUT_ENV", "1")
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            let depUrl = "https://mod.test/dep.js"
            let entryUrl = "https://mod.test/entry.js"
            let depSource =
                "export let count = 1;\n" +
                "export function bump(step) { count += step; return count; }\n" +
                "export function makeCounter(base) { return function(delta) { return base + delta + bump(1) + import.meta.url.length; }; }\n" +
                "export default function getSummary() { return 'dep:' + count; }\n"
            let entrySource =
                "import getSummary from './dep.js';\n" +
                "import * as ns from './dep.js';\n" +
                "const before = ns.count;\n" +
                "const fn = ns.makeCounter(10);\n" +
                "const total = fn(5);\n" +
                "const after = ns.count;\n" +
                "function entryUrlCheck() { return import.meta.url; }\n" +
                "globalThis.__mod_defer_result = [before, after, total, getSummary(), entryUrlCheck()].join('|');\n"
            let resolve _baseUrl spec =
                if spec = "./dep.js" then depUrl else failwithf "unexpected specifier %s" spec
            let fetch url =
                if url = depUrl then depSource else failwithf "unexpected url %s" url
            let graph = Js.Compile.ModuleLoader.resolveModulesFromUrl resolve entryUrl entryUrl entrySource fetch
            Js.Program.runModuleGraphForEffects graph
            let actual = Js.Program.globalPropertyToString "__mod_defer_result"
            let expected = "1|2|40|dep:2|https://mod.test/entry.js"
            if actual = expected then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected actual }]
                printfn "FAIL: expected %s, got %s" expected actual
        with ex ->
            results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
            printfn "ERROR: %s" ex.Message
    finally
        for (key, value) in saved do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()

let private testStrictBaselineV4SelfNamespaceModuleImport () =
    let name = "strict v4 module self-namespace import sees live namespace before body completes"
    printf "  %-55s " name
    let keys =
        [| "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED"
           "JS_BASELINE_V4_DEFER_BODIES"
           "JS_BASELINE_V4_DEFER_BODY_THRESHOLD"
           "JS_LAZY_THRESHOLD"
           "JS_FAIL_ENVGET_WITHOUT_ENV" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", "0")
            System.Environment.SetEnvironmentVariable("JS_LAZY_THRESHOLD", null)
            System.Environment.SetEnvironmentVariable("JS_FAIL_ENVGET_WITHOUT_ENV", "1")
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            let entryUrl = "https://mod.test/self.js"
            let entrySource =
                "import * as self from './self.js';\n" +
                "export const ids = [1, 2];\n" +
                "export const seen = self.ids.length;\n" +
                "export const readLater = () => self.count;\n" +
                "export let count = 7;\n" +
                "globalThis.__mod_self_ns_result = [typeof self, seen, readLater()].join('|');\n"
            let resolve _baseUrl spec =
                if spec = "./self.js" then entryUrl else failwithf "unexpected specifier %s" spec
            let fetch url =
                if url = entryUrl then entrySource else failwithf "unexpected url %s" url
            let graph = Js.Compile.ModuleLoader.resolveModulesFromUrl resolve entryUrl entryUrl entrySource fetch
            Js.Program.runModuleGraphForEffects graph
            let actual = Js.Program.globalPropertyToString "__mod_self_ns_result"
            let expected = "object|2|7"
            if actual = expected then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected actual }]
                printfn "FAIL: expected %s, got %s" expected actual
        with ex ->
            results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
            printfn "ERROR: %s" ex.Message
    finally
        for (key, value) in saved do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()

let private testStrictBaselineV4LiveNamedModuleImport () =
    let name = "strict v4 module named imports see live lazy updates and undefined receiver"
    printf "  %-55s " name
    let keys =
        [| "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED"
           "JS_BASELINE_V4_DEFER_BODIES"
           "JS_BASELINE_V4_DEFER_BODY_THRESHOLD"
           "JS_LAZY_THRESHOLD"
           "JS_FAIL_ENVGET_WITHOUT_ENV" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", "0")
            System.Environment.SetEnvironmentVariable("JS_LAZY_THRESHOLD", null)
            System.Environment.SetEnvironmentVariable("JS_FAIL_ENVGET_WITHOUT_ENV", "1")
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            let depUrl = "https://mod.test/lazy-dep.js"
            let entryUrl = "https://mod.test/lazy-entry.js"
            let depSource =
                "export var fn;\n" +
                "export var count = 0;\n" +
                "export function init() {\n" +
                "  count = 10;\n" +
                "  fn = function() { return this === undefined ? 42 : -1; };\n" +
                "}\n"
            let entrySource =
                "import { fn, count, init } from './lazy-dep.js';\n" +
                "const before = String(fn) + ':' + count;\n" +
                "function readFnTop() { return fn(); }\n" +
                "function readShadowBlock() { let fn = () => 99; return fn(); }\n" +
                "function readShadowParam(fn) { return fn; }\n" +
                "function outerDeferred() {\n" +
                "  return function innerDeferred() { return [count, fn(), readShadowBlock(), readShadowParam(77)].join(':'); };\n" +
                "}\n" +
                "init();\n" +
                "const topAfter = [count, fn(), readFnTop()].join(':');\n" +
                "const innerAfter = outerDeferred()();\n" +
                "globalThis.__mod_live_named_result = [before, topAfter, innerAfter].join('|');\n"
            let resolve _baseUrl spec =
                if spec = "./lazy-dep.js" then depUrl else failwithf "unexpected specifier %s" spec
            let fetch url =
                if url = depUrl then depSource else failwithf "unexpected url %s" url
            let graph = Js.Compile.ModuleLoader.resolveModulesFromUrl resolve entryUrl entryUrl entrySource fetch
            Js.Program.runModuleGraphForEffects graph
            let actual = Js.Program.globalPropertyToString "__mod_live_named_result"
            let expected = "undefined:0|10:42:42|10:42:99:77"
            if actual = expected then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                results <- results @ [{ Name = name; Passed = false; Message = sprintf "expected %s, got %s" expected actual }]
                printfn "FAIL: expected %s, got %s" expected actual
        with ex ->
            results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
            printfn "ERROR: %s" ex.Message
    finally
        for (key, value) in saved do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()

let private testStrictBaselineV4BoundInvokerRefreshesAcrossReset () =
    testNativeString
        "strict v4 bound invoker funcidx refreshes across reset"
        (fun () ->
            let keys =
                [| "JS_BASELINE_V4"
                   "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
            let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
            let prevBaseline = Js.Compile.Compile.useBaselineJIT
            try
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

/// Making the Arguments object of a call must not add shapes: its `callee` and
/// @@iterator properties go through shared transitions, not a shape per call.
let private testArgumentsObjectShapesStayFlat () =
    let name = "arguments objects keep the shape count flat"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let script = """
            (function(){
                function inner(a, b, c) { return a + b + c }
                function fwd() { return inner.apply(this, arguments) }
                function keep() { var a = arguments; return a.length + a[0] }
                function strictKeep() { "use strict"; var a = arguments; return a.length }
                var s = 0;
                for (var i = 0; i < N; i++) { s += fwd(1, 2, 3) + keep(i, 1) + strictKeep(1) }
                return s;
            })()
        """
        ignore (Js.Program.runPageScriptToString (script.Replace("N", "10")))
        let shapeBefore = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount)
        let resultStr = Js.Program.runPageScriptToString (script.Replace("N", "100000"))
        let shapeAfter = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount)
        let shapeDelta = shapeAfter - shapeBefore
        // 100000 * (6 + 2 + 1) + the sum of i over 0 .. 99999
        if resultStr = "5000850000" && shapeDelta <= 32L then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let msg = sprintf "expected result=5000850000, shapeDelta<=32; got result=%s shapeDelta=%d" resultStr shapeDelta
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

/// State that outlived `resetEngineForTesting`: the shape table. A re-initialized
/// world reuses it from index 0, and the collector treats the name of every
/// descriptor slot of every block below ShapeCount as a root, so the descriptors a
/// previous world left in a block (beyond the new shape's PropCount) made it copy
/// "objects" at offsets that mean nothing in the new heap and write forwarding
/// markers into live ones. The first script only has to leave wide shapes behind;
/// the second needs collections (the first generator's `o` lost its `id`).
let private testEngineResetLeavesNoShapeDescriptorsBehind () =
    testNativeString "engine reset leaves no shape descriptors behind" (fun () ->
        let keys = [| "JS_BASELINE_V4"; "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
        let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
        let prevBaseline = Js.Compile.Compile.useBaselineJIT
        let prevStress = Js.Runtime.Builtins.gcStressInterval ()
        try
            for k in keys do System.Environment.SetEnvironmentVariable(k, "1")
            Js.Compile.Compile.useBaselineJIT <- true
            Js.Program.resetEngineForTesting()
            let first =
                Js.Program.runToString
                    "var o={}, n=40; for(var i=0;i<n;i++){ (function(i){ Object.defineProperty(o,'p'+i,{get:function(){return this['_'+i]}, set:function(x){this['_'+i]=x+i}, configurable:true, enumerable:true}) })(i) } function F(){} Object.defineProperty(F,'acc',{get:function(){return F._x}, set:function(v){F._x=v+'!'}}); F.acc='f'; F.acc"
            Js.Program.resetEngineForTesting()
            Js.Runtime.Builtins.setGcStressInterval 65536L |> ignore
            let second =
                Js.Program.runToString
                    "function* g(id){ var o={id:id}; var s=0; while(true){ var x=yield o; if(x<0) return o.id+':'+s; s+=x } } var gens=[]; for(var i=0;i<50;i++){ var it=g(i); it.next(); gens.push(it) } for(var round=1;round<=3;round++){ var junk=[]; for(var j=0;j<500;j++) junk.push({j:j}); for(var i=0;i<gens.length;i++) gens[i].next(round*i) } var out=[]; for(var i=0;i<gens.length;i+=7) out.push(gens[i].next(-1).value); out.join(',')"
            first + "|" + second
        finally
            Js.Runtime.Builtins.setGcStressInterval prevStress |> ignore
            for (key, value) in saved do System.Environment.SetEnvironmentVariable(key, value)
            Js.Compile.Compile.useBaselineJIT <- prevBaseline
            Js.Program.resetEngineForTesting())
        "f!|0:0,7:42,14:84,21:126,28:168,35:210,42:252,49:294"

/// The runtime image restores heap bytes whose objects hold hidden-shape ids (and
/// whose shapes have recorded transitions), so the native tables those ids index
/// are part of the image. They used to start empty in every cloned world: no hidden
/// slot of an image object could be read (performance.now() lost its start time),
/// and once the page had created as many hidden shapes itself, image objects
/// answered with the page's layouts.
let private testNewWorldKeepsImageNativeTables () =
    testNativeString "new world keeps the runtime image's native tables" (fun () ->
        Js.Program.resetEngineForTesting()
        Js.Program.ensureJitInitialized() |> ignore
        Js.Program.newWorldFromRuntimeImage()
        let counts = Js.Program.nativeTableCountsForTesting ()
        let parts = counts.Split(' ')
        let image = parts.[0].Substring("image=".Length)
        let world = parts.[1].Substring("world=".Length)
        let hiddenShapes = int64 (image.Split(',').[0])
        // 1 is the empty hidden shape alone: the image has objects with hidden slots.
        if image = world && hiddenShapes > 1L then "same" else counts)
        "same"

let private testWorldCheckpoints () =
    testNativeString "world checkpoints retain independent live graphs and roots" (fun () ->
        Js.Program.ensureJitInitialized() |> ignore
        Js.Program.newWorldFromRuntimeImage()
        let rootOffset = int Js.IR.RuntimeContextLayout.EmbedderStateRoot
        let moduleOffset = int Js.IR.RuntimeContextLayout.EmbedderModuleRoot
        let heap = Js.Runtime.Heap.get()
        let allocateText text =
            heap.SyncWithJitAllocPtr(Js.Runtime.Context.readCtx(int Js.Runtime.Context.ContextOffsets.AllocPtr))
            let ptr = heap.AllocString text
            Js.Runtime.Context.writeCtx (int Js.Runtime.Context.ContextOffsets.AllocPtr) (heap.FreePtr())
            int64 (Js.Value.Tagged.heapOffsetOfAbsolute ptr)
        let installRoots suffix =
            Js.Runtime.Context.writeCtx64 rootOffset (allocateText ("embedder-" + suffix))
            Js.Runtime.Context.writeCtx64 moduleOffset (allocateText ("module-" + suffix))
            Js.Runtime.Roots.writeGlobalRootValueByIndex 0 (allocateText ("native-" + suffix))
        let readText bits = heap.ReadString(heap.HeapBase + nativeint bits)
        let rootText () =
            readText (Js.Runtime.Context.readCtx64 rootOffset) + "/" +
            readText (Js.Runtime.Context.readCtx64 moduleOffset) + "/" +
            readText (Js.Runtime.Roots.readGlobalRootValueByIndex 0)
        try
            Js.Program.runPageScriptForEffects """
                globalThis.__checkpoint = { n: 11, key: Symbol('a'), map: new Map() };
                __checkpoint.map.set(__checkpoint.key, 'A');
                Object.defineProperty(__checkpoint, 'value', {
                    get: function() { return this.n; },
                    set: function(v) { this.n = v + 1; }
                });
            """
            installRoots "A"
            let first = Js.Program.captureWorldCheckpoint()
            Js.Program.newWorldFromRuntimeImage()
            Js.Program.runPageScriptForEffects """
                globalThis.__checkpoint = { key: Symbol('b'), map: new Map(), n: 23 };
                __checkpoint.map.set(__checkpoint.key, 'B');
                Object.defineProperty(__checkpoint, 'value', {
                    get: function() { return this.n * 2; }
                });
            """
            installRoots "B"
            let second = Js.Program.captureWorldCheckpoint()
            Js.Program.restoreWorldCheckpoint first
            Js.Compile.Compile.forceFullCollection() |> ignore
            let aRoots = rootText ()
            let a = Js.Program.runPageScriptToString "__checkpoint.map.get(__checkpoint.key) + ':' + __checkpoint.value"
            Js.Program.runPageScriptForEffects "__checkpoint.value = 40"
            let advanced = Js.Program.captureWorldCheckpoint()
            Js.Program.restoreWorldCheckpoint second
            let bRoots = rootText ()
            let b = Js.Program.runPageScriptToString "__checkpoint.map.get(__checkpoint.key) + ':' + __checkpoint.value"
            Js.Program.restoreWorldCheckpoint advanced
            let a2 = Js.Program.runPageScriptToString "__checkpoint.value"
            Js.Program.newWorldFromRuntimeImage()
            let empty = Js.Program.runPageScriptToString "typeof globalThis.__checkpoint"
            let rootCleared = Js.Runtime.Context.readCtx64 rootOffset = 0L && Js.Runtime.Context.readCtx64 moduleOffset = 0L
            String.concat "|" [aRoots; a; bRoots; b; a2; empty; string rootCleared]
        finally
            Js.Program.newWorldFromRuntimeImage())
        "embedder-A/module-A/native-A|A:11|embedder-B/module-B/native-B|B:46|41|undefined|True"
    testNativeString "named descriptor misses across GC, mutations and reused world shapes" (fun () ->
        Js.Program.ensureJitInitialized() |> ignore
        let previous = Js.Runtime.Builtins.builtinPerfCountersEnabled()
        let fields = [ for i in 0 .. 52 -> sprintf "p%d:%d" i i ] |> String.concat ","
        let openWorld lastField =
            Js.Program.newWorldFromRuntimeImage()
            Js.Program.runPageScriptForEffects (sprintf """
                var wide = {%s,q131:42,%s:9}; Object.setPrototypeOf(wide,null);
                var child = Object.create(wide);
                function read(o){return o.missing}
                function countMisses(a,b){var n=0; for(var i=0;i<100;i++){
                    if(read(a)===undefined)n++; if(read(b)===undefined)n++;
                } return n}
            """ fields lastField)
        try
            openWorld "other"
            Js.Runtime.Builtins.resetBuiltinPerfCounters()
            Js.Runtime.Builtins.setBuiltinPerfCountersEnabled true
            // q131 and missing select the same bucket for this shape, but
            // q131 is present in the overflow descriptor block.
            let cold = Js.Program.runPageScriptToString "countMisses(wide,child)+':'+wide.q131"
            let steps = (Js.Runtime.Builtins.readBuiltinPerfCounters()).IcSlowOrdinaryDescriptorSteps
            let checkpoint = Js.Program.captureWorldCheckpoint()
            openWorld "missing"
            let reused = Js.Program.runPageScriptToString "read(wide)+':'+read(child)"
            Js.Program.restoreWorldCheckpoint checkpoint
            Js.Compile.Compile.forceFullCollection() |> ignore
            let mutated = Js.Program.runPageScriptToString """(function(){
                var s='', k='miss'+'ing'; function mark(x){s+=(x===undefined?'u':x)+':'}
                mark(read(child)); child[k]=11; mark(read(child)); delete child[k]; mark(read(child));
                wide[k]=12; mark(read(child)); delete wide[k]; mark(read(child));
                var p={}; child.marker=13; Object.setPrototypeOf(child,p); mark(read(child));
                Object.defineProperty(p,k,{get:function(){return this.marker}}); mark(read(child));
                var x={missing:4}; delete x.missing; mark(read(x)); x.missing=5; mark(read(x));
                var calls=0, proxy=new Proxy(x,{get:function(){return ++calls}});
                mark(read(proxy)); mark(read(proxy)); return s;
            })()"""
            // Without memoizing both holders' descriptor scans, 100 reads of
            // the 55-field shape (directly or as the prototype) exceed 5,000.
            let work = if steps < 1024L then "bounded" else sprintf "%d descriptor comparisons" steps
            String.concat "|" [cold; reused; mutated; work]
        finally
            Js.Runtime.Builtins.setBuiltinPerfCountersEnabled previous
            Js.Program.newWorldFromRuntimeImage())
        "200:42|9:9|u:11:u:12:u:u:13:u:5:1:2:|bounded"
    testNativeString "world switching rejects live managed root scopes" (fun () ->
        let checkpoint = Js.Program.captureWorldCheckpoint()
        Js.Runtime.Roots.withRoots [| 0L |] (fun _ ->
            let rejected action =
                try action (); false
                with :? System.InvalidOperationException -> true
            let captureRejected = rejected (fun () -> Js.Program.captureWorldCheckpoint() |> ignore)
            let restoreRejected = rejected (fun () -> Js.Program.restoreWorldCheckpoint checkpoint)
            string captureRejected + "/" + string restoreRejected))
        "True/True"

let private testClassicScriptGlobalLexicals () =
    testNativeString "classic scripts share hidden global lexical bindings" (fun () ->
        let jit = Js.Program.ensureJitInitialized()
        Js.Program.newWorldFromRuntimeImage()
        try
            // Compile before the declarations exist, then execute after they
            // have been installed and the heap has moved.
            let earlier =
                Js.Compile.Compile.compilePageScript jit
                    "__lexWorldNumber=__lexWorldNumber+1; globalThis.__lexWorldResult=__lexWorldNumber+__lexWorldObject.n;"
            Js.Program.runPageScriptForEffects
                "let __lexWorldNumber=23; const __lexWorldObject={n:4};"
            Js.Compile.Compile.forceFullCollection() |> ignore
            Js.Compile.Compile.runWithHeapNamed "earlier-global-lexical" earlier |> ignore
            let first =
                Js.Program.runPageScriptToString
                    "String(__lexWorldNumber)+':'+String(__lexWorldResult)+':'+String(Object.prototype.hasOwnProperty.call(globalThis,'__lexWorldNumber'))"
            Js.Program.runPageScriptForEffects
                "let [__lexPatternFirst,[__lexPatternNested]]=[6,[7]];"
            Js.Program.runPageScriptForEffects
                "const {k:__lexPatternSecond}={k:8};"
            let patterns =
                Js.Program.runPageScriptToString
                    "String(__lexPatternFirst)+':'+String(__lexPatternNested)+':'+String(__lexPatternSecond)"
            // Private declarations are synthetic script locals, not persistent
            // global lexicals, even when parser-local identities are reused.
            Js.Program.runPageScriptForEffects
                "class __LexPrivateFirst { #v=1; get(){return this.#v;} }"
            Js.Program.runPageScriptForEffects
                "class __LexPrivateSecond { #v=2; get(){return this.#v;} }"
            let privateValues =
                Js.Program.runPageScriptToString
                    "String(new __LexPrivateFirst().get())+':'+String(new __LexPrivateSecond().get())"
            let saved = Js.Program.captureWorldCheckpoint()
            Js.Program.newWorldFromRuntimeImage()
            let empty = Js.Program.runPageScriptToString "typeof __lexWorldNumber"
            Js.Program.runPageScriptForEffects "let __lexWorldNumber=91;"
            let second = Js.Program.runPageScriptToString "String(__lexWorldNumber)"
            Js.Program.restoreWorldCheckpoint saved
            let restored = Js.Program.runPageScriptToString "String(__lexWorldNumber)+':'+String(__lexWorldObject.n)"
            String.concat "|" [first; patterns; privateValues; empty; second; restored]
        finally
            Js.Program.newWorldFromRuntimeImage())
        "24:28:false|6:7:8|1:2|undefined|91|24:4"

    testNativeString "classic lexical TDZ const and declaration conflicts" (fun () ->
        let jit = Js.Program.ensureJitInitialized()
        Js.Program.newWorldFromRuntimeImage()
        try
            Js.Program.runPageScriptForEffects """
                var __lexReferenceCtor=ReferenceError;
                var __lexTypeCtor=TypeError;
                var __lexSyntaxCtor=SyntaxError;
                ReferenceError=function(){};
                TypeError=function(){};
                SyntaxError=function(){};
                globalThis.__lexTrace='';
                try { typeof __lexTdz; } catch(e) { __lexTrace=e.name+':'+String(e instanceof __lexReferenceCtor); }
                let __lexTdz=5;
                const __lexConst=8;
                try { __lexConst=9; } catch(e) { __lexTrace=__lexTrace+':'+e.name+':'+String(e instanceof __lexTypeCtor); }
                globalThis.__lexSide=0;
            """
            let conflicting = Js.Compile.Compile.compilePageScript jit "var __lexConst;"
            Js.Compile.Compile.runWithHeapNamed "lexical-syntax-error" conflicting |> ignore
            let exceptionOffset = int Js.Runtime.Context.ContextOffsets.ExceptionValue
            let error = Js.Runtime.Context.readCtx64 exceptionOffset
            Js.Runtime.Context.writeCtx64 exceptionOffset 0L
            Js.Runtime.Roots.withRoots [| error |] (fun rooted ->
                Js.Runtime.ObjectDef.publishGlobal "__lexCaughtSyntax" (rooted 0))
            let syntaxPrototype =
                Js.Program.runPageScriptToString "String(__lexCaughtSyntax instanceof __lexSyntaxCtor)"
            let rejects source =
                try
                    Js.Program.runPageScriptForEffects source
                    false
                with :? System.InvalidOperationException -> true
            let duplicateLex = rejects "globalThis.__lexSide=1; let __lexTdz=6;"
            let duplicateVar = rejects "globalThis.__lexSide=2; var __lexConst;"
            let duplicateFunction = rejects "globalThis.__lexSide=3; function __lexTdz(){}"
            Js.Program.runPageScriptForEffects "var __lexExistingVar=1;"
            let lexicalAfterVar = rejects "globalThis.__lexSide=4; let __lexExistingVar=2;"
            let noPartial = rejects "let __lexFresh=1; let __lexTdz=7;"
            Js.Program.runPageScriptForEffects
                "Object.defineProperty(globalThis,'__lexRestricted',{value:1,configurable:false});"
            let restricted = rejects "globalThis.__lexSide=5; let __lexRestricted=2;"
            let result =
                Js.Program.runPageScriptToString
                    "__lexTrace+':'+String(__lexTdz)+':'+String(__lexConst)+':'+String(__lexSide)+':'+typeof __lexFresh"
            String.concat "|" [result; syntaxPrototype; string duplicateLex; string duplicateVar; string duplicateFunction; string lexicalAfterVar; string noPartial; string restricted]
        finally
            Js.Program.newWorldFromRuntimeImage())
        "ReferenceError:true:TypeError:true:5:8:0:undefined|true|True|True|True|True|True|True"

let private testClassicScriptDeleteBindings () =
    testNativeString "classic delete bindings and var redeclaration" (fun () ->
        let jit = Js.Program.ensureJitInitialized()
        Js.Program.newWorldFromRuntimeImage()
        try
            let earlier =
                Js.Compile.Compile.compilePageScript jit
                    "globalThis.__deleteEarlier=delete __deleteLexical;"
            Js.Program.runPageScriptForEffects
                "globalThis.__deleteLexical=99; let __deleteLexical=23;"
            Js.Compile.Compile.runWithHeapNamed "earlier-delete-lexical" earlier |> ignore
            let lexical =
                Js.Program.runPageScriptToString """
                    String(__deleteEarlier)+':'+String(delete __deleteLexical)+':'+
                    String(Object.prototype.hasOwnProperty.call(globalThis,'__deleteLexical'))+':'+
                    String(delete globalThis.__deleteLexical)+':'+String(__deleteLexical)+':'+
                    String(Object.prototype.hasOwnProperty.call(globalThis,'__deleteLexical'))+':'+
                    String((function(){let local=1; return delete local;})())
                """
            let withScope =
                Js.Program.runPageScriptToString
                    "(function(){var o={__deleteLexical:1}; var result; with(o){result=delete __deleteLexical;} return String(result)+':'+String('__deleteLexical' in o)+':'+String(__deleteLexical);})()"
            Js.Program.runPageScriptForEffects "globalThis.__deleteVar=1;"
            Js.Program.runPageScriptForEffects "var __deleteVar;"
            let bare = Js.Program.runPageScriptToString "String(delete __deleteVar)"
            let afterBare = Js.Program.runPageScriptToString "let __deleteVar=2; String(__deleteVar)"
            Js.Program.runPageScriptForEffects "globalThis.__deleteProperty=1;"
            Js.Program.runPageScriptForEffects "var __deleteProperty;"
            let property = Js.Program.runPageScriptToString "String(delete globalThis.__deleteProperty)"
            let afterProperty = Js.Program.runPageScriptToString "let __deleteProperty=3; String(__deleteProperty)"
            Js.Program.runPageScriptForEffects "globalThis.__deleteReflect=1;"
            Js.Program.runPageScriptForEffects "var __deleteReflect;"
            let reflected = Js.Program.runPageScriptToString "String(Reflect.deleteProperty(globalThis,'__deleteReflect'))"
            let afterReflect = Js.Program.runPageScriptToString "let __deleteReflect=4; String(__deleteReflect)"
            Js.Program.runPageScriptForEffects "globalThis.__deleteReadd=1;"
            Js.Program.runPageScriptForEffects "var __deleteReadd;"
            Js.Program.runPageScriptForEffects "delete globalThis.__deleteReadd; globalThis.__deleteReadd=5;"
            let readded = Js.Program.runPageScriptToString "let __deleteReadd=6; String(__deleteReadd)+':'+String(globalThis.__deleteReadd)"
            Js.Program.runPageScriptForEffects
                "Object.defineProperty(globalThis,'__deleteLocked',{value:1,configurable:false}); var __deleteLocked; globalThis.__strictDeleteSide=0;"
            let locked = Js.Program.runPageScriptToString "String(delete globalThis.__deleteLocked)"
            let rejected source =
                try Js.Program.runPageScriptForEffects source; false
                with _ -> true
            let lockedRedeclaration = rejected "let __deleteLocked=7;"
            let strictEarly = rejected "'another directive'; 'use strict'; globalThis.__strictDeleteSide=1; delete __deleteVar;"
            let inheritedEarly = rejected "'use strict'; globalThis.__strictDeleteSide=2; function __strictDeleteFunction(){delete __deleteVar;}"
            let classEarly = rejected "globalThis.__strictDeleteSide=3; class __StrictDeleteClass { constructor(){delete __deleteVar;} }"
            let side = Js.Program.runPageScriptToString "String(__strictDeleteSide)"
            String.concat "|" [lexical; withScope; bare; afterBare; property; afterProperty; reflected; afterReflect; readded
                               locked; string lockedRedeclaration; string strictEarly; string inheritedEarly; string classEarly; side]
        finally
            Js.Program.newWorldFromRuntimeImage())
        "false:false:true:true:23:false:false|true:false:23|true|2|true|3|true|4|6:5|false|True|True|True|True|0"

let private testHighOffsetAfterMinorGc () =
    let name = "high-offset heap refs work after minor GC"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        Js.Program.ensureJitInitialized() |> ignore
        // Objects live in old space after a collection; the second old space starts above
        // 512 MiB with the default heap. A full collection moves everything there.
        let crossesHighOffsetGuard () =
            Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.OldAllocPtr) - int64 Js.Value.Tagged.heapBase >= 0x20000000L
        if not (crossesHighOffsetGuard()) then
            Js.Compile.Compile.forceFullCollection() |> ignore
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
        // Under JS_GC_STRESS_FULL a collection in the script above, or the forced one, can be a
        // full one, which moves everything to the other (low) old space. Moving it all back with
        // one more full collection restores the premise: the objects sit above the guard now.
        if not (crossesHighOffsetGuard()) then
            Js.Compile.Compile.forceFullCollection() |> ignore
        let crossedBeforeUse = crossesHighOffsetGuard()
        let fullsBeforeUse = Js.Runtime.Builtins.gcFullCount()
        Js.Program.runPageScriptForEffects """
            globalThis.__highObj.z = 50;
            globalThis.__highResult = String(globalThis.__highObj.z) + '|' +
                String(globalThis.__highObj.m(2)) + '|' +
                String(globalThis.__highFn.apply(null, [3, 4]));
        """
        let result = Js.Program.globalPropertyToString "__highResult"
        // Still above the guard, unless a stressed full collection moved everything during the
        // script (the result is then checked all the same, the objects were high when it began).
        let crossedHighGuard =
            crossedBeforeUse && (crossesHighOffsetGuard() || Js.Runtime.Builtins.gcFullCount() <> fullsBeforeUse)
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

/// A string is at most 2^24 - 1 code units (the length field of its header). Every builder that
/// can pass that throws RangeError "Invalid string length": `+` (js_add_slow) wrapped the length
/// silently, so `s + s` of 2^23 code units read as an empty string. The pre-built RangeErrors carry
/// their own messages: they all read "Offset is outside the bounds of the DataView".
let private testStringLengthLimit () =
    let name = "strings past 2^24 - 1 code units throw RangeError"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let result =
            Js.Program.runPageScriptToString """
                var max = 16777215, h = 'x'.repeat(8388608), out = [];
                function rangeMessage(f) {
                    try { var r = f(); return 'no error ' + r.length; }
                    catch (e) { return (e instanceof RangeError) + ':' + e.message; }
                }
                var under = h + h.slice(1);
                out.push(under.length, under.charCodeAt(max - 1), 'x'.repeat(max).length,
                         h.padEnd(max, 'y').length, [h, h.slice(1)].join('').length, JSON.stringify(h.slice(2)).length);
                out.push(rangeMessage(function () { return h + h; }));
                out.push(rangeMessage(function () { var a = h; a += h; return a; }));
                out.push(rangeMessage(function () { return under + 'z'; }));
                out.push(rangeMessage(function () { return `${h}${h}`; }));
                out.push(rangeMessage(function () { return h.concat(h); }));
                out.push(rangeMessage(function () { return [h, h].join(''); }));
                out.push(rangeMessage(function () { return JSON.stringify([h, h]); }));
                out.push(rangeMessage(function () { return h.padStart(max + 1); }));
                out.push(rangeMessage(function () { return 'x'.repeat(max + 1); }));
                out.push(rangeMessage(function () { return new DataView(new ArrayBuffer(4), 8); }));
                out.push(rangeMessage(function () { var a = []; a.length = -1; return a; }));
                out.join('|')
            """
        let tooLong = "true:Invalid string length"
        let expected =
            String.concat "|"
                ([ "16777215"; "120"; "16777215"; "16777215"; "16777215"; "8388608" ]
                 @ List.replicate 9 tooLong
                 @ [ "true:Offset is outside the bounds of the DataView"; "true:Invalid array length" ])
        if result = expected then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let msg = sprintf "result=%s (expected %s)" result expected
            results <- results @ [{ Name = name; Passed = false; Message = msg }]
            printfn "FAIL: %s" msg
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

/// Builtins that build a long string (case mapping, repeat, padding, a global replace, concat,
/// fromCharCode, JSON.stringify) build it in one allocation or one join. They appended a piece at a
/// time, copying the text built so far each time: 150,000 characters took about 2.5 s per call and
/// some 5,000 collections in all on the default heap (minutes in a 4 MB heap). The collection count
/// bounds the work, unless JS_GC_STRESS sets how often there is one.
let private testLongStringBuildersAreLinear () =
    let name = "long string builders allocate their result once"
    printf "  %-50s " name
    System.Console.Out.Flush()
    try
        let minorBefore = Js.Runtime.Builtins.gcMinorCount()
        let result =
            Js.Program.runPageScriptToString """
                var u = 'abcdefghij', parts = []; for (var i = 0; i < 15000; i++) parts.push(u); var big = parts.join('');
                [big.toUpperCase().charCodeAt(149998), big.toLowerCase().length, big.padStart(160000, 'xy').slice(0, 3),
                 big.padEnd(160003, 'xy').slice(-3), u.repeat(15000).length, big.replace(/c/g, 'C').slice(0, 4),
                 String.fromCharCode.apply(null, [72, 105]), ''.concat(big, u).length, JSON.stringify(parts).length,
                 JSON.stringify('a\nb"' + big).length].join('|')
            """
        let collections = Js.Runtime.Builtins.gcMinorCount() - minorBefore
        let stressed = not (System.String.IsNullOrEmpty (System.Environment.GetEnvironmentVariable "JS_GC_STRESS"))
        let expected = "73|150000|xyx|xyx|150000|abCd|Hi|150010|195001|150008"
        if result = expected && (stressed || collections < 50L) then
            results <- results @ [{ Name = name; Passed = true; Message = "" }]
            printfn "PASS"
        else
            let msg = sprintf "result=%s (expected %s) collections=%d" result expected collections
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
        [| "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        try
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
            | JIR.SVarDecl decls ->
                decls |> List.exists (fun d ->
                    d.Name = "Sender" || d.Name.StartsWith("$bc$lex_Sender_", System.StringComparison.Ordinal))
            | _ -> false
        let isClassDefineMembers = function
            | JIR.SExpr(JIR.ECall(JIR.EIntrinsic Js.Lang.Ast.ClassDefineMembers, _, _, _, _)) -> true
            | _ -> false
        match optionalFn with
        | Some fn ->
            let hasArtificialSenderBlock =
                fn.Body
                |> List.exists (function
                    | JIR.SBlock body -> body |> List.exists (fun s -> isSenderDecl s || isClassDefineMembers s)
                    | _ -> false)
            let hasSameScopeSender =
                fn.Body |> List.exists isSenderDecl
            let hasSameScopeClassDefineMembers =
                fn.Body |> List.exists isClassDefineMembers
            let hasLaterResultDecl =
                fn.Body
                |> List.exists (function
                    | JIR.SVarDecl decls -> decls |> List.exists (fun decl -> decl.Name = "result")
                    | _ -> false)
            if hasSameScopeSender && hasSameScopeClassDefineMembers && hasLaterResultDecl && not hasArtificialSenderBlock then
                results <- results @ [{ Name = name; Passed = true; Message = "" }]
                printfn "PASS"
            else
                let message =
                    sprintf
                        "expected Sender, ClassDefineMembers, and result at function scope, got sameScope=%b classDefineMembers=%b result=%b artificialBlock=%b body=%A"
                        hasSameScopeSender
                        hasSameScopeClassDefineMembers
                        hasLaterResultDecl
                        hasArtificialSenderBlock
                        (fn.Body |> List.map (function
                            | JIR.SFunctionDecl(n, _) -> "fn:" + n
                            | JIR.SVarDecl decls -> "var:" + (decls |> List.map (fun d -> d.Name) |> String.concat ",")
                            | JIR.SExpr(JIR.ECall(JIR.EIntrinsic i, _, _, _, _)) -> sprintf "intrinsic:%A" i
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

let private withBaselineAwaitEnv (forceDefer: bool) (work: unit -> string) =
    let envKeys =
        [ "JS_BASELINE_V4"
          "JS_BASELINE_V4_FAIL_UNSUPPORTED"
          "JS_BASELINE_V4_DEFER_BODIES"
          "JS_BASELINE_V4_DEFER_BODY_THRESHOLD"
          "JS_BASELINE_EXEC_TIMEOUT_MS" ]
    let savedEnv = envKeys |> List.map (fun key -> key, System.Environment.GetEnvironmentVariable(key))
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", if forceDefer then "1" else "0")
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", null)
        System.Environment.SetEnvironmentVariable("JS_BASELINE_EXEC_TIMEOUT_MS", "30000")
        Js.Compile.Compile.useBaselineJIT <- true
        work()
    finally
        for key, value in savedEnv do
            System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline

let private testBaselineUnusedDeferredAsyncBodyDoesNotBlockScript () =
    testNativeString
        "baseline unused deferred async body does not block the script"
        (fun () ->
            withBaselineAwaitEnv true (fun () ->
                let filler = String.replicate 4000 "keep = keep + 1;\n"
                let code =
                    "var fired = 1; globalThis.__lazy_unused_async_seen = 'unset';\n" +
                    "async function unused(){ var keep = 0;\n" +
                    filler +
                    "var y = await Promise.resolve(1); return y + keep; }\n" +
                    "globalThis.__lazy_unused_async_seen = fired;"
                Js.Program.runPageScriptForEffects code
                Js.Program.globalPropertyToString "__lazy_unused_async_seen"))
        "1"

// The tests from here to `testBaselineAwaitMidExpressionKeepsEvalOperands` used to
// assert await-OSR internals (descriptor and materialisation counts, slice sizes,
// frame origins). `await` runs on activations now (docs/SUSPENSION-DESIGN.md, stage
// S4); each test keeps its script and asserts what the script computes.

let private testBaselineAwaitResumesOnPromiseResolvedLater () =
    testNativeString
        "baseline await resumes on a promise resolved later"
        (fun () ->
            withBaselineAwaitEnv false (fun () ->
                Js.Program.runToString
                    "var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; }); globalThis.__lazy_osr_value = 'pending'; async function f(){ var x = 2; var y = await p; return x + y; } f().then(function(v){ globalThis.__lazy_osr_value = v; }); resolveP(5);"
                |> ignore
                Js.Program.globalPropertyToString "__lazy_osr_value"))
        "7"

let private testBaselineAwaitInAnonymousFunctionExpression () =
    testNativeString
        "baseline await in an anonymous async function expression"
        (fun () ->
            withBaselineAwaitEnv false (fun () ->
                Js.Program.runToString
                    ("var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                     "globalThis.__anonymous_osr_value = 'pending';\n" +
                     "var f = async function(){ var x = 2; var y = await p; return x + y; };\n" +
                     "f().then(function(v){ globalThis.__anonymous_osr_value = v; });\n" +
                     "resolveP(5);")
                |> ignore
                Js.Program.globalPropertyToString "__anonymous_osr_value"))
        "7"

let private testBaselineAwaitOfAlreadyResolvedPromise () =
    testNativeString
        "baseline await of an already resolved promise"
        (fun () ->
            withBaselineAwaitEnv false (fun () ->
                Js.Program.runToString
                    ("globalThis.__resolved_await_osr_suspends = 'pending';\n" +
                     "var order = '';\n" +
                     "async function f(){ var x = 2; var y = await Promise.resolve(5); order = order + 'resumed'; return x + y; }\n" +
                     "f().then(function(v){ globalThis.__resolved_await_osr_suspends = v + ':' + order; });\n" +
                     "order = order + 'sync,';")
                |> ignore
                Js.Program.globalPropertyToString "__resolved_await_osr_suspends"))
        "7:sync,resumed"

let private testBaselineTwoAwaitsOnSeparatePromises () =
    testNativeString
        "baseline two awaits on separately resolved promises"
        (fun () ->
            withBaselineAwaitEnv false (fun () ->
                Js.Program.runToString
                    "var r1; var p1 = new Promise(function(resolve){ r1 = resolve; }); var r2; var p2 = new Promise(function(resolve){ r2 = resolve; }); async function f(){ var a = await p1; var b = await p2; return a * 10 + b; } f().then(function(v){ globalThis.__canonical_site_resume = v; }); r1(2); r2(3);"
                |> ignore
                Js.Program.globalPropertyToString "__canonical_site_resume"))
        "23"

let private testBaselineEntryClearsStalePendingExceptionBeforeDeferredHoist () =
    testNativeString
        "baseline entry clears stale pending exception before deferred hoist"
        (fun () ->
            withBaselineAwaitEnv true (fun () ->
                Js.Runtime.Context.writeCtx64
                    (int Js.Runtime.Context.ContextOffsets.ExceptionValue)
                    (int64 Js.Value.Tagged.jsUndefined)
                let code =
                    "async function unused(){ var keep = 1; var y = await Promise.resolve(1); return y + keep; }\n" +
                    "globalThis.__stale_exception_deferred_hoist = typeof Promise + ':' + typeof Promise.resolve;"
                Js.Program.runPageScriptForEffects code
                Js.Program.globalPropertyToString "__stale_exception_deferred_hoist"))
        "function:function"

// Deferred function bodies (JS_BASELINE_V4_DEFER_BODIES=1): an async function whose
// body is compiled on first call still gets its two entries and its resume table.
// These were the slicer tests; the scripts are theirs, completed so that the awaited
// promise settles and the result is observable.
let private runDeferredAwaitScript (code: string) (globalName: string) =
    withBaselineAwaitEnv true (fun () ->
        Js.Program.runToString code |> ignore
        Js.Program.globalPropertyToString globalName)

let private testBaselineDeferredAwaitAmongManyUnusedAsyncFunctions () =
    testNativeString
        "baseline deferred await among many unused async functions"
        (fun () ->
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
            runDeferredAwaitScript
                (unused +
                 "var p = Promise.resolve(5); async function used(){ var y = await p; return y; } used().then(function(v){ globalThis.__lazy_slice_seen = v; });")
                "__lazy_slice_seen")
        "5"

let private testBaselineDeferredAwaitKeepsHeapNumberLocals () =
    testNativeString
        "baseline deferred await keeps heap number locals"
        (fun () ->
            runDeferredAwaitScript
                ("var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                 "async function usedFloat(){ var a = 0.5; var b = -0.25; var c = 268435456.5; var d = 0.000001; var y = await p; return a + b + c + d + y; }\n" +
                 "usedFloat().then(function(v){ globalThis.__lazy_float_slice_seen = String(v); }); resolveP(1);")
                "__lazy_float_slice_seen")
        "268435457.750001"

let private testBaselineDeferredAwaitAfterLargeFunctionPrefix () =
    testNativeString
        "baseline deferred await after a 4000-statement prefix"
        (fun () ->
            let filler = String.replicate 4000 "keep = keep + 1;\n"
            runDeferredAwaitScript
                ("var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                 "async function usedLargeTarget(){ var keep = 0;\n" +
                 filler +
                 "var y = await p; return y + keep; }\n" +
                 "usedLargeTarget().then(function(v){ globalThis.__large_target_slice_seen = v; }); resolveP(3);")
                "__large_target_slice_seen")
        "4003"

let private testBaselineDeferredAwaitRunsTailAfterSecondAwait () =
    testNativeString
        "baseline deferred await runs the tail after a second await"
        (fun () ->
            let tail = String.replicate 20 "tail = tail + 1;\n"
            runDeferredAwaitScript
                ("var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                 "var resolveQ; var q = new Promise(function(resolve){ resolveQ = resolve; });\n" +
                 "async function usedAwaitWindow(){ var y = await p; var z = await q; var tail = 0;\n" +
                 tail +
                 "return y + z + tail; }\n" +
                 "usedAwaitWindow().then(function(v){ globalThis.__await_window_slice_seen = v; }); resolveP(1); resolveQ(2);")
                "__await_window_slice_seen")
        "23"

let private testBaselineDeferredAwaitInLongSequenceExpression () =
    testNativeString
        "baseline deferred await at the end of a 2000-element sequence expression"
        (fun () ->
            let prefix = String.replicate 2000 "keep = keep + 1, "
            runDeferredAwaitScript
                ("var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                 "async function usedExpressionWindow(){ var keep = 0; return (" +
                 prefix +
                 "await p, " +
                 "keep); }\n" +
                 "usedExpressionWindow().then(function(v){ globalThis.__expr_window_slice_seen = v; }); resolveP(0);")
                "__expr_window_slice_seen")
        "2000"

let private testBaselineDeferredAwaitInFunctionNestedInLargeFunction () =
    testNativeString
        "baseline deferred await in an async function nested in a large function"
        (fun () ->
            let filler = String.replicate 1000 "outerKeep = outerKeep + 1;\n"
            runDeferredAwaitScript
                ("var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                 "function outer(){ var outerKeep = 0;\n" +
                 filler +
                 "async function inner(){ var y = await p; return y + outerKeep; }\n" +
                 filler +
                 "inner().then(function(v){ globalThis.__ancestor_slice_seen = v; }); }\n" +
                 "outer(); resolveP(9);")
                "__ancestor_slice_seen")
        "2009"

let private testBaselineDeferredAwaitInFunctionDeclaredInBlock () =
    testNativeString
        "baseline deferred await in an async function declared in a block"
        (fun () ->
            let filler = String.replicate 700 "outerKeep = outerKeep + 1;\n"
            runDeferredAwaitScript
                ("var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                 "function outer(){ var outerKeep = 0;\n" +
                 "if (outerKeep === 0) {\n" +
                 filler +
                 "async function inner(){ var y = await p; return y + outerKeep; }\n" +
                 filler +
                 "inner().then(function(v){ globalThis.__ancestor_container_slice_seen = v; });\n" +
                 "} else {\n" +
                 filler +
                 "}\n" +
                 "}\n" +
                 "outer(); resolveP(9);")
                "__ancestor_container_slice_seen")
        "1409"

let private testBaselineDeferredAwaitAfterFourHundredCallArguments () =
    testNativeString
        "baseline deferred await with 400 call arguments on the eval stack"
        (fun () ->
            let prefixArgs = String.replicate 400 "keep = keep + 1, "
            runDeferredAwaitScript
                ("var resolveP; var p = new Promise(function(resolve){ resolveP = resolve; });\n" +
                 "function sink(){ var n = arguments.length; return n + ':' + arguments[0] + ':' + arguments[n - 3] + ':' + arguments[n - 2] + ':' + arguments[n - 1]; }\n" +
                 "async function usedCallArgumentWindow(){ var keep = 0; return sink(" +
                 prefixArgs +
                 "await p, " +
                 "keep); }\n" +
                 "usedCallArgumentWindow().then(function(v){ globalThis.__call_arg_window_slice_seen = v; }); resolveP('P');")
                "__call_arg_window_slice_seen")
        "402:1:400:P:400"

let private testBaselineAwaitMidExpressionKeepsEvalOperands () =
    testNativeString
        "baseline await mid-expression keeps the operands already evaluated"
        (fun () ->
            withBaselineAwaitEnv false (fun () ->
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
                sprintf "%s,%s,%s"
                    (Js.Program.globalPropertyToString "__osr_eval_operand_call")
                    (Js.Program.globalPropertyToString "__osr_eval_operand_binary")
                    (Js.Program.globalPropertyToString "__osr_eval_operand_write")))
        "A:B:C,42,Z"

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

let private testPromiseBatch65Reactions () =
    testStrictBaselineV4GlobalAfterRun "strict v4 Promise fan-out drains single-enqueue queue in FIFO order"
        """
        (function(){
            var log = [];
            var res;
            var p = new Promise(function(r){ res = r; });
            p.then(function(v){ log.push('a:' + v); });
            p.then(function(v){
                log.push('b:' + v);
                Promise.resolve(v + 1).then(function(v2){ log.push('b2:' + v2); });
                queueMicrotask(function(){ log.push('qm'); });
            });
            p.then(function(v){ log.push('c:' + v); });
            p.then(function(v){ log.push('d:' + v); });
            res(5);
            Promise.resolve(9).then(function(v){ log.push('s1:' + v); });
            Promise.resolve(10).then(function(v){
                log.push('s2:' + v);
                queueMicrotask(function(){ globalThis.__b65_fanout = log.join(','); });
            });
        })();
        """
        "__b65_fanout"
        "a:5,b:5,c:5,d:5,s1:9,s2:10,b2:6,qm"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise await loop across resolved, thenable, and rejected iterations"
        """
        (function(){
            async function runLoop() {
                var out = [];
                for (var i = 0; i < 6; i++) {
                    if (i === 3) {
                        try {
                            await Promise.reject('err3');
                        } catch (e) {
                            out.push('c:' + e);
                        }
                    } else if (i === 5) {
                        var pLater = new Promise(function(resolve){
                            queueMicrotask(function(){ resolve(55); });
                        });
                        out.push('v:' + (await pLater));
                    } else {
                        var src = (i % 2 === 0)
                            ? Promise.resolve(i * 10)
                            : { then: function(resolve){ resolve(i * 10 + 1); } };
                        out.push('v:' + (await src));
                    }
                }
                return out.join(',');
            }
            runLoop().then(function(res){ globalThis.__b65_await_loop = res; });
        })();
        """
        "__b65_await_loop"
        "v:0,v:11,v:20,c:err3,v:40,v:55"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise.all controller array handles empty, out-of-order, and duplicate rejections"
        """
        (function(){
            var r1, r2, r3, j3;
            var p1 = new Promise(function(r){ r1 = r; });
            var p2 = new Promise(function(r){ r2 = r; });
            var p3 = new Promise(function(r, j){ r3 = r; j3 = j; });
            var out = { empty: '', vals: '', rej: '' };
            function finish() {
                if (out.empty !== '' && out.vals !== '' && out.rej !== '') {
                    globalThis.__b65_promise_all = out.empty + '|' + out.vals + '|' + out.rej;
                }
            }
            Promise.all([]).then(function(v){ out.empty = 'len:' + v.length; finish(); });
            Promise.all([p1, 20, p2, Promise.resolve(40)]).then(function(v){ out.vals = v.join(','); finish(); });
            Promise.all([p3, Promise.reject('first')]).then(
                function(){ out.rej = 'unexpected'; finish(); },
                function(e){ out.rej = 'caught:' + e; finish(); }
            );
            r2(30);
            r1(10);
            j3('second');
            r3(99);
        })();
        """
        "__b65_promise_all"
        "len:0|10,20,30,40|caught:first"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise thenable adoption enforces single resolution and turn ordering"
        """
        (function(){
            var log = [];
            var t2 = { then: function(resolve){ resolve(77); } };
            var t1 = {
                then: function(resolve, reject){
                    resolve(t2);
                    reject('ignored');
                    throw 'ignored2';
                }
            };
            var tThrow = { then: function(){ throw 'tboom'; } };
            Promise.resolve(t1).then(function(v){
                log.push('t1:' + v);
                return { then: function(r){ r(v + 3); } };
            }).then(function(v){
                log.push('chained:' + v);
                globalThis.__b65_thenable = log.join(',');
            });
            Promise.resolve(tThrow).catch(function(e){ log.push('tThrow:' + e); });
        })();
        """
        "__b65_thenable"
        "tThrow:tboom,t1:77,chained:80"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise reaction drain survives mid-drain __forceMinorGC"
        """
        (function(){
            var res, resLate;
            var p = new Promise(function(r){ res = r; });
            var pLate = new Promise(function(r){ resLate = r; });
            var payload = { msg: 'survive' };
            var log = [];
            p.then(function(v){
                log.push('1:' + v.msg);
                var junk = [];
                for (var i = 0; i < 1024; i++) junk.push({ k: i });
                __forceMinorGC();
                return { msg: v.msg + '+gc' };
            }).then(function(v2){
                log.push('3:' + v2.msg);
                resLate('late');
            });
            p.then(function(v){
                log.push('2:' + v.msg);
                __forceMinorGC();
            });
            async function af(){
                var x = await p;
                __forceMinorGC();
                log.push('4:' + x.msg);
            }
            af();
            Promise.all([p, pLate]).then(function(arr){
                log.push('all:' + arr[0].msg + ':' + arr[1]);
                globalThis.__b65_mid_drain_gc = log.join(',');
            });
            res(payload);
        })();
        """
        "__b65_mid_drain_gc"
        "1:survive,2:survive,4:survive,3:survive+gc,all:survive:late"

    testNativeString "Promise nested timer defer/restore reaction ordering"
        (fun () ->
            let keys = [| "JS_BASELINE_V4"; "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
            let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
            let prevBaseline = Js.Compile.Compile.useBaselineJIT
            try
                System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
                System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", "1")
                Js.Compile.Compile.useBaselineJIT <- true
                Js.Program.resetEngineForTesting()
                let jit = Js.Program.ensureJitInitialized()
                let compileQuotation (q: Microsoft.FSharp.Quotations.Expr<Js.QuoteLang.JsHeap.Value>) =
                    let hl = Js.QuoteLang.Compile.compileGcQuotation q.Raw
                    let backend = Js.Asm.Backend.current()
                    let addr = Js.Compile.Compile.compileIRToMachineCode backend jit hl
                    System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(nativeint addr)
                let deferThunk = compileQuotation Js.QuoteLang.BrowserPromiseRuntime.promiseDeferTimerReactionsQuotation
                let restoreThunk = compileQuotation Js.QuoteLang.BrowserPromiseRuntime.promiseRestoreTimerReactionsQuotation
                let runNoCheckpoint label code =
                    let func = Js.Compile.Compile.compilePageScript jit code
                    let shapeCount = int (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.ShapeCount))
                    Js.Compile.Compile.ensureShapeCapacity (shapeCount + 2048)
                    Js.Compile.Compile.runWithHeapNamedWithoutCheckpoint label func |> ignore

                // Case 1: nested defer across two timers, live drain in between, restore into empty queue.
                runNoCheckpoint "defer-init" "globalThis.__defer_log = []; Promise.resolve('d1').then(function(v){ globalThis.__defer_log.push(v); });"
                Js.Compile.Compile.runWithHeapNamedWithoutCheckpoint "defer-1" deferThunk |> ignore
                runNoCheckpoint "defer-2-queue" "Promise.resolve('d2').then(function(v){ globalThis.__defer_log.push(v); });"
                Js.Compile.Compile.runWithHeapNamedWithoutCheckpoint "defer-2" deferThunk |> ignore
                Js.Program.runPageScriptToString "Promise.resolve('live').then(function(v){ globalThis.__defer_log.push(v); });" |> ignore
                let afterLive = Js.Program.runPageScriptToString "globalThis.__defer_log.join(',')"
                Js.Compile.Compile.runWithHeapNamedWithoutCheckpoint "restore-empty" restoreThunk |> ignore
                Js.Program.runPageScriptToString "undefined" |> ignore
                let afterRestoreEmpty = Js.Program.runPageScriptToString "globalThis.__defer_log.join(',')"

                // Case 2: restore deferred reaction when reaction queue is already non-empty.
                runNoCheckpoint "defer-nonempty-1" "globalThis.__defer_log2 = []; Promise.resolve('def').then(function(v){ globalThis.__defer_log2.push(v); });"
                Js.Compile.Compile.runWithHeapNamedWithoutCheckpoint "defer-nonempty-save" deferThunk |> ignore
                runNoCheckpoint "defer-nonempty-2" "Promise.resolve('cur').then(function(v){ globalThis.__defer_log2.push(v); });"
                Js.Compile.Compile.runWithHeapNamedWithoutCheckpoint "restore-nonempty" restoreThunk |> ignore
                Js.Program.runPageScriptToString "undefined" |> ignore
                let afterRestoreNonEmpty = Js.Program.runPageScriptToString "globalThis.__defer_log2.join(',')"

                afterLive + "|" + afterRestoreEmpty + "|" + afterRestoreNonEmpty
            finally
                for (key, value) in saved do
                    System.Environment.SetEnvironmentVariable(key, value)
                Js.Compile.Compile.useBaselineJIT <- prevBaseline
                Js.Program.resetEngineForTesting())
        "live|live,d1,d2|cur,def"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise unhandledrejection and rejectionhandled across batches"
        """
        (function(){
            var log = [];
            var p1 = Promise.reject('e1');
            var p2 = Promise.reject('e2');
            globalThis.dispatchEvent = function(ev) {
                log.push(ev.type + ':' + ev.reason);
                if (ev.type === 'unhandledrejection') {
                    ev.preventDefault();
                    if (ev.promise === p1) {
                        queueMicrotask(function(){
                            p1.catch(function(e){
                                log.push('caught:' + e);
                                Promise.reject('e3');
                                queueMicrotask(function(){
                                    globalThis.__b65_rejection_events = log.join(',');
                                });
                            });
                        });
                    }
                }
            };
        })();
        """
        "__b65_rejection_events"
        "unhandledrejection:e1,unhandledrejection:e2,rejectionhandled:e1,caught:e1,unhandledrejection:e3"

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
    test "array expando survives index and push relocation"
        "var a=['x','y']; a.foo=1; a[3]='z'; a.push('w'); a.foo+':'+a.length+','+Object.keys(a).join('|')"
        "1:5,0|1|3|4|foo"

    test "array expando survives repeated growth, unshift and deletion"
        "var a=['x']; a.foo={value:23}; for(var i=0;i<80;i++){ a.push({i:i}); } a.unshift('first'); var keys=Object.keys(a); var present=keys.indexOf('foo')>=0; var v=a.foo.value; delete a.foo; v+':'+present+':'+String(a.foo)+':'+a.length+':'+a[0]+':'+a[81].i"
        "23:true:undefined:82:first:79"

    test "array expando attributes survive relocation"
        "var a=[0]; Object.defineProperty(a,'hidden',{value:7,writable:false,enumerable:false,configurable:true}); a.push({}); var d=Object.getOwnPropertyDescriptor(a,'hidden'); [a.hidden,d.value,d.writable,d.enumerable,d.configurable,Object.keys(a).indexOf('hidden')].join(':')"
        "7:7:false:false:true:-1"

    testStrictBaselineV4 "large promoted array keeps small-array expandos"
        "var a=[]; a.foo='before'; for(var i=0;i<65540;i++) a.push(i); var key='bar'; a[key]='after'; var keys=Object.keys(a); var d=Object.getOwnPropertyDescriptor(a,key); a.foo+':'+a.bar+':'+d.value+':'+d.enumerable+':'+a.length+':'+a[65539]+':'+(keys.indexOf('foo')>=0)+':'+(keys.indexOf('bar')>=0)"
        "before:after:after:true:65540:65539:true:true"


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

    testStrictBaselineV4DeferredBodies "parent reads the same rest array that its closure mutates"
        "'use strict'; function f(...items){const first=items[0]; const change=()=>{items[0]='updated';items.push('extra')};change();return [first,items[0],items.length].join(':')} f('original')"
        "original:updated:2"

    testStrictBaselineV4DeferredBodies "deferred v4 rest cleanup array survives forced gc before forEach"
        "'use strict'; var eh=function(a,...b){ __forceMinorGC(); b.forEach(c=>{ delete a.D[c]; a.order.push(c); }); }; var s={D:Object.create(null),order:[]}; s.D.base=true; var c0=compiledCountNative(); eh(s,'base'); var c1=compiledCountNative(); [String(c1>c0), s.order.join('|'), String(s.D.base)].join(':')"
        "true:base:undefined"

    testStrictBaselineV4DeferredBodies "deferred v4 for-of per-iteration let capture"
        "'use strict'; function A(){} A.prototype.run=function(v){ return 'A:' + v; }; function B(){} B.prototype.run=function(v){ return 'B:' + v; }; var F=[A,B]; for (let P of F) { let Z = P.prototype.run; P.prototype.run = function(v) { return Z.call(this, v) + '!'; }; } [new A().run('1'), new B().run('2')].join('|')"
        "A:1!|B:2!"

    testStrictBaselineV4DeferredBodies "deferred v4 try loop captures stable values but shares mutable bindings"
        "'use strict'; function collect(){var fs=[],i=0;let total=0;while(i<3)try{let n=++i;fs.push(()=>{total+=n;return total})}catch(e){throw e}return fs} collect().map(f=>f()).join(':')"
        "1:3:6"

    testStrictBaselineV4DeferredBodies "deferred v4 catch writes remain visible to sibling closures"
        "'use strict'; let read,write; do{try{throw 1}catch(e){let n=2;read=()=>e+n;write=()=>{e=3;n=4}}}while(false);write();String(read())"
        "7"

    testStrictBaselineV4DeferredBodies "deferred v4 outer let mutation in loop deferred closure"
        "'use strict'; let z = 0; const fns = []; for (let i of [1, 2, 3]) { fns.push(function() { z += i; }); } fns.forEach(function(fn) { fn(); }); String(z)"
        "6"

    testStrictBaselineV4DeferredBodies "deferred v4 loop let reassigned in deferred closure shares cell"
        "'use strict'; let set, get; for (let i of [1]) { let a = i; set = function(v) { a = v; }; get = function() { return a; }; } set(42); String(get())"
        "42"

    testPageScript "QuoteLang strict equality matches split string keys"
        "var arr='_noAccessors attached beforeRegister constructor created detached ready registered properties observers'.split(' '); var s=new Set(arr); [arr.indexOf('constructor'), arr.includes('constructor'), s.has('constructor'), s.has(arr[3]), arr[3] === 'constructor'].join(':')"
        "3:true:true:true:true"

    testStrictBaselineV4 "strict v4 string split result keeps Array.prototype push"
        "(function(){ 'use strict'; var a='Int8 Uint8'.split(' '); var r=a.push('BigInt64','BigUint64'); return [Array.isArray(a), typeof a.push, r, a.length, a.join('|')].join(':'); })()"
        "true:function:4:4:Int8|Uint8|BigInt64|BigUint64"

    testStrictBaselineV4 "strict v4 Object.create(array) resolves length, index, expando, and Array methods across IC loop"
        "(function(){ 'use strict'; var proto = [{name:'ID'}, {name:'CLASS'}]; proto.default = {name:'UNI'}; var o = Object.create(proto); var sum = 0; for (var i = 0; i < 10; i++) { sum += o.length + o.default.name.length; } var out = o.slice(0).concat(o.default); return [sum, o.length, o[0].name, o.default.name, out.length, out[2].name].join('|'); })()"
        "50|2|ID|UNI|3|UNI"

    testStrictBaselineV4 "strict v4 class calls reject forged and previously constructed receivers"
        """(function(){
            var calls=0;
            class C { constructor(x){ calls++; this.x=x; } }
            function Other(){}
            var fake=Object.create(C.prototype), real=new C(1), custom=Reflect.construct(C,[2],Other);
            function rejected(o){ try { C.call(o,99); return false; } catch(e){ return e instanceof TypeError; } }
            return [rejected(fake),rejected(real),rejected(custom),calls,'x' in fake,real.x,custom.x,custom instanceof Other].join('|');
        })()"""
        "true|true|true|2|false|1|2|true"

    testStrictBaselineV4 "strict v4 derived class calls fail before defaults or a constructor that returns its own object"
        """(function(){
            var defaults=0, bodies=0;
            function Parent(){}
            class D extends Parent { constructor(x,y=++defaults){ bodies++; return {value:x+y}; } }
            var o=new D(5), rejected=false;
            try { Reflect.apply(D,Object.create(D.prototype),[7]); } catch(e){ rejected=e instanceof TypeError; }
            return [rejected,defaults,bodies,o.value,D.length].join('|');
        })()"""
        "true|1|1|6|1"

    testStrictBaselineV4 "strict v4 super forwards construction but a nested ordinary call on this still fails"
        """(function(){
            var nested=false;
            class Base { constructor(x){ this.x=x; if(x) try { Base.call(this,0); } catch(e){ nested=e instanceof TypeError; } } }
            class Mid extends Base { constructor(x){ super(x+1); } }
            class Leaf extends Mid {}
            function Other(){}
            var o=Reflect.construct(Leaf,[6],Other);
            return [nested,o.x,Object.getPrototypeOf(o)===Other.prototype].join('|');
        })()"""
        "true|7|true"

    testStrictBaselineV4 "strict v4 Reflect.construct(Class, [], customNewTarget) uses a Proxy prototype"
        "(function(){ 'use strict'; class C { constructor() { this.a = 1; this.b = this.init + 2; } } var q = { init: 10 }; function w() {} w.prototype = new Proxy(q, { get(t, k) { return k in t ? t[k] : C.prototype[k]; }, set(t, k, v) { t[k] = v; return true; }, has(t, k) { return k in t || k in C.prototype; } }); Reflect.construct(C, [], w); var directErr = false; try { C(); } catch (e) { directErr = e instanceof TypeError; } return [q.a, q.b, directErr].join('|'); })()"
        "1|12|true"

    testStrictBaselineV4 "strict v4 Reflect.construct on derived hierarchy preserves custom prototypes"
        "(function(){ 'use strict'; class Base { constructor() { this.b = 1; } } class Mid extends Base { constructor() { super(); this.m = 2; } } class Leaf extends Mid { constructor() { super(); this.l = 3; } } var q = { existing: 10 }; function w() {} w.prototype = new Proxy(q, { get(t, k) { return k in t ? t[k] : Leaf.prototype[k]; }, set(t, k, v) { t[k] = v; return true; }, has(t, k) { return k in t || k in Leaf.prototype; } }); Reflect.construct(Leaf, [], w); function wPlain() {} var pInst = Reflect.construct(Leaf, [], wPlain); var errB = false, errM = false, errL = false; try { Base(); } catch (e) { errB = e instanceof TypeError; } try { Mid(); } catch (e) { errM = e instanceof TypeError; } try { Leaf(); } catch (e) { errL = e instanceof TypeError; } return [q.b, q.m, q.l, q.existing, pInst.b, pInst.m, pInst.l, Object.getPrototypeOf(pInst) === wPlain.prototype, errB, errM, errL].join('|'); })()"
        "1|2|3|10|1|2|3|true|true|true|true"

    testStrictBaselineV4 "strict v4 Object.defineProperty(fn, 'name') on fresh companion-less functions preserves FuncTable slots"
        "(function(){ 'use strict'; var shapeSeeds = []; for (var s = 0; s < 32; s++) { var o = { name: 'seed' + s }; shapeSeeds.push(o); } var parts = []; for (var i = 0; i < 128; i++) { parts.push('(x) => x + ' + i); } var fns = eval('[' + parts.join(',') + ']'); var ok = 0; for (var j = 0; j < fns.length; j++) { var fn = fns[j]; Object.defineProperty(fn, 'name', { value: 'module evaluation' }); var src = String(fn); if (fn.name === 'module evaluation' && fn.length === 1 && src.indexOf('=>') >= 0 && src.indexOf('[native code]') < 0 && fn(10) === 10 + j) { ok++; } } return ok + '/' + fns.length + ':' + shapeSeeds.length; })()"
        "128/128:32"

    testStrictBaselineV4 "strict v4 Proxy on prototype chain handles trapped and transparent proxies without stale IC"
        "(function(){ 'use strict'; var target = { base: 7 }; var gets = 0, sets = 0, hasCalls = 0; var p = new Proxy(target, { get(t, k) { gets++; return t[k]; }, set(t, k, v) { sets++; t[k] = v; return true; }, has(t, k) { hasCalls++; return k in t; } }); var o = Object.create(p); var total = 0; for (var i = 0; i < 8; i++) { total += o.base; } o.written = 9; var inHit = 'base' in o; var transp = Object.create(new Proxy({ v: 3 }, {})); var transpSum = 0; for (var j = 0; j < 8; j++) { transpSum += transp.v; } return [total, gets, sets, target.written, Object.prototype.hasOwnProperty.call(o, 'written'), inHit, hasCalls, transpSum].join('|'); })()"
        "56|8|1|9|false|true|1|24"

    testStrictBaselineV4 "strict v4 Object.create(function) resolves function companion properties"
        "(function(){ 'use strict'; function f() {} f.tag = 'fn'; var o = Object.create(f); var out = []; for (var i = 0; i < 6; i++) out.push(o.tag); return out.length + ':' + o.tag; })()"
        "6:fn"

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

    testStrictBaselineV4 "Map insert callback sees canonical key and may replace the table"
        "var m=new Map([[1,undefined]]),n=0; m.getOrInsertComputed(1,()=>++n); var r=m.getOrInsertComputed(-0,k=>{m.clear();m.set(k,4);m.set(2,5);return 1/k}); [r,m.size,m.get(0),n,m.getOrInsert(2,9)].join()"
        "Infinity,2,Infinity,0,5"
    testStrictBaselineV4 "Weak inserts preserve symbol keys beyond the object index threshold"
        "var w=new WeakMap(),s=Symbol(),t=new WeakSet([s]),caught=0; w.getOrInsert(s,3); for(var i=0;i<12;i++)w.set({},i); try{w.getOrInsertComputed(Symbol.for('bad'),()=>1)}catch(e){caught=e instanceof TypeError} [w.getOrInsertComputed(s,()=>4),w.delete(s),w.has(s),t.has(s),caught].join()"
        "3,true,false,true,true"
    testStrictBaselineV4 "groupBy interleaves keys with iteration and closes on key conversion failure"
        """
        var trace=[], fail={}, sym=Symbol();
        var items={*[Symbol.iterator](){try{trace.push('a');yield 1;trace.push('b');yield 2;}finally{trace.push('close');}}};
        try { Object.groupBy(items,()=>({[Symbol.toPrimitive](){throw fail;}})); }
        catch(e) { trace.push(e===fail); }
        var m=Map.groupBy(items,(x,i)=>{trace.push(i);return sym;});
        trace.push(m.get(sym).join(''));
        trace.join(':')
        """
        "a:close:true:a:0:b:1:close:12"

    testStrictBaselineV4 "set composition snapshots difference, follows live intersection and closes early"
        """
        var a=new Set([1,2]), b={size:3,has(v){a.delete(2);a.add(3);return v===1;},keys(){throw 1;}};
        var diff=[...a.difference(b)], seen=[];
        b.has=function(v){seen.push(v);if(v===1)a.add(4);return v!==1;};
        var inter=[...a.intersection(b)], closed=0;
        var c={size:1,has(){throw 2;},keys(){return {next(){return {value:3,done:false};},return(){closed++;return {};}};}};
        [diff,inter,seen,a.isDisjointFrom(c),closed].join(':')
        """
        "2:3,4:1,3,4:false:1"

    testStrictBaselineV4 "collection constructors require new and clear cannot rebrand a receiver"
        """
        var errors=0, m=new Map([[1,2]]), s=new Set([3]);
        for(var C of [Map,Set,WeakMap,WeakSet]) {
          try { C.call(m); } catch(e) { if(e instanceof TypeError) errors++; }
        }
        try { m.clear.call(s); } catch(e) { if(e instanceof TypeError) errors++; }
        try { s.clear.call(m); } catch(e) { if(e instanceof TypeError) errors++; }
        [errors,m.get(1),s.has(3),new (class extends Map {})([[4,5]]).get(4)].join(':')
        """
        "6:2:true:5"

    testStrictBaselineV4 "weak collection brand checks precede primitive key misses"
        """
        var w=new WeakMap(), s=new WeakSet(), errors=0;
        for (var f of [w.get,w.has,w.delete,s.has,s.delete]) {
          for (var obj of [null,{},new Proxy(w,{}),new Proxy(s,{})]) {
            try { f.call(obj,42); } catch(e) { if(e instanceof TypeError) errors++; }
          }
        }
        [errors,w.has(42),s.has(42)].join(':')
        """
        "20:false:false"

    testStrictBaselineV4 "iterator disposal ignores return value and propagates getter failure"
        """
        var d=Iterator.prototype[Symbol.dispose], calls=0;
        var x={return(){if(this===x && arguments.length===0) calls++; return 42;}};
        var result=d.call(x);
        try { d.call({get return(){throw x;}}); } catch(e){if(e===x) calls++;}
        [calls,result===undefined,d.call({return:null})===undefined].join(':')
        """
        "2:true:true"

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

    // A method that increments a field in a loop, called twice (the scaled-down form of two
    // 10M-iteration calls that ran past the execution budget): every write used to miss its
    // inline cache, because the populate builtin read its arguments one slot off.
    testStrictBaselineV4PerfMax "strict v4 named write IC hits for a field incremented in a method called twice"
        "(function(){class Q { constructor(){ this._x = 0 } run(n){ for (let i = 0; i < n; i++) this._x++; return this._x } } var a = new Q().run(20000); var b = new Q().run(20000); return a + ':' + b;})()"
        "20000:20000"
        None
        (Some 64L)

    testStrictBaselineV4PerfMax "strict v4 named write IC hits for a class field incremented in a method called twice"
        "(function(){class Q { _x = 0; run(n){ for (let i = 0; i < n; i++) this._x++; return this._x } } var a = new Q().run(20000); var b = new Q().run(20000); return a + ':' + b;})()"
        "20000:20000"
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

    testStrictBaselineV4PerfMaxGet "strict v4 named read IC caches prototype getters"
        "(function(){function A(v){this.v=v;} Object.defineProperty(A.prototype,'x',{get:function(){return this.v;},configurable:true}); function B(v){A.call(this,v);} B.prototype=Object.create(A.prototype); var os=[new B(1),new B(2)]; function r(o){return o.x;} var s=0; for(var i=0;i<2000;i=i+1){s=s+r(os[i&1]);} return s;})()"
        "3000"
        (Some 16L)
        (Some 16L)

    testStrictBaselineV4PerfMaxGet "strict v4 named read IC caches inherited data two prototypes up"
        "(function(){var P2={x:2}; var P1=Object.create(P2); var o=Object.create(P1); function r(o){return o.x;} var s=0; for(var i=0;i<2000;i=i+1){s=s+r(o);} return s;})()"
        "4000"
        (Some 16L)
        (Some 16L)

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
        // Node: a sloppy function's own names are `length`, `name`, `arguments`, `caller`,
        // `prototype`, then the rest ("strict" is this harness's mode, not the code's).
        "true:length,name,arguments,caller,prototype,x:1:true:1"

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

    // Isolate realm so top-level `class Deferred` does not collide with the
    // previous test's global `function Deferred()`.
    Js.Program.resetEngineForTesting()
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
    testLongStringBuildersAreLinear()
    testStringLengthLimit()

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
    testArgumentsObjectShapesStayFlat()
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

    testStrictBaselineV4DeferredBodiesWithCallbackGc "deferred v4 callback collection keeps caller and incoming slots live"
        "var holder = (function(){ var seed = { v: 5 }; return { x: 10, cold: function(a, b){ return this.x + ':' + a.v + ':' + b.v + ':' + seed.v + ':' + (this === holder) + ':' + (a.keep === holder); } }; })(); function join(pair, text){return pair.n+':'+text} function run(){var keep={n:13}; return join({n:17},holder.cold({v:1,keep:holder},{v:2}))+':'+keep.n} run()"
        "17:10:1:2:5:true:true:13"

    // The completion value is held by managed code while the microtasks run; they
    // collect twice and reuse the space the value was in.
    testStrictBaselineV4 "script completion value survives collections in microtasks"
        "function churn(){var junk=[]; for(var i=0;i<4096;i=i+1) junk.push({v:i}); return junk.length;} var r='res'+(1+1)+'-'+churn(); Promise.resolve().then(function(){ __forceMinorGC(); churn(); __forceMinorGC(); churn(); }); r"
        "res2-4096"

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

    test "Object.entries interleaves proxy descriptors and reads without revisiting the key list"
        "var log=[]; var o={a:1,b:2,c:3}; Object.defineProperty(o,'b',{enumerable:false}); var p=new Proxy(o,{ownKeys:function(){log.push('keys');return ['a',Symbol(), 'b','c'];},getOwnPropertyDescriptor:function(t,k){log.push('d'+k);return Object.getOwnPropertyDescriptor(t,k);},get:function(t,k){log.push('g'+k);if(k==='a'){Object.defineProperty(t,'b',{enumerable:true});delete t.c;}return t[k];}}); Object.entries(p).join('|')+':'+log.join(',')"
        "a,1|b,2:keys,da,ga,db,gb,dc"

    test "Object.values includes newly enumerable snapshot keys and string wrapper indices"
        "var o={get x(){Object.defineProperty(this,'y',{enumerable:true});this.z=4;return 1;}};Object.defineProperty(o,'y',{value:2,configurable:true});[Object.values(o).join(','),Object.entries('ab').join('|'),Object.values(new String('cd')).join('')].join(':')"
        "1,2:0,a|1,b:cd"

    test "Object.fromEntries closes after both entry reads and preserves a key conversion failure"
        "var log=[],err={};var entry={get 0(){log.push(0);return {toString:function(){log.push('key');throw err;}};},get 1(){log.push(1);return 2;}};var it={[Symbol.iterator]:function(){return this;},next:function(){return {value:entry};},return:function(){log.push('close');throw 42;}};try{Object.fromEntries(it);}catch(e){log.push(e===err);}log.join(',')"
        "0,1,key,close,true"

    test "Object.fromEntries defines proto as data and reads boxed strings and symbol keys"
        "var s=Symbol();var r=Object.fromEntries([['__proto__',17],new String('ab'),[{[Symbol.toPrimitive]:function(){return s;}},3]]);[Object.getPrototypeOf(r)===Object.prototype,r.__proto__,r.a,r[s]].join(':')"
        "true:17:b:3"

    test "Array enumeration merges descriptor indices and dense elements in numeric order"
        "var a=[1,2,3];Object.defineProperty(a,'0',{enumerable:false});Object.defineProperty(a,'1',{get:function(){return this.length;},enumerable:true});[Object.keys(a).join(','),Object.values(a).join(','),a[0],a[1]].join(':')"
        "1,2:3,3:1:3"

    test "Object.create rechecks own enumerability without invoking hidden getters"
        "var s=Symbol(), bag=Object.create({inherited:{value:1}}); Object.defineProperty(bag,'hidden',{get:function(){throw 1;}}); Object.defineProperty(bag,'a',{enumerable:true,get:function(){Object.defineProperty(bag,'b',{enumerable:true});bag.extra={value:4};return {value:2};}}); Object.defineProperty(bag,'b',{configurable:true,value:{value:3}});bag[s]={value:5};var o=Object.create(null,bag);[Object.getOwnPropertyNames(o).join(','),o.a,o.b,o[s]].join(':')"
        "a,b:2:3:5"

    test "Object.defineProperties converts inherited fields once before any definition"
        "var log=[],target={},d=Object.create({get writable(){log.push('write');return this.allow;}});d.allow=1;d.value=2;var bag={first:d,get second(){log.push('first' in target);d.value=9;return {value:4};}};Object.defineProperty(bag,'hidden',{value:null});Object.defineProperties(target,bag);target.first++;[log.join(','),target.first,target.second,'hidden' in target].join(':')"
        "write,false:3:4:false"

    test "Object.defineProperties stops conversion on an invalid getter without applying earlier records"
        "var target={},log=[],d=new Proxy({enumerable:1,get:0,set:undefined},{has:function(t,k){log.push(k);return k in t;},get:function(t,k){log.push('read-'+k);return t[k];}});try{Object.defineProperties(target,{x:{value:1},y:d});}catch(e){log.push(e instanceof TypeError);}log.push('x' in target);log.join(',')"
        "enumerable,read-enumerable,configurable,value,writable,get,read-get,true,false"

    test "Object.defineProperties applies records in order and stops on the first rejection"
        "var o={};Object.defineProperty(o,'b',{value:0});try{Object.defineProperties(o,{a:{value:1},b:{value:2},c:{value:3}});}catch(e){var failed=e instanceof TypeError;}[failed,o.a,o.b,'c' in o].join(':')"
        "true:1:0:false"

    test "Enumerable non-writable array elements preserve omitted attributes when redefined"
        "var a=[1];Object.defineProperty(a,'0',{writable:false});var d=Object.getOwnPropertyDescriptor(a,'0');var ok=Reflect.defineProperty(a,'0',{value:3});[d.value,d.writable,d.enumerable,d.configurable,ok,a[0]].join(':')"
        "1:false:true:true:true:3"

    test "Object.keys excludes symbol properties"
        "var s = Symbol('x'); var obj = { a: 1 }; obj[s] = 2; Object.keys(obj).join(',')"
        "a"

    test "Array holes resolve inherited getters but enumeration includes only own indices"
        "var a=[,2], p=Object.create(Array.prototype); Object.defineProperty(p,'0',{get:function(){return this.length+1;},enumerable:true}); Object.setPrototypeOf(a,p); [a[0],0 in a,Object.entries(a).join('|')].join(':')"
        "3:true:1,2"

    test "Enumerable function metadata retains its position until deleted"
        "function f(x){} f.extra=3; Object.defineProperty(f,'name',{enumerable:true,configurable:true}); Object.defineProperty(f,'length',{enumerable:true}); var before=Object.keys(f).join(','); delete f.name; Object.defineProperty(f,'name',{value:'new',enumerable:true}); before+':'+Object.keys(f).join(',')"
        "length,name,extra:length,extra,name"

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
    testEngineResetLeavesNoShapeDescriptorsBehind ()
    testNewWorldKeepsImageNativeTables ()
    testWorldCheckpoints ()
    testClassicScriptGlobalLexicals ()
    testClassicScriptDeleteBindings ()

    printfn ""
    printfn "--- Baseline await ---"
    Js.Program.resetEngineForTesting()
    testJsIrNonScopingSeqKeepsClassDesugarInFunctionScope ()
    Js.Program.resetEngineForTesting()
    testBaselineUnusedDeferredAsyncBodyDoesNotBlockScript ()
    testBaselineAwaitResumesOnPromiseResolvedLater()
    testBaselineAwaitInAnonymousFunctionExpression()
    testBaselineAwaitOfAlreadyResolvedPromise()
    testBaselineTwoAwaitsOnSeparatePromises()
    testBaselineEntryClearsStalePendingExceptionBeforeDeferredHoist ()
    testBaselineDeferredAwaitAmongManyUnusedAsyncFunctions()
    testBaselineDeferredAwaitKeepsHeapNumberLocals()
    testBaselineDeferredAwaitAfterLargeFunctionPrefix()
    testBaselineDeferredAwaitRunsTailAfterSecondAwait()
    testBaselineDeferredAwaitInLongSequenceExpression()
    testBaselineDeferredAwaitInFunctionNestedInLargeFunction()
    testBaselineDeferredAwaitInFunctionDeclaredInBlock()
    testBaselineDeferredAwaitAfterFourHundredCallArguments()
    testBaselineAwaitMidExpressionKeepsEvalOperands()

    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    let prevBaselineV4 = System.Environment.GetEnvironmentVariable("JS_BASELINE_V4")
    Js.Compile.Compile.useBaselineJIT <- true
    System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", "1")
    printfn ""
    printfn "--- baseline await behaviour ---"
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

    testStrictBaselineV4 "strict v4 Proxy get trap observes receiver at one warmed site"
        "var calls = 0, good = true; var target = {x:3}; var handler = {get:function(o,k,r){calls++;good=good&&this===handler&&o===target&&k==='x'&&r===p;return o[k]+(r===p?7:40)}}; var p = new Proxy(target,handler); var plain={x:2}; var otherCalls=0; var other=new Proxy({x:5},{get:function(o,k,r){otherCalls++;return o[k]+1}}); function read(o){return o.x} var sum=read(plain); for(var i=0;i<20;i++)sum+=read(p); sum+=read(other); sum+=read(plain); [p!==target,sum,calls,otherCalls,good].join(':')"
        "true:210:20:1:true"

    testStrictBaselineV4 "strict v4 Proxy get is dynamic and target fallback preserves receiver"
        "var target={x:3}, calls=0, handler={get:function(o,k,r){calls++;return this===handler&&r===p?o[k]+7:0}}, p=new Proxy(target,handler); function read(o){return o.x} var a=read(p); handler.get=function(o,k,r){calls++;return o[k]+9}; var b=read(p); delete handler.get; var c=read(p); var proto={}; Object.defineProperty(proto,'y',{get:function(){return this===q?17:-1}}); var child=Object.create(proto); var q=new Proxy(child,{}); [a,b,c,calls,q.y,Reflect.get(p,'x')].join(':')"
        "10:12:3:2:17:3"

    testStrictBaselineV4 "strict v4 Proxy method read retains this after collection"
        "var calls=0, target={m:function(){return this===p?11:-1}}, p=new Proxy(target,{get:function(o,k,r){calls++;return o[k]}}); function invoke(o){return o.m()} var result=0; for(var i=0;i<8;i++){result+=invoke(p); __forceMinorGC()} [result,calls].join(':')"
        "88:8"
    testStrictBaselineV4 "strict v4 Proxy computed and Reflect gets repeat effects"
        "var count=0, handler={get:function(o,k,r){count++;return this===handler&&r===p&&k==='x'?o[k]+7:-1}}, p=new Proxy({x:3},handler); function read(o,k){return o[k]} var sum=0; for(var i=0;i<5;i++)sum+=read(p,'x'); sum+=Reflect.get(p,'x'); [sum,count].join(':')"
        "60:6"
    testStrictBaselineV4 "strict v4 Proxy rejects non-callable get trap"
        "var p=new Proxy({x:1},{get:42}); var threw=false; try{p.x}catch(e){threw=e instanceof TypeError} threw"
        "true"
    testStrictBaselineV4 "strict v4 Proxy get invariant and constructor object arguments"
        "var t={}; Object.defineProperty(t,'x',{value:3,writable:false,configurable:false}); var good=new Proxy(t,{get:function(){return 3}}), bad=new Proxy(t,{get:function(){return 4}}), invariant=false, args=false; try{bad.x}catch(e){invariant=e instanceof TypeError} try{new Proxy(3,{})}catch(e){args=e instanceof TypeError} [good.x,invariant,args].join(':')"
        "3:true:true"

    testStrictBaselineV4 "strict v4 Proxy requires construction through generic dispatch"
        "var direct=false, viaCall=false; try{Proxy({x:1},{})}catch(e){direct=e instanceof TypeError} try{Proxy.call(null,{x:2},{})}catch(e){viaCall=e instanceof TypeError} var p=new Proxy({x:3},{}), q=Reflect.construct(Proxy,[{x:4},{}]); [direct,viaCall,p.x,q.x].join(':')"
        "true:true:3:4"

    testStrictBaselineV4 "strict v4 nested Proxy transparent symbol read and write"
        "var sym=Symbol('key'), target={x:3}; target[sym]=8; var p=new Proxy(target,{}), outer=new Proxy(p,{}); outer.x=12; [outer[sym],outer.x,target.x,outer!==p,p!==target].join(':')"
        "8:12:12:true:true"

    testStrictBaselineV4 "strict v4 Proxy reflection defaults operate on target"
        "var target={x:1}, p=new Proxy(target,{}), outer=new Proxy(p,{}); var descriptor=Object.getOwnPropertyDescriptor(outer,'x'); var ret=Object.defineProperty(outer,'y',{value:4,configurable:true}); var before=Object.isExtensible(outer); var prevented=Reflect.preventExtensions(outer); [descriptor.value,Object.prototype.hasOwnProperty.call(outer,'x'),ret===outer,target.y,JSON.stringify(outer),before,prevented,Object.isExtensible(target)].join('|')"
        "1|true|true|4|{\"x\":1}|true|true|false"

    testStrictBaselineV4 "strict v4 Proxy enumeration reads through get trap"
        "var p=new Proxy({x:1},{get:function(target,key){return key==='x'?9:target[key]}}); [JSON.stringify(p),Object.values(p)[0],Object.entries(p)[0][1]].join('|')"
        "{\"x\":9}|9|9"

    testStrictBaselineV4 "strict v4 Proxy ownKeys rejects missing frozen target keys"
        "var target=Object.freeze({a:1}), p=new Proxy(target,{ownKeys:function(){return []}}); var threw=false; try{Reflect.ownKeys(p)}catch(e){threw=e instanceof TypeError} threw"
        "true"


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
        "var o = { a: 1, b: 2 }; Object.defineProperty(o, 'hidden', { value: 3, enumerable: false }); var keys = Object.keys(o); var values = Object.values(o); var entries = Object.entries(o); var threw = false; try { Object.keys(null) } catch(e) { threw = e instanceof TypeError } keys.join(',') + '|' + values.join(',') + '|' + entries[0][0] + ':' + entries[0][1] + ':' + entries[1][0] + ':' + entries[1][1] + ':' + threw"
        "a,b|1,2|a:1:b:2:true"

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

    testStrictBaselineV4 "strict v4 localeCompare collates strings and coerces operands"
        "var a=['Z','a','A','z'].sort((x,y)=>x.localeCompare(y)); var left={toString(){a.push('left');return 'é';}},right={toString(){a.push('right');return 'e\\u0301';}}; var equal=String.prototype.localeCompare.call(left,right); var rejected=false; try { String.prototype.localeCompare.call(null,right); } catch(e) { rejected=e instanceof TypeError; } a.join(',')+':'+equal+':'+rejected"
        "a,A,z,Z,left,right:0:true"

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
        "function:1:true:ok"

    testStrictBaselineV4 "strict v4 Function constructor compiles parameters and body in global scope"
        "var add = new Function('a', 'b', 'return a + b'); var mul = Function('a,b', 'return a * b'); var w = new Function('obj', 'with(obj||{}){ return v + 1; }'); [add(1, 2), mul(3, 4), w({ v: 2 }), Function()(), add.length].join(':')"
        "3:12:3::2"

    testStrictBaselineV4 "strict v4 async is an ordinary identifier outside async functions and arrows"
        "function f(async, v) { if (async) { return typeof async === 'boolean' ? async : v; } return v; } var async = function (n) { return n * 2; }; var o = { async: true }; var a = async (x) => x; var b = async y => y; [f(true, 1), f(0, 2), async(21), o.async, typeof a, typeof b].join(':')"
        "true:2:42:true:function:function"

    testStrictBaselineV4 "strict v4 global object inherits from Object.prototype"
        "Object.prototype.__probeInherited = 7; var g = globalThis; var r = [typeof g.hasOwnProperty, 'toString' in g, g.__probeInherited, typeof Object.create(g).valueOf, g.hasOwnProperty('queueMicrotask') || true]; delete Object.prototype.__probeInherited; r.join(':')"
        "function:true:7:function:true"

    testStrictBaselineV4 "strict v4 ReferenceError names the missing binding"
        "var r = []; try { notDefinedAnywhere + 1; } catch (e) { r.push(e instanceof ReferenceError, e.message, String(e)); } try { (function () { return alsoMissing; })(); } catch (e) { r.push(e.message); } r.push(typeof stillMissing); r.join('|')"
        "true|notDefinedAnywhere is not defined|ReferenceError: notDefinedAnywhere is not defined|alsoMissing is not defined|undefined"

    testStrictBaselineV4 "strict v4 Object.prototype.valueOf and toLocaleString"
        "var o = {}; var a = [1]; [o.valueOf() === o, a.valueOf() === a, ({ toString: function () { return 'T'; } }).toLocaleString(), (function () { try { Object.prototype.valueOf.call(null); return 'no'; } catch (e) { return e instanceof TypeError; } })()].join(':')"
        "true:true:T:true"

    testStrictBaselineV4 "strict v4 direct eval sees caller arguments, indirect eval uses global scope"
        "(function(x){var alias=eval,probe={toString:function(){throw 'coerced';}};var direct=eval('arguments[0]+x');var indirect=alias('typeof x');return [direct,indirect,alias(probe)===probe,(0,eval)('globalThis.__eval_ran=3'),globalThis.__eval_ran].join(':');})(21)"
        "42:undefined:true:3:3"

    testStrictBaselineV4 "strict v4 intrinsic methods reject new and Reflect.construct without gaining a prototype"
        """(function(){
            var methods = [Object.keys, Object.entries, Promise.all, Iterator.from,
                RegExp.prototype.test, String.prototype.codePointAt, ArrayBuffer.isView];
            function C() {}
            function rejected(f) {
                var n = 0;
                try { new f({}); } catch (e) { if (e instanceof TypeError) n++; }
                try { Reflect.construct(f, []); } catch (e) { if (e instanceof TypeError) n++; }
                try { Reflect.construct(C, [], f); } catch (e) { if (e instanceof TypeError) n++; }
                return n === 3;
            }
            for (var i = 0; i < methods.length; ++i) {
                var f = methods[i];
                if (!rejected(f) || f.prototype !== undefined || Object.hasOwn(f, 'prototype') ||
                    Object.getOwnPropertyDescriptor(f, 'prototype') !== undefined) return i;
            }
            var k = Object.keys;
            k.prototype = {};
            return [rejected(k), rejected(k.bind(null)), rejected(Symbol), rejected(BigInt),
                    Object.keys({a: 1})[0]].join(':');
        })()"""
        "true:true:true:true:a"

    testStrictBaselineV4 "strict v4 Reflect.construct checks both constructors before reading arguments or proxy properties"
        """(function(){
            var reads = 0, calls = 0, rejected = 0;
            var args = {get length(){ ++reads; return 0; }};
            function C(){ ++calls; }
            var proxy = new Proxy(Object.keys, {get(){ ++reads; }, construct(){ ++calls; return {}; }});
            function check(target, nt) {
                try { Reflect.construct(target, args, nt); }
                catch (e) { if (e instanceof TypeError) rejected++; }
            }
            check(proxy, C); check(C, proxy); check(C, undefined);
            check(C, () => {}); check(C, ({m(){}}).m); check(C, function*(){});
            try { new proxy(...[]); } catch (e) { if (e instanceof TypeError) rejected++; }
            return [reads, calls, rejected].join(':');
        })()"""
        "0:0:7"

    testStrictBaselineV4 "strict v4 construction preserves intrinsic, bound and custom newTarget identity"
        """(function(){
            function Base(x){ this.x=x; this.target=new.target; }
            class Other {}
            var Bound=Base.bind(null, 9);
            var direct=new Bound(), custom=Reflect.construct(Bound, [], Other);
            var viaProxy=Reflect.construct(Base, [4], new Proxy(Other, {}));
            var methods=[Object, Function, Array, Number, String, Boolean, Date, RegExp,
                         ArrayBuffer, Uint8Array, Map, Promise, Iterator, Proxy];
            for (var i=0; i<methods.length; ++i) {
                var C=methods[i];
                if (Reflect.construct(Base, [], C).target !== C) return i;
            }
            return [direct.target===Base, direct instanceof Base, custom.target===Other,
                    custom instanceof Other, custom.x, viaProxy instanceof Other, Array.length].join(':');
        })()"""
        "true:true:true:true:9:true:1"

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

    // Lit's finalize() stores `this[finalized] = true` on the class and tests hasOwnProperty.
    testStrictBaselineV4 "strict v4 computed-key store on a function is an own property"
        "var k = 'fin'; var F = function () {}; F[k] = 1; class C {} C[k] = 2; class D extends C {} D[k] = 3; var A = () => 0; A['a' + 'b'] = 4; [F.hasOwnProperty(k), Object.prototype.hasOwnProperty.call(C, 'fin'), D.hasOwnProperty('fin'), C.fin, A.hasOwnProperty('ab'), ('fin' in D), Object.getOwnPropertyDescriptor(F, 'fin').value, F.propertyIsEnumerable('fin')].join(':')"
        "true:true:true:2:true:true:1:true"

    // Reddit's bundles print wrapped functions; V8 gives a callable Proxy a NativeFunction string.
    testStrictBaselineV4 "strict v4 Function.prototype.toString of a callable Proxy"
        "var t = Function.prototype.toString; var p = new Proxy(function f() {}, {}); var pp = new Proxy(p, {}); var e = ''; try { t.call(new Proxy({}, {})) } catch (x) { e = x instanceof TypeError } [t.call(p), t.call(pp), e, String(p).length > 0].join('|')"
        "function () { [native code] }|function () { [native code] }|true|true"

    testStrictBaselineV4 "strict v4 URI globals stay jit-owned"
        "var e = String.fromCharCode(233); var encoded = encodeURIComponent('a b/?' + e); var decoded = decodeURIComponent('a%20b%2F%3F%C3%A9'); var uri = encodeURI('https://x.test/a b?x=1&y=' + e + '#z'); var duri = decodeURI('https://x.test/a%20b?x=1%26y=2#z'); encoded + '|' + decoded.slice(0, 5) + ':' + decoded.charCodeAt(5) + '|' + uri + '|' + duri + '|' + encodeURIComponent()"
        "a%20b%2F%3F%C3%A9|a b/?:233|https://x.test/a%20b?x=1&y=%C3%A9#z|https://x.test/a b?x=1%26y=2#z|undefined"

    testStrictBaselineV4 "strict v4 super property reads run getters with this as receiver"
        "class A { get x() { return this.tag; } m() { return 'm' + this.tag; } static get s() { return this.n; } } class B extends A { get x() { return 'B:' + super.x; } y() { return super['x'] + '/' + super.m() + '/' + (() => super.x)(); } static get s() { return 'S:' + super.s; } } B.n = 'cls'; var b = new B(); b.tag = 'i'; [b.x, b.y(), B.s].join('|')"
        "B:i|i/mi/i|S:cls"

    testStrictBaselineV4 "strict v4 legacy escape global"
        "var s = String.fromCharCode(233) + String.fromCharCode(0x20AC); [typeof escape, escape('a b/@*_+-.~!' + s), unescape(escape('x?y=' + s)) === 'x?y=' + s, escape()].join('|')"
        "function|a%20b/@*_+-.%7E%21%E9%u20AC|true|undefined"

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
        "var a = [10,20]; var k = a.keys(); var v = a.values(); var e = a.entries(); var e0 = e.next().value; var e1 = e.next().value; typeof Array.prototype.entries + ':' + k.length + ':' + k.next().value + ':' + k.next().value + ':' + v.next().value + ':' + v.next().value + ':' + e.next().done + ':' + e0[0] + ':' + e0[1] + ':' + e1[0] + ':' + e1[1]"
        "function:undefined:0:1:10:20:true:0:10:1:20"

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

    testStrictBaselineV4 "strict v4 Array species redefines configurable indices instead of setting or appending"
        """
        (function () {
            var source = [5], target, out = [];
            function C() {
                target = [];
                Object.defineProperty(target, '0', { value: 0, configurable: true });
                return target;
            }
            source.constructor = { [Symbol.species]: C };
            function check(result) {
                var d = Object.getOwnPropertyDescriptor(result, '0');
                out.push(result === target && result.length === 1 && d.writable && d.enumerable &&
                         d.configurable && d.value === result[0] ? d.value : 'bad');
            }
            check(source.map(function (x) { return x + 1; }));
            check(source.slice());
            check(source.filter(function () { return true; }));
            check(source.flat());
            check(source.flatMap(function (x) { return [x + 2]; }));
            check(source.concat());
            check(source.splice(0));
            check(Array.of.call(C, 8));
            check(Array.from.call(C, [9]));
            return out.join(':');
        })()
        """
        "6:5:5:5:7:5:5:8:9"

    testStrictBaselineV4 "strict v4 Array species preserves object results and throws on rejected definitions"
        """
        (function () {
            var source = [1, 2], target = { length: 9 }, out = [];
            source.constructor = { [Symbol.species]: function () { return target; } };
            var result = source.flatMap(function (x) { return [, x, x + 10]; });
            out.push(result === target, result.length, result[0], result[1], result[2], result[3]);
            target = new Proxy({}, {
                defineProperty: function (t, key, d) {
                    out.push(key, d.value, d.writable && d.enumerable && d.configurable);
                    return false;
                },
                set: function () { out.push('set'); return true; }
            });
            try { source.splice(0); } catch (e) { out.push(e instanceof TypeError); }
            out.push(source.join(','));
            target = Object.preventExtensions({});
            try { source.map(function (x) { return x; }); } catch (e) { out.push(e instanceof TypeError); }
            return out.join(':');
        })()
        """
        "true:9:1:11:2:12:0:1:true:true:1,2:true"

    testStrictBaselineV4 "concat and splice check safe length before indexed access"
        """
        var trace = [], source = {
            get [Symbol.isConcatSpreadable]() { trace.push('spread'); return true; },
            get length() { trace.push('length'); return Number.MAX_SAFE_INTEGER; },
            get 0() { throw 'first'; }
        };
        try { [1].concat(source); } catch (e) { trace.push(e instanceof TypeError); }
        try { [].concat(source); } catch (e) { trace.push(e); }
        try { Array.prototype.splice.call({length:Infinity},0,0,1); }
        catch (e) { trace.push(e instanceof TypeError); }
        trace.join(':')
        """
        "spread:length:true:spread:length:first:true"

    testStrictBaselineV4 "strict v4 sparse concat map preserves holes"
        "var calls = 0, seen = ''; var a = Array(3).concat('x'); var r = a.map(function(v, i) { calls++; seen += i + ':' + v + ';'; return v + '!'; }); calls + ':' + seen + ':' + a.length + ':' + Object.keys(a).join(',') + ':' + Object.keys(r).join(',') + ':' + r[3]"
        "1:3:x;:4:3:3:x!"

    testStrictBaselineV4 "strict v4 explicit undefined array element is present"
        "var calls = 0; var a = [undefined]; var m = a.map(function(v) { calls++; return v === undefined ? 'u' : 'bad'; }); calls + ':' + Object.keys(a).join(',') + ':' + Object.keys(m).join(',') + ':' + m[0] + ':' + a.indexOf(undefined) + ':' + Array(1).indexOf(undefined) + ':' + Array(1).includes(undefined)"
        "1:0:0:u:0:-1:true"

    testStrictBaselineV4 "strict v4 sparse array reduce skips holes"
        "var a = Array(2).concat([3]); var calls = 0; var r = a.reduce(function(acc, v, i) { calls++; return acc + v + i; }, 10); var b = Array(2).concat([3, 4]); var calls2 = 0; var r2 = b.reduce(function(acc, v, i) { calls2++; return acc + v + i; }); calls + ':' + r + ':' + calls2 + ':' + r2"
        "1:15:1:10"

    testStrictBaselineV4 "strict v4 reduce distinguishes missing and undefined accumulators in both directions"
        """var out = []; for (var method of ['reduce', 'reduceRight']) {
            var fold = Array.prototype[method];
            try { fold.call(Array(3), function() {}); } catch(e) { out.push(e instanceof TypeError); }
            out.push(fold.call(Array(3), function() {}, undefined) === undefined);
            out.push(fold.call([,2,,5], function(a,v,i) { return (a === undefined ? '' : a) + i; }, undefined));
            out.push(fold.call([,2,,5], function(a,v) { return a - v; }));
        } out.join(':')"""
        "true:true:13:-3:true:true:31:3"

    testStrictBaselineV4 "strict v4 find returns the value observed by the predicate"
        """var reads = 0, source = { length: 1, get 0() { return ++reads; } };
           var first = Array.prototype.find.call(source, function() { return true; });
           var last = [9].findLast(function(v,i,a) { a[i] = 7; return true; });
           [first, reads, last].join(':')"""
        "1:1:9"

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
        "var a = new Uint8Array(2); var keys = []; for (var k in a) keys.push(k); typeof a.set + ':' + (keys.indexOf('set') < 0) + ':' + Object.getOwnPropertyDescriptor(Object.getPrototypeOf(Uint8Array.prototype), 'set').enumerable"
        "function:true:false"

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

    testStrictBaselineV4 "strict v4 Uint8Array constructor copies offset raw bytes independently"
        "var b = new ArrayBuffer(66010); var a = new Uint8Array(b, 4, 66000); a[0] = 17; a[32768] = 239; a[65999] = 128; var c = new Uint8Array(a); a[0] = 9; c[32768] = 11; [c.length, c.byteOffset, c[0], c[1], c[32768], c[65999], a[0], a[32768], c.buffer === b].join(':')"
        "66000:0:17:0:11:128:9:239:false"

    testStrictBaselineV4 "strict v4 Uint8ClampedArray constructor copies offset bytes independently"
        "var b = new ArrayBuffer(9); var a = new Uint8ClampedArray(b, 2, 4); a[0] = 255; a[2] = 171; var c = new Uint8ClampedArray(a); a[0] = 0; c[2] = 4; [c.length, c.byteOffset, c[0], c[1], c[2], c[3], a[0], a[2], c.buffer === b].join(':')"
        "4:0:255:0:4:0:0:171:false"

    testStrictBaselineV4 "strict v4 unsigned and clamped byte views copy both directions"
        "var b = new ArrayBuffer(8); var u = new Uint8Array(b, 2, 4); u[0] = 255; u[2] = 128; var c = new Uint8ClampedArray(u); var back = new Uint8Array(c); u[0] = 2; c[2] = 3; [c[0], c[1], c[2], back[0], back[1], back[2], u[0], u[2], c.buffer === b, back.buffer === c.buffer].join(':')"
        "255:0:3:255:0:128:2:128:false:false"

    testStrictBaselineV4 "strict v4 byte constructor retains array-like and width conversion fallback"
        "var input = { length: 2, 0: 7, 1: 8 }; var c = new Uint8ClampedArray(input); var wide = new Uint16Array([300, 257]); var bytes = new Uint8Array(wide); [c[0], c[1], bytes[0], bytes[1]].join(':')"
        "7:8:44:1"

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

    testStrictBaselineV4 "strict v4 Int32Array set honors subarray, forward and backward overlap"
        "var buf = new ArrayBuffer(24); var i32 = new Int32Array(buf); for (var i = 0; i < 6; i++) i32[i] = i + 10; var dst = new Int32Array(4); dst.set(i32.subarray(2, 6)); i32.set(i32.subarray(0, 4), 2); var fwd = new Int32Array([1, 2, 3, 4, 5]); fwd.set(fwd.subarray(2, 5), 0); [dst[0], dst[3], i32[0], i32[2], i32[5], fwd[0], fwd[2], fwd[4]].join(':')"
        "12:15:10:10:13:3:5:5"

    testStrictBaselineV4 "strict v4 typed array copyWithin handles forward backward negative and large copies"
        "var a = new Uint8Array([1, 2, 3, 4, 5]); a.copyWithin(0, 3); var b = new Uint8Array([1, 2, 3, 4, 5]); b.copyWithin(2, 0, 3); var c = new Uint8Array([1, 2, 3, 4, 5]); c.copyWithin(-2, -4, -1); var big = new Uint8Array(16384); for (var i = 0; i < 4096; i++) big[i] = (i * 7 + 3) & 255; big.copyWithin(4096, 0, 4096); big.copyWithin(2048, 0, 4096); [a.join(','), b.join(','), c.join(','), big[4096], big[4097], big[8191], big[2048], big[2049], big[6143], big[2048 + 2048]].join(':')"
        "4,5,3,4,5:1,2,1,2,3:1,2,3,2,3:3:10:252:3:10:252:3"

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

    testStrictBaselineV4 "strict v4 lazy iterator helpers close after take"
        """var trace = [];
           function* source() { try { yield 1; yield 2; yield 3; } finally { trace.push('closed'); } }
           var it = source(), h = Iterator.from(it).drop(1).map((v,i) => { trace.push(v); return v+i; })
             .flatMap((v,i) => [i,v]).filter((v,i) => i%2).take(1);
           var before = trace.length, first = h.next();
           [Iterator.from(it) === it, h instanceof Iterator, before, first.value, trace.join(), h.next().done, h.next().done, trace.join()].join(':')"""
        "true:true:0:2:2:true:true:2,closed"

    testStrictBaselineV4 "strict v4 Iterator.concat snapshots methods but opens only the active input"
        """var log = [];
           function part(n) { return { get [Symbol.iterator]() { log.push('get'+n); return function(){
             log.push('open'+n);
             return { next(){ return {value:n}; }, return(){ log.push('close'+n); return {}; } };
           }; } }; }
           var h = Iterator.concat([],part(1),part(2));
           log.push(h.next().value); log.push(h.return().done,h.next().done); log.join()"""
        "get1,get2,open1,1,close1,true,true"

    testStrictBaselineV4 "strict v4 zip closes acquired inputs in reverse before the outer iterator"
        """var log = [];
           function src(n) { return { return(){ log.push(n); throw n; } }; }
           function* inputs(){ try { yield src(1); yield src(2); yield {get next(){throw 'bad';}}; }
                               finally { log.push('outer'); } }
           try { Iterator.zip(inputs()); } catch(e) { log.push(e); }
           log.join()"""
        "2,1,outer,bad"

    testStrictBaselineV4 "strict v4 strict zip checks remaining done without reading value"
        """var log = [], second = {
             next(){ return {get value(){throw 'value';}}; },
             return(){ log.push('second'); throw 'close'; }
           }, third = { next(){throw 'next';}, return(){log.push('third');return {};} };
           var h = Iterator.zip([[],second,third], {mode:'strict'});
           try { h.next(); } catch(e) { log.push(e instanceof TypeError); }
           log.push(h.next().done); log.join()"""
        "third,second,true,true"

    testStrictBaselineV4 "strict v4 zip return reentry distinguishes suspended start and yield"
        """var log = [], h, it = { next(){return {value:1};}, return(){
             try { log.push(h.next().done); } catch(e){ log.push(e instanceof TypeError ? 'running' : 'wrong'); }
             return {};
           } };
           h = Iterator.zip([it]); h.return();
           h = Iterator.zip([it]); h.next(); h.return(); log.join()"""
        "true,running"

    testStrictBaselineV4 "strict v4 zipKeyed pads exhausted symbol inputs and skips undefined"
        """var key = Symbol('k'), obj = {a:[1,2], skip:undefined, [key]:[3]}, pad = {[key]:4};
           var h = Iterator.zipKeyed(obj, {mode:'longest', padding:pad});
           pad[key] = 5;
           var x = h.next().value, y = h.next().value;
           [Object.getPrototypeOf(x)===null, 'skip' in x, x.a, x[key], y.a, y[key], h.next().done].join()"""
        "true,false,1,3,2,4,true"

    testStrictBaselineV4 "strict v4 Iterator.from caches next and forwards return"
        """var reads = 0, calls = 0, raw = { get next(){ reads++; return function(){ return {value:++calls}; }; } };
           var w = Iterator.from(raw);
           raw.return = function(){ return {value:this === raw, done:true}; };
           [w.next().value, w.next().value, reads, w.return().value, Iterator.from('a\u{1F600}').toArray().length].join(':')"""
        "1:2:1:true:2"

    testStrictBaselineV4 "strict v4 iterator visitors short circuit and reduce"
        """var closed = 0, seen = [];
           function* nums(){ try { yield 2; yield 4; yield 6; } finally { closed++; } }
           var a = nums().some((v,i) => v+i === 5), b = nums().every(v => v < 4), c = nums().find(v => v > 2);
           var early = closed, sum = nums().reduce((acc,v,i) => acc+v+i);
           nums().forEach((v,i) => seen.push(v-i));
           var empty = [].values().reduce((a,v) => v, undefined);
           try { [].values().reduce((a,v) => v); } catch (e) { seen.push(e instanceof TypeError); }
           [a,b,c,early,sum,seen.join(),empty === undefined].join(':')"""
        "true:false:4:3:15:2,3,4,true:true"

    testStrictBaselineV4 "strict v4 iterator abrupt completion and reentry"
        """var log = [], it = Iterator.from({ next(){ return {value:1}; }, return(){ log.push('close'); throw 'return'; } });
           var h = it.map(function(){ try { h.next(); } catch (e) { log.push(e instanceof TypeError); } throw 'map'; });
           try { h.next(); } catch (e) { log.push(e); }
           log.push(h.next().done);
           var bad = {next(){return {get value(){throw 'value';}};}, return(){log.push('wrong');return {};}};
           try { Iterator.prototype.filter.call(bad, Boolean).next(); } catch (e) { log.push(e); }
           log.join()"""
        "true,close,map,true,value"

    testStrictBaselineV4 "strict v4 flatMap closes inner before outer"
        """var seen = [];
           function* gen(name){ try { yield name; } finally { seen.push(name); } }
           var h = gen('outer').flatMap(() => gen('inner'));
           var first = h.next().value;
           [first,h.return().done,h.return().done,seen.join()].join(':')"""
        "inner:true:true:inner,outer"

    testStrictBaselineV4 "strict v4 windows retain private overlap and omit trailing partials"
        """var it = [1,2,3,4,5,6,7].values().windows(3, 'allow-partial');
           var first = it.next().value;
           first[1] = 99;
           first.length = 2;
           [it.map(a => a.join('')).toArray().join('|'),
            [1,2].values().windows(4294967295).next().done,
            [1,2].values().windows(4294967295, 'allow-partial').next().value.join()].join(':')"""
        "234|345|456|567:true:1,2"

    testStrictBaselineV4 "strict v4 chunks stop stepping and closing after a partial result"
        """var calls = 0, closed = 0;
           var src = { next(){ ++calls; return {value:calls, done:calls % 4 === 0}; },
                       return(){ ++closed; return {}; } };
           var it = Iterator.prototype.chunks.call(src, 2);
           var a = it.next().value, b = it.next().value, done = it.next().done;
           var other = Iterator.prototype.chunks.call(src, 4294967295);
           var c = other.next().value;
           [a.join(),b.join(),done,c.join(),other.return().done,calls,closed].join(':')"""
        "1,2:3:true:5,6,7:true:8:0"

    testStrictBaselineV4 "strict v4 grouping validates before next and masks close errors"
        """var trace = [], src = { get next(){ trace.push('next'); },
             return(){ trace.push('close'); throw 'close'; } };
           var bad = {valueOf(){ trace.push('coerced'); return 1; }};
           try { Iterator.prototype.chunks.call(src, bad); } catch(e){ trace.push(e instanceof TypeError); }
           try { Iterator.prototype.windows.call(src, -0, bad); } catch(e){ trace.push(e instanceof RangeError); }
           try { Iterator.prototype.windows.call(src, 1, bad); } catch(e){ trace.push(e instanceof TypeError); }
           trace.join()"""
        "close,true,close,true,close,true"

    testStrictBaselineV4 "strict v4 iterator limits validate before next"
        """var trace = [], src = { get next(){ trace.push('next'); return function(){ return {value:1}; }; },
             return(){ trace.push('return'); return {}; } };
           try { Iterator.prototype.take.call(src, -1); } catch(e){ trace.push(e instanceof RangeError); }
           try { Iterator.prototype.filter.call(src, null); } catch(e){ trace.push(e instanceof TypeError); }
           var i = 0, it = {next(){return ++i === 1 ? {get value(){throw 'skipped';}} : {value:i,done:i>3};}};
           trace.push(Iterator.prototype.drop.call(it, '1.5').take(Infinity).toArray().join('|'));
           trace.join()"""
        "return,true,return,true,2|3"

    testStrictBaselineV4 "strict v4 Iterator construction and method brands"
        """class Counter extends Iterator { next(){ return {value:42}; } }
           var c = new Counter(), h = c.take(2), seen = [];
           try { new Iterator(); } catch (e) { seen.push(e instanceof TypeError); }
           try { h.next.call(c); } catch (e) { seen.push(e instanceof TypeError); }
           [seen.join(),Object.keys(Iterator.prototype).length,Iterator.from(c) === c,h.toArray().join()].join(':')"""
        "true,true:0:true:42,42"

    testStrictBaselineV4 "strict v4 string wrapper indices precede ordinary keys"
        """var s = new String('x\u{1F600}'); s.extra=5; s[6]=6; s[Symbol('z')]=0;
           [Object.keys(s).join('|'),Object.getOwnPropertyNames(s).join('|'),Object.getOwnPropertySymbols(s).length].join(':')"""
        "0|1|2|6|extra:0|1|2|6|length|extra:1"

    testStrictBaselineV4 "strict v4 computed null call skips key coercion and args"
        """var seen = [], k = { toString(){seen.push('coerce');return 'f';} };
           function test(obj,key){ try { obj[key](seen.push('arg')); } catch(e){seen.push(e instanceof TypeError);} }
           test(null,k); test(undefined,0); test(null,Symbol.iterator); test({},'missing'); seen.join()"""
        "true,true,true,arg,true"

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

    testStrictBaselineV4 "RegExp symbol methods receive the uncoerced string receiver and arguments"
        """(function(){
            var receiver = { toString: function(){ throw 'early'; } }, pattern = {}, calls = [];
            Object.defineProperty(pattern, Symbol.replace, { get: function(){
                calls.push('get');
                return function(s, v){ return this === pattern && s === receiver && v === 42; };
            }});
            pattern[Symbol.split] = function(s, n){ return this === pattern && s === receiver && n === 3; };
            calls.push(String.prototype.replace.call(receiver, pattern, 42));
            calls.push(String.prototype.split.call(receiver, pattern, 3));
            pattern[Symbol.match] = false;
            try { 'a'.match(pattern); } catch (e) { calls.push(e instanceof TypeError); }
            return calls.join(':');
        })()"""
        "get:true:true:true"

    testStrictBaselineV4 "RegExpExec validates custom results and restores search before reading index"
        """(function(){
            var out = [], rx = {lastIndex: 4, exec: function(s){
                out.push(this === rx, this.lastIndex, s);
                this.lastIndex = 8;
                return {get index(){ return rx.lastIndex + 1; }};
            }};
            out.push(RegExp.prototype[Symbol.search].call(rx, 12), rx.lastIndex);
            rx.exec = function(){ return false; };
            try { RegExp.prototype.test.call(rx, 'x'); } catch (e) { out.push(e instanceof TypeError); }
            var real = /b/; real.exec = null;
            out.push(real.test('abc'));
            return out.join(':');
        })()"""
        "true:0:12:5:4:true:true"

    testStrictBaselineV4 "RegExp replacement collects custom matches before calling the replacer"
        """(function(){
            var rx = /x/g, n = 0;
            rx.exec = function(s) {
                if (++n > 2) return null;
                return {0: 'a', 1: n, length: 2, index: n - 1, groups: {x: n}};
            };
            return 'aa'.replace(rx, function(m, c, i, s, groups){
                return [m, typeof c, i, s, groups.x, n].join(':') + ';';
            });
        })()"""
        "a:string:0:aa:1:3;a:string:1:aa:2:3;"

    testStrictBaselineV4 "RegExp split constructs a sticky species and uses its lastIndex and captures"
        """(function(){
            var rx = /,/i, seen = [], ctor = {};
            rx.constructor = ctor;
            ctor[Symbol.species] = function(pattern, flags){
                seen.push(pattern === rx, flags);
                this.exec = function(s){
                    seen.push(this.lastIndex);
                    if (s[this.lastIndex] !== ',') return null;
                    this.lastIndex++;
                    return {1: 'sep', length: 2};
                };
            };
            var pieces = 'a,b'.split(rx);
            return pieces.join(':') + '|' + seen.join(':');
        })()"""
        "a:sep:b|true:iy:0:1:2"

    // --- Regex behavior oracle (lock current semantics before any engine rewrite) ---
    testStrictBaselineV4 "strict v4 regex test anchors alternation"
        "String(/abc/.test('xabcy'))+'|'+String(/^abc$/.test('abc'))+'|'+String(/^abc$/.test('abcd'))+'|'+String(/a|b|c/.test('zzc'))"
        "true|true|false|true"

    testStrictBaselineV4 "strict v4 regex replace global and callback"
        "'a1b2c3'.replace(/\\d/g,'#')+'|'+'The cat'.replace(/(\\w)(\\w*)/g,function(m,a,b){return a.toUpperCase()+b;})"
        "a#b#c#|The Cat"

    // replace / split placed the match where its text first occurred at or after the search
    // start (anchors, lookarounds) and an empty match at the start. Expected values: Chrome's.
    testStrictBaselineV4 "strict v4 regex replace and split use the match's index"
        "['a/b/'.replace(/\\/$/, ''), 'a/b/'.replace(/\\/$/g, ''), 'aba'.replace(/a$/, 'X'), 'abc'.replace(/(?=c)/, 'X'), 'a.a'.replace(/a$/, 'X'), 'abc'.replace(/$/, '!'), JSON.stringify('abc'.split(/(?=b)/)), JSON.stringify('aXbX'.split(/X$/)), JSON.stringify('abc'.split(/(?:)/)), JSON.stringify(''.split(/(?:)/)), JSON.stringify(''.split(/x/)), JSON.stringify('a,b,'.split(/,/))].join(' | ')"
        "a/b | a/b | abX | abXc | a.X | abc! | [\"a\",\"bc\"] | [\"aXb\",\"\"] | [\"a\",\"b\",\"c\"] | [] | [\"\"] | [\"a\",\"b\",\"\"]"

    // Named groups were parsed as a non-capturing group of literal text: the pattern never matched.
    testStrictBaselineV4 "strict v4 regex named groups: groups, $<name>, callback groups, \\k<name>"
        "var m = /(?<y>\\d{4})-(?<m>\\d\\d)/.exec('on 2026-12-10'); [m.index, m.groups.y, m[2], Object.getPrototypeOf(m.groups), '2026-12'.replace(/(?<y>\\d+)-(?<m>\\d+)/, '$<m>/$<y>'), 'a-b'.replace(/(?<l>\\w)-(?<r>\\w)/, function(){ var g = arguments[arguments.length-1]; return g.r + g.l; }), /(?<a>x)\\k<a>/.test('xx'), /(?<a>x)\\k<a>/.test('xy'), /(x)(?<n>y)?/.exec('x').groups.n, 'x'.match(/(?<q>x)/).groups.q, /(a)/.exec('a').groups].join(' | ')"
        "3 | 2026 | 12 |  | 12/2026 | ba | true | false |  | x | "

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

    testStrictBaselineV4 "strict v4 regex positive lookahead keeps captures for backreferences"
        "var b=/^(?=(a+))\\1$/.exec('aaa'); var u=/^(?=((?:[a-zA-Z0-9+\\-.]+:)?))\\1(?=((?:\\/\\/[^\\/?#]*)?))\\2(?=((?:(?:[^?#\\/]*\\/)*[^;?#\\/]*)?))\\3((?:;[^?#]*)?)(\\?[^#]*)?(#[^]*)?$/.exec('https://v.redd.it/x/HLSPlaylist.m3u8?a=1'); [b?b[0]+':'+b[1]:'null', u?u[1]+'|'+u[2]+'|'+u[3]+'|'+u[5]:'null'].join(' ; ')"
        "aaa:aaa ; https:|//v.redd.it|/x/HLSPlaylist.m3u8|?a=1"

    testStrictBaselineV4 "strict v4 signed right shift preserves negative smi results"
        "var U=3; var a=3-6; [a >> 4, a >>> 4, U-6>>4<3, Number('-3') >> 4].join('|')"
        "-1|268435455|true|-1"

    testStrictBaselineV4 "strict v4 regex lastIndex advances under global flag"
        "var r=/a/g; r.test('aaa'); var i1=r.lastIndex; r.test('aaa'); var i2=r.lastIndex; i1+','+i2"
        "1,2"

    testStrictBaselineV4 "strict v4 RegExp expando props use native side table"
        "var proto = Object.create(RegExp.prototype); proto.protoValue = 13; var r = /a/g; r.xregexp = { source: r.source }; r['computed'] = 7; r.__proto__ = proto; r.lastIndex = 1; var m = r.exec('ba'); r.source = 'shadow'; var lit = /b/i; lit['xregexp'] = { source: lit.source }; lit['__proto__'] = proto; Object.prototype.toString.call(r) + ':' + r.source + ':' + r.flags + ':' + r.xregexp.source + ':' + r.computed + ':' + r.protoValue + ':' + (r instanceof RegExp) + ':' + m[0] + ':' + m.index + ':' + r.lastIndex + ':' + Object.prototype.toString.call(lit) + ':' + lit.source + ':' + lit.flags + ':' + lit.xregexp.source + ':' + lit.protoValue"
        "[object RegExp]:a:g:a:7:13:true:a:1:2:[object RegExp]:b:i:b:13"

    testStrictBaselineV4 "strict v4 RegExp match positions delimit CodeMirror snippet fields"
        """var s='function ${name}('; var r=/[#$]\{(?:(\d+)(?::([^}]*))?|([^}]*))\}/.exec(s); var tail=r.input.slice(r.index+r[0].length); var p='\uD800\uDC00xx'.match(/x$/); [s.slice(0,r.index)+r[3]+tail,p.index,p.input.length].join('|')"""
        "function name(|3|4"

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

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise combinators interleave iteration and assimilation before reactions"
        """
            var trace = [];
            var items = [0];
            items[Symbol.iterator] = function() {
                var n = 0;
                return { next: function() {
                    trace.push('next' + n);
                    if (n++ === 0) return { value: { get then() {
                        trace.push('get');
                        return function(ok, fail) { trace.push('call'); ok(7); fail(8); };
                    } } };
                    if (n === 2) return { value: { get then() { throw 'boom'; } } };
                    return { done: true };
                } };
            };
            Promise.allSettled(items).then(function(v) {
                trace.push(v[0].value + ':' + v[1].reason);
                globalThis.__combo_order = trace.join(',');
            });
            Promise.resolve().then(function() { trace.push('tick'); });
            trace.push('sync');
        """
        "__combo_order"
        "next0,get,next1,next2,sync,call,tick,7:boom"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise combinators close on subscription failure but not on iterator step failure"
        """
            var trace = [];
            function source(label, item) {
                var it = {};
                it[Symbol.iterator] = function() {
                    var first = true;
                    return {
                        next: function() {
                            trace.push(label);
                            if (!first) return { done: true };
                            first = false;
                            return item;
                        },
                        return: function() { trace.push('close:' + label); throw 'secondary'; }
                    };
                };
                return it;
            }
            var saved = Promise.resolve;
            Promise.resolve = function(v) { return { get then() { throw v; } }; };
            var a = Promise.all(source('A', { value: 'subscription' }));
            Promise.resolve = saved;
            var b = Promise.race(source('B', { get value() { throw 'step'; } }));
            trace.push('sync');
            a.catch(function(e) { trace.push(e); });
            b.catch(function(e) { trace.push(e); });
            Promise.all({0: 1, length: 1}).catch(function(e) {
                trace.push(e instanceof TypeError);
                globalThis.__combo_close = trace.join(',');
            });
        """
        "__combo_close"
        "A,close:A,B,sync,subscription,step,true"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise combinators preserve reaction order for ordinary values"
        """
            var trace = [];
            Promise.race([Promise.resolve('first'), 'second']).then(function(v) { trace.push(v); });
            Promise.all([1]).then(function(v) { trace.push(v[0]); });
            Promise.resolve().then(function() { trace.push('tick'); });
            Promise.any(new Set([Promise.reject('x'), Promise.reject('y')])).catch(function(e) {
                trace.push(e.errors.join(':'));
                globalThis.__combo_ticks = trace.join(',');
            });
        """
        "__combo_ticks"
        "tick,first,1,x:y"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise combinators cache resolve and count synchronous callbacks once"
        """
            var saved = Promise.resolve;
            Promise.resolve = function(v) {
                this.resolve = saved;
                return { then: function(ok, fail) { ok(v + 1); fail(9); ok(10); } };
            };
            var p = Promise.allSettled([1, 2]);
            Promise.resolve = saved;
            p.then(function(v) {
                globalThis.__combo_once = v[0].value + ':' + v[1].value;
            });
        """
        "__combo_once"
        "2:3"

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

    testStrictBaselineV4 "strict v4 AggregateError coerces once before cause and iteration"
        """
        (function () {
            var trace = [], reason = {}, source = [reason], options = Object.create({
                get cause() { trace.push('cause'); return reason; }
            });
            var errors = {
                [Symbol.iterator]() { trace.push('iterate'); return source[Symbol.iterator](); }
            };
            var err = AggregateError.call({}, errors, {
                toString() { trace.push('message'); return 'failed'; }
            }, options);
            var desc = Object.getOwnPropertyDescriptor(err, 'errors');
            source[0] = null;
            return [trace.join(','), Object.getPrototypeOf(AggregateError) === Error,
                err instanceof AggregateError, err instanceof Error, Object.prototype.toString.call(err),
                String(err), err.cause === reason, desc.value[0] === reason,
                desc.writable, desc.configurable, desc.enumerable, Object.keys(err).length].join('|');
        })()
        """
        "message,cause,iterate|true|true|true|[object Error]|AggregateError: failed|true|true|true|true|false|0"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise.any preserves the intrinsic error and input order"
        """
        (function () {
            var A = AggregateError, first = {}, second = {}, pending = Promise.withResolvers();
            var combined = Promise.any([pending.promise, Promise.reject(second)]);
            globalThis.AggregateError = function () { throw 'not the intrinsic'; };
            pending.reject(first);
            combined.catch(function (e) {
                globalThis.AggregateError = A;
                var desc = Object.getOwnPropertyDescriptor(e, 'errors');
                globalThis.__any_ordered_errors = [Object.getPrototypeOf(e) === A.prototype,
                    e instanceof Error, Error.isError(e), Error.isError(Object.create(e)), desc.enumerable,
                    e.errors.length, e.errors[0] === first, e.errors[1] === second].join('|');
            });
        })();
        """
        "__any_ordered_errors"
        "true|true|true|false|false|2|true|true"

    testStrictBaselineV4GlobalAfterRun "strict v4 poisoned array iterator rejects Promise.any with the original reason"
        """
        (function () {
            var values = [], reason = {}, count = 0;
            Object.defineProperty(values, Symbol.iterator, {
                get: function () { count++; throw this === values ? reason : null; }
            });
            values.push(1, 2, 3);
            var caught;
            try { new AggregateError(values); } catch (e) { caught = e; }
            Promise.any(values).catch(function (e) {
                globalThis.__any_iterator_error = [caught === reason, e === reason,
                    count, values.length, values[2]].join('|');
            });
        })();
        """
        "__any_iterator_error"
        "true|true|2|3|3"

    testStrictBaselineV4 "strict v4 Promise.any invokes a throwing reject capability only once"
        """
        (function () {
            var calls = [], marker = {}, caught;
            function C(executor) {
                var reject = new Proxy(function (e) { calls.push(e); throw marker; }, {});
                executor(function () {}, reject);
            }
            C.resolve = function (x) { return x; };
            try { Promise.any.call(C, []); } catch (e) { caught = e; }
            return [calls.length, calls[0] instanceof AggregateError, calls[0].errors.length,
                    caught === marker].join('|');
        })()
        """
        "1|true|0|true"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise resolution locks before a reentrant then getter"
        """
        (function () {
            var cap = Promise.withResolvers(), reason = {};
            var source = new Promise(function (resolve, reject) {
                resolve({ get then() {
                    reject('too late');
                    return function (ok) { ok('first'); };
                } });
                throw 'ignored';
            });
            cap.resolve({ then: function (_, reject) { reject(reason); } });
            cap.reject('also too late');
            Promise.allSettled([source, cap.promise]).then(function (r) {
                globalThis.__resolution_lock = [r[0].value, r[1].reason === reason].join('|');
            });
        })();
        """
        "__resolution_lock"
        "first|true"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise rejection passes through custom capabilities in the reaction turn"
        """
        (function () {
            var marker = {}, trace = [], result = {};
            function C(executor) {
                executor(function () { trace.push('resolved'); }, function (e) { trace.push(e === marker ? 'reason' : 'wrong'); });
                return result;
            }
            trace.push(Promise.reject.call(C, marker) === result);
            C.reject = function () { throw 'must not look up reject'; };
            trace.push(Promise.try.call(C, function () { throw marker; }) === result);
            var source = Promise.reject(marker);
            source.constructor = { [Symbol.species]: C };
            trace.push(source.then() === result);
            Promise.resolve().then(function () {
                globalThis.__promise_reject_cap = trace.join('|');
            });
        })();
        """
        "__promise_reject_cap"
        "reason|true|reason|true|true|reason"

    testPromiseBatch65Reactions()

    testStrictBaselineV4GlobalAfterRun "strict v4 dynamic import rejects without a host loader"
        "globalThis.__strict_dynamic_import = 'unset'; import('placeholder').then(function() { globalThis.__strict_dynamic_import = 'unexpected'; }, function(error) { globalThis.__strict_dynamic_import = error instanceof TypeError ? 'rejected' : String(error); });"
        "__strict_dynamic_import"
        "rejected"

    testStrictBaselineV4DeferredModuleGraph()
    testStrictBaselineV4SelfNamespaceModuleImport()
    testStrictBaselineV4LiveNamedModuleImport()

    testStrictBaselineV4GlobalAfterRun "strict v4 Object(primitive) boxes primitives and SWR stableHash hashes arrays"
        "(function(){ var s = Object('news'), n = Object(42), b = Object(true), sym = Symbol('s'), sy = Object(sym), obj = {x:1}, arr = [1]; var wm = new WeakMap(), d = 0, O = Object; function h(e){ var t, n2 = typeof e, o = e && e.constructor, isD = o == Date; if (O(e) !== e || isD || o == RegExp) t = isD ? e.toJSON() : 'symbol' == n2 ? e.toString() : 'string' == n2 ? JSON.stringify(e) : '' + e; else { if (t = wm.get(e)) return t; if (t = ++d + '~', wm.set(e, t), o == Array) { t = '@'; for (var r = 0; r < e.length; r++) t += h(e[r]) + ','; wm.set(e, t); } } return t; } globalThis.__obj_box_res = [s !== 'news', typeof s, s.valueOf(), s.length, n !== 42 && n.valueOf() === 42, b !== true && b.valueOf() === true, sy !== sym && typeof sy === 'object', Object(obj) === obj, Object(arr) === arr, typeof Object(null), typeof Object(undefined), h(['news'])].join('|'); })();"
        "__obj_box_res"
        "true|object|news|4|true|true|true|true|true|object|object|@\"news\","

    testStrictBaselineV4GlobalAfterRun "strict v4 Proxy.revocable delegates traps and throws after revoke"
        "(function(){ var log = []; var target = { a: 1, b: 2 }; var pr = Proxy.revocable(target, { get: function(t, k, r){ log.push('get:' + String(k)); return Reflect.get(t, k, r); }, set: function(t, k, v, r){ log.push('set:' + String(k)); return Reflect.set(t, k, v, r); }, deleteProperty: function(t, k){ log.push('del:' + String(k)); return delete t[k]; } }); var arrPr = Proxy.revocable([10, 20], {}); var p = pr.proxy; var r1 = p.a; p.c = 3; var r3 = p.c; var r2 = 'b' in p; var ks = Object.keys(p).join(','); var d1 = delete p.b; var isArr = Array.isArray(arrPr.proxy); var revRet = pr.revoke(); var revRet2 = pr.revoke(); function catches(fn){ try { fn(); return 'no'; } catch (e) { return e instanceof TypeError ? 'TypeError' : e.name; } } globalThis.__proxy_rev_res = [r1, r3, r2, ks, d1, isArr, revRet === undefined, revRet2 === undefined, log.join(';'), catches(function(){ return p.a; }), catches(function(){ p.x = 1; }), catches(function(){ return 'a' in p; }), catches(function(){ return Object.keys(p); })].join('|'); })();"
        "__proxy_rev_res"
        "1|3|true|a,b,c|true|true|true|true|get:a;set:c;get:c;del:b|TypeError|TypeError|TypeError|TypeError"

    testStrictBaselineV4GlobalAfterRun "strict v4 class field initializers use enclosing lexical scope and not constructor parameters"
        "(function(){ function t(x){ return 'outer:' + x; } class Base { m(){ return 'base'; } } class A { #e = t('ok'); pub = t('pub'); constructor(e, t){ var p = 'inner'; this.arg = t + ':' + p; } getE(){ return this.#e; } } class B extends Base { #e = t('der'); sup = super.m(); constructor(t){ super(); this.arg = t; } getE(){ return this.#e; } } var a = new A(1, 'ctor'); var b = new B('ctor2'); globalThis.__cls_field_scope = [a.getE(), a.pub, a.arg, b.getE(), b.sup, b.arg].join('|'); })();"
        "__cls_field_scope"
        "outer:ok|outer:pub|ctor:inner|outer:der|base|ctor2"

    testStrictBaselineV4GlobalAfterRun "strict v4 Date setUTC setters and multi-argument Date setters update UTC components"
        "(function(){ var e = new Date(Date.UTC(2025, 11, 9, 13, 42, 31, 500)); var t = new Date(Date.UTC(e.getFullYear(), e.getMonth(), e.getDate(), e.getHours(), e.getMinutes(), e.getSeconds(), e.getMilliseconds())); t.setUTCFullYear(e.getFullYear()); var diff = e.getTime() - t.getTime(); var d = new Date(Date.UTC(2025, 0, 1, 10, 20, 30, 400)); d.setHours(0, 0, 0, 0); var u = new Date(Date.UTC(2025, 0, 1, 0, 0, 0, 0)); u.setUTCFullYear(2026, 2, 15); u.setUTCHours(4, 5, 6, 7); var u2 = new Date(Date.UTC(2026, 0, 1, 0, 0, 0, 0)); u2.setUTCMonth(5, 20); u2.setUTCMinutes(7, 8, 9); u2.setUTCDate(21); u2.setUTCSeconds(11, 22); u2.setUTCMilliseconds(33); globalThis.__date_utc_setters = [diff, d.toISOString(), u.toISOString(), u2.getUTCMonth(), u2.getUTCDate(), u2.getUTCMinutes(), u2.getUTCSeconds(), u2.getUTCMilliseconds()].join('|'); })();"
        "__date_utc_setters"
        "0|2025-01-01T00:00:00.000Z|2026-03-15T04:05:06.007Z|5|21|7|11|33"

    testStrictBaselineV4GlobalAfterRun "strict v4 Intl.Collator compares strings and exposes resolvedOptions"
        "(function(){ var c = new Intl.Collator(undefined, { sensitivity: 'base' }); var c2 = new Intl.Collator('en-US', { sensitivity: 'variant', numeric: true }); var cmp = c.compare; var ro = c.resolvedOptions(); var ro2 = c2.resolvedOptions(); globalThis.__intl_collator = [c.compare('Foo', 'foo'), c.compare('a', 'b') < 0, c.compare('b', 'a') > 0, cmp('a', 'b') < 0, ro.sensitivity, ro2.locale, ro2.numeric, Intl.Collator.supportedLocalesOf(['en-US']).join(',')].join('|'); })();"
        "__intl_collator"
        "0|true|true|true|base|en-US|true|en-US"

    testStrictBaselineV4GlobalAfterRun "strict v4 Intl.DurationFormat formats durations and exposes resolvedOptions"
        "(function(){ var d = new Intl.DurationFormat('en-US', { style: 'short' }); var dl = new Intl.DurationFormat('en-US', { style: 'long' }); var dn = new Intl.DurationFormat('en-US', { style: 'narrow' }); var dd = new Intl.DurationFormat('en-US', { style: 'digital' }); var ro = dd.resolvedOptions(); globalThis.__intl_dur = [typeof Intl.DurationFormat, d.format({ hours: 1, minutes: 2, seconds: 3 }), dl.format({ hours: 1, minutes: 2 }), dn.format({ minutes: 5, seconds: 9 }), dd.format({ minutes: 3, seconds: 5 }), dd.format({ hours: 1, minutes: 3, seconds: 5 }), ro.locale, ro.style, ro.hours, ro.minutes, Intl.DurationFormat.supportedLocalesOf(['en-US']).join(',')].join('|'); })();"
        "__intl_dur"
        "function|1 hr, 2 min, 3 sec|1 hour, 2 minutes|5m 9s|3:05|1:03:05|en-US|digital|numeric|2-digit|en-US"

    testStrictBaselineV4GlobalAfterRun "strict v4 Intl.PluralRules fraction options and RegExp u/v flags and getters"
        "(function(){ var pr = new Intl.PluralRules('en'); var prStrip = new Intl.PluralRules('en', { trailingZeroDisplay: 'stripToMinimum' }); var prMin = new Intl.PluralRules('en', { minimumFractionDigits: 2 }); var ro = prMin.resolvedOptions(); var reU = new RegExp('a', 'gu'); var reV = new RegExp('a', 'gv'); globalThis.__pr_re_uv = [pr.select('1.0'), pr.select(1), prStrip.select('1.0'), prMin.select(1), ro.minimumFractionDigits, ro.trailingZeroDisplay, 'unicode' in RegExp.prototype, 'unicodeSets' in RegExp.prototype, reU.flags, reU.unicode, reU.unicodeSets, reV.flags, reV.unicode, reV.unicodeSets, RegExp.prototype.unicodeSets === undefined].join('|'); })();"
        "__pr_re_uv"
        "other|one|one|other|2|auto|true|true|gu|true|false|gv|false|true|true"

    testStrictBaselineV4GlobalAfterRun "strict v4 Promise.toStringTag Intl.supportedValuesOf and Date English/invalid string parsing"
        "(function(){ var pTag = Object.prototype.toString.call(Promise.resolve()); var iTag = Object.prototype.toString.call(Intl); var tzs = Intl.supportedValuesOf('timeZone'); var units = Intl.supportedValuesOf('unit'); var svErr = 'none'; try { Intl.supportedValuesOf('nope'); } catch(e) { svErr = e.name; } var d1 = new Date('December 11, 2026'); var d2 = new Date('Fri, 11 Dec 2026 12:34:56 GMT'); var d3 = new Date('12/11/2026'); var dBad = new Date('not-a-date'); globalThis.__b17_builtins = [pTag, iTag, tzs.indexOf('UTC') >= 0, units.indexOf('day') >= 0, svErr, d1.getFullYear(), d1.getMonth(), d1.getDate(), d2.getUTCFullYear(), d2.getUTCMonth(), d2.getUTCDate(), d2.getUTCHours(), d3.getFullYear(), d3.getMonth(), d3.getDate(), Number.isNaN(dBad.getTime()), dBad.toString(), Number.isNaN(Date.parse('not-a-date'))].join('|'); })();"
        "__b17_builtins"
        "[object Promise]|[object Intl]|true|true|RangeError|2026|11|11|2026|11|11|12|2026|11|11|true|Invalid Date|true"

    testStrictBaselineV4GlobalAfterRun "strict v4 WeakMap WeakSet Map Set preserve Proxy keys beyond index threshold without corrupting handler"
        "(function(){ var handler = { get: function(t, k) { return t[k]; } }; var t1 = { v: 11 }; var t2 = { v: 22 }; var p1 = new Proxy(t1, handler); var p2 = new Proxy(t2, handler); var wm = new WeakMap(); var ws = new WeakSet(); var mp = new Map(); var st = new Set(); wm.set(p1, t1); wm.set(p2, t2); ws.add(p1); mp.set(p1, 'm1'); mp.set(p2, 'm2'); st.add(p1); for (var i = 0; i < 20; i++) { var o = { i: i }; wm.set(o, i); ws.add(o); mp.set(o, i); st.add(o); } globalThis.__proxy_colls = [wm.has(p1), wm.get(p1) === t1, wm.has(p2), wm.get(p2) === t2, ws.has(p1), mp.get(p1), mp.get(p2), st.has(p1), typeof handler.get, p1.v, p2.v].join('|'); })();"
        "__proxy_colls"
        "true|true|true|true|true|m1|m2|true|function|11|22"

    testStrictBaselineV4GlobalAfterRun "strict v4 numeric-key object destructuring reads indexed elements"
        "(function(){ var arr = ['zero', ['one'], 'two', 'three', 'four', 'five']; var { 0: a, 1: b, 5: c } = arr; var loopVal = ''; for (var { 1: x } of [arr]) { loopVal = x[0]; } var { 0: ch } = 'hi'; var { 1: mid, ...rest } = ['a', 'b', 'c']; var { 0: u8 } = new Uint8Array([42]); globalThis.__num_destr = [a, b[0], c, loopVal, ch, mid, rest[0], rest[2], 1 in rest, u8].join('|'); })();"
        "__num_destr"
        "zero|one|five|one|h|b|a|c|false|42"

    testStrictBaselineV4GlobalAfterRun "strict v4 RegExp flag getters and Unicode character classes"
        "(function(){ var reAll = /abc/gimsyud; var reLit = /a/g; var reCall = RegExp('x', 'gu'); var reRe = new RegExp(/a/g, 'i'); var rRange = /[\\u2753-\\u2755]/; var rHeart = /[\\u2665]/; var rNeg = /[^\\u2753-\\u2755]/; var rCtrl = /[\\0-\\b]/; globalThis.__re_b9 = [reAll.global, reAll.ignoreCase, reAll.multiline, reAll.dotAll, reAll.sticky, reAll.unicode, reAll.hasIndices, reLit.global, reCall.global, reCall.unicode, reRe.source, reRe.flags, reRe.global, reRe.ignoreCase, RegExp.prototype.global === undefined, rRange.test('T'), rRange.test('\\u2754'), rHeart.test('e'), rHeart.test('\\u2665'), rNeg.test('T'), rNeg.test('\\u2754'), rCtrl.test('\\0'), rCtrl.test('\\b'), rCtrl.test('0'), rCtrl.test('A')].join('|'); })();"
        "__re_b9"
        "true|true|true|true|true|true|true|true|true|true|a|i|false|true|true|false|true|false|true|true|false|true|true|false|false"

    testStrictBaselineV4GlobalAfterRun "strict v4 RegExp Unicode properties inside character classes"
        "(function(){ var rPS = /[\\p{P}\\p{S}]/u; var rSPS = /[\\s\\p{P}\\p{S}]/u; var rNotSPS = /[^\\s\\p{P}\\p{S}]/u; var rLN = /[\\p{L}\\p{N}]/u; var rNotL = /[\\P{L}]/u; var rQuote = /[\\p{Pi}\\p{Ps}\"']/u; var rLB = /(?<=[\\s\\p{P}\\p{S}])a/u; globalThis.__re_b11 = [rPS.test('p'), rPS.test('!'), rPS.test('$'), rSPS.test(' '), rSPS.test('a'), rNotSPS.test('a'), rNotSPS.test(' '), rNotSPS.test('!'), rLN.test('a'), rLN.test('7'), rLN.test('!'), rNotL.test('a'), rNotL.test('7'), rQuote.test('('), rQuote.test('\"'), rQuote.test('a'), rLB.test('!a'), rLB.test('ba')].join('|'); })();"
        "__re_b11"
        "false|true|true|true|false|true|false|false|true|true|false|false|true|true|true|false|true|false"

    testStrictBaselineV4GlobalAfterRun "strict v4 computed generator methods in object literals"
        "(function(){ var sym = Symbol('g'); var key = 'gen'; var o = { *[sym](){ yield 1; yield 2; }, *[key](){ yield 3; } }; globalThis.__comp_gen = [Array.from(o[sym]()).join(','), Array.from(o.gen()).join(','), o[sym].name, o.gen.name].join('|'); })();"
        "__comp_gen"
        "1,2|3|[g]|gen"

    testStrictBaselineV4GlobalAfterRun "strict v4 bare yield before comma bracket colon question and newline"
        "(function(){ function* g(){ var a = yield, b = 2; var arr = [yield]; var c = true ? yield : 9; var d = false ? 0 : yield; var e = ({ [yield]: 42 })[undefined]; var f = yield\n* 2; return [a, b, arr[0], c, d, e, f].join(','); } var it = g(); var y1 = it.next(); var y2 = it.next(10); var y3 = it.next(20); var y4 = it.next(30); var y5 = it.next(40); var y6 = it.next(undefined); var fin = it.next(5); globalThis.__bare_yield = [y1.value, y2.value, y3.value, y4.value, y5.value, y6.value, fin.done, fin.value].join('|'); })();"
        "__bare_yield"
        "||||||true|10,2,20,30,40,42,10"

    testStrictBaselineV4GlobalAfterRun "strict v4 RegExp d flag hasIndices and match indices"
        "(function(){ var t = /a(b)(c)?/d.test('ab'); var m = /a(b)(c)?/d.exec('zab'); var mg = /(?<x>a)(?<y>b)?/d.exec('za'); var mm = 'zab'.match(/a(b)/d); var rg = /a/dg; var t1 = rg.test('aa'); var l1 = rg.lastIndex; var m2 = rg.exec('aa'); var l2 = rg.lastIndex; globalThis.__re_d = [t, m[0], m.indices[0].join(','), m.indices[1].join(','), m.indices[2] === undefined, m.indices.groups === undefined, mg.indices.groups.x.join(','), mg.indices.groups.y === undefined, Object.getPrototypeOf(mg.indices.groups) === null, mm.indices[1].join(','), t1, l1, m2.indices[0].join(','), l2].join('|'); })();"
        "__re_d"
        "true|ab|1,3|2,3|true|true|1,2|true|true|2,3|true|1|1,2|2"

    testStrictBaselineV4GlobalAfterRun "strict v4 AsyncFunction intrinsic and dynamic async constructor"
        "(function(){ var af = async function(){ return 1; }; var aa = async () => 2; var AsyncFn = Object.getPrototypeOf(af).constructor; var dyn = new AsyncFn('a', 'b', 'return await Promise.resolve(a + b);'); globalThis.__async_fn_meta = [Object.getPrototypeOf(aa) === Object.getPrototypeOf(af), Object.getPrototypeOf(af) === AsyncFn.prototype, AsyncFn === AsyncFunction, AsyncFn.name, AsyncFn.length, AsyncFn.prototype[Symbol.toStringTag], Object.getPrototypeOf(AsyncFn) === Function, Object.getPrototypeOf(AsyncFn.prototype) === Function.prototype, Object.getPrototypeOf(dyn) === AsyncFn.prototype].join('|'); dyn(20, 22).then(function(v){ globalThis.__async_fn_meta = globalThis.__async_fn_meta + '|' + v; }); })();"
        "__async_fn_meta"
        "true|true|true|AsyncFunction|1|AsyncFunction|true|true|true|42"

    testStrictBaselineV4GlobalAfterRun "strict v4 WeakRef and FinalizationRegistry"
        "(function(){ var obj = { k: 1 }; var sym = Symbol('s'); var wr1 = new WeakRef(obj); var wr2 = new WeakRef(sym); var badWr = 0; try { new WeakRef(123); } catch (e) { if (e instanceof TypeError) badWr++; } try { new WeakRef(Symbol.for('reg')); } catch (e) { if (e instanceof TypeError) badWr++; } try { WeakRef.prototype.deref.call({}); } catch (e) { if (e instanceof TypeError) badWr++; } var fr = new FinalizationRegistry(function(){}); var t1 = {}; var t2 = {}; var tok = {}; fr.register(t1, 'h1', tok); fr.register(t2, 'h2', tok); var u1 = fr.unregister(tok); var u2 = fr.unregister(tok); var badFr = 0; try { new FinalizationRegistry(123); } catch (e) { if (e instanceof TypeError) badFr++; } try { fr.register(t1, t1); } catch (e) { if (e instanceof TypeError) badFr++; } try { fr.register(123, 'h'); } catch (e) { if (e instanceof TypeError) badFr++; } try { fr.register(t1, 'h', 123); } catch (e) { if (e instanceof TypeError) badFr++; } try { fr.unregister(undefined); } catch (e) { if (e instanceof TypeError) badFr++; } globalThis.__weak_refs = [wr1.deref() === obj, wr2.deref() === sym, Object.prototype.toString.call(wr1), badWr, u1, u2, Object.prototype.toString.call(fr), badFr].join('|'); })();"
        "__weak_refs"
        "true|true|[object WeakRef]|3|true|false|[object FinalizationRegistry]|5"

    testStrictBaselineV4GlobalAfterRun "strict v4 Object.prototype.toString on Proxy"
        "(function(){ var argsProxy = (function(){ return new Proxy(arguments, {}); })(); globalThis.__proxy_tostring = [Object.prototype.toString.call(new Proxy([], {})), Object.prototype.toString.call(new Proxy(new Proxy([], {}), {})), Object.prototype.toString.call(new Proxy(function(){}, {})), Object.prototype.toString.call(new Proxy({}, {})), Object.prototype.toString.call(new Proxy({ [Symbol.toStringTag]: 'Custom' }, {})), Object.prototype.toString.call(argsProxy)].join('|'); })();"
        "__proxy_tostring"
        "[object Array]|[object Array]|[object Function]|[object Object]|[object Custom]|[object Object]"

    printfn ""
    printfn "--- SharedArrayBuffer and Atomics ---"

    testStrictBaselineV4 "strict v4 SharedArrayBuffer basics, prototype, and ArrayBuffer rejection"
        """
        (function(){
            var sab = new SharedArrayBuffer(16);
            var callNoNew = '';
            try { SharedArrayBuffer(8); } catch (e) { callNoNew = e.name; }
            var abByteLenErr = '';
            try { Object.getOwnPropertyDescriptor(ArrayBuffer.prototype, 'byteLength').get.call(sab); } catch (e) { abByteLenErr = e.name; }
            var abSliceErr = '';
            try { ArrayBuffer.prototype.slice.call(sab, 0, 4); } catch (e) { abSliceErr = e.name; }
            var badOptsErr = '';
            try { new SharedArrayBuffer(16, { maxByteLength: 8 }); } catch (e) { badOptsErr = e.name; }
            return [
                sab instanceof SharedArrayBuffer,
                sab instanceof ArrayBuffer,
                sab.byteLength,
                sab.maxByteLength,
                sab.growable,
                Object.prototype.toString.call(sab),
                sab[Symbol.toStringTag],
                ArrayBuffer.isView(sab),
                SharedArrayBuffer[Symbol.species] === SharedArrayBuffer,
                callNoNew,
                abByteLenErr,
                abSliceErr,
                badOptsErr
            ].join('|');
        })()
        """
        "true|false|16|16|false|[object SharedArrayBuffer]|SharedArrayBuffer|false|true|TypeError|TypeError|TypeError|RangeError"

    testStrictBaselineV4 "strict v4 SharedArrayBuffer grow, slice, and Symbol.species"
        """
        (function(){
            var fixed = new SharedArrayBuffer(4);
            var nonGrowErr = '';
            try { fixed.grow(8); } catch (e) { nonGrowErr = e.name; }

            var sab = new SharedArrayBuffer(8, { maxByteLength: 32 });
            var u8 = new Uint8Array(sab);
            for (var i = 0; i < 8; i++) u8[i] = i + 10;
            var s1 = sab.slice(2, 6);
            var s1View = new Uint8Array(s1);
            s1View[0] = 99;

            var b0 = sab.byteLength;
            sab.grow(16);
            var b1 = sab.byteLength;
            sab.grow(16);
            var b2 = sab.byteLength;
            var shrinkErr = '';
            try { sab.grow(8); } catch (e) { shrinkErr = e.name; }
            var overMaxErr = '';
            try { sab.grow(64); } catch (e) { overMaxErr = e.name; }

            class MySAB extends SharedArrayBuffer {}
            var sub = new MySAB(4);
            var subSlice = sub.slice(1, 3);
            return [
                nonGrowErr,
                sab.maxByteLength,
                sab.growable,
                b0, b1, b2,
                s1 instanceof SharedArrayBuffer,
                s1.growable,
                s1.byteLength,
                s1View[1],
                u8[2],
                shrinkErr,
                overMaxErr,
                subSlice instanceof MySAB,
                subSlice.byteLength
            ].join('|');
        })()
        """
        "TypeError|32|true|8|16|16|true|false|4|13|12|RangeError|RangeError|true|2"

    testStrictBaselineV4 "strict v4 TypedArray and DataView over SAB and grown SAB"
        """
        (function(){
            var sab = new SharedArrayBuffer(8, { maxByteLength: 32 });
            var autoI32 = new Int32Array(sab);
            var fixedI32 = new Int32Array(sab, 0, 2);
            var autoDv = new DataView(sab);
            var fixedDv = new DataView(sab, 0, 8);
            autoI32[0] = 0x11223344;
            autoDv.setInt32(4, -55, true);
            var before = [autoI32.length, fixedI32.length, autoDv.byteLength, fixedDv.byteLength, autoDv.getInt32(0, true), fixedI32[1]].join(',');

            sab.grow(16);
            autoI32[3] = 777;
            autoDv.setUint16(8, 0xABCD, false);
            var fixedDvErr = '';
            try { fixedDv.getInt32(8); } catch (e) { fixedDvErr = e.name; }

            var copyFromSab = new Uint8Array(new Uint8Array(sab));
            var sub = autoI32.subarray(2);
            var readI32 = autoI32[3];
            var readDv = autoDv.getInt32(12, true);
            var readSub1 = sub[1];
            var setTarget = new Uint8Array(sab);
            setTarget.set([5, 6, 7], 12);
            return [
                before,
                autoI32.length,
                fixedI32.length,
                fixedI32[3] === undefined,
                autoDv.byteLength,
                fixedDv.byteLength,
                readI32,
                readDv,
                new Uint8Array(sab)[8],
                new Uint8Array(sab)[9],
                fixedDvErr,
                copyFromSab.buffer instanceof ArrayBuffer,
                copyFromSab.length,
                setTarget[12], setTarget[14],
                sub.length, readSub1
            ].join('|');
        })()
        """
        "2,2,8,8,287454020,-55|4|2|true|16|8|777|777|171|205|RangeError|true|16|5|7|2|777"

    testStrictBaselineV4 "strict v4 Atomics isLockFree, tag, and all 8 integer TypedArray ops"
        """
        (function(){
            var lockFree = [
                Atomics.isLockFree(1), Atomics.isLockFree(2), Atomics.isLockFree(4), Atomics.isLockFree(8),
                Atomics.isLockFree(0), Atomics.isLockFree(3), Atomics.isLockFree(5), Atomics.isLockFree(NaN)
            ].join(',');
            var sab = new SharedArrayBuffer(32);

            var i8 = new Int8Array(sab);
            var u8 = new Uint8Array(sab);
            var s8 = Atomics.store(i8, 0, -5);
            var a8 = Atomics.add(i8, 0, 2);
            var c8 = Atomics.compareExchange(i8, 0, -3, 120);
            var o8 = Atomics.or(u8, 1, 0xA5);
            var x8 = Atomics.xor(u8, 1, 0xFF);

            var i16 = new Int16Array(sab);
            var u16 = new Uint16Array(sab);
            Atomics.store(i16, 1, -10);
            var sub16 = Atomics.sub(i16, 1, 5);
            var and16 = Atomics.and(u16, 1, 0xFF0F);
            var ex16 = Atomics.exchange(u16, 1, 0x1234);

            var i32 = new Int32Array(sab);
            var u32 = new Uint32Array(sab);
            Atomics.store(u32, 1, 0xFFFFFFFF);
            var u32Load = Atomics.load(u32, 1);
            var i32Load = Atomics.load(i32, 1);
            var i32Cex = Atomics.compareExchange(i32, 1, -1, 42);

            var bi64 = new BigInt64Array(sab);
            var bu64 = new BigUint64Array(sab);
            var s64 = Atomics.store(bi64, 2, -10n);
            var a64 = Atomics.add(bi64, 2, 3n);
            var l64 = Atomics.load(bi64, 2);
            Atomics.store(bu64, 3, (1n << 63n) + 7n);
            var lu64 = Atomics.load(bu64, 3);
            var cex64 = Atomics.compareExchange(bu64, 3, (1n << 63n) + 7n, 99n);

            return [
                Atomics[Symbol.toStringTag],
                Object.prototype.toString.call(Atomics),
                lockFree,
                s8, a8, c8, Atomics.load(i8, 0),
                o8, x8, Atomics.load(u8, 1),
                sub16, and16, ex16, Atomics.load(u16, 1),
                u32Load, i32Load, i32Cex, Atomics.load(i32, 1),
                s64.toString(), a64.toString(), l64.toString(),
                lu64.toString(), cex64.toString(), Atomics.load(bu64, 3).toString()
            ].join('|');
        })()
        """
        "Atomics|[object Atomics]|true,true,true,true,false,false,false,false|-5|-5|-3|120|0|165|90|-10|65521|65281|4660|4294967295|-1|-1|42|-10|-10|-7|9223372036854775815|9223372036854775815|99"

    testStrictBaselineV4 "strict v4 Atomics.store returns the coerced Number, not the narrowed element, across GC"
        """
        (function(){
            var view = new Int32Array(new SharedArrayBuffer(8));
            var large = Atomics.store(view, 0, {valueOf: function(){
                __forceMinorGC();
                return 9007199254740994;
            }});
            var inf = Atomics.store(view, 1, -Infinity);
            __forceMinorGC();
            return [large === 9007199254740994, Atomics.load(view, 0),
                    inf === -Infinity, Atomics.load(view, 1)].join('|');
        })()
        """
        "true|2|true|0"

    testStrictBaselineV4 "strict v4 Atomics wait, notify, pause, and error checks"
        """
        (function(){
            var sab = new SharedArrayBuffer(16);
            var ia = new Int32Array(sab);
            var bi = new BigInt64Array(sab);
            Atomics.store(ia, 0, 7);
            Atomics.store(bi, 1, 11n);
            var w1 = Atomics.wait(ia, 0, 8, 100);
            var w2 = Atomics.wait(ia, 0, 7, 1);
            var w3 = Atomics.wait(bi, 1, 12n, 100);
            var w4 = Atomics.wait(bi, 1, 11n, 1);
            var n0 = Atomics.notify(ia, 0, 1);
            var n1 = Atomics.notify(bi, 1, 1);
            var p0 = Atomics.pause();
            var p1 = Atomics.pause(4);

            var errs = [];
            try { Atomics.load(new Int32Array(new ArrayBuffer(8)), 0); } catch (e) { errs.push(e.name); }
            try { Atomics.load(new Uint8ClampedArray(sab), 0); } catch (e) { errs.push(e.name); }
            try { Atomics.load(new Float32Array(sab), 0); } catch (e) { errs.push(e.name); }
            try { Atomics.wait(new Uint32Array(sab), 0, 0, 0); } catch (e) { errs.push(e.name); }
            try { Atomics.notify(new Int16Array(sab), 0, 1); } catch (e) { errs.push(e.name); }
            try { Atomics.load(ia, -1); } catch (e) { errs.push(e.name); }
            try { Atomics.load(ia, 4); } catch (e) { errs.push(e.name); }
            try { Atomics.pause(-1); } catch (e) { errs.push(e.name); }
            try { Atomics.pause(1.5); } catch (e) { errs.push(e.name); }
            try { Atomics.pause('2'); } catch (e) { errs.push(e.name); }

            return [w1, w2, w3, w4, n0, n1, p0 === undefined, p1 === undefined, errs.join(',')].join('|');
        })()
        """
        "not-equal|timed-out|not-equal|timed-out|0|0|true|true|TypeError,TypeError,TypeError,TypeError,TypeError,RangeError,RangeError,RangeError,RangeError,TypeError"

    testStrictBaselineV4 "strict v4 sparse array retains aliases and tail references across promotion and dirty cards"
        """
        (function(){
            function populate(a, n) {
                a[0] = {v:n};
                a[63] = a[0];
                a[64] = {v:n+1};
                a[255] = a[64];
                a[384] = {v:n+2};
            }
            var a = new Array(385);
            populate(a, 10);
            __forceMinorGC();
            __forceMinorGC();
            var first = a[0].v + a[255].v + a[384].v;
            populate(a, 20);
            __forceMinorGC();
            __forceMinorGC();
            return [first, a[0] === a[63], a[64] === a[255], a[63].v, a[64].v, a[384].v].join('|');
        })()
        """
        "33|true|true|20|21|22"

    testNativeString "Atomics.wait throws TypeError when agent cannot block"
        (fun () ->
            Js.Runtime.SharedBuffer.setAgentCanBlock false
            try
                Js.Program.runToString
                    "(function(){ var ia = new Int32Array(new SharedArrayBuffer(8)); try { var r = Atomics.wait(ia, 0, 0, 0); return 'no-throw:' + r; } catch (e) { return e.name; } })()"
            finally
                Js.Runtime.SharedBuffer.setAgentCanBlock true)
        "TypeError"

    testNativeString "SharedBufferRegistry cross-thread wait/notify and adoptFd"
        (fun () ->
            let struct (h1, dataPtr1, lenPtr1) = Js.Runtime.SharedBuffer.SharedBufferRegistry.create 8L 16L true false
            let fd2 = Js.Runtime.SharedBuffer.SharedBufferRegistry.dupFd h1
            let struct (h2, dataPtr2, _lenPtr2, isGrowable2) = Js.Runtime.SharedBuffer.SharedBufferRegistry.adoptFd fd2 -1L
            try
                Js.Runtime.SharedBuffer.atomicStore dataPtr1 4 42L |> ignore
                let mutable waitRes = -99
                let t =
                    System.Threading.Tasks.Task.Run(fun () ->
                        waitRes <- Js.Runtime.SharedBuffer.atomicWait32 dataPtr2 42 5000.0)
                System.Threading.Thread.Sleep(30)
                Js.Runtime.SharedBuffer.atomicStore dataPtr1 4 99L |> ignore
                let woken = Js.Runtime.SharedBuffer.atomicNotify dataPtr1 1
                t.Wait()
                let grown = Js.Runtime.SharedBuffer.SharedBufferRegistry.grow h1 16L
                let readLen = System.Runtime.InteropServices.Marshal.ReadInt64(lenPtr1)
                let readVal = Js.Runtime.SharedBuffer.atomicLoad dataPtr2 4
                sprintf "%b:%d:%d:%d:%d:%d" isGrowable2 waitRes woken grown readLen readVal
            finally
                Js.Runtime.SharedBuffer.SharedBufferRegistry.release h2
                Js.Runtime.SharedBuffer.SharedBufferRegistry.release h1)
        "true:0:1:16:16:99"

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

let runWorldCheckpointOnly () =
    results <- []
    testWorldCheckpoints ()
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

let runAwaitDeferredBodyOnly () =
    results <- []
    printfn ""
    printfn "JS Runtime Await Deferred Body Tests"
    printfn "===================================="
    Js.Program.resetEngineForTesting()
    testJsIrNonScopingSeqKeepsClassDesugarInFunctionScope()
    Js.Program.resetEngineForTesting()
    testBaselineUnusedDeferredAsyncBodyDoesNotBlockScript()
    testBaselineAwaitResumesOnPromiseResolvedLater()
    testBaselineAwaitInAnonymousFunctionExpression()
    testBaselineAwaitOfAlreadyResolvedPromise()
    testBaselineTwoAwaitsOnSeparatePromises()
    testBaselineEntryClearsStalePendingExceptionBeforeDeferredHoist()
    testBaselineDeferredAwaitAmongManyUnusedAsyncFunctions()
    testBaselineDeferredAwaitKeepsHeapNumberLocals()
    testBaselineDeferredAwaitAfterLargeFunctionPrefix()
    testBaselineDeferredAwaitRunsTailAfterSecondAwait()
    testBaselineDeferredAwaitInLongSequenceExpression()
    testBaselineDeferredAwaitInFunctionNestedInLargeFunction()
    testBaselineDeferredAwaitInFunctionDeclaredInBlock()
    testBaselineDeferredAwaitAfterFourHundredCallArguments()
    testBaselineAwaitMidExpressionKeepsEvalOperands()
    results |> List.forall (fun r -> r.Passed)

let runAwaitBehaviourOnly () =
    results <- []
    printfn ""
    printfn "JS Runtime Await Behaviour Tests"
    printfn "==============================="
    let keys =
        [| "JS_BASELINE_V4"
           "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    try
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
        // Deeply nested expressions crossing Parser.maxProductionDepth (64) must fall back cleanly to the heap trampoline.
        let deepParens = String.replicate 120 "(" + "42" + String.replicate 120 ")"
        let deepAdds = String.concat "+" (List.replicate 150 "1")
        testGlobalAfterRun "deeply nested expressions parse cleanly past maxProductionDepth trampoline boundary"
            (sprintf "globalThis.__deep_parse = (%s) + ':' + (%s);" deepParens deepAdds)
            "__deep_parse"
            "42:150"
        // Deeply nested AST crossing BaselineV4.maxEmissionDepth (64) must emit cleanly via the EmitTask trampoline.
        let deepIf = String.replicate 110 "if (true) { " + "globalThis.__deep_emit = (1 ? 7 : 0);" + String.replicate 110 " }"
        let deepTernary = String.replicate 90 "(true ? " + "99" + String.replicate 90 " : 0)"
        testGlobalAfterRun "deeply nested AST emits cleanly past BaselineV4 maxEmissionDepth trampoline boundary"
            (sprintf "%s globalThis.__deep_emit = globalThis.__deep_emit + ':' + (%s);" deepIf deepTernary)
            "__deep_emit"
            "7:99"
        // Top-level IIFEs parse eagerly once while keeping nested inner functions deferred until invoked.
        testGlobalAfterRun "top-level IIFEs with nested lazy functions, closures, this, and strict mode"
            """
            globalThis.__iife_res = '';
            (function(seed){
                'use strict';
                var bump = function(delta){ return seed + delta + ':' + (this === undefined); };
                globalThis.__iife_res += bump(2);
            })(10);
            !function(mult){
                var selfThis = this === globalThis;
                var helper = function(v){ return v * mult + ':' + selfThis; };
                globalThis.__iife_res += '|' + helper(3);
            }(4);
            ((x) => {
                var f = (y) => x + y;
                globalThis.__iife_res += '|' + f(5);
            })(20);
            """
            "__iife_res"
            "12:true|12:true|25"
        // Array.prototype named & method IC fast path across small/large plain arrays, invalidation,
        // own expando shadowing, and Object.setPrototypeOf.
        testGlobalAfterRun "array prototype IC caches methods across small/large arrays and invalidates cleanly"
            """
            (function(){
                var sum = 0;
                for (var i = 0; i < 50; i++) {
                    var a = [1, 2];
                    a.push(i);
                    var sl = a.slice(1);
                    var mp = sl.map(function(x){ return x + 1; });
                    sum += (typeof a.slice === 'function' ? mp[1] : 0);
                }
                var big = new Array(70000);
                big.push(99);
                var bigTail = big.slice(-1)[0];
                Array.prototype.myTag = 't1';
                var t1 = ([1]).myTag + ':' + big.myTag;
                Array.prototype.myTag = 't2';
                var t2 = ([1]).myTag + ':' + big.myTag;
                delete Array.prototype.myTag;
                var sh = [1, 2];
                sh.push = function(){ return 999; };
                var cp = [1, 2];
                Object.setPrototypeOf(cp, { push: function(){ return 777; } });
                globalThis.__arr_proto_ic = sum + '|' + bigTail + '|' + t1 + '|' + t2 + '|' + sh.push(3) + '|' + cp.push(3);
            })();
            """
            "__arr_proto_ic"
            "1275|99|t1:t1|t2:t2|999|777"
        // Minor-GC dirty-IC-block tracker clears young proto values, receiver protos, and dynmap keys.
        testGlobalAfterRun "minor GC dirty IC block tracker clears young proto values, receiver protos, and dynmap keys"
            """
            (function(){
                function getTag(o) { return o.tag; }
                function makeChild(sfx) {
                    var p = { tag: 'val_' + sfx };
                    return Object.create(p);
                }
                var c1 = makeChild('one');
                var r1a = getTag(c1);
                var r1b = getTag(c1);
                __forceMinorGC();
                var c2 = makeChild('two');
                var r1c = getTag(c1);
                var r2a = getTag(c2);
                __forceMinorGC();
                var r2b = getTag(c2);

                var dynObj = {};
                for (var j = 0; j < 20; j++) dynObj['dyn_' + j] = j * 10;
                function readDyn(o, k) { return o[k]; }
                var d1 = readDyn(dynObj, 'dyn_' + 5);
                var d2 = readDyn(dynObj, 'dyn_' + 5);
                __forceMinorGC();
                var junk = [];
                for (var t = 0; t < 200; t++) junk.push('junk_' + t);
                var d3 = readDyn(dynObj, 'dyn_' + 5);
                var d4 = readDyn(dynObj, 'dyn_' + 6);
                globalThis.__gc_ic_tracker = [r1a, r1b, r1c, r2a, r2b, d1, d2, d3, d4].join('|');
            })();
            """
            "__gc_ic_tracker"
            "val_one|val_one|val_one|val_two|val_two|50|50|50|60"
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
    testPromiseBatch65Reactions()
    results |> List.forall (fun r -> r.Passed)

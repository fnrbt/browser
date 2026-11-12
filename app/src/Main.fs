module App.Main

/// Run one suite of the `--test` gate. A suite that throws counts as failed
/// instead of taking the remaining suites (and the exit code) down with it.
let private runGateSuite (name: string) (run: unit -> bool) : string * bool =
    let passed =
        try
            run ()
        with ex ->
            printfn ""
            printfn "SUITE ERROR: %s threw %s: %s" name (ex.GetType().Name) ex.Message
            false
    System.Console.Out.Flush()
    name, passed

[<EntryPoint>]
let main argv =
    let engineFlags = argv |> Array.filter (fun value -> value.StartsWith("--engine=", System.StringComparison.Ordinal))
    if engineFlags.Length > 1 || (engineFlags.Length = 1 && engineFlags.[0] <> "--engine=vm") then
        eprintfn "Usage: browser [--engine=vm] [--browse URL | URL]"
        exit 2
    let vmRequested = engineFlags.Length = 1
    let argv = argv |> Array.filter (fun value -> value <> "--engine=vm")
    Browser.EngineHost.install ()
    if vmRequested then App.EngineVm.configureVm ()
    if argv.Length > 0 && argv.[0] = "--test" then
        let outcomes =
            [ runGateSuite "sim" App.Sim.SimTests.runAll
              runGateSuite "chrome" App.Sim.ChromeTests.runAll
              runGateSuite "dom-fixture" App.Sim.DomFixtureTests.runAll
              runGateSuite "storage" Storage.StorageTests.runAll
              runGateSuite "jsruntime" App.Sim.JsRuntimeTests.runAll ]
        let allPassed = outcomes |> List.forall snd
        printfn ""
        printfn "=========================================="
        printfn " Gate summary"
        printfn "=========================================="
        for (name, passed) in outcomes do
            printfn "  %-12s %s" name (if passed then "PASS" else "FAIL")
        printfn " Gate: %s" (if allPassed then "PASS (exit 0)" else "FAIL (exit 1)")
        System.Console.Out.Flush()
        if allPassed then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--build-runtime-snapshot" then
        // The build's RuntimeSnapshot target (app/App.fsproj). The snapshot it writes is the
        // one a normal launch loads, so knobs that change its key or its image (heap
        // geometry, collection stress, snapshot paths) are cleared first.
        for var in [ "JS_HEAP_SIZE_MB"; "JS_GC_NURSERY_KB"; "JS_GC_STRESS"; "JS_GC_POISON"
                     "JS_SNAPSHOT_LOAD"; "JS_SNAPSHOT_SAVE"; "JS_SNAPSHOT_AUTO"; "JS_SNAPSHOT_ALLOW_STALE" ] do
            System.Environment.SetEnvironmentVariable(var, null)
        let sw = System.Diagnostics.Stopwatch.StartNew()
        Js.IR.Backend.install Js.JavaScriptBackend.Pack.pack
        let path, (_, thunks) =
            Js.Program.buildRuntimeSnapshotAtomically App.BrowserDomBridge.browserRuntimeThunkLabels
                App.BrowserDomBridge.prepareRuntimeSnapshot
        printfn "[runtime-snapshot] ready %s: %d browser runtime thunks, %d ms"
            path thunks sw.ElapsedMilliseconds
        0
    elif argv.Length = 3 && argv.[0] = "--build-engine-snapshot" then
        App.EngineVm.buildEngineSnapshot argv.[1] argv.[2]
    elif argv.Length > 0 && argv.[0] = "--engine-diff" then
        App.EngineVm.engineDiff (argv |> Array.toList |> List.tail)
    elif argv.Length > 0 && argv.[0] = "--engine-diff-batch" then
        App.EngineVm.engineDiffBatch (argv |> Array.toList |> List.tail)
    elif argv.Length > 0 && argv.[0] = "--engine-record" then
        App.EngineVm.engineRecord (argv |> Array.toList |> List.tail)
    elif argv.Length > 0 && argv.[0] = "--sim-test" then
        // The sim suite alone (ENGINE_DIFF_DUMP=<dir> also writes its documents as oracle cases).
        if App.Sim.SimTests.runAll () then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--suspend-conformance-test" then
        if App.Sim.SuspendConformanceTests.runAll() then 0 else 1
    elif argv.Length > 1 && argv.[0] = "--suspend-conformance-dump" then
        App.Sim.SuspendConformanceTests.dumpCases argv.[1]
        0
    elif argv.Length > 0 && argv.[0] = "--jsruntime-test" then
        if App.Sim.JsRuntimeTests.runAll() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--thin-dom-diag" then
        // Fast loop for thin-DOM gap hunting: run ONLY the polyfill diag fixture.
        if App.Sim.DomFixtureTests.runThinDomPolyfillDiagOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--snapshot-relocation-test" then
        if App.Sim.JsRuntimeTests.runSnapshotRelocationOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--named-write-ic-diag" then
        if App.Sim.JsRuntimeTests.runNamedWriteICDiagOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--await-deferred-body-test" then
        if App.Sim.JsRuntimeTests.runAwaitDeferredBodyOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--await-behaviour-test" then
        if App.Sim.JsRuntimeTests.runAwaitBehaviourOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--strict-eventloop-jsruntime-test" then
        if App.Sim.JsRuntimeTests.runStrictEventLoopOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--hidden-shape-test" then
        let result = Js.Program.runHiddenShapeSelfTestForTesting()
        printfn "%s" result
        if result = "41:7:9:41:104:undefined:public:88:public-fn" then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--world-checkpoint-test" then
        if App.Sim.JsRuntimeTests.runWorldCheckpointOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--engine-vm-lifecycle-test" then
        if App.Sim.EngineVmTests.run() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--engine-vm-replay-test" then
        if App.Sim.EngineVmTests.runReplay() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--call-convention-test" then
        let result = Js.Program.runCallConventionSelfTestForTesting()
        printfn "%s" result
        let passed = result = Js.Program.callConventionSelfTestExpected
        printfn "call-convention-test: %s" (if passed then "PASS" else sprintf "FAIL (expected %s)" Js.Program.callConventionSelfTestExpected)
        if passed then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--jsruntime-new-world-test" then
        Js.Program.ensureJitInitialized() |> ignore
        Js.Program.newWorldFromRuntimeImage()
        if App.Sim.JsRuntimeTests.runAll() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--sim-jsruntime-test" then
        let simPassed = App.Sim.SimTests.runAll()
        let jsRtPassed = App.Sim.JsRuntimeTests.runAll()
        if simPassed && jsRtPassed then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--chrome-jsruntime-test" then
        let chromePassed = App.Sim.ChromeTests.runAll()
        let jsRtPassed = App.Sim.JsRuntimeTests.runAll()
        if chromePassed && jsRtPassed then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--chrome-render-jsruntime-test" then
        let chromePassed = App.Sim.ChromeTests.runChromeRenderSmokeOnly()
        let jsRtPassed = App.Sim.JsRuntimeTests.runAll()
        if chromePassed && jsRtPassed then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--webfont-async-test" then
        if App.Sim.ChromeTests.runWebFontAsyncOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-jsruntime-test" then
        let chromePassed = App.Sim.ChromeTests.runDomBridgeScriptSmokeOnly()
        let jsRtPassed = App.Sim.JsRuntimeTests.runAll()
        if chromePassed && jsRtPassed then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-created-test" then
        if App.Sim.ChromeTests.runCreatedElementDomSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-modern-core-test" then
        if App.Sim.ChromeTests.runModernDomCoreOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-modern-platform-test" then
        if App.Sim.ChromeTests.runModernDomPlatformOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dom-fixture-test" then
        if App.Sim.DomFixtureTests.runAll() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-youtube-first-inline-test" then
        if App.Sim.ChromeTests.runYoutubeFirstInlineGuardOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-timer-test" then
        if App.Sim.ChromeTests.runTimerCallbackDomOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-event-gc-test" then
        if App.Sim.ChromeTests.runLiveEventListenerGcOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-wrapper-gc-test" then
        if App.Sim.ChromeTests.runDomWrapperGcOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-media-bootstrap-test" then
        if App.Sim.ChromeTests.runMediaElementBootstrapSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-youtube-bootstrap-api-test" then
        if App.Sim.ChromeTests.runYoutubeBootstrapApiSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-youtube-callback-battery-test" then
        if App.Sim.ChromeTests.runYoutubeCallbackSurfaceBatteryOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-parser-promise-callback-test" then
        if App.Sim.ChromeTests.runParserPromiseCallbackAppendsDomOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-callback-surface-test" then
        let name = if argv.Length > 1 then argv.[1] else ""
        if App.Sim.ChromeTests.runCallbackSurfaceOnly name then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-youtube-async-order-test" then
        if App.Sim.ChromeTests.runYoutubeAsyncOrderingBatteryOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-network-test" then
        if App.Sim.ChromeTests.runNetworkRequestResponseSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-promise-unhandled-test" then
        if App.Sim.ChromeTests.runPromiseUnhandledRejectionSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-promise-handled-test" then
        if App.Sim.ChromeTests.runPromiseHandledRejectionSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-promise-late-then-test" then
        if App.Sim.ChromeTests.runPromiseLateThenParserSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-lifecycle-test" then
        if App.Sim.ChromeTests.runPageLifecycleSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-lookup-test" then
        if App.Sim.ChromeTests.runLookupWrapperDomSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-internal-slots-test" then
        if App.Sim.ChromeTests.runDomInternalSlotsOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-dynamic-script-test" then
        if App.Sim.ChromeTests.runDynamicScriptDomOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-url-test" then
        if App.Sim.ChromeTests.runUrlConstructorOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-parser-script-test" then
        if App.Sim.ChromeTests.runParserExternalScriptDomOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-parser-then-dynamic-test" then
        if App.Sim.ChromeTests.runParserThenDynamicScriptDomOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-dynamic-then-parser-test" then
        if App.Sim.ChromeTests.runDynamicThenParserScriptDomOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-dynamic-then-fresh-engine-parser-test" then
        if App.Sim.ChromeTests.runDynamicThenFreshEngineParserScriptDomOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-window-new-world-probe" then
        if App.Sim.ChromeTests.runWindowPropertyResetProbeOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-dynamic-then-window-assign-probe" then
        if App.Sim.ChromeTests.runDynamicThenWindowAssignProbeOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-dynamic-then-parser-step-probe" then
        if App.Sim.ChromeTests.runDynamicThenParserStepProbeOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-dynamic-then-array-join-probe" then
        if App.Sim.ChromeTests.runDynamicThenArrayJoinProbeOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-parser-then-array-push-probe" then
        if App.Sim.ChromeTests.runParserThenArrayPushProbeOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-global-surface-test" then
        if App.Sim.ChromeTests.runBrowserGlobalDomSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-current-script-probe" then
        if App.Sim.ChromeTests.runCurrentScriptIdentityProbeOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-surface-test" then
        if App.Sim.ChromeTests.runDomBridgeSurfaceOnly() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--dombridge-new-world-jsruntime-test" then
        let chromePassed = App.Sim.ChromeTests.runDomBridgeScriptSmokeOnly()
        Js.Program.newWorldFromRuntimeImage()
        let jsRtPassed = App.Sim.JsRuntimeTests.runAll()
        if chromePassed && jsRtPassed then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--storage-jsruntime-test" then
        let storagePassed = Storage.StorageTests.runAll()
        let jsRtPassed = App.Sim.JsRuntimeTests.runAll()
        if storagePassed && jsRtPassed then 0 else 1
    else
        App.BrowserApp.run argv

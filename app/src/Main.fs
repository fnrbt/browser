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

// The worker reports only a serialized result; its stdout and stderr remain complete
// bounded on-disk diagnostics, not unbounded in-memory strings.
let private parseInteractiveResult (path: string) : App.EngineMeasurement.RunResult =
    let file = System.IO.FileInfo path
    if not file.Exists || file.Length = 0L || file.Length > 16L * 1024L * 1024L then
        failwithf "Worker result missing, empty, or larger than 16 MiB: %s" path
    let root =
        match Rbt.Stdlib.Json.parse (System.IO.File.ReadAllText path) with
        | Ok v -> v
        | Error err -> failwithf "Invalid interactive worker JSON %s: %s" path err
    let property element name =
        match Rbt.Stdlib.Json.tryProp name element with
        | Some v -> v
        | None -> failwithf "Missing JSON property '%s' in %s" name path
    let text element name =
        match Rbt.Stdlib.Json.tryString (property element name) with
        | Some s -> s
        | None -> failwithf "Expected string property '%s' in %s" name path
    let number element name =
        match Rbt.Stdlib.Json.tryFloat (property element name) with
        | Some n -> n
        | None -> failwithf "Expected number property '%s' in %s" name path
    let integer element name =
        match Rbt.Stdlib.Json.tryInt64 (property element name) with
        | Some n -> n
        | None -> failwithf "Expected integer property '%s' in %s" name path
    let strings element name =
        match Rbt.Stdlib.Json.tryStringList (property element name) with
        | Some xs -> List.toArray xs
        | None -> failwithf "Expected string array property '%s' in %s" name path
    let arr element name =
        match Rbt.Stdlib.Json.tryArray (property element name) with
        | Some xs -> xs
        | None -> failwithf "Expected array property '%s' in %s" name path
    let samples =
        arr root "Samples"
        |> List.map (fun sample ->
            let checkpoint = property sample "Checkpoint"
            let checkpoint: App.EngineMeasurement.Checkpoint =
                { Display = text checkpoint "Display"
                  Pixels = text checkpoint "Pixels"
                  Title = text checkpoint "Title"
                  ContentWidth = number checkpoint "ContentWidth"
                  ContentHeight = number checkpoint "ContentHeight"
                  Background = text checkpoint "Background"
                  ShellEffects = strings checkpoint "ShellEffects" }
            let item: App.EngineMeasurement.Sample =
                { Phase = text sample "Phase"
                  ElapsedMs = number sample "ElapsedMs"
                  ParentManagedAllocatedBytes = integer sample "ParentManagedAllocatedBytes"
                  ChildManagedAllocatedBytes = integer sample "ChildManagedAllocatedBytes"
                  MinorCollections = integer sample "MinorCollections"
                  FullCollections = integer sample "FullCollections"
                  Buckets =
                      arr sample "Buckets"
                      |> List.map (fun b ->
                          ({ Name = text b "Name"; Ms = number b "Ms"; Count = integer b "Count"; Bytes = integer b "Bytes" }
                           : App.EngineAttribution.Bucket))
                      |> List.toArray
                  Checkpoint = checkpoint }
            item)
        |> List.toArray
    { Scenario = text root "Scenario"; Samples = samples; Diagnostics = strings root "Diagnostics" }

let private runInteractiveWorker (scenarioName: string) (outputFile: string) =
    try
        let scenario =
            App.EngineMeasurement.scenarios()
            |> Array.find (fun scenario -> scenario.Name = scenarioName)
        // As a browser run at launch: the spare worker starts at process entry.
        if App.EngineMeasurement.spareMode () = "launch" then App.EngineVm.startSpareWorker ()
        Browser.EngineHost.install ()
        // All setup before this line is process/fixture startup, not first-frame work.
        printfn "ENGINE_INTERACTIVE_READY"
        System.Console.Out.Flush()
        let result = App.BrowserApp.runInteractiveMeasurement scenario
        let file = System.IO.Path.GetFullPath outputFile
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName file) |> ignore
        let staging = file + "." + System.Guid.NewGuid().ToString("N") + ".tmp"
        let json =
            let jStr s = Rbt.Stdlib.Json.String s
            let jNum n = Rbt.Stdlib.Json.Number n
            let jInt64 n = Rbt.Stdlib.Json.Number (float n)
            let jStrings xs = Rbt.Stdlib.Json.Array [ for s in xs -> jStr s ]
            Rbt.Stdlib.Json.stringify (
                Rbt.Stdlib.Json.Object [
                    "Scenario", jStr result.Scenario
                    "Samples", Rbt.Stdlib.Json.Array [
                        for sample in result.Samples ->
                            Rbt.Stdlib.Json.Object [
                                "Phase", jStr sample.Phase
                                "ElapsedMs", jNum sample.ElapsedMs
                                "ParentManagedAllocatedBytes", jInt64 sample.ParentManagedAllocatedBytes
                                "ChildManagedAllocatedBytes", jInt64 sample.ChildManagedAllocatedBytes
                                "MinorCollections", jInt64 sample.MinorCollections
                                "FullCollections", jInt64 sample.FullCollections
                                "Buckets", Rbt.Stdlib.Json.Array [
                                    for b in sample.Buckets ->
                                        Rbt.Stdlib.Json.Object [
                                            "Name", jStr b.Name
                                            "Ms", jNum b.Ms
                                            "Count", jInt64 b.Count
                                            "Bytes", jInt64 b.Bytes
                                        ]
                                ]
                                "Checkpoint", Rbt.Stdlib.Json.Object [
                                    "Display", jStr sample.Checkpoint.Display
                                    "Pixels", jStr sample.Checkpoint.Pixels
                                    "Title", jStr sample.Checkpoint.Title
                                    "ContentWidth", jNum sample.Checkpoint.ContentWidth
                                    "ContentHeight", jNum sample.Checkpoint.ContentHeight
                                    "Background", jStr sample.Checkpoint.Background
                                    "ShellEffects", jStrings sample.Checkpoint.ShellEffects
                                ]
                            ]
                    ]
                    "Diagnostics", jStrings result.Diagnostics
                ])
        if System.Text.Encoding.UTF8.GetByteCount json > 16 * 1024 * 1024 then
            failwithf "Interactive worker result exceeds 16 MiB: %s" scenarioName
        try
            System.IO.File.WriteAllText(staging, json)
            System.IO.File.Move(staging, file, true)
        finally
            if System.IO.File.Exists staging then System.IO.File.Delete staging
        App.EngineMeasurement.validateWorkload scenario result
        0
    with ex ->
        eprintfn "Interactive %s worker failed: %O" scenarioName ex
        1

/// The child's stdout and stderr to files; on stdout, the time from `started` to the first line
/// that is exactly each marker (ready, first frame).
let private captureWorkerPipe (input: System.IO.Stream) (path: string) (started: int64) (findMarkers: bool) =
    System.Threading.Tasks.Task.Run(fun () ->
        use output = new System.IO.FileStream(path, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write)
        let buffer = Array.zeroCreate<byte> 8192
        let markers =
            [| "ENGINE_INTERACTIVE_READY"; App.EngineMeasurement.FirstFrameMarker |]
            |> Array.map System.Text.Encoding.ASCII.GetBytes
        let mutable length = 0L
        let mutable truncated = false
        let found: float option[] = Array.create markers.Length None
        // Per marker: how much of it the line matched so far (-1: not this marker).
        let prefixes = Array.zeroCreate<int> markers.Length
        let mutable count = input.Read(buffer, 0, buffer.Length)
        while count > 0 do
            if findMarkers then
                for index in 0 .. count - 1 do
                    let b = buffer.[index]
                    for m in 0 .. markers.Length - 1 do
                        let marker = markers.[m]
                        if b = 10uy then
                            if prefixes.[m] = marker.Length && found.[m].IsNone then
                                found.[m] <- Some (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds)
                            prefixes.[m] <- 0
                        elif b <> 13uy && prefixes.[m] >= 0 then
                            if prefixes.[m] < marker.Length && b = marker.[prefixes.[m]] then
                                prefixes.[m] <- prefixes.[m] + 1
                            else
                                prefixes.[m] <- -1
            let writable = int (max 0L (min (int64 count) (8L * 1024L * 1024L - length)))
            if writable > 0 then output.Write(buffer, 0, writable)
            length <- length + int64 writable
            if writable < count then truncated <- true
            count <- input.Read(buffer, 0, buffer.Length)
        truncated, found)

let private runInteractiveChild (scenario: App.EngineMeasurement.Scenario) outputDir runId =
    let prefix = scenario.Name + "-" + runId
    let resultPath = System.IO.Path.Combine(outputDir, prefix + ".json")
    let stdoutPath = System.IO.Path.Combine(outputDir, prefix + ".stdout.log")
    let stderrPath = System.IO.Path.Combine(outputDir, prefix + ".stderr.log")
    let assembly = System.Reflection.Assembly.GetExecutingAssembly().Location
    let start = System.Diagnostics.ProcessStartInfo("dotnet")
    for arg in [ assembly; "--engine-interactive-worker"; scenario.Name; resultPath ] do
        start.ArgumentList.Add arg
    start.UseShellExecute <- false
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true
    use child = new System.Diagnostics.Process(StartInfo = start)
    let started = System.Diagnostics.Stopwatch.GetTimestamp()
    App.EngineAttribution.StartLog.mark "harness" "child-spawn"
    if not (child.Start()) then failwithf "Could not start %s worker" scenario.Name
    let stdout = captureWorkerPipe child.StandardOutput.BaseStream stdoutPath started true
    let stderr = captureWorkerPipe child.StandardError.BaseStream stderrPath started false
    if not (child.WaitForExit(600000)) then
        try child.Kill(true) with _ -> ()
        if not (child.WaitForExit(5000)) then
            failwithf "%s worker could not be reaped after timeout; logs: %s %s" scenario.Name stdoutPath stderrPath
        failwithf "%s worker timed out after 600 seconds; logs: %s %s" scenario.Name stdoutPath stderrPath
    let totalMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds
    let stdoutTruncated, markers = stdout.GetAwaiter().GetResult()
    let stderrTruncated, _ = stderr.GetAwaiter().GetResult()
    if stdoutTruncated || stderrTruncated then
        failwithf "%s worker output exceeded the 8 MiB per-stream bound: %s %s" scenario.Name stdoutPath stderrPath
    if child.ExitCode <> 0 then
        failwithf "%s worker exited %d; logs: %s %s" scenario.Name child.ExitCode stdoutPath stderrPath
    let marker index name =
        match markers.[index] with
        | Some elapsed -> elapsed
        | None -> failwithf "%s worker did not emit %s marker; logs: %s" scenario.Name name stdoutPath
    let readyMs = marker 0 "ready"
    let firstFrameMs = marker 1 "first-frame"
    let result = parseInteractiveResult resultPath
    App.EngineMeasurement.validateWorkload scenario result
    result, readyMs, firstFrameMs, totalMs

let private interactiveCategory phase =
    if phase = "open-to-first-frame" then "open-to-first-frame"
    elif phase.StartsWith("cached-", System.StringComparison.Ordinal) then "cached-repaint"
    elif phase.StartsWith("narrow-", System.StringComparison.Ordinal)
      || phase.StartsWith("wide-", System.StringComparison.Ordinal) then "relayout"
    elif phase.StartsWith("timer-", System.StringComparison.Ordinal) then "timer-to-frame"
    elif phase.StartsWith("resource-", System.StringComparison.Ordinal) then "resource-ready-to-frame"
    else "input-to-frame"

/// Attribution group of a bucket name (App.EngineAttribution prefixes); None = nested detail, not summed.
let private attributionGroup (name: string) =
    let starts (prefix: string) = name.StartsWith(prefix, System.StringComparison.Ordinal)
    if starts "detail." then None
    elif starts "worker." then Some "1 worker execution"
    elif starts "native." then Some "2 native round trips"
    elif starts "transport." then Some "3 transport"
    elif starts "parent." || starts "coord." || starts "ui." || starts "harness." then Some "4 parent/UI"
    else Some "5 other"

let private percentile (sorted: float array) rank =
    sorted.[int (System.Math.Ceiling(float sorted.Length * rank)) - 1]

let private writeAttributionSummary (rows: System.Collections.Generic.List<string>) (categories: (string * App.EngineMeasurement.Sample array) array) =
    let add format = Printf.ksprintf rows.Add format
    let stats (values: float array) =
        let sorted = Array.sort values
        sprintf "%8.3f %8.3f %8.3f" (Array.average values) (percentile sorted 0.5) (percentile sorted 0.95)
    let groups = [ "1 worker execution"; "2 native round trips"; "3 transport"; "4 parent/UI"; "5 other" ]
    let groupValues (samples: App.EngineMeasurement.Sample array) group =
        samples |> Array.map (fun sample ->
            sample.Buckets |> Array.sumBy (fun b -> if attributionGroup b.Name = Some group then b.Ms else 0.0))
    let unaccounted (samples: App.EngineMeasurement.Sample array) =
        samples |> Array.map (fun sample ->
            sample.ElapsedMs - (sample.Buckets |> Array.sumBy (fun b -> if (attributionGroup b.Name).IsSome then b.Ms else 0.0)))
    add ""
    add "Cost attribution per phase category (ms per sample: mean / median / p95). Groups 1-5 plus 'unaccounted' sum to"
    add "elapsed per sample; detail.* rows are nested inside another bucket and not summed. Bucket rows also show the mean"
    add "count per sample and mean bytes per sample (payload+header for transport, request+response for native, worker-thread"
    add "managed allocation for worker segments). Cross-process intervals use CLOCK_MONOTONIC Stopwatch timestamps."
    for name, samples in categories do
        add ""
        add "  %s (n=%d)                          mean   median      p95" name samples.Length
        for group in groups do
            let values = groupValues samples group
            if Array.exists (fun x -> x <> 0.0) values then
                add "    %-28s %s" group (stats values)
        add "    %-28s %s" "unaccounted" (stats (unaccounted samples))
        add "    %-28s %s" "elapsed" (stats (samples |> Array.map (fun s -> s.ElapsedMs)))
        let names =
            samples |> Array.collect (fun s -> s.Buckets |> Array.map (fun b -> b.Name)) |> Array.distinct
            |> Array.sortBy (fun n -> (match attributionGroup n with Some g -> g | None -> "6 detail"), n)
        if names.Length > 0 then
            add "    Buckets:                                        mean   median      p95   count/sample  bytes/sample"
            for bucket in names do
                let values = samples |> Array.map (fun s -> s.Buckets |> Array.sumBy (fun b -> if b.Name = bucket then b.Ms else 0.0))
                let count = samples |> Array.averageBy (fun s -> s.Buckets |> Array.sumBy (fun b -> if b.Name = bucket then float b.Count else 0.0))
                let bytes = samples |> Array.averageBy (fun s -> s.Buckets |> Array.sumBy (fun b -> if b.Name = bucket then float b.Bytes else 0.0))
                add "      %-40s %s %10.1f %13.0f" bucket (stats values) count bytes

let private interactiveSummary (result: App.EngineMeasurement.RunResult) =
    let rows = System.Collections.Generic.List<string>()
    let add format = Printf.ksprintf rows.Add format
    add "Managed allocation is process-wide .NET allocated-byte delta; it is NOT VM heap allocation."
    add "Startup-to-ready and process-total above are diagnostics only, NOT first-frame timings."
    add "Frame budget reference: 60 Hz = 16.667 ms."
    add ""
    add "VM/%s samples (ms, process-wide managed allocated bytes, VM minor/full collection deltas):" result.Scenario
    for sample in result.Samples do
        add "  %-26s %9.3f ms  %12d parent / %12d child managed bytes  %5d/%5d collections"
            sample.Phase sample.ElapsedMs sample.ParentManagedAllocatedBytes sample.ChildManagedAllocatedBytes sample.MinorCollections sample.FullCollections
    for diagnostic in result.Diagnostics do add "  diagnostic: %s" diagnostic
    add ""
    add "Phase distributions: median / p95 / max (ms):"
    let categories = result.Samples |> Array.groupBy (fun sample -> interactiveCategory sample.Phase)
    for category, samples in categories do
        let times = samples |> Array.map (fun sample -> sample.ElapsedMs) |> Array.sort
        let p50, p95, maxMs = percentile times 0.5, percentile times 0.95, times.[times.Length - 1]
        add "  %-26s n=%2d  %8.3f / %8.3f / %8.3f" category times.Length p50 p95 maxMs
        if category = "input-to-frame" || category = "cached-repaint" then
            add "    16.667 ms p95/max reference: %s/%s"
                (if p95 <= 16.667 then "within" else "over") (if maxMs <= 16.667 then "within" else "over")
    writeAttributionSummary rows categories
    String.concat System.Environment.NewLine rows

let private runInteractiveParent outputDir =
    try
        let directory = System.IO.Path.GetFullPath outputDir
        System.IO.Directory.CreateDirectory directory |> ignore
        let runId = System.Guid.NewGuid().ToString("N")
        let scenarios = App.EngineMeasurement.scenarios()
        for scenario in scenarios do
            let vm, readyMs, firstFrameMs, totalMs = runInteractiveChild scenario directory runId
            let report =
                sprintf "PASS: VM %s workload validated.%s" scenario.Name System.Environment.NewLine
                + sprintf "Child startup-to-ready: %.3f ms; child process-total: %.3f ms.%s"
                    readyMs totalMs System.Environment.NewLine
                + sprintf "Child spawn-to-first-frame (with process start-up, spare mode %s): %.3f ms.%s"
                    (App.EngineMeasurement.spareMode ()) firstFrameMs System.Environment.NewLine
                + interactiveSummary vm
            let reportPath = System.IO.Path.Combine(directory, scenario.Name + "-" + runId + ".report.txt")
            System.IO.File.WriteAllText(reportPath, report)
            printfn "%s" report
            printfn "Report: %s" reportPath
        0
    with ex ->
        eprintfn "Interactive measurement failed (correctness or worker failure): %O" ex
        1

/// Memory of one process from /proc/<pid>/smaps (kB): the whole process, the
/// executable mappings of snapshot files (the shared code image), and the
/// executable memfd JIT segments (private code; all of the code when the image
/// is not shared).
type private SmapsTotals =
    { Rss: int64; Pss: int64; Private: int64
      ImageMappings: int; ImageSize: int64; ImageRss: int64; ImagePss: int64; ImageSharedClean: int64; ImagePrivate: int64
      JitRss: int64; JitPss: int64 }

let private readSmaps (pid: int) : SmapsTotals =
    let lines = System.IO.File.ReadAllLines(sprintf "/proc/%d/smaps" pid)
    let mutable t =
        { Rss = 0L; Pss = 0L; Private = 0L; ImageMappings = 0; ImageSize = 0L; ImageRss = 0L; ImagePss = 0L
          ImageSharedClean = 0L; ImagePrivate = 0L; JitRss = 0L; JitPss = 0L }
    let mutable kind = 0 // 0 other, 1 snapshot image, 2 JIT memfd
    for line in lines do
        let parts = line.Split([| ' ' |], System.StringSplitOptions.RemoveEmptyEntries)
        if parts.Length >= 5 && parts.[0].Contains("-") && not (parts.[0].EndsWith(":")) then
            let perms = parts.[1]
            let path = if parts.Length >= 6 then System.String.Join(" ", parts.[5..]) else ""
            kind <-
                if perms.Contains("x") && path.EndsWith(".snap") then 1
                elif perms.Contains("x") && path.StartsWith("/memfd:jit") then 2
                else 0
            if kind = 1 then t <- { t with ImageMappings = t.ImageMappings + 1 }
        elif parts.Length >= 2 && parts.[0].EndsWith(":") then
            let v = match System.Int64.TryParse parts.[1] with | true, v -> v | _ -> 0L
            match parts.[0] with
            | "Rss:" ->
                t <- { t with Rss = t.Rss + v }
                if kind = 1 then t <- { t with ImageRss = t.ImageRss + v }
                if kind = 2 then t <- { t with JitRss = t.JitRss + v }
            | "Pss:" ->
                t <- { t with Pss = t.Pss + v }
                if kind = 1 then t <- { t with ImagePss = t.ImagePss + v }
                if kind = 2 then t <- { t with JitPss = t.JitPss + v }
            | "Private_Clean:" | "Private_Dirty:" ->
                t <- { t with Private = t.Private + v }
                if kind = 1 then t <- { t with ImagePrivate = t.ImagePrivate + v }
            | "Shared_Clean:" -> if kind = 1 then t <- { t with ImageSharedClean = t.ImageSharedClean + v }
            | "Size:" -> if kind = 1 then t <- { t with ImageSize = t.ImageSize + v }
            | _ -> ()
    t

/// Start N VM document workers at once (each opens and paints a small document),
/// then report each worker's memory from /proc/<pid>/smaps, for every N given.
let private runWorkerSharingMeasure (counts: int list) =
    let html = """<!doctype html><html><head><title>sharing</title></head><body style="margin:0">
        <p id="p">code sharing</p><script>document.getElementById('p').textContent='painted';</script></body></html>"""
    let await (work: System.Threading.Tasks.Task<'T>) = work.WaitAsync(System.TimeSpan.FromSeconds 120.0).GetAwaiter().GetResult()
    printfn "shared image: JS_SHARED_CODE_IMAGE=%s" (match System.Environment.GetEnvironmentVariable "JS_SHARED_CODE_IMAGE" with | null -> "(unset)" | v -> v)
    // Bare worker start-to-ready (spawn, runtime and snapshot load, readiness message), five times.
    let readyTimes =
        [ for _ in 1 .. 5 ->
            let clock = System.Diagnostics.Stopwatch.StartNew()
            let noNative = fun (_: byte[]) (_: System.Threading.CancellationToken) -> System.Threading.Tasks.Task.FromResult<byte[]>([||])
            let worker =
                App.EngineProcessSupervisor.Worker.StartAsync(noNative, System.TimeSpan.FromSeconds 60.0, System.TimeSpan.FromSeconds 60.0)
                |> await
            let ms = clock.Elapsed.TotalMilliseconds
            (worker :> System.IDisposable).Dispose()
            ms ]
    printfn "worker start-to-ready (ms): %s" (readyTimes |> List.map (sprintf "%.0f") |> String.concat " ")
    printfn "%-3s %-8s %9s %9s %9s | %4s %8s %8s %8s %12s %8s | %8s %8s"
        "N" "pid" "RSS" "PSS" "Private" "maps" "imgSize" "imgRss" "imgPss" "imgShrClean" "imgPriv" "jitRss" "jitPss"
    for n in counts do
        // Started one after the other, so each start-to-ready time (spawn, runtime and
        // snapshot load, readiness message) is measured alone.
        let started =
            [ for i in 1 .. n ->
                let clock = System.Diagnostics.Stopwatch.StartNew()
                let session =
                    App.EngineDocumentSession.Session.StartAsync(sprintf "https://example.invalid/share%d" i, html, 400.0, 300.0, 1.0)
                    |> await
                session, clock.Elapsed.TotalMilliseconds ]
        let sessions = started |> List.map fst
        printfn "%-3d worker start-to-open (spawn, snapshot load, document open; ms): %s" n (started |> List.map (snd >> sprintf "%.0f") |> String.concat " ")
        try
            for session in sessions do
                let frame = session.FrameAsync(400.0, 300.0, 1.0, 0.0, 0.0) |> await
                if frame.Title <> "sharing" then failwithf "unexpected title %s" frame.Title
            System.Threading.Thread.Sleep 500
            let rows = sessions |> List.map (fun session -> session.ProcessId, readSmaps session.ProcessId)
            for (pid, t) in rows do
                printfn "%-3d %-8d %9d %9d %9d | %4d %8d %8d %8d %12d %8d | %8d %8d"
                    n pid t.Rss t.Pss t.Private t.ImageMappings t.ImageSize t.ImageRss t.ImagePss t.ImageSharedClean t.ImagePrivate t.JitRss t.JitPss
            let avg f = (rows |> List.sumBy (fun (_, t) -> f t)) / int64 rows.Length
            printfn "%-3d %-8s %9d %9d %9d | %4s %8s %8d %8d %12d %8d | %8d %8d"
                n "mean" (avg (fun t -> t.Rss)) (avg (fun t -> t.Pss)) (avg (fun t -> t.Private)) "" ""
                (avg (fun t -> t.ImageRss)) (avg (fun t -> t.ImagePss)) (avg (fun t -> t.ImageSharedClean)) (avg (fun t -> t.ImagePrivate))
                (avg (fun t -> t.JitRss)) (avg (fun t -> t.JitPss))
        finally
            for session in sessions do (session :> System.IDisposable).Dispose()
    0

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private runWorkerEntry (argv: string[]) : int =
    Js.Asm.LinuxIpc.setParentDeathSigKill ()
    App.EngineAttribution.StartLog.mark "worker" "main"
    if App.EngineAttribution.StartLog.enabled then
        Js.Runtime.Snapshot.phaseProbe <- App.EngineAttribution.StartLog.mark "worker"
    if argv.Length <> 3 then
        eprintfn "Usage: browser %s PIPE SESSION" argv.[0]
        2
    else
        let code = ref 1
        let worker = System.Threading.Thread((fun () ->
            code.Value <-
                if argv.[0] = "--engine-script-worker" then App.DedicatedWorker.run argv.[1] argv.[2]
                else App.EngineDocumentWorker.run argv.[1] argv.[2]), 256 * 1024 * 1024)
        worker.Start()
        worker.Join()
        code.Value

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private runAppMain (argv: string[]) : int =
    App.EngineAttribution.StartLog.mark "main" "main"
    if App.EngineAttribution.StartLog.enabled then
        Js.Runtime.Snapshot.phaseProbe <- App.EngineAttribution.StartLog.mark "main"
    if argv.Length > 0 && argv.[0] = "--engine-compile-cold-wasm" then
        if argv.Length <> 3 then exit 2
        try App.EngineProcessSupervisor.ColdWasm.compile argv.[1] argv.[2]; exit 0
        with ex -> eprintfn "[wasm-compiler] %O" ex; exit 1
    if argv |> Array.exists (fun arg -> arg = "--engine" || arg.StartsWith("--engine=", System.StringComparison.Ordinal)) then
        eprintfn "The --engine option has been removed. The browser always runs pages in the VM."
        exit 2
    let longWasmFlag = "--vm-long-wasm-test"
    let longWasmTest = Array.contains longWasmFlag argv
    // --vm-inproc-wasm: the same preparation, compiled in this process (a development measurement).
    let inProcessCold = Array.contains "--vm-inproc-wasm" argv
    let argv = argv |> Array.map (fun value -> if value = "--vm-inproc-wasm" then "--vm-cold-wasm" else value)
    let coldFlag = "--vm-cold-wasm"
    let coldRequested = Array.contains coldFlag argv
    let browseIndex = if coldRequested then 3 else 1
    if (longWasmTest || coldRequested) &&
       (argv.Length < browseIndex + 2 || argv.[0] <> longWasmFlag ||
        argv.[browseIndex] <> "--browse" || Array.contains "--control" argv ||
        (argv |> Array.filter ((=) longWasmFlag)).Length <> 1 ||
        (coldRequested && (argv.[1] <> coldFlag || (argv |> Array.filter ((=) coldFlag)).Length <> 1))) then
        eprintfn "Usage: browser --vm-long-wasm-test [--vm-cold-wasm FILE | --vm-inproc-wasm FILE] --browse URL"
        exit 2
    let prepared =
        if not coldRequested then None
        elif inProcessCold then Some (App.EngineProcessSupervisor.ColdWasm.prepareInProcess argv.[2])
        else Some (App.EngineProcessSupervisor.ColdWasm.prepare argv.[2])
    use _releasePrepared = prepared |> Option.map (fun p -> p :> System.IDisposable) |> Option.toObj
    let argv = if longWasmTest then argv.[browseIndex..] else argv
    // A browser run keeps a document worker started ahead of navigation; tests and tools do not.
    // It starts first, before the shell's own start-up (the font store, the engine
    // image's validation, the window), which it then overlaps: starting a worker takes about two
    // seconds, most of a VM tab's open at launch.
    let keepSpare = argv.Length = 0 || argv.[0] = "--browse" || not (argv.[0].StartsWith "--")
    if argv.Length > 0 && argv.[0] = "--browse" && System.String.IsNullOrEmpty(System.Environment.GetEnvironmentVariable "BROWSER_OVERLAY_SCROLLBARS") then
        System.Environment.SetEnvironmentVariable("BROWSER_OVERLAY_SCROLLBARS", "1")
    if keepSpare then App.EngineVm.startSpareWorker ()
    if argv.Length > 0 && argv.[0] = "--engine-vm-wire-test" then
        if argv.Length <> 1 then
            eprintfn "Usage: browser --engine-vm-wire-test"
            exit 2
        exit (if App.Sim.EngineVmTests.runWireTests() then 0 else 1)
    if argv.Length > 0 && argv.[0] = "--engine-native-services-test" then
        if argv.Length <> 1 then
            eprintfn "Usage: browser --engine-native-services-test"
            exit 2
        exit (if App.Sim.EngineVmTests.runNativeServiceTests() then 0 else 1)
    if argv.Length > 0 && argv.[0] = "--engine-interactive-measure" then
        if argv.Length <> 2 then
            eprintfn "Usage: browser --engine-interactive-measure <output-dir>"
            exit 2
        exit (runInteractiveParent argv.[1])
    if argv.Length > 0 && argv.[0] = "--engine-interactive-worker" then
        if argv.Length <> 3 then
            eprintfn "Usage: browser --engine-interactive-worker <scenario> <output-file>"
            exit 2
        exit (runInteractiveWorker argv.[1] argv.[2])
    Browser.EngineHost.install ()
    if argv.Length > 0 && argv.[0] = "--engine-worker-sharing-measure" then
        // kB from /proc/<pid>/smaps for N concurrent VM document workers, per N given.
        let counts = if argv.Length > 1 then argv.[1..] |> Array.map int |> Array.toList else [ 1; 2; 4 ]
        exit (runWorkerSharingMeasure counts)
    if argv.Length > 0 && argv.[0] = "--engine-wasm-budget-test" then
        if argv.Length <> 1 then
            eprintfn "Usage: browser --engine-wasm-budget-test"
            exit 2
        exit (if App.Sim.EngineVmTests.runWasmWorkerBudgetTests() then 0 else 1)
    if argv.Length > 0 && argv.[0] = "--engine-document-worker-test" then
        if argv.Length <> 1 then
            eprintfn "Usage: browser --engine-document-worker-test"
            exit 2
        exit (if App.Sim.EngineVmTests.runWorkerTests() then 0 else 1)
    if argv.Length > 0 && argv.[0] = "--engine-video-playback-test" then
        if argv.Length <> 1 then
            eprintfn "Usage: browser --engine-video-playback-test"
            exit 2
        exit (if App.Sim.EngineVmTests.runVideoPlaybackTest() then 0 else 1)
    if argv.Length = 1 && argv.[0] = "--engine-video-capture-test" then
        exit (if App.Sim.EngineVmTests.runVideoCaptureTest() then 0 else 1)
    // Browser runs and the suites that drive pages use the VM; the JS engine's own suites and
    // tools (conformance, jsruntime, the GC gates, snapshots) need no page engine.
    let pageCommand =
        argv.Length = 0 || not (argv.[0].StartsWith "--")
        || (match argv.[0] with
            | "--browse" | "--webtest" | "--test" | "--dom-fixture-test" | "--webfont-async-test" -> true
            | a -> a.StartsWith "--chrome-" || a.StartsWith "--dombridge-")
    if pageCommand then App.EngineVm.configureVm ()
    // Test runners (and their probes and diagnostics) run under the execution
    // budget: a script past it ends the process with exit 124. The browser
    // (headed, --browse, --webtest) never does.
    let testRunner =
        argv.Length > 0
        && (argv.[0] = "--test" || argv.[0].EndsWith "-test" || argv.[0].EndsWith "-probe"
            || argv.[0].EndsWith "-diag" || argv.[0] = "--suspend-conformance-dump")
    if testRunner then Js.Program.enableExecutionBudget ()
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
        for var in [ "JS_HEAP_SIZE_MB"; "JS_GC_NURSERY_KB"; "JS_GC_STRESS"; "JS_GC_STRESS_FULL"; "JS_GC_POISON"
                     "JS_SNAPSHOT_LOAD"; "JS_SNAPSHOT_SAVE"; "JS_SNAPSHOT_AUTO"; "JS_SNAPSHOT_ALLOW_STALE"; "JS_SNAPSHOT_REQUIRED" ] do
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
    elif argv.Length > 0 && argv.[0] = "--clr-compat" then
        App.ClrCompat.runCompat (argv |> Array.toList |> List.tail)
    elif argv.Length > 0 && argv.[0] = "--clr-render" then
        App.ClrCompat.runRender (argv |> Array.toList |> List.tail)
    elif argv.Length > 0 && argv.[0] = "--sim-test" then
        // The sim suite alone (ENGINE_DIFF_DUMP=<dir> also writes its documents as oracle cases).
        if App.Sim.SimTests.runAll () then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--test262" then
        App.Sim.Test262Runner.runSupervisor (argv |> Array.toList |> List.tail)
    elif argv.Length > 0 && argv.[0] = "--test262-worker" then
        App.Sim.Test262Runner.runWorker (argv |> Array.toList |> List.tail)
    elif argv.Length > 0 && argv.[0] = "--test262-report" then
        App.Sim.Test262Runner.runReport (argv |> Array.toList |> List.tail)
    elif argv.Length > 0 && argv.[0] = "--suspend-conformance-test" then
        if App.Sim.SuspendConformanceTests.runAll() then 0 else 1
    elif argv.Length > 1 && argv.[0] = "--suspend-conformance-dump" then
        App.Sim.SuspendConformanceTests.dumpCases argv.[1]
        0
    elif argv.Length > 0 && argv.[0] = "--jsruntime-test" then
        if App.Sim.JsRuntimeTests.runAll() then 0 else 1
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
    elif argv.Length = 2 && argv.[0] = "--engine-vm-dom-test" && argv.[1] = "canvas" then
        if App.Sim.EngineVmTests.runCanvas() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--engine-vm-dom-test" then
        let bindings = App.Sim.EngineVmTests.runDomBindings()
        let events = App.Sim.EngineVmTests.runDomEvents()
        let forms = App.Sim.EngineVmTests.runFormSubmission()
        let controls = App.Sim.EngineVmTests.runFormControls()
        if bindings && events && forms && controls then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--rjs-installer-test" then
        if App.Sim.RjsInstallerTests.runAll() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--indexeddb-test" then
        if App.Sim.IndexedDbTests.run() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--engine-vm-sibling-test" then
        if App.Sim.EngineVmTests.runSiblingWalks() then 0 else 1
    elif argv.Length > 0 && argv.[0] = "--engine-vm-lifecycle-test" then
        let ok =
            if argv.Length <> 2 then App.Sim.EngineVmTests.run()
            else
                match argv.[1] with
                | "location" -> App.Sim.EngineVmTests.runLocationComponents()
                | "dynamic-import" -> App.Sim.EngineVmTests.runDynamicModuleImport()
                | "keyboard-target" -> App.Sim.EngineVmTests.runKeyboardTarget()
                | "pointer-drag" -> App.Sim.EngineVmTests.runPointerDrag()
                | "device-pixel-ratio" -> App.Sim.EngineVmTests.runDevicePixelRatio()
                | "canvas-pixels" -> App.Sim.EngineVmTests.runCanvasPixels()
                | "crypto" -> App.Sim.EngineVmTests.runCrypto()
                | "font-loading" -> App.Sim.EngineVmTests.runFontLoading()
                | _ -> App.Sim.EngineVmTests.run()
        if ok then 0 else 1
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
    elif argv.Length = 1 && argv.[0] = "--chrome-shell-test" then
        if App.Sim.ChromeTests.runChromeShellOnly() then 0 else 1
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
    elif argv.Length > 0 && argv.[0] = "--platform-caps-test" then
        try
            Platform.PlatformHost.setSystemClipboardEnabled false
            Platform.PlatformHost.resetEnv ()
            let env = Platform.PlatformHost.current ()
            let failIf cond msg = if cond then failwith msg
            failIf env.Net.IsNone "missing Net cap"
            failIf env.Trust.IsNone "missing Trust cap"
            failIf env.Fonts.IsNone "missing Fonts cap"
            failIf env.Powerbox.IsNone "missing Powerbox cap"
            failIf env.Clipboard.IsNone "missing Clipboard cap"
            failIf env.ClockEntropy.IsNone "missing ClockEntropy cap"
            failIf env.Portal.IsNone "missing Portal cap"
            failIf env.GpuSurface.IsNone "missing GpuSurface cap"
            Platform.PlatformHost.writeClipboard "rbt-platform-smoke"
            let gotClip = Platform.PlatformHost.tryReadClipboard ()
            failIf (gotClip <> Some "rbt-platform-smoke") (sprintf "clipboard round-trip mismatch: %A" gotClip)
            let t0 = Platform.PlatformHost.monotonicNs ()
            let t1 = Platform.PlatformHost.monotonicNs ()
            failIf (t1 < t0) "monotonic clock moved backwards"
            failIf (Platform.PlatformHost.wallUnixMs () <= 0L) "wallUnixMs <= 0"
            let rng = Array.zeroCreate<byte> 32
            Platform.PlatformHost.fillRandom rng 0 rng.Length
            failIf (rng |> Array.forall ((=) 0uy)) "fillRandom produced all zeroes"
            // Verify RbtOsBrowserHost adapters over IPlatformEnv
            let _connector = Platform.RbtOsBrowserHost.rawTcpConnectorFromNetCap env.Net.Value
            let mutable lastTitle = ""
            let win = Platform.RbtOsBrowserHost.browserWindowFromGpuSurface env.GpuSurface.Value (fun t -> lastTitle <- t)
            let rgba = Array.zeroCreate<byte> (4 * 4 * 4)
            win.PresentRgba rgba 4 4 16
            win.SetTitle("ok")
            failIf (lastTitle <> "ok") "browserWindowFromGpuSurface SetTitle failed"
            // Verify WebGL2/WebGPU IGpuDevice factory injection hooks
            App.BrowserWebGl.setDeviceFactory (fun () -> Error "injected")
            App.BrowserWebGl.resetDeviceFactory ()
            App.BrowserWebGpu.setDeviceFactory (fun () -> Error "injected")
            App.BrowserWebGpu.resetDeviceFactory ()
            printfn "PASS platform-caps-test"
            0
        with ex ->
            eprintfn "FAIL platform-caps-test: %s" ex.Message
            1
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
        App.BrowserApp.run argv longWasmTest (prepared |> Option.map (fun p -> p.Descriptor))

[<EntryPoint>]
let main argv =
    if argv.Length > 0 && (argv.[0] = "--engine-document-worker" || argv.[0] = "--engine-script-worker") then
        runWorkerEntry argv
    else
        runAppMain argv

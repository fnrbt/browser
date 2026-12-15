// One process per build/run. PROBE_APP selects its App.dll and sibling engine snapshot.
// HOME contains a private copy of the same .cache/browser-browser recording for each run.
// tools/site-replay-gate.py prepares and checks the private recording and isolates the network.
open System
open System.IO
open System.Diagnostics
open System.Runtime.Loader
open System.Threading.Tasks

let dir = Path.GetFullPath(Environment.GetEnvironmentVariable "PROBE_APP")
let ctx = new AssemblyLoadContext("react-replay")
ctx.add_Resolving(fun self name -> let p = Path.Combine(dir,name.Name+".dll") in if File.Exists p then self.LoadFromAssemblyPath p else null)
ctx.LoadFromAssemblyPath(Path.Combine(dir,"FSharp.Core.dll")) |> ignore
let session = (ctx.LoadFromAssemblyPath(Path.Combine(dir,"App.dll"))).GetType("App.EngineDocumentSession+Session",true)
let awaitResult (v:obj) = (v :?> Task).GetAwaiter().GetResult(); v.GetType().GetProperty("Result").GetValue(v)
let run () =
    if Environment.GetEnvironmentVariable "BROWSER_HTTP_CACHE_MODE" <> "offline" then failwith "requires offline cache mode"
    let site, expectedTitle, width =
        match Environment.GetEnvironmentVariable "REPLAY_SITE" with
        | null | "react" -> "react", "Quick Start", 1024.
        | "github" -> "github", "torvalds/linux", 1280. // Desktop navigation, even with a scrollbar.
        | "guardian" -> "guardian", "from the Guardian", 1024.
        | unknown -> failwithf "unknown replay site: %s" unknown
    let url = if site = "react" then "https://react.dev/learn" else Environment.GetEnvironmentVariable "REPLAY_URL"
    let probeFile = if site = "react" then "react-replay-theme.js" else "site-replay-menu.js"
    let probe = File.ReadAllText(Path.Combine(__SOURCE_DIRECTORY__, probeFile))
    let clock = Stopwatch.StartNew()
    let html = File.ReadAllText(Environment.GetEnvironmentVariable "FROZEN_HTML")
    use doc = session.GetMethod("StartAsync").Invoke(null,[|box url;html;width;720.;1.;null;null;null;null|]) |> awaitResult :?> IDisposable
    // Read the document worker, not the FSI/shell process or its children combined.
    let memory =
        if Environment.GetEnvironmentVariable "REACT_REPLAY_MEMORY" = "1" then
            let pid = unbox<int>(session.GetProperty("ProcessId").GetValue(doc))
            fun phase ->
                use worker = Process.GetProcessById(pid)
                printfn "MEMORY %s rss_KiB=%d peak_RSS_KiB=%d" phase (worker.WorkingSet64/1024L) (worker.PeakWorkingSet64/1024L)
        else ignore
    let trace = Environment.GetEnvironmentVariable "REACT_REPLAY_TRACE" = "1"
    let attr = session.Assembly.GetType("App.EngineAttribution",true)
    let buckets phase =
        if trace then
            let acc = attr.GetProperty("parent").GetValue(null)
            let rows = acc.GetType().GetMethod("Take").Invoke(acc,[||]) :?> System.Collections.IEnumerable
            for row in rows do
                let get field = row.GetType().GetProperty(field).GetValue(row)
                printfn "BUCKET %s %s %.3f %d %d" phase (unbox<string>(get "Name")) (unbox<float>(get "Ms")) (unbox<int64>(get "Count")) (unbox<int64>(get "Bytes"))
    let diagnostics phase =
        let lines = session.GetMethod("RuntimeDiagnosticsAsync").Invoke(doc,[||]) |> awaitResult :?> System.Collections.IEnumerable
        for line in lines do printfn "QUEUE %O" line
        buckets phase
    if trace then printfn "WORKER pid=%O" (session.GetProperty("ProcessId").GetValue(doc))
    let mark name = if trace then printfn "MARK %s %.3f" name clock.Elapsed.TotalMilliseconds
    buckets "open"
    let mutable done_ = false
    let mutable i = 0
    let mutable stage = "start"
    let mutable last = ""
    let mutable rendered = false
    let mutable pageError = None
    let mutable missingResponse = None
    while not done_ && i < 16 do
        let method = if i=0 then "FrameAsync" else "PumpFrameAsync"
        let phase = method + string i
        mark (phase + ".begin")
        let frame = session.GetMethod(method).Invoke(doc,[|box width;706.;1.;0.;0.|]) |> awaitResult
        let frameMs = clock.Elapsed.TotalMilliseconds
        mark (phase + ".end")
        buckets phase
        let get field = frame.GetType().GetProperty(field).GetValue(frame)
        let title = string (get "Title")
        let height = unbox<float>(get "ContentHeight")
        let glyphs = (get "Ops" :?> System.Collections.IEnumerable) |> Seq.cast<obj> |> Seq.filter (fun op -> op.GetType().Name="DrawGlyphs") |> Seq.length
        // All three documents are long, text-heavy pages. Reject shells and error screens,
        // including a page that disappears after hydration or the first click.
        let useful = title.Contains(expectedTitle) && glyphs >= 100 && height > 706.
        if not useful then
            last <- sprintf "title=%s glyph_ops=%d height=%.0f" title glyphs height
            if rendered then failwithf "%s lost content at frame %d: %s" site i last
        elif not rendered then
            rendered <- true
            printfn "SSR frame_ms=%.2f glyph_ops=%d title=%s" frameMs glyphs title
            memory "first-frame"
            if trace then
                let prop name = session.GetProperty(name).GetValue(doc)
                printfn "FIRST pending=%O wake=%O ready=%O" (prop "HasPendingWork") (prop "NextWakeDelayMs") (get "Ready")
                diagnostics "diagnostics"
        if rendered then
            let probePhase = "probe" + string i
            mark (probePhase + ".begin")
            if site = "react" then
                // Retain the original Quick Start measurement and javascript: URL probe.
                (session.GetMethod("NavigateJavascriptAsync").Invoke(doc,[|box ("javascript:void("+probe+")")|]) :?> Task).GetAwaiter().GetResult()
                last <- "router readiness and theme round trip not verified"
            else
                let source = sprintf "%s('%s','%s')" probe site stage
                last <- session.GetMethod("EvaluateStringAsync").Invoke(doc,[|box source|]) |> awaitResult :?> string
                if last = "" || last.StartsWith("evaluation failed:") then failwithf "%s probe failed: %s" site last
                match stage, last with
                | "start", "opening" -> stage <- "opening"
                | "opening", "closing" -> stage <- "closing"
                | "closing", "done" -> done_ <- true
                | _ -> ()
                printfn "PROBE %s frame=%d elapsed_ms=%.2f result=%s" site i clock.Elapsed.TotalMilliseconds last
            mark (probePhase + ".end")
            buckets probePhase
        let messages = session.GetProperty("ConsoleDiagnostics").GetValue(doc) :?> System.Collections.IEnumerable |> Seq.cast<string>
        // Keep exercising the page after an exception so one run reports both outcomes.
        for message in messages do
            if message.StartsWith("Uncaught (in promise) TypeError: HTTP cache miss in BROWSER_HTTP_CACHE_MODE=offline for ") then
                if missingResponse.IsNone then missingResponse <- Some message
            elif pageError.IsNone && (message.StartsWith("Uncaught ") || message.Contains("client-side exception")) then
                pageError <- Some message
        if site = "react" then
            done_ <- messages |> Seq.exists(fun s -> s.Contains("QUICKSTART-INTERACTIVE true Quick Start") && s.EndsWith("true"))
        if done_ then
            printfn "READY interaction_ms=%.2f frame=%d" clock.Elapsed.TotalMilliseconds i
            memory "interaction"
        else
            mark "sleep.begin"
            Threading.Thread.Sleep 80
            mark "sleep.end"
        i <- i+1
    if trace then diagnostics "final-diagnostics"
    if not done_ || pageError.IsSome || missingResponse.IsSome then
        failwithf "%s: %d frames, rendered=%b interactive=%b stage=%s probe=%s error=%s missingResponse=%s" site i rendered done_ stage last (defaultArg pageError "none") (defaultArg missingResponse "none")
Task.Run(Action(run)).GetAwaiter().GetResult()

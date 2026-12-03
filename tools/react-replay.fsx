// One process per build/run. PROBE_APP selects its App.dll and sibling engine snapshot.
// HOME contains a private copy of the same .cache/browser-browser recording for each run.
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
    let probe = File.ReadAllText(Path.Combine(__SOURCE_DIRECTORY__, "react-replay-theme.js"))
    let clock = Stopwatch.StartNew()
    let html = File.ReadAllText(Environment.GetEnvironmentVariable "FROZEN_HTML")
    use doc = session.GetMethod("StartAsync").Invoke(null,[|box "https://react.dev/learn";html;1024.;720.;1.;null;null;null|]) |> awaitResult :?> IDisposable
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
                printfn "BUCKET %s %s %.3f %d" phase (unbox<string>(get "Name")) (unbox<float>(get "Ms")) (unbox<int64>(get "Count"))
    let mark name = if trace then printfn "MARK %s %.3f" name clock.Elapsed.TotalMilliseconds
    buckets "open"
    let mutable done_ = false
    let mutable i = 0
    while not done_ && i < 10 do
        let method = if i=0 then "FrameAsync" else "PumpFrameAsync"
        let phase = method + string i
        mark (phase + ".begin")
        let frame = session.GetMethod(method).Invoke(doc,[|box 1024.;706.;1.;0.;0.|]) |> awaitResult
        let frameMs = clock.Elapsed.TotalMilliseconds
        mark (phase + ".end")
        buckets phase
        if i=0 then
            let get field = frame.GetType().GetProperty(field).GetValue(frame)
            let glyphs = (get "Ops" :?> System.Collections.IEnumerable) |> Seq.cast<obj> |> Seq.filter (fun op -> op.GetType().Name="DrawGlyphs") |> Seq.length
            let title = string (get "Title")
            if not (title.Contains "Quick Start") || glyphs=0 then failwithf "not a useful SSR frame: %s, %d glyph ops" title glyphs
            printfn "SSR frame_ms=%.2f glyph_ops=%d title=%s" frameMs glyphs title
            memory "first-frame"
            if trace then
                let prop name = session.GetProperty(name).GetValue(doc)
                printfn "FIRST pending=%O wake=%O ready=%O" (prop "HasPendingWork") (prop "NextWakeDelayMs") (get "Ready")
                let lines = session.GetMethod("RuntimeDiagnosticsAsync").Invoke(doc,[||]) |> awaitResult :?> System.Collections.IEnumerable
                for line in lines do printfn "QUEUE %O" line
                buckets "diagnostics"
        let probePhase = "probe" + string i
        mark (probePhase + ".begin")
        (session.GetMethod("NavigateJavascriptAsync").Invoke(doc,[|box ("javascript:void("+probe+")")|]) :?> Task).GetAwaiter().GetResult()
        mark (probePhase + ".end")
        buckets probePhase
        let messages = session.GetProperty("ConsoleDiagnostics").GetValue(doc) :?> System.Collections.IEnumerable |> Seq.cast<string>
        if messages |> Seq.exists(fun s -> s.Contains("client-side exception")) then
            failwithf "frame %d page diagnostics:\n%s" i (String.concat "\n" messages)
        done_ <- messages |> Seq.exists(fun s -> s.Contains("QUICKSTART-INTERACTIVE true Quick Start") && s.EndsWith("true"))
        if done_ then
            printfn "READY interaction_ms=%.2f frame=%d" clock.Elapsed.TotalMilliseconds i
            memory "interaction"
        else
            mark "sleep.begin"
            Threading.Thread.Sleep 80
            mark "sleep.end"
        i <- i+1
    if not done_ then failwith "router readiness and theme round trip not verified"
Task.Run(Action(run)).GetAwaiter().GetResult()

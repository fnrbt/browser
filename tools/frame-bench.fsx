// After building app/App.fsproj with its engine image:
//   tools/heavy.sh -t 120 -m 4 bash tools/frame-bench.sh [all|scroll|jitter|canvas] [samples] &
// One persistent document worker per workload. Wall time from the document call
// through a completed CPU raster, not display cadence. No shell/UI, shell viewport
// culling, vsync or PNG encoding. Replay clock control and checks are outside timing.
#r "Rbt.Renderer.dll"
#r "Rbt.Html.Engine.dll"
#r "Engine.dll"
#r "Engine.Host.dll"
#r "App.dll"

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
open App.EngineDocumentSession
open Rbt.Renderer

let cases, count =
    let usage () = failwith "Usage: bash tools/frame-bench.sh [all|scroll|jitter|canvas] [samples]"
    let names = function
        | "all" -> [ "scroll"; "jitter"; "canvas" ]
        | ("scroll" | "jitter" | "canvas") as name -> [ name ]
        | _ -> usage ()
    match Array.tail (Environment.GetCommandLineArgs()) with
    | [||] -> names "all", 240
    | [| name |] -> names name, 240
    | [| name; n |] ->
        match Int32.TryParse n with
        | true, samples when samples > 0 && samples <= 100000 -> names name, samples
        | _ -> usage ()
    | _ -> usage ()

let width, height, warmup = 800, 600, 12
let wait (task: Task<'T>) = task.GetAwaiter().GetResult()

let report name stage (samples: float[]) =
    Array.sortInPlace samples
    let rank percent = samples.[(percent * samples.Length + 99) / 100 - 1]
    let over hz = Array.sumBy (fun ms -> if ms > 1000.0 / hz then 1 else 0) samples
    printfn "%s %s_ms n=%d p50=%.3f p95=%.3f p99=%.3f max=%.3f over_60Hz=%d over_30Hz=%d"
        name stage samples.Length (rank 50) (rank 95) (rank 99) (Array.last samples) (over 60.) (over 30.)

let checkPixels name index offset (fb: Framebuffer) =
    let expect x y r g b =
        let color = Color.rgb (byte r) (byte g) (byte b)
        if not (App.Sim.ImageCompare.pixelMatches fb x y color 0) then
            failwithf "%s frame %d: pixel (%d,%d) expected rgb(%d,%d,%d), got %08x"
                name index x y r g b fb.Px.Span.[y * fb.W + x]
    if name <> "canvas" then
        // A half-row step changes at least one probe at each end of the viewport.
        for y in [ 8; 48; 528; 568 ] do
            let row = (offset + y) / 80
            expect 10 y (32 + (row * 17) % 192) 180 224
        expect 644 16 24 54 89
    else
        for x, y in [ 8, 8; 790, 8; 400, 300; 8, 590; 790, 590 ] do
            let phase = (y + index * 7) % 256
            expect x y ((x + phase) % 256) (x % 256) phase

let run name =
    let scroll = name <> "canvas"
    let page = if scroll then "scroll" else "canvas"
    let html = File.ReadAllText(Path.Combine(__SOURCE_DIRECTORY__, "../tests/bench/frame-" + page + ".html"))
    let clock = App.EngineVmInputs.ReplayInputs(0L, Seq.empty)
    let w, h = float width, float height
    use doc = Session.StartAsync("https://bench.invalid/" + name, html, w, h, 1., inputs = clock) |> wait
    let raster = Raster.create()
    let draw cached (frame: App.EngineVm.Frame) =
        let commands = Browser.RenderService.resolveScroll frame.ScrollX frame.ScrollY cached
        let transform = Matrix3x2.translate (-frame.ScrollX) (-frame.ScrollY)
        let bg = frame.Background
        Scene.render raster width height [ Cmd.Clear(Color.rgba bg.R bg.G bg.B bg.A); Cmd.Group(transform, 1., commands) ]

    let mutable first = doc.FrameAsync(w, h, 1., 0., 0.) |> wait
    let loading = Stopwatch.StartNew()
    while not first.Ready && loading.Elapsed.TotalSeconds < 10. do
        first <- doc.PumpFrameAsync(w, h, 1., 0., 0.) |> wait
    if not first.Ready then failwithf "%s did not become ready: %A" name doc.ConsoleDiagnostics
    if scroll && not (first.Ops |> List.exists (function Browser.DrawOp.DrawGlyphs _ -> true | _ -> false)) then
        failwith "Scroll page has no text to paint"
    // The ready frame may reuse a loading frame that we never rasterized.
    let mutable cached = Browser.RenderService.translateScrollable 1.0 first.Ops
    draw cached first |> checkPixels name 0 0

    let total = Array.zeroCreate<float> count
    let document = Array.zeroCreate<float> count
    let paint = Array.zeroCreate<float> count
    let mutable reused = 0
    for i = 1 to warmup + count do
        let offset =
            match name with
            | "jitter" -> height + (if i % 2 = 0 then 40 else -40)
            | "scroll" -> 40 * (120 - abs (i % 240 - 120))
            | _ -> 0
        if not scroll then
            clock.AdvanceTo(16L * int64 i)
            doc.AdvanceClockAsync(clock.NowMs).GetAwaiter().GetResult()
        if i = warmup + 1 then App.EngineAttribution.parent.Take() |> ignore
        let start = Stopwatch.GetTimestamp()
        let frame =
            if scroll then doc.FrameAsync(w, h, 1., 0., float offset) |> wait
            else doc.PumpFrameAsync(w, h, 1., 0., 0.) |> wait
        let received = Stopwatch.GetTimestamp()
        if not frame.OpsUnchanged then cached <- Browser.RenderService.translateScrollable 1.0 frame.Ops
        let fb = draw cached frame
        let finish = Stopwatch.GetTimestamp()
        if not frame.Ready || frame.ContentHeight < h + float offset then
            failwithf "%s frame %d not ready or outside content (height %.0f, offset %d)" name i frame.ContentHeight offset
        checkPixels name i offset fb
        if i > warmup then
            let j = i - warmup - 1
            total.[j] <- Stopwatch.GetElapsedTime(start, finish).TotalMilliseconds
            document.[j] <- Stopwatch.GetElapsedTime(start, received).TotalMilliseconds
            paint.[j] <- Stopwatch.GetElapsedTime(received, finish).TotalMilliseconds
            if frame.OpsUnchanged then reused <- reused + 1

    if not doc.ConsoleDiagnostics.IsEmpty then failwithf "%s page diagnostics: %A" name doc.ConsoleDiagnostics
    let buckets = App.EngineAttribution.parent.Take()
    let layouts = buckets |> Array.sumBy (fun b -> if b.Name = "worker.vm.frame.style-layout" then b.Count else 0L)
    doc.CloseAsync().GetAwaiter().GetResult()
    printfn "%s viewport=%dx%d warmup=%d frames_checked=%d display_list_reused=%d style_layout_calls=%d"
        name width height warmup count reused layouts
    report name "frame" total
    report name "document" document
    report name "translate_raster" paint

for name in cases do run name

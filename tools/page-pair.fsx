// Page rendering probe, compiled and run by tools/page-pair.sh, which compares two builds.
// It is built with --lib:"$app" and needs App's files beside the exe and App.runtimeconfig.json.
//   PagePair.exe CASEDIR                  write the synthetic dashboard, table and svg cases
//   PagePair.exe CASEDIR OUTDIR ROUNDS    measure every CASEDIR/*/page.html
// Round 0 is warmup and the pixel reference: its rows are printed, but are not for summaries.
// Every round opens a new document. Hashing, checks and JS evaluation are outside frame timing.
// Rows (tab separated): PAGEPAIR case round phase elapsed_ms ops attribution
//   attribution is name=ms/count/bytes, joined by semicolons, on whole-phase rows only.
// Every frame is one 1024x720 viewport at scale 1, not the whole page. Output per case:
//   OUTDIR/NAME.sha256      per phase, the SHA-256 of the viewport's raw framebuffer bytes (in
//                           native channel order), and the actual scroll offset
//   OUTDIR/NAME.first.bgra  the open frame: headerless 8-bit BGRA rows, top to bottom
#r "Rbt.Renderer.dll"
#r "Rbt.Html.Engine.dll"
#r "Engine.dll"
#r "Engine.Host.dll"
#r "App.dll"

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Threading.Tasks
open App.EngineDocumentSession
open Rbt.Renderer

// Viewport in CSS pixels; at scale 1 also the framebuffer size.
let width, height = 1024, 720
let w, h = float width, float height
let scrollTargets = [ "scroll1", 360.; "scroll2", 1080. ]
let wait (task: Task<'T>) = task.GetAwaiter().GetResult()
let now () = Stopwatch.GetTimestamp()
let between (a: int64) (b: int64) = Stopwatch.GetElapsedTime(a, b).TotalMilliseconds

// ---- Synthetic cases ----

let synthetic = [ "dashboard"; "table"; "svg" ]

// The mutable element, as it appears in the source of dashboard and table.
let marker cls text = sprintf "id=\"target\" class=\"%s\">%s<" cls text

// Initial class and text, then four cumulative states.
let mutations =
    dict [
        "dashboard",
        (("card", "Metric 1"),
         [ "card hot", "Metric 1"
           "card hot", "Revenue changed"
           "card cool", "Revenue changed"
           "card cool", "A longer label that needs to wrap over several lines inside its card" ])
        "table",
        (("cell", "Item 1"),
         [ "cell hot", "Item 1"
           "cell hot", "Changed"
           "cell cool", "Changed"
           "cell cool", "A longer label that changes the automatic column width" ]) ]

let page title css body =
    "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + title + "</title><style>"
    + css + "</style></head><body>" + body + "</body></html>"

let dashboardHtml () =
    let css =
        """body{margin:0;font:14px/20px sans-serif;background:#eef1f6;color:#223}
.grid{display:grid;grid-template-columns:repeat(4,1fr);gap:12px;padding:12px}
.card{display:flex;flex-direction:column;gap:6px;min-height:96px;padding:12px;background:#fff;border:1px solid #ccd3df;border-radius:8px;box-shadow:0 2px 4px rgba(20,30,60,.15)}
.card.hot{background:#ffd8c8;border-color:#c04020}
.card.cool{background:#c8e4ff;border-color:#2060b0}
.row{display:flex;justify-content:space-between;align-items:center}
.value{font-size:22px;line-height:28px;font-weight:bold}
.tag{padding:0 8px;border-radius:10px;background:#dff3e4;color:#17663a}
.bar{height:8px;border-radius:4px;background:linear-gradient(90deg,#3a7bd5,#8ad0f0)}"""
    let card i =
        let attrs = if i = 1 then marker "card" "Metric 1" else sprintf "class=\"card\">Metric %d<" i
        "<div " + attrs
        + sprintf "div class=\"row\"><span class=\"value\">%d</span><span class=\"tag\">+%d</span></div>" (i * 7919 % 10000) (i * 37 % 90)
        + sprintf "<div class=\"bar\" style=\"width:%dpx\"></div></div>" (40 + i * 53 % 160)
    page "Dashboard" css ("<div class=\"grid\">" + String.Join("\n", Seq.map card (seq { 1 .. 96 })) + "</div>")

let tableHtml () =
    let css =
        """body{margin:0;font:13px/18px sans-serif;color:#222}
table{border-collapse:collapse;width:1000px;margin:12px}
th,td{border:1px solid #c8ccd4;padding:4px 8px;text-align:left}
th{background:#334;color:#fff}
tr:nth-child(even) td{background:#f2f5fa}
td.num{text-align:right}
tr td.hot{background:#ffd060;color:#702000}
tr td.cool{background:#a0e0d0;color:#003040}"""
    let row i =
        let attrs = if i = 1 then marker "cell" "Item 1" else sprintf "class=\"cell\">Item %d<" i
        "<tr><td " + attrs
        + sprintf "/td><td>Group %c</td><td class=\"num\">%d</td><td class=\"num\">%d.%02d</td><td>%s</td><td>Note %d for this row</td></tr>"
            (char (int 'A' + i % 26)) (i * 7919 % 10000) (i * 31 % 500) (i * 17 % 100)
            (if i % 3 = 0 then "Closed" else "Open") (i * 13 % 97)
    page "Table" css
        ("<table><thead><tr><th>Name</th><th>Group</th><th>Count</th><th>Price</th><th>State</th><th>Notes</th></tr></thead><tbody>"
         + String.Join("\n", Seq.map row (seq { 1 .. 240 })) + "</tbody></table>")

let svgHtml () =
    let defs =
        """<defs>
<linearGradient id="g0" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#e84060"/><stop offset="1" stop-color="#4060e8"/></linearGradient>
<linearGradient id="g1" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#20b080"/><stop offset="1" stop-color="#f0d040" stop-opacity="0.4"/></linearGradient>
<radialGradient id="g2" cx="0.5" cy="0.5" r="0.5"><stop offset="0" stop-color="#ffffff"/><stop offset="1" stop-color="#8030a0"/></radialGradient>
<clipPath id="c0"><circle cx="95" cy="160" r="85"/></clipPath>
<clipPath id="c1"><path d="M10 40 L180 10 L170 300 L30 280 Z"/></clipPath>
</defs>"""
    let shapes =
        [| "M10 160 C10 20 180 20 180 160 C180 300 10 300 10 160 Z"
           "M10 40 Q95 300 180 40 Q140 160 180 290 Q95 180 10 290 Q50 160 10 40 Z"
           "M20 160 A75 110 0 1 1 170 160 A75 60 0 0 1 20 160 Z"
           "M95 10 L120 120 L185 130 L130 180 L150 300 L95 220 L40 300 L60 180 L5 130 L70 120 Z"
           "M10 100 C40 10 70 10 95 100 S150 190 180 100 L180 280 S95 200 10 280 Z" |]
    let path i =
        let clip = match i % 3 with 0 -> "" | 1 -> " clip-path=\"url(#c0)\"" | _ -> " clip-path=\"url(#c1)\""
        let fill = if i % 4 = 3 then sprintf "#%06x" (i * 1234567 % 0x1000000) else sprintf "url(#g%d)" (i % 4)
        sprintf "<g transform=\"translate(%d %d)\"><path d=\"%s\" fill=\"%s\" fill-opacity=\"%s\" stroke=\"#203040\" stroke-width=\"%d\" stroke-opacity=\"0.7\"%s/></g>"
            (i % 5 * 200) (i / 5 * 340) shapes.[i % shapes.Length] fill [| "1"; "0.75"; "0.5" |].[i / 5 % 3] (1 + i % 4) clip
    page "SVG" "body{margin:0;background:#f6f4ee}svg{display:block}"
        ("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"1000\" height=\"2040\" viewBox=\"0 0 1000 2040\">"
         + defs + String.Join("\n", Seq.map path (seq { 0 .. 29 })) + "</svg>")

let generate (caseDir: string) =
    for name, html in [ "dashboard", dashboardHtml (); "table", tableHtml (); "svg", svgHtml () ] do
        let dir = Path.Combine(caseDir, name)
        Directory.CreateDirectory dir |> ignore
        let file = Path.Combine(dir, "page.html")
        File.WriteAllText(file, html)
        printfn "GENERATED\t%s\t%s" name file

// ---- Measurement ----

type Shot =
    { Phase: string
      ScrollY: float
      ContentHeight: float
      Pixels: byte[]
      Hash: string }

let pixelBytes (fb: Framebuffer) : byte[] =
    MemoryMarshal.AsBytes(fb.Px.Span.Slice(0, fb.W * fb.H)).ToArray()

let sha (bytes: byte[]) = Convert.ToHexString(SHA256.HashData bytes).ToLowerInvariant()

// Byte positions of B, G, R and A in a framebuffer pixel, found from a known color.
let bgraOrder =
    lazy
        (let color = Color.rgb (byte 1) (byte 2) (byte 3)
         let pixel = Scene.render (Raster.create()) 16 16 [ Cmd.Clear color ] |> pixelBytes |> Array.take 4
         [| 3uy; 2uy; 1uy; 255uy |] |> Array.map (fun channel -> Array.findIndex ((=) channel) pixel))

let toBgra (bytes: byte[]) =
    let order = bgraOrder.Force()
    Array.init bytes.Length (fun i -> bytes.[i / 4 * 4 + order.[i % 4]])

let start name html clock =
    Session.StartAsync("https://bench.invalid/" + name, html, w, h, 1., inputs = clock) |> wait

let newClock () = App.EngineVmInputs.ReplayInputs(0L, Seq.empty)

// Also returns whether any frame since the last raster changed the display list.
let settle (doc: Session) y =
    let mutable frame = doc.FrameAsync(w, h, 1., 0., y) |> wait
    let mutable changed = not frame.OpsUnchanged
    let loading = Stopwatch.StartNew()
    while not frame.Ready && loading.Elapsed.TotalSeconds < 30. do
        frame <- doc.PumpFrameAsync(w, h, 1., 0., y) |> wait
        changed <- changed || not frame.OpsUnchanged
    if not frame.Ready then failwithf "not ready at scroll %.0f: %A" y doc.ConsoleDiagnostics
    frame, changed

let draw raster cached (frame: App.EngineVm.Frame) =
    let commands = Browser.RenderService.resolveScroll frame.ScrollX frame.ScrollY cached
    let transform = Matrix3x2.translate (-frame.ScrollX) (-frame.ScrollY)
    let bg = frame.Background
    Scene.render raster width height [ Cmd.Clear(Color.rgba bg.R bg.G bg.B bg.A); Cmd.Group(transform, 1., commands) ]

let checkDiagnostics name (doc: Session) =
    let messages = doc.ConsoleDiagnostics |> Seq.map string |> Seq.toArray
    for message in messages do eprintfn "DIAGNOSTIC\t%s\t%s" name message
    // Real recordings may lack a subresource; page exceptions are never expected.
    if messages |> Array.exists (fun m -> List.contains name synthetic || m.StartsWith "Uncaught ") then
        failwithf "%d page diagnostics, first: %s" messages.Length messages.[0]

let takeAttribution () =
    App.EngineAttribution.parent.Take()
    |> Array.map (fun b -> sprintf "%s=%.3f/%d/%d" b.Name b.Ms b.Count b.Bytes)
    |> String.concat ";"

let emit name round phase ms ops attribution =
    printfn "PAGEPAIR\t%s\t%d\t%s\t%.3f\t%d\t%s" name round phase ms ops (if attribution = "" then "-" else attribution)

let mutationScript (cls0, text0) (cls, text) =
    sprintf "(function(){var e=document.getElementById('target');if(!e||e.className!=='%s'||e.firstChild.data!=='%s')return 'unexpected state';e.className='%s';e.firstChild.data='%s';return e.className==='%s'&&e.firstChild.data==='%s'?'ok':'not applied'})()"
        cls0 text0 cls text cls text

let runRound name (html: string) round =
    let shots = ResizeArray<Shot>()
    let raster = Raster.create()
    let clock = newClock ()
    takeAttribution () |> ignore
    let began = now ()
    use doc = start name html clock
    let opened = now ()
    let cached = ref None

    // phaseStart is earlier than frameStart only for open, which includes StartAsync.
    let shoot phase phaseStart frameStart y =
        let frame, changed = settle doc y
        let received = now ()
        let commands =
            match cached.Value with
            | Some previous when not changed -> previous
            | _ -> Browser.RenderService.translateScrollable 1.0 frame.Ops
        let translated = now ()
        let fb = draw raster commands frame
        let finish = now ()
        cached.Value <- Some commands
        let attribution = takeAttribution ()
        let ops = List.length frame.Ops
        emit name round phase (between phaseStart finish) ops attribution
        emit name round (phase + ".document") (between frameStart received) ops ""
        emit name round (phase + ".translate") (between received translated) ops ""
        emit name round (phase + ".render") (between translated finish) ops ""
        let pixels = pixelBytes fb
        let shot =
            { Phase = phase
              ScrollY = frame.ScrollY
              ContentHeight = frame.ContentHeight
              Pixels = pixels
              Hash = sha pixels }
        if ops = 0 then failwithf "%s has nothing to paint" phase
        shot

    let first = shoot "open" began opened 0.
    emit name round "open.start" (between began opened) 0 ""
    shots.Add first

    let mutable previous = first
    for phase, target in scrollTargets do
        // Short real pages stop at their end. The hash file records the actual offset.
        let y = min target (floor (max 0. (first.ContentHeight - h)))
        let t = now ()
        let shot = shoot phase t t y
        if List.contains name synthetic && (y <> target || shot.ScrollY <> target || shot.Hash = previous.Hash) then
            failwithf "%s: wanted offset %.0f, got %.1f, pixels changed=%b" phase target shot.ScrollY (shot.Hash <> previous.Hash)
        shots.Add shot
        previous <- shot

    match mutations.TryGetValue name with
    | true, (initial, states) ->
        let t = now ()
        let back = shoot "return" t t 0.
        if back.Hash <> first.Hash then failwith "return to the top differs from the first frame"
        let mutable state = initial
        let mutable previous = back
        for i, next in List.indexed states do
            let phase = sprintf "mutation%d" (i + 1)
            let t = now ()
            let result = doc.EvaluateStringAsync(mutationScript state next) |> wait
            emit name round (phase + ".evaluate") (between t (now ())) 0 ""
            if result <> "ok" then failwithf "%s: %s" phase result
            let t = now ()
            let shot = shoot phase t t 0.
            if shot.Hash = previous.Hash then failwithf "%s: no visible change" phase
            shots.Add shot
            state <- next
            previous <- shot
    | _ -> ()

    checkDiagnostics name doc
    doc.CloseAsync().GetAwaiter().GetResult()
    shots.ToArray()

// A new document, worker and raster for the already mutated source.
let freshPixels name html =
    use doc = start name html (newClock ())
    let frame, _ = settle doc 0.
    let cached = Browser.RenderService.translateScrollable 1.0 frame.Ops
    let pixels = draw (Raster.create()) cached frame |> pixelBytes
    checkDiagnostics name doc
    doc.CloseAsync().GetAwaiter().GetResult()
    pixels

let checkMutations name (html: string) (shots: Shot[]) =
    match mutations.TryGetValue name with
    | true, ((cls0, text0), states) ->
        let original = marker cls0 text0
        let errors = ResizeArray<string>()
        for i, (cls, text) in List.indexed states do
            let phase = sprintf "mutation%d" (i + 1)
            let shot = shots |> Array.find (fun s -> s.Phase = phase)
            let fresh = freshPixels name (html.Replace(original, marker cls text))
            if fresh.Length <> shot.Pixels.Length then
                errors.Add(sprintf "%s: framebuffer size differs from fresh page" phase)
            else
                let mutable different = 0
                for p in 0 .. 4 .. fresh.Length - 4 do
                    if BitConverter.ToUInt32(fresh, p) <> BitConverter.ToUInt32(shot.Pixels, p) then
                        different <- different + 1
                if different > 0 then errors.Add(sprintf "%s: %d pixels differ from fresh page" phase different)
                else printfn "CHECK\t%s\t%s\tfresh-exact" name phase
        if errors.Count > 0 then failwith (String.Join("; ", errors))
    | _ -> ()

let runCase (outDir: string) rounds name (file: string) =
    let html = File.ReadAllText file
    if html.Contains("<script", StringComparison.OrdinalIgnoreCase) then failwith "page.html is not script free"
    match mutations.TryGetValue name with
    | true, ((cls, text), _) ->
        if html.Split(marker cls text).Length <> 2 then failwith "page.html must contain the mutation target once; regenerate it"
    | _ -> ()

    let reference = runRound name html 0
    // Save before checking so that a mismatch can be compared with another build.
    File.WriteAllLines(
        Path.Combine(outDir, name + ".sha256"),
        reference |> Array.map (fun s -> sprintf "%s\t%s\tscroll_y=%.3f" s.Hash s.Phase s.ScrollY))
    File.WriteAllBytes(Path.Combine(outDir, name + ".first.bgra"), toBgra reference.[0].Pixels)
    checkMutations name html reference

    for round in 1 .. rounds do
        let shots = runRound name html round
        for expected, actual in Array.zip reference shots do
            if actual.Hash <> expected.Hash || actual.ScrollY <> expected.ScrollY then
                failwithf "round %d %s: pixels or scroll offset differ from round 0" round actual.Phase

let measure (caseDir: string) (outDir: string) rounds =
    // Set before the first worker starts, which inherits it. Never fall back to the network.
    match Environment.GetEnvironmentVariable "BROWSER_HTTP_CACHE_MODE" with
    | null | "" -> Environment.SetEnvironmentVariable("BROWSER_HTTP_CACHE_MODE", "offline")
    | "offline" -> ()
    | mode -> failwithf "BROWSER_HTTP_CACHE_MODE must be offline, not %s" mode
    let cases =
        Directory.GetDirectories caseDir
        |> Array.map (fun dir -> Path.GetFileName dir, Path.Combine(dir, "page.html"))
        |> Array.filter (fun (_, file) -> File.Exists file)
        |> Array.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
    if cases.Length = 0 then failwithf "no */page.html under %s" caseDir
    Directory.CreateDirectory outDir |> ignore
    printfn "CASES\t%d\tviewport=%dx%d\trounds=%d" cases.Length width height rounds
    let mutable failures = 0
    for name, file in cases do
        try
            runCase outDir rounds name file
            printfn "PASS\t%s" name
        with e ->
            failures <- failures + 1
            printfn "FAIL\t%s\t%s" name (e.Message.ReplaceLineEndings " ")
            eprintfn "%s: %O" name e
    printfn "DONE\tpassed=%d\tfailed=%d" (cases.Length - failures) failures
    if failures = 0 then 0 else 1

let usage () =
    eprintfn "Usage: PagePair CASEDIR [OUTDIR ROUNDS]"
    2

let code =
    try
        match Array.tail (Environment.GetCommandLineArgs()) with
        | [| caseDir |] ->
            generate (Path.GetFullPath caseDir)
            0
        | [| caseDir; outDir; n |] ->
            match Int32.TryParse n with
            | true, rounds when rounds > 0 && rounds <= 1000 ->
                measure (Path.GetFullPath caseDir) (Path.GetFullPath outDir) rounds
            | _ -> usage ()
        | _ -> usage ()
    with e ->
        eprintfn "PagePair: %O" e
        1

exit code

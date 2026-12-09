// Unknown and custom HTML elements are inline by default (CSS Display §2: the initial value;
// the HTML UA sheet has no rule for them); an authored display and the native block elements
// keep theirs. Before the fix every unknown tag defaulted to block, so a custom footer label
// (Guardian's footer) pushed the next inline content onto its own line.
//
// After building app/App.fsproj (the default build makes the engine image):
//   tools/heavy.sh -t 180 -m 4 dotnet fsi tests/repro/unknown-element-display.fsx
// Prints one PASS line for the .NET engine build (computed display and geometry through
// VmDocument) and one for the VM page engine (pixels of the same page).
#I "../../app/bin/Debug/net10.0"
#r "Rbt.Renderer.dll"
#r "Engine.dll"
#r "Engine.Host.dll"
#r "App.dll"

open System
open System.IO
open Browser
open Browser.MutableDom
open Rbt.Renderer

let width, height = 200.0, 160.0

// Footer 1, one 20px line each: [label chip][after]   (custom label inline: same line)
//                               [card: full-width block] (custom element, authored display:block)
//                               [tail]
// Footer 2: a text label in a custom element followed by a span, on one line.
let css = """
body{margin:0;background:white}
footer{line-height:20px}
i,b{display:inline-block;width:40px;height:20px;vertical-align:top}
#chip{background:#008000}
#after{background:#2060b0}
x-footer-card{display:block;height:20px;background:#c02030}
#tail{background:#404040}
"""
let body =
    "<footer id='footer'><x-footer-label id='label'><i id='chip'></i></x-footer-label><b id='after'></b>"
    + "<x-footer-card id='card'></x-footer-card><b id='tail'></b></footer>"
    + "<footer id='texts'><x-footer-label id='textLabel'>Sign up</x-footer-label><span id='textAfter'>Next</span></footer>"
    + "<nav id='nav'></nav><hgroup id='hgroup'></hgroup><foo id='plain'></foo>"
    + "<svg id='icon' width='20' height='20'><g id='group'><rect width='20' height='20'/></g></svg>"
let page = "<!doctype html><html><head><style>" + css + "</style></head><body>" + body + "</body></html>"

let check label expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" label expected actual

// --- .NET engine build: computed display and box geometry -------------------------------
let dotnetEngine () =
    let host : VmDocument.Host =
        { Resolve = fun _ url -> url
          Fetch = fun _ -> Error "offline"
          FetchSheets = ignore
          FetchScript = fun _ -> Ok None
          FontFace = fun _ -> VmDocument.FontFailed }
    let d = VmDocument.create host "https://example.invalid/footer" page |> Result.defaultWith failwith
    while not d.ParserFinished do VmDocument.advance d |> ignore
    VmDocument.layout d width height |> ignore
    let node id = (getElementById d.DocumentNode id).Value
    let display id = VmDocument.computedStyle d (node id) "display"
    let rect id = VmDocument.layoutNode d (node id)

    check "custom footer label display" "inline" (display "label")
    check "custom element with authored display:block" "block" (display "card")
    check "unknown non-custom element display" "inline" (display "plain")
    check "native footer keeps block" "block" (display "footer")
    check "native nav keeps block" "block" (display "nav")
    // hgroup has no rule in the UA sheet: its block comes from the per-tag default table.
    check "native hgroup keeps block" "block" (display "hgroup")
    // SVG content keeps the block fallback it always had (the change is HTML-only).
    check "svg g unchanged" "block" (display "group")

    let footerX, _, footerW, _ = rect "footer"
    check "label chip at line start" (footerX, 0.0, 40.0, 20.0) (rect "chip")
    check "content after the inline custom label stays on its line" (footerX + 40.0, 0.0, 40.0, 20.0) (rect "after")
    check "display:block custom element is a full-width block" (footerX, 20.0, footerW, 20.0) (rect "card")
    check "content after the block custom element starts a new line" (footerX, 40.0, 40.0, 20.0) (rect "tail")

    let lx, ly, lw, _ = rect "textLabel"
    let ax, ay, _, _ = rect "textAfter"
    if lw <= 0.0 then failwithf "text label has no box: %A" (rect "textLabel")
    check "text after custom label shares its line (y)" ly ay
    if ax < lx + lw - 0.5 then failwithf "text after custom label is not to its right: label %A after %A" (rect "textLabel") (rect "textAfter")
    printfn "PASS .NET engine: unknown/custom HTML elements inline, authored display:block and native blocks kept"

// --- VM page engine: the same page, by pixels ------------------------------------------
let vmEngine () =
    let bin = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../../app/bin/Debug/net10.0"))
    AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", bin + string Path.DirectorySeparatorChar)
    App.EngineVm.configureVm ()
    let doc = App.EngineVm.tryOpenDocumentWithViewport ("https://example.invalid/footer", page, width, height, 1.0) |> Result.defaultWith failwith
    try
        let frame = doc.Tick(width, height, 1.0, 0.0, 0.0)
        let raster = Raster.create()
        raster.Init (int width) (int height)
        raster.Submit (Cmd.Clear Color.white :: Browser.RendererBackend.translate frame.Ops)
        let fb = raster.Finish()
        for x, y, what, (r, g, b) in
            [ 20, 10, "label chip", (0uy, 128uy, 0uy)
              60, 10, "after chip on the label's line", (32uy, 96uy, 176uy)
              150, 30, "display:block custom card, full width", (192uy, 32uy, 48uy)
              20, 50, "tail below the card", (64uy, 64uy, 64uy)
              60, 50, "nothing right of the tail", (255uy, 255uy, 255uy) ] do
            if not (App.Sim.ImageCompare.pixelMatches fb x y (Color.rgb r g b) 0) then
                failwithf "VM pixel (%d,%d): expected %s rgb(%d,%d,%d)" x y what r g b
        printfn "PASS VM engine: inline custom footer label and display:block custom card paint in place"
    finally doc.Dispose()

dotnetEngine ()
vmEngine ()

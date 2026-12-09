// After building app/App.fsproj: tools/heavy.sh -t 60 -m 2 dotnet fsi tests/repro/flex-measurement-publication.fsx
#I "../../app/bin/Debug/net10.0"
#r "Engine.dll"
open Browser
open Browser.MutableDom

let host : VmDocument.Host =
    { Resolve = fun _ url -> url
      Fetch = fun _ -> Error "offline"
      FetchSheets = ignore
      FetchScript = fun _ -> Ok None
      FontFace = fun _ -> None }

let document css body =
    let html = "<!doctype html><html><head><style>*{margin:0;padding:0}" + css + "</style></head><body>" + body + "</body></html>"
    let d = VmDocument.create host "https://example.test/" html |> Result.defaultWith failwith
    while not d.ParserFinished do VmDocument.advance d |> ignore
    d

let node (d: VmDocument.Document) id = (getElementById d.DocumentNode id).Value
let rect d id = VmDocument.layoutNode d (node d id)
let style d id prop = VmDocument.computedStyle d (node d id) prop
let check label expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" label expected actual
let used d id prop px = check (id + "." + prop) (sprintf "%gpx" px) (style d id prop)
let widthOf d id = let _, _, w, _ = rect d id in w
let yOf d id = let _, y, _, _ = rect d id in y

// Exercise real hit testing and wheel clamping, observing the payload's client rect
// rather than consulting either the published cache or an internal scroll-offset map.
let scrollRange d port payload expected =
    let x, y, w, h = rect d port
    let wheel dy = (VmDocument.input d (VmWire.Wheel (x + w - 2., y + h / 2., 0., dy))).Handled
    let start = yOf d payload
    check (port + " wheel down") true (wheel 10000.)
    check (port + " maximum offset") expected (start - yOf d payload)
    check (port + " at bottom") false (wheel 1.)
    check (port + " wheel up") true (wheel -10000.)
    check (port + " at top") start (yOf d payload)

// The gutter changes available width, not the viewport used to resolve root metrics.
// A subsequent DOM change must not reuse the previous flush's root rem value.
let rootUnits = document "html{font-size:12px}html:has(.large){font-size:20px}#probe{width:2rem}footer{height:250px}" "<div id='probe'></div><footer></footer>"
VmDocument.layout rootUnits 320. 100. |> ignore
check "root rem across scrollbar negotiation" 24. (widthOf rootUnits "probe")
setAttribute (node rootUnits "probe") "class" "large"
check "new root metrics after mutation" 40. (widthOf rootUnits "probe")

let main () =
    let css = """
.row{display:flex}
#port,.rail + #grid{flex:1 1 0px;min-width:0}
#port,#lead + #cell{height:32px;overflow-y:auto}
#port{padding-left:25%}
.payload{padding-top:25%;height:80px}
.rail{flex:0 0 40px;height:2px}
#grid{display:grid;grid-template-columns:80px 1fr}
#lead{padding-top:25%}
footer{height:220px}
"""
    document css """<div class="row"><div id="port"><div id="first" class="payload"></div></div></div><div class="row"><div class="rail"></div><div id="grid"><div id="lead"></div><div id="cell"><div id="second" class="payload"></div></div></div></div><footer></footer>"""

let checkMain d viewportWidth viewportHeight finalWidth payloadHeight =
    VmDocument.layout d viewportWidth viewportHeight |> ignore
    check "row flex item width" finalWidth (widthOf d "port")
    let left = finalWidth / 4.
    let firstPadding = (finalWidth - left) / 4.
    used d "port" "padding-left" left
    used d "first" "padding-top" firstPadding
    scrollRange d "port" "first" (payloadHeight + firstPadding - 32.)
    // The adjacent flex sibling consumes 40px, and the grid reserves another
    // 80px for its first track. Neither cell was definitively sized in the probe.
    let track = finalWidth - 40. - 80.
    check "first track width" 80. (widthOf d "lead")
    used d "lead" "padding-top" 20.
    check "second track width" track (widthOf d "cell")
    used d "second" "padding-top" (track / 4.)
    scrollRange d "cell" "second" (80. + track / 4. - 32.)

let live = main ()
let changeHeight d h = setAttribute (node d "first") "style" (sprintf "height:%gpx" h)
let compare w h finalWidth payloadHeight =
    let cold = main ()
    if payloadHeight <> 80. then changeHeight cold payloadHeight
    for d in [cold; live] do checkMain d w h finalWidth payloadHeight

compare 400. 480. 400. 80.  // no page scrollbar
let narrow = 335. - Style.ClassicScrollbarWidth
compare 335. 160. narrow 80.  // full-width probe, then narrower commit
changeHeight live 104.
compare 335. 160. narrow 104. // dirty update with both prior scrollbar widths available
compare 400. 480. 400. 104.
compare 335. 160. narrow 104.

// Some row children never get a second in-flow layout. They still need a
// usable scrollport/descendant style, or (for boxless elements) computed tokens.
let exceptional =
    let css = """
#row{display:flex;position:relative}
#plain{flex:1 1 0px;height:40px}
#absolute{position:absolute;top:0;left:0;width:80px;height:24px;overflow-y:auto}
#hidden{display:none;padding-top:25%;width:600px}
#contents{display:contents;padding-top:25%}
#hoisted{width:80px;height:24px;overflow-y:auto}
#large{width:100000px}
#ordinary{width:80px;height:24px;overflow-y:auto}
.payload{height:60px;padding-top:25%}
"""
    document css """<div id="row"><div id="hidden"></div><div id="plain"></div><div id="absolute"><div class="payload" id="absPayload"></div></div></div><div style="display:flex"><div id="contents"><div id="hoisted"><div class="payload" id="hoistPayload"></div></div></div></div><div id="large"><div id="ordinary"><div class="payload" id="largePayload"></div></div></div>"""
VmDocument.layout exceptional 320. 480. |> ignore
check "out-of-flow and hidden items consume no row space" 320. (widthOf exceptional "plain")
for id in ["contents"; "hidden"] do
    check (id + " has no client rect") (0., 0., 0., 0.) (rect exceptional id)
    check (id + " has computed rather than used padding") "25%" (style exceptional id "padding-top")
// An ordinary block can also supply the numeric width used for measurement;
// its child is not speculative and must still be wheel-scrollable.
check "large definite containing block" 100000. (widthOf exceptional "large")
for port, payload in ["absolute", "absPayload"; "hoisted", "hoistPayload"; "ordinary", "largePayload"] do
    used exceptional payload "padding-top" 20.
    scrollRange exceptional port payload (60. + 20. - 24.)

// The column's intrinsic child is wider than its available width. It keeps
// the first, constrained layout: there is no later layout to repair CSSOM.
let column =
    document "#col{display:flex;flex-direction:column;align-items:flex-start;width:160px}#clip{height:24px;overflow-y:auto}#long{width:600px;height:60px;padding-top:25%}"
        "<div id=col><div id=clip><div id=long></div></div></div>"
VmDocument.layout column 320. 480. |> ignore
used column "long" "padding-top" 40.
scrollRange column "clip" "long" 76.

// A row can take the transparent table-wrapper path instead of running flex
// distribution. The caption's initial subtree must then remain published.
let tableWrapper =
    document "#row{display:flex}#caption{display:table-caption;width:80px}#inner{padding-top:25%;height:8px}"
        "<div id=row><div><div id=caption><div id=inner></div></div></div></div>"
VmDocument.layout tableWrapper 320. 480. |> ignore
used tableWrapper "inner" "padding-top" 20.

// The path has its own geometry, but the outer line sizes the item by the SVG viewport.
let iconRow =
    document "#row{display:flex;width:200px}svg{display:inline;width:53px;height:20px}path{display:inline-block;width:7px;height:4px}#marker{width:10px}"
        "<div id=row><div id=item><svg id=icon><path d='M0 0h7v4Z'></path></svg></div><div id=marker></div></div>"
VmDocument.layout iconRow 320. 200. |> ignore
let rowX, _, _, _ = rect iconRow "row"
let markerX, _, _, _ = rect iconRow "marker"
check "inline SVG remains in the final line" 53. (widthOf iconRow "icon")
check "flex sibling follows viewport, not path" 53. (markerX - rowX)

printfn "PASS flex used padding, wheel extents, sibling/grid sizing, viewport transitions and boxless/out-of-flow children"

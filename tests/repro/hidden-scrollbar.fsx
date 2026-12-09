// After building with -p:EngineSnapshot=true:
// tools/heavy.sh -t 30 -m 4 dotnet fsi tests/repro/hidden-scrollbar.fsx
#I "../../app/bin/Debug/net10.0"
#r "Rbt.Renderer.dll"
#r "Engine.dll"
#r "Engine.Host.dll"
#r "App.dll"

open System
open System.IO
open Browser.VmWire
open Rbt.Renderer

let bin = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../../app/bin/Debug/net10.0"))
AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", bin + string Path.DirectorySeparatorChar)
App.EngineVm.configureVm ()

let page = """<!doctype html><style>
    html { scrollbar-width:none; scrollbar-gutter:stable both-edges }
    body { margin:0; height:180px; background:white }
    .viewport-edge { height:4px; background:#008000 }
    section { width:100px; height:40px; overflow-x:auto; overflow-y:hidden }
    .standard { display:grid; grid-template-columns:60% 80px; scrollbar-width:none; scrollbar-gutter:stable both-edges }
    .legacy, .control { display:flex }
    .legacy a, .control a { flex:0 0 80px }
    @supports selector(::-webkit-scrollbar) { main > .legacy::-webkit-scrollbar { display:none } }
    a { display:block; height:40px; background:#c02030 }
    a + a { background:#2060b0 }
    </style><main><div class="viewport-edge"></div>
      <section class="standard"><a href="/first"> </a><a href="/next"> </a></section>
      <section class="legacy"><a href="/first"> </a><a href="/next"> </a></section>
      <section class="control"><a href="/first"> </a><a href="/next"> </a></section>
    </main>"""

let check label expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" label expected actual

let run () =
    let doc = App.EngineVm.tryOpenDocumentWithViewport ("https://example.invalid/strips", page, 160.0, 140.0, 1.0) |> Result.defaultWith failwith
    try
        let render () =
            let frame = doc.Tick(160.0, 140.0, 1.0, 0.0, 0.0)
            let raster = Raster.create()
            raster.Init 160 140
            raster.Submit (Cmd.Clear Color.white :: Browser.RendererBackend.translate frame.Ops)
            raster.Finish()
        let pixel fb x y rgb =
            let r, g, b = rgb
            let color = Color.rgb r g b
            check (sprintf "pixel (%d,%d) has color %A" x y rgb) true (App.Sim.ImageCompare.pixelMatches fb x y color 0)
        let link x y = (doc.Input(LinkAt(float x, float y))).HoveredLink
        let wheel y dx = (doc.Input(Wheel(50.0, float y, dx, 0.0))).Handled
        let first = render ()
        pixel first 158 1 (0uy, 128uy, 0uy) // Hidden root scrollbar leaves no stable gutter.
        for y in [32; 72] do
            pixel first 52 y (192uy, 32uy, 48uy)
            check "no invisible scrollbar over the link" "https://example.invalid/first" (link 52 y)
            check "overflow outside the scrollport is not clickable" "" (link 105 y)
            check "horizontal wheel moves the overflowing strip" true (wheel y 1000.0)
            check "wheel chains after reaching the right edge" false (wheel y 1.0)
        pixel first 12 112 (180uy, 180uy, 180uy)
        check "visible scrollbar is not a link" "" (link 12 112)
        check "visible control also scrolls" true (wheel 96 1000.0)
        let scrolled = render ()
        for y in [32; 72; 96] do
            pixel scrolled 52 y (32uy, 96uy, 176uy)
            check "hit follows painted horizontal scroll" "https://example.invalid/next" (link 52 y)
            pixel scrolled 105 y (255uy, 255uy, 255uy)
        printfn "PASS VM scrollbar hiding, stable gutter, clipping, link hits and horizontal wheel"
    finally doc.Dispose()

run ()

// An absolutely positioned ::before with `left:50%; top:25%; transform:translateX(-50%)`
// resolves its percentage insets against its containing block (the positioned parent),
// like an element does. The pseudo box used to carry no computed values, so the
// percentage was lost before absolute positioning and the box sat at the wrong x.
// After building app/App.fsproj: tools/heavy.sh -t 120 -m 3 dotnet fsi tests/repro/pseudo-absolute-percent-inset.fsx
#I "../../app/bin/Debug/net10.0"
#r "Rbt.Renderer.dll"
#r "Engine.dll"
#r "Engine.Host.dll"
#r "App.dll"
open System
open System.IO
open Browser
open Rbt.Renderer

let page =
    "<!doctype html><html><head><style>body{margin:0}" +
    "#slot{position:relative;margin-left:40px;width:200px;height:80px}" +
    "#slot::before{content:'';position:absolute;left:50%;top:25%;width:100px;height:40px;" +
    "transform:translateX(-50%);background:#00a000}" +
    "</style></head><body><div id=slot></div></body></html>"
let viewW, viewH = 400., 120.

// Containing block: x 40..240, y 0..80. Layout box: x 40 + 100 = 140, y 20.
// Painted after translateX(-50%): x 90..190, y 20..60.
let check label expected actual =
    if abs (expected - actual) > 0.5 then failwithf "%s: expected %g, got %g" label expected actual

// Geometry through the native engine (the oracle).
let host : VmDocument.Host =
    { Resolve = fun _ url -> url
      Fetch = fun _ -> Error "offline"
      FetchSheets = ignore
      FetchScript = fun _ -> Ok None
      FontFace = fun _ -> VmDocument.FontFailed }
let doc = VmDocument.create host "https://example.test/" page |> Result.defaultWith failwith
while not doc.ParserFinished do VmDocument.advance doc |> ignore
let root = VmDocument.layout doc viewW viewH
let rec findPseudo ax ay (box: IncrementalLayout.MLayoutBox) =
    let x, y = ax + box.x, ay + box.y
    if box.tag = "pseudo" then Some (x, y, box.width, box.height)
    else box.children |> List.tryPick (findPseudo x y)
match findPseudo 0. 0. root with
| None -> failwith "no ::before box"
| Some (x, y, w, h) ->
    check "::before layout x (left:50% of the containing block)" 140. x
    check "::before layout y (top:25% of the containing block)" 20. y
    check "::before width" 100. w
    check "::before height" 40. h

// Pixels through the VM page engine.
let bin = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../../app/bin/Debug/net10.0"))
AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", bin + string Path.DirectorySeparatorChar)
App.EngineVm.configureVm ()
let vm = App.EngineVm.tryOpenDocumentWithViewport ("https://example.test/", page, viewW, viewH, 1.) |> Result.defaultWith failwith
try
    let frame = vm.Tick(viewW, viewH, 1., 0., 0.)
    let raster = Raster.create()
    raster.Init (int viewW) (int viewH)
    raster.Submit (Cmd.Clear Color.white :: Browser.RendererBackend.translate frame.Ops)
    let fb = raster.Finish()
    let green = Color.rgb 0uy 160uy 0uy
    for x, y, inside in [ 91, 40, true; 189, 40, true; 140, 21, true; 140, 58, true
                          88, 40, false; 192, 40, false; 140, 18, false; 140, 62, false ] do
        let expected = if inside then green else Color.white
        if not (App.Sim.ImageCompare.pixelMatches fb x y expected 0) then
            failwithf "pixel (%d,%d): expected %s" x y (if inside then "::before green" else "white background")
finally vm.Dispose()

printfn "PASS absolute ::before left:50%% top:25%% + translateX(-50%%): layout x=140 y=20, painted x 90..190 y 20..60"

#I "../../app/bin/Debug/net10.0"
#r "Rbt.Renderer.dll"
#r "Engine.dll"
#r "Engine.Host.dll"
#r "App.dll"
open System
open System.IO
open Rbt.Renderer
open Browser.VmWire
let bin = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "../../app/bin/Debug/net10.0"))
AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", bin + string Path.DirectorySeparatorChar)
App.EngineVm.configureVm ()
let page = """<!doctype html><style>body{margin:0}.row{position:relative;width:100px;height:30px}.cover,.front{display:block;width:100px;height:30px}.cover{position:absolute;inset:0;background:red;z-index:1}.front{background:green;z-index:4}</style>""" + ( ["flex";"grid";"block"] |> List.map (fun kind -> $"<div class=row style='display:{kind}'><a class=cover href='/cover'></a><a class=front href='/front'></a></div>") |> String.concat "")
let doc = App.EngineVm.tryOpenDocumentWithViewport ("https://example.invalid/", page, 120., 100., 1.) |> Result.defaultWith failwith
try
    let frame = doc.Tick(120., 100., 1., 0., 0.)
    let fb = Scene.render (Raster.create()) 120 100 (Cmd.Clear Color.white :: Browser.RendererBackend.translate frame.Ops)
    for y, path, color in [15,"front",Color.rgb 0uy 128uy 0uy; 45,"front",Color.rgb 0uy 128uy 0uy; 75,"cover",Color.rgb 255uy 0uy 0uy] do
        let hit = (doc.Input(LinkAt(50.,float y))).HoveredLink
        if hit <> "https://example.invalid/" + path || not (App.Sim.ImageCompare.pixelMatches fb 50 y color 0) then
            failwithf "Expected visible and clickable %s at y=%d, hit %s, pixel %08X" path y hit fb.Px.Span.[y*120+50]
    printfn "PASS static item z-index: flex and grid links paint and hit above positioned cover; block link does not"
finally doc.Dispose()

let nested = """<!doctype html><style>
body { margin: 0; }
header { width: 100px; height: 20px; padding-left: 10px; }
nav { position: relative; }
.popup { display:block; position: absolute; top: 20px; left: 20px; width: 20px; height: 30px; background: green; z-index: 99999999999; }
.isolated { isolation: isolate; position: relative; left: 40px; }
main { display: block; position: relative; width: 100px; height: 30px; background: red; z-index: 1; }
</style><header><nav><a class=popup href='/popup'></a></nav>
<nav class=isolated><a class=popup href='/isolated'></a></nav></header><main><a href='/main' style='display:block;height:100%'></a></main>"""
let popupDoc = App.EngineVm.tryOpenDocumentWithViewport ("https://example.invalid/", nested, 120., 70., 1.) |> Result.defaultWith failwith
try
    let frame = popupDoc.Tick(120., 70., 1., 0., 0.)
    let fb = Scene.render (Raster.create()) 120 70 (Cmd.Clear Color.white :: Browser.RendererBackend.translate frame.Ops)
    for x, expected, color in [35, "popup", Color.rgb 0uy 128uy 0uy; 75, "main", Color.rgb 255uy 0uy 0uy] do
        let hit = (popupDoc.Input(LinkAt(float x,35.))).HoveredLink
        if hit <> "https://example.invalid/" + expected || not (App.Sim.ImageCompare.pixelMatches fb x 35 color 0) then
            failwithf "Expected %s at x=%d, hit %s, pixel %08X" expected x hit fb.Px.Span.[35*120+x]
    printfn "PASS nested stacking: popup crosses a positioned ancestor but not an isolated ancestor"
finally popupDoc.Dispose()

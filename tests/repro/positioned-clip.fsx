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
let page = """<style>body{margin:0}a{display:block;width:100px;height:60px;background:#008000}.cover{position:absolute;left:0;top:0;background:red;clip:rect(10px,40px,auto,20px)}.empty{position:absolute;left:0;top:0;clip:rect(1px,1px,1px,1px)}</style><a href='/base'></a><a class='cover' href='/cover'></a><a class='empty' href='/empty'></a>"""
let doc = App.EngineVm.tryOpenDocumentWithViewport ("https://example.invalid/", page, 120., 90., 1.) |> Result.defaultWith failwith
try
    let frame = doc.Tick(120., 90., 1., 0., 0.)
    let raster = Raster.create()
    raster.Init 120 90
    raster.Submit (Cmd.Clear Color.white :: Browser.RendererBackend.translate frame.Ops)
    let fb = raster.Finish()
    for x,y,path,color in [19,25,"base",Color.rgb 0uy 128uy 0uy; 20,10,"cover",Color.rgb 255uy 0uy 0uy; 39,59,"cover",Color.rgb 255uy 0uy 0uy; 40,25,"base",Color.rgb 0uy 128uy 0uy] do
        let hit = (doc.Input(LinkAt(float x,float y))).HoveredLink
        if hit <> "https://example.invalid/" + path || not (App.Sim.ImageCompare.pixelMatches fb x y color 0) then
            failwithf "Wrong visible link at (%d,%d): expected %s; hit %s" x y path hit
    printfn "PASS positioned rect clip: pixels and link targets agree across all edges"
finally doc.Dispose()

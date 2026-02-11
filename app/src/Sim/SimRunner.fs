/// Test harness for running simulation tests
module App.Sim.SimRunner

open Renderer
open Platform
open App.Sim.SimWindow
open App.Sim.ImageCompare

// =============================================================================
// Configuration
// =============================================================================

type SimConfig = {
    Html: string
    Width: int
    Height: int
    Events: (int * InputEvent) list    // (ms, event)
    CaptureTimes: int list             // ms at which to capture
}

type SimResult = {
    Frames: (int * Framebuffer) list
    FinalFrame: Framebuffer option
}

// =============================================================================
// Runner
// =============================================================================

/// Run a simulation with the given config, returns captured frames
let run (config: SimConfig) : SimResult =
    let window = SimWindow(config.Width, config.Height)

    // Set up captures
    window.SetCaptureTimes(config.CaptureTimes)
    window.InjectEvents(config.Events @ [max 1000 (config.CaptureTimes |> List.fold max 0) + 100, InputEvent.Close])

    // Render the HTML content
    let contentCmds =
        try
            let dom = Browser.HtmlParser.parse config.Html
            let factory = Browser.MutableDom.createFactory()
            let mutableRoot = Browser.MutableDom.fromDomNode factory dom
            let defaultCss = "body { font-family: sans-serif; font-size: 16px; color: #e0e0e0; background: #1e1e28; }"
            let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
            let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
            let ctx = Browser.Units.Context.defaults
            let stats = Browser.IncrementalLayout.createStats()
            let (layoutBox, _) =
                Browser.IncrementalLayout.layoutIncremental
                    mutableRoot (float config.Width) Map.empty stylesheet ctx Map.empty stats None None None []
            let ops = Browser.Paint.paint layoutBox
            Browser.RendererBackend.translate ops
        with ex ->
            eprintfn "Sim render error: %s" ex.Message
            [ Clear (Color.rgb 30uy 30uy 40uy) ]

    // Run window with content rendering
    (window :> IWindow).Run(
        (fun _ev -> ()),
        (fun w h ->
            [ Clear (Color.rgb 30uy 30uy 40uy) ] @ contentCmds))

    let captured =
        window.CapturedFrames
        |> Seq.map (fun kvp -> (kvp.Key, kvp.Value))
        |> Seq.sortBy fst
        |> Seq.toList

    { Frames = captured
      FinalFrame = window.LastFramebuffer }

// =============================================================================
// Convenience test helpers
// =============================================================================

/// Render HTML and capture a single frame at time 0
let renderOnce (html: string) (width: int) (height: int) : Framebuffer =
    let result = run { Html = html; Width = width; Height = height; Events = []; CaptureTimes = [0] }
    match result.Frames with
    | (_, fb) :: _ -> fb
    | [] ->
        match result.FinalFrame with
        | Some fb -> fb
        | None -> Framebuffer.create width height Color.black

/// Render HTML, capture frame, verify a pixel region has expected color
let verifyColor (html: string) (width: int) (height: int) (x: int) (y: int) (w: int) (h: int) (expectedColor: Color) (tolerance: int) : bool =
    let fb = renderOnce html width height
    let count = countColor fb x y w h expectedColor tolerance
    let total = w * h
    let ratio = float count / float total
    ratio > 0.5  // At least 50% of the region should match

/// Render HTML and save as PPM for visual inspection
let renderToPpm (html: string) (width: int) (height: int) (path: string) =
    let fb = renderOnce html width height
    writePpm path fb
    printfn "Wrote %s (%dx%d)" path width height

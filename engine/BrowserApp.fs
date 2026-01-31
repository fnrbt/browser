/// Web entry point for browser-based toy browser
module Browser.App

#if FABLE_COMPILER
open Browser.Dom
open Browser.Types
open Browser

// State for re-rendering
let mutable private currentRoot: MutableDom.DomNode option = None
let mutable private currentStylesheet: CssParser.CssRule list = []
let mutable private currentCanvas: HTMLCanvasElement option = None

/// Render the current DOM to canvas
let render () =
    match currentRoot, currentCanvas with
    | Some root, Some canvas ->
        let ctx = Units.Context.defaults
        let stats = IncrementalLayout.createStats()
        let (layoutRoot, _) =
            IncrementalLayout.layoutIncremental
                root 600.0 Map.empty currentStylesheet ctx Map.empty stats

        let dirtyRect : DamageTracker.Rect = { x = 0.0; y = 0.0; width = layoutRoot.width; height = layoutRoot.height }
        let drawOps = DamageTracker.paintClipped layoutRoot [dirtyRect] 0.0 0.0
        CanvasBackend.renderToCanvas canvas drawOps
    | _ -> ()

/// Create the demo DOM structure
let createDemoDOM () =
    let factory = MutableDom.createFactory()

    // Build DOM with hover-sensitive elements
    let root = MutableDom.createElement factory "div" [("style", "width: 600px; padding: 20px; background: #f0f0f0")]

    let header = MutableDom.createElement factory "h1" [("style", "color: white; background: #333; padding: 15px; font-size: 24px; margin: 0")]
    let headerText = MutableDom.createText factory "Browser in Browser!"
    MutableDom.appendChild header headerText

    let intro = MutableDom.createElement factory "p" [("style", "color: #0066cc; font-size: 18px; margin: 15px 0")]
    let introText = MutableDom.createText factory "This is a toy browser engine running in your browser via Fable."
    MutableDom.appendChild intro introText

    let contentDiv = MutableDom.createElement factory "div" [("style", "padding: 15px; background: #e0e0e0; border: 2px solid #999; margin: 10px 0")]
    let contentP = MutableDom.createElement factory "p" [("style", "margin: 0; color: #333")]
    let contentText = MutableDom.createText factory "Hover over me to see :hover effect!"
    MutableDom.appendChild contentP contentText
    MutableDom.appendChild contentDiv contentP

    let footer = MutableDom.createElement factory "p" [("style", "color: #888; font-size: 14px; margin: 10px 0 0")]
    let footerText = MutableDom.createText factory "F# compiled to JavaScript with Fable."
    MutableDom.appendChild footer footerText

    MutableDom.appendChild root header
    MutableDom.appendChild root intro
    MutableDom.appendChild root contentDiv
    MutableDom.appendChild root footer

    // Register nodes for interactive state management
    Interactive.registerNode root

    root

/// Handle mouse move events
let onMouseMove (e: MouseEvent) =
    match currentRoot, currentCanvas with
    | Some root, Some canvas ->
        // Get mouse position relative to canvas
        let rect = canvas.getBoundingClientRect()
        let x = e.clientX - rect.left
        let y = e.clientY - rect.top

        // Compute current layout for hit testing
        let ctx = Units.Context.defaults
        let stats = IncrementalLayout.createStats()
        let (layoutRoot, _) =
            IncrementalLayout.layoutIncremental
                root 600.0 Map.empty currentStylesheet ctx Map.empty stats

        // Update hover state
        Interactive.updateHoverState x y layoutRoot root

        // Re-render with updated hover state
        render ()
    | _ -> ()

/// Main entry point
let main () =
    printfn "Starting toy browser in web mode..."

    // Parse stylesheet with :hover rules
    let css = """
        div:hover {
            background: #d0d0d0 !important;
        }
        h1:hover {
            background: #444 !important;
        }
        p:hover {
            color: #ff0066 !important;
        }
    """
    currentStylesheet <- CssParser.parse css

    // Find or create canvas
    let canvas =
        match document.getElementById("browser-canvas") with
        | null ->
            let c = CanvasBackend.initCanvas 800 600
            c.id <- "browser-canvas"
            c.style.cursor <- "default"
            document.body.appendChild(c :> Browser.Types.Node) |> ignore
            c
        | elem -> elem :?> HTMLCanvasElement

    currentCanvas <- Some canvas

    // Create DOM
    let root = createDemoDOM ()
    currentRoot <- Some root

    // Set up mouse event handlers
    canvas.addEventListener("mousemove", fun e -> onMouseMove (e :?> MouseEvent))

    // Initial render
    render ()

    printfn "Rendered to canvas with :hover support!"

// Auto-run on page load
main()
#endif

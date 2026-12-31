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

/// Compute layout for the current DOM
let private getLayoutRoot (root: MutableDom.DomNode) =
    let ctx = Units.Context.defaults
    let stats = IncrementalLayout.createStats()
    let (layoutRoot, _) =
        IncrementalLayout.layoutIncremental
            root 600.0 Map.empty currentStylesheet ctx (IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
    layoutRoot

/// Render the current DOM to canvas
let render () =
    match currentRoot, currentCanvas with
    | Some root, Some canvas ->
        Browser.Selection.setDomRoot root
        let layoutRoot = getLayoutRoot root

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

    let editDiv = MutableDom.createElement factory "div" [("style", "padding: 15px; background: white; border: 2px solid #0066cc; margin: 10px 0"); ("contenteditable", "true")]
    let editP = MutableDom.createElement factory "p" [("style", "margin: 0; color: #333")]
    let editText = MutableDom.createText factory "Click here to edit this text!"
    MutableDom.appendChild editP editText
    MutableDom.appendChild editDiv editP

    let footer = MutableDom.createElement factory "p" [("style", "color: #888; font-size: 14px; margin: 10px 0 0")]
    let footerText = MutableDom.createText factory "F# compiled to JavaScript with Fable."
    MutableDom.appendChild footer footerText

    MutableDom.appendChild root header
    MutableDom.appendChild root intro
    MutableDom.appendChild root contentDiv
    MutableDom.appendChild root editDiv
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

        let layoutRoot = getLayoutRoot root

        // Update selection if dragging
        if Browser.Selection.isActivelySelecting() then
            match Interactive.hitTestText x y layoutRoot 0.0 0.0 with
            | Some (nodeId, charOffset) ->
                Browser.Selection.updateSelection { Browser.Selection.NodeId = nodeId; Browser.Selection.CharOffset = charOffset }
            | None -> ()

        // Update cursor based on whether we're over text
        if Interactive.isOverText x y layoutRoot then
            canvas.style.cursor <- "text"
        else
            canvas.style.cursor <- "default"

        // Update hover state
        Interactive.updateHoverState x y layoutRoot root

        // Re-render with updated hover state
        render ()
    | _ -> ()

/// Handle mouse down events
let onMouseDown (e: MouseEvent) =
    match currentRoot, currentCanvas with
    | Some root, _ ->
        let canvas = currentCanvas.Value
        let rect = canvas.getBoundingClientRect()
        let x = e.clientX - rect.left
        let y = e.clientY - rect.top

        let layoutRoot = getLayoutRoot root

        match Interactive.hitTestText x y layoutRoot 0.0 0.0 with
        | Some (nodeId, charOffset) ->
            Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; Browser.Selection.CharOffset = charOffset }
            Browser.Selection.setEditFocus nodeId
        | None ->
            Browser.Selection.clearSelection ()
            Browser.Selection.clearEditFocus ()

        render ()
    | _ -> ()

/// Handle mouse up events
let onMouseUp (_e: MouseEvent) =
    Browser.Selection.endSelection ()

/// Handle keyboard events
let onKeyDown (e: KeyboardEvent) =
    match currentRoot with
    | Some root ->
        if e.ctrlKey && e.key = "c" then
            // Ctrl+C to copy
            match Browser.Selection.getSelection() with
            | Some sel ->
                let norm = Browser.Selection.normalize root sel
                let text = Browser.Selection.extractText root norm
                if text.Length > 0 then
                    Fable.Core.JsInterop.emitJsExpr text "navigator.clipboard.writeText($0)"
                    |> ignore
            | None -> ()
        elif e.ctrlKey && e.key = "x" then
            // Ctrl+X to cut
            match Browser.Selection.cutSelection() with
            | Some text ->
                Fable.Core.JsInterop.emitJsExpr text "navigator.clipboard.writeText($0)"
                |> ignore
                e.preventDefault()
                render()
            | None -> ()
        elif e.key = "Backspace" then
            if Browser.Selection.deleteBackward() then
                e.preventDefault()
                render()
        elif e.key = "Delete" then
            if Browser.Selection.deleteForward() then
                e.preventDefault()
                render()
        elif e.key = "ArrowLeft" then
            Browser.Selection.moveCaretLeft()
            e.preventDefault()
            render()
        elif e.key = "ArrowRight" then
            Browser.Selection.moveCaretRight()
            e.preventDefault()
            render()
        elif e.key = "Home" then
            Browser.Selection.moveCaretHome()
            e.preventDefault()
            render()
        elif e.key = "End" then
            Browser.Selection.moveCaretEnd()
            e.preventDefault()
            render()
        elif e.key.Length = 1 && not e.ctrlKey && not e.altKey && not e.metaKey then
            // Printable character
            if Browser.Selection.insertText e.key then
                e.preventDefault()
                render()
    | None -> ()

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
    canvas.addEventListener("mousedown", fun e -> onMouseDown (e :?> MouseEvent))
    canvas.addEventListener("mouseup", fun e -> onMouseUp (e :?> MouseEvent))
    document.addEventListener("keydown", fun e -> onKeyDown (e :?> KeyboardEvent))

    // Paste event listener
    document.addEventListener("paste", fun e ->
        let clipboardEvent = e :?> ClipboardEvent
        let text = clipboardEvent.clipboardData.getData("text/plain")
        if Browser.Selection.pasteText text then render()
        e.preventDefault())

    // Caret blink timer (~60fps)
    Fable.Core.JS.setInterval (fun () ->
        if Browser.Selection.tickCaretBlink() && Browser.Selection.hasEditFocus() then
            render()
    ) 16 |> ignore

    // Initial render
    render ()

    printfn "Rendered to canvas with :hover and contenteditable support!"

// Auto-run on page load
main()
#endif

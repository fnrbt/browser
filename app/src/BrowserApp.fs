/// Main browser application entry point
module App.BrowserApp

open System
open Renderer
open Platform
open App.Chrome

// =============================================================================
// Display server detection
// =============================================================================

let private createWindow (title: string) (width: int) (height: int) : IWindow =
    // Try Wayland first
    let waylandDisplay = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")
    if waylandDisplay <> null && waylandDisplay <> "" then
        try
            let w = WaylandWindow.WaylandWindow.Create(title, width, height)
            eprintfn "[backend] Wayland (WAYLAND_DISPLAY=%s)" waylandDisplay
            w
        with ex ->
            eprintfn "[backend] Wayland failed (%s), falling back to X11" ex.Message
            X11Window.X11Window.Create(title, width, height)
    else
        eprintfn "[backend] X11 (no WAYLAND_DISPLAY)"
        X11Window.X11Window.Create(title, width, height)

// =============================================================================
// Browser state
// =============================================================================

type BrowserState = {
    Chrome: ChromeState
    mutable Width: int
    mutable Height: int
    mutable ChromeLayout: App.Ui.Layout.LayoutNode option
    mutable LastMouse: float * float
    // Live content pipeline state
    mutable DomRoot: Browser.MutableDom.DomNode option
    mutable Stylesheet: Browser.CssParser.StyleSheet
    mutable LayoutRoot: Browser.IncrementalLayout.MLayoutBox option
    mutable LayoutCache: Browser.IncrementalLayout.LayoutCache
    mutable ContentCmds: Cmd list
    mutable ContentHeight: float
    mutable ScrollY: float
    mutable ContentDirty: bool
    mutable CurrentHtml: string
}

let private createBrowserState width height = {
    Chrome = createChromeState()
    Width = width
    Height = height
    ChromeLayout = None
    LastMouse = (0.0, 0.0)
    DomRoot = None
    Stylesheet = Browser.CssParser.parse ""
    LayoutRoot = None
    LayoutCache = Map.empty
    ContentCmds = []
    ContentHeight = 0.0
    ScrollY = 0.0
    ContentDirty = true
    CurrentHtml = ""
}

// =============================================================================
// Content pipeline (parse, layout, paint)
// =============================================================================

let private defaultCss = "body { font-family: sans-serif; font-size: 16px; color: black; background: white; }"

/// Parse HTML and set up live DOM + stylesheet
let private loadContent (state: BrowserState) (html: string) =
    try
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom

        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)

        // Register nodes for hit testing
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot

        state.DomRoot <- Some mutableRoot
        state.Stylesheet <- stylesheet
        state.LayoutCache <- Map.empty
        state.LayoutRoot <- None
        state.ScrollY <- 0.0
        state.ContentDirty <- true
        state.CurrentHtml <- html
    with ex ->
        eprintfn "HTML parse error: %s" ex.Message

/// Re-layout and re-paint content
let private updateContent (state: BrowserState) (width: int) (height: int) =
    match state.DomRoot with
    | None -> ()
    | Some domRoot ->
        try
            let ctx = Browser.Units.Context.defaults
            let stats = Browser.IncrementalLayout.createStats()
            let (layoutBox, newCache) =
                Browser.IncrementalLayout.layoutIncremental
                    domRoot (float width) Map.empty state.Stylesheet ctx state.LayoutCache stats None None None []

            state.LayoutRoot <- Some layoutBox
            state.LayoutCache <- newCache
            state.ContentHeight <- layoutBox.height

            let ops = Browser.Paint.paint layoutBox
            state.ContentCmds <- Browser.RendererBackend.translate ops
            state.ContentDirty <- false
        with ex ->
            eprintfn "HTML render error: %s" ex.Message
            let font = App.Ui.Layout.getDefaultFont()
            state.ContentCmds <- [ DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 (sprintf "Render error: %s" ex.Message), Solid Color.red) ]
            state.ContentDirty <- false

/// Render simple HTML content to DrawOps, then translate to Cmds (for --render)
let private renderHtmlContent (html: string) (width: int) (height: int) : Cmd list =
    try
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot (float width) Map.empty stylesheet ctx Map.empty stats None None None []
        let ops = Browser.Paint.paint layoutBox
        Browser.RendererBackend.translate ops
    with ex ->
        eprintfn "HTML render error: %s" ex.Message
        let font = App.Ui.Layout.getDefaultFont()
        [ Clear (Color.rgb 30uy 30uy 40uy)
          DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 (sprintf "Render error: %s" ex.Message), Solid Color.red) ]

// =============================================================================
// Scroll helpers
// =============================================================================

let private clampScroll (state: BrowserState) (viewportH: float) =
    let maxScroll = max 0.0 (state.ContentHeight - viewportH)
    state.ScrollY <- max 0.0 (min maxScroll state.ScrollY)

let private drawScrollbar (state: BrowserState) (width: int) (contentY: int) (viewportH: float) : Cmd list =
    if state.ContentHeight <= viewportH then []
    else
        let trackW = 8.0
        let trackX = float width - trackW
        let trackY = float contentY
        let trackH = viewportH
        let trackRect = rect trackX trackY trackW trackH
        let trackColor = Color.rgba 0uy 0uy 0uy 20uy

        let thumbH = max 20.0 (trackH * viewportH / state.ContentHeight)
        let scrollRange = trackH - thumbH
        let maxScroll = max 1.0 (state.ContentHeight - viewportH)
        let thumbY = trackY + scrollRange * state.ScrollY / maxScroll
        let thumbRect = rect trackX thumbY trackW thumbH
        let thumbColor = Color.rgba 0uy 0uy 0uy 80uy

        [ FillRoundedRect(trackRect, 4.0<px>, trackColor)
          FillRoundedRect(thumbRect, 4.0<px>, thumbColor) ]

// =============================================================================
// Link navigation
// =============================================================================

/// Walk up from a DOM node to find an <a> ancestor with href
let private findLinkHref (nodeId: Browser.MutableDom.NodeId) : string option =
    let rec walk (node: Browser.MutableDom.DomNode) =
        match node.kind with
        | Browser.MutableDom.ElementNode(tag, attrs, _, _) when tag = "a" ->
            Map.tryFind "href" attrs
        | _ ->
            match node.parent with
            | Some parent -> walk parent
            | None -> None
    match Browser.Interactive.getNodeById nodeId with
    | Some node -> walk node
    | None -> None

let private navigate (state: BrowserState) (url: string) =
    // Resolve relative paths
    let resolvedPath =
        if url.StartsWith("http://") || url.StartsWith("https://") || url.StartsWith("/") then url
        else
            // Relative to current page's directory
            let currentDir =
                let cur = state.Chrome.Url.Value
                match cur.LastIndexOf('/') with
                | -1 -> ""
                | i -> cur.Substring(0, i + 1)
            currentDir + url
    try
        let html = System.IO.File.ReadAllText(resolvedPath)
        state.Chrome.Url.Value <- resolvedPath
        state.Chrome.Tabs.Value <- [ { Id = 0; Title = resolvedPath; Url = resolvedPath } ]
        loadContent state html
    with _ ->
        eprintfn "Navigation failed: %s" resolvedPath

// =============================================================================
// Main render loop
// =============================================================================

let private sw = System.Diagnostics.Stopwatch()
let mutable private frameCount = 0
let mutable private lastFrameLog = 0L

let private render (state: BrowserState) (width: int) (height: int) : Cmd list =
    sw.Restart()
    let chromeH = int Chrome.chromeHeight

    // Chrome: build widget, layout, paint, store layout node
    let chromeWidget = Chrome.chromeWidget state.Chrome defaultCallbacks
    let chromeBounds : App.Ui.Widget.WRect = { X = 0.0f; Y = 0.0f; Width = float32 width; Height = float32 chromeH }
    let chromeLayoutNode = App.Ui.Layout.layout chromeWidget chromeBounds
    state.ChromeLayout <- Some chromeLayoutNode
    let chromeCmds = App.Ui.Render.paint chromeLayoutNode
    let chromeMs = sw.Elapsed.TotalMilliseconds

    // Content area
    let contentY = chromeH
    let viewportH = float (height - chromeH)

    // Re-render content if dirty
    let wasDirty = state.ContentDirty
    if state.ContentDirty then
        updateContent state width (height - chromeH)
    clampScroll state viewportH
    let contentMs = sw.Elapsed.TotalMilliseconds

    // Content commands (clipped to viewport, scrolled)
    let contentCmds =
        if viewportH > 0.0 then
            let clipPath = [ MoveTo(vec2 0.0 (float contentY))
                             LineTo(vec2 (float width) (float contentY))
                             LineTo(vec2 (float width) (float height))
                             LineTo(vec2 0.0 (float height))
                             PathSeg.Close ]
            [ Clip(clipPath, NonZero,
                [ Group(Matrix3x2.translate 0.0 (float contentY - state.ScrollY), 1.0, state.ContentCmds) ]) ]
        else []

    let scrollbar = drawScrollbar state width contentY viewportH

    let result = [ Clear Color.white ] @ chromeCmds @ contentCmds @ scrollbar
    let totalMs = sw.Elapsed.TotalMilliseconds

    // Log timing every ~1 second
    frameCount <- frameCount + 1
    let now = System.Diagnostics.Stopwatch.GetTimestamp()
    let sinceLast = float (now - lastFrameLog) / float System.Diagnostics.Stopwatch.Frequency * 1000.0
    if sinceLast > 1000.0 || lastFrameLog = 0L then
        eprintfn "[render] frame=%d chrome=%.1fms content=%.1fms(dirty=%b) total=%.1fms cmds=%d fps=%d"
            frameCount chromeMs (contentMs - chromeMs) wasDirty totalMs result.Length
            (if sinceLast > 0.0 then int (float frameCount / sinceLast * 1000.0) else 0)
        frameCount <- 0
        lastFrameLog <- now

    result

// =============================================================================
// Input handling
// =============================================================================

let private handleInput (state: BrowserState) (window: IWindow) (ev: InputEvent) =
    let chromeH = float Chrome.chromeHeight
    let inContent (_x: float) (y: float) = y > chromeH

    match ev with
    | Resize(w, h) ->
        state.Width <- w
        state.Height <- h
        state.ContentDirty <- true
        window.RequestRedraw()

    | MouseButton(0, true, x, y) ->
        state.LastMouse <- (x, y)
        if inContent x y then
            // Content click - hit test for links
            match state.LayoutRoot with
            | Some layoutRoot ->
                let contentX = x
                let contentY = y - chromeH + state.ScrollY
                match Browser.Interactive.hitTest contentX contentY layoutRoot 0.0 0.0 with
                | Some nodeId ->
                    match findLinkHref nodeId with
                    | Some href -> navigate state href
                    | None -> ()
                | None -> ()
            | None -> ()
        else
            // Chrome click
            match state.ChromeLayout with
            | Some layoutNode ->
                let (onClick, _, _) = App.Ui.Layout.hitTest layoutNode (float32 x) (float32 y)
                match onClick with
                | Some action -> action()
                | None -> ()
            | None -> ()
        window.RequestRedraw()

    | MouseMove(x, y) ->
        state.LastMouse <- (x, y)
        if inContent x y then
            match state.LayoutRoot, state.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let contentX = x
                let contentY = y - chromeH + state.ScrollY
                let changed = Browser.Interactive.updateHoverState contentX contentY layoutRoot domRoot
                if changed then
                    state.LayoutCache <- Map.empty
                    state.ContentDirty <- true
            | _ -> ()
        else
            // Mouse left content area — clear content hover
            match state.LayoutRoot, state.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let changed = Browser.Interactive.updateHoverState -1.0 -1.0 layoutRoot domRoot
                if changed then
                    state.ContentDirty <- true
            | _ -> ()
            // Chrome hover
            match state.ChromeLayout with
            | Some layoutNode ->
                let (_, onHover, _) = App.Ui.Layout.hitTest layoutNode (float32 x) (float32 y)
                match onHover with
                | Some action -> action true
                | None -> ()
            | None -> ()
        // Always redraw on mouse move — render function re-validates hover
        window.RequestRedraw()

    | MouseLeave ->
        // Mouse left window — clear all content hover
        match state.LayoutRoot, state.DomRoot with
        | Some layoutRoot, Some domRoot ->
            let changed = Browser.Interactive.updateHoverState -1.0 -1.0 layoutRoot domRoot
            if changed then
                state.ContentDirty <- true
                window.RequestRedraw()
        | _ -> ()

    | MouseScroll(_dx, dy) ->
        let viewportH = float state.Height - chromeH
        let oldScroll = state.ScrollY
        state.ScrollY <- state.ScrollY + dy * 40.0
        clampScroll state viewportH
        if state.ScrollY <> oldScroll then
            window.RequestRedraw()

    | Close ->
        window.Close()

    | KeyDown(keycode, _keysym) ->
        if keycode = 9 then
            window.Close()
        else
            window.RequestRedraw()

    | _ -> ()

// =============================================================================
// Entry point
// =============================================================================

[<EntryPoint>]
let main argv =
    // Run simulation tests if --test flag is passed
    if argv.Length > 0 && argv.[0] = "--test" then
        let allPassed = App.Sim.SimTests.runAll()
        if allPassed then 0 else 1

    // Smoke-test the Zig decoder: --decode-test image.png
    elif argv.Length > 1 && argv.[0] = "--decode-test" then
        let path = argv.[1]
        eprintfn "[decode-test] Initializing decoder..."
        Platform.ImageDecode.init ignore
        eprintfn "[decode-test] Decoding %s..." path
        let result = Platform.ImageDecode.decodeToFramebuffer path
        match result with
        | Ok fb ->
            printfn "OK %dx%d (%d pixels)" fb.W fb.H (fb.W * fb.H)
            // Check that pixels aren't all zero
            let mutable nonZero = 0
            let span = fb.Px.Span
            for i in 0 .. span.Length - 1 do
                if span.[i] <> 0u then nonZero <- nonZero + 1
            printfn "non-zero pixels: %d / %d" nonZero span.Length
            if nonZero > 0 then 0 else 1
        | Error e ->
            eprintfn "FAIL: %s" e
            1

    // Render HTML files to PNG: --render file1.html file2.html ...
    elif argv.Length > 1 && argv.[0] = "--render" then
        // Init image decoder for render mode
        try Platform.ImageDecode.init ignore
        with ex -> eprintfn "[img-decoder] init failed: %s" ex.Message

        for i = 1 to argv.Length - 1 do
            let path = argv.[i]
            let name = System.IO.Path.GetFileNameWithoutExtension(path)
            let outPath = sprintf "/tmp/browser-%s.png" name
            try
                let html = System.IO.File.ReadAllText(path)
                // First pass: triggers async image decodes
                App.Sim.SimRunner.renderOnce html 1024 768 |> ignore
                // Wait for decodes to complete
                Threading.Thread.Sleep(2000)
                // Second pass: images are now in cache
                let fb = App.Sim.SimRunner.renderOnce html 1024 768
                App.Sim.ImageCompare.writePng outPath fb
                printfn "Wrote %s (%dx%d)" outPath 1024 768
            with ex ->
                eprintfn "Error rendering %s: %s" path ex.Message
        0

    else

    let width = 1024
    let height = 768

    let state = createBrowserState width height

    // Load initial content
    let initialHtml =
        if argv.Length > 0 then
            try System.IO.File.ReadAllText(argv.[0])
            with _ -> argv.[0]  // Treat as inline HTML if not a file
        else
            "<html><body><h1>Hello, Browser!</h1><p>Welcome to the web browser.</p></body></html>"

    state.Chrome.Url.Value <- if argv.Length > 0 then argv.[0] else ""
    state.Chrome.Tabs.Value <- [ { Id = 0; Title = "Hello"; Url = state.Chrome.Url.Value } ]

    // Load content into live pipeline
    loadContent state initialHtml

    // Create window
    let window = createWindow "Browser" width height

    // Start persistent image decoder worker
    try Platform.ImageDecode.init (fun () ->
            state.ContentDirty <- true
            window.RequestRedraw())
    with ex -> eprintfn "[img-decoder] init failed: %s (image decode disabled)" ex.Message

    // Run
    printfn "Starting browser (%dx%d)" width height
    window.Run(
        (fun ev -> handleInput state window ev),
        (fun w h ->
            state.Width <- w
            state.Height <- h
            render state w h))

    0

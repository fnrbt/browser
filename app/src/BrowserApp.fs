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
// Navigation history
// =============================================================================

type NavigationHistory = {
    BackStack: string list
    ForwardStack: string list
    Current: string
}

module NavigationHistory =
    let empty = { BackStack = []; ForwardStack = []; Current = "" }

    let push (url: string) (h: NavigationHistory) : NavigationHistory =
        if h.Current = "" then
            { h with Current = url; ForwardStack = [] }
        else
            { BackStack = h.Current :: h.BackStack; ForwardStack = []; Current = url }

    let goBack (h: NavigationHistory) : NavigationHistory option =
        match h.BackStack with
        | prev :: rest ->
            Some { BackStack = rest; ForwardStack = h.Current :: h.ForwardStack; Current = prev }
        | [] -> None

    let goForward (h: NavigationHistory) : NavigationHistory option =
        match h.ForwardStack with
        | next :: rest ->
            Some { BackStack = h.Current :: h.BackStack; ForwardStack = rest; Current = next }
        | [] -> None

    let canGoBack (h: NavigationHistory) : bool = not h.BackStack.IsEmpty
    let canGoForward (h: NavigationHistory) : bool = not h.ForwardStack.IsEmpty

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
    mutable History: NavigationHistory
    mutable Callbacks: ChromeCallbacks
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
    History = NavigationHistory.empty
    Callbacks = defaultCallbacks
}

// =============================================================================
// Helpers
// =============================================================================

let private httpClient = lazy (
    let c = new Net.Http.HttpClient()
    c.Timeout <- TimeSpan.FromSeconds(15.0)
    c.DefaultRequestHeaders.UserAgent.ParseAdd("BrowserBrowser/1.0")
    c)

/// Resolve @import url("...") directives by fetching and inlining the imported CSS.
/// Returns CSS with @import lines replaced by fetched content. Max 3 levels of nesting.
/// Skips imports with media queries requiring dark mode or high contrast.
let rec private resolveImports (cssText: string) (baseUrl: string) (depth: int) : string =
    if depth > 3 then cssText
    else
        let importRe = System.Text.RegularExpressions.Regex("""@import\s+url\(["']?([^"')]+)["']?\)([^;]*);""")
        let mutable result = cssText
        let mutable m = importRe.Match(result)
        while m.Success do
            let url = m.Groups.[1].Value.Trim()
            let mediaQuery = m.Groups.[2].Value.Trim().ToLower()
            // Skip imports with dark-mode or high-contrast media queries
            let shouldSkip =
                mediaQuery.Contains("prefers-color-scheme: dark") ||
                mediaQuery.Contains("prefers-contrast: more")
            let imported =
                if shouldSkip then ""
                else
                    let resolvedUrl =
                        if Browser.UrlResolver.isAbsoluteUrl url then url
                        else Browser.UrlResolver.resolve baseUrl url
                    try
                        if Browser.UrlResolver.isHttpUrl resolvedUrl then
                            let css = httpClient.Value.GetStringAsync(resolvedUrl).Result
                            resolveImports css resolvedUrl (depth + 1)
                        else ""
                    with _ -> ""
            result <- result.Substring(0, m.Index) + imported + result.Substring(m.Index + m.Length)
            m <- importRe.Match(result, m.Index + imported.Length)
        result

/// Extract <title> text from HTML string, fallback to URL
let private pageTitle (html: string) (url: string) : string =
    let lower = html.AsSpan()
    let mutable i = 0
    let mutable found = false
    let mutable startIdx = -1
    let mutable endIdx = -1
    // Simple scan for <title>...</title>
    while i < lower.Length - 7 && not found do
        if lower.[i] = '<' &&
           (lower.[i+1] = 't' || lower.[i+1] = 'T') &&
           (lower.[i+2] = 'i' || lower.[i+2] = 'I') &&
           (lower.[i+3] = 't' || lower.[i+3] = 'T') &&
           (lower.[i+4] = 'l' || lower.[i+4] = 'L') &&
           (lower.[i+5] = 'e' || lower.[i+5] = 'E') &&
           lower.[i+6] = '>' then
            startIdx <- i + 7
            // Find closing </title>
            let mutable j = startIdx
            while j < lower.Length - 8 && not found do
                if lower.[j] = '<' && lower.[j+1] = '/' &&
                   (lower.[j+2] = 't' || lower.[j+2] = 'T') &&
                   (lower.[j+3] = 'i' || lower.[j+3] = 'I') &&
                   (lower.[j+4] = 't' || lower.[j+4] = 'T') &&
                   (lower.[j+5] = 'l' || lower.[j+5] = 'L') &&
                   (lower.[j+6] = 'e' || lower.[j+6] = 'E') &&
                   lower.[j+7] = '>' then
                    endIdx <- j
                    found <- true
                j <- j + 1
        i <- i + 1
    if found && startIdx >= 0 && endIdx > startIdx then
        html.Substring(startIdx, endIdx - startIdx).Trim()
    else
        // Fallback to URL
        if url.Length > 0 then url else "Untitled"

// =============================================================================
// Content pipeline (parse, layout, paint)
// =============================================================================

let private defaultCss = Browser.UserAgentCss.css

/// Walk MutableDom tree rewriting relative URLs to absolute
let resolveUrls (baseUrl: string) (node: Browser.MutableDom.DomNode) =
    let rec walk (n: Browser.MutableDom.DomNode) =
        match n.kind with
        | Browser.MutableDom.ElementNode(tag, attrs, styles, listeners) ->
            let mutable changed = false
            let mutable newAttrs = attrs
            if tag = "img" then
                match Map.tryFind "src" attrs with
                | Some src when not (Browser.UrlResolver.isAbsoluteUrl src) ->
                    newAttrs <- Map.add "src" (Browser.UrlResolver.resolve baseUrl src) newAttrs
                    changed <- true
                | _ -> ()
            if tag = "a" then
                match Map.tryFind "href" attrs with
                | Some href when not (Browser.UrlResolver.isAbsoluteUrl href) && not (href.StartsWith("#")) ->
                    newAttrs <- Map.add "href" (Browser.UrlResolver.resolve baseUrl href) newAttrs
                    changed <- true
                | _ -> ()
            if changed then
                n.kind <- Browser.MutableDom.ElementNode(tag, newAttrs, styles, listeners)
            for child in n.children do
                walk child
        | _ -> ()
    walk node

/// Resolve relative url() references in CSS text against a base URL
let private resolveCssUrls (cssBaseUrl: string) (cssText: string) : string =
    if cssBaseUrl = "" then cssText
    else
        let re = System.Text.RegularExpressions.Regex("""url\(\s*["']?([^"')]+)["']?\s*\)""")
        re.Replace(cssText, fun m ->
            let url = m.Groups.[1].Value.Trim()
            if Browser.UrlResolver.isAbsoluteUrl url || url.StartsWith("data:") then
                m.Value
            else
                let resolved = Browser.UrlResolver.resolve cssBaseUrl url
                sprintf "url(\"%s\")" resolved)

/// Parse HTML and set up live DOM + stylesheet
let private loadContent (state: BrowserState) (baseUrl: string) (html: string) =
    try
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom

        // Resolve relative URLs in the DOM
        if baseUrl <> "" then
            resolveUrls baseUrl mutableRoot

        // Inline CSS from <style> elements (resolve url() against page URL)
        let inlineCss =
            Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
            |> resolveCssUrls baseUrl

        // External CSS from <link rel="stylesheet">
        let linkedHrefs = Browser.IframeLoader.extractLinkedStylesheets dom
        let externalCss =
            linkedHrefs
            |> List.map (fun href ->
                let resolvedHref =
                    if Browser.UrlResolver.isAbsoluteUrl href then href
                    else Browser.UrlResolver.resolve baseUrl href
                try
                    let css =
                        if Browser.UrlResolver.isHttpUrl resolvedHref then
                            httpClient.Value.GetStringAsync(resolvedHref).Result
                        else
                            IO.File.ReadAllText(resolvedHref)
                    let css = resolveImports css resolvedHref 0
                    // Resolve relative url() in CSS against the stylesheet's URL
                    resolveCssUrls resolvedHref css
                with ex ->
                    eprintfn "[css] Failed to fetch stylesheet %s: %s" resolvedHref ex.Message
                    "")
            |> String.concat "\n"

        // Cascade: default < external < inline
        let combinedCss = defaultCss + "\n" + externalCss + "\n" + inlineCss
        let stylesheet = Browser.CssParser.parse combinedCss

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
                Browser.IncrementalLayout.layoutRoot
                    domRoot (float width) (float height) state.Stylesheet ctx state.LayoutCache stats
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
            Browser.IncrementalLayout.layoutRoot
                mutableRoot (float width) (float height) stylesheet ctx Map.empty stats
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
// Page fetching and navigation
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

/// Fetch HTML content from a URL (HTTP) or file path (local)
let private fetchPage (url: string) : string =
    if Browser.UrlResolver.isHttpUrl url then
        httpClient.Value.GetStringAsync(url).Result
    elif url.StartsWith("file://") then
        let path = Uri(url).LocalPath
        IO.File.ReadAllText(path)
    else
        IO.File.ReadAllText(url)

/// Update chrome state to reflect current navigation
let private updateChromeState (state: BrowserState) (url: string) (html: string) =
    let title = pageTitle html url
    state.Chrome.Url.Value <- url
    state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack state.History
    state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward state.History
    state.Chrome.Tabs.Value <- [ { Id = 0; Title = title; Url = url } ]

/// Navigate to a URL: fetch, push history, load content
let private navigate (state: BrowserState) (url: string) =
    // Resolve relative URL against current page
    let resolvedUrl =
        if Browser.UrlResolver.isAbsoluteUrl url then url
        elif state.History.Current <> "" then
            Browser.UrlResolver.resolve state.History.Current url
        else url
    try
        let html = fetchPage resolvedUrl
        state.History <- NavigationHistory.push resolvedUrl state.History
        updateChromeState state resolvedUrl html
        loadContent state resolvedUrl html
    with ex ->
        eprintfn "Navigation failed: %s - %s" resolvedUrl ex.Message

/// Go back in history
let private goBack (state: BrowserState) () =
    match NavigationHistory.goBack state.History with
    | Some newHistory ->
        state.History <- newHistory
        try
            let html = fetchPage newHistory.Current
            updateChromeState state newHistory.Current html
            loadContent state newHistory.Current html
        with ex ->
            eprintfn "Back navigation failed: %s" ex.Message
    | None -> ()

/// Go forward in history
let private goForward (state: BrowserState) () =
    match NavigationHistory.goForward state.History with
    | Some newHistory ->
        state.History <- newHistory
        try
            let html = fetchPage newHistory.Current
            updateChromeState state newHistory.Current html
            loadContent state newHistory.Current html
        with ex ->
            eprintfn "Forward navigation failed: %s" ex.Message
    | None -> ()

/// Reload current page
let private reload (state: BrowserState) () =
    if state.History.Current <> "" then
        try
            let html = fetchPage state.History.Current
            updateChromeState state state.History.Current html
            loadContent state state.History.Current html
        with ex ->
            eprintfn "Reload failed: %s" ex.Message

/// Create ChromeCallbacks wired to navigation functions
let private makeChromeCallbacks (state: BrowserState) : ChromeCallbacks = {
    OnNavigate = navigate state
    OnBack = goBack state
    OnForward = goForward state
    OnReload = reload state
    OnNewTab = fun () -> ()
    OnCloseTab = fun _ -> ()
    OnSelectTab = fun _ -> ()
}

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
    let chromeWidget = Chrome.chromeWidget state.Chrome state.Callbacks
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

    // Run web page rendering tests
    elif argv.Length > 0 && argv.[0] = "--webtest" then
        App.Sim.WebTest.runAll()
        0

    // Headless browse: --browse URL [--out dir] [--scroll N] [--click X,Y]
    // Fetches URL using the browser's full pipeline (HTTP, external CSS, URL rewriting),
    // renders to PNG, optionally scrolls and captures additional frames
    elif argv.Length > 1 && argv.[0] = "--browse" then
        let url = argv.[1]
        let outDir =
            argv |> Array.tryFindIndex (fun a -> a = "--out")
            |> Option.bind (fun i -> if i + 1 < argv.Length then Some argv.[i + 1] else None)
            |> Option.defaultValue "renders"
        try IO.Directory.CreateDirectory(outDir) |> ignore with _ -> ()

        let width = 1024
        let height = 768

        // Init image decoder for browse mode (sync so images load before render)
        try Platform.ImageDecode.init ignore
        with ex -> eprintfn "[img-decoder] init failed: %s" ex.Message
        Browser.ImageLoader.syncMode <- true

        let state = createBrowserState width height
        state.Callbacks <- makeChromeCallbacks state

        eprintfn "[browse] Navigating to %s" url
        navigate state url

        // Initial render (triggers async image loading)
        updateContent state width height
        let window = App.Sim.SimWindow.SimWindow(width, height)
        let renderFrame label =
            let fb = window.RenderSingle(fun w h ->
                let scrolled =
                    if state.ScrollY > 0.0 then
                        [ Group(Matrix3x2.translate 0.0 (-state.ScrollY), 1.0, state.ContentCmds) ]
                    else state.ContentCmds
                [ Clear Color.white ] @ scrolled)
            let path = IO.Path.Combine(outDir, sprintf "browse-%s.png" label)
            App.Sim.ImageCompare.writePng path fb
            printfn "Wrote %s (%dx%d, content height=%.0f)" path width height state.ContentHeight
            fb

        // Render (sync mode ensures images are loaded during paint)
        let _fb0 = renderFrame "initial"

        // Process optional scroll commands
        let mutable scrollSteps = 0
        match argv |> Array.tryFindIndex (fun a -> a = "--scroll") with
        | Some i when i + 1 < argv.Length ->
            scrollSteps <- int argv.[i + 1]
        | _ -> ()

        for step = 1 to scrollSteps do
            state.ScrollY <- state.ScrollY + 200.0
            let maxScroll = max 0.0 (state.ContentHeight - float height)
            state.ScrollY <- min state.ScrollY maxScroll
            renderFrame (sprintf "scroll%d" step) |> ignore

        // Process optional click commands
        let clicks =
            argv |> Array.toList
            |> List.choose (fun a ->
                if a.Contains(",") then
                    let parts = a.Split(',')
                    match System.Double.TryParse(parts.[0]), System.Double.TryParse(parts.[1]) with
                    | (true, x), (true, y) -> Some (x, y)
                    | _ -> None
                else None)

        for (cx, cy) in clicks do
            eprintfn "[browse] Click at (%.0f, %.0f)" cx cy
            match state.LayoutRoot with
            | Some layoutRoot ->
                match Browser.Interactive.hitTest cx (cy + state.ScrollY) layoutRoot 0.0 0.0 with
                | Some nodeId ->
                    match findLinkHref nodeId with
                    | Some href ->
                        eprintfn "[browse] Following link: %s" href
                        navigate state href
                        updateContent state width height
                        renderFrame (sprintf "click-%.0f-%.0f" cx cy) |> ignore
                    | None -> eprintfn "[browse] No link at click position"
                | None -> eprintfn "[browse] No element at click position"
            | None -> ()

        0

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
        // Init image decoder for render mode (sync so images load before render)
        try Platform.ImageDecode.init ignore
        with ex -> eprintfn "[img-decoder] init failed: %s" ex.Message
        Browser.ImageLoader.syncMode <- true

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

    // Determine initial URL and content
    let initialUrl =
        if argv.Length > 0 then argv.[0] else ""

    if initialUrl <> "" then
        try
            let html = fetchPage initialUrl
            state.History <- NavigationHistory.push initialUrl state.History
            updateChromeState state initialUrl html
            loadContent state initialUrl html
        with ex ->
            eprintfn "Failed to load initial URL: %s - %s" initialUrl ex.Message
            let fallback = "<html><body><h1>Failed to load</h1><p>" + ex.Message + "</p></body></html>"
            loadContent state "" fallback
    else
        let defaultHtml = "<html><body><h1>Hello, Browser!</h1><p>Welcome to the web browser.</p></body></html>"
        loadContent state "" defaultHtml

    // Create window
    let window = createWindow "Browser" width height

    // Wire up chrome callbacks now that we have the state
    state.Callbacks <- makeChromeCallbacks state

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

module X11App.Main

open System
open Rbt.Renderer
open Rbt.Platform
open Wisp.Reactive
open Wisp.Layout
open App.Shell.TextField
open App.Shell.Pointer
open App

// =============================================================================
// Colors (Chrome-like browser chrome)
// =============================================================================

module C =
    let tabBarBg       = Color.rgb 56uy 58uy 61uy
    let activeTabBg    = Color.rgb 241uy 243uy 244uy
    let activeTabText  = Color.rgb 60uy 64uy 67uy
    let inactiveTabBg  = Color.rgb 73uy 75uy 78uy
    let inactiveTabTxt = Color.rgb 186uy 186uy 190uy
    let navBg          = Color.rgb 241uy 243uy 244uy
    let navIcon        = Color.rgb 95uy 99uy 104uy
    let navIconDim     = Color.rgb 189uy 193uy 198uy
    let urlBg          = Color.rgb 255uy 255uy 255uy
    let urlText        = Color.rgb 32uy 33uy 36uy
    let urlBorder      = Color.rgb 218uy 220uy 224uy
    let white          = Color.rgb 255uy 255uy 255uy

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

let chromeHeight = 60.0

type BrowserState = {
    // Chrome reactive signals
    Url: Signal<string>
    CanGoBack: Signal<bool>
    CanGoForward: Signal<bool>
    Title: Signal<string>
    // URL text input state
    UrlInput: TextField
    // Content pipeline
    mutable DomRoot: Browser.MutableDom.DomNode option
    mutable Stylesheet: Browser.CssParser.StyleSheet
    mutable LayoutRoot: Browser.IncrementalLayout.MLayoutBox option
    mutable LayoutCache: Browser.IncrementalLayout.LayoutCache
    mutable ContentCmds: Cmd list
    mutable ContentHeight: float
    mutable ScrollY: float
    mutable ContentDirty: bool
    // Navigation
    mutable History: NavigationHistory
    ChromePointer: Pointer
    mutable Width: int
    mutable Height: int
    // Modifier key tracking
    mutable ShiftDown: bool
    mutable CtrlDown: bool
}

let private createState width height =
    let urlSignal = signal ""
    let urlInput =
        TextField(urlSignal, "Enter URL...",
                  { FontSize = 13.0
                    Text = C.urlText
                    Placeholder = C.navIcon
                    Selection = Color.rgb 175uy 208uy 255uy
                    Caret = C.urlText })
    {
        Url = urlSignal
        CanGoBack = signal false
        CanGoForward = signal false
        Title = signal "New Tab"
        UrlInput = urlInput
        DomRoot = None
        Stylesheet = Browser.CssParser.parse ""
        LayoutRoot = None
        LayoutCache = Browser.IncrementalLayout.emptyLayoutCache ()
        ContentCmds = []
        ContentHeight = 0.0
        ScrollY = 0.0
        ContentDirty = true
        History = NavigationHistory.empty
        ChromePointer = Pointer()
        Width = width
        Height = height
        ShiftDown = false
        CtrlDown = false
    }

// =============================================================================
// Canvas icon helpers
// =============================================================================

let inline private px' (v: float) : float<px> = LanguagePrimitives.FloatWithMeasure v

let private mkStroke w color : StrokeStyle =
    { Width = px' w; Cap = Round; Join = RoundJoin; Paint = Solid color
      DashArray = []; DashOffset = 0.0<px>; MiterLimit = 4.0 }

let private arrowLeftIcon color =
    canvasAt 16.0 16.0 (fun () ->
        [ Cmd.StrokePath(
            [ MoveTo(vec2 10.0 3.0); LineTo(vec2 4.0 8.0); LineTo(vec2 10.0 13.0) ],
            mkStroke 1.8 (color ())) ])

let private arrowRightIcon color =
    canvasAt 16.0 16.0 (fun () ->
        [ Cmd.StrokePath(
            [ MoveTo(vec2 6.0 3.0); LineTo(vec2 12.0 8.0); LineTo(vec2 6.0 13.0) ],
            mkStroke 1.8 (color ())) ])

let private reloadIcon color =
    canvasAt 16.0 16.0 (fun () ->
        let color = color ()
        [ Cmd.StrokePath(
            [ MoveTo(vec2 12.0 4.5)
              ArcTo(px' 4.5, px' 4.5, 0.0, true, false, vec2 4.0 10.0) ],
            { Width = px' 1.6; Cap = Butt; Join = RoundJoin; Paint = Solid color
              DashArray = []; DashOffset = 0.0<px>; MiterLimit = 4.0 })
          Cmd.FillPath(
            [ MoveTo(vec2 12.0 1.5); LineTo(vec2 14.5 5.0); LineTo(vec2 9.5 5.0); PathSeg.Close ],
            Solid color, EvenOdd) ])

// =============================================================================
// Helpers
// =============================================================================

/// Resolve @import url("...") directives by fetching and inlining the imported CSS.
let rec private resolveImports (cssText: string) (baseUrl: string) (depth: int) : string =
    if depth > 3 then cssText
    else
        let importRe = Text.RegularExpressions.Regex("""@import\s+url\(["']?([^"')]+)["']?\)([^;]*);""")
        let mutable result = cssText
        let mutable m = importRe.Match(result)
        while m.Success do
            let url = m.Groups.[1].Value.Trim()
            let mediaQuery = m.Groups.[2].Value.Trim().ToLower()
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
                        let css = Browser.HttpFetch.fetchString resolvedUrl
                        resolveImports css resolvedUrl (depth + 1)
                    with _ -> ""
            result <- result.Substring(0, m.Index) + imported + result.Substring(m.Index + m.Length)
            m <- importRe.Match(result, m.Index + imported.Length)
        result

/// Extract <title> text from HTML
let private pageTitle (html: string) (url: string) : string =
    let lower = html.AsSpan()
    let mutable i = 0
    let mutable found = false
    let mutable startIdx = -1
    let mutable endIdx = -1
    while i < lower.Length - 7 && not found do
        if lower.[i] = '<' &&
           (lower.[i+1] = 't' || lower.[i+1] = 'T') &&
           (lower.[i+2] = 'i' || lower.[i+2] = 'I') &&
           (lower.[i+3] = 't' || lower.[i+3] = 'T') &&
           (lower.[i+4] = 'l' || lower.[i+4] = 'L') &&
           (lower.[i+5] = 'e' || lower.[i+5] = 'E') &&
           lower.[i+6] = '>' then
            startIdx <- i + 7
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
        if url.Length > 0 then url else "Untitled"

/// Resolve relative url() references in CSS text against a base URL
let private resolveCssUrls (cssBaseUrl: string) (cssText: string) : string =
    if cssBaseUrl = "" then cssText
    else
        let re = Text.RegularExpressions.Regex("""url\(\s*["']?([^"')]+)["']?\s*\)""")
        re.Replace(cssText, fun m ->
            let url = m.Groups.[1].Value.Trim()
            if Browser.UrlResolver.isAbsoluteUrl url || url.StartsWith("data:") then
                m.Value
            else
                let resolved = Browser.UrlResolver.resolve cssBaseUrl url
                sprintf "url(\"%s\")" resolved)

/// Walk MutableDom tree rewriting relative URLs to absolute
let private resolveUrls (baseUrl: string) (node: Browser.MutableDom.DomNode) =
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

// =============================================================================
// Content pipeline
// =============================================================================

let private defaultCss = Browser.UserAgentCss.css

/// Parse HTML and set up live DOM + stylesheet
let private loadContent (state: BrowserState) (baseUrl: string) (html: string) =
    try
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom

        if baseUrl <> "" then
            resolveUrls baseUrl mutableRoot

        let inlineCss =
            Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
            |> resolveCssUrls baseUrl

        let linkedHrefs = Browser.IframeLoader.extractLinkedStylesheets dom
        let externalCss =
            linkedHrefs
            |> List.map (fun href ->
                let resolvedHref =
                    if Browser.UrlResolver.isAbsoluteUrl href then href
                    else Browser.UrlResolver.resolve baseUrl href
                try
                    let css = Browser.HttpFetch.fetchString resolvedHref
                    let css = resolveImports css resolvedHref 0
                    resolveCssUrls resolvedHref css
                with ex ->
                    eprintfn "[css] Failed to fetch stylesheet %s: %s" resolvedHref ex.Message
                    "")
            |> String.concat "\n"

        let combinedCss = defaultCss + "\n" + externalCss + "\n" + inlineCss
        let stylesheet = Browser.CssParser.parse combinedCss

        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot

        state.DomRoot <- Some mutableRoot
        state.Stylesheet <- stylesheet
        state.LayoutCache <- Browser.IncrementalLayout.emptyLayoutCache ()
        state.LayoutRoot <- None
        state.ScrollY <- 0.0
        state.ContentDirty <- true
    with ex ->
        eprintfn "HTML parse error: %s" ex.Message

// Lock to prevent concurrent updateContent from render thread and control thread
let private renderLock = obj()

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
            let f = Font.regular ()
            state.ContentCmds <- [ DrawGlyphs(vec2 20.0 40.0, Text.layout f 16.0 (sprintf "Render error: %s" ex.Message), Solid Color.red) ]
            state.ContentDirty <- false

// =============================================================================
// Navigation
// =============================================================================

let private updateChromeSignals (state: BrowserState) (url: string) (html: string) =
    let title = pageTitle html url
    state.Title.Value <- title
    state.CanGoBack.Value <- NavigationHistory.canGoBack state.History
    state.CanGoForward.Value <- NavigationHistory.canGoForward state.History

let private navigate (state: BrowserState) (window: IWindow) (url: string) =
    let resolvedUrl =
        if Browser.UrlResolver.isAbsoluteUrl url then url
        elif state.History.Current <> "" then
            Browser.UrlResolver.resolve state.History.Current url
        else url
    try
        eprintfn "[nav] Loading %s" resolvedUrl
        let html = Browser.HttpFetch.fetchString resolvedUrl
        state.History <- NavigationHistory.push resolvedUrl state.History
        // Update the URL bar text to the resolved URL
        state.Url.Value <- resolvedUrl
        state.UrlInput.MoveToEnd()
        updateChromeSignals state resolvedUrl html
        loadContent state resolvedUrl html
        window.RequestRedraw()
    with ex ->
        eprintfn "Navigation failed: %s - %s" resolvedUrl ex.Message

let private goBack (state: BrowserState) (window: IWindow) () =
    match NavigationHistory.goBack state.History with
    | Some newHistory ->
        state.History <- newHistory
        try
            let html = Browser.HttpFetch.fetchString newHistory.Current
            state.Url.Value <- newHistory.Current
            state.UrlInput.MoveToEnd()
            updateChromeSignals state newHistory.Current html
            loadContent state newHistory.Current html
            window.RequestRedraw()
        with ex ->
            eprintfn "Back navigation failed: %s" ex.Message
    | None -> ()

let private goForward (state: BrowserState) (window: IWindow) () =
    match NavigationHistory.goForward state.History with
    | Some newHistory ->
        state.History <- newHistory
        try
            let html = Browser.HttpFetch.fetchString newHistory.Current
            state.Url.Value <- newHistory.Current
            state.UrlInput.MoveToEnd()
            updateChromeSignals state newHistory.Current html
            loadContent state newHistory.Current html
            window.RequestRedraw()
        with ex ->
            eprintfn "Forward navigation failed: %s" ex.Message
    | None -> ()

let private reload (state: BrowserState) (window: IWindow) () =
    if state.History.Current <> "" then
        try
            let html = Browser.HttpFetch.fetchString state.History.Current
            updateChromeSignals state state.History.Current html
            loadContent state state.History.Current html
            window.RequestRedraw()
        with ex ->
            eprintfn "Reload failed: %s" ex.Message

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
        let trackColor = Color.rgba 0uy 0uy 0uy 20uy

        let thumbH = max 20.0 (trackH * viewportH / state.ContentHeight)
        let scrollRange = trackH - thumbH
        let maxScroll = max 1.0 (state.ContentHeight - viewportH)
        let thumbY = trackY + scrollRange * state.ScrollY / maxScroll
        let thumbRect = rect trackX thumbY trackW thumbH
        let thumbColor = Color.rgba 0uy 0uy 0uy 80uy

        [ FillRoundedRect(rect trackX trackY trackW trackH, 4.0<px>, trackColor)
          FillRoundedRect(thumbRect, 4.0<px>, thumbColor) ]

// =============================================================================
// Browser chrome
// =============================================================================

let private chromeWidget (state: BrowserState) (onBack: unit -> unit) (onForward: unit -> unit)
                         (onReload: unit -> unit) (onNavigate: string -> unit) : Element =
    let tabH = 28.0
    let navH = chromeHeight - tabH

    // Tab bar
    let tabLabel =
        let font = Font.regular ()
        let ascent = Text.ascender font 11.0
        let height = ascent - Text.descender font 11.0
        canvas 200.0 height (fun x y _ _ ->
            let title = state.Title.Peek()
            let title = if title.Length > 30 then title.Substring(0, 27) + "..." else title
            [ DrawGlyphs(vec2 x (y + ascent), Text.layout font 11.0 title, Solid C.activeTabText) ])
    let tabBar =
        background C.tabBarBg (
            heightBox tabH (
                padXY 8.0 2.0 (
                    roundedBackground 6.0 C.activeTabBg (
                        fixedWidth 200.0 (padXY 12.0 4.0 tabLabel)))))

    // Navigation buttons
    let navButton iconFn enabled action =
        let color () = if enabled () then C.navIcon else C.navIconDim
        clickable (fun () -> if enabled () then action ()) (padding 4.0 (iconFn color))

    let backBtn = navButton arrowLeftIcon state.CanGoBack.Peek onBack
    let fwdBtn = navButton arrowRightIcon state.CanGoForward.Peek onForward
    let reloadBtn = navButton reloadIcon (fun () -> true) onReload

    state.UrlInput.OnSubmit <- fun url -> if url <> "" then onNavigate url
    let urlBar =
        expanded 1 (
            roundedBackground 4.0 C.urlBorder (
                padding 1.0 (
                    roundedBackground 3.0 C.urlBg (
                        padXY 8.0 4.0 state.UrlInput.Element))))

    // Toolbar row
    let toolbar =
        background C.navBg (
            heightBox navH (
                padXY 8.0 2.0 (
                    rowA MStart CCenter 4.0 [
                        backBtn
                        fwdBtn
                        reloadBtn
                        urlBar
                    ])))

    // Full chrome
    columnA MStart CStretch 0.0 [ tabBar; toolbar ]

// =============================================================================
// Main render loop
// =============================================================================

let private sw = Diagnostics.Stopwatch()
let mutable private frameCount = 0
let mutable private lastFrameLog = 0L

let private render (state: BrowserState) (chrome: Element)
                   (width: int) (height: int) : Cmd list =
    sw.Restart()
    let chromeH = int chromeHeight

    chrome.Layout(BoxConstraints.tightWH (float width) chromeHeight)
    flushLayout ()
    let chromeCmds = chrome.Paint(0.0, 0.0)
    let chromeMs = sw.Elapsed.TotalMilliseconds

    // Content area
    let contentY = chromeH
    let viewportH = float (height - chromeH)

    // Re-render content if dirty (locked for control thread safety)
    let wasDirty = state.ContentDirty
    if state.ContentDirty then
        lock renderLock (fun () ->
            if state.ContentDirty then
                updateContent state width (height - chromeH))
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
            [ Cmd.Clip(clipPath, NonZero,
                [ Cmd.Group(Matrix3x2.translate 0.0 (float contentY - state.ScrollY), 1.0, state.ContentCmds) ]) ]
        else []

    let scrollbar = drawScrollbar state width contentY viewportH

    let result : Cmd list = [ Cmd.Clear Color.white ] @ chromeCmds @ contentCmds @ scrollbar
    let totalMs = sw.Elapsed.TotalMilliseconds

    frameCount <- frameCount + 1
    let now = Diagnostics.Stopwatch.GetTimestamp()
    let sinceLast = float (now - lastFrameLog) / float Diagnostics.Stopwatch.Frequency * 1000.0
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

let private handleInput (state: BrowserState) (window: IWindow) (chrome: Element)
                        (onNavigate: string -> unit)
                        (ev: InputEvent) =
    let chromeH = chromeHeight
    let inContent (_x: float) (y: float) = y > chromeH

    match ev with
    | Resize(w, h) ->
        state.Width <- w
        state.Height <- h
        state.ContentDirty <- true
        window.RequestRedraw()

    | MouseButton(0, true, x, y) ->
        if inContent x y then
            state.UrlInput.Blur()
            // Content click - hit test for links
            match state.LayoutRoot with
            | Some layoutRoot ->
                let contentX = x
                let contentY = y - chromeH + state.ScrollY
                match Browser.Interactive.hitTest contentX contentY layoutRoot 0.0 0.0 with
                | Some nodeId ->
                    match findLinkHref nodeId with
                    | Some href -> onNavigate href
                    | None -> ()
                | None -> ()
            | None -> ()
        else
            if not (state.ChromePointer.Down(chrome, x, y)) then state.UrlInput.Blur()
        window.RequestRedraw()

    | MouseButton(0, false, x, y) ->
        state.ChromePointer.Up(x, y)
        window.RequestRedraw()

    | MouseMove(x, y) ->
        state.ChromePointer.Move(chrome, x, y)
        if inContent x y then
            match state.LayoutRoot, state.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let contentX = x
                let contentY = y - chromeH + state.ScrollY
                let changed = Browser.Interactive.updateHoverState contentX contentY layoutRoot domRoot
                if changed then
                    state.LayoutCache <- Browser.IncrementalLayout.emptyLayoutCache ()
                    state.ContentDirty <- true
            | _ -> ()
        else
            // Clear content hover
            match state.LayoutRoot, state.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let changed = Browser.Interactive.updateHoverState -1.0 -1.0 layoutRoot domRoot
                if changed then
                    state.ContentDirty <- true
            | _ -> ()
        window.RequestRedraw()

    | MouseLeave ->
        state.ChromePointer.Leave()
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

    | KeyDown(keycode, _keysym) ->
        // Track modifier state
        match keycode with
        | 50 | 62 -> state.ShiftDown <- true
        | 37 | 105 -> state.CtrlDown <- true
        | _ -> ()

        if keycode = 9 then // Escape
            window.Close()
        elif not (KeyMap.isModifier keycode) then
            match KeyMap.translate keycode state.ShiftDown with
            | Some key when state.UrlInput.IsFocused ->
                state.UrlInput.HandleKey(key, state.ShiftDown, state.CtrlDown) |> ignore
            | _ -> ()
        window.RequestRedraw()

    | KeyUp(keycode, _keysym) ->
        match keycode with
        | 50 | 62 -> state.ShiftDown <- false
        | 37 | 105 -> state.CtrlDown <- false
        | _ -> ()

    | ModifiersChanged(shift, ctrl, _) ->
        state.ShiftDown <- shift
        state.CtrlDown <- ctrl
    | FocusChange false -> state.UrlInput.Blur()
    | Close -> window.Close()
    | _ -> ()

// =============================================================================
// Display server detection
// =============================================================================

let private createWindow (title: string) (width: int) (height: int) : IWindow =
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
// Headed control protocol (window + stdin/stdout)
// =============================================================================

/// Capture current content as PNG bytes using a separate raster backend.
/// Renders content-only (no chrome) at the window's current size.
let private captureContentPng (state: BrowserState) (rasterBackend: Backend) : byte[] =
    lock renderLock (fun () ->
        let contentH = state.Height - int chromeHeight
        if state.ContentDirty then
            updateContent state state.Width contentH

        let maxScroll = max 0.0 (state.ContentHeight - float contentH)
        let scrollY = max 0.0 (min maxScroll state.ScrollY)

        let cmds : Cmd list =
            if state.ContentCmds.IsEmpty then
                [ Cmd.Clear Color.white ]
            else
                [ Cmd.Clear Color.white
                  Cmd.Group(Matrix3x2.translate 0.0 (-scrollY), 1.0, state.ContentCmds) ]

        rasterBackend.Init state.Width state.Height
        rasterBackend.Submit cmds
        let fb = rasterBackend.Finish()
        Control.encodePng fb)

/// Start a background thread that reads commands from stdin and controls
/// the browser. The window stays open and visible, showing the same content.
let private startControlThread (state: BrowserState) (window: IWindow) (onNavigate: string -> unit) =
    let rasterBackend = Raster.create()
    let stdout = Console.OpenStandardOutput()
    let stdoutWriter = new IO.StreamWriter(stdout, Text.Encoding.UTF8, AutoFlush = true)
    let respondLock = obj()
    let respond (s: string) = lock respondLock (fun () -> stdoutWriter.WriteLine(s))

    let thread = Threading.Thread(fun () ->
        respond "ready"

        let mutable running = true
        while running do
            let line =
                try Console.ReadLine()
                with _ -> null
            if line = null then
                running <- false
            else
                let parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)
                if parts.Length = 0 then () else
                let cmd = parts.[0].ToLower()
                let arg = if parts.Length > 1 then parts.[1].Trim() else ""

                match cmd with
                | "navigate" ->
                    if arg = "" then
                        respond "error missing-url"
                    else
                        let url =
                            if Browser.UrlResolver.isAbsoluteUrl arg then arg
                            elif arg.StartsWith("data:") then arg
                            elif state.History.Current <> "" then
                                Browser.UrlResolver.resolve state.History.Current arg
                            else arg
                        try
                            eprintfn "[control] Navigating to %s" url
                            let html =
                                if url.StartsWith("data:") then
                                    let afterScheme = url.Substring(5)
                                    let commaIdx = afterScheme.IndexOf(',')
                                    if commaIdx >= 0 then
                                        let meta = afterScheme.Substring(0, commaIdx).ToLower()
                                        let payload = afterScheme.Substring(commaIdx + 1)
                                        if meta.Contains("base64") then
                                            let bytes = Convert.FromBase64String(payload)
                                            Text.Encoding.UTF8.GetString(bytes)
                                        else
                                            Uri.UnescapeDataString(payload)
                                    else afterScheme
                                else
                                    Browser.HttpFetch.fetchString url
                            // Use the main navigate function which updates history, chrome, and content
                            state.History <- NavigationHistory.push url state.History
                            state.Url.Value <- url
                            state.UrlInput.MoveToEnd()
                            let title = pageTitle html url
                            state.Title.Value <- title
                            state.CanGoBack.Value <- NavigationHistory.canGoBack state.History
                            state.CanGoForward.Value <- NavigationHistory.canGoForward state.History
                            loadContent state url html
                            window.RequestRedraw()
                            respond (sprintf "ok %s" title)
                        with ex ->
                            respond (sprintf "error %s" (ex.Message.Replace('\n', ' ')))

                | "render" ->
                    eprintfn "[control] Rendering %dx%d" state.Width state.Height
                    let pngBytes = captureContentPng state rasterBackend
                    if arg <> "" then
                        try
                            IO.File.WriteAllBytes(arg, pngBytes)
                            respond (sprintf "png-file %s" arg)
                        with ex ->
                            respond (sprintf "error %s" (ex.Message.Replace('\n', ' ')))
                    else
                        lock respondLock (fun () ->
                            stdoutWriter.WriteLine(sprintf "png %d" pngBytes.Length)
                            stdoutWriter.Flush()
                            stdout.Write(pngBytes, 0, pngBytes.Length)
                            stdout.Flush())

                | "scroll" ->
                    match Double.TryParse(arg) with
                    | true, dy ->
                        state.ScrollY <- state.ScrollY + dy
                        let viewportH = float state.Height - chromeHeight
                        let maxScroll = max 0.0 (state.ContentHeight - viewportH)
                        state.ScrollY <- max 0.0 (min maxScroll state.ScrollY)
                        window.RequestRedraw()
                        respond (sprintf "ok %.0f" state.ScrollY)
                    | _ -> respond "error invalid-scroll-value"

                | "scroll-to" ->
                    match Double.TryParse(arg) with
                    | true, y ->
                        state.ScrollY <- y
                        let viewportH = float state.Height - chromeHeight
                        let maxScroll = max 0.0 (state.ContentHeight - viewportH)
                        state.ScrollY <- max 0.0 (min maxScroll state.ScrollY)
                        window.RequestRedraw()
                        respond (sprintf "ok %.0f" state.ScrollY)
                    | _ -> respond "error invalid-scroll-value"

                | "title" ->
                    respond (sprintf "ok %s" (state.Title.Peek()))

                | "url" ->
                    respond (sprintf "ok %s" state.History.Current)

                | "content-height" ->
                    lock renderLock (fun () ->
                        if state.ContentDirty then
                            updateContent state state.Width (state.Height - int chromeHeight))
                    respond (sprintf "ok %.0f" state.ContentHeight)

                | "load-html" ->
                    match Int32.TryParse(arg) with
                    | true, lineCount when lineCount > 0 ->
                        let lines = ResizeArray<string>()
                        for _ = 1 to lineCount do
                            let l = Console.ReadLine()
                            if l <> null then lines.Add(l)
                        let html = String.Join("\n", lines)
                        loadContent state "" html
                        window.RequestRedraw()
                        respond (sprintf "ok %s" (state.Title.Peek()))
                    | _ -> respond "error usage: load-html <line-count>"

                | "quit" ->
                    respond "ok"
                    running <- false
                    window.Close()

                | _ ->
                    respond (sprintf "error unknown-command: %s" cmd)

        eprintfn "[control] Thread exiting")

    thread.IsBackground <- true
    thread.Name <- "ControlProtocol"
    thread.Start()

// =============================================================================
// Entry point
// =============================================================================

[<EntryPoint>]
let main argv =
    Browser.EngineHost.install ()
    let args = argv |> Array.toList

    // Headless control mode: --control --headless
    if List.contains "--control" args && List.contains "--headless" args then
        let controlArgs = argv |> Array.filter (fun a -> a <> "--control" && a <> "--headless")
        exit (Control.run controlArgs)

    let controlMode = List.contains "--control" args
    let nonFlagArgs = args |> List.filter (fun a -> not (a.StartsWith("--")))

    let width = 1024
    let height = 768

    let state = createState width height

    // Create window
    let window = createWindow "Browser" width height

    // Wire up navigation callbacks
    let onNavigate url = navigate state window url
    let onBack = goBack state window
    let onForward = goForward state window
    let onReload = reload state window

    // Focus the URL bar by default
    state.UrlInput.Focus()
    let chrome = createRoot (fun _ -> chromeWidget state onBack onForward onReload onNavigate)

    // Load initial URL or default page
    let initialUrl =
        match nonFlagArgs with
        | url :: _ -> url
        | [] -> ""

    if initialUrl <> "" then
        try
            let html = Browser.HttpFetch.fetchString initialUrl
            state.History <- NavigationHistory.push initialUrl state.History
            state.Url.Value <- initialUrl
            state.UrlInput.MoveToEnd()
            updateChromeSignals state initialUrl html
            loadContent state initialUrl html
        with ex ->
            eprintfn "Failed to load initial URL: %s - %s" initialUrl ex.Message
            let fallback = "<html><body><h1>Failed to load</h1><p>" + ex.Message + "</p></body></html>"
            loadContent state "" fallback
    else
        let defaultHtml = "<html><body><h1>Hello, Browser!</h1><p>Welcome to the web browser. Type a URL above and press Enter.</p></body></html>"
        loadContent state "" defaultHtml

    // Start image decoder
    try Platform.ImageDecode.init (fun () ->
            state.ContentDirty <- true
            window.RequestRedraw())
    with ex -> eprintfn "[img-decoder] init failed: %s (image decode disabled)" ex.Message

    // Start control protocol thread if --control
    if controlMode then
        startControlThread state window onNavigate

    // Run
    printfn "Starting browser (%dx%d)%s" width height (if controlMode then " [control]" else "")
    window.Run(
        (fun ev -> handleInput state window chrome onNavigate ev),
        (fun w h ->
            state.Width <- w
            state.Height <- h
            render state chrome w h))

    0

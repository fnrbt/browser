/// Main browser application entry point
module App.BrowserApp

open System
open FsPdf
open Renderer
open Platform
open Composit.Ui.Reactive
open Composit.Ui.Widget
open Composit.Ui.Layout
open Composit.Ui.Render
open App.Chrome
open App.BrowserDomBridge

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
// Per-tab state
// =============================================================================

type TabState = {
    mutable DomRoot: Browser.MutableDom.DomNode option
    mutable Stylesheet: Browser.CssParser.StyleSheet
    mutable LayoutRoot: Browser.IncrementalLayout.MLayoutBox option
    mutable LayoutCache: Browser.IncrementalLayout.LayoutCache
    mutable ContentCmds: Cmd list
    mutable ContentHeight: float
    mutable ContentDirty: bool
    mutable CurrentHtml: string
    mutable CurrentCss: string
    mutable History: NavigationHistory
    mutable PageJsBridge: PageJsBridge option
    mutable FocusedHandle: int option
    mutable PdfViewer: PdfViewer.ViewerState option
    mutable PdfFilename: string option
    mutable FormValues: Map<Browser.MutableDom.NodeId, string>
    ContentScrollX: Signal<float>
    ContentScrollY: Signal<float>
    // Per-tab bridge state (IDB handles, session storage, canvas state)
    mutable BridgeState: BrowserDomBridge.BridgeTabState
}

let private createTabState () : TabState = {
    DomRoot = None
    Stylesheet = Browser.CssParser.parse ""
    LayoutRoot = None
    LayoutCache = Map.empty
    ContentCmds = []
    ContentHeight = 0.0
    ContentDirty = true
    CurrentHtml = ""
    CurrentCss = ""
    History = NavigationHistory.empty
    PageJsBridge = None
    FocusedHandle = None
    PdfViewer = None
    PdfFilename = None
    FormValues = Map.empty
    ContentScrollX = signal 0.0
    ContentScrollY = signal 0.0
    BridgeState = BrowserDomBridge.freshBridgeState()
}

// =============================================================================
// Browser state
// =============================================================================

type BrowserState = {
    Chrome: ChromeState
    mutable Width: int
    mutable Height: int
    mutable UILayout: LayoutNode option
    mutable LastUiHover: (bool -> unit) option
    mutable LastMouse: float * float
    mutable Callbacks: ChromeCallbacks
    // Keyboard modifier state
    mutable ShiftDown: bool
    mutable CtrlDown: bool
    // Zoom
    mutable ZoomLevel: float
    // Status bar
    HoveredLink: Signal<string>
    // Adblock engine
    mutable Adblock: Browser.AdblockEngine.AdblockState option
    // Storage engine
    mutable Storage: Storage.StorageEngine.StorageEngine option
    // Tab management
    mutable Tabs: Map<int, TabState>
    mutable ActiveTabId: int
    mutable NextTabId: int
}

/// Get the active tab state
let inline private getActiveTab (state: BrowserState) : TabState =
    state.Tabs.[state.ActiveTabId]

let private createBrowserState width height =
    let tab0 = createTabState()
    {
        Chrome = createChromeState()
        Width = width
        Height = height
        UILayout = None
        LastUiHover = None
        LastMouse = (0.0, 0.0)
        Callbacks = defaultCallbacks
        ShiftDown = false
        CtrlDown = false
        ZoomLevel = 1.0
        HoveredLink = signal ""
        Adblock = None
        Storage = None
        Tabs = Map.ofList [ (0, tab0) ]
        ActiveTabId = 0
        NextTabId = 1
    }

// =============================================================================
// Helpers
// =============================================================================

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
                        let css = Browser.HttpFetch.fetchString resolvedUrl
                        resolveImports css resolvedUrl (depth + 1)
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
    let tab = getActiveTab state
    try
        BrowserDomBridge.clearDomBridgeHandlers ()
        BrowserDomBridge.setLayoutContext None None
        tab.PageJsBridge <- None
        tab.FocusedHandle <- None
        tab.PdfViewer <- None
        tab.PdfFilename <- None
        let scriptEntries = BrowserDomBridge.extractScripts html
        let scripts =
            scriptEntries |> List.choose (fun entry ->
                match entry with
                | BrowserDomBridge.InlineScript code -> Some code
                | BrowserDomBridge.ExternalScript url ->
                    let resolved =
                        if Browser.UrlResolver.isAbsoluteUrl url then url
                        else Browser.UrlResolver.resolve baseUrl url
                    try
                        Some (Browser.HttpFetch.fetchString resolved)
                    with ex ->
                        eprintfn "[script] Failed to fetch %s: %s" resolved ex.Message
                        None)
        let inlineScripts = scripts
        if System.Environment.GetEnvironmentVariable("JS_BRIDGE_DEBUG") = "1" then
            eprintfn "[js-bridge] scripts found: %d (from %d entries)" inlineScripts.Length scriptEntries.Length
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
                    let css = Browser.HttpFetch.fetchString resolvedHref
                    let css = resolveImports css resolvedHref 0
                    // Resolve relative url() in CSS against the stylesheet's URL
                    resolveCssUrls resolvedHref css
                with ex ->
                    eprintfn "[css] Failed to fetch stylesheet %s: %s" resolvedHref ex.Message
                    "")
            |> String.concat "\n"

        // Cascade: default < external < inline
        let combinedCss = defaultCss + "\n" + externalCss + "\n" + inlineCss
        tab.CurrentCss <- externalCss + "\n" + inlineCss
        let stylesheet = Browser.CssParser.parse combinedCss

        tab.DomRoot <- Some mutableRoot
        tab.Stylesheet <- stylesheet
        BrowserDomBridge.setStyleContext stylesheet (Some mutableRoot)

        // Register nodes for hit testing
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot

        if not inlineScripts.IsEmpty then
            // Initialize storage engine lazily
            if state.Storage.IsNone then
                state.Storage <- Some (Storage.StorageEngine.init())
                // Wire cookie jar into HTTP layer
                Browser.HttpFetch.cookieJar <- Some (Storage.StorageEngine.getCookieJar state.Storage.Value)
            // Extract origin from URL
            let pageOrigin =
                try
                    let uri = System.Uri(baseUrl)
                    sprintf "%s://%s" uri.Scheme uri.Authority
                with _ -> "file://"
            tab.PageJsBridge <- BrowserDomBridge.applyInlineScripts mutableRoot inlineScripts (Some state.Storage.Value) (Some pageOrigin)
        tab.FormValues <- Map.empty
        tab.LayoutCache <- Map.empty
        tab.LayoutRoot <- None
        tab.ContentScrollX.Value <- 0.0
        tab.ContentScrollY.Value <- 0.0
        tab.ContentDirty <- true
        tab.CurrentHtml <- html
        Browser.Selection.clearSelection ()
        Browser.Selection.clearEditFocus ()
    with ex ->
        BrowserDomBridge.clearDomBridgeHandlers ()
        tab.PageJsBridge <- None
        tab.FocusedHandle <- None
        tab.PdfViewer <- None
        tab.PdfFilename <- None
        tab.FormValues <- Map.empty
        eprintfn "HTML parse error: %s" ex.Message

let private loadPdfContent (state: BrowserState) (url: string) (bytes: byte[]) =
    let tab = getActiveTab state
    try
        BrowserDomBridge.clearDomBridgeHandlers ()
        tab.PageJsBridge <- None
        tab.FocusedHandle <- None
        tab.DomRoot <- None
        tab.LayoutRoot <- None
        tab.LayoutCache <- Map.empty
        tab.ContentCmds <- []
        tab.ContentHeight <- 0.0
        tab.CurrentHtml <- ""
        tab.CurrentCss <- ""
        tab.ContentScrollX.Value <- 0.0
        tab.ContentScrollY.Value <- 0.0
        tab.FormValues <- Map.empty
        let doc = Pdf.openData bytes
        tab.PdfViewer <- Some (PdfViewer.createState doc)
        tab.PdfFilename <-
            try
                Some (IO.Path.GetFileName(System.Uri(url).LocalPath))
            with _ ->
                Some (IO.Path.GetFileName(url))
        tab.ContentDirty <- false
    with ex ->
        eprintfn "PDF load error: %s" ex.Message
        let fallback = "<html><body><h1>Failed to load PDF</h1><p>" + ex.Message + "</p></body></html>"
        loadContent state "" fallback

/// Re-layout and re-paint content
let private updateContent (state: BrowserState) (width: int) (height: int) =
    let tab = getActiveTab state
    match tab.PdfViewer, tab.DomRoot with
    | Some viewer, _ ->
        viewer.ViewportWidth.Value <- float width
        viewer.ViewportHeight.Value <- float height
        tab.ContentDirty <- false
    | None, None -> ()
    | None, Some domRoot ->
        // Clear dirty flag BEFORE rendering so events arriving during paint re-set it
        tab.ContentDirty <- false
        try
            let ctx = Browser.Units.Context.defaults
            let stats = Browser.IncrementalLayout.createStats()
            let layoutWidth = float width / state.ZoomLevel
            let (layoutBox, newCache) =
                Browser.IncrementalLayout.layoutRoot
                    domRoot layoutWidth (float height) tab.Stylesheet ctx tab.LayoutCache stats
            tab.LayoutRoot <- Some layoutBox
            tab.LayoutCache <- newCache
            tab.ContentHeight <- layoutBox.height

            // Update layout context for getBoundingClientRect / offset dimensions
            let handles = tab.PageJsBridge |> Option.map (fun b -> b.Handles)
            BrowserDomBridge.setLayoutContext (Some layoutBox) handles
            BrowserDomBridge.setStyleContext tab.Stylesheet tab.DomRoot

            Browser.Selection.setDomRoot domRoot
            Browser.Paint.setFormValues tab.FormValues
            Browser.Paint.setCanvasFramebuffers (Some (App.BrowserDomBridge.getCanvasFramebuffers()))
            let ops = Browser.Paint.paint layoutBox
            tab.ContentCmds <- Browser.RendererBackend.translate ops
        with ex ->
            eprintfn "HTML render error: %s" ex.Message
            let font = font()
            tab.ContentCmds <- [ DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 (sprintf "Render error: %s" ex.Message), Solid Color.red) ]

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
        let font = font()
        [ Clear (Color.rgb 30uy 30uy 40uy)
          DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 (sprintf "Render error: %s" ex.Message), Solid Color.red) ]

// =============================================================================
// Page fetching and navigation
// =============================================================================

/// Walk up from a DOM node to find an <a> ancestor with href
let private findLinkHrefInNode (node: Browser.MutableDom.DomNode) : string option =
    let rec walk (node: Browser.MutableDom.DomNode) =
        match node.kind with
        | Browser.MutableDom.ElementNode(tag, attrs, _, _) when tag = "a" ->
            Map.tryFind "href" attrs
        | _ ->
            match node.parent with
            | Some parent -> walk parent
            | None -> None
    walk node

let private findLinkHref (nodeId: Browser.MutableDom.NodeId) : string option =
    match Browser.Interactive.getNodeById nodeId with
    | Some node -> findLinkHrefInNode node
    | None -> None

/// Fetch HTML content from a URL (HTTP) or file path (local)
let private fetchPage (url: string) : string =
    Browser.HttpFetch.fetchString url

let private fetchBytesWithContentType (url: string) =
    Browser.HttpFetch.fetchBytesWithContentType url

let private isPdfContent (url: string) (contentType: string option) (bytes: byte[]) =
    let ctIsPdf =
        match contentType with
        | Some ct -> ct.IndexOf("pdf", StringComparison.OrdinalIgnoreCase) >= 0
        | None -> false
    let urlIsPdf = url.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
    let bytesArePdf =
        bytes.Length >= 4
        && bytes.[0] = byte '%'
        && bytes.[1] = byte 'P'
        && bytes.[2] = byte 'D'
        && bytes.[3] = byte 'F'
    ctIsPdf || urlIsPdf || bytesArePdf

let private refreshInteractiveTree (state: BrowserState) =
    let tab = getActiveTab state
    match tab.DomRoot with
    | Some domRoot ->
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode domRoot
    | None -> ()

let private markBridgeMutation (state: BrowserState) =
    let tab = getActiveTab state
    refreshInteractiveTree state
    tab.LayoutCache <- Map.empty
    tab.ContentDirty <- true

let private dispatchClickToJs (state: BrowserState) (targetNode: Browser.MutableDom.DomNode) (x: float) (y: float) : bool option =
    let tab = getActiveTab state
    match tab.PageJsBridge with
    | None -> None
    | Some bridge ->
        BrowserDomBridge.dispatchClickToJs bridge targetNode x y (fun () -> markBridgeMutation state)

let private dispatchKeyToJs (state: BrowserState) (eventType: string) (key: string) (ctrlDown: bool) (shiftDown: bool) : bool option =
    let tab = getActiveTab state
    match tab.PageJsBridge with
    | None -> None
    | Some _ ->
        BrowserDomBridge.dispatchKeyToJs eventType key ctrlDown shiftDown (fun () ->
            tab.LayoutCache <- Map.empty
            tab.ContentDirty <- true)

let private dispatchSimpleEventToJs (state: BrowserState) (targetNode: Browser.MutableDom.DomNode) (eventType: string) =
    let tab = getActiveTab state
    match tab.PageJsBridge with
    | None -> ()
    | Some bridge ->
        ignore (BrowserDomBridge.dispatchHostEventToJs bridge targetNode eventType true false (fun () ->
            tab.LayoutCache <- Map.empty
            tab.ContentDirty <- true))

let private isFocusableNode (node: Browser.MutableDom.DomNode) : bool =
    match node.kind with
    | Browser.MutableDom.ElementNode (tag, attrs, _, _) ->
        tag.Equals("input", StringComparison.OrdinalIgnoreCase)
        || tag.Equals("button", StringComparison.OrdinalIgnoreCase)
        || tag.Equals("textarea", StringComparison.OrdinalIgnoreCase)
        || tag.Equals("select", StringComparison.OrdinalIgnoreCase)
        || attrs.ContainsKey("tabindex")
    | _ -> false

let private isTextInputNode (node: Browser.MutableDom.DomNode) : bool =
    match node.kind with
    | Browser.MutableDom.ElementNode (tag, attrs, _, _) when tag.Equals("input", StringComparison.OrdinalIgnoreCase) ->
        let inputType = attrs.TryFind "type" |> Option.defaultValue "text" |> fun t -> t.ToLowerInvariant()
        inputType = "text" || inputType = "password" || inputType = ""
    | Browser.MutableDom.ElementNode (tag, _, _, _) when tag.Equals("textarea", StringComparison.OrdinalIgnoreCase) ->
        true
    | _ -> false

let private isTextInput (nodeId: Browser.MutableDom.NodeId) : bool =
    match Browser.Interactive.getNodeById nodeId with
    | Some node -> isTextInputNode node
    | None -> false

let private getFormValue (state: BrowserState) (nodeId: Browser.MutableDom.NodeId) : string =
    let tab = getActiveTab state
    match Map.tryFind nodeId tab.FormValues with
    | Some value -> value
    | None ->
        match Browser.Interactive.getNodeById nodeId with
        | Some node -> Browser.MutableDom.getAttribute node "value" |> Option.defaultValue ""
        | None -> ""

let private setFormValue (state: BrowserState) (nodeId: Browser.MutableDom.NodeId) (value: string) =
    let tab = getActiveTab state
    tab.FormValues <- Map.add nodeId value tab.FormValues
    match Browser.Interactive.getNodeById nodeId with
    | Some node ->
        Browser.MutableDom.setAttribute node "value" value
        markBridgeMutation state
    | None -> ()

let private tryFindLayoutBoxByNodeId (layoutRoot: Browser.IncrementalLayout.MLayoutBox) (nodeId: Browser.MutableDom.NodeId) =
    let rec walk (box: Browser.IncrementalLayout.MLayoutBox) =
        if box.nodeId = nodeId then Some box
        else box.children |> List.tryPick walk
    walk layoutRoot

let private setInputCaretFromClick (state: BrowserState) (nodeId: Browser.MutableDom.NodeId) (contentX: float) =
    let tab = getActiveTab state
    match tab.LayoutRoot |> Option.bind (fun layoutRoot -> tryFindLayoutBoxByNodeId layoutRoot nodeId) with
    | Some box ->
        let value = getFormValue state nodeId
        let displayText =
            match Browser.Interactive.getNodeById nodeId with
            | Some node ->
                match node.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) ->
                    let inputType = attrs.TryFind "type" |> Option.defaultValue "text" |> fun t -> t.ToLowerInvariant()
                    if inputType = "password" then System.String('\u2022', value.Length) else value
                | _ -> value
            | None -> value
        let textLeft = box.x + 4.0
        let relX = max 0.0 (contentX - textLeft)
        let mutable best = 0
        let mutable bestDist = System.Double.MaxValue
        for i = 0 to displayText.Length do
            let prefix = displayText.Substring(0, i)
            let px = Browser.FontCache.measureTextForStyle box.style prefix
            let dist = abs (px - relX)
            if dist < bestDist then
                best <- i
                bestDist <- dist
        Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; CharOffset = best }
    | None ->
        let value = getFormValue state nodeId
        Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; CharOffset = value.Length }

let private dispatchInputEventToJs (state: BrowserState) (nodeId: Browser.MutableDom.NodeId) =
    match Browser.Interactive.getNodeById nodeId with
    | Some node -> dispatchSimpleEventToJs state node "input"
    | None -> ()

let private dispatchChangeEventToJs (state: BrowserState) (nodeId: Browser.MutableDom.NodeId) =
    match Browser.Interactive.getNodeById nodeId with
    | Some node -> dispatchSimpleEventToJs state node "change"
    | None -> ()

let private applyTextInputEdit (state: BrowserState) (key: string) : bool =
    match Browser.Selection.focusedEditableId with
    | Some nodeId when isTextInput nodeId ->
        let value = getFormValue state nodeId
        let caretPos =
            match Browser.Selection.getCaretPosition() with
            | Some pos -> min (max 0 pos.CharOffset) value.Length
            | None -> value.Length
        match key with
        | "Backspace" when caretPos > 0 ->
            let newValue = value.Substring(0, caretPos - 1) + value.Substring(caretPos)
            setFormValue state nodeId newValue
            Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; CharOffset = caretPos - 1 }
            true
        | "Delete" when caretPos < value.Length ->
            let newValue = value.Substring(0, caretPos) + value.Substring(caretPos + 1)
            setFormValue state nodeId newValue
            Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; CharOffset = caretPos }
            true
        | "ArrowLeft" ->
            Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; CharOffset = max 0 (caretPos - 1) }
            true
        | "ArrowRight" ->
            Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; CharOffset = min value.Length (caretPos + 1) }
            true
        | "Home" ->
            Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; CharOffset = 0 }
            true
        | "End" ->
            Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; CharOffset = value.Length }
            true
        | "Enter" ->
            dispatchChangeEventToJs state nodeId
            true
        | _ when key.Length = 1 && not state.CtrlDown ->
            let newValue = value.Substring(0, caretPos) + key + value.Substring(caretPos)
            setFormValue state nodeId newValue
            Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; CharOffset = caretPos + key.Length }
            dispatchInputEventToJs state nodeId
            true
        | _ -> false
    | _ -> false

let private pressKeyInPage (state: BrowserState) (key: string) : bool =
    let tab = getActiveTab state
    let keyDownAllowed = defaultArg (dispatchKeyToJs state "keydown" key state.CtrlDown state.ShiftDown) true
    let edited = if keyDownAllowed then applyTextInputEdit state key else false
    ignore (dispatchKeyToJs state "keyup" key state.CtrlDown state.ShiftDown)
    keyDownAllowed || edited || tab.PageJsBridge.IsSome || Browser.Selection.hasEditFocus()

let private dispatchFocusChangeToJs (state: BrowserState) (nextFocus: Browser.MutableDom.DomNode option) =
    let tab = getActiveTab state
    match tab.PageJsBridge with
    | None -> ()
    | Some bridge ->
        tab.FocusedHandle <-
            BrowserDomBridge.dispatchFocusChangeToJs bridge tab.FocusedHandle nextFocus (fun () ->
                tab.LayoutCache <- Map.empty
                tab.ContentDirty <- true)

/// Build tab list for chrome from current tabs map
let private buildChromeTabList (state: BrowserState) : TabInfo list =
    state.Tabs
    |> Map.toList
    |> List.map (fun (id, tab) ->
        let title =
            match tab.PdfFilename with
            | Some name when name <> "" -> name
            | _ ->
                if tab.CurrentHtml <> "" then pageTitle tab.CurrentHtml tab.History.Current
                elif tab.History.Current <> "" then tab.History.Current
                else "New Tab"
        let url = tab.History.Current
        { Id = id; Title = title; Url = url })

/// Update chrome state to reflect current navigation
let private updateChromeState (state: BrowserState) (url: string) (html: string) =
    let tab = getActiveTab state
    state.Chrome.Url.Value <- url
    state.Chrome.UrlInput.Value <- url
    state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack tab.History
    state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward tab.History
    state.Chrome.ActiveTabId.Value <- state.ActiveTabId
    state.Chrome.Tabs.Value <- buildChromeTabList state

let private updateChromePdfState (state: BrowserState) (url: string) =
    let tab = getActiveTab state
    state.Chrome.Url.Value <- url
    state.Chrome.UrlInput.Value <- url
    state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack tab.History
    state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward tab.History
    state.Chrome.ActiveTabId.Value <- state.ActiveTabId
    state.Chrome.Tabs.Value <- buildChromeTabList state

let private loadUrlIntoState (state: BrowserState) (resolvedUrl: string) =
    let bytes, contentType = fetchBytesWithContentType resolvedUrl
    if isPdfContent resolvedUrl contentType bytes then
        loadPdfContent state resolvedUrl bytes
        updateChromePdfState state resolvedUrl
    else
        let html = Text.Encoding.UTF8.GetString(bytes)
        updateChromeState state resolvedUrl html
        loadContent state resolvedUrl html

/// Navigate to a URL: fetch, push history, load content
let private navigate (state: BrowserState) (url: string) =
    let tab = getActiveTab state
    // Resolve relative URL against current page
    let resolvedUrl =
        if Browser.UrlResolver.isAbsoluteUrl url then url
        elif tab.History.Current <> "" then
            Browser.UrlResolver.resolve tab.History.Current url
        else url
    try
        tab.History <- NavigationHistory.push resolvedUrl tab.History
        loadUrlIntoState state resolvedUrl
    with ex ->
        eprintfn "Navigation failed: %s - %s" resolvedUrl ex.Message

/// Click content at viewport coordinates (x, y). Returns true if a link was followed.
let private clickContentAt (state: BrowserState) (x: float) (y: float) : bool =
    let tab = getActiveTab state
    let scrollY = tab.ContentScrollY.Peek()
    match tab.LayoutRoot with
    | Some layoutRoot ->
        let contentY = y + scrollY
        match Browser.Interactive.hitTest x contentY layoutRoot 0.0 0.0 with
        | Some nodeId ->
            match Browser.Interactive.getNodeById nodeId with
            | Some targetNode ->
                let focusTarget =
                    if isFocusableNode targetNode then Some targetNode else None
                dispatchFocusChangeToJs state focusTarget
                let isInput = isTextInputNode targetNode
                if isInput then
                    Browser.Selection.clearSelection ()
                    Browser.Selection.setEditFocus targetNode.id
                    setInputCaretFromClick state targetNode.id x
                else
                    Browser.Selection.clearSelection ()
                    Browser.Selection.clearEditFocus ()
                let defaultAllowed = defaultArg (dispatchClickToJs state targetNode x y) true
                let href = findLinkHrefInNode targetNode
                if defaultAllowed && not isInput then
                    match href with
                    | Some nextHref ->
                        navigate state nextHref
                        true
                    | None -> tab.PageJsBridge.IsSome
                else
                    true
            | None -> false
        | None -> false
    | None -> false

/// Go back in history
let private goBack (state: BrowserState) () =
    let tab = getActiveTab state
    match NavigationHistory.goBack tab.History with
    | Some newHistory ->
        tab.History <- newHistory
        try
            loadUrlIntoState state newHistory.Current
        with ex ->
            eprintfn "Back navigation failed: %s" ex.Message
    | None -> ()

/// Go forward in history
let private goForward (state: BrowserState) () =
    let tab = getActiveTab state
    match NavigationHistory.goForward tab.History with
    | Some newHistory ->
        tab.History <- newHistory
        try
            loadUrlIntoState state newHistory.Current
        with ex ->
            eprintfn "Forward navigation failed: %s" ex.Message
    | None -> ()

/// Reload current page
let private reload (state: BrowserState) () =
    let tab = getActiveTab state
    if tab.History.Current <> "" then
        try
            loadUrlIntoState state tab.History.Current
        with ex ->
            eprintfn "Reload failed: %s" ex.Message

/// Switch active tab (saves current, restores new)
let private switchToTab (state: BrowserState) (newTabId: int) =
    if newTabId <> state.ActiveTabId && Map.containsKey newTabId state.Tabs then
        // Save current tab's bridge state
        let curTab = getActiveTab state
        curTab.BridgeState <- BrowserDomBridge.saveBridgeState()
        // Switch
        state.ActiveTabId <- newTabId
        let newTab = getActiveTab state
        // Restore new tab's bridge state
        BrowserDomBridge.restoreBridgeState newTab.BridgeState
        // Update chrome
        let url = newTab.History.Current
        state.Chrome.Url.Value <- url
        state.Chrome.UrlInput.Value <- url
        state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack newTab.History
        state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward newTab.History
        state.Chrome.ActiveTabId.Value <- newTabId
        state.Chrome.Tabs.Value <- buildChromeTabList state
        newTab.ContentDirty <- true

/// Create a new tab and switch to it
let private newTab (state: BrowserState) () =
    let tabId = state.NextTabId
    state.NextTabId <- tabId + 1
    let tab = createTabState()
    state.Tabs <- Map.add tabId tab state.Tabs
    switchToTab state tabId
    // Load a blank page
    let defaultHtml = "<html><body></body></html>"
    loadContent state "" defaultHtml

/// Close a tab
let private closeTab (state: BrowserState) (tabId: int) =
    if Map.count state.Tabs > 1 then
        state.Tabs <- Map.remove tabId state.Tabs
        if state.ActiveTabId = tabId then
            // Switch to an adjacent tab
            let remaining = state.Tabs |> Map.toList |> List.map fst
            let nextId = remaining |> List.head
            state.ActiveTabId <- nextId
            let newTab = getActiveTab state
            BrowserDomBridge.restoreBridgeState newTab.BridgeState
            let url = newTab.History.Current
            state.Chrome.Url.Value <- url
            state.Chrome.UrlInput.Value <- url
            state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack newTab.History
            state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward newTab.History
        state.Chrome.ActiveTabId.Value <- state.ActiveTabId
        state.Chrome.Tabs.Value <- buildChromeTabList state
        (getActiveTab state).ContentDirty <- true

/// Create ChromeCallbacks wired to navigation functions
let private makeChromeCallbacks (state: BrowserState) : ChromeCallbacks = {
    OnNavigate = navigate state
    OnBack = goBack state
    OnForward = goForward state
    OnReload = reload state
    OnNewTab = newTab state
    OnCloseTab = closeTab state
    OnSelectTab = fun id -> switchToTab state id
}

// =============================================================================
// Main render loop
// =============================================================================

let private sw = System.Diagnostics.Stopwatch()
let mutable private frameCount = 0
let mutable private lastFrameLog = 0L

let private render (state: BrowserState) (width: int) (height: int) : Cmd list =
    sw.Restart()
    let tab = getActiveTab state
    let chromeH = int Chrome.chromeHeight

    // Re-render content if dirty
    let wasDirty = tab.ContentDirty
    if tab.ContentDirty then
        updateContent state width (height - chromeH)

    let zoom = state.ZoomLevel
    let contentWidget =
        match tab.PdfViewer with
        | Some viewer ->
            viewer.ViewportWidth.Value <- float width
            viewer.ViewportHeight.Value <- float (height - chromeH)
            PdfViewer.viewWithState viewer (defaultArg tab.PdfFilename "PDF")
        | None ->
            let zoomedCmds =
                if zoom <> 1.0 then
                    [ Group(Matrix3x2.scale zoom zoom, 1.0, tab.ContentCmds) ]
                else tab.ContentCmds
            let canvasWidget = canvas (float width) (tab.ContentHeight * zoom) (fun _ _ -> zoomedCmds)
            scrollWith false true tab.ContentScrollX tab.ContentScrollY canvasWidget

    let statusBar =
        dynamic (fun () ->
            let url = state.HoveredLink.Value
            if url = "" then empty
            else
                box (Color.rgb 240uy 240uy 240uy) (
                    padding (EdgeInsets.xy 8.0 3.0)
                        (textStyled 12.0 (Color.rgb 80uy 80uy 80uy) url)))

    let ui =
        column [
            Chrome.chromeWidget state.Chrome state.Callbacks
            expanded contentWidget
            statusBar
        ]
    let bounds : Rect = { X = 0.0; Y = 0.0; Width = float width; Height = float height }
    clearOverlays()
    initOverlayBounds bounds
    let uiLayout = layout ui bounds
    state.UILayout <- Some uiLayout
    let result = [ Clear Color.white ] @ paint uiLayout @ (getOverlays() |> List.collect paint)
    let totalMs = sw.Elapsed.TotalMilliseconds

    // Log timing every ~1 second
    frameCount <- frameCount + 1
    let now = System.Diagnostics.Stopwatch.GetTimestamp()
    let sinceLast = float (now - lastFrameLog) / float System.Diagnostics.Stopwatch.Frequency * 1000.0
    if sinceLast > 1000.0 || lastFrameLog = 0L then
        eprintfn "[render] frame=%d dirty=%b total=%.1fms cmds=%d fps=%d"
            frameCount wasDirty totalMs result.Length
            (if sinceLast > 0.0 then int (float frameCount / sinceLast * 1000.0) else 0)
        frameCount <- 0
        lastFrameLog <- now

    result

let private domKeyName (keycode: int) (shift: bool) : string option =
    match keycode with
    | 50 | 62 -> Some "Shift"
    | 37 | 105 -> Some "Control"
    | 64 | 108 -> Some "Alt"
    | 133 | 134 -> Some "Meta"
    | _ -> App.KeyMap.translate keycode shift

// =============================================================================
// Input handling
// =============================================================================

let private handleInput (state: BrowserState) (window: IWindow) (ev: InputEvent) =
    let tab = getActiveTab state
    let chromeH = float Chrome.chromeHeight
    let inContent (_x: float) (y: float) = y > chromeH
    let hasPdf = tab.PdfViewer.IsSome

    let scrollBy (delta: float) =
        let viewportH = float (state.Height - int Chrome.chromeHeight)
        let maxOffset = max 0.0 (tab.ContentHeight * state.ZoomLevel - viewportH)
        let nextOffset = tab.ContentScrollY.Peek() + delta
        tab.ContentScrollY.Value <- max 0.0 (min maxOffset nextOffset)

    match ev with
    | Resize(w, h) ->
        state.Width <- w
        state.Height <- h
        tab.ContentDirty <- true
        match tab.PdfViewer with
        | Some viewer ->
            viewer.ViewportWidth.Value <- float w
            viewer.ViewportHeight.Value <- float (h - int Chrome.chromeHeight)
        | None -> ()
        window.RequestRedraw()

    | MouseButton(0, true, x, y) ->
        state.LastMouse <- (x, y)
        let mutable uiHandled = false
        match state.UILayout with
        | Some root ->
            let (onClick, onHover) = hitTestAll root x y
            state.LastUiHover |> Option.iter (fun f -> f false)
            onHover |> Option.iter (fun f -> f true)
            state.LastUiHover <- onHover
            uiHandled <- onClick.IsSome
            onClick |> Option.iter (fun f -> f())
            match pointerHitTestAll root x y with
            | Some (handler, lx, ly) ->
                uiHandled <- true
                handler (PointerDown(lx, ly))
            | None -> ()
        | None -> ()
        if inContent x y && not hasPdf then
            Focus.clear()
            if not uiHandled then
                ignore (clickContentAt state x (y - chromeH))
        else
            Browser.Selection.clearSelection()
            Browser.Selection.clearEditFocus()
            dispatchFocusChangeToJs state None
        window.RequestRedraw()

    | MouseButton(0, false, x, y) ->
        state.LastMouse <- (x, y)
        match state.UILayout with
        | Some root ->
            match pointerHitTestAll root x y with
            | Some (handler, lx, ly) -> handler (PointerUp(lx, ly))
            | None -> ()
        | None -> ()
        window.RequestRedraw()

    | MouseMove(x, y) ->
        state.LastMouse <- (x, y)
        match state.UILayout with
        | Some root ->
            state.LastUiHover |> Option.iter (fun f -> f false)
            let (_, onHover) = hitTestAll root x y
            onHover |> Option.iter (fun f -> f true)
            state.LastUiHover <- onHover
            match pointerHitTestAll root x y with
            | Some (handler, lx, ly) -> handler (PointerMove(lx, ly))
            | None -> ()
        | None -> ()
        if inContent x y && not hasPdf then
            let scrollY = tab.ContentScrollY.Peek()
            match tab.LayoutRoot, tab.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let contentX = x
                let contentY = y - chromeH + scrollY
                let changed = Browser.Interactive.updateHoverState contentX contentY layoutRoot domRoot
                if changed then
                    tab.LayoutCache <- Map.empty
                    tab.ContentDirty <- true
                match Browser.Interactive.hitTest contentX contentY layoutRoot 0.0 0.0 with
                | Some nodeId ->
                    match findLinkHref nodeId with
                    | Some href -> state.HoveredLink.Value <- href
                    | None -> state.HoveredLink.Value <- ""
                | None -> state.HoveredLink.Value <- ""
            | _ -> state.HoveredLink.Value <- ""
        elif not hasPdf then
            match tab.LayoutRoot, tab.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let changed = Browser.Interactive.updateHoverState -1.0 -1.0 layoutRoot domRoot
                if changed then
                    tab.ContentDirty <- true
            | _ -> ()
            state.HoveredLink.Value <- ""
        window.RequestRedraw()

    | MouseLeave ->
        state.LastUiHover |> Option.iter (fun f -> f false)
        state.LastUiHover <- None
        state.HoveredLink.Value <- ""
        if not hasPdf then
            match tab.LayoutRoot, tab.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let changed = Browser.Interactive.updateHoverState -1.0 -1.0 layoutRoot domRoot
                if changed then
                    tab.ContentDirty <- true
                    window.RequestRedraw()
            | _ -> ()

    | MouseScroll(_dx, dy) ->
        let (mx, my) = state.LastMouse
        match state.UILayout with
        | Some root ->
            match scrollHitTestAll root mx my with
            | Some (_sx, sy) -> sy.Value <- sy.Peek() + dy * 60.0
            | None when not hasPdf -> scrollBy (dy * 60.0)
            | None -> ()
        | None when not hasPdf -> scrollBy (dy * 60.0)
        | None -> ()
        window.RequestRedraw()

    | Close ->
        window.Close()

    | KeyDown(keycode, _keysym) ->
        match keycode with
        | 50 | 62 -> state.ShiftDown <- true
        | 37 | 105 -> state.CtrlDown <- true
        | _ -> ()

        let widgetHandled =
            match state.UILayout with
            | Some root when not (App.KeyMap.isModifier keycode) ->
                match App.KeyMap.translate keycode state.ShiftDown with
                | Some key -> dispatchKey root { Key = key; Shift = state.ShiftDown; Ctrl = state.CtrlDown; Alt = false }
                | None -> false
            | _ -> false

        if widgetHandled then
            window.RequestRedraw()
        elif hasPdf then
            window.RequestRedraw()
        else
            let keyDefaultAllowed =
                match domKeyName keycode state.ShiftDown with
                | Some key -> defaultArg (dispatchKeyToJs state "keydown" key state.CtrlDown state.ShiftDown) true
                | None -> true

            if not keyDefaultAllowed then
                window.RequestRedraw()
            elif state.CtrlDown then
                match keycode with
                | 21 ->
                    state.ZoomLevel <- min 5.0 (state.ZoomLevel * 1.25)
                    tab.LayoutCache <- Map.empty
                    tab.ContentDirty <- true
                    window.RequestRedraw()
                | 20 ->
                    state.ZoomLevel <- max 0.2 (state.ZoomLevel / 1.25)
                    tab.LayoutCache <- Map.empty
                    tab.ContentDirty <- true
                    window.RequestRedraw()
                | 19 ->
                    state.ZoomLevel <- 1.0
                    tab.LayoutCache <- Map.empty
                    tab.ContentDirty <- true
                    window.RequestRedraw()
                | _ -> window.RequestRedraw()
            else
                match domKeyName keycode state.ShiftDown with
                | Some key when applyTextInputEdit state key ->
                    window.RequestRedraw()
                | _ ->
                    let viewportH = float state.Height - chromeH
                    match keycode with
                    | 9 -> window.Close()
                    | 68 ->
                        let cmds = render state state.Width state.Height
                        let sim = App.Sim.SimWindow.SimWindow(state.Width, state.Height)
                        let fb = sim.RenderSingle(fun _ _ -> cmds)
                        let path = "/tmp/browser-live-screenshot.png"
                        App.Sim.ImageCompare.writePng path fb
                        printfn "Screenshot saved: %s (%dx%d)" path state.Width state.Height
                    | 111 -> scrollBy -40.0
                    | 116 -> scrollBy 40.0
                    | 112 -> scrollBy (-viewportH * 0.9)
                    | 117 -> scrollBy (viewportH * 0.9)
                    | 65 ->
                        if state.ShiftDown then scrollBy (-viewportH * 0.9)
                        else scrollBy (viewportH * 0.9)
                    | 110 -> tab.ContentScrollY.Value <- 0.0
                    | 115 ->
                        let maxOffset = max 0.0 (tab.ContentHeight * state.ZoomLevel - viewportH)
                        tab.ContentScrollY.Value <- maxOffset
                    | _ -> ()
                    window.RequestRedraw()

    | KeyUp(keycode, _keysym) ->
        let releasedShift =
            match keycode with
            | 50 | 62 -> true
            | _ -> false
        let releasedCtrl =
            match keycode with
            | 37 | 105 -> true
            | _ -> false
        let keyUpShift = state.ShiftDown && not releasedShift
        let keyUpCtrl = state.CtrlDown && not releasedCtrl
        if not hasPdf then
            match domKeyName keycode keyUpShift with
            | Some key ->
                let _ = dispatchKeyToJs state "keyup" key keyUpCtrl keyUpShift
                ()
            | None -> ()
        match keycode with
        | 50 | 62 -> state.ShiftDown <- false
        | 37 | 105 -> state.CtrlDown <- false
        | _ -> ()

    | _ -> ()
// =============================================================================
// Entry point
// =============================================================================

[<EntryPoint>]
let main argv =
    // Run simulation tests if --test flag is passed
    if argv.Length > 0 && argv.[0] = "--test" then
        let simPassed = App.Sim.SimTests.runAll()
        let storagePassed = Storage.StorageTests.runAll()
        if simPassed && storagePassed then 0 else 1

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

        let width = 1920
        let height = 1080

        // Init image decoder for browse mode (sync so images load before render)
        try Platform.ImageDecode.init ignore
        with ex -> eprintfn "[img-decoder] init failed: %s" ex.Message
        Browser.ImageLoader.syncMode <- true

        let state = createBrowserState width height
        state.Callbacks <- makeChromeCallbacks state

        let controlMode = argv |> Array.exists (fun a -> a = "--control")
        let window = App.Sim.SimWindow.SimWindow(width, height)
        let mutable pendingNavigate : string option = None
        let performNavigate (nextUrl: string) =
            navigate state nextUrl
            updateContent state width height
        let renderFrame label =
            let tab = getActiveTab state
            let scrollY = tab.ContentScrollY.Peek()
            let zoom = state.ZoomLevel
            let fb = window.RenderSingle(fun w h ->
                let m = Matrix3x2.multiply (Matrix3x2.scale zoom zoom) (Matrix3x2.translate 0.0 (-scrollY))
                [ Clear Color.white; Group(m, 1.0, tab.ContentCmds) ])
            let path = IO.Path.Combine(outDir, sprintf "browse-%s.png" label)
            App.Sim.ImageCompare.writePng path fb
            printfn "Wrote %s (%dx%d, content height=%.0f)" path width height tab.ContentHeight
            fb

        // Control server for headless automation
        let controlServer = new App.ControlServer.ControlServer()
        controlServer.ScreenshotProvider <- Some (fun _viewportOnly ->
            try
                let fb = window.RenderSingle(fun _ _ -> render state width height)
                App.Sim.ImageCompare.writePngToBytes fb
            with ex ->
                eprintfn "[browse-control screenshot] EXCEPTION: %s" (ex.ToString())
                raise ex)
        // Ack navigate quickly; perform expensive page load in the control loop.
        controlServer.NavigateHandler <- Some (fun nextUrl ->
            pendingNavigate <- Some nextUrl)
        controlServer.GetUrlHandler <- Some (fun () -> (getActiveTab state).History.Current)
        controlServer.GetHtmlHandler <- Some (fun () -> (getActiveTab state).CurrentHtml)
        controlServer.GetCssHandler <- Some (fun () -> (getActiveTab state).CurrentCss)
        controlServer.SetZoomHandler <- Some (fun level ->
            state.ZoomLevel <- max 0.2 (min 5.0 level)
            let tab = getActiveTab state
            tab.LayoutCache <- Map.empty
            tab.ContentDirty <- true)
        controlServer.GetZoomHandler <- Some (fun () -> state.ZoomLevel)
        controlServer.SetScrollHandler <- Some (fun offset ->
            (getActiveTab state).ContentScrollY.Value <- offset)
        controlServer.GetScrollHandler <- Some (fun () -> (getActiveTab state).ContentScrollY.Peek())
        controlServer.GetViewportHandler <- Some (fun () -> (width, height))
        controlServer.ClickHandler <- Some (fun (x, y) ->
            updateContent state width height
            let clicked = clickContentAt state x y
            if clicked then updateContent state width height
            clicked)
        controlServer.KeyPressHandler <- Some (fun key ->
            let handled = pressKeyInPage state key
            if (getActiveTab state).ContentDirty then updateContent state width height
            handled)
        let mutable controlRunning = true
        controlServer.ExitHandler <- Some (fun () -> controlRunning <- false)
        // Start control FIFOs before expensive compile/layout work.
        controlServer.Start()

        if controlMode then
            eprintfn "[browse-control] active at %s / %s" controlServer.InPath (controlServer.InPath + "-resp")
            pendingNavigate <- Some url
            while controlRunning do
                match pendingNavigate with
                | Some nextUrl ->
                    pendingNavigate <- None
                    performNavigate nextUrl
                | None -> ()
                controlServer.ProcessCommands()
                match pendingNavigate with
                | Some nextUrl ->
                    pendingNavigate <- None
                    performNavigate nextUrl
                | None -> ()
                // Fire expired timers and check completed fetches
                let mutable asyncChanged = false
                if BrowserDomBridge.fireExpiredTimers() then
                    asyncChanged <- true
                if BrowserDomBridge.checkCompletedFetches() then
                    try Js.Program.runWithBuiltinAccess "__fetchDrain();" |> ignore with _ -> ()
                    asyncChanged <- true
                if BrowserDomBridge.hasPendingWebSocketEvents() then
                    try Js.Program.runWithBuiltinAccess "__wsDrain();" |> ignore with _ -> ()
                    asyncChanged <- true
                if asyncChanged then
                    let tab = getActiveTab state
                    tab.ContentDirty <- true
                    match tab.PageJsBridge with
                    | Some bridge ->
                        try Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore with _ -> ()
                    | None -> ()
                    if tab.ContentDirty then updateContent state width height
                Threading.Thread.Sleep(10)
        else
            performNavigate url
            // Render (sync mode ensures images are loaded during paint)
            let _fb0 = renderFrame "initial"

            // Process optional scroll commands
            let mutable scrollSteps = 0
            match argv |> Array.tryFindIndex (fun a -> a = "--scroll") with
            | Some i when i + 1 < argv.Length ->
                scrollSteps <- int argv.[i + 1]
            | _ -> ()

            for step = 1 to scrollSteps do
                let tab = getActiveTab state
                let curOffset = tab.ContentScrollY.Peek()
                let newOffset = curOffset + 200.0
                let maxScroll = max 0.0 (tab.ContentHeight * state.ZoomLevel - float height)
                tab.ContentScrollY.Value <- min newOffset maxScroll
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
                if clickContentAt state cx cy then
                    updateContent state width height
                    renderFrame (sprintf "click-%.0f-%.0f" cx cy) |> ignore
                else
                    eprintfn "[browse] No link at click position"

        (controlServer :> System.IDisposable).Dispose()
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
            let arg = argv.[i]
            let isHttp = Browser.UrlResolver.isHttpUrl arg
            let name =
                if isHttp then
                    try System.Uri(arg).Host with _ -> "page"
                else System.IO.Path.GetFileNameWithoutExtension(arg)
            let outPath = sprintf "/tmp/browser-%s.png" name
            try
                let baseUrl, html =
                    if isHttp then
                        arg, Browser.HttpFetch.fetchString arg
                    else
                        let fullPath = System.IO.Path.GetFullPath(arg)
                        System.Uri(fullPath).AbsoluteUri, System.IO.File.ReadAllText(fullPath)
                // First pass: triggers async image decodes
                App.Sim.SimRunner.renderOnceWithBase html 1920 1080 baseUrl |> ignore
                // Wait for decodes to complete
                Threading.Thread.Sleep(2000)
                // Second pass: images are now in cache
                let fb = App.Sim.SimRunner.renderOnceWithBase html 1920 1080 baseUrl
                App.Sim.ImageCompare.writePng outPath fb
                printfn "Wrote %s (%dx%d)" outPath 1920 1080
            with ex ->
                eprintfn "Error rendering %s: %s" arg ex.Message
        0

    // Run JS file: --run <file.js>
    elif argv.Length > 1 && argv.[0] = "--run" then
        Js.Program.main argv

    // Run JS level tests: --level N
    elif argv.Length > 1 && argv.[0] = "--level" then
        Js.Program.main argv

    else

    let width = 1024
    let height = 768

    let state = createBrowserState width height

    // Determine initial URL and content
    let initialUrl =
        if argv.Length > 0 then argv.[0] else ""

    if initialUrl <> "" then
        try
            let tab = getActiveTab state
            tab.History <- NavigationHistory.push initialUrl tab.History
            loadUrlIntoState state initialUrl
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
            (getActiveTab state).ContentDirty <- true
            window.RequestRedraw())
    with ex -> eprintfn "[img-decoder] init failed: %s (image decode disabled)" ex.Message

    // Control server for programmatic automation
    let controlServer = new App.ControlServer.ControlServer()
    controlServer.ScreenshotProvider <- Some (fun viewportOnly ->
        try
            let tab = getActiveTab state
            if viewportOnly && tab.PdfViewer.IsNone then
                // Content only, no chrome
                let contentH = state.Height - int Chrome.chromeHeight
                if tab.ContentDirty then updateContent state state.Width contentH
                let scrollY = tab.ContentScrollY.Peek()
                let zoom = state.ZoomLevel
                let sim = App.Sim.SimWindow.SimWindow(state.Width, contentH)
                let fb = sim.RenderSingle(fun _ _ ->
                    let m = Matrix3x2.multiply (Matrix3x2.scale zoom zoom) (Matrix3x2.translate 0.0 (-scrollY))
                    [ Clear Color.white; Group(m, 1.0, tab.ContentCmds) ])
                App.Sim.ImageCompare.writePngToBytes fb
            else
                // Full window with chrome
                let cmds = render state state.Width state.Height
                let sim = App.Sim.SimWindow.SimWindow(state.Width, state.Height)
                let fb = sim.RenderSingle(fun _ _ -> cmds)
                App.Sim.ImageCompare.writePngToBytes fb
        with ex ->
            eprintfn "[screenshot] EXCEPTION: %s" (ex.ToString())
            raise ex)
    controlServer.NavigateHandler <- Some (navigate state)
    controlServer.GetUrlHandler <- Some (fun () -> (getActiveTab state).History.Current)
    controlServer.GetHtmlHandler <- Some (fun () -> (getActiveTab state).CurrentHtml)
    controlServer.GetCssHandler <- Some (fun () -> (getActiveTab state).CurrentCss)
    controlServer.SetZoomHandler <- Some (fun level ->
        state.ZoomLevel <- max 0.2 (min 5.0 level)
        let tab = getActiveTab state
        tab.LayoutCache <- Map.empty
        tab.ContentDirty <- true)
    controlServer.GetZoomHandler <- Some (fun () -> state.ZoomLevel)
    controlServer.SetScrollHandler <- Some (fun offset ->
        (getActiveTab state).ContentScrollY.Value <- offset)
    controlServer.GetScrollHandler <- Some (fun () -> (getActiveTab state).ContentScrollY.Peek())
    controlServer.GetViewportHandler <- Some (fun () ->
        let contentH = state.Height - int Chrome.chromeHeight
        (state.Width, contentH))
    controlServer.ClickHandler <- Some (fun (x, y) ->
        let contentH = state.Height - int Chrome.chromeHeight
        let tab = getActiveTab state
        if tab.ContentDirty then updateContent state state.Width contentH
        let clicked = clickContentAt state x y
        if clicked then
            if tab.ContentDirty then updateContent state state.Width contentH
            window.RequestRedraw()
        clicked)
    controlServer.KeyPressHandler <- Some (fun key ->
        let contentH = state.Height - int Chrome.chromeHeight
        let tab = getActiveTab state
        let keyDownAllowed = defaultArg (dispatchKeyToJs state "keydown" key state.CtrlDown state.ShiftDown) true
        let edited = if keyDownAllowed then applyTextInputEdit state key else false
        ignore (dispatchKeyToJs state "keyup" key state.CtrlDown state.ShiftDown)
        let handled = keyDownAllowed || edited || tab.PageJsBridge.IsSome || Browser.Selection.hasEditFocus()
        if tab.ContentDirty then updateContent state state.Width contentH
        window.RequestRedraw()
        handled)
    controlServer.OnCommandReceived <- Some (fun () -> window.RequestRedraw())
    controlServer.Start()

    // Some window backends coalesce or miss a single redraw request. Keep nudging
    // the loop while control commands are pending so FIFO responses are not stranded.
    let mutable controlPumpRunning = true
    let controlPumpThread =
        let thread = Threading.Thread(fun () ->
            while controlPumpRunning do
                if controlServer.HasPendingCommands
                   || BrowserDomBridge.hasPendingWebSocketEvents()
                   || BrowserDomBridge.hasPendingFetches() then
                    try window.RequestRedraw() with _ -> ()
                Threading.Thread.Sleep(5))
        thread.IsBackground <- true
        thread.Name <- "BrowserControlPump"
        thread.Start()
        thread

    // Run
    printfn "Starting browser (%dx%d)" width height
    window.Run(
        (fun ev -> handleInput state window ev),
        (fun w h ->
            state.Width <- w
            state.Height <- h
            controlServer.ProcessCommands()
            // Fire expired timers and check completed fetches
            let mutable asyncChanged = false
            if BrowserDomBridge.fireExpiredTimers() then
                asyncChanged <- true
            if BrowserDomBridge.checkCompletedFetches() then
                try Js.Program.runWithBuiltinAccess "__fetchDrain();" |> ignore with _ -> ()
                asyncChanged <- true
            if BrowserDomBridge.hasPendingWebSocketEvents() then
                try Js.Program.runWithBuiltinAccess "__wsDrain();" |> ignore with _ -> ()
                asyncChanged <- true
            if asyncChanged then
                let tab = getActiveTab state
                tab.ContentDirty <- true
                match tab.PageJsBridge with
                | Some bridge ->
                    try Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore with _ -> ()
                | None -> ()
            render state w h))

    controlPumpRunning <- false
    try controlPumpThread.Join(100) |> ignore with _ -> ()
    (controlServer :> System.IDisposable).Dispose()
    0

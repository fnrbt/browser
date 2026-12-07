/// Main browser application entry point
module App.BrowserApp

open System
open Rbt.Pdf
open Rbt.Renderer
open Rbt.Platform
open Wisp.Reactive
open Wisp.Layout
open App.Shell.Pointer
open App.Shell.TextField
open App.Chrome
open App.BrowserDomBridge


let private asyncDebugEnabled = Environment.GetEnvironmentVariable("JS_ASYNC_DEBUG") = "1"
let private browseDomSummaryDebugEnabled = Environment.GetEnvironmentVariable("BROWSER_DEBUG_DOM_SUMMARY") = "1"
let mutable private dirtySourceTraceCount = 0
let mutable private measurementShellEffects: ResizeArray<string> option = None
let private recordMeasurementEffect value =
    measurementShellEffects |> Option.iter (fun effects -> effects.Add value)



let private traceDirtySource (message: string) =
    if Environment.GetEnvironmentVariable("BROWSER_TRACE_DIRTY_SOURCE") = "1" && dirtySourceTraceCount < 120 then
        dirtySourceTraceCount <- dirtySourceTraceCount + 1
        eprintfn "[dirty-source] %s" message

let private traceCmdStats (label: string) (cmds: Cmd list) =
    if Environment.GetEnvironmentVariable("BROWSER_TRACE_CMD_STATS") = "1" then
        let mutable total = 0
        let mutable groups = 0
        let mutable clips = 0
        let mutable filtered = 0
        let mutable masks = 0
        let mutable saveRestores = 0
        let mutable blends = 0
        let mutable antiAliases = 0
        let mutable backdropFilters = 0
        let mutable images = 0
        let mutable imageDstArea = 0.0
        let mutable imageSrcArea = 0.0
        let mutable glyphRuns = 0
        let mutable glyphs = 0
        let mutable fills = 0
        let mutable paths = 0
        let mutable shadows = 0
        let rec walk (items: Cmd list) =
            for cmd in items do
                total <- total + 1
                match cmd with
                | Cmd.Group(_, _, children) ->
                    groups <- groups + 1
                    walk children
                | Cmd.Clip(_, _, children) ->
                    clips <- clips + 1
                    walk children
                | Cmd.Filtered(_, children) ->
                    filtered <- filtered + 1
                    walk children
                | Cmd.Mask(maskCmds, children) ->
                    masks <- masks + 1
                    walk maskCmds
                    walk children
                | Cmd.SaveRestore children ->
                    saveRestores <- saveRestores + 1
                    walk children
                | Cmd.Blend(_, children) ->
                    blends <- blends + 1
                    walk children
                | Cmd.AntiAlias(_, children) ->
                    antiAliases <- antiAliases + 1
                    walk children
                | Cmd.BackdropFilter(_, _, _, children) ->
                    backdropFilters <- backdropFilters + 1
                    walk children
                | Cmd.Group3D(_, _, children) ->
                    groups <- groups + 1
                    walk children
                | Cmd.DrawImage(src, srcRect, dstRect, _) ->
                    images <- images + 1
                    imageSrcArea <- imageSrcArea + abs (float srcRect.Size.X * float srcRect.Size.Y)
                    imageDstArea <- imageDstArea + abs (float dstRect.Size.X * float dstRect.Size.Y)
                | Cmd.Blit(src, _, _) ->
                    images <- images + 1
                    imageSrcArea <- imageSrcArea + float (src.W * src.H)
                    imageDstArea <- imageDstArea + float (src.W * src.H)
                | Cmd.DrawGlyphs(_, runs, _) ->
                    glyphRuns <- glyphRuns + runs.Length
                    glyphs <- glyphs + (runs |> List.sumBy (fun r -> r.Glyphs.Length))
                | Cmd.FillRect _
                | Cmd.FillRoundedRect _
                | Cmd.FillRoundedRect4 _
                | Cmd.DrawBorder _ -> fills <- fills + 1
                | Cmd.FillPath _
                | Cmd.StrokePath _
                | Cmd.StrokeToFill _
                | Cmd.PathBool _ -> paths <- paths + 1
                | Cmd.BoxShadow _ -> shadows <- shadows + 1
                | _ -> ()
        walk cmds
        eprintfn
            "[cmd-stats] %s total=%d top=%d groups=%d clips=%d filtered=%d masks=%d saveRestore=%d blend=%d aa=%d backdrop=%d images=%d imageDstMP=%.2f imageSrcMP=%.2f glyphRuns=%d glyphs=%d fills=%d paths=%d shadows=%d"
            label total cmds.Length groups clips filtered masks saveRestores blends antiAliases backdropFilters
            images (imageDstArea / 1000000.0) (imageSrcArea / 1000000.0) glyphRuns glyphs fills paths shadows

// =============================================================================
// Display server detection
// =============================================================================

/// What the window does with files dropped on it from another application (window
/// coordinates, file paths); set once the browser state exists.
let mutable private fileDropHandler : float -> float -> string list -> unit = fun _ _ _ -> ()

// The X11 backend creates its native window in Run, before its first render.
// Preserve existing pixels across resize instead of clearing them to black.
let private createX11Window title width height : IWindow =
    let window = X11Window.X11Window.Create(title, width, height)
    let x11 = window :?> X11Window.X11Window
    let mutable configured = false
    { new IWindow with
        member _.Run(onInput, onRender) =
            window.Run(onInput, fun w h ->
                if not configured then
                    let client = x11.Client
                    let buffer = client.SendBuf
                    let pos = client.SendPos
                    // ChangeWindowAttributes: CWBackPixmap=None, CWBitGravity=NorthWestGravity.
                    buffer.[pos] <- 2uy
                    buffer.[pos + 1] <- 0uy
                    X11Client.X11.writeU16 buffer (pos + 2) 5us
                    X11Client.X11.writeU32 buffer (pos + 4) x11.WindowId
                    X11Client.X11.writeU32 buffer (pos + 8) 17u
                    X11Client.X11.writeU32 buffer (pos + 12) 0u
                    X11Client.X11.writeU32 buffer (pos + 16) 1u
                    client.Send(20)
                    configured <- true
                    App.Shell.Xdnd.install x11 (fun delay callback -> window.SetTimeout(delay, callback) |> ignore)
                        (fun x y paths -> fileDropHandler x y paths)
                onRender w h)
        member _.RequestRedraw() = window.RequestRedraw()
        member _.SetTimeout(delay, callback) = window.SetTimeout(delay, callback)
        member _.ClearTimeout(id) = window.ClearTimeout(id)
        member _.Close() = window.Close()
        member _.SetCursor(name) = window.SetCursor(name)
        member _.HasServerDecorations = window.HasServerDecorations
        member _.InteractiveMove() = window.InteractiveMove()
        member _.SetMinimized() = window.SetMinimized()
        member _.ToggleMaximize() = window.ToggleMaximize()
        member _.SetTitle(title) = window.SetTitle(title) }

let mutable private waylandBackend = false

// WaylandWindow.RequestRedraw renders on the calling thread when no frame is in flight (Rbt.Platform
// 0.1.0). The browser asks for redraws from other threads (control pump, WakeDriver from timers and
// tasks) - that ran the render handler, paint and the JS VM concurrently with the event loop (paint's
// shared stacks broke: "Stack empty"; the VM segfaulted) - and from inside its own render handler,
// which recursed until the stack overflowed. Every request is posted through SetTimeout (thread-safe,
// runs on the loop) and rendered from there; at most one is outstanding.
let private loopThreadRedraws (window: IWindow) : IWindow =
    let mutable posted = 0
    { new IWindow with
        member _.Run(onInput, onRender) = window.Run(onInput, onRender)
        member _.RequestRedraw() =
            if Threading.Interlocked.Exchange(&posted, 1) = 0 then
                window.SetTimeout(0, fun () ->
                    Threading.Volatile.Write(&posted, 0)
                    window.RequestRedraw()) |> ignore
        member _.SetTimeout(delay, callback) = window.SetTimeout(delay, callback)
        member _.ClearTimeout(id) = window.ClearTimeout(id)
        member _.Close() = window.Close()
        member _.SetCursor(name) = window.SetCursor(name)
        member _.HasServerDecorations = window.HasServerDecorations
        member _.InteractiveMove() = window.InteractiveMove()
        member _.SetMinimized() = window.SetMinimized()
        member _.ToggleMaximize() = window.ToggleMaximize()
        member _.SetTitle(title) = window.SetTitle(title) }

let private createWindow (title: string) (width: int) (height: int) : IWindow =
    // Try Wayland first
    let waylandDisplay = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")
    if waylandDisplay <> null && waylandDisplay <> "" then
        try
            let w = WaylandWindow.WaylandWindow.Create(title, width, height)
            eprintfn "[backend] Wayland (WAYLAND_DISPLAY=%s)" waylandDisplay
            waylandBackend <- true
            loopThreadRedraws w
        with ex ->
            eprintfn "[backend] Wayland failed (%s), falling back to X11" ex.Message
            createX11Window title width height
    else
        eprintfn "[backend] X11 (no WAYLAND_DISPLAY)"
        createX11Window title width height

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
    mutable VmDocument: App.EngineDocumentCoordinator.Coordinator option
    mutable VmGeneration: int64
    mutable VmFramePending: bool
    mutable VmFrameReady: bool
    /// The last committed VM frame was ready and no VM operation has been queued since: the
    /// document's layout is the one of `VmView`, so an input needs no frame before it.
    mutable VmFrameCurrent: bool
    /// Document operations started (Coordinator.Started) when the last frame was committed.
    mutable VmFrameOps: int64
    mutable VmPumpPending: bool
    mutable VmWakeAt: int64
    mutable VmWakeTimer: System.Threading.Timer option
    mutable VmRedirectsRemaining: int
    mutable VmConsoleHistory: (string * float) list
    mutable VmNetworkHistory: BrowserDomBridge.NetworkRecord list
    mutable VmTitle: string
    mutable VmBackground: Color
    mutable VmScrollbarColor: (Color * Color) option
    mutable VmView: (int * int * float * float * float) option
    mutable DomRoot: Browser.MutableDom.DomNode option
    mutable QuirksMode: int
    mutable Stylesheet: Browser.CssParser.StyleSheet
    mutable LayoutRoot: Browser.IncrementalLayout.MLayoutBox option
    mutable LayoutCache: Browser.IncrementalLayout.LayoutCache
    mutable ContentCmds: Cmd list
    mutable ContentHeight: float
    mutable ContentWidth: float
    mutable ContentDirty: bool
    mutable ContentRepaintDirty: bool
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
    // Per-tab bridge state (canvas/network/runtime host state)
    mutable BridgeState: BrowserDomBridge.BridgeTabState
    // CSS animation/transition runtime state
    mutable ActiveTransitions: ResizeArray<Browser.Transition.ActiveTransition>
    mutable ActiveAnimations: ResizeArray<Browser.Transition.ActiveAnimation>
    mutable KeyframeMap: Map<string, (float * Browser.CssParser.Declaration list) list>
    mutable LayoutBoxMap: Map<Browser.MutableDom.NodeId, Browser.IncrementalLayout.MLayoutBox>
    mutable PendingTransitionSnapshot: Map<Browser.MutableDom.NodeId, Browser.Style.Style> option
    mutable HasStickyElements: bool
    mutable HasFixedBackgrounds: bool
    mutable LastStickyScrollY: float
    mutable LastFixedBackgroundScrollX: float
    mutable LastFixedBackgroundScrollY: float
}

let private createTabState () : TabState = {
    VmDocument = None
    VmGeneration = 0L
    VmFramePending = false
    VmFrameReady = false
    VmFrameCurrent = false
    VmFrameOps = -1L
    VmPumpPending = false
    VmWakeAt = Int64.MaxValue
    VmWakeTimer = None
    VmRedirectsRemaining = 5
    VmConsoleHistory = []
    VmNetworkHistory = []
    VmTitle = ""
    VmBackground = Color.white
    VmScrollbarColor = None
    VmView = None
    DomRoot = None
    QuirksMode = 0
    Stylesheet = Browser.StyleService.parseStylesheet ""
    LayoutRoot = None
    LayoutCache = Map.empty
    ContentCmds = []
    ContentHeight = 0.0
    ContentWidth = 0.0
    ContentDirty = true
    ContentRepaintDirty = false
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
    ActiveTransitions = ResizeArray<Browser.Transition.ActiveTransition>()
    ActiveAnimations = ResizeArray<Browser.Transition.ActiveAnimation>()
    KeyframeMap = Map.empty
    LayoutBoxMap = Map.empty
    PendingTransitionSnapshot = None
    HasStickyElements = false
    HasFixedBackgrounds = false
    LastStickyScrollY = 0.0
    LastFixedBackgroundScrollX = 0.0
    LastFixedBackgroundScrollY = 0.0
}

let private closeVmTab (tab: TabState) =
    tab.VmGeneration <- tab.VmGeneration + 1L
    tab.VmFrameCurrent <- false
    tab.ContentCmds <- []
    tab.VmWakeTimer |> Option.iter (fun timer -> timer.Dispose())
    tab.VmWakeTimer <- None
    tab.VmWakeAt <- Int64.MaxValue
    tab.VmDocument |> Option.iter (fun owner -> owner.Dispose())
    tab.VmDocument <- None

let private markContentRepaintDirty (tab: TabState) =
    if (tab.LayoutRoot.IsSome || tab.VmDocument.IsSome) && not tab.ContentDirty then
        tab.ContentRepaintDirty <- true
    else
        tab.ContentDirty <- true

let private summarizeDom (rootOpt: Browser.MutableDom.DomNode option) =
    let tags = System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    let interesting = ResizeArray<string>()
    let mutable nodeCount = 0
    let mutable elementCount = 0
    let mutable textCount = 0
    let mutable nonEmptyTextCount = 0
    let mutable shadowHostCount = 0
    let mutable ytdCount = 0
    let rec walk (node: Browser.MutableDom.DomNode) =
        nodeCount <- nodeCount + 1
        match node.kind with
        | Browser.MutableDom.TextNode text ->
            textCount <- textCount + 1
            if not (String.IsNullOrWhiteSpace(text)) then
                nonEmptyTextCount <- nonEmptyTextCount + 1
        | Browser.MutableDom.CommentNode _ -> ()
        | Browser.MutableDom.ElementNode(tag, attrs, _, _) ->
            elementCount <- elementCount + 1
            tags.[tag] <- (match tags.TryGetValue(tag) with | true, n -> n | _ -> 0) + 1
            if tag.StartsWith("ytd-", StringComparison.OrdinalIgnoreCase) then
                ytdCount <- ytdCount + 1
            if node.shadowRoot.IsSome then
                shadowHostCount <- shadowHostCount + 1
            let id = attrs |> Map.tryFind "id" |> Option.defaultValue ""
            let cls = attrs |> Map.tryFind "class" |> Option.defaultValue ""
            if interesting.Count < 20 then
                let tagInteresting =
                    tag.Equals("video", StringComparison.OrdinalIgnoreCase)
                    || tag.Equals("canvas", StringComparison.OrdinalIgnoreCase)
                    || tag.Equals("iframe", StringComparison.OrdinalIgnoreCase)
                    || tag.Equals("source", StringComparison.OrdinalIgnoreCase)
                let attrInteresting =
                    id.IndexOf("player", StringComparison.OrdinalIgnoreCase) >= 0
                    || id.IndexOf("movie", StringComparison.OrdinalIgnoreCase) >= 0
                    || cls.IndexOf("player", StringComparison.OrdinalIgnoreCase) >= 0
                    || cls.IndexOf("html5-video", StringComparison.OrdinalIgnoreCase) >= 0
                    || cls.IndexOf("unavailable", StringComparison.OrdinalIgnoreCase) >= 0
                    || cls.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
                if tagInteresting || attrInteresting then
                    let label =
                        tag
                        + (if id = "" then "" else "#" + id)
                        + (if cls = "" then "" else "." + cls.Replace(" ", "."))
                    interesting.Add(label)
        for child in node.children do walk child
        match node.shadowRoot with
        | Some sr -> walk sr
        | None -> ()
    match rootOpt with
    | None -> "dom=none"
    | Some root ->
        walk root
        let countTag tag =
            match tags.TryGetValue(tag) with
            | true, n -> n
            | _ -> 0
        sprintf "nodes=%d elements=%d text=%d nonEmptyText=%d shadowHosts=%d ytd=%d html=%d body=%d div=%d script=%d video=%d canvas=%d iframe=%d source=%d ytd-app=%d ytd-rich-grid=%d ytd-watch-flexy=%d interesting=%s"
            nodeCount
            elementCount
            textCount
            nonEmptyTextCount
            shadowHostCount
            ytdCount
            (countTag "html")
            (countTag "body")
            (countTag "div")
            (countTag "script")
            (countTag "video")
            (countTag "canvas")
            (countTag "iframe")
            (countTag "source")
            (countTag "ytd-app")
            (countTag "ytd-rich-grid-renderer")
            (countTag "ytd-watch-flexy")
            (String.Join(",", interesting))

let private tryFindBodyProbe (rootOpt: Browser.MutableDom.DomNode option) =
    let rec findBody (node: Browser.MutableDom.DomNode) : string option =
        match node.kind with
        | Browser.MutableDom.ElementNode(tag, attrs, _, _) when tag.Equals("body", StringComparison.OrdinalIgnoreCase) ->
            Map.tryFind "data-yt-lifecycle-probe" attrs
        | _ ->
            let inChildren =
                node.children
                |> List.tryPick findBody
            match inChildren with
            | Some _ -> inChildren
            | None ->
                match node.shadowRoot with
                | Some sr -> findBody sr
                | None -> None
    match rootOpt with
    | Some root -> findBody root
    | None -> None

// =============================================================================
// Context menu state
// =============================================================================

type MenuEntry =
    | MenuAction of label: string * shortcut: string * action: (unit -> unit) option
    | MenuSeparator

type ContextMenuState = {
    Items: MenuEntry list
    X: float
    Y: float
}

// =============================================================================
// DevTools state
// =============================================================================

type DevToolsTab = ConsoleTab | NetworkTab

type ConsoleEntry = {
    Level: string
    Message: string
    Timestamp: float
}

type NetworkEntry = {
    Id: int
    Url: string
    Method: string
    Status: int
    Size: int
    StartTime: float
    EndTime: float option
}

type DevToolsState = {
    IsOpen: Signal<bool>
    ActiveTab: Signal<DevToolsTab>
    ConsoleEntries: RefSignal<ConsoleEntry list>
    NetworkEntries: RefSignal<NetworkEntry list>
    ConsoleScrollY: Signal<float>
    NetworkScrollY: Signal<float>
}

let createDevToolsState () : DevToolsState = {
    IsOpen = signal false
    ActiveTab = signal ConsoleTab
    ConsoleEntries = refSignal []
    NetworkEntries = refSignal []
    ConsoleScrollY = signal 0.0
    NetworkScrollY = signal 0.0
}

module DevToolsColors =
    let panelBg = Color.rgb 30uy 30uy 38uy
    let tabBg = Color.rgb 38uy 38uy 48uy
    let tabActive = Color.rgb 50uy 50uy 62uy
    let tabText = Color.rgb 200uy 200uy 200uy
    let tabTextDim = Color.rgb 130uy 130uy 140uy
    let border = Color.rgb 55uy 55uy 65uy
    let logText = Color.rgb 200uy 200uy 210uy
    let warnText = Color.rgb 255uy 200uy 50uy
    let errorText = Color.rgb 255uy 100uy 100uy
    let urlText = Color.rgb 160uy 160uy 200uy
    let statusOk = Color.rgb 100uy 200uy 100uy
    let statusErr = Color.rgb 255uy 100uy 100uy

let private renderDevToolsPanel (dt: DevToolsState) : Element =
    let scrollPanel (offset: Signal<float>) (rows: Element) =
        let viewport = scrollView offset rows
        viewport.OnScroll <- Some(fun dy ->
            let limit = max 0.0 (rows.Size.H - viewport.Size.H)
            offset.Value <- max 0.0 (min limit (offset.Peek() - dy)))
        viewport

    let tabButton label tab =
        let hovered = ref false
        let bg () =
            if dt.ActiveTab.Peek() = tab then DevToolsColors.tabActive
            elif hovered.Value then DevToolsColors.tabBg else DevToolsColors.panelBg
        let label =
            dyn (fun () -> dt.ActiveTab.Value) (fun () ->
                let color = if dt.ActiveTab.Peek() = tab then DevToolsColors.tabText else DevToolsColors.tabTextDim
                text 12.0 color label)
        hoverable (fun h -> hovered.Value <- h)
            (clickable (fun () -> dt.ActiveTab.Value <- tab)
                (backgroundf bg (padXY 12.0 6.0 label)))
    let closeButton =
        let hovered = signal false
        hoverable (fun h -> hovered.Value <- h)
            (clickable (fun () -> dt.IsOpen.Value <- false)
                (padXY 8.0 6.0 (
                    dyn (fun () -> hovered.Value) (fun () ->
                        let color = if hovered.Peek() then DevToolsColors.tabText else DevToolsColors.tabTextDim
                        text 12.0 color "\u2715"))))
    let tabBar =
        background DevToolsColors.tabBg (
            rowA MStart CCenter 0.0 [
                tabButton "Console" ConsoleTab
                tabButton "Network" NetworkTab
                expanded 1 (Element())
                closeButton
            ])
    let content =
        dyn (fun () -> dt.ActiveTab.Value) (fun () ->
            match dt.ActiveTab.Peek() with
            | ConsoleTab ->
                scrollPanel dt.ConsoleScrollY (
                    dyn (fun () -> dt.ConsoleEntries.Value) (fun () ->
                        match dt.ConsoleEntries.Peek() with
                        | [] -> padding 8.0 (text 12.0 DevToolsColors.tabTextDim "No console output")
                        | entries ->
                            column [
                                for entry in entries ->
                                    let color =
                                        match entry.Level with
                                        | "warn" -> DevToolsColors.warnText
                                        | "error" -> DevToolsColors.errorText
                                        | _ -> DevToolsColors.logText
                                    padXY 8.0 2.0 (text 11.0 color entry.Message)
                            ]))
            | NetworkTab ->
                scrollPanel dt.NetworkScrollY (
                    dyn (fun () -> dt.NetworkEntries.Value) (fun () ->
                        match dt.NetworkEntries.Peek() with
                        | [] -> padding 8.0 (text 12.0 DevToolsColors.tabTextDim "No network requests")
                        | entries ->
                            let row statusColor status methodName url size time =
                                rowA MStart CCenter 0.0 [
                                    fixedWidth 48.0 (text 11.0 statusColor status)
                                    fixedWidth 50.0 (text 11.0 DevToolsColors.logText methodName)
                                    expanded 1 (text 11.0 DevToolsColors.urlText url)
                                    fixedWidth 70.0 (text 11.0 DevToolsColors.logText size)
                                    fixedWidth 60.0 (text 11.0 DevToolsColors.logText time)
                                ]
                            columnA MStart CStretch 0.0 [
                                yield background DevToolsColors.tabBg (
                                    padXY 8.0 4.0 (row DevToolsColors.tabTextDim "Status" "Method" "URL" "Size" "Time"))
                                for entry in entries ->
                                    let statusColor = if entry.Status >= 200 && entry.Status < 400 then DevToolsColors.statusOk else DevToolsColors.statusErr
                                    let size = if entry.Size >= 1024 then sprintf "%.1f KB" (float entry.Size / 1024.0) else sprintf "%d B" entry.Size
                                    let time =
                                        match entry.EndTime with
                                        | Some endT -> sprintf "%.0f ms" (endT - entry.StartTime)
                                        | None -> "..."
                                    let url = if entry.Url.Length > 80 then entry.Url.Substring(0, 77) + "..." else entry.Url
                                    padXY 8.0 3.0 (row statusColor (string entry.Status) entry.Method url size time)
                            ])))
    background DevToolsColors.panelBg (
        columnA MStart CStretch 0.0 [
            hrule 1.0 DevToolsColors.border
            tabBar
            hrule 1.0 DevToolsColors.border
            heightBox 200.0 content
        ])

// =============================================================================
// Browser state
// =============================================================================

// =============================================================================
// Settings panel
// =============================================================================

let searchEnginePresets = [
    ("Google", "https://www.google.com/search?q=%s")
    ("DuckDuckGo", "https://duckduckgo.com/?q=%s")
    ("Bing", "https://www.bing.com/search?q=%s")
    ("Brave", "https://search.brave.com/search?q=%s")
]

type ContentBounds = { X: float; Y: float; Width: float; Height: float }

type SettingsState = {
    IsOpen: Signal<bool>
    SearchEngine: Signal<string>
    ProxyEnabled: Signal<bool>
    ProxyType: Signal<string>
    ProxyHost: Signal<string>
    ProxyPort: Signal<string>
    AdblockEnabled: Signal<bool>
}

let createSettingsState () : SettingsState = {
    IsOpen = signal false
    SearchEngine = signal Chrome.defaultSearchEngine
    ProxyEnabled = signal false
    ProxyType = signal "http"
    ProxyHost = signal ""
    ProxyPort = signal ""
    AdblockEnabled = signal true
}

module SettingsColors =
    let panelBg = Color.rgb 35uy 35uy 45uy
    let headerBg = Color.rgb 42uy 42uy 55uy
    let sectionBg = Color.rgb 30uy 30uy 40uy
    let text = Color.rgb 220uy 220uy 220uy
    let textDim = Color.rgb 140uy 140uy 150uy
    let accent = Color.rgb 100uy 140uy 255uy
    let border = Color.rgb 55uy 55uy 65uy
    let buttonBg = Color.rgb 50uy 50uy 65uy
    let buttonHover = Color.rgb 65uy 65uy 80uy
    let checkboxOn = Color.rgb 100uy 180uy 100uy
    let checkboxOff = Color.rgb 80uy 80uy 90uy

type BrowserFrame = {
    Root: Element
    ChromeSlot: Element
    PageArea: Element
    Status: Signal<bool * string>
    Pdf: RefSignal<(PdfViewer.ViewerState * string) option>
}

type BrowserState = {
    Chrome: ChromeState
    mutable Width: int
    mutable Height: int
    mutable VmContentHeightOverride: int option
    mutable LongWasmTestOnNextDocument: bool
    mutable ColdWasmOnNextDocument: (string * string) option
    mutable Frame: BrowserFrame option
    ShellPointer: Pointer
    mutable LastMouse: float * float
    mutable ContentViewport: ContentBounds option
    mutable RootScrollDrag: float option
    mutable VmPointerDown: bool
    mutable ManagedPointerDownTarget: Browser.MutableDom.DomNode voption
    mutable VmPointerInside: bool
    mutable LastVmInput: System.Threading.Tasks.Task option
    mutable ControlPointerDispatch: bool
    mutable Callbacks: ChromeCallbacks
    // Keyboard modifier state
    mutable ShiftDown: bool
    mutable CtrlDown: bool
    mutable AltDown: bool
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
    // Context menu
    ContextMenu: RefSignal<ContextMenuState option>
    // DevTools
    mutable DevTools: DevToolsState option
    // Settings
    mutable Settings: SettingsState option
    // Test-only JS reporting surface (__browserTestReport*).
    mutable EnableBrowserTestRuntime: bool
    // Dispatch DOM lifecycle events during document load.
    mutable DispatchLifecycleEvents: bool
    // Incremented on each document load so background resource completions can ignore stale pages.
    mutable LoadGeneration: int64
    mutable WakeDriver: unit -> unit
    DriverCompletions: System.Collections.Concurrent.ConcurrentQueue<unit -> unit>
}

/// Get the active tab state
let inline private getActiveTab (state: BrowserState) : TabState =
    state.Tabs.[state.ActiveTabId]

let private vmViewportHeight (state: BrowserState) =
    defaultArg state.VmContentHeightOverride
        (match state.ContentViewport with Some b -> int b.Height | None -> state.Height - int (Chrome.currentHeight ()))

let private createBrowserState width height =
    let tab0 = createTabState()
    {
        Chrome = createChromeState()
        Width = width
        Height = height
        VmContentHeightOverride = None
        LongWasmTestOnNextDocument = false
        ColdWasmOnNextDocument = None
        Frame = None
        ShellPointer = Pointer()
        LastMouse = (0.0, 0.0)
        ContentViewport = None
        RootScrollDrag = None
        VmPointerDown = false
        ManagedPointerDownTarget = ValueNone
        VmPointerInside = false
        LastVmInput = None
        ControlPointerDispatch = false
        Callbacks = defaultCallbacks
        ShiftDown = false
        CtrlDown = false
        AltDown = false
        ZoomLevel = 1.0
        HoveredLink = signal ""
        Adblock = None
        Storage = None
        Tabs = Map.ofList [ (0, tab0) ]
        ActiveTabId = 0
        NextTabId = 1
        ContextMenu = refSignal None
        DevTools = Some (createDevToolsState())
        Settings = Some (createSettingsState())
        EnableBrowserTestRuntime = false
        DispatchLifecycleEvents = true
        LoadGeneration = 0L
        WakeDriver = ignore
        DriverCompletions = System.Collections.Concurrent.ConcurrentQueue()
    }

// =============================================================================
// Forward refs for functions defined later (needed due to F# order constraints)
// =============================================================================
let mutable private submitFormRef : (BrowserState -> Browser.MutableDom.DomNode -> unit) = fun _ _ -> ()
let mutable private resetFormRef : (BrowserState -> Browser.MutableDom.DomNode -> unit) = fun _ _ -> ()
let mutable private navigateRef : (BrowserState -> string -> unit) = fun _ _ -> ()
let mutable private goBackRef : (BrowserState -> unit -> unit) = fun _ _ -> ()
let mutable private goForwardRef : (BrowserState -> unit -> unit) = fun _ _ -> ()
let mutable private reloadRef : (BrowserState -> unit -> unit) = fun _ _ -> ()
let mutable private navigateVmRef : (BrowserState -> TabState -> int -> string -> unit) = fun _ _ _ _ -> ()
/// Navigates a VM tab with a POST (a form submission): URL, content type, body.
let mutable private submitVmRef : (BrowserState -> TabState -> string -> string -> string -> unit) = fun _ _ _ _ _ -> ()
let mutable private vmFetchApplyRef :
    (BrowserState -> TabState -> int64 -> byte[] -> string option -> string -> string option) =
    fun _ _ _ _ _ _ -> None

let private vmSession (tab: TabState) =
    match tab.VmDocument with
    | Some owner ->
        match owner.Ownership with
        | App.EngineDocumentCoordinator.Live session -> Some session
        | _ -> None
    | None -> None

let private isActiveTab (state: BrowserState) (tab: TabState) =
    obj.ReferenceEquals(getActiveTab state, tab)

let private navigateVmJavascript (state: BrowserState) (tab: TabState) url =
    let generation = tab.VmGeneration
    tab.VmFrameCurrent <- false
    tab.VmDocument |> Option.iter (fun owner ->
        owner.Enqueue((fun session -> task {
                          do! session.NavigateJavascriptAsync url
                          return ()
                      }),
                      (fun () ->
                          if tab.VmGeneration = generation then
                              tab.VmWakeAt <- Int64.MaxValue
                              tab.ContentDirty <- true
                              state.WakeDriver())) |> ignore)

/// Window operations emitted by a VM document are applied only after returning
/// from JIT code, so navigation cannot reenter an active document call.
let private processVmWindowCommands (state: BrowserState) (tab: TabState) (document: App.EngineDocumentSession.Session) =
    let mutable navigating = false
    let commands = document.TakeWindowCommands()
    let active = isActiveTab state tab
    for command in commands do
        if not navigating then
            match command with
            | BrowserDomBridge.VmNavigate (mode, url) -> recordMeasurementEffect (sprintf "navigate:%d:%s" mode url)
            | BrowserDomBridge.VmHistory (mode, delta, url) -> recordMeasurementEffect (sprintf "history:%d:%d:%s" mode delta url)
            | BrowserDomBridge.VmScroll (relative, x, y) -> recordMeasurementEffect (sprintf "scroll:%b:%g:%g" relative x y)
            | BrowserDomBridge.VmSubmit (url, contentType, _) -> recordMeasurementEffect (sprintf "submit:%s:%s" contentType url)
            match command with
            | BrowserDomBridge.VmNavigate (mode, url) ->
                navigating <- true
                if mode = 3 then navigateVmRef state tab 3 ""
                elif url.StartsWith("javascript:", System.StringComparison.OrdinalIgnoreCase) then
                    navigateVmJavascript state tab url
                else navigateVmRef state tab 0 url
            | BrowserDomBridge.VmSubmit (url, contentType, body) ->
                navigating <- true
                submitVmRef state tab url contentType body
            | BrowserDomBridge.VmHistory (mode, delta, url) ->
                if mode = 1 || mode = 2 then
                    if url <> "" then
                        tab.History <-
                            if mode = 1 then NavigationHistory.push url tab.History
                            else { tab.History with Current = url }
                        if active then
                            state.Chrome.Url.Value <- url
                            state.Chrome.UrlInput.Value <- url
                            state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack tab.History
                            state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward tab.History
                elif mode = 3 then
                    navigating <- true
                    navigateVmRef state tab (if delta < 0 then -1 elif delta > 0 then -2 else 3) ""
            | BrowserDomBridge.VmScroll (relative, x, y) ->
                let zoom = state.ZoomLevel
                let viewportH = float (vmViewportHeight state)
                let maxY = max 0.0 (tab.ContentHeight * zoom - viewportH)
                let baseX = if relative then tab.ContentScrollX.Peek() else 0.0
                let baseY = if relative then tab.ContentScrollY.Peek() else 0.0
                tab.ContentScrollX.Value <- max 0.0 (baseX + x * zoom)
                tab.ContentScrollY.Value <- max 0.0 (min maxY (baseY + y * zoom))

/// Shared clock for CSS animation/transition timing
let private animClock = System.Diagnostics.Stopwatch.StartNew()
let mutable private measurementInputs: App.EngineVmInputs.ReplayInputs option = None
let mutable private measurementOps: Browser.DrawOp.DrawOp list option = None
let mutable private measurementResourceError: exn option = None

let private animationNow () =
    match measurementInputs with
    | Some inputs -> float inputs.NowMs
    | None -> animClock.Elapsed.TotalMilliseconds

let private recordedResource url =
    try measurementInputs.Value.ReadResource url
    with ex ->
        measurementResourceError <- Some ex
        reraise()

let private resourceText url =
    match measurementInputs with
    | Some _ -> System.Text.Encoding.UTF8.GetString((recordedResource url).Bytes)
    | None -> Browser.NetworkService.fetchString url

let private resourceBytes url =
    match measurementInputs with
    | Some _ ->
        let response = recordedResource url
        response.Bytes, response.ContentType
    | None -> Browser.NetworkService.fetchBytesWithContentType url


// =============================================================================
// Helpers
// =============================================================================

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

let private defaultCss = Browser.StyleService.userAgentCss

/// Check whether a resource fetch should proceed (adblock filtering)
let private shouldFetchResource (state: BrowserState) (url: string) (pageUrl: string) (tag: string) : bool =
    match state.Adblock with
    | Some ab when ab.Enabled ->
        let rt = Browser.AdblockService.inferResourceType url tag
        not (Browser.AdblockService.shouldBlock ab url pageUrl rt)
    | _ -> true

/// Module-level adblock ref for ImageLoader access
let mutable private adblockRef : Browser.AdblockEngine.AdblockState option = None
let mutable private currentPageUrl : string = ""
/// Count of in-flight @font-face downloads. Headless capture waits on this so the
/// final screenshot reliably reflects loaded webfonts — the async network loads
/// otherwise race the render and the page falls back to default fonts.
let private pendingWebFontLoads = ref 0
/// Total @font-face faces queued for download this run (for the completion report).
let private webFontsRequested = ref 0

/// Parse HTML and set up live DOM + stylesheet
let private loadContent (state: BrowserState) (baseUrl: string) (html: string) =
    let tab = getActiveTab state
    closeVmTab tab
    tab.VmTitle <- ""
    tab.VmBackground <- Color.white
    tab.VmView <- None
    state.LoadGeneration <- state.LoadGeneration + 1L
    let loadGeneration = state.LoadGeneration
    let traceBrowseTiming = System.Environment.GetEnvironmentVariable("BROWSER_TRACE_BROWSE_TIMING") = "1"
    let loadSw = if traceBrowseTiming then Some (Diagnostics.Stopwatch.StartNew()) else None
    let logLoadStage stage =
        match loadSw with
        | Some sw -> eprintfn "[browse-timing] loadContent.%s=%dms" stage sw.ElapsedMilliseconds
        | None -> ()
    try
        BrowserDomBridge.clearDomBridgeHandlers ()
        BrowserDomBridge.setLayoutContext None None
        tab.PageJsBridge <- None
        tab.FocusedHandle <- None
        tab.PdfViewer <- None
        tab.PdfFilename <- None
        let scriptEntries = BrowserDomBridge.extractScripts html
        logLoadStage "extractScripts"
        // Resolve scripts: classic scripts become (code, false), modules become (code, true)
        let scripts =
            let pageScripts =
                scriptEntries |> List.choose (fun entry ->
                match entry with
                | BrowserDomBridge.InlineScript (code, attrs) -> Some (code, false, baseUrl, attrs)
                | BrowserDomBridge.InlineModule (code, attrs) -> Some (code, true, baseUrl, attrs)
                | BrowserDomBridge.ExternalScript (url, attrs) ->
                    let resolved = Browser.UrlService.resolve baseUrl url
                    if not (shouldFetchResource state resolved baseUrl "script") then
                        eprintfn "[adblock] Blocked script: %s" resolved
                        None
                    else
                    try
                        Some (resourceText resolved, false, resolved, attrs)
                    with ex ->
                        eprintfn "[script] Failed to fetch %s: %s" resolved ex.Message
                        None
                | BrowserDomBridge.ExternalModule (url, attrs) ->
                    let resolved = Browser.UrlService.resolve baseUrl url
                    if not (shouldFetchResource state resolved baseUrl "script") then
                        eprintfn "[adblock] Blocked module: %s" resolved
                        None
                    else
                    try
                        Some (resourceText resolved, true, resolved, attrs)
                    with ex ->
                        eprintfn "[script] Failed to fetch module %s: %s" resolved ex.Message
                        None)
            let pageScripts =
                match Environment.GetEnvironmentVariable("JS_BROWSER_PRE_SCRIPT_FILE") with
                | null | "" -> pageScripts
                | path when IO.File.Exists(path) ->
                    [ IO.File.ReadAllText(path), false, baseUrl + "#pre-probe", "" ] @ pageScripts
                | path ->
                    eprintfn "[script] Pre script file missing: %s" path
                    pageScripts
            match Environment.GetEnvironmentVariable("JS_BROWSER_POST_SCRIPT_FILE") with
            | null | "" -> pageScripts
            | path when IO.File.Exists(path) ->
                pageScripts @ [ IO.File.ReadAllText(path), false, baseUrl + "#post-probe", "" ]
            | path ->
                eprintfn "[script] Post script file missing: %s" path
                pageScripts
        logLoadStage "fetchScripts"
        Js.Compile.Compile.clearPreparsedPageScripts()
        Js.Compile.Compile.preparsePageScripts(
            scripts
            |> Seq.choose (fun (script, isModule, _sourceUrl, _attrs) ->
                if isModule then None else Some script))
        logLoadStage "preparseScripts"
        let dom, quirksMode = Browser.DomService.parseHtmlWithQuirks html
        let factory = Browser.MutableDomService.createFactory()
        let mutableRoot = Browser.MutableDomService.fromDomNode factory dom

        // Resolve relative URLs in the DOM
        if baseUrl <> "" then
            Browser.PageResourceService.resolveDomUrls baseUrl mutableRoot
        logLoadStage "parseDom"

        // Inline CSS from <style> elements (resolve url() against page URL)
        let inlineCssTexts =
            Browser.ResourceDomService.extractStyleText dom
            |> List.map (Browser.PageResourceService.resolveCssUrls baseUrl)
        let inlineCss = inlineCssTexts |> String.concat "\n"

        let runParallel (items: 'a list) (worker: 'a -> 'b) (fallback: 'b) =
            if items.IsEmpty then []
            else
                let tasks =
                    items
                    |> List.map (fun item -> Threading.Tasks.Task.Run(fun () -> worker item))
                    |> List.toArray
                let waitTasks = tasks |> Array.map (fun task -> task :> Threading.Tasks.Task)
                try
                    Threading.Tasks.Task.WaitAll(waitTasks)
                with _ -> ()
                tasks
                |> Array.map (fun task ->
                    if task.IsCompletedSuccessfully then task.Result
                    else fallback)
                |> Array.toList

        let resolveStylesheetImports stylesheet =
            let wrapImportedItems (importRule: Browser.CssParser.ImportRule) (items: Browser.CssParser.StyleSheetItem list) =
                let layered =
                    match importRule.Layer with
                    | Some (Browser.CssParser.NamedImportLayer name) ->
                        [ Browser.CssParser.LayerRule { Name = Some name; Items = items } ]
                    | Some Browser.CssParser.AnonymousImportLayer ->
                        [ Browser.CssParser.LayerRule { Name = None; Items = items } ]
                    | None ->
                        items
                match importRule.MediaQuery with
                | Some media when media.Trim() <> "" ->
                    [ Browser.CssParser.MediaRule { Query = media.Trim(); Items = layered } ]
                | _ ->
                    layered

            let rec resolveItems depth items =
                if depth > 3 then items
                else
                    items
                    |> List.collect (function
                        | Browser.CssParser.ImportRule importRule ->
                            let resolved = Browser.UrlService.resolve baseUrl importRule.Url
                            try
                                let importedCss = resourceText resolved
                                let importedCss = Browser.PageResourceService.resolveCssUrls resolved importedCss
                                Browser.StyleService.parseStylesheet importedCss
                                |> resolveItems (depth + 1)
                                |> wrapImportedItems importRule
                            with ex ->
                                eprintfn "[css] Failed to fetch import %s: %s" resolved ex.Message
                                []
                        | item -> [ item ])

            let imports = Browser.StyleService.extractImportRules stylesheet
            if imports.IsEmpty then stylesheet
            else resolveItems 0 stylesheet

        // External CSS from <link rel="stylesheet">
        // Each with the media query it applies under; a sheet with one is wrapped in that @media.
        let linkedHrefs = Browser.IframeLoader.extractLinkedStylesheetsWithMedia dom
        let fetchExternalCssTexts () =
            let fetchOne (href, media: string option) =
                let resolvedHref =
                    if Browser.UrlService.isAbsoluteUrl href then href
                    else Browser.UrlService.resolve baseUrl href
                if not (shouldFetchResource state resolvedHref baseUrl "link") then
                    eprintfn "[adblock] Blocked stylesheet: %s" resolvedHref
                    ""
                else
                try
                    let css = resourceText resolvedHref
                    let css = Browser.PageResourceService.inlineCssImports resourceText css resolvedHref
                    // Resolve relative url() in CSS against the stylesheet's URL
                    let css = Browser.PageResourceService.resolveCssUrls resolvedHref css
                    match media with
                    | Some query -> "@media " + query + " {\n" + css + "\n}"
                    | None -> css
                with ex ->
                    eprintfn "[css] Failed to fetch stylesheet %s: %s" resolvedHref ex.Message
                    ""
            runParallel linkedHrefs fetchOne ""

        // Cosmetic filtering (adblock element hiding CSS)
        let cosmeticCss =
            match state.Adblock with
            | Some ab when ab.Enabled ->
                let domain = try System.Uri(baseUrl).Host with _ -> ""
                let cosmeticRules = Browser.AdblockService.cosmeticStylesheet ab domain
                if cosmeticRules.IsEmpty then "" else
                    // cosmeticStylesheet returns parsed rules; extract as CSS text
                    ""  // Cosmetic rules are already parsed, will be merged below
            | _ -> ""

        // Expose default and inline styles to scripts. External stylesheets are
        // fetched after parser-blocking scripts so resource loading cannot
        // perturb first-script execution.
        tab.CurrentCss <- inlineCss
        Browser.Cascade.documentUaRuleCount <- (Browser.StyleService.parseStylesheet defaultCss).Length
        let stylesheet =
            [ defaultCss ] @ inlineCssTexts @ [ cosmeticCss ]
            |> List.collect Browser.StyleService.parseStylesheet

        // Process @import rules: fetch external CSS and prepend to stylesheet
        let stylesheet = resolveStylesheetImports stylesheet
        logLoadStage "fetchInlineCssImports"

        // Merge cosmetic rules from adblock
        let stylesheet =
            match state.Adblock with
            | Some ab when ab.Enabled ->
                let domain = try System.Uri(baseUrl).Host with _ -> ""
                let cosmeticRules = Browser.AdblockService.cosmeticStylesheet ab domain
                stylesheet @ cosmeticRules
            | _ -> stylesheet

        // Update adblock ref for image loader
        adblockRef <- state.Adblock
        currentPageUrl <- baseUrl
        Browser.ImageService.setImageFilter (
            match state.Adblock with
            | Some ab when ab.Enabled ->
                Some (fun imgUrl ->
                    let rt = Browser.AdblockService.inferResourceType imgUrl "img"
                    not (Browser.AdblockService.shouldBlock ab imgUrl baseUrl rt))
            | _ -> None)

        let queueFontFaceLoads stylesheet =
            let fontFaces = Browser.StyleService.extractFontFaces stylesheet
            // Which faces, in which order (Browser.Cascade.webFontLoads, shared with the VM
            // document): each load registers at its rank, whatever order the loads finish in.
            let resolveFontUrl (url: string) =
                let resolved =
                    if Browser.UrlService.isAbsoluteUrl url then url
                    else Browser.UrlService.resolve baseUrl url
                if shouldFetchResource state resolved baseUrl "font" then Some resolved
                else
                    eprintfn "[adblock] Blocked font: %s" resolved
                    None
            let queued = Browser.Cascade.webFontLoads resolveFontUrl fontFaces
            for load in queued do
                let resolved, family, weight, italic = load.Url, load.Family, load.Weight, load.Italic
                let loadFont () =
                    try
                        try
                            let (bytes, _) = resourceBytes resolved
                            Browser.RenderService.registerWebFont load.Rank family weight italic bytes
                            if state.LoadGeneration = loadGeneration && Object.ReferenceEquals(getActiveTab state, tab) then
                                tab.LayoutCache <- Map.empty
                                tab.LayoutRoot <- None
                                tab.ContentDirty <- true
                        with ex ->
                            if traceBrowseTiming then
                                eprintfn "[font-face] async load failed %s: %s" resolved ex.Message
                    finally
                        System.Threading.Interlocked.Decrement(&pendingWebFontLoads.contents) |> ignore
                System.Threading.Interlocked.Increment(&pendingWebFontLoads.contents) |> ignore
                System.Threading.Interlocked.Increment(&webFontsRequested.contents) |> ignore
                if measurementInputs.IsSome then loadFont()
                else Threading.Tasks.Task.Run(fun () -> loadFont()) |> ignore
            queued.Length

        tab.DomRoot <- Some mutableRoot
        tab.QuirksMode <- quirksMode
        tab.Stylesheet <- stylesheet
        BrowserDomBridge.setStyleContext stylesheet (Some mutableRoot)

        // Register nodes for hit testing
        Browser.InteractiveService.clearRegistry()
        Browser.InteractiveService.registerNode mutableRoot

        if not scripts.IsEmpty then
            // Initialize storage engine lazily
            if state.Storage.IsNone then
                state.Storage <- Some (Storage.StorageEngine.init())
                // Wire cookie jar into HTTP layer
                Browser.NetworkService.setCookieJar (Storage.StorageEngine.getCookieJar state.Storage.Value)
            // Extract origin from URL
            // The storage key: the URL's origin; an opaque one (file:, data:) keeps the key it
            // had (scheme "://"), so file pages keep their storage.
            let pageOrigin =
                match Browser.WhatwgUrl.parse baseUrl None with
                | Some url ->
                    match Browser.WhatwgUrl.origin url with
                    | "null" -> url.Scheme + "://"
                    | origin -> origin
                | None -> "file://"
            // Wire form.submit() callback so JS can trigger form submission
            BrowserDomBridge.formSubmitCallback <- Some (fun formNode -> submitFormRef state formNode)
            BrowserDomBridge.formResetCallback <- Some (fun formNode -> resetFormRef state formNode)
            // Wire scroll callbacks
            BrowserDomBridge.scrollToCallback <- Some (fun _x y ->
                recordMeasurementEffect (sprintf "scroll:false:%g:%g" _x y)
                let viewportH = float (state.Height - int (Chrome.currentHeight ()))
                let maxOffset = max 0.0 (tab.ContentHeight * state.ZoomLevel - viewportH)
                tab.ContentScrollY.Value <- max 0.0 (min maxOffset y))
            BrowserDomBridge.scrollByCallback <- Some (fun _x dy ->
                recordMeasurementEffect (sprintf "scroll:true:%g:%g" _x dy)
                let viewportH = float (state.Height - int (Chrome.currentHeight ()))
                let maxOffset = max 0.0 (tab.ContentHeight * state.ZoomLevel - viewportH)
                tab.ContentScrollY.Value <- max 0.0 (min maxOffset (tab.ContentScrollY.Peek() + dy)))
            BrowserDomBridge.scrollIntoViewCallback <- Some (fun handle ->
                match tab.PageJsBridge with
                | Some bridge ->
                    match bridge.Handles.TryGetNode(handle) with
                    | Some node ->
                        match Map.tryFind node.id tab.LayoutBoxMap with
                        | Some box -> tab.ContentScrollY.Value <- max 0.0 box.y
                        | None -> ()
                    | None -> ()
                | None -> ())
            // Wire history callbacks
            BrowserDomBridge.pushStateCallback <- Some (fun url ->
                let resolved =
                    if Browser.UrlService.isAbsoluteUrl url then url
                    else Browser.UrlService.resolve baseUrl url
                recordMeasurementEffect (sprintf "history:1:0:%s" resolved)
                tab.History <- NavigationHistory.push resolved tab.History
                state.Chrome.Url.Value <- resolved
                state.Chrome.UrlInput.Value <- resolved
                state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack tab.History
                state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward tab.History)
            BrowserDomBridge.replaceStateCallback <- Some (fun url ->
                let resolved =
                    if Browser.UrlService.isAbsoluteUrl url then url
                    else Browser.UrlService.resolve baseUrl url
                recordMeasurementEffect (sprintf "history:2:0:%s" resolved)
                tab.History <- { tab.History with Current = resolved }
                state.Chrome.Url.Value <- resolved
                state.Chrome.UrlInput.Value <- resolved
                state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack tab.History
                state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward tab.History)
            // Wire navigation callbacks
            BrowserDomBridge.navigateCallback <- Some (fun url ->
                recordMeasurementEffect (sprintf "navigate:1:%s" url)
                navigateRef state url)
            BrowserDomBridge.reloadCallback <- Some (fun () ->
                recordMeasurementEffect "navigate:3:"
                reloadRef state ())
            BrowserDomBridge.goBackCallback <- Some (fun () ->
                recordMeasurementEffect "history:3:-1:"
                goBackRef state ())
            BrowserDomBridge.goForwardCallback <- Some (fun () ->
                recordMeasurementEffect "history:3:1:"
                goForwardRef state ())
            // Wire viewport size callbacks
            BrowserDomBridge.getViewportWidthCallback <- Some (fun () -> state.Width)
            BrowserDomBridge.getViewportHeightCallback <- Some (fun () -> state.Height - int (Chrome.currentHeight ()))
            let debugBrowser =
                match System.Environment.GetEnvironmentVariable("JS_BROWSER_DEBUG") with
                | null
                | ""
                | "0"
                | "false"
                | "False"
                | "FALSE" -> false
                | _ -> true
            if debugBrowser then
                eprintfn "[browser-app] before-apply-inline-scripts scripts=%d" scripts.Length
            tab.PageJsBridge <-
                BrowserDomBridge.applyInlineScripts
                    mutableRoot
                    scripts
                    (Some state.Storage.Value)
                    (Some pageOrigin)
                    (Some baseUrl)
                    state.EnableBrowserTestRuntime
                    state.DispatchLifecycleEvents
            if debugBrowser then
                eprintfn "[browser-app] after-apply-inline-scripts hasBridge=%b" tab.PageJsBridge.IsSome
        logLoadStage "applyInlineScripts"

        let externalCssTexts = fetchExternalCssTexts()
        logLoadStage "fetchExternalCss"
        let externalCss = externalCssTexts |> String.concat "\n"
        tab.CurrentCss <- externalCss + "\n" + inlineCss
        Browser.Cascade.documentUaRuleCount <- (Browser.StyleService.parseStylesheet defaultCss).Length
        let fullStylesheet =
            [ defaultCss ] @ externalCssTexts @ inlineCssTexts @ [ cosmeticCss ]
            |> List.collect Browser.StyleService.parseStylesheet
        logLoadStage "parseExternalCss"
        let fullStylesheet = resolveStylesheetImports fullStylesheet
        logLoadStage "fetchCssImports"
        let fullStylesheet =
            match state.Adblock with
            | Some ab when ab.Enabled ->
                let domain = try System.Uri(baseUrl).Host with _ -> ""
                fullStylesheet @ Browser.AdblockService.cosmeticStylesheet ab domain
            | _ -> fullStylesheet
        let queuedFontCount = queueFontFaceLoads fullStylesheet
        if traceBrowseTiming then
            eprintfn "[browse-timing] loadContent.queueWebFonts count=%d elapsed=%dms" queuedFontCount loadSw.Value.ElapsedMilliseconds
        tab.Stylesheet <- fullStylesheet
        BrowserDomBridge.setStyleContext fullStylesheet (Some mutableRoot)

        tab.FormValues <- Map.empty
        tab.LayoutCache <- Map.empty
        tab.LayoutRoot <- None
        tab.ContentScrollX.Value <- 0.0
        tab.ContentScrollY.Value <- 0.0
        tab.ContentDirty <- true
        tab.CurrentHtml <- html
        // Reset animation/transition state
        tab.ActiveTransitions.Clear()
        tab.ActiveAnimations.Clear()
        tab.KeyframeMap <- Map.empty
        tab.LayoutBoxMap <- Map.empty
        tab.PendingTransitionSnapshot <- None
        Browser.RenderService.setStyleOverrides Map.empty
        Browser.SelectionService.clearSelection ()
        Browser.SelectionService.clearEditFocus ()
        logLoadStage "done"
    with ex ->
        BrowserDomBridge.clearDomBridgeHandlers ()
        tab.PageJsBridge <- None
        tab.FocusedHandle <- None
        tab.PdfViewer <- None
        tab.PdfFilename <- None
        tab.FormValues <- Map.empty
        logLoadStage "error"
        eprintfn "HTML parse error: %s" ex.Message
        if measurementInputs.IsSome then reraise()

/// The VM owns the live DOM, stylesheet, and layout; the shell keeps only source
/// bytes, opaque document ownership, and decoded display commands.
let private loadDocumentContentWithFetch (state: BrowserState) (tab: TabState) (baseUrl: string) (html: string)
        (fetch: (System.Threading.CancellationToken -> System.Threading.Tasks.Task<byte[] * string option * string>) option) =
    if isActiveTab state tab then
        state.VmPointerDown <- false
        state.ManagedPointerDownTarget <- ValueNone
        state.VmPointerInside <- false
        state.HoveredLink.Value <- ""
    if not App.EngineVm.isRequested then loadContent state baseUrl html
    else
        tab.VmGeneration <- tab.VmGeneration + 1L
        tab.VmFrameCurrent <- false
        let generation = tab.VmGeneration
        // Drop translated image references before releasing their native owner.
        tab.ContentCmds <- []
        tab.VmWakeTimer |> Option.iter (fun timer -> timer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite) |> ignore)
        tab.VmDocument |> Option.iter (fun previous -> previous.Dispose())
        if isActiveTab state tab then
            BrowserDomBridge.clearDomBridgeHandlers()
            BrowserDomBridge.setLayoutContext None None
            BrowserDomBridge.setStyleContext [] None
            Browser.InteractiveService.clearRegistry()
            Browser.Selection.domRoot <- None
        tab.Stylesheet <- []
        tab.VmConsoleHistory <- []
        tab.VmNetworkHistory <- []
        tab.VmTitle <- ""
        tab.VmBackground <- Color.white
        tab.VmView <- None
        tab.VmFramePending <- false
        tab.VmFrameReady <- false
        tab.VmFrameCurrent <- false
        tab.VmPumpPending <- false
        tab.VmWakeAt <- Int64.MaxValue
        tab.DomRoot <- None
        tab.LayoutRoot <- None
        tab.LayoutCache <- Map.empty
        tab.ContentHeight <- 0.0
        tab.ContentWidth <- 0.0
        tab.ContentDirty <- true
        tab.ContentRepaintDirty <- false
        tab.CurrentHtml <- html
        tab.CurrentCss <- ""
        tab.PageJsBridge <- None
        tab.FocusedHandle <- None
        tab.PdfViewer <- None
        tab.PdfFilename <- None
        tab.FormValues <- Map.empty
        tab.ContentScrollX.Value <- 0.0
        tab.ContentScrollY.Value <- 0.0
        tab.ActiveTransitions.Clear()
        tab.ActiveAnimations.Clear()
        tab.KeyframeMap <- Map.empty
        tab.LayoutBoxMap <- Map.empty
        tab.PendingTransitionSnapshot <- None
        tab.HasStickyElements <- false
        tab.HasFixedBackgrounds <- false
        if isActiveTab state tab then
            Browser.SelectionService.clearSelection()
            Browser.SelectionService.clearEditFocus()
        let width = float state.Width
        let height = float (vmViewportHeight state)
        let scale = state.ZoomLevel
        let inputs = measurementInputs
        // A launch grant is consumed on the driver thread by the initial
        // navigation. Script-created tabs and later navigations do not inherit it.
        let longWasmTest = state.LongWasmTestOnNextDocument
        let coldWasm = state.ColdWasmOnNextDocument
        state.ColdWasmOnNextDocument <- None
        state.LongWasmTestOnNextDocument <- false
        let ownerReady = System.Threading.Tasks.TaskCompletionSource<App.EngineDocumentCoordinator.Coordinator>(
                            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
        let start () = task {
            let! owner = ownerReady.Task
            match fetch with
            | None ->
                return! App.EngineDocumentSession.Session.StartAsync(baseUrl, html, width, height, scale, ?inputs = inputs, longWasmTest = longWasmTest, ?coldWasm = coldWasm)
            | Some fetch ->
                let! bytes, contentType, effectiveUrl = fetch owner.CancellationToken
                let mutable fetchedHtml = None
                do! owner.OnDriverAsync(fun () ->
                    fetchedHtml <- vmFetchApplyRef state tab generation bytes contentType effectiveUrl)
                match fetchedHtml with
                | Some source ->
                    return! App.EngineDocumentSession.Session.StartAsync(effectiveUrl, source, width, height, scale, ?inputs = inputs, longWasmTest = longWasmTest, ?coldWasm = coldWasm)
                | None -> return raise (OperationCanceledException("Document navigation replaced by a shell document"))
        }
        let onLive session =
            if tab.VmGeneration = generation then
                tab.VmWakeAt <- Int64.MaxValue
                processVmWindowCommands state tab session
                if tab.VmGeneration = generation then
                    if isActiveTab state tab then state.Chrome.IsLoading.Value <- false
                    match session.Refresh with
                    | Some (delay, target) when delay >= 0.0 && delay <= 5.0 && tab.VmRedirectsRemaining > 0 ->
                        let url =
                            if Browser.UrlService.isAbsoluteUrl target then target
                            else Browser.UrlService.resolve tab.History.Current target
                        if url <> tab.History.Current then
                            tab.VmRedirectsRemaining <- tab.VmRedirectsRemaining - 1
                            navigateVmRef state tab 4 url
                    | _ -> ()
                if tab.VmGeneration = generation then tab.ContentDirty <- true
                state.WakeDriver()
        let onFailure (ex: exn) =
            if tab.VmGeneration = generation then
                let font = Font.regular ()
                tab.ContentCmds <- [ DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 ("Document failed: " + ex.Message), Solid Color.red) ]
                tab.VmTitle <- "Document failed: " + ex.Message
                tab.VmFrameReady <- false
                tab.ContentDirty <- false
                if isActiveTab state tab then state.Chrome.IsLoading.Value <- false
                eprintfn "[engine-vm] %s: %s" baseUrl ex.Message
                if Environment.GetEnvironmentVariable("BROWSER_VM_TRACE") = "1" then eprintfn "[engine-vm] %O" ex
                state.WakeDriver()
        let owner =
            new App.EngineDocumentCoordinator.Coordinator(start, (fun () -> state.WakeDriver()),
                onLive, onFailure, (fun () -> state.WakeDriver()))
        tab.VmDocument <- Some owner
        ownerReady.SetResult owner

let private loadDocumentContent state baseUrl html =
    loadDocumentContentWithFetch state (getActiveTab state) baseUrl html None

let private loadPdfIntoTab (state: BrowserState) (tab: TabState) (url: string) (bytes: byte[]) =
    if isActiveTab state tab then
        state.VmPointerDown <- false
        state.ManagedPointerDownTarget <- ValueNone
        state.VmPointerInside <- false
        state.HoveredLink.Value <- ""
    closeVmTab tab
    tab.VmTitle <- ""
    tab.VmBackground <- Color.white
    tab.VmView <- None
    try
        if isActiveTab state tab then BrowserDomBridge.clearDomBridgeHandlers ()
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
        let font = Font.regular ()
        tab.ContentCmds <- [ DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 ("Failed to load PDF: " + ex.Message), Solid Color.red) ]
        tab.ContentDirty <- false

let private loadPdfContent state url bytes = loadPdfIntoTab state (getActiveTab state) url bytes

// =============================================================================
// Animation/transition helpers (need MLayoutBox, so live here not in Transition.fs)
// =============================================================================

/// Check if any layout box has position: sticky
let rec private hasStickyDescendant (box: Browser.IncrementalLayout.MLayoutBox) : bool =
    if box.style.Position = Browser.Style.Sticky then true
    else box.children |> List.exists hasStickyDescendant

/// Check if any layout box has a viewport-fixed background image.
let rec private hasFixedBackgroundDescendant (box: Browser.IncrementalLayout.MLayoutBox) : bool =
    if box.style.BackgroundAttachment = Some Browser.Style.AttachFixed then true
    else box.children |> List.exists hasFixedBackgroundDescendant

/// Build a map from nodeId to MLayoutBox by walking the layout tree
let rec private buildLayoutBoxMap (box: Browser.IncrementalLayout.MLayoutBox) (acc: Map<Browser.MutableDom.NodeId, Browser.IncrementalLayout.MLayoutBox>) =
    let acc = if box.nodeId > 0 then Map.add box.nodeId box acc else acc
    box.children |> List.fold (fun a child -> buildLayoutBoxMap child a) acc

/// Find the background color that should fill the viewport ("canvas") per
/// CSS 2.1 §14.2: html's background wins; if html has no background, body's
/// background propagates to the canvas. Returns None when neither has a
/// background-color, so callers can fall back to the UA default.
let private findCanvasBackground (root: Browser.IncrementalLayout.MLayoutBox) : Color option =
    let isTag t (b: Browser.IncrementalLayout.MLayoutBox) =
        System.String.Equals(b.tag, t, System.StringComparison.OrdinalIgnoreCase)
    let toRendererColor (c: Browser.DrawOp.Color) : Color = { R = c.R; G = c.G; B = c.B; A = c.A }
    // A transparent colour is no background: it does not stop the body's from propagating.
    let pickBg (b: Browser.IncrementalLayout.MLayoutBox) =
        b.style.BackgroundColor |> Option.filter (fun c -> c.A > 0uy) |> Option.map toRendererColor
    let htmlBox = if isTag "html" root then Some root else root.children |> List.tryFind (isTag "html")
    match htmlBox with
    | Some html ->
        match pickBg html with
        | Some _ as c -> c
        | None ->
            html.children
            |> List.tryFind (isTag "body")
            |> Option.bind pickBg
    | None ->
        match pickBg root with
        | Some _ as c -> c
        | None ->
            root.children
            |> List.tryFind (isTag "body")
            |> Option.bind pickBg

/// Find the background-image URL that should fill the canvas (same propagation
/// rule as findCanvasBackground but for the image layer). Returns None when
/// neither html nor body sets a background-image.
let private findCanvasBackgroundImage (root: Browser.IncrementalLayout.MLayoutBox) : string option =
    let isTag t (b: Browser.IncrementalLayout.MLayoutBox) =
        System.String.Equals(b.tag, t, System.StringComparison.OrdinalIgnoreCase)
    let pickImg (b: Browser.IncrementalLayout.MLayoutBox) = b.style.BackgroundImage
    let htmlBox = if isTag "html" root then Some root else root.children |> List.tryFind (isTag "html")
    match htmlBox with
    | Some html ->
        match pickImg html with
        | Some _ as i -> i
        | None ->
            html.children
            |> List.tryFind (isTag "body")
            |> Option.bind pickImg
    | None ->
        match pickImg root with
        | Some _ as i -> i
        | None ->
            root.children
            |> List.tryFind (isTag "body")
            |> Option.bind pickImg

/// Build draw ops that paint the propagated body background-image across the
/// full canvas, respecting background-size: cover (the typical hero use case).
/// Returns an empty list when no image is set or the image fails to load.
let private canvasBackgroundImageOps (root: Browser.IncrementalLayout.MLayoutBox option) (canvasW: float) (canvasH: float) : Cmd list =
    match root with
    | None -> []
    | Some r ->
        match findCanvasBackgroundImage r with
        | None -> []
        | Some url ->
            match Browser.ResourceStore.image url with
            | Browser.ResourceStore.ImageReady bitmap ->
                let fb = Browser.ImageHandles.framebufferOf bitmap
                // background-size: cover semantics — scale to fill while
                // preserving aspect ratio; centred.
                let imgW = float fb.W
                let imgH = float fb.H
                if imgW > 0.0 && imgH > 0.0 then
                    let scale = max (canvasW / imgW) (canvasH / imgH)
                    let dw = imgW * scale
                    let dh = imgH * scale
                    let dx = (canvasW - dw) / 2.0
                    let dy = (canvasH - dh) / 2.0
                    let mkVec x y : Rbt.Renderer.Types.Vec2 = { X = x * 1.0<Rbt.Renderer.Types.px>; Y = y * 1.0<Rbt.Renderer.Types.px> }
                    let mkRect x y w h : Rbt.Renderer.Types.Rect = { Pos = mkVec x y; Size = mkVec w h }
                    let srcRect = mkRect 0.0 0.0 imgW imgH
                    let dstRect = mkRect dx dy dw dh
                    [ DrawImage(fb, srcRect, dstRect, true) ]
                else []
            | _ -> []


/// Scan layout boxes for new CSS animations, adding to the active list
let private scanAnimations
    (layoutBoxMap: Map<Browser.MutableDom.NodeId, Browser.IncrementalLayout.MLayoutBox>)
    (activeAnimations: ResizeArray<Browser.Transition.ActiveAnimation>)
    (keyframeMap: Map<string, (float * Browser.CssParser.Declaration list) list>)
    (layoutCache: Browser.IncrementalLayout.LayoutCache)
    (now: float) =
    let ctx = Browser.StyleService.defaultsContext
    for kv in layoutBoxMap do
        let nodeId = kv.Key
        let box = kv.Value
        match box.style.Animation with
        | Some anims ->
            // The element's custom properties (--*), so var() in keyframes resolves
            // in the element's scope (e.g. `to{background-color:var(--color-nav-surface)}`).
            let elementVars =
                match Map.tryFind nodeId layoutCache with
                | Some entry -> entry.computedMap |> Map.filter (fun k _ -> k.StartsWith("--"))
                | None -> Map.empty
            for anim in anims do
                if anim.Name <> "" && anim.PlayState = Browser.Style.AnimationRunning &&
                   not (activeAnimations |> Seq.exists (fun a ->
                       a.NodeId = nodeId && a.AnimationName = anim.Name)) then
                    match Map.tryFind anim.Name keyframeMap with
                    | Some frames when not frames.IsEmpty ->
                        let requiresLayout =
                            frames
                            |> List.exists (fun (_, decls) ->
                                decls
                                |> List.exists (fun d -> Browser.Transition.isLayoutAffectingProperty d.Property))
                        let resolved = frames |> List.map (fun (pct, decls) ->
                            // Resolve keyframe values in the element's var scope: start
                            // from its custom properties, then layer the keyframe decls.
                            let kfComputed = decls |> List.fold (fun acc d ->
                                Map.add d.Property d.Value acc) elementVars
                            (pct, Browser.StyleService.valueToStyle ctx kfComputed))
                        // CSS property names the keyframes declare (for override decisions).
                        let animatedProps =
                            frames |> List.collect (fun (_, decls) -> decls |> List.map (fun d -> d.Property))
                            |> Set.ofList
                        activeAnimations.Add({
                            NodeId = nodeId; AnimationName = anim.Name
                            Keyframes = resolved; BaseStyle = box.style
                            RequiresLayout = requiresLayout
                            Duration = anim.Duration; Delay = anim.Delay
                            Timing = anim.Timing
                            IterationCount = anim.IterationCount
                            Direction = anim.Direction
                            FillMode = anim.FillMode
                            StartTime = now
                            Timeline = anim.Timeline
                            RangeStart = anim.RangeStart
                            RangeEnd = anim.RangeEnd
                            ElementTop = box.y
                            ElementHeight = box.height
                            AnimatedProps = animatedProps })
                    | _ -> ()
        | None -> ()

/// Detect style changes between previous and current layout, starting transitions
let private detectTransitions
    (prevStyles: Map<Browser.MutableDom.NodeId, Browser.Style.Style>)
    (layoutBoxMap: Map<Browser.MutableDom.NodeId, Browser.IncrementalLayout.MLayoutBox>)
    (activeTransitions: ResizeArray<Browser.Transition.ActiveTransition>)
    (now: float) =
    for kv in prevStyles do
        let nodeId = kv.Key
        let oldStyle = kv.Value
        match Map.tryFind nodeId layoutBoxMap with
        | Some newBox when newBox.style <> oldStyle ->
            match newBox.style.Transition with
            | Some transitions when not transitions.IsEmpty ->
                activeTransitions.RemoveAll(fun t -> t.NodeId = nodeId) |> ignore
                activeTransitions.Add({
                    NodeId = nodeId; StartStyle = oldStyle
                    EndStyle = newBox.style; StartTime = now })
            | _ -> ()
        | _ -> ()

/// Snapshot styles of nodes that have transitions defined
let private snapshotTransitionStyles (layoutBoxMap: Map<Browser.MutableDom.NodeId, Browser.IncrementalLayout.MLayoutBox>) =
    layoutBoxMap
    |> Map.filter (fun _ box -> box.style.Transition.IsSome)
    |> Map.map (fun _ box -> box.style)

let private updatePaintInputs (state: BrowserState) (tab: TabState) (viewportHeight: int) =
    Browser.RenderService.setFormValues tab.FormValues
    Browser.RenderService.setCanvasFramebuffers (Some (App.BrowserDomBridge.getCanvasFramebuffers()))
    Browser.RenderService.setVideoFramebuffers (Browser.VideoService.getFramebuffers())
    Browser.RenderService.setViewportPaintContext
        (tab.ContentScrollX.Peek() / state.ZoomLevel)
        (tab.ContentScrollY.Peek() / state.ZoomLevel)
        (float state.Width / state.ZoomLevel)
        (float viewportHeight / state.ZoomLevel)

/// The last VM frame was ready at this view and nothing has run in the document since (no
/// operation queued or running): the document would paint the same display list, which the
/// content commands already hold, so a repaint needs no call into it. A playing video changes
/// without an operation.
let private vmFrameCurrentAt (state: BrowserState) (tab: TabState) (owner: App.EngineDocumentCoordinator.Coordinator) width height =
    let view = width, height, state.ZoomLevel, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
    tab.VmFrameCurrent && tab.VmView = Some view && not owner.IsBusy && not tab.ContentDirty
    && not (Platform.VideoDecode.hasPlayingSession())

let private paintExistingLayout (state: BrowserState) (height: int) =
    let tab = getActiveTab state
    match tab.VmDocument, tab.PdfViewer, tab.LayoutRoot with
    | Some owner, _, _ ->
        tab.ContentRepaintDirty <- false
        if not (vmFrameCurrentAt state tab owner state.Width height) then tab.ContentDirty <- true
    | None, Some _, _ ->
        tab.ContentRepaintDirty <- false
    | None, None, Some layoutBox ->
        tab.ContentRepaintDirty <- false
        try
            let attributionStart = App.EngineAttribution.now ()
            let traceBrowseTiming = System.Environment.GetEnvironmentVariable("BROWSER_TRACE_BROWSE_TIMING") = "1"
            let sw = if traceBrowseTiming then Some (System.Diagnostics.Stopwatch.StartNew()) else None
            let logStage stage =
                match sw with
                | Some sw -> eprintfn "[browse-timing] repaintContent.%s=%dms" stage sw.ElapsedMilliseconds
                | None -> ()
            if tab.HasStickyElements then tab.LastStickyScrollY <- tab.ContentScrollY.Peek()
            let now = animationNow()
            let overrides = Browser.TransitionService.buildStyleOverrides tab.ActiveAnimations tab.ActiveTransitions now
            Browser.RenderService.setStyleOverrides overrides
            updatePaintInputs state tab height
            let paintStart = App.EngineAttribution.now ()
            App.EngineAttribution.parent.Interval("dotnet.repaint-prep", attributionStart, paintStart)
            let ops = Browser.RenderService.paint layoutBox
            let paintEnd = App.EngineAttribution.now ()
            App.EngineAttribution.parent.Interval("dotnet.paint", paintStart, paintEnd)
            if measurementInputs.IsSome then measurementOps <- Some ops
            logStage "paint"
            tab.ContentCmds <- Browser.RenderService.translate ops
            App.EngineAttribution.parent.Interval("dotnet.translate", paintEnd, App.EngineAttribution.now ())
            tab.LastFixedBackgroundScrollX <- tab.ContentScrollX.Peek()
            tab.LastFixedBackgroundScrollY <- tab.ContentScrollY.Peek()
            logStage "translate"
            // A repaint keeps the layout: what arrives is laid out by the next full update.
            if Browser.EngineResources.settle () then tab.ContentDirty <- true
        with ex ->
            eprintfn "HTML repaint error: %O" ex
            if measurementInputs.IsSome then reraise()
    | None, None, None ->
        tab.ContentRepaintDirty <- false
        if tab.DomRoot.IsSome then
            tab.ContentDirty <- true

let private commitVmFrame (state: BrowserState) (tab: TabState) generation
                          (width, height, zoom, scrollX, scrollY) (frame: App.EngineVm.Frame) =
    if tab.VmGeneration = generation then
        tab.VmWakeAt <- Int64.MaxValue
        if measurementInputs.IsSome then measurementOps <- Some frame.Ops
        tab.VmView <- Some (width, height, zoom, scrollX, scrollY)
        tab.ContentCmds <- App.EngineAttribution.time "detail.ui.translate" (fun () -> Browser.RenderService.translate frame.Ops)
        tab.ContentHeight <- max (float height / zoom) frame.ContentHeight
        tab.ContentWidth <- max (float width / zoom) frame.ContentWidth
        tab.VmBackground <- { R = frame.Background.R; G = frame.Background.G
                              B = frame.Background.B; A = frame.Background.A }
        tab.VmScrollbarColor <-
            frame.ScrollbarColor |> Option.map (fun (thumb, track) ->
                ({ R = thumb.R; G = thumb.G; B = thumb.B; A = thumb.A },
                 { R = track.R; G = track.G; B = track.B; A = track.A }))
        tab.VmTitle <- frame.Title
        tab.VmFrameReady <- frame.Ready
        tab.VmFrameCurrent <- frame.Ready
        tab.VmFrameOps <- (match tab.VmDocument with Some owner -> owner.Started | None -> -1L)
        if not frame.Ready then tab.ContentDirty <- true
        vmSession tab |> Option.iter (processVmWindowCommands state tab)
        state.WakeDriver()

/// Commit a frame that came back with a turn or an input. It was rendered after everything the
/// document ran before it (operations run in order), so it answers a redraw asked for by those
/// (an earlier clock advance, a turn); what the commit itself brings (a frame not ready, window
/// commands) asks again.
let private commitFoldedVmFrame (state: BrowserState) (tab: TabState) generation view (frame: App.EngineVm.Frame) =
    if tab.VmGeneration = generation then
        tab.ContentDirty <- false
        tab.ContentRepaintDirty <- false
    commitVmFrame state tab generation view frame

let private queueVmFrame (state: BrowserState) (tab: TabState) (width: int) (height: int)
                         (after: App.EngineVm.Frame -> unit) =
    let owner = tab.VmDocument.Value
    let generation = tab.VmGeneration
    let zoom = state.ZoomLevel
    let scrollX, scrollY = tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
    let view = width, height, zoom, scrollX, scrollY
    owner.Enqueue(
        (fun session -> session.FrameAsync(float width / zoom, float height / zoom, zoom,
                                           scrollX / zoom, scrollY / zoom)),
        (fun frame ->
            commitVmFrame state tab generation view frame
            if tab.VmGeneration = generation then after frame))

/// Keep the operation's queue position while the driver commits intermediate
/// frames and effects; no later input can pass its viewport barrier.
let private readyVmView (state: BrowserState) (tab: TabState)
                        (owner: App.EngineDocumentCoordinator.Coordinator)
                        generation (width, height, zoom, scrollX, scrollY as view)
                        (session: App.EngineDocumentSession.Session) = task {
    let clock = Diagnostics.Stopwatch.StartNew()
    let mutable ready = false
    while not ready do
        if clock.ElapsedMilliseconds > 30000L then
            raise (TimeoutException("Document did not produce a ready frame"))
        let! frame = session.FrameAsync(float width / zoom, float height / zoom, zoom,
                                        scrollX / zoom, scrollY / zoom)
        do! owner.OnDriverAsync(fun () -> commitVmFrame state tab generation view frame)
        ready <- frame.Ready
        if not ready then
            do! session.PumpAsync()
            do! owner.OnDriverAsync(fun () ->
                if tab.VmGeneration = generation then processVmWindowCommands state tab session)
            let delayed = App.EngineAttribution.now ()
            do! System.Threading.Tasks.Task.Delay(5)
            App.EngineAttribution.parent.Interval("coord.ready-poll-delay", delayed, App.EngineAttribution.now ())
}

/// Re-layout and re-paint content
let private updateContent (state: BrowserState) (width: int) (height: int) =
    let tab = getActiveTab state
    match tab.VmDocument, tab.PdfViewer, tab.DomRoot with
    | Some _, _, _ ->
        if not tab.VmFramePending then
            tab.ContentDirty <- false
            tab.ContentRepaintDirty <- false
            tab.VmFramePending <- true
            queueVmFrame state tab width height (fun _ -> tab.VmFramePending <- false) |> ignore
    | None, Some viewer, _ ->
        viewer.ViewportWidth.Value <- float width
        viewer.ViewportHeight.Value <- float height
        tab.ContentDirty <- false
        tab.ContentRepaintDirty <- false
    | None, None, None -> ()
    | None, None, Some domRoot ->
        // Clear dirty flag BEFORE rendering so events arriving during paint re-set it
        tab.ContentDirty <- false
        tab.ContentRepaintDirty <- false
        try
            let attributionStart = App.EngineAttribution.now ()
            let traceBrowseTiming = System.Environment.GetEnvironmentVariable("BROWSER_TRACE_BROWSE_TIMING") = "1"
            let sw = if traceBrowseTiming then Some (System.Diagnostics.Stopwatch.StartNew()) else None
            let logStage stage =
                match sw with
                | Some sw -> eprintfn "[browse-timing] updateContent.%s=%dms" stage sw.ElapsedMilliseconds
                | None -> ()
            // Layout and paint read only the engine's resource store: completions that arrived are
            // delivered first, and the frame is rendered again while loads complete at once.
            let renderOnce () =
                let layoutStart = App.EngineAttribution.now ()
                let ctx = { Browser.StyleService.defaultsContext with QuirksMode = tab.QuirksMode }
                let stats = Browser.LayoutService.createStats()
                let layoutWidth = float width / state.ZoomLevel
                Browser.ImageSource.setDevicePixelRatio state.ZoomLevel
                let now = animationNow()

                // Pre-layout: compute overrides from already-active animations/transitions
                // so that layout-affecting properties (width, height, margin, padding) take effect
                let preScrollCtx =
                    Browser.TransitionService.scrollCtx
                        (tab.ContentScrollY.Peek()) tab.ContentHeight (float height)
                        (tab.ContentScrollX.Peek()) layoutWidth layoutWidth
                let preOverrides = Browser.TransitionService.buildStyleOverridesWithScroll tab.ActiveAnimations tab.ActiveTransitions now preScrollCtx
                Browser.LayoutService.setAnimStyleOverrides preOverrides

                // Thin-DOM: apply any pending command-ring mutations before layout
                // reads the tree (cheap two-word gate when idle).
                Browser.DomCommandRing.flushIfPending ()

                let (layoutBox, newCache, _, _) =
                    Browser.LayoutService.layoutRootOptimized
                        domRoot layoutWidth (float height) tab.Stylesheet ctx tab.LayoutCache stats
                let layoutEnd = App.EngineAttribution.now ()
                App.EngineAttribution.parent.Interval("dotnet.style-layout", layoutStart, layoutEnd)
                logStage "layout"
                tab.LayoutRoot <- Some layoutBox
                tab.LayoutCache <- newCache
                tab.ContentHeight <- layoutBox.height

                // Update layout context for getBoundingClientRect / offset dimensions
                let handles = tab.PageJsBridge |> Option.map (fun b -> b.Handles)
                BrowserDomBridge.setLayoutContext (Some layoutBox) handles
                BrowserDomBridge.setStyleContext tab.Stylesheet tab.DomRoot

                // Post-layout: detect new animations/transitions, recompute overrides for paint
                tab.LayoutBoxMap <- buildLayoutBoxMap layoutBox Map.empty
                logStage "layoutBoxMap"
                tab.KeyframeMap <- Browser.StyleService.extractKeyframes tab.Stylesheet
                // Detect transitions from pending snapshot (hover/DOM changes)
                match tab.PendingTransitionSnapshot with
                | Some prevStyles ->
                    detectTransitions prevStyles tab.LayoutBoxMap tab.ActiveTransitions now
                    tab.PendingTransitionSnapshot <- None
                | None -> ()
                scanAnimations tab.LayoutBoxMap tab.ActiveAnimations tab.KeyframeMap tab.LayoutCache now
                logStage "animations"
                let scrollCtx =
                    Browser.TransitionService.scrollCtx
                        (tab.ContentScrollY.Peek()) layoutBox.height (float height)
                        (tab.ContentScrollX.Peek()) layoutWidth layoutWidth
                let overrides = Browser.TransitionService.buildStyleOverridesWithScroll tab.ActiveAnimations tab.ActiveTransitions now scrollCtx
                Browser.RenderService.setStyleOverrides overrides

                // Sticky translations are applied by paint using the scroll context.
                tab.HasStickyElements <- hasStickyDescendant layoutBox
                tab.HasFixedBackgrounds <- hasFixedBackgroundDescendant layoutBox
                if tab.HasStickyElements then tab.LastStickyScrollY <- tab.ContentScrollY.Peek()

                Browser.SelectionService.setDomRoot domRoot
                updatePaintInputs state tab height
                let paintStart = App.EngineAttribution.now ()
                App.EngineAttribution.parent.Interval("dotnet.post-layout", layoutEnd, paintStart)
                let ops = Browser.RenderService.paint layoutBox
                let paintEnd = App.EngineAttribution.now ()
                App.EngineAttribution.parent.Interval("dotnet.paint", paintStart, paintEnd)
                if measurementInputs.IsSome then measurementOps <- Some ops
                logStage "paint"
                tab.ContentCmds <- Browser.RenderService.translate ops
                App.EngineAttribution.parent.Interval("dotnet.translate", paintEnd, App.EngineAttribution.now ())
                tab.LastFixedBackgroundScrollX <- tab.ContentScrollX.Peek()
                tab.LastFixedBackgroundScrollY <- tab.ContentScrollY.Peek()
                logStage "translate"
            Browser.EngineResources.renderSettled renderOnce
        with ex ->
            eprintfn "HTML render error: %O" ex
            if measurementInputs.IsSome then reraise()
            let font = Font.regular ()
            tab.ContentCmds <- [ DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 (sprintf "Render error: %s" ex.Message), Solid Color.red) ]

let private showVmDiagnostics (state: BrowserState) (tab: TabState) =
    if isActiveTab state tab then
        match state.DevTools with
        | None -> ()
        | Some dt ->
            dt.ConsoleEntries.Value <-
                tab.VmConsoleHistory |> List.map (fun (line, timestamp) -> { Level = "log"; Message = line; Timestamp = timestamp })
            dt.NetworkEntries.Value <-
                tab.VmNetworkHistory |> List.map (fun r ->
                    { Id = r.Id; Url = r.Url; Method = r.Method; Status = r.Status
                      Size = r.BodySize; StartTime = r.StartTime; EndTime = r.EndTime })

let private collectVmDiagnostics (state: BrowserState) (tab: TabState) (session: App.EngineDocumentSession.Session) =
    let console, network = session.TakeDiagnostics()
    if not console.IsEmpty || not network.IsEmpty then
        let bounded values =
            let length = List.length values
            if length > 128 then List.skip (length - 128) values else values
        let now = float (Diagnostics.Stopwatch.GetTimestamp()) / float Diagnostics.Stopwatch.Frequency * 1000.0
        let arrived = console |> List.map (fun line -> line, now)
        tab.VmConsoleHistory <- bounded (tab.VmConsoleHistory @ arrived)
        tab.VmNetworkHistory <-
            network |> List.fold (fun (entries: BrowserDomBridge.NetworkRecord list) (item: BrowserDomBridge.NetworkRecord) ->
                entries |> List.filter (fun existing -> existing.Id <> item.Id) |> fun remaining -> remaining @ [ item ])
                tab.VmNetworkHistory |> bounded
        showVmDiagnostics state tab

let private pumpVmTabAsync (state: BrowserState) (tab: TabState) : System.Threading.Tasks.Task =
    match tab.VmDocument with
    | None -> System.Threading.Tasks.Task.CompletedTask
    | Some owner ->
        let generation = tab.VmGeneration
        tab.VmFrameCurrent <- false
        // A turn is followed by a frame. For the tab on screen it comes in the same call, at the
        // view of the moment the turn was queued; a view that changed since asks for another.
        let width, height, zoom = state.Width, vmViewportHeight state, state.ZoomLevel
        let scrollX, scrollY = tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
        let view = width, height, zoom, scrollX, scrollY
        let withFrame = isActiveTab state tab
        owner.Enqueue((fun session -> task {
            if withFrame then
                let! frame = session.PumpFrameAsync(float width / zoom, float height / zoom, zoom, scrollX / zoom, scrollY / zoom)
                return Some frame
            else
                do! session.PumpAsync()
                return None
        }),
            (fun frame ->
                if tab.VmGeneration = generation then
                    tab.VmPumpPending <- false
                    tab.VmWakeAt <- Int64.MaxValue
                    match frame with
                    | Some frame -> commitFoldedVmFrame state tab generation view frame
                    | None ->
                        vmSession tab |> Option.iter (processVmWindowCommands state tab)
                        tab.ContentDirty <- true
                    state.WakeDriver())) :> System.Threading.Tasks.Task

/// Drain every tab, including background tabs, on the driver thread.
let private drainVmCompletions (state: BrowserState) =
    let mutable action = Unchecked.defaultof<unit -> unit>
    while state.DriverCompletions.TryDequeue(&action) do action()
    for KeyValue(_, tab) in state.Tabs do
        match tab.VmDocument with
        | None -> ()
        | Some owner ->
            owner.Drain()
            vmSession tab |> Option.iter (collectVmDiagnostics state tab)
            match vmSession tab with
            | Some session when measurementInputs.IsNone ->
                let now = Environment.TickCount64
                if tab.VmWakeAt = Int64.MaxValue && session.NextWakeDelayMs >= 0 then
                    let delay = session.NextWakeDelayMs
                    tab.VmWakeAt <- now + int64 delay
                    let timer =
                        match tab.VmWakeTimer with
                        | Some timer -> timer
                        | None ->
                            let timer = new System.Threading.Timer(
                                            System.Threading.TimerCallback(fun _ -> state.WakeDriver()),
                                            null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite)
                            tab.VmWakeTimer <- Some timer
                            timer
                    timer.Change(delay, System.Threading.Timeout.Infinite) |> ignore
                let ready = owner.TakeWork() || session.HasPendingWork || now >= tab.VmWakeAt
                if ready && not tab.VmPumpPending && not owner.IsBusy then
                    tab.VmPumpPending <- true
                    pumpVmTabAsync state tab |> ignore
            | _ -> ()

let private pumpVmAsync (state: BrowserState) = pumpVmTabAsync state (getActiveTab state)

let private advanceVmClockAsync (state: BrowserState) (timeMs: int64) : System.Threading.Tasks.Task =
    let tab = getActiveTab state
    match tab.VmDocument with
    | None -> System.Threading.Tasks.Task.CompletedTask
    | Some owner ->
        let generation = tab.VmGeneration
        tab.VmFrameCurrent <- false
        owner.Enqueue((fun session -> task {
            do! session.AdvanceClockAsync(timeMs)
            return ()
        }),
            (fun () ->
                if tab.VmGeneration = generation then
                    vmSession tab |> Option.iter (processVmWindowCommands state tab)
                    tab.ContentDirty <- true
                    state.WakeDriver())) :> System.Threading.Tasks.Task

let private ensureVmFrameAsync (state: BrowserState) width height : System.Threading.Tasks.Task =
    let completion = System.Threading.Tasks.TaskCompletionSource<unit>(
                        System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
    let rec attempt width height =
        let tab = getActiveTab state
        let generation = tab.VmGeneration
        match tab.VmDocument with
        | None ->
            try
                if tab.ContentDirty then updateContent state width height
                elif tab.ContentRepaintDirty then paintExistingLayout state height
                completion.TrySetResult(()) |> ignore
            with ex -> completion.TrySetException(ex) |> ignore
        | Some owner when vmFrameCurrentAt state tab owner width height ->
            tab.ContentRepaintDirty <- false
            completion.TrySetResult(()) |> ignore
        | Some owner ->
            // The frame asked for here is what the dirty flags ask for (as updateContent clears them
            // when it queues one); a change that arrives while it runs sets them again.
            tab.ContentDirty <- false
            tab.ContentRepaintDirty <- false
            let mutable view = width, height, state.ZoomLevel, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
            let pending = owner.Enqueue((fun session -> task {
                let mutable current = false
                while not current do
                    // The operation just before this one may have brought the frame back with it
                    // (an input or a turn). Its completion ran on the driver before this operation
                    // was started (Coordinator: one at a time, the next started after the last
                    // completed), so these fields are settled; the frame is current when it was
                    // committed with no operation started since but this one.
                    let answered =
                        tab.VmGeneration = generation && tab.VmFrameCurrent && tab.VmView = Some view
                        && tab.VmFrameOps = owner.Started - 1L
                    if not answered then
                        do! readyVmView state tab owner generation view session
                    do! owner.OnDriverAsync(fun () ->
                        let latest = state.Width, vmViewportHeight state, state.ZoomLevel,
                                     tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
                        current <- latest = view
                        view <- latest)
                return ()
            }), ignore)
            pending.ContinueWith(Action<System.Threading.Tasks.Task<unit>>(fun finished ->
                let posted = App.EngineAttribution.now ()
                state.DriverCompletions.Enqueue(fun () ->
                    App.EngineAttribution.parent.Interval("coord.frame-completion-wait", posted, App.EngineAttribution.now ())
                    if not (obj.ReferenceEquals(tab, getActiveTab state)) || generation <> tab.VmGeneration then
                        attempt state.Width (vmViewportHeight state)
                    elif finished.IsCanceled then
                        completion.TrySetCanceled() |> ignore
                    elif finished.IsFaulted then
                        completion.TrySetException(finished.Exception.GetBaseException()) |> ignore
                    else completion.TrySetResult(()) |> ignore)
                state.WakeDriver()), System.Threading.Tasks.TaskScheduler.Default) |> ignore
    attempt width height
    completion.Task :> System.Threading.Tasks.Task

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
    match Browser.InteractiveService.getNodeById nodeId with
    | Some node -> findLinkHrefInNode node
    | None -> None

let private fetchBytesWithContentType (url: string) =
    Browser.NetworkService.fetchBytesWithContentType url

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
        Browser.InteractiveService.clearRegistry()
        Browser.InteractiveService.registerNode domRoot
    | None -> ()

let private markBridgeMutation (state: BrowserState) =
    let tab = getActiveTab state
    let prevStyles = snapshotTransitionStyles tab.LayoutBoxMap
    refreshInteractiveTree state
    tab.ContentDirty <- true
    if not prevStyles.IsEmpty then
        tab.PendingTransitionSnapshot <- Some prevStyles

let private hasDirtyDom (tab: TabState) =
    match tab.DomRoot with
    | Some root -> root.dirty || root.subtreeDirty
    | None -> false

let private markDirtyFromDomFlags (tab: TabState) =
    if hasDirtyDom tab then
        tab.ContentDirty <- true

let private consumeBridgeMutationDirty (tab: TabState) =
    // The thin-DOM command ring mutates the managed tree directly at turn end;
    // it does not publish the legacy bridge's mutation flag.
    let bridgeChanged = BrowserDomBridge.consumeDomMutationDirty()
    let changed = bridgeChanged || hasDirtyDom tab
    if changed then
        traceDirtySource (sprintf "consumeDomMutationDirty changed=true domDirty=%b" (hasDirtyDom tab))
        markDirtyFromDomFlags tab
    changed

let private processBridgeMessages (tab: TabState) =
    let mutable processed = false
    match tab.PageJsBridge with
    | Some bridge ->
        try
            processed <- Browser.NativeBridge.processMessages bridge.Region bridge.Handles > 0
        with _ -> ()
    | None -> ()
    if processed then
        traceDirtySource (sprintf "processBridgeMessages processed=true domDirty=%b" (hasDirtyDom tab))
        markDirtyFromDomFlags tab
    processed

let private dispatchClickToJs (state: BrowserState) (targetNode: Browser.MutableDom.DomNode) (x: float) (y: float) : bool option =
    let tab = getActiveTab state
    match tab.PageJsBridge with
    | None -> None
    | Some bridge ->
        App.EngineAttribution.time "dotnet.js" (fun () ->
            BrowserDomBridge.dispatchClickToJs bridge targetNode x y (fun () -> markBridgeMutation state))

let private dispatchKeyToJs (state: BrowserState) (eventType: string) (key: string) (ctrlDown: bool) (shiftDown: bool) : bool option =
    let tab = getActiveTab state
    match tab.PageJsBridge with
    | None -> None
    | Some _ ->
        App.EngineAttribution.time "dotnet.js" (fun () ->
            BrowserDomBridge.dispatchKeyToJs tab.FocusedHandle eventType key ctrlDown shiftDown (fun () ->
                tab.ContentDirty <- true))

let private dispatchSimpleEventToJs (state: BrowserState) (targetNode: Browser.MutableDom.DomNode) (eventType: string) =
    let tab = getActiveTab state
    match tab.PageJsBridge with
    | None -> ()
    | Some bridge ->
        App.EngineAttribution.time "dotnet.js" (fun () ->
            ignore (BrowserDomBridge.dispatchHostEventToJs bridge targetNode eventType true false (fun () ->
                tab.ContentDirty <- true)))

let private isTextInput (nodeId: Browser.MutableDom.NodeId) : bool =
    match Browser.InteractiveService.getNodeById nodeId with
    | Some node -> Browser.FormDomService.isTextInputNode node
    | None -> false

let private collectFocusableNodes (state: BrowserState) : Browser.MutableDom.DomNode list =
    let tab = getActiveTab state
    match tab.DomRoot with
    | None -> []
    | Some root -> Browser.FormDomService.collectFocusableNodes root

let private getFormValue (state: BrowserState) (nodeId: Browser.MutableDom.NodeId) : string =
    let tab = getActiveTab state
    Browser.FormStateService.getFormValue tab.FormValues Browser.InteractiveService.getNodeById nodeId

let private setFormValue (state: BrowserState) (nodeId: Browser.MutableDom.NodeId) (value: string) =
    let tab = getActiveTab state
    tab.FormValues <- Browser.FormStateService.setFormValue tab.FormValues nodeId value
    match Browser.InteractiveService.getNodeById nodeId with
    | Some node ->
        Browser.MutableDomService.setAttribute node "value" value
        markBridgeMutation state
    | None -> ()

let private setCheckboxValue (state: BrowserState) (node: Browser.MutableDom.DomNode) (checked': bool) =
    let tab = getActiveTab state
    tab.FormValues <- Browser.FormStateService.setCheckboxValue tab.FormValues node.id checked'
    if checked' then
        Browser.MutableDomService.setAttribute node "checked" ""
    else
        Browser.MutableDomService.removeAttribute node "checked"
    markBridgeMutation state

let private getCheckboxChecked (state: BrowserState) (node: Browser.MutableDom.DomNode) : bool =
    let tab = getActiveTab state
    Browser.FormStateService.getCheckboxChecked tab.FormValues node

let private uncheckRadioGroup (state: BrowserState) (clickedNode: Browser.MutableDom.DomNode) =
    let tab = getActiveTab state
    match tab.DomRoot with
    | None -> ()
    | Some root ->
        for peerId in Browser.FormDomService.collectRadioGroupPeerIds root clickedNode do
            match Browser.InteractiveService.getNodeById peerId with
            | Some peer -> setCheckboxValue state peer false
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
            match Browser.InteractiveService.getNodeById nodeId with
            | Some node ->
                match node.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) ->
                    let inputType = attrs.TryFind "type" |> Option.defaultValue "text" |> fun t -> t.ToLowerInvariant()
                    if inputType = "password" then System.String('\u2022', value.Length) else value
                | _ -> value
            | None -> value
        let textLeft = box.x + 4.0
        let relX = max 0.0 (contentX - textLeft)
        let best =
            Browser.InteractionService.nearestCaretIndex displayText relX (fun prefix ->
                Browser.RenderService.measureTextForStyle box.style prefix)
        Browser.SelectionUiService.startSelectionAt nodeId best
    | None ->
        let value = getFormValue state nodeId
        Browser.SelectionUiService.startSelectionAt nodeId value.Length

let private dispatchInputEventToJs (state: BrowserState) (nodeId: Browser.MutableDom.NodeId) =
    match Browser.InteractiveService.getNodeById nodeId with
    | Some node -> dispatchSimpleEventToJs state node "input"
    | None -> ()

let private dispatchChangeEventToJs (state: BrowserState) (nodeId: Browser.MutableDom.NodeId) =
    match Browser.InteractiveService.getNodeById nodeId with
    | Some node -> dispatchSimpleEventToJs state node "change"
    | None -> ()

// Forward ref: set after submitForm is defined (below navigate)
let mutable private trySubmitParentFormRef : (BrowserState -> Browser.MutableDom.NodeId -> unit) = fun _ _ -> ()

let private applyTextInputEdit (state: BrowserState) (key: string) : bool =
    match Browser.SelectionService.focusedEditableId () with
    | Some nodeId when isTextInput nodeId ->
        // Check disabled/readonly — allow cursor movement but block mutations
        let nodeOpt = Browser.InteractiveService.getNodeById nodeId
        let isRO = nodeOpt |> Option.map (fun n -> Browser.FormDomService.isReadonlyNode n || Browser.FormDomService.isDisabledNode n) |> Option.defaultValue false
        let value = getFormValue state nodeId
        let caretPos =
            match Browser.SelectionService.getCaretPosition () with
            | Some pos -> min (max 0 pos.CharOffset) value.Length
            | None -> value.Length
        match Browser.InteractionService.applyTextEdit key isRO value caretPos state.CtrlDown with
        | Browser.InteractionService.Submit ->
            dispatchChangeEventToJs state nodeId
            trySubmitParentFormRef state nodeId
            true
        | Browser.InteractionService.ReplaceValue (newValue, newCaret) ->
            setFormValue state nodeId newValue
            Browser.SelectionUiService.startSelectionAt nodeId newCaret
            if key <> "Backspace" && key <> "Delete" then
                dispatchInputEventToJs state nodeId
            true
        | Browser.InteractionService.MoveCaret newCaret ->
            Browser.SelectionUiService.startSelectionAt nodeId newCaret
            true
        | Browser.InteractionService.NoEdit -> false
    | _ -> false

let private dispatchFocusChangeToJs (state: BrowserState) (nextFocus: Browser.MutableDom.DomNode option) =
    let tab = getActiveTab state
    match tab.PageJsBridge with
    | None -> ()
    | Some bridge ->
        tab.FocusedHandle <-
            BrowserDomBridge.dispatchFocusChangeToJs bridge tab.FocusedHandle nextFocus (fun () ->
                tab.ContentDirty <- true)


/// The VM receives viewport CSS coordinates. It owns hit testing, interaction
/// state and selection; only the resulting shell effects cross this boundary.
let private sendVmInputWith (state: BrowserState) (tab: TabState) (input: Browser.VmWire.InputEvent)
                            (onResult: Browser.VmWire.InputResult -> unit) =
    match tab.VmDocument with
    | None -> System.Threading.Tasks.Task.FromResult false
    | Some owner ->
        let generation = tab.VmGeneration
        let zoom = state.ZoomLevel
        let width = state.Width
        let height = vmViewportHeight state
        let view = width, height, zoom, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
        // The input needs the document laid out for this view. When the last frame was ready at
        // this view and nothing has run in the document since (no operation queued or running),
        // that layout stands: no frame before the input.
        let frameCurrent = tab.VmFrameCurrent && tab.VmView = Some view && not owner.IsBusy
        tab.VmFrameCurrent <- false
        // The frame an input calls for comes back with it for the tab on screen (one call).
        let withFrame = isActiveTab state tab
        let folded: App.EngineVm.Frame option ref = ref None
        let run (session: App.EngineDocumentSession.Session) = task {
            if not frameCurrent then
                do! readyVmView state tab owner generation view session
            if withFrame then
                let _, _, _, scrollX, scrollY = view
                let! result, frame =
                    session.InputFrameAsync(input, float width / zoom, float height / zoom, zoom, scrollX / zoom, scrollY / zoom)
                folded.Value <- frame
                return result
            else
                return! session.InputAsync input
        }
        let complete (result: Browser.VmWire.InputResult) =
            if tab.VmGeneration = generation then
                tab.VmWakeAt <- Int64.MaxValue
                match folded.Value with
                | Some frame -> commitFoldedVmFrame state tab generation view frame
                | None ->
                    if result.LayoutDirty then tab.ContentDirty <- true
                    elif result.PaintDirty then markContentRepaintDirty tab
                    // An input that changed neither layout nor paint (a pointer move over nothing
                    // that reacts) leaves the frame committed just before it current: no operation
                    // but this one started since, at this view.
                    elif result.Navigate.IsNone && tab.VmFrameReady && tab.VmView = Some view
                         && tab.VmFrameOps = owner.Started - 1L then
                        tab.VmFrameCurrent <- true
                        tab.VmFrameOps <- owner.Started
                if isActiveTab state tab then state.HoveredLink.Value <- result.HoveredLink
                result.Clipboard |> Option.iter App.Shell.TextField.clipboardSet
                result.ScrollY |> Option.iter (fun y ->
                    let maxOffset = max 0.0 (tab.ContentHeight * zoom - float height)
                    tab.ContentScrollY.Value <- max 0.0 (min maxOffset (y * zoom)))
                result.Navigate |> Option.iter (fun url -> navigateVmRef state tab 0 url)
                if tab.VmGeneration = generation then
                    vmSession tab |> Option.iter (processVmWindowCommands state tab)
                if tab.VmGeneration = generation then onResult result
                state.WakeDriver()
        let pending =
            match input with
            | Browser.VmWire.PointerMove _ when not state.ControlPointerDispatch ->
                let skipped: Browser.VmWire.InputResult =
                    { Handled = false; LayoutDirty = false; PaintDirty = false
                      HoveredLink = ""; Navigate = None; ScrollY = None; Clipboard = None }
                owner.EnqueueMotion(run, complete, skipped)
            | _ -> owner.Enqueue(run, complete)
        task {
            let! result = pending
            return result.Handled || result.Navigate.IsSome
        }

let private sendVmInput (state: BrowserState) tab input =
    let pending = sendVmInputWith state tab input ignore
    state.LastVmInput <- Some (pending :> System.Threading.Tasks.Task)
    pending

let private vmContentPoint (state: BrowserState) (x: float) (y: float) =
    let top = match state.ContentViewport with Some b -> b.Y | None -> Chrome.currentHeight ()
    x / state.ZoomLevel, (y - top) / state.ZoomLevel

/// A synthetic content click uses the same VM down/up lifecycle as the window.
let private vmClickContentAt (state: BrowserState) (x: float) (y: float) =
    let tab = getActiveTab state
    let px, py = x / state.ZoomLevel, y / state.ZoomLevel
    ignore (sendVmInput state tab (Browser.VmWire.PointerDown(px, py)))
    sendVmInput state tab (Browser.VmWire.PointerUp(px, py))

let private pressKeyInPage (state: BrowserState) (key: string) : bool =
    let tab = getActiveTab state
    match tab.VmDocument with
    | Some _ -> invalidOp "VM keys must be dispatched asynchronously"
    | None ->
        // Tab key: cycle focus through focusable elements
        if key = "Tab" then
            let focusables = collectFocusableNodes state
            match Browser.InteractionService.nextFocusTarget state.ShiftDown (Browser.SelectionService.focusedEditableId ()) focusables with
            | Some nextNode ->
                dispatchFocusChangeToJs state (Some nextNode)
                if Browser.FormDomService.isTextInputNode nextNode then
                    Browser.SelectionService.setEditFocus nextNode.id
                else
                    Browser.SelectionService.clearEditFocus ()
                true
            | None -> false
        else
            let keyDownAllowed = defaultArg (dispatchKeyToJs state "keydown" key state.CtrlDown state.ShiftDown) true
            let edited = if keyDownAllowed then applyTextInputEdit state key else false
            ignore (dispatchKeyToJs state "keyup" key state.CtrlDown state.ShiftDown)
            keyDownAllowed || edited || tab.PageJsBridge.IsSome || Browser.SelectionService.hasEditFocus ()
let private vmKeyInput (state: BrowserState) (key: string) =
    let vmKey, shift, ctrl =
        if key = "Shift+Tab" then "Tab", true, state.CtrlDown
        elif key.Equals("Ctrl+c", StringComparison.OrdinalIgnoreCase) then "c", state.ShiftDown, true
        elif key.Equals("Ctrl+v", StringComparison.OrdinalIgnoreCase) then "v", state.ShiftDown, true
        else key, state.ShiftDown, state.CtrlDown
    if ctrl && vmKey.Equals("c", StringComparison.OrdinalIgnoreCase) then Browser.VmWire.CopySelection
    elif ctrl && vmKey.Equals("v", StringComparison.OrdinalIgnoreCase) then
        Browser.VmWire.Paste (defaultArg (App.Shell.TextField.clipboardGet ()) "")
    else Browser.VmWire.KeyDown(vmKey, shift, ctrl)

let private pressKeyInPageAsync (state: BrowserState) (key: string) =
    let tab = getActiveTab state
    if tab.VmDocument.IsSome then sendVmInput state tab (vmKeyInput state key)
    else System.Threading.Tasks.Task.FromResult(pressKeyInPage state key)


/// Build tab list for chrome from current tabs map
let private buildChromeTabList (state: BrowserState) : TabInfo list =
    state.Tabs
    |> Map.toList
    |> List.map (fun (id, tab) ->
        let title =
            match tab.VmDocument, tab.PdfFilename with
            | Some _, _ when tab.VmTitle <> "" -> tab.VmTitle
            | _, Some name when name <> "" -> name
            | _ ->
                if tab.VmDocument.IsSome then
                    if tab.History.Current <> "" then tab.History.Current else "New Tab"
                elif tab.CurrentHtml <> "" then pageTitle tab.CurrentHtml tab.History.Current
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

/// Sync bookmark bar items from storage
let private syncBookmarkBar (state: BrowserState) =
    match state.Storage with
    | Some engine ->
        let rootBookmarks = Storage.StorageEngine.getBookmarkEntries engine ""
        Chrome.bookmarkBarItems <-
            rootBookmarks
            |> List.sortBy (fun bm -> bm.AddedAt)
            |> List.truncate 12
            |> List.map (fun bm ->
                let title = if bm.Title <> "" then bm.Title else bm.Url
                (title, bm.Url))
    | None ->
        Chrome.bookmarkBarItems <- []

/// Sync IsBookmarked signal for current URL
let private syncIsBookmarked (state: BrowserState) =
    let tab = getActiveTab state
    let url = tab.History.Current
    let bookmarked =
        match state.Storage with
        | Some engine -> Storage.StorageEngine.isUrlBookmarked engine url
        | None -> false
    state.Chrome.IsBookmarked.Value <- bookmarked

/// Toggle bookmark for current page
let private toggleBookmark (state: BrowserState) () =
    let tab = getActiveTab state
    let url = tab.History.Current
    if url = "" || url.StartsWith("browser://") then ()
    else
        // Ensure storage
        if state.Storage.IsNone then
            state.Storage <- Some (Storage.StorageEngine.init())
        match state.Storage with
        | Some engine ->
            if Storage.StorageEngine.isUrlBookmarked engine url then
                Storage.StorageEngine.removeBookmarkEntry engine url ""
            else
                let title = pageTitle tab.CurrentHtml url
                Storage.StorageEngine.addBookmarkEntry engine url title ""
            syncIsBookmarked state
            syncBookmarkBar state
        | None -> ()

/// Generate HTML for browser://bookmarks page
let private renderBookmarksPage (state: BrowserState) : string =
    match state.Storage with
    | Some engine ->
        let bookmarks = Storage.StorageEngine.getAllBookmarks engine
        let rows =
            bookmarks
            |> List.sortByDescending (fun bm -> bm.AddedAt)
            |> List.map (fun bm ->
                let ts = bm.AddedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                let escapedTitle = bm.Title.Replace("&", "&amp;").Replace("<", "&lt;")
                let escapedUrl = bm.Url.Replace("&", "&amp;").Replace("<", "&lt;").Replace("\"", "&quot;")
                let folder = if bm.Folder = "" then "" else sprintf " <span style='color:#666;font-size:11px'>[%s]</span>" (bm.Folder.Replace("<", "&lt;"))
                sprintf "<tr><td style='padding:4px 12px;color:#888;font-size:12px;white-space:nowrap'>%s</td><td style='padding:4px 12px'><a href=\"%s\" style='color:#4a9eff'>%s</a>%s<div style='font-size:11px;color:#888'>%s</div></td></tr>"
                    ts escapedUrl escapedTitle folder escapedUrl)
            |> String.concat "\n"
        sprintf "<html><head><title>Bookmarks</title></head><body style='background:#1e1e26;color:#ddd;font-family:sans-serif;margin:0;padding:20px'><h2 style='margin:0 0 16px'>Bookmarks</h2><table style='width:100%%'>%s</table></body></html>" rows
    | None ->
        "<html><body style='background:#1e1e26;color:#ddd;padding:20px'><h2>Bookmarks</h2><p>Storage not available.</p></body></html>"

/// Generate HTML for browser://history page
let private renderHistoryPage (state: BrowserState) : string =
    match state.Storage with
    | Some engine ->
        let entries = Storage.StorageEngine.getRecentHistory engine 200
        let rows =
            entries
            |> List.map (fun e ->
                let ts = e.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                let escapedTitle = e.Title.Replace("&", "&amp;").Replace("<", "&lt;")
                let escapedUrl = e.Url.Replace("&", "&amp;").Replace("<", "&lt;").Replace("\"", "&quot;")
                sprintf "<tr><td style='padding:4px 12px;color:#888;font-size:12px;white-space:nowrap'>%s</td><td style='padding:4px 12px'><a href=\"%s\" style='color:#4a9eff'>%s</a><div style='font-size:11px;color:#888'>%s</div></td></tr>"
                    ts escapedUrl escapedTitle escapedUrl)
            |> String.concat "\n"
        sprintf "<html><head><title>History</title></head><body style='background:#1e1e26;color:#ddd;font-family:sans-serif;margin:0;padding:20px'><h2 style='margin:0 0 16px'>Browsing History</h2><table style='width:100%%'>%s</table></body></html>" rows
    | None ->
        "<html><body style='background:#1e1e26;color:#ddd;padding:20px'><h2>Browsing History</h2><p>Storage not available.</p></body></html>"

let private loadUrlIntoTab (state: BrowserState) (tab: TabState) (resolvedUrl: string) =
    if resolvedUrl.StartsWith("browser://") then
        let page = resolvedUrl.Substring(10).TrimEnd('/')
        let html =
            match page with
            | "history" -> renderHistoryPage state
            | "bookmarks" -> renderBookmarksPage state
            | _ -> sprintf "<html><body style='background:#1e1e26;color:#ddd;padding:20px'><h2>Not Found</h2><p>Unknown page: %s</p></body></html>" page
        if isActiveTab state tab then updateChromeState state resolvedUrl html
        loadDocumentContentWithFetch state tab resolvedUrl html None
    elif App.EngineVm.isRequested then
        let fetch token =
            System.Threading.Tasks.Task.FromResult(
                Browser.NetworkService.fetchBytesWithContentTypeAndEffectiveUrl resolvedUrl token)
        loadDocumentContentWithFetch state tab resolvedUrl "" (Some fetch)
    else
        BrowserDomBridge.clearNetworkLog()
        let netId = BrowserDomBridge.recordNetworkStart resolvedUrl "GET"
        let bytes, contentType = fetchBytesWithContentType resolvedUrl
        BrowserDomBridge.recordNetworkComplete netId 200 bytes.Length
        if isPdfContent resolvedUrl contentType bytes then
            loadPdfContent state resolvedUrl bytes
            updateChromePdfState state resolvedUrl
        else
            let html = Text.Encoding.UTF8.GetString(bytes)
            updateChromeState state resolvedUrl html
            loadDocumentContent state resolvedUrl html
            // The tab's title comes from the document just loaded (tab.CurrentHtml); the list
            // built above still had the previous page's.
            state.Chrome.Tabs.Value <- buildChromeTabList state

let private loadUrlIntoState state url = loadUrlIntoTab state (getActiveTab state) url

do vmFetchApplyRef <- fun state tab generation bytes contentType pageUrl ->
    if tab.VmGeneration <> generation then None
    else
        tab.History <- { tab.History with Current = pageUrl }
        if isPdfContent pageUrl contentType bytes then
            loadPdfIntoTab state tab pageUrl bytes
            if isActiveTab state tab then
                updateChromePdfState state pageUrl
                state.Chrome.IsLoading.Value <- false
            None
        else
            let html = Text.Encoding.UTF8.GetString bytes
            tab.CurrentHtml <- html
            if isActiveTab state tab then updateChromeState state pageUrl html
            match state.Storage with
            | Some engine when not (pageUrl.StartsWith("browser://")) ->
                Storage.StorageEngine.addHistoryEntry engine pageUrl (pageTitle html pageUrl)
            | _ -> ()
            Some html

/// Record a page visit to persistent history
let private recordHistory (state: BrowserState) (url: string) (html: string) =
    if not (url.StartsWith("browser://")) then
        match state.Storage with
        | Some engine ->
            let tab = getActiveTab state
            let title =
                if tab.VmDocument.IsSome then
                    if tab.VmTitle <> "" then tab.VmTitle else url
                else pageTitle html url
            Storage.StorageEngine.addHistoryEntry engine url title
        | None -> ()

/// Sync DevTools state from bridge data (console + network)
let private syncManagedDevTools (state: BrowserState) =
    match state.DevTools with
    | Some dt ->
        // Console: collect any new output
        let lines = BrowserDomBridge.takeConsoleOutput()
        if not lines.IsEmpty then
            let sw = System.Diagnostics.Stopwatch.GetTimestamp()
            let ms = float sw / float System.Diagnostics.Stopwatch.Frequency * 1000.0
            let newEntries = lines |> List.map (fun line ->
                { Level = "log"; Message = line; Timestamp = ms })
            dt.ConsoleEntries.Value <- dt.ConsoleEntries.Value @ newEntries
        // Network: refresh from log
        let netRecords = BrowserDomBridge.takeNetworkLog()
        if not netRecords.IsEmpty then
            dt.NetworkEntries.Value <-
                netRecords |> List.map (fun r ->
                    { Id = r.Id; Url = r.Url; Method = r.Method; Status = r.Status
                      Size = r.BodySize; StartTime = r.StartTime; EndTime = r.EndTime })
    | None -> ()

let private syncDevTools (state: BrowserState) =
    let tab = getActiveTab state
    if tab.VmDocument.IsSome then showVmDiagnostics state tab
    else syncManagedDevTools state

/// Navigate to a URL: fetch, push history, load content
/// Extract a `<meta http-equiv="refresh" content="N;url=X">` directive from
/// already-loaded HTML. Returns (delaySeconds, target URL) when present.
/// We follow when delay is small (≤ a few seconds) — this is the common
/// "domain moved" / "use this instead" idiom; long-delay refreshes (60+s
/// auto-refresh on a content page) we ignore.
let private extractMetaRefresh (html: string) : (float * string) option =
    if isNull html || html.Length = 0 then None else
    let re = System.Text.RegularExpressions.Regex(
                """<meta[^>]+http-equiv\s*=\s*["']?refresh["']?[^>]+content\s*=\s*["']?\s*([^"';\s]+)\s*[;,]\s*url\s*=\s*([^"'>\s]+)""",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)
    let m = re.Match(html)
    if not m.Success then None
    else
        let delayStr = m.Groups.[1].Value
        let url = m.Groups.[2].Value.Trim('\'', '"')
        match System.Double.TryParse(delayStr) with
        | true, d when d >= 0.0 && d <= 5.0 -> Some (d, url)
        | _ -> None

let rec private navigateWith (state: BrowserState) (url: string) (redirectsRemaining: int) =
    let tab = getActiveTab state
    let traceBrowseTiming = System.Environment.GetEnvironmentVariable("BROWSER_TRACE_BROWSE_TIMING") = "1"
    let sw = if traceBrowseTiming then Some (Diagnostics.Stopwatch.StartNew()) else None
    let logStage stage =
        match sw with
        | Some sw -> eprintfn "[browse-timing] navigate.%s=%dms" stage sw.ElapsedMilliseconds
        | None -> ()
    // Resolve relative URL against current page
    let resolvedUrl =
        if Browser.UrlService.isAbsoluteUrl url then url
        elif tab.History.Current <> "" then
            Browser.UrlService.resolve tab.History.Current url
        else url
    // Only the fragment differs from the current document's URL: same-document navigation.
    let fragmentOnly =
        let current = tab.History.Current
        let strip (u: string) = match u.IndexOf '#' with -1 -> u | i -> u.Substring(0, i)
        current <> "" && resolvedUrl.Contains "#" && strip resolvedUrl = strip current && resolvedUrl <> current
    match tab.PageJsBridge with
    | Some bridge when fragmentOnly && tab.VmDocument.IsNone ->
        tab.History <- NavigationHistory.push resolvedUrl tab.History
        state.Chrome.Url.Value <- resolvedUrl
        state.Chrome.UrlInput.Value <- resolvedUrl
        state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack tab.History
        state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward tab.History
        BrowserDomBridge.navigateFragmentInJs bridge resolvedUrl (fun () -> markBridgeMutation state)
    | _ ->
    try
        state.Chrome.IsLoading.Value <- true
        tab.VmRedirectsRemaining <- redirectsRemaining
        tab.History <- NavigationHistory.push resolvedUrl tab.History
        loadUrlIntoState state resolvedUrl
        // Record in persistent history
        if not App.EngineVm.isRequested then recordHistory state tab.History.Current tab.CurrentHtml
        // Sync devtools
        syncDevTools state
        // Sync bookmark state
        syncIsBookmarked state
        if not App.EngineVm.isRequested then state.Chrome.IsLoading.Value <- false
        logStage "done"
        // Follow short-delay <meta http-equiv="refresh"> redirects.
        if redirectsRemaining > 0 && not App.EngineVm.isRequested then
            let refresh = extractMetaRefresh tab.CurrentHtml
            match refresh with
            | Some (_delay, target) ->
                let nextUrl =
                    if Browser.UrlService.isAbsoluteUrl target then target
                    else Browser.UrlService.resolve tab.History.Current target
                if nextUrl <> tab.History.Current then
                    navigateWith state nextUrl (redirectsRemaining - 1)
            | None -> ()
    with ex ->
        state.Chrome.IsLoading.Value <- false
        logStage "error"
        eprintfn "Navigation failed: %s - %s" resolvedUrl ex.Message

let private navigate (state: BrowserState) (url: string) =
    let tab = getActiveTab state
    if tab.VmDocument.IsSome && url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) then
        navigateVmJavascript state tab url
    else navigateWith state url 5

/// Submit a form: collect data, navigate with GET or POST
let private submitForm (state: BrowserState) (formNode: Browser.MutableDom.DomNode) =
    let tab = getActiveTab state
    let submission = Browser.FormStateService.buildSubmission tab.FormValues tab.History.Current formNode
    if submission.Method = "POST" then
        try
            state.Chrome.IsLoading.Value <- true
            let (_status, html) =
                Browser.NetworkService.fetchWithOptions submission.ResolvedAction submission.Method submission.Headers submission.Body
            tab.History <- NavigationHistory.push submission.ResolvedAction tab.History
            updateChromeState state submission.ResolvedAction html
            loadDocumentContent state submission.ResolvedAction html
            recordHistory state submission.ResolvedAction html
            syncDevTools state
            syncIsBookmarked state
            state.Chrome.IsLoading.Value <- false
        with ex ->
            state.Chrome.IsLoading.Value <- false
            eprintfn "Form POST failed: %s - %s" submission.ResolvedAction ex.Message
    else
        navigate state (defaultArg submission.NavigateUrl submission.ResolvedAction)

/// Try to submit the parent form of a given node
let private trySubmitParentForm (state: BrowserState) (nodeId: Browser.MutableDom.NodeId) =
    match Browser.InteractiveService.getNodeById nodeId with
    | Some node ->
        match Browser.FormDomService.findParentForm node with
        | Some formNode -> submitForm state formNode
        | None -> ()
    | None -> ()

/// Reset a form: clear all FormValues for controls inside the form
let private resetForm (state: BrowserState) (formNode: Browser.MutableDom.DomNode) =
    let tab = getActiveTab state
    tab.FormValues <- Browser.FormStateService.resetFormValues tab.FormValues formNode
    markBridgeMutation state

// Wire up the forward ref for Enter-to-submit
do trySubmitParentFormRef <- trySubmitParentForm
do submitFormRef <- submitForm
do resetFormRef <- resetForm
do navigateRef <- navigate

/// Legacy managed layout click path, preserving the .NET/script fallback.
let private clickManagedContentAt (state: BrowserState) (x: float) (y: float) (activate: bool) : bool =
    let tab = getActiveTab state
    let scrollY = tab.ContentScrollY.Peek()
    match tab.LayoutRoot with
    | Some layoutRoot ->
        let contentY = y + scrollY
        match Browser.InteractiveService.hitTest x contentY layoutRoot 0.0 0.0 with
        | Some nodeId ->
            match Browser.InteractiveService.getNodeById nodeId with
            | Some targetNode ->
                let isDisabled = Browser.FormDomService.isDisabledNode targetNode
                let focusTarget =
                    if Browser.FormDomService.isFocusableNode targetNode && not isDisabled then Some targetNode else None
                dispatchFocusChangeToJs state focusTarget
                let isInput = Browser.FormDomService.isTextInputNode targetNode
                let isCheckbox = Browser.FormDomService.isCheckboxNode targetNode
                let isRadio = Browser.FormDomService.isRadioNode targetNode
                let isSelect = Browser.FormDomService.isSelectNode targetNode
                if isInput && not isDisabled then
                    Browser.SelectionService.clearSelection ()
                    Browser.SelectionService.setEditFocus targetNode.id
                    setInputCaretFromClick state targetNode.id x
                else
                    Browser.SelectionService.clearSelection ()
                    Browser.SelectionService.clearEditFocus ()
                if not activate then
                    state.ManagedPointerDownTarget <- ValueSome targetNode
                    true
                else
                // Disabled form controls: skip click dispatch and all default actions
                if isDisabled && (isInput || isCheckbox || isRadio || isSelect || Browser.FormDomService.isSubmitButtonNode targetNode) then
                    true
                else
                let defaultAllowed = defaultArg (dispatchClickToJs state targetNode x y) true
                // Handle checkbox toggle
                if defaultAllowed && isCheckbox then
                    let current = getCheckboxChecked state targetNode
                    setCheckboxValue state targetNode (not current)
                    dispatchInputEventToJs state targetNode.id
                    dispatchChangeEventToJs state targetNode.id
                // Handle radio toggle
                elif defaultAllowed && isRadio then
                    uncheckRadioGroup state targetNode
                    setCheckboxValue state targetNode true
                    dispatchInputEventToJs state targetNode.id
                    dispatchChangeEventToJs state targetNode.id
                // Handle select click: cycle through options
                elif defaultAllowed && isSelect then
                    let options = Browser.FormDomService.getSelectOptions targetNode
                    let currentValue =
                        match Map.tryFind targetNode.id tab.FormValues with
                        | Some v -> Some v
                        | None -> Browser.MutableDomService.getAttribute targetNode "value"
                    match Browser.InteractionService.nextSelectOption currentValue options with
                    | Some (nextValue, nextText) ->
                        setFormValue state targetNode.id nextText
                        Browser.MutableDomService.setAttribute targetNode "value" nextValue
                        dispatchInputEventToJs state targetNode.id
                        dispatchChangeEventToJs state targetNode.id
                    | None -> ()
                let href = findLinkHrefInNode targetNode
                if defaultAllowed && not isInput && not isCheckbox && not isRadio && not isSelect then
                    // Check for submit button
                    if Browser.FormDomService.isSubmitButtonNode targetNode then
                        match Browser.FormDomService.findParentForm targetNode with
                        | Some formNode -> submitForm state formNode
                        | None -> ()
                        true
                    else
                        // Label click forwarding: if inside <label for="id">, activate the target control
                        match Browser.FormDomService.findLabelForAttr targetNode with
                        | Some forId ->
                            match tab.DomRoot |> Option.bind (fun root -> Browser.MutableDomService.getElementById root forId) with
                            | Some targetControl when Browser.FormDomService.isFocusableNode targetControl && not (Browser.FormDomService.isDisabledNode targetControl) ->
                                dispatchFocusChangeToJs state (Some targetControl)
                                if Browser.FormDomService.isTextInputNode targetControl then
                                    Browser.SelectionService.setEditFocus targetControl.id
                                if Browser.FormDomService.isCheckboxNode targetControl then
                                    let current = getCheckboxChecked state targetControl
                                    setCheckboxValue state targetControl (not current)
                                    dispatchInputEventToJs state targetControl.id
                                    dispatchChangeEventToJs state targetControl.id
                                elif Browser.FormDomService.isRadioNode targetControl then
                                    uncheckRadioGroup state targetControl
                                    setCheckboxValue state targetControl true
                                    dispatchInputEventToJs state targetControl.id
                                    dispatchChangeEventToJs state targetControl.id
                            | _ -> ()
                        | None -> ()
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

/// Content-only coordinates in physical pixels (the control and headless convention).
let private clickContentAtAsync (state: BrowserState) (x: float) (y: float) =
    if (getActiveTab state).VmDocument.IsSome then vmClickContentAt state x y
    else System.Threading.Tasks.Task.FromResult(clickManagedContentAt state x y true)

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

// Wire up forward refs for navigation builtins (must be after goBack/goForward/reload definitions)
do goBackRef <- goBack
do goForwardRef <- goForward
do reloadRef <- reload
do navigateVmRef <- fun state tab mode url ->
    let target =
        match mode with
        | -1 ->
            NavigationHistory.goBack tab.History
            |> Option.map (fun history -> tab.History <- history; history.Current)
        | -2 ->
            NavigationHistory.goForward tab.History
            |> Option.map (fun history -> tab.History <- history; history.Current)
        | 3 -> if tab.History.Current = "" then None else Some tab.History.Current
        | _ ->
            let resolved =
                if Browser.UrlService.isAbsoluteUrl url || tab.History.Current = "" then url
                else Browser.UrlService.resolve tab.History.Current url
            tab.History <- NavigationHistory.push resolved tab.History
            Some resolved
    match target with
    | None -> ()
    | Some targetUrl ->
        if mode <> 4 then tab.VmRedirectsRemaining <- 5
        if isActiveTab state tab then
            state.Chrome.IsLoading.Value <- true
            state.Chrome.Url.Value <- targetUrl
            state.Chrome.UrlInput.Value <- targetUrl
            state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack tab.History
            state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward tab.History
        loadUrlIntoTab state tab targetUrl
        state.WakeDriver()

do submitVmRef <- fun state tab url contentType body ->
    tab.History <- NavigationHistory.push url tab.History
    tab.VmRedirectsRemaining <- 5
    if isActiveTab state tab then
        state.Chrome.IsLoading.Value <- true
        state.Chrome.Url.Value <- url
        state.Chrome.UrlInput.Value <- url
        state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack tab.History
        state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward tab.History
    let fetch (_token: System.Threading.CancellationToken) =
        System.Threading.Tasks.Task.FromResult(
            let _status, bytes, responseType =
                // The body is a binary string (one character per byte: Forms.multipart).
                Browser.NetworkService.fetchBytesWithBinaryBody url "POST" [ "Content-Type", contentType ]
                    (System.Text.Encoding.Latin1.GetBytes body)
            bytes, responseType, url)
    loadDocumentContentWithFetch state tab url "" (Some fetch)
    state.WakeDriver()

/// Switch active tab (saves current, restores new)
let private switchToTab (state: BrowserState) (newTabId: int) =
    if newTabId <> state.ActiveTabId && Map.containsKey newTabId state.Tabs then
        // Save current tab's bridge state
        let curTab = getActiveTab state
        if curTab.VmDocument.IsSome then
            if state.VmPointerDown then
                ignore (sendVmInput state curTab (Browser.VmWire.PointerUp(-1.0, -1.0)))
            ignore (sendVmInput state curTab Browser.VmWire.PointerLeave)
        state.VmPointerDown <- false
        state.ManagedPointerDownTarget <- ValueNone
        state.VmPointerInside <- false
        state.HoveredLink.Value <- ""
        if curTab.VmDocument.IsNone then curTab.BridgeState <- BrowserDomBridge.saveBridgeState()
        // Switch
        state.ActiveTabId <- newTabId
        let newTab = getActiveTab state
        match newTab.DomRoot with
        | Some root -> Browser.SelectionService.setDomRoot root
        | None -> Browser.Selection.domRoot <- None
        if newTab.VmDocument.IsNone then
            App.EngineVm.activateDotNetWorld()
            BrowserDomBridge.restoreBridgeState newTab.BridgeState
        // Update chrome
        let url = newTab.History.Current
        state.Chrome.Url.Value <- url
        state.Chrome.UrlInput.Value <- url
        state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack newTab.History
        state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward newTab.History
        state.Chrome.ActiveTabId.Value <- newTabId
        state.Chrome.Tabs.Value <- buildChromeTabList state
        if newTab.VmDocument.IsSome then showVmDiagnostics state newTab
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
    loadDocumentContent state "" defaultHtml

/// Close a tab
let private closeTab (state: BrowserState) (tabId: int) =
    if Map.count state.Tabs > 1 then
        match Map.tryFind tabId state.Tabs with
        | Some tab when state.ActiveTabId = tabId ->
            BrowserDomBridge.releaseCurrentManagedResponseBuffers()
            BrowserDomBridge.disposeBridgeState tab.BridgeState
            closeVmTab tab
        | Some tab ->
            BrowserDomBridge.disposeBridgeState tab.BridgeState
            closeVmTab tab
        | None -> ()
        state.Tabs <- Map.remove tabId state.Tabs
        state.VmPointerDown <- false
        state.ManagedPointerDownTarget <- ValueNone
        state.VmPointerInside <- false
        state.HoveredLink.Value <- ""
        if state.ActiveTabId = tabId then
            // Switch to an adjacent tab
            let remaining = state.Tabs |> Map.toList |> List.map fst
            let nextId = remaining |> List.head
            state.ActiveTabId <- nextId
            let newTab = getActiveTab state
            if newTab.VmDocument.IsNone then BrowserDomBridge.restoreBridgeState newTab.BridgeState
            let url = newTab.History.Current
            state.Chrome.Url.Value <- url
            state.Chrome.UrlInput.Value <- url
            state.Chrome.CanGoBack.Value <- NavigationHistory.canGoBack newTab.History
            state.Chrome.CanGoForward.Value <- NavigationHistory.canGoForward newTab.History
        state.Chrome.ActiveTabId.Value <- state.ActiveTabId
        state.Chrome.Tabs.Value <- buildChromeTabList state
        (getActiveTab state).ContentDirty <- true

/// Open settings panel
let private openSettings (state: BrowserState) () =
    match state.Settings with
    | Some settings -> Focus.blur (); settings.IsOpen.Value <- true
    | None -> ()

/// Create ChromeCallbacks wired to navigation functions
let private makeChromeCallbacks (state: BrowserState) : ChromeCallbacks = {
    OnNavigate = navigate state
    OnBack = goBack state
    OnForward = goForward state
    OnReload = reload state
    OnNewTab = newTab state
    OnCloseTab = closeTab state
    OnSelectTab = fun id -> switchToTab state id
    OnToggleBookmark = toggleBookmark state
    OnOpenSettings = openSettings state
}

// =============================================================================
// Main render loop
// =============================================================================

let private sw = System.Diagnostics.Stopwatch()
let mutable private frameCount = 0
let mutable private lastFrameLog = 0L

/// Save a setting preference and persist
let private saveSetting (state: BrowserState) (key: string) (value: string) =
    match state.Storage with
    | Some engine ->
        engine.Preferences <- Storage.WebStorage.setPref engine.Preferences key value
        Storage.StorageEngine.setPreferences engine engine.Preferences
    | None -> ()

/// Apply proxy settings from settings state to HttpFetch
let private applyProxySettings (state: BrowserState) =
    match state.Settings with
    | Some settings ->
        if settings.ProxyEnabled.Value then
            let ptype = settings.ProxyType.Value
            let host = settings.ProxyHost.Value
            let port = match System.Int32.TryParse(settings.ProxyPort.Value) with true, p -> p | _ -> 8080
            if host <> "" then
                Browser.NetworkService.setProxyConfig (Some (ptype, host, port))
            else
                Browser.NetworkService.setProxyConfig None
        else
            Browser.NetworkService.setProxyConfig None
        Browser.NetworkService.resetHttpClient()
    | None -> ()

let private menuPanel width onDismiss items =
    fixedWidth width (
        roundedBackground 4.0 SettingsColors.border (
            padding 1.0 (
                roundedBackground 3.0 SettingsColors.panelBg (
                    padXY 0.0 3.0 (
                        columnA MStart CStretch 0.0 [
                            for item in items ->
                                match item with
                                | MenuSeparator -> padXY 6.0 3.0 (hrule 1.0 SettingsColors.border)
                                | MenuAction(label, shortcut, action) ->
                                    let fg = if action.IsSome then SettingsColors.text else SettingsColors.textDim
                                    let row =
                                        padXY 10.0 4.0 (
                                            rowA MStart CCenter 8.0 [
                                                text 12.0 fg label
                                                expanded 1 (Element())
                                                if shortcut <> "" then text 11.0 SettingsColors.textDim shortcut
                                            ])
                                    match action with
                                    | Some invoke ->
                                        let hovered = ref false
                                        hoverable (fun h -> hovered.Value <- h)
                                            (clickable (fun () -> onDismiss (); invoke ())
                                                (backgroundf (fun () ->
                                                    if hovered.Value then SettingsColors.buttonHover else SettingsColors.panelBg) row))
                                    | None -> pointerRegion (fun _ _ _ -> ()) row
                        ])))))

/// Render the settings panel overlay.
let private renderSettingsPanel (state: BrowserState) (settings: SettingsState) (popups: AnchoredOverlays) : Element =
    let close () = settings.IsOpen.Value <- false
    let closeButton = clickable close (padXY 8.0 6.0 (text 14.0 SettingsColors.textDim "\u2715"))
    let sectionHeader label = padXY 0.0 4.0 (text 13.0 SettingsColors.accent label)

    let settingsCheckbox label (value: Signal<bool>) onToggle =
        let check =
            dyn (fun () -> value.Value) (fun () ->
                if value.Peek() then text 14.0 SettingsColors.checkboxOn "\u2611"
                else text 14.0 SettingsColors.checkboxOff "\u2610")
        clickable (fun () -> value.Value <- not (value.Peek()); onToggle (value.Peek()))
            (padXY 0.0 4.0 (rowA MStart CCenter 6.0 [ check; text 12.0 SettingsColors.textDim label ]))

    let selectButton (options: (string * string) list) (currentValue: Signal<string>) onSelect =
        let hovered = ref false
        let currentLabel () =
            options |> List.tryFind (fun (_, value) -> value = currentValue.Value)
            |> Option.map fst |> Option.defaultValue "Custom"
        let anchor =
            hoverable (fun h -> hovered.Value <- h)
                (roundedBackgroundf 3.0 (fun () -> if hovered.Value then SettingsColors.buttonHover else SettingsColors.buttonBg)
                    (padXY 10.0 6.0 (rowA MStart CCenter 4.0 [
                        textf 12.0 SettingsColors.text false currentLabel
                        text 10.0 SettingsColors.textDim "\u25BC"
                    ])))
        let dismiss () = popups.Dismiss anchor
        anchor.OnPointer <- Some(fun kind _ _ ->
            if kind = Down then
                let items =
                    options |> List.map (fun (label, value) ->
                        MenuAction(label, "", Some(fun () -> currentValue.Value <- value; onSelect value)))
                popups.Post anchor (menuPanel 200.0 dismiss items) (fun size _ -> struct (0.0, size.H)) ignore)
        onCleanup dismiss
        anchor

    let proxyInput value placeholder key width =
        let field =
            TextField(value, placeholder,
                      { FontSize = 12.0; Text = SettingsColors.text; Placeholder = SettingsColors.textDim
                        Selection = ChromeColors.urlSelection; Caret = SettingsColors.text })
        field.OnSubmit <- fun value ->
            saveSetting state key value
            applyProxySettings state
        onCleanup field.Blur
        fixedWidth width (
            roundedBackground 3.0 SettingsColors.border (
                padding 1.0 (
                    roundedBackground 2.0 SettingsColors.panelBg (
                        padXY 6.0 3.0 field.Element))))

    let backdrop = clickable close (fill (Color.rgba 0uy 0uy 0uy 128uy))
    backdrop.OnScroll <- Some ignore

    let header =
        background SettingsColors.headerBg (
            padXY 16.0 8.0 (
                rowA MStart CCenter 0.0 [
                    text 15.0 SettingsColors.text "Settings"
                    expanded 1 (Element())
                    closeButton
                ]))

    let proxyDetails =
        show (fun () -> settings.ProxyEnabled.Value) (fun () ->
            padXY 0.0 4.0 (column [
                selectButton
                    [("HTTP", "http"); ("SOCKS5", "socks5")]
                    settings.ProxyType
                    (fun value ->
                        saveSetting state "proxy.type" value
                        applyProxySettings state)
                padXY 0.0 4.0 (
                    rowA MStart CCenter 8.0 [
                        text 12.0 SettingsColors.textDim "Host:"
                        proxyInput settings.ProxyHost "hostname" "proxy.host" 180.0
                        text 12.0 SettingsColors.textDim "Port:"
                        proxyInput settings.ProxyPort "8080" "proxy.port" 60.0
                    ])
            ]))

    let adblockStats =
        let font = Font.regular ()
        canvas 280.0 22.0 (fun x y _ _ ->
            let label =
                match state.Adblock with
                | Some ab -> sprintf "Checked: %d requests, Blocked: %d" ab.RequestsChecked ab.RequestsBlocked
                | None -> "Not loaded"
            [ DrawGlyphs(vec2 x (y + 4.0 + Text.ascender font 11.0), Text.layout font 11.0 label, Solid SettingsColors.textDim) ])

    let body =
        padXY 16.0 12.0 (column [
            sectionHeader "Search Engine"
            selectButton searchEnginePresets settings.SearchEngine (fun value ->
                state.Chrome.SearchEngine.Value <- value
                saveSetting state "search.engine" value)

            fixedHeight 16.0 (Element())

            sectionHeader "Proxy"
            settingsCheckbox "Enable proxy" settings.ProxyEnabled (fun enabled ->
                saveSetting state "proxy.enabled" (if enabled then "true" else "false")
                applyProxySettings state)
            proxyDetails

            fixedHeight 16.0 (Element())

            sectionHeader "Ad Blocking"
            settingsCheckbox "Enable ad blocker" settings.AdblockEnabled (fun enabled ->
                saveSetting state "adblock.enabled" (if enabled then "true" else "false")
                match state.Adblock with
                | Some _ -> ()
                | None ->
                    if enabled then
                        let thread = Threading.Thread(fun () ->
                            try
                                let ab = Browser.AdblockService.loadDefault()
                                state.Adblock <- Some ab
                                state.WakeDriver()
                            with _ -> ())
                        thread.IsBackground <- true
                        thread.Start())
            adblockStats
        ])

    let panel =
        center (
            fixedWidth 400.0 (
                pointerRegion (fun _ _ _ -> ()) (
                    roundedBackground 6.0 SettingsColors.panelBg (
                        columnA MStart CStretch 0.0 [ header; hrule 1.0 SettingsColors.border; body ]))))

    stack [ backdrop; panel ]

let private rootScrollbarGeometry (state: BrowserState) (tab: TabState) =
    match state.ContentViewport with
    | Some b when tab.VmDocument.IsSome && b.Height > 0.0 && tab.ContentHeight * state.ZoomLevel > b.Height ->
        let contentHeight = tab.ContentHeight * state.ZoomLevel
        let thumbHeight = min b.Height (max 20.0 (b.Height * b.Height / contentHeight))
        let maxScroll = contentHeight - b.Height
        let thumbY = b.Y + (b.Height - thumbHeight) * max 0.0 (min 1.0 (tab.ContentScrollY.Peek() / maxScroll))
        Some (b, thumbY, thumbHeight, maxScroll)
    | _ -> None

let private closeContextMenu (state: BrowserState) =
    state.ContextMenu.Value <- None

let private renderPage (state: BrowserState) x y w h =
    if w <= 0.0 || h <= 0.0 then [] else
    let tab = getActiveTab state
    let zoom = state.ZoomLevel
    let vm = tab.VmDocument.IsSome
    let sx = max 0.0 (min (max 0.0 (tab.ContentWidth * zoom - w)) (tab.ContentScrollX.Peek()))
    let sy = max 0.0 (min (max 0.0 (tab.ContentHeight * zoom - h)) (tab.ContentScrollY.Peek()))
    let transform = Matrix3x2.scale zoom zoom |> fun scale -> Matrix3x2.multiply scale (Matrix3x2.translate (x - sx) (y - sy))
    let clip = [ MoveTo(vec2 x y); LineTo(vec2 (x + w) y); LineTo(vec2 (x + w) (y + h))
                 LineTo(vec2 x (y + h)); PathSeg.Close ]
    let page = Cmd.Clip(clip, NonZero, [ Group(transform, 1.0, tab.ContentCmds) ])
    if vm then
        let scrollbar =
            match rootScrollbarGeometry state tab with
            | Some (b, thumbY, thumbHeight, _) ->
                let width = Browser.Style.ClassicScrollbarWidth
                let trackX = b.X + b.Width - width
                let thumbColor, trackColor = tab.VmScrollbarColor |> Option.defaultValue (Color.rgb 180uy 180uy 180uy, Color.rgb 240uy 240uy 240uy)
                [ FillRect(rect trackX b.Y width b.Height, trackColor)
                  FillRect(rect (trackX + 2.0) (thumbY + 2.0) (width - 4.0) (max 0.0 (thumbHeight - 4.0)), thumbColor) ]
            | None -> []
        FillRect(rect x y w h, tab.VmBackground) :: page :: scrollbar
    else
    // The managed page paints the canvas too: the root's background, or the body's when the
    // root has none (TodoMVC's grey page was white outside the body box), and its image layer.
    let canvas =
        let bg = tab.LayoutRoot |> Option.bind findCanvasBackground |> Option.defaultValue Color.white
        FillRect(rect x y w h, bg)
        :: (match canvasBackgroundImageOps tab.LayoutRoot w h with
            | [] -> []
            | ops -> [ Cmd.Clip(clip, NonZero, [ Group(Matrix3x2.translate x y, 1.0, ops) ]) ])
    if tab.ContentHeight * zoom > h then
        let thumbHeight = min h (max 20.0 (h * h / (tab.ContentHeight * zoom)))
        let trackX = x + w - 8.0
        let thumbY = y + (h - thumbHeight) * sy / (tab.ContentHeight * zoom - h)
        canvas @
        [ page
          FillRoundedRect(rect trackX y 8.0 h, 4.0<px>, Color.rgba 0uy 0uy 0uy 20uy)
          FillRoundedRect(rect trackX thumbY 8.0 thumbHeight, 4.0<px>, Color.rgba 0uy 0uy 0uy 80uy) ]
    else canvas @ [ page ]

let private makeFrame (state: BrowserState) =
    createRoot (fun _ ->
        let pdf = refSignal None
        // Loading can be set by background work. Only the renderer publishes to the Wisp tree.
        let status = signal (false, "")
        let pageArea =
            expanded 1 (
                dyn (fun () -> pdf.Value) (fun () ->
                    match pdf.Peek() with
                    | Some (viewer, filename) -> PdfViewer.viewWithState viewer filename
                    | None -> canvasFill (renderPage state)))
        let chromeSlot = Element()
        chromeSlot.LayoutFn <- fun e c -> e.Size <- BoxConstraints.constrain c { W = c.MaxW; H = Chrome.currentHeight () }
        chromeSlot.PaintFn <- fun e _ _ -> fst (Chrome.render state.Chrome (fun () -> state.Callbacks) e.Size.W)
        let devToolsPanel =
            match state.DevTools with
            | Some dt -> show (fun () -> dt.IsOpen.Value) (fun () -> renderDevToolsPanel dt)
            | None -> Element()
        let statusBar =
            dyn (fun () -> status.Value) (fun () ->
                let loading, link = status.Peek()
                if not loading && link = "" then Element()
                else
                    let color, label =
                        if loading then Color.rgb 80uy 80uy 160uy, "Loading..."
                        else Color.rgb 80uy 80uy 80uy, link
                    background (Color.rgb 240uy 240uy 240uy) (padXY 8.0 3.0 (text 12.0 color label)))
        let root =
            anchoredOverlayHost (fun popups ->
                let contextMenu =
                    dyn (fun () -> state.ContextMenu.Value) (fun () ->
                        match state.ContextMenu.Peek() with
                        | None -> Element()
                        | Some ctx ->
                            let dismiss () = closeContextMenu state
                            let backdrop = clickable dismiss (canvasFill (fun _ _ _ _ -> []))
                            backdrop.OnScroll <- Some ignore
                            let menu = pointerRegion (fun _ _ _ -> ()) (menuPanel 220.0 dismiss ctx.Items)
                            let overlay = stack [ backdrop; menu ]
                            let layout = overlay.LayoutFn
                            overlay.LayoutFn <- fun e c ->
                                layout e c
                                menu.X <- max 0.0 (min ctx.X (e.Size.W - menu.Size.W))
                                menu.Y <- max 0.0 (min ctx.Y (e.Size.H - menu.Size.H))
                            overlay)
                let settingsPanel =
                    match state.Settings with
                    | Some settings ->
                        show (fun () -> settings.IsOpen.Value) (fun () -> renderSettingsPanel state settings popups)
                    | None -> Element()
                stack [
                    columnA MStart CStretch 0.0 [ chromeSlot; pageArea; devToolsPanel; statusBar ]
                    contextMenu
                    settingsPanel
                ])
        { Root = root; ChromeSlot = chromeSlot; PageArea = pageArea; Status = status; Pdf = pdf })

let private render (state: BrowserState) (width: int) (height: int) : Cmd list =
    sw.Restart()
    let tab = getActiveTab state
    let chromeH = int (Chrome.currentHeight ())
    let contentHeight = if tab.VmDocument.IsSome then vmViewportHeight state else height - chromeH
    if tab.VmDocument.IsSome then
        let view = width, contentHeight, state.ZoomLevel, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
        if tab.VmView <> Some view then tab.ContentDirty <- true

    if tab.HasFixedBackgrounds && not tab.ContentDirty then
        let curScrollX = tab.ContentScrollX.Peek()
        let curScrollY = tab.ContentScrollY.Peek()
        if curScrollX <> tab.LastFixedBackgroundScrollX || curScrollY <> tab.LastFixedBackgroundScrollY then
            tab.ContentRepaintDirty <- true

    // Re-render content if dirty
    let wasDirty = tab.ContentDirty || tab.ContentRepaintDirty
    if tab.ContentDirty then
        updateContent state width contentHeight
    elif tab.ContentRepaintDirty then
        paintExistingLayout state contentHeight
    if wasDirty && tab.VmDocument.IsSome then
        state.Chrome.Tabs.Value <- buildChromeTabList state

    // Repaint sticky elements when the viewport scroll changes.
    if tab.HasStickyElements && not tab.ContentDirty then
        let curScroll = tab.ContentScrollY.Peek()
        if curScroll <> tab.LastStickyScrollY then
            tab.LastStickyScrollY <- curScroll
            match tab.LayoutRoot with
            | Some layoutBox ->
                updatePaintInputs state tab (height - chromeH)
                let ops = Browser.RenderService.paint layoutBox
                tab.ContentCmds <- Browser.RenderService.translate ops
                tab.LastFixedBackgroundScrollX <- tab.ContentScrollX.Peek()
                tab.LastFixedBackgroundScrollY <- tab.ContentScrollY.Peek()
            | None -> ()

    let frame =
        match state.Frame with
        | Some frame -> frame
        | None ->
            let frame = makeFrame state
            state.Frame <- Some frame
            frame
    match frame.Pdf.Peek(), tab.PdfViewer with
    | Some (current, _), Some viewer when Object.ReferenceEquals(current, viewer) -> ()
    | None, None -> ()
    | previous, viewer ->
        if previous.IsSome then
            state.ShellPointer.Cancel()
            match Focus.binding with Some(TextBinding _) -> Focus.blur () | _ -> ()
        frame.Pdf.Value <- viewer |> Option.map (fun pdf -> pdf, defaultArg tab.PdfFilename "PDF")
    frame.Status.Value <- state.Chrome.IsLoading.Peek(), state.HoveredLink.Peek()
    if frame.ChromeSlot.Size.H <> float chromeH then markNeedsLayout frame.ChromeSlot
    frame.Root.Layout(BoxConstraints.tightWH (float width) (float height))
    flushLayout ()
    let previousViewportHeight = vmViewportHeight state
    let area = frame.PageArea
    state.ContentViewport <- Some { X = area.X; Y = area.Y; Width = area.Size.W; Height = area.Size.H }
    if tab.VmDocument.IsSome && vmViewportHeight state <> previousViewportHeight then
        tab.ContentDirty <- true
        state.WakeDriver()
    let result = Clear Color.white :: frame.Root.Paint(0.0, 0.0)
    traceCmdStats "browser-frame" result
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
// Context menu
// =============================================================================

let private openContextMenu (state: BrowserState) x y linkHref =
    let tab = getActiveTab state
    let action label shortcut callback = MenuAction(label, shortcut, Some callback)
    let items = [
        match linkHref with
        | Some href ->
            yield action "Open Link in New Tab" "" (fun () ->
                state.Callbacks.OnNewTab()
                navigate state href)
            yield MenuSeparator
        | None -> ()
        yield MenuAction("Back", "Alt+\u2190",
                         if NavigationHistory.canGoBack tab.History then Some state.Callbacks.OnBack else None)
        yield MenuAction("Forward", "Alt+\u2192",
                         if NavigationHistory.canGoForward tab.History then Some state.Callbacks.OnForward else None)
        yield action "Reload" "F5" state.Callbacks.OnReload
        yield MenuSeparator
        yield action "View Page Source" "" (fun () ->
            let escaped = tab.CurrentHtml.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            let sourceHtml = sprintf "<html><body><pre style='white-space:pre-wrap;font-family:monospace;font-size:12px'>%s</pre></body></html>" escaped
            loadDocumentContent state "" sourceHtml)
        yield action "Inspect" "F12" (fun () ->
            state.DevTools |> Option.iter (fun dt -> dt.IsOpen.Value <- true))
    ]
    state.ContextMenu.Value <- Some { Items = items; X = x; Y = y }

// =============================================================================
// Input handling
// =============================================================================

let private handleInput (state: BrowserState) (window: IWindow) (ev: InputEvent) =
    let tab = getActiveTab state
    let chromeH = match state.ContentViewport with Some b -> b.Y | None -> Chrome.currentHeight ()
    let settingsOpen () = state.Settings |> Option.exists (fun settings -> settings.IsOpen.Peek())
    let modalOpen () = state.ContextMenu.Peek().IsSome || settingsOpen ()
    let inContent x y =
        match state.ContentViewport with
        | Some b -> x >= b.X && x < b.X + b.Width && y >= b.Y && y < b.Y + b.Height
        | None -> y >= chromeH
    let secondaryButton = if waylandBackend then 1 else 2
    let hasPdf = tab.PdfViewer.IsSome

    let scrollBy (delta: float) =
        let viewportH = float (vmViewportHeight state)
        let maxOffset = max 0.0 (tab.ContentHeight * state.ZoomLevel - viewportH)
        let nextOffset = tab.ContentScrollY.Peek() + delta
        tab.ContentScrollY.Value <- max 0.0 (min maxOffset nextOffset)

    match ev with
    | Resize(w, h) ->
        state.Width <- w
        state.Height <- h
        tab.ContentDirty <- true
        window.RequestRedraw()

    | MouseButton(0, true, x, y) when
        not (modalOpen ()) &&
        (match rootScrollbarGeometry state tab with
         | Some (b, _, _, _) -> x >= b.X + b.Width - Browser.Style.ClassicScrollbarWidth && x < b.X + b.Width && y >= b.Y && y < b.Y + b.Height
         | None -> false) ->
        match rootScrollbarGeometry state tab with
        | Some (b, thumbY, thumbHeight, maxScroll) ->
            let grab = if y >= thumbY && y < thumbY + thumbHeight then y - thumbY else thumbHeight / 2.0
            state.RootScrollDrag <- Some grab
            let travel = b.Height - thumbHeight
            if travel > 0.0 then
                tab.ContentScrollY.Value <- maxScroll * max 0.0 (min 1.0 ((y - b.Y - grab) / travel))
            window.RequestRedraw()
        | None -> ()

    | MouseButton(0, false, _, _) when state.RootScrollDrag.IsSome ->
        state.RootScrollDrag <- None
        window.RequestRedraw()

    | MouseMove(x, y) when state.RootScrollDrag.IsSome ->
        state.LastMouse <- (x, y)
        match rootScrollbarGeometry state tab, state.RootScrollDrag with
        | Some (b, _, thumbHeight, maxScroll), Some grab when b.Height > thumbHeight ->
            tab.ContentScrollY.Value <- maxScroll * max 0.0 (min 1.0 ((y - b.Y - grab) / (b.Height - thumbHeight)))
        | _ -> ()
        window.RequestRedraw()

    | MouseButton(0, true, x, y) ->
        state.LastMouse <- (x, y)
        state.ManagedPointerDownTarget <- ValueNone
        let menuWasOpen = state.ContextMenu.Peek().IsSome
        Focus.blur ()
        let uiHandled =
            match state.Frame with
            | Some frame when state.ShellPointer.Down(frame.Root, x, y) -> true
            | _ when menuWasOpen -> closeContextMenu state; true
            | _ when settingsOpen () -> true
            | _ -> Chrome.pointerDown state.Chrome x y
        if inContent x y && not hasPdf then
            let currentTab = getActiveTab state
            if uiHandled then
                if currentTab.VmDocument.IsSome then
                    ignore (sendVmInput state currentTab Browser.VmWire.Blur)
                    state.VmPointerDown <- false
                    state.VmPointerInside <- false
            else
                match currentTab.VmDocument with
                | Some _ ->
                    Chrome.blur state.Chrome
                    let px, py = vmContentPoint state x y
                    state.VmPointerDown <- true
                    state.VmPointerInside <- true
                    ignore (sendVmInput state currentTab (Browser.VmWire.PointerDown(px, py)))
                | None ->
                    ignore (clickManagedContentAt state x (y - chromeH) false)
        else
            let currentTab = getActiveTab state
            if currentTab.VmDocument.IsSome then
                ignore (sendVmInput state currentTab Browser.VmWire.Blur)
                state.VmPointerDown <- false
                state.VmPointerInside <- false
            else
                Browser.SelectionService.clearSelection()
                Browser.SelectionService.clearEditFocus()
                dispatchFocusChangeToJs state None
        window.RequestRedraw()

    // Right-click — context menu
    | MouseButton(button, true, x, y) when button = secondaryButton && not (settingsOpen ()) ->
        state.LastMouse <- (x, y)
        if inContent x y && not hasPdf then
            match tab.VmDocument with
            | Some _ ->
                let px, py = vmContentPoint state x y
                sendVmInputWith state tab (Browser.VmWire.LinkAt(px, py)) (fun result ->
                    if isActiveTab state tab && state.LastMouse = (x, y) then
                        let link = if result.HoveredLink = "" then None else Some result.HoveredLink
                        openContextMenu state x y link
                        window.RequestRedraw()) |> ignore
            | None ->
                let contentY = y - chromeH + tab.ContentScrollY.Peek()
                let linkHref =
                    match tab.LayoutRoot with
                    | Some layoutRoot ->
                        match Browser.InteractiveService.hitTest x contentY layoutRoot 0.0 0.0 with
                        | Some nodeId -> findLinkHref nodeId
                        | None -> None
                    | None -> None
                openContextMenu state x y linkHref
        else
            // Context menu in chrome area — just basic nav
            openContextMenu state x y None
        window.RequestRedraw()

    | MouseButton(0, false, x, y) ->
        state.LastMouse <- (x, y)
        state.ShellPointer.Up(x, y)
        Chrome.pointerUp state.Chrome x y
        if state.VmPointerDown then
            state.VmPointerDown <- false
            if tab.VmDocument.IsSome then
                let px, py = vmContentPoint state x y
                ignore (sendVmInput state tab (Browser.VmWire.PointerUp(px, py)))
                if not (inContent x y) then
                    state.VmPointerInside <- false
                    ignore (sendVmInput state tab Browser.VmWire.PointerLeave)
        let pressed = state.ManagedPointerDownTarget
        state.ManagedPointerDownTarget <- ValueNone
        match pressed, tab.LayoutRoot with
        | ValueSome target, Some layoutRoot when tab.VmDocument.IsNone && inContent x y && not hasPdf ->
            let contentY = y - chromeH + tab.ContentScrollY.Peek()
            match Browser.InteractiveService.hitTest x contentY layoutRoot 0.0 0.0
                  |> Option.bind Browser.InteractiveService.getNodeById with
            | Some released when Object.ReferenceEquals(target, released) ->
                ignore (clickManagedContentAt state x (y - chromeH) true)
            | _ -> ()
        | _ -> ()
        window.RequestRedraw()

    | MouseMove(x, y) ->
        state.LastMouse <- (x, y)
        match state.Frame with
        | Some frame -> state.ShellPointer.Move(frame.Root, x, y)
        | None -> ()
        if not (modalOpen ()) then Chrome.pointerMove state.Chrome x y
        else Chrome.pointerMove state.Chrome -1.0 -1.0
        if tab.VmDocument.IsSome then
            if inContent x y && not hasPdf && not (modalOpen ()) then
                let px, py = vmContentPoint state x y
                state.VmPointerInside <- true
                ignore (sendVmInput state tab (Browser.VmWire.PointerMove(px, py)))
            elif state.VmPointerDown then
                let px, py = vmContentPoint state x y
                ignore (sendVmInput state tab (Browser.VmWire.PointerMove(px, py)))
                state.VmPointerInside <- false
            elif state.VmPointerInside then
                state.VmPointerInside <- false
                ignore (sendVmInput state tab Browser.VmWire.PointerLeave)
        elif inContent x y && not hasPdf && not (modalOpen ()) then
            let scrollY = tab.ContentScrollY.Peek()
            match tab.LayoutRoot, tab.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let contentX = x
                let contentY = y - chromeH + scrollY
                let prevStyles = snapshotTransitionStyles tab.LayoutBoxMap
                let changed = Browser.InteractiveService.updateHoverState contentX contentY layoutRoot domRoot
                if changed then
                    tab.ContentDirty <- true
                    if not prevStyles.IsEmpty then
                        tab.PendingTransitionSnapshot <- Some prevStyles
                match Browser.InteractiveService.hitTest contentX contentY layoutRoot 0.0 0.0 with
                | Some nodeId ->
                    match findLinkHref nodeId with
                    | Some href -> state.HoveredLink.Value <- href
                    | None -> state.HoveredLink.Value <- ""
                | None -> state.HoveredLink.Value <- ""
            | _ -> state.HoveredLink.Value <- ""
        elif not hasPdf then
            match tab.LayoutRoot, tab.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let prevStyles = snapshotTransitionStyles tab.LayoutBoxMap
                let changed = Browser.InteractiveService.updateHoverState -1.0 -1.0 layoutRoot domRoot
                if changed then
                    tab.ContentDirty <- true
                    if not prevStyles.IsEmpty then
                        tab.PendingTransitionSnapshot <- Some prevStyles
            | _ -> ()
            state.HoveredLink.Value <- ""
        window.RequestRedraw()

    | MouseLeave ->
        state.ManagedPointerDownTarget <- ValueNone
        state.ShellPointer.Leave()
        Chrome.pointerMove state.Chrome -1.0 -1.0
        state.HoveredLink.Value <- ""
        if tab.VmDocument.IsSome then
            state.VmPointerInside <- false
            ignore (sendVmInput state tab Browser.VmWire.PointerLeave)
            window.RequestRedraw()
        elif not hasPdf then
            let prevStyles = snapshotTransitionStyles tab.LayoutBoxMap
            match tab.LayoutRoot, tab.DomRoot with
            | Some layoutRoot, Some domRoot ->
                let changed = Browser.InteractiveService.updateHoverState -1.0 -1.0 layoutRoot domRoot
                if changed then
                    tab.ContentDirty <- true
                    if not prevStyles.IsEmpty then
                        tab.PendingTransitionSnapshot <- Some prevStyles
                    window.RequestRedraw()
            | _ -> ()

    | MouseScroll(_dx, dy) ->
        let (mx, my) = state.LastMouse
        let scrollContent () =
            if tab.VmDocument.IsSome && inContent mx my then
                let px, py = vmContentPoint state mx my
                let pending =
                    sendVmInputWith state tab (Browser.VmWire.Wheel(px, py, dy * 60.0 / state.ZoomLevel)) (fun result ->
                        if not result.Handled then
                            scrollBy (dy * 60.0)
                        window.RequestRedraw())
                state.LastVmInput <- Some (pending :> System.Threading.Tasks.Task)
            elif not hasPdf then scrollBy (dy * 60.0)
        let scrolled =
            match state.Frame with
            | Some frame ->
                match scrollHitTest frame.Root mx my with
                | Some element ->
                    element.OnScroll |> Option.iter (fun scroll -> scroll (-dy * 60.0))
                    true
                | None -> false
            | None -> false
        if not scrolled && not (modalOpen ()) then scrollContent ()
        window.RequestRedraw()

    | Close ->
        window.Close()

    | KeyDown(keycode, keysym) ->
        // Track modifier state
        match keycode with
        | 50 | 62 -> state.ShiftDown <- true
        | 37 | 105 -> state.CtrlDown <- true
        | 64 | 108 -> state.AltDown <- true
        | _ -> ()

        // ── Global shortcuts (always active, before widget dispatch) ──
        let mutable globalHandled = false

        if keycode = 9 then
            if state.ContextMenu.Peek().IsSome then
                closeContextMenu state
                globalHandled <- true
            elif settingsOpen () && Focus.binding.IsNone then
                state.Settings |> Option.iter (fun settings -> settings.IsOpen.Value <- false)
                globalHandled <- true

        // Ctrl+L — focus URL bar
        if state.CtrlDown && keycode = 46 (* l *) then
            state.Settings |> Option.iter (fun settings -> settings.IsOpen.Value <- false)
            if tab.VmDocument.IsSome then
                ignore (sendVmInput state tab Browser.VmWire.Blur)
                state.VmPointerDown <- false
                state.ManagedPointerDownTarget <- ValueNone
                state.VmPointerInside <- false
            Chrome.focusUrlBar state.Chrome
            globalHandled <- true
        // Ctrl+T — new tab
        if state.CtrlDown && keycode = 28 (* t *) then
            state.Callbacks.OnNewTab()
            globalHandled <- true
        // Ctrl+W — close tab
        if state.CtrlDown && keycode = 25 (* w *) then
            state.Callbacks.OnCloseTab state.ActiveTabId
            globalHandled <- true
        // Ctrl+D — toggle bookmark
        if state.CtrlDown && keycode = 40 (* d *) then
            state.Callbacks.OnToggleBookmark()
            globalHandled <- true
        // Ctrl+, — open settings
        if state.CtrlDown && keycode = 59 (* comma *) then
            state.Callbacks.OnOpenSettings()
            globalHandled <- true
        // Ctrl+R — reload
        if state.CtrlDown && keycode = 27 (* r *) then
            state.Callbacks.OnReload()
            globalHandled <- true
        // F5 — reload
        if keycode = 71 (* F5 *) then
            state.Callbacks.OnReload()
            globalHandled <- true
        // F12 — toggle devtools
        if keycode = 96 (* F12 *) then
            match state.DevTools with
            | Some dt -> dt.IsOpen.Value <- not (dt.IsOpen.Peek())
            | None -> ()
            globalHandled <- true
        // Ctrl+Shift+I — toggle devtools
        if state.CtrlDown && state.ShiftDown && keycode = 31 (* i *) then
            match state.DevTools with
            | Some dt -> dt.IsOpen.Value <- not (dt.IsOpen.Peek())
            | None -> ()
            globalHandled <- true
        // Alt+Left — back
        if state.AltDown && keycode = 113 (* Left *) then
            state.Callbacks.OnBack()
            globalHandled <- true
        // Alt+Right — forward
        if state.AltDown && keycode = 114 (* Right *) then
            state.Callbacks.OnForward()
            globalHandled <- true

        if globalHandled then
            window.RequestRedraw()
        else

        let widgetHandled =
            if App.KeyMap.isModifier keycode then false
            else
                match Focus.binding with
                | Some(RawBinding sink) -> sink.KeyDown(keycode, keysym, state.ShiftDown, state.CtrlDown, state.AltDown)
                | Some(TextBinding(value, onKey)) when not state.CtrlDown ->
                    match App.KeyMap.translate keycode state.ShiftDown with
                    | Some key when onKey key state.ShiftDown -> true
                    | Some "Escape" -> Focus.blur (); true
                    | Some "Backspace" ->
                        let text = value.Peek()
                        if text.Length > 0 then value.Value <- text.Substring(0, text.Length - 1)
                        true
                    | Some text when text.Length = 1 -> value.Value <- value.Peek() + text; true
                    | _ -> false
                | _ -> false

        if widgetHandled || Focus.binding.IsSome || modalOpen () then
            window.RequestRedraw()
        elif hasPdf then
            tab.PdfViewer |> Option.iter (fun viewer -> PdfViewer.keyHandler viewer keycode state.ShiftDown state.CtrlDown state.AltDown)
            window.RequestRedraw()
        elif tab.VmDocument.IsSome && not (state.CtrlDown && (keycode = 21 || keycode = 20 || keycode = 19)) then
            let ctrl, shift = state.CtrlDown, state.ShiftDown
            let fallback handled =
                if not handled && not ctrl && isActiveTab state tab then
                    let viewportH = float state.Height - chromeH
                    match keycode with
                    | 111 -> scrollBy -40.0
                    | 116 -> scrollBy 40.0
                    | 112 -> scrollBy (-viewportH * 0.9)
                    | 117 -> scrollBy (viewportH * 0.9)
                    | 65 -> scrollBy (if shift then -viewportH * 0.9 else viewportH * 0.9)
                    | 110 -> tab.ContentScrollY.Value <- 0.0
                    | 115 ->
                        let maxOffset = max 0.0 (tab.ContentHeight * state.ZoomLevel - viewportH)
                        tab.ContentScrollY.Value <- maxOffset
                    | _ -> ()
                    window.RequestRedraw()
            match domKeyName keycode shift with
            | Some key ->
                sendVmInputWith state tab (vmKeyInput state key)
                    (fun result -> fallback (result.Handled || result.Navigate.IsSome)) |> ignore
            | None -> fallback false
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
                    | 9 -> () // Escape — don't close window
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
        if not hasPdf && tab.VmDocument.IsNone then
            match domKeyName keycode keyUpShift with
            | Some key ->
                let _ = dispatchKeyToJs state "keyup" key keyUpCtrl keyUpShift
                ()
            | None -> ()
        match keycode with
        | 50 | 62 -> state.ShiftDown <- false
        | 37 | 105 -> state.CtrlDown <- false
        | 64 | 108 -> state.AltDown <- false
        | _ -> ()

    | ModifiersChanged(shift, ctrl, alt) ->
        state.ShiftDown <- shift
        state.CtrlDown <- ctrl
        state.AltDown <- alt
    | FocusChange false ->
        Focus.blur ()
        state.ShiftDown <- false
        state.CtrlDown <- false
        state.AltDown <- false
        window.RequestRedraw()
    | FocusChange true
    | MouseButton _ -> ()

/// Run one recorded workload through the browser's document, input and paint paths.
let runInteractiveMeasurement (engine: string) (scenario: App.EngineMeasurement.Scenario) : App.EngineMeasurement.RunResult =
    if engine <> "vm" && engine <> "dotnet" then invalidArg "engine" "Expected vm or dotnet"
    if engine = "dotnet" && App.EngineVm.isRequested then invalidOp "Managed measurement cannot use the VM"
    let inputs = App.EngineVmInputs.ReplayInputs(scenario.StartTimeMs, scenario.Resources)
    let effects = ResizeArray<string>()
    let samples = ResizeArray<App.EngineMeasurement.Sample>()
    let mutable state: BrowserState option = None
    let mutable window: IWindow option = None
    let checkResourceErrors () =
        match measurementResourceError with
        | Some ex -> raise (InvalidOperationException("Recorded resource unavailable", ex))
        | None -> ()
    let viewportHeight (browser: BrowserState) = browser.Height - int (Chrome.currentHeight ())
    let completeParserResources () =
        let pending =
            inputs.PendingResources
            |> Array.choose (fun entry ->
                match entry.Request with
                | App.EngineVmInputs.Url url -> Some (entry.Id, url)
                | _ -> None)
        for id, url in pending do
            if not (inputs.TryComplete(id, Ok (inputs.ReadResource url))) then
                failwithf "Parser resource disappeared: %s" url
    // The driver sleeps until something it waits for happens: the operation completes, a
    // completion is posted for the driver (WakeDriver), or the document requests a resource.
    // The timeout is a safety net, not the schedule.
    let wake = new Threading.AutoResetEvent(false)
    inputs.OnRequest <- (fun () -> wake.Set() |> ignore)
    let waitFor (browser: BrowserState) (work: Threading.Tasks.Task) =
        let elapsed = Diagnostics.Stopwatch.StartNew()
        let completedAt = ref 0L
        work.ContinueWith((fun (_: Threading.Tasks.Task) ->
                              completedAt.Value <- App.EngineAttribution.now ()
                              wake.Set() |> ignore),
                          Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously) |> ignore
        while not work.IsCompleted do
            completeParserResources()
            drainVmCompletions browser
            checkResourceErrors()
            if elapsed.Elapsed > TimeSpan.FromSeconds 120.0 then
                raise (TimeoutException("Interactive document operation did not complete"))
            if not work.IsCompleted && browser.DriverCompletions.IsEmpty then wake.WaitOne(50) |> ignore
        work.GetAwaiter().GetResult()
        // Time from the awaited task's completion until this loop noticed it (a wake-up).
        let noticed = App.EngineAttribution.now ()
        if completedAt.Value <> 0L && completedAt.Value < noticed then
            App.EngineAttribution.parent.Interval("harness.poll-latency", completedAt.Value, noticed)
        App.EngineAttribution.time "detail.harness.final-drain" (fun () -> drainVmCompletions browser)
    let renderDirty (browser: BrowserState) =
        let tab = getActiveTab browser
        if tab.VmDocument.IsSome then
            ensureVmFrameAsync browser browser.Width (viewportHeight browser) |> waitFor browser
        elif tab.ContentDirty then updateContent browser browser.Width (viewportHeight browser)
        elif tab.ContentRepaintDirty then paintExistingLayout browser (viewportHeight browser)
        checkResourceErrors()
    let pump (browser: BrowserState) =
        let tab = getActiveTab browser
        if tab.VmDocument.IsSome then pumpVmAsync browser |> waitFor browser
        else
            App.EngineVm.activateDotNetWorld()
            let asyncChanged =
                App.EngineAttribution.time "dotnet.js" (fun () ->
                    let changed = BrowserDomBridge.sweepAsyncToRing()
                    BrowserDomBridge.runTick()
                    BrowserDomBridge.flushAndCollectConsole() |> ignore
                    changed)
            let mutated = consumeBridgeMutationDirty tab
            let messages = processBridgeMessages tab
            if asyncChanged || mutated || messages then tab.ContentDirty <- true
    let rec titleOf (node: Browser.MutableDom.DomNode) =
        match node.kind with
        | Browser.MutableDom.ElementNode (tag, _, _, _) when tag = "title" ->
            Some (Browser.MutableDom.getTextContent node)
        | _ -> node.children |> List.tryPick titleOf
    let rec extent (box: Browser.IncrementalLayout.MLayoutBox) =
        box.children |> List.fold (fun (w, h) child ->
            let cw, ch = extent child
            max w cw, max h ch) (box.x + box.width, box.y + box.height)
    let checkpoint (browser: BrowserState) : App.EngineMeasurement.Checkpoint =
        let tab = getActiveTab browser
        let ops = measurementOps |> Option.defaultWith (fun () -> failwith "Production paint did not produce a display list")
        let pixels = ResizeArray<string>()
        for op in ops do
            match op with
            | Browser.DrawOp.DrawImage(_, _, _, _, bitmap) ->
                let fb = Browser.ImageHandles.framebufferOf bitmap
                let bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(fb.Px.Span)
                pixels.Add(sprintf "%dx%d:%s" fb.W fb.H (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData bytes)))
            | _ -> ()
        let width, height, title, background =
            match tab.VmDocument with
            | Some _ -> tab.ContentWidth, tab.ContentHeight, tab.VmTitle, tab.VmBackground
            | None ->
                let root = tab.LayoutRoot |> Option.defaultWith (fun () -> failwith "Managed layout missing")
                let w, h = extent root
                let title = tab.DomRoot |> Option.bind titleOf |> Option.defaultValue ""
                let bg = findCanvasBackground root |> Option.defaultValue Color.white
                max (float browser.Width) w, max (float (viewportHeight browser)) h, title, bg
        { Display = Browser.StaticRender.toText ops
          Pixels = String.Join("|", pixels)
          Title = title
          ContentWidth = width
          ContentHeight = height
          Background = sprintf "%d,%d,%d,%d" background.R background.G background.B background.A
          ShellEffects = effects.ToArray() }
    let counters () =
        if engine = "vm" then
            match state |> Option.bind (fun browser -> vmSession (getActiveTab browser)) with
            | Some session ->
                let stats = session.Stats
                stats.ManagedAllocatedBytes, stats.MinorCollections, stats.FullCollections
            | None -> 0L, 0L, 0L
        else 0L, Js.Runtime.Builtins.gcMinorCount(), Js.Runtime.Builtins.gcFullCount()
    let measure phase work =
        App.EngineAttribution.parent.Take() |> ignore
        let allocated = GC.GetTotalAllocatedBytes(true)
        let childAllocated, minor, full = counters()
        let start = Diagnostics.Stopwatch.GetTimestamp()
        work()
        let elapsed = float (Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / float Diagnostics.Stopwatch.Frequency
        let buckets = App.EngineAttribution.parent.Take()
        let allocatedDelta = GC.GetTotalAllocatedBytes(true) - allocated
        let childAfter, minorAfter, fullAfter = counters()
        checkResourceErrors()
        let frame = checkpoint state.Value
        samples.Add({ Phase = phase; ElapsedMs = elapsed
                      ParentManagedAllocatedBytes = allocatedDelta
                      ChildManagedAllocatedBytes = childAfter - childAllocated
                      MinorCollections = minorAfter - minor; FullCollections = fullAfter - full
                      Buckets = buckets
                      Checkpoint = frame })
    measurementInputs <- Some inputs
    measurementOps <- None
    measurementResourceError <- None
    measurementShellEffects <- Some effects
    Browser.ImageLoader.setReplayBytes (Some (fun url -> (recordedResource url).Bytes))
    // ENGINE_MEASURE_SPARE: `launch` (default) measures a navigation at browser launch: the spare
    // worker started at the measurement process's entry (Main.runInteractiveWorker), as a browser
    // run starts it, and the open sample waits for what is left of its start (the child's
    // spawn-to-first-frame in the report covers all of it); `configure` starts it in configureVm,
    // inside the open sample (the browser before it started the spare at entry); `ready` measures
    // a later navigation: configureVm ran and the spare came up before the open sample; `off`
    // starts the worker at navigation (no spare).
    let spareMode = App.EngineMeasurement.spareMode ()
    if engine = "vm" then App.EngineVm.keepSpareWorker <- spareMode <> "off"
    if engine = "vm" && spareMode = "ready" && not App.EngineVm.isRequested then
        App.EngineVm.configureVm ()
        App.EngineProcessSupervisor.Spare.started().Wait()
    try
        App.EngineAttribution.StartLog.mark "measure" ("open-start-" + engine)
        measure "open-to-first-frame" (fun () ->
            if engine = "vm" && not App.EngineVm.isRequested then
                App.EngineAttribution.time "parent.configure-vm" App.EngineVm.configureVm
            let browser = createBrowserState scenario.Width scenario.Height
            browser.WakeDriver <- fun () -> wake.Set() |> ignore
            state <- Some browser
            browser.Callbacks <- makeChromeCallbacks browser
            let tab = getActiveTab browser
            tab.BridgeState <- BrowserDomBridge.freshBridgeStateWithReplay inputs
            if engine = "dotnet" then BrowserDomBridge.restoreBridgeState tab.BridgeState
            let sim = App.Sim.SimWindow.SimWindow(scenario.Width, scenario.Height)
            window <- Some (sim :> IWindow)
            updateChromeState browser scenario.Url scenario.Html
            // Nested: for .NET it contains script execution and may contain layout; for the VM it
            // overlaps the worker start. Reported as detail only.
            App.EngineAttribution.time "detail.load-document" (fun () -> loadDocumentContent browser scenario.Url scenario.Html)
            match tab.VmDocument with
            | Some _ -> renderDirty browser
            | None ->
                if engine = "vm" then failwith "VM measurement fell back to the managed engine"
                renderDirty browser)
        App.EngineAttribution.StartLog.mark "measure" ("open-done-" + engine)
        printfn "%s" App.EngineMeasurement.FirstFrameMarker
        Console.Out.Flush()
        let browser = state.Value
        let tab = getActiveTab browser
        for step in scenario.Steps do
            let phase = App.EngineMeasurement.stepLabel step
            measure phase (fun () ->
                match step with
                | App.EngineMeasurement.Resize (_, width, height) ->
                    handleInput browser window.Value (Resize(width, height))
                | App.EngineMeasurement.Key (_, key) -> pressKeyInPageAsync browser key |> waitFor browser
                | App.EngineMeasurement.Pointer (_, action, x, y) ->
                    let wy = y + Chrome.currentHeight ()
                    let event =
                        match action with
                        | App.EngineMeasurement.Move -> MouseMove(x, wy)
                        | App.EngineMeasurement.Down -> MouseButton(0, true, x, wy)
                        | App.EngineMeasurement.Up -> MouseButton(0, false, x, wy)
                        | App.EngineMeasurement.Leave -> MouseLeave
                    handleInput browser window.Value event
                | App.EngineMeasurement.Advance (_, timeMs) ->
                    inputs.AdvanceTo timeMs
                    if tab.VmDocument.IsSome then advanceVmClockAsync browser timeMs |> waitFor browser
                    pump browser
                | App.EngineMeasurement.Complete (_, url) ->
                    let pending =
                        inputs.PendingResources
                        |> Array.filter (fun entry ->
                            match entry.Request with
                            | App.EngineVmInputs.Fetch (baseUrl, request) ->
                                let resolved = if Browser.UrlService.isAbsoluteUrl request.Url then request.Url else Browser.UrlService.resolve baseUrl request.Url
                                resolved = url
                            | _ -> false)
                    if pending.Length <> 1 then failwithf "Expected one pending fetch for %s, got %d" url pending.Length
                    if not (inputs.TryComplete(pending.[0].Id, Ok (inputs.ReadResource url))) then failwithf "Fetch disappeared: %s" url
                    pump browser
                | App.EngineMeasurement.Repaint _ -> markContentRepaintDirty tab
                renderDirty browser)
        { Engine = engine; Scenario = scenario.Name; Samples = samples.ToArray()
          Diagnostics = [| "ParentManagedAllocatedBytes includes native-service hosting and display decoding; ChildManagedAllocatedBytes comes from the document worker (zero for .NET)."
                           "Child allocation counters are sampled before response encoding; encoding allocation can appear in the next sample."
                           "Collection counters come from the page's JS process. VM allocated bytes and peak live memory are unavailable." |] }
    finally
        App.EngineProcessSupervisor.Spare.disable ()
        state |> Option.iter (fun browser ->
            let tab = getActiveTab browser
            let session = vmSession tab
            closeVmTab tab
            session |> Option.iter (fun worker ->
                worker.Completion.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult() |> ignore))
        inputs.CancelPending()
        Browser.ImageLoader.setReplayBytes None
        measurementInputs <- None
        measurementOps <- None
        measurementShellEffects <- None

// =============================================================================
// Test helpers (exposed for SimTests)
// =============================================================================

module TestHelpers =
    /// Create a BrowserState with default settings, load HTML, and wire callbacks.
    let createTestBrowser (width: int) (height: int) (html: string) =
        let state = createBrowserState width height
        state.EnableBrowserTestRuntime <- true
        state.Callbacks <- makeChromeCallbacks state
        loadContent state "" html
        state

    let createTestBrowserWithUrl (width: int) (height: int) (url: string) (html: string) =
        let state = createBrowserState width height
        state.EnableBrowserTestRuntime <- true
        state.Callbacks <- makeChromeCallbacks state
        loadContent state url html
        state

    /// Runs the driver's completions until the task ends (as the window's driver loop does).
    let private waitVm (state: BrowserState) (work: System.Threading.Tasks.Task) (timeoutMs: int) =
        let clock = Diagnostics.Stopwatch.StartNew()
        while not work.IsCompleted && clock.ElapsedMilliseconds < int64 timeoutMs do
            drainVmCompletions state
            if not work.IsCompleted then System.Threading.Thread.Sleep 2
        drainVmCompletions state
        if work.IsFaulted then raise (work.Exception.GetBaseException())
        work.IsCompleted

    /// A VM tab's frame brought up to date with its document: a ready frame at the current view.
    let settleVm (state: BrowserState) =
        // An opening document may still turn out not to be one (a navigation that fetched a PDF
        // swaps the tab to the viewer): wait until it is live, or gone.
        let clock = Diagnostics.Stopwatch.StartNew()
        let opening () =
            match (getActiveTab state).VmDocument with
            | Some owner -> (match owner.Ownership with App.EngineDocumentCoordinator.Opening -> true | _ -> false)
            | None -> false
        while opening () && clock.ElapsedMilliseconds < 30000L do
            drainVmCompletions state
            System.Threading.Thread.Sleep 2
        drainVmCompletions state
        match (getActiveTab state).VmDocument with
        | Some owner ->
            match owner.Ownership with
            | App.EngineDocumentCoordinator.Live _ ->
                waitVm state (ensureVmFrameAsync state state.Width (vmViewportHeight state)) 30000 |> ignore
            | _ -> ()
        | None -> ()

    /// The VM tab's next frame, ready or not (what the content area shows while resources load).
    let showVmFrame (state: BrowserState) =
        let clock = Diagnostics.Stopwatch.StartNew()
        let opening () =
            match (getActiveTab state).VmDocument with
            | Some owner -> (match owner.Ownership with App.EngineDocumentCoordinator.Opening -> true | _ -> false)
            | None -> false
        while opening () && clock.ElapsedMilliseconds < 30000L do
            drainVmCompletions state
            System.Threading.Thread.Sleep 2
        let tab = getActiveTab state
        match tab.VmDocument with
        | Some owner when (match owner.Ownership with App.EngineDocumentCoordinator.Live _ -> true | _ -> false) ->
            waitVm state (queueVmFrame state tab state.Width (vmViewportHeight state) ignore :> System.Threading.Tasks.Task) 30000 |> ignore
        | _ -> ()

    /// The page runs its turns (tasks, timers, a frame) for about this long.
    let pumpVm (state: BrowserState) (iterations: int) =
        for _ in 1 .. iterations do
            if (getActiveTab state).VmDocument.IsSome then
                waitVm state (pumpVmAsync state) 30000 |> ignore
            System.Threading.Thread.Sleep 1

    /// A test browser whose page is opened as the browser opens one: with the VM engine, a VM tab
    /// (its document in a worker); otherwise the managed page.
    let createDocumentTestBrowserWithUrl (width: int) (height: int) (url: string) (html: string) =
        let state = createBrowserState width height
        state.EnableBrowserTestRuntime <- true
        state.Callbacks <- makeChromeCallbacks state
        loadDocumentContentWithFetch state (getActiveTab state) url html None
        settleVm state
        state

    /// A test browser with no page in its tab (no document, no script world of its own).
    let createBlankTestBrowser (width: int) (height: int) =
        let state = createBrowserState width height
        state.EnableBrowserTestRuntime <- true
        state.Callbacks <- makeChromeCallbacks state
        state

    /// As createDocumentTestBrowserWithUrl, returning once the page shows its first frame,
    /// ready or not (resources may still be loading).
    let createShownTestBrowserWithUrl (width: int) (height: int) (url: string) (html: string) =
        let state = createBrowserState width height
        state.EnableBrowserTestRuntime <- true
        state.Callbacks <- makeChromeCallbacks state
        loadDocumentContentWithFetch state (getActiveTab state) url html None
        showVmFrame state
        state

    /// Closes the VM documents of a test browser's tabs (their workers).
    let closeTestBrowser (state: BrowserState) =
        for KeyValue(_, tab) in state.Tabs do closeVmTab tab

    /// Render the full UI (chrome + content + devtools + status bar) and return Cmd list.
    let renderFull (state: BrowserState) =
        settleVm state
        render state state.Width state.Height

    /// Render to a framebuffer via SimWindow.
    let renderToFb (state: BrowserState) =
        settleVm state
        let window = App.Sim.SimWindow.SimWindow(state.Width, state.Height)
        let cmds = render state state.Width state.Height
        window.RenderSingle(fun _ _ -> cmds)

    /// Render only the page content viewport to a framebuffer, without browser chrome.
    let renderContentToFb (state: BrowserState) =
        let chromeH = int (Chrome.currentHeight ())
        let contentH = max 1 (state.Height - chromeH)
        let tab = getActiveTab state
        if tab.ContentDirty then
            updateContent state state.Width contentH
        elif tab.ContentRepaintDirty then
            paintExistingLayout state contentH
        let window = App.Sim.SimWindow.SimWindow(state.Width, contentH)
        let canvasBg =
            tab.LayoutRoot |> Option.bind findCanvasBackground
            |> Option.defaultValue Color.white
        window.RenderSingle(fun _ _ -> [ Clear canvasBg ] @ tab.ContentCmds)

    /// Send an input event to the browser state (needs a mock window).
    let sendInput (state: BrowserState) (ev: InputEvent) =
        // Create a minimal mock window that just tracks redraw requests
        let mutable redrawRequested = false
        let mockWindow =
            { new IWindow with
                member _.Run(_, _) = ()
                member _.RequestRedraw() = redrawRequested <- true
                member _.SetTimeout(_, _) = 0
                member _.ClearTimeout(_) = ()
                member _.Close() = ()
                member _.SetCursor(_) = ()
                member _.HasServerDecorations = false
                member _.InteractiveMove() = ()
                member _.SetMinimized() = ()
                member _.ToggleMaximize() = ()
                member _.SetTitle(_) = () }
        state.LastVmInput <- None
        handleInput state mockWindow ev
        // An input to a VM tab completes on the driver, as in the window's loop.
        state.LastVmInput |> Option.iter (fun pending -> waitVm state pending 30000 |> ignore)
        redrawRequested

    /// Render bookmarks page HTML
    let renderBookmarksPage (state: BrowserState) = renderBookmarksPage state

    /// Sync bookmark bar from storage
    let syncBookmarkBar (state: BrowserState) = syncBookmarkBar state

    /// Get the active tab state
    let getActiveTab (state: BrowserState) = getActiveTab state

    /// Navigate the browser to a URL (loads content in-place for test)
    let loadHtml (state: BrowserState) (html: string) =
        loadContent state "" html

// =============================================================================
// Entry point
// =============================================================================


let run (argv: string array) longWasmTest coldWasm =
    let argv =
        argv
        |> Array.collect (fun a ->
            match a with
            | "--baseline-level" -> [| "--level"; "--baseline" |]
            | "--baseline-v4-level" -> [| "--level"; "--baseline-v4" |]
            | "--baseline-v4-all" -> [| "--baseline-v4-sweep" |]
            | _ -> [| a |])

    // Check for baseline flags (can be combined with any mode).
    let baselineV4Mode = argv |> Array.exists (fun a -> a = "--baseline-v4")
    if argv |> Array.exists (fun a -> a = "--baseline" || a = "--baseline-v4") then
        Js.Compile.Compile.useBaselineJIT <- true
        if baselineV4Mode then
            for name, value in
                [ "JS_BASELINE_V4", "1"
                  "JS_BASELINE_V4_FAIL_UNSUPPORTED", "1"
                  "JS_RUNTEST_RESET_WORLD", "1" ] do
                Environment.SetEnvironmentVariable(name, value)
        eprintfn "[baseline] Baseline compiler enabled"
    // Strip baseline flags from argv for subsequent parsing.
    let argv = argv |> Array.filter (fun a -> a <> "--baseline" && a <> "--baseline-v4")

    // Run web page rendering tests
    if argv.Length > 0 && argv.[0] = "--webtest" then
        App.Sim.WebTest.runAll()
        0

    // Headless browse: --browse URL [--out dir] [--wait N] [--wait-video-frame N] [--scroll N] [--click X,Y]
    // Fetches URL using the browser's full pipeline (HTTP, external CSS, URL rewriting),
    // renders to PNG, optionally scrolls and captures additional frames
    elif argv.Length > 1 && argv.[0] = "--browse" then
        let rawUrl = argv.[1]
        // Normalize relative file paths to file:// URLs so script src resolution works
        let url =
            if Browser.UrlService.isAbsoluteUrl rawUrl then rawUrl
            elif IO.File.Exists(rawUrl) then
                "file://" + IO.Path.GetFullPath(rawUrl)
            else rawUrl
        let outDir =
            argv |> Array.tryFindIndex (fun a -> a = "--out")
            |> Option.bind (fun i -> if i + 1 < argv.Length then Some argv.[i + 1] else None)
            |> Option.defaultValue "renders"
        try IO.Directory.CreateDirectory(outDir) |> ignore with _ -> ()

        let width = 1920
        let height =
            // BROWSE_HEIGHT env override for debugging tall layouts headlessly.
            match System.Environment.GetEnvironmentVariable("BROWSE_HEIGHT") with
            | null | "" -> 1080
            | s ->
                match System.Int32.TryParse(s) with
                | true, v when v > 0 -> v
                | _ -> 1080

        // Init image decoder for browse mode (sync so images load before render)
        try Platform.ImageDecode.init ignore
        with ex -> eprintfn "[image-decode] init failed: %s" ex.Message
        Browser.ImageService.setSyncMode true
        // Headless single-shot: render animations at their final state.
        Browser.Transition.jumpToEndForHeadless <- true

        let state = createBrowserState width height
        state.Callbacks <- makeChromeCallbacks state

        if not App.EngineVm.isRequested then App.EngineProfiling.install()
        state.VmContentHeightOverride <- Some height

        let controlMode = argv |> Array.exists (fun a -> a = "--control")
        let window = App.Sim.SimWindow.SimWindow(width, height)
        Platform.VideoDecode.init (fun () -> markContentRepaintDirty (getActiveTab state))
        let mutable pendingNavigate : string option = None
        let performNavigate (nextUrl: string) =
            navigate state nextUrl
        let processPendingNavigation () =
            match pendingNavigate with
            | Some nextUrl ->
                pendingNavigate <- None
                performNavigate nextUrl
            | None -> ()
        // Woken by the operation's completion and by completions posted for the driver
        // (WakeDriver); the timeout is a safety net.
        let wake = new Threading.AutoResetEvent(false)
        state.WakeDriver <- fun () -> wake.Set() |> ignore
        let waitFor (work: Threading.Tasks.Task) =
            let elapsed = Diagnostics.Stopwatch.StartNew()
            work.ContinueWith((fun (_: Threading.Tasks.Task) -> wake.Set() |> ignore),
                              Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously) |> ignore
            while not work.IsCompleted do
                drainVmCompletions state
                if elapsed.Elapsed > TimeSpan.FromSeconds 120.0 then
                    raise (TimeoutException("Headless document operation did not complete"))
                if not work.IsCompleted && state.DriverCompletions.IsEmpty then wake.WaitOne(50) |> ignore
            work.GetAwaiter().GetResult()
            drainVmCompletions state
        let afterUi (work: Threading.Tasks.Task) (action: unit -> 'T) =
            let result = Threading.Tasks.TaskCompletionSource<'T>(Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
            work.ContinueWith(Action<Threading.Tasks.Task>(fun completed ->
                state.DriverCompletions.Enqueue(fun () ->
                    try
                        completed.GetAwaiter().GetResult()
                        result.TrySetResult(action()) |> ignore
                    with ex -> result.TrySetException ex |> ignore)
                state.WakeDriver()), Threading.Tasks.TaskScheduler.Default) |> ignore
            result.Task
        let renderFrame label =
            let traceBrowseTiming = System.Environment.GetEnvironmentVariable("BROWSER_TRACE_BROWSE_TIMING") = "1"
            let sw = if traceBrowseTiming then Some (System.Diagnostics.Stopwatch.StartNew()) else None
            let logStage stage =
                match sw with
                | Some sw -> eprintfn "[browse-timing] renderFrame.%s=%dms" stage sw.ElapsedMilliseconds
                | None -> ()
            let tab = getActiveTab state
            if tab.VmDocument.IsSome then
                let view = width, height, state.ZoomLevel, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
                if tab.VmView <> Some view then tab.ContentDirty <- true
                ensureVmFrameAsync state width height |> waitFor
            if Platform.VideoDecode.hasPlayingSession() then
                markContentRepaintDirty tab
            if tab.HasFixedBackgrounds && not tab.ContentDirty then
                let curScrollX = tab.ContentScrollX.Peek()
                let curScrollY = tab.ContentScrollY.Peek()
                if curScrollX <> tab.LastFixedBackgroundScrollX || curScrollY <> tab.LastFixedBackgroundScrollY then
                    tab.ContentRepaintDirty <- true
            if tab.ContentDirty then
                updateContent state width height
            elif tab.ContentRepaintDirty then
                paintExistingLayout state height
            logStage "contentReady"
            let scrollY = tab.ContentScrollY.Peek()
            let zoom = state.ZoomLevel
            let renderSw = if traceBrowseTiming then Some (System.Diagnostics.Stopwatch.StartNew()) else None
            let canvasBg =
                if tab.VmDocument.IsSome then tab.VmBackground
                else tab.LayoutRoot |> Option.bind findCanvasBackground |> Option.defaultValue Color.white
            let canvasBgImg =
                if tab.VmDocument.IsSome then []
                else canvasBackgroundImageOps tab.LayoutRoot (float width) (float height)
            let fb = window.RenderSingle(fun w h ->
                let m = Matrix3x2.multiply (Matrix3x2.scale zoom zoom) (Matrix3x2.translate 0.0 (-scrollY))
                let cmds = [ Clear canvasBg ] @ canvasBgImg @ [ Group(m, 1.0, tab.ContentCmds) ]
                traceCmdStats (sprintf "headless-%s" label) cmds
                cmds)
            match renderSw with
            | Some sw -> eprintfn "[browse-timing] renderFrame.renderSingleOnly=%dms" sw.ElapsedMilliseconds
            | None -> ()
            logStage "renderSingle"
            let path = IO.Path.Combine(outDir, sprintf "browse-%s.png" label)
            let pngSw = if traceBrowseTiming then Some (System.Diagnostics.Stopwatch.StartNew()) else None
            App.Sim.ImageCompare.writePng path fb
            match pngSw with
            | Some sw -> eprintfn "[browse-timing] renderFrame.writePngOnly=%dms" sw.ElapsedMilliseconds
            | None -> ()
            logStage "writePng"
            printfn "Wrote %s (%dx%d, content height=%.0f)" path width height tab.ContentHeight
            fb

        // Control server for headless automation
        let controlServer = new App.ControlServer.ControlServer()
        let captureScreenshot viewportOnly =
            try
                let tab = getActiveTab state
                let fb =
                    if viewportOnly && tab.PdfViewer.IsNone then
                        if tab.VmDocument.IsSome then
                            let view = width, height, state.ZoomLevel, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
                            if tab.VmView <> Some view then tab.ContentDirty <- true
                        if tab.ContentDirty then updateContent state width height
                        elif tab.ContentRepaintDirty then paintExistingLayout state height
                        let canvasBg =
                            if tab.VmDocument.IsSome then tab.VmBackground
                            else tab.LayoutRoot |> Option.bind findCanvasBackground |> Option.defaultValue Color.white
                        let backgroundImages =
                            if tab.VmDocument.IsSome then []
                            else canvasBackgroundImageOps tab.LayoutRoot (float width) (float height)
                        window.RenderSingle(fun _ _ ->
                            let m = Matrix3x2.multiply
                                        (Matrix3x2.scale state.ZoomLevel state.ZoomLevel)
                                        (Matrix3x2.translate 0.0 (-tab.ContentScrollY.Peek()))
                            [ Clear canvasBg ] @ backgroundImages @ [ Group(m, 1.0, tab.ContentCmds) ])
                    else
                        window.RenderSingle(fun _ _ -> render state width height)
                App.Sim.ImageCompare.writePngToBytes fb
            with ex ->
                eprintfn "[browse-control screenshot] EXCEPTION: %s" (ex.ToString())
                reraise()
        controlServer.ScreenshotProvider <- Some (fun viewportOnly ->
            processPendingNavigation()
            let target = getActiveTab state
            afterUi (ensureVmFrameAsync state width height) (fun () ->
                if not (obj.ReferenceEquals(target, getActiveTab state)) then
                    invalidOp "Screenshot target changed"
                captureScreenshot viewportOnly))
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
            processPendingNavigation()
            clickContentAtAsync state x y)
        controlServer.KeyPressHandler <- Some (fun key ->
            processPendingNavigation()
            pressKeyInPageAsync state key)
        let mutable controlRunning = true
        controlServer.ExitHandler <- Some (fun () -> controlRunning <- false)
        // Start control FIFOs before expensive compile/layout work.
        controlServer.Start()

        if controlMode then
            eprintfn "[browse-control] active at %s / %s" controlServer.InPath (controlServer.InPath + "-resp")
            pendingNavigate <- Some url
            while controlRunning do
                drainVmCompletions state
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
                // Sweep async completions into ring and always tick JS async queues.
                // Promise/microtask-driven bootstraps (e.g. YouTube) can progress even when
                // no host async completions were swept this frame.
                let tab = getActiveTab state
                let mutable asyncChanged = false
                if tab.VmDocument.IsNone then
                    App.EngineVm.activateDotNetWorld()
                    if BrowserDomBridge.sweepAsyncToRing() then
                        asyncChanged <- true
                    BrowserDomBridge.runTick()
                    consumeBridgeMutationDirty tab |> ignore
                    processBridgeMessages tab |> ignore
                    syncDevTools state
                else
                    drainVmCompletions state
                    syncDevTools state
                if Platform.VideoDecode.hasPlayingSession() then
                    markContentRepaintDirty tab
                if tab.ContentDirty then updateContent state width height
                elif tab.ContentRepaintDirty then paintExistingLayout state height
                if asyncChanged then
                    BrowserDomBridge.flushAndCollectConsole() |> ignore
                    if tab.ContentDirty then updateContent state width height
                    elif tab.ContentRepaintDirty then paintExistingLayout state height
                Threading.Thread.Sleep(10)
        else
            let traceBrowseTiming = System.Environment.GetEnvironmentVariable("BROWSER_TRACE_BROWSE_TIMING") = "1"
            let sw = if traceBrowseTiming then Some (System.Diagnostics.Stopwatch.StartNew()) else None
            let logStage stage =
                match sw with
                | Some sw -> eprintfn "[browse-timing] browse.%s=%dms" stage sw.ElapsedMilliseconds
                | None -> ()
            state.LongWasmTestOnNextDocument <- longWasmTest
            state.ColdWasmOnNextDocument <- coldWasm
            try performNavigate url
            finally
                state.LongWasmTestOnNextDocument <- false
                state.ColdWasmOnNextDocument <- None
            logStage "performNavigate"

            let tryParseIntArg flag =
                match argv |> Array.tryFindIndex (fun a -> a = flag) with
                | Some i when i + 1 < argv.Length ->
                    match System.Int32.TryParse(argv.[i + 1]) with
                    | true, value -> Some value
                    | _ -> None
                | _ -> None

            let waitEventLoopBudgetMs =
                match System.Environment.GetEnvironmentVariable("BROWSER_WAIT_EVENT_LOOP_BUDGET_MS") with
                | null
                | "" -> 0
                | raw ->
                    match System.Int32.TryParse(raw) with
                    | true, value -> max 0 value
                    | _ -> 0
            let waitSoonTimerMs =
                match System.Environment.GetEnvironmentVariable("BROWSER_WAIT_SOON_TIMER_MS") with
                | null
                | "" -> 1000
                | raw ->
                    match System.Int32.TryParse(raw) with
                    | true, value -> max 0 value
                    | _ -> 1000
            let pumpBrowseWaitOnce () =
                let tab = getActiveTab state
                if tab.VmDocument.IsSome then
                    pumpVmAsync state |> waitFor
                    ensureVmFrameAsync state width height |> waitFor
                    true
                else
                    App.EngineVm.activateDotNetWorld()
                    let asyncChanged = BrowserDomBridge.sweepAsyncToRing()
                    BrowserDomBridge.runTickWithBudget waitEventLoopBudgetMs
                    BrowserDomBridge.flushAndCollectConsole() |> ignore
                    let domMutated = consumeBridgeMutationDirty tab
                    let bridgeProcessed = processBridgeMessages tab
                    asyncChanged || domMutated || bridgeProcessed

            let videoFrameReady () =
                match Browser.VideoService.getFramebuffers() with
                | Some frames when frames.Count > 0 -> true
                | _ -> Browser.VideoService.hasDecodedFrame()

            match tryParseIntArg "--wait-video-frame" with
            | Some videoWaitMs when videoWaitMs > 0 ->
                let videoSw = System.Diagnostics.Stopwatch.StartNew()
                while videoSw.ElapsedMilliseconds < int64 videoWaitMs
                      && not (videoFrameReady()) do
                    pumpBrowseWaitOnce() |> ignore
                    Threading.Thread.Sleep(10)
                let status = if videoFrameReady() then "hit" else "timeout"
                eprintfn "[browse-video-wait] %s elapsed=%dms timeout=%dms" status videoSw.ElapsedMilliseconds videoWaitMs
                logStage "waitVideoFrame"
            | _ -> ()

            // Optional wait for ready host async events before rendering. Page timer
            // callbacks are opt-in via BROWSER_WAIT_EVENT_LOOP_BUDGET_MS.
            let waitMs =
                tryParseIntArg "--wait"
                |> Option.defaultValue 50
            if waitMs > 0 then
                let waitSettleTicks =
                    match System.Environment.GetEnvironmentVariable("BROWSER_WAIT_SETTLE_TICKS") with
                    | null
                    | "" -> 8
                    | raw ->
                        match System.Int32.TryParse(raw) with
                        | true, value -> max 0 value
                        | _ -> 8
                let sw = System.Diagnostics.Stopwatch.StartNew()
                while sw.ElapsedMilliseconds < int64 waitMs do
                    pumpBrowseWaitOnce() |> ignore
                    Threading.Thread.Sleep(10)
                let mutable settleTicks = 0
                let hasSettleWork () =
                    match vmSession (getActiveTab state) with
                    | Some session ->
                        session.HasPendingWork
                        || (session.NextWakeDelayMs >= 0 && session.NextWakeDelayMs <= waitSoonTimerMs)
                    | None when (getActiveTab state).VmDocument.IsSome -> false
                    | None ->
                        BrowserDomBridge.hasDueTimers()
                        || BrowserDomBridge.hasPendingFetches()
                        || BrowserDomBridge.hasPendingWebSocketEvents()
                        || (waitSoonTimerMs > 0 && BrowserDomBridge.hasTimerDueWithin waitSoonTimerMs)
                let sleepForSoonTimer () =
                    match vmSession (getActiveTab state) with
                    | Some session when not session.HasPendingWork ->
                        let delay = session.NextWakeDelayMs
                        if delay > 0 && delay <= waitSoonTimerMs then Threading.Thread.Sleep(min 25 delay)
                    | Some _ -> ()
                    | None when (getActiveTab state).VmDocument.IsSome -> ()
                    | None ->
                        if not (BrowserDomBridge.hasDueTimers())
                           && not (BrowserDomBridge.hasPendingFetches())
                           && not (BrowserDomBridge.hasPendingWebSocketEvents()) then
                            match BrowserDomBridge.nextTimerDueInMs() with
                            | Some dueMs when dueMs > 0L && dueMs <= int64 waitSoonTimerMs ->
                                Threading.Thread.Sleep(int (min 25L dueMs))
                            | _ -> ()
                while settleTicks < waitSettleTicks
                      && hasSettleWork() do
                    pumpBrowseWaitOnce() |> ignore
                    settleTicks <- settleTicks + 1
                    sleepForSoonTimer()
                // Wait for in-flight @font-face downloads so the screenshot reflects
                // them rather than the fallback font (async loads race the render).
                let fontWaitSw = System.Diagnostics.Stopwatch.StartNew()
                while System.Threading.Volatile.Read(&pendingWebFontLoads.contents) > 0
                      && fontWaitSw.ElapsedMilliseconds < 5000L do
                    pumpBrowseWaitOnce() |> ignore
                    Threading.Thread.Sleep(15)
                // Final relayout so the render reflects late-loaded webfonts. The async
                // font registration sets ContentDirty + clears the layout cache, but that
                // can land just as the wait loop exits — renderFrame only paints the
                // cached ContentCmds, so without this the screenshot keeps the fallback
                // font that was measured before the webfont arrived.
                updateContent state width height
            logStage "wait"

            if asyncDebugEnabled then
                let tab = getActiveTab state
                match tab.VmDocument with
                | Some owner ->
                    let diagnostics = owner.Enqueue((fun session -> session.RuntimeDiagnosticsAsync()), ignore)
                    waitFor diagnostics
                    for line in diagnostics.GetAwaiter().GetResult() do eprintfn "%s" line
                    eprintfn "[browse-dom] unavailable: isolated VM document"
                | None ->
                    let microHead = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.MicrotaskQueueHead)
                    let microTail = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.MicrotaskQueueTail)
                    eprintfn "[browse-async] native=%s" (BrowserDomBridge.pendingWorkSummary())
                    eprintfn "[browse-microtasks] head=0x%X tail=0x%X" microHead microTail
                    eprintfn "[browse-dom] %s" (summarizeDom tab.DomRoot)
                    eprintfn "[browse-dom-probe] %s"
                        (match tryFindBodyProbe tab.DomRoot with | Some s -> s | None -> "<none>")

            if browseDomSummaryDebugEnabled then
                let tab = getActiveTab state
                if tab.VmDocument.IsSome then
                    eprintfn "[browse-dom-summary] unavailable: isolated VM document"
                else
                    eprintfn "[browse-dom-summary] %s" (summarizeDom tab.DomRoot)
                    eprintfn "[browse-body-probe] %s"
                        (match tryFindBodyProbe tab.DomRoot with | Some s -> s | None -> "<none>")
                let entries =
                    match vmSession tab with
                    | Some session -> session.NetworkDiagnostics
                    | None when tab.VmDocument.IsSome -> []
                    | None -> BrowserDomBridge.takeNetworkLog()
                let networkSummary =
                    entries
                    |> List.map (fun n -> sprintf "%d:%d:%d:%s" n.Id n.Status n.BodySize n.Url)
                    |> fun entries -> String.Join(" | ", entries)
                eprintfn "[browse-network-summary] %s" networkSummary

            // Render (sync mode ensures images are loaded during paint)
            let _fb0 = renderFrame "initial"
            logStage "renderFrameInitial"

            // Completion symbol: a single deterministic line emitted once the
            // screenshot is final. Reports webfont readiness so a caller (e.g. the
            // parity harness) can tell the capture is complete AND that requested
            // webfonts actually applied — applied=0 with requested>0 means the
            // render is showing system fallbacks, not the page's fonts.
            let facesRequested = System.Threading.Volatile.Read(&webFontsRequested.contents)
            let wfPending = System.Threading.Volatile.Read(&pendingWebFontLoads.contents)
            let facesRegistered, familiesApplied = Browser.FontCache.getWebFontStats()
            printfn "RENDER-COMPLETE webfonts facesRequested=%d facesRegistered=%d familiesApplied=%d pending=%d"
                facesRequested facesRegistered familiesApplied wfPending
            if facesRequested > 0 && familiesApplied = 0 then
                eprintfn "[browse] WARNING: %d webfont face(s) requested but no family applied — screenshot is using fallback fonts" facesRequested

            // BROWSE_DUMP_DOM=<file>: the live DOM after the page settled (what scripts made of it),
            // for comparing layout against the parsed source.
            match System.Environment.GetEnvironmentVariable "BROWSE_DUMP_DOM", (getActiveTab state).DomRoot with
            | path, _ when (getActiveTab state).VmDocument.IsSome && not (String.IsNullOrEmpty path) ->
                invalidOp "BROWSE_DUMP_DOM is not available for isolated VM documents"
            | path, Some domRoot when not (System.String.IsNullOrEmpty path) ->
                System.IO.File.WriteAllText(path, Browser.MutableDom.serializeOuterHTML domRoot)
                printfn "DOM written to %s" path
            | _ -> ()
            // BROWSE_GC_CENSUS=<file>: docs/GC-RENDERING-MEASUREMENT.md (measurement hook).
            match System.Environment.GetEnvironmentVariable "BROWSE_GC_CENSUS" with
            | null | "" -> ()
            | censusPath ->
                if (getActiveTab state).VmDocument.IsSome then
                    invalidOp "BROWSE_GC_CENSUS cannot inspect an isolated VM document"
                let tab = getActiveTab state
                // BROWSE_GC_CENSUS_LITE=1: a page too big to price the layout cache or to relayout.
                let lite = System.Environment.GetEnvironmentVariable "BROWSE_GC_CENSUS_LITE" = "1"
                let rec walkDom (n: Browser.MutableDom.DomNode) (acc: ResizeArray<Browser.MutableDom.DomNode>) =
                    acc.Add n
                    for c in n.children do walkDom c acc
                let nodes = ResizeArray<Browser.MutableDom.DomNode>()
                tab.DomRoot |> Option.iter (fun r -> walkDom r nodes)
                let elements = nodes |> Seq.filter (fun n -> match n.kind with Browser.MutableDom.ElementNode _ -> true | _ -> false) |> Seq.toArray
                let textNodes = nodes |> Seq.filter (fun n -> match n.kind with Browser.MutableDom.TextNode _ -> true | _ -> false) |> Seq.length
                let rec countBoxes (b: Browser.IncrementalLayout.MLayoutBox) (boxes: int64 ref) (texts: int64 ref) =
                    boxes.Value <- boxes.Value + 1L
                    if b.text.IsSome then texts.Value <- texts.Value + 1L
                    for c in b.children do countBoxes c boxes texts
                let boxes, texts = ref 0L, ref 0L
                tab.LayoutRoot |> Option.iter (fun b -> countBoxes b boxes texts)
                let mutable scrollAt = 0.0
                let repaintScroll (_: int) =
                    scrollAt <- (scrollAt + 120.0) % (max 1.0 (tab.ContentHeight - float height))
                    tab.ContentScrollY.Value <- scrollAt
                    markContentRepaintDirty tab
                    paintExistingLayout state height
                let restyle (count: int) (i: int) =
                    if elements.Length > 0 then
                        for k in 0 .. count - 1 do
                            Browser.MutableDom.markDirty elements.[(i * 7919 + k * 104729) % elements.Length]
                    tab.ContentDirty <- true
                    updateContent state width height
                GcMeasure.VmCensus.report censusPath url
                    [ "dom", (tab.DomRoot :> obj)
                      "stylesheet", (tab.Stylesheet :> obj)
                      "layout", (tab.LayoutRoot :> obj)
                      "layout-cache", (if lite then null else (tab.LayoutCache :> obj))
                      "layout-boxmap", (tab.LayoutBoxMap :> obj)
                      "display-list", (tab.ContentCmds :> obj)
                      "source-text", ([ tab.CurrentHtml; tab.CurrentCss ] :> obj) ]
                    [ "dom_nodes", int64 nodes.Count
                      "elements", int64 elements.Length
                      "text_nodes", int64 textNodes
                      "layout_boxes", boxes.Value
                      "text_boxes", texts.Value
                      "content_height", int64 tab.ContentHeight ]
                    [ "index-stylesheet", 3, (fun _ ->
                        Browser.Cascade.indexStylesheetWithOrigins tab.Stylesheet Browser.Cascade.documentUaRuleCount Browser.Cascade.documentUserRuleCount |> ignore)
                      "full-relayout", (if lite then 0 elif elements.Length > 5000 then 1 else 3), (fun _ ->
                        tab.LayoutCache <- Map.empty
                        tab.ContentDirty <- true
                        updateContent state width height)
                      "scroll-repaint", (if lite then 1 else 10), repaintScroll
                      "restyle-1-node", (if lite then 0 elif elements.Length > 5000 then 1 else 6), restyle 1
                      "restyle-20-nodes", (if lite then 0 elif elements.Length > 5000 then 1 else 6), restyle 20 ]
                    (fun () ->
                        let before = Js.Runtime.Context.readCtx (int Js.Runtime.Context.ContextOffsets.AllocPtr)
                                     - Js.Runtime.Context.readCtx (int Js.Runtime.Context.ContextOffsets.YoungFromBase)
                        int64 before, Js.Compile.Compile.forceMinorGcForTesting ())
                printfn "GC-CENSUS written to %s" censusPath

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
                let clicked = clickContentAtAsync state cx cy
                waitFor clicked
                if clicked.GetAwaiter().GetResult() then
                    updateContent state width height
                    renderFrame (sprintf "click-%.0f-%.0f" cx cy) |> ignore
                else
                    eprintfn "[browse] No link at click position"

        (controlServer :> System.IDisposable).Dispose()
        for KeyValue(_, tab) in state.Tabs do
            let session = vmSession tab
            closeVmTab tab
            session |> Option.iter (fun worker ->
                worker.Completion.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult() |> ignore)
        0

    // Smoke-test image decoding (Rbt.Image): --decode-test image.png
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
        with ex -> eprintfn "[image-decode] init failed: %s" ex.Message
        Browser.ImageService.setSyncMode true

        for i = 1 to argv.Length - 1 do
            let arg = argv.[i]
            let isHttp = Browser.UrlService.isHttpUrl arg
            let name =
                if isHttp then
                    try System.Uri(arg).Host with _ -> "page"
                else System.IO.Path.GetFileNameWithoutExtension(arg)
            let outPath = sprintf "/tmp/browser-%s.png" name
            try
                let baseUrl, html =
                    if isHttp then
                        arg, Browser.NetworkService.fetchString arg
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

    // Run JS file with baseline JIT: --baseline-run <file.js>
    elif argv.Length > 1 && argv.[0] = "--baseline-run" then
        Js.Program.main argv

    // Run Baseline V4 level sweep.
    elif argv.Length > 0 && argv.[0] = "--baseline-v4-sweep" then
        Js.Program.main argv

    // Run JS file: --run <file.js>
    elif argv.Length > 1 && argv.[0] = "--run" then
        Js.Program.main argv

    // Run JS level tests: --level N
    elif argv.Length > 1 && argv.[0] = "--level" then
        Js.Program.main argv

    else

    // Catch unrecognized flags starting with -- before treating as URL
    if argv.Length > 0 && argv.[0].StartsWith("--") then
        let knownFlags = [| "--test"; "--jsruntime-test"; "--jsruntime-reset-test"; "--sim-jsruntime-test"; "--chrome-jsruntime-test"; "--chrome-render-jsruntime-test"; "--webfont-async-test"; "--dombridge-jsruntime-test"; "--dombridge-reset-jsruntime-test"; "--storage-jsruntime-test"; "--webtest"; "--browse"; "--run"; "--baseline-run"; "--baseline"; "--baseline-v4"; "--baseline-level"; "--baseline-v4-level"; "--baseline-v4-all"; "--baseline-v4-sweep"; "--level" |]
        if not (knownFlags |> Array.exists (fun f -> argv.[0] = f)) then
            eprintfn "Error: Unknown flag '%s'" argv.[0]
            eprintfn "Known flags: %s" (String.concat ", " knownFlags)
            eprintfn "Usage: browser [--browse URL | --run file.js | --baseline --browse URL | URL]"
            exit 1

    let width = 1024
    let height = 768

    let state = createBrowserState width height
    if not App.EngineVm.isRequested then App.EngineProfiling.install()

    // Determine initial URL. Headful startup shows the window first, then lets
    // the window loop run the expensive navigation work.
    let initialUrl =
        if argv.Length > 0 then argv.[0] else ""

    let defaultHtml = "<html><body><h1>Hello, Browser!</h1><p>Welcome to the web browser.</p></body></html>"
    // With the VM and a URL to open, no welcome page: its document would take the spare worker
    // that the URL's navigation, a moment later, would otherwise find ready (it then started a
    // worker of its own, and the next spare comes only 5 s after a navigation).
    if not (App.EngineVm.isRequested && initialUrl <> "") then
        loadDocumentContent state "" defaultHtml

    // Create window
    let window = createWindow "Browser" width height
    state.WakeDriver <- fun () -> window.RequestRedraw()
    // Files dropped from another application go to the page (a VM document) as DropFiles.
    fileDropHandler <- fun x y paths ->
        let tab = getActiveTab state
        if tab.VmDocument.IsSome then
            let px, py = vmContentPoint state x y
            let files =
                paths |> List.choose (fun path ->
                    try
                        let info = IO.FileInfo path
                        if info.Exists && info.Length <= 64L * 1024L * 1024L then
                            Some (info.Name, App.Shell.Xdnd.mimeTypeOf info.Name, IO.File.ReadAllBytes path)
                        else None
                    with _ -> None)
            if not files.IsEmpty && py >= 0.0 then
                ignore (sendVmInput state tab (Browser.VmWire.DropFiles(px, py, files)))
    // Scripts read and write form control state (`input.value`, `checked`) through the DOM ring.
    Browser.DomCommandRing.formValueReader <- fun node ->
        Map.tryFind node.id (getActiveTab state).FormValues
    Browser.DomCommandRing.formValueWriter <- fun node value ->
        if Browser.FormDomService.isCheckboxNode node || Browser.FormDomService.isRadioNode node then setCheckboxValue state node (value = "true")
        else setFormValue state node.id value

    // Wire up chrome callbacks now that we have the state
    state.Callbacks <- makeChromeCallbacks state

    // Initialize storage early for preferences/bookmarks
    if state.Storage.IsNone then
        state.Storage <- Some (Storage.StorageEngine.init())
        Browser.NetworkService.setCookieJar (Storage.StorageEngine.getCookieJar state.Storage.Value)

    // Load preferences
    match state.Storage with
    | Some engine ->
        // Search engine
        match Storage.WebStorage.getPref engine.Preferences "search.engine" with
        | Some se ->
            state.Chrome.SearchEngine.Value <- se
            match state.Settings with
            | Some settings -> settings.SearchEngine.Value <- se
            | None -> ()
        | None -> ()

        // Proxy settings
        match state.Settings with
        | Some settings ->
            match Storage.WebStorage.getPref engine.Preferences "proxy.enabled" with
            | Some "true" -> settings.ProxyEnabled.Value <- true
            | _ -> ()
            match Storage.WebStorage.getPref engine.Preferences "proxy.type" with
            | Some t -> settings.ProxyType.Value <- t
            | None -> ()
            match Storage.WebStorage.getPref engine.Preferences "proxy.host" with
            | Some h -> settings.ProxyHost.Value <- h
            | None -> ()
            match Storage.WebStorage.getPref engine.Preferences "proxy.port" with
            | Some p -> settings.ProxyPort.Value <- p
            | None -> ()
            // Apply proxy if enabled
            if settings.ProxyEnabled.Value then
                applyProxySettings state
        | None -> ()

        // Adblock preference
        let adblockEnabled =
            match Storage.WebStorage.getPref engine.Preferences "adblock.enabled" with
            | Some "false" -> false
            | _ -> true
        match state.Settings with
        | Some settings -> settings.AdblockEnabled.Value <- adblockEnabled
        | None -> ()

        // Sync bookmark bar
        syncBookmarkBar state

        // Load adblock in background
        if adblockEnabled then
            let thread = Threading.Thread(fun () ->
                try
                    let ab = Browser.AdblockService.loadDefault()
                    state.Adblock <- Some ab
                    eprintfn "[adblock] Loaded: %d rules" ab.FilterSet.NetworkFilters.Length
                with ex ->
                    eprintfn "[adblock] Failed to load: %s" ex.Message)
            thread.IsBackground <- true
            thread.Name <- "AdblockLoader"
            thread.Start()
    | None -> ()

    // Start persistent image decoder worker
    let resourceReady () =
        state.DriverCompletions.Enqueue(fun () ->
            let tab = getActiveTab state
            if tab.VmDocument.IsNone then tab.ContentDirty <- true)
        window.RequestRedraw()
    Browser.ImageLoader.onResourceReady <- resourceReady
    try Platform.ImageDecode.init resourceReady
    with ex -> eprintfn "[image-decode] init failed: %s (image decode disabled)" ex.Message

    // Video sessions repaint through this callback once a decoder delivers frames (there is none yet).
    Platform.VideoDecode.init (fun () ->
        state.DriverCompletions.Enqueue(fun () ->
            let tab = getActiveTab state
            if tab.VmDocument.IsNone then markContentRepaintDirty tab)
        window.RequestRedraw())

    let mutable pendingNavigate : string option =
        if initialUrl <> "" then Some initialUrl else None
    let mutable deferInitialNavigate = initialUrl <> ""

    let runPendingNavigate () =
        if deferInitialNavigate then
            deferInitialNavigate <- false
            window.RequestRedraw()
        else
            match pendingNavigate with
            | Some nextUrl ->
                pendingNavigate <- None
                try
                    navigate state nextUrl
                with ex ->
                    eprintfn "Failed to load URL: %s - %s" nextUrl ex.Message
                    let fallback = "<html><body><h1>Failed to load</h1><p>" + ex.Message + "</p></body></html>"
                    loadDocumentContent state "" fallback
                (getActiveTab state).ContentDirty <- true
                window.RequestRedraw()
            | None -> ()

    // Control server for programmatic automation
    let controlServer = new App.ControlServer.ControlServer()
    let captureScreenshot viewportOnly =
        try
            let tab = getActiveTab state
            if viewportOnly && tab.PdfViewer.IsNone then
                // Content only, no chrome
                let contentH = state.Height - int (Chrome.currentHeight ())
                if tab.VmDocument.IsSome then
                    let view = state.Width, contentH, state.ZoomLevel, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
                    if tab.VmView <> Some view then tab.ContentDirty <- true
                if tab.ContentDirty then updateContent state state.Width contentH
                elif tab.ContentRepaintDirty then paintExistingLayout state contentH
                let scrollY = tab.ContentScrollY.Peek()
                let zoom = state.ZoomLevel
                let sim = App.Sim.SimWindow.SimWindow(state.Width, contentH)
                let canvasBg =
                    if tab.VmDocument.IsSome then tab.VmBackground
                    else tab.LayoutRoot |> Option.bind findCanvasBackground |> Option.defaultValue Color.white
                let fb = sim.RenderSingle(fun _ _ ->
                    let m = Matrix3x2.multiply (Matrix3x2.scale zoom zoom) (Matrix3x2.translate 0.0 (-scrollY))
                    [ Clear canvasBg; Group(m, 1.0, tab.ContentCmds) ])
                App.Sim.ImageCompare.writePngToBytes fb
            else
                // Full window with chrome
                let cmds = render state state.Width state.Height
                let sim = App.Sim.SimWindow.SimWindow(state.Width, state.Height)
                let fb = sim.RenderSingle(fun _ _ -> cmds)
                App.Sim.ImageCompare.writePngToBytes fb
        with ex ->
            eprintfn "[screenshot] EXCEPTION: %s" (ex.ToString())
            raise ex
    let afterReady capture =
        let completion = System.Threading.Tasks.TaskCompletionSource<byte[]>(
                            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
        let rec schedule () =
            let tab = getActiveTab state
            let width, height = state.Width, state.Height - int (Chrome.currentHeight ())
            let barrier = ensureVmFrameAsync state width height
            barrier.ContinueWith(Action<System.Threading.Tasks.Task>(fun finished ->
                state.DriverCompletions.Enqueue(fun () ->
                    if not (obj.ReferenceEquals(tab, getActiveTab state)) then
                        schedule()
                    elif finished.IsCanceled then
                        completion.TrySetCanceled() |> ignore
                    elif finished.IsFaulted then
                        completion.TrySetException(finished.Exception.GetBaseException()) |> ignore
                    else
                        let view = state.Width, state.Height - int (Chrome.currentHeight ()), state.ZoomLevel,
                                   tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
                        match tab.VmDocument with
                        | Some owner when tab.VmView <> Some view || not tab.VmFrameReady || owner.IsBusy -> schedule()
                        | _ ->
                            try completion.TrySetResult(capture()) |> ignore
                            with ex -> completion.TrySetException(ex) |> ignore)
                state.WakeDriver()), System.Threading.Tasks.TaskScheduler.Default) |> ignore
        schedule()
        completion.Task
    controlServer.ScreenshotProvider <- Some (fun viewportOnly ->
        if pendingNavigate.IsSome then
            deferInitialNavigate <- false
            runPendingNavigate()
        afterReady (fun () -> captureScreenshot viewportOnly))
    controlServer.NavigateHandler <- Some (fun nextUrl ->
        pendingNavigate <- None
        deferInitialNavigate <- false
        navigate state nextUrl
        window.RequestRedraw())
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
        let contentH = state.Height - int (Chrome.currentHeight ())
        (state.Width, contentH))
    controlServer.ClickHandler <- Some (fun (x, y) ->
        clickContentAtAsync state x y)
    controlServer.KeyPressHandler <- Some (fun key ->
        let tab = getActiveTab state
        if tab.VmDocument.IsSome then pressKeyInPageAsync state key
        else
            let keyDownAllowed = defaultArg (dispatchKeyToJs state "keydown" key state.CtrlDown state.ShiftDown) true
            let edited = if keyDownAllowed then applyTextInputEdit state key else false
            ignore (dispatchKeyToJs state "keyup" key state.CtrlDown state.ShiftDown)
            window.RequestRedraw()
            System.Threading.Tasks.Task.FromResult(keyDownAllowed || edited || tab.PageJsBridge.IsSome || Browser.SelectionService.hasEditFocus ()))
    controlServer.PointerHandler <- Some (fun (cmdId, x, y) ->
        let event =
            match cmdId with
            | 14 -> MouseMove(x, y)
            | 15 -> MouseButton(0, true, x, y)
            | 16 -> MouseButton(0, false, x, y)
            | 17 -> MouseLeave
            | _ -> invalidArg "cmdId" "Unknown pointer control command"
        state.LastVmInput <- None
        state.ControlPointerDispatch <- true
        try handleInput state window event
        finally state.ControlPointerDispatch <- false
        defaultArg state.LastVmInput System.Threading.Tasks.Task.CompletedTask)
    controlServer.ExitHandler <- Some (fun () -> window.Close())
    controlServer.OnCommandReceived <- Some (fun () -> window.RequestRedraw())
    controlServer.Start()

    // Some window backends coalesce or miss a single redraw request. Keep nudging
    // the loop while control commands are pending so FIFO responses are not stranded.
    let mutable controlPumpRunning = true
    let controlPumpThread =
        let thread = Threading.Thread(fun () ->
            while controlPumpRunning do
                if controlServer.HasPendingCommands
                   || (not App.EngineVm.isRequested
                       && (BrowserDomBridge.hasPendingWebSocketEvents()
                           || BrowserDomBridge.hasPendingFetches()
                           || BrowserDomBridge.hasPendingMediaEvents()
                           || BrowserDomBridge.hasDueTimers()
                           || BrowserDomBridge.hasTimerDueWithin 16)) then
                    try window.RequestRedraw() with _ -> ()
                Threading.Thread.Sleep(5))
        thread.IsBackground <- true
        thread.Name <- "BrowserControlPump"
        thread.Start()
        thread

    // Run
    printfn "Starting browser (%dx%d)" width height
    window.Run(
        (fun ev -> drainVmCompletions state; handleInput state window ev),
        (fun w h ->
            state.Width <- w
            state.Height <- h
            drainVmCompletions state
            controlServer.ProcessCommands()
            runPendingNavigate()
            // Sweep async completions into ring, run __tick() to dispatch
            let tab = getActiveTab state
            if tab.VmDocument.IsNone then
                App.EngineVm.activateDotNetWorld()
                let asyncChanged = BrowserDomBridge.sweepAsyncToRing()
                let shouldTickJs = asyncChanged || BrowserDomBridge.hasPendingWork()
                if shouldTickJs then
                    BrowserDomBridge.runTick()
                    BrowserDomBridge.flushAndCollectConsole() |> ignore
                    consumeBridgeMutationDirty tab |> ignore
                    processBridgeMessages tab |> ignore
                    syncDevTools state
            else
                ()
            // Tick CSS animations/transitions
            let animNow = animClock.Elapsed.TotalMilliseconds
            let tab = getActiveTab state
            let (hasActive, _, _) = Browser.Transition.tickAnimations tab.ActiveTransitions tab.ActiveAnimations animNow
            if hasActive then
                let requiresLayout = Browser.Transition.activeEffectsRequireLayout tab.ActiveTransitions tab.ActiveAnimations
                let transitionProps =
                    tab.ActiveTransitions
                    |> Seq.collect (fun t -> t.EndStyle.Transition |> Option.defaultValue [] |> Seq.map (fun tr -> tr.Property))
                    |> Seq.truncate 8
                    |> String.concat ","
                let layoutAnimNames =
                    tab.ActiveAnimations
                    |> Seq.filter (fun a -> a.RequiresLayout)
                    |> Seq.map (fun a -> a.AnimationName)
                    |> Seq.truncate 8
                    |> String.concat ","
                traceDirtySource (
                    sprintf
                        "activeEffects transitions=%d animations=%d requiresLayout=%b props=[%s] layoutAnimations=[%s]"
                        tab.ActiveTransitions.Count
                        tab.ActiveAnimations.Count
                        requiresLayout
                        transitionProps
                        layoutAnimNames)
                if requiresLayout then
                    tab.ContentDirty <- true
                else
                    markContentRepaintDirty tab
            // VIDEO: continuous repaint while any video is playing
            if Platform.VideoDecode.hasPlayingSession() then
                markContentRepaintDirty tab
                window.RequestRedraw()
            // Keep ticking while async work is pending (fetch, timers, websockets)
            if tab.VmDocument.IsNone && BrowserDomBridge.hasPendingWork() then
                window.RequestRedraw()
            render state w h))

    controlPumpRunning <- false
    try controlPumpThread.Join(100) |> ignore with _ -> ()
    (controlServer :> System.IDisposable).Dispose()
    for KeyValue(_, tab) in state.Tabs do
        closeVmTab tab
    0

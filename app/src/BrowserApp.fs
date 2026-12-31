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

module ShellControls = App.Shell.Controls
module Video = Platform.VideoDecode

let internal drawsVideoFrame (viewport: Rect) (pixels: Framebuffer) (commands: Cmd list) =
    let inline bounds (r: Rect) =
        struct (float r.Pos.X, float r.Pos.Y, float (r.Pos.X + r.Size.X), float (r.Pos.Y + r.Size.Y))
    let inline intersect (struct (ax, ay, bx, by)) (struct (cx, cy, dx, dy)) =
        struct (max ax cx, max ay cy, min bx dx, min by dy)
    let inline hasArea (struct (ax, ay, bx, by)) = ax < bx && ay < by
    let imageBounds (m: Matrix3x2) (r: Rect) =
        let p = Matrix3x2.transformVec2 m r.Pos
        let w, h = float r.Size.X, float r.Size.Y
        let xx, xy = w * m.M11, w * m.M12
        let yx, yy = h * m.M21, h * m.M22
        let x, y = float p.X, float p.Y
        struct (x + min 0.0 xx + min 0.0 yx, y + min 0.0 xy + min 0.0 yy,
                x + max 0.0 xx + max 0.0 yx, y + max 0.0 xy + max 0.0 yy)
    let clipBounds (m: Matrix3x2) path =
        let mutable left, top = Double.PositiveInfinity, Double.PositiveInfinity
        let mutable right, bottom = Double.NegativeInfinity, Double.NegativeInfinity
        for contour in Raster.flattenPath path do
            for x, y in contour do
                let sx = m.M11 * x + m.M21 * y + m.DX
                let sy = m.M12 * x + m.M22 * y + m.DY
                left <- min left sx
                top <- min top sy
                right <- max right sx
                bottom <- max bottom sy
        struct (left, top, right, bottom)
    // The browser's page clip is in window space; its child group applies scroll
    // and zoom. A media image in the document's display list can be wholly outside it.
    let rec visible m clip items =
        hasArea clip && (items |> List.exists (function
            | Cmd.DrawImage(source, _, dst, _) ->
                pixels.Px.Equals(source.Px) && dst.Size.X > 0.0<px> && dst.Size.Y > 0.0<px>
                && hasArea (intersect clip (imageBounds m dst))
            | Cmd.Blit(source, pos, opacity) ->
                opacity > 0.0 && pixels.Px.Equals(source.Px)
                && (let p = Matrix3x2.transformVec2 m pos
                    let x, y = float p.X, float p.Y
                    hasArea (intersect clip (struct (x, y, x + float source.W, y + float source.H))))
            | Cmd.Group(xform, opacity, nested) ->
                opacity > 0.0 && visible (Matrix3x2.multiply xform m) clip nested
            | Cmd.Clip(path, _, nested) ->
                visible m (intersect clip (clipBounds m path)) nested
            | Cmd.Filtered(_, nested)
            | Cmd.Blend(_, nested)
            | Cmd.AntiAlias(_, nested)
            | Cmd.Mask(_, nested)
            | Cmd.BackdropFilter(_, _, _, nested)
            | Cmd.SaveRestore nested -> visible m clip nested
            | _ -> false))
    visible Matrix3x2.identity (bounds viewport) commands

let private asyncDebugEnabled = Environment.GetEnvironmentVariable("JS_ASYNC_DEBUG") = "1"
let private browseDomSummaryDebugEnabled = Environment.GetEnvironmentVariable("BROWSER_DEBUG_DOM_SUMMARY") = "1"
let mutable private measurementShellEffects: ResizeArray<string> option = None
let private recordMeasurementEffect value =
    measurementShellEffects |> Option.iter (fun effects -> effects.Add value)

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

let private useGles = Environment.GetEnvironmentVariable("BROWSER_GLES") = "1"
let private softwareGles = useGles && Environment.GetEnvironmentVariable("LIBGL_ALWAYS_SOFTWARE") = "1"

module private GL =
    [<Runtime.InteropServices.DllImport("libGLESv2.so.2")>]
    extern nativeint glGetString(int name)

/// PNG export and SHM windows require CPU pixels. Wayland direct presentation
/// owns its own context and must never come through this readback path.
type private FrameRenderer(gles: bool) =
    let mutable context : (int * int * GlBackend.PersistentGlBackend) option = None
    let raster = if gles then None else Some (Raster.create())
    let destroy () =
        match context with
        | Some (_, _, gl) ->
            context <- None
            gl.Destroy()
        | None -> ()
    member _.Render(w, h, commands) =
        match raster with
        | Some backend -> Scene.render backend w h commands
        | None ->
            let gl =
                match context with
                | Some (width, height, gl) when width = w && height = h -> gl
                | _ ->
                    destroy ()
                    let gl = GlBackend.createPersistent w h
                    context <- Some (w, h, gl)
                    let info name = Runtime.InteropServices.Marshal.PtrToStringAnsi(GL.glGetString name)
                    eprintfn "[gles] %s; %s; readback %dx%d" (info 0x1F01) (info 0x1F02) w h
                    gl
            Scene.render gl.Backend w h commands |> ignore
            gl.Readback()
    interface IDisposable with
        member _.Dispose() = destroy ()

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
    let mutable dirty = 0
    let rec schedule () =
        window.SetTimeout(0, fun () ->
            Threading.Volatile.Write(&dirty, 0)
            try
                window.RequestRedraw()
            finally
                if Threading.Interlocked.Exchange(&dirty, 0) <> 0 then
                    schedule ()
                else
                    Threading.Volatile.Write(&posted, 0)
                    if Threading.Volatile.Read(&dirty) <> 0
                       && Threading.Interlocked.Exchange(&posted, 1) = 0 then
                        schedule ()) |> ignore
    { new IWindow with
        member _.Run(onInput, onRender) = window.Run(onInput, onRender)
        member _.RequestRedraw() =
            Threading.Volatile.Write(&dirty, 1)
            if Threading.Interlocked.Exchange(&posted, 1) = 0 then
                schedule ()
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
            // Rbt.Platform 0.1.0 selects its GBM/DMA-BUF presenter with this switch.
            if useGles then
                Environment.SetEnvironmentVariable("VIDTERM_GL_DIRECT", if softwareGles then "0" else "1")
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
// Per-tab state
// =============================================================================

type TabState = {
    SessionStorage: App.IndexedDbHost.SessionStorage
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
    mutable VmUnchangedPumps: int
    mutable VmWakeTimer: System.Threading.Timer option
    mutable VmRedirectsRemaining: int
    mutable VmConsoleHistory: (string * float) list
    mutable VmNetworkHistory: BrowserDomBridge.NetworkRecord list
    mutable VmTitle: string
    mutable VmBackground: Color
    mutable VmScrollbarWidth: float
    mutable VmScrollbarColor: (Color * Color) option
    /// The viewport used to generate ContentCmds, not the latest requested scroll.
    mutable VmView: (int * int * float * float * float) option
    mutable ContentScrollable: Browser.RendererBackend.ScrollableCmds
    mutable ContentCmds: Cmd list
    mutable ContentHeight: float
    mutable ContentWidth: float
    mutable ContentDirty: bool
    mutable CurrentHtml: string
    mutable History: NavigationHistory
    mutable PdfViewer: PdfViewer.ViewerState option
    mutable PdfFilename: string option
    ContentScrollX: Signal<float>
    ContentScrollY: Signal<float>
}

let private createTabState () : TabState = {
    SessionStorage = App.IndexedDbHost.SessionStorage()
    VmDocument = None
    VmGeneration = 0L
    VmFramePending = false
    VmFrameReady = false
    VmFrameCurrent = false
    VmFrameOps = -1L
    VmPumpPending = false
    VmWakeAt = Int64.MaxValue
    VmUnchangedPumps = 0
    VmWakeTimer = None
    VmRedirectsRemaining = 5
    VmConsoleHistory = []
    VmNetworkHistory = []
    VmTitle = ""
    VmBackground = Color.white
    VmScrollbarWidth = 0.0
    VmScrollbarColor = None
    VmView = None
    ContentScrollable = Browser.RendererBackend.emptyScrollableCmds
    ContentCmds = []
    ContentHeight = 0.0
    ContentWidth = 0.0
    ContentDirty = true
    CurrentHtml = ""
    History = NavigationHistory.empty
    PdfViewer = None
    PdfFilename = None
    ContentScrollX = signal 0.0
    ContentScrollY = signal 0.0
}

let private closeVmTab (tab: TabState) =
    tab.VmGeneration <- tab.VmGeneration + 1L
    tab.VmFrameCurrent <- false
    tab.VmView <- None
    tab.ContentScrollable <- Browser.RendererBackend.emptyScrollableCmds
    tab.ContentCmds <- []
    tab.VmWakeTimer |> Option.iter (fun timer -> timer.Dispose())
    tab.VmWakeTimer <- None
    tab.VmWakeAt <- Int64.MaxValue
    tab.VmUnchangedPumps <- 0
    tab.VmDocument |> Option.iter (fun owner -> owner.Dispose())
    tab.VmDocument <- None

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
    let panelBg = Color.rgb 32uy 32uy 32uy
    let tabBg = Color.rgb 40uy 40uy 40uy
    let tabActive = Color.rgb 53uy 53uy 53uy
    let tabText = Color.rgb 200uy 200uy 200uy
    let tabTextDim = Color.rgb 136uy 136uy 136uy
    let border = Color.rgb 58uy 58uy 58uy
    let logText = Color.rgb 204uy 204uy 204uy
    let warnText = Color.rgb 255uy 200uy 50uy
    let errorText = Color.rgb 255uy 100uy 100uy
    let urlText = Color.rgb 160uy 178uy 196uy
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
    let panelBg = Color.rgb 38uy 38uy 38uy
    let text = Color.rgb 220uy 220uy 220uy
    let textDim = Color.rgb 146uy 146uy 146uy
    let border = Color.rgb 58uy 58uy 58uy
    let buttonHover = Color.rgb 70uy 70uy 70uy

type BrowserFrame = {
    Root: Element
    Chrome: Element
    Settings: Element
    ContextMenu: Element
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
    mutable WakeDriver: unit -> unit
    DriverCompletions: System.Collections.Concurrent.ConcurrentQueue<unit -> unit>
}

/// Get the active tab state
let inline private getActiveTab (state: BrowserState) : TabState =
    state.Tabs.[state.ActiveTabId]

let private vmViewportHeight (state: BrowserState) =
    defaultArg state.VmContentHeightOverride
        (match state.ContentViewport with Some b -> int b.Height | None -> state.Height - int (Chrome.currentHeight state.Chrome))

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
        WakeDriver = ignore
        DriverCompletions = System.Collections.Concurrent.ConcurrentQueue()
    }

// =============================================================================
// Forward refs for functions defined later (needed due to F# order constraints)
// =============================================================================
let mutable private navigateVmRef : (BrowserState -> TabState -> int -> string -> unit) = fun _ _ _ _ -> ()
/// Navigates a VM tab with a POST (a form submission): URL, content type, body.
let mutable private submitVmRef : (BrowserState -> TabState -> string -> string -> string -> unit) = fun _ _ _ _ _ -> ()
let mutable private vmFetchApplyRef :
    (BrowserState -> TabState -> int64 -> BrowserDomBridge.NetworkRecord option -> byte[] -> string option -> string -> string option) =
    fun _ _ _ _ _ _ _ -> None

/// The page script of `--browse --dump-dom`: the DOM as indented lines, each element with its
/// computed display, visibility, opacity, position and overflow, its border box and style attribute.
let private domDumpScript = """(() => {
  const out = [];
  const short = (s, n) => { s = String(s).replace(/\s+/g, ' ').trim(); return s.length > n ? s.slice(0, n) + '...' : s; };
  const num = v => Math.round(v);
  // A budget below the worker's operation timeout (BROWSER_DUMP_BUDGET_MS, default 20 s); the summary line says where time went.
  const start = performance.now(), deadline = start + BUDGET_MS;
  let elements = 0, styleMs = 0, boxMs = 0, stopped = false;
  const walk = (node, depth, hidden) => {
    if (stopped) return;
    if (performance.now() > deadline) { stopped = true; out.push('... stopped at the budget'); return; }
    const pad = '  '.repeat(depth);
    if (node.nodeType === 3) {
      const t = short(node.data, 60);
      if (t) out.push(pad + JSON.stringify(t));
      return;
    }
    if (node.nodeType === 8 || node.nodeType === 10) return;
    if (node.nodeType === 1) {
      let line = pad + '<' + node.localName;
      if (node.localName === 'head') { out.push(line + ' (skipped)>'); return; }
      let display = '';
      try {
        if (node.id) line += '#' + node.id;
        const cls = node.getAttribute('class');
        if (cls) line += '.' + short(cls, 60).split(' ').join('.');
        if (node.hasAttribute('hidden')) line += ' [hidden]';
        if (node.localName.includes('-') && !customElements.get(node.localName)) line += ' [undefined-ce]';
        if (hidden) { out.push(line + ' (in display:none)>'); for (const c of node.childNodes) walk(c, depth + 1, true); return; }
        elements++;
        let t0 = performance.now();
        const cs = getComputedStyle(node);
        display = cs.display;
        styleMs += performance.now() - t0;
        line += ' d=' + display;
        if (cs.visibility !== 'visible') line += ' v=' + cs.visibility;
        if (cs.opacity !== '1') line += ' o=' + cs.opacity;
        if (cs.position !== 'static') line += ' pos=' + cs.position;
        if (cs.overflow && cs.overflow !== 'visible') line += ' ov=' + cs.overflow;
        t0 = performance.now();
        const r = node.getBoundingClientRect();
        boxMs += performance.now() - t0;
        line += ' ' + num(r.width) + 'x' + num(r.height) + '@' + num(r.left) + ',' + num(r.top);
        const st = node.getAttribute('style');
        if (st) line += ' style="' + short(st, 80) + '"';
      } catch (e) { line += ' !' + e; }
      out.push(line + '>');
      const none = hidden || display === 'none';
      if (node.shadowRoot) {
        out.push(pad + '  #shadow-root');
        for (const c of node.shadowRoot.childNodes) walk(c, depth + 2, none);
      }
      if (node.localName === 'script' || node.localName === 'style') return;
      for (const c of node.childNodes) walk(c, depth + 1, none);
      return;
    }
    for (const c of node.childNodes) walk(c, depth + 1, hidden);
  };
  walk(document.documentElement, 0, false);
  out.unshift('# elements=' + elements + ' total=' + num(performance.now() - start) + 'ms style=' + num(styleMs) +
              'ms boxes=' + num(boxMs) + 'ms' + (stopped ? ' (stopped)' : ''));
  return out.join('\n');
})()"""

/// What --dump-dom evaluates: BROWSER_DUMP_SCRIPT names a JS file whose completion value (a
/// string) is written instead of the DOM walk; BROWSER_DUMP_BUDGET_MS sets the walk's budget.
let private dumpScriptSource () =
    match System.Environment.GetEnvironmentVariable "BROWSER_DUMP_SCRIPT" with
    | null | "" ->
        let budget =
            match System.Int32.TryParse(System.Environment.GetEnvironmentVariable "BROWSER_DUMP_BUDGET_MS") with
            | true, ms when ms > 0 -> ms
            | _ -> 20000
        domDumpScript.Replace("BUDGET_MS", string budget)
    | path -> System.IO.File.ReadAllText path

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
let private processVmWindowCommandsCore (state: BrowserState) (tab: TabState) (document: App.EngineDocumentSession.Session) : bool =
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
    not commands.IsEmpty

let private processVmWindowCommands (state: BrowserState) (tab: TabState) (document: App.EngineDocumentSession.Session) =
    ignore (processVmWindowCommandsCore state tab document)

let mutable private measurementInputs: App.EngineVmInputs.ReplayInputs option = None
let mutable private measurementOps: Browser.DrawOp.DrawOp list option = None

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

let private resetPagePointer (state: BrowserState) =
    state.VmPointerDown <- false
    state.VmPointerInside <- false
    state.RootScrollDrag <- None
    state.HoveredLink.Value <- ""

let private sameOriginResetMode () =
    match Environment.GetEnvironmentVariable "BROWSER_VM_SAME_ORIGIN_RESET" with
    | null | "" -> "fallback"
    | v -> v.Trim().ToLowerInvariant()

let private sameOriginHttp (a: string) (b: string) =
    match Uri.TryCreate(a, UriKind.Absolute), Uri.TryCreate(b, UriKind.Absolute) with
    | (true, ua), (true, ub) ->
        (ua.Scheme = "http" || ua.Scheme = "https")
        && String.Equals(ua.Scheme, ub.Scheme, StringComparison.OrdinalIgnoreCase)
        && String.Equals(ua.IdnHost, ub.IdnHost, StringComparison.OrdinalIgnoreCase)
        && ua.Port = ub.Port
    | _ -> false

/// The VM owns the live DOM, stylesheet, and layout; the shell keeps only source
/// bytes, opaque document ownership, and decoded display commands.
let private loadDocumentContentWithFetch (state: BrowserState) (tab: TabState) (baseUrl: string) (html: string)
        (navigationType: int)
        (fetch: (string * (Threading.CancellationToken -> Threading.Tasks.Task<int * byte[] * string option * string>)) option) =
    if isActiveTab state tab then resetPagePointer state
    tab.VmGeneration <- tab.VmGeneration + 1L
    let generation = tab.VmGeneration
    let width = float state.Width
    let height = float (vmViewportHeight state)
    let scale = state.ZoomLevel
    let inputs = measurementInputs
    // A launch grant is consumed on the driver thread by the initial navigation.
    // Script-created tabs and later navigations do not inherit it.
    let longWasmTest = state.LongWasmTestOnNextDocument
    let coldWasm = state.ColdWasmOnNextDocument
    state.ColdWasmOnNextDocument <- None
    state.LongWasmTestOnNextDocument <- false
    let resetMode = sameOriginResetMode ()
    let reusableOwner =
        match fetch, tab.VmDocument with
        | None, Some owner when
            resetMode <> "off"
            && not longWasmTest
            && coldWasm.IsNone
            && inputs.IsNone
            && (resetMode = "always"
                || App.EngineProcessSupervisor.isConstrainedMemory ()
                || not (App.EngineProcessSupervisor.Spare.hasReady ())) ->
            match owner.Ownership with
            | App.EngineDocumentCoordinator.Live session
                when sameOriginHttp session.CurrentUrl baseUrl ->
                Some owner
            | _ -> None
        | _ -> None
    // Drop translated image references before releasing or resetting their native owner.
    tab.ContentScrollable <- Browser.RendererBackend.emptyScrollableCmds
    tab.ContentCmds <- []
    tab.VmWakeTimer |> Option.iter (fun timer -> timer.Change(Threading.Timeout.Infinite, Threading.Timeout.Infinite) |> ignore)
    if reusableOwner.IsNone then
        tab.VmDocument |> Option.iter (fun previous -> previous.Dispose())
    tab.VmConsoleHistory <- []
    tab.VmNetworkHistory <- []
    tab.VmTitle <- ""
    tab.VmBackground <- Color.white
    tab.VmScrollbarWidth <- 0.0
    tab.VmScrollbarColor <- None
    tab.VmView <- None
    tab.VmFramePending <- false
    tab.VmFrameReady <- false
    tab.VmFrameCurrent <- false
    tab.VmPumpPending <- false
    tab.VmWakeAt <- Int64.MaxValue
    tab.ContentHeight <- 0.0
    tab.ContentWidth <- 0.0
    tab.ContentDirty <- true
    tab.CurrentHtml <- html
    tab.PdfViewer <- None
    tab.PdfFilename <- None
    tab.ContentScrollX.Value <- 0.0
    tab.ContentScrollY.Value <- 0.0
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
            if tab.VmGeneration = generation then
                tab.ContentDirty <- true
                tab.VmWakeAt <- 0L
            state.WakeDriver()
    let onFailure (ex: exn) =
        if tab.VmGeneration = generation then
            tab.VmView <- None
            tab.ContentScrollable <- Browser.RendererBackend.emptyScrollableCmds
            let font = Font.regular ()
            tab.ContentCmds <- [ DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 ("Document failed: " + ex.Message), Solid Color.red) ]
            tab.VmTitle <- "Document failed: " + ex.Message
            tab.VmFrameReady <- false
            tab.ContentDirty <- false
            if isActiveTab state tab then state.Chrome.IsLoading.Value <- false
            eprintfn "[engine-vm] %s: %s" baseUrl ex.Message
            if Environment.GetEnvironmentVariable("BROWSER_VM_TRACE") = "1" then eprintfn "[engine-vm] %O" ex
            state.WakeDriver()
    let startFreshOwner () =
        let ownerReady = Threading.Tasks.TaskCompletionSource<App.EngineDocumentCoordinator.Coordinator>(
                            Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
        let start () = task {
            let! owner = ownerReady.Task
            match fetch with
            | None ->
                return! App.EngineDocumentSession.Session.StartInTabAsync(Some tab.SessionStorage, baseUrl, html, width, height, scale, ?inputs = inputs, longWasmTest = longWasmTest, ?coldWasm = coldWasm, navigationType = navigationType)
            | Some (methodName, fetch) ->
                let startTime = Diagnostics.Stopwatch.GetTimestamp()
                let! status, bytes, contentType, effectiveUrl = fetch owner.CancellationToken
                let network =
                    if Browser.UrlService.isHttpUrl effectiveUrl then
                        let toMs (ticks: int64) = float ticks / float Diagnostics.Stopwatch.Frequency * 1000.0
                        let entry: BrowserDomBridge.NetworkRecord =
                            // Worker-side request IDs are positive; zero is the navigation.
                            { Id = 0; Url = effectiveUrl; Method = methodName; Status = status; BodySize = bytes.Length
                              StartTime = toMs startTime; EndTime = Some (toMs (Diagnostics.Stopwatch.GetTimestamp())) }
                        Some entry
                    else None
                let mutable fetchedHtml = None
                do! owner.OnDriverAsync(fun () ->
                    fetchedHtml <- vmFetchApplyRef state tab generation network bytes contentType effectiveUrl)
                match fetchedHtml with
                | Some source ->
                    return! App.EngineDocumentSession.Session.StartInTabAsync(Some tab.SessionStorage, effectiveUrl, source, width, height, scale, ?inputs = inputs, longWasmTest = longWasmTest, ?coldWasm = coldWasm, navigationType = navigationType)
                | None -> return raise (OperationCanceledException("Document navigation replaced by a shell document"))
        }
        let owner =
            new App.EngineDocumentCoordinator.Coordinator(start, (fun () -> state.WakeDriver()),
                onLive, onFailure, (fun () -> state.WakeDriver()))
        tab.VmDocument <- Some owner
        ownerReady.SetResult owner
        state.WakeDriver()
    match reusableOwner with
    | Some owner ->
        let resetTask =
            owner.Enqueue(
                (fun session -> task {
                    try
                        do! session.ResetAsync(baseUrl, html, width, height, scale, navigationType = navigationType)
                        return Ok ()
                    with ex ->
                        return Error ex
                }),
                (fun result ->
                    if tab.VmGeneration = generation then
                        match result with
                        | Ok () ->
                            match owner.Ownership with
                            | App.EngineDocumentCoordinator.Live session -> onLive session
                            | _ -> startFreshOwner ()
                        | Error _ ->
                            owner.Dispose()
                            startFreshOwner ()))
        resetTask.ContinueWith(System.Action<Threading.Tasks.Task<Result<unit, exn>>>(fun t ->
            if t.IsFaulted then
                t.Exception |> ignore
                state.DriverCompletions.Enqueue(fun () ->
                    if tab.VmGeneration = generation
                       && (match tab.VmDocument with Some cur -> Object.ReferenceEquals(cur, owner) | None -> false) then
                        owner.Dispose()
                        startFreshOwner ())
                state.WakeDriver()), Threading.Tasks.TaskScheduler.Default) |> ignore
        state.WakeDriver()
    | None ->
        startFreshOwner ()

let private loadDocumentContent state baseUrl html =
    loadDocumentContentWithFetch state (getActiveTab state) baseUrl html 0 None

let private loadPdfIntoTab (state: BrowserState) (tab: TabState) (url: string) (bytes: byte[]) =
    if isActiveTab state tab then resetPagePointer state
    closeVmTab tab
    tab.VmTitle <- ""
    tab.VmBackground <- Color.white
    try
        tab.ContentHeight <- 0.0
        tab.CurrentHtml <- ""
        tab.ContentScrollX.Value <- 0.0
        tab.ContentScrollY.Value <- 0.0
        let doc = Pdf.openData bytes
        tab.PdfViewer <- Some (PdfViewer.createState doc)
        tab.PdfFilename <-
            try
                Some (IO.Path.GetFileName(System.Uri(url).LocalPath))
            with _ ->
                Some (IO.Path.GetFileName(url))
        tab.ContentDirty <- true
    with ex ->
        eprintfn "PDF load error: %s" ex.Message
        tab.ContentScrollable <- Browser.RendererBackend.emptyScrollableCmds
        let font = Font.regular ()
        tab.ContentCmds <- [ DrawGlyphs(vec2 20.0 40.0, Text.layout font 16.0 ("Failed to load PDF: " + ex.Message), Solid Color.red) ]
        tab.ContentDirty <- false

/// The last VM frame was ready at this view and nothing has run in the document since (no
/// operation queued or running): the document would paint the same display list, which the
/// content commands already hold, so a repaint needs no call into it.
let private vmFrameCurrentAt (state: BrowserState) (tab: TabState) (owner: App.EngineDocumentCoordinator.Coordinator) width height =
    let view = width, height, state.ZoomLevel, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
    tab.VmFrameCurrent && tab.VmView = Some view && not owner.IsBusy && not tab.ContentDirty

let private copyCmdBufSlice (slice: Browser.VmWire.CmdBufSlice) : Browser.VmWire.CmdBufSlice =
    let copy = Array.zeroCreate<byte> slice.SlotLength
    if slice.SlotLength > 0 then
        System.Buffer.BlockCopy(slice.Bytes, slice.SlotOffset, copy, 0, slice.SlotLength)
    { slice with Bytes = copy; SlotOffset = 0 }

let private commitVmFrameCore (state: BrowserState) (tab: TabState) generation
                              (width, height, zoom, scrollX, scrollY) (frame: App.EngineVm.Frame) (translateDisplayList: bool) =
    if tab.VmGeneration = generation then
        let sessionOpt = vmSession tab
        let resolveImage =
            match sessionOpt with
            | Some session -> session.ResolveImage
            | None -> fun _ -> null
        let prevView = tab.VmView
        let prevHeight = tab.ContentHeight
        let prevWidth = tab.ContentWidth
        let prevScrollX = tab.ContentScrollX.Peek()
        let prevScrollY = tab.ContentScrollY.Peek()
        let prevBg = tab.VmBackground
        let prevScrollbarWidth = tab.VmScrollbarWidth
        let prevScrollbarColor = tab.VmScrollbarColor
        let prevTitle = tab.VmTitle
        let prevReady = tab.VmFrameReady
        tab.VmWakeAt <- Int64.MaxValue
        if frame.OpsUnchanged && frame.Ready then
            tab.VmUnchangedPumps <- min 1000 (tab.VmUnchangedPumps + 1)
        else
            tab.VmUnchangedPumps <- 0
        if measurementInputs.IsSome then
            measurementOps <-
                match frame.CmdBuf with
                | Some slice -> Some (Browser.VmWire.decodeDrawOpsFromCmdBuf slice resolveImage)
                | None -> Some frame.Ops
        let zoomChanged =
            match prevView with
            | Some (_, _, oldZoom, _, _) -> oldZoom <> zoom
            | None -> true
        let nextView = Some (width, height, zoom, scrollX, scrollY)
        tab.VmView <- nextView
        let prevScrollable = if not zoomChanged then Some tab.ContentScrollable else None
        let mutable translated = false
        if translateDisplayList then
            if zoomChanged || not frame.OpsUnchanged then
                translated <- true
                tab.ContentScrollable <-
                    App.EngineAttribution.time "detail.ui.translate" (fun () ->
                        match frame.CmdBuf with
                        | Some slice ->
                            Browser.RenderService.translateScrollableFromCmdBufWithPrev prevScrollable zoom slice resolveImage
                        | None ->
                            Browser.RenderService.translateScrollableWithPrev prevScrollable zoom frame.Ops)
            tab.ContentCmds <- Browser.RenderService.resolveForComposition (scrollX / zoom) (scrollY / zoom) tab.ContentScrollable
        tab.ContentHeight <- max (float height / zoom) frame.ContentHeight
        tab.ContentWidth <- max (float width / zoom) frame.ContentWidth
        if frame.Ready && state.Width = width && vmViewportHeight state = height && state.ZoomLevel = zoom then
            // A resize or reflow can shorten the scroll range. Ask the VM for the
            // clamped view rather than clamping only the host's paint transform.
            if tab.ContentScrollX.Peek() = scrollX then
                tab.ContentScrollX.Value <- max 0.0 (min (tab.ContentWidth * zoom - float width) scrollX)
            if tab.ContentScrollY.Peek() = scrollY then
                tab.ContentScrollY.Value <- max 0.0 (min (tab.ContentHeight * zoom - float height) scrollY)
        let nextBg = { R = frame.Background.R; G = frame.Background.G
                       B = frame.Background.B; A = frame.Background.A }
        let nextScrollbarColor =
            frame.ScrollbarColor |> Option.map (fun (thumb, track) ->
                ({ R = thumb.R; G = thumb.G; B = thumb.B; A = thumb.A },
                 { R = track.R; G = track.G; B = track.B; A = track.A }))
        tab.VmBackground <- nextBg
        tab.VmScrollbarWidth <- frame.ScrollbarWidth
        tab.VmScrollbarColor <- nextScrollbarColor
        tab.VmTitle <- frame.Title
        tab.VmFrameReady <- frame.Ready
        tab.VmFrameCurrent <- frame.Ready
        tab.VmFrameOps <- (match tab.VmDocument with Some owner -> owner.Started | None -> -1L)
        if not frame.Ready then tab.ContentDirty <- true
        let hadCommands =
            match sessionOpt with
            | Some session -> processVmWindowCommandsCore state tab session
            | None -> false
        let changed =
            translated
            || not frame.Ready
            || not frame.OpsUnchanged
            || zoomChanged
            || prevView <> nextView
            || prevReady <> frame.Ready
            || prevHeight <> tab.ContentHeight
            || prevWidth <> tab.ContentWidth
            || prevScrollX <> tab.ContentScrollX.Peek()
            || prevScrollY <> tab.ContentScrollY.Peek()
            || prevBg <> nextBg
            || prevScrollbarWidth <> frame.ScrollbarWidth
            || prevScrollbarColor <> nextScrollbarColor
            || prevTitle <> frame.Title
            || hadCommands
        if changed then state.WakeDriver()

let private commitVmFrame (state: BrowserState) (tab: TabState) generation view (frame: App.EngineVm.Frame) =
    commitVmFrameCore state tab generation view frame true

/// Commit a frame that came back with a turn or an input. It was rendered after everything the
/// document ran before it (operations run in order), so it answers a redraw asked for by those
/// (an earlier clock advance, a turn); what the commit itself brings (a frame not ready, window
/// commands) asks again.
let private commitFoldedVmFrame (state: BrowserState) (tab: TabState) generation view (frame: App.EngineVm.Frame) =
    if tab.VmGeneration = generation then
        tab.ContentDirty <- false
    commitVmFrame state tab generation view frame

let private queueVmFrame (state: BrowserState) (tab: TabState) (width: int) (height: int)
                         (after: App.EngineVm.Frame -> unit) =
    let owner = tab.VmDocument.Value
    let generation = tab.VmGeneration
    let zoom = state.ZoomLevel
    let scrollX, scrollY = tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
    let view = width, height, zoom, scrollX, scrollY
    owner.EnqueueCoalesced(
        "frame",
        true,
        (fun session -> session.FrameAsync(float width / zoom, float height / zoom, zoom,
                                           scrollX / zoom, scrollY / zoom)),
        (fun frame ->
            commitVmFrame state tab generation view frame
            if tab.VmGeneration = generation then after frame),
        onSuperseded = (fun frame ->
            if tab.VmGeneration = generation then after frame))

/// How long a document may take to produce its ready frame (30 s; BROWSER_DOCUMENT_TIMEOUT_S
/// raises it, as it does each document operation's timeout).
let private readyFrameLimitMs =
    match Environment.GetEnvironmentVariable "BROWSER_DOCUMENT_TIMEOUT_S" with
    | null | "" -> 30000L
    | text ->
        match Double.TryParse(text, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
        | true, seconds when seconds > 30.0 -> int64 (seconds * 1000.0)
        | _ -> 30000L

let private traceReadyFrames = Environment.GetEnvironmentVariable "BROWSER_TRACE_BROWSE_TIMING" = "1"

/// Keep the operation's queue position while the driver commits intermediate
/// frames and effects; no later input can pass its viewport barrier.
let private readyVmView (state: BrowserState) (tab: TabState)
                        (owner: App.EngineDocumentCoordinator.Coordinator)
                        generation (width, height, zoom, scrollX, scrollY as view)
                        (session: App.EngineDocumentSession.Session) = task {
    let clock = Diagnostics.Stopwatch.StartNew()
    let mutable ready = false
    let mutable drainedPostViewportWork = false
    let mutable lastTranslatedAtMs = -1000L
    let mutable pendingOps = None
    let mutable pendingCmdBuf : Browser.VmWire.CmdBufSlice option = None
    let mutable pumpedSinceFrame = false
    let mutable finalFrameUsed = false
    let mutable hasCommittedFrame = false
    let mutable readySettleState : App.BrowseWaitPolicy.ReadySettleState option = None
    let isHeadless = state.VmContentHeightOverride.IsSome
    let observeReadyFrame (frame: App.EngineVm.Frame) : App.BrowseWaitPolicy.ReadySettleObservation =
        let mutable hasInFlight = false
        let mutable completedCount = 0
        let mutable totalBytes = 0L
        let networkEntries = session.NetworkDiagnostics
        for entry in networkEntries do
            if entry.EndTime.IsNone then hasInFlight <- true
            else completedCount <- completedCount + 1
            totalBytes <- totalBytes + int64 entry.BodySize
        { FrameReady = frame.Ready
          HasPendingWork = session.HasPendingWork
          NextWakeDelayMs = session.NextWakeDelayMs
          HasInFlightNetwork = hasInFlight
          HasInFlightHostLoads = App.EngineVmHost.hasAnyPendingLiveResourceLoads ()
          NetworkCount = networkEntries.Length
          NetworkCompletedCount = completedCount
          NetworkTotalBytes = totalBytes
          WorkVersion = owner.WorkVersion
          Width = frame.ContentWidth
          Height = frame.ContentHeight
          OpsCount = if frame.CmdBuf.IsSome then frame.CmdBufOpCount else frame.Ops.Length
          Title = frame.Title }
    while not ready && tab.VmGeneration = generation do
        if clock.ElapsedMilliseconds > readyFrameLimitMs then
            if pumpedSinceFrame && not finalFrameUsed then
                finalFrameUsed <- true
            elif isHeadless && hasCommittedFrame then
                ready <- true
            else
                raise (TimeoutException("Document did not produce a ready frame"))
        if not ready then
            pumpedSinceFrame <- false
            let frameStart = clock.ElapsedMilliseconds
            let! frame = session.FrameAsync(float width / zoom, float height / zoom, zoom,
                                            scrollX / zoom, scrollY / zoom)
            if traceReadyFrames then
                eprintfn "[browse-timing] readyFrame.frame=%dms at=%dms" (clock.ElapsedMilliseconds - frameStart) frameStart
            let nowMs = clock.ElapsedMilliseconds
            let obs = observeReadyFrame frame
            let nextSettleState =
                match readySettleState with
                | None -> App.BrowseWaitPolicy.initReadySettleState nowMs obs
                | Some prev -> App.BrowseWaitPolicy.advanceReadySettleState prev nowMs obs
            readySettleState <- Some nextSettleState
            let steadySettle =
                not frame.Ready
                && App.BrowseWaitPolicy.shouldSettleUnreadyFrame isHeadless nowMs nextSettleState
            let forceHeadlessFinal = isHeadless && finalFrameUsed && not frame.Ready
            let shouldTranslate =
                frame.Ready
                || steadySettle
                || forceHeadlessFinal
                || (state.VmContentHeightOverride.IsNone && (lastTranslatedAtMs < 0L || (nowMs - lastTranslatedAtMs) >= 150L))
            let commitFrame =
                if shouldTranslate then
                    lastTranslatedAtMs <- nowMs
                    if not frame.OpsUnchanged then
                        pendingOps <- None
                        pendingCmdBuf <- None
                        frame
                    else
                        match pendingCmdBuf with
                        | Some slice ->
                            pendingCmdBuf <- None
                            pendingOps <- None
                            { frame with CmdBuf = Some slice; CmdBufOpCount = slice.RootOpCount; OpsUnchanged = false }
                        | None ->
                            match pendingOps with
                            | Some ops ->
                                pendingOps <- None
                                { frame with Ops = ops; OpsUnchanged = false }
                            | None -> frame
                else
                    if not frame.OpsUnchanged then
                        match frame.CmdBuf with
                        | Some slice ->
                            pendingCmdBuf <- Some (copyCmdBufSlice slice)
                            pendingOps <- None
                        | None ->
                            pendingOps <- Some frame.Ops
                            pendingCmdBuf <- None
                    frame
            do! owner.OnDriverAsync(fun () ->
                commitVmFrameCore state tab generation view commitFrame shouldTranslate
                if (steadySettle || forceHeadlessFinal) && tab.VmGeneration = generation then
                    tab.VmFrameCurrent <- true
                    tab.VmFrameReady <- true
                    tab.ContentDirty <- false)
            hasCommittedFrame <- true
            ready <- frame.Ready || steadySettle || forceHeadlessFinal
            let wakeDelay = session.NextWakeDelayMs
            let hasImmediatePostFrameWork =
                session.HasPendingWork || (wakeDelay >= 0 && wakeDelay <= 20)
            if frame.Ready && not drainedPostViewportWork && hasImmediatePostFrameWork && not finalFrameUsed && clock.ElapsedMilliseconds <= readyFrameLimitMs then
                drainedPostViewportWork <- true
                ready <- false
            elif steadySettle && traceReadyFrames then
                eprintfn "[browse-timing] readyFrame.steadySettle at=%dms steadyFrames=%d workIdleFrames=%d"
                    nowMs nextSettleState.SteadyFrames nextSettleState.WorkIdleFrames
            if not ready then
                if not session.HasPendingWork && wakeDelay > 0 && wakeDelay <= 20 && clock.ElapsedMilliseconds < readyFrameLimitMs then
                    do! System.Threading.Tasks.Task.Delay(min 20 wakeDelay)
                elif not frame.Ready && not session.HasPendingWork && wakeDelay > 20 && wakeDelay <= 50 && clock.ElapsedMilliseconds < readyFrameLimitMs then
                    let remaining = max 1L (readyFrameLimitMs - clock.ElapsedMilliseconds)
                    do! System.Threading.Tasks.Task.Delay(int (min (int64 wakeDelay) (min 50L remaining)))
                if frame.Ready then
                    // Frame was already ready; drain only a brief burst for immediate post-viewport
                    // callbacks without spinning on continuous rAF loops.
                    do! session.PumpBurstAsync(
                        App.BrowseWaitPolicy.postViewportDrainMaxTurns,
                        App.BrowseWaitPolicy.postViewportDrainMaxMs)
                    pumpedSinceFrame <- true
                    do! owner.OnDriverAsync(fun () ->
                        if tab.VmGeneration = generation then processVmWindowCommands state tab session)
                else
                    // Coalesce ready turns before paying for another layout. Keep every
                    // script checkpoint and driver handoff, and bound the burst so a
                    // busy page cannot starve image settlement or viewport updates.
                    let started = clock.ElapsedMilliseconds
                    let frameDuration = nowMs - frameStart
                    let baseWindowMs = App.BrowseWaitPolicy.unreadyFramePumpWindowMs session.HasPendingWork frameDuration
                    let windowMs =
                        if state.VmContentHeightOverride.IsSome && session.HasPendingWork && frameDuration >= 200L then
                            min 4500L (max baseWindowMs (frameDuration * 3L))
                        else baseWindowMs
                    let nextFrame = min readyFrameLimitMs (started + windowMs)
                    let mutable pump = not finalFrameUsed && tab.VmGeneration = generation && started < nextFrame
                    let mutable needsPump = true
                    while pump do
                        if needsPump || session.HasPendingWork || session.NextWakeDelayMs = 0 then
                            let sliceMs = App.BrowseWaitPolicy.unreadyFramePumpSliceMs (nextFrame - clock.ElapsedMilliseconds)
                            do! session.PumpBurstAsync(App.BrowseWaitPolicy.unreadyPumpSliceTurns, sliceMs)
                            needsPump <- false
                            pumpedSinceFrame <- true
                            do! owner.OnDriverAsync(fun () ->
                                if tab.VmGeneration = generation then processVmWindowCommands state tab session)
                        let workVerBefore = owner.WorkVersion
                        let mutable dueTimer = false
                        if tab.VmGeneration = generation && not session.HasPendingWork && clock.ElapsedMilliseconds < nextFrame then
                            let delayed = App.EngineAttribution.now ()
                            let remaining = max 1L (nextFrame - clock.ElapsedMilliseconds)
                            let wd = session.NextWakeDelayMs
                            let cap = if frameDuration >= 100L then min 50L remaining else min 16L remaining
                            let pollDelayMs =
                                if wd > 0 then int (max 1L (min cap (int64 wd)))
                                else int (max 1L cap)
                            do! System.Threading.Tasks.Task.Delay(pollDelayMs)
                            App.EngineAttribution.parent.Interval("coord.ready-poll-delay", delayed, App.EngineAttribution.now ())
                            if wd > 0 && wd <= pollDelayMs then dueTimer <- true
                        let workArrived = owner.WorkVersion <> workVerBefore
                        if workArrived || dueTimer then needsPump <- true
                        pump <-
                            tab.VmGeneration = generation
                            && clock.ElapsedMilliseconds < nextFrame
                            && (session.HasPendingWork
                                || session.NextWakeDelayMs = 0
                                || workArrived
                                || dueTimer
                                || (frameDuration >= 100L && not session.HasPendingWork && App.EngineVmHost.hasAnyPendingLiveResourceLoads ()))
                    if needsPump && tab.VmGeneration = generation && clock.ElapsedMilliseconds < readyFrameLimitMs then
                        do! session.PumpBurstAsync(App.BrowseWaitPolicy.unreadyPumpSliceTurns, 50)
                        pumpedSinceFrame <- true
                        do! owner.OnDriverAsync(fun () ->
                            if tab.VmGeneration = generation then processVmWindowCommands state tab session)
}

/// Queue a new document frame, or resize the shell's PDF viewer.
let private updateContent (state: BrowserState) (width: int) (height: int) =
    let tab = getActiveTab state
    match tab.VmDocument with
    | Some owner ->
        match owner.Ownership with
        | App.EngineDocumentCoordinator.Opening
        | App.EngineDocumentCoordinator.Live _ when not tab.VmFramePending || owner.HasQueuedTail("frame") ->
            tab.ContentDirty <- false
            tab.VmFramePending <- true
            queueVmFrame state tab width height (fun _ -> tab.VmFramePending <- false) |> ignore
        | App.EngineDocumentCoordinator.Failed _ | App.EngineDocumentCoordinator.Closing ->
            tab.ContentDirty <- false
        | _ -> ()
    | None ->
        tab.PdfViewer |> Option.iter (fun viewer ->
            viewer.ViewportWidth.Value <- float width
            viewer.ViewportHeight.Value <- float height)
        tab.ContentDirty <- false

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
        tab.VmPumpPending <- true
        // A turn is followed by a frame. For the tab on screen it comes in the same call, at the
        // view of the moment the turn was queued; a view that changed since asks for another.
        let width, height, zoom = state.Width, vmViewportHeight state, state.ZoomLevel
        let scrollX, scrollY = tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
        let view = width, height, zoom, scrollX, scrollY
        let withFrame = isActiveTab state tab
        owner.EnqueueCoalesced(
            "pump",
            true,
            (fun session -> task {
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
                        state.WakeDriver()),
            onSuperseded = (fun _ ->
                if tab.VmGeneration = generation then
                    tab.VmPumpPending <- false)) :> System.Threading.Tasks.Task

/// Drain every tab, including background tabs, on the driver thread.
let private drainVmCompletionsCore (allowAutoPump: bool) (state: BrowserState) =
    let mutable action = Unchecked.defaultof<unit -> unit>
    while state.DriverCompletions.TryDequeue(&action) do action()
    for KeyValue(_, tab) in state.Tabs do
        match tab.VmDocument with
        | None -> ()
        | Some owner ->
            owner.Drain()
            vmSession tab |> Option.iter (collectVmDiagnostics state tab)
            if allowAutoPump then
                match vmSession tab with
                | Some session when measurementInputs.IsNone ->
                    let now = Environment.TickCount64
                    let hasWork = owner.TakeWork()
                    let hasPending = session.HasPendingWork
                    let nextDelay =
                        let timerDelay = session.NextWakeDelayMs
                        let animRem = if isActiveTab state tab then session.FiniteAnimationRemainingMs else 0
                        if animRem > 0 then
                            let animDelay = min 16 animRem
                            if timerDelay >= 0 then min timerDelay animDelay else animDelay
                        else timerDelay
                    if tab.VmWakeAt = Int64.MaxValue && nextDelay >= 0 then
                        let delay =
                            if nextDelay = 0 && tab.VmUnchangedPumps > 0 && not hasWork && not hasPending then
                                min 16 (tab.VmUnchangedPumps * 4)
                            else nextDelay
                        tab.VmWakeAt <- now + int64 delay
                        let timer =
                            match tab.VmWakeTimer with
                            | Some timer -> timer
                            | None ->
                                let timer = new System.Threading.Timer(
                                                System.Threading.TimerCallback(fun _ ->
                                                    if tab.VmWakeAt <> Int64.MaxValue then state.WakeDriver()),
                                                null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite)
                                tab.VmWakeTimer <- Some timer
                                timer
                        timer.Change(delay, System.Threading.Timeout.Infinite) |> ignore
                    let ready = hasWork || hasPending || now >= tab.VmWakeAt
                    if ready && not tab.VmPumpPending && not owner.IsBusy then
                        tab.VmPumpPending <- true
                        pumpVmTabAsync state tab |> ignore
                | _ -> ()

let private drainVmCompletions (state: BrowserState) = drainVmCompletionsCore true state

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
                completion.TrySetResult(()) |> ignore
            with ex -> completion.TrySetException(ex) |> ignore
        | Some owner when vmFrameCurrentAt state tab owner width height ->
            completion.TrySetResult(()) |> ignore
        | Some owner ->
            // A change that arrives while this frame is running marks it dirty again.
            tab.ContentDirty <- false
            let mutable view = width, height, state.ZoomLevel, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
            let pending = owner.EnqueueCoalesced("ensure-frame", false, (fun session -> task {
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

let private isPdfContent (url: string) useUrlHint (contentType: string option) (bytes: byte[]) =
    let ctIsPdf =
        match contentType with
        | Some ct -> ct.IndexOf("pdf", StringComparison.OrdinalIgnoreCase) >= 0
        | None -> false
    let urlIsPdf = useUrlHint && url.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
    let bytesArePdf =
        bytes.Length >= 4
        && bytes.[0] = byte '%'
        && bytes.[1] = byte 'P'
        && bytes.[2] = byte 'D'
        && bytes.[3] = byte 'F'
    ctIsPdf || urlIsPdf || bytesArePdf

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
        let effectiveView = ref view
        let run (session: App.EngineDocumentSession.Session) = task {
            let mutable current = frameCurrent
            if not current then
                do! owner.OnDriverAsync(fun () ->
                    let latest = state.Width, vmViewportHeight state, state.ZoomLevel,
                                 tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
                    effectiveView.Value <- latest
                    current <-
                        tab.VmGeneration = generation
                        && tab.VmFrameCurrent
                        && tab.VmView = Some latest
                        && tab.VmFrameOps = owner.Started - 1L)
                if not current && tab.VmGeneration = generation then
                    do! readyVmView state tab owner generation effectiveView.Value session
            if withFrame then
                let ew, eh, ez, scrollX, scrollY = effectiveView.Value
                let! result, frame =
                    session.InputFrameAsync(input, float ew / ez, float eh / ez, ez, scrollX / ez, scrollY / ez)
                folded.Value <- frame
                return result
            else
                return! session.InputAsync input
        }
        let complete (result: Browser.VmWire.InputResult) =
            if tab.VmGeneration = generation then
                let commitView = effectiveView.Value
                let _, ch, cz, _, _ = commitView
                let mutable wakeNeeded = false
                tab.VmWakeAt <- Int64.MaxValue
                match folded.Value with
                | Some frame -> commitFoldedVmFrame state tab generation commitView frame
                | None ->
                    if result.LayoutDirty || result.PaintDirty then
                        tab.ContentDirty <- true
                        wakeNeeded <- true
                    // An input that changed neither layout nor paint (a pointer move over nothing
                    // that reacts) leaves the frame committed just before it current: no operation
                    // but this one started since, at this view.
                    elif result.Navigate.IsNone && tab.VmFrameReady && tab.VmView = Some commitView
                         && tab.VmFrameOps = owner.Started - 1L then
                        tab.VmFrameCurrent <- true
                        tab.VmFrameOps <- owner.Started
                if isActiveTab state tab && state.HoveredLink.Peek() <> result.HoveredLink then
                    state.HoveredLink.Value <- result.HoveredLink
                    wakeNeeded <- true
                result.Clipboard |> Option.iter App.Shell.TextField.clipboardSet
                result.ScrollY |> Option.iter (fun y ->
                    let maxOffset = max 0.0 (tab.ContentHeight * cz - float ch)
                    let nextY = max 0.0 (min maxOffset (y * cz))
                    if tab.ContentScrollY.Peek() <> nextY then
                        tab.ContentScrollY.Value <- nextY
                        wakeNeeded <- true)
                result.Navigate |> Option.iter (fun url ->
                    wakeNeeded <- true
                    navigateVmRef state tab 0 url)
                if tab.VmGeneration = generation then
                    match vmSession tab with
                    | Some session ->
                        if processVmWindowCommandsCore state tab session then wakeNeeded <- true
                    | None -> ()
                if tab.VmGeneration = generation then onResult result
                if wakeNeeded then state.WakeDriver()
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

/// Coalescing wrapper for adjacent `Wheel` events at the same CSS content point `(px, py)`.
/// Deltas `(dxScreen, dyScreen)` are summed in screen pixels before dispatch and completion.
let private sendVmWheelWith (state: BrowserState) (tab: TabState) (px: float) (py: float)
                            (dxScreen: float) (dyScreen: float)
                            (onWheelResult: float -> float -> Browser.VmWire.InputResult -> unit) =
    match tab.VmDocument with
    | None -> System.Threading.Tasks.Task.FromResult false
    | Some owner ->
        let generation = tab.VmGeneration
        let zoom = state.ZoomLevel
        let width = state.Width
        let height = vmViewportHeight state
        let view = width, height, zoom, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
        let frameCurrent = tab.VmFrameCurrent && tab.VmView = Some view && not owner.IsBusy
        tab.VmFrameCurrent <- false
        let withFrame = isActiveTab state tab
        let folded: App.EngineVm.Frame option ref = ref None
        let effectiveView = ref view
        let run (effDx: float) (effDy: float) (session: App.EngineDocumentSession.Session) = task {
            let mutable current = frameCurrent
            if not current then
                do! owner.OnDriverAsync(fun () ->
                    let latest = state.Width, vmViewportHeight state, state.ZoomLevel,
                                 tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
                    effectiveView.Value <- latest
                    current <-
                        tab.VmGeneration = generation
                        && tab.VmFrameCurrent
                        && tab.VmView = Some latest
                        && tab.VmFrameOps = owner.Started - 1L)
                if not current && tab.VmGeneration = generation then
                    do! readyVmView state tab owner generation effectiveView.Value session
            let ew, eh, ez, scrollX, scrollY = effectiveView.Value
            let wheelInput = Browser.VmWire.Wheel(px, py, effDx / ez, effDy / ez)
            if withFrame then
                let! result, frame =
                    session.InputFrameAsync(wheelInput, float ew / ez, float eh / ez, ez, scrollX / ez, scrollY / ez)
                folded.Value <- frame
                return result
            else
                return! session.InputAsync wheelInput
        }
        let complete (effDx: float) (effDy: float) (result: Browser.VmWire.InputResult) =
            if tab.VmGeneration = generation then
                let commitView = effectiveView.Value
                let _, ch, cz, _, _ = commitView
                let mutable wakeNeeded = false
                tab.VmWakeAt <- Int64.MaxValue
                match folded.Value with
                | Some frame -> commitFoldedVmFrame state tab generation commitView frame
                | None ->
                    if result.LayoutDirty || result.PaintDirty then
                        tab.ContentDirty <- true
                        wakeNeeded <- true
                    elif result.Navigate.IsNone && tab.VmFrameReady && tab.VmView = Some commitView
                         && tab.VmFrameOps = owner.Started - 1L then
                        tab.VmFrameCurrent <- true
                        tab.VmFrameOps <- owner.Started
                if isActiveTab state tab && state.HoveredLink.Peek() <> result.HoveredLink then
                    state.HoveredLink.Value <- result.HoveredLink
                    wakeNeeded <- true
                result.Clipboard |> Option.iter App.Shell.TextField.clipboardSet
                result.ScrollY |> Option.iter (fun y ->
                    let maxOffset = max 0.0 (tab.ContentHeight * cz - float ch)
                    let nextY = max 0.0 (min maxOffset (y * cz))
                    if tab.ContentScrollY.Peek() <> nextY then
                        tab.ContentScrollY.Value <- nextY
                        wakeNeeded <- true)
                result.Navigate |> Option.iter (fun url ->
                    wakeNeeded <- true
                    navigateVmRef state tab 0 url)
                if tab.VmGeneration = generation then
                    match vmSession tab with
                    | Some session ->
                        if processVmWindowCommandsCore state tab session then wakeNeeded <- true
                    | None -> ()
                if tab.VmGeneration = generation then onWheelResult effDx effDy result
                if wakeNeeded then state.WakeDriver()
        let pending = owner.EnqueueWheel(px, py, dxScreen, dyScreen, run, complete)
        task {
            let! result = pending
            return result.Handled || result.Navigate.IsSome
        }

let private sendVmInput (state: BrowserState) tab input =
    let pending = sendVmInputWith state tab input ignore
    state.LastVmInput <- Some (pending :> System.Threading.Tasks.Task)
    pending

let private vmContentPoint (state: BrowserState) (x: float) (y: float) =
    let top = match state.ContentViewport with Some b -> b.Y | None -> Chrome.currentHeight state.Chrome
    x / state.ZoomLevel, (y - top) / state.ZoomLevel

/// A content-only click uses the same down/up lifecycle as the window.
let private clickContentAtAsync (state: BrowserState) (x: float) (y: float) =
    let tab = getActiveTab state
    let px, py = x / state.ZoomLevel, y / state.ZoomLevel
    ignore (sendVmInput state tab (Browser.VmWire.PointerDown(px, py)))
    sendVmInput state tab (Browser.VmWire.PointerUp(px, py))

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
    let input = vmKeyInput state key
    let down = sendVmInput state tab input
    match input with
    | Browser.VmWire.KeyDown(key, shift, ctrl) ->
        let up = sendVmInput state tab (Browser.VmWire.KeyUp(key, shift, ctrl))
        task {
            let! downHandled = down
            let! upHandled = up
            return downHandled || upHandled
        }
    | _ -> down

/// Build tab list for chrome from current tabs map
let private buildChromeTabList (state: BrowserState) : TabInfo list =
    state.Tabs
    |> Map.toList
    |> List.map (fun (id, tab) ->
        let title =
            match tab.VmDocument, tab.PdfFilename with
            | Some _, _ when tab.VmTitle <> "" -> tab.VmTitle
            | _, Some name when name <> "" -> name
            | _ -> if tab.History.Current <> "" then tab.History.Current else "New Tab"
        let url = tab.History.Current
        { Id = id; Title = title; Url = url })

/// Update chrome state to reflect current navigation
let private updateChromeState (state: BrowserState) (url: string) =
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
        state.Chrome.Bookmarks.Value <-
            rootBookmarks
            |> List.sortBy (fun bm -> bm.AddedAt)
            |> List.truncate 12
            |> List.map (fun bm ->
                let title = if bm.Title <> "" then bm.Title else bm.Url
                (title, bm.Url))
    | None -> state.Chrome.Bookmarks.Value <- []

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
                let ts = DateTimeOffset.FromUnixTimeMilliseconds(bm.AddedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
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
                let ts = DateTimeOffset.FromUnixTimeMilliseconds(e.Timestamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                let escapedTitle = e.Title.Replace("&", "&amp;").Replace("<", "&lt;")
                let escapedUrl = e.Url.Replace("&", "&amp;").Replace("<", "&lt;").Replace("\"", "&quot;")
                sprintf "<tr><td style='padding:4px 12px;color:#888;font-size:12px;white-space:nowrap'>%s</td><td style='padding:4px 12px'><a href=\"%s\" style='color:#4a9eff'>%s</a><div style='font-size:11px;color:#888'>%s</div></td></tr>"
                    ts escapedUrl escapedTitle escapedUrl)
            |> String.concat "\n"
        sprintf "<html><head><title>History</title></head><body style='background:#1e1e26;color:#ddd;font-family:sans-serif;margin:0;padding:20px'><h2 style='margin:0 0 16px'>Browsing History</h2><table style='width:100%%'>%s</table></body></html>" rows
    | None ->
        "<html><body style='background:#1e1e26;color:#ddd;padding:20px'><h2>Browsing History</h2><p>Storage not available.</p></body></html>"

let private loadUrlIntoTab (state: BrowserState) (tab: TabState) (resolvedUrl: string) navigationType =
    if resolvedUrl.StartsWith("browser://") then
        let page = resolvedUrl.Substring(10).TrimEnd('/')
        let html =
            match page with
            | "history" -> renderHistoryPage state
            | "bookmarks" -> renderBookmarksPage state
            | _ -> sprintf "<html><body style='background:#1e1e26;color:#ddd;padding:20px'><h2>Not Found</h2><p>Unknown page: %s</p></body></html>" page
        loadDocumentContentWithFetch state tab resolvedUrl html navigationType None
    else
        let fetch token =
            System.Threading.Tasks.Task.FromResult(
                Browser.NetworkService.fetchDocument resolvedUrl token)
        loadDocumentContentWithFetch state tab resolvedUrl "" navigationType (Some ("GET", fetch))

do vmFetchApplyRef <- fun state tab generation network bytes contentType pageUrl ->
    if tab.VmGeneration <> generation then None
    else
        tab.History <- { tab.History with Current = pageUrl }
        network |> Option.iter (fun entry ->
            tab.VmNetworkHistory <- entry :: tab.VmNetworkHistory
            showVmDiagnostics state tab)
        // A URL suffix alone cannot identify the body of an HTTP error response.
        let useUrlHint = network |> Option.forall (fun entry -> entry.Status >= 200 && entry.Status < 300)
        if isPdfContent pageUrl useUrlHint contentType bytes then
            loadPdfIntoTab state tab pageUrl bytes
            if isActiveTab state tab then
                updateChromeState state pageUrl
                syncIsBookmarked state
                state.Chrome.IsLoading.Value <- false
            None
        else
            let html = Text.Encoding.UTF8.GetString bytes
            tab.CurrentHtml <- html
            if isActiveTab state tab then
                updateChromeState state pageUrl
                syncIsBookmarked state
            match state.Storage with
            | Some engine when not (pageUrl.StartsWith("browser://")) ->
                Storage.StorageEngine.addHistoryEntry engine pageUrl (pageTitle html pageUrl)
            | _ -> ()
            Some html

/// User and document navigation share one tab history and document-loading path.
let private navigateTab (state: BrowserState) (tab: TabState) mode url =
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
        try
            // Navigation Timing: classify the load by its cause, not by URL equality.
            let navigationType = match mode with -1 | -2 -> 2 | 3 -> 1 | _ -> 0
            loadUrlIntoTab state tab targetUrl navigationType
            if isActiveTab state tab then
                state.Chrome.IsLoading.Value <- true
                updateChromeState state targetUrl
                showVmDiagnostics state tab
                syncIsBookmarked state
        with ex ->
            if isActiveTab state tab then state.Chrome.IsLoading.Value <- false
            eprintfn "Navigation failed: %s - %s" targetUrl ex.Message

do navigateVmRef <- navigateTab

let private navigate (state: BrowserState) (url: string) =
    let tab = getActiveTab state
    if url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) then
        navigateVmJavascript state tab url
    else navigateTab state tab 0 url

let private goBack state () = navigateTab state (getActiveTab state) (-1) ""
let private goForward state () = navigateTab state (getActiveTab state) (-2) ""
let private reload state () = navigateTab state (getActiveTab state) 3 ""

do submitVmRef <- fun state tab url contentType body ->
    tab.History <- NavigationHistory.push url tab.History
    tab.VmRedirectsRemaining <- 5
    let fetch (_token: System.Threading.CancellationToken) =
        System.Threading.Tasks.Task.FromResult(
            let status, bytes, responseType =
                // The body is a binary string (one character per byte: Forms.multipart).
                Browser.NetworkService.fetchBytesWithBinaryBody url "POST" [ "Content-Type", contentType ]
                    (System.Text.Encoding.Latin1.GetBytes body)
            status, bytes, responseType, url)
    loadDocumentContentWithFetch state tab url "" 0 (Some ("POST", fetch))
    if isActiveTab state tab then
        state.Chrome.IsLoading.Value <- true
        updateChromeState state url
        showVmDiagnostics state tab
        syncIsBookmarked state

let private showActiveTab (state: BrowserState) =
    let tab = getActiveTab state
    updateChromeState state tab.History.Current
    showVmDiagnostics state tab
    syncIsBookmarked state
    state.Chrome.IsLoading.Value <-
        tab.VmDocument |> Option.exists (fun owner ->
            match owner.Ownership with App.EngineDocumentCoordinator.Opening -> true | _ -> false)
    tab.ContentDirty <- true
    state.WakeDriver()

/// Switch the shell to another tab without changing either document's world.
let private switchToTab (state: BrowserState) (newTabId: int) =
    if newTabId <> state.ActiveTabId && Map.containsKey newTabId state.Tabs then
        let curTab = getActiveTab state
        if curTab.VmDocument.IsSome then
            if state.VmPointerDown then
                ignore (sendVmInput state curTab (Browser.VmWire.PointerUp(-1.0, -1.0)))
            ignore (sendVmInput state curTab Browser.VmWire.PointerLeave)
        resetPagePointer state
        state.ActiveTabId <- newTabId
        showActiveTab state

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
        | Some tab ->
            closeVmTab tab
            state.Tabs <- Map.remove tabId state.Tabs
            if state.ActiveTabId = tabId then
                resetPagePointer state
                state.ActiveTabId <- (Map.minKeyValue state.Tabs |> fst)
                showActiveTab state
            else state.Chrome.Tabs.Value <- buildChromeTabList state
        | None -> ()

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

/// Render the settings dialog with the same toolkit controls as the toolbar.
let private renderSettingsPanel (state: BrowserState) (settings: SettingsState) : Element =
    let theme = ShellControls.theme
    let close () =
        Focus.blur ()
        settings.IsOpen.Value <- false
    let closeButton = ShellControls.button ShellControls.always close (ShellControls.smallButton "Close")

    let settingsCheckbox label (value: Signal<bool>) onToggle =
        let toggle () =
            let enabled = not (value.Peek())
            value.Value <- enabled
            onToggle enabled
        ShellControls.button ShellControls.always toggle (ShellControls.checkbox label value.Peek)

    let choices options (current: Signal<string>) onSelect =
        rowA MStart CCenter 4.0 [
            for label, value in options ->
                let select () =
                    current.Value <- value
                    onSelect value
                ShellControls.button ShellControls.always select
                    (ShellControls.toggleButton label (fun () -> current.Peek() = value))
            yield show (fun () -> options |> List.forall (fun (_, value) -> current.Value <> value))
                (fun () -> ShellControls.labelDim "Custom")
        ]

    let proxyInput value placeholder key width =
        let field =
            TextField(value, placeholder,
                      { FontSize = theme.Font; Text = theme.Text; Placeholder = theme.Dim
                        Selection = theme.Sel; Caret = theme.Text })
        field.OnSubmit <- fun value ->
            saveSetting state key value
            applyProxySettings state
        fixedWidth width (ShellControls.entry field)

    let backdrop = clickable close (fill (Color.rgba 0uy 0uy 0uy 128uy))
    backdrop.OnScroll <- Some ignore

    let header =
        rowA MStart CCenter 8.0 [
            textBold 16.0 theme.Text "Settings"
            expanded 1 (Element())
            closeButton
        ]

    let proxyDetails =
        show (fun () -> settings.ProxyEnabled.Value) (fun () ->
            columnA MStart CStretch 4.0 [
                choices [ "HTTP", "http"; "SOCKS5", "socks5" ] settings.ProxyType (fun value ->
                    saveSetting state "proxy.type" value
                    applyProxySettings state)
                rowA MStart CCenter 8.0 [
                    ShellControls.labelDim "Host:"
                    proxyInput settings.ProxyHost "hostname" "proxy.host" 160.0
                    ShellControls.labelDim "Port:"
                    proxyInput settings.ProxyPort "8080" "proxy.port" 58.0
                ]
            ])

    let adblockStats =
        let font = Font.regular ()
        canvas 280.0 22.0 (fun x y _ _ ->
            let label =
                match state.Adblock with
                | Some ab -> sprintf "Checked: %d requests, Blocked: %d" ab.RequestsChecked ab.RequestsBlocked
                | None -> "Not loaded"
            [ DrawGlyphs(vec2 x (y + 4.0 + Text.ascender font 11.0), Text.layout font 11.0 label, Solid theme.Dim) ])

    let body =
        padding 12.0 (columnA MStart CStretch 8.0 [
            header
            ShellControls.section "SEARCH ENGINE" (
                choices searchEnginePresets settings.SearchEngine (fun value ->
                    state.Chrome.SearchEngine.Value <- value
                    saveSetting state "search.engine" value))
            ShellControls.section "PROXY" (
                columnA MStart CStretch 4.0 [
                    settingsCheckbox "Enable proxy" settings.ProxyEnabled (fun enabled ->
                        saveSetting state "proxy.enabled" (if enabled then "true" else "false")
                        applyProxySettings state)
                    proxyDetails
                ])
            ShellControls.section "AD BLOCKING" (
                column [
                    settingsCheckbox "Enable ad blocker" settings.AdblockEnabled (fun enabled ->
                        saveSetting state "adblock.enabled" (if enabled then "true" else "false")
                        if enabled && state.Adblock.IsNone then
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
        ])
    let panel =
        center (fixedWidth 400.0 (pointerRegion (fun _ _ _ -> ())
            (ShellControls.face Wisp.Atrium.Kind.Panel theme.PanelRadius body)))
    stack [ backdrop; panel ]

let private rootScrollbarGeometry (state: BrowserState) (tab: TabState) =
    match state.ContentViewport with
    | Some b when tab.VmDocument.IsSome && tab.VmScrollbarWidth > 0.0 && b.Height > 0.0 && tab.ContentHeight * state.ZoomLevel > b.Height ->
        let contentHeight = tab.ContentHeight * state.ZoomLevel
        let thumbHeight = min b.Height (max 20.0 (b.Height * b.Height / contentHeight))
        let maxScroll = contentHeight - b.Height
        let thumbY = b.Y + (b.Height - thumbHeight) * max 0.0 (min 1.0 (tab.ContentScrollY.Peek() / maxScroll))
        Some (b, thumbY, thumbHeight, maxScroll)
    | _ -> None

let private closeContextMenu (state: BrowserState) =
    state.ContextMenu.Value <- None

let internal cullCommandsToViewport (viewX: float) (viewY: float) (viewW: float) (viewH: float)
                                   (rootTransform: Matrix3x2) (commands: Cmd list) : Cmd list =
    let inline intersect (struct (ax, ay, bx, by)) (struct (cx, cy, dx, dy)) =
        struct (max ax cx, max ay cy, min bx dx, min by dy)
    let inline hasArea (struct (ax, ay, bx, by)) = ax < bx && ay < by
    let transformBox (m: Matrix3x2) (lx0: float) (ly0: float) (lx1: float) (ly1: float) =
        let p00x = m.M11 * lx0 + m.M21 * ly0 + m.DX
        let p00y = m.M12 * lx0 + m.M22 * ly0 + m.DY
        if m.M12 = 0.0 && m.M21 = 0.0 then
            let p11x = m.M11 * lx1 + m.DX
            let p11y = m.M22 * ly1 + m.DY
            struct (min p00x p11x, min p00y p11y, max p00x p11x, max p00y p11y)
        else
            let p10x = m.M11 * lx1 + m.M21 * ly0 + m.DX
            let p10y = m.M12 * lx1 + m.M22 * ly0 + m.DY
            let p01x = m.M11 * lx0 + m.M21 * ly1 + m.DX
            let p01y = m.M12 * lx0 + m.M22 * ly1 + m.DY
            let p11x = m.M11 * lx1 + m.M21 * ly1 + m.DX
            let p11y = m.M12 * lx1 + m.M22 * ly1 + m.DY
            struct (min (min p00x p10x) (min p01x p11x),
                    min (min p00y p10y) (min p01y p11y),
                    max (max p00x p10x) (max p01x p11x),
                    max (max p00y p10y) (max p01y p11y))
    let inline intersects (m: Matrix3x2) clip (struct (lx0, ly0, lx1, ly1)) =
        let struct (wx0, wy0, wx1, wy1) = transformBox m lx0 ly0 lx1 ly1
        hasArea (intersect clip (struct (wx0 - 1.0, wy0 - 1.0, wx1 + 1.0, wy1 + 1.0)))
    let pathBounds (segs: PathSeg list) =
        let mutable lx0, ly0 = Double.PositiveInfinity, Double.PositiveInfinity
        let mutable lx1, ly1 = Double.NegativeInfinity, Double.NegativeInfinity
        let mutable arcPad = 0.0
        let inline addPt (p: Vec2) =
            let x, y = float p.X, float p.Y
            if x < lx0 then lx0 <- x
            if y < ly0 then ly0 <- y
            if x > lx1 then lx1 <- x
            if y > ly1 then ly1 <- y
        for seg in segs do
            match seg with
            | MoveTo p | LineTo p -> addPt p
            | QuadTo (cp, pt) -> addPt cp; addPt pt
            | CubicTo (cp1, cp2, pt) -> addPt cp1; addPt cp2; addPt pt
            | ArcTo (rx, ry, _, _, _, pt) ->
                addPt pt
                arcPad <- max arcPad (2.0 * max (float rx) (float ry))
            | PathSeg.Close -> ()
        struct (lx0 - arcPad, ly0 - arcPad, lx1 + arcPad, ly1 + arcPad)
    let expandForFilters (m: Matrix3x2) (filters: Filter list) (struct (cx0, cy0, cx1, cy1)) =
        let sx = sqrt (m.M11 * m.M11 + m.M12 * m.M12)
        let sy = sqrt (m.M21 * m.M21 + m.M22 * m.M22)
        let s = max 1.0 (max sx sy)
        let mutable padX = 0.0
        let mutable padY = 0.0
        let mutable zeroOpacity = false
        for f in filters do
            match f with
            | OpacityFilter op when op <= 0.0 -> zeroOpacity <- true
            | Blur r ->
                let p = float (max 0 r) * 3.0 * s + 2.0
                padX <- padX + p
                padY <- padY + p
            | DropShadow (dx, dy, r, _) ->
                let wdx = abs (m.M11 * dx + m.M21 * dy)
                let wdy = abs (m.M12 * dx + m.M22 * dy)
                let p = float (max 0 r) * 3.0 * s + 2.0
                padX <- padX + wdx + p
                padY <- padY + wdy + p
            | _ -> ()
        zeroOpacity, struct (cx0 - padX, cy0 - padY, cx1 + padX, cy1 + padY)
    let rec cull (m: Matrix3x2) (clip: struct (float * float * float * float)) (items: Cmd list) : Cmd list =
        if not (hasArea clip) || items.IsEmpty then [] else
        let out = ResizeArray<Cmd>(items.Length)
        for cmd in items do
            match cmd with
            | Clear _ ->
                out.Add(cmd)
            | Line (p0, p1, _, width) ->
                let hw = abs (float width) + 1.0
                let x0, x1 = min (float p0.X) (float p1.X) - hw, max (float p0.X) (float p1.X) + hw
                let y0, y1 = min (float p0.Y) (float p1.Y) - hw, max (float p0.Y) (float p1.Y) + hw
                if intersects m clip (struct (x0, y0, x1, y1)) then out.Add(cmd)
            | FillRect (r, _)
            | FillRoundedRect (r, _, _)
            | FillRoundedRect4 (r, _, _, _, _, _)
            | DrawImage (_, _, r, _)
            | DrawImageReduced (_, _, r, _) ->
                let x, y, rw, rh = float r.Pos.X, float r.Pos.Y, float r.Size.X, float r.Size.Y
                if rw > 0.0 && rh > 0.0 && intersects m clip (struct (x, y, x + rw, y + rh)) then out.Add(cmd)
            | StrokeRect (r, _, width) ->
                let pad = abs (float width) + 1.0
                let x, y, rw, rh = float r.Pos.X, float r.Pos.Y, float r.Size.X, float r.Size.Y
                if intersects m clip (struct (x - pad, y - pad, x + rw + pad, y + rh + pad)) then out.Add(cmd)
            | StrokeRoundedRect (r, _, style)
            | StrokeRoundedRect4 (r, _, _, _, _, style) ->
                let pad = abs (float style.Width) + 1.0
                let x, y, rw, rh = float r.Pos.X, float r.Pos.Y, float r.Size.X, float r.Size.Y
                if intersects m clip (struct (x - pad, y - pad, x + rw + pad, y + rh + pad)) then out.Add(cmd)
            | DrawBorder (r, top, right, bottom, left, _, _, _, _) ->
                let pad = max (max (float top.Width) (float right.Width)) (max (float bottom.Width) (float left.Width)) + 1.0
                let x, y, rw, rh = float r.Pos.X, float r.Pos.Y, float r.Size.X, float r.Size.Y
                if intersects m clip (struct (x - pad, y - pad, x + rw + pad, y + rh + pad)) then out.Add(cmd)
            | FillCircle (c, radius, _) ->
                let r = abs (float radius) + 1.0
                if intersects m clip (struct (float c.X - r, float c.Y - r, float c.X + r, float c.Y + r)) then out.Add(cmd)
            | FillTri (a, b, c, _) ->
                let x0 = min (float a.X) (min (float b.X) (float c.X))
                let y0 = min (float a.Y) (min (float b.Y) (float c.Y))
                let x1 = max (float a.X) (max (float b.X) (float c.X))
                let y1 = max (float a.Y) (max (float b.Y) (float c.Y))
                if intersects m clip (struct (x0, y0, x1, y1)) then out.Add(cmd)
            | FillPath (segs, _, _) ->
                let struct (x0, y0, x1, y1) = pathBounds segs
                if x0 <= x1 && y0 <= y1 && intersects m clip (struct (x0, y0, x1, y1)) then out.Add(cmd)
            | StrokePath (segs, style)
            | StrokeToFill (segs, style, _, _) ->
                let struct (x0, y0, x1, y1) = pathBounds segs
                let pad = abs (float style.Width) + 1.0
                if x0 <= x1 && y0 <= y1 && intersects m clip (struct (x0 - pad, y0 - pad, x1 + pad, y1 + pad)) then out.Add(cmd)
            | BoxShadow (r, ox, oy, blur, spread, _, inset, _) ->
                let x, y, rw, rh = float r.Pos.X, float r.Pos.Y, float r.Size.X, float r.Size.Y
                let box =
                    if inset then struct (x, y, x + rw, y + rh)
                    else
                        let pad = abs (float spread) + float (max 0 blur) * 3.0 + 2.0
                        struct (x + min 0.0 ox - pad, y + min 0.0 oy - pad, x + rw + max 0.0 ox + pad, y + rh + max 0.0 oy + pad)
                if intersects m clip box then out.Add(cmd)
            | DrawGlyphs (origin, runs, _) ->
                let mutable gx0, gy0 = Double.PositiveInfinity, Double.PositiveInfinity
                let mutable gx1, gy1 = Double.NegativeInfinity, Double.NegativeInfinity
                let ox, oy = float origin.X, float origin.Y
                for run in runs do
                    let fs = max 1.0 run.FontSize
                    let advFallback = fs * 2.5
                    let asc = fs * 2.0
                    let desc = fs * 1.2
                    for g in run.Glyphs do
                        let x0 = ox + g.X - fs * 0.5
                        let x1 = ox + g.X + max advFallback g.XAdv
                        let y0 = oy + g.Y - asc
                        let y1 = oy + g.Y + desc
                        if x0 < gx0 then gx0 <- x0
                        if y0 < gy0 then gy0 <- y0
                        if x1 > gx1 then gx1 <- x1
                        if y1 > gy1 then gy1 <- y1
                if gx0 <= gx1 && gy0 <= gy1 && intersects m clip (struct (gx0, gy0, gx1, gy1)) then out.Add(cmd)
            | Blit (src, pos, opacity) ->
                if opacity > 0.0 then
                    let x, y = float pos.X, float pos.Y
                    if intersects m clip (struct (x, y, x + float src.W, y + float src.H)) then out.Add(cmd)
            | BlitTexture (_, pos, w, h, opacity)
            | BlitExternalTexture (_, pos, w, h, opacity) ->
                if opacity > 0.0 then
                    let x, y = float pos.X, float pos.Y
                    if intersects m clip (struct (x, y, x + float w, y + float h)) then out.Add(cmd)
            | Group (xform, opacity, children) ->
                if opacity > 0.0 then
                    let culled = cull (Matrix3x2.multiply xform m) clip children
                    if not culled.IsEmpty then out.Add(Group (xform, opacity, culled))
            | Clip (clipPath, fillRule, children) ->
                let struct (lx0, ly0, lx1, ly1) = pathBounds clipPath
                if lx0 <= lx1 && ly0 <= ly1 then
                    let struct (wx0, wy0, wx1, wy1) = transformBox m lx0 ly0 lx1 ly1
                    let narrowed = intersect clip (struct (wx0 - 1.0, wy0 - 1.0, wx1 + 1.0, wy1 + 1.0))
                    if hasArea narrowed then
                        let culled = cull m narrowed children
                        if not culled.IsEmpty then out.Add(Clip (clipPath, fillRule, culled))
            | Filtered (filters, children) ->
                let zeroOpacity, expanded = expandForFilters m filters clip
                if not zeroOpacity then
                    let culled = cull m expanded children
                    if not culled.IsEmpty then out.Add(Filtered (filters, culled))
            | TransparencyGroup (isolated, knockout, opacity, mode, mask, children) ->
                if opacity > 0.0 then
                    let culled = cull m clip children
                    if not culled.IsEmpty then out.Add(TransparencyGroup (isolated, knockout, opacity, mode, mask, culled))
            | ColorManagedGroup (conv, isolated, knockout, opacity, mode, mask, children) ->
                if opacity > 0.0 then
                    let culled = cull m clip children
                    if not culled.IsEmpty then out.Add(ColorManagedGroup (conv, isolated, knockout, opacity, mode, mask, culled))
            | ColorManagedGroup4 (conv, isolated, knockout, opacity, mode, mask, children) ->
                if opacity > 0.0 then
                    let culled = cull m clip children
                    if not culled.IsEmpty then out.Add(ColorManagedGroup4 (conv, isolated, knockout, opacity, mode, mask, culled))
            | Mask (mask, children) ->
                let culled = cull m clip children
                if not culled.IsEmpty then out.Add(Mask (mask, culled))
            | SaveRestore children ->
                let culled = cull m clip children
                if not culled.IsEmpty then out.Add(SaveRestore culled)
            | Blend (mode, children) ->
                let culled = cull m clip children
                if not culled.IsEmpty then out.Add(Blend (mode, culled))
            | AntiAlias (samples, children) ->
                let culled = cull m clip children
                if not culled.IsEmpty then out.Add(AntiAlias (samples, culled))
            | BackdropFilter (clipPath, fillRule, filters, children) ->
                let struct (lx0, ly0, lx1, ly1) = pathBounds clipPath
                if lx0 <= lx1 && ly0 <= ly1 && intersects m clip (struct (lx0, ly0, lx1, ly1)) then
                    let culled = cull m clip children
                    out.Add(BackdropFilter (clipPath, fillRule, filters, culled))
            | _ ->
                out.Add(cmd)
        List.ofSeq out
    if viewW <= 0.0 || viewH <= 0.0 then []
    else cull rootTransform (struct (viewX, viewY, viewX + viewW, viewY + viewH)) commands

let private pageContent (state: BrowserState) (tab: TabState) x y w h =
    // Fixed and sticky draw operations compensate for the scroll used by their VM
    // tick. While a newer scroll is pending, present the entire last committed view.
    let zoom, sx, sy =
        match tab.VmView with
        | Some (_, _, zoom, sx, sy) -> zoom, sx, sy
        | None -> state.ZoomLevel, 0.0, 0.0
    let transform = Matrix3x2.multiply (Matrix3x2.scale zoom zoom) (Matrix3x2.translate (x - sx) (y - sy))
    let visibleCmds =
        cullCommandsToViewport x y w h transform tab.ContentCmds
        |> Browser.RenderService.prepareRasterImages transform
    Group(transform, 1.0, visibleCmds)

let private renderPage (state: BrowserState) x y w h =
    if w <= 0.0 || h <= 0.0 then [] else
    let tab = getActiveTab state
    let zoom = state.ZoomLevel
    let clip = [ MoveTo(vec2 x y); LineTo(vec2 (x + w) y); LineTo(vec2 (x + w) (y + h))
                 LineTo(vec2 x (y + h)); PathSeg.Close ]
    let page = Cmd.Clip(clip, NonZero, [ pageContent state tab x y w h ])
    let scrollbar =
        match rootScrollbarGeometry state tab with
        | Some (b, thumbY, thumbHeight, _) ->
            let width = tab.VmScrollbarWidth * zoom
            let trackX = b.X + b.Width - width
            let thumbColor, trackColor = tab.VmScrollbarColor |> Option.defaultValue (Color.rgb 180uy 180uy 180uy, Color.rgb 240uy 240uy 240uy)
            [ FillRect(rect trackX b.Y width b.Height, trackColor)
              FillRect(rect (trackX + 2.0) (thumbY + 2.0) (width - 4.0) (max 0.0 (thumbHeight - 4.0)), thumbColor) ]
        | None -> []
    FillRect(rect x y w h, tab.VmBackground) :: page :: scrollbar

/// Paint a standalone viewport, without the chrome or status bar.
let private viewportCommands (state: BrowserState) (width: int) (height: int) =
    let tab = getActiveTab state
    match tab.PdfViewer with
    | Some viewer ->
        let mutable dispose = ignore
        try
            let pdf = createRoot (fun cleanup ->
                dispose <- cleanup
                PdfViewer.viewWithState viewer (defaultArg tab.PdfFilename "PDF"))
            pdf.Layout(BoxConstraints.tightWH (float width) (float height))
            flushLayout ()
            Clear Color.white :: pdf.Paint(0.0, 0.0)
        finally dispose()
    | None ->
        [ Clear tab.VmBackground; pageContent state tab 0.0 0.0 (float width) (float height) ]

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
        let chrome = Chrome.mount state.Chrome (fun () -> state.Callbacks)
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
                        if loading then ShellControls.theme.Accent, "Loading..."
                        else ShellControls.theme.Dim, link
                    background ShellControls.theme.Panel (padXY 8.0 3.0 (text 12.0 color label)))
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
            | Some settings -> show (fun () -> settings.IsOpen.Value) (fun () -> renderSettingsPanel state settings)
            | None -> Element()
        let root =
            stack [
                columnA MStart CStretch 0.0 [ chrome; pageArea; devToolsPanel; statusBar ]
                contextMenu
                settingsPanel
            ]
        { Root = root; Chrome = chrome; Settings = settingsPanel; ContextMenu = contextMenu
          PageArea = pageArea; Status = status; Pdf = pdf })

let private render (state: BrowserState) (width: int) (height: int) : Cmd list =
    sw.Restart()
    let tab = getActiveTab state
    let contentHeight = vmViewportHeight state
    if tab.VmDocument.IsSome then
        let view = width, contentHeight, state.ZoomLevel, tab.ContentScrollX.Peek(), tab.ContentScrollY.Peek()
        if tab.VmView <> Some view then tab.ContentDirty <- true
    let wasDirty = tab.ContentDirty
    if wasDirty then
        updateContent state width contentHeight
        if tab.VmDocument.IsSome then state.Chrome.Tabs.Value <- buildChromeTabList state

    Chrome.refresh state.Chrome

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
    frame.Root.Layout(BoxConstraints.tightWH (float width) (float height))
    flushLayout ()
    let previousViewportHeight = vmViewportHeight state
    let bounds = ShellControls.bounds frame.PageArea
    state.ContentViewport <- Some { X = bounds.x; Y = bounds.y; Width = bounds.width; Height = bounds.height }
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
    let chromeH = match state.ContentViewport with Some b -> b.Y | None -> Chrome.currentHeight state.Chrome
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
         | Some (b, _, _, _) -> x >= b.X + b.Width - tab.VmScrollbarWidth * state.ZoomLevel && x < b.X + b.Width && y >= b.Y && y < b.Y + b.Height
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
        let menuWasOpen = state.ContextMenu.Peek().IsSome
        Focus.blur ()
        let uiHandled =
            let hit =
                match state.Frame with
                | Some frame ->
                    let region =
                        if settingsOpen () then frame.Settings
                        elif menuWasOpen then frame.ContextMenu
                        else frame.Root
                    state.ShellPointer.Down(region, x, y)
                | None -> false
            if hit then true
            elif menuWasOpen then closeContextMenu state; true
            else settingsOpen ()
        let currentTab = getActiveTab state
        if currentTab.VmDocument.IsSome then
            if inContent x y && not uiHandled then
                let px, py = vmContentPoint state x y
                state.VmPointerDown <- true
                state.VmPointerInside <- true
                ignore (sendVmInput state currentTab (Browser.VmWire.PointerDown(px, py)))
            else
                ignore (sendVmInput state currentTab Browser.VmWire.Blur)
                resetPagePointer state
        window.RequestRedraw()

    // Right-click — context menu
    | MouseButton(button, true, x, y) when button = secondaryButton && not (settingsOpen ()) ->
        state.LastMouse <- (x, y)
        if inContent x y && tab.VmDocument.IsSome then
            let px, py = vmContentPoint state x y
            sendVmInputWith state tab (Browser.VmWire.LinkAt(px, py)) (fun result ->
                if isActiveTab state tab && state.LastMouse = (x, y) then
                    let link = if result.HoveredLink = "" then None else Some result.HoveredLink
                    openContextMenu state x y link
                    window.RequestRedraw()) |> ignore
        else openContextMenu state x y None
        window.RequestRedraw()

    | MouseButton(0, false, x, y) ->
        state.LastMouse <- (x, y)
        state.ShellPointer.Up(x, y)
        if state.VmPointerDown then
            state.VmPointerDown <- false
            if tab.VmDocument.IsSome then
                let px, py = vmContentPoint state x y
                ignore (sendVmInput state tab (Browser.VmWire.PointerUp(px, py)))
                if not (inContent x y) then
                    state.VmPointerInside <- false
                    ignore (sendVmInput state tab Browser.VmWire.PointerLeave)
        window.RequestRedraw()

    | MouseMove(x, y) ->
        state.LastMouse <- (x, y)
        let prevPointerInside = state.VmPointerInside
        match state.Frame with
        | Some frame ->
            let region =
                if settingsOpen () then frame.Settings
                elif state.ContextMenu.Peek().IsSome then frame.ContextMenu
                else frame.Root
            state.ShellPointer.Move(region, x, y)
        | None -> ()
        let overContent = inContent x y && not (modalOpen ())
        if tab.VmDocument.IsSome then
            if overContent then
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
        if tab.VmDocument.IsNone
           || not overContent
           || state.VmPointerDown
           || prevPointerInside <> state.VmPointerInside then
            window.RequestRedraw()

    | MouseLeave ->
        state.ShellPointer.Leave()
        state.HoveredLink.Value <- ""
        if tab.VmDocument.IsSome then
            state.VmPointerInside <- false
            ignore (sendVmInput state tab Browser.VmWire.PointerLeave)
        window.RequestRedraw()

    | MouseScroll(dx, dy) ->
        let (mx, my) = state.LastMouse
        let dx, dy = dx * 60.0, dy * 60.0
        let mutable localScroll = false
        let scrollContent () =
            if tab.VmDocument.IsSome && inContent mx my then
                let px, py = vmContentPoint state mx my
                let pending =
                    sendVmWheelWith state tab px py dx dy (fun effDx effDy result ->
                        if not result.Handled then
                            let beforeX = tab.ContentScrollX.Peek()
                            let beforeY = tab.ContentScrollY.Peek()
                            if effDx <> 0.0 then
                                let limit = max 0.0 (tab.ContentWidth * state.ZoomLevel - float state.Width)
                                tab.ContentScrollX.Value <- max 0.0 (min limit (beforeX + effDx))
                            scrollBy effDy
                            if tab.ContentScrollX.Peek() <> beforeX || tab.ContentScrollY.Peek() <> beforeY then
                                window.RequestRedraw())
                state.LastVmInput <- Some (pending :> System.Threading.Tasks.Task)
            elif tab.VmDocument.IsSome then
                let beforeY = tab.ContentScrollY.Peek()
                scrollBy dy
                if tab.ContentScrollY.Peek() <> beforeY then localScroll <- true
        let scrolled =
            match state.Frame, dy with
            | _, 0.0 -> false
            | Some frame, _ ->
                match scrollHitTest frame.Root mx my with
                | Some element ->
                    element.OnScroll |> Option.iter (fun scroll -> scroll (-dy))
                    true
                | None -> false
            | None, _ -> false
        if not scrolled && not (modalOpen ()) then scrollContent ()
        if scrolled || localScroll || (not (modalOpen ()) && tab.VmDocument.IsNone) then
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
            elif settingsOpen () then
                Focus.blur ()
                state.Settings |> Option.iter (fun settings -> settings.IsOpen.Value <- false)
                globalHandled <- true

        // Ctrl+L or F6 — move keyboard focus from the document to the address bar.
        if (state.CtrlDown && keycode = 46 (* l *)) ||
           (keycode = 72 (* F6 *) && not state.CtrlDown && not state.AltDown && not (modalOpen ())) then
            state.Settings |> Option.iter (fun settings -> settings.IsOpen.Value <- false)
            if tab.VmDocument.IsSome then
                ignore (sendVmInput state tab Browser.VmWire.Blur)
                resetPagePointer state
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

        if keycode = 23 (* Tab *) && not state.CtrlDown && not state.AltDown then
            match state.Frame with
            | Some frame when settingsOpen () ->
                ShellControls.traverse frame.Settings state.ShiftDown
                globalHandled <- true
            | Some frame when not (modalOpen ()) && ShellControls.hasFocus frame.Chrome ->
                ShellControls.traverse frame.Chrome state.ShiftDown
                globalHandled <- true
            | _ -> ()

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
        elif state.CtrlDown && (keycode = 21 || keycode = 20 || keycode = 19) then
            state.ZoomLevel <-
                match keycode with
                | 21 -> min 5.0 (state.ZoomLevel * 1.25)
                | 20 -> max 0.2 (state.ZoomLevel / 1.25)
                | _ -> 1.0
            tab.ContentDirty <- true
            window.RequestRedraw()
        elif tab.VmDocument.IsSome then
            let ctrl, shift = state.CtrlDown, state.ShiftDown
            let fallback handled =
                if not handled && not ctrl && isActiveTab state tab then
                    let viewportH = float (vmViewportHeight state)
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
    | KeyUp(keycode, _keysym) ->
        match keycode with
        | 50 | 62 -> state.ShiftDown <- false
        | 37 | 105 -> state.CtrlDown <- false
        | 64 | 108 -> state.AltDown <- false
        | _ -> ()
        if Focus.binding.IsNone && not (modalOpen ()) && tab.VmDocument.IsSome then
            match domKeyName keycode state.ShiftDown with
            | Some key -> ignore (sendVmInput state tab (Browser.VmWire.KeyUp(key, state.ShiftDown, state.CtrlDown)))
            | None -> ()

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
let runInteractiveMeasurement (scenario: App.EngineMeasurement.Scenario) : App.EngineMeasurement.RunResult =
    let inputs = App.EngineVmInputs.ReplayInputs(scenario.StartTimeMs, scenario.Resources)
    let effects = ResizeArray<string>()
    let samples = ResizeArray<App.EngineMeasurement.Sample>()
    let mutable state: BrowserState option = None
    let mutable window: IWindow option = None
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
    use wake = new Threading.AutoResetEvent(false)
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
            if elapsed.Elapsed > TimeSpan.FromSeconds 120.0 then
                raise (TimeoutException("Interactive document operation did not complete"))
            if not work.IsCompleted && browser.DriverCompletions.IsEmpty then wake.WaitOne(50) |> ignore
        work.GetAwaiter().GetResult()
        // Time from the awaited task's completion until this loop noticed it (a wake-up).
        let noticed = App.EngineAttribution.now ()
        if completedAt.Value <> 0L && completedAt.Value < noticed then
            App.EngineAttribution.parent.Interval("harness.poll-latency", completedAt.Value, noticed)
        App.EngineAttribution.time "detail.harness.final-drain" (fun () -> drainVmCompletions browser)
    let renderFrame (browser: BrowserState) =
        ensureVmFrameAsync browser browser.Width (vmViewportHeight browser) |> waitFor browser
    let pump (browser: BrowserState) = pumpVmAsync browser |> waitFor browser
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
        let background = tab.VmBackground
        { Display = Browser.StaticRender.toText ops
          Pixels = String.Join("|", pixels)
          Title = tab.VmTitle
          ContentWidth = tab.ContentWidth
          ContentHeight = tab.ContentHeight
          Background = sprintf "%d,%d,%d,%d" background.R background.G background.B background.A
          ShellEffects = effects.ToArray() }
    let counters () =
        match state |> Option.bind (fun browser -> vmSession (getActiveTab browser)) with
        | Some session ->
            let stats = session.Stats
            stats.ManagedAllocatedBytes, stats.MinorCollections, stats.FullCollections
        | None -> 0L, 0L, 0L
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
        let frame = checkpoint state.Value
        samples.Add({ Phase = phase; ElapsedMs = elapsed
                      ParentManagedAllocatedBytes = allocatedDelta
                      ChildManagedAllocatedBytes = childAfter - childAllocated
                      MinorCollections = minorAfter - minor; FullCollections = fullAfter - full
                      Buckets = buckets
                      Checkpoint = frame })
    measurementInputs <- Some inputs
    measurementOps <- None
    measurementShellEffects <- Some effects
    // ENGINE_MEASURE_SPARE: `launch` (default) measures a navigation at browser launch: the spare
    // worker started at the measurement process's entry (Main.runInteractiveWorker), as a browser
    // run starts it, and the open sample waits for what is left of its start (the child's
    // spawn-to-first-frame in the report covers all of it); `configure` starts it in configureVm,
    // inside the open sample (the browser before it started the spare at entry); `ready` measures
    // a later navigation: configureVm ran and the spare came up before the open sample; `off`
    // starts the worker at navigation (no spare).
    let spareMode = App.EngineMeasurement.spareMode ()
    App.EngineVm.keepSpareWorker <- spareMode <> "off"
    if spareMode = "ready" then
        App.EngineVm.configureVm ()
        App.EngineProcessSupervisor.Spare.started().Wait()
    try
        App.EngineAttribution.StartLog.mark "measure" "open-start-vm"
        measure "open-to-first-frame" (fun () ->
            if spareMode <> "ready" then
                App.EngineAttribution.time "parent.configure-vm" App.EngineVm.configureVm
            let browser = createBrowserState scenario.Width scenario.Height
            browser.WakeDriver <- fun () -> wake.Set() |> ignore
            state <- Some browser
            browser.Callbacks <- makeChromeCallbacks browser
            let sim = App.Sim.SimWindow.SimWindow(scenario.Width, scenario.Height)
            window <- Some (sim :> IWindow)
            App.EngineAttribution.time "detail.load-document" (fun () -> loadDocumentContent browser scenario.Url scenario.Html)
            renderFrame browser)
        App.EngineAttribution.StartLog.mark "measure" "open-done-vm"
        printfn "%s" App.EngineMeasurement.FirstFrameMarker
        Console.Out.Flush()
        let browser = state.Value
        for step in scenario.Steps do
            let phase = App.EngineMeasurement.stepLabel step
            measure phase (fun () ->
                match step with
                | App.EngineMeasurement.Resize (_, width, height) ->
                    handleInput browser window.Value (Resize(width, height))
                    renderFrame browser
                | App.EngineMeasurement.Key (_, key) ->
                    pressKeyInPageAsync browser key |> waitFor browser
                    renderFrame browser
                | App.EngineMeasurement.Pointer (_, action, x, y) ->
                    let wy = y + Chrome.currentHeight browser.Chrome
                    let event =
                        match action with
                        | App.EngineMeasurement.Move -> MouseMove(x, wy)
                        | App.EngineMeasurement.Down -> MouseButton(0, true, x, wy)
                        | App.EngineMeasurement.Up -> MouseButton(0, false, x, wy)
                        | App.EngineMeasurement.Leave -> MouseLeave
                    handleInput browser window.Value event
                    renderFrame browser
                | App.EngineMeasurement.Advance (_, timeMs) ->
                    inputs.AdvanceTo timeMs
                    advanceVmClockAsync browser timeMs |> waitFor browser
                    pump browser
                    renderFrame browser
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
                    renderFrame browser
                | App.EngineMeasurement.Repaint _ -> renderFrame browser)
        { Scenario = scenario.Name; Samples = samples.ToArray()
          Diagnostics = [| "ParentManagedAllocatedBytes includes native-service hosting and display decoding; ChildManagedAllocatedBytes comes from the document worker."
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
        measurementInputs <- None
        measurementOps <- None
        measurementShellEffects <- None

// =============================================================================
// Test helpers (exposed for SimTests)
// =============================================================================

module TestHelpers =
    /// Run the driver's completions while waiting for a document operation.
    let private waitVm (state: BrowserState) (work: Threading.Tasks.Task) =
        let clock = Diagnostics.Stopwatch.StartNew()
        while not work.IsCompleted && clock.ElapsedMilliseconds < 30000L do
            drainVmCompletions state
            if not work.IsCompleted then Threading.Thread.Sleep 2
        if not work.IsCompleted then raise (TimeoutException("Test document operation did not complete"))
        work.GetAwaiter().GetResult()
        drainVmCompletions state

    /// A ready frame at the current view, or a resized PDF viewer for a shell document.
    let settleVm (state: BrowserState) =
        waitVm state (ensureVmFrameAsync state state.Width (vmViewportHeight state))

    /// Wait for the next frame without draining completions before the supplied driver work.
    let internal showVmFrameAfter (state: BrowserState) beforeCompletion =
        let tab = getActiveTab state
        let pending = queueVmFrame state tab state.Width (vmViewportHeight state) ignore
        let before = beforeCompletion ()
        waitVm state pending
        before

    /// The next frame, ready or not (what the content area shows while resources load).
    let showVmFrame state = showVmFrameAfter state ignore

    /// Run tasks, timers and frames for the requested number of turns.
    let pumpVm (state: BrowserState) (iterations: int) =
        for _ in 1 .. iterations do
            waitVm state (pumpVmAsync state)
            Threading.Thread.Sleep 1

    /// A test browser with no page in its tab (no document, no script world of its own).
    let createBlankTestBrowser (width: int) (height: int) =
        let state = createBrowserState width height
        state.Callbacks <- makeChromeCallbacks state
        state

    /// Open a page in a document worker and wait until its frame is ready.
    let createDocumentTestBrowserWithUrl (width: int) (height: int) (url: string) (html: string) =
        let state = createBlankTestBrowser width height
        loadDocumentContentWithFetch state (getActiveTab state) url html 0 None
        settleVm state
        state

    /// As createDocumentTestBrowserWithUrl, returning once the page shows its first frame,
    /// ready or not (resources may still be loading).
    let createShownTestBrowserWithUrl (width: int) (height: int) (url: string) (html: string) =
        let state = createBlankTestBrowser width height
        loadDocumentContentWithFetch state (getActiveTab state) url html 0 None
        showVmFrame state
        state

    /// Closes the VM documents of a test browser's tabs (their workers).
    let closeTestBrowser (state: BrowserState) =
        for KeyValue(_, tab) in state.Tabs do closeVmTab tab

    /// Render the full UI (chrome + content + devtools + status bar) and return Cmd list.
    let renderFull (state: BrowserState) =
        settleVm state
        render state state.Width state.Height

    /// Paint as the driver does, without waiting for in-flight document operations.
    let internal renderPresentedToFb (state: BrowserState) viewportOnly =
        let height = if viewportOnly then max 1 (vmViewportHeight state) else state.Height
        let window = App.Sim.SimWindow.SimWindow(state.Width, height)
        window.RenderSingle(fun w h ->
            if viewportOnly then viewportCommands state w h
            else render state w h)

    /// Render to a framebuffer via SimWindow after settling the current view.
    let renderToFb (state: BrowserState) =
        settleVm state
        renderPresentedToFb state false

    /// Render only the page content viewport to a framebuffer, without browser chrome.
    let renderContentToFb (state: BrowserState) =
        settleVm state
        renderPresentedToFb state true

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
        state.LastVmInput |> Option.iter (waitVm state)
        redrawRequested

    /// Render bookmarks page HTML
    let renderBookmarksPage (state: BrowserState) = renderBookmarksPage state

    /// Sync bookmark bar from storage
    let syncBookmarkBar (state: BrowserState) = syncBookmarkBar state

    /// Get the active tab state
    let getActiveTab (state: BrowserState) = getActiveTab state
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
        for setting in [ "BROWSE_DUMP_DOM"; "BROWSE_GC_CENSUS" ] do
            if not (String.IsNullOrEmpty(Environment.GetEnvironmentVariable setting)) then
                invalidOp (setting + " is not available for isolated VM documents")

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

        let viewportDimension name fallback =
            match System.Int32.TryParse(System.Environment.GetEnvironmentVariable(name)) with
            | true, v when v > 0 -> v
            | _ -> fallback
        let width = viewportDimension "BROWSE_WIDTH" 1920
        let height = viewportDimension "BROWSE_HEIGHT" 1080

        // Init image decoder for browse mode (wake live host sessions on decoded completions)
        try Platform.ImageDecode.init (fun () -> Browser.ImageLoader.onResourceReady ())
        with ex -> eprintfn "[image-decode] init failed: %s" ex.Message
        let state = createBrowserState width height
        state.Callbacks <- makeChromeCallbacks state

        state.VmContentHeightOverride <- Some height

        let controlMode = argv |> Array.exists (fun a -> a = "--control")
        use renderer = new FrameRenderer(useGles)
        use wake = new Threading.AutoResetEvent(false)
        state.WakeDriver <- fun () -> wake.Set() |> ignore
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
        let waitFor (work: Threading.Tasks.Task) =
            let elapsed = Diagnostics.Stopwatch.StartNew()
            work.ContinueWith((fun (_: Threading.Tasks.Task) -> wake.Set() |> ignore),
                              Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously) |> ignore
            while not work.IsCompleted do
                drainVmCompletionsCore false state
                if elapsed.Elapsed > TimeSpan.FromMilliseconds(float (max 120000L (readyFrameLimitMs * 2L))) then
                    raise (TimeoutException("Headless document operation did not complete"))
                if not work.IsCompleted && state.DriverCompletions.IsEmpty then wake.WaitOne(50) |> ignore
            work.GetAwaiter().GetResult()
            drainVmCompletionsCore false state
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
            ensureVmFrameAsync state width height |> waitFor
            let tab = getActiveTab state
            logStage "contentReady"
            let renderSw = if traceBrowseTiming then Some (System.Diagnostics.Stopwatch.StartNew()) else None
            let cmds = viewportCommands state width height
            traceCmdStats (sprintf "headless-%s" label) cmds
            let fb = renderer.Render(width, height, cmds)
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
                let cmds = if viewportOnly then viewportCommands state width height else render state width height
                let fb = renderer.Render(width, height, cmds)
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
        controlServer.SetZoomHandler <- Some (fun level ->
            state.ZoomLevel <- max 0.2 (min 5.0 level)
            (getActiveTab state).ContentDirty <- true)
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

        let mutable exitCode = 0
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
                drainVmCompletions state
                let tab = getActiveTab state
                if tab.ContentDirty then updateContent state width height
                Threading.Thread.Sleep(10)
        else
          try
            let traceBrowseTiming = System.Environment.GetEnvironmentVariable("BROWSER_TRACE_BROWSE_TIMING") = "1"
            let sw = if traceBrowseTiming then Some (System.Diagnostics.Stopwatch.StartNew()) else None
            let logStage stage =
                match sw with
                | Some sw -> eprintfn "[browse-timing] browse.%s=%dms" stage sw.ElapsedMilliseconds
                | None -> ()
            if traceBrowseTiming then App.EngineAttribution.parent.Take() |> ignore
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

            let waitSoonTimerMs =
                App.BrowseWaitPolicy.parseSoonTimerMs (
                    System.Environment.GetEnvironmentVariable("BROWSER_WAIT_SOON_TIMER_MS") |> Option.ofObj)
            let pumpVmBurstAsync (maxTurns: int) (maxMs: int) =
                let tab = getActiveTab state
                match tab.VmDocument with
                | None -> Threading.Tasks.Task.CompletedTask
                | Some owner ->
                    let generation = tab.VmGeneration
                    tab.VmFrameCurrent <- false
                    tab.VmPumpPending <- true
                    owner.EnqueueCoalesced(
                        "pump",
                        true,
                        (fun session -> task {
                            // Pump only: the sole caller (pumpVmBurstAndEnsureFrame) always follows
                            // with ensureVmFrameAsync, so rendering a frame here would pay for a
                            // redundant full layout+paint whenever the frame is not yet ready.
                            if session.HasPendingWork then
                                do! session.PumpBurstAsync(maxTurns, maxMs)
                            else
                                do! session.PumpAsync()
                            do! owner.OnDriverAsync(fun () ->
                                if tab.VmGeneration = generation then processVmWindowCommands state tab session)
                        }),
                        (fun () ->
                            if tab.VmGeneration = generation then
                                tab.VmPumpPending <- false
                                tab.VmWakeAt <- Int64.MaxValue
                                state.WakeDriver()),
                        onSuperseded = (fun _ ->
                            if tab.VmGeneration = generation then
                                tab.VmPumpPending <- false)) :> Threading.Tasks.Task

            let pumpVmBurstAndEnsureFrame (label: string) (maxTurns: int) (maxMs: int) =
                if traceBrowseTiming then
                    let psw = System.Diagnostics.Stopwatch.StartNew()
                    pumpVmBurstAsync maxTurns maxMs |> waitFor
                    let pumpMs = psw.ElapsedMilliseconds
                    let fsw = System.Diagnostics.Stopwatch.StartNew()
                    ensureVmFrameAsync state width height |> waitFor
                    let frameMs = fsw.ElapsedMilliseconds
                    if pumpMs > 50L || frameMs > 50L then
                        eprintfn "[browse-timing] %s.pump=%dms %s.frame=%dms" label pumpMs label frameMs
                else
                    pumpVmBurstAsync maxTurns maxMs |> waitFor
                    ensureVmFrameAsync state width height |> waitFor

            let pumpBrowseWaitOnce () = pumpVmBurstAndEnsureFrame "wait" 32 100

            let pumpPostKeySettle () =
                drainVmCompletionsCore false state
                let tab = getActiveTab state
                match vmSession tab, tab.VmDocument with
                | Some session, Some owner ->
                    let wakeDelay = session.NextWakeDelayMs
                    if App.BrowseWaitPolicy.shouldPumpAfterKey
                           session.HasPendingWork (owner.TakeWork()) tab.VmFrameReady tab.VmFrameCurrent tab.ContentDirty wakeDelay then
                        if not session.HasPendingWork
                           && wakeDelay > 0
                           && wakeDelay <= App.BrowseWaitPolicy.postKeyImmediateTimerMs then
                            wake.WaitOne(wakeDelay) |> ignore
                        pumpVmBurstAndEnsureFrame
                            "key"
                            App.BrowseWaitPolicy.postKeyBurstMaxTurns
                            App.BrowseWaitPolicy.postKeyBurstMaxMs
                | _ -> ()

            let observeSettle () : App.BrowseWaitPolicy.SettleObservation =
                let tab = getActiveTab state
                let workVersion =
                    match tab.VmDocument with
                    | Some owner -> owner.WorkVersion
                    | None -> 0L
                let mutable hasInFlight = false
                let mutable completedCount = 0
                let mutable totalBytes = 0L
                let mutable lastNetworkId = -1
                for entry in tab.VmNetworkHistory do
                    if entry.EndTime.IsNone then hasInFlight <- true
                    else completedCount <- completedCount + 1
                    totalBytes <- totalBytes + int64 entry.BodySize
                    lastNetworkId <- entry.Id
                { VmGeneration = tab.VmGeneration
                  FrameReady = tab.VmFrameReady
                  ContentDirty = tab.ContentDirty
                  HasInFlightNetwork = hasInFlight
                  NetworkCount = tab.VmNetworkHistory.Length
                  NetworkCompletedCount = completedCount
                  NetworkTotalBytes = totalBytes
                  LastNetworkId = lastNetworkId
                  WorkVersion = workVersion
                  ContentWidth = tab.ContentWidth
                  ContentHeight = tab.ContentHeight
                  CmdCount = tab.ContentCmds.Length
                  Title = tab.VmTitle }

            let videoFrameReady () = vmSession (getActiveTab state) |> Option.exists (fun session -> session.HasVideoFrame)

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

            // Optional wait for network completions and scheduled document turns before capture.
            let explicitWaitMs = tryParseIntArg "--wait"
            let hasExplicitWait = explicitWaitMs.IsSome
            let waitMs =
                explicitWaitMs
                |> Option.defaultValue App.BrowseWaitPolicy.defaultWaitMs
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
                let mutable nextWakeCheckAtMs = 0L
                let mutable waitSettleState = App.BrowseWaitPolicy.initSettleState (observeSettle ())
                let mutable lastWaitPumpAtMs = -App.BrowseWaitPolicy.quiescentWaitPollMs
                while sw.ElapsedMilliseconds < int64 waitMs do
                    drainVmCompletionsCore false state
                    let tab = getActiveTab state
                    let ownerBusy = tab.VmDocument |> Option.exists (fun owner -> owner.IsBusy)
                    let ownerWork = tab.VmDocument |> Option.exists (fun owner -> owner.TakeWork())
                    let quiescentWait =
                        App.BrowseWaitPolicy.isQuiescent
                            hasExplicitWait (int64 waitMs - sw.ElapsedMilliseconds) waitSoonTimerMs sw.ElapsedMilliseconds waitSettleState
                    let shouldPump =
                        match vmSession tab, tab.VmDocument with
                        | Some session, Some _ ->
                            ownerWork
                            || not tab.VmFrameCurrent
                            || tab.ContentDirty
                            || ownerBusy
                            || (if quiescentWait then
                                    sw.ElapsedMilliseconds - lastWaitPumpAtMs >= App.BrowseWaitPolicy.quiescentWaitPollMs
                                else
                                    session.HasPendingWork
                                    || (session.NextWakeDelayMs >= 0 && sw.ElapsedMilliseconds >= nextWakeCheckAtMs))
                        | _ -> true
                    if shouldPump then
                        let wasActive =
                            match vmSession (getActiveTab state) with
                            | Some session -> session.HasPendingWork
                            | None -> false
                        let wakeDelayBefore =
                            match vmSession (getActiveTab state) with
                            | Some session -> session.NextWakeDelayMs
                            | None -> -1
                        pumpBrowseWaitOnce() |> ignore
                        lastWaitPumpAtMs <- sw.ElapsedMilliseconds
                        waitSettleState <-
                            App.BrowseWaitPolicy.advanceSettleState
                                waitSettleState wasActive wakeDelayBefore (observeSettle ())
                        nextWakeCheckAtMs <-
                            match vmSession (getActiveTab state) with
                            | Some session when session.NextWakeDelayMs > 0 ->
                                sw.ElapsedMilliseconds + int64 session.NextWakeDelayMs
                            | _ -> sw.ElapsedMilliseconds
                    let remainingMs = int (max 0L (int64 waitMs - sw.ElapsedMilliseconds))
                    let delay =
                        if quiescentWait then
                            let untilNextCheck = max 1 (int (App.BrowseWaitPolicy.quiescentWaitPollMs - (sw.ElapsedMilliseconds - lastWaitPumpAtMs)))
                            min remainingMs (min App.BrowseWaitPolicy.maxSettleSleepMs untilNextCheck)
                        else
                            match vmSession (getActiveTab state) with
                            | Some session when session.HasPendingWork -> 0
                            | Some session when session.NextWakeDelayMs = 0 -> 0
                            | Some session when session.NextWakeDelayMs > 0 ->
                                let dueInMs = max 0 (int (nextWakeCheckAtMs - sw.ElapsedMilliseconds))
                                min remainingMs (min App.BrowseWaitPolicy.maxSettleSleepMs dueInMs)
                            | _ -> min remainingMs App.BrowseWaitPolicy.maxSettleSleepMs
                    if delay > 0 then wake.WaitOne(delay) |> ignore
                let maxActiveSettleTicks = if waitSettleTicks = 0 then 0 else max waitSettleTicks App.BrowseWaitPolicy.defaultMaxActiveSettleTicks
                let remainingWaitMs () = max 0L (int64 waitMs - sw.ElapsedMilliseconds)
                let hasActiveWork () =
                    match vmSession (getActiveTab state) with
                    | Some session -> session.HasPendingWork
                    | None -> false
                let nextWakeDelayMs () =
                    match vmSession (getActiveTab state) with
                    | Some session -> session.NextWakeDelayMs
                    | None -> -1
                let settleSw = System.Diagnostics.Stopwatch.StartNew()
                let sleepForSoonTimer (quiescentActiveSoonWait: bool) =
                    match vmSession (getActiveTab state) with
                    | Some session ->
                        if not session.HasPendingWork then
                            let sleepMs = App.BrowseWaitPolicy.soonTimerSleepMs waitSoonTimerMs hasExplicitWait (remainingWaitMs ()) session.NextWakeDelayMs
                            if sleepMs > 0 then wake.WaitOne(sleepMs) |> ignore
                        elif quiescentActiveSoonWait then
                            let sleepMs = min App.BrowseWaitPolicy.maxSettleSleepMs (max 1 (waitSoonTimerMs - int settleSw.ElapsedMilliseconds))
                            if sleepMs > 0 then wake.WaitOne(sleepMs) |> ignore
                    | None -> ()
                let idleSettleLimitMs = max 2000L (int64 waitMs)
                let activeSettleLimitMs =
                    match System.Environment.GetEnvironmentVariable("BROWSER_ACTIVE_SETTLE_MS") with
                    | null | "" -> App.BrowseWaitPolicy.activeSettleLimitMs hasExplicitWait waitMs readyFrameLimitMs
                    | raw ->
                        match System.Int64.TryParse(raw) with
                        | true, value when value > 0L -> value
                        | _ -> max 20000L (int64 waitMs)
                let mutable settleState = App.BrowseWaitPolicy.initSettleState (observeSettle ())
                if App.BrowseWaitPolicy.isQuiescent true 0L waitSoonTimerMs 0L waitSettleState then
                    settleState <- { settleState with QuiescentTicks = 1 }
                while App.BrowseWaitPolicy.shouldContinueSettling
                          waitSoonTimerMs
                          hasExplicitWait
                          (remainingWaitMs ())
                          waitSettleTicks
                          maxActiveSettleTicks
                          idleSettleLimitMs
                          activeSettleLimitMs
                          settleSw.ElapsedMilliseconds
                          (hasActiveWork ())
                          (nextWakeDelayMs ())
                          settleState do
                    let wasActive = hasActiveWork ()
                    let wakeDelayBefore = nextWakeDelayMs ()
                    pumpBrowseWaitOnce()
                    settleState <-
                        App.BrowseWaitPolicy.advanceSettleState
                            settleState wasActive wakeDelayBefore (observeSettle ())
                    let quiescentActiveSoonWait =
                        wasActive
                        && not hasExplicitWait
                        && settleState.QuiescentTicks >= 1
                        && settleSw.ElapsedMilliseconds < int64 waitSoonTimerMs
                        && not (App.BrowseWaitPolicy.isQuiescent hasExplicitWait (remainingWaitMs ()) waitSoonTimerMs settleSw.ElapsedMilliseconds settleState)
                    sleepForSoonTimer quiescentActiveSoonWait
                let finiteAnimRemainingMs () =
                    match vmSession (getActiveTab state) with
                    | Some session -> session.FiniteAnimationRemainingMs
                    | None -> 0
                let animSw = System.Diagnostics.Stopwatch.StartNew()
                let mutable animRem = finiteAnimRemainingMs ()
                while animRem > 0 && animSw.ElapsedMilliseconds < 2000L do
                    Threading.Thread.Sleep(min 50 (max 16 animRem))
                    pumpBrowseWaitOnce()
                    animRem <- finiteAnimRemainingMs ()
            logStage "wait"
            if traceBrowseTiming then
                for b in App.EngineAttribution.parent.Take() |> Array.sortByDescending (fun b -> b.Ms) do
                    if b.Ms >= 5.0 then
                        eprintfn "[browse-attr] %s ms=%.1f count=%d bytes=%d" b.Name b.Ms b.Count b.Bytes

            let runtimeDiagRequested =
                asyncDebugEnabled
                || Environment.GetEnvironmentVariable("JS_BUILTIN_COUNTERS") = "1"
                || (let v = Environment.GetEnvironmentVariable("JS_SHAPE_STATS") in not (String.IsNullOrEmpty v) && v <> "0")
                || not (String.IsNullOrEmpty(Environment.GetEnvironmentVariable("JS_GC_PAUSE_LOG")))
            if runtimeDiagRequested then
                match (getActiveTab state).VmDocument with
                | Some owner ->
                    let diagnostics = owner.Enqueue((fun session -> session.RuntimeDiagnosticsAsync()), ignore)
                    waitFor diagnostics
                    for line in diagnostics.GetAwaiter().GetResult() do eprintfn "%s" line
                | None -> ()

            if browseDomSummaryDebugEnabled then
                let entries = (getActiveTab state).VmNetworkHistory
                let networkSummary =
                    entries
                    |> List.map (fun n -> sprintf "%d:%d:%d:%s" n.Id n.Status n.BodySize n.Url)
                    |> fun entries -> String.Join(" | ", entries)
                eprintfn "[browse-network-summary] %s" networkSummary

            // Capture the document after its frame barrier.
            let _fb0 = renderFrame "initial"
            logStage "renderFrameInitial"

            printfn "RENDER-COMPLETE"

            // --dump-dom <file>: the live DOM (shadow trees included) with each element's
            // computed display / visibility / opacity and its box, as indented text.
            let dumpDom path =
                match (getActiveTab state).VmDocument with
                | Some owner ->
                    let dump =
                        owner.Enqueue((fun session -> session.EvaluateStringAsync (dumpScriptSource ())), ignore)
                    waitFor dump
                    IO.File.WriteAllText(path, dump.Result)
                    printfn "Wrote DOM dump %s (%d chars)" path dump.Result.Length
                | None -> eprintfn "[dump-dom] no VM document"
            let argument flag =
                argv |> Array.tryFindIndex ((=) flag) |> Option.bind (fun i -> Array.tryItem (i + 1) argv)
            let dumpPath = argument "--dump-dom"
            dumpPath |> Option.iter dumpDom
            // --dump-html <file>: post-JS serialized document HTML (for CLR fast-layout replay on SPA sites).
            argument "--dump-html" |> Option.iter (fun path ->
                match (getActiveTab state).VmDocument with
                | Some owner ->
                    let script =
                        "(() => { const dt = document.doctype; const d = dt ? '<!DOCTYPE ' + dt.name + (dt.publicId ? ' PUBLIC \"' + dt.publicId + '\"' : '') + (dt.systemId ? ' \"' + dt.systemId + '\"' : '') + '>\\n' : ''; return d + (document.documentElement ? document.documentElement.outerHTML : ''); })()"
                    let dump = owner.Enqueue((fun session -> session.EvaluateStringAsync script), ignore)
                    waitFor dump
                    IO.File.WriteAllText(path, dump.Result)
                    printfn "Wrote HTML dump %s (%d chars)" path dump.Result.Length
                | None -> eprintfn "[dump-html] no VM document")

            // Exercise the same focus traversal and handlers as a control client.
            match argument "--key" with
            | Some key ->
                pressKeyInPageAsync state key |> waitFor
                pumpPostKeySettle()
                renderFrame "key" |> ignore
                dumpPath |> Option.iter (fun path -> dumpDom (path + ".key"))
            | None -> ()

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
            if scrollSteps > 0 && (argument "--key").IsSome then
                dumpPath |> Option.iter (fun path -> dumpDom (path + ".scroll"))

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
                    renderFrame (sprintf "click-%.0f-%.0f" cx cy) |> ignore
                else
                    eprintfn "[browse] No link at click position"
          with ex ->
            eprintfn "[browse] ERROR: %s" ex.Message
            exitCode <- 1

        (controlServer :> System.IDisposable).Dispose()
        for KeyValue(_, tab) in state.Tabs do
            let session = vmSession tab
            closeVmTab tab
            session |> Option.iter (fun worker ->
                try worker.Completion.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult() |> ignore
                with _ -> ())
        exitCode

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

    // Static rendering oracle (no page scripts): --render [--out dir] file1.html file2.html ...
    elif argv.Length > 1 && argv.[0] = "--render" then
        // Init image decoder for render mode (sync so images load before render)
        try Platform.ImageDecode.init ignore
        with ex -> eprintfn "[image-decode] init failed: %s" ex.Message
        Browser.ImageService.setSyncMode true

        let viewportDimension name fallback =
            match System.Int32.TryParse(System.Environment.GetEnvironmentVariable(name)) with
            | true, v when v > 0 -> v
            | _ -> fallback
        let renderW = viewportDimension "BROWSE_WIDTH" 1920
        let renderH = viewportDimension "BROWSE_HEIGHT" 1080
        let waitMs =
            match System.Int32.TryParse(System.Environment.GetEnvironmentVariable("RENDER_WAIT_MS")) with
            | true, v when v >= 0 -> v
            | _ -> 2000

        let outDir =
            argv |> Array.tryFindIndex (fun a -> a = "--out")
            |> Option.bind (fun i -> if i + 1 < argv.Length then Some argv.[i + 1] else None)
        match outDir with
        | Some dir -> try System.IO.Directory.CreateDirectory(dir) |> ignore with _ -> ()
        | None -> ()

        let mutable i = 1
        while i < argv.Length do
            let arg = argv.[i]
            if arg = "--out" then
                i <- i + 2
            else
                i <- i + 1
                let isHttp = Browser.UrlService.isHttpUrl arg
                let name =
                    if isHttp then
                        try System.Uri(arg).Host with _ -> "page"
                    else System.IO.Path.GetFileNameWithoutExtension(arg)
                let outPath =
                    match outDir with
                    | Some dir -> System.IO.Path.Combine(dir, sprintf "render-%s.png" name)
                    | None -> sprintf "/tmp/browser-%s.png" name
                try
                    let baseUrl, html =
                        if isHttp then
                            arg, Browser.NetworkService.fetchString arg
                        else
                            let fullPath = System.IO.Path.GetFullPath(arg)
                            System.Uri(fullPath).AbsoluteUri, System.IO.File.ReadAllText(fullPath)
                    // First pass: triggers async image decodes
                    App.Sim.SimRunner.renderOnceWithBase html renderW renderH baseUrl |> ignore
                    if waitMs > 0 then Threading.Thread.Sleep(waitMs)
                    // Second pass: images are now in cache
                    let fb = App.Sim.SimRunner.renderOnceWithBase html renderW renderH baseUrl
                    App.Sim.ImageCompare.writePng outPath fb
                    printfn "Wrote %s (%dx%d)" outPath renderW renderH
                with ex ->
                    eprintfn "Error rendering %s: %s" arg ex.Message
        0

    // Run JS file with baseline JIT: --baseline-run <file.js>
    elif argv.Length > 1 && argv.[0] = "--baseline-run" then
        if Array.contains "--rjs-worker" argv then
            let compile _ source =
                let entry = App.RjsSharedHost.compilePageSource source
                System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(entry)
            Js.Program.runWithScriptCompiler compile argv
        else Js.Program.main argv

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

    // Determine initial URL. Headful startup shows the window first, then lets
    // the window loop run the expensive navigation work.
    let initialUrl =
        if argv.Length > 0 then argv.[0] else ""

    let defaultHtml = "<html><body><h1>Hello, Browser!</h1><p>Welcome to the web browser.</p></body></html>"
    // When opening a URL, leave the spare worker for its navigation.
    if initialUrl = "" then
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

    // Video frames and other VM resource completions wake their owning document.
    try Platform.ImageDecode.init (fun () -> Browser.ImageLoader.onResourceReady ())
    with ex -> eprintfn "[image-decode] init failed: %s (image decode disabled)" ex.Message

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
    let mutable captureEnabled = false
    let mutable nextCaptureFrame = 0L
    let mutable captureSource = ValueNone
    let mutable pendingCapture: (int64 * Threading.Tasks.TaskCompletionSource<byte[]> * int) voption = ValueNone
    let mutable heldCapture: Cmd list voption = ValueNone
    // Rbt.Platform 0.1.0 calls onRender after acquiring a buffer and attaches,
    // damages and commits that buffer once per call. Initial configure commits
    // have no buffer. This ordinal is Composit's wl_surface ContentCommit.
    let mutable contentCommit = 0UL
    if waylandBackend then
        controlServer.SetVideoCaptureHandler <- Some (fun enabled ->
            if enabled <> captureEnabled then
                Video.setExternalClock enabled
                captureEnabled <- enabled
                heldCapture <- ValueNone
                captureSource <- ValueNone
                nextCaptureFrame <- 0L)
        controlServer.StepVideoCaptureHandler <- Some (fun index ->
            if not captureEnabled then invalidOp "Video capture clock is not armed"
            if heldCapture.IsSome then invalidOp "Acknowledge the preceding video capture before stepping"
            if index <> nextCaptureFrame then invalidOp $"Expected video frame {nextCaptureFrame}"
            let completion = Threading.Tasks.TaskCompletionSource<byte[]>(Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
            let timeout = window.SetTimeout(25_000, fun () ->
                if completion.TrySetException(TimeoutException($"Video frame {index} did not paint within 25 seconds")) then
                    pendingCapture <- ValueNone
                    heldCapture <- ValueNone)
            pendingCapture <- ValueSome (index, completion, timeout)
            completion.Task)
        controlServer.AckVideoCaptureHandler <- Some (fun index ->
            if heldCapture.IsNone || index <> nextCaptureFrame then invalidOp "No matching video capture to acknowledge"
            heldCapture <- ValueNone
            nextCaptureFrame <- index + 1L)

    let correlateCapture commands =
        match pendingCapture with
        | ValueNone -> ()
        | ValueSome (index, completion, timeout) ->
            let viewport = rect 0.0 0.0 (float state.Width) (float state.Height)
            let draws pixels = drawsVideoFrame viewport pixels commands
            let step =
                match captureSource with
                | ValueSome sessionId ->
                    match Video.stepCaptureFrame sessionId index with
                    | Video.Current frame when not (draws frame.Pixels) -> Video.Waiting
                    | result -> result
                | ValueNone -> Video.findCaptureFrame draws
            match step with
            | Video.Current frame when frame.Frame = index ->
                captureSource <- ValueSome frame.SessionId
                // Keep submitting these ordinary display commands until the
                // compositor capture is acknowledged. Unrelated redraws cannot
                // replace the verified media frame before the recorder sees it.
                heldCapture <- ValueSome commands
                let commit = contentCommit
                let reply =
                    Rbt.Stdlib.Json.toUtf8 (
                        Rbt.Stdlib.Json.Object [
                            "frame", Rbt.Stdlib.Json.Number (float index)
                            "ptsUs", Rbt.Stdlib.Json.Number (float frame.PtsUs)
                            "fpsNum", Rbt.Stdlib.Json.Number (float frame.FpsNum)
                            "fpsDen", Rbt.Stdlib.Json.Number (float frame.FpsDen)
                            "commit", Rbt.Stdlib.Json.Number (float commit)
                        ])
                // The Wayland adapter runs this timer only after raster and commit.
                // The recorder additionally fences on the compositor's ordinal,
                // because the FIFO response and Wayland request use different fds.
                window.SetTimeout(0, fun () ->
                    if completion.TrySetResult(reply) then
                        pendingCapture <- ValueNone
                        window.ClearTimeout(timeout)) |> ignore
            | Video.Unavailable reason ->
                pendingCapture <- ValueNone
                window.ClearTimeout(timeout)
                completion.SetException(InvalidOperationException(reason))
            | _ -> ()

    let captureScreenshot viewportOnly =
        try
            let width = state.Width
            let height = if viewportOnly then vmViewportHeight state else state.Height
            let sim = App.Sim.SimWindow.SimWindow(width, height)
            let cmds = if viewportOnly then viewportCommands state width height else render state width height
            sim.RenderSingle(fun _ _ -> cmds) |> App.Sim.ImageCompare.writePngToBytes
        with ex ->
            eprintfn "[screenshot] EXCEPTION: %s" (ex.ToString())
            raise ex
    let afterReady capture =
        let completion = System.Threading.Tasks.TaskCompletionSource<byte[]>(
                            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
        let rec schedule () =
            let tab = getActiveTab state
            let width, height = state.Width, vmViewportHeight state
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
                        let view = state.Width, vmViewportHeight state, state.ZoomLevel,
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
    controlServer.AdvanceVideoClockHandler <- Some (fun arg ->
        let utf8 (s: string) = Text.Encoding.UTF8.GetBytes s
        match arg with
        | "on" ->
            Video.setVirtualClock true
            System.Threading.Tasks.Task.FromResult(utf8 "ok")
        | "off" ->
            Video.setVirtualClock false
            System.Threading.Tasks.Task.FromResult(utf8 "ok")
        | text ->
            match Int64.TryParse(text, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
            | true, deltaUs when deltaUs > 0L ->
                let advanced = Video.advanceVirtualClock deltaUs
                if not advanced then System.Threading.Tasks.Task.FromResult(utf8 "0")
                else
                    let doneTcs = System.Threading.Tasks.TaskCompletionSource<byte[]>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
                    let pumpTask = pumpVmAsync state
                    pumpTask.ContinueWith(Action<System.Threading.Tasks.Task>(fun finished ->
                        state.DriverCompletions.Enqueue(fun () ->
                            if finished.IsFaulted then
                                doneTcs.TrySetException(finished.Exception.GetBaseException()) |> ignore
                            else
                                window.RequestRedraw()
                                window.SetTimeout(0, fun () -> doneTcs.TrySetResult(utf8 "1") |> ignore) |> ignore)
                        state.WakeDriver()), System.Threading.Tasks.TaskScheduler.Default) |> ignore
                    doneTcs.Task
            | _ -> invalidArg "clock" "Expected on, off, or positive microseconds")
    controlServer.NavigateHandler <- Some (fun nextUrl ->
        pendingNavigate <- None
        deferInitialNavigate <- false
        navigate state nextUrl
        window.RequestRedraw())
    controlServer.GetUrlHandler <- Some (fun () -> (getActiveTab state).History.Current)
    controlServer.GetHtmlHandler <- Some (fun () -> (getActiveTab state).CurrentHtml)
    controlServer.SetZoomHandler <- Some (fun level ->
        state.ZoomLevel <- max 0.2 (min 5.0 level)
        (getActiveTab state).ContentDirty <- true)
    controlServer.GetZoomHandler <- Some (fun () -> state.ZoomLevel)
    controlServer.SetScrollHandler <- Some (fun offset ->
        match state.ContentViewport with
        | Some viewport ->
            let tab = getActiveTab state
            let limit = max 0.0 (tab.ContentHeight * state.ZoomLevel - viewport.Height)
            tab.ContentScrollY.Value <- max 0.0 (min limit offset)
            window.RequestRedraw()
        | None -> ())
    controlServer.GetScrollHandler <- Some (fun () -> (getActiveTab state).ContentScrollY.Peek())
    controlServer.GetViewportHandler <- Some (fun () -> state.Width, vmViewportHeight state)
    controlServer.GetShellGeometryHandler <- Some (fun () ->
        match state.Frame, state.ContentViewport, Chrome.geometry state.Chrome with
        | Some frame, Some content, Some chrome
            when frame.Root.Size.W = float state.Width && frame.Root.Size.H = float state.Height ->
            let tab = getActiveTab state
            let maxY = max 0.0 (tab.ContentHeight * state.ZoomLevel - content.Height)
            let jsonRect (r: {| x: float; y: float; width: float; height: float |}) =
                Rbt.Stdlib.Json.Object [
                    "x", Rbt.Stdlib.Json.Number r.x
                    "y", Rbt.Stdlib.Json.Number r.y
                    "width", Rbt.Stdlib.Json.Number r.width
                    "height", Rbt.Stdlib.Json.Number r.height
                ]
            Some (Rbt.Stdlib.Json.toUtf8 (
                Rbt.Stdlib.Json.Object [
                    "tabStrip", jsonRect chrome.tabStrip
                    "newTab", jsonRect chrome.newTab
                    "tabs", Rbt.Stdlib.Json.Array [
                        for t in chrome.tabs ->
                            Rbt.Stdlib.Json.Object [
                                "id", Rbt.Stdlib.Json.Number (float t.id)
                                "active", Rbt.Stdlib.Json.Bool t.active
                                "select", jsonRect t.select
                                "close", jsonRect t.close
                            ]
                    ]
                    "toolbar", Rbt.Stdlib.Json.Object [
                        "back", jsonRect chrome.toolbar.back
                        "forward", jsonRect chrome.toolbar.forward
                        "reload", jsonRect chrome.toolbar.reload
                        "address", jsonRect chrome.toolbar.address
                        "bookmark", jsonRect chrome.toolbar.bookmark
                        "settings", jsonRect chrome.toolbar.settings
                    ]
                    "content", Rbt.Stdlib.Json.Object [
                        "x", Rbt.Stdlib.Json.Number content.X
                        "y", Rbt.Stdlib.Json.Number content.Y
                        "width", Rbt.Stdlib.Json.Number content.Width
                        "height", Rbt.Stdlib.Json.Number content.Height
                    ]
                    "scroll", Rbt.Stdlib.Json.Object [
                        "y", Rbt.Stdlib.Json.Number (max 0.0 (min maxY (tab.ContentScrollY.Peek())))
                        "maxY", Rbt.Stdlib.Json.Number maxY
                    ]
                    "loading", Rbt.Stdlib.Json.Bool (state.Chrome.IsLoading.Peek())
                    "frameReady", Rbt.Stdlib.Json.Bool (tab.VmFrameReady || tab.PdfViewer.IsSome)
                ]))
        | _ -> None)
    controlServer.ClickHandler <- Some (fun (x, y) ->
        clickContentAtAsync state x y)
    controlServer.KeyPressHandler <- Some (pressKeyInPageAsync state)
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
                if controlServer.HasPendingCommands then
                    try window.RequestRedraw() with _ -> ()
                Threading.Thread.Sleep(5))
        thread.IsBackground <- true
        thread.Name <- "BrowserControlPump"
        thread.Start()
        thread

    // Run
    printfn "Starting browser (%dx%d)" width height
    let renderToShm = useGles && (not waylandBackend || softwareGles)
    use gl = new FrameRenderer(true)
    window.Run(
        (fun ev -> drainVmCompletions state; handleInput state window ev),
        (fun w h ->
            state.Width <- w
            state.Height <- h
            drainVmCompletions state
            controlServer.ProcessCommands()
            runPendingNavigate()
            if waylandBackend then contentCommit <- contentCommit + 1UL
            let commands =
                match heldCapture with
                | ValueSome commands -> commands
                | ValueNone ->
                    let commands = render state w h
                    correlateCapture commands
                    commands
            if renderToShm && w > 0 && h > 0 then
                [Cmd.Blit(gl.Render(w, h, commands), vec2 0.0 0.0, 1.0)]
            else commands))

    controlPumpRunning <- false
    try controlPumpThread.Join(100) |> ignore with _ -> ()
    (controlServer :> System.IDisposable).Dispose()
    for KeyValue(_, tab) in state.Tabs do
        closeVmTab tab
    0

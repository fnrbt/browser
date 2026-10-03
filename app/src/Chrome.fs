/// Browser chrome (tab strip, toolbar, URL bar, bookmark bar), built on Wisp.
///
/// The element tree is retained: it is built once per ChromeState and then only mutated on the
/// UI thread. Chrome signals (Url, IsLoading, ...) may be written from anywhere, so nothing in
/// the tree subscribes to them — they are read at paint time, and structural changes (tabs,
/// bookmarks) are detected in `render` and applied there.
module App.Chrome

open Rbt.Renderer
open Wisp.Reactive
open Wisp.Layout
open App.Shell.TextField

module ChromeColors =
    let toolbar = Color.rgb 38uy 38uy 48uy
    let tabBar = Color.rgb 30uy 30uy 38uy
    let activeTab = Color.rgb 50uy 50uy 62uy
    let inactiveTab = Color.rgb 35uy 35uy 45uy
    let urlBar = Color.rgb 25uy 25uy 32uy
    let urlBarFocused = Color.rgb 20uy 20uy 28uy
    let urlBarBorder = Color.rgb 60uy 60uy 75uy
    let urlBarBorderFocused = Color.rgb 100uy 140uy 255uy
    let urlText = Color.rgb 220uy 220uy 220uy
    let urlSelection = Color.rgb 60uy 90uy 160uy
    let navButton = Color.rgb 180uy 180uy 180uy
    let navButtonHover = Color.rgb 255uy 255uy 255uy
    let navButtonDisabled = Color.rgb 80uy 80uy 90uy
    let text = Color.rgb 228uy 230uy 234uy
    let textDim = Color.rgb 150uy 154uy 162uy
    let bookmarked = Color.rgb 255uy 200uy 50uy

type TabInfo = {
    Id: int
    Title: string
    Url: string
}

type ChromeState = {
    Tabs: RefSignal<TabInfo list>
    ActiveTabId: Signal<int>
    Url: Signal<string>
    CanGoBack: Signal<bool>
    CanGoForward: Signal<bool>
    IsLoading: Signal<bool>
    UrlInput: Signal<string>
    UrlField: TextField
    UrlInputFocusId: int
    SearchEngine: Signal<string>
    IsBookmarked: Signal<bool>
    /// Bumped (on the UI thread, from `render`) when tabs or bookmarks change shape.
    Structure: Signal<int>
    mutable Root: Element option
    mutable SeenTabs: TabInfo list
    mutable SeenActiveTab: int
    mutable SeenBookmarks: (string * string) list
    mutable Captured: Element option
    mutable LastHover: (bool -> unit) option
}

let defaultSearchEngine = "https://www.google.com/search?q=%s"

let createChromeState () =
    let urlInput = signal ""
    let field =
        TextField(urlInput, "Search or enter URL...",
                  { FontSize = 13.0
                    Text = ChromeColors.urlText
                    Placeholder = ChromeColors.textDim
                    Selection = ChromeColors.urlSelection
                    Caret = ChromeColors.urlText })
    { Tabs = refSignal [ { Id = 0; Title = "New Tab"; Url = "" } ]
      ActiveTabId = signal 0
      Url = signal ""
      CanGoBack = signal false
      CanGoForward = signal false
      IsLoading = signal false
      UrlInput = urlInput
      UrlField = field
      UrlInputFocusId = field.FocusId
      SearchEngine = signal defaultSearchEngine
      IsBookmarked = signal false
      Structure = signal 0
      Root = None
      SeenTabs = []
      SeenActiveTab = 0
      SeenBookmarks = []
      Captured = None
      LastHover = None }

type ChromeCallbacks = {
    OnNavigate: string -> unit
    OnBack: unit -> unit
    OnForward: unit -> unit
    OnReload: unit -> unit
    OnNewTab: unit -> unit
    OnCloseTab: int -> unit
    OnSelectTab: int -> unit
    OnToggleBookmark: unit -> unit
    OnOpenSettings: unit -> unit
}

let defaultCallbacks = {
    OnNavigate = fun _ -> ()
    OnBack = fun () -> ()
    OnForward = fun () -> ()
    OnReload = fun () -> ()
    OnNewTab = fun () -> ()
    OnCloseTab = fun _ -> ()
    OnSelectTab = fun _ -> ()
    OnToggleBookmark = fun () -> ()
    OnOpenSettings = fun () -> ()
}

let private normalizeUrl (rawUrl: string) (searchEngine: string) =
    let url = rawUrl.Trim()
    if url = "" then ""
    elif url.StartsWith("http://") || url.StartsWith("https://") || url.StartsWith("file://") || url.StartsWith("browser://") then url
    elif url.Contains(".") && not (url.Contains(" ")) then "https://" + url
    else
        // Search query — encode and build search URL
        let encoded = System.Uri.EscapeDataString(url)
        searchEngine.Replace("%s", encoded)

/// Text whose string and colour are read when laid out / painted (no reactive subscription).
let private glyphText (size: float) (color: unit -> Color) (s: unit -> string) : Element =
    let e = Element()
    let font = Font.regular ()
    let lineH = Text.ascender font size - Text.descender font size
    e.LayoutFn <- fun e c -> e.Size <- BoxConstraints.constrain c { W = Text.measureWidth font size (s ()); H = lineH }
    e.PaintFn <- fun _ x y ->
        [ DrawGlyphs(vec2 x (y + Text.ascender font size), Text.layout font size (s ()), Solid(color ())) ]
    e

let private navButton (icon: unit -> string) (size: float) (enabled: unit -> bool) (idle: unit -> Color) onClick =
    let hovered = signal false
    let color () =
        if not (enabled ()) then ChromeColors.navButtonDisabled
        elif hovered.Peek() then ChromeColors.navButtonHover
        else idle ()
    hoverable (fun h -> hovered.Value <- h)
        (clickable (fun () -> if enabled () then onClick ())
            (padXY 7.0 4.0 (glyphText size color icon)))

let private always () = true
let private navIdle () = ChromeColors.navButton

let private tabWidget (state: ChromeState) (callbacks: unit -> ChromeCallbacks) (tab: TabInfo) (isActive: bool) =
    let hovered = signal false
    let bg () =
        if isActive then ChromeColors.activeTab
        elif hovered.Peek() then ChromeColors.inactiveTab
        else ChromeColors.tabBar
    let title = if tab.Title.Length > 20 then tab.Title.Substring(0, 17) + "..." else tab.Title
    hoverable (fun h -> hovered.Value <- h)
        (clickable (fun () -> (callbacks ()).OnSelectTab tab.Id)
            (roundedBackgroundf 4.0 bg
                (padXY 12.0 5.0
                    (rowA MStart CCenter 8.0 [
                        text 12.0 (if isActive then ChromeColors.text else ChromeColors.textDim) title
                        show (fun () -> isActive || hovered.Value) (fun () ->
                            clickable (fun () -> (callbacks ()).OnCloseTab tab.Id)
                                (text 10.0 ChromeColors.textDim "✕"))
                    ]))))

let private tabBarHeight = 28.0
let private toolbarHeight = 34.0
let private bookmarkBarHeight = 20.0

let private tabBar (state: ChromeState) (callbacks: unit -> ChromeCallbacks) =
    background ChromeColors.tabBar
        (heightBox tabBarHeight
            (padXY 4.0 2.0
                (dyn (fun () -> state.Structure.Value) (fun () ->
                    let active = state.ActiveTabId.Peek()
                    rowA MStart CCenter 2.0 [
                        for tab in state.Tabs.Peek() -> tabWidget state callbacks tab (tab.Id = active)
                        yield navButton (fun () -> "+") 16.0 always navIdle (fun () -> (callbacks ()).OnNewTab())
                    ]))))

let private urlBar (state: ChromeState) =
    let field = state.UrlField
    let padX, padY = 10.0, 4.0
    let child = field.Element
    let e = Element()
    child.Parent <- Some e
    e.Children.Add child
    e.LayoutFn <- fun e c ->
        let innerW = max 0.0 (c.MaxW - 2.0 * padX)
        child.Layout { MinW = innerW; MaxW = innerW; MinH = 0.0; MaxH = max 0.0 (c.MaxH - 2.0 * padY) }
        e.Size <- BoxConstraints.constrain c { W = c.MaxW; H = child.Size.H + 2.0 * padY }
        child.X <- padX
        child.Y <- (e.Size.H - child.Size.H) / 2.0
    e.PaintFn <- fun e x y ->
        let focused = field.IsFocused
        let border = if focused then ChromeColors.urlBarBorderFocused else ChromeColors.urlBarBorder
        let bg = if focused then ChromeColors.urlBarFocused else ChromeColors.urlBar
        [ FillRoundedRect(rect x y e.Size.W e.Size.H, 4.0<px>, border)
          FillRoundedRect(rect (x + 1.0) (y + 1.0) (e.Size.W - 2.0) (e.Size.H - 2.0), 3.0<px>, bg) ]
        @ child.Paint(x, y)
    // A click on the padding still lands in the field.
    e.OnPointer <- Some(fun kind lx _ -> match kind with Down -> field.FocusAt(lx - padX) | _ -> ())
    e

let private toolbar (state: ChromeState) (callbacks: unit -> ChromeCallbacks) =
    state.UrlField.OnSubmit <- fun rawUrl ->
        let finalUrl = normalizeUrl rawUrl (state.SearchEngine.Peek())
        if finalUrl <> "" then (callbacks ()).OnNavigate finalUrl
    background ChromeColors.toolbar
        (heightBox toolbarHeight
            (padXY 8.0 4.0
                (rowA MStart CCenter 4.0 [
                    navButton (fun () -> "◀") 14.0 (fun () -> state.CanGoBack.Peek()) navIdle (fun () -> (callbacks ()).OnBack())
                    navButton (fun () -> "▶") 14.0 (fun () -> state.CanGoForward.Peek()) navIdle (fun () -> (callbacks ()).OnForward())
                    navButton (fun () -> "↻") 16.0 always navIdle (fun () -> (callbacks ()).OnReload())
                    expanded 1 (urlBar state)
                    navButton (fun () -> if state.IsBookmarked.Peek() then "★" else "☆") 16.0 always
                        (fun () -> if state.IsBookmarked.Peek() then ChromeColors.bookmarked else ChromeColors.navButton)
                        (fun () -> (callbacks ()).OnToggleBookmark())
                    navButton (fun () -> "⚙") 15.0 always navIdle (fun () -> (callbacks ()).OnOpenSettings())
                ])))

/// Bookmark bar data: list of (title, url) pairs for display
let mutable bookmarkBarItems : (string * string) list = []

let chromeHeight =
    if bookmarkBarItems.IsEmpty then 62.0 else 82.0

let private bookmarkBar (state: ChromeState) (callbacks: unit -> ChromeCallbacks) =
    dyn (fun () -> state.Structure.Value) (fun () ->
        if bookmarkBarItems.IsEmpty then empty
        else
            background ChromeColors.tabBar
                (heightBox bookmarkBarHeight
                    (padXY 8.0 2.0
                        (rowA MStart CCenter 4.0 [
                            for (title, url) in bookmarkBarItems ->
                                let hovered = signal false
                                let bg () = if hovered.Peek() then ChromeColors.activeTab else ChromeColors.tabBar
                                let displayTitle = if title.Length > 20 then title.Substring(0, 17) + "..." else title
                                hoverable (fun h -> hovered.Value <- h)
                                    (clickable (fun () -> (callbacks ()).OnNavigate url)
                                        (roundedBackgroundf 3.0 bg (padXY 8.0 2.0 (text 11.0 ChromeColors.textDim displayTitle))))
                        ]))))

let private chromeElement (state: ChromeState) (callbacks: unit -> ChromeCallbacks) : Element =
    columnA MStart CStretch 0.0 [
        tabBar state callbacks
        toolbar state callbacks
        bookmarkBar state callbacks
    ]

let private ensureRoot (state: ChromeState) (callbacks: unit -> ChromeCallbacks) : Element =
    match state.Root with
    | Some root -> root
    | None ->
        let root = createRoot (fun _ -> chromeElement state callbacks)
        state.Root <- Some root
        root

let rec private invalidate (e: Element) =
    e.NeedsLayout <- true
    for child in e.Children do invalidate child

/// Lay out and paint the chrome at the top of a window `width` wide.
/// Returns the draw commands and the height the chrome occupies.
let render (state: ChromeState) (callbacks: unit -> ChromeCallbacks) (width: float) : Cmd list * float =
    let root = ensureRoot state callbacks
    let tabs = state.Tabs.Peek()
    let active = state.ActiveTabId.Peek()
    if not (obj.ReferenceEquals(tabs, state.SeenTabs)) || active <> state.SeenActiveTab
       || not (obj.ReferenceEquals(bookmarkBarItems, state.SeenBookmarks)) then
        state.SeenTabs <- tabs
        state.SeenActiveTab <- active
        state.SeenBookmarks <- bookmarkBarItems
        state.Captured <- None
        state.LastHover <- None
        state.Structure.Value <- state.Structure.Peek() + 1
    // Labels are read at layout time rather than subscribed to, so measure the (small) tree afresh.
    invalidate root
    root.Layout { MinW = width; MaxW = width; MinH = 0.0; MaxH = 1.0e6 }
    root.Paint(0.0, 0.0), root.Size.H

// -- input ------------------------------------------------------------------

let rec private absPos (e: Element) : float * float =
    match e.Parent with
    | Some p -> let px, py = absPos p in px + e.X, py + e.Y
    | None -> e.X, e.Y

/// True when the point is inside the laid-out chrome.
let contains (state: ChromeState) (x: float) (y: float) =
    match state.Root with
    | Some root -> x >= 0.0 && x < root.Size.W && y >= 0.0 && y < root.Size.H
    | None -> false

/// Left button pressed. Returns true when a chrome control took the press.
let pointerDown (state: ChromeState) (x: float) (y: float) : bool =
    state.UrlField.Blur()
    match state.Root with
    | Some root ->
        match hitTest root x y with
        | Some(e, lx, ly) ->
            state.Captured <- Some e
            e.OnPointer |> Option.iter (fun handler -> handler Down lx ly)
            true
        | None ->
            state.Captured <- None
            false
    | None -> false

/// Pointer moved: drives drags on the captured control and hover highlights.
let pointerMove (state: ChromeState) (x: float) (y: float) =
    match state.Root with
    | Some root ->
        match state.Captured with
        | Some e ->
            let ax, ay = absPos e
            e.OnPointer |> Option.iter (fun handler -> handler Move (x - ax) (y - ay))
        | None -> ()
        let hover = hoverTest root x y
        let same =
            match hover, state.LastHover with
            | Some a, Some b -> obj.ReferenceEquals(a, b)
            | None, None -> true
            | _ -> false
        if not same then
            state.LastHover |> Option.iter (fun f -> f false)
            hover |> Option.iter (fun f -> f true)
            state.LastHover <- hover
    | None -> ()

let pointerUp (state: ChromeState) (x: float) (y: float) =
    match state.Captured with
    | Some e ->
        let ax, ay = absPos e
        e.OnPointer |> Option.iter (fun handler -> handler Up (x - ax) (y - ay))
        state.Captured <- None
    | None -> ()

let urlBarFocused (state: ChromeState) = state.UrlField.IsFocused
let focusUrlBar (state: ChromeState) = state.UrlField.Focus()
let blur (state: ChromeState) = state.UrlField.Blur()

/// Route a named key to the focused chrome control. Returns true when consumed.
let handleKey (state: ChromeState) (key: string) (shift: bool) (ctrl: bool) : bool =
    state.UrlField.IsFocused && state.UrlField.HandleKey(key, shift, ctrl)

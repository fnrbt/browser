/// Browser tabs, navigation and bookmarks in the retained Wisp shell tree.
module App.Chrome

open Rbt.Renderer
open Wisp.Reactive
open Wisp.Layout
open App.Shell.TextField
open App.Shell.Controls

/// One history per document tab, shared by both shell hosts.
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

type TabInfo = {
    Id: int
    Title: string
    Url: string
}

type ChromeView = private {
    Root: Element
    TabStrip: Element
    TabControls: (int * Element * Element) list ref
    NewTab: Element
    Back: Element
    Forward: Element
    Reload: Element
    Address: Element
    InstallApp: Element
    Bookmark: Element
    Settings: Element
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
    CanInstallPwa: Signal<bool>
    IsPwaInstalled: Signal<bool>
    mutable OnInstallPwa: unit -> unit
    Bookmarks: RefSignal<(string * string) list>
    mutable ObservedTabs: TabInfo list
    // The driver publishes tab changes into this UI-thread-only signal.
    VisibleTabs: RefSignal<TabInfo list>
    mutable View: ChromeView option
}

let defaultSearchEngine = "https://www.google.com/search?q=%s"

let searchEnginePresets = [
    ("Google", defaultSearchEngine)
    ("DuckDuckGo", "https://duckduckgo.com/?q=%s")
    ("Bing", "https://www.bing.com/search?q=%s")
    ("Brave", "https://search.brave.com/search?q=%s")
]

let createChromeState () =
    let tabs = [ { Id = 0; Title = "New Tab"; Url = "" } ]
    let urlInput = signal ""
    let field =
        TextField(urlInput, "Search or enter URL...",
                  { FontSize = theme.Font
                    Text = theme.Text
                    Placeholder = theme.Dim
                    Selection = theme.Sel
                    Caret = theme.Text })
    { Tabs = refSignal tabs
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
      CanInstallPwa = signal false
      IsPwaInstalled = signal false
      OnInstallPwa = fun () -> ()
      Bookmarks = refSignal []
      ObservedTabs = tabs
      VisibleTabs = refSignal tabs
      View = None }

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

#if RBT
let private trim (s: string) =
    let mutable i = 0
    let mutable j = s.Length
    while i < j && Rbt.Stdlib.Text.isWhiteSpace s.[i] do i <- i + 1
    while j > i && Rbt.Stdlib.Text.isWhiteSpace s.[j-1] do j <- j - 1
    if i = 0 && j = s.Length then s else s.Substring(i, j - i)

// RBT has no Uri class. Percent-encode UTF-8, treating a surrogate pair
// as a single scalar. Don't walk the whole prefix for every UTF-8 byte.
let private escapeQuery (s: string) =
    let hex = "0123456789ABCDEF"
    let result = System.Text.StringBuilder()
    let encode b =
        result.Append('%').Append(hex.[b >>> 4]).Append(hex.[b &&& 15]) |> ignore
    let mutable i = 0
    while i < s.Length do
        let c = s.[i]
        if (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
           c = '-' || c = '.' || c = '_' || c = '~' then
            result.Append(c) |> ignore
            i <- i + 1
        elif int c < 128 then
            encode (int c)
            i <- i + 1
        else
            let pair = int c >= 0xD800 && int c < 0xDC00 && i + 1 < s.Length &&
                       int s.[i+1] >= 0xDC00 && int s.[i+1] < 0xE000
            let n = if pair then 2 else 1
            let unitText = s.Substring(i, n)
            for j = 0 to int (strByteLen unitText) - 1 do encode (strByteAt unitText j)
            i <- i + n
    result.ToString()
#else
let private trim (s: string) = s.Trim()
let private escapeQuery (s: string) = System.Uri.EscapeDataString(s)
#endif

let private normalizeUrl (rawUrl: string) (searchEngine: string) =
    let url = trim rawUrl
    if url = "" then ""
    elif url.StartsWith("http://") || url.StartsWith("https://") || url.StartsWith("file://") || url.StartsWith("browser://") then url
    elif url.Contains(".") && not (url.Contains(" ")) then "https://" + url
    else searchEngine.Replace("%s", escapeQuery url)

let private tabBarHeight = 28.0
let private toolbarHeight = 34.0
let private bookmarkBarHeight = 28.0
let chromeHeight = tabBarHeight + toolbarHeight

let currentHeight (state: ChromeState) =
    if state.Bookmarks.Peek().IsEmpty then chromeHeight else chromeHeight + bookmarkBarHeight

let private shortTitle (title: string) =
    if title.Length > 20 then title.Substring(0, 17) + "..." else title

#if RBT
// The embedded Noto Sans PCF has no arrows, stars or gear. Use device-pixel
// strokes inside the same Atrium icon buttons rather than missing glyphs.
let private toolButton (label: unit -> string) enabled active action =
    let glyph x y w h color =
        let ink = if enabled () then color else theme.Mute
        let p u v = vec2 (x + w / 2.0 + u) (y + h / 2.0 + v)
        let line a b c d = Line(p a b, p c d, ink, 1.5<px>)
        match label () with
        | "←" | "→" as arrow ->
            let d = if arrow = "←" then 1.0 else -1.0
            [ line -7.0 0.0 7.0 0.0
              line (-7.0*d) 0.0 (-1.0*d) -6.0
              line (-7.0*d) 0.0 (-1.0*d) 6.0 ]
        | "↻" ->
            [ line 5.0 -3.0 2.0 -6.0; line 2.0 -6.0 -3.0 -6.0
              line -3.0 -6.0 -6.0 -3.0; line -6.0 -3.0 -6.0 3.0
              line -6.0 3.0 -3.0 6.0; line -3.0 6.0 3.0 6.0; line 3.0 6.0 6.0 3.0
              FillTri(p 7.0 -8.0, p 7.0 -1.0, p 0.0 -1.0, ink) ]
        | "★" | "☆" as star ->
            let path =
                [ MoveTo(p 0.0 -8.0); LineTo(p 2.0 -2.0); LineTo(p 8.0 -2.0)
                  LineTo(p 3.0 2.0); LineTo(p 5.0 8.0); LineTo(p 0.0 4.0)
                  LineTo(p -5.0 8.0); LineTo(p -3.0 2.0); LineTo(p -8.0 -2.0)
                  LineTo(p -2.0 -2.0); Close ]
            if star = "★" then [ FillPath(path, Solid ink, NonZero) ]
            else
                [ StrokePath(path, { Width = 1.5<px>; Cap = Round; Join = RoundJoin; Paint = Solid ink
                                     DashArray = []; DashOffset = 0.0<px>; MiterLimit = 4.0 }) ]
        | "⬇" ->
            [ line -6.0 -6.0 6.0 -6.0; line -6.0 -6.0 -6.0 6.0
              line 6.0 -6.0 6.0 6.0; line -6.0 6.0 6.0 6.0
              line 0.0 -3.0 0.0 3.0
              line -3.0 0.0 0.0 3.0; line 3.0 0.0 0.0 3.0 ]
        | _ ->
            [ line -7.0 -5.0 7.0 -5.0; line -7.0 0.0 7.0 0.0; line -7.0 5.0 7.0 5.0
              FillCircle(p -3.0 -5.0, 2.0<px>, ink); FillCircle(p 3.0 0.0, 2.0<px>, ink)
              FillCircle(p -2.0 5.0, 2.0<px>, ink) ]
    button enabled action (iconButton glyph active)
#else
let private toolButton (label: unit -> string) enabled active action =
    let mutable cachedLabel = ""
    let mutable cached = struct ([], 0.0, 0.0)
    let glyph x y w h color =
        let label = label ()
        if label <> cachedLabel then
            let font = Font.regular ()
            let fontSize = 15.0
            let runs = Text.layout font fontSize label
            let width = runs |> List.sumBy (fun run -> run.Glyphs |> Array.sumBy (fun g -> g.XAdv))
            let ascent, descent = Text.ascender font fontSize, Text.descender font fontSize
            cached <- struct (runs, width, (ascent + descent) / 2.0)
            cachedLabel <- label
        let struct (runs, width, midline) = cached
        [ DrawGlyphs(vec2 (x + (w - width) / 2.0) (y + h / 2.0 + midline), runs,
                     Solid(if enabled () then color else theme.Mute)) ]
    button enabled action (iconButton glyph active)
#endif

let rec private sameTabLabels (left: TabInfo list) (right: TabInfo list) =
    match left, right with
    | [], [] -> true
    | a :: rest, b :: other -> a.Id = b.Id && a.Title = b.Title && sameTabLabels rest other
    | _ -> false

let refresh (state: ChromeState) =
    let tabs = state.Tabs.Peek()
    if not (obj.ReferenceEquals(tabs, state.ObservedTabs)) then
        state.ObservedTabs <- tabs
        if not (sameTabLabels tabs (state.VisibleTabs.Peek())) then
            state.VisibleTabs.Value <- tabs

let mount (state: ChromeState) (callbacks: unit -> ChromeCallbacks) =
    let tabControls = ref []
    let newTab = button always (fun () -> (callbacks ()).OnNewTab()) (smallButton "+")
    let tabs = dyn (fun () -> state.VisibleTabs.Value) (fun () ->
        let items = state.VisibleTabs.Peek()
        let closable = items.Length > 1
        let controls =
            items |> List.map (fun tab ->
                let selected () = state.ActiveTabId.Peek() = tab.Id
                let select =
                    button always (fun () -> (callbacks ()).OnSelectTab tab.Id)
                        (toggleButton (shortTitle tab.Title) selected)
                let close =
                    button (fun () -> closable) (fun () -> (callbacks ()).OnCloseTab tab.Id)
                        (if closable then smallButton "\u00d7" else fun _ -> padXY 7.0 5.0 (labelDim "\u00d7"))
                tab.Id, select, close)
        tabControls.Value <- controls
        rowA MStart CCenter 4.0 [
            for _, select, close in controls -> rowA MStart CCenter 0.0 [ select; close ]
        ])
    let tabStrip =
        background theme.Bg (
            heightBox tabBarHeight (
                padXY 4.0 1.0 (rowA MStart CCenter 4.0 [ expanded 1 tabs; newTab ])))

    state.UrlField.OnSubmit <- fun rawUrl ->
        let finalUrl = normalizeUrl rawUrl (state.SearchEngine.Peek())
        if finalUrl <> "" then (callbacks ()).OnNavigate finalUrl
    let idle () = false
    let back = toolButton (fun () -> "←") state.CanGoBack.Peek idle (fun () -> (callbacks ()).OnBack())
    let forward = toolButton (fun () -> "→") state.CanGoForward.Peek idle (fun () -> (callbacks ()).OnForward())
    let reload = toolButton (fun () -> "↻") always idle (fun () -> (callbacks ()).OnReload())
    let address = entry state.UrlField
    let installApp =
        toolButton (fun () -> "⬇") (fun () -> state.CanInstallPwa.Peek() && not (state.IsPwaInstalled.Peek()))
            state.IsPwaInstalled.Peek (fun () -> state.OnInstallPwa())
    let bookmark =
        toolButton (fun () -> if state.IsBookmarked.Peek() then "★" else "☆") always state.IsBookmarked.Peek
            (fun () -> (callbacks ()).OnToggleBookmark())
    let settings = toolButton (fun () -> "⚙") always idle (fun () -> (callbacks ()).OnOpenSettings())
    let toolbar =
        background theme.Panel (
            heightBox toolbarHeight (
                padXY 8.0 0.0 (
                    rowA MStart CCenter 4.0 [ back; forward; reload; expanded 1 address; installApp; bookmark; settings ])))
    let bookmarks =
        dyn (fun () -> state.Bookmarks.Value) (fun () ->
            match state.Bookmarks.Peek() with
            | [] -> Element()
            | items ->
                background theme.Bg (
                    heightBox bookmarkBarHeight (
                        padXY 8.0 1.0 (
                            rowA MStart CCenter 4.0 [
                                for title, url in items ->
                                    button always (fun () -> (callbacks ()).OnNavigate url) (smallButton (shortTitle title))
                            ]))))
    let root = columnA MStart CStretch 0.0 [ tabStrip; toolbar; bookmarks ]
    state.View <- Some {
        Root = root; TabStrip = tabStrip; TabControls = tabControls; NewTab = newTab
        Back = back; Forward = forward; Reload = reload; Address = address
        InstallApp = installApp; Bookmark = bookmark; Settings = settings
    }
    root

/// Client-local rectangles from the laid-out widgets, independent of the active theme.
let geometry (state: ChromeState) =
    state.View |> Option.bind (fun view ->
        if view.Root.Size.W <= 0.0 then None
        else
            let active = state.ActiveTabId.Peek()
            Some {|
                tabStrip = bounds view.TabStrip
                newTab = bounds view.NewTab
                tabs =
                    [| for id, select, close in view.TabControls.Value ->
                        {| id = id; active = id = active; select = bounds select; close = bounds close |} |]
                toolbar = {|
                    back = bounds view.Back; forward = bounds view.Forward; reload = bounds view.Reload
                    address = bounds view.Address; installApp = bounds view.InstallApp; bookmark = bounds view.Bookmark; settings = bounds view.Settings
                |}
            |})

let focusUrlBar (state: ChromeState) = state.UrlField.Focus()

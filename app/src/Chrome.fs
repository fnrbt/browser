/// Browser tabs, navigation and bookmarks in the retained Wisp shell tree.
module App.Chrome

open Rbt.Renderer
open Wisp.Reactive
open Wisp.Layout
open App.Shell.TextField
open App.Shell.Controls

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
    Bookmarks: RefSignal<(string * string) list>
    mutable ObservedTabs: TabInfo list
    // The driver publishes tab changes into this UI-thread-only signal.
    VisibleTabs: RefSignal<TabInfo list>
    mutable View: ChromeView option
}

let defaultSearchEngine = "https://www.google.com/search?q=%s"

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

let private normalizeUrl (rawUrl: string) (searchEngine: string) =
    let url = rawUrl.Trim()
    if url = "" then ""
    elif url.StartsWith("http://") || url.StartsWith("https://") || url.StartsWith("file://") || url.StartsWith("browser://") then url
    elif url.Contains(".") && not (url.Contains(" ")) then "https://" + url
    else
        // Search query — encode and build search URL
        let encoded = System.Uri.EscapeDataString(url)
        searchEngine.Replace("%s", encoded)

let private tabBarHeight = 28.0
let private toolbarHeight = 34.0
let private bookmarkBarHeight = 28.0
let chromeHeight = tabBarHeight + toolbarHeight

let currentHeight (state: ChromeState) =
    if state.Bookmarks.Peek().IsEmpty then chromeHeight else chromeHeight + bookmarkBarHeight

let private shortTitle (title: string) =
    if title.Length > 20 then title.Substring(0, 17) + "..." else title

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
    let bookmark =
        toolButton (fun () -> if state.IsBookmarked.Peek() then "★" else "☆") always state.IsBookmarked.Peek
            (fun () -> (callbacks ()).OnToggleBookmark())
    let settings = toolButton (fun () -> "⚙") always idle (fun () -> (callbacks ()).OnOpenSettings())
    let toolbar =
        background theme.Panel (
            heightBox toolbarHeight (
                padXY 8.0 0.0 (
                    rowA MStart CCenter 4.0 [ back; forward; reload; expanded 1 address; bookmark; settings ])))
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
        Bookmark = bookmark; Settings = settings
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
                    address = bounds view.Address; bookmark = bounds view.Bookmark; settings = bounds view.Settings
                |}
            |})

let focusUrlBar (state: ChromeState) = state.UrlField.Focus()

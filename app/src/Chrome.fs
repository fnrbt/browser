/// Browser chrome widgets (URL bar, tabs, navigation)
module App.Chrome

open Rbt.Renderer
open Rbt.Widgets.Composit.Ui.Reactive
open Rbt.Widgets.Composit.Ui.Widget
open Rbt.Widgets.Composit.Ui.Widgets
open Rbt.Widgets.Composit.Ui.Menu

module ChromeColors =
    let toolbar = Color.rgb 38uy 38uy 48uy
    let tabBar = Color.rgb 30uy 30uy 38uy
    let activeTab = Color.rgb 50uy 50uy 62uy
    let inactiveTab = Color.rgb 35uy 35uy 45uy
    let urlBar = Color.rgb 25uy 25uy 32uy
    let urlBarBorder = Color.rgb 60uy 60uy 75uy
    let urlText = Color.rgb 220uy 220uy 220uy
    let navButton = Color.rgb 180uy 180uy 180uy
    let navButtonHover = Color.rgb 255uy 255uy 255uy
    let navButtonDisabled = Color.rgb 80uy 80uy 90uy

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
    UrlInputFocusId: int
    SearchEngine: Signal<string>
    IsBookmarked: Signal<bool>
}

let defaultSearchEngine = "https://www.google.com/search?q=%s"

let createChromeState () = {
    Tabs = refSignal [ { Id = 0; Title = "New Tab"; Url = "" } ]
    ActiveTabId = signal 0
    Url = signal ""
    CanGoBack = signal false
    CanGoForward = signal false
    IsLoading = signal false
    UrlInput = signal ""
    UrlInputFocusId = Focus.allocId()
    SearchEngine = signal defaultSearchEngine
    IsBookmarked = signal false
}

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

let private navButton icon enabled onClick =
    let hovered = signal false
    dynamic (fun () ->
        let color =
            if not enabled then ChromeColors.navButtonDisabled
            elif hovered.Value then ChromeColors.navButtonHover
            else ChromeColors.navButton
        hoverable (fun h -> hovered.Value <- h)
            (clickable (fun () -> if enabled then onClick())
                (padXY 8.0 4.0 (textStyled 16.0 color icon))))

let private tabWidget (state: ChromeState) (callbacks: ChromeCallbacks) (tab: TabInfo) =
    let hovered = signal false
    dynamic (fun () ->
        let isActive = state.ActiveTabId.Value = tab.Id
        let bg =
            if isActive then ChromeColors.activeTab
            elif hovered.Value then ChromeColors.inactiveTab
            else ChromeColors.tabBar
        hoverable (fun h -> hovered.Value <- h)
            (clickable (fun () -> callbacks.OnSelectTab tab.Id)
                (rounded 4.0 bg
                    (padXY 12.0 6.0
                        (rowAlign MStart CCenter 8.0 [
                            let title =
                                if tab.Title.Length > 20 then tab.Title.Substring(0, 17) + "..."
                                else tab.Title
                            textStyled 12.0 (if isActive then Colors.text else Colors.textDim) title
                            if hovered.Value || isActive then
                                clickable (fun () -> callbacks.OnCloseTab tab.Id)
                                    (textStyled 10.0 Colors.textDim "\u2715")
                            else empty
                        ])))))

let private tabBar (state: ChromeState) (callbacks: ChromeCallbacks) =
    dynamic (fun () ->
        box ChromeColors.tabBar (
            padXY 4.0 2.0 (
                rowAlign MStart CCenter 2.0 [
                    for tab in state.Tabs.Value ->
                        tabWidget state callbacks tab
                    yield navButton "+" true callbacks.OnNewTab
                ]
            )
        ))

let private urlBar (state: ChromeState) (callbacks: ChromeCallbacks) =
    dynamic (fun () ->
        let isFocused = Focus.isFocused state.UrlInputFocusId
        let borderColor = if isFocused then Color.rgb 100uy 140uy 255uy else ChromeColors.urlBarBorder
        let bgColor = if isFocused then Color.rgb 20uy 20uy 28uy else ChromeColors.urlBar
        let searchEng = state.SearchEngine.Value
        let tis =
            { createTextInputState state.UrlInput state.UrlInputFocusId "Search or enter URL..." 13.0 with
                OnSubmit = Some (fun rawUrl ->
                    let finalUrl = normalizeUrl rawUrl searchEng
                    if finalUrl <> "" then callbacks.OnNavigate finalUrl) }
        stack [
            rounded 4.0 bgColor empty
            border borderColor 1.0 4.0
                (padXY 10.0 4.0 (Focusable(state.UrlInputFocusId, TextInput(tis))))
        ])

let private bookmarkButton (state: ChromeState) (callbacks: ChromeCallbacks) =
    let hovered = signal false
    dynamic (fun () ->
        let isBookmarked = state.IsBookmarked.Value
        let icon = if isBookmarked then "\u2605" else "\u2606"  // ★ or ☆
        let color =
            if isBookmarked then Color.rgb 255uy 200uy 50uy
            elif hovered.Value then ChromeColors.navButtonHover
            else ChromeColors.navButton
        hoverable (fun h -> hovered.Value <- h)
            (clickable (fun () -> callbacks.OnToggleBookmark())
                (padXY 6.0 4.0 (textStyled 16.0 color icon))))

let private settingsButton (callbacks: ChromeCallbacks) =
    let hovered = signal false
    dynamic (fun () ->
        let color = if hovered.Value then ChromeColors.navButtonHover else ChromeColors.navButton
        hoverable (fun h -> hovered.Value <- h)
            (clickable (fun () -> callbacks.OnOpenSettings())
                (padXY 6.0 4.0 (textStyled 14.0 color "\u2699"))))

let private toolbar (state: ChromeState) (callbacks: ChromeCallbacks) =
    dynamic (fun () ->
        box ChromeColors.toolbar (
            padXY 8.0 4.0 (
                rowAlign MStart CCenter 4.0 [
                    navButton "\u25C0" state.CanGoBack.Value callbacks.OnBack
                    navButton "\u25B6" state.CanGoForward.Value callbacks.OnForward
                    navButton "\u21BB" true callbacks.OnReload
                    expanded (urlBar state callbacks)
                    bookmarkButton state callbacks
                    settingsButton callbacks
                ]
            )
        ))

/// Bookmark bar data: list of (title, url) pairs for display
let mutable bookmarkBarItems : (string * string) list = []

let chromeHeight =
    if bookmarkBarItems.IsEmpty then 62.0 else 82.0

let private bookmarkBar (callbacks: ChromeCallbacks) =
    box ChromeColors.tabBar (
        padXY 8.0 2.0 (
            rowAlign MStart CCenter 4.0 [
                for (title, url) in bookmarkBarItems ->
                    let hovered = signal false
                    dynamic (fun () ->
                        let bg = if hovered.Value then ChromeColors.activeTab else ChromeColors.tabBar
                        let displayTitle = if title.Length > 20 then title.Substring(0, 17) + "..." else title
                        hoverable (fun h -> hovered.Value <- h)
                            (clickable (fun () -> callbacks.OnNavigate url)
                                (rounded 3.0 bg (padXY 8.0 3.0 (textStyled 11.0 Colors.textDim displayTitle)))))
            ]))

let chromeWidget (state: ChromeState) (callbacks: ChromeCallbacks) : Widget =
    column [
        tabBar state callbacks
        toolbar state callbacks
        if not bookmarkBarItems.IsEmpty then
            bookmarkBar callbacks
    ]

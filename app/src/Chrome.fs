/// Browser chrome widgets (URL bar, tabs, navigation)
module App.Chrome

open Renderer
open Composit.Ui.Reactive
open Composit.Ui.Widget
open Composit.Ui.Widgets
open Composit.Ui.Menu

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
}

let createChromeState () = {
    Tabs = refSignal [ { Id = 0; Title = "New Tab"; Url = "" } ]
    ActiveTabId = signal 0
    Url = signal ""
    CanGoBack = signal false
    CanGoForward = signal false
    IsLoading = signal false
    UrlInput = signal ""
    UrlInputFocusId = Focus.allocId()
}

type ChromeCallbacks = {
    OnNavigate: string -> unit
    OnBack: unit -> unit
    OnForward: unit -> unit
    OnReload: unit -> unit
    OnNewTab: unit -> unit
    OnCloseTab: int -> unit
    OnSelectTab: int -> unit
}

let defaultCallbacks = {
    OnNavigate = fun _ -> ()
    OnBack = fun () -> ()
    OnForward = fun () -> ()
    OnReload = fun () -> ()
    OnNewTab = fun () -> ()
    OnCloseTab = fun _ -> ()
    OnSelectTab = fun _ -> ()
}

let private normalizeUrl (rawUrl: string) =
    let url = rawUrl.Trim()
    if url = "" then ""
    elif url.StartsWith("http://") || url.StartsWith("https://") || url.StartsWith("file://") then url
    elif url.Contains(".") && not (url.Contains(" ")) then "https://" + url
    else url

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
        let tis =
            { createTextInputState state.UrlInput state.UrlInputFocusId "Enter URL..." 13.0 with
                OnSubmit = Some (fun rawUrl ->
                    let finalUrl = normalizeUrl rawUrl
                    if finalUrl <> "" then callbacks.OnNavigate finalUrl) }
        stack [
            rounded 4.0 bgColor empty
            border borderColor 1.0 4.0
                (padXY 10.0 4.0 (Focusable(state.UrlInputFocusId, TextInput(tis))))
        ])

let private toolbar (state: ChromeState) (callbacks: ChromeCallbacks) =
    dynamic (fun () ->
        box ChromeColors.toolbar (
            padXY 8.0 4.0 (
                rowAlign MStart CCenter 4.0 [
                    navButton "\u25C0" state.CanGoBack.Value callbacks.OnBack
                    navButton "\u25B6" state.CanGoForward.Value callbacks.OnForward
                    navButton "\u21BB" true callbacks.OnReload
                    expanded (urlBar state callbacks)
                ]
            )
        ))

let chromeHeight = 62.0

let chromeWidget (state: ChromeState) (callbacks: ChromeCallbacks) : Widget =
    column [
        tabBar state callbacks
        toolbar state callbacks
    ]

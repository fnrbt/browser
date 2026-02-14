/// Browser chrome widgets (URL bar, tabs, navigation)
module App.Chrome

open Renderer
open App.Ui.Reactive
open App.Ui.Widget
open App.Ui.Menu

// =============================================================================
// Chrome Colors
// =============================================================================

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

// =============================================================================
// Chrome State
// =============================================================================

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
    // URL bar editing state
    IsEditing: Signal<bool>
    EditText: Signal<string>
}

let createChromeState () = {
    Tabs = refSignal [ { Id = 0; Title = "New Tab"; Url = "" } ]
    ActiveTabId = signal 0
    Url = signal ""
    CanGoBack = signal false
    CanGoForward = signal false
    IsLoading = signal false
    IsEditing = signal false
    EditText = signal ""
}

// =============================================================================
// Callbacks
// =============================================================================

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

// =============================================================================
// Navigation Button
// =============================================================================

let private navButton icon enabled onClick =
    let hovered = signal false
    dynamic (fun () ->
        let isEnabled = enabled
        let color =
            if not isEnabled then ChromeColors.navButtonDisabled
            elif hovered.Value then ChromeColors.navButtonHover
            else ChromeColors.navButton
        hoverable (fun h -> hovered.Value <- h)
            (clickable (fun () -> if isEnabled then onClick())
                (padXY 8.0f 4.0f
                    (textStyled 16.0f color icon))))

// =============================================================================
// Tab Widget
// =============================================================================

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
                (rounded 4.0f bg
                    (padXY 12.0f 6.0f
                        (rowAlign MStart CCenter 8.0f [
                            // Tab title (truncated)
                            let title =
                                if tab.Title.Length > 20 then tab.Title.Substring(0, 17) + "..."
                                else tab.Title
                            textStyled 12.0f (if isActive then Colors.text else Colors.textDim) title
                            // Close button
                            if hovered.Value || isActive then
                                clickable (fun () -> callbacks.OnCloseTab tab.Id)
                                    (textStyled 10.0f Colors.textDim "\u2715")
                            else empty
                        ])))))

// =============================================================================
// Tab Bar
// =============================================================================

let private tabBar (state: ChromeState) (callbacks: ChromeCallbacks) =
    dynamic (fun () ->
        box ChromeColors.tabBar (
            padXY 4.0f 2.0f (
                rowAlign MStart CCenter 2.0f [
                    // Tabs
                    for tab in state.Tabs.Value ->
                        tabWidget state callbacks tab

                    // New tab button
                    yield navButton "+" true callbacks.OnNewTab
                ]
            )
        ))

// =============================================================================
// URL Bar
// =============================================================================

let private urlBar (state: ChromeState) (callbacks: ChromeCallbacks) =
    dynamic (fun () ->
        let isEditing = state.IsEditing.Value
        let borderColor = if isEditing then Color.rgb 100uy 140uy 255uy else ChromeColors.urlBarBorder
        let bgColor = if isEditing then Color.rgb 20uy 20uy 28uy else ChromeColors.urlBar
        clickable (fun () ->
            if not state.IsEditing.Value then
                // Enter edit mode: copy current URL into edit buffer
                state.EditText.Value <- state.Url.Value
                state.IsEditing.Value <- true)
            (rounded 4.0f bgColor (
                padXY 12.0f 6.0f (
                    textStyled 13.0f ChromeColors.urlText (
                        if isEditing then
                            let t = state.EditText.Value
                            if t = "" then "\u258E" else t + "\u258E"
                        else
                            let url = state.Url.Value
                            if url = "" then "Enter URL..." else url
                    )
                )
            )))

// =============================================================================
// Toolbar
// =============================================================================

let private toolbar (state: ChromeState) (callbacks: ChromeCallbacks) =
    dynamic (fun () ->
        box ChromeColors.toolbar (
            padXY 8.0f 4.0f (
                rowAlign MStart CCenter 4.0f [
                    // Back
                    navButton "\u25C0" state.CanGoBack.Value callbacks.OnBack
                    // Forward
                    navButton "\u25B6" state.CanGoForward.Value callbacks.OnForward
                    // Reload
                    navButton "\u21BB" true callbacks.OnReload
                    // URL bar (takes remaining space)
                    expanded (urlBar state callbacks)
                ]
            )
        ))

// =============================================================================
// Complete Chrome
// =============================================================================

/// Height of the chrome area in pixels
let chromeHeight = 62.0f

/// Build the complete chrome widget tree
let chromeWidget (state: ChromeState) (callbacks: ChromeCallbacks) : Widget =
    column [
        tabBar state callbacks
        toolbar state callbacks
    ]

/// Render chrome to Cmd list
let renderChrome (state: ChromeState) (callbacks: ChromeCallbacks) (width: int) : Cmd list =
    let widget = chromeWidget state callbacks
    App.Ui.Render.renderWidget widget width (int chromeHeight)

/// Menu widgets for the UI framework
/// Includes dropdown menus, context menus, and taskbar/panel
module App.Ui.Menu

open Rbt.Renderer
open App.Ui.Reactive
open App.Ui.Widget

// =============================================================================
// Menu Colors
// =============================================================================

module MenuColors =
    let menuBg = Color.rgb 35uy 35uy 45uy
    let menuBgHover = Color.rgb 55uy 55uy 70uy
    let menuBorder = Color.rgb 60uy 60uy 70uy
    let panelBg = Color.rgba 25uy 25uy 32uy 230uy
    let separator = Color.rgb 50uy 50uy 60uy
    let accentBlue = Color.rgb 88uy 166uy 255uy

// =============================================================================
// Menu Item Types
// =============================================================================

type MenuAction =
    | Click of (unit -> unit)
    | Submenu of MenuItem list
    | Separator

and MenuItem = {
    Label: string
    Icon: string option
    Shortcut: string option
    Action: MenuAction
    Enabled: bool
}

let menuItem label action =
    { Label = label; Icon = None; Shortcut = None; Action = Click action; Enabled = true }

let menuItemIcon icon label action =
    { Label = label; Icon = Some icon; Shortcut = None; Action = Click action; Enabled = true }

let menuItemShortcut label shortcut action =
    { Label = label; Icon = None; Shortcut = Some shortcut; Action = Click action; Enabled = true }

let submenu label items =
    { Label = label; Icon = None; Shortcut = Some "\u25B6"; Action = Submenu items; Enabled = true }

let menuSeparator =
    { Label = ""; Icon = None; Shortcut = None; Action = Separator; Enabled = true }

let disabled item = { item with Enabled = false }

// =============================================================================
// Menu Item Widget
// =============================================================================

let private menuItemWidget closeMenu (item: MenuItem) =
    match item.Action with
    | Separator ->
        padXY 8.0f 4.0f (sizedH 1.0f (box MenuColors.separator empty))
    | _ ->
        let hovered = signal false
        dynamic (fun () ->
            let bg = if hovered.Value && item.Enabled then MenuColors.menuBgHover else Colors.transparent
            let textColor = if item.Enabled then Colors.text else Colors.textDim
            hoverable (fun h -> hovered.Value <- h)
                (clickable (fun () ->
                    if item.Enabled then
                        match item.Action with
                        | Click action ->
                            closeMenu()
                            action()
                        | Submenu _ -> ()
                        | Separator -> ())
                    (box bg
                        (padXY 12.0f 8.0f
                            (rowAlign MStart CCenter 8.0f [
                                sizedW 20.0f (
                                    match item.Icon with
                                    | Some icon -> textStyled 14.0f textColor icon
                                    | None -> empty
                                )
                                expanded (textStyled 14.0f textColor item.Label)
                                match item.Shortcut with
                                | Some sc -> textStyled 12.0f Colors.textDim sc
                                | None -> empty
                            ])))))

// =============================================================================
// Dropdown Menu
// =============================================================================

type DropdownState = {
    IsOpen: Signal<bool>
}

let createDropdownState () = {
    IsOpen = signal false
}

let dropdown (state: DropdownState) label (items: MenuItem list) =
    let buttonHovered = signal false
    dynamic (fun () ->
        let isOpen = state.IsOpen.Value
        let bg =
            if isOpen then MenuColors.accentBlue
            elif buttonHovered.Value then MenuColors.menuBgHover
            else Colors.transparent

        column [
            hoverable (fun h -> buttonHovered.Value <- h)
                (clickable (fun () -> state.IsOpen.Value <- not state.IsOpen.Value)
                    (box bg
                        (padXY 12.0f 6.0f
                            (rowSpaced 4.0f [
                                textStyled 14.0f Colors.text label
                                textStyled 10.0f Colors.textDim (if isOpen then "\u25B2" else "\u25BC")
                            ]))))

            if isOpen then
                rounded 4.0f MenuColors.menuBg (
                    Padding({ Left = 1.0f; Top = 1.0f; Right = 1.0f; Bottom = 1.0f },
                        rounded 4.0f MenuColors.menuBorder (
                            pad 4.0f (
                                sizedW 200.0f (
                                    column [
                                        for item in items ->
                                            menuItemWidget (fun () -> state.IsOpen.Value <- false) item
                                    ]
                                )
                            )
                        )
                    )
                )
            else empty
        ]
    )

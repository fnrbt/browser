/// Widget types for the UI framework
/// Flexbox-style layout with minimal widget set
module App.Ui.Widget

open Rbt.Renderer

// =============================================================================
// Basic Types
// =============================================================================

type Size = { Width: float32; Height: float32 }
type WRect = { X: float32; Y: float32; Width: float32; Height: float32 }

module WRect =
    let contains r x y =
        x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height

type EdgeInsets = { Left: float32; Top: float32; Right: float32; Bottom: float32 }

module EdgeInsets =
    let zero = { Left = 0.0f; Top = 0.0f; Right = 0.0f; Bottom = 0.0f }
    let all v = { Left = v; Top = v; Right = v; Bottom = v }
    let xy h v = { Left = h; Top = v; Right = h; Bottom = v }

// =============================================================================
// Alignment
// =============================================================================

type MainAlign = MStart | MCenter | MEnd | MSpaceBetween
type CrossAlign = CStart | CCenter | CEnd | CStretch

// =============================================================================
// Colors (using Rbt.Renderer.Color instead of SKColor)
// =============================================================================

module Colors =
    let transparent = Color.rgba 0uy 0uy 0uy 0uy
    let white = Color.white
    let black = Color.black
    let gray = Color.rgb 128uy 128uy 128uy
    let darkGray = Color.rgb 50uy 50uy 55uy
    let surface = Color.rgb 30uy 30uy 40uy
    let surfaceLight = Color.rgb 45uy 45uy 55uy
    let primary = Color.rgb 66uy 133uy 244uy
    let primaryHover = Color.rgb 100uy 160uy 255uy
    let text = Color.rgb 230uy 230uy 230uy
    let textDim = Color.rgb 160uy 160uy 160uy
    let success = Color.rgb 52uy 168uy 83uy
    let warning = Color.rgb 251uy 188uy 5uy
    let error = Color.rgb 234uy 67uy 53uy

// =============================================================================
// Scroll State
// =============================================================================

open App.Ui.Reactive

type ScrollState = {
    Offset: Signal<float32>
    ContentHeight: Signal<float32>
    ViewportHeight: Signal<float32>
    mutable DragStartY: float32 option
    mutable DragStartOffset: float32
}

type TextInputState = {
    IsEditing: Signal<bool>
    Text: Signal<string>
    Placeholder: string
}

type TextInputOutcome =
    | ContinueEditing
    | Submit of string
    | Cancel

let createTextInputState (placeholder: string) = {
    IsEditing = signal false
    Text = signal ""
    Placeholder = placeholder
}

module TextInputState =
    let beginEdit (seedText: string) (state: TextInputState) =
        state.Text.Value <- seedText
        state.IsEditing.Value <- true

    let stopEdit (state: TextInputState) =
        state.IsEditing.Value <- false

    let displayText (fallbackText: string) (state: TextInputState) =
        if state.IsEditing.Value then
            let t = state.Text.Value
            if t = "" then "\u258E" else t + "\u258E"
        elif fallbackText <> "" then
            fallbackText
        else
            state.Placeholder

    let handleKey (key: string) (state: TextInputState) : TextInputOutcome =
        if not state.IsEditing.Value then
            ContinueEditing
        else
            match key with
            | "Enter" ->
                state.IsEditing.Value <- false
                Submit state.Text.Value
            | "Escape" ->
                state.IsEditing.Value <- false
                Cancel
            | "Backspace" ->
                let t = state.Text.Value
                if t.Length > 0 then
                    state.Text.Value <- t.[..t.Length - 2]
                ContinueEditing
            | _ when key.Length = 1 ->
                state.Text.Value <- state.Text.Value + key
                ContinueEditing
            | _ ->
                ContinueEditing

// =============================================================================
// Widget Tree
// =============================================================================

type Widget =
    // Layout
    | Row of MainAlign * CrossAlign * float32 * Widget list    // main, cross, spacing, children
    | Column of MainAlign * CrossAlign * float32 * Widget list
    | Padding of EdgeInsets * Widget
    | Center of Widget
    | SizedBox of float32 option * float32 option * Widget     // width, height, child
    | Expanded of int * Widget                                  // flex factor, child

    // Primitives
    | Box of Color * float32 * Widget                          // color, cornerRadius, child
    | Text of string * float32 * Color * bool                  // text, size, color, bold
    | Image of Framebuffer                                     // Renderer framebuffer
    | Canvas of Cmd list * float32 * float32                    // pre-rendered cmds, width, height
    | Empty

    // Interactive
    | Clickable of (unit -> unit) * Widget
    | Hoverable of (bool -> unit) * Widget
    | Scrollable of ScrollState * Widget

    // Reactive (rebuilds when signals change)
    | Dynamic of (unit -> Widget)

// =============================================================================
// Widget DSL
// =============================================================================

// Layout
let row children = Row(MStart, CStart, 0.0f, children)
let rowSpaced spacing children = Row(MStart, CStart, spacing, children)
let rowCenter children = Row(MCenter, CCenter, 0.0f, children)
let rowAlign main cross spacing children = Row(main, cross, spacing, children)

let column children = Column(MStart, CStart, 0.0f, children)
let columnSpaced spacing children = Column(MStart, CStart, spacing, children)
let columnCenter children = Column(MCenter, CCenter, 0.0f, children)
let columnAlign main cross spacing children = Column(main, cross, spacing, children)

let padding insets child = Padding(insets, child)
let pad amount child = Padding(EdgeInsets.all amount, child)
let padXY h v child = Padding(EdgeInsets.xy h v, child)

let center child = Center(child)
let sized w h child = SizedBox(Some w, Some h, child)
let sizedW w child = SizedBox(Some w, None, child)
let sizedH h child = SizedBox(None, Some h, child)
let expanded child = Expanded(1, child)
let flex factor child = Expanded(factor, child)

// Primitives
let box color child = Box(color, 0.0f, child)
let rounded radius color child = Box(color, radius, child)
let text s = Text(s, 14.0f, Colors.text, false)
let textSized size s = Text(s, size, Colors.text, false)
let textStyled size color s = Text(s, size, color, false)
let textBold s = Text(s, 14.0f, Colors.text, true)
let textBoldStyled size color s = Text(s, size, color, true)
let image buffer = Image(buffer)
let canvas cmds w h = Canvas(cmds, w, h)
let empty = Empty

// Interactive
let clickable onClick child = Clickable(onClick, child)
let hoverable onHover child = Hoverable(onHover, child)

// Scrollable
let createScrollState () = { Offset = signal 0.0f; ContentHeight = signal 0.0f; ViewportHeight = signal 0.0f; DragStartY = None; DragStartOffset = 0.0f }
let scrollable state child = Scrollable(state, child)

// Reactive
let dynamic builder = Dynamic(builder)

// =============================================================================
// Compound Widgets
// =============================================================================

/// Simple button with hover effect
let button label onClick =
    let hovered = signal false
    dynamic (fun () ->
        let bg = if hovered.Value then Colors.primaryHover else Colors.primary
        hoverable (fun h -> hovered.Value <- h)
            (clickable onClick
                (rounded 4.0f bg
                    (padXY 16.0f 8.0f
                        (textStyled 14.0f Colors.white label)))))

/// Card with surface background
let card child =
    rounded 8.0f Colors.surface (pad 16.0f child)

/// Labeled value display
let labeledValue label value =
    column [
        textStyled 12.0f Colors.textDim label
        textSized 18.0f value
    ]

/// Progress bar
let progressBar (progress: float32) color =
    let width = 200.0f
    let height = 8.0f
    sizedW width (
        rounded 4.0f Colors.darkGray (
            SizedBox(Some (width * (min 1.0f (max 0.0f progress))), Some height,
                rounded 4.0f color empty)
        )
    )

/// Divider line
let divider =
    sizedH 1.0f (box Colors.darkGray empty)

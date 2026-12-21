module internal App.Shell.Controls

open Rbt.Renderer
open Wisp.Reactive
open Wisp.Layout

module A = Wisp.Atrium

let private gray v = Color.rgb v v v

// Atrium presets are process-wide. Give just the browser shell its own palette
// through the toolkit's explicit-theme face renderer.
let theme =
    { A.atrium with
        Bg = gray 228uy
        Panel = gray 242uy
        Card = gray 242uy
        Control = gray 252uy
        Track = gray 255uy
        Border = gray 168uy
        Dk = Color.rgba 168uy 168uy 168uy 150uy
        Text = gray 32uy
        Dim = gray 80uy
        Mute = gray 115uy
        Accent = Color.rgb 67uy 99uy 126uy
        AccentText = Color.white
        Sel = Color.rgb 198uy 212uy 224uy
        SelText = gray 32uy }

let face kind radius child =
    A.surfaceBox (fun x y w h -> A.face theme kind x y w h radius) child

let labelDim = text theme.Font theme.Dim

let smallButton label onClick =
    Wisp.Widgets.pressable theme.Control theme.Bg theme.Radius onClick
        (padXY 7.0 5.0 (text 12.0 theme.Text label))

let toggleButton label selected onClick =
    let paint x y w h =
        if selected () then
            A.face theme A.Kind.Control x y w h theme.Radius
            @ [ FillRect(rect (x + 2.0) (y + h - 2.0) (w - 4.0) 2.0, theme.Accent) ]
        else A.face theme A.Kind.Card x y w h theme.Radius
    clickable onClick (A.surfaceBox paint (padXY 7.0 5.0 (text 12.0 theme.Text label)))

let iconButton glyph active onClick =
    let icon = canvas 32.0 32.0 (fun x y w h ->
        let selected = active ()
        let kind = if selected then A.Kind.SelRow else A.Kind.Control
        let color = if selected then theme.Accent else theme.Text
        A.face theme kind x y w h theme.Radius @ glyph x y w h color)
    clickable onClick icon

let private checkStroke =
    { Width = 1.5<px>; Cap = LineCap.Round; Join = LineJoin.RoundJoin; Paint = Solid theme.AccentText
      DashArray = []; DashOffset = 0.0<px>; MiterLimit = 4.0 }

let checkbox label isChecked onClick =
    let mark = canvas 18.0 18.0 (fun x y w h ->
        let checked' = isChecked ()
        let kind = if checked' then A.Kind.Accent else A.Kind.Well
        let surface = A.face theme kind x y w h theme.Radius
        if checked' then
            let points = [ MoveTo(vec2 (x + 4.5) (y + 9.0)); LineTo(vec2 (x + 7.5) (y + 12.0))
                           LineTo(vec2 (x + 13.5) (y + 6.0)) ]
            surface @ [ StrokePath(points, checkStroke) ]
        else surface)
    clickable onClick (rowA MStart CCenter 8.0 [ mark; text theme.Font theme.Text label ])

let section title body =
    padding 12.0 (columnA MStart CStretch 8.0 [ text 11.0 theme.Dim title; body ])

let rec private origin (e: Element) x y =
    let x, y = x + e.X, y + e.Y
    match e.Parent with
    | Some parent -> origin parent x y
    | None -> struct (x, y)

let bounds (e: Element) =
    let struct (x, y) = origin e 0.0 0.0
    {| x = x; y = y; width = e.Size.W; height = e.Size.H |}

let always () = true

let private focusRing focused child =
    // Reserve the same space with or without keyboard focus.
    backgroundf (fun () -> if focused () then theme.Accent else Color.rgba 0uy 0uy 0uy 0uy)
        (padding 1.0 child)

type private ButtonSink(activate: unit -> unit) =
    interface IRawInputSink with
        member _.KeyDown(keycode, _, _, ctrl, alt) =
            if keycode = 9 then Focus.blur (); true
            elif not ctrl && not alt && (keycode = 36 || keycode = 104 || keycode = 65) then activate (); true
            else false
        member _.KeyUp(_, _, _, _, _) = ()
        member _.TextInput(_) = ()
        member _.Blur() = ()

/// Use the toolkit's pointer state while making activation require a matching release:
/// some Wisp widgets invoke on press and others invoke on release even outside.
let button enabled action (make: (unit -> unit) -> Element) =
    let id = Focus.newId ()
    let activate () = if enabled () then action ()
    let mutable pressed = false
    let mutable requested = false
    let widget = make (fun () -> requested <- true)
    widget.OnPointer <- widget.OnPointer |> Option.map (fun input -> fun kind x y ->
        match kind with
        | Down ->
            pressed <- enabled ()
            requested <- false
            if pressed then input kind x y
        | Move -> if pressed then input kind x y
        | Up when pressed ->
            pressed <- false
            input kind x y
            if requested && x >= 0.0 && x < widget.Size.W && y >= 0.0 && y < widget.Size.H then activate ()
        | Up -> ())
    let sink = ButtonSink(activate)
    let focused () = Focus.isFocused id
    let element = focusRing focused widget
    element.TabFocus <- Some(id, fun () ->
        if enabled () then Focus.focusRaw id sink; true else false)
    onCleanup (fun () -> if focused () then Focus.blur ())
    element

/// The toolkit supplies the well; the browser editor supplies caret/selection,
/// history, and host clipboard support absent from Wisp's append-only textInput.
let entry (field: TextField.TextField) =
    let editor = field.Element
    let element = focusRing (fun () -> field.IsFocused) (face A.Kind.Well theme.Radius (padXY 6.0 2.0 editor))
    element.TabFocus <- Some(field.FocusId, fun () -> field.Focus(); true)
    // Let clicks and drags on the well's padding reach the same editor.
    element.OnPointer <- editor.OnPointer |> Option.map (fun input -> fun kind x y ->
        let struct (ex, ey) = origin editor 0.0 0.0
        let struct (wx, wy) = origin element 0.0 0.0
        input kind (x + wx - ex) (y + wy - ey))
    onCleanup field.Blur
    element

let hasFocus (root: Element) =
    let id = Focus.currentId.Peek()
    let rec contains (element: Element) =
        match element.TabFocus with
        | Some (stop, _) when stop = id -> true
        | _ -> element.Children |> Seq.exists contains
    contains root

/// Cycle among the visible controls of one shell region, without taking Tab away
/// from the document when neither the chrome nor a modal has keyboard focus.
let traverse (root: Element) backwards =
    let stops = ResizeArray<int * (unit -> bool)>()
    let rec collect (element: Element) =
        if element.Size.W > 0.0 && element.Size.H > 0.0 then
            element.TabFocus |> Option.iter stops.Add
            for child in element.Children do collect child
    collect root
    if stops.Count > 0 then
        let id = Focus.currentId.Peek()
        let mutable index = stops.FindIndex(fun (stop, _) -> stop = id)
        let step = if backwards then -1 else 1
        if index = -1 && backwards then index <- 0
        let mutable remaining = stops.Count
        let mutable focused = false
        while remaining > 0 && not focused do
            index <- (index + step + stops.Count) % stops.Count
            focused <- (snd stops[index]) ()
            remaining <- remaining - 1

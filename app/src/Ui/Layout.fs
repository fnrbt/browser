/// Layout calculation and rendering
module App.Ui.Layout

open Rbt.Renderer
open App.Ui.Widget

// =============================================================================
// Font loading (cached)
// =============================================================================

let mutable private defaultFont: Text.FontData option = None

let getDefaultFont () =
    match defaultFont with
    | Some f -> f
    | None ->
        let candidates = [
            System.IO.Path.Combine(System.AppContext.BaseDirectory, "NotoSans-Regular.ttf")
            "NotoSans-Regular.ttf"
            "../rbt-renderer/NotoSans-Regular.ttf"
            "../../rbt-renderer/NotoSans-Regular.ttf"
            "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf"
            "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"
            "/usr/share/fonts/TTF/DejaVuSans.ttf" ]
        let path =
            candidates
            |> List.tryFind System.IO.File.Exists
            |> Option.defaultWith (fun () -> failwith "No font found for UI text rendering")
        let f = Text.loadFontFile path
        defaultFont <- Some f
        f

let getBoldFont () =
    // Try to find a bold variant, fall back to regular
    let candidates = [
        "NotoSans-Bold.ttf"
        "../rbt-renderer/NotoSans-Bold.ttf"
        "../../rbt-renderer/NotoSans-Bold.ttf"
        "/usr/share/fonts/truetype/noto/NotoSans-Bold.ttf"
        "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"
        "/usr/share/fonts/TTF/DejaVuSans-Bold.ttf" ]
    match candidates |> List.tryFind System.IO.File.Exists with
    | Some path -> Text.loadFontFile path
    | None -> getDefaultFont()

// =============================================================================
// Text measurement using Rbt.Renderer.Text
// =============================================================================

let measureText (content: string) (fontSize: float32) (bold: bool) : float32 * float32 =
    let font = if bold then getBoldFont() else getDefaultFont()
    let w = Text.measureWidth font (float fontSize) content
    let h = Text.lineHeight font (float fontSize)
    (float32 w, float32 h)

// =============================================================================
// Layout Constraints
// =============================================================================

type Constraints = {
    MinW: float32; MaxW: float32
    MinH: float32; MaxH: float32
}

module Constraints =
    let unbounded = { MinW = 0.0f; MaxW = infinityf; MinH = 0.0f; MaxH = infinityf }
    let tight w h = { MinW = w; MaxW = w; MinH = h; MaxH = h }
    let loose w h = { MinW = 0.0f; MaxW = w; MinH = 0.0f; MaxH = h }

// =============================================================================
// Layout Node (computed layout)
// =============================================================================

type LayoutNode = {
    Widget: Widget
    Bounds: WRect
    Children: LayoutNode list
    OnClick: (unit -> unit) option
    OnHover: (bool -> unit) option
    OnScroll: (float * float -> unit) option
    ScrollOffset: float32 option
}

// =============================================================================
// Measure Pass
// =============================================================================

let rec measure (widget: Widget) (c: Constraints) : Size =
    match widget with
    | Empty -> { Width = 0.0f; Height = 0.0f }

    | Text(content, fontSize, _, bold) ->
        let (w, h) = measureText content fontSize bold
        { Width = min w c.MaxW; Height = min h c.MaxH }

    | Image(buffer) ->
        { Width = min (float32 buffer.W) c.MaxW; Height = min (float32 buffer.H) c.MaxH }

    | Canvas(_, w, h) ->
        { Width = min w c.MaxW; Height = h }

    | Box(_, _, child) -> measure child c

    | Padding(insets, child) ->
        let inner = { c with MaxW = c.MaxW - insets.Left - insets.Right; MaxH = c.MaxH - insets.Top - insets.Bottom }
        let s = measure child inner
        { Width = s.Width + insets.Left + insets.Right; Height = s.Height + insets.Top + insets.Bottom }

    | Center(child) -> measure child c

    | SizedBox(w, h, child) ->
        let cw = w |> Option.defaultValue c.MaxW
        let ch = h |> Option.defaultValue c.MaxH
        let s = measure child { c with MaxW = cw; MaxH = ch }
        { Width = w |> Option.defaultValue s.Width; Height = h |> Option.defaultValue s.Height }

    | Expanded(_, child) ->
        measure child { c with MinW = 0.0f; MinH = 0.0f }

    | Row(_, _, spacing, children) | Column(_, _, spacing, children) ->
        let isRow = match widget with Row _ -> true | _ -> false
        measureStack isRow spacing children c

    | Clickable(_, child) | Hoverable(_, child) -> measure child c

    | Scrollable(_, child) ->
        let childSize = measure child { c with MaxH = infinityf }
        { Width = childSize.Width; Height = min childSize.Height c.MaxH }

    | Dynamic(builder) -> measure (builder()) c

and measureStack isRow spacing children c : Size =
    let n = children.Length
    let totalSpacing = if n > 1 then spacing * float32 (n - 1) else 0.0f

    // Find expanded children
    let expandedTotal = children |> List.sumBy (function Expanded(f, _) -> f | _ -> 0)

    // Measure non-expanded first
    let mutable usedMain = totalSpacing
    let mutable maxCross = 0.0f

    let _sizes =
        children |> List.map (fun child ->
            match child with
            | Expanded _ -> { Width = 0.0f; Height = 0.0f }
            | _ ->
                let s = measure child c
                if isRow then usedMain <- usedMain + s.Width; maxCross <- max maxCross s.Height
                else usedMain <- usedMain + s.Height; maxCross <- max maxCross s.Width
                s)

    // Remaining space for expanded
    let remaining = (if isRow then c.MaxW else c.MaxH) - usedMain
    if expandedTotal > 0 && remaining > 0.0f then
        usedMain <- usedMain + remaining

    if isRow then { Width = usedMain; Height = maxCross }
    else { Width = maxCross; Height = usedMain }

// =============================================================================
// Layout Pass
// =============================================================================

let rec layout (widget: Widget) (bounds: WRect) : LayoutNode =
    match widget with
    | Empty ->
        { Widget = widget; Bounds = bounds; Children = []; OnClick = None; OnHover = None; OnScroll = None; ScrollOffset = None }

    | Text _ ->
        { Widget = widget; Bounds = bounds; Children = []; OnClick = None; OnHover = None; OnScroll = None; ScrollOffset = None }

    | Image _ ->
        { Widget = widget; Bounds = bounds; Children = []; OnClick = None; OnHover = None; OnScroll = None; ScrollOffset = None }

    | Canvas _ ->
        { Widget = widget; Bounds = bounds; Children = []; OnClick = None; OnHover = None; OnScroll = None; ScrollOffset = None }

    | Box(_, _, child) ->
        let childNode = layout child bounds
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = None; OnScroll = None; ScrollOffset = None }

    | Padding(insets, child) ->
        let inner = {
            X = bounds.X + insets.Left; Y = bounds.Y + insets.Top
            Width = bounds.Width - insets.Left - insets.Right
            Height = bounds.Height - insets.Top - insets.Bottom
        }
        let childNode = layout child inner
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = None; OnScroll = None; ScrollOffset = None }

    | Center(child) ->
        let s = measure child (Constraints.loose bounds.Width bounds.Height)
        let inner = {
            X = bounds.X + (bounds.Width - s.Width) / 2.0f
            Y = bounds.Y + (bounds.Height - s.Height) / 2.0f
            Width = s.Width; Height = s.Height
        }
        let childNode = layout child inner
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = None; OnScroll = None; ScrollOffset = None }

    | SizedBox(_, _, child) ->
        let childNode = layout child bounds
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = None; OnScroll = None; ScrollOffset = None }

    | Expanded(_, child) ->
        let childNode = layout child bounds
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = None; OnScroll = None; ScrollOffset = None }

    | Row(mainAlign, crossAlign, spacing, children) ->
        layoutStack true mainAlign crossAlign spacing children bounds

    | Column(mainAlign, crossAlign, spacing, children) ->
        layoutStack false mainAlign crossAlign spacing children bounds

    | Clickable(onClick, child) ->
        let childNode = layout child bounds
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = Some onClick; OnHover = None; OnScroll = None; ScrollOffset = None }

    | Hoverable(onHover, child) ->
        let childNode = layout child bounds
        { Widget = widget; Bounds = bounds; Children = [childNode]; OnClick = None; OnHover = Some onHover; OnScroll = None; ScrollOffset = None }

    | Scrollable(state, child) ->
        layoutScrollable state child bounds

    | Dynamic(builder) ->
        layout (builder()) bounds

and layoutScrollable (state: ScrollState) (child: Widget) (bounds: WRect) : LayoutNode =
    let viewportH = bounds.Height
    let childSize = measure child { Constraints.loose bounds.Width bounds.Height with MaxH = infinityf }
    let contentH = childSize.Height

    // Write signals
    state.ContentHeight.Value <- contentH
    state.ViewportHeight.Value <- viewportH

    // Clamp offset
    let maxOffset = max 0.0f (contentH - viewportH)
    if state.Offset.Peek() < 0.0f then state.Offset.Value <- 0.0f
    if state.Offset.Peek() > maxOffset then state.Offset.Value <- maxOffset
    let offset = state.Offset.Peek()

    // Layout child shifted up by offset
    let childBounds = { X = bounds.X; Y = bounds.Y - offset; Width = bounds.Width; Height = contentH }
    let childNode = layout child childBounds

    // Scroll handler
    let onScroll ((_dx: float), (dy: float)) =
        let newOffset = state.Offset.Peek() + float32 dy * 40.0f
        state.Offset.Value <- max 0.0f (min (max 0.0f (contentH - viewportH)) newOffset)

    { Widget = Scrollable(state, child); Bounds = bounds; Children = [childNode]
      OnClick = None; OnHover = None; OnScroll = Some onScroll; ScrollOffset = Some offset }

and layoutStack isRow mainAlign crossAlign spacing children bounds : LayoutNode =
    let c = Constraints.loose bounds.Width bounds.Height
    let n = children.Length
    let totalSpacing = if n > 1 then spacing * float32 (n - 1) else 0.0f

    // Measure and collect info
    let expandedList = children |> List.mapi (fun i child ->
        match child with Expanded(f, _) -> Some(i, f) | _ -> None) |> List.choose id
    let totalFlex = expandedList |> List.sumBy snd

    // First pass: measure non-expanded
    let mutable usedMain = 0.0f
    let sizes =
        children
        |> List.map (fun child ->
            match child with
            | Expanded _ -> { Width = 0.0f; Height = 0.0f }
            | _ ->
                let s = measure child c
                usedMain <- usedMain + (if isRow then s.Width else s.Height)
                s)
        |> Array.ofList

    // Compute expanded sizes
    let remaining = (if isRow then bounds.Width else bounds.Height) - usedMain - totalSpacing
    for (i, flexVal) in expandedList do
        let expandedSize = if totalFlex > 0 then remaining * float32 flexVal / float32 totalFlex else 0.0f
        sizes.[i] <- if isRow then { Width = expandedSize; Height = bounds.Height }
                     else { Width = bounds.Width; Height = expandedSize }

    // Total size
    let totalMain = (sizes |> Array.sumBy (fun s -> if isRow then s.Width else s.Height)) + totalSpacing

    // Starting position based on main alignment
    let mutable pos =
        match mainAlign with
        | MStart -> 0.0f
        | MCenter -> ((if isRow then bounds.Width else bounds.Height) - totalMain) / 2.0f
        | MEnd -> (if isRow then bounds.Width else bounds.Height) - totalMain
        | MSpaceBetween -> 0.0f

    // Layout each child
    let childNodes = children |> List.mapi (fun i child ->
        let size = sizes.[i]
        let crossPos =
            match crossAlign with
            | CStart -> 0.0f
            | CCenter -> if isRow then (bounds.Height - size.Height) / 2.0f else (bounds.Width - size.Width) / 2.0f
            | CEnd -> if isRow then bounds.Height - size.Height else bounds.Width - size.Width
            | CStretch -> 0.0f

        let childBounds =
            if isRow then
                { X = bounds.X + pos; Y = bounds.Y + crossPos
                  Width = size.Width
                  Height = if crossAlign = CStretch then bounds.Height else size.Height }
            else
                { X = bounds.X + crossPos; Y = bounds.Y + pos
                  Width = if crossAlign = CStretch then bounds.Width else size.Width
                  Height = size.Height }

        pos <- pos + (if isRow then size.Width else size.Height) + spacing
        layout child childBounds)

    { Widget = Row(mainAlign, crossAlign, spacing, children); Bounds = bounds; Children = childNodes; OnClick = None; OnHover = None; OnScroll = None; ScrollOffset = None }

// =============================================================================
// Hit Testing
// =============================================================================

let rec hitTest (node: LayoutNode) x y : ((unit -> unit) option * (bool -> unit) option * (float * float -> unit) option) =
    if not (WRect.contains node.Bounds x y) then (None, None, None)
    else
        // Check children (reverse for z-order)
        // When descending into a scrollable, adjust Y by scroll offset
        let mutable click = node.OnClick
        let mutable hover = node.OnHover
        let mutable scroll = node.OnScroll
        let childY =
            match node.ScrollOffset with
            | Some offset -> y + float32 offset
            | None -> y
        for child in node.Children |> List.rev do
            let (c, h, s) = hitTest child x childY
            if c.IsSome then click <- c
            if h.IsSome then hover <- h
            if s.IsSome then scroll <- s
        (click, hover, scroll)

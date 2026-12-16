/// Complete CSS box model with per-side spacing, borders, and constraints
module Browser.BoxModel

open Browser.DrawOp

/// Box-sizing mode
type BoxSizing = ContentBox | BorderBox

/// Margin value - can be pixels or auto
type MarginValue = Pixels of float | Auto

module MarginValue =
    let zero = Pixels 0.0
    let toPixels (v: MarginValue) = match v with Pixels p -> p | Auto -> 0.0

/// Per-side spacing
type Sides<'T> = {
    Top: 'T
    Right: 'T
    Bottom: 'T
    Left: 'T
}

module Sides =
    let uniform value = { Top = value; Right = value; Bottom = value; Left = value }
    let zero = uniform 0.0

/// Border style. Hidden is like NoBorder visually but wins border-conflict
/// resolution in collapsed tables. Groove/Ridge/Inset/Outset are 3D bevels.
type BorderStyle =
    | NoBorder | Hidden | Solid | Dashed | Dotted | Double
    | Groove | Ridge | Inset | Outset

/// Border (per side)
type Border = {
    Width: float
    Style: BorderStyle
    Color: Color
}

module Border =
    let none = { Width = 0.0; Style = NoBorder; Color = Color.black }

/// Complete box model
type BoxModel = {
    /// Padding (inner spacing)
    Padding: Sides<float>
    /// Border
    Border: Sides<Border>
    /// Margin (outer spacing) - resolved pixel values
    Margin: Sides<float>
    /// Track which margins are "auto" (for centering)
    MarginLeftAuto: bool
    MarginRightAuto: bool
    MarginTopAuto: bool
    MarginBottomAuto: bool
    /// Box sizing mode
    BoxSizing: BoxSizing
    /// Width constraints
    MinWidth: float option
    MaxWidth: float option
    /// Height constraints
    MinHeight: float option
    MaxHeight: float option
}

module BoxModel =
    let defaults = {
        Padding = Sides.zero
        Border = Sides.uniform Border.none
        Margin = Sides.zero
        MarginLeftAuto = false
        MarginRightAuto = false
        MarginTopAuto = false
        MarginBottomAuto = false
        BoxSizing = ContentBox
        MinWidth = None
        MaxWidth = None
        MinHeight = None
        MaxHeight = None
    }

    /// Total horizontal border width
    let borderWidth (box: BoxModel) =
        box.Border.Left.Width + box.Border.Right.Width

    /// Total vertical border width
    let borderHeight (box: BoxModel) =
        box.Border.Top.Width + box.Border.Bottom.Width

    /// Total horizontal padding
    let paddingWidth (box: BoxModel) =
        box.Padding.Left + box.Padding.Right

    /// Total vertical padding
    let paddingHeight (box: BoxModel) =
        box.Padding.Top + box.Padding.Bottom

    /// Convert content width to outer width (including padding + border)
    let contentToOuter (box: BoxModel) (contentWidth: float) =
        match box.BoxSizing with
        | ContentBox ->
            contentWidth + paddingWidth box + borderWidth box
        | BorderBox ->
            contentWidth

    /// Convert outer width to content width
    let outerToContent (box: BoxModel) (outerWidth: float) =
        match box.BoxSizing with
        | ContentBox ->
            outerWidth
        | BorderBox ->
            max 0.0 (outerWidth - paddingWidth box - borderWidth box)

    /// Apply width constraints. Per CSS 2.1 §10.4, the used value is
    /// max(min-width, min(max-width, width)) — so min-width wins when min > max.
    let constrainWidth (box: BoxModel) (width: float) =
        let w = width
        let w = match box.MaxWidth with Some max -> min w max | None -> w
        let w = match box.MinWidth with Some min -> max w min | None -> w
        w

    /// Apply height constraints (max(min-height, min(max-height, height))).
    let constrainHeight (box: BoxModel) (height: float) =
        let h = height
        let h = match box.MaxHeight with Some max -> min h max | None -> h
        let h = match box.MinHeight with Some min -> max h min | None -> h
        h

/// Parse shorthand property (e.g., "10px 20px 30px 40px" -> top, right, bottom, left)
let parseShorthand (values: string list) (parse: string -> 'T option) (default': 'T) : Sides<'T> =
    match values with
    | [] -> Sides.uniform default'
    | [all] ->
        match parse all with
        | Some v -> Sides.uniform v
        | None -> Sides.uniform default'
    | [vertical; horizontal] ->
        match parse vertical, parse horizontal with
        | Some v, Some h -> { Top = v; Right = h; Bottom = v; Left = h }
        | _ -> Sides.uniform default'
    | [top; horizontal; bottom] ->
        match parse top, parse horizontal, parse bottom with
        | Some t, Some h, Some b -> { Top = t; Right = h; Bottom = b; Left = h }
        | _ -> Sides.uniform default'
    | top :: right :: bottom :: left :: _ ->
        match parse top, parse right, parse bottom, parse left with
        | Some t, Some r, Some b, Some l -> { Top = t; Right = r; Bottom = b; Left = l }
        | _ -> Sides.uniform default'

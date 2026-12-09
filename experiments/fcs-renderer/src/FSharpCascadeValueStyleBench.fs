module Browser.FSharpCascadeValueStyleBench

open Browser.BoxModel
open Browser.Cascade
open Browser.CssParser
open Browser.DrawOp
open Browser.Style
open Browser.Units

let private scaled value =
    int64 (value * 10.0)

let private scoreFloatOption value =
    match value with
    | Some v -> scaled v
    | None -> -19L

let private scoreStringOption (value: string option) =
    match value with
    | Some s -> int64 s.Length * 17L
    | None -> -23L

let private scoreColor (color: Color) =
    int64 color.R + int64 color.G * 3L + int64 color.B * 5L + int64 color.A * 7L

let private scoreColorOption value =
    match value with
    | Some color -> scoreColor color
    | None -> -29L

let private scoreDisplay value =
    match value with
    | Block -> 11L
    | Inline -> 13L
    | InlineBlock -> 17L
    | Flex -> 19L
    | InlineFlex -> 23L
    | Grid -> 29L
    | InlineGrid -> 31L
    | Table -> 37L
    | InlineTable -> 41L
    | TableRow -> 43L
    | TableCell -> 47L
    | TableRowGroup -> 53L
    | TableColumn -> 59L
    | TableColumnGroup -> 61L
    | TableCaption -> 67L
    | ListItem -> 71L
    | RunIn -> 73L
    | FlowRoot -> 79L
    | Contents -> 83L
    | DisplayNone -> 89L

let private scoreBorderStyle value =
    match value with
    | BoxModel.NoBorder -> 0L
    | BoxModel.Hidden -> 2L
    | BoxModel.Solid -> 3L
    | BoxModel.Dashed -> 5L
    | BoxModel.Dotted -> 7L
    | BoxModel.Double -> 11L
    | BoxModel.Groove -> 13L
    | BoxModel.Ridge -> 17L
    | BoxModel.Inset -> 19L
    | BoxModel.Outset -> 23L

let private scoreBorder (border: BoxModel.Border) =
    scaled border.Width + scoreBorderStyle border.Style + scoreColor border.Color

let private scoreFloatSides (sides: Sides<float>) =
    scaled sides.Top + scaled sides.Right * 3L + scaled sides.Bottom * 5L + scaled sides.Left * 7L

let private scoreBorderSides (sides: Sides<Border>) =
    scoreBorder sides.Top + scoreBorder sides.Right * 3L + scoreBorder sides.Bottom * 5L + scoreBorder sides.Left * 7L

let private scoreBoxModel (box: BoxModel.BoxModel) =
    scoreFloatSides box.Padding
    + scoreBorderSides box.Border
    + scoreFloatSides box.Margin
    + (if box.MarginLeftAuto then 101L else 0L)
    + (if box.MarginRightAuto then 103L else 0L)
    + (match box.BoxSizing with BoxModel.ContentBox -> 0L | BoxModel.BorderBox -> 107L)
    + scoreFloatOption box.MinWidth
    + scoreFloatOption box.MaxWidth
    + scoreFloatOption box.MinHeight
    + scoreFloatOption box.MaxHeight

let private pack3 a b c =
    let baseValue = 200000L
    let offset = 50000L
    (a + offset) + (b + offset) * baseValue + (c + offset) * baseValue * baseValue

let private scoreFontWeight value =
    match value with
    | Normal -> 0L
    | Bold -> 700L
    | Weight w -> int64 w

let private scoreFontStyle value =
    match value with
    | NormalStyle -> 0L
    | Italic -> 17L
    | Oblique -> 23L

let private scoreTextOverflow value =
    match value with
    | Some TextOverflowClip -> 31L
    | Some TextOverflowEllipsis -> 37L
    | None -> -31L

let private scoreFlexDirection value =
    match value with
    | Some Row -> 41L
    | Some Column -> 43L
    | Some RowReverse -> 47L
    | Some ColumnReverse -> 53L
    | None -> -41L

let private scoreFlexWrap value =
    match value with
    | Some NoWrap -> 59L
    | Some Wrap -> 61L
    | Some WrapReverse -> 67L
    | None -> -59L

let private scoreJustifyContent value =
    match value with
    | Some JustifyFlexStart -> 71L
    | Some JustifyFlexEnd -> 73L
    | Some JustifyCenter -> 79L
    | Some SpaceBetween -> 83L
    | Some SpaceAround -> 89L
    | Some SpaceEvenly -> 97L
    | None -> -71L

let private scoreAlignItems value =
    match value with
    | Some AlignFlexStart -> 101L
    | Some AlignFlexEnd -> 103L
    | Some AlignCenter -> 107L
    | Some AlignStretch -> 109L
    | Some AlignBaseline -> 113L
    | None -> -101L

let private scorePosition value =
    match value with
    | Static -> 0L
    | Relative -> 127L
    | Absolute -> 131L
    | Fixed -> 137L
    | Sticky -> 139L

let private scoreOverflow value =
    match value with
    | Some Visible -> 149L
    | Some Hidden -> 151L
    | Some Scroll -> 157L
    | Some Auto -> 163L
    | Some Clip -> 167L
    | None -> -149L

let private scoreStyleBoxAndColor (style: Style) =
    scoreDisplay style.Display
    + scoreFloatOption style.Width
    + scoreFloatOption style.Height
    + scoreBoxModel style.BoxModel
    + scoreColor style.Color
    + scoreColorOption style.BackgroundColor
    + scoreStringOption style.BackgroundImage

let private scoreStyleText (style: Style) =
    scoreFloatOption style.BorderRadius
    + scoreFloatOption style.BorderTopLeftRadius
    + scoreFloatOption style.BorderTopRightRadius
    + scaled style.FontSize
    + int64 style.FontFamily.Length * 167L
    + scoreFontWeight style.FontWeight
    + scoreFontStyle style.FontStyle
    + scoreFloatOption style.LineHeight
    + scoreStringOption style.TextAlign
    + scoreFloatOption style.TextIndent
    + scoreTextOverflow style.TextOverflow
    + scoreStringOption style.WhiteSpace
    + scoreStringOption style.WordBreak
    + scoreStringOption style.OverflowWrap

let private scoreStyleFlex (style: Style) =
    scoreFlexDirection style.FlexDirection
    + scoreFlexWrap style.FlexWrap
    + scoreJustifyContent style.JustifyContent
    + scoreAlignItems style.AlignItems
    + scoreFloatOption style.Gap
    + scoreFloatOption style.FlexGrow
    + scoreFloatOption style.FlexShrink
    + (match style.FlexBasis with
       | Some (FlexBasis.Pixels px) | Some (FlexBasis.Percentage px) -> scoreFloatOption (Some px)
       | Some (FlexBasis.Calculation expr) ->
           scoreFloatOption (Browser.Units.evalCalcWithPercentageBase (Some 100.0) Browser.Units.Context.defaults expr)
       | None -> scoreFloatOption None)
    + scoreAlignItems style.AlignSelf
    + scoreFloatOption (style.Order |> Option.map float)

let private scoreStylePositionAndPaint (style: Style) =
    scorePosition style.Position
    + scoreFloatOption style.Top
    + scoreFloatOption style.Right
    + scoreFloatOption style.Bottom
    + scoreFloatOption style.Left
    + scoreFloatOption (style.ZIndex |> Option.map float)
    + scoreOverflow style.OverflowX
    + scoreOverflow style.OverflowY
    + scoreFloatOption style.Opacity
    + scoreStringOption style.Cursor
    + scoreColorOption style.CaretColor
    + scoreColorOption style.AccentColor

let private scoreStyle (style: Style) =
    scoreStyleBoxAndColor style
    + scoreStyleText style
    + scoreStyleFlex style
    + scoreStylePositionAndPaint style

let private computedA : Map<string, Value> =
    Map.ofList [
        "display", Keyword "block"
        "width", Length(320.0, "px")
        "height", Length(50.0, "%")
        "font-size", Length(18.0, "px")
        "font-family", Keyword "Inter, Arial, sans-serif"
        "font-weight", Keyword "bold"
        "font-style", Keyword "italic"
        "line-height", Length(1.4, "")
        "color", Color(30uy, 40uy, 50uy, 255uy)
        "background-color", Keyword "#336699"
        "padding-top", Length(4.0, "px")
        "padding-right", Length(8.0, "px")
        "padding-bottom", Length(12.0, "px")
        "padding-left", Length(16.0, "px")
        "margin-top", Length(7.0, "px")
        "margin-right", Keyword "auto"
        "margin-bottom", Length(11.0, "px")
        "margin-left", Keyword "auto"
        "border-top-width", Length(2.0, "px")
        "border-top-style", Keyword "solid"
        "border-top-color", CurrentColor
        "border-right-width", Length(3.0, "px")
        "border-right-style", Keyword "dashed"
        "border-right-color", Color(10uy, 20uy, 30uy, 255uy)
        "border-bottom-width", Length(4.0, "px")
        "border-bottom-style", Keyword "dotted"
        "border-bottom-color", Keyword "#112233"
        "border-left-width", Length(5.0, "px")
        "border-left-style", Keyword "double"
        "border-left-color", Keyword "black"
        "box-sizing", Keyword "border-box"
        "min-width", Length(120.0, "px")
        "max-width", Length(640.0, "px")
        "min-height", Length(30.0, "px")
        "max-height", Length(75.0, "%")
        "border-radius", Length(6.0, "px")
        "text-align", Keyword "center"
        "text-indent", Length(2.0, "em")
        "text-overflow", Keyword "ellipsis"
        "white-space", Keyword "nowrap"
        "word-break", Keyword "break-word"
        "overflow-wrap", Keyword "anywhere"
        "position", Keyword "relative"
        "top", Length(10.0, "%")
        "right", Length(12.0, "px")
        "bottom", Length(3.0, "em")
        "left", Length(5.0, "%")
        "z-index", Keyword "7"
        "overflow", Keyword "hidden"
        "opacity", Keyword "0.75"
        "cursor", Keyword "pointer"
        "caret-color", Color(200uy, 10uy, 30uy, 255uy)
        "accent-color", Keyword "#00aa44"
    ]

let private computedB : Map<string, Value> =
    Map.ofList [
        "display", Keyword "flex"
        "width", Length(75.0, "%")
        "height", Length(12.0, "em")
        "font-size", Length(125.0, "%")
        "font-family", Keyword "Georgia, serif"
        "font-weight", Length(500.0, "")
        "font-style", Keyword "oblique"
        "line-height", Length(24.0, "px")
        "color", Keyword "rebeccapurple"
        "background-color", Color(240uy, 245uy, 250uy, 255uy)
        "padding", Length(1.25, "rem")
        "margin", Length(2.5, "em")
        "border-top-width", Length(1.0, "px")
        "border-top-style", Keyword "solid"
        "border-top-color", Keyword "currentColor"
        "box-sizing", Keyword "content-box"
        "min-width", Length(10.0, "em")
        "max-width", Length(90.0, "%")
        "min-height", Length(4.0, "rem")
        "max-height", Length(500.0, "px")
        "border-top-left-radius", Length(8.0, "px")
        "border-top-right-radius", Length(12.0, "px")
        "text-align", Keyword "left"
        "white-space", Keyword "pre-wrap"
        "flex-direction", Keyword "column"
        "flex-wrap", Keyword "wrap"
        "justify-content", Keyword "space-between"
        "align-items", Keyword "center"
        "gap", Length(14.0, "px")
        "flex-grow", Keyword "2"
        "flex-shrink", Length(0.5, "")
        "flex-basis", Length(180.0, "px")
        "align-self", Keyword "stretch"
        "order", Keyword "3"
        "position", Keyword "absolute"
        "top", Length(6.0, "px")
        "right", Length(2.0, "%")
        "bottom", Length(1.0, "rem")
        "left", Length(22.0, "px")
        "z-index", Length(4.0, "")
        "overflow-x", Keyword "scroll"
        "overflow-y", Keyword "auto"
        "opacity", Length(0.33, "")
        "cursor", Keyword "grab"
        "caret-color", Keyword "#ff00aa"
        "accent-color", Color(5uy, 90uy, 150uy, 255uy)
    ]

let private computedC : Map<string, Value> =
    Map.ofList [
        "display", Keyword "inline-block"
        "width", Var("--card-width", Some(Length(240.0, "px")))
        "height", Keyword "120px"
        "font-size", Keyword "20px"
        "font-family", Keyword "system-ui"
        "font-weight", Keyword "normal"
        "line-height", Length(150.0, "%")
        "color-scheme", Keyword "dark"
        "color", Keyword "light-dark(#111111, #eeeeee)"
        "background-color", Keyword "transparent"
        "background-image", Keyword "url(/assets/card.png)"
        "padding-left", Var("--space", Some(Length(12.0, "px")))
        "padding-right", Length(3.0, "ch")
        "margin-left", Length(5.0, "vw")
        "margin-right", Length(4.0, "vh")
        "border-top-width", Length(0.5, "em")
        "border-top-style", Keyword "solid"
        "border-top-color", CurrentColor
        "min-width", Keyword "0"
        "max-width", Keyword "300px"
        "min-height", Keyword "0"
        "max-height", Keyword "none"
        "text-align", Keyword "right"
        "text-indent", Length(10.0, "%")
        "text-overflow", Keyword "clip"
        "white-space", Keyword "pre-line"
        "position", Keyword "sticky"
        "top", Length(2.0, "rem")
        "overflow", Keyword "visible"
        "opacity", Keyword "1.2"
        "cursor", Keyword "text"
        "caret-color", CurrentColor
        "accent-color", Keyword "transparent"
    ]

let private chooseComputed iteration =
    match iteration % 3 with
    | 0 -> computedA
    | 1 -> computedB
    | _ -> computedC

let private contextFor iteration =
    {
        Context.defaults with
            RootFontSize = 18.0
            FontSize = 16.0 + float (iteration % 5)
            ViewportWidth = 1024.0 + float (iteration % 7) * 16.0
            ViewportHeight = 768.0 + float (iteration % 11) * 8.0
            ContainingWidth = Some(640.0 + float (iteration % 13) * 5.0)
            ContainingHeight = Some(360.0 + float (iteration % 17) * 3.0)
            ChRatio = 0.55
            ExRatio = 0.48
    }

let cascadeValueStyleBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let style = Cascade.valueToStyle (contextFor i) (chooseComputed i)
        checksum <- checksum + scoreStyle style
        i <- i + 1
    checksum

let cascadeResolveNoProgressBench (iterations: int) =
    let computed =
        Map.ofList [
            "color-scheme", Keyword "light"
        ]
    let value = Keyword "calc(light-dark(1px))"
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let resolved = Cascade.resolveVar computed value
        checksum <-
            checksum +
            match resolved with
            | Keyword s -> int64 s.Length * 101L
            | Color (r, g, b, a) -> int64 r + int64 g * 3L + int64 b * 5L + int64 a * 7L
            | Length (n, unit) -> scaled n + int64 unit.Length * 11L
            | _ -> -1L
        i <- i + 1
    checksum

let cascadeValueStyleGroupBench (group: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < 1 do
        let style = Cascade.valueToStyle (contextFor 0) computedA
        checksum <-
            match group with
            | 1 -> scoreStyleBoxAndColor style
            | 2 -> scoreStyleText style
            | 3 -> scoreStyleFlex style
            | 4 -> scoreStylePositionAndPaint style
            | 11 ->
                pack3
                    (scoreDisplay style.Display + scoreFloatOption style.Width + scoreFloatOption style.Height)
                    (scoreBoxModel style.BoxModel)
                    (scoreColor style.Color + scoreColorOption style.BackgroundColor + scoreStringOption style.BackgroundImage)
            | 12 ->
                pack3
                    (scoreFloatSides style.BoxModel.Padding)
                    (scoreBorderSides style.BoxModel.Border)
                    (scoreFloatSides style.BoxModel.Margin)
            | 13 ->
                pack3
                    ((if style.BoxModel.MarginLeftAuto then 101L else 0L)
                     + (if style.BoxModel.MarginRightAuto then 103L else 0L)
                     + (match style.BoxModel.BoxSizing with BoxModel.ContentBox -> 0L | BoxModel.BorderBox -> 107L))
                    (scoreFloatOption style.BoxModel.MinWidth + scoreFloatOption style.BoxModel.MaxWidth)
                    (scoreFloatOption style.BoxModel.MinHeight + scoreFloatOption style.BoxModel.MaxHeight)
            | 14 ->
                pack3
                    (scoreColor style.Color)
                    (scoreColorOption style.BackgroundColor)
                    (scoreStringOption style.BackgroundImage)
            | 15 ->
                pack3
                    (scoreBorder style.BoxModel.Border.Top)
                    (scoreBorder style.BoxModel.Border.Right)
                    (scoreBorder style.BoxModel.Border.Bottom)
            | 21 -> scoreDisplay style.Display + scoreFloatOption style.Width + scoreFloatOption style.Height
            | 22 -> scoreBoxModel style.BoxModel
            | 23 -> scoreColor style.Color + scoreColorOption style.BackgroundColor + scoreStringOption style.BackgroundImage
            | 24 -> scoreColor style.Color
            | 25 -> scoreColorOption style.BackgroundColor
            | 26 -> scoreStringOption style.BackgroundImage
            | 31 -> scoreFloatSides style.BoxModel.Padding
            | 32 -> scoreBorderSides style.BoxModel.Border
            | 33 -> scoreFloatSides style.BoxModel.Margin
            | 34 ->
                (if style.BoxModel.MarginLeftAuto then 101L else 0L)
                + (if style.BoxModel.MarginRightAuto then 103L else 0L)
                + (match style.BoxModel.BoxSizing with BoxModel.ContentBox -> 0L | BoxModel.BorderBox -> 107L)
            | 35 -> scoreFloatOption style.BoxModel.MinWidth + scoreFloatOption style.BoxModel.MaxWidth
            | 36 -> scoreFloatOption style.BoxModel.MinHeight + scoreFloatOption style.BoxModel.MaxHeight
            | _ -> scoreStyle style
        i <- i + 1
    checksum

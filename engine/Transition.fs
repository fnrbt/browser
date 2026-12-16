/// CSS Transition interpolation
module Browser.Transition

open Browser.Style
open Browser.BoxModel
open Browser.DrawOp
open Browser.MutableDom

/// Active CSS transition for a node
type ActiveTransition = {
    NodeId: NodeId
    StartStyle: Style
    EndStyle: Style
    StartTime: float  // ms
}

/// Active CSS animation for a node
type ActiveAnimation = {
    NodeId: NodeId
    AnimationName: string
    Keyframes: (float * Style) list  // (percentage 0-100, resolved style) sorted
    BaseStyle: Style
    RequiresLayout: bool
    Duration: float
    Delay: float
    Timing: TransitionTiming
    IterationCount: float option   // None = infinite
    Direction: AnimationDirection
    FillMode: AnimationFillMode
    StartTime: float
    // Scroll-driven animations (animation-timeline). Auto = ordinary time-based.
    Timeline: AnimationTimeline
    RangeStart: RangeBound
    RangeEnd: RangeBound
    ElementTop: float      // absolute top (for view() timelines)
    ElementHeight: float
    // CSS property names the keyframes explicitly declare. Needed because a
    // resolved style can't distinguish "declared transparent" from "not set"
    // (both become BackgroundColor=None), yet a keyframe declaring transparent
    // must override the base.
    AnimatedProps: Set<string>
}

/// Scroll position context for resolving scroll/view-driven animations.
type ScrollProgressCtx = {
    ScrollY: float
    MaxScrollY: float    // max(0, contentHeight - viewportHeight)
    ScrollX: float
    MaxScrollX: float
    ViewportH: float
}

/// Cubic bezier easing function
let cubicBezier (p1x: float) (p1y: float) (p2x: float) (p2y: float) (t: float) : float =
    // Simplified cubic bezier (Newton-Raphson approximation would be more accurate)
    // For now, use direct cubic calculation
    let u = 1.0 - t
    let tt = t * t
    let uu = u * u
    let uuu = uu * u
    let ttt = tt * t

    // Cubic bezier: B(t) = (1-t)³P₀ + 3(1-t)²tP₁ + 3(1-t)t²P₂ + t³P₃
    // P₀ = (0,0), P₃ = (1,1), P₁ = (p1x, p1y), P₂ = (p2x, p2y)
    let y = 3.0 * uu * t * p1y + 3.0 * u * tt * p2y + ttt
    y

/// Apply easing function to linear progress (0.0 to 1.0)
let applyEasing (timing: TransitionTiming) (t: float) : float =
    let t = max 0.0 (min 1.0 t)  // Clamp to [0, 1]
    match timing with
    | Linear -> t
    | Ease -> cubicBezier 0.25 0.1 0.25 1.0 t
    | EaseIn -> cubicBezier 0.42 0.0 1.0 1.0 t
    | EaseOut -> cubicBezier 0.0 0.0 0.58 1.0 t
    | EaseInOut -> cubicBezier 0.42 0.0 0.58 1.0 t
    | CubicBezier (p1x, p1y, p2x, p2y) -> cubicBezier p1x p1y p2x p2y t

/// Interpolate between two colors
let interpolateColor (c1: Color) (c2: Color) (t: float) : Color =
    {
        R = byte (float c1.R + (float c2.R - float c1.R) * t)
        G = byte (float c1.G + (float c2.G - float c1.G) * t)
        B = byte (float c1.B + (float c2.B - float c1.B) * t)
        A = byte (float c1.A + (float c2.A - float c1.A) * t)
    }

/// Interpolate between two floats
let interpolateFloat (v1: float) (v2: float) (t: float) : float =
    v1 + (v2 - v1) * t

/// Interpolate between two optional floats
let interpolateFloatOpt (v1: float option) (v2: float option) (t: float) : float option =
    match v1, v2 with
    | Some f1, Some f2 -> Some (interpolateFloat f1 f2 t)
    | None, Some f2 -> Some (f2 * t)  // Fade in from 0
    | Some f1, None -> Some (f1 * (1.0 - t))  // Fade out to 0
    | None, None -> None

/// Interpolate between two optional colors
let interpolateColorOpt (c1: Color option) (c2: Color option) (t: float) : Color option =
    match c1, c2 with
    | Some col1, Some col2 -> Some (interpolateColor col1 col2 t)
    | None, Some col2 ->
        // Fade in from transparent
        let transparent = { col2 with A = 0uy }
        Some (interpolateColor transparent col2 t)
    | Some col1, None ->
        // Fade out to transparent
        let transparent = { col1 with A = 0uy }
        Some (interpolateColor col1 transparent t)
    | None, None -> None

/// Interpolate between two transform functions (if same type)
let interpolateTransform (t1: TransformFunction) (t2: TransformFunction) (t: float) : TransformFunction =
    match t1, t2 with
    | TransformFunction.Translate (x1, y1), TransformFunction.Translate (x2, y2) ->
        TransformFunction.Translate (interpolateFloat x1 x2 t, interpolateFloat y1 y2 t)
    | TransformFunction.TranslatePercent (x1, y1), TransformFunction.TranslatePercent (x2, y2) ->
        TransformFunction.TranslatePercent (interpolateFloat x1 x2 t, interpolateFloat y1 y2 t)
    | TransformFunction.Rotate deg1, TransformFunction.Rotate deg2 ->
        TransformFunction.Rotate (interpolateFloat deg1 deg2 t)
    | TransformFunction.Scale (x1, y1), TransformFunction.Scale (x2, y2) ->
        TransformFunction.Scale (interpolateFloat x1 x2 t, interpolateFloat y1 y2 t)
    | TransformFunction.Skew (x1, y1), TransformFunction.Skew (x2, y2) ->
        TransformFunction.Skew (interpolateFloat x1 x2 t, interpolateFloat y1 y2 t)
    | TransformFunction.Translate3d (x1, y1, z1), TransformFunction.Translate3d (x2, y2, z2) ->
        TransformFunction.Translate3d (interpolateFloat x1 x2 t, interpolateFloat y1 y2 t, interpolateFloat z1 z2 t)
    | TransformFunction.Scale3d (x1, y1, z1), TransformFunction.Scale3d (x2, y2, z2) ->
        TransformFunction.Scale3d (interpolateFloat x1 x2 t, interpolateFloat y1 y2 t, interpolateFloat z1 z2 t)
    | TransformFunction.Perspective d1, TransformFunction.Perspective d2 ->
        TransformFunction.Perspective (interpolateFloat d1 d2 t)
    | _ -> if t < 0.5 then t1 else t2  // Snap for incompatible transforms

let private interpolateVisibility (v1: Visibility option) (v2: Visibility option) (t: float) : Visibility option =
    if v1 = v2 then v1
    elif t >= 1.0 then v2
    elif t <= 0.0 then v1
    elif v1 = Some VisibilityVisible || v2 = Some VisibilityVisible then Some VisibilityVisible
    elif t < 0.5 then v1 else v2

/// Interpolate between two styles for a specific property
let interpolateStyle (style1: Style) (style2: Style) (property: string) (progress: float) (timing: TransitionTiming) : Style =
    let t = applyEasing timing progress

    match property with
    | "opacity" ->
        { style1 with Opacity = interpolateFloatOpt style1.Opacity style2.Opacity t }

    | "background-color" ->
        { style1 with BackgroundColor = interpolateColorOpt style1.BackgroundColor style2.BackgroundColor t }

    | "color" ->
        let newColor = interpolateColor style1.Color style2.Color t
        { style1 with Color = newColor }

    | "width" ->
        { style1 with Width = interpolateFloatOpt style1.Width style2.Width t }

    | "height" ->
        { style1 with Height = interpolateFloatOpt style1.Height style2.Height t }

    | "transform" ->
        // Interpolate transforms if lists have same length and compatible types
        match style1.Transform, style2.Transform with
        | Some t1s, Some t2s when t1s.Length = t2s.Length ->
            let interpolated = List.map2 (fun tf1 tf2 -> interpolateTransform tf1 tf2 t) t1s t2s
            { style1 with Transform = Some interpolated }
        | None, Some t2s ->
            { style1 with Transform = Some t2s }  // Simplified: just snap
        | _ -> style1

    | "margin-top" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Margin = { m.Margin with Top = interpolateFloat m.Margin.Top m2.Margin.Top t } } }
    | "margin-right" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Margin = { m.Margin with Right = interpolateFloat m.Margin.Right m2.Margin.Right t } } }
    | "margin-bottom" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Margin = { m.Margin with Bottom = interpolateFloat m.Margin.Bottom m2.Margin.Bottom t } } }
    | "margin-left" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Margin = { m.Margin with Left = interpolateFloat m.Margin.Left m2.Margin.Left t } } }

    | "padding-top" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Padding = { m.Padding with Top = interpolateFloat m.Padding.Top m2.Padding.Top t } } }
    | "padding-right" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Padding = { m.Padding with Right = interpolateFloat m.Padding.Right m2.Padding.Right t } } }
    | "padding-bottom" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Padding = { m.Padding with Bottom = interpolateFloat m.Padding.Bottom m2.Padding.Bottom t } } }
    | "padding-left" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Padding = { m.Padding with Left = interpolateFloat m.Padding.Left m2.Padding.Left t } } }

    | "font-size" ->
        { style1 with FontSize = interpolateFloat style1.FontSize style2.FontSize t }

    | "top" -> { style1 with Top = interpolateFloatOpt style1.Top style2.Top t }
    | "right" -> { style1 with Right = interpolateFloatOpt style1.Right style2.Right t }
    | "bottom" -> { style1 with Bottom = interpolateFloatOpt style1.Bottom style2.Bottom t }
    | "left" -> { style1 with Left = interpolateFloatOpt style1.Left style2.Left t }

    | "border-radius" ->
        { style1 with BorderRadius = interpolateFloatOpt style1.BorderRadius style2.BorderRadius t }

    | "max-width" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with MaxWidth = interpolateFloatOpt m.MaxWidth m2.MaxWidth t } }
    | "max-height" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with MaxHeight = interpolateFloatOpt m.MaxHeight m2.MaxHeight t } }

    | "min-width" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with MinWidth = interpolateFloatOpt m.MinWidth m2.MinWidth t } }
    | "min-height" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with MinHeight = interpolateFloatOpt m.MinHeight m2.MinHeight t } }

    | "letter-spacing" ->
        { style1 with LetterSpacing = interpolateFloatOpt style1.LetterSpacing style2.LetterSpacing t }
    | "word-spacing" ->
        { style1 with WordSpacing = interpolateFloatOpt style1.WordSpacing style2.WordSpacing t }
    | "line-height" ->
        { style1 with LineHeight = interpolateFloatOpt style1.LineHeight style2.LineHeight t }

    | "outline-width" ->
        { style1 with OutlineWidth = interpolateFloatOpt style1.OutlineWidth style2.OutlineWidth t }
    | "outline-offset" ->
        { style1 with OutlineOffset = interpolateFloatOpt style1.OutlineOffset style2.OutlineOffset t }
    | "outline-color" ->
        { style1 with OutlineColor = interpolateColorOpt style1.OutlineColor style2.OutlineColor t }

    | "border-top-left-radius" ->
        { style1 with BorderTopLeftRadius = interpolateFloatOpt style1.BorderTopLeftRadius style2.BorderTopLeftRadius t }
    | "border-top-right-radius" ->
        { style1 with BorderTopRightRadius = interpolateFloatOpt style1.BorderTopRightRadius style2.BorderTopRightRadius t }
    | "border-bottom-left-radius" ->
        { style1 with BorderBottomLeftRadius = interpolateFloatOpt style1.BorderBottomLeftRadius style2.BorderBottomLeftRadius t }
    | "border-bottom-right-radius" ->
        { style1 with BorderBottomRightRadius = interpolateFloatOpt style1.BorderBottomRightRadius style2.BorderBottomRightRadius t }

    | "flex-grow" ->
        { style1 with FlexGrow = interpolateFloatOpt style1.FlexGrow style2.FlexGrow t }
    | "flex-shrink" ->
        { style1 with FlexShrink = interpolateFloatOpt style1.FlexShrink style2.FlexShrink t }

    | "gap" ->
        { style1 with Gap = interpolateFloatOpt style1.Gap style2.Gap t }
    | "row-gap" ->
        { style1 with RowGap = interpolateFloatOpt style1.RowGap style2.RowGap t }
    | "column-gap" ->
        { style1 with ColumnGap = interpolateFloatOpt style1.ColumnGap style2.ColumnGap t }

    | "border-top-color" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Border = { m.Border with Top = { m.Border.Top with Color = interpolateColor m.Border.Top.Color m2.Border.Top.Color t } } } }
    | "border-right-color" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Border = { m.Border with Right = { m.Border.Right with Color = interpolateColor m.Border.Right.Color m2.Border.Right.Color t } } } }
    | "border-bottom-color" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Border = { m.Border with Bottom = { m.Border.Bottom with Color = interpolateColor m.Border.Bottom.Color m2.Border.Bottom.Color t } } } }
    | "border-left-color" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        { style1 with BoxModel = { m with Border = { m.Border with Left = { m.Border.Left with Color = interpolateColor m.Border.Left.Color m2.Border.Left.Color t } } } }
    | "border-color" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        let b = m.Border
        let b2 = m2.Border
        let nb = { Top = { b.Top with Color = interpolateColor b.Top.Color b2.Top.Color t }; Right = { b.Right with Color = interpolateColor b.Right.Color b2.Right.Color t }; Bottom = { b.Bottom with Color = interpolateColor b.Bottom.Color b2.Bottom.Color t }; Left = { b.Left with Color = interpolateColor b.Left.Color b2.Left.Color t } }
        { style1 with BoxModel = { m with Border = nb } }
    | "border-width" ->
        let m = style1.BoxModel
        let m2 = style2.BoxModel
        let b = m.Border
        let b2 = m2.Border
        let nb = { Top = { b.Top with Width = interpolateFloat b.Top.Width b2.Top.Width t }; Right = { b.Right with Width = interpolateFloat b.Right.Width b2.Right.Width t }; Bottom = { b.Bottom with Width = interpolateFloat b.Bottom.Width b2.Bottom.Width t }; Left = { b.Left with Width = interpolateFloat b.Left.Width b2.Left.Width t } }
        { style1 with BoxModel = { m with Border = nb } }
    | "visibility" ->
        { style1 with Visibility = interpolateVisibility style1.Visibility style2.Visibility t }

    | "all" ->
        // Interpolate all animatable properties
        let s = style1
        let s = { s with Opacity = interpolateFloatOpt style1.Opacity style2.Opacity t }
        let s = { s with Visibility = interpolateVisibility style1.Visibility style2.Visibility t }
        let s = { s with BackgroundColor = interpolateColorOpt style1.BackgroundColor style2.BackgroundColor t }
        let s = { s with Color = interpolateColor style1.Color style2.Color t }
        let s = { s with Width = interpolateFloatOpt style1.Width style2.Width t }
        let s = { s with Height = interpolateFloatOpt style1.Height style2.Height t }
        let s = { s with FontSize = interpolateFloat style1.FontSize style2.FontSize t }
        let s = { s with BorderRadius = interpolateFloatOpt style1.BorderRadius style2.BorderRadius t }
        let s = { s with Top = interpolateFloatOpt style1.Top style2.Top t }
        let s = { s with Right = interpolateFloatOpt style1.Right style2.Right t }
        let s = { s with Bottom = interpolateFloatOpt style1.Bottom style2.Bottom t }
        let s = { s with Left = interpolateFloatOpt style1.Left style2.Left t }
        let s = { s with LetterSpacing = interpolateFloatOpt style1.LetterSpacing style2.LetterSpacing t }
        let s = { s with WordSpacing = interpolateFloatOpt style1.WordSpacing style2.WordSpacing t }
        let s = { s with LineHeight = interpolateFloatOpt style1.LineHeight style2.LineHeight t }
        let s = { s with OutlineWidth = interpolateFloatOpt style1.OutlineWidth style2.OutlineWidth t }
        let s = { s with OutlineOffset = interpolateFloatOpt style1.OutlineOffset style2.OutlineOffset t }
        let s = { s with OutlineColor = interpolateColorOpt style1.OutlineColor style2.OutlineColor t }
        let s = { s with BorderTopLeftRadius = interpolateFloatOpt style1.BorderTopLeftRadius style2.BorderTopLeftRadius t }
        let s = { s with BorderTopRightRadius = interpolateFloatOpt style1.BorderTopRightRadius style2.BorderTopRightRadius t }
        let s = { s with BorderBottomLeftRadius = interpolateFloatOpt style1.BorderBottomLeftRadius style2.BorderBottomLeftRadius t }
        let s = { s with BorderBottomRightRadius = interpolateFloatOpt style1.BorderBottomRightRadius style2.BorderBottomRightRadius t }
        let s = { s with FlexGrow = interpolateFloatOpt style1.FlexGrow style2.FlexGrow t }
        let s = { s with FlexShrink = interpolateFloatOpt style1.FlexShrink style2.FlexShrink t }
        let s = { s with Gap = interpolateFloatOpt style1.Gap style2.Gap t }
        let s = { s with RowGap = interpolateFloatOpt style1.RowGap style2.RowGap t }
        let s = { s with ColumnGap = interpolateFloatOpt style1.ColumnGap style2.ColumnGap t }
        let m1 = style1.BoxModel
        let m2 = style2.BoxModel
        let newMargin = { Top = interpolateFloat m1.Margin.Top m2.Margin.Top t; Right = interpolateFloat m1.Margin.Right m2.Margin.Right t; Bottom = interpolateFloat m1.Margin.Bottom m2.Margin.Bottom t; Left = interpolateFloat m1.Margin.Left m2.Margin.Left t }
        let newPadding = { Top = interpolateFloat m1.Padding.Top m2.Padding.Top t; Right = interpolateFloat m1.Padding.Right m2.Padding.Right t; Bottom = interpolateFloat m1.Padding.Bottom m2.Padding.Bottom t; Left = interpolateFloat m1.Padding.Left m2.Padding.Left t }
        let newBorder =
            { Top = { m1.Border.Top with Width = interpolateFloat m1.Border.Top.Width m2.Border.Top.Width t; Color = interpolateColor m1.Border.Top.Color m2.Border.Top.Color t }
              Right = { m1.Border.Right with Width = interpolateFloat m1.Border.Right.Width m2.Border.Right.Width t; Color = interpolateColor m1.Border.Right.Color m2.Border.Right.Color t }
              Bottom = { m1.Border.Bottom with Width = interpolateFloat m1.Border.Bottom.Width m2.Border.Bottom.Width t; Color = interpolateColor m1.Border.Bottom.Color m2.Border.Bottom.Color t }
              Left = { m1.Border.Left with Width = interpolateFloat m1.Border.Left.Width m2.Border.Left.Width t; Color = interpolateColor m1.Border.Left.Color m2.Border.Left.Color t } }
        let s = { s with BoxModel = { m1 with Margin = newMargin; Padding = newPadding; Border = newBorder; MaxWidth = interpolateFloatOpt m1.MaxWidth m2.MaxWidth t; MaxHeight = interpolateFloatOpt m1.MaxHeight m2.MaxHeight t; MinWidth = interpolateFloatOpt m1.MinWidth m2.MinWidth t; MinHeight = interpolateFloatOpt m1.MinHeight m2.MinHeight t } }
        // Add transform interpolation for "all"
        match style1.Transform, style2.Transform with
        | Some t1s, Some t2s when t1s.Length = t2s.Length ->
            let interpolated = List.map2 (fun tf1 tf2 -> interpolateTransform tf1 tf2 t) t1s t2s
            { s with Transform = Some interpolated; Visibility = if t < 0.5 then style1.Visibility else style2.Visibility }
        | _ -> { s with Visibility = if t < 0.5 then style1.Visibility else style2.Visibility }

    | _ -> style1  // Property not supported for transition

/// Calculate interpolated style at a specific time point
let interpolateAtTime (startStyle: Style) (endStyle: Style) (elapsedMs: float) : Style =
    match endStyle.Transition with
    | None -> endStyle  // No transition, use end style
    | Some transitions ->
        // Apply each transition
        transitions
        |> List.fold (fun currentStyle trans ->
            // Check if we're past the delay
            if elapsedMs < trans.Delay then
                startStyle  // Still in delay, use start style
            else
                let adjustedTime = elapsedMs - trans.Delay
                let progress = adjustedTime / trans.Duration

                if progress >= 1.0 then
                    endStyle  // Transition complete
                else
                    interpolateStyle startStyle endStyle trans.Property progress trans.Timing
        ) startStyle

// ============================================================================
// Animation runtime helpers (pure functions, no mutable state)
// ============================================================================

let rec private listLast = function
    | [x] -> x
    | _ :: xs -> listLast xs
    | [] -> failwith "empty keyframes"

/// Find bounding keyframes for a given percentage
let findBoundingKeyframes (pct: float) (kfs: (float * Style) list) =
    let mutable before = List.head kfs
    let mutable after = listLast kfs
    for kf in kfs do
        if fst kf <= pct then before <- kf
    for kf in List.rev kfs do
        if fst kf >= pct then after <- kf
    (before, after)

/// Calculate the animated style at the current time.
///
/// For a single-shot render the t=0 frame of a fade-in (opacity:0) would
/// hide the entire content for the screenshot even though a user sitting at
/// the page would see it 100–500ms later. We diverge from the CSS spec for
/// headless output: skip backwards fill (during delay) entirely, and jump
/// running infinite/long animations to their forwards-fill terminal value.
/// Real ticking animations in interactive mode still run normally as the
/// clock advances and tickAnimations completes them.
/// When true, animations are rendered at their forwards-fill terminal state
/// instead of interpolating. Set by --browse mode so a single screenshot
/// captures the final visible state of a fade-in rather than its t≈0 frame.
let mutable jumpToEndForHeadless = false

let animateStyle (anim: ActiveAnimation) (now: float) : Style option =
    let elapsed = now - anim.StartTime - anim.Delay
    if elapsed < 0.0 then
        // CSS spec: backwards/both fill apply the first keyframe during the
        // delay period. In interactive mode this is correct; in headless
        // single-shot mode (jumpToEndForHeadless) we skip it so a fade-in
        // doesn't hide its content for the entire screenshot.
        if jumpToEndForHeadless then None
        else
            match anim.FillMode with
            | AnimationBackwards | AnimationBoth ->
                Some (snd (List.head anim.Keyframes))
            | _ -> None
    elif anim.Duration <= 0.0 then
        match anim.FillMode with
        | AnimationForwards | AnimationBoth when not anim.Keyframes.IsEmpty ->
            Some (snd (listLast anim.Keyframes))
        | _ -> None
    elif jumpToEndForHeadless then
        // Apply the last keyframe's animated values *on top of* the base style
        // so non-animated properties (background, padding, etc.) are preserved.
        // Most animations only animate opacity/transform/color; cover those.
        let endKf = snd (listLast anim.Keyframes)
        let merged = anim.BaseStyle
        let merged = match endKf.Opacity with Some _ -> { merged with Opacity = endKf.Opacity } | None -> merged
        let merged = match endKf.Visibility with Some _ -> { merged with Visibility = endKf.Visibility } | None -> merged
        let merged = match endKf.BackgroundColor with Some _ -> { merged with BackgroundColor = endKf.BackgroundColor } | None -> merged
        // Color is required (not option). Keyframes that don't set color
        // produce a default color, so only override when caller actually set
        // color in @keyframes — heuristically, when the keyframe color differs
        // from the base. (Cheap check; rare to hit anyway.)
        let merged =
            if endKf.Color <> anim.BaseStyle.Color then { merged with Color = endKf.Color }
            else merged
        let merged = match endKf.Transform with Some _ -> { merged with Transform = endKf.Transform } | None -> merged
        let merged = match endKf.Width with Some _ -> { merged with Width = endKf.Width } | None -> merged
        let merged = match endKf.Height with Some _ -> { merged with Height = endKf.Height } | None -> merged
        Some merged
    else
        let totalIter = elapsed / anim.Duration
        let maxIter = anim.IterationCount |> Option.defaultValue infinity
        if totalIter >= maxIter then
            match anim.FillMode with
            | AnimationForwards | AnimationBoth ->
                Some (snd (listLast anim.Keyframes))
            | _ -> None
        else
            let frac = totalIter - floor totalIter
            let pct =
                match anim.Direction with
                | AnimationNormal -> frac * 100.0
                | AnimationReverse -> (1.0 - frac) * 100.0
                | AnimationAlternate ->
                    if int (floor totalIter) % 2 = 0 then frac * 100.0
                    else (1.0 - frac) * 100.0
                | AnimationAlternateReverse ->
                    if int (floor totalIter) % 2 = 0 then (1.0 - frac) * 100.0
                    else frac * 100.0
            let (bPct, bStyle), (aPct, aStyle) = findBoundingKeyframes pct anim.Keyframes
            let local = if aPct = bPct then 1.0
                        else (pct - bPct) / (aPct - bPct)
            let eased = applyEasing anim.Timing local
            Some (interpolateStyle bStyle aStyle "all" eased Linear)

/// Resolve a scroll/view-driven animation's timeline progress (0..1), or None if
/// it's an ordinary time-based animation.
let scrollProgress (anim: ActiveAnimation) (ctx: ScrollProgressCtx) : float option =
    let resolveBound (b: RangeBound) (maxScroll: float) (deflt: float) =
        match b with
        | RangeNormal -> deflt
        | RangeLengthPx px -> px
        | RangePercent p -> p / 100.0 * maxScroll
    match anim.Timeline with
    | TimelineAuto | TimelineNone -> None
    | TimelineScroll(_scroller, axis) ->
        let (scroll, maxScroll) =
            match axis with
            | AxisInline | AxisX -> (ctx.ScrollX, ctx.MaxScrollX)
            | _ -> (ctx.ScrollY, ctx.MaxScrollY)
        let startPx = resolveBound anim.RangeStart maxScroll 0.0
        let endPx = resolveBound anim.RangeEnd maxScroll maxScroll
        let p =
            if endPx > startPx then (scroll - startPx) / (endPx - startPx)
            elif scroll >= startPx then 1.0 else 0.0
        Some (max 0.0 (min 1.0 p))
    | TimelineView _axis ->
        // Element progress through the scrollport ("cover" range): 0% when the
        // element's top edge sits at the viewport bottom, 100% when its bottom
        // edge passes the viewport top.
        if ctx.ViewportH <= 0.0 then Some 0.0
        else
            let topInViewport = anim.ElementTop - ctx.ScrollY
            let total = ctx.ViewportH + anim.ElementHeight
            let p = if total > 0.0 then (ctx.ViewportH - topInViewport) / total else 0.0
            Some (max 0.0 (min 1.0 p))

/// Compute the style for a scroll/view-driven animation at a given progress.
/// Keyframes carry only the properties they declare, so we interpolate them and
/// overlay just the animated (option-typed) fields onto the base style. Implicit
/// endpoints (a from-only @keyframes) interpolate toward the base style.
let scrollAnimatedStyle (anim: ActiveAnimation) (progress: float) : Style =
    let baseS = anim.BaseStyle
    let kfs =
        let raw = anim.Keyframes
        if raw.IsEmpty then [(0.0, baseS); (100.0, baseS)]
        else
            let withStart = if fst (List.head raw) > 0.0 then (0.0, baseS) :: raw else raw
            if fst (listLast withStart) < 100.0 then withStart @ [(100.0, baseS)] else withStart
    let pct0 = progress * 100.0
    let pct =
        match anim.Direction with
        | AnimationReverse | AnimationAlternateReverse -> 100.0 - pct0
        | _ -> pct0
    let (bPct, bStyle), (aPct, aStyle) = findBoundingKeyframes pct kfs
    let local = if aPct = bPct then 1.0 else (pct - bPct) / (aPct - bPct)
    let eased = applyEasing anim.Timing local
    let interp = interpolateStyle bStyle aStyle "all" eased Linear
    // Overlay a field only when the keyframes explicitly declare its property.
    // A keyframe value that resolves to None (e.g. transparent background) still
    // overrides the base — that's why we key off declared property names, not
    // whether the resolved option is Some.
    let pick prop sel = if Set.contains prop anim.AnimatedProps then sel interp else sel baseS
    { baseS with
        BackgroundColor = pick "background-color" (fun s -> s.BackgroundColor)
        Color = pick "color" (fun s -> s.Color)
        Opacity = pick "opacity" (fun s -> s.Opacity)
        Transform = pick "transform" (fun s -> s.Transform)
        Filter = pick "filter" (fun s -> s.Filter)
        BackdropFilter = pick "backdrop-filter" (fun s -> s.BackdropFilter)
        Width = pick "width" (fun s -> s.Width)
        Height = pick "height" (fun s -> s.Height)
        BorderRadius = pick "border-radius" (fun s -> s.BorderRadius)
        Visibility = pick "visibility" (fun s -> s.Visibility) }

/// Build style overrides map from active animations and transitions.
/// scrollCtx resolves scroll/view-driven animations (animation-timeline).
let buildStyleOverridesWithScroll
    (activeAnimations: ResizeArray<ActiveAnimation>)
    (activeTransitions: ResizeArray<ActiveTransition>)
    (now: float)
    (scrollCtx: ScrollProgressCtx) : Map<NodeId, Style> =
    let mutable overrides = Map.empty
    for anim in activeAnimations do
        match anim.Timeline with
        | TimelineAuto | TimelineNone ->
            match animateStyle anim now with
            | Some s -> overrides <- Map.add anim.NodeId s overrides
            | None -> ()
        | _ ->
            match scrollProgress anim scrollCtx with
            | Some p -> overrides <- Map.add anim.NodeId (scrollAnimatedStyle anim p) overrides
            | None -> ()
    for t in activeTransitions do
        let elapsed = now - t.StartTime
        let interpolated = interpolateAtTime t.StartStyle t.EndStyle elapsed
        overrides <- Map.add t.NodeId interpolated overrides
    overrides

let private styleLayoutEquivalent (a: Style) (b: Style) =
    a.Display = b.Display
    && a.Width = b.Width
    && a.Height = b.Height
    && a.BoxModel = b.BoxModel
    && a.FontSize = b.FontSize
    && a.FontFamily = b.FontFamily
    && a.FontWeight = b.FontWeight
    && a.FontStyle = b.FontStyle
    && a.LineHeight = b.LineHeight
    && a.TextAlign = b.TextAlign
    && a.TextAlignLast = b.TextAlignLast
    && a.TextIndent = b.TextIndent
    && a.WhiteSpace = b.WhiteSpace
    && a.WordBreak = b.WordBreak
    && a.OverflowWrap = b.OverflowWrap
    && a.TextTransform = b.TextTransform
    && a.LetterSpacing = b.LetterSpacing
    && a.WordSpacing = b.WordSpacing
    && a.FlexDirection = b.FlexDirection
    && a.FlexWrap = b.FlexWrap
    && a.JustifyContent = b.JustifyContent
    && a.AlignItems = b.AlignItems
    && a.AlignContent = b.AlignContent
    && a.Gap = b.Gap
    && a.RowGap = b.RowGap
    && a.ColumnGap = b.ColumnGap
    && a.FlexGrow = b.FlexGrow
    && a.FlexShrink = b.FlexShrink
    && a.FlexBasis = b.FlexBasis
    && a.AlignSelf = b.AlignSelf
    && a.Order = b.Order
    && a.GridTemplateColumns = b.GridTemplateColumns
    && a.GridTemplateRows = b.GridTemplateRows
    && a.GridAutoFlow = b.GridAutoFlow
    && a.GridAutoRows = b.GridAutoRows
    && a.GridAutoColumns = b.GridAutoColumns
    && a.GridColumn = b.GridColumn
    && a.GridRow = b.GridRow
    && a.GridTemplateAreas = b.GridTemplateAreas
    && a.GridArea = b.GridArea
    && a.GridColumnLineNames = b.GridColumnLineNames
    && a.GridRowLineNames = b.GridRowLineNames
    && a.GridColumnStartName = b.GridColumnStartName
    && a.GridColumnEndName = b.GridColumnEndName
    && a.GridRowStartName = b.GridRowStartName
    && a.GridRowEndName = b.GridRowEndName
    && a.SubgridColumns = b.SubgridColumns
    && a.SubgridRows = b.SubgridRows
    && a.ColumnCount = b.ColumnCount
    && a.ColumnWidth = b.ColumnWidth
    && a.ContainerType = b.ContainerType
    && a.ContainerName = b.ContainerName
    && a.Position = b.Position
    && a.Top = b.Top
    && a.Right = b.Right
    && a.Bottom = b.Bottom
    && a.Left = b.Left
    && a.OverflowX = b.OverflowX
    && a.OverflowY = b.OverflowY
    && a.ScrollbarWidth = b.ScrollbarWidth
    && a.ScrollbarGutter = b.ScrollbarGutter
    && a.ScrollbarColor = b.ScrollbarColor
    && a.OverflowClipMargin = b.OverflowClipMargin
    && a.OverflowClipBox = b.OverflowClipBox
    && a.Float = b.Float
    && a.Clear = b.Clear
    && a.Content = b.Content
    && a.BorderCollapse = b.BorderCollapse
    && a.BorderSpacing = b.BorderSpacing
    && a.TableLayout = b.TableLayout
    && a.VerticalAlign = b.VerticalAlign
    && a.EmptyCells = b.EmptyCells
    && a.CaptionSide = b.CaptionSide
    && a.ListStyleType = b.ListStyleType
    && a.ListStylePosition = b.ListStylePosition
    && a.AspectRatio = b.AspectRatio

let isLayoutAffectingProperty (property: string) =
    let raw = property.Trim().ToLowerInvariant()
    let property =
        if raw.StartsWith("-webkit-") then raw.Substring(8)
        elif raw.StartsWith("-moz-") then raw.Substring(5)
        elif raw.StartsWith("-ms-") then raw.Substring(4)
        elif raw.StartsWith("-o-") then raw.Substring(3)
        else raw
    match property with
    | "opacity"
    | "background-color"
    | "color"
    | "transform"
    | "transform-origin"
    | "filter"
    | "backdrop-filter"
    | "border-radius"
    | "border-top-left-radius"
    | "border-top-right-radius"
    | "border-bottom-left-radius"
    | "border-bottom-right-radius"
    | "outline-width"
    | "outline-offset"
    | "outline-color"
    | "border-top-color"
    | "border-right-color"
    | "border-bottom-color"
    | "border-left-color"
    | "border-color" -> false
    | "all"
    | "width"
    | "height"
    | "margin"
    | "margin-top"
    | "margin-right"
    | "margin-bottom"
    | "margin-left"
    | "padding"
    | "padding-top"
    | "padding-right"
    | "padding-bottom"
    | "padding-left"
    | "font-size"
    | "top"
    | "right"
    | "bottom"
    | "left"
    | "max-width"
    | "max-height"
    | "min-width"
    | "min-height"
    | "letter-spacing"
    | "word-spacing"
    | "line-height"
    | "flex-grow"
    | "flex-shrink"
    | "gap"
    | "row-gap"
    | "column-gap"
    | "border-width"
    | "border-top-width"
    | "border-right-width"
    | "border-bottom-width"
    | "border-left-width" -> true
    | "" -> false
    | _ -> true

let private transitionRequiresLayout (transition: ActiveTransition) =
    transition.EndStyle.Transition
    |> Option.defaultValue []
    |> List.exists (fun t ->
        if t.Property.Trim().Equals("all", System.StringComparison.OrdinalIgnoreCase) then
            not (styleLayoutEquivalent transition.StartStyle transition.EndStyle)
        else
            isLayoutAffectingProperty t.Property)

let activeEffectsRequireLayout
    (activeTransitions: ResizeArray<ActiveTransition>)
    (activeAnimations: ResizeArray<ActiveAnimation>) =
    activeTransitions |> Seq.exists transitionRequiresLayout
    || activeAnimations |> Seq.exists (fun a -> a.RequiresLayout)

/// Back-compat: build overrides with no scroll context (scroll-driven animations
/// resolve at scroll position 0).
let buildStyleOverrides
    (activeAnimations: ResizeArray<ActiveAnimation>)
    (activeTransitions: ResizeArray<ActiveTransition>)
    (now: float) : Map<NodeId, Style> =
    buildStyleOverridesWithScroll activeAnimations activeTransitions now
        { ScrollY = 0.0; MaxScrollY = 0.0; ScrollX = 0.0; MaxScrollX = 0.0; ViewportH = 0.0 }

/// Tick animations: remove completed ones, return whether any are still active
let tickAnimations
    (activeTransitions: ResizeArray<ActiveTransition>)
    (activeAnimations: ResizeArray<ActiveAnimation>)
    (now: float)
    : bool * NodeId list * (NodeId * string) list =
    // Find completed transitions
    let completedTransitions =
        activeTransitions |> Seq.filter (fun t ->
            let maxDur =
                t.EndStyle.Transition |> Option.defaultValue []
                |> List.map (fun tr -> tr.Duration + tr.Delay)
                |> (fun ds -> if ds.IsEmpty then 0.0 else List.max ds)
            now - t.StartTime >= maxDur) |> Seq.toList
    let completedTransitionIds = completedTransitions |> List.map (fun t -> t.NodeId)
    activeTransitions.RemoveAll(fun t ->
        completedTransitions |> List.exists (fun c -> c.NodeId = t.NodeId && c.StartTime = t.StartTime)) |> ignore

    // Find completed animations (only finite, time-based ones can complete;
    // scroll/view-driven animations persist and re-resolve on every scroll).
    let isAnimComplete (a: ActiveAnimation) =
        match a.Timeline with
        | TimelineAuto | TimelineNone ->
            match a.IterationCount with
            | Some count ->
                let totalDur = a.Duration * count + a.Delay
                now - a.StartTime >= totalDur
            | None -> false
        | _ -> false
    let completedAnimations = activeAnimations |> Seq.filter isAnimComplete |> Seq.toList
    let completedAnimNames = completedAnimations |> List.map (fun a -> (a.NodeId, a.AnimationName))
    activeAnimations.RemoveAll(fun a ->
        completedAnimations |> List.exists (fun c -> c.NodeId = a.NodeId && c.AnimationName = a.AnimationName && c.StartTime = a.StartTime)) |> ignore

    let hasActive = activeTransitions.Count > 0 || activeAnimations.Count > 0
    (hasActive, completedTransitionIds, completedAnimNames)

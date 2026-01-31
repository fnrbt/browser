/// CSS Transition interpolation
module Browser.Transition

open Browser.Style
open Browser.DrawOp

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
    | TransformFunction.Rotate deg1, TransformFunction.Rotate deg2 ->
        TransformFunction.Rotate (interpolateFloat deg1 deg2 t)
    | TransformFunction.Scale (x1, y1), TransformFunction.Scale (x2, y2) ->
        TransformFunction.Scale (interpolateFloat x1 x2 t, interpolateFloat y1 y2 t)
    | TransformFunction.Skew (x1, y1), TransformFunction.Skew (x2, y2) ->
        TransformFunction.Skew (interpolateFloat x1 x2 t, interpolateFloat y1 y2 t)
    | _ -> if t < 0.5 then t1 else t2  // Snap for incompatible transforms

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
            // Fade in transforms from identity
            { style1 with Transform = Some t2s }  // Simplified: just snap
        | _ -> style1

    | "all" ->
        // Interpolate all animatable properties
        let s = style1
        let s = { s with Opacity = interpolateFloatOpt style1.Opacity style2.Opacity t }
        let s = { s with BackgroundColor = interpolateColorOpt style1.BackgroundColor style2.BackgroundColor t }
        let s = { s with Color = interpolateColor style1.Color style2.Color t }
        let s = { s with Width = interpolateFloatOpt style1.Width style2.Width t }
        let s = { s with Height = interpolateFloatOpt style1.Height style2.Height t }
        // Add transform interpolation for "all"
        match style1.Transform, style2.Transform with
        | Some t1s, Some t2s when t1s.Length = t2s.Length ->
            let interpolated = List.map2 (fun tf1 tf2 -> interpolateTransform tf1 tf2 t) t1s t2s
            { s with Transform = Some interpolated }
        | _ -> s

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

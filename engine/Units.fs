/// CSS unit system: conversion from relative to absolute units
module Browser.Units

open Browser.CssParser

/// Resolution context for computing absolute values
type Context = {
    /// Root font size (for rem)
    RootFontSize: float
    /// Parent font size (for em)
    FontSize: float
    /// Current element line height in px (for lh)
    LineHeight: float
    /// Root element line height in px (for rlh)
    RootLineHeight: float
    /// Viewport width (for vw, %)
    ViewportWidth: float
    /// Viewport height (for vh)
    ViewportHeight: float
    /// Parent width (for % in widths)
    ContainingWidth: float option
    /// Parent height (for % in heights)
    ContainingHeight: float option
    /// Definite padding-box axes of the absolute containing block during layout.
    PositionedContainingSize: (float option * float option) voption
    /// HTML document quirks mode: 0 = no-quirks, 1 = quirks, 2 = limited-quirks.
    QuirksMode: int
    /// Nearest query container inline/width axis in px (for cqw/cqi/cqmin/cqmax)
    QueryContainerWidth: float option
    /// Nearest query container block/height axis in px (for cqh/cqb/cqmin/cqmax)
    QueryContainerHeight: float option
    /// Width of "0" character as ratio of FontSize (for ch unit)
    /// Default 0.5 is typical for proportional fonts
    ChRatio: float
    /// X-height as ratio of FontSize (for ex unit)
    /// Default 0.5 is typical approximation
    ExRatio: float
    /// Cap-height as ratio of FontSize (for cap unit)
    /// Default 0.7 is a typical fallback when font metrics are unavailable
    CapRatio: float
    /// CJK ideograph advance as ratio of FontSize (for ic unit)
    /// Default 1.0 approximates a square ideograph
    IcRatio: float
}

module Context =
    let defaults = {
        RootFontSize = 16.0
        FontSize = 16.0
        LineHeight = 18.4
        RootLineHeight = 18.4
        ViewportWidth = 800.0
        ViewportHeight = 600.0
        ContainingWidth = None
        ContainingHeight = None
        PositionedContainingSize = ValueNone
        QuirksMode = 0
        QueryContainerWidth = None
        QueryContainerHeight = None
        ChRatio = 0.5   // Typical for proportional fonts
        ExRatio = 0.5   // X-height is typically ~0.5em
        CapRatio = 0.7  // Cap-height fallback
        IcRatio = 1.0   // Ideograph advance fallback
    }

    let withFontSize size (ctx: Context) = { ctx with FontSize = size }
    let withFontSizeAndLineHeight size lineHeight (ctx: Context) =
        { ctx with FontSize = size; LineHeight = lineHeight }
    let withContainingWidth w (ctx: Context) = { ctx with ContainingWidth = Some w }
    let withContainingHeight h (ctx: Context) = { ctx with ContainingHeight = Some h }
    let withQueryContainer width height (ctx: Context) =
        { ctx with QueryContainerWidth = width; QueryContainerHeight = height }

/// Convert length with unit to pixels. `percentageBase` overrides the default
/// width-based percentage basis for contexts such as height/top/bottom.
let lengthToPixelsWithPercentageBase (percentageBase: float option) (ctx: Context) (v: float) (unit: string) : float option =
    match unit with
    | "px" | "" -> Some v
    | "em" -> Some (v * ctx.FontSize)
    | "rem" -> Some (v * ctx.RootFontSize)
    | "ch" -> Some (v * ctx.FontSize * ctx.ChRatio)  // Width of "0" character
    | "ex" -> Some (v * ctx.FontSize * ctx.ExRatio)  // X-height of font
    | "cap" -> Some (v * ctx.FontSize * ctx.CapRatio)
    | "ic" -> Some (v * ctx.FontSize * ctx.IcRatio)
    | "lh" -> Some (v * ctx.LineHeight)
    | "rlh" -> Some (v * ctx.RootLineHeight)
    | "pt" -> Some (v * 1.333333)  // 1pt = 1.333px
    | "pc" -> Some (v * 16.0)  // 1pc = 12pt = 16px
    | "cm" -> Some (v * 37.795276)  // 1cm ≈ 37.8px
    | "mm" -> Some (v * 3.7795276)
    | "q" | "Q" -> Some (v * 0.9448819)  // 1Q = 1/40 cm
    | "in" -> Some (v * 96.0)  // 1in = 96px
    | "%" ->
        // Percentage depends on property context
        // Width-like properties use containing width; height-like callers pass
        // an explicit containing-height basis.
        match percentageBase with
        | Some w -> Some (v / 100.0 * w)
        | None -> None
    // Viewport-relative units. We have no dynamic UA chrome, so the small/large/dynamic
    // variants (svw/lvw/dvw …) all resolve to the same viewport size. Logical vi/vb assume
    // a horizontal-tb writing mode (the only one the engine supports), so vi=vw and vb=vh.
    | "vw" | "svw" | "lvw" | "dvw" | "vi" | "svi" | "lvi" | "dvi" ->
        Some (v / 100.0 * ctx.ViewportWidth)
    | "vh" | "svh" | "lvh" | "dvh" | "vb" | "svb" | "lvb" | "dvb" ->
        Some (v / 100.0 * ctx.ViewportHeight)
    | "vmin" | "svmin" | "lvmin" | "dvmin" ->
        Some (v / 100.0 * min ctx.ViewportWidth ctx.ViewportHeight)
    | "vmax" | "svmax" | "lvmax" | "dvmax" ->
        Some (v / 100.0 * max ctx.ViewportWidth ctx.ViewportHeight)
    // Container query length units. In horizontal-tb, inline=width and block=height.
    // If no eligible query container exists on an axis, CSS Conditional 5 falls back
    // to the small viewport size for that axis; this engine has no viewport chrome
    // distinction, so sv* equals the current viewport dimensions.
    | "cqw" | "cqi" ->
        Some (v / 100.0 * (ctx.QueryContainerWidth |> Option.defaultValue ctx.ViewportWidth))
    | "cqh" | "cqb" ->
        Some (v / 100.0 * (ctx.QueryContainerHeight |> Option.defaultValue ctx.ViewportHeight))
    | "cqmin" ->
        let inlineSize = ctx.QueryContainerWidth |> Option.defaultValue ctx.ViewportWidth
        let blockSize = ctx.QueryContainerHeight |> Option.defaultValue ctx.ViewportHeight
        Some (v / 100.0 * min inlineSize blockSize)
    | "cqmax" ->
        let inlineSize = ctx.QueryContainerWidth |> Option.defaultValue ctx.ViewportWidth
        let blockSize = ctx.QueryContainerHeight |> Option.defaultValue ctx.ViewportHeight
        Some (v / 100.0 * max inlineSize blockSize)
    | _ -> None  // Unknown unit

/// Convert length with unit to pixels
let lengthToPixels (ctx: Context) (v: float) (unit: string) : float option =
    lengthToPixelsWithPercentageBase ctx.ContainingWidth ctx v unit

/// Normalize the length leaves of percentage-dependent math while the element's
/// font, viewport and query-container units are known. Keep percentages for layout.
let deferCalcPercentage (ctx: Context) (expr: CalcExpr) =
    let mutable hasPercentage = false
    let rec normalize expr =
        match expr with
        | CalcLength (_, "%") ->
            hasPercentage <- true
            expr
        | CalcLength (_, "px") | CalcNum _ -> expr
        | CalcLength (n, unit) ->
            match lengthToPixelsWithPercentageBase None ctx n unit with
            | Some px -> CalcLength (px, "px")
            | None -> expr
        | CalcAdd (l, r) -> CalcAdd (normalize l, normalize r)
        | CalcSub (l, r) -> CalcSub (normalize l, normalize r)
        | CalcMul (l, r) -> CalcMul (normalize l, normalize r)
        | CalcDiv (l, r) -> CalcDiv (normalize l, normalize r)
        | CalcMin args -> CalcMin (List.map normalize args)
        | CalcMax args -> CalcMax (List.map normalize args)
        | CalcClamp (l, v, r) -> CalcClamp (normalize l, normalize v, normalize r)
        | CalcUnary (f, v) -> CalcUnary (f, normalize v)
        | CalcBinary (f, l, r) -> CalcBinary (f, normalize l, normalize r)
        | CalcVariadic (f, args) -> CalcVariadic (f, List.map normalize args)
        | CalcRound (s, v, step) -> CalcRound (s, normalize v, Option.map normalize step)
    let normalized = normalize expr
    if hasPercentage then Some normalized else None

/// Evaluate a calc() expression to a (value, isDimension) pair, enforcing CSS Values §10
/// calc type rules. `isDimension` is true for lengths/percentages (a "length-percentage")
/// and false for plain `<number>`s. Operations that are not type-valid return None so the
/// whole calc (and the declaration using it) is treated as invalid rather than producing a
/// nonsense number: `+`/`-` require matching types; `*` requires at least one number
/// (length·length is invalid); `/` requires the divisor to be a number.
let private roundMultiple strategy value step =
    if step = 0.0 then
        System.Double.NaN
    else
        let step = abs step
        let quotient = value / step
        let lower = floor quotient * step
        let upper = ceil quotient * step
        match strategy with
        | RoundNearest ->
            let lowerDistance = abs (value - lower)
            let upperDistance = abs (upper - value)
            if lowerDistance < upperDistance then lower else upper
        | RoundUp -> upper
        | RoundDown -> lower
        | RoundToZero -> if value >= 0.0 then lower else upper

type CalcValueKind =
    | CalcNumberValue
    | CalcLengthPercentageValue
    | CalcAngleValue

let private angleToDegrees (v: float) (unit: string) =
    match unit.ToLowerInvariant() with
    | "deg" -> Some v
    | "grad" -> Some (v * 0.9)
    | "rad" -> Some (v * 180.0 / System.Math.PI)
    | "turn" -> Some (v * 360.0)
    | _ -> None

let private angleDegreesToRadians degrees =
    degrees * System.Math.PI / 180.0

let private isNumber kind = kind = CalcNumberValue
let private isLength kind = kind = CalcLengthPercentageValue
let private isAngle kind = kind = CalcAngleValue

let private sameKindValues (values: (float * CalcValueKind) list) =
    match values with
    | (_, k0) :: _ when values |> List.forall (fun (_, k) -> k = k0) -> Some k0
    | _ -> None

let rec evalCalcTypedWithPercentageBase (percentageBase: float option) (ctx: Context) (expr: CalcExpr) : (float * CalcValueKind) option =
    match expr with
    | CalcNum n -> Some (n, CalcNumberValue)
    | CalcLength (v, unit) ->
        match lengthToPixelsWithPercentageBase percentageBase ctx v unit with
        | Some px -> Some (px, CalcLengthPercentageValue)
        | None ->
            match angleToDegrees v unit with
            | Some degrees -> Some (degrees, CalcAngleValue)
            | None -> None
    | CalcAdd (left, right) ->
        match evalCalcTypedWithPercentageBase percentageBase ctx left, evalCalcTypedWithPercentageBase percentageBase ctx right with
        | Some (l, lk), Some (r, rk) when lk = rk -> Some (l + r, lk)
        | _ -> None
    | CalcSub (left, right) ->
        match evalCalcTypedWithPercentageBase percentageBase ctx left, evalCalcTypedWithPercentageBase percentageBase ctx right with
        | Some (l, lk), Some (r, rk) when lk = rk -> Some (l - r, lk)
        | _ -> None
    | CalcMul (left, right) ->
        match evalCalcTypedWithPercentageBase percentageBase ctx left, evalCalcTypedWithPercentageBase percentageBase ctx right with
        | Some (l, CalcNumberValue), Some (r, rk) -> Some (l * r, rk)   // number * x
        | Some (l, lk), Some (r, CalcNumberValue) -> Some (l * r, lk)   // x * number
        | _ -> None                                           // dimension * dimension invalid
    | CalcDiv (left, right) ->
        match evalCalcTypedWithPercentageBase percentageBase ctx left, evalCalcTypedWithPercentageBase percentageBase ctx right with
        | Some (l, lk), Some (r, CalcNumberValue) when r <> 0.0 -> Some (l / r, lk)  // x / number
        | _ -> None                                           // / dimension (or /0) invalid
    | CalcMin args ->
        let values = args |> List.choose (evalCalcTypedWithPercentageBase percentageBase ctx)
        match values with
        | (_, k0) :: _ when values.Length = args.Length && values |> List.forall (fun (_, k) -> k = k0) ->
            Some (values |> List.map fst |> List.min, k0)
        | _ -> None
    | CalcMax args ->
        let values = args |> List.choose (evalCalcTypedWithPercentageBase percentageBase ctx)
        match values with
        | (_, k0) :: _ when values.Length = args.Length && values |> List.forall (fun (_, k) -> k = k0) ->
            Some (values |> List.map fst |> List.max, k0)
        | _ -> None
    | CalcClamp (minExpr, valExpr, maxExpr) ->
        match evalCalcTypedWithPercentageBase percentageBase ctx minExpr, evalCalcTypedWithPercentageBase percentageBase ctx valExpr, evalCalcTypedWithPercentageBase percentageBase ctx maxExpr with
        | Some (minVal, kmin), Some (value, kval), Some (maxVal, kmax) when kmin = kval && kval = kmax ->
            // clamp(min, val, max) = max(min, min(val, max))
            Some (max minVal (min value maxVal), kval)
        | _ -> None
    | CalcUnary (func, arg) ->
        match evalCalcTypedWithPercentageBase percentageBase ctx arg with
        | Some (value, kind) ->
            match func with
            | CalcAbs -> Some (abs value, kind)
            | CalcSign ->
                if System.Double.IsNaN value then Some (System.Double.NaN, CalcNumberValue)
                elif value > 0.0 then Some (1.0, CalcNumberValue)
                elif value < 0.0 then Some (-1.0, CalcNumberValue)
                else Some (0.0, CalcNumberValue)
            | CalcSin when isNumber kind -> Some (sin value, CalcNumberValue)
            | CalcSin when isAngle kind -> Some (sin (angleDegreesToRadians value), CalcNumberValue)
            | CalcCos when isNumber kind -> Some (cos value, CalcNumberValue)
            | CalcCos when isAngle kind -> Some (cos (angleDegreesToRadians value), CalcNumberValue)
            | CalcTan when isNumber kind -> Some (tan value, CalcNumberValue)
            | CalcTan when isAngle kind -> Some (tan (angleDegreesToRadians value), CalcNumberValue)
            | CalcAsin when isNumber kind && value >= -1.0 && value <= 1.0 -> Some (asin value * 180.0 / System.Math.PI, CalcAngleValue)
            | CalcAcos when isNumber kind && value >= -1.0 && value <= 1.0 -> Some (acos value * 180.0 / System.Math.PI, CalcAngleValue)
            | CalcAtan when isNumber kind -> Some (atan value * 180.0 / System.Math.PI, CalcAngleValue)
            | CalcSqrt when isNumber kind -> Some (sqrt value, CalcNumberValue)
            | CalcExp when isNumber kind -> Some (exp value, CalcNumberValue)
            | CalcLog when isNumber kind -> Some (log value, CalcNumberValue)
            | _ -> None
        | None -> None
    | CalcBinary (func, left, right) ->
        match evalCalcTypedWithPercentageBase percentageBase ctx left, evalCalcTypedWithPercentageBase percentageBase ctx right with
        | Some (l, CalcNumberValue), Some (r, CalcNumberValue) ->
            match func with
            | CalcPow -> Some (l ** r, CalcNumberValue)
            | CalcLogBase when r > 0.0 && r <> 1.0 -> Some (log l / log r, CalcNumberValue)
            | CalcMod when r <> 0.0 -> Some (l - floor (l / r) * r, CalcNumberValue)
            | CalcRem when r <> 0.0 -> Some (l - truncate (l / r) * r, CalcNumberValue)
            | CalcAtan2 -> Some (atan2 l r * 180.0 / System.Math.PI, CalcAngleValue)
            | _ -> None
        | Some (l, lk), Some (r, rk) when lk = rk && func = CalcMod && r <> 0.0 ->
            Some (l - floor (l / r) * r, lk)
        | Some (l, lk), Some (r, rk) when lk = rk && func = CalcRem && r <> 0.0 ->
            Some (l - truncate (l / r) * r, lk)
        | Some (l, lk), Some (r, rk) when lk = rk && (isLength lk || isAngle lk) && func = CalcAtan2 ->
            Some (atan2 l r * 180.0 / System.Math.PI, CalcAngleValue)
        | _ -> None
    | CalcVariadic (func, args) ->
        let values = args |> List.choose (evalCalcTypedWithPercentageBase percentageBase ctx)
        match func, values with
        | CalcHypot, _ when values.Length = args.Length ->
            match sameKindValues values with
            | Some kind when kind = CalcNumberValue || kind = CalcLengthPercentageValue ->
                let sumSquares = values |> List.sumBy (fun (v, _) -> v * v)
                Some (sqrt sumSquares, kind)
            | None -> None
            | _ -> None
        | _ -> None
    | CalcRound (strategy, valueExpr, stepExpr) ->
        match evalCalcTypedWithPercentageBase percentageBase ctx valueExpr, stepExpr with
        | Some (value, CalcNumberValue), None ->
            Some (roundMultiple strategy value 1.0, CalcNumberValue)
        | Some (value, valueKind), Some step ->
            match evalCalcTypedWithPercentageBase percentageBase ctx step with
            | Some (stepValue, stepKind) when valueKind = stepKind ->
                Some (roundMultiple strategy value stepValue, valueKind)
            | _ -> None
        | _ -> None

let evalCalcTyped (ctx: Context) (expr: CalcExpr) : (float * CalcValueKind) option =
    evalCalcTypedWithPercentageBase ctx.ContainingWidth ctx expr

/// Evaluate a calc() expression AST to pixels (discarding the type tag).
let evalCalc (ctx: Context) (expr: CalcExpr) : float option =
    evalCalcTyped ctx expr
    |> Option.bind (fun (value, kind) ->
        if kind = CalcAngleValue then None else Some value)

let evalCalcWithPercentageBase (percentageBase: float option) (ctx: Context) (expr: CalcExpr) : float option =
    evalCalcTypedWithPercentageBase percentageBase ctx expr
    |> Option.bind (fun (value, kind) ->
        if kind = CalcAngleValue then None else Some value)

/// Convert length value to pixels
let toPixelsWithPercentageBase (percentageBase: float option) (ctx: Context) (value: Value) : float option =
    match value with
    | Length (v, unit) -> lengthToPixelsWithPercentageBase percentageBase ctx v unit
    | Calc expr -> evalCalcWithPercentageBase percentageBase ctx expr
    | _ -> None

/// Convert length value to pixels
let toPixels (ctx: Context) (value: Value) : float option =
    toPixelsWithPercentageBase ctx.ContainingWidth ctx value

/// Resolve value with context (handles calc, units)
let resolveWithPercentageBase (percentageBase: float option) (ctx: Context) (value: Value) : float option =
    match value with
    | Keyword "auto" -> None
    | _ -> toPixelsWithPercentageBase percentageBase ctx value

/// Resolve value with context (handles calc, units)
let resolve (ctx: Context) (value: Value) : float option =
    resolveWithPercentageBase ctx.ContainingWidth ctx value

/// Helper: resolve with default
let resolveOr (ctx: Context) (value: Value) (defaultVal: float) : float =
    resolve ctx value |> Option.defaultValue defaultVal

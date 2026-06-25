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

/// Convert length with unit to pixels
let lengthToPixels (ctx: Context) (v: float) (unit: string) : float option =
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
        // For now, assume containing width (caller can adjust)
        match ctx.ContainingWidth with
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
    | _ -> None  // Unknown unit

/// Evaluate a calc() expression to a (value, isDimension) pair, enforcing CSS Values §10
/// calc type rules. `isDimension` is true for lengths/percentages (a "length-percentage")
/// and false for plain `<number>`s. Operations that are not type-valid return None so the
/// whole calc (and the declaration using it) is treated as invalid rather than producing a
/// nonsense number: `+`/`-` require matching types; `*` requires at least one number
/// (length·length is invalid); `/` requires the divisor to be a number.
let rec evalCalcTyped (ctx: Context) (expr: CalcExpr) : (float * bool) option =
    match expr with
    | CalcNum n -> Some (n, false)
    | CalcLength (v, unit) ->
        match lengthToPixels ctx v unit with
        | Some px -> Some (px, true)
        | None -> None
    | CalcAdd (left, right) ->
        match evalCalcTyped ctx left, evalCalcTyped ctx right with
        | Some (l, ld), Some (r, rd) when ld = rd -> Some (l + r, ld)
        | _ -> None
    | CalcSub (left, right) ->
        match evalCalcTyped ctx left, evalCalcTyped ctx right with
        | Some (l, ld), Some (r, rd) when ld = rd -> Some (l - r, ld)
        | _ -> None
    | CalcMul (left, right) ->
        match evalCalcTyped ctx left, evalCalcTyped ctx right with
        | Some (l, false), Some (r, rd) -> Some (l * r, rd)   // number * x
        | Some (l, ld), Some (r, false) -> Some (l * r, ld)   // x * number
        | _ -> None                                           // dimension * dimension invalid
    | CalcDiv (left, right) ->
        match evalCalcTyped ctx left, evalCalcTyped ctx right with
        | Some (l, ld), Some (r, false) when r <> 0.0 -> Some (l / r, ld)  // x / number
        | _ -> None                                           // / dimension (or /0) invalid
    | CalcMin args ->
        let values = args |> List.choose (evalCalcTyped ctx)
        match values with
        | (_, d0) :: _ when values.Length = args.Length && values |> List.forall (fun (_, d) -> d = d0) ->
            Some (values |> List.map fst |> List.min, d0)
        | _ -> None
    | CalcMax args ->
        let values = args |> List.choose (evalCalcTyped ctx)
        match values with
        | (_, d0) :: _ when values.Length = args.Length && values |> List.forall (fun (_, d) -> d = d0) ->
            Some (values |> List.map fst |> List.max, d0)
        | _ -> None
    | CalcClamp (minExpr, valExpr, maxExpr) ->
        match evalCalcTyped ctx minExpr, evalCalcTyped ctx valExpr, evalCalcTyped ctx maxExpr with
        | Some (minVal, dmin), Some (value, dval), Some (maxVal, dmax) when dmin = dval && dval = dmax ->
            // clamp(min, val, max) = max(min, min(val, max))
            Some (max minVal (min value maxVal), dval)
        | _ -> None

/// Evaluate a calc() expression AST to pixels (discarding the type tag).
let evalCalc (ctx: Context) (expr: CalcExpr) : float option =
    evalCalcTyped ctx expr |> Option.map fst

/// Convert length value to pixels
let toPixels (ctx: Context) (value: Value) : float option =
    match value with
    | Length (v, unit) -> lengthToPixels ctx v unit
    | Calc expr -> evalCalc ctx expr
    | _ -> None

/// Resolve value with context (handles calc, units)
let resolve (ctx: Context) (value: Value) : float option =
    match value with
    | Keyword "auto" -> None
    | _ -> toPixels ctx value

/// Helper: resolve with default
let resolveOr (ctx: Context) (value: Value) (defaultVal: float) : float =
    resolve ctx value |> Option.defaultValue defaultVal

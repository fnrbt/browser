/// CSS unit system: conversion from relative to absolute units
module Browser.Units

open Browser.CssParser

/// Resolution context for computing absolute values
type Context = {
    /// Root font size (for rem)
    RootFontSize: float
    /// Parent font size (for em)
    FontSize: float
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
}

module Context =
    let defaults = {
        RootFontSize = 16.0
        FontSize = 16.0
        ViewportWidth = 800.0
        ViewportHeight = 600.0
        ContainingWidth = None
        ContainingHeight = None
        ChRatio = 0.5   // Typical for proportional fonts
        ExRatio = 0.5   // X-height is typically ~0.5em
    }

    let withFontSize size (ctx: Context) = { ctx with FontSize = size }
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

/// Evaluate a calc() expression AST to pixels
let rec evalCalc (ctx: Context) (expr: CalcExpr) : float option =
    match expr with
    | CalcNum n -> Some n
    | CalcLength (v, unit) -> lengthToPixels ctx v unit
    | CalcAdd (left, right) ->
        match evalCalc ctx left, evalCalc ctx right with
        | Some l, Some r -> Some (l + r)
        | _ -> None
    | CalcSub (left, right) ->
        match evalCalc ctx left, evalCalc ctx right with
        | Some l, Some r -> Some (l - r)
        | _ -> None
    | CalcMul (left, right) ->
        match evalCalc ctx left, evalCalc ctx right with
        | Some l, Some r -> Some (l * r)
        | _ -> None
    | CalcDiv (left, right) ->
        match evalCalc ctx left, evalCalc ctx right with
        | Some l, Some r when r <> 0.0 -> Some (l / r)
        | _ -> None
    | CalcMin args ->
        let values = args |> List.choose (evalCalc ctx)
        if values.Length = args.Length && values.Length > 0 then
            Some (List.min values)
        else None
    | CalcMax args ->
        let values = args |> List.choose (evalCalc ctx)
        if values.Length = args.Length && values.Length > 0 then
            Some (List.max values)
        else None
    | CalcClamp (minExpr, valExpr, maxExpr) ->
        match evalCalc ctx minExpr, evalCalc ctx valExpr, evalCalc ctx maxExpr with
        | Some minVal, Some value, Some maxVal ->
            // clamp(min, val, max) = max(min, min(val, max))
            Some (max minVal (min value maxVal))
        | _ -> None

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

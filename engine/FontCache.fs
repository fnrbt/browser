/// Font loading, caching, and measurement using RedBat.Shaping
module Browser.FontCache

/// Scaled font metrics in pixel units
type ScaledMetrics = {
    Ascender: float
    Descender: float
    LineGap: float
    UnitsPerEm: float
}

/// Per-glyph position for caret/selection
type GlyphPosition = {
    XOffset: float
    Advance: float
    Cluster: int
}

#if !FABLE_COMPILER

open SkiaSharp
open RedBat.Shaping.Api

/// Cache key for parsed fonts
type private FontKey = {
    Family: string
    Weight: int
    Italic: bool
}

/// Cached font entry with parsed shaping data
type CachedFont = {
    Parsed: ParsedFont
    Metrics: FontMetrics
}

// Module-level mutable cache (single-threaded engine)
let mutable private fontCache: Map<FontKey, CachedFont> = Map.empty

/// Resolve a font family name + style to a SkiaSharp typeface
let private resolveTypeface (family: string) (weight: int) (italic: bool) : SKTypeface option =
    let slant = if italic then SKFontStyleSlant.Italic else SKFontStyleSlant.Upright
    let width = SKFontStyleWidth.Normal |> int
    let skStyle = new SKFontStyle(weight, width, slant)
    let tf = SKTypeface.FromFamilyName(family, skStyle)
    if tf <> null then Some tf else None

/// Get font bytes from a SkiaSharp typeface
let private getFontBytes (typeface: SKTypeface) : byte[] option =
    try
        use stream = typeface.OpenStream()
        if stream <> null && stream.Length > 0 then
            let bytes = Array.zeroCreate (int stream.Length)
            stream.Read(bytes, bytes.Length) |> ignore
            Some bytes
        else None
    with _ -> None

/// Load and parse a font, caching by key
let loadFont (family: string) (weight: int) (italic: bool) : CachedFont option =
    let key = { Family = family; Weight = weight; Italic = italic }
    match fontCache.TryFind key with
    | Some cached -> Some cached
    | None ->
        match resolveTypeface family weight italic with
        | Some tf ->
            match getFontBytes tf with
            | Some bytes ->
                try
                    let parsed = parseFont bytes
                    let metrics = getMetrics parsed
                    let cached = { Parsed = parsed; Metrics = metrics }
                    fontCache <- fontCache |> Map.add key cached
                    tf.Dispose()
                    Some cached
                with _ ->
                    tf.Dispose()
                    None
            | None ->
                tf.Dispose()
                None
        | None -> None

/// Try to load a font from a fallback chain
let loadFontFromChain (families: string list) (weight: int) (italic: bool) : CachedFont option =
    families |> List.tryPick (fun family -> loadFont family weight italic)

/// Get scaled metrics for a font at a given pixel size
let getScaledMetrics (font: CachedFont) (fontSize: float) : ScaledMetrics =
    let scale = fontSize / float font.Metrics.UnitsPerEm
    {
        Ascender = float font.Metrics.Ascender * scale
        Descender = float font.Metrics.Descender * scale  // negative
        LineGap = 0.0  // hhea lineGap is typically 0 for most fonts
        UnitsPerEm = float font.Metrics.UnitsPerEm
    }

/// Measure total text width in pixels using shaping
let private measureTextShaped (font: CachedFont) (fontSize: float) (text: string) : float =
    if text.Length = 0 then 0.0
    else
        let run = shape font.Parsed ShaperConfig.defaults text
        let scale = fontSize / float font.Metrics.UnitsPerEm
        float run.TotalXAdvance * scale

/// Measure per-glyph positions (for caret/selection hit testing)
let private measureGlyphsShaped (font: CachedFont) (fontSize: float) (text: string) : GlyphPosition[] =
    if text.Length = 0 then [||]
    else
        let run = shape font.Parsed ShaperConfig.defaults text
        let scale = fontSize / float font.Metrics.UnitsPerEm
        let mutable x = 0.0
        run.Glyphs |> Array.map (fun g ->
            let advance = float g.XAdvance * scale
            let pos = { XOffset = x; Advance = advance; Cluster = g.Cluster }
            x <- x + advance
            pos)

/// Helper: resolve Style to weight int
let styleWeight (weight: Browser.Style.FontWeight) : int =
    match weight with
    | Browser.Style.Normal -> 400
    | Browser.Style.Bold -> 700
    | Browser.Style.Weight w -> w

/// Helper: resolve Style to italic bool
let styleItalic (fontStyle: Browser.Style.FontStyle) : bool =
    match fontStyle with
    | Browser.Style.Italic | Browser.Style.Oblique -> true
    | Browser.Style.NormalStyle -> false

/// Measure text width from a Style record (uses shaping with fallback)
let measureTextForStyle (style: Browser.Style.Style) (text: string) : float =
    match loadFontFromChain style.FontFamily (styleWeight style.FontWeight) (styleItalic style.FontStyle) with
    | Some font -> measureTextShaped font style.FontSize text
    | None -> float text.Length * style.FontSize * 0.6

/// Get scaled metrics from a Style record (uses shaping with fallback)
let metricsForStyle (style: Browser.Style.Style) : ScaledMetrics =
    match loadFontFromChain style.FontFamily (styleWeight style.FontWeight) (styleItalic style.FontStyle) with
    | Some font -> getScaledMetrics font style.FontSize
    | None ->
        { Ascender = style.FontSize * 0.8; Descender = style.FontSize * -0.2; LineGap = 0.0; UnitsPerEm = 1000.0 }

/// Measure glyph positions from a Style record (uses shaping with fallback)
let glyphsForStyle (style: Browser.Style.Style) (text: string) : GlyphPosition[] =
    match loadFontFromChain style.FontFamily (styleWeight style.FontWeight) (styleItalic style.FontStyle) with
    | Some font -> measureGlyphsShaped font style.FontSize text
    | None ->
        let charWidth = style.FontSize * 0.6
        text.ToCharArray()
        |> Array.mapi (fun i _ ->
            { XOffset = float i * charWidth; Advance = charWidth; Cluster = i })

/// Shaped glyph run with absolute positions for rendering
type ShapedGlyphRun = {
    GlyphIds: uint16[]
    Positions: (float * float)[]  // absolute (x, y) for each glyph
    TotalAdvance: float
    UsedFontFamily: string  // The font family actually used for shaping (for rendering consistency)
}

/// Shape text for rendering: returns glyph IDs + absolute pixel positions
/// Also tracks which font was actually used (may differ from requested due to fallback)
let shapeForRendering (families: string list) (size: float) (weight: int) (italic: bool) (text: string) (x: float) (y: float) : ShapedGlyphRun option =
    // Try to find and load a font from the family chain
    let rec tryLoadFont (fams: string list) : (CachedFont * string) option =
        match fams with
        | [] -> None
        | family :: rest ->
            match loadFont family weight italic with
            | Some font -> Some (font, family)
            | None -> tryLoadFont rest

    match tryLoadFont families with
    | None -> None
    | Some (font, usedFamily) ->
        let run = shape font.Parsed ShaperConfig.defaults text
        let scale = size / float font.Metrics.UnitsPerEm
        let glyphIds = run.Glyphs |> Array.map (fun g -> uint16 g.GlyphId)
        let mutable curX = x
        let positions =
            run.Glyphs |> Array.map (fun g ->
                let px = curX + float g.XOffset * scale
                let py = y - float g.YOffset * scale  // Y is inverted in screen coords
                curX <- curX + float g.XAdvance * scale
                (px, py))
        Some {
            GlyphIds = glyphIds
            Positions = positions
            TotalAdvance = curX - x
            UsedFontFamily = usedFamily
        }

/// Clear the font cache
let clearCache () =
    fontCache <- Map.empty

#else

// Fable fallback: use heuristic measurements (no shaping available)

/// Measure text width from a Style record (heuristic fallback)
let measureTextForStyle (style: Browser.Style.Style) (text: string) : float =
    float text.Length * style.FontSize * 0.6

/// Get scaled metrics from a Style record (heuristic fallback)
let metricsForStyle (style: Browser.Style.Style) : ScaledMetrics =
    { Ascender = style.FontSize * 0.8; Descender = style.FontSize * -0.2; LineGap = 0.0; UnitsPerEm = 1000.0 }

/// Measure glyph positions from a Style record (heuristic fallback)
let glyphsForStyle (style: Browser.Style.Style) (text: string) : GlyphPosition[] =
    let charWidth = style.FontSize * 0.6
    text.ToCharArray()
    |> Array.mapi (fun i _ ->
        { XOffset = float i * charWidth; Advance = charWidth; Cluster = i })

/// Clear the font cache (no-op for Fable)
let clearCache () = ()

#endif

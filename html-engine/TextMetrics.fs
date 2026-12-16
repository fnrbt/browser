/// Text metrics used by layout and paint.
///
/// Layout and paint measure through this module. With fonts (Browser.Fonts: a store with the
/// host's font bytes is installed) it measures with the faces paint draws with; with none (the
/// oracle, benches, the FCS harness) it uses the built-in estimate below, which is deterministic
/// and resource-free and not a stand-in for real metrics on a page. A measurer installed with
/// `installMeasurer` (tests) takes precedence over both for widths and metrics.
module Browser.TextMetrics

/// Scaled font metrics in pixel units.
type ScaledMetrics = {
    Ascender: float
    Descender: float
    LineGap: float
    UnitsPerEm: float
}

/// Per-glyph position for caret/selection.
type GlyphPosition = {
    XOffset: float
    Advance: float
    Cluster: int
}

/// A replacement source of widths and metrics (tests).
type TextMeasurer = {
    MeasureWidth: Browser.Style.Style -> string -> float
    Metrics: Browser.Style.Style -> ScaledMetrics
}

let mutable private installedMeasurer : TextMeasurer option = None

// An injected measurer may read any style property, not just font metrics.
let hasCustomMeasurer () = installedMeasurer.IsSome

/// Measure with `measurer` from now on (process-wide).
let installMeasurer (measurer: TextMeasurer) =
    installedMeasurer <- Some measurer

/// Back to the built-in estimate.
let clearMeasurer () =
    installedMeasurer <- None

let private charAdvanceEm (c: char) =
    if System.Char.IsWhiteSpace c then 0.25
    elif c = 'i' || c = 'l' || c = 'I' || c = '!' || c = '.' || c = ',' || c = ':' || c = ';' then 0.32
    elif c = 'm' || c = 'w' || c = 'M' || c = 'W' || c = '@' then 0.82
    elif int c >= 0x2E80 then 1.0
    elif System.Char.IsUpper c then 0.64
    elif System.Char.IsDigit c then 0.56
    else 0.54

let private estimateWidth (style: Browser.Style.Style) (text: string) =
    if System.String.IsNullOrEmpty text then
        0.0
    else
        let mutable total = 0.0
        let mutable i = 0
        while i < text.Length do
            total <- total + charAdvanceEm text.[i]
            i <- i + 1
        total * style.FontSize

let measureTextForStyle (style: Browser.Style.Style) (text: string) =
    match installedMeasurer with
    | Some measurer -> measurer.MeasureWidth style text
    | None ->
        if Browser.Fonts.available () then Browser.Fonts.measureTextForStyle style text
        else estimateWidth style text

let metricsForStyle (style: Browser.Style.Style) =
    match installedMeasurer with
    | Some measurer -> measurer.Metrics style
    | None ->
        if Browser.Fonts.available () then
            let ascender, descender = Browser.Fonts.metricsForStyle style
            { Ascender = ascender; Descender = descender; LineGap = 0.0; UnitsPerEm = 1000.0 }
        else
            {
                Ascender = style.FontSize * 0.8
                Descender = style.FontSize * -0.2
                LineGap = 0.0
                UnitsPerEm = 1000.0
            }

let private estimateGlyphs (style: Browser.Style.Style) (text: string) =
    let glyphs = Array.zeroCreate<GlyphPosition> text.Length
    let mutable x = 0.0
    let mutable i = 0
    while i < text.Length do
        let c = text.[i]
        let advance = charAdvanceEm c * style.FontSize
        glyphs.[i] <- { XOffset = x; Advance = advance; Cluster = i }
        x <- x + advance
        i <- i + 1
    glyphs

/// Per-glyph positions for caret and selection.
let glyphsForStyle (style: Browser.Style.Style) (text: string) : GlyphPosition[] =
    if Browser.Fonts.available () then
        Browser.Fonts.glyphsForStyle style text
        |> Array.map (fun (offset, advance, cluster) -> { XOffset = offset; Advance = advance; Cluster = cluster })
    else estimateGlyphs style text

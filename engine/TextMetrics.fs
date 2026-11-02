/// Text metrics used by layout code.
///
/// Layout measures through this module and never through Browser.FontCache, so the
/// compiled (FCS) slice has no path to file I/O, fc-match, or the shaper. What it
/// measures with is installed: the host that paints with real fonts MUST install a
/// measurer backed by those same fonts (`FontCache.installLayoutMeasurer`), or every
/// text box is laid out at one width and drawn at another. The built-in estimate
/// below is deterministic and resource-free; it exists for slices with no fonts
/// (benches, the FCS harness) and is not a stand-in for real metrics on a page.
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

/// The source of real text measurements. Plain closures: the VM build can back this
/// with its own shaper without layout changing.
type TextMeasurer = {
    MeasureWidth: Browser.Style.Style -> string -> float
    Metrics: Browser.Style.Style -> ScaledMetrics
}

let mutable private installedMeasurer : TextMeasurer option = None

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
    | None -> estimateWidth style text

let metricsForStyle (style: Browser.Style.Style) =
    match installedMeasurer with
    | Some measurer -> measurer.Metrics style
    | None ->
        {
            Ascender = style.FontSize * 0.8
            Descender = style.FontSize * -0.2
            LineGap = 0.0
            UnitsPerEm = 1000.0
        }

let glyphsForStyle (style: Browser.Style.Style) (text: string) =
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

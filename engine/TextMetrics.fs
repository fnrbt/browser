/// Text metrics used by layout code.
///
/// The default implementation is deterministic and resource-free so layout can
/// run in managed/JIT slices without filesystem, process, or font-cache access.
/// Host rendering code can still shape text later when painting.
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

let private charAdvanceEm (c: char) =
    if System.Char.IsWhiteSpace c then 0.25
    elif c = 'i' || c = 'l' || c = 'I' || c = '!' || c = '.' || c = ',' || c = ':' || c = ';' then 0.32
    elif c = 'm' || c = 'w' || c = 'M' || c = 'W' || c = '@' then 0.82
    elif int c >= 0x2E80 then 1.0
    elif System.Char.IsUpper c then 0.64
    elif System.Char.IsDigit c then 0.56
    else 0.54

let measureTextForStyle (style: Browser.Style.Style) (text: string) =
    if System.String.IsNullOrEmpty text then
        0.0
    else
        let mutable total = 0.0
        let mutable i = 0
        while i < text.Length do
            total <- total + charAdvanceEm text.[i]
            i <- i + 1
        total * style.FontSize

let metricsForStyle (style: Browser.Style.Style) =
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

module Browser.FontCache

type ScaledMetrics = {
    Ascender: float
    Descender: float
    LineGap: float
    UnitsPerEm: float
}

type ShapedGlyphRun = {
    GlyphIds: uint16[]
    Positions: (float * float)[]
    TotalAdvance: float
    UsedFontFamily: string
    SyntheticBold: bool
}

let styleWeight (weight: Browser.Style.FontWeight) : int =
    match weight with
    | Browser.Style.Normal -> 400
    | Browser.Style.Bold -> 700
    | Browser.Style.Weight w -> w

let styleItalic (fontStyle: Browser.Style.FontStyle) : bool =
    match fontStyle with
    | Browser.Style.Italic | Browser.Style.Oblique -> true
    | Browser.Style.NormalStyle -> false

let measureTextForStyle (style: Browser.Style.Style) (text: string) : float =
    let letterSpacing = style.LetterSpacing |> Option.defaultValue 0.0
    let baseWidth = float text.Length * style.FontSize * 0.55
    baseWidth + float (max 0 (text.Length - 1)) * letterSpacing

let metricsForStyle (style: Browser.Style.Style) : ScaledMetrics =
    {
        Ascender = style.FontSize * 0.8
        Descender = style.FontSize * -0.2
        LineGap = 0.0
        UnitsPerEm = 1000.0
    }

let shapeForRendering (_families: string list) (_size: float) (_weight: int) (_italic: bool) (_text: string) (_x: float) (_y: float) : ShapedGlyphRun option =
    None

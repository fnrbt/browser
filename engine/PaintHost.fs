/// What layout and paint ask of the host: text measurement, font metrics and shaping. This is
/// the VM side of the VM boundary (docs/ARCHITECTURE-BOUNDARY.md): paint produces the display
/// list and the host answers these queries. Images, SVG documents, iframe documents and canvas
/// and video frames are not queries: they arrive as completions in Browser.ResourceStore. The .NET host installs its answers with `install` (Browser.EngineHost in
/// engine/host); a VM build installs its own. With nothing installed every query fails loudly.
module Browser.PaintHost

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

/// Shaped glyph run with absolute positions for rendering
type ShapedGlyphRun = {
    GlyphIds: uint16[]
    Positions: (float * float)[]
    TotalAdvance: float
    UsedFontFamily: string
    /// Bold was requested but only a lighter face exists; caller should faux-bold.
    SyntheticBold: bool
}

/// The host's answers.
type Services = {
    MeasureTextForStyle: Browser.Style.Style -> string -> float
    MetricsForStyle: Browser.Style.Style -> ScaledMetrics
    GlyphsForStyle: Browser.Style.Style -> string -> GlyphPosition[]
    /// families, size, weight, italic, text, x, y
    ShapeForRendering: string list -> float -> int -> bool -> string -> float -> float -> ShapedGlyphRun option
}

let private missing (what: string) : 'a =
    failwithf "PaintHost: no host installed (%s); the .NET host calls Browser.EngineHost.install ()" what

let mutable private services : Services =
    { MeasureTextForStyle = fun _ _ -> missing "MeasureTextForStyle"
      MetricsForStyle = fun _ -> missing "MetricsForStyle"
      GlyphsForStyle = fun _ _ -> missing "GlyphsForStyle"
      ShapeForRendering = fun _ _ _ _ _ _ _ -> missing "ShapeForRendering" }

let install (s: Services) = services <- s

let measureTextForStyle (style: Browser.Style.Style) (text: string) : float = services.MeasureTextForStyle style text
let metricsForStyle (style: Browser.Style.Style) : ScaledMetrics = services.MetricsForStyle style
let glyphsForStyle (style: Browser.Style.Style) (text: string) : GlyphPosition[] = services.GlyphsForStyle style text
let shapeForRendering families size weight italic text x y : ShapedGlyphRun option =
    services.ShapeForRendering families size weight italic text x y

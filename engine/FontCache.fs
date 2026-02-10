/// Font loading, caching, and measurement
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

// .NET path: use Renderer.Text for font shaping and measurement

let mutable private loadedFont: Renderer.Text.FontData option = None

let private fontSearchPaths = [
    "NotoSans-Regular.ttf"
    "../renderer/NotoSans-Regular.ttf"
    "../../renderer/NotoSans-Regular.ttf"
    "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf"
    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"
    "/usr/share/fonts/TTF/DejaVuSans.ttf"
]

let private getFont () : Renderer.Text.FontData option =
    match loadedFont with
    | Some f -> Some f
    | None ->
        match fontSearchPaths |> List.tryFind System.IO.File.Exists with
        | Some path ->
            let f = Renderer.Text.loadFontFile path
            loadedFont <- Some f
            Some f
        | None -> None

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

/// Measure text width from a Style record
let measureTextForStyle (style: Browser.Style.Style) (text: string) : float =
    match getFont() with
    | Some font -> Renderer.Text.measureWidth font style.FontSize text
    | None -> float text.Length * style.FontSize * 0.6

/// Get scaled metrics from a Style record
let metricsForStyle (style: Browser.Style.Style) : ScaledMetrics =
    match getFont() with
    | Some font ->
        let asc = Renderer.Text.ascender font style.FontSize
        let desc = Renderer.Text.descender font style.FontSize
        { Ascender = asc; Descender = desc; LineGap = 0.0; UnitsPerEm = 1000.0 }
    | None ->
        { Ascender = style.FontSize * 0.8; Descender = style.FontSize * -0.2; LineGap = 0.0; UnitsPerEm = 1000.0 }

/// Measure glyph positions from a Style record
let glyphsForStyle (style: Browser.Style.Style) (text: string) : GlyphPosition[] =
    match getFont() with
    | Some font ->
        let runs = Renderer.Text.layout font style.FontSize text
        // Flatten glyph runs into per-character positions
        let mutable positions = ResizeArray<GlyphPosition>()
        let mutable x = 0.0
        for run in runs do
            for g in run.Glyphs do
                positions.Add({ XOffset = x + g.X; Advance = g.XAdv; Cluster = positions.Count })
                x <- x + g.XAdv
        if positions.Count = 0 then
            // Fallback for empty runs
            let charWidth = style.FontSize * 0.6
            text.ToCharArray()
            |> Array.mapi (fun i _ -> { XOffset = float i * charWidth; Advance = charWidth; Cluster = i })
        else
            positions.ToArray()
    | None ->
        let charWidth = style.FontSize * 0.6
        text.ToCharArray()
        |> Array.mapi (fun i _ -> { XOffset = float i * charWidth; Advance = charWidth; Cluster = i })

/// Shaped glyph run with absolute positions for rendering
type ShapedGlyphRun = {
    GlyphIds: uint16[]
    Positions: (float * float)[]
    TotalAdvance: float
    UsedFontFamily: string
}

/// Shape text for rendering: returns glyph IDs + absolute pixel positions
let shapeForRendering (families: string list) (size: float) (_weight: int) (_italic: bool) (text: string) (x: float) (y: float) : ShapedGlyphRun option =
    match getFont() with
    | Some font ->
        let runs = Renderer.Text.layout font size text
        let glyphIds = ResizeArray<uint16>()
        let positions = ResizeArray<float * float>()
        for run in runs do
            for g in run.Glyphs do
                glyphIds.Add(uint16 g.GlyphId)
                // g.X already includes cumulative advance from Text.layout - just add draw origin
                positions.Add((x + g.X, y + g.Y))
        let totalAdv = runs |> List.sumBy (fun r -> r.Glyphs |> Array.sumBy (fun g -> g.XAdv))
        Some {
            GlyphIds = glyphIds.ToArray()
            Positions = positions.ToArray()
            TotalAdvance = totalAdv
            UsedFontFamily = families |> List.tryHead |> Option.defaultValue "sans-serif"
        }
    | None -> None

/// Clear the font cache
let clearCache () =
    loadedFont <- None

#else

// Fable fallback: use heuristic measurements (no shaping available)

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

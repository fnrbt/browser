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

// Cache: (family, weight, italic) -> FontData
let private fontCache = System.Collections.Generic.Dictionary<string, Renderer.Text.FontData>()
let private fontLock = obj()
let mutable private defaultFont: Renderer.Text.FontData option = None
let mutable private defaultBoldFont: Renderer.Text.FontData option = None

let private defaultFontSearchPaths = [
    "NotoSans-Regular.ttf"
    "../renderer/NotoSans-Regular.ttf"
    "../../renderer/NotoSans-Regular.ttf"
    "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf"
    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"
    "/usr/share/fonts/TTF/DejaVuSans.ttf"
]

/// Resolve a font spec to a font file path using fc-match
let private fcMatch (spec: string) : string option =
    try
        let psi = System.Diagnostics.ProcessStartInfo("fc-match", sprintf "--format=%%{file} \"%s\"" spec)
        psi.RedirectStandardOutput <- true
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true
        let p = System.Diagnostics.Process.Start(psi)
        let output = p.StandardOutput.ReadToEnd().Trim()
        p.WaitForExit(1000) |> ignore
        if output.Length > 0 && System.IO.File.Exists(output) then Some output
        else None
    with _ -> None

/// Build an fc-match spec string from family, weight, italic
let private buildFcSpec (family: string) (weight: int) (italic: bool) : string =
    let w = if weight >= 700 then ":bold" else ""
    let i = if italic then ":italic" else ""
    family + w + i

/// Load the default fallback font
let private getDefaultFont () : Renderer.Text.FontData option =
    lock fontLock (fun () ->
        match defaultFont with
        | Some f -> Some f
        | None ->
            match defaultFontSearchPaths |> List.tryFind System.IO.File.Exists with
            | Some path ->
                let f = Renderer.Text.loadFontFile path
                defaultFont <- Some f
                Some f
            | None -> None)

/// Resolve a font-family list + weight/italic to a loaded font, with caching
let private resolveFont (families: string list) (weight: int) (italic: bool) : Renderer.Text.FontData option =
    let rec tryFamilies fams =
        match fams with
        | [] ->
            // Fallback: try to get a bold/italic variant of the default font
            let defaultSpec = buildFcSpec "sans-serif" weight italic
            let key = defaultSpec.ToLowerInvariant()
            match lock fontLock (fun () -> fontCache.TryGetValue(key)) with
            | true, font -> Some font
            | false, _ ->
                match fcMatch defaultSpec with
                | Some path ->
                    try
                        let font = Renderer.Text.loadFontFile path
                        lock fontLock (fun () -> fontCache.[key] <- font)
                        Some font
                    with _ -> getDefaultFont()
                | None -> getDefaultFont()
        | family :: rest ->
            let spec = buildFcSpec family weight italic
            let key = spec.ToLowerInvariant()
            match lock fontLock (fun () -> fontCache.TryGetValue(key)) with
            | true, font -> Some font
            | false, _ ->
                match fcMatch spec with
                | Some path ->
                    try
                        let font = Renderer.Text.loadFontFile path
                        lock fontLock (fun () -> fontCache.[key] <- font)
                        Some font
                    with _ -> tryFamilies rest
                | None -> tryFamilies rest
    tryFamilies families

/// Get a font for rendering, using the family list from CSS
let private getFont () : Renderer.Text.FontData option = getDefaultFont()
let getFontForRendering (families: string list) (weight: int) (italic: bool) : Renderer.Text.FontData option =
    resolveFont families weight italic
let private getFontForFamilies (families: string list) (weight: int) (italic: bool) : Renderer.Text.FontData option =
    resolveFont families weight italic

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
    let w = styleWeight style.FontWeight
    let i = styleItalic style.FontStyle
    match getFontForFamilies style.FontFamily w i with
    | Some font -> Renderer.Text.measureWidth font style.FontSize text
    | None -> float text.Length * style.FontSize * 0.6

/// Get scaled metrics from a Style record
let metricsForStyle (style: Browser.Style.Style) : ScaledMetrics =
    let w = styleWeight style.FontWeight
    let i = styleItalic style.FontStyle
    match getFontForFamilies style.FontFamily w i with
    | Some font ->
        let asc = Renderer.Text.ascender font style.FontSize
        let desc = Renderer.Text.descender font style.FontSize
        { Ascender = asc; Descender = desc; LineGap = 0.0; UnitsPerEm = 1000.0 }
    | None ->
        { Ascender = style.FontSize * 0.8; Descender = style.FontSize * -0.2; LineGap = 0.0; UnitsPerEm = 1000.0 }

/// Measure glyph positions from a Style record
let glyphsForStyle (style: Browser.Style.Style) (text: string) : GlyphPosition[] =
    let w = styleWeight style.FontWeight
    let i = styleItalic style.FontStyle
    match getFontForFamilies style.FontFamily w i with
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
let shapeForRendering (families: string list) (size: float) (weight: int) (italic: bool) (text: string) (x: float) (y: float) : ShapedGlyphRun option =
    match getFontForFamilies families weight italic with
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

/// Register a web font (from @font-face) by loading raw font bytes.
/// WOFF/WOFF2 unwrap happens transparently inside OpenType.Font.load now
/// (renderer's OpenType.Core was rebuilt with Woff.fs and without the
/// OPENTYPE_NO_WOFF guard) — so the bytes can be raw .ttf/.otf or .woff/.woff2
/// and we don't need to do anything format-specific here.
let registerWebFont (family: string) (weight: int) (italic: bool) (fontBytes: byte[]) =
    let key = (buildFcSpec family weight italic).ToLowerInvariant()
    if not (lock fontLock (fun () -> fontCache.ContainsKey(key))) then
        try
            let font = Renderer.Text.loadFont fontBytes
            lock fontLock (fun () ->
                if not (fontCache.ContainsKey(key)) then
                    fontCache.[key] <- font)
        with ex ->
            eprintfn "[font-face] Failed to load %s: %s" family ex.Message

/// Clear the font cache
let clearCache () =
    lock fontLock (fun () ->
        defaultFont <- None
        fontCache.Clear())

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

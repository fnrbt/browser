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

/// Unwrap WOFF 1.0 (W3C TR/2012/REC-WOFF) to raw SFNT/OpenType bytes.
/// WOFF wraps an OpenType font with per-table zlib compression and a small
/// header; reverse it to feed the OT parser. Returns None if input isn't
/// a recognised WOFF stream. (WOFF2 needs Brotli + table transforms — not
/// implemented yet, so .woff2 input still throws.)
let private tryUnwrapWoff (input: byte[]) : byte[] option =
    if isNull input || input.Length < 44 then None
    elif input.[0] <> 0x77uy || input.[1] <> 0x4Fuy || input.[2] <> 0x46uy || input.[3] <> 0x46uy then
        // signature must be "wOFF"
        None
    else
        try
            let beU32 off =
                (uint32 input.[off] <<< 24) |||
                (uint32 input.[off+1] <<< 16) |||
                (uint32 input.[off+2] <<< 8) |||
                (uint32 input.[off+3])
            let beU16 off =
                (uint16 input.[off] <<< 8) ||| (uint16 input.[off+1])
            // Header layout: u32 signature, u32 flavor (sfnt version),
            // u32 length, u16 numTables, u16 reserved, u32 totalSfntSize, ...
            let flavor = beU32 4
            let numTables = int (beU16 12)
            // Recreate SFNT header: u32 sfntVersion, u16 numTables,
            // u16 searchRange, u16 entrySelector, u16 rangeShift
            let log2Tables =
                let mutable n = numTables
                let mutable l = 0
                while n > 1 do n <- n / 2; l <- l + 1
                l
            let pow2 = (1 <<< log2Tables)
            let searchRange = pow2 * 16
            let entrySelector = log2Tables
            let rangeShift = numTables * 16 - searchRange
            // Pre-decompress each table to know lengths.
            let tableCount = numTables
            let tables = Array.zeroCreate<struct (uint32 * uint32 * byte[])> tableCount
            // WOFF table dir entry: u32 tag, u32 offset, u32 compLength,
            // u32 origLength, u32 origChecksum  (20 bytes each, after the 44-byte header)
            for i in 0 .. tableCount - 1 do
                let dir = 44 + i * 20
                let tag = beU32 dir
                let off = int (beU32 (dir + 4))
                let compLen = int (beU32 (dir + 8))
                let origLen = int (beU32 (dir + 12))
                let origCheck = beU32 (dir + 16)
                if off < 0 || compLen < 0 || off + compLen > input.Length then
                    failwithf "WOFF table %d out of range" i
                let raw = Array.sub input off compLen
                let data =
                    if compLen = origLen then raw
                    else
                        // zlib stream; .NET DeflateStream needs the raw deflate
                        // body without the 2-byte zlib header / 4-byte adler.
                        use ms = new System.IO.MemoryStream(raw)
                        // Skip 2-byte zlib header (CMF + FLG)
                        ms.ReadByte() |> ignore
                        ms.ReadByte() |> ignore
                        use ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionMode.Decompress)
                        let out = new System.IO.MemoryStream(origLen)
                        ds.CopyTo(out)
                        let arr = out.ToArray()
                        if arr.Length <> origLen then
                            failwithf "WOFF table %d: expected %d bytes, got %d" i origLen arr.Length
                        arr
                tables.[i] <- struct (tag, origCheck, data)
            // Compute new SFNT offsets and total size. Each table is padded
            // to a 4-byte boundary.
            let sfntHeaderSize = 12
            let tableDirSize = 16 * tableCount
            let mutable cursor = sfntHeaderSize + tableDirSize
            let tableOffsets = Array.zeroCreate<int> tableCount
            for i in 0 .. tableCount - 1 do
                let struct (_, _, data) = tables.[i]
                tableOffsets.[i] <- cursor
                cursor <- cursor + data.Length
                // pad to 4-byte boundary
                while cursor % 4 <> 0 do cursor <- cursor + 1
            let total = cursor
            let output = Array.zeroCreate<byte> total
            // Write SFNT header
            let writeU32 off (v: uint32) =
                output.[off]   <- byte (v >>> 24)
                output.[off+1] <- byte (v >>> 16)
                output.[off+2] <- byte (v >>> 8)
                output.[off+3] <- byte v
            let writeU16 off (v: uint16) =
                output.[off]   <- byte (v >>> 8)
                output.[off+1] <- byte v
            writeU32 0 flavor
            writeU16 4 (uint16 numTables)
            writeU16 6 (uint16 searchRange)
            writeU16 8 (uint16 entrySelector)
            writeU16 10 (uint16 rangeShift)
            // Write table directory entries: tag, checksum, offset, length
            for i in 0 .. tableCount - 1 do
                let struct (tag, checksum, data) = tables.[i]
                let dir = sfntHeaderSize + i * 16
                writeU32 dir tag
                writeU32 (dir + 4) checksum
                writeU32 (dir + 8) (uint32 tableOffsets.[i])
                writeU32 (dir + 12) (uint32 data.Length)
            // Write table bodies
            for i in 0 .. tableCount - 1 do
                let struct (_, _, data) = tables.[i]
                System.Array.Copy(data, 0, output, tableOffsets.[i], data.Length)
            Some output
        with _ -> None

/// Register a web font (from @font-face) by loading raw font bytes
let registerWebFont (family: string) (weight: int) (italic: bool) (fontBytes: byte[]) =
    let key = (buildFcSpec family weight italic).ToLowerInvariant()
    if not (lock fontLock (fun () -> fontCache.ContainsKey(key))) then
        // Auto-unwrap WOFF so .woff sources from sites that don't ship .ttf
        // (most modern stacks) can still load. WOFF2 still throws because
        // its Brotli + table-transform pipeline isn't implemented.
        let fontBytes =
            match tryUnwrapWoff fontBytes with
            | Some sfnt -> sfnt
            | None -> fontBytes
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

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

// .NET path: use Rbt.Renderer.Text for font shaping and measurement

// Cache: (family, weight, italic) -> FontData
let private fontCache = System.Collections.Generic.Dictionary<string, Rbt.Renderer.Text.FontData>()
// Keys that hold a real @font-face webfont (as opposed to an fc-match system
// fallback that resolveFont cached for the same family name). Used so a
// late-arriving webfont can overwrite a previously-cached fallback exactly once.
let private webFontKeys = System.Collections.Generic.HashSet<string>()
// Distinct family names whose rendered text actually resolved to a webfont (not a
// system fallback). Powers the post-render completion report: if a page requested
// webfonts but none ended up applied, the screenshot is showing fallbacks.
let private webFontAppliedFamilies = System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase)
// Cache keys whose entry is a lighter face standing in for a requested bold weight
// (faux-bold). The nearest-variant result is cached under the exact key, so without
// this, only the first (cache-miss) resolve would know to synthesize bold.
let private syntheticBoldKeys = System.Collections.Generic.HashSet<string>()
// All webfont faces registered under a key, in registration order. A single CSS
// family|weight is often split across subset files (latin, latin-ext, cyrillic…),
// each carrying ONLY its subset's glyphs. fontCache holds one primary per key (for
// the fast single-font path), but rendering text that spans subsets (e.g. a name
// with the Polish "ł") needs the whole chain so per-glyph fallback can find every
// glyph in some sibling face rather than dropping to an unrelated system font.
let private webFontChains = System.Collections.Generic.Dictionary<string, ResizeArray<Rbt.Renderer.Text.FontData>>()
let private fontLock = obj()

/// (registered webfont faces, distinct families actually applied to text)
let getWebFontStats () : int * int =
    lock fontLock (fun () -> (webFontKeys.Count, webFontAppliedFamilies.Count))

let private fontDebug = System.Environment.GetEnvironmentVariable("BROWSER_FONT_DEBUG") = "1"
let private dbgSeen = System.Collections.Generic.HashSet<string>()
let private fdbg (msg: string) = if fontDebug then eprintfn "[fontdbg] %s" msg
let mutable private defaultFont: Rbt.Renderer.Text.FontData option = None
let mutable private defaultBoldFont: Rbt.Renderer.Text.FontData option = None

let private defaultFontSearchPaths = [
    System.IO.Path.Combine(System.AppContext.BaseDirectory, "NotoSans-Regular.ttf")
    "NotoSans-Regular.ttf"
    "../rbt-renderer/NotoSans-Regular.ttf"
    "../../rbt-renderer/NotoSans-Regular.ttf"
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

let private genericFamilies =
    set [ "serif"; "sans-serif"; "monospace"; "cursive"; "fantasy"; "system-ui"
          "ui-serif"; "ui-sans-serif"; "ui-monospace"; "ui-rounded"; "emoji"; "math" ]

let private installedFamilies = System.Collections.Generic.Dictionary<string, bool>()

/// True when the system really has `family`. fc-match always answers with something, so ask
/// which family it picked.
let private familyIsInstalled (family: string) : bool =
    let name = family.ToLowerInvariant()
    if genericFamilies.Contains name then true
    else
        match lock fontLock (fun () -> installedFamilies.TryGetValue name) with
        | true, known -> known
        | _ ->
            let installed =
                try
                    let psi = System.Diagnostics.ProcessStartInfo("fc-match", sprintf "--format=%%{family} \"%s\"" family)
                    psi.RedirectStandardOutput <- true
                    psi.UseShellExecute <- false
                    psi.CreateNoWindow <- true
                    let p = System.Diagnostics.Process.Start(psi)
                    let output = p.StandardOutput.ReadToEnd().Trim()
                    p.WaitForExit(1000) |> ignore
                    output.Split(',') |> Array.exists (fun f -> f.Trim().ToLowerInvariant() = name)
                with _ -> false
            lock fontLock (fun () -> installedFamilies.[name] <- installed)
            installed

let private familyHasWebFont (family: string) : bool =
    let name = family.ToLowerInvariant()
    lock fontLock (fun () -> webFontKeys |> Seq.exists (fun k -> k = name || k.StartsWith(name + ":")))

let private effectiveFamilyCache = System.Collections.Generic.Dictionary<string list, string list>()

/// The font-family list as CSS resolves it: a family that is neither a webfont nor installed
/// is skipped. Everything that measures, shapes or draws starts from this list, so they agree on
/// the face. Applies only ahead of a webfont: otherwise fc-match's substitute (its metric-compatible
/// aliases) stays the answer, as there is nothing better to fall through to.
let private effectiveFamilies (families: string list) : string list =
    match lock fontLock (fun () -> effectiveFamilyCache.TryGetValue families) with
    | true, known -> known
    | _ ->
        let effective =
            match families |> List.tryFindIndex familyHasWebFont with
            | Some index ->
                let ahead, rest = List.splitAt index families
                (ahead |> List.filter familyIsInstalled) @ rest
            | None -> families
        lock fontLock (fun () -> effectiveFamilyCache.[families] <- effective)
        effective

/// Load the default fallback font
let private getDefaultFont () : Rbt.Renderer.Text.FontData option =
    lock fontLock (fun () ->
        match defaultFont with
        | Some f -> Some f
        | None ->
            match defaultFontSearchPaths |> List.tryFind System.IO.File.Exists with
            | Some path ->
                let f = Rbt.Renderer.Text.loadFontFile path
                defaultFont <- Some f
                Some f
            | None -> None)

/// Resolve a font-family list + weight/italic to a loaded font, with caching.
/// Returns the font plus a synthetic-bold flag: true when a bold weight was
/// requested but the family only has a lighter face, so the caller must faux-bold
/// (thicken the strokes) to match what a real browser does for single-weight fonts.
let private resolveFont (families: string list) (weight: int) (italic: bool) : (Rbt.Renderer.Text.FontData * bool) option =
    let families = effectiveFamilies families
    let noSynth = Option.map (fun f -> (f, false))
    let rec tryFamilies fams =
        match fams with
        | [] ->
            // Fallback: try to get a bold/italic variant of the default font
            let defaultSpec = buildFcSpec "sans-serif" weight italic
            let key = defaultSpec.ToLowerInvariant()
            match lock fontLock (fun () -> fontCache.TryGetValue(key)) with
            | true, font -> Some (font, false)
            | false, _ ->
                match fcMatch defaultSpec with
                | Some path ->
                    try
                        let font = Rbt.Renderer.Text.loadFontFile path
                        lock fontLock (fun () -> fontCache.[key] <- font)
                        Some (font, false)
                    with _ -> getDefaultFont() |> noSynth
                | None -> getDefaultFont() |> noSynth
        | family :: rest ->
            let spec = buildFcSpec family weight italic
            let key = spec.ToLowerInvariant()
            if fontDebug && dbgSeen.Add("resolve:" + key) then
                let isWeb = lock fontLock (fun () -> webFontKeys.Contains key)
                let inCache = lock fontLock (fun () -> fontCache.ContainsKey key)
                fdbg (sprintf "resolve key=%s inCache=%b isWebFont=%b (families=%A)" key inCache isWeb families)
            match lock fontLock (fun () -> fontCache.TryGetValue(key)) with
            | true, font ->
                if lock fontLock (fun () -> webFontKeys.Contains key) then
                    lock fontLock (fun () -> webFontAppliedFamilies.Add(family) |> ignore)
                Some (font, lock fontLock (fun () -> syntheticBoldKeys.Contains key))
            | false, _ ->
                // No exact (weight,italic) face for this family. If we registered
                // THIS family as a webfont at some other weight/style, use the
                // nearest such face — CSS matches the family name first, then the
                // nearest weight within it. Falling through to fcMatch here would
                // pick an unrelated system font (e.g. a bold heading in "Quando"
                // when only Quando-400 was shipped would become a system serif).
                let webVariant =
                    lock fontLock (fun () ->
                        let snap = if weight >= 700 then 700 else 400
                        let other = if snap = 700 then 400 else 700
                        [ buildFcSpec family snap false
                          buildFcSpec family snap true
                          buildFcSpec family other italic
                          buildFcSpec family 400 false
                          buildFcSpec family 700 false ]
                        |> List.map (fun s -> s.ToLowerInvariant())
                        |> List.tryPick (fun k ->
                            if webFontKeys.Contains k then
                                match fontCache.TryGetValue k with
                                | true, f -> Some (f, k)
                                | _ -> None
                            else None))
                match webVariant with
                | Some (font, matchedKey) ->
                    // We wanted bold but only a lighter face exists -> faux-bold.
                    let syntheticBold = weight >= 600 && not (matchedKey.Contains ":bold")
                    // Cache under the exact key for speed, but DON'T mark it a
                    // webfont, so a later exact-weight @font-face can still replace it.
                    // Remember the faux-bold so later cache hits also synthesize.
                    lock fontLock (fun () ->
                        fontCache.[key] <- font
                        webFontAppliedFamilies.Add(family) |> ignore
                        if syntheticBold then syntheticBoldKeys.Add(key) |> ignore)
                    fdbg (sprintf "resolve key=%s -> nearest webfont variant for '%s' (matched %s, fauxBold=%b)" key family matchedKey syntheticBold)
                    Some (font, syntheticBold)
                | None ->
                match fcMatch spec with
                | Some path ->
                    try
                        let font = Rbt.Renderer.Text.loadFontFile path
                        lock fontLock (fun () -> fontCache.[key] <- font)
                        Some (font, false)
                    with _ -> tryFamilies rest
                | None -> tryFamilies rest
    tryFamilies families

/// Get a font for rendering, using the family list from CSS
let private getFont () : Rbt.Renderer.Text.FontData option = getDefaultFont()
let getFontForRendering (families: string list) (weight: int) (italic: bool) : Rbt.Renderer.Text.FontData option =
    resolveFont families weight italic |> Option.map fst
let private getFontForFamilies (families: string list) (weight: int) (italic: bool) : Rbt.Renderer.Text.FontData option =
    resolveFont families weight italic |> Option.map fst

/// Full per-glyph fallback chain for a family list: the matching webfont's subset
/// faces (latin, latin-ext, …) followed by the system default, so text spanning
/// subsets resolves every glyph to a real face instead of dropping to a system
/// font. Used by the renderer's text path; falls back to the single resolved font.
let getFontChainForRendering (families: string list) (weight: int) (italic: bool) : Rbt.Renderer.Text.FontData list =
    let families = effectiveFamilies families
    let snap = if weight >= 700 then 700 else 400
    let other = if snap = 700 then 400 else 700
    let chainForFamily family =
        // Same key order resolveFont uses: exact, then nearest weight within family.
        [ buildFcSpec family weight italic
          buildFcSpec family snap false
          buildFcSpec family snap true
          buildFcSpec family other italic
          buildFcSpec family 400 false
          buildFcSpec family 700 false ]
        |> List.map (fun s -> s.ToLowerInvariant())
        |> List.tryPick (fun k ->
            match lock fontLock (fun () ->
                      match webFontChains.TryGetValue(k) with
                      | true, c -> Some (List.ofSeq c)
                      | _ -> None) with
            | Some c when not (List.isEmpty c) -> Some c
            | _ -> None)
    let webChain = families |> List.tryPick chainForFamily |> Option.defaultValue []
    // Always append a fully-covering fallback so any glyph missing from every
    // webfont subset still renders (rather than as .notdef tofu).
    let fallback =
        match resolveFont families weight italic |> Option.map fst, getDefaultFont() with
        | Some f, Some d -> [f; d]
        | Some f, None -> [f]
        | None, Some d -> [d]
        | None, None -> []
    let webIds = webChain |> List.map (fun (c: Rbt.Renderer.Text.FontData) -> c.Id) |> Set.ofList
    webChain @ (fallback |> List.filter (fun (f: Rbt.Renderer.Text.FontData) -> not (webIds.Contains f.Id)))

/// True when a bold weight was requested but the family only has a lighter face, so
/// the renderer should faux-bold. Mirrors the flag shapeForRendering reports, for
/// the FillText (multi-font fallback) path which doesn't carry the shaped run.
let needsSyntheticBold (families: string list) (weight: int) (italic: bool) : bool =
    resolveFont families weight italic |> Option.map snd |> Option.defaultValue false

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
    let fast () =
        match getFontForFamilies style.FontFamily w i with
        | Some font -> Rbt.Renderer.Text.measureWidth font style.FontSize text
        | None -> float text.Length * style.FontSize * 0.6
    // When a family is served as split webfont subsets (e.g. Quando latin +
    // latin-ext), the single primary face cached under the family key may lack
    // some glyphs — measuring those against it yields wide .notdef advances, so
    // text comes out too wide and wraps where it shouldn't. Measure with the
    // same per-glyph fallback chain the renderer paints with, so each glyph's
    // advance comes from the subset face that actually has it. Only webfont
    // families take this path; everything else keeps the fast single-face measure.
    if lock fontLock (fun () -> webFontKeys.Count = 0) then fast ()
    else
        let snap = if w >= 700 then 700 else 400
        let other = if snap = 700 then 400 else 700
        let familyHasWebChain family =
            [ buildFcSpec family w i; buildFcSpec family snap false; buildFcSpec family snap true
              buildFcSpec family other i; buildFcSpec family 400 false; buildFcSpec family 700 false ]
            |> List.map (fun s -> s.ToLowerInvariant())
            |> List.exists (fun k -> lock fontLock (fun () -> webFontChains.ContainsKey k))
        // The face paint uses is the first family's: a webfont further down is only its fallback.
        if effectiveFamilies style.FontFamily |> List.tryHead |> Option.exists familyHasWebChain then
            match getFontChainForRendering style.FontFamily w i with
            | [] -> fast ()
            | chain -> Rbt.Renderer.Text.measureWidthWithFallback chain style.FontSize text
        else fast ()

/// Get scaled metrics from a Style record
let metricsForStyle (style: Browser.Style.Style) : ScaledMetrics =
    let w = styleWeight style.FontWeight
    let i = styleItalic style.FontStyle
    match getFontForFamilies style.FontFamily w i with
    | Some font ->
        let asc = Rbt.Renderer.Text.ascender font style.FontSize
        let desc = Rbt.Renderer.Text.descender font style.FontSize
        { Ascender = asc; Descender = desc; LineGap = 0.0; UnitsPerEm = 1000.0 }
    | None ->
        { Ascender = style.FontSize * 0.8; Descender = style.FontSize * -0.2; LineGap = 0.0; UnitsPerEm = 1000.0 }

/// Make layout measure with the fonts paint draws with. Every host that paints calls
/// this once at start-up.
let installLayoutMeasurer () =
    Browser.TextMetrics.installMeasurer
        { MeasureWidth = measureTextForStyle
          Metrics = fun style ->
              let m = metricsForStyle style
              { Ascender = m.Ascender; Descender = m.Descender; LineGap = m.LineGap; UnitsPerEm = m.UnitsPerEm } }

/// Measure glyph positions from a Style record
let glyphsForStyle (style: Browser.Style.Style) (text: string) : GlyphPosition[] =
    let w = styleWeight style.FontWeight
    let i = styleItalic style.FontStyle
    match getFontForFamilies style.FontFamily w i with
    | Some font ->
        let runs = Rbt.Renderer.Text.layout font style.FontSize text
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
    /// Bold was requested but only a lighter face exists; caller should faux-bold.
    SyntheticBold: bool
}

/// Shape text for rendering: returns glyph IDs + absolute pixel positions
let shapeForRendering (families: string list) (size: float) (weight: int) (italic: bool) (text: string) (x: float) (y: float) : ShapedGlyphRun option =
    match resolveFont families weight italic with
    | Some (font, syntheticBold) ->
        let runs = Rbt.Renderer.Text.layout font size text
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
            UsedFontFamily = effectiveFamilies families |> List.tryHead |> Option.defaultValue "sans-serif"
            SyntheticBold = syntheticBold
        }
    | None -> None

/// Register a web font (from @font-face) by loading raw font bytes.
/// WOFF/WOFF2 unwrap happens transparently inside OpenType.Font.load now
/// (renderer's OpenType.Core was rebuilt with Woff.fs and without the
/// OPENTYPE_NO_WOFF guard) — so the bytes can be raw .ttf/.otf or .woff/.woff2
/// and we don't need to do anything format-specific here.
let registerWebFont (family: string) (weight: int) (italic: bool) (fontBytes: byte[]) =
    let key = (buildFcSpec family weight italic).ToLowerInvariant()
    let alreadyPrimary = lock fontLock (fun () -> webFontKeys.Contains(key))
    try
        let font = Rbt.Renderer.Text.loadFont fontBytes
        // A decoder gap can leave a face with metrics but no outlines (WOFF2 glyf reconstruction
        // in Rbt.OpenType, which drops every glyph): it shapes, and draws nothing. Without it the
        // page gets its fallback font; with it, invisible text.
        let drawable =
            not (Rbt.Renderer.Text.hasOutlines font)
            || Seq.exists (fun glyphId -> not (List.isEmpty (Rbt.Renderer.Text.glyphOutline font glyphId))) (seq { 0 .. 64 })
        if not drawable then
            eprintfn "[font-face] %s: no glyph outlines after decoding, using the fallback font" family
        else
        lock fontLock (fun () ->
            // Accumulate every subset face under this key for per-glyph fallback.
            effectiveFamilyCache.Clear()
            match webFontChains.TryGetValue(key) with
            | true, chain -> chain.Add(font)
            | _ -> webFontChains.[key] <- ResizeArray([font])
            // The first face registered for this key becomes the single-font primary.
            // (queueFontFaceLoads orders the basic-latin subset first, so ordinary
            // text keeps hitting a face that has its glyphs.) We must still overwrite
            // a system fallback that resolveFont cached under this family name during
            // the pre-download layout — otherwise the late webfont is silently dropped.
            if not alreadyPrimary then
                fontCache.[key] <- font
                webFontKeys.Add(key) |> ignore
                // This is now a real face under this key, not a faux-bold stand-in.
                syntheticBoldKeys.Remove(key) |> ignore
                // Drop any system-fallback entries cached for OTHER weights/styles of
                // this same family during the pre-webfont layout (e.g. a bold heading
                // in "Quando" fc-matched to a system serif and cached under
                // "quando:bold"). Those stay cache HITS, so the nearest-variant path
                // (which only runs on a miss) never replaces them and the text keeps
                // the unrelated fallback. Removing them forces re-resolution, which
                // now snaps to this webfont. Only purge non-webfont entries.
                let famPrefix = family.ToLowerInvariant()
                let stale =
                    fontCache.Keys
                    |> Seq.filter (fun k ->
                        not (webFontKeys.Contains k)
                        && (k = famPrefix || k.StartsWith(famPrefix + ":")))
                    |> Seq.toList
                for k in stale do
                    fontCache.Remove(k) |> ignore
                    syntheticBoldKeys.Remove(k) |> ignore)
        fdbg (sprintf "registerWebFont OK key=%s bytes=%d (family=%s w=%d i=%b) chain=%d" key fontBytes.Length family weight italic (lock fontLock (fun () -> webFontChains.[key].Count)))
    with ex ->
        eprintfn "[font-face] Failed to load %s: %s" family ex.Message

/// Clear the font cache
let clearCache () =
    lock fontLock (fun () ->
        defaultFont <- None
        fontCache.Clear()
        webFontKeys.Clear()
        webFontAppliedFamilies.Clear()
        syntheticBoldKeys.Clear()
        webFontChains.Clear()
        effectiveFamilyCache.Clear())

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

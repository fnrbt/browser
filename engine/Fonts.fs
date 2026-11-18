/// Fonts inside the engine: font selection, measurement, metrics, glyph positions and shaping,
/// on font files the host delivers as bytes (docs/ARCHITECTURE-BOUNDARY.md, "Fonts and text
/// cross as bytes and glyph runs"). Both builds run this code. The host discovers system fonts
/// (fontconfig and the file system: engine/host/FontCache.fs) and rasterizes glyphs; a face is
/// named on both sides by the host's handle, which the display list carries.
///
/// Discovery is a completion, like an image: looking up a font the store does not know records
/// it as pending (`pendingMatches`, `pendingFaces`), and the host delivers the answers at the
/// defined points of a frame (`deliverMatch`, `deliverFace`). Until then a family that waits is
/// passed over (the next family, sans-serif or the default face stands in), and `generation`
/// changes when anything arrives, so a layout cached under the
/// old fonts is not reused. A new store is created with the catalog pending: the default face and
/// the system answers for the generic families and the families of the user-agent stylesheet
/// (`catalogSpecs`), which the host delivers before the first layout.
///
/// The semantics are those of the host's former FontCache over Rbt.Renderer.Text 0.1.4: the
/// same family resolution (exact face, nearest registered web font weight, the system answer,
/// then the next family, then sans-serif, then the default face), the same synthetic bold, the
/// same web font subset chains and per-glyph fallback, and the same rounding of monospace
/// advances.
module Browser.Fonts

open System.Collections.Generic

/// A parsed face. `Handle` is the host's: the same bytes are rasterized under it.
type Face = {
    Handle: int
    Shaper: Rbt.Shaper.Shaper.ParsedFont
    Text: Rbt.Text.Engine.TextFont
    /// One advance dominates (90% of the non-zero glyph widths): advances are rounded.
    Monospace: bool
}

type FaceState =
    | FacePending
    | FaceReady of Face
    | FaceFailed of string

/// The host's answer to a system font lookup (fontconfig): the face it picked, None when it
/// picked nothing loadable, and the families of what it picked (whether a family is installed).
type SystemMatch = { Face: int option; Families: string list }

let makeSystemMatch (face: int option) (families: string list) : SystemMatch = { Face = face; Families = families }

type MatchState =
    | MatchPending of spec: string
    | Matched of SystemMatch

type Store = {
    /// A host with no fonts (the oracle): text is measured by TextMetrics's estimate and painted
    /// as FillText.
    Offline: bool
    mutable CatalogPending: bool
    mutable DefaultFace: int option
    /// fontconfig answers by lower-cased spec ("family", "family:bold:italic").
    Matches: Dictionary<string, MatchState>
    Faces: Dictionary<int, FaceState>
    /// The face a lower-cased spec resolved to (the former font cache).
    Resolved: Dictionary<string, int>
    /// Specs that hold a real @font-face web font, as opposed to a system answer cached for the
    /// same family name.
    WebFontKeys: HashSet<string>
    /// Every web font face registered under a spec, in registration order: a family split into
    /// unicode-range subsets (latin, latin-ext, ...) needs all of them for per-glyph fallback.
    WebFontChains: Dictionary<string, ResizeArray<int>>
    /// Specs whose face is a lighter face standing in for a requested bold weight.
    SyntheticBoldKeys: HashSet<string>
    /// Lower-cased families whose text resolved to a web font.
    WebFontApplied: HashSet<string>
    /// Changes whenever a delivery can change a measurement.
    mutable Generation: int
}

let private buildSpec (family: string) (weight: int) (italic: bool) : string =
    let w = if weight >= 700 then ":bold" else ""
    let i = if italic then ":italic" else ""
    family + w + i

let private specKey (family: string) (weight: int) (italic: bool) : string =
    (buildSpec family weight italic).ToLowerInvariant()

let private genericFamilies =
    [ "serif"; "sans-serif"; "monospace"; "cursive"; "fantasy"; "system-ui"
      "ui-serif"; "ui-sans-serif"; "ui-monospace"; "ui-rounded"; "emoji"; "math" ]

/// The families of every `font-family` declaration in `css`, unquoted, in order.
let private declaredFamilies (css: string) : string list =
    let found = ResizeArray<string>()
    let marker = "font-family:"
    let mutable at = css.IndexOf(marker)
    while at >= 0 do
        let start = at + marker.Length
        let mutable finish = start
        while finish < css.Length && css.[finish] <> ';' && css.[finish] <> '}' do finish <- finish + 1
        for part in css.Substring(start, finish - start).Split(',') do
            let name = part.Trim().Trim('"').Trim('\'').Trim()
            if name <> "" && name <> "inherit" && not (found.Contains name) then found.Add name
        at <- css.IndexOf(marker, finish)
    List.ofSeq found

/// The system lookups a new store asks for before its first layout: the generic families and
/// the user-agent stylesheet's families, in the four styles.
let catalogSpecs () : string list =
    let families =
        [ "sans-serif"; "serif"; "monospace" ] @ declaredFamilies Browser.UserAgentCss.css
        |> List.distinct
    [ for family in families do
        for weight, italic in [ 400, false; 700, false; 400, true; 700, true ] do
            yield buildSpec family weight italic ]

let private emptyStore (offline: bool) : Store =
    { Offline = offline; CatalogPending = not offline; DefaultFace = None
      Matches = Dictionary(); Faces = Dictionary(); Resolved = Dictionary()
      WebFontKeys = HashSet(); WebFontChains = Dictionary(); SyntheticBoldKeys = HashSet()
      WebFontApplied = HashSet(); Generation = 0 }

/// A store for a host with fonts, its catalog pending.
let create () : Store =
    let store = emptyStore false
    for spec in catalogSpecs () do
        let key = spec.ToLowerInvariant()
        if not (store.Matches.ContainsKey key) then store.Matches.[key] <- MatchPending spec
    store

/// A store for a host with no fonts.
let offline () : Store = emptyStore true

let mutable private current : Store = offline ()

/// Make `store` the one layout and paint read (a VM document installs its own at every entry).
let install (store: Store) = current <- store
let installed () : Store = current

/// Whether there are fonts: otherwise text is estimated (TextMetrics) and painted as FillText.
let available () : bool = not current.Offline

/// Changes whenever a delivery to the installed store can change a measurement.
let generation () : int = current.Generation

// ---------------------------------------------------------------------------
// Faces
// ---------------------------------------------------------------------------

let private isMonospace (font: Rbt.Shaper.Shaper.ParsedFont) : bool =
    let widths = font.GlyphWidths |> Array.filter (fun w -> w > 0)
    if widths.Length < 2 then false
    else
        let (_, topCount) = widths |> Array.countBy id |> Array.maxBy snd
        float topCount / float widths.Length >= 0.9

/// Parse font bytes: sfnt (TrueType, OpenType). The host unwraps WOFF and WOFF2 before it
/// delivers them: Rbt.OpenType.Woff decodes through System.IO.Compression streams, which the VM
/// does not have, so the engine would decode them in .NET and fail in the VM.
let private parseFace (handle: int) (sfnt: byte[]) : Face =
    let shaper = Rbt.Shaper.Shaper.parseFont sfnt
    { Handle = handle; Shaper = shaper; Text = Rbt.Text.Engine.createFont shaper; Monospace = isMonospace shaper }

let private tryParseFace (handle: int) (data: byte[]) : FaceState =
    try FaceReady (parseFace handle data)
    with
    | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
    | ex -> FaceFailed ex.Message

let private faceState (store: Store) (handle: int) : FaceState =
    match store.Faces.TryGetValue handle with
    | true, state -> state
    | _ ->
        store.Faces.[handle] <- FacePending
        FacePending

let private readyFace (store: Store) (handle: int) : Face option =
    match faceState store handle with
    | FaceReady face -> Some face
    | _ -> None

type private Lookup =
    | Found of Face
    | Missing
    | Waiting

/// The system answer for `spec`. An unknown spec becomes pending: the host will look it up.
let private systemFace (store: Store) (spec: string) : Lookup =
    let key = spec.ToLowerInvariant()
    match store.Matches.TryGetValue key with
    | true, Matched answer ->
        match answer.Face with
        | None -> Missing
        | Some handle ->
            match faceState store handle with
            | FaceReady face -> Found face
            | FaceFailed _ -> Missing
            | FacePending -> Waiting
    | true, MatchPending _ -> Waiting
    | _ ->
        store.Matches.[key] <- MatchPending spec
        Waiting

/// True when the system really has `family` (fontconfig always answers with something, so the
/// answer's families say). None while the answer is pending.
let private familyIsInstalled (store: Store) (family: string) : bool option =
    let name = family.ToLowerInvariant()
    if List.contains name genericFamilies then Some true
    else
        match store.Matches.TryGetValue name with
        | true, Matched answer -> Some (answer.Families |> List.exists (fun f -> f.Trim().ToLowerInvariant() = name))
        | true, MatchPending _ -> None
        | _ ->
            store.Matches.[name] <- MatchPending family
            None

let private familyHasWebFont (store: Store) (family: string) : bool =
    let name = family.ToLowerInvariant()
    store.WebFontKeys |> Seq.exists (fun k -> k = name || k.StartsWith(name + ":"))

/// The font-family list as CSS resolves it: a family that is neither a web font nor installed
/// is skipped. Applies only ahead of a web font: otherwise the system's substitute (its
/// metric-compatible aliases) stays the answer. A family whose answer is pending is skipped
/// until it arrives (most families named ahead of a web font are local names that are absent).
let private effectiveFamilies (store: Store) (families: string list) : string list =
    match families |> List.tryFindIndex (familyHasWebFont store) with
    | Some index ->
        let rec keep position fams =
            match fams with
            | [] -> []
            | family :: rest when position < index ->
                if familyIsInstalled store family |> Option.defaultValue false then family :: keep (position + 1) rest
                else keep (position + 1) rest
            | _ -> fams
        keep 0 families
    | None -> families

let private defaultFace (store: Store) : Face option =
    match store.DefaultFace with
    | Some handle -> readyFace store handle
    | None -> None

let private cachedFace (store: Store) (key: string) : Face option =
    match store.Resolved.TryGetValue key with
    | true, handle -> readyFace store handle
    | _ -> None

/// The specs of a family's faces in the order a request for (weight, italic) prefers them,
/// after the exact one: the nearest registered weight within the family.
let private variantSpecs (family: string) (weight: int) (italic: bool) : string list =
    let snap = if weight >= 700 then 700 else 400
    let other = if snap = 700 then 400 else 700
    [ buildSpec family snap false
      buildSpec family snap true
      buildSpec family other italic
      buildSpec family 400 false
      buildSpec family 700 false ]
    |> List.map (fun s -> s.ToLowerInvariant())

/// Resolve a font-family list and weight/italic to a face, plus a synthetic-bold flag: true when
/// a bold weight was requested but the family only has a lighter face. A family whose system
/// answer is pending is passed over until it arrives (the next family, sans-serif or the default
/// face stands in).
let private resolveFont (store: Store) (families: string list) (weight: int) (italic: bool) : (Face * bool) option =
    let families = effectiveFamilies store families
    let standIn () = defaultFace store |> Option.map (fun f -> (f, false))
    let rec tryFamilies fams =
        match fams with
        | [] ->
            let spec = buildSpec "sans-serif" weight italic
            let key = spec.ToLowerInvariant()
            match cachedFace store key with
            | Some face -> Some (face, false)
            | None ->
                match systemFace store spec with
                | Found face ->
                    store.Resolved.[key] <- face.Handle
                    Some (face, false)
                | Missing | Waiting -> standIn ()
        | family :: rest ->
            let spec = buildSpec family weight italic
            let key = spec.ToLowerInvariant()
            match cachedFace store key with
            | Some face ->
                if store.WebFontKeys.Contains key then store.WebFontApplied.Add(family.ToLowerInvariant()) |> ignore
                Some (face, store.SyntheticBoldKeys.Contains key)
            | None ->
                // No exact face. If this family is a web font at another weight or style, use the
                // nearest such face: CSS matches the family first, then the nearest weight in it.
                let webVariant =
                    variantSpecs family weight italic
                    |> List.tryPick (fun k ->
                        if store.WebFontKeys.Contains k then
                            cachedFace store k |> Option.map (fun f -> (f, k))
                        else None)
                match webVariant with
                | Some (face, matchedKey) ->
                    // Bold requested and only a lighter face exists: faux-bold. Cached under the
                    // exact key but not marked a web font, so a later exact face can replace it.
                    let syntheticBold = weight >= 600 && not (matchedKey.Contains ":bold")
                    store.Resolved.[key] <- face.Handle
                    store.WebFontApplied.Add(family.ToLowerInvariant()) |> ignore
                    if syntheticBold then store.SyntheticBoldKeys.Add key |> ignore
                    Some (face, syntheticBold)
                | None ->
                    match systemFace store spec with
                    | Found face ->
                        store.Resolved.[key] <- face.Handle
                        Some (face, false)
                    | Missing | Waiting -> tryFamilies rest
    tryFamilies families

/// The per-glyph fallback chain for a family list: the matching web font's subset faces, then
/// the resolved face and the default face, so any glyph missing from every subset still renders.
let private fontChain (store: Store) (families: string list) (weight: int) (italic: bool) : Face list =
    let effective = effectiveFamilies store families
    let chainForFamily family =
        (specKey family weight italic :: variantSpecs family weight italic)
        |> List.tryPick (fun k ->
            match store.WebFontChains.TryGetValue k with
            | true, chain when chain.Count > 0 ->
                Some (chain |> Seq.choose (readyFace store) |> List.ofSeq)
            | _ -> None)
    let webChain = effective |> List.tryPick chainForFamily |> Option.defaultValue []
    let fallback =
        match resolveFont store families weight italic |> Option.map fst, defaultFace store with
        | Some f, Some d -> [ f; d ]
        | Some f, None -> [ f ]
        | None, Some d -> [ d ]
        | None, None -> []
    let webHandles = webChain |> List.map (fun f -> f.Handle)
    webChain @ (fallback |> List.filter (fun f -> not (List.contains f.Handle webHandles)))

// ---------------------------------------------------------------------------
// Layout of glyphs (Rbt.Text.Engine, Rbt.Shaper, Rbt.Bidi)
// ---------------------------------------------------------------------------

type PositionedGlyph = {
    GlyphId: int
    X: float
    Y: float
    XAdv: float
}

type GlyphRun = {
    Face: Face
    FontSize: float
    Glyphs: PositionedGlyph[]
}

let private hasGlyph (face: Face) (codepoint: int) : bool =
    Rbt.Shaper.OpenType.Types.CmapLookup.lookup face.Shaper.Cmap codepoint <> 0

let private layoutCodepoints (face: Face) (fontSize: float) (codepoints: int[]) direction (cursorX: float) =
    let scale = fontSize / Rbt.Text.Engine.unitsPerEm face.Text
    let shaped = Rbt.Shaper.Shaper.shapeCodepoints face.Shaper Rbt.Shaper.Shaper.ShaperConfig.defaults codepoints direction
    let glyphs = Array.zeroCreate<PositionedGlyph> shaped.Glyphs.Length
    let mutable x = cursorX
    for i in 0 .. shaped.Glyphs.Length - 1 do
        let sg = shaped.Glyphs.[i]
        let adv = float sg.XAdvance * scale
        glyphs.[i] <- { GlyphId = sg.GlyphId; X = x + float sg.XOffset * scale; Y = float sg.YOffset * scale; XAdv = adv }
        x <- x + adv
    { Face = face; FontSize = fontSize; Glyphs = glyphs }, cursorX + float shaped.TotalXAdvance * scale

/// Per-glyph fallback: each character from the first face of the chain that has it (or the first
/// face), consecutive characters of one face shaped as one run, in visual order.
let private layoutRuns (faces: Face list) (fontSize: float) (text: string) : GlyphRun list =
    match faces with
    | [] -> []
    | _ when System.String.IsNullOrEmpty text -> []
    | first :: _ ->
        let paragraph = Rbt.Bidi.Algorithm.resolveParagraph text
        let mutable cursorX = 0.0
        let output = ResizeArray<GlyphRun>()
        for visualRun in paragraph.VisualRuns do
            let direction =
                match visualRun.RunDirection with
                | Rbt.Bidi.Types.LTR -> Rbt.Shaper.Shaper.LeftToRight
                | Rbt.Bidi.Types.RTL -> Rbt.Shaper.Shaper.RightToLeft
            let codepoints = ResizeArray<int>()
            let mutable currentFace : Face option = None
            let flush () =
                match currentFace with
                | Some face when codepoints.Count > 0 ->
                    let run, nextX = layoutCodepoints face fontSize (codepoints.ToArray()) direction cursorX
                    cursorX <- nextX
                    output.Add run
                    codepoints.Clear()
                | _ -> codepoints.Clear()
            for ch in visualRun.Characters do
                let face = faces |> List.tryFind (fun f -> hasGlyph f ch.CodePoint) |> Option.defaultValue first
                let sameFace =
                    match currentFace with
                    | Some f -> f.Handle = face.Handle
                    | None -> false
                if not sameFace then
                    flush ()
                    currentFace <- Some face
                codepoints.Add ch.CodePoint
            flush ()
        List.ofSeq output

/// Glyph origins re-placed on a pen threaded across runs, with monospace advances rounded to
/// whole pixels (what hinting does to them; proportional advances stay fractional). An empirical
/// match to Chrome, as in Rbt.Renderer.Text.
let private roundRunAdvances (runs: GlyphRun list) : GlyphRun list =
    let mutable origPen = 0.0
    let mutable newPen = 0.0
    runs |> List.map (fun run ->
        let isMono = run.Face.Monospace
        let glyphs =
            run.Glyphs |> Array.map (fun g ->
                let offset = g.X - origPen
                let adv = if isMono then System.Math.Round(g.XAdv, System.MidpointRounding.AwayFromZero) else g.XAdv
                let placed = { g with X = newPen + offset; XAdv = adv }
                origPen <- origPen + g.XAdv
                newPen <- newPen + adv
                placed)
        { run with Glyphs = glyphs })

/// One face: Rbt.Text.Engine's layout (bidi runs, shaping), advances rounded as above.
let private layoutFace (face: Face) (fontSize: float) (text: string) : GlyphRun list =
    Rbt.Text.Engine.layout face.Text fontSize text
    |> List.map (fun run ->
        { Face = face
          FontSize = run.FontSize
          Glyphs = run.Glyphs |> Array.map (fun g -> { GlyphId = g.GlyphId; X = g.X; Y = g.Y; XAdv = g.XAdv }) })
    |> roundRunAdvances

let private layoutWithFallback (faces: Face list) (fontSize: float) (text: string) : GlyphRun list =
    layoutRuns faces fontSize text |> roundRunAdvances

let private totalAdvance (runs: GlyphRun list) : float =
    runs |> List.sumBy (fun r -> r.Glyphs |> Array.sumBy (fun g -> g.XAdv))

// ---------------------------------------------------------------------------
// What layout and paint ask (the former PaintHost queries)
// ---------------------------------------------------------------------------

let styleWeight (weight: Browser.Style.FontWeight) : int =
    match weight with
    | Browser.Style.Normal -> 400
    | Browser.Style.Bold -> 700
    | Browser.Style.Weight w -> w

let styleItalic (fontStyle: Browser.Style.FontStyle) : bool =
    match fontStyle with
    | Browser.Style.Italic | Browser.Style.Oblique -> true
    | Browser.Style.NormalStyle -> false

/// Text width in the face paint draws it with. A family served as web font subsets is measured
/// over its whole chain, so each glyph's advance comes from the subset that has it.
let measureTextForStyle (style: Browser.Style.Style) (text: string) : float =
    let store = current
    let w = styleWeight style.FontWeight
    let i = styleItalic style.FontStyle
    let fast () =
        match resolveFont store style.FontFamily w i with
        | Some (face, _) -> totalAdvance (layoutFace face style.FontSize text)
        | None -> float text.Length * style.FontSize * 0.6
    if store.WebFontKeys.Count = 0 then fast ()
    else
        let familyHasWebChain family =
            (specKey family w i :: variantSpecs family w i)
            |> List.exists (fun k -> store.WebFontChains.ContainsKey k)
        // The face paint uses is the first family's: a web font further down is only its fallback.
        if effectiveFamilies store style.FontFamily |> List.tryHead |> Option.exists familyHasWebChain then
            match fontChain store style.FontFamily w i with
            | [] -> fast ()
            | chain -> totalAdvance (layoutWithFallback chain style.FontSize text)
        else fast ()

/// Ascender and descender in pixels (descender negative).
let metricsForStyle (style: Browser.Style.Style) : float * float =
    match resolveFont current style.FontFamily (styleWeight style.FontWeight) (styleItalic style.FontStyle) with
    | Some (face, _) ->
        Rbt.Text.Engine.ascender face.Text style.FontSize, Rbt.Text.Engine.descender face.Text style.FontSize
    | None -> style.FontSize * 0.8, style.FontSize * -0.2

/// Per-glyph positions for caret and selection: (x offset, advance, cluster). The offset is the
/// pen plus the glyph's x, which already includes the pen, as the host computed it.
let glyphsForStyle (style: Browser.Style.Style) (text: string) : (float * float * int)[] =
    let estimate () =
        let charWidth = style.FontSize * 0.6
        Array.init text.Length (fun i -> (float i * charWidth, charWidth, i))
    match resolveFont current style.FontFamily (styleWeight style.FontWeight) (styleItalic style.FontStyle) with
    | Some (face, _) ->
        let positions = ResizeArray<float * float * int>()
        let mutable x = 0.0
        for run in layoutFace face style.FontSize text do
            for g in run.Glyphs do
                positions.Add((x + g.X, g.XAdv, positions.Count))
                x <- x + g.XAdv
        if positions.Count = 0 then estimate () else positions.ToArray()
    | None -> estimate ()

/// The host's handle of the face a family list resolves to (tests and diagnostics).
let resolvedFace (families: string list) (weight: int) (italic: bool) : int option =
    resolveFont current families weight italic |> Option.map (fun (face, _) -> face.Handle)

/// A shaped run in one face, with absolute pixel positions for rendering.
type ShapedGlyphRun = {
    /// The host's handle of the face the glyph ids belong to.
    Face: int
    GlyphIds: uint16[]
    Positions: (float * float)[]
    TotalAdvance: float
    /// Bold was requested but only a lighter face exists; the caller should faux-bold.
    SyntheticBold: bool
}

/// Shape `text` in the face the family list resolves to, at (x, y). None with no fonts.
let shapeForRendering (families: string list) (size: float) (weight: int) (italic: bool) (text: string) (x: float) (y: float) : ShapedGlyphRun option =
    if current.Offline then None
    else
        match resolveFont current families weight italic with
        | Some (face, syntheticBold) ->
            let runs = layoutFace face size text
            let ids = ResizeArray<uint16>()
            let positions = ResizeArray<float * float>()
            for run in runs do
                for g in run.Glyphs do
                    ids.Add(uint16 g.GlyphId)
                    positions.Add((x + g.X, y + g.Y))
            Some { Face = face.Handle; GlyphIds = ids.ToArray(); Positions = positions.ToArray()
                   TotalAdvance = totalAdvance runs; SyntheticBold = syntheticBold }
        | None -> None

/// Text drawn with per-glyph fallback over the family list's chain (web font subsets, the
/// resolved face, the default face), at (x, y) as its baseline origin: a DrawGlyphs per face run,
/// drawn again a pixel over when bold is synthesized. With no fonts, FillText in the current font.
let fallbackTextOps (families: string list) (size: float) (weight: int) (italic: bool) (text: string) (x: float) (y: float) : DrawOp.DrawOp list =
    let store = current
    let fillText = [ DrawOp.SetFont(families, size, weight, italic); DrawOp.FillText(text, x, y) ]
    if store.Offline then fillText
    else
        let chain =
            match fontChain store families weight italic with
            | [] -> defaultFace store |> Option.toList
            | c -> c
        if chain.IsEmpty then fillText
        else
            let runs = layoutWithFallback chain size text
            let draw (dx: float) =
                runs |> List.map (fun run ->
                    DrawOp.DrawGlyphs(
                        run.Glyphs |> Array.map (fun g -> uint16 g.GlyphId),
                        run.Glyphs |> Array.map (fun g -> (x + dx + g.X, y + g.Y)),
                        run.Face.Handle, size, weight, italic, text))
            let syntheticBold = resolveFont store families weight italic |> Option.map snd |> Option.defaultValue false
            DrawOp.SetFont(families, size, weight, italic) :: draw 0.0
            @ (if syntheticBold then draw (max 1.0 (size * 0.04)) else [])

// ---------------------------------------------------------------------------
// Deliveries (the host, at the defined points of a frame)
// ---------------------------------------------------------------------------

/// Whether the store still waits for its catalog (the default face).
let catalogPending (store: Store) : bool = store.CatalogPending

/// The catalog: the default face (the font of last resort), if the host has one.
let deliverCatalog (store: Store) (defaultFace: int option) =
    store.CatalogPending <- false
    store.DefaultFace <- defaultFace
    defaultFace |> Option.iter (fun handle -> faceState store handle |> ignore)
    store.Generation <- store.Generation + 1

/// System lookups the host has yet to answer: (key, spec as first written).
let pendingMatches (store: Store) : (string * string) list =
    [ for entry in store.Matches do
        match entry.Value with
        | MatchPending spec -> yield entry.Key, spec
        | Matched _ -> () ]

/// The host's answer to a system lookup. A face it names that the store does not have becomes
/// pending: the host delivers its bytes next.
let deliverMatch (store: Store) (key: string) (answer: SystemMatch) =
    store.Matches.[key] <- Matched answer
    answer.Face |> Option.iter (fun handle -> faceState store handle |> ignore)
    store.Generation <- store.Generation + 1

/// Faces whose bytes the host has yet to deliver.
let pendingFaces (store: Store) : int list =
    [ for entry in store.Faces do
        match entry.Value with
        | FacePending -> yield entry.Key
        | _ -> () ]

/// A face's bytes, parsed here.
let deliverFace (store: Store) (handle: int) (data: byte[]) =
    store.Faces.[handle] <- tryParseFace handle data
    store.Generation <- store.Generation + 1

/// A face the host could not deliver.
let failFace (store: Store) (handle: int) (reason: string) =
    store.Faces.[handle] <- FaceFailed reason
    store.Generation <- store.Generation + 1

/// Register an @font-face web font: its bytes (sfnt, as the host delivers them) under the host's
/// handle. The first face registered for a family/weight/style becomes its face; later ones (the
/// other unicode-range subsets) join its chain for per-glyph fallback. A system answer cached for
/// the family is dropped, so text re-resolves to the web font. False when the bytes do not parse.
let registerWebFont (store: Store) (family: string) (weight: int) (italic: bool) (handle: int) (data: byte[]) : bool =
    let key = specKey family weight italic
    let alreadyPrimary = store.WebFontKeys.Contains key
    match tryParseFace handle data with
    | FaceReady face ->
        store.Faces.[handle] <- FaceReady face
        match store.WebFontChains.TryGetValue key with
        | true, chain -> chain.Add handle
        | _ ->
            let chain = ResizeArray<int>()
            chain.Add handle
            store.WebFontChains.[key] <- chain
        if not alreadyPrimary then
            store.Resolved.[key] <- handle
            store.WebFontKeys.Add key |> ignore
            store.SyntheticBoldKeys.Remove key |> ignore
            // System answers cached for other weights and styles of this family stay cache hits,
            // so the nearest-variant rule would never replace them: drop them.
            let prefix = family.ToLowerInvariant()
            let stale =
                store.Resolved.Keys
                |> Seq.filter (fun k -> not (store.WebFontKeys.Contains k) && (k = prefix || k.StartsWith(prefix + ":")))
                |> List.ofSeq
            for k in stale do
                store.Resolved.Remove k |> ignore
                store.SyntheticBoldKeys.Remove k |> ignore
        store.Generation <- store.Generation + 1
        true
    | _ -> false

/// (registered web font faces, distinct families whose text resolved to a web font)
let webFontStats (store: Store) : int * int = store.WebFontKeys.Count, store.WebFontApplied.Count

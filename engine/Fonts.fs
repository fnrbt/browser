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
/// same family resolution (CSS font matching among a family's web font faces, the system answer,
/// then the next family, then sans-serif, then the default face), the same synthetic bold, the
/// same web font subset chains and per-glyph fallback, and the same rounding of monospace
/// advances.
module Browser.Fonts

open System.Collections.Generic

/// The weight axis of a variable face (fvar 'wght'): the axes, the avar maps and the HVAR
/// advance deltas the engine measures an instance with, and the deltas it computed, by instance
/// weight and then glyph (font units).
type WeightAxis = {
    Axes: Rbt.OpenType.Variation.VariationAxis[]
    Avar: Rbt.OpenType.Variation.AxisSegmentMap[][] option
    Hvar: Rbt.OpenType.Variation.Hvar option
    Deltas: Dictionary<int, Dictionary<int, int>>
}

/// A parsed face. `Handle` is the host's: the same bytes are rasterized under it.
type Face = {
    Handle: int
    Shaper: Rbt.Shaper.Shaper.ParsedFont
    Text: Rbt.Text.Engine.TextFont
    /// One advance dominates (90% of the non-zero glyph widths): advances are rounded.
    Monospace: bool
    /// A variable face with a weight axis: drawn at the requested weight, not at its default
    /// instance (Noto Sans JP's default is Thin).
    Weight: WeightAxis option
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

/// One face's shaping of a run, in font units: independent of the font size, so a run shaped
/// once is scaled to any size with the same arithmetic (`placeRun`) and every measurement is the
/// same whatever was measured before it (Rbt.Text.Engine 0.1.6 rescaled a layout cached at
/// another size, so the last bits depended on what was shaped first).
type UnitRun = {
    Ids: int[]
    Advances: int[]
    XOffsets: int[]
    YOffsets: int[]
}

/// What a family list resolves to at a weight and style, as of one store generation
/// (`resolution`): the face and its synthetic-bold flag, and, computed on first use, the
/// per-glyph fallback chain and whether a measurement takes that chain. Every change to the
/// store that can change an answer moves `Generation`, so an entry of an older generation is
/// never used.
type FontResolution = {
    Families: string list
    Weight: int
    Italic: bool
    Generation: int
    Answer: (Face * bool) option
    /// The web font face key (`webKey`) the answer came from, "" when it is not a web font.
    /// When set, measurement and paint both take that face's subset chain (`fontChain`).
    WebKey: string
    mutable Chain: Face list option
}

/// Per-layout counters for BROWSER_VM_LAYOUT_TRACE; never retained across passes.
type TextWork = {
    mutable Widths: int
    mutable Lookups: int
    mutable Shapes: int
    mutable Segments: int
    mutable LineLayouts: int
    mutable PreservedLineLayouts: int
}

type Store = {
    mutable TraceText: TextWork option
    /// A host with no fonts (the oracle): text is measured by TextMetrics's estimate and painted
    /// as FillText.
    Offline: bool
    mutable CatalogPending: bool
    mutable DefaultFace: int option
    /// fontconfig answers by lower-cased spec ("family", "family:bold:italic").
    Matches: Dictionary<string, MatchState>
    Faces: Dictionary<int, FaceState>
    /// The face a lower-cased system spec resolved to (the former font cache). Web fonts are
    /// not cached here: a family with web font faces is matched among them (`webMatch`).
    Resolved: Dictionary<string, int>
    /// The registered web font faces by `webKey` (family, exact weight, style).
    WebFontKeys: HashSet<string>
    /// Every web font face registered under a `webKey`, in rank order: a family split into
    /// unicode-range subsets (latin, latin-ext, ...) needs all of them for per-glyph fallback.
    WebFontChains: Dictionary<string, ResizeArray<int>>
    /// The registration rank of each face, keyed by (webKey, handle). One file can serve
    /// several variants at different ranks.
    WebFontRanks: Dictionary<string * int, int>
    /// Stylesheet ownership survives deletion of a script FontFace sharing the same handle.
    SheetFontHandles: HashSet<string * int>
    ScriptFontHandles: Dictionary<string * int, int>
    /// The weights and styles registered for each lower-cased web font family, as
    /// weight * 2 + 1 when italic (+ 0 when not): what CSS font matching chooses from.
    WebFontFaces: Dictionary<string, ResizeArray<int>>
    /// Lower-cased families whose text resolved to a web font.
    WebFontApplied: HashSet<string>
    /// Changes whenever a delivery can change a measurement.
    mutable Generation: int
    /// Shaped runs in font units, by face, instance and direction (`shapeInstanceKey`), then
    /// text (`shapeUnits`), and how many there are.
    Shaped: Dictionary<int64, Dictionary<string, UnitRun>>
    mutable ShapedCount: int
    /// Font resolutions, direct-mapped by family list, weight and style (`resolution`).
    Resolutions: FontResolution[]
    /// Cached `'0'` glyph advance / fontSize ratio, stamped with `Generation`.
    ChRatioCache: Dictionary<string, int * float>
}

/// A system face: normal or bold. CSS font matching takes a weight of 600 or more to the
/// next heavier face (bold) when no face of that weight exists, and 500 or less to normal.
let private buildSpec (family: string) (weight: int) (italic: bool) : string =
    let w = if weight >= 600 then ":bold" else ""
    let i = if italic then ":italic" else ""
    family + w + i

/// The key of a web font face: its family, its exact registered weight and its style. Apart from
/// the system specs (`buildSpec`), which know only normal and bold: two web faces of one family
/// on the same side of 700 (a Light 300 and a Medium 500) are different faces.
let private webKey (family: string) (weight: int) (italic: bool) : string =
    family.ToLowerInvariant() + "@" + string weight + (if italic then ":italic" else "")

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
        [ "sans-serif"; "serif"; "monospace"; "Arial"; "Times New Roman"; "Courier New" ] @ declaredFamilies Browser.UserAgentCss.css
        |> List.distinct
    [ for family in families do
        for weight, italic in [ 400, false; 700, false; 400, true; 700, true ] do
            yield buildSpec family weight italic ]

let private resolutionSlots = 256

/// An entry no generation matches: the store's generation starts at 0 and only grows.
let private noResolution : FontResolution =
    { Families = []; Weight = -1; Italic = false; Generation = -1; Answer = None; WebKey = ""; Chain = None }

let private emptyStore (offline: bool) : Store =
    { TraceText = None; Offline = offline; CatalogPending = not offline; DefaultFace = None
      Matches = Dictionary(); Faces = Dictionary(); Resolved = Dictionary()
      WebFontKeys = HashSet(); WebFontChains = Dictionary(); WebFontRanks = Dictionary(); WebFontFaces = Dictionary()
      SheetFontHandles = HashSet(); ScriptFontHandles = Dictionary()
      WebFontApplied = HashSet(); Generation = 0; Shaped = Dictionary(); ShapedCount = 0
      Resolutions = Array.create resolutionSlots noResolution
      ChRatioCache = Dictionary() }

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

// ---------------------------------------------------------------------------
// Variable fonts: the weight axis. One implementation for both sides: the host draws a variable
// face's outlines at the coordinate `weightCoordinate` gives, normalized with `avarMaps`.
// ---------------------------------------------------------------------------

let private be16 (data: byte[]) (at: int) : int = (int data.[at] <<< 8) ||| int data.[at + 1]

let private be32 (data: byte[]) (at: int) : int =
    (int data.[at] <<< 24) ||| (int data.[at + 1] <<< 16) ||| (int data.[at + 2] <<< 8) ||| int data.[at + 3]

/// The offset and length of a table of an sfnt (TrueType, OpenType).
let sfntTable (data: byte[]) (tag: string) : (int * int) option =
    if isNull data || data.Length < 12 then None
    else
        let count = be16 data 4
        let mutable found = None
        let mutable i = 0
        while found.IsNone && i < count && 12 + 16 * i + 16 <= data.Length do
            let entry = 12 + 16 * i
            if char data.[entry] = tag.[0] && char data.[entry + 1] = tag.[1]
               && char data.[entry + 2] = tag.[2] && char data.[entry + 3] = tag.[3] then
                found <- Some (be32 data (entry + 8), be32 data (entry + 12))
            i <- i + 1
        found

/// The avar segment maps, one per axis: majorVersion, minorVersion, reserved, axisCount, then
/// per axis positionMapCount and (fromCoordinate, toCoordinate) F2DOT14 pairs. (Rbt.OpenType
/// 0.1.6 reads axisCount as the first axis's map count, so its maps are wrong.)
let avarMaps (data: byte[]) (axisCount: int) : Rbt.OpenType.Variation.AxisSegmentMap[][] option =
    match sfntTable data "avar" with
    | Some (offset, length) when length >= 8 && be16 data (offset + 6) = axisCount ->
        let f2dot14 (at: int) = float (int16 (be16 data at)) / 16384.0
        let mutable at = offset + 8
        Some (Array.init axisCount (fun _ ->
            let count = be16 data at
            at <- at + 2
            Array.init count (fun _ ->
                let segment : Rbt.OpenType.Variation.AxisSegmentMap = { FromCoord = f2dot14 at; ToCoord = f2dot14 (at + 2) }
                at <- at + 4
                segment)))
    | _ -> None

/// The wght coordinate a variable face is drawn at for a CSS weight: the weight clamped to the
/// axis. None when the face has no weight axis or the coordinate is the default instance's.
let weightCoordinate (axes: Rbt.OpenType.Variation.VariationAxis[]) (weight: int) : float option =
    match axes |> Array.tryFind (fun a -> a.Tag = "wght") with
    | Some axis ->
        let coordinate = max axis.MinValue (min axis.MaxValue (float weight))
        if coordinate = axis.DefaultValue then None else Some coordinate
    | None -> None

let private parseWeightAxis (sfnt: byte[]) : WeightAxis option =
    match sfntTable sfnt "fvar" with
    | Some (offset, _) ->
        let fvar = Rbt.OpenType.Variation.parseFvar (Rbt.OpenType.Binary.R(sfnt, offset))
        if fvar.Axes |> Array.exists (fun a -> a.Tag = "wght") then
            let hvar = sfntTable sfnt "HVAR" |> Option.map (fun (at, _) -> Rbt.OpenType.Variation.parseHvar sfnt at)
            Some { Axes = fvar.Axes; Avar = avarMaps sfnt fvar.Axes.Length; Hvar = hvar; Deltas = Dictionary() }
        else None
    | None -> None

/// The advance delta (font units) of glyph `glyph` at wght `coordinate`, from HVAR. Rounded as
/// Rbt.OpenType's advanceWidthAt rounds; a glyph past the end of the advance map takes its last
/// entry (OpenType: DeltaSetIndexMap).
let private advanceDelta (axis: WeightAxis) (coordinate: float) (glyph: int) : int =
    match axis.Hvar with
    | None -> 0
    | Some hvar ->
        let key = int coordinate
        let deltas =
            match axis.Deltas.TryGetValue key with
            | true, known -> known
            | _ ->
                let created = Dictionary<int, int>()
                axis.Deltas.[key] <- created
                created
        match deltas.TryGetValue glyph with
        | true, delta -> delta
        | _ ->
            let normalized =
                Rbt.OpenType.Variation.normalizeCoords axis.Axes axis.Avar (Map.ofList [ "wght", float key ])
            let outer, inner =
                match hvar.AdvWidthMap with
                | Some map when map.Entries.Length > 0 -> map.Entries.[min glyph (map.Entries.Length - 1)]
                | _ -> (0, glyph)
            let delta =
                int (System.Math.Round(Rbt.OpenType.Variation.getItemDelta hvar.ItemVariationStore normalized outer inner))
            deltas.[glyph] <- delta
            delta

/// Parse font bytes: sfnt (TrueType, OpenType). The host unwraps WOFF and WOFF2 before it
/// delivers them: Rbt.OpenType.Woff decodes through System.IO.Compression streams, which the VM
/// does not have, so the engine would decode them in .NET and fail in the VM.
let private parseFace (handle: int) (sfnt: byte[]) : Face =
    let shaper = Rbt.Shaper.Shaper.parseFont sfnt
    { Handle = handle; Shaper = shaper; Text = Rbt.Text.Engine.createFont shaper; Monospace = isMonospace shaper
      Weight = parseWeightAxis sfnt }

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

let private metricCompatibleGroup = function
    | "arial" | "arimo" | "liberation sans" -> 1
    | "times new roman" | "tinos" | "liberation serif" -> 2
    | "courier new" | "cousine" | "liberation mono" -> 3
    | "cambria" | "caladea" -> 4
    | "calibri" | "carlito" -> 5
    | _ -> 0

let private familyMatchesRequested (requestedLower: string) (returnedFamilies: string list) : bool =
    let requestedGroup = metricCompatibleGroup requestedLower
    returnedFamilies
    |> List.exists (fun f ->
        let returnedLower = f.Trim().ToLowerInvariant()
        returnedLower = requestedLower
        || (requestedGroup <> 0 && metricCompatibleGroup returnedLower = requestedGroup))

let private blinkAlternate = function
    | "helvetica" -> Some "Arial"
    | "arial" -> Some "Helvetica"
    | "times" -> Some "Times New Roman"
    | "times new roman" -> Some "Times"
    | "courier" -> Some "Courier New"
    | "courier new" -> Some "Courier"
    | _ -> None

/// The system answer for `family` checked against metric equivalence when `requireMatch` is true.
/// An unknown spec becomes pending: the host will look it up.
let private systemFaceChecked (store: Store) (family: string) (spec: string) (key: string) (requireMatch: bool) : Lookup =
    match store.Matches.TryGetValue key with
    | true, Matched answer ->
        if not requireMatch || familyMatchesRequested (family.ToLowerInvariant()) answer.Families then
            match answer.Face with
            | None -> Missing
            | Some handle ->
                match faceState store handle with
                | FaceReady face -> Found face
                | FaceFailed _ -> Missing
                | FacePending -> Waiting
        else Missing
    | true, MatchPending _ -> Waiting
    | _ ->
        store.Matches.[key] <- MatchPending spec
        Waiting

let private systemFamilyInstalled (store: Store) (family: string) : bool option =
    let name = family.ToLowerInvariant()
    match store.Matches.TryGetValue name with
    | true, Matched answer -> Some (familyMatchesRequested name answer.Families)
    | true, MatchPending _ -> None
    | _ ->
        store.Matches.[name] <- MatchPending family
        None

/// True when the system really has `family` (direct match, metric-compatible equivalent, or
/// Blink alternate). None while the answer is pending.
let private familyIsInstalled (store: Store) (family: string) : bool option =
    let name = family.ToLowerInvariant()
    if List.contains name genericFamilies then Some true
    else
        match systemFamilyInstalled store family with
        | Some true -> Some true
        | Some false ->
            match blinkAlternate name with
            | Some alt -> systemFamilyInstalled store alt
            | None -> Some false
        | None -> None

let private familyHasWebFont (store: Store) (family: string) : bool =
    store.WebFontFaces.ContainsKey(family.ToLowerInvariant())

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

/// CSS font matching's order of the available weights for a desired one (css-fonts-4, "Font
/// style matching", font-weight): lower is preferred. Desired 400 to 500: the weights from it up
/// to 500 ascending, then those below it descending, then those above 500 ascending. Below 400:
/// those at or below it descending, then those above ascending. Above 500: those at or above it
/// ascending, then those below descending.
let fontWeightPreference (desired: int) (available: int) : int =
    if desired >= 400 && desired <= 500 then
        if available >= desired && available <= 500 then available - desired
        elif available < desired then 1000 + desired - available
        else 2000 + available
    elif desired < 400 then
        if available <= desired then desired - available else 1000 + available
    elif available >= desired then available - desired
    else 1000 + desired - available

/// The web font face CSS font matching picks in `family` for (weight, italic): the requested
/// style if the family has it, the other otherwise, then the nearest weight in that style
/// (`fontWeightPreference`). (its `webKey`, its registered weight); None when the family has no web
/// font face.
let private webMatch (store: Store) (family: string) (weight: int) (italic: bool) : (string * int) option =
    match store.WebFontFaces.TryGetValue(family.ToLowerInvariant()) with
    | true, variants when variants.Count > 0 ->
        let requested = if italic then 1 else 0
        let mutable hasRequested = false
        for k in 0 .. variants.Count - 1 do
            if (variants.[k] &&& 1) = requested then hasRequested <- true
        let style = if hasRequested then requested else 1 - requested
        let mutable best = -1
        let mutable bestScore = System.Int32.MaxValue
        for k in 0 .. variants.Count - 1 do
            let v = variants.[k]
            if (v &&& 1) = style then
                let score = fontWeightPreference weight (v >>> 1)
                if score < bestScore then
                    best <- v
                    bestScore <- score
        let faceWeight = best >>> 1
        Some (webKey family faceWeight (style = 1), faceWeight)
    | _ -> None

/// The ready faces of a web font face's subset chain, in rank order (the first is its face).
let private webChainFaces (store: Store) (key: string) : Face list =
    match store.WebFontChains.TryGetValue key with
    | true, chain -> chain |> Seq.choose (readyFace store) |> List.ofSeq
    | _ -> []

/// Resolve a font-family list and weight/italic to a face, plus a synthetic-bold flag (true when
/// a bold weight was requested but the face CSS matching picked is lighter than 600), and the
/// `webKey` of the face when it is a web font ("" otherwise). A family with web font faces is
/// matched among them only (CSS matches the family first, then style and weight in it); another
/// family takes the system answer. A family whose system answer is pending is passed over until
/// it arrives (the next family, sans-serif or the default face stands in).
let private resolveFontUncached (store: Store) (families: string list) (weight: int) (italic: bool) : (Face * bool) option * string =
    let families = effectiveFamilies store families
    let standIn () = defaultFace store |> Option.map (fun f -> (f, false))
    let trySystem (family: string) (requireMatch: bool) : Lookup =
        let spec = buildSpec family weight italic
        let key = spec.ToLowerInvariant()
        match cachedFace store key with
        | Some face -> Found face
        | None ->
            match systemFaceChecked store family spec key requireMatch with
            | Found face ->
                store.Resolved.[key] <- face.Handle
                Found face
            | status -> status
    let tryFirstSystem candidates =
        let rec loop = function
            | [] -> None
            | (family, requireMatch) :: rest ->
                match trySystem family requireMatch with
                | Found face -> Some (Some (face, false), "")
                | Missing | Waiting -> loop rest
        loop candidates
    let rec tryFamilies fams =
        match fams with
        | [] ->
            match tryFirstSystem [ "Times New Roman", true; "serif", false; "sans-serif", false ] with
            | Some resolved -> resolved
            | None -> standIn (), ""
        | family :: rest ->
            let web =
                webMatch store family weight italic
                |> Option.bind (fun (key, faceWeight) ->
                    webChainFaces store key |> List.tryHead |> Option.map (fun face -> (face, faceWeight, key)))
            match web with
            | Some (face, faceWeight, key) ->
                store.WebFontApplied.Add(family.ToLowerInvariant()) |> ignore
                let hasVarWeight =
                    match face.Weight with
                    | Some axis -> axis.Axes |> Array.exists (fun a -> a.Tag = "wght" && a.MaxValue >= float (min weight 600))
                    | None -> false
                Some (face, (not hasVarWeight) && weight >= 600 && faceWeight < 600), key
            | None ->
                let lower = family.ToLowerInvariant()
                let resolved =
                    match lower with
                    | "sans-serif" -> tryFirstSystem [ "Arial", true; "sans-serif", false ]
                    | "serif" -> tryFirstSystem [ "Times New Roman", true; "serif", false ]
                    | "monospace" -> tryFirstSystem [ "Courier New", true; "monospace", false ]
                    | _ when List.contains lower genericFamilies -> tryFirstSystem [ family, false ]
                    | _ ->
                        match trySystem family true with
                        | Found face -> Some (Some (face, false), "")
                        | Missing ->
                            match blinkAlternate lower with
                            | Some alt -> tryFirstSystem [ alt, true ]
                            | None -> None
                        | Waiting -> None
                match resolved with
                | Some answer -> answer
                | None -> tryFamilies rest
    tryFamilies families

/// The resolution of a family list at (weight, italic) in the store's current generation, from
/// the cache when an entry of this generation holds it. Layout and paint ask the same few
/// family lists for every run of text; resolving one lower-cases and joins spec strings per
/// family and searches the web font keys. A resolution's side effects on the store (a system
/// lookup recorded as pending, an answer cached in `Resolved`, a family marked as resolved to a
/// web font) are those of its first computation; asking again in the same generation repeats
/// them without effect.
let private resolution (store: Store) (families: string list) (weight: int) (italic: bool) : FontResolution =
    let first =
        match families with
        | family :: _ when family.Length > 0 -> family.Length * 31 + int family.[0]
        | _ -> 0
    let index = (first * 37 + (weight / 100) * 2 + (if italic then 1 else 0)) &&& (resolutionSlots - 1)
    let entry = store.Resolutions.[index]
    if entry.Generation = store.Generation && entry.Weight = weight && entry.Italic = italic
       && (obj.ReferenceEquals(entry.Families, families) || entry.Families = families) then
        entry
    else
        let generation = store.Generation
        let resolved, resolvedKey = resolveFontUncached store families weight italic
        let fresh : FontResolution =
            { Families = families; Weight = weight; Italic = italic; Generation = generation
              Answer = resolved; WebKey = resolvedKey; Chain = None }
        store.Resolutions.[index] <- fresh
        fresh

let private resolveFont (store: Store) (families: string list) (weight: int) (italic: bool) : (Face * bool) option =
    (resolution store families weight italic).Answer

/// The per-glyph fallback chain of a resolution: when it resolved to a web font, that face's
/// subset faces (its own first); then the resolved face and the default face, so any glyph
/// missing from every subset still renders. The chain starts with the resolved face, so
/// measurement and paint draw the same face.
let private fontChainUncached (store: Store) (entry: FontResolution) : Face list =
    let webChain = if entry.WebKey = "" then [] else webChainFaces store entry.WebKey
    let fallback =
        match entry.Answer |> Option.map fst, defaultFace store with
        | Some f, Some d -> [ f; d ]
        | Some f, None -> [ f ]
        | None, Some d -> [ d ]
        | None, None -> []
    let webHandles = webChain |> List.map (fun f -> f.Handle)
    webChain @ (fallback |> List.filter (fun f -> not (List.contains f.Handle webHandles)))

let private fontChain (store: Store) (families: string list) (weight: int) (italic: bool) : Face list =
    let entry = resolution store families weight italic
    match entry.Chain with
    | Some chain -> chain
    | None ->
        let chain = fontChainUncached store entry
        entry.Chain <- Some chain
        chain

// ---------------------------------------------------------------------------
// Layout of glyphs (Rbt.Shaper, Rbt.Bidi): text in display order, shaped in font units
// ---------------------------------------------------------------------------

type PositionedGlyph = {
    GlyphId: int
    /// Where the glyph is drawn: the pen plus the glyph's own offset (a mark's attachment).
    X: float
    Y: float
    /// The pen: where the glyph's advance starts (caret and selection).
    Pen: float
    XAdv: float
}

type GlyphRun = {
    Face: Face
    FontSize: float
    Glyphs: PositionedGlyph[]
}

let private hasGlyph (face: Face) (codepoint: int) : bool =
    Rbt.Shaper.OpenType.Types.CmapLookup.lookup face.Shaper.Cmap codepoint <> 0

let private shapedRunLimit = 4096

/// The wght coordinate `face` is drawn at for `weight`, if it is a variable face away from its
/// default instance.
let private faceCoordinate (face: Face) (weight: int) : float option =
    match face.Weight with
    | Some axis -> weightCoordinate axis.Axes weight
    | None -> None

/// The shaping cache's key of a face, instance (the whole-number wght coordinate, if any) and
/// direction: the handle from bit 34, the coordinate in bits 2-33, bit 1 set when there is one,
/// bit 0 right to left. (The key was a string joined from the three and the text at every call.)
let private shapeInstanceKey (face: Face) (coordinate: float option) (rtl: bool) : int64 =
    let instance =
        match coordinate with
        | Some c -> ((int64 (int c) &&& 0xFFFFFFFFL) <<< 2) ||| 2L
        | None -> 0L
    (int64 face.Handle <<< 34) ||| instance ||| (if rtl then 1L else 0L)

let private defaultShaperConfig : Rbt.Shaper.Shaper.ShaperConfig =
    { Features = Some (Set.ofList [
          Rbt.Shaper.OpenType.Types.Features.ccmp
          Rbt.Shaper.OpenType.Types.Features.locl
          Rbt.Shaper.OpenType.Types.Features.rlig
          Rbt.Shaper.OpenType.Types.Features.liga
          Rbt.Shaper.OpenType.Types.Features.clig
          Rbt.Shaper.OpenType.Types.Features.calt
          Rbt.Shaper.OpenType.Types.Features.kern
          Rbt.Shaper.OpenType.Types.Features.mark
          Rbt.Shaper.OpenType.Types.Features.mkmk ])
      Language = None
      Script = None }

/// Shape `codepoints` (in logical order) in `face` at `weight`, in font units, cached per store
/// by face, instance, direction and text.
let private shapeUnits (store: Store) (face: Face) (weight: int) (rtl: bool) (codepoints: int[]) (text: string) : UnitRun =
    let coordinate = faceCoordinate face weight
    let instanceKey = shapeInstanceKey face coordinate rtl
    let byText =
        match store.Shaped.TryGetValue instanceKey with
        | true, known -> known
        | _ ->
            let fresh = Dictionary<string, UnitRun>()
            store.Shaped.[instanceKey] <- fresh
            fresh
    match store.TraceText with Some t -> t.Lookups <- t.Lookups + 1 | None -> ()
    match byText.TryGetValue text with
    | true, known -> known
    | _ ->
        match store.TraceText with Some t -> t.Shapes <- t.Shapes + 1 | None -> ()
        let direction = if rtl then Rbt.Shaper.Shaper.RightToLeft else Rbt.Shaper.Shaper.LeftToRight
        let shaped = Rbt.Shaper.Shaper.shapeCodepoints face.Shaper defaultShaperConfig codepoints direction
        let count = shaped.Glyphs.Length
        let run = {
            Ids = Array.init count (fun i -> shaped.Glyphs.[i].GlyphId)
            Advances =
                Array.init count (fun i ->
                    let g = shaped.Glyphs.[i]
                    match face.Weight, coordinate with
                    | Some axis, Some c -> g.XAdvance + advanceDelta axis c g.GlyphId
                    | _ -> g.XAdvance)
            XOffsets = Array.init count (fun i -> shaped.Glyphs.[i].XOffset)
            YOffsets = Array.init count (fun i -> shaped.Glyphs.[i].YOffset) }
        let byText =
            if store.ShapedCount >= shapedRunLimit then
                store.Shaped.Clear()
                store.ShapedCount <- 0
                let fresh = Dictionary<string, UnitRun>()
                store.Shaped.[instanceKey] <- fresh
                fresh
            else byText
        byText.[text] <- run
        store.ShapedCount <- store.ShapedCount + 1
        run

/// A run in font units placed at `cursorX` (pixels) at `fontSize`: the pen advances in font units
/// and every position is that many units times the scale. The next cursor is returned with it.
let private placeRun (face: Face) (fontSize: float) (units: UnitRun) (cursorX: float) : GlyphRun * float =
    let scale = fontSize / Rbt.Text.Engine.unitsPerEm face.Text
    let glyphs = Array.zeroCreate<PositionedGlyph> units.Ids.Length
    let mutable pen = 0
    for i in 0 .. units.Ids.Length - 1 do
        let penX = cursorX + float pen * scale
        glyphs.[i] <- { GlyphId = units.Ids.[i]; X = cursorX + float (pen + units.XOffsets.[i]) * scale
                        Y = float units.YOffsets.[i] * scale; Pen = penX; XAdv = float units.Advances.[i] * scale }
        pen <- pen + units.Advances.[i]
    { Face = face; FontSize = fontSize; Glyphs = glyphs }, cursorX + float pen * scale

/// Whether `text` may hold right-to-left characters (the blocks TextLayout.toVisualOrder reorders,
/// and anything outside the BMP).
let private mayHoldRtl (text: string) : bool =
    let mutable found = false
    let mutable i = 0
    while not found && i < text.Length do
        let u = int text.[i]
        found <- (u >= 0x0590 && u <= 0x08FF) || (u >= 0xFB1D && u <= 0xFEFC) || (u >= 0xD800 && u <= 0xDFFF)
        i <- i + 1
    found

/// The text's code points, with the UTF-16 index each starts at.
let private codePointsOf (text: string) : int[] * int[] =
    let points = ResizeArray<int>(text.Length)
    let starts = ResizeArray<int>(text.Length)
    let mutable i = 0
    while i < text.Length do
        starts.Add i
        let high = int text.[i]
        let low = if i + 1 < text.Length then int text.[i + 1] else 0
        if high >= 0xD800 && high <= 0xDBFF && low >= 0xDC00 && low <= 0xDFFF then
            points.Add(0x10000 + ((high - 0xD800) <<< 10) + (low - 0xDC00))
            i <- i + 2
        else
            points.Add(int text.[i])
            i <- i + 1
    points.ToArray(), starts.ToArray()

/// The direction segments of text in DISPLAY order, left to right: (first code point, count,
/// right-to-left). Layout hands the engine text it already reordered (TextLayout.toVisualOrder),
/// so an RTL segment's characters stand reversed: shaping reverses them back to logical order and
/// shapes them right to left, which puts the glyphs back in display order. Reordering again here
/// (the Unicode bidi algorithm's visual runs) reversed every right-to-left run a second time.
/// The levels come from the bidi algorithm over the display-order text with a left-to-right
/// paragraph: odd levels are the right-to-left characters and the neutrals between them.
let private directionSegments (text: string) (count: int) : (int * int * bool) list =
    if count = 0 then []
    elif not (mayHoldRtl text) then [ 0, count, false ]
    else
        let levels = (Rbt.Bidi.Algorithm.resolveWith text Rbt.Bidi.Types.ForceLTR).Levels
        let rtlAt i = i < levels.Length && levels.[i] % 2 = 1
        let segments = ResizeArray<int * int * bool>()
        let mutable start = 0
        for i in 1 .. count do
            if i = count || rtlAt i <> rtlAt start then
                segments.Add((start, i - start, rtlAt start))
                start <- i
        List.ofSeq segments

let private symbolFallbackFace (store: Store) : Face option =
    if store.Offline then None
    else
        match cachedFace store "dejavu sans" with
        | Some face -> Some face
        | None ->
            match systemFaceChecked store "DejaVu Sans" "DejaVu Sans" "dejavu sans" true with
            | Found face ->
                store.Resolved.["dejavu sans"] <- face.Handle
                Some face
            | _ -> None

/// Lay out text in display order: each character from the first face of the chain that has it
/// (or the first face), consecutive characters of one face and direction shaped as one run, left
/// to right.
let private layoutRuns (store: Store) (faces: Face list) (fontSize: float) (weight: int) (text: string) : GlyphRun list =
    match faces with
    | [] -> []
    | _ when System.String.IsNullOrEmpty text -> []
    | first :: _ ->
        let points, starts = codePointsOf text
        let mutable cursorX = 0.0
        let output = ResizeArray<GlyphRun>()
        let shapePiece (face: Face) (from: int) (count: int) (rtl: bool) =
            if count > 0 then
                let finish = if from + count < starts.Length then starts.[from + count] else text.Length
                let piece = text.Substring(starts.[from], finish - starts.[from])
                let codepoints = Array.sub points from count
                let logical = if rtl then Array.rev codepoints else codepoints
                let run, nextX = placeRun face fontSize (shapeUnits store face weight rtl logical piece) cursorX
                cursorX <- nextX
                output.Add run
        for (segmentStart, segmentCount, rtl) in directionSegments text points.Length do
            let mutable pieceStart = segmentStart
            let mutable pieceFace : Face option = None
            for i in segmentStart .. segmentStart + segmentCount - 1 do
                let face =
                    match faces |> List.tryFind (fun f -> hasGlyph f points.[i]) with
                    | Some f -> f
                    | None ->
                        match symbolFallbackFace store with
                        | Some sym when hasGlyph sym points.[i] -> sym
                        | _ -> first
                match pieceFace with
                | Some f when f.Handle = face.Handle -> ()
                | Some f ->
                    shapePiece f pieceStart (i - pieceStart) rtl
                    pieceStart <- i
                    pieceFace <- Some face
                | None -> pieceFace <- Some face
            match pieceFace with
            | Some f -> shapePiece f pieceStart (segmentStart + segmentCount - pieceStart) rtl
            | None -> ()
        List.ofSeq output

/// Glyph origins re-placed on a pen threaded across runs, with monospace advances rounded to
/// whole pixels (what hinting does to them; proportional advances stay fractional). An empirical
/// match to Chrome, as in Rbt.Renderer.Text.
let private roundRunAdvances (runs: GlyphRun list) : GlyphRun list =
    let mutable newPen = 0.0
    runs |> List.map (fun run ->
        let isMono = run.Face.Monospace
        let glyphs =
            run.Glyphs |> Array.map (fun g ->
                let offset = g.X - g.Pen
                let adv = if isMono then System.Math.Round(g.XAdv, System.MidpointRounding.AwayFromZero) else g.XAdv
                let placed = { g with X = newPen + offset; Pen = newPen; XAdv = adv }
                newPen <- newPen + adv
                placed)
        { run with Glyphs = glyphs })

/// One face (no per-glyph fallback), advances rounded as above.
let private layoutFace (store: Store) (face: Face) (fontSize: float) (weight: int) (text: string) : GlyphRun list =
    layoutRuns store [ face ] fontSize weight text |> roundRunAdvances

let private layoutWithFallback (store: Store) (faces: Face list) (fontSize: float) (weight: int) (text: string) : GlyphRun list =
    layoutRuns store faces fontSize weight text |> roundRunAdvances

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

/// The weight a resolved face is drawn at: the request, or the regular weight when bold is
/// synthesized over a lighter face (a variable face is not also moved along its weight axis).
let private drawWeight (weight: int) (syntheticBold: bool) : int =
    if syntheticBold then 400 else weight

/// Text width in the face paint draws it with. A family served as web font subsets is measured
/// over its whole chain, so each glyph's advance comes from the subset that has it.
let measureTextForStyle (style: Browser.Style.Style) (text: string) : float =
    let store = current
    match store.TraceText with Some t -> t.Widths <- t.Widths + 1 | None -> ()
    let w = styleWeight style.FontWeight
    let i = styleItalic style.FontStyle
    let fast () =
        match resolveFont store style.FontFamily w i with
        | Some (face, synthetic) -> totalAdvance (layoutFace store face style.FontSize (drawWeight w synthetic) text)
        | None -> float text.Length * style.FontSize * 0.6
    if store.WebFontKeys.Count = 0 then fast ()
    else
        let entry = resolution store style.FontFamily w i
        // Resolved to a web font: measured over the chain paint draws (`fallbackTextOps`).
        if entry.WebKey = "" then fast ()
        else
            let synthetic = entry.Answer |> Option.exists snd
            match fontChain store style.FontFamily w i with
            | [] -> fast ()
            | chain -> totalAdvance (layoutWithFallback store chain style.FontSize (drawWeight w synthetic) text)

/// CSS `ch` unit ratio (advance of `'0'` divided by font size) for the resolved font chain.
let chRatioForFont (families: string list) (fontSize: float) (weight: Browser.Style.FontWeight) (fontStyle: Browser.Style.FontStyle) : float =
    if fontSize <= 0.0 then 0.5
    else
        let store = current
        let w = styleWeight weight
        let i = styleItalic fontStyle
        let key = sprintf "%s|%d|%d|%b" (String.concat "," families) (int (round (fontSize * 16.0))) w i
        match store.ChRatioCache.TryGetValue key with
        | true, (gen, ratio) when gen = store.Generation -> ratio
        | _ ->
            let synthetic =
                resolveFont store families w i |> Option.map snd |> Option.defaultValue false
            let faces =
                if store.WebFontKeys.Count > 0 then fontChain store families w i
                else resolveFont store families w i |> Option.map (fst >> List.singleton) |> Option.defaultValue []
            let ratio =
                match faces |> List.tryFind (fun f -> hasGlyph f 0x30) with
                | Some face ->
                    let adv = totalAdvance (layoutFace store face fontSize (drawWeight w synthetic) "0")
                    if adv > 0.0 then adv / fontSize else 0.5
                | None -> 0.5
            if store.ChRatioCache.Count >= 4096 then store.ChRatioCache.Clear()
            store.ChRatioCache.[key] <- (store.Generation, ratio)
            ratio

/// Ascender and descender in pixels (descender negative).
let metricsForStyle (style: Browser.Style.Style) : float * float =
    match resolveFont current style.FontFamily (styleWeight style.FontWeight) (styleItalic style.FontStyle) with
    | Some (face, _) ->
        Rbt.Text.Engine.ascender face.Text style.FontSize, Rbt.Text.Engine.descender face.Text style.FontSize
    | None -> style.FontSize * 0.8, style.FontSize * -0.2

/// Per-glyph positions for caret and selection: (x offset, advance, cluster). The offset is the
/// glyph's pen: where its advance starts (a glyph's drawing position adds its own offset to the
/// pen, so adding the pen to it again, as the host once did, counted the pen twice).
let glyphsForStyle (style: Browser.Style.Style) (text: string) : (float * float * int)[] =
    let estimate () =
        let charWidth = style.FontSize * 0.6
        Array.init text.Length (fun i -> (float i * charWidth, charWidth, i))
    let weight = styleWeight style.FontWeight
    match resolveFont current style.FontFamily weight (styleItalic style.FontStyle) with
    | Some (face, synthetic) ->
        let positions = ResizeArray<float * float * int>()
        for run in layoutFace current face style.FontSize (drawWeight weight synthetic) text do
            for g in run.Glyphs do
                positions.Add((g.Pen, g.XAdv, positions.Count))
        if positions.Count = 0 then estimate () else positions.ToArray()
    | None -> estimate ()

/// The host's handle of the face a family list resolves to (tests and diagnostics).
let resolvedFace (families: string list) (weight: int) (italic: bool) : int option =
    resolveFont current families weight italic |> Option.map (fun (face, _) -> face.Handle)

/// A shaped run in one face, with absolute pixel positions for rendering.
type ShapedGlyphRun = {
    /// The host's handle of the face the glyph ids belong to.
    Face: int
    /// The weight the face is drawn at (a variable face's wght: `weightCoordinate`).
    Weight: int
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
            let drawn = drawWeight weight syntheticBold
            let runs = layoutFace current face size drawn text
            let singleFace =
                match runs with
                | [] -> Some face.Handle
                | firstRun :: restRuns ->
                    if restRuns |> List.forall (fun r -> r.Face.Handle = firstRun.Face.Handle) then
                        Some firstRun.Face.Handle
                    else None
            match singleFace with
            | None -> None
            | Some resolvedHandle ->
                let ids = ResizeArray<uint16>()
                let positions = ResizeArray<float * float>()
                for run in runs do
                    for g in run.Glyphs do
                        ids.Add(uint16 g.GlyphId)
                        positions.Add((x + g.X, y + g.Y))
                Some { Face = resolvedHandle; Weight = drawn; GlyphIds = ids.ToArray(); Positions = positions.ToArray()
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
            let syntheticBold = resolveFont store families weight italic |> Option.map snd |> Option.defaultValue false
            let drawn = drawWeight weight syntheticBold
            let runs = layoutWithFallback store chain size drawn text
            let draw (dx: float) =
                runs |> List.map (fun run ->
                    DrawOp.DrawGlyphs(
                        run.Glyphs |> Array.map (fun g -> uint16 g.GlyphId),
                        run.Glyphs |> Array.map (fun g -> (x + dx + g.X, y + g.Y)),
                        run.Face.Handle, size, drawn, italic, text))
            DrawOp.SetFont(families, size, weight, italic) :: draw 0.0
            @ (if syntheticBold then draw (max 1.0 (size * 0.04)) else [])

// ---------------------------------------------------------------------------
// Deliveries (the host, at the defined points of a frame)
// ---------------------------------------------------------------------------

/// Whether the store still waits for its catalog (the default face).
let catalogPending (store: Store) : bool = store.CatalogPending

/// Work discovered by layout and paint is consumed when preparing the next frame.
let hasPending (store: Store) =
    store.CatalogPending
    || (store.Matches |> Seq.exists (fun entry -> match entry.Value with MatchPending _ -> true | _ -> false))
    || (store.Faces |> Seq.exists (fun entry -> match entry.Value with FacePending -> true | _ -> false))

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
let deliverMatchChanged (store: Store) (key: string) (answer: SystemMatch) : bool =
    store.Matches.[key] <- Matched answer
    let colon = key.IndexOf(':')
    let fam = if colon >= 0 then key.Substring(0, colon) else key
    let isGeneric = List.contains fam genericFamilies
    let matched = isGeneric || familyMatchesRequested fam answer.Families
    let hasFace = matched && answer.Face.IsSome
    if hasFace then
        answer.Face |> Option.iter (fun handle -> faceState store handle |> ignore)
    let mayChange =
        hasFace
        || (colon < 0 && matched)
        || (not matched && (blinkAlternate fam).IsSome)
    if mayChange then
        store.Generation <- store.Generation + 1
    mayChange

let deliverMatch (store: Store) (key: string) (answer: SystemMatch) =
    deliverMatchChanged store key answer |> ignore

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

/// Decode a delivered font without making the face available to CSS matching.
let prepareWebFont (store: Store) (handle: int) (data: byte[]) =
    match store.Faces.TryGetValue handle with
    | true, FaceReady _ -> true
    | _ ->
        let state = tryParseFace handle data
        store.Faces.[handle] <- state
        match state with FaceReady _ -> true | _ -> false

let private removeFontIndex (entries: ResizeArray<int>) value =
    let mutable i = 0
    while i < entries.Count && entries.[i] <> value do i <- i + 1
    if i < entries.Count then entries.RemoveAt i

let private linkWebFont (store: Store) (rank: int) (family: string) (weight: int) (italic: bool) (handle: int) =
    let key = webKey family weight italic
    let id = key, handle
    let chain =
        match store.WebFontChains.TryGetValue key with
        | true, chain -> chain
        | _ ->
            let chain = ResizeArray<int>()
            store.WebFontChains.[key] <- chain
            chain
    match store.WebFontRanks.TryGetValue id with
    | true, existing when existing = rank -> false
    | _ ->
        removeFontIndex chain handle
        store.WebFontRanks.[id] <- rank
        let mutable at = chain.Count
        while at > 0 && store.WebFontRanks.[(key, chain.[at - 1])] > rank do at <- at - 1
        chain.Insert(at, handle)
        if store.WebFontKeys.Add key then
            let name = family.ToLowerInvariant()
            let variants =
                match store.WebFontFaces.TryGetValue name with
                | true, variants -> variants
                | _ ->
                    let variants = ResizeArray<int>()
                    store.WebFontFaces.[name] <- variants
                    variants
            variants.Add(weight * 2 + (if italic then 1 else 0))
        store.Generation <- store.Generation + 1
        true

let addScriptFont (store: Store) (family: string) (weight: int) (italic: bool) (handle: int) =
    let id = webKey family weight italic, handle
    match store.ScriptFontHandles.TryGetValue id with
    | true, count -> store.ScriptFontHandles.[id] <- count + 1; false
    | _ ->
        store.ScriptFontHandles.[id] <- 1
        if store.SheetFontHandles.Contains id then false
        else linkWebFont store System.Int32.MaxValue family weight italic handle

let removeScriptFont (store: Store) (family: string) (weight: int) (italic: bool) (handle: int) =
    let key = webKey family weight italic
    let id = key, handle
    match store.ScriptFontHandles.TryGetValue id with
    | true, count when count > 1 -> store.ScriptFontHandles.[id] <- count - 1; false
    | true, _ ->
        store.ScriptFontHandles.Remove id |> ignore
        if store.SheetFontHandles.Contains id then false
        else
            store.WebFontRanks.Remove id |> ignore
            let chain = store.WebFontChains.[key]
            removeFontIndex chain handle
            if chain.Count = 0 then
                store.WebFontChains.Remove key |> ignore
                store.WebFontKeys.Remove key |> ignore
                let name = family.ToLowerInvariant()
                let variants = store.WebFontFaces.[name]
                removeFontIndex variants (weight * 2 + (if italic then 1 else 0))
                if variants.Count = 0 then store.WebFontFaces.Remove name |> ignore
            store.Generation <- store.Generation + 1
            true
    | _ -> false

/// Register an @font-face web font: its bytes (sfnt, as the host delivers them) under the host's
/// handle, at `rank` in registration order (Cascade.webFontLoads). The faces of a family, exact
/// weight and style form a chain in rank order (faces that arrive in any order, as background
/// loads do, still take their places); the first is that weight and style's face, the others
/// (the other unicode-range subsets) its per-glyph fallback. Text in the family is matched among
/// its registered weights and styles (`webMatch`) from the next resolution on: the generation
/// moves. False when the bytes do not parse.
let registerWebFontAt (store: Store) (rank: int) (family: string) (weight: int) (italic: bool) (handle: int) (data: byte[]) : bool =
    let weight = max 1 (min 1000 weight)
    if prepareWebFont store handle data then
        let id = webKey family weight italic, handle
        store.SheetFontHandles.Add id |> ignore
        linkWebFont store rank family weight italic handle |> ignore
        true
    else false

/// Register a web font after every face registered so far (tests, single faces).
let registerWebFont (store: Store) (family: string) (weight: int) (italic: bool) (handle: int) (data: byte[]) : bool =
    registerWebFontAt store System.Int32.MaxValue family weight italic handle data

/// (registered web font faces, distinct families whose text resolved to a web font)
let webFontStats (store: Store) : int * int = store.WebFontKeys.Count, store.WebFontApplied.Count

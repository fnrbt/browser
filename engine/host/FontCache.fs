/// The host's side of fonts (docs/ARCHITECTURE-BOUNDARY.md, "Fonts and text cross as bytes and
/// glyph runs"): system font discovery (fontconfig and the file system), the face registry (a
/// handle per font file or web font, its bytes, and the Rbt.Renderer face raster draws it with),
/// and the delivery of answers and bytes into the engine's Browser.Fonts store. Font selection,
/// measurement and shaping are the engine's (engine/Fonts.fs); the display list names a face by
/// the handle this registry gave it.
module Browser.FontCache

open System.Collections.Generic

type private Entry = {
    Bytes: byte[]
    Font: Rbt.Renderer.Text.FontData
}

let private registryLock = obj ()
let private faces = Dictionary<int, Entry>()
let private pathHandles = Dictionary<string, int option>()
let mutable private nextHandle = 1

let private fontDebug = System.Environment.GetEnvironmentVariable("BROWSER_FONT_DEBUG") = "1"
let private fdbg (msg: string) = if fontDebug then eprintfn "[fontdbg] %s" msg

let private add (bytes: byte[]) (font: Rbt.Renderer.Text.FontData) : int =
    lock registryLock (fun () ->
        let handle = nextHandle
        nextHandle <- nextHandle + 1
        faces.[handle] <- { Bytes = bytes; Font = font }
        handle)

/// The handle of a font file, loaded once per path; None when it does not load. A bitmap font
/// (PCF) has no handle: the engine shapes outline fonts only.
let faceForPath (path: string) : int option =
    match lock registryLock (fun () -> match pathHandles.TryGetValue path with | true, h -> Some h | _ -> None) with
    | Some known -> known
    | None ->
        let handle =
            try
                let bytes = System.IO.File.ReadAllBytes path
                let font = Rbt.Renderer.Text.loadFontFile path
                if Rbt.Renderer.Text.isBitmapFont font then None
                else Some (add bytes font)
            with ex ->
                fdbg (sprintf "face %s failed to load: %s" path ex.Message)
                None
        lock registryLock (fun () -> pathHandles.[path] <- handle)
        handle

/// A handle for web font bytes, unwrapped from WOFF or WOFF2 here (decoding, like an image's:
/// WOFF2 needs Brotli, which the VM does not have), so the handle's bytes are the sfnt both
/// sides read. None when they do not load (logged, as before).
let faceForBytes (family: string) (bytes: byte[]) : int option =
    try
        let sfnt =
            if Rbt.OpenType.Woff.isWoff bytes then Rbt.OpenType.Woff.decodeWoff bytes
            elif Rbt.OpenType.Woff.isWoff2 bytes then Rbt.OpenType.Woff.decodeWoff2 bytes
            else bytes
        Some (add sfnt (Rbt.Renderer.Text.loadFont sfnt))
    with ex ->
        eprintfn "[font-face] Failed to load %s: %s" family ex.Message
        None

/// The bytes behind a handle.
let bytesOf (handle: int) : byte[] option =
    lock registryLock (fun () -> match faces.TryGetValue handle with | true, e -> Some e.Bytes | _ -> None)

/// The renderer's face for a handle.
let fontData (handle: int) : Rbt.Renderer.Text.FontData option =
    lock registryLock (fun () -> match faces.TryGetValue handle with | true, e -> Some e.Font | _ -> None)

// ---------------------------------------------------------------------------
// Variable faces drawn away from their default instance
// ---------------------------------------------------------------------------

/// Per (handle, wght): the face's Rbt.OpenType font with the avar maps read right
/// (Browser.Fonts.avarMaps), cached weight coordinate map, and unitsPerEm, or None
/// when the weight leaves the face at its default instance.
let private instances = System.Collections.Concurrent.ConcurrentDictionary<struct (int * int), (Rbt.OpenType.Font.Font * Map<string, float> * float) option>()
let private instanceOutlines = System.Collections.Concurrent.ConcurrentDictionary<struct (int * int * int), Rbt.Renderer.Types.PathSeg list>()

let private instanceOf (handle: int) (weight: int) : (Rbt.OpenType.Font.Font * Map<string, float> * float) option =
    instances.GetOrAdd(struct (handle, weight), fun _ ->
        match fontData handle |> Option.bind Rbt.Renderer.Text.tryOpenTypeFont with
        | Some font ->
            match font.Variation with
            | Some variation ->
                match Browser.Fonts.weightCoordinate variation.Fvar.Axes weight with
                | Some coordinate ->
                    let avar = Browser.Fonts.avarMaps font.Data variation.Fvar.Axes.Length
                    let coords = Map.ofList [ "wght", coordinate ]
                    let upem = float font.Head.UnitsPerEm
                    Some ({ font with Variation = Some { variation with Avar = avar } }, coords, upem)
                | None -> None
            | None -> None
        | None -> None)

let private rendererOutline font glyph coords =
    [ for cmd in Rbt.OpenType.Font.outlineAt font glyph coords do
        match cmd with
        | Rbt.OpenType.Outline.MoveTo (x, y) -> yield Rbt.Renderer.Types.MoveTo (Rbt.Renderer.Types.vec2 x (-y))
        | Rbt.OpenType.Outline.LineTo (x, y) -> yield Rbt.Renderer.Types.LineTo (Rbt.Renderer.Types.vec2 x (-y))
        | Rbt.OpenType.Outline.QuadTo (cx, cy, x, y) ->
            yield Rbt.Renderer.Types.QuadTo (Rbt.Renderer.Types.vec2 cx (-cy), Rbt.Renderer.Types.vec2 x (-y))
        | Rbt.OpenType.Outline.CubicTo (cx1, cy1, cx2, cy2, x, y) ->
            yield Rbt.Renderer.Types.CubicTo (Rbt.Renderer.Types.vec2 cx1 (-cy1), Rbt.Renderer.Types.vec2 cx2 (-cy2), Rbt.Renderer.Types.vec2 x (-y))
        | Rbt.OpenType.Outline.Close -> yield Rbt.Renderer.Types.Close ]

/// The unitsPerEm and outlines of a variable face drawn at a CSS weight, without
/// re-acquiring registryLock or re-allocating coords maps per DrawGlyphs op.
let tryInstanceInfo (handle: int) (weight: int) : (float * (int -> Rbt.Renderer.Types.PathSeg list)) option =
    match instanceOf handle weight with
    | Some (font, coords, upem) ->
        Some (upem, fun glyph ->
            instanceOutlines.GetOrAdd(struct (handle, weight, glyph), fun _ -> rendererOutline font glyph coords))
    | None -> None

/// The outlines of a variable face drawn at a CSS weight (the display list's DrawGlyphs weight):
/// glyph id -> path in font units, y down, at the face's wght coordinate
/// (Browser.Fonts.weightCoordinate, the instance the engine measured). None when the face is not
/// variable or the weight is its default instance: the renderer draws it as it is (Rbt.Renderer
/// 0.1.4 draws a variable face's default instance only; Noto Sans JP's is Thin).
let instanceOutline (handle: int) (weight: int) : (int -> Rbt.Renderer.Types.PathSeg list) option =
    tryInstanceInfo handle weight |> Option.map snd

let defaultOutline handle =
    fontData handle |> Option.bind Rbt.Renderer.Text.tryOpenTypeFont
    |> Option.map (fun font glyph -> rendererOutline font glyph Map.empty)

/// Units per em of a face (instance outlines are in font units).
let unitsPerEm (handle: int) : float =
    match fontData handle |> Option.bind Rbt.Renderer.Text.tryOpenTypeFont with
    | Some font -> float font.Head.UnitsPerEm
    | None -> 1000.0

let private defaultFontSearchPaths = [
    System.IO.Path.Combine(System.AppContext.BaseDirectory, "NotoSans-Regular.ttf")
    "NotoSans-Regular.ttf"
    "../rbt-renderer/NotoSans-Regular.ttf"
    "../../rbt-renderer/NotoSans-Regular.ttf"
    "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf"
    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"
    "/usr/share/fonts/TTF/DejaVuSans.ttf"
]

/// The font of last resort: the first of the search paths that exists.
let defaultFace () : int option =
    defaultFontSearchPaths |> List.tryFind System.IO.File.Exists |> Option.bind faceForPath

/// The renderer's default face (FillText and DrawTextShadow, text without glyph runs).
let defaultFontData () : Rbt.Renderer.Text.FontData option = defaultFace () |> Option.bind fontData

let private matches = Dictionary<string, Browser.Fonts.SystemMatch>()

/// What fc-match prints for a spec: the file it picks, then its families ("" when it fails).
let private fcMatchOutput (spec: string) : string =
    try
        let psi = System.Diagnostics.ProcessStartInfo("fc-match")
        psi.ArgumentList.Add("--format=%{file}\\n%{family}")
        psi.ArgumentList.Add("--")
        psi.ArgumentList.Add(spec)
        psi.RedirectStandardOutput <- true
        psi.UseShellExecute <- false
        psi.CreateNoWindow <- true
        use p = System.Diagnostics.Process.Start(psi)
        let output = p.StandardOutput.ReadToEnd()
        p.WaitForExit(1000) |> ignore
        output
    with _ -> ""


/// The answer for a spec from fc-match's output (the face loads here), remembered.
let private recordMatch (spec: string) (key: string) (output: string) : Browser.Fonts.SystemMatch =
    let answer =
        try
            let newline = output.IndexOf('\n')
            let file, families =
                if newline < 0 then output.Trim(), ""
                else output.Substring(0, newline).Trim(), output.Substring(newline + 1).Trim()
            let face =
                if file.Length > 0 && System.IO.File.Exists file then faceForPath file else None
            Browser.Fonts.makeSystemMatch face
                (if families = "" then [] else families.Split(',') |> Array.map (fun f -> f.Trim()) |> List.ofArray)
        with _ -> Browser.Fonts.makeSystemMatch None []
    fdbg (sprintf "fc-match %s -> %A" spec answer)
    matches.[key] <- answer
    answer

/// Register faces in request order so parallel fontconfig probes cannot reorder
/// handles. Serialize fills across documents; only this gate owns the match cache.
let private matchGate = obj ()
let private probeOptions = System.Threading.Tasks.ParallelOptions(MaxDegreeOfParallelism = min 4 System.Environment.ProcessorCount)
let systemMatches (specs: string[]) : Browser.Fonts.SystemMatch[] =
    lock matchGate (fun () ->
        let keys = specs |> Array.map (fun spec -> spec.ToLowerInvariant())
        let seen = HashSet<string>()
        let missing = [| for i = 0 to specs.Length - 1 do
                             if not (matches.ContainsKey keys.[i]) && seen.Add(keys.[i]) then yield i |]
        if missing.Length = 1 then
            let i = missing.[0]
            recordMatch specs.[i] keys.[i] (fcMatchOutput specs.[i]) |> ignore
        elif missing.Length > 1 then
            let outputs = Array.zeroCreate missing.Length
            System.Threading.Tasks.Parallel.For(0, missing.Length, probeOptions, fun j ->
                outputs.[j] <- fcMatchOutput specs.[missing.[j]]) |> ignore
            for j = 0 to missing.Length - 1 do
                let i = missing.[j]
                recordMatch specs.[i] keys.[i] outputs.[j] |> ignore
        keys |> Array.map (fun key -> matches.[key]))

let private webFontQueue = System.Collections.Concurrent.ConcurrentQueue<int * string * int * bool * int>()

/// A web font loaded on another thread: registered with the installed store at the next settle,
/// at its rank in the sheet's load order (Browser.Cascade.webFontLoads).
let queueWebFont (rank: int) (family: string) (weight: int) (italic: bool) (bytes: byte[]) =
    match faceForBytes family bytes with
    | Some handle -> webFontQueue.Enqueue((rank, family, weight, italic, handle))
    | None -> ()

/// Deliver the catalog, the system answers and the face bytes the store waits for, and the web
/// fonts loaded since the last settle. True when something arrived.
let settle (store: Browser.Fonts.Store) : bool =
    if store.Offline then false
    else
        let mutable delivered = false
        if Browser.Fonts.catalogPending store then
            Browser.Fonts.deliverCatalog store (defaultFace ())
            delivered <- true
        let mutable queued = Unchecked.defaultof<int * string * int * bool * int>
        while webFontQueue.TryDequeue(&queued) do
            let rank, family, weight, italic, handle = queued
            match bytesOf handle with
            | Some bytes ->
                if Browser.Fonts.registerWebFontAt store rank family weight italic handle bytes then delivered <- true
            | None -> ()
        let pending = Browser.Fonts.pendingMatches store
        if not pending.IsEmpty then
            let requests = List.toArray pending
            let answers = systemMatches (Array.map snd requests)
            Array.iteri (fun i (key, _) -> Browser.Fonts.deliverMatch store key answers.[i]) requests
            delivered <- true
        for handle in Browser.Fonts.pendingFaces store do
            match bytesOf handle with
            | Some bytes -> Browser.Fonts.deliverFace store handle bytes
            | None -> Browser.Fonts.failFace store handle "no such face"
            delivered <- true
        delivered

/// Register a web font with the installed store now (a defined point: tests, synchronous loads).
let registerWebFont (family: string) (weight: int) (italic: bool) (bytes: byte[]) =
    match faceForBytes family bytes with
    | Some handle ->
        match bytesOf handle with
        | Some sfnt -> Browser.Fonts.registerWebFont (Browser.Fonts.installed ()) family weight italic handle sfnt |> ignore
        | None -> ()
    | None -> ()

/// A fresh store for the .NET engine, its catalog delivered: the default face and the system
/// answers for the generic and user-agent families.
let installStore () =
    let store = Browser.Fonts.create ()
    Browser.Fonts.install store
    settle store |> ignore

/// Forget every font the engine resolved or registered (a new store; the handles stay).
let clearCache () = installStore ()

/// The renderer's face for a family list, as the engine resolves it (tests).
let getFontForRendering (families: string list) (weight: int) (italic: bool) : Rbt.Renderer.Text.FontData option =
    Browser.Fonts.resolvedFace families weight italic |> Option.bind fontData

/// (registered web font faces, distinct families actually applied to text)
let getWebFontStats () : int * int = Browser.Fonts.webFontStats (Browser.Fonts.installed ())

/// The host's side of fonts (docs/ARCHITECTURE-BOUNDARY.md, "Fonts and text cross as bytes and
/// glyph runs"): system font discovery (fontconfig and the file system), the face registry (a
/// handle per font file or web font, its bytes, and the Rbt.Renderer face raster draws it with),
/// and the delivery of answers and bytes into the engine's Browser.Fonts store. Font selection,
/// measurement and shaping are the engine's (engine/Fonts.fs); the display list names a face by
/// the handle this registry gave it.
module Browser.FontCache

open System.Collections.Generic
open System.Runtime.InteropServices

/// Direct libfontconfig.so.1 P/Invoke bindings matching `fc-match --format=%{file}\n%{family}`.
module private FcNative =
    [<Literal>]
    let private FcMatchPattern = 0
    [<Literal>]
    let private FcResultMatch = 0

    [<DllImport("libfontconfig.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint FcInitLoadConfigAndFonts()

    [<DllImport("libfontconfig.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint FcNameParse([<MarshalAs(UnmanagedType.LPUTF8Str)>] string name)

    [<DllImport("libfontconfig.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern int FcConfigSubstitute(nativeint config, nativeint p, int kind)

    [<DllImport("libfontconfig.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern void FcDefaultSubstitute(nativeint p)

    [<DllImport("libfontconfig.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint FcFontMatch(nativeint config, nativeint p, int& result)

    [<DllImport("libfontconfig.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern int FcPatternGetString(nativeint p, [<MarshalAs(UnmanagedType.LPUTF8Str)>] string objName, int n, nativeint& s)

    [<DllImport("libfontconfig.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern void FcPatternDestroy(nativeint p)

    let private nativeLock = obj ()
    let mutable private nativeDisabled = false
    let private config = lazy (FcInitLoadConfigAndFonts ())

    let tryMatchOutput (spec: string) : string option =
        if nativeDisabled then None
        else
            try
                lock nativeLock (fun () ->
                    if nativeDisabled then None
                    else
                        let cfg = config.Value
                        if cfg = 0n then
                            nativeDisabled <- true
                            None
                        else
                            let pat = FcNameParse(spec)
                            if pat = 0n then None
                            else
                                try
                                    FcConfigSubstitute(cfg, pat, FcMatchPattern) |> ignore
                                    FcDefaultSubstitute(pat)
                                    let mutable result = 0
                                    let matched = FcFontMatch(cfg, pat, &result)
                                    if matched = 0n then None
                                    else
                                        try
                                            if result <> FcResultMatch then None
                                            else
                                                let mutable strPtr = 0n
                                                let file =
                                                    if FcPatternGetString(matched, "file", 0, &strPtr) = FcResultMatch && strPtr <> 0n then
                                                        let s = Marshal.PtrToStringUTF8(strPtr)
                                                        if isNull s then "" else s
                                                    else ""
                                                let families = ResizeArray<string>()
                                                let mutable idx = 0
                                                let mutable more = true
                                                while more do
                                                    let mutable famPtr = 0n
                                                    if FcPatternGetString(matched, "family", idx, &famPtr) = FcResultMatch && famPtr <> 0n then
                                                        let f = Marshal.PtrToStringUTF8(famPtr)
                                                        if not (isNull f) then families.Add(f)
                                                        idx <- idx + 1
                                                    else
                                                        more <- false
                                                let famStr =
                                                    if families.Count = 0 then ""
                                                    elif families.Count = 1 then families.[0]
                                                    else System.String.Join(",", families)
                                                Some (file + "\n" + famStr)
                                        finally
                                            FcPatternDestroy(matched)
                                finally
                                    FcPatternDestroy(pat))
            with
            | :? System.DllNotFoundException
            | :? System.EntryPointNotFoundException
            | :? System.TypeLoadException ->
                nativeDisabled <- true
                None
            | _ -> None

type private Entry = {
    Bytes: byte[]
    Font: Rbt.Renderer.Text.FontData
}

let private registryLock = obj ()
let private faces = Dictionary<int, Entry>()
let private systemHandles = HashSet<int>()
let private pathHandles = Dictionary<string, int option>()
let mutable private nextHandle = 1

let private fontDebug = System.Environment.GetEnvironmentVariable("BROWSER_FONT_DEBUG") = "1"
let private fdbg (msg: string) = if fontDebug then eprintfn "[fontdbg] %s" msg

let private addWithKind (isSystem: bool) (bytes: byte[]) (font: Rbt.Renderer.Text.FontData) : int =
    lock registryLock (fun () ->
        let handle = nextHandle
        nextHandle <- nextHandle + 1
        faces.[handle] <- { Bytes = bytes; Font = font }
        if isSystem then systemHandles.Add handle |> ignore
        handle)

let private add (bytes: byte[]) (font: Rbt.Renderer.Text.FontData) : int =
    addWithKind false bytes font

let isSystemFace (handle: int) : bool =
    lock registryLock (fun () -> systemHandles.Contains handle)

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
                else Some (addWithKind true bytes font)
            with ex ->
                fdbg (sprintf "face %s failed to load: %s" path ex.Message)
                None
        lock registryLock (fun () -> pathHandles.[path] <- handle)
        handle

let private readU16BE (bytes: byte[]) (offset: int) : uint16 =
    (uint16 bytes.[offset] <<< 8) ||| uint16 bytes.[offset + 1]

let private readU32BE (bytes: byte[]) (offset: int) : uint32 =
    (uint32 bytes.[offset] <<< 24)
    ||| (uint32 bytes.[offset + 1] <<< 16)
    ||| (uint32 bytes.[offset + 2] <<< 8)
    ||| uint32 bytes.[offset + 3]

let private readUIntBase128 (bytes: byte[]) (pos: byref<int>) : bool =
    let mutable ok = false
    let mutable accum = 0u
    let mutable i = 0
    let mutable stop = false
    while i < 5 && not stop do
        if pos >= bytes.Length then
            stop <- true
        else
            let b = bytes.[pos]
            pos <- pos + 1
            if i = 0 && b = 0x80uy then
                stop <- true
            elif (accum &&& 0xFE000000u) <> 0u then
                stop <- true
            else
                accum <- (accum <<< 7) ||| uint32 (b &&& 0x7Fuy)
                if (b &&& 0x80uy) = 0uy then
                    ok <- true
                    stop <- true
        i <- i + 1
    ok

let private validateWoff (bytes: byte[]) : Result<unit, string> =
    if bytes.Length < 44 then Error "WOFF header truncated"
    else
        let length = readU32BE bytes 8
        let numTables = int (readU16BE bytes 12)
        if length < 44u || uint64 length > uint64 bytes.Length then
            Error (sprintf "WOFF length %u out of range (buffer=%d)" length bytes.Length)
        elif numTables <= 0 then
            Error "WOFF has zero tables"
        elif int64 44 + int64 numTables * 20L > int64 bytes.Length then
            Error (sprintf "WOFF table directory (%d tables) exceeds buffer (%d)" numTables bytes.Length)
        else
            let mutable err : string option = None
            let mutable i = 0
            while err.IsNone && i < numTables do
                let entryOff = 44 + i * 20
                let offset = readU32BE bytes (entryOff + 4)
                let compLength = readU32BE bytes (entryOff + 8)
                if uint64 offset + uint64 compLength > uint64 bytes.Length then
                    err <- Some (sprintf "WOFF table %d (%u+%u) exceeds buffer (%d)" i offset compLength bytes.Length)
                i <- i + 1
            match err with
            | Some msg -> Error msg
            | None -> Ok ()

let private validateWoff2 (bytes: byte[]) : Result<unit, string> =
    if bytes.Length < 48 then Error "WOFF2 header truncated"
    else
        let length = readU32BE bytes 8
        let numTables = int (readU16BE bytes 12)
        let totalSfntSize = readU32BE bytes 16
        let totalCompressedSize = readU32BE bytes 20
        if length < 48u || uint64 length > uint64 bytes.Length then
            Error (sprintf "WOFF2 length %u out of range (buffer=%d)" length bytes.Length)
        elif numTables <= 0 then
            Error "WOFF2 has zero tables"
        elif totalSfntSize <= 12u then
            Error (sprintf "WOFF2 totalSfntSize %u too small" totalSfntSize)
        elif uint64 totalCompressedSize > uint64 (bytes.Length - 48) then
            Error (sprintf "WOFF2 compressed stream %u exceeds buffer (%d)" totalCompressedSize bytes.Length)
        else
            let mutable pos = 48
            let mutable err : string option = None
            let mutable i = 0
            while err.IsNone && i < numTables do
                if pos >= bytes.Length then
                    err <- Some (sprintf "WOFF2 table directory truncated at table %d/%d" i numTables)
                else
                    let flags = bytes.[pos]
                    pos <- pos + 1
                    let tagIdx = int (flags &&& 0x3Fuy)
                    let transformVersion = int ((flags >>> 6) &&& 0x03uy)
                    let mutable isGlyfOrLoca = (tagIdx = 10 || tagIdx = 11)
                    if tagIdx = 63 then
                        if pos + 4 > bytes.Length then
                            err <- Some (sprintf "WOFF2 custom tag truncated at table %d" i)
                        else
                            let t0, t1, t2, t3 = bytes.[pos], bytes.[pos + 1], bytes.[pos + 2], bytes.[pos + 3]
                            pos <- pos + 4
                            isGlyfOrLoca <-
                                (t0 = byte 'g' && t1 = byte 'l' && t2 = byte 'y' && t3 = byte 'f')
                                || (t0 = byte 'l' && t1 = byte 'o' && t2 = byte 'c' && t3 = byte 'a')
                    if err.IsNone then
                        if not (readUIntBase128 bytes &pos) then
                            err <- Some (sprintf "WOFF2 invalid origLength at table %d" i)
                        else
                            let hasTransformLen =
                                if isGlyfOrLoca then transformVersion <> 3
                                else transformVersion <> 0
                            if hasTransformLen && not (readUIntBase128 bytes &pos) then
                                err <- Some (sprintf "WOFF2 invalid transformLength at table %d" i)
                i <- i + 1
            match err with
            | Some msg -> Error msg
            | None ->
                if uint64 pos + uint64 totalCompressedSize > uint64 bytes.Length then
                    Error (sprintf "WOFF2 compressed stream (%d+%u) exceeds buffer (%d)" pos totalCompressedSize bytes.Length)
                else
                    Ok ()

/// A handle for web font bytes, unwrapped from WOFF or WOFF2 here (decoding, like an image's:
/// WOFF2 needs Brotli, which the VM does not have), so the handle's bytes are the sfnt both
/// sides read. None when they do not load (logged under BROWSER_FONT_DEBUG=1).
let faceForBytes (family: string) (bytes: byte[]) : int option =
    try
        let validated =
            if Rbt.OpenType.Woff.isWoff bytes then
                match validateWoff bytes with
                | Ok () -> Ok (Rbt.OpenType.Woff.decodeWoff bytes)
                | Error reason -> Error reason
            elif Rbt.OpenType.Woff.isWoff2 bytes then
                match validateWoff2 bytes with
                | Ok () -> Ok (Rbt.OpenType.Woff.decodeWoff2 bytes)
                | Error reason -> Error reason
            else
                Ok bytes
        match validated with
        | Ok sfnt -> Some (add sfnt (Rbt.Renderer.Text.loadFont sfnt))
        | Error reason ->
            fdbg (sprintf "[font-face] Skipping malformed %s: %s" family reason)
            None
    with ex ->
        fdbg (sprintf "[font-face] Failed to load %s: %s" family ex.Message)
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

/// Resolve a variable font once per face. Sizes that clamp to the same optical
/// coordinate share both their variation map and their unscaled outlines.
let private variableFaces = System.Collections.Concurrent.ConcurrentDictionary<int, (Rbt.OpenType.Font.Font * Rbt.OpenType.Variation.VariationAxis[] * Rbt.OpenType.Variation.VariationAxis option) option>()
let private instances = System.Collections.Concurrent.ConcurrentDictionary<struct (int * int * float), Map<string, float>>()
let private instanceOutlines = System.Collections.Concurrent.ConcurrentDictionary<struct (int * int * float * int), Rbt.Renderer.Types.PathSeg list>()

let private variableFace handle =
    variableFaces.GetOrAdd(handle, fun h ->
        match fontData h |> Option.bind Rbt.Renderer.Text.tryOpenTypeFont with
        | Some font ->
            match font.Variation with
            | Some variation ->
                let axes = variation.Fvar.Axes
                let avar = Browser.Fonts.avarMaps font.Data axes.Length
                let optical = axes |> Array.tryFind (fun a -> a.Tag = "opsz")
                Some ({ font with Variation = Some { variation with Avar = avar } }, axes, optical)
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

/// Draw at the same weight and optical size that supplied the HVAR advances.
let tryInstanceInfo (handle: int) (weight: int) (fontSize: float) =
    match variableFace handle with
    | None -> None
    | Some (font, axes, optical) ->
        let w = Browser.Fonts.weightCoordinate axes weight
        let o = Browser.Fonts.opticalCoordinate optical fontSize
        if w.IsNone && o.IsNone then None
        else
            let size = defaultArg o 0.0
            let key = struct (handle, weight, size)
            let coords =
                match instances.TryGetValue key with
                | true, cached -> cached
                | _ ->
                    let values =
                        [ match w with Some v -> yield "wght", v | None -> ()
                          match o with Some v -> yield "opsz", v | None -> () ]
                    instances.GetOrAdd(key, Map.ofList values)
            Some (float font.Head.UnitsPerEm, fun glyph ->
                instanceOutlines.GetOrAdd(struct (handle, weight, size, glyph), fun _ -> rendererOutline font glyph coords))

let instanceOutline handle weight fontSize =
    tryInstanceInfo handle weight fontSize |> Option.map snd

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
            let output =
                match FcNative.tryMatchOutput specs.[i] with
                | Some s -> s
                | None -> fcMatchOutput specs.[i]
            recordMatch specs.[i] keys.[i] output |> ignore
        elif missing.Length > 1 then
            let outputs = Array.zeroCreate<string> missing.Length
            let fallbacks = ResizeArray<int>()
            for j = 0 to missing.Length - 1 do
                match FcNative.tryMatchOutput specs.[missing.[j]] with
                | Some s -> outputs.[j] <- s
                | None -> fallbacks.Add j
            if fallbacks.Count = 1 then
                let j = fallbacks.[0]
                outputs.[j] <- fcMatchOutput specs.[missing.[j]]
            elif fallbacks.Count > 1 then
                let fbArr = fallbacks.ToArray()
                System.Threading.Tasks.Parallel.For(0, fbArr.Length, probeOptions, fun k ->
                    let j = fbArr.[k]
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

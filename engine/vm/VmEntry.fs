/// The engine's entry point in the VM. Not part of engine/Engine.fsproj: the FCS front-end
/// compiles this file after the corpus, at build time, into the VM engine's runtime snapshot
/// (app/App.fsproj, target EngineSnapshot; app/src/EngineVm.fs). Inputs and outputs are host
/// buffer chains, the VM boundary's bytes-by-handle: the `Native` functions below are compiler
/// intrinsics for the host's buffer primitives (no .NET body).
module Browser.VmEntry

module Native =
    /// The length in bytes of a host buffer chain.
    let hostBufferLength (chain: int) : int = failwith "offline compiler intrinsic"
    /// `length` bytes of a host buffer chain from `offset`, as a new array (one host copy; past
    /// the chain's end the array is zero).
    let hostBufferBytes (chain: int) (offset: int) (length: int) : byte[] = failwith "offline compiler intrinsic"
    /// `count` UTF-16LE code units of a host buffer chain from byte `offset`, as a new string
    /// (one host copy; past the chain's end remaining units are zero).
    let hostBufferUtf16 (chain: int) (offset: int) (count: int) : string = failwith "offline compiler intrinsic"
    /// `byteLength` UTF-8 bytes of a host buffer chain from byte `offset`, decoded directly into
    /// a new VM string (replacement-character semantics matching `VmWire.decodeUtf8`).
    let hostBufferUtf8 (chain: int) (offset: int) (byteLength: int) : string = failwith "offline compiler intrinsic"
    /// Starts a host buffer (UTF-8); returns the builder.
    let hostBuilderBegin () : int = failwith "offline compiler intrinsic"
    /// Appends a UTF-16 code unit to a host buffer being built.
    let hostBuilderCodeUnit (builder: int) (codeUnit: int) : int = failwith "offline compiler intrinsic"
    /// Ends a host buffer; returns its chain.
    let hostBuilderCommit (builder: int) : int = failwith "offline compiler intrinsic"
    let hostBuilderAbort (builder: int) : int = failwith "offline compiler intrinsic"
    /// Appends one raw byte to a host buffer being built.
    let hostBuilderByte (builder: int) (value: int) : int = failwith "offline compiler intrinsic"
    /// Appends the first `count` bytes of `bytes` to a host buffer being built (one host copy);
    /// returns 0 when the builder refuses them.
    let hostBuilderBytes (builder: int) (bytes: byte[]) (count: int) : int = failwith "offline compiler intrinsic"
    /// Releases a response chain after its contents have been consumed.
    let hostBufferRelease (chain: int) : int = failwith "offline compiler intrinsic"
    /// Consumes a request chain and returns a response chain. The host does not enter the VM.
    let hostQuery (chain: int) : int = failwith "offline compiler intrinsic"
    /// Records an engine attribution timestamp directly on the host without framing a query.
    let hostMark (id: int) : unit = failwith "offline compiler intrinsic"
    /// Returns byte length of a published system font in SharedFontShm, or -1 if unavailable.
    let hostFontShmLength (handle: int) : int = failwith "offline compiler intrinsic"
    /// Returns `length` bytes of a published system font from SharedFontShm starting at `offset` (one host copy).
    let hostFontShmBytes (handle: int) (offset: int) (length: int) : byte[] = failwith "offline compiler intrinsic"
    /// Persistent traced state owned by the current VM world, not an F# module global.
    let loadDocumentState<'a> () : 'a option = failwith "offline compiler intrinsic"
    let storeDocumentState<'a> (state: 'a option) : unit = failwith "offline compiler intrinsic"

/// `--engine-diff` runs this operation in a fresh world, since it installs its own
/// offline font and resource hosts. The request is viewport width, height, HTML and
/// linked CSS; the result is a host chain containing the canonical display-list text.
let private renderStaticOracle (input: Browser.VmWire.Reader) : int =
    let text =
        try
            Browser.StaticRender.installOracleHost ()
            let width = float (Browser.VmWire.readInt input)
            let height = float (Browser.VmWire.readInt input)
            let html = Browser.VmWire.readString input
            let css = Browser.VmWire.readString input
            Browser.StaticRender.toText (Browser.StaticRender.renderDocument html css width height)
        with ex -> "!exception " + ex.Message
    let builder = Native.hostBuilderBegin ()
    for c in text do
        Native.hostBuilderCodeUnit builder (int c) |> ignore
    Native.hostBuilderCommit builder

// Production document protocol. The document lives in the traced world root.
module private DocumentRuntime =
    open Browser
    open Browser.VmWire

    let reader chain =
        let length = Native.hostBufferLength chain
        let mutable position = 0
        if length <= 65536 then
            let bytes = Native.hostBufferBytes chain 0 length
            { Reader.Byte = fun () ->
                if position >= length then failwith "Truncated VM wire message"
                let b = int bytes.[position]
                position <- position + 1
                b
              Reader.Remaining = fun () -> length - position
              Reader.ReadBytes = fun count ->
                if count < 0 || count > length - position then failwith "Truncated VM wire message"
                let slice = Array.zeroCreate<byte> count
                if count > 0 then
                    Array.blit bytes position slice 0 count
                    position <- position + count
                slice
              Reader.ReadString = fun count ->
                if count < 0 || count * 2 > length - position then failwith "Truncated VM wire message"
                let s =
                    if count = 0 then ""
                    elif count >= 64 then Native.hostBufferUtf16 chain position count
                    else readUtf16FromBytes bytes position count
                position <- position + count * 2
                s }
        else
            let mutable winStart = 0
            let mutable winLen = 0
            let mutable winBuf : byte[] = [||]
            let ensureWindow () =
                if position < winStart || position >= winStart + winLen then
                    let chunk = min 4096 (length - position)
                    winBuf <- Native.hostBufferBytes chain position chunk
                    winStart <- position
                    winLen <- chunk
            { Reader.Byte = fun () ->
                if position >= length then failwith "Truncated VM wire message"
                ensureWindow ()
                let b = int winBuf.[position - winStart]
                position <- position + 1
                b
              Reader.Remaining = fun () -> length - position
              Reader.ReadBytes = fun count ->
                if count < 0 || count > length - position then failwith "Truncated VM wire message"
                if count = 0 then [||]
                elif position >= winStart && position + count <= winStart + winLen then
                    let slice = Array.zeroCreate<byte> count
                    Array.blit winBuf (position - winStart) slice 0 count
                    position <- position + count
                    slice
                else
                    let slice = Native.hostBufferBytes chain position count
                    position <- position + count
                    slice
              Reader.ReadString = fun count ->
                if count < 0 || count * 2 > length - position then failwith "Truncated VM wire message"
                let s =
                    if count = 0 then ""
                    else Native.hostBufferUtf16 chain position count
                position <- position + count * 2
                s }

    /// Decode a UTF-8 slice from `chain.[offset .. offset + byteLen - 1]` without staging a
    /// full VM byte[] copy via the `hostBufferUtf8` intrinsic.
    let decodeUtf8Slice chain offset byteLen =
        if byteLen <= 0 then ""
        else Native.hostBufferUtf8 chain offset byteLen

    /// Input reader for `EngineInputChainId`: avoids eagerly copying Open HTML bytes into a VM
    /// `byte[]` before `hostBufferUtf8`/`hostBufferUtf16` decodes directly into a VM string.
    /// Uses single-element arrays so no closure captures mutable `int`/`bool` locals.
    let readerForInput chain =
        let length = Native.hostBufferLength chain
        let pos : int[] = [| 0 |]
        let winStart : int[] = [| 0 |]
        let winLen : int[] = [| 0 |]
        let winBuf : byte[][] = [| [||] |]
        let winSize = if length <= 1024 then max 1 length else 256
        let ensureWindow () =
            let p = pos.[0]
            if p < winStart.[0] || p >= winStart.[0] + winLen.[0] then
                let chunk = min winSize (length - p)
                winBuf.[0] <- Native.hostBufferBytes chain p chunk
                winStart.[0] <- p
                winLen.[0] <- chunk
        let r =
            { Reader.Byte = fun () ->
                let p = pos.[0]
                if p >= length then failwith "Truncated VM wire message"
                ensureWindow ()
                let b = int winBuf.[0].[p - winStart.[0]]
                pos.[0] <- p + 1
                b
              Reader.Remaining = fun () -> length - pos.[0]
              Reader.ReadBytes = fun count ->
                let p = pos.[0]
                if count < 0 || count > length - p then failwith "Truncated VM wire message"
                if count = 0 then [||]
                elif p >= winStart.[0] && p + count <= winStart.[0] + winLen.[0] then
                    let slice = Array.zeroCreate<byte> count
                    Array.blit winBuf.[0] (p - winStart.[0]) slice 0 count
                    pos.[0] <- p + count
                    slice
                else
                    let slice = Native.hostBufferBytes chain p count
                    pos.[0] <- p + count
                    slice
              Reader.ReadString = fun count ->
                let p = pos.[0]
                if count < 0 || count * 2 > length - p then failwith "Truncated VM wire message"
                let s =
                    if count = 0 then ""
                    else Native.hostBufferUtf16 chain p count
                pos.[0] <- p + count * 2
                s }
        let readUtf8Slice byteLen =
            let p = pos.[0]
            if byteLen < 0 || byteLen > length - p then failwith "Truncated VM wire message"
            let s = if byteLen = 0 then "" else decodeUtf8Slice chain p byteLen
            pos.[0] <- p + byteLen
            s
        let readUtf16ByteSlice byteLen =
            let p = pos.[0]
            if byteLen < 0 || byteLen > length - p then failwith "Truncated VM wire message"
            if (byteLen &&& 1) <> 0 then failwith "Odd UTF-16LE HTML byte length"
            let s = if byteLen = 0 then "" else Native.hostBufferUtf16 chain p (byteLen / 2)
            pos.[0] <- p + byteLen
            s
        r, readUtf8Slice, readUtf16ByteSlice

    /// Reuse one VM byte block; each flush crosses to the host exactly once.
    let writer builder capacity =
        let output = createWriter capacity System.Int32.MaxValue
                         (fun buffer count ->
                             if Native.hostBuilderBytes builder buffer count = 0 then
                                 failwith "VM buffer builder failed")
        output, (fun () -> flushWriter output)

    let query writeRequest readResponse =
        let builder = Native.hostBuilderBegin ()
        if builder <= 0 then failwith "VM buffer builder unavailable"
        let request =
            try
                let w, flush = writer builder 256
                writeRequest w
                flush ()
                Native.hostBuilderCommit builder
            with _ ->
                Native.hostBuilderAbort builder |> ignore
                reraise ()
        if request <= 0 then failwith "VM request buffer unavailable"
        let response = Native.hostQuery request
        if response <= 0 then failwith "VM host query failed"
        try readResponse (reader response)
        finally Native.hostBufferRelease response |> ignore

    let mutable private paintEpoch = 0L
    let bumpPaintEpoch () = paintEpoch <- paintEpoch + 1L

    let mutable private cmdBufBuilder : Browser.VmWire.CmdBufBuilder option = None

    let getCmdBufBuilder () =
        match cmdBufBuilder with
        | Some b -> b
        | None ->
            let b = Browser.VmWire.createCmdBufBuilder ()
            cmdBufBuilder <- Some b
            b

    type private LastFramePaint = {
        Root: IncrementalLayout.MLayoutBox
        Selection: Browser.Selection.SelectionRange option
        InnerScroll: Map<int, float * float>
        TopLayer: (int * Browser.Style.Style option) list
        Width: float
        Height: float
        Scale: float
        Epoch: int64
        FontGeneration: int
        BandIdx: int
        PaintedMinY: float
        PaintedMaxY: float
        TotalW: float
        TotalH: float
        Background: DrawOp.Color
        HasTimeAnim: bool
        HasScrollAnim: bool
        AnimNow: float
        AnimOverrides: Map<MutableDom.NodeId, Style.Style>
        CssAnimRemainingMs: float
    }

    let mutable private lastFramePaint : LastFramePaint option = None

    let mutable private lastPatchDepth = 0
    [<Literal>]
    let private maxPatchDepth = 16

    let mutable private lastKeyframesSheet : CssParser.StyleSheet option = None
    let mutable private lastKeyframes : Map<string, (float * CssParser.Declaration list) list> = Map.empty
    let mutable private animStartTimes : Map<int, Map<string, float>> = Map.empty

    let mutable private mediaQueryCacheKey : (float * float * Cascade.MediaEnvironment) option = None
    let private mediaQueryCache = System.Collections.Generic.Dictionary<string, bool>()
    let private webFontAnswers = System.Collections.Generic.Dictionary<string, VmDocument.FontAnswer>()

    let resetPaintCache () =
        paintEpoch <- 0L
        lastFramePaint <- None
        lastPatchDepth <- 0
        lastKeyframesSheet <- None
        lastKeyframes <- Map.empty
        animStartTimes <- Map.empty
        mediaQueryCacheKey <- None
        mediaQueryCache.Clear()
        webFontAnswers.Clear()

    let flushCanvases store =
        try
            let flushGl = JsInterop.get (JsInterop.globalThis()) "__browserFlushWebGl"
            if JsInterop.isCallable flushGl then
                JsInterop.invoke flushGl (JsInterop.undefined()) (JsInterop.newArray 0) |> ignore
        with _ -> ()
        try
            let flushGpu = JsInterop.get (JsInterop.globalThis()) "__browserFlushWebGpu"
            if JsInterop.isCallable flushGpu then
                JsInterop.invoke flushGpu (JsInterop.undefined()) (JsInterop.newArray 0) |> ignore
        with _ -> ()
        let maxBatchBytes = 4 * 1024 * 1024
        let opBytes = function
            | CanvasBacking.BitmapOp.Paint(_, _, _, _, _, CanvasBacking.Drawing.PutImageData(_, _, _, _, _, _, _, _, pixels)) -> pixels.Length + 64
            | CanvasBacking.BitmapOp.Paint(_, _, _, _, _, CanvasBacking.Drawing.PutImageDataShm(_, _, _, _, _, _, _, _, _, _)) -> 64
            | _ -> 256
        let pendingOps = CanvasBacking.takePending store
        if not pendingOps.IsEmpty then bumpPaintEpoch ()
        let rec send batch count bytes remaining =
            match remaining with
            | op :: rest when count = 0 || (count < 128 && bytes + opBytes op <= maxBatchBytes) ->
                send (op :: batch) (count + 1) (bytes + opBytes op) rest
            | _ when count > 0 ->
                let finalBatch = remaining.IsEmpty
                query
                    (fun w ->
                        w.Byte CanvasWire.QueryTag
                        Browser.VmWire.writeBool w finalBatch
                        CanvasWire.writeOps w (List.rev batch))
                    (fun r ->
                        match r.Byte() with
                        | 9 -> ()
                        | 2 -> failwith (readString r)
                        | _ -> failwith "Invalid canvas raster reply")
                send [] 0 0 remaining
            | _ -> ()
        send [] 0 0 pendingOps

    let readCanvasPixels store id w h sx sy sw sh : byte[] =
        flushCanvases store
        query
            (fun writer ->
                writer.Byte CanvasWire.ReadPixelsTag
                writeInt writer id; writeInt writer w; writeInt writer h
                writeInt writer sx; writeInt writer sy; writeInt writer sw; writeInt writer sh)
            (fun r ->
                match r.Byte () with
                | 10 ->
                    let chain = readInt r
                    try Native.hostBufferBytes chain 0 (Native.hostBufferLength chain)
                    finally Native.hostBufferRelease chain |> ignore
                | 2 -> failwith (readString r)
                | _ -> failwith "Invalid canvas read pixels reply")

    let canvasToDataUrl store id w h mimeType : string =
        flushCanvases store
        query
            (fun writer ->
                writer.Byte CanvasWire.ToDataUrlTag
                writeInt writer id; writeInt writer w; writeInt writer h
                writeString writer mimeType)
            (fun r ->
                match r.Byte () with
                | 1 -> readString r
                | 2 -> failwith (readString r)
                | _ -> failwith "Invalid canvas data URL reply")

    /// One diagnostic snapshot, no page text or attribute values. Preorder
    /// preserves anonymous boxes, repeated node IDs and child ordering.
    let captureScrollbar full narrow (work: System.Collections.Generic.Dictionary<int,int>) =
        query (fun w ->
            w.Byte 203
            let rec tree (b: IncrementalLayout.MLayoutBox) =
                writeInt w b.nodeId
                writeString w b.tag
                writeFloat w b.x
                writeFloat w b.y
                writeFloat w b.width
                writeFloat w b.height
                writeInt w b.children.Length
                List.iter tree b.children
            tree full
            tree narrow
            writeInt w work.Count
            for KeyValue(id, n) in work do writeInt w id; writeInt w n) (fun r -> r.Byte () |> ignore)

    let failure r = readString r
    /// A cost-attribution timestamp (app/src/EngineAttribution.fs). The host answers it locally
    /// and it has no effect on the document; ids: 1 resources settled, 8 layout start,
    /// 10 cached layout reused, 2 laid out, 3 painted, 9 readiness checked,
    /// 4 serialized; 5-6 input phases, 7 entered.
    let mark (id: int) = Native.hostMark id
    let textQuery tag url =
        query (fun w -> w.Byte tag; writeString w url) (fun r ->
            match r.Byte () with
            | 1 -> Ok (readString r)
            | 2 -> Error (failure r)
            | _ -> failwith "Unexpected text query response")

    /// URL resolution, in the VM: the URL Standard parser (engine/WhatwgUrl.fs) the host's
    /// resolver also uses; no host query.
    let resolve (baseUrl: string) (url: string) =
        if baseUrl.Trim() = "" then url else WhatwgUrl.resolveOrKeep baseUrl url

    /// A component of the document's URL (1 href, 2 protocol, 3 host, 4 hostname, 5 port,
    /// 6 pathname, 7 search, 8 hash, 9 origin, 10 origin domain), by the URL Standard (engine/WhatwgUrl.fs, the
    /// parser of the URL binding), in the VM.
    let private urlComponent (url: string) part =
        match WhatwgUrl.parse url None with
        | None -> ""
        | Some r ->
            match part with
            | 2 -> WhatwgUrl.getProtocol r
            | 3 -> WhatwgUrl.getHost r
            | 4 -> WhatwgUrl.getHostname r
            | 5 -> WhatwgUrl.getPort r
            | 6 -> WhatwgUrl.getPathname r
            | 7 -> WhatwgUrl.getSearch r
            | 8 -> WhatwgUrl.getHash r
            | 9 -> WhatwgUrl.origin r
            | 10 ->
                // A blob URL can have a tuple origin despite having no hostname
                // of its own. Opaque origins serialize as "null" and have no domain.
                match WhatwgUrl.parse (WhatwgUrl.origin r) None with
                | Some origin -> WhatwgUrl.getHostname origin
                | None -> ""
            | _ -> ""

    let locationComponent (doc: VmDocument.Document) part =
        if part = 1 then doc.Url
        elif part < 2 || part > 10 then ""
        else
            // Cached per URL (VmDocument.updateUrl clears it).
            let parts =
                match doc.LocationParts with
                | Some parts -> parts
                | None ->
                    let parts = Array.create 9 None
                    doc.LocationParts <- Some parts
                    parts
            let slot = part - 2
            match parts.[slot] with
            | Some value -> value
            | None ->
                let value = urlComponent doc.Url part
                parts.[slot] <- Some value
                value

    let matchMedia queryText width height =
        let env = Cascade.getMediaEnvironment ()
        let cacheHit =
            match mediaQueryCacheKey with
            | Some (cw, ch, cenv) when cw = width && ch = height && cenv = env -> true
            | _ -> false
        if not cacheHit then
            mediaQueryCacheKey <- Some (width, height, env)
            mediaQueryCache.Clear()
        match mediaQueryCache.TryGetValue queryText with
        | true, cached -> cached
        | _ ->
            let matched = Cascade.evaluateMediaQuery queryText width height
            if mediaQueryCache.Count < 1024 then
                mediaQueryCache.[queryText] <- matched
            matched

    let private invalidateDocCookieCache () =
        match Native.loadDocumentState<VmDocument.Document> () with
        | Some doc -> doc.CachedCookie <- None
        | None -> ()

    /// Decode a transferred UTF-8 chain directly from host buffer segments via `hostBufferUtf8`
    /// on RBT (zero VM byte[] staging copy / per-byte closure even above 256 KiB).
    let utf8 chain =
        let len = Native.hostBufferLength chain
        decodeUtf8Slice chain 0 len

    let fetch url =
        query (fun w -> w.Byte 2; writeString w url) (fun r ->
            match r.Byte () with
            | 2 -> Error (failure r)
            | 10 ->
                invalidateDocCookieCache ()
                let chain = readInt r
                if chain < 0 then Error "Missing fetched data"
                elif chain = 0 then Ok ("", readString r)
                else
                    try
                        let effective = readString r
                        Ok (utf8 chain, effective)
                    finally Native.hostBufferRelease chain |> ignore
            | _ -> failwith "Unexpected fetch response")
    /// Register a bounded group of CSS links without transferring their bodies. Query 2
    /// consumes each result on the existing stylesheet processing path.
    let prefetchSheets urls =
        query (fun w ->
            w.Byte 22
            writeInt w (List.length urls)
            for url in urls do writeString w url) (fun r ->
            match r.Byte () with
            | 9 -> ()
            | 2 -> failwith (failure r)
            | _ -> failwith "Unexpected stylesheet prefetch response")

    let fetchScript url =
        query (fun w -> w.Byte 15; writeString w url) (fun r ->
            match r.Byte () with
            | 12 -> Ok None
            | 2 -> Error (failure r)
            | 10 ->
                invalidateDocCookieCache ()
                let chain = readInt r
                let effective = readString r
                if chain < 0 then Error "Missing script resource"
                else Ok (Some (VmDocument.ScriptBuffer chain, effective))
            | _ -> failwith "Unexpected script resource response")

    /// The image resource `url` (absolute): the first poll requests it; a poll answers at once,
    /// with nothing (still loading) or its completion: a decoded image by handle, or the bytes of a
    /// response the host could not decode, which the engine classifies (ResourceStore).
    let pollImage url : ResourceStore.ImageCompletion option =
        query (fun w -> w.Byte 7; writeString w url) (fun r ->
            match r.Byte () with
            | 12 -> None
            | 7 ->
                invalidateDocCookieCache ()
                let handle, width, height = readInt r, readInt r, readInt r
                let bitmap: DrawOp.ImageBitmap = { W = width; H = height; Pixels = box handle }
                Some (ResourceStore.Decoded bitmap)
            | 10 ->
                invalidateDocCookieCache ()
                let chain = readInt r
                let contentType = readString r
                if chain < 0 then Some (ResourceStore.LoadFailed "Missing image data")
                elif chain = 0 then Some (ResourceStore.Undecoded (contentType, ""))
                else
                    try Some (ResourceStore.Undecoded (contentType, utf8 chain))
                    finally Native.hostBufferRelease chain |> ignore
            | 2 -> Some (ResourceStore.LoadFailed (failure r))
            | _ -> failwith "Unexpected image response")

    /// Poll up to 64 image URLs in one host round trip (query tag 30; tags 27-29 are CanvasWire).
    /// Larger undecoded payloads return tag 11 and fall back to single `pollImage`.
    let pollImagesBatch (urls: string[]) (start: int) (count: int) : ResourceStore.ImageCompletion option[] =
        query (fun w ->
            w.Byte 30
            writeInt w count
            for i in 0 .. count - 1 do
                writeString w urls.[start + i]) (fun r ->
            match r.Byte () with
            | 30 ->
                if readInt r <> count then failwith "Invalid image batch answer count"
                let results : ResourceStore.ImageCompletion option[] = Array.zeroCreate count
                let fallback = ResizeArray<int>()
                for i in 0 .. count - 1 do
                    match r.Byte () with
                    | 12 -> results.[i] <- None
                    | 7 ->
                        invalidateDocCookieCache ()
                        let handle, width, height = readInt r, readInt r, readInt r
                        let bitmap: DrawOp.ImageBitmap = { W = width; H = height; Pixels = box handle }
                        results.[i] <- Some (ResourceStore.Decoded bitmap)
                    | 10 ->
                        invalidateDocCookieCache ()
                        let contentType = readString r
                        let byteLen = readInt r
                        let rawBytes = readBytes r byteLen
                        let text =
                            if rawBytes.Length = 0 then ""
                            else decodeUtf8Bytes rawBytes 0 rawBytes.Length
                        results.[i] <- Some (ResourceStore.Undecoded (contentType, text))
                    | 11 ->
                        fallback.Add i
                    | 2 ->
                        results.[i] <- Some (ResourceStore.LoadFailed (failure r))
                    | _ -> failwith "Unexpected image batch item response"
                for i in 0 .. fallback.Count - 1 do
                    let idx = fallback.[i]
                    results.[idx] <- pollImage urls.[start + idx]
                results
            | 2 -> failwith (failure r)
            | _ -> failwith "Unexpected image batch response")

    /// The bytes of a host buffer chain, which is released.
    let chainBytes chain : byte[] =
        try
            Native.hostBufferBytes chain 0 (Native.hostBufferLength chain)
        finally Native.hostBufferRelease chain |> ignore

    let randomBytes count =
        query (fun w -> w.Byte RandomBytesQuery; writeInt w count) (fun r ->
            match r.Byte () with
            | 10 -> chainBytes (readInt r)
            | 2 -> failwith (failure r)
            | _ -> failwith "Invalid entropy response")

    let decompress (format: string) (data: byte[]) : Result<byte[], string> =
        query (fun w ->
            w.Byte DecompressQuery
            writeString w format
            writeInt w data.Length
            writeBytesDirect w data) (fun r ->
            match r.Byte () with
            | 10 -> Ok (chainBytes (readInt r))
            | 2 -> Error (failure r)
            | _ -> Error "Invalid decompress response")

    /// System font faces parsed in this VM world (immutable OS font handles from SharedFontShm).
    /// Lives in EmbedderModuleRoot; survives across navigations and must NOT be cleared on OpReset.
    let private systemFaceCache = System.Collections.Generic.Dictionary<int, Fonts.Face>()
    /// Parsed webfont faces keyed by host content-addressed handle; survives across OpReset.
    let private webFontFaceCache = System.Collections.Generic.Dictionary<int, Fonts.Face>()
    /// Cached host system fontconfig matches keyed by lowercased spec; survives across OpReset.
    let private systemMatchCache = System.Collections.Generic.Dictionary<string, Fonts.SystemMatch>(System.StringComparer.Ordinal)
    /// Cached host default catalog face handle (`Some` once queried); survives across OpReset.
    let mutable private cachedDefaultFace : int option option = None

    let private cacheAndSeedWebFontFace (handle: int) (bytes: byte[]) =
        let fonts = Fonts.installed ()
        if not fonts.Offline then
            match webFontFaceCache.TryGetValue handle with
            | true, cached ->
                Fonts.seedFace fonts handle cached
            | _ ->
                if Fonts.prepareWebFont fonts handle bytes && webFontFaceCache.Count < 256 then
                    match Fonts.tryGetReadyFace fonts handle with
                    | Some face -> webFontFaceCache.[handle] <- face
                    | None -> ()

    /// A web font: the host fetches `url` and answers with its bytes and its handle for them,
    /// or that the download has not ended yet.
    let fontFace url : VmDocument.FontAnswer =
        match webFontAnswers.TryGetValue url with
        | true, answer -> answer
        | _ ->
            let answer =
                query (fun w -> w.Byte 9; writeString w url) (fun r ->
                    match r.Byte () with
                    | 10 ->
                        invalidateDocCookieCache ()
                        let chain = readInt r
                        let handle = readInt r
                        if chain <= 0 then
                            eprintfn "[vm-font] empty font payload url=%s chain=%d handle=%d" url chain handle
                            VmDocument.FontFailed
                        elif handle <= 0 then
                            Native.hostBufferRelease chain |> ignore
                            eprintfn "[vm-font] invalid font handle url=%s handle=%d" url handle
                            VmDocument.FontFailed
                        else
                            let rawBytes = chainBytes chain
                            cacheAndSeedWebFontFace handle rawBytes
                            VmDocument.FontLoaded (handle, rawBytes)
                    | 12 -> VmDocument.FontPending
                    | 2 ->
                        let reason = failure r
                        eprintfn "[vm-font] font load failed url=%s: %s" url reason
                        VmDocument.FontFailed
                    | _ -> failwith "Unexpected font response")
            match answer with
            | VmDocument.FontPending -> answer
            | _ ->
                webFontAnswers.[url] <- answer
                answer

    let fontFacesBatch (urls: string[]) : VmDocument.FontAnswer[] =
        let results = Array.create urls.Length VmDocument.FontPending
        let missing = ResizeArray<int>()
        for i = 0 to urls.Length - 1 do
            match webFontAnswers.TryGetValue urls.[i] with
            | true, cached -> results.[i] <- cached
            | _ -> missing.Add i
        if missing.Count = 0 then
            results
        elif missing.Count = 1 then
            let idx = missing.[0]
            results.[idx] <- fontFace urls.[idx]
            results
        else
            let fallback = ResizeArray<int>()
            query (fun w ->
                w.Byte 31
                writeInt w missing.Count
                for i = 0 to missing.Count - 1 do
                    writeString w urls.[missing.[i]]) (fun r ->
                if r.Byte () <> 31 || readInt r <> missing.Count then
                    failwith "Unexpected batched font response"
                for i = 0 to missing.Count - 1 do
                    let idx = missing.[i]
                    let url = urls.[idx]
                    let ans =
                        match r.Byte () with
                        | 12 -> VmDocument.FontPending
                        | 10 ->
                            invalidateDocCookieCache ()
                            let handle = readInt r
                            let byteLen = readInt r
                            let rawBytes = readBytes r byteLen
                            if handle > 0 && rawBytes.Length > 0 then
                                cacheAndSeedWebFontFace handle rawBytes
                                VmDocument.FontLoaded (handle, rawBytes)
                            else
                                eprintfn "[vm-font] invalid batched font payload url=%s handle=%d len=%d" url handle rawBytes.Length
                                VmDocument.FontFailed
                        | 11 ->
                            fallback.Add idx
                            VmDocument.FontPending
                        | 2 ->
                            let reason = failure r
                            eprintfn "[vm-font] font load failed url=%s: %s" url reason
                            VmDocument.FontFailed
                        | _ -> failwith "Unexpected batched font response item"
                    results.[idx] <- ans
                    match ans with
                    | VmDocument.FontPending -> ()
                    | _ -> webFontAnswers.[url] <- ans)
            for i = 0 to fallback.Count - 1 do
                let idx = fallback.[i]
                results.[idx] <- fontFace urls.[idx]
            results

    let host : VmDocument.Host =
        { Resolve = resolve; Fetch = fetch; FetchSheets = prefetchSheets
          FetchScript = fetchScript; FontFace = fontFace; FontFaces = fontFacesBatch }

    /// The font catalog: the host's default face (the font of last resort).
    let fontCatalog () : int option =
        query (fun w -> w.Byte 21) (fun r ->
            match r.Byte () with
            | 21 -> (match readInt r with 0 -> None | handle -> Some handle)
            | 2 -> failwith (failure r)
            | _ -> failwith "Unexpected font catalog response")

    /// Match pending specs together; keep the mapping to document keys in the VM.
    let deliverFontMatches fonts (requests: (string * string)[]) start count : bool =
        query (fun w ->
            w.Byte 19
            writeInt w count
            for i in start .. start + count - 1 do writeString w (snd requests.[i])) (fun r ->
            match r.Byte () with
            | 19 ->
                if readInt r <> count then failwith "Invalid font match answer count"
                let mutable changed = false
                for i in start .. start + count - 1 do
                    let handle = readInt r
                    let n = readInt r
                    if n < 0 || n > 4096 || n > r.Remaining() / 4 then failwith "Invalid font family count"
                    let families = List.init n (fun _ -> readString r)
                    let key = fst requests.[i]
                    let answer = Fonts.makeSystemMatch (if handle = 0 then None else Some handle) families
                    systemMatchCache.[key] <- answer
                    if Fonts.deliverMatchChanged fonts key answer then
                        changed <- true
                changed
            | 2 -> failwith (failure r)
            | _ -> failwith "Unexpected font match response")

    let private beU16 (b: byte[]) (o: int) =
        (int b.[o] <<< 8) ||| int b.[o + 1]

    let private beU32I64 (b: byte[]) (o: int) =
        (int64 b.[o] <<< 24) ||| (int64 b.[o + 1] <<< 16) ||| (int64 b.[o + 2] <<< 8) ||| int64 b.[o + 3]

    let private tagIs (b: byte[]) (o: int) (c0: char) (c1: char) (c2: char) (c3: char) =
        b.[o] = byte c0 && b.[o + 1] = byte c1 && b.[o + 2] = byte c2 && b.[o + 3] = byte c3

    let private writeBeU16 (b: byte[]) (o: int) (v: int) =
        b.[o] <- byte ((v >>> 8) &&& 0xFF)
        b.[o + 1] <- byte (v &&& 0xFF)

    let private writeBeU32 (b: byte[]) (o: int) (v: int) =
        b.[o] <- byte ((v >>> 24) &&& 0xFF)
        b.[o + 1] <- byte ((v >>> 16) &&& 0xFF)
        b.[o + 2] <- byte ((v >>> 8) &&& 0xFF)
        b.[o + 3] <- byte (v &&& 0xFF)

    /// Phase 1B: strip unused SFNT tables (and `glyf`/`loca` when hinting/variation rules make
    /// `parseAutoHint` skip them) before copying out of `SharedFontShm`. Falls back to the full
    /// copy on TTC, malformed directories, missing required tables, or minimal savings.
    let private strippedFontShmBytes (handle: int) (shmLen: int) : byte[] =
        let hdr = Native.hostFontShmBytes handle 0 12
        if hdr.Length < 12 then
            Native.hostFontShmBytes handle 0 shmLen
        else
            let sfntVer = beU32I64 hdr 0
            let isSupportedSfnt =
                sfntVer = 0x00010000L || sfntVer = 0x74727565L || sfntVer = 0x4F54544FL
            let numTables = beU16 hdr 4
            let dirLen = numTables * 16
            if not isSupportedSfnt || numTables <= 0 || numTables > 128 || 12 + dirLen > shmLen then
                Native.hostFontShmBytes handle 0 shmLen
            else
                let dir = Native.hostFontShmBytes handle 12 dirLen
                let mutable valid = dir.Length = dirLen
                let mutable hasGasp = false
                let mutable hasFpgm = false
                let mutable hasPrep = false
                let mutable hasCvt = false
                let mutable hasFvar = false
                let mutable i = 0
                while valid && i < numTables do
                    let o = i * 16
                    let srcOff = beU32I64 dir (o + 8)
                    let srcLen = beU32I64 dir (o + 12)
                    if srcOff < 0L || srcLen < 0L || srcOff > int64 shmLen - srcLen then
                        valid <- false
                    else
                        if tagIs dir o 'g' 'a' 's' 'p' then hasGasp <- true
                        elif tagIs dir o 'f' 'p' 'g' 'm' then hasFpgm <- true
                        elif tagIs dir o 'p' 'r' 'e' 'p' then hasPrep <- true
                        elif tagIs dir o 'c' 'v' 't' ' ' then hasCvt <- true
                        elif tagIs dir o 'f' 'v' 'a' 'r' then hasFvar <- true
                    i <- i + 1
                if not valid then
                    Native.hostFontShmBytes handle 0 shmLen
                else
                    let keepOutlines = hasGasp && not hasFpgm && not hasPrep && not hasCvt && not hasFvar
                    let keptIdx = ResizeArray<int>()
                    let mutable requiredMask = 0
                    let mutable totalData = 0L
                    for t = 0 to numTables - 1 do
                        let o = t * 16
                        let isHead = tagIs dir o 'h' 'e' 'a' 'd'
                        let isHhea = tagIs dir o 'h' 'h' 'e' 'a'
                        let isHmtx = tagIs dir o 'h' 'm' 't' 'x'
                        let isMaxp = tagIs dir o 'm' 'a' 'x' 'p'
                        let isCmap = tagIs dir o 'c' 'm' 'a' 'p'
                        if isHead then requiredMask <- requiredMask ||| 1
                        elif isHhea then requiredMask <- requiredMask ||| 2
                        elif isHmtx then requiredMask <- requiredMask ||| 4
                        elif isMaxp then requiredMask <- requiredMask ||| 8
                        elif isCmap then requiredMask <- requiredMask ||| 16
                        let keep =
                            isHead || isHhea || isHmtx || isMaxp || isCmap
                            || tagIs dir o 'O' 'S' '/' '2'
                            || tagIs dir o 'G' 'S' 'U' 'B'
                            || tagIs dir o 'G' 'P' 'O' 'S'
                            || tagIs dir o 'G' 'D' 'E' 'F'
                            || tagIs dir o 'f' 'v' 'a' 'r'
                            || tagIs dir o 'a' 'v' 'a' 'r'
                            || tagIs dir o 'H' 'V' 'A' 'R'
                            || tagIs dir o 'g' 'a' 's' 'p'
                            || tagIs dir o 'p' 'r' 'e' 'p'
                            || tagIs dir o 'f' 'p' 'g' 'm'
                            || tagIs dir o 'c' 'v' 't' ' '
                            || (keepOutlines && (tagIs dir o 'g' 'l' 'y' 'f' || tagIs dir o 'l' 'o' 'c' 'a'))
                        if keep then
                            keptIdx.Add t
                            let srcLen = beU32I64 dir (o + 12)
                            totalData <- totalData + ((srcLen + 3L) &&& (~~~3L))
                    let keptCount = keptIdx.Count
                    let newTotalI64 = 12L + int64 keptCount * 16L + totalData
                    if requiredMask <> 31 || keptCount <= 0 || newTotalI64 <= 0L || newTotalI64 >= int64 ((shmLen * 7) / 8) then
                        Native.hostFontShmBytes handle 0 shmLen
                    else
                        let newTotal = int newTotalI64
                        let dst = Array.zeroCreate<byte> newTotal
                        // Write SFNT offset table header with standard binary-search fields.
                        Array.blit hdr 0 dst 0 4
                        writeBeU16 dst 4 keptCount
                        let mutable maxPow2 = 16
                        let mutable entrySel = 0
                        while maxPow2 * 2 <= keptCount * 16 do
                            maxPow2 <- maxPow2 * 2
                            entrySel <- entrySel + 1
                        writeBeU16 dst 6 maxPow2
                        writeBeU16 dst 8 entrySel
                        writeBeU16 dst 10 (keptCount * 16 - maxPow2)
                        let mutable dataOff = 12 + keptCount * 16
                        for k = 0 to keptCount - 1 do
                            let srcDirOff = keptIdx.[k] * 16
                            let dstDirOff = 12 + k * 16
                            let srcOff = int (beU32I64 dir (srcDirOff + 8))
                            let srcLen = int (beU32I64 dir (srcDirOff + 12))
                            Array.blit dir srcDirOff dst dstDirOff 8
                            writeBeU32 dst (dstDirOff + 8) dataOff
                            writeBeU32 dst (dstDirOff + 12) srcLen
                            if srcLen > 0 then
                                let tableBytes = Native.hostFontShmBytes handle srcOff srcLen
                                Array.blit tableBytes 0 dst dataOff srcLen
                            dataOff <- dataOff + ((srcLen + 3) &&& (~~~3))
                        dst

    /// A system face's bytes, via stripped SharedFontShm copy when mapped, else IPC in pieces.
    let fontFaceBytes (handle: int) : byte[] option =
        let shmLen = Native.hostFontShmLength handle
        if shmLen > 65536 then
            Some (strippedFontShmBytes handle shmLen)
        elif shmLen > 0 then
            Some (Native.hostFontShmBytes handle 0 shmLen)
        elif shmLen = 0 then
            Some [||]
        else
            let piece = 4 * 1024 * 1024
            let read offset =
                query (fun w -> w.Byte 20; writeInt w handle; writeInt w offset; writeInt w piece) (fun r ->
                    match r.Byte () with
                    | 10 ->
                        let chain = readInt r
                        let total = readInt r
                        if total < 0 then
                            if chain > 0 then Native.hostBufferRelease chain |> ignore
                            None
                        elif chain <= 0 then Some (total, [||])
                        else Some (total, chainBytes chain)
                    | 2 -> ignore (failure r); None
                    | _ -> failwith "Unexpected font face response")
            match read 0 with
            | None -> None
            | Some (total, first) when first.Length = total ->
                Some first
            | Some (total, first) ->
                let bytes : byte[] = Array.zeroCreate total
                Array.blit first 0 bytes 0 (min first.Length total)
                let mutable offset = min first.Length total
                let mutable complete = true
                while complete && offset < total do
                    match read offset with
                    | Some (_, chunk) when chunk.Length > 0 && offset + chunk.Length <= total ->
                        Array.blit chunk 0 bytes offset chunk.Length
                        offset <- offset + chunk.Length
                    | _ -> complete <- false
                if complete then Some bytes else None

    /// The document's resource and font stores, for layout and paint. Text is measured and
    /// shaped in the engine (Browser.Fonts); nothing in layout or paint asks the host.
    let install (resources: ResourceStore.Store) (fonts: Fonts.Store) =
        TextMetrics.clearMeasurer ()
        ResourceStore.install resources
        Fonts.install fonts

    /// Pre-seed a new document's `Fonts.Store` with system catalog/match/face caches before Pass 1.
    let preseedSystemFonts (fonts: Fonts.Store) =
        if not fonts.Offline && Fonts.catalogPending fonts then
            match cachedDefaultFace with
            | Some defFace ->
                fonts.Matches.Clear()
                Fonts.deliverCatalogLazy fonts defFace
                for kv in systemMatchCache do
                    Fonts.deliverMatchChanged fonts kv.Key kv.Value |> ignore
                let mutable toSeed : ResizeArray<int> = null
                for kv in fonts.Faces do
                    match kv.Value with
                    | Fonts.FacePending ->
                        if systemFaceCache.ContainsKey kv.Key then
                            if isNull toSeed then toSeed <- ResizeArray<int>()
                            toSeed.Add kv.Key
                    | _ -> ()
                if not (isNull toSeed) then
                    for i = 0 to toSeed.Count - 1 do
                        let h = toSeed.[i]
                        match systemFaceCache.TryGetValue h with
                        | true, face -> Fonts.deliverCachedFace fonts h face
                        | _ -> ()
            | None -> ()

    /// Deliver the font answers the document waits for: the catalog, system answers, face bytes.
    let private deliverFonts (doc: VmDocument.Document) =
        let fonts = doc.Fonts
        let genBefore = fonts.Generation
        if Fonts.catalogPending fonts then
            // Fonts.create () pre-populates catalogSpecs (); clear them so startup only delivers
            // the default face and system matches/faces are fetched lazily as layout/CSS requests them.
            fonts.Matches.Clear()
            let defFace =
                match cachedDefaultFace with
                | Some cached -> cached
                | None ->
                    let f = fontCatalog ()
                    cachedDefaultFace <- Some f
                    f
            Fonts.deliverCatalogLazy fonts defFace
        let pending = Fonts.pendingMatches fonts
        if not pending.IsEmpty then
            let missing = ResizeArray<string * string>()
            for (k, spec) in pending do
                match systemMatchCache.TryGetValue k with
                | true, cached ->
                    Fonts.deliverMatchChanged fonts k cached |> ignore
                | _ ->
                    missing.Add(k, spec)
            if missing.Count > 0 then
                let requests = missing.ToArray()
                let mutable start = 0
                while start < requests.Length do
                    let count = min maxFontMatchBatch (requests.Length - start)
                    deliverFontMatches fonts requests start count |> ignore
                    start <- start + count
        for handle in Fonts.pendingFaces fonts do
            match systemFaceCache.TryGetValue handle with
            | true, cached ->
                Fonts.deliverCachedFace fonts handle cached
            | _ ->
                match fontFaceBytes handle with
                | Some bytes ->
                    Fonts.deliverFace fonts handle bytes
                    if Native.hostFontShmLength handle >= 0 then
                        match Fonts.tryGetReadyFace fonts handle with
                        | Some face -> systemFaceCache.[handle] <- face
                        | None -> ()
                | None -> Fonts.failFace fonts handle "font face unavailable"
        fonts.Generation <> genBefore

    let settleFonts doc =
        if deliverFonts doc then
            bumpPaintEpoch ()
            VmDocument.invalidateFontLayout doc

    /// Deliver the completions that have arrived into the document's store before layout or
    /// at a checkpoint. The store keys URLs as authored; resolve them against the base here.
    /// Iframe documents are the ones the document prepared (VmDocument.refreshResources).
    let settle (doc: VmDocument.Document) =
        let store = doc.Resources
        let mutable fullLayoutClear = false
        let mutable imagePaths: System.Collections.Generic.HashSet<int> option = None
        let pendingList = ResourceStore.pendingImages store
        if not pendingList.IsEmpty then
            let pendingArr = List.toArray pendingList
            let absArr = Array.zeroCreate<string> pendingArr.Length
            for i = 0 to pendingArr.Length - 1 do
                let url = pendingArr.[i]
                absArr.[i] <-
                    match store.ImageUrls.TryGetValue url with
                    | true, value -> value
                    | _ ->
                        let value = resolve store.Base url
                        store.ImageUrls.[url] <- value
                        value
            let mutable start = 0
            while start < absArr.Length do
                let count = min 64 (absArr.Length - start)
                let completions =
                    if count = 1 then [| pollImage absArr.[start] |]
                    else pollImagesBatch absArr start count
                for i = 0 to count - 1 do
                    match completions.[i] with
                    | Some completion ->
                        let url = pendingArr.[start + i]
                        bumpPaintEpoch ()
                        let neededIntrinsicSize = ResourceStore.pendingIntrinsicSize store url
                        if not fullLayoutClear && neededIntrinsicSize then
                            let pathsOpt = ResourceStore.intrinsicEvictionPaths store url
                            if VmDocument.imageSettlementChangesLayout doc pathsOpt completion then
                                match pathsOpt with
                                | Some paths ->
                                    match imagePaths with
                                    | Some ids -> for id in paths do ids.Add id |> ignore
                                    | None -> imagePaths <- Some paths
                                | None -> fullLayoutClear <- true
                        ResourceStore.deliverImage store url completion
                    | None -> ()
                start <- start + count
        if store.Documents.Count > 0 then
          for url in store.Documents.Keys |> Seq.toList do
            let absolute = resolve store.Base url
            let frame =
                match Map.tryFind absolute doc.Iframes with
                | Some frame -> frame
                | None -> Error ("Iframe unavailable: " + absolute)
            let wasPending = match store.Documents.[url] with ResourceStore.DocumentPending -> true | _ -> false
            match frame with
            | Error "loading" -> store.Documents.[url] <- ResourceStore.DocumentPending
            | _ ->
                if wasPending then bumpPaintEpoch ()
                ResourceStore.deliverPreparedDocument store url frame
                if wasPending then
                    fullLayoutClear <- true
        let fontsDelivered = deliverFonts doc
        if fontsDelivered then bumpPaintEpoch ()
        if fullLayoutClear then
            VmDocument.invalidateResourceLayout doc
            mark 12
        else
            let mutable fullFromImage = false
            match imagePaths with
            | Some ids ->
                let selective = VmDocument.invalidateIntrinsicImageLayout doc ids
                if not selective then fullFromImage <- true
                mark (if selective then 11 else 12)
            | None -> ()
            if fontsDelivered && not fullFromImage then
                VmDocument.invalidateFontLayout doc

    let mutable private lastExtentRoot: IncrementalLayout.MLayoutBox option = None
    let mutable private lastExtentSize: float * float = (0.0, 0.0)

    let extent (root: IncrementalLayout.MLayoutBox) =
        match lastExtentRoot with
        | Some prev when obj.ReferenceEquals(prev, root) -> lastExtentSize
        | _ ->
        let stBoxes = System.Collections.Generic.Stack<IncrementalLayout.MLayoutBox>(64)
        let stAx = System.Collections.Generic.Stack<float>(64)
        let stAy = System.Collections.Generic.Stack<float>(64)
        stBoxes.Push root
        stAx.Push 0.0
        stAy.Push 0.0
        let mutable maxW = root.x + root.width
        let mutable maxH = root.y + root.height
        while stBoxes.Count > 0 do
            let box = stBoxes.Pop()
            let ax = stAx.Pop()
            let ay = stAy.Pop()
            let x = ax + box.x
            let y = ay + box.y
            let ownW = x + box.width
            let ownH = y + box.height
            if ownW > maxW then maxW <- ownW
            if ownH > maxH then maxH <- ownH
            let clips =
                box.tag <> "html" && box.tag <> "body" &&
                (match box.style.OverflowX, box.style.OverflowY with
                 | Some Style.Hidden, _ | _, Some Style.Hidden
                 | Some Style.Scroll, _ | _, Some Style.Scroll
                 | Some Style.Auto, _ | _, Some Style.Auto
                 | Some Style.Clip, _ | _, Some Style.Clip -> true
                 | _ -> false)
            if not clips then
                let mutable cur = box.children
                while not cur.IsEmpty do
                    let child = cur.Head
                    if child.style.Position <> Style.Fixed then
                        stBoxes.Push child
                        stAx.Push x
                        stAy.Push y
                    cur <- cur.Tail
        let res = maxW, maxH
        lastExtentRoot <- Some root
        lastExtentSize <- res
        res

    let canvasBox (root: IncrementalLayout.MLayoutBox) =
        let html = if root.tag = "html" then root else root.children |> List.tryFind (fun b -> b.tag = "html") |> Option.defaultValue root
        let body = html.children |> List.tryFind (fun b -> b.tag = "body")
        html, body

    let perfNowMs () =
        let g = JsInterop.globalThis ()
        let perf = JsInterop.get g "performance"
        if JsInterop.isNullOrUndefined perf then 0.0
        else
            let nowFn = JsInterop.get perf "now"
            if JsInterop.isCallable nowFn then
                JsInterop.toNumber (JsInterop.invoke nowFn perf (JsInterop.newArray 0))
            else 0.0

    let mutable private resolvedKeyframeCache =
        System.Collections.Generic.Dictionary<int * string, (float * CssParser.Declaration list) list * Map<string, CssParser.Value> * float * float * float * float * Set<string> * (float * Style.Style) list>()
    let mutable private lastAnimDoc : obj = null
    let mutable private lastAnimRoot : obj = null
    let mutable private lastAnimSheet : obj = null
    let mutable private lastHasAnim = false

    let buildCssAnimationOverrides
        (doc: VmDocument.Document)
        (root: IncrementalLayout.MLayoutBox)
        (width: float)
        (height: float)
        (totalW: float)
        (totalH: float)
        (scrollX: float)
        (scrollY: float) : Map<MutableDom.NodeId, Style.Style> * bool * bool * float * float =
        match doc.StyleCache with
        | Some sc when not sc.HasAnyAnimation -> Map.empty, false, false, 0.0, System.Double.NaN
        | _ ->
        let sheetChanged =
            match lastKeyframesSheet with
            | Some prev -> not (obj.ReferenceEquals(prev, doc.Sheet))
            | None -> true
        if sheetChanged then
            lastKeyframesSheet <- Some doc.Sheet
            lastKeyframes <- Cascade.extractKeyframes doc.Sheet
            resolvedKeyframeCache.Clear()
            lastAnimDoc <- null
            lastAnimRoot <- null
            lastAnimSheet <- null
            lastHasAnim <- false
        if lastKeyframes.IsEmpty then Map.empty, false, false, 0.0, System.Double.NaN
        elif not lastHasAnim
             && obj.ReferenceEquals(lastAnimDoc, box doc)
             && obj.ReferenceEquals(lastAnimRoot, box root)
             && obj.ReferenceEquals(lastAnimSheet, box doc.Sheet) then
            Map.empty, false, false, 0.0, System.Double.NaN
        else
            let now = perfNowMs ()
            let htmlBox, _ = canvasBox root
            let rootFontSize = htmlBox.style.FontSize
            let rootLineHeight = htmlBox.style.FontSize * (htmlBox.style.LineHeight |> Option.defaultValue 1.15)
            let scrollCtx : Transition.ScrollProgressCtx =
                { ScrollY = scrollY
                  MaxScrollY = max 0.0 (totalH - height)
                  ScrollX = scrollX
                  MaxScrollX = max 0.0 (totalW - width)
                  ViewportH = height }
            let mutable overrides = Map.empty
            let mutable hasTimeAnim = false
            let mutable hasScrollAnim = false
            let mutable anyAnimFound = false
            let mutable finiteAnimRemainingMs = 0.0
            let rec walk absX absY (box: IncrementalLayout.MLayoutBox) =
                if box.style.Display <> Style.DisplayNone then
                    let ax = absX + box.x
                    let ay = absY + box.y
                    match box.style.Animation with
                    | Some specs when box.nodeId > 0 && not specs.IsEmpty ->
                        anyAnimFound <- true
                        let mutable currentBase = box.style
                        let mutable updated = false
                        let ctx : Units.Context =
                            { Units.Context.defaults with
                                RootFontSize = rootFontSize
                                FontSize = box.style.FontSize
                                LineHeight = box.style.FontSize * (box.style.LineHeight |> Option.defaultValue 1.15)
                                RootLineHeight = rootLineHeight
                                ViewportWidth = width
                                ViewportHeight = height
                                QuirksMode = doc.QuirksMode }
                        for spec in specs do
                            match Map.tryFind spec.Name lastKeyframes with
                            | Some rawFrames when not rawFrames.IsEmpty ->
                                let animProps, resolvedKfs =
                                    match resolvedKeyframeCache.TryGetValue((box.nodeId, spec.Name)) with
                                    | true, (cf, cc, cw, ch, crfs, crlh, cProps, cKfs)
                                        when obj.ReferenceEquals(cf, rawFrames)
                                             && obj.ReferenceEquals(cc, box.computed)
                                             && cw = width && ch = height && crfs = rootFontSize && crlh = rootLineHeight ->
                                        cProps, cKfs
                                    | _ ->
                                        let mutable animProps = Set.empty
                                        let mutable kfs = []
                                        for (pct, decls) in rawFrames do
                                            let mutable kfComputed = box.computed
                                            for d in decls do
                                                let prop = d.Property.ToLowerInvariant()
                                                animProps <- Set.add prop animProps
                                                let rv =
                                                    match d.Value with
                                                    | CssParser.Unresolved _
                                                    | CssParser.WithUrlBase _ ->
                                                        Cascade.resolveVarFor prop box.computed d.Value
                                                    | v -> v
                                                kfComputed <- Map.add prop rv kfComputed
                                            kfs <- (pct, Cascade.valueToStyle ctx kfComputed) :: kfs
                                        let resolvedKfs = List.rev kfs
                                        if resolvedKeyframeCache.Count < 4096 then
                                            resolvedKeyframeCache.[(box.nodeId, spec.Name)] <- (rawFrames, box.computed, width, height, rootFontSize, rootLineHeight, animProps, resolvedKfs)
                                        animProps, resolvedKfs
                                let isNoOp = resolvedKfs |> List.forall (fun (_, s) -> s = currentBase)
                                if not isNoOp then
                                    let startTime =
                                        match spec.Timeline with
                                        | Style.TimelineAuto | Style.TimelineNone ->
                                            let perNode = Map.tryFind box.nodeId animStartTimes |> Option.defaultValue Map.empty
                                            match Map.tryFind spec.Name perNode with
                                            | Some st -> st
                                            | None ->
                                                animStartTimes <- Map.add box.nodeId (Map.add spec.Name now perNode) animStartTimes
                                                now
                                        | _ -> 0.0
                                    let activeAnim : Transition.ActiveAnimation =
                                        { NodeId = box.nodeId
                                          AnimationName = spec.Name
                                          Keyframes = resolvedKfs
                                          BaseStyle = currentBase
                                          RequiresLayout = false
                                          Duration = spec.Duration
                                          Delay = spec.Delay
                                          Timing = spec.Timing
                                          IterationCount = spec.IterationCount
                                          Direction = spec.Direction
                                          FillMode = spec.FillMode
                                          StartTime = startTime
                                          Timeline = spec.Timeline
                                          RangeStart = spec.RangeStart
                                          RangeEnd = spec.RangeEnd
                                          ElementTop = ay
                                          ElementHeight = box.height
                                          AnimatedProps = animProps }
                                    match spec.Timeline with
                                    | Style.TimelineAuto | Style.TimelineNone ->
                                        match Transition.animateStyle activeAnim now with
                                        | Some s when s <> currentBase ->
                                            currentBase <- s
                                            updated <- true
                                        | _ -> ()
                                        let stillRunning =
                                            match spec.IterationCount with
                                            | None -> spec.Duration > 0.0
                                            | Some count ->
                                                let totalDur = spec.Duration * count + spec.Delay
                                                let elapsed = now - startTime
                                                if spec.Duration > 0.0 && elapsed < totalDur then
                                                    if totalDur <= 2000.0 then
                                                        let rem = totalDur - elapsed
                                                        if rem > finiteAnimRemainingMs then finiteAnimRemainingMs <- rem
                                                    true
                                                else false
                                        if stillRunning then hasTimeAnim <- true
                                    | _ ->
                                        hasScrollAnim <- true
                                        match Transition.scrollProgress activeAnim scrollCtx with
                                        | Some p ->
                                            let s = Transition.scrollAnimatedStyle activeAnim p
                                            if s <> currentBase then
                                                currentBase <- s
                                                updated <- true
                                        | None -> ()
                            | _ -> ()
                        if updated then
                            overrides <- Map.add box.nodeId currentBase overrides
                    | _ -> ()
                    for child in box.children do
                        walk ax ay child
            walk 0.0 0.0 root
            lastAnimDoc <- box doc
            lastAnimRoot <- box root
            lastAnimSheet <- box doc.Sheet
            lastHasAnim <- anyAnimFound
            overrides, hasTimeAnim, hasScrollAnim, finiteAnimRemainingMs, (if hasTimeAnim then now else System.Double.NaN)

    let private settleProbeFonts doc =
        let changed = deliverFonts doc
        if changed then
            bumpPaintEpoch ()
            VmDocument.invalidateFontLayout doc
        changed

    let private prefetchDocumentSystemFonts (doc: VmDocument.Document) =
        let mutable needSerif = false
        let mutable needMono = false
        let mutable needSystemUi = false
        let mutable needUiSans = false
        let mutable needUiSerif = false
        let mutable needUiMono = false
        let mutable needUiRounded = false
        let mutable needBold = false
        let mutable needItalic = false
        let webFontFamilies = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
        let usedTags = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
        let usedClasses = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
        let usedIds = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
        let matchedNamedSeen = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
        let matchedNamed = System.Collections.Generic.List<string>(16)
        let maxMatchedNamed = 32
        let scanGenerics (lo: string) =
            if lo.Contains("system-ui") then needSystemUi <- true
            if lo.Contains("ui-sans-serif") then needUiSans <- true
            if lo.Contains("ui-serif") then needUiSerif <- true
            if lo.Contains("ui-monospace") then needUiMono <- true
            if lo.Contains("ui-rounded") then needUiRounded <- true
            if lo.Contains("monospace") then needMono <- true
            if lo.Contains("serif") then
                let mutable idx = lo.IndexOf("serif")
                while idx >= 0 do
                    if idx < 5 || lo.Substring(idx - 5, 5) <> "sans-" then needSerif <- true
                    idx <- lo.IndexOf("serif", idx + 5)
        let trimQuotes (s: string) =
            let t = s.Trim()
            if t.Length >= 2 && ((t.[0] = '"' && t.[t.Length - 1] = '"') || (t.[0] = '\'' && t.[t.Length - 1] = '\'')) then
                t.Substring(1, t.Length - 2).Trim()
            else t
        let addNamedFamily (raw: string) =
            let name = trimQuotes raw
            if name.Length > 0 && name.Length <= 80 && matchedNamed.Count < maxMatchedNamed then
                let lo = name.ToLowerInvariant()
                scanGenerics lo
                if not (webFontFamilies.Contains lo)
                   && not (lo.Contains("emoji"))
                   && not (lo.Contains("symbol"))
                   && not (lo.Contains("dingbat"))
                   && not (lo.Contains("var("))
                   && not (lo.Contains("calc("))
                   && not (lo.Contains("--"))
                   && not (lo.Contains("/"))
                   && not (lo.Contains(";"))
                   && not (lo.Contains("{"))
                   && not (lo.Contains("}"))
                   && not (lo.[0] >= '0' && lo.[0] <= '9') then
                    match lo with
                    | "inherit" | "initial" | "unset" | "revert" | "revert-layer"
                    | "normal" | "none" | "auto" | "bold" | "bolder" | "lighter"
                    | "italic" | "oblique" | "small-caps" | "condensed" | "expanded"
                    | "sans-serif" | "serif" | "monospace" | "cursive" | "fantasy"
                    | "system-ui" | "ui-sans-serif" | "ui-serif" | "ui-monospace"
                    | "ui-rounded" | "math" | "fangsong" -> ()
                    | _ ->
                        if matchedNamedSeen.Add lo then
                            matchedNamed.Add name
        let addFamilyListText (raw: string) =
            if not (System.String.IsNullOrEmpty raw) then
                let len = raw.Length
                let mutable start = 0
                let mutable inQuote = '\000'
                let mutable i = 0
                while i <= len do
                    if i = len then
                        if i > start then addNamedFamily (raw.Substring(start, i - start))
                    else
                        let c = raw.[i]
                        if inQuote <> '\000' then
                            if c = '\\' && i + 1 < len then i <- i + 1
                            elif c = inQuote then inQuote <- '\000'
                        elif c = '"' || c = '\'' then
                            inQuote <- c
                        elif c = ',' then
                            if i > start then addNamedFamily (raw.Substring(start, i - start))
                            start <- i + 1
                    i <- i + 1
        let addFontShorthandText (raw: string) =
            let lo = raw.ToLowerInvariant()
            scanGenerics lo
            if lo.Contains("bold") || lo.Contains("600") || lo.Contains("700") || lo.Contains("800") || lo.Contains("900") then
                needBold <- true
            if lo.Contains("italic") || lo.Contains("oblique") then
                needItalic <- true
            // Any comma-separated trailing entries are definitely family names.
            let comma = raw.IndexOf(',')
            if comma >= 0 && comma + 1 < raw.Length then
                addFamilyListText (raw.Substring(comma + 1))
        let collectFamiliesFromValue (isShorthand: bool) (value: CssParser.Value) =
            let mutable valCur = value
            let mutable unwrap = true
            while unwrap do
                match valCur with
                | CssParser.WithUrlBase (_, inner) -> valCur <- inner
                | _ -> unwrap <- false
            match valCur with
            | CssParser.Keyword kw ->
                if isShorthand then addFontShorthandText kw
                else addFamilyListText kw
            | CssParser.Unresolved cvs ->
                let buf = System.Text.StringBuilder()
                let flush () =
                    if buf.Length > 0 then
                        addNamedFamily (buf.ToString())
                        buf.Clear() |> ignore
                for cv in cvs do
                    match cv with
                    | CssParser.CvIdent name ->
                        if buf.Length > 0 then buf.Append(' ') |> ignore
                        buf.Append(name) |> ignore
                    | CssParser.CvString name ->
                        flush ()
                        addNamedFamily name
                    | CssParser.CvDelim "," ->
                        flush ()
                    | CssParser.CvFunction _ ->
                        flush ()
                    | _ -> ()
                flush ()
            | _ -> ()
        // 1. Collect @font-face webfont family names (to exclude from system prefetch).
        let ffStack = System.Collections.Generic.Stack<CssParser.StyleSheetItem list>()
        ffStack.Push(doc.Sheet)
        while ffStack.Count > 0 do
            let mutable cur = ffStack.Pop()
            while not cur.IsEmpty do
                match cur.Head with
                | CssParser.FontFaceRule ff ->
                    for d in ff.Declarations do
                        if d.Property.Equals("font-family", System.StringComparison.OrdinalIgnoreCase) then
                            match d.Value with
                            | CssParser.Keyword kw ->
                                let n = trimQuotes kw
                                if n.Length > 0 then webFontFamilies.Add(n.ToLowerInvariant()) |> ignore
                            | _ -> ()
                | CssParser.MediaRule m -> ffStack.Push(m.Items)
                | CssParser.SupportsRule s -> ffStack.Push(s.Items)
                | CssParser.LayerRule l -> ffStack.Push(l.Items)
                | CssParser.ContainerRule c -> ffStack.Push(c.Items)
                | CssParser.ScopeRule s -> ffStack.Push(s.Items)
                | _ -> ()
                cur <- cur.Tail
        // 2. Collect DOM tags, classes, ids, bold/italic/mono hints, and inline style font hints.
        let inlineStyleHints = System.Collections.Generic.List<string>()
        for KeyValue(_, node) in doc.Nodes do
            match node.kind with
            | MutableDom.ElementNode (tag, attrs, styles, _) ->
                let tagLo = tag.ToLowerInvariant()
                usedTags.Add tagLo |> ignore
                match tagLo with
                | "b" | "strong" | "th" | "h1" | "h2" | "h3" | "h4" | "h5" | "h6" -> needBold <- true
                | "i" | "em" | "cite" | "var" -> needItalic <- true
                | "code" | "pre" | "kbd" | "samp" | "tt" -> needMono <- true
                | _ -> ()
                match Map.tryFind "id" attrs with
                | Some id when id.Length > 0 -> usedIds.Add(id.ToLowerInvariant()) |> ignore
                | _ -> ()
                match Map.tryFind "class" attrs with
                | Some cls when cls.Length > 0 ->
                    let parts = cls.Split([| ' '; '\t'; '\n'; '\r'; '\u000C' |], System.StringSplitOptions.RemoveEmptyEntries)
                    for part in parts do
                        usedClasses.Add(part.ToLowerInvariant()) |> ignore
                | _ -> ()
                match Map.tryFind "style" attrs with
                | Some st when st.IndexOf("font", System.StringComparison.OrdinalIgnoreCase) >= 0 ->
                    inlineStyleHints.Add st
                | _ -> ()
                if not styles.IsEmpty then
                    match Map.tryFind "font-family" styles with
                    | Some ff -> addFamilyListText ff
                    | None -> ()
                    match Map.tryFind "font" styles with
                    | Some f -> addFontShorthandText f
                    | None -> ()
                    if not needBold then
                        match Map.tryFind "font-weight" styles with
                        | Some w ->
                            let wl = w.ToLowerInvariant()
                            if wl = "bold" || wl = "bolder" || wl = "600" || wl = "700" || wl = "800" || wl = "900" then
                                needBold <- true
                        | None -> ()
                    if not needItalic then
                        match Map.tryFind "font-style" styles with
                        | Some s ->
                            let sl = s.ToLowerInvariant()
                            if sl.Contains("italic") || sl.Contains("oblique") then
                                needItalic <- true
                        | None -> ()
            | _ -> ()
        // Seed families already resolved for html and body (when cached from rootScrollbarHintWithCache).
        for fam in doc.RootAndBodyFontFamilies do
            addNamedFamily fam
        // Parse inline style attributes that contain "font".
        for st in inlineStyleHints do
            let decls = CssParser.parseInlineDeclarations st
            for d in decls do
                let p = d.Property.ToLowerInvariant()
                if p = "font-family" then collectFamiliesFromValue false d.Value
                elif p = "font" then collectFamiliesFromValue true d.Value
                elif p = "font-weight" && not needBold then
                    match d.Value with
                    | CssParser.Keyword kw ->
                        let lo = kw.ToLowerInvariant()
                        if lo = "bold" || lo = "bolder" || lo = "600" || lo = "700" || lo = "800" || lo = "900" then
                            needBold <- true
                    | _ -> ()
                elif p = "font-style" && not needItalic then
                    match d.Value with
                    | CssParser.Keyword kw ->
                        let lo = kw.ToLowerInvariant()
                        if lo.Contains("italic") || lo.Contains("oblique") then
                            needItalic <- true
                    | _ -> ()
        // 3. Match author stylesheet rules without forcing lazy decls on non-matching/non-font rules.
        let rec selectorRightmostMatchesDom (sel: CssParser.Selector) : bool =
            match sel with
            | CssParser.Combined (_, _, right) -> selectorRightmostMatchesDom right
            | CssParser.Compound (left, right) ->
                selectorRightmostMatchesDom left && selectorRightmostMatchesDom right
            | CssParser.Element tag -> usedTags.Contains(tag.ToLowerInvariant())
            | CssParser.Class cls -> usedClasses.Contains(cls.ToLowerInvariant())
            | CssParser.Id id -> usedIds.Contains(id.ToLowerInvariant())
            | CssParser.Universal -> true
            | CssParser.Attribute _ -> true
            | CssParser.WithPseudoClass (_, CssParser.Root) -> true
            | CssParser.WithPseudoClass (inner, CssParser.Is sels)
            | CssParser.WithPseudoClass (inner, CssParser.Where sels) ->
                selectorRightmostMatchesDom inner && (sels.IsEmpty || List.exists selectorRightmostMatchesDom sels)
            | CssParser.WithPseudoClass (inner, _) -> selectorRightmostMatchesDom inner
            | CssParser.WithPseudoElement (inner, _) -> selectorRightmostMatchesDom inner
            | CssParser.WithAttribute (inner, _, _, _) -> selectorRightmostMatchesDom inner
        let mutable authorSheet = doc.Sheet
        let mutable skipUa = Cascade.documentUaRuleCount
        while skipUa > 0 && not authorSheet.IsEmpty do
            authorSheet <- authorSheet.Tail
            skipUa <- skipUa - 1
        let stack = System.Collections.Generic.Stack<CssParser.StyleSheetItem list>()
        stack.Push(authorSheet)
        while stack.Count > 0 do
            let items = stack.Pop()
            let mutable itemCur = items
            while not itemCur.IsEmpty do
                let item = itemCur.Head
                itemCur <- itemCur.Tail
                match item with
                | CssParser.NormalRule r ->
                    if CssParser.ruleDeclContainsAsciiCI r "font"
                       && (r.Selectors |> List.exists selectorRightmostMatchesDom) then
                        for d in r.Declarations do
                            let prop = d.Property
                            let plen = prop.Length
                            if (plen = 4 || plen = 10 || plen = 11) && (prop.[0] = 'f' || prop.[0] = 'F') then
                                let p = prop.ToLowerInvariant()
                                if p = "font-family" then
                                    collectFamiliesFromValue false d.Value
                                elif p = "font" then
                                    collectFamiliesFromValue true d.Value
                                elif p = "font-weight" && not needBold then
                                    match d.Value with
                                    | CssParser.Keyword kw ->
                                        let lo = kw.ToLowerInvariant()
                                        if lo = "bold" || lo = "bolder" || lo = "600" || lo = "700" || lo = "800" || lo = "900" then
                                            needBold <- true
                                    | _ -> ()
                                elif p = "font-style" && not needItalic then
                                    match d.Value with
                                    | CssParser.Keyword kw ->
                                        let lo = kw.ToLowerInvariant()
                                        if lo.Contains("italic") || lo.Contains("oblique") then
                                            needItalic <- true
                                    | _ -> ()
                            elif plen > 2 && prop.[0] = '-' && prop.[1] = '-' then
                                let p = prop.ToLowerInvariant()
                                if p.Contains("font") || p.Contains("family") then
                                    collectFamiliesFromValue false d.Value
                | CssParser.MediaRule m -> stack.Push(m.Items)
                | CssParser.SupportsRule s -> stack.Push(s.Items)
                | CssParser.LayerRule l -> stack.Push(l.Items)
                | CssParser.ContainerRule c -> stack.Push(c.Items)
                | CssParser.ScopeRule s -> stack.Push(s.Items)
                | _ -> ()
        // Always keep sans-serif 400 + 700.
        Fonts.resolvedFace [ "DejaVu Sans"; "sans-serif" ] 400 false |> ignore
        Fonts.resolvedFace [ "sans-serif" ] 700 false |> ignore
        if needSystemUi then
            Fonts.resolvedFace [ "system-ui" ] 400 false |> ignore
            if needBold then Fonts.resolvedFace [ "system-ui" ] 700 false |> ignore
            if needItalic then Fonts.resolvedFace [ "system-ui" ] 400 true |> ignore
        if needUiSans then
            Fonts.resolvedFace [ "ui-sans-serif" ] 400 false |> ignore
            if needBold then Fonts.resolvedFace [ "ui-sans-serif" ] 700 false |> ignore
        if needUiSerif then
            Fonts.resolvedFace [ "ui-serif" ] 400 false |> ignore
        if needUiRounded then
            Fonts.resolvedFace [ "ui-rounded" ] 400 false |> ignore
        if needUiMono then
            Fonts.resolvedFace [ "ui-monospace" ] 400 false |> ignore
        if needMono then
            Fonts.resolvedFace [ "monospace"; "Times" ] 400 false |> ignore
            if needBold then Fonts.resolvedFace [ "monospace"; "sans-serif"; "serif" ] 700 false |> ignore
            if needItalic then Fonts.resolvedFace [ "monospace"; "sans-serif"; "serif" ] 400 true |> ignore
        if needSerif then
            Fonts.resolvedFace [ "serif" ] 400 false |> ignore
            if needBold then Fonts.resolvedFace [ "serif" ] 700 false |> ignore
            if needItalic then Fonts.resolvedFace [ "serif" ] 400 true |> ignore
        if needItalic then
            Fonts.resolvedFace [ "sans-serif" ] 400 true |> ignore
            if needBold then Fonts.resolvedFace [ "sans-serif" ] 700 true |> ignore
        for fam in matchedNamed do
            Fonts.resolvedFace [ fam ] 400 false |> ignore
            if needBold then Fonts.resolvedFace [ fam ] 700 false |> ignore
            if needItalic then Fonts.resolvedFace [ fam ] 400 true |> ignore

    let layoutForFrame (doc: VmDocument.Document) =
        // Resize callbacks can change the title or stylesheet before this frame
        // is painted. Refresh only newly dirtied metadata, not pending resources.
        if doc.ResourcesDirty then VmDocument.refreshResources doc
        match doc.Layout with
        | Some previous when not doc.Root.subtreeDirty ->
            if doc.HasScrollStateContainers then
                let newStuck = IncrementalLayout.computeScrollStateStuckMap previous doc.ScrollX doc.ScrollY doc.ViewWidth doc.ViewHeight
                if newStuck <> doc.ScrollStateStuck then
                    doc.ScrollStateStuck <- newStuck
                    mark 8
                    VmDocument.layoutWithFontSettlement settleProbeFonts doc doc.ViewWidth doc.ViewHeight
                else
                    mark 10
                    previous
            else
                mark 10
                previous
        | _ ->
            // A font generation change between the wide and narrow passes loses
            // text preparation and resolved styles. On large system-font pages,
            // queue only the referenced generic stacks/variants before the probe,
            // in one host batch. nextId estimates tree size without a traversal;
            // it only controls prefetch. The probe still settles any other faces it discovers.
            if doc.Cache.Entries.Count = 0 && doc.Factory.nextId > 512
               && not doc.PendingFonts then
                prefetchDocumentSystemFonts doc
                if Fonts.hasPending doc.Fonts then settleProbeFonts doc |> ignore
            mark 8
            VmDocument.layoutWithFontSettlement settleProbeFonts doc doc.ViewWidth doc.ViewHeight

    /// Layout (unless the previous one stands) and paint, reading only the document's store.
    let private renderWithLayout (doc: VmDocument.Document) (precomputedRoot: IncrementalLayout.MLayoutBox option) =
        let width, height = doc.ViewWidth, doc.ViewHeight
        let scrollX, scrollY = doc.ScrollX, doc.ScrollY
        let bandStep = max 256.0 (floor height)
        let bandIdx = int (floor (max 0.0 scrollY / bandStep))
        let bandStart = float bandIdx * bandStep
        let topPad = if bandIdx = 0 then 64.0 else height * 0.5
        let paintMinY = bandStart - topPad
        let paintMaxY = bandStart + bandStep + height * 1.5 + 16.0
        // Always test against the actual painted band bounds, not the last scroll position,
        // so repeated hits cannot drift.
        let coversViewport (prev: LastFramePaint) =
            (scrollY >= prev.PaintedMinY + 16.0 || (prev.BandIdx = 0 && scrollY >= prev.PaintedMinY))
            && scrollY + height <= prev.PaintedMaxY - 16.0
        let root =
            match precomputedRoot with
            | Some r -> r
            | None -> layoutForFrame doc
        mark 2
        doc.Layout <- Some root
        let topLayer = VmDocument.topLayerForPaint doc
        let baseUnchanged =
            match lastFramePaint with
            | Some prev
                when obj.ReferenceEquals(prev.Root, root)
                     && prev.Selection = doc.Selection
                     && prev.InnerScroll = doc.InnerScroll
                     && prev.TopLayer = topLayer
                     && prev.Width = width
                     && prev.Height = height
                     && prev.Scale = doc.LastScale
                     && prev.Epoch = paintEpoch
                     && prev.FontGeneration = doc.Fonts.Generation
                     && coversViewport prev
                     && not doc.ResourcesDirty ->
                Some prev
            | _ -> None
        let waapiRem = Browser.DomBindings.Install.finiteAnimationRemainingMs ()
        let immediateHit =
            match baseUnchanged with
            | Some prev when not prev.HasTimeAnim && not prev.HasScrollAnim ->
                Some (prev.TotalW, prev.TotalH, prev.Background, waapiRem)
            | Some prev when prev.HasTimeAnim && not prev.HasScrollAnim && perfNowMs () = prev.AnimNow ->
                Some (prev.TotalW, prev.TotalH, prev.Background, max prev.CssAnimRemainingMs waapiRem)
            | _ -> None
        match immediateHit with
        | Some (cw, ch, bg, remMs) ->
            mark 3
            let animRemInt = if remMs > 0.0 then int (ceil remMs) else 0
            cw, ch, bg, [], true, animRemInt
        | None ->
            let html, body = canvasBox root
            // CSS 2.1 §14.2: a root with no background (a transparent colour is none) takes the
            // body's. TodoMVC's body #f5f5f5 was left on the 850px body box over a white canvas.
            let opaqueBg (c: DrawOp.Color option) = c |> Option.filter (fun c -> c.A > 0uy)
            let background =
                match opaqueBg html.style.BackgroundColor with
                | Some c -> c
                | None -> body |> Option.bind (fun b -> opaqueBg b.style.BackgroundColor) |> Option.defaultValue DrawOp.Color.white
            let imageUrl =
                match html.style.BackgroundImage with
                | Some url -> Some url
                | None -> body |> Option.bind (fun b -> b.style.BackgroundImage)
            let bgOps =
                match imageUrl with
                | Some url ->
                    match ResourceStore.image url with
                    | ResourceStore.ImageReady bitmap when bitmap.W > 0 && bitmap.H > 0 ->
                        let iw, ih = float bitmap.W, float bitmap.H
                        let s = max (width / iw) (height / ih)
                        let w, h = iw * s, ih * s
                        [ DrawOp.Save
                          DrawOp.TranslateViewportFixed
                          DrawOp.DrawImage((width - w) / 2.0, (height - h) / 2.0, w, h, bitmap)
                          DrawOp.Restore ]
                    | _ -> []
                | None -> []
            let totalW, totalH =
                match lastFramePaint, doc.LastPaintOnlyPatch with
                | Some prev, Some (patchPrevRoot, patchNewRoot, _)
                    when obj.ReferenceEquals(prev.Root, patchPrevRoot)
                         && obj.ReferenceEquals(root, patchNewRoot)
                         && prev.Width = width && prev.Height = height
                         && prev.Scale = doc.LastScale
                         && prev.Epoch = paintEpoch
                         && prev.BandIdx = bandIdx ->
                    prev.TotalW, prev.TotalH
                | _ ->
                    let w, h =
                        match doc.LastContentExtent with
                        | Some (cachedRoot, cw, ch) when obj.ReferenceEquals(cachedRoot, root) -> cw, ch
                        | _ -> extent root
                    max width w, max height h
            let animOverrides, hasTimeAnim, hasScrollAnim, cssAnimRemainingMs, animNow =
                buildCssAnimationOverrides doc root width height totalW totalH scrollX scrollY
            let finiteAnimRemainingMs = max cssAnimRemainingMs waapiRem
            let animUnchangedHit =
                match baseUnchanged with
                | Some prev
                    when (prev.HasTimeAnim || prev.HasScrollAnim)
                         && prev.TotalW = totalW && prev.TotalH = totalH
                         && prev.Background = background
                         && (obj.ReferenceEquals(animOverrides, prev.AnimOverrides)
                             || (animOverrides.Count = prev.AnimOverrides.Count && animOverrides = prev.AnimOverrides)) ->
                    Some prev
                | _ -> None
            match animUnchangedHit with
            | Some prev ->
                lastFramePaint <-
                    Some { prev with
                             HasTimeAnim = hasTimeAnim
                             HasScrollAnim = hasScrollAnim
                             AnimNow = animNow
                             AnimOverrides = animOverrides
                             CssAnimRemainingMs = cssAnimRemainingMs }
                mark 3
                let animRemInt = if finiteAnimRemainingMs > 0.0 then int (ceil finiteAnimRemainingMs) else 0
                prev.TotalW, prev.TotalH, prev.Background, [], true, animRemInt
            | None ->
            // The persistent selection and DOM live in the traced document root.
            // Paint's legacy globals are borrowed only for this synchronous call.
            let oldSelection = Browser.Selection.currentSelection
            let oldRoot = Browser.Selection.domRoot
            let oldEditable = Browser.Selection.focusedEditableId
            let oldScroll = Paint.scrollState
            let oldViewport = Paint.viewportPaintContext
            let oldScrollIndependent = Paint.scrollIndependentLayers
            let oldOverlayScrollbars = Paint.overlayScrollbars
            let oldScrollDepBg = Paint.usedScrollDependentBackground
            let oldTextNodes = Paint.selectionTextNodes
            let oldTextOffsets = Paint.selectionTextOffsets
            let oldStyleOverrides = Paint.styleOverrides
            let mutable scrollDepBg = false
            let preReady =
                doc.ReadyState = "complete"
                && doc.PendingImages.IsEmpty
                && doc.ResourceEvents.Count = 0
                && not doc.PendingFonts
                && not (ResourceStore.hasPending doc.Resources)
                && not (Fonts.hasPending doc.Fonts)
            let patchRectOpt =
                let candidate = doc.LastPaintOnlyPatch
                doc.LastPaintOnlyPatch <- None
                match lastFramePaint, candidate with
                | Some prev, Some (patchPrevRoot, patchNewRoot, dirty)
                    when preReady
                         && lastPatchDepth < maxPatchDepth
                         && obj.ReferenceEquals(prev.Root, patchPrevRoot)
                         && obj.ReferenceEquals(root, patchNewRoot)
                         && prev.Selection = doc.Selection && doc.Selection.IsNone
                         && prev.InnerScroll = doc.InnerScroll
                         && prev.TopLayer = topLayer && topLayer.IsEmpty
                         && prev.Width = width && prev.Height = height
                         && prev.Scale = doc.LastScale
                         && prev.Epoch = paintEpoch
                         && prev.BandIdx = bandIdx
                         && prev.TotalW = totalW && prev.TotalH = totalH
                         && prev.Background = background
                         && bgOps.IsEmpty
                         && animOverrides.IsEmpty
                         && not hasTimeAnim
                         && not hasScrollAnim
                         && not doc.ResourcesDirty
                         && Browser.Selection.focusedEditableId.IsNone
                         && dirty.width > 0.0 && dirty.height > 0.0
                         && not (System.Double.IsNaN dirty.x || System.Double.IsNaN dirty.y || System.Double.IsNaN dirty.width || System.Double.IsNaN dirty.height) ->
                    let dx0 = max scrollX dirty.x
                    let dy0 = max scrollY dirty.y
                    let dx1 = min (scrollX + width) (dirty.x + dirty.width)
                    let dy1 = min (scrollY + height) (dirty.y + dirty.height)
                    if dx1 <= dx0 || dy1 <= dy0 then
                        Some (dirty.x, dirty.y, 0.0, 0.0)
                    elif (dx1 - dx0) * (dy1 - dy0) <= 0.5 * width * height then
                        Some (dx0, dy0, dx1 - dx0, dy1 - dy0)
                    else None
                | _ -> None
            let useBand = scrollY >= paintMinY && scrollY + height <= paintMaxY
            let actualMinY = if useBand then paintMinY else scrollY - height * 0.5
            let actualMaxY = if useBand then paintMaxY else scrollY + height * 1.5
            let mutable usedDamagePatch = false
            let ops =
                try
                    Browser.Selection.currentSelection <- doc.Selection
                    Browser.Selection.domRoot <- Some doc.Root
                    Browser.Selection.focusedEditableId <- None
                    Paint.scrollState <- doc.InnerScroll
                    Paint.setViewportPaintContext scrollX scrollY width height
                    Paint.scrollIndependentLayers <- true
                    Paint.overlayScrollbars <- doc.OverlayScrollbars
                    Paint.usedScrollDependentBackground <- false
                    Paint.selectionTextNodes <-
                        match doc.Selection with
                        | Some _ ->
                            let mutable m = Map.empty
                            for KeyValue(k, v) in doc.Nodes do
                                m <- Map.add k v m
                            Some m
                        | None -> None
                    Paint.selectionTextOffsets <- Map.empty
                    Paint.topLayer <- topLayer
                    Paint.styleOverrides <- animOverrides
                    let stacking =
                        if animOverrides.IsEmpty then VmDocument.stackingFor doc root
                        else IncrementalLayout.stackingPlanWithOverrides animOverrides root
                    let result =
                        match patchRectOpt with
                        | Some (dx, dy, dw, dh) ->
                            let patchOps =
                                if dw <= 0.0 || dh <= 0.0 then []
                                else Paint.paintWithStackingClipRect dx dy (dx + dw) (dy + dh) stacking root
                            if Paint.usedScrollDependentBackground then
                                bgOps @ Paint.paintWithStackingViewport actualMinY actualMaxY stacking root
                            else
                                usedDamagePatch <- true
                                [ DrawOp.DamagePatch(dx, dy, dw, dh, background, patchOps) ]
                        | None ->
                            bgOps @ Paint.paintWithStackingViewport actualMinY actualMaxY stacking root
                    scrollDepBg <- scrollDepBg || Paint.usedScrollDependentBackground
                    result
                finally
                    Browser.Selection.currentSelection <- oldSelection
                    Browser.Selection.domRoot <- oldRoot
                    Browser.Selection.focusedEditableId <- oldEditable
                    Paint.scrollState <- oldScroll
                    Paint.viewportPaintContext <- oldViewport
                    Paint.scrollIndependentLayers <- oldScrollIndependent
                    Paint.overlayScrollbars <- oldOverlayScrollbars
                    Paint.usedScrollDependentBackground <- oldScrollDepBg
                    Paint.selectionTextNodes <- oldTextNodes
                    Paint.selectionTextOffsets <- oldTextOffsets
                    Paint.styleOverrides <- oldStyleOverrides
                    Paint.topLayer <- []
            if not scrollDepBg then
                lastPatchDepth <- if preReady && usedDamagePatch then lastPatchDepth + 1 else 0
                lastFramePaint <-
                    Some { Root = root
                           Selection = doc.Selection
                           InnerScroll = doc.InnerScroll
                           TopLayer = topLayer
                           Width = width
                           Height = height
                           Scale = doc.LastScale
                           Epoch = paintEpoch
                           FontGeneration = doc.Fonts.Generation
                           BandIdx = bandIdx
                           PaintedMinY = actualMinY
                           PaintedMaxY = actualMaxY
                           TotalW = totalW
                           TotalH = totalH
                           Background = background
                           HasTimeAnim = hasTimeAnim
                           HasScrollAnim = hasScrollAnim
                           AnimNow = animNow
                           AnimOverrides = animOverrides
                           CssAnimRemainingMs = cssAnimRemainingMs }
            else
                lastPatchDepth <- 0
                lastFramePaint <- None
            mark 3
            let animRemInt = if finiteAnimRemainingMs > 0.0 then int (ceil finiteAnimRemainingMs) else 0
            totalW, totalH, background, ops, false, animRemInt

    let mutable unreadyFrames = 0
    let mutable unreadySinceMs = -1L
    let mutable unreadySlowLogged = false

    /// Clears all per-document caches in DocumentRuntime (paint, keyframes, extent, readiness,
    /// media-query, web-font answers) while preserving `systemFaceCache` across warm resets.
    let resetDocumentCaches () =
        resetPaintCache ()
        match cmdBufBuilder with
        | Some b ->
            Browser.VmWire.resetCmdBufBuilder b
            cmdBufBuilder <- None
        | None -> ()
        lastExtentRoot <- None
        lastExtentSize <- (0.0, 0.0)
        resolvedKeyframeCache.Clear()
        lastAnimDoc <- null
        lastAnimRoot <- null
        lastAnimSheet <- null
        lastHasAnim <- false
        unreadyFrames <- 0
        unreadySinceMs <- -1L
        unreadySlowLogged <- false

    /// A document whose frames stay not ready says once, on stderr, what holds them: the shell
    /// gives up on a ready frame after 30 s.
    let noteReadiness (doc: VmDocument.Document) (ready: bool) =
        if ready then
            unreadyFrames <- 0
            unreadySinceMs <- -1L
            unreadySlowLogged <- false
        else
            let nowMs = Browser.DomBindings.Files.now ()
            if unreadySinceMs < 0L then unreadySinceMs <- nowMs
            let elapsedMs = nowMs - unreadySinceMs
            unreadyFrames <- unreadyFrames + 1
            let logElapsed = not unreadySlowLogged && elapsedMs > 10000L
            if logElapsed then unreadySlowLogged <- true
            // At 5 and 20 as well: heavy pages may make fewer than 20 frames in 30 s.
            if unreadyFrames = 5 || unreadyFrames = 20 || unreadyFrames = 200 || logElapsed then
                let images = ResourceStore.pendingImages doc.Resources
                let documents = ResourceStore.pendingDocuments doc.Resources
                let first (urls: string list) = match urls with [] -> "" | url :: _ -> url
                eprintfn "[vm-document] not ready after %d frames (%dms): readyState=%s pendingImages=%d (%s) pendingDocuments=%d (%s) imageElements=%d resourceEvents=%d lifecycleEvents=%d pendingFonts=%s fontsPending=%s asyncScripts=%d deferredScripts=%d dynamicScripts=%d pendingStyles=%s pendingFrames=%s"
                    unreadyFrames elapsedMs doc.ReadyState images.Length (first images) documents.Length (first documents)
                    doc.PendingImages.Length doc.ResourceEvents.Count doc.LifecycleEvents.Count
                    (if doc.PendingFonts then "yes" else "no") (if Fonts.hasPending doc.Fonts then "yes" else "no")
                    doc.AsyncScripts.Count doc.DeferredScripts.Count doc.DynamicScripts.Count
                    (if doc.PendingStyles then "yes" else "no") (if doc.PendingFrames then "yes" else "no")

    /// A frame publishes one coherent layout and paint. Requests first discovered during
    /// layout or paint are settled before a later frame, rather than replaying this one.
    let frame (doc: VmDocument.Document) =
        mark 1
        ImageSource.setDevicePixelRatio doc.LastScale
        let w = Browser.DomBindings.Types.world ()
        let sampled : (IncrementalLayout.MLayoutBox * float * float * float * float * float) option ref = ref None
        let sameSampled () =
            match sampled.Value, doc.Layout with
            | Some (r, vw, vh, scale, sx, sy), Some cur
                when obj.ReferenceEquals(r, cur)
                     && vw = doc.ViewWidth && vh = doc.ViewHeight
                     && scale = doc.LastScale
                     && sx = doc.ScrollX && sy = doc.ScrollY
                     && not doc.Root.subtreeDirty && not doc.ResourcesDirty -> Some r
            | _ -> None
        if not w.ResizeObservers.IsEmpty then
            let saved = Browser.DomBindings.Events.enterHostTask ()
            try
                let sampleLayout () =
                    match sameSampled () with
                    | Some r -> r
                    | None ->
                        let r = layoutForFrame doc
                        sampled.Value <- Some (r, doc.ViewWidth, doc.ViewHeight, doc.LastScale, doc.ScrollX, doc.ScrollY)
                        r
                if Browser.DomBindings.Observers.Resize.sample sampleLayout doc then
                    Browser.DomBindings.Events.reportResizeLoopError ()
                    w.RequestResizeFrame ()
            finally Browser.DomBindings.Events.leaveHostTask saved
        flushCanvases doc.Canvases
        renderWithLayout doc (sameSampled ())

module private Crypto =
    open Browser
    open Browser.DomBindings

    let install (realm: Binding.Realm) =
        let prototype = Binding.defineInterface realm "Crypto" None 0 None
        let crypto = JsInterop.newObject ()
        Binding.setPrototype realm crypto prototype
        Binding.defineValue realm realm.Global "crypto" crypto false true true
        let checkReceiver this =
            if not (JsInterop.strictEquals this crypto) then Binding.typeError<unit> "Illegal invocation"

        // Capture intrinsic getters before page scripts can shadow them on a view.
        let uint8 = JsInterop.get realm.Global "Uint8Array"
        let arrayBuffer = JsInterop.get realm.Global "ArrayBuffer"
        let isView = JsInterop.get arrayBuffer "isView"
        let typedProto = Binding.callMethod realm.ObjectCtor "getPrototypeOf" [ JsInterop.get uint8 "prototype" ]
        let getter key =
            JsInterop.get (Binding.callMethod realm.ObjectCtor "getOwnPropertyDescriptor" [ typedProto; key ]) "get"
        let kind = getter realm.ToStringTag
        let buffer = getter (JsInterop.ofString "buffer")
        let byteOffset = getter (JsInterop.ofString "byteOffset")
        let byteLength = getter (JsInterop.ofString "byteLength")
        Binding.operation1 realm prototype "getRandomValues" 1 (fun this count value ->
            checkReceiver this
            Binding.requireArgumentCount "Crypto" "getRandomValues" 1 count
            match JsInterop.toString (Binding.callWith kind value []) with
            | "Int8Array" | "Uint8Array" | "Uint8ClampedArray"
            | "Int16Array" | "Uint16Array" | "Int32Array" | "Uint32Array"
            | "BigInt64Array" | "BigUint64Array" ->
                let length = JsInterop.toNumber (Binding.callWith byteLength value [])
                if length > float VmWire.MaxRandomBytes then
                    Binding.throwDomException<JsValue> "QuotaExceededError" "The requested view exceeds 65536 bytes."
                else
                    let length = int length
                    if length <> 0 then
                        let bytes = DocumentRuntime.randomBytes length
                        let view = Binding.construct realm uint8
                                       [ Binding.callWith buffer value []; Binding.callWith byteOffset value []
                                         JsInterop.ofInt length ]
                        for i in 0 .. length - 1 do JsInterop.setIndex view i (JsInterop.ofInt (int bytes.[i]))
                    value
            | _ when JsInterop.toBoolean (Binding.callWith isView arrayBuffer [ value ]) ->
                Binding.throwDomException<JsValue> "TypeMismatchError" "An integer typed array is required."
            | _ -> Binding.typeError<JsValue> "An ArrayBufferView is required.")
        Binding.operation0 realm prototype "randomUUID" 0 (fun this _ ->
            checkReceiver this
            let bytes = DocumentRuntime.randomBytes 16
            let hex = "0123456789abcdef"
            let uuid = System.Text.StringBuilder(36)
            for i in 0 .. 15 do
                if i = 4 || i = 6 || i = 8 || i = 10 then uuid.Append('-') |> ignore
                let b = int bytes.[i]
                let b = if i = 6 then (b &&& 15) ||| 64 elif i = 8 then (b &&& 63) ||| 128 else b
                uuid.Append(hex.[b >>> 4]) |> ignore
                uuid.Append(hex.[b &&& 15]) |> ignore
            JsInterop.ofString (uuid.ToString()))

module private Compression =
    open Browser
    open Browser.DomBindings

    let install (realm: Binding.Realm) =
        Binding.defineInterface realm "DecompressionStream" None 1 (Some (fun this args ->
            let thisObj = Binding.constructed realm this this
            Binding.requireArgumentCount "DecompressionStream" "constructor" 1 (JsInterop.ofInt (JsInterop.arrayLength args))
            let fmt = JsInterop.toString (JsInterop.getIndex args 0)
            if fmt <> "gzip" && fmt <> "deflate" && fmt <> "deflate-raw" then
                Binding.typeError<JsValue> (sprintf "Unsupported compression format: %s" fmt)
            else
                let chunks = System.Collections.Generic.List<byte[]>()
                let transformer = JsInterop.newObject ()
                JsInterop.set transformer "transform"
                    (JsInterop.export2 "transform" 2 (fun _ _ chunk _ctrl ->
                        match Files.bufferSourceBytes chunk with
                        | Some bs ->
                            if bs.Length > 0 then chunks.Add(bs)
                            JsInterop.undefined ()
                        | None -> Binding.typeError<JsValue> "Chunk must be an ArrayBuffer or ArrayBufferView"))
                JsInterop.set transformer "flush"
                    (JsInterop.export1 "flush" 1 (fun _ _ ctrl ->
                        let mutable total = 0
                        for c in chunks do total <- total + c.Length
                        let combined = Array.zeroCreate<byte> total
                        let mutable offset = 0
                        for c in chunks do
                            Array.blit c 0 combined offset c.Length
                            offset <- offset + c.Length
                        chunks.Clear()
                        match DocumentRuntime.decompress fmt combined with
                        | Ok outBytes ->
                            if outBytes.Length > 0 then
                                Binding.callMethod ctrl "enqueue" [ Files.toUint8Array outBytes ] |> ignore
                            JsInterop.undefined ()
                        | Error msg -> Binding.typeError<JsValue> msg))
                let ts = Binding.construct realm (JsInterop.get realm.Global "TransformStream") [ transformer ]
                JsInterop.set thisObj "readable" (JsInterop.get ts "readable")
                JsInterop.set thisObj "writable" (JsInterop.get ts "writable")
                thisObj))
        |> ignore

module private DocumentJs =
    let private table (doc: VmDocument.Document) =
        match doc.Operations with
        | Some operations -> operations
        | None -> failwith "VM document runtime is not installed"

    let private invoke doc name arguments =
        let operations = table doc
        JsInterop.invoke (JsInterop.get operations name) operations arguments

    let private invoke0 doc name =
        invoke doc name (JsInterop.get (table doc) "emptyArguments") |> ignore

    let sampleIntersections doc =
        if JsInterop.toBoolean (JsInterop.get (table doc) "observingIntersections") then
            invoke0 doc "sampleIntersections"

    let mutable private nativeJsJitAvailable : bool option = None

    let private executeScriptNative doc source =
        let arguments = JsInterop.newArray 1
        JsInterop.setIndex arguments 0 (JsInterop.ofString source)
        invoke doc "executeScript" arguments |> JsInterop.toBoolean

    let private hasNativeJsJit doc =
        match nativeJsJitAvailable with
        | Some v -> v
        | None ->
            let ok = executeScriptNative doc "1"
            nativeJsJitAvailable <- Some ok
            ok

    let private executeScript doc source =
        if executeScriptNative doc source then true
        elif not (hasNativeJsJit doc) then Browser.JsFallbackInterp.eval source
        else false

    /// The specifiers the host resolved for module graphs since the last call join the
    /// document's resolved module set (HTML "add module to resolved module set").
    let private takeResolvedModules (doc: VmDocument.Document) =
        let taken = invoke doc "takeResolvedModules" (JsInterop.get (table doc) "emptyArguments")
        let chain = int (JsInterop.toNumber taken)
        if chain > 0 then
            let text =
                try DocumentRuntime.utf8 chain
                finally Native.hostBufferRelease chain |> ignore
            doc.ResolvedModules.AddRange(ImportMap.parseRecords text)

    let private executePageScript (doc: VmDocument.Document) source isModule url =
        let arguments = JsInterop.newArray 3
        let value =
            match source with
            | VmDocument.ScriptText text -> JsInterop.ofString text
            | VmDocument.ScriptBuffer chain -> JsInterop.ofInt chain
        JsInterop.setIndex arguments 0 value
        // The module's URL; for a classic script the URL its errors are reported with.
        JsInterop.setIndex arguments 1 (JsInterop.ofString url)
        let isInline = doc.RunningScript.Value.SourceUrl.IsNone
        if isModule then
            // The document's inline module entries are distinct even when their script URLs
            // are the same. External entries can share their URL identity with imports.
            let baseUrl = if isInline then VmDocument.documentBaseUrl doc else url
            let identity = if isInline then "0" else "1"
            JsInterop.setIndex arguments 2 (JsInterop.ofString (baseUrl + "\n" + ImportMap.serialize doc.ImportMap + "\n" + identity))
        else
            JsInterop.setIndex arguments 2 (JsInterop.ofString (if isInline then "" else url))
        // Custom element reactions waiting in the backup element queue run before a script
        // (HTML "execute the script element": the parser's "perform a microtask checkpoint").
        Browser.DomBindings.Reactions.flushBackup ()
        let nativeOk =
            invoke doc (if isModule then "executeModuleScript" else "executePageScript") arguments
            |> JsInterop.toBoolean
        let succeeded =
            if nativeOk || isModule then nativeOk
            elif not (hasNativeJsJit doc) then
                let scriptText =
                    match source with
                    | VmDocument.ScriptText text -> text
                    | VmDocument.ScriptBuffer chain -> DocumentRuntime.utf8 chain
                Browser.JsFallbackInterp.eval scriptText
            else false
        if isModule then takeResolvedModules doc
        succeeded

    let private lifecycle (doc: VmDocument.Document) target eventType bubbles =
        ignore doc
        let saved = Browser.DomBindings.Events.enterHostTask ()
        try Browser.DomBindings.Events.dispatchLifecycle target eventType bubbles
        finally Browser.DomBindings.Events.leaveHostTask saved

    let rec private containsNode id nodes =
        match nodes with
        | [] -> false
        | (node: MutableDom.DomNode) :: rest -> node.id = id || containsNode id rest

    let setImageViewport (doc: VmDocument.Document) =
        ImageSource.setViewport doc.ViewWidth doc.ViewHeight
        ImageSource.setDevicePixelRatio doc.LastScale

    let private prepareLayout (doc: VmDocument.Document) =
        VmDocument.refreshResources doc
        DocumentRuntime.install doc.Resources doc.Fonts
        // A layout a script asked for: the font answers that arrived come first.
        DocumentRuntime.settleFonts doc
        setImageViewport doc

    let private selectedImage doc node =
        VmDocument.refreshResources doc
        // Intrinsic image state does not depend on layout or the system font faces.
        setImageViewport doc
        // Layout and paint request the selected URL as written in the document. Resolution
        // belongs to settle, when the store's pending key is sent to the host.
        ImageSource.selectWithDensityForNode node

    /// complete / naturalWidth / naturalHeight of an <img>, from the document's resource store
    /// (a lookup requests the image; the next settle delivers it).
    let private imageStateFor (doc: VmDocument.Document) source =
        match source with
        | None -> 0L
        | Some (url, density) ->
            ResourceStore.install doc.Resources
            let loaded (width: int) (height: int) =
                let width = int64 (float width / density) |> min 1048575L |> max 0L
                let height = int64 (float height / density) |> min 1048575L |> max 0L
                (2L <<< 40) ||| (width <<< 20) ||| height
            match ResourceStore.image url with
            | ResourceStore.ImagePending -> 1L <<< 40
            | ResourceStore.ImageReady bitmap -> loaded bitmap.W bitmap.H
            | ResourceStore.SvgReady (_, size) ->
                let width, height = size |> Option.defaultValue (0, 0)
                loaded width height
            | ResourceStore.ImageFailed _ -> 3L <<< 40

    let private mediaResource (node: MutableDom.DomNode) =
        if node.mediaResource = 0 then
            node.mediaResource <-
                DocumentRuntime.query (fun w -> w.Byte 10) (fun r ->
                    match r.Byte () with
                    | 11 ->
                        let resource = VmWire.readInt r
                        if resource <= 0 then failwith "Invalid media resource"
                        resource
                    | 2 -> failwith (VmWire.readString r)
                    | _ -> failwith "Unexpected media allocation response")
        node.mediaResource

    let private mediaQuery resource tag payload =
        DocumentRuntime.query
            (fun w -> w.Byte tag; VmWire.writeInt w resource; payload w)
            (fun r ->
                match r.Byte () with
                | 9 -> ()
                | 2 -> failwith (VmWire.readString r)
                | _ -> failwith "Unexpected media command response")

    let private mediaCommand (doc: VmDocument.Document) node tag payload =
        mediaQuery (mediaResource node) tag payload
        if not (containsNode node.id doc.PendingMedia) then
            doc.PendingMedia <- node :: doc.PendingMedia

    // Hosts advertising bit 16 in query 201 can play audio-only resources
    // and accept seeks and gain changes. ThinDomRuntime owns the writable
    // DOM properties. Sample them before a poll overwrites currentTime,
    // including for paused elements which aren't on the active poll list.
    type private MediaControls =
        { Node: MutableDom.DomNode
          mutable Time: float
          mutable Muted: bool
          mutable Volume: float }

    let mutable private extendedMedia = false
    let mutable private controls: MediaControls list = []
    let private liveRanges = ResizeArray<Browser.DomBindings.Types.RangeState>()
    let mutable private currentNormalizeDoc : VmDocument.Document option = None
    let mutable private currentNormalizeCtx : VmDom.Context option = None
    let mutable private domPatched = false

    let private trackRangeValue (value: JsValue) =
        match JsInterop.tryShared<Browser.DomBindings.Types.RangeState> value with
        | Some r -> liveRanges.Add r
        | None -> ()
        value

    let private childIndexOf (node: MutableDom.DomNode) =
        let mutable i = 0L
        let mutable sib = node.previousSibling
        while sib.IsSome do
            i <- i + 1L
            sib <- sib.Value.previousSibling
        i

    let private adjustRangesForRemovedChild (parent: MutableDom.DomNode) (node: MutableDom.DomNode) (index: int64) =
        let nid = node.id
        let pid = parent.id
        for i in 0 .. liveRanges.Count - 1 do
            let r = liveRanges.[i]
            if r.StartNode.id = nid then
                r.StartNode <- parent
                r.StartOffset <- index
            elif r.StartNode.id = pid && r.StartOffset > index then
                r.StartOffset <- r.StartOffset - 1L
            if r.EndNode.id = nid then
                r.EndNode <- parent
                r.EndOffset <- index
            elif r.EndNode.id = pid && r.EndOffset > index then
                r.EndOffset <- r.EndOffset - 1L

    let private adjustRangesForMergedText
        (parent: MutableDom.DomNode)
        (target: MutableDom.DomNode)
        (currentNode: MutableDom.DomNode)
        (currentIdx: int64)
        (length: int64) =
        let cid = currentNode.id
        let pid = parent.id
        for i in 0 .. liveRanges.Count - 1 do
            let r = liveRanges.[i]
            if r.StartNode.id = cid then
                r.StartNode <- target
                r.StartOffset <- r.StartOffset + length
            elif r.StartNode.id = pid && r.StartOffset = currentIdx then
                r.StartNode <- target
                r.StartOffset <- length
            if r.EndNode.id = cid then
                r.EndNode <- target
                r.EndOffset <- r.EndOffset + length
            elif r.EndNode.id = pid && r.EndOffset = currentIdx then
                r.EndNode <- target
                r.EndOffset <- length

    let rec private normalizeNodeWithRanges (ctx: VmDom.Context) (self: MutableDom.DomNode) =
        let mutable child = self.firstChild
        while child.IsSome do
            let node = child.Value
            let next = node.nextSibling
            match node.kind with
            | MutableDom.TextNode data ->
                let mutable length = int64 data.Length
                if length = 0L then
                    let idx = childIndexOf node
                    MutableDom.removeChild self node
                    if liveRanges.Count > 0 then adjustRangesForRemovedChild self node idx
                    child <- next
                else
                    let mutable text = data
                    let mutable following = next
                    let merged = ResizeArray<MutableDom.DomNode>()
                    let mutable curIdx = childIndexOf node + 1L
                    while following.IsSome && MutableDom.nodeKind following.Value = 3 do
                        let n = following.Value
                        let more = match n.kind with MutableDom.TextNode m -> m | _ -> ""
                        text <- text + more
                        if liveRanges.Count > 0 then
                            adjustRangesForMergedText self node n curIdx length
                        length <- length + int64 more.Length
                        merged.Add n
                        curIdx <- curIdx + 1L
                        following <- n.nextSibling
                    if merged.Count > 0 then
                        if text <> data then MutableDom.setCharacterData node text
                        for i in 0 .. merged.Count - 1 do
                            let n = merged.[i]
                            let idx = childIndexOf n
                            MutableDom.removeChild self n
                            if liveRanges.Count > 0 then adjustRangesForRemovedChild self n idx
                    child <- following
            | _ ->
                normalizeNodeWithRanges ctx node
                child <- next
        VmDom.notifyScriptMutation ctx self

    let private forgetControls id =
        controls <- controls |> List.filter (fun state -> state.Node.id <> id)

    let private syncControls doc state =
        let node = state.Node
        let element = Browser.DomBindings.Binding.ofNode node
        let muted = JsInterop.toBoolean (JsInterop.get element "muted")
        let volume = JsInterop.toNumber (JsInterop.get element "volume")
        let position = JsInterop.toNumber (JsInterop.get element "currentTime")
        if volume >= 0.0 && volume <= 1.0 && (volume <> state.Volume || muted <> state.Muted) then
            mediaQuery node.mediaResource 208 (fun w -> VmWire.writeBool w muted; VmWire.writeFloat w volume)
            state.Muted <- muted
            state.Volume <- volume
        if position >= 0.0 && position <= 3155760000.0 && position <> state.Time then
            mediaCommand doc node 207 (fun w -> VmWire.writeFloat w position)
            state.Time <- position
            JsInterop.set element "seeking" (JsInterop.ofBoolean true)
            JsInterop.set element "ended" (JsInterop.ofBoolean false)

    let private clearVideo (doc: VmDocument.Document) (node: MutableDom.DomNode) =
        if doc.Resources.VideoFrames.Remove node.id then DocumentRuntime.bumpPaintEpoch ()
        if doc.Resources.VideoSizes.Remove node.id then VmDocument.invalidateVideoLayout doc node

    let private inputEventDetails (related: MutableDom.DomNode option) eventType bubbles cancelable =
        let details = JsInterop.newObject ()
        JsInterop.set details "type" (JsInterop.ofString eventType)
        JsInterop.set details "bubbles" (JsInterop.ofBoolean bubbles)
        JsInterop.set details "cancelable" (JsInterop.ofBoolean cancelable)
        JsInterop.set details "relatedTarget"
            (match related with Some other -> Browser.DomBindings.Binding.ofNode other | None -> JsInterop.nullValue ())
        details

    let private focusEvent node related eventType bubbles cancelable =
        Browser.DomBindings.Events.dispatchInput node (inputEventDetails related eventType bubbles cancelable)

    let context (doc: VmDocument.Document) : VmDom.Context =
        { Document = doc.DocumentNode
          Factory = doc.Factory
          CurrentScript = fun () -> doc.CurrentScript
          FocusedElement = fun () -> doc.Focused
          SetFocus = VmDocument.setProgrammaticFocus doc focusEvent
          ReadyState = fun () -> doc.ReadyState
          Write = VmDocument.writeDocument doc
          InvalidateLayout = VmDocument.invalidateLayout doc
          ElementCreated = VmDocument.elementCreated doc
          Layout = fun node -> prepareLayout doc; VmDocument.layoutNode doc node
          ElementMetrics = fun node -> prepareLayout doc; VmDocument.elementMetrics doc node
          Cookie = fun () ->
              match doc.CachedCookie with
              | Some cached -> cached
              | None ->
                  let value =
                      DocumentRuntime.query (fun w -> w.Byte Browser.VmWire.CookieQuery; w.Byte 0; Browser.VmWire.writeString w doc.Url) (fun r ->
                          match r.Byte () with
                          | 1 -> Browser.VmWire.readString r
                          | _ -> "")
                  doc.CachedCookie <- Some value
                  value
          SetCookie = fun text ->
              doc.CachedCookie <- None
              DocumentRuntime.query (fun w -> w.Byte Browser.VmWire.CookieQuery; w.Byte 1; Browser.VmWire.writeString w doc.Url; Browser.VmWire.writeString w text) (fun r ->
                  r.Byte () |> ignore)
          SetElementScroll = fun node left top -> prepareLayout doc; VmDocument.setElementScroll doc node left top
          DocumentScrollSize = fun () -> prepareLayout doc; VmDocument.documentScrollSize doc
          ViewportScroll = fun () -> doc.ScrollX, doc.ScrollY
          ElementFromPoint = fun x y -> prepareLayout doc; VmDocument.elementFromPoint doc x y
          IntersectionBoxes = fun ids -> (doc.ViewWidth, doc.ViewHeight), VmDocument.intersectionBoxes doc ids
          ComputedStyle = fun node name -> prepareLayout doc; VmDocument.computedStyle doc node name
          ImageState = fun node -> imageStateFor doc (selectedImage doc node)
          ReadCanvasPixels = fun node w h sx sy sw sh -> DocumentRuntime.readCanvasPixels doc.Canvases node.id w h sx sy sw sh
          CanvasToDataUrl = fun node w h mimeType -> DocumentRuntime.canvasToDataUrl doc.Canvases node.id w h mimeType
          ScriptAttached = fun node ->
              // A module running now resolved its graph before its body: an import map it
              // inserts merges against those specifiers too.
              match node.kind with
              | MutableDom.ElementNode ("script", attrs, _, _) when HtmlParser.isImportMapType (Map.tryFind "type" attrs) ->
                  takeResolvedModules doc
              | _ -> ()
              VmDocument.scriptAttached doc (executeScript doc) node
          ScriptReadyState = VmDocument.scriptReadyState doc
          UrlChanged = fun relative ->
              let absolute = DocumentRuntime.resolve (VmDocument.documentBaseUrl doc) relative
              VmDocument.updateUrl doc absolute
              absolute
          LocationComponent = fun part -> DocumentRuntime.locationComponent doc part
          ViewportWidth = fun () -> int (doc.ViewWidth / doc.LastScale)
          ViewportHeight = fun () -> int (doc.ViewHeight / doc.LastScale)
          DevicePixelRatio = fun () -> doc.LastScale
          MatchMedia = fun query ->
              let scale = if doc.LastScale > 0.0 then doc.LastScale else 1.0
              DocumentRuntime.matchMedia query (doc.ViewWidth / scale) (doc.ViewHeight / scale)
          ResolveUrl = fun url ->
              DocumentRuntime.resolve (VmDocument.documentBaseUrl doc) url
          ModuleResolution = fun () -> VmDocument.documentBaseUrl doc + "\n" + ImportMap.serialize doc.ImportMap
          FrameResource = fun url ->
              match Map.tryFind url doc.Iframes with
              | Some (Ok frame) -> Some frame
              | _ -> None
          ExtendedMedia = extendedMedia
          MediaLoadSrc = fun node url loop ->
              clearVideo doc node
              mediaCommand doc node 11 (fun w -> VmWire.writeString w url; VmWire.writeBool w loop)
              if extendedMedia then
                  forgetControls node.id
                  controls <- { Node = node; Time = 0.0; Muted = false; Volume = -1.0 } :: controls
          MediaUnload = fun node ->
              if node.mediaResource <> 0 then
                  mediaQuery node.mediaResource 26 (fun _ -> ())
                  if extendedMedia then forgetControls node.id
                  clearVideo doc node
                  doc.PendingMedia <- doc.PendingMedia |> List.filter (fun pending -> pending.id <> node.id)
          MediaPlay = fun node ->
              for state in controls do
                  if state.Node.id = node.id then syncControls doc state
              mediaCommand doc node 12 (fun _ -> ())
          MediaPause = fun node -> mediaCommand doc node 13 (fun _ -> ())
          MediaMseAttach = fun node resource ->
              if extendedMedia then forgetControls node.id
              clearVideo doc node
              mediaCommand doc node 14 (fun w -> VmWire.writeInt w resource)
          MediaLoop = fun node loop ->
              if node.mediaResource <> 0 then
                  mediaQuery node.mediaResource 25 (fun w -> VmWire.writeBool w loop)
          MediaBindSrcObject = fun node active ->
              if active then
                  mediaResource node |> ignore
                  if not (containsNode node.id doc.PendingMedia) then
                      doc.PendingMedia <- node :: doc.PendingMedia
              else
                  clearVideo doc node
                  doc.PendingMedia <- doc.PendingMedia |> List.filter (fun pending -> pending.id <> node.id)
          IdbQuery = fun write read -> DocumentRuntime.query (fun w -> w.Byte IdbWire.QueryTag; write w) read }

    let initialize doc features =
        extendedMedia <- features &&& 16 <> 0
        controls <- []
        let operations = VmDom.createOperations (context doc)
        JsInterop.set operations "emptyArguments" (JsInterop.newArray 0)
        doc.Operations <- Some operations
        JsInterop.set (JsInterop.globalThis()) "__browserVmDomOperations" operations

    /// Set while the host dispatches an input event: a link the DOM activates meanwhile is
    /// followed in the input's result.
    let mutable private inInput = false
    let mutable private inputLinks : MutableDom.DomNode list = []

    /// The activation behaviour of a link (Events.fs): in an input, the input's result follows
    /// it; otherwise (a script's click) location.assign does.
    let private followHyperlink (doc: VmDocument.Document) (node: MutableDom.DomNode) =
        if inInput then inputLinks <- node :: inputLinks
        else
            match MutableDom.getAttribute node "href" with
            | Some href ->
                let url = doc.Host.Resolve (VmDocument.documentBaseUrl doc) href
                let location = JsInterop.get (JsInterop.globalThis()) "location"
                let assign = JsInterop.get location "assign"
                if JsInterop.isCallable assign then
                    let arguments = JsInterop.newArray 1
                    JsInterop.setIndex arguments 0 (JsInterop.ofString url)
                    JsInterop.invoke assign location arguments |> ignore
            | None -> ()

    /// A form submission (Events.submitForm): the action resolved against the document's base
    /// URL (empty: the document's URL); GET replaces the URL's query with the entry list, POST
    /// sends it as the body. The host navigates (query 23).
    let private submitForm (doc: VmDocument.Document) (httpMethod: string) (action: string) (contentType: string) (body: string) =
        let resolved = if action = "" then doc.Url else doc.Host.Resolve (VmDocument.documentBaseUrl doc) action
        let url =
            if httpMethod = "get" && not (resolved.StartsWith("javascript:", System.StringComparison.OrdinalIgnoreCase)) then
                let hashAt = resolved.IndexOf('#')
                let withoutFragment = if hashAt >= 0 then resolved.Substring(0, hashAt) else resolved
                let fragment = if hashAt >= 0 then resolved.Substring(hashAt) else ""
                let queryAt = withoutFragment.IndexOf('?')
                (if queryAt >= 0 then withoutFragment.Substring(0, queryAt) else withoutFragment) + "?" + body + fragment
            else resolved
        DocumentRuntime.query
            (fun w ->
                w.Byte 23
                VmWire.writeString w httpMethod
                VmWire.writeString w url
                VmWire.writeString w contentType
                VmWire.writeString w body)
            (fun r ->
                match r.Byte () with
                | 9 -> ()
                | 2 -> failwith (VmWire.readString r)
                | _ -> failwith "Unexpected form submission response")

    let finishInstall doc navigationType =
        let ctx = context doc
        VmDom.finishInstall ctx (table doc)
        let prebaked = Browser.DomBindings.Types.hasWorld ()
        if prebaked then
            Browser.DomBindings.Install.attachDocument ctx navigationType
        else
            Browser.DomBindings.Install.install ctx navigationType
        let attributeChanged = ctx.Factory.hooks.attributeChanged
        ctx.Factory.hooks.attributeChanged <- Some (fun node name value ->
            if name = "loop" && node.mediaResource <> 0 then ctx.MediaLoop node value.IsSome
            match attributeChanged with
            | Some changed -> changed node name value
            | None -> ())
        let world = Browser.DomBindings.Types.world ()
        if not prebaked then
            Crypto.install world.Realm
            Compression.install world.Realm
        Browser.DomBindings.DedicatedWorker.install world.Realm doc.Url
            (fun () -> VmDocument.documentBaseUrl doc) (fun write read -> DocumentRuntime.query write read)
        Browser.DomBindings.FontLoading.install world.Realm doc
        Browser.DomBindings.Install.installSelection world.Realm doc
        liveRanges.Clear()
        currentNormalizeDoc <- Some doc
        currentNormalizeCtx <- Some ctx
        if not domPatched then
            domPatched <- true
            if JsInterop.isCallable (JsInterop.get world.Realm.Global "Document") then
                let docProto = JsInterop.get (JsInterop.get world.Realm.Global "Document") "prototype"
                Browser.DomBindings.Binding.attribute world.Realm docProto "compatMode"
                    (fun this ->
                        let target = Browser.DomBindings.Binding.receiver "Document" Browser.DomImpl.Document.is this
                        let quirks =
                            match currentNormalizeDoc with
                            | Some d when obj.ReferenceEquals(target, d.DocumentNode) -> d.QuirksMode
                            | _ -> 0
                        JsInterop.ofString (if quirks = 1 then "BackCompat" else "CSS1Compat"))
                    None
                Browser.DomBindings.Binding.operation0 world.Realm docProto "createRange" 0 (fun this argc ->
                    argc |> ignore
                    let target = Browser.DomBindings.Binding.receiver "Document" Browser.DomImpl.Document.is this
                    trackRangeValue (Browser.DomImpl.Document.createRange target))
            if JsInterop.isCallable (JsInterop.get world.Realm.Global "Node") then
                let nodeProto = JsInterop.get (JsInterop.get world.Realm.Global "Node") "prototype"
                Browser.DomBindings.Binding.operation0 world.Realm nodeProto "normalize" 0 (fun this argc ->
                    argc |> ignore
                    let target = Browser.DomBindings.Binding.receiver "Node" Browser.DomBindings.Binding.anyNode this
                    match currentNormalizeCtx with
                    | Some rctx ->
                        Browser.DomBindings.Reactions.scope (fun () -> normalizeNodeWithRanges rctx target)
                    | None -> ()
                    JsInterop.undefined ())
            if JsInterop.isCallable (JsInterop.get world.Realm.Global "Range") then
                let origRangeCtor = JsInterop.get world.Realm.Global "Range"
                let rangeProto = JsInterop.get origRangeCtor "prototype"
                Browser.DomBindings.Binding.operation0 world.Realm rangeProto "cloneRange" 0 (fun this argc ->
                    argc |> ignore
                    let range = Browser.DomBindings.Binding.receiverOf "Range" Browser.DomImpl.Range.receiver this
                    trackRangeValue (Browser.DomImpl.Range.cloneRange range))
                let origRangeSuper =
                    let objectCtor = JsInterop.get world.Realm.Global "Object"
                    let getProto = JsInterop.get objectCtor "getPrototypeOf"
                    let args = JsInterop.newArray 1
                    JsInterop.setIndex args 0 origRangeCtor
                    JsInterop.invoke getProto objectCtor args
                let newRangeCtor =
                    JsInterop.exportConstructor "Range" 0 (fun this _ ->
                        match currentNormalizeCtx with
                        | Some rctx ->
                            let created = Browser.DomBindings.Binding.constructed world.Realm this (JsInterop.ofShared (Browser.DomImpl.Range.construct rctx ()))
                            trackRangeValue created
                        | None -> Browser.DomBindings.Binding.typeError<JsValue> "Illegal constructor")
                Browser.DomBindings.Binding.setPrototype world.Realm newRangeCtor origRangeSuper
                Browser.DomBindings.Binding.defineValue world.Realm newRangeCtor "prototype" rangeProto false false false
                Browser.DomBindings.Binding.defineValue world.Realm rangeProto "constructor" newRangeCtor true false true
                for constName in [ "START_TO_START"; "START_TO_END"; "END_TO_END"; "END_TO_START" ] do
                    Browser.DomBindings.Binding.defineValue world.Realm newRangeCtor constName (JsInterop.get origRangeCtor constName) false true false
                Browser.DomBindings.Binding.defineValue world.Realm world.Realm.Global "Range" newRangeCtor true false true
        if JsInterop.isCallable (JsInterop.get world.Realm.Global "ShadowRoot") then
            let shadowRoot (this: JsValue) =
                match JsInterop.tryShared<MutableDom.DomNode> this with
                | Some node when Browser.DomBindings.Types.isShadowRoot node -> node
                | _ -> Browser.DomBindings.Binding.typeError<MutableDom.DomNode> "Illegal invocation"
            Browser.DomBindings.Binding.attribute world.Realm (JsInterop.get (JsInterop.get world.Realm.Global "ShadowRoot") "prototype") "activeElement"
                (fun this -> Browser.DomBindings.Binding.ofNodeOption (Browser.DomImpl.Document.get_shadowRootActiveElement ctx (shadowRoot this)))
                None
        world.MicrotaskCheckpoint <- fun () -> invoke0 doc "drainMicrotasks"
        world.FollowHyperlink <- followHyperlink doc
        world.SubmitForm <- submitForm doc
        // Not canceled, a reported exception is the host's uncaught error (ThinDomRuntime
        // noteUncaught: the marked console line).
        world.ReportToConsole <- fun error filename ->
            let arguments = JsInterop.newArray 3
            JsInterop.setIndex arguments 0 error
            JsInterop.setIndex arguments 1 (JsInterop.ofString filename)
            JsInterop.setIndex arguments 2 (JsInterop.ofString "")
            invoke doc "noteUncaught" arguments |> ignore
        // The runtime's uncaught script and task errors (ThinDomRuntime / BrowserVmTurnRuntime):
        // "report an exception" with the script's URL.
        JsInterop.set (table doc) "reportException"
            (JsInterop.export "reportException" 2 (fun _ arguments ->
                let source = JsInterop.getIndex arguments 1
                let filename = if JsInterop.valueKind source = 5 then JsInterop.toString source else ""
                JsInterop.ofBoolean (Browser.DomBindings.Events.reportException (JsInterop.getIndex arguments 0) filename 0 0)))
        // Fetch creates a distinct dependent signal even for a clone. Use the
        // DOM's signal graph, not the page's replaceable AbortSignal.any.
        JsInterop.set (table doc) "requestSignal"
            (JsInterop.export "requestSignal" 1 (fun _ arguments ->
                let source = JsInterop.getIndex arguments 0
                if Browser.DomBindings.Binding.isUndefined source || JsInterop.strictEquals source (JsInterop.nullValue ()) then
                    JsInterop.ofShared (Browser.DomBindings.Events.newSignal ())
                else JsInterop.ofShared (Browser.DomBindings.Events.anySignal arguments)))
        // The body of a fetch / XHR request that is a Blob, FormData or URLSearchParams (the
        // runtime's fetch handles strings and buffers): [bytes (Uint8Array), Content-Type],
        // or null for any other value (Fetch "extract a body").
        JsInterop.set (table doc) "extractBody"
            (JsInterop.export "extractBody" 1 (fun _ arguments ->
                let value = JsInterop.getIndex arguments 0
                let pair (bytes: byte[]) (contentType: string) =
                    let result = JsInterop.newArray 2
                    JsInterop.setIndex result 0 (Browser.DomBindings.Files.toUint8Array bytes)
                    JsInterop.setIndex result 1 (JsInterop.ofString contentType)
                    result
                match Browser.DomBindings.Files.tryBlob value with
                | Some blob -> pair blob.Bytes blob.Type
                | None ->
                    match Browser.DomImpl.FormData.receiver value with
                    | Some state ->
                        let text = Browser.DomBindings.Forms.multipart (Browser.DomBindings.Forms.entriesOf state)
                        pair (Array.init text.Length (fun i -> byte text.[i]))
                            ("multipart/form-data; boundary=" + Browser.DomBindings.Forms.multipartBoundary)
                    | None ->
                        match Browser.DomImpl.URLSearchParams.receiver value with
                        | Some usp ->
                            pair (Browser.DomBindings.Files.utf8Encode (Browser.DomImpl.URLSearchParams.toString usp))
                                "application/x-www-form-urlencoded;charset=UTF-8"
                        | None -> JsInterop.nullValue ()))
        JsInterop.delete (JsInterop.globalThis()) "__browserVmDomOperations" |> ignore
        let mutable sharedCloneInstalled = false
        let installSharedClone () =
            if not sharedCloneInstalled then
                sharedCloneInstalled <- true
                let sharedClone = JsInterop.get (JsInterop.globalThis()) "__browserSharedClone"
                JsInterop.delete (JsInterop.globalThis()) "__browserSharedClone" |> ignore
                if not (JsInterop.isNullOrUndefined sharedClone) then
                    Browser.DomBindings.StructuredClone.registerViewFields (JsInterop.get sharedClone "viewFields")
                    let tryDupFn = JsInterop.get sharedClone "tryDup"
                    let adoptSabFn = JsInterop.get sharedClone "adoptSab"
                    let adoptWasmFn = JsInterop.get sharedClone "adoptWasmMem"
                    let adoptWasmModFn = JsInterop.get sharedClone "adoptWasmMod"
                    let ipcModeFn = JsInterop.get sharedClone "ipcMode"
                    if JsInterop.isCallable tryDupFn && JsInterop.isCallable adoptSabFn && JsInterop.isCallable adoptWasmFn then
                        let dupHook (value: JsValue) : (int * int * int64 * int64 * bool) option =
                            let args = JsInterop.newArray 1
                            JsInterop.setIndex args 0 value
                            let res = JsInterop.invoke tryDupFn sharedClone args
                            if JsInterop.isNullOrUndefined res || JsInterop.arrayLength res < 5 then None
                            else
                                let tag = JsInterop.toInt (JsInterop.getIndex res 0)
                                let fdIdx = JsInterop.toInt (JsInterop.getIndex res 1)
                                let a = int64 (JsInterop.toNumber (JsInterop.getIndex res 2))
                                let b = int64 (JsInterop.toNumber (JsInterop.getIndex res 3))
                                let g = JsInterop.toInt (JsInterop.getIndex res 4) <> 0
                                Some (tag, fdIdx, a, b, g)
                        let adoptSabHook (fdIdx: int) (_byteLen: int64) (_maxByteLen: int64) (_isGrowable: bool) : JsValue =
                            let args = JsInterop.newArray 1
                            JsInterop.setIndex args 0 (JsInterop.ofInt fdIdx)
                            let res = JsInterop.invoke adoptSabFn sharedClone args
                            if JsInterop.isNullOrUndefined res then
                                Browser.DomBindings.Binding.throwDomException<JsValue> "DataCloneError" "SharedArrayBuffer could not be cloned."
                            else res
                        let adoptWasmHook (fdIdx: int) (initPages: int) (maxPages: int) : JsValue =
                            let args = JsInterop.newArray 3
                            JsInterop.setIndex args 0 (JsInterop.ofInt fdIdx)
                            JsInterop.setIndex args 1 (JsInterop.ofInt initPages)
                            JsInterop.setIndex args 2 (JsInterop.ofInt maxPages)
                            let res = JsInterop.invoke adoptWasmFn sharedClone args
                            if JsInterop.isNullOrUndefined res then
                                Browser.DomBindings.Binding.throwDomException<JsValue> "DataCloneError" "Shared WebAssembly.Memory could not be cloned."
                            else res
                        let adoptWasmModHook (fdIdx: int) : JsValue =
                            if not (JsInterop.isCallable adoptWasmModFn) then
                                Browser.DomBindings.Binding.throwDomException<JsValue> "DataCloneError" "WebAssembly.Module could not be cloned."
                            else
                                let args = JsInterop.newArray 1
                                JsInterop.setIndex args 0 (JsInterop.ofInt fdIdx)
                                let res = JsInterop.invoke adoptWasmModFn sharedClone args
                                if JsInterop.isNullOrUndefined res then
                                    Browser.DomBindings.Binding.throwDomException<JsValue> "DataCloneError" "WebAssembly.Module could not be cloned."
                                else res
                        Browser.DomBindings.StructuredClone.registerSharedBufferHooks dupHook adoptSabHook adoptWasmHook adoptWasmModHook
                    if JsInterop.isCallable ipcModeFn then
                        let callIpcMode mode =
                            let args = JsInterop.newArray 1
                            JsInterop.setIndex args 0 (JsInterop.ofInt mode)
                            JsInterop.invoke ipcModeFn sharedClone args |> ignore
                        Browser.DomBindings.DedicatedWorker.registerIpcCloneScope
                            (fun active -> callIpcMode (if active then 1 else 0))
                            (fun active -> callIpcMode (if active then 2 else 3))
        Browser.DomBindings.StructuredClone.registerLazyInit installSharedClone
        Browser.DomBindings.DedicatedWorker.registerLazyInit installSharedClone

    let private isAutofocusCandidate (node: MutableDom.DomNode) =
        match node.kind with
        | MutableDom.ElementNode (tag, attrs, _, _) when Map.containsKey "autofocus" attrs ->
            if Browser.DomBindings.Forms.isDisabled node then false
            elif tag = "input" then
                (Map.tryFind "type" attrs |> Option.defaultValue "" |> fun t -> t.ToLowerInvariant()) <> "hidden"
            elif tag = "textarea" || tag = "select" || tag = "button" then true
            elif tag = "a" && Map.containsKey "href" attrs then true
            else
                match Map.tryFind "tabindex" attrs with
                | Some v -> match System.Int32.TryParse v with true, _ -> true | _ -> false
                | None -> false
        | _ -> false

    let rec private findAndFocusAutofocus (doc: VmDocument.Document) (node: MutableDom.DomNode) =
        if doc.Focused.IsNone then
            if isAutofocusCandidate node && VmDocument.isElementRenderedVisible doc node then
                VmDocument.setProgrammaticFocus doc focusEvent node true
            if doc.Focused.IsNone then
                for child in node.children do
                    if doc.Focused.IsNone then
                        findAndFocusAutofocus doc child

    let private applyAutofocus (doc: VmDocument.Document) =
        if doc.Focused.IsNone then
            let saved = Browser.DomBindings.Events.enterHostTask ()
            try findAndFocusAutofocus doc doc.DocumentNode
            finally Browser.DomBindings.Events.leaveHostTask saved

    let lifecycleEvents (doc: VmDocument.Document) =
        let currentScript = doc.CurrentScript
        doc.CurrentScript <- None
        try
            for event in VmDocument.drainLifecycleEvents doc do
                if event.EventType = "DOMContentLoaded" then
                    applyAutofocus doc
                let target =
                    match event.Target with
                    | Some node -> Browser.DomBindings.Binding.ofNode node
                    | None -> JsInterop.globalThis()
                lifecycle doc target event.EventType event.Bubbles
        finally doc.CurrentScript <- currentScript

    let prepareImageRequests (doc: VmDocument.Document) =
        VmDocument.refreshResources doc
        setImageViewport doc
        let pending = VmDocument.takePendingImages doc
        // Pending nodes are pushed onto a list as they are discovered. Admit
        // the first cards first instead of letting later images fill the HTTP
        // connection and decode queues before the top of the document.
        pending |> List.fold (fun requests node ->
                let source = ImageSource.selectWithDensityForNode node
                let key = source |> Option.map fst
                if node.imageRequestKey <> key then
                    let currentReady =
                        match node.imageCurrentKey with
                        | Some current ->
                            match doc.Resources.Images.TryGetValue current with
                            | true, ResourceStore.ImageReady _ | true, ResourceStore.SvgReady _ -> true
                            | _ -> false
                        | None -> false
                    if not currentReady then
                        node.imageSource <- None
                        node.imageCurrentKey <- None
                    node.imageRequestKey <- key
                    node.imageStatus <- if key.IsSome then 1 else 0
                    if key.IsNone then
                        node.imageSource <- None
                        node.imageCurrentKey <- None
                (node, source, key) :: requests) []

    let settleImageRequests (doc: VmDocument.Document) (requests: (MutableDom.DomNode * (string * float) option * string option) list) dispatchEvents =
        for node, source, _ in requests do
            if node.imageStatus = 1 then imageStateFor doc source |> ignore
        DocumentRuntime.settle doc
        for node, source, key in requests do
            if node.imageStatus = 1 then
                let status = int (imageStateFor doc source >>> 40)
                match key with
                | Some url ->
                    match doc.Resources.ImageUrls.TryGetValue url with
                    | true, absolute when node.imageSource.IsNone || status <> 1 ->
                        if node.imageCurrentKey.IsSome && node.imageCurrentKey <> key then
                            MutableDom.markDirty node
                            doc.Layout <- None
                        node.imageSource <- Some absolute
                        node.imageCurrentKey <- key
                        node.imageCurrentDensity <- source |> Option.map snd |> Option.defaultValue 1.0
                    | _ -> ()
                | None -> ()
                if status = 1 then VmDocument.rememberImage doc node
                else
                    node.imageStatus <- status
                    match node.kind with
                    | MutableDom.ElementNode ("img", _, _, _) ->
                        let eventType = if status = 2 then "load" else "error"
                        if dispatchEvents then lifecycle doc (Browser.DomBindings.Binding.ofNode node) eventType false
                        else doc.ResourceEvents.Add({ Target = Some node; EventType = eventType; Bubbles = false })
                    | _ -> ()

    let private updateMediaProgress (doc: VmDocument.Document) (node: MutableDom.DomNode) =
        let networkState, width, height, currentTime, duration, paused, frameHandle, frameWidth, frameHeight =
            DocumentRuntime.query
                (fun w -> w.Byte 24; VmWire.writeInt w node.mediaResource; VmWire.writeInt w node.id)
                (fun r ->
                    match r.Byte () with
                    | 24 ->
                        let networkState = VmWire.readInt r
                        let width = VmWire.readInt r
                        let height = VmWire.readInt r
                        let currentTime = VmWire.readFloat r
                        let duration = VmWire.readFloat r
                        let paused = VmWire.readBool r
                        let frameHandle = VmWire.readInt r
                        let frameWidth = VmWire.readInt r
                        let frameHeight = VmWire.readInt r
                        networkState, width, height, currentTime, duration, paused, frameHandle, frameWidth, frameHeight
                    | 2 -> failwith (VmWire.readString r)
                    | _ -> failwith "Unexpected media state response")
        if frameHandle = 0 then clearVideo doc node
        else
            // The host resolves this handle to the current native frame when it consumes paint.
            match doc.Resources.VideoFrames.TryGetValue node.id with
            | true, bitmap when bitmap.W = frameWidth && bitmap.H = frameHeight && unbox<int> bitmap.Pixels = frameHandle -> ()
            | _ ->
                doc.Resources.VideoFrames.[node.id] <- { W = frameWidth; H = frameHeight; Pixels = box frameHandle }
                DocumentRuntime.bumpPaintEpoch ()
        if width > 0 then
            match doc.Resources.VideoSizes.TryGetValue node.id with
            | true, (w, h) when w = width && h = height -> ()
            | _ ->
                doc.Resources.VideoSizes.[node.id] <- width, height
                VmDocument.invalidateVideoLayout doc node
        if width > 0 || (extendedMedia && (networkState = 1 || networkState = 2)) then
            for state in controls do
                if state.Node.id = node.id then state.Time <- currentTime
            let progress = JsInterop.newArray 4
            JsInterop.setIndex progress 0 (JsInterop.ofInt width)
            JsInterop.setIndex progress 1 (JsInterop.ofInt height)
            JsInterop.setIndex progress 2 (JsInterop.ofNumber currentTime)
            JsInterop.setIndex progress 3 (JsInterop.ofNumber duration)
            let arguments = JsInterop.newArray 2
            JsInterop.setIndex arguments 0 (Browser.DomBindings.Binding.ofNode node)
            JsInterop.setIndex arguments 1 progress
            invoke doc "applyMediaProgress" arguments |> ignore
        networkState = 2 || not paused, frameHandle <> 0

    let private pollMedia (doc: VmDocument.Document) =
        for state in controls do syncControls doc state
        let pending = doc.PendingMedia
        doc.PendingMedia <- []
        for node in pending do
            let isActive, frameAvailable = updateMediaProgress doc node
            let mutable active = isActive
            let mutable hasFrame = frameAvailable
            let mutable polling = true
            let mutable terminal = false
            while polling && not terminal && not (containsNode node.id doc.PendingMedia) do
                let state =
                    DocumentRuntime.query
                        (fun w -> w.Byte 16; VmWire.writeInt w node.mediaResource)
                        (fun r ->
                            match r.Byte () with
                            | 12 -> None
                            | 13 ->
                                let eventType = VmWire.readString r
                                let readyState = VmWire.readInt r
                                let networkState = VmWire.readInt r
                                let errorCode = VmWire.readInt r
                                let message = VmWire.readString r
                                Some (eventType, readyState, networkState, errorCode, message)
                            | 2 -> failwith (VmWire.readString r)
                            | _ -> failwith "Unexpected media event response")
                match state with
                | None -> polling <- false
                | Some (eventType, readyState, networkState, errorCode, message) ->
                    // A decoder may have delivered its first frame since the progress query.
                    if not hasFrame && (eventType = "loadedmetadata" || eventType = "playing") then
                        let nowActive, nowHasFrame = updateMediaProgress doc node
                        active <- nowActive
                        hasFrame <- nowHasFrame
                    let details = JsInterop.newArray 4
                    JsInterop.setIndex details 0 (JsInterop.ofInt readyState)
                    JsInterop.setIndex details 1 (JsInterop.ofInt networkState)
                    JsInterop.setIndex details 2 (JsInterop.ofInt errorCode)
                    JsInterop.setIndex details 3 (JsInterop.ofString message)
                    let arguments = JsInterop.newArray 3
                    let target = Browser.DomBindings.Binding.ofNode node
                    JsInterop.setIndex arguments 0 target
                    JsInterop.setIndex arguments 1 (JsInterop.ofString eventType)
                    JsInterop.setIndex arguments 2 details
                    if extendedMedia && (eventType = "seeked" || eventType = "error") then
                        JsInterop.set target "seeking" (JsInterop.ofBoolean false)
                        if eventType = "error" then forgetControls node.id
                    let result = invoke doc "applyMediaState" arguments
                    terminal <- eventType = "error" || eventType = "ended" || eventType = "emptied"
                    if JsInterop.toBoolean result then
                        lifecycle doc target eventType false
                        if JsInterop.valueKind result >= 6 then
                            // Settle the play promise after every lifecycle listener has run.
                            let completion = JsInterop.newArray 2
                            JsInterop.setIndex completion 0 result
                            JsInterop.setIndex completion 1 (JsInterop.ofBoolean (eventType = "playing"))
                            invoke doc "completeMediaPlay" completion |> ignore
            if active && not terminal && not (containsNode node.id doc.PendingMedia) then
                doc.PendingMedia <- node :: doc.PendingMedia

    let turnTrace (doc: VmDocument.Document) label =
        match doc.TraceLayout with
        | Some trace -> trace label
        | None -> ()

    let microtaskCheckpoint doc =
        Browser.DomBindings.FontLoading.checkpoint ()
        turnTrace doc "turn:microtasks"
        invoke0 doc "drainMicrotasks"
        turnTrace doc "turn:browser-checkpoint"
        invoke0 doc "checkpoint"
        turnTrace doc "turn:lifecycle"
        lifecycleEvents doc

    let drainResourceEvents doc =
        for event in VmDocument.drainResourceEvents doc do
            let target =
                match event.Target with
                | Some node -> Browser.DomBindings.Binding.ofNode node
                | None -> JsInterop.globalThis()
            lifecycle doc target event.EventType event.Bubbles

    let private runPhase (label: string) (f: unit -> 'T) : 'T =
        try f ()
        with ex -> failwith (label + ": " + ex.Message)

    let checkpoint doc =
        let requests = runPhase "checkpoint:prepareImages" (fun () -> prepareImageRequests doc)
        if not requests.IsEmpty then
            runPhase "checkpoint:settleImages" (fun () -> settleImageRequests doc requests true)
        elif ResourceStore.hasPending doc.Resources || Browser.Fonts.hasPending doc.Fonts then
            runPhase "checkpoint:settleResources" (fun () ->
                DocumentRuntime.install doc.Resources doc.Fonts
                DocumentRuntime.settle doc)
        runPhase "checkpoint:pollMedia" (fun () -> pollMedia doc)
        runPhase "checkpoint:pollFonts" (fun () -> VmDocument.pollOutstandingWebFonts doc)
        DocumentRuntime.mark 13
        runPhase "checkpoint:resourceEvents" (fun () -> drainResourceEvents doc)
        runPhase "checkpoint:resourceCheckpoint" (fun () -> VmDocument.resourceCheckpoint doc)
        if doc.ResourceEvents.Count > 0 then
            runPhase "checkpoint:resourceEvents2" (fun () -> drainResourceEvents doc)
            runPhase "checkpoint:resourceCheckpoint2" (fun () -> VmDocument.resourceCheckpoint doc)
        runPhase "checkpoint:microtasks" (fun () -> microtaskCheckpoint doc)

    /// An import map that failed to parse is reported like an uncaught exception of a script
    /// (HTML "register an import map": "report an exception").
    let private reportImportMapErrors (doc: VmDocument.Document) =
        while doc.ImportMapErrors.Count > 0 do
            let message = doc.ImportMapErrors.[0]
            doc.ImportMapErrors.RemoveAt 0
            let split = message.IndexOf(": ")
            let constructor, text =
                if split > 0 then message.Substring(0, split), message.Substring(split + 2) else "TypeError", message
            executeScript doc ("throw new " + constructor + "(" + ImportMap.stringLiteral text + ");") |> ignore

    /// Bound the ready async/defer/dynamic burst, not the tokenizer or a synchronous script.
    /// Ready parser-finished classic defer scripts get a higher burst budget (64) than async/dynamic/module scripts (4).
    /// A checkpoint belongs to the script that queued its jobs and finishes before we yield.
    /// True asks the host for another turn even if no new resource or timer wakes it.
    let drive (doc: VmDocument.Document) =
        let startMs = DocumentRuntime.perfNowMs ()
        let startWallMs = Browser.DomBindings.Files.now ()
        let mutable running = true
        let mutable backgroundRemaining = 4
        let mutable deferRemaining = 64
        let mutable executed = 0
        let mutable timeSliced = false
        while running && not timeSliced && backgroundRemaining > 0 && deferRemaining > 0 && not (invoke doc "navigationPending" (JsInterop.get (table doc) "emptyArguments") |> JsInterop.toBoolean) do
            DocumentRuntime.install doc.Resources doc.Fonts
            let prevDeferredCount = doc.DeferredScripts.Count
            let step = VmDocument.advance doc
            reportImportMapErrors doc
            lifecycleEvents doc
            match step with
            | VmDocument.RunScript (isModule, source, url) ->
                if not doc.RunningScript.Value.Blocking then
                    if doc.ParserFinished && not isModule && doc.DeferredScripts.Count < prevDeferredCount then
                        deferRemaining <- deferRemaining - 1
                    else
                        backgroundRemaining <- backgroundRemaining - 1
                let mutable succeeded = false
                try
                    match doc.TraceLayout with
                    | Some trace -> trace ("turn:script " + url)
                    | None -> ()
                    succeeded <- executePageScript doc source isModule url
                finally
                    turnTrace doc "turn:finish-script"
                    VmDocument.finishScript doc succeeded
                    microtaskCheckpoint doc
                turnTrace doc "turn:advance"
                executed <- executed + 1
                let elapsedPerfMs = DocumentRuntime.perfNowMs () - startMs
                let elapsedWallMs = float (Browser.DomBindings.Files.now () - startWallMs)
                if executed > 0 && max elapsedPerfMs elapsedWallMs >= 100.0 then
                    timeSliced <- true
            | VmDocument.WaitingResource | VmDocument.ParsingComplete -> running <- false
        VmDocument.runPendingAutoplay doc (fun node ->
            let arguments = JsInterop.newArray 1
            JsInterop.setIndex arguments 0 (Browser.DomBindings.Binding.ofNode node)
            invoke doc "autoplayMedia" arguments |> ignore)
        backgroundRemaining = 0 || deferRemaining = 0 || timeSliced

    let turn (doc: VmDocument.Document) =
        turnTrace doc "turn:tasks"
        runPhase "turn:runTurn" (fun () -> invoke0 doc "runTurn")
        runPhase "turn:workers" Browser.DomBindings.DedicatedWorker.pump
        turnTrace doc "turn:resources"
        checkpoint doc
        DocumentRuntime.mark 14
        turnTrace doc "turn:advance"
        let more = runPhase "turn:drive" (fun () -> drive doc)
        turnTrace doc "turn:end"
        more

    let input (doc: VmDocument.Document) event =
        let canvasVersion = CanvasBacking.version doc.Canvases
        let selection = doc.Selection
        // The drag data store of a paste, copy or drop (HTML §6.11): made at its first event,
        // its mode set for each event (read/write for copy, read-only for paste and drop,
        // protected for the other drag events), disabled when the input is over.
        let transfer : Browser.DomBindings.Files.DataTransferState option ref = ref None
        let copyCanceled = ref false
        let transferFor (mode: int) =
            let t =
                match transfer.Value with
                | Some t -> t
                | None ->
                    let t = Browser.DomBindings.Files.newDataTransfer mode "uninitialized"
                    match event with
                    | VmWire.Paste text ->
                        Browser.DomBindings.Files.addTransferItem t.List "string" "text/plain" text None |> ignore
                    | VmWire.DropFiles (_, _, files) ->
                        for (name, fileType, bytes) in files do
                            let file = Browser.DomBindings.Files.newFile bytes name fileType (Browser.DomBindings.Files.now ())
                            Browser.DomBindings.Files.addTransferItem t.List "file" fileType "" (Some file) |> ignore
                    | _ -> ()
                    transfer.Value <- Some t
                    t
            t.TransferStore.Mode <- mode
            t.List.FilesCache <- None
            t
        // Files dropped on a file input become its selected files (only the first without `multiple`).
        let fillFileInput (node: MutableDom.DomNode) =
            match transfer.Value |> Option.bind (fun t -> Browser.DomBindings.Files.tryFileList (Browser.DomBindings.Files.transferFiles t)) with
            | Some list ->
                let picked = if (MutableDom.getAttribute node "multiple").IsSome then list.Items else List.truncate 1 list.Items
                Browser.DomImpl.HTMLInputElement.set_files node (Browser.DomBindings.Files.newFileList picked)
            | None -> ()
        let dispatchWithEdit (target: MutableDom.DomNode) (related: MutableDom.DomNode option) eventType bubbles cancelable edit =
            let details = inputEventDetails related eventType bubbles cancelable
            match event with
            | VmWire.PointerMove (x, y) | VmWire.PointerDown (x, y) | VmWire.PointerUp (x, y) ->
                JsInterop.set details "clientX" (JsInterop.ofNumber x)
                JsInterop.set details "clientY" (JsInterop.ofNumber y)
                let pointer = eventType.StartsWith("pointer")
                let button = if pointer && eventType <> "pointerdown" && eventType <> "pointerup" then -1 else 0
                JsInterop.set details "button" (JsInterop.ofInt button)
                JsInterop.set details "buttons" (JsInterop.ofInt (if doc.PrimaryButtonDown then 1 else 0))
                if pointer then
                    JsInterop.set details "pointerType" (JsInterop.ofString "mouse")
                    JsInterop.set details "pointerId" (JsInterop.ofInt 1)
                    JsInterop.set details "isPrimary" (JsInterop.ofBoolean true)
                    JsInterop.set details "pressure" (JsInterop.ofNumber (if doc.PrimaryButtonDown then 0.5 else 0.0))
            | VmWire.KeyUp (key, shift, ctrl)
            | VmWire.KeyDown (key, shift, ctrl) ->
                JsInterop.set details "key" (JsInterop.ofString key)
                JsInterop.set details "shiftKey" (JsInterop.ofBoolean shift)
                JsInterop.set details "ctrlKey" (JsInterop.ofBoolean ctrl)
            | VmWire.DropFiles (x, y, _) ->
                JsInterop.set details "clientX" (JsInterop.ofNumber x)
                JsInterop.set details "clientY" (JsInterop.ofNumber y)
            | _ -> ()
            match event, eventType with
            | VmWire.Wheel (x, y, dx, dy), "wheel" ->
                JsInterop.set details "clientX" (JsInterop.ofNumber x)
                JsInterop.set details "clientY" (JsInterop.ofNumber y)
                JsInterop.set details "deltaX" (JsInterop.ofNumber dx)
                JsInterop.set details "deltaY" (JsInterop.ofNumber dy)
            | _ -> ()
            match edit with
            | Some (inputType, data) ->
                JsInterop.set details "data" (match data with Some text -> JsInterop.ofString text | None -> JsInterop.nullValue ())
                JsInterop.set details "inputType" (JsInterop.ofString inputType)
            | None -> ()
            match eventType with
            | "paste" -> JsInterop.set details "clipboardData" (JsInterop.ofShared (transferFor 1))
            | "copy" -> JsInterop.set details "clipboardData" (JsInterop.ofShared (transferFor 0))
            | "drop" -> JsInterop.set details "dataTransfer" (JsInterop.ofShared (transferFor 1))
            | "dragenter" | "dragover" | "dragleave" -> JsInterop.set details "dataTransfer" (JsInterop.ofShared (transferFor 2))
            | _ -> ()
            let allowed = Browser.DomBindings.Events.dispatchInput target details
            if eventType = "copy" && not allowed then copyCanceled.Value <- true
            allowed
        let dispatch target related eventType bubbles cancelable =
            dispatchWithEdit target related eventType bubbles cancelable None
        let dispatchEdit target eventType inputType data =
            dispatchWithEdit target None eventType true (eventType = "beforeinput") (Some (inputType, data))
        prepareLayout doc
        let saved = Browser.DomBindings.Events.enterHostTask ()
        inInput <- true
        inputLinks <- []
        let mutable result =
            try VmDocument.inputWithEvents doc (fun () -> DocumentRuntime.mark 5) true
                    Browser.DomBindings.Events.implicitSubmission fillFileInput dispatch dispatchEdit event
            finally
                inInput <- false
                Browser.DomBindings.Events.leaveHostTask saved
        // A canceled copy puts what the page set on its clipboardData on the clipboard
        // (Clipboard API §8.1.1 "write content to the clipboard").
        match transfer.Value with
        | Some t ->
            if copyCanceled.Value then
                let text = Browser.DomBindings.Files.getTransferData t "text/plain"
                if text <> "" then result <- { result with Clipboard = Some text; Handled = true }
            Browser.DomBindings.Files.disableTransfer t
        | None -> ()
        // The links the clicks activated.
        for node in List.rev inputLinks do
            match VmDocument.followHyperlink doc (Some node) with
            | Some url, _ -> result <- { result with Navigate = Some url; Handled = true }
            | None, Some y -> result <- { result with ScrollY = Some y; Handled = true }
            | None, None -> ()
        inputLinks <- []
        if doc.HashChanged then
            doc.HashChanged <- false
            for eventType in [ "popstate"; "hashchange" ] do
                lifecycle doc (JsInterop.globalThis()) eventType false
        DocumentRuntime.mark 6
        let version = doc.InvalidationVersion
        let fontVersion = doc.FontVersion
        microtaskCheckpoint doc
        if version <> doc.InvalidationVersion || fontVersion <> doc.FontVersion then { result with LayoutDirty = true; PaintDirty = true }
        elif selection <> doc.Selection || canvasVersion <> CanvasBacking.version doc.Canvases then
            { result with PaintDirty = true }
        else result

    let viewportEvents (doc: VmDocument.Document) resized scrolled =
        if resized then lifecycle doc (JsInterop.globalThis()) "resize" false
        if scrolled then lifecycle doc (Browser.DomBindings.Binding.ofNode doc.DocumentNode) "scroll" true
        if resized || scrolled then microtaskCheckpoint doc

    let dispose (doc: VmDocument.Document) =
        try
            match doc.Operations with
            | Some _ -> invoke0 doc "teardown"
            | None -> ()
        finally
            controls <- []
            extendedMedia <- false
            inInput <- false
            inputLinks <- []
            liveRanges.Clear()
            currentNormalizeDoc <- None
            currentNormalizeCtx <- None
            DocumentRuntime.resetDocumentCaches ()
            Browser.DomBindings.Install.detachWebAnimations ()
            Browser.DomBindings.FontLoading.detach ()
            Browser.DomBindings.Binding.resetNodeInitializer ()
            VmDom.detach (context doc)
            VmDocument.dispose doc

    /// Warm-reset handler for OpReset (15uy): tears down per-document DOM/world/web-font state
    /// while keeping the pre-baked JS realm and `DocumentRuntime.systemFaceCache` intact.
    let warmReset () =
        try
            match Native.loadDocumentState<VmDocument.Document> () with
            | Some doc -> dispose doc
            | None ->
                controls <- []
                extendedMedia <- false
                inInput <- false
                inputLinks <- []
                liveRanges.Clear()
                currentNormalizeDoc <- None
                currentNormalizeCtx <- None
                DocumentRuntime.resetDocumentCaches ()
                Browser.DomBindings.Install.detachWebAnimations ()
                Browser.DomBindings.FontLoading.detach ()
                Browser.DomBindings.Binding.resetNodeInitializer ()
        finally
            Native.storeDocumentState<VmDocument.Document> None
        ResourceStore.install (ResourceStore.create ())
        Fonts.install (Fonts.create ())
        CanvasBacking.install (CanvasBacking.create ())

/// Single snapshot entry for all document and oracle requests. The compiler supplies one iteration.
let documentMain (iterations: int) : int64 =
    let dispatchDocument operation (input: Browser.VmWire.Reader) (readInputUtf8: int -> string) (readInputUtf16Bytes: int -> string) =
        if operation <> 9 then DocumentRuntime.mark 7
        let mutable builder = Native.hostBuilderBegin ()
        if builder <= 0 then failwith "VM output buffer unavailable"
        let initialOutput, initialFlush =
            try DocumentRuntime.writer builder (if operation <= 2 || operation = 16 then 65536 else 256)
            with _ ->
                Native.hostBuilderAbort builder |> ignore
                reraise ()
        let mutable output = initialOutput
        let mutable flushOutput = initialFlush
        let openDocument (out: Browser.VmWire.Writer) url html width height scale =
            DocumentRuntime.install (ResourceStore.create ()) (Fonts.create ())
            CanvasBacking.install (CanvasBacking.create ())
            DocumentRuntime.resetPaintCache ()
            match Browser.VmDocument.create DocumentRuntime.host url html with
            | Ok doc ->
                let diagnostics = DocumentRuntime.query (fun w -> w.Byte 201) (fun r -> r.Byte())
                if diagnostics &&& 2 <> 0 then doc.CaptureScrollbar <- Some DocumentRuntime.captureScrollbar
                doc.ProfileSelectors <- diagnostics &&& 4 <> 0
                doc.OverlayScrollbars <- diagnostics &&& 8 <> 0
                if diagnostics &&& 1 <> 0 then
                    doc.TraceLayout <- Some (fun msg ->
                        DocumentRuntime.query (fun w -> w.Byte 202; Browser.VmWire.writeString w msg) (fun r -> r.Byte() |> ignore))
                Native.storeDocumentState (Some doc)
                DocumentRuntime.install doc.Resources doc.Fonts
                DocumentRuntime.preseedSystemFonts doc.Fonts
                doc.ViewWidth <- width
                doc.ViewHeight <- height
                doc.LastScale <- scale
                DocumentJs.setImageViewport doc
                DocumentJs.initialize doc diagnostics
                out.Byte 0
                match doc.Refresh with
                | None -> Browser.VmWire.writeBool out false
                | Some (delay, url) ->
                    Browser.VmWire.writeBool out true
                    Browser.VmWire.writeFloat out delay
                    Browser.VmWire.writeString out url
            | Error e ->
                out.Byte 2
                Browser.VmWire.writeString out e
        let runDocumentTick (inp: Browser.VmWire.Reader) =
            let width = Browser.VmWire.readFloat inp
            let height = Browser.VmWire.readFloat inp
            let scale = Browser.VmWire.readFloat inp
            let scrollX = Browser.VmWire.readFloat inp
            let scrollY = Browser.VmWire.readFloat inp
            match Native.loadDocumentState<Browser.VmDocument.Document> () with
            | None -> failwith "No VM document"
            | Some doc ->
                doc.CachedCookie <- None
                let resized =
                    width / scale <> doc.ViewWidth / doc.LastScale
                    || height / scale <> doc.ViewHeight / doc.LastScale
                let scrolled = scrollX <> doc.ScrollX || scrollY <> doc.ScrollY
                if width <> doc.ViewWidth || height <> doc.ViewHeight || scale <> doc.LastScale then
                    // Image selection and script-visible geometry must both see the new viewport.
                    VmDocument.invalidateResourceLayout doc
                    VmDocument.refreshResources doc
                    for KeyValue(_, node) in doc.Nodes do
                        match node.kind with
                        | MutableDom.ElementNode ("img", _, _, _) ->
                            VmDocument.rememberImage doc node
                        | _ -> ()
                doc.ViewWidth <- width
                doc.ViewHeight <- height
                doc.LastScale <- scale
                doc.ScrollX <- scrollX
                doc.ScrollY <- scrollY
                DocumentJs.viewportEvents doc resized scrolled
                DocumentRuntime.install doc.Resources doc.Fonts
                let requests = DocumentJs.prepareImageRequests doc
                DocumentJs.settleImageRequests doc requests false
                let w, h, color, ops, opsUnchanged, finiteAnimRemainingMs = DocumentRuntime.frame doc
                DocumentJs.sampleIntersections doc
                let ready =
                    doc.ReadyState = "complete" && doc.PendingImages.IsEmpty && doc.ResourceEvents.Count = 0
                    && not doc.PendingFonts && not (ResourceStore.hasPending doc.Resources)
                    && not (Fonts.hasPending doc.Fonts)
                DocumentRuntime.noteReadiness doc ready
                DocumentRuntime.mark 9
                let rootScrollbarWidth, rootColors =
                    match doc.Layout with
                    | Some root ->
                        let html, _ = DocumentRuntime.canvasBox root
                        let sw =
                            if doc.OverlayScrollbars then 0.0
                            else
                                match html.style.OverflowY with
                                | Some Style.Hidden | Some Style.Clip -> 0.0
                                | _ -> html.style.ScrollbarWidth
                        sw, html.style.ScrollbarColor
                    | None -> 0.0, None
                doc, w, h, color, ops, opsUnchanged, finiteAnimRemainingMs, ready, rootScrollbarWidth, rootColors
        try
            match operation with
            | 1 ->
                let url = Browser.VmWire.readString input
                let html = Browser.VmWire.readString input
                let width = Browser.VmWire.readFloat input
                let height = Browser.VmWire.readFloat input
                let scale = Browser.VmWire.readFloat input
                openDocument output url html width height scale
            | 14 ->
                let url = Browser.VmWire.readString input
                let htmlEncoding = input.Byte ()
                let htmlByteLen = Browser.VmWire.readInt input
                let html =
                    if htmlByteLen < 0 then failwith "Negative HTML byte length"
                    elif htmlEncoding = 1 then readInputUtf8 htmlByteLen
                    elif htmlEncoding = 0 then readInputUtf16Bytes htmlByteLen
                    else failwithf "Unknown HTML encoding %d" htmlEncoding
                let width = Browser.VmWire.readFloat input
                let height = Browser.VmWire.readFloat input
                let scale = Browser.VmWire.readFloat input
                openDocument output url html width height scale
            | 2 ->
                let doc, w, h, color, ops, opsUnchanged, finiteAnimRemainingMs, ready, rootScrollbarWidth, rootColors =
                    runDocumentTick input
                output.Byte 0
                Browser.VmWire.writeFloat output w
                Browser.VmWire.writeFloat output h
                Browser.VmWire.writeString output doc.Title
                output.Byte (int color.R); output.Byte (int color.G); output.Byte (int color.B); output.Byte (int color.A)
                Browser.VmWire.writeFloat output rootScrollbarWidth
                Browser.VmWire.writeBool output rootColors.IsSome
                match rootColors with
                | Some (thumb, track) ->
                    output.Byte (int thumb.R); output.Byte (int thumb.G); output.Byte (int thumb.B); output.Byte (int thumb.A)
                    output.Byte (int track.R); output.Byte (int track.G); output.Byte (int track.B); output.Byte (int track.A)
                | None -> ()
                Browser.VmWire.writeBool output ready
                Browser.VmWire.writeInt output finiteAnimRemainingMs
                Browser.VmWire.writeBool output opsUnchanged
                if not opsUnchanged then
                    Browser.VmWire.writeDrawOps output (fun pixels -> unbox<int> pixels) ops
                flushOutput ()
                DocumentRuntime.mark 4
            | 16 ->
                let doc, w, h, color, ops, opsUnchanged, finiteAnimRemainingMs, ready, rootScrollbarWidth, rootColors =
                    runDocumentTick input
                let b = DocumentRuntime.getCmdBufBuilder ()
                Browser.VmWire.resetCmdBufBuilder b
                if not opsUnchanged then
                    Browser.VmWire.writeDrawOpsToCmdBuf b (fun pixels -> unbox<int> pixels) ops
                let zeroColor : Browser.DrawOp.Color = { R = 0uy; G = 0uy; B = 0uy; A = 0uy }
                let thumb, track, colorFlag =
                    match rootColors with
                    | Some (t, tr) -> t, tr, Browser.VmWire.CmdBufFlagHasScrollbarColor
                    | None -> zeroColor, zeroColor, 0
                let flags =
                    (if ready then Browser.VmWire.CmdBufFlagReady else 0)
                    ||| colorFlag
                    ||| (if opsUnchanged then Browser.VmWire.CmdBufFlagOpsUnchanged else 0)
                let meta : Browser.VmWire.CmdBufSlotMeta =
                    { SlotGen = 0L
                      FrameId = 0L
                      BaseFrameId = 0L
                      Flags = flags
                      RootOpCount = b.RootOpCount
                      ContentWidth = w
                      ContentHeight = h
                      ScrollbarWidth = rootScrollbarWidth
                      Background = color
                      ScrollbarThumb = thumb
                      ScrollbarTrack = track
                      FiniteAnimRemainingMs = finiteAnimRemainingMs
                      Title = doc.Title
                      DirtyRect = None }
                Browser.VmWire.writeCmdBufSlotToWriter output b meta
                flushOutput ()
                DocumentRuntime.mark 4
            | 3 ->
                try
                    match Native.loadDocumentState<Browser.VmDocument.Document> () with
                    | Some doc -> DocumentJs.dispose doc
                    | None -> ()
                finally Native.storeDocumentState<Browser.VmDocument.Document> None
                output.Byte 0
            | 4 ->
                let event = Browser.VmWire.readInputEvent input
                match Native.loadDocumentState<Browser.VmDocument.Document> () with
                | None -> failwith "No VM document"
                | Some doc ->
                    doc.CachedCookie <- None
                    DocumentRuntime.install doc.Resources doc.Fonts
                    let response = DocumentJs.input doc event
                    output.Byte 0
                    Browser.VmWire.writeInputResult output response
            | 5 ->
                match Native.loadDocumentState<Browser.VmDocument.Document> () with
                | None -> failwith "No VM document"
                | Some doc ->
                    DocumentJs.finishInstall doc (input.Byte())
                    let more = DocumentJs.drive doc
                    output.Byte 0
                    Browser.VmWire.writeBool output more
            | 6 ->
                match Native.loadDocumentState<Browser.VmDocument.Document> () with
                | None -> failwith "No VM document"
                | Some doc ->
                    doc.CachedCookie <- None
                    let more = DocumentJs.turn doc
                    output.Byte 0
                    Browser.VmWire.writeBool output more
            | 7 ->
                match Native.loadDocumentState<Browser.VmDocument.Document> () with
                | None -> failwith "No VM document"
                | Some doc ->
                    doc.CachedCookie <- None
                    DocumentJs.checkpoint doc
                    output.Byte 0
            | 8 ->
                match Native.loadDocumentState<Browser.VmDocument.Document> () with
                | None -> failwith "No VM document"
                | Some doc ->
                    output.Byte 0
                    Browser.VmWire.writeString output doc.Url
            | 9 ->
                Browser.DomBindings.Install.prebake ()
                let world = Browser.DomBindings.Types.world ()
                Crypto.install world.Realm
                Compression.install world.Realm
                output.Byte 0
            | 15 ->
                DocumentJs.warmReset ()
                output.Byte 0
            | _ -> failwith "Unknown VM document request"
        with ex ->
            Native.hostBuilderAbort builder |> ignore
            builder <- Native.hostBuilderBegin ()
            if builder <= 0 then failwith "VM error buffer unavailable"
            try
                let errorOutput, errorFlush = DocumentRuntime.writer builder 1024
                output <- errorOutput
                flushOutput <- errorFlush
                output.Byte 2
                Browser.VmWire.writeString output ex.Message
            with _ ->
                Native.hostBuilderAbort builder |> ignore
                reraise ()
        try
            flushOutput ()
            Native.hostBuilderCommit builder
        with _ ->
            Native.hostBuilderAbort builder |> ignore
            reraise ()
    let mutable result = 0
    for _ in 1 .. iterations do
        let input, readInputUtf8, readInputUtf16Bytes =
            DocumentRuntime.readerForInput Browser.SharedMemory.EngineInputChainId
        let operation = input.Byte ()
        result <-
            if operation = Browser.VmWire.StaticOracleRequest then renderStaticOracle input
            else dispatchDocument operation input readInputUtf8 readInputUtf16Bytes
    int64 result

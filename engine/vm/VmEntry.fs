/// The engine's entry points in the VM. Not part of engine/Engine.fsproj: the FCS front-end
/// compiles this file after the corpus, at build time, into the VM engine's runtime snapshot
/// (app/App.fsproj, target EngineSnapshot; app/src/EngineVm.fs). Inputs and outputs are host
/// buffer chains, the VM boundary's bytes-by-handle: the `Native` functions below are compiler
/// intrinsics for the host's buffer primitives (no .NET body).
module Browser.VmEntry

module Native =
    /// The length in bytes of a host buffer chain.
    let hostBufferLength (chain: int) : int = failwith "offline compiler intrinsic"
    /// One byte of a host buffer chain.
    let hostBufferByte (chain: int) (offset: int) : int = failwith "offline compiler intrinsic"
    /// Starts a host buffer (UTF-8); returns the builder.
    let hostBuilderBegin () : int = failwith "offline compiler intrinsic"
    /// Appends a UTF-16 code unit to a host buffer being built.
    let hostBuilderCodeUnit (builder: int) (codeUnit: int) : int = failwith "offline compiler intrinsic"
    /// Ends a host buffer; returns its chain.
    let hostBuilderCommit (builder: int) : int = failwith "offline compiler intrinsic"
    let hostBuilderAbort (builder: int) : int = failwith "offline compiler intrinsic"
    /// Appends one raw byte to a host buffer being built.
    let hostBuilderByte (builder: int) (value: int) : int = failwith "offline compiler intrinsic"
    /// Releases a response chain after its contents have been consumed.
    let hostBufferRelease (chain: int) : int = failwith "offline compiler intrinsic"
    /// Consumes a request chain and returns a response chain. The host does not enter the VM.
    let hostQuery (chain: int) : int = failwith "offline compiler intrinsic"
    /// Persistent traced state owned by the current VM world, not an F# module global.
    let loadDocumentState<'a> () : 'a option = failwith "offline compiler intrinsic"
    let storeDocumentState<'a> (state: 'a option) : unit = failwith "offline compiler intrinsic"

/// `count` code units (UTF-16, little-endian) of the input chain from code unit `start`, as a
/// string. Built in pieces: the runtime's arrays hold at most 65534 elements.
let private inputText (start: int) (count: int) : string =
    let chain = Browser.SharedMemory.EngineInputChainId
    let pieceSize = 32768
    let pieces = ResizeArray<string>()
    let mutable at = start
    let finish = start + count
    while at < finish do
        let n = min pieceSize (finish - at)
        let units : char[] = Array.zeroCreate n
        for i in 0 .. n - 1 do
            let lo = Native.hostBufferByte chain (2 * (at + i))
            let hi = Native.hostBufferByte chain (2 * (at + i) + 1)
            units.[i] <- char (lo ||| (hi <<< 8))
        pieces.Add(System.String(units))
        at <- at + n
    String.concat "" pieces

/// The number of code units in the input chain.
let private inputLength () : int = Native.hostBufferLength Browser.SharedMemory.EngineInputChainId / 2

/// The oracle's static render (`App --engine-diff`). Input chain: the viewport's width and height,
/// the HTML's length in code units (low 16 bits, then high), then the HTML, then the text of its
/// linked stylesheets. The document is rendered under the
/// oracle's host and its canonical display-list text written to a new host buffer, whose chain
/// is the result. `iterations` is the compiler's entry argument (1).
let renderStaticOracle (iterations: int) : int64 =
    let mutable chain = 0
    for _ in 1 .. iterations do
        // An exception is the result: the oracle reports it as the VM side's display list.
        let text =
            try
                Browser.StaticRender.installOracleHost ()
                let header = inputText 0 4
                let width = float (int header.[0])
                let height = float (int header.[1])
                let htmlLength = int header.[2] ||| (int header.[3] <<< 16)
                let html = inputText 4 htmlLength
                let css = inputText (4 + htmlLength) (inputLength () - 4 - htmlLength)
                Browser.StaticRender.toText (Browser.StaticRender.renderDocument html css width height)
            with ex -> "!exception " + ex.Message
        let builder = Native.hostBuilderBegin ()
        for c in text do
            Native.hostBuilderCodeUnit builder (int c) |> ignore
        chain <- Native.hostBuilderCommit builder
    int64 chain

// Production document protocol. The entry is intentionally a single dispatcher: the runtime
// image contains one compiled corpus, and the document itself lives in the traced world root.
module private DocumentRuntime =
    open Browser
    open Browser.VmWire
    let mutable pending = false

    let reader chain =
        let length = Native.hostBufferLength chain
        let mutable position = 0
        { Reader.Byte = fun () ->
            if position >= length then failwith "Truncated VM wire message"
            let b = Native.hostBufferByte chain position
            position <- position + 1
            b }

    let writer builder =
        { Writer.Byte = fun b ->
            if Native.hostBuilderByte builder b = 0 then failwith "VM buffer builder failed" }

    let query writeRequest readResponse =
        let builder = Native.hostBuilderBegin ()
        if builder <= 0 then failwith "VM buffer builder unavailable"
        let request =
            try
                writeRequest (writer builder)
                Native.hostBuilderCommit builder
            with _ ->
                Native.hostBuilderAbort builder |> ignore
                reraise ()
        if request <= 0 then failwith "VM request buffer unavailable"
        let response = Native.hostQuery request
        if response <= 0 then failwith "VM host query failed"
        try readResponse (reader response)
        finally Native.hostBufferRelease response |> ignore

    let failure r = readString r
    let textQuery tag url =
        query (fun w -> w.Byte tag; writeString w url) (fun r ->
            match r.Byte () with
            | 1 -> Ok (readString r)
            | 2 -> Error (failure r)
            | _ -> failwith "Unexpected text query response")

    let resolve baseUrl url =
        query (fun w -> w.Byte 1; writeString w baseUrl; writeString w url) (fun r ->
            match r.Byte () with
            | 1 -> readString r
            | 2 -> failwith (failure r)
            | _ -> failwith "Unexpected URL query response")

    /// Decode a transferred UTF-8 chain without constructing an oversized VM array.
    let utf8 chain =
        let len = Native.hostBufferLength chain
        let pieces = ResizeArray<string>()
        let chars : char[] = Array.zeroCreate 16384
        let mutable used = 0
        let emit c =
            if used = chars.Length then
                pieces.Add(System.String(chars))
                used <- 0
            chars.[used] <- char c
            used <- used + 1
        let mutable i = 0
        while i < len do
            let b = Native.hostBufferByte chain i
            i <- i + 1
            let mutable cp = b
            let mutable n = 0
            if b >= 240 && b <= 244 then cp <- b &&& 7; n <- 3
            elif b >= 224 && b <= 239 then cp <- b &&& 15; n <- 2
            elif b >= 194 && b <= 223 then cp <- b &&& 31; n <- 1
            elif b >= 128 then cp <- 65533
            let mutable valid = true
            let mutable k = 0
            while k < n && valid do
                if i >= len then valid <- false
                else
                    let next = Native.hostBufferByte chain i
                    if next < 128 || next > 191 then valid <- false
                    else
                        cp <- (cp <<< 6) ||| (next &&& 63)
                        i <- i + 1
                k <- k + 1
            if not valid || cp > 1114111 || (cp >= 55296 && cp <= 57343)
               || (n = 1 && cp < 128) || (n = 2 && cp < 2048) || (n = 3 && cp < 65536) then cp <- 65533
            if cp < 65536 then emit cp
            else
                let c = cp - 65536
                emit (55296 + (c >>> 10))
                emit (56320 + (c &&& 1023))
        if used > 0 then pieces.Add(System.String(Array.init used (fun j -> chars.[j])))
        String.concat "" pieces

    let fetch url =
        query (fun w -> w.Byte 2; writeString w url) (fun r ->
            match r.Byte () with
            | 2 -> Error (failure r)
            | 10 ->
                let chain = readInt r
                if chain < 0 then Error "Missing fetched data"
                elif chain = 0 then Ok ("", readString r)
                else
                    try
                        let effective = readString r
                        Ok (utf8 chain, effective)
                    finally Native.hostBufferRelease chain |> ignore
            | _ -> failwith "Unexpected fetch response")

    let fontTuple w families size weight italic =
        writeInt w (List.length families)
        for family in families do writeString w family
        writeFloat w size
        writeInt w weight
        writeBool w italic

    let styleFont (style: Style.Style) =
        let weight = match style.FontWeight with Style.Normal -> 400 | Style.Bold -> 700 | Style.Weight n -> n
        let italic = match style.FontStyle with Style.NormalStyle -> false | _ -> true
        style.FontFamily, style.FontSize, weight, italic

    let measure style text =
        let families, size, weight, italic = styleFont style
        query (fun w -> w.Byte 3; fontTuple w families size weight italic; writeString w text) (fun r ->
            match r.Byte () with 3 -> readFloat r | 2 -> failwith (failure r) | _ -> failwith "Unexpected width response")

    let metrics style =
        let families, size, weight, italic = styleFont style
        query (fun w -> w.Byte 4; fontTuple w families size weight italic) (fun r ->
            match r.Byte () with
            | 4 -> readFloat r, readFloat r, readFloat r, readFloat r
            | 2 -> failwith (failure r)
            | _ -> failwith "Unexpected metrics response")

    let glyphs style text =
        let families, size, weight, italic = styleFont style
        query (fun w -> w.Byte 5; fontTuple w families size weight italic; writeString w text) (fun r ->
            match r.Byte () with
            | 5 ->
                let n = readInt r
                if n < 0 || n > 65534 then failwith "Invalid glyph count"
                Array.init n (fun _ ->
                    ({ XOffset = readFloat r; Advance = readFloat r; Cluster = readInt r }: PaintHost.GlyphPosition))
            | 2 -> failwith (failure r)
            | _ -> failwith "Unexpected glyph response")

    let shape families size weight italic text x y =
        query (fun w -> w.Byte 6; fontTuple w families size weight italic; writeString w text; writeFloat w x; writeFloat w y) (fun r ->
            match r.Byte () with
            | 2 -> None
            | 6 ->
                let n = readInt r
                if n < 0 || n > 65534 then failwith "Invalid shaped glyph count"
                let ids = Array.zeroCreate<uint16> n
                let positions = Array.zeroCreate<float * float> n
                for i in 0 .. n - 1 do
                    ids.[i] <- uint16 (readInt r)
                    positions.[i] <- readFloat r, readFloat r
                let run: PaintHost.ShapedGlyphRun =
                    { GlyphIds = ids; Positions = positions
                      TotalAdvance = readFloat r; UsedFontFamily = readString r; SyntheticBold = readBool r }
                Some run
            | _ -> failwith "Unexpected shape response")

    let image url =
        query (fun w -> w.Byte 7; writeString w url) (fun r ->
            match r.Byte () with
            | 7 ->
                let handle, width, height = readInt r, readInt r, readInt r
                let bitmap: DrawOp.ImageBitmap = { W = width; H = height; Pixels = box handle }
                Ok bitmap
            | 2 ->
                let message = failure r
                if message = "loading" then pending <- true
                Error message
            | _ -> failwith "Unexpected image response")

    let imageSize url =
        query (fun w -> w.Byte 8; writeString w url) (fun r ->
            match r.Byte () with
            | 8 -> Some (readInt r, readInt r)
            | 2 ->
                let message = failure r
                if message = "loading" then pending <- true
                None
            | _ -> failwith "Unexpected image size response")

    let fontFace url family weight italic =
        query (fun w -> w.Byte 9; writeString w url; writeString w family; writeInt w weight; writeBool w italic) (fun r ->
            match r.Byte () with 9 -> () | 2 -> ignore (failure r) | _ -> failwith "Unexpected font response")

    let host : VmDocument.Host = { Resolve = resolve; Fetch = fetch; FontFace = fontFace }

    let isSvgUrl (url: string) =
        let lower = url.ToLowerInvariant()
        if lower.StartsWith("data:image/svg+xml") then true
        else
            let query = lower.IndexOf("?")
            let fragment = lower.IndexOf("#")
            let mutable finish = lower.Length
            if query >= 0 then finish <- min finish query
            if fragment >= 0 then finish <- min finish fragment
            lower.Substring(0, finish).EndsWith(".svg")

    let install (iframes: Map<string, Result<PaintHost.IframeDocument, string>>) =
        TextMetrics.installMeasurer
            { MeasureWidth = measure
              Metrics = fun style ->
                  let a, d, g, u = metrics style
                  { TextMetrics.ScaledMetrics.Ascender = a; Descender = d; LineGap = g; UnitsPerEm = u } }
        IncrementalLayout.imageSizeLookup <- Some imageSize
        PaintHost.install
            { MeasureTextForStyle = measure
              MetricsForStyle = fun style ->
                  let a, d, g, u = metrics style
                  { PaintHost.ScaledMetrics.Ascender = a; Descender = d; LineGap = g; UnitsPerEm = u }
              GlyphsForStyle = glyphs
              ShapeForRendering = shape
              IsSvgUrl = isSvgUrl
              LoadSvgContent = fun url -> match fetch url with Ok (text, _) -> Ok text | Error e -> Error e
              LoadImage = image
              GetImageSizeForLayout = imageSize
              LoadIframeDocument = fun url -> match Map.tryFind url iframes with Some frame -> frame | None -> Error ("Iframe unavailable: " + url)
              CanvasFrame = fun _ -> None
              VideoFrame = fun _ -> None }

    let rec extent (box: IncrementalLayout.MLayoutBox) =
        box.children |> List.fold (fun (w, h) child ->
            let cw, ch = extent child
            max w cw, max h ch) (box.x + box.width, box.y + box.height)

    let canvasBox (root: IncrementalLayout.MLayoutBox) =
        let html = if root.tag = "html" then root else root.children |> List.tryFind (fun b -> b.tag = "html") |> Option.defaultValue root
        let body = html.children |> List.tryFind (fun b -> b.tag = "body")
        html, body

    let frame (doc: VmDocument.Document) width height scale scrollX scrollY =
        let invalidated = doc.LastScale <> scale || doc.AwaitingResources
        if invalidated then doc.Cache <- Map.empty
        doc.LastScale <- scale
        pending <- false
        install doc.Iframes
        ImageSource.setDevicePixelRatio scale
        let root =
            match doc.Layout with
            | Some previous when not invalidated && width = doc.ViewWidth && height = doc.ViewHeight && not doc.Root.subtreeDirty -> previous
            | _ -> VmDocument.layout doc width height
        doc.Layout <- Some root
        doc.ViewWidth <- width; doc.ViewHeight <- height
        doc.ScrollX <- scrollX; doc.ScrollY <- scrollY
        let html, body = canvasBox root
        let background =
            match html.style.BackgroundColor with
            | Some c -> c
            | None -> body |> Option.bind (fun b -> b.style.BackgroundColor) |> Option.defaultValue DrawOp.Color.white
        let imageUrl =
            match html.style.BackgroundImage with
            | Some url -> Some url
            | None -> body |> Option.bind (fun b -> b.style.BackgroundImage)
        let bgOps =
            match imageUrl with
            | Some url ->
                match image url with
                | Ok bitmap when bitmap.W > 0 && bitmap.H > 0 ->
                    let iw, ih = float bitmap.W, float bitmap.H
                    let s = max (width / iw) (height / ih)
                    let w, h = iw * s, ih * s
                    [ DrawOp.DrawImage(scrollX + (width - w) / 2.0, scrollY + (height - h) / 2.0, w, h, bitmap) ]
                | _ -> []
            | None -> []
        let w, h = extent root
        // The persistent selection and DOM live in the traced document root.
        // Paint's legacy globals are borrowed only for this synchronous call.
        let oldSelection = Browser.Selection.currentSelection
        let oldRoot = Browser.Selection.domRoot
        let oldEditable = Browser.Selection.focusedEditableId
        let oldScroll = Paint.scrollState
        let oldViewport = Paint.viewportPaintContext
        let oldTextNodes = Paint.selectionTextNodes
        let oldTextOffsets = Paint.selectionTextOffsets
        let ops =
            try
                Browser.Selection.currentSelection <- doc.Selection
                Browser.Selection.domRoot <- Some doc.Root
                Browser.Selection.focusedEditableId <- None
                Paint.scrollState <- Map.empty
                Paint.setViewportPaintContext scrollX scrollY width height
                Paint.selectionTextNodes <- Some doc.Nodes
                Paint.selectionTextOffsets <- Map.empty
                bgOps @ Paint.paint root
            finally
                Browser.Selection.currentSelection <- oldSelection
                Browser.Selection.domRoot <- oldRoot
                Browser.Selection.focusedEditableId <- oldEditable
                Paint.scrollState <- oldScroll
                Paint.viewportPaintContext <- oldViewport
                Paint.selectionTextNodes <- oldTextNodes
                Paint.selectionTextOffsets <- oldTextOffsets
        doc.AwaitingResources <- pending
        max width w, max height h, background, ops

let documentMain (iterations: int) : int64 =
    let mutable result = 0
    for _ in 1 .. iterations do
        let mutable builder = Native.hostBuilderBegin ()
        if builder <= 0 then failwith "VM output buffer unavailable"
        let mutable output = DocumentRuntime.writer builder
        try
            let input = DocumentRuntime.reader Browser.SharedMemory.EngineInputChainId
            match input.Byte () with
            | 1 ->
                let url = Browser.VmWire.readString input
                let html = Browser.VmWire.readString input
                DocumentRuntime.install Map.empty
                match Browser.VmDocument.create DocumentRuntime.host url html with
                | Ok doc ->
                    Native.storeDocumentState (Some doc)
                    output.Byte 0
                    match doc.Refresh with
                    | None -> Browser.VmWire.writeBool output false
                    | Some (delay, url) ->
                        Browser.VmWire.writeBool output true
                        Browser.VmWire.writeFloat output delay
                        Browser.VmWire.writeString output url
                | Error e ->
                    output.Byte (if e.StartsWith("executable script") || e.StartsWith("unsupported iframe srcdoc") then 1 else 2)
                    Browser.VmWire.writeString output e
            | 2 ->
                let width = Browser.VmWire.readFloat input
                let height = Browser.VmWire.readFloat input
                let scale = Browser.VmWire.readFloat input
                let scrollX = Browser.VmWire.readFloat input
                let scrollY = Browser.VmWire.readFloat input
                match Native.loadDocumentState<Browser.VmDocument.Document> () with
                | None -> failwith "No VM document"
                | Some doc ->
                    let w, h, color, ops = DocumentRuntime.frame doc width height scale scrollX scrollY
                    output.Byte 0
                    Browser.VmWire.writeFloat output w
                    Browser.VmWire.writeFloat output h
                    Browser.VmWire.writeString output doc.Title
                    output.Byte (int color.R); output.Byte (int color.G); output.Byte (int color.B); output.Byte (int color.A)
                    Browser.VmWire.writeBool output (not DocumentRuntime.pending)
                    Browser.VmWire.writeDrawOps output (fun pixels -> unbox<int> pixels) ops
            | 3 ->
                Native.storeDocumentState<Browser.VmDocument.Document> None
                output.Byte 0
            | 4 ->
                let event = Browser.VmWire.readInputEvent input
                match Native.loadDocumentState<Browser.VmDocument.Document> () with
                | None -> failwith "No VM document"
                | Some doc ->
                    DocumentRuntime.install doc.Iframes
                    let response = Browser.VmDocument.input doc event
                    output.Byte 0
                    Browser.VmWire.writeInputResult output response
            | _ -> failwith "Unknown VM document request"
        with ex ->
            Native.hostBuilderAbort builder |> ignore
            builder <- Native.hostBuilderBegin ()
            if builder <= 0 then failwith "VM error buffer unavailable"
            output <- DocumentRuntime.writer builder
            output.Byte 2
            Browser.VmWire.writeString output ex.Message
        result <- Native.hostBuilderCommit builder
    int64 result

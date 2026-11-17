/// Synchronous, non-reentrant host services for the FCS-compiled document engine.
/// Only scalar values and immutable byte-chain IDs cross this boundary; a session owns
/// decoded image handles for one VM document. No callback executes VM code.
module App.EngineVmHost

open System
open System.Collections.Generic
open Rbt.Renderer.Types

module Wire = Browser.VmWire
module Buffers = Browser.SharedMemory
type MediaResource =
    { mutable DecoderSession: int
      mutable DecoderErrorReported: bool
      Events: Queue<int * int * int * int * string> }

let mutable private nextMediaId = 0

type QueryResponse =
    { Payload: byte[]
      Body: ArraySegment<byte> list option }


type Session(mediaServices: App.DocumentMediaServices.Session,
             ?inputs: App.EngineVmInputs.ReplayInputs, ?query: byte[] -> QueryResponse,
             ?onReady: unit -> unit, ?cancellationToken: Threading.CancellationToken,
             ?maxResourceFetches: int, ?maxResourceBytes: int64) =
    let images = Dictionary<int, Framebuffer>()
    let imageUrls = Dictionary<string, int>(StringComparer.Ordinal)
    let scriptFetches = Collections.Concurrent.ConcurrentDictionary<string, Threading.Tasks.Task<byte[] * string>>(StringComparer.Ordinal)
    let replayScriptFetches = Collections.Concurrent.ConcurrentDictionary<string, Threading.Tasks.Task<App.EngineVmInputs.ResourceResponse>>(StringComparer.Ordinal)
    let replayImages = Dictionary<string, Result<Framebuffer, string>>(StringComparer.Ordinal)
    let media = Dictionary<int, MediaResource>()
    let mutable disposed = false
    let cancellationToken = defaultArg cancellationToken Threading.CancellationToken.None
    let maxResourceFetches = defaultArg maxResourceFetches Int32.MaxValue
    let maxResourceBytes = defaultArg maxResourceBytes Int64.MaxValue
    member _.ValidateResourceBytes(length: int64) =
        if length > maxResourceBytes then failwith "Native resource exceeds 16 MiB"
    member _.HasReadyScriptFetches =
        (scriptFetches.Values |> Seq.exists (fun fetch -> fetch.IsCompleted))
        || (replayScriptFetches.Values |> Seq.exists (fun fetch -> fetch.IsCompleted))
    member _.NotifyReady() =
        if not disposed then
            match onReady with
            | Some callback -> try callback() with _ -> ()
            | None -> ()
    member _.Images = images
    member _.ImageUrls = imageUrls
    member _.ScriptFetches = scriptFetches
    member _.Inputs = inputs
    member _.Query = query
    member _.CancellationToken = cancellationToken
    member _.MaxResourceFetches = maxResourceFetches
    member _.MediaServices = mediaServices
    member _.ReplayScriptFetches = replayScriptFetches
    member _.ReplayImages = replayImages
    member _.Media = media
    member _.GetMedia(id: int) =
        match media.TryGetValue id with
        | true, resource -> resource
        | _ -> failwithf "VM media resource %d does not belong to this document" id
    member _.ResolveImage(handle: int) : obj =
        match images.TryGetValue handle with
        | true, framebuffer -> box framebuffer
        | _ -> failwithf "VM image handle %d does not belong to this document" handle
    interface IDisposable with
        member _.Dispose() =
            disposed <- true
            inputs |> Option.iter (fun controller -> controller.CancelPending())
            imageUrls.Clear()
            scriptFetches.Clear()
            replayScriptFetches.Clear()
            replayImages.Clear()
            for resource in media.Values do mediaServices.ReleaseDecoder resource.DecoderSession
            media.Clear()
            images.Clear()

let mutable private current: Session option = None
let mutable private nextImageId = 0

let withSession (session: Session) (callback: unit -> 'T) : 'T =
    if current.IsSome then failwith "Reentrant VM document host query"
    current <- Some session
    try callback ()
    finally current <- None

let private session () =
    match current with
    | Some session -> session
    | None -> failwith "VM host query outside a document call"

let private makeChain (bytes: byte[]) =
    if bytes.Length = 0 then 0
    else
        let segment = Buffers.createOwnedImmutableBuffer bytes
        try Buffers.createImmutableBufferChain [segment]
        with _ ->
            Buffers.releaseImmutableBuffer segment |> ignore
            reraise()

let private makeBodyChain (segments: ArraySegment<byte> list) =
    let ids = ResizeArray<int>()
    try
        for segment in segments do
            if segment.Count > 0 then
                ids.Add(Buffers.createOwnedImmutableBufferSlice segment.Array segment.Offset segment.Count)
        Buffers.createImmutableBufferChain ids
    with _ ->
        for id in ids do Buffers.releaseImmutableBuffer id |> ignore
        reraise()

let private loadReplayImage (owner: Session) (inputs: App.EngineVmInputs.ReplayInputs) url =
    match owner.ReplayImages.TryGetValue url with
    | true, result -> result
    | _ ->
        let response = inputs.ReadResource url
        let result = Platform.ImageDecode.decodeBytesToFramebuffer response.Bytes
        owner.ReplayImages.[url] <- result
        result

let private fontSpec (reader: Wire.Reader) =
    let count = Wire.readInt reader
    if count < 0 || count > 1024 then failwith "Invalid VM font family count"
    let families = [ for _ in 1 .. count -> Wire.readString reader ]
    let size = Wire.readFloat reader
    let weight = Wire.readInt reader
    let italic = Wire.readBool reader
    families, size, weight, italic

let private styleFor families size weight italic =
    { Browser.Style.Style.defaults with
        FontFamily = families
        FontSize = size
        FontWeight = Browser.Style.Weight weight
        FontStyle = if italic then Browser.Style.Italic else Browser.Style.NormalStyle }

/// Native service execution takes explicit session ownership and returns bytes, never
/// process-local chain IDs. Only the JIT adapter below materializes child-local chains.
let executeQuery (owner: Session) (bytes: byte[]) : QueryResponse =
    let mutable offset = 0
    let reader : Wire.Reader =
        { Byte = fun () ->
            if offset >= bytes.Length then failwith "Truncated VM query"
            let value = int bytes.[offset]
            offset <- offset + 1
            value
          Remaining = fun () -> bytes.Length - offset }
    let response = ResizeArray<byte>()
    let mutable body: ArraySegment<byte> list option = None
    let writer : Wire.Writer = { Byte = fun value -> response.Add(byte value) }
    let text value = writer.Byte 1; Wire.writeString writer value
    let failure value = writer.Byte 2; Wire.writeString writer value
    let number value = writer.Byte 3; Wire.writeFloat writer value
    let success () = writer.Byte 9
    try
        match reader.Byte() with
        | 1 ->
            let baseUrl, reference = Wire.readString reader, Wire.readString reader
            text (Browser.UrlService.resolve baseUrl reference)
        | 2 ->
            let url = Wire.readString reader
            let segments, effectiveUrl =
                match owner.Inputs with
                | Some inputs ->
                    let response = inputs.ReadResource url
                    [ ArraySegment<byte>(response.Bytes) ], response.EffectiveUrl
                | None ->
                    let segments, _, effectiveUrl = Browser.NetworkService.fetchByteSegmentsWithEffectiveUrl url owner.CancellationToken
                    segments, effectiveUrl
            owner.ValidateResourceBytes(segments |> List.sumBy (fun segment -> int64 segment.Count))
            body <- Some segments
            writer.Byte 10
            Wire.writeInt writer 0
            Wire.writeString writer effectiveUrl
        | 3 ->
            let families, size, weight, italic = fontSpec reader
            let value = Browser.FontCache.measureTextForStyle (styleFor families size weight italic) (Wire.readString reader)
            number value
        | 4 ->
            let families, size, weight, italic = fontSpec reader
            let metrics = Browser.FontCache.metricsForStyle (styleFor families size weight italic)
            writer.Byte 4
            Wire.writeFloat writer metrics.Ascender
            Wire.writeFloat writer metrics.Descender
            Wire.writeFloat writer metrics.LineGap
            Wire.writeFloat writer metrics.UnitsPerEm
        | 5 ->
            let families, size, weight, italic = fontSpec reader
            let glyphs = Browser.FontCache.glyphsForStyle (styleFor families size weight italic) (Wire.readString reader)
            writer.Byte 5
            Wire.writeInt writer glyphs.Length
            for glyph in glyphs do
                Wire.writeFloat writer glyph.XOffset
                Wire.writeFloat writer glyph.Advance
                Wire.writeInt writer glyph.Cluster
        | 6 ->
            let families, size, weight, italic = fontSpec reader
            let textValue = Wire.readString reader
            let x, y = Wire.readFloat reader, Wire.readFloat reader
            match Browser.FontCache.shapeForRendering families size weight italic textValue x y with
            | None -> failure "No font available for text shaping"
            | Some shaped ->
                writer.Byte 6
                Wire.writeInt writer shaped.GlyphIds.Length
                for i in 0 .. shaped.GlyphIds.Length - 1 do
                    let gx, gy = shaped.Positions.[i]
                    Wire.writeInt writer (int shaped.GlyphIds.[i])
                    Wire.writeFloat writer gx
                    Wire.writeFloat writer gy
                Wire.writeFloat writer shaped.TotalAdvance
                Wire.writeString writer shaped.UsedFontFamily
                Wire.writeBool writer shaped.SyntheticBold
        | 7 ->
            let url = Wire.readString reader
            let result =
                match owner.Inputs with
                | Some inputs -> loadReplayImage owner inputs url
                | None -> Browser.ImageLoader.loadImage url
            match result with
            | Error reason -> failure reason
            | Ok framebuffer ->
                let handle =
                    match owner.ImageUrls.TryGetValue url with
                    | true, id ->
                        owner.Images.[id] <- framebuffer
                        id
                    | _ ->
                        let id = Threading.Interlocked.Increment(&nextImageId)
                        if id <= 0 then failwith "VM image handle space exhausted"
                        owner.ImageUrls.[url] <- id
                        owner.Images.[id] <- framebuffer
                        id
                writer.Byte 7
                Wire.writeInt writer handle
                Wire.writeInt writer framebuffer.W
                Wire.writeInt writer framebuffer.H
        | 8 ->
            let url = Wire.readString reader
            match owner.Inputs with
            | Some inputs ->
                match loadReplayImage owner inputs url with
                | Ok framebuffer ->
                    writer.Byte 8
                    Wire.writeInt writer framebuffer.W
                    Wire.writeInt writer framebuffer.H
                | Error reason -> failure reason
            | None ->
                match Browser.ImageLoader.getImageSizeForLayout url with
                | Some (width, height) ->
                    writer.Byte 8
                    Wire.writeInt writer width
                    Wire.writeInt writer height
                | None ->
                    match Browser.ImageLoader.loadImage url with
                    | Ok framebuffer ->
                        writer.Byte 8
                        Wire.writeInt writer framebuffer.W
                        Wire.writeInt writer framebuffer.H
                    | Error reason -> failure reason
        | 9 ->
            let url = Wire.readString reader
            let family = Wire.readString reader
            let weight = Wire.readInt reader
            let italic = Wire.readBool reader
            let bytes =
                match owner.Inputs with
                | Some inputs -> (inputs.ReadResource url).Bytes
                | None ->
                    let bytes, _, _ = Browser.NetworkService.fetchBytesWithContentTypeAndEffectiveUrl url owner.CancellationToken
                    bytes
            owner.ValidateResourceBytes(int64 bytes.Length)
            Browser.FontCache.registerWebFont family weight italic bytes
            success()
        | 10 ->
            let id = Threading.Interlocked.Increment(&nextMediaId)
            if id <= 0 then failwith "VM media resource space exhausted"
            owner.Media.[id] <- { DecoderSession = 0; DecoderErrorReported = false; Events = Queue() }
            writer.Byte 11
            Wire.writeInt writer id
        | 11 ->
            let resource = owner.GetMedia(Wire.readInt reader)
            let url = Wire.readString reader
            owner.MediaServices.ReleaseDecoder resource.DecoderSession
            resource.DecoderSession <- 0
            resource.Events.Clear()
            if not (String.IsNullOrWhiteSpace url) && not (url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) then
                resource.Events.Enqueue(2, 0, 2, 0, "")
                resource.Events.Enqueue(1, 0, 3, 4, "MEDIA_ELEMENT_ERROR: Format error")
            success()
        | 12 ->
            let resource = owner.GetMedia(Wire.readInt reader)
            if resource.DecoderSession > 0 then Platform.VideoDecode.play resource.DecoderSession
            success()
        | 13 ->
            let resource = owner.GetMedia(Wire.readInt reader)
            if resource.DecoderSession > 0 then Platform.VideoDecode.pause resource.DecoderSession
            success()
        | 14 ->
            let id = Wire.readInt reader
            let mseId = Wire.readInt reader
            let resource = owner.GetMedia id
            owner.MediaServices.ReleaseDecoder resource.DecoderSession
            resource.Events.Clear()
            resource.DecoderSession <- owner.MediaServices.Attach(mseId, id)
            resource.DecoderErrorReported <- false
            success()
        | 16 ->
            let resource = owner.GetMedia(Wire.readInt reader)
            if resource.DecoderSession > 0 && not resource.DecoderErrorReported then
                match Platform.VideoDecode.getSessionState resource.DecoderSession with
                | Some (Platform.VideoDecode.ErrorState, _) ->
                    resource.DecoderErrorReported <- true
                    resource.Events.Enqueue(1, 0, 3, 4, "MEDIA_ELEMENT_ERROR: Format error")
                | _ -> ()
            if resource.Events.Count = 0 then writer.Byte 12
            else
                let code, readyState, networkState, errorCode, message = resource.Events.Dequeue()
                writer.Byte 13
                Wire.writeString writer (if code = 2 then "loadstart" else "error")
                Wire.writeInt writer readyState
                Wire.writeInt writer networkState
                Wire.writeInt writer errorCode
                Wire.writeString writer message
        | 15 ->
            let url = Wire.readString reader
            let ready =
                match owner.Inputs with
                | Some inputs ->
                    let task =
                        match owner.ReplayScriptFetches.TryGetValue url with
                        | true, task -> task
                        | _ ->
                            if owner.ReplayScriptFetches.Count >= owner.MaxResourceFetches then
                                failwith "Native script resource registration limit exceeded"
                            let task = inputs.Request(App.EngineVmInputs.Url url, onComplete = (fun () -> owner.NotifyReady()))
                            owner.ReplayScriptFetches.[url] <- task
                            task
                    if not task.IsCompleted then None
                    else
                        let mutable removed = Unchecked.defaultof<Threading.Tasks.Task<App.EngineVmInputs.ResourceResponse>>
                        owner.ReplayScriptFetches.TryRemove(url, &removed) |> ignore
                        let response = task.GetAwaiter().GetResult()
                        Some (response.Bytes, response.EffectiveUrl)
                | None ->
                    let task =
                        match owner.ScriptFetches.TryGetValue url with
                        | true, task -> task
                        | _ ->
                            if owner.ScriptFetches.Count >= owner.MaxResourceFetches then
                                failwith "Native script resource registration limit exceeded"
                            let task =
                                Threading.Tasks.Task.Run<byte[] * string>(fun () ->
                                    let bytes, _, effectiveUrl = Browser.NetworkService.fetchBytesWithContentTypeAndEffectiveUrl url owner.CancellationToken
                                    bytes, effectiveUrl)
                            owner.ScriptFetches.[url] <- task
                            task.ContinueWith(
                                Action<Threading.Tasks.Task<byte[] * string>>(fun _ -> owner.NotifyReady()),
                                Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously) |> ignore
                            task
                    if not task.IsCompleted then None
                    else
                        let mutable removed = Unchecked.defaultof<Threading.Tasks.Task<byte[] * string>>
                        owner.ScriptFetches.TryRemove(url, &removed) |> ignore
                        Some (task.GetAwaiter().GetResult())
            match ready with
            | None -> writer.Byte 12
            | Some (bytes, effectiveUrl) ->
                owner.ValidateResourceBytes(int64 bytes.Length)
                writer.Byte 10
                body <- Some [ ArraySegment<byte>(bytes) ]
                Wire.writeInt writer 0
                Wire.writeString writer effectiveUrl
        | 17 ->
            let url = Wire.readString reader
            let part = Wire.readInt reader
            let value =
                if part = 1 then url
                else
                    match Uri.TryCreate(url, UriKind.Absolute) with
                    | true, uri ->
                        match part with
                        | 2 -> uri.Scheme + ":"
                        | 3 -> uri.Authority
                        | 4 -> uri.Host
                        | 5 -> if uri.IsDefaultPort then "" else string uri.Port
                        | 6 -> uri.AbsolutePath
                        | 7 -> uri.Query
                        | 8 -> uri.Fragment
                        | 9 -> uri.GetLeftPart(UriPartial.Authority)
                        | _ -> ""
                    | _ -> ""
            text value
        | 18 ->
            let query = Wire.readString reader
            let width = Wire.readFloat reader
            let height = Wire.readFloat reader
            writer.Byte 14
            Wire.writeBool writer (Browser.StyleService.evaluateMediaQuery query width height)
        | tag -> failwithf "Unknown VM host query tag %d" tag
        if offset <> bytes.Length then failwith "Trailing VM query bytes"
    with ex ->
        response.Clear()
        body <- None
        failure ex.Message
    { Payload = response.ToArray(); Body = body }

let private query (requestChain: int) : int =
    let started = App.EngineAttribution.now ()
    let nativeBefore = App.EngineAttribution.Child.nativeMsSoFar ()
    let bytes =
        try
            match Buffers.readImmutableBufferChain requestChain with
            | Some bytes -> bytes
            | None -> failwithf "Missing VM query chain %d" requestChain
        finally Buffers.releaseImmutableBufferChain requestChain |> ignore
    let owner = session()
    let response =
        if bytes.Length = 2 && bytes.[0] = App.EngineAttribution.Child.MarkQueryTag then
            // A timing mark from the VM engine (engine/vm/VmEntry.fs); answered locally.
            App.EngineAttribution.Child.mark (int bytes.[1])
            { Payload = [| 9uy |]; Body = None }
        else
            match owner.Query with
            | Some remote ->
                App.EngineAttribution.Child.pendingQueryTag <- (if bytes.Length > 0 then int bytes.[0] else 0)
                remote bytes
            | None -> executeQuery owner bytes
    let bodyChain =
        match response.Body with
        | None -> 0
        | Some segments ->
            if response.Payload.Length < 5 || response.Payload.[0] <> 10uy then
                failwith "Invalid VM resource body response"
            let chain = makeBodyChain segments
            for shift in 0 .. 3 do
                response.Payload.[shift + 1] <- byte ((chain >>> (shift * 8)) &&& 255)
            chain
    try
        try makeChain response.Payload
        with _ ->
            if bodyChain > 0 then Buffers.releaseImmutableBufferChain bodyChain |> ignore
            reraise()
    finally
        let nativeDuring = App.EngineAttribution.Child.nativeMsSoFar () - nativeBefore
        App.EngineAttribution.Child.recordHostLocal (App.EngineAttribution.ms started (App.EngineAttribution.now ()) - nativeDuring)

let install () =
    let jit = Js.Program.ensureJitInitialized()
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_engine_query"
        (Js.Compile.Compile.DomUnaryDelegate(fun chain -> int64 (query (int chain))))

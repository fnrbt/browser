/// Synchronous, non-reentrant host services for the FCS-compiled document engine.
/// Only scalar values and immutable byte-chain IDs cross this boundary; a session owns
/// decoded image handles for one VM document. No callback executes VM code.
module App.EngineVmHost

open System
open System.Buffers
open System.Collections.Generic
open System.IO
open System.Threading
open Rbt.Renderer.Types

module Wire = Browser.VmWire
module Buffers = Browser.SharedMemory
type private MediaDownload = Threading.CancellationTokenSource * Threading.Tasks.Task<(byte[] * int) option>

/// A source's download and decoder callbacks can outlive the query that started
/// them. Suppress old wakeups on replacement, and coalesce frames until polled.
type private MediaNotifications(id: int, gate: obj, pending: HashSet<int>, wake: unit -> unit) =
    let mutable enabled = true
    member _.Signal() =
        let added = lock gate (fun () -> enabled && pending.Add id)
        if added then wake()
    member _.Acknowledge() =
        lock gate (fun () -> pending.Remove id |> ignore)
    member _.Silence() =
        lock gate (fun () ->
            enabled <- false
            pending.Remove id |> ignore)
    member _.Resume() = lock gate (fun () -> enabled <- true)

type private MediaResource =
    { mutable DecoderSession: int
      mutable Notifications: MediaNotifications option
      mutable Download: MediaDownload option
      mutable IsMse: bool
      mutable WantsPlay: bool
      mutable Loop: bool
      mutable Playing: bool
      mutable NetworkState: int
      mutable FrameHandle: int
      mutable FrameSerial: int64 voption
      mutable LastTimeUpdate: float
      Events: Queue<string * int * int * int * string> }

let mutable private nextMediaId = 0
let mutable private nextImageId = 0

let private allocateImageHandle () =
    let id = Threading.Interlocked.Increment(&nextImageId)
    if id <= 0 then failwith "VM image handle space exhausted"
    id

let private enqueue resource name ready error message =
    resource.Events.Enqueue(name, ready, resource.NetworkState, error, message)

let private unsupportedMedia = "MEDIA_ELEMENT_ERROR: Format error"

let private isDirectMediaCandidate (url: string) =
    url.StartsWith("data:video/webm,", StringComparison.OrdinalIgnoreCase)
    || url.StartsWith("data:video/webm;", StringComparison.OrdinalIgnoreCase)
    || url.StartsWith("data:video/mp4,", StringComparison.OrdinalIgnoreCase)
    || url.StartsWith("data:video/mp4;", StringComparison.OrdinalIgnoreCase)
    || (Browser.UrlService.isHttpUrl url
        && (match Uri.TryCreate(url, UriKind.Absolute) with
            | true, uri ->
                match IO.Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() with
                | ".gif" | ".ogg" | ".ogv" | ".mpd" -> false
                | _ -> true
            | _ -> false))

let private flattenSegments (segments: ArraySegment<byte> list) =
    let count = segments |> List.sumBy (fun segment -> int64 segment.Count)
    if count <= 0L || count > int64 Platform.VideoDecode.maxDirectSourceBytes then
        None
    else
        let count = int count
        let bytes =
            match segments with
            | [segment] when segment.Offset = 0 && segment.Array.Length = count -> segment.Array
            | _ ->
                let bytes = Array.zeroCreate<byte> count
                let mutable offset = 0
                for segment in segments do
                    if segment.Count > 0 then
                        Array.Copy(segment.Array, segment.Offset, bytes, offset, segment.Count)
                        offset <- offset + segment.Count
                bytes
        Some (bytes, count)

let private decoderInput (segments: ArraySegment<byte> list) =
    match flattenSegments segments with
    | Some (bytes, count) when count >= 4 -> Some (bytes, count)
    | _ -> None

let private fetchUrlBytes (inputs: App.EngineVmInputs.ReplayInputs option) (url: string) (token: Threading.CancellationToken) =
    let segments =
        match inputs with
        | Some replay ->
            let response = replay.ReadResource url
            if response.Status < 200 || response.Status >= 300 then
                failwithf "HTTP %d" response.Status
            [ ArraySegment<byte>(response.Bytes) ]
        | None ->
            let segments, _ =
                Browser.HttpFetch.fetchByteSegmentsBounded
                    url (int64 Platform.VideoDecode.maxDirectSourceBytes) token
            segments
    token.ThrowIfCancellationRequested()
    flattenSegments segments

let private fetchRangeBytes (inputs: App.EngineVmInputs.ReplayInputs option) (url: string) (startByte: int64) (length: int64) (token: Threading.CancellationToken) =
    if startByte < 0L || length <= 0L then None
    else
        let endByte = startByte + length - 1L
        match inputs with
        | Some replay ->
            let response = replay.ReadResource url
            if response.Status < 200 || response.Status >= 300 then None
            else
                let avail = max 0L (int64 response.Bytes.Length - startByte)
                let take = int (min avail length)
                if take <= 0 then None
                else
                    let slice = Array.zeroCreate<byte> take
                    Array.Copy(response.Bytes, int startByte, slice, 0, take)
                    Some (slice, take)
        | None ->
            let request : Browser.HttpFetch.HttpRequest = {
                Url = url
                Method = "GET"
                Headers = [ "Range", $"bytes={startByte}-{endByte}" ]
                Body = None
            }
            let status, segments, _ = Browser.HttpFetch.fetchByteSegmentsWithRequest None request token
            token.ThrowIfCancellationRequested()
            if status <> 200 && status <> 206 then None
            else
                match flattenSegments segments with
                | Some (bytes, count) when status = 200 && int64 count > startByte + length ->
                    let take = int length
                    let slice = Array.zeroCreate<byte> take
                    Array.Copy(bytes, int startByte, slice, 0, take)
                    Some (slice, take)
                | other -> other

let private isM3u8Playlist (url: string) (bytes: byte[]) (count: int) =
    let pathIsM3u8 =
        match Uri.TryCreate(url, UriKind.Absolute) with
        | true, uri -> uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
        | _ -> false
    let prefixLen = min count 64
    let prefix =
        if prefixLen <= 0 then ""
        else Text.Encoding.UTF8.GetString(bytes, 0, prefixLen).TrimStart([| '\uFEFF'; ' '; '\t'; '\r'; '\n' |])
    pathIsM3u8 || prefix.StartsWith("#EXTM3U", StringComparison.Ordinal)

let private resolveHlsUrl (baseUrl: string) (rel: string) =
    let trimmed = rel.Trim()
    match Uri.TryCreate(baseUrl, UriKind.Absolute) with
    | true, baseUri ->
        match Uri.TryCreate(baseUri, trimmed) with
        | true, resolved -> resolved.AbsoluteUri
        | _ -> trimmed
    | _ -> trimmed

let private parseHlsAttr (line: string) (key: string) =
    let needle = key + "="
    let mutable pos = 0
    let mutable result = None
    while pos < line.Length && result.IsNone do
        let idx = line.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase)
        if idx < 0 then pos <- line.Length
        elif idx > 0 && (Char.IsLetterOrDigit line.[idx - 1] || line.[idx - 1] = '-') then
            pos <- idx + needle.Length
        else
            let start = idx + needle.Length
            if start < line.Length && line.[start] = '"' then
                let closeIdx = line.IndexOf('"', start + 1)
                if closeIdx > start then
                    result <- Some (line.Substring(start + 1, closeIdx - start - 1))
                pos <- line.Length
            else
                let commaIdx = line.IndexOf(',', start)
                let endPos = if commaIdx >= 0 then commaIdx else line.Length
                result <- Some (line.Substring(start, endPos - start).Trim())
                pos <- line.Length
    result

let private parseByteRangeSpec (spec: string) (defaultOffset: int64) =
    let s = spec.Trim()
    let atIdx = s.IndexOf('@')
    if atIdx >= 0 then
        match Int64.TryParse(s.AsSpan(0, atIdx)), Int64.TryParse(s.AsSpan(atIdx + 1)) with
        | (true, len), (true, off) when len > 0L && off >= 0L -> Some (off, len)
        | _ -> None
    else
        match Int64.TryParse(s) with
        | true, len when len > 0L -> Some (defaultOffset, len)
        | _ -> None

let private parseHlsMedia (inputs: App.EngineVmInputs.ReplayInputs option) (playlistUrl: string) (playlistText: string) (token: Threading.CancellationToken) =
    let lines = playlistText.Replace("\r\n", "\n").Split('\n')
    let isMaster = lines |> Array.exists (fun l -> l.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
    let mediaUrl, mediaText =
        if not isMaster then playlistUrl, playlistText
        else
            let variants = ResizeArray<int * int * string>()
            let mutable i = 0
            while i < lines.Length do
                let line = lines.[i].Trim()
                if line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal) then
                    let bw =
                        match parseHlsAttr line "BANDWIDTH" with
                        | Some s -> match Int32.TryParse(s) with true, v -> v | _ -> 0
                        | _ -> 0
                    let h =
                        match parseHlsAttr line "RESOLUTION" with
                        | Some s ->
                            let x = s.IndexOf('x')
                            if x >= 0 then match Int32.TryParse(s.AsSpan(x + 1)) with true, v -> v | _ -> 0
                            else 0
                        | _ -> 0
                    let mutable j = i + 1
                    while j < lines.Length && (String.IsNullOrWhiteSpace lines.[j] || lines.[j].TrimStart().StartsWith("#", StringComparison.Ordinal)) do
                        j <- j + 1
                    if j < lines.Length then
                        variants.Add(h, bw, resolveHlsUrl playlistUrl lines.[j])
                    i <- j + 1
                else
                    i <- i + 1
            if variants.Count = 0 then failwith "Empty HLS master playlist"
            let chosen =
                let hdCapped = variants |> Seq.filter (fun (h, _, _) -> h > 0 && h <= 720) |> Seq.toArray
                if hdCapped.Length > 0 then
                    let mid = hdCapped |> Array.filter (fun (h, _, _) -> h >= 360)
                    let pool = if mid.Length > 0 then mid else hdCapped
                    pool |> Array.sortByDescending (fun (h, bw, _) -> bw, h) |> Array.head
                else
                    variants
                    |> Seq.sortBy (fun (h, bw, _) -> (if h > 0 then h else Int32.MaxValue), bw)
                    |> Seq.head
            let _, _, variantUrl = chosen
            match fetchUrlBytes inputs variantUrl token with
            | Some (vBytes, vCount) -> variantUrl, Text.Encoding.UTF8.GetString(vBytes, 0, vCount)
            | None -> failwith "HLS variant playlist unavailable"

    let mLines = mediaText.Replace("\r\n", "\n").Split('\n')
    let mutable mapSpec : (string * (int64 * int64) option) option = None
    let segments = ResizeArray<string * (int64 * int64) option>()
    let mutable nextByteRange : (int64 * int64) option = None
    let mutable lastByteEnd = 0L
    let mutable pendingSeg = false
    for rawLine in mLines do
        let line = rawLine.Trim()
        if line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal) then
            match parseHlsAttr line "URI" with
            | Some mapUri ->
                let resolved = resolveHlsUrl mediaUrl mapUri
                let rangeOpt =
                    match parseHlsAttr line "BYTERANGE" with
                    | Some br -> parseByteRangeSpec br 0L
                    | None -> None
                mapSpec <- Some (resolved, rangeOpt)
            | None -> ()
        elif line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal) then
            let spec = line.Substring("#EXT-X-BYTERANGE:".Length)
            match parseByteRangeSpec spec lastByteEnd with
            | Some (off, len) ->
                nextByteRange <- Some (off, len)
                lastByteEnd <- off + len
            | None -> ()
        elif line.StartsWith("#EXTINF:", StringComparison.Ordinal) then
            pendingSeg <- true
        elif line.Length > 0 && not (line.StartsWith("#", StringComparison.Ordinal)) && pendingSeg then
            segments.Add(resolveHlsUrl mediaUrl line, nextByteRange)
            nextByteRange <- None
            pendingSeg <- false

    let singleFileUrl =
        match mapSpec with
        | Some (mu, _) when segments.Count > 0 && (segments |> Seq.forall (fun (su, _) -> su = mu)) -> Some mu
        | _ -> None
    let singleShot =
        match singleFileUrl with
        | Some mu ->
            try fetchUrlBytes inputs mu token
            with _ -> None
        | None -> None
    match singleShot with
    | Some (bytes, count) when count >= 8 -> Some (bytes, count)
    | _ ->
        use ms = new IO.MemoryStream()
        let cap = int64 Platform.VideoDecode.maxDirectSourceBytes
        let appendSlice (slice: byte[]) count =
            if count > 0 && ms.Length + int64 count <= cap then
                ms.Write(slice, 0, count)
                true
            else false
        let fetchSpec (u, rangeOpt) =
            match rangeOpt with
            | Some (off, len) -> fetchRangeBytes inputs u off len token
            | None -> fetchUrlBytes inputs u token
        match mapSpec with
        | Some msSpec ->
            match fetchSpec msSpec with
            | Some (bytes, count) -> appendSlice bytes count |> ignore
            | None -> ()
        | None -> ()
        let mutable i = 0
        let mutable full = false
        while i < segments.Count && not full do
            token.ThrowIfCancellationRequested()
            match fetchSpec segments.[i] with
            | Some (bytes, count) ->
                if not (appendSlice bytes count) then full <- true
            | None -> full <- true
            i <- i + 1
        if ms.Length >= 4L then Some (ms.ToArray(), int ms.Length) else None

let private fetchDirectMediaBytes (inputs: App.EngineVmInputs.ReplayInputs option) (url: string) (token: Threading.CancellationToken) =
    match fetchUrlBytes inputs url token with
    | None -> None
    | Some (bytes, count) ->
        if count >= 4 && isM3u8Playlist url bytes count then
            let text = Text.Encoding.UTF8.GetString(bytes, 0, count)
            parseHlsMedia inputs url text token
        elif count >= 4 then
            Some (bytes, count)
        else None

type QueryResponse =
    { Payload: byte[]
      Body: ArraySegment<byte> list option }


let mutable private localWorkerEventCount = 0
let mutable private localWorkerWakeCallback : (unit -> unit) = ignore

let setLocalWorkerWakeCallback (cb: unit -> unit) =
    localWorkerWakeCallback <- if isNull (box cb) then ignore else cb

let hasPendingLocalWorkerEvents () = Volatile.Read(&localWorkerEventCount) > 0

let private pendingReceivedFds = new ThreadLocal<int[]>(fun () -> [||])
let mutable private activeFontShm : App.EngineProcessTransport.SharedFontShm.Reader option = None
let private activeFontShmGate = obj ()

let disposeActiveFontShm () =
    let reader =
        lock activeFontShmGate (fun () ->
            let r = activeFontShm
            activeFontShm <- None
            r)
    reader |> Option.iter (fun r -> (r :> IDisposable).Dispose())

let private publishSystemFontHandle (handle: int) =
    if handle > 0 && Browser.FontCache.isSystemFace handle then
        match App.EngineProcessTransport.SharedFontShm.Writer.TryDefault() with
        | Some w ->
            match Browser.FontCache.bytesOf handle with
            | Some bytes -> w.Publish(handle, bytes)
            | None -> ()
        | None -> ()

let private tryReadFontShmSlice (handle: int) (start: int) (count: int) =
    match activeFontShm with
    | Some reader -> reader.TryReadSlice(handle, start, count)
    | None -> None

let private attachFontShmFds (fds: int[]) =
    if not (isNull fds) && fds.Length > 0 then
        let attached =
            lock activeFontShmGate (fun () ->
                if activeFontShm.IsSome then false
                else
                    match App.EngineProcessTransport.SharedFontShm.Reader.TryAttachReadOnly(fds.[0]) with
                    | Some reader ->
                        activeFontShm <- Some reader
                        true
                    | None -> false)
        let startIdx = if attached then 1 else 0
        for i = startIdx to fds.Length - 1 do
            Js.Asm.LinuxIpc.closeFd fds.[i]

let setPendingReceivedFds (fds: int[]) =
    for fd in pendingReceivedFds.Value do
        Js.Asm.LinuxIpc.closeFd fd
    pendingReceivedFds.Value <- if isNull fds then [||] else fds

let takePendingReceivedFds () : int[] =
    let fds = pendingReceivedFds.Value
    pendingReceivedFds.Value <- [||]
    fds

let clearPendingReceivedFds () =
    for fd in pendingReceivedFds.Value do
        Js.Asm.LinuxIpc.closeFd fd
    pendingReceivedFds.Value <- [||]

type private LocalWorkerChannel =
    { Id: int
      Channel: App.ShmRingTransport.ShmRingChannel
      mutable Terminated: bool
      mutable CleanClosed: bool }

let private closeFds (fds: int[]) =
    if not (isNull fds) then
        for fd in fds do
            Js.Asm.LinuxIpc.closeFd fd

let private encodeStringPayload (text: string) =
    let bytes = Array.zeroCreate<byte> (4 + text.Length * 2)
    Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(bytes, 0, text.Length)
    for i = 0 to text.Length - 1 do
        let u = int text.[i]
        bytes.[4 + i * 2] <- byte (u &&& 255)
        bytes.[4 + i * 2 + 1] <- byte (u >>> 8)
    bytes

type private ILiveSession =
    abstract NotifyReady: unit -> unit
    abstract NotifyImageSettled: url: string -> unit
    abstract NotifyResourceBurstReady: bypassCoalesce: bool -> unit
    abstract NotifyVideoReady: unit -> unit
    abstract HasPendingImage: url: string -> bool
    abstract HasPendingAnyHostLoad: bool

let private cachedWebFonts = Collections.Concurrent.ConcurrentDictionary<string, int64 * int * byte[]>(StringComparer.Ordinal)
let private liveSessions = Collections.Concurrent.ConcurrentDictionary<int64, WeakReference<ILiveSession>>()
let mutable private nextLiveSessionId = 0L
let mutable private imageHooksInstalled = 0
let mutable private videoHooksInstalled = 0

let private notifyLiveSessions () =
    for kv in liveSessions do
        match kv.Value.TryGetTarget() with
        | true, session -> session.NotifyReady()
        | false, _ ->
            let mutable ignored = Unchecked.defaultof<WeakReference<ILiveSession>>
            liveSessions.TryRemove(kv.Key, &ignored) |> ignore

let private notifyLiveSessionsForHostLoad () =
    for kv in liveSessions do
        match kv.Value.TryGetTarget() with
        | true, session ->
            if session.HasPendingAnyHostLoad then
                session.NotifyResourceBurstReady(false)
        | false, _ ->
            let mutable ignored = Unchecked.defaultof<WeakReference<ILiveSession>>
            liveSessions.TryRemove(kv.Key, &ignored) |> ignore

let private notifyLiveSessionsForUrl (url: string) =
    for kv in liveSessions do
        match kv.Value.TryGetTarget() with
        | true, session ->
            if session.HasPendingImage url then
                session.NotifyImageSettled url
        | false, _ ->
            let mutable ignored = Unchecked.defaultof<WeakReference<ILiveSession>>
            liveSessions.TryRemove(kv.Key, &ignored) |> ignore

let private notifyLiveSessionsForVideo () =
    for kv in liveSessions do
        match kv.Value.TryGetTarget() with
        | true, session -> session.NotifyVideoReady()
        | false, _ ->
            let mutable ignored = Unchecked.defaultof<WeakReference<ILiveSession>>
            liveSessions.TryRemove(kv.Key, &ignored) |> ignore

let private ensureImageHooksInstalled () =
    if Interlocked.CompareExchange(&imageHooksInstalled, 1, 0) = 0 then
        let prevReady = Browser.ImageLoader.onResourceReady
        Browser.ImageLoader.onResourceReady <- (fun () ->
            try prevReady () with _ -> ()
            notifyLiveSessionsForHostLoad ())
        let prevSettled = Browser.ImageLoader.onLoadSettled
        Browser.ImageLoader.onLoadSettled <- (fun url ->
            try prevSettled url with _ -> ()
            notifyLiveSessionsForUrl url)

let private ensureVideoHooksInstalled () =
    if Interlocked.CompareExchange(&videoHooksInstalled, 1, 0) = 0 then
        Platform.VideoDecode.init notifyLiveSessionsForVideo

let hasAnyPendingLiveResourceLoads () : bool =
    let mutable anyPending = false
    for kv in liveSessions do
        match kv.Value.TryGetTarget() with
        | true, session ->
            if session.HasPendingAnyHostLoad then anyPending <- true
        | false, _ ->
            let mutable ignored = Unchecked.defaultof<WeakReference<ILiveSession>>
            liveSessions.TryRemove(kv.Key, &ignored) |> ignore
    anyPending

type Session(mediaServices: App.DocumentMediaServices.Session,
             ?inputs: App.EngineVmInputs.ReplayInputs, ?query: byte[] -> QueryResponse,
             ?onReady: unit -> unit, ?cancellationToken: Threading.CancellationToken,
             ?maxResourceFetches: int, ?maxResourceBytes: int64, ?documentUrl: string) as self =
    let images = Dictionary<int, Framebuffer>()
    let canvases = Browser.CanvasRaster.Session()
    let imageUrls = Dictionary<string, int>(StringComparer.Ordinal)
    let pendingImages = Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal)
    let settledImages = Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal)
    let scriptFetches = Collections.Concurrent.ConcurrentDictionary<string, Threading.Tasks.Task<byte[] * string>>(StringComparer.Ordinal)
    let replayScriptFetches = Collections.Concurrent.ConcurrentDictionary<string, Threading.Tasks.Task<App.EngineVmInputs.ResourceResponse>>(StringComparer.Ordinal)
    // Script completion returns a borrowed body, unlike one-shot fetch/image transfers.
    // Own the reference here even if VM initialization, execution or teardown fails.
    let mutable scriptBuffers : int list = []
    let replayImages = Dictionary<string, Result<Framebuffer, string>>(StringComparer.Ordinal)
    /// Web font downloads: a font does not hold the document up while it loads.
    let webFonts = Collections.Concurrent.ConcurrentDictionary<string, Threading.Tasks.Task<byte[]>>(StringComparer.Ordinal)
    // Keep one small, fully runnable wave; retaining more completed bodies or queuing
    // blocked tasks could deadlock when a fetched sheet imports a later sibling.
    let stylesheetSlots =
        Collections.Concurrent.ConcurrentDictionary<string, Threading.Tasks.Task<Result<ArraySegment<byte> list * string, string>>>(StringComparer.Ordinal)
    let media = Dictionary<int, MediaResource>()
    let mediaWakeGate = obj()
    let readyMedia = HashSet<int>()
    // Display-list image handles resolve in the parent, not in the VM. A frame
    // is immutable and retained by the translated commands after this map changes.
    let videoFrames = Collections.Concurrent.ConcurrentDictionary<int, Framebuffer>()
    // Live WebRTC <video srcObject> frames polled from Platform.VideoDecode.getFramebuffers()
    // keyed by DOM nodeId -> (frameHandle in videoFrames, Framebuffer ref).
    let webRtcVideoHandles = Collections.Concurrent.ConcurrentDictionary<int, int * Framebuffer>()
    let webRtcSyncGate = obj()
    let mutable webRtcFramesDirty = 0
    let mutable hasPolledMediaNode = false
    let mutable resourceWakeScheduled = 0
    let mutable disposed = false
    let resourceWakeTimer =
        new Threading.Timer(
            Threading.TimerCallback(fun _ ->
                if Interlocked.Exchange(&resourceWakeScheduled, 0) <> 0 && not disposed then
                    match onReady with
                    | Some callback -> try callback() with _ -> ()
                    | None -> ()),
            null,
            Threading.Timeout.Infinite,
            Threading.Timeout.Infinite)
    let scheduleResourceWake (bypassCoalesce: bool) =
        if not disposed then
            if bypassCoalesce then
                if Interlocked.Exchange(&resourceWakeScheduled, 0) <> 0 then
                    try resourceWakeTimer.Change(Threading.Timeout.Infinite, Threading.Timeout.Infinite) |> ignore with _ -> ()
                match onReady with
                | Some callback -> try callback() with _ -> ()
                | None -> ()
            elif Interlocked.CompareExchange(&resourceWakeScheduled, 1, 0) = 0 then
                try resourceWakeTimer.Change(16, Threading.Timeout.Infinite) |> ignore
                with _ ->
                    Interlocked.Exchange(&resourceWakeScheduled, 0) |> ignore
                    match onReady with
                    | Some callback -> try callback() with _ -> ()
                    | None -> ()
    let syncWebRtcVideoFramesChanged () : bool =
        lock webRtcSyncGate (fun () ->
            if disposed then false
            else
                let mutable changed = false
                match Platform.VideoDecode.getFramebuffers() with
                | None ->
                    if not webRtcVideoHandles.IsEmpty then
                        let keys = webRtcVideoHandles.Keys |> Seq.toArray
                        for nodeId in keys do
                            match webRtcVideoHandles.TryRemove nodeId with
                            | true, (oldHandle, _) ->
                                videoFrames.TryRemove oldHandle |> ignore
                                changed <- true
                            | _ -> ()
                | Some live ->
                    if not webRtcVideoHandles.IsEmpty then
                        let keys = webRtcVideoHandles.Keys |> Seq.toArray
                        for nodeId in keys do
                            if not (live.ContainsKey nodeId) then
                                match webRtcVideoHandles.TryRemove nodeId with
                                | true, (oldHandle, _) ->
                                    videoFrames.TryRemove oldHandle |> ignore
                                    changed <- true
                                | _ -> ()
                    for KeyValue(nodeId, fb) in live do
                        if nodeId > 0 then
                            let mutable unchanged = false
                            let mutable oldHandle = 0
                            match webRtcVideoHandles.TryGetValue nodeId with
                            | true, (h, prevFb) ->
                                if obj.ReferenceEquals(prevFb, fb) then unchanged <- true
                                else oldHandle <- h
                            | _ -> ()
                            if not unchanged then
                                let handle = allocateImageHandle()
                                videoFrames.[handle] <- fb
                                webRtcVideoHandles.[nodeId] <- (handle, fb)
                                changed <- true
                                if oldHandle <> 0 then
                                    videoFrames.TryRemove oldHandle |> ignore
                changed)
    let syncWebRtcVideoFrames () = syncWebRtcVideoFramesChanged () |> ignore
    let cancellationToken = defaultArg cancellationToken Threading.CancellationToken.None
    let maxResourceFetches = defaultArg maxResourceFetches Int32.MaxValue
    let maxResourceBytes = defaultArg maxResourceBytes Int64.MaxValue
    let workers = lazy (new App.DedicatedWorker.Session(defaultArg documentUrl "", inputs, defaultArg onReady ignore, cancellationToken))
    let localWorkersGate = obj()
    let localWorkers = Dictionary<int, LocalWorkerChannel>()
    let localWorkerEvents = Queue<int * byte * byte[] * int[]>()
    let mutable localWorkerBytes = 0
    let liveSessionId =
        if inputs.IsNone then
            ensureImageHooksInstalled ()
            ensureVideoHooksInstalled ()
            let id = Interlocked.Increment(&nextLiveSessionId)
            liveSessions.[id] <- WeakReference<ILiveSession>(self :> ILiveSession)
            id
        else 0L
    let enqueueLocalWorkerEvent id kind (body: byte[]) (fds: int[]) =
        let wake =
            lock localWorkersGate (fun () ->
                // Preserve FIFO and the worker's delivery credits when the
                // document is busy. Only the dedicated ring reader waits.
                let limit = 8 * 1024 * 1024
                while not disposed && localWorkers.ContainsKey id && body.Length <= limit &&
                      (localWorkerEvents.Count >= 256 || body.Length > limit - localWorkerBytes) do
                    Monitor.Wait localWorkersGate |> ignore
                if disposed || not (localWorkers.ContainsKey id) || body.Length > limit then
                    closeFds fds
                    false
                else
                    localWorkerEvents.Enqueue(id, kind, body, fds)
                    localWorkerBytes <- localWorkerBytes + body.Length
                    Interlocked.Increment(&localWorkerEventCount) |> ignore
                    true)
        if wake then
            try localWorkerWakeCallback () with _ -> ()
    member _.HasWorkerEvents = workers.IsValueCreated && workers.Value.HasEvents
    member _.WorkerQuery(reader, writer) = workers.Value.Query(reader, writer)
    member _.AttachLocalWorker(id: int, ringMemfd: int, docSockFd: int) =
        let ch =
            try App.ShmRingTransport.ShmRingChannel.Attach(ringMemfd, docSockFd, false)
            with _ ->
                Js.Asm.LinuxIpc.closeFd ringMemfd
                Js.Asm.LinuxIpc.closeFd docSockFd
                reraise()
        let entry = { Id = id; Channel = ch; Terminated = false; CleanClosed = false }
        let added =
            lock localWorkersGate (fun () ->
                if disposed then false
                else
                    localWorkers.[id] <- entry
                    true)
        if not added then
            ch.Close()
        else
            let readerThread = Thread(ThreadStart(fun () ->
                let mutable running = true
                while running && not disposed && not entry.Terminated do
                    try
                        match ch.Read(250) with
                        | Some struct (kind, body, fds) ->
                            if kind = 3uy then entry.CleanClosed <- true
                            enqueueLocalWorkerEvent id kind body fds
                            if kind = 3uy then running <- false
                        | None ->
                            if ch.IsClosed || ch.IsPeerSocketClosed() then
                                if not entry.CleanClosed && not entry.Terminated then
                                    enqueueLocalWorkerEvent id 2uy (encodeStringPayload "Worker execution failed or exceeded its limit") [||]
                                    enqueueLocalWorkerEvent id 3uy [||] [||]
                                running <- false
                    with _ ->
                        if not entry.CleanClosed && not entry.Terminated then
                            enqueueLocalWorkerEvent id 2uy (encodeStringPayload "Worker execution failed or exceeded its limit") [||]
                            enqueueLocalWorkerEvent id 3uy [||] [||]
                        running <- false), IsBackground = true, Name = "doc-worker-shm-reader")
            readerThread.Start()
    member _.LocalWorkerPostMessage(bytes: byte[]) : QueryResponse =
        let outFds = App.DedicatedWorker.SharedFdStaging.takeOutgoingFds ()
        try
            if bytes.Length < 6 then
                let err = encodeStringPayload "Invalid worker postMessage query"
                let p = Array.zeroCreate<byte> (1 + err.Length)
                p.[0] <- 2uy
                Buffer.BlockCopy(err, 0, p, 1, err.Length)
                { Payload = p; Body = None }
            else
                let id = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(bytes, 2)
                let chOpt =
                    lock localWorkersGate (fun () ->
                        match localWorkers.TryGetValue id with
                        | true, entry when not entry.Terminated -> Some entry.Channel
                        | _ -> None)
                match chOpt with
                | Some ch when not ch.IsClosed ->
                    let payload = ReadOnlySpan<byte>(bytes, 6, bytes.Length - 6)
                    if payload.Length = 0 || not (ch.Write(1uy, payload, outFds, 5000)) then
                        if not ch.IsClosed then
                            let err = encodeStringPayload "Worker message queue limit exceeded"
                            let p = Array.zeroCreate<byte> (1 + err.Length)
                            p.[0] <- 2uy
                            Buffer.BlockCopy(err, 0, p, 1, err.Length)
                            { Payload = p; Body = None }
                        else { Payload = [| 9uy |]; Body = None }
                    else { Payload = [| 9uy |]; Body = None }
                | _ -> { Payload = [| 9uy |]; Body = None }
        finally closeFds outFds
    member _.TerminateLocalWorker(id: int) =
        let entryOpt =
            lock localWorkersGate (fun () ->
                match localWorkers.TryGetValue id with
                | true, entry ->
                    entry.Terminated <- true
                    localWorkers.Remove id |> ignore
                    Monitor.PulseAll localWorkersGate
                    for _ = 1 to localWorkerEvents.Count do
                        let srcId, kind, body, fds = localWorkerEvents.Dequeue()
                        if srcId = id then
                            localWorkerBytes <- localWorkerBytes - body.Length
                            Interlocked.Decrement(&localWorkerEventCount) |> ignore
                            closeFds fds
                        else
                            localWorkerEvents.Enqueue(srcId, kind, body, fds)
                    Some entry
                | false, _ -> None)
        entryOpt |> Option.iter (fun e -> e.Channel.Close())
    member _.LocalWorkerTakeEvent() : QueryResponse =
        let evt =
            lock localWorkersGate (fun () ->
                if localWorkerEvents.Count = 0 then None
                else
                    let id, kind, body, fds = localWorkerEvents.Dequeue()
                    localWorkerBytes <- localWorkerBytes - body.Length
                    Monitor.PulseAll localWorkersGate
                    Interlocked.Decrement(&localWorkerEventCount) |> ignore
                    if kind = 3uy then
                        match localWorkers.TryGetValue id with
                        | true, entry ->
                            entry.Terminated <- true
                            localWorkers.Remove id |> ignore
                            entry.Channel.Close()
                        | _ -> ()
                    Some (id, kind, body, fds))
        match evt with
        | None -> { Payload = [| 9uy; 0uy |]; Body = None }
        | Some (id, kind, body, fds) ->
            App.DedicatedWorker.SharedFdStaging.setIncomingFds fds
            let payload = Array.zeroCreate<byte> (6 + body.Length)
            payload.[0] <- 9uy
            payload.[1] <- kind
            Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(payload, 2, id)
            if body.Length > 0 then Buffer.BlockCopy(body, 0, payload, 6, body.Length)
            { Payload = payload; Body = None }
    member _.ValidateResourceBytes(length: int64) =
        if length > maxResourceBytes then failwith "Native resource exceeds 16 MiB"
    member _.HasReadyScriptFetches =
        (scriptFetches.Values |> Seq.exists (fun fetch -> fetch.IsCompleted))
        || (replayScriptFetches.Values |> Seq.exists (fun fetch -> fetch.IsCompleted))
    member _.HasReadyWebFonts = webFonts.Values |> Seq.exists (fun fetch -> fetch.IsCompleted)
    member _.HasPendingHostLoads =
        not disposed
        && (not pendingImages.IsEmpty || not webFonts.IsEmpty || not scriptFetches.IsEmpty || not replayScriptFetches.IsEmpty)
    member _.HasPendingImage(url: string) =
        not disposed && pendingImages.ContainsKey url
    member private _.HasUnsettledPendingLoads() =
        let mutable anyPending = false
        for kv in webFonts do
            if not kv.Value.IsCompleted then anyPending <- true
        if not anyPending then
            for kv in pendingImages do
                if not (settledImages.ContainsKey kv.Key) then anyPending <- true
        anyPending
    member _.PendingImages = pendingImages
    member internal _.AddPendingImage(url: string) =
        let mutable ignored = 0uy
        settledImages.TryRemove(url, &ignored) |> ignore
        pendingImages.TryAdd(url, 0uy) |> ignore
    member internal _.RemovePendingImage(url: string) =
        let mutable ignored = 0uy
        pendingImages.TryRemove(url, &ignored) |> ignore
        settledImages.TryRemove(url, &ignored) |> ignore
    member _.NotifyReady() =
        if not disposed then
            match onReady with
            | Some callback -> try callback() with _ -> ()
            | None -> ()
    member internal this.NotifyWebFontCompleted() =
        if not disposed then
            scheduleResourceWake (not (this.HasUnsettledPendingLoads()))
    member internal this.NotifyImageSettled(url: string) =
        if not disposed && pendingImages.ContainsKey url then
            settledImages.TryAdd(url, 0uy) |> ignore
            scheduleResourceWake (not (this.HasUnsettledPendingLoads()))
    member internal this.NotifyResourceBurstReady(bypassCoalesce: bool) =
        if not disposed then
            scheduleResourceWake (bypassCoalesce || not (this.HasUnsettledPendingLoads()))
    member internal this.NotifyVideoReady() =
        if not disposed then
            Interlocked.Exchange(&webRtcFramesDirty, 1) |> ignore
            this.NotifyReady()
    member _.Images = images
    member _.ImageUrls = imageUrls
    member _.ScriptFetches = scriptFetches
    member _.WebFonts = webFonts
    member _.Inputs = inputs
    member _.Query = query
    member _.CancellationToken = cancellationToken
    member _.MaxResourceFetches = maxResourceFetches
    member _.ReplayScriptFetches = replayScriptFetches
    member internal _.OwnScriptBuffer(chain) = scriptBuffers <- chain :: scriptBuffers
    member _.PrefetchStylesheets(urls: string list) =
        if urls.Length < 2 || urls.Length > min 8 maxResourceFetches then
            failwith "Invalid stylesheet prefetch count"
        let distinct = HashSet<string>(StringComparer.Ordinal)
        for url in urls do
            if not (distinct.Add url) then failwith "Duplicate stylesheet prefetch URL"
        let newCount = urls |> List.sumBy (fun url -> if stylesheetSlots.ContainsKey url then 0 else 1)
        if stylesheetSlots.Count + newCount > min 8 maxResourceFetches then
            failwith "Native stylesheet resource registration limit exceeded"
        for url in urls do
            stylesheetSlots.GetOrAdd(url, Func<_, _>(fun url ->
                Threading.Tasks.Task.Run<Result<ArraySegment<byte> list * string, string>>(fun () ->
                    try
                        let segments, effectiveUrl =
                            match inputs with
                            | Some replay ->
                                let result = replay.ReadResource url
                                [ ArraySegment<byte>(result.Bytes) ], result.EffectiveUrl
                            | None ->
                                let segments, _, effectiveUrl =
                                    Browser.NetworkService.fetchByteSegmentsWithEffectiveUrl url cancellationToken
                                segments, effectiveUrl
                        let length = segments |> List.sumBy (fun segment -> int64 segment.Count)
                        if length > maxResourceBytes then Error "Native resource exceeds 16 MiB"
                        else Ok (segments, effectiveUrl)
                    with ex -> Error ex.Message))) |> ignore
    member _.TakePrefetchedStylesheet(url: string) =
        let mutable pending = Unchecked.defaultof<Threading.Tasks.Task<Result<ArraySegment<byte> list * string, string>>>
        if stylesheetSlots.TryRemove(url, &pending) then Some (pending.GetAwaiter().GetResult())
        else None
    member _.ReplayImages = replayImages
    member private _.GetMedia(id: int) =
        match media.TryGetValue id with
        | true, resource -> resource
        | _ -> failwithf "VM media resource %d does not belong to this document" id
    member internal _.CreateMedia() =
        let id = Threading.Interlocked.Increment(&nextMediaId)
        if id <= 0 then failwith "VM media resource space exhausted"
        media.[id] <-
            { DecoderSession = 0; Notifications = None; Download = None; IsMse = false; WantsPlay = false
              Loop = false; Playing = false; NetworkState = 0; FrameHandle = 0
              FrameSerial = ValueNone; LastTimeUpdate = -1.0; Events = Queue() }
        id
    member private _.ClearMediaFrame(resource: MediaResource) =
        if resource.FrameHandle <> 0 then
            videoFrames.TryRemove resource.FrameHandle |> ignore
            resource.FrameHandle <- 0
            resource.FrameSerial <- ValueNone
    member private this.ResetMedia(resource: MediaResource) =
        resource.Notifications |> Option.iter (fun notifications -> notifications.Silence())
        match resource.Download with
        | Some (cancellation, pending) ->
            let canceled = cancellation.CancelAsync()
            let finished = Threading.Tasks.Task.WhenAll(canceled, pending :> Threading.Tasks.Task)
            finished.ContinueWith(Action<Threading.Tasks.Task>(fun _ -> cancellation.Dispose()),
                                  Threading.Tasks.TaskScheduler.Default) |> ignore
        | None -> ()
        if resource.DecoderSession <> 0 then
            if resource.IsMse then mediaServices.ReleaseDecoder resource.DecoderSession
            else Platform.VideoDecode.closeSession resource.DecoderSession
        this.ClearMediaFrame resource
        resource.Notifications <- None
        resource.Download <- None
        resource.DecoderSession <- 0
        resource.IsMse <- false
        resource.Events.Clear()
        resource.WantsPlay <- false
        resource.Playing <- false
        resource.NetworkState <- 0
        resource.LastTimeUpdate <- -1.0
    member internal this.LoadMedia(id: int, url: string, loop: bool) =
        let resource = this.GetMedia id
        this.ResetMedia resource
        resource.Loop <- loop
        if not (url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) then
            resource.NetworkState <- 2
            enqueue resource "loadstart" 0 0 ""
            if Platform.VideoDecode.decoderAvailable && isDirectMediaCandidate url then
                let notifications = MediaNotifications(id, mediaWakeGate, readyMedia, this.NotifyReady)
                let cancellation = Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                let token = cancellation.Token
                let pending =
                    Threading.Tasks.Task.Run<(byte[] * int) option>(fun () ->
                        try
                            fetchDirectMediaBytes inputs url token
                        with _ -> None)
                resource.Notifications <- Some notifications
                resource.Download <- Some (cancellation, pending)
                pending.ContinueWith(
                    Action<Threading.Tasks.Task<_>>(fun _ -> notifications.Signal()),
                    Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously) |> ignore
            else
                resource.NetworkState <- 3
                enqueue resource "error" 0 4 unsupportedMedia
    member internal this.AttachMedia(id: int, mseId: int) =
        let resource = this.GetMedia id
        this.ResetMedia resource
        let notifications = MediaNotifications(id, mediaWakeGate, readyMedia, this.NotifyReady)
        resource.Notifications <- Some notifications
        resource.IsMse <- true
        resource.NetworkState <- 2
        resource.DecoderSession <- mediaServices.Attach(mseId, id, notifications.Signal)
        if resource.DecoderSession <> 0 then
            if resource.Loop then Platform.VideoDecode.setLoop resource.DecoderSession true
            if resource.WantsPlay then Platform.VideoDecode.play resource.DecoderSession
    member internal this.UnloadMedia(id: int) =
        this.ResetMedia(this.GetMedia id)
    member internal this.PollMedia(id: int, nodeId: int) =
        let resource = this.GetMedia id
        let mutable width = 0
        let mutable height = 0
        let mutable frameWidth = 0
        let mutable frameHeight = 0
        let mutable currentTime = 0.0
        let mutable duration = 0.0
        let reportError message =
            resource.Notifications |> Option.iter (fun notifications -> notifications.Silence())
            this.ClearMediaFrame resource
            resource.NetworkState <- 3
            resource.WantsPlay <- false
            resource.Playing <- false
            enqueue resource "error" 0 4 message
        match resource.Notifications with
        | Some notifications ->
            notifications.Acknowledge()
            match resource.Download with
            | Some (cancellation, pending) when pending.IsCompleted ->
                resource.Download <- None
                cancellation.Dispose()
                match pending.Result with
                | Some (bytes, count) when not cancellationToken.IsCancellationRequested ->
                    let decoder = Platform.VideoDecode.allocateSessionId()
                    Platform.VideoDecode.openVideoDirect decoder id bytes count notifications.Signal
                    resource.DecoderSession <- decoder
                    Platform.VideoDecode.setLoop decoder resource.Loop
                    if resource.WantsPlay then Platform.VideoDecode.play decoder
                | _ -> reportError unsupportedMedia
            | _ -> ()
            let decoder = resource.DecoderSession
            if decoder <> 0 then
                match Platform.VideoDecode.getSessionState decoder with
                | Some (Platform.VideoDecode.ErrorState, _) ->
                    Platform.VideoDecode.closeSession decoder
                    resource.DecoderSession <- 0
                    reportError unsupportedMedia
                | Some (state, _) ->
                    match Platform.VideoDecode.tryGetFrame decoder with
                    | Some (serial, frame) ->
                        let first = resource.FrameHandle = 0
                        if resource.FrameSerial <> ValueSome serial then
                            // Paint caches key on the handle, not the decoder's mutable state.
                            // Already decoded display lists retain their own framebuffer reference.
                            let handle = allocateImageHandle()
                            videoFrames.[handle] <- frame
                            if not first then videoFrames.TryRemove resource.FrameHandle |> ignore
                            resource.FrameHandle <- handle
                            resource.FrameSerial <- ValueSome serial
                        width <- Platform.VideoDecode.getVideoWidth decoder
                        height <- Platform.VideoDecode.getVideoHeight decoder
                        frameWidth <- frame.W
                        frameHeight <- frame.H
                        let ready = 4
                        currentTime <- Platform.VideoDecode.getCurrentTime decoder
                        duration <- Platform.VideoDecode.getDuration decoder
                        resource.NetworkState <- 1
                        if first then
                            enqueue resource "loadedmetadata" 1 0 ""
                            enqueue resource "durationchange" 1 0 ""
                            enqueue resource "loadeddata" ready 0 ""
                            enqueue resource "canplay" ready 0 ""
                            enqueue resource "canplaythrough" ready 0 ""
                        match state with
                        | Platform.VideoDecode.Playing ->
                            if not resource.Playing then
                                resource.Playing <- true
                                resource.LastTimeUpdate <- currentTime
                                enqueue resource "playing" ready 0 ""
                            elif abs (currentTime - resource.LastTimeUpdate) >= 0.25 then
                                resource.LastTimeUpdate <- currentTime
                                enqueue resource "timeupdate" ready 0 ""
                        | Platform.VideoDecode.Paused when resource.Playing ->
                            resource.Playing <- false
                            enqueue resource "pause" ready 0 ""
                        | Platform.VideoDecode.Ended when resource.WantsPlay ->
                            resource.WantsPlay <- false
                            resource.Playing <- false
                            enqueue resource "ended" ready 0 ""
                            notifications.Silence()
                        | _ -> ()
                    | None -> ()
                | None -> ()
            resource.NetworkState, width, height, currentTime, duration, not resource.WantsPlay, resource.FrameHandle, frameWidth, frameHeight
        | None ->
            if nodeId > 0 then
                hasPolledMediaNode <- true
                Interlocked.Exchange(&webRtcFramesDirty, 0) |> ignore
                syncWebRtcVideoFrames ()
                match webRtcVideoHandles.TryGetValue nodeId with
                | true, (handle, fb) ->
                    2, fb.W, fb.H, 0.0, Double.PositiveInfinity, false, handle, fb.W, fb.H
                | _ ->
                    resource.NetworkState, width, height, currentTime, duration, not resource.WantsPlay, resource.FrameHandle, frameWidth, frameHeight
            else
                resource.NetworkState, width, height, currentTime, duration, not resource.WantsPlay, resource.FrameHandle, frameWidth, frameHeight
    member internal this.PlayMedia(id: int) =
        let resource = this.GetMedia id
        resource.WantsPlay <- true
        resource.Notifications |> Option.iter (fun notifications -> notifications.Resume())
        if resource.DecoderSession <> 0 then Platform.VideoDecode.play resource.DecoderSession
    member internal this.PauseMedia(id: int) =
        let resource = this.GetMedia id
        resource.WantsPlay <- false
        if resource.DecoderSession <> 0 then Platform.VideoDecode.pause resource.DecoderSession
    member internal this.SetMediaLoop(id: int, loop: bool) =
        let resource = this.GetMedia id
        resource.Loop <- loop
        if resource.DecoderSession <> 0 then
            Platform.VideoDecode.setLoop resource.DecoderSession loop
    member internal this.PollMediaEvent(id: int) =
        let resource = this.GetMedia id
        if not resource.IsMse && resource.Notifications.IsNone && resource.DecoderSession <> 0 && resource.NetworkState <> 3 then
            match Platform.VideoDecode.getSessionState resource.DecoderSession with
            | Some (Platform.VideoDecode.ErrorState, _) ->
                resource.NetworkState <- 3
                enqueue resource "error" 0 4 unsupportedMedia
            | _ -> ()
        if resource.Events.Count = 0 then None else Some (resource.Events.Dequeue())
    member _.HasReadyMedia = lock mediaWakeGate (fun () -> readyMedia.Count > 0)
    member _.SyncWebRtcVideoFrames() = syncWebRtcVideoFrames ()
    member _.TryGetWebRtcVideoFrame(nodeId: int) : (int * Framebuffer) option =
        syncWebRtcVideoFrames ()
        match webRtcVideoHandles.TryGetValue nodeId with
        | true, entry -> Some entry
        | _ -> None
    member _.GetWebRtcVideoFrames() : (int * int * Framebuffer)[] =
        syncWebRtcVideoFrames ()
        [| for KeyValue(nodeId, (handle, fb)) in webRtcVideoHandles -> (nodeId, handle, fb) |]
    member _.HasDirtyWebRtcFrames =
        if disposed then false
        elif Volatile.Read(&webRtcFramesDirty) <> 0 then true
        elif hasPolledMediaNode && Platform.VideoDecode.hasDecodedFrame () && syncWebRtcVideoFramesChanged () then
            Interlocked.Exchange(&webRtcFramesDirty, 1) |> ignore
            true
        else false
    member _.HasVideoFrame =
        if not disposed && Platform.VideoDecode.hasDecodedFrame () then
            syncWebRtcVideoFrames ()
        not videoFrames.IsEmpty
    member internal _.SetSharedCanvas(basePtr: nativeint, capacity: int) = canvases.SetSharedMemory(basePtr, capacity)
    member internal _.RasterCanvases operations = canvases.Apply operations
    member internal _.ReadCanvasPixels(id: int, w: int, h: int, sx: int, sy: int, sw: int, sh: int) =
        canvases.ReadPixels(id, w, h, sx, sy, sw, sh)
    member internal _.EncodeCanvasDataUrl(id: int, w: int, h: int, _mimeType: string) : string =
        if w <= 0 || h <= 0 || w > 16384 || h > 16384 || int64 w * int64 h > 16777216L then "data:,"
        else
            let png = Browser.CanvasRaster.encodePng w h (canvases.TryFramebuffer id)
            "data:image/png;base64," + Convert.ToBase64String(png)
    member _.ResolveImage(handle: int) : obj =
        if handle < 0 then box (canvases.Resolve(-handle))
        else
            match images.TryGetValue handle with
            | true, framebuffer -> box framebuffer
            | _ ->
                match videoFrames.TryGetValue handle with
                | true, framebuffer -> box framebuffer
                | _ -> failwithf "VM image handle %d does not belong to this document" handle
    interface ILiveSession with
        member this.NotifyReady() = this.NotifyReady()
        member this.NotifyImageSettled(url) = this.NotifyImageSettled(url)
        member this.NotifyResourceBurstReady(bypassCoalesce) = this.NotifyResourceBurstReady(bypassCoalesce)
        member this.NotifyVideoReady() = this.NotifyVideoReady()
        member this.HasPendingImage(url) = this.HasPendingImage(url)
        member this.HasPendingAnyHostLoad = this.HasPendingHostLoads
    interface IDisposable with
        member this.Dispose() =
            disposed <- true
            Interlocked.Exchange(&resourceWakeScheduled, 0) |> ignore
            try resourceWakeTimer.Dispose() with _ -> ()
            if liveSessionId <> 0L then
                let mutable ignored = Unchecked.defaultof<WeakReference<ILiveSession>>
                liveSessions.TryRemove(liveSessionId, &ignored) |> ignore
            pendingImages.Clear()
            settledImages.Clear()
            let toClose =
                lock localWorkersGate (fun () ->
                    let entries = localWorkers.Values |> Seq.toArray
                    for e in entries do e.Terminated <- true
                    localWorkers.Clear()
                    Monitor.PulseAll localWorkersGate
                    while localWorkerEvents.Count > 0 do
                        let _, _, body, fds = localWorkerEvents.Dequeue()
                        localWorkerBytes <- localWorkerBytes - body.Length
                        Interlocked.Decrement(&localWorkerEventCount) |> ignore
                        closeFds fds
                    entries)
            for e in toClose do e.Channel.Close()
            if workers.IsValueCreated then (workers.Value :> IDisposable).Dispose()
            inputs |> Option.iter (fun controller -> controller.CancelPending())
            imageUrls.Clear()
            scriptFetches.Clear()
            replayScriptFetches.Clear()
            webFonts.Clear()
            for chain in scriptBuffers do Buffers.releaseImmutableBufferChain chain |> ignore
            scriptBuffers <- []
            stylesheetSlots.Clear()
            replayImages.Clear()
            for resource in media.Values do this.ResetMedia resource
            media.Clear()
            lock webRtcSyncGate (fun () ->
                webRtcVideoHandles.Clear()
                videoFrames.Clear())
            images.Clear()
            canvases.Clear()

let mutable private current: Session option = None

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

let private layoutTracePath = Environment.GetEnvironmentVariable "BROWSER_VM_LAYOUT_TRACE"
let private scrollbarProfilePath = Environment.GetEnvironmentVariable "BROWSER_VM_SCROLLBAR_PROFILE"

[<Sealed>]
type private PooledQuerySink(initialCapacity: int) =
    let pool = ArrayPool<byte>.Shared
    let mutable buffer = pool.Rent(max 256 initialCapacity)
    let mutable length = 0

    let ensure (extra: int) =
        let needed = length + extra
        if needed > buffer.Length then
            let nextCap = max needed (buffer.Length * 2)
            let next = pool.Rent(nextCap)
            if length > 0 then Buffer.BlockCopy(buffer, 0, next, 0, length)
            pool.Return(buffer)
            buffer <- next

    member _.Write(src: byte[], count: int) =
        if count > 0 then
            ensure count
            Buffer.BlockCopy(src, 0, buffer, length, count)
            length <- length + count

    member _.Reset() = length <- 0

    member _.ToArrayAndReturn() : byte[] =
        let out =
            if length = 0 then Array.empty<byte>
            else
                let arr = GC.AllocateUninitializedArray<byte>(length)
                Buffer.BlockCopy(buffer, 0, arr, 0, length)
                arr
        let rented = buffer
        buffer <- Array.empty<byte>
        length <- 0
        if rented.Length > 0 then pool.Return(rented)
        out

    interface IDisposable with
        member _.Dispose() =
            let rented = buffer
            buffer <- Array.empty<byte>
            length <- 0
            if rented.Length > 0 then pool.Return(rented)

/// Zero-copy-input streaming decompression using `Rbt.Stdlib.Compression.*Decoder`.
/// Reads directly from a borrowed `ReadOnlySpan<byte>` and streams output into
/// 64 KiB SOH uninitialized chunks (no byte-by-byte loop, no input copy, no doubling copy).
let private decompressSpan (format: string) (input: ReadOnlySpan<byte>) (maxOutputBytes: int) : ArraySegment<byte> list =
    let normalized = format.Trim().ToLowerInvariant()
    let mutable gzipDec : Rbt.Stdlib.Compression.GzipDecoder = Unchecked.defaultof<_>
    let mutable zlibDec : Rbt.Stdlib.Compression.ZlibDecoder = Unchecked.defaultof<_>
    let mutable deflateDec : Rbt.Stdlib.Compression.DeflateDecoder = Unchecked.defaultof<_>
    let mutable brotliDec : Rbt.Stdlib.Compression.BrotliDecoder = Unchecked.defaultof<_>
    let kind =
        match normalized with
        | "gzip" ->
            gzipDec <- Rbt.Stdlib.Compression.GzipDecoder(maxOutputBytes)
            0
        | "deflate" ->
            zlibDec <- Rbt.Stdlib.Compression.ZlibDecoder(maxOutputBytes)
            1
        | "deflate-raw" ->
            deflateDec <- Rbt.Stdlib.Compression.DeflateDecoder(maxOutputBytes)
            2
        | "br" | "brotli" ->
            brotliDec <- Rbt.Stdlib.Compression.BrotliDecoder(maxOutputBytes)
            3
        | other -> failwithf "Unsupported decompression format: %s" other
    let lastError () =
        match kind with
        | 0 -> gzipDec.LastError
        | 1 -> zlibDec.LastError
        | 2 -> deflateDec.LastError
        | _ -> brotliDec.LastError
    let maxChunk = 65536
    let segments = ResizeArray<ArraySegment<byte>>()
    let initCap =
        let estimate = max 1024 (min maxChunk (if input.Length > maxChunk / 4 then maxChunk else input.Length * 4))
        min maxOutputBytes (min maxChunk estimate)
    let mutable chunk = if initCap > 0 then GC.AllocateUninitializedArray<byte>(initCap) else Array.empty<byte>
    let mutable chunkPos = 0
    let mutable inPos = 0
    let mutable totalOut = 0
    let mutable finished = false
    let flushChunk () =
        if chunkPos > 0 then
            segments.Add(ArraySegment<byte>(chunk, 0, chunkPos))
            chunkPos <- 0
            let rem = maxOutputBytes - totalOut
            chunk <- if rem > 0 then GC.AllocateUninitializedArray<byte>(min maxChunk rem) else Array.empty<byte>
    while not finished do
        let outRemaining = min (chunk.Length - chunkPos) (maxOutputBytes - totalOut)
        let inSlice = input.Slice(inPos)
        let outSlice = if outRemaining > 0 then chunk.AsSpan(chunkPos, outRemaining) else Span<byte>.Empty
        let struct (status, consumed, produced) =
            match kind with
            | 0 -> gzipDec.Decompress(inSlice, outSlice)
            | 1 -> zlibDec.Decompress(inSlice, outSlice)
            | 2 -> deflateDec.Decompress(inSlice, outSlice)
            | _ -> brotliDec.Decompress(inSlice, outSlice)
        inPos <- inPos + consumed
        chunkPos <- chunkPos + produced
        totalOut <- totalOut + produced
        match status with
        | Rbt.Stdlib.Compression.DecodeStatus.Done ->
            if kind = 0 && inPos < input.Length then
                gzipDec.Reset()
            else
                if chunkPos > 0 then segments.Add(ArraySegment<byte>(chunk, 0, chunkPos))
                finished <- true
        | Rbt.Stdlib.Compression.DecodeStatus.DestinationTooSmall ->
            if totalOut >= maxOutputBytes then
                failwith "decompress: output exceeds maxOutputBytes"
            elif chunkPos > 0 then
                flushChunk ()
            else
                let err = lastError ()
                failwith (if String.IsNullOrEmpty err then "decompress: output buffer too small" else err)
        | Rbt.Stdlib.Compression.DecodeStatus.NeedMoreData ->
            if consumed = 0 && produced = 0 then
                let err = lastError ()
                failwith (if String.IsNullOrEmpty err then "decompress: truncated input" else err)
        | Rbt.Stdlib.Compression.DecodeStatus.InvalidData ->
            let err = lastError ()
            failwith (if String.IsNullOrEmpty err then "decompress: invalid data" else err)
    Seq.toList segments

/// Native service execution over a borrowed `ArraySegment<byte>` request slice.
/// Returns bytes, never process-local chain IDs. Only the JIT adapter below materializes child-local chains.
let executeQuerySlice (owner: Session) (request: ArraySegment<byte>) : QueryResponse =
    let bytes = if isNull request.Array then Array.empty<byte> else request.Array
    let baseOffset = if isNull request.Array then 0 else request.Offset
    let endOffset = baseOffset + request.Count
    let mutable offset = baseOffset
    let reader : Wire.Reader =
        { Byte = fun () ->
            if offset >= endOffset then failwith "Truncated VM query"
            let value = int bytes.[offset]
            offset <- offset + 1
            value
          Remaining = fun () -> endOffset - offset
          ReadBytes = fun count ->
            if count < 0 || count > endOffset - offset then failwith "Truncated VM query"
            if count = 0 then Array.empty<byte>
            else
                let slice = GC.AllocateUninitializedArray<byte>(count)
                Buffer.BlockCopy(bytes, offset, slice, 0, count)
                offset <- offset + count
                slice
          ReadString = fun count ->
            if count < 0 || count * 2 > endOffset - offset then failwith "Truncated VM query"
            let s = Wire.readUtf16FromBytes bytes offset count
            offset <- offset + count * 2
            s }
    use response = new PooledQuerySink(1024)
    let sink buffer count = response.Write(buffer, count)
    let mutable writer = Wire.createWriter 1024 System.Int32.MaxValue sink
    let mutable body: ArraySegment<byte> list option = None
    let text value = writer.Byte 1; Wire.writeString writer value
    let failure value = writer.Byte 2; Wire.writeString writer value
    let number value = writer.Byte 3; Wire.writeFloat writer value
    let success () = writer.Byte 9
    try
        match reader.Byte() with
        | 201 ->
            let trace = if String.IsNullOrEmpty layoutTracePath then 0 else 1
            let flags = if String.IsNullOrEmpty scrollbarProfilePath then trace else trace ||| 2
            let flags = if trace <> 0 && Environment.GetEnvironmentVariable "BROWSER_VM_SELECTOR_PROFILE" = "1" then flags ||| 4 else flags
            let flags = if Environment.GetEnvironmentVariable "BROWSER_OVERLAY_SCROLLBARS" = "1" then flags ||| 8 else flags
            writer.Byte flags
        | 203 ->
            if not (String.IsNullOrEmpty scrollbarProfilePath) then
                let data =
                    if baseOffset = 0 && endOffset = bytes.Length then bytes
                    else request.ToArray()
                System.IO.File.WriteAllBytes(scrollbarProfilePath, data)
            success ()
        | 202 ->
            if not (String.IsNullOrEmpty layoutTracePath) then
                let msg = Wire.readString reader
                let at = System.Diagnostics.Stopwatch.GetTimestamp()
                let line =
                    if msg.StartsWith("turn:", StringComparison.Ordinal) then
                        let m = Js.Compile.BaselineV4.readBaselineV4LazyCompileMetrics()
                        sprintf "%d %s lazyCount=%d lazyTicks=%d nativeMs=%.3f\n" at msg m.Count m.Ticks (App.EngineAttribution.Child.nativeMsSoFar ())
                    else sprintf "%d %s\n" at msg
                System.IO.File.AppendAllText(layoutTracePath, line)
            success ()
        | 23 ->
            // A form submission: the document's window commands carry it to the navigation.
            let httpMethod = Wire.readString reader
            let url = Wire.readString reader
            let contentType = Wire.readString reader
            let body = Wire.readString reader
            App.BrowserDomBridge.enqueueVmFormSubmission httpMethod url contentType body
            success ()
        | 1 ->
            let baseUrl, reference = Wire.readString reader, Wire.readString reader
            text (Browser.UrlService.resolve baseUrl reference)
        | 2 ->
            let url = Wire.readString reader
            let segments, effectiveUrl =
                match owner.TakePrefetchedStylesheet url with
                | Some (Ok fetched) -> fetched
                | Some (Error error) -> failwith error
                | None ->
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
        | 22 ->
            let count = Wire.readInt reader
            if count < 2 || count > min 8 owner.MaxResourceFetches || count > reader.Remaining() / 4 then
                failwith "Invalid stylesheet prefetch count"
            let urls = [ for _ in 1 .. count -> Wire.readString reader ]
            if offset <> endOffset then failwith "Trailing VM query bytes"
            owner.PrefetchStylesheets urls
            success ()
        | 19 ->
            let count = Wire.readInt reader
            if count < 1 || count > Wire.maxFontMatchBatch || count > reader.Remaining() / 4 then
                failwith "Invalid font match batch size"
            let specs = Array.init count (fun _ -> Wire.readString reader)
            if offset <> endOffset then failwith "Trailing font match request bytes"
            let answers = Browser.FontCache.systemMatches specs
            writer.Byte 19
            Wire.writeInt writer answers.Length
            for answer in answers do
                let h = defaultArg answer.Face 0
                if h > 0 then publishSystemFontHandle h
                Wire.writeInt writer h
                Wire.writeInt writer answer.Families.Length
                for family in answer.Families do Wire.writeString writer family
        | 20 ->
            // A piece of a face's bytes: the body chain, then the face's total length.
            let handle = Wire.readInt reader
            let start = Wire.readInt reader
            let count = Wire.readInt reader
            match Browser.FontCache.bytesOf handle with
            | Some bytes when start >= 0 && count > 0 && start <= bytes.Length ->
                publishSystemFontHandle handle
                writer.Byte 10
                body <- Some [ ArraySegment<byte>(bytes, start, min count (bytes.Length - start)) ]
                Wire.writeInt writer 0
                Wire.writeInt writer bytes.Length
            | _ -> failure "No such font face"
        | 21 ->
            // The font catalog: the default face. Also pass read-only SharedFontShm fd to remote workers.
            let defHandle = defaultArg (Browser.FontCache.defaultFace ()) 0
            if defHandle > 0 then publishSystemFontHandle defHandle
            if App.EngineProcessSupervisor.isRemoteNativeCall () then
                match App.EngineProcessTransport.SharedFontShm.Writer.TryDefault() with
                | Some w ->
                    let fd = w.DupFd()
                    if fd >= 0 then App.EngineProcessSupervisor.attachOutgoingFds [| fd |]
                | None -> ()
            writer.Byte 21
            Wire.writeInt writer defHandle
        | 7 ->
            // An image resource: the first poll requests it; each poll answers at once (12 while
            // loading). A decoded image is a handle and its size; a response the host could not
            // decode goes in as bytes with its content type, and the engine decides (SVG).
            let url = Wire.readString reader
            let completion =
                match owner.Inputs with
                | Some inputs ->
                    let response = inputs.ReadResource url
                    match loadReplayImage owner inputs url with
                    | Ok framebuffer -> Some (Ok framebuffer)
                    | Error _ -> Some (Error (defaultArg response.ContentType "", response.Bytes))
                | None ->
                    let result =
                        try Browser.ImageLoader.tryLoadImageResource url
                        with _ ->
                            owner.RemovePendingImage(url)
                            reraise ()
                    match result with
                    | None ->
                        owner.AddPendingImage(url)
                        None
                    | Some (Browser.ImageLoader.LoadedImage framebuffer) ->
                        owner.RemovePendingImage(url)
                        Some (Ok framebuffer)
                    | Some (Browser.ImageLoader.UndecodedImage (contentType, bytes)) ->
                        owner.RemovePendingImage(url)
                        Some (Error (contentType, bytes))
                    | Some (Browser.ImageLoader.FailedImage reason) ->
                        owner.RemovePendingImage(url)
                        failwith reason
            match completion with
            | None -> writer.Byte 12
            | Some (Ok framebuffer) ->
                let handle =
                    match owner.ImageUrls.TryGetValue url with
                    | true, id ->
                        owner.Images.[id] <- framebuffer
                        id
                    | _ ->
                        let id = allocateImageHandle()
                        owner.ImageUrls.[url] <- id
                        owner.Images.[id] <- framebuffer
                        id
                writer.Byte 7
                Wire.writeInt writer handle
                Wire.writeInt writer framebuffer.W
                Wire.writeInt writer framebuffer.H
            | Some (Error (contentType, bytes)) ->
                owner.ValidateResourceBytes(int64 bytes.Length)
                writer.Byte 10
                body <- Some [ ArraySegment<byte>(bytes) ]
                Wire.writeInt writer 0
                Wire.writeString writer contentType
        | 30 ->
            // Batched image poll: up to 64 URLs per IPC round trip. (Tags 27-29 are CanvasWire.)
            let count = Wire.readInt reader
            if count < 1 || count > 64 then failwith "Invalid image poll batch count"
            writer.Byte 30
            Wire.writeInt writer count
            let mutable inlineBudget = 262144
            for _ in 0 .. count - 1 do
                let url = Wire.readString reader
                try
                    let completion =
                        match owner.Inputs with
                        | Some inputs ->
                            let response = inputs.ReadResource url
                            match loadReplayImage owner inputs url with
                            | Ok framebuffer -> Some (Ok framebuffer)
                            | Error _ -> Some (Error (defaultArg response.ContentType "", response.Bytes))
                        | None ->
                            let result =
                                try Browser.ImageLoader.tryLoadImageResource url
                                with _ ->
                                    owner.RemovePendingImage(url)
                                    reraise ()
                            match result with
                            | None ->
                                owner.AddPendingImage(url)
                                None
                            | Some (Browser.ImageLoader.LoadedImage framebuffer) ->
                                owner.RemovePendingImage(url)
                                Some (Ok framebuffer)
                            | Some (Browser.ImageLoader.UndecodedImage (contentType, bytes)) ->
                                owner.RemovePendingImage(url)
                                Some (Error (contentType, bytes))
                            | Some (Browser.ImageLoader.FailedImage reason) ->
                                owner.RemovePendingImage(url)
                                failwith reason
                    match completion with
                    | None -> writer.Byte 12
                    | Some (Ok framebuffer) ->
                        let handle =
                            match owner.ImageUrls.TryGetValue url with
                            | true, id ->
                                owner.Images.[id] <- framebuffer
                                id
                            | _ ->
                                let id = allocateImageHandle()
                                owner.ImageUrls.[url] <- id
                                owner.Images.[id] <- framebuffer
                                id
                        writer.Byte 7
                        Wire.writeInt writer handle
                        Wire.writeInt writer framebuffer.W
                        Wire.writeInt writer framebuffer.H
                    | Some (Error (contentType, bytes)) ->
                        owner.ValidateResourceBytes(int64 bytes.Length)
                        if bytes.Length <= 32768 && bytes.Length <= inlineBudget then
                            inlineBudget <- inlineBudget - bytes.Length
                            writer.Byte 10
                            Wire.writeString writer contentType
                            Wire.writeInt writer bytes.Length
                            if bytes.Length > 0 then Wire.writeBytesDirect writer bytes
                        else
                            writer.Byte 11
                with ex ->
                    writer.Byte 2
                    Wire.writeString writer ex.Message
        | 9 ->
            // A web font: its bytes unwrapped to sfnt (the body chain) and the handle raster knows them by.
            // Live: check cached/in-memory availability synchronously before falling back to Task.Run + 12 (pending).
            let resolveWebFont (url: string) : Result<(int * byte[]) option, string> =
                let trySyncCachedFace () =
                    let traceMode = Environment.GetEnvironmentVariable "BROWSER_HTTP_TRACE_MODE"
                    let allowCacheLookup =
                        not (Browser.UrlService.isHttpUrl url) || String.IsNullOrEmpty traceMode
                    if not allowCacheLookup then None
                    else
                        match Browser.HttpFetch.tryGetCachedFile url with
                        | Some path when File.Exists path ->
                            let info = FileInfo(path)
                            owner.ValidateResourceBytes(info.Length)
                            let mtime = info.LastWriteTimeUtc.Ticks
                            match cachedWebFonts.TryGetValue path with
                            | true, (cachedMtime, handle, sfnt)
                                when cachedMtime = mtime && (Browser.FontCache.bytesOf handle).IsSome ->
                                owner.ValidateResourceBytes(int64 sfnt.Length)
                                Some (Ok (handle, sfnt))
                            | _ ->
                                let bytes = File.ReadAllBytes path
                                owner.ValidateResourceBytes(int64 bytes.Length)
                                match Browser.FontCache.faceForBytes url bytes |> Option.bind (fun h -> Browser.FontCache.bytesOf h |> Option.map (fun sfnt -> h, sfnt)) with
                                | Some (handle, sfnt) ->
                                    if cachedWebFonts.Count >= 256 then cachedWebFonts.Clear()
                                    cachedWebFonts.[path] <- (mtime, handle, sfnt)
                                    Some (Ok (handle, sfnt))
                                | None -> Some (Error "Web font does not load")
                        | Some _ when not (Browser.UrlService.isHttpUrl url) ->
                            Some (Error "Web font download failed")
                        | _ -> None
                let syncOutcome =
                    match owner.Inputs with
                    | None when not (owner.WebFonts.ContainsKey url) -> trySyncCachedFace ()
                    | _ -> None
                match syncOutcome with
                | Some (Error reason) -> Error reason
                | Some (Ok pair) -> Ok (Some pair)
                | None ->
                    let downloaded =
                        match owner.Inputs with
                        | Some inputs ->
                            let response = inputs.ReadResource url
                            if response.Status >= 200 && response.Status < 300 then Some (Ok response.Bytes)
                            else Some (Error (sprintf "Web font request returned HTTP %d" response.Status))
                        | None ->
                            let token = owner.CancellationToken
                            let download =
                                owner.WebFonts.GetOrAdd(url, fun url ->
                                    if owner.WebFonts.Count >= owner.MaxResourceFetches then failwith "Native font resource registration limit exceeded"
                                    let task = Threading.Tasks.Task.Run(fun () ->
                                        let bytes, _, _ = Browser.NetworkService.fetchBytesWithContentTypeAndEffectiveUrl url token
                                        bytes)
                                    task.ContinueWith(Action<Threading.Tasks.Task<byte[]>>(fun _ -> owner.NotifyWebFontCompleted()),
                                                      Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously) |> ignore
                                    task)
                            if not download.IsCompleted then None
                            else
                                owner.WebFonts.TryRemove url |> ignore
                                if download.IsCompletedSuccessfully then Some (Ok download.Result)
                                else Some (Error "Web font download failed")
                    match downloaded with
                    | None -> Ok None
                    | Some (Error reason) -> Error reason
                    | Some (Ok bytes) ->
                        owner.ValidateResourceBytes(int64 bytes.Length)
                        match Browser.FontCache.faceForBytes url bytes |> Option.bind (fun h -> Browser.FontCache.bytesOf h |> Option.map (fun sfnt -> h, sfnt)) with
                        | Some pair -> Ok (Some pair)
                        | None -> Error "Web font does not load"
            let url = Wire.readString reader
            match resolveWebFont url with
            | Ok None -> writer.Byte 12
            | Error reason -> failure reason
            | Ok (Some (handle, sfnt)) ->
                writer.Byte 10
                body <- Some [ ArraySegment<byte>(sfnt) ]
                Wire.writeInt writer 0
                Wire.writeInt writer handle
        | 31 ->
            // Batched web font fetch: up to 64 URLs per IPC round trip.
            let count = Wire.readInt reader
            if count < 1 || count > 64 then failwith "Invalid font batch count"
            let resolveWebFont (url: string) : Result<(int * byte[]) option, string> =
                let trySyncCachedFace () =
                    let traceMode = Environment.GetEnvironmentVariable "BROWSER_HTTP_TRACE_MODE"
                    let allowCacheLookup =
                        not (Browser.UrlService.isHttpUrl url) || String.IsNullOrEmpty traceMode
                    if not allowCacheLookup then None
                    else
                        match Browser.HttpFetch.tryGetCachedFile url with
                        | Some path when File.Exists path ->
                            let info = FileInfo(path)
                            owner.ValidateResourceBytes(info.Length)
                            let mtime = info.LastWriteTimeUtc.Ticks
                            match cachedWebFonts.TryGetValue path with
                            | true, (cachedMtime, handle, sfnt)
                                when cachedMtime = mtime && (Browser.FontCache.bytesOf handle).IsSome ->
                                owner.ValidateResourceBytes(int64 sfnt.Length)
                                Some (Ok (handle, sfnt))
                            | _ ->
                                let bytes = File.ReadAllBytes path
                                owner.ValidateResourceBytes(int64 bytes.Length)
                                match Browser.FontCache.faceForBytes url bytes |> Option.bind (fun h -> Browser.FontCache.bytesOf h |> Option.map (fun sfnt -> h, sfnt)) with
                                | Some (handle, sfnt) ->
                                    if cachedWebFonts.Count >= 256 then cachedWebFonts.Clear()
                                    cachedWebFonts.[path] <- (mtime, handle, sfnt)
                                    Some (Ok (handle, sfnt))
                                | None -> Some (Error "Web font does not load")
                        | Some _ when not (Browser.UrlService.isHttpUrl url) ->
                            Some (Error "Web font download failed")
                        | _ -> None
                let syncOutcome =
                    match owner.Inputs with
                    | None when not (owner.WebFonts.ContainsKey url) -> trySyncCachedFace ()
                    | _ -> None
                match syncOutcome with
                | Some (Error reason) -> Error reason
                | Some (Ok pair) -> Ok (Some pair)
                | None ->
                    let downloaded =
                        match owner.Inputs with
                        | Some inputs ->
                            let response = inputs.ReadResource url
                            if response.Status >= 200 && response.Status < 300 then Some (Ok response.Bytes)
                            else Some (Error (sprintf "Web font request returned HTTP %d" response.Status))
                        | None ->
                            let token = owner.CancellationToken
                            let download =
                                owner.WebFonts.GetOrAdd(url, fun url ->
                                    if owner.WebFonts.Count >= owner.MaxResourceFetches then failwith "Native font resource registration limit exceeded"
                                    let task = Threading.Tasks.Task.Run(fun () ->
                                        let bytes, _, _ = Browser.NetworkService.fetchBytesWithContentTypeAndEffectiveUrl url token
                                        bytes)
                                    task.ContinueWith(Action<Threading.Tasks.Task<byte[]>>(fun _ -> owner.NotifyWebFontCompleted()),
                                                      Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously) |> ignore
                                    task)
                            if not download.IsCompleted then None
                            else
                                owner.WebFonts.TryRemove url |> ignore
                                if download.IsCompletedSuccessfully then Some (Ok download.Result)
                                else Some (Error "Web font download failed")
                    match downloaded with
                    | None -> Ok None
                    | Some (Error reason) -> Error reason
                    | Some (Ok bytes) ->
                        owner.ValidateResourceBytes(int64 bytes.Length)
                        match Browser.FontCache.faceForBytes url bytes |> Option.bind (fun h -> Browser.FontCache.bytesOf h |> Option.map (fun sfnt -> h, sfnt)) with
                        | Some pair -> Ok (Some pair)
                        | None -> Error "Web font does not load"
            writer.Byte 31
            Wire.writeInt writer count
            let mutable inlineBudget = 16 * 1024 * 1024
            for _ in 0 .. count - 1 do
                let url = Wire.readString reader
                try
                    match resolveWebFont url with
                    | Ok None -> writer.Byte 12
                    | Error reason ->
                        writer.Byte 2
                        Wire.writeString writer reason
                    | Ok (Some (handle, sfnt)) ->
                        owner.ValidateResourceBytes(int64 sfnt.Length)
                        if sfnt.Length <= 2 * 1024 * 1024 && sfnt.Length <= inlineBudget then
                            inlineBudget <- inlineBudget - sfnt.Length
                            writer.Byte 10
                            Wire.writeInt writer handle
                            Wire.writeInt writer sfnt.Length
                            Wire.writeBytesDirect writer sfnt
                        else
                            writer.Byte 11
                with ex ->
                    writer.Byte 2
                    Wire.writeString writer ex.Message
        | 10 ->
            let id = owner.CreateMedia()
            writer.Byte 11
            Wire.writeInt writer id
        | 11 ->
            let id = Wire.readInt reader
            let url = Wire.readString reader
            owner.LoadMedia(id, url, Wire.readBool reader)
            success()
        | 12 ->
            owner.PlayMedia(Wire.readInt reader)
            success()
        | 13 ->
            owner.PauseMedia(Wire.readInt reader)
            success()
        | 14 ->
            let id = Wire.readInt reader
            let mseId = Wire.readInt reader
            owner.AttachMedia(id, mseId)
            success()
        | 16 ->
            match owner.PollMediaEvent(Wire.readInt reader) with
            | None -> writer.Byte 12
            | Some (eventType, readyState, networkState, errorCode, message) ->
                writer.Byte 13
                Wire.writeString writer eventType
                Wire.writeInt writer readyState
                Wire.writeInt writer networkState
                Wire.writeInt writer errorCode
                Wire.writeString writer message
        | 24 ->
            let resourceId = Wire.readInt reader
            let nodeId = if offset + 4 <= endOffset then Wire.readInt reader else 0
            let network, width, height, time, duration, paused, handle, frameWidth, frameHeight =
                owner.PollMedia(resourceId, nodeId)
            writer.Byte 24
            Wire.writeInt writer network
            Wire.writeInt writer width
            Wire.writeInt writer height
            Wire.writeFloat writer time
            Wire.writeFloat writer duration
            Wire.writeBool writer paused
            Wire.writeInt writer handle
            Wire.writeInt writer frameWidth
            Wire.writeInt writer frameHeight
        | 25 ->
            owner.SetMediaLoop(Wire.readInt reader, Wire.readBool reader)
            success()
        | 26 ->
            owner.UnloadMedia(Wire.readInt reader)
            success()
        | Browser.CanvasWire.QueryTag ->
            let _finalBatch = Wire.readBool reader
            let operations = Browser.CanvasWire.readOps reader
            if offset <> endOffset then failwith "Trailing canvas raster request bytes"
            owner.RasterCanvases operations
            success()
        | Browser.CanvasWire.ReadPixelsTag ->
            let id = Wire.readInt reader
            let w = Wire.readInt reader
            let h = Wire.readInt reader
            let sx = Wire.readInt reader
            let sy = Wire.readInt reader
            let sw = Wire.readInt reader
            let sh = Wire.readInt reader
            if sw > 0 && sh > 0 && int64 sw * int64 sh * 4L > 67108864L then
                failwith "Canvas ReadPixels exceeds 64 MiB limit"
            let rgba = owner.ReadCanvasPixels(id, w, h, sx, sy, sw, sh)
            writer.Byte 10
            body <- Some (if rgba.Length > 0 then [ ArraySegment<byte>(rgba) ] else [])
            Wire.writeInt writer 0
        | Browser.CanvasWire.ToDataUrlTag ->
            let id = Wire.readInt reader
            let w = Wire.readInt reader
            let h = Wire.readInt reader
            let mimeType = Wire.readString reader
            text (owner.EncodeCanvasDataUrl(id, w, h, mimeType))
        | Wire.CookieQuery ->
            match reader.Byte() with
            | 0 -> text (Browser.NetworkService.documentCookies (Wire.readString reader))
            | _ ->
                let url = Wire.readString reader
                Browser.NetworkService.setDocumentCookie url (Wire.readString reader)
                success ()
        | Wire.RandomBytesQuery ->
            let count = Wire.readInt reader
            if count <= 0 || count > Wire.MaxRandomBytes then failwith "Invalid entropy request length"
            let random = GC.AllocateUninitializedArray<byte> count
            Platform.PlatformHost.fillRandom random 0 count
            writer.Byte 10
            body <- Some [ ArraySegment<byte>(random) ]
            Wire.writeInt writer 0
        | Wire.DecompressQuery ->
            let format = Wire.readString reader
            let inputLen = Wire.readInt reader
            if inputLen < 0 || inputLen > Wire.MaxDecompressOutputBytes || inputLen > endOffset - offset then
                failwith "Invalid decompress input length"
            let inputSpan = ReadOnlySpan<byte>(bytes, offset, inputLen)
            offset <- offset + inputLen
            let segments = decompressSpan format inputSpan Wire.MaxDecompressOutputBytes
            writer.Byte 10
            body <- Some segments
            Wire.writeInt writer 0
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
                    match Browser.WhatwgUrl.parse url None with
                    | Some r ->
                        match part with
                        | 2 -> Browser.WhatwgUrl.getProtocol r
                        | 3 -> Browser.WhatwgUrl.getHost r
                        | 4 -> Browser.WhatwgUrl.getHostname r
                        | 5 -> Browser.WhatwgUrl.getPort r
                        | 6 -> Browser.WhatwgUrl.getPathname r
                        | 7 -> Browser.WhatwgUrl.getSearch r
                        | 8 -> Browser.WhatwgUrl.getHash r
                        | 9 -> Browser.WhatwgUrl.origin r
                        | _ -> ""
                    | None -> ""
            text value
        | 18 ->
            let query = Wire.readString reader
            let width = Wire.readFloat reader
            let height = Wire.readFloat reader
            writer.Byte 14
            Wire.writeBool writer (Browser.StyleService.evaluateMediaQuery query width height)
        | Wire.DedicatedWorkerQuery -> owner.WorkerQuery(reader, writer)
        | tag when tag = Browser.IdbWire.QueryTag ->
            App.IndexedDbHost.execute (box owner) reader (fun emit -> emit writer)
        | tag -> failwithf "Unknown VM host query tag %d" tag
        if offset <> endOffset then failwith "Trailing VM query bytes"
    with ex ->
        response.Reset()
        writer <- Wire.createWriter 1024 System.Int32.MaxValue sink
        body <- None
        failure ex.Message
    Wire.flushWriter writer
    { Payload = response.ToArrayAndReturn(); Body = body }

let executeQuery (owner: Session) (bytes: byte[]) : QueryResponse =
    if isNull bytes then invalidArg "bytes" "VM query bytes cannot be null"
    executeQuerySlice owner (ArraySegment<byte>(bytes))

let private query (requestChain: int) : int =
    let started = App.EngineAttribution.now ()
    let nativeBefore = App.EngineAttribution.Child.nativeMsSoFar ()
    let owner = session()
    let mutable isScriptFetch = false
    let response =
        try
            // Fast path: execute single-segment local queries (including 64 MiB DecompressQuery)
            // directly against the borrowed SharedMemory segment with zero flatten copy.
            let localSingleResult =
                Buffers.withImmutableBufferChainSegments requestChain (fun segments _totalLen ->
                    if segments.Length = 1 && segments.[0].Count > 0 then
                        let seg = segments.[0]
                        let tag = seg.Array.[seg.Offset]
                        isScriptFetch <- (tag = 15uy)
                        if seg.Count = 2 && tag = App.EngineAttribution.Child.MarkQueryTag then
                            App.EngineAttribution.Child.mark (int seg.Array.[seg.Offset + 1])
                            Some { Payload = [| 9uy |]; Body = None }
                        elif (tag >= 201uy && tag <= 203uy)
                             || int tag = Wire.RandomBytesQuery
                             || int tag = Wire.DecompressQuery
                             || tag = 23uy
                             || owner.Query.IsNone then
                            Some (executeQuerySlice owner seg)
                        else None
                    else None)
            match localSingleResult with
            | Some (Some res) -> res
            | _ ->
                let bytes =
                    match Buffers.readImmutableBufferChain requestChain with
                    | Some bytes -> bytes
                    | None -> failwithf "Missing VM query chain %d" requestChain
                if bytes.Length > 0 then isScriptFetch <- (bytes.[0] = 15uy)
                if bytes.Length = 2 && bytes.[0] = App.EngineAttribution.Child.MarkQueryTag then
                    // A timing mark from the VM engine (engine/vm/VmEntry.fs); answered locally.
                    App.EngineAttribution.Child.mark (int bytes.[1])
                    { Payload = [| 9uy |]; Body = None }
                elif bytes.Length > 0 && bytes.[0] >= 201uy && bytes.[0] <= 203uy then executeQuery owner bytes
                elif bytes.Length > 0 && int bytes.[0] = Wire.RandomBytesQuery then executeQuery owner bytes
                elif bytes.Length > 0 && int bytes.[0] = Wire.DecompressQuery then executeQuery owner bytes
                // A form submission only queues a window command: the queue is this process's (the document's
                // TakeWindowCommands carries it to the browser); the parent's broker has none and would drop it.
                elif bytes.Length > 0 && bytes.[0] = 23uy then executeQuery owner bytes
                elif bytes.Length >= 2 && int bytes.[0] = Wire.DedicatedWorkerQuery && owner.Query.IsSome then
                    let remote = owner.Query.Value
                    match int bytes.[1] with
                    | 1 ->
                        App.EngineAttribution.Child.pendingQueryTag <- int bytes.[0]
                        let res = remote bytes
                        let fds = takePendingReceivedFds ()
                        if res.Payload.Length >= 5 && res.Payload.[0] = 9uy && fds.Length = 2 then
                            let workerId = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(res.Payload, 1)
                            owner.AttachLocalWorker(workerId, fds.[0], fds.[1])
                        else
                            closeFds fds
                        res
                    | 2 -> owner.LocalWorkerPostMessage(bytes)
                    | 3 ->
                        if bytes.Length = 6 then
                            let workerId = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(bytes, 2)
                            owner.TerminateLocalWorker(workerId)
                        App.EngineAttribution.Child.pendingQueryTag <- int bytes.[0]
                        remote bytes
                    | 4 -> owner.LocalWorkerTakeEvent()
                    | _ ->
                        App.EngineAttribution.Child.pendingQueryTag <- int bytes.[0]
                        remote bytes
                else
                    match owner.Query with
                    | Some remote ->
                        if bytes.Length >= 13 && bytes.[0] = 20uy then
                            let handle = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(bytes, 1)
                            let start = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(bytes, 5)
                            let count = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(bytes, 9)
                            match tryReadFontShmSlice handle start count with
                            | Some (slice, totalLen) ->
                                let payload = Array.zeroCreate<byte> 9
                                payload.[0] <- 10uy
                                payload.[5] <- byte (totalLen &&& 255)
                                payload.[6] <- byte ((totalLen >>> 8) &&& 255)
                                payload.[7] <- byte ((totalLen >>> 16) &&& 255)
                                payload.[8] <- byte ((totalLen >>> 24) &&& 255)
                                { Payload = payload; Body = if slice.Length > 0 then Some [ ArraySegment<byte>(slice) ] else None }
                            | None ->
                                App.EngineAttribution.Child.pendingQueryTag <- 20
                                remote bytes
                        elif bytes.Length > 0 && bytes.[0] = 21uy then
                            App.EngineAttribution.Child.pendingQueryTag <- 21
                            let res = remote bytes
                            attachFontShmFds (takePendingReceivedFds ())
                            res
                        else
                            App.EngineAttribution.Child.pendingQueryTag <- (if bytes.Length > 0 then int bytes.[0] else 0)
                            remote bytes
                    | None -> executeQuery owner bytes
        finally Buffers.releaseImmutableBufferChain requestChain |> ignore
    let response =
        try response
        finally clearPendingReceivedFds ()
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
        try
            let reply = makeChain response.Payload
            if bodyChain > 0 && isScriptFetch then owner.OwnScriptBuffer bodyChain
            reply
        with _ ->
            if bodyChain > 0 then Buffers.releaseImmutableBufferChain bodyChain |> ignore
            reraise()
    finally
        let nativeDuring = App.EngineAttribution.Child.nativeMsSoFar () - nativeBefore
        App.EngineAttribution.Child.recordHostLocal (App.EngineAttribution.ms started (App.EngineAttribution.now ()) - nativeDuring)

let private isByteBlock (block: nativeint) : bool =
    block <> 0n
    && int64 (System.Runtime.InteropServices.Marshal.ReadByte block) = Js.QuoteLang.TypedPtr.Offsets.BytesBlockTag
    && System.Runtime.InteropServices.Marshal.ReadByte(block, 1) = 1uy

let private byteBlockLength (block: nativeint) : int =
    System.Runtime.InteropServices.Marshal.ReadInt32(block, int Js.QuoteLang.TypedPtr.Offsets.BlockLength)

let install () =
    let jit = Js.Program.ensureJitInitialized()
    Js.Compile.Compile.registerManagedPrimitiveI32ArgUnitBuiltin1 jit "browser_engine_mark"
        (Js.Compile.Compile.DomUnaryDelegate(fun id -> App.EngineAttribution.Child.mark (int id); 0L))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_engine_query"
        (Js.Compile.Compile.DomUnaryDelegate(fun chain -> int64 (query (int chain))))
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_font_shm_length"
        (Js.Compile.Compile.DomUnaryDelegate(fun handle ->
            match activeFontShm with
            | Some reader -> int64 (reader.TryLength(int handle))
            | None -> -1L))
    Js.Compile.Compile.registerManagedHostBuiltin jit "browser_font_shm_copy"
        [ Js.Compile.Compile.HostArg.Smi; Js.Compile.Compile.HostArg.Ref; Js.Compile.Compile.HostArg.Smi ]
        Js.Compile.Compile.HostResult.Smi
        (Js.Compile.Compile.DomTernaryDelegate(fun handle block offset ->
            let block = nativeint block
            if not (isByteBlock block) then -1L
            else
                match activeFontShm with
                | Some reader ->
                    int64 (reader.TryCopyTo(
                            int handle, int offset,
                            block + nativeint Js.QuoteLang.TypedPtr.Offsets.BlockData,
                            byteBlockLength block))
                | None -> -1L))

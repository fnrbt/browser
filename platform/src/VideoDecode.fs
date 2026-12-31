/// Video-only direct and MediaSource playback. Only browser-fetched bytes cross into the worker.
module Platform.VideoDecode

open System
open System.Collections.Generic
open System.Diagnostics
open System.Threading
open Rbt.Renderer

let maxDirectSourceBytes = 24 * 1024 * 1024
let private maxDirectSessions = 8
let private maxSourceEdge = 4096
let private maxSourcePixels = 4 * 1024 * 1024
let private maxSeconds, framesPerSecond = 120, 24
let private usPerSecond = 1_000_000L
let private streamIoTimeoutMs = 30000

let private sourceSizeAllowed w h =
    w > 0 && w <= maxSourceEdge && h > 0 && h <= maxSourceEdge && w * h <= maxSourcePixels

type private ContainerFormat = WebM | Mp4 | MpegTs

type VideoState = Idle | Loading | Playing | Paused | Ended | ErrorState

type CaptureFrame = {
    SessionId: int
    Frame: int64
    PtsUs: int64
    FpsNum: int
    FpsDen: int
    Pixels: Framebuffer
}

type CaptureStep = Waiting | Current of CaptureFrame | Unavailable of string

type private StreamBuffer = {
    Chunks: ResizeArray<byte[]>
    mutable TotalBytes: int64
}

type private DirectSource = {
    Closed: CancellationTokenSource
    OnChanged: unit -> unit
    UseSourceCadence: bool
    Stream: StreamBuffer option
    mutable ExternallyClocked: bool
    mutable StepPending: bool
    mutable Loop: bool
    mutable WantsPlay: bool
}

type private VideoSession = {
    mutable NodeId: int
    Direct: DirectSource option
    mutable State: VideoState
    mutable Width: int
    mutable Height: int
    mutable DurationUs: int64
    mutable PositionUs: int64
    mutable PlayStartWallUs: int64
    mutable StreamBytes: int64
    mutable StreamDone: bool
    mutable Serial: int64
    mutable FramePtsUs: int64
    mutable NextDuePtsUs: int64
    mutable Rate: struct (int * int)
    mutable Frame: Framebuffer option
    mutable Removed: bool
}

type DecodeDebugStats = {
    OpenStreamAttempts: int
    StreamMetadata: int
    DecodeFrames: int
    Errors: int
    LastWidth: int
    LastHeight: int
    LastNodeId: int
    LastPtsUs: int64
}

let private emptyStats = {
    OpenStreamAttempts = 0; StreamMetadata = 0; DecodeFrames = 0; Errors = 0
    LastWidth = 0; LastHeight = 0; LastNodeId = 0; LastPtsUs = 0L
}

let private sessions = Dictionary<int, VideoSession>()
let private webRtcDecoders = Dictionary<int, Platform.LiveVideoCodec.LiveVideoDecoder>()
let private sessionsLock = obj()
let mutable private debugStats = emptyStats
let mutable private liveWorkers = 0
let mutable private onReady: unit -> unit = ignore
let mutable private nextSessionId = 0
let mutable private externalClock = false
let mutable private virtualClockEnabled = false
let mutable private virtualClockUs = 0L

let allocateSessionId () : int =
    let id = Interlocked.Increment(&nextSessionId)
    if id <= 0 then invalidOp "Video session IDs exhausted"
    id

let resetDebugStats () = lock sessionsLock (fun () -> debugStats <- emptyStats)
let getDebugStats () = lock sessionsLock (fun () -> debugStats)

let decoderAvailable = MediaWorker.available

let private nowUs () =
    if virtualClockEnabled then virtualClockUs else Stopwatch.GetElapsedTime(0L).Ticks / 10L

let private decodeCadenceFps () = if virtualClockEnabled then 30 else framesPerSecond

let private positionUs (s: VideoSession) =
    let position =
        if s.State = Playing && not (s.Direct |> Option.exists (fun d -> d.ExternallyClocked)) then
            s.PositionUs + nowUs() - s.PlayStartWallUs
        else s.PositionUs
    if s.DurationUs > 0L then min position s.DurationUs else position

let private signal callback =
    try callback() with ex -> eprintfn "[video] wake failed: %s" ex.Message

let init (onFrameReady: unit -> unit) = onReady <- onFrameReady

let private newSession nodeId direct = {
    NodeId = nodeId; Direct = direct; State = Loading; Width = 0; Height = 0
    DurationUs = 0L; PositionUs = 0L; PlayStartWallUs = 0L; StreamBytes = 0L
    StreamDone = false; Serial = 0L; FramePtsUs = 0L; NextDuePtsUs = -1L; Rate = struct (0, 1); Frame = None; Removed = false
}

let private query sessionId f fallback =
    lock sessionsLock (fun () ->
        match sessions.TryGetValue(sessionId) with
        | true, s -> f s
        | _ -> fallback)

let private withSession sessionId f = query sessionId f ()

let private setError (s: VideoSession) =
    s.State <- ErrorState
    s.Width <- 0
    s.Height <- 0
    s.DurationUs <- 0L
    s.PositionUs <- 0L
    s.NextDuePtsUs <- -1L
    s.Frame <- None
    debugStats <- { debugStats with Errors = debugStats.Errors + 1; LastNodeId = s.NodeId }
    Monitor.PulseAll(sessionsLock)

let closeSession sessionId =
    let direct, rtcDec =
        lock sessionsLock (fun () ->
            let d =
                match sessions.TryGetValue(sessionId) with
                | true, s ->
                    sessions.Remove(sessionId) |> ignore
                    s.Removed <- true
                    Monitor.PulseAll(sessionsLock)
                    s.Direct
                | _ -> None
            let dec =
                match webRtcDecoders.TryGetValue(sessionId) with
                | true, x ->
                    webRtcDecoders.Remove(sessionId) |> ignore
                    Some x
                | _ -> None
            d, dec)
    match rtcDec with
    | Some d -> try (d :> IDisposable).Dispose() with _ -> ()
    | None -> ()
    match direct with
    | Some source -> source.Closed.Cancel()
    | None -> ()

let openVideoDeferred sessionId nodeId =
    closeSession sessionId
    lock sessionsLock (fun () -> sessions.[sessionId] <- newSession nodeId None)

let appendStreamBytes sessionId count =
    withSession sessionId (fun s -> s.StreamBytes <- s.StreamBytes + count)

let endStream sessionId =
    withSession sessionId (fun s ->
        s.StreamDone <- true
        Monitor.PulseAll(sessionsLock))

/// A legacy deferred handle carries byte counts only, never decodable data.
let triggerDeferredOpen sessionId =
    let failed = query sessionId (fun s ->
        if s.Direct.IsNone && s.State <> ErrorState && (s.StreamBytes > 0L || s.StreamDone) then
            debugStats <- { debugStats with OpenStreamAttempts = debugStats.OpenStreamAttempts + 1 }
            setError s
            true
        else false) false
    if failed then signal onReady

let openVideoWebRtc sessionId nodeId =
    let wake =
        lock sessionsLock (fun () ->
            match sessions.TryGetValue(sessionId) with
            | true, s when not s.Removed ->
                s.NodeId <- nodeId
                s.Frame.IsSome
            | _ ->
                let s = newSession nodeId None
                s.State <- Playing
                s.PlayStartWallUs <- nowUs()
                sessions.[sessionId] <- s
                false)
    if wake then signal onReady

let rebindVideoNode sessionId nodeId =
    let wake =
        lock sessionsLock (fun () ->
            match sessions.TryGetValue(sessionId) with
            | true, s when not s.Removed ->
                s.NodeId <- nodeId
                true
            | _ -> false)
    if wake then signal onReady

let feedWebRtcFramebuffer sessionId (fb: Framebuffer) (timestamp: uint32) =
    let updated =
        lock sessionsLock (fun () ->
            match sessions.TryGetValue(sessionId) with
            | true, s when not s.Removed ->
                s.Width <- fb.W
                s.Height <- fb.H
                s.Frame <- Some fb
                s.State <- Playing
                s.Serial <- s.Serial + 1L
                s.FramePtsUs <- int64 timestamp * 1000L / 90L
                debugStats <-
                    { debugStats with
                        DecodeFrames = debugStats.DecodeFrames + 1
                        LastWidth = fb.W
                        LastHeight = fb.H
                        LastNodeId = s.NodeId
                        LastPtsUs = s.FramePtsUs }
                s.NodeId > 0
            | _ -> false)
    if updated then signal onReady

let feedWebRtcCodecFrame sessionId (codec: Platform.LiveVideoCodec.VideoCodec) (data: byte[]) (_isKeyframe: bool) (timestamp: uint32) =
    if not (isNull data) && data.Length > 0 then
        appendStreamBytes sessionId (int64 data.Length)
        let decoderOpt =
            lock sessionsLock (fun () ->
                match sessions.TryGetValue(sessionId) with
                | true, s when not s.Removed ->
                    match webRtcDecoders.TryGetValue(sessionId) with
                    | true, dec when dec.Codec = codec -> Some dec
                    | true, oldDec ->
                        webRtcDecoders.Remove(sessionId) |> ignore
                        try (oldDec :> IDisposable).Dispose() with _ -> ()
                        let dec = new Platform.LiveVideoCodec.LiveVideoDecoder(codec)
                        webRtcDecoders.[sessionId] <- dec
                        Some dec
                    | false, _ ->
                        let dec = new Platform.LiveVideoCodec.LiveVideoDecoder(codec)
                        webRtcDecoders.[sessionId] <- dec
                        Some dec
                | _ -> None)
        match decoderOpt with
        | Some dec ->
            match dec.Decode(data) with
            | Some fb -> feedWebRtcFramebuffer sessionId fb timestamp
            | None -> ()
        | None -> ()

let feedWebRtcFrame sessionId (data: byte[]) (isKeyframe: bool) (timestamp: uint32) =
    feedWebRtcCodecFrame sessionId Platform.LiveVideoCodec.VideoCodec.H264 data isKeyframe timestamp

let play sessionId =
    withSession sessionId (fun s ->
        match s.Direct with
        | Some source when s.State <> ErrorState && not source.WantsPlay ->
            source.WantsPlay <- true
            match s.State with
            | Ended ->
                s.State <- Loading
                s.PositionUs <- 0L
            | Paused ->
                s.PlayStartWallUs <- nowUs()
                s.State <- Playing
            | _ -> ()
            Monitor.PulseAll(sessionsLock)
        | None when s.State <> ErrorState && s.State <> Playing ->
            s.PlayStartWallUs <- nowUs()
            s.State <- Playing
        | _ -> ())

let pause sessionId =
    withSession sessionId (fun s ->
        match s.Direct with
        | Some source -> source.WantsPlay <- false
        | None -> ()
        if s.State = Playing then
            s.PositionUs <- positionUs s
            s.State <- Paused
            s.NextDuePtsUs <- -1L
            Monitor.PulseAll(sessionsLock))

let setLoop sessionId loop =
    withSession sessionId (fun s ->
        match s.Direct with
        | Some source -> source.Loop <- loop
        | None -> ())

let getSessionState sessionId = query sessionId (fun s -> Some (s.State, s.Width)) None
let getCurrentTime sessionId = query sessionId (fun s -> float (positionUs s) / float usPerSecond) 0.0
let getDuration sessionId = query sessionId (fun s -> float s.DurationUs / float usPerSecond) 0.0
let getVideoWidth sessionId = query sessionId (fun s -> s.Width) 0
let getVideoHeight sessionId = query sessionId (fun s -> s.Height) 0
let getReadyState sessionId = query sessionId (fun s -> if s.Frame.IsSome then 4 else 0) 0
let isPaused sessionId =
    query sessionId (fun s ->
        match s.Direct with
        | Some source -> not source.WantsPlay || s.State = ErrorState
        | None -> s.State <> Playing) true

let hasPlayingSession () =
    lock sessionsLock (fun () -> sessions.Values |> Seq.exists (fun s -> s.State = Playing && s.Frame.IsSome))

let hasDecodedFrame () =
    lock sessionsLock (fun () -> sessions.Values |> Seq.exists (fun s -> s.Frame.IsSome))

let tryGetFrame sessionId = query sessionId (fun s -> s.Frame |> Option.map (fun fb -> s.Serial, fb)) None

/// Arm before opening the document. Disarming also resumes already opened capture streams.
let setExternalClock enabled =
    lock sessionsLock (fun () ->
        externalClock <- enabled
        if not enabled then
            for s in sessions.Values do
                match s.Direct with
                | Some d when d.ExternallyClocked ->
                    d.ExternallyClocked <- false
                    d.StepPending <- false
                    s.PlayStartWallUs <- nowUs()
                | _ -> ()
            Monitor.PulseAll(sessionsLock))

/// Sub-realtime stepped virtual wall clock for software composited recording.
let setVirtualClock enabled =
    lock sessionsLock (fun () ->
        for s in sessions.Values do
            if s.State = Playing then
                s.PositionUs <- max (positionUs s) s.FramePtsUs
            elif s.Frame.IsSome then
                s.PositionUs <- max s.PositionUs s.FramePtsUs
        virtualClockEnabled <- enabled
        virtualClockUs <- 0L
        let wallNow = nowUs()
        for s in sessions.Values do
            s.PlayStartWallUs <- if enabled then 0L else wallNow
        Monitor.PulseAll(sessionsLock))

let advanceVirtualClock (deltaUs: int64) : bool =
    lock sessionsLock (fun () ->
        if not virtualClockEnabled || deltaUs <= 0L then false
        else
            let before = Dictionary<int, int64>()
            for KeyValue(k, s) in sessions do
                before.[k] <- s.Serial
            virtualClockUs <- virtualClockUs + deltaUs
            Monitor.PulseAll(sessionsLock)
            let sw = Stopwatch.StartNew()
            let mutable pending = true
            while pending && sw.ElapsedMilliseconds < 1500L do
                pending <-
                    sessions.Values
                    |> Seq.exists (fun s ->
                        not s.Removed && s.State = Playing && s.NextDuePtsUs >= 0L
                        && s.NextDuePtsUs <= (s.PositionUs + virtualClockUs - s.PlayStartWallUs))
                if pending then
                    Monitor.Wait(sessionsLock, 25) |> ignore
            sessions
            |> Seq.exists (fun kv ->
                match before.TryGetValue kv.Key with
                | true, prev -> kv.Value.Serial > prev
                | false, _ -> kv.Value.Serial > 0L))

let private captureFrame sessionId (s: VideoSession) =
    match s.Frame with
    | Some pixels ->
        let struct (num, den) = s.Rate
        Current { SessionId = sessionId; Frame = s.Serial - 1L; PtsUs = s.FramePtsUs
                  FpsNum = num; FpsDen = den; Pixels = pixels }
    | None -> Waiting

let findCaptureFrame matches =
    lock sessionsLock (fun () ->
        let mutable found = Waiting
        for KeyValue(id, s) in sessions do
            match s.Direct, s.Frame with
            | Some d, Some pixels when d.ExternallyClocked && matches pixels ->
                found <-
                    match found with
                    | Waiting -> captureFrame id s
                    | _ -> Unavailable "More than one native video is visible in the recording window"
            | _ -> ()
        found)

/// One outstanding grant per decoder. Retrying an index after a control timeout is idempotent.
let stepCaptureFrame sessionId index =
    query sessionId (fun s ->
        match s.Direct with
        | Some d when d.ExternallyClocked ->
            if s.State = ErrorState then Unavailable "Media decode failed"
            elif s.Serial > 0L && index = s.Serial - 1L then captureFrame sessionId s
            elif index <> s.Serial then Unavailable "Media frame index is not consecutive"
            elif s.State = Ended then Unavailable "Media reached end of stream"
            elif s.State = Playing then
                if not d.StepPending then
                    d.StepPending <- true
                    Monitor.PulseAll(sessionsLock)
                Waiting
            else Waiting
        | _ -> Unavailable "Media was not opened with the capture clock") (Unavailable "Media source closed")

/// Thread-safe, zero-copy snapshot of all active decoded video framebuffers keyed by DOM nodeId.
/// Used by multi-tile live `<video srcObject>` compositor polling. Skips unbound (`NodeId <= 0`),
/// removed, and errored sessions; if multiple sessions target the same `NodeId`, keeps the freshest frame.
let getFramebuffers () : Dictionary<int, Framebuffer> option =
    lock sessionsLock (fun () ->
        let mutable frames : Dictionary<int, Framebuffer> option = None
        let mutable bestSerial : Dictionary<int, int64> option = None
        for s in sessions.Values do
            if not s.Removed && s.NodeId > 0 && s.State <> ErrorState then
                match s.Frame with
                | Some fb ->
                    let map =
                        match frames with
                        | Some map -> map
                        | None ->
                            let map = Dictionary<int, Framebuffer>()
                            frames <- Some map
                            map
                    let serials =
                        match bestSerial with
                        | Some d -> d
                        | None ->
                            let d = Dictionary<int, int64>()
                            bestSerial <- Some d
                            d
                    match serials.TryGetValue(s.NodeId) with
                    | true, prev when prev > s.Serial -> ()
                    | _ ->
                        serials.[s.NodeId] <- s.Serial
                        map.[s.NodeId] <- fb
                | None -> ()
        frames)

// Validate the small EBML header's DocType; ffmpeg's Matroska demuxer itself also accepts MKV.
let private isWebM (data: byte[]) count =
    let mutable pos = 0
    let readVint limit keepMarker =
        if pos >= limit || data.[pos] = 0uy then -1L else
        let mutable marker = 128
        let mutable length = 1
        while (int data.[pos] &&& marker) = 0 do
            marker <- marker >>> 1
            length <- length + 1
        if length > limit - pos then -1L else
        let mutable value = int64 (if keepMarker then int data.[pos] else int data.[pos] &&& (marker - 1))
        for i in 1 .. length - 1 do
            value <- (value <<< 8) ||| int64 data.[pos + i]
        pos <- pos + length
        value
    let limit = min count 4096
    if readVint limit true <> 0x1A45DFA3L then false else
    let size = readVint limit false
    if size < 0L || size > int64 (limit - pos) then false else
    let finish = pos + int size
    let mutable webm = false
    while pos < finish && not webm do
        let id = readVint finish true
        let size = readVint finish false
        if id < 0L || size < 0L || size > int64 (finish - pos) then pos <- finish
        else
            webm <- id = 0x4282L && size = 4L &&
                    data.[pos] = 119uy && data.[pos + 1] = 101uy && data.[pos + 2] = 98uy && data.[pos + 3] = 109uy
            pos <- pos + int size
    webm

let private isMp4 (data: byte[]) count =
    if count < 8 then false
    else
        let size =
            (int64 data.[0] <<< 24) ||| (int64 data.[1] <<< 16) ||| (int64 data.[2] <<< 8) ||| int64 data.[3]
        if size <> 0L && size <> 1L && size < 8L then false
        else
            let b4, b5, b6, b7 = data.[4], data.[5], data.[6], data.[7]
            (b4 = byte 'f' && b5 = byte 't' && b6 = byte 'y' && b7 = byte 'p') ||
            (b4 = byte 's' && b5 = byte 't' && b6 = byte 'y' && b7 = byte 'p') ||
            (b4 = byte 'm' && b5 = byte 'o' && b6 = byte 'o' && b7 = byte 'v') ||
            (b4 = byte 'm' && b5 = byte 'o' && b6 = byte 'o' && b7 = byte 'f')

let private isMpegTs (data: byte[]) count =
    count >= 377 && data.[0] = 0x47uy && data.[188] = 0x47uy && data.[376] = 0x47uy

let private detectContainer (data: byte[]) count =
    if count <= 0 || count > data.Length then None
    elif isWebM data count then Some WebM
    elif isMp4 data count then Some Mp4
    elif isMpegTs data count then Some MpegTs
    else None

/// Paused sessions hold a frame without any outstanding worker request.
let private waitUntil (s: VideoSession) (source: DirectSource) ptsUs =
    let mutable due = false
    while not s.Removed && not due do
        if s.State <> Playing then
            s.NextDuePtsUs <- -1L
            Monitor.Wait(sessionsLock) |> ignore
        elif source.ExternallyClocked then
            if source.StepPending then due <- true
            else Monitor.Wait(sessionsLock) |> ignore
        elif virtualClockEnabled then
            s.NextDuePtsUs <- ptsUs
            let remaining = ptsUs - (s.PositionUs + virtualClockUs - s.PlayStartWallUs)
            if remaining <= 0L then due <- true
            else Monitor.Wait(sessionsLock) |> ignore
        else
            s.NextDuePtsUs <- ptsUs
            let remaining = ptsUs - (s.PositionUs + nowUs() - s.PlayStartWallUs)
            if remaining <= 0L then due <- true
            else Monitor.Wait(sessionsLock, int ((remaining + 999L) / 1000L)) |> ignore
    if s.Removed then
        s.NextDuePtsUs <- -1L
    not s.Removed

let private decodePass (s: VideoSession) (source: DirectSource) ptsOffsetUs isContinuation
                       (worker: MediaWorker.Worker) refill =
    let mutable more = refill()
    let rec request opening =
        match worker.Video(opening, more) with
        | 4 when more ->
            more <- refill()
            request opening
        | status -> status
    if request true <> 0 || worker.Tracks &&& 1 = 0 then invalidOp "Missing video stream"
    let width, height = worker.SourceWidth, worker.SourceHeight
    let duration = worker.DurationUs
    let maxUs = int64 maxSeconds * usPerSecond
    if not (sourceSizeAllowed width height) || duration < -1L || duration > maxUs then
        invalidOp "Unsupported video dimensions or duration"
    let struct (n, d) = worker.Rate
    let rate = if n > 0 && d > 0 then struct (n, d) else struct (0, 1)
    let capture = source.UseSourceCadence
    let fps = lock sessionsLock decodeCadenceFps
    let mutable next = 0
    let publish rawPtsUs (fb: Framebuffer) =
        let ptsUs = ptsOffsetUs + rawPtsUs
        let published =
            lock sessionsLock (fun () ->
                let first = s.Frame.IsNone
                // Initial preload is free; continuations and later frames follow the clock.
                if s.Removed || (not first && (isContinuation || next <> 0 || source.ExternallyClocked) && not (waitUntil s source ptsUs)) then false
                else
                    if next = 0 then
                        s.Width <- width
                        s.Height <- height
                        if not isContinuation then
                            s.DurationUs <-
                                if source.Stream.IsSome then max s.DurationUs duration
                                else max 0L duration
                            s.PositionUs <- 0L
                            s.PlayStartWallUs <- nowUs()
                            s.State <- if source.WantsPlay then Playing else Paused
                    if source.Stream.IsSome && ptsUs > s.DurationUs then
                        s.DurationUs <- ptsUs
                    if source.ExternallyClocked then s.PositionUs <- ptsUs
                    source.StepPending <- false
                    s.Serial <- s.Serial + 1L
                    s.FramePtsUs <- ptsUs
                    s.NextDuePtsUs <- -1L
                    s.Rate <- rate
                    s.Frame <- Some fb
                    debugStats <- {
                        debugStats with StreamMetadata = debugStats.StreamMetadata + (if first then 1 else 0)
                                        DecodeFrames = debugStats.DecodeFrames + 1
                                        LastWidth = fb.W; LastHeight = fb.H; LastNodeId = s.NodeId; LastPtsUs = ptsUs }
                    Monitor.PulseAll(sessionsLock)
                    true)
        if not published then raise (OperationCanceledException())
        signal source.OnChanged
        next <- next + 1

    // Capture grants preserve source timing. Normal playback keeps its bounded
    // 24/30 Hz cadence: skip excess frames and reuse immutable pixels for repeats.
    let slot pts = int ((pts * int64 fps + usPerSecond / 2L) / usPerSecond)
    let time index = int64 index * usPerSecond / int64 fps
    let mutable previous = None
    let repeatUntil index =
        while next < index do publish (time next) (Option.get previous)
    let mutable origin = 0L
    let mutable lastPts = 0L
    let mutable interval = if n > 0 && d > 0 then usPerSecond * int64 d / int64 n else time 1
    let mutable ended = false
    while not ended do
        match request false with
        | 3 -> ended <- true
        | 1 ->
            let timestamp = worker.PtsUs
            if next = 0 then origin <- timestamp
            let pts = timestamp - origin
            if timestamp < origin || pts < lastPts || pts >= maxUs then invalidOp "Invalid decoded video timestamp"
            if pts > lastPts then interval <- pts - lastPts
            lastPts <- pts
            if capture then publish pts (worker.Pixels(true))
            else
                let index = slot pts
                if index >= next && index < maxSeconds * fps then
                    repeatUntil index
                    let fb = worker.Pixels(true)
                    previous <- Some fb
                    publish (time next) fb
        | _ -> invalidOp "Unexpected media worker response"
    if next = 0 then invalidOp "Missing video frames"
    let endUs = min maxUs (lastPts + max 1L interval)
    if capture then ptsOffsetUs + endUs
    else
        repeatUntil (slot endUs)
        ptsOffsetUs + time next

let private mp4ChunkHasMediaBox (buf: byte[]) =
    let mutable off = 0
    let mutable seenMedia = false
    while off + 8 <= buf.Length && not seenMedia do
        let size32 =
            (uint32 buf.[off] <<< 24) ||| (uint32 buf.[off + 1] <<< 16) ||| (uint32 buf.[off + 2] <<< 8) ||| uint32 buf.[off + 3]
        let boxLen =
            if size32 = 1u && off + 16 <= buf.Length then
                let hi = (int64 buf.[off + 8] <<< 24) ||| (int64 buf.[off + 9] <<< 16) ||| (int64 buf.[off + 10] <<< 8) ||| int64 buf.[off + 11]
                let lo = (uint64 buf.[off + 12] <<< 24) ||| (uint64 buf.[off + 13] <<< 16) ||| (uint64 buf.[off + 14] <<< 8) ||| uint64 buf.[off + 15]
                let full = (uint64 hi <<< 32) ||| lo
                if full > uint64 Int32.MaxValue then 0 else int full
            elif size32 = 0u then buf.Length - off
            elif size32 >= 8u && size32 <= uint32 Int32.MaxValue then int size32
            else 0
        if boxLen < 8 then off <- buf.Length
        else
            let b4, b5, b6, b7 = buf.[off + 4], buf.[off + 5], buf.[off + 6], buf.[off + 7]
            if (b4 = byte 'm' && b5 = byte 'o' && b6 = byte 'o' && b7 = byte 'f')
               || (b4 = byte 'm' && b5 = byte 'd' && b6 = byte 'a' && b7 = byte 't') then seenMedia <- true
            off <- off + boxLen
    seenMedia

let private mp4ChunkTagIs (chunk: byte[]) (tag: string) =
    chunk.Length >= 8
    && chunk.[4] = byte tag.[0] && chunk.[5] = byte tag.[1]
    && chunk.[6] = byte tag.[2] && chunk.[7] = byte tag.[3]

let private isStreamInitChunk container seenMedia (chunk: byte[]) =
    match container with
    | Mp4 -> mp4ChunkTagIs chunk "ftyp" || (seenMedia && mp4ChunkTagIs chunk "moov")
    | WebM -> isWebM chunk chunk.Length
    | MpegTs -> false

let private decodeStream (s: VideoSession) (source: DirectSource) (stream: StreamBuffer) =
    let chunkAt index timeout =
        lock sessionsLock (fun () ->
            let start = Environment.TickCount64
            while not s.Removed && index >= stream.Chunks.Count && not s.StreamDone do
                let remaining =
                    if timeout = Timeout.Infinite then Timeout.Infinite
                    else max 0 (timeout - int (Environment.TickCount64 - start))
                if not (Monitor.Wait(sessionsLock, remaining)) then invalidOp "Timed out waiting for video input"
            if s.Removed then raise (OperationCanceledException())
            if index < stream.Chunks.Count then Some stream.Chunks.[index] else None)
    let containerAt index =
        match chunkAt index Timeout.Infinite with
        | None -> invalidOp "Empty video stream"
        | Some first ->
            match detectContainer first first.Length with
            | Some format when first.Length >= 12 -> format
            | _ ->
                // A container header may itself span several appendBuffer calls.
                let header = Array.zeroCreate<byte> 4096
                let mutable used = 0
                let mutable i = index
                let mutable found = None
                while found.IsNone && used < header.Length do
                    match chunkAt i streamIoTimeoutMs with
                    | None -> invalidOp "Truncated video stream header"
                    | Some chunk ->
                        let count = min chunk.Length (header.Length - used)
                        Array.Copy(chunk, 0, header, used, count)
                        used <- used + count
                        if used >= 12 then found <- detectContainer header used
                        i <- i + 1
                found |> Option.defaultWith (fun () -> invalidOp "Unsupported stream container")
    let mutable start = 0
    let mutable endUs = 0L
    let mutable finished = false
    while not finished do
        let container = containerAt start
        let mutable sent = start
        let mutable seenMedia = false
        let mutable nextInit = false
        endUs <- MediaWorker.run source.Closed.Token maxDirectSourceBytes (fun worker ->
            let refill () =
                let mutable reading = true
                let mutable more = false
                while reading do
                    match chunkAt sent streamIoTimeoutMs with
                    | None -> reading <- false
                    | Some chunk when sent > start && isStreamInitChunk container seenMedia chunk ->
                        nextInit <- true
                        reading <- false
                    | Some chunk ->
                        if container = Mp4 && not seenMedia then seenMedia <- mp4ChunkHasMediaBox chunk
                        worker.Append(chunk, chunk.Length)
                        sent <- sent + 1
                        lock sessionsLock (fun () ->
                            reading <- sent < stream.Chunks.Count
                            more <- not reading && not s.StreamDone)
                more
            decodePass s source endUs (start <> 0) worker refill)
        finished <- not nextInit
        start <- sent
    endUs

let private finishPlaybackLoop (s: VideoSession) (source: DirectSource) decodedUs =
    let ended = lock sessionsLock (fun () ->
        let duration = max s.DurationUs decodedUs
        s.DurationUs <- duration
        if not (waitUntil s source duration) then
            s.NextDuePtsUs <- -1L
            false
        elif source.Loop then
            s.NextDuePtsUs <- -1L
            if not source.ExternallyClocked then
                s.State <- Loading
                s.PositionUs <- 0L
            false
        else
            s.NextDuePtsUs <- -1L
            source.StepPending <- false
            s.State <- Ended
            s.PositionUs <- duration
            source.WantsPlay <- false
            Monitor.PulseAll(sessionsLock)
            true)
    if ended then signal source.OnChanged
    lock sessionsLock (fun () ->
        while not s.Removed && s.State = Ended do Monitor.Wait(sessionsLock) |> ignore
        not s.Removed)

let private runPlayback (s: VideoSession) (source: DirectSource) decode =
    try
        try
            let mutable replay = true
            while replay do
                let decodedUs = decode()
                replay <- finishPlaybackLoop s source decodedUs
        with ex ->
            let failed = lock sessionsLock (fun () ->
                if s.Removed then false
                else
                    setError s
                    true)
            if failed then
                eprintfn "[video] decode failed: %s" ex.Message
                signal source.OnChanged
    finally
        lock sessionsLock (fun () -> liveWorkers <- liveWorkers - 1)

/// Starts a direct-source session and takes ownership of the immutable input slice.
/// All metadata/frame/terminal notifications belong to this document.
let openVideoDirect sessionId nodeId (data: byte[]) count onChanged =
    closeSession sessionId
    let container =
        if count > 0 && count <= maxDirectSourceBytes && count <= data.Length then detectContainer data count
        else None
    let worker = lock sessionsLock (fun () ->
        debugStats <- { debugStats with OpenStreamAttempts = debugStats.OpenStreamAttempts + 1; LastNodeId = nodeId }
        if decoderAvailable && container.IsSome && liveWorkers < maxDirectSessions then
            let source =
                { Closed = new CancellationTokenSource(); OnChanged = onChanged; Stream = None
                  Loop = false; WantsPlay = false
                  UseSourceCadence = externalClock; ExternallyClocked = externalClock; StepPending = false }
            let s = newSession nodeId (Some source)
            sessions.[sessionId] <- s
            liveWorkers <- liveWorkers + 1
            let decode () =
                MediaWorker.run source.Closed.Token count (fun decoder ->
                    decoder.Append(data, count)
                    decodePass s source 0L false decoder (fun () -> false))
            Some (Thread(ThreadStart(fun () -> runPlayback s source decode),
                         IsBackground = true, Name = "video-decode"))
        else
            let s = newSession nodeId None
            setError s
            sessions.[sessionId] <- s
            None)
    match worker with
    | Some thread -> thread.Start()
    | None -> signal onChanged

/// Opens a streaming MSE video session that receives incremental chunks via appendStreamChunk.
let openVideoStream sessionId nodeId onChanged =
    closeSession sessionId
    let worker = lock sessionsLock (fun () ->
        debugStats <- { debugStats with OpenStreamAttempts = debugStats.OpenStreamAttempts + 1; LastNodeId = nodeId }
        if decoderAvailable && liveWorkers < maxDirectSessions then
            let stream = { Chunks = ResizeArray(); TotalBytes = 0L }
            let source =
                { Closed = new CancellationTokenSource(); OnChanged = onChanged; Stream = Some stream
                  Loop = false; WantsPlay = false
                  UseSourceCadence = externalClock; ExternallyClocked = externalClock; StepPending = false }
            let s = newSession nodeId (Some source)
            sessions.[sessionId] <- s
            liveWorkers <- liveWorkers + 1
            Some (Thread(ThreadStart(fun () -> runPlayback s source (fun () -> decodeStream s source stream)),
                         IsBackground = true, Name = "video-stream-decode"))
        else
            let s = newSession nodeId None
            setError s
            sessions.[sessionId] <- s
            None)
    match worker with
    | Some thread -> thread.Start()
    | None -> signal onChanged

let appendStreamChunk sessionId (chunk: byte[]) =
    if not (isNull chunk) && chunk.Length > 0 then
        withSession sessionId (fun s ->
            match s.Direct with
            | Some source when not s.Removed && s.State <> ErrorState ->
                match source.Stream with
                | Some stream when stream.TotalBytes + int64 chunk.Length <= int64 maxDirectSourceBytes ->
                    stream.Chunks.Add(chunk)
                    stream.TotalBytes <- stream.TotalBytes + int64 chunk.Length
                    s.StreamBytes <- s.StreamBytes + int64 chunk.Length
                    Monitor.PulseAll(sessionsLock)
                | _ -> ()
            | _ -> ())

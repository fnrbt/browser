/// Video-only direct WebM playback. Only browser-fetched bytes cross into the helper.
module Platform.VideoDecode

open System
open System.Collections.Generic
open System.ComponentModel
open System.Diagnostics
open System.Globalization
open System.IO
open System.Runtime.InteropServices
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Rbt.Renderer

let maxDirectSourceBytes = 24 * 1024 * 1024
let private maxDirectSessions = 8
let private maxSourceEdge = 4096
let private maxSourcePixels = 4 * 1024 * 1024
let private maxOutputEdge = 1920
let private maxOutputPixels = 1920 * 1080
let private maxSeconds, framesPerSecond = 120, 24
let private usPerSecond = 1_000_000L
let private ioTimeoutMs = 5000
let private streamIoTimeoutMs = 30000

let private sourceSizeAllowed w h =
    w > 0 && w <= maxSourceEdge && h > 0 && h <= maxSourceEdge && w * h <= maxSourcePixels

let private outputSize w h =
    if max w h <= maxOutputEdge && w * h <= maxOutputPixels then w, h
    else
        let scale = min (float maxOutputEdge / float (max w h)) (sqrt (float maxOutputPixels / float (w * h)))
        max 1 (int (float w * scale)), max 1 (int (float h * scale))

type private ContainerFormat = WebM | Mp4 | MpegTs

type private VideoInfo = {
    Container: ContainerFormat
    CodecName: string
    Width: int
    Height: int
    FrameWidth: int
    FrameHeight: int
    DurationUs: int64
    HasAlpha: bool
    Rate: struct (int * int)
}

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

let private findProgram name =
    let path = Environment.GetEnvironmentVariable("PATH")
    if String.IsNullOrEmpty(path) then None
    else
        path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        |> Array.tryPick (fun dir ->
            let file = Path.Combine(dir, name)
            if Path.IsPathFullyQualified(file) && File.Exists(file) then Some file else None)

let private helpers =
    match findProgram "prlimit", findProgram "ffprobe", findProgram "ffmpeg" with
    | Some limit, Some probe, Some decode -> Some (limit, probe, decode)
    | _ -> None

let decoderAvailable = helpers.IsSome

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

/// MediaSource remains unsupported: no streaming session enters the direct-source helper.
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

let getFramebuffers () : Dictionary<int, Framebuffer> option =
    lock sessionsLock (fun () ->
        let mutable frames = None
        for s in sessions.Values do
            match s.Frame with
            | Some fb ->
                let map =
                    match frames with
                    | Some map -> map
                    | None ->
                        let map = Dictionary<int, Framebuffer>()
                        frames <- Some map
                        map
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

let private stopProcess (proc: Process) =
    try proc.Kill() with
    | :? InvalidOperationException -> () // Already exited.
    | :? Win32Exception when proc.HasExited -> ()

let private duringIoMs (deadline: CancellationTokenSource) (timeoutMs: int) action =
    deadline.CancelAfter(timeoutMs)
    try action()
    finally deadline.CancelAfter(Timeout.Infinite)

let private duringIo (deadline: CancellationTokenSource) action =
    duringIoMs deadline ioTimeoutMs action

let private containerParams = function
    | WebM -> "matroska,webm", "matroska", "vp9,vp8,av1,libdav1d,opus,vorbis"
    | Mp4 -> "mov,mp4,m4a,3gp,3g2,mj2", "mov", "h264,vp9,vp8,av1,libdav1d,hevc,aac,opus,mp3"
    | MpegTs -> "mpegts", "mpegts", "h264,hevc,aac,mp3"

let private pipeInputArgs container codecs =
    let fmtWhitelist, muxFmt, _ = containerParams container
    [ "-loglevel"; "error"; "-max_alloc"; "33554432"; "-protocol_whitelist"; "pipe"
      "-format_whitelist"; fmtWhitelist; "-codec_whitelist"; codecs
      "-probesize"; "1048576"; "-analyzeduration"; "1000000"
      "-threads"; "1"; "-max_pixels"; string maxSourcePixels; "-f"; muxFmt ]

/// The helper gets no paths from the page. The demuxer, codecs and pipe protocol are
/// pinned, and both the probe and decoder have OS-level address-space and CPU limits.
let private withHelperProcess limit executable args (close: CancellationToken) readStderr feedInput run =
    close.ThrowIfCancellationRequested()
    let info = ProcessStartInfo(limit, UseShellExecute = false, RedirectStandardInput = true,
                                RedirectStandardOutput = true, RedirectStandardError = true)
    info.Environment.Remove("FFREPORT") |> ignore
    for arg in [ "--as=805306368"; "--cpu=45"; "--nofile=64"; "--core=0"; "--"; executable ] do
        info.ArgumentList.Add(arg)
    for arg in args do info.ArgumentList.Add(arg)
    use proc = Process.Start(info)
    use deadline = new CancellationTokenSource()
    use _timedKill = deadline.Token.Register(fun () -> stopProcess proc)
    use _closeKill = close.Register(fun () -> stopProcess proc)
    let inputWriter = proc.StandardInput
    use output = proc.StandardOutput
    use errors = proc.StandardError
    let mutable discard = Task.CompletedTask
    let mutable input = Task.CompletedTask
    try
        if not readStderr then discard <- errors.BaseStream.CopyToAsync(Stream.Null)
        // ffprobe may finish before consuming all input. Its exit status and
        // stdout, not a broken stdin pipe, determine whether it succeeded.
        input <-
            Task.Run(Action(fun () ->
                // Close the owning writer, not just its borrowed BaseStream:
                // even a write that fit in .NET's buffer must deliver EOF.
                try
                    use writer = inputWriter
                    feedInput writer
                with :? IOException -> ()))
        let result = run deadline output.BaseStream errors
        if not (proc.WaitForExit(ioTimeoutMs)) || proc.ExitCode <> 0 || deadline.IsCancellationRequested then
            invalidOp "Video helper failed"
        result
    finally
        stopProcess proc
        proc.WaitForExit(ioTimeoutMs) |> ignore
        input.GetAwaiter().GetResult()
        discard.GetAwaiter().GetResult()

let private withHelper limit executable args (close: CancellationToken) (data: byte[]) count readStderr run =
    withHelperProcess limit executable args close readStderr (fun writer -> writer.BaseStream.Write(data, 0, count)) run

let private probe limit executable close container data count sourceCadence =
    let streamFields = "stream=codec_name,width,height,coded_width,coded_height"
    let fields =
        streamFields + (if sourceCadence then ",avg_frame_rate,r_frame_rate" else "") + ":stream_tags=alpha_mode:format=duration"
    let _, _, probeCodecs = containerParams container
    let args = pipeInputArgs container probeCodecs @ [ "-select_streams"; "v:0"; "-show_entries"; fields; "-of"; "json"; "pipe:0" ]
    withHelper limit executable args close data count false (fun deadline output _ ->
        let bytes = Array.zeroCreate<byte> 4096
        let mutable used = 0
        let mutable more = true
        duringIo deadline (fun () ->
            while more && used < bytes.Length do
                let n = output.Read(bytes, used, bytes.Length - used)
                more <- n > 0
                used <- used + n)
        if more then invalidOp "Excess video metadata"
        use json = JsonDocument.Parse(ReadOnlyMemory(bytes, 0, used))
        let root = json.RootElement
        let streams = root.GetProperty("streams")
        if streams.GetArrayLength() <> 1 then invalidOp "Missing video stream"
        let video = streams.[0]
        let w = video.GetProperty("width").GetInt32()
        let h = video.GetProperty("height").GetInt32()
        let cw = video.GetProperty("coded_width").GetInt32()
        let ch = video.GetProperty("coded_height").GetInt32()
        let codecName = video.GetProperty("codec_name").GetString()
        let codecSupported =
            match codecName with
            | "vp9" | "vp8" | "h264" | "av1" | "hevc" -> true
            | _ -> false
        if not codecSupported || not (sourceSizeAllowed w h && sourceSizeAllowed cw ch) then
            invalidOp $"Unsupported video stream ({codecName})"
        let durationUs =
            match root.GetProperty("format").TryGetProperty("duration") with
            | true, value ->
                match Double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture) with
                | true, seconds when Double.IsFinite(seconds) && seconds >= 0.0 && seconds <= float maxSeconds ->
                    int64 (seconds * float usPerSecond)
                | true, seconds when Double.IsFinite(seconds) -> invalidOp "Unsupported video duration"
                | _ -> 0L
            | _ -> 0L
        let rate name =
            match video.TryGetProperty(name: string) with
            | true, v ->
                let text = v.GetString()
                let slash = text.IndexOf('/')
                if slash < 0 then None
                else
                    match Int32.TryParse(text.AsSpan(0, slash)), Int32.TryParse(text.AsSpan(slash + 1)) with
                    | (true, n), (true, d) when n > 0 && d > 0 -> Some (struct (n, d))
                    | _ -> None
            | _ -> None
        let frameRate =
            if sourceCadence then rate "avg_frame_rate" |> Option.orElseWith (fun () -> rate "r_frame_rate")
            else None
        let hasAlpha =
            match video.TryGetProperty "tags" with
            | true, tags ->
                match tags.TryGetProperty "alpha_mode" with
                | true, value -> value.GetString() = "1"
                | _ -> false
            | _ -> false
        let fw, fh = outputSize w h
        { Container = container; CodecName = codecName; Width = w; Height = h; FrameWidth = fw; FrameHeight = fh
          DurationUs = durationUs; HasAlpha = hasAlpha; Rate = defaultArg frameRate (struct (0, 1)) })

let private readPixels (output: Stream) (pixels: uint32[]) =
    let bytes: Span<byte> = MemoryMarshal.AsBytes<uint32>(pixels.AsSpan())
    let mutable used = 0
    let mutable more = true
    while more && used < bytes.Length do
        let count = output.Read(bytes.Slice(used))
        more <- count > 0
        used <- used + count
    if used <> 0 && used <> bytes.Length then invalidOp "Truncated video frame"
    used > 0

/// Wait with no subprocess I/O in flight. A paused session keeps its current
/// frame and at most one upcoming frame; pipe backpressure stalls ffmpeg itself.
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

// ffmpeg writes and flushes one mux timestamp before each raw frame. Read the
// two pipes in that order, with no I/O in flight while waiting for a step.
let private readSourcePts (errors: StreamReader) =
    let line = errors.ReadLine()
    if isNull line then ValueNone
    elif line.StartsWith("1/1000000 ", StringComparison.Ordinal) then
        match Int64.TryParse(line.AsSpan(10), NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, pts -> ValueSome pts
        | _ -> invalidOp "Invalid decoded video timestamp"
    else invalidOp "Video helper did not report a microsecond timestamp"

let private buildDecodeArgs (source: DirectSource) (decodeFps: int) (media: VideoInfo) =
    let w, h = media.FrameWidth, media.FrameHeight
    let capture = source.UseSourceCadence
    let filter =
        if capture then $"scale={w}:{h},settb=AVTB,setpts=PTS-STARTPTS"
        else $"fps={decodeFps}:start_time=0,scale={w}:{h}"
    // The native VP9 decoder discards WebM's block-additional alpha. libvpx
    // decodes it; convert its straight alpha to the renderer's premultiplied BGRA.
    let codec, allowedCodecs, filter =
        match media.CodecName with
        | "vp9" when media.HasAlpha -> "libvpx-vp9", "vp9,libvpx-vp9", filter + ",format=gbrap,premultiply=inplace=1:planes=7"
        | "vp9" -> "vp9", "vp9", filter
        | "vp8" -> "vp8", "vp8", filter
        | "h264" -> "h264", "h264", filter
        | "av1" -> "libdav1d", "av1,libdav1d", filter
        | "hevc" -> "hevc", "hevc", filter
        | other -> invalidOp $"Unsupported video codec {other}"
    let infoFlag = match media.Container with MpegTs -> [] | _ -> [ "-nofind_stream_info" ]
    [ "-nostdin"; "-xerror"; "-filter_threads"; "1" ] @ pipeInputArgs media.Container allowedCodecs @
    [ "-noautorotate" ] @ infoFlag @
    [ "-an"; "-c:v"; codec; "-i"; "pipe:0"
      "-map"; "0:v:0"; "-an"; "-sn"; "-dn"
      "-map_metadata"; "-1"; "-vf"; filter; "-t"; string maxSeconds ] @
    (if capture then [ "-fps_mode"; "passthrough"; "-enc_time_base"; "1:1000000"
                       "-stats_mux_pre"; "pipe:2"; "-stats_mux_pre_fmt"; "{tb} {pts}" ] else []) @
    [ "-threads"; "1"; "-pix_fmt"; "bgra"; "-c:v"; "rawvideo"; "-f"; "rawvideo"; "pipe:1" ]

let private readDecodeFrames (decodeFps: int) (s: VideoSession) (source: DirectSource) (media: VideoInfo) (ptsOffsetUs: int64) (isContinuation: bool) (deadline: CancellationTokenSource) (output: Stream) (errors: StreamReader) =
    let w, h = media.FrameWidth, media.FrameHeight
    let capture = source.UseSourceCadence
    let mutable next = 0
    let mutable more = true
    let mutable lastPts = 0L
    let mutable lastInterval = 0L
    while more && (capture || next < maxSeconds * decodeFps) do
        source.Closed.Token.ThrowIfCancellationRequested()
        let timeoutMs =
            if source.Stream.IsSome && not s.StreamDone then streamIoTimeoutMs else ioTimeoutMs
        let decoded = duringIoMs deadline timeoutMs (fun () ->
            let pts =
                if capture then readSourcePts errors
                else ValueSome (int64 next * usPerSecond / int64 decodeFps)
            match pts with
            | ValueSome rawPtsUs ->
                if rawPtsUs < lastPts || rawPtsUs >= int64 maxSeconds * usPerSecond then
                    invalidOp "Invalid decoded video timestamp"
                let pixels = GC.AllocateUninitializedArray<uint32>(w * h)
                if readPixels output pixels then ValueSome (struct (rawPtsUs, pixels))
                elif capture then invalidOp "Missing decoded video pixels"
                else ValueNone
            | ValueNone -> ValueNone)
        more <- decoded.IsSome
        match decoded with
        | ValueNone -> ()
        | ValueSome (struct (rawPtsUs, pixels)) ->
            if next > 0 then lastInterval <- rawPtsUs - lastPts
            lastPts <- rawPtsUs
            let ptsUs = ptsOffsetUs + rawPtsUs
            let published = lock sessionsLock (fun () ->
                let first = s.Frame.IsNone
                // Initial preload is free; continuations and later frames follow the clock.
                if s.Removed || (not first && (isContinuation || next <> 0 || source.ExternallyClocked) && not (waitUntil s source ptsUs)) then false
                else
                    if next = 0 then
                        s.Width <- media.Width
                        s.Height <- media.Height
                        if not isContinuation then
                            s.DurationUs <-
                                if source.Stream.IsSome then max s.DurationUs media.DurationUs
                                else media.DurationUs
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
                    s.Rate <- media.Rate
                    s.Frame <- Some (Framebuffer.ofArray pixels w h)
                    debugStats <- {
                        debugStats with StreamMetadata = debugStats.StreamMetadata + (if first then 1 else 0)
                                        DecodeFrames = debugStats.DecodeFrames + 1
                                        LastWidth = w; LastHeight = h; LastNodeId = s.NodeId; LastPtsUs = ptsUs }
                    Monitor.PulseAll(sessionsLock)
                    true)
            if published then signal source.OnChanged
            else source.Closed.Token.ThrowIfCancellationRequested()
            next <- next + 1
    if next = 0 then invalidOp "Missing video frames"
    let passDurationUs =
        if capture then
            let struct (n, d) = media.Rate
            let interval = if lastInterval > 0L then lastInterval elif n > 0 then usPerSecond * int64 d / int64 n else 1L
            lastPts + interval
        else int64 next * usPerSecond / int64 decodeFps
    ptsOffsetUs + passDurationUs

let private decodePass limit executable (s: VideoSession) (source: DirectSource) data count (media: VideoInfo) =
    let fps = lock sessionsLock decodeCadenceFps
    let args = buildDecodeArgs source fps media
    withHelper limit executable args source.Closed.Token data count source.UseSourceCadence (readDecodeFrames fps s source media 0L false)

let private concatChunks (chunks: byte[][]) =
    let total = chunks |> Array.sumBy Array.length
    let buf = Array.zeroCreate<byte> total
    let mutable off = 0
    for c in chunks do
        if c.Length > 0 then
            Array.Copy(c, 0, buf, off, c.Length)
            off <- off + c.Length
    buf

let private mp4BoxFlags (buf: byte[]) =
    let mutable off = 0
    let mutable seenMoov = false
    let mutable seenMedia = false
    while off + 8 <= buf.Length && not (seenMoov && seenMedia) do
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
            if b4 = byte 'm' && b5 = byte 'o' && b6 = byte 'o' && b7 = byte 'v' then seenMoov <- true
            elif (b4 = byte 'm' && b5 = byte 'o' && b6 = byte 'o' && b7 = byte 'f')
                 || (b4 = byte 'm' && b5 = byte 'd' && b6 = byte 'a' && b7 = byte 't') then seenMedia <- true
            off <- off + boxLen
    struct (seenMoov, seenMedia)

let private mp4Probeable (buf: byte[]) =
    let struct (seenMoov, seenMedia) = mp4BoxFlags buf
    seenMoov && seenMedia

let private mp4ChunkHasMediaBox (buf: byte[]) =
    let struct (_, seenMedia) = mp4BoxFlags buf
    seenMedia

let private webmHasCluster (buf: byte[]) =
    let mutable found = false
    let mutable i = 0
    let limit = buf.Length - 4
    while i <= limit && not found do
        if buf.[i] = 0x1Fuy && buf.[i + 1] = 0x43uy && buf.[i + 2] = 0xB6uy && buf.[i + 3] = 0x75uy then
            found <- true
        i <- i + 1
    found

let private mp4ChunkTagIs (chunk: byte[]) (tag: string) =
    chunk.Length >= 8
    && chunk.[4] = byte tag.[0] && chunk.[5] = byte tag.[1]
    && chunk.[6] = byte tag.[2] && chunk.[7] = byte tag.[3]

let private isStreamInitChunk container seenMedia (chunk: byte[]) =
    match container with
    | Mp4 -> mp4ChunkTagIs chunk "ftyp" || (seenMedia && mp4ChunkTagIs chunk "moov")
    | WebM -> isWebM chunk chunk.Length
    | MpegTs -> false

let private chunkHasMedia container (chunk: byte[]) =
    match container with
    | Mp4 -> mp4ChunkHasMediaBox chunk
    | WebM -> webmHasCluster chunk
    | MpegTs -> chunk.Length > 0

let private decodeStreamPass limit executable (s: VideoSession) (source: DirectSource) (stream: StreamBuffer) container (media: VideoInfo) startIdx ptsOffsetUs isContinuation =
    let fps = lock sessionsLock decodeCadenceFps
    let args = buildDecodeArgs source fps media
    let mutable nextInitIdx : int option = None
    let feedInput (writer: StreamWriter) =
        let mutable sent = startIdx
        let mutable seenMedia = false
        let mutable running = true
        while running do
            let nextChunk = lock sessionsLock (fun () ->
                while not s.Removed && not source.Closed.IsCancellationRequested && sent >= stream.Chunks.Count && not s.StreamDone do
                    Monitor.Wait(sessionsLock) |> ignore
                if s.Removed || source.Closed.IsCancellationRequested then None
                elif sent < stream.Chunks.Count then
                    let chunk = stream.Chunks.[sent]
                    if sent > startIdx && isStreamInitChunk container seenMedia chunk then
                        nextInitIdx <- Some sent
                        None
                    else
                        if chunkHasMedia container chunk then seenMedia <- true
                        sent <- sent + 1
                        Some chunk
                else None)
            match nextChunk with
            | Some chunk ->
                writer.BaseStream.Write(chunk, 0, chunk.Length)
                writer.BaseStream.Flush()
            | None -> running <- false
    let decodedEndUs =
        withHelperProcess limit executable args source.Closed.Token source.UseSourceCadence feedInput (readDecodeFrames fps s source media ptsOffsetUs isContinuation)
    struct (decodedEndUs, nextInitIdx)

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

let private runDirect limit prober decoder (s: VideoSession) (source: DirectSource) container data count =
    try
        try
            let media = probe limit prober source.Closed.Token container data count source.UseSourceCadence
            let mutable replay = true
            while replay do
                let decodedUs = decodePass limit decoder s source data count media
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

let private tryPrepareStreamSegment (chunks: byte[][]) (segmentStartIdx: int) (doneFlag: bool) =
    if segmentStartIdx >= chunks.Length then
        if doneFlag then Choice1Of3 None else Choice2Of3 false
    else
        let firstBuf = chunks.[segmentStartIdx]
        let detected =
            match detectContainer firstBuf firstBuf.Length with
            | Some c -> Some c
            | None ->
                let merged = concatChunks chunks.[segmentStartIdx..]
                match detectContainer merged merged.Length with
                | None when doneFlag || merged.Length >= 377 -> invalidOp "Unsupported stream container"
                | c -> c
        match detected with
        | None -> Choice2Of3 false
        | Some container ->
            let mutable seenMedia = chunkHasMedia container firstBuf
            let mutable endIdx = chunks.Length
            let mutable i = segmentStartIdx + 1
            while i < chunks.Length && endIdx = chunks.Length do
                if isStreamInitChunk container seenMedia chunks.[i] then endIdx <- i
                else
                    if chunkHasMedia container chunks.[i] then seenMedia <- true
                    i <- i + 1
            let buf = concatChunks chunks.[segmentStartIdx .. endIdx - 1]
            let hasMedia =
                match container with
                | Mp4 -> mp4Probeable buf
                | WebM -> webmHasCluster buf
                | MpegTs -> buf.Length >= 1880
            if endIdx < chunks.Length && not hasMedia then Choice3Of3 endIdx
            elif hasMedia then Choice1Of3 (Some (container, buf))
            elif doneFlag then Choice1Of3 None
            else Choice2Of3 false

let private runStream limit prober decoder (s: VideoSession) (source: DirectSource) (stream: StreamBuffer) =
    try
        try
            let mutable segmentStartIdx = 0
            let mutable ptsOffsetUs = 0L
            let mutable isContinuation = false
            let mutable lastEndedUs = 0L
            let mutable replay = true
            while replay && not s.Removed && not source.Closed.IsCancellationRequested do
                let mutable probeReady = None
                while probeReady.IsNone && not s.Removed && not source.Closed.IsCancellationRequested do
                    let snapshot = lock sessionsLock (fun () ->
                        while not s.Removed && not source.Closed.IsCancellationRequested && segmentStartIdx >= stream.Chunks.Count && not s.StreamDone do
                            Monitor.Wait(sessionsLock) |> ignore
                        if s.Removed || source.Closed.IsCancellationRequested then None
                        elif segmentStartIdx >= stream.Chunks.Count && s.StreamDone then Some ([||], true)
                        else Some (stream.Chunks.ToArray(), s.StreamDone))
                    match snapshot with
                    | None -> probeReady <- Some None
                    | Some (chunks, doneFlag) ->
                        match tryPrepareStreamSegment chunks segmentStartIdx doneFlag with
                        | Choice1Of3 ready -> probeReady <- Some ready
                        | Choice3Of3 nextStart -> segmentStartIdx <- nextStart
                        | Choice2Of3 _ ->
                            lock sessionsLock (fun () ->
                                if not s.Removed && not source.Closed.IsCancellationRequested && stream.Chunks.Count = chunks.Length && s.StreamDone = doneFlag then
                                    Monitor.Wait(sessionsLock) |> ignore)
                match probeReady with
                | Some (Some (container, probeBuf)) ->
                    let media = probe limit prober source.Closed.Token container probeBuf probeBuf.Length source.UseSourceCadence
                    let struct (decodedUs, nextInitIdx) = decodeStreamPass limit decoder s source stream container media segmentStartIdx ptsOffsetUs isContinuation
                    lastEndedUs <- decodedUs
                    match nextInitIdx with
                    | Some nextIdx ->
                        segmentStartIdx <- nextIdx
                        ptsOffsetUs <- decodedUs
                        isContinuation <- true
                    | None ->
                        replay <- finishPlaybackLoop s source decodedUs
                        if replay then
                            segmentStartIdx <- 0
                            ptsOffsetUs <- 0L
                            isContinuation <- false
                | _ ->
                    if isContinuation then
                        replay <- finishPlaybackLoop s source lastEndedUs
                        if replay then
                            segmentStartIdx <- 0
                            ptsOffsetUs <- 0L
                            isContinuation <- false
                    else
                        replay <- false
        with ex ->
            let failed = lock sessionsLock (fun () ->
                if s.Removed then false
                else
                    setError s
                    true)
            if failed then
                eprintfn "[video] stream decode failed: %s" ex.Message
                signal source.OnChanged
    finally
        lock sessionsLock (fun () -> liveWorkers <- liveWorkers - 1)

/// Starts a direct-source session and takes ownership of the immutable input slice
/// (no copy). All metadata/frame/terminal notifications belong to this document.
let openVideoDirect sessionId nodeId (data: byte[]) count onChanged =
    closeSession sessionId
    let container =
        if count > 0 && count <= maxDirectSourceBytes && count <= data.Length then detectContainer data count
        else None
    let worker = lock sessionsLock (fun () ->
        debugStats <- { debugStats with OpenStreamAttempts = debugStats.OpenStreamAttempts + 1; LastNodeId = nodeId }
        match helpers, container with
        | Some (limit, prober, decoder), Some fmt when liveWorkers < maxDirectSessions ->
            let source =
                { Closed = new CancellationTokenSource(); OnChanged = onChanged; Stream = None
                  Loop = false; WantsPlay = false
                  UseSourceCadence = externalClock; ExternallyClocked = externalClock; StepPending = false }
            let s = newSession nodeId (Some source)
            sessions.[sessionId] <- s
            liveWorkers <- liveWorkers + 1
            Some (Thread(ThreadStart(fun () -> runDirect limit prober decoder s source fmt data count),
                         IsBackground = true, Name = "video-decode"))
        | _ ->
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
        match helpers with
        | Some (limit, prober, decoder) when liveWorkers < maxDirectSessions ->
            let stream = { Chunks = ResizeArray(); TotalBytes = 0L }
            let source =
                { Closed = new CancellationTokenSource(); OnChanged = onChanged; Stream = Some stream
                  Loop = false; WantsPlay = false
                  UseSourceCadence = externalClock; ExternallyClocked = externalClock; StepPending = false }
            let s = newSession nodeId (Some source)
            sessions.[sessionId] <- s
            liveWorkers <- liveWorkers + 1
            Some (Thread(ThreadStart(fun () -> runStream limit prober decoder s source stream),
                         IsBackground = true, Name = "video-stream-decode"))
        | _ ->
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

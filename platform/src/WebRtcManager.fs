module Platform.WebRtcManager

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Net
open System.Text
open System.Threading
open Rbt.Stdlib
open Rbt.Renderer
open Rbt.WebRtc
open Rbt.WebRtc.Ice
open Rbt.WebRtc.Turn
open Rbt.WebRtc.Sdp
open Rbt.WebRtc.Sctp
open Rbt.WebRtc.Rtp
open Rbt.WebRtc.Peer

// ============================================================================
// RTC event types (backward compatible + rich JSON envelope)
// ============================================================================

type RtcEventKind =
    | RtcIceCandidate of candidate: string * sdpMid: string * sdpMLineIndex: int
    | RtcConnectionStateChange of state: string
    | RtcIceConnectionStateChange of state: string
    | RtcDataChannelOpen of dcId: int * label: string
    | RtcDataChannelMessage of dcId: int * data: string * isBinary: bool
    | RtcDataChannelClose of dcId: int
    | RtcTrack of kind: string * trackId: string * streamId: string
    | RtcError of message: string
    | RtcJsonEvent of json: string

// ============================================================================
// SDP parsing helper (kept for EngineVmTests + legacy callers)
// ============================================================================

module Sdp =
    type ParsedAnswer = {
        IceUfrag: string
        IcePwd: string
        Fingerprint: string
        SetupRole: string
        Candidates: (string * int) list
        AudioPTs: Set<byte>
        VideoPTs: Set<byte>
    }

    let parseAnswer (sdp: string) : ParsedAnswer =
        let lines = sdp.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
        let mutable ufrag = ""
        let mutable pwd = ""
        let mutable fp = ""
        let mutable setup = "passive"
        let mutable candidates = []
        let mutable audioPTs = Set.empty<byte>
        let mutable videoPTs = Set.empty<byte>
        let mutable currentMediaKind = ""

        for line in lines do
            if line.StartsWith("m=audio", StringComparison.Ordinal) then
                currentMediaKind <- "audio"
            elif line.StartsWith("m=video", StringComparison.Ordinal) then
                currentMediaKind <- "video"
            elif line.StartsWith("m=application", StringComparison.Ordinal) then
                currentMediaKind <- "application"
            elif line.StartsWith("a=ice-ufrag:", StringComparison.Ordinal) then
                ufrag <- line.[12..]
            elif line.StartsWith("a=ice-pwd:", StringComparison.Ordinal) then
                pwd <- line.[10..]
            elif line.StartsWith("a=fingerprint:", StringComparison.Ordinal) then
                fp <- line.[14..]
            elif line.StartsWith("a=setup:", StringComparison.Ordinal) then
                setup <- line.[8..]
            elif line.StartsWith("a=candidate:", StringComparison.Ordinal) then
                let parts = line.[12..].Split(' ')
                if parts.Length >= 6 then
                    match Int32.TryParse(parts.[5]) with
                    | true, port -> candidates <- (parts.[4], port) :: candidates
                    | _ -> ()
            elif line.StartsWith("a=rtpmap:", StringComparison.Ordinal) then
                let parts = line.[9..].Split(' ')
                if parts.Length >= 1 then
                    match Byte.TryParse(parts.[0]) with
                    | true, pt ->
                        match currentMediaKind with
                        | "audio" -> audioPTs <- Set.add pt audioPTs
                        | "video" -> videoPTs <- Set.add pt videoPTs
                        | _ -> ()
                    | _ -> ()

        { IceUfrag = ufrag; IcePwd = pwd; Fingerprint = fp; SetupRole = setup
          Candidates = List.rev candidates; AudioPTs = audioPTs; VideoPTs = videoPTs }

// ============================================================================
// ICE configuration parsing
// ============================================================================

type private ParsedIceConfig = {
    StunServers: IPEndPoint list
    TurnServers: TurnServerConfig list
}

let private parseIceUrl (url: string) (username: string) (credential: string) (accStun: ResizeArray<IPEndPoint>) (accTurn: ResizeArray<TurnServerConfig>) =
    if not (String.IsNullOrWhiteSpace url) then
        let trimmed = url.Trim()
        let isTurn = trimmed.StartsWith("turn:", StringComparison.OrdinalIgnoreCase)
        let isTurns = trimmed.StartsWith("turns:", StringComparison.OrdinalIgnoreCase)
        let isStun = trimmed.StartsWith("stun:", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("stuns:", StringComparison.OrdinalIgnoreCase)
        if isTurn || isTurns || isStun then
            let colonIdx = trimmed.IndexOf(':')
            let rest = trimmed.[colonIdx + 1..]
            let qIdx = rest.IndexOf('?')
            let hostPort = if qIdx >= 0 then rest.[..qIdx - 1] else rest
            let host, port =
                if hostPort.StartsWith("[", StringComparison.Ordinal) then
                    let rb = hostPort.IndexOf(']')
                    if rb > 0 then
                        let h = hostPort.[1..rb - 1]
                        let p =
                            if rb + 2 <= hostPort.Length && hostPort.[rb + 1] = ':' then
                                match Int32.TryParse(hostPort.[rb + 2..]) with true, v -> v | _ -> 3478
                            else 3478
                        h, p
                    else hostPort, 3478
                else
                    let lastColon = hostPort.LastIndexOf(':')
                    if lastColon > 0 then
                        let p = match Int32.TryParse(hostPort.[lastColon + 1..]) with true, v -> v | _ -> (if isTurns then 5349 else 3478)
                        hostPort.[..lastColon - 1], p
                    else
                        hostPort, (if isTurns then 5349 else 3478)
            try
                let addrs = Dns.GetHostAddresses(host)
                if addrs.Length > 0 then
                    let ep = IPEndPoint(addrs.[0], port)
                    if isTurn || isTurns then
                        accTurn.Add({ Endpoint = ep; Username = username; Password = credential; IsTls = isTurns })
                    else
                        accStun.Add(ep)
            with _ -> ()

let private parseIceServersFromStrings (entries: string list) : ParsedIceConfig =
    let stuns = ResizeArray<IPEndPoint>()
    let turns = ResizeArray<TurnServerConfig>()
    for entry in entries do
        if not (String.IsNullOrWhiteSpace entry) then
            let t = entry.Trim()
            if t.StartsWith("{", StringComparison.Ordinal) || t.StartsWith("[", StringComparison.Ordinal) then
                match Json.parse t with
                | Ok root ->
                    let handleObj (el: Json.JsonValue) =
                        match el with
                        | Json.Object _ ->
                            let user = Json.tryProp "username" el |> Option.bind Json.tryString |> Option.defaultValue ""
                            let cred = Json.tryProp "credential" el |> Option.bind Json.tryString |> Option.defaultValue ""
                            match Json.tryProp "urls" el with
                            | Some (Json.String s) -> parseIceUrl s user cred stuns turns
                            | Some (Json.Array arr) ->
                                for u in arr do
                                    match u with
                                    | Json.String s -> parseIceUrl s user cred stuns turns
                                    | _ -> ()
                            | _ -> ()
                        | _ -> ()
                    match root with
                    | Json.Object _ -> handleObj root
                    | Json.Array arr ->
                        for item in arr do
                            match item with
                            | Json.String s -> parseIceUrl s "" "" stuns turns
                            | _ -> handleObj item
                    | _ -> ()
                | Error _ -> ()
            else
                parseIceUrl t "" "" stuns turns
    { StunServers = List.ofSeq stuns; TurnServers = List.ofSeq turns }

// ============================================================================
// Track / Media State
// ============================================================================

type private RemoteTrackMedia = {
    TrackId: string
    StreamId: string
    Mid: string
    Kind: string
    mutable VideoSessionId: int
    mutable VideoNodeId: int
    AudioTrack: Platform.LiveAudioEngine.MixerTrack option
    AudioDecoder: Platform.LiveAudioEngine.OpusDecoder option
}

type private LocalCaptureTrack = {
    TrackId: string
    StreamId: string
    Kind: string // "video" | "audio"
    DeviceId: string
    Width: int
    Height: int
    Fps: int
    Synthetic: bool
    Screen: bool
    mutable Enabled: bool
    mutable Stopped: bool
    mutable PreviewVideoSessionId: int
    mutable PreviewNodeId: int
    AttachedPeers: ConcurrentDictionary<int, (BidirectionalPeer * string * Platform.LiveVideoCodec.VideoCodec)> // pcId -> (peer, mid, codec)
    VideoEncoders: ConcurrentDictionary<int, Platform.LiveVideoCodec.LiveVideoEncoder> // pcId -> encoder
    mutable Worker: Thread option
    mutable Camera: Platform.MediaCapture.V4l2CameraCapture option
    mutable Mic: Platform.LiveAudioEngine.MicrophoneCapture option
    mutable AudioEncoder: Platform.LiveAudioEngine.OpusEncoder option
}

type private PeerRecord = {
    Id: int
    Peer: BidirectionalPeer
    mutable DefaultVideoNodeId: int
    RemoteByMid: ConcurrentDictionary<string, RemoteTrackMedia>
    DataChannelLabels: ConcurrentDictionary<uint16, string>
    Sync: obj
}

// ============================================================================
// Helpers for enum/json serialization
// ============================================================================

let private connectionStateStr = function
    | PeerConnectionState.New -> "new"
    | PeerConnectionState.Connecting -> "connecting"
    | PeerConnectionState.Connected -> "connected"
    | PeerConnectionState.Disconnected -> "disconnected"
    | PeerConnectionState.Failed -> "failed"
    | PeerConnectionState.Closed -> "closed"

let private iceStateStr = function
    | IceState.New -> "new"
    | IceState.Gathering -> "new"
    | IceState.Checking -> "checking"
    | IceState.Connected -> "connected"
    | IceState.Failed -> "failed"
    | IceState.Closed -> "closed"

let private iceGatheringStr = function
    | IceGatheringState.New -> "new"
    | IceGatheringState.Gathering -> "gathering"
    | IceGatheringState.Complete -> "complete"

let private signalingStateStr = function
    | SignalingState.Stable -> "stable"
    | SignalingState.HaveLocalOffer -> "have-local-offer"
    | SignalingState.HaveRemoteOffer -> "have-remote-offer"
    | SignalingState.HaveLocalPrAnswer -> "have-local-pranswer"
    | SignalingState.HaveRemotePrAnswer -> "have-remote-pranswer"
    | SignalingState.Closed -> "closed"

let private parseSdpType (s: string) =
    match (if isNull s then "" else s.Trim().ToLowerInvariant()) with
    | "offer" -> Ok Offer
    | "answer" -> Ok Answer
    | "pranswer" -> Ok PrAnswer
    | "rollback" -> Ok Rollback
    | other -> Error $"Unknown SDP type '{other}'"

let private parseDirection (s: string) =
    match (if isNull s then "" else s.Trim().ToLowerInvariant()) with
    | "sendonly" -> SendOnly
    | "recvonly" -> RecvOnly
    | "inactive" -> Inactive
    | _ -> SendRecv

let private parseMediaKind (s: string) =
    match (if isNull s then "" else s.Trim().ToLowerInvariant()) with
    | "audio" -> MediaKind.Audio
    | "application" -> MediaKind.Application
    | _ -> MediaKind.Video

let private sdpTypeStr = function
    | Offer -> "offer"
    | Answer -> "answer"
    | PrAnswer -> "pranswer"
    | Rollback -> "rollback"

let private jObj fields = Json.stringify (Json.Object fields)
let private jStr (s: string) = if isNull s then Json.Null else Json.String s
let private jInt (n: int) = Json.Number (float n)
let private jNum (n: float) = Json.Number n
let private jBool (b: bool) = Json.Bool b
let private jStrArr (xs: string[]) = Json.Array [ for s in xs -> jStr s ]

let private tryGetProp (el: Json.JsonValue) (name: string) =
    Json.tryProp name el

let private tryGetString (el: Json.JsonValue) (name: string) =
    Json.tryProp name el |> Option.bind Json.tryString

let private tryGetBool (el: Json.JsonValue) (name: string) =
    Json.tryProp name el |> Option.bind Json.tryBool

let private tryGetInt (el: Json.JsonValue) (name: string) =
    Json.tryProp name el |> Option.bind Json.tryInt

let private tryGetStringList (el: Json.JsonValue) (name: string) =
    Json.tryProp name el
    |> Option.bind Json.tryStringList
    |> Option.defaultValue []

// ============================================================================
// Session
// ============================================================================

let private eventBytes = function
    | RtcIceCandidate(candidate, mid, _) -> 32L + int64 (candidate.Length + mid.Length) * 2L
    | RtcConnectionStateChange s | RtcIceConnectionStateChange s | RtcError s | RtcJsonEvent s ->
        32L + int64 (if isNull s then 0 else s.Length) * 2L
    | RtcDataChannelOpen(_, label) | RtcDataChannelMessage(_, label, _) ->
        32L + int64 (if isNull label then 0 else label.Length) * 2L
    | RtcDataChannelClose _ -> 32L
    | RtcTrack(k, t, s) -> 32L + int64 (k.Length + t.Length + s.Length) * 2L

let private toJsonEvent (pcId: int) (kind: RtcEventKind) : string option =
    match kind with
    | RtcJsonEvent j -> Some j
    | RtcIceCandidate(cand, mid, idx) ->
        Some (jObj [ "pcId", jInt pcId; "kind", jStr "icecandidate"; "candidate", jStr cand; "sdpMid", jStr mid; "sdpMLineIndex", jInt idx ])
    | RtcConnectionStateChange st ->
        Some (jObj [ "pcId", jInt pcId; "kind", jStr "connectionstatechange"; "state", jStr st ])
    | RtcIceConnectionStateChange st ->
        Some (jObj [ "pcId", jInt pcId; "kind", jStr "iceconnectionstatechange"; "state", jStr st ])
    | RtcDataChannelOpen(dcId, label) ->
        Some (jObj [ "pcId", jInt pcId; "kind", jStr "datachannel"; "dcId", jInt dcId; "label", jStr label; "protocol", jStr "" ])
    | RtcDataChannelMessage(dcId, data, isBinary) ->
        Some (jObj [ "pcId", jInt pcId; "kind", jStr "dcmessage"; "dcId", jInt dcId; "data", jStr data; "isBinary", jBool isBinary ])
    | RtcDataChannelClose dcId ->
        Some (jObj [ "pcId", jInt pcId; "kind", jStr "dcclose"; "dcId", jInt dcId ])
    | RtcTrack(k, trackId, streamId) ->
        Some (jObj [ "pcId", jInt pcId; "kind", jStr "track"; "mediaKind", jStr k; "mid", jStr "0"; "trackId", jStr trackId; "streamIds", jStrArr [| streamId |] ])
    | RtcError msg ->
        Some (jObj [ "pcId", jInt pcId; "kind", jStr "error"; "message", jStr msg ])

let serializeEventToJson (pcId: int) (kind: RtcEventKind) : string option =
    toJsonEvent pcId kind

type Session(?onReady: unit -> unit) =
    let peers = ConcurrentDictionary<int, PeerRecord>()
    let trackVideoBindings = ConcurrentDictionary<string, int>() // trackId -> videoSessionId
    let trackNodeBindings = ConcurrentDictionary<string, int>()  // trackId -> dom nodeId (even if registered before first frame)
    let localTracks = ConcurrentDictionary<string, LocalCaptureTrack>()
    let audioMixerLock = obj()
    let mutable audioMixer : Platform.LiveAudioEngine.AudioMixer option = None
    let rtcEvents = Queue<int * RtcEventKind>()
    let mutable nextPcId = 0
    let mutable nextLocalId = 0
    let mutable disposed = false
    let mutable failed = false
    let mutable queuedBytes = 0L
    let eventLock = obj()

    let notify () =
        match onReady with
        | Some cb -> try cb() with _ -> ()
        | None -> ()

    let getOrStartMixer () =
        lock audioMixerLock (fun () ->
            match audioMixer with
            | Some m -> m
            | None ->
                let m = new Platform.LiveAudioEngine.AudioMixer()
                m.StartPlayback()
                audioMixer <- Some m
                m)

    let enqueue pcId kind requireLive =
        let mutable victims : PeerRecord[] = [||]
        let added =
            lock eventLock (fun () ->
                if disposed || failed || (requireLive && not (peers.ContainsKey pcId)) then false
                else
                    let size = eventBytes kind
                    if rtcEvents.Count < 64 && size <= 16L * 1024L * 1024L - queuedBytes then
                        rtcEvents.Enqueue((pcId, kind))
                        queuedBytes <- queuedBytes + size
                    else
                        failed <- true
                        victims <- peers.Values |> Seq.toArray
                        peers.Clear()
                        rtcEvents.Clear()
                        queuedBytes <- 0L
                        let err = RtcError "RTC event queue capacity exceeded; document RTC session closed"
                        for p in victims do
                            rtcEvents.Enqueue((p.Id, err))
                            queuedBytes <- queuedBytes + eventBytes err
                        if victims.Length < 64 && not (victims |> Array.exists (fun p -> p.Id = pcId)) then
                            rtcEvents.Enqueue((pcId, err))
                            queuedBytes <- queuedBytes + eventBytes err
                    true)
        for p in victims do
            try (p.Peer :> IDisposable).Dispose() with _ -> ()
        if added then notify()

    let stopLocalTrack (t: LocalCaptureTrack) =
        t.Stopped <- true
        t.Enabled <- false
        match t.Camera with
        | Some c -> try (c :> IDisposable).Dispose() with _ -> ()
        | None -> ()
        t.Camera <- None
        match t.Mic with
        | Some m -> try (m :> IDisposable).Dispose() with _ -> ()
        | None -> ()
        t.Mic <- None
        match t.Worker with
        | Some th -> try th.Join(400) |> ignore with _ -> ()
        | None -> ()
        t.Worker <- None
        for kv in t.VideoEncoders do
            try (kv.Value :> IDisposable).Dispose() with _ -> ()
        t.VideoEncoders.Clear()
        match t.AudioEncoder with
        | Some enc -> try (enc :> IDisposable).Dispose() with _ -> ()
        | None -> ()
        t.AudioEncoder <- None
        if t.PreviewVideoSessionId > 0 then
            Platform.VideoDecode.closeSession t.PreviewVideoSessionId
            t.PreviewVideoSessionId <- 0
        t.AttachedPeers.Clear()

    let closePeerInternal (pcId: int) (emitClosedEvent: bool) =
        match peers.TryRemove(pcId) with
        | true, recd ->
            for kv in localTracks do
                kv.Value.AttachedPeers.TryRemove(pcId) |> ignore
                match kv.Value.VideoEncoders.TryRemove(pcId) with
                | true, enc -> try (enc :> IDisposable).Dispose() with _ -> ()
                | _ -> ()
            for kv in recd.RemoteByMid do
                let rt = kv.Value
                if rt.VideoSessionId > 0 then
                    Platform.VideoDecode.closeSession rt.VideoSessionId
                    trackVideoBindings.TryRemove(rt.TrackId) |> ignore
                match rt.AudioTrack with
                | Some tr -> lock audioMixerLock (fun () -> audioMixer |> Option.iter (fun m -> m.RemoveTrack(tr.Id) |> ignore))
                | None -> ()
                match rt.AudioDecoder with
                | Some dec -> try (dec :> IDisposable).Dispose() with _ -> ()
                | None -> ()
            try (recd.Peer :> IDisposable).Dispose() with _ -> ()
            if emitClosedEvent then
                enqueue pcId (RtcConnectionStateChange "closed") false
        | _ -> ()

    let wirePeerCallbacks (recd: PeerRecord) =
        let pcId = recd.Id
        let peer = recd.Peer

        peer.OnIceCandidate <- fun (candSdp, mid) ->
            enqueue pcId (RtcJsonEvent (jObj [ "pcId", jInt pcId; "kind", jStr "icecandidate"; "candidate", jStr candSdp; "sdpMid", jStr mid; "sdpMLineIndex", jInt 0 ])) true

        peer.OnConnectionStateChange <- fun st ->
            enqueue pcId (RtcJsonEvent (jObj [ "pcId", jInt pcId; "kind", jStr "connectionstatechange"; "state", jStr (connectionStateStr st) ])) true

        peer.OnIceConnectionStateChange <- fun st ->
            enqueue pcId (RtcJsonEvent (jObj [ "pcId", jInt pcId; "kind", jStr "iceconnectionstatechange"; "state", jStr (iceStateStr st) ])) true

        peer.OnIceGatheringStateChange <- fun st ->
            enqueue pcId (RtcJsonEvent (jObj [ "pcId", jInt pcId; "kind", jStr "icegatheringstatechange"; "state", jStr (iceGatheringStr st) ])) true

        peer.OnSignalingStateChange <- fun st ->
            enqueue pcId (RtcJsonEvent (jObj [ "pcId", jInt pcId; "kind", jStr "signalingstatechange"; "state", jStr (signalingStateStr st) ])) true

        peer.OnNegotiationNeeded <- fun () ->
            enqueue pcId (RtcJsonEvent (jObj [ "pcId", jInt pcId; "kind", jStr "negotiationneeded" ])) true

        peer.OnDataChannelOpen <- fun (dcId, label, proto) ->
            recd.DataChannelLabels.[dcId] <- label
            enqueue pcId (RtcJsonEvent (jObj [ "pcId", jInt pcId; "kind", jStr "datachannel"; "dcId", jInt (int dcId); "label", jStr label; "protocol", jStr proto ])) true

        peer.OnDataChannelMessage <- fun (dcId, data, isBinary) ->
            let payload =
                if isBinary then Convert.ToBase64String(data)
                else Encoding.UTF8.GetString(data)
            enqueue pcId (RtcJsonEvent (jObj [ "pcId", jInt pcId; "kind", jStr "dcmessage"; "dcId", jInt (int dcId); "data", jStr payload; "isBinary", jBool isBinary ])) true

        peer.OnDataChannelClose <- fun dcId ->
            enqueue pcId (RtcJsonEvent (jObj [ "pcId", jInt pcId; "kind", jStr "dcclose"; "dcId", jInt (int dcId) ])) true

        peer.OnTrack <- fun transceiver ->
            let mid = transceiver.Mid |> Option.defaultValue "0"
            let kindStr = match transceiver.Kind with MediaKind.Audio -> "audio" | _ -> "video"
            let trackId = transceiver.RemoteTrackId |> Option.defaultValue $"remote-{pcId}-{mid}"
            let streamIds =
                if List.isEmpty transceiver.RemoteStreamIds then [| $"stream-{pcId}-{mid}" |]
                else List.toArray transceiver.RemoteStreamIds
            lock recd.Sync (fun () ->
                if not (recd.RemoteByMid.ContainsKey mid) then
                    let nodeId =
                        match trackNodeBindings.TryGetValue(trackId) with
                        | true, n -> n
                        | _ -> recd.DefaultVideoNodeId
                    let vsid =
                        if kindStr = "video" then
                            let sid = Platform.VideoDecode.allocateSessionId()
                            Platform.VideoDecode.openVideoWebRtc sid nodeId
                            trackVideoBindings.[trackId] <- sid
                            sid
                        else 0
                    let audioTrack, audioDec =
                        if kindStr = "audio" then
                            let mixer = getOrStartMixer ()
                            Some (mixer.AddTrack()), Some (new Platform.LiveAudioEngine.OpusDecoder())
                        else None, None
                    recd.RemoteByMid.[mid] <- {
                        TrackId = trackId
                        StreamId = streamIds.[0]
                        Mid = mid
                        Kind = kindStr
                        VideoSessionId = vsid
                        VideoNodeId = nodeId
                        AudioTrack = audioTrack
                        AudioDecoder = audioDec
                    })
            enqueue pcId (RtcJsonEvent (jObj [ "pcId", jInt pcId; "kind", jStr "track"; "mediaKind", jStr kindStr; "mid", jStr mid; "trackId", jStr trackId; "streamIds", jStrArr streamIds ])) true

        peer.OnVideoFrame <- fun (mid, codec, frameBytes, ts, isKf) ->
            let rtOpt =
                lock recd.Sync (fun () ->
                    match recd.RemoteByMid.TryGetValue(mid) with
                    | true, rt -> Some rt
                    | false, _ ->
                        let tid = $"remote-{pcId}-{mid}"
                        let nodeId =
                            match trackNodeBindings.TryGetValue(tid) with
                            | true, n -> n
                            | _ -> recd.DefaultVideoNodeId
                        let sid = Platform.VideoDecode.allocateSessionId()
                        Platform.VideoDecode.openVideoWebRtc sid nodeId
                        trackVideoBindings.[tid] <- sid
                        let rt = {
                            TrackId = tid; StreamId = $"stream-{pcId}-{mid}"; Mid = mid; Kind = "video"
                            VideoSessionId = sid; VideoNodeId = nodeId; AudioTrack = None; AudioDecoder = None
                        }
                        recd.RemoteByMid.[mid] <- rt
                        Some rt)
            match rtOpt with
            | Some rt when rt.VideoSessionId > 0 ->
                let liveCodec =
                    match codec with
                    | Codec.VP8 -> Platform.LiveVideoCodec.VideoCodec.VP8
                    | _ -> Platform.LiveVideoCodec.VideoCodec.H264
                Platform.VideoDecode.feedWebRtcCodecFrame rt.VideoSessionId liveCodec frameBytes isKf ts
            | _ -> ()

        peer.OnAudioFrame <- fun (mid, opusBytes, _ts) ->
            match recd.RemoteByMid.TryGetValue(mid) with
            | true, rt ->
                match rt.AudioDecoder, rt.AudioTrack with
                | Some dec, Some tr ->
                    match dec.Decode(opusBytes) with
                    | Some pcm -> tr.WritePcm(pcm, pcm.Length / dec.Channels, dec.Channels)
                    | None -> ()
                | _ -> ()
            | _ -> ()

        peer.OnAudioPacketLost <- fun (mid, _seq, _ts) ->
            match recd.RemoteByMid.TryGetValue(mid) with
            | true, rt ->
                match rt.AudioDecoder, rt.AudioTrack with
                | Some dec, Some tr ->
                    match dec.Decode(null, 960) with
                    | Some pcm -> tr.WritePcm(pcm, pcm.Length / dec.Channels, dec.Channels)
                    | None -> ()
                | _ -> ()
            | _ -> ()

        peer.OnBandwidthEstimate <- fun bps ->
            let kbps = max 150 (min 8000 (int (bps / 1000.0)))
            for kv in localTracks do
                match kv.Value.VideoEncoders.TryGetValue(pcId) with
                | true, enc -> enc.SetBitrate(kbps)
                | _ -> ()

        peer.OnKeyFrameNeeded <- fun (mid, _ssrc) ->
            for kv in localTracks do
                match kv.Value.AttachedPeers.TryGetValue(pcId) with
                | true, (_, attachedMid, _) when attachedMid = mid ->
                    match kv.Value.VideoEncoders.TryGetValue(pcId) with
                    | true, enc -> enc.ForceKeyframe()
                    | _ -> ()
                | _ -> ()

        peer.OnError <- fun err ->
            enqueue pcId (RtcError $"%A{err}") true

    let startLocalVideoLoop (track: LocalCaptureTrack) =
        if track.Worker.IsNone then
            let w = track.Width
            let h = track.Height
            let fps = max 5 (min 30 track.Fps)
            let onCapturedFrame (frameIdx: int) (fb: Framebuffer) =
                if not track.Stopped && track.Enabled then
                    let ts = uint32 (int64 frameIdx * (90000L / int64 fps))
                    if track.PreviewVideoSessionId > 0 then
                        Platform.VideoDecode.feedWebRtcFramebuffer track.PreviewVideoSessionId fb ts
                    for kv in track.AttachedPeers do
                        let pcId = kv.Key
                        let peer, mid, codec = kv.Value
                        if peer.ConnectionState = PeerConnectionState.Connected then
                            let enc =
                                track.VideoEncoders.GetOrAdd(pcId, fun _ ->
                                    new Platform.LiveVideoCodec.LiveVideoEncoder(codec, fb.W, fb.H, fps, 600))
                            match enc.Encode(fb) with
                            | Some bytes ->
                                let rtpCodec =
                                    match codec with
                                    | Platform.LiveVideoCodec.VideoCodec.VP8 -> Codec.VP8
                                    | Platform.LiveVideoCodec.VideoCodec.H264 -> Codec.H264
                                peer.SendVideoFrame(mid, rtpCodec, bytes, ts, frameIdx % (fps * 2) = 0) |> ignore
                            | None -> ()

            let th = Thread(fun () ->
                let mutable idx = 0
                let sleepMs = max 20 (1000 / fps)
                while not track.Stopped && not disposed do
                    let fbOpt =
                        if track.Screen then
                            match Platform.MediaCapture.ScreenCapture.captureFrame w h with
                            | Ok fb -> Some fb
                            | Error _ when track.Synthetic ->
                                Some (Platform.MediaCapture.SyntheticCapture.generateVideoFrame w h idx)
                            | Error _ -> None
                        else
                            Some (Platform.MediaCapture.SyntheticCapture.generateVideoFrame w h idx)
                    match fbOpt with
                    | Some fb ->
                        onCapturedFrame idx fb
                        idx <- idx + 1
                    | None -> ()
                    Thread.Sleep(sleepMs))
            th.IsBackground <- true
            th.Name <- $"WebRtcVideoCapture-{track.TrackId}"
            track.Worker <- Some th

            let usedPhysicalCam =
                if not track.Synthetic && not track.Screen && not (String.IsNullOrWhiteSpace track.DeviceId) && track.DeviceId.StartsWith("/dev/video", StringComparison.Ordinal) then
                    let cam = new Platform.MediaCapture.V4l2CameraCapture(track.DeviceId, w, h)
                    let mutable camIdx = 0
                    match cam.Start(fun fb ->
                        onCapturedFrame camIdx fb
                        camIdx <- camIdx + 1) with
                    | Ok () ->
                        track.Camera <- Some cam
                        true
                    | Error _ ->
                        try (cam :> IDisposable).Dispose() with _ -> ()
                        false
                else false

            if not usedPhysicalCam then
                th.Start()

    let startLocalAudioLoop (track: LocalCaptureTrack) =
        if track.Worker.IsNone then
            let enc = new Platform.LiveAudioEngine.OpusEncoder(48000, 2, Platform.LiveAudioEngine.OpusApplication.Voip)
            track.AudioEncoder <- Some enc
            let mutable tsCounter = 0u
            let onPcmFrame (pcm: int16[]) =
                if not track.Stopped && track.Enabled && not track.AttachedPeers.IsEmpty then
                    match enc.Encode(pcm, 960) with
                    | Some opusBytes ->
                        let ts = tsCounter
                        tsCounter <- tsCounter + 960u
                        for kv in track.AttachedPeers do
                            let peer, mid, _ = kv.Value
                            if peer.ConnectionState = PeerConnectionState.Connected then
                                peer.SendAudioFrame(mid, opusBytes, ts) |> ignore
                    | None -> ()

            let usedMic =
                if not track.Synthetic then
                    let mic = new Platform.LiveAudioEngine.MicrophoneCapture(48000, 2, 960)
                    let pref = if String.IsNullOrWhiteSpace track.DeviceId || track.DeviceId = "default" || track.DeviceId = "synthetic-audio" then None else Some track.DeviceId
                    if mic.Start(onPcmFrame, ?preferredSource = pref, preferEchoCancel = true) then
                        track.Mic <- Some mic
                        true
                    else
                        try (mic :> IDisposable).Dispose() with _ -> ()
                        false
                else false

            if not usedMic then
                let th = Thread(fun () ->
                    let mutable phase = 0.0
                    while not track.Stopped && not disposed do
                        let pcm = Platform.MediaCapture.SyntheticCapture.generateTonePcm 48000 2 440.0 960 &phase 0.25
                        onPcmFrame pcm
                        Thread.Sleep(20))
                th.IsBackground <- true
                th.Name <- $"WebRtcAudioCapture-{track.TrackId}"
                track.Worker <- Some th
                th.Start()

    let createPeerInternal (iceServers: string list) : int =
        if lock eventLock (fun () -> disposed || failed) then
            raise (ObjectDisposedException(nameof Session))
        let id = Interlocked.Increment(&nextPcId)
        if id <= 0 then invalidOp "RTC peer IDs exhausted"
        let parsedIce = parseIceServersFromStrings iceServers
        let cfg = {
            BidirectionalPeerConfig.defaultConfig with
                StunServers = parsedIce.StunServers
                TurnServers = parsedIce.TurnServers
                IncludeLoopback = true
                EnableIPv6 = false
                IceCheckIntervalMs = 20
                IceConsentIntervalMs = 1500
        }
        let peer = new BidirectionalPeer(cfg)
        let recd = {
            Id = id
            Peer = peer
            DefaultVideoNodeId = 0
            RemoteByMid = ConcurrentDictionary<string, RemoteTrackMedia>()
            DataChannelLabels = ConcurrentDictionary<uint16, string>()
            Sync = obj()
        }
        wirePeerCallbacks recd
        let ok =
            lock eventLock (fun () ->
                if disposed || failed || peers.Count >= 64 then false
                else peers.[id] <- recd; true)
        if not ok then
            try (peer :> IDisposable).Dispose() with _ -> ()
            invalidOp "RTC session is closed or its peer limit has been reached"
        id

    member _.TryPeekEvent() =
        lock eventLock (fun () -> if rtcEvents.Count = 0 then None else Some (rtcEvents.Peek()))
    member _.TakeEvent() =
        lock eventLock (fun () ->
            if rtcEvents.Count = 0 then None
            else
                let item = rtcEvents.Dequeue()
                queuedBytes <- max 0L (queuedBytes - eventBytes (snd item))
                Some item)
    member _.HasPendingEvents = lock eventLock (fun () -> rtcEvents.Count <> 0)

    member _.CreatePeerConnection(iceServers: string list) = createPeerInternal iceServers

    member _.EnableMedia(pcId: int) =
        match peers.TryGetValue(pcId) with
        | true, recd ->
            if not (recd.Peer.GetTransceivers() |> List.exists (fun t -> t.Kind = MediaKind.Audio)) then
                recd.Peer.AddTransceiver(MediaKind.Audio, TransceiverDirection.RecvOnly) |> ignore
            if not (recd.Peer.GetTransceivers() |> List.exists (fun t -> t.Kind = MediaKind.Video)) then
                recd.Peer.AddTransceiver(MediaKind.Video, TransceiverDirection.RecvOnly) |> ignore
        | _ -> ()

    member _.CreateOffer(pcId: int) : string =
        match peers.TryGetValue(pcId) with
        | true, recd ->
            if List.isEmpty (recd.Peer.GetTransceivers()) && not recd.Peer.JsepSession.HasDataChannel then
                recd.Peer.CreateDataChannel("data") |> ignore
            match recd.Peer.CreateOffer() with
            | Ok desc -> desc.Sdp
            | Error _ -> ""
        | _ -> ""

    member _.CreateAnswer(pcId: int) : string =
        match peers.TryGetValue(pcId) with
        | true, recd ->
            match recd.Peer.CreateAnswer() with
            | Ok desc -> desc.Sdp
            | Error _ -> ""
        | _ -> ""

    member _.SetLocalDescription(pcId: int, sdpType: string, sdp: string) =
        match peers.TryGetValue(pcId), parseSdpType sdpType with
        | (true, recd), Ok st ->
            match recd.Peer.SetLocalDescription(st, sdp) with
            | Ok () -> ()
            | Error e -> enqueue pcId (RtcError $"%A{e}") true
        | (true, _), Error e -> enqueue pcId (RtcError e) true
        | _ -> ()

    member _.SetRemoteDescription(pcId: int, sdpType: string, sdp: string) =
        match peers.TryGetValue(pcId), parseSdpType sdpType with
        | (true, recd), Ok st ->
            match recd.Peer.SetRemoteDescription(st, sdp) with
            | Ok () -> ()
            | Error e -> enqueue pcId (RtcError $"%A{e}") true
        | (true, _), Error e -> enqueue pcId (RtcError e) true
        | _ -> ()

    member _.AddIceCandidate(pcId: int, candidate: string, sdpMid: string) =
        match peers.TryGetValue(pcId) with
        | true, recd -> recd.Peer.AddIceCandidate(candidate, sdpMid) |> ignore
        | _ -> ()

    member _.CreateDataChannel(pcId: int, label: string) : int =
        match peers.TryGetValue(pcId) with
        | true, recd ->
            match recd.Peer.CreateDataChannel(label) with
            | Ok dcId ->
                recd.DataChannelLabels.[dcId] <- label
                int dcId
            | Error _ -> 0
        | _ -> 0

    member _.SendDataChannelMessage(pcId: int, dcId: int, message: string) =
        match peers.TryGetValue(pcId) with
        | true, recd when dcId >= 0 && dcId <= 65535 ->
            let bytes = Encoding.UTF8.GetBytes(if isNull message then "" else message)
            recd.Peer.SendDataChannel(uint16 dcId, bytes, false) |> ignore
        | _ -> ()

    member _.GetConnectionState(pcId: int) : string =
        match peers.TryGetValue(pcId) with
        | true, recd -> connectionStateStr recd.Peer.ConnectionState
        | _ -> "closed"

    member _.GetIceConnectionState(pcId: int) : string =
        match peers.TryGetValue(pcId) with
        | true, recd -> iceStateStr recd.Peer.IceConnectionState
        | _ -> "closed"

    member _.SetVideoNodeId(pcId: int, nodeId: int) =
        match peers.TryGetValue(pcId) with
        | true, recd ->
            recd.DefaultVideoNodeId <- nodeId
            for kv in recd.RemoteByMid do
                if kv.Value.Kind = "video" && kv.Value.VideoSessionId > 0 then
                    kv.Value.VideoNodeId <- nodeId
                    Platform.VideoDecode.rebindVideoNode kv.Value.VideoSessionId nodeId
        | _ -> ()

    member _.ClosePeerConnection(pcId: int) =
        closePeerInternal pcId true

    /// Rich JSON RPC entrypoint for full W3C WebRTC + MediaDevices control.
    member _.HandleRpc(pcId: int, op: string, argJson: string) : string =
        try
            let root =
                let text = if String.IsNullOrWhiteSpace argJson then "{}" else argJson
                match Json.parse text with
                | Ok v -> v
                | Error err -> failwithf "Invalid JSON: %s" err
            let peerRec () =
                match peers.TryGetValue(pcId) with
                | true, r -> Some r
                | _ -> None
            match op with
            | "createPeerConnection" ->
                let servers =
                    match tryGetProp root "iceServers" with
                    | Some (Json.Array _ as arr) -> [ Json.stringify arr ]
                    | _ -> []
                let newId = createPeerInternal servers
                jObj [ "ok", jBool true; "pcId", jInt newId ]

            | "createOffer" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let iceRestart = tryGetBool root "iceRestart" |> Option.defaultValue false
                    match recd.Peer.CreateOffer(iceRestart) with
                    | Ok d -> jObj [ "ok", jBool true; "type", jStr (sdpTypeStr d.Type); "sdp", jStr d.Sdp ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "createAnswer" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    match recd.Peer.CreateAnswer() with
                    | Ok d -> jObj [ "ok", jBool true; "type", jStr (sdpTypeStr d.Type); "sdp", jStr d.Sdp ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "setLocalDescription" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let kind = tryGetString root "type" |> Option.defaultValue "offer"
                    let sdp = tryGetString root "sdp" |> Option.defaultValue ""
                    match parseSdpType kind with
                    | Error e -> jObj [ "ok", jBool false; "error", jStr e ]
                    | Ok st ->
                        match recd.Peer.SetLocalDescription(st, sdp) with
                        | Ok () -> jObj [ "ok", jBool true; "signalingState", jStr (signalingStateStr recd.Peer.SignalingState) ]
                        | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "setRemoteDescription" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let kind = tryGetString root "type" |> Option.defaultValue "answer"
                    let sdp = tryGetString root "sdp" |> Option.defaultValue ""
                    match parseSdpType kind with
                    | Error e -> jObj [ "ok", jBool false; "error", jStr e ]
                    | Ok st ->
                        match recd.Peer.SetRemoteDescription(st, sdp) with
                        | Ok () -> jObj [ "ok", jBool true; "signalingState", jStr (signalingStateStr recd.Peer.SignalingState) ]
                        | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "addIceCandidate" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let cand = tryGetString root "candidate" |> Option.defaultValue ""
                    let mid = tryGetString root "sdpMid" |> Option.defaultValue "0"
                    match recd.Peer.AddIceCandidate(cand, mid) with
                    | Ok () -> jObj [ "ok", jBool true ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "restartIce" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    recd.Peer.RestartIce()
                    jObj [ "ok", jBool true ]

            | "addTransceiver" | "addTrack" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let kindStr = tryGetString root "kind" |> Option.defaultValue "video"
                    let kind = parseMediaKind kindStr
                    let dir = tryGetString root "direction" |> Option.map parseDirection |> Option.defaultValue SendRecv
                    let trackId = tryGetString root "trackId" |> Option.defaultValue $"local-{Interlocked.Increment(&nextLocalId)}"
                    let streams = tryGetStringList root "streamIds"
                    match recd.Peer.AddTransceiver(kind, dir, trackId, streams) with
                    | Ok t ->
                        let mid = t.Mid |> Option.defaultValue "0"
                        match localTracks.TryGetValue(trackId) with
                        | true, lt ->
                            lt.AttachedPeers.[pcId] <- (recd.Peer, mid, Platform.LiveVideoCodec.VideoCodec.H264)
                            if lt.Kind = "video" then startLocalVideoLoop lt
                            else startLocalAudioLoop lt
                        | _ -> ()
                        jObj [ "ok", jBool true; "mid", jStr mid; "trackId", jStr trackId ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "removeTrack" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let mid = tryGetString root "mid" |> Option.defaultValue "0"
                    for kv in localTracks do
                        match kv.Value.AttachedPeers.TryGetValue(pcId) with
                        | true, (_, m, _) when m = mid -> kv.Value.AttachedPeers.TryRemove(pcId) |> ignore
                        | _ -> ()
                    match recd.Peer.RemoveTrack(mid) with
                    | Ok () -> jObj [ "ok", jBool true ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "getTransceivers" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "transceivers", Json.Array [] ]
                | Some recd ->
                    let arr =
                        [ for t in recd.Peer.GetTransceivers() ->
                            Json.Object [
                                "mid", jStr (t.Mid |> Option.defaultValue "")
                                "kind", jStr (match t.Kind with MediaKind.Audio -> "audio" | MediaKind.Application -> "application" | _ -> "video")
                                "direction", jStr (TransceiverDirection.toSdpString t.Direction)
                                "currentDirection", jStr (t.CurrentDirection |> Option.map TransceiverDirection.toSdpString |> Option.defaultValue "")
                                "stopped", jBool t.Stopped
                            ] ]
                    jObj [ "ok", jBool true; "transceivers", Json.Array arr ]

            | "createDataChannel" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let label = tryGetString root "label" |> Option.defaultValue ""
                    let opts : DataChannelOptions = {
                        Ordered = tryGetBool root "ordered" |> Option.defaultValue true
                        MaxRetransmits = tryGetInt root "maxRetransmits" |> Option.map uint16
                        MaxPacketLifeTime = tryGetInt root "maxPacketLifeTime" |> Option.map uint16
                        Protocol = tryGetString root "protocol" |> Option.defaultValue ""
                        Negotiated = tryGetBool root "negotiated" |> Option.defaultValue false
                        Id = tryGetInt root "id" |> Option.map uint16
                    }
                    match recd.Peer.CreateDataChannel(label, opts) with
                    | Ok dcId ->
                        recd.DataChannelLabels.[dcId] <- label
                        jObj [ "ok", jBool true; "dcId", jInt (int dcId); "label", jStr label ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "sendDataChannel" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let dcId = uint16 (tryGetInt root "dcId" |> Option.defaultValue 0)
                    let isBin = tryGetBool root "isBinary" |> Option.defaultValue false
                    let payload = tryGetString root "data" |> Option.defaultValue ""
                    let bytes = if isBin then Convert.FromBase64String(payload) else Encoding.UTF8.GetBytes(payload)
                    match recd.Peer.SendDataChannel(dcId, bytes, isBin) with
                    | Ok () -> jObj [ "ok", jBool true ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "closeDataChannel" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let dcId = uint16 (tryGetInt root "dcId" |> Option.defaultValue 0)
                    match recd.Peer.CloseDataChannel(dcId) with
                    | Ok () -> jObj [ "ok", jBool true ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "getBufferedAmount" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "bufferedAmount", jInt 0 ]
                | Some recd ->
                    let dcId = uint16 (tryGetInt root "dcId" |> Option.defaultValue 0)
                    let amt = recd.Peer.GetDataChannelBufferedAmount(dcId)
                    jObj [ "ok", jBool true; "bufferedAmount", jNum (float amt) ]

            | "getStats" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "stats", Json.Array [] ]
                | Some recd ->
                    let snap = recd.Peer.GetStats()
                    let items = ResizeArray<Json.JsonValue>()
                    for x in snap.InboundRtp do
                        items.Add(Json.Object [
                            "id", jStr x.Id; "type", jStr "inbound-rtp"; "timestamp", jNum (float x.TimestampMs); "ssrc", jNum (float x.Ssrc)
                            "kind", jStr (if x.Kind = MediaKind.Audio then "audio" else "video")
                            "packetsReceived", jNum (float x.PacketsReceived); "bytesReceived", jNum (float x.BytesReceived)
                            "packetsLost", jNum (float x.PacketsLost); "jitter", jNum x.JitterSeconds
                            "framesDecoded", jNum (float x.FramesDecoded); "keyFramesDecoded", jNum (float x.KeyFramesDecoded) ])
                    for x in snap.OutboundRtp do
                        items.Add(Json.Object [
                            "id", jStr x.Id; "type", jStr "outbound-rtp"; "timestamp", jNum (float x.TimestampMs); "ssrc", jNum (float x.Ssrc)
                            "kind", jStr (if x.Kind = MediaKind.Audio then "audio" else "video")
                            "packetsSent", jNum (float x.PacketsSent); "bytesSent", jNum (float x.BytesSent)
                            "framesEncoded", jNum (float x.FramesEncoded); "keyFramesEncoded", jNum (float x.KeyFramesEncoded) ])
                    for x in snap.CandidatePairs do
                        items.Add(Json.Object [
                            "id", jStr x.Id; "type", jStr "candidate-pair"; "timestamp", jNum (float x.TimestampMs)
                            "state", jStr x.State; "nominated", jBool x.Nominated; "bytesSent", jNum (float x.BytesSent); "bytesReceived", jNum (float x.BytesReceived) ])
                    for x in snap.DataChannels do
                        items.Add(Json.Object [
                            "id", jStr x.Id; "type", jStr "data-channel"; "timestamp", jNum (float x.TimestampMs)
                            "label", jStr x.Label; "dataChannelIdentifier", jNum (float x.DataChannelIdentifier); "state", jStr x.State
                            "messagesSent", jNum (float x.MessagesSent); "bytesSent", jNum (float x.BytesSent)
                            "messagesReceived", jNum (float x.MessagesReceived); "bytesReceived", jNum (float x.BytesReceived) ])
                    jObj [ "ok", jBool true; "stats", Json.Array (List.ofSeq items) ]

            | "close" ->
                closePeerInternal pcId true
                jObj [ "ok", jBool true ]

            | "bindVideoTrack" ->
                let trackId = tryGetString root "trackId" |> Option.defaultValue ""
                let nodeId = tryGetInt root "nodeId" |> Option.defaultValue 0
                if trackId <> "" then
                    if nodeId > 0 then trackNodeBindings.[trackId] <- nodeId
                    else trackNodeBindings.TryRemove(trackId) |> ignore
                    match trackVideoBindings.TryGetValue(trackId) with
                    | true, sid when sid > 0 ->
                        Platform.VideoDecode.rebindVideoNode sid nodeId
                    | _ ->
                        match localTracks.TryGetValue(trackId) with
                        | true, lt when lt.Kind = "video" ->
                            if nodeId > 0 && lt.PreviewVideoSessionId = 0 then
                                lt.PreviewVideoSessionId <- Platform.VideoDecode.allocateSessionId()
                                Platform.VideoDecode.openVideoWebRtc lt.PreviewVideoSessionId nodeId
                            elif lt.PreviewVideoSessionId > 0 then
                                Platform.VideoDecode.rebindVideoNode lt.PreviewVideoSessionId nodeId
                            lt.PreviewNodeId <- nodeId
                        | _ -> ()
                jObj [ "ok", jBool true ]

            | "enumerateDevices" ->
                let devs = Platform.MediaCapture.enumerateDevices()
                let out = [
                    for d in devs do
                        let kindStr =
                            match d.Kind with
                            | Platform.MediaCapture.VideoInput -> "videoinput"
                            | Platform.MediaCapture.AudioInput -> "audioinput"
                            | Platform.MediaCapture.AudioOutput -> "audiooutput"
                        yield Json.Object [ "deviceId", jStr d.DeviceId; "kind", jStr kindStr; "label", jStr d.Label; "groupId", jStr d.Driver ]
                ]
                jObj [ "ok", jBool true; "devices", Json.Array out ]

            | "getUserMedia" | "getDisplayMedia" ->
                let isDisplay = (op = "getDisplayMedia")
                let wantVideo = isDisplay || (match tryGetProp root "video" with Some v when v <> Json.Bool false && v <> Json.Null -> true | _ -> false)
                let wantAudio = (not isDisplay) && (match tryGetProp root "audio" with Some v when v <> Json.Bool false && v <> Json.Null -> true | _ -> false)
                let allDevs = Platform.MediaCapture.enumerateDevices()
                let cams = allDevs |> List.filter (fun d -> d.Kind = Platform.MediaCapture.VideoInput)
                let mics = allDevs |> List.filter (fun d -> d.Kind = Platform.MediaCapture.AudioInput)
                let useSynthetic =
                    (tryGetBool root "synthetic" |> Option.defaultValue false)
                    || Environment.GetEnvironmentVariable("BROWSER_WEBRTC_SYNTHETIC_MEDIA") = "1"
                    || (cams.IsEmpty && mics.IsEmpty)
                let streamId = $"local-stream-{Interlocked.Increment(&nextLocalId)}"
                let tracksOut = ResizeArray<Json.JsonValue>()
                if wantVideo then
                    let tid = $"local-video-{Interlocked.Increment(&nextLocalId)}"
                    let devId = if isDisplay then "display" elif not useSynthetic && not cams.IsEmpty then cams.[0].DeviceId else "synthetic-video"
                    let lt = {
                        TrackId = tid; StreamId = streamId; Kind = "video"; DeviceId = devId
                        Width = 320; Height = 240; Fps = 15
                        Synthetic = useSynthetic || (not isDisplay && cams.IsEmpty)
                        Screen = isDisplay; Enabled = true; Stopped = false
                        PreviewVideoSessionId = 0; PreviewNodeId = 0
                        AttachedPeers = ConcurrentDictionary()
                        VideoEncoders = ConcurrentDictionary()
                        Worker = None; Camera = None; Mic = None; AudioEncoder = None
                    }
                    localTracks.[tid] <- lt
                    if not (lt.Screen && not lt.Synthetic) then
                        () // starts lazily on bind or addTrack
                    tracksOut.Add(Json.Object [ "id", jStr tid; "kind", jStr "video"; "label", jStr (if isDisplay then "Screen Capture" else "Camera"); "enabled", jBool true ])
                if wantAudio then
                    let tid = $"local-audio-{Interlocked.Increment(&nextLocalId)}"
                    let lt = {
                        TrackId = tid; StreamId = streamId; Kind = "audio"; DeviceId = "default"
                        Width = 0; Height = 0; Fps = 50
                        Synthetic = useSynthetic
                        Screen = false; Enabled = true; Stopped = false
                        PreviewVideoSessionId = 0; PreviewNodeId = 0
                        AttachedPeers = ConcurrentDictionary()
                        VideoEncoders = ConcurrentDictionary()
                        Worker = None; Camera = None; Mic = None; AudioEncoder = None
                    }
                    localTracks.[tid] <- lt
                    tracksOut.Add(Json.Object [ "id", jStr tid; "kind", jStr "audio"; "label", jStr "Microphone"; "enabled", jBool true ])
                jObj [ "ok", jBool true; "streamId", jStr streamId; "tracks", Json.Array (List.ofSeq tracksOut) ]

            | "stopTrack" ->
                let tid = tryGetString root "trackId" |> Option.defaultValue ""
                match localTracks.TryRemove(tid) with
                | true, lt -> stopLocalTrack lt
                | _ -> ()
                jObj [ "ok", jBool true ]

            | "setTrackEnabled" ->
                let tid = tryGetString root "trackId" |> Option.defaultValue ""
                let enabled = tryGetBool root "enabled" |> Option.defaultValue true
                match localTracks.TryGetValue(tid) with
                | true, lt -> lt.Enabled <- enabled
                | _ -> ()
                jObj [ "ok", jBool true ]

            | other ->
                jObj [ "ok", jBool false; "error", jStr $"Unknown WebRTC RPC op '{other}'" ]
        with ex ->
            jObj [ "ok", jBool false; "error", jStr ex.Message ]

    member _.Dispose() =
        lock eventLock (fun () ->
            disposed <- true
            rtcEvents.Clear()
            queuedBytes <- 0L)
        for kv in localTracks do
            stopLocalTrack kv.Value
        localTracks.Clear()
        for pcId in peers.Keys |> Seq.toArray do
            closePeerInternal pcId false
        lock audioMixerLock (fun () ->
            match audioMixer with
            | Some m -> try (m :> IDisposable).Dispose() with _ -> ()
            | None -> ()
            audioMixer <- None)

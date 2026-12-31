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
    TurnTcpUrls: string list
}

let private parseIceQueryTransport (query: string) : string =
    if String.IsNullOrWhiteSpace query then ""
    else
        query.Split('&', StringSplitOptions.RemoveEmptyEntries)
        |> Array.tryPick (fun kv ->
            let idx = kv.IndexOf('=')
            if idx > 0 then
                let k = kv.[..idx - 1].Trim().ToLowerInvariant()
                if k = "transport" then Some (kv.[idx + 1..].Trim().ToLowerInvariant()) else None
            else None)
        |> Option.defaultValue ""

let private parseIceUrl (url: string) (username: string) (credential: string) (accStun: ResizeArray<IPEndPoint>) (accTurn: ResizeArray<TurnServerConfig>) (accTurnTcp: ResizeArray<string>) =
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
            let query = if qIdx >= 0 && qIdx + 1 < rest.Length then rest.[qIdx + 1..] else ""
            let transport = parseIceQueryTransport query
            let useTls = isTurns || transport = "tls"
            let wantTcp = transport = "tcp"
            let defaultPort = if useTls then 5349 else 3478
            let host, port =
                if hostPort.StartsWith("[", StringComparison.Ordinal) then
                    let rb = hostPort.IndexOf(']')
                    if rb > 0 then
                        let h = hostPort.[1..rb - 1]
                        let p =
                            if rb + 2 <= hostPort.Length && hostPort.[rb + 1] = ':' then
                                match Int32.TryParse(hostPort.[rb + 2..]) with true, v -> v | _ -> defaultPort
                            else defaultPort
                        h, p
                    else hostPort, defaultPort
                else
                    let lastColon = hostPort.LastIndexOf(':')
                    if lastColon > 0 then
                        let p = match Int32.TryParse(hostPort.[lastColon + 1..]) with true, v -> v | _ -> defaultPort
                        hostPort.[..lastColon - 1], p
                    else
                        hostPort, defaultPort
            try
                let addrs = Dns.GetHostAddresses(host)
                if addrs.Length > 0 then
                    let ep = IPEndPoint(addrs.[0], port)
                    if isTurn || isTurns then
                        let turnTransport =
                            if useTls then TurnTransport.Tls
                            elif wantTcp then TurnTransport.Tcp
                            else TurnTransport.Udp
                        if wantTcp && not useTls then
                            accTurnTcp.Add(trimmed)
                        accTurn.Add({ Endpoint = ep; Username = username; Password = credential; IsTls = useTls; Transport = turnTransport })
                    else
                        accStun.Add(ep)
            with _ -> ()

let private parseIceServersFromStrings (entries: string list) : ParsedIceConfig =
    let stuns = ResizeArray<IPEndPoint>()
    let turns = ResizeArray<TurnServerConfig>()
    let turnTcp = ResizeArray<string>()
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
                            | Some (Json.String s) -> parseIceUrl s user cred stuns turns turnTcp
                            | Some (Json.Array arr) ->
                                for u in arr do
                                    match u with
                                    | Json.String s -> parseIceUrl s user cred stuns turns turnTcp
                                    | _ -> ()
                            | _ -> ()
                        | _ -> ()
                    match root with
                    | Json.Object _ -> handleObj root
                    | Json.Array arr ->
                        for item in arr do
                            match item with
                            | Json.String s -> parseIceUrl s "" "" stuns turns turnTcp
                            | _ -> handleObj item
                    | _ -> ()
                | Error _ -> ()
            else
                parseIceUrl t "" "" stuns turns turnTcp
    { StunServers = List.ofSeq stuns; TurnServers = List.ofSeq turns; TurnTcpUrls = List.ofSeq turnTcp }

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
    mutable PendingFecForLost: bool
    mutable LastAudioTs: uint32
    mutable LastOpusPacket: byte[] option
}

type private LocalCaptureTrack = {
    TrackId: string
    StreamId: string
    Kind: string // "video" | "audio"
    mutable DeviceId: string
    mutable Width: int
    mutable Height: int
    mutable Fps: int
    mutable EchoCancellation: bool
    mutable NoiseSuppression: bool
    mutable AutoGainControl: bool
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
    mutable ConfigJson: Json.JsonValue
    RemoteByMid: ConcurrentDictionary<string, RemoteTrackMedia>
    DataChannelLabels: ConcurrentDictionary<uint16, string>
    SenderParams: ConcurrentDictionary<string, Json.JsonValue>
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

let private tryGetFloat (el: Json.JsonValue) (name: string) =
    match Json.tryProp name el with
    | Some (Json.Number n) -> Some n
    | _ -> None

let private tryGetConstraintInt (constraints: Json.JsonValue) (name: string) (fallback: int) =
    match Json.tryProp name constraints with
    | Some (Json.Number n) -> int n
    | Some (Json.Object _ as o) ->
        tryGetInt o "exact"
        |> Option.orElseWith (fun () -> tryGetInt o "ideal")
        |> Option.orElseWith (fun () -> tryGetInt o "max")
        |> Option.orElseWith (fun () -> tryGetInt o "min")
        |> Option.defaultValue fallback
    | _ -> fallback

let private tryGetConstraintBool (constraints: Json.JsonValue) (name: string) (fallback: bool) =
    match Json.tryProp name constraints with
    | Some (Json.Bool b) -> b
    | Some (Json.Object _ as o) ->
        tryGetBool o "exact"
        |> Option.orElseWith (fun () -> tryGetBool o "ideal")
        |> Option.defaultValue fallback
    | _ -> fallback

let private tryGetConstraintString (constraints: Json.JsonValue) (name: string) : string option =
    match Json.tryProp name constraints with
    | Some (Json.String s) when not (String.IsNullOrWhiteSpace s) -> Some s
    | Some (Json.Object _ as o) ->
        tryGetString o "exact"
        |> Option.orElseWith (fun () -> tryGetString o "ideal")
        |> Option.filter (fun s -> not (String.IsNullOrWhiteSpace s))
    | _ -> None

let private videoCodecFromMimeOrName (s: string) : Platform.LiveVideoCodec.VideoCodec option =
    if String.IsNullOrWhiteSpace s then None
    else
        let n = s.Trim().ToLowerInvariant()
        if n.Contains("vp9") then Some Platform.LiveVideoCodec.VideoCodec.VP9
        elif n.Contains("vp8") then Some Platform.LiveVideoCodec.VideoCodec.VP8
        elif n.Contains("h264") then Some Platform.LiveVideoCodec.VideoCodec.H264
        else None

let private pickPreferredVideoCodec (t: Transceiver) : Platform.LiveVideoCodec.VideoCodec =
    let fromList (xs: CodecCapability list) =
        xs |> List.tryPick (fun c -> videoCodecFromMimeOrName c.Name)
    fromList t.CodecPreferences
    |> Option.orElseWith (fun () -> fromList t.NegotiatedCodecs)
    |> Option.defaultValue Platform.LiveVideoCodec.VideoCodec.VP8

let private codecCapabilityToJson (kindStr: string) (c: CodecCapability) : Json.JsonValue =
    let fields = ResizeArray<string * Json.JsonValue>()
    fields.Add("mimeType", jStr $"{kindStr}/{c.Name}")
    fields.Add("clockRate", jInt c.ClockRate)
    match c.Channels with
    | Some ch -> fields.Add("channels", jInt ch)
    | None -> ()
    match c.Fmtp with
    | Some f -> fields.Add("sdpFmtpLine", jStr f)
    | None -> ()
    Json.Object (List.ofSeq fields)

let private defaultConfigurationJson (iceServers: string list) : Json.JsonValue =
    let serversJson =
        iceServers
        |> List.tryPick (fun s ->
            if not (String.IsNullOrWhiteSpace s) && s.Trim().StartsWith("[", StringComparison.Ordinal) then
                match Json.parse s with Ok (Json.Array _ as arr) -> Some arr | _ -> None
            else None)
        |> Option.defaultValue (Json.Array [])
    Json.Object [
        "iceServers", serversJson
        "iceTransportPolicy", jStr "all"
        "bundlePolicy", jStr "balanced"
        "rtcpMuxPolicy", jStr "require"
        "iceCandidatePoolSize", jInt 0
    ]

let private defaultCapabilitiesJsep =
    lazy (JsepSession(JsepConfig.createDefault { Algorithm = "sha-256"; Value = "" }))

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
    let audioPreprocessor = new Platform.LiveAudioEngine.AudioPreprocessor(48000, 2, enableAec = true, enableNs = true, enableAgc = true)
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
                m.OnMixedFrame <- Some (fun pcm -> audioPreprocessor.FeedRenderReference(pcm))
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
                        PendingFecForLost = false
                        LastAudioTs = 0u
                        LastOpusPacket = None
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
                            PendingFecForLost = false; LastAudioTs = 0u; LastOpusPacket = None
                        }
                        recd.RemoteByMid.[mid] <- rt
                        Some rt)
            match rtOpt with
            | Some rt when rt.VideoSessionId > 0 ->
                let liveCodecOpt =
                    match codec with
                    | Codec.VP8 -> Some Platform.LiveVideoCodec.VideoCodec.VP8
                    | Codec.VP9 -> Some Platform.LiveVideoCodec.VideoCodec.VP9
                    | Codec.H264 -> Some Platform.LiveVideoCodec.VideoCodec.H264
                    | Codec.Opus | Codec.Unknown _ -> None
                match liveCodecOpt with
                | Some liveCodec ->
                    Platform.VideoDecode.feedWebRtcCodecFrame rt.VideoSessionId liveCodec frameBytes isKf ts
                | None -> ()
            | _ -> ()

        peer.OnAudioFrame <- fun (mid, opusBytes, ts) ->
            match recd.RemoteByMid.TryGetValue(mid) with
            | true, rt ->
                match rt.AudioDecoder, rt.AudioTrack with
                | Some dec, Some tr ->
                    if rt.PendingFecForLost then
                        // Prefer in-band FEC carried inside this subsequent packet before falling back to PLC.
                        let recovered =
                            match dec.DecodeFec(opusBytes, 960) with
                            | Some fecPcm -> Some fecPcm
                            | None -> dec.Decode(null, 960)
                        match recovered with
                        | Some pcm -> tr.WritePcm(pcm, pcm.Length / dec.Channels, dec.Channels)
                        | None -> ()
                        rt.PendingFecForLost <- false
                    rt.LastAudioTs <- ts
                    rt.LastOpusPacket <- Some opusBytes
                    match dec.Decode(opusBytes) with
                    | Some pcm -> tr.WritePcm(pcm, pcm.Length / dec.Channels, dec.Channels)
                    | None -> ()
                | _ -> ()
            | _ -> ()

        peer.OnAudioPacketLost <- fun (mid, _seq, ts) ->
            match recd.RemoteByMid.TryGetValue(mid) with
            | true, rt ->
                match rt.AudioDecoder, rt.AudioTrack with
                | Some dec, Some tr ->
                    if rt.PendingFecForLost then
                        // Consecutive loss: conceal the previous lost frame via PLC immediately.
                        match dec.Decode(null, 960) with
                        | Some pcm -> tr.WritePcm(pcm, pcm.Length / dec.Channels, dec.Channels)
                        | None -> ()
                    match rt.LastOpusPacket with
                    | Some newerPkt when int32 (rt.LastAudioTs - ts) > 0 ->
                        // We already received a later packet: attempt DecodeFec directly, else PLC.
                        let recovered =
                            match dec.DecodeFec(newerPkt, 960) with
                            | Some fecPcm -> Some fecPcm
                            | None -> dec.Decode(null, 960)
                        match recovered with
                        | Some pcm -> tr.WritePcm(pcm, pcm.Length / dec.Channels, dec.Channels)
                        | None -> ()
                        rt.PendingFecForLost <- false
                    | _ ->
                        // Defer concealment by 1 packet so the next arriving packet can run DecodeFec.
                        rt.PendingFecForLost <- true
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
        if track.Worker.IsNone && track.Camera.IsNone then
            let onCapturedFrame (frameIdx: int) (fb: Framebuffer) =
                if not track.Stopped && track.Enabled then
                    let fps = max 5 (min 60 track.Fps)
                    let ts = uint32 (int64 frameIdx * (90000L / int64 fps))
                    if track.PreviewVideoSessionId > 0 then
                        Platform.VideoDecode.feedWebRtcFramebuffer track.PreviewVideoSessionId fb ts
                    for kv in track.AttachedPeers do
                        let pcId = kv.Key
                        let peer, mid, codec = kv.Value
                        if peer.ConnectionState = PeerConnectionState.Connected then
                            let enc =
                                match track.VideoEncoders.TryGetValue(pcId) with
                                | true, existing when existing.Codec = codec && existing.Width = fb.W && existing.Height = fb.H -> existing
                                | true, stale ->
                                    track.VideoEncoders.TryRemove(pcId) |> ignore
                                    try (stale :> IDisposable).Dispose() with _ -> ()
                                    let fresh = new Platform.LiveVideoCodec.LiveVideoEncoder(codec, fb.W, fb.H, fps, 600)
                                    track.VideoEncoders.[pcId] <- fresh
                                    fresh
                                | false, _ ->
                                    let fresh = new Platform.LiveVideoCodec.LiveVideoEncoder(codec, fb.W, fb.H, fps, 600)
                                    track.VideoEncoders.[pcId] <- fresh
                                    fresh
                            match enc.EncodeWithKeyframeFlag(fb) with
                            | Some (bytes, isKeyframe) ->
                                let rtpCodec =
                                    match codec with
                                    | Platform.LiveVideoCodec.VideoCodec.VP8 -> Codec.VP8
                                    | Platform.LiveVideoCodec.VideoCodec.VP9 -> Codec.VP9
                                    | Platform.LiveVideoCodec.VideoCodec.H264 -> Codec.H264
                                let effectiveMid =
                                    peer.GetTransceivers()
                                    |> List.tryPick (fun t ->
                                        if t.LocalTrackId = Some track.TrackId && not t.Stopped then t.Mid else None)
                                    |> Option.defaultValue mid
                                peer.SendVideoFrame(effectiveMid, rtpCodec, bytes, ts, isKeyframe) |> ignore
                            | None -> ()

            let th = Thread(fun () ->
                let mutable idx = 0
                while not track.Stopped && not disposed do
                    let w = max 16 track.Width
                    let h = max 16 track.Height
                    let fps = max 5 (min 60 track.Fps)
                    let sleepMs = max 16 (1000 / fps)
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

            let usedPhysicalCam =
                if not track.Synthetic && not track.Screen && not (String.IsNullOrWhiteSpace track.DeviceId) && track.DeviceId.StartsWith("/dev/video", StringComparison.Ordinal) then
                    let cam = new Platform.MediaCapture.V4l2CameraCapture(track.DeviceId, track.Width, track.Height, track.Fps)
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
                track.Worker <- Some th
                th.Start()

    let startLocalAudioLoop (track: LocalCaptureTrack) =
        if track.Worker.IsNone && track.Mic.IsNone then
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
                                let effectiveMid =
                                    peer.GetTransceivers()
                                    |> List.tryPick (fun t ->
                                        if t.LocalTrackId = Some track.TrackId && not t.Stopped then t.Mid else None)
                                    |> Option.defaultValue mid
                                peer.SendAudioFrame(effectiveMid, opusBytes, ts) |> ignore
                    | None -> ()

            let usedMic =
                if not track.Synthetic then
                    let mic = new Platform.LiveAudioEngine.MicrophoneCapture(48000, 2, 960)
                    let pref = if String.IsNullOrWhiteSpace track.DeviceId || track.DeviceId = "default" || track.DeviceId = "synthetic-audio" then None else Some track.DeviceId
                    audioPreprocessor.AecEnabled <- track.EchoCancellation
                    audioPreprocessor.NsEnabled <- track.NoiseSuppression
                    audioPreprocessor.AgcEnabled <- track.AutoGainControl
                    if mic.Start(onPcmFrame, ?preferredSource = pref, preferEchoCancel = track.EchoCancellation, preprocessor = audioPreprocessor) then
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
                EnableIPv6 = true
                IceCheckIntervalMs = 20
                IceConsentIntervalMs = 1500
        }
        let peer = new BidirectionalPeer(cfg)
        let recd = {
            Id = id
            Peer = peer
            DefaultVideoNodeId = 0
            ConfigJson = defaultConfigurationJson iceServers
            RemoteByMid = ConcurrentDictionary<string, RemoteTrackMedia>()
            DataChannelLabels = ConcurrentDictionary<uint16, string>()
            SenderParams = ConcurrentDictionary<string, Json.JsonValue>()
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

    let syncAttachedPeers (pcId: int) (recd: PeerRecord) =
        for t in recd.Peer.GetTransceivers() do
            match t.LocalTrackId, t.Mid with
            | Some tid, Some mid when not (String.IsNullOrWhiteSpace mid) ->
                match localTracks.TryGetValue(tid) with
                | true, lt ->
                    let codec =
                        if t.Kind = MediaKind.Video then pickPreferredVideoCodec t
                        else Platform.LiveVideoCodec.VideoCodec.VP8
                    match lt.AttachedPeers.TryGetValue(pcId) with
                    | true, (_, oldMid, oldCodec) when oldMid = mid && oldCodec = codec -> ()
                    | true, (_, _, oldCodec) ->
                        lt.AttachedPeers.[pcId] <- (recd.Peer, mid, codec)
                        if t.Kind = MediaKind.Video && oldCodec <> codec then
                            match lt.VideoEncoders.TryRemove(pcId) with
                            | true, stale -> try (stale :> IDisposable).Dispose() with _ -> ()
                            | _ -> ()
                    | false, _ ->
                        lt.AttachedPeers.[pcId] <- (recd.Peer, mid, codec)
                | _ -> ()
            | _ -> ()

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
                    | Ok d ->
                        syncAttachedPeers pcId recd
                        jObj [ "ok", jBool true; "type", jStr (sdpTypeStr d.Type); "sdp", jStr d.Sdp ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "createAnswer" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    match recd.Peer.CreateAnswer() with
                    | Ok d ->
                        syncAttachedPeers pcId recd
                        jObj [ "ok", jBool true; "type", jStr (sdpTypeStr d.Type); "sdp", jStr d.Sdp ]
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
                        | Ok () ->
                            syncAttachedPeers pcId recd
                            jObj [ "ok", jBool true; "signalingState", jStr (signalingStateStr recd.Peer.SignalingState) ]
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
                        | Ok () ->
                            syncAttachedPeers pcId recd
                            jObj [ "ok", jBool true; "signalingState", jStr (signalingStateStr recd.Peer.SignalingState) ]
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
                        let prefCodec = pickPreferredVideoCodec t
                        match localTracks.TryGetValue(trackId) with
                        | true, lt ->
                            lt.AttachedPeers.[pcId] <- (recd.Peer, mid, prefCodec)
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
                        | true, (_, m, _) when m = mid ->
                            kv.Value.AttachedPeers.TryRemove(pcId) |> ignore
                            match kv.Value.VideoEncoders.TryRemove(pcId) with
                            | true, enc -> try (enc :> IDisposable).Dispose() with _ -> ()
                            | _ -> ()
                        | _ -> ()
                    match recd.Peer.RemoveTrack(mid) with
                    | Ok () -> jObj [ "ok", jBool true ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "replaceTrack" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let senderId = tryGetString root "senderId" |> Option.defaultValue ""
                    let newTrackId = tryGetString root "trackId" |> Option.defaultValue ""
                    let transceiverOpt =
                        recd.Peer.GetTransceivers()
                        |> List.tryFind (fun t ->
                            (t.Mid |> Option.exists (fun m -> m = senderId))
                            || (t.LocalTrackId |> Option.exists (fun tid -> tid = senderId)))
                        |> Option.orElseWith (fun () ->
                            match localTracks.TryGetValue(newTrackId) with
                            | true, lt ->
                                let wantKind = if lt.Kind = "audio" then MediaKind.Audio else MediaKind.Video
                                recd.Peer.GetTransceivers() |> List.tryFind (fun t -> t.Kind = wantKind && not t.Stopped)
                            | _ -> None)
                    match transceiverOpt with
                    | None -> jObj [ "ok", jBool false; "error", jStr $"NotFoundError: Sender '{senderId}' not found" ]
                    | Some t ->
                        let mid = t.Mid |> Option.defaultValue "0"
                        // Detach any local track previously bound to (pcId, mid).
                        for kv in localTracks do
                            match kv.Value.AttachedPeers.TryGetValue(pcId) with
                            | true, (_, m, _) when m = mid ->
                                kv.Value.AttachedPeers.TryRemove(pcId) |> ignore
                                match kv.Value.VideoEncoders.TryRemove(pcId) with
                                | true, enc -> try (enc :> IDisposable).Dispose() with _ -> ()
                                | _ -> ()
                            | _ -> ()
                        if String.IsNullOrWhiteSpace newTrackId then
                            t.LocalTrackId <- None
                            jObj [ "ok", jBool true; "mid", jStr mid; "trackId", Json.Null ]
                        else
                            match localTracks.TryGetValue(newTrackId) with
                            | true, lt ->
                                let codec = pickPreferredVideoCodec t
                                t.LocalTrackId <- Some newTrackId
                                lt.AttachedPeers.[pcId] <- (recd.Peer, mid, codec)
                                if lt.Kind = "video" then startLocalVideoLoop lt
                                else startLocalAudioLoop lt
                                jObj [ "ok", jBool true; "mid", jStr mid; "trackId", jStr newTrackId ]
                            | false, _ ->
                                t.LocalTrackId <- Some newTrackId
                                jObj [ "ok", jBool true; "mid", jStr mid; "trackId", jStr newTrackId ]

            | "getParameters" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let senderId = tryGetString root "senderId" |> Option.defaultValue "0"
                    match recd.SenderParams.TryGetValue(senderId) with
                    | true, saved ->
                        Json.stringify (Json.Object [ "ok", jBool true; "params", saved ])
                    | false, _ ->
                        let tOpt =
                            recd.Peer.GetTransceivers()
                            |> List.tryFind (fun t ->
                                (t.Mid |> Option.exists (fun m -> m = senderId))
                                || (t.LocalTrackId |> Option.exists (fun tid -> tid = senderId)))
                        let kindStr, codecsJson =
                            match tOpt with
                            | Some t ->
                                let k = if t.Kind = MediaKind.Audio then "audio" else "video"
                                let cs =
                                    if not (List.isEmpty t.NegotiatedCodecs) then t.NegotiatedCodecs
                                    elif not (List.isEmpty t.CodecPreferences) then t.CodecPreferences
                                    elif t.Kind = MediaKind.Audio then DefaultCodecs.audio
                                    else DefaultCodecs.video
                                k, Json.Array [ for c in cs -> codecCapabilityToJson k c ]
                            | None -> "video", Json.Array [ for c in DefaultCodecs.video -> codecCapabilityToJson "video" c ]
                        let defParams =
                            Json.Object [
                                "transactionId", jStr (Guid.NewGuid().ToString("N"))
                                "encodings", Json.Array [
                                    Json.Object [
                                        "active", jBool true
                                        "maxBitrate", jInt (if kindStr = "audio" then 64000 else 1500000)
                                    ]
                                ]
                                "codecs", codecsJson
                                "headerExtensions", Json.Array [
                                    for (id, uri) in DefaultCodecs.extmaps ->
                                        Json.Object [ "id", jInt id; "uri", jStr uri; "encrypted", jBool false ]
                                ]
                                "rtcp", Json.Object [ "cname", jStr $"rbt-{pcId}"; "reducedSize", jBool true ]
                            ]
                        jObj [ "ok", jBool true; "params", defParams ]

            | "setParameters" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let senderId = tryGetString root "senderId" |> Option.defaultValue "0"
                    match tryGetProp root "params" with
                    | Some (Json.Object _ as pObj) ->
                        recd.SenderParams.[senderId] <- pObj
                        let tOpt =
                            recd.Peer.GetTransceivers()
                            |> List.tryFind (fun t ->
                                (t.Mid |> Option.exists (fun m -> m = senderId))
                                || (t.LocalTrackId |> Option.exists (fun tid -> tid = senderId)))
                        let targetMid = tOpt |> Option.bind (fun t -> t.Mid) |> Option.defaultValue senderId
                        match tryGetProp pObj "encodings" with
                        | Some (Json.Array (enc0 :: _)) ->
                            let maxBrOpt = tryGetFloat enc0 "maxBitrate"
                            let activeOpt = tryGetBool enc0 "active"
                            for kv in localTracks do
                                match kv.Value.AttachedPeers.TryGetValue(pcId) with
                                | true, (_, m, _) when m = targetMid ->
                                    match activeOpt with
                                    | Some act -> kv.Value.Enabled <- act
                                    | None -> ()
                                    match maxBrOpt with
                                    | Some bps when bps > 0.0 ->
                                        let kbps = max 50 (min 10000 (int (bps / 1000.0)))
                                        match kv.Value.VideoEncoders.TryGetValue(pcId) with
                                        | true, enc -> enc.SetBitrate(kbps)
                                        | _ -> ()
                                    | _ -> ()
                                | _ -> ()
                        | _ -> ()
                        Json.stringify (Json.Object [ "ok", jBool true; "params", pObj ])
                    | _ ->
                        jObj [ "ok", jBool false; "error", jStr "TypeError: setParameters requires params object" ]

            | "setCodecPreferences" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let requestedMid = tryGetString root "mid" |> Option.defaultValue "" |> fun s -> s.Trim()
                    let mimeTypes =
                        match tryGetProp root "codecs" with
                        | Some (Json.Array reqCodecs) ->
                            [ for item in reqCodecs do
                                match tryGetString item "mimeType" with
                                | Some m when not (String.IsNullOrWhiteSpace m) -> yield m
                                | _ -> () ]
                        | _ -> []
                    let wantKindOpt =
                        if mimeTypes |> List.exists (fun m -> m.Trim().ToLowerInvariant().Contains("video/")) then Some MediaKind.Video
                        elif mimeTypes |> List.exists (fun m -> m.Trim().ToLowerInvariant().Contains("audio/")) then Some MediaKind.Audio
                        else None
                    let transceivers = recd.Peer.GetTransceivers()
                    let matchedTransceiver =
                        (if requestedMid <> "" then transceivers |> List.tryFind (fun t -> t.Mid = Some requestedMid) else None)
                        |> Option.orElseWith (fun () ->
                            match wantKindOpt with
                            | Some wk -> transceivers |> List.tryFind (fun t -> not t.Stopped && t.Kind = wk)
                            | None ->
                                if requestedMid = "" then transceivers |> List.tryFind (fun t -> not t.Stopped)
                                else None)
                    match matchedTransceiver with
                    | None -> jObj [ "ok", jBool false; "error", jStr $"NotFoundError: Transceiver '{requestedMid}' not found" ]
                    | Some t ->
                        let setResult =
                            match t.Mid with
                            | Some actualMid when not (String.IsNullOrWhiteSpace actualMid) ->
                                recd.Peer.JsepSession.SetCodecPreferencesByMime(actualMid, mimeTypes)
                            | _ ->
                                let supported = recd.Peer.JsepSession.GetCapabilities t.Kind
                                let filtered = DefaultCodecs.filterByMimeTypes supported mimeTypes
                                if not (List.isEmpty mimeTypes) && List.isEmpty filtered then
                                    Error (SignalingError $"No supported codecs matched preferences for transceiver kind %A{t.Kind}")
                                else
                                    t.CodecPreferences <- filtered
                                    Ok ()
                        match setResult with
                        | Error e ->
                            jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]
                        | Ok () ->
                            let prefs = t.CodecPreferences
                            let respMid = t.Mid |> Option.defaultValue ""
                            if t.Kind = MediaKind.Video && not (List.isEmpty prefs) then
                                let newCodec = pickPreferredVideoCodec t
                                for kv in localTracks do
                                    match kv.Value.AttachedPeers.TryGetValue(pcId) with
                                    | true, (p, m, oldCodec) when (m = respMid || t.LocalTrackId = Some kv.Key) && oldCodec <> newCodec ->
                                        kv.Value.AttachedPeers.[pcId] <- (p, m, newCodec)
                                        match kv.Value.VideoEncoders.TryRemove(pcId) with
                                        | true, stale -> try (stale :> IDisposable).Dispose() with _ -> ()
                                        | _ -> ()
                                    | _ -> ()
                            jObj [ "ok", jBool true; "mid", jStr respMid; "count", jInt prefs.Length ]

            | "stopTransceiver" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    let mid = tryGetString root "mid" |> Option.defaultValue "0"
                    for kv in localTracks do
                        match kv.Value.AttachedPeers.TryGetValue(pcId) with
                        | true, (_, m, _) when m = mid ->
                            kv.Value.AttachedPeers.TryRemove(pcId) |> ignore
                            match kv.Value.VideoEncoders.TryRemove(pcId) with
                            | true, enc -> try (enc :> IDisposable).Dispose() with _ -> ()
                            | _ -> ()
                        | _ -> ()
                    match recd.Peer.StopTransceiver(mid) with
                    | Ok () -> jObj [ "ok", jBool true; "mid", jStr mid ]
                    | Error e -> jObj [ "ok", jBool false; "error", jStr $"%A{e}" ]

            | "getCapabilities" ->
                let kindStr = (tryGetString root "kind" |> Option.defaultValue "video").Trim().ToLowerInvariant()
                let kind, capKind = if kindStr = "audio" then MediaKind.Audio, "audio" else MediaKind.Video, "video"
                let jsep =
                    match peerRec () with
                    | Some recd -> recd.Peer.JsepSession
                    | None -> defaultCapabilitiesJsep.Value
                let caps = jsep.GetCapabilities(kind)
                let codecsArr = Json.Array [ for c in caps -> codecCapabilityToJson capKind c ]
                let extArr = Json.Array [ for (_, uri) in DefaultCodecs.extmaps -> Json.Object [ "uri", jStr uri ] ]
                jObj [ "ok", jBool true; "codecs", codecsArr; "headerExtensions", extArr ]

            | "getConfiguration" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    Json.stringify (Json.Object [ "ok", jBool true; "config", recd.ConfigJson ])

            | "setConfiguration" ->
                match peerRec () with
                | None -> jObj [ "ok", jBool false; "error", jStr "InvalidStateError: PeerConnection not found" ]
                | Some recd ->
                    match tryGetProp root "config" with
                    | Some (Json.Object newFields as cfgObj) ->
                        let merged =
                            match recd.ConfigJson with
                            | Json.Object oldFields ->
                                let map = Dictionary<string, Json.JsonValue>(StringComparer.Ordinal)
                                for (k, v) in oldFields do map.[k] <- v
                                for (k, v) in newFields do map.[k] <- v
                                Json.Object [ for kv in map -> kv.Key, kv.Value ]
                            | _ -> cfgObj
                        recd.ConfigJson <- merged
                        Json.stringify (Json.Object [ "ok", jBool true; "config", merged ])
                    | _ ->
                        jObj [ "ok", jBool false; "error", jStr "TypeError: setConfiguration requires config object" ]

            | "applyTrackConstraints" ->
                let tid = tryGetString root "trackId" |> Option.defaultValue ""
                let constraints = tryGetProp root "constraints" |> Option.defaultValue (Json.Object [])
                match localTracks.TryGetValue(tid) with
                | false, _ -> jObj [ "ok", jBool false; "error", jStr $"NotFoundError: Track '{tid}' not found" ]
                | true, lt ->
                    if lt.Kind = "video" then
                        let newW = max 16 (min 3840 (tryGetConstraintInt constraints "width" lt.Width))
                        let newH = max 16 (min 2160 (tryGetConstraintInt constraints "height" lt.Height))
                        let newFps = max 1 (min 60 (tryGetConstraintInt constraints "frameRate" lt.Fps))
                        let newDev =
                            match tryGetConstraintString constraints "deviceId" with
                            | Some d -> d
                            | None -> lt.DeviceId
                        let changed = (newW <> lt.Width) || (newH <> lt.Height) || (newFps <> lt.Fps) || (newDev <> lt.DeviceId)
                        lt.Width <- newW
                        lt.Height <- newH
                        lt.Fps <- newFps
                        lt.DeviceId <- newDev
                        if changed && lt.Camera.IsSome then
                            match lt.Camera with
                            | Some c -> try (c :> IDisposable).Dispose() with _ -> ()
                            | None -> ()
                            lt.Camera <- None
                            for kv in lt.VideoEncoders do
                                try (kv.Value :> IDisposable).Dispose() with _ -> ()
                            lt.VideoEncoders.Clear()
                            startLocalVideoLoop lt
                        let settings =
                            Json.Object [
                                "width", jInt lt.Width
                                "height", jInt lt.Height
                                "frameRate", jInt lt.Fps
                                "deviceId", jStr lt.DeviceId
                            ]
                        Json.stringify (Json.Object [ "ok", jBool true; "settings", settings ])
                    else
                        let newAec = tryGetConstraintBool constraints "echoCancellation" lt.EchoCancellation
                        let newNs = tryGetConstraintBool constraints "noiseSuppression" lt.NoiseSuppression
                        let newAgc = tryGetConstraintBool constraints "autoGainControl" lt.AutoGainControl
                        let newDev =
                            match tryGetConstraintString constraints "deviceId" with
                            | Some d -> d
                            | None -> lt.DeviceId
                        lt.EchoCancellation <- newAec
                        lt.NoiseSuppression <- newNs
                        lt.AutoGainControl <- newAgc
                        lt.DeviceId <- newDev
                        audioPreprocessor.AecEnabled <- newAec
                        audioPreprocessor.NsEnabled <- newNs
                        audioPreprocessor.AgcEnabled <- newAgc
                        let settings =
                            Json.Object [
                                "sampleRate", jInt 48000
                                "channelCount", jInt 2
                                "deviceId", jStr lt.DeviceId
                                "echoCancellation", jBool newAec
                                "noiseSuppression", jBool newNs
                                "autoGainControl", jBool newAgc
                            ]
                        Json.stringify (Json.Object [ "ok", jBool true; "settings", settings ])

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
                            if nodeId > 0 && not lt.Stopped then
                                startLocalVideoLoop lt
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
                    let videoConstraints = tryGetProp root "video" |> Option.defaultValue (Json.Bool true)
                    let reqW = max 16 (min 3840 (tryGetConstraintInt videoConstraints "width" 640))
                    let reqH = max 16 (min 2160 (tryGetConstraintInt videoConstraints "height" 480))
                    let reqFps = max 1 (min 60 (tryGetConstraintInt videoConstraints "frameRate" 30))
                    let reqDev = tryGetConstraintString videoConstraints "deviceId"
                    let pickedCam =
                        match reqDev with
                        | Some d -> cams |> List.tryFind (fun c -> c.DeviceId = d) |> Option.orElse (List.tryHead cams)
                        | None -> List.tryHead cams
                    let devId =
                        if isDisplay then "display"
                        elif not useSynthetic && pickedCam.IsSome then pickedCam.Value.DeviceId
                        else "synthetic-video"
                    let lt = {
                        TrackId = tid; StreamId = streamId; Kind = "video"; DeviceId = devId
                        Width = reqW; Height = reqH; Fps = reqFps
                        EchoCancellation = false; NoiseSuppression = false; AutoGainControl = false
                        Synthetic = useSynthetic || (not isDisplay && pickedCam.IsNone)
                        Screen = isDisplay; Enabled = true; Stopped = false
                        PreviewVideoSessionId = 0; PreviewNodeId = 0
                        AttachedPeers = ConcurrentDictionary()
                        VideoEncoders = ConcurrentDictionary()
                        Worker = None; Camera = None; Mic = None; AudioEncoder = None
                    }
                    localTracks.[tid] <- lt
                    if not (lt.Screen && not lt.Synthetic) then
                        () // starts lazily on bind or addTrack
                    tracksOut.Add(Json.Object [
                        "id", jStr tid; "kind", jStr "video"
                        "label", jStr (if isDisplay then "Screen Capture" else (pickedCam |> Option.map (fun c -> c.Label) |> Option.defaultValue "Camera"))
                        "enabled", jBool true
                    ])
                if wantAudio then
                    let tid = $"local-audio-{Interlocked.Increment(&nextLocalId)}"
                    let audioConstraints = tryGetProp root "audio" |> Option.defaultValue (Json.Bool true)
                    let reqDev = tryGetConstraintString audioConstraints "deviceId"
                    let reqAec = tryGetConstraintBool audioConstraints "echoCancellation" true
                    let reqNs = tryGetConstraintBool audioConstraints "noiseSuppression" true
                    let reqAgc = tryGetConstraintBool audioConstraints "autoGainControl" true
                    let devId = reqDev |> Option.defaultValue "default"
                    let lt = {
                        TrackId = tid; StreamId = streamId; Kind = "audio"; DeviceId = devId
                        Width = 0; Height = 0; Fps = 50
                        EchoCancellation = reqAec; NoiseSuppression = reqNs; AutoGainControl = reqAgc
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

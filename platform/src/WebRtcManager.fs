module Platform.WebRtcManager

open System
open System.Net
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
open System.Collections.Concurrent
open Sfu.Protocols.Ice
open Sfu.Protocols.Dtls
open Sfu.Protocols.Sctp
open Sfu.Protocols.Stun

// ============================================================================
// RTC event types (mirroring WebSocket pattern)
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

// ============================================================================
// SDP generation / parsing (minimal, for DataChannel-only MVP)
// ============================================================================

module Sdp =
    let generateOffer (iceUfrag: string) (icePwd: string) (fingerprint: string) (withMedia: bool) (setupRole: string) : string =
        let sessionId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        let bundleMids = if withMedia then "0 1 2" else "0"
        let lines = [
            "v=0"
            $"o=- {sessionId} 2 IN IP4 127.0.0.1"
            "s=-"
            "t=0 0"
            $"a=group:BUNDLE {bundleMids}"
            "a=msid-semantic: WMS"
            // Audio section (recvonly — we want to receive audio from remote)
            if withMedia then
                "m=audio 9 UDP/TLS/RTP/SAVPF 111"
                "c=IN IP4 0.0.0.0"
                $"a=ice-ufrag:{iceUfrag}"
                $"a=ice-pwd:{icePwd}"
                "a=ice-options:trickle"
                $"a=fingerprint:{fingerprint}"
                $"a=setup:{setupRole}"
                "a=mid:0"
                "a=recvonly"
                "a=rtcp-mux"
                "a=rtpmap:111 opus/48000/2"
                "a=fmtp:111 minptime=10;useinbandfec=1"
                // Video section (recvonly)
                "m=video 9 UDP/TLS/RTP/SAVPF 96"
                "c=IN IP4 0.0.0.0"
                $"a=ice-ufrag:{iceUfrag}"
                $"a=ice-pwd:{icePwd}"
                "a=ice-options:trickle"
                $"a=fingerprint:{fingerprint}"
                $"a=setup:{setupRole}"
                "a=mid:1"
                "a=recvonly"
                "a=rtcp-mux"
                "a=rtpmap:96 VP8/90000"
                "a=rtcp-fb:96 nack"
                "a=rtcp-fb:96 nack pli"
                // DataChannel section
                "m=application 9 UDP/DTLS/SCTP webrtc-datachannel"
                "c=IN IP4 0.0.0.0"
                $"a=ice-ufrag:{iceUfrag}"
                $"a=ice-pwd:{icePwd}"
                "a=ice-options:trickle"
                $"a=fingerprint:{fingerprint}"
                $"a=setup:{setupRole}"
                "a=mid:2"
                "a=sctp-port:5000"
                "a=max-message-size:262144"
            else
                "m=application 9 UDP/DTLS/SCTP webrtc-datachannel"
                "c=IN IP4 0.0.0.0"
                $"a=ice-ufrag:{iceUfrag}"
                $"a=ice-pwd:{icePwd}"
                "a=ice-options:trickle"
                $"a=fingerprint:{fingerprint}"
                $"a=setup:{setupRole}"
                "a=mid:0"
                "a=sctp-port:5000"
                "a=max-message-size:262144"
            ""
        ]
        String.concat "\r\n" lines

    type ParsedAnswer = {
        IceUfrag: string
        IcePwd: string
        Fingerprint: string
        SetupRole: string
        Candidates: (string * int) list
        AudioPTs: Set<byte>  // payload types from audio sections (a=rtpmap)
        VideoPTs: Set<byte>  // payload types from video sections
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
        let mutable currentMediaKind = ""  // "audio", "video", "application"

        for line in lines do
            if line.StartsWith("m=audio") then
                currentMediaKind <- "audio"
            elif line.StartsWith("m=video") then
                currentMediaKind <- "video"
            elif line.StartsWith("m=application") then
                currentMediaKind <- "application"
            elif line.StartsWith("a=ice-ufrag:") then
                ufrag <- line.[12..]
            elif line.StartsWith("a=ice-pwd:") then
                pwd <- line.[10..]
            elif line.StartsWith("a=fingerprint:") then
                fp <- line.[14..]
            elif line.StartsWith("a=setup:") then
                setup <- line.[8..]
            elif line.StartsWith("a=candidate:") then
                let parts = line.[12..].Split(' ')
                if parts.Length >= 6 then
                    match Int32.TryParse(parts.[5]) with
                    | true, port -> candidates <- (parts.[4], port) :: candidates
                    | _ -> ()
            elif line.StartsWith("a=rtpmap:") then
                // Extract PT from rtpmap line: a=rtpmap:111 opus/48000/2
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
// Peer connection states
// ============================================================================

type PeerConnectionState = PcNew | PcConnecting | PcConnected | PcDisconnected | PcFailed | PcClosed

type PeerConnection = {
    Id: int
    IceAgent: IceAgent
    DtlsSession: DtlsClientSession
    SctpAssociation: SctpAssociation
    mutable State: PeerConnectionState
    mutable LocalDescription: string
    mutable RemoteDescription: string
    mutable DataChannels: Map<int, DataChannel>
    mutable NextDcId: int
    mutable WantMedia: bool
    mutable SrtpCtx: Sfu.Protocols.Srtp.SrtpContext option
    mutable AudioDecoder: nativeint
    mutable AudioPlayback: nativeint
    mutable Vp8Depkt: Sfu.Protocols.Rtp.Vp8Depacketizer option
    mutable H264Depkt: Sfu.Protocols.Rtp.H264Depacketizer option
    mutable VideoSessionId: int   // VideoDecode session ID for this peer
    mutable VideoNodeId: int      // DOM node ID for paint loop
    mutable TracksEmitted: Set<uint32>  // SSRCs we already fired ontrack for
    mutable AudioPTs: Set<byte>  // payload types mapped to audio codecs
    mutable VideoPTs: Set<byte>  // payload types mapped to video codecs
    Cts: CancellationTokenSource
}


// Each document/parent resource service owns its own peer IDs and callbacks.
type PendingDc = { DcId: int; Label: string }

let private closePeerResources (pc: PeerConnection) =
    pc.Cts.Cancel()
    pc.State <- PcClosed
    lock pc (fun () ->
        try pc.IceAgent.Close() with _ -> ()
        if pc.AudioDecoder <> 0n then
            Platform.OpusCodec.destroyDecoder pc.AudioDecoder
            pc.AudioDecoder <- 0n
        if pc.AudioPlayback <> 0n then
            Platform.AudioPlayback.closePlayback pc.AudioPlayback
            pc.AudioPlayback <- 0n
        if pc.VideoSessionId <> 0 then
            Platform.VideoDecode.closeSession pc.VideoSessionId
            pc.VideoSessionId <- 0)
    try DtlsClientSession.close pc.DtlsSession with _ -> ()

let private eventBytes event =
    let text (value: string) = if isNull value then 0L else int64 value.Length * 2L
    32L +
        match event with
        | RtcIceCandidate(candidate, mid, _) -> text candidate + text mid
        | RtcConnectionStateChange state | RtcIceConnectionStateChange state | RtcError state -> text state
        | RtcDataChannelOpen(_, label) | RtcDataChannelMessage(_, label, _) -> text label
        | RtcDataChannelClose _ -> 0L
        | RtcTrack(kind, track, stream) -> text kind + text track + text stream

type Session(?onReady: unit -> unit) =
    let peerConnections = ConcurrentDictionary<int, PeerConnection>()
    let rtcEvents = System.Collections.Generic.Queue<int * RtcEventKind>()
    let pendingDataChannels = System.Collections.Generic.Dictionary<int, PendingDc list>()
    let mutable nextPcId = 0
    let mutable srtpPacketCount = 0
    let mutable disposed = false
    let mutable failed = false
    let mutable queuedBytes = 0L
    let eventLock = obj()
    let notify () =
        match onReady with
        | Some callback -> try callback() with _ -> ()
        | None -> ()
    let enqueue pcId kind requireLive =
        let mutable victims: PeerConnection[] = [||]
        let added =
            lock eventLock (fun () ->
                if disposed || failed || (requireLive && not (peerConnections.ContainsKey pcId)) then false
                else
                    let size = eventBytes kind
                    if rtcEvents.Count < 64 && size <= 16L * 1024L * 1024L - queuedBytes then
                        rtcEvents.Enqueue((pcId, kind))
                        queuedBytes <- queuedBytes + size
                    else
                        // Loss of ordered RTC events is terminal, not a successful partial stream.
                        failed <- true
                        victims <- peerConnections.Values |> Seq.toArray
                        peerConnections.Clear()
                        rtcEvents.Clear()
                        queuedBytes <- 0L
                        let error = RtcError "RTC event queue capacity exceeded; document RTC session closed"
                        for peer in victims do
                            rtcEvents.Enqueue((peer.Id, error))
                            queuedBytes <- queuedBytes + eventBytes error
                        if victims.Length < 64 && not (victims |> Array.exists (fun peer -> peer.Id = pcId)) then
                            rtcEvents.Enqueue((pcId, error))
                            queuedBytes <- queuedBytes + eventBytes error
                    true)
        if victims.Length <> 0 then
            lock pendingDataChannels (fun () -> pendingDataChannels.Clear())
            for peer in victims do closePeerResources peer
        if added then notify()
    member internal _.Peers = peerConnections
    member internal _.PendingChannels = pendingDataChannels
    member internal _.NextPeerId() =
        let id = Interlocked.Increment(&nextPcId)
        if id <= 0 then invalidOp "RTC peer IDs exhausted"
        id
    member internal _.NextPacketNumber() = Interlocked.Increment(&srtpPacketCount)
    member internal _.RegisterPeer(pc: PeerConnection) =
        lock eventLock (fun () ->
            if disposed || failed || peerConnections.Count >= 64 then false
            else
                peerConnections.[pc.Id] <- pc
                true)
    member internal _.IsDisposed = lock eventLock (fun () -> disposed || failed)
    member internal _.Enqueue(pcId, kind) = enqueue pcId kind true
    member internal _.EnqueueClosed(pcId) = enqueue pcId (RtcConnectionStateChange "closed") false
    member _.TryPeekEvent() =
        lock eventLock (fun () -> if rtcEvents.Count = 0 then None else Some (rtcEvents.Peek()))
    member _.TakeEvent() =
        lock eventLock (fun () ->
            if rtcEvents.Count = 0 then None
            else
                let item = rtcEvents.Dequeue()
                queuedBytes <- queuedBytes - eventBytes (snd item)
                Some item)
    member _.HasPendingEvents = lock eventLock (fun () -> rtcEvents.Count <> 0)
    member internal _.MarkDisposed() =
        lock eventLock (fun () ->
            disposed <- true
            rtcEvents.Clear()
            queuedBytes <- 0L)

// ============================================================================
// WebRTC operations — helpers always receive the owning session explicitly
// ============================================================================

/// Create a new RTCPeerConnection. Returns a session-local handle.
let private createPeerConnection (session: Session) (iceServers: string list) : int =
    if session.IsDisposed then raise (ObjectDisposedException(nameof Session))
    let id = session.NextPeerId()

    // Parse STUN servers
    let stunEndpoints =
        iceServers
        |> List.choose (fun s ->
            // Format: "stun:host:port" or "stun:host"
            let s = if s.StartsWith("stun:") then s.[5..] else s
            let parts = s.Split(':')
            if parts.Length >= 1 then
                try
                    let host = parts.[0]
                    let port = if parts.Length >= 2 then Int32.Parse(parts.[1]) else 3478
                    let addrs = Dns.GetHostAddresses(host)
                    if addrs.Length > 0 then Some (IPEndPoint(addrs.[0], port))
                    else None
                with _ -> None
            else None)

    let iceConfig = { IceAgentConfig.generate() with StunServers = stunEndpoints }
    let cert = DtlsCertificate.generateSelfSigned()
    let dtlsSession = DtlsClientSession.create cert
    let sctp = SctpAssociation(5000us, 5000us)

    let pc = {
        Id = id
        IceAgent = IceAgent(iceConfig)
        DtlsSession = dtlsSession
        SctpAssociation = sctp
        State = PcNew
        LocalDescription = ""
        RemoteDescription = ""
        DataChannels = Map.empty
        NextDcId = 1
        WantMedia = false
        SrtpCtx = None
        AudioDecoder = 0n
        AudioPlayback = 0n
        Vp8Depkt = None
        H264Depkt = None
        VideoSessionId = 0
        VideoNodeId = 0
        TracksEmitted = Set.empty
        AudioPTs = Set.empty
        VideoPTs = Set.empty
        Cts = new CancellationTokenSource()
    }

    if not (session.RegisterPeer pc) then
        closePeerResources pc
        invalidOp "RTC session is closed or its peer limit has been reached"

    // Listen for ICE candidates
    pc.IceAgent.OnCandidateGathered.Add(fun c ->
        let sdpStr = IceCandidate.toSdpString c
        session.Enqueue(id, RtcIceCandidate(sdpStr, "0", 0))
    )

    // Listen for ICE state changes
    pc.IceAgent.OnStateChanged.Add(fun s ->
        let stateStr =
            match s with
            | IceState.New -> "new"
            | IceState.Gathering -> "gathering"
            | IceState.Checking -> "checking"
            | IceState.Connected -> "connected"
            | IceState.Failed -> "failed"
            | IceState.Closed -> "closed"
        session.Enqueue(id, RtcIceConnectionStateChange stateStr)
    )

    id

/// Create an SDP offer for the peer connection
let private createOffer (session: Session) (pcId: int) : string =
    match session.Peers.TryGetValue(pcId) with
    | true, pc when not session.IsDisposed && not pc.Cts.IsCancellationRequested ->
        let fp = DtlsCertificate.getFingerprint pc.DtlsSession.Certificate
        // When creating our own offer: actpass. When answering remote offer: active
        let role = if pc.RemoteDescription <> "" then "active" else "actpass"
        let sdp = Sdp.generateOffer pc.IceAgent.LocalUfrag pc.IceAgent.LocalPwd fp pc.WantMedia role
        sdp
    | _ -> ""

/// Set the local description
let private setLocalDescription (session: Session) (pcId: int) (sdpType: string) (sdp: string) =
    match session.Peers.TryGetValue(pcId) with
    | true, pc when not session.IsDisposed && not pc.Cts.IsCancellationRequested ->
        lock pc (fun () ->
            if not pc.Cts.IsCancellationRequested then
                pc.LocalDescription <- sdp
                if sdpType = "offer" then pc.IceAgent.GatherCandidates())
    | _ -> ()

/// Handle an incoming SRTP packet: decrypt, parse RTP, dispatch to audio/video decoder
let private handleSrtpPacket (session: Session) (pc: PeerConnection) (data: byte array) =
    let n = session.NextPacketNumber()
    if n = 1 || n % 100 = 0 then eprintfn "[WebRTC] SRTP packet #%d (%d bytes)" n data.Length
    match pc.SrtpCtx with
    | None -> ()
    | Some _ when pc.Cts.IsCancellationRequested -> ()
    | Some srtpCtx ->
    let buffer = Array.copy data
    match Sfu.Protocols.Srtp.SrtpPacket.decrypt srtpCtx (buffer.AsMemory()) with
    | Error e ->
        if n <= 10 || n % 100 = 0 then eprintfn "[WebRTC] SRTP decrypt failed (#%d): %A" n e
    | Ok rtpPacket ->
        let ssrc = rtpPacket.Header.Ssrc.Value
        let pt = rtpPacket.Header.PayloadType.Value

        // PT mapping: check SDP-negotiated PTs first, then use heuristics for forwarded streams
        let isAudio = pc.AudioPTs.Contains pt || pt = 0uy || pt = 8uy || pt = 9uy || pt = 111uy
        let isVideo = (not isAudio) && (pc.VideoPTs.Contains pt || pt >= 96uy)

        if n <= 3 then eprintfn "[WebRTC] RTP pt=%d ssrc=%u seq=%d isAudio=%b isVideo=%b len=%d" pt ssrc rtpPacket.Header.SequenceNumber isAudio isVideo rtpPacket.Payload.Length

        // Fire ontrack for new SSRCs
        if not (pc.TracksEmitted.Contains ssrc) then
            pc.TracksEmitted <- Set.add ssrc pc.TracksEmitted
            let kind = if isAudio then "audio" elif isVideo then "video" else "unknown"
            let trackId = $"track_{ssrc}"
            let streamId = $"stream_{ssrc}"
            session.Enqueue(pc.Id, RtcTrack(kind, trackId, streamId))

        let payload = rtpPacket.Payload.ToArray()

        if isAudio && pt = 111uy then
            // Opus audio only (other audio codecs not supported)
            if pc.AudioDecoder <> 0n && pc.AudioPlayback <> 0n && payload.Length > 0 then
                let pcmBuf = Array.zeroCreate<int16> 11520
                let samples = Platform.OpusCodec.decode pc.AudioDecoder payload payload.Length pcmBuf 5760
                if samples > 0 then
                    Platform.AudioPlayback.writePcm pc.AudioPlayback pcmBuf (samples * 2)

        elif isVideo then
            // Lazy-init the video session
            if pc.VideoSessionId = 0 then
                pc.VideoSessionId <- Platform.VideoDecode.allocateSessionId()
                Platform.VideoDecode.openVideoWebRtc pc.VideoSessionId pc.VideoNodeId

            // Detect codec from RTP payload: VP8 has descriptor with X/S bits, H.264 has NALU type
            let firstByte = if payload.Length > 0 then int payload.[0] else 0
            let isH264Nalu = firstByte &&& 0x80 = 0 && (firstByte &&& 0x1F) >= 1 && (firstByte &&& 0x1F) <= 28
            // VP8 has bit pattern: X(1) R(1) N(1) S(1) in top nibble — S bit at 0x10 for start of partition
            let likelyVp8 = pt = 96uy || pt = 97uy

            if likelyVp8 then
                // VP8 depacketize
                if pc.Vp8Depkt.IsNone then
                    pc.Vp8Depkt <- Some (Sfu.Protocols.Rtp.Vp8Depacketizer())
                match pc.Vp8Depkt with
                | Some depkt ->
                    match depkt.HandlePacket(payload, rtpPacket.Header.SequenceNumber, rtpPacket.Header.Timestamp, rtpPacket.Header.Marker) with
                    | Some frame ->
                        if n % 100 = 0 || frame.IsKeyframe then
                            eprintfn "[WebRTC] VP8 frame %d bytes kf=%b ts=%d" frame.Data.Length frame.IsKeyframe frame.Timestamp
                        let sid = pc.VideoSessionId
                        let fdata = frame.Data
                        let fkf = frame.IsKeyframe
                        let fts = frame.Timestamp
                        ThreadPool.QueueUserWorkItem(fun _ ->
                            lock pc (fun () ->
                                if not pc.Cts.IsCancellationRequested then
                                    Platform.VideoDecode.feedWebRtcFrame sid fdata fkf fts)
                        ) |> ignore
                    | None -> ()
                | None -> ()
            else
                // H.264 depacketize
                if pc.H264Depkt.IsNone then
                    pc.H264Depkt <- Some (Sfu.Protocols.Rtp.H264Depacketizer())
                    eprintfn "[WebRTC] H.264 depacketizer initialized for PT=%d" pt
                match pc.H264Depkt with
                | Some depkt ->
                    match (try depkt.HandlePacket(payload, rtpPacket.Header.SequenceNumber, rtpPacket.Header.Timestamp, rtpPacket.Header.Marker) with ex -> eprintfn "[WebRTC] H264 depkt error: %s" ex.Message; None) with
                    | Some annexB ->
                        let isKf = annexB.Length > 4 && (annexB.[4] &&& 0x1Fuy) = 5uy
                        if n % 100 = 0 || isKf then
                            eprintfn "[WebRTC] H.264 frame %d bytes kf=%b ts=%d" annexB.Length isKf rtpPacket.Header.Timestamp
                        // Feed to the video session asynchronously to not block the rx loop
                        let sid = pc.VideoSessionId
                        let ts = rtpPacket.Header.Timestamp
                        if n <= 3 then eprintfn "[WebRTC] queueing H264 frame %d bytes to session %d" annexB.Length sid
                        ThreadPool.QueueUserWorkItem(fun _ ->
                            lock pc (fun () ->
                                if not pc.Cts.IsCancellationRequested then
                                    try Platform.VideoDecode.feedWebRtcFrame sid annexB isKf ts
                                    with ex -> eprintfn "[WebRTC] feedFrame error: %s" ex.Message)
                        ) |> ignore
                    | None -> ()
                | None -> ()
        else
            () // other payload types ignored

/// Internal: run ICE → DTLS → SCTP connection sequence
let private startConnection (session: Session) (pc: PeerConnection) =
    let ct = pc.Cts.Token
    let fail msg =
        if not ct.IsCancellationRequested then
            pc.State <- PcFailed
            session.Enqueue(pc.Id, RtcConnectionStateChange "failed")
            session.Enqueue(pc.Id, RtcError msg)

    // Phase 1: ICE connectivity checks
    // Ensure ICE socket is open (GatherCandidates may not have been called for server-initiated offers)
    lock pc (fun () ->
        if not ct.IsCancellationRequested && pc.IceAgent.Socket.IsNone then
            pc.IceAgent.GatherCandidates())
    let mutable iceConnected = false
    let iceDeadline = DateTime.UtcNow.AddSeconds(10.0)

    while not iceConnected && DateTime.UtcNow < iceDeadline && not ct.IsCancellationRequested do
        pc.IceAgent.SendBindingRequest()
        match pc.IceAgent.Socket with
        | Some sock ->
            sock.ReceiveTimeout <- 500
            let buf = Array.zeroCreate<byte> 2048
            let mutable ep: EndPoint = IPEndPoint(IPAddress.Any, 0)
            try
                let received = sock.ReceiveFrom(buf, &ep)
                let from = ep :?> IPEndPoint
                pc.IceAgent.HandlePacket buf.[..received-1] from |> ignore
            with
            | :? SocketException -> ()
        | None -> Thread.Sleep(100)
        iceConnected <- pc.IceAgent.State = IceState.Connected

    if not iceConnected then
        fail "ICE connectivity check timed out"
    else

    eprintfn "[WebRTC] ICE connected, starting DTLS client handshake..."

    // Phase 2: DTLS handshake (client role)
    let sendDtls (data: byte array) =
        eprintfn "[WebRTC] DTLS send %d bytes" data.Length
        pc.IceAgent.SendData data
    let dtlsTask = DtlsClientSession.startClientHandshake pc.DtlsSession sendDtls ct

    // Feed incoming packets to DTLS — keep running for entire connection lifetime
    Task.Run(fun () ->
        let mutable rxCount = 0
        match pc.IceAgent.Socket with
        | Some sock ->
            while pc.State <> PcClosed && pc.State <> PcFailed && not ct.IsCancellationRequested do
                sock.ReceiveTimeout <- 500
                let buf = Array.zeroCreate<byte> 2048
                let mutable ep: EndPoint = IPEndPoint(IPAddress.Any, 0)
                try
                    let received = sock.ReceiveFrom(buf, &ep)
                    rxCount <- rxCount + 1
                    if rxCount % 500 = 0 then eprintfn "[WebRTC] ICE rx loop: %d packets (state=%A)" rxCount pc.State
                    let pktData = buf.[..received-1]
                    let from = ep :?> IPEndPoint
                    if not (pc.IceAgent.HandlePacket pktData from) then
                        let b0 = pktData.[0]
                        if b0 >= 20uy && b0 <= 63uy then
                            // DTLS record (content type 23 = application data after handshake)
                            if b0 = 23uy then eprintfn "[WebRTC] DTLS app-data %d bytes" pktData.Length
                            DtlsClientSession.handleIncomingPacket pc.DtlsSession pktData
                        elif b0 >= 128uy && b0 <= 191uy && pktData.Length >= 12 then
                            // SRTP/SRTCP — decrypt and dispatch
                            lock pc (fun () -> handleSrtpPacket session pc pktData)
                        else
                            () // unknown, ignore
                with
                | :? SocketException -> ()
                | :? ObjectDisposedException -> ()
                | ex -> eprintfn "[WebRTC] ICE rx error: %s" ex.Message
        | None -> ()
    , ct) |> ignore

    eprintfn "[WebRTC] Waiting for DTLS handshake result..."
    let dtlsResult = dtlsTask.GetAwaiter().GetResult()
    eprintfn "[WebRTC] DTLS result: %A" (match dtlsResult with Ok _ -> "Ok" | Error e -> $"Error: {e}")

    match dtlsResult with
    | Error e -> fail $"DTLS failed: {e}"
    | Ok _ when ct.IsCancellationRequested -> ()
    | Ok keys ->

    // Set up SRTP context for media decryption (client role: we decrypt server-sent media)
    pc.SrtpCtx <- Some (Sfu.Protocols.Srtp.SrtpContext.create keys false)

    // Initialize owned media only if close has not already won.
    lock pc (fun () ->
        if pc.WantMedia && not ct.IsCancellationRequested then
            try pc.AudioDecoder <- Platform.OpusCodec.createDecoder() with _ -> ()
            try pc.AudioPlayback <- Platform.AudioPlayback.openPlayback() with _ -> ()
            pc.VideoSessionId <- Platform.VideoDecode.allocateSessionId()
            Platform.VideoDecode.openVideoWebRtc pc.VideoSessionId pc.VideoNodeId
            pc.Vp8Depkt <- Some (Sfu.Protocols.Rtp.Vp8Depacketizer()))

    match DtlsClientSession.getTransport pc.DtlsSession with
    | None ->
        fail "DTLS transport unavailable"
    | Some dtlsTransport ->

    eprintfn "[WebRTC] DTLS connected, starting SCTP..."

    // Phase 3: SCTP handshake over DTLS
    // If we received an offer (server-initiated), don't send INIT — wait for server's INIT
    // If we sent an offer (we initiate), send INIT
    if pc.RemoteDescription = "" || not (pc.RemoteDescription.Contains("m=application")) then
        let initPacket = pc.SctpAssociation.CreateInit()
        eprintfn "[WebRTC] SCTP INIT %d bytes (we initiate)" initPacket.Length
        dtlsTransport.Send(ReadOnlySpan initPacket)
    else
        eprintfn "[WebRTC] SCTP waiting for remote INIT (server-initiated)"

    let mutable sctpDone = false
    let sctpDeadline = DateTime.UtcNow.AddSeconds(5.0)
    let recvBuf = Array.zeroCreate<byte> 4096

    while not sctpDone && DateTime.UtcNow < sctpDeadline && not ct.IsCancellationRequested do
        try
            eprintfn "[WebRTC] SCTP Receive() calling..."
            let received = dtlsTransport.Receive(recvBuf, 0, recvBuf.Length, 1000)
            eprintfn "[WebRTC] SCTP Receive() returned %d" received
            if received > 0 then
                let hex = String.concat " " [for i in 0..min 19 (received-1) -> sprintf "%02x" recvBuf.[i]]
                match pc.SctpAssociation.HandlePacket (ReadOnlySpan(recvBuf, 0, received)) with
                | Some resp ->
                    let respHex = String.concat " " [for i in 0..resp.Length-1 -> sprintf "%02x" resp.[i]]
                    eprintfn "[WebRTC] SCTP resp (%d): %s" resp.Length respHex
                    dtlsTransport.Send(ReadOnlySpan resp)
                | None ->
                    eprintfn "[WebRTC] SCTP: recv %d → None (hex: %s)" received hex
                if pc.SctpAssociation.State = SctpEstablished then
                    sctpDone <- true
        with _ -> ()

    if not sctpDone || ct.IsCancellationRequested then
        fail "SCTP handshake timed out"
    else

    // Connection established!
    eprintfn "[WebRTC] Connection ESTABLISHED (ICE+DTLS+SCTP complete)"
    if not ct.IsCancellationRequested then
        pc.State <- PcConnected
        session.Enqueue(pc.Id, RtcConnectionStateChange "connected")

    // Open pending DataChannels (pre-connection ones)
    let pending =
        lock session.PendingChannels (fun () ->
            match session.PendingChannels.TryGetValue(pc.Id) with
            | true, channels ->
                session.PendingChannels.Remove(pc.Id) |> ignore
                channels
            | _ -> [])
    if not ct.IsCancellationRequested then
        lock pc (fun () ->
            if not ct.IsCancellationRequested then
                for pdc in pending do
                    let (streamId, packet) = pc.SctpAssociation.CreateDataChannel pdc.Label "" true
                    let dc = pc.SctpAssociation.Channels.[streamId]
                    pc.DataChannels <- Map.add pdc.DcId dc pc.DataChannels
                    dtlsTransport.Send(ReadOnlySpan packet))

    // Start SCTP receive loop
    Task.Run(fun () ->
        let buf = Array.zeroCreate<byte> 65536
        while pc.State = PcConnected && not ct.IsCancellationRequested do
            try
                let received = dtlsTransport.Receive(buf, 0, buf.Length, 1000)
                if received > 0 then
                    let chunkType = if received >= 13 then int buf.[12] else -1
                    let hex = if received <= 40 then String.concat " " [for i in 0..received-1 -> sprintf "%02x" buf.[i]] else sprintf "%d bytes" received
                    eprintfn "[WebRTC] Post-conn SCTP chunk=%d %s" chunkType hex
                    match pc.SctpAssociation.HandlePacket (ReadOnlySpan(buf, 0, received)) with
                    | Some resp -> dtlsTransport.Send(ReadOnlySpan resp)
                    | None -> ()

                    let mutable ev = Unchecked.defaultof<SctpEvent>
                    while pc.SctpAssociation.Events.TryDequeue(&ev) do
                        match ev with
                        | SctpEstablishedEvent -> ()
                        | DataChannelOpened(streamId, label, _proto) ->
                            eprintfn "[WebRTC] DataChannel opened: stream=%d label=%s" streamId label
                            // Send DCEP ACK
                            let ackPacket = pc.SctpAssociation.SendDcep streamId [| 0x02uy |]
                            try dtlsTransport.Send(ReadOnlySpan ackPacket) with _ -> ()
                            let dcId =
                                match pc.DataChannels |> Map.tryFindKey (fun _ dc -> dc.StreamId = streamId) with
                                | Some existing -> existing
                                | None ->
                                    let id = pc.NextDcId
                                    pc.NextDcId <- pc.NextDcId + 1
                                    pc.DataChannels <- Map.add id (pc.SctpAssociation.Channels.[streamId]) pc.DataChannels
                                    id
                            session.Enqueue(pc.Id, RtcDataChannelOpen(dcId, label))
                        | DataChannelMessage(streamId, msgData, isBinary) ->
                            let dcId =
                                pc.DataChannels
                                |> Map.tryFindKey (fun _ dc -> dc.StreamId = streamId)
                                |> Option.defaultValue 0
                            if dcId > 0 then
                                let msg = if isBinary then Convert.ToBase64String(msgData) else Text.Encoding.UTF8.GetString(msgData)
                                session.Enqueue(pc.Id, RtcDataChannelMessage(dcId, msg, isBinary))
                        | DataChannelClosed streamId ->
                            let dcId =
                                pc.DataChannels
                                |> Map.tryFindKey (fun _ dc -> dc.StreamId = streamId)
                                |> Option.defaultValue 0
                            if dcId > 0 then
                                session.Enqueue(pc.Id, RtcDataChannelClose dcId)
            with
            | :? ObjectDisposedException -> ()
            | _ -> ()
    , ct) |> ignore


/// Set the remote description and initiate connection
let private setRemoteDescription (session: Session) (pcId: int) (sdpType: string) (sdp: string) =
    match session.Peers.TryGetValue(pcId) with
    | true, pc when not session.IsDisposed && not pc.Cts.IsCancellationRequested ->
        pc.RemoteDescription <- sdp
        pc.State <- PcConnecting
        session.Enqueue(pcId, RtcConnectionStateChange "connecting")

        if sdpType = "answer" || sdpType = "offer" then
            // Parse SDP (works for both offer and answer — we extract ICE creds + candidates + PT maps)
            let answer = Sdp.parseAnswer sdp
            pc.IceAgent.SetRemoteCredentials answer.IceUfrag answer.IcePwd
            pc.AudioPTs <- answer.AudioPTs
            pc.VideoPTs <- answer.VideoPTs
            eprintfn "[WebRTC] SDP: ufrag=%s pwd=%s fp=%s candidates=%d aPT=%A vPT=%A" answer.IceUfrag answer.IcePwd (answer.Fingerprint.Substring(0, min 20 answer.Fingerprint.Length)) answer.Candidates.Length answer.AudioPTs answer.VideoPTs
            Console.Error.Flush()

            eprintfn "[WebRTC] parsing %d candidates" answer.Candidates.Length
            Console.Error.Flush()
            for (addr, port) in answer.Candidates do
                eprintfn "[WebRTC] candidate %s:%d" addr port
                try
                    let ip = IPAddress.Parse(addr)
                    pc.IceAgent.SetRemoteCandidate(IPEndPoint(ip, port))
                    eprintfn "[WebRTC] candidate set ok"
                with ex -> eprintfn "[WebRTC] candidate error: %s" ex.Message
            eprintfn "[WebRTC] candidates done, starting thread"
            let t = Thread(fun () ->
                try
                    if not pc.Cts.IsCancellationRequested then startConnection session pc
                with ex ->
                    eprintfn "[WebRTC] startConnection exception: %s" ex.Message
                    if not pc.Cts.IsCancellationRequested then pc.State <- PcFailed
                    if not pc.Cts.IsCancellationRequested then
                        session.Enqueue(pc.Id, RtcConnectionStateChange "failed")
                        session.Enqueue(pc.Id, RtcError ex.Message))
            t.IsBackground <- true
            t.Start()
    | _ -> ()

/// Create a DataChannel on the peer connection. Returns dcId.
let private createDataChannel (session: Session) (pcId: int) (label: string) : int =
    match session.Peers.TryGetValue(pcId) with
    | true, pc when not session.IsDisposed && not pc.Cts.IsCancellationRequested ->
        lock pc (fun () ->
            if pc.Cts.IsCancellationRequested then 0 else
            let dcId = pc.NextDcId
            pc.NextDcId <- pc.NextDcId + 1
            if pc.State = PcConnected then
                let (streamId, packet) = pc.SctpAssociation.CreateDataChannel label "" true
                let dc = pc.SctpAssociation.Channels.[streamId]
                pc.DataChannels <- Map.add dcId dc pc.DataChannels
                match DtlsClientSession.getTransport pc.DtlsSession with
                | Some transport -> transport.Send(ReadOnlySpan packet)
                | None -> ()
            else
                lock session.PendingChannels (fun () ->
                    let existing = match session.PendingChannels.TryGetValue(pcId) with true, v -> v | _ -> []
                    session.PendingChannels.[pcId] <- existing @ [{ DcId = dcId; Label = label }])
            dcId)
    | _ -> 0

/// Send a string message on a DataChannel
let private sendDataChannelMessage (session: Session) (pcId: int) (dcId: int) (message: string) =
    match session.Peers.TryGetValue(pcId) with
    | true, pc when not session.IsDisposed && not pc.Cts.IsCancellationRequested ->
        lock pc (fun () ->
            if not pc.Cts.IsCancellationRequested then
                match Map.tryFind dcId pc.DataChannels, DtlsClientSession.getTransport pc.DtlsSession with
                | Some dc, Some transport ->
                    let packet = pc.SctpAssociation.SendString dc.StreamId message
                    transport.Send(ReadOnlySpan packet)
                | _ -> ())
    | _ -> ()

/// Add a remote ICE candidate
let private addIceCandidate (session: Session) (pcId: int) (candidateStr: string) (_sdpMid: string) =
    match session.Peers.TryGetValue(pcId) with
    | true, pc when not session.IsDisposed && not pc.Cts.IsCancellationRequested ->
        // Parse candidate string: "candidate:foundation component protocol priority address port typ type ..."
        let parts = candidateStr.Split(' ')
        if parts.Length >= 5 then
            try
                // parts: [candidate:foundation, component, protocol, priority, address, port, ...]
                let addr = parts.[4]
                let port = Int32.Parse(parts.[5])
                let ip = IPAddress.Parse(addr)
                pc.IceAgent.SetRemoteCandidate(IPEndPoint(ip, port))
            with _ -> ()
    | _ -> ()

/// Get the connection state as a string
let private getConnectionState (session: Session) (pcId: int) : string =
    match session.Peers.TryGetValue(pcId) with
    | true, pc ->
        match pc.State with
        | PcNew -> "new"
        | PcConnecting -> "connecting"
        | PcConnected -> "connected"
        | PcDisconnected -> "disconnected"
        | PcFailed -> "failed"
        | PcClosed -> "closed"
    | _ -> "closed"

/// Get the ICE connection state
let private getIceConnectionState (session: Session) (pcId: int) : string =
    match session.Peers.TryGetValue(pcId) with
    | true, pc ->
        match pc.IceAgent.State with
        | IceState.New -> "new"
        | IceState.Gathering -> "new"
        | IceState.Checking -> "checking"
        | IceState.Connected -> "connected"
        | IceState.Failed -> "failed"
        | IceState.Closed -> "closed"
    | _ -> "closed"

/// Enable media receive for a peer connection (call before createOffer)
let private enableMedia (session: Session) (pcId: int) =
    match session.Peers.TryGetValue(pcId) with
    | true, pc when not pc.Cts.IsCancellationRequested -> pc.WantMedia <- true
    | _ -> ()

/// Set the DOM node ID for video display (called when srcObject is set on a <video> element)
let private setVideoNodeId (session: Session) (pcId: int) (nodeId: int) =
    match session.Peers.TryGetValue(pcId) with
    | true, pc ->
        lock pc (fun () ->
            if not pc.Cts.IsCancellationRequested then
                pc.VideoNodeId <- nodeId
                if pc.VideoSessionId > 0 then
                    Platform.VideoDecode.openVideoWebRtc pc.VideoSessionId nodeId)
    | _ -> ()

/// Close a peer connection
/// Cancel first, then wait for in-progress SRTP decode and queued video writes
/// before freeing this peer's native decoder, playback stream and video session.
let private closePeerConnection (session: Session) (pcId: int) =
    match session.Peers.TryRemove(pcId) with
    | true, pc ->
        pc.Cts.Cancel()
        lock session.PendingChannels (fun () ->
            session.PendingChannels.Remove(pcId) |> ignore)
        closePeerResources pc
        session.EnqueueClosed pcId
    | _ -> ()

type Session with
    member this.CreatePeerConnection(iceServers) = createPeerConnection this iceServers
    member this.CreateOffer(pcId) = createOffer this pcId
    member this.SetLocalDescription(pcId, sdpType, sdp) = setLocalDescription this pcId sdpType sdp
    member this.SetRemoteDescription(pcId, sdpType, sdp) = setRemoteDescription this pcId sdpType sdp
    member this.CreateDataChannel(pcId, label) = createDataChannel this pcId label
    member this.SendDataChannelMessage(pcId, dcId, message) = sendDataChannelMessage this pcId dcId message
    member this.AddIceCandidate(pcId, candidate, sdpMid) = addIceCandidate this pcId candidate sdpMid
    member this.GetConnectionState(pcId) = getConnectionState this pcId
    member this.GetIceConnectionState(pcId) = getIceConnectionState this pcId
    member this.EnableMedia(pcId) = enableMedia this pcId
    member this.SetVideoNodeId(pcId, nodeId) = setVideoNodeId this pcId nodeId
    member this.ClosePeerConnection(pcId) = closePeerConnection this pcId
    member this.Dispose() =
        this.MarkDisposed()
        for pcId in this.Peers.Keys do closePeerConnection this pcId
        lock this.PendingChannels (fun () -> this.PendingChannels.Clear())

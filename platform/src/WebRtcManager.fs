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


// ============================================================================
// WebRtcManager — manages peer connections and produces events
// ============================================================================

let mutable private peerConnections = ConcurrentDictionary<int, PeerConnection>()
let mutable private rtcEvents = ConcurrentQueue<int * RtcEventKind>()
let mutable private nextPcId = 1

let getEvents () = rtcEvents
let hasPendingEvents () = not rtcEvents.IsEmpty

/// Create a new RTCPeerConnection. Returns handle.
let createPeerConnection (iceServers: string list) : int =
    let id = nextPcId
    nextPcId <- nextPcId + 1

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

    peerConnections.[id] <- pc

    // Listen for ICE candidates
    pc.IceAgent.OnCandidateGathered.Add(fun c ->
        let sdpStr = IceCandidate.toSdpString c
        rtcEvents.Enqueue((id, RtcIceCandidate(sdpStr, "0", 0)))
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
        rtcEvents.Enqueue((id, RtcIceConnectionStateChange stateStr))
    )

    id

/// Create an SDP offer for the peer connection
let createOffer (pcId: int) : string =
    match peerConnections.TryGetValue(pcId) with
    | true, pc ->
        let fp = DtlsCertificate.getFingerprint pc.DtlsSession.Certificate
        // When creating our own offer: actpass. When answering remote offer: active
        let role = if pc.RemoteDescription <> "" then "active" else "actpass"
        let sdp = Sdp.generateOffer pc.IceAgent.LocalUfrag pc.IceAgent.LocalPwd fp pc.WantMedia role
        sdp
    | _ -> ""

/// Set the local description
let setLocalDescription (pcId: int) (sdpType: string) (sdp: string) =
    match peerConnections.TryGetValue(pcId) with
    | true, pc ->
        pc.LocalDescription <- sdp
        // If this is an offer, start gathering candidates
        if sdpType = "offer" then
            pc.IceAgent.GatherCandidates()
    | _ -> ()

/// Pending DataChannel (pre-connection): label + dcId, no stream yet
type PendingDc = { DcId: int; Label: string }
let mutable private pendingDataChannels = System.Collections.Generic.Dictionary<int, PendingDc list>()

let mutable private srtpPacketCount = 0

/// Handle an incoming SRTP packet: decrypt, parse RTP, dispatch to audio/video decoder
let private handleSrtpPacket (pc: PeerConnection) (data: byte array) =
    srtpPacketCount <- srtpPacketCount + 1
    let n = srtpPacketCount
    if n = 1 || n % 100 = 0 then eprintfn "[WebRTC] SRTP packet #%d (%d bytes)" n data.Length
    match pc.SrtpCtx with
    | None -> ()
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
            rtcEvents.Enqueue((pc.Id, RtcTrack(kind, trackId, streamId)))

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
                pc.VideoSessionId <- 9000 + pc.Id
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
                        System.Threading.ThreadPool.QueueUserWorkItem(fun _ ->
                            Platform.VideoDecode.feedWebRtcFrame sid fdata fkf fts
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
                        System.Threading.ThreadPool.QueueUserWorkItem(fun _ ->
                            if sid > 0 then eprintfn "[WebRTC] feedFrame callback sid=%d len=%d" sid annexB.Length
                            try Platform.VideoDecode.feedWebRtcFrame sid annexB isKf ts
                            with ex -> eprintfn "[WebRTC] feedFrame error: %s" ex.Message
                        ) |> ignore
                    | None -> ()
                | None -> ()
        else
            () // other payload types ignored

/// Internal: run ICE → DTLS → SCTP connection sequence
let private startConnection (pc: PeerConnection) =
    let ct = pc.Cts.Token
    let fail msg =
        pc.State <- PcFailed
        rtcEvents.Enqueue((pc.Id, RtcConnectionStateChange "failed"))
        rtcEvents.Enqueue((pc.Id, RtcError msg))

    // Phase 1: ICE connectivity checks
    // Ensure ICE socket is open (GatherCandidates may not have been called for server-initiated offers)
    if pc.IceAgent.Socket.IsNone then
        pc.IceAgent.GatherCandidates()
    let mutable iceConnected = false
    let iceDeadline = DateTime.UtcNow.AddSeconds(10.0)

    let dbg s = try IO.File.AppendAllText("/home/dave/Dev/browser-webrtc/.tmp/ice-trace.txt", s + "\n") with _ -> ()
    dbg (sprintf "ICE start: socket=%b localEp=%A remoteEp=%A" pc.IceAgent.Socket.IsSome pc.IceAgent.LocalEndpoint pc.IceAgent.NominatedEndpoint)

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
                dbg (sprintf "ICE recv %d bytes from %A byte0=%d" received from (int buf.[0]))
                let handled = pc.IceAgent.HandlePacket buf.[..received-1] from
                dbg (sprintf "ICE handled=%b state=%A" handled pc.IceAgent.State)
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
                            handleSrtpPacket pc pktData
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
    | Error e ->
        fail $"DTLS failed: {e}"
    | Ok keys ->

    // Set up SRTP context for media decryption (client role: we decrypt server-sent media)
    pc.SrtpCtx <- Some (Sfu.Protocols.Srtp.SrtpContext.create keys false)

    // Initialize media decoders if we want media
    if pc.WantMedia then
        try pc.AudioDecoder <- Platform.OpusCodec.createDecoder() with _ -> ()
        try pc.AudioPlayback <- Platform.AudioPlayback.openPlayback() with _ -> ()
        // Video: a VideoDecode session for the remote track (no decoder yet: frames are dropped)
        pc.VideoSessionId <- 9000 + pc.Id  // unique session ID in VideoDecode space
        Platform.VideoDecode.openVideoWebRtc pc.VideoSessionId pc.VideoNodeId
        pc.Vp8Depkt <- Some (Sfu.Protocols.Rtp.Vp8Depacketizer())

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

    if not sctpDone then
        fail "SCTP handshake timed out"
    else

    // Connection established!
    eprintfn "[WebRTC] Connection ESTABLISHED (ICE+DTLS+SCTP complete)"
    pc.State <- PcConnected
    rtcEvents.Enqueue((pc.Id, RtcConnectionStateChange "connected"))

    // Open pending DataChannels (pre-connection ones)
    match pendingDataChannels.TryGetValue(pc.Id) with
    | true, pending ->
        for pdc in pending do
            let (streamId, packet) = pc.SctpAssociation.CreateDataChannel pdc.Label "" true
            let dc = pc.SctpAssociation.Channels.[streamId]
            pc.DataChannels <- Map.add pdc.DcId dc pc.DataChannels
            dtlsTransport.Send(ReadOnlySpan packet)
        pendingDataChannels.Remove(pc.Id) |> ignore
    | _ -> ()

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
                            rtcEvents.Enqueue((pc.Id, RtcDataChannelOpen(dcId, label)))
                        | DataChannelMessage(streamId, msgData, isBinary) ->
                            let dcId =
                                pc.DataChannels
                                |> Map.tryFindKey (fun _ dc -> dc.StreamId = streamId)
                                |> Option.defaultValue 0
                            if dcId > 0 then
                                let msg = if isBinary then Convert.ToBase64String(msgData) else Text.Encoding.UTF8.GetString(msgData)
                                rtcEvents.Enqueue((pc.Id, RtcDataChannelMessage(dcId, msg, isBinary)))
                        | DataChannelClosed streamId ->
                            let dcId =
                                pc.DataChannels
                                |> Map.tryFindKey (fun _ dc -> dc.StreamId = streamId)
                                |> Option.defaultValue 0
                            if dcId > 0 then
                                rtcEvents.Enqueue((pc.Id, RtcDataChannelClose dcId))
            with
            | :? ObjectDisposedException -> ()
            | _ -> ()
    , ct) |> ignore


/// Set the remote description and initiate connection
let setRemoteDescription (pcId: int) (sdpType: string) (sdp: string) =
    match peerConnections.TryGetValue(pcId) with
    | true, pc ->
        pc.RemoteDescription <- sdp
        pc.State <- PcConnecting
        rtcEvents.Enqueue((pcId, RtcConnectionStateChange "connecting"))

        if sdpType = "answer" || sdpType = "offer" then
            // Parse SDP (works for both offer and answer — we extract ICE creds + candidates + PT maps)
            try IO.File.WriteAllText("/home/dave/Dev/browser-webrtc/.tmp/remote-sdp.txt", sdp) with _ -> ()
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
                try startConnection pc
                with ex ->
                    eprintfn "[WebRTC] startConnection exception: %s" ex.Message
                    pc.State <- PcFailed
                    rtcEvents.Enqueue((pc.Id, RtcConnectionStateChange "failed"))
                    rtcEvents.Enqueue((pc.Id, RtcError ex.Message)))
            t.IsBackground <- true
            t.Start()
    | _ -> ()

/// Create a DataChannel on the peer connection. Returns dcId.
let createDataChannel (pcId: int) (label: string) : int =
    match peerConnections.TryGetValue(pcId) with
    | true, pc ->
        let dcId = pc.NextDcId
        pc.NextDcId <- pc.NextDcId + 1

        if pc.State = PcConnected then
            // Already connected — send DCEP OPEN now
            let (streamId, packet) = pc.SctpAssociation.CreateDataChannel label "" true
            let dc = pc.SctpAssociation.Channels.[streamId]
            pc.DataChannels <- Map.add dcId dc pc.DataChannels
            match DtlsClientSession.getTransport pc.DtlsSession with
            | Some transport -> transport.Send(ReadOnlySpan packet)
            | None -> ()
        else
            // Pre-connection — store pending, will open after SCTP established
            let existing = match pendingDataChannels.TryGetValue(pcId) with true, v -> v | _ -> []
            pendingDataChannels.[pcId] <- existing @ [{ DcId = dcId; Label = label }]

        dcId
    | _ -> 0

/// Send a string message on a DataChannel
let sendDataChannelMessage (pcId: int) (dcId: int) (message: string) =
    match peerConnections.TryGetValue(pcId) with
    | true, pc ->
        match Map.tryFind dcId pc.DataChannels with
        | Some dc ->
            match DtlsClientSession.getTransport pc.DtlsSession with
            | Some transport ->
                let packet = pc.SctpAssociation.SendString dc.StreamId message
                transport.Send(ReadOnlySpan packet)
            | None -> ()
        | None -> ()
    | _ -> ()

/// Add a remote ICE candidate
let addIceCandidate (pcId: int) (candidateStr: string) (sdpMid: string) =
    match peerConnections.TryGetValue(pcId) with
    | true, pc ->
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
let getConnectionState (pcId: int) : string =
    match peerConnections.TryGetValue(pcId) with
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
let getIceConnectionState (pcId: int) : string =
    match peerConnections.TryGetValue(pcId) with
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
let getPeerConnection (pcId: int) : PeerConnection option =
    match peerConnections.TryGetValue(pcId) with
    | true, pc -> Some pc
    | _ -> None

let enableMedia (pcId: int) =
    match peerConnections.TryGetValue(pcId) with
    | true, pc -> pc.WantMedia <- true
    | _ -> ()

/// Set the DOM node ID for video display (called when srcObject is set on a <video> element)
let setVideoNodeId (pcId: int) (nodeId: int) =
    match peerConnections.TryGetValue(pcId) with
    | true, pc ->
        pc.VideoNodeId <- nodeId
        // If session already created, update the mapping
        if pc.VideoSessionId > 0 then
            // Re-register with correct nodeId in VideoDecode
            Platform.VideoDecode.openVideoWebRtc pc.VideoSessionId nodeId
    | _ -> ()

/// Close a peer connection
let closePeerConnection (pcId: int) =
    match peerConnections.TryGetValue(pcId) with
    | true, pc ->
        pc.State <- PcClosed
        pc.Cts.Cancel()
        DtlsClientSession.close pc.DtlsSession
        pc.IceAgent.Close()
        peerConnections.TryRemove(pcId) |> ignore
        rtcEvents.Enqueue((pcId, RtcConnectionStateChange "closed"))
    | _ -> ()

/// Reset all state (for tab navigation)
let resetState () =
    for kv in peerConnections do
        try closePeerConnection kv.Key with _ -> ()
    peerConnections <- ConcurrentDictionary<int, PeerConnection>()
    rtcEvents <- ConcurrentQueue<int * RtcEventKind>()
    nextPcId <- 1

/// Per-tab state snapshot (for tab switching)
type RtcTabState = {
    PeerConnections: ConcurrentDictionary<int, PeerConnection>
    RtcEvents: ConcurrentQueue<int * RtcEventKind>
    NextPcId: int
}

let saveState () : RtcTabState = {
    PeerConnections = peerConnections
    RtcEvents = rtcEvents
    NextPcId = nextPcId
}

let restoreState (s: RtcTabState) =
    peerConnections <- s.PeerConnections
    rtcEvents <- s.RtcEvents
    nextPcId <- s.NextPcId

let freshState () : RtcTabState = {
    PeerConnections = ConcurrentDictionary<int, PeerConnection>()
    RtcEvents = ConcurrentQueue<int * RtcEventKind>()
    NextPcId = 1
}

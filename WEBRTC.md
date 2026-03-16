# WebRTC Implementation

## Architecture

```
┌──────────────────────────────────────────────────────┐
│ Browser Process (F#/.NET)                            │
│                                                      │
│  JS Runtime ◄──► BrowserDomBridge ($bc_rtc_* builtins)
│                        │                             │
│                  WebRtcManager.fs                     │
│                   (peer state, event queue)           │
│                        │                             │
│              ┌─────────┼──────────┐                  │
│              │         │          │                  │
│         SDP codec  ICE agent  DTLS+SRTP             │
│         (from SFU) (client)  (from SFU)             │
│              │         │          │                  │
│              └─────────┼──────────┘                  │
│                        │                             │
│                   UDP socket                         │
│                                                      │
│  Video: vid-decoder subprocess (VID_OP_DECODE_RAW)   │
│         FFmpeg avcodec → BGRA in shared memfd slots  │
│  Audio: PipeWire ◄─► Opus codec (libopus P/Invoke)   │
└──────────────────────────────────────────────────────┘
```

## Files

### SFU protocol library (`../sfu/src/Sfu.Protocols/`)
Generic WebRTC protocol code shared between browser and SFU server:

| File | Purpose |
|---|---|
| `Ice/IceAgent.fs` | ICE controlling role — host/srflx gathering, STUN binding with UseCandidate, binding response/request handling |
| `Dtls/DtlsClient.fs` | DTLS client handshake via BouncyCastle DtlsClientProtocol — ECDSA+RSA cipher suites, SRTP keying material export |
| `Dtls/DtlsContext.fs` | Certificate generation, fingerprinting (existing) |
| `Dtls/DtlsHandshake.fs` | DTLS server handshake (existing, used by SFU) |
| `Srtp/SrtpContext.fs` | SRTP encrypt/decrypt with AES-CM + HMAC-SHA1 (existing) |
| `Srtp/SrtpPacket.fs` | RTP packet encrypt/decrypt wrappers (existing) |
| `Sctp/SctpAssociation.fs` | SCTP over DTLS — INIT/INIT-ACK/COOKIE-ECHO/COOKIE-ACK handshake, DATA/SACK, DCEP for DataChannel, CRC32c (little-endian), FORWARD_TSN_SUPPORTED |
| `Rtp/Vp8Depacketizer.fs` | VP8 RTP depacketization per RFC 7741 — frame reassembly from RTP packets |
| `Rtp/H264Depacketizer.fs` | H.264 RTP depacketization per RFC 6184 — Single NALU, STAP-A, FU-A → Annex B byte stream |

### Browser platform (`platform/src/`)

| File | Purpose |
|---|---|
| `WebRtcManager.fs` | PeerConnection state machine, SDP offer/answer, ICE→DTLS→SCTP connection lifecycle, SRTP receive + decrypt, VP8/H.264 dispatch, media event queue |
| `LiveKitSignaling.fs` | Minimal LiveKit protobuf signaling — JWT token gen (HS256), WS connection, join/offer/answer/trickle/ping-pong message encode/decode |
| `OpusCodec.fs` | P/Invoke wrapper for libopus.so.0 (48kHz stereo decode) |
| `AudioPlayback.fs` | P/Invoke wrapper for libpulse-simple.so.0 (PulseAudio output) |
| `VideoDecode.fs` | Extended with `VID_OP_DECODE_RAW` — sends raw H.264/VP8 frames to vid-decoder subprocess for direct avcodec decode (no container demux) |

### Browser app (`app/src/`)

| File | Purpose |
|---|---|
| `BrowserDomBridge.fs` | WebRTC builtins ($bc_rtc_*), JS prelude (RTCPeerConnection, RTCDataChannel, RTCSessionDescription, RTCIceCandidate, MediaStream, MediaStreamTrack), LiveKit join builtin ($bc_rtc_lk_join), event sweep + __Tick dispatch |

### Vid-decoder subprocess (`decoder/vid-decoder/`)

| File | Purpose |
|---|---|
| `protocol.h` | Added `VID_OP_DECODE_RAW` (op=5) — raw frame decode without container demux |
| `main.zig` | Added DECODE_RAW handler: lazy-init avcodec by codec_id, decode frame, sws_scale to BGRA in shared memfd slot |

### SFU server changes (`../sfu/`)

| File | Purpose |
|---|---|
| `Sfu.Domain/Types.fs` | Added `Application` to `MediaKind` enum |
| `Sfu.Signaling/SdpCodec.fs` | Handle `m=application` in SDP parse + answer generation |
| `Sfu.Server/PeerConnection.fs` | Added SCTP/DataChannel echo loop after DTLS handshake |

## What Works (verified with screenshots/logs)

### DataChannel Echo (our SFU)
Full round-trip: browser → SFU → echo → browser. Screenshot proof of "SUCCESS - DataChannel echo works!" message.

### LiveKit Interop (podman)
Connected to LiveKit running in podman container as an ACTIVE participant:
- JWT auth, protobuf signaling, ICE bidirectional trickle, DTLS 1.2 (ECDSA), SCTP DataChannel
- 374ms connect time, subscriber transport connected, DataChannels `_reliable` + `_lossy` opened
- SDP renegotiation when sender publishes (4327-byte offer with audio/video accepted)

### Media Receive Pipeline
`lk --publish-demo` (H.264) → LiveKit → our browser:
- **14,500+ SRTP packets** received and decrypted over 60+ seconds
- **H.264 video frames** depacketized from RTP (FU-A fragmentation reassembly)
- **320×180 BGRA frame decoded** by vid-decoder subprocess via `VID_OP_DECODE_RAW`
- Zero-copy output to shared memfd framebuffer slot

### Media Receive (our SFU, Chrome sender)
Chrome (headless, fake media) → our SFU → browser:
- `TRACK:video` and `TRACK:audio` events fired
- `ontrack` JS callback works
- VP8 depacketization proven (single keyframe 320×240)

## How to Run Tests

### Prerequisites
```bash
# LiveKit in podman
podman pull docker.io/livekit/livekit-server:latest
podman run -d --name livekit --network=host docker.io/livekit/livekit-server:latest --dev --bind 0.0.0.0

# LiveKit CLI (for tokens + test publishing)
curl -sSL https://get.livekit.io/cli | bash

# Xvfb (for headed browser on headless machine)
Xvfb :50 -screen 0 1024x768x24 &

# Vid-decoder (build in parent project)
cd ../browser/decoder/vid-decoder && zig build
```

### DataChannel echo test (our SFU)
```bash
# Terminal 1: start SFU
cd ../sfu && dotnet run --project src/Sfu.Server/Sfu.Server.fsproj

# Terminal 2: start browser
dotnet run --project app/App.fsproj -- file:///path/to/webrtc-test.html

# Screenshot to verify
dotnet fsi tools/browser-ctl.fsx screenshot /tmp/shot.png
```

### LiveKit video receive test
```bash
# Ensure LiveKit running
curl -s http://127.0.0.1:7880/ # should return "OK"

# Terminal 1: start browser (connects to LiveKit automatically)
DISPLAY=:50 BROWSER_VID_DECODER_PATH=../browser/decoder/vid-decoder/zig-out/bin/vid-decoder \
  dotnet run --project app/App.fsproj -- file:///path/to/.tmp/livekit-test.html

# Terminal 2: start demo publisher (after browser connects)
lk room join --api-key devkey --api-secret secret --identity sender1 \
  --publish-demo --url http://127.0.0.1:7880 test

# Check logs for decoded frames
grep "first decoded\|H.264 frame\|ICE rx loop" /path/to/browser.log
```

### Run existing tests (verify no regressions)
```bash
dotnet run --project app/App.fsproj -- --test
# Expected: 131/131 sim + 29/29 chrome + 44/44 storage
```

## Key Bugs Found and Fixed

1. **SDP candidate parsing**: field indices were off by 1 (address at index 4, port at 5, not 3/4)
2. **SCTP CRC32c endianness**: was big-endian, must be little-endian (Pion/Chrome/Firefox all use LE)
3. **ICE controlled role**: must transition to Connected when receiving valid STUN BindingRequest (not just BindingResponse)
4. **DTLS cipher suites**: LiveKit/Pion uses ECDSA certs → need TLS_ECDHE_ECDSA cipher suites
5. **DTLS setup role**: answer must say `setup:active` when answering a `setup:actpass` offer
6. **F# `let rec ... and` chain**: mutable values can't be in `and` bindings — caused `startConnection` to silently not run
7. **vid-decoder blocking rx loop**: `sendOpenStream` blocks the SRTP receive thread → moved video decode to ThreadPool
8. **vid-decoder `path_len` collision**: `VID_OP_DECODE_RAW` used `path_len` for codec_id but main loop reads that many bytes as path → use `reserved2` instead
9. **vid-decoder stack overflow**: 512KB frame buffer on stack → heap allocate
10. **LiveKit SDP mismatch**: renegotiation answer must match offer's media section count/order
11. **LiveKit SyncState**: causes nil pointer panic in LiveKit server — don't send it

## What's Remaining

### For visible video on screen
The decoded BGRA frames are in the shared memfd slots but not connected to a `<video>` DOM element:
1. The `VideoNodeId` on the PeerConnection needs to be set to the `<video>` element's DOM nodeId
2. `getFramebuffers()` in VideoDecode.fs already returns frames by nodeId — just needs the mapping
3. The paint loop (`Paint.fs`) already renders video framebuffers via `DrawImage` — just needs the `<video>` element to have `srcObject` set

### For audio playback
- OpusCodec + AudioPlayback are wired but LiveKit's demo sends non-Opus audio
- When Opus audio arrives (PT=111), it gets decoded and played through PulseAudio

### For complete LiveKit compatibility
- Handle more protobuf message types (track_subscribed, subscribed_quality_update)
- Send RTCP receiver reports (PLI for keyframe requests, NACK for packet loss)
- ICE keepalive (periodic STUN binding indications)

### For video capture + send (Phase 4)
- PipeWire/v4l2 camera capture
- VP8 encode via libvpx or H.264 via x264
- RTP packetization + SRTP encrypt
- Publisher PeerConnection for LiveKit

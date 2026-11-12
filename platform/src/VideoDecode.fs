/// Video playback sessions, without a decoder.
///
/// The browser has no video decoder: <video> reports every type as unsupported
/// (canPlayType "", MediaSource.isTypeSupported false, src loads end in
/// MEDIA_ERR_SRC_NOT_SUPPORTED), so no session ever gets metadata or a frame.
/// What stays is the bookkeeping a hardware decoder (VA-API) would plug into:
/// sessions per <video> node, deferred open, play/pause/close, wall-clock
/// pacing, the getters and the frame map paint reads. Without a decoder every
/// query answers "nothing decoded".
module Platform.VideoDecode

open System
open System.Collections.Generic
open Rbt.Renderer
open System.Threading

// ============================================================================
// Session state
// ============================================================================

type VideoState = Idle | Loading | Playing | Paused | Ended | ErrorState

type VideoSession = {
    mutable State: VideoState
    mutable Width: int                 // 0 until a decoder reports metadata
    mutable Height: int
    mutable DurationUs: int64
    mutable CurrentPtsUs: int64        // pts of the latest decoded frame
    mutable PlayStartWallUs: int64
    mutable PlayStartPtsUs: int64
    mutable Eof: bool
    mutable HasFirstFrame: bool
    mutable StreamBytes: int64         // bytes offered to the session (not kept: nothing decodes them)
    mutable StreamDone: bool
    NodeId: int
}

let private sessions = Dictionary<int, VideoSession>()
let private sessionsLock = obj()
let mutable private onReady: unit -> unit = ignore
// Shared by WebRTC and MSE: VideoDecode's session table is process-wide.
let mutable private nextSessionId = 0

let allocateSessionId () : int =
    let id = Interlocked.Increment(&nextSessionId)
    if id <= 0 then invalidOp "Video session IDs exhausted"
    id

/// Whether a decoder backs the sessions. There is none.
let decoderAvailable = false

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

let mutable private debugOpenStreamAttempts = 0
let mutable private debugErrors = 0
let mutable private debugLastNodeId = 0

let resetDebugStats () =
    debugOpenStreamAttempts <- 0
    debugErrors <- 0
    debugLastNodeId <- 0

/// Without a decoder no stream gets metadata and no frame is decoded.
let getDebugStats () = {
    OpenStreamAttempts = debugOpenStreamAttempts
    StreamMetadata = 0
    DecodeFrames = 0
    Errors = debugErrors
    LastWidth = 0
    LastHeight = 0
    LastNodeId = debugLastNodeId
    LastPtsUs = 0L
}

// ============================================================================
// Wall clock and pacing
// ============================================================================

let private wallClockUs () =
    Diagnostics.Stopwatch.GetTimestamp() * 1000000L / Diagnostics.Stopwatch.Frequency

/// Presentation time the session should show now.
let private targetPtsUs (s: VideoSession) =
    if s.State = Playing then s.PlayStartPtsUs + (wallClockUs() - s.PlayStartWallUs)
    else s.CurrentPtsUs

/// Whether a playing session is behind schedule and a decoder should produce its
/// next frame (the first frame as soon as metadata is known).
let private frameDue (s: VideoSession) =
    s.State = Playing && not s.Eof && s.Width > 0
    && (not s.HasFirstFrame || s.CurrentPtsUs < targetPtsUs s)

// ============================================================================
// Public API
// ============================================================================

/// Register the callback a decoder would call when a frame is ready to paint.
let init (onFrameReady: unit -> unit) =
    onReady <- onFrameReady

let private newSession nodeId = {
    State = Loading; Width = 0; Height = 0; DurationUs = 0L
    CurrentPtsUs = 0L; PlayStartWallUs = 0L; PlayStartPtsUs = 0L
    Eof = false; HasFirstFrame = false; StreamBytes = 0L; StreamDone = false
    NodeId = nodeId
}

/// Create a streaming session (MSE) whose open waits until data arrives.
let openVideoDeferred (sessionId: int) (nodeId: int) =
    lock sessionsLock (fun () -> sessions.[sessionId] <- newSession nodeId)

let private withSession (sessionId: int) (f: VideoSession -> unit) =
    lock sessionsLock (fun () ->
        match sessions.TryGetValue(sessionId) with
        | true, s -> f s
        | _ -> ())

/// Offer stream bytes to a session. Without a decoder they are counted, not kept.
let appendStreamBytes (sessionId: int) (count: int64) =
    withSession sessionId (fun s -> s.StreamBytes <- s.StreamBytes + count)

/// No more bytes will be offered.
let endStream (sessionId: int) =
    withSession sessionId (fun s -> s.StreamDone <- true)

/// Get session state and width.
let getSessionState (sessionId: int) : (VideoState * int) option =
    lock sessionsLock (fun () ->
        match sessions.TryGetValue(sessionId) with
        | true, s -> Some (s.State, s.Width)
        | _ -> None)

/// Open the stream once data is available. Without a decoder the open fails:
/// the session goes to ErrorState.
let triggerDeferredOpen (sessionId: int) =
    withSession sessionId (fun s ->
        if s.State <> ErrorState && s.Width = 0 && (s.StreamBytes > 0L || s.StreamDone) then
            debugOpenStreamAttempts <- debugOpenStreamAttempts + 1
            debugLastNodeId <- s.NodeId
            if not decoderAvailable then
                s.State <- ErrorState
                debugErrors <- debugErrors + 1)

/// Start playback (pacing starts from the current pts).
let play (sessionId: int) =
    withSession sessionId (fun s ->
        if s.State <> ErrorState then
            s.PlayStartWallUs <- wallClockUs()
            s.PlayStartPtsUs <- s.CurrentPtsUs
            s.State <- Playing)

/// Pause playback.
let pause (sessionId: int) =
    withSession sessionId (fun s -> if s.State = Playing then s.State <- Paused)

/// Close a session.
let closeSession (sessionId: int) =
    lock sessionsLock (fun () -> sessions.Remove(sessionId) |> ignore)

/// Current time in seconds.
let getCurrentTime (sessionId: int) : float =
    lock sessionsLock (fun () ->
        match sessions.TryGetValue(sessionId) with
        | true, s -> float (targetPtsUs s) / 1000000.0
        | _ -> 0.0)

/// Duration in seconds.
let getDuration (sessionId: int) : float =
    lock sessionsLock (fun () ->
        match sessions.TryGetValue(sessionId) with
        | true, s -> float s.DurationUs / 1000000.0
        | _ -> 0.0)

let isPaused (sessionId: int) : bool =
    lock sessionsLock (fun () ->
        match sessions.TryGetValue(sessionId) with
        | true, s -> s.State <> Playing
        | _ -> true)

/// HTMLMediaElement readyState: HAVE_NOTHING until a decoder has metadata.
let getReadyState (sessionId: int) : int =
    lock sessionsLock (fun () ->
        match sessions.TryGetValue(sessionId) with
        | true, s when s.Width > 0 ->
            match s.State with
            | Idle | Loading | ErrorState -> 0
            | _ -> 4
        | _ -> 0)

let getVideoWidth (sessionId: int) : int =
    lock sessionsLock (fun () ->
        match sessions.TryGetValue(sessionId) with
        | true, s -> s.Width
        | _ -> 0)

let getVideoHeight (sessionId: int) : int =
    lock sessionsLock (fun () ->
        match sessions.TryGetValue(sessionId) with
        | true, s -> s.Height
        | _ -> 0)

/// True if a session is playing and needs repaints (a decoder has metadata for it).
let hasPlayingSession () : bool =
    lock sessionsLock (fun () ->
        sessions.Values |> Seq.exists (fun s -> s.State = Playing && s.Width > 0))

/// True once a session has a decoded frame.
let hasDecodedFrame () : bool =
    lock sessionsLock (fun () ->
        sessions.Values |> Seq.exists (fun s ->
            s.HasFirstFrame && s.Width > 0 && s.Height > 0 && s.State <> ErrorState))

/// Latest frame per <video> node id, for paint. No decoder produces frames, so
/// this is always None. A decoder would decode the next frame of every session
/// where frameDue holds, call the init callback, and return the latest frames.
let getFramebuffers () : Dictionary<int, Framebuffer> option =
    None

// ============================================================================
// WebRTC remote video
// ============================================================================

/// Open a session for a remote WebRTC video track.
let openVideoWebRtc (sessionId: int) (nodeId: int) =
    openVideoDeferred sessionId nodeId

/// Offer a depacketized VP8 / H.264 frame. Without a decoder it is dropped.
let feedWebRtcFrame (sessionId: int) (data: byte[]) (_isKeyframe: bool) (_timestamp: uint32) =
    appendStreamBytes sessionId (int64 data.Length)

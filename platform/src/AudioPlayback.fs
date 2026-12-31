/// P/Invoke wrapper for PulseAudio Simple API (audio output).
/// Works on PipeWire systems via the pulse compatibility layer.
module Platform.AudioPlayback

open System
open System.Runtime.InteropServices

#nowarn "9"

// ============================================================================
// Constants
// ============================================================================

/// PA_STREAM_PLAYBACK = 1
let [<Literal>] private PA_STREAM_PLAYBACK = 1

/// PA_SAMPLE_S16LE = 3
let [<Literal>] private PA_SAMPLE_S16LE = 3

/// 48000 Hz sample rate (matches WebRTC Opus output).
let [<Literal>] SAMPLE_RATE = 48000

/// Stereo output.
let [<Literal>] CHANNELS = 2

/// Bytes per sample (int16 = 2 bytes).
let [<Literal>] private BYTES_PER_SAMPLE = 2

// ============================================================================
// pa_sample_spec struct
// ============================================================================

/// pa_sample_spec: { format: uint32, rate: uint32, channels: uint8 }
/// Total size = 12 bytes on Linux x86_64 (4 + 4 + 1 + 3 padding).
[<Struct; StructLayout(LayoutKind.Sequential)>]
type private PaSampleSpec =
    val mutable Format: int32     // pa_sample_format_t (enum = int)
    val mutable Rate: uint32
    val mutable Channels: byte

/// pa_buffer_attr: 5 x uint32 = 20 bytes on Linux x86_64.
[<Struct; StructLayout(LayoutKind.Sequential)>]
type private PaBufferAttr =
    val mutable MaxLength: uint32
    val mutable TLength: uint32
    val mutable PreBuf: uint32
    val mutable MinReq: uint32
    val mutable FragSize: uint32

// ============================================================================
// P/Invoke declarations (libpulse-simple)
// ============================================================================

module private Native =
    /// pa_simple_new(server, name, dir, dev, stream_name, &spec, channel_map, attr, &error)
    /// server = null (default), dev = null (default sink), channel_map = null, attr = null or &PaBufferAttr
    [<DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint pa_simple_new(nativeint server, string name, int dir,
                                   nativeint dev, string streamName,
                                   PaSampleSpec& spec, nativeint channelMap,
                                   nativeint bufferAttr, int& error)

    /// pa_simple_write(s, data, bytes, &error) -> int (0 on success, <0 on error)
    [<DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern int pa_simple_write(nativeint s, nativeint data, unativeint bytes, int& error)

    /// pa_simple_drain(s, &error) -> int
    [<DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern int pa_simple_drain(nativeint s, int& error)

    /// pa_simple_free(s)
    [<DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern void pa_simple_free(nativeint s)

    /// pa_strerror(error) -> const char*
    [<DllImport("libpulse.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint pa_strerror(int error)

// ============================================================================
// Helpers
// ============================================================================

let private pulseError (code: int) : string =
    try
        let ptr = Native.pa_strerror(code)
        if ptr = 0n then sprintf "pulse error %d" code
        else Marshal.PtrToStringAnsi(ptr)
    with _ ->
        sprintf "pulse error %d" code

// ============================================================================
// Public API
// ============================================================================

/// Open a PulseAudio playback stream for 48kHz stereo S16LE with a target buffer latency (ms).
/// Defaults to 20ms real-time voice latency; falls back to Pulse defaults if rejected.
let openPlaybackWithLatency (targetLatencyMs: int) : nativeint =
    try
        let mutable spec = PaSampleSpec()
        spec.Format <- PA_SAMPLE_S16LE
        spec.Rate <- uint32 SAMPLE_RATE
        spec.Channels <- byte CHANNELS

        let latencyMs = max 10 (min 200 targetLatencyMs)
        let bytesPerMs = SAMPLE_RATE * CHANNELS * BYTES_PER_SAMPLE / 1000
        let targetBytes = uint32 (bytesPerMs * latencyMs)
        let mutAttr = Array.create 1 (
            let mutable a = PaBufferAttr()
            a.MaxLength <- targetBytes * 4u
            a.TLength <- targetBytes
            a.PreBuf <- UInt32.MaxValue
            a.MinReq <- UInt32.MaxValue
            a.FragSize <- UInt32.MaxValue
            a)

        let mutable err = 0
        let pin = GCHandle.Alloc(mutAttr, GCHandleType.Pinned)
        let handle =
            try
                Native.pa_simple_new(
                    0n,
                    "browser-webrtc",
                    PA_STREAM_PLAYBACK,
                    0n,
                    "WebRTC Audio",
                    &spec,
                    0n,
                    pin.AddrOfPinnedObject(),
                    &err)
            finally
                pin.Free()

        if handle <> 0n then handle
        else
            err <- 0
            let fallback =
                Native.pa_simple_new(
                    0n,
                    "browser-webrtc",
                    PA_STREAM_PLAYBACK,
                    0n,
                    "WebRTC Audio",
                    &spec,
                    0n,
                    0n,
                    &err)
            if fallback = 0n then
                eprintfn "[audio] pa_simple_new failed: %s" (pulseError err)
                0n
            else
                fallback
    with ex ->
        eprintfn "[audio] openPlayback exception: %s" ex.Message
        0n

/// Open a PulseAudio playback stream for 48kHz stereo S16LE tuned for low-latency (~20ms) voice.
/// Returns the pa_simple handle (nativeint), or 0n on failure.
let openPlayback () : nativeint =
    openPlaybackWithLatency 20

/// Write interleaved int16 PCM samples to the playback stream.
///
/// Parameters:
///   handle      - pa_simple handle from openPlayback
///   pcm         - interleaved int16 PCM data (L, R, L, R, ...)
///   sampleCount - number of samples per channel to write
///                 (total int16 elements written = sampleCount * CHANNELS)
let writePcm (handle: nativeint) (pcm: int16[]) (sampleCount: int) : unit =
    if handle = 0n || sampleCount <= 0 then ()
    else
        try
            let totalElements = sampleCount * CHANNELS
            let byteCount = totalElements * BYTES_PER_SAMPLE
            let pin = GCHandle.Alloc(pcm, GCHandleType.Pinned)
            try
                let ptr = pin.AddrOfPinnedObject()
                let mutable err = 0
                let ret = Native.pa_simple_write(handle, ptr, unativeint byteCount, &err)
                if ret < 0 then
                    eprintfn "[audio] pa_simple_write failed: %s" (pulseError err)
            finally
                pin.Free()
        with ex ->
            eprintfn "[audio] writePcm exception: %s" ex.Message

/// Drain the playback buffer (blocks until all buffered audio has been played).
let drain (handle: nativeint) : unit =
    if handle = 0n then ()
    else
        try
            let mutable err = 0
            let ret = Native.pa_simple_drain(handle, &err)
            if ret < 0 then
                eprintfn "[audio] pa_simple_drain failed: %s" (pulseError err)
        with ex ->
            eprintfn "[audio] drain exception: %s" ex.Message

/// Close the playback stream and free resources.
let closePlayback (handle: nativeint) : unit =
    if handle = 0n then ()
    else
        try Native.pa_simple_free(handle)
        with ex -> eprintfn "[audio] closePlayback exception: %s" ex.Message

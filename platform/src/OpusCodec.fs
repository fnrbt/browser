/// P/Invoke wrapper for libopus decode (48kHz stereo, WebRTC profile).
module Platform.OpusCodec

open System
open System.Runtime.InteropServices

#nowarn "9"

// ============================================================================
// Constants
// ============================================================================

/// WebRTC Opus is always 48000 Hz.
let [<Literal>] SAMPLE_RATE = 48000

/// Stereo (2 channels) is typical for WebRTC.
let [<Literal>] CHANNELS = 2

/// Maximum frame size in samples per channel: 120ms at 48kHz = 5760.
/// Opus frame sizes: 2.5/5/10/20/40/60ms -> 120/240/480/960/1920/2880 samples.
let [<Literal>] MAX_FRAME_SAMPLES = 5760

/// Maximum decode buffer size in int16 elements: MAX_FRAME_SAMPLES * CHANNELS.
let [<Literal>] MAX_DECODE_BUFFER = 11520  // 5760 * 2

// OPUS_OK = 0
let [<Literal>] private OPUS_OK = 0

// OPUS_APPLICATION_VOIP = 2048 (not needed for decode-only, but kept for reference)
// OPUS_APPLICATION_AUDIO = 2049

// ============================================================================
// P/Invoke declarations (libopus)
// ============================================================================

module private Native =
    /// opus_decoder_create(Fs: int32, channels: int, error: int* ) -> OpusDecoder*
    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint opus_decoder_create(int fs, int channels, int& error)

    /// opus_decode(decoder, data, len, pcm, frame_size, decode_fec) -> samples_decoded
    /// data = null + len = 0 triggers PLC (packet loss concealment).
    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern int opus_decode(nativeint decoder, nativeint data, int len,
                           nativeint pcm, int frameSize, int decodeFec)

    /// opus_decoder_destroy(decoder)
    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern void opus_decoder_destroy(nativeint decoder)

    /// opus_strerror(error) -> const char*
    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint opus_strerror(int error)

// ============================================================================
// Helpers
// ============================================================================

let private opusError (code: int) : string =
    try
        let ptr = Native.opus_strerror(code)
        if ptr = 0n then sprintf "opus error %d" code
        else Marshal.PtrToStringAnsi(ptr)
    with _ ->
        sprintf "opus error %d" code

// ============================================================================
// Public API
// ============================================================================

/// Create an Opus decoder for 48kHz stereo. Returns decoder handle (nativeint).
/// Returns 0n on failure (logged to stderr).
let createDecoder () : nativeint =
    try
        let mutable err = 0
        let decoder = Native.opus_decoder_create(SAMPLE_RATE, CHANNELS, &err)
        if err <> OPUS_OK || decoder = 0n then
            eprintfn "[opus] decoder create failed: %s" (opusError err)
            0n
        else
            decoder
    with ex ->
        eprintfn "[opus] decoder create exception: %s" ex.Message
        0n

/// Decode an Opus packet into interleaved int16 PCM.
///
/// Parameters:
///   decoder    - handle from createDecoder
///   data       - Opus packet bytes (null/empty for PLC)
///   dataLen    - byte length of data
///   pcmOut     - output buffer for interleaved int16 samples (must hold maxSamples * CHANNELS)
///   maxSamples - max samples per channel to decode (use MAX_FRAME_SAMPLES for safety)
///
/// Returns: number of samples per channel decoded, or 0 on error.
let decode (decoder: nativeint) (data: byte[]) (dataLen: int)
           (pcmOut: int16[]) (maxSamples: int) : int =
    if decoder = 0n then 0
    else
        try
            let pcmPin = GCHandle.Alloc(pcmOut, GCHandleType.Pinned)
            try
                let pcmPtr = pcmPin.AddrOfPinnedObject()
                if data = null || dataLen <= 0 then
                    // PLC: pass null data pointer to trigger concealment
                    let samples = Native.opus_decode(decoder, 0n, 0, pcmPtr, maxSamples, 0)
                    if samples < 0 then
                        eprintfn "[opus] PLC decode failed: %s" (opusError samples)
                        0
                    else samples
                else
                    let dataPin = GCHandle.Alloc(data, GCHandleType.Pinned)
                    try
                        let dataPtr = dataPin.AddrOfPinnedObject()
                        let samples = Native.opus_decode(decoder, dataPtr, dataLen,
                                                         pcmPtr, maxSamples, 0)
                        if samples < 0 then
                            eprintfn "[opus] decode failed: %s" (opusError samples)
                            0
                        else samples
                    finally
                        dataPin.Free()
            finally
                pcmPin.Free()
        with ex ->
            eprintfn "[opus] decode exception: %s" ex.Message
            0

/// Decode with FEC (forward error correction) enabled.
/// Used when the current packet is lost but the next packet contains FEC data.
let decodeWithFec (decoder: nativeint) (data: byte[]) (dataLen: int)
                  (pcmOut: int16[]) (maxSamples: int) : int =
    if decoder = 0n then 0
    else
        try
            let pcmPin = GCHandle.Alloc(pcmOut, GCHandleType.Pinned)
            try
                let pcmPtr = pcmPin.AddrOfPinnedObject()
                let dataPin = GCHandle.Alloc(data, GCHandleType.Pinned)
                try
                    let dataPtr = dataPin.AddrOfPinnedObject()
                    let samples = Native.opus_decode(decoder, dataPtr, dataLen,
                                                     pcmPtr, maxSamples, 1)
                    if samples < 0 then
                        eprintfn "[opus] FEC decode failed: %s" (opusError samples)
                        0
                    else samples
                finally
                    dataPin.Free()
            finally
                pcmPin.Free()
        with ex ->
            eprintfn "[opus] FEC decode exception: %s" ex.Message
            0

/// Destroy an Opus decoder and release native resources.
let destroyDecoder (decoder: nativeint) : unit =
    if decoder <> 0n then
        try Native.opus_decoder_destroy(decoder)
        with ex -> eprintfn "[opus] decoder destroy exception: %s" ex.Message

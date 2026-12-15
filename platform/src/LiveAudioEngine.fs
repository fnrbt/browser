/// Live WebRTC audio engine:
/// - libopus.so.0 encoder & decoder (48kHz, VOIP/AUDIO, PLC/FEC)
/// - Non-blocking ring-buffered multi-track PCM mixer with clip-safe int16 summing
/// - Dedicated background PulseAudio/PipeWire playback writer with graceful null-sink fallback
/// - Microphone capture with PipeWire echo-cancel source selection and graceful fallback
module Platform.LiveAudioEngine

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading

#nowarn "9"

// ============================================================================
// Constants
// ============================================================================

let [<Literal>] SampleRate = 48000
let [<Literal>] Channels = 2
let [<Literal>] FrameSamples20ms = 960       // 20ms @ 48kHz per channel
let [<Literal>] MaxFrameSamples = 5760       // 120ms @ 48kHz per channel

let [<Literal>] private OPUS_OK = 0
let [<Literal>] private OPUS_APPLICATION_VOIP = 2048
let [<Literal>] private OPUS_APPLICATION_AUDIO = 2049
let [<Literal>] private OPUS_SET_BITRATE_REQUEST = 4002
let [<Literal>] private OPUS_SET_INBAND_FEC_REQUEST = 4012
let [<Literal>] private OPUS_SET_PACKET_LOSS_PERC_REQUEST = 4014

let [<Literal>] private PA_STREAM_PLAYBACK = 1
let [<Literal>] private PA_STREAM_RECORD = 2
let [<Literal>] private PA_SAMPLE_S16LE = 3

// ============================================================================
// Native P/Invoke (libopus.so.0, libpulse-simple.so.0, libpulse.so.0)
// ============================================================================

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private PaSampleSpec =
    val mutable Format: int32
    val mutable Rate: uint32
    val mutable Channels: byte

module private NativeOpus =
    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint opus_encoder_create(int fs, int channels, int application, int& error)

    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern int opus_encode(nativeint st, nativeint pcm, int frameSize, nativeint data, int maxDataBytes)

    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern int opus_encoder_ctl(nativeint st, int request, int value)

    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern void opus_encoder_destroy(nativeint st)

    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint opus_decoder_create(int fs, int channels, int& error)

    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern int opus_decode(nativeint st, nativeint data, int len, nativeint pcm, int frameSize, int decodeFec)

    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern void opus_decoder_destroy(nativeint st)

    [<DllImport("libopus.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint opus_strerror(int error)

module private NativePulse =
    [<DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint pa_simple_new(nativeint server, string name, int dir,
                                   nativeint dev, string streamName,
                                   PaSampleSpec& spec, nativeint channelMap,
                                   nativeint bufferAttr, int& error)

    [<DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern int pa_simple_write(nativeint s, nativeint data, unativeint bytes, int& error)

    [<DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern int pa_simple_read(nativeint s, nativeint data, unativeint bytes, int& error)

    [<DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern int pa_simple_drain(nativeint s, int& error)

    [<DllImport("libpulse-simple.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern void pa_simple_free(nativeint s)

    [<DllImport("libpulse.so.0", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint pa_strerror(int error)

let private opusError (code: int) : string =
    try
        let p = NativeOpus.opus_strerror(code)
        if p = 0n then sprintf "opus error %d" code else Marshal.PtrToStringAnsi(p)
    with _ -> sprintf "opus error %d" code

let private pulseError (code: int) : string =
    try
        let p = NativePulse.pa_strerror(code)
        if p = 0n then sprintf "pulse error %d" code else Marshal.PtrToStringAnsi(p)
    with _ -> sprintf "pulse error %d" code

// ============================================================================
// Opus Encoder & Decoder
// ============================================================================

type OpusApplication =
    | Voip
    | Audio

/// Stateful Opus encoder wrapper (48kHz default, VOIP or AUDIO mode).
type OpusEncoder(?sampleRate: int, ?channels: int, ?application: OpusApplication) =
    let fs = defaultArg sampleRate SampleRate
    let ch = defaultArg channels Channels
    let appCode =
        match defaultArg application Voip with
        | Voip -> OPUS_APPLICATION_VOIP
        | Audio -> OPUS_APPLICATION_AUDIO
    let sync = obj()
    let mutable disposed = false
    let mutable handle =
        let mutable err = 0
        let h = NativeOpus.opus_encoder_create(fs, ch, appCode, &err)
        if err <> OPUS_OK || h = 0n then
            failwithf "opus_encoder_create failed: %s" (opusError err)
        h
    let packetScratch = Array.zeroCreate<byte> 4000

    member _.SampleRate = fs
    member _.Channels = ch

    member _.SetBitrate(bps: int) : bool =
        lock sync (fun () ->
            if disposed || handle = 0n then false
            else NativeOpus.opus_encoder_ctl(handle, OPUS_SET_BITRATE_REQUEST, bps) = OPUS_OK)

    member _.SetInbandFec(enabled: bool) : bool =
        lock sync (fun () ->
            if disposed || handle = 0n then false
            else NativeOpus.opus_encoder_ctl(handle, OPUS_SET_INBAND_FEC_REQUEST, if enabled then 1 else 0) = OPUS_OK)

    member _.SetPacketLossPercent(percent: int) : bool =
        lock sync (fun () ->
            if disposed || handle = 0n then false
            else NativeOpus.opus_encoder_ctl(handle, OPUS_SET_PACKET_LOSS_PERC_REQUEST, max 0 (min 100 percent)) = OPUS_OK)

    /// Encode interleaved int16 PCM samples into an Opus packet.
    member _.Encode(pcm: int16[], frameSizePerChannel: int) : byte[] option =
        if isNull pcm || frameSizePerChannel <= 0 || pcm.Length < frameSizePerChannel * ch then None
        else
            lock sync (fun () ->
                if disposed || handle = 0n then None
                else
                    let pcmPin = GCHandle.Alloc(pcm, GCHandleType.Pinned)
                    let outPin = GCHandle.Alloc(packetScratch, GCHandleType.Pinned)
                    try
                        let n =
                            NativeOpus.opus_encode(
                                handle,
                                pcmPin.AddrOfPinnedObject(),
                                frameSizePerChannel,
                                outPin.AddrOfPinnedObject(),
                                packetScratch.Length)
                        if n <= 0 then
                            eprintfn "[LiveAudioEngine] opus_encode failed: %s" (opusError n)
                            None
                        else
                            let out = Array.zeroCreate<byte> n
                            Buffer.BlockCopy(packetScratch, 0, out, 0, n)
                            Some out
                    finally
                        outPin.Free()
                        pcmPin.Free())

    interface IDisposable with
        member _.Dispose() =
            lock sync (fun () ->
                if not disposed then
                    disposed <- true
                    if handle <> 0n then
                        NativeOpus.opus_encoder_destroy(handle)
                        handle <- 0n)

/// Stateful Opus decoder wrapper with PLC (packet loss concealment) and FEC support.
type OpusDecoder(?sampleRate: int, ?channels: int) =
    let fs = defaultArg sampleRate SampleRate
    let ch = defaultArg channels Channels
    let sync = obj()
    let mutable disposed = false
    let mutable handle =
        let mutable err = 0
        let h = NativeOpus.opus_decoder_create(fs, ch, &err)
        if err <> OPUS_OK || h = 0n then
            failwithf "opus_decoder_create failed: %s" (opusError err)
        h
    let pcmScratch = Array.zeroCreate<int16> (MaxFrameSamples * ch)

    member _.SampleRate = fs
    member _.Channels = ch

    member private _.DecodeCore(packet: byte[], frameSize: int, decodeFec: int) : int16[] option =
        let reqSamples = max 1 (min MaxFrameSamples frameSize)
        lock sync (fun () ->
            if disposed || handle = 0n then None
            else
                let pcmPin = GCHandle.Alloc(pcmScratch, GCHandleType.Pinned)
                try
                    let pcmPtr = pcmPin.AddrOfPinnedObject()
                    let samples =
                        if isNull packet || packet.Length = 0 then
                            // PLC: pass null data pointer & len = 0
                            NativeOpus.opus_decode(handle, 0n, 0, pcmPtr, reqSamples, 0)
                        else
                            let dataPin = GCHandle.Alloc(packet, GCHandleType.Pinned)
                            try
                                NativeOpus.opus_decode(handle, dataPin.AddrOfPinnedObject(), packet.Length, pcmPtr, reqSamples, decodeFec)
                            finally
                                dataPin.Free()
                    if samples <= 0 then
                        if samples < 0 then
                            eprintfn "[LiveAudioEngine] opus_decode failed: %s" (opusError samples)
                        None
                    else
                        let total = samples * ch
                        let out = Array.zeroCreate<int16> total
                        Array.Copy(pcmScratch, 0, out, 0, total)
                        Some out
                finally
                    pcmPin.Free())

    /// Decode an Opus packet, or pass null/empty to invoke Packet Loss Concealment (PLC).
    member self.Decode(packet: byte[], ?frameSizeForPlc: int) : int16[] option =
        let fsPlc = defaultArg frameSizeForPlc FrameSamples20ms
        let targetMax = if isNull packet || packet.Length = 0 then fsPlc else MaxFrameSamples
        self.DecodeCore(packet, targetMax, 0)

    /// Conceal a lost packet using in-band FEC carried in the subsequent packet.
    member self.DecodeFec(nextPacket: byte[], frameSize: int) : int16[] option =
        if isNull nextPacket || nextPacket.Length = 0 then None
        else self.DecodeCore(nextPacket, frameSize, 1)

    interface IDisposable with
        member _.Dispose() =
            lock sync (fun () ->
                if not disposed then
                    disposed <- true
                    if handle <> 0n then
                        NativeOpus.opus_decoder_destroy(handle)
                        handle <- 0n)

// ============================================================================
// Non-blocking ring buffer & Multi-track AudioMixer
// ============================================================================

/// Non-blocking circular buffer for interleaved int16 PCM samples.
/// Drops oldest samples on overflow so writers never block.
type PcmRingBuffer(capacityElements: int) =
    let cap = max 1024 capacityElements
    let buf = Array.zeroCreate<int16> cap
    let sync = obj()
    let mutable head = 0
    let mutable tail = 0
    let mutable count = 0
    let mutable overflowDrops = 0L

    member _.Capacity = cap
    member _.Available = lock sync (fun () -> count)
    member _.OverflowDrops = lock sync (fun () -> overflowDrops)

    member _.WriteNonBlocking(src: int16[], offset: int, elementCount: int) =
        if not (isNull src) && elementCount > 0 && offset >= 0 && offset + elementCount <= src.Length then
            lock sync (fun () ->
                let mutable srcOff = offset
                let mutable rem = elementCount
                if rem >= cap then
                    // Keep only the newest `cap` elements
                    srcOff <- offset + (rem - cap)
                    rem <- cap
                    overflowDrops <- overflowDrops + int64 count + int64 (elementCount - cap)
                    head <- 0
                    tail <- 0
                    count <- 0
                elif count + rem > cap then
                    let drop = count + rem - cap
                    head <- (head + drop) % cap
                    count <- count - drop
                    overflowDrops <- overflowDrops + int64 drop

                let first = min rem (cap - tail)
                Array.Copy(src, srcOff, buf, tail, first)
                let second = rem - first
                if second > 0 then
                    Array.Copy(src, srcOff + first, buf, 0, second)
                tail <- (tail + rem) % cap
                count <- count + rem)

    /// Read up to `elementCount` samples into `dst`, returning the number of elements read.
    member _.ReadNonBlocking(dst: int16[], offset: int, elementCount: int) : int =
        if isNull dst || elementCount <= 0 then 0
        else
            lock sync (fun () ->
                let toRead = min count elementCount
                if toRead > 0 then
                    let first = min toRead (cap - head)
                    Array.Copy(buf, head, dst, offset, first)
                    let second = toRead - first
                    if second > 0 then
                        Array.Copy(buf, 0, dst, offset + first, second)
                    head <- (head + toRead) % cap
                    count <- count - toRead
                toRead)

    member _.Clear() =
        lock sync (fun () ->
            head <- 0
            tail <- 0
            count <- 0)

type MixerTrack(id: int, capacityElements: int) =
    let ring = PcmRingBuffer(capacityElements)
    let mutable volume = 1.0f
    let mutable muted = false

    member _.Id = id
    member _.Ring = ring
    member _.Volume
        with get () = Volatile.Read(&volume)
        and set (v: float32) = Volatile.Write(&volume, max 0.0f (min 4.0f v))
    member _.Muted
        with get () = Volatile.Read(&muted)
        and set (m: bool) = Volatile.Write(&muted, m)

    member _.WritePcm(pcm: int16[], sampleCountPerChannel: int, ?channels: int) =
        let ch = defaultArg channels Channels
        let elems = min pcm.Length (sampleCountPerChannel * ch)
        ring.WriteNonBlocking(pcm, 0, elems)

/// Multi-track clip-safe PCM mixer with dedicated background Pulse/PipeWire writer
/// that degrades cleanly to a silent/null sink when no audio daemon is running.
type AudioMixer(?sampleRate: int, ?channels: int, ?frameSamplesPerCh: int) =
    let fs = defaultArg sampleRate SampleRate
    let ch = defaultArg channels Channels
    let frameSamples = defaultArg frameSamplesPerCh FrameSamples20ms
    let tracks = Dictionary<int, MixerTrack>()
    let tracksLock = obj()
    let mutable nextTrackId = 0
    let mutable masterVolume = 1.0f
    let mutable masterMuted = false

    let mutable playbackRunning = 0
    let mutable playbackThread: Thread option = None
    let mutable isNullSink = 0
    let mutable framesWritten = 0L
    let mutable disposed = false

    // Reusable scratch buffers for deterministic & background mixing
    let mutable accum = Array.zeroCreate<int32> (frameSamples * ch)
    let mutable trackTmp = Array.zeroCreate<int16> (frameSamples * ch)

    let openPulsePlayback () : nativeint =
        try
            let mutable spec = PaSampleSpec()
            spec.Format <- PA_SAMPLE_S16LE
            spec.Rate <- uint32 fs
            spec.Channels <- byte ch
            let mutable err = 0
            let h = NativePulse.pa_simple_new(0n, "browser-webrtc", PA_STREAM_PLAYBACK, 0n, "WebRTC Mixer", &spec, 0n, 0n, &err)
            if h = 0n then
                eprintfn "[LiveAudioEngine] Pulse/PipeWire unavailable (%s); using null/silent audio sink" (pulseError err)
                0n
            else
                h
        with ex ->
            eprintfn "[LiveAudioEngine] Pulse/PipeWire init exception (%s); using null/silent audio sink" ex.Message
            0n

    member _.SampleRate = fs
    member _.Channels = ch
    member _.IsNullSink = Volatile.Read(&isNullSink) <> 0
    member _.FramesWritten = Interlocked.Read(&framesWritten)
    member _.MasterVolume
        with get () = Volatile.Read(&masterVolume)
        and set (v: float32) = Volatile.Write(&masterVolume, max 0.0f (min 4.0f v))
    member _.MasterMuted
        with get () = Volatile.Read(&masterMuted)
        and set (m: bool) = Volatile.Write(&masterMuted, m)

    member _.AddTrack(?bufferMs: int) : MixerTrack =
        let ms = defaultArg bufferMs 200 |> max 40
        let capElems = (fs * ms / 1000) * ch
        lock tracksLock (fun () ->
            nextTrackId <- nextTrackId + 1
            let t = MixerTrack(nextTrackId, capElems)
            tracks.[t.Id] <- t
            t)

    member _.RemoveTrack(trackId: int) : bool =
        lock tracksLock (fun () -> tracks.Remove(trackId))

    /// Mix one frame (`sampleCountPerCh * ch` elements) across all active tracks with
    /// per-track volume/mute and clip-safe int16 saturation. Returns active unmuted track count.
    member _.MixInto(outPcm: int16[], sampleCountPerCh: int) : int =
        let totalElems = sampleCountPerCh * ch
        if isNull outPcm || outPcm.Length < totalElems then
            invalidArg "outPcm" "Output buffer too small"
        if accum.Length < totalElems then
            accum <- Array.zeroCreate<int32> totalElems
        if trackTmp.Length < totalElems then
            trackTmp <- Array.zeroCreate<int16> totalElems

        Array.Clear(accum, 0, totalElems)
        let snapshot =
            lock tracksLock (fun () ->
                let arr = Array.zeroCreate<MixerTrack> tracks.Count
                tracks.Values.CopyTo(arr, 0)
                arr)

        let mutable activeCount = 0
        for track in snapshot do
            let readElems = track.Ring.ReadNonBlocking(trackTmp, 0, totalElems)
            if readElems > 0 && not track.Muted then
                let vol = float track.Volume
                if vol > 0.0 then
                    activeCount <- activeCount + 1
                    for i = 0 to readElems - 1 do
                        let scaled = int32 (Math.Round(float trackTmp.[i] * vol))
                        accum.[i] <- accum.[i] + scaled

        let mVol = float (Volatile.Read(&masterVolume))
        let mMute = Volatile.Read(&masterMuted)
        if mMute || mVol <= 0.0 then
            Array.Clear(outPcm, 0, totalElems)
        else
            for i = 0 to totalElems - 1 do
                let v =
                    if mVol = 1.0 then accum.[i]
                    else int32 (Math.Round(float accum.[i] * mVol))
                let clamped =
                    if v > int32 Int16.MaxValue then Int16.MaxValue
                    elif v < int32 Int16.MinValue then Int16.MinValue
                    else int16 v
                outPcm.[i] <- clamped
        activeCount

    member self.StartPlayback() =
        lock tracksLock (fun () ->
            if Volatile.Read(&playbackRunning) = 0 && not disposed then
                Volatile.Write(&playbackRunning, 1)
                let frameMs = max 5 (frameSamples * 1000 / fs)
                let t = Thread(fun () ->
                    let mutable pulseHandle = openPulsePlayback ()
                    Volatile.Write(&isNullSink, if pulseHandle = 0n then 1 else 0)
                    let outBuf = Array.zeroCreate<int16> (frameSamples * ch)
                    let byteCount = unativeint (outBuf.Length * 2)
                    try
                        while Volatile.Read(&playbackRunning) <> 0 do
                            self.MixInto(outBuf, frameSamples) |> ignore
                            if pulseHandle <> 0n then
                                let pin = GCHandle.Alloc(outBuf, GCHandleType.Pinned)
                                try
                                    let mutable err = 0
                                    let rc = NativePulse.pa_simple_write(pulseHandle, pin.AddrOfPinnedObject(), byteCount, &err)
                                    if rc < 0 then
                                        eprintfn "[LiveAudioEngine] pa_simple_write failed (%s); degrading to null sink" (pulseError err)
                                        try NativePulse.pa_simple_free(pulseHandle) with _ -> ()
                                        pulseHandle <- 0n
                                        Volatile.Write(&isNullSink, 1)
                                finally
                                    pin.Free()
                            else
                                Thread.Sleep(frameMs)
                            Interlocked.Increment(&framesWritten) |> ignore
                    finally
                        if pulseHandle <> 0n then
                            try NativePulse.pa_simple_free(pulseHandle) with _ -> ())
                t.IsBackground <- true
                t.Name <- "WebRtcAudioMixer"
                playbackThread <- Some t
                t.Start())

    member _.StopPlayback() =
        Volatile.Write(&playbackRunning, 0)
        match playbackThread with
        | Some t ->
            try t.Join(1000) |> ignore with _ -> ()
            playbackThread <- None
        | None -> ()

    interface IDisposable with
        member self.Dispose() =
            if not disposed then
                disposed <- true
                self.StopPlayback()
                lock tracksLock tracks.Clear

// ============================================================================
// Microphone Capture + PipeWire Echo-Cancel Source Selection
// ============================================================================

type AudioSourceInfo = {
    Name: string
    Description: string
    IsEchoCancel: bool
    IsMonitor: bool
}

module AudioSources =
    let private findProgram (name: string) : string option =
        let path = Environment.GetEnvironmentVariable("PATH")
        if String.IsNullOrEmpty(path) then None
        else
            path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            |> Array.tryPick (fun dir ->
                let full = Path.Combine(dir, name)
                if File.Exists(full) then Some full else None)

    /// List PulseAudio/PipeWire sources via `pactl` when available; empty list if daemon/tool missing.
    let listAudioSources () : AudioSourceInfo list =
        match findProgram "pactl" with
        | None -> []
        | Some pactl ->
            try
                let psi = ProcessStartInfo(pactl, "list sources")
                psi.RedirectStandardOutput <- true
                psi.RedirectStandardError <- true
                psi.UseShellExecute <- false
                use p = Process.Start(psi)
                let output = p.StandardOutput.ReadToEnd()
                p.WaitForExit(1500) |> ignore
                if p.ExitCode <> 0 || String.IsNullOrWhiteSpace(output) then []
                else
                    let results = ResizeArray<AudioSourceInfo>()
                    let mutable curName = ""
                    let mutable curDesc = ""
                    let flush () =
                        if not (String.IsNullOrWhiteSpace(curName)) then
                            let lower = (curName + " " + curDesc).ToLowerInvariant()
                            let isAec = lower.Contains("echo-cancel") || lower.Contains("echo_cancel") || lower.Contains("aec")
                            let isMon = curName.EndsWith(".monitor", StringComparison.OrdinalIgnoreCase)
                            results.Add({ Name = curName; Description = curDesc; IsEchoCancel = isAec; IsMonitor = isMon })
                            curName <- ""
                            curDesc <- ""
                    for rawLine in output.Split('\n') do
                        let line = rawLine.Trim()
                        if line.StartsWith("Source #", StringComparison.Ordinal) then
                            flush ()
                        elif line.StartsWith("Name:", StringComparison.Ordinal) then
                            curName <- line.Substring(5).Trim()
                        elif line.StartsWith("Description:", StringComparison.Ordinal) then
                            curDesc <- line.Substring(12).Trim()
                    flush ()
                    results |> Seq.toList
            with _ -> []

    /// Select PipeWire/Pulse echo-cancel source if present, otherwise first non-monitor source.
    let selectEchoCancelSource () : string option =
        let sources = listAudioSources ()
        sources
        |> List.tryFind (fun s -> s.IsEchoCancel && not s.IsMonitor)
        |> Option.orElseWith (fun () ->
            sources |> List.tryFind (fun s -> not s.IsMonitor))
        |> Option.map (fun s -> s.Name)

/// Microphone capture stream trying pw-record first, then libpulse-simple record, degrading gracefully.
type MicrophoneCapture(?sampleRate: int, ?channels: int, ?frameSamplesPerCh: int) =
    let fs = defaultArg sampleRate SampleRate
    let ch = defaultArg channels Channels
    let frameSamples = defaultArg frameSamplesPerCh FrameSamples20ms
    let sync = obj()
    let mutable running = false
    let mutable worker: Thread option = None
    let mutable pwProc: Process option = None

    let findProgram (name: string) : string option =
        let path = Environment.GetEnvironmentVariable("PATH")
        if String.IsNullOrEmpty(path) then None
        else
            path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            |> Array.tryPick (fun dir ->
                let full = Path.Combine(dir, name)
                if File.Exists(full) then Some full else None)

    let openPulseRecord (deviceName: string option) : nativeint =
        let mutable devPtr = 0n
        try
            let mutable spec = PaSampleSpec()
            spec.Format <- PA_SAMPLE_S16LE
            spec.Rate <- uint32 fs
            spec.Channels <- byte ch
            match deviceName with
            | Some d when not (String.IsNullOrWhiteSpace(d)) -> devPtr <- Marshal.StringToHGlobalAnsi(d)
            | _ -> ()
            let mutable err = 0
            let h = NativePulse.pa_simple_new(0n, "browser-webrtc", PA_STREAM_RECORD, devPtr, "WebRTC Mic", &spec, 0n, 0n, &err)
            if h = 0n then
                eprintfn "[LiveAudioEngine] Pulse/PipeWire mic unavailable: %s" (pulseError err)
                0n
            else h
        with _ -> 0n
        |> fun h ->
            if devPtr <> 0n then Marshal.FreeHGlobal(devPtr)
            h

    member _.IsRunning = Volatile.Read(&running)

    /// Start capturing microphone audio. Returns true if a live capture backend started, false on headless fallback.
    member self.Start(onFrame: int16[] -> unit, ?preferredSource: string, ?preferEchoCancel: bool) : bool =
        lock sync (fun () ->
            if running then true
            else
                let useAec = defaultArg preferEchoCancel true
                let target =
                    match preferredSource with
                    | Some s when not (String.IsNullOrWhiteSpace(s)) -> Some s
                    | _ when useAec -> AudioSources.selectEchoCancelSource ()
                    | _ -> None
                let frameBytes = frameSamples * ch * 2

                match findProgram "pw-record" with
                | Some pw ->
                    try
                        let psi = ProcessStartInfo(pw)
                        psi.ArgumentList.Add("--rate"); psi.ArgumentList.Add(string fs)
                        psi.ArgumentList.Add("--channels"); psi.ArgumentList.Add(string ch)
                        psi.ArgumentList.Add("--format"); psi.ArgumentList.Add("s16")
                        match target with
                        | Some t -> psi.ArgumentList.Add("--target"); psi.ArgumentList.Add(t)
                        | None -> ()
                        psi.ArgumentList.Add("-")
                        psi.RedirectStandardOutput <- true
                        psi.RedirectStandardError <- true
                        psi.UseShellExecute <- false
                        let p = Process.Start(psi)
                        pwProc <- Some p
                        running <- true
                        let stream = p.StandardOutput.BaseStream
                        let th = Thread(fun () ->
                            let buf = Array.zeroCreate<byte> frameBytes
                            while Volatile.Read(&running) do
                                let mutable off = 0
                                let mutable ok = true
                                while ok && off < frameBytes do
                                    let n = stream.Read(buf, off, frameBytes - off)
                                    if n <= 0 then ok <- false else off <- off + n
                                if not ok then running <- false
                                else
                                    let pcm = Array.zeroCreate<int16> (frameSamples * ch)
                                    Buffer.BlockCopy(buf, 0, pcm, 0, frameBytes)
                                    try onFrame pcm with _ -> ())
                        th.IsBackground <- true
                        worker <- Some th
                        th.Start()
                        true
                    with _ ->
                        running <- false
                        false
                | None ->
                    let pulseHandle = openPulseRecord target
                    if pulseHandle = 0n then false
                    else
                        running <- true
                        let th = Thread(fun () ->
                            let pcm = Array.zeroCreate<int16> (frameSamples * ch)
                            try
                                while Volatile.Read(&running) do
                                    let pin = GCHandle.Alloc(pcm, GCHandleType.Pinned)
                                    let rc =
                                        try
                                            let mutable err = 0
                                            NativePulse.pa_simple_read(pulseHandle, pin.AddrOfPinnedObject(), unativeint frameBytes, &err)
                                        finally
                                            pin.Free()
                                    if rc < 0 then running <- false
                                    else
                                        let copy = Array.copy pcm
                                        try onFrame copy with _ -> ()
                            finally
                                try NativePulse.pa_simple_free(pulseHandle) with _ -> ())
                        th.IsBackground <- true
                        worker <- Some th
                        th.Start()
                        true)

    member _.Stop() =
        Volatile.Write(&running, false)
        match pwProc with
        | Some p ->
            try if not p.HasExited then p.Kill() with _ -> ()
            try p.Dispose() with _ -> ()
            pwProc <- None
        | None -> ()
        match worker with
        | Some t ->
            try t.Join(500) |> ignore with _ -> ()
            worker <- None
        | None -> ()

    interface IDisposable with
        member self.Dispose() = self.Stop()

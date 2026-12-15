/// Linux media capture & device enumeration:
/// - V4L2 /dev/video* enumeration & YUYV camera capture (libc open/ioctl/read/close)
/// - PulseAudio/PipeWire audio device enumeration
/// - YUYV -> BGRA Framebuffer conversion
/// - getDisplayMedia screen capture scaffold
/// - Synthetic test-pattern video & 440Hz tone capture source for headless testing
module Platform.MediaCapture

open System
open System.Buffers.Binary
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading
open Rbt.Renderer

#nowarn "9"

// ============================================================================
// Verified Linux x86_64 V4L2 constants (/usr/include/linux/videodev2.h)
// ============================================================================

let [<Literal>] private O_RDONLY = 0
let [<Literal>] private O_RDWR = 2
let [<Literal>] private O_NONBLOCK = 2048

let [<Literal>] private VIDIOC_QUERYCAP = 0x80685600u
let [<Literal>] private VIDIOC_G_FMT = 0xc0d05604u
let [<Literal>] private VIDIOC_S_FMT = 0xc0d05605u

let [<Literal>] private V4L2_CAP_VIDEO_CAPTURE = 0x1u
let [<Literal>] private V4L2_CAP_DEVICE_CAPS = 0x80000000u
let [<Literal>] private V4L2_BUF_TYPE_VIDEO_CAPTURE = 1u
let [<Literal>] private V4L2_PIX_FMT_YUYV = 0x56595559u
let [<Literal>] private V4L2_FIELD_NONE = 1u

module private Libc =
    [<DllImport("libc", EntryPoint = "open", CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
    extern int open_file(string pathname, int flags)

    [<DllImport("libc", EntryPoint = "ioctl", CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
    extern int ioctl_ptr(int fd, unativeint request, nativeint argp)

    [<DllImport("libc", EntryPoint = "read", CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
    extern nativeint read_fd(int fd, nativeint buf, unativeint count)

    [<DllImport("libc", EntryPoint = "close", CallingConvention = CallingConvention.Cdecl)>]
    extern int close_fd(int fd)

let private readCString (buf: byte[]) (offset: int) (maxLen: int) : string =
    let mutable len = 0
    while len < maxLen && buf.[offset + len] <> 0uy do
        len <- len + 1
    Encoding.UTF8.GetString(buf, offset, len).Trim()

// ============================================================================
// Device Enumeration (V4L2 + Pulse/PipeWire)
// ============================================================================

type MediaDeviceKind =
    | VideoInput
    | AudioInput
    | AudioOutput

type MediaDeviceInfo = {
    DeviceId: string
    Kind: MediaDeviceKind
    Label: string
    Driver: string
    IsEchoCancel: bool
}

let private tryQueryV4l2Device (path: string) : MediaDeviceInfo option =
    let fd = Libc.open_file(path, O_RDONLY ||| O_NONBLOCK)
    if fd < 0 then None
    else
        try
            // sizeof(struct v4l2_capability) = 104 on Linux x86_64
            let cap = Array.zeroCreate<byte> 104
            let pin = GCHandle.Alloc(cap, GCHandleType.Pinned)
            let rc =
                try Libc.ioctl_ptr(fd, unativeint VIDIOC_QUERYCAP, pin.AddrOfPinnedObject())
                finally pin.Free()
            if rc < 0 then None
            else
                let driver = readCString cap 0 16
                let card = readCString cap 16 32
                let caps = BinaryPrimitives.ReadUInt32LittleEndian(cap.AsSpan(84, 4))
                let devCaps = BinaryPrimitives.ReadUInt32LittleEndian(cap.AsSpan(88, 4))
                let effectiveCaps =
                    if (caps &&& V4L2_CAP_DEVICE_CAPS) <> 0u then devCaps else caps
                if (effectiveCaps &&& V4L2_CAP_VIDEO_CAPTURE) = 0u then None
                else
                    Some {
                        DeviceId = path
                        Kind = VideoInput
                        Label = if String.IsNullOrWhiteSpace(card) then path else card
                        Driver = driver
                        IsEchoCancel = false
                    }
        finally
            Libc.close_fd(fd) |> ignore

let private enumeratePulseSinks () : MediaDeviceInfo list =
    let path = Environment.GetEnvironmentVariable("PATH")
    let pactlOpt =
        if String.IsNullOrEmpty(path) then None
        else
            path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            |> Array.tryPick (fun d ->
                let f = Path.Combine(d, "pactl")
                if File.Exists(f) then Some f else None)
    match pactlOpt with
    | None -> []
    | Some pactl ->
        try
            let psi = ProcessStartInfo(pactl, "list sinks")
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.UseShellExecute <- false
            use p = Process.Start(psi)
            let output = p.StandardOutput.ReadToEnd()
            p.WaitForExit(1500) |> ignore
            if p.ExitCode <> 0 || String.IsNullOrWhiteSpace(output) then []
            else
                let list = ResizeArray<MediaDeviceInfo>()
                let mutable name = ""
                let mutable desc = ""
                let flush () =
                    if not (String.IsNullOrWhiteSpace(name)) then
                        list.Add({
                            DeviceId = name
                            Kind = AudioOutput
                            Label = if String.IsNullOrWhiteSpace(desc) then name else desc
                            Driver = "pulse"
                            IsEchoCancel = false
                        })
                        name <- ""
                        desc <- ""
                for raw in output.Split('\n') do
                    let line = raw.Trim()
                    if line.StartsWith("Sink #", StringComparison.Ordinal) then flush ()
                    elif line.StartsWith("Name:", StringComparison.Ordinal) then name <- line.Substring(5).Trim()
                    elif line.StartsWith("Description:", StringComparison.Ordinal) then desc <- line.Substring(12).Trim()
                flush ()
                list |> Seq.toList
        with _ -> []

/// Enumerate Linux V4L2 video capture devices (/dev/video*) and Pulse/PipeWire audio devices.
let enumerateDevices () : MediaDeviceInfo list =
    let videoDevices =
        try
            if Directory.Exists("/dev") then
                Directory.GetFiles("/dev", "video*")
                |> Array.sort
                |> Array.choose tryQueryV4l2Device
                |> Array.toList
            else []
        with _ -> []

    let audioInputs =
        LiveAudioEngine.AudioSources.listAudioSources ()
        |> List.filter (fun s -> not s.IsMonitor)
        |> List.map (fun s -> {
            DeviceId = s.Name
            Kind = AudioInput
            Label = if String.IsNullOrWhiteSpace(s.Description) then s.Name else s.Description
            Driver = "pipewire-pulse"
            IsEchoCancel = s.IsEchoCancel
        })

    let audioOutputs = enumeratePulseSinks ()
    videoDevices @ audioInputs @ audioOutputs

// ============================================================================
// YUYV (YUV 4:2:2) -> BGRA Framebuffer Conversion
// ============================================================================

let inline private clampByte (v: int) : byte =
    if v < 0 then 0uy elif v > 255 then 255uy else byte v

/// Convert YUYV (4:2:2 packed) bytes into Rbt.Renderer.Framebuffer (BGRA packed uint32[]).
let yuyvToBgra (yuyv: byte[]) (width: int) (height: int) : uint32[] =
    let pixelCount = width * height
    let pixels = GC.AllocateUninitializedArray<uint32>(pixelCount)
    let pairCount = pixelCount / 2
    for p = 0 to pairCount - 1 do
        let srcOff = p * 4
        if srcOff + 3 < yuyv.Length then
            let y0 = int yuyv.[srcOff]
            let u = int yuyv.[srcOff + 1] - 128
            let y1 = int yuyv.[srcOff + 2]
            let v = int yuyv.[srcOff + 3] - 128

            let c0 = y0 - 16
            let c1 = y1 - 16
            let rDelta = (409 * v + 128) >>> 8
            let gDelta = (-100 * u - 208 * v + 128) >>> 8
            let bDelta = (516 * u + 128) >>> 8

            let base0 = (298 * c0) >>> 8
            let r0 = clampByte (base0 + rDelta)
            let g0 = clampByte (base0 + gDelta)
            let b0 = clampByte (base0 + bDelta)
            pixels.[p * 2] <- Pixel.pack b0 g0 r0 255uy

            let base1 = (298 * c1) >>> 8
            let r1 = clampByte (base1 + rDelta)
            let g1 = clampByte (base1 + gDelta)
            let b1 = clampByte (base1 + bDelta)
            pixels.[p * 2 + 1] <- Pixel.pack b1 g1 r1 255uy
    pixels

let yuyvToFramebuffer (yuyv: byte[]) (width: int) (height: int) : Framebuffer =
    Framebuffer.ofArray (yuyvToBgra yuyv width height) width height

// ============================================================================
// V4L2 Camera Capture (open / ioctl / read / close)
// ============================================================================

/// V4L2 YUYV camera capture loop using Linux open/ioctl(VIDIOC_S_FMT)/read/close.
type V4l2CameraCapture(devicePath: string, width: int, height: int) =
    let sync = obj()
    let mutable fd = -1
    let mutable actualW = width
    let mutable actualH = height
    let mutable frameBytes = width * height * 2
    let mutable running = false
    let mutable worker: Thread option = None

    member _.ActualWidth = actualW
    member _.ActualHeight = actualH
    member _.IsRunning = Volatile.Read(&running)

    member self.Start(onFrame: Framebuffer -> unit) : Result<unit, string> =
        lock sync (fun () ->
            if running then Ok ()
            else
                let opened = Libc.open_file(devicePath, O_RDWR)
                if opened < 0 then
                    Error (sprintf "Failed to open %s (errno=%d)" devicePath (Marshal.GetLastWin32Error()))
                else
                    // struct v4l2_format = 208 bytes; type @ 0; fmt.pix @ 8
                    let fmt = Array.zeroCreate<byte> 208
                    BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0, 4), V4L2_BUF_TYPE_VIDEO_CAPTURE)
                    BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), uint32 width)
                    BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(12, 4), uint32 height)
                    BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(16, 4), V4L2_PIX_FMT_YUYV)
                    BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(20, 4), V4L2_FIELD_NONE)

                    let pin = GCHandle.Alloc(fmt, GCHandleType.Pinned)
                    let rc =
                        try Libc.ioctl_ptr(opened, unativeint VIDIOC_S_FMT, pin.AddrOfPinnedObject())
                        finally pin.Free()

                    if rc < 0 then
                        let err = Marshal.GetLastWin32Error()
                        Libc.close_fd(opened) |> ignore
                        Error (sprintf "VIDIOC_S_FMT failed on %s (errno=%d)" devicePath err)
                    else
                        let w = int (BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(8, 4)))
                        let h = int (BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(12, 4)))
                        let pixFmt = BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(16, 4))
                        let sizeImg = int (BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(28, 4)))
                        if pixFmt <> V4L2_PIX_FMT_YUYV || w <= 0 || h <= 0 then
                            Libc.close_fd(opened) |> ignore
                            Error (sprintf "Device %s negotiated unsupported pixel format 0x%08X" devicePath pixFmt)
                        else
                            fd <- opened
                            actualW <- w
                            actualH <- h
                            frameBytes <- max (w * h * 2) sizeImg
                            running <- true
                            let th = Thread(fun () ->
                                let buf = Array.zeroCreate<byte> frameBytes
                                while Volatile.Read(&running) do
                                    let bPin = GCHandle.Alloc(buf, GCHandleType.Pinned)
                                    let bytesRead =
                                        try Libc.read_fd(opened, bPin.AddrOfPinnedObject(), unativeint frameBytes)
                                        finally bPin.Free()
                                    if bytesRead <= 0n then
                                        Thread.Sleep(5)
                                    elif int bytesRead >= actualW * actualH * 2 then
                                        let fb = yuyvToFramebuffer buf actualW actualH
                                        try onFrame fb with _ -> ())
                            th.IsBackground <- true
                            th.Name <- "V4L2Capture"
                            worker <- Some th
                            th.Start()
                            Ok ())

    member _.Stop() =
        Volatile.Write(&running, false)
        match worker with
        | Some t ->
            try t.Join(500) |> ignore with _ -> ()
            worker <- None
        | None -> ()
        lock sync (fun () ->
            if fd >= 0 then
                Libc.close_fd(fd) |> ignore
                fd <- -1)

    interface IDisposable with
        member self.Dispose() = self.Stop()

// ============================================================================
// Screen Capture (getDisplayMedia scaffold)
// ============================================================================

type DisplayCaptureStatus =
    | Available of backend: string
    | Unavailable of reason: string

module ScreenCapture =
    /// Probe whether X11 or Wayland screen capture is available in the current session.
    let probeDisplayCapture () : DisplayCaptureStatus =
        let wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")
        let x11 = Environment.GetEnvironmentVariable("DISPLAY")
        if not (String.IsNullOrWhiteSpace(wayland)) then
            Available (sprintf "wayland-portal (%s)" wayland)
        elif not (String.IsNullOrWhiteSpace(x11)) then
            Available (sprintf "x11grab (%s)" x11)
        else
            Unavailable "No active X11 DISPLAY or WAYLAND_DISPLAY session"

    /// Capture a single screen frame (scaffold for getDisplayMedia).
    let captureFrame (width: int) (height: int) : Result<Framebuffer, string> =
        match probeDisplayCapture () with
        | Unavailable reason -> Error reason
        | Available backend when backend.StartsWith("wayland", StringComparison.Ordinal) ->
            Error "Wayland ScreenCast portal requires interactive D-Bus session token"
        | Available _ ->
            let display = Environment.GetEnvironmentVariable("DISPLAY")
            try
                let psi = ProcessStartInfo("ffmpeg")
                psi.UseShellExecute <- false
                psi.RedirectStandardOutput <- true
                psi.RedirectStandardError <- true
                for a in [ "-loglevel"; "error"; "-f"; "x11grab"
                           "-video_size"; sprintf "%dx%d" width height
                           "-i"; display; "-frames:v"; "1"
                           "-f"; "rawvideo"; "-pix_fmt"; "bgra"; "pipe:1" ] do
                    psi.ArgumentList.Add(a)
                use p = Process.Start(psi)
                let expected = width * height * 4
                let raw = Array.zeroCreate<byte> expected
                let mutable off = 0
                let s = p.StandardOutput.BaseStream
                while off < expected do
                    let n = s.Read(raw, off, expected - off)
                    if n <= 0 then off <- expected + 1 else off <- off + n
                p.WaitForExit(1500) |> ignore
                if p.ExitCode <> 0 || off <> expected then
                    Error "x11grab capture returned incomplete frame"
                else
                    let pixels = GC.AllocateUninitializedArray<uint32>(width * height)
                    raw.AsSpan(0, expected).CopyTo(MemoryMarshal.AsBytes<uint32>(pixels.AsSpan()))
                    Ok (Framebuffer.ofArray pixels width height)
            with ex ->
                Error ex.Message

// ============================================================================
// Synthetic Test-Pattern Video & 440Hz Tone Capture Source (Headless Testing)
// ============================================================================

module SyntheticCapture =
    let private colorBars = [|
        (235uy, 235uy, 235uy) // White
        (235uy, 235uy,  16uy) // Yellow
        ( 16uy, 235uy, 235uy) // Cyan
        ( 16uy, 235uy,  16uy) // Green
        (235uy,  16uy, 235uy) // Magenta
        (235uy,  16uy,  16uy) // Red
        ( 16uy,  16uy, 235uy) // Blue
        ( 16uy,  16uy,  16uy) // Black
    |]

    /// Generate an animated BGRA color-bar test-pattern Framebuffer for headless testing.
    let generateVideoFrame (width: int) (height: int) (frameIndex: int) : Framebuffer =
        let pixels = GC.AllocateUninitializedArray<uint32>(width * height)
        let barCount = colorBars.Length
        let boxX = (frameIndex * 18) % max 1 (width - 32)
        let boxY = (height * 2) / 3
        for y = 0 to height - 1 do
            let rowOff = y * width
            let inMovingBoxY = y >= boxY && y < boxY + 24
            for x = 0 to width - 1 do
                let r, g, b =
                    if inMovingBoxY && x >= boxX && x < boxX + 32 then
                        (255uy, 128uy, 0uy)
                    else
                        let barIdx = min (barCount - 1) (x * barCount / max 1 width)
                        colorBars.[barIdx]
                pixels.[rowOff + x] <- Pixel.pack b g r 255uy
        Framebuffer.ofArray pixels width height

    /// Generate phase-continuous interleaved int16 sine wave PCM frames (default 440Hz).
    let generateTonePcm (sampleRate: int) (channels: int) (freqHz: float)
                        (sampleCountPerChannel: int) (phase: byref<float>) (amplitude: float) : int16[] =
        let out = Array.zeroCreate<int16> (sampleCountPerChannel * channels)
        let step = 2.0 * Math.PI * freqHz / float sampleRate
        let amp = max 0.0 (min 1.0 amplitude) * 32767.0
        for i = 0 to sampleCountPerChannel - 1 do
            let s = int16 (Math.Round(Math.Sin(phase) * amp))
            phase <- phase + step
            if phase >= 2.0 * Math.PI then phase <- phase - 2.0 * Math.PI
            for c = 0 to channels - 1 do
                out.[i * channels + c] <- s
        out

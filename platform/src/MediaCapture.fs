/// Linux media capture & device enumeration:
/// - V4L2 /dev/video* enumeration & mmap ring-buffer capture with read() fallback
/// - Pixel format support: MJPEG, NV12, I420 (YU12), and YUYV
/// - PulseAudio/PipeWire audio device enumeration
/// - getDisplayMedia screen capture scaffold
/// - Synthetic test-pattern video & 440Hz tone capture source for headless testing
module Platform.MediaCapture

open System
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

let [<Literal>] private PROT_READ = 1
let [<Literal>] private PROT_WRITE = 2
let [<Literal>] private MAP_SHARED = 1
let [<Literal>] private POLLIN = 1s

let [<Literal>] private VIDIOC_QUERYCAP  = 0x80685600u
let [<Literal>] private VIDIOC_G_FMT     = 0xC0D05604u
let [<Literal>] private VIDIOC_S_FMT     = 0xC0D05605u
let [<Literal>] private VIDIOC_REQBUFS   = 0xC0145608u
let [<Literal>] private VIDIOC_QUERYBUF  = 0xC0585609u
let [<Literal>] private VIDIOC_QBUF      = 0xC058560Fu
let [<Literal>] private VIDIOC_DQBUF     = 0xC0585611u
let [<Literal>] private VIDIOC_STREAMON  = 0x40045612u
let [<Literal>] private VIDIOC_STREAMOFF = 0x40045613u
let [<Literal>] private VIDIOC_S_PARM    = 0xC0CC5616u

let [<Literal>] private V4L2_CAP_VIDEO_CAPTURE = 0x1u
let [<Literal>] private V4L2_CAP_STREAMING = 0x04000000u
let [<Literal>] private V4L2_CAP_DEVICE_CAPS = 0x80000000u
let [<Literal>] private V4L2_BUF_TYPE_VIDEO_CAPTURE = 1u
let [<Literal>] private V4L2_MEMORY_MMAP = 1u
let [<Literal>] private V4L2_FIELD_NONE = 1u

let [<Literal>] V4L2_PIX_FMT_YUYV = 0x56595559u
let [<Literal>] V4L2_PIX_FMT_MJPEG = 0x47504A4Du
let [<Literal>] V4L2_PIX_FMT_NV12 = 0x3231564Eu
let [<Literal>] V4L2_PIX_FMT_YUV420 = 0x32315559u // I420 / YU12

let [<Literal>] private EAGAIN = 11
let [<Literal>] private EINTR = 4

[<Struct; StructLayout(LayoutKind.Sequential)>]
type private PollFd =
    val mutable Fd: int
    val mutable Events: int16
    val mutable Revents: int16

module private Libc =
    [<DllImport("libc", EntryPoint = "open", CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
    extern int open_file(string pathname, int flags)

    [<DllImport("libc", EntryPoint = "ioctl", CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
    extern int ioctl_ptr(int fd, unativeint request, nativeint argp)

    [<DllImport("libc", EntryPoint = "read", CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
    extern nativeint read_fd(int fd, nativeint buf, unativeint count)

    [<DllImport("libc", EntryPoint = "close", CallingConvention = CallingConvention.Cdecl)>]
    extern int close_fd(int fd)

    [<DllImport("libc", EntryPoint = "mmap", CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
    extern nativeint mmap_ptr(nativeint addr, unativeint length, int prot, int flags, int fd, int64 offset)

    [<DllImport("libc", EntryPoint = "munmap", CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
    extern int munmap_ptr(nativeint addr, unativeint length)

    [<DllImport("libc", EntryPoint = "poll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)>]
    extern int poll_fd(PollFd& fds, unativeint nfds, int timeoutMs)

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
                let caps = Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(cap, 84)
                let devCaps = Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(cap, 88)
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

/// Convert YUYV (4:2:2 packed) with explicit row stride into Framebuffer.
let yuyvToFramebufferStride (yuyv: byte[]) (width: int) (height: int) (stride: int) : Framebuffer =
    let effectiveStride = if stride >= width * 2 then stride else width * 2
    if effectiveStride = width * 2 then yuyvToFramebuffer yuyv width height
    else
        let pixels = GC.AllocateUninitializedArray<uint32>(width * height)
        for y = 0 to height - 1 do
            let rowSrc = y * effectiveStride
            let rowDst = y * width
            let pairs = width / 2
            for p = 0 to pairs - 1 do
                let srcOff = rowSrc + p * 4
                if srcOff + 3 < yuyv.Length then
                    let y0 = int yuyv.[srcOff] - 16
                    let u = int yuyv.[srcOff + 1] - 128
                    let y1 = int yuyv.[srcOff + 2] - 16
                    let v = int yuyv.[srcOff + 3] - 128
                    let rD = (409 * v + 128) >>> 8
                    let gD = (-100 * u - 208 * v + 128) >>> 8
                    let bD = (516 * u + 128) >>> 8
                    let b0 = (298 * y0) >>> 8
                    let b1 = (298 * y1) >>> 8
                    pixels.[rowDst + p * 2] <- Pixel.pack (clampByte (b0 + bD)) (clampByte (b0 + gD)) (clampByte (b0 + rD)) 255uy
                    pixels.[rowDst + p * 2 + 1] <- Pixel.pack (clampByte (b1 + bD)) (clampByte (b1 + gD)) (clampByte (b1 + rD)) 255uy
        Framebuffer.ofArray pixels width height

/// Convert NV12 (YUV 4:2:0 semi-planar: Y plane + interleaved UV plane) into BGRA uint32[].
let nv12ToBgra (nv12: byte[]) (width: int) (height: int) (stride: int) : uint32[] =
    let yStride = if stride >= width then stride else width
    let uvPlaneOff = yStride * height
    let pixels = GC.AllocateUninitializedArray<uint32>(width * height)
    for y = 0 to height - 1 do
        let yRow = y * yStride
        let uvRow = uvPlaneOff + (y >>> 1) * yStride
        let dstRow = y * width
        for x = 0 to width - 1 do
            let yIdx = yRow + x
            let uvIdx = uvRow + (x &&& ~~~1)
            if yIdx < nv12.Length && uvIdx + 1 < nv12.Length then
                let c = int nv12.[yIdx] - 16
                let u = int nv12.[uvIdx] - 128
                let v = int nv12.[uvIdx + 1] - 128
                let baseY = (298 * c) >>> 8
                let r = clampByte (baseY + ((409 * v + 128) >>> 8))
                let g = clampByte (baseY + ((-100 * u - 208 * v + 128) >>> 8))
                let b = clampByte (baseY + ((516 * u + 128) >>> 8))
                pixels.[dstRow + x] <- Pixel.pack b g r 255uy
    pixels

let nv12ToFramebuffer (nv12: byte[]) (width: int) (height: int) (stride: int) : Framebuffer =
    Framebuffer.ofArray (nv12ToBgra nv12 width height stride) width height

/// Convert I420 / YU12 (YUV 4:2:0 planar: Y + U + V planes) into BGRA uint32[].
let i420ToBgra (i420: byte[]) (width: int) (height: int) (stride: int) : uint32[] =
    let yStride = if stride >= width then stride else width
    let uvStride = yStride >>> 1
    let uvHeight = (height + 1) >>> 1
    let uPlaneOff = yStride * height
    let vPlaneOff = uPlaneOff + uvStride * uvHeight
    let pixels = GC.AllocateUninitializedArray<uint32>(width * height)
    for y = 0 to height - 1 do
        let yRow = y * yStride
        let uvRow = (y >>> 1) * uvStride
        let dstRow = y * width
        for x = 0 to width - 1 do
            let yIdx = yRow + x
            let uIdx = uPlaneOff + uvRow + (x >>> 1)
            let vIdx = vPlaneOff + uvRow + (x >>> 1)
            if yIdx < i420.Length && uIdx < i420.Length && vIdx < i420.Length then
                let c = int i420.[yIdx] - 16
                let u = int i420.[uIdx] - 128
                let v = int i420.[vIdx] - 128
                let baseY = (298 * c) >>> 8
                let r = clampByte (baseY + ((409 * v + 128) >>> 8))
                let g = clampByte (baseY + ((-100 * u - 208 * v + 128) >>> 8))
                let b = clampByte (baseY + ((516 * u + 128) >>> 8))
                pixels.[dstRow + x] <- Pixel.pack b g r 255uy
    pixels

let i420ToFramebuffer (i420: byte[]) (width: int) (height: int) (stride: int) : Framebuffer =
    Framebuffer.ofArray (i420ToBgra i420 width height stride) width height

/// Decode an MJPEG camera frame in-process using Rbt.Image (zero subprocess spawn).
let mjpegToFramebuffer (mjpeg: byte[]) (length: int) : Framebuffer option =
    if isNull mjpeg || length <= 0 || length > mjpeg.Length then None
    else
        let payload =
            if length = mjpeg.Length then mjpeg
            else
                let sliced = Array.zeroCreate<byte> length
                Buffer.BlockCopy(mjpeg, 0, sliced, 0, length)
                sliced
        match Platform.ImageDecode.decodeBytesToFramebuffer payload with
        | Ok fb -> Some fb
        | Error _ -> None

let private fourCCToString (fourcc: uint32) : string =
    let chars = [|
        char (fourcc &&& 0xFFu)
        char ((fourcc >>> 8) &&& 0xFFu)
        char ((fourcc >>> 16) &&& 0xFFu)
        char ((fourcc >>> 24) &&& 0xFFu)
    |]
    String(chars)

let private convertRawFrameToFramebuffer (pixFmt: uint32) (data: byte[]) (bytesUsed: int) (w: int) (h: int) (stride: int) : Framebuffer option =
    if pixFmt = V4L2_PIX_FMT_MJPEG then
        mjpegToFramebuffer data bytesUsed
    elif pixFmt = V4L2_PIX_FMT_NV12 then
        let minBytes = (if stride >= w then stride else w) * h + ((if stride >= w then stride else w) * (h >>> 1))
        if bytesUsed >= minBytes then Some (nv12ToFramebuffer data w h stride) else None
    elif pixFmt = V4L2_PIX_FMT_YUV420 then
        let yS = if stride >= w then stride else w
        let minBytes = yS * h + (yS >>> 1) * ((h + 1) >>> 1) * 2
        if bytesUsed >= minBytes then Some (i420ToFramebuffer data w h stride) else None
    elif pixFmt = V4L2_PIX_FMT_YUYV then
        if bytesUsed >= w * h * 2 then Some (yuyvToFramebufferStride data w h stride) else None
    else None

// ============================================================================
// V4L2 Camera Capture (mmap ring buffers + MJPEG/NV12/I420/YUYV + read fallback)
// ============================================================================

type private MmapBuffer = {
    Ptr: nativeint
    Length: int
}

/// V4L2 camera capture preferring mmap ring buffers and MJPEG/NV12/I420/YUYV,
/// gracefully falling back to read() / YUYV if the driver rejects mmap or requested format.
type V4l2CameraCapture(devicePath: string, width: int, height: int, ?frameRate: int) =
    let sync = obj()
    let targetFps = max 1 (min 60 (defaultArg frameRate 30))
    let mutable fd = -1
    let mutable actualW = width
    let mutable actualH = height
    let mutable actualFps = targetFps
    let mutable actualPixFmt = 0u
    let mutable actualStride = 0
    let mutable frameBytes = width * height * 2
    let mutable usingMmap = false
    let mutable running = false
    let mutable worker: Thread option = None

    let ioctlBytes (handle: int) (request: uint32) (buf: byte[]) : int =
        let pin = GCHandle.Alloc(buf, GCHandleType.Pinned)
        try Libc.ioctl_ptr(handle, unativeint request, pin.AddrOfPinnedObject())
        finally pin.Free()

    let ioctlInt (handle: int) (request: uint32) (value: int) : int =
        let buf = [| value |]
        let pin = GCHandle.Alloc(buf, GCHandleType.Pinned)
        try Libc.ioctl_ptr(handle, unativeint request, pin.AddrOfPinnedObject())
        finally pin.Free()

    let trySetFormat (handle: int) (reqW: int) (reqH: int) (fourcc: uint32) : (int * int * uint32 * int * int) option =
        // struct v4l2_format = 208 bytes; type @ 0; fmt.pix @ 8 (w@8, h@12, pixfmt@16, field@20, bytesperline@24, sizeimage@28)
        let fmt = Array.zeroCreate<byte> 208
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(fmt, 0, V4L2_BUF_TYPE_VIDEO_CAPTURE)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(fmt, 8, uint32 reqW)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(fmt, 12, uint32 reqH)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(fmt, 16, fourcc)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(fmt, 20, V4L2_FIELD_NONE)
        if ioctlBytes handle VIDIOC_S_FMT fmt < 0 then None
        else
            let w = int (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(fmt, 8))
            let h = int (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(fmt, 12))
            let pixFmt = Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(fmt, 16)
            let bpl = int (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(fmt, 24))
            let sizeImg = int (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(fmt, 28))
            if w > 0 && h > 0 && (pixFmt = V4L2_PIX_FMT_MJPEG || pixFmt = V4L2_PIX_FMT_NV12 || pixFmt = V4L2_PIX_FMT_YUV420 || pixFmt = V4L2_PIX_FMT_YUYV) then
                Some (w, h, pixFmt, bpl, max sizeImg (w * h * 2))
            else None

    let trySetFrameRate (handle: int) (fps: int) : int =
        // struct v4l2_streamparm = 204 bytes; type@0, capture.timeperframe.numerator@12, denominator@16
        let parm = Array.zeroCreate<byte> 204
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(parm, 0, V4L2_BUF_TYPE_VIDEO_CAPTURE)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(parm, 12, 1u)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(parm, 16, uint32 (max 1 fps))
        if ioctlBytes handle VIDIOC_S_PARM parm = 0 then
            let num = int (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(parm, 12))
            let den = int (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(parm, 16))
            if num > 0 && den > 0 then max 1 (den / num) else fps
        else fps

    let unmapAll (buffers: MmapBuffer[]) =
        for b in buffers do
            if b.Ptr <> 0n && b.Ptr <> -1n && b.Length > 0 then
                Libc.munmap_ptr(b.Ptr, unativeint b.Length) |> ignore

    let trySetupMmap (handle: int) (ringCount: int) : MmapBuffer[] option =
        // struct v4l2_requestbuffers = 20 bytes; count@0, type@4, memory@8
        let req = Array.zeroCreate<byte> 20
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(req, 0, uint32 ringCount)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(req, 4, V4L2_BUF_TYPE_VIDEO_CAPTURE)
        Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(req, 8, V4L2_MEMORY_MMAP)
        if ioctlBytes handle VIDIOC_REQBUFS req < 0 then None
        else
            let count = int (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(req, 0))
            if count < 2 then None
            else
                let mapped = ResizeArray<MmapBuffer>(count)
                let mutable ok = true
                let mutable i = 0
                while ok && i < count do
                    // struct v4l2_buffer = 88 bytes; index@0, type@4, bytesused@8, memory@60, m.offset@64, length@72
                    let qbuf = Array.zeroCreate<byte> 88
                    Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(qbuf, 0, uint32 i)
                    Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(qbuf, 4, V4L2_BUF_TYPE_VIDEO_CAPTURE)
                    Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(qbuf, 60, V4L2_MEMORY_MMAP)
                    if ioctlBytes handle VIDIOC_QUERYBUF qbuf < 0 then
                        ok <- false
                    else
                        let offset = int64 (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(qbuf, 64))
                        let length = int (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(qbuf, 72))
                        let ptr = Libc.mmap_ptr(0n, unativeint length, PROT_READ ||| PROT_WRITE, MAP_SHARED, handle, offset)
                        if ptr = -1n || ptr = 0n || length <= 0 then
                            ok <- false
                        else
                            mapped.Add({ Ptr = ptr; Length = length })
                    i <- i + 1
                if not ok then
                    unmapAll (mapped.ToArray())
                    None
                else
                    // Queue all ring buffers before STREAMON.
                    let mutable qOk = true
                    for idx = 0 to mapped.Count - 1 do
                        if qOk then
                            let buf = Array.zeroCreate<byte> 88
                            Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(buf, 0, uint32 idx)
                            Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(buf, 4, V4L2_BUF_TYPE_VIDEO_CAPTURE)
                            Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(buf, 60, V4L2_MEMORY_MMAP)
                            if ioctlBytes handle VIDIOC_QBUF buf < 0 then qOk <- false
                    if not qOk || ioctlInt handle VIDIOC_STREAMON (int V4L2_BUF_TYPE_VIDEO_CAPTURE) < 0 then
                        unmapAll (mapped.ToArray())
                        None
                    else
                        Some (mapped.ToArray())

    member _.ActualWidth = actualW
    member _.ActualHeight = actualH
    member _.ActualFrameRate = actualFps
    member _.PixelFormatFourCC = actualPixFmt
    member _.PixelFormatName = if actualPixFmt = 0u then "" else fourCCToString actualPixFmt
    member _.UsingMmap = usingMmap
    member _.IsRunning = Volatile.Read(&running)

    member self.Start(onFrame: Framebuffer -> unit) : Result<unit, string> =
        lock sync (fun () ->
            if running then Ok ()
            else
                let opened = Libc.open_file(devicePath, O_RDWR ||| O_NONBLOCK)
                if opened < 0 then
                    Error (sprintf "Failed to open %s (errno=%d)" devicePath (Marshal.GetLastWin32Error()))
                else
                    // Prefer MJPEG for >=640x480 USB webcams; fall back through NV12, I420, YUYV.
                    let preferredFormats =
                        if width >= 640 || height >= 480 then
                            [ V4L2_PIX_FMT_MJPEG; V4L2_PIX_FMT_NV12; V4L2_PIX_FMT_YUV420; V4L2_PIX_FMT_YUYV ]
                        else
                            [ V4L2_PIX_FMT_NV12; V4L2_PIX_FMT_YUV420; V4L2_PIX_FMT_YUYV; V4L2_PIX_FMT_MJPEG ]

                    let negOpt =
                        preferredFormats
                        |> List.tryPick (fun fmt ->
                            match trySetFormat opened width height fmt with
                            | Some (_, _, gotFmt, _, _) as res when gotFmt = fmt -> res
                            | _ -> None)
                        |> Option.orElseWith (fun () ->
                            preferredFormats |> List.tryPick (fun fmt -> trySetFormat opened width height fmt))

                    match negOpt with
                    | None ->
                        let err = Marshal.GetLastWin32Error()
                        Libc.close_fd(opened) |> ignore
                        Error (sprintf "VIDIOC_S_FMT failed for MJPEG/NV12/I420/YUYV on %s (errno=%d)" devicePath err)
                    | Some (w, h, pixFmt, bpl, sizeImg) ->
                        let gotFps = trySetFrameRate opened targetFps
                        fd <- opened
                        actualW <- w
                        actualH <- h
                        actualFps <- gotFps
                        actualPixFmt <- pixFmt
                        actualStride <- bpl
                        frameBytes <- sizeImg
                        let capMmap = trySetupMmap opened 4
                        match capMmap with
                        | Some ring ->
                            usingMmap <- true
                            running <- true
                            let th = Thread(fun () ->
                                let mutable scratch = Array.zeroCreate<byte> frameBytes
                                let dqBuf = Array.zeroCreate<byte> 88
                                try
                                    while Volatile.Read(&running) do
                                        let mutable pfd = PollFd(Fd = opened, Events = POLLIN)
                                        let pr = Libc.poll_fd(&pfd, 1un, 100)
                                        if pr > 0 then
                                            Array.Clear(dqBuf, 0, dqBuf.Length)
                                            Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(dqBuf, 4, V4L2_BUF_TYPE_VIDEO_CAPTURE)
                                            Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(dqBuf, 60, V4L2_MEMORY_MMAP)
                                            if ioctlBytes opened VIDIOC_DQBUF dqBuf = 0 then
                                                let idx = int (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(dqBuf, 0))
                                                let bytesUsed = int (Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(dqBuf, 8))
                                                if idx >= 0 && idx < ring.Length then
                                                    let b = ring.[idx]
                                                    let copyLen = min b.Length (max 0 bytesUsed)
                                                    if copyLen > 0 then
                                                        if scratch.Length < copyLen then
                                                            scratch <- Array.zeroCreate<byte> copyLen
                                                        Marshal.Copy(b.Ptr, scratch, 0, copyLen)
                                                        match convertRawFrameToFramebuffer actualPixFmt scratch copyLen actualW actualH actualStride with
                                                        | Some fb -> try onFrame fb with _ -> ()
                                                        | None -> ()
                                                    // Re-queue buffer back into mmap ring immediately.
                                                    Array.Clear(dqBuf, 0, dqBuf.Length)
                                                    Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(dqBuf, 0, uint32 idx)
                                                    Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(dqBuf, 4, V4L2_BUF_TYPE_VIDEO_CAPTURE)
                                                    Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(dqBuf, 60, V4L2_MEMORY_MMAP)
                                                    ioctlBytes opened VIDIOC_QBUF dqBuf |> ignore
                                            else
                                                let err = Marshal.GetLastWin32Error()
                                                if err <> EAGAIN && err <> EINTR then Thread.Sleep(5)
                                        elif pr < 0 then
                                            let err = Marshal.GetLastWin32Error()
                                            if err <> EINTR then Thread.Sleep(5)
                                finally
                                    try ioctlInt opened VIDIOC_STREAMOFF (int V4L2_BUF_TYPE_VIDEO_CAPTURE) |> ignore with _ -> ()
                                    unmapAll ring)
                            th.IsBackground <- true
                            th.Name <- "V4L2Capture-mmap"
                            worker <- Some th
                            th.Start()
                            Ok ()
                        | None ->
                            // Fallback to read() mode (re-negotiate YUYV if driver refused mmap on current format).
                            usingMmap <- false
                            if actualPixFmt <> V4L2_PIX_FMT_YUYV then
                                match trySetFormat opened actualW actualH V4L2_PIX_FMT_YUYV with
                                | Some (fw, fh, fFmt, fBpl, fSize) ->
                                    actualW <- fw; actualH <- fh; actualPixFmt <- fFmt; actualStride <- fBpl; frameBytes <- fSize
                                | None -> ()
                            running <- true
                            let th = Thread(fun () ->
                                let buf = Array.zeroCreate<byte> frameBytes
                                while Volatile.Read(&running) do
                                    let mutable pfd = PollFd(Fd = opened, Events = POLLIN)
                                    let pr = Libc.poll_fd(&pfd, 1un, 100)
                                    if pr > 0 then
                                        let bPin = GCHandle.Alloc(buf, GCHandleType.Pinned)
                                        let bytesRead =
                                            try Libc.read_fd(opened, bPin.AddrOfPinnedObject(), unativeint frameBytes)
                                            finally bPin.Free()
                                        if bytesRead <= 0n then
                                            Thread.Sleep(5)
                                        else
                                            match convertRawFrameToFramebuffer actualPixFmt buf (int bytesRead) actualW actualH actualStride with
                                            | Some fb -> try onFrame fb with _ -> ()
                                            | None -> ()
                                    elif pr < 0 then
                                        Thread.Sleep(5))
                            th.IsBackground <- true
                            th.Name <- "V4L2Capture-read"
                            worker <- Some th
                            th.Start()
                            Ok ())

    member _.Stop() =
        Volatile.Write(&running, false)
        match worker with
        | Some t ->
            try t.Join(750) |> ignore with _ -> ()
            worker <- None
        | None -> ()
        lock sync (fun () ->
            if fd >= 0 then
                Libc.close_fd(fd) |> ignore
                fd <- -1
            usingMmap <- false)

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

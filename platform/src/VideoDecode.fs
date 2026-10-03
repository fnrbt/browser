/// Persistent video decoder worker with memfd pool and Unix socketpair.
/// Decoder is a dumb codec wrapper — all logic (pacing, slots, streaming) lives here.
module Platform.VideoDecode

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Threading
open Microsoft.FSharp.NativeInterop
open Rbt.Renderer

#nowarn "9"

// ============================================================================
// Constants (must match decoder/vid-decoder/protocol.h)
// ============================================================================

let [<Literal>] NUM_SLOTS = 4
let [<Literal>] SLOT_SIZE = 8 * 1024 * 1024       // 8 MB per slot
let [<Literal>] PIXEL_OFFSET = 16                  // slot header size
let [<Literal>] DATA_OFFSET = 16                   // data buffer header size

// Command ops
let [<Literal>] VID_OP_OPEN_FILE   = 1uy
let [<Literal>] VID_OP_OPEN_STREAM = 2uy
let [<Literal>] VID_OP_DECODE      = 3uy
let [<Literal>] VID_OP_CLOSE       = 4uy
let [<Literal>] VID_OP_DECODE_RAW  = 5uy

// Response types
let [<Literal>] VID_RESP_METADATA = 1uy
let [<Literal>] VID_RESP_FRAME    = 2uy
let [<Literal>] VID_RESP_EOF      = 3uy
let [<Literal>] VID_RESP_ERROR    = 4uy
let [<Literal>] VID_RESP_WAIT     = 5uy

// ============================================================================
// Protocol structs
// ============================================================================

[<Struct; StructLayout(LayoutKind.Sequential, Pack = 1, Size = 16)>]
type VidCmd =
    val mutable Op: byte
    val mutable Slot: byte
    val mutable Reserved: uint16
    val mutable Param: uint32
    val mutable PathLen: uint32
    val mutable Reserved2: uint32

[<Struct; StructLayout(LayoutKind.Sequential, Pack = 1, Size = 16)>]
type VidResp =
    val mutable Resp: byte
    val mutable Slot: byte
    val mutable Width: uint16
    val mutable Height: uint16
    val mutable ErrLen: uint16
    val mutable PtsUs: int64

// ============================================================================
// SCM_RIGHTS P/Invoke
// ============================================================================

module private ScmRights =
    // sendmsg for passing fd via SCM_RIGHTS
    [<DllImport("libc", SetLastError = true)>]
    extern nativeint sendmsg(int sockfd, nativeint msg, int flags)

    [<Literal>]
    let SOL_SOCKET = 1
    [<Literal>]
    let SCM_RIGHTS = 1

    let CMSG_ALIGN (len: int) = (len + 7) &&& ~~~7
    let CMSG_SPACE (len: int) = CMSG_ALIGN(16) + CMSG_ALIGN(len)  // sizeof(cmsghdr) = 16 on x86_64

    /// Send a file descriptor over a Unix socket via SCM_RIGHTS.
    let sendFd (sock: int) (fd: int) : bool =
        // Layout: iovec (dummy byte) + msghdr + cmsg buffer
        let dummy = [| 0uy |]
        let dummyPin = GCHandle.Alloc(dummy, GCHandleType.Pinned)
        let cmsgSpace = CMSG_SPACE(4)  // sizeof(int) = 4
        let cmsgBuf = Array.zeroCreate<byte> cmsgSpace
        let cmsgPin = GCHandle.Alloc(cmsgBuf, GCHandleType.Pinned)

        // iovec struct: { iov_base: ptr, iov_len: size_t } — 16 bytes on x86_64
        let iovBuf = Array.zeroCreate<byte> 16
        let iovPin = GCHandle.Alloc(iovBuf, GCHandleType.Pinned)
        BitConverter.GetBytes(int64 (dummyPin.AddrOfPinnedObject())).CopyTo(iovBuf, 0)
        BitConverter.GetBytes(1L).CopyTo(iovBuf, 8)  // iov_len = 1

        // msghdr struct: { name, namelen, iov, iovlen, control, controllen, flags }
        // On x86_64: 8+4+4+8+8+8+8+4+4 = 56 bytes
        let msgBuf = Array.zeroCreate<byte> 56
        let msgPin = GCHandle.Alloc(msgBuf, GCHandleType.Pinned)
        // msg_iov at offset 16 (after name+namelen padding)
        BitConverter.GetBytes(int64 (iovPin.AddrOfPinnedObject())).CopyTo(msgBuf, 16)
        // msg_iovlen at offset 24
        BitConverter.GetBytes(1L).CopyTo(msgBuf, 24)
        // msg_control at offset 32
        BitConverter.GetBytes(int64 (cmsgPin.AddrOfPinnedObject())).CopyTo(msgBuf, 32)
        // msg_controllen at offset 40
        BitConverter.GetBytes(int64 cmsgSpace).CopyTo(msgBuf, 40)

        // Fill cmsghdr: { cmsg_len, cmsg_level, cmsg_type }
        let cmsgLen = CMSG_ALIGN(16) + 4  // header + sizeof(int)
        BitConverter.GetBytes(int64 cmsgLen).CopyTo(cmsgBuf, 0)     // cmsg_len (size_t = 8 bytes)
        BitConverter.GetBytes(SOL_SOCKET).CopyTo(cmsgBuf, 8)        // cmsg_level (int = 4 bytes)
        BitConverter.GetBytes(SCM_RIGHTS).CopyTo(cmsgBuf, 12)       // cmsg_type (int = 4 bytes)
        // fd data after cmsghdr (at offset CMSG_ALIGN(16) = 16)
        BitConverter.GetBytes(fd).CopyTo(cmsgBuf, 16)

        try
            let ret = sendmsg(sock, msgPin.AddrOfPinnedObject(), 0)
            int ret > 0
        finally
            dummyPin.Free()
            cmsgPin.Free()
            iovPin.Free()
            msgPin.Free()

// ============================================================================
// Data buffer for streaming (shared memfd between F# and decoder)
// ============================================================================

type DataBuffer = {
    Fd: int
    Ptr: nativeint
    Size: int
    mutable WriteOffset: int64  // local mirror, written atomically to memfd
}

let createDataBuffer (maxSize: int) : DataBuffer =
    let fd = ImageDecode.Native.memfd_create("vid-data")
    if fd < 0 then failwith "memfd_create failed for data buffer"
    if ImageDecode.Native.ftruncate(fd, int64 maxSize) < 0 then
        ImageDecode.Native.close(fd) |> ignore
        failwith "ftruncate failed for data buffer"
    let ptr = ImageDecode.Native.mmap(0n, unativeint maxSize,
                ImageDecode.Native.PROT_READ ||| ImageDecode.Native.PROT_WRITE,
                ImageDecode.Native.MAP_SHARED, fd, 0L)
    if ptr = -1n then
        ImageDecode.Native.close(fd) |> ignore
        failwith "mmap failed for data buffer"
    // Zero the header
    NativePtr.write (NativePtr.ofNativeInt<int64> ptr) 0L       // write_offset = 0
    NativePtr.write (NativePtr.ofNativeInt<byte> (ptr + 8n)) 0uy // flags = 0
    { Fd = fd; Ptr = ptr; Size = maxSize; WriteOffset = 0L }

/// Write bytes to the data buffer, updating the atomic write_offset.
let writeDataBuffer (buf: DataBuffer) (data: byte[]) (offset: int) (count: int) =
    let newOffset = buf.WriteOffset + int64 count
    if newOffset + int64 DATA_OFFSET > int64 buf.Size then () // overflow — ignore
    else
        Marshal.Copy(data, offset, buf.Ptr + nativeint DATA_OFFSET + nativeint buf.WriteOffset, count)
        buf.WriteOffset <- newOffset
        // Atomic store of write_offset
        NativePtr.write (NativePtr.ofNativeInt<int64> buf.Ptr) newOffset

/// Signal that no more data will be written.
let finishDataBuffer (buf: DataBuffer) =
    NativePtr.write (NativePtr.ofNativeInt<byte> (buf.Ptr + 8n)) 1uy  // FLAG_DONE

/// Signal error on data buffer.
let errorDataBuffer (buf: DataBuffer) =
    NativePtr.write (NativePtr.ofNativeInt<byte> (buf.Ptr + 8n)) 2uy  // FLAG_ERROR

let private dataBufferFlags (buf: DataBuffer) =
    NativePtr.read (NativePtr.ofNativeInt<byte> (buf.Ptr + 8n))

let private deferredStreamOpenMinBytes = 64L * 1024L

let private dataBufferReadyForDeferredOpen (buf: DataBuffer) =
    buf.WriteOffset >= deferredStreamOpenMinBytes ||
    (dataBufferFlags buf &&& 0x03uy) <> 0uy

let private freeDataBuffer (buf: DataBuffer) =
    ImageDecode.Native.munmap(buf.Ptr, unativeint buf.Size) |> ignore
    ImageDecode.Native.close(buf.Fd) |> ignore

// ============================================================================
// Session state
// ============================================================================

type VideoState = Idle | Loading | Playing | Paused | Ended | ErrorState

type VideoSession = {
    mutable State: VideoState
    mutable Width: int
    mutable Height: int
    mutable DurationUs: int64
    mutable CurrentPtsUs: int64
    mutable PlayStartWallUs: int64
    mutable PlayStartPtsUs: int64
    mutable Eof: bool
    mutable HasFirstFrame: bool        // true after first frame decoded
    mutable FirstDecodeQueued: bool    // true while an async first-frame decode is pending
    mutable NextSlot: int              // round-robin slot index
    mutable LastDecodeWaitBytes: int64 // stream offset that last returned WAIT
    mutable DataBuf: DataBuffer option // for streaming sessions
    NodeId: int
    FilePath: string
}

// ============================================================================
// Module state
// ============================================================================

let mutable private sockFd = -1
let mutable private poolPtr = 0n
let mutable private poolFd = -1
let mutable private workerPid = 0
let private sessions = Dictionary<int, VideoSession>()
let private sockLock = obj()           // protects socket I/O (send cmd + recv resp)
let mutable private onReady: unit -> unit = ignore
let mutable private initialized = false

let private pendingInits = Queue<int>()  // session IDs waiting for init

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
let mutable private debugStreamMetadata = 0
let mutable private debugDecodeFrames = 0
let mutable private debugErrors = 0
let mutable private debugLastWidth = 0
let mutable private debugLastHeight = 0
let mutable private debugLastNodeId = 0
let mutable private debugLastPtsUs = 0L

let resetDebugStats () =
    debugOpenStreamAttempts <- 0
    debugStreamMetadata <- 0
    debugDecodeFrames <- 0
    debugErrors <- 0
    debugLastWidth <- 0
    debugLastHeight <- 0
    debugLastNodeId <- 0
    debugLastPtsUs <- 0L

let getDebugStats () = {
    OpenStreamAttempts = debugOpenStreamAttempts
    StreamMetadata = debugStreamMetadata
    DecodeFrames = debugDecodeFrames
    Errors = debugErrors
    LastWidth = debugLastWidth
    LastHeight = debugLastHeight
    LastNodeId = debugLastNodeId
    LastPtsUs = debugLastPtsUs
}

// Pre-pinned buffers
let private cmdBuf = Array.zeroCreate<byte> 16
let private cmdPin = GCHandle.Alloc(cmdBuf, GCHandleType.Pinned)
let private respBuf = Array.zeroCreate<byte> 16
let private respPin = GCHandle.Alloc(respBuf, GCHandleType.Pinned)
let private pathBuf = Array.zeroCreate<byte> 4096
let private pathPin = GCHandle.Alloc(pathBuf, GCHandleType.Pinned)

// ============================================================================
// Wall clock
// ============================================================================

let private wallClockUs () =
    System.Diagnostics.Stopwatch.GetTimestamp() * 1000000L / System.Diagnostics.Stopwatch.Frequency

let private traceDecode (message: string) =
    match Environment.GetEnvironmentVariable("VID_TRACE_DECODE") with
    | "1" | "true" | "True" | "TRUE" -> eprintfn "[vid-decode] %s" message
    | _ -> ()

// ============================================================================
// Find decoder binary
// ============================================================================

let private findDecoder () =
    let envPath = Environment.GetEnvironmentVariable("BROWSER_VID_DECODER_PATH")
    if not (String.IsNullOrEmpty(envPath)) && IO.File.Exists(envPath) then
        envPath
    else
        let baseDir = AppContext.BaseDirectory
        // vid-decoder is built as a static musl binary, so prefer direct
        // invocation and do not depend on a bundled shared-library closure.
        let candidates = [
            "./decoder/vid-decoder/run-vid-decoder"
            "./decoder/vid-decoder/vid-decoder"
            "./decoder/vid-decoder/zig-out/bin/vid-decoder"
            IO.Path.GetFullPath(IO.Path.Combine(baseDir, "..", "..", "..", "..", "decoder", "vid-decoder", "run-vid-decoder"))
            IO.Path.Combine(baseDir, "vid-decoder")
            IO.Path.GetFullPath(IO.Path.Combine(baseDir, "..", "..", "..", "..", "decoder", "vid-decoder", "zig-out", "bin", "vid-decoder"))
            IO.Path.GetFullPath(IO.Path.Combine(baseDir, "..", "..", "..", "..", "decoder", "vid-decoder", "vid-decoder"))
            "decoder/vid-decoder/run-vid-decoder"
            "decoder/vid-decoder/vid-decoder"
            "decoder/vid-decoder/zig-out/bin/vid-decoder"
        ]
        candidates |> List.tryFind IO.File.Exists |> Option.defaultValue "vid-decoder"

// ============================================================================
// Send command and receive response (synchronous, under lock)
// ============================================================================

let private sendCmd (op: byte) (slot: byte) (path: string) : VidResp =
    lock sockLock (fun () ->
        let cmdPtr = cmdPin.AddrOfPinnedObject()
        let mutable cmd = VidCmd()
        cmd.Op <- op
        cmd.Slot <- slot
        cmd.Reserved <- 0us
        cmd.Param <- 0u
        cmd.Reserved2 <- 0u

        let pathBytes =
            if String.IsNullOrEmpty(path) then [||]
            else Text.Encoding.UTF8.GetBytes(path)
        let pathLen = min pathBytes.Length (pathBuf.Length - 1)
        cmd.PathLen <- uint32 pathLen

        Marshal.StructureToPtr(cmd, cmdPtr, false)
        ImageDecode.Native.writeAll sockFd cmdPtr 16

        if pathLen > 0 then
            Buffer.BlockCopy(pathBytes, 0, pathBuf, 0, pathLen)
            ImageDecode.Native.writeAll sockFd (pathPin.AddrOfPinnedObject()) pathLen

        // Read response
        let respPtr = respPin.AddrOfPinnedObject()
        ImageDecode.Native.readExact sockFd respPtr 16
        let resp = Marshal.PtrToStructure<VidResp>(respPtr)

        // Read error message if present
        if resp.ErrLen > 0us then
            let errBuf = Array.zeroCreate<byte> (int resp.ErrLen)
            let errPin = GCHandle.Alloc(errBuf, GCHandleType.Pinned)
            try ImageDecode.Native.readExact sockFd (errPin.AddrOfPinnedObject()) (int resp.ErrLen)
            finally errPin.Free()
            let msg = Text.Encoding.UTF8.GetString(errBuf)
            eprintfn "[vid-decoder] error: %s" msg

        resp)

/// Send OPEN_STREAM command + data fd via SCM_RIGHTS
let private sendOpenStream (dataBuf: DataBuffer) : VidResp =
    lock sockLock (fun () ->
        let cmdPtr = cmdPin.AddrOfPinnedObject()
        let mutable cmd = VidCmd()
        cmd.Op <- VID_OP_OPEN_STREAM
        cmd.Slot <- 0uy
        cmd.PathLen <- 0u
        Marshal.StructureToPtr(cmd, cmdPtr, false)
        ImageDecode.Native.writeAll sockFd cmdPtr 16

        // Send data fd via SCM_RIGHTS
        if not (ScmRights.sendFd sockFd dataBuf.Fd) then
            eprintfn "[vid-decoder] failed to send data fd"

        // Read response
        let respPtr = respPin.AddrOfPinnedObject()
        ImageDecode.Native.readExact sockFd respPtr 16
        let resp = Marshal.PtrToStructure<VidResp>(respPtr)

        if resp.ErrLen > 0us then
            let errBuf = Array.zeroCreate<byte> (int resp.ErrLen)
            let errPin = GCHandle.Alloc(errBuf, GCHandleType.Pinned)
            try ImageDecode.Native.readExact sockFd (errPin.AddrOfPinnedObject()) (int resp.ErrLen)
            finally errPin.Free()
            eprintfn "[vid-decoder] stream error: %s" (Text.Encoding.UTF8.GetString(errBuf))

        resp)

/// Send CLOSE command (no response expected)
/// Send a raw frame to the decoder (VID_OP_DECODE_RAW).
/// codecId: 264=H.264, 86=VP8
let private sendDecodeRaw (slot: byte) (codecId: int) (data: byte[]) : VidResp =
    lock sockLock (fun () ->
        let cmdPtr = cmdPin.AddrOfPinnedObject()
        let mutable cmd = VidCmd()
        cmd.Op <- VID_OP_DECODE_RAW
        cmd.Slot <- slot
        cmd.Param <- uint32 data.Length
        cmd.PathLen <- 0u  // no path data
        cmd.Reserved2 <- uint32 codecId  // codec hint
        cmd.Reserved <- 0us
        cmd.Reserved2 <- 0u
        Marshal.StructureToPtr(cmd, cmdPtr, false)
        ImageDecode.Native.writeAll sockFd cmdPtr 16

        // Send frame data
        let dataPin = GCHandle.Alloc(data, GCHandleType.Pinned)
        try ImageDecode.Native.writeAll sockFd (dataPin.AddrOfPinnedObject()) data.Length
        finally dataPin.Free()

        // Read response
        let respPtr = respPin.AddrOfPinnedObject()
        ImageDecode.Native.readExact sockFd respPtr 16
        Marshal.PtrToStructure<VidResp>(respPtr))

let private sendClose () =
    lock sockLock (fun () ->
        let cmdPtr = cmdPin.AddrOfPinnedObject()
        let mutable cmd = VidCmd()
        cmd.Op <- VID_OP_CLOSE
        Marshal.StructureToPtr(cmd, cmdPtr, false)
        ImageDecode.Native.writeAll sockFd cmdPtr 16)

// ============================================================================
// Tick: called from render callback, decodes next frame if needed
// ============================================================================

/// Advance a single session: decode next frame if behind schedule.
let private tickSession (s: VideoSession) =
    if s.State <> Playing || s.Eof || sockFd < 0 || s.Width = 0 then ()
    else
        let elapsed = wallClockUs() - s.PlayStartWallUs
        let targetPts = s.PlayStartPtsUs + elapsed
        let waitingForNewStreamBytes =
            match s.DataBuf with
            | Some dataBuf when s.LastDecodeWaitBytes = dataBuf.WriteOffset && (dataBufferFlags dataBuf &&& 0x03uy) = 0uy -> true
            | _ -> false
        if (not s.HasFirstFrame || s.CurrentPtsUs < targetPts) && not waitingForNewStreamBytes then
            let slot = byte (s.NextSlot % NUM_SLOTS)
            s.NextSlot <- s.NextSlot + 1
            try
                let resp = sendCmd VID_OP_DECODE slot ""
                match resp.Resp with
                | r when r = VID_RESP_FRAME ->
                    s.LastDecodeWaitBytes <- -1L
                    if not s.HasFirstFrame then
                        s.HasFirstFrame <- true
                        s.PlayStartWallUs <- wallClockUs()
                        s.PlayStartPtsUs <- resp.PtsUs
                    s.CurrentPtsUs <- resp.PtsUs
                    debugDecodeFrames <- debugDecodeFrames + 1
                    debugLastWidth <- int resp.Width
                    debugLastHeight <- int resp.Height
                    debugLastNodeId <- s.NodeId
                    debugLastPtsUs <- resp.PtsUs
                    traceDecode (sprintf "frame node=%d slot=%d size=%dx%d pts=%d frames=%d" s.NodeId (int slot) (int resp.Width) (int resp.Height) resp.PtsUs debugDecodeFrames)
                | r when r = VID_RESP_EOF ->
                    s.Eof <- true
                    s.State <- Ended
                    traceDecode (sprintf "eof node=%d" s.NodeId)
                | r when r = VID_RESP_WAIT ->
                    match s.DataBuf with
                    | Some dataBuf -> s.LastDecodeWaitBytes <- dataBuf.WriteOffset
                    | None -> ()
                    traceDecode (sprintf "decode-wait node=%d" s.NodeId)
                | _ ->
                    s.State <- ErrorState
                    debugErrors <- debugErrors + 1
                    traceDecode (sprintf "decode-error node=%d resp=%d" s.NodeId (int resp.Resp))
            with _ ->
                s.State <- ErrorState
                debugErrors <- debugErrors + 1

let private queueFirstDecodeIfReady (s: VideoSession) =
    if initialized
       && s.State = Playing
       && s.Width > 0
       && not s.HasFirstFrame
       && not s.Eof
       && not s.FirstDecodeQueued then
        s.FirstDecodeQueued <- true
        System.Threading.Tasks.Task.Run(fun () ->
            try
                tickSession s
                if s.HasFirstFrame then onReady()
            finally
                s.FirstDecodeQueued <- false
        ) |> ignore

// ============================================================================
// Public API
// ============================================================================

/// Internal: open a local file source
let private openVideoFileInternal (s: VideoSession) =
    try
        let resp = sendCmd VID_OP_OPEN_FILE 0uy s.FilePath
        if resp.Resp = VID_RESP_METADATA then
            s.Width <- int resp.Width
            s.Height <- int resp.Height
            s.DurationUs <- resp.PtsUs
            if s.State = Loading then s.State <- Paused
            onReady()
            queueFirstDecodeIfReady s
        else
            s.State <- ErrorState
    with ex ->
        eprintfn "[vid-decoder] open file failed: %s" ex.Message
        s.State <- ErrorState

/// Internal: open a streaming source
let private openVideoStreamInternal (s: VideoSession) (dataBuf: DataBuffer) =
    try
        debugOpenStreamAttempts <- debugOpenStreamAttempts + 1
        traceDecode (sprintf "open-stream node=%d bytes=%d done=%b" s.NodeId dataBuf.WriteOffset (NativePtr.read (NativePtr.ofNativeInt<byte> (dataBuf.Ptr + 8n)) = 1uy))
        let resp = sendOpenStream dataBuf
        if resp.Resp = VID_RESP_METADATA then
            s.Width <- int resp.Width
            s.Height <- int resp.Height
            s.DurationUs <- resp.PtsUs
            debugStreamMetadata <- debugStreamMetadata + 1
            debugLastWidth <- s.Width
            debugLastHeight <- s.Height
            debugLastNodeId <- s.NodeId
            debugLastPtsUs <- resp.PtsUs
            traceDecode (sprintf "metadata node=%d size=%dx%d duration=%d metadata=%d" s.NodeId s.Width s.Height s.DurationUs debugStreamMetadata)
            if s.State = Loading then s.State <- Paused
            onReady()
            queueFirstDecodeIfReady s
            true
        elif resp.Resp = VID_RESP_WAIT then
            traceDecode (sprintf "open-stream-wait node=%d bytes=%d" s.NodeId dataBuf.WriteOffset)
            false
        else
            s.State <- ErrorState
            debugErrors <- debugErrors + 1
            traceDecode (sprintf "open-stream-error node=%d resp=%d" s.NodeId (int resp.Resp))
            false
    with ex ->
        eprintfn "[vid-decoder] open stream failed: %s" ex.Message
        s.State <- ErrorState
        debugErrors <- debugErrors + 1
        traceDecode (sprintf "open-stream-exn node=%d error=%s" s.NodeId ex.Message)
        false

/// Initialize the persistent video decoder worker.
let init (onFrameReady: unit -> unit) =
    if initialized then () else
    onReady <- onFrameReady

    let decoderPath = findDecoder ()
    if not (IO.File.Exists(decoderPath)) then
        eprintfn "[vid-decoder] binary not found at %s (video decode disabled)" decoderPath
    else

    let sv = Array.zeroCreate<int> 2
    if ImageDecode.Native.socketpair(ImageDecode.Native.AF_UNIX, ImageDecode.Native.SOCK_STREAM, 0, sv) < 0 then
        failwithf "socketpair failed: errno %d" (Marshal.GetLastWin32Error())
    let sockBrowser = sv.[0]
    let sockWorker = sv.[1]

    let fd = ImageDecode.Native.memfd_create("vid-pool")
    if fd < 0 then failwithf "memfd_create failed: errno %d" (Marshal.GetLastWin32Error())
    let poolSize = int64 (NUM_SLOTS * SLOT_SIZE)
    if ImageDecode.Native.ftruncate(fd, poolSize) < 0 then
        ImageDecode.Native.close(fd) |> ignore
        failwithf "ftruncate failed: errno %d" (Marshal.GetLastWin32Error())
    let ptr = ImageDecode.Native.mmap(0n, unativeint poolSize,
                ImageDecode.Native.PROT_READ ||| ImageDecode.Native.PROT_WRITE,
                ImageDecode.Native.MAP_SHARED, fd, 0L)
    if ptr = -1n then
        ImageDecode.Native.close(fd) |> ignore
        failwithf "mmap failed: errno %d" (Marshal.GetLastWin32Error())
    poolPtr <- ptr
    poolFd <- fd
    sockFd <- sockBrowser

    let args = [| decoderPath; string sockWorker; string fd; string NUM_SLOTS |]
    workerPid <- ImageDecode.Native.spawnProcess decoderPath args sockBrowser
    eprintfn "[vid-decoder] spawned pid %d (%s)" workerPid decoderPath

    ImageDecode.Native.close(sockWorker) |> ignore

    initialized <- true

    // Replay any pending session opens
    while pendingInits.Count > 0 do
        let sid = pendingInits.Dequeue()
        match sessions.TryGetValue(sid) with
        | true, s ->
            match s.DataBuf with
            | Some dataBuf -> openVideoStreamInternal s dataBuf |> ignore
            | None -> openVideoFileInternal s
        | _ -> ()

/// Placeholder for FilePath in streaming sessions
let [<Literal>] private StreamPlaceholder = "<stream>"

/// Open a video from a local file.
let openVideo (sessionId: int) (nodeId: int) (filePath: string) =
    let s = {
        State = Loading; Width = 0; Height = 0; DurationUs = 0L
        CurrentPtsUs = 0L; PlayStartWallUs = 0L; PlayStartPtsUs = 0L
        Eof = false; HasFirstFrame = false; FirstDecodeQueued = false; NextSlot = 0; LastDecodeWaitBytes = -1L; DataBuf = None
        NodeId = nodeId; FilePath = filePath
    }
    sessions.[sessionId] <- s
    if sockFd >= 0 then openVideoFileInternal s
    else pendingInits.Enqueue(sessionId)

/// Open a video from a streaming data buffer.
let openVideoStream (sessionId: int) (nodeId: int) (dataBuf: DataBuffer) =
    let s = {
        State = Loading; Width = 0; Height = 0; DurationUs = 0L
        CurrentPtsUs = 0L; PlayStartWallUs = 0L; PlayStartPtsUs = 0L
        Eof = false; HasFirstFrame = false; FirstDecodeQueued = false; NextSlot = 0; LastDecodeWaitBytes = -1L; DataBuf = Some dataBuf
        NodeId = nodeId; FilePath = StreamPlaceholder
    }
    sessions.[sessionId] <- s
    if sockFd >= 0 then openVideoStreamInternal s dataBuf |> ignore
    else pendingInits.Enqueue(sessionId)

/// Create a session for MSE without sending OPEN_STREAM yet.
/// The open is triggered later by triggerDeferredOpen when data is available.
let openVideoDeferred (sessionId: int) (nodeId: int) (dataBuf: DataBuffer) =
    let s = {
        State = Loading; Width = 0; Height = 0; DurationUs = 0L
        CurrentPtsUs = 0L; PlayStartWallUs = 0L; PlayStartPtsUs = 0L
        Eof = false; HasFirstFrame = false; FirstDecodeQueued = false; NextSlot = 0; LastDecodeWaitBytes = -1L; DataBuf = Some dataBuf
        NodeId = nodeId; FilePath = StreamPlaceholder
    }
    sessions.[sessionId] <- s

/// Get session state and width (for MSE deferred open detection).
let getSessionState (sessionId: int) : (VideoState * int) option =
    match sessions.TryGetValue(sessionId) with
    | true, s -> Some (s.State, s.Width)
    | _ -> None

/// Trigger the deferred OPEN_STREAM for an MSE session (runs on background thread).
let triggerDeferredOpen (sessionId: int) =
    match sessions.TryGetValue(sessionId) with
    | true, s when s.State <> ErrorState && s.Width = 0 ->
        match s.DataBuf with
        | Some dataBuf ->
            traceDecode (sprintf "trigger-open session=%d node=%d bytes=%d" sessionId s.NodeId dataBuf.WriteOffset)
            System.Threading.Tasks.Task.Run(fun () ->
                while sockFd < 0 do System.Threading.Thread.Sleep(50)
                while s.State <> ErrorState && s.Width = 0 do
                    while s.State <> ErrorState && s.Width = 0 && not (dataBufferReadyForDeferredOpen dataBuf) do
                        System.Threading.Thread.Sleep(2)
                    if s.State <> ErrorState && s.Width = 0 && dataBuf.WriteOffset > 0L then
                        let attemptedBytes = dataBuf.WriteOffset
                        let opened = openVideoStreamInternal s dataBuf
                        if not opened && s.State <> ErrorState && s.Width = 0 then
                            let mutable waiting = true
                            while waiting && s.State <> ErrorState && s.Width = 0 do
                                let flags = dataBufferFlags dataBuf
                                if dataBuf.WriteOffset <> attemptedBytes || (flags &&& 0x03uy) <> 0uy then
                                    waiting <- false
                                else
                                    System.Threading.Thread.Sleep(5)
                    else
                        System.Threading.Thread.Sleep(2)
            ) |> ignore
        | None -> ()
    | _ -> ()

/// Start playback. The first frame is kicked immediately when metadata is ready;
/// later pacing is driven by render ticks.
let play (sessionId: int) =
    match sessions.TryGetValue(sessionId) with
    | true, s ->
        s.PlayStartWallUs <- wallClockUs()
        s.PlayStartPtsUs <- s.CurrentPtsUs
        s.State <- Playing
        queueFirstDecodeIfReady s
    | _ -> ()

/// Pause playback.
let pause (sessionId: int) =
    match sessions.TryGetValue(sessionId) with
    | true, s -> s.State <- Paused  // decode pump will notice and stop requesting
    | _ -> ()

/// Close a session.
let closeSession (sessionId: int) =
    match sessions.TryGetValue(sessionId) with
    | true, s ->
        s.State <- ErrorState  // stop decode pump
        s.Eof <- true
        match s.DataBuf with
        | Some buf -> freeDataBuffer buf
        | None -> ()
    | _ -> ()
    sessions.Remove(sessionId) |> ignore
    if sockFd >= 0 then
        try sendClose() with _ -> ()

/// Get current time in seconds.
let getCurrentTime (sessionId: int) : float =
    match sessions.TryGetValue(sessionId) with
    | true, s ->
        if s.State = Playing then
            let elapsed = wallClockUs() - s.PlayStartWallUs
            float (s.PlayStartPtsUs + elapsed) / 1000000.0
        else float s.CurrentPtsUs / 1000000.0
    | _ -> 0.0

/// Get duration in seconds.
let getDuration (sessionId: int) : float =
    match sessions.TryGetValue(sessionId) with
    | true, s -> float s.DurationUs / 1000000.0
    | _ -> 0.0

/// Check if paused.
let isPaused (sessionId: int) : bool =
    match sessions.TryGetValue(sessionId) with
    | true, s -> s.State <> Playing
    | _ -> true

/// Get ready state.
let getReadyState (sessionId: int) : int =
    match sessions.TryGetValue(sessionId) with
    | true, s ->
        match s.State with
        | Idle | Loading | ErrorState -> 0
        | _ -> 4
    | _ -> 0

let getVideoWidth (sessionId: int) : int =
    match sessions.TryGetValue(sessionId) with
    | true, s -> s.Width | _ -> 0

let getVideoHeight (sessionId: int) : int =
    match sessions.TryGetValue(sessionId) with
    | true, s -> s.Height | _ -> 0

/// Returns true if any session is currently playing and can make render progress.
let hasPlayingSession () : bool =
    if not initialized then false
    else
        let mutable found = false
        for kvp in sessions do
            let s = kvp.Value
            if s.State = Playing && s.Width > 0 then found <- true
        found

/// Returns true once any active video session has produced a decoded frame.
let hasDecodedFrame () : bool =
    if not initialized then false
    else
        let mutable found = false
        for kvp in sessions do
            let s = kvp.Value
            if s.HasFirstFrame && s.Width > 0 && s.Height > 0 && s.State <> ErrorState then found <- true
        found

/// Read the latest frame from the pool for a session.
let private getLatestFrame (session: VideoSession) : Framebuffer option =
    if poolPtr = 0n || not session.HasFirstFrame then None
    else
        // The decode pump writes frames round-robin. Find the slot with
        // highest PTS ≤ target time.
        let targetPts =
            if session.State = Playing then
                let elapsed = wallClockUs() - session.PlayStartWallUs
                session.PlayStartPtsUs + elapsed
            else session.CurrentPtsUs
        let mutable bestSlot = -1
        let mutable bestPts = Int64.MinValue
        for i in 0 .. NUM_SLOTS - 1 do
            let hdrPtr = poolPtr + nativeint (i * SLOT_SIZE)
            let wPtr = NativePtr.ofNativeInt<uint16> hdrPtr
            let w = int (NativePtr.read wPtr)
            if w > 0 then
                let ptsPtr = NativePtr.ofNativeInt<int64> (hdrPtr + 8n)
                let pts = NativePtr.read ptsPtr
                if pts <= targetPts && pts > bestPts then
                    bestPts <- pts
                    bestSlot <- i
        if bestSlot < 0 then
            // Take most recent
            for i in 0 .. NUM_SLOTS - 1 do
                let hdrPtr = poolPtr + nativeint (i * SLOT_SIZE)
                let wPtr = NativePtr.ofNativeInt<uint16> hdrPtr
                let w = int (NativePtr.read wPtr)
                if w > 0 then
                    let ptsPtr = NativePtr.ofNativeInt<int64> (hdrPtr + 8n)
                    let pts = NativePtr.read ptsPtr
                    if pts > bestPts then
                        bestPts <- pts
                        bestSlot <- i

        if bestSlot >= 0 then
            let hdrPtr = poolPtr + nativeint (bestSlot * SLOT_SIZE)
            let w = int (NativePtr.read (NativePtr.ofNativeInt<uint16> hdrPtr))
            let h = int (NativePtr.read (NativePtr.ofNativeInt<uint16> (hdrPtr + 2n)))
            if w > 0 && h > 0 then
                Some (Framebuffer.fromNative (hdrPtr + nativeint PIXEL_OFFSET) w h)
            else None
        else None

/// Build framebuffer dictionary for paint.
/// Ticks all playing sessions first (decodes next frame if behind schedule).
let getFramebuffers () : Dictionary<int, Framebuffer> option =
    if not initialized || sessions.Count = 0 then None
    else
        // Advance all playing sessions
        for kvp in sessions do tickSession kvp.Value
        let dict = Dictionary<int, Framebuffer>()
        for kvp in sessions do
            match getLatestFrame kvp.Value with
            | Some fb -> dict.[kvp.Value.NodeId] <- fb
            | None -> ()
        if dict.Count > 0 then Some dict else None

// ============================================================================
// WebRTC raw VP8 frame input — wraps frames in IVF container for the decoder
// ============================================================================

/// Write an IVF file header (32 bytes) to a DataBuffer.
/// fourcc = "VP80", width/height from first keyframe, timebase 1/90000 (RTP clock).
let private writeIvfFileHeader (buf: DataBuffer) (width: int) (height: int) =
    let hdr = Array.zeroCreate<byte> 32
    // Signature "DKIF"
    hdr.[0] <- byte 'D'; hdr.[1] <- byte 'K'; hdr.[2] <- byte 'I'; hdr.[3] <- byte 'F'
    // Version
    hdr.[4] <- 0uy; hdr.[5] <- 0uy
    // Header length
    hdr.[6] <- 32uy; hdr.[7] <- 0uy
    // FourCC "VP80"
    hdr.[8] <- byte 'V'; hdr.[9] <- byte 'P'; hdr.[10] <- byte '8'; hdr.[11] <- byte '0'
    // Width (LE)
    hdr.[12] <- byte (width &&& 0xFF); hdr.[13] <- byte ((width >>> 8) &&& 0xFF)
    // Height (LE)
    hdr.[14] <- byte (height &&& 0xFF); hdr.[15] <- byte ((height >>> 8) &&& 0xFF)
    // Timebase denominator (90000 for RTP)
    let den = 90000
    hdr.[16] <- byte den; hdr.[17] <- byte (den >>> 8); hdr.[18] <- byte (den >>> 16); hdr.[19] <- byte (den >>> 24)
    // Timebase numerator (1)
    hdr.[20] <- 1uy; hdr.[21] <- 0uy; hdr.[22] <- 0uy; hdr.[23] <- 0uy
    // Number of frames (0 = unknown for streaming)
    // Unused (bytes 28-31)
    writeDataBuffer buf hdr 0 32

/// Write one IVF frame header (12 bytes) + frame data to a DataBuffer.
let private writeIvfFrame (buf: DataBuffer) (data: byte[]) (timestamp: uint32) =
    let frameHdr = Array.zeroCreate<byte> 12
    let sz = data.Length
    frameHdr.[0] <- byte sz; frameHdr.[1] <- byte (sz >>> 8)
    frameHdr.[2] <- byte (sz >>> 16); frameHdr.[3] <- byte (sz >>> 24)
    let ts = int64 timestamp
    frameHdr.[4] <- byte ts; frameHdr.[5] <- byte (ts >>> 8)
    frameHdr.[6] <- byte (ts >>> 16); frameHdr.[7] <- byte (ts >>> 24)
    frameHdr.[8] <- byte (ts >>> 32); frameHdr.[9] <- byte (ts >>> 40)
    frameHdr.[10] <- byte (ts >>> 48); frameHdr.[11] <- byte (ts >>> 56)
    writeDataBuffer buf frameHdr 0 12
    writeDataBuffer buf data 0 data.Length

/// Open a WebRTC video session (for receiving remote VP8 video).
/// Returns sessionId. First keyframe triggers decoder open.
let openVideoWebRtc (sessionId: int) (nodeId: int) =
    let dataBuf = createDataBuffer (16 * 1024 * 1024)  // 16 MB ring for incoming frames
    let s = {
        State = Loading; Width = 0; Height = 0; DurationUs = 0L
        CurrentPtsUs = 0L; PlayStartWallUs = 0L; PlayStartPtsUs = 0L
        Eof = false; HasFirstFrame = false; FirstDecodeQueued = false; NextSlot = 0; LastDecodeWaitBytes = -1L
        DataBuf = Some dataBuf; NodeId = nodeId; FilePath = StreamPlaceholder
    }
    sessions.[sessionId] <- s

/// Feed a depacketized VP8 frame into a WebRTC video session.
/// On first keyframe, writes IVF header + opens stream with decoder.
/// Each frame is written as an IVF frame and DECODE is requested immediately.
/// Feed a raw depacketized video frame to the vid-decoder subprocess.
/// Uses VID_OP_DECODE_RAW — sends frame data directly, decoder handles codec internally.
let feedWebRtcFrame (sessionId: int) (data: byte[]) (isKeyframe: bool) (timestamp: uint32) =
    if not initialized || sockFd < 0 || data.Length < 4 then
        eprintfn "[vid-webrtc] skip: init=%b sock=%d len=%d" initialized sockFd data.Length
    else
    match sessions.TryGetValue(sessionId) with
    | false, _ ->
        eprintfn "[vid-webrtc] session %d not found (sessions=%d)" sessionId sessions.Count
    | true, s ->
        let isH264 = data.[0] = 0uy && data.[1] = 0uy && data.[2] = 0uy && data.[3] = 1uy
        let codecId = if isH264 then 264 else 86  // 264=H.264, 86=VP8
        let slot = byte (s.NextSlot % NUM_SLOTS)
        s.NextSlot <- s.NextSlot + 1
        try
            let resp = sendDecodeRaw slot codecId data
            if resp.Resp = VID_RESP_FRAME then
                s.Width <- int resp.Width
                s.Height <- int resp.Height
                s.CurrentPtsUs <- resp.PtsUs
                if not s.HasFirstFrame then
                    s.HasFirstFrame <- true
                    s.State <- Playing
                    s.PlayStartWallUs <- wallClockUs()
                    s.PlayStartPtsUs <- 0L
                    onReady()
                    eprintfn "[vid-webrtc] first decoded frame %dx%d (%s)" s.Width s.Height (if isH264 then "H.264" else "VP8")
        with _ -> ()
    | _ -> ()

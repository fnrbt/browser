/// Linux client for media/rbt_media.h. The pipes transfer ownership, not data:
/// one request and one acknowledgement per operation on the shared memfd.
module internal Platform.MediaWorker

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.IO.MemoryMappedFiles
open System.Reflection
open System.Runtime.InteropServices
open System.Threading
open Microsoft.Win32.SafeHandles
open Rbt.Renderer

module private Linux =
    [<DllImport("libc", SetLastError = true)>]
    extern SafeFileHandle memfd_create(string name, uint32 flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int fcntl(SafeFileHandle fd, int command, int arg)

let private outputOffset = 4096L
let private outputBytes = 64 * 1024 * 1024
let private inputOffset = outputOffset + int64 outputBytes
let private maxInput = 256 * 1024 * 1024
let private program =
    let assembly = Assembly.GetExecutingAssembly().Location
    let directory = if String.IsNullOrEmpty assembly then AppContext.BaseDirectory else Path.GetDirectoryName assembly
    Path.Combine(directory, "rbt-media")

let available = OperatingSystem.IsLinux() && BitConverter.IsLittleEndian && File.Exists program

[<Literal>]
let private premultiply = 16
[<Literal>]
let private moreInput = 8
[<Literal>]
let private directVideo = 4 ||| 1

type Worker internal (view: MemoryMappedViewAccessor, input: Stream, output: Stream, deadline: CancellationTokenSource) =
    let mutable length = 0

    let request (op: int) (flags: int) =
        deadline.Token.ThrowIfCancellationRequested()
        view.Write(0L, 0x314d4252)
        view.Write(4L, op)
        view.Write(8L, length)
        view.Write(12L, flags ||| premultiply)
        deadline.CancelAfter(if flags &&& moreInput <> 0 then 30000 else 5000)
        try
            input.WriteByte(1uy)
            input.Flush()
            if output.ReadByte() <> 1 then invalidOp "Media worker disconnected"
        finally
            deadline.CancelAfter(Timeout.Infinite)
        deadline.Token.ThrowIfCancellationRequested()
        match view.ReadInt32(32L) with
        | status when status < 0 -> invalidOp $"Media worker rejected request {op} ({status})"
        | status -> status

    member _.Append(data: byte[], count: int) =
        view.WriteArray(inputOffset + int64 length, data, 0, count)
        length <- length + count

    member _.Image() =
        if request 1 0 <> 1 then invalidOp "Missing image pixels"

    /// A streaming worker can suspend either OPEN or NEXT inside the demuxer.
    /// Do not switch operations (or overwrite earlier bytes) until it resumes.
    member _.Video(opening, more) =
        let op = if opening then 2 else 3
        let flags = if more then directVideo ||| moreInput else directVideo
        request op flags

    member _.Tracks = view.ReadInt32(48L)
    member _.PtsUs = view.ReadInt64(56L)
    member _.DurationUs = view.ReadInt64(64L)
    member _.Rate = struct (view.ReadInt32(72L), view.ReadInt32(76L))
    member _.SourceWidth = view.ReadInt32(80L)
    member _.SourceHeight = view.ReadInt32(84L)

    member _.Pixels(video: bool) =
        // Never trust dimensions or lengths returned by an external process.
        let w, h = view.ReadInt32(40L), view.ReadInt32(44L)
        let count = int64 w * int64 h
        if w <= 0 || h <= 0 || count > int64 (outputBytes / 4) || view.ReadInt32(36L) <> int count * 4
           || (video && (max w h > 1920 || count > 1920L * 1080L)) then
            invalidOp "Invalid media worker framebuffer"
        // Renderer frames can outlive this operation and even the decoder.
        let pixels = GC.AllocateUninitializedArray<uint32>(int count)
        if view.ReadArray(outputOffset, pixels, 0, pixels.Length) <> pixels.Length then
            invalidOp "Incomplete media worker framebuffer"
        Framebuffer.ofArray pixels w h

let private terminate (child: Process) =
    try child.Kill() with
    | :? InvalidOperationException -> ()
    | :? Win32Exception when child.HasExited -> ()

let run (close: CancellationToken) capacity action =
    if not available then invalidOp "rbt-media unavailable"
    if capacity <= 0 || capacity > maxInput then invalidOp "Media input exceeds worker limit"
    close.ThrowIfCancellationRequested()
    // CLOEXEC prevents concurrent spawns inheriting another page's media.
    // Seal the size before sharing so the worker cannot truncate a live map.
    use fd = Linux.memfd_create("rbt-media", 3u) // MFD_CLOEXEC | MFD_ALLOW_SEALING
    if fd.IsInvalid then raise (Win32Exception(Marshal.GetLastPInvokeError()))
    let size = inputOffset + int64 capacity
    RandomAccess.SetLength(fd, size)
    if Linux.fcntl(fd, 1033, 7) < 0 then // F_ADD_SEALS: SEAL | SHRINK | GROW
        raise (Win32Exception(Marshal.GetLastPInvokeError()))
    use mapping = MemoryMappedFile.CreateFromFile(fd, null, size, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, true)
    use view = mapping.CreateViewAccessor()
    // The Linux worker applies its own address-space, descriptor and CPU limits.
    let start = ProcessStartInfo(program, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true)
    start.Environment.Clear()
    start.ArgumentList.Add("--parent-fd")
    start.ArgumentList.Add(string (fd.DangerousGetHandle()))
    use child = Process.Start(start)
    use input = child.StandardInput
    use output = child.StandardOutput
    use deadline = CancellationTokenSource.CreateLinkedTokenSource(close)
    use _abort = deadline.Token.Register(fun () -> terminate child)
    try
        let result = action (Worker(view, input.BaseStream, output.BaseStream, deadline))
        input.Close()
        if not (child.WaitForExit(5000)) || child.ExitCode <> 0 then invalidOp "Media worker failed"
        result
    finally
        // This also terminates a worker blocked waiting for more stream data.
        if not child.HasExited then
            terminate child
            child.WaitForExit(5000) |> ignore

let decodeImage (data: byte[]) =
    run CancellationToken.None data.Length (fun worker ->
        worker.Append(data, data.Length)
        worker.Image()
        worker.Pixels(false))

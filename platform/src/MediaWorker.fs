/// Linux client for media/rbt_media.h. The pipes transfer ownership, not data:
/// one request and one acknowledgement per operation on the shared memfd.
module internal Platform.MediaWorker

open System
open System.Collections.Generic
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.IO.MemoryMappedFiles
open System.Reflection
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Threading
open Microsoft.FSharp.NativeInterop
open Microsoft.Win32.SafeHandles
open Rbt.Renderer

#nowarn "9"

module private Linux =
    [<DllImport("libc", SetLastError = true)>]
    extern SafeFileHandle memfd_create(string name, uint32 flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int fcntl(SafeFileHandle fd, int command, int arg)

let private outputOffset = 4096L
let private outputBytes = 64 * 1024 * 1024
let private inputOffset = outputOffset + int64 outputBytes
let private maxInput = 256 * 1024 * 1024
/// Bounded ring/pool of reusable sparse memfd output slots for zero-copy image decode leases.
/// Untouched pages in sparse memfds consume no physical RSS; excess concurrent live leases
/// safely fall back to detached managed copies.
let private maxPooledOutputSlots = 8
let private defaultSlotInputCapacity = 16 * 1024 * 1024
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

/// Ref-counted state for a native framebuffer lease. Kept separate from Framebuffer so
/// ConditionalWeakTable<Framebuffer, NativeLeaseState> never creates a value->key cycle.
type internal NativeLeaseState(isNative: bool, releaseFn: unit -> unit) =
    let mutable refCount = 1
    let mutable released = 0

    member _.IsNative = isNative
    member _.IsReleased = Volatile.Read(&released) <> 0

    member _.Retain() =
        let mutable done_ = false
        while not done_ do
            let cur = Volatile.Read(&refCount)
            if cur <= 0 || Volatile.Read(&released) <> 0 then
                raise (ObjectDisposedException("FramebufferLease"))
            if Interlocked.CompareExchange(&refCount, cur + 1, cur) = cur then
                done_ <- true

    member this.Release() =
        let mutable done_ = false
        let mutable shouldRelease = false
        while not done_ do
            let cur = Volatile.Read(&refCount)
            if cur <= 0 then
                done_ <- true
            elif Interlocked.CompareExchange(&refCount, cur - 1, cur) = cur then
                done_ <- true
                if cur = 1 then shouldRelease <- true
        if shouldRelease && Interlocked.Exchange(&released, 1) = 0 then
            GC.SuppressFinalize(this)
            releaseFn ()

    override _.Finalize() =
        if Interlocked.Exchange(&released, 1) = 0 then
            releaseFn ()

/// Explicit ref-counted lease wrapping a decoded Framebuffer. When backed by a pooled memfd
/// slot, Framebuffer uses Framebuffer.fromNative with zero pixel copy; disposing the last
/// lease returns the slot to the pool immediately. Dropping the lease wrapper while keeping
/// Framebuffer alive keeps the backing slot alive via leaseTable until Framebuffer is GC'd.
type FramebufferLease internal (fb: Framebuffer, state: NativeLeaseState, onLastRelease: unit -> unit) =
    member _.Framebuffer = fb
    member _.IsNative = state.IsNative
    member _.IsReleased = state.IsReleased
    member _.Retain() =
        state.Retain()
        new FramebufferLease(fb, state, onLastRelease)
    member _.Release() =
        state.Release()
        if state.IsReleased then onLastRelease ()
    interface IDisposable with
        member this.Dispose() = this.Release()

/// Ephemeron table mapping live Framebuffer records to their native lease state.
/// Values never reference keys, so cached/in-flight Framebuffers keep native slots alive
/// without preventing GC reclamation once no live DrawImage/frame/cache references remain.
let private leaseTable = ConditionalWeakTable<Framebuffer, NativeLeaseState>()

let private registerLease (fb: Framebuffer) (state: NativeLeaseState) =
    leaseTable.AddOrUpdate(fb, state)

let private removeLease (fb: Framebuffer) =
    leaseTable.Remove(fb) |> ignore

let isNativeFramebuffer (fb: Framebuffer) : bool =
    match leaseTable.TryGetValue(fb) with
    | true, state -> state.IsNative && not state.IsReleased
    | false, _ -> false

/// Retains a native lease for fb if one exists. Returns None for managed array-backed images.
let tryRetainFramebuffer (fb: Framebuffer) : IDisposable option =
    match leaseTable.TryGetValue(fb) with
    | true, state when state.IsNative && not state.IsReleased ->
        try
            state.Retain()
            let mutable dropped = 0
            Some { new IDisposable with
                member _.Dispose() =
                    if Interlocked.Exchange(&dropped, 1) = 0 then
                        state.Release()
                        if state.IsReleased then removeLease fb }
        with :? ObjectDisposedException ->
            None
    | _ -> None

/// Explicitly releases a caller's lease reference on fb. Only call when no live DrawImage
/// or frame can reference fb after this release.
let tryReleaseFramebuffer (fb: Framebuffer) : bool =
    match leaseTable.TryGetValue(fb) with
    | true, state when state.IsNative && not state.IsReleased ->
        state.Release()
        if state.IsReleased then removeLease fb
        true
    | _ -> false

let private acquireViewPointer (view: MemoryMappedViewAccessor) : nativeint =
    let mutable ptr = Unchecked.defaultof<nativeptr<byte>>
    view.SafeMemoryMappedViewHandle.AcquirePointer(&ptr)
    NativePtr.toNativeInt ptr + nativeint view.PointerOffset

let private createMemfdMapping (capacity: int) =
    // CLOEXEC prevents concurrent spawns inheriting another page's media.
    // Seal the size before sharing so the worker cannot truncate a live map.
    let fd = Linux.memfd_create("rbt-media", 3u) // MFD_CLOEXEC | MFD_ALLOW_SEALING
    if fd.IsInvalid then
        fd.Dispose()
        raise (Win32Exception(Marshal.GetLastPInvokeError()))
    let mutable mapping : MemoryMappedFile = null
    let mutable view : MemoryMappedViewAccessor = null
    try
        let size = inputOffset + int64 capacity
        RandomAccess.SetLength(fd, size)
        if Linux.fcntl(fd, 1033, 7) < 0 then // F_ADD_SEALS: SEAL | SHRINK | GROW
            raise (Win32Exception(Marshal.GetLastPInvokeError()))
        mapping <- MemoryMappedFile.CreateFromFile(fd, null, size, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, true)
        view <- mapping.CreateViewAccessor()
        fd, mapping, view
    with _ ->
        if not (isNull view) then view.Dispose()
        if not (isNull mapping) then mapping.Dispose()
        fd.Dispose()
        reraise ()

type private OutputSlot(fd: SafeFileHandle, mapping: MemoryMappedFile, view: MemoryMappedViewAccessor, basePtr: nativeint, inputCapacity: int) =
    let mutable disposed = 0
    member _.Fd = fd
    member _.Mapping = mapping
    member _.View = view
    member _.BasePtr = basePtr
    member _.OutputPtr = basePtr + nativeint outputOffset
    member _.InputCapacity = inputCapacity
    member _.IsDisposed = Volatile.Read(&disposed) <> 0
    interface IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                try
                    view.SafeMemoryMappedViewHandle.ReleasePointer()
                finally
                    view.Dispose()
                    mapping.Dispose()
                    fd.Dispose()

let private poolLock = obj ()
let private idleSlots = Stack<OutputSlot>()
let mutable private totalPoolSlots = 0

let private createOutputSlot (capacity: int) : OutputSlot =
    let fd, mapping, view = createMemfdMapping capacity
    try
        let basePtr = acquireViewPointer view
        new OutputSlot(fd, mapping, view, basePtr, capacity)
    with _ ->
        view.Dispose()
        mapping.Dispose()
        fd.Dispose()
        reraise ()

let private acquireOutputSlot (requiredInput: int) : OutputSlot option =
    if requiredInput > defaultSlotInputCapacity then None
    else
        let mutable slot : OutputSlot option = None
        let mutable shouldAlloc = false
        lock poolLock (fun () ->
            if idleSlots.Count > 0 then
                slot <- Some (idleSlots.Pop())
            elif totalPoolSlots < maxPooledOutputSlots then
                totalPoolSlots <- totalPoolSlots + 1
                shouldAlloc <- true)
        if shouldAlloc then
            try
                Some (createOutputSlot defaultSlotInputCapacity)
            with _ ->
                lock poolLock (fun () -> totalPoolSlots <- totalPoolSlots - 1)
                reraise ()
        else
            slot

let private returnOutputSlot (slot: OutputSlot) =
    if not slot.IsDisposed then
        lock poolLock (fun () ->
            if not slot.IsDisposed then
                idleSlots.Push(slot))

type Worker internal (view: MemoryMappedViewAccessor, basePtr: nativeint, inputCapacity: int, ownsPointer: bool, input: Stream, output: Stream, deadline: CancellationTokenSource) =
    let mutable length = 0
    let mutable disposed = 0
    let mutable activeOutputLease = 0

    let request (op: int) (flags: int) =
        if Volatile.Read(&activeOutputLease) > 0 then
            invalidOp "Cannot issue media worker request while a leased output framebuffer is still active"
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

    member _.HasActiveLease = Volatile.Read(&activeOutputLease) > 0

    member _.Append(data: byte[], count: int) =
        if count < 0 || count > data.Length || int64 length + int64 count > int64 inputCapacity then
            invalidOp "Media input exceeds worker limit"
        if count > 0 then
            let dst = Span<byte>(NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> (basePtr + nativeint (inputOffset + int64 length))), count)
            ReadOnlySpan<byte>(data, 0, count).CopyTo(dst)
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

    member internal _.ValidatePixels(video: bool) : struct (int * int * int) =
        // Never trust dimensions or lengths returned by an external process.
        let w, h = view.ReadInt32(40L), view.ReadInt32(44L)
        let count = int64 w * int64 h
        if w <= 0 || h <= 0 || count > int64 (outputBytes / 4) || view.ReadInt32(36L) <> int count * 4
           || (video && (max w h > 1920 || count > 1920L * 1080L)) then
            invalidOp "Invalid media worker framebuffer"
        struct (w, h, int count)

    /// Returns a zero-copy ref-counted Framebuffer.fromNative lease over the worker's output
    /// memfd mapping. The lease must be released before issuing the next request or returning
    /// from MediaWorker.run.
    member this.PixelsLease(video: bool) : FramebufferLease =
        let struct (w, h, _count) = this.ValidatePixels(video)
        let outputPtr = basePtr + nativeint outputOffset
        let fb = Framebuffer.fromNative outputPtr w h
        Interlocked.Increment(&activeOutputLease) |> ignore
        let state = new NativeLeaseState(true, fun () -> Interlocked.Decrement(&activeOutputLease) |> ignore)
        registerLease fb state
        new FramebufferLease(fb, state, fun () -> removeLease fb)

    /// Returns a detached Framebuffer copy safe to retain across subsequent requests and
    /// worker termination (used by streaming VideoDecode and pool-exhaustion fallback).
    member this.Pixels(video: bool) =
        let struct (w, h, count) = this.ValidatePixels(video)
        // Renderer frames can outlive this operation and even the decoder.
        let pixels = GC.AllocateUninitializedArray<uint32>(count)
        let src = ReadOnlySpan<uint32>(NativePtr.toVoidPtr (NativePtr.ofNativeInt<uint32> (basePtr + nativeint outputOffset)), count)
        src.CopyTo(Span<uint32>(pixels))
        Framebuffer.ofArray pixels w h

    interface IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&disposed, 1) = 0 && ownsPointer then
                view.SafeMemoryMappedViewHandle.ReleasePointer()

let private terminate (child: Process) =
    try child.Kill() with
    | :? InvalidOperationException -> ()
    | :? Win32Exception when child.HasExited -> ()

let private startChild (fd: SafeFileHandle) =
    // The Linux worker applies its own address-space, descriptor and CPU limits.
    let start = ProcessStartInfo(program, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true)
    start.Environment.Clear()
    start.ArgumentList.Add("--parent-fd")
    start.ArgumentList.Add(string (fd.DangerousGetHandle()))
    Process.Start(start)

let run (close: CancellationToken) capacity action =
    if not available then invalidOp "rbt-media unavailable"
    if capacity <= 0 || capacity > maxInput then invalidOp "Media input exceeds worker limit"
    close.ThrowIfCancellationRequested()
    let fd, mapping, view = createMemfdMapping capacity
    use _fd = fd
    use _mapping = mapping
    use _view = view
    let basePtr = acquireViewPointer view
    let mutable pointerReleased = false
    try
        use child = startChild fd
        use input = child.StandardInput
        use output = child.StandardOutput
        use deadline = CancellationTokenSource.CreateLinkedTokenSource(close)
        use _abort = deadline.Token.Register(fun () -> terminate child)
        try
            use worker = new Worker(view, basePtr, capacity, false, input.BaseStream, output.BaseStream, deadline)
            let result = action worker
            if worker.HasActiveLease then
                invalidOp "Media worker action returned while a leased output framebuffer is still active"
            input.Close()
            if not (child.WaitForExit(5000)) || child.ExitCode <> 0 then invalidOp "Media worker failed"
            result
        finally
            // This also terminates a worker blocked waiting for more stream data.
            if not child.HasExited then
                terminate child
                child.WaitForExit(5000) |> ignore
    finally
        if not pointerReleased then
            pointerReleased <- true
            view.SafeMemoryMappedViewHandle.ReleasePointer()

/// Decodes an image into a pooled sparse memfd output slot and returns a zero-copy
/// Framebuffer.fromNative lease. Safely falls back to a detached copy when all ring slots
/// are currently leased or input exceeds the default slot input capacity.
let decodeImageLease (data: byte[]) : FramebufferLease =
    if not available then invalidOp "rbt-media unavailable"
    if data.Length <= 0 || data.Length > maxInput then invalidOp "Media input exceeds worker limit"
    match acquireOutputSlot data.Length with
    | Some slot ->
        let mutable transferred = false
        try
            use child = startChild slot.Fd
            use input = child.StandardInput
            use output = child.StandardOutput
            use deadline = new CancellationTokenSource()
            use _abort = deadline.Token.Register(fun () -> terminate child)
            try
                use worker = new Worker(slot.View, slot.BasePtr, slot.InputCapacity, false, input.BaseStream, output.BaseStream, deadline)
                worker.Append(data, data.Length)
                worker.Image()
                input.Close()
                if not (child.WaitForExit(5000)) || child.ExitCode <> 0 then invalidOp "Media worker failed"
                // Re-validate dimensions/lengths after worker exit so nothing can mutate them post-check.
                let struct (w, h, _count) = worker.ValidatePixels(false)
                let fb = Framebuffer.fromNative slot.OutputPtr w h
                let state = new NativeLeaseState(true, fun () -> returnOutputSlot slot)
                registerLease fb state
                transferred <- true
                new FramebufferLease(fb, state, fun () -> removeLease fb)
            finally
                if not child.HasExited then
                    terminate child
                    child.WaitForExit(5000) |> ignore
        finally
            if not transferred then
                returnOutputSlot slot
    | None ->
        let fb =
            run CancellationToken.None data.Length (fun worker ->
                worker.Append(data, data.Length)
                worker.Image()
                worker.Pixels(false))
        let state = new NativeLeaseState(false, ignore)
        new FramebufferLease(fb, state, ignore)

/// Decodes an image and returns its Framebuffer. When backed by a pooled memfd lease, the
/// slot stays alive via the ephemeron lease table until the Framebuffer is GC'd (or released).
let decodeImage (data: byte[]) : Framebuffer =
    (decodeImageLease data).Framebuffer

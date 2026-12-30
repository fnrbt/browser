#nowarn "9"
module App.EngineProcessTransport

open System
open System.IO
open System.IO.MemoryMappedFiles
open System.IO.Pipes
open System.Net.Sockets
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Microsoft.FSharp.NativeInterop
open Js.Asm

[<Literal>]
let CanvasShmCapacity = 16 * 1024 * 1024

type SharedCanvasShm private (path: string, ownsFile: bool, mmf: MemoryMappedFile option, accessor: MemoryMappedViewAccessor option, basePtr: nativeint, capacity: int, usesRawMmap: bool) =
    let mutable refCount = 1
    let mutable ptrAcquired = true
    let mutable unlinked = 0

    static let shmPath (session: Guid) =
        if OperatingSystem.IsLinux() then
            sprintf "/dev/shm/browser-canvas-%s.shm" (session.ToString("N"))
        else
            let dir = if Directory.Exists "/dev/shm" then "/dev/shm" else Path.GetTempPath()
            Path.Combine(dir, sprintf "browser-canvas-%s.shm" (session.ToString("N")))

    member _.BasePtr = basePtr
    member _.Capacity = capacity

    member _.UnlinkFile() =
        if ownsFile && Interlocked.Exchange(&unlinked, 1) = 0 then
            if OperatingSystem.IsLinux() then
                LinuxIpc.unlinkPath path
            else
                try if File.Exists path then File.Delete path with _ -> ()

    member _.AddRef() : bool =
        let rec spin () =
            let cur = Volatile.Read(&refCount)
            if cur <= 0 then false
            elif Interlocked.CompareExchange(&refCount, cur + 1, cur) = cur then true
            else spin ()
        spin ()

    member this.Release() =
        if Interlocked.Decrement(&refCount) = 0 then
            if usesRawMmap then
                if ptrAcquired then
                    ptrAcquired <- false
                    try LinuxIpc.munmapShared basePtr (int64 capacity) with _ -> ()
            else
                if ptrAcquired then
                    ptrAcquired <- false
                    match accessor with
                    | Some a -> try a.SafeMemoryMappedViewHandle.ReleasePointer() with _ -> ()
                    | None -> ()
                match accessor with
                | Some a -> try a.Dispose() with _ -> ()
                | None -> ()
                match mmf with
                | Some m -> try m.Dispose() with _ -> ()
                | None -> ()
            this.UnlinkFile()

    interface IDisposable with
        member this.Dispose() = this.Release()

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    static member private CreateManaged(path: string) : SharedCanvasShm option =
        try
            let opts = FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite)
            if not (OperatingSystem.IsWindows()) then
                opts.UnixCreateMode <- Nullable(UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            use fs = new FileStream(path, opts)
            fs.SetLength(int64 CanvasShmCapacity)
            let mmf = MemoryMappedFile.CreateFromFile(fs, null, int64 CanvasShmCapacity, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false)
            let accessor = mmf.CreateViewAccessor(0L, int64 CanvasShmCapacity, MemoryMappedFileAccess.ReadWrite)
            let mutable ptr = NativePtr.ofNativeInt<byte> 0n
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(&ptr)
            Some (new SharedCanvasShm(path, true, Some mmf, Some accessor, NativePtr.toNativeInt ptr, CanvasShmCapacity, false))
        with _ ->
            try if File.Exists path then File.Delete path with _ -> ()
            None

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    static member private OpenManaged(path: string) : SharedCanvasShm option =
        try
            if not (File.Exists path) then None
            else
                use fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)
                let cap = int fs.Length
                if cap <= 0 then None
                else
                    let mmf = MemoryMappedFile.CreateFromFile(fs, null, int64 cap, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false)
                    let accessor = mmf.CreateViewAccessor(0L, int64 cap, MemoryMappedFileAccess.ReadWrite)
                    let mutable ptr = NativePtr.ofNativeInt<byte> 0n
                    accessor.SafeMemoryMappedViewHandle.AcquirePointer(&ptr)
                    Some (new SharedCanvasShm(path, false, Some mmf, Some accessor, NativePtr.toNativeInt ptr, cap, false))
        with _ ->
            None

    static member Create(session: Guid) : SharedCanvasShm option =
        let path = shmPath session
        if OperatingSystem.IsLinux() then
            try
                let fd, cap = LinuxIpc.openShmFile path true (int64 CanvasShmCapacity)
                let ptr =
                    try LinuxIpc.mmapShared fd cap 0L
                    finally LinuxIpc.closeFd fd
                Some (new SharedCanvasShm(path, true, None, None, ptr, int cap, true))
            with _ ->
                LinuxIpc.unlinkPath path
                None
        else
            SharedCanvasShm.CreateManaged(path)

    static member Open(session: Guid) : SharedCanvasShm option =
        let path = shmPath session
        if OperatingSystem.IsLinux() then
            try
                let fd, cap = LinuxIpc.openShmFile path false 0L
                if cap <= 0L then
                    LinuxIpc.closeFd fd
                    None
                else
                    let ptr =
                        try LinuxIpc.mmapShared fd cap 0L
                        finally LinuxIpc.closeFd fd
                    Some (new SharedCanvasShm(path, false, None, None, ptr, int cap, true))
            with _ ->
                None
        else
            SharedCanvasShm.OpenManaged(path)

/// Parent-owned append-only shared memory for system font bytes (memfd + SCM_RIGHTS,
/// safe inside `bwrap --dev /dev`). Workers map PROT_READ only and intercept query tag 20 locally.
module SharedFontShm =
    open System.Collections.Generic
    [<Literal>]
    let TotalBytes = 67108864L // 64 MiB sparse memfd
    [<Literal>]
    let private Magic = 0x31465453 // "STF1"
    [<Literal>]
    let private Version = 1
    [<Literal>]
    let private SlotTableOffset = 4096
    [<Literal>]
    let private SlotCapacity = 2048
    [<Literal>]
    let private SlotBytes = 16
    [<Literal>]
    let private DataOffset = 36864 // 4096 + 2048 * 16 = 36864 (page-aligned)
    [<Literal>]
    let private DataCapacity = 67072000 // int TotalBytes - DataOffset
    [<Literal>]
    let private PublishedCountOffset = 64
    [<Literal>]
    let private DataCursorOffset = 68

    let private writeI32 (ptr: nativeint) (off: int) (v: int) =
        Marshal.WriteInt32(ptr, off, v)

    let private readI32 (ptr: nativeint) (off: int) : int =
        Marshal.ReadInt32(ptr, off)

    type Writer private (fd: int, ptr: nativeint) =
        let gate = obj ()
        let published = HashSet<int>()
        let mutable slotCount = 0
        let mutable dataCursor = 0
        let mutable disposed = false

        static let instance =
            lazy (
                if not (OperatingSystem.IsLinux()) then None
                else
                    let mutable fd = -1
                    let mutable ptr = 0n
                    try
                        fd <- LinuxIpc.createMemfd "browser-fonts" TotalBytes
                        ptr <- LinuxIpc.mmapShared fd TotalBytes 0L
                        writeI32 ptr 0 Magic
                        writeI32 ptr 4 Version
                        writeI32 ptr 8 SlotCapacity
                        writeI32 ptr 12 DataOffset
                        writeI32 ptr 16 DataCapacity
                        writeI32 ptr PublishedCountOffset 0
                        writeI32 ptr DataCursorOffset 0
                        let w = new Writer(fd, ptr)
                        AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> (w :> IDisposable).Dispose())
                        Some w
                    with _ ->
                        if ptr <> 0n then LinuxIpc.munmapShared ptr TotalBytes
                        if fd >= 0 then LinuxIpc.closeFd fd
                        None)

        static member TryDefault() : Writer option = instance.Value

        member _.DupFd() : int =
            lock gate (fun () ->
                if disposed || fd < 0 then -1
                else
                    try LinuxIpc.dupFd fd
                    with _ -> -1)

        member _.Publish(handle: int, bytes: byte[]) : unit =
            if handle > 0 && not (isNull bytes) && bytes.Length > 0 then
                lock gate (fun () ->
                    if not disposed && not (published.Contains handle) && slotCount < SlotCapacity then
                        let aligned = (bytes.Length + 7) &&& (~~~7)
                        if aligned > 0 && dataCursor <= DataCapacity - aligned then
                            let offset = dataCursor
                            Marshal.Copy(bytes, 0, ptr + nativeint (DataOffset + offset), bytes.Length)
                            let slotOff = SlotTableOffset + slotCount * SlotBytes
                            writeI32 ptr slotOff handle
                            writeI32 ptr (slotOff + 4) offset
                            writeI32 ptr (slotOff + 8) bytes.Length
                            writeI32 ptr (slotOff + 12) 1
                            Threading.Thread.MemoryBarrier()
                            dataCursor <- offset + aligned
                            let nextCount = slotCount + 1
                            slotCount <- nextCount
                            published.Add handle |> ignore
                            writeI32 ptr PublishedCountOffset nextCount
                            Threading.Thread.MemoryBarrier()
                            writeI32 ptr DataCursorOffset dataCursor)

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    if not disposed then
                        disposed <- true
                        if ptr <> 0n then LinuxIpc.munmapShared ptr TotalBytes
                        if fd >= 0 then LinuxIpc.closeFd fd)

    type Reader private (ptr: nativeint) =
        let gate = obj ()
        let index = Dictionary<int, struct (int * int)>()
        let mutable lastSeen = 0
        let mutable disposed = false

        static member TryAttachReadOnly(fd: int) : Reader option =
            if fd < 0 || not (OperatingSystem.IsLinux()) then
                if fd >= 0 then LinuxIpc.closeFd fd
                None
            else
                let mutable ptr = 0n
                try
                    ptr <-
                        try LinuxIpc.mmapReadOnly fd TotalBytes 0L
                        finally LinuxIpc.closeFd fd
                    if readI32 ptr 0 = Magic
                       && readI32 ptr 4 = Version
                       && readI32 ptr 8 = SlotCapacity
                       && readI32 ptr 12 = DataOffset
                       && readI32 ptr 16 = DataCapacity then
                        Some (new Reader(ptr))
                    else
                        LinuxIpc.munmapShared ptr TotalBytes
                        None
                with _ ->
                    if ptr <> 0n then LinuxIpc.munmapShared ptr TotalBytes
                    None

        member _.TryLength(handle: int) : int =
            if handle <= 0 then -1
            else
                lock gate (fun () ->
                    if disposed then -1
                    else
                        let mutable entry = Unchecked.defaultof<struct (int * int)>
                        if not (index.TryGetValue(handle, &entry)) then
                            let pubCount = readI32 ptr PublishedCountOffset
                            Threading.Thread.MemoryBarrier()
                            let clamped = min SlotCapacity pubCount
                            if clamped > lastSeen then
                                for i = lastSeen to clamped - 1 do
                                    let slotOff = SlotTableOffset + i * SlotBytes
                                    let h = readI32 ptr slotOff
                                    let off = readI32 ptr (slotOff + 4)
                                    let len = readI32 ptr (slotOff + 8)
                                    if h > 0 && off >= 0 && len > 0 && off <= DataCapacity - len then
                                        index.[h] <- struct (off, len)
                                lastSeen <- clamped
                            if not (index.TryGetValue(handle, &entry)) then -1
                            else
                                let struct (_, totalLen) = entry
                                totalLen
                        else
                            let struct (_, totalLen) = entry
                            totalLen)

        member _.TryCopyTo(handle: int, start: int, dest: nativeint, count: int) : int =
            if handle <= 0 || start < 0 || count < 0 || dest = 0n then -1
            else
                lock gate (fun () ->
                    if disposed then -1
                    else
                        let mutable entry = Unchecked.defaultof<struct (int * int)>
                        if not (index.TryGetValue(handle, &entry)) then
                            let pubCount = readI32 ptr PublishedCountOffset
                            Threading.Thread.MemoryBarrier()
                            let clamped = min SlotCapacity pubCount
                            if clamped > lastSeen then
                                for i = lastSeen to clamped - 1 do
                                    let slotOff = SlotTableOffset + i * SlotBytes
                                    let h = readI32 ptr slotOff
                                    let off = readI32 ptr (slotOff + 4)
                                    let len = readI32 ptr (slotOff + 8)
                                    if h > 0 && off >= 0 && len > 0 && off <= DataCapacity - len then
                                        index.[h] <- struct (off, len)
                                lastSeen <- clamped
                            if not (index.TryGetValue(handle, &entry)) then -1
                            else
                                let struct (off, totalLen) = entry
                                if start > totalLen then -1
                                else
                                    let take = min count (totalLen - start)
                                    if take > 0 then
                                        Buffer.MemoryCopy(
                                            (ptr + nativeint (DataOffset + off + start)).ToPointer(),
                                            dest.ToPointer(),
                                            int64 take,
                                            int64 take)
                                    take
                        else
                            let struct (off, totalLen) = entry
                            if start > totalLen then -1
                            else
                                let take = min count (totalLen - start)
                                if take > 0 then
                                    Buffer.MemoryCopy(
                                        (ptr + nativeint (DataOffset + off + start)).ToPointer(),
                                        dest.ToPointer(),
                                        int64 take,
                                        int64 take)
                                take)

        member _.TryReadSlice(handle: int, start: int, count: int) : (byte[] * int) option =
            if handle <= 0 || start < 0 || count <= 0 then None
            else
                lock gate (fun () ->
                    if disposed then None
                    else
                        let mutable entry = Unchecked.defaultof<struct (int * int)>
                        if not (index.TryGetValue(handle, &entry)) then
                            let pubCount = readI32 ptr PublishedCountOffset
                            Threading.Thread.MemoryBarrier()
                            let clamped = min SlotCapacity pubCount
                            if clamped > lastSeen then
                                for i = lastSeen to clamped - 1 do
                                    let slotOff = SlotTableOffset + i * SlotBytes
                                    let h = readI32 ptr slotOff
                                    let off = readI32 ptr (slotOff + 4)
                                    let len = readI32 ptr (slotOff + 8)
                                    if h > 0 && off >= 0 && len > 0 && off <= DataCapacity - len then
                                        index.[h] <- struct (off, len)
                                lastSeen <- clamped
                            if not (index.TryGetValue(handle, &entry)) then None
                            else
                                let struct (off, totalLen) = entry
                                if start > totalLen then None
                                else
                                    let take = min count (totalLen - start)
                                    let buf = Array.zeroCreate<byte> take
                                    if take > 0 then
                                        Marshal.Copy(ptr + nativeint (DataOffset + off + start), buf, 0, take)
                                    Some (buf, totalLen)
                        else
                            let struct (off, totalLen) = entry
                            if start > totalLen then None
                            else
                                let take = min count (totalLen - start)
                                let buf = Array.zeroCreate<byte> take
                                if take > 0 then
                                    Marshal.Copy(ptr + nativeint (DataOffset + off + start), buf, 0, take)
                                Some (buf, totalLen))

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    if not disposed then
                        disposed <- true
                        if ptr <> 0n then LinuxIpc.munmapShared ptr TotalBytes)

[<Literal>]
let MaxPayloadBytes = 128 * 1024 * 1024

[<Literal>]
let private HeaderBytes = 40

[<Literal>]
let private Magic = 0x314D5642u

[<Literal>]
let private KindHasFdsFlag = 0x40000000

[<Literal>]
let MaxTransportFds = 252

type MessageKind =
    | Request = 1
    | Response = 2
    | Failure = 3
    | NativeRequest = 4
    | NativeResponse = 5

type Message =
    { Kind: MessageKind
      RequestId: int64
      Payload: byte[] }

let private validKind (kind: int) = kind >= 1 && kind <= 5

let private encodeHeader (session: Guid) (message: Message) (hasFds: bool) (header: byte[]) =
    Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(header, 0, Magic)
    Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(header, 4, 1)
    if not (session.TryWriteBytes(header.AsSpan(8, 16))) then
        invalidOp "Could not encode transport session"
    let kindField = int message.Kind ||| (if hasFds then KindHasFdsFlag else 0)
    Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(header, 24, kindField)
    Rbt.Stdlib.BitConverter.WriteInt64LittleEndian(header, 28, message.RequestId)
    Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(header, 36, message.Payload.Length)

let private decodeHeader (session: Guid) (header: byte[]) =
    let magic = Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(header, 0)
    let version = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(header, 4)
    let receivedSession = Guid(ReadOnlySpan<byte>(header, 8, 16))
    let rawKind = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(header, 24)
    let hasFds = (rawKind &&& KindHasFdsFlag) <> 0
    let kind = rawKind &&& ~~~KindHasFdsFlag
    let requestId = Rbt.Stdlib.BitConverter.ReadInt64LittleEndian(header, 28)
    let length = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(header, 36)
    if magic <> Magic || version <> 1 || receivedSession <> session ||
       not (validKind kind) || requestId <= 0L || length < 0 || length > MaxPayloadBytes then
        raise (InvalidDataException("Invalid transport header"))
    enum<MessageKind> kind, requestId, length, hasFds

/// A framed duplex stream. Reads and writes are synchronous: each side reads on a thread of its
/// own, and a message is one write (header and payload together), so the reader wakes once per
/// message and no completion goes through the socket engine and a pool thread. Receive has
/// exactly one consumer; sends are serialized. Disposing the connection owns and closes the
/// underlying stream, which also ends a blocked Receive or Send.
type Connection private (streamOpt: Stream option, rawFd: int, session: Guid) =
    let sendGate = obj()
    let mutable isClosed = 0
    let mutable receiving = 0
    let fdForAncillary =
        if rawFd >= 0 then rawFd
        else
            match streamOpt with
            | Some (:? NetworkStream as ns) -> int ns.Socket.Handle
            | _ -> -1

    let close () =
        if Interlocked.Exchange(&isClosed, 1) = 0 then
            if rawFd >= 0 then
                LinuxIpc.shutdownFd rawFd
                LinuxIpc.closeFd rawFd
            else
                match streamOpt with
                | Some s -> s.Dispose()
                | None -> ()

    let ensureOpen () =
        if Volatile.Read(&isClosed) <> 0 then
            raise (ObjectDisposedException("Connection"))

    let readExact (buffer: byte[]) (offset0: int) (count0: int) (allowCleanEof: bool) =
        let mutable offset = offset0
        let targetEnd = offset0 + count0
        let mutable eof = false
        while offset < targetEnd && not eof do
            let count =
                if rawFd >= 0 then
                    LinuxIpc.unixRecv rawFd (buffer.AsSpan(offset, targetEnd - offset))
                else
                    streamOpt.Value.Read(buffer, offset, targetEnd - offset)
            if count = 0 then
                if offset = offset0 && allowCleanEof then
                    eof <- true
                else
                    raise (InvalidDataException("Unexpected EOF in transport frame"))
            else
                offset <- offset + count
        not eof

    let validateMessage (message: Message) =
        if isNull message.Payload then nullArg "message.Payload"
        if not (validKind (int message.Kind)) then invalidArg "message" "Unknown message kind"
        if message.RequestId <= 0L then invalidArg "message" "Request ID must be positive"
        if message.Payload.Length > MaxPayloadBytes then invalidArg "message" "Payload exceeds transport limit"

    let sendFrameWithOptionalFds (message: Message) (fds: int[] option) =
        validateMessage message
        let hasFds =
            match fds with
            | Some arr when arr.Length > 0 ->
                if not (OperatingSystem.IsLinux()) then raise (NotSupportedException("FD passing is only supported on Linux"))
                if arr.Length > MaxTransportFds then invalidArg "fds" "Too many file descriptors"
                if fdForAncillary < 0 then invalidOp "FD passing requires an AF_UNIX socket connection"
                true
            | _ -> false
        ensureOpen ()
        let frame = Array.zeroCreate<byte> (HeaderBytes + message.Payload.Length)
        encodeHeader session message hasFds frame
        Buffer.BlockCopy(message.Payload, 0, frame, HeaderBytes, message.Payload.Length)
        lock sendGate (fun () ->
            ensureOpen ()
            try
                if rawFd >= 0 then
                    LinuxIpc.unixSendAll rawFd (ReadOnlySpan<byte>(frame))
                else
                    streamOpt.Value.Write(frame, 0, frame.Length)
                if hasFds then
                    let countBuf = Array.zeroCreate<byte> 4
                    let arr = fds.Value
                    Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(countBuf, 0, arr.Length)
                    let sent = LinuxIpc.sendMsgWithFds fdForAncillary (ReadOnlySpan<byte>(countBuf)) (ReadOnlySpan<int>(arr))
                    if sent <= 0 then
                        raise (IOException("Failed to send transport file descriptors"))
                    if sent < 4 then
                        if rawFd >= 0 then
                            LinuxIpc.unixSendAll rawFd (ReadOnlySpan<byte>(countBuf, sent, 4 - sent))
                        else
                            streamOpt.Value.Write(countBuf, sent, 4 - sent)
            with ex ->
                close ()
                raise ex)

    let recvFds (fd: int) : int[] =
        let countBuf = Array.zeroCreate<byte> 4
        let fdsOut = Array.zeroCreate<int> MaxTransportFds
        let struct (bytesRead, fdsRead) = LinuxIpc.recvMsgWithFds fd (countBuf.AsSpan()) (fdsOut.AsSpan())
        try
            if bytesRead <= 0 then
                raise (InvalidDataException("Unexpected EOF receiving transport file descriptors"))
            if bytesRead < 4 then
                readExact countBuf bytesRead (4 - bytesRead) false |> ignore
            let fdCount = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(countBuf, 0)
            if fdCount <= 0 || fdCount <> fdsRead then
                raise (InvalidDataException("Mismatched transport file descriptor count"))
            fdsOut.[0 .. fdsRead - 1]
        with _ ->
            for i = 0 to fdsRead - 1 do
                LinuxIpc.closeFd fdsOut.[i]
            reraise()

    new(stream: Stream, session: Guid) =
        if isNull stream then nullArg "stream"
        new Connection(Some stream, -1, session)

    new(fd: int, session: Guid) =
        if fd < 0 then invalidArg (nameof fd) "Socket fd must be non-negative"
        new Connection(None, fd, session)

    new(socket: Socket, session: Guid) =
        if isNull socket then nullArg "socket"
        new Connection(new NetworkStream(socket, true), session)

    member _.Send(message: Message) =
        sendFrameWithOptionalFds message None

    member _.SendWithFds(message: Message, fds: int[]) =
        if isNull fds || fds.Length = 0 then
            sendFrameWithOptionalFds message None
        else
            sendFrameWithOptionalFds message (Some fds)

    /// Send, as a task (completed when the message has been written).
    member this.SendAsync(message: Message, cancellationToken: CancellationToken) : Task =
        try
            cancellationToken.ThrowIfCancellationRequested()
            this.Send message
            Task.CompletedTask
        with ex -> Task.FromException ex

    /// The next message and any attached file descriptors, or None at a clean end of stream. Blocks.
    member _.ReceiveWithFds() : (Message * int[]) option =
        ensureOpen ()
        if Interlocked.CompareExchange(&receiving, 1, 0) <> 0 then
            invalidOp "Concurrent transport receives are not allowed"
        let mutable receivedFds : int[] = [||]
        try
            try
                let header = Array.zeroCreate<byte> HeaderBytes
                if not (readExact header 0 header.Length true) then
                    close ()
                    None
                else
                    let kind, requestId, length, hasFds = decodeHeader session header
                    let payload = Array.zeroCreate<byte> length
                    if length <> 0 then readExact payload 0 length false |> ignore
                    if hasFds then
                        if fdForAncillary >= 0 && OperatingSystem.IsLinux() then
                            receivedFds <- recvFds fdForAncillary
                        else
                            raise (InvalidDataException("Received FD frame on non-socket transport"))
                    let fds = receivedFds
                    receivedFds <- [||]
                    Some ({ Kind = kind; RequestId = requestId; Payload = payload }, fds)
            with ex ->
                for fd in receivedFds do
                    LinuxIpc.closeFd fd
                close ()
                raise ex
        finally
            Volatile.Write(&receiving, 0)

    /// The next message, or None at a clean end of stream. Blocks.
    member this.Receive() : Message option =
        match this.ReceiveWithFds() with
        | None -> None
        | Some (msg, fds) ->
            for fd in fds do
                LinuxIpc.closeFd fd
            Some msg

    interface IDisposable with
        member _.Dispose() = close ()

[<Sealed>]
type TransportServer internal (endpoint: string, acceptConn: Guid -> Connection, cleanup: unit -> unit) =
    let mutable disposed = 0
    member _.Endpoint = endpoint
    member _.AcceptConnection(session: Guid) = acceptConn session
    member _.Dispose() =
        if Interlocked.Exchange(&disposed, 1) = 0 then
            cleanup ()
    interface IDisposable with
        member this.Dispose() = this.Dispose()

[<MethodImpl(MethodImplOptions.NoInlining)>]
let private createPipeServer (id: string) : TransportServer =
    let pipeName = "browser-engine-" + id
    let pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly)
    let cleanup () =
        try pipe.Dispose() with _ -> ()
    let acceptConn (session: Guid) =
        pipe.WaitForConnection()
        new Connection(pipe, session)
    new TransportServer(pipeName, acceptConn, cleanup)

[<MethodImpl(MethodImplOptions.NoInlining)>]
let private connectPipeClient (endpoint: string) (session: Guid) (timeoutMs: int) : Connection =
    let pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.CurrentUserOnly)
    try
        pipe.Connect(timeoutMs)
        new Connection(pipe, session)
    with _ ->
        pipe.Dispose()
        reraise()

/// Create a per-launch transport server: raw AF_UNIX socket (0o600, unlinked after accept) on Linux,
/// NamedPipeServerStream fallback on non-Linux.
let createServer () : TransportServer =
    let id = Guid.NewGuid().ToString("N")
    if OperatingSystem.IsLinux() then
        let sockPath = sprintf "/tmp/browser-engine-%s.sock" id
        let listenFd = LinuxIpc.unixListen sockPath 1
        let mutable cleaned = 0
        let cleanup () =
            if Interlocked.Exchange(&cleaned, 1) = 0 then
                LinuxIpc.closeFd listenFd
                LinuxIpc.unlinkPath sockPath
        let acceptConn (session: Guid) =
            let clientFd = LinuxIpc.unixAccept listenFd
            cleanup ()
            new Connection(clientFd, session)
        new TransportServer(sockPath, acceptConn, cleanup)
    else
        createPipeServer id

/// Connect a child worker client to the parent's transport server endpoint.
let connectClient (endpoint: string) (session: Guid) (timeoutMs: int) : Connection =
    if OperatingSystem.IsLinux() then
        let clientFd = LinuxIpc.unixConnect endpoint
        new Connection(clientFd, session)
    else
        connectPipeClient endpoint session timeoutMs

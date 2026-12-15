#nowarn "9"
module App.EngineProcessTransport

open System
open System.Buffers.Binary
open System.IO
open System.IO.MemoryMappedFiles
open System.IO.Pipes
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Microsoft.FSharp.NativeInterop
open Js.Asm

[<Literal>]
let CanvasShmCapacity = 16 * 1024 * 1024

type SharedCanvasShm private (path: string, ownsFile: bool, mmf: MemoryMappedFile, accessor: MemoryMappedViewAccessor, basePtr: nativeint, capacity: int) =
    let mutable refCount = 1
    let mutable ptrAcquired = true
    let mutable unlinked = 0

    static let shmPath (session: Guid) =
        let dir = if Directory.Exists "/dev/shm" then "/dev/shm" else Path.GetTempPath()
        Path.Combine(dir, sprintf "browser-canvas-%s.shm" (session.ToString("N")))

    member _.BasePtr = basePtr
    member _.Capacity = capacity

    member _.UnlinkFile() =
        if ownsFile && Interlocked.Exchange(&unlinked, 1) = 0 then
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
            if ptrAcquired then
                ptrAcquired <- false
                try accessor.SafeMemoryMappedViewHandle.ReleasePointer() with _ -> ()
            try accessor.Dispose() with _ -> ()
            try mmf.Dispose() with _ -> ()
            this.UnlinkFile()

    interface IDisposable with
        member this.Dispose() = this.Release()

    static member Create(session: Guid) : SharedCanvasShm option =
        let path = shmPath session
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
            Some (new SharedCanvasShm(path, true, mmf, accessor, NativePtr.toNativeInt ptr, CanvasShmCapacity))
        with _ ->
            try if File.Exists path then File.Delete path with _ -> ()
            None

    static member Open(session: Guid) : SharedCanvasShm option =
        let path = shmPath session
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
                    Some (new SharedCanvasShm(path, false, mmf, accessor, NativePtr.toNativeInt ptr, cap))
        with _ ->
            None

[<Literal>]
let MaxPayloadBytes = 16 * 1024 * 1024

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
    BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), Magic)
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), 1)
    if not (session.TryWriteBytes(header.AsSpan(8, 16))) then
        invalidOp "Could not encode transport session"
    let kindField = int message.Kind ||| (if hasFds then KindHasFdsFlag else 0)
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24, 4), kindField)
    BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(28, 8), message.RequestId)
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(36, 4), message.Payload.Length)

let private decodeHeader (session: Guid) (header: byte[]) =
    let magic = BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(header, 0, 4))
    let version = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan<byte>(header, 4, 4))
    let receivedSession = Guid(ReadOnlySpan<byte>(header, 8, 16))
    let rawKind = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan<byte>(header, 24, 4))
    let hasFds = (rawKind &&& KindHasFdsFlag) <> 0
    let kind = rawKind &&& ~~~KindHasFdsFlag
    let requestId = BinaryPrimitives.ReadInt64LittleEndian(ReadOnlySpan<byte>(header, 28, 8))
    let length = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan<byte>(header, 36, 4))
    if magic <> Magic || version <> 1 || receivedSession <> session ||
       not (validKind kind) || requestId <= 0L || length < 0 || length > MaxPayloadBytes then
        raise (InvalidDataException("Invalid transport header"))
    enum<MessageKind> kind, requestId, length, hasFds

/// A framed duplex stream. Reads and writes are synchronous: each side reads on a thread of its
/// own, and a message is one write (header and payload together), so the reader wakes once per
/// message and no completion goes through the socket engine and a pool thread. Receive has
/// exactly one consumer; sends are serialized. Disposing the connection owns and closes the
/// underlying stream, which also ends a blocked Receive or Send.
type Connection(stream: Stream, session: Guid) =
    let sendGate = obj()
    let mutable isClosed = 0
    let mutable receiving = 0
    let socketOpt =
        match stream with
        | :? NetworkStream as ns -> Some ns.Socket
        | _ -> None

    do
        if isNull stream then nullArg "stream"

    let close () =
        if Interlocked.Exchange(&isClosed, 1) = 0 then
            stream.Dispose()

    let ensureOpen () =
        if Volatile.Read(&isClosed) <> 0 then
            raise (ObjectDisposedException("Connection"))

    let readExact (buffer: byte[]) (offset0: int) (count0: int) (allowCleanEof: bool) =
        let mutable offset = offset0
        let targetEnd = offset0 + count0
        let mutable eof = false
        while offset < targetEnd && not eof do
            let count = stream.Read(buffer, offset, targetEnd - offset)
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
                if socketOpt.IsNone then invalidOp "FD passing requires an AF_UNIX socket connection"
                true
            | _ -> false
        ensureOpen ()
        let frame = Array.zeroCreate<byte> (HeaderBytes + message.Payload.Length)
        encodeHeader session message hasFds frame
        Buffer.BlockCopy(message.Payload, 0, frame, HeaderBytes, message.Payload.Length)
        lock sendGate (fun () ->
            ensureOpen ()
            try
                stream.Write(frame, 0, frame.Length)
                if hasFds then
                    let sock = socketOpt.Value
                    let countBuf = Array.zeroCreate<byte> 4
                    let arr = fds.Value
                    BinaryPrimitives.WriteInt32LittleEndian(countBuf.AsSpan(), arr.Length)
                    let sent = LinuxIpc.sendMsgWithFds (int sock.Handle) (ReadOnlySpan<byte>(countBuf)) (ReadOnlySpan<int>(arr))
                    if sent <= 0 then
                        raise (IOException("Failed to send transport file descriptors"))
                    if sent < 4 then
                        stream.Write(countBuf, sent, 4 - sent)
            with ex ->
                close ()
                raise ex)

    let recvFds (sock: Socket) : int[] =
        let countBuf = Array.zeroCreate<byte> 4
        let fdsOut = Array.zeroCreate<int> MaxTransportFds
        let struct (bytesRead, fdsRead) = LinuxIpc.recvMsgWithFds (int sock.Handle) (countBuf.AsSpan()) (fdsOut.AsSpan())
        try
            if bytesRead <= 0 then
                raise (InvalidDataException("Unexpected EOF receiving transport file descriptors"))
            if bytesRead < 4 then
                readExact countBuf bytesRead (4 - bytesRead) false |> ignore
            let fdCount = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan<byte>(countBuf))
            if fdCount <= 0 || fdCount <> fdsRead then
                raise (InvalidDataException("Mismatched transport file descriptor count"))
            fdsOut.[0 .. fdsRead - 1]
        with _ ->
            for i = 0 to fdsRead - 1 do
                LinuxIpc.closeFd fdsOut.[i]
            reraise()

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
                        match socketOpt with
                        | Some sock when OperatingSystem.IsLinux() ->
                            receivedFds <- recvFds sock
                        | _ ->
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

/// Create a per-launch transport server: AF_UNIX socket (0o600, unlinked after accept) on Linux,
/// NamedPipeServerStream fallback on non-Linux.
let createServer () : TransportServer =
    let id = Guid.NewGuid().ToString("N")
    if OperatingSystem.IsLinux() then
        let sockPath = sprintf "/tmp/browser-engine-%s.sock" id
        let listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        let unlink () =
            try if File.Exists sockPath then File.Delete sockPath with _ -> ()
        let cleanup () =
            try listener.Dispose() with _ -> ()
            unlink ()
        try
            listener.Bind(UnixDomainSocketEndPoint(sockPath))
            File.SetUnixFileMode(sockPath, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            listener.Listen(1)
            let acceptConn (session: Guid) =
                let client = listener.Accept()
                cleanup ()
                new Connection(client, session)
            new TransportServer(sockPath, acceptConn, cleanup)
        with _ ->
            cleanup ()
            reraise()
    else
        let pipeName = "browser-engine-" + id
        let pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly)
        let cleanup () =
            try pipe.Dispose() with _ -> ()
        let acceptConn (session: Guid) =
            pipe.WaitForConnection()
            new Connection(pipe, session)
        new TransportServer(pipeName, acceptConn, cleanup)

/// Connect a child worker client to the parent's transport server endpoint.
let connectClient (endpoint: string) (session: Guid) (timeoutMs: int) : Connection =
    if OperatingSystem.IsLinux() then
        let client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        try
            client.Connect(UnixDomainSocketEndPoint(endpoint))
            new Connection(client, session)
        with _ ->
            client.Dispose()
            reraise()
    else
        let pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.CurrentUserOnly)
        try
            pipe.Connect(timeoutMs)
            new Connection(pipe, session)
        with _ ->
            pipe.Dispose()
            reraise()

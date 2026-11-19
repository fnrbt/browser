module App.EngineProcessTransport

open System
open System.Buffers.Binary
open System.IO
open System.Threading
open System.Threading.Tasks

[<Literal>]
let MaxPayloadBytes = 16 * 1024 * 1024

[<Literal>]
let private HeaderBytes = 40

[<Literal>]
let private Magic = 0x314D5642u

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

let private encodeHeader (session: Guid) (message: Message) (header: byte[]) =
    BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), Magic)
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), 1)
    if not (session.TryWriteBytes(header.AsSpan(8, 16))) then
        invalidOp "Could not encode transport session"
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24, 4), int message.Kind)
    BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(28, 8), message.RequestId)
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(36, 4), message.Payload.Length)

let private decodeHeader (session: Guid) (header: byte[]) =
    let magic = BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan<byte>(header, 0, 4))
    let version = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan<byte>(header, 4, 4))
    let receivedSession = Guid(ReadOnlySpan<byte>(header, 8, 16))
    let kind = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan<byte>(header, 24, 4))
    let requestId = BinaryPrimitives.ReadInt64LittleEndian(ReadOnlySpan<byte>(header, 28, 8))
    let length = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan<byte>(header, 36, 4))
    if magic <> Magic || version <> 1 || receivedSession <> session ||
       not (validKind kind) || requestId <= 0L || length < 0 || length > MaxPayloadBytes then
        raise (InvalidDataException("Invalid transport header"))
    enum<MessageKind> kind, requestId, length

/// A framed duplex stream. Reads and writes are synchronous: each side reads on a thread of its
/// own, and a message is one write (header and payload together), so the reader wakes once per
/// message and no completion goes through the socket engine and a pool thread. Receive has
/// exactly one consumer; sends are serialized. Disposing the connection owns and closes the
/// underlying stream, which also ends a blocked Receive or Send.
type Connection(stream: Stream, session: Guid) =
    let sendGate = obj()
    let mutable isClosed = 0
    let mutable receiving = 0

    do
        if isNull stream then nullArg "stream"

    let close () =
        if Interlocked.Exchange(&isClosed, 1) = 0 then
            stream.Dispose()

    let ensureOpen () =
        if Volatile.Read(&isClosed) <> 0 then
            raise (ObjectDisposedException("Connection"))

    let readExact (buffer: byte[]) (allowCleanEof: bool) =
        let mutable offset = 0
        let mutable eof = false
        while offset < buffer.Length && not eof do
            let count = stream.Read(buffer, offset, buffer.Length - offset)
            if count = 0 then
                if offset = 0 && allowCleanEof then
                    eof <- true
                else
                    raise (InvalidDataException("Unexpected EOF in transport frame"))
            else
                offset <- offset + count
        not eof

    member _.Send(message: Message) =
        if isNull message.Payload then nullArg "message.Payload"
        if not (validKind (int message.Kind)) then invalidArg "message" "Unknown message kind"
        if message.RequestId <= 0L then invalidArg "message" "Request ID must be positive"
        if message.Payload.Length > MaxPayloadBytes then invalidArg "message" "Payload exceeds transport limit"
        ensureOpen ()
        let frame = Array.zeroCreate<byte> (HeaderBytes + message.Payload.Length)
        encodeHeader session message frame
        Buffer.BlockCopy(message.Payload, 0, frame, HeaderBytes, message.Payload.Length)
        lock sendGate (fun () ->
            ensureOpen ()
            try
                stream.Write(frame, 0, frame.Length)
            with ex ->
                close ()
                raise ex)

    /// Send, as a task (completed when the message has been written).
    member this.SendAsync(message: Message, cancellationToken: CancellationToken) : Task =
        try
            cancellationToken.ThrowIfCancellationRequested()
            this.Send message
            Task.CompletedTask
        with ex -> Task.FromException ex

    /// The next message, or None at a clean end of stream. Blocks.
    member _.Receive() : Message option =
        ensureOpen ()
        if Interlocked.CompareExchange(&receiving, 1, 0) <> 0 then
            invalidOp "Concurrent transport receives are not allowed"
        try
            try
                let header = Array.zeroCreate<byte> HeaderBytes
                if not (readExact header true) then
                    close ()
                    None
                else
                    let kind, requestId, length = decodeHeader session header
                    let payload = Array.zeroCreate<byte> length
                    if length <> 0 then readExact payload false |> ignore
                    Some { Kind = kind; RequestId = requestId; Payload = payload }
            with ex ->
                close ()
                raise ex
        finally
            Volatile.Write(&receiving, 0)

    interface IDisposable with
        member _.Dispose() = close ()

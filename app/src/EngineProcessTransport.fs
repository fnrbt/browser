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

let private encodeHeader (session: Guid) (message: Message) =
    let header = Array.zeroCreate<byte> HeaderBytes
    BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), Magic)
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), 1)
    if not (session.TryWriteBytes(header.AsSpan(8, 16))) then
        invalidOp "Could not encode transport session"
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24, 4), int message.Kind)
    BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(28, 8), message.RequestId)
    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(36, 4), message.Payload.Length)
    header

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

/// A framed duplex stream. ReceiveAsync has exactly one consumer; sends are serialized.
/// Disposing the connection owns and closes the underlying stream.
type Connection(stream: Stream, session: Guid) =
    let sendGate = new SemaphoreSlim(1, 1)
    let closed = new CancellationTokenSource()
    let mutable isClosed = 0
    let mutable receiving = 0

    do
        if isNull stream then nullArg "stream"

    // Neither the semaphore nor the cancellation source is disposed: operations that
    // already obtained a reference may still be unwinding when Close returns.
    let close () =
        if Interlocked.Exchange(&isClosed, 1) = 0 then
            try
                closed.Cancel()
            finally
                stream.Dispose()

    let ensureOpen () =
        if Volatile.Read(&isClosed) <> 0 then
            raise (ObjectDisposedException("Connection"))

    let readExact (buffer: byte[]) (allowCleanEof: bool) (token: CancellationToken) =
        task {
            let mutable offset = 0
            let mutable eof = false
            while offset < buffer.Length && not eof do
                let! count = stream.ReadAsync(buffer, offset, buffer.Length - offset, token)
                if count = 0 then
                    if offset = 0 && allowCleanEof then
                        eof <- true
                    else
                        raise (InvalidDataException("Unexpected EOF in transport frame"))
                else
                    offset <- offset + count
            return not eof
        }

    member _.SendAsync(message: Message, cancellationToken: CancellationToken) : Task =
        if isNull message.Payload then nullArg "message.Payload"
        if not (validKind (int message.Kind)) then invalidArg "message" "Unknown message kind"
        if message.RequestId <= 0L then invalidArg "message" "Request ID must be positive"
        if message.Payload.Length > MaxPayloadBytes then invalidArg "message" "Payload exceeds transport limit"
        task {
            ensureOpen ()
            use linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed.Token)
            // Cancellation while waiting for the gate has not touched the stream.
            do! sendGate.WaitAsync(linked.Token)
            try
                ensureOpen ()
                try
                    linked.Token.ThrowIfCancellationRequested()
                    let header = encodeHeader session message
                    do! stream.WriteAsync(header, 0, header.Length, linked.Token)
                    if message.Payload.Length <> 0 then
                        do! stream.WriteAsync(message.Payload, 0, message.Payload.Length, linked.Token)
                with ex ->
                    close ()
                    raise ex
            finally
                sendGate.Release() |> ignore
        } :> Task

    member _.ReceiveAsync(cancellationToken: CancellationToken) : Task<Message option> =
        task {
            ensureOpen ()
            if Interlocked.CompareExchange(&receiving, 1, 0) <> 0 then
                invalidOp "Concurrent transport receives are not allowed"
            try
                ensureOpen ()
                use linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed.Token)
                try
                    linked.Token.ThrowIfCancellationRequested()
                    let header = Array.zeroCreate<byte> HeaderBytes
                    let! present = readExact header true linked.Token
                    if not present then
                        close ()
                        return None
                    else
                        let kind, requestId, length = decodeHeader session header
                        let payload = Array.zeroCreate<byte> length
                        if length <> 0 then
                            let! _ = readExact payload false linked.Token
                            ()
                        return Some { Kind = kind; RequestId = requestId; Payload = payload }
                with ex ->
                    close ()
                    return raise ex
            finally
                Volatile.Write(&receiving, 0)
        }

    interface IDisposable with
        member _.Dispose() = close ()

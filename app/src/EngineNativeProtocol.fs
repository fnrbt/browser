/// Bounded native-service messages. No shared-memory identifiers travel over this wire.
module App.EngineNativeProtocol

open System
open System.Buffers
open System.Collections.Generic
open System.Threading.Tasks

module Wire = Browser.VmWire

[<Literal>]
let MaxPayload = 128 * 1024 * 1024

[<Literal>]
let Version = 1

type FetchResponse = { Status: int; Segments: ArraySegment<byte> list; ContentType: string option; Error: string }
type Completion = { Id: int; Response: FetchResponse }
type NativeEvent =
    | Socket of int * App.DocumentSocketServices.Event
    | Rtc of int * Platform.WebRtcManager.RtcEventKind

type PollResult = { Fetches: Completion list; Events: NativeEvent list }

/// The child owns the event loop and buffers; only these operations leave the document.
type Services = {
    Query: byte[] -> byte[] * ArraySegment<byte> list option
    ReadResource: string -> byte[]
    Fetch: int -> string -> Browser.HttpFetch.HttpRequest -> Task<FetchResponse>
    SocketConnect: int -> string -> string list -> bool
    SocketSend: int -> int -> byte[] -> bool
    SocketClose: int -> int -> bool
    SocketReset: unit -> unit
    ResetWorld: unit -> unit
    RtcCreatePeer: string list -> int
    RtcCreateOffer: int -> string
    RtcCreateAnswer: int -> string
    RtcSetLocal: int -> string -> string -> unit
    RtcSetRemote: int -> string -> string -> unit
    RtcAddIce: int -> string -> string -> unit
    RtcClose: int -> unit
    RtcEnableMedia: int -> unit
    RtcCreateDataChannel: int -> string -> int
    RtcSendDataChannel: int -> int -> string -> unit
    RtcRpc: int -> string -> string -> string
    MediaCreate: unit -> int
    MediaAppend: int -> ArraySegment<byte> list -> int
    MediaEnd: int -> bool
    Poll: unit -> unit
    TakeSocketEvent: unit -> (int * App.DocumentSocketServices.Event) option
    TakeRtcEvent: unit -> (int * Platform.WebRtcManager.RtcEventKind) option
}

/// Pooled growable byte sink avoiding `MemoryStream` allocation and repeated doubling copies.
[<Sealed>]
type private PooledSink(initialCapacity: int) =
    let pool = ArrayPool<byte>.Shared
    let mutable buffer =
        let cap = if initialCapacity > 0 then min initialCapacity MaxPayload else 4096
        pool.Rent(cap)
    let mutable length = 0

    let ensure (extra: int) =
        let needed = int64 length + int64 extra
        if needed > int64 MaxPayload then failwith "Native payload exceeds 128 MiB"
        let needed = int needed
        if needed > buffer.Length then
            let doubled =
                let d = int64 buffer.Length * 2L
                if d > int64 MaxPayload then MaxPayload else int d
            let nextCap = max needed doubled
            let next = pool.Rent(nextCap)
            if length > 0 then Buffer.BlockCopy(buffer, 0, next, 0, length)
            pool.Return(buffer)
            buffer <- next

    member _.Write(src: byte[], count: int) =
        if count > 0 then
            ensure count
            Buffer.BlockCopy(src, 0, buffer, length, count)
            length <- length + count

    member _.ToArrayAndReturn() : byte[] =
        let out =
            if length = 0 then Array.empty<byte>
            else
                let arr = GC.AllocateUninitializedArray<byte>(length)
                Buffer.BlockCopy(buffer, 0, arr, 0, length)
                arr
        let rented = buffer
        buffer <- Array.empty<byte>
        length <- 0
        if rented.Length > 0 then pool.Return(rented)
        out

    interface IDisposable with
        member _.Dispose() =
            let rented = buffer
            buffer <- Array.empty<byte>
            length <- 0
            if rented.Length > 0 then pool.Return(rented)

/// Zero-copy borrowed-slice reader over an existing IPC buffer.
[<Sealed>]
type SliceReader(bytes: byte[], start: int, length: int) =
    let endOffset =
        if isNull bytes then invalidArg "bytes" "Native message buffer cannot be null"
        if start < 0 || length < 0 || start > bytes.Length - length then invalidArg "length" "Native message slice out of range"
        if length > MaxPayload then invalidArg "bytes" "Native payload exceeds 128 MiB"
        start + length
    let mutable offset = start
    let wireReader : Wire.Reader = {
        Byte = fun () ->
            if offset >= endOffset then failwith "Truncated native message"
            let value = int bytes.[offset]
            offset <- offset + 1
            value
        Remaining = fun () -> endOffset - offset
        ReadBytes = fun count ->
            if count < 0 || count > endOffset - offset then failwith "Truncated native message"
            if count = 0 then Array.empty<byte>
            else
                let slice = GC.AllocateUninitializedArray<byte>(count)
                Buffer.BlockCopy(bytes, offset, slice, 0, count)
                offset <- offset + count
                slice
        ReadString = fun count ->
            if count < 0 || count * 2 > endOffset - offset then failwith "Truncated native message"
            let s = Wire.readUtf16FromBytes bytes offset count
            offset <- offset + count * 2
            s
    }

    member _.Reader : Wire.Reader = wireReader
    member _.Offset : int = offset
    member _.Remaining : int = endOffset - offset

    /// Returns a borrowed `ArraySegment<byte>` directly over the backing buffer (zero copy).
    member _.ReadByteSlice() : ArraySegment<byte> =
        let len = Wire.readInt wireReader
        if len < 0 || len > endOffset - offset || len > MaxPayload - 4 then failwith "Invalid native byte field"
        let seg = ArraySegment<byte>(bytes, offset, len)
        offset <- offset + len
        seg

    /// Copies a byte field into a newly allocated exact-sized array.
    member _.ReadBytes() : byte[] =
        let len = Wire.readInt wireReader
        if len < 0 || len > endOffset - offset || len > MaxPayload - 4 then failwith "Invalid native byte field"
        wireReader.ReadBytes len

    /// Returns borrowed `ArraySegment<byte>` slices directly over the backing buffer (zero copy).
    member _.ReadSegmentSlices() : ArraySegment<byte> list =
        let count = Wire.readInt wireReader
        if count < 0 || count > 4096 || count > (endOffset - offset) / 4 then failwith "Invalid native segment count"
        [ for _ in 1 .. count do
            let len = Wire.readInt wireReader
            if len < 0 || len > endOffset - offset then failwith "Invalid native segment length"
            let seg = ArraySegment<byte>(bytes, offset, len)
            offset <- offset + len
            yield seg ]

    /// Copies each segment into its own newly allocated exact-sized array.
    member _.ReadSegments() : ArraySegment<byte> list =
        let count = Wire.readInt wireReader
        if count < 0 || count > 4096 || count > (endOffset - offset) / 4 then failwith "Invalid native segment count"
        [ for _ in 1 .. count do
            let len = Wire.readInt wireReader
            if len < 0 || len > endOffset - offset then failwith "Invalid native segment length"
            yield ArraySegment<byte>(wireReader.ReadBytes len) ]

    member _.Finish() =
        if offset <> endOffset then failwith "Trailing native message bytes"

let readerSlice (bytes: byte[]) (offset: int) (length: int) : SliceReader =
    SliceReader(bytes, offset, length)

let readerSliceFrom (bytes: byte[]) : SliceReader =
    if isNull bytes then invalidArg "bytes" "Native message buffer cannot be null"
    SliceReader(bytes, 0, bytes.Length)

let readByteSlice (r: SliceReader) : ArraySegment<byte> = r.ReadByteSlice()

let readSegmentSlices (r: SliceReader) : ArraySegment<byte> list = r.ReadSegmentSlices()

let finishSlice (r: SliceReader) : unit = r.Finish()

let reader (bytes: byte[]) =
    (readerSliceFrom bytes).Reader

let finish (r: Wire.Reader) =
    if r.Remaining() <> 0 then failwith "Trailing native message bytes"

/// Creates a writer backed by a pooled, pre-sized slab (zero `MemoryStream` overhead).
let writerWithCapacity (initialCapacity: int) =
    let sink = new PooledSink(initialCapacity)
    let w = Wire.createWriter 4096 MaxPayload (fun buffer count -> sink.Write(buffer, count))
    w, (fun () ->
        try
            Wire.flushWriter w
            sink.ToArrayAndReturn()
        finally
            (sink :> IDisposable).Dispose())

/// Creates a streaming writer forwarding chunks directly to `sink` (e.g. SHM ring / vectored IO).
let writerTo (sink: byte[] -> int -> unit) =
    Wire.createWriter 4096 MaxPayload sink

let writer () =
    writerWithCapacity 4096

/// Exact wire byte count for `writeSegments` (for pre-sizing buffers without reallocations).
let segmentsWireSize (segments: ArraySegment<byte> list) : int64 =
    let mutable total = 0L
    for segment in segments do
        total <- total + int64 segment.Count
    if segments.Length > 4096 then 8L + total
    else 4L + int64 segments.Length * 4L + total

let writeBytes (w: Wire.Writer) (bytes: byte[]) =
    if isNull bytes || bytes.Length > MaxPayload - 4 then failwith "Native byte field exceeds 128 MiB"
    Wire.writeInt w bytes.Length
    Wire.writeBytesDirect w bytes

let readBytes (r: Wire.Reader) =
    let length = Wire.readInt r
    if length < 0 || length > r.Remaining() || length > MaxPayload - 4 then failwith "Invalid native byte field"
    r.ReadBytes length

let writeSegments (w: Wire.Writer) (segments: ArraySegment<byte> list) =
    let totalCount =
        let mutable total = 0L
        for segment in segments do
            if isNull segment.Array && segment.Count <> 0 then failwith "Invalid native segment"
            total <- total + int64 segment.Count
        total
    if totalCount > int64 (MaxPayload - 8) then failwith "Native body exceeds 128 MiB"
    if segments.Length > 4096 then
        Wire.writeInt w 1
        Wire.writeInt w (int totalCount)
        for segment in segments do
            if segment.Count > 0 then Wire.writeBytes w segment.Array segment.Offset segment.Count
    else
        Wire.writeInt w segments.Length
        for segment in segments do
            Wire.writeInt w segment.Count
            if segment.Count > 0 then Wire.writeBytes w segment.Array segment.Offset segment.Count

let readSegments (r: Wire.Reader) =
    let count = Wire.readInt r
    if count < 0 || count > 4096 || count > r.Remaining() / 4 then failwith "Invalid native segment count"
    [ for _ in 1 .. count do
        let length = Wire.readInt r
        if length < 0 || length > r.Remaining() then failwith "Invalid native segment length"
        yield ArraySegment<byte>(r.ReadBytes length) ]

let writeOption (w: Wire.Writer) (value: string option) =
    Wire.writeBool w value.IsSome
    value |> Option.iter (Wire.writeString w)

let readOption (r: Wire.Reader) = if Wire.readBool r then Some(Wire.readString r) else None

let private stringWireSize (s: string) =
    if isNull s then 4L else 4L + int64 s.Length * 2L

let fetchResponseWireSize (response: FetchResponse) : int64 =
    4L
    + segmentsWireSize response.Segments
    + (match response.ContentType with Some ct -> 1L + stringWireSize ct | None -> 1L)
    + stringWireSize response.Error

let writeFetchResponse w (response: FetchResponse) =
    Wire.writeInt w response.Status
    writeSegments w response.Segments
    writeOption w response.ContentType
    Wire.writeString w response.Error

let readFetchResponseSlice (r: SliceReader) =
    let status = Wire.readInt r.Reader
    let segments = r.ReadSegmentSlices()
    let contentType = readOption r.Reader
    let error = Wire.readString r.Reader
    { Status = status; Segments = segments; ContentType = contentType; Error = error }

let readFetchResponse r =
    let status = Wire.readInt r
    let segments = readSegments r
    let contentType = readOption r
    let error = Wire.readString r
    { Status = status; Segments = segments; ContentType = contentType; Error = error }

let rtcEventWireSize (kind: Platform.WebRtcManager.RtcEventKind) : int64 =
    match kind with
    | Platform.WebRtcManager.RtcIceCandidate(candidate, mid, _) -> 1L + stringWireSize candidate + stringWireSize mid + 4L
    | Platform.WebRtcManager.RtcConnectionStateChange state -> 1L + stringWireSize state
    | Platform.WebRtcManager.RtcIceConnectionStateChange state -> 1L + stringWireSize state
    | Platform.WebRtcManager.RtcDataChannelOpen(_, label) -> 1L + 4L + stringWireSize label
    | Platform.WebRtcManager.RtcDataChannelMessage(_, data, _) -> 1L + 4L + stringWireSize data + 1L
    | Platform.WebRtcManager.RtcDataChannelClose _ -> 1L + 4L
    | Platform.WebRtcManager.RtcError message -> 1L + stringWireSize message
    | Platform.WebRtcManager.RtcTrack(kind, track, stream) -> 1L + stringWireSize kind + stringWireSize track + stringWireSize stream
    | Platform.WebRtcManager.RtcJsonEvent json -> 1L + stringWireSize json

let writeRtcEvent w (kind: Platform.WebRtcManager.RtcEventKind) =
    let text = Wire.writeString w
    match kind with
    | Platform.WebRtcManager.RtcIceCandidate(candidate, mid, index) -> w.Byte 1; text candidate; text mid; Wire.writeInt w index
    | Platform.WebRtcManager.RtcConnectionStateChange state -> w.Byte 2; text state
    | Platform.WebRtcManager.RtcIceConnectionStateChange state -> w.Byte 3; text state
    | Platform.WebRtcManager.RtcDataChannelOpen(id, label) -> w.Byte 4; Wire.writeInt w id; text label
    | Platform.WebRtcManager.RtcDataChannelMessage(id, data, binary) -> w.Byte 5; Wire.writeInt w id; text data; Wire.writeBool w binary
    | Platform.WebRtcManager.RtcDataChannelClose id -> w.Byte 6; Wire.writeInt w id
    | Platform.WebRtcManager.RtcError message -> w.Byte 7; text message
    | Platform.WebRtcManager.RtcTrack(kind, track, stream) -> w.Byte 8; text kind; text track; text stream
    | Platform.WebRtcManager.RtcJsonEvent json -> w.Byte 9; text json

let readRtcEvent (r: Wire.Reader) =
    let text () = Wire.readString r
    match r.Byte() with
    | 1 -> Platform.WebRtcManager.RtcIceCandidate(text(), text(), Wire.readInt r)
    | 2 -> Platform.WebRtcManager.RtcConnectionStateChange(text())
    | 3 -> Platform.WebRtcManager.RtcIceConnectionStateChange(text())
    | 4 -> Platform.WebRtcManager.RtcDataChannelOpen(Wire.readInt r, text())
    | 5 -> Platform.WebRtcManager.RtcDataChannelMessage(Wire.readInt r, text(), Wire.readBool r)
    | 6 -> Platform.WebRtcManager.RtcDataChannelClose(Wire.readInt r)
    | 7 -> Platform.WebRtcManager.RtcError(text())
    | 8 -> Platform.WebRtcManager.RtcTrack(text(), text(), text())
    | 9 -> Platform.WebRtcManager.RtcJsonEvent(text())
    | _ -> failwith "Invalid RTC event tag"

let socketEventWireSize (kind: App.DocumentSocketServices.Event) : int64 =
    match kind with
    | App.DocumentSocketServices.Open text -> 1L + stringWireSize text
    | App.DocumentSocketServices.Message(_, bytes) -> 1L + 4L + 4L + (if isNull bytes then 0L else int64 bytes.Length)
    | App.DocumentSocketServices.Close(_, reason) -> 1L + 4L + stringWireSize reason
    | App.DocumentSocketServices.Error message -> 1L + stringWireSize message

let writeSocketEvent (w: Wire.Writer) (kind: App.DocumentSocketServices.Event) =
    match kind with
    | App.DocumentSocketServices.Open text -> w.Byte 1; Wire.writeString w text
    | App.DocumentSocketServices.Message(opcode, bytes) -> w.Byte 2; Wire.writeInt w opcode; writeBytes w bytes
    | App.DocumentSocketServices.Close(code, reason) -> w.Byte 3; Wire.writeInt w code; Wire.writeString w reason
    | App.DocumentSocketServices.Error message -> w.Byte 4; Wire.writeString w message

let readSocketEvent (r: Wire.Reader) =
    match r.Byte() with
    | 1 -> App.DocumentSocketServices.Open(Wire.readString r)
    | 2 -> App.DocumentSocketServices.Message(Wire.readInt r, readBytes r)
    | 3 -> App.DocumentSocketServices.Close(Wire.readInt r, Wire.readString r)
    | 4 -> App.DocumentSocketServices.Error(Wire.readString r)
    | _ -> failwith "Invalid socket event tag"

let pollWireSize (result: PollResult) : int64 =
    let mutable size = 4L
    for completion in result.Fetches do
        size <- size + 5L + fetchResponseWireSize completion.Response
    for event in result.Events do
        match event with
        | Socket(_, kind) -> size <- size + 5L + socketEventWireSize kind
        | Rtc(_, kind) -> size <- size + 5L + rtcEventWireSize kind
    size

let writePoll w (result: PollResult) =
    let count = result.Fetches.Length + result.Events.Length
    if count > 64 then failwith "Native poll batch exceeds 64 events"
    Wire.writeInt w count
    for completion in result.Fetches do
        w.Byte 1
        Wire.writeInt w completion.Id
        writeFetchResponse w completion.Response
    for event in result.Events do
        match event with
        | Socket(id, kind) -> w.Byte 2; Wire.writeInt w id; writeSocketEvent w kind
        | Rtc(id, kind) -> w.Byte 3; Wire.writeInt w id; writeRtcEvent w kind

let readPollSlice (r: SliceReader) =
    let count = Wire.readInt r.Reader
    if count < 0 || count > 64 then failwith "Invalid native poll event count"
    let fetches = ResizeArray<Completion>()
    let events = ResizeArray<NativeEvent>()
    for _ in 1 .. count do
        match r.Reader.Byte() with
        | 1 -> fetches.Add({ Id = Wire.readInt r.Reader; Response = readFetchResponseSlice r })
        | 2 -> events.Add(Socket(Wire.readInt r.Reader, readSocketEvent r.Reader))
        | 3 -> events.Add(Rtc(Wire.readInt r.Reader, readRtcEvent r.Reader))
        | _ -> failwith "Invalid native poll event tag"
    { Fetches = List.ofSeq fetches; Events = List.ofSeq events }

let readPoll r =
    let count = Wire.readInt r
    if count < 0 || count > 64 then failwith "Invalid native poll event count"
    let fetches = ResizeArray<Completion>()
    let events = ResizeArray<NativeEvent>()
    for _ in 1 .. count do
        match r.Byte() with
        | 1 -> fetches.Add({ Id = Wire.readInt r; Response = readFetchResponse r })
        | 2 -> events.Add(Socket(Wire.readInt r, readSocketEvent r))
        | 3 -> events.Add(Rtc(Wire.readInt r, readRtcEvent r))
        | _ -> failwith "Invalid native poll event tag"
    { Fetches = List.ofSeq fetches; Events = List.ofSeq events }

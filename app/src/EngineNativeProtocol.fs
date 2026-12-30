/// Bounded native-service messages. No shared-memory identifiers travel over this wire.
module App.EngineNativeProtocol

open System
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

let reader (bytes: byte[]) =
    if isNull bytes || bytes.Length > MaxPayload then invalidArg "bytes" "Native payload exceeds 128 MiB"
    let mutable offset = 0
    let r : Wire.Reader = {
        Byte = fun () ->
            if offset >= bytes.Length then failwith "Truncated native message"
            let value = int bytes.[offset]
            offset <- offset + 1
            value
        Remaining = fun () -> bytes.Length - offset
        ReadBytes = fun count ->
            if count < 0 || count > bytes.Length - offset then failwith "Truncated native message"
            let slice = Array.zeroCreate<byte> count
            if count > 0 then
                Array.Copy(bytes, offset, slice, 0, count)
                offset <- offset + count
            slice
        ReadString = fun count ->
            if count < 0 || count * 2 > bytes.Length - offset then failwith "Truncated native message"
            let s = Wire.readUtf16FromBytes bytes offset count
            offset <- offset + count * 2
            s
    }
    r

let finish (r: Wire.Reader) =
    if r.Remaining() <> 0 then failwith "Trailing native message bytes"

let writer () =
    let bytes = new System.IO.MemoryStream()
    let w = Wire.createWriter 4096 MaxPayload
                (fun buffer count -> bytes.Write(buffer, 0, count))
    w, (fun () -> Wire.flushWriter w; bytes.ToArray())

let writeBytes (w: Wire.Writer) (bytes: byte[]) =
    if isNull bytes || bytes.Length > MaxPayload - 4 then failwith "Native byte field exceeds 128 MiB"
    Wire.writeInt w bytes.Length
    Wire.writeBytes w bytes 0 bytes.Length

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

let writeFetchResponse w (response: FetchResponse) =
    Wire.writeInt w response.Status
    writeSegments w response.Segments
    writeOption w response.ContentType
    Wire.writeString w response.Error

let readFetchResponse r =
    let status = Wire.readInt r
    let segments = readSegments r
    let contentType = readOption r
    let error = Wire.readString r
    { Status = status; Segments = segments; ContentType = contentType; Error = error }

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

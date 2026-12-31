module App.EngineDocumentProtocol

open System
open System.IO
module W = Browser.VmWire

// Layer 1 (Parent <-> Document Worker) opcodes.
// 1..13 are defined in EngineDocumentWorker.fs; 14 = B5 OpenEncoded, 15 = B8b Reset (reserved).
[<Literal>]
let OpOpenEncoded = 14uy
[<Literal>]
let OpReset = 15uy

// A reader made here carries its byte cursor for bulk byte-array fields.
type private Cursor(bytes: byte[], startOffset: int, endOffset: int) =
    member val Position = startOffset with get, set
    member _.Bytes = bytes
    member _.End = endOffset
let private readCursors = System.Runtime.CompilerServices.ConditionalWeakTable<W.Reader, Cursor>()
let encode (f: W.Writer -> unit) =
    use bytes = new MemoryStream()
    let w = W.createWriter 4096 App.EngineProcessTransport.MaxPayloadBytes
                (fun buffer count -> bytes.Write(buffer, 0, count))
    f w
    W.flushWriter w
    bytes.ToArray()

let decodeSlice (bytes: byte[]) (offset: int) (count: int) (f: W.Reader -> 'T) =
    if offset < 0 || count < 0 || offset > bytes.Length - count then
        raise (InvalidDataException("Invalid document payload slice"))
    let endOffset = offset + count
    let cursor = Cursor(bytes, offset, endOffset)
    let r: W.Reader = { Byte = fun () ->
                            let position = cursor.Position
                            if position >= cursor.End then raise (InvalidDataException("Truncated document payload"))
                            cursor.Position <- position + 1
                            int bytes[position]
                        Remaining = fun () -> cursor.End - cursor.Position
                        ReadBytes = fun n ->
                            if n < 0 || n > cursor.End - cursor.Position then
                                raise (InvalidDataException("Truncated document payload"))
                            let slice = Array.zeroCreate<byte> n
                            if n > 0 then
                                Array.Copy(bytes, cursor.Position, slice, 0, n)
                                cursor.Position <- cursor.Position + n
                            slice
                        ReadString = fun n ->
                            if n < 0 || n * 2 > cursor.End - cursor.Position then
                                raise (InvalidDataException("Truncated document payload"))
                            let s = W.readUtf16FromBytes bytes cursor.Position n
                            cursor.Position <- cursor.Position + n * 2
                            s }
    readCursors.Add(r, cursor)
    let result = f r
    if cursor.Position <> endOffset then raise (InvalidDataException("Trailing document payload"))
    result

let decode (bytes: byte[]) (f: W.Reader -> 'T) =
    decodeSlice bytes 0 bytes.Length f

let writeInt64 (w: W.Writer) (value: int64) =
    for i in 0 .. 7 do w.Byte (int ((value >>> (8 * i)) &&& 255L))
let readInt64 (r: W.Reader) =
    let mutable value = 0L
    for i in 0 .. 7 do value <- value ||| (int64 (r.Byte()) <<< (8 * i))
    value
let writeBytes (w: W.Writer) (bytes: byte[]) =
    W.writeInt w bytes.Length
    W.writeBytes w bytes 0 bytes.Length
let writeBytesDirect (w: W.Writer) (bytes: byte[]) =
    W.writeInt w bytes.Length
    W.writeBytesDirect w bytes
/// Read an explicit `count`-byte slice as a zero-copy ArraySegment<byte> over the decode buffer.
let readByteSliceLen (r: W.Reader) (count: int) : ArraySegment<byte> =
    if count < 0 || count > r.Remaining() then raise (InvalidDataException("Invalid document byte length"))
    match readCursors.TryGetValue r with
    | true, cursor ->
        let result = ArraySegment<byte>(cursor.Bytes, cursor.Position, count)
        cursor.Position <- cursor.Position + count
        result
    | _ ->
        ArraySegment<byte>(Array.init count (fun _ -> byte (r.Byte())), 0, count)
/// Read a length-prefixed byte slice as a zero-copy ArraySegment<byte> over the decode buffer.
let readByteSlice (r: W.Reader) : ArraySegment<byte> =
    let count = W.readInt r
    readByteSliceLen r count
let readBytes (r: W.Reader) =
    let seg = readByteSlice r
    if seg.Count = 0 then [||]
    elif seg.Offset = 0 && seg.Count = seg.Array.Length then seg.Array
    else seg.ToArray()

let writeCommand (w: W.Writer) command =
    match command with
    | App.BrowserDomBridge.VmNavigate (kind, url) -> w.Byte 1; W.writeInt w kind; W.writeString w url
    | App.BrowserDomBridge.VmHistory (kind, delta, url) -> w.Byte 2; W.writeInt w kind; W.writeInt w delta; W.writeString w url
    | App.BrowserDomBridge.VmScroll (relative, x, y) -> w.Byte 3; W.writeBool w relative; W.writeFloat w x; W.writeFloat w y
    | App.BrowserDomBridge.VmSubmit (url, contentType, body) -> w.Byte 4; W.writeString w url; W.writeString w contentType; W.writeString w body
let readCommand (r: W.Reader) =
    match r.Byte() with
    | 1 -> App.BrowserDomBridge.VmNavigate (W.readInt r, W.readString r)
    | 2 -> App.BrowserDomBridge.VmHistory (W.readInt r, W.readInt r, W.readString r)
    | 3 -> App.BrowserDomBridge.VmScroll (W.readBool r, W.readFloat r, W.readFloat r)
    | 4 -> App.BrowserDomBridge.VmSubmit (W.readString r, W.readString r, W.readString r)
    | _ -> raise (InvalidDataException("Invalid window command"))

type Stats = { ManagedAllocatedBytes: int64; MinorCollections: int64; FullCollections: int64 }
/// Worker-side timing of one request (App.EngineAttribution): Stopwatch timestamps (comparable
/// with the parent's) and the request's attribution buckets. Written after the snapshot proper,
/// so the encode time of the snapshot itself is inside `Encoded`.
type Timing =
    { Received: int64
      Started: int64
      Encoded: int64
      Buckets: App.EngineAttribution.Bucket list }
let noTiming = { Received = 0L; Started = 0L; Encoded = 0L; Buckets = [] }
type Snapshot =
    { Result: byte[]
      Commands: App.BrowserDomBridge.VmWindowCommand list
      Refresh: (float * string) option
      NextWakeDelayMs: int
      HasPendingWork: bool
      Console: string list
      Network: App.BrowserDomBridge.NetworkRecord list
      Stats: Stats
      Timing: Timing }

let writeStrings w values =
    W.writeInt w (List.length values)
    for value in values do W.writeString w value
let readStrings (r: W.Reader) =
    let count = W.readInt r
    if count < 0 || count > 128 then raise (InvalidDataException("Invalid diagnostic count"))
    [ for _ in 1 .. count -> W.readString r ]
let writeNetwork w (values: App.BrowserDomBridge.NetworkRecord list) =
    W.writeInt w values.Length
    for value in values do
        W.writeInt w value.Id
        W.writeString w value.Url
        W.writeString w value.Method
        W.writeFloat w value.StartTime
        W.writeInt w value.Status
        W.writeInt w value.BodySize
        W.writeBool w value.EndTime.IsSome
        value.EndTime |> Option.iter (W.writeFloat w)
let readNetwork (r: W.Reader) : App.BrowserDomBridge.NetworkRecord list =
    let count = W.readInt r
    if count < 0 || count > 128 then raise (InvalidDataException("Invalid network diagnostic count"))
    [ for _ in 1 .. count do
        let id = W.readInt r
        let url = W.readString r
        let method = W.readString r
        let started = W.readFloat r
        let status = W.readInt r
        let size = W.readInt r
        let finished = if W.readBool r then Some (W.readFloat r) else None
        yield { Id = id; Url = url; Method = method; StartTime = started
                Status = status; BodySize = size; EndTime = finished } ]
type SnapshotSlice =
    { Result: ArraySegment<byte>
      Commands: App.BrowserDomBridge.VmWindowCommand list
      Refresh: (float * string) option
      NextWakeDelayMs: int
      HasPendingWork: bool
      Console: string list
      Network: App.BrowserDomBridge.NetworkRecord list
      Stats: Stats
      Timing: Timing }

let writeSnapshotMetadata (w: W.Writer) (commands: App.BrowserDomBridge.VmWindowCommand list)
                          (refresh: (float * string) option) (nextWakeDelayMs: int) (hasPendingWork: bool)
                          (console: string list) (network: App.BrowserDomBridge.NetworkRecord list)
                          (stats: Stats) =
    W.writeInt w commands.Length
    for command in commands do writeCommand w command
    match refresh with
    | Some (delay, url) -> W.writeBool w true; W.writeFloat w delay; W.writeString w url
    | None -> W.writeBool w false
    W.writeInt w nextWakeDelayMs
    W.writeBool w hasPendingWork
    writeStrings w console
    writeNetwork w network
    writeInt64 w stats.ManagedAllocatedBytes
    writeInt64 w stats.MinorCollections
    writeInt64 w stats.FullCollections

let writeSnapshot w (s: Snapshot) =
    writeBytesDirect w s.Result
    writeSnapshotMetadata w s.Commands s.Refresh s.NextWakeDelayMs s.HasPendingWork s.Console s.Network s.Stats
/// Appended after writeSnapshot's bytes; readSnapshot reads it last.
let writeTiming w (t: Timing) =
    writeInt64 w t.Received
    writeInt64 w t.Started
    writeInt64 w t.Encoded
    W.writeInt w t.Buckets.Length
    for b in t.Buckets do
        W.writeString w b.Name
        W.writeFloat w b.Ms
        writeInt64 w b.Count
        writeInt64 w b.Bytes
let readTiming (r: W.Reader) : Timing =
    let received = readInt64 r
    let started = readInt64 r
    let encoded = readInt64 r
    let count = W.readInt r
    if count < 0 || count > 1024 then raise (InvalidDataException("Invalid timing bucket count"))
    let buckets =
        [ for _ in 1 .. count ->
            let name = W.readString r
            let elapsed = W.readFloat r
            let n = readInt64 r
            let bytes = readInt64 r
            ({ Name = name; Ms = elapsed; Count = n; Bytes = bytes }: App.EngineAttribution.Bucket) ]
    { Received = received; Started = started; Encoded = encoded; Buckets = buckets }
let readSnapshotSlice (r: W.Reader) : SnapshotSlice =
    let result = readByteSlice r
    let count = W.readInt r
    if count < 0 || count > 4096 then raise (InvalidDataException("Invalid window command count"))
    let commands = [ for _ in 1 .. count -> readCommand r ]
    let refresh = if W.readBool r then Some (W.readFloat r, W.readString r) else None
    let delay = W.readInt r
    let pending = W.readBool r
    let console = readStrings r
    let network = readNetwork r
    let stats = { ManagedAllocatedBytes = readInt64 r; MinorCollections = readInt64 r; FullCollections = readInt64 r }
    let timing = readTiming r
    if delay < -1 || stats.ManagedAllocatedBytes < 0L || stats.MinorCollections < 0L || stats.FullCollections < 0L then
        raise (InvalidDataException("Invalid document timing or counters"))
    { Result = result; Commands = commands; Refresh = refresh; NextWakeDelayMs = delay
      HasPendingWork = pending; Console = console; Network = network; Stats = stats; Timing = timing }
let readSnapshot (r: W.Reader) : Snapshot =
    let s = readSnapshotSlice r
    { Result = s.Result.ToArray(); Commands = s.Commands; Refresh = s.Refresh; NextWakeDelayMs = s.NextWakeDelayMs
      HasPendingWork = s.HasPendingWork; Console = s.Console; Network = s.Network; Stats = s.Stats; Timing = s.Timing }

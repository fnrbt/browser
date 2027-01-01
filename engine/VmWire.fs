/// Lossless, streaming wire format shared by the VM painter and its .NET host.
/// Integers and lengths are signed little-endian 32-bit; floating point values are raw
/// IEEE-754 little-endian bits. Tags below are fixed protocol numbers, not union indexes.
module Browser.VmWire

open Browser.DrawOp

#if !RBT
open System.Buffers.Binary
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
#endif

/// The static oracle operation on the VM document dispatcher, in a fresh world.
[<Literal>]
let StaticOracleRequest = 0

/// B5: open document with explicit HTML encoding (1uy = UTF-8, 0uy = raw UTF-16LE).
[<Literal>]
let OpOpenEncoded = 14uy

/// B8b: warm reset of a document world (clears per-document state, preserves systemFaceCache).
[<Literal>]
let OpReset = 15uy

/// Wave 21: tick frame encoded directly as a flat "DSL1" CmdBuf slot.
[<Literal>]
let OpTickCmdBuf = 16uy

/// Worker->parent result tags inside Frame/InputFrame/PumpFrame responses.
/// 0uy remains the legacy DrawOps envelope; 1uy/2uy remain error tags.
[<Literal>]
let FrameTagCmdBufShm = 0x44uy

[<Literal>]
let FrameTagCmdBufInline = 0x45uy

// ============================================================================
// Phase 2: Flat 8-byte-aligned DisplayList CmdStream + 5 Side-Tables ("DSL1")
// ============================================================================

/// Magic bytes "DSL1" (little-endian) at offset 0x00 of each CmdBuf slot header.
[<Literal>]
let CmdBufMagic = 0x314C5344u

/// Fixed size of the CmdBuf slot header in bytes (always 8-byte aligned).
[<Literal>]
let CmdBufHeaderBytes = 128

/// Sentinel offset meaning "empty string" / "no dirty rect" (0xFFFFFFFFu as int).
[<Literal>]
let CmdBufInvalidOff = -1

/// Slot header Flags bits (offset 0x20).
[<Literal>]
let CmdBufFlagOpsUnchanged = 1
[<Literal>]
let CmdBufFlagIsDamagePatch = 2
[<Literal>]
let CmdBufFlagHasScrollLayers = 4
[<Literal>]
let CmdBufFlagHasImages = 8
[<Literal>]
let CmdBufFlagReady = 16
[<Literal>]
let CmdBufFlagHasScrollbarColor = 32
[<Literal>]
let CmdBufFlagPathsPreParsed = 64

/// Framing opcodes extending legacy DrawOp wire tags 0..58.
[<Literal>]
let CmdOpStaticGroupBegin = 60
[<Literal>]
let CmdOpScopeEnd = 61
[<Literal>]
let CmdOpPreparsedPathRef = 62

/// Slot lifecycle states (offset 0x04).
[<Literal>]
let CmdSlotStateFree = 0
[<Literal>]
let CmdSlotStateWriting = 1
[<Literal>]
let CmdSlotStateReady = 2

/// Max specs per system-font query. Larger pending sets are sent in order in chunks.
let maxFontMatchBatch = 64

/// OS entropy is a local native operation in the process hosting the VM.
[<Literal>]
let RandomBytesQuery = 204
[<Literal>]
let MaxRandomBytes = 65536

/// Stream decompression (gzip/deflate/deflate-raw) in the process hosting the VM.
[<Literal>]
let DecompressQuery = 206
[<Literal>]
let MaxDecompressOutputBytes = 67108864

/// document.cookie: the host keeps the cookie jar. Request: the tag, 0 (read) or 1 (write), the
/// document's URL and, for a write, the cookie string. Answer: text (1) for a read, 9 for a write.
[<Literal>]
let CookieQuery = 205

/// Classic dedicated workers: construct, post, terminate and take one queued event.
[<Literal>]
let DedicatedWorkerQuery = 42

/// A bounded cursor over a reusable chunk. The sink consumes the first count bytes synchronously;
/// it must not retain the chunk because the next write reuses it.
type Writer =
    { Buffer: byte[]
      mutable Cursor: int
      mutable Written: int
      Limit: int
      Sink: byte[] -> int -> unit }
    member writer.Byte(value: int) =
        if value < 0 || value > 255 then failwith "Invalid wire byte"
        if writer.Written >= writer.Limit then failwith "Wire payload exceeds limit"
        if writer.Cursor = writer.Buffer.Length then
            writer.Sink writer.Buffer writer.Cursor
            writer.Cursor <- 0
        let cursor = writer.Cursor
        writer.Buffer.[cursor] <- byte value
        writer.Cursor <- cursor + 1
        writer.Written <- writer.Written + 1

let createWriter capacity limit sink =
    if capacity <= 0 || limit < 0 then invalidArg "capacity" "Invalid wire writer capacity or limit"
    { Buffer = Array.zeroCreate capacity; Cursor = 0; Written = 0
      Limit = limit; Sink = sink }

let flushWriter (writer: Writer) =
    let count = writer.Cursor
    if count > 0 then
        writer.Sink writer.Buffer count
        writer.Cursor <- 0

let written (writer: Writer) = writer.Written

/// Copy a field into the same chunk cursor as scalars, flushing only full chunks.
let writeBytes (writer: Writer) (bytes: byte[]) offset count =
    if offset < 0 || count < 0 || offset > bytes.Length - count then
        invalidArg "count" "Invalid wire byte range"
    if count > writer.Limit - writer.Written then failwith "Wire payload exceeds limit"
    let mutable source = offset
    let endOffset = offset + count
    while source < endOffset do
        if writer.Cursor = writer.Buffer.Length then flushWriter writer
        let available = min (endOffset - source) (writer.Buffer.Length - writer.Cursor)
        Array.blit bytes source writer.Buffer writer.Cursor available
        writer.Cursor <- writer.Cursor + available
        writer.Written <- writer.Written + available
        source <- source + available

/// Write a large whole-array payload directly to the sink when it would overflow the current chunk.
let writeBytesDirect (writer: Writer) (bytes: byte[]) =
    let count = bytes.Length
    if count > writer.Limit - writer.Written then failwith "Wire payload exceeds limit"
    if count > writer.Buffer.Length - writer.Cursor then
        flushWriter writer
        writer.Sink bytes count
        writer.Written <- writer.Written + count
    elif count > 0 then
        Array.blit bytes 0 writer.Buffer writer.Cursor count
        writer.Cursor <- writer.Cursor + count
        writer.Written <- writer.Written + count

type Reader = { Byte: unit -> int; Remaining: unit -> int; ReadBytes: int -> byte[]; ReadString: int -> string }

/// Decode `count` UTF-16LE code units directly from `bytes.[offset .. offset + count * 2 - 1]`.
/// Preserves lone surrogates verbatim (never uses Encoding.Unicode.GetString).
let readUtf16FromBytes (bytes: byte[]) (offset: int) (count: int) : string =
    if count = 0 then ""
    else
        let units: char[] = Array.zeroCreate count
        let mutable i = 0
        while i < count do
            let idx = offset + (i <<< 1)
            units.[i] <- char (int bytes.[idx] ||| (int bytes.[idx + 1] <<< 8))
            i <- i + 1
        System.String(units)

#if !RBT
/// Returns true when `s` contains an unpaired UTF-16 surrogate code unit.
/// When false, UTF-8 round-trips `s` bit-identically.
let hasLoneSurrogate (s: string) : bool =
    if System.String.IsNullOrEmpty s then false
    else
        let mutable i = 0
        let len = s.Length
        let mutable bad = false
        while not bad && i < len do
            let u = int s.[i]
            if u >= 0xD800 && u <= 0xDFFF then
                if u <= 0xDBFF && i + 1 < len then
                    let low = int s.[i + 1]
                    if low >= 0xDC00 && low <= 0xDFFF then i <- i + 2
                    else bad <- true
                else bad <- true
            else i <- i + 1
        bad
#endif

let readBytes (reader: Reader) count =
    if count < 0 || count > reader.Remaining () then failwith "Truncated wire message"
    if count = 0 then [||]
    else reader.ReadBytes count

let private byteFrom (reader: Reader) =
    let value = reader.Byte ()
    if value < 0 || value > 255 then failwith "Invalid wire byte"
    value

let writeInt (writer: Writer) (value: int) =
    if 4 > writer.Limit - writer.Written then failwith "Wire payload exceeds limit"
    let cursor = writer.Cursor
    let buf = writer.Buffer
    if buf.Length - cursor >= 4 then
        buf.[cursor] <- byte (value &&& 255)
        buf.[cursor + 1] <- byte ((value >>> 8) &&& 255)
        buf.[cursor + 2] <- byte ((value >>> 16) &&& 255)
        buf.[cursor + 3] <- byte ((value >>> 24) &&& 255)
        writer.Cursor <- cursor + 4
        writer.Written <- writer.Written + 4
    else
        writer.Byte (value &&& 255)
        writer.Byte ((value >>> 8) &&& 255)
        writer.Byte ((value >>> 16) &&& 255)
        writer.Byte ((value >>> 24) &&& 255)

let readInt (reader: Reader) =
    let a = byteFrom reader
    let b = byteFrom reader
    let c = byteFrom reader
    let d = byteFrom reader
    a ||| (b <<< 8) ||| (c <<< 16) ||| (d <<< 24)

let writeFloat (writer: Writer) (value: float) =
    if 8 > writer.Limit - writer.Written then failwith "Wire payload exceeds limit"
    let bits = System.BitConverter.DoubleToInt64Bits value
    let cursor = writer.Cursor
    let buf = writer.Buffer
    if buf.Length - cursor >= 8 then
        buf.[cursor] <- byte (bits &&& 255L)
        buf.[cursor + 1] <- byte ((bits >>> 8) &&& 255L)
        buf.[cursor + 2] <- byte ((bits >>> 16) &&& 255L)
        buf.[cursor + 3] <- byte ((bits >>> 24) &&& 255L)
        buf.[cursor + 4] <- byte ((bits >>> 32) &&& 255L)
        buf.[cursor + 5] <- byte ((bits >>> 40) &&& 255L)
        buf.[cursor + 6] <- byte ((bits >>> 48) &&& 255L)
        buf.[cursor + 7] <- byte ((bits >>> 56) &&& 255L)
        writer.Cursor <- cursor + 8
        writer.Written <- writer.Written + 8
    else
        for shift in 0 .. 7 do
            writer.Byte (int ((bits >>> (shift * 8)) &&& 255L))

let readFloat (reader: Reader) =
    let mutable bits = 0L
    for shift in 0 .. 7 do
        bits <- bits ||| (int64 (byteFrom reader) <<< (shift * 8))
    System.BitConverter.Int64BitsToDouble bits

let writeString (writer: Writer) (value: string) =
    let remaining = writer.Limit - writer.Written
    if remaining < 4 || value.Length > (remaining - 4) / 2 then failwith "Wire payload exceeds limit"
    writeInt writer value.Length
    let mutable index = 0
    while index < value.Length do
        let cursor = writer.Cursor
        let buf = writer.Buffer
        let units = min (value.Length - index) ((buf.Length - cursor) / 2)
        if units = 0 then
            // A code unit can straddle a chunk when the capacity is odd (including one).
            let codeUnit = int value.[index]
            writer.Byte (codeUnit &&& 255)
            writer.Byte (codeUnit >>> 8)
            index <- index + 1
        else
            let mutable off = cursor
            let stop = index + units
            while index < stop do
                let codeUnit = int value.[index]
                buf.[off] <- byte (codeUnit &&& 255)
                buf.[off + 1] <- byte (codeUnit >>> 8)
                off <- off + 2
                index <- index + 1
            writer.Cursor <- off
            writer.Written <- writer.Written + units * 2

let private length (reader: Reader) minimumBytes =
    let count = readInt reader
    if count < 0 then failwith "Negative wire length"
    let remaining = reader.Remaining ()
    if remaining < 0 || count > remaining / minimumBytes then failwith "Truncated wire length"
    count

let readString (reader: Reader) =
    let count = length reader 2
    if count = 0 then ""
    else reader.ReadString count

/// Decode UTF-8 directly from `bytes.[start .. start + len - 1]` with an inner ASCII fast path,
/// matching `decodeUtf8` replacement-character semantics for invalid/partial/surrogate/overlong sequences.
let decodeUtf8Bytes (bytes: byte[]) (start: int) (len: int) : string =
    if len <= 0 then ""
    else
        let endIdx = start + len
        let pieces = ResizeArray<string>()
        let chars : char[] = Array.zeroCreate 16384
        let mutable used = 0
        let mutable i = start
        while i < endIdx do
            while i < endIdx && used < chars.Length && bytes.[i] < 128uy do
                chars.[used] <- char bytes.[i]
                used <- used + 1
                i <- i + 1
            if used = chars.Length then
                pieces.Add(System.String(chars))
                used <- 0
            elif i < endIdx then
                let b = int bytes.[i]
                i <- i + 1
                let mutable cp = b
                let mutable n = 0
                if b >= 240 && b <= 244 then cp <- b &&& 7; n <- 3
                elif b >= 224 && b <= 239 then cp <- b &&& 15; n <- 2
                elif b >= 194 && b <= 223 then cp <- b &&& 31; n <- 1
                elif b >= 128 then cp <- 65533
                let mutable valid = true
                let mutable k = 0
                while k < n && valid do
                    if i >= endIdx then valid <- false
                    else
                        let next = int bytes.[i]
                        if next < 128 || next > 191 then valid <- false
                        else
                            cp <- (cp <<< 6) ||| (next &&& 63)
                            i <- i + 1
                    k <- k + 1
                if not valid || cp > 1114111 || (cp >= 55296 && cp <= 57343)
                   || (n = 1 && cp < 128) || (n = 2 && cp < 2048) || (n = 3 && cp < 65536) then cp <- 65533
                if cp < 65536 then
                    chars.[used] <- char cp
                    used <- used + 1
                else
                    let c = cp - 65536
                    chars.[used] <- char (55296 + (c >>> 10))
                    used <- used + 1
                    if used = chars.Length then
                        pieces.Add(System.String(chars))
                        used <- 0
                    chars.[used] <- char (56320 + (c &&& 1023))
                    used <- used + 1
                if used = chars.Length then
                    pieces.Add(System.String(chars))
                    used <- 0
        let flushTail () =
            let tail : char[] = Array.zeroCreate used
            Array.blit chars 0 tail 0 used
            System.String(tail)
        if pieces.Count = 0 then
            if used = 0 then ""
            else flushTail ()
        else
            if used > 0 then pieces.Add(flushTail ())
            String.concat "" pieces

/// Decode resource bytes, including partial or invalid UTF-8 subsequences, the same way
/// in the VM and at a host consumer of a transferred buffer. byteAt may page the input.
let decodeUtf8 (len: int) (byteAt: int -> int) =
    let pieces = ResizeArray<string>()
    let chars : char[] = Array.zeroCreate 16384
    let mutable used = 0
    let emit c =
        if used = chars.Length then
            pieces.Add(System.String(chars))
            used <- 0
        chars.[used] <- char c
        used <- used + 1
    let mutable i = 0
    while i < len do
        let b = byteAt i
        i <- i + 1
        let mutable cp = b
        let mutable n = 0
        if b >= 240 && b <= 244 then cp <- b &&& 7; n <- 3
        elif b >= 224 && b <= 239 then cp <- b &&& 15; n <- 2
        elif b >= 194 && b <= 223 then cp <- b &&& 31; n <- 1
        elif b >= 128 then cp <- 65533
        let mutable valid = true
        let mutable k = 0
        while k < n && valid do
            if i >= len then valid <- false
            else
                let next = byteAt i
                if next < 128 || next > 191 then valid <- false
                else
                    cp <- (cp <<< 6) ||| (next &&& 63)
                    i <- i + 1
            k <- k + 1
        if not valid || cp > 1114111 || (cp >= 55296 && cp <= 57343)
           || (n = 1 && cp < 128) || (n = 2 && cp < 2048) || (n = 3 && cp < 65536) then cp <- 65533
        if cp < 65536 then emit cp
        else
            let c = cp - 65536
            emit (55296 + (c >>> 10))
            emit (56320 + (c &&& 1023))
    if used > 0 then pieces.Add(System.String(Array.init used (fun j -> chars.[j])))
    String.concat "" pieces

let writeBool (writer: Writer) (value: bool) = writer.Byte (if value then 1 else 0)
let readBool (reader: Reader) =
    match byteFrom reader with
    | 0 -> false
    | 1 -> true
    | _ -> failwith "Invalid wire boolean"
type InputEvent =
    | PointerMove of float * float
    | PointerDown of float * float
    | PointerUp of float * float
    | PointerLeave
    | Blur
    | KeyDown of string * bool * bool
    | KeyUp of string * bool * bool
    | CopySelection
    | LinkAt of float * float
    | Wheel of x: float * y: float * deltaX: float * deltaY: float
    /// Paste of the clipboard's text into the focused element.
    | Paste of string
    /// Files dropped at a point: name, type and bytes of each.
    | DropFiles of float * float * (string * string * byte[]) list

type InputResult = {
    Handled: bool
    LayoutDirty: bool
    PaintDirty: bool
    HoveredLink: string
    Navigate: string option
    ScrollY: float option
    Clipboard: string option
}

let writeInputEvent (w: Writer) event =
    match event with
    | PointerMove (x, y) -> w.Byte 0; writeFloat w x; writeFloat w y
    | PointerDown (x, y) -> w.Byte 1; writeFloat w x; writeFloat w y
    | PointerUp (x, y) -> w.Byte 2; writeFloat w x; writeFloat w y
    | PointerLeave -> w.Byte 3
    | Blur -> w.Byte 4
    | KeyDown (key, shift, ctrl) -> w.Byte 5; writeString w key; writeBool w shift; writeBool w ctrl
    | CopySelection -> w.Byte 6
    | LinkAt (x, y) -> w.Byte 7; writeFloat w x; writeFloat w y
    | Wheel (x, y, dx, dy) -> w.Byte 8; writeFloat w x; writeFloat w y; writeFloat w dx; writeFloat w dy
    | Paste text -> w.Byte 9; writeString w text
    | DropFiles (x, y, files) ->
        w.Byte 10; writeFloat w x; writeFloat w y; writeInt w files.Length
        for (name, fileType, bytes) in files do
            writeString w name; writeString w fileType; writeInt w bytes.Length; writeBytes w bytes 0 bytes.Length
    | KeyUp (key, shift, ctrl) -> w.Byte 11; writeString w key; writeBool w shift; writeBool w ctrl

let private readByteArray (r: Reader) =
    let length = readInt r
    let bytes : byte[] = Array.zeroCreate length
    for i in 0 .. length - 1 do bytes.[i] <- byte (byteFrom r)
    bytes

let readInputEvent (r: Reader) =
    match byteFrom r with
    | 0 -> PointerMove (readFloat r, readFloat r)
    | 1 -> PointerDown (readFloat r, readFloat r)
    | 2 -> PointerUp (readFloat r, readFloat r)
    | 3 -> PointerLeave
    | 4 -> Blur
    | 5 -> KeyDown (readString r, readBool r, readBool r)
    | 6 -> CopySelection
    | 7 -> LinkAt (readFloat r, readFloat r)
    | 8 -> Wheel (readFloat r, readFloat r, readFloat r, readFloat r)
    | 9 -> Paste (readString r)
    | 10 ->
        let x = readFloat r
        let y = readFloat r
        let count = readInt r
        let files = [ for _ in 1 .. count -> (let name = readString r in let fileType = readString r in name, fileType, readByteArray r) ]
        DropFiles (x, y, files)
    | 11 -> KeyUp (readString r, readBool r, readBool r)
    | _ -> failwith "Invalid input event"

let writeInputResult w (r: InputResult) =
    writeBool w r.Handled
    writeBool w r.LayoutDirty
    writeBool w r.PaintDirty
    writeString w r.HoveredLink
    match r.Navigate with None -> writeBool w false | Some s -> writeBool w true; writeString w s
    match r.ScrollY with None -> writeBool w false | Some y -> writeBool w true; writeFloat w y
    match r.Clipboard with None -> writeBool w false | Some s -> writeBool w true; writeString w s

let readInputResult r : InputResult =
    let handled = readBool r
    let layout = readBool r
    let paint = readBool r
    let link = readString r
    let navigate = if readBool r then Some (readString r) else None
    let scroll = if readBool r then Some (readFloat r) else None
    let clipboard = if readBool r then Some (readString r) else None
    { Handled = handled; LayoutDirty = layout; PaintDirty = paint; HoveredLink = link
      Navigate = navigate; ScrollY = scroll; Clipboard = clipboard }


let private readList reader minimumBytes readValue =
    let count = length reader minimumBytes
    let mutable reversed = []
    for _ in 1 .. count do
        reversed <- readValue () :: reversed
    List.rev reversed

let private writeColor (writer: Writer) (c: Color) =
    if 4 > writer.Limit - writer.Written then failwith "Wire payload exceeds limit"
    let cursor = writer.Cursor
    let buf = writer.Buffer
    if buf.Length - cursor >= 4 then
        buf.[cursor] <- c.R
        buf.[cursor + 1] <- c.G
        buf.[cursor + 2] <- c.B
        buf.[cursor + 3] <- c.A
        writer.Cursor <- cursor + 4
        writer.Written <- writer.Written + 4
    else
        writer.Byte (int c.R)
        writer.Byte (int c.G)
        writer.Byte (int c.B)
        writer.Byte (int c.A)

let private readColor reader : Color =
    { R = byte (byteFrom reader); G = byte (byteFrom reader)
      B = byte (byteFrom reader); A = byte (byteFrom reader) }

let private writeStyle (writer: Writer) style =
    writer.Byte (match style with Solid -> 0 | Dashed -> 1 | Dotted -> 2 | Double -> 3 | Wavy -> 4)
let private readStyle reader =
    match byteFrom reader with
    | 0 -> Solid | 1 -> Dashed | 2 -> Dotted | 3 -> Double | 4 -> Wavy
    | _ -> failwith "Invalid line style tag"

let private writeRule (writer: Writer) rule = writer.Byte (match rule with NonZero -> 0 | EvenOdd -> 1)
let private readRule reader =
    match byteFrom reader with
    | 0 -> NonZero | 1 -> EvenOdd
    | _ -> failwith "Invalid fill rule tag"

let private writeRadius writer radius =
    match radius with
    | None -> writeBool writer false
    | Some value -> writeBool writer true; writeFloat writer value
let private readRadius reader = if readBool reader then Some (readFloat reader) else None

let private writePoint writer (x, y) = writeFloat writer x; writeFloat writer y
let private readPoint reader = readFloat reader, readFloat reader
let private writePoints writer (points: (float * float) list) =
    writeInt writer points.Length
    let mutable cur = points
    while not cur.IsEmpty do
        writePoint writer cur.Head
        cur <- cur.Tail
let private readPoints reader = readList reader 16 (fun () -> readPoint reader)
let private writeStop writer (position, color) = writeFloat writer position; writeColor writer color
let private readStop reader = readFloat reader, readColor reader
let private writeStops writer (stops: (float * Color) list) =
    writeInt writer stops.Length
    let mutable cur = stops
    while not cur.IsEmpty do
        writeStop writer cur.Head
        cur <- cur.Tail
let private readStops reader = readList reader 12 (fun () -> readStop reader)
let private writeFamilies writer (families: string list) =
    writeInt writer families.Length
    let mutable cur = families
    while not cur.IsEmpty do
        writeString writer cur.Head
        cur <- cur.Tail
let private readFamilies reader = readList reader 4 (fun () -> readString reader)

let private writeFilter (writer: Writer) filter =
    let tag, value =
        match filter with
        | FilterGrayscale v -> 0, v | FilterSepia v -> 1, v
        | FilterBrightness v -> 2, v | FilterContrast v -> 3, v
        | FilterSaturate v -> 4, v | FilterInvert v -> 5, v
        | FilterOpacity v -> 6, v | FilterBlur v -> 7, v
        | FilterHueRotate v -> 8, v
    writer.Byte tag
    writeFloat writer value
let private readFilter reader =
    let tag = byteFrom reader
    if tag > 8 then failwith "Invalid filter tag"
    let value = readFloat reader
    match tag with
    | 0 -> FilterGrayscale value | 1 -> FilterSepia value
    | 2 -> FilterBrightness value | 3 -> FilterContrast value
    | 4 -> FilterSaturate value | 5 -> FilterInvert value
    | 6 -> FilterOpacity value | 7 -> FilterBlur value
    | 8 -> FilterHueRotate value
    | _ -> failwith "Invalid filter tag"

let private writeImage writer imageHandle (image: ImageBitmap) =
    writeInt writer image.W
    writeInt writer image.H
    writeInt writer (imageHandle image.Pixels)
let private readImage reader resolveImage : ImageBitmap =
    let width = readInt reader
    let height = readInt reader
    let handle = readInt reader
    { W = width; H = height; Pixels = resolveImage handle }

let private writeGlyphData (writer: Writer) (ids: uint16[]) (positions: (float * float)[]) (face: int) size weight italic =
    let idCount = ids.Length
    let idBytes = idCount * 2
    if 4 + idBytes > writer.Limit - writer.Written then failwith "Wire payload exceeds limit"
    writeInt writer idCount
    let mutable idx = 0
    while idx < idCount do
        let buf = writer.Buffer
        let cursor = writer.Cursor
        let batch = min (idCount - idx) ((buf.Length - cursor) / 2)
        if batch = 0 then
            let g = int ids.[idx]
            writer.Byte (g &&& 255)
            writer.Byte (g >>> 8)
            idx <- idx + 1
        else
            let mutable off = cursor
            let stop = idx + batch
            while idx < stop do
                let g = int ids.[idx]
                buf.[off] <- byte (g &&& 255)
                buf.[off + 1] <- byte (g >>> 8)
                off <- off + 2
                idx <- idx + 1
            writer.Cursor <- off
            writer.Written <- writer.Written + batch * 2
    let posCount = positions.Length
    let posBytes = posCount * 16
    if 4 + posBytes > writer.Limit - writer.Written then failwith "Wire payload exceeds limit"
    writeInt writer posCount
    let mutable pi = 0
    let mutable lastPy = System.Double.NaN
    let mutable lastB0 = 0uy
    let mutable lastB1 = 0uy
    let mutable lastB2 = 0uy
    let mutable lastB3 = 0uy
    let mutable lastB4 = 0uy
    let mutable lastB5 = 0uy
    let mutable lastB6 = 0uy
    let mutable lastB7 = 0uy
    while pi < posCount do
        let buf = writer.Buffer
        let cursor = writer.Cursor
        let batch = min (posCount - pi) ((buf.Length - cursor) / 16)
        if batch = 0 then
            let (px, py) = positions.[pi]
            writeFloat writer px
            writeFloat writer py
            if py <> 0.0 then
                let by = System.BitConverter.DoubleToInt64Bits py
                lastPy <- py
                lastB0 <- byte (by &&& 255L)
                lastB1 <- byte ((by >>> 8) &&& 255L)
                lastB2 <- byte ((by >>> 16) &&& 255L)
                lastB3 <- byte ((by >>> 24) &&& 255L)
                lastB4 <- byte ((by >>> 32) &&& 255L)
                lastB5 <- byte ((by >>> 40) &&& 255L)
                lastB6 <- byte ((by >>> 48) &&& 255L)
                lastB7 <- byte ((by >>> 56) &&& 255L)
            pi <- pi + 1
        else
            let mutable off = cursor
            let stop = pi + batch
            while pi < stop do
                let (px, py) = positions.[pi]
                let bx = System.BitConverter.DoubleToInt64Bits px
                buf.[off] <- byte (bx &&& 255L)
                buf.[off + 1] <- byte ((bx >>> 8) &&& 255L)
                buf.[off + 2] <- byte ((bx >>> 16) &&& 255L)
                buf.[off + 3] <- byte ((bx >>> 24) &&& 255L)
                buf.[off + 4] <- byte ((bx >>> 32) &&& 255L)
                buf.[off + 5] <- byte ((bx >>> 40) &&& 255L)
                buf.[off + 6] <- byte ((bx >>> 48) &&& 255L)
                buf.[off + 7] <- byte ((bx >>> 56) &&& 255L)
                if py <> 0.0 && py = lastPy then
                    buf.[off + 8] <- lastB0
                    buf.[off + 9] <- lastB1
                    buf.[off + 10] <- lastB2
                    buf.[off + 11] <- lastB3
                    buf.[off + 12] <- lastB4
                    buf.[off + 13] <- lastB5
                    buf.[off + 14] <- lastB6
                    buf.[off + 15] <- lastB7
                else
                    let by = System.BitConverter.DoubleToInt64Bits py
                    let b0 = byte (by &&& 255L)
                    let b1 = byte ((by >>> 8) &&& 255L)
                    let b2 = byte ((by >>> 16) &&& 255L)
                    let b3 = byte ((by >>> 24) &&& 255L)
                    let b4 = byte ((by >>> 32) &&& 255L)
                    let b5 = byte ((by >>> 40) &&& 255L)
                    let b6 = byte ((by >>> 48) &&& 255L)
                    let b7 = byte ((by >>> 56) &&& 255L)
                    if py <> 0.0 then
                        lastPy <- py
                        lastB0 <- b0; lastB1 <- b1; lastB2 <- b2; lastB3 <- b3
                        lastB4 <- b4; lastB5 <- b5; lastB6 <- b6; lastB7 <- b7
                    buf.[off + 8] <- b0
                    buf.[off + 9] <- b1
                    buf.[off + 10] <- b2
                    buf.[off + 11] <- b3
                    buf.[off + 12] <- b4
                    buf.[off + 13] <- b5
                    buf.[off + 14] <- b6
                    buf.[off + 15] <- b7
                off <- off + 16
                pi <- pi + 1
            writer.Cursor <- off
            writer.Written <- writer.Written + batch * 16
    writeInt writer face
    writeFloat writer size
    writeInt writer weight
    writeBool writer italic
let private readGlyphData reader =
    let ids: uint16[] = Array.zeroCreate (length reader 2)
    for i in 0 .. ids.Length - 1 do
        let lo = byteFrom reader
        let hi = byteFrom reader
        ids.[i] <- uint16 (lo ||| (hi <<< 8))
    let positions: (float * float)[] = Array.zeroCreate (length reader 16)
    for i in 0 .. positions.Length - 1 do positions.[i] <- readPoint reader
    let face = readInt reader
    let size = readFloat reader
    let weight = readInt reader
    let italic = readBool reader
    ids, positions, face, size, weight, italic

let private writeGlyphDataSharedY (writer: Writer) (ids: uint16[]) (positions: (float * float)[]) (y0: float) (face: int) size weight italic =
    let idCount = ids.Length
    let idBytes = idCount * 2
    if 4 + idBytes > writer.Limit - writer.Written then failwith "Wire payload exceeds limit"
    writeInt writer idCount
    let mutable idx = 0
    while idx < idCount do
        let buf = writer.Buffer
        let cursor = writer.Cursor
        let batch = min (idCount - idx) ((buf.Length - cursor) / 2)
        if batch = 0 then
            let g = int ids.[idx]
            writer.Byte (g &&& 255)
            writer.Byte (g >>> 8)
            idx <- idx + 1
        else
            let mutable off = cursor
            let stop = idx + batch
            while idx < stop do
                let g = int ids.[idx]
                buf.[off] <- byte (g &&& 255)
                buf.[off + 1] <- byte ((g >>> 8) &&& 255)
                off <- off + 2
                idx <- idx + 1
            writer.Cursor <- off
            writer.Written <- writer.Written + batch * 2
    let posCount = positions.Length
    let posBytes = posCount * 8
    if 12 + posBytes > writer.Limit - writer.Written then failwith "Wire payload exceeds limit"
    writeInt writer posCount
    writeFloat writer y0
    let mutable pi = 0
    while pi < posCount do
        let buf = writer.Buffer
        let cursor = writer.Cursor
        let batch = min (posCount - pi) ((buf.Length - cursor) / 8)
        if batch = 0 then
            let (px, _) = positions.[pi]
            writeFloat writer px
            pi <- pi + 1
        else
            let mutable off = cursor
            let stop = pi + batch
            while pi < stop do
                let (px, _) = positions.[pi]
                let bx = System.BitConverter.DoubleToInt64Bits px
                buf.[off] <- byte (bx &&& 255L)
                buf.[off + 1] <- byte ((bx >>> 8) &&& 255L)
                buf.[off + 2] <- byte ((bx >>> 16) &&& 255L)
                buf.[off + 3] <- byte ((bx >>> 24) &&& 255L)
                buf.[off + 4] <- byte ((bx >>> 32) &&& 255L)
                buf.[off + 5] <- byte ((bx >>> 40) &&& 255L)
                buf.[off + 6] <- byte ((bx >>> 48) &&& 255L)
                buf.[off + 7] <- byte ((bx >>> 56) &&& 255L)
                off <- off + 8
                pi <- pi + 1
            writer.Cursor <- off
            writer.Written <- writer.Written + batch * 8
    writeInt writer face
    writeFloat writer size
    writeInt writer weight
    writeBool writer italic

let private readGlyphDataSharedY reader =
    let ids: uint16[] = Array.zeroCreate (length reader 2)
    for i in 0 .. ids.Length - 1 do
        let lo = byteFrom reader
        let hi = byteFrom reader
        ids.[i] <- uint16 (lo ||| (hi <<< 8))
    let posCount = length reader 8
    if posCount = 0 then failwith "Invalid shared-Y glyph count"
    let y0 = readFloat reader
    let positions: (float * float)[] = Array.zeroCreate posCount
    for i in 0 .. posCount - 1 do positions.[i] <- (readFloat reader, y0)
    let face = readInt reader
    let size = readFloat reader
    let weight = readInt reader
    let italic = readBool reader
    ids, positions, face, size, weight, italic

let inline private putFloatBuf (buf: byte[]) (off: int) (value: float) =
    let bits = System.BitConverter.DoubleToInt64Bits value
    buf.[off] <- byte (bits &&& 255L)
    buf.[off + 1] <- byte ((bits >>> 8) &&& 255L)
    buf.[off + 2] <- byte ((bits >>> 16) &&& 255L)
    buf.[off + 3] <- byte ((bits >>> 24) &&& 255L)
    buf.[off + 4] <- byte ((bits >>> 32) &&& 255L)
    buf.[off + 5] <- byte ((bits >>> 40) &&& 255L)
    buf.[off + 6] <- byte ((bits >>> 48) &&& 255L)
    buf.[off + 7] <- byte ((bits >>> 56) &&& 255L)

let rec private writeOp (writer: Writer) imageHandle op =
    match op with
    | Save ->
        let cur = writer.Cursor
        let buf = writer.Buffer
        if writer.Written < writer.Limit && cur < buf.Length then
            buf.[cur] <- 0uy
            writer.Cursor <- cur + 1
            writer.Written <- writer.Written + 1
        else
            writer.Byte 0
    | Restore ->
        let cur = writer.Cursor
        let buf = writer.Buffer
        if writer.Written < writer.Limit && cur < buf.Length then
            buf.[cur] <- 1uy
            writer.Cursor <- cur + 1
            writer.Written <- writer.Written + 1
        else
            writer.Byte 1
    | Translate(x, y) -> writer.Byte 2; writeFloat writer x; writeFloat writer y
    | Rotate degrees -> writer.Byte 3; writeFloat writer degrees
    | Scale(x, y) -> writer.Byte 4; writeFloat writer x; writeFloat writer y
    | Skew(x, y) -> writer.Byte 5; writeFloat writer x; writeFloat writer y
    | ConcatMatrix(a, b, c, d, e, g) ->
        writer.Byte 6; writeFloat writer a; writeFloat writer b; writeFloat writer c; writeFloat writer d; writeFloat writer e; writeFloat writer g
    | SetFillColor c ->
        let cur = writer.Cursor
        let buf = writer.Buffer
        if 5 <= writer.Limit - writer.Written && buf.Length - cur >= 5 then
            buf.[cur] <- 7uy
            buf.[cur + 1] <- c.R
            buf.[cur + 2] <- c.G
            buf.[cur + 3] <- c.B
            buf.[cur + 4] <- c.A
            writer.Cursor <- cur + 5
            writer.Written <- writer.Written + 5
        else
            writer.Byte 7; writeColor writer c
    | SetStrokeColor c ->
        let cur = writer.Cursor
        let buf = writer.Buffer
        if 5 <= writer.Limit - writer.Written && buf.Length - cur >= 5 then
            buf.[cur] <- 8uy
            buf.[cur + 1] <- c.R
            buf.[cur + 2] <- c.G
            buf.[cur + 3] <- c.B
            buf.[cur + 4] <- c.A
            writer.Cursor <- cur + 5
            writer.Written <- writer.Written + 5
        else
            writer.Byte 8; writeColor writer c
    | SetLineWidth width ->
        let cur = writer.Cursor
        let buf = writer.Buffer
        if 9 <= writer.Limit - writer.Written && buf.Length - cur >= 9 then
            buf.[cur] <- 9uy
            putFloatBuf buf (cur + 1) width
            writer.Cursor <- cur + 9
            writer.Written <- writer.Written + 9
        else
            writer.Byte 9; writeFloat writer width
    | SetStrokeCap cap -> writer.Byte 10; writeString writer cap
    | SetStrokeJoin join -> writer.Byte 11; writeString writer join
    | SetStrokeDashArray(pattern, offset) ->
        writer.Byte 12
        writeInt writer pattern.Length
        let mutable cur = pattern
        while not cur.IsEmpty do
            writeFloat writer cur.Head
            cur <- cur.Tail
        writeFloat writer offset
    | SetOpacity opacity -> writer.Byte 13; writeFloat writer opacity
    | SaveClip(x, y, w, h) -> writer.Byte 14; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
    | SaveClipPath path -> writer.Byte 15; writeString writer path
    | RestoreClip -> writer.Byte 16
    | FillRect(x, y, w, h) ->
        let cur = writer.Cursor
        let buf = writer.Buffer
        if 33 <= writer.Limit - writer.Written && buf.Length - cur >= 33 then
            buf.[cur] <- 17uy
            putFloatBuf buf (cur + 1) x
            putFloatBuf buf (cur + 9) y
            putFloatBuf buf (cur + 17) w
            putFloatBuf buf (cur + 25) h
            writer.Cursor <- cur + 33
            writer.Written <- writer.Written + 33
        else
            writer.Byte 17; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
    | StrokeRect(x, y, w, h) -> writer.Byte 18; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
    | FillRoundRect(x, y, w, h, radius) ->
        writer.Byte 19; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h; writeFloat writer radius
    | FillRoundRectPerCorner(x, y, w, h, tl, tr, br, bl) ->
        writer.Byte 20; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
        writeFloat writer tl; writeFloat writer tr; writeFloat writer br; writeFloat writer bl
    | StrokeRoundRect(x, y, w, h, radius) ->
        writer.Byte 21; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h; writeFloat writer radius
    | DrawLine(x1, y1, x2, y2, style) ->
        let cur = writer.Cursor
        let buf = writer.Buffer
        if 34 <= writer.Limit - writer.Written && buf.Length - cur >= 34 then
            buf.[cur] <- 22uy
            putFloatBuf buf (cur + 1) x1
            putFloatBuf buf (cur + 9) y1
            putFloatBuf buf (cur + 17) x2
            putFloatBuf buf (cur + 25) y2
            buf.[cur + 33] <- (match style with Solid -> 0uy | Dashed -> 1uy | Dotted -> 2uy | Double -> 3uy | Wavy -> 4uy)
            writer.Cursor <- cur + 34
            writer.Written <- writer.Written + 34
        else
            writer.Byte 22; writeFloat writer x1; writeFloat writer y1; writeFloat writer x2; writeFloat writer y2; writeStyle writer style
    | FillCircle(x, y, radius) -> writer.Byte 23; writeFloat writer x; writeFloat writer y; writeFloat writer radius
    | StrokeCircle(x, y, radius) -> writer.Byte 24; writeFloat writer x; writeFloat writer y; writeFloat writer radius
    | FillEllipse(cx, cy, rx, ry) -> writer.Byte 25; writeFloat writer cx; writeFloat writer cy; writeFloat writer rx; writeFloat writer ry
    | StrokeEllipse(cx, cy, rx, ry) -> writer.Byte 26; writeFloat writer cx; writeFloat writer cy; writeFloat writer rx; writeFloat writer ry
    | FillPolygon points -> writer.Byte 27; writePoints writer points
    | StrokePolygon points -> writer.Byte 28; writePoints writer points
    | StrokePolyline points -> writer.Byte 29; writePoints writer points
    | FillPath(path, rule) -> writer.Byte 30; writeString writer path; writeRule writer rule
    | FillPathWithLinearGradient(path, rule, x1, y1, x2, y2, stops, repeating) ->
        writer.Byte 31; writeString writer path; writeRule writer rule
        writeFloat writer x1; writeFloat writer y1; writeFloat writer x2; writeFloat writer y2
        writeStops writer stops; writeBool writer repeating
    | FillPathWithRadialGradient(path, rule, cx, cy, radius, fx, fy, stops, repeating) ->
        writer.Byte 32; writeString writer path; writeRule writer rule
        writeFloat writer cx; writeFloat writer cy; writeFloat writer radius; writeFloat writer fx; writeFloat writer fy
        writeStops writer stops; writeBool writer repeating
    | FillPathWithConicGradient(path, rule, angle, cx, cy, stops, repeating) ->
        writer.Byte 33; writeString writer path; writeRule writer rule
        writeFloat writer angle; writeFloat writer cx; writeFloat writer cy
        writeStops writer stops; writeBool writer repeating
    | StrokePath path -> writer.Byte 34; writeString writer path
    | FillText(text, x, y) -> writer.Byte 35; writeString writer text; writeFloat writer x; writeFloat writer y
    | DrawGlyphs(ids, positions, face, size, weight, italic, fallback) ->
        let posLen = positions.Length
        let mutable sharedY = posLen > 0
        let mutable y0 = 0.0
        if sharedY then
            y0 <- snd positions.[0]
            if y0 <> y0 then sharedY <- false
            else
                let y0Bits = System.BitConverter.DoubleToInt64Bits y0
                let mutable i = 1
                while sharedY && i < posLen do
                    let py = snd positions.[i]
                    if py <> y0 || System.BitConverter.DoubleToInt64Bits py <> y0Bits then
                        sharedY <- false
                    i <- i + 1
        if sharedY then
            writer.Byte 59; writeGlyphDataSharedY writer ids positions y0 face size weight italic; writeString writer fallback
        else
            writer.Byte 36; writeGlyphData writer ids positions face size weight italic; writeString writer fallback
    | SetFont(families, size, weight, italic) ->
        writer.Byte 37; writeFamilies writer families; writeFloat writer size; writeInt writer weight; writeBool writer italic
    | DrawImage(x, y, w, h, bitmap) ->
        writer.Byte 38; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h; writeImage writer imageHandle bitmap
    | DrawImageNearest(x, y, w, h, bitmap) ->
        writer.Byte 39; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h; writeImage writer imageHandle bitmap
    | DrawImageRegion(dx, dy, dw, dh, sx, sy, sw, sh, bitmap) ->
        writer.Byte 40; writeFloat writer dx; writeFloat writer dy; writeFloat writer dw; writeFloat writer dh
        writeFloat writer sx; writeFloat writer sy; writeFloat writer sw; writeFloat writer sh; writeImage writer imageHandle bitmap
    | DrawBoxShadow(x, y, w, h, ox, oy, blur, spread, color, inset, radius) ->
        writer.Byte 41; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
        writeFloat writer ox; writeFloat writer oy; writeFloat writer blur; writeFloat writer spread
        writeColor writer color; writeBool writer inset; writeRadius writer radius
    | DrawTextShadow(text, x, y, ox, oy, blur, color) ->
        writer.Byte 42; writeString writer text; writeFloat writer x; writeFloat writer y
        writeFloat writer ox; writeFloat writer oy; writeFloat writer blur; writeColor writer color
    | DrawTextShadowGlyphs(ids, positions, face, size, weight, italic, ox, oy, blur, color) ->
        writer.Byte 43; writeGlyphData writer ids positions face size weight italic
        writeFloat writer ox; writeFloat writer oy; writeFloat writer blur; writeColor writer color
    | FillLinearGradient(x, y, w, h, angle, stops, radius, repeating) ->
        writer.Byte 44; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h; writeFloat writer angle
        writeStops writer stops; writeRadius writer radius; writeBool writer repeating
    | FillRadialGradient(x, y, w, h, cx, cy, rx, ry, stops, radius, repeating) ->
        writer.Byte 45; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
        writeFloat writer cx; writeFloat writer cy; writeFloat writer rx; writeFloat writer ry
        writeStops writer stops; writeRadius writer radius; writeBool writer repeating
    | FillConicGradient(x, y, w, h, angle, atX, atY, stops, radius, repeating) ->
        writer.Byte 46; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
        writeFloat writer angle; writeFloat writer atX; writeFloat writer atY
        writeStops writer stops; writeRadius writer radius; writeBool writer repeating
    | SaveLayerWithFilters(x, y, w, h, filters) ->
        writer.Byte 47; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
        writeInt writer filters.Length
        let mutable cur = filters
        while not cur.IsEmpty do
            writeFilter writer cur.Head
            cur <- cur.Tail
    | ApplyBackdropFilter(x, y, w, h, radius, filters) ->
        writer.Byte 57; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h; writeRadius writer radius
        writeInt writer filters.Length
        let mutable cur = filters
        while not cur.IsEmpty do
            writeFilter writer cur.Head
            cur <- cur.Tail
    | SaveLayerWithBlur radius -> writer.Byte 48; writeFloat writer radius
    | FillPathWithPattern(path, rule, ops, width, height) ->
        writer.Byte 49; writeString writer path; writeRule writer rule
        writeInt writer ops.Length
        let mutable cur = ops
        while not cur.IsEmpty do
            writeOp writer imageHandle cur.Head
            cur <- cur.Tail
        writeFloat writer width; writeFloat writer height
    | RestoreLayer -> writer.Byte 50
    | SaveClipPathUnion paths ->
        writer.Byte 51
        writeInt writer paths.Length
        let mutable cur = paths
        while not cur.IsEmpty do
            let p: ClipFigure = cur.Head
            let a, b, c, d, e, g = p.Matrix
            writeString writer p.PathData; writeRule writer p.Rule
            writeFloat writer a; writeFloat writer b; writeFloat writer c
            writeFloat writer d; writeFloat writer e; writeFloat writer g
            cur <- cur.Tail
    | TranslateViewportFixed -> writer.Byte 52
    | TranslateViewportSticky(baseX, baseY, boxW, boxH, left, right, top, bottom, cb, portX, portY, portW, portH) ->
        writer.Byte 53
        writeFloat writer baseX; writeFloat writer baseY; writeFloat writer boxW; writeFloat writer boxH
        writeRadius writer left; writeRadius writer right
        writeRadius writer top; writeRadius writer bottom
        match cb with
        | None -> writeBool writer false
        | Some (cbX, cbY, cbW, cbH) ->
            writeBool writer true; writeFloat writer cbX; writeFloat writer cbY; writeFloat writer cbW; writeFloat writer cbH
        writeFloat writer portX; writeFloat writer portY; writeFloat writer portW; writeFloat writer portH
    | SaveMask ops ->
        writer.Byte 54
        writeInt writer ops.Length
        let mutable cur = ops
        while not cur.IsEmpty do
            writeOp writer imageHandle cur.Head
            cur <- cur.Tail
    | SaveMaskLuminance ops ->
        writer.Byte 56
        writeInt writer ops.Length
        let mutable cur = ops
        while not cur.IsEmpty do
            writeOp writer imageHandle cur.Head
            cur <- cur.Tail
    | SaveBlendMode mode ->
        writer.Byte 55; writeString writer mode
    | DamagePatch(x, y, w, h, bg, ops) ->
        writer.Byte 58; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h; writeColor writer bg
        writeInt writer ops.Length
        let mutable cur = ops
        while not cur.IsEmpty do
            writeOp writer imageHandle cur.Head
            cur <- cur.Tail

let rec private readOp reader resolveImage depth =
    match byteFrom reader with
    | 0 -> Save
    | 1 -> Restore
    | 2 -> Translate(readFloat reader, readFloat reader)
    | 3 -> Rotate(readFloat reader)
    | 4 -> Scale(readFloat reader, readFloat reader)
    | 5 -> Skew(readFloat reader, readFloat reader)
    | 6 -> ConcatMatrix(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader)
    | 7 -> SetFillColor(readColor reader)
    | 8 -> SetStrokeColor(readColor reader)
    | 9 -> SetLineWidth(readFloat reader)
    | 10 -> SetStrokeCap(readString reader)
    | 11 -> SetStrokeJoin(readString reader)
    | 12 -> SetStrokeDashArray(readList reader 8 (fun () -> readFloat reader), readFloat reader)
    | 13 -> SetOpacity(readFloat reader)
    | 14 -> SaveClip(readFloat reader, readFloat reader, readFloat reader, readFloat reader)
    | 15 -> SaveClipPath(readString reader)
    | 16 -> RestoreClip
    | 17 -> FillRect(readFloat reader, readFloat reader, readFloat reader, readFloat reader)
    | 18 -> StrokeRect(readFloat reader, readFloat reader, readFloat reader, readFloat reader)
    | 19 -> FillRoundRect(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader)
    | 20 -> FillRoundRectPerCorner(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader)
    | 21 -> StrokeRoundRect(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader)
    | 22 -> DrawLine(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readStyle reader)
    | 23 -> FillCircle(readFloat reader, readFloat reader, readFloat reader)
    | 24 -> StrokeCircle(readFloat reader, readFloat reader, readFloat reader)
    | 25 -> FillEllipse(readFloat reader, readFloat reader, readFloat reader, readFloat reader)
    | 26 -> StrokeEllipse(readFloat reader, readFloat reader, readFloat reader, readFloat reader)
    | 27 -> FillPolygon(readPoints reader)
    | 28 -> StrokePolygon(readPoints reader)
    | 29 -> StrokePolyline(readPoints reader)
    | 30 -> FillPath(readString reader, readRule reader)
    | 31 -> FillPathWithLinearGradient(readString reader, readRule reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readStops reader, readBool reader)
    | 32 -> FillPathWithRadialGradient(readString reader, readRule reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readStops reader, readBool reader)
    | 33 -> FillPathWithConicGradient(readString reader, readRule reader, readFloat reader, readFloat reader, readFloat reader, readStops reader, readBool reader)
    | 34 -> StrokePath(readString reader)
    | 35 -> FillText(readString reader, readFloat reader, readFloat reader)
    | 36 ->
        let ids, positions, face, size, weight, italic = readGlyphData reader
        DrawGlyphs(ids, positions, face, size, weight, italic, readString reader)
    | 59 ->
        let ids, positions, face, size, weight, italic = readGlyphDataSharedY reader
        DrawGlyphs(ids, positions, face, size, weight, italic, readString reader)
    | 37 -> SetFont(readFamilies reader, readFloat reader, readInt reader, readBool reader)
    | 38 -> DrawImage(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readImage reader resolveImage)
    | 39 -> DrawImageNearest(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readImage reader resolveImage)
    | 40 -> DrawImageRegion(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readImage reader resolveImage)
    | 41 -> DrawBoxShadow(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readColor reader, readBool reader, readRadius reader)
    | 42 -> DrawTextShadow(readString reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readColor reader)
    | 43 ->
        let ids, positions, face, size, weight, italic = readGlyphData reader
        DrawTextShadowGlyphs(ids, positions, face, size, weight, italic, readFloat reader, readFloat reader, readFloat reader, readColor reader)
    | 44 -> FillLinearGradient(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readStops reader, readRadius reader, readBool reader)
    | 45 -> FillRadialGradient(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readStops reader, readRadius reader, readBool reader)
    | 46 -> FillConicGradient(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readStops reader, readRadius reader, readBool reader)
    | 47 -> SaveLayerWithFilters(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readList reader 9 (fun () -> readFilter reader))
    | 57 -> ApplyBackdropFilter(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readRadius reader, readList reader 9 (fun () -> readFilter reader))
    | 48 -> SaveLayerWithBlur(readFloat reader)
    | 49 ->
        if depth >= 128 then failwith "Wire pattern nesting limit exceeded"
        FillPathWithPattern(readString reader, readRule reader, readList reader 1 (fun () -> readOp reader resolveImage (depth + 1)), readFloat reader, readFloat reader)
    | 50 -> RestoreLayer
    | 51 ->
        SaveClipPathUnion (readList reader 53 (fun () ->
            let data = readString reader
            let fill = readRule reader
            { PathData = data; Rule = fill; Matrix = readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader, readFloat reader }))
    | 52 -> TranslateViewportFixed
    | 53 ->
        let baseX = readFloat reader
        let baseY = readFloat reader
        let boxW = readFloat reader
        let boxH = readFloat reader
        let left = readRadius reader
        let right = readRadius reader
        let top = readRadius reader
        let bottom = readRadius reader
        let cb = if readBool reader then Some (readFloat reader, readFloat reader, readFloat reader, readFloat reader) else None
        let portX = readFloat reader
        let portY = readFloat reader
        let portW = readFloat reader
        let portH = readFloat reader
        TranslateViewportSticky(baseX, baseY, boxW, boxH, left, right, top, bottom, cb, portX, portY, portW, portH)
    | 54 ->
        if depth >= 128 then failwith "Wire mask nesting limit exceeded"
        SaveMask (readList reader 1 (fun () -> readOp reader resolveImage (depth + 1)))
    | 55 ->
        SaveBlendMode (readString reader)
    | 56 ->
        if depth >= 128 then failwith "Wire mask nesting limit exceeded"
        SaveMaskLuminance (readList reader 1 (fun () -> readOp reader resolveImage (depth + 1)))
    | 58 ->
        if depth >= 128 then failwith "Wire patch nesting limit exceeded"
        DamagePatch(readFloat reader, readFloat reader, readFloat reader, readFloat reader, readColor reader, readList reader 1 (fun () -> readOp reader resolveImage (depth + 1)))
    | _ -> failwith "Invalid draw operation tag"

let writeDrawOps (writer: Writer) (imageHandle: obj -> int) (ops: DrawOp list) =
    writeInt writer ops.Length
    let mutable cur = ops
    while not cur.IsEmpty do
        writeOp writer imageHandle cur.Head
        cur <- cur.Tail

let readDrawOps (reader: Reader) (resolveImage: int -> obj) : DrawOp list =
    readList reader 1 (fun () -> readOp reader resolveImage 0)

// ============================================================================
// Phase 2: Dual-compiled VM-safe CmdBufBuilder (flat 8B-aligned CmdStream +
// 5 side-tables: Strings, Paths, Glyphs, Aux). Zero dependency on Pipe.fs.
// ============================================================================

/// Resizable little-endian byte buffer using only plain byte[] + Array.blit.
/// Safe for both .NET host and RBT VM compilation.
type GrowByteBuf =
    { mutable Data: byte[]
      mutable Len: int }

let createGrowByteBuf (initialCapacity: int) : GrowByteBuf =
    let cap = if initialCapacity < 64 then 64 else initialCapacity
    { Data = Array.zeroCreate<byte> cap; Len = 0 }

let private ensureGrowCap (buf: GrowByteBuf) (extra: int) =
    let needed = buf.Len + extra
    if needed < 0 then failwith "CmdBuf capacity overflow"
    if needed > buf.Data.Length then
        let mutable next = if buf.Data.Length < 64 then 64 else buf.Data.Length
        while next < needed do
            if next > 0x3FFFFFFF then next <- needed
            else next <- next * 2
        let grown : byte[] = Array.zeroCreate next
        if buf.Len > 0 then Array.blit buf.Data 0 grown 0 buf.Len
        buf.Data <- grown

let private alignGrowUp (buf: GrowByteBuf) (alignment: int) =
    let mask = alignment - 1
    let aligned = (buf.Len + mask) &&& (~~~mask)
    let pad = aligned - buf.Len
    if pad > 0 then
        ensureGrowCap buf pad
        let mutable i = buf.Len
        while i < aligned do
            buf.Data.[i] <- 0uy
            i <- i + 1
        buf.Len <- aligned

let private putU8At (data: byte[]) (off: int) (v: int) =
    data.[off] <- byte (v &&& 255)

let private putI32At (data: byte[]) (off: int) (v: int) =
    data.[off] <- byte (v &&& 255)
    data.[off + 1] <- byte ((v >>> 8) &&& 255)
    data.[off + 2] <- byte ((v >>> 16) &&& 255)
    data.[off + 3] <- byte ((v >>> 24) &&& 255)

let private putU32At (data: byte[]) (off: int) (v: uint32) =
    data.[off] <- byte (v &&& 255u)
    data.[off + 1] <- byte ((v >>> 8) &&& 255u)
    data.[off + 2] <- byte ((v >>> 16) &&& 255u)
    data.[off + 3] <- byte ((v >>> 24) &&& 255u)

let private putI64At (data: byte[]) (off: int) (v: int64) =
    data.[off] <- byte (v &&& 255L)
    data.[off + 1] <- byte ((v >>> 8) &&& 255L)
    data.[off + 2] <- byte ((v >>> 16) &&& 255L)
    data.[off + 3] <- byte ((v >>> 24) &&& 255L)
    data.[off + 4] <- byte ((v >>> 32) &&& 255L)
    data.[off + 5] <- byte ((v >>> 40) &&& 255L)
    data.[off + 6] <- byte ((v >>> 48) &&& 255L)
    data.[off + 7] <- byte ((v >>> 56) &&& 255L)

let private putF64At (data: byte[]) (off: int) (v: float) =
    putI64At data off (System.BitConverter.DoubleToInt64Bits v)

let private packColorRgba (c: Color) : uint32 =
    uint32 c.R ||| (uint32 c.G <<< 8) ||| (uint32 c.B <<< 16) ||| (uint32 c.A <<< 24)

let private styleTag style =
    match style with Solid -> 0 | Dashed -> 1 | Dotted -> 2 | Double -> 3 | Wavy -> 4

let private ruleTag rule =
    match rule with NonZero -> 0 | EvenOdd -> 1

let private filterTag value =
    match value with
    | FilterGrayscale v -> 0, v | FilterSepia v -> 1, v
    | FilterBrightness v -> 2, v | FilterContrast v -> 3, v
    | FilterSaturate v -> 4, v | FilterInvert v -> 5, v
    | FilterOpacity v -> 6, v | FilterBlur v -> 7, v
    | FilterHueRotate v -> 8, v

/// Slot metadata written into the 128-byte "DSL1" slot header.
type CmdBufSlotMeta =
    { SlotGen: int64
      FrameId: int64
      BaseFrameId: int64
      Flags: int
      RootOpCount: int
      ContentWidth: float
      ContentHeight: float
      ScrollbarWidth: float
      Background: Color
      ScrollbarThumb: Color
      ScrollbarTrack: Color
      FiniteAnimRemainingMs: int
      Title: string
      DirtyRect: (float * float * float * float) option }

/// Builds a flat 8-byte-aligned "DSL1" command buffer with 5 side-tables.
/// VM-safe: uses plain arrays and 1-arg Dictionary.TryGetValue (no Span/byref).
type CmdBufBuilder =
    { Cmd: GrowByteBuf
      Str: GrowByteBuf
      Path: GrowByteBuf
      Glyph: GrowByteBuf
      Aux: GrowByteBuf
      StrIntern: System.Collections.Generic.Dictionary<string, int>
      PathIntern: System.Collections.Generic.Dictionary<string, int>
      mutable RootOpCount: int
      mutable HasScrollLayers: bool
      mutable HasImages: bool }

let createCmdBufBuilder () : CmdBufBuilder =
    { Cmd = createGrowByteBuf 4096
      Str = createGrowByteBuf 1024
      Path = createGrowByteBuf 1024
      Glyph = createGrowByteBuf 2048
      Aux = createGrowByteBuf 2048
      StrIntern = System.Collections.Generic.Dictionary<string, int>()
      PathIntern = System.Collections.Generic.Dictionary<string, int>()
      RootOpCount = 0
      HasScrollLayers = false
      HasImages = false }

let resetCmdBufBuilder (b: CmdBufBuilder) =
    b.Cmd.Len <- 0
    b.Str.Len <- 0
    b.Path.Len <- 0
    b.Glyph.Len <- 0
    b.Aux.Len <- 0
    b.StrIntern.Clear()
    b.PathIntern.Clear()
    b.RootOpCount <- 0
    b.HasScrollLayers <- false
    b.HasImages <- false

let private internUtf16 (target: GrowByteBuf) (intern: System.Collections.Generic.Dictionary<string, int>) (s: string) : int =
    if isNull s || s.Length = 0 then CmdBufInvalidOff
    else
        match intern.TryGetValue s with
        | true, existing -> existing
        | _ ->
            alignGrowUp target 4
            let off = target.Len
            let charCount = s.Length
            let rawBytes = 4 + charCount * 2
            let paddedBytes = (rawBytes + 3) &&& (~~~3)
            ensureGrowCap target paddedBytes
            putI32At target.Data off charCount
            let mutable i = 0
            let mutable pos = off + 4
            while i < charCount do
                let u = int s.[i]
                target.Data.[pos] <- byte (u &&& 255)
                target.Data.[pos + 1] <- byte ((u >>> 8) &&& 255)
                pos <- pos + 2
                i <- i + 1
            while pos < off + paddedBytes do
                target.Data.[pos] <- 0uy
                pos <- pos + 1
            target.Len <- off + paddedBytes
            if intern.Count < 4096 then
                intern.[s] <- off
            off

let addCmdBufString (b: CmdBufBuilder) (s: string) : int =
    internUtf16 b.Str b.StrIntern s

let addCmdBufPath (b: CmdBufBuilder) (pathData: string) : int =
    internUtf16 b.Path b.PathIntern pathData

let private addCmdBufGlyphs (b: CmdBufBuilder) (ids: uint16[]) (positions: (float * float)[]) (fallbackOff: int) : int =
    let count = if ids.Length < positions.Length then ids.Length else positions.Length
    alignGrowUp b.Glyph 8
    let off = b.Glyph.Len
    let idEnd = 8 + count * 2
    let posStart = (idEnd + 7) &&& (~~~7)
    let totalBytes = posStart + count * 16
    ensureGrowCap b.Glyph totalBytes
    let data = b.Glyph.Data
    putI32At data off count
    putI32At data (off + 4) fallbackOff
    let mutable i = 0
    let mutable p = off + 8
    while i < count do
        let g = int ids.[i]
        data.[p] <- byte (g &&& 255)
        data.[p + 1] <- byte ((g >>> 8) &&& 255)
        p <- p + 2
        i <- i + 1
    while p < off + posStart do
        data.[p] <- 0uy
        p <- p + 1
    let mutable j = 0
    let mutable pp = off + posStart
    let mutable lastPy = System.Double.NaN
    let mutable lastPyBits = 0L
    while j < count do
        let (px, py) = positions.[j]
        putF64At data pp px
        if py <> 0.0 && py = lastPy then
            putI64At data (pp + 8) lastPyBits
        else
            let by = System.BitConverter.DoubleToInt64Bits py
            if py <> 0.0 then
                lastPy <- py
                lastPyBits <- by
            putI64At data (pp + 8) by
        pp <- pp + 16
        j <- j + 1
    b.Glyph.Len <- off + totalBytes
    off

let private addCmdBufStops (b: CmdBufBuilder) (stops: (float * Color) list) : int * int =
    let count = stops.Length
    if count = 0 then CmdBufInvalidOff, 0
    else
        alignGrowUp b.Aux 8
        let off = b.Aux.Len
        ensureGrowCap b.Aux (count * 16)
        let data = b.Aux.Data
        let mutable pos = off
        let mutable cur = stops
        while not cur.IsEmpty do
            let (stopOffset, stopColor) = cur.Head
            putF64At data pos stopOffset
            putU32At data (pos + 8) (packColorRgba stopColor)
            putU32At data (pos + 12) 0u
            pos <- pos + 16
            cur <- cur.Tail
        b.Aux.Len <- pos
        off, count

let private addCmdBufFloats (b: CmdBufBuilder) (values: float list) : int * int =
    let count = values.Length
    if count = 0 then CmdBufInvalidOff, 0
    else
        alignGrowUp b.Aux 8
        let off = b.Aux.Len
        ensureGrowCap b.Aux (count * 8)
        let data = b.Aux.Data
        let mutable pos = off
        let mutable cur = values
        while not cur.IsEmpty do
            putF64At data pos cur.Head
            pos <- pos + 8
            cur <- cur.Tail
        b.Aux.Len <- pos
        off, count

let private addCmdBufPoints (b: CmdBufBuilder) (points: (float * float) list) : int * int =
    let count = points.Length
    if count = 0 then CmdBufInvalidOff, 0
    else
        alignGrowUp b.Aux 8
        let off = b.Aux.Len
        ensureGrowCap b.Aux (count * 16)
        let data = b.Aux.Data
        let mutable pos = off
        let mutable cur = points
        while not cur.IsEmpty do
            let (px, py) = cur.Head
            putF64At data pos px
            putF64At data (pos + 8) py
            pos <- pos + 16
            cur <- cur.Tail
        b.Aux.Len <- pos
        off, count

let private addCmdBufFilters (b: CmdBufBuilder) (filters: Filter list) : int * int =
    let count = filters.Length
    if count = 0 then CmdBufInvalidOff, 0
    else
        alignGrowUp b.Aux 8
        let off = b.Aux.Len
        ensureGrowCap b.Aux (count * 16)
        let data = b.Aux.Data
        let mutable pos = off
        let mutable cur = filters
        while not cur.IsEmpty do
            let tag, v = filterTag cur.Head
            putU8At data pos tag
            data.[pos + 1] <- 0uy; data.[pos + 2] <- 0uy; data.[pos + 3] <- 0uy
            data.[pos + 4] <- 0uy; data.[pos + 5] <- 0uy; data.[pos + 6] <- 0uy; data.[pos + 7] <- 0uy
            putF64At data (pos + 8) v
            pos <- pos + 16
            cur <- cur.Tail
        b.Aux.Len <- pos
        off, count

let private addCmdBufFamilies (b: CmdBufBuilder) (families: string list) : int * int =
    let count = families.Length
    if count = 0 then CmdBufInvalidOff, 0
    else
        let paddedCount = (count + 1) &&& (~~~1)
        alignGrowUp b.Aux 8
        let off = b.Aux.Len
        ensureGrowCap b.Aux (paddedCount * 4)
        let data = b.Aux.Data
        let mutable pos = off
        let mutable cur = families
        while not cur.IsEmpty do
            putI32At data pos (addCmdBufString b cur.Head)
            pos <- pos + 4
            cur <- cur.Tail
        if paddedCount > count then
            putI32At data pos 0
            pos <- pos + 4
        b.Aux.Len <- pos
        off, count

let private addCmdBufClipFigures (b: CmdBufBuilder) (figures: ClipFigure list) : int * int =
    let count = figures.Length
    if count = 0 then CmdBufInvalidOff, 0
    else
        alignGrowUp b.Aux 8
        let off = b.Aux.Len
        ensureGrowCap b.Aux (count * 56)
        let data = b.Aux.Data
        let mutable pos = off
        let mutable cur = figures
        while not cur.IsEmpty do
            let fig = cur.Head
            let pathOff = addCmdBufPath b fig.PathData
            let a, bM, c, d, e, g = fig.Matrix
            putI32At data pos pathOff
            putI32At data (pos + 4) (ruleTag fig.Rule)
            putF64At data (pos + 8) a
            putF64At data (pos + 16) bM
            putF64At data (pos + 24) c
            putF64At data (pos + 32) d
            putF64At data (pos + 40) e
            putF64At data (pos + 48) g
            pos <- pos + 56
            cur <- cur.Tail
        b.Aux.Len <- pos
        off, count

let addCmdBufDirtyRect (b: CmdBufBuilder) (x: float) (y: float) (w: float) (h: float) : int =
    alignGrowUp b.Aux 8
    let off = b.Aux.Len
    ensureGrowCap b.Aux 32
    let data = b.Aux.Data
    putF64At data off x
    putF64At data (off + 8) y
    putF64At data (off + 16) w
    putF64At data (off + 24) h
    b.Aux.Len <- off + 32
    off

let private beginCmd (b: CmdBufBuilder) (opCode: int) (flags: int) (auxCount: int) (payloadLen: int) : int =
    let paddedLen = (payloadLen + 7) &&& (~~~7)
    alignGrowUp b.Cmd 8
    let hdrOff = b.Cmd.Len
    ensureGrowCap b.Cmd (8 + paddedLen)
    let data = b.Cmd.Data
    putU8At data hdrOff opCode
    putU8At data (hdrOff + 1) flags
    let clampedAux = if auxCount > 65535 then 65535 else auxCount
    data.[hdrOff + 2] <- byte (clampedAux &&& 255)
    data.[hdrOff + 3] <- byte ((clampedAux >>> 8) &&& 255)
    putI32At data (hdrOff + 4) paddedLen
    let pOff = hdrOff + 8
    if paddedLen > payloadLen then
        let mutable z = pOff + payloadLen
        let stop = pOff + paddedLen
        while z < stop do
            data.[z] <- 0uy
            z <- z + 1
    b.Cmd.Len <- pOff + paddedLen
    pOff

let private patchCmdByteLen (b: CmdBufBuilder) (hdrOff: int) =
    let payloadLen = b.Cmd.Len - (hdrOff + 8)
    putI32At b.Cmd.Data (hdrOff + 4) payloadLen

let rec writeDrawOpToCmdBuf (b: CmdBufBuilder) (imageHandle: obj -> int) (op: DrawOp) =
    match op with
    | Save -> beginCmd b 0 0 0 0 |> ignore
    | Restore -> beginCmd b 1 0 0 0 |> ignore
    | Translate (x, y) ->
        let p = beginCmd b 2 0 0 16
        putF64At b.Cmd.Data p x
        putF64At b.Cmd.Data (p + 8) y
    | Rotate degrees ->
        let p = beginCmd b 3 0 0 8
        putF64At b.Cmd.Data p degrees
    | Scale (x, y) ->
        let p = beginCmd b 4 0 0 16
        putF64At b.Cmd.Data p x
        putF64At b.Cmd.Data (p + 8) y
    | Skew (x, y) ->
        let p = beginCmd b 5 0 0 16
        putF64At b.Cmd.Data p x
        putF64At b.Cmd.Data (p + 8) y
    | ConcatMatrix (a, bM, c, d, e, g) ->
        let p = beginCmd b 6 0 0 48
        let data = b.Cmd.Data
        putF64At data p a; putF64At data (p + 8) bM; putF64At data (p + 16) c
        putF64At data (p + 24) d; putF64At data (p + 32) e; putF64At data (p + 40) g
    | SetFillColor c ->
        let p = beginCmd b 7 0 0 8
        putU32At b.Cmd.Data p (packColorRgba c)
        putU32At b.Cmd.Data (p + 4) 0u
    | SetStrokeColor c ->
        let p = beginCmd b 8 0 0 8
        putU32At b.Cmd.Data p (packColorRgba c)
        putU32At b.Cmd.Data (p + 4) 0u
    | SetLineWidth w ->
        let p = beginCmd b 9 0 0 8
        putF64At b.Cmd.Data p w
    | SetStrokeCap cap ->
        let sOff = addCmdBufString b cap
        let p = beginCmd b 10 0 0 8
        putI32At b.Cmd.Data p sOff
        putI32At b.Cmd.Data (p + 4) 0
    | SetStrokeJoin join ->
        let sOff = addCmdBufString b join
        let p = beginCmd b 11 0 0 8
        putI32At b.Cmd.Data p sOff
        putI32At b.Cmd.Data (p + 4) 0
    | SetStrokeDashArray (pattern, offset) ->
        let auxOff, count = addCmdBufFloats b pattern
        let p = beginCmd b 12 0 count 16
        putF64At b.Cmd.Data p offset
        putI32At b.Cmd.Data (p + 8) auxOff
        putI32At b.Cmd.Data (p + 12) count
    | SetOpacity opacity ->
        let p = beginCmd b 13 0 0 8
        putF64At b.Cmd.Data p opacity
    | SaveClip (x, y, w, h) ->
        let p = beginCmd b 14 0 0 32
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
    | SaveClipPath pathData ->
        let pOff = addCmdBufPath b pathData
        let p = beginCmd b 15 0 0 8
        putI32At b.Cmd.Data p pOff
        putI32At b.Cmd.Data (p + 4) 0
    | RestoreClip -> beginCmd b 16 0 0 0 |> ignore
    | FillRect (x, y, w, h) ->
        let p = beginCmd b 17 0 0 32
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
    | StrokeRect (x, y, w, h) ->
        let p = beginCmd b 18 0 0 32
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
    | FillRoundRect (x, y, w, h, r) ->
        let p = beginCmd b 19 0 0 40
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h; putF64At data (p + 32) r
    | FillRoundRectPerCorner (x, y, w, h, tl, tr, br, bl) ->
        let p = beginCmd b 20 0 0 64
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
        putF64At data (p + 32) tl; putF64At data (p + 40) tr; putF64At data (p + 48) br; putF64At data (p + 56) bl
    | StrokeRoundRect (x, y, w, h, r) ->
        let p = beginCmd b 21 0 0 40
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h; putF64At data (p + 32) r
    | DrawLine (x1, y1, x2, y2, style) ->
        let p = beginCmd b 22 (styleTag style) 0 32
        let data = b.Cmd.Data
        putF64At data p x1; putF64At data (p + 8) y1; putF64At data (p + 16) x2; putF64At data (p + 24) y2
    | FillCircle (x, y, r) ->
        let p = beginCmd b 23 0 0 24
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) r
    | StrokeCircle (x, y, r) ->
        let p = beginCmd b 24 0 0 24
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) r
    | FillEllipse (cx, cy, rx, ry) ->
        let p = beginCmd b 25 0 0 32
        let data = b.Cmd.Data
        putF64At data p cx; putF64At data (p + 8) cy; putF64At data (p + 16) rx; putF64At data (p + 24) ry
    | StrokeEllipse (cx, cy, rx, ry) ->
        let p = beginCmd b 26 0 0 32
        let data = b.Cmd.Data
        putF64At data p cx; putF64At data (p + 8) cy; putF64At data (p + 16) rx; putF64At data (p + 24) ry
    | FillPolygon pts ->
        let auxOff, count = addCmdBufPoints b pts
        let p = beginCmd b 27 0 count 8
        putI32At b.Cmd.Data p auxOff
        putI32At b.Cmd.Data (p + 4) count
    | StrokePolygon pts ->
        let auxOff, count = addCmdBufPoints b pts
        let p = beginCmd b 28 0 count 8
        putI32At b.Cmd.Data p auxOff
        putI32At b.Cmd.Data (p + 4) count
    | StrokePolyline pts ->
        let auxOff, count = addCmdBufPoints b pts
        let p = beginCmd b 29 0 count 8
        putI32At b.Cmd.Data p auxOff
        putI32At b.Cmd.Data (p + 4) count
    | FillPath (pathData, rule) ->
        let pOff = addCmdBufPath b pathData
        let p = beginCmd b 30 (ruleTag rule) 0 8
        putI32At b.Cmd.Data p pOff
        putI32At b.Cmd.Data (p + 4) 0
    | FillPathWithLinearGradient (pathData, rule, x1, y1, x2, y2, stops, repeating) ->
        let pOff = addCmdBufPath b pathData
        let stopsOff, stopCount = addCmdBufStops b stops
        let flags = ruleTag rule ||| (if repeating then 2 else 0)
        let p = beginCmd b 31 flags stopCount 48
        let data = b.Cmd.Data
        putF64At data p x1; putF64At data (p + 8) y1; putF64At data (p + 16) x2; putF64At data (p + 24) y2
        putI32At data (p + 32) pOff; putI32At data (p + 36) stopsOff; putI32At data (p + 40) stopCount; putI32At data (p + 44) 0
    | FillPathWithRadialGradient (pathData, rule, cx, cy, r, fx, fy, stops, repeating) ->
        let pOff = addCmdBufPath b pathData
        let stopsOff, stopCount = addCmdBufStops b stops
        let flags = ruleTag rule ||| (if repeating then 2 else 0)
        let p = beginCmd b 32 flags stopCount 56
        let data = b.Cmd.Data
        putF64At data p cx; putF64At data (p + 8) cy; putF64At data (p + 16) r; putF64At data (p + 24) fx; putF64At data (p + 32) fy
        putI32At data (p + 40) pOff; putI32At data (p + 44) stopsOff; putI32At data (p + 48) stopCount; putI32At data (p + 52) 0
    | FillPathWithConicGradient (pathData, rule, angle, cx, cy, stops, repeating) ->
        let pOff = addCmdBufPath b pathData
        let stopsOff, stopCount = addCmdBufStops b stops
        let flags = ruleTag rule ||| (if repeating then 2 else 0)
        let p = beginCmd b 33 flags stopCount 40
        let data = b.Cmd.Data
        putF64At data p angle; putF64At data (p + 8) cx; putF64At data (p + 16) cy
        putI32At data (p + 24) pOff; putI32At data (p + 28) stopsOff; putI32At data (p + 32) stopCount; putI32At data (p + 36) 0
    | StrokePath pathData ->
        let pOff = addCmdBufPath b pathData
        let p = beginCmd b 34 0 0 8
        putI32At b.Cmd.Data p pOff
        putI32At b.Cmd.Data (p + 4) 0
    | FillText (text, x, y) ->
        let sOff = addCmdBufString b text
        let p = beginCmd b 35 0 0 24
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y
        putI32At data (p + 16) sOff; putI32At data (p + 20) 0
    | DrawGlyphs (ids, positions, face, size, weight, italic, fallback) ->
        let fbOff = addCmdBufString b fallback
        let gOff = addCmdBufGlyphs b ids positions fbOff
        let flags = if italic then 1 else 0
        let count = if ids.Length < positions.Length then ids.Length else positions.Length
        let p = beginCmd b 36 flags count 24
        let data = b.Cmd.Data
        putF64At data p size
        putI32At data (p + 8) gOff; putI32At data (p + 12) face; putI32At data (p + 16) weight; putI32At data (p + 20) fbOff
    | SetFont (families, size, weight, italic) ->
        let famOff, famCount = addCmdBufFamilies b families
        let flags = if italic then 1 else 0
        let p = beginCmd b 37 flags famCount 24
        let data = b.Cmd.Data
        putF64At data p size
        putI32At data (p + 8) weight; putI32At data (p + 12) famOff; putI32At data (p + 16) famCount; putI32At data (p + 20) 0
    | DrawImage (x, y, w, h, bmp) ->
        b.HasImages <- true
        let handle = imageHandle bmp.Pixels
        let p = beginCmd b 38 0 0 48
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
        putI32At data (p + 32) bmp.W; putI32At data (p + 36) bmp.H; putI32At data (p + 40) handle; putI32At data (p + 44) 0
    | DrawImageNearest (x, y, w, h, bmp) ->
        b.HasImages <- true
        let handle = imageHandle bmp.Pixels
        let p = beginCmd b 39 0 0 48
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
        putI32At data (p + 32) bmp.W; putI32At data (p + 36) bmp.H; putI32At data (p + 40) handle; putI32At data (p + 44) 0
    | DrawImageRegion (dx, dy, dw, dh, sx, sy, sw, sh, bmp) ->
        b.HasImages <- true
        let handle = imageHandle bmp.Pixels
        let p = beginCmd b 40 0 0 80
        let data = b.Cmd.Data
        putF64At data p dx; putF64At data (p + 8) dy; putF64At data (p + 16) dw; putF64At data (p + 24) dh
        putF64At data (p + 32) sx; putF64At data (p + 40) sy; putF64At data (p + 48) sw; putF64At data (p + 56) sh
        putI32At data (p + 64) bmp.W; putI32At data (p + 68) bmp.H; putI32At data (p + 72) handle; putI32At data (p + 76) 0
    | DrawBoxShadow (x, y, w, h, ox, oy, blur, spread, color, inset, radius) ->
        let hasR, rv = match radius with Some v -> true, v | None -> false, 0.0
        let flags = (if inset then 1 else 0) ||| (if hasR then 2 else 0)
        let p = beginCmd b 41 flags 0 80
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
        putF64At data (p + 32) ox; putF64At data (p + 40) oy; putF64At data (p + 48) blur; putF64At data (p + 56) spread
        putF64At data (p + 64) rv; putU32At data (p + 72) (packColorRgba color); putU32At data (p + 76) 0u
    | DrawTextShadow (text, x, y, ox, oy, blur, color) ->
        let sOff = addCmdBufString b text
        let p = beginCmd b 42 0 0 48
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) ox; putF64At data (p + 24) oy; putF64At data (p + 32) blur
        putI32At data (p + 40) sOff; putU32At data (p + 44) (packColorRgba color)
    | DrawTextShadowGlyphs (ids, positions, face, size, weight, italic, ox, oy, blur, color) ->
        let gOff = addCmdBufGlyphs b ids positions CmdBufInvalidOff
        let flags = if italic then 1 else 0
        let count = if ids.Length < positions.Length then ids.Length else positions.Length
        let p = beginCmd b 43 flags count 48
        let data = b.Cmd.Data
        putF64At data p size; putF64At data (p + 8) ox; putF64At data (p + 16) oy; putF64At data (p + 24) blur
        putI32At data (p + 32) gOff; putI32At data (p + 36) face; putI32At data (p + 40) weight; putU32At data (p + 44) (packColorRgba color)
    | FillLinearGradient (x, y, w, h, angle, stops, radius, repeating) ->
        let hasR, rv = match radius with Some v -> true, v | None -> false, 0.0
        let stopsOff, stopCount = addCmdBufStops b stops
        let flags = (if hasR then 1 else 0) ||| (if repeating then 2 else 0)
        let p = beginCmd b 44 flags stopCount 56
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
        putF64At data (p + 32) angle; putF64At data (p + 40) rv
        putI32At data (p + 48) stopsOff; putI32At data (p + 52) stopCount
    | FillRadialGradient (x, y, w, h, cx, cy, rx, ry, stops, radius, repeating) ->
        let hasR, rv = match radius with Some v -> true, v | None -> false, 0.0
        let stopsOff, stopCount = addCmdBufStops b stops
        let flags = (if hasR then 1 else 0) ||| (if repeating then 2 else 0)
        let p = beginCmd b 45 flags stopCount 80
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
        putF64At data (p + 32) cx; putF64At data (p + 40) cy; putF64At data (p + 48) rx; putF64At data (p + 56) ry
        putF64At data (p + 64) rv; putI32At data (p + 72) stopsOff; putI32At data (p + 76) stopCount
    | FillConicGradient (x, y, w, h, angle, atX, atY, stops, radius, repeating) ->
        let hasR, rv = match radius with Some v -> true, v | None -> false, 0.0
        let stopsOff, stopCount = addCmdBufStops b stops
        let flags = (if hasR then 1 else 0) ||| (if repeating then 2 else 0)
        let p = beginCmd b 46 flags stopCount 72
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
        putF64At data (p + 32) angle; putF64At data (p + 40) atX; putF64At data (p + 48) atY
        putF64At data (p + 56) rv; putI32At data (p + 64) stopsOff; putI32At data (p + 68) stopCount
    | SaveLayerWithFilters (x, y, w, h, filters) ->
        let auxOff, count = addCmdBufFilters b filters
        let p = beginCmd b 47 0 count 40
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
        putI32At data (p + 32) auxOff; putI32At data (p + 36) count
    | SaveLayerWithBlur radius ->
        let p = beginCmd b 48 0 0 8
        putF64At b.Cmd.Data p radius
    | FillPathWithPattern (pathData, rule, childOps, width, height) ->
        let pOff = addCmdBufPath b pathData
        let p = beginCmd b 49 (ruleTag rule) childOps.Length 24
        let hdrOff = p - 8
        putF64At b.Cmd.Data p width
        putF64At b.Cmd.Data (p + 8) height
        putI32At b.Cmd.Data (p + 16) pOff
        putI32At b.Cmd.Data (p + 20) childOps.Length
        let mutable cur = childOps
        while not cur.IsEmpty do
            writeDrawOpToCmdBuf b imageHandle cur.Head
            cur <- cur.Tail
        patchCmdByteLen b hdrOff
    | RestoreLayer -> beginCmd b 50 0 0 0 |> ignore
    | SaveClipPathUnion figures ->
        let auxOff, count = addCmdBufClipFigures b figures
        let p = beginCmd b 51 0 count 8
        putI32At b.Cmd.Data p auxOff
        putI32At b.Cmd.Data (p + 4) count
    | TranslateViewportFixed ->
        b.HasScrollLayers <- true
        beginCmd b 52 0 0 0 |> ignore
    | TranslateViewportSticky (baseX, baseY, boxW, boxH, leftOpt, rightOpt, topOpt, bottomOpt, cb, portX, portY, portW, portH) ->
        b.HasScrollLayers <- true
        let hasL, lv = match leftOpt with Some v -> true, v | None -> false, 0.0
        let hasR, rv = match rightOpt with Some v -> true, v | None -> false, 0.0
        let hasT, tv = match topOpt with Some v -> true, v | None -> false, 0.0
        let hasB, bv = match bottomOpt with Some v -> true, v | None -> false, 0.0
        let hasCb, cbx, cby, cbw, cbh =
            match cb with Some (cx, cy, cw, ch) -> true, cx, cy, cw, ch | None -> false, 0.0, 0.0, 0.0, 0.0
        let flags =
            (if hasL then 1 else 0) ||| (if hasR then 2 else 0) ||| (if hasT then 4 else 0)
            ||| (if hasB then 8 else 0) ||| (if hasCb then 16 else 0)
        let p = beginCmd b 53 flags 0 128
        let data = b.Cmd.Data
        putF64At data p baseX; putF64At data (p + 8) baseY; putF64At data (p + 16) boxW; putF64At data (p + 24) boxH
        putF64At data (p + 32) lv; putF64At data (p + 40) rv; putF64At data (p + 48) tv; putF64At data (p + 56) bv
        putF64At data (p + 64) cbx; putF64At data (p + 72) cby; putF64At data (p + 80) cbw; putF64At data (p + 88) cbh
        putF64At data (p + 96) portX; putF64At data (p + 104) portY; putF64At data (p + 112) portW; putF64At data (p + 120) portH
    | SaveMask childOps ->
        let p = beginCmd b 54 0 childOps.Length 8
        let hdrOff = p - 8
        putI32At b.Cmd.Data p childOps.Length
        putI32At b.Cmd.Data (p + 4) 0
        let mutable cur = childOps
        while not cur.IsEmpty do
            writeDrawOpToCmdBuf b imageHandle cur.Head
            cur <- cur.Tail
        patchCmdByteLen b hdrOff
    | SaveBlendMode mode ->
        let sOff = addCmdBufString b mode
        let p = beginCmd b 55 0 0 8
        putI32At b.Cmd.Data p sOff
        putI32At b.Cmd.Data (p + 4) 0
    | SaveMaskLuminance childOps ->
        let p = beginCmd b 56 0 childOps.Length 8
        let hdrOff = p - 8
        putI32At b.Cmd.Data p childOps.Length
        putI32At b.Cmd.Data (p + 4) 0
        let mutable cur = childOps
        while not cur.IsEmpty do
            writeDrawOpToCmdBuf b imageHandle cur.Head
            cur <- cur.Tail
        patchCmdByteLen b hdrOff
    | ApplyBackdropFilter (x, y, w, h, radius, filters) ->
        let hasR, rv = match radius with Some v -> true, v | None -> false, 0.0
        let auxOff, count = addCmdBufFilters b filters
        let flags = if hasR then 1 else 0
        let p = beginCmd b 57 flags count 48
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
        putF64At data (p + 32) rv; putI32At data (p + 40) auxOff; putI32At data (p + 44) count
    | DamagePatch (x, y, w, h, bg, childOps) ->
        let p = beginCmd b 58 0 childOps.Length 40
        let hdrOff = p - 8
        let data = b.Cmd.Data
        putF64At data p x; putF64At data (p + 8) y; putF64At data (p + 16) w; putF64At data (p + 24) h
        putU32At data (p + 32) (packColorRgba bg)
        putI32At data (p + 36) childOps.Length
        let mutable cur = childOps
        while not cur.IsEmpty do
            writeDrawOpToCmdBuf b imageHandle cur.Head
            cur <- cur.Tail
        patchCmdByteLen b hdrOff

let writeDrawOpsToCmdBuf (b: CmdBufBuilder) (imageHandle: obj -> int) (ops: DrawOp list) =
    let mutable cur = ops
    while not cur.IsEmpty do
        writeDrawOpToCmdBuf b imageHandle cur.Head
        b.RootOpCount <- b.RootOpCount + 1
        cur <- cur.Tail

/// Finalizes a "DSL1" slot into a single contiguous 8-byte-aligned byte[]
/// (128-byte header + CmdStream + Strings + Paths + Glyphs + Aux).
let finishCmdBufSlot (b: CmdBufBuilder) (meta: CmdBufSlotMeta) : byte[] =
    let titleOff = addCmdBufString b meta.Title
    let dirtyOff =
        match meta.DirtyRect with
        | Some (dx, dy, dw, dh) -> addCmdBufDirtyRect b dx dy dw dh
        | None -> CmdBufInvalidOff
    let inline align8 n = (n + 7) &&& (~~~7)
    let cmdOff = CmdBufHeaderBytes
    let cmdLen = b.Cmd.Len
    let strOff = align8 (cmdOff + cmdLen)
    let strLen = b.Str.Len
    let pathOff = align8 (strOff + strLen)
    let pathLen = b.Path.Len
    let glyphOff = align8 (pathOff + pathLen)
    let glyphLen = b.Glyph.Len
    let auxOff = align8 (glyphOff + glyphLen)
    let auxLen = b.Aux.Len
    let total = align8 (auxOff + auxLen)
    let out : byte[] = Array.zeroCreate total
    let flags =
        meta.Flags
        ||| (if b.HasScrollLayers then CmdBufFlagHasScrollLayers else 0)
        ||| (if b.HasImages then CmdBufFlagHasImages else 0)
    putU32At out 0x00 CmdBufMagic
    putI32At out 0x04 CmdSlotStateReady
    putI64At out 0x08 meta.SlotGen
    putI64At out 0x10 meta.FrameId
    putI64At out 0x18 meta.BaseFrameId
    putI32At out 0x20 flags
    putI32At out 0x24 meta.RootOpCount
    putF64At out 0x28 meta.ContentWidth
    putF64At out 0x30 meta.ContentHeight
    putF64At out 0x38 meta.ScrollbarWidth
    putU32At out 0x40 (packColorRgba meta.Background)
    putU32At out 0x44 (packColorRgba meta.ScrollbarThumb)
    putU32At out 0x48 (packColorRgba meta.ScrollbarTrack)
    putI32At out 0x4C meta.FiniteAnimRemainingMs
    putI32At out 0x50 titleOff
    putI32At out 0x54 dirtyOff
    putI32At out 0x58 cmdOff; putI32At out 0x5C cmdLen
    putI32At out 0x60 strOff; putI32At out 0x64 strLen
    putI32At out 0x68 pathOff; putI32At out 0x6C pathLen
    putI32At out 0x70 glyphOff; putI32At out 0x74 glyphLen
    putI32At out 0x78 auxOff; putI32At out 0x7C auxLen
    if cmdLen > 0 then Array.blit b.Cmd.Data 0 out cmdOff cmdLen
    if strLen > 0 then Array.blit b.Str.Data 0 out strOff strLen
    if pathLen > 0 then Array.blit b.Path.Data 0 out pathOff pathLen
    if glyphLen > 0 then Array.blit b.Glyph.Data 0 out glyphOff glyphLen
    if auxLen > 0 then Array.blit b.Aux.Data 0 out auxOff auxLen
    out

/// Encodes a complete DrawOp list + slot metadata into a "DSL1" byte[].
let encodeCmdBufFromDrawOps (meta: CmdBufSlotMeta) (imageHandle: obj -> int) (ops: DrawOp list) : byte[] =
    let b = createCmdBufBuilder ()
    writeDrawOpsToCmdBuf b imageHandle ops
    let updatedMeta = { meta with RootOpCount = b.RootOpCount }
    finishCmdBufSlot b updatedMeta

/// Streams a finalized "DSL1" slot into an existing VmWire.Writer without allocating a second whole-frame array.
let writeCmdBufSlotToWriter (writer: Writer) (b: CmdBufBuilder) (meta: CmdBufSlotMeta) =
    let titleOff = addCmdBufString b meta.Title
    let dirtyOff =
        match meta.DirtyRect with
        | Some (dx, dy, dw, dh) -> addCmdBufDirtyRect b dx dy dw dh
        | None -> CmdBufInvalidOff
    let inline align8 n = (n + 7) &&& (~~~7)
    let cmdOff = CmdBufHeaderBytes
    let cmdLen = b.Cmd.Len
    let strOff = align8 (cmdOff + cmdLen)
    let strLen = b.Str.Len
    let pathOff = align8 (strOff + strLen)
    let pathLen = b.Path.Len
    let glyphOff = align8 (pathOff + pathLen)
    let glyphLen = b.Glyph.Len
    let auxOff = align8 (glyphOff + glyphLen)
    let auxLen = b.Aux.Len
    let total = align8 (auxOff + auxLen)
    let hdr : byte[] = Array.zeroCreate CmdBufHeaderBytes
    let flags =
        meta.Flags
        ||| (if b.HasScrollLayers then CmdBufFlagHasScrollLayers else 0)
        ||| (if b.HasImages then CmdBufFlagHasImages else 0)
    putU32At hdr 0x00 CmdBufMagic
    putI32At hdr 0x04 CmdSlotStateReady
    putI64At hdr 0x08 meta.SlotGen
    putI64At hdr 0x10 meta.FrameId
    putI64At hdr 0x18 meta.BaseFrameId
    putI32At hdr 0x20 flags
    putI32At hdr 0x24 meta.RootOpCount
    putF64At hdr 0x28 meta.ContentWidth
    putF64At hdr 0x30 meta.ContentHeight
    putF64At hdr 0x38 meta.ScrollbarWidth
    putU32At hdr 0x40 (packColorRgba meta.Background)
    putU32At hdr 0x44 (packColorRgba meta.ScrollbarThumb)
    putU32At hdr 0x48 (packColorRgba meta.ScrollbarTrack)
    putI32At hdr 0x4C meta.FiniteAnimRemainingMs
    putI32At hdr 0x50 titleOff
    putI32At hdr 0x54 dirtyOff
    putI32At hdr 0x58 cmdOff; putI32At hdr 0x5C cmdLen
    putI32At hdr 0x60 strOff; putI32At hdr 0x64 strLen
    putI32At hdr 0x68 pathOff; putI32At hdr 0x6C pathLen
    putI32At hdr 0x70 glyphOff; putI32At hdr 0x74 glyphLen
    putI32At hdr 0x78 auxOff; putI32At hdr 0x7C auxLen
    let padZeros = [| 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |]
    let emitPad n = if n > 0 then writeBytes writer padZeros 0 n
    let emitSection (data: byte[]) (len: int) =
        if len > 0 then
            if len = data.Length then writeBytesDirect writer data
            else writeBytes writer data 0 len
    writeBytesDirect writer hdr
    emitSection b.Cmd.Data cmdLen
    emitPad (strOff - (cmdOff + cmdLen))
    emitSection b.Str.Data strLen
    emitPad (pathOff - (strOff + strLen))
    emitSection b.Path.Data pathLen
    emitPad (glyphOff - (pathOff + pathLen))
    emitSection b.Glyph.Data glyphLen
    emitPad (auxOff - (glyphOff + glyphLen))
    emitSection b.Aux.Data auxLen
    emitPad (total - (auxOff + auxLen))

#if !RBT
[<Struct>]
type SliceReader =
    val Bytes: byte[]
    val End: int
    val mutable Pos: int
    new(bytes: byte[], offset: int, length: int) =
        if offset < 0 || length < 0 || offset > bytes.Length - length then
            failwith "Truncated VM document response"
        { Bytes = bytes; End = offset + length; Pos = offset }

    [<MethodImpl(MethodImplOptions.AggressiveInlining)>]
    member r.ReadByte() : int =
        let p = r.Pos
        if p >= r.End then failwith "Truncated VM document response"
        let v = int r.Bytes.[p]
        r.Pos <- p + 1
        v

    [<MethodImpl(MethodImplOptions.AggressiveInlining)>]
    member r.ReadInt() : int =
        let p = r.Pos
        if r.End - p < 4 then failwith "Truncated VM document response"
        let v = BinaryPrimitives.ReadInt32LittleEndian(System.ReadOnlySpan<byte>(r.Bytes, p, 4))
        r.Pos <- p + 4
        v

    [<MethodImpl(MethodImplOptions.AggressiveInlining)>]
    member r.ReadFloat() : float =
        let p = r.Pos
        if r.End - p < 8 then failwith "Truncated VM document response"
        let v = BinaryPrimitives.ReadDoubleLittleEndian(System.ReadOnlySpan<byte>(r.Bytes, p, 8))
        r.Pos <- p + 8
        v

    [<MethodImpl(MethodImplOptions.AggressiveInlining)>]
    member r.ReadBool() : bool =
        match r.ReadByte() with
        | 0 -> false
        | 1 -> true
        | _ -> failwith "Invalid wire boolean"

    [<MethodImpl(MethodImplOptions.AggressiveInlining)>]
    member r.ReadLength(minimumBytes: int) : int =
        let count = r.ReadInt()
        if count < 0 then failwith "Negative wire length"
        let remaining = r.End - r.Pos
        if remaining < 0 || count > remaining / minimumBytes then failwith "Truncated wire length"
        count

    [<MethodImpl(MethodImplOptions.AggressiveInlining)>]
    member r.ReadString() : string =
        let count = r.ReadLength 2
        if count = 0 then ""
        else
            let byteCount = count * 2
            let p = r.Pos
            // Raw UTF-16LE copy preserves lone surrogates (unlike Encoding.Unicode replacement fallback).
            let s =
                if System.BitConverter.IsLittleEndian then
                    System.String(MemoryMarshal.Cast<byte, char>(System.ReadOnlySpan<byte>(r.Bytes, p, byteCount)))
                else
                    readUtf16FromBytes r.Bytes p count
            r.Pos <- p + byteCount
            s

    [<MethodImpl(MethodImplOptions.AggressiveInlining)>]
    member r.ReadColor() : Color =
        let p = r.Pos
        if r.End - p < 4 then failwith "Truncated VM document response"
        let b = r.Bytes
        r.Pos <- p + 4
        { R = b.[p]; G = b.[p + 1]; B = b.[p + 2]; A = b.[p + 3] }

let private readStyleFromSlice (r: byref<SliceReader>) =
    match r.ReadByte() with
    | 0 -> Solid | 1 -> Dashed | 2 -> Dotted | 3 -> Double | 4 -> Wavy
    | _ -> failwith "Invalid line style tag"

let private readRuleFromSlice (r: byref<SliceReader>) =
    match r.ReadByte() with
    | 0 -> NonZero | 1 -> EvenOdd
    | _ -> failwith "Invalid fill rule tag"

[<MethodImpl(MethodImplOptions.AggressiveInlining)>]
let private readRadiusFromSlice (r: byref<SliceReader>) =
    if r.ReadBool() then Some (r.ReadFloat()) else None

let inline private arrayToListBackward (arr: 'T[]) : 'T list =
    let mutable acc = []
    let mutable i = arr.Length - 1
    while i >= 0 do
        acc <- arr.[i] :: acc
        i <- i - 1
    acc

let private readFloatsFromSlice (r: byref<SliceReader>) : float list =
    let count = r.ReadLength 8
    if count = 0 then []
    else
        let arr = Array.zeroCreate<float> count
        let mutable i = 0
        while i < count do
            arr.[i] <- r.ReadFloat()
            i <- i + 1
        arrayToListBackward arr

let private readPointsFromSlice (r: byref<SliceReader>) : (float * float) list =
    let count = r.ReadLength 16
    if count = 0 then []
    else
        let arr = Array.zeroCreate<float * float> count
        let mutable i = 0
        while i < count do
            let x = r.ReadFloat()
            let y = r.ReadFloat()
            arr.[i] <- (x, y)
            i <- i + 1
        arrayToListBackward arr

let private readStopsFromSlice (r: byref<SliceReader>) : (float * Color) list =
    let count = r.ReadLength 12
    if count = 0 then []
    else
        let arr = Array.zeroCreate<float * Color> count
        let mutable i = 0
        while i < count do
            let pos = r.ReadFloat()
            let col = r.ReadColor()
            arr.[i] <- (pos, col)
            i <- i + 1
        arrayToListBackward arr

let private readFamiliesFromSlice (r: byref<SliceReader>) : string list =
    let count = r.ReadLength 4
    if count = 0 then []
    else
        let arr = Array.zeroCreate<string> count
        let mutable i = 0
        while i < count do
            arr.[i] <- r.ReadString()
            i <- i + 1
        arrayToListBackward arr

let private readFilterFromSlice (r: byref<SliceReader>) =
    let tag = r.ReadByte()
    if tag > 8 then failwith "Invalid filter tag"
    let value = r.ReadFloat()
    match tag with
    | 0 -> FilterGrayscale value | 1 -> FilterSepia value
    | 2 -> FilterBrightness value | 3 -> FilterContrast value
    | 4 -> FilterSaturate value | 5 -> FilterInvert value
    | 6 -> FilterOpacity value | 7 -> FilterBlur value
    | 8 -> FilterHueRotate value
    | _ -> failwith "Invalid filter tag"

let private readFiltersFromSlice (r: byref<SliceReader>) =
    let count = r.ReadLength 9
    if count = 0 then []
    else
        let arr = Array.zeroCreate count
        let mutable i = 0
        while i < count do
            arr.[i] <- readFilterFromSlice &r
            i <- i + 1
        arrayToListBackward arr

let private readClipFiguresFromSlice (r: byref<SliceReader>) : ClipFigure list =
    let count = r.ReadLength 53
    if count = 0 then []
    else
        let arr = Array.zeroCreate<ClipFigure> count
        let mutable i = 0
        while i < count do
            let data = r.ReadString()
            let fill = readRuleFromSlice &r
            let a = r.ReadFloat()
            let b = r.ReadFloat()
            let c = r.ReadFloat()
            let d = r.ReadFloat()
            let e = r.ReadFloat()
            let g = r.ReadFloat()
            arr.[i] <- { PathData = data; Rule = fill; Matrix = (a, b, c, d, e, g) }
            i <- i + 1
        arrayToListBackward arr

let private readImageFromSlice (r: byref<SliceReader>) (resolveImage: int -> obj) : ImageBitmap =
    let width = r.ReadInt()
    let height = r.ReadInt()
    let handle = r.ReadInt()
    { W = width; H = height; Pixels = resolveImage handle }

let private readGlyphDataFromSlice (r: byref<SliceReader>) =
    let idCount = r.ReadLength 2
    let ids: uint16[] =
        if idCount = 0 then [||]
        else
            let arr = System.GC.AllocateUninitializedArray<uint16>(idCount)
            let idByteCount = idCount * 2
            let p = r.Pos
            if System.BitConverter.IsLittleEndian then
                MemoryMarshal.Cast<byte, uint16>(System.ReadOnlySpan<byte>(r.Bytes, p, idByteCount)).CopyTo(System.Span<uint16>(arr))
            else
                let mutable i = 0
                while i < idCount do
                    let idx = p + (i <<< 1)
                    arr.[i] <- uint16 (int r.Bytes.[idx] ||| (int r.Bytes.[idx + 1] <<< 8))
                    i <- i + 1
            r.Pos <- p + idByteCount
            arr
    let posCount = r.ReadLength 16
    let positions: (float * float)[] =
        if posCount = 0 then [||]
        else
            let arr = Array.zeroCreate<float * float> posCount
            let bytes = r.Bytes
            let p0 = r.Pos
            let mutable i = 0
            while i < posCount do
                let off = p0 + i * 16
                let x = BinaryPrimitives.ReadDoubleLittleEndian(System.ReadOnlySpan<byte>(bytes, off, 8))
                let y = BinaryPrimitives.ReadDoubleLittleEndian(System.ReadOnlySpan<byte>(bytes, off + 8, 8))
                arr.[i] <- (x, y)
                i <- i + 1
            r.Pos <- p0 + posCount * 16
            arr
    let face = r.ReadInt()
    let size = r.ReadFloat()
    let weight = r.ReadInt()
    let italic = r.ReadBool()
    ids, positions, face, size, weight, italic

let private readGlyphDataSharedYFromSlice (r: byref<SliceReader>) =
    let idCount = r.ReadLength 2
    let ids: uint16[] =
        if idCount = 0 then [||]
        else
            let arr = System.GC.AllocateUninitializedArray<uint16>(idCount)
            let idByteCount = idCount * 2
            let p = r.Pos
            if System.BitConverter.IsLittleEndian then
                MemoryMarshal.Cast<byte, uint16>(System.ReadOnlySpan<byte>(r.Bytes, p, idByteCount)).CopyTo(System.Span<uint16>(arr))
            else
                let mutable i = 0
                while i < idCount do
                    let idx = p + (i <<< 1)
                    arr.[i] <- uint16 (int r.Bytes.[idx] ||| (int r.Bytes.[idx + 1] <<< 8))
                    i <- i + 1
            r.Pos <- p + idByteCount
            arr
    let posCount = r.ReadLength 8
    if posCount = 0 then failwith "Invalid shared-Y glyph count"
    let y0 = r.ReadFloat()
    if posCount > (r.End - r.Pos) / 8 then failwith "Truncated VM document response"
    let positions: (float * float)[] = Array.zeroCreate<float * float> posCount
    let bytes = r.Bytes
    let p0 = r.Pos
    let mutable i = 0
    while i < posCount do
        let x = BinaryPrimitives.ReadDoubleLittleEndian(System.ReadOnlySpan<byte>(bytes, p0 + i * 8, 8))
        positions.[i] <- (x, y0)
        i <- i + 1
    r.Pos <- p0 + posCount * 8
    let face = r.ReadInt()
    let size = r.ReadFloat()
    let weight = r.ReadInt()
    let italic = r.ReadBool()
    ids, positions, face, size, weight, italic

let rec private readOpListFromSlice (r: byref<SliceReader>) (resolveImage: int -> obj) (depth: int) : DrawOp list =
    let count = r.ReadLength 1
    if count = 0 then []
    else
        let arr = Array.zeroCreate<DrawOp> count
        let mutable i = 0
        while i < count do
            arr.[i] <- readOpFromSlice &r resolveImage depth
            i <- i + 1
        arrayToListBackward arr

and private readOpFromSlice (r: byref<SliceReader>) (resolveImage: int -> obj) (depth: int) : DrawOp =
    match r.ReadByte() with
    | 0 -> Save
    | 1 -> Restore
    | 2 -> Translate(r.ReadFloat(), r.ReadFloat())
    | 3 -> Rotate(r.ReadFloat())
    | 4 -> Scale(r.ReadFloat(), r.ReadFloat())
    | 5 -> Skew(r.ReadFloat(), r.ReadFloat())
    | 6 -> ConcatMatrix(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 7 -> SetFillColor(r.ReadColor())
    | 8 -> SetStrokeColor(r.ReadColor())
    | 9 -> SetLineWidth(r.ReadFloat())
    | 10 -> SetStrokeCap(r.ReadString())
    | 11 -> SetStrokeJoin(r.ReadString())
    | 12 -> SetStrokeDashArray(readFloatsFromSlice &r, r.ReadFloat())
    | 13 -> SetOpacity(r.ReadFloat())
    | 14 -> SaveClip(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 15 -> SaveClipPath(r.ReadString())
    | 16 -> RestoreClip
    | 17 -> FillRect(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 18 -> StrokeRect(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 19 -> FillRoundRect(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 20 -> FillRoundRectPerCorner(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 21 -> StrokeRoundRect(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 22 -> DrawLine(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readStyleFromSlice &r)
    | 23 -> FillCircle(r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 24 -> StrokeCircle(r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 25 -> FillEllipse(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 26 -> StrokeEllipse(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat())
    | 27 -> FillPolygon(readPointsFromSlice &r)
    | 28 -> StrokePolygon(readPointsFromSlice &r)
    | 29 -> StrokePolyline(readPointsFromSlice &r)
    | 30 -> FillPath(r.ReadString(), readRuleFromSlice &r)
    | 31 -> FillPathWithLinearGradient(r.ReadString(), readRuleFromSlice &r, r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readStopsFromSlice &r, r.ReadBool())
    | 32 -> FillPathWithRadialGradient(r.ReadString(), readRuleFromSlice &r, r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readStopsFromSlice &r, r.ReadBool())
    | 33 -> FillPathWithConicGradient(r.ReadString(), readRuleFromSlice &r, r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readStopsFromSlice &r, r.ReadBool())
    | 34 -> StrokePath(r.ReadString())
    | 35 -> FillText(r.ReadString(), r.ReadFloat(), r.ReadFloat())
    | 36 ->
        let ids, positions, face, size, weight, italic = readGlyphDataFromSlice &r
        DrawGlyphs(ids, positions, face, size, weight, italic, r.ReadString())
    | 59 ->
        let ids, positions, face, size, weight, italic = readGlyphDataSharedYFromSlice &r
        DrawGlyphs(ids, positions, face, size, weight, italic, r.ReadString())
    | 37 -> SetFont(readFamiliesFromSlice &r, r.ReadFloat(), r.ReadInt(), r.ReadBool())
    | 38 -> DrawImage(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readImageFromSlice &r resolveImage)
    | 39 -> DrawImageNearest(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readImageFromSlice &r resolveImage)
    | 40 -> DrawImageRegion(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readImageFromSlice &r resolveImage)
    | 41 -> DrawBoxShadow(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadColor(), r.ReadBool(), readRadiusFromSlice &r)
    | 42 -> DrawTextShadow(r.ReadString(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadColor())
    | 43 ->
        let ids, positions, face, size, weight, italic = readGlyphDataFromSlice &r
        DrawTextShadowGlyphs(ids, positions, face, size, weight, italic, r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadColor())
    | 44 -> FillLinearGradient(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readStopsFromSlice &r, readRadiusFromSlice &r, r.ReadBool())
    | 45 -> FillRadialGradient(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readStopsFromSlice &r, readRadiusFromSlice &r, r.ReadBool())
    | 46 -> FillConicGradient(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readStopsFromSlice &r, readRadiusFromSlice &r, r.ReadBool())
    | 47 -> SaveLayerWithFilters(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readFiltersFromSlice &r)
    | 57 -> ApplyBackdropFilter(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), readRadiusFromSlice &r, readFiltersFromSlice &r)
    | 48 -> SaveLayerWithBlur(r.ReadFloat())
    | 49 ->
        if depth >= 128 then failwith "Wire pattern nesting limit exceeded"
        FillPathWithPattern(r.ReadString(), readRuleFromSlice &r, readOpListFromSlice &r resolveImage (depth + 1), r.ReadFloat(), r.ReadFloat())
    | 50 -> RestoreLayer
    | 51 -> SaveClipPathUnion(readClipFiguresFromSlice &r)
    | 52 -> TranslateViewportFixed
    | 53 ->
        let baseX = r.ReadFloat()
        let baseY = r.ReadFloat()
        let boxW = r.ReadFloat()
        let boxH = r.ReadFloat()
        let left = readRadiusFromSlice &r
        let right = readRadiusFromSlice &r
        let top = readRadiusFromSlice &r
        let bottom = readRadiusFromSlice &r
        let cb = if r.ReadBool() then Some (r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat()) else None
        let portX = r.ReadFloat()
        let portY = r.ReadFloat()
        let portW = r.ReadFloat()
        let portH = r.ReadFloat()
        TranslateViewportSticky(baseX, baseY, boxW, boxH, left, right, top, bottom, cb, portX, portY, portW, portH)
    | 54 ->
        if depth >= 128 then failwith "Wire mask nesting limit exceeded"
        SaveMask(readOpListFromSlice &r resolveImage (depth + 1))
    | 55 -> SaveBlendMode(r.ReadString())
    | 56 ->
        if depth >= 128 then failwith "Wire mask nesting limit exceeded"
        SaveMaskLuminance(readOpListFromSlice &r resolveImage (depth + 1))
    | 58 ->
        if depth >= 128 then failwith "Wire patch nesting limit exceeded"
        DamagePatch(r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadFloat(), r.ReadColor(), readOpListFromSlice &r resolveImage (depth + 1))
    | _ -> failwith "Invalid draw operation tag"

let readDrawOpsFromSlice (r: byref<SliceReader>) (resolveImage: int -> obj) : DrawOp list =
    readOpListFromSlice &r resolveImage 0

let decodeDrawOpsFromSlice (bytes: byte[]) (offset: int) (length: int) (resolveImage: int -> obj) : DrawOp list =
    let mutable r = SliceReader(bytes, offset, length)
    let ops = readOpListFromSlice &r resolveImage 0
    if r.Pos <> r.End then failwith "Trailing VM document response bytes"
    ops

// ============================================================================
// Phase 2: Host-only zero-copy CmdBufSlice reader over "DSL1" flat buffer.
// ============================================================================

[<Struct>]
type CmdBufHeader =
    val OpCode: int
    val Flags: int
    val AuxCount: int
    val ByteLen: int
    new(opCode: int, flags: int, auxCount: int, byteLen: int) =
        { OpCode = opCode; Flags = flags; AuxCount = auxCount; ByteLen = byteLen }

/// Validated zero-copy view over a "DSL1" command buffer slot (128B header + 5 aligned sections).
type CmdBufSlice =
    { Bytes: byte[]
      SlotOffset: int
      SlotLength: int
      State: int
      SlotGen: int64
      FrameId: int64
      BaseFrameId: int64
      Flags: int
      RootOpCount: int
      ContentWidth: float
      ContentHeight: float
      ScrollbarWidth: float
      Background: Color
      ScrollbarThumb: Color
      ScrollbarTrack: Color
      FiniteAnimRemainingMs: int
      TitleStrOff: int
      DirtyRectAuxOff: int
      CmdOff: int
      CmdLen: int
      StrOff: int
      StrLen: int
      PathOff: int
      PathLen: int
      GlyphOff: int
      GlyphLen: int
      AuxOff: int
      AuxLen: int }

[<MethodImpl(MethodImplOptions.AggressiveInlining)>]
let inline private cbReadI32 (bytes: byte[]) (off: int) : int =
    BinaryPrimitives.ReadInt32LittleEndian(System.ReadOnlySpan<byte>(bytes, off, 4))

[<MethodImpl(MethodImplOptions.AggressiveInlining)>]
let inline private cbReadU32 (bytes: byte[]) (off: int) : uint32 =
    BinaryPrimitives.ReadUInt32LittleEndian(System.ReadOnlySpan<byte>(bytes, off, 4))

[<MethodImpl(MethodImplOptions.AggressiveInlining)>]
let inline private cbReadI64 (bytes: byte[]) (off: int) : int64 =
    BinaryPrimitives.ReadInt64LittleEndian(System.ReadOnlySpan<byte>(bytes, off, 8))

[<MethodImpl(MethodImplOptions.AggressiveInlining)>]
let inline private cbReadF64 (bytes: byte[]) (off: int) : float =
    BinaryPrimitives.ReadDoubleLittleEndian(System.ReadOnlySpan<byte>(bytes, off, 8))

[<MethodImpl(MethodImplOptions.AggressiveInlining)>]
let inline private cbUnpackColor (rgba: uint32) : Color =
    { R = byte (rgba &&& 255u)
      G = byte ((rgba >>> 8) &&& 255u)
      B = byte ((rgba >>> 16) &&& 255u)
      A = byte ((rgba >>> 24) &&& 255u) }

let private cbValidSection (slotLen: int) (secOff: int) (secLen: int) =
    secOff >= CmdBufHeaderBytes && secLen >= 0 && secOff <= slotLen - secLen && ((secOff &&& 7) = 0)

/// Validates the 128-byte "DSL1" slot header and section bounds; returns None on malformed input.
let tryCreateCmdBufSlice (bytes: byte[]) (offset: int) (length: int) : CmdBufSlice option =
    if isNull bytes || offset < 0 || length < CmdBufHeaderBytes || offset > bytes.Length - length then
        None
    else
        let magic = cbReadU32 bytes offset
        if magic <> CmdBufMagic then None
        else
            let cmdOff = cbReadI32 bytes (offset + 0x58)
            let cmdLen = cbReadI32 bytes (offset + 0x5C)
            let strOff = cbReadI32 bytes (offset + 0x60)
            let strLen = cbReadI32 bytes (offset + 0x64)
            let pathOff = cbReadI32 bytes (offset + 0x68)
            let pathLen = cbReadI32 bytes (offset + 0x6C)
            let glyphOff = cbReadI32 bytes (offset + 0x70)
            let glyphLen = cbReadI32 bytes (offset + 0x74)
            let auxOff = cbReadI32 bytes (offset + 0x78)
            let auxLen = cbReadI32 bytes (offset + 0x7C)
            if not (cbValidSection length cmdOff cmdLen
                    && cbValidSection length strOff strLen
                    && cbValidSection length pathOff pathLen
                    && cbValidSection length glyphOff glyphLen
                    && cbValidSection length auxOff auxLen) then
                None
            else
                Some {
                    Bytes = bytes
                    SlotOffset = offset
                    SlotLength = length
                    State = cbReadI32 bytes (offset + 0x04)
                    SlotGen = cbReadI64 bytes (offset + 0x08)
                    FrameId = cbReadI64 bytes (offset + 0x10)
                    BaseFrameId = cbReadI64 bytes (offset + 0x18)
                    Flags = cbReadI32 bytes (offset + 0x20)
                    RootOpCount = cbReadI32 bytes (offset + 0x24)
                    ContentWidth = cbReadF64 bytes (offset + 0x28)
                    ContentHeight = cbReadF64 bytes (offset + 0x30)
                    ScrollbarWidth = cbReadF64 bytes (offset + 0x38)
                    Background = cbUnpackColor (cbReadU32 bytes (offset + 0x40))
                    ScrollbarThumb = cbUnpackColor (cbReadU32 bytes (offset + 0x44))
                    ScrollbarTrack = cbUnpackColor (cbReadU32 bytes (offset + 0x48))
                    FiniteAnimRemainingMs = cbReadI32 bytes (offset + 0x4C)
                    TitleStrOff = cbReadI32 bytes (offset + 0x50)
                    DirtyRectAuxOff = cbReadI32 bytes (offset + 0x54)
                    CmdOff = cmdOff; CmdLen = cmdLen
                    StrOff = strOff; StrLen = strLen
                    PathOff = pathOff; PathLen = pathLen
                    GlyphOff = glyphOff; GlyphLen = glyphLen
                    AuxOff = auxOff; AuxLen = auxLen
                }

let private cbReadUtf16Entry (bytes: byte[]) (secBase: int) (secLen: int) (relOff: int) : string =
    if relOff = CmdBufInvalidOff then ""
    elif relOff < 0 || relOff > secLen - 4 || ((relOff &&& 3) <> 0) then failwith "Invalid CmdBuf string offset"
    else
        let absOff = secBase + relOff
        let charCount = cbReadI32 bytes absOff
        if charCount < 0 || charCount > (secLen - relOff - 4) / 2 then failwith "Truncated CmdBuf string"
        if charCount = 0 then ""
        elif System.BitConverter.IsLittleEndian then
            System.String(MemoryMarshal.Cast<byte, char>(System.ReadOnlySpan<byte>(bytes, absOff + 4, charCount * 2)))
        else
            readUtf16FromBytes bytes (absOff + 4) charCount

let cmdBufReadString (s: CmdBufSlice) (relOff: int) : string =
    cbReadUtf16Entry s.Bytes (s.SlotOffset + s.StrOff) s.StrLen relOff

let cmdBufReadPath (s: CmdBufSlice) (relOff: int) : string =
    cbReadUtf16Entry s.Bytes (s.SlotOffset + s.PathOff) s.PathLen relOff

/// Zero-allocation hash of a UTF-16LE path entry for cache lookup without string allocation.
let cmdBufHashPathEntry (s: CmdBufSlice) (relOff: int) : uint64 * int =
    if relOff = CmdBufInvalidOff then 0UL, 0
    elif relOff < 0 || relOff > s.PathLen - 4 || ((relOff &&& 3) <> 0) then failwith "Invalid CmdBuf path offset"
    else
        let absOff = s.SlotOffset + s.PathOff + relOff
        let charCount = cbReadI32 s.Bytes absOff
        let byteLen = charCount * 2
        if charCount < 0 || byteLen > s.PathLen - relOff - 4 then failwith "Truncated CmdBuf path"
        let mutable h = 14695981039346656037UL
        let dataStart = absOff + 4
        let mutable i = 0
        while i < byteLen do
            h <- (h ^^^ uint64 s.Bytes.[dataStart + i]) * 1099511628211UL
            i <- i + 1
        h, charCount

let cmdBufReadTitle (s: CmdBufSlice) : string =
    cmdBufReadString s s.TitleStrOff

let cmdBufReadDirtyRect (s: CmdBufSlice) : (float * float * float * float) option =
    let relOff = s.DirtyRectAuxOff
    if relOff = CmdBufInvalidOff then None
    elif relOff < 0 || relOff > s.AuxLen - 32 || ((relOff &&& 7) <> 0) then failwith "Invalid CmdBuf dirty rect offset"
    else
        let p = s.SlotOffset + s.AuxOff + relOff
        Some (cbReadF64 s.Bytes p, cbReadF64 s.Bytes (p + 8), cbReadF64 s.Bytes (p + 16), cbReadF64 s.Bytes (p + 24))

let cmdBufReadHeader (s: CmdBufSlice) (cmdRelPos: int) : CmdBufHeader =
    if cmdRelPos < 0 || cmdRelPos > s.CmdLen - 8 || ((cmdRelPos &&& 7) <> 0) then
        failwith "Truncated CmdBuf command header"
    let p = s.SlotOffset + s.CmdOff + cmdRelPos
    let b = s.Bytes
    let opCode = int b.[p]
    let flags = int b.[p + 1]
    let auxCount = int b.[p + 2] ||| (int b.[p + 3] <<< 8)
    let byteLen = cbReadI32 b (p + 4)
    if byteLen < 0 || byteLen > s.CmdLen - (cmdRelPos + 8) || ((byteLen &&& 7) <> 0) then
        failwith "Invalid CmdBuf command byte length"
    CmdBufHeader(opCode, flags, auxCount, byteLen)

let cmdBufReadInt (s: CmdBufSlice) (cmdPayloadRelPos: int) : int =
    cbReadI32 s.Bytes (s.SlotOffset + s.CmdOff + cmdPayloadRelPos)

let cmdBufReadUInt32 (s: CmdBufSlice) (cmdPayloadRelPos: int) : uint32 =
    cbReadU32 s.Bytes (s.SlotOffset + s.CmdOff + cmdPayloadRelPos)

let cmdBufReadFloat (s: CmdBufSlice) (cmdPayloadRelPos: int) : float =
    cbReadF64 s.Bytes (s.SlotOffset + s.CmdOff + cmdPayloadRelPos)

let cmdBufReadColor (s: CmdBufSlice) (cmdPayloadRelPos: int) : Color =
    cbUnpackColor (cbReadU32 s.Bytes (s.SlotOffset + s.CmdOff + cmdPayloadRelPos))

let cmdBufGlyphCountAndSpans (s: CmdBufSlice) (glyphRelOff: int) : int * int * int * int =
    if glyphRelOff < 0 || glyphRelOff > s.GlyphLen - 8 || ((glyphRelOff &&& 7) <> 0) then
        failwith "Invalid CmdBuf glyph offset"
    let gBase = s.SlotOffset + s.GlyphOff + glyphRelOff
    let count = cbReadI32 s.Bytes gBase
    let fbOff = cbReadI32 s.Bytes (gBase + 4)
    let idEnd = 8 + count * 2
    let posStartRel = (idEnd + 7) &&& (~~~7)
    let totalBytes = posStartRel + count * 16
    if count < 0 || totalBytes > s.GlyphLen - glyphRelOff then
        failwith "Truncated CmdBuf glyph entry"
    count, fbOff, gBase + 8, gBase + posStartRel

let cmdBufReadGlyphIds (s: CmdBufSlice) (glyphRelOff: int) : System.ReadOnlySpan<uint16> =
    let count, _, idAbs, _ = cmdBufGlyphCountAndSpans s glyphRelOff
    if count = 0 then System.ReadOnlySpan<uint16>.Empty
    else MemoryMarshal.Cast<byte, uint16>(System.ReadOnlySpan<byte>(s.Bytes, idAbs, count * 2))

let cmdBufReadGlyphPosXY (s: CmdBufSlice) (glyphRelOff: int) : System.ReadOnlySpan<float> =
    let count, _, _, posAbs = cmdBufGlyphCountAndSpans s glyphRelOff
    if count = 0 then System.ReadOnlySpan<float>.Empty
    else MemoryMarshal.Cast<byte, float>(System.ReadOnlySpan<byte>(s.Bytes, posAbs, count * 16))

let cmdBufAuxBase (s: CmdBufSlice) (auxRelOff: int) (byteLen: int) : int =
    if byteLen = 0 then 0
    elif auxRelOff < 0 || byteLen < 0 || auxRelOff > s.AuxLen - byteLen || ((auxRelOff &&& 7) <> 0) then
        failwith "Invalid CmdBuf aux slice"
    else s.SlotOffset + s.AuxOff + auxRelOff

let cmdBufReadAuxFloat (s: CmdBufSlice) (auxAbsPos: int) : float = cbReadF64 s.Bytes auxAbsPos
let cmdBufReadAuxInt (s: CmdBufSlice) (auxAbsPos: int) : int = cbReadI32 s.Bytes auxAbsPos
let cmdBufReadAuxUInt32 (s: CmdBufSlice) (auxAbsPos: int) : uint32 = cbReadU32 s.Bytes auxAbsPos
let cmdBufReadAuxByte (s: CmdBufSlice) (auxAbsPos: int) : int = int s.Bytes.[auxAbsPos]

let cmdBufReadRule (flags: int) : FillRule =
    if (flags &&& 1) = 0 then NonZero else EvenOdd

let cmdBufReadStyle (flags: int) : LineStyle =
    match flags &&& 7 with
    | 0 -> Solid | 1 -> Dashed | 2 -> Dotted | 3 -> Double | 4 -> Wavy
    | _ -> failwith "Invalid CmdBuf line style tag"

let cmdBufReadFilter (tag: int) (v: float) : Filter =
    match tag with
    | 0 -> FilterGrayscale v | 1 -> FilterSepia v
    | 2 -> FilterBrightness v | 3 -> FilterContrast v
    | 4 -> FilterSaturate v | 5 -> FilterInvert v
    | 6 -> FilterOpacity v | 7 -> FilterBlur v
    | 8 -> FilterHueRotate v
    | _ -> failwith "Invalid CmdBuf filter tag"

let private cbReadStopsList (s: CmdBufSlice) (auxOff: int) (count: int) : (float * Color) list =
    if count <= 0 then []
    else
        let b = cmdBufAuxBase s auxOff (count * 16)
        let mutable acc = []
        for i = count - 1 downto 0 do
            let p = b + i * 16
            let off = cbReadF64 s.Bytes p
            let col = cbUnpackColor (cbReadU32 s.Bytes (p + 8))
            acc <- (off, col) :: acc
        acc

let private cbReadFloatsList (s: CmdBufSlice) (auxOff: int) (count: int) : float list =
    if count <= 0 then []
    else
        let b = cmdBufAuxBase s auxOff (count * 8)
        let mutable acc = []
        for i = count - 1 downto 0 do
            acc <- cbReadF64 s.Bytes (b + i * 8) :: acc
        acc

let private cbReadPointsList (s: CmdBufSlice) (auxOff: int) (count: int) : (float * float) list =
    if count <= 0 then []
    else
        let b = cmdBufAuxBase s auxOff (count * 16)
        let mutable acc = []
        for i = count - 1 downto 0 do
            let p = b + i * 16
            acc <- (cbReadF64 s.Bytes p, cbReadF64 s.Bytes (p + 8)) :: acc
        acc

let private cbReadFiltersList (s: CmdBufSlice) (auxOff: int) (count: int) : Filter list =
    if count <= 0 then []
    else
        let b = cmdBufAuxBase s auxOff (count * 16)
        let mutable acc = []
        for i = count - 1 downto 0 do
            let p = b + i * 16
            acc <- cmdBufReadFilter (int s.Bytes.[p]) (cbReadF64 s.Bytes (p + 8)) :: acc
        acc

let private cbReadFamiliesList (s: CmdBufSlice) (auxOff: int) (count: int) : string list =
    if count <= 0 then []
    else
        let b = cmdBufAuxBase s auxOff (count * 4)
        let mutable acc = []
        for i = count - 1 downto 0 do
            acc <- cmdBufReadString s (cbReadI32 s.Bytes (b + i * 4)) :: acc
        acc

let private cbReadClipFiguresList (s: CmdBufSlice) (auxOff: int) (count: int) : ClipFigure list =
    if count <= 0 then []
    else
        let b = cmdBufAuxBase s auxOff (count * 56)
        let mutable acc = []
        for i = count - 1 downto 0 do
            let p = b + i * 56
            let pathData = cmdBufReadPath s (cbReadI32 s.Bytes p)
            let rule = cmdBufReadRule (cbReadI32 s.Bytes (p + 4))
            let mat =
                cbReadF64 s.Bytes (p + 8), cbReadF64 s.Bytes (p + 16), cbReadF64 s.Bytes (p + 24),
                cbReadF64 s.Bytes (p + 32), cbReadF64 s.Bytes (p + 40), cbReadF64 s.Bytes (p + 48)
            acc <- { PathData = pathData; Rule = rule; Matrix = mat } :: acc
        acc

let private cbReadGlyphDataToArrays (s: CmdBufSlice) (glyphRelOff: int) : uint16[] * (float * float)[] =
    let count, _, idAbs, posAbs = cmdBufGlyphCountAndSpans s glyphRelOff
    if count = 0 then [||], [||]
    else
        let ids = Array.zeroCreate<uint16> count
        let positions = Array.zeroCreate<float * float> count
        let b = s.Bytes
        if System.BitConverter.IsLittleEndian then
            MemoryMarshal.Cast<byte, uint16>(System.ReadOnlySpan<byte>(b, idAbs, count * 2)).CopyTo(System.Span<uint16>(ids))
        else
            for i = 0 to count - 1 do
                let idx = idAbs + i * 2
                ids.[i] <- uint16 (int b.[idx] ||| (int b.[idx + 1] <<< 8))
        for i = 0 to count - 1 do
            let off = posAbs + i * 16
            positions.[i] <- (cbReadF64 b off, cbReadF64 b (off + 8))
        ids, positions

/// Round-trip decoder: reconstructs canonical DrawOp list from a "DSL1" CmdBufSlice.
/// Used by parity verification tests and lazy fallback inspection (never on hot path).
let decodeDrawOpsFromCmdBuf (s: CmdBufSlice) (resolveImage: int -> obj) : DrawOp list =
    let rec readRange (startPos: int) (endPos: int) (depth: int) : DrawOp list =
        if depth >= 128 then failwith "CmdBuf nesting limit exceeded"
        let out = ResizeArray<DrawOp>()
        let mutable pos = startPos
        while pos < endPos do
            let hdr = cmdBufReadHeader s pos
            let p = pos + 8
            let nextPos = p + hdr.ByteLen
            if nextPos > endPos then failwith "Truncated CmdBuf nested command"
            let op =
                match hdr.OpCode with
                | 0 -> Some Save
                | 1 -> Some Restore
                | 2 -> Some (Translate(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8)))
                | 3 -> Some (Rotate(cmdBufReadFloat s p))
                | 4 -> Some (Scale(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8)))
                | 5 -> Some (Skew(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8)))
                | 6 -> Some (ConcatMatrix(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24), cmdBufReadFloat s (p + 32), cmdBufReadFloat s (p + 40)))
                | 7 -> Some (SetFillColor(cmdBufReadColor s p))
                | 8 -> Some (SetStrokeColor(cmdBufReadColor s p))
                | 9 -> Some (SetLineWidth(cmdBufReadFloat s p))
                | 10 -> Some (SetStrokeCap(cmdBufReadString s (cmdBufReadInt s p)))
                | 11 -> Some (SetStrokeJoin(cmdBufReadString s (cmdBufReadInt s p)))
                | 12 ->
                    let off = cmdBufReadFloat s p
                    let auxOff = cmdBufReadInt s (p + 8)
                    let count = cmdBufReadInt s (p + 12)
                    Some (SetStrokeDashArray(cbReadFloatsList s auxOff count, off))
                | 13 -> Some (SetOpacity(cmdBufReadFloat s p))
                | 14 -> Some (SaveClip(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)))
                | 15 -> Some (SaveClipPath(cmdBufReadPath s (cmdBufReadInt s p)))
                | 16 -> Some RestoreClip
                | 17 -> Some (FillRect(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)))
                | 18 -> Some (StrokeRect(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)))
                | 19 -> Some (FillRoundRect(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24), cmdBufReadFloat s (p + 32)))
                | 20 -> Some (FillRoundRectPerCorner(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24), cmdBufReadFloat s (p + 32), cmdBufReadFloat s (p + 40), cmdBufReadFloat s (p + 48), cmdBufReadFloat s (p + 56)))
                | 21 -> Some (StrokeRoundRect(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24), cmdBufReadFloat s (p + 32)))
                | 22 -> Some (DrawLine(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24), cmdBufReadStyle hdr.Flags))
                | 23 -> Some (FillCircle(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16)))
                | 24 -> Some (StrokeCircle(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16)))
                | 25 -> Some (FillEllipse(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)))
                | 26 -> Some (StrokeEllipse(cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)))
                | 27 -> Some (FillPolygon(cbReadPointsList s (cmdBufReadInt s p) (cmdBufReadInt s (p + 4))))
                | 28 -> Some (StrokePolygon(cbReadPointsList s (cmdBufReadInt s p) (cmdBufReadInt s (p + 4))))
                | 29 -> Some (StrokePolyline(cbReadPointsList s (cmdBufReadInt s p) (cmdBufReadInt s (p + 4))))
                | 30 -> Some (FillPath(cmdBufReadPath s (cmdBufReadInt s p), cmdBufReadRule hdr.Flags))
                | 31 ->
                    let x1 = cmdBufReadFloat s p
                    let y1 = cmdBufReadFloat s (p + 8)
                    let x2 = cmdBufReadFloat s (p + 16)
                    let y2 = cmdBufReadFloat s (p + 24)
                    let pathData = cmdBufReadPath s (cmdBufReadInt s (p + 32))
                    let stops = cbReadStopsList s (cmdBufReadInt s (p + 36)) (cmdBufReadInt s (p + 40))
                    Some (FillPathWithLinearGradient(pathData, cmdBufReadRule hdr.Flags, x1, y1, x2, y2, stops, (hdr.Flags &&& 2) <> 0))
                | 32 ->
                    let cx = cmdBufReadFloat s p
                    let cy = cmdBufReadFloat s (p + 8)
                    let r = cmdBufReadFloat s (p + 16)
                    let fx = cmdBufReadFloat s (p + 24)
                    let fy = cmdBufReadFloat s (p + 32)
                    let pathData = cmdBufReadPath s (cmdBufReadInt s (p + 40))
                    let stops = cbReadStopsList s (cmdBufReadInt s (p + 44)) (cmdBufReadInt s (p + 48))
                    Some (FillPathWithRadialGradient(pathData, cmdBufReadRule hdr.Flags, cx, cy, r, fx, fy, stops, (hdr.Flags &&& 2) <> 0))
                | 33 ->
                    let angle = cmdBufReadFloat s p
                    let cx = cmdBufReadFloat s (p + 8)
                    let cy = cmdBufReadFloat s (p + 16)
                    let pathData = cmdBufReadPath s (cmdBufReadInt s (p + 24))
                    let stops = cbReadStopsList s (cmdBufReadInt s (p + 28)) (cmdBufReadInt s (p + 32))
                    Some (FillPathWithConicGradient(pathData, cmdBufReadRule hdr.Flags, angle, cx, cy, stops, (hdr.Flags &&& 2) <> 0))
                | 34 -> Some (StrokePath(cmdBufReadPath s (cmdBufReadInt s p)))
                | 35 ->
                    let x = cmdBufReadFloat s p
                    let y = cmdBufReadFloat s (p + 8)
                    let text = cmdBufReadString s (cmdBufReadInt s (p + 16))
                    Some (FillText(text, x, y))
                | 36 ->
                    let size = cmdBufReadFloat s p
                    let gOff = cmdBufReadInt s (p + 8)
                    let face = cmdBufReadInt s (p + 12)
                    let weight = cmdBufReadInt s (p + 16)
                    let fbOff = cmdBufReadInt s (p + 20)
                    let ids, posArr = cbReadGlyphDataToArrays s gOff
                    Some (DrawGlyphs(ids, posArr, face, size, weight, (hdr.Flags &&& 1) <> 0, cmdBufReadString s fbOff))
                | 37 ->
                    let size = cmdBufReadFloat s p
                    let weight = cmdBufReadInt s (p + 8)
                    let fams = cbReadFamiliesList s (cmdBufReadInt s (p + 12)) (cmdBufReadInt s (p + 16))
                    Some (SetFont(fams, size, weight, (hdr.Flags &&& 1) <> 0))
                | 38 ->
                    let x, y, w, h = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let bmp : ImageBitmap = { W = cmdBufReadInt s (p + 32); H = cmdBufReadInt s (p + 36); Pixels = resolveImage (cmdBufReadInt s (p + 40)) }
                    Some (DrawImage(x, y, w, h, bmp))
                | 39 ->
                    let x, y, w, h = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let bmp : ImageBitmap = { W = cmdBufReadInt s (p + 32); H = cmdBufReadInt s (p + 36); Pixels = resolveImage (cmdBufReadInt s (p + 40)) }
                    Some (DrawImageNearest(x, y, w, h, bmp))
                | 40 ->
                    let dx, dy, dw, dh = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let sx, sy, sw, sh = cmdBufReadFloat s (p + 32), cmdBufReadFloat s (p + 40), cmdBufReadFloat s (p + 48), cmdBufReadFloat s (p + 56)
                    let bmp : ImageBitmap = { W = cmdBufReadInt s (p + 64); H = cmdBufReadInt s (p + 68); Pixels = resolveImage (cmdBufReadInt s (p + 72)) }
                    Some (DrawImageRegion(dx, dy, dw, dh, sx, sy, sw, sh, bmp))
                | 41 ->
                    let x, y, w, h = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let ox, oy, blur, spread = cmdBufReadFloat s (p + 32), cmdBufReadFloat s (p + 40), cmdBufReadFloat s (p + 48), cmdBufReadFloat s (p + 56)
                    let rad = if (hdr.Flags &&& 2) <> 0 then Some (cmdBufReadFloat s (p + 64)) else None
                    let color = cmdBufReadColor s (p + 72)
                    Some (DrawBoxShadow(x, y, w, h, ox, oy, blur, spread, color, (hdr.Flags &&& 1) <> 0, rad))
                | 42 ->
                    let x, y = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8)
                    let ox, oy, blur = cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24), cmdBufReadFloat s (p + 32)
                    let text = cmdBufReadString s (cmdBufReadInt s (p + 40))
                    let color = cmdBufReadColor s (p + 44)
                    Some (DrawTextShadow(text, x, y, ox, oy, blur, color))
                | 43 ->
                    let size = cmdBufReadFloat s p
                    let ox, oy, blur = cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let gOff = cmdBufReadInt s (p + 32)
                    let face = cmdBufReadInt s (p + 36)
                    let weight = cmdBufReadInt s (p + 40)
                    let color = cmdBufReadColor s (p + 44)
                    let ids, posArr = cbReadGlyphDataToArrays s gOff
                    Some (DrawTextShadowGlyphs(ids, posArr, face, size, weight, (hdr.Flags &&& 1) <> 0, ox, oy, blur, color))
                | 44 ->
                    let x, y, w, h = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let angle = cmdBufReadFloat s (p + 32)
                    let rad = if (hdr.Flags &&& 1) <> 0 then Some (cmdBufReadFloat s (p + 40)) else None
                    let stops = cbReadStopsList s (cmdBufReadInt s (p + 48)) (cmdBufReadInt s (p + 52))
                    Some (FillLinearGradient(x, y, w, h, angle, stops, rad, (hdr.Flags &&& 2) <> 0))
                | 45 ->
                    let x, y, w, h = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let cx, cy, rx, ry = cmdBufReadFloat s (p + 32), cmdBufReadFloat s (p + 40), cmdBufReadFloat s (p + 48), cmdBufReadFloat s (p + 56)
                    let rad = if (hdr.Flags &&& 1) <> 0 then Some (cmdBufReadFloat s (p + 64)) else None
                    let stops = cbReadStopsList s (cmdBufReadInt s (p + 72)) (cmdBufReadInt s (p + 76))
                    Some (FillRadialGradient(x, y, w, h, cx, cy, rx, ry, stops, rad, (hdr.Flags &&& 2) <> 0))
                | 46 ->
                    let x, y, w, h = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let angle, atX, atY = cmdBufReadFloat s (p + 32), cmdBufReadFloat s (p + 40), cmdBufReadFloat s (p + 48)
                    let rad = if (hdr.Flags &&& 1) <> 0 then Some (cmdBufReadFloat s (p + 56)) else None
                    let stops = cbReadStopsList s (cmdBufReadInt s (p + 64)) (cmdBufReadInt s (p + 68))
                    Some (FillConicGradient(x, y, w, h, angle, atX, atY, stops, rad, (hdr.Flags &&& 2) <> 0))
                | 47 ->
                    let x, y, w, h = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let filters = cbReadFiltersList s (cmdBufReadInt s (p + 32)) (cmdBufReadInt s (p + 36))
                    Some (SaveLayerWithFilters(x, y, w, h, filters))
                | 48 -> Some (SaveLayerWithBlur(cmdBufReadFloat s p))
                | 49 ->
                    let w, h = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8)
                    let pathData = cmdBufReadPath s (cmdBufReadInt s (p + 16))
                    let childOps = readRange (p + 24) nextPos (depth + 1)
                    Some (FillPathWithPattern(pathData, cmdBufReadRule hdr.Flags, childOps, w, h))
                | 50 -> Some RestoreLayer
                | 51 -> Some (SaveClipPathUnion(cbReadClipFiguresList s (cmdBufReadInt s p) (cmdBufReadInt s (p + 4))))
                | 52 -> Some TranslateViewportFixed
                | 53 ->
                    let f = hdr.Flags
                    let baseX, baseY, boxW, boxH = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let left = if (f &&& 1) <> 0 then Some (cmdBufReadFloat s (p + 32)) else None
                    let right = if (f &&& 2) <> 0 then Some (cmdBufReadFloat s (p + 40)) else None
                    let top = if (f &&& 4) <> 0 then Some (cmdBufReadFloat s (p + 48)) else None
                    let bottom = if (f &&& 8) <> 0 then Some (cmdBufReadFloat s (p + 56)) else None
                    let cb = if (f &&& 16) <> 0 then Some (cmdBufReadFloat s (p + 64), cmdBufReadFloat s (p + 72), cmdBufReadFloat s (p + 80), cmdBufReadFloat s (p + 88)) else None
                    let portX, portY, portW, portH = cmdBufReadFloat s (p + 96), cmdBufReadFloat s (p + 104), cmdBufReadFloat s (p + 112), cmdBufReadFloat s (p + 120)
                    Some (TranslateViewportSticky(baseX, baseY, boxW, boxH, left, right, top, bottom, cb, portX, portY, portW, portH))
                | 54 -> Some (SaveMask(readRange (p + 8) nextPos (depth + 1)))
                | 55 -> Some (SaveBlendMode(cmdBufReadString s (cmdBufReadInt s p)))
                | 56 -> Some (SaveMaskLuminance(readRange (p + 8) nextPos (depth + 1)))
                | 57 ->
                    let x, y, w, h = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let rad = if (hdr.Flags &&& 1) <> 0 then Some (cmdBufReadFloat s (p + 32)) else None
                    let filters = cbReadFiltersList s (cmdBufReadInt s (p + 40)) (cmdBufReadInt s (p + 44))
                    Some (ApplyBackdropFilter(x, y, w, h, rad, filters))
                | 58 ->
                    let x, y, w, h = cmdBufReadFloat s p, cmdBufReadFloat s (p + 8), cmdBufReadFloat s (p + 16), cmdBufReadFloat s (p + 24)
                    let bg = cmdBufReadColor s (p + 32)
                    let childOps = readRange (p + 40) nextPos (depth + 1)
                    Some (DamagePatch(x, y, w, h, bg, childOps))
                | CmdOpStaticGroupBegin ->
                    for child in readRange (p + 8) nextPos (depth + 1) do out.Add child
                    None
                | CmdOpScopeEnd -> None
                | other -> failwithf "Invalid CmdBuf opcode %d" other
            match op with
            | Some v -> out.Add v
            | None -> ()
            pos <- nextPos
        let mutable acc = []
        for i = out.Count - 1 downto 0 do
            acc <- out.[i] :: acc
        acc
    readRange 0 s.CmdLen 0
#endif

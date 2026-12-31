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

/// B8b (reserved): warm reset of a document world.
[<Literal>]
let OpReset = 15uy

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
    while pi < posCount do
        let buf = writer.Buffer
        let cursor = writer.Cursor
        let batch = min (posCount - pi) ((buf.Length - cursor) / 16)
        if batch = 0 then
            let (px, py) = positions.[pi]
            writeFloat writer px
            writeFloat writer py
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
                let by = System.BitConverter.DoubleToInt64Bits py
                buf.[off + 8] <- byte (by &&& 255L)
                buf.[off + 9] <- byte ((by >>> 8) &&& 255L)
                buf.[off + 10] <- byte ((by >>> 16) &&& 255L)
                buf.[off + 11] <- byte ((by >>> 24) &&& 255L)
                buf.[off + 12] <- byte ((by >>> 32) &&& 255L)
                buf.[off + 13] <- byte ((by >>> 40) &&& 255L)
                buf.[off + 14] <- byte ((by >>> 48) &&& 255L)
                buf.[off + 15] <- byte ((by >>> 56) &&& 255L)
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

let rec private writeOp (writer: Writer) imageHandle op =
    match op with
    | Save -> writer.Byte 0
    | Restore -> writer.Byte 1
    | Translate(x, y) -> writer.Byte 2; writeFloat writer x; writeFloat writer y
    | Rotate degrees -> writer.Byte 3; writeFloat writer degrees
    | Scale(x, y) -> writer.Byte 4; writeFloat writer x; writeFloat writer y
    | Skew(x, y) -> writer.Byte 5; writeFloat writer x; writeFloat writer y
    | ConcatMatrix(a, b, c, d, e, g) ->
        writer.Byte 6; writeFloat writer a; writeFloat writer b; writeFloat writer c; writeFloat writer d; writeFloat writer e; writeFloat writer g
    | SetFillColor c -> writer.Byte 7; writeColor writer c
    | SetStrokeColor c -> writer.Byte 8; writeColor writer c
    | SetLineWidth width -> writer.Byte 9; writeFloat writer width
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
    | FillRect(x, y, w, h) -> writer.Byte 17; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
    | StrokeRect(x, y, w, h) -> writer.Byte 18; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
    | FillRoundRect(x, y, w, h, radius) ->
        writer.Byte 19; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h; writeFloat writer radius
    | FillRoundRectPerCorner(x, y, w, h, tl, tr, br, bl) ->
        writer.Byte 20; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h
        writeFloat writer tl; writeFloat writer tr; writeFloat writer br; writeFloat writer bl
    | StrokeRoundRect(x, y, w, h, radius) ->
        writer.Byte 21; writeFloat writer x; writeFloat writer y; writeFloat writer w; writeFloat writer h; writeFloat writer radius
    | DrawLine(x1, y1, x2, y2, style) ->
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
#endif

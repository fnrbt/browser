/// Lossless, streaming wire format shared by the VM painter and its .NET host.
/// Integers and lengths are signed little-endian 32-bit; floating point values are raw
/// IEEE-754 little-endian bits. Tags below are fixed protocol numbers, not union indexes.
module Browser.VmWire

open Browser.DrawOp

/// The static oracle operation on the VM document dispatcher, in a fresh world.
[<Literal>]
let StaticOracleRequest = 0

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


let private writeList writer writeValue values =
    writeInt writer (List.length values)
    for value in values do writeValue value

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
    let tag n = writer.Byte n
    let f = writeFloat writer
    let s = writeString writer
    match op with
    | Save -> tag 0
    | Restore -> tag 1
    | Translate(x, y) -> tag 2; f x; f y
    | Rotate degrees -> tag 3; f degrees
    | Scale(x, y) -> tag 4; f x; f y
    | Skew(x, y) -> tag 5; f x; f y
    | ConcatMatrix(a, b, c, d, e, g) -> tag 6; f a; f b; f c; f d; f e; f g
    | SetFillColor c -> tag 7; writeColor writer c
    | SetStrokeColor c -> tag 8; writeColor writer c
    | SetLineWidth width -> tag 9; f width
    | SetStrokeCap cap -> tag 10; s cap
    | SetStrokeJoin join -> tag 11; s join
    | SetStrokeDashArray(pattern, offset) -> tag 12; writeList writer f pattern; f offset
    | SetOpacity opacity -> tag 13; f opacity
    | SaveClip(x, y, w, h) -> tag 14; f x; f y; f w; f h
    | SaveClipPath path -> tag 15; s path
    | RestoreClip -> tag 16
    | FillRect(x, y, w, h) -> tag 17; f x; f y; f w; f h
    | StrokeRect(x, y, w, h) -> tag 18; f x; f y; f w; f h
    | FillRoundRect(x, y, w, h, radius) -> tag 19; f x; f y; f w; f h; f radius
    | FillRoundRectPerCorner(x, y, w, h, tl, tr, br, bl) -> tag 20; f x; f y; f w; f h; f tl; f tr; f br; f bl
    | StrokeRoundRect(x, y, w, h, radius) -> tag 21; f x; f y; f w; f h; f radius
    | DrawLine(x1, y1, x2, y2, style) -> tag 22; f x1; f y1; f x2; f y2; writeStyle writer style
    | FillCircle(x, y, radius) -> tag 23; f x; f y; f radius
    | StrokeCircle(x, y, radius) -> tag 24; f x; f y; f radius
    | FillEllipse(cx, cy, rx, ry) -> tag 25; f cx; f cy; f rx; f ry
    | StrokeEllipse(cx, cy, rx, ry) -> tag 26; f cx; f cy; f rx; f ry
    | FillPolygon points -> tag 27; writePoints writer points
    | StrokePolygon points -> tag 28; writePoints writer points
    | StrokePolyline points -> tag 29; writePoints writer points
    | FillPath(path, rule) -> tag 30; s path; writeRule writer rule
    | FillPathWithLinearGradient(path, rule, x1, y1, x2, y2, stops, repeating) ->
        tag 31; s path; writeRule writer rule; f x1; f y1; f x2; f y2; writeStops writer stops; writeBool writer repeating
    | FillPathWithRadialGradient(path, rule, cx, cy, radius, fx, fy, stops, repeating) ->
        tag 32; s path; writeRule writer rule; f cx; f cy; f radius; f fx; f fy; writeStops writer stops; writeBool writer repeating
    | FillPathWithConicGradient(path, rule, angle, cx, cy, stops, repeating) ->
        tag 33; s path; writeRule writer rule; f angle; f cx; f cy; writeStops writer stops; writeBool writer repeating
    | StrokePath path -> tag 34; s path
    | FillText(text, x, y) -> tag 35; s text; f x; f y
    | DrawGlyphs(ids, positions, face, size, weight, italic, fallback) ->
        tag 36; writeGlyphData writer ids positions face size weight italic; s fallback
    | SetFont(families, size, weight, italic) ->
        tag 37; writeFamilies writer families; f size; writeInt writer weight; writeBool writer italic
    | DrawImage(x, y, w, h, bitmap) -> tag 38; f x; f y; f w; f h; writeImage writer imageHandle bitmap
    | DrawImageNearest(x, y, w, h, bitmap) -> tag 39; f x; f y; f w; f h; writeImage writer imageHandle bitmap
    | DrawImageRegion(dx, dy, dw, dh, sx, sy, sw, sh, bitmap) ->
        tag 40; f dx; f dy; f dw; f dh; f sx; f sy; f sw; f sh; writeImage writer imageHandle bitmap
    | DrawBoxShadow(x, y, w, h, ox, oy, blur, spread, color, inset, radius) ->
        tag 41; f x; f y; f w; f h; f ox; f oy; f blur; f spread; writeColor writer color; writeBool writer inset; writeRadius writer radius
    | DrawTextShadow(text, x, y, ox, oy, blur, color) ->
        tag 42; s text; f x; f y; f ox; f oy; f blur; writeColor writer color
    | DrawTextShadowGlyphs(ids, positions, face, size, weight, italic, ox, oy, blur, color) ->
        tag 43; writeGlyphData writer ids positions face size weight italic; f ox; f oy; f blur; writeColor writer color
    | FillLinearGradient(x, y, w, h, angle, stops, radius, repeating) ->
        tag 44; f x; f y; f w; f h; f angle; writeStops writer stops; writeRadius writer radius; writeBool writer repeating
    | FillRadialGradient(x, y, w, h, cx, cy, rx, ry, stops, radius, repeating) ->
        tag 45; f x; f y; f w; f h; f cx; f cy; f rx; f ry; writeStops writer stops; writeRadius writer radius; writeBool writer repeating
    | FillConicGradient(x, y, w, h, angle, atX, atY, stops, radius, repeating) ->
        tag 46; f x; f y; f w; f h; f angle; f atX; f atY; writeStops writer stops; writeRadius writer radius; writeBool writer repeating
    | SaveLayerWithFilters(x, y, w, h, filters) ->
        tag 47; f x; f y; f w; f h; writeList writer (writeFilter writer) filters
    | ApplyBackdropFilter(x, y, w, h, radius, filters) ->
        tag 57; f x; f y; f w; f h; writeRadius writer radius; writeList writer (writeFilter writer) filters
    | SaveLayerWithBlur radius -> tag 48; f radius
    | FillPathWithPattern(path, rule, ops, width, height) ->
        tag 49; s path; writeRule writer rule; writeList writer (writeOp writer imageHandle) ops; f width; f height
    | RestoreLayer -> tag 50
    | SaveClipPathUnion paths ->
        tag 51
        writeList writer (fun (p: ClipFigure) ->
            let a,b,c,d,e,g = p.Matrix
            s p.PathData; writeRule writer p.Rule; f a; f b; f c; f d; f e; f g) paths
    | TranslateViewportFixed -> tag 52
    | TranslateViewportSticky(baseX, baseY, boxW, boxH, left, right, top, bottom, cb, portX, portY, portW, portH) ->
        tag 53
        f baseX; f baseY; f boxW; f boxH
        writeRadius writer left; writeRadius writer right
        writeRadius writer top; writeRadius writer bottom
        match cb with
        | None -> writeBool writer false
        | Some (cbX, cbY, cbW, cbH) ->
            writeBool writer true; f cbX; f cbY; f cbW; f cbH
        f portX; f portY; f portW; f portH
    | SaveMask ops ->
        tag 54; writeList writer (writeOp writer imageHandle) ops
    | SaveMaskLuminance ops ->
        tag 56; writeList writer (writeOp writer imageHandle) ops
    | SaveBlendMode mode ->
        tag 55; s mode
    | DamagePatch(x, y, w, h, bg, ops) ->
        tag 58; f x; f y; f w; f h; writeColor writer bg; writeList writer (writeOp writer imageHandle) ops

let rec private readOp reader resolveImage depth =
    let f () = readFloat reader
    let s () = readString reader
    let color () = readColor reader
    let rule () = readRule reader
    let points () = readPoints reader
    let stops () = readStops reader
    let radius () = readRadius reader
    let image () = readImage reader resolveImage
    let glyphs () = readGlyphData reader
    match byteFrom reader with
    | 0 -> Save
    | 1 -> Restore
    | 2 -> Translate(f (), f ())
    | 3 -> Rotate(f ())
    | 4 -> Scale(f (), f ())
    | 5 -> Skew(f (), f ())
    | 6 -> ConcatMatrix(f (), f (), f (), f (), f (), f ())
    | 7 -> SetFillColor(color ())
    | 8 -> SetStrokeColor(color ())
    | 9 -> SetLineWidth(f ())
    | 10 -> SetStrokeCap(s ())
    | 11 -> SetStrokeJoin(s ())
    | 12 -> SetStrokeDashArray(readList reader 8 f, f ())
    | 13 -> SetOpacity(f ())
    | 14 -> SaveClip(f (), f (), f (), f ())
    | 15 -> SaveClipPath(s ())
    | 16 -> RestoreClip
    | 17 -> FillRect(f (), f (), f (), f ())
    | 18 -> StrokeRect(f (), f (), f (), f ())
    | 19 -> FillRoundRect(f (), f (), f (), f (), f ())
    | 20 -> FillRoundRectPerCorner(f (), f (), f (), f (), f (), f (), f (), f ())
    | 21 -> StrokeRoundRect(f (), f (), f (), f (), f ())
    | 22 -> DrawLine(f (), f (), f (), f (), readStyle reader)
    | 23 -> FillCircle(f (), f (), f ())
    | 24 -> StrokeCircle(f (), f (), f ())
    | 25 -> FillEllipse(f (), f (), f (), f ())
    | 26 -> StrokeEllipse(f (), f (), f (), f ())
    | 27 -> FillPolygon(points ())
    | 28 -> StrokePolygon(points ())
    | 29 -> StrokePolyline(points ())
    | 30 -> FillPath(s (), rule ())
    | 31 -> FillPathWithLinearGradient(s (), rule (), f (), f (), f (), f (), stops (), readBool reader)
    | 32 -> FillPathWithRadialGradient(s (), rule (), f (), f (), f (), f (), f (), stops (), readBool reader)
    | 33 -> FillPathWithConicGradient(s (), rule (), f (), f (), f (), stops (), readBool reader)
    | 34 -> StrokePath(s ())
    | 35 -> FillText(s (), f (), f ())
    | 36 ->
        let ids, positions, face, size, weight, italic = glyphs ()
        DrawGlyphs(ids, positions, face, size, weight, italic, s ())
    | 37 -> SetFont(readFamilies reader, f (), readInt reader, readBool reader)
    | 38 -> DrawImage(f (), f (), f (), f (), image ())
    | 39 -> DrawImageNearest(f (), f (), f (), f (), image ())
    | 40 -> DrawImageRegion(f (), f (), f (), f (), f (), f (), f (), f (), image ())
    | 41 -> DrawBoxShadow(f (), f (), f (), f (), f (), f (), f (), f (), color (), readBool reader, radius ())
    | 42 -> DrawTextShadow(s (), f (), f (), f (), f (), f (), color ())
    | 43 ->
        let ids, positions, face, size, weight, italic = glyphs ()
        DrawTextShadowGlyphs(ids, positions, face, size, weight, italic, f (), f (), f (), color ())
    | 44 -> FillLinearGradient(f (), f (), f (), f (), f (), stops (), radius (), readBool reader)
    | 45 -> FillRadialGradient(f (), f (), f (), f (), f (), f (), f (), f (), stops (), radius (), readBool reader)
    | 46 -> FillConicGradient(f (), f (), f (), f (), f (), f (), f (), stops (), radius (), readBool reader)
    | 47 -> SaveLayerWithFilters(f (), f (), f (), f (), readList reader 9 (fun () -> readFilter reader))
    | 57 -> ApplyBackdropFilter(f (), f (), f (), f (), readRadius reader, readList reader 9 (fun () -> readFilter reader))
    | 48 -> SaveLayerWithBlur(f ())
    | 49 ->
        if depth >= 128 then failwith "Wire pattern nesting limit exceeded"
        FillPathWithPattern(s (), rule (), readList reader 1 (fun () -> readOp reader resolveImage (depth + 1)), f (), f ())
    | 50 -> RestoreLayer
    | 51 ->
        SaveClipPathUnion (readList reader 53 (fun () ->
            let data = s ()
            let fill = rule ()
            { PathData = data; Rule = fill; Matrix = f (), f (), f (), f (), f (), f () }))
    | 52 -> TranslateViewportFixed
    | 53 ->
        let baseX = f ()
        let baseY = f ()
        let boxW = f ()
        let boxH = f ()
        let left = readRadius reader
        let right = readRadius reader
        let top = readRadius reader
        let bottom = readRadius reader
        let cb = if readBool reader then Some (f (), f (), f (), f ()) else None
        let portX = f ()
        let portY = f ()
        let portW = f ()
        let portH = f ()
        TranslateViewportSticky(baseX, baseY, boxW, boxH, left, right, top, bottom, cb, portX, portY, portW, portH)
    | 54 ->
        if depth >= 128 then failwith "Wire mask nesting limit exceeded"
        SaveMask (readList reader 1 (fun () -> readOp reader resolveImage (depth + 1)))
    | 55 ->
        SaveBlendMode (s ())
    | 56 ->
        if depth >= 128 then failwith "Wire mask nesting limit exceeded"
        SaveMaskLuminance (readList reader 1 (fun () -> readOp reader resolveImage (depth + 1)))
    | 58 ->
        if depth >= 128 then failwith "Wire patch nesting limit exceeded"
        DamagePatch(f (), f (), f (), f (), color (), readList reader 1 (fun () -> readOp reader resolveImage (depth + 1)))
    | _ -> failwith "Invalid draw operation tag"

let writeDrawOps (writer: Writer) (imageHandle: obj -> int) (ops: DrawOp list) =
    writeInt writer ops.Length
    let mutable cur = ops
    while not cur.IsEmpty do
        writeOp writer imageHandle cur.Head
        cur <- cur.Tail

let readDrawOps (reader: Reader) (resolveImage: int -> obj) : DrawOp list =
    readList reader 1 (fun () -> readOp reader resolveImage 0)

/// Blob and File (File API §3, §4): byte sequences with a type (and a File's name and
/// modification time), what their constructors make of blob parts, and the conversions between
/// bytes and JS values (strings as UTF-8, ArrayBuffers and views, Uint8Arrays, promises).
module Browser.DomBindings.Files

open Browser
open Browser.DomBindings.Types

/// A Blob, or a File (`IsFile`; then `Name` and `LastModified`, in milliseconds since the epoch).
[<SharedJsObject>]
type BlobState = {
    Bytes: byte[]
    Type: string
    IsFile: bool
    Name: string
    LastModified: int64
}

/// The UTF-8 encoding of a string (lone surrogates become U+FFFD: USVString conversion).
let utf8Encode (text: string) : byte[] =
    let mutable count = 0
    let mutable i = 0
    while i < text.Length do
        let c = int text.[i]
        if c < 0x80 then count <- count + 1
        elif c < 0x800 then count <- count + 2
        elif c >= 0xD800 && c <= 0xDBFF && i + 1 < text.Length && int text.[i + 1] >= 0xDC00 && int text.[i + 1] <= 0xDFFF then
            count <- count + 4
            i <- i + 1
        else count <- count + 3
        i <- i + 1
    let bytes : byte[] = Array.zeroCreate count
    let mutable n = 0
    i <- 0
    while i < text.Length do
        let mutable cp = int text.[i]
        if cp >= 0xD800 && cp <= 0xDBFF && i + 1 < text.Length && int text.[i + 1] >= 0xDC00 && int text.[i + 1] <= 0xDFFF then
            cp <- 0x10000 + ((cp - 0xD800) <<< 10) + (int text.[i + 1] - 0xDC00)
            i <- i + 1
        elif cp >= 0xD800 && cp <= 0xDFFF then cp <- 0xFFFD
        if cp < 0x80 then
            bytes.[n] <- byte cp
            n <- n + 1
        elif cp < 0x800 then
            bytes.[n] <- byte (0xC0 ||| (cp >>> 6))
            bytes.[n + 1] <- byte (0x80 ||| (cp &&& 0x3F))
            n <- n + 2
        elif cp < 0x10000 then
            bytes.[n] <- byte (0xE0 ||| (cp >>> 12))
            bytes.[n + 1] <- byte (0x80 ||| ((cp >>> 6) &&& 0x3F))
            bytes.[n + 2] <- byte (0x80 ||| (cp &&& 0x3F))
            n <- n + 3
        else
            bytes.[n] <- byte (0xF0 ||| (cp >>> 18))
            bytes.[n + 1] <- byte (0x80 ||| ((cp >>> 12) &&& 0x3F))
            bytes.[n + 2] <- byte (0x80 ||| ((cp >>> 6) &&& 0x3F))
            bytes.[n + 3] <- byte (0x80 ||| (cp &&& 0x3F))
            n <- n + 4
        i <- i + 1
    bytes

/// UTF-8 decode (Encoding §4.1 "UTF-8 decode"): a leading BOM is skipped, a malformed sequence
/// becomes U+FFFD.
let utf8Decode (bytes: byte[]) : string =
    let sb = System.Text.StringBuilder()
    let length = bytes.Length
    let mutable i = if length >= 3 && int bytes.[0] = 0xEF && int bytes.[1] = 0xBB && int bytes.[2] = 0xBF then 3 else 0
    while i < length do
        let b = int bytes.[i]
        if b < 0x80 then
            sb.Append(char b) |> ignore
            i <- i + 1
        else
            // The sequence's length and the bounds of its second byte.
            let need, lower, upper =
                if b >= 0xC2 && b <= 0xDF then 1, 0x80, 0xBF
                elif b = 0xE0 then 2, 0xA0, 0xBF
                elif b = 0xED then 2, 0x80, 0x9F
                elif b >= 0xE1 && b <= 0xEF then 2, 0x80, 0xBF
                elif b = 0xF0 then 3, 0x90, 0xBF
                elif b = 0xF4 then 3, 0x80, 0x8F
                elif b >= 0xF1 && b <= 0xF3 then 3, 0x80, 0xBF
                else 0, 0, 0
            if need = 0 then
                sb.Append('�') |> ignore
                i <- i + 1
            else
                let mutable cp = b &&& (if need = 1 then 0x1F elif need = 2 then 0x0F else 0x07)
                let mutable j = 1
                let mutable ok = true
                while ok && j <= need do
                    let at = i + j
                    if at >= length then ok <- false
                    else
                        let c = int bytes.[at]
                        let lo = if j = 1 then lower else 0x80
                        let hi = if j = 1 then upper else 0xBF
                        if c < lo || c > hi then ok <- false
                        else
                            cp <- (cp <<< 6) ||| (c &&& 0x3F)
                            j <- j + 1
                if ok then
                    if cp >= 0x10000 then
                        let v = cp - 0x10000
                        sb.Append(char (0xD800 + (v >>> 10))).Append(char (0xDC00 + (v &&& 0x3FF))) |> ignore
                    else sb.Append(char cp) |> ignore
                    i <- i + need + 1
                else
                    // The bytes read so far are one malformed sequence; the offending byte starts over.
                    sb.Append('�') |> ignore
                    i <- i + j
    sb.ToString()

/// The encoding a label names (Encoding §4.2 "get an encoding"), as its canonical name, for the
/// encodings this decoder has: UTF-8, UTF-16LE, UTF-16BE, windows-1252 (whose labels include
/// latin1, iso-8859-1 and us-ascii), ISO-8859-15 and x-user-defined. None for any other label.
let encodingOfLabel (label: string) : string option =
    match label.Trim([| ' '; '\t'; '\n'; '\012'; '\r' |]).ToLowerInvariant() with
    | "unicode-1-1-utf-8" | "unicode11utf8" | "unicode20utf8" | "utf-8" | "utf8" | "x-unicode20utf8" -> Some "UTF-8"
    | "csunicode" | "iso-10646-ucs-2" | "ucs-2" | "unicode" | "unicodefeff" | "utf-16" | "utf-16le" -> Some "UTF-16LE"
    | "unicodefffe" | "utf-16be" -> Some "UTF-16BE"
    | "ansi_x3.4-1968" | "ascii" | "cp1252" | "cp819" | "csisolatin1" | "ibm819" | "iso-8859-1" | "iso-ir-100"
    | "iso8859-1" | "iso88591" | "iso_8859-1" | "iso_8859-1:1987" | "l1" | "latin1" | "us-ascii" | "windows-1252"
    | "x-cp1252" -> Some "windows-1252"
    | "csisolatin9" | "iso-8859-15" | "iso8859-15" | "iso885915" | "iso_8859-15" | "l9" -> Some "ISO-8859-15"
    | "x-user-defined" -> Some "x-user-defined"
    | _ -> None

/// windows-1252's code points for the bytes 0x80 to 0x9F.
let private windows1252High =
    [| 0x20AC; 0x81; 0x201A; 0x192; 0x201E; 0x2026; 0x2020; 0x2021; 0x2C6; 0x2030; 0x160; 0x2039; 0x152; 0x8D; 0x17D; 0x8F
       0x90; 0x2018; 0x2019; 0x201C; 0x201D; 0x2022; 0x2013; 0x2014; 0x2DC; 0x2122; 0x161; 0x203A; 0x153; 0x9D; 0x17E; 0x178 |]

/// UTF-16 decode from `start` (little- or big-endian): a lone surrogate, or an odd last byte,
/// becomes U+FFFD.
let private utf16Decode (bytes: byte[]) (start: int) (bigEndian: bool) : string =
    let sb = System.Text.StringBuilder()
    let unitAt (i: int) =
        if bigEndian then (int bytes.[i] <<< 8) ||| int bytes.[i + 1] else int bytes.[i] ||| (int bytes.[i + 1] <<< 8)
    let mutable i = start
    while i + 1 < bytes.Length do
        let u = unitAt i
        if u >= 0xD800 && u <= 0xDBFF then
            let next = if i + 3 < bytes.Length then unitAt (i + 2) else -1
            if next >= 0xDC00 && next <= 0xDFFF then
                sb.Append(char u).Append(char (unitAt (i + 2))) |> ignore
                i <- i + 4
            else
                sb.Append('\uFFFD') |> ignore
                i <- i + 2
        elif u >= 0xDC00 && u <= 0xDFFF then
            sb.Append('\uFFFD') |> ignore
            i <- i + 2
        else
            sb.Append(char u) |> ignore
            i <- i + 2
    if i < bytes.Length then sb.Append('\uFFFD') |> ignore
    sb.ToString()

/// Decode (Encoding §6 "decode"): a byte order mark picks UTF-8, UTF-16BE or UTF-16LE (and is
/// not part of the text); otherwise the bytes are decoded as `encoding` (a canonical name).
let decode (encoding: string) (bytes: byte[]) : string =
    let n = bytes.Length
    if n >= 3 && int bytes.[0] = 0xEF && int bytes.[1] = 0xBB && int bytes.[2] = 0xBF then utf8Decode bytes
    elif n >= 2 && int bytes.[0] = 0xFE && int bytes.[1] = 0xFF then utf16Decode bytes 2 true
    elif n >= 2 && int bytes.[0] = 0xFF && int bytes.[1] = 0xFE then utf16Decode bytes 2 false
    else
        match encoding with
        | "UTF-16LE" -> utf16Decode bytes 0 false
        | "UTF-16BE" -> utf16Decode bytes 0 true
        | "windows-1252" | "ISO-8859-15" | "x-user-defined" ->
            let sb = System.Text.StringBuilder(n)
            for b in bytes do
                let b = int b
                let cp =
                    if b < 0x80 then b
                    elif encoding = "x-user-defined" then 0xF780 + b - 0x80
                    elif encoding = "windows-1252" then (if b < 0xA0 then windows1252High.[b - 0x80] else b)
                    else
                        match b with
                        | 0xA4 -> 0x20AC | 0xA6 -> 0x160 | 0xA8 -> 0x161 | 0xB4 -> 0x17D
                        | 0xB8 -> 0x17E | 0xBC -> 0x152 | 0xBD -> 0x153 | 0xBE -> 0x178
                        | _ -> b
                sb.Append(char cp) |> ignore
            sb.ToString()
        | _ -> utf8Decode bytes

/// The charset parameter of a MIME type ("text/plain;charset=utf-16"), if it has one.
let charsetOf (mimeType: string) : string option =
    let parameters = mimeType.Split([| ';' |])
    let mutable found = None
    for k in 1 .. parameters.Length - 1 do
        let parameter = parameters.[k]
        let i = parameter.IndexOf '='
        if found.IsNone && i > 0 && parameter.Substring(0, i).Trim().ToLowerInvariant() = "charset" then
            found <- Some (parameter.Substring(i + 1).Trim().Trim([| '"' |]))
    found

/// A type as Blob keeps it: lowercased, or "" when it has a character outside U+0020-U+007E.
let normalizeType (value: string) =
    if value |> Seq.exists (fun c -> c < ' ' || c > '~') then "" else value.ToLowerInvariant()

let private realm () = (world ()).Realm
let private globalNamed (name: string) = JsInterop.get (realm ()).Global name

let private isObject (value: JsValue) = JsInterop.valueKind value >= 6

/// A new Blob (prototype Blob.prototype).
let newBlob (bytes: byte[]) (contentType: string) : BlobState =
    let blob = { Bytes = bytes; Type = contentType; IsFile = false; Name = ""; LastModified = 0L }
    Binding.setPrototype (realm ()) (JsInterop.ofShared blob) (prototypeNamed "Blob")
    blob

/// The current time in milliseconds since the epoch, as Date.now() gives it.
let now () : int64 =
    let date = globalNamed "Date"
    int64 (JsInterop.toNumber (Binding.callWith (JsInterop.get date "now") date []))

/// A new File (prototype File.prototype).
let newFile (bytes: byte[]) (name: string) (contentType: string) (lastModified: int64) : BlobState =
    let file = { Bytes = bytes; Type = contentType; IsFile = true; Name = name; LastModified = lastModified }
    Binding.setPrototype (realm ()) (JsInterop.ofShared file) (prototypeNamed "File")
    file

let tryBlob (value: JsValue) = JsInterop.tryShared<BlobState> value

/// The bytes an ArrayBuffer or ArrayBufferView holds (a copy), if the value is one.
let bufferSourceBytes (value: JsValue) : byte[] option =
    if not (isObject value) then None
    else
        let arrayBuffer = globalNamed "ArrayBuffer"
        let uint8 = globalNamed "Uint8Array"
        let view =
            if JsInterop.toBoolean (Binding.callWith (JsInterop.get arrayBuffer "isView") arrayBuffer [ value ]) then
                Some (Binding.construct (realm ()) uint8
                        [ JsInterop.get value "buffer"; JsInterop.get value "byteOffset"; JsInterop.get value "byteLength" ])
            elif JsInterop.toBoolean
                    (Binding.callWith (JsInterop.get (JsInterop.get arrayBuffer "prototype") "isPrototypeOf")
                        (JsInterop.get arrayBuffer "prototype") [ value ]) then
                Some (Binding.construct (realm ()) uint8 [ value ])
            else None
        match view with
        | Some v ->
            let length = JsInterop.arrayLength v
            let bytes : byte[] = Array.zeroCreate length
            for i in 0 .. length - 1 do bytes.[i] <- byte (JsInterop.toInt (JsInterop.getIndex v i))
            Some bytes
        | None -> None

/// A new Uint8Array of the bytes.
let toUint8Array (bytes: byte[]) : JsValue =
    let array = Binding.construct (realm ()) (globalNamed "Uint8Array") [ JsInterop.ofInt bytes.Length ]
    for i in 0 .. bytes.Length - 1 do JsInterop.setIndex array i (JsInterop.ofInt (int bytes.[i]))
    array

/// A new ArrayBuffer of the bytes.
let toArrayBuffer (bytes: byte[]) : JsValue = JsInterop.get (toUint8Array bytes) "buffer"

/// A promise resolved with the value.
let resolved (value: JsValue) : JsValue =
    let promise = globalNamed "Promise"
    Binding.callWith (JsInterop.get promise "resolve") promise [ value ]

/// A string's line endings as "native" endings make them (LF: Linux).
let private nativeEndings (text: string) =
    if text.Contains("\r") then text.Replace("\r\n", "\n").Replace("\r", "\n") else text

/// The bytes of the concatenated byte sequences.
let concat (parts: byte[] list) : byte[] =
    let total = parts |> List.sumBy (fun p -> p.Length)
    let bytes : byte[] = Array.zeroCreate total
    let mutable n = 0
    for p in parts do
        for i in 0 .. p.Length - 1 do bytes.[n + i] <- p.[i]
        n <- n + p.Length
    bytes

/// "Process blob parts" (File API §3.1.1): a sequence<BlobPart> (undefined: none) converted
/// and concatenated; strings as UTF-8 (with native line endings when `endings` is "native").
let processBlobParts (iface: string) (parts: JsValue) (endings: string) : byte[] =
    if Binding.isUndefined parts then Array.zeroCreate 0
    else
        if not (isObject parts) then
            Binding.typeError<unit> ("Failed to construct '" + iface + "': The provided value cannot be converted to a sequence.")
        let array = globalNamed "Array"
        let items = Binding.callWith (JsInterop.get array "from") array [ parts ]
        let count = JsInterop.arrayLength items
        let chunks = ResizeArray<byte[]>()
        for i in 0 .. count - 1 do
            let item = JsInterop.getIndex items i
            match tryBlob item with
            | Some blob -> chunks.Add blob.Bytes
            | None ->
                match bufferSourceBytes item with
                | Some bytes -> chunks.Add bytes
                | None ->
                    let text = JsInterop.toString item
                    chunks.Add (utf8Encode (if endings = "native" then nativeEndings text else text))
        concat (List.ofSeq chunks)

/// The type and endings members of a BlobPropertyBag (`endings` must be an EndingType).
let propertyBag (iface: string) (options: JsValue) : string * string =
    let options = Binding.dictionary iface options
    let typeValue = Binding.dictionaryValue options "endings"
    let endings = if Binding.isUndefined typeValue then "transparent" else JsInterop.toString typeValue
    if endings <> "transparent" && endings <> "native" then
        Binding.typeError<unit>
            ("Failed to construct '" + iface + "': Failed to read the 'endings' property from 'BlobPropertyBag': The provided value '"
             + endings + "' is not a valid enum value of type EndingType.")
    let t = Binding.dictionaryValue options "type"
    (if Binding.isUndefined t then "" else normalizeType (JsInterop.toString t)), endings

/// Blob.slice (File API §3.3.1): the bytes from start to end (negative: from the end), clamped.
let slice (blob: BlobState) (start: int64 option) (finish: int64 option) (contentType: string option) : BlobState =
    let size = int64 blob.Bytes.Length
    let relative (value: int64 option) (fallback: int64) =
        match value with
        | None -> fallback
        | Some v when v < 0L -> if size + v > 0L then size + v else 0L
        | Some v -> if v < size then v else size
    let first = relative start 0L
    let last = relative finish size
    let span = if last - first > 0L then last - first else 0L
    let bytes : byte[] = Array.zeroCreate (int span)
    for i in 0 .. int span - 1 do bytes.[i] <- blob.Bytes.[int first + i]
    newBlob bytes (match contentType with Some t -> normalizeType t | None -> "")

/// A ReadableStream of the bytes (one Uint8Array chunk), when the world has ReadableStream.
let stream (bytes: byte[]) : JsValue =
    let ctor = globalNamed "ReadableStream"
    if not (JsInterop.isCallable ctor) then Binding.typeError<JsValue> "ReadableStream is not supported."
    else
        let source = JsInterop.newObject ()
        JsInterop.set source "start" (JsInterop.export1 "start" 1 (fun _ _ controller ->
            if bytes.Length > 0 then Binding.callMethod controller "enqueue" [ toUint8Array bytes ] |> ignore
            Binding.callMethod controller "close" [] |> ignore
            JsInterop.undefined ()))
        Binding.construct (realm ()) ctor [ source ]

/// The bytes as a binary string (one character per byte).
let binaryString (bytes: byte[]) : string =
    let sb = System.Text.StringBuilder(bytes.Length)
    for b in bytes do sb.Append(char (int b)) |> ignore
    sb.ToString()

/// The bytes in base64 (RFC 4648 §4, padded).
let base64 (bytes: byte[]) : string =
    let alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
    let sb = System.Text.StringBuilder()
    let mutable i = 0
    while i + 2 < bytes.Length do
        let n = (int bytes.[i] <<< 16) ||| (int bytes.[i + 1] <<< 8) ||| int bytes.[i + 2]
        sb.Append(alphabet.[(n >>> 18) &&& 63]).Append(alphabet.[(n >>> 12) &&& 63])
          .Append(alphabet.[(n >>> 6) &&& 63]).Append(alphabet.[n &&& 63]) |> ignore
        i <- i + 3
    let rest = bytes.Length - i
    if rest = 1 then
        let n = int bytes.[i] <<< 16
        sb.Append(alphabet.[(n >>> 18) &&& 63]).Append(alphabet.[(n >>> 12) &&& 63]).Append("==") |> ignore
    elif rest = 2 then
        let n = (int bytes.[i] <<< 16) ||| (int bytes.[i + 1] <<< 8)
        sb.Append(alphabet.[(n >>> 18) &&& 63]).Append(alphabet.[(n >>> 12) &&& 63])
          .Append(alphabet.[(n >>> 6) &&& 63]).Append('=') |> ignore
    sb.ToString()

/// A FileList (File API §5): the files, in order. Its object has each file as a read-only,
/// enumerable own property under its index.
[<SharedJsObject>]
type FileListState = { Items: BlobState list }

let tryFileList (value: JsValue) = JsInterop.tryShared<FileListState> value

/// A new FileList of the files.
let newFileList (files: BlobState list) : JsValue =
    let list = { Items = files }
    let value = JsInterop.ofShared list
    let realm = realm ()
    Binding.setPrototype realm value (prototypeNamed "FileList")
    files |> List.iteri (fun i file -> Binding.defineValue realm value (string i) (JsInterop.ofShared file) false true true)
    value

/// A FileReader (File API §6): its state (0 empty, 1 loading, 2 done), result and error; the
/// event target its listeners are on, made when first needed; `Generation` counts the reads,
/// so a read's queued tasks see that it was aborted or replaced.
[<SharedJsObject>]
type FileReaderState = {
    mutable Target: TargetState option
    mutable ReadyState: int
    mutable Result: JsValue
    mutable Error: JsValue
    mutable Generation: int
}

/// The event target of a FileReader.
let readerTarget (reader: FileReaderState) : TargetState =
    match reader.Target with
    | Some t -> t
    | None ->
        let t = newTargetState (JsInterop.ofShared reader) false
        reader.Target <- Some t
        t

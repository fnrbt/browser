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

/// The encoding a label names (Encoding §4.2 "get an encoding"), as its canonical name; None
/// for a label of no encoding.
let encodingOfLabel (label: string) : string option =
    match Encodings.nameOfLabel label with
    | "" -> None
    | name -> Some name

/// Decode (Encoding §6): a byte order mark picks UTF-8 or UTF-16, otherwise `encoding`.
let decode (encoding: string) (bytes: byte[]) : string = Encodings.decode encoding bytes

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

// ---- the drag data store (HTML §6.11.2) ----------------------------------------------------

/// The mode of a drag data store, which a DataTransfer and its items share: 0 read/write (a
/// DataTransfer made by script, dragstart, copy), 1 read-only (drop, paste), 2 protected (the
/// other drag events: types and kinds only), 3 disabled (the event it came with is over).
type DragStoreMode = { mutable Mode: int }

/// An item of a drag data store: a string of a type, or a file.
[<SharedJsObject>]
type DataTransferItemState = {
    Kind: string
    Type: string
    Data: string
    File: BlobState option
    Store: DragStoreMode
    mutable Removed: bool
}

/// A DataTransferItemList: the store's items. Its object has each item as an own property
/// under its index, kept in step with the list.
[<SharedJsObject>]
type DataTransferItemListState = {
    ListStore: DragStoreMode
    Items: ResizeArray<DataTransferItemState>
    mutable Shown: int
    mutable FilesCache: JsValue option
}

/// A DataTransfer: its store's items, drop effect and allowed effects.
[<SharedJsObject>]
type DataTransferState = {
    TransferStore: DragStoreMode
    List: DataTransferItemListState
    mutable DropEffect: string
    mutable EffectAllowed: string
}

let tryDataTransfer (value: JsValue) = JsInterop.tryShared<DataTransferState> value

/// The item list's index properties for its current items (none when disabled).
let syncTransferItems (list: DataTransferItemListState) =
    let realm = realm ()
    let value = JsInterop.ofShared list
    let count = if list.ListStore.Mode = 3 then 0 else list.Items.Count
    for i in 0 .. count - 1 do
        Binding.defineValue realm value (string i) (JsInterop.ofShared list.Items.[i]) false true true
    for i in count .. list.Shown - 1 do
        JsInterop.delete value (string i) |> ignore
    list.Shown <- count
    list.FilesCache <- None

/// A new DataTransfer whose store is in `mode` (its item list's prototype set; a constructed
/// DataTransfer gets its own prototype from new.target).
let newDataTransferState (mode: int) (effectAllowed: string) : DataTransferState =
    let store = { Mode = mode }
    let list = { ListStore = store; Items = ResizeArray<DataTransferItemState>(); Shown = 0; FilesCache = None }
    Binding.setPrototype (realm ()) (JsInterop.ofShared list) (prototypeNamed "DataTransferItemList")
    { TransferStore = store; List = list; DropEffect = "none"; EffectAllowed = effectAllowed }

/// A DataTransfer the host makes for an event (its prototype set).
let newDataTransfer (mode: int) (effectAllowed: string) : DataTransferState =
    let state = newDataTransferState mode effectAllowed
    Binding.setPrototype (realm ()) (JsInterop.ofShared state) (prototypeNamed "DataTransfer")
    state

let private asciiLowercase (text: string) =
    let sb = System.Text.StringBuilder(text.Length)
    for c in text do
        sb.Append(if c >= 'A' && c <= 'Z' then char (int c + 32) else c) |> ignore
    sb.ToString()

/// A format as setData / getData / clearData take it: lowercased, "text" and "url" mapped.
let transferFormat (format: string) =
    match asciiLowercase format with
    | "text" -> "text/plain"
    | "url" -> "text/uri-list"
    | f -> f

/// A new item of the list (its prototype set), appended.
let addTransferItem (list: DataTransferItemListState) (kind: string) (itemType: string) (data: string) (file: BlobState option) =
    let item = { Kind = kind; Type = itemType; Data = data; File = file; Store = list.ListStore; Removed = false }
    Binding.setPrototype (realm ()) (JsInterop.ofShared item) (prototypeNamed "DataTransferItem")
    list.Items.Add item
    syncTransferItems list
    item

/// Removes the items the predicate selects.
let removeTransferItems (list: DataTransferItemListState) (pick: DataTransferItemState -> bool) =
    let mutable i = 0
    while i < list.Items.Count do
        if pick list.Items.[i] then
            list.Items.[i].Removed <- true
            list.Items.RemoveAt i
        else i <- i + 1
    syncTransferItems list

/// setData (HTML §6.11.3): replaces the string item of the format.
let setTransferData (transfer: DataTransferState) (format: string) (data: string) =
    if transfer.TransferStore.Mode = 0 then
        let format = transferFormat format
        removeTransferItems transfer.List (fun item -> item.Kind = "string" && item.Type = format)
        addTransferItem transfer.List "string" format data None |> ignore

/// getData: the string item of the format, "" when protected or there is none.
let getTransferData (transfer: DataTransferState) (format: string) : string =
    let mode = transfer.TransferStore.Mode
    if mode >= 2 then ""
    else
        let format = transferFormat format
        let mutable found = ""
        let mutable i = transfer.List.Items.Count - 1
        while i >= 0 do
            let item = transfer.List.Items.[i]
            if item.Kind = "string" && item.Type = format then found <- item.Data
            i <- i - 1
        found

/// The files of the store, as a FileList (empty when protected or disabled), kept until the
/// items change.
let transferFiles (transfer: DataTransferState) : JsValue =
    let list = transfer.List
    match list.FilesCache with
    | Some files -> files
    | None ->
        let files =
            if list.ListStore.Mode >= 2 then []
            else
                let mutable acc = []
                for i in list.Items.Count - 1 .. -1 .. 0 do
                    match list.Items.[i].File with
                    | Some f when list.Items.[i].Kind = "file" -> acc <- f :: acc
                    | _ -> ()
                acc
        let value = newFileList files
        list.FilesCache <- Some value
        value

/// Ends the event a host-made DataTransfer came with: the store is disabled.
let disableTransfer (transfer: DataTransferState) =
    transfer.TransferStore.Mode <- 3
    syncTransferItems transfer.List

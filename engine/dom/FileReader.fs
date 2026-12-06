/// FileReader (File API §6): reads a Blob in tasks, firing loadstart, progress, load and
/// loadend (abort when aborted). Text is decoded in the encoding asked for (Files.decode).
module Browser.DomImpl.FileReader

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types
open Browser.DomBindings.Files

let receiver (value: JsValue) = JsInterop.tryShared<FileReaderState> value

let construct () : FileReaderState =
    { Target = None; ReadyState = 0; Result = JsInterop.nullValue (); Error = JsInterop.nullValue (); Generation = 0 }

/// Queues a task (a timer of 0 ms).
let private queue (task: unit -> unit) =
    let w = world ()
    let callback = JsInterop.export0 "fileReaderTask" 0 (fun _ _ -> task (); JsInterop.undefined ())
    Binding.callWith (JsInterop.get w.Realm.Global "setTimeout") w.Realm.Global [ callback; JsInterop.ofInt 0 ] |> ignore

/// Fires a progress event at the reader.
let private fire (self: FileReaderState) (eventType: string) (loaded: int) (total: int) =
    let init = JsInterop.newObject ()
    JsInterop.set init "lengthComputable" (JsInterop.ofBoolean true)
    JsInterop.set init "loaded" (JsInterop.ofInt loaded)
    JsInterop.set init "total" (JsInterop.ofInt total)
    let e = Events.construct "ProgressEvent" eventType init
    e.Trusted <- true
    Events.dispatchWith e (ObjectTarget (readerTarget self)) None |> ignore

/// The read operation (File API §6.2.1): the state becomes loading; a task fires loadstart,
/// another progress, then sets the result and fires load and loadend.
let private read (self: FileReaderState) (operation: string) (blobValue: JsValue) (result: byte[] -> JsValue) =
    let blob =
        match tryBlob blobValue with
        | Some b -> b
        | None ->
            Binding.typeError<BlobState>
                ("Failed to execute '" + operation + "' on 'FileReader': parameter 1 is not of type 'Blob'.")
    if self.ReadyState = 1 then
        Binding.throwDomException<unit> "InvalidStateError"
            ("Failed to execute '" + operation + "' on 'FileReader': The object is already busy reading Blobs.")
    self.ReadyState <- 1
    self.Result <- JsInterop.nullValue ()
    self.Error <- JsInterop.nullValue ()
    self.Generation <- self.Generation + 1
    let generation = self.Generation
    let size = blob.Bytes.Length
    queue (fun () ->
        if self.Generation = generation then
            fire self "loadstart" 0 size
            queue (fun () ->
                if self.Generation = generation then
                    fire self "progress" size size
                    if self.Generation = generation then
                        self.ReadyState <- 2
                        self.Result <- result blob.Bytes
                        fire self "load" size size
                        if self.ReadyState <> 1 then fire self "loadend" size size))

let readAsArrayBuffer (self: FileReaderState) (blob: JsValue) = read self "readAsArrayBuffer" blob toArrayBuffer

let readAsBinaryString (self: FileReaderState) (blob: JsValue) =
    read self "readAsBinaryString" blob (fun bytes -> JsInterop.ofString (binaryString bytes))

/// readAsText (File API §6.2.3, "package data" for Text): the encoding the label names, else
/// the one the blob's type's charset names, else UTF-8; a byte order mark overrides it.
let readAsText (self: FileReaderState) (blob: JsValue) (encoding: string option) =
    let chosen =
        match encoding |> Option.bind encodingOfLabel with
        | Some e -> e
        | None ->
            match tryBlob blob |> Option.bind (fun b -> charsetOf b.Type) |> Option.bind encodingOfLabel with
            | Some e -> e
            | None -> "UTF-8"
    read self "readAsText" blob (fun bytes -> JsInterop.ofString (decode chosen bytes))

let readAsDataURL (self: FileReaderState) (blob: JsValue) =
    let contentType =
        match tryBlob blob with
        | Some b when b.Type <> "" -> b.Type
        | _ -> "application/octet-stream"
    read self "readAsDataURL" blob (fun bytes -> JsInterop.ofString ("data:" + contentType + ";base64," + base64 bytes))

/// abort(): a read in progress ends (its tasks do nothing) with abort and loadend.
let abort (self: FileReaderState) =
    if self.ReadyState = 0 || self.ReadyState = 2 then self.Result <- JsInterop.nullValue ()
    else
        self.ReadyState <- 2
        self.Result <- JsInterop.nullValue ()
        self.Generation <- self.Generation + 1
        fire self "abort" 0 0
        if self.ReadyState <> 1 then fire self "loadend" 0 0

let get_readyState (self: FileReaderState) = self.ReadyState
let get_result (self: FileReaderState) = self.Result
let get_error (self: FileReaderState) = self.Error

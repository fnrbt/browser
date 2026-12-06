/// Blob (File API §3): bytes and a type (Files.fs).
module Browser.DomImpl.Blob

open Browser
open Browser.DomBindings
open Browser.DomBindings.Files

let receiver (value: JsValue) = tryBlob value

/// new Blob(blobParts, options).
let construct (blobParts: JsValue) (options: JsValue) : BlobState =
    let contentType, endings = propertyBag "Blob" options
    { Bytes = processBlobParts "Blob" blobParts endings; Type = contentType; IsFile = false; Name = ""; LastModified = 0L }

let get_size (self: BlobState) = int64 self.Bytes.Length
let get_type (self: BlobState) = self.Type

let slice (self: BlobState) (start: int64 option) (finish: int64 option) (contentType: string option) : JsValue =
    JsInterop.ofShared (Files.slice self start finish contentType)

let stream (self: BlobState) : JsValue = Files.stream self.Bytes
let text (self: BlobState) : JsValue = resolved (JsInterop.ofString (utf8Decode self.Bytes))
let arrayBuffer (self: BlobState) : JsValue = resolved (toArrayBuffer self.Bytes)
let bytes (self: BlobState) : JsValue = resolved (toUint8Array self.Bytes)

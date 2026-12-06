/// File (File API §4): a Blob with a name and a modification time (Files.fs).
module Browser.DomImpl.File

open Browser
open Browser.DomBindings
open Browser.DomBindings.Files

let receiver (value: JsValue) =
    match tryBlob value with
    | Some blob when blob.IsFile -> Some blob
    | _ -> None

/// new File(fileBits, fileName, options): lastModified defaults to now.
let construct (fileBits: JsValue) (fileName: string) (options: JsValue) : BlobState =
    let contentType, endings = propertyBag "File" options
    let lastModified =
        let v = Binding.dictionaryValue options "lastModified"
        if Binding.isUndefined v then now () else Binding.toLongLong v
    { Bytes = processBlobParts "File" fileBits endings; Type = contentType; IsFile = true; Name = fileName
      LastModified = lastModified }

let get_name (self: BlobState) = self.Name
let get_lastModified (self: BlobState) = self.LastModified

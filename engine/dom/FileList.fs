/// FileList (File API §5): the files an input element of type file has selected (Files.fs).
module Browser.DomImpl.FileList

open Browser
open Browser.DomBindings
open Browser.DomBindings.Files

let receiver (value: JsValue) = tryFileList value

let get_length (self: FileListState) = int64 self.Items.Length

let item (self: FileListState) (index: int64) : JsValue =
    if index < int64 self.Items.Length then JsInterop.ofShared (List.item (int index) self.Items)
    else JsInterop.nullValue ()

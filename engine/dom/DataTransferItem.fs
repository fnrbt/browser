/// DataTransferItem (HTML §6.11.5): a string or a file of a drag data store.
module Browser.DomImpl.DataTransferItem

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types
open Browser.DomBindings.Files

let receiver (value: JsValue) = JsInterop.tryShared<DataTransferItemState> value

let private live (self: DataTransferItemState) = self.Store.Mode <> 3 && not self.Removed

let get_kind (self: DataTransferItemState) = if live self then self.Kind else ""
let get_type (self: DataTransferItemState) = if live self then self.Type else ""

/// getAsString(callback): a string item's data, to the callback in a task (read/write or
/// read-only store).
let getAsString (self: DataTransferItemState) (callback: JsValue) =
    if JsInterop.isCallable callback && live self && self.Store.Mode <= 1 && self.Kind = "string" then
        let data = self.Data
        let w = world ()
        let task = JsInterop.export0 "dataTransferItemString" 0 (fun _ _ ->
            Binding.callWith callback (JsInterop.undefined ()) [ JsInterop.ofString data ] |> ignore
            JsInterop.undefined ())
        Binding.callWith (JsInterop.get w.Realm.Global "setTimeout") w.Realm.Global [ task; JsInterop.ofInt 0 ] |> ignore

/// getAsFile(): a file item's File (read/write or read-only store), otherwise null.
let getAsFile (self: DataTransferItemState) : JsValue =
    match self.File with
    | Some file when live self && self.Store.Mode <= 1 && self.Kind = "file" -> JsInterop.ofShared file
    | _ -> JsInterop.nullValue ()

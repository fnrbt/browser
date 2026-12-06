/// DataTransfer (HTML §6.11.3): the drag data store of a drag-and-drop operation, a paste or a
/// copy, or one script made (read/write), with its items (Files.fs).
module Browser.DomImpl.DataTransfer

open Browser
open Browser.DomBindings
open Browser.MutableDom
open Browser.DomBindings.Files

let receiver (value: JsValue) = tryDataTransfer value

/// new DataTransfer(): an empty store in read/write mode.
let construct () : DataTransferState = newDataTransferState 0 "none"

let get_dropEffect (self: DataTransferState) = self.DropEffect
let set_dropEffect (self: DataTransferState) (value: string) =
    if value = "none" || value = "copy" || value = "link" || value = "move" then self.DropEffect <- value

let get_effectAllowed (self: DataTransferState) = self.EffectAllowed
let set_effectAllowed (self: DataTransferState) (value: string) =
    if self.TransferStore.Mode = 0 then
        match value with
        | "none" | "copy" | "copyLink" | "copyMove" | "link" | "linkMove" | "move" | "all" | "uninitialized" ->
            self.EffectAllowed <- value
        | _ -> ()

let get_items (self: DataTransferState) : JsValue = JsInterop.ofShared self.List

let setDragImage (self: DataTransferState) (image: DomNode) (x: int) (y: int) =
    ignore self; ignore image; ignore x; ignore y

/// types: the string items' types, then "Files" when there is a file (a frozen array).
let get_types (self: DataTransferState) : JsValue =
    let types = ResizeArray<string>()
    let mutable hasFile = false
    if self.TransferStore.Mode <> 3 then
        for i in 0 .. self.List.Items.Count - 1 do
            let item = self.List.Items.[i]
            if item.Kind = "string" then types.Add item.Type else hasFile <- true
    if hasFile then types.Add "Files"
    let array = JsInterop.newArray types.Count
    for i in 0 .. types.Count - 1 do JsInterop.setIndex array i (JsInterop.ofString types.[i])
    let objectCtor = JsInterop.get (JsInterop.globalThis ()) "Object"
    Binding.callWith (JsInterop.get objectCtor "freeze") objectCtor [ array ]

let getData (self: DataTransferState) (format: string) : string = getTransferData self format
let setData (self: DataTransferState) (format: string) (data: string) = setTransferData self format data

let clearData (self: DataTransferState) (format: string option) =
    if self.TransferStore.Mode = 0 then
        match format with
        | None -> removeTransferItems self.List (fun item -> item.Kind = "string")
        | Some f ->
            let f = transferFormat f
            removeTransferItems self.List (fun item -> item.Kind = "string" && item.Type = f)

let get_files (self: DataTransferState) : JsValue = transferFiles self

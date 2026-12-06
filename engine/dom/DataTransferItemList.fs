/// DataTransferItemList (HTML §6.11.4): the items of a drag data store, each an own property
/// under its index (Files.syncTransferItems).
module Browser.DomImpl.DataTransferItemList

open Browser
open Browser.DomBindings
open Browser.DomBindings.Files

let receiver (value: JsValue) = JsInterop.tryShared<DataTransferItemListState> value

let get_length (self: DataTransferItemListState) = if self.ListStore.Mode = 3 then 0L else int64 self.Items.Count

/// add(data, type) adds a string item (a NotSupportedError when one of the type is there);
/// add(file) a file item. Null unless the store is read/write.
let add (self: DataTransferItemListState) (args: JsValue) : JsValue =
    if self.ListStore.Mode <> 0 then JsInterop.nullValue ()
    else
        let first = Binding.arg args 0
        match tryBlob first with
        | Some file when file.IsFile ->
            let itemType =
                let sb = System.Text.StringBuilder()
                for c in file.Type do sb.Append(if c >= 'A' && c <= 'Z' then char (int c + 32) else c) |> ignore
                sb.ToString()
            JsInterop.ofShared (addTransferItem self "file" itemType "" (Some file))
        | _ ->
            if JsInterop.arrayLength args < 2 then
                Binding.typeError<unit> "Failed to execute 'add' on 'DataTransferItemList': parameter 1 is not of type 'File'."
            let data = Binding.toDOMString first
            let itemType = transferFormat (Binding.toDOMString (Binding.arg args 1))
            let mutable exists = false
            for i in 0 .. self.Items.Count - 1 do
                if self.Items.[i].Kind = "string" && self.Items.[i].Type = itemType then exists <- true
            if exists then
                Binding.throwDomException<unit> "NotSupportedError"
                    ("Failed to execute 'add' on 'DataTransferItemList': An item already exists for type '" + itemType + "'.")
            JsInterop.ofShared (addTransferItem self "string" itemType data None)

let remove (self: DataTransferItemListState) (index: int64) =
    if self.ListStore.Mode <> 0 then
        Binding.throwDomException<unit> "InvalidStateError"
            "Failed to execute 'remove' on 'DataTransferItemList': The list is not in read/write mode."
    if index >= 0L && index < int64 self.Items.Count then
        self.Items.[int index].Removed <- true
        self.Items.RemoveAt(int index)
        syncTransferItems self

let clear (self: DataTransferItemListState) =
    if self.ListStore.Mode = 0 then removeTransferItems self (fun _ -> true)

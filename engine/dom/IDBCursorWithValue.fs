/// IDBCursorWithValue (IndexedDB §4.8): a cursor that also has the record's value.
module Browser.DomImpl.IDBCursorWithValue

open Browser
open Browser.DomBindings.IndexedDb

let receiver (value: JsValue) =
    match JsInterop.tryShared<CursorState> value with
    | Some c when not c.KeyOnly -> Some c
    | _ -> None

let get_value (self: CursorState) = self.Value

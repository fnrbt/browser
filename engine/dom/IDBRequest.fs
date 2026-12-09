/// IDBRequest (IndexedDB §4.2).
module Browser.DomImpl.IDBRequest

open Browser
open Browser.DomBindings
open Browser.DomBindings.IndexedDb

let receiver (value: JsValue) = JsInterop.tryShared<RequestState> value

let get_result (self: RequestState) : JsValue =
    if not self.Done then throwError ("InvalidStateError", "The request has not finished.")
    self.Result

let get_error (self: RequestState) : JsValue =
    if not self.Done then throwError ("InvalidStateError", "The request has not finished.")
    if Binding.isUndefined self.Error then JsInterop.nullValue () else self.Error

let get_source (self: RequestState) = self.Source

let get_transaction (self: RequestState) =
    match self.Transaction with
    | Some tx -> JsInterop.ofShared tx
    | None -> JsInterop.nullValue ()

let get_readyState (self: RequestState) = JsInterop.ofString (if self.Done then "done" else "pending")

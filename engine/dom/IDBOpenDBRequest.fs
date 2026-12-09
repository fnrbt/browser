/// IDBOpenDBRequest (IndexedDB §4.3): what open() and deleteDatabase() return.
module Browser.DomImpl.IDBOpenDBRequest

open Browser
open Browser.DomBindings.IndexedDb

let receiver (value: JsValue) =
    match JsInterop.tryShared<RequestState> value with
    | Some r when r.IsOpenRequest -> Some r
    | _ -> None

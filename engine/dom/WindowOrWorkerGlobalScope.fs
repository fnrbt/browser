/// WindowOrWorkerGlobalScope (HTML §8.6), the members F# implements: indexedDB (IndexedDB §4.1).
module Browser.DomImpl.WindowOrWorkerGlobalScope

open Browser
open Browser.DomBindings

/// The window's IDBFactory ([SameObject]: one per world).
let get_indexedDB (_self: JsValue) = JsInterop.ofShared (IndexedDb.factory ())

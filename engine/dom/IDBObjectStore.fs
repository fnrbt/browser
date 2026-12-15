/// IDBObjectStore (IndexedDB §4.5). No indexes: index(), createIndex() and deleteIndex() are not
/// implemented, and indexNames is empty.
module Browser.DomImpl.IDBObjectStore

open Browser
open Browser.DomBindings
open Browser.DomBindings.IndexedDb

module W = Browser.IdbWire

let receiver (value: JsValue) = JsInterop.tryShared<StoreState> value

let get_name (self: StoreState) = self.Schema.Name

/// Renaming needs a versionchange transaction; renaming inside one is not implemented.
let set_name (self: StoreState) (name: string) =
    checkStore self false
    if name <> self.Schema.Name then
        if self.Tx.Mode <> W.ModeVersionChange then
            throwError ("InvalidStateError", "An object store can be renamed only in a version change transaction.")
        throwError ("NotSupportedError", "Renaming an object store is not implemented.")

let get_keyPath (self: StoreState) = keyPathValue self.Schema.KeyPath
let get_indexNames (self: StoreState) = stringList (storeIndexNames self)
let get_transaction (self: StoreState) = JsInterop.ofShared self.Tx
let get_autoIncrement (self: StoreState) = self.Schema.AutoIncrement

let createIndex (self: StoreState) (name: string) (keyPath: JsValue) (options: JsValue) =
    JsInterop.ofShared (IndexedDb.createIndex self name keyPath options)

let deleteIndex (self: StoreState) (name: string) =
    IndexedDb.deleteIndex self name

let index (self: StoreState) (name: string) =
    JsInterop.ofShared (IndexedDb.openIndex self name)

let put (self: StoreState) (value: JsValue) (key: JsValue) = putValue self value key false
let add (self: StoreState) (value: JsValue) (key: JsValue) = putValue self value key true
let delete (self: StoreState) (query: JsValue) = deleteRecords self query
let clear (self: StoreState) = clearStore self
let get (self: StoreState) (query: JsValue) = getOne self query false
let getKey (self: StoreState) (query: JsValue) = getOne self query true
let getAll (self: StoreState) (query: JsValue) (count: int64 option) = getMany self query count false
let getAllKeys (self: StoreState) (query: JsValue) (count: int64 option) = getMany self query count true
let count (self: StoreState) (query: JsValue) = countRecords self query
let openCursor (self: StoreState) (query: JsValue) (direction: JsValue) = IndexedDb.openCursor self query direction false
let openKeyCursor (self: StoreState) (query: JsValue) (direction: JsValue) = IndexedDb.openCursor self query direction true

/// IDBDatabase (IndexedDB §4.4): a connection.
module Browser.DomImpl.IDBDatabase

open Browser
open Browser.DomBindings
open Browser.DomBindings.IndexedDb

let receiver (value: JsValue) = JsInterop.tryShared<DatabaseState> value

let get_name (self: DatabaseState) = self.Name
let get_version (self: DatabaseState) = int64 self.Version
let get_objectStoreNames (self: DatabaseState) = stringList (sortedStoreNames self.Stores)

let transaction (self: DatabaseState) (storeNames: JsValue) (mode: JsValue) (_options: JsValue) =
    JsInterop.ofShared (IndexedDb.transaction self storeNames mode)

let close (self: DatabaseState) = closeConnection self

let createObjectStore (self: DatabaseState) (name: string) (options: JsValue) =
    JsInterop.ofShared (createStore self name options)

let deleteObjectStore (self: DatabaseState) (name: string) = deleteStore self name

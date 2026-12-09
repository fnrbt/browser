/// IDBTransaction (IndexedDB §4.9).
module Browser.DomImpl.IDBTransaction

open Browser
open Browser.DomBindings
open Browser.DomBindings.IndexedDb

module W = Browser.IdbWire

let receiver (value: JsValue) = JsInterop.tryShared<TxState> value

let get_objectStoreNames (self: TxState) = stringList (transactionStoreNames self)

let get_mode (self: TxState) =
    JsInterop.ofString (
        if self.Mode = W.ModeReadOnly then "readonly"
        elif self.Mode = W.ModeReadWrite then "readwrite"
        else "versionchange")

let get_durability (_self: TxState) = JsInterop.ofString "default"
let get_db (self: TxState) = JsInterop.ofShared self.Db
let get_error (self: TxState) = self.Error
let objectStore (self: TxState) (name: string) = JsInterop.ofShared (transactionStore self name)
let commit (self: TxState) = requestCommit self
let abort (self: TxState) = requestAbort self

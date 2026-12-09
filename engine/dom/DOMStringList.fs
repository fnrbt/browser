/// DOMStringList (HTML §2.7.5): the store names IndexedDB lists; IndexedDb.stringList makes them.
module Browser.DomImpl.DOMStringList

open Browser
open Browser.DomBindings
open Browser.DomBindings.IndexedDb

let receiver (value: JsValue) = JsInterop.tryShared<StringListState> value

let get_length (self: StringListState) = int64 (List.length self.Items)

let item (self: StringListState) (index: int64) : string option =
    if index >= 0L && index < int64 (List.length self.Items) then Some (List.item (int index) self.Items) else None

let contains (self: StringListState) (value: string) = List.contains value self.Items

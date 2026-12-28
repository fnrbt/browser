/// IDBCursor (IndexedDB §4.8): object store and index cursors.
module Browser.DomImpl.IDBCursor

open Browser
open Browser.DomBindings
open Browser.DomBindings.IndexedDb

let receiver (value: JsValue) = JsInterop.tryShared<CursorState> value

let get_source (self: CursorState) = self.Request.Source
let get_direction (self: CursorState) = JsInterop.ofString self.Direction
let get_key (self: CursorState) = match self.Key with Some k -> ofKey k | None -> JsInterop.undefined ()
let get_primaryKey (self: CursorState) = match self.PrimaryKey with Some k -> ofKey k | None -> JsInterop.undefined ()
let get_request (self: CursorState) = JsInterop.ofShared self.Request
let advance (self: CursorState) (count: int64) = cursorAdvance self count
let ``continue`` (self: CursorState) (key: JsValue) = cursorContinue self key

let continuePrimaryKey (self: CursorState) (key: JsValue) (primaryKey: JsValue) =
    cursorContinuePrimaryKey self key primaryKey

let update (self: CursorState) (value: JsValue) = cursorUpdate self value
let delete (self: CursorState) = cursorDelete self

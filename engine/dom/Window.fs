/// Window (HTML §7.2): the global object. Its event handlers are generated onto the global
/// object ([Global]); its listeners are the world's (Events.fs).
module Browser.DomImpl.Window

open Browser
open Browser.DomBindings

let receiver (value: JsValue) = if Events.isWindow value then Some value else None

/// window.event (DOM §2.4, legacy): the event whose listener runs, undefined outside one and
/// in a listener of a shadow tree.
let get_event (_self: JsValue) = Events.currentEvent ()

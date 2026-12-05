/// Window (HTML §7.2): the global object. Its event handlers are generated onto the global
/// object ([Global]); its listeners are the world's (Events.fs).
module Browser.DomImpl.Window

open Browser
open Browser.DomBindings

let receiver (value: JsValue) = if Events.isWindow value then Some value else None

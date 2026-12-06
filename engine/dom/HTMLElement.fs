/// HTMLElement (HTML §3.2.8): so far the event handlers (GlobalEventHandlers,
/// DocumentAndElementEventHandlers), generated onto Events.fs.
module Browser.DomImpl.HTMLElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node

let click (self: DomNode) = Events.click self

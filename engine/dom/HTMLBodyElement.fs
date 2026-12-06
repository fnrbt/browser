/// HTMLBodyElement (HTML §4.3.1): so far its WindowEventHandlers, which act on the window
/// (Events.fs).
module Browser.DomImpl.HTMLBodyElement

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "body"

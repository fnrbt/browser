/// HTMLFrameSetElement (HTML §16.2.2): so far its WindowEventHandlers, which act on the window
/// (Events.fs), as the body element's do.
module Browser.DomImpl.HTMLFrameSetElement

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "frameset"

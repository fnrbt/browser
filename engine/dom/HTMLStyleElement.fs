/// HTML's linked CSS stylesheet of a connected style element.
module Browser.DomImpl.HTMLStyleElement

open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "style"

let get_sheet (self: DomNode) = CssomState.inlineSheet self

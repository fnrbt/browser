/// DocumentFragment (DOM §4.7). Most members are still in the QuoteLang surface.
module Browser.DomImpl.DocumentFragment

open Browser
open Browser.MutableDom

let is (node: DomNode) = nodeKind node = 11

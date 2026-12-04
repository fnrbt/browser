/// Document (DOM §4.5). Most members are still in the QuoteLang surface.
module Browser.DomImpl.Document

open Browser
open Browser.MutableDom

let is (node: DomNode) = nodeKind node = 9

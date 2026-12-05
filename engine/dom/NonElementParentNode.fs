/// The NonElementParentNode mixin (DOM §4.2.4): Document, DocumentFragment.
module Browser.DomImpl.NonElementParentNode

open Browser
open Browser.MutableDom

/// The first element, in tree order, among the descendants whose ID is `elementId`.
let getElementById (self: DomNode) (elementId: string) : DomNode option =
    if elementId = "" then None
    else
        let rec search (node: DomNode) =
            let mutable child = node.firstChild
            let mutable found = None
            while found.IsNone && child.IsSome do
                let c = child.Value
                if nodeKind c = 1 && getAttribute c "id" = Some elementId then found <- Some c
                else found <- search c
                child <- c.nextSibling
            found
        search self

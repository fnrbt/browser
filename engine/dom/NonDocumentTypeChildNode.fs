/// The NonDocumentTypeChildNode mixin (DOM §4.2.7): Element, CharacterData.
module Browser.DomImpl.NonDocumentTypeChildNode

open Browser
open Browser.MutableDom

let get_previousElementSibling (self: DomNode) =
    let mutable current = self.previousSibling
    while current.IsSome && nodeKind current.Value <> 1 do current <- current.Value.previousSibling
    current

let get_nextElementSibling (self: DomNode) =
    let mutable current = self.nextSibling
    while current.IsSome && nodeKind current.Value <> 1 do current <- current.Value.nextSibling
    current

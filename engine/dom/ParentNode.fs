/// The ParentNode mixin (DOM §4.2.6): Element, Document, DocumentFragment. children and the
/// selector methods stay in the QuoteLang surface for now.
module Browser.DomImpl.ParentNode

open Browser
open Browser.MutableDom
open Browser.DomBindings

let private firstElement (start: DomNode option) (forward: bool) =
    let mutable current = start
    while current.IsSome && nodeKind current.Value <> 1 do
        current <- if forward then current.Value.nextSibling else current.Value.previousSibling
    current

let get_firstElementChild (self: DomNode) = firstElement self.firstChild true
let get_lastElementChild (self: DomNode) = firstElement self.lastChild false
let get_childElementCount (self: DomNode) = int64 self.elementChildCount

let prepend (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    let node = Binding.nodesIntoNode ctx (Binding.ownerOf self) nodes
    Binding.callMethod (JsInterop.ofShared self) "insertBefore"
        [ JsInterop.ofShared node; Binding.ofNodeOption self.firstChild ] |> ignore

let append (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    let node = Binding.nodesIntoNode ctx (Binding.ownerOf self) nodes
    Binding.callMethod (JsInterop.ofShared self) "appendChild" [ JsInterop.ofShared node ] |> ignore

let replaceChildren (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    let node = Binding.nodesIntoNode ctx (Binding.ownerOf self) nodes
    VmDom.checkedParent self node
    let target = JsInterop.ofShared self
    while self.lastChild.IsSome do
        Binding.callMethod target "removeChild" [ JsInterop.ofShared self.lastChild.Value ] |> ignore
    Binding.callMethod target "appendChild" [ JsInterop.ofShared node ] |> ignore

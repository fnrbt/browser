/// The ParentNode mixin (DOM §4.2.6): Element, Document, DocumentFragment.
module Browser.DomImpl.ParentNode

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let private firstElement (start: DomNode option) (forward: bool) =
    let mutable current = start
    while current.IsSome && nodeKind current.Value <> 1 do
        current <- if forward then current.Value.nextSibling else current.Value.previousSibling
    current

let get_children (self: DomNode) = Collections.children self
let get_firstElementChild (self: DomNode) = firstElement self.firstChild true
let get_lastElementChild (self: DomNode) = firstElement self.lastChild false
let get_childElementCount (self: DomNode) = int64 self.elementChildCount

let prepend (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    let node = Tree.nodesIntoNode ctx (documentOf self) nodes
    Tree.preInsert ctx "prepend" node self self.firstChild |> ignore

let append (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    let node = Tree.nodesIntoNode ctx (documentOf self) nodes
    Tree.preInsert ctx "append" node self None |> ignore

let replaceChildren (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    let node = Tree.nodesIntoNode ctx (documentOf self) nodes
    Tree.ensurePreInsertionValidity "replaceChildren" node self None
    Tree.replaceAll ctx (Some node) self

/// "Scope-match a selectors string": the selector list, or a SyntaxError.
let private selectorList (operation: string) (selectors: string) =
    let parsed = Query.parseList selectors
    if parsed.IsEmpty then
        Binding.throwDomException<Query.Selector list> "SyntaxError"
            ("Failed to execute '" + operation + "': '" + selectors + "' is not a valid selector.")
    else parsed

let querySelector (self: DomNode) (selectors: string) : DomNode option =
    Query.selectFirst self (selectorList "querySelector" selectors)

let querySelectorAll (self: DomNode) (selectors: string) : JsValue =
    Collections.staticNodeList (Query.selectAll self (selectorList "querySelectorAll" selectors))

/// The ChildNode mixin (DOM §4.2.8): Element, CharacterData, DocumentType.
module Browser.DomImpl.ChildNode

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let private nodesContain (values: JsValue list) (node: DomNode) =
    values |> List.exists (fun value ->
        match JsInterop.tryShared<DomNode> value with
        | Some n -> obj.ReferenceEquals(n, node)
        | None -> false)

let private viableNext (self: DomNode) (nodes: JsValue list) =
    let mutable next = self.nextSibling
    while next.IsSome && nodesContain nodes next.Value do next <- next.Value.nextSibling
    next

let before (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    match treeParent self with
    | None -> ()
    | Some parent ->
        let mutable previous = self.previousSibling
        while previous.IsSome && nodesContain nodes previous.Value do previous <- previous.Value.previousSibling
        let node = Tree.nodesIntoNode ctx (documentOf self) nodes
        let reference =
            match previous with
            | Some p -> p.nextSibling
            | None -> parent.firstChild
        Tree.preInsert ctx "before" node parent reference |> ignore

let after (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    match treeParent self with
    | None -> ()
    | Some parent ->
        let next = viableNext self nodes
        let node = Tree.nodesIntoNode ctx (documentOf self) nodes
        Tree.preInsert ctx "after" node parent next |> ignore

let replaceWith (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    match treeParent self with
    | None -> ()
    | Some parent ->
        let next = viableNext self nodes
        let node = Tree.nodesIntoNode ctx (documentOf self) nodes
        match treeParent self with
        | Some p when obj.ReferenceEquals(p, parent) -> Tree.replace ctx self node parent |> ignore
        | _ -> Tree.preInsert ctx "replaceWith" node parent next |> ignore

let remove (self: DomNode) =
    if (treeParent self).IsSome then Tree.remove self false

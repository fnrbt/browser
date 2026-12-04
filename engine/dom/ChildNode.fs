/// The ChildNode mixin (DOM §4.2.8): Element, CharacterData, DocumentType. Insertion and
/// removal go through the node methods (still in the QuoteLang surface), which run the
/// custom element reactions and mutation records.
module Browser.DomImpl.ChildNode

open Browser
open Browser.MutableDom
open Browser.DomBindings

let private insert (parent: DomNode) (node: DomNode) (reference: DomNode option) =
    Binding.callMethod (JsInterop.ofShared parent) "insertBefore"
        [ JsInterop.ofShared node; Binding.ofNodeOption reference ] |> ignore

let private viableNext (self: DomNode) (nodes: JsValue list) =
    let mutable next = self.nextSibling
    while next.IsSome && Binding.nodesContain nodes next.Value do next <- next.Value.nextSibling
    next

let before (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    match self.parent with
    | None -> ()
    | Some parent ->
        let mutable previous = self.previousSibling
        while previous.IsSome && Binding.nodesContain nodes previous.Value do previous <- previous.Value.previousSibling
        let node = Binding.nodesIntoNode ctx (Binding.ownerOf self) nodes
        let reference =
            match previous with
            | Some p -> p.nextSibling
            | None -> parent.firstChild
        insert parent node reference

let after (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    match self.parent with
    | None -> ()
    | Some parent ->
        let next = viableNext self nodes
        let node = Binding.nodesIntoNode ctx (Binding.ownerOf self) nodes
        insert parent node next

let replaceWith (ctx: VmDom.Context) (self: DomNode) (nodes: JsValue list) =
    match self.parent with
    | None -> ()
    | Some parent ->
        let next = viableNext self nodes
        let node = Binding.nodesIntoNode ctx (Binding.ownerOf self) nodes
        match self.parent with
        | Some p when obj.ReferenceEquals(p, parent) ->
            Binding.callMethod (JsInterop.ofShared parent) "replaceChild"
                [ JsInterop.ofShared node; JsInterop.ofShared self ] |> ignore
        | _ -> insert parent node next

let remove (self: DomNode) =
    match self.parent with
    | Some parent ->
        Binding.callMethod (JsInterop.ofShared parent) "removeChild" [ JsInterop.ofShared self ] |> ignore
    | None -> ()

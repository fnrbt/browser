/// Element (DOM §4.9). Most members are still in the QuoteLang surface.
module Browser.DomImpl.Element

open Browser
open Browser.MutableDom
open Browser.DomBindings

let is (node: DomNode) = nodeKind node = 1

let private validName (name: string) =
    name <> ""
    && not (name |> Seq.exists (fun c ->
        System.Char.IsWhiteSpace c || c = '<' || c = '>' || c = '/' || c = '=' || c = '"' || c = '\'' || c = '\000'))

let toggleAttribute (self: DomNode) (qualifiedName: string) (force: bool option) =
    if not (validName qualifiedName) then
        Binding.throwDomException<unit> "InvalidCharacterError" ("'" + qualifiedName + "' is not a valid attribute name.")
    let name =
        if self.namespaceUri = Some "http://www.w3.org/1999/xhtml" then qualifiedName.ToLowerInvariant() else qualifiedName
    let target = JsInterop.ofShared self
    let present = (getAttribute self name).IsSome
    if not present then
        if force <> Some false then
            Binding.callMethod target "setAttribute" [ JsInterop.ofString name; JsInterop.ofString "" ] |> ignore
            true
        else false
    elif force <> Some true then
        Binding.callMethod target "removeAttribute" [ JsInterop.ofString name ] |> ignore
        false
    else true

/// "Insert adjacent" (DOM §4.9): the node inserted, or None for a missing parent.
let private insertAdjacent (self: DomNode) (position: string) (node: DomNode) : DomNode option =
    let insert (parent: DomNode) (reference: DomNode option) =
        Binding.callMethod (JsInterop.ofShared parent) "insertBefore"
            [ JsInterop.ofShared node; Binding.ofNodeOption reference ] |> ignore
        Some node
    match position.ToLowerInvariant() with
    | "beforebegin" ->
        match self.parent with
        | Some parent -> insert parent (Some self)
        | None -> None
    | "afterbegin" -> insert self self.firstChild
    | "beforeend" -> insert self None
    | "afterend" ->
        match self.parent with
        | Some parent -> insert parent self.nextSibling
        | None -> None
    | _ -> Binding.throwDomException<DomNode option> "SyntaxError" ("'" + position + "' is not a valid position.")

let insertAdjacentElement (self: DomNode) (where: string) (element: DomNode) = insertAdjacent self where element

let insertAdjacentText (ctx: VmDom.Context) (self: DomNode) (where: string) (data: string) =
    let text = VmDom.withOwner ctx (Binding.ownerOf self) (fun () -> createText ctx.Factory data)
    insertAdjacent self where text |> ignore

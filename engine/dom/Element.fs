/// Element (DOM §4.9): names, attributes (Attributes.fs keeps their order and namespaces),
/// the token list of `class`, selectors and the getElementsBy* collections.
module Browser.DomImpl.Element

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = nodeKind node = 1

// ---- names --------------------------------------------------------------------------------------

let get_namespaceURI (self: DomNode) = self.namespaceUri

let get_prefix (self: DomNode) =
    let tag = qualifiedNameOf self
    let colon = tag.IndexOf ':'
    if colon > 0 && self.namespaceUri.IsSome then Some (tag.Substring(0, colon)) else None

let get_localName (self: DomNode) = localNameOf self

let get_tagName (self: DomNode) =
    let tag = qualifiedNameOf self
    if isHtmlElementInHtmlDocument self then tag.ToUpperInvariant() else tag

// ---- attributes ---------------------------------------------------------------------------------

/// The name an attribute method looks for: lowercased on an HTML element.
let private attributeKey (self: DomNode) (qualifiedName: string) =
    if isHtmlElementInHtmlDocument self then qualifiedName.ToLowerInvariant() else qualifiedName

let hasAttributes (self: DomNode) = not (Attributes.names self).IsEmpty

let get_attributes (self: DomNode) = Collections.attributes self

let getAttributeNames (self: DomNode) : JsValue =
    let names = Attributes.names self
    let array = JsInterop.newArray names.Length
    names |> List.iteri (fun i n -> JsInterop.setIndex array i (JsInterop.ofString n))
    array

let getAttribute (self: DomNode) (qualifiedName: string) =
    Attributes.value self (attributeKey self qualifiedName)

let private nsOf (ns: string option) = match ns with Some "" -> None | other -> other

let getAttributeNS (self: DomNode) (ns: string option) (localName: string) =
    match Attributes.findNS self (nsOf ns) localName with
    | Some qualified -> Attributes.value self qualified
    | None -> None

/// `value` is a (TrustedType or DOMString): its string.
let setAttribute (ctx: VmDom.Context) (self: DomNode) (qualifiedName: string) (value: JsValue) =
    let value = JsInterop.toString value
    if not (validName false qualifiedName) then invalidName<unit> qualifiedName
    Attributes.set ctx self (attributeKey self qualifiedName) value None

let setAttributeNS (ctx: VmDom.Context) (self: DomNode) (ns: string option) (qualifiedName: string) (value: JsValue) =
    let value = JsInterop.toString value
    let ns, prefix, local = validateAndExtract ns qualifiedName false
    match Attributes.findNS self ns local with
    | Some existing -> Attributes.set ctx self existing value None
    | None ->
        let name = { Qualified = qualifiedName; Namespace = ns; Prefix = prefix; Local = local }
        Attributes.set ctx self qualifiedName value (if ns.IsSome then Some name else None)

let removeAttribute (ctx: VmDom.Context) (self: DomNode) (qualifiedName: string) =
    Attributes.remove ctx self (attributeKey self qualifiedName)

let removeAttributeNS (ctx: VmDom.Context) (self: DomNode) (ns: string option) (localName: string) =
    match Attributes.findNS self (nsOf ns) localName with
    | Some qualified -> Attributes.remove ctx self qualified
    | None -> ()

let toggleAttribute (ctx: VmDom.Context) (self: DomNode) (qualifiedName: string) (force: bool option) =
    if not (validName false qualifiedName) then invalidName<unit> qualifiedName
    let name = attributeKey self qualifiedName
    let present = (getAttribute self name).IsSome
    if not present then
        if force <> Some false then
            Attributes.set ctx self name "" None
            true
        else false
    elif force <> Some true then
        Attributes.remove ctx self name
        false
    else true

let hasAttribute (self: DomNode) (qualifiedName: string) = (getAttribute self qualifiedName).IsSome

let hasAttributeNS (self: DomNode) (ns: string option) (localName: string) =
    (Attributes.findNS self (nsOf ns) localName).IsSome

let getAttributeNode (self: DomNode) (qualifiedName: string) : JsValue =
    let name = attributeKey self qualifiedName
    if (Attributes.value self name).IsSome then Attributes.attrNode self name else JsInterop.nullValue ()

let getAttributeNodeNS (self: DomNode) (ns: string option) (localName: string) : JsValue =
    match Attributes.findNS self (nsOf ns) localName with
    | Some qualified -> Attributes.attrNode self qualified
    | None -> JsInterop.nullValue ()

let setAttributeNode (ctx: VmDom.Context) (self: DomNode) (attr: JsValue) : JsValue = Attributes.setNode ctx self attr

let setAttributeNodeNS (ctx: VmDom.Context) (self: DomNode) (attr: JsValue) = setAttributeNode ctx self attr

let removeAttributeNode (ctx: VmDom.Context) (self: DomNode) (attr: JsValue) : JsValue =
    let a = Attributes.toAttr attr
    match a.Element with
    | Some element when obj.ReferenceEquals(element, self) ->
        Attributes.remove ctx self a.Name.Qualified
        attr
    | _ -> Binding.throwDomException<JsValue> "NotFoundError" "The attribute is not an attribute of this element."

// ---- reflected attributes -----------------------------------------------------------------------

let get_id (self: DomNode) = Attributes.value self "id" |> Option.defaultValue ""
let set_id (ctx: VmDom.Context) (self: DomNode) (value: string) = Attributes.set ctx self "id" value None
let get_className (self: DomNode) = Attributes.value self "class" |> Option.defaultValue ""
let set_className (ctx: VmDom.Context) (self: DomNode) (value: string) = Attributes.set ctx self "class" value None
let get_classList (self: DomNode) = Collections.tokenList self "class"

// ---- selectors and collections ------------------------------------------------------------------

let private selectorList (operation: string) (selectors: string) =
    let parsed = Query.parseList selectors
    if parsed.IsEmpty then
        Binding.throwDomException<Query.Selector list> "SyntaxError"
            ("Failed to execute '" + operation + "' on 'Element': '" + selectors + "' is not a valid selector.")
    else parsed

let matches (self: DomNode) (selectors: string) =
    Query.matchesSelectorList (Some self) self (selectorList "matches" selectors)

let webkitMatchesSelector (self: DomNode) (selectors: string) =
    Query.matchesSelectorList (Some self) self (selectorList "webkitMatchesSelector" selectors)

let closest (self: DomNode) (selectors: string) : DomNode option =
    Query.closestFrom self (selectorList "closest" selectors)

let getElementsByTagName (self: DomNode) (qualifiedName: string) = Collections.byTagName self qualifiedName

let getElementsByTagNameNS (self: DomNode) (ns: string option) (localName: string) =
    Collections.byTagNameNS self (nsOf ns) localName

let getElementsByClassName (self: DomNode) (classNames: string) = Collections.byClassName self classNames

// ---- insertAdjacent -----------------------------------------------------------------------------

/// "Insert adjacent" (DOM §4.9): the node inserted, or None for a missing parent.
let private insertAdjacent (ctx: VmDom.Context) (self: DomNode) (position: string) (node: DomNode) : DomNode option =
    let insert (parent: DomNode) (reference: DomNode option) =
        Tree.preInsert ctx "insertAdjacentElement" node parent reference |> ignore
        Some node
    match position.ToLowerInvariant() with
    | "beforebegin" ->
        match treeParent self with
        | Some parent -> insert parent (Some self)
        | None -> None
    | "afterbegin" -> insert self self.firstChild
    | "beforeend" -> insert self None
    | "afterend" ->
        match treeParent self with
        | Some parent -> insert parent self.nextSibling
        | None -> None
    | _ -> Binding.throwDomException<DomNode option> "SyntaxError" ("'" + position + "' is not a valid position.")

let insertAdjacentElement (ctx: VmDom.Context) (self: DomNode) (where: string) (element: DomNode) =
    insertAdjacent ctx self where element

let insertAdjacentText (ctx: VmDom.Context) (self: DomNode) (where: string) (data: string) =
    let text = VmDom.withOwner ctx (documentOf self) (fun () -> createText ctx.Factory data)
    insertAdjacent ctx self where text |> ignore

// ---- markup (HTML §8.5: innerHTML, outerHTML, insertAdjacentHTML) ---------------------------------

/// The fragment parsing algorithm with `context`: the parsed nodes in a new DocumentFragment of
/// the context's node document (their scripts never run). A script or style context takes the
/// markup as its text.
let private parseFragment (ctx: VmDom.Context) (context: DomNode) (markup: string) : DomNode =
    let document = documentOf context
    let nodes =
        match context.kind with
        | ElementNode (("script" | "style"), _, _, _) ->
            if markup = "" then [] else [ VmDom.withOwner ctx document (fun () -> createText ctx.Factory markup) ]
        | _ -> VmDom.parseFragment ctx document markup
    let fragment = VmDom.withOwner ctx document (fun () -> createElement ctx.Factory "#fragment" [])
    suppressed (fun () -> for n in nodes do appendChild fragment n)
    fragment

/// Elements the markup members put into a tree that is not connected are upgraded too (as
/// customElements.upgrade would): connected ones are upgraded by insertion.
let private upgradeDisconnected (roots: DomNode list) =
    for root in roots do
        if not (isConnected root) then Reactions.tryUpgradeTree root

/// innerHTML: the children serialized (a template's content).
let get_innerHTML (self: DomNode) : JsValue = JsInterop.ofString (serializeInnerHTML self)

/// innerHTML = value: the fragment parsed with this element as the context replaces all children
/// (of a template, the children of its content, never of the template itself): one childList
/// record with every removed and added node.
let set_innerHTML (ctx: VmDom.Context) (self: DomNode) (value: JsValue) =
    let target = match self.templateContent with Some content -> content | None -> self
    let fragment = parseFragment ctx self (Binding.toDOMStringLegacyNull value)
    Tree.replaceAll ctx (Some fragment) target
    upgradeDisconnected [ self ]

/// ShadowRoot.innerHTML (HTML §8.5): the root's children serialized; setting it parses the
/// markup with the host as the context and replaces the root's children.
let get_shadowRootInnerHTML (root: DomNode) : JsValue = JsInterop.ofString (serializeInnerHTML root)

let set_shadowRootInnerHTML (ctx: VmDom.Context) (root: DomNode) (value: JsValue) =
    let context = match root.parent with Some host -> host | None -> root
    let fragment = parseFragment ctx context (Binding.toDOMStringLegacyNull value)
    let nodes = fragment.children
    Tree.replaceAll ctx (Some fragment) root
    upgradeDisconnected nodes

let get_outerHTML (self: DomNode) : JsValue = JsInterop.ofString (serializeOuterHTML self)

/// outerHTML = value: the fragment parsed with the parent as the context replaces this element
/// (one record); nothing without a parent, NoModificationAllowedError under the document.
let set_outerHTML (ctx: VmDom.Context) (self: DomNode) (value: JsValue) =
    match treeParent self with
    | None -> ()
    | Some parent when nodeKind parent = 9 ->
        Binding.throwDomException<unit> "NoModificationAllowedError"
            "Failed to set the 'outerHTML' property on 'Element': This element's parent is of type '#document'."
    | Some parent ->
        let fragment = parseFragment ctx parent (Binding.toDOMStringLegacyNull value)
        let nodes = fragment.children
        Tree.replace ctx self fragment parent |> ignore
        upgradeDisconnected nodes

/// insertAdjacentHTML: the fragment parsed with the element (afterbegin, beforeend) or its parent
/// (beforebegin, afterend) as the context, inserted there (one record).
let insertAdjacentHTML (ctx: VmDom.Context) (self: DomNode) (position: string) (markup: JsValue) =
    let markup = JsInterop.toString markup
    let outside () =
        match treeParent self with
        | Some parent when nodeKind parent <> 9 -> parent
        | _ ->
            Binding.throwDomException<DomNode> "NoModificationAllowedError"
                "Failed to execute 'insertAdjacentHTML' on 'Element': The element has no parent."
    let context, parent, reference =
        match position.ToLowerInvariant() with
        | "beforebegin" -> let p = outside () in p, p, Some self
        | "afterbegin" -> self, self, self.firstChild
        | "beforeend" -> self, self, None
        | "afterend" -> let p = outside () in p, p, self.nextSibling
        | _ ->
            Binding.throwDomException<DomNode * DomNode * DomNode option> "SyntaxError"
                ("Failed to execute 'insertAdjacentHTML' on 'Element': The value provided ('" + position
                 + "') is not one of 'beforeBegin', 'afterBegin', 'beforeEnd', or 'afterEnd'.")
    let fragment = parseFragment ctx context markup
    let nodes = fragment.children
    Tree.preInsert ctx "insertAdjacentHTML" fragment parent reference |> ignore
    upgradeDisconnected nodes

/// assignedSlot (DOM §4.2.9, Slottable): the slot it is assigned to, unless in a closed tree.
let get_assignedSlot (self: DomNode) = Events.slotOf self

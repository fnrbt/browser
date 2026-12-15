/// Document (DOM §4.5): creating nodes, importing and adopting them, the document element and
/// (HTML §3.1.4) head and body.
module Browser.DomImpl.Document

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = nodeKind node = 9

let private firstElementChild (node: DomNode) =
    let mutable child = node.firstChild
    while child.IsSome && nodeKind child.Value <> 1 do child <- child.Value.nextSibling
    child

let get_documentElement (self: DomNode) = firstElementChild self

/// document.cookie (HTML §3.1.5): the cookies of the document's URL, through the host's jar.
/// A document without a browsing context (made by DOMImplementation or DOMParser) has none.
let get_cookie (ctx: VmDom.Context) (self: DomNode) =
    if obj.ReferenceEquals(self, ctx.Document) then ctx.Cookie () else ""

let set_cookie (ctx: VmDom.Context) (self: DomNode) (value: string) =
    if obj.ReferenceEquals(self, ctx.Document) then ctx.SetCookie value

let get_doctype (self: DomNode) =
    self.children |> List.tryFind (fun child -> nodeKind child = 10)

let private htmlChild (parent: DomNode option) (test: string -> bool) =
    match parent with
    | Some p ->
        p.children |> List.tryFind (fun c -> isHtmlElement c && test (localNameOf c))
    | None -> None

let private htmlRoot (self: DomNode) =
    match get_documentElement self with
    | Some root when isHtmlElement root && localNameOf root = "html" -> Some root
    | _ -> None

let get_head (self: DomNode) = htmlChild (htmlRoot self) (fun n -> n = "head")

let get_body (self: DomNode) = htmlChild (htmlRoot self) (fun n -> n = "body" || n = "frameset")

/// The focused element retargeted out of its shadow trees (HTML "activeElement").
let get_activeElement (ctx: VmDom.Context) (self: DomNode) =
    let rec inDocument (focused: DomNode) (node: DomNode) =
        if obj.ReferenceEquals(node, self) then Some focused
        else
            match node.parent with
            | Some parent -> inDocument (if isShadowRoot node then parent else focused) parent
            | None -> None
    let focused =
        if obj.ReferenceEquals(self, ctx.Document) then
            ctx.FocusedElement () |> Option.bind (fun node -> inDocument node node)
        else None
    match focused with
    | Some _ -> focused
    | None ->
        match get_body self with
        | Some _ as body -> body
        | None -> get_documentElement self

/// The focused element retargeted within this shadow tree, or None if focus is outside it.
let get_shadowRootActiveElement (ctx: VmDom.Context) (self: DomNode) =
    let rec inDoc (node: DomNode) =
        if obj.ReferenceEquals(node, ctx.Document) then true
        else match node.parent with Some p -> inDoc p | None -> false
    let rec inShadowRoot (focused: DomNode) (node: DomNode) =
        if obj.ReferenceEquals(node, self) then
            if obj.ReferenceEquals(focused, self) then None else Some focused
        else
            match node.parent with
            | Some parent -> inShadowRoot (if isShadowRoot node then parent else focused) parent
            | None -> None
    if inDoc self then
        ctx.FocusedElement () |> Option.bind (fun node -> inShadowRoot node node)
    else None

let set_body (ctx: VmDom.Context) (self: DomNode) (value: DomNode option) =
    match value with
    | Some element when isHtmlElement element && (localNameOf element = "body" || localNameOf element = "frameset") ->
        match get_body self with
        | Some current when obj.ReferenceEquals(current, element) -> ()
        | Some current -> Tree.replace ctx current element current.parent.Value |> ignore
        | None ->
            match get_documentElement self with
            | Some root -> Tree.append ctx element root |> ignore
            | None -> Binding.throwDomException<unit> "HierarchyRequestError" "The document has no document element."
    | _ -> Binding.throwDomException<unit> "HierarchyRequestError" "The new body must be a 'body' or 'frameset' element."

let getElementsByTagName (self: DomNode) (qualifiedName: string) = Collections.byTagName self qualifiedName

let getElementsByTagNameNS (self: DomNode) (ns: string option) (localName: string) =
    Collections.byTagNameNS self (match ns with Some "" -> None | other -> other) localName

let getElementsByClassName (self: DomNode) (classNames: string) = Collections.byClassName self classNames

let getElementsByName (self: DomNode) (elementName: string) = Collections.byName self elementName

/// The `is` member of an ElementCreationOptions argument.
let private isOption (options: JsValue) =
    if JsInterop.valueKind options >= 6 then
        let value = JsInterop.get options "is"
        if Binding.isUndefined value then None else Some (JsInterop.toString value)
    else None

let createElement (ctx: VmDom.Context) (self: DomNode) (localName: string) (options: JsValue) =
    if not (validName true localName) then invalidName<unit> localName
    // DOM createElement steps 2 and 4: lowercase in an HTML document; the HTML namespace in an
    // HTML document (or an XHTML one, which we do not make), otherwise null.
    let html = isHtmlDocument self
    Reactions.createElement ctx self (if html then localName.ToLowerInvariant() else localName)
        (if html then Some htmlNamespace else None) (isOption options) true

let createElementNS (ctx: VmDom.Context) (self: DomNode) (ns: string option) (qualifiedName: string) (options: JsValue) =
    let ns, _, _ = validateAndExtract ns qualifiedName true
    Reactions.createElement ctx self qualifiedName ns (isOption options) true

let createDocumentFragment (ctx: VmDom.Context) (self: DomNode) =
    VmDom.withOwner ctx self (fun () -> MutableDom.createElement ctx.Factory "#fragment" [])

let createTextNode (ctx: VmDom.Context) (self: DomNode) (data: string) =
    VmDom.withOwner ctx self (fun () -> createText ctx.Factory data)

let createComment (ctx: VmDom.Context) (self: DomNode) (data: string) =
    VmDom.withOwner ctx self (fun () -> MutableDom.createComment ctx.Factory data)

/// createRange (DOM §4.5): a Range collapsed at (this document, 0).
let createRange (self: DomNode) : JsValue = JsInterop.ofShared (AbstractRange.newRange self)

let createAttribute (self: DomNode) (localName: string) : JsValue =
    if not (validName false localName) then invalidName<unit> localName
    let name = if isHtmlDocument self then localName.ToLowerInvariant() else localName
    JsInterop.ofShared
        (Attributes.newAttr { Qualified = name; Namespace = None; Prefix = None; Local = name } None "" self)

let createAttributeNS (self: DomNode) (ns: string option) (qualifiedName: string) : JsValue =
    let ns, prefix, local = validateAndExtract ns qualifiedName false
    JsInterop.ofShared
        (Attributes.newAttr { Qualified = qualifiedName; Namespace = ns; Prefix = prefix; Local = local } None "" self)

/// importNode(node, options): a clone in this document; `options` is `deep` or
/// ImportNodeOptions (deep unless `selfOnly`).
let importNode (ctx: VmDom.Context) (self: DomNode) (node: DomNode) (options: JsValue) =
    if nodeKind node = 9 || isShadowRoot node then
        Binding.throwDomException<DomNode> "NotSupportedError" "Failed to execute 'importNode' on 'Document': The node provided is a document or shadow root."
    else
        let kind = JsInterop.valueKind options
        let deep =
            if kind >= 6 then not (JsInterop.toBoolean (JsInterop.get options "selfOnly"))
            else JsInterop.toBoolean options
        Tree.clone ctx node self deep

let adoptNode (self: DomNode) (node: DomNode) =
    if nodeKind node = 9 then
        Binding.throwDomException<DomNode> "NotSupportedError" "Failed to execute 'adoptNode' on 'Document': The node provided is a document."
    elif isShadowRoot node then
        Binding.throwDomException<DomNode> "HierarchyRequestError" "Failed to execute 'adoptNode' on 'Document': The node provided is a shadow root."
    else
        Tree.adopt node self
        node

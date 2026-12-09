/// Node (DOM §4.4). The tree mutation algorithms are engine/dom/Tree.fs.
module Browser.DomImpl.Node

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let private isShadowRoot (node: DomNode) =
    match node.kind with
    | ElementNode ("#shadow-root", _, _, _) -> true
    | _ -> false

let get_nodeType (self: DomNode) = nodeKind self

let get_nodeName (self: DomNode) =
    match self.kind with
    | TextNode _ -> "#text"
    | CommentNode _ -> "#comment"
    | ElementNode ("#document", _, _, _) -> "#document"
    | ElementNode ("#doctype", attrs, _, _) -> attrs.["name"]
    | ElementNode (("#fragment" | "#shadow-root"), _, _, _) -> "#document-fragment"
    | ElementNode (tag, _, _, _) ->
        if isHtmlElementInHtmlDocument self then tag.ToUpperInvariant() else tag

let get_baseURI (ctx: VmDom.Context) (_self: DomNode) = ctx.ResolveUrl ""

let get_parentNode (self: DomNode) =
    if isShadowRoot self then None else self.parent

let get_parentElement (self: DomNode) =
    match get_parentNode self with
    | Some parent when nodeKind parent = 1 -> Some parent
    | _ -> None

let hasChildNodes (self: DomNode) = self.childCount > 0
let get_firstChild (self: DomNode) = self.firstChild
let get_lastChild (self: DomNode) = self.lastChild
let get_previousSibling (self: DomNode) = self.previousSibling
let get_nextSibling (self: DomNode) = self.nextSibling

let get_ownerDocument (self: DomNode) =
    if nodeKind self = 9 then None else self.ownerDocument

let get_nodeValue (self: DomNode) =
    match self.kind with
    | TextNode data | CommentNode data -> Some data
    | _ -> None

let get_textContent (self: DomNode) =
    match self.kind with
    | TextNode data | CommentNode data -> Some data
    | _ when nodeKind self = 9 || nodeKind self = 10 -> None
    | _ -> Some (getTextContent self)

let isSameNode (self: DomNode) (other: DomNode option) =
    match other with
    | Some o -> obj.ReferenceEquals(self, o)
    | None -> false

/// Merges adjacent Text children and removes empty ones, through the whole subtree.
let rec normalize (ctx: VmDom.Context) (self: DomNode) =
    let mutable child = self.firstChild
    while child.IsSome do
        let node = child.Value
        let next = node.nextSibling
        match node.kind with
        | TextNode data ->
            let mutable text = data
            let mutable following = next
            let mutable merged = []
            while following.IsSome && nodeKind following.Value = 3 do
                let n = following.Value
                match n.kind with TextNode more -> text <- text + more | _ -> ()
                merged <- n :: merged
                following <- n.nextSibling
            if text = "" then removeChild self node
            else
                if text <> data then setCharacterData node text
                for n in List.rev merged do removeChild self n
            child <- following
        | _ ->
            normalize ctx node
            child <- next
    VmDom.notifyScriptMutation ctx self

/// The root of the node's tree (a shadow root is a root unless composed).
let private root (node: DomNode) =
    let mutable current = node
    while current.parent.IsSome && not (isShadowRoot current) do current <- current.parent.Value
    current

let private ancestors (node: DomNode) =
    let mutable chain = [ node ]
    let mutable current = node
    while current.parent.IsSome && not (isShadowRoot current) do
        current <- current.parent.Value
        chain <- current :: chain
    chain

let compareDocumentPosition (self: DomNode) (other: DomNode) =
    if obj.ReferenceEquals(self, other) then 0
    elif not (obj.ReferenceEquals(root self, root other)) then
        // Disconnected: implementation specific but consistent (by node id).
        0x01 ||| 0x20 ||| (if other.id < self.id then 0x02 else 0x04)
    else
        let a = ancestors self
        let b = ancestors other
        if List.exists (fun n -> obj.ReferenceEquals(n, other)) a then 0x08 ||| 0x02
        elif List.exists (fun n -> obj.ReferenceEquals(n, self)) b then 0x10 ||| 0x04
        else
            // First differing ancestors; their order among the common parent's children decides.
            let rec diverge (xs: DomNode list) (ys: DomNode list) =
                match xs, ys with
                | x :: xt, y :: yt when obj.ReferenceEquals(x, y) -> diverge xt yt
                | x :: _, y :: _ -> x, y
                | _ -> self, other
            let x, y = diverge a b
            let mutable sibling = x.nextSibling
            let mutable after = false
            while sibling.IsSome && not after do
                after <- obj.ReferenceEquals(sibling.Value, y)
                sibling <- sibling.Value.nextSibling
            if after then 0x04 else 0x02

// Namespace lookup (DOM §4.4 "locate a namespace" / "locate a namespace prefix").
let private xmlnsAttribute (element: DomNode) (prefix: string option) =
    let name = match prefix with Some p -> "xmlns:" + p | None -> "xmlns"
    getAttribute element name

let private elementOf (self: DomNode) =
    match nodeKind self with
    | 1 -> Some self
    | 9 ->
        let mutable child = self.firstChild
        while child.IsSome && nodeKind child.Value <> 1 do child <- child.Value.nextSibling
        child
    | 11 -> None
    | _ -> get_parentElement self

let private elementPrefix (element: DomNode) =
    match element.kind with
    | ElementNode (tag, _, _, _) when tag.Contains ":" -> Some (tag.Substring(0, tag.IndexOf ':'))
    | _ -> None

let rec private locateNamespace (element: DomNode) (prefix: string option) : string option =
    match prefix with
    | Some "xml" -> Some "http://www.w3.org/XML/1998/namespace"
    | Some "xmlns" -> Some "http://www.w3.org/2000/xmlns/"
    | _ ->
        if element.namespaceUri.IsSome && elementPrefix element = prefix then element.namespaceUri
        else
            match xmlnsAttribute element prefix with
            | Some "" -> None
            | Some value -> Some value
            | None ->
                match get_parentElement element with
                | Some parent -> locateNamespace parent prefix
                | None -> None

let lookupNamespaceURI (self: DomNode) (prefix: string option) =
    let prefix = match prefix with Some "" -> None | p -> p
    match elementOf self with
    | Some element -> locateNamespace element prefix
    | None -> None

let lookupPrefix (self: DomNode) (namespaceUri: string option) =
    match namespaceUri with
    | None | Some "" -> None
    | Some ns ->
        let rec search (element: DomNode) =
            if element.namespaceUri = Some ns && (elementPrefix element).IsSome then elementPrefix element
            else
                let declared =
                    match element.kind with
                    | ElementNode (_, attrs, _, _) ->
                        attrs |> Map.toList |> List.tryPick (fun (name, value) ->
                            if name.StartsWith "xmlns:" && value = ns then Some (name.Substring 6) else None)
                    | _ -> None
                match declared with
                | Some p -> Some p
                | None ->
                    match get_parentElement element with
                    | Some parent -> search parent
                    | None -> None
        match elementOf self with
        | Some element -> search element
        | None -> None

let isDefaultNamespace (self: DomNode) (namespaceUri: string option) =
    let ns = match namespaceUri with Some "" -> None | n -> n
    lookupNamespaceURI self None = ns

// ---- tree ----------------------------------------------------------------------------------------

let get_isConnected (self: DomNode) = isConnected self

let get_childNodes (self: DomNode) = Collections.childNodes self

let set_nodeValue (ctx: VmDom.Context) (self: DomNode) (value: string option) =
    match self.kind with
    | TextNode _ | CommentNode _ ->
        setCharacterData self (Option.defaultValue "" value)
        VmDom.notifyScriptMutation ctx self
    | _ -> ()

let set_textContent (ctx: VmDom.Context) (self: DomNode) (value: string option) =
    let value = Option.defaultValue "" value
    match self.kind with
    | TextNode _ | CommentNode _ ->
        setCharacterData self value
        VmDom.notifyScriptMutation ctx self
    | _ when nodeKind self = 9 || nodeKind self = 10 -> ()
    | _ -> Tree.stringReplaceAll ctx value self

let insertBefore (ctx: VmDom.Context) (self: DomNode) (node: DomNode) (child: DomNode option) =
    Tree.preInsert ctx "insertBefore" node self child

let appendChild (ctx: VmDom.Context) (self: DomNode) (node: DomNode) = Tree.append ctx node self

let replaceChild (ctx: VmDom.Context) (self: DomNode) (node: DomNode) (child: DomNode) = Tree.replace ctx child node self

let removeChild (self: DomNode) (child: DomNode) = Tree.preRemove child self

let cloneNode (ctx: VmDom.Context) (self: DomNode) (deep: bool) =
    Tree.clone ctx self (documentOf self) deep

/// Inclusive descendant.
let contains (self: DomNode) (other: DomNode option) =
    match other with
    | None -> false
    | Some node ->
        let mutable current = Some node
        let mutable found = false
        while current.IsSome && not found do
            found <- obj.ReferenceEquals(current.Value, self)
            current <- treeParent current.Value
        found

/// "Equals" (DOM §4.4).
let rec private equals (a: DomNode) (b: DomNode) =
    nodeKind a = nodeKind b
    && (match a.kind, b.kind with
        | TextNode x, TextNode y -> x = y
        | CommentNode x, CommentNode y -> x = y
        | ElementNode (ta, _, _, _), ElementNode (tb, _, _, _) ->
            ta = tb && a.namespaceUri = b.namespaceUri
            && (let ea = Attributes.entries a
                let eb = Attributes.entries b
                ea.Length = eb.Length
                && ea |> List.forall (fun (name, value, ns) ->
                    eb |> List.exists (fun (n, v, s) -> n = name && v = value && s = ns)))
        | _ -> false)
    && a.childCount = b.childCount
    && childrenEqual a.firstChild b.firstChild

and private childrenEqual (a: DomNode option) (b: DomNode option) =
    match a, b with
    | Some x, Some y -> equals x y && childrenEqual x.nextSibling y.nextSibling
    | None, None -> true
    | _ -> false

let isEqualNode (self: DomNode) (other: DomNode option) =
    match other with
    | Some o -> equals self o
    | None -> false

/// The root, or with `composed` the shadow-including root.
let getRootNode (self: DomNode) (options: JsValue) =
    let composed =
        not (JsInterop.isNullOrUndefined options) && JsInterop.valueKind options >= 6
        && JsInterop.toBoolean (JsInterop.get options "composed")
    let mutable current = self
    let mutable next = if composed then self.parent else treeParent self
    while next.IsSome do
        current <- next.Value
        next <- if composed then current.parent else treeParent current
    current

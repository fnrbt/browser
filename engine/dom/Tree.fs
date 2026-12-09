/// The tree mutation algorithms of DOM §4.2.3 (ensure pre-insertion validity, pre-insert,
/// insert, append, replace, replace all, pre-remove, remove) and adopt (§4.5), cloning (§4.4)
/// and "convert nodes into a node" (§4.2.6), over the tree's primitives (MutableDom).
///
/// The primitives notify the tree's hooks: layout and membership (VmDocument), and the
/// bindings' own hook (Install.fs), which adds transient observers on removal and queues the
/// custom element reactions of nodes becoming connected or disconnected. Their mutation records
/// are suppressed here: these algorithms queue the records the specification asks for (one per
/// insert of a fragment's children, one for a replace, one for a replace all).
module Browser.DomBindings.Tree

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let isFragment (node: DomNode) =
    match node.kind with
    | ElementNode ("#fragment", _, _, _) -> true
    | _ -> false

let private isCharacterData (node: DomNode) = match node.kind with TextNode _ | CommentNode _ -> true | _ -> false

/// `ancestor` is a host-including inclusive ancestor of `node` (a shadow root's `parent` is its host).
let private isHostIncludingInclusiveAncestor (ancestor: DomNode) (node: DomNode) =
    let mutable current = Some node
    let mutable found = false
    while current.IsSome && not found do
        found <- obj.ReferenceEquals(current.Value, ancestor)
        current <- current.Value.parent
    found

let private isChild (parent: DomNode) (child: DomNode) =
    match treeParent child with
    | Some p -> obj.ReferenceEquals(p, parent)
    | None -> false

let private hierarchy<'T> (message: string) : 'T = Binding.throwDomException<'T> "HierarchyRequestError" message

/// Steps 1, 2, 4, 5 and 6 of "ensure pre-insertion validity", shared with "replace";
/// `replacing` is the child a replace removes.
let private checkInsertion (operation: string) (node: DomNode) (parent: DomNode) (reference: DomNode option) (replacing: DomNode option) =
    let fail message = hierarchy<unit> ("Failed to execute '" + operation + "' on 'Node': " + message)
    let parentKind = nodeKind parent
    if parentKind <> 9 && parentKind <> 11 && parentKind <> 1 then
        fail "This node type does not support this method."
    if isHostIncludingInclusiveAncestor node parent then
        fail "The new child element contains the parent."
    let kind = nodeKind node
    if kind = 10 && parentKind <> 9 then fail "A doctype may only be inserted in a document."
    if kind = 9 || isShadowRoot node || not (kind = 1 || kind = 10 || kind = 11 || isCharacterData node) then
        fail "The node type may not be inserted here."
    if parentKind = 9 then
        match node.kind with
        | TextNode _ -> fail "Nodes of type '#text' may not be inserted inside nodes of type '#document'."
        | _ -> ()
        let cutoff = if reference.IsSome then reference else replacing
        let mutable before = true
        let mutable elementBefore = false
        let mutable otherElement = false
        let mutable doctypeAtOrAfter = false
        let mutable otherDoctype = false
        let mutable current = parent.firstChild
        while current.IsSome do
            let child = current.Value
            if cutoff.IsSome && obj.ReferenceEquals(cutoff.Value, child) then before <- false
            if replacing.IsNone || not (obj.ReferenceEquals(replacing.Value, child)) then
                match nodeKind child with
                | 1 -> otherElement <- true; elementBefore <- before || elementBefore
                | 10 -> otherDoctype <- true; doctypeAtOrAfter <- not before || doctypeAtOrAfter
                | _ -> ()
            current <- child.nextSibling
        if kind = 10 then
            if otherDoctype then fail "Only one doctype on a document is allowed."
            if elementBefore then fail "A doctype must precede the document element."
        elif kind = 11 then
            let elements = node.children |> List.filter (fun c -> nodeKind c = 1) |> List.length
            if elements > 1 || node.children |> List.exists (fun c -> nodeKind c = 3) then
                fail "Only one element on document allowed."
            if elements = 1 && (otherElement || doctypeAtOrAfter) then
                fail "The document element must be unique and follow the doctype."
        elif kind = 1 && (otherElement || doctypeAtOrAfter) then
            fail "The document element must be unique and follow the doctype."

/// "Ensure pre-insertion validity".
let ensurePreInsertionValidity (operation: string) (node: DomNode) (parent: DomNode) (child: DomNode option) =
    let parentKind = nodeKind parent
    if parentKind <> 9 && parentKind <> 11 && parentKind <> 1 then
        hierarchy<unit> ("Failed to execute '" + operation + "' on 'Node': This node type does not support this method.")
    if isHostIncludingInclusiveAncestor node parent then
        hierarchy<unit> ("Failed to execute '" + operation + "' on 'Node': The new child element contains the parent.")
    match child with
    | Some c when not (isChild parent c) ->
        Binding.throwDomException<unit> "NotFoundError"
            ("Failed to execute '" + operation + "' on 'Node': The node before which the new node is to be inserted is not a child of this node.")
    | _ -> ()
    checkInsertion operation node parent child None

/// Scripts in nodes inserted into the live document run; a script whose text changed is
/// reconsidered.
let private afterInsert (ctx: VmDom.Context) (parent: DomNode) (nodes: DomNode list) =
    if VmDom.isInLiveDocument ctx parent then
        for n in nodes do VmDom.notifyScripts ctx n
        VmDom.notifyScriptMutation ctx parent

/// "Remove" a node from its parent; `suppress`: no mutation record.
let remove (node: DomNode) (suppress: bool) =
    match treeParent node with
    | None -> ()
    | Some parent ->
        let previous, next = node.previousSibling, node.nextSibling
        suppressed (fun () -> removeChild parent node)
        if not suppress then Observers.queueTreeRecord parent [] [ node ] previous next

/// "Adopt" `node` into `document`.
let adopt (node: DomNode) (document: DomNode) =
    let oldDocument = documentOf node
    if (treeParent node).IsSome then remove node false
    if not (obj.ReferenceEquals(oldDocument, document)) then
        VmDom.adopt (world ()).Ctx document node
        Reactions.adopted node oldDocument document

/// "Insert" `node` into `parent` before `child`; `suppress`: no mutation record.
let insert (ctx: VmDom.Context) (node: DomNode) (parent: DomNode) (child: DomNode option) (suppress: bool) =
    let fragment = isFragment node
    let nodes = if fragment then node.children else [ node ]
    if not nodes.IsEmpty then
        if fragment then
            for n in nodes do remove n true
            Observers.queueTreeRecord node [] nodes None None
        let previous = match child with Some c -> c.previousSibling | None -> parent.lastChild
        let document = documentOf parent
        for n in nodes do adopt n document
        // Adopting can move `child` (when `node` was its previous sibling, nothing else).
        suppressed (fun () ->
            for n in nodes do insertBeforeOption parent n child)
        if not suppress then Observers.queueTreeRecord parent nodes [] previous child
        afterInsert ctx parent nodes

/// "Pre-insert".
let preInsert (ctx: VmDom.Context) (operation: string) (node: DomNode) (parent: DomNode) (child: DomNode option) =
    ensurePreInsertionValidity operation node parent child
    let reference =
        match child with
        | Some c when obj.ReferenceEquals(c, node) -> node.nextSibling
        | _ -> child
    insert ctx node parent reference false
    node

/// "Append".
let append (ctx: VmDom.Context) (node: DomNode) (parent: DomNode) = preInsert ctx "appendChild" node parent None

/// "Replace" `child` with `node` within `parent`.
let replace (ctx: VmDom.Context) (child: DomNode) (node: DomNode) (parent: DomNode) =
    let parentKind = nodeKind parent
    if parentKind <> 9 && parentKind <> 11 && parentKind <> 1 then
        hierarchy<unit> "Failed to execute 'replaceChild' on 'Node': This node type does not support this method."
    if isHostIncludingInclusiveAncestor node parent then
        hierarchy<unit> "Failed to execute 'replaceChild' on 'Node': The new child element contains the parent."
    if not (isChild parent child) then
        Binding.throwDomException<unit> "NotFoundError"
            "Failed to execute 'replaceChild' on 'Node': The node to be replaced is not a child of this node."
    checkInsertion "replaceChild" node parent None (Some child)
    let reference =
        match child.nextSibling with
        | Some next when obj.ReferenceEquals(next, node) -> node.nextSibling
        | other -> other
    let previous = child.previousSibling
    let nodes = if isFragment node then node.children else [ node ]
    let mutable removed = []
    if not (obj.ReferenceEquals(child, node)) then
        removed <- [ child ]
        remove child true
    let previous =
        match previous with
        | Some p when obj.ReferenceEquals(p, node) -> node.previousSibling
        | other -> other
    insert ctx node parent reference true
    Observers.queueTreeRecord parent nodes removed previous reference
    child

/// "Replace all" of `parent`'s children with `node` (none: just remove them).
let replaceAll (ctx: VmDom.Context) (node: DomNode option) (parent: DomNode) =
    match node with
    | Some n -> adopt n (documentOf parent)
    | None -> ()
    let removed = parent.children
    let added =
        match node with
        | Some n when isFragment n -> n.children
        | Some n -> [ n ]
        | None -> []
    for child in removed do remove child true
    match node with
    | Some n -> insert ctx n parent None true
    | None -> ()
    Observers.queueTreeRecord parent added removed None None

/// "Pre-remove".
let preRemove (child: DomNode) (parent: DomNode) =
    if not (isChild parent child) then
        Binding.throwDomException<unit> "NotFoundError"
            "Failed to execute 'removeChild' on 'Node': The node to be removed is not a child of this node."
    remove child false
    child

/// "String replace all" (textContent, innerText of a container).
let stringReplaceAll (ctx: VmDom.Context) (value: string) (parent: DomNode) =
    let node =
        if value = "" then None
        else Some (VmDom.withOwner ctx (documentOf parent) (fun () -> createText ctx.Factory value))
    replaceAll ctx node parent

// ---- cloning -----------------------------------------------------------------------------------

/// The binding state a clone takes from its original: attribute order and namespaces, the `is`
/// value; an element with a definition is upgraded (a reaction: cloneNode runs it before it
/// returns).
let private copyOne (original: DomNode) (copy: DomNode) =
    match tryNodeState original with
    | Some state when nodeKind original = 1 ->
        let target = nodeState copy
        target.AttributeOrder <- state.AttributeOrder
        target.AttributeNames <- state.AttributeNames
        target.IsValue <- state.IsValue
    | _ -> ()
    if nodeKind copy = 1 && Reactions.active () then
        let isValue = match tryNodeState copy with Some s -> s.IsValue | None -> None
        match Reactions.lookup (documentOf copy) copy.namespaceUri (localNameOf copy) isValue with
        | Some definition ->
            (nodeState copy).CeState <- CeState.undefinedState
            Reactions.enqueueUpgrade copy definition
        | None -> ()

let rec private copyState (original: DomNode) (copy: DomNode) =
    copyOne original copy
    let mutable a = original.firstChild
    let mutable b = copy.firstChild
    while a.IsSome && b.IsSome do
        copyState a.Value b.Value
        a <- a.Value.nextSibling
        b <- b.Value.nextSibling
    match original.templateContent, copy.templateContent with
    | Some content, Some copied -> copyState content copied
    | _ -> ()

/// "Clone a node" into `document`.
let clone (ctx: VmDom.Context) (node: DomNode) (document: DomNode) (deep: bool) : DomNode =
    if isShadowRoot node then
        Binding.throwDomException<DomNode> "NotSupportedError" "Failed to execute 'cloneNode' on 'Node': ShadowRoot nodes are not clonable."
    elif nodeKind node = 9 then
        let copied = createDocument ctx.Factory
        copied.xmlDocument <- node.xmlDocument
        if deep then
            VmDom.withOwner ctx copied (fun () ->
                for child in node.children do
                    let c = cloneNode ctx.Factory child true
                    appendChild copied c
                    copyState child c)
        copied
    else
        let copied = VmDom.withOwner ctx document (fun () -> cloneNode ctx.Factory node deep)
        if deep then copyState node copied else copyOne node copied
        copied

// ---- (Node or DOMString)... --------------------------------------------------------------------

/// The node a `(Node or DOMString)...` argument stands for (DOM §4.2.6, "convert nodes into a
/// node"): a node as it is, a string as a new Text node, several as one DocumentFragment.
let nodesIntoNode (ctx: VmDom.Context) (document: DomNode) (values: JsValue list) : DomNode =
    let single (value: JsValue) =
        match JsInterop.tryShared<DomNode> value with
        | Some node -> node
        | None -> VmDom.withOwner ctx document (fun () -> createText ctx.Factory (JsInterop.toString value))
    match values with
    | [ value ] -> single value
    | _ ->
        let fragment = VmDom.withOwner ctx document (fun () -> createElement ctx.Factory "#fragment" [])
        for value in values do append ctx (single value) fragment |> ignore
        fragment

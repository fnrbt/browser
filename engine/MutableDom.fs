/// Mutable DOM with dirty tracking for incremental layout
module Browser.MutableDom

/// Unique node identifier
type NodeId = int

/// Event listener registration
type EventListener = {
    EventType: string
    CallbackId: int
}

/// What kind of node this is
type NodeKind =
    | TextNode of string
    | ElementNode of tag: string * attrs: Map<string, string> * styles: Map<string, string> * listeners: EventListener list
    | CommentNode of string

/// Interactive state for pseudo-class matching
type InteractiveState = {
    mutable IsHovered: bool
    mutable IsFocused: bool
    mutable IsActive: bool
}

/// A single document world's mutation observer hook, shared by its factory and nodes.
/// Clearing the callback releases the world without retaining detached nodes.
type MutationHooks = {
    mutable record: (string -> DomNode -> string option -> string option -> DomNode list -> DomNode list -> DomNode option -> DomNode option -> unit) option
    mutable attributeChanged: (DomNode -> string -> string option -> unit) option
}

and [<Browser.SharedJsObject>] DomNode = {
    id: NodeId
    mutable kind: NodeKind
    mutable namespaceKind: Dom.Namespace
    /// Exact DOM namespace URI; namespaceKind only selects the renderer's known dialect.
    mutable namespaceUri: string option
    mutable children: DomNode list
    mutable parent: DomNode option
    mutable ownerDocument: DomNode option
    mutable dirty: bool
    mutable subtreeDirty: bool
    mutable interactiveState: InteractiveState
    mutable shadowRoot: DomNode option
    mutable shadowStyles: obj option
    mutable templateContent: DomNode option
    mutable mediaResource: int
    mutable imageSource: string option
    mutable imageRequestKey: string option
    mutable imageCurrentKey: string option
    mutable imageCurrentDensity: float
    mutable imageStatus: int
    mutable inertScript: bool
    hooks: MutationHooks
}

// --- Dirty tracking ---

/// Bubble subtreeDirty up to root (stops early if already set)
let rec private bubbleUp (node: DomNode) =
    if not node.subtreeDirty then
        node.subtreeDirty <- true
        match node.parent with
        | Some p -> bubbleUp p
        | None -> ()

/// Mark a node dirty and propagate subtreeDirty to ancestors
let markDirty (node: DomNode) =
    node.dirty <- true
    node.subtreeDirty <- true
    match node.parent with
    | Some p -> bubbleUp p
    | None -> ()

/// Clear dirty flags after layout (only visits dirty subtrees)
let rec clearFlags (node: DomNode) =
    node.dirty <- false
    node.subtreeDirty <- false
    for child in node.children do
        if child.dirty || child.subtreeDirty then
            clearFlags child
    match node.shadowRoot with
    | Some shadowRoot when shadowRoot.dirty || shadowRoot.subtreeDirty -> clearFlags shadowRoot
    | _ -> ()

// --- Node creation ---

/// Factory for allocating unique node IDs
type NodeFactory = {
    mutable nextId: int
    mutable ownerDocument: DomNode option
    mutable created: (DomNode -> unit) option
    hooks: MutationHooks
}

let createFactory () = { nextId = 1; ownerDocument = None; created = None; hooks = { record = None; attributeChanged = None } }

let private allocId (f: NodeFactory) =
    let id = f.nextId
    f.nextId <- f.nextId + 1
    id

let private finishNode (factory: NodeFactory) (node: DomNode) =
    match factory.created with
    | Some created -> created node
    | None -> ()
    node

let private normalizeCssPropertyName (prop: string) =
    let text = prop.Trim()
    let sb = System.Text.StringBuilder(text.Length + 4)
    for c in text do
        if System.Char.IsUpper c then
            if sb.Length > 0 && sb.[sb.Length - 1] <> '-' then
                sb.Append('-') |> ignore
            sb.Append(System.Char.ToLowerInvariant c) |> ignore
        else
            sb.Append(System.Char.ToLowerInvariant c) |> ignore
    sb.ToString()

let private parseStyleAttr (styleText: string) : Map<string, string> =
    styleText.Split([| ';' |], System.StringSplitOptions.RemoveEmptyEntries)
    |> Array.choose (fun decl ->
        let idx = decl.IndexOf(':')
        if idx <= 0 then None
        else
            let name = decl.Substring(0, idx).Trim() |> normalizeCssPropertyName
            let value = decl.Substring(idx + 1).Trim()
            if name = "" then None else Some (name, value))
    |> Map.ofArray

let private formatStyleAttr (styles: Map<string, string>) : string =
    styles
    |> Map.toList
    |> List.map (fun (k, v) -> k + ": " + v)
    |> String.concat "; "

let createText (f: NodeFactory) (text: string) : DomNode =
    { id = allocId f
      kind = TextNode text
      namespaceKind = Dom.HTML
      namespaceUri = None
      children = []
      parent = None
      ownerDocument = f.ownerDocument
      dirty = true
      subtreeDirty = true
      interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
      shadowRoot = None
      shadowStyles = None
      templateContent = None
      mediaResource = 0
      imageSource = None
      imageRequestKey = None
      imageCurrentKey = None
      imageCurrentDensity = 1.0
      imageStatus = 0
      inertScript = false
      hooks = f.hooks }
    |> finishNode f

let rec createElementWithNamespace (f: NodeFactory) (tag: string) (ns: Dom.Namespace) (namespaceUri: string option) (attrs: (string * string) list) : DomNode =
    let attrMap = Map.ofList attrs
    let styles =
        attrMap
        |> Map.tryFind "style"
        |> Option.map parseStyleAttr
        |> Option.defaultValue Map.empty
    let node =
        { id = allocId f
          kind = ElementNode (tag, attrMap, styles, [])
          namespaceKind = ns
          namespaceUri = namespaceUri
          children = []
          parent = None
          ownerDocument = f.ownerDocument
          dirty = true
          subtreeDirty = true
          interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
          shadowRoot = None
          shadowStyles = None
          templateContent = None
          mediaResource = 0
          imageSource = None
          imageRequestKey = None
          imageCurrentKey = None
          imageCurrentDensity = 1.0
          imageStatus = 0
          inertScript = false
          hooks = f.hooks }
    if namespaceUri = Some "http://www.w3.org/1999/xhtml"
       && tag.Equals("template", System.StringComparison.OrdinalIgnoreCase) then
        node.templateContent <- Some (createElementWithNamespace f "#fragment" Dom.HTML None [])
    finishNode f node

let createElementNs (f: NodeFactory) (tag: string) (ns: Dom.Namespace) (attrs: (string * string) list) : DomNode =
    let uri =
        if tag.StartsWith("#", System.StringComparison.Ordinal) then None
        else Some (match ns with
                   | Dom.HTML -> "http://www.w3.org/1999/xhtml"
                   | Dom.SVG -> "http://www.w3.org/2000/svg"
                   | Dom.MathML -> "http://www.w3.org/1998/Math/MathML")
    createElementWithNamespace f tag ns uri attrs

let createElement (f: NodeFactory) (tag: string) (attrs: (string * string) list) : DomNode =
    createElementNs f tag Dom.HTML attrs

/// A document has no ownerDocument even during its creation callback.
let createDocument (f: NodeFactory) : DomNode =
    let previous = f.ownerDocument
    f.ownerDocument <- None
    try createElement f "#document" []
    finally f.ownerDocument <- previous

let createComment (f: NodeFactory) (text: string) : DomNode =
    { id = allocId f
      kind = CommentNode text
      namespaceKind = Dom.HTML
      namespaceUri = None
      children = []
      parent = None
      ownerDocument = f.ownerDocument
      dirty = true
      subtreeDirty = true
      interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
      shadowRoot = None
      shadowStyles = None
      templateContent = None
      mediaResource = 0
      imageSource = None
      imageRequestKey = None
      imageCurrentKey = None
      imageCurrentDensity = 1.0
      imageStatus = 0
      inertScript = false
      hooks = f.hooks }
    |> finishNode f

let createShadowRoot (f: NodeFactory) (host: DomNode) (mode: string) : DomNode =
    let sr = { id = allocId f
               kind = ElementNode ("#shadow-root", Map.ofList [("mode", mode)], Map.empty, [])
               namespaceKind = host.namespaceKind
               namespaceUri = None
               children = []
               parent = Some host
               ownerDocument = host.ownerDocument
               dirty = true
               subtreeDirty = true
               interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
               shadowRoot = None
               shadowStyles = None
               templateContent = None
               mediaResource = 0
               imageSource = None
               imageRequestKey = None
               imageCurrentKey = None
               imageCurrentDensity = 1.0
               imageStatus = 0
               inertScript = false
               hooks = f.hooks }
    host.shadowRoot <- Some sr
    markDirty host
    finishNode f sr

/// Get effective children for layout (shadow root children if shadow DOM attached)
let effectiveChildren (node: DomNode) =
    match node.shadowRoot with
    | Some sr -> sr.children
    | None -> node.children

// --- Mutations ---

let private notify (node: DomNode) kind attr oldValue added removed prev next =
    match node.hooks.record with
    | Some record -> record kind node attr oldValue added removed prev next
    | None -> ()

let private siblingsAround (parent: DomNode) (child: DomNode) =
    let rec walk prev = function
        | [] -> None, None
        | x :: rest when obj.ReferenceEquals(x, child) -> prev, List.tryHead rest
        | x :: rest -> walk (Some x) rest
    walk None parent.children

let setCharacterData (node: DomNode) (text: string) =
    match node.kind with
    | TextNode previous ->
        node.kind <- TextNode text
        markDirty node
        if node.hooks.record.IsSome then
            notify node "characterData" None (Some previous) [] [] None None
    | CommentNode previous ->
        node.kind <- CommentNode text
        markDirty node
        if node.hooks.record.IsSome then
            notify node "characterData" None (Some previous) [] [] None None
    | _ -> ()

let setText (node: DomNode) (text: string) =
    setCharacterData node text

let setAttribute (node: DomNode) (key: string) (value: string) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        let nextStyles =
            if key.Equals("style", System.StringComparison.OrdinalIgnoreCase) then parseStyleAttr value
            else styles
        node.kind <- ElementNode (tag, Map.add key value attrs, nextStyles, listeners)
        markDirty node
        if node.hooks.record.IsSome then
            notify node "attributes" (Some key) (Map.tryFind key attrs) [] [] None None
        match node.hooks.attributeChanged with
        | Some changed -> changed node key (Some value)
        | None -> ()
    | _ -> ()

let removeAttribute (node: DomNode) (key: string) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        match Map.tryFind key attrs with
        | None -> ()
        | Some previous ->
            let nextStyles =
                if key.Equals("style", System.StringComparison.OrdinalIgnoreCase) then Map.empty else styles
            node.kind <- ElementNode (tag, Map.remove key attrs, nextStyles, listeners)
            markDirty node
            if node.hooks.record.IsSome then
                notify node "attributes" (Some key) (Some previous) [] [] None None
            match node.hooks.attributeChanged with
            | Some changed -> changed node key None
            | None -> ()
    | _ -> ()

let setStyle (node: DomNode) (prop: string) (value: string) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        let normProp = normalizeCssPropertyName prop
        let mergedStyles =
            match Map.tryFind "style" attrs with
            | Some inlineStyle -> parseStyleAttr inlineStyle |> Map.add normProp value
            | None -> Map.add normProp value styles
        let styleText = formatStyleAttr mergedStyles
        let attrsWithStyle = Map.add "style" styleText attrs
        node.kind <- ElementNode (tag, attrsWithStyle, mergedStyles, listeners)
        markDirty node
        if node.hooks.record.IsSome then
            notify node "attributes" (Some "style") (Map.tryFind "style" attrs) [] [] None None
        match node.hooks.attributeChanged with
        | Some changed -> changed node "style" (Some styleText)
        | None -> ()
    | _ -> ()

let addEventListener (node: DomNode) (eventType: string) (callbackId: int) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        let listener = { EventType = eventType; CallbackId = callbackId }
        node.kind <- ElementNode (tag, attrs, styles, listener :: listeners)
    | _ -> ()

let removeEventListener (node: DomNode) (eventType: string) (callbackId: int) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        let filtered = listeners |> List.filter (fun l ->
            not (l.EventType = eventType && l.CallbackId = callbackId))
        node.kind <- ElementNode (tag, attrs, styles, filtered)
    | _ -> ()

let private same (a: DomNode) (b: DomNode) = obj.ReferenceEquals(a, b)

let private isAncestor (ancestor: DomNode) (node: DomNode) =
    let mutable current = Some node
    let mutable found = false
    while current.IsSome && not found do
        let n = current.Value
        found <- same ancestor n
        current <- n.parent
    found

let removeChild (parent: DomNode) (child: DomNode) =
    if not (child.parent |> Option.exists (same parent)) then
        invalidArg "child" "Node is not a child of this parent"
    let prev, next =
        if parent.hooks.record.IsSome then siblingsAround parent child
        else None, None
    parent.children <- parent.children |> List.filter (fun n -> not (same n child))
    parent.shadowStyles <- None
    child.parent <- None
    markDirty parent
    notify parent "childList" None None [] [child] prev next

let insertBeforeOption (parent: DomNode) (child: DomNode) (reference: DomNode option) =
    match reference with
    | Some next when not (next.parent |> Option.exists (same parent)) ->
        invalidArg "reference" "Reference node is not a child of this parent"
    | _ -> ()
    if reference |> Option.exists (same child) then ()
    else
        let toInsert =
            match child.kind with
            | ElementNode ("#fragment", _, _, _) -> child.children
            | _ -> [child]
        for node in toInsert do
            if isAncestor node parent then invalidArg "child" "Cannot insert an ancestor into its descendant"
        for node in toInsert do
            match node.parent with
            | Some oldParent -> removeChild oldParent node
            | None -> ()
        if not toInsert.IsEmpty then
            let rec place previous remaining =
                match remaining with
                | [] -> List.rev previous, []
                | n :: rest when reference |> Option.exists (same n) -> List.rev previous, n :: rest
                | n :: rest -> place (n :: previous) rest
            let before, after = place [] parent.children
            let previousSibling, nextSibling =
                if parent.hooks.record.IsSome then List.tryLast before, List.tryHead after
                else None, None
            parent.children <- before @ toInsert @ after
            parent.shadowStyles <- None
            for node in toInsert do
                node.parent <- Some parent
                markDirty node
            markDirty parent
            notify parent "childList" None None toInsert [] previousSibling nextSibling

let appendChild (parent: DomNode) (child: DomNode) =
    insertBeforeOption parent child None

let insertBefore (parent: DomNode) (child: DomNode) (reference: DomNode) =
    insertBeforeOption parent child (Some reference)

let replaceChild (parent: DomNode) (newChild: DomNode) (oldChild: DomNode) =
    if not (same newChild oldChild) then
        insertBefore parent newChild oldChild
        removeChild parent oldChild

let clearChildren (node: DomNode) =
    let removed = node.children
    if not removed.IsEmpty then
        for child in removed do child.parent <- None
        node.children <- []
        node.shadowStyles <- None
        markDirty node
        notify node "childList" None None [] removed None None

// --- Query and Event Integration (forward declarations for use from other modules) ---

/// Get element by ID (for event targeting)
let rec getElementById (node: DomNode) (id: string) : DomNode option =
    match node.kind with
    | ElementNode (_, attrs, _, _) when Map.tryFind "id" attrs = Some id -> Some node
    | _ ->
        node.children |> List.tryPick (fun child -> getElementById child id)

/// Get attribute value
let getAttribute (node: DomNode) (key: string) : string option =
    match node.kind with
    | ElementNode (_, attrs, _, _) -> Map.tryFind key attrs
    | _ -> None

/// Get style value
let getStyle (node: DomNode) (prop: string) : string option =
    match node.kind with
    | ElementNode (_, attrs, styles, _) ->
        let normProp = normalizeCssPropertyName prop
        match Map.tryFind normProp styles with
        | Some value -> Some value
        | None ->
            attrs
            |> Map.tryFind "style"
            |> Option.bind (parseStyleAttr >> Map.tryFind normProp)
    | _ -> None

/// Get all event listeners for an event type
let getEventListeners (node: DomNode) (eventType: string) : int list =
    match node.kind with
    | ElementNode (_, _, _, listeners) ->
        listeners |> List.filter (fun l -> l.EventType = eventType) |> List.map (fun l -> l.CallbackId)
    | _ -> []

// --- Interactive State Management ---

/// Set hover state on a node (marks as dirty if changed)
let setHovered (node: DomNode) (hovered: bool) =
    if node.interactiveState.IsHovered <> hovered then
        node.interactiveState.IsHovered <- hovered
        markDirty node

/// Set focus state on a node (marks as dirty if changed)
let setFocused (node: DomNode) (focused: bool) =
    if node.interactiveState.IsFocused <> focused then
        node.interactiveState.IsFocused <- focused
        markDirty node

/// Set active state on a node (marks as dirty if changed)
let setActive (node: DomNode) (active: bool) =
    if node.interactiveState.IsActive <> active then
        node.interactiveState.IsActive <- active
        markDirty node

/// Clear all hover states in the tree
let rec clearAllHover (node: DomNode) =
    setHovered node false
    for child in node.children do
        clearAllHover child

/// Clear all focus states in the tree
let rec clearAllFocus (node: DomNode) =
    setFocused node false
    for child in node.children do
        clearAllFocus child

/// Clear all active states in the tree
let rec clearAllActive (node: DomNode) =
    setActive node false
    for child in node.children do
        clearAllActive child

// --- Conversion from Dom.Node ---

/// Convert an immutable Dom.Node tree to a mutable DomNode tree
let rec fromDomNode (factory: NodeFactory) (elem: Dom.Node) : DomNode =
    match elem with
    | Dom.Text text -> createText factory text
    | Dom.Comment text -> createComment factory text
    | Dom.Element (tag, ns, attrs, children) ->
        let node = createElementNs factory tag ns attrs
        let container = node.templateContent |> Option.defaultValue node
        for child in children do
            let childNode = fromDomNode factory child
            appendChild container childNode
        node

// --- Tree traversal helpers ---

/// Get text content of a node (recursive for elements)
let rec getTextContent (node: DomNode) : string =
    match node.kind with
    | TextNode text -> text
    | CommentNode text -> text
    | ElementNode _ ->
        node.children |> List.map (fun c ->
            match c.kind with
            | CommentNode _ -> ""  // DOM spec: Element.textContent skips comments
            | _ -> getTextContent c) |> String.concat ""

/// Get next sibling of a node
let getNextSibling (node: DomNode) : DomNode option =
    match node.parent with
    | None -> None
    | Some parent ->
        let rec findNext = function
            | [] -> None
            | [_] -> None
            | a :: b :: _ when a.id = node.id -> Some b
            | _ :: rest -> findNext rest
        findNext parent.children

/// Get previous sibling of a node
let getPreviousSibling (node: DomNode) : DomNode option =
    match node.parent with
    | None -> None
    | Some parent ->
        let rec findPrev prev = function
            | [] -> None
            | c :: _ when c.id = node.id -> prev
            | c :: rest -> findPrev (Some c) rest
        findPrev None parent.children

/// Check if ancestor contains descendant
let rec contains (ancestor: DomNode) (descendant: DomNode) : bool =
    ancestor.children |> List.exists (fun child ->
        obj.ReferenceEquals(child, descendant) || contains child descendant)

// --- cloneNode ---

/// Clone a node (deep=true clones entire subtree)
let rec cloneNode (factory: NodeFactory) (node: DomNode) (deep: bool) : DomNode =
    match node.kind with
    | TextNode text -> createText factory text
    | CommentNode text -> createComment factory text
    | ElementNode (tag, attrs, styles, _listeners) ->
        let clone = createElementWithNamespace factory tag node.namespaceKind node.namespaceUri (Map.toList attrs)
        clone.inertScript <- node.inertScript
        // Copy styles but don't clone listeners (matches DOM spec)
        clone.kind <- ElementNode (tag, attrs, styles, [])
        if deep then
            for child in node.children do
                appendChild clone (cloneNode factory child true)
            match node.templateContent, clone.templateContent with
            | Some content, Some fragment ->
                for child in content.children do
                    appendChild fragment (cloneNode factory child true)
            | _ -> ()
        clone

// --- className helpers ---

/// Get class list for a node
let getClassList (node: DomNode) : string list =
    match getAttribute node "class" with
    | Some cls -> cls.Split([|' '; '\n'; '\r'; '\t'|], System.StringSplitOptions.RemoveEmptyEntries) |> Array.toList
    | None -> []

/// Add a class to a node
let addClass (node: DomNode) (className: string) =
    let classes = getClassList node
    if not (List.contains className classes) then
        setAttribute node "class" (String.concat " " (classes @ [className]))

/// Remove a class from a node
let removeClass (node: DomNode) (className: string) =
    let classes = getClassList node |> List.filter (fun c -> c <> className)
    setAttribute node "class" (String.concat " " classes)

/// Toggle a class on a node, returns new state (true=added)
let toggleClass (node: DomNode) (className: string) : bool =
    let classes = getClassList node
    if List.contains className classes then
        removeClass node className; false
    else
        addClass node className; true

/// Check if node has a class
let hasClass (node: DomNode) (className: string) : bool =
    getClassList node |> List.contains className

// --- HTML serialization ---

/// Escape HTML text content
let private htmlEscapeText (text: string) : string =
    text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")

/// Escape HTML attribute value
let private htmlEscapeAttr (text: string) : string =
    text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;")

/// Void elements that don't have closing tags
let private voidElements =
    set ["area";"base";"br";"col";"embed";"hr";"img";"input";"link";"meta";"param";"source";"track";"wbr"]

/// Serialize a node's children to HTML string
let rec serializeInnerHTML (node: DomNode) : string =
    let content = node.templateContent |> Option.defaultValue node
    match node.kind with
    | ElementNode (("script" | "style"), _, _, _) ->
        content.children
        |> List.map (fun child -> match child.kind with TextNode text -> text | _ -> serializeNode child)
        |> String.concat ""
    | _ -> content.children |> List.map serializeNode |> String.concat ""

/// Serialize a single node to HTML string
and serializeNode (node: DomNode) : string =
    match node.kind with
    | TextNode text -> htmlEscapeText text
    | CommentNode text -> sprintf "<!--%s-->" text
    | ElementNode (tag, attrs, _, _) ->
        let attrStr =
            attrs |> Map.toList |> List.map (fun (k, v) ->
                sprintf " %s=\"%s\"" k (htmlEscapeAttr v))
            |> String.concat ""
        if Set.contains tag voidElements then
            sprintf "<%s%s>" tag attrStr
        else
            sprintf "<%s%s>%s</%s>" tag attrStr (serializeInnerHTML node) tag

/// Serialize a node including itself to HTML string
let serializeOuterHTML (node: DomNode) : string =
    serializeNode node

// --- Debug ---

let rec printTree (indent: int) (node: DomNode) =
    let prefix = String.replicate indent "  "
    let flags =
        match node.dirty, node.subtreeDirty with
        | true, _ -> " [DIRTY]"
        | false, true -> " [subtree dirty]"
        | false, false -> " [clean]"
    match node.kind with
    | TextNode text ->
        printfn "%s#%d Text \"%s\"%s" prefix node.id text flags
    | CommentNode text ->
        printfn "%s#%d Comment \"%s\"%s" prefix node.id text flags
    | ElementNode (tag, attrs, styles, listeners) ->
        let attrStr =
            if attrs.IsEmpty then ""
            else " " + (attrs |> Map.toList |> List.map (fun (k,v) -> sprintf "%s=\"%s\"" k v) |> String.concat " ")
        let styleStr =
            if styles.IsEmpty then ""
            else sprintf " style=(%d props)" styles.Count
        let listenerStr =
            if listeners.IsEmpty then ""
            else sprintf " listeners=(%d)" listeners.Length
        printfn "%s#%d <%s%s%s%s>%s" prefix node.id tag attrStr styleStr listenerStr flags
    for child in node.children do
        printTree (indent + 1) child

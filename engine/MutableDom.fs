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

/// A mutable DOM node with dirty tracking
type DomNode = {
    id: NodeId
    mutable kind: NodeKind
    mutable children: DomNode list
    mutable parent: DomNode option
    /// This node's own content or style changed
    mutable dirty: bool
    /// This node or something in its subtree is dirty
    mutable subtreeDirty: bool
    /// Interactive state for :hover, :focus, :active
    mutable interactiveState: InteractiveState
    /// Shadow root attached to this element (if any)
    mutable shadowRoot: DomNode option
    /// Shadow-scoped stylesheet (only set on #shadow-root nodes)
    mutable shadowStyles: obj option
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
type NodeFactory = { mutable nextId: int }

let createFactory () = { nextId = 1 }

let private allocId (f: NodeFactory) =
    let id = f.nextId
    f.nextId <- f.nextId + 1
    id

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
      children = []
      parent = None
      dirty = true
      subtreeDirty = true
      interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
      shadowRoot = None
      shadowStyles = None }

let createElement (f: NodeFactory) (tag: string) (attrs: (string * string) list) : DomNode =
    let attrMap = Map.ofList attrs
    let styles =
        attrMap
        |> Map.tryFind "style"
        |> Option.map parseStyleAttr
        |> Option.defaultValue Map.empty
    { id = allocId f
      kind = ElementNode (tag, attrMap, styles, [])
      children = []
      parent = None
      dirty = true
      subtreeDirty = true
      interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
      shadowRoot = None
      shadowStyles = None }

let createComment (f: NodeFactory) (text: string) : DomNode =
    { id = allocId f
      kind = CommentNode text
      children = []
      parent = None
      dirty = true
      subtreeDirty = true
      interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
      shadowRoot = None
      shadowStyles = None }

let createShadowRoot (f: NodeFactory) (host: DomNode) (mode: string) : DomNode =
    let sr = { id = allocId f
               kind = ElementNode ("#shadow-root", Map.ofList [("mode", mode)], Map.empty, [])
               children = []
               parent = Some host
               dirty = true
               subtreeDirty = true
               interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
               shadowRoot = None
               shadowStyles = None }
    host.shadowRoot <- Some sr
    markDirty host
    sr

/// Get effective children for layout (shadow root children if shadow DOM attached)
let effectiveChildren (node: DomNode) =
    match node.shadowRoot with
    | Some sr -> sr.children
    | None -> node.children

// --- Mutations ---

let setText (node: DomNode) (text: string) =
    node.kind <- TextNode text
    markDirty node

let setAttribute (node: DomNode) (key: string) (value: string) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        let nextStyles =
            if key.Equals("style", System.StringComparison.OrdinalIgnoreCase) then
                parseStyleAttr value
            else
                styles
        node.kind <- ElementNode (tag, Map.add key value attrs, nextStyles, listeners)
        markDirty node
    | _ -> ()  // Silently ignore on text nodes

let removeAttribute (node: DomNode) (key: string) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        let nextStyles =
            if key.Equals("style", System.StringComparison.OrdinalIgnoreCase) then Map.empty else styles
        node.kind <- ElementNode (tag, Map.remove key attrs, nextStyles, listeners)
        markDirty node
    | _ -> ()

let setStyle (node: DomNode) (prop: string) (value: string) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        let normProp = normalizeCssPropertyName prop
        let mergedStyles =
            match Map.tryFind "style" attrs with
            | Some inlineStyle ->
                parseStyleAttr inlineStyle
                |> Map.add normProp value
            | None ->
                Map.add normProp value styles
        let attrsWithStyle = Map.add "style" (formatStyleAttr mergedStyles) attrs
        node.kind <- ElementNode (tag, attrsWithStyle, mergedStyles, listeners)
        markDirty node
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

let appendChild (parent: DomNode) (child: DomNode) =
    // DocumentFragment: move its children instead of appending the fragment itself
    match child.kind with
    | ElementNode ("#fragment", _, _, _) ->
        let fragmentChildren = child.children
        child.children <- []
        for fc in fragmentChildren do
            fc.parent <- Some parent
            parent.children <- parent.children @ [fc]
            markDirty fc
        markDirty parent
    | _ ->
    // Remove from old parent if reparenting
    match child.parent with
    | Some oldParent ->
        oldParent.children <- oldParent.children |> List.filter (fun c -> c.id <> child.id)
        markDirty oldParent
    | None -> ()
    // Attach to new parent
    child.parent <- Some parent
    parent.children <- parent.children @ [child]
    parent.shadowStyles <- None  // Invalidate cached shadow stylesheet if shadow root
    markDirty parent
    markDirty child  // Context changed (new parent = new available width)

let removeChild (parent: DomNode) (child: DomNode) =
    parent.children <- parent.children |> List.filter (fun c -> c.id <> child.id)
    parent.shadowStyles <- None  // Invalidate cached shadow stylesheet if shadow root
    child.parent <- None

    // Clean up event listeners (avoid circular dependency - will be called from Events module)
    // Events.removeAllListenersRecursive child

    markDirty parent

let insertBefore (parent: DomNode) (newChild: DomNode) (refChild: DomNode) =
    // DocumentFragment: insert all its children before refChild
    match newChild.kind with
    | ElementNode ("#fragment", _, _, _) ->
        let fragmentChildren = newChild.children
        newChild.children <- []
        let rec insertMany acc remaining toInsert =
            match remaining with
            | [] -> List.rev acc @ toInsert
            | c :: rest when c.id = refChild.id -> List.rev acc @ toInsert @ (c :: rest)
            | c :: rest -> insertMany (c :: acc) rest toInsert
        for fc in fragmentChildren do fc.parent <- Some parent; markDirty fc
        parent.children <- insertMany [] parent.children fragmentChildren
        markDirty parent
    | _ ->
    match newChild.parent with
    | Some oldParent ->
        oldParent.children <- oldParent.children |> List.filter (fun c -> c.id <> newChild.id)
        markDirty oldParent
    | None -> ()
    newChild.parent <- Some parent
    let rec insert acc remaining =
        match remaining with
        | [] -> List.rev (newChild :: acc)
        | c :: rest when c.id = refChild.id -> List.rev acc @ [newChild; c] @ rest
        | c :: rest -> insert (c :: acc) rest
    parent.children <- insert [] parent.children
    markDirty parent
    markDirty newChild

let replaceChild (parent: DomNode) (newChild: DomNode) (oldChild: DomNode) =
    match newChild.parent with
    | Some oldParent ->
        oldParent.children <- oldParent.children |> List.filter (fun c -> c.id <> newChild.id)
        markDirty oldParent
    | None -> ()
    newChild.parent <- Some parent
    oldChild.parent <- None
    parent.children <- parent.children |> List.map (fun c ->
        if c.id = oldChild.id then newChild else c)
    markDirty parent
    markDirty newChild

let clearChildren (node: DomNode) =
    for child in node.children do
        child.parent <- None
    node.children <- []
    node.shadowStyles <- None  // Invalidate cached shadow stylesheet
    markDirty node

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
    | Dom.Element (tag, _, attrs, children) ->
        let node = createElement factory tag attrs
        for child in children do
            let childNode = fromDomNode factory child
            appendChild node childNode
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
    ancestor.children |> List.exists (fun c ->
        c.id = descendant.id || contains c descendant)

// --- cloneNode ---

/// Clone a node (deep=true clones entire subtree)
let rec cloneNode (factory: NodeFactory) (node: DomNode) (deep: bool) : DomNode =
    match node.kind with
    | TextNode text -> createText factory text
    | CommentNode text -> createComment factory text
    | ElementNode (tag, attrs, styles, _listeners) ->
        let clone = createElement factory tag (Map.toList attrs)
        // Copy styles but don't clone listeners (matches DOM spec)
        clone.kind <- ElementNode (tag, attrs, styles, [])
        if deep then
            for child in node.children do
                let childClone = cloneNode factory child true
                appendChild clone childClone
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
    node.children |> List.map serializeNode |> String.concat ""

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

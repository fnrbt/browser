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

// --- Node creation ---

/// Factory for allocating unique node IDs
type NodeFactory = { mutable nextId: int }

let createFactory () = { nextId = 1 }

let private allocId (f: NodeFactory) =
    let id = f.nextId
    f.nextId <- f.nextId + 1
    id

let createText (f: NodeFactory) (text: string) : DomNode =
    { id = allocId f
      kind = TextNode text
      children = []
      parent = None
      dirty = true
      subtreeDirty = true
      interactiveState = { IsHovered = false; IsFocused = false; IsActive = false } }

let createElement (f: NodeFactory) (tag: string) (attrs: (string * string) list) : DomNode =
    { id = allocId f
      kind = ElementNode (tag, Map.ofList attrs, Map.empty, [])
      children = []
      parent = None
      dirty = true
      subtreeDirty = true
      interactiveState = { IsHovered = false; IsFocused = false; IsActive = false } }

// --- Mutations ---

let setText (node: DomNode) (text: string) =
    node.kind <- TextNode text
    markDirty node

let setAttribute (node: DomNode) (key: string) (value: string) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        node.kind <- ElementNode (tag, Map.add key value attrs, styles, listeners)
        markDirty node
    | _ -> ()  // Silently ignore on text nodes

let removeAttribute (node: DomNode) (key: string) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        node.kind <- ElementNode (tag, Map.remove key attrs, styles, listeners)
        markDirty node
    | _ -> ()

let setStyle (node: DomNode) (prop: string) (value: string) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        node.kind <- ElementNode (tag, attrs, Map.add prop value styles, listeners)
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
    // Remove from old parent if reparenting
    match child.parent with
    | Some oldParent ->
        oldParent.children <- oldParent.children |> List.filter (fun c -> c.id <> child.id)
        markDirty oldParent
    | None -> ()
    // Attach to new parent
    child.parent <- Some parent
    parent.children <- parent.children @ [child]
    markDirty parent
    markDirty child  // Context changed (new parent = new available width)

let removeChild (parent: DomNode) (child: DomNode) =
    parent.children <- parent.children |> List.filter (fun c -> c.id <> child.id)
    child.parent <- None

    // Clean up event listeners (avoid circular dependency - will be called from Events module)
    // Events.removeAllListenersRecursive child

    markDirty parent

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
    | ElementNode (_, _, styles, _) -> Map.tryFind prop styles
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
    | Dom.Comment _ -> createText factory ""  // Comments become empty text nodes
    | Dom.Element (tag, _, attrs, children) ->
        let node = createElement factory tag attrs
        for child in children do
            let childNode = fromDomNode factory child
            appendChild node childNode
        node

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

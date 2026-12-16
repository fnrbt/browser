/// Mutable DOM with dirty tracking for incremental layout
module Browser.MutableDom

/// Unique node identifier
type NodeId = int

/// Cause bits explaining why a node was marked dirty since the last layout.
let [<Literal>] DirtyFull = 1
let [<Literal>] DirtySplice = 2
let [<Literal>] DirtyShadowAttach = 4
let [<Literal>] DirtyDefined = 8
let [<Literal>] DirtyInlineStyle = 16
let [<Literal>] DirtyAttr = 32
let [<Literal>] DirtySelfOnly = 64
let [<Literal>] DirtyHas = 128
let [<Literal>] DirtySiblingChain = 256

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

/// A form control's state (HTML §4.10), kept apart from its content attributes, which are
/// its defaults: the value and dirty value flag (input, textarea), the checkedness and dirty
/// checkedness flag (input), the selectedness and dirtiness (option). A node without one has
/// the state its defaults give (see controlValue / isChecked / isSelected).
type ControlState = {
    mutable Value: string
    mutable DirtyValue: bool
    mutable Checked: bool
    mutable DirtyChecked: bool
    mutable Selected: bool
    mutable DirtySelected: bool
    /// The value was last changed by a user edit (tooLong and tooShort apply only then); `Raw`
    /// is what the user's edit left, before sanitization (badInput).
    mutable UserEdited: bool
    mutable Raw: string
    mutable TextSelection: (int * int * string) option
    /// A checkbox's indeterminate IDL attribute.
    mutable Indeterminate: bool
    /// A file input's selected file names, for its rendering (the FileList itself is the DOM's).
    mutable FileNames: string list
}

/// A single document world's mutation observer hook, shared by its factory and nodes.
/// Clearing the callback releases the world without retaining detached nodes.
type MutationHooks = {
    mutable record: (string -> DomNode -> string option -> string option -> DomNode list -> DomNode list -> DomNode option -> DomNode option -> unit) option
    mutable attributeChanged: (DomNode -> string -> string option -> unit) option
    /// Synchronous engine invalidation, independent of JS mutation-observer subscriptions.
    mutable childrenChanged: (DomNode -> DomNode list -> DomNode list -> unit) option
    /// None for character data, Some name for an attribute.
    mutable valueChanged: (DomNode -> string option -> unit) option
    mutable stylesheetChanged: (DomNode -> unit) option
    /// Inline sheet owners and shadow roots listening for constructed sheet changes.
    mutable activeStyleOwners: int
    /// Selector inputs that can change without an attribute or child-list mutation.
    mutable selectorStateVersion: int
    /// The element indicated by fragment navigation, not by history.pushState.
    mutable fragmentTarget: DomNode option
    /// Lower-cased element tags inserted, removed, or mutated since the last finished viewport layout.
    splicedTags: System.Collections.Generic.HashSet<string>
    /// Element ids inserted, removed, or overwritten since the last finished viewport layout.
    splicedIds: System.Collections.Generic.HashSet<string>
    /// Element class tokens inserted, removed, or overwritten since the last finished viewport layout.
    splicedClasses: System.Collections.Generic.HashSet<string>
    /// Lower-cased attribute names inserted, removed, or mutated since the last finished viewport layout.
    splicedAttrs: System.Collections.Generic.HashSet<string>
    /// Document-level predicate deciding whether an attribute write affects layout/style.
    mutable attrAffectsLayout: (DomNode -> string -> bool) option
    /// Attribute names, :defined, and style-attr reads introduced by :host-context() selectors in shadow trees.
    hostContextAttrs: System.Collections.Generic.HashSet<string>
    mutable hostContextUsesDefined: bool
    mutable hostContextUsesStyle: bool
}

and [<Browser.SharedJsObject>] DomNode = {
    id: NodeId
    mutable kind: NodeKind
    mutable namespaceKind: Dom.Namespace
    /// Exact DOM namespace URI; namespaceKind only selects the renderer's known dialect.
    mutable namespaceUri: string option
    mutable firstChild: DomNode option
    mutable lastChild: DomNode option
    mutable childCount: int
    mutable elementChildCount: int
    // Nonempty only when an ordered snapshot was requested since the last splice.
    mutable childSnapshot: DomNode list
    mutable parent: DomNode option
    // Neighbours in parent.children, not the composed/shadow tree. Mutations
    // splice these links before notifying observers; detached nodes have none.
    mutable previousSibling: DomNode option
    mutable nextSibling: DomNode option
    mutable ownerDocument: DomNode option
    mutable dirty: bool
    mutable dirtyFlags: int
    mutable dirtyAttrs: string list
    mutable subtreeDirty: bool
    mutable interactiveState: InteractiveState
    /// Focused nodes reachable through effectiveChildren, excluding this node.
    mutable focusedDescendants: int
    mutable shadowRoot: DomNode option
    /// The attribute names in the order the attributes were added (DOM "attribute list"):
    /// the attribute map is sorted. A name not in the map is stale; one in the map and not
    /// here comes after these (attributeNamesInOrder).
    mutable attrOrder: string list
    /// The custom element state the DOM set (Browser.DomBindings.Types.CeState; 0 unset), for
    /// :defined (selectorAttrs).
    mutable ceState: int
    mutable shadowStyles: obj option
    mutable inlineSheet: InlineCssSheet option
    mutable adoptedSheets: AdoptedSheets option
    mutable templateContent: DomNode option
    /// On a document: its associated inert template document (HTML "appropriate template
    /// contents owner document"), made when its first template is. On that inert document:
    /// itself (a document made by that algorithm owns its templates' contents).
    mutable templateOwner: DomNode option
    /// On a document: DOM "type" is "xml" (false: an HTML document). Decides createElement's
    /// case folding and the uppercase tagName of HTML elements it owns.
    mutable xmlDocument: bool
    mutable mediaResource: int
    mutable imageSource: string option
    mutable imageRequestKey: string option
    mutable imageCurrentKey: string option
    mutable imageCurrentDensity: float
    mutable imageStatus: int
    /// HTML "already started" of a script element: set when the script is prepared (it ran or was
    /// queued) and by the fragment parser (innerHTML, DOMParser); a clone copies it (HTML "cloning
    /// steps" of script). A script with it set never runs again.
    mutable inertScript: bool
    hooks: MutationHooks
    /// First pre-splice order since layout. None on a fully dirty node: direct
    /// value/state changes must not be downgraded to child-list invalidation.
    mutable beforeSplice: DomNode list option
    /// What the DOM bindings keep for the node in the VM (engine/dom/Types.fs NodeState).
    mutable bindingState: obj option
    /// The form control state, once it differs from what the attributes give.
    mutable control: ControlState option
    /// In the top layer (HTML §6.2 / CSS Position 4 §2): 0 when not; otherwise the order it was
    /// added in (a later one is above an earlier one). A modal dialog is (:modal).
    mutable topLayer: int
}
with
    /// Stable traversal even when a caller reparents children while iterating.
    member node.children =
        if node.childSnapshot.IsEmpty && node.childCount > 0 then
            let mutable children = []
            let mutable current = node.lastChild
            while current.IsSome do
                let child = current.Value
                children <- child :: children
                current <- child.previousSibling
            node.childSnapshot <- children
        node.childSnapshot

and [<Browser.SharedJsObject>] InlineCssSheet = {
    mutable Owner: DomNode option
    /// A detached style element's sheet has no owner, but is still not constructed.
    ConstructorDocument: DomNode option
    Media: string option
    mutable Adopters: Map<NodeId, DomNode>
    Rules: ResizeArray<InlineCssRule>
    mutable RuleList: obj option
    mutable Text: string option
    mutable Disabled: bool
}

/// The proxy and its real Array target are stable across attribute assignments. Only
/// documents and shadow roots that use adoptedStyleSheets allocate this record.
and [<Browser.SharedJsObject>] AdoptedSheets = {
    Root: DomNode
    Sheets: ResizeArray<InlineCssSheet>
    Target: obj
    mutable Proxy: obj
    mutable Observing: bool
    ClearTarget: unit -> unit
}

and [<Browser.SharedJsObject>] InlineCssRule = {
    Source: string
    Kind: int
    mutable Sheet: InlineCssSheet option
    mutable Value: obj option
}

/// HTML non-negative integer microsyntax (a decimal prefix, not CSS dimensions).
let parseHtmlNonNegativeInt (fallback: int64) (value: string option) =
    match value with
    | None -> fallback
    | Some raw ->
        let whitespace c = c = ' ' || c = '\t' || c = '\r' || c = '\n' || c = '\u000c'
        let mutable p = 0
        while p < raw.Length && whitespace raw.[p] do p <- p + 1
        if p < raw.Length && raw.[p] = '+' then p <- p + 1
        let start = p
        let mutable value = 0L
        while p < raw.Length && raw.[p] >= '0' && raw.[p] <= '9' && value <= 2147483647L do
            value <- value * 10L + int64 (int raw.[p] - int '0')
            p <- p + 1
        if start = p || value > 2147483647L then fallback else value

/// DOM nodeType (internal document and fragment containers are not elements).
let nodeKind (node: DomNode) =
    match node.kind with
    | TextNode _ -> 3
    | CommentNode _ -> 8
    | ElementNode ("#document", _, _, _) -> 9
    | ElementNode ("#doctype", _, _, _) -> 10
    | ElementNode (("#fragment" | "#shadow-root"), _, _, _) -> 11
    | ElementNode _ -> 1

// --- Dirty tracking ---

let private isSlotElement (node: DomNode) =
    node.namespaceKind = Dom.HTML && (match node.kind with ElementNode ("slot", _, _, _) -> true | _ -> false)

/// The slots of a shadow tree in tree order (a shadow tree is small: a walk per change is cheap).
let private slotsOf (root: DomNode) =
    let found = ResizeArray<DomNode>()
    let rec walk (node: DomNode) =
        for child in node.children do
            if isSlotElement child then found.Add child
            walk child
    walk root
    List.ofSeq found

/// Bubble subtreeDirty up to root (stops early if already set). The light children of a shadow
/// host are laid out under its slots (effectiveChildren), so a change under one also dirties the
/// host's slots.
let rec private bubbleUp (node: DomNode) =
    if not node.subtreeDirty then
        node.subtreeDirty <- true
        match node.parent with
        | Some p ->
            match p.shadowRoot with
            | Some root when not (obj.ReferenceEquals(root, node)) -> markSlotsSubtreeDirty root
            | _ -> ()
            bubbleUp p
        | None -> ()

and private markSlotsSubtreeDirty (root: DomNode) =
    for slot in slotsOf root do
        bubbleUp slot

let markDirtyWith (flags: int) (node: DomNode) =
    node.beforeSplice <- None
    node.dirty <- true
    node.subtreeDirty <- true
    node.dirtyFlags <- node.dirtyFlags ||| flags
    match node.shadowRoot with Some root -> markSlotsSubtreeDirty root | None -> ()
    match node.parent with
    | Some p ->
        match p.shadowRoot with
        | Some root when not (obj.ReferenceEquals(root, node)) -> markSlotsSubtreeDirty root
        | _ -> ()
        bubbleUp p
    | None -> ()

/// Mark a node dirty and propagate subtreeDirty to ancestors
let markDirty (node: DomNode) =
    markDirtyWith DirtyFull node

let markAttrDirty (node: DomNode) (attrName: string) =
    let lower = attrName.ToLowerInvariant()
    let isSlot =
        match node.kind with
        | ElementNode ("slot", _, _, _) -> true
        | _ -> false
    if lower = "style" then
        markDirtyWith DirtyInlineStyle node
    elif lower = "slot" || (lower = "name" && isSlot) || lower = "checked" || lower = "selected" then
        markDirtyWith DirtyFull node
    elif (node.dirtyFlags &&& DirtyFull) = 0 then
        if List.exists (fun a -> a = lower) node.dirtyAttrs then
            markDirtyWith DirtyAttr node
        elif node.dirtyAttrs.Length >= 64 then
            markDirtyWith DirtyFull node
        else
            node.dirtyAttrs <- lower :: node.dirtyAttrs
            markDirtyWith DirtyAttr node
    else
        markDirtyWith DirtyFull node

let private markSplice (node: DomNode) =
    if not node.dirty then node.beforeSplice <- Some node.children
    node.dirty <- true
    node.dirtyFlags <- node.dirtyFlags ||| DirtySplice
    match node.shadowRoot with Some root -> markSlotsSubtreeDirty root | None -> ()
    bubbleUp node

let private isNonEmptyText (node: DomNode) =
    match node.kind with
    | TextNode t -> not (System.String.IsNullOrWhiteSpace t)
    | _ -> false

let private isCommentNode (node: DomNode) =
    match node.kind with
    | CommentNode _ -> true
    | _ -> false

let private hasSignificantChild (parent: DomNode) =
    if parent.elementChildCount > 0 then true
    else
        let mutable cur = parent.firstChild
        let mutable found = false
        while not found && cur.IsSome do
            if isNonEmptyText cur.Value then found <- true
            cur <- cur.Value.nextSibling
        found

let private hasOtherSignificantChild (parent: DomNode) (excluded: DomNode) =
    if parent.elementChildCount > 0 then true
    else
        let mutable cur = parent.firstChild
        let mutable found = false
        while not found && cur.IsSome do
            if not (obj.ReferenceEquals(cur.Value, excluded)) && isNonEmptyText cur.Value then
                found <- true
            cur <- cur.Value.nextSibling
        found

/// Dirty a parent for non-selector child changes (e.g., text edits/splices that cannot
/// flip :empty or sibling indices), preserving any pending beforeSplice from earlier
/// element splices in the same turn.
let private markNonSelectorChildDirty (parent: DomNode) =
    if parent.beforeSplice.IsSome then
        parent.dirty <- true
        parent.subtreeDirty <- true
        match parent.shadowRoot with Some root -> markSlotsSubtreeDirty root | None -> ()
        bubbleUp parent
    else
        markDirtyWith DirtySelfOnly parent

/// Clear dirty flags after layout (only visits dirty subtrees)
let rec clearFlags (node: DomNode) =
    node.beforeSplice <- None
    node.dirty <- false
    node.dirtyFlags <- 0
    node.dirtyAttrs <- []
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

let createFactory () =
    { nextId = 1; ownerDocument = None; created = None
      hooks = { record = None; attributeChanged = None; childrenChanged = None; valueChanged = None
                stylesheetChanged = None; activeStyleOwners = 0; selectorStateVersion = 0
                fragmentTarget = None
                splicedTags = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
                splicedIds = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
                splicedClasses = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
                splicedAttrs = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
                attrAffectsLayout = None
                hostContextAttrs = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
                hostContextUsesDefined = false
                hostContextUsesStyle = false } }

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
    if text.StartsWith("--") then text
    else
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
      firstChild = None; lastChild = None; childCount = 0; childSnapshot = []
      elementChildCount = 0
      parent = None
      previousSibling = None
      nextSibling = None
      ownerDocument = f.ownerDocument
      dirty = true
      dirtyFlags = 0
      dirtyAttrs = []
      subtreeDirty = true
      beforeSplice = None
      bindingState = None
      control = None
      topLayer = 0
      interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
      focusedDescendants = 0
      shadowRoot = None
      attrOrder = []
      ceState = 0
      shadowStyles = None
      inlineSheet = None
      adoptedSheets = None
      templateContent = None
      templateOwner = None
      xmlDocument = false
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
          firstChild = None; lastChild = None; childCount = 0; childSnapshot = []
          elementChildCount = 0
          parent = None
          previousSibling = None
          nextSibling = None
          ownerDocument = f.ownerDocument
          dirty = true
          dirtyFlags = 0
          dirtyAttrs = []
          subtreeDirty = true
          beforeSplice = None
          bindingState = None
          control = None
          topLayer = 0
          interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
          focusedDescendants = 0
          shadowRoot = None
          attrOrder = attrs |> List.map fst |> List.distinct
          ceState = 0
          shadowStyles = None
          inlineSheet = None
          adoptedSheets = None
          templateContent = None
          templateOwner = None
          xmlDocument = false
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
        // The content belongs to the template document's inert template document (HTML §4.12.3).
        match f.ownerDocument with
        | None -> node.templateContent <- Some (createElementWithNamespace f "#fragment" Dom.HTML None [])
        | Some document ->
            let inert = templateContentsOwner f document
            f.ownerDocument <- Some inert
            try node.templateContent <- Some (createElementWithNamespace f "#fragment" Dom.HTML None [])
            finally f.ownerDocument <- Some document
    finishNode f node

/// HTML "appropriate template contents owner document": the inert document (no browsing context)
/// that owns the contents of `document`'s templates, one per document and made on first use; an
/// inert template document owns its own templates' contents.
and templateContentsOwner (f: NodeFactory) (document: DomNode) : DomNode =
    match document.templateOwner with
    | Some inert -> inert
    | None ->
        let previous = f.ownerDocument
        f.ownerDocument <- None
        let inert =
            try createElementWithNamespace f "#document" Dom.HTML None []
            finally f.ownerDocument <- previous
        inert.templateOwner <- Some inert
        // "If doc is an HTML document, mark new doc as an HTML document also."
        inert.xmlDocument <- document.xmlDocument
        document.templateOwner <- Some inert
        inert

/// Runs `create` with `f` making nodes owned by `owner`.
let withFactoryOwner (f: NodeFactory) (owner: DomNode option) (create: unit -> 'T) : 'T =
    let previous = f.ownerDocument
    f.ownerDocument <- owner
    try create ()
    finally f.ownerDocument <- previous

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

let documentTypeAttributes name publicId systemId =
    [ "name", name; "publicId", publicId; "systemId", systemId ]

let createDocumentType (f: NodeFactory) name publicId systemId =
    createElement f "#doctype" (documentTypeAttributes name publicId systemId)

let createComment (f: NodeFactory) (text: string) : DomNode =
    { id = allocId f
      kind = CommentNode text
      namespaceKind = Dom.HTML
      namespaceUri = None
      firstChild = None; lastChild = None; childCount = 0; childSnapshot = []
      elementChildCount = 0
      parent = None
      previousSibling = None
      nextSibling = None
      ownerDocument = f.ownerDocument
      dirty = true
      dirtyFlags = 0
      dirtyAttrs = []
      subtreeDirty = true
      beforeSplice = None
      bindingState = None
      control = None
      topLayer = 0
      interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
      focusedDescendants = 0
      shadowRoot = None
      attrOrder = []
      ceState = 0
      shadowStyles = None
      inlineSheet = None
      adoptedSheets = None
      templateContent = None
      templateOwner = None
      xmlDocument = false
      mediaResource = 0
      imageSource = None
      imageRequestKey = None
      imageCurrentKey = None
      imageCurrentDensity = 1.0
      imageStatus = 0
      inertScript = false
      hooks = f.hooks }
    |> finishNode f

let private focusedCount (node: DomNode) =
    node.focusedDescendants + (if node.interactiveState.IsFocused then 1 else 0)

let rec private adjustFocusedDescendants (node: DomNode) delta =
    node.focusedDescendants <- node.focusedDescendants + delta
    match node.parent with
    | Some parent ->
        match parent.shadowRoot with
        | None -> adjustFocusedDescendants parent delta
        | Some root when obj.ReferenceEquals(root, node) -> adjustFocusedDescendants parent delta
        | _ -> () // Light children of a shadow host are not effective children.
    | None -> ()

let attachShadowRoot (host: DomNode) (root: DomNode) =
    match host.shadowRoot with
    | Some old when not (obj.ReferenceEquals(old, root)) -> old.parent <- None
    | _ -> ()
    root.parent <- Some host
    host.shadowRoot <- Some root
    host.hooks.selectorStateVersion <- host.hooks.selectorStateVersion + 1
    let delta = root.focusedDescendants - host.focusedDescendants
    if delta <> 0 then adjustFocusedDescendants host delta
    markDirtyWith DirtyShadowAttach host

let createShadowRoot (f: NodeFactory) (host: DomNode) (mode: string) : DomNode =
    let sr = { id = allocId f
               kind = ElementNode ("#shadow-root", Map.ofList [("mode", mode)], Map.empty, [])
               namespaceKind = host.namespaceKind
               namespaceUri = None
               firstChild = None; lastChild = None; childCount = 0; childSnapshot = []
               elementChildCount = 0
               parent = Some host
               previousSibling = None
               nextSibling = None
               ownerDocument = host.ownerDocument
               dirty = true
               dirtyFlags = 0
               dirtyAttrs = []
               subtreeDirty = true
               beforeSplice = None
               bindingState = None
               control = None
               topLayer = 0
               interactiveState = { IsHovered = false; IsFocused = false; IsActive = false }
               focusedDescendants = 0
               shadowRoot = None
               attrOrder = []
               ceState = 0
               shadowStyles = None
               inlineSheet = None
               adoptedSheets = None
               templateContent = None
               templateOwner = None
               xmlDocument = false
               mediaResource = 0
               imageSource = None
               imageRequestKey = None
               imageCurrentKey = None
               imageCurrentDensity = 1.0
               imageStatus = 0
               inertScript = false
               hooks = f.hooks }
    attachShadowRoot host sr
    finishNode f sr

/// The shadow root a node is in, if any.
let rec shadowRootOf (node: DomNode) : DomNode option =
    match node.kind, node.parent with
    | ElementNode ("#shadow-root", _, _, _), _ -> Some node
    | _, Some parent -> shadowRootOf parent
    | _ -> None

let private slotNameOf (node: DomNode) =
    match node.kind with
    | ElementNode (_, attrs, _, _) -> defaultArg (Map.tryFind "slot" attrs) ""
    | _ -> ""

/// The nodes assigned to a slot (DOM §4.2.2.3, named assignment): the elements and text
/// children of its shadow root's host whose slot name is the slot's, when the slot is the
/// first one of that name in the shadow tree.
let slotAssignedNodes (slot: DomNode) : DomNode list =
    match shadowRootOf slot with
    | Some root ->
        match root.parent with
        | Some host ->
            let name = match slot.kind with ElementNode (_, attrs, _, _) -> defaultArg (Map.tryFind "name" attrs) "" | _ -> ""
            let first =
                slotsOf root |> List.tryFind (fun s ->
                    (match s.kind with ElementNode (_, attrs, _, _) -> defaultArg (Map.tryFind "name" attrs) "" | _ -> "") = name)
            match first with
            | Some s when obj.ReferenceEquals(s, slot) ->
                host.children |> List.filter (fun child ->
                    match child.kind with
                    | TextNode _ -> name = ""
                    | ElementNode _ -> nodeKind child = 1 && slotNameOf child = name
                    | _ -> false)
            | _ -> []
        | None -> []
    | None -> []

/// The slot a shadow host's child is assigned to (DOM §4.2.2.3): the first slot of the
/// child's slot name in the host's shadow tree.
let assignedSlot (node: DomNode) : DomNode option =
    match node.parent with
    | Some host ->
        match host.shadowRoot with
        | Some root when not (obj.ReferenceEquals(root, node)) ->
            match node.kind with
            | ElementNode _ | TextNode _ ->
                let name = slotNameOf node
                slotsOf root |> List.tryFind (fun s ->
                    (match s.kind with ElementNode (_, attrs, _, _) -> defaultArg (Map.tryFind "name" attrs) "" | _ -> "") = name)
            | _ -> None
        | _ -> None
    | None -> None

/// Is this slot showing assigned nodes (rather than its own children as fallback)?
let slotShowsAssigned (node: DomNode) =
    isSlotElement node && not (slotAssignedNodes node).IsEmpty

/// Children for layout, the flat tree: a shadow host's shadow root's children, a slot's
/// assigned nodes (or its own children when none is assigned).
let effectiveChildren (node: DomNode) =
    match node.shadowRoot with
    | Some sr -> sr.children
    | None when nodeKind node = 9 -> node.children |> List.filter (fun child -> nodeKind child <> 10)
    | None when isSlotElement node ->
        match slotAssignedNodes node with
        | [] -> node.children
        | assigned -> assigned
    | None -> node.children

// --- Mutations ---

let attachInlineSheet (node: DomNode) (sheet: InlineCssSheet) =
    node.inlineSheet <- Some sheet
    node.hooks.activeStyleOwners <- node.hooks.activeStyleOwners + 1

let private detachInlineSheet (node: DomNode) =
    match node.inlineSheet with
    | Some sheet ->
        sheet.Owner <- None
        node.inlineSheet <- None
        node.hooks.activeStyleOwners <- node.hooks.activeStyleOwners - 1
    | None -> ()

/// Subscribe when the renderer first reads the list, not on adoption. A component
/// can adopt while detached, and a long-lived shared sheet must not retain old hosts.
let private stopObservingSheets (state: AdoptedSheets) =
    if state.Observing then
        let root = state.Root
        for sheet in state.Sheets do
            sheet.Adopters <- Map.remove root.id sheet.Adopters
        state.Observing <- false
        if nodeKind root <> 9 then root.hooks.activeStyleOwners <- root.hooks.activeStyleOwners - 1

let rec private detachSheets (node: DomNode) =
    detachInlineSheet node
    for child in node.children do detachSheets child
    match node.shadowRoot with
    | Some root ->
        match root.adoptedSheets with
        | Some state when state.Observing ->
            stopObservingSheets state
            root.shadowStyles <- None
        | _ -> ()
        detachSheets root
    | None -> ()

let private clearShadowSheetCache (node: DomNode) =
    let rec walk (current: DomNode) =
        match current.kind, current.parent with
        | ElementNode ("#shadow-root", _, _, _), _ -> current.shadowStyles <- None
        | _, Some parent -> walk parent
        | _ -> ()
    walk node

let private resetInlineSheet (node: DomNode) =
    match node.kind with
    | ElementNode ("style", _, _, _) ->
        detachInlineSheet node
        clearShadowSheetCache node
    | _ -> ()

let private invalidateSheetRoot (root: DomNode) =
    // The host is the layout parent, including for :host and ::slotted. A style
    // read can repopulate shadowStyles before layout, so also dirty the host.
    match root.parent with
    | Some host ->
        root.shadowStyles <- None
        markDirty host
    | None -> () // Document sheets participate in the ordinary stylesheet delta.
    match root.hooks.stylesheetChanged with Some changed -> changed root | None -> ()

/// Call before changing the backing list. Repeated edits before layout cost no
/// additional subscription work, and duplicate entries only subscribe once.
let changingAdoptedSheets (state: AdoptedSheets) =
    stopObservingSheets state
    invalidateSheetRoot state.Root

/// CSSOM mutations change the cascade, not DOM text or MutationObserver records.
let inlineSheetChanged (sheet: InlineCssSheet) =
    match sheet.Owner with
    | Some node ->
        match shadowRootOf node with
        | Some root -> invalidateSheetRoot root
        | None ->
            markDirty node
            match node.hooks.stylesheetChanged with Some changed -> changed node | None -> ()
    | None ->
        for KeyValue(_, root) in sheet.Adopters do invalidateSheetRoot root

let private valueChanged (node: DomNode) attribute =
    match node.hooks.valueChanged with Some changed -> changed node attribute | None -> ()

let private notify (node: DomNode) kind attr oldValue added removed prev next =
    match node.hooks.record with
    | Some record -> record kind node attr oldValue added removed prev next
    | None -> ()

let private notifyChildren (parent: DomNode) added removed prev next =
    resetInlineSheet parent
    if parent.hooks.activeStyleOwners > 0 then
        for child in removed do detachSheets child
    match parent.hooks.childrenChanged with Some changed -> changed parent added removed | None -> ()
    notify parent "childList" None None added removed prev next

let private link (previous: DomNode option) (next: DomNode option) =
    match previous with Some n -> n.nextSibling <- next | None -> ()
    match next with Some n -> n.previousSibling <- previous | None -> ()

let setCharacterData (node: DomNode) (text: string) =
    match node.kind with
    | TextNode previous ->
        if previous = text then
            if node.hooks.record.IsSome then
                notify node "characterData" None (Some previous) [] [] None None
        else
            node.kind <- TextNode text
            match node.parent with Some parent -> resetInlineSheet parent | None -> ()
            let emptyChanged =
                System.String.IsNullOrEmpty previous <> System.String.IsNullOrEmpty text
                || System.String.IsNullOrWhiteSpace previous <> System.String.IsNullOrWhiteSpace text
            if emptyChanged then markDirty node
            else markDirtyWith DirtySelfOnly node
            valueChanged node None
            if node.hooks.record.IsSome then
                notify node "characterData" None (Some previous) [] [] None None
    | CommentNode previous ->
        node.kind <- CommentNode text
        if node.hooks.record.IsSome then
            notify node "characterData" None (Some previous) [] [] None None
    | _ -> ()

let setText (node: DomNode) (text: string) =
    setCharacterData node text

/// A content attribute change on a control whose state is not dirty moves the state with it.
let private syncControlAttribute (node: DomNode) (key: string) (present: bool) =
    match node.control with
    | Some c ->
        if key = "checked" && not c.DirtyChecked && c.Checked <> present then
            c.Checked <- present
            node.hooks.selectorStateVersion <- node.hooks.selectorStateVersion + 1
        elif key = "selected" && not c.DirtySelected && c.Selected <> present then
            c.Selected <- present
            node.hooks.selectorStateVersion <- node.hooks.selectorStateVersion + 1
    | None -> ()

let private recordClassTokens (target: System.Collections.Generic.HashSet<string>) (classes: string) =
    if not (System.String.IsNullOrEmpty classes) then
        let mutable i = 0
        let len = classes.Length
        while i < len do
            while i < len && (let c = classes.[i] in c = ' ' || c = '\t' || c = '\r' || c = '\n' || c = '\u000C') do
                i <- i + 1
            let start = i
            while i < len && (let c = classes.[i] in c <> ' ' && c <> '\t' && c <> '\r' && c <> '\n' && c <> '\u000C') do
                i <- i + 1
            if i > start then
                target.Add(classes.Substring(start, i - start)) |> ignore

let setAttribute (node: DomNode) (key: string) (value: string) =
    match node.kind with
    | ElementNode (tag, attrs, styles, listeners) ->
        let previous = Map.tryFind key attrs
        // Keep the same-value setter effects of resource and control attributes.
        let inlineStyle = key.Equals("style", System.StringComparison.OrdinalIgnoreCase)
        let idempotentAttr =
            inlineStyle
            || key.StartsWith("data-", System.StringComparison.Ordinal)
            || key.StartsWith("aria-", System.StringComparison.Ordinal)
            || (match key with
                | "class" | "id" | "role" | "title" | "tabindex" | "part" | "exportparts" -> true
                | _ -> false)
        let unchanged = idempotentAttr && previous = Some value
        if not unchanged then
            let nextStyles =
                if inlineStyle then parseStyleAttr value
                else styles
            node.kind <- ElementNode (tag, Map.add key value attrs, nextStyles, listeners)
            if previous.IsNone then
                node.attrOrder <- (node.attrOrder |> List.filter (fun n -> n <> key)) @ [key]
            node.hooks.splicedAttrs.Add(key.ToLowerInvariant()) |> ignore
            if key.Equals("id", System.StringComparison.OrdinalIgnoreCase) then
                match previous with Some p -> node.hooks.splicedIds.Add p |> ignore | None -> ()
            elif key.Equals("class", System.StringComparison.OrdinalIgnoreCase) then
                match previous with Some p -> recordClassTokens node.hooks.splicedClasses p | None -> ()
        if key = "type" then resetInlineSheet node
        elif key = "media" && tag = "style" then clearShadowSheetCache node
        syncControlAttribute node key true
        // An equal write still queues a mutation record and calls attribute
        // hooks, but leaves every style/geometry input unchanged.
        if not unchanged then
            let affectsLayout =
                match node.hooks.attrAffectsLayout with
                | Some check -> check node key
                | None -> true
            if affectsLayout then
                markAttrDirty node key
                valueChanged node (Some key)
        if node.hooks.record.IsSome then
            notify node "attributes" (Some key) previous [] [] None None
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
            node.attrOrder <- node.attrOrder |> List.filter (fun n -> n <> key)
            node.hooks.splicedAttrs.Add(key.ToLowerInvariant()) |> ignore
            if key.Equals("id", System.StringComparison.OrdinalIgnoreCase) then
                node.hooks.splicedIds.Add previous |> ignore
            elif key.Equals("class", System.StringComparison.OrdinalIgnoreCase) then
                recordClassTokens node.hooks.splicedClasses previous
            if key = "type" then resetInlineSheet node
            elif key = "media" && tag = "style" then clearShadowSheetCache node
            syncControlAttribute node key false
            let affectsLayout =
                match node.hooks.attrAffectsLayout with
                | Some check -> check node key
                | None -> true
            if affectsLayout then
                markAttrDirty node key
                valueChanged node (Some key)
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
        let inlineStyles =
            match Map.tryFind "style" attrs with
            | Some inlineStyle -> parseStyleAttr inlineStyle
            | None -> styles
        // CSSOM setProperty(name, "") and removeProperty both drop the declaration.
        // An empty custom property is still defined and suppresses var()'s fallback.
        if value <> "" || Map.containsKey normProp inlineStyles then
            let mergedStyles =
                if value = "" then Map.remove normProp inlineStyles
                else Map.add normProp value inlineStyles
            let styleText = formatStyleAttr mergedStyles
            let previous = Map.tryFind "style" attrs
            if previous <> Some styleText then
                node.kind <- ElementNode (tag, Map.add "style" styleText attrs, mergedStyles, listeners)
                node.hooks.splicedAttrs.Add "style" |> ignore
                markDirtyWith DirtyInlineStyle node
                valueChanged node (Some "style")
            if node.hooks.record.IsSome then
                notify node "attributes" (Some "style") previous [] [] None None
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

/// A shadow root points to its host internally, but isn't in the host's child list.
let private linkedChild (parent: DomNode) (child: DomNode) =
    child.previousSibling.IsSome ||
    (match parent.firstChild with Some first -> same first child | None -> false)

let isChildOf (parent: DomNode) (child: DomNode) =
    match child.parent with
    | Some actual -> same actual parent && linkedChild parent child
    | None -> false

let tryChildAt (parent: DomNode) index =
    if index < 0 || index >= parent.childCount then None
    elif index <= (parent.childCount - 1) / 2 then
        let mutable child = parent.firstChild
        for _ in 1 .. index do child <- child.Value.nextSibling
        child
    else
        let mutable child = parent.lastChild
        for _ in index + 1 .. parent.childCount - 1 do child <- child.Value.previousSibling
        child

let private isAncestor (ancestor: DomNode) (node: DomNode) =
    let mutable current = Some node
    let mutable found = false
    while current.IsSome && not found do
        let n = current.Value
        found <- same ancestor n
        current <- n.parent
    found

let rec private recordSubtreeHasKeys (hooks: MutationHooks) (node: DomNode) =
    match node.kind with
    | ElementNode (tag, attrs, _, _) when nodeKind node = 1 ->
        hooks.splicedTags.Add(tag.ToLowerInvariant()) |> ignore
        for KeyValue(k, v) in attrs do
            hooks.splicedAttrs.Add(k.ToLowerInvariant()) |> ignore
            if k.Equals("id", System.StringComparison.OrdinalIgnoreCase) then
                hooks.splicedIds.Add v |> ignore
            elif k.Equals("class", System.StringComparison.OrdinalIgnoreCase) then
                recordClassTokens hooks.splicedClasses v
        for c in node.children do recordSubtreeHasKeys hooks c
    | _ -> ()

let private isShadowRootNode (node: DomNode) =
    match node.kind with
    | ElementNode ("#shadow-root", _, _, _) -> true
    | _ -> false

let private isStyleElementNode (node: DomNode) =
    match node.kind with
    | ElementNode ("style", _, _, _) -> true
    | _ -> false

let removeChild (parent: DomNode) (child: DomNode) =
    if not (isChildOf parent child) then
        invalidArg "child" "Node is not a child of this parent"
    let prev, next = child.previousSibling, child.nextSibling
    if isCommentNode child then
        ()
    elif nodeKind child = 1 then
        recordSubtreeHasKeys parent.hooks child
        markSplice parent
    else
        let flipsEmpty = isNonEmptyText child && not (hasOtherSignificantChild parent child)
        if flipsEmpty then markSplice parent
        else markNonSelectorChildDirty parent
    link prev next
    child.previousSibling <- None
    child.nextSibling <- None
    if prev.IsNone then parent.firstChild <- next
    if next.IsNone then parent.lastChild <- prev
    parent.childCount <- parent.childCount - 1
    if nodeKind child = 1 then parent.elementChildCount <- parent.elementChildCount - 1
    parent.childSnapshot <- []
    if isShadowRootNode parent && isStyleElementNode child then
        parent.shadowStyles <- None
    child.parent <- None
    if parent.shadowRoot.IsNone then
        let count = focusedCount child
        if count <> 0 then adjustFocusedDescendants parent -count
    notifyChildren parent [] [child] prev next

let insertBeforeOption (parent: DomNode) (child: DomNode) (reference: DomNode option) =
    match reference with
    | Some next when not (isChildOf parent next) ->
        invalidArg "reference" "Reference node is not a child of this parent"
    | _ -> ()
    if reference |> Option.exists (same child) then ()
    else
        if isAncestor child parent then invalidArg "child" "Cannot insert an ancestor into its descendant"
        let toInsert =
            match child.kind with
            | ElementNode ("#fragment", _, _, _) -> child.children
            | _ -> [child]
        for node in toInsert do
            match node.parent with
            | Some oldParent -> removeChild oldParent node
            | None -> ()
        if not toInsert.IsEmpty then
            let hasElement = toInsert |> List.exists (fun n -> nodeKind n = 1)
            let commentOnly = toInsert |> List.forall isCommentNode
            let affectsSelectors =
                hasElement || (not commentOnly && not (hasSignificantChild parent) && List.exists isNonEmptyText toInsert)
            if hasElement then
                for node in toInsert do
                    if nodeKind node = 1 then recordSubtreeHasKeys parent.hooks node
            let previousSibling =
                match reference with Some next -> next.previousSibling | None -> parent.lastChild
            let nextSibling = reference
            if affectsSelectors then markSplice parent
            elif not commentOnly then markNonSelectorChildDirty parent
            parent.childSnapshot <- []
            if isShadowRootNode parent && List.exists isStyleElementNode toInsert then
                parent.shadowStyles <- None
            let mutable previous = previousSibling
            for node in toInsert do
                let current = Some node
                parent.childCount <- parent.childCount + 1
                if nodeKind node = 1 then parent.elementChildCount <- parent.elementChildCount + 1
                link previous current
                if previous.IsNone then parent.firstChild <- current
                previous <- current
                node.parent <- Some parent
                if parent.shadowRoot.IsNone then
                    let count = focusedCount node
                    if count <> 0 then adjustFocusedDescendants parent count
                if nodeKind node = 1 then markDirty node
                elif not (isCommentNode node) then markDirtyWith DirtySelfOnly node
            link previous nextSibling
            if nextSibling.IsNone then parent.lastChild <- previous
            notifyChildren parent toInsert [] previousSibling nextSibling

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
        for child in removed do recordSubtreeHasKeys node.hooks child
        markSplice node
        for child in removed do
            child.parent <- None
            child.previousSibling <- None
            child.nextSibling <- None
        node.firstChild <- None
        node.lastChild <- None
        node.childCount <- 0
        node.elementChildCount <- 0
        node.childSnapshot <- []
        if isShadowRootNode node && List.exists isStyleElementNode removed then
            node.shadowStyles <- None
        if node.shadowRoot.IsNone && node.focusedDescendants <> 0 then
            adjustFocusedDescendants node -node.focusedDescendants
        notifyChildren node [] removed None None

// --- Query and Event Integration (forward declarations for use from other modules) ---

/// Get element by ID (for event targeting)
let rec getElementById (node: DomNode) (id: string) : DomNode option =
    match node.kind with
    | ElementNode (_, attrs, _, _) when Map.tryFind "id" attrs = Some id -> Some node
    | _ ->
        node.children |> List.tryPick (fun child -> getElementById child id)

/// A declarative shadow root (HTML §13.2.6.4.1, a <template shadowrootmode> closed in its
/// host): the template's content becomes the host's shadow tree. Its "declarative" mark lets
/// the host's own attachShadow later take the root over (emptied) instead of throwing.
let attachDeclarativeShadowRoot (f: NodeFactory) (host: DomNode) (template: DomNode) (mode: string) =
    let root = createShadowRoot f host mode
    root.kind <-
        match root.kind with
        | ElementNode (tag, attrs, a, b) -> ElementNode (tag, Map.add "declarative" "" attrs, a, b)
        | other -> other
    match template.templateContent with
    | Some content ->
        let mutable child = content.firstChild
        while child.IsSome do
            let current = child.Value
            child <- current.nextSibling
            removeChild content current
            appendChild root current
    | None -> ()
    match template.parent with
    | Some parent -> removeChild parent template
    | None -> ()
    root

/// Whether a shadow root was made by the parser and not yet taken over by attachShadow.
let isDeclarativeShadowRoot (root: DomNode) =
    match root.kind with
    | ElementNode ("#shadow-root", attrs, _, _) -> Map.containsKey "declarative" attrs
    | _ -> false

/// attachShadow on a host with a declarative root of the same mode: the root, emptied.
let takeOverDeclarativeShadowRoot (root: DomNode) =
    root.kind <-
        match root.kind with
        | ElementNode (tag, attrs, a, b) -> ElementNode (tag, Map.remove "declarative" attrs, a, b)
        | other -> other
    while root.firstChild.IsSome do
        removeChild root root.firstChild.Value

/// Get attribute value
let getAttribute (node: DomNode) (key: string) : string option =
    match node.kind with
    | ElementNode (_, attrs, _, _) -> Map.tryFind key attrs
    | _ -> None

// --- Form control state (HTML §4.10) ---

let private isHtmlControl (node: DomNode) (name: string) =
    match node.kind with
    | ElementNode (tag, _, _, _) -> tag = name && node.namespaceKind = Dom.HTML
    | _ -> false

let private inputTypeOf (node: DomNode) =
    (getAttribute node "type" |> Option.defaultValue "text").ToLowerInvariant()

/// A textarea's default value: its child text content.
let private childTextContent (node: DomNode) =
    node.children
    |> List.choose (fun c -> match c.kind with TextNode t -> Some t | _ -> None)
    |> String.concat ""

/// A valid floating-point number (HTML §2.3.4.3): an optional "-", digits with an optional
/// fraction (or a fraction alone), an optional exponent.
let isValidFloat (value: string) =
    let n = value.Length
    let skipDigits (from: int) =
        let mutable j = from
        while j < n && value.[j] >= '0' && value.[j] <= '9' do j <- j + 1
        j
    let mutable i = if n > 0 && value.[0] = '-' then 1 else 0
    let afterWhole = skipDigits i
    let whole = afterWhole > i
    i <- afterWhole
    let mutable ok = true
    if i < n && value.[i] = '.' then
        let afterFraction = skipDigits (i + 1)
        if afterFraction = i + 1 then ok <- false
        i <- afterFraction
    elif not whole then ok <- false
    if ok && i < n && (value.[i] = 'e' || value.[i] = 'E') then
        let sign = if i + 1 < n && (value.[i + 1] = '-' || value.[i + 1] = '+') then i + 2 else i + 1
        let afterExponent = skipDigits sign
        if afterExponent = sign then ok <- false
        i <- afterExponent
    ok && i = n

/// The digits of value.[start .. start + count - 1] as a number, or -1 when one is not a digit.
let private digitsAt (value: string) (start: int) (count: int) =
    if start < 0 || start + count > value.Length then -1
    else
        let mutable n = 0
        let mutable ok = true
        for i in start .. start + count - 1 do
            let c = value.[i]
            if c >= '0' && c <= '9' then n <- n * 10 + (int c - int '0') else ok <- false
        if ok then n else -1

/// The length of the year at the start of a date-like string (four digits or more), or 0.
let private yearLength (value: string) =
    let mutable i = 0
    while i < value.Length && value.[i] >= '0' && value.[i] <= '9' do i <- i + 1
    if i >= 4 then i else 0

let private daysInMonth (year: int) (month: int) =
    match month with
    | 2 -> if (year % 4 = 0 && year % 100 <> 0) || year % 400 = 0 then 29 else 28
    | 4 | 6 | 9 | 11 -> 30
    | _ -> 31

/// A valid month string (HTML §2.3.5.1, "YYYY-MM"): the year and month, if it is one.
let private parseMonth (value: string) : (int * int) option =
    let y = yearLength value
    if y = 0 || value.Length <> y + 3 || value.[y] <> '-' then None
    else
        let year = digitsAt value 0 y
        let month = digitsAt value (y + 1) 2
        if year > 0 && month >= 1 && month <= 12 then Some (year, month) else None

/// A valid date string (HTML §2.3.5.2, "YYYY-MM-DD").
let isValidDate (value: string) =
    let y = yearLength value
    y > 0 && value.Length = y + 6 && value.[y + 3] = '-'
    && (match parseMonth (value.Substring(0, y + 3)) with
        | Some (year, month) ->
            let day = digitsAt value (y + 4) 2
            day >= 1 && day <= daysInMonth year month
        | None -> false)

/// A valid time string (HTML §2.3.5.4): "HH:MM", optionally ":SS" and a fraction of one to
/// three digits.
let isValidTime (value: string) =
    let hour = digitsAt value 0 2
    let minute = digitsAt value 3 2
    let shape =
        value.Length >= 5 && value.[2] = ':' && hour >= 0 && hour <= 23 && minute >= 0 && minute <= 59
    if not shape then false
    elif value.Length = 5 then true
    else
        let second = digitsAt value 6 2
        if value.[5] <> ':' || second < 0 || second > 59 then false
        elif value.Length = 8 then true
        else
            let fraction = value.Length - 9
            value.[8] = '.' && fraction >= 1 && fraction <= 3 && digitsAt value 9 fraction >= 0

/// A valid week string (HTML §2.3.5.8, "YYYY-Www"): week 1 to 52, or 53 in a year that has one
/// (one that starts on a Thursday, or a leap year that starts on a Wednesday).
let isValidWeek (value: string) =
    let y = yearLength value
    if y = 0 || value.Length <> y + 4 || value.[y] <> '-' || value.[y + 1] <> 'W' then false
    else
        let year = digitsAt value 0 y
        let week = digitsAt value (y + 2) 2
        // The weekday of January 1 (0 = Sunday), by Gauss's algorithm.
        let p = year - 1
        let jan1 = (1 + 5 * (p % 4) + 4 * (p % 100) + 6 * (p % 400)) % 7
        let leap = daysInMonth year 2 = 29
        let weeks = if jan1 = 4 || (leap && jan1 = 3) then 53 else 52
        year > 0 && week >= 1 && week <= weeks

/// The shortest time string for a valid time string (HTML §2.3.5.4): no seconds when they are
/// zero, no fraction when it is zero, and no trailing zeros in it.
let private normalizedTime (value: string) =
    if value.Length = 5 then value
    else
        let fraction = if value.Length > 9 then value.Substring(9).TrimEnd([| '0' |]) else ""
        if fraction <> "" then value.Substring(0, 8) + "." + fraction
        elif value.Substring(6, 2) = "00" then value.Substring(0, 5)
        else value.Substring(0, 8)

/// A local date and time string (HTML §2.3.5.5: a date, "T" or a space, a time) in its
/// normalized form ("T" and the shortest time), if it is one.
let private normalizedLocalDateTime (value: string) : string option =
    let mutable separator = -1
    for i in value.Length - 1 .. -1 .. 0 do
        if value.[i] = 'T' || value.[i] = ' ' then separator <- i
    if separator < 0 then None
    else
        let date = value.Substring(0, separator)
        let time = value.Substring(separator + 1)
        if isValidDate date && isValidTime time then Some (date + "T" + normalizedTime time) else None

/// A valid simple colour (HTML §2.3.6, "#rrggbb"), lowercased.
let private simpleColor (value: string) : string option =
    let hex (c: char) = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')
    let mutable ok = value.Length = 7 && value.[0] = '#'
    for i in 1 .. value.Length - 1 do
        if not (hex value.[i]) then ok <- false
    if ok then Some (value.ToLowerInvariant())
    else None

/// The input types whose value sanitization empties what does not parse, so that text the user
/// entered and that became "" is bad input (badInput).
let parsesValue (inputType: string) =
    match inputType with
    | "number" | "date" | "month" | "week" | "time" | "datetime-local" -> true
    | _ -> false

/// The value sanitization algorithm (HTML §4.10.5.1): the text-like types lose line breaks
/// (url and email also leading and trailing white space); a number, date, month, week, time or
/// local date and time that does not parse becomes "" (a local date and time is normalized); a
/// colour that is not a simple colour becomes "#000000".
let private sanitize (node: DomNode) (value: string) =
    if isHtmlControl node "input" then
        match inputTypeOf node with
        | "text" | "search" | "tel" | "password" ->
            if value.Contains("\r") || value.Contains("\n") then value.Replace("\r", "").Replace("\n", "") else value
        | "url" | "email" -> value.Replace("\r", "").Replace("\n", "").Trim()
        | "number" -> if value = "" || isValidFloat value then value else ""
        | "date" -> if isValidDate value then value else ""
        | "month" -> if (parseMonth value).IsSome then value else ""
        | "week" -> if isValidWeek value then value else ""
        | "time" -> if isValidTime value then value else ""
        | "datetime-local" -> defaultArg (normalizedLocalDateTime value) ""
        | "color" -> defaultArg (simpleColor value) "#000000"
        | _ -> value
    elif isHtmlControl node "textarea" then value.Replace("\r\n", "\n").Replace("\r", "\n")
    else value

/// The value a reset gives a control: a textarea's child text content, an input's value
/// attribute.
let defaultControlValue (node: DomNode) =
    if isHtmlControl node "textarea" then childTextContent node
    else getAttribute node "value" |> Option.defaultValue ""

/// The control's value: what was set (the dirty value), or else its default; sanitized for the
/// current type (a type change sanitizes the value).
let controlValue (node: DomNode) =
    match node.control with
    | Some c when c.DirtyValue -> sanitize node c.Value
    | _ -> sanitize node (defaultControlValue node)

/// The dirty value flag.
let isValueDirty (node: DomNode) =
    match node.control with Some c -> c.DirtyValue | None -> false

let private controlState (node: DomNode) =
    match node.control with
    | Some c -> c
    | None ->
        let c = { Value = ""; DirtyValue = false
                  Checked = (getAttribute node "checked").IsSome; DirtyChecked = false
                  Selected = (getAttribute node "selected").IsSome; DirtySelected = false
                  UserEdited = false; Raw = ""; TextSelection = None; Indeterminate = false; FileNames = [] }
        node.control <- Some c
        c

/// A state change: selectors (:checked) and the rendering read it.
let private controlChanged (node: DomNode) =
    node.hooks.selectorStateVersion <- node.hooks.selectorStateVersion + 1
    markDirty node

let mutable private topLayerCounter = 0
let mutable private topLayerElements = 0

/// How many elements are in a top layer (any document's).
let topLayerSize () = topLayerElements

/// Adds an element to the top layer, above everything in it (HTML "add an element to the top
/// layer"); its style (:modal) and the rendering change.
let addToTopLayer (node: DomNode) =
    topLayerCounter <- topLayerCounter + 1
    if node.topLayer = 0 then topLayerElements <- topLayerElements + 1
    node.topLayer <- topLayerCounter
    controlChanged node

/// Records the custom element state the DOM set; :defined and the rendering follow it.
let setCustomElementState (node: DomNode) (state: int) =
    if node.ceState <> state then
        node.ceState <- state
        node.hooks.selectorStateVersion <- node.hooks.selectorStateVersion + 1
        markDirtyWith DirtyDefined node

/// Removes an element from the top layer (if it is there).
let removeFromTopLayer (node: DomNode) =
    if node.topLayer <> 0 then
        node.topLayer <- 0
        topLayerElements <- topLayerElements - 1
        controlChanged node

/// Records a file input's selected file names, which its rendering shows.
let setSelectedFileNames (node: DomNode) (names: string list) =
    let c = controlState node
    if c.FileNames <> names then
        c.FileNames <- names
        controlChanged node

/// Sets the control's value and its dirty value flag (the value IDL attribute).
let setControlValue (node: DomNode) (value: string) =
    let c = controlState node
    let value = sanitize node value
    c.UserEdited <- false
    c.Raw <- ""
    if not c.DirtyValue || c.Value <> value then
        c.Value <- value
        c.DirtyValue <- true
        c.TextSelection <- Some (value.Length, value.Length, "none")
        controlChanged node

/// A user edit: the value (sanitized) and its dirty flag, and what the user entered.
let editControlValue (node: DomNode) (entered: string) =
    let c = controlState node
    let value = sanitize node entered
    c.UserEdited <- true
    c.Raw <- entered
    if not c.DirtyValue || c.Value <> value then
        c.Value <- value
        c.DirtyValue <- true
    controlChanged node

/// What the user is editing: the text the last user edit left, or the value.
let controlEditText (node: DomNode) =
    match node.control with
    | Some c when c.UserEdited -> c.Raw
    | _ -> controlValue node

let controlSelection (node: DomNode) =
    let length = (controlEditText node).Length
    match node.control |> Option.bind (fun c -> c.TextSelection) with
    | Some (start, finish, direction) -> min start length, min finish length, direction
    // Focused text controls previously edited at their end; preserve that initial caret.
    | None -> length, length, "none"

let setControlSelection (node: DomNode) start finish direction =
    let length = (controlEditText node).Length
    let finish = max 0 (min finish length)
    let start = max 0 (min start finish)
    let direction = if direction = "forward" || direction = "backward" then direction else "none"
    (controlState node).TextSelection <- Some (start, finish, direction)

/// Whether the value was last changed by a user edit (and the text the user entered).
let userEditedText (node: DomNode) : string option =
    match node.control with
    | Some c when c.UserEdited && c.DirtyValue -> Some c.Raw
    | _ -> None

/// A checkbox's indeterminate IDL attribute.
let isIndeterminate (node: DomNode) =
    match node.control with
    | Some c -> c.Indeterminate
    | None -> false

let setIndeterminate (node: DomNode) (value: bool) =
    let c = controlState node
    if c.Indeterminate <> value then
        c.Indeterminate <- value
        controlChanged node

/// Checkedness (input).
let isChecked (node: DomNode) =
    match node.control with
    | Some c -> c.Checked
    | None -> (getAttribute node "checked").IsSome

/// Sets the checkedness; `dirty` also sets the dirty checkedness flag.
let setCheckedness (node: DomNode) (value: bool) (dirty: bool) =
    let c = controlState node
    if dirty then c.DirtyChecked <- true
    if c.Checked <> value then
        c.Checked <- value
        controlChanged node

/// Selectedness (option).
let isSelected (node: DomNode) =
    match node.control with
    | Some c -> c.Selected
    | None -> (getAttribute node "selected").IsSome

/// Sets the selectedness; `dirty` also sets the dirtiness.
let setSelectedness (node: DomNode) (value: bool) (dirty: bool) =
    let c = controlState node
    if dirty then c.DirtySelected <- true
    if c.Selected <> value then
        c.Selected <- value
        controlChanged node

/// The reset algorithm's state part: the dirty flags cleared, the value, checkedness and
/// selectedness back to what the attributes give.
let resetControlState (node: DomNode) =
    match node.control with
    | Some _ ->
        node.control <- None
        controlChanged node
    | None -> ()

/// What a clone gets (HTML: the cloning steps of input and textarea copy the value, the
/// checkedness and the dirty flags; an option's selectedness is not copied).
let copyControlState (source: DomNode) (copy: DomNode) =
    match source.control with
    | Some c when isHtmlControl source "input" || isHtmlControl source "textarea" ->
        copy.control <- Some { c with Selected = (getAttribute copy "selected").IsSome; DirtySelected = false; FileNames = []; TextSelection = None }
    | _ -> ()

/// The attributes the renderer sees: a control's value (when dirty) and checkedness in place
/// of its value and checked attributes.
let renderedAttrs (node: DomNode) (attrs: Map<string, string>) =
    match node.control with
    | None -> attrs
    | Some c ->
        let attrs = if c.DirtyValue then Map.add "value" c.Value attrs else attrs
        if isHtmlControl node "input" then
            // " files": a file input's selected names, one per line (no attribute has the name).
            let attrs = if c.FileNames.IsEmpty then attrs else Map.add " files" (String.concat "\n" c.FileNames) attrs
            if c.Checked then Map.add "checked" "" attrs else Map.remove "checked" attrs
        else attrs

/// The attributes selector matching sees: the element's, and for an input or option its
/// checkedness or selectedness (what :checked matches) under " checked" ("1" or "0"; no
/// attribute can have that name); " modal" on an element in the top layer (:modal).
/// Not :defined (HTML §4.13.4): the custom element state is undefined, failed or precustomized;
/// unset is undefined for an HTML element whose name is a valid custom element name.
let notDefined (node: DomNode) =
    match node.ceState with
    | 1 | 2 | 4 -> true
    | 0 ->
        match node.kind with
        | ElementNode (tag, _, _, _) when node.namespaceKind = Dom.HTML ->
            tag.Length > 1 && tag.[0] >= 'a' && tag.[0] <= 'z' && tag.Contains("-")
            && tag <> "annotation-xml" && tag <> "color-profile" && tag <> "missing-glyph"
            && not (tag.StartsWith("font-face", System.StringComparison.Ordinal))
        | _ -> false
    | _ -> false

let isFragmentTarget (node: DomNode) =
    match node.hooks.fragmentTarget with
    | Some target -> obj.ReferenceEquals(target, node)
    | None -> false

let selectorAttrs (node: DomNode) (attrs: Map<string, string>) =
    let attrs = if node.topLayer <> 0 then Map.add " modal" "1" attrs else attrs
    let attrs = if isFragmentTarget node then Map.add " target" "1" attrs else attrs
    let attrs = if notDefined node then Map.add " undefined" "1" attrs else attrs
    if isHtmlControl node "input" then Map.add " checked" (if isChecked node then "1" else "0") attrs
    elif isHtmlControl node "option" then Map.add " checked" (if isSelected node then "1" else "0") attrs
    else attrs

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

/// Change selector state separately from the caller's decision to dirty layout.
let updateHovered (node: DomNode) (hovered: bool) =
    if node.interactiveState.IsHovered = hovered then false
    else
        node.interactiveState.IsHovered <- hovered
        node.hooks.selectorStateVersion <- node.hooks.selectorStateVersion + 1
        true

let setHovered node hovered =
    if updateHovered node hovered then markDirty node

/// Set focus state on a node (marks as dirty if changed)
let setFocused (node: DomNode) (focused: bool) =
    if node.interactiveState.IsFocused <> focused then
        node.interactiveState.IsFocused <- focused
        node.hooks.selectorStateVersion <- node.hooks.selectorStateVersion + 1
        match node.parent with
        | Some parent when parent.shadowRoot.IsNone ->
            adjustFocusedDescendants parent (if focused then 1 else -1)
        | _ -> ()
        markDirty node

let updateActive (node: DomNode) (active: bool) =
    if node.interactiveState.IsActive = active then false
    else
        node.interactiveState.IsActive <- active
        node.hooks.selectorStateVersion <- node.hooks.selectorStateVersion + 1
        true

let setActive node active =
    if updateActive node active then markDirty node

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
        match node.templateContent with
        | Some content ->
            // A template's children are made in its content's (inert) document.
            withFactoryOwner factory content.ownerDocument (fun () ->
                for child in children do appendChild content (fromDomNode factory child))
        | None ->
            for child in children do appendChild node (fromDomNode factory child)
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

let isCssStyleType (value: string option) =
    match value with
    | None | Some "" -> true
    | Some text -> text.Equals("text/css", System.StringComparison.OrdinalIgnoreCase)

let isCssStyleElement (node: DomNode) =
    match node.kind with
    | ElementNode ("style", attrs, _, _) -> isCssStyleType (Map.tryFind "type" attrs)
    | _ -> false

/// HTML uses child text content, not the sheet's mutable rule list or descendant text.
let styleElementSource (node: DomNode) =
    match node.firstChild with
    | None -> ""
    | Some child when child.nextSibling.IsNone ->
        match child.kind with TextNode text -> text | _ -> ""
    | _ -> node.children |> List.choose (fun child -> match child.kind with TextNode text -> Some text | _ -> None) |> String.concat ""

let private sheetText (sheet: InlineCssSheet) =
    if sheet.Disabled then None
    else
        match sheet.Text with
        | Some text -> Some text
        | None ->
            let text = sheet.Rules |> Seq.map (fun rule -> rule.Source) |> String.concat "\n"
            sheet.Text <- Some text
            sheet.Text

let inlineStyleText (node: DomNode) =
    if not (isCssStyleElement node) then None
    else
        match node.inlineSheet with
        | None -> Some (styleElementSource node)
        | Some sheet -> sheetText sheet

/// In cascade order, after the tree's ordinary style sheets. Subscribe to empty
/// and disabled sheets too: insertRule and re-enabling them affect the cascade.
let adoptedStyleSources (root: DomNode) =
    match root.adoptedSheets with
    | Some state when state.Sheets.Count > 0 ->
        if not state.Observing then
            for sheet in state.Sheets do
                sheet.Adopters <- Map.add root.id root sheet.Adopters
            state.Observing <- true
            if nodeKind root <> 9 then root.hooks.activeStyleOwners <- root.hooks.activeStyleOwners + 1
        [ for sheet in state.Sheets do
            match sheetText sheet with
            | Some text when text <> "" -> yield text, sheet.Media
            | _ -> () ]
    | _ -> []

/// Get next sibling of a node
let getNextSibling (node: DomNode) : DomNode option =
    node.nextSibling

/// Get previous sibling of a node
let getPreviousSibling (node: DomNode) : DomNode option =
    node.previousSibling

/// DOM contains is inclusive and stops at the root of the light or shadow tree.
let contains (ancestor: DomNode) (descendant: DomNode) : bool =
    let mutable current = descendant
    let mutable atRoot = false
    while not atRoot && not (same current ancestor) do
        match current.parent with
        | Some parent when linkedChild parent current -> current <- parent
        | _ -> atRoot <- true
    not atRoot

// --- cloneNode ---

/// An element's attribute names in attribute-list order: the order they were added in
/// (attrOrder), then any the map holds that it does not name.
let attributeNamesInOrder (node: DomNode) : string list =
    match node.kind with
    | ElementNode (_, attrs, _, _) ->
        let ordered = node.attrOrder |> List.filter (fun n -> Map.containsKey n attrs)
        let rest = attrs |> Map.toList |> List.map fst |> List.filter (fun n -> not (List.contains n ordered))
        ordered @ rest
    | _ -> []

/// Clone a node (deep=true clones entire subtree)
let rec cloneNode (factory: NodeFactory) (node: DomNode) (deep: bool) : DomNode =
    match node.kind with
    | TextNode text -> createText factory text
    | CommentNode text -> createComment factory text
    | ElementNode (tag, attrs, styles, _listeners) ->
        let clone =
            createElementWithNamespace factory tag node.namespaceKind node.namespaceUri
                (attributeNamesInOrder node |> List.map (fun n -> n, Map.find n attrs))
        clone.inertScript <- node.inertScript
        // Copy styles but don't clone listeners (matches DOM spec)
        clone.kind <- ElementNode (tag, attrs, styles, [])
        copyControlState node clone
        if deep then
            for child in node.children do
                appendChild clone (cloneNode factory child true)
            match node.templateContent, clone.templateContent with
            | Some content, Some fragment ->
                // The copy's content children belong to the copy's content document.
                withFactoryOwner factory fragment.ownerDocument (fun () ->
                    for child in content.children do
                        appendChild fragment (cloneNode factory child true))
            | _ -> ()
        clone

/// Sets the node document of `node` and its shadow-including descendants to `owner` (DOM "adopt",
/// step 3.1); a template's content goes to `owner`'s template contents owner document (the
/// template's adopting steps, HTML §4.12.3).
let rec adoptInto (f: NodeFactory) (owner: DomNode) (node: DomNode) =
    match node.adoptedSheets with
    | Some state when state.Sheets.Count > 0 && not (node.ownerDocument |> Option.exists (fun d -> obj.ReferenceEquals(d, owner))) ->
        changingAdoptedSheets state
        state.Sheets.Clear()
        state.ClearTarget ()
    | _ -> ()
    node.ownerDocument <- Some owner
    for child in node.children do adoptInto f owner child
    match node.shadowRoot with Some shadow -> adoptInto f owner shadow | None -> ()
    match node.templateContent with
    | Some content ->
        let inert = templateContentsOwner f owner
        if not (content.ownerDocument |> Option.exists (fun d -> obj.ReferenceEquals(d, inert))) then
            adoptInto f inert content
    | None -> ()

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
    | ElementNode ("#doctype", attrs, _, _) -> "<!DOCTYPE " + attrs.["name"] + ">"
    | ElementNode (tag, attrs, _, _) ->
        let attrStr =
            attributeNamesInOrder node |> List.map (fun k ->
                sprintf " %s=\"%s\"" k (htmlEscapeAttr (Map.find k attrs)))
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

/// What the DOM bindings keep, per world and per node, beyond the node tree itself (VM only):
/// mutation observers and their records, custom element definitions and reactions, the order
/// and namespaces of attributes set through the bindings, and the [SameObject] collections.
/// A node's part lives in its `bindingState` field, created on first use.
module Browser.DomBindings.Types

open Browser
open Browser.MutableDom

/// A custom element definition (HTML §4.13.2). The lifecycle callbacks are read from the
/// prototype when the element is defined; an absent one is undefined.
type Definition = {
    Name: string
    LocalName: string
    Constructor: JsValue
    Prototype: JsValue
    ObservedAttributes: string list
    ConnectedCallback: JsValue
    DisconnectedCallback: JsValue
    AdoptedCallback: JsValue
    AttributeChangedCallback: JsValue
    /// The elements being upgraded, innermost first; null marks one already constructed.
    mutable ConstructionStack: JsValue list
}

/// An entry of an element's custom element reaction queue.
type Reaction =
    | UpgradeReaction of Definition
    | CallbackReaction of JsValue * JsValue list

/// A MutationRecord (DOM §4.3.3). Its NodeLists are made when first read.
[<SharedJsObject>]
type MutationRecordState = {
    Type: string
    Target: DomNode
    Added: DomNode list
    Removed: DomNode list
    Previous: DomNode option
    Next: DomNode option
    AttributeName: string option
    AttributeNamespace: string option
    OldValue: string option
    mutable AddedList: JsValue option
    mutable RemovedList: JsValue option
}

/// A MutationObserver (DOM §4.3.1). `Sequence` orders the observers as they were created.
[<SharedJsObject>]
type MutationObserverState = {
    Callback: JsValue
    Sequence: int
    /// Nodes it is registered on.
    mutable Nodes: DomNode list
    /// Nodes holding a transient registration of it (removed from a subtree it observes).
    mutable TransientNodes: DomNode list
    /// The record queue, newest first.
    mutable Records: MutationRecordState list
}

/// A URLSearchParams object (URL Standard §6.2): its list of name-value pairs, and the update
/// steps of the URL object it belongs to (None for one made by its constructor).
[<SharedJsObject>]
type UrlSearchParamsState = {
    mutable List: (string * string) list
    mutable Update: (unit -> unit) option
}

/// A URL object (URL Standard §6.1): its URL record and its query object.
[<SharedJsObject>]
type UrlState = {
    mutable Url: WhatwgUrl.UrlRecord
    Query: UrlSearchParamsState
}

/// A URLSearchParams iterator (WebIDL default iterator object): `Kind` 0 entries, 1 keys,
/// 2 values; it reads the list as it is at each step.
[<SharedJsObject>]
type UrlSearchParamsIteratorState = {
    Target: UrlSearchParamsState
    Kind: int
    mutable Index: int
}

/// A registered observer (DOM §4.3); a transient one has the registration it came from.
type Registration = {
    Observer: MutationObserverState
    mutable ChildList: bool
    mutable Attributes: bool
    mutable CharacterData: bool
    mutable Subtree: bool
    mutable AttributeOldValue: bool
    mutable CharacterDataOldValue: bool
    mutable AttributeFilter: string list option
    Source: Registration option
}

/// The namespace, prefix and local name of an attribute set through a namespaced method; an
/// attribute without one has no namespace and its local name is its qualified name.
type AttributeName = {
    Qualified: string
    Namespace: string option
    Prefix: string option
    Local: string
}

/// Custom element states (HTML §4.13.1). Unset: derived from the element's name when read.
[<RequireQualifiedAccess>]
module CeState =
    let unset = 0
    let undefinedState = 1
    let failed = 2
    let uncustomized = 3
    let precustomized = 4
    let custom = 5

type NodeState = {
    /// Names of attributes the bindings added, newest first: they follow the attributes the
    /// node was created with (which keep the tree's order).
    mutable AttributeOrder: string list
    mutable AttributeNames: AttributeName list
    /// Attr objects handed out, by qualified name.
    mutable AttrObjects: (string * JsValue) list
    mutable ChildNodes: JsValue option
    mutable Children: JsValue option
    mutable ClassList: JsValue option
    mutable Attributes: JsValue option
    mutable Observers: Registration list
    mutable CeState: int
    mutable CeDefinition: Definition option
    /// The custom element reaction queue, oldest first.
    mutable CeReactions: Reaction list
    mutable IsValue: string option
}

/// One world's DOM binding state.
type World = {
    Ctx: VmDom.Context
    Realm: Binding.Realm
    // Mutation observers (DOM §4.3).
    mutable MutationObservers: MutationObserverState list
    mutable NextObserver: int
    mutable MutationMicrotaskQueued: bool
    /// Primitive mutations made while this is positive queue no records of their own: the
    /// algorithm that made them queues the record the specification asks for.
    mutable Suppress: int
    /// The task that notifies mutation observers.
    mutable NotifyTask: JsValue
    // Custom elements (HTML §4.13).
    mutable Definitions: Definition list
    /// whenDefined promises not yet resolved: name, promise, resolve function.
    mutable WhenDefined: (string * JsValue * JsValue) list
    mutable DefinitionRunning: bool
    mutable ReactionStack: ResizeArray<DomNode> list
    Backup: ResizeArray<DomNode>
    mutable BackupQueued: bool
    mutable BackupTask: JsValue
    // Collections: a counter every tree, attribute or text change advances.
    mutable Version: int
    mutable Prototypes: (string * JsValue) list
    mutable CollectionTraps: JsValue
    /// The key under which a collection proxy answers its own state (a symbol of this world).
    mutable CollectionKey: JsValue
    /// What a protected call returns when the callee threw (after reporting it).
    mutable Failed: JsValue
    mutable ReportAndFail: JsValue
}

let mutable private current: World option = None

let setWorld (world: World) = current <- Some world
let world () : World = current.Value
let hasWorld () = current.IsSome

let prototypeNamed (name: string) : JsValue =
    match List.tryFind (fun (n, _) -> n = name) (world ()).Prototypes with
    | Some (_, p) -> p
    | None -> Binding.prototypeOf (world ()).Realm name

/// A URLSearchParams object with the list (no URL object yet).
let newUrlSearchParams (list: (string * string) list) : UrlSearchParamsState =
    let state = { List = list; Update = None }
    Binding.setPrototype (world ()).Realm (JsInterop.ofShared state) (prototypeNamed "URLSearchParams")
    state

let tryNodeState (node: DomNode) : NodeState option =
    match node.bindingState with
    | Some state -> Some (unbox<NodeState> state)
    | None -> None

let nodeState (node: DomNode) : NodeState =
    match node.bindingState with
    | Some state -> unbox<NodeState> state
    | None ->
        let state =
            { AttributeOrder = []; AttributeNames = []; AttrObjects = []
              ChildNodes = None; Children = None; ClassList = None; Attributes = None
              Observers = []
              CeState = CeState.unset; CeDefinition = None; CeReactions = []; IsValue = None }
        node.bindingState <- Some (box state)
        state

// ---- tree helpers every algorithm uses ---------------------------------------------------

let htmlNamespace = "http://www.w3.org/1999/xhtml"
let svgNamespace = "http://www.w3.org/2000/svg"
let mathmlNamespace = "http://www.w3.org/1998/Math/MathML"
let xmlNamespace = "http://www.w3.org/XML/1998/namespace"
let xmlnsNamespace = "http://www.w3.org/2000/xmlns/"

let isShadowRoot (node: DomNode) =
    match node.kind with
    | ElementNode ("#shadow-root", _, _, _) -> true
    | _ -> false

/// The node's tree parent: none for a shadow root (whose `parent` is its host).
let treeParent (node: DomNode) = if isShadowRoot node then None else node.parent

/// Connected: the shadow-including root is a document.
let isConnected (node: DomNode) =
    let mutable current = node
    while current.parent.IsSome do current <- current.parent.Value
    nodeKind current = 9

/// The tag the element was created with (its qualified name).
let qualifiedNameOf (node: DomNode) =
    match node.kind with
    | ElementNode (tag, _, _, _) -> tag
    | _ -> ""

let localNameOf (node: DomNode) =
    let tag = qualifiedNameOf node
    let colon = tag.IndexOf ':'
    if colon >= 0 && node.namespaceUri.IsSome then tag.Substring(colon + 1) else tag

let isHtmlElement (node: DomNode) = nodeKind node = 1 && node.namespaceUri = Some htmlNamespace

/// The document that owns nodes created for this node.
let documentOf (node: DomNode) =
    if nodeKind node = 9 then node
    else
        match node.ownerDocument with
        | Some document -> document
        | None -> node

/// DOM "is an HTML document": a document whose type is "html" (every document but one
/// DOMImplementation.createDocument made, and the copies and template documents of such).
let isHtmlDocument (document: DomNode) = not document.xmlDocument

/// "In the HTML namespace and its node document is an HTML document": the elements whose tag and
/// attribute names fold case (tagName, getAttribute, getElementsByTagName).
let isHtmlElementInHtmlDocument (node: DomNode) = isHtmlElement node && isHtmlDocument (documentOf node)

/// Advances the collections' version (their cached items are recomputed when next read).
let changed () =
    let w = world ()
    w.Version <- w.Version + 1

/// Calls `fn` with `this` and the arguments; an exception it throws is reported (HTML "report
/// the exception") and the call returns `Failed`.
let callReporting (fn: JsValue) (thisArg: JsValue) (values: JsValue list) : JsValue =
    let w = world ()
    let array = JsInterop.newArray values.Length
    values |> List.iteri (fun i v -> JsInterop.setIndex array i v)
    JsInterop.invokeCatching fn thisArg array w.ReportAndFail

let failed (value: JsValue) = JsInterop.strictEquals value (world ()).Failed

/// Runs `body` with the primitive mutations' own records suppressed.
let suppressed (body: unit -> 'T) : 'T =
    let w = world ()
    w.Suppress <- w.Suppress + 1
    try body ()
    finally w.Suppress <- w.Suppress - 1

// ---- names ----------------------------------------------------------------------------------

/// A name an attribute (or, `element`, an element) may have: not empty, and without ASCII
/// whitespace, NUL, `/`, `>`, `<` (and for an attribute `=`, quotes).
let validName (element: bool) (name: string) =
    name <> ""
    && (not element || (let c = name.[0] in (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '_' || c = ':' || c > '\u007f'))
    && not (name |> Seq.exists (fun c ->
        c = ' ' || c = '\t' || c = '\n' || c = '\012' || c = '\r' || c = '\000' || c = '/' || c = '>' || c = '<'
        || (not element && (c = '=' || c = '"' || c = '\''))))

let invalidName<'T> (name: string) : 'T =
    Binding.throwDomException<'T> "InvalidCharacterError" ("'" + name + "' is not a valid name.")

/// "Validate and extract" (DOM §1.4): namespace, prefix, local name.
let validateAndExtract (ns: string option) (qualifiedName: string) (element: bool) =
    let ns = match ns with Some "" -> None | other -> other
    if not (validName element qualifiedName) then invalidName<unit> qualifiedName
    let colon = qualifiedName.IndexOf ':'
    let prefix, local =
        if colon >= 0 then Some (qualifiedName.Substring(0, colon)), qualifiedName.Substring(colon + 1)
        else None, qualifiedName
    if colon >= 0 && (local = "" || local.Contains ":" || prefix = Some "") then invalidName<unit> qualifiedName
    let fail () = Binding.throwDomException<unit> "NamespaceError" ("'" + qualifiedName + "' is not allowed in this namespace.")
    if prefix.IsSome && ns.IsNone then fail ()
    if prefix = Some "xml" && ns <> Some xmlNamespace then fail ()
    if (qualifiedName = "xmlns" || prefix = Some "xmlns") && ns <> Some xmlnsNamespace then fail ()
    if ns = Some xmlnsNamespace && not (qualifiedName = "xmlns" || prefix = Some "xmlns") then fail ()
    ns, prefix, local


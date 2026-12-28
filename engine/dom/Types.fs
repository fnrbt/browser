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

/// A Range (DOM §5.5): its start and end boundary points. Not live: a later mutation does not
/// move them (DOM's removing / insertion steps for ranges are not run), so an offset can come to
/// lie past its node's length; the members clamp it where they read it.
[<SharedJsObject>]
type RangeState = {
    mutable StartNode: DomNode
    mutable StartOffset: int64
    mutable EndNode: DomNode
    mutable EndOffset: int64
}

type ResizeBoxOption = ContentBox | BorderBox | DevicePixelContentBox

type ResizeObservation = {
    Node: DomNode
    Box: ResizeBoxOption
    mutable LastReported: float * float
}

[<SharedJsObject>]
type ResizeObserverState = {
    Callback: JsValue
    Sequence: int
    mutable Targets: ResizeObservation list
}

[<SharedJsObject>]
type ResizeObserverEntryState = {
    Target: DomNode
    Rect: JsValue
    ContentSize: JsValue
    BorderSize: JsValue
    DeviceSize: JsValue
}

[<SharedJsObject>]
type ResizeObserverSizeState = { Inline: float; Block: float }

[<SharedJsObject>]
type DomRectReadOnlyState = { mutable Rect: DamageTracker.Rect }

/// A MutationObserver (DOM §4.3.1). `Sequence` orders the observers as they were created.
[<SharedJsObject>]
type MutationObserverState = {
    Callback: JsValue
    Sequence: int
    /// In the world's pending set, even if takeRecords() has emptied the queue.
    mutable Pending: bool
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
    List: ResizeArray<string * string>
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

// ---- events (DOM §2, HTML §8.1.8) ------------------------------------------------------------

/// An event listener (DOM §2.7). An event handler's listener (HTML §8.1.8.1) has `Handler` set
/// and no callback: it runs the handler of its type of the target it is registered on.
type Listener = {
    Type: string
    Callback: JsValue
    Capture: bool
    Passive: bool
    Once: bool
    Handler: bool
    mutable Removed: bool
}

/// An entry of an event handler map (HTML §8.1.8.1): the handler's value (null or a callback),
/// or the body of a content attribute not compiled yet, and the listener that runs it.
type HandlerEntry = {
    Name: string
    mutable Value: JsValue
    mutable Source: string option
    /// The element whose content attribute `Source` is (the body or frameset for a handler
    /// it reflects onto the window): its scope chain is the handler's.
    mutable SourceElement: DomNode option
    mutable Listener: Listener option
}

/// An event target's listener list, in registration order, and its event handler map.
type Listeners = {
    mutable List: Listener list
    mutable Handlers: HandlerEntry list
}

/// The state of an event target that is not a node: an object of EventTarget or of AbortSignal
/// (its own JS object), the window, and an object of the QuoteLang surface whose prototype chain
/// reaches EventTarget.prototype (MediaSource, ...; its `Owner`).
[<SharedJsObject>]
type TargetState = {
    Events: Listeners
    /// The object the state is for; null when it is this record's own JS object.
    Owner: JsValue
    // AbortSignal (DOM §3.2).
    IsSignal: bool
    mutable Aborted: bool
    mutable Reason: JsValue
    mutable AbortAlgorithms: (unit -> unit) list
    mutable Dependent: bool
    mutable SourceSignals: TargetState list
    mutable DependentSignals: TargetState list
}

let newTargetState (owner: JsValue) (isSignal: bool) : TargetState =
    { Events = { List = []; Handlers = [] }; Owner = owner; IsSignal = isSignal
      Aborted = false; Reason = JsInterop.undefined (); AbortAlgorithms = []
      Dependent = false; SourceSignals = []; DependentSignals = [] }

/// A MessagePort (HTML §9.4.4): its event target (made when first needed), the port it is
/// entangled with, its port message queue (the data of the messages not yet delivered) and
/// whether that is enabled, whether a delivery task is queued, and whether it was closed.
[<SharedJsObject>]
type MessagePortState = {
    mutable Target: TargetState option
    mutable Peer: MessagePortState option
    mutable Enabled: bool
    mutable Closed: bool
    mutable Pending: JsValue list
    mutable Incoming: JsValue list
    mutable Scheduled: bool
    mutable Forward: (JsValue -> unit) option
    mutable Disconnect: (unit -> unit) option
}

/// The event target of a MessagePort.
let portTarget (port: MessagePortState) : TargetState =
    match port.Target with
    | Some t -> t
    | None ->
        let t = newTargetState (JsInterop.ofShared port) false
        port.Target <- Some t
        t

/// An event target.
type Target =
    | NodeTarget of DomNode
    | ObjectTarget of TargetState

/// An entry of an event's path (DOM §2.9): null stands for an absent target.
type PathEntry = {
    Item: Target
    InvocationTarget: JsValue
    InShadowTree: bool
    ShadowAdjustedTarget: JsValue
    RelatedTarget: JsValue
    RootOfClosedTree: bool
    /// The entry is the slot the event's target is assigned to, in a closed shadow tree.
    SlotInClosedTree: bool
}

/// An Event (DOM §2.2). `Interfaces` are those it implements, most derived first; `Fields` the
/// members of its init dictionary, converted (Event's subclasses answer their attributes from
/// them).
[<SharedJsObject>]
type EventState = {
    Interfaces: string list
    mutable Type: string
    mutable Target: JsValue
    mutable RelatedTarget: JsValue
    mutable CurrentTarget: JsValue
    mutable Phase: int
    mutable Bubbles: bool
    mutable Cancelable: bool
    Composed: bool
    mutable StopPropagation: bool
    mutable StopImmediate: bool
    mutable Canceled: bool
    mutable InPassiveListener: bool
    mutable Initialized: bool
    mutable Dispatching: bool
    mutable Trusted: bool
    TimeStamp: float
    Path: ResizeArray<PathEntry>
    Fields: JsValue
}

/// The stable WindowProxy of one connected frame element, independent of its active document.
[<SharedJsObject>]
type FrameContext = {
    Element: DomNode
    Parent: FrameContext option
    mutable Name: string
    mutable Proxy: JsValue
    mutable OpaqueSandbox: bool
    mutable Document: (string * DomNode) option
    mutable Closed: bool
}

type NodeState = {
    /// On a frame element, its current context; on a frame document, its window.
    mutable Frame: FrameContext option
    /// Names of attributes the bindings added, newest first: they follow the attributes the
    /// node was created with (which keep the tree's order).
    mutable AttributeOrder: string list
    mutable AttributeNames: AttributeName list
    /// Attr objects handed out, by qualified name.
    mutable AttrObjects: (string * JsValue) list
    mutable ChildNodes: JsValue option
    mutable Children: JsValue option
    mutable ClassList: JsValue option
    mutable Part: JsValue option
    mutable StyleSheetList: JsValue option
    /// A select's options and selectedOptions.
    mutable Options: JsValue option
    mutable SelectedOptions: JsValue option
    /// A form's elements (an HTMLFormControlsCollection).
    mutable FormElements: JsValue option
    /// How many index properties (0, 1, ...) the select element has as own accessors.
    mutable SelectIndexCount: int
    mutable Attributes: JsValue option
    mutable Observers: Registration list
    mutable CeState: int
    mutable CeDefinition: Definition option
    /// The custom element reaction queue, oldest first.
    mutable CeReactions: Reaction list
    mutable IsValue: string option
    /// Event listeners and handlers.
    mutable Events: Listeners option
    /// A form control's custom validity error message (HTML §4.10.20.3).
    mutable CustomValidity: string
    /// The control's ValidityState ([SameObject]).
    mutable Validity: JsValue option
    /// A dialog's return value and is-modal flag (HTML §4.11.4).
    mutable ReturnValue: string
    mutable Modal: bool
    /// A file input's selected files: its FileList (HTML §4.10.5.1.18), once asked for or set.
    mutable Files: JsValue option
    /// The HTML canvas's one 2D context; changing bitmap dimensions does not replace it.
    mutable CanvasContext: JsValue option
}

/// One world's DOM binding state.
type World = {
    Ctx: VmDom.Context
    Realm: Binding.Realm
    // Mutation observers (DOM §4.3).
    mutable PendingMutationObservers: MutationObserverState list
    mutable NextObserver: int
    /// Skip the ancestor walk when there are no registrations, without keeping
    /// every observed subtree alive from the world.
    mutable MutationObserverCount: int
    QueueMutationTask: unit -> unit
    /// Primitive mutations made while this is positive queue no records of their own: the
    /// algorithm that made them queues the record the specification asks for.
    mutable Suppress: int
    mutable ResizeObservers: ResizeObserverState list
    mutable NextResizeObserver: int
    mutable ResizeSample: (IncrementalLayout.MLayoutBox * float) option
    mutable RequestResizeFrame: unit -> unit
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
    mutable CssRuleListTraps: JsValue
    mutable StyleSheetListTraps: JsValue
    mutable AdoptedSheetTraps: JsValue
    mutable RuleStyleTraps: JsValue
    /// The key under which a collection proxy answers its own state (a symbol of this world).
    mutable CollectionKey: JsValue
    /// Symbols under which a CSSStyleRule keeps its mutable RuleState and its live style proxy.
    mutable RuleStateKey: JsValue
    mutable RuleStyleKey: JsValue
    /// What a protected call returns when the callee threw (after reporting it).
    mutable Failed: JsValue
    mutable ReportAndFail: JsValue
    // Events.
    /// The window's listeners and handlers.
    Window: TargetState
    mutable FrameTraps: JsValue
    mutable FramePrototype: JsValue
    mutable WindowNames: JsValue
    mutable PublishedFrameNames: Set<string>
    mutable PublishedFrameCount: int
    /// The key under which an object of the QuoteLang surface keeps its TargetState.
    mutable TargetKey: JsValue
    mutable EventTargetPrototype: JsValue
    InvokeObjectListener: JsValue
    /// The constructors of the event interfaces, for the events the host fires.
    mutable EventConstructors: (string * JsValue) list
    mutable Performance: JsValue
    mutable NavigationTimingEntry: JsValue
    /// Set while an exception is reported (an error in an error handler is not reported again).
    mutable ReportingError: bool
    /// A function that returns undefined (what a call whose exception is dropped returns).
    mutable Swallow: JsValue
    /// Exceptions caught by `callReporting`, newest first, reported once the call has returned
    /// (not from inside the catch, while the throwing frames are still being unwound).
    mutable PendingErrors: JsValue list
    /// Reports an exception (Events.reportError).
    mutable Reporter: JsValue -> unit
    /// "Report an exception" when the ErrorEvent was not canceled: to the developer console,
    /// with the script URL of the error ("" when not known). On the VM the host's uncaught-error
    /// report (VmEntry).
    mutable ReportToConsole: JsValue -> string -> unit
    /// The window's current event (HTML window.event): the event whose listener runs, or
    /// undefined.
    mutable CurrentEvent: JsValue
    /// Set while the host runs a task (input, a lifecycle event): the JavaScript execution
    /// context stack is empty outside the callbacks it calls, so a microtask checkpoint follows
    /// each of them ("clean up after running script").
    mutable HostTask: bool
    /// Callbacks of listeners running, outermost first counted.
    mutable CallbackDepth: int
    /// Follows a hyperlink (the activation behaviour of an `a` or `area` element with href):
    /// set by the host.
    mutable FollowHyperlink: DomNode -> unit
    /// Performs a microtask checkpoint: set by the host.
    mutable MicrotaskCheckpoint: unit -> unit
    /// The elements whose click() runs (HTML "click in progress flag").
    mutable ClickInProgress: DomNode list
    /// Navigates for a form submission (method "get" or "post", the action as the form gives
    /// it, the content type and the body; for get the body is the query): set by the host.
    mutable SubmitForm: string -> string -> string -> string -> unit
    /// Forms whose submit event is being fired ("firing submission events").
    mutable FiringSubmission: DomNode list
    /// Forms whose entry list is being constructed ("constructing entry list").
    mutable ConstructingEntryList: DomNode list
    /// The blob URL store (File API §8.3): each blob URL URL.createObjectURL made for a Blob or
    /// File and not yet revoked, with the object.
    mutable BlobUrls: (string * JsValue) list
    mutable BlobUrlSerial: int
    /// The getter / setter pairs of a select's index properties, by index (shared by all selects).
    SelectIndexAccessors: ResizeArray<JsValue * JsValue>
    /// URL.createObjectURL and revokeObjectURL of the QuoteLang surface, which keeps the object
    /// URLs of what is not a Blob (a MediaSource); undefined when it has none.
    mutable SurfaceCreateObjectUrl: JsValue
    mutable SurfaceRevokeObjectUrl: JsValue
}

let mutable private current: World option = None

let setWorld (world: World) = current <- Some world
let world () : World = current.Value
let hasWorld () = current.IsSome

let prototypeNamed (name: string) : JsValue =
    match List.tryFind (fun (n, _) -> n = name) (world ()).Prototypes with
    | Some (_, p) -> p
    | None -> Binding.prototypeOf (world ()).Realm name

/// Replace the contents without changing the object seen by live iterators.
let replaceUrlSearchParams (state: UrlSearchParamsState) (pairs: (string * string) list) =
    state.List.Clear()
    for pair in pairs do state.List.Add(pair)

let urlSearchParamsList (state: UrlSearchParamsState) =
    [ for i in 0 .. state.List.Count - 1 -> state.List.[i] ]

/// A URLSearchParams object with the list (no URL object yet).
let newUrlSearchParams (list: (string * string) list) : UrlSearchParamsState =
    let state = { List = ResizeArray<string * string>(); Update = None }
    replaceUrlSearchParams state list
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
            { Frame = None; AttributeOrder = []; AttributeNames = []; AttrObjects = []
              ChildNodes = None; Children = None; ClassList = None; Part = None; StyleSheetList = None; Options = None; SelectedOptions = None; FormElements = None; SelectIndexCount = 0; Attributes = None
              Observers = []
              CeState = CeState.unset; CeDefinition = None; CeReactions = []; IsValue = None; Events = None
              CustomValidity = ""; Validity = None; ReturnValue = ""; Modal = false; Files = None; CanvasContext = None }
        node.bindingState <- Some (box state)
        state

// ---- tree helpers every algorithm uses ---------------------------------------------------

let htmlNamespace = "http://www.w3.org/1999/xhtml"
let svgNamespace = "http://www.w3.org/2000/svg"
let mathmlNamespace = "http://www.w3.org/1998/Math/MathML"
let xmlNamespace = "http://www.w3.org/XML/1998/namespace"
let xmlnsNamespace = "http://www.w3.org/2000/xmlns/"

/// Sets an element's custom element state, mirrored on the tree node for :defined.
let setCeState (element: DomNode) (state: int) =
    (nodeState element).CeState <- state
    setCustomElementState element state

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
    let result = JsInterop.invokeCatching fn thisArg array w.ReportAndFail
    if JsInterop.strictEquals result w.Failed then
        while not w.PendingErrors.IsEmpty do
            let error = List.head w.PendingErrors
            w.PendingErrors <- List.tail w.PendingErrors
            w.Reporter error
    result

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


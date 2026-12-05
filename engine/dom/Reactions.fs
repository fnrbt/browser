/// Custom elements (HTML §4.13): definitions, element creation and upgrades, the custom
/// element reactions stack and backup element queue, and [CEReactions].
///
/// Reactions are queued by the tree algorithms and by the tree's mutation hooks (so the
/// parser's and innerHTML's insertions run them too): an element becoming connected gets its
/// connectedCallback or an upgrade, one leaving the document its disconnectedCallback, an
/// attribute change its attributeChangedCallback. A member marked [CEReactions] in the IDL
/// pushes an element queue and runs it when it returns (the generated binding does that).
/// Without a queue on the stack (a mutation outside any such member) the element goes to the
/// backup element queue, run by a microtask, and before the next parser-inserted script.
module Browser.DomBindings.Reactions

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

// ---- names -----------------------------------------------------------------------------------

let private reservedNames =
    [ "annotation-xml"; "color-profile"; "font-face"; "font-face-src"; "font-face-uri"
      "font-face-format"; "font-face-name"; "missing-glyph" ]

let private isPotentialNameChar (c: char) =
    c = '-' || c = '.' || c = '_' || (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || c = '·'
    || (c >= 'À' && c <= 'Ö') || (c >= 'Ø' && c <= 'ö') || (c >= 'ø' && c <= 'ͽ')
    || (c >= 'Ϳ' && c <= '῿') || c = '‌' || c = '‍' || c = '‿' || c = '⁀'
    || (c >= '⁰' && c <= '↏') || (c >= 'Ⰰ' && c <= '⿯') || (c >= '、' && c <= '퟿')
    || (c >= '豈' && c <= '﷏') || (c >= 'ﷰ' && c <= '�') || (c >= '\uD800' && c <= '\uDFFF')

/// A valid custom element name (HTML §4.13.2).
let isValidCustomElementName (name: string) =
    name.Length > 1 && name.[0] >= 'a' && name.[0] <= 'z' && name.Contains "-"
    && Seq.forall isPotentialNameChar name
    && not (List.contains name reservedNames)

// ---- state -------------------------------------------------------------------------------------

/// The element's custom element state; unset means undefined for a valid custom element name
/// (or an element with an `is` value) in the HTML namespace and uncustomized otherwise.
let stateOf (element: DomNode) =
    match tryNodeState element with
    | Some state when state.CeState <> CeState.unset -> state.CeState
    | other ->
        let hasIs = match other with Some s -> s.IsValue.IsSome | None -> false
        if isHtmlElement element && (hasIs || isValidCustomElementName (localNameOf element)) then CeState.undefinedState
        else CeState.uncustomized

let isCustom (element: DomNode) =
    match tryNodeState element with
    | Some state -> state.CeState = CeState.custom
    | None -> false

let isDefined (element: DomNode) =
    let state = stateOf element
    state = CeState.uncustomized || state = CeState.custom

/// Any definition exists: before the first one no element can be custom or upgraded.
let active () = not (world ()).Definitions.IsEmpty

/// "Look up a custom element definition".
let lookup (ns: string option) (localName: string) (isValue: string option) : Definition option =
    if ns <> Some htmlNamespace then None
    else
        let w = world ()
        match w.Definitions |> List.tryFind (fun d -> d.Name = localName && d.LocalName = localName) with
        | Some d -> Some d
        | None ->
            match isValue with
            | Some value -> w.Definitions |> List.tryFind (fun d -> d.Name = value && d.LocalName = localName)
            | None -> None

let private definitionOf (element: DomNode) =
    lookup element.namespaceUri (localNameOf element) (match tryNodeState element with Some s -> s.IsValue | None -> None)

// ---- queues ------------------------------------------------------------------------------------

/// "Enqueue an element on the appropriate element queue".
let private enqueueElement (element: DomNode) =
    let w = world ()
    match w.ReactionStack with
    | queue :: _ -> queue.Add element
    | [] ->
        w.Backup.Add element
        if not w.BackupQueued then
            w.BackupQueued <- true
            let args = JsInterop.newArray 1
            JsInterop.setIndex args 0 w.BackupTask
            JsInterop.invoke (JsInterop.get w.Realm.Global "queueMicrotask") w.Realm.Global args |> ignore

let private appendReaction (element: DomNode) (reaction: Reaction) =
    let state = nodeState element
    state.CeReactions <- state.CeReactions @ [ reaction ]
    enqueueElement element

let [<Literal>] Connected = 0
let [<Literal>] Disconnected = 1
let [<Literal>] Adopted = 2
let [<Literal>] AttributeChanged = 3

/// "Enqueue a custom element callback reaction".
let enqueueCallback (element: DomNode) (which: int) (args: JsValue list) =
    match tryNodeState element with
    | Some { CeDefinition = Some definition } ->
        let callback =
            match which with
            | Connected -> definition.ConnectedCallback
            | Disconnected -> definition.DisconnectedCallback
            | Adopted -> definition.AdoptedCallback
            | _ -> definition.AttributeChangedCallback
        if not (Binding.isUndefined callback) then
            let observed =
                which <> AttributeChanged
                || (match args with
                    | name :: _ -> List.contains (JsInterop.toString name) definition.ObservedAttributes
                    | [] -> false)
            if observed then appendReaction element (CallbackReaction (callback, args))
    | _ -> ()

/// "Enqueue a custom element upgrade reaction".
let enqueueUpgrade (element: DomNode) (definition: Definition) =
    appendReaction element (UpgradeReaction definition)

/// "Try to upgrade an element".
let tryUpgrade (element: DomNode) =
    match definitionOf element with
    | Some definition -> enqueueUpgrade element definition
    | None -> ()

// ---- upgrade ------------------------------------------------------------------------------------

let private reportTypeError (message: string) =
    let w = world ()
    let error =
        Binding.construct w.Realm (JsInterop.get w.Realm.Global "TypeError") [ JsInterop.ofString message ]
    callReporting (JsInterop.get w.Realm.Global "reportError") w.Realm.Global [ error ] |> ignore

/// "Upgrade an element" (HTML §4.13.5). Exceptions are reported.
///
/// The constructor is called with the element as `this`, not constructed: `super()` in this
/// engine calls the parent constructor with the derived constructor's `this` and ignores what
/// it returns (js/Lang/Parser.fs, rewriteClassSuper), so an element returned by the HTMLElement
/// constructor would not become the instance. Called this way the chain of `super()` calls
/// reaches HTMLElement with the element itself. (A derived class constructor has no class-call
/// check of its own; the base class's is the HTMLElement constructor's.)
let upgrade (element: DomNode) (definition: Definition) =
    let state = nodeState element
    let current = stateOf element
    if current = CeState.undefinedState || current = CeState.uncustomized then
        state.CeDefinition <- Some definition
        state.CeState <- CeState.failed
        for name, value, ns in Attributes.entries element do
            let local = (Attributes.identity element name).Local
            enqueueCallback element AttributeChanged
                [ JsInterop.ofString local; JsInterop.nullValue (); JsInterop.ofString value; Binding.ofStringOption ns ]
        if isConnected element then enqueueCallback element Connected []
        let self = JsInterop.ofShared element
        let w = world ()
        definition.ConstructionStack <- self :: definition.ConstructionStack
        Binding.setPrototype w.Realm self definition.Prototype
        let result = callReporting definition.Constructor self []
        definition.ConstructionStack <- (match definition.ConstructionStack with _ :: rest -> rest | [] -> [])
        if failed result then
            state.CeDefinition <- None
            state.CeReactions <- []
        else
            state.CeState <- CeState.custom

/// "Invoke custom element reactions" of an element queue.
let invoke (queue: ResizeArray<DomNode>) =
    let mutable i = 0
    while i < queue.Count do
        let element = queue.[i]
        i <- i + 1
        let state = nodeState element
        while not state.CeReactions.IsEmpty do
            let reaction = state.CeReactions.Head
            state.CeReactions <- state.CeReactions.Tail
            match reaction with
            | UpgradeReaction definition -> upgrade element definition
            | CallbackReaction (callback, args) -> callReporting callback (JsInterop.ofShared element) args |> ignore
    queue.Clear()

let createBackupTask () =
    JsInterop.export0 "invokeBackupElementQueue" 0 (fun _ _ ->
        let w = world ()
        invoke w.Backup
        w.BackupQueued <- false
        JsInterop.undefined ())

/// Runs the backup element queue now (the parser, before it runs a script).
let flushBackup () =
    if hasWorld () then
        let w = world ()
        if w.Backup.Count > 0 then invoke w.Backup

// ---- [CEReactions] ---------------------------------------------------------------------------

let push () =
    let w = world ()
    w.ReactionStack <- ResizeArray<DomNode>() :: w.ReactionStack

let pop () =
    let w = world ()
    match w.ReactionStack with
    | queue :: rest ->
        w.ReactionStack <- rest
        invoke queue
    | [] -> ()

/// Runs `body` as a [CEReactions] member does.
let scope (body: unit -> 'T) : 'T =
    push ()
    try body ()
    finally pop ()

// ---- the tree's hooks ---------------------------------------------------------------------------

/// Shadow-including inclusive descendants in tree order (template contents are not).
let rec private eachShadowIncluding (node: DomNode) (visit: DomNode -> unit) =
    visit node
    match node.shadowRoot with
    | Some root -> for child in root.children do eachShadowIncluding child visit
    | None -> ()
    for child in node.children do eachShadowIncluding child visit

/// Tries to upgrade `root` and its shadow-including descendant elements (what
/// customElements.upgrade does).
let tryUpgradeTree (root: DomNode) =
    if active () then eachShadowIncluding root (fun n -> if nodeKind n = 1 then tryUpgrade n)

/// Nodes inserted into `parent` (insert, step 7.7).
let inserted (parent: DomNode) (added: DomNode list) =
    if active () && isConnected parent then
        for node in added do
            eachShadowIncluding node (fun n ->
                if nodeKind n = 1 then
                    if isCustom n then enqueueCallback n Connected []
                    else tryUpgrade n)

/// Nodes removed from `parent` (remove, steps 13-14).
let removed (parent: DomNode) (nodes: DomNode list) =
    if active () && isConnected parent then
        for node in nodes do
            eachShadowIncluding node (fun n -> if isCustom n then enqueueCallback n Disconnected [])

/// An attribute change ("handle attribute changes", step 2).
let attributeChanged (element: DomNode) (localName: string) (oldValue: string option) (value: string option) (ns: string option) =
    if isCustom element then
        enqueueCallback element AttributeChanged
            [ JsInterop.ofString localName; Binding.ofStringOption oldValue; Binding.ofStringOption value; Binding.ofStringOption ns ]

/// Nodes adopted from one document into another ("adopt", step 3.2).
let adopted (node: DomNode) (oldDocument: DomNode) (document: DomNode) =
    if active () then
        eachShadowIncluding node (fun n ->
            if isCustom n then
                enqueueCallback n Adopted [ JsInterop.ofShared oldDocument; JsInterop.ofShared document ])

// ---- creating elements -----------------------------------------------------------------------

/// The element creation primitive: an element of the namespace in the document.
let newElement (ctx: VmDom.Context) (document: DomNode) (qualifiedName: string) (ns: string option) : DomNode =
    let kind =
        match ns with
        | Some n when n = svgNamespace -> Dom.SVG
        | Some n when n = mathmlNamespace -> Dom.MathML
        | _ -> Dom.HTML
    VmDom.withOwner ctx document (fun () -> createElementWithNamespace ctx.Factory qualifiedName kind ns [])

/// "Create an element" (DOM §4.9). `synchronous`: run a definition's constructor now
/// (document.createElement); otherwise an element with a definition is upgraded by a reaction.
let createElement (ctx: VmDom.Context) (document: DomNode) (qualifiedName: string) (ns: string option)
                  (isValue: string option) (synchronous: bool) : DomNode =
    let localName =
        let colon = qualifiedName.IndexOf ':'
        if colon >= 0 && ns.IsSome then qualifiedName.Substring(colon + 1) else qualifiedName
    let definition = if active () then lookup ns localName isValue else None
    match definition with
    | Some d when d.Name <> d.LocalName ->
        // A customized built-in element: the element, then its upgrade.
        let element = newElement ctx document qualifiedName ns
        let state = nodeState element
        state.IsValue <- isValue
        state.CeState <- CeState.undefinedState
        if synchronous then upgrade element d else enqueueUpgrade element d
        element
    | Some d when synchronous ->
        let element = newElement ctx document qualifiedName ns
        (nodeState element).CeState <- CeState.undefinedState
        upgrade element d
        element
    | Some d ->
        let element = newElement ctx document qualifiedName ns
        (nodeState element).CeState <- CeState.undefinedState
        enqueueUpgrade element d
        element
    | None ->
        let element = newElement ctx document qualifiedName ns
        if isValue.IsSome then (nodeState element).IsValue <- isValue
        element

/// The HTMLElement constructor (HTML §3.2.3 "HTML element constructors"), reached by the
/// `super()` chain of a custom element constructor that `upgrade` calls with the element as
/// `this`, or constructed by `Reflect.construct(HTMLElement, args, NewTarget)` (compiled
/// classes) while an element of NewTarget's definition is being upgraded: then it returns that
/// element. `new MyElement()` outside an upgrade cannot make an element in this engine (see
/// `upgrade`) and throws.
let htmlElementConstructor (thisArg: JsValue) : JsValue =
    let w = world ()
    let objectCtor = w.Realm.ObjectCtor
    let prototype =
        if JsInterop.valueKind thisArg >= 6 then Binding.callWith (JsInterop.get objectCtor "getPrototypeOf") objectCtor [ thisArg ]
        else JsInterop.undefined ()
    let byElement =
        match JsInterop.tryShared<DomNode> thisArg with
        | Some element ->
            match tryNodeState element with
            | Some { CeDefinition = Some d } -> Some d
            | _ -> None
        | None -> None
    let definition =
        match byElement with
        | Some d -> Some d
        | None -> w.Definitions |> List.tryFind (fun d -> JsInterop.strictEquals d.Prototype prototype)
    match definition with
    | None -> Binding.typeError<JsValue> "Illegal constructor"
    | Some definition ->
        match definition.ConstructionStack with
        | [] ->
            Binding.typeError<JsValue>
                "Failed to construct 'HTMLElement': this engine creates custom elements through document.createElement or the parser, not 'new'."
        | top :: rest ->
            if JsInterop.isNullOrUndefined top then
                Binding.throwDomException<JsValue> "InvalidStateError" "Failed to construct 'HTMLElement': this instance is already constructed"
            else
                definition.ConstructionStack <- JsInterop.nullValue () :: rest
                top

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

/// "Look up a custom element definition" for `document`: none in a document without a browsing
/// context (an inert template document, a DOMParser or createHTMLDocument document); in this
/// world only the window's document has one.
let lookup (document: DomNode) (ns: string option) (localName: string) (isValue: string option) : Definition option =
    if ns <> Some htmlNamespace then None
    else
        let w = world ()
        if w.Definitions.IsEmpty then None
        elif not (localName.Contains('-')) && isValue.IsNone then None
        elif not (obj.ReferenceEquals(document, w.Ctx.Document)) then None
        else
            match w.Definitions |> List.tryFind (fun d -> d.Name = localName && d.LocalName = localName) with
            | Some d -> Some d
            | None ->
                match isValue with
                | Some value -> w.Definitions |> List.tryFind (fun d -> d.Name = value && d.LocalName = localName)
                | None -> None

let private definitionOf (element: DomNode) =
    lookup (documentOf element) element.namespaceUri (localNameOf element) (match tryNodeState element with Some s -> s.IsValue | None -> None)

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

/// Construct(C) with no arguments (Reflect.construct); an exception is reported and the result
/// is `Failed`.
let private constructReporting (ctor: JsValue) =
    let w = world ()
    let reflect = JsInterop.get w.Realm.Global "Reflect"
    callReporting (JsInterop.get reflect "construct") reflect [ ctor; JsInterop.newArray 0 ]

/// "Upgrade an element" (HTML §4.13.5). Exceptions are reported. The constructor is constructed
/// with the element on the definition's construction stack: the HTML element constructor its
/// `super()` reaches returns the element, and `super()` makes that `this`.
let upgrade (element: DomNode) (definition: Definition) =
    let state = nodeState element
    let current = stateOf element
    if current = CeState.undefinedState || current = CeState.uncustomized then
        state.CeDefinition <- Some definition
        setCeState element CeState.failed
        for name, value, ns in Attributes.entries element do
            let local = (Attributes.identity element name).Local
            enqueueCallback element AttributeChanged
                [ JsInterop.ofString local; JsInterop.nullValue (); JsInterop.ofString value; Binding.ofStringOption ns ]
        if isConnected element then enqueueCallback element Connected []
        let self = Binding.ofNode element
        definition.ConstructionStack <- self :: definition.ConstructionStack
        let result = constructReporting definition.Constructor
        definition.ConstructionStack <- (match definition.ConstructionStack with _ :: rest -> rest | [] -> [])
        let constructed =
            if failed result then false
            elif JsInterop.strictEquals result self then true
            else
                reportTypeError "Failed to upgrade a custom element: the constructor did not return the element (custom element constructors must call super() first and must not return a different object)."
                false
        if constructed then setCeState element CeState.custom
        else
            state.CeDefinition <- None
            state.CeReactions <- []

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
            | CallbackReaction (callback, args) -> callReporting callback (Binding.ofNode element) args |> ignore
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
                enqueueCallback n Adopted [ Binding.ofNode oldDocument; Binding.ofNode document ])

// ---- creating elements -----------------------------------------------------------------------

/// The element creation primitive: an element of the namespace in the document.
let newElement (ctx: VmDom.Context) (document: DomNode) (qualifiedName: string) (ns: string option) : DomNode =
    let kind =
        match ns with
        | Some n when n = svgNamespace -> Dom.SVG
        | Some n when n = mathmlNamespace -> Dom.MathML
        | _ -> Dom.HTML
    VmDom.withOwner ctx document (fun () -> createElementWithNamespace ctx.Factory qualifiedName kind ns [])

/// The custom element constructor run by a synchronous "create an element" returned `result`:
/// an HTML element of the definition's local name in `document`, without attributes, children or
/// parent (HTML "create an element", step 6.1.3), or None after reporting why not.
let private checkConstructed (document: DomNode) (localName: string) (result: JsValue) : DomNode option =
    if failed result then None
    else
        let w = world ()
        let fail (message: string) =
            let error =
                Binding.construct w.Realm (JsInterop.get w.Realm.Global "DOMException")
                    [ JsInterop.ofString ("Failed to create a custom element: " + message); JsInterop.ofString "NotSupportedError" ]
            callReporting (JsInterop.get w.Realm.Global "reportError") w.Realm.Global [ error ] |> ignore
            None
        match JsInterop.tryShared<DomNode> result with
        | Some element when isHtmlElement element ->
            if not (Attributes.names element).IsEmpty then fail "the result must not have attributes"
            elif element.firstChild.IsSome then fail "the result must not have children"
            elif (treeParent element).IsSome then fail "the result must not have a parent"
            elif not (obj.ReferenceEquals(documentOf element, document)) then fail "the result must be in the same document"
            elif localNameOf element <> localName then fail "the result must have the same localName"
            else Some element
        | _ -> fail "the result must implement HTMLElement"

/// "Create an element" (DOM §4.9). `synchronous`: run a definition's constructor now
/// (document.createElement in the window's document); otherwise an element with a definition is
/// upgraded by a reaction.
let createElement (ctx: VmDom.Context) (document: DomNode) (qualifiedName: string) (ns: string option)
                  (isValue: string option) (synchronous: bool) : DomNode =
    let localName =
        let colon = qualifiedName.IndexOf ':'
        if colon >= 0 && ns.IsSome then qualifiedName.Substring(colon + 1) else qualifiedName
    let definition = if active () then lookup document ns localName isValue else None
    match definition with
    | Some d when d.Name <> d.LocalName ->
        // A customized built-in element: the element, then its upgrade.
        let element = newElement ctx document qualifiedName ns
        let state = nodeState element
        state.IsValue <- isValue
        setCeState element CeState.undefinedState
        if synchronous then upgrade element d else enqueueUpgrade element d
        element
    | Some d when synchronous && obj.ReferenceEquals(document, ctx.Document) ->
        // An autonomous custom element: Construct(C); the HTML element constructor makes the
        // element. A failure gives an HTMLUnknownElement in the failed state.
        match checkConstructed document localName (constructReporting d.Constructor) with
        | Some element -> element
        | None ->
            let element = newElement ctx document qualifiedName ns
            setCeState element CeState.failed
            element
    | Some d ->
        let element = newElement ctx document qualifiedName ns
        setCeState element CeState.undefinedState
        enqueueUpgrade element d
        element
    | None ->
        let element = newElement ctx document qualifiedName ns
        if isValue.IsSome then (nodeState element).IsValue <- isValue
        element

/// The HTML element constructors (HTML §3.2.3): HTMLElement and the element interfaces, as the
/// `super()` of a custom element constructor reaches them. `thisArg` is the object `new` made
/// for the custom element class (its prototype is NewTarget.prototype, which finds the
/// definition). Outside an upgrade the constructor makes the element; during an upgrade it
/// returns the element being upgraded. Either way `super()` makes the element `this`.
/// `htmlElement`: the constructor is HTMLElement's (an autonomous custom element's); the
/// other interfaces construct customized built-in elements.
let htmlElementConstructor (htmlElement: bool) (thisArg: JsValue) : JsValue =
    let w = world ()
    let objectCtor = w.Realm.ObjectCtor
    let prototype =
        if JsInterop.valueKind thisArg >= 6 then Binding.callWith (JsInterop.get objectCtor "getPrototypeOf") objectCtor [ thisArg ]
        else JsInterop.undefined ()
    match w.Definitions |> List.tryFind (fun d -> JsInterop.strictEquals d.Prototype prototype) with
    | None -> Binding.typeError<JsValue> "Illegal constructor"
    | Some definition ->
        let autonomous = definition.Name = definition.LocalName
        if autonomous <> htmlElement then Binding.typeError<JsValue> "Illegal constructor"
        else
            match definition.ConstructionStack with
            | [] ->
                let element = newElement w.Ctx w.Ctx.Document definition.LocalName (Some htmlNamespace)
                let state = nodeState element
                state.CeDefinition <- Some definition
                setCeState element CeState.custom
                if not autonomous then state.IsValue <- Some definition.Name
                let self = Binding.ofNode element
                Binding.setPrototype w.Realm self prototype
                self
            | top :: rest ->
                if JsInterop.isNullOrUndefined top then
                    Binding.throwDomException<JsValue> "InvalidStateError" "Failed to construct 'HTMLElement': this instance is already constructed"
                else
                    definition.ConstructionStack <- JsInterop.nullValue () :: rest
                    Binding.setPrototype w.Realm top prototype
                    top

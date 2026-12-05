/// Events (DOM §2): event objects, event targets and their listener lists, the dispatch
/// algorithm with its event path through shadow trees and the window; AbortSignal's state
/// (DOM §3.2); event handlers (HTML §8.1.8), compiled lazily from content attributes; reporting
/// an exception (HTML §8.1.4.6) as an ErrorEvent at the window. The interfaces (Event and its
/// subclasses, EventTarget, AbortController, AbortSignal, the event handler attributes) are
/// generated; their modules call this one.
module Browser.DomBindings.Events

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let private isObject (value: JsValue) =
    let kind = JsInterop.valueKind value
    kind = 6 || kind = 7 || kind = 8

let private isNull (value: JsValue) = JsInterop.strictEquals value (JsInterop.nullValue ())

// ---- targets ------------------------------------------------------------------------------------

let isWindow (value: JsValue) =
    JsInterop.isNullOrUndefined value || JsInterop.strictEquals value (world ()).Realm.Global

/// The JS object of a target.
let jsOf (target: Target) : JsValue =
    match target with
    | NodeTarget node -> JsInterop.ofShared node
    | ObjectTarget state -> if isNull state.Owner then JsInterop.ofShared state else state.Owner

let private isWindowTarget (target: Target) =
    match target with
    | ObjectTarget state -> obj.ReferenceEquals(state, (world ()).Window)
    | NodeTarget _ -> false

/// The state an object of the QuoteLang surface keeps under the world's target key.
let private sideState (value: JsValue) : TargetState =
    let w = world ()
    let reflect = JsInterop.get w.Realm.Global "Reflect"
    let found = Binding.callWith (JsInterop.get reflect "get") reflect [ value; w.TargetKey ]
    match JsInterop.tryShared<TargetState> found with
    | Some state -> state
    | None ->
        let state = newTargetState value false
        Binding.defineValueKey w.Realm value w.TargetKey (JsInterop.ofShared state) false false true
        state

/// The event target a JS value is: a node, an EventTarget or AbortSignal, the window (also for
/// undefined and null, the `this` of a call of a global function), or an object whose prototype
/// chain reaches EventTarget.prototype.
let targetOf (value: JsValue) : Target option =
    match JsInterop.tryShared<DomNode> value with
    | Some node -> Some (NodeTarget node)
    | None ->
        match JsInterop.tryShared<TargetState> value with
        | Some state -> Some (ObjectTarget state)
        | None ->
            let w = world ()
            if isWindow value then Some (ObjectTarget w.Window)
            elif isObject value
                 && JsInterop.toBoolean
                        (Binding.callWith (JsInterop.get w.EventTargetPrototype "isPrototypeOf") w.EventTargetPrototype [ value ]) then
                Some (ObjectTarget (sideState value))
            else None

let private listenersOf (target: Target) : Listeners =
    match target with
    | NodeTarget node ->
        let state = nodeState node
        match state.Events with
        | Some events -> events
        | None ->
            let events = { List = []; Handlers = [] }
            state.Events <- Some events
            events
    | ObjectTarget state -> state.Events

let private tryListenersOf (target: Target) : Listeners option =
    match target with
    | NodeTarget node ->
        match tryNodeState node with
        | Some state -> state.Events
        | None -> None
    | ObjectTarget state -> Some state.Events

let private removeListener (target: Target) (listener: Listener) =
    listener.Removed <- true
    let events = listenersOf target
    events.List <- events.List |> List.filter (fun l -> not (obj.ReferenceEquals(l, listener)))

// ---- events ---------------------------------------------------------------------------------------

let private now () =
    let w = world ()
    if isObject w.Performance then
        let fn = JsInterop.get w.Performance "now"
        if JsInterop.isCallable fn then JsInterop.toNumber (Binding.callWith fn w.Performance []) else 0.0
    else 0.0

/// A new event of `interfaces` (most derived first), initialized from its converted init
/// dictionary.
let create (interfaces: string list) (eventType: string) (fields: JsValue) : EventState =
    let flag name = JsInterop.toBoolean (JsInterop.get fields name)
    let related = JsInterop.get fields "relatedTarget"
    { Interfaces = interfaces; Type = eventType
      Target = JsInterop.nullValue (); CurrentTarget = JsInterop.nullValue ()
      RelatedTarget = (if Binding.isUndefined related then JsInterop.nullValue () else related)
      Phase = 0; Bubbles = flag "bubbles"; Cancelable = flag "cancelable"; Composed = flag "composed"
      StopPropagation = false; StopImmediate = false; Canceled = false; InPassiveListener = false
      Dispatching = false; Trusted = false; TimeStamp = now (); Path = ResizeArray<PathEntry>(); Fields = fields }

/// The event a JS value is, when it implements the interface.
let eventOf (iface: string) (value: JsValue) : EventState option =
    match JsInterop.tryShared<EventState> value with
    | Some event when List.contains iface event.Interfaces -> Some event
    | _ -> None

/// An attribute of an event subclass: the init dictionary member of the name.
let field (iface: string) (this: JsValue) (name: string) : JsValue =
    match eventOf iface this with
    | Some event -> JsInterop.get event.Fields name
    | None -> Binding.typeError<JsValue> "Illegal invocation"

/// getModifierState (UI Events §3.5.1, §3.6.1): the modifier's flag of the init dictionary.
let modifierState (event: EventState) (key: string) : bool =
    let flag name = JsInterop.toBoolean (JsInterop.get event.Fields name)
    match key with
    | "Shift" -> flag "shiftKey"
    | "Control" -> flag "ctrlKey"
    | "Alt" -> flag "altKey"
    | "Meta" -> flag "metaKey"
    | "AltGraph" | "CapsLock" | "Fn" | "FnLock" | "Hyper" | "NumLock" | "ScrollLock" | "Super" | "Symbol" | "SymbolLock" ->
        flag ("modifier" + key)
    | _ -> false

/// "Set the canceled flag" (preventDefault, returnValue = false, a handler returning false).
let cancel (event: EventState) =
    if event.Cancelable && not event.InPassiveListener then event.Canceled <- true

/// initEvent (DOM §2.2): ignored while the event is dispatched.
let initialize (event: EventState) (eventType: string) (bubbles: bool) (cancelable: bool) =
    if not event.Dispatching then
        event.StopPropagation <- false
        event.StopImmediate <- false
        event.Canceled <- false
        event.Trusted <- false
        event.Target <- JsInterop.nullValue ()
        event.Type <- eventType
        event.Bubbles <- bubbles
        event.Cancelable <- cancelable

/// composedPath() (DOM §2.2): the path as seen from the current target, without the content of
/// closed shadow trees it is not in.
let composedPath (event: EventState) : JsValue =
    let path = event.Path
    let result = ResizeArray<JsValue>()
    if path.Count > 0 then
        let currentTarget = event.CurrentTarget
        let mutable currentTargetIndex = 0
        let mutable currentTargetHiddenLevel = 0
        let mutable index = path.Count - 1
        let mutable searching = true
        while searching && index >= 0 do
            if path.[index].RootOfClosedTree then currentTargetHiddenLevel <- currentTargetHiddenLevel + 1
            if JsInterop.strictEquals path.[index].InvocationTarget currentTarget then
                currentTargetIndex <- index
                searching <- false
            else index <- index - 1
        let mutable before: JsValue list = []
        let mutable level = currentTargetHiddenLevel
        let mutable maxLevel = currentTargetHiddenLevel
        index <- currentTargetIndex - 1
        while index >= 0 do
            if path.[index].RootOfClosedTree then level <- level + 1
            if level <= maxLevel then before <- path.[index].InvocationTarget :: before
            index <- index - 1
        // `before` holds the entries from the target up to the current target, innermost first.
        let mutable after: JsValue list = []
        level <- currentTargetHiddenLevel
        maxLevel <- currentTargetHiddenLevel
        index <- currentTargetIndex + 1
        while index < path.Count do
            if level <= maxLevel then after <- path.[index].InvocationTarget :: after
            if path.[index].RootOfClosedTree then
                level <- level - 1
                if level < maxLevel then maxLevel <- level
            index <- index + 1
        for v in before do result.Add v
        result.Add currentTarget
        for v in List.rev after do result.Add v
    let array = JsInterop.newArray result.Count
    for i in 0 .. result.Count - 1 do JsInterop.setIndex array i result.[i]
    array

// ---- the event path ---------------------------------------------------------------------------------

/// The node's root (a shadow root is the root of its tree).
let private rootOf (node: DomNode) =
    let mutable current = node
    while (treeParent current).IsSome do current <- (treeParent current).Value
    current

/// Whether `a` is a shadow-including inclusive ancestor of `b` (a shadow root's `parent` is its
/// host).
let private shadowIncludingAncestor (a: DomNode) (b: DomNode) =
    let mutable current = Some b
    let mutable found = false
    while not found && current.IsSome do
        if obj.ReferenceEquals(current.Value, a) then found <- true
        current <- current.Value.parent
    found

let private isClosedShadowRoot (node: DomNode) =
    isShadowRoot node && getAttribute node "mode" = Some "closed"

/// Retargeting (DOM §4.8): `a` against `b`.
let rec private retarget (a: JsValue) (b: Target) : JsValue =
    match JsInterop.tryShared<DomNode> a with
    | None -> a
    | Some node ->
        let root = rootOf node
        if not (isShadowRoot root) then a
        else
            match b with
            | NodeTarget target when shadowIncludingAncestor root target -> a
            | _ -> retarget (JsInterop.ofShared root.parent.Value) b

/// "Get the parent" (DOM §2.9, §4.2.2, §4.5, §4.8; HTML Window).
let private parentOf (target: Target) (event: EventState) : Target option =
    match target with
    | NodeTarget node ->
        if isShadowRoot node then
            let first = event.Path.[0].Item
            let fromInside =
                match first with
                | NodeTarget n -> obj.ReferenceEquals(rootOf n, node)
                | ObjectTarget _ -> false
            if not event.Composed && fromInside then None
            else Some (NodeTarget node.parent.Value)
        elif nodeKind node = 9 then
            if event.Type = "load" || not (obj.ReferenceEquals(node, (world ()).Ctx.Document)) then None
            else Some (ObjectTarget (world ()).Window)
        else
            match node.parent with
            | Some parent -> Some (NodeTarget parent)
            | None -> None
    | ObjectTarget _ -> None

let private appendToPath (event: EventState) (item: Target) (shadowAdjustedTarget: JsValue) (relatedTarget: JsValue) =
    let inShadowTree, closedRoot =
        match item with
        | NodeTarget node -> isShadowRoot (rootOf node), isClosedShadowRoot node
        | ObjectTarget _ -> false, false
    event.Path.Add
        { Item = item; InvocationTarget = jsOf item; InShadowTree = inShadowTree
          ShadowAdjustedTarget = shadowAdjustedTarget; RelatedTarget = relatedTarget; RootOfClosedTree = closedRoot }

// ---- invoking listeners ---------------------------------------------------------------------------

let private formAssociated =
    [ "button"; "fieldset"; "input"; "object"; "output"; "select"; "textarea"; "img" ]

/// The form owner of a form-associated element: its nearest form ancestor.
let private formOwner (element: DomNode) : JsValue =
    if isHtmlElement element && List.contains (localNameOf element) formAssociated then
        let mutable current = element.parent
        let mutable form = None
        while form.IsNone && current.IsSome do
            let c = current.Value
            if isHtmlElement c && localNameOf c = "form" then form <- Some c
            current <- c.parent
        match form with
        | Some f -> JsInterop.ofShared f
        | None -> JsInterop.nullValue ()
    else JsInterop.nullValue ()

/// Compiles the body of an event handler content attribute (HTML §8.1.8.1, "getting the current
/// value of the event handler"): a function named for the handler, with the element, its form
/// owner and its document on the scope chain. An error is reported and the handler is null.
let private compile (target: Target) (name: string) (body: string) : JsValue =
    let w = world ()
    let parameters =
        if name = "error" && isWindowTarget target then "event, source, lineno, colno, error" else "event"
    let text = "return function on" + name + "(" + parameters + ") {\n" + body + "\n};"
    let fn =
        match target with
        | NodeTarget element when nodeKind element = 1 ->
            // Each `with` has a block body (the parser takes no other); the form owner's scope
            // only when there is one (`with (null)` throws). The scope chain is element, form,
            // document (innermost first). The JS front-end's `with` desugaring
            // (Ast.desugarWithBody) tests nested objects OUTERMOST first, so the element is the
            // outermost `with` here; the dom events test "content attribute scope" pins it.
            let form = formOwner element
            let hasForm = not (isNull form)
            let scoped =
                if hasForm then "with (element) { with (form) { with (document) { " + text + " } } }"
                else "with (element) { with (document) { " + text + " } }"
            let maker =
                callReporting w.FunctionConstructor (JsInterop.undefined ())
                    [ JsInterop.ofString "document"; JsInterop.ofString "form"; JsInterop.ofString "element"
                      JsInterop.ofString scoped ]
            if failed maker then maker
            else
                callReporting maker (JsInterop.undefined ())
                    [ JsInterop.ofShared (documentOf element); form; JsInterop.ofShared element ]
        | _ ->
            let maker = callReporting w.FunctionConstructor (JsInterop.undefined ()) [ JsInterop.ofString text ]
            if failed maker then maker else callReporting maker (JsInterop.undefined ()) []
    if failed fn then JsInterop.nullValue () else fn

let private handlerEntry (events: Listeners) (name: string) =
    events.Handlers |> List.tryFind (fun h -> h.Name = name)

/// The handler's current value, compiling a content attribute's body on first use.
let private currentValue (target: Target) (entry: HandlerEntry) : JsValue =
    match entry.Source with
    | Some body ->
        entry.Source <- None
        entry.Value <- compile target entry.Name body
        entry.Value
    | None -> entry.Value

/// The event handler processing algorithm (HTML §8.1.8.1).
let private runHandler (event: EventState) (target: Target) (name: string) =
    match tryListenersOf target with
    | Some events ->
        match handlerEntry events name with
        | Some entry ->
            let callback = currentValue target entry
            if JsInterop.isCallable callback then
                let special = name = "error" && event.Type = "error" && List.contains "ErrorEvent" event.Interfaces
                let arguments =
                    if special then
                        [ "message"; "filename"; "lineno"; "colno"; "error" ] |> List.map (fun f -> JsInterop.get event.Fields f)
                    else [ JsInterop.ofShared event ]
                let result = callReporting callback event.CurrentTarget arguments
                if not (failed result) then
                    if special then
                        if JsInterop.strictEquals result (JsInterop.ofBoolean true) then cancel event
                    elif JsInterop.strictEquals result (JsInterop.ofBoolean false) then cancel event
        | None -> ()
    | None -> ()

let private callListener (event: EventState) (target: Target) (listener: Listener) =
    if listener.Handler then runHandler event target listener.Type
    else
        let callback = listener.Callback
        let eventValue = JsInterop.ofShared event
        if JsInterop.isCallable callback then
            callReporting callback event.CurrentTarget [ eventValue ] |> ignore
        else
            let handleEvent = JsInterop.get callback "handleEvent"
            if JsInterop.isCallable handleEvent then callReporting handleEvent callback [ eventValue ] |> ignore
            else
                let w = world ()
                let error =
                    Binding.construct w.Realm (JsInterop.get w.Realm.Global "TypeError")
                        [ JsInterop.ofString "The listener's handleEvent is not a function." ]
                callReporting (JsInterop.get w.Realm.Global "reportError") w.Realm.Global [ error ] |> ignore

/// "Inner invoke" over a snapshot of the target's listeners: one removed meanwhile is skipped,
/// one added meanwhile is not called.
let private innerInvoke (event: EventState) (target: Target) (listeners: Listener list) (capturing: bool) =
    let mutable rest = listeners
    while not rest.IsEmpty do
        let listener = rest.Head
        rest <- rest.Tail
        if not listener.Removed && listener.Type = event.Type && listener.Capture = capturing then
            if listener.Once then removeListener target listener
            if listener.Passive then event.InPassiveListener <- true
            callListener event target listener
            event.InPassiveListener <- false
            if event.StopImmediate then rest <- []

let private invoke (event: EventState) (index: int) (capturing: bool) =
    let path = event.Path
    let entry = path.[index]
    let mutable j = index
    while isNull path.[j].ShadowAdjustedTarget do j <- j - 1
    event.Target <- path.[j].ShadowAdjustedTarget
    event.RelatedTarget <- entry.RelatedTarget
    if not event.StopPropagation then
        event.CurrentTarget <- entry.InvocationTarget
        match tryListenersOf entry.Item with
        | Some events when not events.List.IsEmpty -> innerInvoke event entry.Item events.List capturing
        | _ -> ()

let private isNodeInShadowTree (value: JsValue) =
    match JsInterop.tryShared<DomNode> value with
    | Some node -> isShadowRoot (rootOf node)
    | None -> false

/// Dispatch (DOM §2.9). `targetOverride` is the target the event reports at the target (the
/// document for the window's load event: "legacy target override").
let dispatchWith (event: EventState) (target: Target) (targetOverride: JsValue option) : bool =
    event.Dispatching <- true
    let targetValue = jsOf target
    let relatedTarget = retarget event.RelatedTarget target
    let mutable clearTargets = false
    event.Path.Clear()
    if not (JsInterop.strictEquals targetValue relatedTarget) || JsInterop.strictEquals targetValue event.RelatedTarget then
        appendToPath event target (match targetOverride with Some o -> o | None -> targetValue) relatedTarget
        let mutable current = target
        let mutable parent = parentOf target event
        while parent.IsSome do
            let p = parent.Value
            let related = retarget event.RelatedTarget p
            let rootIsAncestor =
                match current, p with
                | NodeTarget t, NodeTarget pn -> shadowIncludingAncestor (rootOf t) pn
                | _ -> false
            if isWindowTarget p || rootIsAncestor then
                appendToPath event p (JsInterop.nullValue ()) related
            elif JsInterop.strictEquals (jsOf p) related then
                parent <- None
            else
                current <- p
                appendToPath event p (jsOf p) related
            if parent.IsSome then parent <- parentOf p event
        let path = event.Path
        let mutable last = path.Count - 1
        while isNull path.[last].ShadowAdjustedTarget do last <- last - 1
        clearTargets <- isNodeInShadowTree path.[last].ShadowAdjustedTarget || isNodeInShadowTree path.[last].RelatedTarget
        let mutable i = path.Count - 1
        while i >= 0 do
            event.Phase <- (if isNull path.[i].ShadowAdjustedTarget then 1 else 2)
            invoke event i true
            i <- i - 1
        for i in 0 .. path.Count - 1 do
            if not (isNull path.[i].ShadowAdjustedTarget) then
                event.Phase <- 2
                invoke event i false
            elif event.Bubbles then
                event.Phase <- 3
                invoke event i false
    event.Phase <- 0
    event.CurrentTarget <- JsInterop.nullValue ()
    event.Path.Clear()
    event.Dispatching <- false
    event.StopPropagation <- false
    event.StopImmediate <- false
    if clearTargets then
        event.Target <- JsInterop.nullValue ()
        event.RelatedTarget <- JsInterop.nullValue ()
    not event.Canceled

let dispatch (event: EventState) (target: Target) = dispatchWith event target None

// ---- EventTarget ----------------------------------------------------------------------------------

/// The callback of addEventListener / removeEventListener (an `EventListener?`): null, or an object.
let private listenerCallback (iface: string) (operation: string) (value: JsValue) =
    if JsInterop.isNullOrUndefined value then None
    elif isObject value then Some value
    else
        Binding.typeError<JsValue option>
            ("Failed to execute '" + operation + "' on '" + iface + "': parameter 2 is not of type 'Object'.")

let private signalOf (value: JsValue) : TargetState option =
    if Binding.isUndefined value then None
    else
        match JsInterop.tryShared<TargetState> value with
        | Some state when state.IsSignal -> Some state
        | _ ->
            Binding.typeError<TargetState option>
                "Failed to execute 'addEventListener' on 'EventTarget': Failed to read the 'signal' property from 'AddEventListenerOptions': Failed to convert value to 'AbortSignal'."

let private isPassiveByDefault (target: Target) (eventType: string) =
    (eventType = "touchstart" || eventType = "touchmove" || eventType = "wheel" || eventType = "mousewheel")
    && (match target with
        | ObjectTarget _ -> isWindowTarget target
        | NodeTarget node ->
            let document = (world ()).Ctx.Document
            obj.ReferenceEquals(node, document)
            || (match node.parent with
                | Some p when obj.ReferenceEquals(p, document) -> true
                | Some p -> isHtmlElement node && localNameOf node = "body" && p.parent.IsSome && obj.ReferenceEquals(p.parent.Value, document)
                | None -> false))

/// addEventListener (DOM §2.7.3, "add an event listener").
let addListener (target: Target) (eventType: string) (callback: JsValue) (options: JsValue) =
    let callback = listenerCallback "EventTarget" "addEventListener" callback
    let mutable capture = false
    let mutable once = false
    let mutable passive: bool option = None
    let mutable signal: TargetState option = None
    if JsInterop.isNullOrUndefined options || isObject options then
        if isObject options then
            capture <- JsInterop.toBoolean (JsInterop.get options "capture")
            once <- JsInterop.toBoolean (JsInterop.get options "once")
            let p = JsInterop.get options "passive"
            if not (Binding.isUndefined p) then passive <- Some (JsInterop.toBoolean p)
            signal <- signalOf (JsInterop.get options "signal")
    else capture <- JsInterop.toBoolean options
    match callback with
    | Some cb when not (match signal with Some s -> s.Aborted | None -> false) ->
        let events = listenersOf target
        let exists =
            events.List |> List.exists (fun l ->
                not l.Handler && l.Type = eventType && l.Capture = capture && JsInterop.strictEquals l.Callback cb)
        if not exists then
            let listener =
                { Type = eventType; Callback = cb; Capture = capture
                  Passive = (match passive with Some p -> p | None -> isPassiveByDefault target eventType)
                  Once = once; Handler = false; Removed = false }
            events.List <- events.List @ [ listener ]
            match signal with
            | Some s -> s.AbortAlgorithms <- s.AbortAlgorithms @ [ (fun () -> removeListener target listener) ]
            | None -> ()
    | _ -> ()

/// removeEventListener (DOM §2.7.3).
let removeListenerCall (target: Target) (eventType: string) (callback: JsValue) (options: JsValue) =
    let callback = listenerCallback "EventTarget" "removeEventListener" callback
    let capture =
        if isObject options then JsInterop.toBoolean (JsInterop.get options "capture")
        elif JsInterop.isNullOrUndefined options then false
        else JsInterop.toBoolean options
    match callback, tryListenersOf target with
    | Some cb, Some events ->
        match events.List |> List.tryFind (fun l ->
                not l.Handler && l.Type = eventType && l.Capture = capture && JsInterop.strictEquals l.Callback cb) with
        | Some listener -> removeListener target listener
        | None -> ()
    | _ -> ()

/// dispatchEvent (DOM §2.7.3).
let dispatchEventCall (target: Target) (value: JsValue) : bool =
    match JsInterop.tryShared<EventState> value with
    | None ->
        Binding.typeError<bool> "Failed to execute 'dispatchEvent' on 'EventTarget': parameter 1 is not of type 'Event'."
    | Some event ->
        if event.Dispatching then
            Binding.throwDomException<bool> "InvalidStateError"
                "Failed to execute 'dispatchEvent' on 'EventTarget': The event is already being dispatched."
        else
            event.Trusted <- false
            dispatch event target

// ---- AbortSignal (DOM §3.2) -------------------------------------------------------------------------

/// A new AbortSignal.
let newSignal () : TargetState =
    let state = newTargetState (JsInterop.nullValue ()) true
    Binding.setPrototype (world ()).Realm (JsInterop.ofShared state) (prototypeNamed "AbortSignal")
    state

let private domException (name: string) (message: string) =
    let w = world ()
    Binding.construct w.Realm (JsInterop.get w.Realm.Global "DOMException") [ JsInterop.ofString message; JsInterop.ofString name ]

let private newTrustedEvent (eventType: string) =
    let fields = JsInterop.newObject ()
    let event = create [ "Event" ] eventType fields
    Binding.setPrototype (world ()).Realm (JsInterop.ofShared event) (prototypeNamed "Event")
    event.Trusted <- true
    event

/// "Run the abort steps".
let private runAbortSteps (signal: TargetState) =
    let algorithms = signal.AbortAlgorithms
    signal.AbortAlgorithms <- []
    for algorithm in algorithms do algorithm ()
    dispatch (newTrustedEvent "abort") (ObjectTarget signal) |> ignore

/// "Signal abort".
let signalAbort (signal: TargetState) (reason: JsValue) =
    if not signal.Aborted then
        let reason =
            if Binding.isUndefined reason then domException "AbortError" "signal is aborted without reason" else reason
        signal.Aborted <- true
        signal.Reason <- reason
        let dependents = signal.DependentSignals |> List.filter (fun d -> not d.Aborted)
        for d in dependents do
            d.Aborted <- true
            d.Reason <- reason
        runAbortSteps signal
        for d in dependents do runAbortSteps d

/// AbortSignal.abort(reason).
let abortedSignal (reason: JsValue) : TargetState =
    let signal = newSignal ()
    signal.Aborted <- true
    signal.Reason <- (if Binding.isUndefined reason then domException "AbortError" "signal is aborted without reason" else reason)
    signal

/// AbortSignal.timeout(ms).
let timeoutSignal (milliseconds: int64) : TargetState =
    let w = world ()
    let signal = newSignal ()
    let fire =
        JsInterop.export0 "abortSignalTimeout" 0 (fun _ _ ->
            signalAbort signal (domException "TimeoutError" "signal timed out")
            JsInterop.undefined ())
    Binding.callWith (JsInterop.get w.Realm.Global "setTimeout") w.Realm.Global [ fire; JsInterop.ofNumber (float milliseconds) ] |> ignore
    signal

/// AbortSignal.any(signals): "create a dependent abort signal".
let anySignal (signals: JsValue) : TargetState =
    let sources = ResizeArray<TargetState>()
    let count = if JsInterop.valueKind signals = 6 then JsInterop.arrayLength signals else 0
    if JsInterop.valueKind signals <> 6 then
        Binding.typeError<unit> "Failed to execute 'any' on 'AbortSignal': The provided value cannot be converted to a sequence."
    for i in 0 .. count - 1 do
        match JsInterop.tryShared<TargetState> (JsInterop.getIndex signals i) with
        | Some s when s.IsSignal -> sources.Add s
        | _ -> Binding.typeError<unit> "Failed to execute 'any' on 'AbortSignal': Failed to convert value to 'AbortSignal'."
    let result = newSignal ()
    let mutable abortedSource: TargetState option = None
    for s in sources do
        if abortedSource.IsNone && s.Aborted then abortedSource <- Some s
    match abortedSource with
    | Some aborted ->
        result.Aborted <- true
        result.Reason <- aborted.Reason
    | None ->
        result.Dependent <- true
        let link (s: TargetState) =
            if not (List.exists (fun x -> obj.ReferenceEquals(x, s)) result.SourceSignals) then
                result.SourceSignals <- result.SourceSignals @ [ s ]
                s.DependentSignals <- s.DependentSignals @ [ result ]
        for s in sources do
            if not s.Dependent then link s
            else for source in s.SourceSignals do link source
    result

// ---- event handlers (HTML §8.1.8) -----------------------------------------------------------------

/// The window's event handlers the body and frameset elements expose (HTML §8.1.8.2): the
/// Window-reflecting body element event handler set and WindowEventHandlers.
let private windowReflecting = [ "blur"; "error"; "focus"; "load"; "resize"; "scroll" ]

let private isBodyOrFrameset (node: DomNode) =
    isHtmlElement node && (let name = localNameOf node in name = "body" || name = "frameset")

let private actsOnWindow (node: DomNode) (name: string) =
    isBodyOrFrameset node && (List.contains name windowReflecting || List.contains name HandlerNames.window)

/// The target whose event handler `name` an object's event handler attribute is.
let private handlerTarget (this: JsValue) (name: string) : Target =
    match targetOf this with
    | Some (NodeTarget node) when actsOnWindow node name -> ObjectTarget (world ()).Window
    | Some target -> target
    | None -> Binding.typeError<Target> "Illegal invocation"

let private entryFor (target: Target) (name: string) : HandlerEntry =
    let events = listenersOf target
    match handlerEntry events name with
    | Some entry -> entry
    | None ->
        let entry = { Name = name; Value = JsInterop.nullValue (); Source = None; Listener = None }
        events.Handlers <- entry :: events.Handlers
        entry

/// "Activate an event handler": its listener is added once, at the position of the first set.
let private activate (target: Target) (entry: HandlerEntry) =
    if entry.Listener.IsNone then
        let listener =
            { Type = entry.Name; Callback = JsInterop.nullValue (); Capture = false; Passive = false; Once = false
              Handler = true; Removed = false }
        let events = listenersOf target
        events.List <- events.List @ [ listener ]
        entry.Listener <- Some listener

/// "Deactivate an event handler".
let private deactivate (target: Target) (entry: HandlerEntry) =
    entry.Value <- JsInterop.nullValue ()
    entry.Source <- None
    match entry.Listener with
    | Some listener ->
        removeListener target listener
        entry.Listener <- None
    | None -> ()

/// The getter of an event handler IDL attribute.
let getHandler (this: JsValue) (name: string) : JsValue =
    let target = handlerTarget this name
    match tryListenersOf target with
    | Some events ->
        match handlerEntry events name with
        | Some entry -> currentValue target entry
        | None -> JsInterop.nullValue ()
    | None -> JsInterop.nullValue ()

/// The setter of an event handler IDL attribute: an object becomes the handler, anything else
/// null ([LegacyTreatNonObjectAsNull]).
let setHandler (this: JsValue) (name: string) (value: JsValue) =
    let target = handlerTarget this name
    let entry = entryFor target name
    if isObject value then
        entry.Value <- value
        entry.Source <- None
        activate target entry
    else deactivate target entry

/// An element's content attribute changed (or was there when the element was created): an
/// event handler attribute sets the handler to its uncompiled body, or removes it.
let attributeChanged (element: DomNode) (attribute: string) (value: string option) =
    if attribute.Length > 2 && attribute.StartsWith "on" && nodeKind element = 1 then
        let name = attribute.Substring 2
        if List.contains name HandlerNames.element || actsOnWindow element name then
            let target = if actsOnWindow element name then ObjectTarget (world ()).Window else NodeTarget element
            let entry = entryFor target name
            match value with
            | Some body ->
                entry.Value <- JsInterop.nullValue ()
                entry.Source <- Some body
                activate target entry
            | None -> deactivate target entry

/// The event handler content attributes of a new element.
let elementCreated (element: DomNode) =
    match element.kind with
    | ElementNode (_, attrs, _, _) ->
        Map.toList attrs |> List.iter (fun (name, value) ->
            if name.StartsWith "on" then attributeChanged element name (Some value))
    | _ -> ()

// ---- events the host fires, and reporting exceptions -------------------------------------------------

/// The interface of an event the host fires.
let private interfaceFor (eventType: string) =
    match eventType with
    | "click" | "dblclick" | "auxclick" | "contextmenu" | "mousedown" | "mouseup" | "mousemove"
    | "mouseover" | "mouseout" | "mouseenter" | "mouseleave" -> "MouseEvent"
    | "pointerdown" | "pointerup" | "pointermove" | "pointerover" | "pointerout" | "pointerenter"
    | "pointerleave" | "pointercancel" -> "PointerEvent"
    | "keydown" | "keyup" | "keypress" -> "KeyboardEvent"
    | "focus" | "blur" | "focusin" | "focusout" -> "FocusEvent"
    | "input" | "beforeinput" -> "InputEvent"
    | "wheel" -> "WheelEvent"
    | "popstate" -> "PopStateEvent"
    | "hashchange" -> "HashChangeEvent"
    | "pageshow" | "pagehide" -> "PageTransitionEvent"
    | _ -> "Event"

/// A new event of an interface, through its constructor (with `init` as its init dictionary).
let construct (iface: string) (eventType: string) (init: JsValue) : EventState =
    let w = world ()
    let ctor =
        match List.tryFind (fun (n, _) -> n = iface) w.EventConstructors with
        | Some (_, c) -> c
        | None -> JsInterop.get w.Realm.Global "Event"
    let value = Binding.construct w.Realm ctor [ JsInterop.ofString eventType; init ]
    (JsInterop.tryShared<EventState> value).Value

/// Fires a trusted event the host made at a target; whether it was not canceled.
let fire (target: JsValue) (eventType: string) (init: JsValue) (targetOverride: JsValue option) : bool =
    match targetOf target with
    | Some t ->
        let event = construct (interfaceFor eventType) eventType init
        event.Trusted <- true
        dispatchWith event t targetOverride
    | None -> true

/// The legacy keyCode of a key (UI Events, "legacy key models"), 0 when unknown.
let private keyCode (key: string) =
    match key with
    | "Backspace" -> 8 | "Tab" -> 9 | "Enter" -> 13 | "Shift" -> 16 | "Control" -> 17 | "Alt" -> 18
    | "Escape" -> 27 | " " -> 32 | "PageUp" -> 33 | "PageDown" -> 34 | "End" -> 35 | "Home" -> 36
    | "ArrowLeft" -> 37 | "ArrowUp" -> 38 | "ArrowRight" -> 39 | "ArrowDown" -> 40 | "Delete" -> 46
    | _ when key.Length = 1 ->
        let c = key.[0]
        if c >= 'a' && c <= 'z' then int c - 32
        elif (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') then int c
        else 0
    | _ -> 0

/// An input event the host fires at a node (its details: type, bubbles, cancelable, relatedTarget,
/// the pointer position and button, or the key and modifiers): UI events are composed, and see
/// the window as their view.
let dispatchInput (node: DomNode) (details: JsValue) : bool =
    let eventType = JsInterop.toString (JsInterop.get details "type")
    let iface = interfaceFor eventType
    JsInterop.set details "composed" (JsInterop.ofBoolean true)
    JsInterop.set details "view" (world ()).Realm.Global
    if iface = "KeyboardEvent" then
        let code = keyCode (JsInterop.toString (JsInterop.get details "key"))
        JsInterop.set details "keyCode" (JsInterop.ofInt code)
        JsInterop.set details "which" (JsInterop.ofInt code)
    elif iface = "MouseEvent" || iface = "PointerEvent" then
        let button = JsInterop.get details "button"
        if eventType = "mousedown" || eventType = "mouseup" || eventType = "click" || eventType = "pointerdown" || eventType = "pointerup" then
            JsInterop.set details "detail" (JsInterop.ofInt 1)
            if not (Binding.isUndefined button) then JsInterop.set details "which" (JsInterop.ofInt (JsInterop.toInt button + 1))
        if eventType = "mousedown" || eventType = "pointerdown" then JsInterop.set details "buttons" (JsInterop.ofInt 1)
    fire (JsInterop.ofShared node) eventType details None

/// A lifecycle event the host fires (DOMContentLoaded, load, readystatechange, a resource's load
/// or error, a media event, popstate, ...). The window's load event has the document as its
/// target (HTML "legacy target override").
let dispatchLifecycle (target: JsValue) (eventType: string) (bubbles: bool) =
    let init = JsInterop.newObject ()
    JsInterop.set init "bubbles" (JsInterop.ofBoolean bubbles)
    let targetOverride =
        if eventType = "load" && isWindow target then Some (JsInterop.ofShared (world ()).Ctx.Document) else None
    fire target eventType init targetOverride |> ignore

/// console.error(error); an exception it throws is dropped.
let private consoleError (error: JsValue) =
    let w = world ()
    let console = JsInterop.get w.Realm.Global "console"
    if isObject console then
        let errorFn = JsInterop.get console "error"
        if JsInterop.isCallable errorFn then
            let args = JsInterop.newArray 1
            JsInterop.setIndex args 0 error
            JsInterop.invokeCatching errorFn console args w.Swallow |> ignore

/// "Report an exception" (HTML §8.1.4.6): an ErrorEvent at the window; not canceled, the error
/// goes to the console. An exception in an error handler is not reported to the handlers again.
let reportError (error: JsValue) =
    let w = world ()
    if w.ReportingError then consoleError error
    else
        w.ReportingError <- true
        try
            let message =
                if JsInterop.valueKind error = 9 then "Uncaught Symbol"
                else "Uncaught " + JsInterop.toString error
            let init = JsInterop.newObject ()
            JsInterop.set init "cancelable" (JsInterop.ofBoolean true)
            JsInterop.set init "message" (JsInterop.ofString message)
            JsInterop.set init "error" error
            let event = construct "ErrorEvent" "error" init
            event.Trusted <- true
            if dispatch event (ObjectTarget w.Window) then consoleError error
        finally w.ReportingError <- false

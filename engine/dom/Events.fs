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
    | NodeTarget node -> Binding.ofNode node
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

/// The event target a JS value is: a node, an EventTarget or AbortSignal, a FileReader, the
/// window (also for undefined and null, the `this` of a call of a global function), or an
/// object whose prototype chain reaches EventTarget.prototype.
let targetOf (value: JsValue) : Target option =
    match JsInterop.tryShared<DomNode> value with
    | Some node -> Some (NodeTarget node)
    | None ->
        match JsInterop.tryShared<TargetState> value with
        | Some state -> Some (ObjectTarget state)
        | None ->
            match JsInterop.tryShared<Files.FileReaderState> value with
            | Some reader -> Some (ObjectTarget (Files.readerTarget reader))
            | None ->
                let w = world ()
                if isWindow value then Some (ObjectTarget w.Window)
                elif (JsInterop.tryShared<MessagePortState> value).IsSome then
                    Some (ObjectTarget (portTarget (JsInterop.tryShared<MessagePortState> value).Value))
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
    let event =
        { Interfaces = interfaces; Type = eventType
          Target = JsInterop.nullValue (); CurrentTarget = JsInterop.nullValue ()
          RelatedTarget = (if Binding.isUndefined related then JsInterop.nullValue () else related)
          Phase = 0; Bubbles = flag "bubbles"; Cancelable = flag "cancelable"; Composed = flag "composed"
          StopPropagation = false; StopImmediate = false; Canceled = false; InPassiveListener = false
          Initialized = true; Dispatching = false; Trusted = false; TimeStamp = now (); Path = ResizeArray<PathEntry>(); Fields = fields }
    // isTrusted is [LegacyUnforgeable]: an own accessor of every event.
    Binding.applyUnforgeable (world ()).Realm interfaces (JsInterop.ofShared event)
    event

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
        event.Initialized <- true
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
            else
                if path.[index].SlotInClosedTree then currentTargetHiddenLevel <- currentTargetHiddenLevel - 1
                index <- index - 1
        let mutable before: JsValue list = []
        let mutable level = currentTargetHiddenLevel
        let mutable maxLevel = currentTargetHiddenLevel
        index <- currentTargetIndex - 1
        while index >= 0 do
            if path.[index].RootOfClosedTree then level <- level + 1
            if level <= maxLevel then before <- path.[index].InvocationTarget :: before
            if path.[index].SlotInClosedTree then
                level <- level - 1
                if level < maxLevel then maxLevel <- level
            index <- index - 1
        // `before` holds the entries from the target up to the current target, innermost first.
        let mutable after: JsValue list = []
        level <- currentTargetHiddenLevel
        maxLevel <- currentTargetHiddenLevel
        index <- currentTargetIndex + 1
        while index < path.Count do
            if path.[index].SlotInClosedTree then level <- level + 1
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
            | _ -> retarget (Binding.ofNode root.parent.Value) b

/// "Find a slot" (DOM §4.2.2.3) with named slot assignment (the engine has no manual
/// assignment): for an element or text whose parent is a shadow host, the first slot of the
/// shadow tree in tree order whose name is the slottable's (an element's slot attribute, or "").
/// `openOnly`: none in a closed shadow tree.
let private assignedSlot (node: DomNode) (openOnly: bool) : DomNode option =
    let kind = nodeKind node
    if kind <> 1 && kind <> 3 then None
    else
        match node.parent with
        | Some parent ->
            match parent.shadowRoot with
            | Some shadow when not (openOnly && isClosedShadowRoot shadow) ->
                let name = if kind = 1 then defaultArg (getAttribute node "slot") "" else ""
                let rec find (candidates: DomNode list) =
                    match candidates with
                    | [] -> None
                    | n :: rest ->
                        if isHtmlElement n && localNameOf n = "slot" && defaultArg (getAttribute n "name") "" = name then Some n
                        else
                            match find (List.ofSeq n.children) with
                            | Some found -> Some found
                            | None -> find rest
                find (List.ofSeq shadow.children)
            | _ -> None
        | None -> None

/// Element.assignedSlot / Text.assignedSlot: the assigned slot, unless it is in a closed tree.
let slotOf (node: DomNode) : DomNode option = assignedSlot node true

/// "Get the parent" (DOM §2.9, §4.2.2, §4.5, §4.8; HTML Window).
/// "Get the parent" of a target that is neither a node nor the window: none, unless the module
/// that makes such targets says otherwise (IndexedDB: a request's transaction, a transaction's
/// database).
let mutable objectTargetParent : TargetState -> Target option = fun _ -> None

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
            // A slottable's parent in the event path is the slot it is assigned to.
            match assignedSlot node false with
            | Some slot -> Some (NodeTarget slot)
            | None ->
                match node.parent with
                | Some parent -> Some (NodeTarget parent)
                | None -> None
    | ObjectTarget state -> if isWindowTarget target then None else objectTargetParent state

let private appendToPath (event: EventState) (item: Target) (shadowAdjustedTarget: JsValue) (relatedTarget: JsValue)
                         (slotInClosedTree: bool) =
    let inShadowTree, closedRoot =
        match item with
        | NodeTarget node -> isShadowRoot (rootOf node), isClosedShadowRoot node
        | ObjectTarget _ -> false, false
    event.Path.Add
        { Item = item; InvocationTarget = jsOf item; InShadowTree = inShadowTree
          ShadowAdjustedTarget = shadowAdjustedTarget; RelatedTarget = relatedTarget; RootOfClosedTree = closedRoot
          SlotInClosedTree = slotInClosedTree }

// ---- invoking listeners ---------------------------------------------------------------------------

/// The form owner of a form-associated element, or null.
let private formOwner (element: DomNode) : JsValue =
    match Forms.formOwnerNode element with
    | Some form -> Binding.ofNode form
    | None -> JsInterop.nullValue ()

/// Compiles the body of an event handler content attribute (HTML "getting the current value of
/// the event handler"): the engine's CreateDynamicFunction (JsInterop.dynamicFunctionCreator)
/// with the body text alone, the parameter names (`event`, or for the window's onerror `event,
/// source, lineno, colno, error`), the handler's name, and the scope objects element, form
/// owner (when there is one) and document, innermost first. A body that does not parse is
/// reported and the handler is null.
let private compile (target: Target) (element: DomNode option) (name: string) (body: string) : JsValue =
    let names =
        if name = "error" && isWindowTarget target then [ "event"; "source"; "lineno"; "colno"; "error" ]
        else [ "event" ]
    let parameters = JsInterop.newArray names.Length
    names |> List.iteri (fun i n -> JsInterop.setIndex parameters i (JsInterop.ofString n))
    let scopes =
        match element with
        | Some e ->
            let form = formOwner e
            let objects =
                [ Binding.ofNode e
                  if not (isNull form) then form
                  Binding.ofNode (documentOf e) ]
            let array = JsInterop.newArray objects.Length
            objects |> List.iteri (fun i o -> JsInterop.setIndex array i o)
            array
        | None -> JsInterop.undefined ()
    let fn =
        callReporting (JsInterop.dynamicFunctionCreator ()) (JsInterop.undefined ())
            [ JsInterop.ofString ("on" + name); parameters; JsInterop.ofString body; scopes ]
    if failed fn then JsInterop.nullValue () else fn

let private handlerEntry (events: Listeners) (name: string) =
    events.Handlers |> List.tryFind (fun h -> h.Name = name)

/// The handler's current value, compiling a content attribute's body on first use.
let private currentValue (target: Target) (entry: HandlerEntry) : JsValue =
    match entry.Source with
    | Some body ->
        entry.Source <- None
        entry.Value <- compile target entry.SourceElement entry.Name body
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
                let special = name = "error" && isWindowTarget target && List.contains "ErrorEvent" event.Interfaces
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

/// The window's current event (window.event).
let currentEvent () = (world ()).CurrentEvent

/// "Perform a microtask checkpoint" (HTML §8.1.7.3), through the host.
let private microtaskCheckpoint () =
    let w = world ()
    // Microtasks run with script on the stack, as far as a dispatch inside them goes.
    w.HostTask <- false
    try w.MicrotaskCheckpoint ()
    finally w.HostTask <- true

/// The host starts a task (an input event, a lifecycle event): until `leaveHostTask`, the
/// JavaScript execution context stack is empty outside the listeners it calls.
let enterHostTask () : bool * int =
    let w = world ()
    let saved = (w.HostTask, w.CallbackDepth)
    w.HostTask <- true
    w.CallbackDepth <- 0
    saved

let leaveHostTask (saved: bool * int) =
    let w = world ()
    let (task, depth) = saved
    w.HostTask <- task
    w.CallbackDepth <- depth

/// WebIDL's "call a user object's operation" includes the property lookup.
/// Protect it with the same exception boundary as the call: a throwing getter
/// must be reported without interrupting dispatch or leaving the event in use.
let createObjectListenerInvoker () =
    JsInterop.export "invokeEventListener" 1 (fun callback args ->
        let handleEvent = JsInterop.get callback "handleEvent"
        if not (JsInterop.isCallable handleEvent) then
            Binding.typeError<JsValue> "The listener's handleEvent is not a function."
        else JsInterop.invoke handleEvent callback args)

let private callListenerCallback (event: EventState) (target: Target) (listener: Listener) =
    if listener.Handler then runHandler event target listener.Type
    else
        let callback = listener.Callback
        let eventValue = JsInterop.ofShared event
        if JsInterop.isCallable callback then
            callReporting callback event.CurrentTarget [ eventValue ] |> ignore
        else callReporting (world ()).InvokeObjectListener callback [ eventValue ] |> ignore

/// Calls a listener; window.event is the event meanwhile, unless the invocation target is in a
/// shadow tree (DOM "inner invoke"). In a host task the listener was called with an empty
/// JavaScript stack, so a microtask checkpoint follows it ("clean up after running script").
let private callListener (event: EventState) (target: Target) (listener: Listener) (inShadowTree: bool) =
    let w = world ()
    let currentEvent = w.CurrentEvent
    if not inShadowTree then w.CurrentEvent <- JsInterop.ofShared event
    w.CallbackDepth <- w.CallbackDepth + 1
    try callListenerCallback event target listener
    finally
        w.CallbackDepth <- w.CallbackDepth - 1
        w.CurrentEvent <- currentEvent
    if w.HostTask && w.CallbackDepth = 0 then microtaskCheckpoint ()

/// "Inner invoke" over a snapshot of the target's listeners: one removed meanwhile is skipped,
/// one added meanwhile is not called.
let private innerInvoke (event: EventState) (target: Target) (listeners: Listener list) (capturing: bool) (inShadowTree: bool) =
    let mutable rest = listeners
    while not rest.IsEmpty do
        let listener = rest.Head
        rest <- rest.Tail
        if not listener.Removed && listener.Type = event.Type && listener.Capture = capturing then
            if listener.Once then removeListener target listener
            if listener.Passive then event.InPassiveListener <- true
            callListener event target listener inShadowTree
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
        | Some events when not events.List.IsEmpty -> innerInvoke event entry.Item events.List capturing entry.InShadowTree
        | _ -> ()

let private isNodeInShadowTree (value: JsValue) =
    match JsInterop.tryShared<DomNode> value with
    | Some node -> isShadowRoot (rootOf node)
    | None -> false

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
    | "drag" | "dragstart" | "dragend" | "dragenter" | "dragleave" | "dragover" | "drop" -> "DragEvent"
    | "copy" | "cut" | "paste" -> "ClipboardEvent"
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

/// Document.createEvent (DOM §4.5) accepts only the historical interface table,
/// not every constructor exposed by the realm.
let private legacyInterface (name: string) =
    match name.ToLowerInvariant() with
    | "event" | "events" | "htmlevents" | "svgevents" -> "Event"
    | "customevent" -> "CustomEvent"
    | "uievent" | "uievents" -> "UIEvent"
    | "mouseevent" | "mouseevents" -> "MouseEvent"
    | "keyboardevent" -> "KeyboardEvent"
    | "compositionevent" -> "CompositionEvent"
    | "focusevent" -> "FocusEvent"
    | "dragevent" -> "DragEvent"
    | "hashchangeevent" -> "HashChangeEvent"
    | "messageevent" -> "MessageEvent"
    | _ -> Binding.throwDomException<string> "NotSupportedError" ("Unsupported event interface '" + name + "'.")

/// Legacy UI event initializers (UI Events and Pointer Events). Convert the
/// arguments before writing any fields: conversion can reenter script or throw.
let installLegacy (realm: Binding.Realm) =
    Binding.operation1 realm (Binding.prototypeOf realm "Document") "createEvent" 1 (fun this argc name ->
        Binding.receiver "Document" (fun node -> nodeKind node = 9) this |> ignore
        Binding.requireArgumentCount "Document" "createEvent" 1 argc
        let iface = legacyInterface (Binding.toDOMString name)
        let event = construct iface "" (JsInterop.undefined ())
        event.Initialized <- false
        JsInterop.ofShared event)
    for iface in [ "UIEvent"; "MouseEvent"; "KeyboardEvent"; "CompositionEvent" ] do
        let methodName = "init" + iface
        Binding.operation realm (Binding.prototypeOf realm iface) methodName 1 (fun this args ->
            let event = Binding.receiverOf iface (eventOf iface) this
            Binding.requireArguments iface methodName 1 args
            let arg i = Binding.arg args i
            let flag i = JsInterop.toBoolean (arg i)
            let text i = let v = arg i in if Binding.isUndefined v then "" else Binding.toDOMString v
            let nullable i = let v = arg i in if JsInterop.isNullOrUndefined v then JsInterop.nullValue () else v
            let eventType = Binding.toDOMString (arg 0)
            let bubbles = flag 1
            let cancelable = flag 2
            let view = nullable 3
            if not (isWindow view) && not (isObject view && JsInterop.toBoolean (Binding.callMethod (world ()).FramePrototype "isPrototypeOf" [view])) then
                Binding.typeError<unit> "The provided view is not a Window."
            let start detail =
                initialize event eventType bubbles cancelable
                JsInterop.set event.Fields "view" view
                JsInterop.set event.Fields "detail" (JsInterop.ofInt detail)
            let modifiers first =
                JsInterop.set event.Fields "ctrlKey" (JsInterop.ofBoolean (flag first))
                JsInterop.set event.Fields "altKey" (JsInterop.ofBoolean (flag (first + 1)))
                JsInterop.set event.Fields "shiftKey" (JsInterop.ofBoolean (flag (first + 2)))
                JsInterop.set event.Fields "metaKey" (JsInterop.ofBoolean (flag (first + 3)))
            match iface with
            | "CompositionEvent" ->
                let data = text 4
                if not event.Dispatching then
                    start 0
                    JsInterop.set event.Fields "data" (JsInterop.ofString data)
            | "KeyboardEvent" ->
                let key = text 4
                let location = Binding.toUnsignedLong (arg 5)
                if not event.Dispatching then
                    start 0
                    JsInterop.set event.Fields "key" (JsInterop.ofString key)
                    JsInterop.set event.Fields "location" (Binding.ofInt64 location)
                    modifiers 6
            | "MouseEvent" ->
                let detail = Binding.toLong (arg 4)
                let screenX = Binding.toLong (arg 5)
                let screenY = Binding.toLong (arg 6)
                let clientX = Binding.toLong (arg 7)
                let clientY = Binding.toLong (arg 8)
                let button = Binding.toShort (arg 13)
                let related = nullable 14
                if not (isNull related) && (targetOf related).IsNone then
                    Binding.typeError<unit> "The provided relatedTarget is not an EventTarget."
                if not event.Dispatching then
                    start detail
                    JsInterop.set event.Fields "screenX" (JsInterop.ofInt screenX)
                    JsInterop.set event.Fields "screenY" (JsInterop.ofInt screenY)
                    JsInterop.set event.Fields "clientX" (JsInterop.ofInt clientX)
                    JsInterop.set event.Fields "clientY" (JsInterop.ofInt clientY)
                    modifiers 9
                    JsInterop.set event.Fields "button" (JsInterop.ofInt button)
                    event.RelatedTarget <- related
            | _ ->
                let detail = Binding.toLong (arg 4)
                if not event.Dispatching then start detail
            JsInterop.undefined ())

// ---- activation behaviour --------------------------------------------------------------------------

let private inputType (node: DomNode) = Forms.inputType node

let private isElementNamed (node: DomNode) (name: string) = isHtmlElement node && localNameOf node = name

let private isSubmitButton (node: DomNode) = Forms.isSubmitButton node

/// The labelable elements (HTML §4.10.2).
let private isLabelable (node: DomNode) =
    isHtmlElement node
    && (List.contains (localNameOf node) [ "button"; "meter"; "output"; "progress"; "select"; "textarea" ]
        || (isElementNamed node "input" && inputType node <> "hidden"))

/// A label's labeled control: the labelable element its for attribute names (in its tree), or
/// its first labelable descendant.
let labeledControl (label: DomNode) : DomNode option =
    match getAttribute label "for" with
    | Some id ->
        Forms.descendants (rootOf label) |> List.tryFind (fun n -> getAttribute n "id" = Some id) |> Option.filter isLabelable
    | None -> Forms.descendants label |> List.tryFind isLabelable

/// The activation behaviour an element has (HTML: `a` and `area` with href, checkboxes and
/// radio buttons, submit and reset buttons, labels; a disabled control has none).
let private hasActivationBehaviour (target: Target) =
    match target with
    | NodeTarget node when nodeKind node = 1 && isHtmlElement node ->
        if Forms.isButton node || isElementNamed node "input" then
            not (Forms.isDisabled node)
            && (isSubmitButton node || Forms.isResetButton node
                || (isElementNamed node "input" && (inputType node = "checkbox" || inputType node = "radio")))
        elif isElementNamed node "a" || isElementNamed node "area" then (getAttribute node "href").IsSome
        else isElementNamed node "label"
    | _ -> false

let private radioGroup (node: DomNode) = Forms.radioGroup node

/// Sets an input's checkedness and its dirty checkedness flag (the checked IDL attribute, the
/// user's activation); checking a radio button unchecks the others of its group.
let setCheckedness (node: DomNode) (value: bool) =
    MutableDom.setCheckedness node value true
    if value && isElementNamed node "input" && inputType node = "radio" then
        for other in radioGroup node do MutableDom.setCheckedness other false false

let private setChecked (node: DomNode) (value: bool) = setCheckedness node value

/// What the legacy-pre-activation behaviour changed, for the legacy-canceled-activation
/// behaviour to restore: the element's checkedness and the radio button it unchecked.
type private PreActivation = { WasChecked: bool; WasIndeterminate: bool; Unchecked: DomNode option }

let private legacyPreActivation (node: DomNode) : PreActivation option =
    if isElementNamed node "input" then
        let wasChecked = MutableDom.isChecked node
        let wasIndeterminate = MutableDom.isIndeterminate node
        match inputType node with
        | "checkbox" ->
            setChecked node (not wasChecked)
            MutableDom.setIndeterminate node false
            Some { WasChecked = wasChecked; WasIndeterminate = wasIndeterminate; Unchecked = None }
        | "radio" ->
            let previous = radioGroup node |> List.tryFind MutableDom.isChecked
            previous |> Option.iter (fun n -> setChecked n false)
            setChecked node true
            Some { WasChecked = wasChecked; WasIndeterminate = wasIndeterminate; Unchecked = previous }
        | _ -> None
    else None

let private legacyCanceledActivation (node: DomNode) (saved: PreActivation) =
    setChecked node saved.WasChecked
    MutableDom.setIndeterminate node saved.WasIndeterminate
    saved.Unchecked |> Option.iter (fun n -> setChecked n true)

// ---- dispatch -------------------------------------------------------------------------------------

/// Dispatch (DOM §2.9). `targetOverride` is the target the event reports at the target (the
/// document for the window's load event: "legacy target override").
let rec dispatchWith (event: EventState) (target: Target) (targetOverride: JsValue option) : bool =
    event.Dispatching <- true
    let targetValue = jsOf target
    let relatedTarget = retarget event.RelatedTarget target
    let mutable clearTargets = false
    let mutable activationTarget = None
    event.Path.Clear()
    if not (JsInterop.strictEquals targetValue relatedTarget) || JsInterop.strictEquals targetValue event.RelatedTarget then
        let isActivationEvent = List.contains "MouseEvent" event.Interfaces && event.Type = "click"
        if isActivationEvent && hasActivationBehaviour target then activationTarget <- Some target
        appendToPath event target (match targetOverride with Some o -> o | None -> targetValue) relatedTarget false
        let mutable current = target
        let mutable parent = parentOf target event
        while parent.IsSome do
            let p = parent.Value
            // At any depth, the path leaves the physical parent chain only
            // when following a slot assignment (not a slot's fallback content).
            let slotInClosedTree =
                match event.Path.[event.Path.Count - 1].Item, p with
                | NodeTarget child, NodeTarget slot ->
                    match child.parent with
                    | Some actual when not (obj.ReferenceEquals(actual, slot)) -> isClosedShadowRoot (rootOf slot)
                    | _ -> false
                | _ -> false
            let related = retarget event.RelatedTarget p
            let rootIsAncestor =
                match current, p with
                | NodeTarget t, NodeTarget pn -> shadowIncludingAncestor (rootOf t) pn
                | _ -> false
            if isWindowTarget p || rootIsAncestor then
                if isActivationEvent && event.Bubbles && activationTarget.IsNone && hasActivationBehaviour p then
                    activationTarget <- Some p
                appendToPath event p (JsInterop.nullValue ()) related slotInClosedTree
            elif JsInterop.strictEquals (jsOf p) related then
                parent <- None
            else
                current <- p
                if isActivationEvent && activationTarget.IsNone && hasActivationBehaviour p then activationTarget <- Some p
                appendToPath event p (jsOf p) related slotInClosedTree
            if parent.IsSome then parent <- parentOf p event
        let preActivation =
            match activationTarget with
            | Some (NodeTarget node) -> legacyPreActivation node
            | _ -> None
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
        if event.Canceled then
            match activationTarget, preActivation with
            | Some (NodeTarget node), Some saved -> legacyCanceledActivation node saved
            | _ -> ()
    event.Phase <- 0
    event.CurrentTarget <- JsInterop.nullValue ()
    event.Path.Clear()
    event.Dispatching <- false
    event.StopPropagation <- false
    event.StopImmediate <- false
    if clearTargets then
        event.Target <- JsInterop.nullValue ()
        event.RelatedTarget <- JsInterop.nullValue ()
    match activationTarget with
    | Some (NodeTarget node) when not event.Canceled -> activationBehaviour node target
    | _ -> ()
    not event.Canceled

/// The activation behaviour of an element (run after a click at `target` that was not canceled).
and private activationBehaviour (node: DomNode) (target: Target) =
    let w = world ()
    if isElementNamed node "a" || isElementNamed node "area" then w.FollowHyperlink node
    elif isElementNamed node "input" && (inputType node = "checkbox" || inputType node = "radio") then
        // The input and change events, when the element is connected.
        if obj.ReferenceEquals(rootOf node, w.Ctx.Document) then
            let fireAt (eventType: string) (composed: bool) =
                let init = JsInterop.newObject ()
                JsInterop.set init "bubbles" (JsInterop.ofBoolean true)
                JsInterop.set init "composed" (JsInterop.ofBoolean composed)
                let e = construct (if eventType = "input" then "InputEvent" else "Event") eventType init
                e.Trusted <- true
                dispatchWith e (NodeTarget node) None |> ignore
            fireAt "input" true
            fireAt "change" false
    elif isSubmitButton node then
        match Forms.formOwnerNode node with
        | Some form -> submitForm form node false
        | None -> ()
    elif Forms.isResetButton node then
        match Forms.formOwnerNode node with
        | Some form -> resetForm form
        | None -> ()
    elif isElementNamed node "label" then
        // A click on the label (not on its control) is a click on its labeled control.
        match labeledControl node with
        | Some control ->
            let onControl =
                match target with
                | NodeTarget t -> shadowIncludingAncestor control t
                | ObjectTarget _ -> false
            if not onControl then clickElement control
        | None -> ()

/// Submitting a form from a submitter (HTML §4.10.21.3): unless from submit(), interactive
/// validation (unless the form's novalidate or the submitter's formnovalidate) and the submit
/// event (a SubmitEvent, cancelable; the submitter unless that is the form); then the entry
/// list (with the formdata event): for method dialog the form's dialog closes with the
/// submitter's value, otherwise it goes, encoded for the method and enctype, to the host's
/// navigation (World.SubmitForm).
and submitForm (form: DomNode) (submitter: DomNode) (fromSubmitMethod: bool) =
    let w = world ()
    let firing () = List.exists (fun f -> obj.ReferenceEquals(f, form)) w.FiringSubmission
    let constructing () = List.exists (fun f -> obj.ReferenceEquals(f, form)) w.ConstructingEntryList
    if isConnected form && not (constructing ()) && not (fromSubmitMethod = false && firing ()) then
        let proceed =
            if fromSubmitMethod then true
            else
                w.FiringSubmission <- form :: w.FiringSubmission
                try
                    let noValidate =
                        (getAttribute form "novalidate").IsSome
                        || (not (obj.ReferenceEquals(submitter, form)) && (getAttribute submitter "formnovalidate").IsSome)
                    if not noValidate && not (fst (staticallyValidate form)) then false
                    else
                        let init = JsInterop.newObject ()
                        JsInterop.set init "bubbles" (JsInterop.ofBoolean true)
                        JsInterop.set init "cancelable" (JsInterop.ofBoolean true)
                        JsInterop.set init "submitter"
                            (if obj.ReferenceEquals(submitter, form) then JsInterop.nullValue () else Binding.ofNode submitter)
                        let e = construct "SubmitEvent" "submit" init
                        e.Trusted <- true
                        dispatchWith e (NodeTarget form) None
                finally
                    w.FiringSubmission <- List.filter (fun f -> not (obj.ReferenceEquals(f, form))) w.FiringSubmission
        if proceed && isConnected form then
            match constructEntryList form submitter with
            | None -> ()
            | Some data ->
                let entries = Forms.entriesOf data
                let action = Forms.actionOf form submitter
                if isConnected form then
                    match Forms.methodOf form submitter with
                    | "post" ->
                        let enctype = Forms.enctypeOf form submitter
                        let contentType, body =
                            match enctype with
                            | "multipart/form-data" ->
                                "multipart/form-data; boundary=" + Forms.multipartBoundary, Forms.multipart entries
                            | "text/plain" -> "text/plain", Forms.textPlain entries
                            | _ -> "application/x-www-form-urlencoded", Forms.urlencoded entries
                        w.SubmitForm "post" action contentType body
                    | "get" -> w.SubmitForm "get" action "application/x-www-form-urlencoded" (Forms.urlencoded entries)
                    | _ ->
                        // dialog: the form's nearest dialog ancestor closes, with the submitter's
                        // value (an image button's selected coordinate) as its return value.
                        let mutable dialog = form.parent
                        while dialog.IsSome && not (isElementNamed dialog.Value "dialog") do dialog <- dialog.Value.parent
                        match dialog with
                        | Some d ->
                            let result =
                                if obj.ReferenceEquals(submitter, form) then None
                                elif isElementNamed submitter "input" && inputType submitter = "image" then Some "0,0"
                                elif isElementNamed submitter "input" then
                                    Some (match inputType submitter with
                                          | "checkbox" | "radio" -> defaultArg (getAttribute submitter "value") "on"
                                          | "submit" | "reset" | "button" | "hidden" -> defaultArg (getAttribute submitter "value") ""
                                          | _ -> MutableDom.controlValue submitter)
                                else Some (defaultArg (getAttribute submitter "value") "")
                            closeDialog d result
                        | None -> ()

/// "Constructing the entry list" (HTML §4.10.21.4) of a form, with the formdata event (a
/// FormDataEvent whose formData its listeners may change): none while the form's entry list is
/// being constructed.
and constructEntryList (form: DomNode) (submitter: DomNode) : Forms.FormDataState option =
    let w = world ()
    if List.exists (fun f -> obj.ReferenceEquals(f, form)) w.ConstructingEntryList then None
    else
        w.ConstructingEntryList <- form :: w.ConstructingEntryList
        try
            let data = Forms.newFormDataState (Forms.entryList form submitter)
            let init = JsInterop.newObject ()
            JsInterop.set init "bubbles" (JsInterop.ofBoolean true)
            JsInterop.set init "formData" (JsInterop.ofShared data)
            let e = construct "FormDataEvent" "formdata" init
            e.Trusted <- true
            dispatchWith e (NodeTarget form) None |> ignore
            Some data
        finally
            w.ConstructingEntryList <- List.filter (fun f -> not (obj.ReferenceEquals(f, form))) w.ConstructingEntryList

/// "Close the dialog" (HTML §4.11.4): the open attribute removed, not modal, the return value
/// set (unless the result is none), and a close event queued.
and closeDialog (dialog: DomNode) (result: string option) =
    if (getAttribute dialog "open").IsSome then
        let w = world ()
        let state = nodeState dialog
        Attributes.remove w.Ctx dialog "open"
        state.Modal <- false
        MutableDom.removeFromTopLayer dialog
        match result with
        | Some r -> state.ReturnValue <- r
        | None -> ()
        let fireClose =
            JsInterop.export0 "dialogClose" 0 (fun _ _ ->
                let e = construct "Event" "close" (JsInterop.newObject ())
                e.Trusted <- true
                dispatchWith e (NodeTarget dialog) None |> ignore
                JsInterop.undefined ())
        Binding.callWith (JsInterop.get w.Realm.Global "setTimeout") w.Realm.Global [ fireClose; JsInterop.ofInt 0 ] |> ignore

/// Fires `invalid` (cancelable, not bubbling) at a control; whether it was not canceled.
and private fireInvalid (node: DomNode) =
    let init = JsInterop.newObject ()
    JsInterop.set init "cancelable" (JsInterop.ofBoolean true)
    let e = construct "Event" "invalid" init
    e.Trusted <- true
    dispatchWith e (NodeTarget node) None

/// "Statically validate the constraints" of a form: whether every control satisfies its
/// constraints, and the invalid ones whose invalid event was not canceled.
and staticallyValidate (form: DomNode) : bool * DomNode list =
    let invalid = Forms.controlsOf form |> List.filter (fun c -> not (Forms.satisfiesConstraints c))
    if invalid.IsEmpty then true, []
    else false, (invalid |> List.filter fireInvalid)

/// Resetting a form (HTML §4.10.21.9): its reset event (cancelable); then each control's reset.
and resetForm (form: DomNode) =
    let init = JsInterop.newObject ()
    JsInterop.set init "bubbles" (JsInterop.ofBoolean true)
    JsInterop.set init "cancelable" (JsInterop.ofBoolean true)
    let e = construct "Event" "reset" init
    e.Trusted <- true
    if dispatchWith e (NodeTarget form) None then
        for control in Forms.controlsOf form do Forms.resetControl control

/// click() (HTML §6.6.1): a synthetic, untrusted click (a PointerEvent; composed, bubbles,
/// cancelable) at the element, unless it is a disabled form control or its click() runs.
and clickElement (node: DomNode) =
    let w = world ()
    let disabledControl =
        isHtmlElement node
        && List.contains (localNameOf node) [ "button"; "input"; "select"; "textarea"; "fieldset"; "optgroup"; "option" ]
        && Forms.isDisabled node
    if not disabledControl && not (List.exists (fun n -> obj.ReferenceEquals(n, node)) w.ClickInProgress) then
        w.ClickInProgress <- node :: w.ClickInProgress
        try
            let init = JsInterop.newObject ()
            JsInterop.set init "bubbles" (JsInterop.ofBoolean true)
            JsInterop.set init "cancelable" (JsInterop.ofBoolean true)
            JsInterop.set init "composed" (JsInterop.ofBoolean true)
            JsInterop.set init "view" w.Realm.Global
            let event = construct "PointerEvent" "click" init
            dispatchWith event (NodeTarget node) None |> ignore
        finally
            w.ClickInProgress <- List.filter (fun n -> not (obj.ReferenceEquals(n, node))) w.ClickInProgress

let click (node: DomNode) = clickElement node

/// requestSubmit(submitter) (HTML §4.10.3): the submitter must be a submit button of this form.
let requestSubmit (form: DomNode) (submitter: DomNode option) =
    match submitter with
    | Some s ->
        if not (isSubmitButton s) then
            Binding.typeError<unit> "Failed to execute 'requestSubmit' on 'HTMLFormElement': The specified element is not a submit button."
        elif not (match Forms.formOwnerNode s with Some f -> obj.ReferenceEquals(f, form) | None -> false) then
            Binding.throwDomException<unit> "NotFoundError"
                "Failed to execute 'requestSubmit' on 'HTMLFormElement': The specified element is not owned by this form element."
        else submitForm form s false
    | None -> submitForm form form false

/// Implicit submission (HTML §4.10.21.2), from the host (Enter in a text field): a click at the
/// form's default button (its first submit button), or with none, submitting the form when it
/// has at most one field that blocks implicit submission.
let implicitSubmission (form: DomNode) =
    let controls = Forms.controlsOf form
    match controls |> List.tryFind isSubmitButton with
    | Some button -> if not (Forms.isDisabled button) then clickElement button
    | None ->
        let blocking =
            controls |> List.filter (fun c ->
                isElementNamed c "input"
                && List.contains (inputType c)
                    [ "text"; "search"; "url"; "tel"; "email"; "password"; "date"; "month"; "week"; "time"
                      "datetime-local"; "number" ])
        if blocking.Length <= 1 then submitForm form form false

let dispatch (event: EventState) (target: Target) = dispatchWith event target None

/// requestClose(returnValue) (HTML §4.11.4): a cancelable cancel event at an open dialog; then,
/// unless canceled, closing it with the return value.
let requestCloseDialog (dialog: DomNode) (returnValue: string option) =
    if (getAttribute dialog "open").IsSome then
        let init = JsInterop.newObject ()
        JsInterop.set init "cancelable" (JsInterop.ofBoolean true)
        let e = construct "Event" "cancel" init
        e.Trusted <- true
        if dispatchWith e (NodeTarget dialog) None then closeDialog dialog returnValue

// ---- constraint validation (HTML §4.10.20.2) ----------------------------------------------------

/// checkValidity(): a candidate that does not satisfy its constraints gets an invalid event and
/// the result is false.
let checkValidity (node: DomNode) =
    if Forms.satisfiesConstraints node then true
    else
        fireInvalid node |> ignore
        false

/// reportValidity(): checkValidity; the engine has no user interface to report the problem with.
let reportValidity (node: DomNode) = checkValidity node

let formCheckValidity (form: DomNode) = fst (staticallyValidate form)
let formReportValidity (form: DomNode) = fst (staticallyValidate form)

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
        if event.Dispatching || not event.Initialized then
            Binding.throwDomException<bool> "InvalidStateError"
                "Failed to execute 'dispatchEvent' on 'EventTarget': The event is uninitialized or already being dispatched."
        else
            event.Trusted <- false
            dispatch event target

// ---- AbortSignal (DOM §3.2) -------------------------------------------------------------------------

/// A new AbortSignal.
/// A new port of a MessageChannel (HTML §9.4.4), with MessagePort.prototype.
let newMessagePort () : MessagePortState =
    let port = { Target = None; Peer = None; Enabled = false; Closed = false; Pending = []; Incoming = []
                 Scheduled = false; Forward = None; Disconnect = None }
    Binding.setPrototype (world ()).Realm (JsInterop.ofShared port) (prototypeNamed "MessagePort")
    port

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
    let globalObject = (world ()).Realm.Global
    let key = JsInterop.get (JsInterop.get globalObject "Symbol") "iterator"
    let method' = Binding.callMethod (JsInterop.get globalObject "Reflect") "get" [ signals; key ]
    Binding.forEachSequence signals method' (fun item ->
        match JsInterop.tryShared<TargetState> item with
        | Some s when s.IsSignal -> sources.Add s
        | _ -> Binding.typeError<unit> "Failed to execute 'any' on 'AbortSignal': Failed to convert value to 'AbortSignal'.")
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
        let entry = { Name = name; Value = JsInterop.nullValue (); Source = None; SourceElement = None; Listener = None }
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
    // A radio button the checked attribute checks (its checkedness not dirty) unchecks the
    // others of its group.
    if attribute = "checked" && value.IsSome && isElementNamed element "input" && inputType element = "radio"
       && MutableDom.isChecked element then
        for other in radioGroup element do MutableDom.setCheckedness other false false
    if attribute = "selected" && isElementNamed element "option" then Selects.selectedAttributeChanged element
    if attribute.Length > 2 && attribute.StartsWith "on" && nodeKind element = 1 then
        let name = attribute.Substring 2
        if List.contains name HandlerNames.element || actsOnWindow element name then
            let target = if actsOnWindow element name then ObjectTarget (world ()).Window else NodeTarget element
            let entry = entryFor target name
            match value with
            | Some body ->
                entry.Value <- JsInterop.nullValue ()
                entry.Source <- Some body
                entry.SourceElement <- Some element
                activate target entry
            | None -> deactivate target entry

/// Nodes were inserted into or removed from `parent`: an inserted radio button that is checked
/// unchecks the others of its group (the input element's insertion steps); a select's list of
/// options runs the selectedness setting algorithm.
let childrenChanged (parent: DomNode) (added: DomNode list) (removed: DomNode list) =
    // Collect only checked radios, in reverse tree order: the last checked wins.
    let rec checkedRadios (node: DomNode) acc =
        if nodeKind node <> 1 then acc
        else
            let mutable radios = acc
            if isElementNamed node "input" && inputType node = "radio" && MutableDom.isChecked node then
                radios <- node :: radios
            if node.elementChildCount > 0 then
                let mutable child = node.firstChild
                while child.IsSome do
                    radios <- checkedRadios child.Value radios
                    child <- child.Value.nextSibling
            radios
    let mutable radios = []
    for node in added do radios <- checkedRadios node radios
    for radio in radios do
        if MutableDom.isChecked radio then
            for other in radioGroup radio do MutableDom.setCheckedness other false false
    match Selects.affectedSelect parent with
    | Some select ->
        Selects.childrenChanged select added removed
        if Binding.isNodeInitialized select then Collections.syncSelectIndices select
    | None -> ()
    // A removed modal dialog leaves the top layer and is no longer modal (HTML dialog removing
    // steps).
    let rec leaveTopLayer (node: DomNode) =
        if node.topLayer <> 0 then
            MutableDom.removeFromTopLayer node
            match tryNodeState node with
            | Some state -> state.Modal <- false
            | None -> ()
        for child in node.children do leaveTopLayer child
    if MutableDom.topLayerSize () > 0 then
        for node in removed do leaveTopLayer node

/// The event handler content attributes of a new element.
let elementCreated (element: DomNode) =
    match element.kind with
    | ElementNode (_, attrs, _, _) ->
        attrs |> Map.iter (fun name value ->
            if name.Length > 2 && name.StartsWith("on", System.StringComparison.Ordinal) then
                attributeChanged element name (Some value))
    | _ -> ()

// ---- events the host fires, and reporting exceptions -------------------------------------------------

/// The interface of an event the host fires.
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

/// The physical KeyboardEvent.code (UI Events Code) for a logical key when the host did not supply one.
let private physicalCode (key: string) =
    match key with
    | "Backspace" -> "Backspace" | "Tab" -> "Tab" | "Enter" -> "Enter"
    | "Shift" -> "ShiftLeft" | "Control" -> "ControlLeft" | "Alt" -> "AltLeft" | "Meta" -> "MetaLeft"
    | "Escape" -> "Escape" | " " -> "Space" | "PageUp" -> "PageUp" | "PageDown" -> "PageDown"
    | "End" -> "End" | "Home" -> "Home"
    | "ArrowLeft" -> "ArrowLeft" | "ArrowUp" -> "ArrowUp" | "ArrowRight" -> "ArrowRight" | "ArrowDown" -> "ArrowDown"
    | "Delete" -> "Delete" | "Insert" -> "Insert"
    | "-" -> "Minus" | "=" -> "Equal" | "[" -> "BracketLeft" | "]" -> "BracketRight" | "\\" -> "Backslash"
    | ";" -> "Semicolon" | "'" -> "Quote" | "`" -> "Backquote" | "," -> "Comma" | "." -> "Period" | "/" -> "Slash"
    | _ when key.Length = 1 ->
        let c = key.[0]
        if c >= 'a' && c <= 'z' then "Key" + string (char (int c - 32))
        elif c >= 'A' && c <= 'Z' then "Key" + key
        elif c >= '0' && c <= '9' then "Digit" + key
        else ""
    | _ -> ""

/// An input event the host fires at a node (its details: type, bubbles, cancelable, relatedTarget,
/// the pointer position and button, or the key and modifiers): UI events are composed, and see
/// the window as their view.
let dispatchInput (node: DomNode) (details: JsValue) : bool =
    let eventType = JsInterop.toString (JsInterop.get details "type")
    let iface = interfaceFor eventType
    // Plain scroll and change events do not cross a shadow boundary.
    if eventType <> "scroll" && eventType <> "change" then
        JsInterop.set details "composed" (JsInterop.ofBoolean true)
        JsInterop.set details "view" (world ()).Realm.Global
    if iface = "KeyboardEvent" then
        let key = JsInterop.toString (JsInterop.get details "key")
        let existingCode = JsInterop.get details "code"
        if Binding.isUndefined existingCode || JsInterop.toString existingCode = "" then
            let phys = physicalCode key
            if phys <> "" then JsInterop.set details "code" (JsInterop.ofString phys)
        let code =
            if eventType <> "keypress" then keyCode key
            elif key = "Enter" then 13
            elif key.Length = 2 then
                0x10000 + ((int key.[0] - 0xD800) <<< 10) + int key.[1] - 0xDC00
            elif key.Length = 1 then int key.[0]
            else 0
        if eventType = "keypress" then JsInterop.set details "charCode" (JsInterop.ofInt code)
        JsInterop.set details "keyCode" (JsInterop.ofInt code)
        JsInterop.set details "which" (JsInterop.ofInt code)
    elif iface = "MouseEvent" || iface = "PointerEvent" then
        let button = JsInterop.get details "button"
        if eventType = "mousedown" || eventType = "mouseup" || eventType = "click" || eventType = "pointerdown" || eventType = "pointerup" then
            JsInterop.set details "detail" (JsInterop.ofInt 1)
            if not (Binding.isUndefined button) then JsInterop.set details "which" (JsInterop.ofInt (JsInterop.toInt button + 1))
    let allowed = fire (Binding.ofNode node) eventType details None
    // Escape not canceled: the close watcher of the last modal dialog opened asks it to close.
    if allowed && eventType = "keydown" && JsInterop.toString (JsInterop.get details "key") = "Escape" then
        let dialogs =
            Forms.descendants (world ()).Ctx.Document
            |> List.filter (fun d ->
                isElementNamed d "dialog" && (getAttribute d "open").IsSome
                && (match tryNodeState d with Some st -> st.Modal | None -> false))
        match List.tryLast dialogs with
        | Some d -> requestCloseDialog d None
        | None -> ()
    allowed

/// A lifecycle event the host fires (DOMContentLoaded, load, readystatechange, a resource's load
/// or error, a media event, popstate, ...). The window's load event has the document as its
/// target (HTML "legacy target override").
let dispatchLifecycle (target: JsValue) (eventType: string) (bubbles: bool) =
    let w = world ()
    let nav = w.NavigationTimingEntry
    let hasNav = isObject nav
    let stamp () =
        let t = now ()
        if t <= 0.0 then 0.1 else t
    if hasNav && eventType = "DOMContentLoaded" then
        let t = stamp ()
        if JsInterop.toNumber (JsInterop.get nav "domInteractive") <= 0.0 then
            JsInterop.set nav "domInteractive" (JsInterop.ofNumber t)
        JsInterop.set nav "domContentLoadedEventStart" (JsInterop.ofNumber t)
    elif hasNav && eventType = "load" && isWindow target then
        let t = max (JsInterop.toNumber (JsInterop.get nav "domContentLoadedEventEnd")) (stamp ())
        JsInterop.set nav "domComplete" (JsInterop.ofNumber t)
        JsInterop.set nav "loadEventStart" (JsInterop.ofNumber t)
    let init = JsInterop.newObject ()
    JsInterop.set init "bubbles" (JsInterop.ofBoolean bubbles)
    let targetOverride =
        if eventType = "load" && isWindow target then Some (Binding.ofNode w.Ctx.Document) else None
    fire target eventType init targetOverride |> ignore
    if hasNav && eventType = "DOMContentLoaded" then
        let tEnd = max (JsInterop.toNumber (JsInterop.get nav "domContentLoadedEventStart")) (stamp ())
        JsInterop.set nav "domContentLoadedEventEnd" (JsInterop.ofNumber tEnd)
    elif hasNav && eventType = "load" && isWindow target then
        let tEnd = max (JsInterop.toNumber (JsInterop.get nav "loadEventStart")) (stamp ())
        JsInterop.set nav "loadEventEnd" (JsInterop.ofNumber tEnd)
        JsInterop.set nav "duration" (JsInterop.ofNumber tEnd)

/// console.error(error); an exception it throws is dropped.
let consoleError (error: JsValue) =
    let w = world ()
    let console = JsInterop.get w.Realm.Global "console"
    if isObject console then
        let errorFn = JsInterop.get console "error"
        if JsInterop.isCallable errorFn then
            let args = JsInterop.newArray 1
            JsInterop.setIndex args 0 error
            JsInterop.invokeCatching errorFn console args w.Swallow |> ignore

/// Where an error was made, from the first frame of its `stack` ("    at f (url:line:col)" or
/// "    at url:line:col", as the engine writes it): (url, line, column).
let private errorPosition (error: JsValue) : (string * int * int) option =
    if JsInterop.valueKind error <> 7 then None
    else
        let stack = JsInterop.get error "stack"
        if JsInterop.valueKind stack <> 5 then None
        else
            let text = JsInterop.toString stack
            // The first frame line: after the first "\n    at ".
            let mutable start = -1
            let mutable i = 0
            while start < 0 && i + 8 <= text.Length do
                if text.[i] = '\n' && text.[i + 1] = ' ' && text.[i + 2] = ' ' && text.[i + 3] = ' ' && text.[i + 4] = ' '
                   && text.[i + 5] = 'a' && text.[i + 6] = 't' && text.[i + 7] = ' ' then start <- i + 8
                i <- i + 1
            if start < 0 then None
            else
                let mutable stop = start
                while stop < text.Length && text.[stop] <> '\n' do stop <- stop + 1
                // "name (place)" or "place"; place is url:line:column, the url possibly holding colons.
                let mutable first = start
                let mutable last = stop
                if last > first && text.[last - 1] = ')' then
                    let mutable p = last - 1
                    while p > first && text.[p] <> '(' do p <- p - 1
                    if text.[p] = '(' then
                        first <- p + 1
                        last <- last - 1
                let mutable lastColon = last - 1
                while lastColon > first && text.[lastColon] <> ':' do lastColon <- lastColon - 1
                let mutable beforeColon = lastColon - 1
                while beforeColon > first && text.[beforeColon] <> ':' do beforeColon <- beforeColon - 1
                let number (from: int) (until: int) =
                    let mutable value = 0
                    let mutable ok = until > from
                    for k in from .. until - 1 do
                        let c = text.[k]
                        if c >= '0' && c <= '9' then value <- value * 10 + (int c - int '0') else ok <- false
                    if ok then Some value else None
                if beforeColon <= first || text.[beforeColon] <> ':' || text.[lastColon] <> ':' then None
                else
                    match number (beforeColon + 1) lastColon, number (lastColon + 1) last with
                    | Some l, Some c -> Some (text.Substring(first, beforeColon - first), l, c)
                    | _ -> None

/// "Report an exception" (HTML §8.1.4.6): an ErrorEvent at the window with the error's
/// message, the script's URL and position (0 when not known) and the error; window.onerror
/// gets them as its five arguments and cancels the event by returning true. Not canceled, the
/// error goes to the console (World.ReportToConsole). An exception in an error handler is not
/// reported to the handlers again. True when the event was not canceled.
let reportException (error: JsValue) (filename: string) (lineno: int) (colno: int) : bool =
    let w = world ()
    if w.ReportingError then
        w.ReportToConsole error filename
        true
    else
        w.ReportingError <- true
        try
            let message =
                if JsInterop.valueKind error = 9 then "Uncaught Symbol"
                else "Uncaught " + JsInterop.toString error
            let init = JsInterop.newObject ()
            JsInterop.set init "cancelable" (JsInterop.ofBoolean true)
            JsInterop.set init "message" (JsInterop.ofString message)
            // A script's error with no position given (0): where in that script the error was
            // made, from the first frame of its stack (errorPosition). reportError has no
            // script location ("", 0, 0).
            let lineno, colno =
                if lineno <> 0 || filename = "" then lineno, colno
                else
                    match errorPosition error with
                    | Some (url, line, column) when url = filename -> line, column
                    | _ -> lineno, colno
            JsInterop.set init "filename" (JsInterop.ofString filename)
            JsInterop.set init "lineno" (JsInterop.ofInt lineno)
            JsInterop.set init "colno" (JsInterop.ofInt colno)
            JsInterop.set init "error" error
            let event = construct "ErrorEvent" "error" init
            event.Trusted <- true
            let notCanceled = dispatch event (ObjectTarget w.Window)
            if notCanceled then w.ReportToConsole error filename
            notCanceled
        finally w.ReportingError <- false

/// "Report an exception" for an error with no known script location (window.reportError, a
/// callback's exception).
let reportError (error: JsValue) = reportException error "" 0 0 |> ignore

let reportResizeLoopError () =
    let w = world ()
    let message = JsInterop.ofString "ResizeObserver loop completed with undelivered notifications."
    let init = JsInterop.newObject ()
    JsInterop.set init "cancelable" (JsInterop.ofBoolean true)
    JsInterop.set init "message" message
    let event = construct "ErrorEvent" "error" init
    event.Trusted <- true
    if dispatch event (ObjectTarget w.Window) then w.ReportToConsole message ""

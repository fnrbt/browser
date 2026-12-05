/// Mutation observers (DOM §4.3): registration, queueing records, the mutation observer
/// microtask. Records come from two places: the tree algorithms (engine/dom/Tree.fs) queue the
/// records the specification asks for, and every other mutation of the tree (the parser,
/// innerHTML, members still in the QuoteLang surface) reaches `fromPrimitive` through the
/// tree's mutation hook. While an algorithm runs with records suppressed, the hook queues none.
module Browser.DomBindings.Observers

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let private newRecord (kind: string) (target: DomNode) (name: string option) (ns: string option) (oldValue: string option)
                      (added: DomNode list) (removed: DomNode list) (previous: DomNode option) (next: DomNode option) =
    let record =
        { Type = kind; Target = target; Added = added; Removed = removed; Previous = previous; Next = next
          AttributeName = name; AttributeNamespace = ns; OldValue = oldValue; AddedList = None; RemovedList = None }
    Binding.setPrototype (world ()).Realm (JsInterop.ofShared record) (prototypeNamed "MutationRecord")
    record

let rec private notify () =
    let w = world ()
    w.MutationMicrotaskQueued <- false
    let observers = w.MutationObservers
    for observer in observers do
        let records = List.rev observer.Records
        observer.Records <- []
        for node in observer.TransientNodes do
            match tryNodeState node with
            | Some state ->
                state.Observers <-
                    state.Observers |> List.filter (fun r -> not (r.Source.IsSome && obj.ReferenceEquals(r.Observer, observer)))
            | None -> ()
        observer.TransientNodes <- []
        if not records.IsEmpty then
            let array = JsInterop.newArray records.Length
            records |> List.iteri (fun i r -> JsInterop.setIndex array i (JsInterop.ofShared r))
            let self = JsInterop.ofShared observer
            callReporting observer.Callback self [ array; self ] |> ignore
    w.MutationObservers <-
        w.MutationObservers |> List.filter (fun o -> not o.Nodes.IsEmpty || not o.Records.IsEmpty)

/// "Queue a mutation observer microtask".
let private queueMicrotask () =
    let w = world ()
    if not w.MutationMicrotaskQueued then
        w.MutationMicrotaskQueued <- true
        let args = JsInterop.newArray 1
        JsInterop.setIndex args 0 w.NotifyTask
        JsInterop.invoke (JsInterop.get w.Realm.Global "queueMicrotask") w.Realm.Global args |> ignore

let createNotifyTask () =
    JsInterop.export0 "notifyMutationObservers" 0 (fun _ _ ->
        notify ()
        JsInterop.undefined ())

/// "Queue a mutation record" of `kind` for `target`.
let queueRecord (kind: string) (target: DomNode) (name: string option) (ns: string option) (oldValue: string option)
                (added: DomNode list) (removed: DomNode list) (previous: DomNode option) (next: DomNode option) =
    let w = world ()
    if not w.MutationObservers.IsEmpty then
        // The interested observers, first met first, each with the old value it is given.
        let mutable interested: (MutationObserverState * string option) list = []
        let mutable node = Some target
        while node.IsSome do
            let n = node.Value
            match tryNodeState n with
            | Some state when not state.Observers.IsEmpty ->
                for r in state.Observers do
                    let applies =
                        (obj.ReferenceEquals(n, target) || r.Subtree)
                        && (if kind = "attributes" then
                                r.Attributes
                                && (match r.AttributeFilter with
                                    | Some filter -> ns.IsNone && List.contains name.Value filter
                                    | None -> true)
                            elif kind = "characterData" then r.CharacterData
                            else r.ChildList)
                    if applies then
                        let wantsOld =
                            (kind = "attributes" && r.AttributeOldValue) || (kind = "characterData" && r.CharacterDataOldValue)
                        let known = interested |> List.exists (fun (o, _) -> obj.ReferenceEquals(o, r.Observer))
                        if not known then
                            interested <- (r.Observer, (if wantsOld then oldValue else None)) :: interested
                        elif wantsOld then
                            interested <-
                                interested |> List.map (fun (o, v) -> if obj.ReferenceEquals(o, r.Observer) then (o, oldValue) else (o, v))
            | _ -> ()
            node <- treeParent n
        if not interested.IsEmpty then
            for observer, old in List.rev interested do
                let record = newRecord kind target name ns old added removed previous next
                observer.Records <- record :: observer.Records
            queueMicrotask ()

/// "Queue a tree mutation record".
let queueTreeRecord (target: DomNode) (added: DomNode list) (removed: DomNode list) (previous: DomNode option) (next: DomNode option) =
    if not (added.IsEmpty && removed.IsEmpty) then
        queueRecord "childList" target None None None added removed previous next

/// The namespace and local name of an attribute, by qualified name.
let attributeIdentity (element: DomNode) (qualified: string) : string * string option =
    match tryNodeState element with
    | Some state ->
        match state.AttributeNames |> List.tryFind (fun a -> a.Qualified = qualified) with
        | Some a -> a.Local, a.Namespace
        | None -> qualified, None
    | None -> qualified, None

/// A mutation of the tree's own primitives (MutableDom's record hook).
let fromPrimitive (kind: string) (target: DomNode) (attr: string option) (oldValue: string option)
                  (added: DomNode list) (removed: DomNode list) (previous: DomNode option) (next: DomNode option) =
    let w = world ()
    if w.Suppress = 0 && not w.MutationObservers.IsEmpty then
        match attr with
        | Some qualified ->
            let local, ns = attributeIdentity target qualified
            queueRecord kind target (Some local) ns oldValue added removed previous next
        | None -> queueRecord kind target None None oldValue added removed previous next

/// The removing steps' part (DOM §4.2.3 "remove", step 15): every subtree observer of the old
/// parent's inclusive ancestors gets a transient registration on the removed node.
let addTransientObservers (parent: DomNode) (removed: DomNode list) =
    let w = world ()
    if not w.MutationObservers.IsEmpty then
        let mutable ancestor = Some parent
        while ancestor.IsSome do
            let a = ancestor.Value
            match tryNodeState a with
            | Some state ->
                for r in state.Observers do
                    if r.Subtree then
                        for node in removed do
                            let target = nodeState node
                            target.Observers <-
                                target.Observers @ [ { r with Source = Some r } ]
                            if not (List.exists (fun n -> obj.ReferenceEquals(n, node)) r.Observer.TransientNodes) then
                                r.Observer.TransientNodes <- node :: r.Observer.TransientNodes
            | None -> ()
            ancestor <- treeParent a

// ---- MutationObserver members ----------------------------------------------------------------

let create (callback: JsValue) : MutationObserverState =
    let w = world ()
    w.NextObserver <- w.NextObserver + 1
    let observer = { Callback = callback; Sequence = w.NextObserver; Nodes = []; TransientNodes = []; Records = [] }
    Binding.setPrototype w.Realm (JsInterop.ofShared observer) (prototypeNamed "MutationObserver")
    observer

let private remember (observer: MutationObserverState) =
    let w = world ()
    if not (List.exists (fun o -> obj.ReferenceEquals(o, observer)) w.MutationObservers) then
        let before, after = w.MutationObservers |> List.partition (fun o -> o.Sequence < observer.Sequence)
        w.MutationObservers <- before @ (observer :: after)

let private optionMember (options: JsValue) (name: string) =
    if JsInterop.isNullOrUndefined options then JsInterop.undefined () else JsInterop.get options name

/// A sequence<DOMString> argument: an array or an array-like (iterables other than arrays are
/// not converted).
let stringSequence (value: JsValue) : string list =
    let count = JsInterop.toInt (JsInterop.get value "length")
    let mutable result = []
    let mutable i = count - 1
    while i >= 0 do
        result <- JsInterop.toString (JsInterop.getIndex value i) :: result
        i <- i - 1
    result

/// observe(target, options) (DOM §4.3.1).
let observe (observer: MutationObserverState) (target: DomNode) (options: JsValue) =
    if not (JsInterop.isNullOrUndefined options) && JsInterop.valueKind options < 6 then
        Binding.typeError<unit> "Failed to execute 'observe' on 'MutationObserver': The provided value is not of type 'MutationObserverInit'."
    let present name = not (Binding.isUndefined (optionMember options name))
    let flag name = JsInterop.toBoolean (optionMember options name)
    let childList = flag "childList"
    let mutable attributes = flag "attributes"
    let mutable characterData = flag "characterData"
    let subtree = flag "subtree"
    let attributeOldValue = flag "attributeOldValue"
    let characterDataOldValue = flag "characterDataOldValue"
    let filter = if present "attributeFilter" then Some (stringSequence (optionMember options "attributeFilter")) else None
    if (present "attributeOldValue" || filter.IsSome) && not (present "attributes") then attributes <- true
    if present "characterDataOldValue" && not (present "characterData") then characterData <- true
    let fail message =
        Binding.typeError<unit> ("Failed to execute 'observe' on 'MutationObserver': " + message)
    if not (childList || attributes || characterData) then
        fail "The options object must set at least one of 'attributes', 'characterData', or 'childList' to true."
    if attributeOldValue && not attributes then
        fail "The options object may only set 'attributeOldValue' to true when 'attributes' is true or not present."
    if filter.IsSome && not attributes then
        fail "The options object may only set 'attributeFilter' when 'attributes' is true or not present."
    if characterDataOldValue && not characterData then
        fail "The options object may only set 'characterDataOldValue' to true when 'characterData' is true or not present."
    let state = nodeState target
    match state.Observers |> List.tryFind (fun r -> r.Source.IsNone && obj.ReferenceEquals(r.Observer, observer)) with
    | Some existing ->
        for node in observer.TransientNodes do
            match tryNodeState node with
            | Some s ->
                s.Observers <- s.Observers |> List.filter (fun r ->
                    match r.Source with
                    | Some source -> not (obj.ReferenceEquals(source, existing))
                    | None -> true)
            | None -> ()
        existing.ChildList <- childList
        existing.Attributes <- attributes
        existing.CharacterData <- characterData
        existing.Subtree <- subtree
        existing.AttributeOldValue <- attributeOldValue
        existing.CharacterDataOldValue <- characterDataOldValue
        existing.AttributeFilter <- filter
    | None ->
        state.Observers <-
            state.Observers @ [ { Observer = observer; ChildList = childList; Attributes = attributes
                                  CharacterData = characterData; Subtree = subtree
                                  AttributeOldValue = attributeOldValue; CharacterDataOldValue = characterDataOldValue
                                  AttributeFilter = filter; Source = None } ]
        observer.Nodes <- target :: observer.Nodes
    remember observer

let disconnect (observer: MutationObserverState) =
    for node in observer.Nodes @ observer.TransientNodes do
        match tryNodeState node with
        | Some state -> state.Observers <- state.Observers |> List.filter (fun r -> not (obj.ReferenceEquals(r.Observer, observer)))
        | None -> ()
    observer.Nodes <- []
    observer.TransientNodes <- []
    observer.Records <- []

let takeRecords (observer: MutationObserverState) : JsValue =
    let records = List.rev observer.Records
    observer.Records <- []
    let array = JsInterop.newArray records.Length
    records |> List.iteri (fun i r -> JsInterop.setIndex array i (JsInterop.ofShared r))
    array

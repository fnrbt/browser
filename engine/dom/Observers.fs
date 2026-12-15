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

/// Resize Observer §3.4, sampled at the render update rather than a DOM mutation.
module Resize =
    let private observer value = Binding.receiverOf "ResizeObserver" JsInterop.tryShared<ResizeObserverState> value
    let private entry value = Binding.receiverOf "ResizeObserverEntry" JsInterop.tryShared<ResizeObserverEntryState> value
    let private size value = Binding.receiverOf "ResizeObserverSize" JsInterop.tryShared<ResizeObserverSizeState> value
    let private rectState value = Binding.receiverOf "DOMRectReadOnly" JsInterop.tryShared<DomRectReadOnlyState> value
    let private rect value = (rectState value).Rect

    let private removeTarget (self: ResizeObserverState) (node: DomNode) =
        self.Targets <- self.Targets |> List.filter (fun target -> not (obj.ReferenceEquals(target.Node, node)))

    let private forgetEmpty (self: ResizeObserverState) =
        let w = world ()
        if self.Targets.IsEmpty then
            w.ResizeObservers <- w.ResizeObservers |> List.filter (fun state -> not (obj.ReferenceEquals(state, self)))
        w.ResizeSample <- None

    let private newRect (realm: Binding.Realm) bounds =
        let value = JsInterop.ofShared ({ Rect = bounds }: DomRectReadOnlyState)
        Binding.setPrototype realm value (Binding.prototypeOf realm "DOMRectReadOnly")
        value

    let private installRect (realm: Binding.Realm) =
        let create x y width height =
            newRect realm { x = x; y = y; width = width; height = height }
        let number value = if Binding.isUndefined value then 0.0 else JsInterop.toNumber value
        let prototype =
            Binding.defineInterface realm "DOMRectReadOnly" None 0
                (Some (fun this args ->
                    create (number (Binding.arg args 0)) (number (Binding.arg args 1))
                        (number (Binding.arg args 2)) (number (Binding.arg args 3))
                    |> Binding.constructed realm this))
        let members: (string * (DamageTracker.Rect -> float)) list =
            [ "x", fun b -> b.x
              "y", fun b -> b.y
              "width", fun b -> b.width
              "height", fun b -> b.height
              "top", fun b -> min b.y (b.y + b.height)
              "right", fun b -> max b.x (b.x + b.width)
              "bottom", fun b -> max b.y (b.y + b.height)
              "left", fun b -> min b.x (b.x + b.width) ]
        for name, read in members do
            Binding.attribute realm prototype name (fun self -> JsInterop.ofNumber (read (rect self))) None
        Binding.operation0 realm prototype "toJSON" 0 (fun self _ ->
            let bounds = rect self
            let result = JsInterop.newObject ()
            for name, read in members do JsInterop.set result name (JsInterop.ofNumber (read bounds))
            result)
        Binding.operation1 realm (JsInterop.get prototype "constructor") "fromRect" 0 (fun _ _ input ->
            let init = Binding.dictionary "DOMRectReadOnly" input
            let read name = number (Binding.dictionaryValue init name)
            create (read "x") (read "y") (read "width") (read "height"))
        let createMutable x y width height =
            let value = JsInterop.ofShared ({ Rect = { x = x; y = y; width = width; height = height } }: DomRectReadOnlyState)
            Binding.setPrototype realm value (Binding.prototypeOf realm "DOMRect")
            value
        let rectProto =
            Binding.defineInterface realm "DOMRect" (Some "DOMRectReadOnly") 0
                (Some (fun this args ->
                    createMutable (number (Binding.arg args 0)) (number (Binding.arg args 1))
                        (number (Binding.arg args 2)) (number (Binding.arg args 3))
                    |> Binding.constructed realm this))
        let mutableMembers: (string * (DamageTracker.Rect -> float) * (DamageTracker.Rect -> float -> DamageTracker.Rect)) list =
            [ "x", (fun b -> b.x), (fun b v -> { b with x = v })
              "y", (fun b -> b.y), (fun b v -> { b with y = v })
              "width", (fun b -> b.width), (fun b v -> { b with width = v })
              "height", (fun b -> b.height), (fun b v -> { b with height = v }) ]
        for name, read, write in mutableMembers do
            Binding.attribute realm rectProto name
                (fun self -> JsInterop.ofNumber (read (rect self)))
                (Some (fun self v ->
                    let st = rectState self
                    st.Rect <- write st.Rect (JsInterop.toNumber v)))
        Binding.operation1 realm (JsInterop.get rectProto "constructor") "fromRect" 0 (fun _ _ input ->
            let init = Binding.dictionary "DOMRect" input
            let read name = number (Binding.dictionaryValue init name)
            createMutable (read "x") (read "y") (read "width") (read "height"))

    let install (realm: Binding.Realm) =
        // The rendering update must retry skipped observations without blocking the
        // current frame or letting page replacements of requestAnimationFrame interfere.
        let w = world ()
        let request = JsInterop.get realm.Global "requestAnimationFrame"
        let mutable queued = false
        let wake = JsInterop.export0 "resizeObserverFrame" 0 (fun _ _ ->
            queued <- false
            JsInterop.undefined ())
        w.RequestResizeFrame <- fun () ->
            if not queued then
                queued <- true
                Binding.callWith request realm.Global [wake] |> ignore
        installRect realm
        let sizePrototype = Binding.defineInterface realm "ResizeObserverSize" None 0 None
        Binding.attribute realm sizePrototype "inlineSize" (fun self -> JsInterop.ofNumber (size self).Inline) None
        Binding.attribute realm sizePrototype "blockSize" (fun self -> JsInterop.ofNumber (size self).Block) None
        let entryPrototype = Binding.defineInterface realm "ResizeObserverEntry" None 0 None
        Binding.attribute realm entryPrototype "target" (fun self -> JsInterop.ofShared (entry self).Target) None
        Binding.attribute realm entryPrototype "contentRect" (fun self -> (entry self).Rect) None
        Binding.attribute realm entryPrototype "contentBoxSize" (fun self -> (entry self).ContentSize) None
        Binding.attribute realm entryPrototype "borderBoxSize" (fun self -> (entry self).BorderSize) None
        Binding.attribute realm entryPrototype "devicePixelContentBoxSize" (fun self -> (entry self).DeviceSize) None
        let prototype =
            Binding.defineInterface realm "ResizeObserver" None 1
                (Some (fun this args ->
                    let callback = Binding.arg args 0
                    if not (JsInterop.isCallable callback) then
                        Binding.typeError<JsValue> "Failed to construct 'ResizeObserver': The callback must be a function."
                    else
                        let w = world ()
                        let state = { Callback = callback; Sequence = w.NextResizeObserver; Targets = [] }
                        w.NextResizeObserver <- w.NextResizeObserver + 1
                        Binding.constructed realm this (JsInterop.ofShared state)))
        let element = Binding.toNode "Element" (fun node -> nodeKind node = 1)
        Binding.operation2 realm prototype "observe" 1 (fun self argc target options ->
            let state = observer self
            Binding.requireArgumentCount "ResizeObserver" "observe" 1 argc
            let node = element target
            let init = Binding.dictionary "ResizeObserver" options
            let kind = Binding.dictionaryValue init "box"
            let box =
                match (if Binding.isUndefined kind then "content-box" else Binding.toDOMString kind) with
                | "content-box" -> ContentBox
                | "border-box" -> BorderBox
                | "device-pixel-content-box" -> DevicePixelContentBox
                | _ -> Binding.typeError<ResizeBoxOption> "Invalid ResizeObserver box option."
            let w = world ()
            if state.Targets.IsEmpty then
                let before, after = w.ResizeObservers |> List.partition (fun other -> other.Sequence < state.Sequence)
                w.ResizeObservers <- before @ (state :: after)
            removeTarget state node
            state.Targets <- state.Targets @ [{ Node = node; Box = box; LastReported = -1.0, -1.0 }]
            w.ResizeSample <- None
            JsInterop.undefined ())
        Binding.operation1 realm prototype "unobserve" 1 (fun self argc target ->
            let state = observer self
            Binding.requireArgumentCount "ResizeObserver" "unobserve" 1 argc
            removeTarget state (element target)
            forgetEmpty state
            JsInterop.undefined ())
        Binding.operation0 realm prototype "disconnect" 0 (fun self _ ->
            let state = observer self
            state.Targets <- []
            forgetEmpty state
            JsInterop.undefined ())

    let private emptyBox: VmDocument.ResizeBox =
        { Content = { x = 0.0; y = 0.0; width = 0.0; height = 0.0 }
          BorderWidth = 0.0; BorderHeight = 0.0; Vertical = false }

    let private dimensions scale kind (box: VmDocument.ResizeBox) =
        let width, height =
            match kind with
            | ContentBox -> box.Content.width, box.Content.height
            | BorderBox -> box.BorderWidth, box.BorderHeight
            | DevicePixelContentBox ->
                floor (box.Content.width * scale + 0.5), floor (box.Content.height * scale + 0.5)
        if box.Vertical then height, width else width, height

    let private newEntry (realm: Binding.Realm) scale (target: DomNode) bounds =
        let boxSize kind =
            let inlineSize, blockSize = dimensions scale kind bounds
            let size = JsInterop.ofShared ({ Inline = inlineSize; Block = blockSize }: ResizeObserverSizeState)
            Binding.setPrototype realm size (Binding.prototypeOf realm "ResizeObserverSize")
            let one = JsInterop.newArray 1
            JsInterop.setIndex one 0 size
            Binding.callMethod realm.ObjectCtor "freeze" [one]
        let state =
            { Target = target; Rect = newRect realm bounds.Content
              ContentSize = boxSize ContentBox; BorderSize = boxSize BorderBox; DeviceSize = boxSize DevicePixelContentBox }
        let result = JsInterop.ofShared state
        Binding.setPrototype realm result (Binding.prototypeOf realm "ResizeObserverEntry")
        result

    let private depth (node: DomNode) =
        let mutable parent = node.parent
        let mutable count = 1
        while parent.IsSome do
            count <- count + 1
            parent <- parent.Value.parent
        count

    /// Return true if another frame must try changes that couldn't be delivered
    /// at a greater depth during this rendering update.
    let sample (layout: unit -> IncrementalLayout.MLayoutBox) (doc: VmDocument.Document) =
        let w = world ()
        let mutable deliveredDepth = 0
        let mutable skipped = false
        let mutable gathering = not w.ResizeObservers.IsEmpty
        while gathering do
            let root = layout ()
            let scale = doc.LastScale
            gathering <- false
            let alreadySampled =
                match w.ResizeSample with
                | Some (previous, oldScale) -> obj.ReferenceEquals(root, previous) && scale = oldScale
                | None -> false
            if not alreadySampled then
                w.ResizeSample <- Some (root, scale)
                let mutable ids = Set.empty
                for state in w.ResizeObservers do
                    for target in state.Targets do
                        if isConnected target.Node then ids <- Set.add target.Node.id ids
                let boxes = VmDocument.resizeBoxes doc root ids
                let mutable batches = []
                skipped <- false
                for state in w.ResizeObservers do
                    let mutable active = []
                    for target in state.Targets do
                        let bounds = Map.tryFind target.Node.id boxes |> Option.defaultValue emptyBox
                        if dimensions scale target.Box bounds <> target.LastReported then
                            let d = depth target.Node
                            if d > deliveredDepth then active <- (target, bounds, d) :: active
                            else skipped <- true
                    if not active.IsEmpty then batches <- (state, List.rev active) :: batches
                let mutable shallowest = System.Int32.MaxValue
                for state, active in List.rev batches do
                    // An earlier observer can disconnect or replace observations in this batch.
                    let live =
                        active |> List.filter (fun (target, _, _) ->
                            state.Targets |> List.exists (fun current -> obj.ReferenceEquals(target, current)))
                    if not live.IsEmpty then
                        let values = JsInterop.newArray live.Length
                        live |> List.iteri (fun i (target, bounds, d) ->
                            target.LastReported <- dimensions scale target.Box bounds
                            shallowest <- min shallowest d
                            JsInterop.setIndex values i (newEntry w.Realm scale target.Node bounds))
                        let self = JsInterop.ofShared state
                        callReporting state.Callback self [values; self] |> ignore
                        w.MicrotaskCheckpoint ()
                gathering <- shallowest <> System.Int32.MaxValue && not w.ResizeObservers.IsEmpty
                deliveredDepth <- shallowest
        if skipped then w.ResizeSample <- None
        skipped

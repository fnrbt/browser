# Event System Implementation Plan

## Summary of Challenges & Solutions

### 1. Type-Safe Heterogeneous Storage

**Problem:** Need to store `MouseEvent -> unit` and `KeyboardEvent -> unit` in same map.

**Solution:** Use `obj` internally with phantom types for API safety.

```fsharp
// Public API (type-safe)
type EventType<'T> = private EventType of string

// Internal storage (uses obj)
type internal StoredHandler = {
    Id: ListenerId
    EventType: string
    Handler: obj  // Boxed 'T -> unit
}

// Type-safe wrappers
let addEventListener<'T> (node: DomNode) (EventType eventName) (handler: 'T -> unit) =
    let stored = {
        Id = allocateId()
        EventType = eventName
        Handler = box handler  // Box to obj
    }
    addToStorage node.id stored

let dispatch<'T> (node: DomNode) (EventType eventName) (payload: 'T) =
    let stored = getFromStorage node.id eventName
    for s in stored do
        let handler = s.Handler :?> ('T -> unit)  // Unbox (safe because of phantom type)
        handler payload
```

**Accept:** Unsafe cast internally, but encapsulated. API prevents misuse.

### 2. Iteration During Mutation

**Problem:** Handler can remove listeners while we're iterating.

**Solution:** Snapshot handler IDs, check validity before each call.

```fsharp
let dispatchOnNode (nodeId: NodeId) (eventType: string) (payload: obj) =
    // Snapshot handler IDs (not handlers themselves)
    let handlerIds = getHandlerIds nodeId eventType

    for id in handlerIds do
        // Check if still valid before calling
        match tryGetHandler nodeId eventType id with
        | Some handler ->
            handler payload
        | None -> ()  // Was removed during dispatch, skip
```

**Handles all cases:**
- Handler removes itself ✓
- Handler removes next handler ✓
- Handler adds new handler ✓

### 3. Mutable Event State

**Problem:** Need shared mutable state for `stopPropagation()` / `preventDefault()`.

**Solution:** Use ref cells in event object.

```fsharp
type MouseEvent = {
    Target: DomNode
    CurrentTarget: DomNode
    ClientX: float
    ClientY: float
    PropagationStopped: bool ref  // Mutable
    DefaultPrevented: bool ref    // Mutable
}

let stopPropagation (evt: MouseEvent) =
    evt.PropagationStopped := true

let rec bubble (node: DomNode) (evt: MouseEvent) =
    // Dispatch on this node
    let handlers = getHandlers node.id
    for handler in handlers do
        if not !evt.PropagationStopped then
            handler evt

    // Bubble to parent
    if not !evt.PropagationStopped then
        match node.parent with
        | Some parent -> bubble parent evt
        | None -> ()
```

**Accept:** Event objects are mutable, but ephemeral (created → dispatched → GC'd).

### 4. Memory Management

**Problem:** Detached nodes leak their event listeners.

**Solution:** Eager cleanup on node removal.

```fsharp
let rec removeAllListeners (node: DomNode) =
    listeners <- Map.remove node.id listeners
    for child in node.children do
        removeAllListeners child

let removeChild (parent: DomNode) (child: DomNode) =
    parent.children <- parent.children |> List.filter (fun c -> c.id <> child.id)
    child.parent <- None

    // Clean up listeners immediately
    removeAllListeners child

    markDirty parent
```

**Later optimization:** Only walk subtree if node has `HasListeners` flag set.

## Complete Implementation Sketch

### Events.fs (Core Module)

```fsharp
module Browser.Events

// ═══════════════════════════════════════════════════════
// Public API (Type-Safe)
// ═══════════════════════════════════════════════════════

/// Phantom type for event types
type EventType<'T> = private EventType of string

type ListenerId = int

// Event payloads (immutable except for control flags)
type MouseEvent = {
    Target: DomNode
    CurrentTarget: DomNode
    ClientX: float
    ClientY: float
    Button: int
    PropagationStopped: bool ref
    DefaultPrevented: bool ref
}

type KeyboardEvent = {
    Target: DomNode
    CurrentTarget: DomNode
    Key: string
    CtrlKey: bool
    PropagationStopped: bool ref
    DefaultPrevented: bool ref
}

// Standard event types
module EventTypes =
    let click: EventType<MouseEvent> = EventType "click"
    let keypress: EventType<KeyboardEvent> = EventType "keypress"
    let custom<'T> name : EventType<'T> = EventType name

// Control functions
let stopPropagation (evt: 'T) =
    // Use reflection or interface to access PropagationStopped
    // Or pass as separate parameter
    ()

// ═══════════════════════════════════════════════════════
// Internal Storage (Uses obj)
// ═══════════════════════════════════════════════════════

type private StoredHandler = {
    Id: ListenerId
    EventType: string
    Handler: obj
}

let private mutable nextId = 1
let private mutable listeners: Map<NodeId * string, StoredHandler list> = Map.empty

let private allocateId() =
    let id = nextId
    nextId <- nextId + 1
    id

// ═══════════════════════════════════════════════════════
// Public Functions
// ═══════════════════════════════════════════════════════

let addEventListener<'T> (node: DomNode) (EventType eventName) (handler: 'T -> unit) : ListenerId =
    let id = allocateId()
    let stored = {
        Id = id
        EventType = eventName
        Handler = box handler
    }

    let key = (node.id, eventName)
    let existing = Map.tryFind key listeners |> Option.defaultValue []
    listeners <- Map.add key (stored :: existing) listeners

    id

let removeEventListener (node: DomNode) (listenerId: ListenerId) : unit =
    // Remove from all event types
    listeners <- listeners |> Map.map (fun _ handlers ->
        handlers |> List.filter (fun h -> h.Id <> listenerId)
    )

// Internal: Clean up all listeners for a node (called from MutableDom.removeChild)
let internal removeAllListenersForNode (nodeId: NodeId) : unit =
    listeners <- listeners |> Map.filter (fun (nid, _) _ -> nid <> nodeId)

let dispatchEvent<'T> (node: DomNode) (EventType eventName) (createPayload: DomNode -> 'T) : bool =
    // Create event payload
    let payload = createPayload node

    // Bubble phase
    let rec bubble (currentNode: DomNode) =
        let key = (currentNode.id, eventName)

        // Snapshot handler IDs
        let handlerIds =
            Map.tryFind key listeners
            |> Option.defaultValue []
            |> List.map (fun h -> h.Id)

        // Call handlers (checking validity)
        for id in handlerIds do
            // Check if still exists
            match Map.tryFind key listeners with
            | None -> ()
            | Some handlers ->
                match handlers |> List.tryFind (fun h -> h.Id = id) with
                | Some stored ->
                    let handler = stored.Handler :?> ('T -> unit)
                    handler payload
                | None -> ()

        // Bubble to parent
        // (Check propagation stopped via payload if needed)
        match currentNode.parent with
        | Some parent -> bubble parent
        | None -> ()

    bubble node

    // Return whether default was prevented
    // (Check via payload if needed)
    false
```

### Integration with MutableDom

```fsharp
// In MutableDom.fs

let removeChild (parent: DomNode) (child: DomNode) =
    parent.children <- parent.children |> List.filter (fun c -> c.id <> child.id)
    child.parent <- None

    // Clean up event listeners
    let rec cleanup node =
        Events.removeAllListenersForNode node.id
        for c in node.children do
            cleanup c

    cleanup child

    markDirty parent
```

### Integration with Scheduler

```fsharp
// In Scheduler.fs

// Events automatically run as tasks
let dispatchEventAsTask (scheduler: Scheduler) (node: DomNode) eventType payload =
    runTask scheduler (fun () ->
        Events.dispatchEvent node eventType payload |> ignore
    )
```

## Implementation Steps

### Phase 1: Basic Event System (4 hours)

1. Define event types (MouseEvent, KeyboardEvent)
2. Define EventType<'T> phantom type
3. Implement addEventListener/removeEventListener
4. Implement basic dispatch (no bubbling)
5. Test with simple handlers

### Phase 2: Bubbling (2 hours)

1. Implement bubble function
2. Add PropagationStopped to event payloads
3. Test bubbling behavior
4. Test stopPropagation

### Phase 3: Memory Management (1 hour)

1. Add removeAllListenersForNode to Events module
2. Call from MutableDom.removeChild
3. Test for memory leaks

### Phase 4: Integration (1 hour)

1. Wire events to Scheduler
2. Test combined mutation + events
3. Test event handlers calling DOM methods

**Total: ~8 hours**

## Testing Strategy

```fsharp
// test-events.fsx

// Test 1: Basic dispatch
let button = createElement factory "button" []
let mutable clicked = false
addEventListener button EventTypes.click (fun evt ->
    clicked <- true
)
dispatchEvent button EventTypes.click (fun node -> { ... })
assert clicked

// Test 2: Bubbling
let mutable parentCalled = false
let mutable childCalled = false
addEventListener parent EventTypes.click (fun _ -> parentCalled <- true)
addEventListener child EventTypes.click (fun _ -> childCalled <- true)
dispatchEvent child EventTypes.click (...)
assert (childCalled && parentCalled)

// Test 3: Stop propagation
addEventListener parent EventTypes.click (fun _ -> parentCalled <- true)
addEventListener child EventTypes.click (fun evt ->
    childCalled <- true
    stopPropagation evt
)
dispatchEvent child EventTypes.click (...)
assert (childCalled && not parentCalled)

// Test 4: Handler removes itself
let mutable count = 0
let id = addEventListener button EventTypes.click (fun _ ->
    count <- count + 1
    removeEventListener button id  // Remove self
)
dispatchEvent button EventTypes.click (...)
dispatchEvent button EventTypes.click (...)
assert (count = 1)  // Only fires once

// Test 5: Memory cleanup
let node = createElement factory "div" []
addEventListener node EventTypes.click (fun _ -> ())
appendChild parent node
assert (hasListeners node.id)
removeChild parent node
assert (not (hasListeners node.id))  // Cleaned up!
```

## Conclusion

**Implementation complexity:** Medium

**Main challenges:**
1. Type-safe storage → Use obj + phantom types
2. Iteration safety → Snapshot IDs + validity check
3. Mutable state → Accept ref cells in events
4. Memory → Eager cleanup on remove

**Pragmatic trade-offs:**
- Use unsafe casts internally (encapsulated)
- Use mutable refs in events (ephemeral)
- Walk subtree on removal (optimize later)

**Result:** Type-safe API, standard semantics, clean memory management.

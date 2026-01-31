# Event Storage Problem - Concrete Example

## The Situation

User registers multiple event types on the same node:

```fsharp
// User code (via JavaScript/Fable)
addEventListener button "click" clickHandler     // clickHandler: MouseEvent -> unit
addEventListener button "keypress" keypressHandler  // keypressHandler: KeyboardEvent -> unit
addEventListener button "input" inputHandler     // inputHandler: InputEvent -> unit
```

Now we need to store these handlers somewhere.

## The Problem

All three handlers have **different types**:
- `clickHandler: MouseEvent -> unit`
- `keypressHandler: KeyboardEvent -> unit`
- `inputHandler: InputEvent -> unit`

But they're all attached to the **same node** (same `NodeId`).

## Attempted Solution 1: Map<NodeId, Handler list>

```fsharp
// Try to store handlers per node
type Handler = ??? // What type goes here?

let listeners: Map<NodeId, Handler list> = Map.empty

// Try to add click handler
let addClickHandler nodeId (handler: MouseEvent -> unit) =
    let handler' = ??? // How to convert MouseEvent -> unit to Handler?
    listeners <- Map.add nodeId [handler'] listeners
```

**Problem:** What is the type of `Handler`? Can't be `'T -> unit` because we need different `'T` for each handler.

## Attempted Solution 2: Use `obj`

```fsharp
type StoredHandler = {
    EventType: string
    Handler: obj  // Erase the type!
}

let listeners: Map<NodeId, StoredHandler list> = Map.empty

// Add handlers (boxing)
let addClickHandler nodeId (handler: MouseEvent -> unit) =
    let stored = { EventType = "click"; Handler = box handler }
    listeners <- Map.add nodeId [stored] listeners

let addKeypressHandler nodeId (handler: KeyboardEvent -> unit) =
    let stored = { EventType = "keypress"; Handler = box handler }
    // Add to existing list...
```

Now they're all stored together. But when we dispatch:

```fsharp
// Dispatch click event
let dispatchClick nodeId (evt: MouseEvent) =
    let handlers = Map.find nodeId listeners
    let clickHandlers = handlers |> List.filter (fun h -> h.EventType = "click")

    for h in clickHandlers do
        // Need to unbox and cast!
        let handler = h.Handler :?> (MouseEvent -> unit)  // UNSAFE!
        handler evt
```

**Problem:** The cast `:?>` is UNSAFE. What if we accidentally cast to wrong type?

```fsharp
// Oops! Typo in event type string
let dispatchClick nodeId (evt: MouseEvent) =
    let handlers = Map.find nodeId listeners
    let clickHandlers = handlers |> List.filter (fun h -> h.EventType = "keypress") // WRONG!

    for h in clickHandlers do
        let handler = h.Handler :?> (MouseEvent -> unit)  // Runtime error!
        handler evt  // Boom! handler is actually KeyboardEvent -> unit
```

## Attempted Solution 3: Separate Maps Per Event Type

```fsharp
type ListenerStorage = {
    ClickHandlers: Map<NodeId, (MouseEvent -> unit) list>
    KeypressHandlers: Map<NodeId, (KeyboardEvent -> unit) list>
    InputHandlers: Map<NodeId, (InputEvent -> unit) list>
}

let storage = {
    ClickHandlers = Map.empty
    KeypressHandlers = Map.empty
    InputHandlers = Map.empty
}

// Add handlers (type-safe!)
let addClickHandler nodeId handler =
    storage.ClickHandlers <-
        storage.ClickHandlers.Add(nodeId, handler)

// Dispatch (type-safe!)
let dispatchClick nodeId evt =
    match Map.tryFind nodeId storage.ClickHandlers with
    | Some handlers ->
        for handler in handlers do
            handler evt  // Type-safe! evt is MouseEvent
    | None -> ()
```

**Problem:** Not extensible! How to add custom events?

```fsharp
// User wants custom event
addEventListener button "myCustomEvent" myHandler  // What type is myHandler?

// Where do we store it? Need to add a new field to ListenerStorage?
type ListenerStorage = {
    ClickHandlers: Map<NodeId, ...>
    KeypressHandlers: Map<NodeId, ...>
    MyCustomEventHandlers: Map<NodeId, ???> // Don't know the type!
}
```

Can't extend without recompiling!

## The Core Issue

We need a data structure that can store:
```
Map<NodeId, List of (different handler types)>
```

Where each handler has a type determined by its event type:
- "click" → `MouseEvent -> unit`
- "keypress" → `KeyboardEvent -> unit`
- "custom" → `CustomPayload -> unit`

But F#'s type system wants homogeneous collections:
- `List<MouseEvent -> unit>` ✓
- `List<KeyboardEvent -> unit>` ✓
- `List<(MouseEvent -> unit) OR (KeyboardEvent -> unit)>` ✗

## Possible Solutions

### Solution A: Use `obj` + accept unsafe cast

```fsharp
type StoredHandler = {
    EventType: string
    Handler: obj
}

// Store with box
let store (handler: 'T -> unit) eventType =
    { EventType = eventType; Handler = box handler }

// Retrieve with unsafe cast
let retrieve<'T> (stored: StoredHandler) : 'T -> unit =
    stored.Handler :?> ('T -> unit)  // UNSAFE but works if we're careful
```

**Accept:** Runtime errors if we mess up the string → type mapping.

### Solution B: Type-indexed map (complex)

```fsharp
// Use a GADT-style approach with witness types
type EventTypeWitness<'T> = class end

let clickWitness = EventTypeWitness<MouseEvent>()
let keypressWitness = EventTypeWitness<KeyboardEvent>()

// Map from (EventTypeWitness<'T>, NodeId) to ('T -> unit) list
// This is very complex and may not be expressible in F# easily
```

### Solution C: Phantom types + obj internally

```fsharp
// Public API is type-safe
type EventType<'T> = private EventType of string

// Internally we still use obj, but carefully
type internal StoredHandler = {
    EventType: string
    Handler: obj
}

// Helper to ensure type safety
let private storeHandler<'T> (EventType eventType) (handler: 'T -> unit) =
    { EventType = eventType; Handler = box handler }

let private retrieveHandlers<'T> nodeId (EventType eventType) : ('T -> unit) list =
    getStoredHandlers nodeId eventType
    |> List.map (fun stored -> stored.Handler :?> ('T -> unit))
```

**Trade-off:** Type-safe API, unsafe internally but encapsulated.

## Real-World Parallel

This is exactly what JavaScript engines do internally!

```javascript
// V8 (Chrome) stores event handlers as untyped pointers
struct EventListener {
    const char* event_type;
    void* handler;  // Function pointer (untyped!)
};

// When dispatching, cast based on event_type
void DispatchEvent(EventListener* listener, void* event) {
    if (strcmp(listener->event_type, "click") == 0) {
        auto handler = (void(*)(MouseEvent*))listener->handler;
        handler((MouseEvent*)event);
    }
}
```

JavaScript doesn't have static types, so this isn't a problem for them. But we're trying to maintain F# type safety.

## Recommendation

**Use Solution C** (Phantom types + obj internally):
- Public API is type-safe (phantom types prevent misuse)
- Internal storage uses `obj` + careful casting
- Encapsulate unsafe code in Events module
- Document the invariant: "EventType string → 'T must match"

This is pragmatic: we get type safety at the API level, accept unsafe internals (like C/C++ does).

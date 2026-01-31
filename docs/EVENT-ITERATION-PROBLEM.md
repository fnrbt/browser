# Event Iteration During Mutation - Concrete Examples

## The Problem

Event handlers can call `removeEventListener` while we're iterating through the handler list. This creates iterator invalidation.

## Example 1: Handler Removes Itself

```javascript
// JavaScript example - this is LEGAL and common!
let listenerId1 = addEventListener(button, 'click', function handler1(evt) {
    console.log('Handler 1');
    removeEventListener(button, listenerId1);  // Remove self
});

let listenerId2 = addEventListener(button, 'click', function handler2(evt) {
    console.log('Handler 2');
});

// User clicks button
// Expected output:
//   Handler 1
//   Handler 2
// handler1 removes itself, but should still run
// handler2 should still run
```

### Our Naive Implementation (BROKEN)

```fsharp
// Listener storage
let mutable listeners: Map<NodeId, Handler list> = Map.empty

let addEventListener nodeId eventType handler =
    let id = allocateId()
    let entry = { Id = id; Handler = handler }

    let existing = Map.tryFind nodeId listeners |> Option.defaultValue []
    listeners <- Map.add nodeId (entry :: existing) listeners

    id

let removeEventListener nodeId listenerId =
    let existing = Map.tryFind nodeId listeners |> Option.defaultValue []
    let filtered = existing |> List.filter (fun e -> e.Id <> listenerId)
    listeners <- Map.add nodeId filtered listeners  // Mutate global map!

// Dispatch event
let dispatch nodeId eventType payload =
    let handlers = Map.tryFind nodeId listeners |> Option.defaultValue []

    for handler in handlers do  // Iterating over list
        handler.Handler payload    // Handler might call removeEventListener!
```

**What happens?**

```fsharp
// State:
listeners[buttonId] = [handler1; handler2]

// Start iteration:
for handler in [handler1; handler2] do
    handler.Handler payload
```

Inside `handler1`:
```fsharp
handler1 payload:
    printfn "Handler 1"
    removeEventListener buttonId handler1.Id  // Modifies listeners map!
    // Now: listeners[buttonId] = [handler2]
    // But we're still iterating over old list [handler1; handler2]
```

Continue iteration:
```fsharp
// Next iteration
handler2.Handler payload  // ✓ Still works because we captured the list
```

**Actually this works!** Because F# lists are immutable. We captured `[handler1; handler2]` before the loop, so mutation doesn't affect iteration.

### Where It DOES Break

```fsharp
// Using mutable collection (bad!)
let listeners: Dictionary<NodeId, List<Handler>> = Dictionary()

let dispatch nodeId eventType payload =
    let handlers = listeners.[nodeId]  // Get reference to mutable List

    for handler in handlers do  // Iterating over mutable List
        handler.Handler payload    // Handler modifies the List!
```

Now inside `handler1`:
```csharp
handler1:
    removeEventListener buttonId handler1.Id
        // Modifies the List we're iterating over!
        listeners[buttonId].Remove(handler1)  // BOOM! Iterator invalidation
```

**Error:** `System.InvalidOperationException: Collection was modified; enumeration operation may not execute.`

## Example 2: Handler Adds New Handler

```javascript
// JavaScript example
addEventListener(button, 'click', function handler1(evt) {
    console.log('Handler 1');

    // Add another handler during dispatch!
    addEventListener(button, 'click', function handler3(evt) {
        console.log('Handler 3');
    });
});

addEventListener(button, 'click', function handler2(evt) {
    console.log('Handler 2');
});

// User clicks button
// What should happen?
//   Handler 1
//   Handler 2
// handler3 should NOT fire (added during this event)

// Next click:
//   Handler 1
//   Handler 2
//   Handler 3  // Now handler3 fires
```

### Our Implementation

```fsharp
let dispatch nodeId eventType payload =
    let handlers = Map.tryFind nodeId listeners |> Option.defaultValue []

    for handler in handlers do
        handler.Handler payload
```

With immutable list, this works correctly:
- We snapshot `handlers` before loop
- `handler1` adds `handler3` to the map
- But we're iterating over the snapshot, so `handler3` doesn't run
- Next event will see `handler3` ✓

**Immutable collections save us here!**

## Example 3: Handler Removes NEXT Handler

```javascript
// JavaScript - tricky case
let id2;

let id1 = addEventListener(button, 'click', function handler1(evt) {
    console.log('Handler 1');
    removeEventListener(button, id2);  // Remove handler2 (hasn't run yet!)
});

id2 = addEventListener(button, 'click', function handler2(evt) {
    console.log('Handler 2');
});

// User clicks button
// What should happen?

// Real browsers: handler1 removes handler2 BEFORE it runs
// Output:
//   Handler 1
// (handler2 never runs - was removed before its turn)
```

### Our Implementation

```fsharp
let dispatch nodeId eventType payload =
    let handlers = Map.tryFind nodeId listeners |> Option.defaultValue []

    for handler in handlers do
        handler.Handler payload
```

With immutable snapshot:
```
handlers = [handler1; handler2]  // Snapshot taken

Loop iteration 1:
  handler1 runs
  handler1 calls removeEventListener(handler2)
    listeners map is updated: [handler1] only

Loop iteration 2:
  handler2 runs  // ✗ Still runs! Because we're iterating over snapshot
```

**Our implementation is WRONG!** Should check if handler still exists before calling.

## Example 4: Handler Removes THE NODE

```javascript
// Handler removes the node from DOM during event!
let div = document.getElementById('container');
let button = document.getElementById('btn');

addEventListener(button, 'click', function handler1(evt) {
    console.log('Handler 1');
    div.removeChild(button);  // Remove button from DOM!
});

addEventListener(button, 'click', function handler2(evt) {
    console.log('Handler 2');
});

// User clicks button
// Both handlers should still run (event already started)
// But button is removed from DOM mid-dispatch!
```

Our tree structure:
```fsharp
type DomNode = {
    id: NodeId
    mutable parent: DomNode option
    mutable children: DomNode list
    ...
}

let removeChild parent child =
    parent.children <- parent.children |> List.filter ((<>) child)
    child.parent <- None
```

During dispatch:
```fsharp
let dispatch nodeId eventType payload =
    let handlers = getHandlers nodeId

    for handler in handlers do
        handler payload  // handler1 removes the node!
        // child.parent is now None
```

For bubbling:
```fsharp
let rec bubble node eventType payload =
    // Call handlers on this node
    dispatchOnNode node eventType payload

    // Bubble to parent
    match node.parent with
    | Some parent -> bubble parent eventType payload  // What if handler set parent to None?
    | None -> ()
```

**Problem:** If handler removes the node during bubbling, `node.parent` becomes `None`, stopping bubbling prematurely.

## Solutions

### Solution 1: Immutable Snapshot (Captures Handlers)

```fsharp
let dispatch nodeId eventType payload =
    // Take snapshot of handler IDs (not handlers themselves)
    let handlerIds =
        Map.tryFind nodeId listeners
        |> Option.defaultValue []
        |> List.map (fun h -> h.Id)

    for id in handlerIds do
        // Check if handler still exists before calling
        match tryGetHandler nodeId id with
        | Some handler -> handler payload
        | None -> ()  // Was removed, skip
```

**Fixes Example 3** - checks existence before each call.

### Solution 2: Mark-and-Sweep

```fsharp
type HandlerEntry = {
    Id: ListenerId
    Handler: 'T -> unit
    mutable Removed: bool  // Flag for removal
}

let removeEventListener nodeId id =
    // Don't actually remove, just mark
    match tryGetHandler nodeId id with
    | Some entry -> entry.Removed <- true
    | None -> ()

let dispatch nodeId eventType payload =
    let handlers = getHandlers nodeId

    for entry in handlers do
        if not entry.Removed then
            entry.Handler payload

    // Clean up marked entries after dispatch
    cleanupRemoved nodeId
```

**Fixes Example 3** - skips marked handlers.

### Solution 3: Snapshot Parent Chain for Bubbling

```fsharp
let rec bubble node eventType payload =
    // Snapshot parent chain BEFORE dispatch
    let parentChain = collectParents node  // [node; parent; grandparent; ...]

    for n in parentChain do
        if not payload.PropagationStopped then
            dispatchOnNode n eventType payload
```

**Fixes Example 4** - parent chain captured before handlers run.

## Real Browser Behavior

Real browsers do **Solution 1** (check existence):

From Chromium source:
```cpp
void EventTarget::FireEventListeners(Event* event) {
  // Copy listener vector (snapshot)
  Vector<RegisteredEventListener> listeners_copy = event_listeners_;

  for (auto& registered_listener : listeners_copy) {
    // Check if listener still registered
    if (!HasEventListener(registered_listener.listener_id))
      continue;  // Skip if removed

    registered_listener.listener->Invoke(event);
  }
}
```

They snapshot the list, then check each listener still exists before invoking.

## Recommendation

**Use Solution 1** (Immutable snapshot + validity check):

```fsharp
let dispatchEvent nodeId eventType payload =
    // Snapshot handler IDs
    let handlerIds = getHandlerIds nodeId eventType

    for id in handlerIds do
        // Check still valid before calling
        match tryGetHandler nodeId eventType id with
        | Some handler ->
            if not payload.PropagationStopped then
                handler payload
        | None -> ()  // Was removed during dispatch
```

This matches real browser behavior and handles all edge cases correctly.

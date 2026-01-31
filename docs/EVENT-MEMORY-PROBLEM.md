# Event Memory Management Problem

## The Issue

When a node is removed from the DOM, what happens to its event listeners?

## Example Scenario

```javascript
// Create a node with event listeners
let button = document.createElement('button');
button.addEventListener('click', handler1);
button.addEventListener('click', handler2);
button.addEventListener('mouseover', handler3);

document.body.appendChild(button);  // Add to DOM

// Later: remove from DOM
document.body.removeChild(button);  // Node removed!

// What happens to the 3 event listeners?
```

## The Memory Leak Problem

### Our Naive Implementation (LEAKS MEMORY)

```fsharp
// Global listener storage
let mutable listeners: Map<NodeId, Handler list> = Map.empty

let addEventListener nodeId handler =
    let existing = Map.tryFind nodeId listeners |> Option.defaultValue []
    listeners <- Map.add nodeId (handler :: existing) listeners

let removeChild parent child =
    parent.children <- parent.children |> List.filter ((<>) child)
    child.parent <- None
    markDirty parent
    // ✗ Forgot to clean up listeners!
```

**Problem:** After `removeChild`, the node is detached but its listeners are still in the global `listeners` map!

```fsharp
// Before removeChild:
listeners = Map [
    (buttonId, [handler1; handler2; handler3])
]
button.parent = Some(body)

// After removeChild:
listeners = Map [
    (buttonId, [handler1; handler2; handler3])  // ✗ Still here!
]
button.parent = None  // Detached from tree
```

The listeners stay in memory forever! Even though the button is removed from DOM and never fires events again.

### Worse: Subtree Removal

```javascript
let div = document.createElement('div');

let button1 = document.createElement('button');
button1.addEventListener('click', handler1);
div.appendChild(button1);

let button2 = document.createElement('button');
button2.addEventListener('click', handler2);
div.appendChild(button2);

let span = document.createElement('span');
span.addEventListener('mouseover', handler3);
div.appendChild(span);

document.body.appendChild(div);

// Remove entire subtree
document.body.removeChild(div);  // Removes div + button1 + button2 + span!
```

After removal:
```fsharp
listeners = Map [
    (button1Id, [handler1]);    // ✗ All leaked!
    (button2Id, [handler2]);
    (spanId, [handler3]);
]

// None of these nodes are in the DOM anymore
// But all their listeners are still in memory
```

## Solution 1: Eager Cleanup (Walk Subtree on Remove)

```fsharp
let rec removeAllListeners (node: DomNode) =
    // Remove listeners for this node
    listeners <- Map.remove node.id listeners

    // Recursively remove listeners for all descendants
    for child in node.children do
        removeAllListeners child

let removeChild parent child =
    parent.children <- parent.children |> List.filter ((<>) child)
    child.parent <- None

    // Clean up listeners immediately
    removeAllListeners child

    markDirty parent
```

**Pros:**
- No memory leaks
- Listeners cleaned up immediately

**Cons:**
- Expensive! Must walk entire subtree on every removal
- What if subtree is large? (1000 nodes with listeners)

**Example cost:**
```fsharp
// Remove div with 1000 descendants
removeChild body div  // Walks all 1000 nodes to clean listeners!
```

### Solution 2: Lazy Cleanup (Clean Up on Dispatch)

```fsharp
let isInTree (node: DomNode) : bool =
    // Walk up to root
    let rec walk n =
        match n.parent with
        | None -> n.id = rootId  // Reached root
        | Some p -> walk p
    walk node

let dispatchEvent nodeId eventType payload =
    // Check if node is still in tree
    match tryGetNode nodeId with
    | None -> ()  // Node doesn't exist
    | Some node ->
        if not (isInTree node) then
            // Node exists but detached - clean up and skip
            listeners <- Map.remove nodeId listeners
        else
            // Node is in tree - dispatch normally
            let handlers = Map.find nodeId listeners
            for handler in handlers do
                handler payload
```

**Pros:**
- removeChild is fast (no cleanup work)
- Only pay cost when events actually fire

**Cons:**
- Memory leak until event fires!
- If node is removed and never receives events, listeners leak forever

**Example:**
```fsharp
// Add 1000 nodes with click listeners
for i in 1..1000 do
    let btn = createElement factory "button" []
    addEventListener btn click handler
    appendChild parent btn

// Remove all 1000 nodes
removeChild parent parent  // Fast! No cleanup

// Memory state:
listeners = Map [
    (btn1Id, [handler1]);
    (btn2Id, [handler2]);
    // ... 1000 entries!
]

// These leak until:
// 1) We try to dispatch event to them (then lazy cleanup), OR
// 2) Program ends
```

If we remove nodes that never receive events (e.g., hidden elements), they leak forever.

### Solution 3: Hybrid (Eager for Small, Lazy for Large)

```fsharp
let private cleanupThreshold = 10  // Tune this

let rec countNodes (node: DomNode) : int =
    1 + (node.children |> List.sumBy countNodes)

let removeChild parent child =
    parent.children <- parent.children |> List.filter ((<>) child)
    child.parent <- None

    // Heuristic: if subtree is small, clean up eagerly
    let nodeCount = countNodes child
    if nodeCount <= cleanupThreshold then
        removeAllListeners child  // Eager cleanup

    markDirty parent
```

**Pros:**
- Fast for large subtrees (lazy)
- No leaks for small subtrees (eager)

**Cons:**
- Still can leak large subtrees
- Extra complexity

### Solution 4: Weak References (GC-Based)

```fsharp
// Store weak references to nodes
type WeakNodeRef = System.WeakReference<DomNode>

let mutable listeners: Map<NodeId, (WeakNodeRef * Handler list)> = Map.empty

let dispatchEvent nodeId eventType payload =
    match Map.tryFind nodeId listeners with
    | None -> ()
    | Some (weakRef, handlers) ->
        match weakRef.TryGetTarget() with
        | (true, node) when isInTree node ->
            // Node still alive and in tree
            for handler in handlers do
                handler payload
        | _ ->
            // Node GC'd or detached - clean up
            listeners <- Map.remove nodeId listeners
```

**Pros:**
- Automatic cleanup when node is GC'd
- No manual cleanup needed

**Cons:**
- Node stays alive as long as it has listeners!
- Actually makes leak WORSE (listeners keep node alive)

**Problem:**
```fsharp
// Remove button from tree
removeChild parent button

// Now nothing references button... except listeners!
listeners[buttonId] = (WeakRef(button), [handler1, handler2])
// The handlers CAPTURE button in closures!
// So button can't be GC'd
// Weak reference doesn't help - handlers keep it alive
```

### Solution 5: Separate NodeId → Node Map + Periodic Cleanup

```fsharp
// Separate maps
let mutable nodes: Map<NodeId, DomNode> = Map.empty
let mutable listeners: Map<NodeId, Handler list> = Map.empty

let removeChild parent child =
    parent.children <- parent.children |> List.filter ((<>) child)
    child.parent <- None

    // Remove from nodes map (node can still exist in memory)
    nodes <- Map.remove child.id nodes

    // Listeners stay in map (will be cleaned up later)

    markDirty parent

// Periodic cleanup task
let cleanupDetachedListeners () =
    let detachedIds =
        listeners
        |> Map.toList
        |> List.filter (fun (nodeId, _) ->
            // If node not in nodes map, it's been removed
            not (Map.containsKey nodeId nodes)
        )
        |> List.map fst

    for id in detachedIds do
        listeners <- Map.remove id listeners

    printfn "Cleaned up %d detached listeners" detachedIds.Length

// Call periodically (e.g., every 100 DOM operations, or on requestIdleCallback)
```

**Pros:**
- removeChild is fast
- Periodic cleanup prevents unbounded growth
- Can tune cleanup frequency

**Cons:**
- Still temporary memory leak between cleanups
- Need to schedule cleanup task

## What Real Browsers Do

Real browsers use **Solution 1** (Eager cleanup) with optimizations:

From Chromium source:
```cpp
void Node::RemovedFrom(ContainerNode& insertion_point) {
  // Remove all event listeners on this node and descendants
  if (HasEventListeners())
    GetEventTargetData()->event_listener_map.Clear();

  // Recursively notify children
  for (Node* child = firstChild(); child; child = child->nextSibling())
    child->RemovedFrom(*this);
}
```

They walk the subtree and clear listeners immediately. But they optimize:
1. **Only walk if HasEventListeners() is true** (many nodes have no listeners)
2. **Use flat arrays** not nested trees (cache-friendly)
3. **Batch removals** (remove multiple nodes in one traversal)

## Recommendation

**Use Solution 1** (Eager cleanup) initially:

```fsharp
let rec removeAllListeners (node: DomNode) =
    listeners <- Map.remove node.id listeners
    for child in node.children do
        removeAllListeners child

let removeChild parent child =
    parent.children <- parent.children |> List.filter ((<>) child)
    child.parent <- None
    removeAllListeners child  // Clean up immediately
    markDirty parent
```

**Optimize later if needed:**
- Add `HasListeners: bool` flag to DomNode
- Only walk subtree if flag is set
- Consider Solution 3 (hybrid) if profiling shows large-subtree removals are slow

For a toy browser, the simple eager approach is fine. Real browsers optimize this heavily, but they deal with millions of nodes. We don't.

## Memory Leak Example (Without Cleanup)

```fsharp
// Leak demonstration
let mutable totalListeners = 0

// Create and destroy 1000 buttons
for i in 1..1000 do
    let button = createElement factory "button" []
    addEventListener button click (fun _ -> printfn "Click %d" i)
    totalListeners <- totalListeners + 1
    appendChild parent button

printfn "Listeners: %d" (Map.count listeners)  // 1000

// Remove all buttons
for child in parent.children do
    removeChild parent child  // Without cleanup!

printfn "Listeners: %d" (Map.count listeners)  // Still 1000! ✗ LEAK

// Memory usage grows unbounded over time
// Eventually: OutOfMemoryException
```

With cleanup:
```fsharp
// After removeChild with cleanup
printfn "Listeners: %d" (Map.count listeners)  // 0 ✓
```

Clean implementation prevents unbounded memory growth.

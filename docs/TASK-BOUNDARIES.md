# Task Boundaries & Microtask Scheduling

## What We Have Now

✓ **Scheduler.fs** - Automatic rendering at task boundaries
✓ **Task batching** - Multiple mutations → one render
✓ **requestAnimationFrame** - Frame-synchronized callbacks
✓ **Dirty tracking** - Skip render if nothing changed

## How It Works

### Task Boundary in Real Browsers

```javascript
// Task starts (e.g., click handler)
function onClick() {
    element.textContent = "foo";       // mutation 1 → dirty bit
    element2.appendChild(child);       // mutation 2 → dirty bit
    element3.style.color = "red";      // mutation 3 → dirty bit

    // Task ends → return to event loop
}

// Browser automatically:
// 1. Process microtasks (Promises)
// 2. Run requestAnimationFrame callbacks
// 3. Style calculation (cascade all mutations)
// 4. Layout (reflow - batch all dirty nodes)
// 5. Paint (rasterize dirty rects)
// 6. Composite (GPU upload)
```

### Our Implementation

```fsharp
// Scheduler batches mutations automatically
Scheduler.runTask scheduler (fun () ->
    MutableDom.setText node1 "foo"        // dirty bit flipped
    MutableDom.appendChild node2 child    // dirty bit flipped
    MutableDom.setAttribute node3 "style" "..." // dirty bit flipped
    // All mutations accumulate as dirty bits
)
// Task ends → automatic frame:
//   1. Run rAF callbacks
//   2. Incremental layout (only dirty nodes)
//   3. Damage tracking (diff old vs new)
//   4. Clipped paint (only dirty rects)
```

## Demonstration (test-scheduler.fsx)

### Task 2: Batched Mutations (GOOD)

```fsharp
Scheduler.runTask scheduler (fun () ->
    setText header "Batched!"       // dirty
    setText counter "Count: 10"     // dirty
    setText status "Status: Updated" // dirty
)
// → ONE render for all 3 mutations
```

**Result:**
```
[Frame rendered] 7 computed, 0 cache hits, 1 dirty rect, 13 draw ops
```

**Efficiency:** All mutations batched into one layout pass.

### Task 3: Separate Tasks (BAD - Layout Thrashing)

```fsharp
// Task 3a
Scheduler.runTask scheduler (fun () ->
    setText header "Task 3a"
)
// → render #1

// Task 3b
Scheduler.runTask scheduler (fun () ->
    setText counter "Count: 20"
)
// → render #2

// Task 3c
Scheduler.runTask scheduler (fun () ->
    setText status "Status: Thrashing!"
)
// → render #3
```

**Results:**
```
Task 3a: [Frame rendered] 3 computed, 2 cache hits, 3 dirty rects, 13 draw ops
Task 3b: [Frame rendered] 3 computed, 2 cache hits, 3 dirty rects, 13 draw ops
Task 3c: [Frame rendered] 3 computed, 2 cache hits, 3 dirty rects, 13 draw ops
```

**Inefficiency:** Same mutations but THREE separate layout passes = **layout thrashing**!

### Task 5: No Mutations (OPTIMIZED)

```fsharp
Scheduler.runTask scheduler (fun () ->
    // No mutations
)
// → frame skipped (nothing dirty)
```

**Result:**
```
[Frame skipped - nothing dirty]
```

**Win:** Dirty tracking optimizes away no-op frames.

## Real Browser Equivalents

### JavaScript Task (Event Handler)

```javascript
button.addEventListener('click', () => {
    // Task boundary = this function scope
    elem.textContent = "clicked";
    elem2.style.color = "red";
    // Automatic render at function end
});
```

### requestAnimationFrame

```javascript
requestAnimationFrame(() => {
    // Runs before layout
    elem.textContent = Date.now();
    // Then layout/paint happens
});
```

**Our equivalent:**
```fsharp
Scheduler.requestAnimationFrame scheduler (fun ctx ->
    MutableDom.setText node "From rAF!"
)
Scheduler.processPendingRender scheduler
```

## Performance Implications

### Layout Thrashing (Anti-pattern)

```javascript
// BAD: Read-write interleaving
for (let elem of elements) {
    const height = elem.offsetHeight;  // Read → forces layout
    elem.style.height = height + 10;   // Write → invalidates layout
}
// Each read forces a synchronous layout = SLOW
```

### Batched Layout (Best Practice)

```javascript
// GOOD: Batch all reads, then all writes
const heights = elements.map(e => e.offsetHeight);  // All reads first
elements.forEach((e, i) => {
    e.style.height = heights[i] + 10;  // All writes after
});
// One layout at task end = FAST
```

## Why Dirty Bits + Task Boundaries?

1. **Accumulate mutations cheaply** - Just flip bits (O(1) per mutation)
2. **Batch layout** - One pass for many mutations
3. **Skip clean subtrees** - Cache hits on unchanged nodes
4. **Skip no-op frames** - If nothing dirty, don't render

This is exactly how Chrome, Firefox, and Safari work!

## What's Still Missing

For a fully realistic browser scheduler, we'd need:

1. **Microtask queue** - Promise.then() callbacks
2. **Event loop** - Task queue with priorities
3. **Async layout** - Yielding to keep UI responsive
4. **Composite layer tracking** - GPU-accelerated transforms
5. **ResizeObserver / MutationObserver** - Observe DOM/layout changes

But the core architecture is there:
✓ Dirty bits
✓ Task boundaries
✓ Incremental layout
✓ Damage tracking
✓ Batched rendering

## Usage

### Good Pattern

```fsharp
// Batch all mutations in one task
Scheduler.runTask scheduler (fun () ->
    for i in 1..100 do
        let node = MutableDom.createText factory (sprintf "Item %d" i)
        MutableDom.appendChild list node
)
// → ONE layout for 100 mutations
```

### Bad Pattern

```fsharp
// Don't do this - causes 100 layouts!
for i in 1..100 do
    Scheduler.runTask scheduler (fun () ->
        let node = MutableDom.createText factory (sprintf "Item %d" i)
        MutableDom.appendChild list node
    )
// → 100 separate layouts = thrashing
```

## Testing

```bash
dotnet build
dotnet fsi test-scheduler.fsx
```

Watch the output to see:
- Batched mutations → one render
- Separate tasks → multiple renders (thrashing)
- No mutations → frame skipped
- rAF callbacks → run before layout

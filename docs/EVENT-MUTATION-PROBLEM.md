# Event Mutation Problem - stopPropagation & preventDefault

## The Issue

Standard DOM events are mutable objects:

```javascript
button.addEventListener('click', (evt) => {
    evt.stopPropagation();  // Mutates evt
    evt.preventDefault();   // Mutates evt
    console.log(evt.defaultPrevented);  // true
});
```

How do we model this in functional F#?

## The Problem in Detail

### Event Bubbling Needs Shared State

```javascript
// Parent handler
div.addEventListener('click', (evt) => {
    console.log('Parent handler');
});

// Child handler
button.addEventListener('click', (evt) => {
    console.log('Child handler');
    evt.stopPropagation();  // Stop here!
});

// User clicks button
// Output:
//   Child handler
// (Parent handler doesn't run - propagation stopped)
```

The event object is **shared** between child and parent handlers:

```
1. Create event object: evt = { target: button, propagationStopped: false }
2. Call child handler with evt
3. Child calls evt.stopPropagation() → evt.propagationStopped = true
4. Before bubbling to parent, check evt.propagationStopped
5. If true, stop bubbling
```

### Naive Functional Approach (DOESN'T WORK)

```fsharp
type MouseEvent = {
    Target: DomNode
    ClientX: float
    ClientY: float
}

let rec bubble (node: DomNode) (evt: MouseEvent) : unit =
    // Call handlers on this node
    let handlers = getHandlers node "click"
    for handler in handlers do
        handler evt  // How does handler signal "stop"?

    // Bubble to parent (but how do we know if handler called stopPropagation?)
    match node.parent with
    | Some parent -> bubble parent evt  // ✗ No way to stop!
    | None -> ()
```

**Problem:** Handler has type `MouseEvent -> unit`. Returns nothing. Can't signal "stop propagation".

## Attempted Solutions

### Solution 1: Handler Returns Flag

```fsharp
type PropagationControl =
    | Continue
    | Stop

type EventHandler<'T> = 'T -> PropagationControl

let rec bubble (node: DomNode) (evt: MouseEvent) : unit =
    let handlers = getHandlers node "click"

    let mutable shouldStop = false

    for handler in handlers do
        if not shouldStop then
            match handler evt with
            | Continue -> ()
            | Stop -> shouldStop <- true

    if not shouldStop then
        match node.parent with
        | Some parent -> bubble parent evt
        | None -> ()
```

**Problems:**
1. Different from standard API (returns value vs void)
2. What if handler wants both stop + prevent default?
   ```fsharp
   type EventAction =
       | Continue
       | StopPropagation
       | PreventDefault
       | Both of StopPropagation * PreventDefault
   ```
   Gets messy.

3. Only the LAST handler's return value matters if multiple handlers on same node:
   ```fsharp
   addEventListener button handler1  // returns Continue
   addEventListener button handler2  // returns Stop

   // Both handlers run on button (same phase)
   // But only handler2's return affects bubbling?
   ```

### Solution 2: Mutable Event Object (Like Real DOM)

```fsharp
type MouseEvent = {
    Target: DomNode
    ClientX: float
    ClientY: float
    PropagationStopped: bool ref  // Mutable!
    DefaultPrevented: bool ref    // Mutable!
}

// Helper functions
let stopPropagation (evt: MouseEvent) =
    evt.PropagationStopped := true

let preventDefault (evt: MouseEvent) =
    evt.DefaultPrevented := true

// Handler type is standard (returns unit)
type EventHandler<'T> = 'T -> unit

// Bubbling checks the mutable flag
let rec bubble (node: DomNode) (evt: MouseEvent) : unit =
    let handlers = getHandlers node "click"

    for handler in handlers do
        if not !evt.PropagationStopped then  // Check flag
            handler evt

    if not !evt.PropagationStopped then  // Check flag before bubbling
        match node.parent with
        | Some parent -> bubble parent evt
        | None -> ()
```

**Usage:**
```fsharp
addEventListener button click (fun evt ->
    printfn "Button clicked"
    stopPropagation evt  // Mutate the ref cell
)

addEventListener parent click (fun evt ->
    printfn "Parent clicked"  // Won't run if button handler stopped propagation
)
```

**Pros:**
- Matches standard DOM API closely
- Handler returns unit (standard)
- Multiple handlers can all affect propagation
- Natural API: `stopPropagation evt`

**Cons:**
- Uses mutable state (ref cells)
- Event object not pure

### Solution 3: Reader/State Monad (Overkill)

```fsharp
type EventM<'T, 'R> = Event<'T> -> (EventState * 'R)

and EventState = {
    PropagationStopped: bool
    DefaultPrevented: bool
}

// Handler is a monadic computation
type EventHandler<'T> = EventM<'T, unit>

let stopPropagation : EventM<'T, unit> =
    fun evt state -> ({ state with PropagationStopped = true }, ())

// Usage (very unnatural)
let handler : EventHandler<MouseEvent> =
    eventM {
        let! evt = getEvent
        do! logMessage "Clicked"
        if evt.Button = 2 then
            do! stopPropagation
    }
```

**Pros:**
- Pure (no mutation)
- Composable

**Cons:**
- Very complex
- Unfamiliar to most developers
- Doesn't match standard API

### Solution 4: Continuation-Passing Style

```fsharp
type EventHandler<'T> = 'T -> (unit -> unit) -> unit

// Handler receives event and a continuation
// If handler wants to stop propagation, it doesn't call continuation

let rec bubble (node: DomNode) (evt: MouseEvent) : unit =
    let handlers = getHandlers node "click"

    let mutable stopped = false

    for handler in handlers do
        if not stopped then
            handler evt (fun () ->
                // Continuation: bubble to next
                ()
            )

    if not stopped then
        match node.parent with
        | Some parent -> bubble parent evt
        | None -> ()
```

**Cons:**
- Confusing API
- Handler has to call continuation to continue (weird)

## What Real Browsers Do

Real browsers use **mutable event objects**. Here's Chromium's Event class:

```cpp
class Event {
  bool propagation_stopped_ = false;
  bool default_prevented_ = false;

 public:
  void stopPropagation() { propagation_stopped_ = true; }
  void preventDefault() { default_prevented_ = true; }
  bool PropagationStopped() const { return propagation_stopped_; }
  bool DefaultPrevented() const { return default_prevented_; }
};
```

Straightforward mutable object.

## Recommendation

**Use Solution 2** (Mutable ref cells):

```fsharp
type MouseEvent = {
    Target: DomNode
    CurrentTarget: DomNode
    ClientX: float
    ClientY: float
    PropagationStopped: bool ref
    DefaultPrevented: bool ref
}

let stopPropagation (evt: MouseEvent) =
    evt.PropagationStopped := true

let preventDefault (evt: MouseEvent) =
    evt.DefaultPrevented := true
```

**Why?**
1. Matches standard DOM API
2. Simple implementation
3. Handler returns `unit` (standard)
4. Multiple handlers on same node all work correctly
5. Mutation is localized to event lifetime (created → dispatched → GC'd)

**Accept:** Event objects aren't pure. But they're ephemeral (created per dispatch, then GC'd).

## Implementation Example

```fsharp
let dispatchEvent nodeId eventType createPayload =
    // Create event object (mutable flags)
    let evt = {
        Target = getNode nodeId
        CurrentTarget = getNode nodeId
        PropagationStopped = ref false
        DefaultPrevented = ref false
        // ... payload fields from createPayload
    }

    // Dispatch on target node
    let handlers = getHandlers nodeId eventType
    for handler in handlers do
        if not !evt.PropagationStopped then
            handler evt

    // Bubble to parent
    if not !evt.PropagationStopped then
        match evt.Target.parent with
        | Some parent -> bubbleToParent parent evt
        | None -> ()

    // Return whether default was prevented
    !evt.DefaultPrevented
```

Clean and simple. Mutation is encapsulated in event lifetime.

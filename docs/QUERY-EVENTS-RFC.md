# Query & Events API Proposal (RFC)

## Proposed API Signatures

### Query Module

```fsharp
module Browser.Query

/// Selector DSL
type Selector =
    | Id of string
    | Class of string
    | Tag of string
    | Attr of key: string * value: string option
    | Descendant of Selector * Selector    // A B (any level)
    | Child of Selector * Selector         // A > B (direct child)
    | And of Selector list                 // A.foo.bar (all match)
    | Or of Selector list                  // A, B, C (any match)
    | Not of Selector                      // :not(A)
    | FirstChild                           // :first-child
    | LastChild                            // :last-child
    | NthChild of int                      // :nth-child(n)

/// Query for first matching node
val query: Selector -> DomNode -> DomNode option

/// Query for all matching nodes
val queryAll: Selector -> DomNode -> DomNode seq

/// Helper builders (optional, for convenience)
module Selectors =
    val id: string -> Selector
    val class': string -> Selector
    val tag: string -> Selector
    val attr: string -> string option -> Selector
    val (>): Selector -> Selector -> Selector     // child combinator
    val (>>): Selector -> Selector -> Selector    // descendant
    val (&): Selector -> Selector -> Selector     // and
    val (|): Selector -> Selector -> Selector     // or
```

### Events Module

```fsharp
module Browser.Events

/// Phantom type for event types
type EventType<'T> = private EventType of string

/// Event listener ID (for removal)
type ListenerId = int

/// Common event payloads
type MouseEvent = {
    Target: DomNode
    CurrentTarget: DomNode
    ClientX: float
    ClientY: float
    Button: int
    CtrlKey: bool
    ShiftKey: bool
    Bubbles: bool
}

type KeyboardEvent = {
    Target: DomNode
    CurrentTarget: DomNode
    Key: string
    Code: string
    CtrlKey: bool
    ShiftKey: bool
    AltKey: bool
    Bubbles: bool
}

type InputEvent = {
    Target: DomNode
    CurrentTarget: DomNode
    Value: string
}

/// Standard event types (extensible)
module EventTypes =
    val click: EventType<MouseEvent>
    val mousedown: EventType<MouseEvent>
    val mouseup: EventType<MouseEvent>
    val mousemove: EventType<MouseEvent>
    val keydown: EventType<KeyboardEvent>
    val keyup: EventType<KeyboardEvent>
    val keypress: EventType<KeyboardEvent>
    val input: EventType<InputEvent>
    val change: EventType<InputEvent>

    // Create custom event types
    val custom<'T>: string -> EventType<'T>

/// Type-safe event listener
val addEventListener<'T>: DomNode -> EventType<'T> -> ('T -> unit) -> ListenerId

/// Remove event listener by ID
val removeEventListener: DomNode -> ListenerId -> unit

/// Dispatch event (with bubbling)
val dispatchEvent<'T>: DomNode -> EventType<'T> -> 'T -> unit

/// Stop event propagation
val stopPropagation: 'T -> unit when 'T :> EventBase

/// Prevent default action
val preventDefault: 'T -> unit when 'T :> EventBase
```

## Usage Examples

### Query Examples

```fsharp
open Browser.Query
open Browser.Query.Selectors

// Simple ID query
let elem = query (id "myButton") root

// Class query
let items = queryAll (class' "item") root

// Tag query
let paragraphs = queryAll (tag "p") root

// Attribute query
let required = queryAll (attr "required" None) form  // has attr
let typeText = queryAll (attr "type" (Some "text")) form  // attr = value

// Compound selectors (using operators)
let navLinks = queryAll (tag "nav" > tag "a") root  // nav > a
let allLinks = queryAll (tag "div" >> tag "a") root  // div a (any level)
let highlighted = queryAll (tag "p" & class' "highlight") root  // p.highlight

// Complex queries
let activeItems =
    queryAll (tag "ul" > (tag "li" & class' "active")) root

let buttons =
    queryAll (tag "button" | (tag "input" & attr "type" (Some "button"))) form

// First/last child
let firstItem = query (tag "li" & FirstChild) list
let lastItem = query (tag "li" & LastChild) list

// Not selector
let notDisabled = queryAll (tag "input" & Not (attr "disabled" None)) form
```

### Event Examples

```fsharp
open Browser.Events
open Browser.Events.EventTypes

// Simple click handler
let listenerId =
    addEventListener button click (fun evt ->
        printfn "Clicked button at (%f, %f)" evt.ClientX evt.ClientY
    )

// Remove listener later
removeEventListener button listenerId

// Multiple event types (type-safe!)
addEventListener button mousedown (fun evt ->
    printfn "Mouse down: button %d" evt.Button
)

addEventListener document keypress (fun evt ->
    printfn "Key pressed: %s" evt.Key
    if evt.Key = "Enter" then
        printfn "Enter key!"
)

addEventListener input Events.input (fun evt ->
    printfn "Input changed: %s" evt.Value
)

// Event delegation (using query)
addEventListener root click (fun evt ->
    match query (class' "delete-btn") evt.Target with
    | Some btn -> deleteItem btn
    | None -> ()
)

// Stop propagation
addEventListener parent click (fun evt ->
    printfn "Parent clicked"
)

addEventListener child click (fun evt ->
    printfn "Child clicked"
    stopPropagation evt  // Parent handler won't fire
)

// Custom events
let dataLoaded = custom<{| Data: string list |}> "dataLoaded"

addEventListener root dataLoaded (fun evt ->
    printfn "Data loaded: %d items" evt.Data.Length
)

// Dispatch custom event
dispatchEvent root dataLoaded {| Data = ["a"; "b"; "c"] |}
```

## Advanced Usage

### Combining Query + Events

```fsharp
// Add click handlers to all buttons
root
|> queryAll (tag "button")
|> Seq.iter (fun btn ->
    addEventListener btn click (fun evt ->
        printfn "Button clicked: %s" (getAttribute btn "id")
    ) |> ignore
)

// Event delegation with query
addEventListener root click (fun evt ->
    // Check if clicked element matches selector
    evt.Target
    |> traverseUp (fun node -> node = root)
    |> Seq.tryFind (fun node ->
        matches (class' "clickable") node
    )
    |> Option.iter (fun matched ->
        printfn "Clicked element with .clickable class"
    )
)
```

### With Scheduler

```fsharp
open Browser.Scheduler

// Events integrate with scheduler
addEventListener button click (fun evt ->
    // This runs as a task (automatic rendering after)
    Scheduler.runTask scheduler (fun () ->
        setText label "Clicked!"
        addClass button "pressed"
    )
)
```

### Observable Wrapper (Future)

```fsharp
open Browser.Events.Observable

// Convert events to observables
button
|> observe click
|> Observable.filter (fun e -> e.Button = 0)  // Left click only
|> Observable.map (fun e -> e.ClientX, e.ClientY)
|> Observable.subscribe (fun (x, y) -> printfn "Left clicked at %f,%f" x y)

// Debounce input
input
|> observe Events.input
|> Observable.map (fun e -> e.Value)
|> Observable.debounce (TimeSpan.FromMilliseconds 300.0)
|> Observable.subscribe (fun value -> search value)

// Combine events
Observable.merge
    (button1 |> observe click)
    (button2 |> observe click)
|> Observable.subscribe (fun _ -> printfn "Any button clicked")
```

## Type Safety Examples

### Query Type Safety

```fsharp
// Selectors are composable
let mkSelector tag cls =
    tag & class' cls

let highlighted = mkSelector (tag "div") "highlight"

// Type errors caught at compile time
let bad = id 123  // ERROR: expects string
let bad2 = tag "div" > 123  // ERROR: expects Selector
```

### Event Type Safety

```fsharp
// Handler must match event type
addEventListener button click (fun (evt: MouseEvent) ->
    printfn "%f" evt.ClientX  // ✓ OK
)

addEventListener button keypress (fun (evt: KeyboardEvent) ->
    printfn "%s" evt.Key  // ✓ OK
)

// Compile error if types don't match
addEventListener button click (fun (evt: KeyboardEvent) ->
    // ERROR: click produces MouseEvent, not KeyboardEvent
    printfn "%s" evt.Key
)

// Can't call the wrong event type
addEventListener button click (fun evt ->
    printfn "%s" evt.Key  // ERROR: MouseEvent has no Key field
)
```

## Implementation Strategy

### Phase 1: Query (2-3 hours)

```fsharp
// Query.fs
type Selector = ...

// Simple matching
let matches selector node = ...

// Tree traversal
let rec search selector node = seq {
    if matches selector node then yield node
    for child in node.children do
        yield! search selector child
}

let query selector root =
    search selector root |> Seq.tryHead

let queryAll selector root =
    search selector root
```

### Phase 2: Events (4-6 hours)

```fsharp
// Events.fs
type EventType<'T> = EventType of string

// Storage (separate from DOM)
type EventListener<'T> = {
    Id: ListenerId
    Handler: 'T -> unit
}

// Global event listener storage
let private listeners = Dictionary<NodeId, Dictionary<string, obj list>>()

let addEventListener node (EventType eventName) handler =
    // Store listener
    // Return ID for removal

let dispatchEvent node eventType payload =
    // Fire handlers on target
    // Bubble up tree if event.Bubbles
```

### Phase 3: Observable Wrapper (Optional, 1-2 hours)

```fsharp
// Events.Observable.fs
let observe node eventType =
    Observable.Create(fun observer ->
        let id = addEventListener node eventType observer.OnNext
        { new IDisposable with
            member _.Dispose() = removeEventListener node id }
    )
```

## Open Questions

1. **Event listener storage**: Store on DomNode (mutable field) or separate global map?
   - **Separate map**: Keeps DomNode pure, easier to serialize
   - **On node**: Faster lookup, more standard

2. **Event phases**: Support capture phase or just bubbling?
   - **Just bubbling**: Simpler, covers 90% of use cases
   - **Both phases**: More complete, but complex

3. **Event pools**: Reuse event objects for performance?
   - **New object each time**: Simple, GC handles it
   - **Pooling**: Faster, but premature optimization?

4. **Default actions**: How to model preventDefault?
   - **Return value**: Handler returns bool (true = prevent)?
   - **Mutable flag**: evt.defaultPrevented <- true?
   - **Function call**: preventDefault evt?

5. **Selector performance**: Cache parsed selectors?
   - **Parse every time**: Simple but slow for repeated queries
   - **Cache**: Map<string, Selector> for parsed selectors

## Comparison to Real DOM

### Real DOM (JavaScript)

```javascript
// Query
const elem = document.querySelector('#myId');
const elems = document.querySelectorAll('div.highlight');

// Events
button.addEventListener('click', (evt) => {
    console.log(evt.clientX, evt.clientY);
});
```

### Our API (F#)

```fsharp
// Query
let elem = query (id "myId") root
let elems = queryAll (tag "div" & class' "highlight") root

// Events
addEventListener button click (fun evt ->
    printfn "%f %f" evt.ClientX evt.ClientY
)
```

**Differences:**
- We're type-safe (selectors + event payloads)
- We use phantom types (event type determines handler type)
- We have DSL operators (>, &, |)
- We integrate with Scheduler (automatic task boundaries)

**Similarities:**
- Same concepts (query, addEventListener)
- Similar bubbling semantics
- Can build same UIs

## Recommendation

**Implement in this order:**

1. **Query.fs** (2-3 hours)
   - Selector DU + operators
   - Matching logic
   - Tree traversal
   - Test with query examples above

2. **Events.fs** (4-6 hours)
   - Event types + phantom tokens
   - Listener storage (separate map)
   - addEventListener/remove
   - Dispatch + bubbling
   - Test with event examples above

3. **Integration** (1 hour)
   - Wire events to Scheduler (automatic task boundaries)
   - Test combined query + events

4. **Observable** (optional, 1-2 hours)
   - Wrapper for FSharp.Control.Reactive
   - Advanced event composition

**Total: ~8-12 hours for full implementation**

This gives us a type-safe, F#-idiomatic DOM API that's still familiar to web developers.

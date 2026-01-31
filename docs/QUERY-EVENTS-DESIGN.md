# Query & Event System Design

## Design Challenges

### querySelector

**Problem:** CSS selector strings aren't type-safe, but we want F# niceties.

**Challenges:**
1. Parse CSS selectors (`"div > p.highlight"`)
2. Match against tree efficiently
3. Type-safe without losing flexibility
4. Functional tree traversal (lazy sequences vs eager lists)

### Events

**Problem:** Event system is inherently mutable/imperative, but we want functional style.

**Challenges:**
1. Event types (Click, KeyPress, etc.) - DU vs stringly-typed?
2. Handler storage - mutable map? separate from DOM?
3. Bubbling/capturing - tree walking with phase tracking
4. Type safety - handler must match event type
5. Event object - what fields? mutable or immutable?
6. Memory - remove listeners, prevent leaks

## querySelector Design Options

### Option 1: String-based (Simple, Like Real DOM)

```fsharp
val querySelector: DomNode -> string -> DomNode option
val querySelectorAll: DomNode -> string -> DomNode list

// Usage
let elem = querySelector root "#myId"
let items = querySelectorAll root "ul > li.active"
```

**Pros:**
- Familiar to web developers
- Can reuse existing CSS parser
- Flexible

**Cons:**
- Not type-safe
- Parse errors at runtime
- Strings everywhere

### Option 2: Typed Selector DSL

```fsharp
type Selector =
    | Id of string
    | Class of string
    | Tag of string
    | Attr of key: string * value: string option
    | Descendant of Selector * Selector  // A B
    | Child of Selector * Selector       // A > B
    | Adjacent of Selector * Selector    // A + B
    | Sibling of Selector * Selector     // A ~ B
    | And of Selector list               // A.foo.bar
    | Or of Selector list                // A, B, C

val query: DomNode -> Selector -> DomNode list

// Usage
let elem = query root (Id "myId") |> List.tryHead
let items = query root (Child (Tag "ul", And [Tag "li"; Class "active"]))
```

**Pros:**
- Type-safe (selector errors at compile time)
- Composable
- Can optimize at compile time
- F#-idiomatic

**Cons:**
- More verbose than strings
- Not standard web syntax
- Need DSL builder functions

### Option 3: Computation Expression (Most F#-idiomatic)

```fsharp
// Define a query builder
type DomQuery() =
    member _.For(node: DomNode, f) = f node
    member _.Yield(node) = [node]
    member _.Zero() = []
    member _.Combine(a, b) = a @ b

let domQuery = DomQuery()

// Usage
let results = domQuery {
    for node in descendants root do
    where (tag node = "div")
    where (hasClass node "highlight")
    select node
}
```

**Pros:**
- Very F#-idiomatic
- Powerful (can use F# expressions)
- Type-safe
- Lazy evaluation possible

**Cons:**
- Not standard web syntax
- Overkill for simple queries?
- Learning curve

### Option 4: Hybrid (Recommended)

```fsharp
// Simple string-based for common cases
val querySelector: DomNode -> string -> DomNode option
val querySelectorAll: DomNode -> string -> DomNode list

// Typed DSL for complex/reusable queries
type Selector = ...
val query: DomNode -> Selector -> DomNode list

// Helper builders for common patterns
module Selectors =
    let id s = Id s
    let class' s = Class s
    let tag s = Tag s
    let (>) a b = Child (a, b)
    let (>>) a b = Descendant (a, b)
    let (&) a b = And [a; b]

// Usage - choose your style:
querySelector root "#myId"                              // String (simple)
query root (id "myId")                                  // DSL (typed)
query root (tag "ul" > (tag "li" & class' "active"))   // DSL (composed)
```

## Event System Design Options

### Option 1: Stringly-Typed (Like Real DOM)

```fsharp
type Event = {
    Type: string
    Target: DomNode
    CurrentTarget: DomNode
    Data: Map<string, obj>  // Untyped payload
}

type EventHandler = Event -> unit

val addEventListener: DomNode -> string -> EventHandler -> unit
val removeEventListener: DomNode -> string -> EventHandler -> unit

// Usage
addEventListener button "click" (fun evt ->
    printfn "Clicked!"
)
```

**Pros:**
- Familiar to web developers
- Flexible (any event type)
- Simple implementation

**Cons:**
- Not type-safe
- Data is untyped (need casts)
- Handler can't specify event payload type

### Option 2: Discriminated Union (Type-safe)

```fsharp
type MouseEvent = {
    Target: DomNode
    ClientX: float
    ClientY: float
    Button: int
}

type KeyboardEvent = {
    Target: DomNode
    Key: string
    CtrlKey: bool
    ShiftKey: bool
}

type Event =
    | Click of MouseEvent
    | MouseMove of MouseEvent
    | KeyPress of KeyboardEvent
    | KeyDown of KeyboardEvent
    | Change of target: DomNode * value: string

type EventHandler = Event -> unit

val addEventListener: DomNode -> EventHandler -> unit

// Usage
addEventListener button (function
    | Click evt -> printfn "Clicked at %f,%f" evt.ClientX evt.ClientY
    | KeyPress evt -> printfn "Key: %s" evt.Key
    | _ -> ()
)
```

**Pros:**
- Fully type-safe
- Pattern matching on event type
- Can't mix up event payloads
- F#-idiomatic

**Cons:**
- Handler must handle ALL event types (or use wildcard)
- Adding new event types breaks existing code
- Verbose

### Option 3: Phantom Types (Type-safe with separate handlers)

```fsharp
type EventType<'T> = private EventType of string

type ClickEvent = { Target: DomNode; X: float; Y: float }
type KeyEvent = { Target: DomNode; Key: string }

// Event type "tokens"
module Events =
    let click: EventType<ClickEvent> = EventType "click"
    let keypress: EventType<KeyEvent> = EventType "keypress"
    let change: EventType<string> = EventType "change"

val addEventListener<'T> : DomNode -> EventType<'T> -> ('T -> unit) -> unit

// Usage
addEventListener button Events.click (fun evt ->
    printfn "Clicked at %f,%f" evt.X evt.Y
)

addEventListener input Events.keypress (fun evt ->
    printfn "Key: %s" evt.Key
)
```

**Pros:**
- Type-safe (handler matches event type)
- Separate handlers for separate events
- Extensible (can add new events without breaking code)
- Clean call sites

**Cons:**
- Complex type system (phantom types)
- Need to define event type tokens
- Harder to understand for beginners

### Option 4: Observable/FRP (Functional Reactive)

```fsharp
open System

val events: DomNode -> string -> IObservable<Event>

// Usage with Rx operators
root
|> events "click"
|> Observable.filter (fun e -> hasClass e.Target "button")
|> Observable.map (fun e -> e.Data)
|> Observable.subscribe (fun data -> printfn "Clicked: %A" data)

// Combining events
Observable.merge
    (events root "click")
    (events root "keypress")
|> Observable.subscribe (fun evt -> printfn "Event: %s" evt.Type)
```

**Pros:**
- Very functional (immutable event streams)
- Composable (filter, map, merge, etc.)
- Powerful (debounce, throttle, etc.)
- Fits well with reactive UIs

**Cons:**
- Requires Rx/FSharp.Control.Reactive
- Learning curve (observables)
- Overkill for simple event handling?
- Different from standard DOM

### Option 5: Hybrid (Recommended)

```fsharp
// Core: Phantom types for type safety
type EventType<'T> = EventType of string
type EventHandler<'T> = 'T -> unit

module Events =
    let click: EventType<MouseEvent> = EventType "click"
    let keypress: EventType<KeyboardEvent> = EventType "keypress"

// Type-safe API
val addEventListener<'T> : DomNode -> EventType<'T> -> EventHandler<'T> -> ListenerId
val removeEventListener : DomNode -> ListenerId -> unit

// Observable wrapper for advanced use
val observe<'T> : DomNode -> EventType<'T> -> IObservable<'T>

// Usage - choose your style:

// Simple: type-safe handler
let id = addEventListener button Events.click (fun evt ->
    printfn "Clicked at %f,%f" evt.X evt.Y
)

// Advanced: reactive streams
button
|> observe Events.click
|> Observable.filter (fun e -> e.X > 100.0)
|> Observable.subscribe (fun e -> printfn "Right side click")
```

## Implementation Complexity

### querySelector

**Option 1 (String-based):**
- Parse CSS selector: ~200 lines
- Match selector against node: ~100 lines
- Tree traversal: ~50 lines
- **Total: ~350 lines**

**Option 2 (Typed DSL):**
- Selector types: ~50 lines
- Match selector: ~100 lines
- Tree traversal: ~50 lines
- **Total: ~200 lines**

**Option 4 (Hybrid):**
- Both Option 1 + Option 2: ~500 lines
- Worth it for flexibility

### Events

**Option 1 (Stringly-typed):**
- Event storage: ~50 lines
- addEventListener/remove: ~50 lines
- Event dispatch + bubbling: ~100 lines
- **Total: ~200 lines**

**Option 3 (Phantom types):**
- Event types + tokens: ~100 lines
- Type-safe storage (existential): ~100 lines
- addEventListener/remove: ~100 lines
- Dispatch + bubbling: ~150 lines
- **Total: ~450 lines**

**Option 5 (Hybrid + Observable):**
- Phantom types + Observable: ~600 lines
- Most complex but most powerful

## Recommendation

### For querySelector: **Hybrid (Option 4)**

1. Start with typed DSL (simpler, ~200 lines)
2. Add string-based later if needed

```fsharp
// Phase 1: Typed DSL only
type Selector = Id of string | Class of string | ...
let query root selector = ...

// Phase 2: Add string parser (if needed)
let querySelector root cssString =
    cssString |> parseSelector |> query root
```

### For Events: **Phantom Types (Option 3)**

1. Start with phantom types (type-safe, ~450 lines)
2. Add Observable wrapper later for advanced use

```fsharp
// Phase 1: Type-safe core
type EventType<'T> = EventType of string
let addEventListener node eventType handler = ...

// Phase 2: Observable wrapper (if needed)
let observe node eventType =
    Observable.Create(fun observer ->
        let handler = observer.OnNext
        let id = addEventListener node eventType handler
        { new IDisposable with
            member _.Dispose() = removeEventListener node id }
    )
```

## Next Steps

1. **querySelector first** (simpler, no state)
   - Define Selector DU
   - Implement selector matching
   - Tree traversal with lazy sequences
   - ~2-3 hours

2. **Events second** (more complex, has state)
   - Define event types + phantom tokens
   - Event listener storage (separate from DOM)
   - addEventListener/remove
   - Event dispatch + bubbling
   - ~4-6 hours

Both should be separate modules:
- `Query.fs` - querySelector implementation
- `Events.fs` - Event system implementation

This keeps MutableDom.fs clean and focused on tree manipulation.

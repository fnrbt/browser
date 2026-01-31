# querySelector Implementation Plan

## Overview

Implementing `querySelector(selector)` and `querySelectorAll(selector)` for the toy browser engine.

**Scope**: Standard CSS selector syntax used in browsers, not a custom DSL.

## Architecture

```
CSS Selector String
    ↓
[Parser] → Selector AST
    ↓
[Matcher] → node → bool
    ↓
[Traversal] → List<DomNode>
```

### Example Flow

```fsharp
// Input
querySelector root "div.container > p.highlight"

// Step 1: Parse to AST
Descendant(
    Element "div" [Class "container"],
    Child,
    Element "p" [Class "highlight"]
)

// Step 2: Match function
let matches node selector = ...

// Step 3: Traverse tree
let rec findFirst node selector =
    if matches node selector then Some node
    else
        node.children
        |> List.tryPick (fun child -> findFirst child selector)
```

## Phase 1: Selector AST

```fsharp
// Selector types
type Selector =
    | Universal                              // *
    | Element of string                      // div
    | Class of string                        // .container
    | Id of string                           // #header
    | Attribute of AttrSelector              // [attr=value]
    | Pseudo of PseudoSelector               // :hover, :first-child
    | Combinator of Selector * CombinatorType * Selector
    | Sequence of Selector list              // div.container (multiple conditions)

and CombinatorType =
    | Descendant        // (space) div p
    | Child             // > div > p
    | NextSibling       // + div + p
    | SubsequentSibling // ~ div ~ p

and AttrSelector =
    | Exists of string                    // [disabled]
    | Equals of string * string           // [type="text"]
    | Contains of string * string         // [class~="active"]
    | StartsWith of string * string       // [href^="https"]
    | EndsWith of string * string         // [href$=".pdf"]
    | Substring of string * string        // [href*="example"]

and PseudoSelector =
    | FirstChild
    | LastChild
    | NthChild of int
    | Empty
    | Not of Selector
```

## Phase 2: Parser

### Tokenizer

```fsharp
type Token =
    | Star              // *
    | Hash of string    // #id
    | Dot of string     // .class
    | Ident of string   // div
    | LBracket          // [
    | RBracket          // ]
    | Equals            // =
    | TildeEquals       // ~=
    | PipeEquals        // |=
    | CaretEquals       // ^=
    | DollarEquals      // $=
    | StarEquals        // *=
    | Colon             // :
    | Comma             // ,
    | Greater           // >
    | Plus              // +
    | Tilde             // ~
    | String of string  // "value"
    | Whitespace

// Tokenizer state machine
let tokenize (input: string) : Token list =
    let mutable pos = 0
    let mutable tokens = []

    while pos < input.Length do
        match input.[pos] with
        | '*' -> tokens <- Star :: tokens; pos <- pos + 1
        | '#' ->
            let name = parseIdent input (pos + 1)
            tokens <- Hash name :: tokens
            pos <- pos + 1 + name.Length
        | '.' ->
            let name = parseIdent input (pos + 1)
            tokens <- Dot name :: tokens
            pos <- pos + 1 + name.Length
        | '[' -> tokens <- LBracket :: tokens; pos <- pos + 1
        // ... etc

    List.rev tokens
```

### Parser

```fsharp
// Recursive descent parser
let rec parseSelector (tokens: Token list) : Selector * Token list =
    match tokens with
    | Star :: rest -> (Universal, rest)
    | Ident name :: rest -> (Element name, rest)
    | Hash id :: rest -> (Id id, rest)
    | Dot cls :: rest -> (Class cls, rest)
    | LBracket :: rest -> parseAttribute rest
    | Colon :: rest -> parsePseudo rest
    | _ -> failwith "Invalid selector"

and parseSequence (tokens: Token list) : Selector * Token list =
    // Parse multiple conditions: div.container#main
    let rec loop acc tokens =
        match parseSelector tokens with
        | (sel, rest) when canContinueSequence rest ->
            loop (sel :: acc) rest
        | (sel, rest) ->
            (Sequence (List.rev (sel :: acc)), rest)
    loop [] tokens

and parseCombinator (tokens: Token list) : Selector * Token list =
    let (left, rest) = parseSequence tokens

    match rest with
    | Whitespace :: rest' ->
        let (right, rest'') = parseCombinator rest'
        (Combinator(left, Descendant, right), rest'')

    | Greater :: rest' ->
        let (right, rest'') = parseCombinator rest'
        (Combinator(left, Child, right), rest'')

    | Plus :: rest' ->
        let (right, rest'') = parseCombinator rest'
        (Combinator(left, NextSibling, right), rest'')

    | Tilde :: rest' ->
        let (right, rest'') = parseCombinator rest'
        (Combinator(left, SubsequentSibling, right), rest'')

    | _ -> (left, rest)
```

### Example Parse Results

```fsharp
// "div.container"
Sequence [Element "div"; Class "container"]

// "div > p"
Combinator(Element "div", Child, Element "p")

// "#header .nav a"
Combinator(
    Id "header",
    Descendant,
    Combinator(
        Class "nav",
        Descendant,
        Element "a"
    )
)

// "input[type='text']:disabled"
Sequence [
    Element "input";
    Attribute (Equals("type", "text"));
    Pseudo Disabled
]
```

## Phase 3: Matcher

```fsharp
// Match a single selector against a node
let rec matchesSelector (node: DomNode) (selector: Selector) : bool =
    match selector with
    | Universal -> true

    | Element tagName ->
        match node.kind with
        | NodeKind.Element(tag, _) -> tag = tagName
        | _ -> false

    | Class className ->
        match node.kind with
        | NodeKind.Element(_, attrs) ->
            match Map.tryFind "class" attrs with
            | Some classList ->
                classList.Split(' ')
                |> Array.contains className
            | None -> false
        | _ -> false

    | Id id ->
        match node.kind with
        | NodeKind.Element(_, attrs) ->
            Map.tryFind "id" attrs = Some id
        | _ -> false

    | Attribute attrSel ->
        matchesAttribute node attrSel

    | Pseudo pseudoSel ->
        matchesPseudo node pseudoSel

    | Sequence selectors ->
        selectors |> List.forall (matchesSelector node)

    | Combinator(left, combType, right) ->
        matchesCombinator node left combType right

// Match combinators (requires tree traversal)
and matchesCombinator (node: DomNode) (left: Selector) (combType: CombinatorType) (right: Selector) : bool =
    // Check if node matches right selector
    if not (matchesSelector node right) then false
    else
        // Check if there's an ancestor/sibling matching left
        match combType with
        | Descendant ->
            // Any ancestor matches left
            hasAncestorMatching node left

        | Child ->
            // Direct parent matches left
            match node.parent with
            | Some parent -> matchesSelector parent left
            | None -> false

        | NextSibling ->
            // Immediately preceding sibling matches left
            match getPreviousSibling node with
            | Some prev -> matchesSelector prev left
            | None -> false

        | SubsequentSibling ->
            // Any preceding sibling matches left
            hasPrecedingSiblingMatching node left

// Helper: check if any ancestor matches
let rec hasAncestorMatching (node: DomNode) (selector: Selector) : bool =
    match node.parent with
    | None -> false
    | Some parent ->
        if matchesSelector parent selector then true
        else hasAncestorMatching parent selector

// Helper: get previous sibling
let getPreviousSibling (node: DomNode) : DomNode option =
    match node.parent with
    | None -> None
    | Some parent ->
        let siblings = parent.children
        let rec findPrev prev remaining =
            match remaining with
            | [] -> None
            | current :: _ when current.id = node.id -> prev
            | current :: rest -> findPrev (Some current) rest
        findPrev None siblings
```

## Phase 4: Traversal

```fsharp
// querySelector: return first match
let querySelector (root: DomNode) (selectorString: string) : DomNode option =
    let tokens = tokenize selectorString
    let (selector, _) = parseCombinator tokens

    // Depth-first search
    let rec search (node: DomNode) =
        if matchesSelector node selector then
            Some node
        else
            node.children |> List.tryPick search

    search root

// querySelectorAll: return all matches
let querySelectorAll (root: DomNode) (selectorString: string) : DomNode list =
    let tokens = tokenize selectorString
    let (selector, _) = parseCombinator tokens

    // Collect all matches
    let rec collect (node: DomNode) =
        let current = if matchesSelector node selector then [node] else []
        let descendants = node.children |> List.collect collect
        current @ descendants

    collect root
```

## Phase 5: Optimization

### 1. Cache Parsed Selectors

```fsharp
let mutable selectorCache: Map<string, Selector> = Map.empty

let querySelector root selectorString =
    let selector =
        match Map.tryFind selectorString selectorCache with
        | Some cached -> cached
        | None ->
            let parsed = parseSelector selectorString
            selectorCache <- Map.add selectorString parsed selectorCache
            parsed

    findFirstMatch root selector
```

### 2. Right-to-Left Matching (Like Browsers)

Real browsers match selectors **right-to-left** for efficiency:

```fsharp
// Instead of: "div .container p" → find all divs, then containers, then p
// Do: "div .container p" → find all p, check if ancestor is .container in div

// This is much faster because most elements don't match the rightmost selector
```

For our toy browser, left-to-right is fine initially. Optimize if profiling shows it's slow.

### 3. Index by ID/Class

```fsharp
type DomIndex = {
    ById: Map<string, DomNode>
    ByClass: Map<string, DomNode list>
}

// Fast path for common selectors
let querySelector root selectorString =
    match selectorString with
    | id when id.StartsWith("#") && id.Length > 1 ->
        // Fast: O(1) lookup
        Map.tryFind (id.Substring(1)) index.ById

    | cls when cls.StartsWith(".") && cls.Length > 1 ->
        // Fast: O(1) lookup + filter
        Map.tryFind (cls.Substring(1)) index.ByClass
        |> Option.bind List.tryHead

    | _ ->
        // Slow: parse and traverse
        querySelectorGeneral root selectorString
```

## Phase 6: Pseudo-Classes

Some pseudo-classes are easy, others are hard:

### Easy Pseudo-Classes

```fsharp
type PseudoSelector =
    | FirstChild      // Check if node is first in parent.children
    | LastChild       // Check if node is last in parent.children
    | OnlyChild       // Check if parent.children.Length = 1
    | Empty           // Check if node.children is empty

let matchesPseudo (node: DomNode) (pseudo: PseudoSelector) : bool =
    match pseudo with
    | FirstChild ->
        match node.parent with
        | Some p -> List.tryHead p.children = Some node
        | None -> false

    | Empty ->
        node.children.IsEmpty

    // ... etc
```

### Hard Pseudo-Classes (Skip for MVP)

```fsharp
| Hover       // Requires tracking mouse position
| Focus       // Requires tracking focused element
| Active      // Requires tracking clicked element
| Visited     // Requires tracking navigation history
| NthChild(n) // Requires parsing "2n+1" expressions
```

For MVP: support structural pseudo-classes only (`:first-child`, `:last-child`, `:empty`). Skip dynamic ones.

## Phase 7: Integration with MutableDom

```fsharp
// Add to MutableDom.fs

let querySelector (root: DomNode) (selector: string) : DomNode option =
    Query.querySelector root selector

let querySelectorAll (root: DomNode) (selector: string) : DomNode list =
    Query.querySelectorAll root selector

// Add to ElementHandle (for Fable/JS API)
type ElementHandle with
    member this.querySelector(selector: string) : ElementHandle option =
        querySelector this.node selector
        |> Option.map (fun node -> { node = node })

    member this.querySelectorAll(selector: string) : ElementHandle list =
        querySelectorAll this.node selector
        |> List.map (fun node -> { node = node })
```

## Testing Strategy

### Unit Tests

```fsharp
// Test 1: Parse simple selectors
let parsed = parseSelector "div.container"
assert (parsed = Sequence [Element "div"; Class "container"])

// Test 2: Parse combinators
let parsed = parseSelector "div > p"
assert (parsed = Combinator(Element "div", Child, Element "p"))

// Test 3: Match single element
let div = createElement factory "div" []
setAttribute div "class" "container"
assert (matchesSelector div (Class "container"))

// Test 4: querySelector finds first match
let root = createElement factory "div" []
let child1 = createElement factory "p" []
let child2 = createElement factory "p" []
appendChild root child1
appendChild root child2
let result = querySelector root "p"
assert (result = Some child1)

// Test 5: querySelectorAll finds all matches
let results = querySelectorAll root "p"
assert (results = [child1; child2])

// Test 6: Descendant combinator
let outer = createElement factory "div" []
let inner = createElement factory "div" []
let p = createElement factory "p" []
appendChild outer inner
appendChild inner p
let result = querySelector outer "div p"
assert (result = Some p)

// Test 7: Child combinator (not descendant)
let result = querySelector outer "div > p"
assert (result = None)  // p is grandchild, not child

// Test 8: Attribute selector
let input = createElement factory "input" []
setAttribute input "type" "text"
assert (matchesSelector input (Attribute (Equals("type", "text"))))

// Test 9: Pseudo-class
let parent = createElement factory "div" []
let firstChild = createElement factory "p" []
let secondChild = createElement factory "p" []
appendChild parent firstChild
appendChild parent secondChild
assert (matchesPseudo firstChild FirstChild)
assert (not (matchesPseudo secondChild FirstChild))

// Test 10: Complex selector
let result = querySelector root "div.container > p:first-child"
// Should match first p that is direct child of div with class container
```

### Integration Tests

```fsharp
// Create realistic DOM tree
let doc = createDocument()
let html = createElement factory "html" []
let body = createElement factory "body" []
let header = createElement factory "header" []
setAttribute header "id" "header"
let nav = createElement factory "nav" []
setAttribute nav "class" "nav"
let link1 = createElement factory "a" []
setAttribute link1 "href" "/"
let link2 = createElement factory "a" []
setAttribute link2 "href" "/about"

appendChild html body
appendChild body header
appendChild header nav
appendChild nav link1
appendChild nav link2

// Test complex queries
let result1 = querySelector html "#header .nav a"
assert (result1 = Some link1)

let result2 = querySelectorAll html "#header .nav a"
assert (result2 = [link1; link2])

let result3 = querySelector html "a[href='/about']"
assert (result3 = Some link2)
```

## Implementation Steps

### Phase 1: Minimal Parser (2 hours)
1. Define Selector AST
2. Tokenizer for basic tokens (ident, #, ., *)
3. Parser for: element, class, id, universal
4. Parser for combinators: descendant, child

### Phase 2: Matcher (2 hours)
1. matchesSelector for element, class, id, universal
2. matchesCombinator for descendant, child
3. Helper: hasAncestorMatching

### Phase 3: Traversal (1 hour)
1. querySelector (depth-first search)
2. querySelectorAll (collect all matches)
3. Integration with MutableDom

### Phase 4: Attributes (1 hour)
1. Extend tokenizer for [ ] = ~= ^= $= *=
2. parseAttribute function
3. matchesAttribute function

### Phase 5: Pseudo-Classes (1 hour)
1. Extend tokenizer for :
2. parsePseudo for FirstChild, LastChild, Empty
3. matchesPseudo function

### Phase 6: Testing (1 hour)
1. Unit tests for parser
2. Unit tests for matcher
3. Integration tests with real DOM trees

**Total: ~8 hours**

## Future Extensions

### Not in MVP
- `:hover`, `:focus`, `:active` (require event tracking)
- `:nth-child(2n+1)` (complex expression parsing)
- `:not()` combinator (requires recursive matching)
- `::before`, `::after` pseudo-elements
- CSS escapes (`\3A` for `:`)
- Namespace selectors (`svg|rect`)

### Performance Optimizations
- Bloom filter for fast negative matches
- Index by tag name, class, id
- Right-to-left matching order
- Parallel query evaluation
- Query plan caching

## Real Browser Comparison

Our approach matches real browsers:

**Chromium** (Blink):
1. Parse CSS selector → SelectorQuery
2. Execute query → CollectMatchingNodes
3. Cache parsed selectors per document

**WebKit**:
1. Parse → CSSSelector
2. Match → SelectorChecker
3. Right-to-left evaluation order

Our toy browser does the same, just simpler:
- Parse → Selector AST
- Match → matchesSelector
- Left-to-right evaluation (fine for small DOMs)

## Conclusion

querySelector is straightforward to implement:
1. **Parser**: Tokenize + recursive descent (standard parser techniques)
2. **Matcher**: Pattern match on AST + tree walking
3. **Traversal**: Depth-first search

The hardest parts are:
- Handling all CSS selector syntax (many edge cases)
- Performance optimization for large DOMs

For a toy browser, we can skip advanced features and focus on core selector syntax that covers 90% of real-world usage.

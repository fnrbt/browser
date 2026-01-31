# Parser Comparison: Manual vs FParsec

## Current State

### HtmlParser.fs (180 lines)
**Approach**: Manual state-based lexer + imperative parser

```fsharp
// Imperative tokenizer with mutable state
let parseAttrs st =
    let mutable st = st
    let mutable attrs = []
    let mutable cont = true
    while cont do
        st <- skipWhitespace st
        match peek st with
        | Some '>' | Some '/' | None -> cont <- false
        | _ ->
            match parseAttr st with
            | (Some attr, newSt) ->
                attrs <- attr :: attrs
                st <- newSt
            | (None, newSt) ->
                st <- newSt
                cont <- false
    (List.rev attrs, st)
```

**Issues**:
- Lots of mutable state (`mutable st`, `mutable attrs`, `mutable cont`)
- Manual position tracking
- Verbose error handling
- Hard to compose

### CssParser.fs (126 lines)
**Approach**: String splitting (very primitive)

```fsharp
// Split by delimiter approach
let blocks = css.Split([|'}'|], System.StringSplitOptions.RemoveEmptyEntries)
for block in blocks do
    let parts = block.Split([|'{'|], 2)
    if parts.Length = 2 then
        let selectorStrs = parts.[0].Split([|','|])
        let declStrs = parts.[1].Split([|';'|], System.StringSplitOptions.RemoveEmptyEntries)
```

**Issues**:
- Can't handle nested structures
- No proper error messages
- Fragile (breaks on edge cases)
- Not composable

### Query.fs (446 lines)
**Approach**: Manual tokenizer + recursive descent with options

```fsharp
// Manual tokenizer with position tracking
let tokenize (input: string) : Token list =
    let mutable pos = 0
    let mutable tokens = []

    while pos < input.Length do
        match input.[pos] with
        | '*' when pos + 1 < input.Length && input.[pos + 1] = '=' ->
            tokens <- StarEquals :: tokens
            pos <- pos + 2
        | '*' ->
            tokens <- Star :: tokens
            pos <- pos + 1
        // ... 50 more lines

// Recursive descent parser
let rec parseSimpleSelector (tokens: Token list) : (SimpleSelector * Token list) option =
    match tokens with
    | Star :: rest -> Some (Universal, rest)
    | Ident name :: rest -> Some (Element name, rest)
    // ... pattern matching on token list
```

**Issues**:
- Two-pass approach (tokenize then parse)
- Still verbose
- Better than HtmlParser but not declarative

## FParsec Alternative

**What is FParsec?**
- Parser combinator library for F#
- Declarative style: describe the grammar, get a parser
- Excellent error messages with position tracking
- Efficient (LL(∞) with backtracking)
- Composable parsers

### Example: CSS Selector with FParsec

**Current (Query.fs): 446 lines**

**With FParsec: ~80 lines**

```fsharp
module QueryParser

open FParsec

// Primitives
let ws = spaces  // whitespace
let str s = pstring s
let identifier = many1Satisfy (fun c -> isLetter c || isDigit c || c = '-' || c = '_')

// Simple selectors
let universal = str "*" >>% Universal
let element = identifier |>> Element
let classSelector = str "." >>. identifier |>> Class
let idSelector = str "#" >>. identifier |>> Id

// Attribute selectors
let attrOperator =
    choice [
        str "~=" >>% Contains
        str "^=" >>% StartsWith
        str "$=" >>% EndsWith
        str "*=" >>% Substring
        str "=" >>% Equals
    ]

let attrValue = between (str "\"") (str "\"") (manySatisfy ((<>) '"'))
              <|> between (str "'") (str "'") (manySatisfy ((<>) '\''))

let attribute =
    between (str "[") (str "]") (
        pipe3
            identifier
            (opt (attrOperator .>> ws))
            (opt attrValue)
            (fun name op value ->
                Attribute {
                    Name = name
                    Op = defaultArg op Exists
                    Value = value
                }))

// Pseudo-classes
let pseudo =
    str ":" >>. identifier |>> function
        | "first-child" -> Pseudo FirstChild
        | "last-child" -> Pseudo LastChild
        | "only-child" -> Pseudo OnlyChild
        | "empty" -> Pseudo Empty
        | name -> failwithf "Unknown pseudo-class: %s" name

// Sequence of simple selectors: div.container#main
let simpleSelector =
    choice [universal; element; classSelector; idSelector; attribute; pseudo]

let sequence = many1 simpleSelector |>> function
    | [single] -> Simple single
    | multiple -> Sequence multiple

// Combinators
let combinator =
    choice [
        str ">" >>% Child
        str "+" >>% NextSibling
        str "~" >>% SubsequentSibling
        spaces1 >>% Descendant  // Implicit descendant
    ]

// Full selector with combinators
let selector =
    let opp = new OperatorPrecedenceParser<Selector, unit, unit>()
    let expr = opp.ExpressionParser

    opp.TermParser <- sequence .>> ws

    opp.AddOperator(InfixOperator(">", ws, 1, Associativity.Left,
        fun left right -> Combinator(left, Child, right)))
    opp.AddOperator(InfixOperator("+", ws, 1, Associativity.Left,
        fun left right -> Combinator(left, NextSibling, right)))
    opp.AddOperator(InfixOperator("~", ws, 1, Associativity.Left,
        fun left right -> Combinator(left, SubsequentSibling, right)))
    opp.AddOperator(InfixOperator(" ", notFollowedBy (anyOf ">+~"), 1, Associativity.Left,
        fun left right -> Combinator(left, Descendant, right)))

    expr

// Main parse function
let parseSelector (input: string) : Selector option =
    match run (selector .>> eof) input with
    | Success(result, _, _) -> Some result
    | Failure(errorMsg, _, _) ->
        printfn "Parse error: %s" errorMsg
        None
```

**Benefits**:
- 80 lines vs 446 lines (5.5x smaller!)
- Declarative grammar description
- Automatic error messages with line/column
- No manual tokenization
- No mutable state
- Easily extensible

### Example: HTML with FParsec

**Current (HtmlParser.fs): 180 lines**

**With FParsec: ~60 lines**

```fsharp
module HtmlParser

open FParsec
open Browser.Dom

let ws = spaces

// Tag name
let tagName = many1Satisfy isLetter

// Attribute: name="value" or name='value' or name
let attrValue =
    between (pchar '"') (pchar '"') (manySatisfy ((<>) '"'))
    <|> between (pchar '\'') (pchar '\'') (manySatisfy ((<>) '\''))
    <|> many1Satisfy (fun c -> c <> ' ' && c <> '>' && c <> '/')

let attribute =
    pipe2
        (many1Satisfy (fun c -> isLetter c || c = '-'))
        (opt (pchar '=' >>. attrValue))
        (fun name value -> (name, defaultArg value ""))

let attributes = many (ws >>. attribute .>> ws)

// Self-closing tag: <img src="..." />
let selfClosingTag =
    between (pchar '<') (pstring "/>") (
        pipe2 tagName attributes (fun name attrs ->
            match name with
            | "img" -> Img attrs
            | _ -> Span (attrs, [])))

// Text content (not in a tag)
let textContent =
    many1Satisfy ((<>) '<') |>> fun text -> Text (text.Trim())

// Forward reference for recursive structure
let element, elementRef = createParserForwardedToRef<Element, unit>()

// Open tag: <div class="container">
let openTag =
    between (pchar '<') (pchar '>') (
        pipe2 tagName attributes (fun name attrs -> (name, attrs)))

// Close tag: </div>
let closeTag name =
    pstring "</" >>. pstring name >>. ws >>. pchar '>'

// Element with children: <div>...</div>
let normalElement =
    openTag >>= fun (name, attrs) ->
        many (ws >>. (element <|> textContent) .>> ws) .>>= fun children ->
            closeTag name >>% (name, attrs, children)
    |>> fun (name, attrs, children) ->
        match name with
        | "div" -> Div (attrs, children)
        | "span" -> Span (attrs, children)
        | "h1" -> H1 (attrs, children)
        | "h2" -> H2 (attrs, children)
        | "h3" -> H3 (attrs, children)
        | "p" -> P (attrs, children)
        | _ -> Span (attrs, children)

// Update forward reference
elementRef := normalElement <|> selfClosingTag

// Parse entire document
let parse html =
    match run (ws >>. many element .>> ws .>> eof) html with
    | Success(elements, _, _) ->
        match elements with
        | [single] -> single
        | multiple -> Div ([], multiple)
    | Failure(errorMsg, _, _) ->
        failwithf "Parse error: %s" errorMsg
```

**Benefits**:
- 60 lines vs 180 lines (3x smaller!)
- No mutable state machine
- Proper error messages
- Cleaner recursion handling
- Easy to extend

### Example: CSS with FParsec

**Current (CssParser.fs): 126 lines of string splitting**

**With FParsec: ~50 lines**

```fsharp
module CssParser

open FParsec

let ws = spaces

// Values
let hexColor =
    pchar '#' >>. many1Satisfy isHex |>> fun hex ->
        // Parse hex digits...
        Color (r, g, b, 255uy)

let namedColor =
    choice [
        pstring "black" >>% Color (0uy, 0uy, 0uy, 255uy)
        pstring "white" >>% Color (255uy, 255uy, 255uy, 255uy)
        pstring "red" >>% Color (255uy, 0uy, 0uy, 255uy)
        // ...
    ]

let number = pfloat
let unit = many1Satisfy isLetter
let length = pipe2 number unit (fun n u -> Length (n, u))

let value =
    choice [
        attempt hexColor
        attempt namedColor
        attempt length
        many1Satisfy (fun c -> c <> ';' && c <> '}') |>> Keyword
    ]

// Selectors
let selector =
    choice [
        pchar '.' >>. many1Satisfy isLetter |>> Class
        pchar '#' >>. many1Satisfy isLetter |>> Id
        pchar '*' >>% Universal
        many1Satisfy isLetter |>> Element
    ]

// Declaration: property: value;
let declaration =
    pipe2
        (many1Satisfy (fun c -> c <> ':') .>> pchar ':' .>> ws)
        (value .>> ws .>> opt (pchar ';'))
        (fun prop value -> { Property = prop.Trim(); Value = value })

// Rule: selector { declarations }
let rule =
    pipe2
        (sepBy1 (selector .>> ws) (pchar ',') .>> ws)
        (between (pchar '{' .>> ws) (pchar '}') (many (ws >>. declaration)))
        (fun selectors decls -> { Selectors = selectors; Declarations = decls })

// Stylesheet: multiple rules
let stylesheet = ws >>. many (rule .>> ws) .>> eof

let parse css =
    match run stylesheet css with
    | Success(rules, _, _) -> rules
    | Failure(errorMsg, _, _) ->
        printfn "CSS parse error: %s" errorMsg
        []
```

**Benefits**:
- 50 lines vs 126 lines (2.5x smaller!)
- Handles nested structures properly
- Can extend to media queries, nested rules, etc.
- Clear grammar specification

## Comparison Table

| Parser | Current | FParsec | Reduction | Style |
|--------|---------|---------|-----------|-------|
| HTML | 180 LOC | 60 LOC | 3x smaller | Imperative → Declarative |
| CSS | 126 LOC | 50 LOC | 2.5x smaller | String splitting → Grammar |
| Query | 446 LOC | 80 LOC | 5.5x smaller | Manual tokenize → Combinators |
| **Total** | **752 LOC** | **190 LOC** | **4x smaller** | |

## Trade-offs

### FParsec Advantages
1. **Concise**: 4x less code
2. **Declarative**: Grammar reads like BNF
3. **Composable**: Build complex parsers from simple ones
4. **Error messages**: Automatic position tracking
5. **Maintainable**: Easy to extend grammar
6. **No mutable state**: Functional style throughout
7. **Tested**: Battle-tested library used in production

### FParsec Disadvantages
1. **Dependency**: Adds NuGet package
2. **Learning curve**: Need to understand parser combinators
3. **Performance**: Slightly slower than hand-written (usually not noticeable)
4. **Binary size**: Adds ~200KB to binary

### Current Manual Approach Advantages
1. **Zero dependencies**: No external libraries
2. **Full control**: Can optimize hot paths
3. **Simple cases**: String splitting works for basic CSS
4. **Educational**: Shows how parsers work

### Current Manual Approach Disadvantages
1. **Verbose**: 4x more code
2. **Error-prone**: Easy to make mistakes
3. **Hard to extend**: Adding features is painful
4. **Mutable state**: Lots of `mutable` variables
5. **Poor errors**: "Expected '>' at position 42" (no context)

## Recommendation

**Use FParsec for all three parsers.**

Why:
1. This is a toy browser - learning tool first, performance second
2. 4x code reduction means faster iteration
3. Better error messages help debugging
4. Easier to extend (e.g., add CSS media queries, HTML5 features)
5. FParsec is well-documented and widely used
6. The dependency is worth it for the quality-of-life improvement

**Migration path**:
1. Add FParsec NuGet package
2. Rewrite CssParser.fs first (simplest case)
3. Then HtmlParser.fs (medium complexity)
4. Finally Query.fs (most complex)
5. Keep old parsers until FParsec versions are tested
6. Delete old code after validation

## Example Migration

```bash
# Add FParsec
dotnet add package FParsec

# Create new files alongside old ones
# CssParser.fs → CssParserFParsec.fs
# HtmlParser.fs → HtmlParserFParsec.fs
# Query.fs → QueryFParsec.fs

# Test in parallel, then swap
```

## Alternative: Parser Generator

Could also consider:
- **fslex/fsyacc**: Traditional lexer/parser generators (like yacc)
- **Piglet**: Another F# parser combinator library
- **Keep manual**: If dependencies are absolutely forbidden

But FParsec is the sweet spot for F#: declarative, composable, no code generation.

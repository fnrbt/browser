/// HTML parser with manual recursive descent
module Browser.HtmlParser

open Browser.Dom

// ============================================================================
// Lexer (character-level)
// ============================================================================

type Token =
    | TOpenTag of name: string * attrs: (string * string) list * selfClosing: bool
    | TCloseTag of name: string
    | TText of string
    | TEof

type LexerState = {
    Input: string
    mutable Pos: int
}

let private atEnd state =
    state.Pos >= state.Input.Length

let private peek state =
    if atEnd state then '\000'
    else state.Input.[state.Pos]

let private advance state =
    let c = peek state
    state.Pos <- state.Pos + 1
    c

let private isWhitespace c =
    c = ' ' || c = '\t' || c = '\n' || c = '\r'

let private isIdentStart c =
    System.Char.IsLetter c

let private isIdentChar c =
    System.Char.IsLetterOrDigit c || c = '-' || c = ':' || c = '_'

let private skipWhitespace state =
    while not (atEnd state) && isWhitespace (peek state) do
        advance state |> ignore

let private readWhile pred state =
    let start = state.Pos
    while not (atEnd state) && pred (peek state) do
        advance state |> ignore
    state.Input.Substring(start, state.Pos - start)

let private readUntil ch state =
    let start = state.Pos
    while not (atEnd state) && peek state <> ch do
        advance state |> ignore
    state.Input.Substring(start, state.Pos - start)

let private expect ch state =
    if peek state <> ch then
        failwithf "Expected '%c' but got '%c' at position %d" ch (peek state) state.Pos
    advance state |> ignore

let private parseAttrValue state =
    skipWhitespace state
    match peek state with
    | '"' ->
        advance state |> ignore
        let value = readUntil '"' state
        advance state |> ignore
        value
    | '\'' ->
        advance state |> ignore
        let value = readUntil '\'' state
        advance state |> ignore
        value
    | _ ->
        readWhile (fun c -> not (isWhitespace c) && c <> '>') state

let private parseAttr state =
    skipWhitespace state
    let name = readWhile isIdentChar state
    skipWhitespace state
    if peek state = '=' then
        advance state |> ignore
        let value = parseAttrValue state
        (name, value)
    else
        (name, "")

let private parseAttrs state =
    let mutable attrs = []
    while not (atEnd state) && peek state <> '>' && peek state <> '/' do
        let attr = parseAttr state
        attrs <- attr :: attrs
        skipWhitespace state
    List.rev attrs

let private skipComment state =
    // Skip past "<!--" ... "-->"
    // We've already consumed '<', now at '!'
    while not (atEnd state) && peek state <> '>' do
        advance state |> ignore
    if not (atEnd state) then advance state |> ignore

let private parseTag state =
    expect '<' state
    if peek state = '!' then
        // HTML comment (<!-- ... -->) or doctype (<!DOCTYPE ...>)
        skipComment state
        TText ""  // Emit empty text (will be filtered)
    elif peek state = '/' then
        advance state |> ignore
        let name = readWhile isIdentChar state
        skipWhitespace state
        expect '>' state
        TCloseTag name
    else
        let name = readWhile isIdentChar state
        let attrs = parseAttrs state
        skipWhitespace state
        if peek state = '/' then
            advance state |> ignore
            skipWhitespace state
            expect '>' state
            TOpenTag (name, attrs, true)
        else
            expect '>' state
            TOpenTag (name, attrs, false)

let private parseText state =
    let text = readUntil '<' state
    TText (text.Trim())

let rec private nextToken state =
    skipWhitespace state
    if atEnd state then TEof
    elif peek state = '<' then
        let tok = parseTag state
        match tok with
        | TText "" -> nextToken state  // Skip empty tokens (e.g. from comments)
        | _ -> tok
    else parseText state

let tokenize input =
    let state = { Input = input; Pos = 0 }
    let rec loop acc =
        let tok = nextToken state
        if tok = TEof then List.rev (tok :: acc)
        else loop (tok :: acc)
    loop []

// ============================================================================
// Parser (token-level, using ParserCombinators)
// ============================================================================

open Browser.ParserCombinators

/// HTML void elements (self-closing, no end tag)
let private htmlVoidElements =
    Set.ofList ["area"; "base"; "br"; "col"; "embed"; "hr"; "img"; "input";
                "link"; "meta"; "source"; "track"; "wbr"]

/// SVG elements that are typically self-closing (no children)
let private svgVoidElements =
    Set.ofList ["circle"; "ellipse"; "line"; "path"; "polygon"; "polyline";
                "rect"; "stop"; "use"; "image"; "animate"; "animateTransform";
                "animateMotion"; "set"]

/// Determine namespace for an element based on tag name and current context
let private getNamespace (tag: string) (parentNs: Namespace) : Namespace =
    match tag.ToLowerInvariant() with
    | "svg" -> SVG
    | "math" -> MathML
    | "foreignobject" when parentNs = SVG -> HTML  // foreignObject switches back to HTML
    | _ -> parentNs  // Inherit from parent

/// Check if element is void (self-closing without end tag)
let private isVoidElement (tag: string) (ns: Namespace) : bool =
    match ns with
    | HTML -> Set.contains (tag.ToLowerInvariant()) htmlVoidElements
    | SVG -> false  // SVG elements can have children unless explicitly self-closed
    | MathML -> false

/// Elements whose opening tag implicitly closes the given parent
let private implicitlyCloses (parentTag: string) (childTag: string) : bool =
    match parentTag, childTag with
    | "head", ("body" | "div" | "p" | "h1" | "h2" | "h3" | "h4" | "h5" | "h6"
              | "ul" | "ol" | "li" | "table" | "form" | "main" | "nav" | "section"
              | "article" | "aside" | "header" | "footer" | "figure") -> true
    | "p", ("p" | "div" | "h1" | "h2" | "h3" | "h4" | "h5" | "h6"
           | "ul" | "ol" | "table" | "form" | "blockquote" | "pre"
           | "header" | "footer" | "section" | "article" | "aside" | "nav"
           | "main" | "figure" | "figcaption" | "details" | "summary") -> true
    | "li", "li" -> true
    | "dt", ("dt" | "dd") -> true
    | "dd", ("dd" | "dt") -> true
    | "th", ("th" | "td") -> true
    | "td", ("td" | "th") -> true
    | "tr", "tr" -> true
    | "thead", ("tbody" | "tfoot") -> true
    | "tbody", ("tbody" | "tfoot") -> true
    | "option", "option" -> true
    | "optgroup", "optgroup" -> true
    | _ -> false

/// Parse element with namespace context
let rec private parseElementNs (ns: Namespace) state =
    match peek state with
    | Some (TText text) when text.Length > 0 ->
        advance state |> ignore
        Text text
    | Some (TOpenTag (name, attrs, true)) ->
        // Self-closing tag (explicit />) - valid in any namespace
        advance state |> ignore
        let elemNs = getNamespace name ns
        Element (name, elemNs, attrs, [])
    | Some (TOpenTag (name, attrs, false)) ->
        advance state |> ignore
        let elemNs = getNamespace name ns
        if isVoidElement name elemNs then
            // Void element (no closing tag needed in HTML)
            Element (name, elemNs, attrs, [])
        else
            // Regular element with children - pass namespace to children
            let children = parseChildrenNs elemNs state (Some name)
            Element (name, elemNs, attrs, children)
    | _ -> failwith "Unexpected token"

/// Parse children with namespace context
and private parseChildrenNs (ns: Namespace) state stopTag =
    let mutable children = []
    let mutable cont = true
    while cont do
        match peek state with
        | Some TEof -> cont <- false
        | Some (TCloseTag name) when Some name = stopTag ->
            advance state |> ignore
            cont <- false
        | Some (TCloseTag _) ->
            // Mismatched close tag - stop parsing this level
            advance state |> ignore
            cont <- false
        | Some (TOpenTag (childName, _, _)) when
            stopTag.IsSome && implicitlyCloses stopTag.Value (childName.ToLowerInvariant()) ->
            // This child tag implicitly closes the parent - stop without consuming
            cont <- false
        | Some (TText _) | Some (TOpenTag _) ->
            children <- parseElementNs ns state :: children
        | _ -> cont <- false
    List.rev children

/// Parse HTML/SVG document
let parse html =
    try
        let tokens = tokenize html
        let state = create tokens
        let rec parseAll acc =
            match peek state with
            | Some TEof -> List.rev acc
            | Some (TText text) when text.Trim().Length = 0 ->
                advance state |> ignore
                parseAll acc
            | _ -> parseAll (parseElementNs HTML state :: acc)
        let children = parseAll []
        match children with
        | [] -> Element ("span", HTML, [], [])
        | [single] -> single
        | multiple -> Element ("div", HTML, [], multiple)
    with ex ->
        printfn "HTML parse error: %s" ex.Message
        Element ("span", HTML, [], [])

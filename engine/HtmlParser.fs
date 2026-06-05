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

let private isAttrNameChar c =
    not (isWhitespace c)
    && c <> '/'
    && c <> '>'
    && c <> '='
    && c <> '"'
    && c <> '\''
    && c <> '<'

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

/// Look up a named HTML entity, returning the decoded string
let private lookupEntity (entity: string) : string option =
    match entity.ToLowerInvariant() with
    | "amp" -> Some "&"
    | "lt" -> Some "<"
    | "gt" -> Some ">"
    | "quot" -> Some "\""
    | "apos" -> Some "'"
    | "nbsp" -> Some "\u00A0"
    | "ndash" -> Some "\u2013"
    | "mdash" -> Some "\u2014"
    | "lsquo" -> Some "\u2018"
    | "rsquo" -> Some "\u2019"
    | "ldquo" -> Some "\u201C"
    | "rdquo" -> Some "\u201D"
    | "bull" -> Some "\u2022"
    | "hellip" -> Some "\u2026"
    | "copy" -> Some "\u00A9"
    | "reg" -> Some "\u00AE"
    | "trade" -> Some "\u2122"
    | "laquo" -> Some "\u00AB"
    | "raquo" -> Some "\u00BB"
    | "times" -> Some "\u00D7"
    | "divide" -> Some "\u00F7"
    | "deg" -> Some "\u00B0"
    | "plusmn" -> Some "\u00B1"
    | "micro" -> Some "\u00B5"
    | "para" -> Some "\u00B6"
    | "middot" -> Some "\u00B7"
    | "frac12" -> Some "\u00BD"
    | "frac14" -> Some "\u00BC"
    | "frac34" -> Some "\u00BE"
    | "euro" -> Some "\u20AC"
    | "pound" -> Some "\u00A3"
    | "yen" -> Some "\u00A5"
    | "cent" -> Some "\u00A2"
    | "rarr" -> Some "\u2192"
    | "larr" -> Some "\u2190"
    | "uarr" -> Some "\u2191"
    | "darr" -> Some "\u2193"
    | _ -> None

/// Decode HTML character entities in a string
let private decodeEntities (text: string) : string =
    if text.IndexOf('&') < 0 then text  // Fast path: no entities
    else
        let sb = System.Text.StringBuilder(text.Length)
        let mutable i = 0
        while i < text.Length do
            if text.[i] = '&' then
                let semiIdx = text.IndexOf(';', i + 1)
                // Check no intervening '&' between this '&' and the semicolon
                let ampIdx = text.IndexOf('&', i + 1)
                let validSemi = semiIdx > i + 1 && semiIdx - i < 12 && (ampIdx < 0 || ampIdx > semiIdx)
                if validSemi then
                    let entity = text.Substring(i + 1, semiIdx - i - 1)
                    let decoded =
                        if entity.Length > 1 && entity.[0] = '#' then
                            // Numeric entity
                            try
                                let codePoint =
                                    if entity.[1] = 'x' || entity.[1] = 'X' then
                                        System.Convert.ToInt32(entity.Substring(2), 16)
                                    else
                                        System.Int32.Parse(entity.Substring(1))
                                Some (System.Char.ConvertFromUtf32(codePoint))
                            with _ -> None
                        else lookupEntity entity
                    match decoded with
                    | Some s ->
                        sb.Append(s) |> ignore
                        i <- semiIdx + 1
                    | None ->
                        sb.Append('&') |> ignore
                        i <- i + 1
                else
                    // No semicolon found nearby — try matching a known entity name
                    // Read alphanumeric chars after &
                    let mutable j = i + 1
                    while j < text.Length && j - i < 10 && System.Char.IsLetter(text.[j]) do
                        j <- j + 1
                    if j > i + 1 then
                        let name = text.Substring(i + 1, j - i - 1)
                        match lookupEntity name with
                        | Some s ->
                            sb.Append(s) |> ignore
                            i <- j
                        | None ->
                            sb.Append('&') |> ignore
                            i <- i + 1
                    else
                        sb.Append('&') |> ignore
                        i <- i + 1
            else
                sb.Append(text.[i]) |> ignore
                i <- i + 1
        sb.ToString()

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
        decodeEntities value
    | '\'' ->
        advance state |> ignore
        let value = readUntil '\'' state
        advance state |> ignore
        decodeEntities value
    | _ ->
        decodeEntities (readWhile (fun c -> not (isWhitespace c) && c <> '>') state)

let private parseAttr state =
    skipWhitespace state
    let name = readWhile isAttrNameChar state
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
        let posBefore = state.Pos
        let attr = parseAttr state
        if fst attr <> "" then
            attrs <- attr :: attrs
        skipWhitespace state
        if state.Pos = posBefore then
            // No progress — skip unrecognized character to avoid infinite loop
            advance state |> ignore
    List.rev attrs

let private skipComment state =
    // Skip past "<!--" ... "-->" or "<!DOCTYPE ...>" etc.
    // We've already consumed '<', now at '!'
    advance state |> ignore  // skip '!'
    if not (atEnd state) && peek state = '-' then
        advance state |> ignore  // skip first '-'
        if not (atEnd state) && peek state = '-' then
            advance state |> ignore  // skip second '-', now inside comment body
            // Scan for "-->" end marker
            let mutable dashes = 0
            let mutable found = false
            while not (atEnd state) && not found do
                let c = advance state
                if c = '-' then dashes <- dashes + 1
                elif c = '>' && dashes >= 2 then found <- true
                else dashes <- 0
        else
            // "<! -" but not "<!--", skip to next '>'
            while not (atEnd state) && peek state <> '>' do advance state |> ignore
            if not (atEnd state) then advance state |> ignore
    else
        // "<!" followed by non-dash (e.g. <!DOCTYPE>), skip to next '>'
        while not (atEnd state) && peek state <> '>' do advance state |> ignore
        if not (atEnd state) then advance state |> ignore

let private parseTag state =
    expect '<' state
    if peek state = '?' then
        // XML processing instruction (<?xml ... ?>), skip to ?>
        let mutable found = false
        while not (atEnd state) && not found do
            if peek state = '?' then
                advance state |> ignore  // skip '?'
                if not (atEnd state) && peek state = '>' then
                    advance state |> ignore  // skip '>'
                    found <- true
            else
                advance state |> ignore
        TText ""  // Emit empty text (will be filtered)
    elif peek state = '!' then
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
    // Don't collapse whitespace here - let the CSS white-space property
    // in the layout engine handle it. This preserves newlines for <pre> elements.
    TText (decodeEntities text)

/// Raw text elements whose content should not be parsed as HTML
let private rawTextElements = Set.ofList ["script"; "style"; "noscript"]

/// Read raw text content until a matching close tag, returning the text
let private readRawUntilClose (state: LexerState) (tagName: string) : string =
    let closeTag = "</" + tagName.ToLower()
    let start = state.Pos
    let mutable found = false
    while not (atEnd state) && not found do
        if state.Pos + closeTag.Length <= state.Input.Length &&
           state.Input.Substring(state.Pos, closeTag.Length).ToLower() = closeTag then
            found <- true
        else
            state.Pos <- state.Pos + 1
    state.Input.Substring(start, state.Pos - start)

let rec private nextToken state =
    if atEnd state then TEof
    elif peek state = '<' then
        let start = state.Pos
        try
            let tok = parseTag state
            match tok with
            | TText "" -> nextToken state  // Skip empty tokens (e.g. from comments)
            | _ -> tok
        with _ ->
            // HTML is error-tolerant; malformed tag-like text must not abort DOM mutation handling.
            state.Pos <- min state.Input.Length (start + 1)
            TText "<"
    else parseText state

let tokenize input =
    let state = { Input = input; Pos = 0 }
    let rec loop acc =
        let tok = nextToken state
        match tok with
        | TEof -> List.rev (tok :: acc)
        | TOpenTag (name, _, false) when Set.contains (name.ToLowerInvariant()) rawTextElements ->
            // Raw text element: read content as raw text (don't parse as HTML)
            let rawContent = readRawUntilClose state (name.ToLowerInvariant())
            // Skip past the close tag that readRawUntilClose stopped at
            if not (atEnd state) then
                let closeTag = "</" + name.ToLowerInvariant()
                if state.Pos + closeTag.Length <= state.Input.Length &&
                   state.Input.Substring(state.Pos, closeTag.Length).ToLower() = closeTag then
                    state.Pos <- state.Pos + closeTag.Length
                    while not (atEnd state) && peek state <> '>' do
                        state.Pos <- state.Pos + 1
                    if not (atEnd state) then
                        state.Pos <- state.Pos + 1 // skip '>'
            let acc = tok :: acc  // Add the open tag
            // For <style>, preserve content as text node; for <script>/<noscript>, discard.
            // The browser currently always runs with scripting enabled, so noscript fallback
            // markup must not become renderable or script-visible DOM content.
            let acc =
                if name.ToLowerInvariant() = "style" && rawContent.Trim().Length > 0 then
                    TText rawContent :: acc
                else
                    acc
            loop (TCloseTag name :: acc)
        | _ -> loop (tok :: acc)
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
    | Some tok -> failwith (sprintf "Unexpected token: %A" tok)
    | None -> failwith "Unexpected end of input"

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
        try
            let rec parseAll acc =
                match peek state with
                | Some TEof -> List.rev acc
                | Some (TText text) when text.Trim().Length = 0 ->
                    advance state |> ignore
                    parseAll acc
                | Some (TCloseTag _) ->
                    // Stray close tag at top level - skip it
                    advance state |> ignore
                    parseAll acc
                | _ -> parseAll (parseElementNs HTML state :: acc)
            let children = parseAll []
            match children with
            | [] -> Element ("span", HTML, [], [])
            | [single] -> single
            | multiple -> Element ("div", HTML, [], multiple)
        with ex ->
            let currentTok =
                match peek state with
                | Some tok -> sprintf "%A" tok
                | None -> "EOF"
            printfn "HTML parse error at token %d/%d (%s): %s" state.Pos state.Tokens.Length currentTok ex.Message
            eprintfn "%s" (ex.ToString())
            Element ("span", HTML, [], [])
    with ex ->
        printfn "HTML parse error before token parse: %s" ex.Message
        eprintfn "%s" (ex.ToString())
        Element ("span", HTML, [], [])

/// Parse an HTML fragment, returning a list of nodes (for innerHTML)
let parseFragment html =
    try
        let tokens = tokenize html
        let state = create tokens
        try
            let rec parseAll acc =
                match peek state with
                | Some TEof -> List.rev acc
                | Some (TCloseTag _) ->
                    advance state |> ignore
                    parseAll acc
                | _ -> parseAll (parseElementNs HTML state :: acc)
            parseAll []
        with ex ->
            let currentTok =
                match peek state with
                | Some tok -> sprintf "%A" tok
                | None -> "EOF"
            printfn "HTML parseFragment error at token %d/%d (%s): %s" state.Pos state.Tokens.Length currentTok ex.Message
            eprintfn "%s" (ex.ToString())
            []
    with ex ->
        printfn "HTML parseFragment error before token parse: %s" ex.Message
        eprintfn "%s" (ex.ToString())
        []

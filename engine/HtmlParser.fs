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
    | TComment of string
    | TEof

type LexerState = {
    Input: string
    mutable Pos: int
}

let private lexAtEnd (state: LexerState) =
    state.Pos >= state.Input.Length

let private lexPeek (state: LexerState) =
    if lexAtEnd state then '\000'
    else state.Input.[state.Pos]

let private lexAdvance (state: LexerState) =
    let c = lexPeek state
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

let private skipWhitespace (state: LexerState) =
    let input = state.Input
    let length = input.Length
    let mutable pos = state.Pos
    while pos < length && isWhitespace input.[pos] do
        pos <- pos + 1
    state.Pos <- pos

let private readWhile pred (state: LexerState) =
    let input = state.Input
    let length = input.Length
    let start = state.Pos
    let mutable pos = start
    while pos < length && pred input.[pos] do
        pos <- pos + 1
    state.Pos <- pos
    input.Substring(start, pos - start)

let private readIdent (state: LexerState) =
    let input = state.Input
    let length = input.Length
    let start = state.Pos
    let mutable pos = start
    while pos < length && isIdentChar input.[pos] do
        pos <- pos + 1
    state.Pos <- pos
    input.Substring(start, pos - start)

let private readAttrName (state: LexerState) =
    let input = state.Input
    let length = input.Length
    let start = state.Pos
    let mutable pos = start
    while pos < length && isAttrNameChar input.[pos] do
        pos <- pos + 1
    state.Pos <- pos
    input.Substring(start, pos - start)

let private readUnquotedAttrValue (state: LexerState) =
    let input = state.Input
    let length = input.Length
    let start = state.Pos
    let mutable pos = start
    while pos < length && not (isWhitespace input.[pos]) && input.[pos] <> '>' do
        pos <- pos + 1
    state.Pos <- pos
    input.Substring(start, pos - start)

let private readUntil ch (state: LexerState) =
    let input = state.Input
    let length = input.Length
    let start = state.Pos
    let mutable pos = start
    while pos < length && input.[pos] <> ch do
        pos <- pos + 1
    state.Pos <- pos
    input.Substring(start, pos - start)

/// C1 control-byte (0x80-0x9F) substitutions for numeric character references,
/// per the HTML standard's "numeric character reference end state" (Windows-1252).
let private c1Replacements =
    dict [
        0x80, 0x20AC; 0x82, 0x201A; 0x83, 0x0192; 0x84, 0x201E; 0x85, 0x2026
        0x86, 0x2020; 0x87, 0x2021; 0x88, 0x02C6; 0x89, 0x2030; 0x8A, 0x0160
        0x8B, 0x2039; 0x8C, 0x0152; 0x8E, 0x017D; 0x91, 0x2018; 0x92, 0x2019
        0x93, 0x201C; 0x94, 0x201D; 0x95, 0x2022; 0x96, 0x2013; 0x97, 0x2014
        0x98, 0x02DC; 0x99, 0x2122; 0x9A, 0x0161; 0x9B, 0x203A; 0x9C, 0x0153
        0x9E, 0x017E; 0x9F, 0x0178
    ]

/// Resolve a numeric character reference code point to a string, applying the
/// HTML standard's fixups: 0 / surrogate / > 0x10FFFF -> U+FFFD; C1 remap.
let private numericRefToString (codePoint: int) : string =
    if codePoint = 0 || codePoint > 0x10FFFF || (codePoint >= 0xD800 && codePoint <= 0xDFFF) then
        "\uFFFD"
    elif codePoint >= 0x80 && codePoint <= 0x9F && c1Replacements.ContainsKey codePoint then
        System.Char.ConvertFromUtf32(c1Replacements.[codePoint])
    else
        System.Char.ConvertFromUtf32(codePoint)

/// Look up a named HTML entity (case-sensitive, full HTML5 set via the BCL).
let private lookupEntity (entity: string) : string option =
    let probe = "&" + entity + ";"
    let decoded = System.Net.WebUtility.HtmlDecode(probe)
    if decoded = probe then None else Some decoded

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
                                Some (numericRefToString codePoint)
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
                    // A bare (semicolon-less) reference followed by '=' is treated as
                    // literal text — this keeps query strings like "?a=1&copy=2" intact
                    // (the HTML attribute ambiguous-ampersand rule).
                    if j > i + 1 && not (j < text.Length && text.[j] = '=') then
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

let private expectChar ch (state: LexerState) =
    if lexPeek state <> ch then
        failwithf "Expected '%c' but got '%c' at position %d" ch (lexPeek state) state.Pos
    lexAdvance state |> ignore

let private parseAttrValue (state: LexerState) =
    skipWhitespace state
    match lexPeek state with
    | '"' ->
        lexAdvance state |> ignore
        let value = readUntil '"' state
        lexAdvance state |> ignore
        decodeEntities value
    | '\'' ->
        lexAdvance state |> ignore
        let value = readUntil '\'' state
        lexAdvance state |> ignore
        decodeEntities value
    | _ ->
        decodeEntities (readUnquotedAttrValue state)

let private parseAttr (state: LexerState) =
    skipWhitespace state
    let name = readAttrName state
    skipWhitespace state
    if lexPeek state = '=' then
        lexAdvance state |> ignore
        let value = parseAttrValue state
        (name, value)
    else
        (name, "")

let private parseAttrs (state: LexerState) =
    let mutable attrs = []
    let mutable cont = true
    while cont do
        let pos = state.Pos
        if pos >= state.Input.Length || state.Input.[pos] = '>' || state.Input.[pos] = '/' then
            cont <- false
        else
            let posBefore = state.Pos
            let attr = parseAttr state
            // Drop duplicate attribute names — the spec keeps the first occurrence.
            if fst attr <> "" && not (attrs |> List.exists (fun (n, _) -> n = fst attr)) then
                attrs <- attr :: attrs
            skipWhitespace state
            if state.Pos = posBefore then
                // No progress — skip unrecognized character to avoid infinite loop
                state.Pos <- min state.Input.Length (state.Pos + 1)
    List.rev attrs

let private skipComment (state: LexerState) =
    // Skip past "<!--" ... "-->" or "<!DOCTYPE ...>" etc.
    // We've already consumed '<', now at '!'
    let input = state.Input
    let length = input.Length
    state.Pos <- min length (state.Pos + 1)  // skip '!'
    if state.Pos < length && input.[state.Pos] = '-' then
        state.Pos <- state.Pos + 1  // skip first '-'
        if state.Pos < length && input.[state.Pos] = '-' then
            state.Pos <- state.Pos + 1  // skip second '-', now inside comment body
            let endIndex = input.IndexOf("-->", state.Pos)
            state.Pos <- if endIndex >= 0 then endIndex + 3 else length
        else
            // "<! -" but not "<!--", skip to next '>'
            let endIndex = input.IndexOf(">", state.Pos)
            state.Pos <- if endIndex >= 0 then endIndex + 1 else length
    elif state.Pos + 7 <= length && input.Substring(state.Pos, 7) = "[CDATA[" then
        // CDATA section (<![CDATA[ ... ]]>). Its body may contain '>' (common in
        // foreign/SVG content), so end at "]]>" rather than the first '>', which would
        // truncate the document. (The body is still skipped, not yet kept as text.)
        let endIndex = input.IndexOf("]]>", state.Pos)
        state.Pos <- if endIndex >= 0 then endIndex + 3 else length
    else
        // "<!" followed by non-dash (e.g. <!DOCTYPE>), skip to next '>'
        let endIndex = input.IndexOf(">", state.Pos)
        state.Pos <- if endIndex >= 0 then endIndex + 1 else length

let private parseTag (state: LexerState) =
    let input = state.Input
    let length = input.Length
    if state.Pos >= length || input.[state.Pos] <> '<' then
        failwithf "Expected '<' at position %d" state.Pos
    state.Pos <- state.Pos + 1
    if state.Pos < length && input.[state.Pos] = '?' then
        // XML processing instruction (<?xml ... ?>), skip to ?>
        let endIndex = input.IndexOf("?>", state.Pos)
        state.Pos <- if endIndex >= 0 then endIndex + 2 else length
        TText ""  // Emit empty text (will be filtered)
    elif state.Pos < length && input.[state.Pos] = '!' then
        // HTML comment (<!-- ... -->) → keep as a Comment node; doctype/CDATA → skip.
        if state.Pos + 2 < length && input.[state.Pos + 1] = '-' && input.[state.Pos + 2] = '-' then
            state.Pos <- state.Pos + 3  // skip "!--"
            let bodyStart = state.Pos
            let endIndex = input.IndexOf("-->", state.Pos)
            let body = if endIndex >= 0 then input.Substring(bodyStart, endIndex - bodyStart) else input.Substring(bodyStart)
            state.Pos <- if endIndex >= 0 then endIndex + 3 else length
            TComment body
        else
            skipComment state
            TText ""  // doctype/CDATA — emit empty text (will be filtered)
    elif state.Pos < length && input.[state.Pos] = '/' then
        state.Pos <- state.Pos + 1
        let name = readIdent state
        skipWhitespace state
        expectChar '>' state
        TCloseTag name
    else
        let name = readIdent state
        let attrs = parseAttrs state
        skipWhitespace state
        if state.Pos < state.Input.Length && state.Input.[state.Pos] = '/' then
            state.Pos <- state.Pos + 1
            skipWhitespace state
            expectChar '>' state
            TOpenTag (name, attrs, true)
        else
            expectChar '>' state
            TOpenTag (name, attrs, false)

let private parseText (state: LexerState) =
    let text = readUntil '<' state
    // Don't collapse whitespace here - let the CSS white-space property
    // in the layout engine handle it. This preserves newlines for <pre> elements.
    TText (decodeEntities text)

/// RAWTEXT elements: content is literal text, entities are NOT decoded.
let private rawTextElements = Set.ofList ["script"; "style"; "noscript"]

/// RCDATA elements: content is text (no nested markup) but character references ARE decoded.
let private rcdataElements = Set.ofList ["title"; "textarea"]

/// Read raw text content until a matching close tag, returning the text
let private readRawUntilClose (state: LexerState) (tagName: string) : string =
    let closeTag = "</" + tagName.ToLowerInvariant()
    let start = state.Pos
    let lowerInput = state.Input.ToLowerInvariant()
    let closeIndex = lowerInput.IndexOf(closeTag, start)
    let finish =
        if closeIndex >= 0 then closeIndex
        else state.Input.Length
    state.Pos <- finish
    state.Input.Substring(start, finish - start)

let rec private nextToken (state: LexerState) =
    if state.Pos >= state.Input.Length then TEof
    elif state.Input.[state.Pos] = '<' then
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

let private tokenizeResizeArray input =
    let state = { Input = input; Pos = 0 }
    let tokens = ResizeArray<Token>()
    let mutable finished = false
    while not finished do
        let tok = nextToken state
        match tok with
        | TEof ->
            tokens.Add tok
            finished <- true
        | TOpenTag (name, _, false) when
            (let l = name.ToLowerInvariant() in Set.contains l rawTextElements || Set.contains l rcdataElements) ->
            // Raw/RCDATA element: read content as text (don't parse nested tags as HTML).
            let lname = name.ToLowerInvariant()
            let rawContent = readRawUntilClose state lname
            // Skip past the close tag that readRawUntilClose stopped at
            if not (lexAtEnd state) then
                let closeTag = "</" + lname
                let lowerInput = state.Input.ToLowerInvariant()
                if state.Pos + closeTag.Length <= state.Input.Length &&
                   lowerInput.IndexOf(closeTag, state.Pos) = state.Pos then
                    state.Pos <- state.Pos + closeTag.Length
                    let endIndex = state.Input.IndexOf(">", state.Pos)
                    state.Pos <- if endIndex >= 0 then endIndex + 1 else state.Input.Length
            tokens.Add tok
            // RCDATA (title/textarea): keep content as a text node with entities decoded.
            // RAWTEXT: <style> kept verbatim; <script>/<noscript> discarded (scripting is on,
            // so noscript fallback markup must not become renderable/script-visible content).
            if Set.contains lname rcdataElements then
                // A single newline immediately after <textarea> is ignored (spec).
                let content =
                    if lname = "textarea" then
                        if rawContent.StartsWith("\r\n") then rawContent.Substring(2)
                        elif rawContent.StartsWith("\n") then rawContent.Substring(1)
                        else rawContent
                    else rawContent
                if content.Length > 0 then tokens.Add (TText (decodeEntities content))
            elif lname = "style" && rawContent.Trim().Length > 0 then
                tokens.Add (TText rawContent)
            tokens.Add (TCloseTag name)
        | _ ->
            tokens.Add tok
    tokens

let private tokenizeArray input =
    tokenizeResizeArray input |> Seq.toArray

let tokenize input =
    tokenizeResizeArray input |> List.ofSeq

let htmlLexerProgressShape (input: string) (limit: int) =
    let state = { Input = input; Pos = 0 }
    let mutable checksum = 0
    let mutable i = 0
    while i < limit && not (lexAtEnd state) do
        let c = lexAdvance state
        checksum <- checksum + int c + state.Pos
        i <- i + 1
    checksum + state.Pos

let private htmlTokenShape token =
    match token with
    | TEof -> 1
    | TText text -> 10 + text.Length
    | TComment body -> 15 + body.Length
    | TCloseTag name -> 20 + name.Length
    | TOpenTag (name, attrs, selfClosing) ->
        30 + name.Length + attrs.Length + (if selfClosing then 1 else 0)

let htmlIndexOfStartShape (input: string) =
    let lowerInput = input.ToLowerInvariant()
    let first = lowerInput.IndexOf("</script>", 0)
    let second = lowerInput.IndexOf("</script>", 8)
    first + second

let htmlRawScriptManualShape (input: string) =
    let state = { Input = input; Pos = 8 }
    let raw = readRawUntilClose state "script"
    raw.Length + state.Pos

let htmlRawScriptShape (input: string) =
    let state = { Input = input; Pos = 0 }
    let token = nextToken state
    let afterOpen = state.Pos
    let raw = readRawUntilClose state "script"
    htmlTokenShape token + afterOpen + raw.Length + state.Pos

let htmlScriptRawStateShape (input: string) =
    let state = { Input = input; Pos = 0 }
    let mutable found = false
    let mutable afterOpen = -1
    let mutable closeIndex = -1
    let mutable afterRead = -1
    let mutable afterSkip = -1
    let mutable rawLength = -1
    while not found && not (lexAtEnd state) do
        match nextToken state with
        | TOpenTag (name, _, false) when name = "script" ->
            found <- true
            afterOpen <- state.Pos
            let closeTag = "</" + name.ToLowerInvariant()
            let lowerInput = state.Input.ToLowerInvariant()
            closeIndex <- lowerInput.IndexOf(closeTag, state.Pos)
            let raw = readRawUntilClose state (name.ToLowerInvariant())
            rawLength <- raw.Length
            afterRead <- state.Pos
            if not (lexAtEnd state) then
                if state.Pos + closeTag.Length <= state.Input.Length &&
                   lowerInput.IndexOf(closeTag, state.Pos) = state.Pos then
                    state.Pos <- state.Pos + closeTag.Length
                    let endIndex = state.Input.IndexOf(">", state.Pos)
                    state.Pos <- if endIndex >= 0 then endIndex + 1 else state.Input.Length
            afterSkip <- state.Pos
        | TEof ->
            found <- true
        | _ -> ()
    afterOpen + closeIndex + afterRead + afterSkip + rawLength

let htmlScriptRawStateComponent (input: string) (part: int) =
    let state = { Input = input; Pos = 0 }
    let mutable found = false
    let mutable afterOpen = -1
    let mutable closeIndex = -1
    let mutable afterRead = -1
    let mutable afterSkip = -1
    let mutable rawLength = -1
    while not found && not (lexAtEnd state) do
        match nextToken state with
        | TOpenTag (name, _, false) when name = "script" ->
            found <- true
            afterOpen <- state.Pos
            let closeTag = "</" + name.ToLowerInvariant()
            let lowerInput = state.Input.ToLowerInvariant()
            closeIndex <- lowerInput.IndexOf(closeTag, state.Pos)
            let raw = readRawUntilClose state (name.ToLowerInvariant())
            rawLength <- raw.Length
            afterRead <- state.Pos
            if not (lexAtEnd state) then
                if state.Pos + closeTag.Length <= state.Input.Length &&
                   lowerInput.IndexOf(closeTag, state.Pos) = state.Pos then
                    state.Pos <- state.Pos + closeTag.Length
                    let endIndex = state.Input.IndexOf(">", state.Pos)
                    state.Pos <- if endIndex >= 0 then endIndex + 1 else state.Input.Length
            afterSkip <- state.Pos
        | TEof ->
            found <- true
        | _ -> ()
    match part with
    | 0 -> afterOpen
    | 1 -> closeIndex
    | 2 -> afterRead
    | 3 -> afterSkip
    | 4 -> rawLength
    | _ -> -1

let tokenizePrefixShape (input: string) (limit: int) =
    let state = { Input = input; Pos = 0 }
    let mutable checksum = 0
    let mutable i = 0
    let mutable done' = false
    while i < limit && not done' do
        let before = state.Pos
        let token = nextToken state
        checksum <- checksum + htmlTokenShape token
        i <- i + 1
        match token with
        | TEof -> done' <- true
        | _ ->
            if state.Pos = before then
                checksum <- checksum + 1000000
                state.Pos <- min state.Input.Length (state.Pos + 1)
    checksum

// ============================================================================
// Parser (token-level, using ParserCombinators)
// ============================================================================

open Browser.ParserCombinators

let private htmlParserAtEnd (state: ParserState<Token>) =
    state.Pos >= state.Tokens.Length

let private htmlPeekToken (state: ParserState<Token>) =
    if htmlParserAtEnd state then TEof
    else state.Tokens.[state.Pos]

let private htmlAdvanceToken (state: ParserState<Token>) =
    let tok = htmlPeekToken state
    if not (htmlParserAtEnd state) then
        state.Pos <- state.Pos + 1
    tok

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
    // HTML §13.2.6.4.7: a start tag for any of these closes an open <p>.
    | "p", ("p" | "div" | "h1" | "h2" | "h3" | "h4" | "h5" | "h6"
           | "ul" | "ol" | "table" | "form" | "blockquote" | "pre"
           | "header" | "footer" | "section" | "article" | "aside" | "nav"
           | "main" | "figure" | "figcaption" | "details" | "summary"
           | "address" | "center" | "dialog" | "dir" | "dl" | "fieldset"
           | "hgroup" | "hr" | "listing" | "menu" | "plaintext" | "search"
           | "xmp") -> true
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
/// HTML formatting elements (per WHATWG): when one of these is closed by a
/// misnested end tag for an ancestor, it is "reconstructed" so following content
/// stays inside it — this is the heart of the adoption-agency behavior.
let private formattingElements =
    Set.ofList [ "a"; "b"; "big"; "code"; "em"; "font"; "i"; "nobr"; "s"; "small"; "strike"; "strong"; "tt"; "u" ]

/// A formatting element to reconstruct: (tag, namespace, attributes), outermost first.
type private Reconstruct = (string * Namespace * (string * string) list) list

// parseElementNs / parseChildrenNs thread the list of currently-open ancestor tags
// (`openTags`) down and return, besides the node(s):
//   - bubbleClose: an end tag that matched an OPEN ANCESTOR and was not consumed —
//     it bubbles up until the matching element consumes it (mis-nested close).
//   - reconstruct: formatting elements that were closed prematurely by such a
//     bubble and must be re-opened for subsequent siblings.
let rec private parseElementNs (ns: Namespace) (state: ParserState<Token>) (openTags: string list)
    : Node * string option * Reconstruct =
    match htmlPeekToken state with
    | TText text when text.Length > 0 ->
        htmlAdvanceToken state |> ignore
        (Text text, None, [])
    | TComment body ->
        htmlAdvanceToken state |> ignore
        (Comment body, None, [])
    | TOpenTag (name, attrs, true) when (getNamespace name ns) <> HTML || isVoidElement name (getNamespace name ns) ->
        // Self-closing `/` honored only for foreign elements and void HTML elements.
        htmlAdvanceToken state |> ignore
        (Element (name, getNamespace name ns, attrs, []), None, [])
    | TOpenTag (name, attrs, _) ->
        htmlAdvanceToken state |> ignore
        let elemNs = getNamespace name ns
        if isVoidElement name elemNs then
            (Element (name, elemNs, attrs, []), None, [])
        else
            let lname = name.ToLowerInvariant()
            let (children, bubble, crec) = parseChildrenNs elemNs state (Some name) (lname :: openTags)
            // A single newline immediately after <pre>/<listing> is ignored (spec).
            let children =
                match lname with
                | "pre" | "listing" ->
                    match children with
                    | Text t :: rest ->
                        let t' = if t.StartsWith("\r\n") then t.Substring(2)
                                 elif t.StartsWith("\n") then t.Substring(1)
                                 else t
                        if t' = "" then rest elif System.Object.ReferenceEquals(t', t) || t' = t then children else Text t' :: rest
                    | _ -> children
                | _ -> children
            let elem = Element (name, elemNs, attrs, children)
            // If a mis-nested ancestor close cut this element short and it is a
            // formatting element, mark it for reconstruction (prepend = outermost first).
            let reconstruct =
                if bubble.IsSome && formattingElements.Contains lname then (name, elemNs, attrs) :: crec
                else crec
            (elem, bubble, reconstruct)
    | TEof -> failwith "Unexpected end of input"
    | tok -> failwith (sprintf "Unexpected token: %A" tok)

/// Parse children with namespace context. Returns (children, bubbleClose, reconstruct).
and private parseChildrenNs (ns: Namespace) (state: ParserState<Token>) stopTag (openTags: string list)
    : Node list * string option * Reconstruct =
    let children = ResizeArray<Node>()
    let mutable cont = true
    let mutable bubble = None
    let mutable pendingReconstruct : Reconstruct = []
    // Reconstruct a chain of formatting elements [outer..inner], parsing subsequent
    // content into the innermost until it (or an ancestor) closes.
    let rec buildReconstructed (recon: Reconstruct) : Node * string option * Reconstruct =
        match recon with
        | [] -> failwith "unreachable"
        | [ (tag, tns, tattrs) ] ->
            let (kids, b, r) = parseChildrenNs tns state (Some tag) (tag.ToLowerInvariant() :: openTags)
            (Element (tag, tns, tattrs, kids), b, r)
        | (tag, tns, tattrs) :: rest ->
            let (inner, b, r) = buildReconstructed rest
            (Element (tag, tns, tattrs, [inner]), b, r)
    while cont do
        match htmlPeekToken state with
        | TEof -> cont <- false
        | TCloseTag name when
            (match stopTag with
             | Some expected -> System.String.Equals(name, expected, System.StringComparison.OrdinalIgnoreCase)
             | None -> false) ->
            // Matching end tag: consume and stop.
            htmlAdvanceToken state |> ignore
            cont <- false
        | TCloseTag name when List.contains (name.ToLowerInvariant()) openTags ->
            // End tag for an OPEN ANCESTOR (mis-nested). Do NOT consume — bubble it up
            // so the matching ancestor closes; the formatting elements between here and
            // it get reconstructed.
            bubble <- Some (name.ToLowerInvariant())
            cont <- false
        | TCloseTag _ ->
            // Truly stray end tag — ignore it and keep parsing.
            htmlAdvanceToken state |> ignore
        | TOpenTag (childName, _, _) when
            stopTag.IsSome && implicitlyCloses stopTag.Value (childName.ToLowerInvariant()) ->
            cont <- false
        | TText _ | TComment _ | TOpenTag _ ->
            if not (List.isEmpty pendingReconstruct) then
                // Re-open the active formatting elements before inserting content.
                let (node, b, r) = buildReconstructed pendingReconstruct
                children.Add node
                pendingReconstruct <- []
                match b with
                | Some t when (match stopTag with Some e -> System.String.Equals(t, e, System.StringComparison.OrdinalIgnoreCase) | None -> false) ->
                    htmlAdvanceToken state |> ignore  // consume our own matching close
                    pendingReconstruct <- r
                    cont <- false
                | Some t -> bubble <- Some t; pendingReconstruct <- r; cont <- false
                | None -> pendingReconstruct <- r
            else
                let (child, cbubble, crec) = parseElementNs ns state openTags
                children.Add child
                match cbubble with
                | Some t when (match stopTag with Some e -> System.String.Equals(t, e, System.StringComparison.OrdinalIgnoreCase) | None -> false) ->
                    // The bubbled close is OUR end tag: consume it and stop; pass the
                    // prematurely-closed formatting elements up for the parent to reopen.
                    htmlAdvanceToken state |> ignore
                    pendingReconstruct <- crec
                    cont <- false
                | Some t ->
                    // Bubbles past us too — propagate.
                    bubble <- Some t
                    pendingReconstruct <- crec
                    cont <- false
                | None ->
                    // Child closed normally but may have left formatting elements to
                    // reconstruct for following siblings.
                    pendingReconstruct <- crec
    (List.ofSeq children, bubble, pendingReconstruct)

/// Normalize the parsed top-level nodes into the implied document structure
/// html > (head, body), per WHATWG tree construction. A document that already has
/// a single <html> root is kept as-is (well-formed). Otherwise head-content tags
/// (title/base/link/meta/style) go into <head>, everything else into <body>;
/// explicit top-level <head>/<body> are reused.
let private isHeadContent (n: Node) =
    match n with
    | Element (("title" | "base" | "link" | "meta" | "style"), _, _, _) -> true
    | _ -> false

let private ensureDocumentStructure (topLevel: Node list) : Node =
    match topLevel with
    | [ (Element ("html", _, _, _)) as html ] -> html
    | _ ->
        let existingHead = topLevel |> List.tryPick (function Element ("head", _, _, _) as h -> Some h | _ -> None)
        let existingBody = topLevel |> List.tryPick (function Element ("body", _, _, _) as b -> Some b | _ -> None)
        // If an <html> element exists among several top-level nodes, fold its children in.
        let topLevel =
            topLevel |> List.collect (function Element ("html", _, _, kids) -> kids | n -> [n])
        let loose = topLevel |> List.filter (function Element (("head" | "body"), _, _, _) -> false | _ -> true)
        let looseHead, looseBody = loose |> List.partition isHeadContent
        let head =
            match existingHead with
            | Some (Element ("head", ns, attrs, kids)) -> Element ("head", ns, attrs, kids @ looseHead)
            | _ -> Element ("head", HTML, [], looseHead)
        let body =
            match existingBody with
            | Some (Element ("body", ns, attrs, kids)) -> Element ("body", ns, attrs, looseBody @ kids)
            | _ -> Element ("body", HTML, [], looseBody)
        Element ("html", HTML, [], [head; body])

/// Foster parenting (WHATWG tree construction): content that ends up as a direct
/// child of a <table> but is not table content (a row/section/caption/col, or
/// whitespace) is moved to just BEFORE the table in its parent. Post-parse tree
/// transform; a no-op for tables whose direct children are all table content.
let private isTableChildContent (n: Node) =
    match n with
    | Element (("tr" | "thead" | "tbody" | "tfoot" | "caption" | "colgroup" | "col"), _, _, _) -> true
    | Text s when s.Trim().Length = 0 -> true   // inter-element whitespace stays
    | Comment _ -> true
    | _ -> false

let rec private fosterParent (node: Node) : Node =
    match node with
    | Element (tag, ns, attrs, kids) ->
        let kids = kids |> List.map fosterParent
        let newKids =
            kids |> List.collect (function
                | Element ("table", tns, tattrs, tkids) ->
                    let fostered, kept = tkids |> List.partition (fun n -> not (isTableChildContent n))
                    fostered @ [ Element ("table", tns, tattrs, kept) ]
                | child -> [child])
        Element (tag, ns, attrs, newKids)
    | _ -> node

/// Parse HTML/SVG document
let parse html =
    try
        let state = tokenizeArray html |> createArray
        // Accumulate top-level nodes outside the inner try so a mid-parse throw can still
        // return everything parsed so far rather than collapsing the whole document.
        let children = ResizeArray<Node>()
        (try
            let mutable finished = false
            while not finished do
                match htmlPeekToken state with
                | TEof -> finished <- true
                | TText text when text.Trim().Length = 0 ->
                    htmlAdvanceToken state |> ignore
                | TCloseTag _ ->
                    // Stray close tag at top level - skip it
                    htmlAdvanceToken state |> ignore
                | _ ->
                    // At the document level there are no open ancestors, so a bubbled
                    // ancestor close / reconstruct is vanishingly rare here; ignore them.
                    let (node, _, _) = parseElementNs HTML state []
                    children.Add node
         with ex ->
            let currentTok =
                match htmlPeekToken state with
                | TEof -> "EOF"
                | tok -> sprintf "%A" tok
            printfn "HTML parse error at token %d/%d (%s): %s" state.Pos state.Tokens.Length currentTok ex.Message
            eprintfn "%s" (ex.ToString()))
        // Build a valid document from whatever was parsed (possibly partial) — the WHATWG
        // parser never aborts the tree, so a throw must not discard already-parsed content.
        ensureDocumentStructure (List.ofSeq children) |> fosterParent
    with ex ->
        // Tokenization itself failed — return an empty but valid html/head/body document
        // rather than a bare <span>.
        printfn "HTML parse error before token parse: %s" ex.Message
        eprintfn "%s" (ex.ToString())
        ensureDocumentStructure [] |> fosterParent

/// Parse an HTML fragment, returning a list of nodes (for innerHTML)
let parseFragment html =
    try
        let state = tokenizeArray html |> createArray
        try
            let children = ResizeArray<Node>()
            let mutable finished = false
            while not finished do
                match htmlPeekToken state with
                | TEof -> finished <- true
                | TCloseTag _ ->
                    htmlAdvanceToken state |> ignore
                | _ ->
                    let (node, _, _) = parseElementNs HTML state []
                    children.Add node
            List.ofSeq children
        with ex ->
            let currentTok =
                match htmlPeekToken state with
                | TEof -> "EOF"
                | tok -> sprintf "%A" tok
            printfn "HTML parseFragment error at token %d/%d (%s): %s" state.Pos state.Tokens.Length currentTok ex.Message
            eprintfn "%s" (ex.ToString())
            []
    with ex ->
        printfn "HTML parseFragment error before token parse: %s" ex.Message
        eprintfn "%s" (ex.ToString())
        []

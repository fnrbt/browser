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
    | TDoctype of name: string * publicId: string option * systemId: string option * forceQuirks: bool
    | TEof

type LexerState = {
    mutable Input: string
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
    let mutable uppercase = false
    while pos < length && isAttrNameChar input.[pos] do
        if input.[pos] >= 'A' && input.[pos] <= 'Z' then uppercase <- true
        pos <- pos + 1
    state.Pos <- pos
    if uppercase then
        System.String(Array.init (pos - start) (fun i ->
            let c = input.[start + i]
            if c >= 'A' && c <= 'Z' then char (int c + 32) else c))
    else input.Substring(start, pos - start)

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
let private c1Replacement codePoint =
    match codePoint with
    | 0x80 -> Some 0x20AC | 0x82 -> Some 0x201A | 0x83 -> Some 0x0192
    | 0x84 -> Some 0x201E | 0x85 -> Some 0x2026 | 0x86 -> Some 0x2020
    | 0x87 -> Some 0x2021 | 0x88 -> Some 0x02C6 | 0x89 -> Some 0x2030
    | 0x8A -> Some 0x0160 | 0x8B -> Some 0x2039 | 0x8C -> Some 0x0152
    | 0x8E -> Some 0x017D | 0x91 -> Some 0x2018 | 0x92 -> Some 0x2019
    | 0x93 -> Some 0x201C | 0x94 -> Some 0x201D | 0x95 -> Some 0x2022
    | 0x96 -> Some 0x2013 | 0x97 -> Some 0x2014 | 0x98 -> Some 0x02DC
    | 0x99 -> Some 0x2122 | 0x9A -> Some 0x0161 | 0x9B -> Some 0x203A
    | 0x9C -> Some 0x0153 | 0x9E -> Some 0x017E | 0x9F -> Some 0x0178
    | _ -> None

/// Resolve a numeric character reference code point to a string, applying the
/// HTML standard's fixups: 0 / surrogate / > 0x10FFFF -> U+FFFD; C1 remap.
let private numericRefToString (codePoint: int) : string =
    if codePoint = 0 || codePoint > 0x10FFFF || (codePoint >= 0xD800 && codePoint <= 0xDFFF) then
        "\uFFFD"
    else
        match c1Replacement codePoint with
        | Some replacement -> System.Char.ConvertFromUtf32(replacement)
        | None -> System.Char.ConvertFromUtf32(codePoint)

/// Look up a named HTML entity (case-sensitive, full HTML5 set via the BCL).
let private lookupEntity (entity: string) : string option =
    let probe = "&" + entity + ";"
    let decoded = System.Net.WebUtility.HtmlDecode(probe)
    if decoded = probe then None else Some decoded

/// Decode HTML character entities in a string
let private decodeEntities (text: string) : string =
    let replaceNulls (s: string) = s.Replace("\u0000", "\uFFFD")
    if text.IndexOf('&') < 0 then replaceNulls text  // Fast path: no entities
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
                            with
                            | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
                            | _ -> None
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
                sb.Append(if text.[i] = '\u0000' then '\uFFFD' else text.[i]) |> ignore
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
            if fst attr <> "" &&
               not (attrs |> List.exists (fun (n, _) -> System.String.Equals(n, fst attr, System.StringComparison.OrdinalIgnoreCase))) then
                attrs <- attr :: attrs
            skipWhitespace state
            if state.Pos = posBefore then
                // No progress — skip unrecognized character to avoid infinite loop
                state.Pos <- min state.Input.Length (state.Pos + 1)
    List.rev attrs

/// Parse the attributes between a start tag's name and its closing delimiter.
let parseTagAttributes source = parseAttrs { Input = source; Pos = 0 }

/// Pull the quoted strings ('...' or "...") out of a doctype tail, in order.
let private extractQuotedStrings (s: string) : string list =
    let result = ResizeArray<string>()
    let mutable i = 0
    while i < s.Length do
        let c = s.[i]
        if c = '"' || c = '\'' then
            let close = s.IndexOf(c, i + 1)
            if close >= 0 then
                result.Add(s.Substring(i + 1, close - i - 1))
                i <- close + 1
            else i <- s.Length
        else i <- i + 1
    List.ofSeq result

/// Parse a doctype tail (everything after "<!doctype", before ">") into a token.
let private parseDoctypeTail (inner: string) : Token =
    let s = inner.Trim()
    let parts = s.Split([|' '; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
    let name = if parts.Length > 0 then parts.[0].ToLowerInvariant() else ""
    let lower = s.ToLowerInvariant()
    let publicId, systemId =
        if lower.Contains("public") then
            match extractQuotedStrings (s.Substring(lower.IndexOf("public") + 6)) with
            | p :: sys :: _ -> (Some p, Some sys)
            | [p] -> (Some p, None)
            | [] -> (None, None)
        elif lower.Contains("system") then
            match extractQuotedStrings (s.Substring(lower.IndexOf("system") + 6)) with
            | sys :: _ -> (None, Some sys)
            | [] -> (None, None)
        else (None, None)
    TDoctype (name, publicId, systemId, false)

let private parseTag (state: LexerState) =
    let input = state.Input
    let length = input.Length
    if state.Pos >= length || input.[state.Pos] <> '<' then
        failwithf "Expected '<' at position %d" state.Pos
    state.Pos <- state.Pos + 1
    if state.Pos < length && input.[state.Pos] = '?' then
        // "<?" starts a bogus comment (HTML §13.2.5.6): its data is the text from the '?' up to
        // the first '>'. Lit marks child parts with "<?lit$N$>" and finds them by that data; skipping
        // to "?>" swallowed the rest of each template.
        let bodyStart = state.Pos
        let endIndex = input.IndexOf('>', state.Pos)
        let body = if endIndex >= 0 then input.Substring(bodyStart, endIndex - bodyStart) else input.Substring(bodyStart)
        state.Pos <- if endIndex >= 0 then endIndex + 1 else length
        TComment body
    elif state.Pos < length && input.[state.Pos] = '!' then
        // HTML comment (<!-- ... -->) → keep as a Comment node; CDATA → text.
        if state.Pos + 2 < length && input.[state.Pos + 1] = '-' && input.[state.Pos + 2] = '-' then
            state.Pos <- state.Pos + 3  // skip "!--"
            let bodyStart = state.Pos
            let endIndex = input.IndexOf("-->", state.Pos)
            let body = if endIndex >= 0 then input.Substring(bodyStart, endIndex - bodyStart) else input.Substring(bodyStart)
            state.Pos <- if endIndex >= 0 then endIndex + 3 else length
            TComment body
        elif state.Pos + 8 <= length && input.Substring(state.Pos, 8) = "![CDATA[" then
            state.Pos <- state.Pos + 8
            let bodyStart = state.Pos
            let endIndex = input.IndexOf("]]>", state.Pos)
            let body = if endIndex >= 0 then input.Substring(bodyStart, endIndex - bodyStart) else input.Substring(bodyStart)
            state.Pos <- if endIndex >= 0 then endIndex + 3 else length
            TText body
        elif state.Pos + 8 <= length &&
             input.Substring(state.Pos, 8).ToLowerInvariant() = "!doctype" then
            // <!doctype ...> — capture name/public/system for quirks detection.
            state.Pos <- state.Pos + 8  // skip "!doctype"
            let endIndex = input.IndexOf(">", state.Pos)
            let inner = if endIndex >= 0 then input.Substring(state.Pos, endIndex - state.Pos)
                        else input.Substring(state.Pos)
            state.Pos <- if endIndex >= 0 then endIndex + 1 else length
            parseDoctypeTail inner
        else
            // Any other "<!...>" is a bogus comment: its text up to the first '>' ("<!>"
            // is an empty comment; Svelte marks its anchors with them).
            state.Pos <- state.Pos + 1  // skip '!'
            let bodyStart = state.Pos
            let endIndex = input.IndexOf(">", state.Pos)
            let body = if endIndex >= 0 then input.Substring(bodyStart, endIndex - bodyStart) else input.Substring(bodyStart)
            state.Pos <- if endIndex >= 0 then endIndex + 1 else length
            TComment body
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
let private rawTextElements = Set.ofList ["script"; "style"; "noscript"; "xmp"; "iframe"; "noembed"; "noframes"]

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
        with
        | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
        | _ ->
            // HTML is error-tolerant; malformed tag-like text must not abort DOM mutation handling.
            state.Pos <- min state.Input.Length (start + 1)
            TText "<"
    else parseText state

type private PendingTokens = {
    mutable First: Token
    mutable Second: Token
}

let private classicScriptType (kind: string option) =
    match kind with
    | None -> true
    | Some value ->
        let mime = value.Trim().Split(';').[0].Trim().ToLowerInvariant()
        List.contains mime [
            ""; "text/javascript"; "application/javascript"; "text/ecmascript";
            "application/ecmascript"; "application/x-javascript"; "text/x-javascript";
            "text/jscript"; "text/livescript";
            "text/javascript1.0"; "text/javascript1.1"; "text/javascript1.2";
            "text/javascript1.3"; "text/javascript1.4"; "text/javascript1.5"
        ]

type ScriptKind = Classic | Module | NoModuleClassic | DataBlock

/// HTML "the script's type" is "importmap" (a data block for ScriptKind).
let isImportMapType (kind: string option) =
    match kind with
    | Some value -> value.Trim().ToLowerInvariant() = "importmap"
    | None -> false

let scriptKind (kind: string option) noModule =
    match kind with
    | Some value when value.Trim().Equals("module", System.StringComparison.OrdinalIgnoreCase) -> Module
    | _ when classicScriptType kind -> if noModule then NoModuleClassic else Classic
    | _ -> DataBlock

/// Pull one tree-construction token, buffering raw-text content and its closing
/// tag. In particular, the lexer does not inspect anything after a script close
/// until the caller resumes it.
let private nextTreeToken keepScript (state: LexerState) (pending: PendingTokens) =
    match pending.First with
    | TEof ->
        let tok = nextToken state
        match tok with
        | TOpenTag (name, _, false) when
            (let l = name.ToLowerInvariant() in Set.contains l rawTextElements || Set.contains l rcdataElements) ->
            let lname = name.ToLowerInvariant()
            let rawContent = readRawUntilClose state lname
            if not (lexAtEnd state) then
                let closeTag = "</" + lname
                let lowerInput = state.Input.ToLowerInvariant()
                if state.Pos + closeTag.Length <= state.Input.Length &&
                   lowerInput.IndexOf(closeTag, state.Pos) = state.Pos then
                    state.Pos <- state.Pos + closeTag.Length
                    let endIndex = state.Input.IndexOf(">", state.Pos)
                    state.Pos <- if endIndex >= 0 then endIndex + 1 else state.Input.Length
            if Set.contains lname rcdataElements then
                let content =
                    if lname = "textarea" then
                        if rawContent.StartsWith("\r\n") then rawContent.Substring(2)
                        elif rawContent.StartsWith("\n") then rawContent.Substring(1)
                        else rawContent
                    else rawContent
                if content.Length > 0 then pending.First <- TText (decodeEntities content)
            // Without keepScript the page's scripts run from their own list, so executable script
            // text is left out; a data block (type="application/json", "isodata", ...) never runs and
            // pages read it through the DOM (preactjs.com's prerender-data).
            elif lname <> "noscript" && rawContent.Length > 0
                 && (lname <> "script" || keepScript
                     || (match tok with
                         | TOpenTag (_, attrs, _) ->
                             let attr k = attrs |> List.tryPick (fun (n: string, v) -> if n.ToLowerInvariant() = k then Some v else None)
                             scriptKind (attr "type") false = DataBlock
                         | _ -> false)) then
                pending.First <- TText rawContent
            match pending.First with
            | TEof -> pending.First <- TCloseTag name
            | _ -> pending.Second <- TCloseTag name
            tok
        | _ -> tok
    | token ->
        pending.First <- pending.Second
        pending.Second <- TEof
        token

// HTML input stream preprocessing precedes tokenization, not entity decoding.
let private normalizeInput (html: string) =
    if html.IndexOf('\r') < 0 then html
    else html.Replace("\r\n", "\n").Replace("\r", "\n")

let private tokenizeResizeArray keepScript input =
    let state = { Input = normalizeInput input; Pos = 0 }
    let pending = { First = TEof; Second = TEof }
    let tokens = ResizeArray<Token>()
    let mutable finished = false
    while not finished do
        let tok = nextTreeToken keepScript state pending
        tokens.Add tok
        if tok = TEof then finished <- true
    tokens

let private tokenizeArray input =
    tokenizeResizeArray false input |> Seq.toArray

let tokenize input =
    tokenizeResizeArray false input |> List.ofSeq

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
    | TDoctype (name, publicId, systemId, forceQuirks) ->
        18 + name.Length + (publicId |> Option.map String.length |> Option.defaultValue 0) + (systemId |> Option.map String.length |> Option.defaultValue 0) + (if forceQuirks then 1 else 0)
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

// ============================================================================
// WHATWG tree construction — insertion-mode state machine
// ============================================================================
// A from-scratch implementation of HTML §13.2.6: a stack of open elements, a
// list of active formatting elements, the adoption agency, foster parenting,
// and the insertion-mode dispatch. Builds an internal MUTABLE tree (the spec's
// algorithm reparents nodes), then freezes it to the engine's immutable
// Dom.Node. Replaces the recursive-descent builder above.

let private ln (s: string) = s.ToLowerInvariant()

let private svgAttributeNameAdjustments =
    Map.ofList [
        "attributename", "attributeName"
        "attributetype", "attributeType"
        "basefrequency", "baseFrequency"
        "baseprofile", "baseProfile"
        "calcmode", "calcMode"
        "clippathunits", "clipPathUnits"
        "diffuseconstant", "diffuseConstant"
        "edgemode", "edgeMode"
        "filterunits", "filterUnits"
        "glyphref", "glyphRef"
        "gradienttransform", "gradientTransform"
        "gradientunits", "gradientUnits"
        "kernelmatrix", "kernelMatrix"
        "kernelunitlength", "kernelUnitLength"
        "keypoints", "keyPoints"
        "keysplines", "keySplines"
        "keytimes", "keyTimes"
        "lengthadjust", "lengthAdjust"
        "limitingconeangle", "limitingConeAngle"
        "markerheight", "markerHeight"
        "markerunits", "markerUnits"
        "markerwidth", "markerWidth"
        "maskcontentunits", "maskContentUnits"
        "maskunits", "maskUnits"
        "numoctaves", "numOctaves"
        "pathlength", "pathLength"
        "patterncontentunits", "patternContentUnits"
        "patterntransform", "patternTransform"
        "patternunits", "patternUnits"
        "pointsatx", "pointsAtX"
        "pointsaty", "pointsAtY"
        "pointsatz", "pointsAtZ"
        "preservealpha", "preserveAlpha"
        "preserveaspectratio", "preserveAspectRatio"
        "primitiveunits", "primitiveUnits"
        "refx", "refX"
        "refy", "refY"
        "repeatcount", "repeatCount"
        "repeatdur", "repeatDur"
        "requiredextensions", "requiredExtensions"
        "requiredfeatures", "requiredFeatures"
        "specularconstant", "specularConstant"
        "specularexponent", "specularExponent"
        "spreadmethod", "spreadMethod"
        "startoffset", "startOffset"
        "stddeviation", "stdDeviation"
        "stitchtiles", "stitchTiles"
        "surfacescale", "surfaceScale"
        "systemlanguage", "systemLanguage"
        "tablevalues", "tableValues"
        "targetx", "targetX"
        "targety", "targetY"
        "textlength", "textLength"
        "viewbox", "viewBox"
        "viewtarget", "viewTarget"
        "xchannelselector", "xChannelSelector"
        "ychannelselector", "yChannelSelector"
        "zoomandpan", "zoomAndPan"
    ]

let private adjustSvgAttrs attrs =
    attrs
    |> List.map (fun (name, value) ->
        match svgAttributeNameAdjustments.TryFind(ln name) with
        | Some adjusted -> (adjusted, value)
        | None -> (name, value))

/// The tree builder retains only open-element/formatting metadata. Its children
/// are views of the actual mutable DOM, not a second tree of parsed content.
type private TbKind = Document | Elem | Txt | Cmt | Marker

type private TreeContext = {
    Factory: Browser.MutableDom.NodeFactory
    Nodes: System.Collections.Generic.Dictionary<int, TbNode>
}

and [<AllowNullLiteral>] private TbNode(kind: TbKind, name: string, ns: Namespace, attrs: (string * string) list) as self =
    let mutable backing : Browser.MutableDom.DomNode option = None
    let mutable context : TreeContext option = None
    let mutable attributes = attrs
    let children = TbChildren(self)
    member val Kind = kind
    member val Name : string = name with get, set
    member val Ns : Namespace = ns with get, set
    member _.Attrs
        with get () =
            match backing with
            | Some n ->
                match n.kind with
                | Browser.MutableDom.ElementNode (_, values, _, _) -> Map.toList values
                | _ -> attributes
            | None -> attributes
        and set value =
            attributes <- value
            match backing with
            | Some n ->
                for (key, v) in value do Browser.MutableDom.setAttribute n key v
            | None -> ()
    member _.Children = children
    // Static parses and not-yet-bound formatting clones use these links. Live
    // nodes read the DOM links so script edits during a parser pause are visible.
    member val DetachedParent: TbNode = null with get, set
    member val DetachedPrevious: TbNode = null with get, set
    member val DetachedNext: TbNode = null with get, set
    member _.Parent : TbNode =
        if not (isNull self.DetachedParent) then self.DetachedParent
        else
            match backing with
            | Some n when n.parent.IsSome -> self.Wrap n.parent.Value
            | _ -> null
    member val Text = System.Text.StringBuilder()
    member _.Backing = backing
    member _.Context = context
    member _.Bind(ctx: TreeContext) =
        match context with
        | Some old when not (obj.ReferenceEquals(old, ctx)) -> invalidOp "Cannot move parser nodes between documents"
        | Some _ -> ()
        | None ->
            let node =
                match kind with
                | Txt -> Browser.MutableDom.createText ctx.Factory (self.Text.ToString())
                | Cmt -> Browser.MutableDom.createComment ctx.Factory (self.Text.ToString())
                | _ -> Browser.MutableDom.createElementNs ctx.Factory name ns attrs
            backing <- Some node
            context <- Some ctx
            ctx.Nodes.Add(node.id, self)
            while not (isNull children.DetachedFirst) do
                let child = children.DetachedFirst
                children.UnlinkDetached child
                children.Add child
    member _.Wrap(n: Browser.MutableDom.DomNode) =
        match context with
        | None -> invalidOp "Unbound parser node"
        | Some ctx ->
            match ctx.Nodes.TryGetValue n.id with
            | true, wrapped -> wrapped
            | _ ->
                let kind, name, attrs =
                    match n.kind with
                    | Browser.MutableDom.TextNode _ -> Txt, "#text", []
                    | Browser.MutableDom.CommentNode _ -> Cmt, "#comment", []
                    | Browser.MutableDom.ElementNode (tag, values, _, _) -> Elem, tag, Map.toList values
                let wrapped = TbNode(kind, name, n.namespaceKind, attrs)
                wrapped.Attach(ctx, n)
                wrapped
    member _.Attach(ctx: TreeContext, n: Browser.MutableDom.DomNode) =
        backing <- Some n
        context <- Some ctx
        ctx.Nodes.Add(n.id, self)
    member _.TextValue =
        match backing with
        | Some { kind = Browser.MutableDom.TextNode text } -> text
        | Some { kind = Browser.MutableDom.CommentNode text } -> text
        | _ -> self.Text.ToString()
    member _.AppendText(s: string) =
        match backing with
        | Some n -> Browser.MutableDom.setText n (self.TextValue + s)
        | None -> self.Text.Append(s) |> ignore

and private TbChildren(owner: TbNode) =
    let mutable first: TbNode = null
    let mutable last: TbNode = null
    member _.DetachedFirst = first
    member _.UnlinkDetached(child: TbNode) =
        let previous, next = child.DetachedPrevious, child.DetachedNext
        if isNull previous then first <- next else previous.DetachedNext <- next
        if isNull next then last <- previous else next.DetachedPrevious <- previous
        child.DetachedParent <- null
        child.DetachedPrevious <- null
        child.DetachedNext <- null
    member _.Container =
        match owner.Backing with
        | Some n when n.namespaceKind = HTML && owner.Name = "template" ->
            match n.templateContent with
            | Some content -> Some content
            | None -> invalidOp "HTML template has no content fragment"
        | Some n -> Some n
        | None -> None
    member self.First : TbNode =
        match self.Container with
        | Some parent -> match parent.firstChild with Some n -> owner.Wrap n | None -> null
        | None -> first
    member self.PreviousBefore(reference: TbNode) : TbNode =
        match self.Container with
        | Some parent ->
            let previous = if isNull reference then parent.lastChild else reference.Backing.Value.previousSibling
            match previous with Some n -> owner.Wrap n | None -> null
        | None -> if isNull reference then last else reference.DetachedPrevious
    member self.InsertBefore(reference: TbNode, child: TbNode) =
        match self.Container with
        | Some parent ->
            // A node is made in its intended parent's node document: inside a template, the
            // content's inert document (HTML §13.2.6.1, "create an element for a token").
            let tree = owner.Context.Value
            let document =
                if Browser.MutableDom.nodeKind parent = 9 then Some parent else parent.ownerDocument
            if child.Context.IsNone then
                Browser.MutableDom.withFactoryOwner tree.Factory
                    (match document with Some _ -> document | None -> tree.Factory.ownerDocument)
                    (fun () -> child.Bind tree)
            else child.Bind tree
            match document, child.Backing with
            | Some doc, Some node when not (node.ownerDocument |> Option.exists (fun d -> obj.ReferenceEquals(d, doc))) ->
                Browser.MutableDom.adoptInto tree.Factory doc node
            | _ -> ()
            if isNull reference then Browser.MutableDom.appendChild parent child.Backing.Value
            else Browser.MutableDom.insertBefore parent child.Backing.Value reference.Backing.Value
        | None ->
            let previous = if isNull reference then last else reference.DetachedPrevious
            child.DetachedParent <- owner
            child.DetachedPrevious <- previous
            child.DetachedNext <- reference
            if isNull previous then first <- child else previous.DetachedNext <- child
            if isNull reference then last <- child else reference.DetachedPrevious <- child
    member self.Add(child: TbNode) = self.InsertBefore(null, child)
    member self.Remove(child: TbNode) =
        match self.Container with
        | Some parent -> Browser.MutableDom.removeChild parent child.Backing.Value
        | None -> self.UnlinkDetached child
    member self.Clear() =
        match self.Container with
        | Some n -> Browser.MutableDom.clearChildren n
        | None -> while not (isNull first) do self.UnlinkDetached first
    member self.Iter(action: TbNode -> unit) =
        match self.Container with
        | Some parent ->
            for child in parent.children do action (owner.Wrap child)
        | None ->
            let mutable current = first
            while not (isNull current) do
                action current
                current <- current.DetachedNext

let private tbElem name ns attrs = TbNode(TbKind.Elem, name, ns, attrs)

let private tbArrayIndexOf (nodes: ResizeArray<TbNode>) (node: TbNode) =
    let mutable index = 0
    let mutable found = -1
    while found < 0 && index < nodes.Count do
        if obj.ReferenceEquals(nodes.[index], node) then found <- index
        index <- index + 1
    found

let private tbText (s: string) =
    let n = TbNode(TbKind.Txt, "#text", HTML, [])
    n.AppendText s
    n
let private tbComment (s: string) =
    let n = TbNode(TbKind.Cmt, "#comment", HTML, [])
    n.Text.Append(s: string) |> ignore
    n

let rec private tbFreeze (n: TbNode) : Node =
    match n.Kind with
    | TbKind.Txt -> Text n.TextValue
    | TbKind.Cmt -> Comment n.TextValue
    | _ -> Element (n.Name, n.Ns, n.Attrs, tbFreezeChildren n)
and private tbFreezeChildren (n: TbNode) : Node list =
    let mutable kids = []
    let mutable child = n.Children.PreviousBefore null
    while not (isNull child) do
        kids <- tbFreeze child :: kids
        child <- n.Children.PreviousBefore child
    kids

/// Insertion modes (HTML §13.2.4.1).
type private Mode =
    | Initial | BeforeHtml | BeforeHead | InHead | InHeadNoscript | AfterHead
    | InBody | TextMode | InTable | InTableText | InCaption | InColumnGroup
    | InTableBody | InRow | InCell | InSelect | InSelectInTable | InTemplate
    | AfterBody | InFrameset | AfterFrameset | AfterAfterBody | AfterAfterFrameset

type private Builder = {
    mutable Toks: Token[]
    mutable Pos: int
    Doc: TbNode
    Stack: ResizeArray<TbNode>            // open elements; last = current node
    Afe: ResizeArray<TbNode>             // active formatting elements (Kind=Marker for markers)
    TemplateModes: ResizeArray<Mode>
    mutable Mode: Mode
    mutable Original: Mode
    mutable Head: TbNode
    mutable Form: TbNode
    mutable FramesetOk: bool
    mutable Quirks: int                  // 0 = no-quirks, 1 = quirks, 2 = limited-quirks
    mutable Fragment: bool
    mutable Context: TbNode
    mutable FosterParenting: bool        // only set while processing "anything else" in table modes
    PendingChars: System.Text.StringBuilder
}

// ---- stack helpers --------------------------------------------------------
let private current (b: Builder) : TbNode =
    if b.Stack.Count = 0 then null else b.Stack.[b.Stack.Count - 1]
let private adjustedCurrent (b: Builder) : TbNode =
    if b.Fragment && b.Stack.Count = 1 then b.Context else current b
let private push (b: Builder) (n: TbNode) = b.Stack.Add n
let private popStack (b: Builder) = if b.Stack.Count > 0 then b.Stack.RemoveAt(b.Stack.Count - 1)
let private isHtml (n: TbNode) (name: string) = not (isNull n) && n.Ns = HTML && ln n.Name = name
let private stackHas (b: Builder) (name: string) =
    b.Stack |> Seq.exists (fun n -> isHtml n name)

// ---- scope tests ----------------------------------------------------------
let private scopeBase = Set.ofList ["applet"; "caption"; "html"; "table"; "td"; "th"; "marquee"; "object"; "template"]
let private foreignScope (n: TbNode) =
    (n.Ns = MathML && Set.contains (ln n.Name) (Set.ofList ["mi";"mo";"mn";"ms";"mtext";"annotation-xml"])) ||
    (n.Ns = SVG && Set.contains (ln n.Name) (Set.ofList ["foreignobject";"desc";"title"]))

let private hasInScopeWith (b: Builder) (target: string) (extra: Set<string>) =
    let mutable i = b.Stack.Count - 1
    let mutable res = false
    let mutable stop = false
    while not stop && i >= 0 do
        let n = b.Stack.[i]
        if n.Ns = HTML && ln n.Name = target then res <- true; stop <- true
        elif (n.Ns = HTML && (Set.contains (ln n.Name) scopeBase || Set.contains (ln n.Name) extra)) || foreignScope n then
            stop <- true
        else i <- i - 1
    res
let private hasInScope b t = hasInScopeWith b t Set.empty
let private hasInButtonScope b t = hasInScopeWith b t (Set.ofList ["button"])
let private hasInListItemScope b t = hasInScopeWith b t (Set.ofList ["ol"; "ul"])
let private hasInTableScopeWith (b: Builder) (target: string) =
    // table scope boundaries: html, table, template
    let mutable i = b.Stack.Count - 1
    let mutable res = false
    let mutable stop = false
    while not stop && i >= 0 do
        let n = b.Stack.[i]
        if n.Ns = HTML && ln n.Name = target then res <- true; stop <- true
        elif n.Ns = HTML && Set.contains (ln n.Name) (Set.ofList ["html"; "table"; "template"]) then stop <- true
        else i <- i - 1
    res

// ---- foster parenting + insertion -----------------------------------------
let private fosterTargets = Set.ofList ["table"; "tbody"; "tfoot"; "thead"; "tr"]

/// HTML §"appropriate place for inserting a node" → (parent, child to insert before).
/// A null reference means append; neither case needs a sibling count or index.
let private appropriatePlace (b: Builder) : TbNode * TbNode =
    let target = current b
    let fostering = b.FosterParenting && (not (isNull target)) && target.Ns = HTML && Set.contains (ln target.Name) fosterTargets
    if not fostering then (target, null)
    else
        // find last template and last table in the stack
        let mutable lastTemplate = -1
        let mutable lastTable = -1
        for i in 0 .. b.Stack.Count - 1 do
            if isHtml b.Stack.[i] "template" then lastTemplate <- i
            if isHtml b.Stack.[i] "table" then lastTable <- i
        if lastTemplate >= 0 && (lastTable < 0 || lastTemplate > lastTable) then
            let t = b.Stack.[lastTemplate]
            (t, null)
        elif lastTable < 0 then
            let html = b.Stack.[0]
            (html, null)
        else
            let table = b.Stack.[lastTable]
            if not (isNull table.Parent) then
                (table.Parent, table)
            else
                let prev = b.Stack.[lastTable - 1]
                (prev, null)

/// Insert characters at the appropriate place, merging with a preceding text node.
let private insertChars (b: Builder) (s: string) =
    if s.Length > 0 then
        let parent, reference = appropriatePlace b
        let previous = parent.Children.PreviousBefore reference
        if not (isNull previous) && previous.Kind = TbKind.Txt then previous.AppendText s
        else parent.Children.InsertBefore(reference, tbText s)

let private insertComment (b: Builder) (data: string) =
    let parent, reference = appropriatePlace b
    parent.Children.InsertBefore(reference, tbComment data)

/// Create + insert an element for a start tag, push it on the open-elements stack.
let private insertElementNs (b: Builder) (name: string) (ns: Namespace) (attrs: (string * string) list) : TbNode =
    let attrs =
        if ns = SVG then adjustSvgAttrs attrs
        elif ns = MathML then
            attrs |> List.map (fun (k, v) -> (if k = "definitionurl" then "definitionURL" else k), v)
        else attrs
    let node = tbElem name ns attrs
    // A script parsed inside template contents is not prepared (it is not connected; HTML
    // "prepare the script element" step 7 returns before "already started" is set), so a clone or
    // import of it, or the node itself, runs once inserted into a document with a browsing context.
    let parent, reference = appropriatePlace b
    parent.Children.InsertBefore(reference, node)
    push b node
    node
let private insertHtmlElement (b: Builder) (name: string) (attrs: (string * string) list) : TbNode =
    insertElementNs b name HTML attrs

// ---- active formatting elements -------------------------------------------
let private pushFormatting (b: Builder) (node: TbNode) =
    // Noah's Ark: keep at most 3 equal (name/ns/attrs) entries after the last marker.
    let mutable count = 0
    let mutable i = b.Afe.Count - 1
    let mutable stop = false
    let mutable removeIdx = -1
    while not stop && i >= 0 do
        let e = b.Afe.[i]
        if e.Kind = TbKind.Marker then stop <- true
        elif ln e.Name = ln node.Name && e.Ns = node.Ns && e.Attrs = node.Attrs then
            count <- count + 1
            if count = 3 then removeIdx <- i; stop <- true
        i <- i - 1
    if removeIdx >= 0 then b.Afe.RemoveAt(removeIdx)
    b.Afe.Add node
let private pushMarker (b: Builder) = b.Afe.Add (TbNode(TbKind.Marker, "#marker", HTML, []))
let private clearFormattingToMarker (b: Builder) =
    let mutable stop = false
    while not stop && b.Afe.Count > 0 do
        let e = b.Afe.[b.Afe.Count - 1]
        b.Afe.RemoveAt(b.Afe.Count - 1)
        if e.Kind = TbKind.Marker then stop <- true

/// Reconstruct the active formatting elements (HTML §13.2.4.3).
let private reconstructFormatting (b: Builder) =
    if b.Afe.Count > 0 then
        let last = b.Afe.[b.Afe.Count - 1]
        if not (last.Kind = TbKind.Marker || b.Stack.Contains last) then
            // find the entry to rewind to
            let mutable i = b.Afe.Count - 1
            let mutable cont = true
            while cont do
                if i = 0 then cont <- false
                else
                    i <- i - 1
                    let e = b.Afe.[i]
                    if e.Kind = TbKind.Marker || b.Stack.Contains e then
                        i <- i + 1; cont <- false
            // create elements forward from i
            for j in i .. b.Afe.Count - 1 do
                let entry = b.Afe.[j]
                let fresh = insertElementNs b entry.Name entry.Ns entry.Attrs
                b.Afe.[j] <- fresh

// ---- implied end tags -----------------------------------------------------
let private impliedEndSet = Set.ofList ["dd";"dt";"li";"optgroup";"option";"p";"rb";"rp";"rt";"rtc"]
let private generateImpliedEndTags (b: Builder) (except: string) =
    let mutable cont = true
    while cont do
        let c = current b
        if not (isNull c) && c.Ns = HTML && Set.contains (ln c.Name) impliedEndSet && ln c.Name <> except then popStack b
        else cont <- false
let private generateImpliedEndTagsThorough (b: Builder) =
    let thorough = Set.ofList ["caption";"colgroup";"dd";"dt";"li";"optgroup";"option";"p";"rb";"rp";"rt";"rtc";"tbody";"td";"tfoot";"th";"thead";"tr"]
    let mutable cont = true
    while cont do
        let c = current b
        if not (isNull c) && c.Ns = HTML && Set.contains (ln c.Name) thorough then popStack b
        else cont <- false

/// A <template shadowrootmode="open|closed"> just closed in an element with no shadow root
/// becomes that element's shadow root (declarative shadow DOM). Only the live (mutable) parse
/// does it: a static parse keeps the template.
let private attachDeclarativeShadow (template: TbNode) =
    if not (isNull template) then
        match template.Backing, template.Context with
        | Some node, Some ctx ->
            let mode =
                template.Attrs |> List.tryPick (fun (k, v) ->
                    if k = "shadowrootmode" then Some (v.ToLowerInvariant()) else None)
            match mode, node.parent with
            | Some ("open" | "closed" as mode), Some host ->
                match host.kind with
                | Browser.MutableDom.ElementNode (tag, _, _, _)
                    when host.shadowRoot.IsNone && not (tag.StartsWith "#") ->
                    Browser.MutableDom.attachDeclarativeShadowRoot ctx.Factory host node mode |> ignore
                | _ -> ()
            | _ -> ()
        | _ -> ()

let private popUntilHtml (b: Builder) (name: string) =
    // pop until (and including) an HTML element with this name
    let mutable cont = true
    while cont && b.Stack.Count > 0 do
        let c = current b
        popStack b
        if isHtml c name then cont <- false

let private closePElement (b: Builder) =
    generateImpliedEndTags b "p"
    popUntilHtml b "p"

// ---- adoption agency (HTML §13.2.6.4.7) -----------------------------------
let private specialTags =
    Set.ofList ["address";"applet";"area";"article";"aside";"base";"basefont";"bgsound";"blockquote";"body";"br";"button";"caption";"center";"col";"colgroup";"dd";"details";"dir";"div";"dl";"dt";"embed";"fieldset";"figcaption";"figure";"footer";"form";"frame";"frameset";"h1";"h2";"h3";"h4";"h5";"h6";"head";"header";"hgroup";"hr";"html";"iframe";"img";"input";"keygen";"li";"link";"listing";"main";"marquee";"menu";"meta";"nav";"noembed";"noframes";"noscript";"object";"ol";"p";"param";"plaintext";"pre";"script";"search";"section";"select";"source";"style";"summary";"table";"tbody";"td";"template";"textarea";"tfoot";"th";"thead";"title";"tr";"track";"ul";"wbr";"xmp"]
let private isSpecial (n: TbNode) =
    (n.Ns = HTML && Set.contains (ln n.Name) specialTags) ||
    (n.Ns = MathML && Set.contains (ln n.Name) (Set.ofList ["mi";"mo";"mn";"ms";"mtext";"annotation-xml"])) ||
    (n.Ns = SVG && Set.contains (ln n.Name) (Set.ofList ["foreignobject";"desc";"title"]))

let private adoptionAgency (b: Builder) (subject: string) =
    let mutable outer = 0
    let mutable doneOuter = false
    while not doneOuter && outer < 8 do
        outer <- outer + 1
        // formatting element = last in Afe (after last marker) with name=subject
        let mutable feIdx = -1
        let mutable i = b.Afe.Count - 1
        let mutable stop = false
        while not stop && i >= 0 do
            let e = b.Afe.[i]
            if e.Kind = TbKind.Marker then stop <- true
            elif ln e.Name = subject then feIdx <- i; stop <- true
            else i <- i - 1
        if feIdx < 0 then
            // no such formatting element: act as "any other end tag"
            doneOuter <- true
            // handled by caller fallback
            ()
        else
            let fe = b.Afe.[feIdx]
            let stackIdx = tbArrayIndexOf b.Stack fe
            if stackIdx < 0 then
                b.Afe.RemoveAt feIdx; doneOuter <- true
            elif not (hasInScope b (ln fe.Name)) then
                doneOuter <- true
            else
                // furthest block: topmost special element below fe in the stack
                let mutable fb = -1
                for k in stackIdx + 1 .. b.Stack.Count - 1 do
                    if fb < 0 && isSpecial b.Stack.[k] then fb <- k
                if fb < 0 then
                    // pop up to and including fe; remove fe from Afe
                    while b.Stack.Count > stackIdx do popStack b
                    b.Afe.RemoveAt feIdx
                    doneOuter <- true
                else
                    let furthestBlock = b.Stack.[fb]
                    let commonAncestor = b.Stack.[stackIdx - 1]
                    let mutable bookmark = feIdx
                    let mutable node = furthestBlock
                    let mutable lastNode = furthestBlock
                    let mutable nodeStackIdx = fb
                    let mutable inner = 0
                    let mutable innerDone = false
                    while not innerDone do
                        inner <- inner + 1
                        nodeStackIdx <- nodeStackIdx - 1
                        if nodeStackIdx <= stackIdx then innerDone <- true
                        else
                            node <- b.Stack.[nodeStackIdx]
                            let nodeAfeIdx = tbArrayIndexOf b.Afe node
                            if inner > 3 && nodeAfeIdx >= 0 then
                                b.Afe.RemoveAt nodeAfeIdx
                                if nodeAfeIdx < bookmark then bookmark <- bookmark - 1
                            elif nodeAfeIdx < 0 then
                                // remove from stack, continue (node no longer formatting)
                                b.Stack.RemoveAt nodeStackIdx
                            else
                                // create a clone of node, replace in Afe and stack
                                let clone = tbElem node.Name node.Ns node.Attrs
                                b.Afe.[nodeAfeIdx] <- clone
                                b.Stack.[nodeStackIdx] <- clone
                                node <- clone
                                if System.Object.ReferenceEquals(lastNode, furthestBlock) then
                                    bookmark <- nodeAfeIdx + 1
                                // append lastNode to node
                                if not (isNull lastNode.Parent) then lastNode.Parent.Children.Remove lastNode
                                node.Children.Add lastNode
                                lastNode <- node
                    // place lastNode at the appropriate place (foster-aware) for commonAncestor
                    if not (isNull lastNode.Parent) then lastNode.Parent.Children.Remove lastNode
                    let caFoster = commonAncestor.Ns = HTML && Set.contains (ln commonAncestor.Name) fosterTargets
                    if caFoster then
                        // foster parent lastNode relative to commonAncestor (a table-ish ancestor)
                        // (simplest: insert before the table if commonAncestor is a table; else append)
                        if not (isNull commonAncestor.Parent) && ln commonAncestor.Name = "table" then
                            let p = commonAncestor.Parent
                            p.Children.InsertBefore(commonAncestor, lastNode)
                        else
                            commonAncestor.Children.Add lastNode
                    else
                        commonAncestor.Children.Add lastNode
                    // create a clone of fe, move furthestBlock's children into it, append to furthestBlock
                    let feClone = tbElem fe.Name fe.Ns fe.Attrs
                    let moved = ResizeArray<TbNode>()
                    furthestBlock.Children.Iter moved.Add
                    furthestBlock.Children.Clear()
                    for c in moved do feClone.Children.Add c
                    furthestBlock.Children.Add feClone
                    // remove fe from Afe, insert feClone at bookmark
                    let feAfe = tbArrayIndexOf b.Afe fe
                    if feAfe >= 0 then
                        b.Afe.RemoveAt feAfe
                        if feAfe < bookmark then bookmark <- bookmark - 1
                    let bm = max 0 (min bookmark b.Afe.Count)
                    b.Afe.Insert(bm, feClone)
                    // remove fe from stack, insert feClone below furthestBlock
                    let feStack = tbArrayIndexOf b.Stack fe
                    if feStack >= 0 then b.Stack.RemoveAt feStack
                    let fbNew = tbArrayIndexOf b.Stack furthestBlock
                    b.Stack.Insert(fbNew + 1, feClone)

// ---- reset the insertion mode appropriately -------------------------------
let private resetInsertionMode (b: Builder) =
    let mutable i = b.Stack.Count - 1
    let mutable set = false
    while not set && i >= 0 do
        let last = (i = 0)
        let node = if last && b.Fragment then b.Context else b.Stack.[i]
        let nm = ln node.Name
        if node.Ns = HTML then
            match nm with
            | "select" -> b.Mode <- InSelect; set <- true
            | "td" | "th" when not last -> b.Mode <- InCell; set <- true
            | "tr" -> b.Mode <- InRow; set <- true
            | "tbody" | "thead" | "tfoot" -> b.Mode <- InTableBody; set <- true
            | "caption" -> b.Mode <- InCaption; set <- true
            | "colgroup" -> b.Mode <- InColumnGroup; set <- true
            | "table" -> b.Mode <- InTable; set <- true
            | "template" -> b.Mode <- (if b.TemplateModes.Count > 0 then b.TemplateModes.[b.TemplateModes.Count-1] else InTemplate); set <- true
            | "head" when last -> b.Mode <- InHead; set <- true
            | "head" -> b.Mode <- InHead; set <- true
            | "body" -> b.Mode <- InBody; set <- true
            | "frameset" -> b.Mode <- InFrameset; set <- true
            | "html" -> b.Mode <- (if isNull b.Head then BeforeHead else AfterHead); set <- true
            | _ -> ()
        if not set && last then b.Mode <- InBody; set <- true
        i <- i - 1

// ---- token helpers --------------------------------------------------------
let private isWsChar (c: char) = c = ' ' || c = '\t' || c = '\n' || c = '\r' || c = '\f'
let private isAllWs (s: string) = s |> Seq.forall isWsChar
let private splitLeadingWs (s: string) =
    let mutable i = 0
    while i < s.Length && isWsChar s.[i] do i <- i + 1
    (s.Substring(0, i), s.Substring(i))

let private headElements = Set.ofList ["base";"basefont";"bgsound";"link";"meta";"title";"noframes";"style";"script";"template";"noscript"]

/// Tags that, as a start tag inside foreign content, force a break back to HTML.
let private foreignBreakout =
    Set.ofList ["b";"big";"blockquote";"body";"br";"center";"code";"dd";"div";"dl";"dt";"em";"embed";"h1";"h2";"h3";"h4";"h5";"h6";"head";"hr";"i";"img";"li";"listing";"menu";"meta";"nobr";"ol";"p";"pre";"ruby";"s";"small";"span";"strong";"strike";"sub";"sup";"table";"tt";"u";"ul";"var"]

let private headingTags = Set.ofList ["h1";"h2";"h3";"h4";"h5";"h6"]
let private formattingTagSet = Set.ofList ["a";"b";"big";"code";"em";"font";"i";"nobr";"s";"small";"strike";"strong";"tt";"u"]
let private voidHtmlForSM = Set.ofList ["area";"base";"br";"col";"embed";"hr";"img";"input";"link";"meta";"param";"source";"track";"wbr"]

/// Quirks-mode detection for a doctype token (HTML §quirks). Returns 0/1/2.
let private detectQuirks (name: string) (pub: string option) (sys: string option) (force: bool) : int =
    let p = pub |> Option.map (fun s -> s.ToLowerInvariant())
    let quirkyPublicPrefixes = [
        "-//w3o//dtd w3 html strict 3.0//en//"; "-/w3c/dtd html 4.0 transitional/en"; "html";
        "+//silmaril//dtd html pro v0r11 19970101//"; "-//as//dtd html 3.0 aswedit + extensions//";
        "-//advasoft ltd//dtd html 3.0 aswedit + extensions//"; "-//ietf//dtd html 2.0 level 1//";
        "-//ietf//dtd html 2.0 level 2//"; "-//ietf//dtd html 2.0 strict level 1//";
        "-//ietf//dtd html 2.0 strict level 2//"; "-//ietf//dtd html 2.0 strict//"; "-//ietf//dtd html 2.0//";
        "-//ietf//dtd html 2.1e//"; "-//ietf//dtd html 3.0//"; "-//ietf//dtd html 3.2 final//";
        "-//ietf//dtd html 3.2//"; "-//ietf//dtd html 3//"; "-//ietf//dtd html level 0//";
        "-//ietf//dtd html level 1//"; "-//ietf//dtd html level 2//"; "-//ietf//dtd html level 3//";
        "-//ietf//dtd html strict level 0//"; "-//ietf//dtd html strict level 1//";
        "-//ietf//dtd html strict level 2//"; "-//ietf//dtd html strict level 3//";
        "-//ietf//dtd html strict//"; "-//ietf//dtd html//"; "-//metrius//dtd metrius presentational//";
        "-//microsoft//dtd internet explorer 2.0 html strict//"; "-//microsoft//dtd internet explorer 2.0 html//";
        "-//microsoft//dtd internet explorer 2.0 tables//"; "-//microsoft//dtd internet explorer 3.0 html strict//";
        "-//microsoft//dtd internet explorer 3.0 html//"; "-//microsoft//dtd internet explorer 3.0 tables//";
        "-//netscape comm. corp.//dtd html//"; "-//netscape comm. corp.//dtd strict html//";
        "-//o'reilly and associates//dtd html 2.0//"; "-//o'reilly and associates//dtd html extended 1.0//";
        "-//o'reilly and associates//dtd html extended relaxed 1.0//";
        "-//sq//dtd html 2.0 hotmetal + extensions//"; "-//softquad software//dtd hotmetal pro 6.0::19990601::extensions to html 4.0//";
        "-//softquad//dtd hotmetal pro 4.0::19971010::extensions to html 4.0//"; "-//spyglass//dtd html 2.0 extended//";
        "-//sun microsystems corp.//dtd hotjava html//"; "-//sun microsystems corp.//dtd hotjava strict html//";
        "-//w3c//dtd html 3 1995-03-24//"; "-//w3c//dtd html 3.2 draft//"; "-//w3c//dtd html 3.2 final//";
        "-//w3c//dtd html 3.2//"; "-//w3c//dtd html 3.2s draft//"; "-//w3c//dtd html 4.0 frameset//";
        "-//w3c//dtd html 4.0 transitional//"; "-//w3c//dtd html experimental 19960712//";
        "-//w3c//dtd html experimental 970421//"; "-//w3c//dtd w3 html//"; "-//w3o//dtd w3 html 3.0//";
        "-//webtechs//dtd mozilla html 2.0//"; "-//webtechs//dtd mozilla html//" ]
    let startsWithAny (v: string) (prefixes: string list) = prefixes |> List.exists (fun pre -> v.StartsWith(pre))
    if force then 1
    elif name <> "html" then 1
    elif (match p with Some v -> startsWithAny v quirkyPublicPrefixes | None -> false) then 1
    elif (match p with Some v -> v = "-//w3o//dtd w3 html strict 3.0//en//" || v = "-/w3c/dtd html 4.0 transitional/en" || v = "html" | None -> false) then 1
    elif (match sys with Some v -> v.ToLowerInvariant() = "http://www.ibm.com/data/dtd/v11/ibmxhtml1-transitional.dtd" | None -> false) then 1
    elif (match p with
          | Some v -> (v.StartsWith("-//w3c//dtd html 4.01 frameset//") || v.StartsWith("-//w3c//dtd html 4.01 transitional//")) && sys.IsNone
          | None -> false) then 1
    elif (match p with
          | Some v -> v.StartsWith("-//w3c//dtd xhtml 1.0 frameset//") || v.StartsWith("-//w3c//dtd xhtml 1.0 transitional//") ||
                      ((v.StartsWith("-//w3c//dtd html 4.01 frameset//") || v.StartsWith("-//w3c//dtd html 4.01 transitional//")) && sys.IsSome)
          | None -> false) then 2
    else 0

// ---------------------------------------------------------------------------
// Insertion-mode dispatch
// ---------------------------------------------------------------------------
let rec private dispatch (b: Builder) (tok: Token) =
    let acn = adjustedCurrent b
    // HTML tag names are ASCII-case-insensitive; keep foreign-content element
    // spelling for SVG/MathML while applying the same tree rules to either
    // spelling of an HTML script tag.
    let tok =
        if isNull acn || acn.Ns = HTML then
            match tok with
            | TOpenTag (name, attrs, selfClosing) -> TOpenTag (ln name, attrs, selfClosing)
            | TCloseTag name -> TCloseTag (ln name)
            | _ -> tok
        else tok
    let useForeign =
        b.Stack.Count > 0 && not (isNull acn) && acn.Ns <> HTML &&
        (match tok with
         | TOpenTag (name, _, _) ->
             not (foreignScope acn) ||
             // MathML text integration / SVG html integration points let HTML through
             not (acn.Ns = MathML && Set.contains (ln acn.Name) (Set.ofList ["mi";"mo";"mn";"ms";"mtext"]) && (ln name <> "mglyph" && ln name <> "malignmark"))
             |> not |> not  // keep it simple: treat foreignScope acn as integration → HTML
         | _ -> true)
    // Simplified foreign dispatch: only when current node is a foreign element and is NOT
    // an HTML/MathML integration point.
    // At an integration point (SVG title / desc / foreignObject, MathML text) only start tags and
    // characters take the HTML rules; an end tag still goes to the foreign-content rules, which is
    // where </title> closes an SVG <title> (HTML §13.2.6 tree construction dispatcher). Sending it to
    // the HTML rules ignored it, and everything after nested inside the <title>.
    let htmlAtIntegrationPoint =
        not (isNull acn) && foreignScope acn && (match tok with TOpenTag _ | TText _ -> true | _ -> false)
    let foreign =
        b.Stack.Count > 0 && not (isNull acn) && acn.Ns <> HTML && not htmlAtIntegrationPoint &&
        (match tok with TEof -> false | _ -> true)
    ignore useForeign
    if foreign then foreignContent b tok
    else
        match b.Mode with
        | Initial -> mInitial b tok
        | BeforeHtml -> mBeforeHtml b tok
        | BeforeHead -> mBeforeHead b tok
        | InHead -> mInHead b tok
        | InHeadNoscript -> mInHeadNoscript b tok
        | AfterHead -> mAfterHead b tok
        | InBody -> mInBody b tok
        | TextMode -> mText b tok
        | InTable -> mInTable b tok
        | InTableText -> mInTableText b tok
        | InCaption -> mInCaption b tok
        | InColumnGroup -> mInColumnGroup b tok
        | InTableBody -> mInTableBody b tok
        | InRow -> mInRow b tok
        | InCell -> mInCell b tok
        | InSelect -> mInSelect b tok
        | InSelectInTable -> mInSelectInTable b tok
        | InTemplate -> mInTemplate b tok
        | AfterBody -> mAfterBody b tok
        | InFrameset -> mInFrameset b tok
        | AfterFrameset -> mAfterFrameset b tok
        | AfterAfterBody -> mAfterAfterBody b tok
        | AfterAfterFrameset -> mAfterAfterFrameset b tok

and private reprocess (b: Builder) (tok: Token) = dispatch b tok

// ---- foreign content ------------------------------------------------------
and private foreignContent (b: Builder) (tok: Token) =
    match tok with
    | TText s ->
        insertChars b s
        if not (isAllWs s) then b.FramesetOk <- false
    | TComment data -> insertComment b data
    | TDoctype _ -> ()
    | TOpenTag (name, attrs, selfClosing) ->
        let lname = ln name
        if Set.contains lname foreignBreakout ||
           (lname = "font" && (attrs |> List.exists (fun (k,_) -> let lk = ln k in lk = "color" || lk = "face" || lk = "size"))) then
            // break out: pop foreign elements then reprocess in current insertion mode
            let mutable cont = true
            while cont && b.Stack.Count > 0 do
                let c = current b
                if c.Ns = HTML || foreignScope c then cont <- false
                else popStack b
            reprocess b tok
        else
            let ns = (adjustedCurrent b).Ns
            let node = insertElementNs b name ns attrs
            ignore node
            if selfClosing then popStack b
    | TCloseTag name ->
        let lname = ln name
        // pop foreign elements with matching name
        let mutable i = b.Stack.Count - 1
        if i >= 0 && ln b.Stack.[i].Name <> lname then () // parse error, continue below
        let mutable matched = false
        let mutable cont = true
        while cont && i >= 0 do
            let node = b.Stack.[i]
            if ln node.Name = lname then
                while b.Stack.Count > i do popStack b
                matched <- true
                cont <- false
            elif node.Ns = HTML then
                cont <- false  // hit HTML element: process via HTML rules
            else i <- i - 1
        if not matched then
            // process the end tag using the rules for the current insertion mode
            (match b.Mode with
             | InBody -> mInBody b tok
             | _ -> dispatch b tok)
    | TEof -> ()

// ---- Initial --------------------------------------------------------------
and private mInitial (b: Builder) (tok: Token) =
    match tok with
    | TText s when isAllWs s -> ()
    | TText _ -> b.Quirks <- 1; b.Mode <- BeforeHtml; reprocess b tok
    | TComment data -> b.Doc.Children.Add (tbComment data)
    | TDoctype (name, pub, sys, force) ->
        let attrs = Browser.MutableDom.documentTypeAttributes name (Option.defaultValue "" pub) (Option.defaultValue "" sys)
        b.Doc.Children.Add (tbElem "#doctype" HTML attrs)
        b.Quirks <- detectQuirks name pub sys force
        b.Mode <- BeforeHtml
    | _ -> b.Quirks <- 1; b.Mode <- BeforeHtml; reprocess b tok

// ---- BeforeHtml -----------------------------------------------------------
and private mBeforeHtml (b: Builder) (tok: Token) =
    match tok with
    | TDoctype _ -> ()
    | TComment data -> b.Doc.Children.Add (tbComment data)
    | TText s when isAllWs s -> ()
    | TOpenTag ("html", attrs, _) ->
        let html = tbElem "html" HTML attrs
        b.Doc.Children.Add html
        push b html
        b.Mode <- BeforeHead
    | TCloseTag ("head" | "body" | "html" | "br") -> startHtmlImplicitly b; reprocess b tok
    | TCloseTag _ -> ()
    | _ -> startHtmlImplicitly b; reprocess b tok

and private startHtmlImplicitly (b: Builder) =
    let html = tbElem "html" HTML []
    b.Doc.Children.Add html
    push b html
    b.Mode <- BeforeHead

// ---- BeforeHead -----------------------------------------------------------
and private mBeforeHead (b: Builder) (tok: Token) =
    match tok with
    | TText s when isAllWs s -> ()
    | TComment data -> insertComment b data
    | TDoctype _ -> ()
    | TOpenTag ("html", _, _) -> mInBody b tok
    | TOpenTag ("head", attrs, _) ->
        let head = insertHtmlElement b "head" attrs
        b.Head <- head
        b.Mode <- InHead
    | TCloseTag ("head" | "body" | "html" | "br") ->
        let head = insertHtmlElement b "head" []
        b.Head <- head; b.Mode <- InHead; reprocess b tok
    | TCloseTag _ -> ()
    | _ ->
        let head = insertHtmlElement b "head" []
        b.Head <- head; b.Mode <- InHead; reprocess b tok

// ---- InHead ---------------------------------------------------------------
and private mInHead (b: Builder) (tok: Token) =
    match tok with
    | TText s when isAllWs s -> insertChars b s
    | TText s ->
        let (ws, rest) = splitLeadingWs s
        if ws.Length > 0 then insertChars b ws
        popStack b; b.Mode <- AfterHead; reprocess b (TText rest)
    | TComment data -> insertComment b data
    | TDoctype _ -> ()
    | TOpenTag ("html", _, _) -> mInBody b tok
    | TOpenTag (("base"|"basefont"|"bgsound"|"link"|"meta") as n, attrs, _) ->
        insertHtmlElement b n attrs |> ignore; popStack b
    | TOpenTag ("title", attrs, _) ->
        insertHtmlElement b "title" attrs |> ignore
        b.Original <- b.Mode; b.Mode <- TextMode
    | TOpenTag (("noframes"|"style"|"noscript"|"script") as n, attrs, _) ->
        insertHtmlElement b n attrs |> ignore
        b.Original <- b.Mode; b.Mode <- TextMode
    | TOpenTag ("template", attrs, _) ->
        insertHtmlElement b "template" attrs |> ignore
        pushMarker b; b.FramesetOk <- false
        b.Mode <- InTemplate; b.TemplateModes.Add InTemplate
    | TOpenTag ("head", _, _) -> ()
    | TCloseTag "head" -> popStack b; b.Mode <- AfterHead
    | TCloseTag ("body"|"html"|"br") -> popStack b; b.Mode <- AfterHead; reprocess b tok
    | TCloseTag "template" ->
        if stackHas b "template" then
            generateImpliedEndTagsThorough b
            let mutable template: TbNode = null
            for i in 0 .. b.Stack.Count - 1 do
                if isHtml b.Stack.[i] "template" then template <- b.Stack.[i]
            popUntilHtml b "template"
            clearFormattingToMarker b
            if b.TemplateModes.Count > 0 then b.TemplateModes.RemoveAt(b.TemplateModes.Count - 1)
            resetInsertionMode b
            attachDeclarativeShadow template
    | TCloseTag _ -> ()
    | _ -> popStack b; b.Mode <- AfterHead; reprocess b tok

// ---- InHeadNoscript -------------------------------------------------------
and private mInHeadNoscript (b: Builder) (tok: Token) =
    match tok with
    | TCloseTag "noscript" -> popStack b; b.Mode <- InHead
    | TText s when isAllWs s -> mInHead b tok
    | TComment _ -> mInHead b tok
    | TOpenTag (("basefont"|"bgsound"|"link"|"meta"|"noframes"|"style"), _, _) -> mInHead b tok
    | TCloseTag "br" -> popStack b; b.Mode <- InHead; reprocess b tok
    | _ -> popStack b; b.Mode <- InHead; reprocess b tok

// ---- AfterHead ------------------------------------------------------------
and private mAfterHead (b: Builder) (tok: Token) =
    match tok with
    | TText s when isAllWs s -> insertChars b s
    | TText s ->
        let (ws, rest) = splitLeadingWs s
        if ws.Length > 0 then insertChars b ws
        insertBodyImplicitly b; reprocess b (TText rest)
    | TComment data -> insertComment b data
    | TDoctype _ -> ()
    | TOpenTag ("html", _, _) -> mInBody b tok
    | TOpenTag ("body", attrs, _) ->
        insertHtmlElement b "body" attrs |> ignore
        b.FramesetOk <- false; b.Mode <- InBody
    | TOpenTag ("frameset", attrs, _) ->
        insertHtmlElement b "frameset" attrs |> ignore; b.Mode <- InFrameset
    | TOpenTag (("base"|"basefont"|"bgsound"|"link"|"meta"|"noframes"|"script"|"style"|"template"|"title") as n, _, _) ->
        // re-process in "in head" with head pushed back on
        if not (isNull b.Head) then push b b.Head
        mInHead b tok
        // Spec 13.2.6.4.6: remove the head element from the stack of open elements - "it might not be the
        // current node at this point" (script/style/title push themselves and switch to text mode). Leaving it
        // there made the following <body> a child of <head>.
        if not (isNull b.Head) then
            let mutable hi = b.Stack.Count - 1
            while hi >= 0 && not (System.Object.ReferenceEquals(b.Stack.[hi], b.Head)) do
                hi <- hi - 1
            if hi >= 0 then b.Stack.RemoveAt hi
    | TCloseTag "template" -> mInHead b tok
    | TCloseTag ("body"|"html"|"br") -> insertBodyImplicitly b; reprocess b tok
    | TCloseTag _ -> ()
    | _ -> insertBodyImplicitly b; reprocess b tok

and private insertBodyImplicitly (b: Builder) =
    insertHtmlElement b "body" [] |> ignore
    b.Mode <- InBody

// ---- InBody (the main mode) ----------------------------------------------
and private mInBody (b: Builder) (tok: Token) =
    match tok with
    | TText s ->
        reconstructFormatting b
        insertChars b s
        if not (isAllWs s) then b.FramesetOk <- false
    | TComment data -> insertComment b data
    | TDoctype _ -> ()
    | TOpenTag ("html", attrs, _) ->
        // merge attrs onto the existing html element (don't duplicate)
        if not (stackHas b "template") && b.Stack.Count > 0 then
            let html = b.Stack.[0]
            for (k, v) in attrs do
                if not (html.Attrs |> List.exists (fun (ek,_) -> ek = k)) then html.Attrs <- html.Attrs @ [(k, v)]
    | TOpenTag (("base"|"basefont"|"bgsound"|"link"|"meta"|"noframes"|"script"|"style"|"template"|"title") as n, _, _) ->
        mInHead b tok |> ignore
        ignore n
    | TCloseTag "template" -> mInHead b tok
    | TOpenTag ("body", attrs, _) ->
        // merge onto existing body
        if b.Stack.Count > 1 then
            let body = b.Stack |> Seq.tryFind (fun n -> isHtml n "body")
            match body with
            | Some bd -> for (k,v) in attrs do if not (bd.Attrs |> List.exists (fun (ek,_) -> ek=k)) then bd.Attrs <- bd.Attrs @ [(k,v)]
            | None -> ()
        b.FramesetOk <- false
    | TOpenTag ("frameset", attrs, _) ->
        if b.FramesetOk && b.Stack.Count > 1 then
            // remove body, switch to frameset
            let body = b.Stack |> Seq.tryFind (fun n -> isHtml n "body")
            match body with
            | Some bd when not (isNull bd.Parent) -> bd.Parent.Children.Remove bd
            | _ -> ()
            while b.Stack.Count > 1 do popStack b
            insertHtmlElement b "frameset" attrs |> ignore
            b.Mode <- InFrameset
    | TOpenTag (("address"|"article"|"aside"|"blockquote"|"center"|"details"|"dialog"|"dir"|"div"|"dl"|"fieldset"|"figcaption"|"figure"|"footer"|"header"|"hgroup"|"main"|"menu"|"nav"|"ol"|"p"|"search"|"section"|"summary"|"ul") as n, attrs, _) ->
        if hasInButtonScope b "p" then closePElement b
        insertHtmlElement b n attrs |> ignore
    | TOpenTag (n, attrs, _) when Set.contains n headingTags ->
        if hasInButtonScope b "p" then closePElement b
        if (let c = current b in not (isNull c) && c.Ns = HTML && Set.contains (ln c.Name) headingTags) then popStack b
        insertHtmlElement b n attrs |> ignore
    | TOpenTag (("pre"|"listing") as n, attrs, _) ->
        if hasInButtonScope b "p" then closePElement b
        insertHtmlElement b n attrs |> ignore
        b.FramesetOk <- false
        // ignore a following newline
        skipNextLeadingNewline b
    | TOpenTag ("form", attrs, _) ->
        if isNull b.Form || stackHas b "template" then
            if hasInButtonScope b "p" then closePElement b
            let f = insertHtmlElement b "form" attrs
            if not (stackHas b "template") then b.Form <- f
    | TOpenTag ("li", attrs, _) ->
        b.FramesetOk <- false
        liCloseLogic b
        if hasInButtonScope b "p" then closePElement b
        insertHtmlElement b "li" attrs |> ignore
    | TOpenTag (("dd"|"dt") as n, attrs, _) ->
        b.FramesetOk <- false
        ddDtCloseLogic b
        if hasInButtonScope b "p" then closePElement b
        insertHtmlElement b n attrs |> ignore
    | TOpenTag ("plaintext", attrs, _) ->
        if hasInButtonScope b "p" then closePElement b
        insertHtmlElement b "plaintext" attrs |> ignore
    | TOpenTag ("button", attrs, _) ->
        if hasInScope b "button" then (generateImpliedEndTags b ""; popUntilHtml b "button")
        reconstructFormatting b
        insertHtmlElement b "button" attrs |> ignore
        b.FramesetOk <- false
    | TOpenTag ("a", attrs, _) ->
        // if there is an active <a> after the last marker, run adoption + remove it
        (let mutable found : TbNode = null
         let mutable i = b.Afe.Count - 1
         let mutable stop = false
         while not stop && i >= 0 do
            let e = b.Afe.[i]
            if e.Kind = TbKind.Marker then stop <- true
            elif isHtml e "a" then found <- e; stop <- true
            else i <- i - 1
         if not (isNull found) then
            adoptionAgency b "a"
            let fi = tbArrayIndexOf b.Afe found
            if fi >= 0 then b.Afe.RemoveAt fi
            let si = tbArrayIndexOf b.Stack found
            if si >= 0 then b.Stack.RemoveAt si)
        reconstructFormatting b
        let node = insertHtmlElement b "a" attrs
        pushFormatting b node
    | TOpenTag (n, attrs, _) when Set.contains n formattingTagSet ->
        reconstructFormatting b
        let node = insertHtmlElement b n attrs
        pushFormatting b node
    | TOpenTag ("nobr", attrs, _) ->
        reconstructFormatting b
        if hasInScope b "nobr" then (adoptionAgency b "nobr"; reconstructFormatting b)
        let node = insertHtmlElement b "nobr" attrs
        pushFormatting b node
    | TOpenTag (("applet"|"marquee"|"object") as n, attrs, _) ->
        reconstructFormatting b
        insertHtmlElement b n attrs |> ignore
        pushMarker b; b.FramesetOk <- false
    | TOpenTag ("table", attrs, _) ->
        if b.Quirks <> 1 && hasInButtonScope b "p" then closePElement b
        insertHtmlElement b "table" attrs |> ignore
        b.FramesetOk <- false; b.Mode <- InTable
    | TOpenTag (("area"|"br"|"embed"|"img"|"keygen"|"wbr") as n, attrs, _) ->
        reconstructFormatting b
        insertHtmlElement b n attrs |> ignore; popStack b
        b.FramesetOk <- false
    | TOpenTag ("input", attrs, _) ->
        reconstructFormatting b
        insertHtmlElement b "input" attrs |> ignore; popStack b
        let isHidden = attrs |> List.exists (fun (k,v) -> ln k = "type" && v.ToLowerInvariant() = "hidden")
        if not isHidden then b.FramesetOk <- false
    | TOpenTag (("param"|"source"|"track") as n, attrs, _) ->
        insertHtmlElement b n attrs |> ignore; popStack b
    | TOpenTag ("hr", attrs, _) ->
        if hasInButtonScope b "p" then closePElement b
        insertHtmlElement b "hr" attrs |> ignore; popStack b
        b.FramesetOk <- false
    | TOpenTag ("image", attrs, _) -> mInBody b (TOpenTag ("img", attrs, false))
    | TOpenTag ("textarea", attrs, _) ->
        insertHtmlElement b "textarea" attrs |> ignore
        skipNextLeadingNewline b
        b.FramesetOk <- false
        b.Original <- b.Mode; b.Mode <- TextMode
    | TOpenTag ("xmp", attrs, _) ->
        if hasInButtonScope b "p" then closePElement b
        reconstructFormatting b; b.FramesetOk <- false
        insertHtmlElement b "xmp" attrs |> ignore
        b.Original <- b.Mode; b.Mode <- TextMode
    | TOpenTag ("iframe", attrs, _) ->
        b.FramesetOk <- false
        insertHtmlElement b "iframe" attrs |> ignore
        b.Original <- b.Mode; b.Mode <- TextMode
    | TOpenTag (("noembed"|"noscript") as n, attrs, _) ->
        insertHtmlElement b n attrs |> ignore
        b.Original <- b.Mode; b.Mode <- TextMode
    | TOpenTag ("select", attrs, _) ->
        reconstructFormatting b
        insertHtmlElement b "select" attrs |> ignore
        b.FramesetOk <- false
        b.Mode <- (match b.Mode with InTable | InCaption | InTableBody | InRow | InCell -> InSelectInTable | _ -> InSelect)
    | TOpenTag (("optgroup"|"option") as n, attrs, _) ->
        if isHtml (current b) "option" then popStack b
        reconstructFormatting b
        insertHtmlElement b n attrs |> ignore
    | TOpenTag (("rb"|"rtc") as n, attrs, _) ->
        if hasInScope b "ruby" then generateImpliedEndTags b ""
        insertHtmlElement b n attrs |> ignore
    | TOpenTag (("rp"|"rt") as n, attrs, _) ->
        if hasInScope b "ruby" then generateImpliedEndTags b "rtc"
        insertHtmlElement b n attrs |> ignore
    | TOpenTag ("math", attrs, selfClosing) ->
        reconstructFormatting b
        insertElementNs b "math" MathML attrs |> ignore
        if selfClosing then popStack b
    | TOpenTag ("svg", attrs, selfClosing) ->
        reconstructFormatting b
        insertElementNs b "svg" SVG attrs |> ignore
        if selfClosing then popStack b
    | TOpenTag (("caption"|"col"|"colgroup"|"frame"|"head"|"tbody"|"td"|"tfoot"|"th"|"thead"|"tr"), _, _) ->
        ()  // parse error: ignore
    | TOpenTag (n, attrs, _) ->
        reconstructFormatting b
        insertHtmlElement b n attrs |> ignore
    | TCloseTag "body" ->
        if hasInScope b "body" then b.Mode <- AfterBody
    | TCloseTag "html" ->
        if hasInScope b "body" then (b.Mode <- AfterBody; reprocess b tok)
    | TCloseTag (("address"|"article"|"aside"|"blockquote"|"button"|"center"|"details"|"dialog"|"dir"|"div"|"dl"|"fieldset"|"figcaption"|"figure"|"footer"|"header"|"hgroup"|"listing"|"main"|"menu"|"nav"|"ol"|"pre"|"search"|"section"|"summary"|"ul") as n) ->
        if hasInScope b n then (generateImpliedEndTags b ""; popUntilHtml b n)
    | TCloseTag "form" ->
        if not (stackHas b "template") then
            let node = b.Form
            b.Form <- null
            if not (isNull node) && hasInScope b (ln node.Name) then
                generateImpliedEndTags b ""
                let si = tbArrayIndexOf b.Stack node
                if si >= 0 then b.Stack.RemoveAt si
        else
            if hasInScope b "form" then (generateImpliedEndTags b ""; popUntilHtml b "form")
    | TCloseTag "p" ->
        if not (hasInButtonScope b "p") then (insertHtmlElement b "p" [] |> ignore; popStack b)
        else closePElement b
    | TCloseTag "li" ->
        if hasInListItemScope b "li" then (generateImpliedEndTags b "li"; popUntilHtml b "li")
    | TCloseTag (("dd"|"dt") as n) ->
        if hasInScope b n then (generateImpliedEndTags b n; popUntilHtml b n)
    | TCloseTag n when Set.contains n headingTags ->
        if (headingTags |> Set.exists (fun h -> hasInScope b h)) then
            generateImpliedEndTags b ""
            // pop until any heading element
            let mutable cont = true
            while cont && b.Stack.Count > 0 do
                let c = current b
                popStack b
                if c.Ns = HTML && Set.contains (ln c.Name) headingTags then cont <- false
    | TCloseTag (("a"|"b"|"big"|"code"|"em"|"font"|"i"|"nobr"|"s"|"small"|"strike"|"strong"|"tt"|"u") as n) ->
        adoptionAgencyOrAny b n
    | TCloseTag (("applet"|"marquee"|"object") as n) ->
        if hasInScope b n then (generateImpliedEndTags b ""; popUntilHtml b n; clearFormattingToMarker b)
    | TCloseTag "br" -> mInBody b (TOpenTag ("br", [], false))
    | TCloseTag _ -> anyOtherEndTag b tok
    | TEof ->
        if b.TemplateModes.Count > 0 then mInTemplate b tok
        else ()  // stop parsing

and private skipNextLeadingNewline (b: Builder) =
    // A newline immediately following pre/listing/textarea is ignored. The tokenizer
    // already strips it for textarea/pre via the legacy path; here we strip a leading
    // '\n' from the very next text token by peeking.
    if b.Pos < b.Toks.Length then
        match b.Toks.[b.Pos] with
        | TText s when s.StartsWith("\n") -> b.Toks.[b.Pos] <- TText (s.Substring(1))
        | TText s when s.StartsWith("\r\n") -> b.Toks.[b.Pos] <- TText (s.Substring(2))
        | _ -> ()

and private liCloseLogic (b: Builder) =
    let mutable i = b.Stack.Count - 1
    let mutable cont = true
    while cont && i >= 0 do
        let node = b.Stack.[i]
        if isHtml node "li" then
            generateImpliedEndTags b "li"; popUntilHtml b "li"; cont <- false
        elif isSpecial node && not (node.Ns = HTML && (ln node.Name = "address" || ln node.Name = "div" || ln node.Name = "p")) then
            cont <- false
        else i <- i - 1

and private ddDtCloseLogic (b: Builder) =
    let mutable i = b.Stack.Count - 1
    let mutable cont = true
    while cont && i >= 0 do
        let node = b.Stack.[i]
        if isHtml node "dd" then (generateImpliedEndTags b "dd"; popUntilHtml b "dd"; cont <- false)
        elif isHtml node "dt" then (generateImpliedEndTags b "dt"; popUntilHtml b "dt"; cont <- false)
        elif isSpecial node && not (node.Ns = HTML && (ln node.Name = "address" || ln node.Name = "div" || ln node.Name = "p")) then
            cont <- false
        else i <- i - 1

and private adoptionAgencyOrAny (b: Builder) (n: string) =
    // run adoption; if no formatting element existed it falls back to "any other end tag"
    let exists =
        let mutable i = b.Afe.Count - 1
        let mutable found = false
        let mutable stop = false
        while not stop && i >= 0 do
            let e = b.Afe.[i]
            if e.Kind = TbKind.Marker then stop <- true
            elif ln e.Name = n then found <- true; stop <- true
            else i <- i - 1
        found
    if exists then adoptionAgency b n
    else anyOtherEndTag b (TCloseTag n)

and private anyOtherEndTag (b: Builder) (tok: Token) =
    match tok with
    | TCloseTag name ->
        let lname = ln name
        let mutable i = b.Stack.Count - 1
        let mutable cont = true
        while cont && i >= 0 do
            let node = b.Stack.[i]
            if node.Ns = HTML && ln node.Name = lname then
                generateImpliedEndTags b lname
                while b.Stack.Count > i do popStack b
                cont <- false
            elif isSpecial node then cont <- false  // ignore the end tag
            else i <- i - 1
    | _ -> ()

// ---- Text mode ------------------------------------------------------------
and private mText (b: Builder) (tok: Token) =
    match tok with
    | TText s -> insertChars b s
    | TCloseTag _ -> popStack b; b.Mode <- b.Original
    | TEof -> popStack b; b.Mode <- b.Original; reprocess b tok
    | _ -> ()

// ---- InTable --------------------------------------------------------------
and private mInTable (b: Builder) (tok: Token) =
    match tok with
    | TText _ ->
        b.PendingChars.Clear() |> ignore
        b.Original <- b.Mode; b.Mode <- InTableText; reprocess b tok
    | TComment data -> insertComment b data
    | TDoctype _ -> ()
    | TOpenTag ("caption", attrs, _) ->
        clearStackToTableContext b
        pushMarker b
        insertHtmlElement b "caption" attrs |> ignore
        b.Mode <- InCaption
    | TOpenTag ("colgroup", attrs, _) ->
        clearStackToTableContext b
        insertHtmlElement b "colgroup" attrs |> ignore
        b.Mode <- InColumnGroup
    | TOpenTag ("col", _, _) ->
        clearStackToTableContext b
        insertHtmlElement b "colgroup" [] |> ignore
        b.Mode <- InColumnGroup; reprocess b tok
    | TOpenTag (("tbody"|"tfoot"|"thead") as n, attrs, _) ->
        clearStackToTableContext b
        insertHtmlElement b n attrs |> ignore
        b.Mode <- InTableBody
    | TOpenTag (("td"|"th"|"tr"), _, _) ->
        clearStackToTableContext b
        insertHtmlElement b "tbody" [] |> ignore
        b.Mode <- InTableBody; reprocess b tok
    | TOpenTag ("table", _, _) ->
        if hasInTableScopeWith b "table" then
            popUntilHtml b "table"; resetInsertionMode b; reprocess b tok
    | TCloseTag "table" ->
        if hasInTableScopeWith b "table" then (popUntilHtml b "table"; resetInsertionMode b)
    | TCloseTag ("body"|"caption"|"col"|"colgroup"|"html"|"tbody"|"td"|"tfoot"|"th"|"thead"|"tr") -> ()
    | TOpenTag (("style"|"script"|"template"), _, _) | TCloseTag "template" -> mInHead b tok
    | TOpenTag ("input", attrs, _) when (attrs |> List.exists (fun (k,v) -> ln k = "type" && v.ToLowerInvariant() = "hidden")) ->
        insertHtmlElement b "input" attrs |> ignore; popStack b
    | TOpenTag ("form", attrs, _) ->
        if isNull b.Form && not (stackHas b "template") then
            let f = insertHtmlElement b "form" attrs
            b.Form <- f; popStack b
    | TEof -> mInBody b tok
    | _ ->
        // foster-parent: process in body with foster parenting on
        fosterInBody b tok

and private fosterInBody (b: Builder) (tok: Token) =
    // run the in-body rules with foster parenting enabled, so non-table content
    // inside a table is redirected to just before the table.
    let saved = b.FosterParenting
    b.FosterParenting <- true
    mInBody b tok
    b.FosterParenting <- saved

and private clearStackToTableContext (b: Builder) =
    let mutable cont = true
    while cont do
        let c = current b
        if isNull c then cont <- false
        elif c.Ns = HTML && Set.contains (ln c.Name) (Set.ofList ["table";"template";"html"]) then cont <- false
        else popStack b

// ---- InTableText ----------------------------------------------------------
and private mInTableText (b: Builder) (tok: Token) =
    match tok with
    | TText s -> b.PendingChars.Append(s) |> ignore
    | _ ->
        let pending = b.PendingChars.ToString()
        b.PendingChars.Clear() |> ignore
        b.Mode <- b.Original
        if not (isAllWs pending) then
            // process the characters as "anything else" in InTable → foster into body
            fosterInBody b (TText pending)
        else insertChars b pending
        reprocess b tok

// ---- InCaption ------------------------------------------------------------
and private mInCaption (b: Builder) (tok: Token) =
    match tok with
    | TCloseTag "caption" ->
        if hasInTableScopeWith b "caption" then
            generateImpliedEndTags b ""; popUntilHtml b "caption"; clearFormattingToMarker b; b.Mode <- InTable
    | TOpenTag (("caption"|"col"|"colgroup"|"tbody"|"td"|"tfoot"|"th"|"thead"|"tr"), _, _)
    | TCloseTag "table" ->
        if hasInTableScopeWith b "caption" then
            generateImpliedEndTags b ""; popUntilHtml b "caption"; clearFormattingToMarker b; b.Mode <- InTable; reprocess b tok
    | TCloseTag ("body"|"col"|"colgroup"|"html"|"tbody"|"td"|"tfoot"|"th"|"thead"|"tr") -> ()
    | _ -> mInBody b tok

// ---- InColumnGroup --------------------------------------------------------
and private mInColumnGroup (b: Builder) (tok: Token) =
    match tok with
    | TText s when isAllWs s -> insertChars b s
    | TComment data -> insertComment b data
    | TDoctype _ -> ()
    | TOpenTag ("html", _, _) -> mInBody b tok
    | TOpenTag ("col", attrs, _) -> insertHtmlElement b "col" attrs |> ignore; popStack b
    | TCloseTag "colgroup" -> if isHtml (current b) "colgroup" then (popStack b; b.Mode <- InTable)
    | TCloseTag "col" -> ()
    | TOpenTag ("template", _, _) | TCloseTag "template" -> mInHead b tok
    | TEof -> mInBody b tok
    | _ -> if isHtml (current b) "colgroup" then (popStack b; b.Mode <- InTable; reprocess b tok)

// ---- InTableBody ----------------------------------------------------------
and private mInTableBody (b: Builder) (tok: Token) =
    match tok with
    | TOpenTag ("tr", attrs, _) ->
        clearStackToTableBodyContext b
        insertHtmlElement b "tr" attrs |> ignore; b.Mode <- InRow
    | TOpenTag (("th"|"td"), _, _) ->
        clearStackToTableBodyContext b
        insertHtmlElement b "tr" [] |> ignore; b.Mode <- InRow; reprocess b tok
    | TCloseTag (("tbody"|"tfoot"|"thead") as n) ->
        if hasInTableScopeWith b n then (clearStackToTableBodyContext b; popStack b; b.Mode <- InTable)
    | TOpenTag (("caption"|"col"|"colgroup"|"tbody"|"tfoot"|"thead"), _, _) | TCloseTag "table" ->
        if (hasInTableScopeWith b "tbody" || hasInTableScopeWith b "thead" || hasInTableScopeWith b "tfoot") then
            clearStackToTableBodyContext b; popStack b; b.Mode <- InTable; reprocess b tok
    | TCloseTag ("body"|"caption"|"col"|"colgroup"|"html"|"td"|"th"|"tr") -> ()
    | _ -> mInTable b tok

and private clearStackToTableBodyContext (b: Builder) =
    let mutable cont = true
    while cont do
        let c = current b
        if isNull c then cont <- false
        elif c.Ns = HTML && Set.contains (ln c.Name) (Set.ofList ["tbody";"tfoot";"thead";"template";"html"]) then cont <- false
        else popStack b

// ---- InRow ----------------------------------------------------------------
and private mInRow (b: Builder) (tok: Token) =
    match tok with
    | TOpenTag (("th"|"td") as n, attrs, _) ->
        clearStackToTableRowContext b
        insertHtmlElement b n attrs |> ignore; b.Mode <- InCell; pushMarker b
    | TCloseTag "tr" ->
        if hasInTableScopeWith b "tr" then (clearStackToTableRowContext b; popStack b; b.Mode <- InTableBody)
    | TOpenTag (("caption"|"col"|"colgroup"|"tbody"|"tfoot"|"thead"|"tr"), _, _) | TCloseTag "table" ->
        if hasInTableScopeWith b "tr" then (clearStackToTableRowContext b; popStack b; b.Mode <- InTableBody; reprocess b tok)
    | TCloseTag (("tbody"|"tfoot"|"thead") as n) ->
        if hasInTableScopeWith b n && hasInTableScopeWith b "tr" then
            clearStackToTableRowContext b; popStack b; b.Mode <- InTableBody; reprocess b tok
    | TCloseTag ("body"|"caption"|"col"|"colgroup"|"html"|"td"|"th") -> ()
    | _ -> mInTable b tok

and private clearStackToTableRowContext (b: Builder) =
    let mutable cont = true
    while cont do
        let c = current b
        if isNull c then cont <- false
        elif c.Ns = HTML && Set.contains (ln c.Name) (Set.ofList ["tr";"template";"html"]) then cont <- false
        else popStack b

// ---- InCell ---------------------------------------------------------------
and private mInCell (b: Builder) (tok: Token) =
    match tok with
    | TCloseTag (("td"|"th") as n) ->
        if hasInTableScopeWith b n then
            generateImpliedEndTags b ""; popUntilHtml b n; clearFormattingToMarker b; b.Mode <- InRow
    | TOpenTag (("caption"|"col"|"colgroup"|"tbody"|"td"|"tfoot"|"th"|"thead"|"tr"), _, _) ->
        if (hasInTableScopeWith b "td" || hasInTableScopeWith b "th") then (closeCell b; reprocess b tok)
    | TCloseTag (("body"|"caption"|"col"|"colgroup"|"html")) -> ()
    | TCloseTag (("table"|"tbody"|"tfoot"|"thead"|"tr") as n) ->
        if hasInTableScopeWith b n then (closeCell b; reprocess b tok)
    | _ -> mInBody b tok

and private closeCell (b: Builder) =
    if hasInTableScopeWith b "td" then (generateImpliedEndTags b ""; popUntilHtml b "td"; clearFormattingToMarker b; b.Mode <- InRow)
    elif hasInTableScopeWith b "th" then (generateImpliedEndTags b ""; popUntilHtml b "th"; clearFormattingToMarker b; b.Mode <- InRow)

// ---- InSelect -------------------------------------------------------------
and private mInSelect (b: Builder) (tok: Token) =
    match tok with
    | TText s -> insertChars b s
    | TComment data -> insertComment b data
    | TDoctype _ -> ()
    | TOpenTag ("html", _, _) -> mInBody b tok
    | TOpenTag ("option", attrs, _) ->
        if isHtml (current b) "option" then popStack b
        insertHtmlElement b "option" attrs |> ignore
    | TOpenTag ("optgroup", attrs, _) ->
        if isHtml (current b) "option" then popStack b
        if isHtml (current b) "optgroup" then popStack b
        insertHtmlElement b "optgroup" attrs |> ignore
    | TCloseTag "optgroup" ->
        if isHtml (current b) "option" && b.Stack.Count >= 2 && isHtml b.Stack.[b.Stack.Count-2] "optgroup" then popStack b
        if isHtml (current b) "optgroup" then popStack b
    | TCloseTag "option" -> if isHtml (current b) "option" then popStack b
    | TCloseTag "select" ->
        if hasInTableScopeWith b "select" then (popUntilHtml b "select"; resetInsertionMode b)
    | TOpenTag ("select", _, _) ->
        if hasInTableScopeWith b "select" then (popUntilHtml b "select"; resetInsertionMode b)
    | TOpenTag (("input"|"keygen"|"textarea"), _, _) ->
        if hasInTableScopeWith b "select" then (popUntilHtml b "select"; resetInsertionMode b; reprocess b tok)
    | TOpenTag (("script"|"template"), _, _) | TCloseTag "template" -> mInHead b tok
    | TEof -> mInBody b tok
    | _ -> ()

// ---- InSelectInTable ------------------------------------------------------
and private mInSelectInTable (b: Builder) (tok: Token) =
    match tok with
    | TOpenTag (("caption"|"table"|"tbody"|"tfoot"|"thead"|"tr"|"td"|"th"), _, _) ->
        popUntilHtml b "select"; resetInsertionMode b; reprocess b tok
    | TCloseTag (("caption"|"table"|"tbody"|"tfoot"|"thead"|"tr"|"td"|"th") as n) ->
        if hasInTableScopeWith b n then (popUntilHtml b "select"; resetInsertionMode b; reprocess b tok)
    | _ -> mInSelect b tok

// ---- InTemplate -----------------------------------------------------------
and private mInTemplate (b: Builder) (tok: Token) =
    match tok with
    | TText _ | TComment _ | TDoctype _ -> mInBody b tok
    | TOpenTag (("base"|"basefont"|"bgsound"|"link"|"meta"|"noframes"|"script"|"style"|"template"|"title"), _, _) | TCloseTag "template" -> mInHead b tok
    | TOpenTag (("caption"|"colgroup"|"tbody"|"tfoot"|"thead"), _, _) ->
        setTemplateMode b InTable; b.Mode <- InTable; reprocess b tok
    | TOpenTag ("col", _, _) -> setTemplateMode b InColumnGroup; b.Mode <- InColumnGroup; reprocess b tok
    | TOpenTag ("tr", _, _) -> setTemplateMode b InTableBody; b.Mode <- InTableBody; reprocess b tok
    | TOpenTag (("td"|"th"), _, _) -> setTemplateMode b InRow; b.Mode <- InRow; reprocess b tok
    | TEof ->
        if not (stackHas b "template") then ()  // stop
        else
            popUntilHtml b "template"; clearFormattingToMarker b
            if b.TemplateModes.Count > 0 then b.TemplateModes.RemoveAt(b.TemplateModes.Count - 1)
            resetInsertionMode b; reprocess b tok
    | TOpenTag _ -> setTemplateMode b InBody; b.Mode <- InBody; reprocess b tok
    | TCloseTag _ -> ()

and private setTemplateMode (b: Builder) (m: Mode) =
    if b.TemplateModes.Count > 0 then b.TemplateModes.[b.TemplateModes.Count - 1] <- m
    else b.TemplateModes.Add m

// ---- AfterBody ------------------------------------------------------------
and private mAfterBody (b: Builder) (tok: Token) =
    match tok with
    | TText s when isAllWs s -> mInBody b tok
    | TComment data -> if b.Stack.Count > 0 then (let html = b.Stack.[0] in html.Children.Add (tbComment data))
    | TDoctype _ -> ()
    | TOpenTag ("html", _, _) -> mInBody b tok
    | TCloseTag "html" -> if not b.Fragment then b.Mode <- AfterAfterBody
    | TEof -> ()
    | _ -> b.Mode <- InBody; reprocess b tok

// ---- InFrameset -----------------------------------------------------------
and private mInFrameset (b: Builder) (tok: Token) =
    match tok with
    | TText s -> insertChars b (s |> String.filter isWsChar)
    | TComment data -> insertComment b data
    | TDoctype _ -> ()
    | TOpenTag ("html", _, _) -> mInBody b tok
    | TOpenTag ("frameset", attrs, _) -> insertHtmlElement b "frameset" attrs |> ignore
    | TCloseTag "frameset" ->
        if not (isHtml (current b) "html") then
            popStack b
            if not b.Fragment && not (isHtml (current b) "frameset") then b.Mode <- AfterFrameset
    | TOpenTag ("frame", attrs, _) -> insertHtmlElement b "frame" attrs |> ignore; popStack b
    | TOpenTag ("noframes", _, _) -> mInHead b tok
    | TEof -> ()
    | _ -> ()

// ---- AfterFrameset --------------------------------------------------------
and private mAfterFrameset (b: Builder) (tok: Token) =
    match tok with
    | TText s -> insertChars b (s |> String.filter isWsChar)
    | TComment data -> insertComment b data
    | TOpenTag ("html", _, _) -> mInBody b tok
    | TCloseTag "html" -> b.Mode <- AfterAfterFrameset
    | TOpenTag ("noframes", _, _) -> mInHead b tok
    | _ -> ()

// ---- AfterAfterBody / AfterAfterFrameset ----------------------------------
and private mAfterAfterBody (b: Builder) (tok: Token) =
    match tok with
    | TComment data -> b.Doc.Children.Add (tbComment data)
    | TDoctype _ | TOpenTag ("html", _, _) -> mInBody b tok
    | TText s when isAllWs s -> mInBody b tok
    | TEof -> ()
    | _ -> b.Mode <- InBody; reprocess b tok

and private mAfterAfterFrameset (b: Builder) (tok: Token) =
    match tok with
    | TComment data -> b.Doc.Children.Add (tbComment data)
    | TDoctype _ | TOpenTag ("html", _, _) -> mInBody b tok
    | TText s when isAllWs s -> mInBody b tok
    | TOpenTag ("noframes", _, _) -> mInHead b tok
    | TEof -> ()
    | _ -> ()

// ---------------------------------------------------------------------------
// Driver
// ---------------------------------------------------------------------------
let private createBuilder (tokens: Token[]) (fragmentContext: TbNode) (tree: TreeContext option) : Builder =
    let doc = TbNode(TbKind.Document, "#document", HTML, [])
    match tree with
    | Some ctx -> doc.Bind ctx
    | None -> ()
    let b =
        { Toks = tokens; Pos = 0; Doc = doc
          Stack = ResizeArray<TbNode>(); Afe = ResizeArray<TbNode>()
          TemplateModes = ResizeArray<Mode>()
          Mode = Initial; Original = Initial
          Head = null; Form = null; FramesetOk = true; Quirks = 0
          Fragment = not (isNull fragmentContext); Context = fragmentContext
          FosterParenting = false
          PendingChars = System.Text.StringBuilder() }
    if b.Fragment then
        let html = tbElem "html" HTML []
        doc.Children.Add html
        push b html
        b.Mode <- InBody
        resetInsertionMode b
    b

let private buildDocument (tokens: Token[]) (fragmentContext: TbNode) : Builder =
    let b = createBuilder tokens fragmentContext None
    let mutable stop = false
    while not stop && b.Pos < b.Toks.Length do
        let tok = b.Toks.[b.Pos]
        b.Pos <- b.Pos + 1
        dispatch b tok
        match tok with TEof -> stop <- true | _ -> ()
    b

/// Find the <html> element under the document (guaranteed by the modes).
let private documentHtml (b: Builder) : TbNode =
    let mutable res : TbNode = null
    b.Doc.Children.Iter(fun c ->
        if c.Kind = TbKind.Elem && ln c.Name = "html" then res <- c)
    res

/// Parse a full HTML/SVG document into the engine's immutable Node tree.
let parse (html: string) : Node =
    try
        let tokens = tokenizeArray html
        let b = buildDocument tokens null
        let htmlNode = documentHtml b
        if isNull htmlNode then ensureDocumentStructure [] |> fosterParent
        else
            // ensure head + body exist (modes guarantee, but be defensive)
            let mutable hasHead = false
            let mutable hasBody = false
            htmlNode.Children.Iter(fun c ->
                if c.Kind = TbKind.Elem then
                    match ln c.Name with
                    | "head" -> hasHead <- true
                    | "body" -> hasBody <- true
                    | _ -> ())
            if not hasHead then htmlNode.Children.InsertBefore(htmlNode.Children.First, tbElem "head" HTML [])
            if not hasBody then htmlNode.Children.Add(tbElem "body" HTML [])
            tbFreeze htmlNode
    with
    | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
    | ex ->
        printfn "HTML parse (SM) error: %s" ex.Message
        ensureDocumentStructure [] |> fosterParent

/// Parse a document, returning the tree plus the detected quirks mode
/// (0 = no-quirks, 1 = quirks, 2 = limited-quirks). For future layout wiring.
let parseDocumentWithQuirks (html: string) : Node * int =
    try
        let tokens = tokenizeArray html
        let b = buildDocument tokens null
        let htmlNode = documentHtml b
        let node =
            if isNull htmlNode then ensureDocumentStructure [] |> fosterParent
            else tbFreeze htmlNode
        (node, b.Quirks)
    with
    | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
    | _ -> (ensureDocumentStructure [] |> fosterParent, 1)

/// Preserve script source only for the static VM's executable-content classification.
let parseStaticVmDocument (html: string) : Node * int =
    try
        let tokens = tokenizeResizeArray true html |> Seq.toArray
        let b = buildDocument tokens null
        let htmlNode = documentHtml b
        let node =
            if isNull htmlNode then ensureDocumentStructure [] |> fosterParent
            else tbFreeze htmlNode
        node, b.Quirks
    with
    | :? System.OutOfMemoryException -> reraise ()
    | _ -> (ensureDocumentStructure [] |> fosterParent, 1)

/// A DOMParser document also keeps declarations and comments outside its document element.
let parseInertHtmlDocument (html: string) : Node list =
    let b = buildDocument (tokenizeResizeArray true html |> Seq.toArray) null
    let children = tbFreezeChildren b.Doc
    if isNull (documentHtml b) then children @ [ ensureDocumentStructure [] |> fosterParent ]
    else children

let private parseFragmentTokens (tokens: Token[]) : Node list =
    let context = tbElem "body" HTML []
    let b = buildDocument tokens context
    // The fragment's nodes are the children of the html root created by the
    // same tree-construction modes used for whole documents.
    match documentHtml b with
    | n when not (isNull n) -> tbFreezeChildren n
    | _ -> []

/// Parse an HTML fragment (innerHTML) in a body context.
let parseFragment (html: string) : Node list =
    try
        parseFragmentTokens (tokenizeArray html)
    with
    | :? System.OutOfMemoryException -> reraise ()
    | ex ->
        printfn "HTML parseFragment (SM) error: %s" ex.Message
        []

/// Inert fragment parsing for VM innerHTML/DOMParser: script text survives
/// tokenization but is never executed by the fragment parser.
let parseFragmentPreservingScripts (html: string) : Node list =
    parseFragmentTokens (tokenizeResizeArray true html |> Seq.toArray)

/// A script reached in source order; Source is the script element's exact raw
/// text (not entity-decoded), and Node is the node already inserted in the DOM.
type PendingScript = {
    Node: Browser.MutableDom.DomNode
    Source: string
    Src: string option
    Type: string option
    Async: bool
    Defer: bool
}

type MutableParseStep =
    | PausedScript of PendingScript
    | QueuedScript of PendingScript
    | ModuleScript of PendingScript
    /// An import map (type="importmap"); HTML prepares it at once, without pausing the parser.
    | ImportMapScript of PendingScript
    | Complete

/// Per-document parser state: the only tree is DocumentNode's mutable DOM
/// subtree. Open-element/formatting entries hold identities in that tree.
type MutableParseState = private {
    Builder: Builder
    Lexer: LexerState
    Pending: PendingTokens
    FactoryValue: Browser.MutableDom.NodeFactory
    mutable Lookahead: Token option
    mutable Waiting: bool
    mutable Done: bool
    mutable WritePosition: int option
} with
    member this.Factory = this.FactoryValue
    member this.DocumentNode = this.Builder.Doc.Backing.Value
    member this.DocumentElement =
        this.DocumentNode.children
        |> List.tryFind (fun n ->
            match n.kind with
            | Browser.MutableDom.ElementNode (name, _, _, _) -> name = "html"
            | _ -> false)
    member this.Head =
        this.DocumentElement
        |> Option.bind (fun html ->
            html.children |> List.tryFind (fun n ->
                match n.kind with Browser.MutableDom.ElementNode ("head", _, _, _) -> true | _ -> false))
    member this.Body =
        this.DocumentElement
        |> Option.bind (fun html ->
            html.children |> List.tryFind (fun n ->
                match n.kind with Browser.MutableDom.ElementNode ("body", _, _, _) -> true | _ -> false))
    member this.Quirks = this.Builder.Quirks

let startMutableDocument (factory: Browser.MutableDom.NodeFactory) (html: string) : MutableParseState =
    let tree = { Factory = factory; Nodes = System.Collections.Generic.Dictionary<int, TbNode>() }
    let builder = createBuilder [||] null (Some tree)
    let document = builder.Doc.Backing.Value
    document.ownerDocument <- None
    factory.ownerDocument <- Some document
    { Builder = builder
      Lexer = { Input = normalizeInput html; Pos = 0 }
      Pending = { First = TEof; Second = TEof }
      FactoryValue = factory
      Lookahead = None
      Waiting = false
      Done = false
      WritePosition = None }

let pendingScript (node: Browser.MutableDom.DomNode) =
    match node.kind with
    | Browser.MutableDom.ElementNode (_, attrs, _, _) ->
        { Node = node
          Source =
            node.children |> List.choose (fun n ->
                match n.kind with Browser.MutableDom.TextNode text -> Some text | _ -> None)
            |> String.concat ""
          Src = Map.tryFind "src" attrs
          Type = Map.tryFind "type" attrs
          Async = Map.containsKey "async" attrs
          Defer = Map.containsKey "defer" attrs }
    | _ -> invalidOp "Parser script is not an element"

/// Advance until the next executable script boundary or the end of input.
/// Non-blocking external scripts are reported in encounter order without
/// stopping the tokenizer; the caller schedules them and calls advance again.
let advanceMutableDocument (state: MutableParseState) : MutableParseStep =
    if state.Waiting then invalidOp "Resume the pending parser-blocking script before advancing"
    elif state.Done then Complete
    else
        let b = state.Builder
        let mutable result : MutableParseStep option = None
        while result.IsNone do
            let tok =
                match state.Lookahead with
                | Some next -> state.Lookahead <- None; next
                | None -> nextTreeToken true state.Lexer state.Pending
            // <pre>/<listing> strip the first newline through the builder's
            // existing one-token lookahead rule.
            let lookahead =
                match tok with
                | TOpenTag (name, _, _) when
                    name.Equals("pre", System.StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("listing", System.StringComparison.OrdinalIgnoreCase) ->
                    Some (nextTreeToken true state.Lexer state.Pending)
                | _ -> None
            b.Toks <- match lookahead with Some next -> [|tok; next|] | None -> [|tok|]
            b.Pos <- 1
            let endingScript =
                match tok with
                | TCloseTag name when name.Equals("script", System.StringComparison.OrdinalIgnoreCase) &&
                                      b.Mode = TextMode && isHtml (current b) "script" ->
                    (current b).Backing
                | TEof when b.Mode = TextMode && isHtml (current b) "script" ->
                    (current b).Backing
                | _ -> None
            let inTemplate = stackHas b "template"
            dispatch b tok
            match lookahead with
            | Some _ -> state.Lookahead <- Some b.Toks.[1]
            | None -> ()
            match endingScript with
            | Some script when not inTemplate ->
                let info = pendingScript script
                match scriptKind info.Type ((Browser.MutableDom.getAttribute script "nomodule").IsSome) with
                | Module -> result <- Some (ModuleScript info)
                | DataBlock when isImportMapType info.Type -> result <- Some (ImportMapScript info)
                | DataBlock -> ()
                | NoModuleClassic ->
                    // Preparation has consumed this classic script even if its marker is later removed.
                    if info.Src.IsSome || info.Source <> "" then script.inertScript <- true
                | Classic when info.Src.IsSome && (info.Async || info.Defer) ->
                    result <- Some (QueuedScript info)
                | Classic ->
                    state.Waiting <- true
                    result <- Some (PausedScript info)
            | _ -> ()
            if tok = TEof && not state.Waiting then
                state.Done <- true
                if result.IsNone then result <- Some Complete
        result.Value

let resumeMutableDocument (state: MutableParseState) : MutableParseStep =
    if not state.Waiting then invalidOp "No parser-blocking script is pending"
    state.Waiting <- false
    // Consecutive writes can split a CRLF. Normalize their combined input
    // without changing the tokenizer's position in the preceding document.
    match state.WritePosition with
    | Some finish ->
        let lexer = state.Lexer
        let mutable i = lexer.Pos
        while i < finish && lexer.Input.[i] <> '\r' do i <- i + 1
        if i < finish then
            let normalized = normalizeInput (lexer.Input.Substring(i, finish - i))
            lexer.Input <- lexer.Input.Substring(0, i) + normalized + lexer.Input.Substring(finish)
    | None -> ()
    state.WritePosition <- None
    advanceMutableDocument state

/// Insert markup at the tokenizer's current insertion point while a classic
/// parser-blocking script runs. Sequential writes keep their call order.
let writeMutableDocument (state: MutableParseState) (html: string) =
    if not state.Waiting then invalidOp "document.write requires a running parser-blocking script"
    let lexer = state.Lexer
    let at = defaultArg state.WritePosition lexer.Pos
    lexer.Input <- lexer.Input.Insert(at, html)
    state.WritePosition <- Some (at + html.Length)

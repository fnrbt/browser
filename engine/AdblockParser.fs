/// EasyList/Adblock Plus filter list parser.
/// Manual parsing consistent with HtmlParser.fs / CssParser.fs style.
module Browser.AdblockParser

open Browser.AdblockFilter

// ============================================================================
// Parser helpers
// ============================================================================

/// Split a string by a separator char, trimming empty entries
let private splitBy (sep: char) (s: string) =
    s.Split(sep) |> Array.toList |> List.filter (fun p -> p <> "")

/// Check if a line is a comment or metadata
let private isComment (line: string) =
    line.StartsWith("!") || line.StartsWith("[")

/// Check if a line is blank
let private isBlank (line: string) =
    line.Length = 0

// ============================================================================
// Option parsing ($option1,option2,...)
// ============================================================================

let private defaultOptions = {
    ResourceTypes = None
    Domains = []
    ThirdParty = None
    MatchCase = false
    Important = false
}

let private parseResourceType (opt: string) : ResourceType option =
    match opt with
    | "script" -> Some Script
    | "image" -> Some Image
    | "stylesheet" | "css" -> Some Stylesheet
    | "font" -> Some Font
    | "media" -> Some Media
    | "xmlhttprequest" | "xhr" -> Some XmlHttpRequest
    | "subdocument" -> Some SubDocument
    | "websocket" -> Some Websocket
    | "other" -> Some Other
    | _ -> None

/// Parse the $options portion of a network filter
let private parseOptions (optStr: string) : FilterOptions =
    let parts = splitBy ',' optStr
    let mutable resourceTypes = Set.empty
    let mutable hasResourceType = false
    let mutable domains = []
    let mutable thirdParty = None
    let mutable matchCase = false
    let mutable important = false

    for part in parts do
        let p = part.Trim()
        if p = "third-party" || p = "3p" then
            thirdParty <- Some true
        elif p = "~third-party" || p = "1p" || p = "first-party" then
            thirdParty <- Some false
        elif p = "match-case" then
            matchCase <- true
        elif p = "important" then
            important <- true
        elif p.StartsWith("domain=") then
            let domainStr = p.Substring(7)
            let domParts = domainStr.Split('|') |> Array.toList
            for d in domParts do
                if d.StartsWith("~") then
                    domains <- (d.Substring(1), false) :: domains
                else
                    domains <- (d, true) :: domains
        else
            // Try as resource type
            let negated = p.StartsWith("~")
            let typeName = if negated then p.Substring(1) else p
            match parseResourceType typeName with
            | Some rt ->
                if not negated then
                    hasResourceType <- true
                    resourceTypes <- resourceTypes.Add(rt)
            | None -> () // Unknown option, ignore

    {
        ResourceTypes = if hasResourceType then Some resourceTypes else None
        Domains = List.rev domains
        ThirdParty = thirdParty
        MatchCase = matchCase
        Important = important
    }

// ============================================================================
// Token extraction for index
// ============================================================================

/// Extract alphanumeric tokens from a pattern string for indexing.
/// Prefers tokens of 5+ chars; falls back to shorter ones if needed.
let internal extractTokens (pattern: string) : string list =
    let tokens = System.Collections.Generic.List<string>()
    let mutable i = 0
    let lower = pattern.ToLowerInvariant()
    while i < lower.Length do
        if System.Char.IsLetterOrDigit(lower.[i]) then
            let start = i
            while i < lower.Length && System.Char.IsLetterOrDigit(lower.[i]) do
                i <- i + 1
            let tok = lower.Substring(start, i - start)
            if tok.Length >= 3 then
                tokens.Add(tok)
        else
            i <- i + 1
    tokens |> Seq.toList

// ============================================================================
// Network pattern parsing
// ============================================================================

/// Parse the pattern portion of a network filter line (before $options)
let private parsePattern (raw: string) : NetworkPattern =
    if raw.StartsWith("/") && raw.EndsWith("/") && raw.Length > 2 then
        // Regex pattern: /regex/
        RegexPattern (raw.Substring(1, raw.Length - 2))
    elif raw.StartsWith("||") then
        // Domain anchor: ||domain.com^/path
        let rest = raw.Substring(2)
        // Find the end of domain (^ or / or end)
        let mutable domEnd = rest.Length
        for i in 0 .. rest.Length - 1 do
            if domEnd = rest.Length && (rest.[i] = '^' || rest.[i] = '/') then
                domEnd <- i
        let domain = rest.Substring(0, domEnd)
        let path =
            if domEnd < rest.Length then
                let p = rest.Substring(domEnd)
                // Remove trailing ^ separator
                let p = if p = "^" then "" else p.TrimStart('^')
                if p = "" then None else Some p
            else None
        DomainAnchor (domain.ToLowerInvariant(), path)
    elif raw.Contains("*") then
        // Wildcard pattern: split on *
        let parts = raw.Split('*') |> Array.toList
        WildcardPattern parts
    else
        PlainPattern raw

/// Parse a single network filter line into a NetworkFilter
let private parseNetworkLine (line: string) : NetworkFilter option =
    let mutable text = line.Trim()

    // Check for exception prefix @@
    let isException = text.StartsWith("@@")
    if isException then
        text <- text.Substring(2)

    // Split pattern from options at the last unescaped $
    // But be careful: $ inside regex patterns should not split
    let mutable optStr = ""
    let mutable patStr = text

    // Find $ that separates pattern from options
    // Heuristic: last $ that's not inside a regex /pattern/
    let dollarIdx =
        if text.StartsWith("/") && text.Contains("/") then
            // Possible regex — find the closing / first
            let closeSlash = text.IndexOf('/', 1)
            if closeSlash > 0 then
                let afterRegex = text.IndexOf('$', closeSlash)
                if afterRegex > 0 then afterRegex else -1
            else
                text.LastIndexOf('$')
        else
            text.LastIndexOf('$')

    let options =
        if dollarIdx > 0 then
            optStr <- text.Substring(dollarIdx + 1)
            patStr <- text.Substring(0, dollarIdx)
            parseOptions optStr
        else
            defaultOptions

    if patStr = "" then None
    else

    let pattern = parsePattern patStr
    let tokens =
        match pattern with
        | PlainPattern s -> extractTokens s
        | WildcardPattern parts -> parts |> List.collect extractTokens
        | RegexPattern _ -> []  // Can't reliably extract tokens from regex
        | DomainAnchor (domain, pathOpt) ->
            let domTokens = extractTokens domain
            let pathTokens = match pathOpt with Some p -> extractTokens p | None -> []
            domTokens @ pathTokens

    Some {
        Pattern = pattern
        Options = options
        IsException = isException
        RawText = line
        TokensForIndex = tokens
    }

// ============================================================================
// Cosmetic filter parsing
// ============================================================================

/// Parse a cosmetic filter line: domain##selector or ##selector or domain#@#selector
let private parseCosmeticLine (line: string) : CosmeticFilter option =
    // Try exception first: #@#
    let exIdx = line.IndexOf("#@#")
    if exIdx >= 0 then
        let domainPart = line.Substring(0, exIdx)
        let selector = line.Substring(exIdx + 3).Trim()
        if selector = "" then None
        else
            let domains =
                if domainPart = "" then []
                else
                    splitBy ',' domainPart
                    |> List.map (fun d ->
                        if d.StartsWith("~") then (d.Substring(1), false)
                        else (d, true))
            Some { Domains = domains; SelectorText = selector; IsException = true }
    else
        // Normal cosmetic: ## (find first ## that's not #@#)
        let hashIdx = line.IndexOf("##")
        if hashIdx >= 0 then
            let domainPart = line.Substring(0, hashIdx)
            let selector = line.Substring(hashIdx + 2).Trim()
            if selector = "" then None
            else
                let domains =
                    if domainPart = "" then []
                    else
                        splitBy ',' domainPart
                        |> List.map (fun d ->
                            if d.StartsWith("~") then (d.Substring(1), false)
                            else (d, true))
                Some { Domains = domains; SelectorText = selector; IsException = false }
        else
            None

// ============================================================================
// Line classification
// ============================================================================

type private LineType =
    | CommentLine
    | BlankLine
    | CosmeticLine
    | NetworkLine

let private classifyLine (line: string) : LineType =
    if isBlank line then BlankLine
    elif isComment line then CommentLine
    elif line.Contains("##") || line.Contains("#@#") then CosmeticLine
    else NetworkLine

// ============================================================================
// Public API
// ============================================================================

/// Parse a complete filter list (e.g., EasyList) into a FilterSet
let parseFilterList (text: string) : FilterSet =
    let lines = text.Split([| '\n'; '\r' |], System.StringSplitOptions.RemoveEmptyEntries)

    let mutable networkFilters = []
    let mutable networkExceptions = []
    let mutable cosmeticFilters = []
    let mutable cosmeticExceptions = []

    for line in lines do
        let trimmed = line.Trim()
        match classifyLine trimmed with
        | BlankLine | CommentLine -> ()
        | CosmeticLine ->
            match parseCosmeticLine trimmed with
            | Some cf ->
                if cf.IsException then
                    cosmeticExceptions <- cf :: cosmeticExceptions
                else
                    cosmeticFilters <- cf :: cosmeticFilters
            | None -> ()
        | NetworkLine ->
            match parseNetworkLine trimmed with
            | Some nf ->
                if nf.IsException then
                    networkExceptions <- nf :: networkExceptions
                else
                    networkFilters <- nf :: networkFilters
            | None -> ()

    {
        NetworkFilters = List.rev networkFilters
        NetworkExceptions = List.rev networkExceptions
        CosmeticFilters = List.rev cosmeticFilters
        CosmeticExceptions = List.rev cosmeticExceptions
    }

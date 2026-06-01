/// Tokenization-based network URL matching engine.
/// Improvements over Brave: bounded regex cache, word-boundary verification,
/// smarter token selection with global frequency analysis.
module Browser.AdblockNetwork

open System.Collections.Generic
open System.Text.RegularExpressions
open Browser.AdblockFilter

// ============================================================================
// LRU Regex Cache (bounded, unlike Brave's unbounded cache)
// ============================================================================

type RegexCache(maxSize: int) =
    let cache = Dictionary<string, Regex>()
    let order = LinkedList<string>()
    let gate = obj()

    member _.Get(pattern: string) : Regex =
        lock gate (fun () ->
            match cache.TryGetValue(pattern) with
            | true, regex ->
                // Move to front (most recently used)
                order.Remove(pattern) |> ignore
                order.AddFirst(pattern) |> ignore
                regex
            | false, _ ->
                // Compile and cache
                let regex =
                    try Regex(pattern, RegexOptions.Compiled ||| RegexOptions.IgnoreCase, System.TimeSpan.FromMilliseconds(50.0))
                    with _ -> Regex("(?!)")  // Never-match fallback
                if cache.Count >= maxSize && order.Last <> null then
                    // Evict least recently used
                    let last = order.Last.Value
                    order.RemoveLast()
                    cache.Remove(last) |> ignore
                cache.[pattern] <- regex
                order.AddFirst(pattern) |> ignore
                regex)

let private regexCache = RegexCache(512)

// ============================================================================
// Token index for fast filter lookup
// ============================================================================

type TokenIndex = {
    Buckets: Dictionary<string, NetworkFilter list>
    Fallback: NetworkFilter list
}

/// Build a token index from a list of network filters.
/// Uses global frequency analysis to pick the most discriminating token per filter.
let buildTokenIndex (filters: NetworkFilter list) : TokenIndex =
    // Phase 1: Count global frequency of each token across all filters
    let freq = Dictionary<string, int>()
    for f in filters do
        for tok in f.TokensForIndex do
            match freq.TryGetValue(tok) with
            | true, count -> freq.[tok] <- count + 1
            | false, _ -> freq.[tok] <- 1

    // Phase 2: For each filter, pick the best token (lowest frequency, prefer longer)
    let buckets = Dictionary<string, ResizeArray<NetworkFilter>>()
    let fallback = ResizeArray<NetworkFilter>()

    for f in filters do
        if f.TokensForIndex.IsEmpty then
            fallback.Add(f)
        else
            // Pick token with lowest global frequency; tiebreak by length (longer = better)
            let bestToken =
                f.TokensForIndex
                |> List.sortBy (fun tok ->
                    let count = match freq.TryGetValue(tok) with true, c -> c | _ -> 999999
                    (count, -tok.Length))
                |> List.head
            match buckets.TryGetValue(bestToken) with
            | true, list -> list.Add(f)
            | false, _ ->
                let list = ResizeArray<NetworkFilter>()
                list.Add(f)
                buckets.[bestToken] <- list

    let resultBuckets = Dictionary<string, NetworkFilter list>()
    for kv in buckets do
        resultBuckets.[kv.Key] <- kv.Value |> Seq.toList

    { Buckets = resultBuckets; Fallback = fallback |> Seq.toList }

// ============================================================================
// URL tokenization
// ============================================================================

/// Extract tokens from a URL for index lookup
let private tokenizeUrl (url: string) : string list =
    Browser.AdblockParser.extractTokens url

// ============================================================================
// Word-boundary verification (improvement over Brave)
// ============================================================================

/// Characters that count as URL word boundaries
let private isBoundaryChar (c: char) =
    c = '/' || c = '.' || c = '-' || c = '_' || c = '=' || c = '?' || c = '&' || c = '^'

/// For short patterns (<5 chars), verify the match occurs at a word boundary
/// to prevent "ad" from matching inside "ipad", "upload", etc.
let private isAtWordBoundary (url: string) (matchIdx: int) (matchLen: int) : bool =
    let atStart = matchIdx = 0 || isBoundaryChar url.[matchIdx - 1]
    let endIdx = matchIdx + matchLen
    let atEnd = endIdx >= url.Length || isBoundaryChar url.[endIdx]
    atStart && atEnd

// ============================================================================
// Pattern matching
// ============================================================================

/// Test if a network pattern matches a URL
let private matchPattern (pattern: NetworkPattern) (url: string) (urlLower: string) (matchCase: bool) : bool =
    let target = if matchCase then url else urlLower

    match pattern with
    | PlainPattern plain ->
        let needle = if matchCase then plain else plain.ToLowerInvariant()
        let idx = target.IndexOf(needle, System.StringComparison.Ordinal)
        if idx < 0 then false
        elif needle.Length < 5 then isAtWordBoundary target idx needle.Length
        else true

    | WildcardPattern parts ->
        // All parts must appear in order
        let mutable pos = 0
        let mutable ok = true
        for part in parts do
            if ok then
                let needle = if matchCase then part else part.ToLowerInvariant()
                let idx = target.IndexOf(needle, pos, System.StringComparison.Ordinal)
                if idx < 0 then ok <- false
                else pos <- idx + needle.Length
        ok

    | RegexPattern regexStr ->
        let regex = regexCache.Get(regexStr)
        try regex.IsMatch(url)
        with :? RegexMatchTimeoutException -> false

    | DomainAnchor (domain, pathOpt) ->
        // Domain must match at a domain boundary in the URL
        let domainMatches =
            // Extract host from URL
            let hostStart =
                let idx = urlLower.IndexOf("://")
                if idx >= 0 then idx + 3 else 0
            let hostEnd =
                let idx = urlLower.IndexOf('/', hostStart)
                if idx >= 0 then idx else urlLower.Length
            let host = urlLower.Substring(hostStart, hostEnd - hostStart)
            // Remove port
            let host =
                let idx = host.IndexOf(':')
                if idx >= 0 then host.Substring(0, idx) else host
            host = domain || host.EndsWith("." + domain)

        if not domainMatches then false
        else
            match pathOpt with
            | None -> true
            | Some path ->
                // Find path portion of URL
                let pathStart =
                    let idx = urlLower.IndexOf("://")
                    if idx >= 0 then
                        let afterScheme = idx + 3
                        let slashIdx = urlLower.IndexOf('/', afterScheme)
                        if slashIdx >= 0 then slashIdx else urlLower.Length
                    else 0
                let urlPath = target.Substring(pathStart)
                let needle = if matchCase then path else path.ToLowerInvariant()
                urlPath.Contains(needle)

// ============================================================================
// Filter option checking
// ============================================================================

/// Check if a URL is third-party relative to the source URL
let private isThirdParty (url: string) (sourceUrl: string) : bool =
    let extractDomain (u: string) =
        try
            let host = System.Uri(u).Host
            // Get registrable domain (last two parts for simplicity)
            let parts = host.Split('.')
            if parts.Length >= 2 then
                parts.[parts.Length - 2] + "." + parts.[parts.Length - 1]
            else host
        with _ -> ""
    let urlDomain = extractDomain url
    let srcDomain = extractDomain sourceUrl
    urlDomain <> "" && srcDomain <> "" && urlDomain <> srcDomain

/// Check if a domain matches a filter's domain restrictions
let private matchesDomains (domains: (string * bool) list) (pageHost: string) : bool =
    if domains.IsEmpty then true
    else
        let hostLower = pageHost.ToLowerInvariant()
        let hasIncludes = domains |> List.exists snd
        let mutable result = not hasIncludes  // Default: include all if no positive domains
        for (domain, isInclude) in domains do
            if hostLower = domain || hostLower.EndsWith("." + domain) then
                result <- isInclude
        result

/// Check if all filter options match
let private matchOptions (opts: FilterOptions) (url: string) (sourceUrl: string) (resourceType: ResourceType) : bool =
    // Resource type check
    let typeOk =
        match opts.ResourceTypes with
        | None -> true
        | Some types -> types.Contains(resourceType)

    // Third-party check
    let tpOk =
        match opts.ThirdParty with
        | None -> true
        | Some tp -> isThirdParty url sourceUrl = tp

    // Domain check
    let domOk =
        if opts.Domains.IsEmpty then true
        else
            let host = try System.Uri(sourceUrl).Host with _ -> ""
            matchesDomains opts.Domains host

    typeOk && tpOk && domOk

// ============================================================================
// Main matching API
// ============================================================================

type MatchResult = Block | Allow | NoMatch

/// Check if a URL should be blocked by the adblock engine
let checkUrl (blockIndex: TokenIndex) (allowIndex: TokenIndex) (url: string) (sourceUrl: string) (resourceType: ResourceType) : MatchResult =
    let urlLower = url.ToLowerInvariant()
    let urlTokens = tokenizeUrl urlLower

    // Collect candidate block filters from token buckets + fallback
    let candidates = ResizeArray<NetworkFilter>()

    for tok in urlTokens do
        match blockIndex.Buckets.TryGetValue(tok) with
        | true, filters -> candidates.AddRange(filters)
        | false, _ -> ()

    for f in blockIndex.Fallback do
        candidates.Add(f)

    // Test candidates for a match
    let mutable blocked = false
    let mutable blockingFilter = None

    for f in candidates do
        if not blocked then
            if matchPattern f.Pattern url urlLower f.Options.MatchCase &&
               matchOptions f.Options url sourceUrl resourceType then
                blocked <- true
                blockingFilter <- Some f

    if not blocked then NoMatch
    else

    // Check exception rules
    let exCandidates = ResizeArray<NetworkFilter>()
    for tok in urlTokens do
        match allowIndex.Buckets.TryGetValue(tok) with
        | true, filters -> exCandidates.AddRange(filters)
        | false, _ -> ()
    for f in allowIndex.Fallback do
        exCandidates.Add(f)

    let mutable allowed = false
    for f in exCandidates do
        if not allowed then
            if matchPattern f.Pattern url urlLower f.Options.MatchCase &&
               matchOptions f.Options url sourceUrl resourceType then
                // Exception with $important overrides even $important blocks
                let blockIsImportant = match blockingFilter with Some bf -> bf.Options.Important | None -> false
                if f.Options.Important || not blockIsImportant then
                    allowed <- true

    if allowed then Allow else Block

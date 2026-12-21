/// Top-level adblock engine API: initialization, loading, query.
module Browser.AdblockEngine

open Browser.AdblockFilter
open Browser.AdblockNetwork

// ============================================================================
// Engine state
// ============================================================================

type AdblockState = {
    FilterSet: FilterSet
    BlockIndex: TokenIndex
    AllowIndex: TokenIndex
    CosmeticIndex: AdblockCosmetic.CosmeticIndex
    Enabled: bool
    mutable RequestsBlocked: int
    mutable RequestsChecked: int
}

// ============================================================================
// Resource type inference
// ============================================================================

/// Infer the resource type from a URL extension and/or HTML tag context
let inferResourceType (url: string) (tag: string) : ResourceType =
    let tagLower = tag.ToLowerInvariant()
    match tagLower with
    | "script" -> Script
    | "img" | "image" -> Image
    | "link" -> Stylesheet
    | "iframe" | "frame" -> SubDocument
    | "video" | "audio" | "source" -> Media
    | "font" -> Font
    | _ ->
        // Infer from URL extension
        let path =
            match Browser.WhatwgUrl.parse url None with
            | Some r -> (Browser.WhatwgUrl.getPathname r).ToLowerInvariant()
            | None -> url.ToLowerInvariant()
        if path.EndsWith(".js") then Script
        elif path.EndsWith(".css") then Stylesheet
        elif path.EndsWith(".png") || path.EndsWith(".jpg") || path.EndsWith(".jpeg") ||
             path.EndsWith(".gif") || path.EndsWith(".webp") || path.EndsWith(".ico") ||
             path.EndsWith(".svg") || path.EndsWith(".bmp") then Image
        elif path.EndsWith(".woff") || path.EndsWith(".woff2") || path.EndsWith(".ttf") ||
             path.EndsWith(".otf") || path.EndsWith(".eot") then Font
        elif path.EndsWith(".mp4") || path.EndsWith(".webm") || path.EndsWith(".mp3") ||
             path.EndsWith(".ogg") then Media
        else Other

// ============================================================================
// Engine construction
// ============================================================================

/// Build an AdblockState from a parsed FilterSet
let private buildState (filterSet: FilterSet) : AdblockState =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let blockIndex = buildTokenIndex filterSet.NetworkFilters
    let allowIndex = buildTokenIndex filterSet.NetworkExceptions
    let cosmeticIndex = AdblockCosmetic.buildCosmeticIndex filterSet.CosmeticFilters filterSet.CosmeticExceptions
    sw.Stop()
    eprintfn "[adblock] Index built in %dms: %d block rules (%d buckets + %d fallback), %d exceptions, %d cosmetic"
        (int sw.ElapsedMilliseconds)
        filterSet.NetworkFilters.Length
        blockIndex.Buckets.Count
        blockIndex.Fallback.Length
        filterSet.NetworkExceptions.Length
        (filterSet.CosmeticFilters.Length)
    {
        FilterSet = filterSet
        BlockIndex = blockIndex
        AllowIndex = allowIndex
        CosmeticIndex = cosmeticIndex
        Enabled = true
        RequestsBlocked = 0
        RequestsChecked = 0
    }

/// Load and parse a filter list from a string
let loadFromString (filterListText: string) : AdblockState =
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let filterSet = AdblockParser.parseFilterList filterListText
    sw.Stop()
    eprintfn "[adblock] Parsed %d lines in %dms: %d network filters, %d exceptions, %d cosmetic, %d cosmetic exceptions"
        (filterListText.Split('\n').Length)
        (int sw.ElapsedMilliseconds)
        filterSet.NetworkFilters.Length
        filterSet.NetworkExceptions.Length
        filterSet.CosmeticFilters.Length
        filterSet.CosmeticExceptions.Length
    buildState filterSet

/// EasyList URL
let private easyListUrl = "https://easylist.to/easylist/easylist.txt"

/// Load EasyList from the network (uses HttpFetch caching)
let loadFromUrl (url: string) : AdblockState =
    eprintfn "[adblock] Fetching filter list: %s" url
    let sw = System.Diagnostics.Stopwatch.StartNew()
    let text = HttpFetch.fetchString url
    sw.Stop()
    eprintfn "[adblock] Fetched %d bytes in %dms" text.Length (int sw.ElapsedMilliseconds)
    loadFromString text

/// Load the default EasyList filter list
let loadDefault () : AdblockState =
    try
        loadFromUrl easyListUrl
    with ex ->
        eprintfn "[adblock] Failed to load EasyList: %s (adblock disabled)" ex.Message
        { buildState FilterSet.empty with Enabled = false }

// ============================================================================
// Query API
// ============================================================================

/// Check if a URL should be blocked
let shouldBlock (state: AdblockState) (url: string) (sourceUrl: string) (resourceType: ResourceType) : bool =
    if not state.Enabled then false
    else
        state.RequestsChecked <- state.RequestsChecked + 1
        match checkUrl state.BlockIndex state.AllowIndex url sourceUrl resourceType with
        | Block ->
            state.RequestsBlocked <- state.RequestsBlocked + 1
            eprintfn "[adblock] Blocked: %s" (if url.Length > 120 then url.Substring(0, 120) + "..." else url)
            true
        | Allow ->
            false
        | NoMatch ->
            false

/// Get the cosmetic stylesheet for a domain
let cosmeticStylesheet (state: AdblockState) (domain: string) : CssParser.StyleSheet =
    if not state.Enabled then []
    else AdblockCosmetic.getStylesheet state.CosmeticIndex domain

/// Centralized HTTP fetching with persistent disk cache (RFC 9111 freshness semantics).
/// All HTTP requests in the engine go through this module.
module Browser.HttpFetch

open System
open System.Buffers
open System.Globalization
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Rbt.Http

type AbstractHttpRequestBody =
    | AbstractTextBody of string
    | AbstractBufferChainBody of int

type AbstractHttpRequestMessage = {
    Url: string
    Method: string
    Headers: (string * string) list
    Body: AbstractHttpRequestBody option
}

type RequestBody =
    | TextRequestBody of string
    | SegmentedRequestBody of ArraySegment<byte> list

type HttpRequest = {
    Url: string
    Method: string
    Headers: (string * string) list
    Body: RequestBody option
}

let private maxAbstractHttpMessageChars = 256 * 1024 * 1024
let private maxAbstractHttpHeaderCount = 4096

let private tryParseIntInvariant (text: string) : int option =
    let mutable value = 0
    if Int32.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, &value) then Some value else None

let private readMessageLine (message: string) (index: byref<int>) : string option =
    if index < 0 || index > message.Length then None
    else
        let newline = message.IndexOf('\n', index)
        if newline < 0 then None
        else
            let line = message.Substring(index, newline - index)
            index <- newline + 1
            Some line

let private readMessageField (message: string) (index: byref<int>) : string option =
    match readMessageLine message &index with
    | Some line ->
        match tryParseIntInvariant line with
        | Some length when length >= 0 && index + length <= message.Length ->
            let value = message.Substring(index, length)
            index <- index + length
            Some value
        | _ -> None
    | None -> None

let private parsedRequest methodText url headers body : AbstractHttpRequestMessage option =
    Some {
        Url = url
        Method = if String.IsNullOrWhiteSpace methodText then "GET" else methodText
        Headers = headers |> Seq.toList
        Body = body
    }

let tryParseAbstractHttpRequestMessage (message: string) : AbstractHttpRequestMessage option =
    if isNull message || message.Length > maxAbstractHttpMessageChars then None
    else
        let mutable index = 0
        match readMessageLine message &index with
        | Some version when version = "BRHTTP1" || version = "BRHTTP2" ->
            match readMessageField message &index, readMessageField message &index, readMessageLine message &index with
            | Some methodText, Some url, Some headerCountLine ->
                match tryParseIntInvariant headerCountLine with
                | Some headerCount when headerCount >= 0 && headerCount <= maxAbstractHttpHeaderCount ->
                    let headers = ResizeArray<string * string>()
                    let mutable ok = true
                    for _ in 1 .. headerCount do
                        if ok then
                            match readMessageField message &index, readMessageField message &index with
                            | Some name, Some value when not (String.IsNullOrWhiteSpace name) ->
                                headers.Add(name, value)
                            | _ -> ok <- false
                    if ok then
                        match readMessageLine message &index with
                        | Some "-1" when index = message.Length ->
                            parsedRequest methodText url headers None
                        | Some bodyChainLine when version = "BRHTTP2" && bodyChainLine.StartsWith("chain:", StringComparison.Ordinal) && index = message.Length ->
                            match tryParseIntInvariant (bodyChainLine.Substring("chain:".Length)) with
                            | Some chainId when chainId > 0 ->
                                parsedRequest methodText url headers (Some (AbstractBufferChainBody chainId))
                            | _ -> None
                        | Some bodyLengthLine ->
                            match tryParseIntInvariant bodyLengthLine with
                            | Some bodyLength when bodyLength >= 0 && index + bodyLength = message.Length ->
                                parsedRequest methodText url headers (Some (AbstractTextBody (message.Substring(index, bodyLength))))
                            | _ -> None
                        | None -> None
                    else None
                | _ -> None
            | _ -> None
        | _ -> None

// =============================================================================
// Cache entry metadata
// =============================================================================

type CacheEntry = {
    Url: string
    EffectiveUrl: string option
    StatusCode: int
    ContentType: string option
    ETag: string option
    LastModified: string option
    MaxAge: int option
    NoStore: bool
    NoCache: bool
    Immutable: bool
    Expires: string option
    DateCached: DateTime
    ResponseDate: string option
    Size: int64
    LastAccessed: DateTime
}

// =============================================================================
// Simple JSON serialization for .meta files (no dependencies)
// =============================================================================

let private escapeJson (s: string) =
    s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r")

let private serializeEntry (e: CacheEntry) : string =
    let sb = StringBuilder()
    sb.Append("{") |> ignore
    sb.AppendFormat("\"Url\":\"{0}\"", escapeJson e.Url) |> ignore
    match e.EffectiveUrl with
    | Some effective -> sb.AppendFormat(",\"EffectiveUrl\":\"{0}\"", escapeJson effective) |> ignore
    | None -> ()
    sb.AppendFormat(",\"StatusCode\":{0}", e.StatusCode) |> ignore
    match e.ContentType with
    | Some ct -> sb.AppendFormat(",\"ContentType\":\"{0}\"", escapeJson ct) |> ignore
    | None -> ()
    match e.ETag with
    | Some et -> sb.AppendFormat(",\"ETag\":\"{0}\"", escapeJson et) |> ignore
    | None -> ()
    match e.LastModified with
    | Some lm -> sb.AppendFormat(",\"LastModified\":\"{0}\"", escapeJson lm) |> ignore
    | None -> ()
    match e.MaxAge with
    | Some ma -> sb.AppendFormat(",\"MaxAge\":{0}", ma) |> ignore
    | None -> ()
    if e.NoStore then sb.Append(",\"NoStore\":true") |> ignore
    if e.NoCache then sb.Append(",\"NoCache\":true") |> ignore
    if e.Immutable then sb.Append(",\"Immutable\":true") |> ignore
    match e.Expires with
    | Some ex -> sb.AppendFormat(",\"Expires\":\"{0}\"", escapeJson ex) |> ignore
    | None -> ()
    let formatIso (dt: DateTime) =
        let ms = DateTimeOffset(dt.ToUniversalTime()).ToUnixTimeMilliseconds()
        Rbt.Stdlib.Calendar.formatIso8601 ms
    sb.AppendFormat(",\"DateCached\":\"{0}\"", formatIso e.DateCached) |> ignore
    match e.ResponseDate with
    | Some rd -> sb.AppendFormat(",\"ResponseDate\":\"{0}\"", escapeJson rd) |> ignore
    | None -> ()
    sb.AppendFormat(",\"Size\":{0}", e.Size) |> ignore
    sb.AppendFormat(",\"LastAccessed\":\"{0}\"", formatIso e.LastAccessed) |> ignore
    sb.Append("}") |> ignore
    sb.ToString()

/// Extract a JSON string value by key from a simple flat JSON object
let private jsonString (json: string) (key: string) : string option =
    let pattern = sprintf "\"%s\":\"" key
    match json.IndexOf(pattern) with
    | -1 -> None
    | i ->
        let start = i + pattern.Length
        let mutable endIdx = start
        let mutable escaped = false
        while endIdx < json.Length && (escaped || json.[endIdx] <> '"') do
            if escaped then escaped <- false
            elif json.[endIdx] = '\\' then escaped <- true
            endIdx <- endIdx + 1
        if endIdx <= json.Length then
            Some (json.Substring(start, endIdx - start)
                      .Replace("\\n", "\n").Replace("\\r", "\r")
                      .Replace("\\\"", "\"").Replace("\\\\", "\\"))
        else None

/// Extract a JSON integer value by key
let private jsonInt (json: string) (key: string) : int option =
    let pattern = sprintf "\"%s\":" key
    match json.IndexOf(pattern) with
    | -1 -> None
    | i ->
        let start = i + pattern.Length
        let mutable endIdx = start
        while endIdx < json.Length && (Char.IsDigit(json.[endIdx]) || json.[endIdx] = '-') do
            endIdx <- endIdx + 1
        match Int32.TryParse(json.Substring(start, endIdx - start)) with
        | true, v -> Some v
        | _ -> None

/// Extract a JSON int64 value by key
let private jsonInt64 (json: string) (key: string) : int64 option =
    let pattern = sprintf "\"%s\":" key
    match json.IndexOf(pattern) with
    | -1 -> None
    | i ->
        let start = i + pattern.Length
        let mutable endIdx = start
        while endIdx < json.Length && (Char.IsDigit(json.[endIdx]) || json.[endIdx] = '-') do
            endIdx <- endIdx + 1
        match Int64.TryParse(json.Substring(start, endIdx - start)) with
        | true, v -> Some v
        | _ -> None

/// Extract a JSON bool value by key
let private jsonBool (json: string) (key: string) : bool =
    let pattern = sprintf "\"%s\":true" key
    json.Contains(pattern)

let private tryParseStdlibDate (s: string) : DateTime option =
    match Rbt.Stdlib.Calendar.tryParseHttpDate s with
    | Some ms -> Some (DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime)
    | None ->
        match Rbt.Stdlib.Calendar.tryParseIso8601 s with
        | Some ms -> Some (DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime)
        | None -> None

let private deserializeEntry (json: string) : CacheEntry option =
    match jsonString json "Url" with
    | None -> None
    | Some url ->
        let dateCached =
            match jsonString json "DateCached" with
            | Some s -> tryParseStdlibDate s |> Option.defaultValue DateTime.UtcNow
            | None -> DateTime.UtcNow
        let lastAccessed =
            match jsonString json "LastAccessed" with
            | Some s -> tryParseStdlibDate s |> Option.defaultValue dateCached
            | None -> dateCached
        Some {
            Url = url
            EffectiveUrl = jsonString json "EffectiveUrl"
            StatusCode = jsonInt json "StatusCode" |> Option.defaultValue 200
            ContentType = jsonString json "ContentType"
            ETag = jsonString json "ETag"
            LastModified = jsonString json "LastModified"
            MaxAge = jsonInt json "MaxAge"
            NoStore = jsonBool json "NoStore"
            NoCache = jsonBool json "NoCache"
            Immutable = jsonBool json "Immutable"
            Expires = jsonString json "Expires"
            DateCached = dateCached
            ResponseDate = jsonString json "ResponseDate"
            Size = jsonInt64 json "Size" |> Option.defaultValue 0L
            LastAccessed = lastAccessed
        }

// =============================================================================
// Cache directory and key hashing
// =============================================================================

let private cacheDir =
    let home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    Path.Combine(home, ".cache", "browser-browser")

let private ensureCacheDir () =
    if not (Directory.Exists(cacheDir)) then
        Directory.CreateDirectory(cacheDir) |> ignore

let private hashUrl (url: string) : string =
    Storage.Sha256.hashUtf8Hex url

let private dataPath (hash: string) = Path.Combine(cacheDir, hash + ".data")
let private metaPath (hash: string) = Path.Combine(cacheDir, hash + ".meta")

let private envText name =
    match Environment.GetEnvironmentVariable(name) with
    | null
    | "" -> None
    | value -> Some value

let private envFlag name =
    match envText name with
    | Some value when value = "1"
                    || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("on", StringComparison.OrdinalIgnoreCase) -> true
    | _ -> false

let private cacheMode () =
    envText "BROWSER_HTTP_CACHE_MODE"
    |> Option.map (fun value -> value.Trim().ToLowerInvariant())
    |> Option.defaultValue ""

let private forceCacheReads () =
    match cacheMode () with
    | "force"
    | "offline"
    | "replay" -> true
    | _ -> false

let private cacheOfflineOnly () =
    match cacheMode () with
    | "offline"
    | "replay" -> true
    | _ -> false

let private traceCacheEnabled () =
    envFlag "BROWSER_HTTP_CACHE_TRACE"

// =============================================================================
// Cache read/write
// =============================================================================

let private readMetaWithCancellation (hash: string) (cancellationToken: CancellationToken) : CacheEntry option =
    cancellationToken.ThrowIfCancellationRequested()
    let path = metaPath hash
    if File.Exists(path) then
        try
            let json =
                if cancellationToken.CanBeCanceled then File.ReadAllTextAsync(path, cancellationToken).GetAwaiter().GetResult()
                else File.ReadAllText(path)
            cancellationToken.ThrowIfCancellationRequested()
            deserializeEntry json
        with
        | :? OperationCanceledException -> reraise()
        | _ -> None
    else None

let private readMeta (hash: string) : CacheEntry option =
    readMetaWithCancellation hash CancellationToken.None

let private writeMeta (hash: string) (entry: CacheEntry) =
    ensureCacheDir()
    File.WriteAllText(metaPath hash, serializeEntry entry)

let private touchAccess (hash: string) (entry: CacheEntry) =
    let updated = { entry with LastAccessed = DateTime.UtcNow }
    writeMeta hash updated

// =============================================================================
// Cache-Control parsing
// =============================================================================

type private CacheDirectives = {
    MaxAge: int option
    NoStore: bool
    NoCache: bool
    MustRevalidate: bool
    Immutable: bool
}

let private parseCacheControl (header: string) : CacheDirectives =
    if String.IsNullOrWhiteSpace(header) then
        { MaxAge = None; NoStore = false; NoCache = false; MustRevalidate = false; Immutable = false }
    else
        let parts = header.Split(',') |> Array.map (fun s -> s.Trim().ToLowerInvariant())
        let maxAge =
            parts |> Array.tryPick (fun p ->
                if p.StartsWith("max-age=") then
                    match Int32.TryParse(p.Substring(8).Trim()) with
                    | true, v -> Some v
                    | _ -> None
                else None)
        { MaxAge = maxAge
          NoStore = parts |> Array.exists (fun p -> p = "no-store")
          NoCache = parts |> Array.exists (fun p -> p = "no-cache")
          MustRevalidate = parts |> Array.exists (fun p -> p = "must-revalidate")
          Immutable = parts |> Array.exists (fun p -> p = "immutable") }

// =============================================================================
// Freshness check (RFC 9111)
// =============================================================================

let private isFresh (entry: CacheEntry) : bool =
    // no-store: never use cache
    if entry.NoStore then false
    // immutable + within max-age: always fresh
    elif entry.Immutable then
        match entry.MaxAge with
        | Some ma ->
            let age = (DateTime.UtcNow - entry.DateCached).TotalSeconds
            age <= float ma
        | None -> true  // immutable with no max-age: treat as fresh
    else
        // no-cache: must always revalidate
        if entry.NoCache then false
        else
            // Calculate freshness lifetime
            let freshnessLifetime =
                match entry.MaxAge with
                | Some ma -> Some (float ma)
                | None ->
                    // Try Expires header
                    match entry.Expires, entry.ResponseDate with
                    | Some expires, Some responseDate ->
                        match tryParseStdlibDate expires, tryParseStdlibDate responseDate with
                        | Some exp, Some resp -> Some (exp - resp).TotalSeconds
                        | Some exp, None -> Some (exp - entry.DateCached).TotalSeconds
                        | _ -> None
                    | Some expires, None ->
                        match tryParseStdlibDate expires with
                        | Some exp -> Some (exp - entry.DateCached).TotalSeconds
                        | None -> None
                    | _ ->
                        // Heuristic: 10% of (now - Last-Modified), capped at 24h
                        match entry.LastModified with
                        | Some lm ->
                            match tryParseStdlibDate lm with
                            | Some lastMod ->
                                let age = (DateTime.UtcNow - lastMod).TotalSeconds
                                Some (min (age * 0.1) 86400.0)
                            | None -> None
                        | None -> None

            match freshnessLifetime with
            | Some lifetime ->
                let age = (DateTime.UtcNow - entry.DateCached).TotalSeconds
                age <= lifetime
            | None -> false  // No freshness info: treat as stale

// =============================================================================
// LRU eviction
// =============================================================================

let private envInt64 name =
    match envText name with
    | Some value ->
        match Int64.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture) with
        | true, parsed when parsed > 0L -> Some parsed
        | _ -> None
    | None -> None

let private maxCacheBytes () =
    match envInt64 "BROWSER_HTTP_CACHE_MAX_MB" with
    | Some mb -> mb * 1024L * 1024L
    | None when forceCacheReads() -> 2048L * 1024L * 1024L
    | None -> 100L * 1024L * 1024L

let private targetCacheBytes () =
    match envInt64 "BROWSER_HTTP_CACHE_TARGET_MB" with
    | Some mb -> mb * 1024L * 1024L
    | None when forceCacheReads() -> 1800L * 1024L * 1024L
    | None -> 80L * 1024L * 1024L

let private evictIfNeeded () =
    try
        if not (Directory.Exists(cacheDir)) then ()
        else
            let dataFiles = Directory.GetFiles(cacheDir, "*.data")
            let mutable totalSize = 0L
            let entries = ResizeArray<string * int64 * DateTime>()
            for df in dataFiles do
                let fi = FileInfo(df)
                totalSize <- totalSize + fi.Length
                let hash = Path.GetFileNameWithoutExtension(df)
                let accessed =
                    match readMeta hash with
                    | Some e -> e.LastAccessed
                    | None -> fi.LastWriteTimeUtc
                entries.Add((hash, fi.Length, accessed))

            let maxBytes = maxCacheBytes()
            let targetBytes = targetCacheBytes()
            if totalSize > maxBytes then
                // Sort by LastAccessed ascending (oldest first)
                entries.Sort(fun (_, _, a) (_, _, b) -> compare a b)
                let mutable current = totalSize
                let mutable i = 0
                while current > targetBytes && i < entries.Count do
                    let (hash, size, _) = entries.[i]
                    try File.Delete(dataPath hash) with _ -> ()
                    try File.Delete(metaPath hash) with _ -> ()
                    current <- current - size
                    i <- i + 1
    with _ -> ()

// =============================================================================
// Shared HttpClient
// =============================================================================

/// Proxy configuration: (type, host, port)
let mutable proxyConfig : (string * string * int) option = None

let desktopUserAgent =
    "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36"

// =============================================================================
// Cookie jar integration
// =============================================================================

/// The cookie jar: outgoing requests get Cookie: headers and Set-Cookie responses are stored.
/// The headed browser installs its persistent jar (BrowserApp); without one (--browse, the
/// test modes) the session starts from an empty jar kept in memory.
let private cookieJarGate = obj()
let mutable private cookieJar : Storage.WebStorage.CookieJar option = Some Storage.WebStorage.emptyCookieJar
let setCookieJar jar = lock cookieJarGate (fun () -> cookieJar <- Some jar)

/// The default path of a cookie (RFC 6265 §5.1.4): the request path up to its last "/".
let private defaultCookiePathFromPath (path: string) =
    if not (path.StartsWith "/") then "/"
    else
        match path.LastIndexOf '/' with
        | 0 -> "/"
        | i -> path.Substring(0, i)

/// A cookie the response or script for `(scheme, host)` may set (RFC 6265 §5.3): its Domain
/// attribute domain-matches the host, and a Secure cookie comes from a secure origin.
let private cookieAcceptableFor (scheme: string) (host: string) (cookie: Storage.WebStorage.Cookie) =
    let hostLower = host.ToLowerInvariant()
    let domain = cookie.Domain.ToLowerInvariant()
    (hostLower = domain || hostLower.EndsWith("." + domain))
    && (not cookie.Secure || scheme.Equals("https", StringComparison.OrdinalIgnoreCase))

let private tryHttpUrl (url: string) : WhatwgUrl.UrlRecord option =
    if String.IsNullOrWhiteSpace url then None
    else
        match WhatwgUrl.parse url None with
        | Some u when u.Scheme = "http" || u.Scheme = "https" -> Some u
        | _ -> None

let mutable private cookieReplayAnchor : (string * DateTime * System.Diagnostics.Stopwatch) option = None
let private cookieNowUtc () : DateTime =
    match Environment.GetEnvironmentVariable("BROWSER_REPLAY_DATE_MS") with
    | null | "" -> DateTime.UtcNow
    | raw ->
        match cookieReplayAnchor with
        | Some (cachedRaw, baseDt, sw) when cachedRaw = raw -> baseDt + sw.Elapsed
        | _ ->
            match Int64.TryParse raw with
            | true, ms when ms > 0L ->
                let baseDt = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
                let sw = System.Diagnostics.Stopwatch.StartNew()
                cookieReplayAnchor <- Some (raw, baseDt, sw)
                baseDt
            | _ -> DateTime.UtcNow

let private cookieNowUtcMs () : int64 =
    DateTimeOffset(cookieNowUtc ()).ToUnixTimeMilliseconds()

/// Store a cookie; one whose expiry has passed removes it (and any other expired one).
let private storeCookie (nowMs: int64) (jar: Storage.WebStorage.CookieJar) (cookie: Storage.WebStorage.Cookie) =
    Storage.WebStorage.expireStale (Storage.WebStorage.setCookie jar cookie) nowMs

let private isHttpUri (uri: Uri) = uri.Scheme = "http" || uri.Scheme = "https"

/// document.cookie's getter (HTML §3.1.5, RFC 6265 §5.4 for a "non-HTTP" API): the unexpired,
/// not HttpOnly cookies of the document's URL. A document whose URL is not HTTP(S) has none.
let documentCookies (url: string) : string =
    match tryHttpUrl url with
    | Some parsed ->
        lock cookieJarGate (fun () ->
            match cookieJar with
            | Some jar ->
                let live = Storage.WebStorage.expireStale jar (cookieNowUtcMs ())
                Storage.WebStorage.getCookies live url (parsed.Scheme = "https") false
                |> Storage.WebStorage.formatCookieHeader
            | None -> "")
    | None -> ""

/// document.cookie's setter: the string is a Set-Cookie value for the document's URL; a script
/// cannot set (or replace) an HttpOnly cookie.
let setDocumentCookie (url: string) (text: string) =
    match tryHttpUrl url with
    | Some parsed ->
        let host = WhatwgUrl.getHostname parsed
        let defaultPath = defaultCookiePathFromPath (WhatwgUrl.getPathname parsed)
        lock cookieJarGate (fun () ->
            let nowMs = cookieNowUtcMs ()
            match Storage.WebStorage.parseSetCookieAt nowMs text host defaultPath with
            | Some cookie when not cookie.HttpOnly && cookieAcceptableFor parsed.Scheme host cookie ->
                match cookieJar with
                | Some jar ->
                    let existingHttpOnly =
                        Storage.WebStorage.getCookies jar url true true
                        |> List.exists (fun c -> c.HttpOnly && c.Name = cookie.Name && c.Path = cookie.Path)
                    if not existingHttpOnly then cookieJar <- Some (storeCookie nowMs jar cookie)
                | None -> ()
            | _ -> ())
    | None -> ()

let private hasCtxHeader (headers: ResizeArray<string * string>) (name: string) =
    let mutable found = false
    for i in 0 .. headers.Count - 1 do
        if not found && (fst headers.[i]).Equals(name, StringComparison.OrdinalIgnoreCase) then
            found <- true
    found

/// Add Cookie header to a request from the jar
let private addCookieHeader (ctx: RequestContext) =
    let url = ctx.Uri.AbsoluteUri
    match Environment.GetEnvironmentVariable("BROWSER_NAVIGATION_REFERER") with
    | null | "" -> ()
    | referer ->
        if not (hasCtxHeader ctx.Headers "Referer") then
            ctx.Headers.Add("Referer", referer)
    lock cookieJarGate (fun () ->
        match cookieJar with
        | None -> ()
        | Some jar ->
            let secure = ctx.Uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            let cookies = Storage.WebStorage.getCookies (Storage.WebStorage.expireStale jar (cookieNowUtcMs ())) url secure true
            if not cookies.IsEmpty then
                let header = Storage.WebStorage.formatCookieHeader cookies
                ctx.Headers.Add("Cookie", header))

/// Process Set-Cookie headers from a response (runs immediately on parsed headers,
/// even if the body is later refused by a byte bound).
let private processSetCookieHeaders (uri: Uri) (_status: int) (headers: HeaderBlock) =
    let mutable hasSetCookie = false
    headers.IterValues(HeaderNames.SetCookie(), fun _ -> hasSetCookie <- true)
    if hasSetCookie then
        let domain = uri.Host
        let path = defaultCookiePathFromPath uri.AbsolutePath
        lock cookieJarGate (fun () ->
            match cookieJar with
            | None -> ()
            | Some jar ->
                let nowMs = cookieNowUtcMs ()
                let mutable updatedJar = jar
                let mutable found = false
                headers.IterValues(HeaderNames.SetCookie(), fun value ->
                    let text = value.ToAsciiString()
                    match Storage.WebStorage.parseSetCookieAt nowMs text domain path with
                    | Some cookie when cookieAcceptableFor uri.Scheme domain cookie ->
                        updatedJar <- storeCookie nowMs updatedJar cookie
                        found <- true
                    | _ -> ())
                if found then cookieJar <- Some updatedJar)

let private beforeHop (ctx: RequestContext) : Result<unit, string> =
    addCookieHeader ctx
    Ok ()

let private createHttpClient () =
    let proxy = Platform.BrowserHttp.proxyConfigFromTuple proxyConfig
    let defaults = [
        "User-Agent", desktopUserAgent
        "Accept-Language", "en-US,en;q=0.9"
    ]
    Platform.BrowserHttp.createClientWithHooks proxy true defaults (Some (TimeSpan.FromSeconds(15.0))) beforeHop processSetCookieHeaders

let private clientGate = obj()
let mutable private currentClient : FetchClient option = None

let private getHttpClient () =
    lock clientGate (fun () ->
        match currentClient with
        | Some c -> c
        | None ->
            let c = createHttpClient()
            currentClient <- Some c
            c)

/// Called when proxy settings change — recreates HttpClient
let resetHttpClient () =
    lock clientGate (fun () ->
        match currentClient with
        | Some c -> (c :> IDisposable).Dispose()
        | None -> ()
        currentClient <- None)

// =============================================================================
// Content-type tracking for recently fetched URLs
// =============================================================================

let private contentTypeCache =
    System.Collections.Concurrent.ConcurrentDictionary<string, string option>()
let private effectiveUrlCache =
    System.Collections.Concurrent.ConcurrentDictionary<string, string>()

/// Get content-type of a previously fetched URL.
let contentType (url: string) : string option =
    match contentTypeCache.TryGetValue(url) with
    | true, ct -> ct
    | _ ->
        let hash = hashUrl url
        match readMeta hash with
        | Some entry -> entry.ContentType
        | None -> None

// =============================================================================
// Local path helpers
// =============================================================================

/// Convert a file:// URL to local path, or strip query string from bare paths
let private toLocalPath (url: string) : string =
    if url.StartsWith("file://") then
        try Uri(url).LocalPath
        with _ -> url
    else
        match url.IndexOf('?') with
        | -1 -> url
        | i -> url.Substring(0, i)

let private isHttpUrl (url: string) =
    url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
    || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)

let private isDataUrl (url: string) =
    url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)

let private tryDecodeDataUrl (url: string) : (byte[] * string option) option =
    if isNull url || not (isDataUrl url) then None
    else
        let comma = url.IndexOf(',')
        if comma < 0 then invalidArg "url" "Invalid data URL"
        let metadata = url.Substring("data:".Length, comma - "data:".Length)
        let payload = url.Substring(comma + 1)
        let parts = metadata.Split([| ';' |], StringSplitOptions.None)
        let isBase64 =
            parts
            |> Array.exists (fun part -> part.Equals("base64", StringComparison.OrdinalIgnoreCase))
        let firstPart = if parts.Length > 0 then parts.[0] else ""
        let parameters =
            parts
            |> Array.skip (if parts.Length > 0 then 1 else 0)
            |> Array.filter (fun part ->
                not (String.IsNullOrWhiteSpace part)
                && not (part.Equals("base64", StringComparison.OrdinalIgnoreCase)))
        let contentTypeParts =
            if String.IsNullOrWhiteSpace firstPart then
                if parameters.Length = 0 then Array.append [| "text/plain" |] [| "charset=US-ASCII" |]
                else Array.append [| "text/plain" |] parameters
            else
                Array.append [| firstPart |] parameters
        let decodedPayload = Uri.UnescapeDataString(payload)
        let bytes =
            if isBase64 then Convert.FromBase64String(decodedPayload)
            else Encoding.UTF8.GetBytes(decodedPayload)
        Some (bytes, Some (String.Join(";", contentTypeParts)))

let private dataUrlToSegments (url: string) =
    match tryDecodeDataUrl url with
    | Some (bytes, contentType) -> Some ([ ArraySegment<byte>(bytes) ], contentType)
    | None -> None

let private materializeDataUrl (url: string) =
    match tryDecodeDataUrl url with
    | Some (bytes, contentType) ->
        ensureCacheDir()
        let path = dataPath (hashUrl url)
        if not (File.Exists path) then
            File.WriteAllBytes(path, bytes)
        contentTypeCache.[url] <- contentType
        Some path
    | None -> None

/// A response body over the byte bound its caller set (`fetchByteSegmentsBounded`).
/// The fetch stops at the bound: a declared Content-Length or a cached / recorded body
/// over it fails before any of the body is read, a body of undeclared length (chunked,
/// decompressed) as soon as the bytes read pass it.
type ResponseTooLargeException(url: string, maxBytes: int64) =
    inherit IOException(sprintf "Response body of %s exceeds %d bytes" url maxBytes)
    member _.Url = url
    member _.MaxBytes = maxBytes

/// The bound of every ordinary fetch: none. Each check below is skipped for it.
let private unbounded = Int64.MaxValue

let private ensureWithinBound (url: string) (maxBytes: int64) (length: int64) =
    if length > maxBytes then raise (ResponseTooLargeException(url, maxBytes))

let private ensureFileWithinBound (url: string) (maxBytes: int64) (path: string) =
    if maxBytes < unbounded then ensureWithinBound url maxBytes (FileInfo(path).Length)

let private raiseFetchError (url: string) (err: FetchError) =
    match err with
    | ResponseTooLarge(u, m) -> raise (ResponseTooLargeException((if String.IsNullOrEmpty u then url else u), m))
    | Cancelled -> raise (OperationCanceledException())
    | other -> raise (FetchException other)

let private sendRbtAsync (req: FetchRequest) (ct: CancellationToken) : Task<FetchResponse> =
    task {
        match! getHttpClient().SendAsync(req, ct) with
        | Ok resp -> return resp
        | Error err -> return raiseFetchError req.Url.AbsoluteUri err
    }

let private ensureSuccessStatus (resp: FetchResponse) =
    if not resp.IsSuccess then
        raise (HttpStatusException(resp.Status, resp.Reason.ToAsciiString(), resp.EffectiveUrl.AbsoluteUri))

let private readResponseBytesBoundedAsync (url: string) (maxBytes: int64) (resp: FetchResponse) (ct: CancellationToken) : Task<byte[]> =
    task {
        match! Body.readBytesAsync url maxBytes resp.Body ct with
        | Ok bytes -> return bytes
        | Error err -> return raiseFetchError url err
    }

let private readResponseSegmentsBounded (url: string) (maxBytes: int64) (resp: FetchResponse) (ct: CancellationToken) : ArraySegment<byte> list =
    match (Body.readSegmentsAsync url maxBytes resp.Body ct).GetAwaiter().GetResult() with
    | Ok segs -> segs
    | Error err -> raiseFetchError url err

/// Ref-counted lease over `ArrayPool<byte>.Shared` slabs. Returning the last ref
/// returns every pooled slab to the pool. Unpooled segments wrapped via `FromSegments`
/// carry an empty rented list so `Dispose()` is a safe no-op.
[<Sealed>]
type SegmentLease internal (segments: ArraySegment<byte> list, rented: byte[] list) =
    let mutable refCount = 1
    let mutable totalBytes = -1L

    member _.Segments : ArraySegment<byte> list = segments
    member _.TotalBytes : int64 =
        if totalBytes < 0L then
            let mutable sum = 0L
            for s in segments do sum <- sum + int64 s.Count
            totalBytes <- sum
        totalBytes

    member _.AddRef() : bool =
        let rec spin () =
            let cur = Volatile.Read(&refCount)
            if cur <= 0 then false
            elif Interlocked.CompareExchange(&refCount, cur + 1, cur) = cur then true
            else spin ()
        spin ()

    member _.Release() : unit =
        if Interlocked.Decrement(&refCount) = 0 && not (List.isEmpty rented) then
            let pool = ArrayPool<byte>.Shared
            for arr in rented do
                if not (isNull arr) && arr.Length > 0 then pool.Return(arr)

    interface IDisposable with
        member this.Dispose() = this.Release()

    static member Empty : SegmentLease = SegmentLease([], [])
    static member FromSegments(segments: ArraySegment<byte> list) : SegmentLease = SegmentLease(segments, [])

let private readStreamSegmentsPooled (url: string) (maxBytes: int64) (stream: Stream) (cancellationToken: CancellationToken) : SegmentLease =
    let pool = ArrayPool<byte>.Shared
    let segments = ResizeArray<ArraySegment<byte>>()
    let rented = ResizeArray<byte[]>()
    let bufferSize = 64 * 1024
    let mutable total = 0L
    let mutable doneReading = false
    try
        while not doneReading do
            cancellationToken.ThrowIfCancellationRequested()
            let requestSize =
                if stream.CanSeek then
                    let remaining = stream.Length - stream.Position
                    if remaining <= 0L then 0
                    elif remaining < int64 bufferSize then int remaining
                    else bufferSize
                else bufferSize
            if requestSize = 0 then
                doneReading <- true
            else
                let buffer = pool.Rent(requestSize)
                let toRead = min requestSize buffer.Length
                let read =
                    try
                        if cancellationToken.CanBeCanceled then
                            // A ValueTask must not be waited on before it completes: through a Task.
                            stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).AsTask().GetAwaiter().GetResult()
                        else stream.Read(buffer, 0, toRead)
                    with _ ->
                        pool.Return(buffer)
                        reraise()
                if read <= 0 then
                    pool.Return(buffer)
                    doneReading <- true
                else
                    total <- total + int64 read
                    try ensureWithinBound url maxBytes total
                    with _ ->
                        pool.Return(buffer)
                        reraise()
                    rented.Add(buffer)
                    segments.Add(ArraySegment<byte>(buffer, 0, read))
        cancellationToken.ThrowIfCancellationRequested()
        new SegmentLease(Seq.toList segments, Seq.toList rented)
    with _ ->
        for arr in rented do
            if not (isNull arr) && arr.Length > 0 then pool.Return(arr)
        reraise()

let private readFileSegmentsPooled (url: string) (maxBytes: int64) path (cancellationToken: CancellationToken) : SegmentLease =
    cancellationToken.ThrowIfCancellationRequested()
    use stream =
        if cancellationToken.CanBeCanceled then
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous)
        else File.OpenRead(path)
    if maxBytes < unbounded then ensureWithinBound url maxBytes stream.Length
    readStreamSegmentsPooled url maxBytes stream cancellationToken

let private readStreamSegmentsBounded (url: string) (maxBytes: int64) (stream: Stream) (cancellationToken: CancellationToken) : ArraySegment<byte> list =
    let segments = ResizeArray<ArraySegment<byte>>()
    let bufferSize = 64 * 1024
    let mutable total = 0L
    let mutable doneReading = false
    while not doneReading do
        cancellationToken.ThrowIfCancellationRequested()
        let requestSize =
            if stream.CanSeek then
                let remaining = stream.Length - stream.Position
                if remaining <= 0L then 0
                elif remaining < int64 bufferSize then int remaining
                else bufferSize
            else bufferSize
        if requestSize = 0 then
            doneReading <- true
        else
            let buffer = GC.AllocateUninitializedArray<byte>(requestSize)
            let read =
                if cancellationToken.CanBeCanceled then
                    // A ValueTask must not be waited on before it completes: through a Task.
                    stream.ReadAsync(buffer.AsMemory(), cancellationToken).AsTask().GetAwaiter().GetResult()
                else stream.Read(buffer, 0, buffer.Length)
            if read <= 0 then
                doneReading <- true
            else
                total <- total + int64 read
                ensureWithinBound url maxBytes total
                segments.Add(ArraySegment<byte>(buffer, 0, read))
    cancellationToken.ThrowIfCancellationRequested()
    segments |> Seq.toList

let private readStreamSegments (stream: Stream) (cancellationToken: CancellationToken) : ArraySegment<byte> list =
    readStreamSegmentsBounded "" unbounded stream cancellationToken

let private readFileSegmentsBounded (url: string) (maxBytes: int64) path (cancellationToken: CancellationToken) : ArraySegment<byte> list =
    cancellationToken.ThrowIfCancellationRequested()
    use stream =
        if cancellationToken.CanBeCanceled then
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous)
        else File.OpenRead(path)
    if maxBytes < unbounded then ensureWithinBound url maxBytes stream.Length
    readStreamSegmentsBounded url maxBytes stream cancellationToken

let private traceCache event url =
    if traceCacheEnabled() then
        eprintfn "[cache] %s %s" event url

let private tryReadCachedBytesBoundedAsync (maxBytes: int64) (hash: string) (url: string) (allowStale: bool) (cancellationToken: CancellationToken) =
    backgroundTask {
        match readMetaWithCancellation hash cancellationToken with
        | Some entry when File.Exists(dataPath hash) && (allowStale || isFresh entry) ->
            ensureFileWithinBound url maxBytes (dataPath hash)
            touchAccess hash entry
            contentTypeCache.[url] <- entry.ContentType
            traceCache (if allowStale && not (isFresh entry) then "stale-hit" else "hit") url
            let! bytes = File.ReadAllBytesAsync(dataPath hash, cancellationToken)
            return Some (entry.StatusCode, bytes, entry.ContentType)
        | _ -> return None
    }

let private tryReadCachedBytesAsync (hash: string) (url: string) (allowStale: bool) (cancellationToken: CancellationToken) =
    tryReadCachedBytesBoundedAsync unbounded hash url allowStale cancellationToken

let private tryReadCachedSegmentsBounded (maxBytes: int64) (hash: string) (url: string) (allowStale: bool) (cancellationToken: CancellationToken) : (int * ArraySegment<byte> list * string option) option =
    match readMetaWithCancellation hash cancellationToken with
    | Some entry when File.Exists(dataPath hash) && (allowStale || isFresh entry) ->
        cancellationToken.ThrowIfCancellationRequested()
        ensureFileWithinBound url maxBytes (dataPath hash)
        touchAccess hash entry
        contentTypeCache.[url] <- entry.ContentType
        traceCache (if allowStale && not (isFresh entry) then "stale-hit" else "hit") url
        Some (entry.StatusCode, readFileSegmentsBounded url maxBytes (dataPath hash) cancellationToken, entry.ContentType)
    | _ -> None

let private cacheMissOffline url =
    traceCache "miss" url
    invalidOp (sprintf "HTTP cache miss in BROWSER_HTTP_CACHE_MODE=%s for %s" (cacheMode()) url)

let private cacheControlForResponse (response: FetchResponse) =
    match response.Headers.TryGetString(HeaderNames.CacheControl()) with
    | Some cc -> parseCacheControl cc
    | None -> { MaxAge = None; NoStore = false; NoCache = false; MustRevalidate = false; Immutable = false }

let private responseContentType (response: FetchResponse) =
    response.ContentType

let private responseEffectiveUrl (url: string) (response: FetchResponse) =
    if isNull response.EffectiveUrl then url else response.EffectiveUrl.AbsoluteUri

let private rememberEffectiveUrl url (response: FetchResponse) =
    let effective = responseEffectiveUrl url response
    effectiveUrlCache.[url] <- effective
    effective

let private cacheEntryFromResponse (url: string) (statusCode: int) (contentType: string option) (bytesLength: int) (response: FetchResponse) (cc: CacheDirectives) =
    let effectiveUrl = rememberEffectiveUrl url response
    let etag = response.Headers.TryGetString(HeaderNames.ETag())
    let lastModified = response.Headers.TryGetString(HeaderNames.LastModified())
    let expires = response.Headers.TryGetString(HeaderNames.Expires())
    let responseDate = response.Headers.TryGetString(HeaderNames.Date())
    { Url = url
      EffectiveUrl = Some effectiveUrl
      StatusCode = statusCode
      ContentType = contentType
      ETag = etag
      LastModified = lastModified
      MaxAge = cc.MaxAge
      NoStore = cc.NoStore
      NoCache = cc.NoCache
      Immutable = cc.Immutable
      Expires = expires
      DateCached = DateTime.UtcNow
      ResponseDate = responseDate
      Size = int64 bytesLength
      LastAccessed = DateTime.UtcNow }

let private writeCachedBytes (hash: string) (bytes: byte[]) (entry: CacheEntry) (cc: CacheDirectives) =
    if not cc.NoStore || forceCacheReads() then
        File.WriteAllBytes(dataPath hash, bytes)
        writeMeta hash entry
        evictIfNeeded()

let private canUseForcedRequestCache (url: string) =
    forceCacheReads() && isHttpUrl url

let private requestCacheHash (url: string) (httpMethod: string) (headers: (string * string) list) (body: RequestBody option) =
    if headers.IsEmpty && body.IsNone && httpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) then
        hashUrl url
    else
        let sha = Storage.Sha256.create ()
        let addBytes (bytes: byte[]) =
            if bytes.Length > 0 then
                Storage.Sha256.update sha bytes
        let addText (text: string) =
            addBytes (Encoding.UTF8.GetBytes text)
        let addSegment (segment: ArraySegment<byte>) =
            if not (isNull segment.Array) && segment.Count > 0 then
                Storage.Sha256.updateSlice sha segment.Array segment.Offset segment.Count
        let headerText =
            headers
            |> List.map (fun (k, v) -> k.Trim().ToLowerInvariant(), v.Trim())
            |> List.sort
            |> List.map (fun (k, v) -> k + ":" + v)
            |> String.concat "\n"
        addText "BRHTTP-CACHE-REQUEST\n"
        addText (httpMethod.ToUpperInvariant())
        addText "\n"
        addText url
        addText "\n"
        addText headerText
        addText "\n"
        match body with
        | None ->
            addText "body:none\n"
        | Some (TextRequestBody text) ->
            addText "body:text\n"
            addText text
        | Some (SegmentedRequestBody segments) ->
            addText "body:segments\n"
            for segment in segments do
                addSegment segment
        Storage.Sha256.toHexLower (Storage.Sha256.finalize sha)

let private isGoogleVideoPlaybackUrl (url: string) =
    url.IndexOf("googlevideo.com/videoplayback", StringComparison.OrdinalIgnoreCase) >= 0

let private isYoutubeStatsUrl (url: string) =
    url.IndexOf("youtube.com/api/stats/", StringComparison.OrdinalIgnoreCase) >= 0

let private distinctHashes (hashes: string list) =
    let seen = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
    hashes |> List.filter (fun hash -> seen.Add(hash))

let private requestCacheHashes (url: string) (httpMethod: string) (headers: (string * string) list) (body: RequestBody option) =
    let exact = requestCacheHash url httpMethod headers body
    let aliases =
        if httpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && isGoogleVideoPlaybackUrl url then
            // YouTube's SABR request body carries volatile client-side state. For replay
            // timing we keep the exact body key, plus a bodyless media alias captured
            // during BROWSER_HTTP_CACHE_MODE=force.
            [ requestCacheHash url httpMethod headers None ]
        else
            []
    distinctHashes (exact :: aliases)

let private readRequestCacheHashes (url: string) (httpMethod: string) (headers: (string * string) list) (body: RequestBody option) =
    let writeHashes = requestCacheHashes url httpMethod headers body
    if httpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) && body.IsNone then
        distinctHashes (writeHashes @ [ hashUrl url ])
    else
        writeHashes

let private tryReadCachedBytesFromHashes (hashes: string list) (url: string) (allowStale: bool) =
    hashes |> List.tryPick (fun hash ->
        (tryReadCachedBytesAsync hash url allowStale CancellationToken.None).GetAwaiter().GetResult())

let private tryReadCachedSegmentsPooledBounded (maxBytes: int64) (hash: string) (url: string) (allowStale: bool) (cancellationToken: CancellationToken) : (int * SegmentLease * string option) option =
    match readMetaWithCancellation hash cancellationToken with
    | Some entry when File.Exists(dataPath hash) && (allowStale || isFresh entry) ->
        cancellationToken.ThrowIfCancellationRequested()
        ensureFileWithinBound url maxBytes (dataPath hash)
        touchAccess hash entry
        contentTypeCache.[url] <- entry.ContentType
        traceCache (if allowStale && not (isFresh entry) then "stale-hit" else "hit") url
        Some (entry.StatusCode, readFileSegmentsPooled url maxBytes (dataPath hash) cancellationToken, entry.ContentType)
    | _ -> None

let private tryReadCachedSegmentsFromHashesPooled (maxBytes: int64) (hashes: string list) (url: string) (allowStale: bool) (cancellationToken: CancellationToken) =
    hashes |> List.tryPick (fun hash -> tryReadCachedSegmentsPooledBounded maxBytes hash url allowStale cancellationToken)

let private tryReadCachedSegmentsFromHashes (maxBytes: int64) (hashes: string list) (url: string) (allowStale: bool) (cancellationToken: CancellationToken) =
    hashes |> List.tryPick (fun hash -> tryReadCachedSegmentsBounded maxBytes hash url allowStale cancellationToken)

// =============================================================================
// Deterministic HTTP trace record/replay
// =============================================================================

type private HttpTraceRequest = {
    Key: string
    Occurrence: int
    Url: string
    Method: string
}

type private HttpTraceEntry = {
    StatusCode: int
    DataPath: string
    ContentType: string option
    EffectiveUrl: string option
}

let private httpTraceMode () =
    envText "BROWSER_HTTP_TRACE_MODE"
    |> Option.map (fun value -> value.Trim().ToLowerInvariant())
    |> Option.defaultValue ""

let private httpTraceRecordEnabled () = httpTraceMode() = "record"
let private httpTraceReplayEnabled () = httpTraceMode() = "replay"
let private httpTraceActive () = httpTraceRecordEnabled() || httpTraceReplayEnabled()

let private httpTraceDir () =
    envText "BROWSER_HTTP_TRACE_DIR"
    |> Option.defaultValue (Path.Combine(cacheDir, "trace-replay"))

let private ensureHttpTraceDir () =
    let dir = httpTraceDir()
    if not (Directory.Exists dir) then
        Directory.CreateDirectory(dir) |> ignore

let private httpTraceLogEnabled () =
    envFlag "BROWSER_HTTP_TRACE_LOG" || traceCacheEnabled()

let private httpTraceCounters = System.Collections.Generic.Dictionary<string, int>()
let private httpTraceCounterLock = obj()

let private nextHttpTraceOccurrence key =
    lock httpTraceCounterLock (fun () ->
        let next =
            match httpTraceCounters.TryGetValue(key) with
            | true, value -> value + 1
            | false, _ -> 1
        httpTraceCounters.[key] <- next
        next)

let private b64 (text: string) =
    if String.IsNullOrEmpty text then ""
    else Convert.ToBase64String(Encoding.UTF8.GetBytes(text))

let private unb64 (text: string) =
    if String.IsNullOrEmpty text then ""
    else Encoding.UTF8.GetString(Convert.FromBase64String(text))

let private httpTraceRequestKey (url: string) (httpMethod: string) =
    let methodText =
        if String.IsNullOrWhiteSpace httpMethod then "GET"
        else httpMethod.Trim().ToUpperInvariant()
    if isGoogleVideoPlaybackUrl url then
        "youtube-media\n" + methodText
    elif isYoutubeStatsUrl url then
        "youtube-stats\n" + methodText
    else
        "http\n" + methodText + "\n" + url

let private beginHttpTraceRequest (url: string) (httpMethod: string) =
    if httpTraceActive() && isHttpUrl url then
        let key = httpTraceRequestKey url httpMethod
        Some {
            Key = key
            Occurrence = nextHttpTraceOccurrence key
            Url = url
            Method = if String.IsNullOrWhiteSpace httpMethod then "GET" else httpMethod.Trim().ToUpperInvariant()
        }
    else
        None

let private httpTraceStem (request: HttpTraceRequest) =
    let hash = hashUrl ("BRHTTP-TRACE\n" + request.Key)
    Path.Combine(httpTraceDir(), sprintf "%s-%06d" hash request.Occurrence)

let private httpTraceDataPath request = httpTraceStem request + ".data"
let private httpTraceMetaPath request = httpTraceStem request + ".meta"

let private httpTraceLog event (request: HttpTraceRequest) =
    if httpTraceLogEnabled() then
        eprintfn "[http-trace] %s #%d method=%s url=%s" event request.Occurrence request.Method request.Url

let private segmentsToBytes (segments: ArraySegment<byte> list) =
    let total = segments |> List.sumBy (fun segment -> segment.Count)
    let bytes = Array.zeroCreate<byte> total
    let mutable offset = 0
    for segment in segments do
        if not (isNull segment.Array) && segment.Count > 0 then
            Array.Copy(segment.Array, segment.Offset, bytes, offset, segment.Count)
            offset <- offset + segment.Count
    bytes

let private writeHttpTraceBytes (request: HttpTraceRequest option) (statusCode: int) (bytes: byte[]) (contentType: string option) (effectiveUrl: string option) =
    match request with
    | Some request when httpTraceRecordEnabled() ->
        ensureHttpTraceDir()
        File.WriteAllBytes(httpTraceDataPath request, bytes)
        let meta =
            String.concat "\n" [
                sprintf "status=%d" statusCode
                "contentType=" + b64 (contentType |> Option.defaultValue "")
                "url=" + b64 request.Url
                "method=" + b64 request.Method
                "key=" + b64 request.Key
                match effectiveUrl with
                | Some url -> "effectiveUrl=" + b64 url
                | None -> ()
            ] + "\n"
        File.WriteAllText(httpTraceMetaPath request, meta)
        httpTraceLog "record" request
    | _ -> ()

let private readHttpTraceMeta (request: HttpTraceRequest) (cancellationToken: CancellationToken) =
    cancellationToken.ThrowIfCancellationRequested()
    let path = httpTraceMetaPath request
    if not (File.Exists path) then None
    else
        try
            let values =
                (if cancellationToken.CanBeCanceled then
                    File.ReadAllLinesAsync(path, cancellationToken).GetAwaiter().GetResult()
                 else File.ReadAllLines(path))
                |> Array.choose (fun line ->
                    let idx = line.IndexOf('=')
                    if idx <= 0 then None
                    else Some (line.Substring(0, idx), line.Substring(idx + 1)))
                |> Map.ofArray
            let status =
                match values.TryFind "status" with
                | Some text ->
                    match Int32.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                    | true, value -> value
                    | _ -> 200
                | None -> 200
            let contentType =
                match values.TryFind "contentType" with
                | Some text ->
                    let decoded = unb64 text
                    if String.IsNullOrWhiteSpace decoded then None else Some decoded
                | None -> None
            let effectiveUrl = values.TryFind "effectiveUrl" |> Option.map unb64
            cancellationToken.ThrowIfCancellationRequested()
            Some { StatusCode = status; DataPath = httpTraceDataPath request; ContentType = contentType; EffectiveUrl = effectiveUrl }
        with
        | :? OperationCanceledException -> reraise()
        | _ -> None

let private readHttpTraceEntry (request: HttpTraceRequest) (cancellationToken: CancellationToken) =
    match readHttpTraceMeta request cancellationToken with
    | Some entry when File.Exists entry.DataPath -> Some entry
    | _ -> None

let private readHttpTraceEntryWithFallback (request: HttpTraceRequest) (cancellationToken: CancellationToken) =
    match readHttpTraceEntry request cancellationToken with
    | Some entry -> Some (request, entry)
    | None when request.Method = "GET" && request.Occurrence > 1 ->
        let fallback = { request with Occurrence = 1 }
        match readHttpTraceEntry fallback cancellationToken with
        | Some entry -> Some (fallback, entry)
        | None -> None
    | None -> None

let private syntheticHttpTraceBytes (request: HttpTraceRequest) =
    if isYoutubeStatsUrl request.Url then
        httpTraceLog "synthetic" request
        Some (204, Array.empty<byte>, Some "text/plain")
    else
        None

let private tryReplayHttpTraceBytesBoundedAsync (maxBytes: int64) (request: HttpTraceRequest option) (cancellationToken: CancellationToken) =
    backgroundTask {
        cancellationToken.ThrowIfCancellationRequested()
        match request with
        | Some request when httpTraceReplayEnabled() ->
            match readHttpTraceEntryWithFallback request cancellationToken with
            | Some (servedRequest, entry) ->
                ensureFileWithinBound request.Url maxBytes entry.DataPath
                contentTypeCache.[request.Url] <- entry.ContentType
                httpTraceLog (if servedRequest.Occurrence = request.Occurrence then "replay" else "replay-fallback") servedRequest
                let! bytes = File.ReadAllBytesAsync(entry.DataPath, cancellationToken)
                return Some (entry.StatusCode, bytes, entry.ContentType)
            | _ ->
                match syntheticHttpTraceBytes request with
                | Some response -> return Some response
                | None -> return invalidOp (sprintf "HTTP trace miss in BROWSER_HTTP_TRACE_MODE=replay for #%d %s" request.Occurrence request.Url)
        | _ -> return None
    }

let private tryReplayHttpTraceBytesAsync (request: HttpTraceRequest option) (cancellationToken: CancellationToken) =
    tryReplayHttpTraceBytesBoundedAsync unbounded request cancellationToken

let private tryReplayHttpTraceSegmentsPooled (maxBytes: int64) (request: HttpTraceRequest option) (cancellationToken: CancellationToken) =
    cancellationToken.ThrowIfCancellationRequested()
    match request with
    | Some request when httpTraceReplayEnabled() ->
        match readHttpTraceEntryWithFallback request cancellationToken with
        | Some (servedRequest, entry) ->
            ensureFileWithinBound request.Url maxBytes entry.DataPath
            contentTypeCache.[request.Url] <- entry.ContentType
            httpTraceLog (if servedRequest.Occurrence = request.Occurrence then "replay" else "replay-fallback") servedRequest
            Some (entry.StatusCode, readFileSegmentsPooled request.Url maxBytes entry.DataPath cancellationToken, entry.ContentType, entry.EffectiveUrl)
        | _ ->
            match syntheticHttpTraceBytes request with
            | Some (status, bytes, contentType) -> Some (status, SegmentLease.FromSegments [ ArraySegment<byte>(bytes) ], contentType, Some request.Url)
            | None -> invalidOp (sprintf "HTTP trace miss in BROWSER_HTTP_TRACE_MODE=replay for #%d %s" request.Occurrence request.Url)
    | _ -> None

let private tryReplayHttpTraceSegments (maxBytes: int64) (request: HttpTraceRequest option) (cancellationToken: CancellationToken) =
    cancellationToken.ThrowIfCancellationRequested()
    match request with
    | Some request when httpTraceReplayEnabled() ->
        match readHttpTraceEntryWithFallback request cancellationToken with
        | Some (servedRequest, entry) ->
            ensureFileWithinBound request.Url maxBytes entry.DataPath
            contentTypeCache.[request.Url] <- entry.ContentType
            httpTraceLog (if servedRequest.Occurrence = request.Occurrence then "replay" else "replay-fallback") servedRequest
            Some (entry.StatusCode, readFileSegmentsBounded request.Url maxBytes entry.DataPath cancellationToken, entry.ContentType, entry.EffectiveUrl)
        | _ ->
            match syntheticHttpTraceBytes request with
            | Some (status, bytes, contentType) -> Some (status, [ ArraySegment<byte>(bytes) ], contentType, Some request.Url)
            | None -> invalidOp (sprintf "HTTP trace miss in BROWSER_HTTP_TRACE_MODE=replay for #%d %s" request.Occurrence request.Url)
    | _ -> None

let private tryReplayHttpTraceFile (url: string) =
    if not (httpTraceReplayEnabled()) then None
    else
    match beginHttpTraceRequest url "GET" with
    | Some request ->
        match readHttpTraceEntryWithFallback request CancellationToken.None with
        | Some (servedRequest, entry) ->
            contentTypeCache.[url] <- entry.ContentType
            httpTraceLog (if servedRequest.Occurrence = request.Occurrence then "replay" else "replay-fallback") servedRequest
            Some entry.DataPath
        | _ -> invalidOp (sprintf "HTTP trace miss in BROWSER_HTTP_TRACE_MODE=replay for #%d %s" request.Occurrence url)
    | _ -> None

// =============================================================================
// Core fetch logic (with caching for HTTP)
// =============================================================================

/// Fetch an HTTP URL, using cache with RFC 9111 freshness and conditional requests.
/// A body over maxBytes (from the network, the cache or a trace) is never read whole.
let private httpFetchBoundedAsync (maxBytes: int64) acceptHttpErrors (url: string) (cancellationToken: CancellationToken) =
    backgroundTask {
        cancellationToken.ThrowIfCancellationRequested()
        eprintfn "[fetch] %s" url
        let traceRequest = beginHttpTraceRequest url "GET"
        let finish status bytes contentType effectiveUrl =
            cancellationToken.ThrowIfCancellationRequested()
            writeHttpTraceBytes traceRequest status bytes contentType effectiveUrl
            cancellationToken.ThrowIfCancellationRequested()
            (status, bytes, contentType, effectiveUrl)
        let hash = hashUrl url
        ensureCacheDir()
        let! replay = tryReplayHttpTraceBytesBoundedAsync maxBytes traceRequest cancellationToken
        match replay with
        | Some (status, bytes, contentType) -> return finish status bytes contentType None
        | None ->
            let! cached = tryReadCachedBytesBoundedAsync maxBytes hash url (forceCacheReads()) cancellationToken
            match cached with
            | Some (status, bytes, contentType) -> return finish status bytes contentType None
            | None when cacheOfflineOnly() -> return cacheMissOffline url
            | None ->
                let readCachedBody (entry: CacheEntry) = task {
                    ensureFileWithinBound url maxBytes (dataPath hash)
                    contentTypeCache.[url] <- entry.ContentType
                    let! bytes = File.ReadAllBytesAsync(dataPath hash, cancellationToken)
                    return finish entry.StatusCode bytes entry.ContentType entry.EffectiveUrl
                }
                let readResponse (response: FetchResponse) = task {
                    if not acceptHttpErrors then ensureSuccessStatus response
                    let! bytes = readResponseBytesBoundedAsync url maxBytes response cancellationToken
                    let ct = responseContentType response
                    let status = response.Status
                    let effectiveUrl =
                        if response.IsSuccess then
                            let cc = cacheControlForResponse response
                            let entry = cacheEntryFromResponse url status ct bytes.Length response cc
                            writeCachedBytes hash bytes entry cc
                            contentTypeCache.[url] <- ct
                            entry.EffectiveUrl
                        else
                            Some (responseEffectiveUrl url response)
                    return finish status bytes ct effectiveUrl
                }
                match readMetaWithCancellation hash cancellationToken with
                | Some entry when File.Exists(dataPath hash) && isFresh entry ->
                    touchAccess hash entry
                    return! readCachedBody entry
                | Some entry when File.Exists(dataPath hash) ->
                    let mutable req = Request.get (Uri url)
                    match entry.ETag with
                    | Some etag -> req <- req |> Request.withHeader "If-None-Match" etag
                    | None -> ()
                    match entry.LastModified with
                    | Some lm -> req <- req |> Request.withHeader "If-Modified-Since" lm
                    | None -> ()
                    try
                        use! response = sendRbtAsync req cancellationToken
                        if not acceptHttpErrors && response.Status <> 304 then
                            rememberEffectiveUrl url response |> ignore
                        if response.Status = 304 then
                            let effectiveUrl = rememberEffectiveUrl url response
                            let cc = cacheControlForResponse response
                            let responseDate =
                                response.Headers.TryGetString(HeaderNames.Date())
                                |> Option.orElse entry.ResponseDate
                            let updated =
                                { entry with
                                    EffectiveUrl = Some effectiveUrl
                                    MaxAge = cc.MaxAge |> Option.orElse entry.MaxAge
                                    NoStore = cc.NoStore
                                    NoCache = cc.NoCache
                                    Immutable = cc.Immutable
                                    DateCached = DateTime.UtcNow
                                    ResponseDate = responseDate
                                    LastAccessed = DateTime.UtcNow }
                            writeMeta hash updated
                            return! readCachedBody updated
                        else
                            return! readResponse response
                    with ex ->
                        cancellationToken.ThrowIfCancellationRequested()
                        eprintfn "[cache] Revalidation failed for %s: %s — serving stale" url ex.Message
                        touchAccess hash entry
                        return! readCachedBody entry
                | _ ->
                    use! response = sendRbtAsync (Request.get (Uri url)) cancellationToken
                    return! readResponse response
    }

let private httpFetchAsync acceptHttpErrors (url: string) (cancellationToken: CancellationToken) =
    httpFetchBoundedAsync unbounded acceptHttpErrors url cancellationToken

let private httpFetch url cancellationToken =
    (httpFetchAsync false url cancellationToken).GetAwaiter().GetResult()

// =============================================================================
// Public API
// =============================================================================

let private requestContentType (headers: (string * string) list) =
    headers
    |> List.tryFind (fun (k, _) -> k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
    |> Option.map snd

let private requestBodyLength (body: RequestBody option) =
    match body with
    | Some (TextRequestBody text) -> Encoding.UTF8.GetByteCount text
    | Some (SegmentedRequestBody segments) -> segments |> List.sumBy (fun segment -> segment.Count)
    | None -> 0

let private requestBodyKind (body: RequestBody option) =
    match body with
    | Some (TextRequestBody _) -> "text"
    | Some (SegmentedRequestBody _) -> "bytes"
    | None -> "none"

let private urlOrigin (url: WhatwgUrl.UrlRecord) =
    WhatwgUrl.origin url

let private sameOrigin (a: WhatwgUrl.UrlRecord) (b: WhatwgUrl.UrlRecord) =
    a.Scheme = b.Scheme
    && WhatwgUrl.getHostname a = WhatwgUrl.getHostname b
    && a.Port = b.Port

let private normalizedHost (url: WhatwgUrl.UrlRecord) =
    (WhatwgUrl.getHostname url).TrimEnd('.').ToLowerInvariant()

let private sameSiteHost (a: WhatwgUrl.UrlRecord) (b: WhatwgUrl.UrlRecord) =
    let ah = normalizedHost a
    let bh = normalizedHost b
    ah = bh || ah.EndsWith("." + bh, StringComparison.Ordinal) || bh.EndsWith("." + ah, StringComparison.Ordinal)

let private fetchSiteHeader (baseUrl: WhatwgUrl.UrlRecord) (targetUrl: WhatwgUrl.UrlRecord) =
    if sameOrigin baseUrl targetUrl then "same-origin"
    elif baseUrl.Scheme = targetUrl.Scheme && sameSiteHost baseUrl targetUrl then "same-site"
    else "cross-site"

let private referrerWithoutFragment (url: WhatwgUrl.UrlRecord) =
    WhatwgUrl.serialize url true

let private hasHeader (headers: (string * string) list) (name: string) =
    headers |> List.exists (fun (k, _) -> k.Equals(name, StringComparison.OrdinalIgnoreCase))

let private addHeaderIfMissing (headers: (string * string) list) (name: string) (value: string) =
    if String.IsNullOrWhiteSpace value || hasHeader headers name then headers
    else headers @ [ name, value ]

let private augmentBrowserFetchHeaders (baseUrl: string option) (url: string) (httpMethod: string) (headers: (string * string) list) =
    match baseUrl |> Option.bind tryHttpUrl, tryHttpUrl url with
    | Some baseParsed, Some targetParsed ->
        let methodText = if isNull httpMethod then "" else httpMethod
        let mutable result = headers
        result <- addHeaderIfMissing result "Accept" "*/*"
        result <- addHeaderIfMissing result "Sec-Fetch-Dest" "empty"
        result <- addHeaderIfMissing result "Sec-Fetch-Mode" "cors"
        result <- addHeaderIfMissing result "Sec-Fetch-Site" (fetchSiteHeader baseParsed targetParsed)
        if not (methodText.Equals("GET", StringComparison.OrdinalIgnoreCase))
           && not (methodText.Equals("HEAD", StringComparison.OrdinalIgnoreCase)) then
            result <- addHeaderIfMissing result "Origin" (urlOrigin baseParsed)
        if not (targetParsed.Scheme = "http" && baseParsed.Scheme = "https") then
            let referer =
                if sameOrigin baseParsed targetParsed then
                    referrerWithoutFragment baseParsed
                else
                    urlOrigin baseParsed + "/"
            result <- addHeaderIfMissing result "Referer" referer
        result
    | _ -> headers

let private traceFetchRequestSummary (url: string) (httpMethod: string) (headers: (string * string) list) (body: RequestBody option) =
    if Environment.GetEnvironmentVariable("JS_TRACE_FETCH_REQUEST_SUMMARY") = "1"
       && not (isNull url)
       && url.IndexOf("googlevideo.com", StringComparison.OrdinalIgnoreCase) >= 0 then
        let headerValue name =
            headers
            |> List.tryFind (fun (k, _) -> k.Equals(name, StringComparison.OrdinalIgnoreCase))
            |> Option.map snd
            |> Option.defaultValue ""
        let headerNames =
            headers
            |> List.map fst
            |> String.concat ","
        let clean (value: string) =
            if isNull value then ""
            else
                let text = value.Replace("\r", "\\r").Replace("\n", "\\n")
                if text.Length > 240 then text.Substring(0, 240) + "..." else text
        eprintfn
            "[fetch-request] method=%s bodyKind=%s bodyBytes=%d headers=%d names=%s contentType=%s accept=%s url=%s"
            (clean httpMethod)
            (requestBodyKind body)
            (requestBodyLength body)
            headers.Length
            (clean headerNames)
            (clean (headerValue "Content-Type"))
            (clean (headerValue "Accept"))
            (clean url)

let private buildRbtBody (headers: (string * string) list) (body: RequestBody option) : Rbt.Http.RequestBody =
    match body with
    | None -> Rbt.Http.Empty
    | Some (TextRequestBody text) ->
        let ct = requestContentType headers |> Option.defaultValue "text/plain"
        Rbt.Http.Utf8Text(text, ValueSome ct)
    | Some (SegmentedRequestBody segments) ->
        let mems =
            segments
            |> List.choose (fun seg ->
                if isNull seg.Array || seg.Count <= 0 then None
                else Some (ReadOnlyMemory<byte>(seg.Array, seg.Offset, seg.Count)))
        Rbt.Http.Segments mems

let private createRequestWithBody (url: string) (httpMethod: string) (headers: (string * string) list) (body: RequestBody option) : FetchRequest =
    traceFetchRequestSummary url httpMethod headers body
    Request.create (HttpMethod.Parse httpMethod) (Uri url)
    |> Request.withHeaders headers
    |> Request.withBody (buildRbtBody headers body)

let private fetchBytesWithRequestBody (url: string) (httpMethod: string) (headers: (string*string) list) (body: RequestBody option) : int * byte[] * string option =
    match tryDecodeDataUrl url with
    | Some (bytes, contentType) ->
        contentTypeCache.[url] <- contentType
        (200, bytes, contentType)
    | None ->
        let traceRequest = beginHttpTraceRequest url httpMethod
        let finish status bytes contentType =
            writeHttpTraceBytes traceRequest status bytes contentType None
            (status, bytes, contentType)
        match (tryReplayHttpTraceBytesAsync traceRequest CancellationToken.None).GetAwaiter().GetResult() with
        | Some (status, bytes, contentType) ->
            finish status bytes contentType
        | None ->
            let forcedCacheHashes =
                if canUseForcedRequestCache url then requestCacheHashes url httpMethod headers body
                else []
            let readHashes =
                if canUseForcedRequestCache url then readRequestCacheHashes url httpMethod headers body
                else []
            match forcedCacheHashes with
            | _ :: _ ->
                ensureCacheDir()
                match tryReadCachedBytesFromHashes readHashes url true with
                | Some (status, bytes, contentType) -> finish status bytes contentType
                | None when cacheOfflineOnly() && isYoutubeStatsUrl url ->
                    traceCache "synthetic-hit" url
                    finish 204 Array.empty<byte> (Some "text/plain")
                | None when cacheOfflineOnly() -> cacheMissOffline url
                | None ->
                    let request = createRequestWithBody url httpMethod headers body
                    use response = (sendRbtAsync request CancellationToken.None).GetAwaiter().GetResult()
                    rememberEffectiveUrl url response |> ignore
                    let bytes = (readResponseBytesBoundedAsync url unbounded response CancellationToken.None).GetAwaiter().GetResult()
                    let contentType = responseContentType response
                    let cc = cacheControlForResponse response
                    let status = response.Status
                    if status >= 200 && status < 400 then
                        let entry = cacheEntryFromResponse url status contentType bytes.Length response cc
                        for cacheHash in forcedCacheHashes do
                            writeCachedBytes cacheHash bytes entry cc
                    finish status bytes contentType
            | [] ->
                let request = createRequestWithBody url httpMethod headers body
                use response = (sendRbtAsync request CancellationToken.None).GetAwaiter().GetResult()
                rememberEffectiveUrl url response |> ignore
                let bytes = (readResponseBytesBoundedAsync url unbounded response CancellationToken.None).GetAwaiter().GetResult()
                let contentType = responseContentType response
                finish response.Status bytes contentType

let private fetchResponseSegmentsWithRequestBodyBounded (maxBytes: int64) (url: string) (httpMethod: string) (headers: (string*string) list) (body: RequestBody option) (cancellationToken: CancellationToken) =
    cancellationToken.ThrowIfCancellationRequested()
    match dataUrlToSegments url with
    | Some (segments, contentType) ->
        cancellationToken.ThrowIfCancellationRequested()
        ensureWithinBound url maxBytes (segments |> List.sumBy (fun segment -> int64 segment.Count))
        contentTypeCache.[url] <- contentType
        (200, segments, contentType, Some url)
    | None ->
        if httpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) && List.isEmpty headers && body.IsNone && not (isHttpUrl url) then
            let path = toLocalPath url
            (200, readFileSegmentsBounded url maxBytes path cancellationToken, None, Some url)
        else
            let traceRequest = beginHttpTraceRequest url httpMethod
            let finish status segments contentType effectiveUrl =
                cancellationToken.ThrowIfCancellationRequested()
                if httpTraceRecordEnabled() && traceRequest.IsSome then
                    writeHttpTraceBytes traceRequest status (segmentsToBytes segments) contentType effectiveUrl
                cancellationToken.ThrowIfCancellationRequested()
                (status, segments, contentType, effectiveUrl)
            match tryReplayHttpTraceSegments maxBytes traceRequest cancellationToken with
            | Some (status, segments, contentType, effectiveUrl) ->
                finish status segments contentType effectiveUrl
            | None ->
                cancellationToken.ThrowIfCancellationRequested()
                let forcedCacheHashes =
                    if canUseForcedRequestCache url then requestCacheHashes url httpMethod headers body
                    else []
                let readHashes =
                    if canUseForcedRequestCache url then readRequestCacheHashes url httpMethod headers body
                    else []
                cancellationToken.ThrowIfCancellationRequested()
                match forcedCacheHashes with
                | _ :: _ ->
                    ensureCacheDir()
                    match tryReadCachedSegmentsFromHashes maxBytes readHashes url true cancellationToken with
                    | Some (status, segments, contentType) -> finish status segments contentType None
                    | None when cacheOfflineOnly() && isYoutubeStatsUrl url ->
                        traceCache "synthetic-hit" url
                        finish 204 [] (Some "text/plain") (Some url)
                    | None when cacheOfflineOnly() -> cacheMissOffline url
                    | None ->
                        cancellationToken.ThrowIfCancellationRequested()
                        let request = createRequestWithBody url httpMethod headers body
                        use response = (sendRbtAsync request cancellationToken).GetAwaiter().GetResult()
                        cancellationToken.ThrowIfCancellationRequested()
                        let effectiveUrl = rememberEffectiveUrl url response
                        let contentType = responseContentType response
                        let segments = readResponseSegmentsBounded url maxBytes response cancellationToken
                        let bytes = segmentsToBytes segments
                        cancellationToken.ThrowIfCancellationRequested()
                        let cc = cacheControlForResponse response
                        let status = response.Status
                        if status >= 200 && status < 400 then
                            let entry = cacheEntryFromResponse url status contentType bytes.Length response cc
                            for cacheHash in forcedCacheHashes do
                                cancellationToken.ThrowIfCancellationRequested()
                                writeCachedBytes cacheHash bytes entry cc
                        finish status segments contentType (Some effectiveUrl)
                | [] ->
                    cancellationToken.ThrowIfCancellationRequested()
                    let request = createRequestWithBody url httpMethod headers body
                    use response = (sendRbtAsync request cancellationToken).GetAwaiter().GetResult()
                    cancellationToken.ThrowIfCancellationRequested()
                    let effectiveUrl = rememberEffectiveUrl url response
                    let contentType = responseContentType response
                    let segments = readResponseSegmentsBounded url maxBytes response cancellationToken
                    finish response.Status segments contentType (Some effectiveUrl)

let private fetchResponseSegmentsWithRequestBody (url: string) (httpMethod: string) (headers: (string*string) list) (body: RequestBody option) (cancellationToken: CancellationToken) =
    fetchResponseSegmentsWithRequestBodyBounded unbounded url httpMethod headers body cancellationToken

let private fetchByteSegmentsWithRequestBody url httpMethod headers body cancellationToken =
    let status, segments, contentType, _ = fetchResponseSegmentsWithRequestBody url httpMethod headers body cancellationToken
    status, segments, contentType

/// Fetch URL with HTTP method, custom headers, and optional body.
/// Returns (statusCode, responseBodyBytes, contentType). Does not use cache.
let fetchBytesWithOptions (url: string) (httpMethod: string) (headers: (string*string) list) (body: string option) : int * byte[] * string option =
    fetchBytesWithRequestBody url httpMethod headers (body |> Option.map TextRequestBody)

/// A request with a body of bytes (a form submission's multipart body).
let fetchBytesWithBinaryBody (url: string) (httpMethod: string) (headers: (string*string) list) (body: byte[]) : int * byte[] * string option =
    fetchBytesWithRequestBody url httpMethod headers (Some (SegmentedRequestBody [ ArraySegment<byte>(body) ]))

let fetchByteSegmentsWithOptions (url: string) (httpMethod: string) (headers: (string*string) list) (body: string option) : int * ArraySegment<byte> list * string option =
    fetchByteSegmentsWithRequestBody url httpMethod headers (body |> Option.map TextRequestBody) CancellationToken.None

let private resolveAbstractRequestUrl (baseUrl: string option) (url: string) : string =
    if String.IsNullOrWhiteSpace url then url
    else
        match baseUrl with
        | Some baseUrl when not (String.IsNullOrWhiteSpace baseUrl) ->
            Browser.UrlResolver.resolve baseUrl url
        | _ when url.StartsWith("//", StringComparison.Ordinal) ->
            "https:" + url
        | _ ->
            url
/// Resolve a typed HTTP request through the same browser header and cache policy as abstract requests.
/// BROWSER_TRACE_NETWORK=1: every page request (fetch, XHR) on stderr with its status; 2 adds, for
/// a status of 400 or more, the request's headers (before cookies) and body and the response body.
let private traceLevel =
    match Environment.GetEnvironmentVariable "BROWSER_TRACE_NETWORK" with
    | "1" -> 1
    | "2" -> 2
    | _ -> 0
let private traceRequests = traceLevel > 0

let private traceFailure (headers: (string * string) list) (body: RequestBody option) (segments: ArraySegment<byte> list) =
    let clip (text: string) = if text.Length > 3000 then text.Substring(0, 3000) + "..." else text
    for (name, value) in headers do eprintfn "[net]   > %s: %s" name (clip value)
    match body with
    | Some (TextRequestBody text) -> eprintfn "[net]   > body: %s" (clip text)
    | Some (SegmentedRequestBody parts) ->
        let bytes = parts |> Seq.collect (fun part -> part :> seq<byte>) |> Seq.toArray
        eprintfn "[net]   > body: %s" (clip (Encoding.UTF8.GetString bytes))
    | None -> ()
    let response = segments |> Seq.collect (fun part -> part :> seq<byte>) |> Seq.toArray
    eprintfn "[net]   < body: %s" (clip (Encoding.UTF8.GetString response))

let private fetchResponseSegmentsPooledWithRequestBodyBounded (maxBytes: int64) (url: string) (httpMethod: string) (headers: (string*string) list) (body: RequestBody option) (cancellationToken: CancellationToken) =
    cancellationToken.ThrowIfCancellationRequested()
    match dataUrlToSegments url with
    | Some (segments, contentType) ->
        cancellationToken.ThrowIfCancellationRequested()
        ensureWithinBound url maxBytes (segments |> List.sumBy (fun segment -> int64 segment.Count))
        contentTypeCache.[url] <- contentType
        (200, SegmentLease.FromSegments segments, contentType, Some url)
    | None ->
        if httpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase) && List.isEmpty headers && body.IsNone && not (isHttpUrl url) then
            let path = toLocalPath url
            (200, readFileSegmentsPooled url maxBytes path cancellationToken, None, Some url)
        else
            let traceRequest = beginHttpTraceRequest url httpMethod
            let finish status (lease: SegmentLease) contentType effectiveUrl =
                try
                    cancellationToken.ThrowIfCancellationRequested()
                    if httpTraceRecordEnabled() && traceRequest.IsSome then
                        writeHttpTraceBytes traceRequest status (segmentsToBytes lease.Segments) contentType effectiveUrl
                    cancellationToken.ThrowIfCancellationRequested()
                    (status, lease, contentType, effectiveUrl)
                with _ ->
                    lease.Release()
                    reraise()
            match tryReplayHttpTraceSegmentsPooled maxBytes traceRequest cancellationToken with
            | Some (status, lease, contentType, effectiveUrl) ->
                finish status lease contentType effectiveUrl
            | None ->
                cancellationToken.ThrowIfCancellationRequested()
                let forcedCacheHashes =
                    if canUseForcedRequestCache url then requestCacheHashes url httpMethod headers body
                    else []
                let readHashes =
                    if canUseForcedRequestCache url then readRequestCacheHashes url httpMethod headers body
                    else []
                cancellationToken.ThrowIfCancellationRequested()
                match forcedCacheHashes with
                | _ :: _ ->
                    ensureCacheDir()
                    match tryReadCachedSegmentsFromHashesPooled maxBytes readHashes url true cancellationToken with
                    | Some (status, lease, contentType) -> finish status lease contentType None
                    | None when cacheOfflineOnly() && isYoutubeStatsUrl url ->
                        traceCache "synthetic-hit" url
                        finish 204 SegmentLease.Empty (Some "text/plain") (Some url)
                    | None when cacheOfflineOnly() -> cacheMissOffline url
                    | None ->
                        cancellationToken.ThrowIfCancellationRequested()
                        let request = createRequestWithBody url httpMethod headers body
                        use response = (sendRbtAsync request cancellationToken).GetAwaiter().GetResult()
                        cancellationToken.ThrowIfCancellationRequested()
                        let effectiveUrl = rememberEffectiveUrl url response
                        let contentType = responseContentType response
                        let segments = readResponseSegmentsBounded url maxBytes response cancellationToken
                        let bytes = segmentsToBytes segments
                        cancellationToken.ThrowIfCancellationRequested()
                        let cc = cacheControlForResponse response
                        let status = response.Status
                        if status >= 200 && status < 400 then
                            let entry = cacheEntryFromResponse url status contentType bytes.Length response cc
                            for cacheHash in forcedCacheHashes do
                                cancellationToken.ThrowIfCancellationRequested()
                                writeCachedBytes cacheHash bytes entry cc
                        finish status (SegmentLease.FromSegments segments) contentType (Some effectiveUrl)
                | [] ->
                    cancellationToken.ThrowIfCancellationRequested()
                    let request = createRequestWithBody url httpMethod headers body
                    use response = (sendRbtAsync request cancellationToken).GetAwaiter().GetResult()
                    cancellationToken.ThrowIfCancellationRequested()
                    let effectiveUrl = rememberEffectiveUrl url response
                    let contentType = responseContentType response
                    let segments = readResponseSegmentsBounded url maxBytes response cancellationToken
                    finish response.Status (SegmentLease.FromSegments segments) contentType (Some effectiveUrl)

/// Zero-copy pooled-slab fetch variant. Caller owns the returned `SegmentLease` and must
/// call `Dispose()` once the segments have been consumed or copied onto the wire.
let fetchByteSegmentsPooledWithRequest (baseUrl: string option) (request: HttpRequest) (cancellationToken: CancellationToken) : int * SegmentLease * string option =
    cancellationToken.ThrowIfCancellationRequested()
    if String.IsNullOrWhiteSpace request.Url then invalidArg "request" "Invalid HTTP request URL"
    let url = resolveAbstractRequestUrl baseUrl request.Url
    let httpMethod = if String.IsNullOrWhiteSpace request.Method then "GET" else request.Method
    let headers = augmentBrowserFetchHeaders baseUrl url httpMethod request.Headers
    let status, lease, contentType, _ = fetchResponseSegmentsPooledWithRequestBodyBounded unbounded url httpMethod headers request.Body cancellationToken
    if traceRequests then eprintfn "[net] %d %s %s" status httpMethod url
    if traceLevel > 1 && status >= 400 then traceFailure headers request.Body lease.Segments
    status, lease, contentType

let fetchByteSegmentsWithRequest (baseUrl: string option) (request: HttpRequest) (cancellationToken: CancellationToken) : int * ArraySegment<byte> list * string option =
    cancellationToken.ThrowIfCancellationRequested()
    if String.IsNullOrWhiteSpace request.Url then invalidArg "request" "Invalid HTTP request URL"
    let url = resolveAbstractRequestUrl baseUrl request.Url
    let httpMethod = if String.IsNullOrWhiteSpace request.Method then "GET" else request.Method
    let headers = augmentBrowserFetchHeaders baseUrl url httpMethod request.Headers
    let (status, segments, _) as result = fetchByteSegmentsWithRequestBody url httpMethod headers request.Body cancellationToken
    if traceRequests then eprintfn "[net] %d %s %s" status httpMethod url
    if traceLevel > 1 && status >= 400 then traceFailure headers request.Body segments
    result

let private fetchByteSegmentsWithAbstractMessageCore (baseUrl: string option) (message: string) : int * ArraySegment<byte> list * string option =
    match tryParseAbstractHttpRequestMessage message with
    | Some request when not (String.IsNullOrWhiteSpace request.Url) ->
        let body, releaseChainId =
            match request.Body with
            | None -> None, 0
            | Some (AbstractTextBody text) -> Some (TextRequestBody text), 0
            | Some (AbstractBufferChainBody chainId) ->
                match Browser.SharedMemory.immutableBufferChainSegments chainId with
                | Some segments -> Some (SegmentedRequestBody segments), chainId
                | None -> invalidArg "message" "Invalid abstract HTTP request body buffer"
        try
            fetchByteSegmentsWithRequest baseUrl {
                Url = request.Url
                Method = request.Method
                Headers = request.Headers
                Body = body
            } CancellationToken.None
        finally
            if releaseChainId > 0 then
                Browser.SharedMemory.releaseImmutableBufferChain releaseChainId |> ignore
    | _ ->
        invalidArg "message" "Invalid abstract HTTP request message"

let fetchByteSegmentsWithAbstractMessage (message: string) : int * ArraySegment<byte> list * string option =
    fetchByteSegmentsWithAbstractMessageCore None message

let fetchByteSegmentsWithAbstractMessageResolved (baseUrl: string) (message: string) : int * ArraySegment<byte> list * string option =
    fetchByteSegmentsWithAbstractMessageCore (Some baseUrl) message

/// Fetch URL with HTTP method, custom headers, and optional body.
/// Returns (statusCode, responseBody). Does not use cache.
let fetchWithOptions (url: string) (httpMethod: string) (headers: (string*string) list) (body: string option) : int * string =
    let (status, bytes, _) = fetchBytesWithOptions url httpMethod headers body
    (status, Encoding.UTF8.GetString(bytes))

/// Fetch URL as string. Handles http(s), file://, bare file paths.
/// HTTP responses are cached with RFC 9111 freshness semantics.
let fetchString (url: string) : string =
    match tryDecodeDataUrl url with
    | Some (bytes, contentType) ->
        contentTypeCache.[url] <- contentType
        Encoding.UTF8.GetString(bytes)
    | None ->
        if isHttpUrl url then
            let _, bytes, _, _ = httpFetch url CancellationToken.None
            Encoding.UTF8.GetString(bytes)
        elif url.StartsWith("file://") then
            File.ReadAllText(toLocalPath url)
        else
            File.ReadAllText(toLocalPath url)

/// Fetch URL as raw bytes plus optional content type.
/// Handles http(s), file://, and bare file paths.
let fetchBytesWithContentTypeAsync (url: string) : Task<byte[] * string option> =
    backgroundTask {
        match tryDecodeDataUrl url with
        | Some (bytes, contentType) ->
            contentTypeCache.[url] <- contentType
            return bytes, contentType
        | None when isHttpUrl url ->
            let! _, bytes, contentType, _ = httpFetchAsync false url CancellationToken.None
            return bytes, contentType
        | None ->
            let! bytes = File.ReadAllBytesAsync(toLocalPath url)
            return bytes, None
    }

let fetchBytesWithContentType (url: string) : byte[] * string option =
    (fetchBytesWithContentTypeAsync url).GetAwaiter().GetResult()

let private fetchByteSegmentsWithContentTypeBoundedCore (maxBytes: int64) acceptHttpErrors (url: string) (cancellationToken: CancellationToken) =
    cancellationToken.ThrowIfCancellationRequested()
    match dataUrlToSegments url with
    | Some (segments, contentType) ->
        ensureWithinBound url maxBytes (segments |> List.sumBy (fun segment -> int64 segment.Count))
        contentTypeCache.[url] <- contentType
        (200, segments, contentType, Some url)
    | None ->
        if isHttpUrl url then
            if httpTraceActive() then
                let status, segments, contentType, effectiveUrl = fetchResponseSegmentsWithRequestBodyBounded maxBytes url "GET" [] None cancellationToken
                (status, segments, contentType, if acceptHttpErrors then effectiveUrl else None)
            else
                let hash = hashUrl url
                match tryReadCachedSegmentsBounded maxBytes hash url (forceCacheReads()) cancellationToken with
                | Some (status, segments, contentType) ->
                    (status, segments, contentType, None)
                | None when cacheOfflineOnly() ->
                    cacheMissOffline url
                | None ->
                    let status, bytes, contentType, effectiveUrl =
                        (httpFetchBoundedAsync maxBytes acceptHttpErrors url cancellationToken).GetAwaiter().GetResult()
                    (status, [ ArraySegment<byte>(bytes) ], contentType, effectiveUrl)
        elif url.StartsWith("file://") then
            (200, readFileSegmentsBounded url maxBytes (toLocalPath url) cancellationToken, None, Some url)
        else
            (200, readFileSegmentsBounded url maxBytes (toLocalPath url) cancellationToken, None, Some url)

let private fetchByteSegmentsWithContentTypeCore acceptHttpErrors (url: string) (cancellationToken: CancellationToken) =
    fetchByteSegmentsWithContentTypeBoundedCore unbounded acceptHttpErrors url cancellationToken

/// Fetch a body its caller holds whole in memory (a direct media source), reading at
/// most maxBytes of it: same cache, trace, cookie and cancellation policy as
/// `fetchByteSegmentsWithContentType`, and a live HTTP error fails the fetch. A body
/// over the bound fails with ResponseTooLargeException wherever it comes from: a
/// declared Content-Length before the body is read; a chunked or decompressed body
/// once the bytes read pass the bound; a redirect's final response alike (the handler
/// follows it, this reads only the final body); a cache, trace or file entry by its
/// size. No final URL is resolved, so no second, unbounded request is made for it.
let fetchByteSegmentsBounded (url: string) (maxBytes: int64) (cancellationToken: CancellationToken) : ArraySegment<byte> list * string option =
    if maxBytes < 0L then invalidArg "maxBytes" "A byte bound cannot be negative"
    let _, segments, contentType, _ = fetchByteSegmentsWithContentTypeBoundedCore maxBytes false url cancellationToken
    segments, contentType

/// Do not reuse a cache entry fetched under a different redirect policy.
let fetchWorkerScript (owner: Uri) (url: string) (maxBytes: int64) (token: CancellationToken) =
    if not (isHttpUri owner && isHttpUrl url) then invalidArg "url" "Expected HTTP(S) worker URL"
    if cacheOfflineOnly() then
        let targetUri = Uri(url)
        let sameOrigin =
            String.Equals(owner.Scheme, targetUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && String.Equals(owner.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase)
            && owner.Port = targetUri.Port
        if not sameOrigin then cacheMissOffline url
        match tryReadCachedSegmentsBounded maxBytes (hashUrl url) url true token with
        | Some (status, segments, contentType) when status >= 200 && status < 300 ->
            segmentsToBytes segments, contentType, url
        | _ -> cacheMissOffline url
    else
    let request =
        Request.get (Uri url)
        |> Request.withHeader "Sec-Fetch-Dest" "worker"
        |> Request.withHeader "Sec-Fetch-Mode" "same-origin"
        |> Request.withBeforeHop (fun ctx ->
            let target = ctx.Uri
            if target.Scheme <> owner.Scheme || target.IdnHost <> owner.IdnHost || target.Port <> owner.Port
               || target.UserInfo <> "" then
                Error "Blocked cross-origin worker script"
            else Ok ())
    use response = (sendRbtAsync request token).GetAwaiter().GetResult()
    ensureSuccessStatus response
    let bytes = (readResponseBytesBoundedAsync url maxBytes response token).GetAwaiter().GetResult()
    bytes, responseContentType response, responseEffectiveUrl url response

let fetchByteSegmentsWithContentType (url: string) =
    let _, segments, contentType, _ = fetchByteSegmentsWithContentTypeCore false url CancellationToken.None
    segments, contentType

let private fetchByteSegmentsWithEffectiveUrlCore acceptHttpErrors (url: string) (cancellationToken: CancellationToken) =
    let status, segments, contentType, effectiveUrl = fetchByteSegmentsWithContentTypeCore acceptHttpErrors url cancellationToken
    match effectiveUrl with
    | Some effective -> status, segments, contentType, effective
    | None ->
        let remembered =
            match effectiveUrlCache.TryGetValue url with
            | true, effective -> Some effective
            | _ -> readMetaWithCancellation (hashUrl url) cancellationToken |> Option.bind (fun entry -> entry.EffectiveUrl)
        match remembered with
        | Some effective -> status, segments, contentType, effective
        | None ->
            if cacheOfflineOnly() || httpTraceReplayEnabled() then
                failwithf "Cannot determine final URL for cached resource %s while offline" url
            use response = (sendRbtAsync (Request.get (Uri url)) cancellationToken).GetAwaiter().GetResult()
            if not acceptHttpErrors then ensureSuccessStatus response
            let effective =
                if response.IsSuccess then rememberEffectiveUrl url response
                else responseEffectiveUrl url response
            let ct = responseContentType response
            let freshSegments = readResponseSegmentsBounded url unbounded response cancellationToken
            let cc = cacheControlForResponse response
            if response.IsSuccess && (not cc.NoStore || forceCacheReads()) then
                let bytes = segmentsToBytes freshSegments
                let entry = cacheEntryFromResponse url response.Status ct bytes.Length response cc
                writeCachedBytes (hashUrl url) bytes entry cc
            response.Status, freshSegments, ct, effective

/// A resource's final URL is the base for its relative references after HTTP
/// redirects. Older cache entries without that metadata are refreshed once.
let fetchByteSegmentsWithEffectiveUrl (url: string) (cancellationToken: CancellationToken) : ArraySegment<byte> list * string option * string =
    let _, segments, contentType, effectiveUrl = fetchByteSegmentsWithEffectiveUrlCore false url cancellationToken
    segments, contentType, effectiveUrl

let private ownedBytes (segments: ArraySegment<byte> list) =
    match segments with
    | [ segment ] when segment.Offset = 0 && segment.Count = segment.Array.Length -> segment.Array
    | _ -> segmentsToBytes segments

/// Fetch bytes and their redirect-resolved base. Live HTTP errors fail the fetch.
let fetchBytesWithContentTypeAndEffectiveUrl (url: string) (cancellationToken: CancellationToken) : byte[] * string option * string =
    let segments, contentType, effectiveUrl = fetchByteSegmentsWithEffectiveUrl url cancellationToken
    ownedBytes segments, contentType, effectiveUrl

/// A navigation displays the response body even for a non-success HTTP status.
let fetchDocument (url: string) (cancellationToken: CancellationToken) : int * byte[] * string option * string =
    let status, segments, contentType, effectiveUrl = fetchByteSegmentsWithEffectiveUrlCore true url cancellationToken
    status, ownedBytes segments, contentType, effectiveUrl


/// Fetch URL to a local file path (for image decoder).
/// For HTTP: returns path to cached .data file. For local: returns path as-is.
let fetchToFileAsync (url: string) : Task<string> =
    backgroundTask {
        match materializeDataUrl url with
        | Some path -> return path
        | None when isHttpUrl url ->
            let hash = hashUrl url
            let dp = dataPath hash
            match tryReplayHttpTraceFile url with
            | Some path -> return path
            | None when httpTraceRecordEnabled() ->
                let! _ = httpFetchAsync false url CancellationToken.None
                return dp
            | None ->
                match readMeta hash with
                | Some entry when File.Exists(dp) && (forceCacheReads() || isFresh entry) ->
                    touchAccess hash entry
                    contentTypeCache.[url] <- entry.ContentType
                    traceCache (if forceCacheReads() && not (isFresh entry) then "stale-hit" else "hit") url
                    return dp
                | _ when cacheOfflineOnly() -> return cacheMissOffline url
                | _ ->
                    let! _ = httpFetchAsync false url CancellationToken.None
                    return dp
        | None -> return toLocalPath url
    }

let fetchToFile (url: string) : string =
    (fetchToFileAsync url).GetAwaiter().GetResult()

/// Return a fresh cached local file path without performing network I/O.
let tryGetCachedFile (url: string) : string option =
    match materializeDataUrl url with
    | Some path -> Some path
    | None ->
        if isHttpUrl url then
            let hash = hashUrl url
            let dp = dataPath hash
            match readMeta hash with
            | Some entry when File.Exists(dp) && (forceCacheReads() || isFresh entry) ->
                touchAccess hash entry
                contentTypeCache.[url] <- entry.ContentType
                traceCache (if forceCacheReads() && not (isFresh entry) then "stale-hit" else "hit") url
                Some dp
            | _ -> None
        elif url.StartsWith("file://") then
            Some (toLocalPath url)
        else
            Some (toLocalPath url)

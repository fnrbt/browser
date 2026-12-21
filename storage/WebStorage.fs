/// localStorage, sessionStorage, cookies, and browser preferences.
/// Built on the same B+ tree engine as IndexedDB.
module Storage.WebStorage

open Storage.BPlusTree

// =========================================================================
// localStorage / sessionStorage
// =========================================================================

/// localStorage: persistent per-origin key-value store (string → string)
type LocalStorage = {
    Tree: BPlusTree<string, string>
    Origin: string
    /// UTF-16 code units in all keys and values, for quota checks.
    Units: int
}

let private stringCompare (a: string) (b: string) : int =
    let len = if a.Length < b.Length then a.Length else b.Length
    let mutable i = 0
    let mutable result = 0
    while i < len && result = 0 do
        let ca = int a.[i]
        let cb = int b.[i]
        if ca < cb then result <- -1
        elif ca > cb then result <- 1
        i <- i + 1
    if result <> 0 then result
    elif a.Length < b.Length then -1
    elif a.Length > b.Length then 1
    else 0

/// Create an empty localStorage for an origin.
let createLocalStorage (origin: string) : LocalStorage = {
    Tree = BPlusTree.empty stringCompare
    Origin = origin
    Units = 0
}

let localGet (store: LocalStorage) (key: string) : string option =
    BPlusTree.tryFind key store.Tree

let localSet (store: LocalStorage) (key: string) (value: string) : LocalStorage =
    match localGet store key with
    | Some old when old = value -> store
    | previous ->
        let delta = match previous with None -> key.Length + value.Length | Some old -> value.Length - old.Length
        { store with Tree = BPlusTree.insert key value store.Tree; Units = store.Units + delta }

let localRemove (store: LocalStorage) (key: string) : LocalStorage =
    match localGet store key with
    | None -> store
    | Some old ->
        { store with Tree = BPlusTree.delete key store.Tree; Units = store.Units - key.Length - old.Length }

let localClear (store: LocalStorage) : LocalStorage =
    if store.Tree.Count = 0 then store else createLocalStorage store.Origin

let localKeys (store: LocalStorage) : string list =
    BPlusTree.toSeq store.Tree
    |> Seq.map fst
    |> Seq.toList

let localLength (store: LocalStorage) : int =
    store.Tree.Count

// =========================================================================
// Cookies
// =========================================================================

type SameSitePolicy = Strict | Lax | NoneSS

let private tryParseInt32 (s: string) : int option =
    Storage.StorageKey.tryParseInt32 s

/// Pure-F# ASCII lowercase helper.
let private toLowerAscii (s: string) : string =
    let chars = Array.zeroCreate<char> s.Length
    for i = 0 to s.Length - 1 do
        let c = s.[i]
        chars.[i] <- if c >= 'A' && c <= 'Z' then char (int c + 32) else c
    System.String(chars)

/// Pure-F# URL host & path extractor (avoids System.Uri on RBT).
let private tryParseHttpHostPath (url: string) : (string * string) option =
    let schemeEnd = url.IndexOf("://")
    if schemeEnd <= 0 then None
    else
        let afterScheme = schemeEnd + 3
        let mutable authEnd = afterScheme
        while authEnd < url.Length && url.[authEnd] <> '/' && url.[authEnd] <> '?' && url.[authEnd] <> '#' do
            authEnd <- authEnd + 1
        if authEnd <= afterScheme then None
        else
            let authority = url.Substring(afterScheme, authEnd - afterScheme)
            // Strip optional userinfo@
            let mutable atIdx = -1
            for i = authority.Length - 1 downto 0 do
                if atIdx < 0 && authority.[i] = '@' then atIdx <- i
            let hostPort = if atIdx >= 0 then authority.Substring(atIdx + 1) else authority
            let host =
                if hostPort.Length > 0 && hostPort.[0] = '[' then
                    let closeIdx = hostPort.IndexOf(']')
                    if closeIdx > 0 then hostPort.Substring(0, closeIdx + 1) else hostPort
                else
                    let colonIdx = hostPort.IndexOf(':')
                    if colonIdx >= 0 then hostPort.Substring(0, colonIdx) else hostPort
            if host.Length = 0 then None
            else
                let path =
                    if authEnd >= url.Length || url.[authEnd] <> '/' then "/"
                    else
                        let mutable pathEnd = authEnd
                        while pathEnd < url.Length && url.[pathEnd] <> '?' && url.[pathEnd] <> '#' do
                            pathEnd <- pathEnd + 1
                        url.Substring(authEnd, pathEnd - authEnd)
                Some (toLowerAscii host, path)

/// Current UTC epoch milliseconds (returns 0L under RBT; callers should pass explicit clock).
let private utcNowMs () : int64 =
#if !RBT
    System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
#else
    0L
#endif

/// Cookie with all standard attributes.
type Cookie = {
    Name: string
    Value: string
    Domain: string
    Path: string
    Expires: int64 option
    MaxAge: int option
    Secure: bool
    HttpOnly: bool
    SameSite: SameSitePolicy
}

/// Cookie jar: indexed by composite key "domain|path|name"
type CookieJar = {
    Tree: BPlusTree<string, Cookie>
}

let emptyCookieJar : CookieJar = {
    Tree = BPlusTree.empty stringCompare
}

let private cookieKey (domain: string) (path: string) (name: string) : string =
    sprintf "%s|%s|%s" (toLowerAscii domain) path name

/// Set or update a cookie.
let setCookie (jar: CookieJar) (cookie: Cookie) : CookieJar =
    let key = cookieKey cookie.Domain cookie.Path cookie.Name
    { jar with Tree = BPlusTree.insert key cookie jar.Tree }

/// Get all cookies matching a URL.
/// Filters by domain suffix match, path prefix match, secure flag, httpOnly flag.
let getCookies (jar: CookieJar) (url: string) (secure: bool) (httpOnly: bool) : Cookie list =
    match tryParseHttpHostPath url with
    | None -> []
    | Some (host, path) ->
        BPlusTree.toSeq jar.Tree
        |> Seq.map snd
        |> Seq.filter (fun c ->
            // Domain matching: cookie domain must be suffix of host
            let domainMatch =
                let cd = Storage.StorageKey.trimStartChar '.' (toLowerAscii c.Domain)
                host = cd || host.EndsWith("." + cd)
            // Path matching: cookie path must be prefix of request path
            let pathMatch = path.StartsWith(c.Path)
            // Secure: if cookie is secure, request must be secure
            let secureOk = not c.Secure || secure
            // HttpOnly: if filtering for httpOnly=false, skip httpOnly cookies
            let httpOnlyOk = httpOnly || not c.HttpOnly
            domainMatch && pathMatch && secureOk && httpOnlyOk)
        |> Seq.toList

/// Delete a specific cookie.
let deleteCookie (jar: CookieJar) (domain: string) (path: string) (name: string) : CookieJar =
    let key = cookieKey domain path name
    { jar with Tree = BPlusTree.delete key jar.Tree }

/// Remove expired cookies.
let expireStale (jar: CookieJar) (nowMs: int64) : CookieJar =
    let toRemove =
        BPlusTree.toSeq jar.Tree
        |> Seq.filter (fun (_, c) ->
            match c.Expires with
            | Some exp -> exp < nowMs
            | None ->
                match c.MaxAge with
                | Some 0 -> true
                | _ -> false)
        |> Seq.map fst
        |> Seq.toList
    let newTree = toRemove |> List.fold (fun tree key -> BPlusTree.delete key tree) jar.Tree
    { jar with Tree = newTree }

/// Format cookies for the Cookie: HTTP header.
let formatCookieHeader (cookies: Cookie list) : string =
    cookies
    |> List.map (fun c -> sprintf "%s=%s" c.Name c.Value)
    |> String.concat "; "

/// Parse a Set-Cookie header into a Cookie using the supplied UTC epoch ms clock for Max-Age.
let parseSetCookieAt (nowMs: int64) (header: string) (requestDomain: string) (requestPath: string) : Cookie option =
    let parts = header.Split(';') |> Array.map Storage.StorageKey.trimWs
    if parts.Length = 0 then None
    else
        let nameValue = parts.[0]
        let eqIdx = nameValue.IndexOf('=')
        if eqIdx < 0 then None
        else
            let name = Storage.StorageKey.trimWs (nameValue.Substring(0, eqIdx))
            let value = Storage.StorageKey.trimWs (nameValue.Substring(eqIdx + 1))
            let mutable domain = requestDomain
            let mutable path = requestPath
            let mutable expires : int64 option = None
            let mutable maxAge : int option = None
            let mutable secure = false
            let mutable httpOnly = false
            let mutable sameSite = Lax

            for i in 1 .. parts.Length - 1 do
                let attr = parts.[i]
                let eqPos = attr.IndexOf('=')
                let (attrName, attrValue) =
                    if eqPos >= 0 then
                        (toLowerAscii (Storage.StorageKey.trimWs (attr.Substring(0, eqPos))), Storage.StorageKey.trimWs (attr.Substring(eqPos + 1)))
                    else
                        (toLowerAscii (Storage.StorageKey.trimWs attr), "")
                match attrName with
                | "domain" -> domain <- Storage.StorageKey.trimStartChar '.' attrValue
                | "path" -> path <- attrValue
                | "expires" ->
                    match Rbt.Stdlib.Calendar.tryParseHttpDate attrValue with
                    | Some ms -> expires <- Some ms
                    | None ->
                        match Rbt.Stdlib.Calendar.tryParseIso8601 attrValue with
                        | Some ms -> expires <- Some ms
                        | None -> ()
                | "max-age" ->
                    match tryParseInt32 attrValue with
                    | Some ma -> maxAge <- Some ma
                    | None -> ()
                | "secure" -> secure <- true
                | "httponly" -> httpOnly <- true
                | "samesite" ->
                    match toLowerAscii attrValue with
                    | "strict" -> sameSite <- Strict
                    | "none" -> sameSite <- NoneSS
                    | _ -> sameSite <- Lax
                | _ -> ()

            // Calculate expiry from max-age if no expires
            let actualExpires =
                match maxAge with
                | Some ma -> Some (nowMs + int64 ma * 1000L)
                | None -> expires

            Some {
                Name = name
                Value = value
                Domain = domain
                Path = path
                Expires = actualExpires
                MaxAge = maxAge
                Secure = secure
                HttpOnly = httpOnly
                SameSite = sameSite
            }

/// Parse a Set-Cookie header into a Cookie.
let parseSetCookie (header: string) (requestDomain: string) (requestPath: string) : Cookie option =
    parseSetCookieAt (utcNowMs ()) header requestDomain requestPath

// =========================================================================
// Browser preferences
// =========================================================================

/// Browser preferences (bookmarks, history, settings).
type Preferences = {
    Tree: BPlusTree<string, string>   // "section.key" → JSON value
}

let emptyPreferences : Preferences = {
    Tree = BPlusTree.empty stringCompare
}

let getPref (prefs: Preferences) (key: string) : string option =
    BPlusTree.tryFind key prefs.Tree

let setPref (prefs: Preferences) (key: string) (value: string) : Preferences =
    { prefs with Tree = BPlusTree.insert key value prefs.Tree }

let deletePref (prefs: Preferences) (key: string) : Preferences =
    { prefs with Tree = BPlusTree.delete key prefs.Tree }

let allPrefs (prefs: Preferences) : (string * string) list =
    BPlusTree.toSeq prefs.Tree |> Seq.toList

// =========================================================================
// Browsing history
// =========================================================================

/// A single browsing history entry.
type HistoryEntry = {
    Url: string
    Title: string
    Timestamp: int64
}

/// Persistent browsing history store.
/// Key = ISO timestamp string (sorts chronologically in B+ tree).
type HistoryStore = {
    Tree: BPlusTree<string, HistoryEntry>
}

let emptyHistory : HistoryStore = {
    Tree = BPlusTree.empty stringCompare
}

/// Add a history entry using an explicit UTC epoch ms timestamp.
let addHistoryAt (store: HistoryStore) (nowMs: int64) (url: string) (title: string) : HistoryStore =
    let key = Rbt.Stdlib.Calendar.formatIso8601 nowMs  // ISO 8601 — sorts chronologically
    let entry = { Url = url; Title = title; Timestamp = nowMs }
    { store with Tree = BPlusTree.insert key entry store.Tree }

/// Add a history entry (keyed by ISO timestamp for chronological order).
let addHistory (store: HistoryStore) (url: string) (title: string) : HistoryStore =
    addHistoryAt store (utcNowMs ()) url title

/// Get the N most recent history entries (newest first).
let recentHistory (store: HistoryStore) (count: int) : HistoryEntry list =
    BPlusTree.toSeq store.Tree
    |> Seq.map snd
    |> Seq.toList
    |> List.rev
    |> List.truncate count

/// Get all history entries (newest first).
let allHistory (store: HistoryStore) : HistoryEntry list =
    BPlusTree.toSeq store.Tree
    |> Seq.map snd
    |> Seq.toList
    |> List.rev

/// Clear all history.
let clearHistory (store: HistoryStore) : HistoryStore =
    { store with Tree = BPlusTree.empty stringCompare }

// =========================================================================
// Bookmarks
// =========================================================================

type Bookmark = {
    Url: string
    Title: string
    Folder: string        // "" for root, or folder name
    AddedAt: int64
}

type BookmarkStore = {
    Tree: BPlusTree<string, Bookmark>   // key: "folder\turl"
}

let emptyBookmarks : BookmarkStore = {
    Tree = BPlusTree.empty stringCompare
}

let private bookmarkKey (folder: string) (url: string) : string =
    sprintf "%s\t%s" folder url

let addBookmarkAt (store: BookmarkStore) (nowMs: int64) (url: string) (title: string) (folder: string) : BookmarkStore =
    let key = bookmarkKey folder url
    let bm = { Url = url; Title = title; Folder = folder; AddedAt = nowMs }
    { store with Tree = BPlusTree.insert key bm store.Tree }

let addBookmark (store: BookmarkStore) (url: string) (title: string) (folder: string) : BookmarkStore =
    addBookmarkAt store (utcNowMs ()) url title folder

let removeBookmark (store: BookmarkStore) (url: string) (folder: string) : BookmarkStore =
    let key = bookmarkKey folder url
    { store with Tree = BPlusTree.delete key store.Tree }

let getBookmarks (store: BookmarkStore) (folder: string) : Bookmark list =
    BPlusTree.toSeq store.Tree
    |> Seq.map snd
    |> Seq.filter (fun bm -> bm.Folder = folder)
    |> Seq.toList

let allBookmarks (store: BookmarkStore) : Bookmark list =
    BPlusTree.toSeq store.Tree
    |> Seq.map snd
    |> Seq.toList

let isBookmarked (store: BookmarkStore) (url: string) : bool =
    BPlusTree.toSeq store.Tree
    |> Seq.exists (fun (_, bm) -> bm.Url = url)

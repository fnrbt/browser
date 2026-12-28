/// Top-level storage engine: initialization, per-origin isolation, quota enforcement.
module Storage.StorageEngine

open System
#if !RBT
open System.IO
#endif
open Storage.BlockDevice
open Storage.ObjectStore
open Storage.IndexedDb
open Storage.WebStorage

// =========================================================================
// Types
// =========================================================================

type StorageEngine = {
    BaseDir: string
    BlobStore: BlockBlobStore option
    NowMs: unit -> int64
    mutable Databases: Map<string, Database>        // "origin/dbname" → open database
    mutable LocalStores: Map<string, LocalStorage>   // origin → localStorage
    mutable CookieJar: CookieJar
    mutable Preferences: Preferences
    mutable History: HistoryStore                    // browsing history
    mutable Bookmarks: BookmarkStore                 // bookmarks
    QuotaPerOrigin: int64                            // Default: 50 MB
}

let private defaultNowMs () : int64 =
#if !RBT
    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
#else
    0L
#endif

let private tryParseInt32 (s: string) : int option =
    Storage.StorageKey.tryParseInt32 s

// =========================================================================
// Pure-F# encoding / parsing helpers (shared by file & IBlockDevice paths)
// =========================================================================

[<Literal>]
let private CookiesBlobKey = "_cookies"
[<Literal>]
let private PrefsBlobKey = "_prefs"
[<Literal>]
let private HistoryBlobKey = "_history"
[<Literal>]
let private BookmarksBlobKey = "_bookmarks"

/// Hash an origin string to a filesystem/blob-safe identifier.
let private hashOrigin (origin: string) : string =
    let bytes = Storage.Sha256.hashUtf8 origin
    Storage.Sha256.toHexLower(bytes).Substring(0, 16)

let private localBlobKey (origin: string) : string =
    hashOrigin origin + "/_local"

let private splitLines (text: string) : string[] =
    if String.IsNullOrEmpty(text) then [||]
    else
        text.Split('\n')
        |> Array.map (fun l -> if l.EndsWith("\r") then l.Substring(0, l.Length - 1) else l)
        |> Array.filter (fun l -> l.Length > 0)

let private joinLines (lines: string[]) : string =
    String.concat "\n" lines

let private parseCookies (nowMs: int64) (lines: string[]) : CookieJar =
    let mutable jar = emptyCookieJar
    for line in lines do
        // Format: name|value|domain|path|expires|secure|httponly|samesite
        let parts = line.Split('|')
        if parts.Length >= 8 then
            let cookie : Cookie = {
                Name = parts.[0]
                Value = parts.[1]
                Domain = parts.[2]
                Path = parts.[3]
                Expires =
                    match Rbt.Stdlib.Calendar.tryParseIso8601 parts.[4] with
                    | Some ms -> Some ms
                    | None -> Rbt.Stdlib.Calendar.tryParseHttpDate parts.[4]
                MaxAge = None
                Secure = parts.[5] = "1"
                HttpOnly = parts.[6] = "1"
                SameSite =
                    match parts.[7] with
                    | "strict" -> Strict
                    | "none" -> NoneSS
                    | _ -> Lax
            }
            jar <- setCookie jar cookie
    expireStale jar nowMs

let private formatCookies (jar: CookieJar) : string[] =
    BPlusTree.toSeq jar.Tree
    |> Seq.map (fun (_, c) ->
        let expires =
            match c.Expires with
            | Some ms -> Rbt.Stdlib.Calendar.formatIso8601 ms
            | None -> ""
        let secure = if c.Secure then "1" else "0"
        let httpOnly = if c.HttpOnly then "1" else "0"
        let sameSite = match c.SameSite with Strict -> "strict" | NoneSS -> "none" | Lax -> "lax"
        sprintf "%s|%s|%s|%s|%s|%s|%s|%s" c.Name c.Value c.Domain c.Path expires secure httpOnly sameSite)
    |> Seq.toArray

let private parsePrefs (lines: string[]) : Preferences =
    let mutable p = emptyPreferences
    for line in lines do
        let eqIdx = line.IndexOf('=')
        if eqIdx > 0 then
            let key = line.Substring(0, eqIdx)
            let value = line.Substring(eqIdx + 1)
            p <- setPref p key value
    p

let private formatPrefs (prefs: Preferences) : string[] =
    BPlusTree.toSeq prefs.Tree
    |> Seq.map (fun (k, v) -> sprintf "%s=%s" k v)
    |> Seq.toArray

let private parseHistory (lines: string[]) : HistoryStore =
    let mutable h = emptyHistory
    for line in lines do
        // Format: timestamp\turl\ttitle
        let parts = line.Split('\t')
        if parts.Length >= 3 then
            match Rbt.Stdlib.Calendar.tryParseIso8601 parts.[0] with
            | Some ms ->
                let entry : HistoryEntry = { Url = parts.[1]; Title = parts.[2]; Timestamp = ms }
                h <- { h with Tree = BPlusTree.insert parts.[0] entry h.Tree }
            | None -> ()
    h

let private formatHistory (history: HistoryStore) : string[] =
    BPlusTree.toSeq history.Tree
    |> Seq.map (fun (_, e: HistoryEntry) ->
        sprintf "%s\t%s\t%s" (Rbt.Stdlib.Calendar.formatIso8601 e.Timestamp) e.Url e.Title)
    |> Seq.toArray

let private parseBookmarks (lines: string[]) : BookmarkStore =
    let mutable bm = emptyBookmarks
    for line in lines do
        // Format: folder|url|title|timestamp
        let parts = line.Split('|')
        if parts.Length >= 4 then
            match Rbt.Stdlib.Calendar.tryParseIso8601 parts.[3] with
            | Some ms ->
                let bookmark : Bookmark = {
                    Folder = parts.[0]; Url = parts.[1]; Title = parts.[2]; AddedAt = ms
                }
                bm <- { bm with Tree = BPlusTree.insert (sprintf "%s\t%s" parts.[0] parts.[1]) bookmark bm.Tree }
            | None -> ()
    bm

let private formatBookmarks (bookmarks: BookmarkStore) : string[] =
    BPlusTree.toSeq bookmarks.Tree
    |> Seq.map (fun (_, bm: Bookmark) ->
        sprintf "%s|%s|%s|%s" bm.Folder bm.Url bm.Title (Rbt.Stdlib.Calendar.formatIso8601 bm.AddedAt))
    |> Seq.toArray

/// Encode localStorage as UTF-16 code units (preserves newlines and unmatched surrogates).
let private encodeLocalStorage (store: LocalStorage) : byte[] =
    let pairs = BPlusTree.toSeq store.Tree |> Seq.toArray
    let mutable totalLen = 1
    for (k, v) in pairs do
        totalLen <- totalLen + 4 + k.Length * 2 + 4 + v.Length * 2
    let buf = Array.zeroCreate totalLen
    buf.[0] <- 0xffuy
    let mutable pos = 1
    let putStr (s: string) =
        let n = s.Length
        buf.[pos] <- byte (n &&& 0xFF)
        buf.[pos + 1] <- byte ((n >>> 8) &&& 0xFF)
        buf.[pos + 2] <- byte ((n >>> 16) &&& 0xFF)
        buf.[pos + 3] <- byte ((n >>> 24) &&& 0xFF)
        pos <- pos + 4
        for i in 0 .. n - 1 do
            let ch = int s.[i]
            buf.[pos] <- byte (ch &&& 0xFF)
            buf.[pos + 1] <- byte ((ch >>> 8) &&& 0xFF)
            pos <- pos + 2
    for (k, v) in pairs do
        putStr k
        putStr v
    buf

let private decodeLocalStorage (origin: string) (buf: byte[]) : LocalStorage =
    let mutable store = createLocalStorage origin
    if buf.Length > 0 && buf.[0] = 0xffuy then
        let mutable pos = 1
        let getStr () =
            if pos + 4 > buf.Length then
                failwith "Invalid localStorage string length"
            let n =
                int buf.[pos]
                ||| (int buf.[pos + 1] <<< 8)
                ||| (int buf.[pos + 2] <<< 16)
                ||| (int buf.[pos + 3] <<< 24)
            pos <- pos + 4
            if n < 0 || n > (buf.Length - pos) / 2 then
                failwith "Invalid localStorage string length"
            let chars = Array.zeroCreate<char> n
            for i in 0 .. n - 1 do
                let code = int buf.[pos] ||| (int buf.[pos + 1] <<< 8)
                chars.[i] <- char code
                pos <- pos + 2
            String(chars)
        while pos < buf.Length do
            let k = getStr ()
            store <- localSet store k (getStr ())
    elif buf.Length > 0 then
        // Legacy UTF-8 "keyLen:keyvalueLen:value" format
        let text = Storage.StorageKey.utf8Decode buf 0 buf.Length
        let mutable pos = 0
        let get () =
            let colon = text.IndexOf(':', pos)
            if colon < 0 then failwith "Missing localStorage field length"
            let numStr = text.Substring(pos, colon - pos)
            match tryParseInt32 numStr with
            | Some n when n >= 0 && n <= text.Length - colon - 1 ->
                pos <- colon + 1 + n
                text.Substring(colon + 1, n)
            | _ -> failwith "Invalid localStorage field length"
        while pos < text.Length do
            let k = get ()
            store <- localSet store k (get ())
            while pos < text.Length && (text.[pos] = '\r' || text.[pos] = '\n') do
                pos <- pos + 1
    store

let private readBlobLines (blobs: BlockBlobStore) (key: string) : string[] option =
    blobs.Read(key) |> Option.map (fun bytes -> splitLines (Storage.StorageKey.utf8Decode bytes 0 bytes.Length))

let private writeBlobLines (blobs: BlockBlobStore) (key: string) (lines: string[]) =
    blobs.Write(key, Storage.StorageKey.utf8Encode (joinLines lines))

let private dbToIdbLogState (db: IndexedDb.Database) : IdbLog.DbState =
    let stores =
        db.Stores
        |> Map.map (fun _ st ->
            let kp =
                match st.Def.KeyPath with
                | None -> IdbLog.NoPath
                | Some p -> IdbLog.PathOf p
            {
                IdbLog.StoreState.Def = {
                    IdbLog.StoreDef.Name = st.Def.Name
                    IdbLog.StoreDef.KeyPath = kp
                    IdbLog.StoreDef.AutoIncrement = st.Def.AutoIncrement
                }
                IdbLog.StoreState.Records = st.Tree
                // The legacy blob adapter persists primary records only, as in loadIdbFromBlob.
                IdbLog.StoreState.Indexes = Map.empty
                IdbLog.StoreState.NextKey = st.NextAutoKey
            })
    { IdbLog.DbState.Version = int64 db.Meta.Version; IdbLog.DbState.Stores = stores }

let private saveIdbToBlob (blobs: BlockBlobStore) (origin: string) (dbName: string) (db: IndexedDb.Database) =
    let key = IdbLog.blobKeyFor origin dbName
    let snap = IdbLog.encodeSnapshot dbName (dbToIdbLogState db)
    blobs.Write(key, snap)

let private loadIdbFromBlob (blobs: BlockBlobStore) (origin: string) (dbName: string) : IndexedDb.Database option =
    let key = IdbLog.blobKeyFor origin dbName
    match blobs.Read(key) with
    | None -> None
    | Some buf ->
        let (st, _) = IdbLog.replayBuffer dbName buf
        let stores =
            st.Stores
            |> Map.map (fun _ s ->
                let kp =
                    match s.Def.KeyPath with
                    | IdbLog.NoPath -> None
                    | IdbLog.PathOf p -> Some p
                    | IdbLog.PathsOf ps -> Some (String.concat "," ps)
                let def : ObjectStoreDef = {
                    Name = s.Def.Name
                    KeyPath = kp
                    AutoIncrement = s.Def.AutoIncrement
                }
                { Def = def; Tree = s.Records; Indexes = Map.empty; NextAutoKey = s.NextKey })
        let meta : DatabaseMeta = {
            Name = dbName
            Version = int st.Version
            ObjectStores = stores |> Map.map (fun _ s -> s.Def)
            Indexes = Map.empty
        }
        Some {
            Meta = meta
            Stores = stores
            StorageFile = None
            MetaPath = ""
            SaveOverride = Some (saveIdbToBlob blobs origin dbName)
        }

// =========================================================================
// Initialization
// =========================================================================

/// Initialize a storage engine backed strictly by an IBlockDevice with an explicit clock (zero System.IO).
let initWithDeviceAndClock (dev: IBlockDevice) (nowMs: unit -> int64) : StorageEngine =
    let blobs = BlockBlobStore(dev)

    let cookieJar =
        match readBlobLines blobs CookiesBlobKey with
        | Some lines -> (try parseCookies (nowMs ()) lines with _ -> emptyCookieJar)
        | None -> emptyCookieJar

    let prefs =
        match readBlobLines blobs PrefsBlobKey with
        | Some lines -> (try parsePrefs lines with _ -> emptyPreferences)
        | None -> emptyPreferences

    let history =
        match readBlobLines blobs HistoryBlobKey with
        | Some lines -> (try parseHistory lines with _ -> emptyHistory)
        | None -> emptyHistory

    let bookmarks =
        match readBlobLines blobs BookmarksBlobKey with
        | Some lines -> (try parseBookmarks lines with _ -> emptyBookmarks)
        | None -> emptyBookmarks

    {
        BaseDir = ""
        BlobStore = Some blobs
        NowMs = nowMs
        Databases = Map.empty
        LocalStores = Map.empty
        CookieJar = cookieJar
        Preferences = prefs
        History = history
        Bookmarks = bookmarks
        QuotaPerOrigin = 50L * 1024L * 1024L
    }

/// Initialize a storage engine backed strictly by an IBlockDevice (zero System.IO).
let initWithDevice (dev: IBlockDevice) : StorageEngine =
    initWithDeviceAndClock dev defaultNowMs

#if !RBT
/// The profile's storage directory: BROWSER_STORAGE_DIR when set, else
/// ~/.local/share/browser-browser/storage. Everything a profile keeps on disk lives under it.
let baseDirectory () =
    match Environment.GetEnvironmentVariable "BROWSER_STORAGE_DIR" with
    | dir when not (String.IsNullOrWhiteSpace dir) -> Path.GetFullPath dir
    | _ ->
        let home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        Path.Combine(home, ".local", "share", "browser-browser", "storage")

let private defaultBaseDir () = baseDirectory ()

let private ensureDir (dir: string) =
    if not (Directory.Exists(dir)) then
        Directory.CreateDirectory(dir) |> ignore

/// Initialize the storage engine.
let init () : StorageEngine =
    let baseDir = defaultBaseDir()
    ensureDir baseDir

    let cookieJar =
        let cookiePath = Path.Combine(baseDir, "_cookies.dat")
        if File.Exists(cookiePath) then
            try parseCookies (defaultNowMs ()) (File.ReadAllLines(cookiePath))
            with _ -> emptyCookieJar
        else emptyCookieJar

    let prefs =
        let prefsPath = Path.Combine(baseDir, "_prefs.dat")
        if File.Exists(prefsPath) then
            try parsePrefs (File.ReadAllLines(prefsPath))
            with _ -> emptyPreferences
        else emptyPreferences

    let history =
        let histPath = Path.Combine(baseDir, "_history.dat")
        if File.Exists(histPath) then
            try parseHistory (File.ReadAllLines(histPath))
            with _ -> emptyHistory
        else emptyHistory

    let bookmarks =
        let bmPath = Path.Combine(baseDir, "_bookmarks.dat")
        if File.Exists(bmPath) then
            try parseBookmarks (File.ReadAllLines(bmPath))
            with _ -> emptyBookmarks
        else emptyBookmarks

    {
        BaseDir = baseDir
        BlobStore = None
        NowMs = defaultNowMs
        Databases = Map.empty
        LocalStores = Map.empty
        CookieJar = cookieJar
        Preferences = prefs
        History = history
        Bookmarks = bookmarks
        QuotaPerOrigin = 50L * 1024L * 1024L
    }

/// Initialize a storage engine with a custom base directory (for testing).
let initWithDir (baseDir: string) : StorageEngine =
    ensureDir baseDir
    {
        BaseDir = baseDir
        BlobStore = None
        NowMs = defaultNowMs
        Databases = Map.empty
        LocalStores = Map.empty
        CookieJar = emptyCookieJar
        Preferences = emptyPreferences
        History = emptyHistory
        Bookmarks = emptyBookmarks
        QuotaPerOrigin = 50L * 1024L * 1024L
    }
#endif

// =========================================================================
// Persistence helpers
// =========================================================================

let private saveCookies (engine: StorageEngine) =
    let lines = formatCookies engine.CookieJar
    match engine.BlobStore with
    | Some blobs -> writeBlobLines blobs CookiesBlobKey lines
    | None ->
#if !RBT
        let cookiePath = Path.Combine(engine.BaseDir, "_cookies.dat")
        ensureDir engine.BaseDir
        File.WriteAllLines(cookiePath, lines)
#else
        failwith "StorageEngine: no BlobStore configured"
#endif

let private savePreferences (engine: StorageEngine) =
    let lines = formatPrefs engine.Preferences
    match engine.BlobStore with
    | Some blobs -> writeBlobLines blobs PrefsBlobKey lines
    | None ->
#if !RBT
        let prefsPath = Path.Combine(engine.BaseDir, "_prefs.dat")
        ensureDir engine.BaseDir
        File.WriteAllLines(prefsPath, lines)
#else
        failwith "StorageEngine: no BlobStore configured"
#endif

let private saveHistory (engine: StorageEngine) =
    let lines = formatHistory engine.History
    match engine.BlobStore with
    | Some blobs -> writeBlobLines blobs HistoryBlobKey lines
    | None ->
#if !RBT
        let histPath = Path.Combine(engine.BaseDir, "_history.dat")
        ensureDir engine.BaseDir
        File.WriteAllLines(histPath, lines)
#else
        failwith "StorageEngine: no BlobStore configured"
#endif

let private saveBookmarks (engine: StorageEngine) =
    let lines = formatBookmarks engine.Bookmarks
    match engine.BlobStore with
    | Some blobs -> writeBlobLines blobs BookmarksBlobKey lines
    | None ->
#if !RBT
        let bmPath = Path.Combine(engine.BaseDir, "_bookmarks.dat")
        ensureDir engine.BaseDir
        File.WriteAllLines(bmPath, lines)
#else
        failwith "StorageEngine: no BlobStore configured"
#endif

let private saveLocalStorage (engine: StorageEngine) (origin: string) (store: LocalStorage) =
    match engine.BlobStore with
    | Some blobs ->
        blobs.Write(localBlobKey origin, encodeLocalStorage store)
    | None ->
#if !RBT
        let dir = Path.Combine(engine.BaseDir, hashOrigin origin)
        ensureDir dir
        let path = Path.Combine(dir, "_localstorage.dat")
        let temporary = Path.Combine(dir, Path.GetRandomFileName())
        let bytes = encodeLocalStorage store
        try
            File.WriteAllBytes(temporary, bytes)
            File.Move(temporary, path, true)
        finally
            if File.Exists temporary then File.Delete temporary
#else
        failwith "StorageEngine: no BlobStore configured"
#endif

let private loadLocalStorage (engine: StorageEngine) (origin: string) : LocalStorage =
    match engine.BlobStore with
    | Some blobs ->
        match blobs.Read(localBlobKey origin) with
        | Some bytes -> decodeLocalStorage origin bytes
        | None -> createLocalStorage origin
    | None ->
#if !RBT
        let path = Path.Combine(engine.BaseDir, hashOrigin origin, "_localstorage.dat")
        if File.Exists path then
            decodeLocalStorage origin (File.ReadAllBytes path)
        else
            createLocalStorage origin
#else
        createLocalStorage origin
#endif

// =========================================================================
// Public API
// =========================================================================

/// Get or create localStorage for an origin.
let getLocalStorage (engine: StorageEngine) (origin: string) : LocalStorage =
    match Map.tryFind origin engine.LocalStores with
    | Some store -> store
    | None ->
        let store = loadLocalStorage engine origin
        engine.LocalStores <- Map.add origin store engine.LocalStores
        store

/// Update localStorage for an origin and persist.
let setLocalStorage (engine: StorageEngine) (origin: string) (store: LocalStorage) =
    saveLocalStorage engine origin store
    engine.LocalStores <- Map.add origin store engine.LocalStores

/// Get the cookie jar.
let getCookieJar (engine: StorageEngine) : CookieJar =
    engine.CookieJar

/// Update the cookie jar and persist.
let setCookieJar (engine: StorageEngine) (jar: CookieJar) =
    engine.CookieJar <- jar
    saveCookies engine

/// Get preferences.
let getPreferences (engine: StorageEngine) : Preferences =
    engine.Preferences

/// Update preferences and persist.
let setPreferences (engine: StorageEngine) (prefs: Preferences) =
    engine.Preferences <- prefs
    savePreferences engine

/// Add a history entry and persist.
let addHistoryEntry (engine: StorageEngine) (url: string) (title: string) =
    engine.History <- addHistoryAt engine.History (engine.NowMs ()) url title
    saveHistory engine

/// Get the N most recent history entries (newest first).
let getRecentHistory (engine: StorageEngine) (count: int) : HistoryEntry list =
    recentHistory engine.History count

/// Clear all history and persist.
let clearBrowsingHistory (engine: StorageEngine) =
    engine.History <- emptyHistory
    saveHistory engine

/// Add a bookmark and persist.
let addBookmarkEntry (engine: StorageEngine) (url: string) (title: string) (folder: string) =
    engine.Bookmarks <- addBookmarkAt engine.Bookmarks (engine.NowMs ()) url title folder
    saveBookmarks engine

/// Remove a bookmark and persist.
let removeBookmarkEntry (engine: StorageEngine) (url: string) (folder: string) =
    engine.Bookmarks <- removeBookmark engine.Bookmarks url folder
    saveBookmarks engine

/// Check if a URL is bookmarked.
let isUrlBookmarked (engine: StorageEngine) (url: string) : bool =
    isBookmarked engine.Bookmarks url

/// Get all bookmarks in a folder.
let getBookmarkEntries (engine: StorageEngine) (folder: string) : Bookmark list =
    getBookmarks engine.Bookmarks folder

/// Get all bookmarks.
let getAllBookmarks (engine: StorageEngine) : Bookmark list =
    allBookmarks engine.Bookmarks

/// Open or create an IndexedDB database.
let openIndexedDb (engine: StorageEngine) (origin: string) (name: string) (version: int) : Result<Database * bool, string> =
    let dbKey = sprintf "%s/%s" origin name
    match Map.tryFind dbKey engine.Databases with
    | Some db ->
        if db.Meta.Version = version then
            Ok (db, false)
        elif version > db.Meta.Version then
            Ok (db, true)
        else
            Error (sprintf "Cannot downgrade database from version %d to %d" db.Meta.Version version)
    | None ->
        match engine.BlobStore with
        | Some blobs ->
            match loadIdbFromBlob blobs origin name with
            | Some db ->
                engine.Databases <- Map.add dbKey db engine.Databases
                if db.Meta.Version = version then
                    Ok (db, false)
                elif version > db.Meta.Version then
                    Ok (db, true)
                else
                    Error (sprintf "Cannot downgrade database from version %d to %d" db.Meta.Version version)
            | None ->
                let db = IndexedDb.createCustomDatabase name version (saveIdbToBlob blobs origin name)
                engine.Databases <- Map.add dbKey db engine.Databases
                Ok (db, true)
        | None ->
#if !RBT
            let originDir = hashOrigin origin
            match IndexedDb.loadDatabase engine.BaseDir originDir name with
            | Some db ->
                engine.Databases <- Map.add dbKey db engine.Databases
                if db.Meta.Version = version then
                    Ok (db, false)
                elif version > db.Meta.Version then
                    Ok (db, true)
                else
                    Error (sprintf "Cannot downgrade database from version %d to %d" db.Meta.Version version)
            | None ->
                let db = IndexedDb.createDatabase engine.BaseDir originDir name version
                engine.Databases <- Map.add dbKey db engine.Databases
                Ok (db, true)
#else
            Error "StorageEngine: no BlobStore configured"
#endif

/// Close a database.
let closeDatabase (engine: StorageEngine) (origin: string) (name: string) =
    let dbKey = sprintf "%s/%s" origin name
    match Map.tryFind dbKey engine.Databases with
    | Some db ->
        IndexedDb.saveDatabase db
        match db.StorageFile with
        | Some sf -> StoragePage.closeFile sf
        | None -> ()
        engine.Databases <- Map.remove dbKey engine.Databases
    | None -> ()

/// Delete a database.
let deleteDatabase (engine: StorageEngine) (origin: string) (name: string) : Result<unit, string> =
    closeDatabase engine origin name
    match engine.BlobStore with
    | Some blobs ->
        try
            IdbLog.deleteOnBlob blobs origin name
            Ok ()
        with ex ->
            Error ex.Message
    | None ->
#if !RBT
        let originDir = hashOrigin origin
        let dir = Path.Combine(engine.BaseDir, originDir)
        try
            let dbPath = Path.Combine(dir, name + ".db")
            let metaPath = Path.Combine(dir, name + ".meta")
            let walPath = Path.Combine(dir, name + ".db.wal")
            if File.Exists(dbPath) then File.Delete(dbPath)
            if File.Exists(metaPath) then File.Delete(metaPath)
            if File.Exists(walPath) then File.Delete(walPath)
            Ok ()
        with ex ->
            Error ex.Message
#else
        Error "StorageEngine: no BlobStore configured"
#endif

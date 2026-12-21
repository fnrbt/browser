/// Top-level storage engine: initialization, per-origin isolation, quota enforcement.
module Storage.StorageEngine

open System
open System.IO
open Storage.IndexedDb
open Storage.WebStorage

// =========================================================================
// Types
// =========================================================================

type StorageEngine = {
    BaseDir: string
    mutable Databases: Map<string, Database>        // "origin/dbname" → open database
    mutable LocalStores: Map<string, LocalStorage>   // origin → localStorage
    mutable CookieJar: CookieJar
    mutable Preferences: Preferences
    mutable History: HistoryStore                    // browsing history
    mutable Bookmarks: BookmarkStore                 // bookmarks
    QuotaPerOrigin: int64                            // Default: 50 MB
}

// =========================================================================
// Initialization
// =========================================================================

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

/// Hash an origin string to a filesystem-safe directory name.
let private hashOrigin (origin: string) : string =
    use sha = Security.Cryptography.SHA256.Create()
    let bytes = sha.ComputeHash(Text.Encoding.UTF8.GetBytes(origin))
    let sb = Text.StringBuilder(16)
    for i in 0 .. 7 do
        sb.AppendFormat("{0:x2}", bytes.[i]) |> ignore
    sb.ToString()

/// Initialize the storage engine.
let init () : StorageEngine =
    let baseDir = defaultBaseDir()
    ensureDir baseDir

    // Load persistent cookie jar
    let cookieJar =
        let cookiePath = Path.Combine(baseDir, "_cookies.dat")
        if File.Exists(cookiePath) then
            try
                let lines = File.ReadAllLines(cookiePath)
                let mutable jar = emptyCookieJar
                let mutable i = 0
                while i < lines.Length do
                    // Format: name|value|domain|path|expires|secure|httponly|samesite
                    let parts = lines.[i].Split('|')
                    if parts.Length >= 8 then
                        let cookie : Cookie = {
                            Name = parts.[0]
                            Value = parts.[1]
                            Domain = parts.[2]
                            Path = parts.[3]
                            Expires =
                                match Rbt.Stdlib.Calendar.tryParseIso8601 parts.[4] with
                                | Some ms -> Some (DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime)
                                | None ->
                                    match Rbt.Stdlib.Calendar.tryParseHttpDate parts.[4] with
                                    | Some ms -> Some (DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime)
                                    | None -> None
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
                    i <- i + 1
                expireStale jar DateTime.UtcNow
            with _ -> emptyCookieJar
        else emptyCookieJar

    // Load preferences
    let prefs =
        let prefsPath = Path.Combine(baseDir, "_prefs.dat")
        if File.Exists(prefsPath) then
            try
                let lines = File.ReadAllLines(prefsPath)
                let mutable p = emptyPreferences
                for line in lines do
                    let eqIdx = line.IndexOf('=')
                    if eqIdx > 0 then
                        let key = line.Substring(0, eqIdx)
                        let value = line.Substring(eqIdx + 1)
                        p <- setPref p key value
                p
            with _ -> emptyPreferences
        else emptyPreferences

    // Load browsing history
    let history =
        let histPath = Path.Combine(baseDir, "_history.dat")
        if File.Exists(histPath) then
            try
                let lines = File.ReadAllLines(histPath)
                let mutable h = emptyHistory
                for line in lines do
                    // Format: timestamp\turl\ttitle
                    let parts = line.Split('\t')
                    if parts.Length >= 3 then
                        match Rbt.Stdlib.Calendar.tryParseIso8601 parts.[0] with
                        | Some ms ->
                            let ts = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
                            let entry : HistoryEntry = { Url = parts.[1]; Title = parts.[2]; Timestamp = ts }
                            h <- { h with Tree = BPlusTree.insert parts.[0] entry h.Tree }
                        | None -> ()
                h
            with _ -> emptyHistory
        else emptyHistory

    // Load bookmarks
    let bookmarks =
        let bmPath = Path.Combine(baseDir, "_bookmarks.dat")
        if File.Exists(bmPath) then
            try
                let lines = File.ReadAllLines(bmPath)
                let mutable bm = emptyBookmarks
                for line in lines do
                    // Format: folder|url|title|timestamp
                    let parts = line.Split('|')
                    if parts.Length >= 4 then
                        match Rbt.Stdlib.Calendar.tryParseIso8601 parts.[3] with
                        | Some ms ->
                            let ts = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
                            let bookmark : Bookmark = {
                                Folder = parts.[0]; Url = parts.[1]; Title = parts.[2]; AddedAt = ts
                            }
                            bm <- { bm with Tree = BPlusTree.insert (sprintf "%s\t%s" parts.[0] parts.[1]) bookmark bm.Tree }
                        | None -> ()
                bm
            with _ -> emptyBookmarks
        else emptyBookmarks

    {
        BaseDir = baseDir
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
        Databases = Map.empty
        LocalStores = Map.empty
        CookieJar = emptyCookieJar
        Preferences = emptyPreferences
        History = emptyHistory
        Bookmarks = emptyBookmarks
        QuotaPerOrigin = 50L * 1024L * 1024L
    }

// =========================================================================
// Persistence helpers
// =========================================================================

/// Save cookies to disk.
let private saveCookies (engine: StorageEngine) =
    let cookiePath = Path.Combine(engine.BaseDir, "_cookies.dat")
    ensureDir engine.BaseDir
    let lines =
        BPlusTree.toSeq engine.CookieJar.Tree
        |> Seq.map (fun (_, c) ->
            let expires =
                match c.Expires with
                | Some dt -> Rbt.Stdlib.Calendar.formatIso8601 (DateTimeOffset(dt.ToUniversalTime()).ToUnixTimeMilliseconds())
                | None -> ""
            let secure = if c.Secure then "1" else "0"
            let httpOnly = if c.HttpOnly then "1" else "0"
            let sameSite = match c.SameSite with Strict -> "strict" | NoneSS -> "none" | Lax -> "lax"
            sprintf "%s|%s|%s|%s|%s|%s|%s|%s" c.Name c.Value c.Domain c.Path expires secure httpOnly sameSite)
        |> Seq.toArray
    File.WriteAllLines(cookiePath, lines)

/// Save preferences to disk.
let private savePreferences (engine: StorageEngine) =
    let prefsPath = Path.Combine(engine.BaseDir, "_prefs.dat")
    ensureDir engine.BaseDir
    let lines =
        BPlusTree.toSeq engine.Preferences.Tree
        |> Seq.map (fun (k, v) -> sprintf "%s=%s" k v)
        |> Seq.toArray
    File.WriteAllLines(prefsPath, lines)

/// Save browsing history to disk.
let private saveHistory (engine: StorageEngine) =
    let histPath = Path.Combine(engine.BaseDir, "_history.dat")
    ensureDir engine.BaseDir
    let lines =
        BPlusTree.toSeq engine.History.Tree
        |> Seq.map (fun (_, e: HistoryEntry) ->
            sprintf "%s\t%s\t%s" (Rbt.Stdlib.Calendar.formatIso8601 (DateTimeOffset(e.Timestamp.ToUniversalTime()).ToUnixTimeMilliseconds())) e.Url e.Title)
        |> Seq.toArray
    File.WriteAllLines(histPath, lines)

/// Save bookmarks to disk.
let private saveBookmarks (engine: StorageEngine) =
    let bmPath = Path.Combine(engine.BaseDir, "_bookmarks.dat")
    ensureDir engine.BaseDir
    let lines =
        BPlusTree.toSeq engine.Bookmarks.Tree
        |> Seq.map (fun (_, bm: Bookmark) ->
            // folder|url|title|timestamp
            sprintf "%s|%s|%s|%s" bm.Folder bm.Url bm.Title (Rbt.Stdlib.Calendar.formatIso8601 (DateTimeOffset(bm.AddedAt.ToUniversalTime()).ToUnixTimeMilliseconds())))
        |> Seq.toArray
    File.WriteAllLines(bmPath, lines)

/// DOMStrings can contain newlines and unmatched surrogates. Store their UTF-16 code
/// units directly, not through a line reader or a Unicode scalar encoder.
let private saveLocalStorage (engine: StorageEngine) (origin: string) (store: LocalStorage) =
    let dir = Path.Combine(engine.BaseDir, hashOrigin origin)
    ensureDir dir
    let path = Path.Combine(dir, "_localstorage.dat")
    let temporary = Path.Combine(dir, Path.GetRandomFileName())
    let write () =
        use file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)
        use writer = new BinaryWriter(file)
        let put (s: string) =
            writer.Write(s.Length)
            file.Write(Runtime.InteropServices.MemoryMarshal.AsBytes(s.AsSpan()))
        writer.Write(0xffuy)
        for k, v in BPlusTree.toSeq store.Tree do
            put k
            put v
    try
        write ()
        File.Move(temporary, path, true)
    finally
        File.Delete temporary

let private loadLocalStorage (engine: StorageEngine) (origin: string) : LocalStorage =
    let path = Path.Combine(engine.BaseDir, hashOrigin origin, "_localstorage.dat")
    let mutable store = createLocalStorage origin
    if File.Exists path then
        use file = File.OpenRead path
        if file.ReadByte() = 0xff then
            use reader = new BinaryReader(file)
            let get () =
                let n = reader.ReadInt32()
                if n < 0 || int64 n > (file.Length - file.Position) / 2L then
                    raise (EndOfStreamException("Invalid localStorage string length"))
                String.Create(n, file, Buffers.SpanAction<char, FileStream>(fun chars source ->
                    source.ReadExactly(Runtime.InteropServices.MemoryMarshal.AsBytes(chars))))
            while file.Position < file.Length do
                let key = get ()
                store <- localSet store key (get ())
        else
            // Existing profiles used UTF-8 "keyLen:keyvalueLen:value" records.
            file.Position <- 0L
            use reader = new StreamReader(file)
            let text = reader.ReadToEnd()
            let mutable pos = 0
            let get () =
                let colon = text.IndexOf(':', pos)
                if colon < 0 then raise (InvalidDataException("Missing localStorage field length"))
                match Int32.TryParse(text.AsSpan(pos, colon - pos)) with
                | true, n when n >= 0 && n <= text.Length - colon - 1 ->
                    pos <- colon + 1 + n
                    text.Substring(colon + 1, n)
                | _ -> raise (InvalidDataException("Invalid localStorage field length"))
            while pos < text.Length do
                let key = get ()
                store <- localSet store key (get ())
                while pos < text.Length && (text.[pos] = '\r' || text.[pos] = '\n') do pos <- pos + 1
    store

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
    engine.History <- addHistory engine.History url title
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
    engine.Bookmarks <- addBookmark engine.Bookmarks url title folder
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
            // Upgrade needed
            Ok (db, true)
        else
            Error (sprintf "Cannot downgrade database from version %d to %d" db.Meta.Version version)
    | None ->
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
            let originDir = hashOrigin origin
            let db = IndexedDb.createDatabase engine.BaseDir originDir name version
            engine.Databases <- Map.add dbKey db engine.Databases
            Ok (db, true) // New database always needs upgrade

/// Close a database.
let closeDatabase (engine: StorageEngine) (origin: string) (name: string) =
    let dbKey = sprintf "%s/%s" origin name
    match Map.tryFind dbKey engine.Databases with
    | Some db ->
        // Save before closing
        IndexedDb.saveDatabase db
        match db.StorageFile with
        | Some sf -> StoragePage.closeFile sf
        | None -> ()
        engine.Databases <- Map.remove dbKey engine.Databases
    | None -> ()

/// Delete a database.
let deleteDatabase (engine: StorageEngine) (origin: string) (name: string) : Result<unit, string> =
    closeDatabase engine origin name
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

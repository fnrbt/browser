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
    QuotaPerOrigin: int64                            // Default: 50 MB
}

// =========================================================================
// Initialization
// =========================================================================

let private defaultBaseDir () =
    let home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
    Path.Combine(home, ".local", "share", "browser-browser", "storage")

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
                                match DateTime.TryParse(parts.[4]) with
                                | true, dt -> Some dt
                                | _ -> None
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

    {
        BaseDir = baseDir
        Databases = Map.empty
        LocalStores = Map.empty
        CookieJar = cookieJar
        Preferences = prefs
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
            let expires = match c.Expires with Some dt -> dt.ToString("o") | None -> ""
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

/// Save localStorage to disk.
let private saveLocalStorage (engine: StorageEngine) (origin: string) (store: LocalStorage) =
    let dir = Path.Combine(engine.BaseDir, hashOrigin origin)
    ensureDir dir
    let path = Path.Combine(dir, "_localstorage.dat")
    let lines =
        BPlusTree.toSeq store.Tree
        |> Seq.map (fun (k, v) ->
            // Encode key-value as length-prefixed pairs
            sprintf "%d:%s%d:%s" k.Length k v.Length v)
        |> Seq.toArray
    File.WriteAllLines(path, lines)

/// Load localStorage from disk.
let private loadLocalStorage (engine: StorageEngine) (origin: string) : LocalStorage =
    let dir = Path.Combine(engine.BaseDir, hashOrigin origin)
    let path = Path.Combine(dir, "_localstorage.dat")
    if File.Exists(path) then
        try
            let lines = File.ReadAllLines(path)
            let mutable store = createLocalStorage origin
            for line in lines do
                // Parse length-prefixed format: "keyLen:keyvalueLen:value"
                let colonIdx = line.IndexOf(':')
                if colonIdx > 0 then
                    match Int32.TryParse(line.Substring(0, colonIdx)) with
                    | true, keyLen ->
                        let keyStart = colonIdx + 1
                        if keyStart + keyLen <= line.Length then
                            let key = line.Substring(keyStart, keyLen)
                            let rest = line.Substring(keyStart + keyLen)
                            let colonIdx2 = rest.IndexOf(':')
                            if colonIdx2 > 0 then
                                match Int32.TryParse(rest.Substring(0, colonIdx2)) with
                                | true, _valLen ->
                                    let value = rest.Substring(colonIdx2 + 1)
                                    store <- localSet store key value
                                | _ -> ()
                    | _ -> ()
            store
        with _ -> createLocalStorage origin
    else createLocalStorage origin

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
    engine.LocalStores <- Map.add origin store engine.LocalStores
    saveLocalStorage engine origin store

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

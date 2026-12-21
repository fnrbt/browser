/// IndexedDB API: databases, transactions, cursors.
/// Full IndexedDB interface mapping onto immutable B+ tree storage.
module Storage.IndexedDb

open Storage.StorageKey
open Storage.BPlusTree
open Storage.ObjectStore

// =========================================================================
// Types
// =========================================================================

/// Database metadata (persisted)
type DatabaseMeta = {
    Name: string
    Version: int
    mutable ObjectStores: Map<string, ObjectStoreDef>
    mutable Indexes: Map<string, Map<string, IndexDef>>  // storeName → (indexName → IndexDef)
}

/// Open database handle
type Database = {
    mutable Meta: DatabaseMeta
    mutable Stores: Map<string, ObjectStoreState>
    StorageFile: StoragePage.StorageFile option
    MetaPath: string
    SaveOverride: (Database -> unit) option
}

/// Transaction mode
type TransactionMode = ReadOnly | ReadWrite | VersionChange

/// Transaction state
type Transaction = {
    Db: Database
    Mode: TransactionMode
    StoreNames: Set<string>
    /// Snapshot of stores at transaction start (MVCC)
    Snapshot: Map<string, ObjectStoreState>
    /// Accumulated writes (applied on commit)
    mutable Writes: Map<string, ObjectStoreState>
    mutable Committed: bool
    mutable Aborted: bool
}

/// Cursor source
type CursorSource =
    | StoreCursor of ObjectStoreState
    | IndexCursor of ObjectStoreState * string

/// Cursor for iterating results
type Cursor = {
    Source: CursorSource
    Range: KeyRange
    Direction: Direction
    mutable Current: (DbKey * StoredValue) option
    mutable Enumerator: System.Collections.Generic.IEnumerator<DbKey * StoredValue> option
}

// =========================================================================
// Database management
// =========================================================================

/// Create database metadata.
let private createDbMeta (name: string) (version: int) : DatabaseMeta = {
    Name = name
    Version = version
    ObjectStores = Map.empty
    Indexes = Map.empty
}

/// Create a database backed by a custom persistence callback (e.g., BlockBlobStore).
let createCustomDatabase (name: string) (version: int) (saveFn: Database -> unit) : Database =
    {
        Meta = createDbMeta name version
        Stores = Map.empty
        StorageFile = None
        MetaPath = ""
        SaveOverride = Some saveFn
    }

#if !RBT
/// Load a database from disk.
let loadDatabase (baseDir: string) (origin: string) (name: string) : Database option =
    let dir = System.IO.Path.Combine(baseDir, origin)
    let metaPath = System.IO.Path.Combine(dir, name + ".meta")
    let dbPath = System.IO.Path.Combine(dir, name + ".db")
    if System.IO.File.Exists(metaPath) then
        let pageMeta = StoragePage.readMeta metaPath
        let storageFile =
            if System.IO.File.Exists(dbPath) then Some (StoragePage.openFile dbPath)
            else None
        let stores =
            pageMeta.StoreNames
            |> List.map (fun storeName ->
                let tree =
                    match storageFile, Map.tryFind storeName pageMeta.RootPageIds with
                    | Some sf, Some rootPid when rootPid >= 0 ->
                        StoragePage.loadTree sf rootPid
                    | _ ->
                        BPlusTree.empty StorageKey.compare
                let autoKey =
                    Map.tryFind storeName pageMeta.AutoIncrementKeys
                    |> Option.defaultValue 1.0
                let storeDef : ObjectStoreDef = {
                    Name = storeName
                    KeyPath = Map.tryFind storeName pageMeta.KeyPaths
                    AutoIncrement = Map.tryFind storeName pageMeta.AutoIncrementFlags |> Option.defaultValue false
                }
                (storeName, { Def = storeDef; Tree = tree; Indexes = Map.empty; NextAutoKey = autoKey }))
            |> Map.ofList
        let meta = {
            Name = name
            Version = pageMeta.Version
            ObjectStores = stores |> Map.map (fun _ s -> s.Def)
            Indexes = Map.empty
        }
        Some { Meta = meta; Stores = stores; StorageFile = storageFile; MetaPath = metaPath; SaveOverride = None }
    else
        None

/// Create a new in-memory database.
let createDatabase (baseDir: string) (origin: string) (name: string) (version: int) : Database =
    let dir = System.IO.Path.Combine(baseDir, origin)
    let metaPath = System.IO.Path.Combine(dir, name + ".meta")
    {
        Meta = createDbMeta name version
        Stores = Map.empty
        StorageFile = None
        MetaPath = metaPath
        SaveOverride = None
    }
#endif

/// Save database state (delegates to SaveOverride for device-backed databases).
let saveDatabase (db: Database) =
    match db.SaveOverride with
    | Some saveFn -> saveFn db
    | None ->
#if !RBT
        let dir = System.IO.Path.GetDirectoryName(db.MetaPath)
        if dir <> null && dir <> "" && not (System.IO.Directory.Exists(dir)) then
            System.IO.Directory.CreateDirectory(dir) |> ignore
        let dbPath = System.IO.Path.Combine(dir, db.Meta.Name + ".db")
        let storageFile =
            match db.StorageFile with
            | Some sf -> sf
            | None -> StoragePage.openFile dbPath

        let mutable rootPageIds = Map.empty
        let mutable autoKeys = Map.empty

        for (storeName, store) in db.Stores |> Map.toSeq do
            if store.Tree.Count > 0 then
                let rootPid = StoragePage.persistTree storageFile None store.Tree
                rootPageIds <- Map.add storeName rootPid rootPageIds
            autoKeys <- Map.add storeName store.NextAutoKey autoKeys

        let keyPaths =
            db.Stores |> Map.toSeq
            |> Seq.choose (fun (name, store) -> store.Def.KeyPath |> Option.map (fun kp -> name, kp))
            |> Map.ofSeq
        let autoIncFlags =
            db.Stores |> Map.toSeq
            |> Seq.filter (fun (_, store) -> store.Def.AutoIncrement)
            |> Seq.map (fun (name, _) -> name, true)
            |> Map.ofSeq
        let pageMeta : StoragePage.DbMeta = {
            Version = db.Meta.Version
            StoreNames = db.Stores |> Map.toList |> List.map fst
            RootPageIds = rootPageIds
            AutoIncrementKeys = autoKeys
            KeyPaths = keyPaths
            AutoIncrementFlags = autoIncFlags
        }
        StoragePage.writeMeta db.MetaPath pageMeta
#else
        failwith "IndexedDb.saveDatabase: no persistence backend configured"
#endif

// =========================================================================
// Schema operations (only during VersionChange transactions)
// =========================================================================

/// Create an object store. Only valid during VersionChange transactions.
let createObjectStore (tx: Transaction) (name: string) (keyPath: string option) (autoIncrement: bool) : Result<unit, string> =
    if tx.Mode <> VersionChange then
        Error "createObjectStore requires a versionchange transaction"
    elif tx.Aborted then
        Error "Transaction has been aborted"
    elif Map.containsKey name tx.Writes then
        Error (sprintf "Object store '%s' already exists" name)
    else
        let def : ObjectStoreDef = { Name = name; KeyPath = keyPath; AutoIncrement = autoIncrement }
        let store = ObjectStore.createStore def
        tx.Writes <- Map.add name store tx.Writes
        // Update database metadata
        tx.Db.Meta <- { tx.Db.Meta with ObjectStores = Map.add name def tx.Db.Meta.ObjectStores }
        Ok ()

/// Delete an object store. Only valid during VersionChange transactions.
let deleteObjectStore (tx: Transaction) (name: string) : Result<unit, string> =
    if tx.Mode <> VersionChange then
        Error "deleteObjectStore requires a versionchange transaction"
    elif tx.Aborted then
        Error "Transaction has been aborted"
    else
        tx.Writes <- Map.remove name tx.Writes
        tx.Db.Meta <- {
            tx.Db.Meta with
                ObjectStores = Map.remove name tx.Db.Meta.ObjectStores
                Indexes = Map.remove name tx.Db.Meta.Indexes
        }
        Ok ()

/// Create an index on an object store. Only valid during VersionChange transactions.
let createIndex (tx: Transaction) (storeName: string) (indexName: string) (keyPath: string) (unique: bool) (multiEntry: bool) : Result<unit, string> =
    if tx.Mode <> VersionChange then
        Error "createIndex requires a versionchange transaction"
    elif tx.Aborted then
        Error "Transaction has been aborted"
    else
        let store =
            match Map.tryFind storeName tx.Writes with
            | Some s -> s
            | None ->
                match Map.tryFind storeName tx.Snapshot with
                | Some s -> s
                | None -> ObjectStore.createStore { Name = storeName; KeyPath = None; AutoIncrement = false }
        let indexDef : IndexDef = { Name = indexName; KeyPath = keyPath; Unique = unique; MultiEntry = multiEntry }
        let newStore = ObjectStore.createIndex store indexDef
        tx.Writes <- Map.add storeName newStore tx.Writes
        // Update index metadata
        let storeIndexes =
            Map.tryFind storeName tx.Db.Meta.Indexes
            |> Option.defaultValue Map.empty
            |> Map.add indexName indexDef
        tx.Db.Meta <- { tx.Db.Meta with Indexes = Map.add storeName storeIndexes tx.Db.Meta.Indexes }
        Ok ()

// =========================================================================
// Transactions
// =========================================================================

/// Start a new transaction.
let startTransaction (db: Database) (storeNames: string list) (mode: TransactionMode) : Transaction =
    let snapshot =
        storeNames
        |> List.choose (fun name ->
            match Map.tryFind name db.Stores with
            | Some store -> Some (name, store)
            | None -> None)
        |> Map.ofList
    {
        Db = db
        Mode = mode
        StoreNames = Set.ofList storeNames
        Snapshot = snapshot
        Writes = snapshot  // Start with snapshot as base
        Committed = false
        Aborted = false
    }

/// Public store lookup for key extraction (returns Some store or None).
let getStore' (tx: Transaction) (storeName: string) : ObjectStoreState option =
    match Map.tryFind storeName tx.Writes with
    | Some store -> Some store
    | None ->
        match Map.tryFind storeName tx.Snapshot with
        | Some store -> Some store
        | None -> None

/// Get the working copy of a store in a transaction.
let private getStore (tx: Transaction) (storeName: string) : Result<ObjectStoreState, string> =
    if tx.Committed then Error "Transaction already committed"
    elif tx.Aborted then Error "Transaction has been aborted"
    elif not (Set.contains storeName tx.StoreNames) && tx.Mode <> VersionChange then
        Error (sprintf "Store '%s' not in transaction scope" storeName)
    else
        match Map.tryFind storeName tx.Writes with
        | Some store -> Ok store
        | None ->
            match Map.tryFind storeName tx.Snapshot with
            | Some store -> Ok store
            | None -> Error (sprintf "Object store '%s' not found" storeName)

/// Put a record (insert or update).
let put (tx: Transaction) (storeName: string) (key: DbKey option) (value: StoredValue) : Result<DbKey, string> =
    if tx.Mode = ReadOnly then Error "Cannot write in a readonly transaction"
    else
        match getStore tx storeName with
        | Error e -> Error e
        | Ok store ->
            // Determine the key
            let actualKey =
                match key with
                | Some k -> Ok k
                | None ->
                    // Try key path extraction
                    match store.Def.KeyPath with
                    | Some kp ->
                        match ObjectStore.extractKeyPath kp value with
                        | Some k -> Ok k
                        | None ->
                            if store.Def.AutoIncrement then
                                Ok (NumberKey store.NextAutoKey)
                            else
                                Error "No key provided and could not extract from value"
                    | None ->
                        if store.Def.AutoIncrement then
                            Ok (NumberKey store.NextAutoKey)
                        else
                            Error "No key provided and no key path defined"
            match actualKey with
            | Error e -> Error e
            | Ok k ->
                match ObjectStore.insertRecord store k value with
                | Error e -> Error e
                | Ok newStore ->
                    tx.Writes <- Map.add storeName newStore tx.Writes
                    Ok k

/// Get a record by primary key.
let get (tx: Transaction) (storeName: string) (key: DbKey) : Result<StoredValue option, string> =
    match getStore tx storeName with
    | Error e -> Error e
    | Ok store -> Ok (ObjectStore.getRecord store key)

/// Delete a record by primary key.
let delete (tx: Transaction) (storeName: string) (key: DbKey) : Result<unit, string> =
    if tx.Mode = ReadOnly then Error "Cannot write in a readonly transaction"
    else
        match getStore tx storeName with
        | Error e -> Error e
        | Ok store ->
            let newStore = ObjectStore.deleteRecord store key
            tx.Writes <- Map.add storeName newStore tx.Writes
            Ok ()

/// Get all records matching a range.
let getAll (tx: Transaction) (storeName: string) (range: KeyRange option) (count: int option) : Result<(DbKey * StoredValue) list, string> =
    match getStore tx storeName with
    | Error e -> Error e
    | Ok store ->
        let r = range |> Option.defaultValue All
        let results =
            ObjectStore.scanRange store r Forward
            |> (match count with Some c -> Seq.truncate c | None -> id)
            |> Seq.toList
        Ok results

/// Get all keys matching a range.
let getAllKeys (tx: Transaction) (storeName: string) (range: KeyRange option) (count: int option) : Result<DbKey list, string> =
    match getAll tx storeName range count with
    | Error e -> Error e
    | Ok results -> Ok (results |> List.map fst)

/// Count records matching a range.
let count (tx: Transaction) (storeName: string) (range: KeyRange option) : Result<int, string> =
    match getStore tx storeName with
    | Error e -> Error e
    | Ok store ->
        let r = range |> Option.defaultValue All
        let n =
            ObjectStore.scanRange store r Forward
            |> Seq.length
        Ok n

/// Clear all records from a store.
let clear (tx: Transaction) (storeName: string) : Result<unit, string> =
    if tx.Mode = ReadOnly then Error "Cannot write in a readonly transaction"
    else
        match getStore tx storeName with
        | Error e -> Error e
        | Ok store ->
            let cleared = { store with Tree = BPlusTree.empty StorageKey.compare }
            tx.Writes <- Map.add storeName cleared tx.Writes
            Ok ()

// =========================================================================
// Cursors
// =========================================================================

/// Open a cursor on a store.
let openCursor (tx: Transaction) (storeName: string) (range: KeyRange) (direction: Direction) : Result<Cursor, string> =
    match getStore tx storeName with
    | Error e -> Error e
    | Ok store ->
        let pairs = ObjectStore.scanRange store range direction
        let enumerator = pairs.GetEnumerator()
        let current =
            if enumerator.MoveNext() then Some enumerator.Current
            else None
        Ok {
            Source = StoreCursor store
            Range = range
            Direction = direction
            Current = current
            Enumerator = Some enumerator
        }

/// Open a cursor on an index.
let openIndexCursor (tx: Transaction) (storeName: string) (indexName: string) (range: KeyRange) (direction: Direction) : Result<Cursor, string> =
    match getStore tx storeName with
    | Error e -> Error e
    | Ok store ->
        let pairs = ObjectStore.scanIndex store indexName range direction
        let enumerator = pairs.GetEnumerator()
        let current =
            if enumerator.MoveNext() then Some enumerator.Current
            else None
        Ok {
            Source = IndexCursor(store, indexName)
            Range = range
            Direction = direction
            Current = current
            Enumerator = Some enumerator
        }

/// Advance the cursor to the next position.
let cursorContinue (cursor: Cursor) : Result<(DbKey * StoredValue) option, string> =
    match cursor.Enumerator with
    | None ->
        cursor.Current <- None
        Ok None
    | Some enum ->
        if enum.MoveNext() then
            cursor.Current <- Some enum.Current
            Ok cursor.Current
        else
            cursor.Current <- None
            cursor.Enumerator <- None
            Ok None

// =========================================================================
// Commit / Abort
// =========================================================================

/// Commit a transaction: apply all writes to the live database.
let commit (tx: Transaction) : Result<unit, string> =
    if tx.Committed then Error "Transaction already committed"
    elif tx.Aborted then Error "Transaction has been aborted"
    else
        // Apply writes to the live database stores
        for (storeName, store) in tx.Writes |> Map.toSeq do
            tx.Db.Stores <- Map.add storeName store tx.Db.Stores
        tx.Committed <- true
        // Persist to disk
        saveDatabase tx.Db
        Ok ()

/// Abort a transaction: discard all writes.
let abort (tx: Transaction) =
    tx.Aborted <- true
    tx.Writes <- Map.empty

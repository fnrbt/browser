/// Object stores and indexes built on B+ trees.
/// Maps IndexedDB's object store/index concepts onto immutable trees.
module Storage.ObjectStore

open Storage.StorageKey
open Storage.BPlusTree

// =========================================================================
// Types
// =========================================================================

/// Stored value: serialized as JSON bytes
type StoredValue = byte array

/// Object store definition (persisted in database metadata)
type ObjectStoreDef = {
    Name: string
    KeyPath: string option          // e.g., "id" or "address.zip" (dotted path)
    AutoIncrement: bool
}

/// Index definition
type IndexDef = {
    Name: string
    KeyPath: string                 // Property path to index
    Unique: bool
    MultiEntry: bool               // Array values create multiple index entries
}

/// Cursor direction
type Direction = Forward | Reverse

/// Live index state
type IndexState = {
    Def: IndexDef
    /// For non-unique indexes, key is composite: (indexValue, primaryKey)
    /// For unique indexes, key is just indexValue
    Tree: BPlusTree<DbKey, DbKey>  // Index key → primary key
}

/// Live object store state
type ObjectStoreState = {
    Def: ObjectStoreDef
    Tree: BPlusTree<DbKey, StoredValue>    // Primary key → value
    Indexes: Map<string, IndexState>       // index name → index state
    NextAutoKey: float                     // Auto-increment counter
}

// =========================================================================
// Key path extraction
// =========================================================================

/// Simple JSON string extraction by dotted key path.
/// Supports paths like "id", "user.name", "address.zip".
/// Returns the value as a DbKey if found.
let extractKeyPath (keyPath: string) (value: byte array) : DbKey option =
    try
        let json = Storage.StorageKey.utf8Decode value 0 value.Length
        let parts = keyPath.Split('.')

        let rec findValue (s: string) (pathIdx: int) : string option =
            if pathIdx >= parts.Length then Some s
            else
                let key = parts.[pathIdx]
                let pattern = sprintf "\"%s\":" key
                match s.IndexOf(pattern) with
                | -1 -> None
                | i ->
                    let start = i + pattern.Length
                    let trimmed = StorageKey.trimStartWs (s.Substring(start))
                    if trimmed.Length = 0 then None
                    elif trimmed.[0] = '"' then
                        // String value
                        let mutable endIdx = 1
                        let mutable escaped = false
                        while endIdx < trimmed.Length && (escaped || trimmed.[endIdx] <> '"') do
                            if escaped then escaped <- false
                            elif trimmed.[endIdx] = '\\' then escaped <- true
                            endIdx <- endIdx + 1
                        let strVal = trimmed.Substring(1, endIdx - 1)
                        if pathIdx = parts.Length - 1 then Some strVal
                        else None
                    elif trimmed.[0] = '{' then
                        // Object — descend
                        let mutable depth = 1
                        let mutable endIdx = 1
                        while endIdx < trimmed.Length && depth > 0 do
                            if trimmed.[endIdx] = '{' then depth <- depth + 1
                            elif trimmed.[endIdx] = '}' then depth <- depth - 1
                            endIdx <- endIdx + 1
                        findValue (trimmed.Substring(0, endIdx)) (pathIdx + 1)
                    elif trimmed.[0] = '[' then
                        // Array
                        let mutable depth = 1
                        let mutable endIdx = 1
                        while endIdx < trimmed.Length && depth > 0 do
                            if trimmed.[endIdx] = '[' then depth <- depth + 1
                            elif trimmed.[endIdx] = ']' then depth <- depth - 1
                            endIdx <- endIdx + 1
                        let arrStr = trimmed.Substring(0, endIdx)
                        if pathIdx = parts.Length - 1 then Some arrStr
                        else None
                    else
                        // Number, bool, null
                        let mutable endIdx = 0
                        while endIdx < trimmed.Length && trimmed.[endIdx] <> ',' && trimmed.[endIdx] <> '}' && trimmed.[endIdx] <> ']' do
                            endIdx <- endIdx + 1
                        let numStr = StorageKey.trimWs (trimmed.Substring(0, endIdx))
                        if pathIdx = parts.Length - 1 then Some numStr
                        else None

        match findValue json 0 with
        | None -> None
        | Some strVal ->
            // Try to parse as number first
            match StorageKey.tryParseFloat strVal with
            | Some n -> Some (NumberKey n)
            | None ->
                if strVal = "true" || strVal = "false" || strVal = "null" then None
                else Some (StringKey strVal)
    with _ -> None

/// Extract array elements for multi-entry index.
let extractArrayElements (keyPath: string) (value: byte array) : DbKey list =
    match extractKeyPath keyPath value with
    | Some (StringKey s) when s.StartsWith("[") ->
        // Parse simple JSON array of strings/numbers
        let inner = StorageKey.trimWs (s.Substring(1, s.Length - 2))
        if inner = "" then []
        else
            inner.Split(',')
            |> Array.toList
            |> List.choose (fun elem ->
                let trimmed = StorageKey.trimChar '"' (StorageKey.trimWs elem)
                match StorageKey.tryParseFloat trimmed with
                | Some n -> Some (NumberKey n)
                | None -> Some (StringKey trimmed))
    | Some key -> [key]
    | None -> []

// =========================================================================
// Object store operations
// =========================================================================

/// Create an empty object store.
let createStore (def: ObjectStoreDef) : ObjectStoreState = {
    Def = def
    Tree = BPlusTree.empty StorageKey.compare
    Indexes = Map.empty
    NextAutoKey = 1.0
}

/// Create an empty index on a store.
let createIndex (store: ObjectStoreState) (def: IndexDef) : ObjectStoreState =
    let indexState = {
        Def = def
        Tree = BPlusTree.empty StorageKey.compare
    }
    // If store has existing records, index them
    let indexed =
        store.Tree
        |> BPlusTree.toSeq
        |> Seq.fold (fun (tree: BPlusTree<DbKey, DbKey>) (pk, value) ->
            if def.MultiEntry then
                let keys = extractArrayElements def.KeyPath value
                keys |> List.fold (fun t indexKey ->
                    let compositeKey = ArrayKey [indexKey; pk]
                    BPlusTree.insert compositeKey pk t) tree
            else
                match extractKeyPath def.KeyPath value with
                | Some indexKey ->
                    if def.Unique then
                        BPlusTree.insert indexKey pk tree
                    else
                        let compositeKey = ArrayKey [indexKey; pk]
                        BPlusTree.insert compositeKey pk tree
                | None -> tree
        ) indexState.Tree
    { store with Indexes = Map.add def.Name { indexState with Tree = indexed } store.Indexes }

/// Delete an index from a store.
let deleteIndex (store: ObjectStoreState) (indexName: string) : ObjectStoreState =
    { store with Indexes = Map.remove indexName store.Indexes }

/// Update secondary indexes when inserting a record.
let private updateIndexesInsert (indexes: Map<string, IndexState>) (pk: DbKey) (value: StoredValue) : Map<string, IndexState> =
    indexes |> Map.map (fun _ idx ->
        if idx.Def.MultiEntry then
            let keys = extractArrayElements idx.Def.KeyPath value
            let newTree = keys |> List.fold (fun tree indexKey ->
                let compositeKey = ArrayKey [indexKey; pk]
                BPlusTree.insert compositeKey pk tree) idx.Tree
            { idx with Tree = newTree }
        else
            match extractKeyPath idx.Def.KeyPath value with
            | Some indexKey ->
                if idx.Def.Unique then
                    { idx with Tree = BPlusTree.insert indexKey pk idx.Tree }
                else
                    let compositeKey = ArrayKey [indexKey; pk]
                    { idx with Tree = BPlusTree.insert compositeKey pk idx.Tree }
            | None -> idx)

/// Update secondary indexes when deleting a record.
let private updateIndexesDelete (indexes: Map<string, IndexState>) (pk: DbKey) (value: StoredValue) : Map<string, IndexState> =
    indexes |> Map.map (fun _ idx ->
        if idx.Def.MultiEntry then
            let keys = extractArrayElements idx.Def.KeyPath value
            let newTree = keys |> List.fold (fun tree indexKey ->
                let compositeKey = ArrayKey [indexKey; pk]
                BPlusTree.delete compositeKey tree) idx.Tree
            { idx with Tree = newTree }
        else
            match extractKeyPath idx.Def.KeyPath value with
            | Some indexKey ->
                if idx.Def.Unique then
                    { idx with Tree = BPlusTree.delete indexKey idx.Tree }
                else
                    let compositeKey = ArrayKey [indexKey; pk]
                    { idx with Tree = BPlusTree.delete compositeKey idx.Tree }
            | None -> idx)

/// Insert a record, maintaining all secondary indexes.
/// Returns Error if unique index constraint is violated.
let insertRecord (store: ObjectStoreState) (key: DbKey) (value: StoredValue) : Result<ObjectStoreState, string> =
    // Check unique index constraints
    let uniqueViolation =
        store.Indexes |> Map.fold (fun acc name idx ->
            match acc with
            | Some _ -> acc
            | None ->
                if idx.Def.Unique then
                    match extractKeyPath idx.Def.KeyPath value with
                    | Some indexKey ->
                        match BPlusTree.tryFind indexKey idx.Tree with
                        | Some existingPk when StorageKey.compare existingPk key <> 0 ->
                            Some (sprintf "Unique constraint violation on index '%s'" name)
                        | _ -> None
                    | None -> None
                else None) None
    match uniqueViolation with
    | Some err -> Error err
    | None ->
        // Delete old index entries if key already exists
        let indexes =
            match BPlusTree.tryFind key store.Tree with
            | Some oldValue -> updateIndexesDelete store.Indexes key oldValue
            | None -> store.Indexes
        let newTree = BPlusTree.insert key value store.Tree
        let newIndexes = updateIndexesInsert indexes key value
        let newAutoKey =
            match key with
            | NumberKey n when n >= store.NextAutoKey -> n + 1.0
            | _ -> store.NextAutoKey
        Ok { store with Tree = newTree; Indexes = newIndexes; NextAutoKey = newAutoKey }

/// Delete a record and clean up index entries.
let deleteRecord (store: ObjectStoreState) (key: DbKey) : ObjectStoreState =
    match BPlusTree.tryFind key store.Tree with
    | None -> store
    | Some oldValue ->
        let newTree = BPlusTree.delete key store.Tree
        let newIndexes = updateIndexesDelete store.Indexes key oldValue
        { store with Tree = newTree; Indexes = newIndexes }

/// Look up by primary key.
let getRecord (store: ObjectStoreState) (key: DbKey) : StoredValue option =
    BPlusTree.tryFind key store.Tree

/// Range scan on primary key.
let scanRange (store: ObjectStoreState) (range: KeyRange) (direction: Direction) : (DbKey * StoredValue) seq =
    let allPairs =
        match direction with
        | Forward -> BPlusTree.toSeq store.Tree
        | Reverse ->
            match store.Tree.Root with
            | None -> Seq.empty
            | Some root -> BPlusTree.rangeReverse None None store.Tree
    allPairs |> Seq.filter (fun (k, _) -> StorageKey.contains range k)

/// Range scan on secondary index. Resolves index entries to full records.
let scanIndex (store: ObjectStoreState) (indexName: string) (range: KeyRange) (direction: Direction) : (DbKey * StoredValue) seq =
    match Map.tryFind indexName store.Indexes with
    | None -> Seq.empty
    | Some idx ->
        let indexPairs =
            match direction with
            | Forward -> BPlusTree.toSeq idx.Tree
            | Reverse -> BPlusTree.rangeReverse None None idx.Tree
        indexPairs
        |> Seq.choose (fun (indexKey, pk) ->
            // Extract the actual index value for range filtering
            let actualKey =
                if idx.Def.Unique then indexKey
                else
                    match indexKey with
                    | ArrayKey (k :: _) -> k
                    | _ -> indexKey
            if StorageKey.contains range actualKey then
                match BPlusTree.tryFind pk store.Tree with
                | Some value -> Some (pk, value)
                | None -> None
            else None)

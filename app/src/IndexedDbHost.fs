/// The host side of IndexedDB (IdbWire requests from the VM's IndexedDB objects): the
/// connections and transactions of each document session over the durable databases of
/// Storage.IdbLog, under the profile's storage directory (StorageEngine.baseDirectory).
///
/// A transaction reads a snapshot of its database taken when it began, with its own writes
/// applied; its writes reach the database (and its log, synced) only when it commits, as one
/// record, validated against the database's state at that moment. The VM runs a document's
/// transactions of one database one after another, so a document sees its own commits; two
/// documents' readwrite transactions are applied in commit order key by key, never by
/// replacing a whole store.
module App.IndexedDbHost

open System
open System.Collections.Generic
open System.Runtime.CompilerServices

module Wire = Browser.VmWire
module I = Browser.IdbWire
module L = Storage.IdbLog
module K = Storage.StorageKey
module Tree = Storage.BPlusTree
module Web = Storage.WebStorage

/// A DOMException the reply carries: name and message.
exception IdbError of name: string * message: string

let private fail name message = raise (IdbError(name, message))

// ---- conversions between the wire's keys and the storage's ----------------------------------------

let rec toDbKey (key: I.Key) : K.DbKey =
    match key with
    | I.KNumber n -> K.NumberKey n
    | I.KDate n -> K.DateKey n
    | I.KString s -> K.StringKey s
    | I.KBinary b -> K.BinaryKey b
    | I.KArray items -> K.ArrayKey (items |> List.map toDbKey)

let rec ofDbKey (key: K.DbKey) : I.Key =
    match key with
    | K.NumberKey n -> I.KNumber n
    | K.DateKey n -> I.KDate n
    | K.StringKey s -> I.KString s
    | K.BinaryKey b -> I.KBinary b
    | K.ArrayKey items -> I.KArray (items |> List.map ofDbKey)

let toKeyRange (range: I.Range) : K.KeyRange =
    match range.Lower, range.Upper with
    | None, None -> K.All
    | Some lower, None -> K.LowerBound(toDbKey lower, range.LowerOpen)
    | None, Some upper -> K.UpperBound(toDbKey upper, range.UpperOpen)
    | Some lower, Some upper -> K.Bound(toDbKey lower, toDbKey upper, range.LowerOpen, range.UpperOpen)

let private toKeyPathSpec (path: I.KeyPath) =
    match path with
    | I.NoKeyPath -> L.NoPath
    | I.PathString s -> L.PathOf s
    | I.PathList items -> L.PathsOf items

let private ofKeyPathSpec (path: L.KeyPathSpec) =
    match path with
    | L.NoPath -> I.NoKeyPath
    | L.PathOf s -> I.PathString s
    | L.PathsOf items -> I.PathList items

// ---- sessions, connections, transactions ---------------------------------------------------------------

type private Connection = { Id: int; Origin: string; Name: string; mutable Version: int64 }

type private Transaction = {
    Id: int
    Connection: Connection
    Mode: int
    Scope: Set<string>
    Original: L.DbState
    /// The snapshot with the transaction's writes applied.
    mutable State: L.DbState
    /// Its writes, newest first.
    mutable Ops: L.Op list
}

/// Belongs to a browsing context, not its current document. Dropped with the tab.
type SessionStorage() =
    let stores = Dictionary<string, Web.LocalStorage>(StringComparer.Ordinal)
    let versions = Dictionary<string, int64>(StringComparer.Ordinal)
    member internal _.Stores = stores
    member internal _.Versions = versions

/// One document session's connections and transactions.
type private SessionState(storage: SessionStorage) =
    member _.Storage = storage
    member val Connections = Dictionary<int, Connection>()
    member val Transactions = Dictionary<int, Transaction>()

let private gate = obj ()
let private sessions = ConditionalWeakTable<obj, SessionState>()
let private databases = Dictionary<string, L.Database>()
let private localVersions = Dictionary<string, int64>(StringComparer.Ordinal)
let mutable private nextId = 0
let mutable private overrideDirectory: string option = None

[<Literal>]
let private OpStorageSync = 24

/// Associate a newly created document with its tab before it can issue queries.
let bindSessionStorage (owner: obj) (storage: SessionStorage) =
    sessions.Add(owner, SessionState(storage))

let private profile = lazy (Storage.StorageEngine.initWithDir (Storage.StorageEngine.baseDirectory ()))

/// Serialized by the same gate as IDB. A read sees the last successful write, even
/// if it came from a different document worker. Session data never goes to disk.
let private webStorage (session: SessionState) op (r: Wire.Reader) (w: Wire.Writer) =
    let transient = Wire.readBool r
    let origin = Wire.readString r
    if origin = "" || origin = "null" then fail "SecurityError" "Storage requires a non-opaque origin."
    let store =
        if transient then
            match session.Storage.Stores.TryGetValue origin with
            | true, s -> s
            | _ -> Web.createLocalStorage origin
        else Storage.StorageEngine.getLocalStorage profile.Value origin
    let versions = if transient then session.Storage.Versions else localVersions
    let currentVersion () =
        match versions.TryGetValue origin with
        | true, v -> v
        | _ -> 0L
    let bumpVersion () =
        let next = currentVersion () + 1L
        versions.[origin] <- next
        next
    let update (next: Web.LocalStorage) =
        if obj.ReferenceEquals(store, next) then currentVersion ()
        else
            if next.Units > I.StorageQuota then fail "QuotaExceededError" "The storage quota was exceeded."
            if transient then
                if Web.localLength next = 0 then session.Storage.Stores.Remove origin |> ignore
                else session.Storage.Stores.[origin] <- next
            else Storage.StorageEngine.setLocalStorage profile.Value origin next
            bumpVersion ()
    let writeOptional value =
        match value with
        | Some text -> Wire.writeBool w true; Wire.writeString w text
        | None -> Wire.writeBool w false
    w.Byte I.ReplyOk
    match op with
    | I.OpStorageGet -> writeOptional (Web.localGet store (Wire.readString r))
    | I.OpStorageSet ->
        let key = Wire.readString r
        let version = update (Web.localSet store key (Wire.readString r))
        Wire.writeFloat w (float version)
    | I.OpStorageRemove ->
        let version = update (Web.localRemove store (Wire.readString r))
        Wire.writeFloat w (float version)
    | I.OpStorageClear ->
        let version = update (Web.localClear store)
        Wire.writeFloat w (float version)
    | I.OpStorageLength -> Wire.writeInt w (Web.localLength store)
    | I.OpStorageKey ->
        let index = Wire.readInt r
        if index < 0 || index >= Web.localLength store then writeOptional None
        else
            let key, _ = Storage.BPlusTree.toSeq store.Tree |> Seq.item index
            writeOptional (Some key)
    | I.OpStorageKeys ->
        Wire.writeInt w (Web.localLength store)
        for key, _ in Storage.BPlusTree.toSeq store.Tree do Wire.writeString w key
    | OpStorageSync ->
        let knownVersion = Wire.readFloat r
        let ver = currentVersion ()
        let upToDate = knownVersion >= 0.0 && int64 knownVersion = ver
        Wire.writeBool w upToDate
        Wire.writeFloat w (float ver)
        if not upToDate then
            Wire.writeInt w (Web.localLength store)
            for key, value in Storage.BPlusTree.toSeq store.Tree do
                Wire.writeString w key
                Wire.writeString w value
    | _ -> failwith "Unknown Web Storage operation"

/// The directory of the profile's databases.
let directory () =
    match overrideDirectory with
    | Some dir -> dir
    | None -> IO.Path.Combine(Storage.StorageEngine.baseDirectory (), "indexeddb")

/// Points this process's databases at another directory (tests): closes the open ones.
let useDirectory (dir: string option) =
    lock gate (fun () ->
        for db in databases.Values do L.close db
        databases.Clear()
        overrideDirectory <- dir)

let private allocateId () =
    nextId <- nextId + 1
    nextId

let private dbKey origin name = origin + "\n" + name

/// The open database, opening (and with `create`, creating) its log; None when it does not exist.
let private database (origin: string) (name: string) (create: bool) : L.Database option =
    match databases.TryGetValue(dbKey origin name) with
    | true, db -> Some db
    | _ ->
        if create || L.exists (directory ()) origin name then
            let db = L.openOrCreate (directory ()) origin name
            databases.[dbKey origin name] <- db
            Some db
        else None

let private currentState origin name =
    match database origin name false with
    | Some db -> L.state db
    | None -> L.emptyState

let private connection (session: SessionState) id =
    match session.Connections.TryGetValue id with
    | true, c -> c
    | _ -> fail "InvalidStateError" "The database connection is closing."

let private transaction (session: SessionState) id =
    match session.Transactions.TryGetValue id with
    | true, t -> t
    | _ -> fail "TransactionInactiveError" "The transaction has finished."

let private store (tx: Transaction) (name: string) : L.StoreState =
    if tx.Mode <> I.ModeVersionChange && not (tx.Scope.Contains name) then
        fail "NotFoundError" ("The object store '" + name + "' is not in the transaction's scope.")
    match Map.tryFind name tx.State.Stores with
    | Some s -> s
    | None -> fail "NotFoundError" ("No object store named '" + name + "'.")

let private requireWrite (tx: Transaction) =
    if tx.Mode = I.ModeReadOnly then fail "ReadOnlyError" "The transaction is read-only."

let private requireVersionChange (tx: Transaction) =
    if tx.Mode <> I.ModeVersionChange then fail "InvalidStateError" "Not in a versionchange transaction."

/// Applies a write to the transaction's state and records it.
let private write (tx: Transaction) (op: L.Op) =
    tx.State <- L.apply tx.State op
    tx.Ops <- op :: tx.Ops

let private readCount (r: Wire.Reader) =
    let count = Wire.readInt r
    if count < 0 || count > r.Remaining() then failwith "Invalid IndexedDB count"
    count

let private readKeys r = [ for _ in 1 .. readCount r -> toDbKey (I.readKey r) ]

let private index (s: L.StoreState) name =
    match Map.tryFind name s.Indexes with
    | Some i -> i
    | None -> fail "NotFoundError" "The specified index was not found."

/// Seek to the cursor's starting key, clipping at both range endpoints.
let private seek range reverse start tree =
    let lo, hi = L.bounds range
    let clip bound =
        match bound, start with
        | Some b, Some k ->
            let c = K.compare k b
            if (if reverse then c < 0 else c > 0) then start else bound
        | None, _ -> start
        | _ -> bound
    let rows =
        if reverse then Tree.rangeReverse lo (clip hi) tree
        else Tree.range (clip lo) hi tree
    rows |> Seq.filter (fun (k, _) -> K.contains range k)

/// An inclusive seek (continue with a target) or exclusive seek (next/advance).
/// Both kinds of unique cursor return the lowest primary key in each group.
let private indexRows (idx: L.IndexState) range reverse unique start (primary: K.DbKey option) inclusive =
    seq {
        for k, group in seek range reverse start idx.Groups do
            let same = match start with Some key -> K.compare k key = 0 | None -> false
            if not same || inclusive || (not unique && primary.IsSome) then
                if unique then
                    yield k, fst (Seq.head (Tree.toSeq group))
                else
                    let from = if same then primary else None
                    let rows = if reverse then Tree.rangeReverse None from group else Tree.range from None group
                    for pk, _ in rows do
                        if inclusive || from.IsNone || K.compare pk from.Value <> 0 then yield k, pk
    }

/// The largest key the generator can produce (2^53).
let private maxGeneratedKey = 9007199254740992.0

// ---- requests --------------------------------------------------------------------------------------------

let private handle (session: SessionState) (r: Wire.Reader) (w: Wire.Writer) =
    let ok () = w.Byte I.ReplyOk
    match r.Byte() with
    | op when op = I.OpOpen ->
        let origin = Wire.readString r
        let name = Wire.readString r
        let state = currentState origin name
        let c = { Id = allocateId (); Origin = origin; Name = name; Version = state.Version }
        session.Connections.[c.Id] <- c
        ok ()
        Wire.writeInt w c.Id
        Wire.writeFloat w (float state.Version)
        let stores = state.Stores |> Map.toList
        Wire.writeInt w stores.Length
        for (_, s) in stores do
            let indexes : I.IndexSchema list =
                [ for KeyValue (_, idx) in s.Indexes ->
                    let d = idx.Schema
                    { Name = d.Name; KeyPath = ofKeyPathSpec d.KeyPath; MultiEntry = d.MultiEntry; Unique = d.Unique } ]
            I.writeSchema w { Name = s.Def.Name; KeyPath = ofKeyPathSpec s.Def.KeyPath
                              AutoIncrement = s.Def.AutoIncrement; Indexes = indexes }
    | op when op = I.OpDeleteDatabase ->
        let origin = Wire.readString r
        let name = Wire.readString r
        let version =
            match database origin name false with
            | Some db ->
                let v = (L.state db).Version
                L.close db
                databases.Remove(dbKey origin name) |> ignore
                L.delete (directory ()) origin name
                v
            | None -> 0L
        ok ()
        Wire.writeFloat w (float version)
    | op when op = I.OpClose ->
        let id = Wire.readInt r
        session.Connections.Remove id |> ignore
        for tx in List.ofSeq session.Transactions.Values do
            if tx.Connection.Id = id then session.Transactions.Remove tx.Id |> ignore
        ok ()
    | op when op = I.OpBegin ->
        let c = connection session (Wire.readInt r)
        let mode = r.Byte()
        let count = Wire.readInt r
        if count < 0 || count > r.Remaining() then failwith "Invalid IndexedDB scope length"
        let scope = [ for _ in 1 .. count -> Wire.readString r ] |> Set.ofList
        let newVersion = Wire.readFloat r
        let state = currentState c.Origin c.Name
        if mode <> I.ModeVersionChange then
            for name in scope do
                if not (state.Stores.ContainsKey name) then
                    fail "NotFoundError" ("No object store named '" + name + "'.")
        if c.Version <> state.Version then fail "AbortError" "The database version changed."
        let tx = { Id = allocateId (); Connection = c; Mode = mode; Scope = scope; Original = state; State = state; Ops = [] }
        if mode = I.ModeVersionChange then
            if newVersion < 1.0 || newVersion <= float state.Version then
                fail "VersionError" "The requested version is less than the existing version."
            write tx (L.SetVersion (int64 newVersion))
        session.Transactions.[tx.Id] <- tx
        ok ()
        Wire.writeInt w tx.Id
    | op when op = I.OpCommit ->
        let tx = transaction session (Wire.readInt r)
        session.Transactions.Remove tx.Id |> ignore
        if not tx.Ops.IsEmpty then
            let c = tx.Connection
            let db = (database c.Origin c.Name (tx.Mode = I.ModeVersionChange))
            match db with
            | None -> fail "AbortError" "The database was deleted."
            | Some db ->
                // Backfill was computed over the upgrade snapshot. It cannot be
                // rebased over another document's commits like ordinary writes.
                let current = L.state db
                if current.Version <> tx.Original.Version ||
                   (tx.Mode = I.ModeVersionChange && not (obj.ReferenceEquals(current, tx.Original))) then
                    fail "AbortError" "The database changed during the transaction."
                try
                    L.commit db (List.rev tx.Ops)
                    c.Version <- tx.State.Version
                with
                | L.ConstraintError message -> fail "ConstraintError" message
                | :? IO.IOException as ex -> fail "UnknownError" ("Writing the database failed: " + ex.Message)
                | ex -> fail "AbortError" ("The transaction conflicts with the database: " + ex.Message)
        ok ()
    | op when op = I.OpAbort ->
        session.Transactions.Remove (Wire.readInt r) |> ignore
        ok ()
    | op when op = I.OpCreateStore ->
        let tx = transaction session (Wire.readInt r)
        requireVersionChange tx
        let name = Wire.readString r
        let path = I.readKeyPath r
        let autoIncrement = Wire.readBool r
        if tx.State.Stores.ContainsKey name then
            fail "ConstraintError" ("An object store named '" + name + "' already exists.")
        write tx (L.CreateStore { Name = name; KeyPath = toKeyPathSpec path; AutoIncrement = autoIncrement })
        ok ()
    | op when op = I.OpDeleteStore ->
        let tx = transaction session (Wire.readInt r)
        requireVersionChange tx
        let name = Wire.readString r
        store tx name |> ignore
        write tx (L.DeleteStore name)
        ok ()
    | op when op = I.OpCreateIndex ->
        let tx = transaction session (Wire.readInt r)
        requireVersionChange tx
        let name = Wire.readString r
        store tx name |> ignore
        let schema = I.readIndex r
        let def : L.IndexDef =
            { Name = schema.Name; KeyPath = toKeyPathSpec schema.KeyPath
              MultiEntry = schema.MultiEntry; Unique = schema.Unique }
        let rows = [ for _ in 1 .. readCount r -> toDbKey (I.readKey r), readKeys r ]
        write tx (L.CreateIndex (name, def, rows))
        ok ()
    | op when op = I.OpDeleteIndex ->
        let tx = transaction session (Wire.readInt r)
        requireVersionChange tx
        let name = Wire.readString r
        let idx = Wire.readString r
        index (store tx name) idx |> ignore
        write tx (L.DeleteIndex (name, idx))
        ok ()
    | op when op = I.OpGenerateKey ->
        let tx = transaction session (Wire.readInt r)
        requireWrite tx
        let name = Wire.readString r
        let s = store tx name
        if not s.Def.AutoIncrement then fail "DataError" "The object store has no key generator."
        if s.NextKey > maxGeneratedKey then fail "ConstraintError" "The key generator has reached its maximum."
        let key = s.NextKey
        ok ()
        I.writeKey w (I.KNumber key)
    | op when op = I.OpPut ->
        let tx = transaction session (Wire.readInt r)
        requireWrite tx
        let name = Wire.readString r
        let key = I.readKeyOption r
        let value = I.readByteArray r
        let noOverwrite = Wire.readBool r
        let indexes = [ for _ in 1 .. readCount r -> Wire.readString r, readKeys r ] |> Map.ofList
        let s = store tx name
        let key =
            match key with
            | Some k -> toDbKey k
            | None ->
                if not s.Def.AutoIncrement then fail "DataError" "No key was given and the object store has no key generator."
                if s.NextKey > maxGeneratedKey then fail "ConstraintError" "The key generator has reached its maximum."
                K.NumberKey s.NextKey
        if noOverwrite && (Storage.BPlusTree.tryFind key s.Records).IsSome then
            fail "ConstraintError" "A record with the key already exists."
        if indexes.IsEmpty then write tx (L.Put(name, key, value))
        else write tx (L.PutIndexed(name, key, value, indexes))
        ok ()
        I.writeKey w (ofDbKey key)
    | op when op = I.OpGetAll ->
        let tx = transaction session (Wire.readInt r)
        let s = store tx (Wire.readString r)
        let range = toKeyRange (I.readRange r)
        let count = Wire.readInt r
        let what = r.Byte()
        let found = seek range false None s.Records
        let found = if count > 0 then Seq.truncate count found else found
        let found = List.ofSeq found
        ok ()
        Wire.writeInt w found.Length
        for (k, v) in found do
            if what <> I.WhatValues then I.writeKey w (ofDbKey k)
            if what <> I.WhatKeys then I.writeByteArray w v
    | op when op = I.OpCount ->
        let tx = transaction session (Wire.readInt r)
        let s = store tx (Wire.readString r)
        let range = toKeyRange (I.readRange r)
        ok ()
        Wire.writeInt w (Seq.length (seek range false None s.Records))
    | op when op = I.OpDelete ->
        let tx = transaction session (Wire.readInt r)
        requireWrite tx
        let name = Wire.readString r
        store tx name |> ignore
        write tx (L.DeleteRange(name, toKeyRange (I.readRange r)))
        ok ()
    | op when op = I.OpClear ->
        let tx = transaction session (Wire.readInt r)
        requireWrite tx
        let name = Wire.readString r
        store tx name |> ignore
        write tx (L.Clear name)
        ok ()
    | op when op = I.OpIndexQuery ->
        let tx = transaction session (Wire.readInt r)
        let s = store tx (Wire.readString r)
        let idx = index s (Wire.readString r)
        let range = toKeyRange (I.readRange r)
        let reverse = r.Byte() = I.DirPrev
        let unique = Wire.readBool r
        let count = Wire.readInt r
        let what = r.Byte()
        ok ()
        if what = I.WhatCount then
            seek range false None idx.Groups
            |> Seq.sumBy (fun (_, group) -> group.Count)
            |> Wire.writeInt w
        else
            let rows = indexRows idx range reverse unique None None true
            let rows = if count > 0 then Seq.truncate count rows else rows
            let keys = rows |> Seq.map snd |> Seq.toArray
            Wire.writeInt w keys.Length
            for pk in keys do
                if what = I.WhatKeys then I.writeKey w (ofDbKey pk)
                else I.writeByteArray w (Tree.tryFind pk s.Records).Value
    | op when op = I.OpCursor ->
        let tx = transaction session (Wire.readInt r)
        let s = store tx (Wire.readString r)
        let idx = if Wire.readBool r then Some (index s (Wire.readString r)) else None
        let range = toKeyRange (I.readRange r)
        let reverse = r.Byte() = I.DirPrev
        let unique = Wire.readBool r
        let keyOnly = Wire.readBool r
        let steps = Wire.readInt r
        let readKey () = I.readKeyOption r |> Option.map toDbKey
        let position = readKey ()
        let primary = readKey ()
        let target = readKey ()
        let targetPrimary = readKey ()
        let start, pk = if target.IsSome then target, targetPrimary else position, primary
        let rows =
            match idx with
            | Some i -> indexRows i range reverse unique start pk target.IsSome
            | None ->
                seek range reverse start s.Records
                |> Seq.filter (fun (k, _) -> target.IsSome || position.IsNone || K.compare k position.Value <> 0)
                |> Seq.map (fun (k, _) -> k, k)
        ok ()
        match Seq.tryItem (steps - 1) rows with
        | Some (k, primaryKey) ->
            Wire.writeBool w true
            I.writeKey w (ofDbKey k)
            if idx.IsSome then I.writeKey w (ofDbKey primaryKey)
            if not keyOnly then I.writeByteArray w (Tree.tryFind primaryKey s.Records).Value
        | None -> Wire.writeBool w false
    | op when op = I.OpDatabases ->
        let origin = Wire.readString r
        let listed = L.list (directory ()) origin
        ok ()
        Wire.writeInt w listed.Length
        for (name, version) in listed do
            Wire.writeString w name
            Wire.writeFloat w (float version)
    | op when (op >= I.OpStorageGet && op <= I.OpStorageKeys) || op = OpStorageSync -> webStorage session op r w
    | op -> failwithf "Unknown IndexedDB operation %d" op

/// Executes one IdbWire request (after the query tag) for the document session `owner`,
/// writing the reply: ReplyOk and the payload, or ReplyError, a DOMException name and message.
/// A malformed request raises (the query fails, as any malformed VM query does).
let execute (owner: obj) (r: Wire.Reader) (write: (Wire.Writer -> unit) -> unit) =
    lock gate (fun () ->
        let session = sessions.GetValue(owner, fun _ -> SessionState(SessionStorage()))
        // The reply is built aside so a failure part-way through answers only the error.
        let reply = IO.MemoryStream()
        let w = Wire.createWriter 4096 Int32.MaxValue (fun buffer count -> reply.Write(buffer, 0, count))
        let errorReply name (message: string) (w: Wire.Writer) =
            w.Byte I.ReplyError
            Wire.writeString w name
            Wire.writeString w message
        let outcome =
            try
                handle session r w
                Wire.flushWriter w
                Ok (reply.ToArray())
            with
            | IdbError(name, message) -> Error (name, message)
            | L.ConstraintError message -> Error ("ConstraintError", message)
            | :? IO.IOException as ex -> Error ("UnknownError", ex.Message)
            | :? UnauthorizedAccessException as ex -> Error ("UnknownError", ex.Message)
        // The query must be consumed whole even when the request failed part-way through.
        while r.Remaining() > 0 do r.Byte() |> ignore
        match outcome with
        | Ok bytes -> write (fun out -> Wire.writeBytes out bytes 0 bytes.Length)
        | Error (name, message) -> write (errorReply name message))

/// The IndexedDB storage request between the VM's IndexedDB objects (engine/dom/IndexedDb.fs)
/// and the host's durable databases (app/src/IndexedDbHost.fs, storage/IdbLog.fs). The VM keeps
/// the request queue, transaction scheduling, events and the structured serialization of values;
/// the host keeps databases, key order, key generators and the disk. A value crosses as opaque
/// bytes (the VM's serialization); keys and ranges cross typed, since the host orders them.
/// A transaction's writes are applied to the database, and appended to its log, only when it
/// commits; reads inside it see its own writes.
module Browser.IdbWire

open Browser.VmWire

/// The VM host query tag (VmEntry query -> EngineVmHost.executeQuery).
[<Literal>]
let QueryTag = 40

// ---- operations (the byte after the tag) -------------------------------------------------------
/// origin, name -> Ok: connection, version (0 for a database that did not exist), stores.
/// The host creates nothing on disk until a versionchange transaction commits.
[<Literal>]
let OpOpen = 1
/// origin, name -> Ok: the version the database had (0 when there was none).
[<Literal>]
let OpDeleteDatabase = 2
/// connection -> Ok. Uncommitted transactions of the connection are dropped.
[<Literal>]
let OpClose = 3
/// connection, mode (ModeReadOnly / ModeReadWrite / ModeVersionChange), store names,
/// new version (versionchange; else 0) -> Ok: transaction.
[<Literal>]
let OpBegin = 4
/// transaction -> Ok, or an error (the transaction is gone either way).
[<Literal>]
let OpCommit = 5
/// transaction -> Ok. Its writes are dropped.
[<Literal>]
let OpAbort = 6
/// transaction, store name, key path, autoIncrement -> Ok.
[<Literal>]
let OpCreateStore = 7
/// transaction, store name -> Ok.
[<Literal>]
let OpDeleteStore = 8
/// transaction, store, key option, value bytes, noOverwrite, counted (index name, keys) -> Ok: the key. With no key the
/// store's key generator gives it (an error when the store has none).
[<Literal>]
let OpPut = 9
/// transaction, store -> Ok: peek at the generator (only consumed on successful put), for a store with
/// a key path whose value lacks the key: the VM injects it into the value before OpPut.
[<Literal>]
let OpGenerateKey = 10
/// transaction, store, range, count (0 = all), what (WhatKeys / WhatValues / WhatRecords)
/// -> Ok: count, then per record (forward key order) its key and/or value.
[<Literal>]
let OpGetAll = 11
/// transaction, store, range -> Ok: count.
[<Literal>]
let OpCount = 12
/// transaction, store, range -> Ok.
[<Literal>]
let OpDelete = 13
/// transaction, store -> Ok.
[<Literal>]
let OpClear = 14
/// transaction, store, optional index, range, direction, unique, keyOnly, steps,
/// exclusive position (key?, primary?), inclusive target (key?, primary?)
/// -> Ok: found (bool), then key, primary (index only), value (unless keyOnly).
[<Literal>]
let OpCursor = 15
/// origin -> Ok: count, then name and version per database of the origin.
[<Literal>]
let OpDatabases = 16

/// Web Storage shares this synchronous storage channel and error envelope, not IDB's
/// databases. All requests start with session (bool), origin. Results are nullable
/// strings (present flag then string), an integer, a counted list, or empty.
[<Literal>]
let OpStorageGet = 17 // key -> value?
[<Literal>]
let OpStorageSet = 18 // key, value
[<Literal>]
let OpStorageRemove = 19 // key
[<Literal>]
let OpStorageClear = 20
[<Literal>]
let OpStorageLength = 21 // -> count
[<Literal>]
let OpStorageKey = 22 // index -> key?
[<Literal>]
let OpStorageKeys = 23 // -> count, keys

// 24 is Web Storage sync.
/// transaction, store, index schema, counted (primary key, index keys) -> Ok.
[<Literal>]
let OpCreateIndex = 25
/// transaction, store, index name -> Ok.
[<Literal>]
let OpDeleteIndex = 26
/// transaction, store, index name, range, direction, unique, count, what
/// -> Ok: count, then keys or values (nothing for WhatCount).
[<Literal>]
let OpIndexQuery = 27
/// UTF-16 code units per area, including keys.
[<Literal>]
let StorageQuota = 5242880

[<Literal>]
let ModeReadOnly = 0
[<Literal>]
let ModeReadWrite = 1
[<Literal>]
let ModeVersionChange = 2

[<Literal>]
let WhatKeys = 0
[<Literal>]
let WhatValues = 1
[<Literal>]
let WhatRecords = 2
[<Literal>]
let WhatCount = 3

[<Literal>]
let DirNext = 0
[<Literal>]
let DirPrev = 1

// ---- replies -------------------------------------------------------------------------------------
/// The reply's first byte: Ok, then the operation's payload.
[<Literal>]
let ReplyOk = 9
/// The reply's first byte: an error, then a DOMException name and a message. (A malformed
/// request is answered as any failed VM query: byte 2 and one message.)
[<Literal>]
let ReplyError = 41

// ---- keys (IndexedDB §2.7) -------------------------------------------------------------------------
/// A key. Order (IndexedDB "compare two keys"): number < date < string < binary < array.
type Key =
    | KNumber of float
    | KDate of float
    | KString of string
    | KBinary of byte[]
    | KArray of Key list

let private rank key =
    match key with
    | KNumber _ -> 0
    | KDate _ -> 1
    | KString _ -> 2
    | KBinary _ -> 3
    | KArray _ -> 4

/// Code units in order (a string key compares by UTF-16 code units): -1, 0 or 1.
let private compareStrings (a: string) (b: string) =
    let n = min a.Length b.Length
    let mutable i = 0
    while i < n && a.[i] = b.[i] do i <- i + 1
    if i < n then (if int a.[i] < int b.[i] then -1 else 1)
    elif a.Length = b.Length then 0
    elif a.Length < b.Length then -1
    else 1

/// IndexedDB §2.7 "compare two keys": -1, 0 or 1.
let rec compareKeys (a: Key) (b: Key) : int =
    let ra, rb = rank a, rank b
    if ra <> rb then (if ra < rb then -1 else 1)
    else
        match a, b with
        | KNumber x, KNumber y | KDate x, KDate y -> if x < y then -1 elif x > y then 1 else 0
        | KString x, KString y -> compareStrings x y
        | KBinary x, KBinary y ->
            let n = min x.Length y.Length
            let mutable i = 0
            while i < n && x.[i] = y.[i] do i <- i + 1
            if i < n then (if x.[i] < y.[i] then -1 else 1)
            elif x.Length = y.Length then 0
            elif x.Length < y.Length then -1
            else 1
        | KArray xs, KArray ys ->
            let rec walk xs ys =
                match xs, ys with
                | [], [] -> 0
                | [], _ -> -1
                | _, [] -> 1
                | x :: xr, y :: yr ->
                    let c = compareKeys x y
                    if c <> 0 then c else walk xr yr
            walk xs ys
        | _ -> 0

let rec writeKey (w: Writer) (key: Key) =
    match key with
    | KNumber n -> w.Byte 0; writeFloat w n
    | KDate n -> w.Byte 1; writeFloat w n
    | KString s -> w.Byte 2; writeString w s
    | KBinary b -> w.Byte 3; writeInt w b.Length; writeBytes w b 0 b.Length
    | KArray items ->
        w.Byte 4
        writeInt w (List.length items)
        for item in items do writeKey w item

/// Bytes of a field: a length, then the bytes.
let readByteArray (r: Reader) : byte[] =
    let n = readInt r
    if n < 0 || n > r.Remaining() then failwith "Invalid IndexedDB byte length"
    let bytes = Array.zeroCreate n
    for i in 0 .. n - 1 do bytes.[i] <- byte (r.Byte())
    bytes

let writeByteArray (w: Writer) (bytes: byte[]) =
    writeInt w bytes.Length
    writeBytes w bytes 0 bytes.Length

let rec readKey (r: Reader) : Key =
    match r.Byte() with
    | 0 -> KNumber (readFloat r)
    | 1 -> KDate (readFloat r)
    | 2 -> KString (readString r)
    | 3 -> KBinary (readByteArray r)
    | 4 ->
        let n = readInt r
        if n < 0 || n > r.Remaining() then failwith "Invalid IndexedDB array key length"
        KArray [ for _ in 1 .. n -> readKey r ]
    | _ -> failwith "Invalid IndexedDB key tag"

let writeKeyOption (w: Writer) (key: Key option) =
    match key with
    | Some k -> w.Byte 1; writeKey w k
    | None -> w.Byte 0

let readKeyOption (r: Reader) : Key option =
    match r.Byte() with
    | 0 -> None
    | 1 -> Some (readKey r)
    | _ -> failwith "Invalid IndexedDB key option"

// ---- key ranges (IndexedDB §2.9) ---------------------------------------------------------------------
/// A key range; no bound is unbounded on that side.
type Range = { Lower: Key option; Upper: Key option; LowerOpen: bool; UpperOpen: bool }

let unbounded = { Lower = None; Upper = None; LowerOpen = false; UpperOpen = false }
let only key = { Lower = Some key; Upper = Some key; LowerOpen = false; UpperOpen = false }

let rangeIncludes (range: Range) (key: Key) =
    let aboveLower =
        match range.Lower with
        | None -> true
        | Some lower -> let c = compareKeys key lower in if range.LowerOpen then c > 0 else c >= 0
    let belowUpper =
        match range.Upper with
        | None -> true
        | Some upper -> let c = compareKeys key upper in if range.UpperOpen then c < 0 else c <= 0
    aboveLower && belowUpper

let writeRange (w: Writer) (range: Range) =
    writeKeyOption w range.Lower
    writeKeyOption w range.Upper
    writeBool w range.LowerOpen
    writeBool w range.UpperOpen

let readRange (r: Reader) : Range =
    let lower = readKeyOption r
    let upper = readKeyOption r
    let lowerOpen = readBool r
    let upperOpen = readBool r
    { Lower = lower; Upper = upper; LowerOpen = lowerOpen; UpperOpen = upperOpen }

// ---- key paths (IndexedDB §2.5) ------------------------------------------------------------------------
/// A store's key path: none, a string, or a sequence of strings.
type KeyPath =
    | NoKeyPath
    | PathString of string
    | PathList of string list

let writeKeyPath (w: Writer) (path: KeyPath) =
    match path with
    | NoKeyPath -> w.Byte 0
    | PathString s -> w.Byte 1; writeString w s
    | PathList items ->
        w.Byte 2
        writeInt w (List.length items)
        for item in items do writeString w item

let readKeyPath (r: Reader) : KeyPath =
    match r.Byte() with
    | 0 -> NoKeyPath
    | 1 -> PathString (readString r)
    | 2 ->
        let n = readInt r
        if n < 0 || n > r.Remaining() then failwith "Invalid IndexedDB key path length"
        PathList [ for _ in 1 .. n -> readString r ]
    | _ -> failwith "Invalid IndexedDB key path tag"

type IndexSchema = { Name: string; KeyPath: KeyPath; MultiEntry: bool; Unique: bool }

let writeIndex (w: Writer) (i: IndexSchema) =
    writeString w i.Name
    writeKeyPath w i.KeyPath
    writeBool w i.MultiEntry
    writeBool w i.Unique

let readIndex (r: Reader) : IndexSchema =
    let name = readString r
    let path = readKeyPath r
    let multi = readBool r
    let unique = readBool r
    { Name = name; KeyPath = path; MultiEntry = multi; Unique = unique }

/// A store's schema, as OpOpen answers it.
type StoreSchema = { Name: string; KeyPath: KeyPath; AutoIncrement: bool; Indexes: IndexSchema list }

let writeSchema (w: Writer) (s: StoreSchema) =
    writeString w s.Name
    writeKeyPath w s.KeyPath
    writeBool w s.AutoIncrement
    writeInt w (List.length s.Indexes)
    for i in s.Indexes do writeIndex w i

let readSchema (r: Reader) : StoreSchema =
    let name = readString r
    let path = readKeyPath r
    let auto = readBool r
    let count = readInt r
    if count < 0 || count > r.Remaining() then failwith "Invalid IndexedDB index count"
    { Name = name; KeyPath = path; AutoIncrement = auto; Indexes = [ for _ in 1 .. count -> readIndex r ] }

/// Durable IndexedDB persistence: one append-only, checksummed operation log per database.
///
/// File format (all integers little-endian):
///   header = "IDBL" | int32 format version (1) | int32 name byte length | name (UTF-8)
///   record = int32 payload length | uint32 CRC-32 (IEEE) of payload | payload
///   payload = int32 op count | op*
///   op = tag byte | fields
///     1 SetVersion int64            2 CreateStore storeDef      3 DeleteStore str
///     4 Put str key value           5 DeleteRange str range     6 Clear str
///     7 SetNextKey str float64
///     8 CreateIndex str indexDef rows    9 DeleteIndex str str
///    10 PutIndexed str key value (str keys)* with count
///   indexDef = str keyPath multiEntry unique; rows = count (primaryKey keys)*; keys = count key*
///   str = int32 byte length | UTF-8;  key = int32 length | StorageKey.serialize bytes;
///   value = int32 length | bytes;  storeDef = str | keyPath | byte autoIncrement
///   keyPath = tag (0 none, 1 one str, 2 int32 count + str*)
///   range = tag (0 Only key, 1 Lower key open, 2 Upper key open, 3 Bound lower upper lowerOpen upperOpen, 4 All)
/// A record is the unit of atomicity: a torn or corrupt tail ends the replay and is cut off.
module Storage.IdbLog

open System
#if !RBT
open System.IO
#endif
open Storage.StorageKey
open Storage.BPlusTree
open Storage.BlockDevice

/// How a store derives its keys from values.
type KeyPathSpec =
    | NoPath
    | PathOf of string
    | PathsOf of string list

/// Static definition of an object store.
type StoreDef = { Name: string; KeyPath: KeyPathSpec; AutoIncrement: bool }

type IndexDef = { Name: string; KeyPath: KeyPathSpec; MultiEntry: bool; Unique: bool }

/// Grouping by index key makes unique cursors seek directly to the next group.
/// The reverse map removes old entries without interpreting serialized JS values.
type IndexState =
    { Schema: IndexDef
      Groups: BPlusTree<DbKey, BPlusTree<DbKey, unit>>
      ByPrimary: BPlusTree<DbKey, DbKey list> }

exception ConstraintError of string

/// Contents of one object store; NextKey is the key generator's next number.
type StoreState =
    { Def: StoreDef
      Records: BPlusTree<DbKey, byte[]>
      Indexes: Map<string, IndexState>
      NextKey: float }

/// Contents of one database.
type DbState = { Version: int64; Stores: Map<string, StoreState> }

/// One logged mutation.
type Op =
    | SetVersion of int64
    | CreateStore of StoreDef
    | DeleteStore of string
    | Put of store: string * key: DbKey * value: byte[]
    | DeleteRange of store: string * KeyRange
    | Clear of store: string
    | SetNextKey of store: string * float
    | CreateIndex of store: string * IndexDef * rows: (DbKey * DbKey list) list
    | DeleteIndex of store: string * index: string
    | PutIndexed of store: string * key: DbKey * value: byte[] * keys: Map<string, DbKey list>

/// The state of a database with no history.
let emptyState : DbState = { Version = 0L; Stores = Map.empty }

let private maxKeyGenerator = 9007199254740992.0

let private storeOf (state: DbState) (name: string) =
    match Map.tryFind name state.Stores with
    | Some s -> s
    | None -> failwithf "IdbLog: no such object store '%s'" name

let private emptyRecords () : BPlusTree<DbKey, byte[]> = BPlusTree.empty StorageKey.compare

let private emptyIndex schema =
    { Schema = schema; Groups = BPlusTree.empty StorageKey.compare; ByPrimary = BPlusTree.empty StorageKey.compare }

let private removeEntries pk index =
    match BPlusTree.tryFind pk index.ByPrimary with
    | None -> index
    | Some keys ->
        let mutable groups = index.Groups
        for k in keys do
            let group = (BPlusTree.tryFind k groups).Value
            groups <-
                if group.Count = 1 then BPlusTree.delete k groups
                else BPlusTree.insert k (BPlusTree.delete pk group) groups
        { index with Groups = groups; ByPrimary = BPlusTree.delete pk index.ByPrimary }

let private addEntries pk keys index =
    let mutable groups = index.Groups
    let mutable inserted = []
    for k in keys do
        let group =
            match BPlusTree.tryFind k groups with
            | Some group -> group
            | None -> BPlusTree.empty StorageKey.compare
        // Multiple equal elements of a multiEntry array contribute one entry.
        if (BPlusTree.tryFind pk group).IsNone then
            if index.Schema.Unique && group.Count > 0 then
                raise (ConstraintError ("A key already exists in unique index '" + index.Schema.Name + "'."))
            groups <- BPlusTree.insert k (BPlusTree.insert pk () group) groups
            inserted <- k :: inserted
    if inserted.IsEmpty then index
    else { index with Groups = groups; ByPrimary = BPlusTree.insert pk inserted index.ByPrimary }

let private clearRecords s =
    { s with Records = emptyRecords (); Indexes = Map.map (fun _ i -> emptyIndex i.Schema) s.Indexes }

let bounds range =
    match range with
    | All -> None, None
    | Only k -> Some k, Some k
    | LowerBound (k, _) -> Some k, None
    | UpperBound (k, _) -> None, Some k
    | Bound (l, u, _, _) -> Some l, Some u

/// Apply one op to a state (pure). Raises on a duplicate store or a missing store.
let apply (state: DbState) (op: Op) : DbState =
    let withStore name (s: StoreState) = { state with Stores = Map.add name s state.Stores }
    match op with
    | SetVersion v -> { state with Version = v }
    | CreateStore def ->
        if Map.containsKey def.Name state.Stores then
            failwithf "IdbLog: object store '%s' already exists" def.Name
        withStore def.Name { Def = def; Records = emptyRecords (); Indexes = Map.empty; NextKey = 1.0 }
    | DeleteStore name ->
        storeOf state name |> ignore
        { state with Stores = Map.remove name state.Stores }
    | CreateIndex (name, schema, rows) ->
        let s = storeOf state name
        if s.Indexes.ContainsKey schema.Name then raise (ConstraintError "Index already exists.")
        let mutable index = emptyIndex schema
        for pk, keys in rows do
            index <- addEntries pk keys index
        withStore name { s with Indexes = s.Indexes.Add(schema.Name, index) }
    | DeleteIndex (name, index) ->
        let s = storeOf state name
        withStore name { s with Indexes = s.Indexes.Remove index }
    | Put (name, key, value)
    | PutIndexed (name, key, value, _) ->
        let s = storeOf state name
        let keys = match op with PutIndexed (_, _, _, keys) -> keys | _ -> Map.empty
        if keys.Count <> s.Indexes.Count then failwith "IdbLog: index schema changed"
        let indexes =
            s.Indexes |> Map.map (fun n index ->
                removeEntries key index |> addEntries key keys.[n])
        let next =
            match key with
            | NumberKey n when s.Def.AutoIncrement && n >= s.NextKey ->
                if n >= maxKeyGenerator then Double.PositiveInfinity else Math.Floor n + 1.0
            | _ -> s.NextKey
        withStore name { s with Records = BPlusTree.insert key value s.Records; Indexes = indexes; NextKey = next }
    | DeleteRange (name, All)
    | Clear name -> withStore name (clearRecords (storeOf state name))
    | DeleteRange (name, range) ->
        let s = storeOf state name
        let lower, upper = bounds range
        let mutable records = s.Records
        let mutable indexes = s.Indexes
        for k, _ in BPlusTree.range lower upper s.Records do
            if StorageKey.contains range k then
                records <- BPlusTree.delete k records
                indexes <- indexes |> Map.map (fun _ i -> removeEntries k i)
        withStore name { s with Records = records; Indexes = indexes }
    | SetNextKey (name, n) ->
        let s = storeOf state name
        withStore name { s with NextKey = n }

// =========================================================================
// Pure-F# little-endian encoding & CRC-32
// =========================================================================

let private crcTable =
    Array.init 256 (fun i ->
        let mutable c = uint32 i
        for _ in 0 .. 7 do
            c <- if c &&& 1u <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1
        c)

/// CRC-32 (IEEE) of a byte range.
let private crc32 (buf: byte[]) (off: int) (len: int) : uint32 =
    let mutable c = 0xFFFFFFFFu
    for i in off .. off + len - 1 do
        c <- crcTable.[int ((c ^^^ uint32 buf.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
    c ^^^ 0xFFFFFFFFu

let private readI32LE (buf: byte[]) (pos: int) : int =
    int buf.[pos]
    ||| (int buf.[pos + 1] <<< 8)
    ||| (int buf.[pos + 2] <<< 16)
    ||| (int buf.[pos + 3] <<< 24)

let private readU32LE (buf: byte[]) (pos: int) : uint32 =
    uint32 buf.[pos]
    ||| (uint32 buf.[pos + 1] <<< 8)
    ||| (uint32 buf.[pos + 2] <<< 16)
    ||| (uint32 buf.[pos + 3] <<< 24)

let private readI64LE (buf: byte[]) (pos: int) : int64 =
    let mutable v = 0L
    for i in 0 .. 7 do
        v <- v ||| (int64 buf.[pos + i] <<< (i * 8))
    v

let private patchI32LE (buf: byte[]) (pos: int) (v: int) =
    buf.[pos] <- byte (v &&& 0xFF)
    buf.[pos + 1] <- byte ((v >>> 8) &&& 0xFF)
    buf.[pos + 2] <- byte ((v >>> 16) &&& 0xFF)
    buf.[pos + 3] <- byte ((v >>> 24) &&& 0xFF)

let private patchU32LE (buf: byte[]) (pos: int) (v: uint32) =
    buf.[pos] <- byte (v &&& 0xFFu)
    buf.[pos + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[pos + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[pos + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private magic = [| 0x49uy; 0x44uy; 0x42uy; 0x4Cuy |] // "IDBL"
let private formatVersion = 1

let private writeByte (w: ResizeArray<byte>) (b: byte) = w.Add(b)
let private writeBool (w: ResizeArray<byte>) (b: bool) = w.Add(if b then 1uy else 0uy)

let private writeI32 (w: ResizeArray<byte>) (v: int) =
    w.Add(byte (v &&& 0xFF))
    w.Add(byte ((v >>> 8) &&& 0xFF))
    w.Add(byte ((v >>> 16) &&& 0xFF))
    w.Add(byte ((v >>> 24) &&& 0xFF))

let private writeU32 (w: ResizeArray<byte>) (v: uint32) =
    w.Add(byte (v &&& 0xFFu))
    w.Add(byte ((v >>> 8) &&& 0xFFu))
    w.Add(byte ((v >>> 16) &&& 0xFFu))
    w.Add(byte ((v >>> 24) &&& 0xFFu))

let private writeI64 (w: ResizeArray<byte>) (v: int64) =
    for i in 0 .. 7 do
        w.Add(byte ((v >>> (i * 8)) &&& 0xFFL))

let private writeFloat (w: ResizeArray<byte>) (v: float) =
    writeI64 w (BitConverter.DoubleToInt64Bits(v))

let private writeRaw (w: ResizeArray<byte>) (b: byte[]) =
    for i in 0 .. b.Length - 1 do
        w.Add(b.[i])

let private putBytes (w: ResizeArray<byte>) (b: byte[]) =
    writeI32 w b.Length
    writeRaw w b

let private putStr (w: ResizeArray<byte>) (s: string) = putBytes w (Storage.StorageKey.utf8Encode s)
let private putKey (w: ResizeArray<byte>) (k: DbKey) = putBytes w (StorageKey.serialize k)

let private putKeyPath (w: ResizeArray<byte>) (kp: KeyPathSpec) =
    match kp with
    | NoPath -> writeByte w 0uy
    | PathOf p -> writeByte w 1uy; putStr w p
    | PathsOf ps ->
        writeByte w 2uy
        writeI32 w (List.length ps)
        for p in ps do putStr w p

let private putRange (w: ResizeArray<byte>) (r: KeyRange) =
    match r with
    | Only k -> writeByte w 0uy; putKey w k
    | LowerBound (k, o) -> writeByte w 1uy; putKey w k; writeBool w o
    | UpperBound (k, o) -> writeByte w 2uy; putKey w k; writeBool w o
    | Bound (l, u, lo, uo) ->
        writeByte w 3uy; putKey w l; putKey w u; writeBool w lo; writeBool w uo
    | All -> writeByte w 4uy

let private putOp (w: ResizeArray<byte>) (op: Op) =
    let putKeys (keys: DbKey list) =
        writeI32 w keys.Length
        for key in keys do putKey w key
    match op with
    | SetVersion v -> writeByte w 1uy; writeI64 w v
    | CreateStore d ->
        writeByte w 2uy; putStr w d.Name; putKeyPath w d.KeyPath; writeBool w d.AutoIncrement
    | DeleteStore n -> writeByte w 3uy; putStr w n
    | Put (n, k, v) -> writeByte w 4uy; putStr w n; putKey w k; putBytes w v
    | DeleteRange (n, r) -> writeByte w 5uy; putStr w n; putRange w r
    | Clear n -> writeByte w 6uy; putStr w n
    | SetNextKey (n, x) -> writeByte w 7uy; putStr w n; writeFloat w x
    | CreateIndex (n, d, rows) ->
        writeByte w 8uy; putStr w n; putStr w d.Name; putKeyPath w d.KeyPath
        writeBool w d.MultiEntry; writeBool w d.Unique; writeI32 w rows.Length
        for pk, keys in rows do putKey w pk; putKeys keys
    | DeleteIndex (n, i) -> writeByte w 9uy; putStr w n; putStr w i
    | PutIndexed (n, k, v, indexes) ->
        writeByte w 10uy; putStr w n; putKey w k; putBytes w v; writeI32 w indexes.Count
        for KeyValue (i, keys) in indexes do putStr w i; putKeys keys

/// A framed record (length, checksum, payload) holding the ops.
let private encodeRecord (ops: Op list) : byte[] =
    let w = ResizeArray<byte>()
    writeI32 w 0
    writeU32 w 0u
    writeI32 w (List.length ops)
    for op in ops do putOp w op
    let buf = w.ToArray()
    let payloadLen = buf.Length - 8
    patchI32LE buf 0 payloadLen
    patchU32LE buf 4 (crc32 buf 8 payloadLen)
    buf

let private encodeHeader (name: string) : byte[] =
    let w = ResizeArray<byte>()
    writeRaw w magic
    writeI32 w formatVersion
    putStr w name
    w.ToArray()

/// Bounds-checked reader over a byte range; raises FormatException past the end.
type private Reader(buf: byte[], start: int, limit: int) =
    let mutable pos = start
    member _.Pos = pos
    member private _.Need(n: int) =
        if n < 0 || n > limit - pos then raise (FormatException "IdbLog: truncated data")
    member r.Byte() : byte =
        r.Need 1
        let b = buf.[pos]
        pos <- pos + 1
        b
    member r.Int32() : int =
        r.Need 4
        let v = readI32LE buf pos
        pos <- pos + 4
        v
    member r.Int64() : int64 =
        r.Need 8
        let v = readI64LE buf pos
        pos <- pos + 8
        v
    member r.Float() : float = BitConverter.Int64BitsToDouble(r.Int64())
    member r.Bool() : bool = r.Byte() <> 0uy
    member r.Bytes() : byte[] =
        let n = r.Int32()
        r.Need n
        let b = Array.sub buf pos n
        pos <- pos + n
        b
    member r.Str() : string =
        let b = r.Bytes()
        Storage.StorageKey.utf8Decode b 0 b.Length
    member r.Key() : DbKey =
        let b = r.Bytes()
        let (k, next) = StorageKey.deserialize b 0
        if next <> b.Length then raise (FormatException "IdbLog: bad key")
        k

let private getKeyPath (r: Reader) : KeyPathSpec =
    match r.Byte() with
    | 0uy -> NoPath
    | 1uy -> PathOf (r.Str())
    | 2uy ->
        let n = r.Int32()
        if n < 0 then raise (FormatException "IdbLog: bad key path")
        PathsOf [ for _ in 1 .. n -> r.Str() ]
    | t -> raise (FormatException (sprintf "IdbLog: bad key path tag %d" t))

let private getRange (r: Reader) : KeyRange =
    match r.Byte() with
    | 0uy -> Only (r.Key())
    | 1uy -> let k = r.Key() in LowerBound (k, r.Bool())
    | 2uy -> let k = r.Key() in UpperBound (k, r.Bool())
    | 3uy ->
        let l = r.Key()
        let u = r.Key()
        let lo = r.Bool()
        let uo = r.Bool()
        Bound (l, u, lo, uo)
    | 4uy -> All
    | t -> raise (FormatException (sprintf "IdbLog: bad range tag %d" t))

let private getOp (r: Reader) : Op =
    let count () =
        let n = r.Int32()
        if n < 0 then raise (FormatException "IdbLog: bad index count")
        n
    let keys () = [ for _ in 1 .. count () -> r.Key() ]
    match r.Byte() with
    | 1uy -> SetVersion (r.Int64())
    | 2uy ->
        let n = r.Str()
        let kp = getKeyPath r
        CreateStore { Name = n; KeyPath = kp; AutoIncrement = r.Bool() }
    | 3uy -> DeleteStore (r.Str())
    | 4uy ->
        let n = r.Str()
        let k = r.Key()
        Put (n, k, r.Bytes())
    | 5uy -> let n = r.Str() in DeleteRange (n, getRange r)
    | 6uy -> Clear (r.Str())
    | 7uy -> let n = r.Str() in SetNextKey (n, r.Float())
    | 8uy ->
        let n = r.Str()
        let d = { Name = r.Str(); KeyPath = getKeyPath r; MultiEntry = r.Bool(); Unique = r.Bool() }
        CreateIndex (n, d, [ for _ in 1 .. count () -> r.Key(), keys () ])
    | 9uy -> DeleteIndex (r.Str(), r.Str())
    | 10uy ->
        let n = r.Str()
        let k = r.Key()
        let v = r.Bytes()
        PutIndexed (n, k, v, [ for _ in 1 .. count () -> r.Str(), keys () ] |> Map.ofList)
    | t -> raise (FormatException (sprintf "IdbLog: bad op tag %d" t))

/// Parse the header; returns the stored name and the offset of the first record.
let private parseHeader (buf: byte[]) : string * int =
    let r = Reader(buf, 0, buf.Length)
    try
        for m in magic do
            if r.Byte() <> m then raise (FormatException "IdbLog: bad magic")
        let v = r.Int32()
        if v <> formatVersion then raise (FormatException (sprintf "IdbLog: unsupported format version %d" v))
        let name = r.Str()
        (name, r.Pos)
    with :? FormatException as e -> failwith e.Message

/// Replay every intact record from `start`; returns the state and the end offset of the last intact record.
let private replay (buf: byte[]) (start: int) : DbState * int =
    let mutable state = emptyState
    let mutable pos = start
    let mutable go = true
    while go do
        if buf.Length - pos < 8 then go <- false
        else
            let len = readI32LE buf pos
            let crc = readU32LE buf (pos + 4)
            if len < 4 || len > buf.Length - pos - 8 || crc32 buf (pos + 8) len <> crc then go <- false
            else
                let ops =
                    try
                        let r = Reader(buf, pos + 8, pos + 8 + len)
                        let n = r.Int32()
                        if n < 0 then raise (FormatException "IdbLog: bad op count")
                        let ops = [ for _ in 1 .. n -> getOp r ]
                        if r.Pos <> pos + 8 + len then raise (FormatException "IdbLog: trailing bytes in record")
                        ops
                    with :? FormatException as e -> failwithf "IdbLog: corrupt record at offset %d: %s" pos e.Message
                state <-
                    try List.fold apply state ops
                    with e -> failwithf "IdbLog: record at offset %d does not apply: %s" pos e.Message
                pos <- pos + 8 + len
    (state, pos)

/// Ops that recreate a state from nothing.
let private snapshotOps (st: DbState) : Op list =
    [ yield SetVersion st.Version
      for KeyValue (_, s) in st.Stores do
          yield CreateStore s.Def
          yield SetNextKey (s.Def.Name, s.NextKey)
          for (k, v) in BPlusTree.toSeq s.Records do
              yield Put (s.Def.Name, k, v)
          for KeyValue (_, i) in s.Indexes do
              yield CreateIndex (s.Def.Name, i.Schema, List.ofSeq (BPlusTree.toSeq i.ByPrimary)) ]

/// Rough size of the snapshot record of a state.
let private estimateSnapshotBytes (st: DbState) : int64 =
    let mutable total = 64L
    for KeyValue (n, s) in st.Stores do
        total <- total + 64L + int64 (Storage.StorageKey.utf8ByteCount n)
        for (k, v) in BPlusTree.toSeq s.Records do
            total <- total + 32L + int64 (StorageKey.serialize k).Length + int64 v.Length
        for KeyValue (_, i) in s.Indexes do
            for pk, keys in BPlusTree.toSeq i.ByPrimary do
                total <- total + 8L + int64 (StorageKey.serialize pk).Length
                for k in keys do total <- total + 4L + int64 (StorageKey.serialize k).Length
    total

/// Encode a complete database snapshot (header + single atomic record).
let encodeSnapshot (name: string) (st: DbState) : byte[] =
    let header = encodeHeader name
    let record = encodeRecord (snapshotOps st)
    Array.append header record

/// Replay a complete log buffer for a named database; returns (state, validEndOffset).
let replayBuffer (name: string) (buf: byte[]) : DbState * int =
    let (stored, start) = parseHeader buf
    if stored <> name then
        failwithf "IdbLog: log is for database '%s', not '%s'" stored name
    replay buf start

let private hex (bytes: byte[]) (chars: int) =
    Storage.Sha256.toHexLower(bytes).Substring(0, chars)

let private minCompactBytes = 1024L * 1024L

// =========================================================================
// BlockBlobStore-backed database handle (portable: .NET & RBT)
// =========================================================================

/// Blob key for a database log inside a BlockBlobStore.
let blobKeyFor (origin: string) (name: string) : string =
    let h (s: string) = Storage.Sha256.hashUtf8 s
    sprintf "%s/%s.idbl" (hex (h origin) 16) (hex (h name) 32)

/// True if the database's log blob exists in the BlockBlobStore.
let existsOnBlob (blobs: BlockBlobStore) (origin: string) (name: string) : bool =
    (blobs.Read(blobKeyFor origin name)).IsSome

/// Delete a database's log blob from the BlockBlobStore.
let deleteOnBlob (blobs: BlockBlobStore) (origin: string) (name: string) : unit =
    blobs.Delete(blobKeyFor origin name)

/// Name and version of every readable database of an origin in a BlockBlobStore.
let listOnBlob (blobs: BlockBlobStore) (origin: string) : (string * int64) list =
    let prefix = hex (Storage.Sha256.hashUtf8 origin) 16 + "/"
    [ for k in blobs.ListKeys() do
          if k.StartsWith(prefix) && k.EndsWith(".idbl") then
              match blobs.Read(k) with
              | Some buf ->
                  let entry =
                      try
                          let (n, start) = parseHeader buf
                          let (st, _) = replay buf start
                          Some (n, st.Version)
                      with _ -> None
                  match entry with
                  | Some e -> yield e
                  | None -> ()
              | None -> () ]

/// An open database backed by a BlockBlobStore (zero System.IO).
type BlobDatabase =
    private
        { DbName: string
          BlobKey: string
          Blobs: BlockBlobStore
          mutable State: DbState
          mutable ByteLen: int64
          mutable NextCompactCheck: int64 }

let nameBlob (db: BlobDatabase) : string = db.DbName
let stateBlob (db: BlobDatabase) : DbState = db.State

/// Open (or create) a database log in a BlockBlobStore.
let openOrCreateOnBlob (blobs: BlockBlobStore) (origin: string) (name: string) : BlobDatabase =
    let key = blobKeyFor origin name
    let header = encodeHeader name
    match blobs.Read(key) with
    | None ->
        blobs.Write(key, header)
        { DbName = name; BlobKey = key; Blobs = blobs; State = emptyState; ByteLen = int64 header.Length; NextCompactCheck = minCompactBytes }
    | Some buf ->
        let isFresh =
            buf.Length < header.Length
            && Array.forall2 (=) buf (Array.sub header 0 buf.Length)
        if isFresh then
            blobs.Write(key, header)
            { DbName = name; BlobKey = key; Blobs = blobs; State = emptyState; ByteLen = int64 header.Length; NextCompactCheck = minCompactBytes }
        else
            let (st, validEnd) = replayBuffer name buf
            if validEnd < buf.Length then
                blobs.Write(key, Array.sub buf 0 validEnd)
            { DbName = name; BlobKey = key; Blobs = blobs; State = st; ByteLen = int64 validEnd; NextCompactCheck = minCompactBytes }

/// Rewrite a blob-backed log as header plus one snapshot record.
let compactBlob (db: BlobDatabase) : unit =
    let snap = encodeSnapshot db.DbName db.State
    db.Blobs.Write(db.BlobKey, snap)
    db.ByteLen <- int64 snap.Length
    db.NextCompactCheck <- minCompactBytes

/// Validate ops against the state, append as one checksummed record to the blob, then update state.
let commitBlob (db: BlobDatabase) (ops: Op list) : unit =
    if not ops.IsEmpty then
        let next = List.fold apply db.State ops
        let record = encodeRecord ops
        db.Blobs.Append(db.BlobKey, record)
        db.State <- next
        db.ByteLen <- db.ByteLen + int64 record.Length
        if db.ByteLen > minCompactBytes && db.ByteLen >= db.NextCompactCheck then
            if db.ByteLen > 4L * estimateSnapshotBytes next then compactBlob db
            else db.NextCompactCheck <- db.ByteLen + db.ByteLen / 2L

// =========================================================================
// File-backed database handle (.NET / Linux)
// =========================================================================

#if !RBT
/// An open database: its log file and the state replayed from it.
type Database =
    private
        { DbName: string
          Path: string
          mutable State: DbState
          mutable Stream: FileStream
          mutable NextCompactCheck: int64 }

/// The database's name.
let name (db: Database) : string = db.DbName

/// The current state.
let state (db: Database) : DbState = db.State

/// Log file path of a database; names and origins are hashed, never used raw.
let pathFor (baseDir: string) (origin: string) (name: string) : string =
    let h (s: string) = Storage.Sha256.hashUtf8 s
    Path.Combine(baseDir, hex (h origin) 16, hex (h name) 32 + ".idblog")

/// True if the database's log file exists.
let exists (baseDir: string) (origin: string) (name: string) : bool =
    File.Exists(pathFor baseDir origin name)

let private readAll (fs: FileStream) : byte[] =
    fs.Seek(0L, SeekOrigin.Begin) |> ignore
    let len = int fs.Length
    let buf = Array.zeroCreate len
    let mutable got = 0
    while got < len do
        let n = fs.Read(buf, got, len - got)
        if n = 0 then failwith "IdbLog: unexpected end of file"
        got <- got + n
    buf

/// Open (or create) the log: verify the header, replay, cut a torn tail.
let openOrCreate (baseDir: string) (origin: string) (name: string) : Database =
    let path = pathFor baseDir origin name
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    let tmp = path + ".tmp"
    if File.Exists tmp then File.Delete tmp
    let fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)
    try
        let header = encodeHeader name
        let buf = readAll fs
        let isFresh =
            buf.Length < header.Length
            && Array.forall2 (=) buf (Array.sub header 0 buf.Length)
        let st =
            if isFresh then
                fs.SetLength 0L
                fs.Write(header, 0, header.Length)
                fs.Flush true
                emptyState
            else
                let (stored, start) = parseHeader buf
                if stored <> name then failwithf "IdbLog: file is for database '%s', not '%s'" stored name
                let (st, validEnd) = replay buf start
                if int64 validEnd < fs.Length then
                    fs.SetLength(int64 validEnd)
                    fs.Flush true
                st
        fs.Seek(0L, SeekOrigin.End) |> ignore
        { DbName = name; Path = path; State = st; Stream = fs; NextCompactCheck = minCompactBytes }
    with _ ->
        fs.Dispose()
        reraise ()

/// Rewrite the log as header plus one record recreating the current state.
let compact (db: Database) : unit =
    let tmp = db.Path + ".tmp"
    let header = encodeHeader db.DbName
    let record = encodeRecord (snapshotOps db.State)
    (use t = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)
     t.Write(header, 0, header.Length)
     t.Write(record, 0, record.Length)
     t.Flush true)
    db.Stream.Dispose()
    File.Move(tmp, db.Path, true)
    let fs = new FileStream(db.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)
    fs.Seek(0L, SeekOrigin.End) |> ignore
    db.Stream <- fs
    db.NextCompactCheck <- minCompactBytes

/// Validate ops against the state, append them as one record with fsync, then update the state.
let commit (db: Database) (ops: Op list) : unit =
    if not ops.IsEmpty then
        let next = List.fold apply db.State ops
        let record = encodeRecord ops
        let before = db.Stream.Length
        try
            db.Stream.Write(record, 0, record.Length)
            db.Stream.Flush true
        with _ ->
            (try
                db.Stream.SetLength before
                db.Stream.Seek(0L, SeekOrigin.End) |> ignore
             with _ -> ())
            reraise ()
        db.State <- next
        let len = db.Stream.Length
        if len > minCompactBytes && len >= db.NextCompactCheck then
            if len > 4L * estimateSnapshotBytes next then compact db
            else db.NextCompactCheck <- len + len / 2L

/// Close the log file.
let close (db: Database) : unit = db.Stream.Dispose()

/// Delete a database's log file (close it first).
let delete (baseDir: string) (origin: string) (name: string) : unit =
    let path = pathFor baseDir origin name
    if File.Exists path then File.Delete path

/// Name and version of every readable database of an origin.
let list (baseDir: string) (origin: string) : (string * int64) list =
    let dir = Path.GetDirectoryName(pathFor baseDir origin "")
    if not (Directory.Exists dir) then []
    else
        [ for f in Directory.GetFiles(dir, "*.idblog") do
              let entry =
                  try
                      use fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                      let buf = readAll fs
                      let (n, start) = parseHeader buf
                      let (st, _) = replay buf start
                      Some (n, st.Version)
                  with _ -> None
              match entry with
              | Some e -> yield e
              | None -> () ]
#endif

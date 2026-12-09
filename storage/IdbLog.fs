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
///   str = int32 byte length | UTF-8;  key = int32 length | StorageKey.serialize bytes;
///   value = int32 length | bytes;  storeDef = str | keyPath | byte autoIncrement
///   keyPath = tag (0 none, 1 one str, 2 int32 count + str*)
///   range = tag (0 Only key, 1 Lower key open, 2 Upper key open, 3 Bound lower upper lowerOpen upperOpen, 4 All)
/// A record is the unit of atomicity: a torn or corrupt tail ends the replay and is cut off.
module Storage.IdbLog

open System
open System.IO
open System.Text
open System.Security.Cryptography
open Storage.StorageKey
open Storage.BPlusTree

/// How a store derives its keys from values.
type KeyPathSpec =
    | NoPath
    | PathOf of string
    | PathsOf of string list

/// Static definition of an object store.
type StoreDef = { Name: string; KeyPath: KeyPathSpec; AutoIncrement: bool }

/// Contents of one object store; NextKey is the key generator's next number.
type StoreState =
    { Def: StoreDef
      Records: BPlusTree<DbKey, byte[]>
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

/// The state of a database with no history.
let emptyState : DbState = { Version = 0L; Stores = Map.empty }

let private maxKeyGenerator = 9007199254740992.0

let private storeOf (state: DbState) (name: string) =
    match Map.tryFind name state.Stores with
    | Some s -> s
    | None -> failwithf "IdbLog: no such object store '%s'" name

let private emptyRecords () : BPlusTree<DbKey, byte[]> = BPlusTree.empty StorageKey.compare

/// Apply one op to a state (pure). Raises on a duplicate store or a missing store.
let apply (state: DbState) (op: Op) : DbState =
    let withStore name (s: StoreState) = { state with Stores = Map.add name s state.Stores }
    match op with
    | SetVersion v -> { state with Version = v }
    | CreateStore def ->
        if Map.containsKey def.Name state.Stores then
            failwithf "IdbLog: object store '%s' already exists" def.Name
        withStore def.Name { Def = def; Records = emptyRecords (); NextKey = 1.0 }
    | DeleteStore name ->
        storeOf state name |> ignore
        { state with Stores = Map.remove name state.Stores }
    | Put (name, key, value) ->
        let s = storeOf state name
        let next =
            match key with
            | NumberKey n when s.Def.AutoIncrement && n >= s.NextKey ->
                min (Math.Floor n + 1.0) maxKeyGenerator
            | _ -> s.NextKey
        withStore name { s with Records = BPlusTree.insert key value s.Records; NextKey = next }
    | DeleteRange (name, range) ->
        let s = storeOf state name
        let records =
            match range with
            | All -> emptyRecords ()
            | _ ->
                BPlusTree.toSeq s.Records
                |> Seq.filter (fun (k, _) -> StorageKey.contains range k)
                |> Seq.toList
                |> List.fold (fun t (k, _) -> BPlusTree.delete k t) s.Records
        withStore name { s with Records = records }
    | Clear name ->
        let s = storeOf state name
        withStore name { s with Records = emptyRecords () }
    | SetNextKey (name, n) ->
        let s = storeOf state name
        withStore name { s with NextKey = n }

// =========================================================================
// Encoding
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

let private magic = Encoding.ASCII.GetBytes "IDBL"
let private formatVersion = 1

let private putBytes (w: BinaryWriter) (b: byte[]) =
    w.Write(b.Length)
    w.Write(b)

let private putStr (w: BinaryWriter) (s: string) = putBytes w (Encoding.UTF8.GetBytes s)
let private putKey (w: BinaryWriter) (k: DbKey) = putBytes w (StorageKey.serialize k)

let private putKeyPath (w: BinaryWriter) (kp: KeyPathSpec) =
    match kp with
    | NoPath -> w.Write(0uy)
    | PathOf p -> w.Write(1uy); putStr w p
    | PathsOf ps ->
        w.Write(2uy)
        w.Write(List.length ps)
        for p in ps do putStr w p

let private putRange (w: BinaryWriter) (r: KeyRange) =
    match r with
    | Only k -> w.Write(0uy); putKey w k
    | LowerBound (k, o) -> w.Write(1uy); putKey w k; w.Write(o)
    | UpperBound (k, o) -> w.Write(2uy); putKey w k; w.Write(o)
    | Bound (l, u, lo, uo) ->
        w.Write(3uy); putKey w l; putKey w u; w.Write(lo); w.Write(uo)
    | All -> w.Write(4uy)

let private putOp (w: BinaryWriter) (op: Op) =
    match op with
    | SetVersion v -> w.Write(1uy); w.Write(v)
    | CreateStore d ->
        w.Write(2uy); putStr w d.Name; putKeyPath w d.KeyPath; w.Write(d.AutoIncrement)
    | DeleteStore n -> w.Write(3uy); putStr w n
    | Put (n, k, v) -> w.Write(4uy); putStr w n; putKey w k; putBytes w v
    | DeleteRange (n, r) -> w.Write(5uy); putStr w n; putRange w r
    | Clear n -> w.Write(6uy); putStr w n
    | SetNextKey (n, x) -> w.Write(7uy); putStr w n; w.Write(x)

/// A framed record (length, checksum, payload) holding the ops.
let private encodeRecord (ops: Op list) : byte[] =
    use ms = new MemoryStream()
    use w = new BinaryWriter(ms)
    w.Write(0)
    w.Write(0u)
    w.Write(List.length ops)
    for op in ops do putOp w op
    w.Flush()
    let buf = ms.ToArray()
    let payloadLen = buf.Length - 8
    BitConverter.TryWriteBytes(Span<byte>(buf, 0, 4), payloadLen) |> ignore
    BitConverter.TryWriteBytes(Span<byte>(buf, 4, 4), crc32 buf 8 payloadLen) |> ignore
    buf

let private encodeHeader (name: string) : byte[] =
    use ms = new MemoryStream()
    use w = new BinaryWriter(ms)
    w.Write(magic)
    w.Write(formatVersion)
    putStr w name
    w.Flush()
    ms.ToArray()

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
        let v = BitConverter.ToInt32(buf, pos)
        pos <- pos + 4
        v
    member r.Int64() : int64 =
        r.Need 8
        let v = BitConverter.ToInt64(buf, pos)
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
    member r.Str() : string = Encoding.UTF8.GetString(r.Bytes())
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
            let len = BitConverter.ToInt32(buf, pos)
            let crc = BitConverter.ToUInt32(buf, pos + 4)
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

// =========================================================================
// Database handle
// =========================================================================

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

let private hex (bytes: byte[]) (chars: int) =
    Convert.ToHexString(bytes).ToLowerInvariant().Substring(0, chars)

/// Log file path of a database; names and origins are hashed, never used raw.
let pathFor (baseDir: string) (origin: string) (name: string) : string =
    let h (s: string) = SHA256.HashData(Encoding.UTF8.GetBytes s)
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

let private minCompactBytes = 1024L * 1024L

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

/// Ops that recreate a state from nothing.
let private snapshotOps (st: DbState) : Op list =
    [ yield SetVersion st.Version
      for KeyValue (_, s) in st.Stores do
          yield CreateStore s.Def
          yield SetNextKey (s.Def.Name, s.NextKey)
          for (k, v) in BPlusTree.toSeq s.Records do
              yield Put (s.Def.Name, k, v) ]

/// Rough size of the snapshot record of a state.
let private estimateSnapshotBytes (st: DbState) : int64 =
    let mutable total = 64L
    for KeyValue (n, s) in st.Stores do
        total <- total + 64L + int64 (Encoding.UTF8.GetByteCount n)
        for (k, v) in BPlusTree.toSeq s.Records do
            total <- total + 32L + int64 (StorageKey.serialize k).Length + int64 v.Length
    total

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

/// Page-based persistence with write-ahead log for crash safety.
/// Serializes B+ trees to disk or any IBlockDevice and recovers them.
module Storage.StoragePage

open System
#if !RBT
open System.IO
#endif
open Storage.StorageKey
open Storage.BPlusTree
open Storage.BlockDevice

// =========================================================================
// Constants and types
// =========================================================================

[<Literal>]
let PageSize = 4096

type PageId = int

type PageType =
    | LeafPage
    | InternalPage
    | OverflowPage
    | FreePage

type StorageFile = {
    FilePath: string
    Device: IBlockDevice
    OwnsDevice: bool
    mutable PageCount: int
    mutable Closed: bool
}

/// Write-ahead log entry
type WalEntry =
    | WritePages of (PageId * byte array) list
    | Commit
    | Checkpoint

// =========================================================================
// Pure-F# little-endian helpers (shared by .NET and RBT)
// =========================================================================

let private writeU16LE (buf: ResizeArray<byte>) (v: uint16) =
    buf.Add(byte (v &&& 0xFFus))
    buf.Add(byte ((v >>> 8) &&& 0xFFus))

let private writeI32LE (buf: ResizeArray<byte>) (v: int) =
    buf.Add(byte (v &&& 0xFF))
    buf.Add(byte ((v >>> 8) &&& 0xFF))
    buf.Add(byte ((v >>> 16) &&& 0xFF))
    buf.Add(byte ((v >>> 24) &&& 0xFF))

let private writeBytes (buf: ResizeArray<byte>) (src: byte[]) =
    for i in 0 .. src.Length - 1 do
        buf.Add(src.[i])

let private readU16LE (data: byte[]) (pos: int) : uint16 =
    uint16 data.[pos] ||| (uint16 data.[pos + 1] <<< 8)

let private readI32LE (data: byte[]) (pos: int) : int =
    int data.[pos]
    ||| (int data.[pos + 1] <<< 8)
    ||| (int data.[pos + 2] <<< 16)
    ||| (int data.[pos + 3] <<< 24)

// =========================================================================
// Device / File operations
// =========================================================================

/// Open a storage handle backed directly by a caller-owned IBlockDevice.
/// closeFile flushes the device without disposing it so the caller can reopen it.
let openDevice (dev: IBlockDevice) : StorageFile =
    if dev.BlockSize <> PageSize then
        failwithf "StoragePage: expected block size %d, got %d" PageSize dev.BlockSize
    { FilePath = ""; Device = dev; OwnsDevice = false; PageCount = dev.BlockCount; Closed = false }

#if !RBT
let private ensureDir (path: string) =
    let dir = Path.GetDirectoryName(path)
    if dir <> null && dir <> "" && not (Directory.Exists(dir)) then
        Directory.CreateDirectory(dir) |> ignore

/// Open or create a storage file.
let openFile (path: string) : StorageFile =
    let dev = new FileBlockDevice(path)
    { FilePath = path; Device = dev; OwnsDevice = true; PageCount = dev.BlockCount; Closed = false }
#endif

/// Close a storage file or device handle (disposes owned devices; only flushes borrowed devices).
let closeFile (file: StorageFile) =
    if not file.Closed then
        file.Device.Flush()
        if file.OwnsDevice then
            file.Device.Dispose()
        file.Closed <- true

/// Read a page from the backing device.
let readPage (file: StorageFile) (pageId: PageId) : byte array =
    if file.Closed then failwith "StorageFile is closed"
    let buf = Array.zeroCreate PageSize
    if pageId >= 0 && pageId < file.Device.BlockCount then
        file.Device.ReadBlock pageId buf 0
    buf

/// Write a page to the backing device.
let writePage (file: StorageFile) (pageId: PageId) (data: byte array) =
    if file.Closed then failwith "StorageFile is closed"
    if pageId >= file.Device.BlockCount then
        file.Device.Resize(pageId + 1)
    if data.Length = PageSize then
        file.Device.WriteBlock pageId data 0
    else
        let buf = Array.zeroCreate PageSize
        let n = min data.Length PageSize
        Array.blit data 0 buf 0 n
        file.Device.WriteBlock pageId buf 0

/// Allocate a new page at end of device.
let allocPage (file: StorageFile) : PageId =
    if file.Closed then failwith "StorageFile is closed"
    let id = file.PageCount
    file.PageCount <- file.PageCount + 1
    if file.PageCount > file.Device.BlockCount then
        file.Device.Resize(file.PageCount)
    // Write an empty page to extend device
    writePage file id (Array.zeroCreate PageSize)
    id

/// Mark a page as free (just zero it out for now).
let freePage (file: StorageFile) (pageId: PageId) =
    writePage file pageId (Array.zeroCreate PageSize)

// =========================================================================
// WAL operations (.NET file-backed storage)
// =========================================================================

#if !RBT
let private walMagic = [| 0x57uy; 0x41uy; 0x4Cuy; 0x31uy |] // "WAL1"

let private writeInt (s: Stream) (v: int) =
    let bytes = BitConverter.GetBytes(v)
    s.Write(bytes, 0, 4)

let private readInt (s: Stream) : int option =
    let buf = Array.zeroCreate 4
    let n = s.Read(buf, 0, 4)
    if n < 4 then None
    else Some (BitConverter.ToInt32(buf, 0))

/// Append a WAL entry to the log file.
let walAppend (walPath: string) (entry: WalEntry) =
    ensureDir walPath
    use stream = new FileStream(walPath, FileMode.Append, FileAccess.Write, FileShare.Read)
    match entry with
    | WritePages pages ->
        stream.WriteByte(1uy) // tag: WritePages
        writeInt stream pages.Length
        for (pageId, data) in pages do
            writeInt stream pageId
            writeInt stream data.Length
            stream.Write(data, 0, data.Length)
    | Commit ->
        stream.WriteByte(2uy) // tag: Commit
        stream.Write(walMagic, 0, walMagic.Length)
    | Checkpoint ->
        stream.WriteByte(3uy) // tag: Checkpoint
    stream.Flush()

/// Read WAL entries for replay.
let private walRead (walPath: string) : WalEntry list =
    if not (File.Exists(walPath)) then []
    else
        let entries = ResizeArray<WalEntry>()
        use stream = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.Read)
        let mutable reading = true
        while reading && stream.Position < stream.Length do
            let tag = stream.ReadByte()
            if tag < 0 then reading <- false
            elif tag = 1 then // WritePages
                match readInt stream with
                | Some count ->
                    let pages = ResizeArray<PageId * byte array>()
                    let mutable ok = true
                    for _ in 1 .. count do
                        if ok then
                            match readInt stream, readInt stream with
                            | Some pid, Some len ->
                                let data = Array.zeroCreate len
                                let n = stream.Read(data, 0, len)
                                if n = len then pages.Add((pid, data))
                                else ok <- false
                            | _ -> ok <- false
                    if ok then entries.Add(WritePages(pages |> Seq.toList))
                    else reading <- false
                | None -> reading <- false
            elif tag = 2 then // Commit
                let magic = Array.zeroCreate 4
                let n = stream.Read(magic, 0, 4)
                if n = 4 && magic = walMagic then
                    entries.Add(Commit)
                else
                    reading <- false
            elif tag = 3 then // Checkpoint
                entries.Add(Checkpoint)
            else
                reading <- false
        entries |> Seq.toList

/// Replay committed-but-not-checkpointed WAL entries.
let walReplay (walPath: string) (file: StorageFile) =
    let entries = walRead walPath
    // Find last checkpoint, replay everything after it that's been committed
    let mutable lastCheckpoint = -1
    let indexed = entries |> List.mapi (fun i e -> (i, e))
    for (i, e) in indexed do
        match e with
        | Checkpoint -> lastCheckpoint <- i
        | _ -> ()
    let toReplay = indexed |> List.filter (fun (i, _) -> i > lastCheckpoint)
    // Collect page writes up to each Commit
    let mutable pendingWrites : (PageId * byte array) list = []
    for (_, entry) in toReplay do
        match entry with
        | WritePages pages -> pendingWrites <- pendingWrites @ pages
        | Commit ->
            for (pid, data) in pendingWrites do
                // Extend device if needed
                while file.PageCount <= pid do
                    allocPage file |> ignore
                writePage file pid data
            pendingWrites <- []
        | Checkpoint -> ()
    // Sync main device
    file.Device.Flush()

/// Checkpoint: truncate WAL after all entries have been applied.
let walCheckpoint (walPath: string) (_file: StorageFile) =
    if File.Exists(walPath) then
        File.Delete(walPath)
#endif

// =========================================================================
// Node serialization
// =========================================================================

// Page format:
// Byte 0: page type (0=leaf, 1=internal, 2=overflow, 3=free)
// Byte 1-2: count (little-endian uint16)
// Byte 3+: data

let private pageTypeTag (t: PageType) : byte =
    match t with
    | LeafPage -> 0uy
    | InternalPage -> 1uy
    | OverflowPage -> 2uy
    | FreePage -> 3uy

/// Serialize a B+ tree node to bytes.
/// May produce more bytes than one page (overflow handled by caller).
let serializeNode (node: Node<DbKey, byte array>) : byte array list =
    match node with
    | Leaf(keys, values, count) ->
        let buf = ResizeArray<byte>()
        buf.Add(pageTypeTag LeafPage)
        writeU16LE buf (uint16 count)
        for i in 0 .. count - 1 do
            let keyBytes = StorageKey.serialize keys.[i]
            writeU16LE buf (uint16 keyBytes.Length)
            writeBytes buf keyBytes
            let valBytes = values.[i]
            writeI32LE buf valBytes.Length
            writeBytes buf valBytes
        let data = buf.ToArray()
        // Split into page-sized chunks
        if data.Length <= PageSize then [data]
        else
            let pages = ResizeArray<byte array>()
            let mutable offset = 0
            while offset < data.Length do
                let chunkSize = min PageSize (data.Length - offset)
                let chunk = Array.zeroCreate PageSize
                Array.Copy(data, offset, chunk, 0, chunkSize)
                pages.Add(chunk)
                offset <- offset + chunkSize
            pages |> Seq.toList

    | Internal(keys, _children, count) ->
        // Internal nodes store keys and child page IDs
        // Child page IDs are set separately during persistence
        let buf = ResizeArray<byte>()
        buf.Add(pageTypeTag InternalPage)
        writeU16LE buf (uint16 count)
        // Placeholder for child page IDs (count+1 * 4 bytes)
        for _ in 0 .. count do
            writeI32LE buf 0
        for i in 0 .. count - 1 do
            let keyBytes = StorageKey.serialize keys.[i]
            writeU16LE buf (uint16 keyBytes.Length)
            writeBytes buf keyBytes
        [buf.ToArray()]

/// Deserialize a B+ tree leaf node from page data.
let deserializeLeaf (data: byte array) : DbKey array * byte array array * int =
    let count = int (readU16LE data 1)
    let keys = Array.zeroCreate count
    let values : byte array array = Array.zeroCreate count
    let mutable pos = 3
    for i in 0 .. count - 1 do
        let keyLen = int (readU16LE data pos)
        pos <- pos + 2
        let (key, _) = StorageKey.deserialize data pos
        keys.[i] <- key
        pos <- pos + keyLen
        let valLen = readI32LE data pos
        pos <- pos + 4
        let value = Array.init valLen (fun j -> data.[pos + j])
        values.[i] <- value
        pos <- pos + valLen
    (keys, values, count)

/// Deserialize a B+ tree internal node from page data.
/// Returns (keys, childPageIds, count).
let deserializeInternal (data: byte array) : DbKey array * PageId array * int =
    let count = int (readU16LE data 1)
    let childIds = Array.init (count + 1) (fun i -> readI32LE data (3 + i * 4))
    let keys = Array.zeroCreate count
    let mutable pos = 3 + (count + 1) * 4
    for i in 0 .. count - 1 do
        let keyLen = int (readU16LE data pos)
        pos <- pos + 2
        let (key, _) = StorageKey.deserialize data pos
        keys.[i] <- key
        pos <- pos + keyLen
    (keys, childIds, count)

/// Deserialize a node from page data.
let deserializeNode (data: byte array) : Node<DbKey, byte array> =
    match data.[0] with
    | 0uy -> // Leaf
        let (keys, values, count) = deserializeLeaf data
        Leaf(keys, values, count)
    | _ ->
        // Internal nodes need child loading — caller must handle
        let (keys, _, count) = deserializeInternal data
        // Create with empty children (caller fills them in)
        Internal(keys, Array.zeroCreate (count + 1), count)

// =========================================================================
// Tree persistence
// =========================================================================

/// Load entire tree from backing device, starting from a root page.
let loadTree (file: StorageFile) (rootPageId: PageId) : BPlusTree<DbKey, byte array> =
    let rec loadNode (pid: PageId) : Node<DbKey, byte array> =
        let data = readPage file pid
        match data.[0] with
        | 0uy -> // Leaf
            let (keys, values, count) = deserializeLeaf data
            Leaf(keys, values, count)
        | 1uy -> // Internal
            let (keys, childIds, count) = deserializeInternal data
            let children = Array.init (count + 1) (fun i -> loadNode childIds.[i])
            Internal(keys, children, count)
        | _ -> failwithf "Unknown page type at page %d" pid

    let rec countEntries (node: Node<DbKey, byte array>) : int =
        match node with
        | Leaf(_, _, count) -> count
        | Internal(_, children, count) ->
            let mutable total = 0
            for i in 0 .. count do
                total <- total + countEntries children.[i]
            total

    let root = loadNode rootPageId
    { Root = Some root; Count = countEntries root; Compare = StorageKey.compare }

/// Persist a tree to the backing device (using WAL for file-backed handles).
/// Returns the root page ID.
let persistTree (file: StorageFile) (_oldRoot: PageId option) (newTree: BPlusTree<DbKey, byte array>) : PageId =
    let pageWrites = ResizeArray<PageId * byte array>()

    let rec writeNode (node: Node<DbKey, byte array>) : PageId =
        match node with
        | Leaf(keys, values, count) ->
            let pages = serializeNode (Leaf(keys, values, count))
            let pid = allocPage file
            for i in 0 .. pages.Length - 1 do
                let actualPid = if i = 0 then pid else allocPage file
                pageWrites.Add((actualPid, pages.[i]))
            pid
        | Internal(keys, children, count) ->
            // First persist all children to get their page IDs
            let childPids = Array.init (count + 1) (fun i -> writeNode children.[i])
            // Now serialize internal node with actual child page IDs
            let pid = allocPage file
            let buf = ResizeArray<byte>()
            buf.Add(pageTypeTag InternalPage)
            writeU16LE buf (uint16 count)
            for i in 0 .. count do
                writeI32LE buf childPids.[i]
            for i in 0 .. count - 1 do
                let keyBytes = StorageKey.serialize keys.[i]
                writeU16LE buf (uint16 keyBytes.Length)
                writeBytes buf keyBytes
            pageWrites.Add((pid, buf.ToArray()))
            pid

    match newTree.Root with
    | None -> -1
    | Some root ->
        let rootPid = writeNode root
        #if !RBT
        if file.FilePath <> "" then
            let walPath = file.FilePath + ".wal"
            walAppend walPath (WritePages (pageWrites |> Seq.toList))
            walAppend walPath Commit
            for (pid, data) in pageWrites do
                writePage file pid data
            file.Device.Flush()
            walCheckpoint walPath file
        else
            for (pid, data) in pageWrites do
                writePage file pid data
            file.Device.Flush()
        #else
        for (pid, data) in pageWrites do
            writePage file pid data
        file.Device.Flush()
        #endif
        rootPid

// =========================================================================
// Database metadata
// =========================================================================

/// Database metadata stored as simple JSON.
type DbMeta = {
    Version: int
    StoreNames: string list
    RootPageIds: Map<string, PageId>
    AutoIncrementKeys: Map<string, float>
    KeyPaths: Map<string, string>         // storeName → keyPath
    AutoIncrementFlags: Map<string, bool> // storeName → autoIncrement flag
}

let private defaultMeta = {
    Version = 0
    StoreNames = []
    RootPageIds = Map.empty
    AutoIncrementKeys = Map.empty
    KeyPaths = Map.empty
    AutoIncrementFlags = Map.empty
}

/// Serialize metadata to JSON.
let serializeMeta (meta: DbMeta) : string =
    let storeList = meta.StoreNames |> List.map (sprintf "\"%s\"") |> String.concat ","
    let rootList =
        meta.RootPageIds
        |> Map.toList
        |> List.map (fun (k, v) -> sprintf "\"%s\":%d" k v)
        |> String.concat ","
    let autoList =
        meta.AutoIncrementKeys
        |> Map.toList
        |> List.map (fun (k, v) -> sprintf "\"%s\":%g" k v)
        |> String.concat ","
    let keyPathList =
        meta.KeyPaths
        |> Map.toList
        |> List.map (fun (k, v) -> sprintf "\"%s\":\"%s\"" k v)
        |> String.concat ","
    let autoIncList =
        meta.AutoIncrementFlags
        |> Map.toList
        |> List.filter snd  // only write true entries
        |> List.map (fun (k, _) -> sprintf "\"%s\":true" k)
        |> String.concat ","
    sprintf "{\"version\":%d,\"stores\":[%s],\"roots\":{%s},\"autoKeys\":{%s},\"keyPaths\":{%s},\"autoInc\":{%s}}"
        meta.Version storeList rootList autoList keyPathList autoIncList

/// Deserialize metadata from JSON (simple parsing).
let deserializeMeta (json: string) : DbMeta =
    try
        // Extract version
        let version =
            let idx = json.IndexOf("\"version\":")
            if idx >= 0 then
                let start = idx + 10
                let mutable endIdx = start
                while endIdx < json.Length && (Char.IsDigit(json.[endIdx]) || json.[endIdx] = '-') do
                    endIdx <- endIdx + 1
                match StorageKey.tryParseInt32 (json.Substring(start, endIdx - start)) with
                | Some v -> v
                | None -> 0
            else 0

        // Extract store names
        let stores =
            let idx = json.IndexOf("\"stores\":[")
            if idx >= 0 then
                let start = idx + 10
                let endIdx = json.IndexOf("]", start)
                if endIdx > start then
                    let content = json.Substring(start, endIdx - start)
                    content.Split(',')
                    |> Array.map (fun s -> StorageKey.trimChar '"' (StorageKey.trimWs s))
                    |> Array.filter (fun s -> s <> "")
                    |> Array.toList
                else []
            else []

        // Extract root page IDs
        let roots =
            let idx = json.IndexOf("\"roots\":{")
            if idx >= 0 then
                let start = idx + 9
                let endIdx = json.IndexOf("}", start)
                if endIdx > start then
                    let content = json.Substring(start, endIdx - start)
                    if StorageKey.trimWs content = "" then Map.empty
                    else
                        content.Split(',')
                        |> Array.choose (fun pair ->
                            let parts = pair.Split(':')
                            if parts.Length = 2 then
                                let key = StorageKey.trimChar '"' (StorageKey.trimWs parts.[0])
                                match StorageKey.tryParseInt32 parts.[1] with
                                | Some v -> Some (key, v)
                                | None -> None
                            else None)
                        |> Map.ofArray
                else Map.empty
            else Map.empty

        // Extract auto-increment keys
        let autoKeys =
            let idx = json.IndexOf("\"autoKeys\":{")
            if idx >= 0 then
                let start = idx + 12
                let endIdx = json.IndexOf("}", start)
                if endIdx > start then
                    let content = json.Substring(start, endIdx - start)
                    if StorageKey.trimWs content = "" then Map.empty
                    else
                        content.Split(',')
                        |> Array.choose (fun pair ->
                            let parts = pair.Split(':')
                            if parts.Length = 2 then
                                let key = StorageKey.trimChar '"' (StorageKey.trimWs parts.[0])
                                match StorageKey.tryParseFloat parts.[1] with
                                | Some v -> Some (key, v)
                                | None -> None
                            else None)
                        |> Map.ofArray
                else Map.empty
            else Map.empty

        // Extract key paths
        let keyPaths =
            let idx = json.IndexOf("\"keyPaths\":{")
            if idx >= 0 then
                let start = idx + 12
                let endIdx = json.IndexOf("}", start)
                if endIdx > start then
                    let content = json.Substring(start, endIdx - start)
                    if StorageKey.trimWs content = "" then Map.empty
                    else
                        content.Split(',')
                        |> Array.choose (fun pair ->
                            let parts = pair.Split(':')
                            if parts.Length = 2 then
                                let key = StorageKey.trimChar '"' (StorageKey.trimWs parts.[0])
                                let value = StorageKey.trimChar '"' (StorageKey.trimWs parts.[1])
                                Some (key, value)
                            else None)
                        |> Map.ofArray
                else Map.empty
            else Map.empty

        // Extract auto-increment flags
        let autoIncFlags =
            let idx = json.IndexOf("\"autoInc\":{")
            if idx >= 0 then
                let start = idx + 11
                let endIdx = json.IndexOf("}", start)
                if endIdx > start then
                    let content = json.Substring(start, endIdx - start)
                    if StorageKey.trimWs content = "" then Map.empty
                    else
                        content.Split(',')
                        |> Array.choose (fun pair ->
                            let parts = pair.Split(':')
                            if parts.Length = 2 then
                                let key = StorageKey.trimChar '"' (StorageKey.trimWs parts.[0])
                                Some (key, true)
                            else None)
                        |> Map.ofArray
                else Map.empty
            else Map.empty

        { Version = version; StoreNames = stores; RootPageIds = roots; AutoIncrementKeys = autoKeys; KeyPaths = keyPaths; AutoIncrementFlags = autoIncFlags }
    with _ -> defaultMeta

#if !RBT
/// Read metadata from a .meta file.
let readMeta (metaPath: string) : DbMeta =
    if File.Exists(metaPath) then
        try deserializeMeta (File.ReadAllText(metaPath))
        with _ -> defaultMeta
    else defaultMeta

/// Write metadata to a .meta file.
let writeMeta (metaPath: string) (meta: DbMeta) =
    ensureDir metaPath
    File.WriteAllText(metaPath, serializeMeta meta)
#endif

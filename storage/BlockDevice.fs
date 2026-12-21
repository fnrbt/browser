/// Block device abstraction and crash-safe key-value blob container.
/// Decouples browser storage from System.IO so the exact same engine runs over
/// FileStream on .NET and over BlockLease.SessionGrant (or RAM) on rbt-os.
module Storage.BlockDevice

open System
open System.Text
#if !RBT
open System.IO
#endif

// =========================================================================
// Block device interface
// =========================================================================

[<Literal>]
let DefaultBlockSize = 4096

type IBlockDevice =
    abstract BlockSize: int
    abstract BlockCount: int
    abstract ReadBlock: blockId: int -> dst: byte[] -> dstOff: int -> unit
    abstract WriteBlock: blockId: int -> src: byte[] -> srcOff: int -> unit
    abstract Resize: newBlockCount: int -> unit
    abstract Flush: unit -> unit
    abstract Dispose: unit -> unit

// =========================================================================
// In-memory block device (Private Browser & unit tests)
// =========================================================================

/// In-memory 4 KiB block device with optional maximum block count quota.
type MemoryBlockDevice(initialBlocks: int, ?maxBlocks: int) =
    do
        if initialBlocks < 0 then
            invalidArg "initialBlocks" "initialBlocks must be non-negative"
        match maxBlocks with
        | Some m when m < 0 -> invalidArg "maxBlocks" "maxBlocks must be non-negative"
        | Some m when initialBlocks > m ->
            raise (InvalidOperationException(sprintf "MemoryBlockDevice: initialBlocks %d exceeds quota %d" initialBlocks m))
        | _ -> ()

    let blockSize = DefaultBlockSize
    let mutable blocks : byte[][] = Array.init initialBlocks (fun _ -> Array.zeroCreate blockSize)
    let mutable disposed = false

    let ensureOpen () =
        if disposed then raise (ObjectDisposedException("MemoryBlockDevice"))

    let checkRange (blockId: int) (buf: byte[]) (off: int) =
        if blockId < 0 || blockId >= blocks.Length then
            raise (IndexOutOfRangeException(sprintf "MemoryBlockDevice: blockId %d out of range [0, %d)" blockId blocks.Length))
        if off < 0 || off + blockSize > buf.Length then
            raise (ArgumentOutOfRangeException("off", "Buffer too small for block operation"))

    interface IBlockDevice with
        member _.BlockSize = blockSize
        member _.BlockCount = blocks.Length

        member _.ReadBlock (blockId: int) (dst: byte[]) (dstOff: int) =
            ensureOpen ()
            checkRange blockId dst dstOff
            Array.blit blocks.[blockId] 0 dst dstOff blockSize

        member _.WriteBlock (blockId: int) (src: byte[]) (srcOff: int) =
            ensureOpen ()
            checkRange blockId src srcOff
            Array.blit src srcOff blocks.[blockId] 0 blockSize

        member _.Resize (newBlockCount: int) =
            ensureOpen ()
            if newBlockCount < 0 then
                invalidArg "newBlockCount" "newBlockCount must be non-negative"
            match maxBlocks with
            | Some m when newBlockCount > m ->
                raise (InvalidOperationException(sprintf "MemoryBlockDevice: resize to %d blocks exceeds quota of %d blocks" newBlockCount m))
            | _ -> ()
            if newBlockCount <> blocks.Length then
                let oldLen = blocks.Length
                let next = Array.init newBlockCount (fun i ->
                    if i < oldLen then blocks.[i]
                    else Array.zeroCreate blockSize)
                blocks <- next

        member _.Flush () =
            ensureOpen ()

        member _.Dispose () =
            disposed <- true

    member this.BlockSize = (this :> IBlockDevice).BlockSize
    member this.BlockCount = (this :> IBlockDevice).BlockCount
    member this.MaxBlocks = maxBlocks
    member this.ReadBlock(blockId: int, dst: byte[], dstOff: int) = (this :> IBlockDevice).ReadBlock blockId dst dstOff
    member this.WriteBlock(blockId: int, src: byte[], srcOff: int) = (this :> IBlockDevice).WriteBlock blockId src srcOff
    member this.Resize(newBlockCount: int) = (this :> IBlockDevice).Resize newBlockCount
    member this.Flush() = (this :> IBlockDevice).Flush()
    member this.Dispose() = (this :> IBlockDevice).Dispose()

// =========================================================================
// File-backed block device (.NET / Linux)
// =========================================================================

#if !RBT
/// FileStream-backed 4 KiB block device for .NET / Linux compatibility.
type FileBlockDevice(path: string) =
    let dir = Path.GetDirectoryName(path)
    do
        if not (String.IsNullOrEmpty(dir)) && not (Directory.Exists(dir)) then
            Directory.CreateDirectory(dir) |> ignore

    let blockSize = DefaultBlockSize
    let stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)
    let mutable blockCount = int ((stream.Length + int64 blockSize - 1L) / int64 blockSize)
    let mutable disposed = false

    let ensureOpen () =
        if disposed then raise (ObjectDisposedException("FileBlockDevice"))

    interface IBlockDevice with
        member _.BlockSize = blockSize
        member _.BlockCount = blockCount

        member _.ReadBlock (blockId: int) (dst: byte[]) (dstOff: int) =
            ensureOpen ()
            if blockId < 0 || blockId >= blockCount then
                raise (IndexOutOfRangeException(sprintf "FileBlockDevice: blockId %d out of range [0, %d)" blockId blockCount))
            if dstOff < 0 || dstOff + blockSize > dst.Length then
                raise (ArgumentOutOfRangeException("dstOff", "Destination buffer too small for block read"))
            stream.Seek(int64 blockId * int64 blockSize, SeekOrigin.Begin) |> ignore
            let mutable total = 0
            while total < blockSize do
                let n = stream.Read(dst, dstOff + total, blockSize - total)
                if n = 0 then
                    for i in total .. blockSize - 1 do
                        dst.[dstOff + i] <- 0uy
                    total <- blockSize
                else
                    total <- total + n

        member _.WriteBlock (blockId: int) (src: byte[]) (srcOff: int) =
            ensureOpen ()
            if blockId < 0 || blockId >= blockCount then
                raise (IndexOutOfRangeException(sprintf "FileBlockDevice: blockId %d out of range [0, %d)" blockId blockCount))
            if srcOff < 0 || srcOff + blockSize > src.Length then
                raise (ArgumentOutOfRangeException("srcOff", "Source buffer too small for block write"))
            stream.Seek(int64 blockId * int64 blockSize, SeekOrigin.Begin) |> ignore
            stream.Write(src, srcOff, blockSize)

        member _.Resize (newBlockCount: int) =
            ensureOpen ()
            if newBlockCount < 0 then
                invalidArg "newBlockCount" "newBlockCount must be non-negative"
            stream.SetLength(int64 newBlockCount * int64 blockSize)
            blockCount <- newBlockCount

        member _.Flush () =
            ensureOpen ()
            stream.Flush()

        member _.Dispose () =
            if not disposed then
                disposed <- true
                stream.Dispose()

    member this.FilePath = path
    member this.BlockSize = (this :> IBlockDevice).BlockSize
    member this.BlockCount = (this :> IBlockDevice).BlockCount
    member this.ReadBlock(blockId: int, dst: byte[], dstOff: int) = (this :> IBlockDevice).ReadBlock blockId dst dstOff
    member this.WriteBlock(blockId: int, src: byte[], srcOff: int) = (this :> IBlockDevice).WriteBlock blockId src srcOff
    member this.Resize(newBlockCount: int) = (this :> IBlockDevice).Resize newBlockCount
    member this.Flush() = (this :> IBlockDevice).Flush()
    member this.Dispose() = (this :> IBlockDevice).Dispose()
#endif

// =========================================================================
// Pure-F# little-endian + CRC-32 helpers
// =========================================================================

let private clearBuf (buf: byte[]) =
    for i in 0 .. buf.Length - 1 do
        buf.[i] <- 0uy

let private writeI32 (buf: byte[]) (off: int) (v: int) =
    buf.[off] <- byte (v &&& 0xFF)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFF)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFF)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFF)

let private readI32 (buf: byte[]) (off: int) : int =
    int buf.[off]
    ||| (int buf.[off + 1] <<< 8)
    ||| (int buf.[off + 2] <<< 16)
    ||| (int buf.[off + 3] <<< 24)

let private writeU32 (buf: byte[]) (off: int) (v: uint32) =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private readU32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private writeU64 (buf: byte[]) (off: int) (v: uint64) =
    for i in 0 .. 7 do
        buf.[off + i] <- byte ((v >>> (i * 8)) &&& 0xFFUL)

let private readU64 (buf: byte[]) (off: int) : uint64 =
    let mutable v = 0UL
    for i in 0 .. 7 do
        v <- v ||| (uint64 buf.[off + i] <<< (i * 8))
    v

let private crcTable =
    Array.init 256 (fun i ->
        let mutable c = uint32 i
        for _ in 0 .. 7 do
            c <- if (c &&& 1u) <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1
        c)

let private crc32 (buf: byte[]) (off: int) (len: int) : uint32 =
    let mutable c = 0xFFFFFFFFu
    for i in off .. off + len - 1 do
        c <- crcTable.[int ((c ^^^ uint32 buf.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
    c ^^^ 0xFFFFFFFFu

// =========================================================================
// BlockBlobStore: crash-safe key-value blob container over IBlockDevice
// =========================================================================

// Layout (B = dev.BlockSize, default 4096):
//   Blocks 0 and 1: double-buffered superblocks (64 bytes used, rest zeroed)
//     [0..3]   magic "BBLB" (0x42, 0x42, 0x4C, 0x42)
//     [4..7]   version (int32 LE = 1)
//     [8..15]  generation (uint64 LE, monotonically increasing from 1)
//     [16..19] dirHeadBlock (int32 LE, -1 if empty)
//     [20..23] dirByteLen (int32 LE)
//     [24..27] entryCount (int32 LE)
//     [28..31] logicalBlockCount (int32 LE)
//     [32..35] CRC-32 IEEE of bytes [0..31] (uint32 LE)
//
//   Directory stream (stored in linked chain of blocks starting at dirHeadBlock):
//     Each dir block: [0..3] nextBlockId (int32 LE, -1 = end), [4..B-1] payload.
//     Stream entries (repeated entryCount times):
//       keyLen (int32 LE) | keyBytes (UTF-8) | dataLen (int32 LE) | numBlocks (int32 LE) | blockId[numBlocks] (int32 LE)
//
//   Data blocks: full B bytes of payload per block (last block zero-padded).
//
//   Commit protocol (copy-on-write):
//     1. Compute total blocks needed (data + dir) and allocate strictly from free blocks
//        (never touching blocks referenced by the currently active superblock or slots 0/1).
//     2. Write new data blocks and new directory chain blocks.
//     3. Flush device.
//     4. Write inactive superblock slot (generation + 1).
//     5. Flush device.
//   Old generation's blocks only become eligible for reuse on the NEXT operation.

type private BlobEntry = {
    DataLen: int
    BlockIds: int[]
}

type private Superblock = {
    Generation: uint64
    DirHeadBlock: int
    DirByteLen: int
    EntryCount: int
    LogicalBlockCount: int
}

/// Crash-safe key-value blob container built strictly over IBlockDevice.
type BlockBlobStore(dev: IBlockDevice) =
    let blockSize = dev.BlockSize
    let dirPayloadCap = blockSize - 4
    do
        if blockSize < 64 then
            failwithf "BlockBlobStore: block size %d is too small (minimum 64)" blockSize

    let magic0 = 0x42uy // 'B'
    let magic1 = 0x42uy // 'B'
    let magic2 = 0x4Cuy // 'L'
    let magic3 = 0x42uy // 'B'
    let formatVersion = 1

    let mutable generation = 0UL
    let mutable entries : Map<string, BlobEntry> = Map.empty
    let mutable committedBlocks : Set<int> = Set.ofList [0; 1]

    let blocksForBytes (len: int) : int =
        if len <= 0 then 0
        else (len + blockSize - 1) / blockSize

    let dirBlocksForBytes (len: int) : int =
        if len <= 0 then 0
        else (len + dirPayloadCap - 1) / dirPayloadCap

    let tryParseSuperblock (slot: int) : Superblock option =
        let buf = Array.zeroCreate blockSize
        dev.ReadBlock slot buf 0
        if buf.[0] <> magic0 || buf.[1] <> magic1 || buf.[2] <> magic2 || buf.[3] <> magic3 then
            None
        else
            let ver = readI32 buf 4
            let crc = readU32 buf 32
            if ver <> formatVersion || crc32 buf 0 32 <> crc then
                None
            else
                let gen = readU64 buf 8
                let dirHead = readI32 buf 16
                let dirLen = readI32 buf 20
                let entryCount = readI32 buf 24
                let logicalBlocks = readI32 buf 28
                if gen = 0UL || dirLen < 0 || entryCount < 0 || logicalBlocks < 2 then
                    None
                else
                    Some {
                        Generation = gen
                        DirHeadBlock = dirHead
                        DirByteLen = dirLen
                        EntryCount = entryCount
                        LogicalBlockCount = logicalBlocks
                    }

    let writeSuperblock (slot: int) (sb: Superblock) =
        let buf = Array.zeroCreate blockSize
        buf.[0] <- magic0
        buf.[1] <- magic1
        buf.[2] <- magic2
        buf.[3] <- magic3
        writeI32 buf 4 formatVersion
        writeU64 buf 8 sb.Generation
        writeI32 buf 16 sb.DirHeadBlock
        writeI32 buf 20 sb.DirByteLen
        writeI32 buf 24 sb.EntryCount
        writeI32 buf 28 sb.LogicalBlockCount
        writeU32 buf 32 (crc32 buf 0 32)
        dev.WriteBlock slot buf 0

    let serializeDirectory (map: Map<string, BlobEntry>) : byte[] * int =
        let pairs =
            Map.toList map
            |> List.map (fun (k, e) -> (Encoding.UTF8.GetBytes k, e))
        let mutable totalLen = 0
        for (kb, e) in pairs do
            totalLen <- totalLen + 4 + kb.Length + 4 + 4 + e.BlockIds.Length * 4
        let buf = Array.zeroCreate totalLen
        let mutable pos = 0
        for (kb, e) in pairs do
            writeI32 buf pos kb.Length
            pos <- pos + 4
            Array.blit kb 0 buf pos kb.Length
            pos <- pos + kb.Length
            writeI32 buf pos e.DataLen
            pos <- pos + 4
            writeI32 buf pos e.BlockIds.Length
            pos <- pos + 4
            for bid in e.BlockIds do
                writeI32 buf pos bid
                pos <- pos + 4
        (buf, pairs.Length)

    let loadFromDevice () =
        generation <- 0UL
        entries <- Map.empty
        committedBlocks <- Set.ofList [0; 1]
        if dev.BlockCount >= 2 then
            let sb0 = tryParseSuperblock 0
            let sb1 = tryParseSuperblock 1
            let active =
                match sb0, sb1 with
                | Some a, Some b -> if b.Generation > a.Generation then Some b else Some a
                | Some a, None -> Some a
                | None, Some b -> Some b
                | None, None -> None
            match active with
            | None -> ()
            | Some sb ->
                let mutable used = Set.ofList [0; 1]
                // Read directory chain
                let dirBuf = Array.zeroCreate sb.DirByteLen
                let mutable dirPos = 0
                let mutable cur = sb.DirHeadBlock
                let tmp = Array.zeroCreate blockSize
                while cur <> -1 && dirPos < sb.DirByteLen do
                    if cur < 2 || cur >= dev.BlockCount then
                        failwithf "BlockBlobStore: corrupt directory block id %d" cur
                    used <- Set.add cur used
                    dev.ReadBlock cur tmp 0
                    let next = readI32 tmp 0
                    let take = min dirPayloadCap (sb.DirByteLen - dirPos)
                    Array.blit tmp 4 dirBuf dirPos take
                    dirPos <- dirPos + take
                    cur <- next
                if dirPos <> sb.DirByteLen then
                    failwith "BlockBlobStore: truncated directory chain"
                // Parse directory entries
                let mutable map = Map.empty
                let mutable pos = 0
                for _ in 1 .. sb.EntryCount do
                    if pos + 4 > dirBuf.Length then failwith "BlockBlobStore: corrupt directory entry"
                    let keyLen = readI32 dirBuf pos
                    pos <- pos + 4
                    if keyLen < 0 || pos + keyLen + 8 > dirBuf.Length then failwith "BlockBlobStore: corrupt directory key"
                    let key = Encoding.UTF8.GetString(dirBuf, pos, keyLen)
                    pos <- pos + keyLen
                    let dataLen = readI32 dirBuf pos
                    pos <- pos + 4
                    let numBlocks = readI32 dirBuf pos
                    pos <- pos + 4
                    if dataLen < 0 || numBlocks <> blocksForBytes dataLen || pos + numBlocks * 4 > dirBuf.Length then
                        failwith "BlockBlobStore: corrupt directory blob metadata"
                    let blockIds = Array.zeroCreate numBlocks
                    for i in 0 .. numBlocks - 1 do
                        let bid = readI32 dirBuf pos
                        pos <- pos + 4
                        if bid < 2 || bid >= dev.BlockCount then
                            failwithf "BlockBlobStore: corrupt data block id %d" bid
                        blockIds.[i] <- bid
                        used <- Set.add bid used
                    map <- Map.add key { DataLen = dataLen; BlockIds = blockIds } map
                generation <- sb.Generation
                entries <- map
                committedBlocks <- used

    // Ensure enough free blocks exist without mutating committed state on quota failure.
    let reserveBlocks (count: int) : int[] =
        if count <= 0 then [||]
        else
            let curCount = dev.BlockCount
            let free = Array.zeroCreate count
            let mutable found = 0
            let mutable b = 2
            while found < count && b < curCount do
                if not (Set.contains b committedBlocks) then
                    free.[found] <- b
                    found <- found + 1
                b <- b + 1
            if found < count then
                let shortfall = count - found
                let baseId = if curCount < 2 then 2 else curCount
                let targetCount = baseId + shortfall
                dev.Resize targetCount
                for i in 0 .. shortfall - 1 do
                    free.[found + i] <- baseId + i
            free

    let writeDirChain (dirBuf: byte[]) (dirBlocks: int[]) : int =
        if dirBlocks.Length = 0 then -1
        else
            let tmp = Array.zeroCreate blockSize
            let mutable pos = 0
            for i in 0 .. dirBlocks.Length - 1 do
                let next = if i + 1 < dirBlocks.Length then dirBlocks.[i + 1] else -1
                clearBuf tmp
                writeI32 tmp 0 next
                let take = min dirPayloadCap (dirBuf.Length - pos)
                if take > 0 then
                    Array.blit dirBuf pos tmp 4 take
                    pos <- pos + take
                dev.WriteBlock dirBlocks.[i] tmp 0
            dirBlocks.[0]

    let computeUsed (map: Map<string, BlobEntry>) (dirBlocks: int[]) : Set<int> =
        let mutable used = Set.ofList [0; 1]
        for bid in dirBlocks do
            used <- Set.add bid used
        for KeyValue (_, e) in map do
            for bid in e.BlockIds do
                used <- Set.add bid used
        used

    let commitSnapshot (nextMap: Map<string, BlobEntry>) (dataBlocksNeeded: int) (writeData: int[] -> Map<string, BlobEntry>) =
        // Compute directory bytes using placeholder IDs (exact same serialized byte length).
        let (dirBufPlaceholder, entryCount) = serializeDirectory nextMap
        let dirCount = dirBlocksForBytes dirBufPlaceholder.Length
        let totalNeeded = dataBlocksNeeded + dirCount
        let allocated = reserveBlocks totalNeeded
        let dataBlocks = Array.sub allocated 0 dataBlocksNeeded
        let dirBlocks = Array.sub allocated dataBlocksNeeded dirCount

        // Write new data blocks and finalize map with actual block IDs.
        let finalMap = writeData dataBlocks
        let (dirBuf, finalCount) = serializeDirectory finalMap
        let dirHead = writeDirChain dirBuf dirBlocks
        dev.Flush()

        let nextGen = generation + 1UL
        let slot = int (nextGen &&& 1UL)
        let sb = {
            Generation = nextGen
            DirHeadBlock = dirHead
            DirByteLen = dirBuf.Length
            EntryCount = finalCount
            LogicalBlockCount = dev.BlockCount
        }
        writeSuperblock slot sb
        dev.Flush()

        generation <- nextGen
        entries <- finalMap
        committedBlocks <- computeUsed finalMap dirBlocks

    do loadFromDevice ()

    /// Current committed superblock generation (0 if unformatted).
    member _.Generation = generation

    /// Read a blob by key. Returns None if the key does not exist.
    member _.Read(key: string) : byte[] option =
        match Map.tryFind key entries with
        | None -> None
        | Some e ->
            let out = Array.zeroCreate e.DataLen
            if e.DataLen > 0 then
                let tmp = Array.zeroCreate blockSize
                let mutable remaining = e.DataLen
                let mutable pos = 0
                for bid in e.BlockIds do
                    dev.ReadBlock bid tmp 0
                    let take = min blockSize remaining
                    Array.blit tmp 0 out pos take
                    pos <- pos + take
                    remaining <- remaining - take
            Some out

    /// Write (or overwrite) a blob by key. Crash-safe via COW + double-buffered superblock.
    member _.Write(key: string, data: byte[]) : unit =
        let dataCount = blocksForBytes data.Length
        let placeholderEntry = { DataLen = data.Length; BlockIds = Array.zeroCreate dataCount }
        let placeholderMap = Map.add key placeholderEntry entries
        commitSnapshot placeholderMap dataCount (fun dataBlocks ->
            if dataCount > 0 then
                let tmp = Array.zeroCreate blockSize
                let mutable pos = 0
                for i in 0 .. dataCount - 1 do
                    let take = min blockSize (data.Length - pos)
                    if take < blockSize then
                        clearBuf tmp
                    Array.blit data pos tmp 0 take
                    dev.WriteBlock dataBlocks.[i] tmp 0
                    pos <- pos + take
            Map.add key { DataLen = data.Length; BlockIds = dataBlocks } entries)

    /// Append bytes to an existing blob (or create it if missing).
    /// Only copies a partial tail block if present; never overwrites committed blocks.
    member this.Append(key: string, data: byte[]) : unit =
        if data.Length = 0 then ()
        else
            match Map.tryFind key entries with
            | None -> this.Write(key, data)
            | Some existing when existing.DataLen = 0 -> this.Write(key, data)
            | Some existing ->
                let tailOff = existing.DataLen % blockSize
                if tailOff = 0 then
                    let addBlocks = blocksForBytes data.Length
                    let placeholderIds = Array.append existing.BlockIds (Array.zeroCreate addBlocks)
                    let placeholderEntry = { DataLen = existing.DataLen + data.Length; BlockIds = placeholderIds }
                    let placeholderMap = Map.add key placeholderEntry entries
                    commitSnapshot placeholderMap addBlocks (fun newBlocks ->
                        let tmp = Array.zeroCreate blockSize
                        let mutable pos = 0
                        for i in 0 .. addBlocks - 1 do
                            let take = min blockSize (data.Length - pos)
                            if take < blockSize then
                                clearBuf tmp
                            Array.blit data pos tmp 0 take
                            dev.WriteBlock newBlocks.[i] tmp 0
                            pos <- pos + take
                        let finalIds = Array.append existing.BlockIds newBlocks
                        Map.add key { DataLen = existing.DataLen + data.Length; BlockIds = finalIds } entries)
                else
                    let tailAvail = blockSize - tailOff
                    let afterTail = max 0 (data.Length - tailAvail)
                    let addBlocks = 1 + blocksForBytes afterTail
                    let prefixLen = existing.BlockIds.Length - 1
                    let prefixIds = Array.sub existing.BlockIds 0 prefixLen
                    let placeholderIds = Array.append prefixIds (Array.zeroCreate addBlocks)
                    let placeholderEntry = { DataLen = existing.DataLen + data.Length; BlockIds = placeholderIds }
                    let placeholderMap = Map.add key placeholderEntry entries
                    commitSnapshot placeholderMap addBlocks (fun newBlocks ->
                        let tmp = Array.zeroCreate blockSize
                        let oldTailId = existing.BlockIds.[prefixLen]
                        dev.ReadBlock oldTailId tmp 0
                        let firstTake = min tailAvail data.Length
                        Array.blit data 0 tmp tailOff firstTake
                        dev.WriteBlock newBlocks.[0] tmp 0
                        let mutable pos = firstTake
                        for i in 1 .. addBlocks - 1 do
                            let take = min blockSize (data.Length - pos)
                            if take < blockSize then
                                clearBuf tmp
                            Array.blit data pos tmp 0 take
                            dev.WriteBlock newBlocks.[i] tmp 0
                            pos <- pos + take
                        let finalIds = Array.append prefixIds newBlocks
                        Map.add key { DataLen = existing.DataLen + data.Length; BlockIds = finalIds } entries)

    /// Delete a blob by key. No-op if the key does not exist.
    member _.Delete(key: string) : unit =
        if Map.containsKey key entries then
            let nextMap = Map.remove key entries
            commitSnapshot nextMap 0 (fun _ -> nextMap)

    /// List all stored keys (sorted lexicographically).
    member _.ListKeys() : string[] =
        entries |> Map.toArray |> Array.map fst

    /// Flush the underlying block device.
    member _.Flush() : unit =
        dev.Flush()

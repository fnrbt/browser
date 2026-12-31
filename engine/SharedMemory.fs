/// Shared memory ring buffer for JS ↔ Browser IPC
/// Uses Memory<byte> for safe memory access
module Browser.SharedMemory

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Threading
open System.Runtime.InteropServices

/// Ring buffer header layout (64 bytes, cache-line aligned)
/// Offset 0:  Head (int64) - Write position (producer)
/// Offset 8:  Tail (int64) - Read position (consumer)
/// Offset 16: Capacity (int64) - Buffer size
/// Offset 24: Doorbell sequence (int64) - increments after each write
/// NOTE: Ring buffer is fire-and-forget only. Sync calls use delegates.
[<Literal>]
let HEADER_SIZE = 64

[<Literal>]
let DEFAULT_RING_SIZE = 64 * 1024  // 64KB

[<Literal>]
let DEFAULT_BLOB_SIZE = 256 * 1024  // 256KB

/// Message header layout (8 bytes) - simplified, no response tracking
/// Offset 0: MsgType (uint16)
/// Offset 2: Reserved (uint16)
/// Offset 4: PayloadLen (uint32)
[<Literal>]
let MSG_HEADER_SIZE = 8

/// Shared memory region containing two ring buffers
type SharedRegion = {
    /// The underlying memory buffer
    Buffer: byte[]
    /// Memory span over the buffer
    Memory: Memory<byte>
    /// JS → Browser ring header offset
    JsToBrowserHeaderOffset: int
    /// JS → Browser ring data offset
    JsToBrowserDataOffset: int
    /// Browser → JS ring header offset
    BrowserToJsHeaderOffset: int
    /// Browser → JS ring data offset
    BrowserToJsDataOffset: int
    /// Ring capacity (same for both rings)
    RingCapacity: int
    /// JS -> Browser blob header offset
    JsToBrowserBlobHeaderOffset: int
    /// JS -> Browser blob data offset
    JsToBrowserBlobDataOffset: int
    /// Blob arena capacity
    BlobCapacity: int
}

/// Create a shared memory region with two ring buffers
let create (ringSize: int) : SharedRegion =
    let blobSize = DEFAULT_BLOB_SIZE
    // Layout:
    // [0..64)       - JS→Browser header
    // [64..64+ringSize) - JS→Browser data
    // [64+ringSize..128+ringSize) - Browser→JS header
    // [128+ringSize..128+2*ringSize) - Browser→JS data
    // [128+2*ringSize..192+2*ringSize) - JS→Browser blob header
    // [192+2*ringSize..192+2*ringSize+blobSize) - JS→Browser blob data
    let totalSize = HEADER_SIZE * 3 + ringSize * 2 + blobSize
    let buffer = Array.zeroCreate<byte> totalSize

    let region = {
        Buffer = buffer
        Memory = Memory(buffer)
        JsToBrowserHeaderOffset = 0
        JsToBrowserDataOffset = HEADER_SIZE
        BrowserToJsHeaderOffset = HEADER_SIZE + ringSize
        BrowserToJsDataOffset = HEADER_SIZE * 2 + ringSize
        RingCapacity = ringSize
        JsToBrowserBlobHeaderOffset = HEADER_SIZE * 2 + ringSize * 2
        JsToBrowserBlobDataOffset = HEADER_SIZE * 3 + ringSize * 2
        BlobCapacity = blobSize
    }

    // Initialize headers
    let span = region.Memory.Span

    // JS→Browser header
    let mutable zero = 0L
    let mutable capacity = int64 ringSize
    MemoryMarshal.Write(span.Slice(0), &zero)         // Head
    MemoryMarshal.Write(span.Slice(8), &zero)         // Tail
    MemoryMarshal.Write(span.Slice(16), &capacity)    // Capacity

    // Browser→JS header
    let b2jHeader = HEADER_SIZE + ringSize
    MemoryMarshal.Write(span.Slice(b2jHeader), &zero)         // Head
    MemoryMarshal.Write(span.Slice(b2jHeader + 8), &zero)     // Tail
    MemoryMarshal.Write(span.Slice(b2jHeader + 16), &capacity) // Capacity

    // JS→Browser blob header
    let mutable blobCapacity = int64 blobSize
    let blobHeader = region.JsToBrowserBlobHeaderOffset
    MemoryMarshal.Write(span.Slice(blobHeader), &zero)
    MemoryMarshal.Write(span.Slice(blobHeader + 8), &zero)
    MemoryMarshal.Write(span.Slice(blobHeader + 16), &blobCapacity)

    region

/// Read int64 from memory with memory barrier
let inline readInt64 (span: Span<byte>) (offset: int) : int64 =
    Thread.MemoryBarrier()
    MemoryMarshal.Read<int64>(span.Slice(offset))

/// Write int64 to memory with memory barrier
let inline writeInt64 (span: Span<byte>) (offset: int) (value: int64) =
    let mutable v = value
    MemoryMarshal.Write(span.Slice(offset), &v)
    Thread.MemoryBarrier()

let inline readDoorbell (span: Span<byte>) (headerOffset: int) : int64 =
    readInt64 span (headerOffset + 24)

let inline bumpDoorbell (span: Span<byte>) (headerOffset: int) =
    let next = readDoorbell span headerOffset + 1L
    writeInt64 span (headerOffset + 24) next

/// Get number of bytes available to read from ring
let ringReadable (span: Span<byte>) (headerOffset: int) : int =
    let head = readInt64 span headerOffset
    let tail = readInt64 span (headerOffset + 8)
    let capacity = MemoryMarshal.Read<int64>(span.Slice(headerOffset + 16))
    int ((head - tail) &&& (capacity - 1L))

/// Get number of bytes available to write to ring
let ringAvailable (span: Span<byte>) (headerOffset: int) : int =
    let head = readInt64 span headerOffset
    let tail = readInt64 span (headerOffset + 8)
    let capacity = MemoryMarshal.Read<int64>(span.Slice(headerOffset + 16))
    int ((capacity - 1L) - ((head - tail) &&& (capacity - 1L)))

/// Read bytes from ring buffer
let ringRead (region: SharedRegion) (headerOffset: int) (dataOffset: int) (len: int) : byte[] option =
    let span = region.Memory.Span

    if len > ringReadable span headerOffset then
        None
    else
        let tail = readInt64 span (headerOffset + 8)
        let capacity = int64 region.RingCapacity
        let mask = capacity - 1L
        let readPos = int (tail &&& mask)

        let data = Array.zeroCreate<byte> len
        let firstPart = min len (region.RingCapacity - readPos)

        // Copy first part (may wrap)
        span.Slice(dataOffset + readPos, firstPart).CopyTo(Span(data, 0, firstPart))

        // Copy second part if wrapped
        if firstPart < len then
            span.Slice(dataOffset, len - firstPart).CopyTo(Span(data, firstPart, len - firstPart))

        // Update tail
        writeInt64 span (headerOffset + 8) (tail + int64 len)

        Some data

/// Write bytes to ring buffer
let ringWrite (region: SharedRegion) (headerOffset: int) (dataOffset: int) (data: byte[]) : bool =
    let span = region.Memory.Span
    let len = data.Length

    if len > ringAvailable span headerOffset then
        false
    else
        let head = readInt64 span headerOffset
        let capacity = int64 region.RingCapacity
        let mask = capacity - 1L
        let writePos = int (head &&& mask)

        let firstPart = min len (region.RingCapacity - writePos)

        // Copy first part (may wrap)
        ReadOnlySpan(data, 0, firstPart).CopyTo(span.Slice(dataOffset + writePos, firstPart))

        // Copy second part if wrapped
        if firstPart < len then
            ReadOnlySpan(data, firstPart, len - firstPart).CopyTo(span.Slice(dataOffset, len - firstPart))

        // Update head
        writeInt64 span headerOffset (head + int64 len)
        bumpDoorbell span headerOffset

        true

/// Read from JS→Browser ring
let readFromJs (region: SharedRegion) (len: int) : byte[] option =
    ringRead region region.JsToBrowserHeaderOffset region.JsToBrowserDataOffset len

/// Write to Browser→JS ring
let writeToJs (region: SharedRegion) (data: byte[]) : bool =
    ringWrite region region.BrowserToJsHeaderOffset region.BrowserToJsDataOffset data

/// Check if there's data available from JS
let hasDataFromJs (region: SharedRegion) : bool =
    ringReadable region.Memory.Span region.JsToBrowserHeaderOffset > 0

/// Peek at message header without consuming (returns msgType, payloadLen)
let peekMessageHeader (region: SharedRegion) : (uint16 * uint32) option =
    let span = region.Memory.Span
    let headerOffset = region.JsToBrowserHeaderOffset

    if ringReadable span headerOffset < MSG_HEADER_SIZE then
        None
    else
        let tail = readInt64 span (headerOffset + 8)
        let capacity = int64 region.RingCapacity
        let mask = capacity - 1L
        let readPos = int (tail &&& mask)
        let dataOffset = region.JsToBrowserDataOffset

        // Read header bytes (handle wrap)
        let headerBytes = Array.zeroCreate<byte> MSG_HEADER_SIZE
        let firstPart = min MSG_HEADER_SIZE (region.RingCapacity - readPos)
        span.Slice(dataOffset + readPos, firstPart).CopyTo(Span(headerBytes, 0, firstPart))
        if firstPart < MSG_HEADER_SIZE then
            span.Slice(dataOffset, MSG_HEADER_SIZE - firstPart).CopyTo(Span(headerBytes, firstPart, MSG_HEADER_SIZE - firstPart))

        let headerSpan = ReadOnlySpan(headerBytes)
        let msgType = MemoryMarshal.Read<uint16>(headerSpan)
        let payloadLen = MemoryMarshal.Read<uint32>(headerSpan.Slice(4))

        Some (msgType, payloadLen)

// ============================================================================
// Zero-copy write helpers (Browser → JS ring)
// ============================================================================

/// Check if there's enough space in the Browser→JS ring for a write of len bytes
let canWriteToJs (region: SharedRegion) (len: int) : bool =
    ringAvailable region.Memory.Span region.BrowserToJsHeaderOffset >= len

/// Get write position and contiguous space in the Browser→JS ring.
/// Returns struct(writeOffset, contiguousBytes) where writeOffset is relative to the data region.
let getWritePosition (region: SharedRegion) : struct(int * int) =
    let head = readInt64 region.Memory.Span region.BrowserToJsHeaderOffset
    let mask = int64 region.RingCapacity - 1L
    let writePos = int (head &&& mask)
    struct(writePos, region.RingCapacity - writePos)

/// Advance the Browser→JS write head by len bytes (call after writing)
let advanceWriteHead (region: SharedRegion) (len: int) =
    let span = region.Memory.Span
    let head = readInt64 span region.BrowserToJsHeaderOffset
    writeInt64 span region.BrowserToJsHeaderOffset (head + int64 len)
    bumpDoorbell span region.BrowserToJsHeaderOffset

/// Get the raw pointer to the shared memory (for passing to JS)
let getPointer (region: SharedRegion) : nativeint =
    let handle = GCHandle.Alloc(region.Buffer, GCHandleType.Pinned)
    handle.AddrOfPinnedObject()

/// Check if there's data available to read from Browser→JS ring (readable by JIT side)
let hasDataToJs (region: SharedRegion) : bool =
    ringReadable region.Memory.Span region.BrowserToJsHeaderOffset > 0

/// Peek at Browser→JS message header without consuming (returns msgType, payloadLen)
let peekBrowserToJsHeader (region: SharedRegion) : (uint16 * uint32) option =
    let span = region.Memory.Span
    let headerOffset = region.BrowserToJsHeaderOffset

    if ringReadable span headerOffset < MSG_HEADER_SIZE then
        None
    else
        let tail = readInt64 span (headerOffset + 8)
        let capacity = int64 region.RingCapacity
        let mask = capacity - 1L
        let readPos = int (tail &&& mask)
        let dataOffset = region.BrowserToJsDataOffset

        // Read header bytes (handle wrap)
        let headerBytes = Array.zeroCreate<byte> MSG_HEADER_SIZE
        let firstPart = min MSG_HEADER_SIZE (region.RingCapacity - readPos)
        span.Slice(dataOffset + readPos, firstPart).CopyTo(Span(headerBytes, 0, firstPart))
        if firstPart < MSG_HEADER_SIZE then
            span.Slice(dataOffset, MSG_HEADER_SIZE - firstPart).CopyTo(Span(headerBytes, firstPart, MSG_HEADER_SIZE - firstPart))

        let headerSpan = ReadOnlySpan(headerBytes)
        let msgType = MemoryMarshal.Read<uint16>(headerSpan)
        let payloadLen = MemoryMarshal.Read<uint32>(headerSpan.Slice(4))

        Some (msgType, payloadLen)

/// Read and consume next message from Browser→JS ring. Returns payload bytes.
let readBrowserToJs (region: SharedRegion) (len: int) : byte[] option =
    ringRead region region.BrowserToJsHeaderOffset region.BrowserToJsDataOffset len

/// Drain all pending messages from Browser→JS ring (discard them)
let drainBrowserToJs (region: SharedRegion) : unit =
    let mutable keepDraining = true
    while keepDraining && hasDataToJs region do
        match peekBrowserToJsHeader region with
        | Some (_, payloadLen) ->
            let totalLen = MSG_HEADER_SIZE + int payloadLen
            match readBrowserToJs region totalLen with
            | Some _ -> ()
            | None -> keepDraining <- false
        | None -> keepDraining <- false

let getJsToBrowserDoorbell (region: SharedRegion) : int64 =
    readDoorbell region.Memory.Span region.JsToBrowserHeaderOffset

let getBrowserToJsDoorbell (region: SharedRegion) : int64 =
    readDoorbell region.Memory.Span region.BrowserToJsHeaderOffset

let private blobReadAt (region: SharedRegion) (offset: int) (len: int) : byte[] =
    let span = region.Memory.Span
    let data = Array.zeroCreate<byte> len
    let firstPart = min len (region.BlobCapacity - offset)
    span.Slice(region.JsToBrowserBlobDataOffset + offset, firstPart).CopyTo(Span(data, 0, firstPart))
    if firstPart < len then
        span.Slice(region.JsToBrowserBlobDataOffset, len - firstPart).CopyTo(Span(data, firstPart, len - firstPart))
    data

let writeBlobFromJs (region: SharedRegion) (data: byte[]) : int option =
    let span = region.Memory.Span
    let headerOffset = region.JsToBrowserBlobHeaderOffset
    let len = data.Length
    if len > ringAvailable span headerOffset then
        None
    else
        let head = readInt64 span headerOffset
        let mask = int64 region.BlobCapacity - 1L
        let writePos = int (head &&& mask)
        let firstPart = min len (region.BlobCapacity - writePos)
        ReadOnlySpan(data, 0, firstPart).CopyTo(span.Slice(region.JsToBrowserBlobDataOffset + writePos, firstPart))
        if firstPart < len then
            ReadOnlySpan(data, firstPart, len - firstPart).CopyTo(span.Slice(region.JsToBrowserBlobDataOffset, len - firstPart))
        writeInt64 span headerOffset (head + int64 len)
        Some writePos

let readBlobFromJs (region: SharedRegion) (offset: int) (len: int) : byte[] option =
    let span = region.Memory.Span
    let headerOffset = region.JsToBrowserBlobHeaderOffset
    let tail = readInt64 span (headerOffset + 8)
    let expectedOffset = int (tail &&& (int64 region.BlobCapacity - 1L))
    if offset <> expectedOffset then
        None
    elif len > ringReadable span headerOffset then
        None
    else
        let data = blobReadAt region offset len
        writeInt64 span (headerOffset + 8) (tail + int64 len)
        Some data

// ============================================================================
// Refcounted immutable byte buffers. Handles live only in managed state; JS
// objects must never store these ids directly.
// ============================================================================

type private ImmutableBufferEntry = {
    Bytes: byte[]
    Offset: int
    Length: int
    mutable RefCount: int
}

let private immutableBuffers = ConcurrentDictionary<int, ImmutableBufferEntry>()
let mutable private nextImmutableBufferId = 1

type private ImmutableBufferChainNode =
    | SegmentList of int[]
    | SliceView of sourceId: int * offset: int * length: int
    | AppendView of leftId: int * rightId: int

type private ImmutableBufferChainEntry = {
    Node: ImmutableBufferChainNode
    Length: int
    mutable RefCount: int
    mutable SegmentCache: ArraySegment<byte>[] option
    mutable SegmentPrefixCache: int[] option
}

let private immutableBufferChains = ConcurrentDictionary<int, ImmutableBufferChainEntry>()
let mutable private nextImmutableBufferChainId = 1

let createImmutableBuffer (bytes: byte[]) : int =
    let id = Interlocked.Increment(&nextImmutableBufferId)
    let frozen = Array.copy bytes
    immutableBuffers.[id] <- { Bytes = frozen; Offset = 0; Length = frozen.Length; RefCount = 1 }
    id

let createOwnedImmutableBuffer (bytes: byte[]) : int =
    let id = Interlocked.Increment(&nextImmutableBufferId)
    immutableBuffers.[id] <- { Bytes = bytes; Offset = 0; Length = bytes.Length; RefCount = 1 }
    id

let createOwnedImmutableBufferSlice (bytes: byte[]) (offset: int) (length: int) : int =
    if isNull bytes then invalidArg (nameof bytes) "bytes cannot be null"
    if offset < 0 || length < 0 || offset + length > bytes.Length then invalidArg (nameof length) "slice is out of range"
    let id = Interlocked.Increment(&nextImmutableBufferId)
    immutableBuffers.[id] <- { Bytes = bytes; Offset = offset; Length = length; RefCount = 1 }
    id

let addImmutableBufferRef (id: int) : bool =
    match immutableBuffers.TryGetValue(id) with
    | true, entry ->
        Interlocked.Increment(&entry.RefCount) |> ignore
        true
    | false, _ -> false

let releaseImmutableBuffer (id: int) : bool =
    match immutableBuffers.TryGetValue(id) with
    | true, entry ->
        if Interlocked.Decrement(&entry.RefCount) <= 0 then
            let mutable removed = Unchecked.defaultof<ImmutableBufferEntry>
            immutableBuffers.TryRemove(id, &removed) |> ignore
        true
    | false, _ -> false

let immutableBufferLength (id: int) : int option =
    match immutableBuffers.TryGetValue(id) with
    | true, entry -> Some entry.Length
    | false, _ -> None

let immutableBufferByteAt (id: int) (offset: int) : int option =
    match immutableBuffers.TryGetValue(id) with
    | true, entry when offset >= 0 && offset < entry.Length ->
        Some (int entry.Bytes.[entry.Offset + offset])
    | _ -> None

let readImmutableBuffer (id: int) : byte[] option =
    match immutableBuffers.TryGetValue(id) with
    | true, entry ->
        let output = Array.zeroCreate<byte> entry.Length
        Buffer.BlockCopy(entry.Bytes, entry.Offset, output, 0, entry.Length)
        Some output
    | false, _ -> None

let immutableBufferSegment (id: int) : ArraySegment<byte> option =
    match immutableBuffers.TryGetValue(id) with
    | true, entry -> Some (ArraySegment<byte>(entry.Bytes, entry.Offset, entry.Length))
    | false, _ -> None

let private createImmutableBufferChainEntry (node: ImmutableBufferChainNode) (length: int) : int =
    if length <= 0 then
        0
    else
        let id = Interlocked.Increment(&nextImmutableBufferChainId)
        immutableBufferChains.[id] <-
            {
                Node = node
                Length = length
                RefCount = 1
                SegmentCache = None
                SegmentPrefixCache = None
            }
        id

let private createImmutableBufferChainFromBorrowedSegments (segments: int[]) : int =
    let validSegments = ResizeArray<int>()
    let addedRefs = ResizeArray<int>()
    let mutable total = 0
    let mutable ok = true
    let mutable index = 0
    while index < segments.Length && ok do
        let id = segments.[index]
        if id > 0 then
            match immutableBufferLength id with
            | Some len when len > 0 ->
                if addImmutableBufferRef id then
                    validSegments.Add(id)
                    addedRefs.Add(id)
                    total <- total + len
                else
                    ok <- false
            | Some _ -> ()
            | None -> ok <- false
        index <- index + 1
    if not ok then
        for id in addedRefs do releaseImmutableBuffer id |> ignore
        0
    elif total = 0 then
        for id in addedRefs do releaseImmutableBuffer id |> ignore
        0
    else
        createImmutableBufferChainEntry (SegmentList (validSegments.ToArray())) total

let createSingleSegmentImmutableBufferChain (segmentId: int) : int =
    if segmentId <= 0 then 0
    else
        match immutableBufferLength segmentId with
        | Some len when len > 0 ->
            createImmutableBufferChainEntry (SegmentList [| segmentId |]) len
        | _ ->
            releaseImmutableBuffer segmentId |> ignore
            0

let createImmutableBufferChain (segments: int seq) : int =
    let segmentArray =
        segments
        |> Seq.filter (fun id -> id > 0)
        |> Seq.toArray
    let chainId = createImmutableBufferChainFromBorrowedSegments segmentArray
    for segmentId in segmentArray do releaseImmutableBuffer segmentId |> ignore
    chainId

let addImmutableBufferChainRef (id: int) : bool =
    match immutableBufferChains.TryGetValue(id) with
    | true, entry ->
        Interlocked.Increment(&entry.RefCount) |> ignore
        true
    | false, _ -> false

let releaseImmutableBufferChain (id: int) : bool =
    let pending = Stack<int>()
    let mutable foundRoot = false
    pending.Push(id)
    while pending.Count > 0 do
        let currentId = pending.Pop()
        match immutableBufferChains.TryGetValue(currentId) with
        | true, entry ->
            if currentId = id then foundRoot <- true
            if Interlocked.Decrement(&entry.RefCount) <= 0 then
                let mutable removed = Unchecked.defaultof<ImmutableBufferChainEntry>
                if immutableBufferChains.TryRemove(currentId, &removed) then
                    match removed.Node with
                    | SegmentList segments ->
                        for segmentId in segments do releaseImmutableBuffer segmentId |> ignore
                    | SliceView (sourceId, _, _) ->
                        pending.Push(sourceId)
                    | AppendView (leftId, rightId) ->
                        pending.Push(leftId)
                        pending.Push(rightId)
        | false, _ -> ()
    foundRoot

let appendImmutableBufferChains (leftId: int) (rightId: int) : int =
    match immutableBufferChains.TryGetValue(leftId), immutableBufferChains.TryGetValue(rightId) with
    | (true, left), (true, right) when left.Length > 0 && right.Length > 0 ->
        if left.Length > System.Int32.MaxValue - right.Length then
            0
        elif addImmutableBufferChainRef leftId then
            if addImmutableBufferChainRef rightId then
                createImmutableBufferChainEntry (AppendView (leftId, rightId)) (left.Length + right.Length)
            else
                releaseImmutableBufferChain leftId |> ignore
                0
        else
            0
    | (true, left), _ when left.Length > 0 ->
        if addImmutableBufferChainRef leftId then leftId else 0
    | _, (true, right) when right.Length > 0 ->
        if addImmutableBufferChainRef rightId then rightId else 0
    | _ -> 0

let createImmutableBufferChainSlice (id: int) (offset: int) (length: int) : int =
    match immutableBufferChains.TryGetValue(id) with
    | true, entry when offset >= 0 && length >= 0 && offset <= entry.Length && length <= entry.Length - offset ->
        if length = 0 then
            0
        elif offset = 0 && length = entry.Length then
            if addImmutableBufferChainRef id then id else 0
        elif addImmutableBufferChainRef id then
            createImmutableBufferChainEntry (SliceView (id, offset, length)) length
        else
            0
    | _ -> 0

let immutableBufferChainLength (id: int) : int option =
    match immutableBufferChains.TryGetValue(id) with
    | true, entry -> Some entry.Length
    | false, _ -> None

let private immutableBufferChainSegmentIndex (id: int) : (ArraySegment<byte>[] * int[]) option =
    match immutableBufferChains.TryGetValue(id) with
    | true, entry ->
        match entry.SegmentCache, entry.SegmentPrefixCache with
        | Some segments, Some prefixes -> Some (segments, prefixes)
        | _ ->
            let segments = ResizeArray<ArraySegment<byte>>()
            let pending = Stack<int * int * int>()
            let mutable ok = true
            pending.Push((id, 0, entry.Length))
            while pending.Count > 0 && ok do
                let (chainId, offset, length) = pending.Pop()
                if length > 0 then
                    match immutableBufferChains.TryGetValue(chainId) with
                    | true, chainEntry when offset >= 0 && length >= 0 && offset <= chainEntry.Length && length <= chainEntry.Length - offset ->
                        match chainEntry.Node with
                        | SegmentList segmentIds ->
                            let mutable skip = offset
                            let mutable remaining = length
                            let mutable index = 0
                            while index < segmentIds.Length && remaining > 0 && ok do
                                match immutableBufferSegment segmentIds.[index] with
                                | Some segment when skip >= segment.Count ->
                                    skip <- skip - segment.Count
                                | Some segment ->
                                    let sliceOffset = segment.Offset + skip
                                    let sliceLength = min (segment.Count - skip) remaining
                                    if sliceLength > 0 then
                                        segments.Add(ArraySegment<byte>(segment.Array, sliceOffset, sliceLength))
                                    remaining <- remaining - sliceLength
                                    skip <- 0
                                | None ->
                                    ok <- false
                                index <- index + 1
                            if remaining <> 0 then ok <- false
                        | SliceView (sourceId, sourceOffset, _) ->
                            pending.Push((sourceId, sourceOffset + offset, length))
                        | AppendView (leftId, rightId) ->
                            match immutableBufferChains.TryGetValue(leftId) with
                            | true, left ->
                                if offset < left.Length then
                                    let leftLength = min length (left.Length - offset)
                                    let rightLength = length - leftLength
                                    if rightLength > 0 then
                                        pending.Push((rightId, 0, rightLength))
                                    if leftLength > 0 then
                                        pending.Push((leftId, offset, leftLength))
                                else
                                    pending.Push((rightId, offset - left.Length, length))
                            | false, _ ->
                                ok <- false
                    | _ ->
                        ok <- false
            if ok then
                let segmentArray = segments.ToArray()
                let prefixes = Array.zeroCreate<int> segmentArray.Length
                let mutable total = 0
                for i in 0 .. segmentArray.Length - 1 do
                    total <- total + segmentArray.[i].Count
                    prefixes.[i] <- total
                if total = entry.Length then
                    entry.SegmentCache <- Some segmentArray
                    entry.SegmentPrefixCache <- Some prefixes
                    Some (segmentArray, prefixes)
                else
                    None
            else
                None
    | _ -> None

let immutableBufferChainByteAt (id: int) (offset: int) : int option =
    match immutableBufferChains.TryGetValue(id), immutableBufferChainSegmentIndex id with
    | (true, entry), Some (segments, prefixes) when offset >= 0 && offset < entry.Length && segments.Length > 0 ->
        let mutable lo = 0
        let mutable hi = prefixes.Length - 1
        let mutable found = -1
        while lo <= hi && found < 0 do
            let mid = lo + ((hi - lo) / 2)
            if offset < prefixes.[mid] then
                if mid = 0 || offset >= prefixes.[mid - 1] then
                    found <- mid
                else
                    hi <- mid - 1
            else
                lo <- mid + 1
        if found >= 0 then
            let previous = if found = 0 then 0 else prefixes.[found - 1]
            let segment = segments.[found]
            Some (int segment.Array.[segment.Offset + offset - previous])
        else
            None
    | _ -> None

/// Copies up to `count` bytes of chain `id`, from `offset`, to native memory at `destination`
/// (the VM's bulk read of a host buffer). The number of bytes copied: 0 for an unknown chain or
/// an offset at or past its end.
let copyImmutableBufferChainTo (id: int) (offset: int) (destination: nativeint) (count: int) : int =
    match immutableBufferChains.TryGetValue(id), immutableBufferChainSegmentIndex id with
    | (true, entry), Some (segments, prefixes) when offset >= 0 && count > 0 && offset < entry.Length ->
        let finish = offset + min count (entry.Length - offset)
        let mutable position = offset
        let mutable segmentStart = 0
        for i in 0 .. segments.Length - 1 do
            let segmentEnd = prefixes.[i]
            if position < finish && position < segmentEnd && position >= segmentStart then
                let n = min segmentEnd finish - position
                let segment = segments.[i]
                System.Runtime.InteropServices.Marshal.Copy(
                    segment.Array, segment.Offset + (position - segmentStart), destination + nativeint (position - offset), n)
                position <- position + n
            segmentStart <- segmentEnd
        position - offset
    | _ -> 0

let immutableBufferChainSegments (id: int) : ArraySegment<byte> list option =
    match immutableBufferChainSegmentIndex id with
    | Some (segments, _) -> Some (segments |> Array.toList)
    | None -> None

/// Returns the cached segment array without allocating a list or flattening multi-segment chains.
/// Callers must not mutate the returned array or its backing segment bytes.
let immutableBufferChainSegmentArray (id: int) : ArraySegment<byte>[] option =
    match immutableBufferChainSegmentIndex id with
    | Some (segments, _) -> Some segments
    | None -> None

/// Invokes `consume` with each segment in order, avoiding flattening multi-segment chains.
let iterImmutableBufferChainSegments (id: int) (consume: ArraySegment<byte> -> unit) : bool =
    match immutableBufferChainSegmentIndex id with
    | Some (segments, _) ->
        for i in 0 .. segments.Length - 1 do
            let seg = segments.[i]
            if seg.Count > 0 then consume seg
        true
    | None -> false

/// Invokes `consume segments totalLength` without flattening multi-segment chains.
let withImmutableBufferChainSegments (id: int) (consume: ArraySegment<byte>[] -> int -> 'T) : 'T option =
    match immutableBufferChains.TryGetValue(id), immutableBufferChainSegmentIndex id with
    | (true, entry), Some (segments, _) -> Some (consume segments entry.Length)
    | _ -> None

/// The buffer chain the engine's VM dispatcher reads its input from (engine/vm/VmEntry.fs):
/// a fixed id, outside the range chain ids are allocated from (they count up from 1), that the
/// host replaces before each call. It crosses into the VM as a small integer (28 bits).
[<Literal>]
let EngineInputChainId = 0x0FFFFF01

/// Replaces the engine's input chain with `bytes` (copies defensively).
let setEngineInput (bytes: byte[]) : unit =
    releaseImmutableBufferChain EngineInputChainId |> ignore
    if bytes.Length > 0 then
        let segment = createImmutableBuffer bytes
        immutableBufferChains.[EngineInputChainId] <-
            {
                Node = SegmentList [| segment |]
                Length = bytes.Length
                RefCount = 1
                SegmentCache = None
                SegmentPrefixCache = None
            }

/// Replaces the engine's input chain with `bytes`, taking ownership without copying.
let setEngineInputOwned (bytes: byte[]) : unit =
    releaseImmutableBufferChain EngineInputChainId |> ignore
    if bytes.Length > 0 then
        let segment = createOwnedImmutableBuffer bytes
        immutableBufferChains.[EngineInputChainId] <-
            {
                Node = SegmentList [| segment |]
                Length = bytes.Length
                RefCount = 1
                SegmentCache = None
                SegmentPrefixCache = None
            }

/// Replaces the engine's input chain with a slice of `bytes`, taking ownership without copying.
let setEngineInputOwnedSlice (bytes: byte[]) (offset: int) (length: int) : unit =
    releaseImmutableBufferChain EngineInputChainId |> ignore
    if length > 0 then
        let segment = createOwnedImmutableBufferSlice bytes offset length
        immutableBufferChains.[EngineInputChainId] <-
            {
                Node = SegmentList [| segment |]
                Length = length
                RefCount = 1
                SegmentCache = None
                SegmentPrefixCache = None
            }

/// Returns the chain's bytes as a single ArraySegment without copying when the chain has
/// one segment; otherwise materializes a single contiguous array first.
/// Prefer `immutableBufferChainSegmentArray` / `iterImmutableBufferChainSegments` for segment-aware sinks.
let readImmutableBufferChainSegment (id: int) : ArraySegment<byte> option =
    match immutableBufferChains.TryGetValue(id), immutableBufferChainSegmentIndex id with
    | (true, entry), Some (segments, _) ->
        if segments.Length = 1 then
            Some segments.[0]
        else
            let output = Array.zeroCreate<byte> entry.Length
            let mutable offset = 0
            for i in 0 .. segments.Length - 1 do
                let seg = segments.[i]
                if seg.Count > 0 then
                    Buffer.BlockCopy(seg.Array, seg.Offset, output, offset, seg.Count)
                    offset <- offset + seg.Count
            Some (ArraySegment<byte>(output, 0, entry.Length))
    | _ -> None

let readImmutableBufferChain (id: int) : byte[] option =
    match immutableBufferChains.TryGetValue(id), immutableBufferChainSegmentIndex id with
    | (true, entry), Some (segments, _) ->
        let output = Array.zeroCreate<byte> entry.Length
        let mutable offset = 0
        for i in 0 .. segments.Length - 1 do
            let segment = segments.[i]
            if segment.Count > 0 then
                Buffer.BlockCopy(segment.Array, segment.Offset, output, offset, segment.Count)
                offset <- offset + segment.Count
        Some output
    | _ -> None

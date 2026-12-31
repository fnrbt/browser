#nowarn "9"
#nowarn "51"
/// Shared-memory bidirectional SPSC ring transport backed by a single Linux memfd
/// (two 4096 + 4 MiB rings) and an AF_UNIX SOCK_SEQPACKET sideband for SCM_RIGHTS fds.
module App.ShmRingTransport

open System
open System.Buffers.Binary
open System.Diagnostics
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Threading
open Microsoft.FSharp.NativeInterop
open Js.Asm

[<Literal>]
let HeaderBytes = 4096

[<Literal>]
let RingDataBytes = 4 * 1024 * 1024

[<Literal>]
let private RingDataMask = RingDataBytes - 1

[<Literal>]
let RingBytes = HeaderBytes + RingDataBytes

[<Literal>]
let TotalMemfdBytes = 8396800L // 2 * (4096 + 4 MiB)

[<Literal>]
let BulkThresholdBytes = 2 * 1024 * 1024

[<Literal>]
let MaxBulkPayloadBytes = 128 * 1024 * 1024

[<Literal>]
let MaxFdsPerMessage = 252

[<Literal>]
let private WrapSkipSentinel = 0xFFFFFFFFu

[<Literal>]
let private BulkMemfdKind = 255uy

[<Literal>]
let private BulkSlotKind = 254uy

[<Literal>]
let private FlagBulkMemfd = 1us

[<Literal>]
let private FlagBulkSlot = 2us

[<Literal>]
let private FlagBulkSlotHasFd = 4us

[<Literal>]
let private BulkSlotCount = 2

[<Literal>]
let private BulkSlotMinBytes = 4 * 1024 * 1024

// Cache-line padded header offsets inside each 4096-byte ring header:
// +0   producer cache line: writeHead (uint32), producerWaiters (int32)
// +64  consumer cache line: readTail (uint32), consumerWaiters (int32), closed (int32)
// +128 consumer bulk-slot ack cache line: slot0AckGen (uint32), slot1AckGen (uint32)
[<Literal>]
let private OffWriteHead = 0

[<Literal>]
let private OffProducerWaiters = 4

[<Literal>]
let private OffReadTail = 64

[<Literal>]
let private OffConsumerWaiters = 68

[<Literal>]
let private OffClosed = 72

[<Literal>]
let private OffSlotAckBase = 128

/// Zero-copy scoped reader callback. The borrowed payload span is valid ONLY for the
/// duration of this invocation; do NOT call Write or Close on the channel from inside.
type ScopedReadHandler<'T> = delegate of kind: byte * payload: ReadOnlySpan<byte> * fds: int[] -> 'T

module private NativePoll =
    [<Literal>]
    let POLLIN = 0x0001s

    [<Literal>]
    let POLLERR = 0x0008s

    [<Literal>]
    let POLLHUP = 0x0010s

    [<Literal>]
    let POLLNVAL = 0x0020s

    [<Literal>]
    let EINTR = 4

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type PollFd =
        val mutable Fd: int32
        val mutable Events: int16
        val mutable Revents: int16

    [<DllImport("libc", EntryPoint = "poll", SetLastError = true)>]
    extern int poll(nativeint fds, unativeint nfds, int timeout)

    let isSocketDead (fd: int) : bool =
        if fd < 0 then
            true
        else
            let mutable pfd = PollFd(Fd = fd, Events = POLLIN)
            let mutable rc = poll (NativePtr.toNativeInt &&pfd, 1un, 0)
            while rc < 0 && Marshal.GetLastPInvokeError() = EINTR do
                rc <- poll (NativePtr.toNativeInt &&pfd, 1un, 0)
            if rc <= 0 then
                false
            else
                let err = (pfd.Revents &&& (POLLERR ||| POLLNVAL)) <> 0s
                let hupWithoutData = (pfd.Revents &&& POLLHUP) <> 0s && (pfd.Revents &&& POLLIN) = 0s
                err || hupWithoutData

[<Struct>]
type private RingView =
    { WriteHeadAddr: nativeint
      ProducerWaitersAddr: nativeint
      ReadTailAddr: nativeint
      ConsumerWaitersAddr: nativeint
      ClosedAddr: nativeint
      SlotAckAddr: nativeint
      DataAddr: nativeint }

[<Struct>]
type private BulkSendSlot =
    val mutable Fd: int
    val mutable Ptr: nativeint
    val mutable Capacity: int
    val mutable Gen: uint32
    val mutable NeedsSendFd: bool

[<Struct>]
type private BulkRecvSlot =
    val mutable Ptr: nativeint
    val mutable Capacity: int

let private makeRingView (ringBase: nativeint) : RingView =
    { WriteHeadAddr = ringBase + nativeint OffWriteHead
      ProducerWaitersAddr = ringBase + nativeint OffProducerWaiters
      ReadTailAddr = ringBase + nativeint OffReadTail
      ConsumerWaitersAddr = ringBase + nativeint OffConsumerWaiters
      ClosedAddr = ringBase + nativeint OffClosed
      SlotAckAddr = ringBase + nativeint OffSlotAckBase
      DataAddr = ringBase + nativeint HeaderBytes }

let inline private readU32 (addr: nativeint) : uint32 =
    uint32 (Volatile.Read(&Unsafe.AsRef<int32>(addr.ToPointer())))

let inline private writeU32 (addr: nativeint) (value: uint32) : unit =
    Volatile.Write(&Unsafe.AsRef<int32>(addr.ToPointer()), int32 value)

let inline private readI32 (addr: nativeint) : int32 =
    Volatile.Read(&Unsafe.AsRef<int32>(addr.ToPointer()))

let inline private writeI32 (addr: nativeint) (value: int32) : unit =
    Volatile.Write(&Unsafe.AsRef<int32>(addr.ToPointer()), value)

let inline private incI32 (addr: nativeint) : int32 =
    Interlocked.Increment(&Unsafe.AsRef<int32>(addr.ToPointer()))

let inline private decI32 (addr: nativeint) : int32 =
    Interlocked.Decrement(&Unsafe.AsRef<int32>(addr.ToPointer()))

let inline private align8 (n: int) : int = (n + 7) &&& ~~~7

let private nextSlotCapacity (needed: int) : int =
    let mutable c = BulkSlotMinBytes
    while c < needed && c < MaxBulkPayloadBytes do
        c <- min MaxBulkPayloadBytes (c * 2)
    c

let private copySpans (dst: nativeint) (p1: ReadOnlySpan<byte>) (p2: ReadOnlySpan<byte>) (p3: ReadOnlySpan<byte>) : unit =
    let mutable cur = dst
    if p1.Length > 0 then
        p1.CopyTo(Span<byte>(cur.ToPointer(), p1.Length))
        cur <- cur + nativeint p1.Length
    if p2.Length > 0 then
        p2.CopyTo(Span<byte>(cur.ToPointer(), p2.Length))
        cur <- cur + nativeint p2.Length
    if p3.Length > 0 then
        p3.CopyTo(Span<byte>(cur.ToPointer(), p3.Length))

let private remainingTimeoutNs (timeoutMs: int) (startTs: int64) : int64 =
    if timeoutMs < 0 then
        -1L
    elif timeoutMs = 0 then
        0L
    else
        let elapsedMs = Stopwatch.GetElapsedTime(startTs).TotalMilliseconds
        let remMs = float timeoutMs - elapsedMs
        if remMs <= 0.0 then 0L else max 1L (int64 (remMs * 1_000_000.0))

let private closeAllFds (fds: int[]) (count: int) =
    for i = 0 to count - 1 do
        LinuxIpc.closeFd fds.[i]

/// Bidirectional shared-memory ring channel (Doc->Worker and Worker->Doc SPSC rings
/// in one memfd, plus a SOCK_SEQPACKET sideband for SCM_RIGHTS file descriptors).
[<Sealed>]
type ShmRingChannel private (ringMemfd: int, controlSockFd: int, basePtr: nativeint, writeRing: RingView, readRing: RingView) =
    let writeGate = obj()
    let readGate = obj()
    let mutable disposed = 0
    // Lazy 2-slot reusable bulk SHM pools (> 2 MiB payloads), avoiding per-message memfd/mmap churn.
    let sendSlots = Array.init BulkSlotCount (fun _ -> BulkSendSlot(Fd = -1, Ptr = 0n, Capacity = 0, Gen = 0u, NeedsSendFd = false))
    let recvSlots = Array.init BulkSlotCount (fun _ -> BulkRecvSlot(Ptr = 0n, Capacity = 0))

    let isRingClosed (ring: RingView) = Volatile.Read(&disposed) <> 0 || readI32 ring.ClosedAddr <> 0

    let wakeBoth (ring: RingView) =
        writeI32 ring.ClosedAddr 1
        Thread.MemoryBarrier()
        try LinuxIpc.futexWake ring.WriteHeadAddr Int32.MaxValue |> ignore with _ -> ()
        try LinuxIpc.futexWake ring.ReadTailAddr Int32.MaxValue |> ignore with _ -> ()

    let releaseSendSlot (i: int) =
        if sendSlots.[i].Ptr <> 0n then
            try LinuxIpc.munmapShared sendSlots.[i].Ptr (int64 sendSlots.[i].Capacity) with _ -> ()
            sendSlots.[i].Ptr <- 0n
        if sendSlots.[i].Fd >= 0 then
            try LinuxIpc.closeFd sendSlots.[i].Fd with _ -> ()
            sendSlots.[i].Fd <- -1
        sendSlots.[i].Capacity <- 0
        sendSlots.[i].NeedsSendFd <- false

    let releaseRecvSlot (i: int) =
        if recvSlots.[i].Ptr <> 0n then
            try LinuxIpc.munmapShared recvSlots.[i].Ptr (int64 recvSlots.[i].Capacity) with _ -> ()
            recvSlots.[i].Ptr <- 0n
        recvSlots.[i].Capacity <- 0

    let tryAcquireFreeSendSlot () : int =
        let mutable found = -1
        let mutable i = 0
        while found < 0 && i < BulkSlotCount do
            let gen = sendSlots.[i].Gen
            let ack = readU32 (writeRing.SlotAckAddr + nativeint (i * 4))
            if gen = 0u || int32 (ack - gen) >= 0 then
                found <- i
            i <- i + 1
        found

    let writeInlineVectored (recKind: byte) (recReserved: uint16)
                            (p1: ReadOnlySpan<byte>) (p2: ReadOnlySpan<byte>) (p3: ReadOnlySpan<byte>)
                            (allFds: int[]) (timeoutMs: int) : bool =
        let payloadLen = p1.Length + p2.Length + p3.Length
        let recSize = 8 + align8 payloadLen
        let startTs = if timeoutMs > 0 then Stopwatch.GetTimestamp() else 0L
        let mutable result = false
        let mutable doneLoop = false
        while not doneLoop do
            if isRingClosed writeRing then
                doneLoop <- true
            else
                let head = readU32 writeRing.WriteHeadAddr
                let tail = readU32 writeRing.ReadTailAddr
                let free = RingDataBytes - int (head - tail)
                let pos = int (head &&& uint32 RingDataMask)
                let toEnd = RingDataBytes - pos
                let needed = if toEnd >= recSize then recSize else toEnd + recSize
                if free >= needed then
                    let mutable fdOk = true
                    if allFds.Length > 0 then
                        let tag = NativePtr.stackalloc<byte> 4
                        NativePtr.set tag 0 (byte allFds.Length)
                        NativePtr.set tag 1 0uy
                        NativePtr.set tag 2 0uy
                        NativePtr.set tag 3 0uy
                        let tagSpan = ReadOnlySpan<byte>((NativePtr.toNativeInt tag).ToPointer(), 4)
                        try
                            let sent = LinuxIpc.sendMsgWithFds controlSockFd tagSpan (ReadOnlySpan<int>(allFds))
                            if sent <> 4 then fdOk <- false
                        with _ ->
                            fdOk <- false
                    if not fdOk then
                        doneLoop <- true
                    else
                        let writeOffset =
                            if toEnd >= recSize then pos
                            else
                                writeU32 (writeRing.DataAddr + nativeint pos) WrapSkipSentinel
                                0
                        let hdrAddr = writeRing.DataAddr + nativeint writeOffset
                        writeU32 hdrAddr (uint32 payloadLen)
                        NativePtr.write<byte> (NativePtr.ofNativeInt<byte> (hdrAddr + 4n)) recKind
                        NativePtr.write<byte> (NativePtr.ofNativeInt<byte> (hdrAddr + 5n)) (byte allFds.Length)
                        NativePtr.write<uint16> (NativePtr.ofNativeInt<uint16> (hdrAddr + 6n)) recReserved
                        if payloadLen > 0 then
                            copySpans (hdrAddr + 8n) p1 p2 p3
                        Thread.MemoryBarrier()
                        writeU32 writeRing.WriteHeadAddr (head + uint32 needed)
                        Thread.MemoryBarrier()
                        if readI32 writeRing.ConsumerWaitersAddr > 0 then
                            try LinuxIpc.futexWake writeRing.WriteHeadAddr 1 |> ignore with _ -> ()
                        result <- true
                        doneLoop <- true
                elif timeoutMs = 0 then
                    doneLoop <- true
                else
                    let mutable spins = 0
                    while spins < 64 && readU32 writeRing.ReadTailAddr = tail && not (isRingClosed writeRing) do
                        Thread.SpinWait(20)
                        spins <- spins + 1
                    if readU32 writeRing.ReadTailAddr = tail && not (isRingClosed writeRing) then
                        let remNs = remainingTimeoutNs timeoutMs startTs
                        if remNs = 0L then
                            doneLoop <- true
                        else
                            incI32 writeRing.ProducerWaitersAddr |> ignore
                            Thread.MemoryBarrier()
                            let waitRc =
                                if readU32 writeRing.ReadTailAddr = tail && not (isRingClosed writeRing) then
                                    try LinuxIpc.futexWait writeRing.ReadTailAddr (int32 tail) remNs
                                    with _ -> 2
                                else 1
                            decI32 writeRing.ProducerWaitersAddr |> ignore
                            if waitRc = 2 then
                                doneLoop <- true
        result

    /// Create an unmapped ring memfd + socketpair: struct (ringMemfd, docSockFd, workerSockFd).
    static member CreateRawPair() : struct (int * int * int) =
        let memfd = LinuxIpc.createMemfd "browser-shm-ring" TotalMemfdBytes
        try
            let sockA, sockB = LinuxIpc.socketpairUnix ()
            struct (memfd, sockA, sockB)
        with _ ->
            LinuxIpc.closeFd memfd
            reraise()

    /// Create a Document-side ShmRingChannel and peer descriptors (ringMemfd, peerSockFd).
    static member CreatePair() : ShmRingChannel * int * int =
        let struct (memfd, docSock, peerSock) = ShmRingChannel.CreateRawPair()
        let mutable peerMemfd = -1
        let mutable docChannel : ShmRingChannel option = None
        try
            peerMemfd <- LinuxIpc.dupFd memfd
            let ch = ShmRingChannel.Attach(memfd, docSock, false)
            docChannel <- Some ch
            ch, peerMemfd, peerSock
        with _ ->
            match docChannel with
            | Some ch -> ch.Close()
            | None ->
                LinuxIpc.closeFd docSock
                LinuxIpc.closeFd memfd
            LinuxIpc.closeFd peerMemfd
            LinuxIpc.closeFd peerSock
            reraise()

    /// Attach to an existing (ringMemfd, controlSockFd). Takes ownership of both fds.
    static member Attach(ringMemfd: int, controlSockFd: int, reverseDirection: bool) : ShmRingChannel =
        if ringMemfd < 0 then invalidArg (nameof ringMemfd) "Invalid ring memfd"
        if controlSockFd < 0 then invalidArg (nameof controlSockFd) "Invalid control socket fd"
        let basePtr = LinuxIpc.mmapShared ringMemfd TotalMemfdBytes 0L
        let ring0 = makeRingView basePtr
        let ring1 = makeRingView (basePtr + nativeint RingBytes)
        let writeRing, readRing = if reverseDirection then ring1, ring0 else ring0, ring1
        new ShmRingChannel(ringMemfd, controlSockFd, basePtr, writeRing, readRing)

    member _.IsClosed =
        if Volatile.Read(&disposed) <> 0 then true
        else
            lock readGate (fun () ->
                Volatile.Read(&disposed) <> 0 || readI32 readRing.ClosedAddr <> 0 || readI32 writeRing.ClosedAddr <> 0)

    member _.IsPeerSocketClosed() =
        Volatile.Read(&disposed) <> 0 || NativePoll.isSocketDead controlSockFd

    member _.HasPending() : bool =
        if Volatile.Read(&disposed) <> 0 then false
        else
            lock readGate (fun () ->
                Volatile.Read(&disposed) = 0 && readU32 readRing.WriteHeadAddr <> readU32 readRing.ReadTailAddr)

    /// Write up to 3 contiguous spans as one message (zero flattening copy) and optional fds
    /// (caller retains ownership of passed fds). Payloads > 2 MiB use the reusable 2-slot bulk
    /// SHM pool (falling back to an ephemeral bulk memfd only if both slots are busy).
    member _.WriteVectored(kind: byte, part1: ReadOnlySpan<byte>, part2: ReadOnlySpan<byte>, part3: ReadOnlySpan<byte>, fds: int[], timeoutMs: int) : bool =
        let fds = if isNull fds then [||] else fds
        if fds.Length > MaxFdsPerMessage then
            invalidArg (nameof fds) "Too many file descriptors for single message"
        let totalLen64 = int64 part1.Length + int64 part2.Length + int64 part3.Length
        if totalLen64 > int64 MaxBulkPayloadBytes then
            invalidArg (nameof part1) "Payload exceeds bulk memfd limit"
        let totalLen = int totalLen64
        Monitor.Enter(writeGate)
        try
            if isRingClosed writeRing then
                false
            elif totalLen > BulkThresholdBytes then
                let mutable slotIdx = tryAcquireFreeSendSlot ()
                if slotIdx < 0 then
                    let mutable spins = 0
                    while slotIdx < 0 && spins < 64 && not (isRingClosed writeRing) do
                        Thread.SpinWait(20)
                        slotIdx <- tryAcquireFreeSendSlot ()
                        spins <- spins + 1
                if slotIdx >= 0 && not (isRingClosed writeRing) then
                    let mutable slotCap = sendSlots.[slotIdx].Capacity
                    let mutable needsFd = sendSlots.[slotIdx].NeedsSendFd
                    if sendSlots.[slotIdx].Fd < 0 || slotCap < totalLen then
                        releaseSendSlot slotIdx
                        let newCap = nextSlotCapacity totalLen
                        let mfd = LinuxIpc.createMemfd "browser-shm-bulk-slot" (int64 newCap)
                        let ptr =
                            try LinuxIpc.mmapShared mfd (int64 newCap) 0L
                            with _ ->
                                try LinuxIpc.closeFd mfd with _ -> ()
                                reraise()
                        sendSlots.[slotIdx].Fd <- mfd
                        sendSlots.[slotIdx].Ptr <- ptr
                        sendSlots.[slotIdx].Capacity <- newCap
                        sendSlots.[slotIdx].NeedsSendFd <- true
                        slotCap <- newCap
                        needsFd <- true
                    copySpans sendSlots.[slotIdx].Ptr part1 part2 part3
                    let nextGen =
                        let g = sendSlots.[slotIdx].Gen + 1u
                        if g = 0u then 1u else g
                    let desc = NativePtr.stackalloc<byte> 24
                    let descSpan = Span<byte>((NativePtr.toNativeInt desc).ToPointer(), 24)
                    BinaryPrimitives.WriteUInt32LittleEndian(descSpan.Slice(0, 4), uint32 kind)
                    BinaryPrimitives.WriteInt64LittleEndian(descSpan.Slice(4, 8), int64 totalLen)
                    BinaryPrimitives.WriteUInt32LittleEndian(descSpan.Slice(12, 4), uint32 slotIdx)
                    BinaryPrimitives.WriteUInt32LittleEndian(descSpan.Slice(16, 4), nextGen)
                    BinaryPrimitives.WriteUInt32LittleEndian(descSpan.Slice(20, 4), uint32 slotCap)
                    let recReserved = FlagBulkSlot ||| (if needsFd then FlagBulkSlotHasFd else 0us)
                    let allFds =
                        if needsFd then
                            let arr = Array.zeroCreate<int> (fds.Length + 1)
                            if fds.Length > 0 then Array.Copy(fds, 0, arr, 0, fds.Length)
                            arr.[fds.Length] <- sendSlots.[slotIdx].Fd
                            arr
                        else fds
                    let descRo = ReadOnlySpan<byte>((NativePtr.toNativeInt desc).ToPointer(), 24)
                    let ok = writeInlineVectored BulkSlotKind recReserved descRo ReadOnlySpan<byte>.Empty ReadOnlySpan<byte>.Empty allFds timeoutMs
                    if ok then
                        sendSlots.[slotIdx].Gen <- nextGen
                        sendSlots.[slotIdx].NeedsSendFd <- false
                    ok
                else
                    // Both reusable slots busy (or closed): fall back to ephemeral bulk memfd so we never deadlock.
                    let bulkFd = LinuxIpc.createMemfd "browser-shm-bulk" (int64 totalLen)
                    try
                        let bulkPtr = LinuxIpc.mmapShared bulkFd (int64 totalLen) 0L
                        try
                            copySpans bulkPtr part1 part2 part3
                        finally
                            LinuxIpc.munmapShared bulkPtr (int64 totalLen)
                        let desc = NativePtr.stackalloc<byte> 12
                        let descSpan = Span<byte>((NativePtr.toNativeInt desc).ToPointer(), 12)
                        BinaryPrimitives.WriteUInt32LittleEndian(descSpan.Slice(0, 4), uint32 kind)
                        BinaryPrimitives.WriteInt64LittleEndian(descSpan.Slice(4, 8), int64 totalLen)
                        let allFds = Array.zeroCreate<int> (fds.Length + 1)
                        if fds.Length > 0 then Array.Copy(fds, 0, allFds, 0, fds.Length)
                        allFds.[fds.Length] <- bulkFd
                        writeInlineVectored BulkMemfdKind FlagBulkMemfd (ReadOnlySpan<byte>((NativePtr.toNativeInt desc).ToPointer(), 12)) ReadOnlySpan<byte>.Empty ReadOnlySpan<byte>.Empty allFds timeoutMs
                    finally
                        LinuxIpc.closeFd bulkFd
            else
                writeInlineVectored kind 0us part1 part2 part3 fds timeoutMs
        finally
            Monitor.Exit(writeGate)

    /// Write a message and optional fds (caller retains ownership of passed fds).
    /// Payloads > 2 MiB transparently use the reusable bulk SHM pool.
    member this.Write(kind: byte, payload: ReadOnlySpan<byte>, fds: int[], timeoutMs: int) : bool =
        this.WriteVectored(kind, payload, ReadOnlySpan<byte>.Empty, ReadOnlySpan<byte>.Empty, fds, timeoutMs)

    /// Read the next message with a zero-copy borrowed ReadOnlySpan<byte> lease (or None on timeout / closed empty ring).
    /// Holds the consumer lease until `handler` returns, so inline ring space and reusable bulk slots
    /// are never overwritten mid-read. Caller owns any user fds passed to `handler` and must close them.
    member _.ReadScoped<'T>(timeoutMs: int, handler: ScopedReadHandler<'T>) : 'T option =
        lock readGate (fun () ->
            if Volatile.Read(&disposed) <> 0 then
                None
            else
                let startTs = if timeoutMs > 0 then Stopwatch.GetTimestamp() else 0L
                let mutable outcome : 'T option = None
                let mutable doneLoop = false
                while not doneLoop do
                    let head = readU32 readRing.WriteHeadAddr
                    let tail = readU32 readRing.ReadTailAddr
                    if head <> tail then
                        let pos = int (tail &&& uint32 RingDataMask)
                        let mutable firstWord = readU32 (readRing.DataAddr + nativeint pos)
                        let mutable curTail = tail
                        let mutable recPos = pos
                        if firstWord = WrapSkipSentinel then
                            let toEnd = RingDataBytes - pos
                            curTail <- curTail + uint32 toEnd
                            recPos <- 0
                            firstWord <- readU32 readRing.DataAddr
                        let payloadLen = int firstWord
                        if payloadLen < 0 || payloadLen > BulkThresholdBytes then
                            invalidOp "Corrupt shm ring record length"
                        let hdrAddr = readRing.DataAddr + nativeint recPos
                        let recKind = NativePtr.read<byte> (NativePtr.ofNativeInt<byte> (hdrAddr + 4n))
                        let fdCount = int (NativePtr.read<byte> (NativePtr.ofNativeInt<byte> (hdrAddr + 5n)))
                        let recReserved = NativePtr.read<uint16> (NativePtr.ofNativeInt<uint16> (hdrAddr + 6n))
                        let recSize = 8 + align8 payloadLen
                        let nextTail = curTail + uint32 recSize
                        let advanceTail () =
                            Thread.MemoryBarrier()
                            writeU32 readRing.ReadTailAddr nextTail
                            Thread.MemoryBarrier()
                            if readI32 readRing.ProducerWaitersAddr > 0 then
                                try LinuxIpc.futexWake readRing.ReadTailAddr 1 |> ignore with _ -> ()
                        let mutable receivedFds : int[] = [||]
                        let mutable fdsOk = true
                        if fdCount > 0 then
                            let fdsBuf = Array.zeroCreate<int> fdCount
                            let tag = NativePtr.stackalloc<byte> 4
                            let tagSpan = Span<byte>((NativePtr.toNativeInt tag).ToPointer(), 4)
                            try
                                let struct (bytesRead, fdsRead) = LinuxIpc.recvMsgWithFds controlSockFd tagSpan (fdsBuf.AsSpan())
                                if bytesRead <> 4 || fdsRead <> fdCount then
                                    closeAllFds fdsBuf fdsRead
                                    fdsOk <- false
                                else
                                    receivedFds <- fdsBuf
                            with _ ->
                                fdsOk <- false
                        if not fdsOk then
                            advanceTail ()
                            doneLoop <- true
                        elif recKind = BulkSlotKind && (recReserved &&& FlagBulkSlot) <> 0us then
                            if payloadLen <> 24 then
                                advanceTail ()
                                closeAllFds receivedFds receivedFds.Length
                                invalidOp "Corrupt bulk slot descriptor"
                            let descSpan = ReadOnlySpan<byte>((hdrAddr + 8n).ToPointer(), 24)
                            let origKind = byte (BinaryPrimitives.ReadUInt32LittleEndian(descSpan.Slice(0, 4)))
                            let origLen = BinaryPrimitives.ReadInt64LittleEndian(descSpan.Slice(4, 8))
                            let slotId = int (BinaryPrimitives.ReadUInt32LittleEndian(descSpan.Slice(12, 4)))
                            let slotGen = BinaryPrimitives.ReadUInt32LittleEndian(descSpan.Slice(16, 4))
                            let slotCap = int (BinaryPrimitives.ReadUInt32LittleEndian(descSpan.Slice(20, 4)))
                            let hasNewFd = (recReserved &&& FlagBulkSlotHasFd) <> 0us
                            advanceTail ()
                            if slotId < 0 || slotId >= BulkSlotCount || origLen < 0L || origLen > int64 MaxBulkPayloadBytes || slotCap <= 0 || slotCap > MaxBulkPayloadBytes || origLen > int64 slotCap then
                                closeAllFds receivedFds receivedFds.Length
                                invalidOp "Bulk slot descriptor out of range"
                            let userFds =
                                if hasNewFd then
                                    if receivedFds.Length < 1 then
                                        invalidOp "Missing bulk slot file descriptor"
                                    let slotFd = receivedFds.[receivedFds.Length - 1]
                                    let uf = if receivedFds.Length = 1 then [||] else receivedFds.[0 .. receivedFds.Length - 2]
                                    releaseRecvSlot slotId
                                    try
                                        let mapped =
                                            try LinuxIpc.mmapShared slotFd (int64 slotCap) 0L
                                            finally LinuxIpc.closeFd slotFd
                                        recvSlots.[slotId].Ptr <- mapped
                                        recvSlots.[slotId].Capacity <- slotCap
                                    with _ ->
                                        closeAllFds uf uf.Length
                                        reraise()
                                    uf
                                else receivedFds
                            if recvSlots.[slotId].Ptr = 0n || int64 recvSlots.[slotId].Capacity < origLen then
                                closeAllFds userFds userFds.Length
                                invalidOp "Bulk slot not mapped for read"
                            try
                                try
                                    let bulkSpan = ReadOnlySpan<byte>(recvSlots.[slotId].Ptr.ToPointer(), int origLen)
                                    outcome <- Some (handler.Invoke(origKind, bulkSpan, userFds))
                                    doneLoop <- true
                                with _ ->
                                    closeAllFds userFds userFds.Length
                                    reraise()
                            finally
                                Thread.MemoryBarrier()
                                writeU32 (readRing.SlotAckAddr + nativeint (slotId * 4)) slotGen
                        elif recKind = BulkMemfdKind && (recReserved &&& FlagBulkMemfd) <> 0us then
                            if payloadLen <> 12 || receivedFds.Length < 1 then
                                advanceTail ()
                                closeAllFds receivedFds receivedFds.Length
                                invalidOp "Corrupt bulk memfd descriptor"
                            let descSpan = ReadOnlySpan<byte>((hdrAddr + 8n).ToPointer(), 12)
                            let origKind = byte (BinaryPrimitives.ReadUInt32LittleEndian(descSpan.Slice(0, 4)))
                            let origLen = BinaryPrimitives.ReadInt64LittleEndian(descSpan.Slice(4, 8))
                            advanceTail ()
                            let bulkFd = receivedFds.[receivedFds.Length - 1]
                            let userFds =
                                if receivedFds.Length = 1 then [||]
                                else receivedFds.[0 .. receivedFds.Length - 2]
                            try
                                try
                                    if origLen < 0L || origLen > int64 MaxBulkPayloadBytes then
                                        invalidOp "Bulk memfd length out of range"
                                    if origLen = 0L then
                                        outcome <- Some (handler.Invoke(origKind, ReadOnlySpan<byte>.Empty, userFds))
                                    else
                                        let bulkPtr = LinuxIpc.mmapShared bulkFd origLen 0L
                                        try
                                            let bulkSpan = ReadOnlySpan<byte>(bulkPtr.ToPointer(), int origLen)
                                            outcome <- Some (handler.Invoke(origKind, bulkSpan, userFds))
                                        finally
                                            LinuxIpc.munmapShared bulkPtr origLen
                                    doneLoop <- true
                                with _ ->
                                    closeAllFds userFds userFds.Length
                                    reraise()
                            finally
                                LinuxIpc.closeFd bulkFd
                        else
                            try
                                let payloadSpan = ReadOnlySpan<byte>((hdrAddr + 8n).ToPointer(), payloadLen)
                                outcome <- Some (handler.Invoke(recKind, payloadSpan, receivedFds))
                                doneLoop <- true
                            finally
                                advanceTail ()
                    elif isRingClosed readRing || timeoutMs = 0 then
                        doneLoop <- true
                    else
                        let mutable spins = 0
                        while spins < 64 && readU32 readRing.WriteHeadAddr = tail && not (isRingClosed readRing) do
                            Thread.SpinWait(20)
                            spins <- spins + 1
                        if readU32 readRing.WriteHeadAddr = tail && not (isRingClosed readRing) then
                            let remNs = remainingTimeoutNs timeoutMs startTs
                            if remNs = 0L then
                                doneLoop <- true
                            else
                                incI32 readRing.ConsumerWaitersAddr |> ignore
                                Thread.MemoryBarrier()
                                let waitRc =
                                    if readU32 readRing.WriteHeadAddr = tail && not (isRingClosed readRing) then
                                        try LinuxIpc.futexWait readRing.WriteHeadAddr (int32 tail) remNs
                                        with _ -> 2
                                    else 1
                                decI32 readRing.ConsumerWaitersAddr |> ignore
                                if waitRc = 2 then
                                    doneLoop <- true
                outcome)

    /// Read the next message (or None on timeout / closed empty ring).
    /// Caller owns any returned fds and must close them when done.
    member this.Read(timeoutMs: int) : struct (byte * byte[] * int[]) option =
        this.ReadScoped(timeoutMs, ScopedReadHandler(fun kind span fds ->
            let bytes = if span.Length = 0 then [||] else span.ToArray()
            struct (kind, bytes, fds)))

    member _.Close() =
        if Interlocked.Exchange(&disposed, 1) = 0 then
            wakeBoth writeRing
            wakeBoth readRing
            lock writeGate (fun () ->
                lock readGate (fun () ->
                    for i = 0 to BulkSlotCount - 1 do
                        releaseSendSlot i
                        releaseRecvSlot i
                    LinuxIpc.munmapShared basePtr TotalMemfdBytes
                    LinuxIpc.closeFd controlSockFd
                    LinuxIpc.closeFd ringMemfd))

    interface IDisposable with
        member this.Dispose() = this.Close()

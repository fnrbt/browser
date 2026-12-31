#nowarn "9"
module App.EngineProcessTransport

open System
open System.IO
open System.IO.MemoryMappedFiles
open System.IO.Pipes
open System.Net.Sockets
open System.Runtime.CompilerServices
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Microsoft.FSharp.NativeInterop
open Js.Asm

[<Literal>]
let CanvasShmCapacity = 64 * 1024 * 1024 // matches CanvasBacking/CanvasRaster 16777216 px (64 MiB RGBA)

type SharedCanvasShm private (path: string, ownsFile: bool, mmf: MemoryMappedFile option, accessor: MemoryMappedViewAccessor option, basePtr: nativeint, capacity: int, usesRawMmap: bool, memfd: int) =
    let mutable refCount = 1
    let mutable ptrAcquired = true
    let mutable unlinked = 0
    let mutable ownedFd = memfd

    static let shmPath (session: Guid) =
        if OperatingSystem.IsLinux() then
            sprintf "/dev/shm/browser-canvas-%s.shm" (session.ToString("N"))
        else
            let dir = if Directory.Exists "/dev/shm" then "/dev/shm" else Path.GetTempPath()
            Path.Combine(dir, sprintf "browser-canvas-%s.shm" (session.ToString("N")))

    member _.BasePtr = basePtr
    member _.Capacity = capacity

    /// Return a duplicated memfd handle for SCM_RIGHTS transfer to a worker, or -1 if unavailable.
    member _.DupFd() : int =
        let fd = Volatile.Read(&ownedFd)
        if fd >= 0 && OperatingSystem.IsLinux() && Volatile.Read(&refCount) > 0 then
            try LinuxIpc.dupFd fd
            with _ -> -1
        else -1

    member _.UnlinkFile() =
        if ownsFile && not (String.IsNullOrEmpty path) && Interlocked.Exchange(&unlinked, 1) = 0 then
            if OperatingSystem.IsLinux() then
                LinuxIpc.unlinkPath path
            else
                try if File.Exists path then File.Delete path with _ -> ()

    member _.AddRef() : bool =
        let rec spin () =
            let cur = Volatile.Read(&refCount)
            if cur <= 0 then false
            elif Interlocked.CompareExchange(&refCount, cur + 1, cur) = cur then true
            else spin ()
        spin ()

    member this.Release() =
        if Interlocked.Decrement(&refCount) = 0 then
            if usesRawMmap then
                if ptrAcquired then
                    ptrAcquired <- false
                    try LinuxIpc.munmapShared basePtr (int64 capacity) with _ -> ()
            else
                if ptrAcquired then
                    ptrAcquired <- false
                    match accessor with
                    | Some a -> try a.SafeMemoryMappedViewHandle.ReleasePointer() with _ -> ()
                    | None -> ()
                match accessor with
                | Some a -> try a.Dispose() with _ -> ()
                | None -> ()
                match mmf with
                | Some m -> try m.Dispose() with _ -> ()
                | None -> ()
            let fd = Interlocked.Exchange(&ownedFd, -1)
            if fd >= 0 then
                try LinuxIpc.closeFd fd with _ -> ()
            this.UnlinkFile()

    interface IDisposable with
        member this.Dispose() = this.Release()

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    static member private CreateManaged(path: string) : SharedCanvasShm option =
        try
            let opts = FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite)
            if not (OperatingSystem.IsWindows()) then
                opts.UnixCreateMode <- Nullable(UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            use fs = new FileStream(path, opts)
            fs.SetLength(int64 CanvasShmCapacity)
            let mmf = MemoryMappedFile.CreateFromFile(fs, null, int64 CanvasShmCapacity, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false)
            let accessor = mmf.CreateViewAccessor(0L, int64 CanvasShmCapacity, MemoryMappedFileAccess.ReadWrite)
            let mutable ptr = NativePtr.ofNativeInt<byte> 0n
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(&ptr)
            Some (new SharedCanvasShm(path, true, Some mmf, Some accessor, NativePtr.toNativeInt ptr, CanvasShmCapacity, false, -1))
        with _ ->
            try if File.Exists path then File.Delete path with _ -> ()
            None

    [<MethodImpl(MethodImplOptions.NoInlining)>]
    static member private OpenManaged(path: string) : SharedCanvasShm option =
        try
            if not (File.Exists path) then None
            else
                use fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)
                let cap = int fs.Length
                if cap <= 0 then None
                else
                    let mmf = MemoryMappedFile.CreateFromFile(fs, null, int64 cap, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false)
                    let accessor = mmf.CreateViewAccessor(0L, int64 cap, MemoryMappedFileAccess.ReadWrite)
                    let mutable ptr = NativePtr.ofNativeInt<byte> 0n
                    accessor.SafeMemoryMappedViewHandle.AcquirePointer(&ptr)
                    Some (new SharedCanvasShm(path, false, Some mmf, Some accessor, NativePtr.toNativeInt ptr, cap, false, -1))
        with _ ->
            None

    /// Create a lazy sparse Linux memfd-backed canvas SHM (zero /dev/shm path, bwrap-safe).
    /// Retains the fd until Release() so DupFd() can pass it to the worker via SCM_RIGHTS.
    static member CreateMemfd(capacity: int) : SharedCanvasShm option =
        if not (OperatingSystem.IsLinux()) then None
        else
            let cap = if capacity <= 0 then CanvasShmCapacity else min CanvasShmCapacity capacity
            let mutable fd = -1
            let mutable ptr = 0n
            try
                fd <- LinuxIpc.createMemfd "browser-canvas" (int64 cap)
                ptr <- LinuxIpc.mmapShared fd (int64 cap) 0L
                Some (new SharedCanvasShm("", false, None, None, ptr, cap, true, fd))
            with _ ->
                if ptr <> 0n then try LinuxIpc.munmapShared ptr (int64 cap) with _ -> ()
                if fd >= 0 then try LinuxIpc.closeFd fd with _ -> ()
                None

    /// Attach to a received canvas memfd (takes ownership of `fd` and closes it after mmap).
    static member AttachFd(fd: int, capacity: int) : SharedCanvasShm option =
        if fd < 0 then None
        elif not (OperatingSystem.IsLinux()) || capacity <= 0 || capacity > CanvasShmCapacity then
            try LinuxIpc.closeFd fd with _ -> ()
            None
        else
            try
                let ptr =
                    try LinuxIpc.mmapShared fd (int64 capacity) 0L
                    finally LinuxIpc.closeFd fd
                Some (new SharedCanvasShm("", false, None, None, ptr, capacity, true, -1))
            with _ ->
                None

    static member Create(session: Guid) : SharedCanvasShm option =
        let path = shmPath session
        if OperatingSystem.IsLinux() then
            try
                let fd, cap = LinuxIpc.openShmFile path true (int64 CanvasShmCapacity)
                let ptr =
                    try LinuxIpc.mmapShared fd cap 0L
                    finally LinuxIpc.closeFd fd
                Some (new SharedCanvasShm(path, true, None, None, ptr, int cap, true, -1))
            with _ ->
                LinuxIpc.unlinkPath path
                None
        else
            SharedCanvasShm.CreateManaged(path)

    static member Open(session: Guid) : SharedCanvasShm option =
        let path = shmPath session
        if OperatingSystem.IsLinux() then
            try
                let fd, cap = LinuxIpc.openShmFile path false 0L
                if cap <= 0L then
                    LinuxIpc.closeFd fd
                    None
                else
                    let ptr =
                        try LinuxIpc.mmapShared fd cap 0L
                        finally LinuxIpc.closeFd fd
                    Some (new SharedCanvasShm(path, false, None, None, ptr, int cap, true, -1))
            with _ ->
                None
        else
            SharedCanvasShm.OpenManaged(path)

/// Parent-owned append-only shared memory for system font bytes (memfd + SCM_RIGHTS,
/// safe inside `bwrap --dev /dev`). Workers map PROT_READ only and intercept query tag 20 locally.
module SharedFontShm =
    open System.Collections.Generic
    [<Literal>]
    let TotalBytes = 67108864L // 64 MiB sparse memfd
    [<Literal>]
    let private Magic = 0x31465453 // "STF1"
    [<Literal>]
    let private Version = 1
    [<Literal>]
    let private SlotTableOffset = 4096
    [<Literal>]
    let private SlotCapacity = 2048
    [<Literal>]
    let private SlotBytes = 16
    [<Literal>]
    let private DataOffset = 36864 // 4096 + 2048 * 16 = 36864 (page-aligned)
    [<Literal>]
    let private DataCapacity = 67072000 // int TotalBytes - DataOffset
    [<Literal>]
    let private PublishedCountOffset = 64
    [<Literal>]
    let private DataCursorOffset = 68

    let private writeI32 (ptr: nativeint) (off: int) (v: int) =
        Marshal.WriteInt32(ptr, off, v)

    let private readI32 (ptr: nativeint) (off: int) : int =
        Marshal.ReadInt32(ptr, off)

    type Writer private (fd: int, ptr: nativeint) =
        let gate = obj ()
        let published = HashSet<int>()
        let mutable slotCount = 0
        let mutable dataCursor = 0
        let mutable disposed = false

        static let instance =
            lazy (
                if not (OperatingSystem.IsLinux()) then None
                else
                    let mutable fd = -1
                    let mutable ptr = 0n
                    try
                        fd <- LinuxIpc.createMemfd "browser-fonts" TotalBytes
                        ptr <- LinuxIpc.mmapShared fd TotalBytes 0L
                        writeI32 ptr 0 Magic
                        writeI32 ptr 4 Version
                        writeI32 ptr 8 SlotCapacity
                        writeI32 ptr 12 DataOffset
                        writeI32 ptr 16 DataCapacity
                        writeI32 ptr PublishedCountOffset 0
                        writeI32 ptr DataCursorOffset 0
                        let w = new Writer(fd, ptr)
                        AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> (w :> IDisposable).Dispose())
                        Some w
                    with _ ->
                        if ptr <> 0n then LinuxIpc.munmapShared ptr TotalBytes
                        if fd >= 0 then LinuxIpc.closeFd fd
                        None)

        static member TryDefault() : Writer option = instance.Value

        member _.DupFd() : int =
            lock gate (fun () ->
                if disposed || fd < 0 then -1
                else
                    try LinuxIpc.dupFd fd
                    with _ -> -1)

        member _.Publish(handle: int, bytes: byte[]) : unit =
            if handle > 0 && not (isNull bytes) && bytes.Length > 0 then
                lock gate (fun () ->
                    if not disposed && not (published.Contains handle) && slotCount < SlotCapacity then
                        let aligned = (bytes.Length + 7) &&& (~~~7)
                        if aligned > 0 && dataCursor <= DataCapacity - aligned then
                            let offset = dataCursor
                            Marshal.Copy(bytes, 0, ptr + nativeint (DataOffset + offset), bytes.Length)
                            let slotOff = SlotTableOffset + slotCount * SlotBytes
                            writeI32 ptr slotOff handle
                            writeI32 ptr (slotOff + 4) offset
                            writeI32 ptr (slotOff + 8) bytes.Length
                            writeI32 ptr (slotOff + 12) 1
                            Threading.Thread.MemoryBarrier()
                            dataCursor <- offset + aligned
                            let nextCount = slotCount + 1
                            slotCount <- nextCount
                            published.Add handle |> ignore
                            writeI32 ptr PublishedCountOffset nextCount
                            Threading.Thread.MemoryBarrier()
                            writeI32 ptr DataCursorOffset dataCursor)

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    if not disposed then
                        disposed <- true
                        if ptr <> 0n then LinuxIpc.munmapShared ptr TotalBytes
                        if fd >= 0 then LinuxIpc.closeFd fd)

    type Reader private (ptr: nativeint) =
        let gate = obj ()
        let index = Dictionary<int, struct (int * int)>()
        let mutable lastSeen = 0
        let mutable disposed = false

        static member TryAttachReadOnly(fd: int) : Reader option =
            if fd < 0 || not (OperatingSystem.IsLinux()) then
                if fd >= 0 then LinuxIpc.closeFd fd
                None
            else
                let mutable ptr = 0n
                try
                    ptr <-
                        try LinuxIpc.mmapReadOnly fd TotalBytes 0L
                        finally LinuxIpc.closeFd fd
                    if readI32 ptr 0 = Magic
                       && readI32 ptr 4 = Version
                       && readI32 ptr 8 = SlotCapacity
                       && readI32 ptr 12 = DataOffset
                       && readI32 ptr 16 = DataCapacity then
                        Some (new Reader(ptr))
                    else
                        LinuxIpc.munmapShared ptr TotalBytes
                        None
                with _ ->
                    if ptr <> 0n then LinuxIpc.munmapShared ptr TotalBytes
                    None

        member _.TryLength(handle: int) : int =
            if handle <= 0 then -1
            else
                lock gate (fun () ->
                    if disposed then -1
                    else
                        let mutable entry = Unchecked.defaultof<struct (int * int)>
                        if not (index.TryGetValue(handle, &entry)) then
                            let pubCount = readI32 ptr PublishedCountOffset
                            Threading.Thread.MemoryBarrier()
                            let clamped = min SlotCapacity pubCount
                            if clamped > lastSeen then
                                for i = lastSeen to clamped - 1 do
                                    let slotOff = SlotTableOffset + i * SlotBytes
                                    let h = readI32 ptr slotOff
                                    let off = readI32 ptr (slotOff + 4)
                                    let len = readI32 ptr (slotOff + 8)
                                    if h > 0 && off >= 0 && len > 0 && off <= DataCapacity - len then
                                        index.[h] <- struct (off, len)
                                lastSeen <- clamped
                            if not (index.TryGetValue(handle, &entry)) then -1
                            else
                                let struct (_, totalLen) = entry
                                totalLen
                        else
                            let struct (_, totalLen) = entry
                            totalLen)

        member _.TryCopyTo(handle: int, start: int, dest: nativeint, count: int) : int =
            if handle <= 0 || start < 0 || count < 0 || dest = 0n then -1
            else
                lock gate (fun () ->
                    if disposed then -1
                    else
                        let mutable entry = Unchecked.defaultof<struct (int * int)>
                        if not (index.TryGetValue(handle, &entry)) then
                            let pubCount = readI32 ptr PublishedCountOffset
                            Threading.Thread.MemoryBarrier()
                            let clamped = min SlotCapacity pubCount
                            if clamped > lastSeen then
                                for i = lastSeen to clamped - 1 do
                                    let slotOff = SlotTableOffset + i * SlotBytes
                                    let h = readI32 ptr slotOff
                                    let off = readI32 ptr (slotOff + 4)
                                    let len = readI32 ptr (slotOff + 8)
                                    if h > 0 && off >= 0 && len > 0 && off <= DataCapacity - len then
                                        index.[h] <- struct (off, len)
                                lastSeen <- clamped
                            if not (index.TryGetValue(handle, &entry)) then -1
                            else
                                let struct (off, totalLen) = entry
                                if start > totalLen then -1
                                else
                                    let take = min count (totalLen - start)
                                    if take > 0 then
                                        Buffer.MemoryCopy(
                                            (ptr + nativeint (DataOffset + off + start)).ToPointer(),
                                            dest.ToPointer(),
                                            int64 take,
                                            int64 take)
                                    take
                        else
                            let struct (off, totalLen) = entry
                            if start > totalLen then -1
                            else
                                let take = min count (totalLen - start)
                                if take > 0 then
                                    Buffer.MemoryCopy(
                                        (ptr + nativeint (DataOffset + off + start)).ToPointer(),
                                        dest.ToPointer(),
                                        int64 take,
                                        int64 take)
                                take)

        member _.TryReadSlice(handle: int, start: int, count: int) : (byte[] * int) option =
            if handle <= 0 || start < 0 || count <= 0 then None
            else
                lock gate (fun () ->
                    if disposed then None
                    else
                        let mutable entry = Unchecked.defaultof<struct (int * int)>
                        if not (index.TryGetValue(handle, &entry)) then
                            let pubCount = readI32 ptr PublishedCountOffset
                            Threading.Thread.MemoryBarrier()
                            let clamped = min SlotCapacity pubCount
                            if clamped > lastSeen then
                                for i = lastSeen to clamped - 1 do
                                    let slotOff = SlotTableOffset + i * SlotBytes
                                    let h = readI32 ptr slotOff
                                    let off = readI32 ptr (slotOff + 4)
                                    let len = readI32 ptr (slotOff + 8)
                                    if h > 0 && off >= 0 && len > 0 && off <= DataCapacity - len then
                                        index.[h] <- struct (off, len)
                                lastSeen <- clamped
                            if not (index.TryGetValue(handle, &entry)) then None
                            else
                                let struct (off, totalLen) = entry
                                if start > totalLen then None
                                else
                                    let take = min count (totalLen - start)
                                    let buf = Array.zeroCreate<byte> take
                                    if take > 0 then
                                        Marshal.Copy(ptr + nativeint (DataOffset + off + start), buf, 0, take)
                                    Some (buf, totalLen)
                        else
                            let struct (off, totalLen) = entry
                            if start > totalLen then None
                            else
                                let take = min count (totalLen - start)
                                let buf = Array.zeroCreate<byte> take
                                if take > 0 then
                                    Marshal.Copy(ptr + nativeint (DataOffset + off + start), buf, 0, take)
                                Some (buf, totalLen))

        interface IDisposable with
            member _.Dispose() =
                lock gate (fun () ->
                    if not disposed then
                        disposed <- true
                        if ptr <> 0n then LinuxIpc.munmapShared ptr TotalBytes)

/// Double-buffered sparse memfd command buffer for DisplayList SHM (P1/P2/P3).
///
/// Exact memory layout (zero overlap with the 128-byte "DSL1" payload header):
///   Control page [0x0000 .. 0x0FFF] (4096 bytes):
///     0x00 .. 0x1B: immutable header (Magic="BDL1", Version=1, SlotCount=2, SlotStride,
///                   Slot0Offset=0x1000, Slot1Offset=0x1000+SlotStride, Flags)
///     0x40 .. 0x57: producer cache line (PublishedGen:i64, PublishedSlot:i32,
///                   ProducerState:i32, PublishedFrameId:i64)
///     0x80 .. 0x8F: consumer cache line (ConsumerAckGen:i64, ConsumerPinnedSlot:i32, Closed:i32)
///     0x100 .. 0x13F: slot 0 metadata (64-byte cache-line aligned)
///     0x140 .. 0x17F: slot 1 metadata (64-byte cache-line aligned)
///       Slot metadata entry layout (40 bytes used, 64-byte stride):
///         +0x00: State:i32 (0=free, 1=writing, 2=ready)
///         +0x04: ByteLen:i32
///         +0x08: Gen:i64
///         +0x10: FrameId:i64
///         +0x18: BaseFrameId:i64
///         +0x20: Flags:u32
///         +0x24: SlotMagic:u32 ("BDLS" = 0x534C4442u, distinct from payload "DSL1")
///   Data slots (page-aligned, full SlotStride capacity, zero outer slot header):
///     Slot 0: [HeaderBytes .. HeaderBytes + SlotStride - 1] -> byte 0 is "DSL1" byte 0
///     Slot 1: [HeaderBytes + SlotStride .. HeaderBytes + 2*SlotStride - 1] -> byte 0 is "DSL1" byte 0
module SharedDisplayListShm =
    [<Literal>]
    let Magic = 0x314C4442u // "BDL1"
    [<Literal>]
    let Version = 1
    [<Literal>]
    let SlotCount = 2
    [<Literal>]
    let HeaderBytes = 4096
    [<Literal>]
    let DefaultSlotStride = 4 * 1024 * 1024
    [<Literal>]
    let MaxSlotBytes = 64 * 1024 * 1024
    [<Literal>]
    let SlotMagic = 0x534C4442u // "BDLS" (outer slot metadata magic; distinct from payload "DSL1" 0x314C5344u)
    [<Literal>]
    let SlotHeaderBytes = 0 // outer metadata lives in control page at 0x100/0x140; sBase starts directly at "DSL1"

    /// Feature flag for live DisplayList SHM (BROWSER_DL_SHM=1; default off).
    let isDlShmEnabled () : bool =
        Environment.GetEnvironmentVariable("BROWSER_DL_SHM") = "1"

    // Control page offsets
    [<Literal>]
    let private OffMagic = 0x00
    [<Literal>]
    let private OffVersion = 0x04
    [<Literal>]
    let private OffSlotCount = 0x08
    [<Literal>]
    let private OffSlotStride = 0x0C
    [<Literal>]
    let private OffSlot0Offset = 0x10
    [<Literal>]
    let private OffSlot1Offset = 0x14
    [<Literal>]
    let private OffFlags = 0x18
    [<Literal>]
    let private OffPublishedGen = 0x40
    [<Literal>]
    let private OffPublishedSlot = 0x48
    [<Literal>]
    let private OffProducerState = 0x4C
    [<Literal>]
    let private OffPublishedFrameId = 0x50
    [<Literal>]
    let private OffConsumerAckGen = 0x80
    [<Literal>]
    let private OffConsumerPinnedSlot = 0x88
    [<Literal>]
    let private OffClosed = 0x8C

    // Control-page per-slot metadata table (cache-line separated; no overlap with payload "DSL1" header)
    [<Literal>]
    let private SlotMeta0Offset = 0x100
    [<Literal>]
    let private SlotMeta1Offset = 0x140
    [<Literal>]
    let private SlotMetaOffState = 0x00
    [<Literal>]
    let private SlotMetaOffByteLen = 0x04
    [<Literal>]
    let private SlotMetaOffGen = 0x08
    [<Literal>]
    let private SlotMetaOffFrameId = 0x10
    [<Literal>]
    let private SlotMetaOffBaseFrameId = 0x18
    [<Literal>]
    let private SlotMetaOffFlags = 0x20
    [<Literal>]
    let private SlotMetaOffMagic = 0x24

    [<Struct>]
    type SlotRef =
        { SlotIndex: int
          Gen: int64
          FrameId: int64
          BaseFrameId: int64
          Flags: uint32
          DataPtr: nativeint
          ByteLen: int }

    [<Sealed>]
    type Channel private (basePtr: nativeint, slotStride: int, totalBytes: int64, ownedFd: int) =
        let mutable fd = ownedFd
        let mutable disposed = 0
        let mutable nextGen = 0L
        let mutable lastPublishedSlot = 1

        let slotBase (slotIdx: int) : nativeint =
            let off = if slotIdx = 0 then HeaderBytes else HeaderBytes + slotStride
            basePtr + nativeint off

        let slotMeta (slotIdx: int) : nativeint =
            let off = if slotIdx = 0 then SlotMeta0Offset else SlotMeta1Offset
            basePtr + nativeint off

        static member Create(slotStride: int) : Channel option =
            if not (OperatingSystem.IsLinux()) then None
            else
                let stride = if slotStride <= 0 then DefaultSlotStride else min MaxSlotBytes ((slotStride + 4095) &&& ~~~4095)
                if stride <= 0 then None
                else
                    let total = int64 HeaderBytes + int64 SlotCount * int64 stride
                    let mutable mfd = -1
                    let mutable ptr = 0n
                    try
                        mfd <- LinuxIpc.createMemfd "browser-displaylist" total
                        ptr <- LinuxIpc.mmapShared mfd total 0L
                        Marshal.WriteInt32(ptr, OffMagic, int Magic)
                        Marshal.WriteInt32(ptr, OffVersion, Version)
                        Marshal.WriteInt32(ptr, OffSlotCount, SlotCount)
                        Marshal.WriteInt32(ptr, OffSlotStride, stride)
                        Marshal.WriteInt32(ptr, OffSlot0Offset, HeaderBytes)
                        Marshal.WriteInt32(ptr, OffSlot1Offset, HeaderBytes + stride)
                        Marshal.WriteInt32(ptr, OffFlags, if BitConverter.IsLittleEndian then 1 else 0)
                        Marshal.WriteInt64(ptr, OffPublishedGen, 0L)
                        Marshal.WriteInt32(ptr, OffPublishedSlot, -1)
                        Marshal.WriteInt32(ptr, OffProducerState, 0)
                        Marshal.WriteInt64(ptr, OffPublishedFrameId, 0L)
                        Marshal.WriteInt64(ptr, OffConsumerAckGen, 0L)
                        Marshal.WriteInt32(ptr, OffConsumerPinnedSlot, -1)
                        Marshal.WriteInt32(ptr, OffClosed, 0)
                        for metaOff in [| SlotMeta0Offset; SlotMeta1Offset |] do
                            Marshal.WriteInt32(ptr, metaOff + SlotMetaOffState, 0)
                            Marshal.WriteInt32(ptr, metaOff + SlotMetaOffByteLen, 0)
                            Marshal.WriteInt64(ptr, metaOff + SlotMetaOffGen, 0L)
                            Marshal.WriteInt64(ptr, metaOff + SlotMetaOffFrameId, 0L)
                            Marshal.WriteInt64(ptr, metaOff + SlotMetaOffBaseFrameId, 0L)
                            Marshal.WriteInt32(ptr, metaOff + SlotMetaOffFlags, 0)
                            Marshal.WriteInt32(ptr, metaOff + SlotMetaOffMagic, 0)
                        Thread.MemoryBarrier()
                        Some (new Channel(ptr, stride, total, mfd))
                    with _ ->
                        if ptr <> 0n then try LinuxIpc.munmapShared ptr total with _ -> ()
                        if mfd >= 0 then try LinuxIpc.closeFd mfd with _ -> ()
                        None

        static member AttachFd(memfd: int, slotStride: int) : Channel option =
            if memfd < 0 then None
            elif not (OperatingSystem.IsLinux()) then
                try LinuxIpc.closeFd memfd with _ -> ()
                None
            else
                let stride = if slotStride <= 0 then DefaultSlotStride else min MaxSlotBytes ((slotStride + 4095) &&& ~~~4095)
                let total = int64 HeaderBytes + int64 SlotCount * int64 stride
                let mutable ptr = 0n
                try
                    ptr <-
                        try LinuxIpc.mmapShared memfd total 0L
                        finally LinuxIpc.closeFd memfd
                    if uint32 (Marshal.ReadInt32(ptr, OffMagic)) = Magic
                       && Marshal.ReadInt32(ptr, OffVersion) = Version
                       && Marshal.ReadInt32(ptr, OffSlotCount) = SlotCount
                       && Marshal.ReadInt32(ptr, OffSlotStride) = stride then
                        Some (new Channel(ptr, stride, total, -1))
                    else
                        LinuxIpc.munmapShared ptr total
                        None
                with _ ->
                    if ptr <> 0n then try LinuxIpc.munmapShared ptr total with _ -> ()
                    None

        member _.SlotStride = slotStride
        member _.SlotDataCapacity = slotStride

        member _.DupFd() : int =
            let cur = Volatile.Read(&fd)
            if cur >= 0 && Volatile.Read(&disposed) = 0 then
                try LinuxIpc.dupFd cur with _ -> -1
            else -1

        /// Begin writing the next free ping-pong slot; returns (slotIdx, dataPtr, dataCap) or ValueNone if busy/closed.
        /// dataPtr points directly at byte 0 of the slot (where the "DSL1" payload header starts).
        member _.BeginWrite() : struct (int * nativeint * int) voption =
            if Volatile.Read(&disposed) <> 0 || Volatile.Read(&Unsafe.AsRef<int32>((basePtr + nativeint OffClosed).ToPointer())) <> 0 then
                ValueNone
            else
                let s = if lastPublishedSlot = 0 then 1 else 0
                let ackGen = Volatile.Read(&Unsafe.AsRef<int64>((basePtr + nativeint OffConsumerAckGen).ToPointer()))
                let pinned = Volatile.Read(&Unsafe.AsRef<int32>((basePtr + nativeint OffConsumerPinnedSlot).ToPointer()))
                let sMeta = slotMeta s
                let sGen = Volatile.Read(&Unsafe.AsRef<int64>((sMeta + nativeint SlotMetaOffGen).ToPointer()))
                if sGen > ackGen || pinned = s then
                    ValueNone
                else
                    Volatile.Write(&Unsafe.AsRef<int32>((sMeta + nativeint SlotMetaOffState).ToPointer()), 1)
                    Volatile.Write(&Unsafe.AsRef<int32>((basePtr + nativeint OffProducerState).ToPointer()), 1)
                    Thread.MemoryBarrier()
                    ValueSome struct (s, slotBase s, slotStride)

        /// Copy raw payload segments sequentially into a slot obtained from BeginWrite().
        member _.WriteSegments(slotIdx: int, dataPtr: nativeint, segments: ArraySegment<byte>[], totalBytes: int) : unit =
            if Volatile.Read(&disposed) <> 0 then invalidOp "SharedDisplayListShm channel is disposed"
            if slotIdx < 0 || slotIdx >= SlotCount then invalidArg (nameof slotIdx) "Invalid slot index"
            if dataPtr <> slotBase slotIdx then invalidArg (nameof dataPtr) "dataPtr does not match slot base"
            if totalBytes < 0 || totalBytes > slotStride then invalidArg (nameof totalBytes) "Invalid total byte length"
            if isNull segments then nullArg (nameof segments)
            let mutable dst = dataPtr
            let mutable written = 0
            for i = 0 to segments.Length - 1 do
                let seg = segments.[i]
                let count = seg.Count
                if count < 0 then invalidArg (nameof segments) "Negative segment count"
                if count > 0 then
                    if isNull seg.Array || seg.Offset < 0 || seg.Offset > seg.Array.Length - count then
                        invalidArg (nameof segments) "Invalid segment bounds"
                    if count > totalBytes - written then
                        invalidArg (nameof segments) "Segments exceed totalBytes"
                    let srcArr = seg.Array
                    use srcPin = fixed &srcArr.[seg.Offset]
                    Buffer.MemoryCopy(NativePtr.toVoidPtr srcPin, dst.ToPointer(), int64 count, int64 count)
                    dst <- dst + nativeint count
                    written <- written + count
            if written <> totalBytes then
                invalidArg (nameof segments) "Segments total length does not match totalBytes"

        /// Commit a completed slot and publish its generation to the consumer; returns the published generation.
        member _.Commit(slotIdx: int, frameId: int64, baseFrameId: int64, flags: uint32, byteLen: int) : int64 =
            if slotIdx < 0 || slotIdx >= SlotCount then invalidArg (nameof slotIdx) "Invalid slot index"
            if byteLen < 0 || byteLen > slotStride then invalidArg (nameof byteLen) "Invalid slot byte length"
            let gen = nextGen + 1L
            nextGen <- gen
            let sMeta = slotMeta slotIdx
            Marshal.WriteInt32(sMeta, SlotMetaOffMagic, int SlotMagic)
            Marshal.WriteInt32(sMeta, SlotMetaOffByteLen, byteLen)
            Marshal.WriteInt64(sMeta, SlotMetaOffFrameId, frameId)
            Marshal.WriteInt64(sMeta, SlotMetaOffBaseFrameId, baseFrameId)
            Marshal.WriteInt32(sMeta, SlotMetaOffFlags, int flags)
            Thread.MemoryBarrier()
            Volatile.Write(&Unsafe.AsRef<int64>((sMeta + nativeint SlotMetaOffGen).ToPointer()), gen)
            Volatile.Write(&Unsafe.AsRef<int32>((sMeta + nativeint SlotMetaOffState).ToPointer()), 2)
            Thread.MemoryBarrier()
            Volatile.Write(&Unsafe.AsRef<int32>((basePtr + nativeint OffPublishedSlot).ToPointer()), slotIdx)
            Volatile.Write(&Unsafe.AsRef<int64>((basePtr + nativeint OffPublishedFrameId).ToPointer()), frameId)
            Volatile.Write(&Unsafe.AsRef<int32>((basePtr + nativeint OffProducerState).ToPointer()), 0)
            Volatile.Write(&Unsafe.AsRef<int64>((basePtr + nativeint OffPublishedGen).ToPointer()), gen)
            lastPublishedSlot <- slotIdx
            gen

        /// Read a committed slot view if its generation and outer metadata magic match and bounds are valid.
        member _.TryReadSlot(gen: int64, slotIdx: int) : SlotRef voption =
            if Volatile.Read(&disposed) <> 0 || gen <= 0L || slotIdx < 0 || slotIdx >= SlotCount then
                ValueNone
            else
                let sMeta = slotMeta slotIdx
                let sState = Volatile.Read(&Unsafe.AsRef<int32>((sMeta + nativeint SlotMetaOffState).ToPointer()))
                let sGen = Volatile.Read(&Unsafe.AsRef<int64>((sMeta + nativeint SlotMetaOffGen).ToPointer()))
                Thread.MemoryBarrier()
                if sState <> 2 || sGen <> gen then ValueNone
                elif uint32 (Marshal.ReadInt32(sMeta, SlotMetaOffMagic)) <> SlotMagic then ValueNone
                else
                    let byteLen = Marshal.ReadInt32(sMeta, SlotMetaOffByteLen)
                    if byteLen < 0 || byteLen > slotStride then ValueNone
                    else
                        ValueSome {
                            SlotIndex = slotIdx
                            Gen = gen
                            FrameId = Marshal.ReadInt64(sMeta, SlotMetaOffFrameId)
                            BaseFrameId = Marshal.ReadInt64(sMeta, SlotMetaOffBaseFrameId)
                            Flags = uint32 (Marshal.ReadInt32(sMeta, SlotMetaOffFlags))
                            DataPtr = slotBase slotIdx
                            ByteLen = byteLen }

        /// Pin a slot on the consumer side so the producer will not overwrite it until UnpinSlot().
        member _.PinSlot(slotIdx: int) : unit =
            if slotIdx < 0 || slotIdx >= SlotCount then invalidArg (nameof slotIdx) "Invalid slot index"
            if Volatile.Read(&disposed) = 0 then
                Volatile.Write(&Unsafe.AsRef<int32>((basePtr + nativeint OffConsumerPinnedSlot).ToPointer()), slotIdx)
                Thread.MemoryBarrier()

        /// Release the consumer-side slot pin.
        member _.UnpinSlot() : unit =
            if Volatile.Read(&disposed) = 0 then
                Thread.MemoryBarrier()
                Volatile.Write(&Unsafe.AsRef<int32>((basePtr + nativeint OffConsumerPinnedSlot).ToPointer()), -1)

        member _.AckGen(gen: int64) : unit =
            if Volatile.Read(&disposed) = 0 then
                Thread.MemoryBarrier()
                Volatile.Write(&Unsafe.AsRef<int64>((basePtr + nativeint OffConsumerAckGen).ToPointer()), gen)

        interface IDisposable with
            member _.Dispose() =
                if Interlocked.Exchange(&disposed, 1) = 0 then
                    Volatile.Write(&Unsafe.AsRef<int32>((basePtr + nativeint OffClosed).ToPointer()), 1)
                    Thread.MemoryBarrier()
                    try LinuxIpc.munmapShared basePtr totalBytes with _ -> ()
                    let cur = Interlocked.Exchange(&fd, -1)
                    if cur >= 0 then try LinuxIpc.closeFd cur with _ -> ()

[<Literal>]
let MaxPayloadBytes = 128 * 1024 * 1024

[<Literal>]
let internal HeaderBytes = 40

[<Literal>]
let private Magic = 0x314D5642u

[<Literal>]
let private KindHasFdsFlag = 0x40000000

[<Literal>]
let MaxTransportFds = 252

type MessageKind =
    | Request = 1
    | Response = 2
    | Failure = 3
    | NativeRequest = 4
    | NativeResponse = 5
    | RingInit = 6

type Message =
    { Kind: MessageKind
      RequestId: int64
      Payload: byte[] }

let private validKind (kind: int) = kind >= 1 && kind <= 6

let private encodeHeaderFields (session: Guid) (kind: MessageKind) (requestId: int64) (payloadLength: int) (hasFds: bool) (header: byte[]) =
    Rbt.Stdlib.BitConverter.WriteUInt32LittleEndian(header, 0, Magic)
    Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(header, 4, 1)
    if not (session.TryWriteBytes(header.AsSpan(8, 16))) then
        invalidOp "Could not encode transport session"
    let kindField = int kind ||| (if hasFds then KindHasFdsFlag else 0)
    Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(header, 24, kindField)
    Rbt.Stdlib.BitConverter.WriteInt64LittleEndian(header, 28, requestId)
    Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(header, 36, payloadLength)

let private encodeHeader (session: Guid) (message: Message) (hasFds: bool) (header: byte[]) =
    encodeHeaderFields session message.Kind message.RequestId message.Payload.Length hasFds header

let private decodeHeader (session: Guid) (header: byte[]) =
    let magic = Rbt.Stdlib.BitConverter.ReadUInt32LittleEndian(header, 0)
    let version = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(header, 4)
    let receivedSession = Guid(ReadOnlySpan<byte>(header, 8, 16))
    let rawKind = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(header, 24)
    let hasFds = (rawKind &&& KindHasFdsFlag) <> 0
    let kind = rawKind &&& ~~~KindHasFdsFlag
    let requestId = Rbt.Stdlib.BitConverter.ReadInt64LittleEndian(header, 28)
    let length = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(header, 36)
    if magic <> Magic || version <> 1 || receivedSession <> session ||
       not (validKind kind) || requestId <= 0L || length < 0 || length > MaxPayloadBytes then
        raise (InvalidDataException("Invalid transport header"))
    enum<MessageKind> kind, requestId, length, hasFds

/// A framed duplex stream. Reads and writes are synchronous: each side reads on a thread of its
/// own, and a message is one write (header and payload together), so the reader wakes once per
/// message and no completion goes through the socket engine and a pool thread. Receive has
/// exactly one consumer; sends are serialized. Disposing the connection owns and closes the
/// underlying stream, which also ends a blocked Receive or Send.
type Connection private (streamOpt: Stream option, rawFd: int, session: Guid) =
    let sendGate = obj()
    let mutable isClosed = 0
    let mutable receiving = 0
    let fdForAncillary =
        if rawFd >= 0 then rawFd
        else
            match streamOpt with
            | Some (:? NetworkStream as ns) -> int ns.Socket.Handle
            | _ -> -1

    let close () =
        if Interlocked.Exchange(&isClosed, 1) = 0 then
            if rawFd >= 0 then
                LinuxIpc.shutdownFd rawFd
                LinuxIpc.closeFd rawFd
            else
                match streamOpt with
                | Some s -> s.Dispose()
                | None -> ()

    let ensureOpen () =
        if Volatile.Read(&isClosed) <> 0 then
            raise (ObjectDisposedException("Connection"))

    let readExact (buffer: byte[]) (offset0: int) (count0: int) (allowCleanEof: bool) =
        let mutable offset = offset0
        let targetEnd = offset0 + count0
        let mutable eof = false
        while offset < targetEnd && not eof do
            let count =
                if rawFd >= 0 then
                    LinuxIpc.unixRecv rawFd (buffer.AsSpan(offset, targetEnd - offset))
                else
                    streamOpt.Value.Read(buffer, offset, targetEnd - offset)
            if count = 0 then
                if offset = offset0 && allowCleanEof then
                    eof <- true
                else
                    raise (InvalidDataException("Unexpected EOF in transport frame"))
            else
                offset <- offset + count
        not eof

    let validateMessage (message: Message) =
        if isNull message.Payload then nullArg "message.Payload"
        if not (validKind (int message.Kind)) then invalidArg "message" "Unknown message kind"
        if message.RequestId <= 0L then invalidArg "message" "Request ID must be positive"
        if message.Payload.Length > MaxPayloadBytes then invalidArg "message" "Payload exceeds transport limit"

    let sendFrameWithOptionalFds (message: Message) (fds: int[] option) =
        validateMessage message
        let hasFds =
            match fds with
            | Some arr when arr.Length > 0 ->
                if not (OperatingSystem.IsLinux()) then raise (NotSupportedException("FD passing is only supported on Linux"))
                if arr.Length > MaxTransportFds then invalidArg "fds" "Too many file descriptors"
                if fdForAncillary < 0 then invalidOp "FD passing requires an AF_UNIX socket connection"
                true
            | _ -> false
        ensureOpen ()
        let frame = Array.zeroCreate<byte> (HeaderBytes + message.Payload.Length)
        encodeHeader session message hasFds frame
        Buffer.BlockCopy(message.Payload, 0, frame, HeaderBytes, message.Payload.Length)
        lock sendGate (fun () ->
            ensureOpen ()
            try
                if rawFd >= 0 then
                    LinuxIpc.unixSendAll rawFd (ReadOnlySpan<byte>(frame))
                else
                    streamOpt.Value.Write(frame, 0, frame.Length)
                if hasFds then
                    let countBuf = Array.zeroCreate<byte> 4
                    let arr = fds.Value
                    Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(countBuf, 0, arr.Length)
                    let sent = LinuxIpc.sendMsgWithFds fdForAncillary (ReadOnlySpan<byte>(countBuf)) (ReadOnlySpan<int>(arr))
                    if sent <= 0 then
                        raise (IOException("Failed to send transport file descriptors"))
                    if sent < 4 then
                        if rawFd >= 0 then
                            LinuxIpc.unixSendAll rawFd (ReadOnlySpan<byte>(countBuf, sent, 4 - sent))
                        else
                            streamOpt.Value.Write(countBuf, sent, 4 - sent)
            with ex ->
                close ()
                raise ex)

    let recvFds (fd: int) : int[] =
        let countBuf = Array.zeroCreate<byte> 4
        let fdsOut = Array.zeroCreate<int> MaxTransportFds
        let struct (bytesRead, fdsRead) = LinuxIpc.recvMsgWithFds fd (countBuf.AsSpan()) (fdsOut.AsSpan())
        try
            if bytesRead <= 0 then
                raise (InvalidDataException("Unexpected EOF receiving transport file descriptors"))
            if bytesRead < 4 then
                readExact countBuf bytesRead (4 - bytesRead) false |> ignore
            let fdCount = Rbt.Stdlib.BitConverter.ReadInt32LittleEndian(countBuf, 0)
            if fdCount <= 0 || fdCount <> fdsRead then
                raise (InvalidDataException("Mismatched transport file descriptor count"))
            fdsOut.[0 .. fdsRead - 1]
        with _ ->
            for i = 0 to fdsRead - 1 do
                LinuxIpc.closeFd fdsOut.[i]
            reraise()

    new(stream: Stream, session: Guid) =
        if isNull stream then nullArg "stream"
        new Connection(Some stream, -1, session)

    new(fd: int, session: Guid) =
        if fd < 0 then invalidArg (nameof fd) "Socket fd must be non-negative"
        new Connection(None, fd, session)

    new(socket: Socket, session: Guid) =
        if isNull socket then nullArg "socket"
        new Connection(new NetworkStream(socket, true), session)

    member _.Send(message: Message) =
        sendFrameWithOptionalFds message None

    member _.SendWithFds(message: Message, fds: int[]) =
        if isNull fds || fds.Length = 0 then
            sendFrameWithOptionalFds message None
        else
            sendFrameWithOptionalFds message (Some fds)

    /// Send a frame whose first HeaderBytes (40) bytes are reserved for the transport header.
    /// Stamps the header in place and writes frame.[0 .. totalLength - 1] with zero copy.
    member _.SendPreframed(kind: MessageKind, requestId: int64, frame: byte[], totalLength: int) =
        if isNull frame then nullArg "frame"
        if not (validKind (int kind)) then invalidArg "kind" "Unknown message kind"
        if requestId <= 0L then invalidArg "requestId" "Request ID must be positive"
        if totalLength < HeaderBytes || totalLength > frame.Length then invalidArg "totalLength" "Invalid preframed length"
        let payloadLength = totalLength - HeaderBytes
        if payloadLength > MaxPayloadBytes then invalidArg "totalLength" "Payload exceeds transport limit"
        ensureOpen ()
        encodeHeaderFields session kind requestId payloadLength false frame
        lock sendGate (fun () ->
            ensureOpen ()
            try
                if rawFd >= 0 then
                    LinuxIpc.unixSendAll rawFd (ReadOnlySpan<byte>(frame, 0, totalLength))
                else
                    streamOpt.Value.Write(frame, 0, totalLength)
            with ex ->
                close ()
                raise ex)

    /// Send, as a task (completed when the message has been written).
    member this.SendAsync(message: Message, cancellationToken: CancellationToken) : Task =
        try
            cancellationToken.ThrowIfCancellationRequested()
            this.Send message
            Task.CompletedTask
        with ex -> Task.FromException ex

    /// The next message and any attached file descriptors, or None at a clean end of stream. Blocks.
    member _.ReceiveWithFds() : (Message * int[]) option =
        ensureOpen ()
        if Interlocked.CompareExchange(&receiving, 1, 0) <> 0 then
            invalidOp "Concurrent transport receives are not allowed"
        let mutable receivedFds : int[] = [||]
        try
            try
                let header = Array.zeroCreate<byte> HeaderBytes
                if not (readExact header 0 header.Length true) then
                    close ()
                    None
                else
                    let kind, requestId, length, hasFds = decodeHeader session header
                    let payload = Array.zeroCreate<byte> length
                    if length <> 0 then readExact payload 0 length false |> ignore
                    if hasFds then
                        if fdForAncillary >= 0 && OperatingSystem.IsLinux() then
                            receivedFds <- recvFds fdForAncillary
                        else
                            raise (InvalidDataException("Received FD frame on non-socket transport"))
                    let fds = receivedFds
                    receivedFds <- [||]
                    Some ({ Kind = kind; RequestId = requestId; Payload = payload }, fds)
            with ex ->
                for fd in receivedFds do
                    LinuxIpc.closeFd fd
                close ()
                raise ex
        finally
            Volatile.Write(&receiving, 0)

    /// The next message, or None at a clean end of stream. Blocks.
    member this.Receive() : Message option =
        match this.ReceiveWithFds() with
        | None -> None
        | Some (msg, fds) ->
            for fd in fds do
                LinuxIpc.closeFd fd
            Some msg

    interface IDisposable with
        member _.Dispose() = close ()

[<Sealed>]
type TransportServer internal (endpoint: string, acceptConn: Guid -> Connection, cleanup: unit -> unit) =
    let mutable disposed = 0
    member _.Endpoint = endpoint
    member _.AcceptConnection(session: Guid) = acceptConn session
    member _.Dispose() =
        if Interlocked.Exchange(&disposed, 1) = 0 then
            cleanup ()
    interface IDisposable with
        member this.Dispose() = this.Dispose()

[<MethodImpl(MethodImplOptions.NoInlining)>]
let private createPipeServer (id: string) : TransportServer =
    let pipeName = "browser-engine-" + id
    let pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly)
    let cleanup () =
        try pipe.Dispose() with _ -> ()
    let acceptConn (session: Guid) =
        pipe.WaitForConnection()
        new Connection(pipe, session)
    new TransportServer(pipeName, acceptConn, cleanup)

[<MethodImpl(MethodImplOptions.NoInlining)>]
let private connectPipeClient (endpoint: string) (session: Guid) (timeoutMs: int) : Connection =
    let pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.CurrentUserOnly)
    try
        pipe.Connect(timeoutMs)
        new Connection(pipe, session)
    with _ ->
        pipe.Dispose()
        reraise()

/// Create a per-launch transport server: raw AF_UNIX socket (0o600, unlinked after accept) on Linux,
/// NamedPipeServerStream fallback on non-Linux.
let createServer () : TransportServer =
    let id = Guid.NewGuid().ToString("N")
    if OperatingSystem.IsLinux() then
        let sockPath = sprintf "/tmp/browser-engine-%s.sock" id
        let listenFd = LinuxIpc.unixListen sockPath 1
        let mutable cleaned = 0
        let cleanup () =
            if Interlocked.Exchange(&cleaned, 1) = 0 then
                LinuxIpc.closeFd listenFd
                LinuxIpc.unlinkPath sockPath
        let acceptConn (session: Guid) =
            let clientFd = LinuxIpc.unixAccept listenFd
            cleanup ()
            new Connection(clientFd, session)
        new TransportServer(sockPath, acceptConn, cleanup)
    else
        createPipeServer id

/// Connect a child worker client to the parent's transport server endpoint.
let connectClient (endpoint: string) (session: Guid) (timeoutMs: int) : Connection =
    if OperatingSystem.IsLinux() then
        let clientFd = LinuxIpc.unixConnect endpoint
        new Connection(clientFd, session)
    else
        connectPipeClient endpoint session timeoutMs

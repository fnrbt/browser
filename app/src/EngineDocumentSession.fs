#nowarn "9"
module App.EngineDocumentSession

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
module P = App.EngineDocumentProtocol
module W = Browser.VmWire

/// Split one completed call into transport, worker and parent buckets (App.EngineAttribution).
/// The parts sum to the call's span from send start to decoded result.
let private attribute (call: App.EngineProcessSupervisor.CallTiming) (timing: P.Timing) decoded finished =
    let acc = App.EngineAttribution.parent
    if timing.Started <> 0L then
        acc.Interval("transport.request", call.SendStart, timing.Received, int64 (call.RequestBytes + 40))
        acc.Interval("transport.worker-handoff", timing.Received, timing.Started)
        for b in timing.Buckets do acc.Add(b.Name, b.Ms, b.Count, b.Bytes)
        acc.Interval("transport.response", timing.Encoded, call.Received, int64 (call.ResponseBytes + 40))
    else
        acc.Interval("transport.unsplit-call", call.SendStart, call.Received)
    acc.Interval("transport.parent-wakeup", call.Received, call.Resumed)
    acc.Interval("parent.decode-snapshot", call.Resumed, decoded)
    acc.Interval("parent.decode-result", decoded, finished)

type Session private (worker: App.EngineProcessSupervisor.Worker, broker: App.EngineNativeBroker.Session, available: Event<unit>, initialUrl: string) =
    let gate = obj()
    let commands = Queue<App.BrowserDomBridge.VmWindowCommand>()
    let console = Queue<string>()
    let network = Queue<App.BrowserDomBridge.NetworkRecord>()
    let pendingConsole = Queue<string>()
    let pendingNetwork = Queue<App.BrowserDomBridge.NetworkRecord>()
    let mutable currentUrl = initialUrl
    let mutable refresh: (float * string) option = None
    let mutable wake = -1
    let mutable finiteAnimRemainingMs = 0
    let mutable pending = false
    let mutable stats: P.Stats = { ManagedAllocatedBytes = 0L; MinorCollections = 0L; FullCollections = 0L }
    let mutable closed = 0
    let mutable released = 0
    let mutable busy = 0
    let mutable lastTiming = P.noTiming
    let mutable lastOps : Browser.DrawOp.DrawOp list = []
    let mutable dlScratch : byte[] = [||]
    let materializeOps = Environment.GetEnvironmentVariable "BROWSER_DL_SHM_MATERIALIZE_OPS" = "1"
    let decodeCmdBufToFrame (scrollX: float) (scrollY: float) (bytes: byte[]) (offset: int) (length: int) : App.EngineVm.Frame =
        match App.EngineVm.decodeCmdBufFrameSlice scrollX scrollY bytes offset length with
        | Error why -> invalidOp (sprintf "Invalid DSL1 frame: %s" why)
        | Ok meta ->
            let ops =
                if materializeOps then
                    if meta.OpsUnchanged then lastOps
                    else W.decodeDrawOpsFromCmdBuf meta.CmdBuf broker.ResolveImage
                else []
            { Ops = ops
              CmdBuf = Some meta.CmdBuf
              CmdBufOpCount = meta.CmdBuf.RootOpCount
              OpsUnchanged = meta.OpsUnchanged
              ScrollX = meta.ScrollX
              ScrollY = meta.ScrollY
              ContentWidth = meta.ContentWidth
              ContentHeight = meta.ContentHeight
              Title = meta.Title
              Background = meta.Background
              ScrollbarWidth = meta.ScrollbarWidth
              ScrollbarColor = meta.ScrollbarColor
              Ready = meta.Ready
              FiniteAnimationRemainingMs = meta.FiniteAnimationRemainingMs }
    let decodeShmDescriptor (scrollX: float) (scrollY: float) (arr: byte[]) (off: int) (len: int) : App.EngineVm.Frame =
        if len <> 21 then invalidOp (sprintf "Invalid DSL1 SHM descriptor length %d" len)
        let slotIdx = Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(arr.AsSpan(off + 1, 4))
        let gen = Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(arr.AsSpan(off + 5, 8))
        let byteLen = Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(arr.AsSpan(off + 13, 4))
        let _flags = Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(arr.AsSpan(off + 17, 4))
        let ch =
            match broker.SharedDisplayList with
            | Some c -> c
            | None -> invalidOp "Received DSL1 SHM descriptor without an attached SharedDisplayList channel"
        ch.PinSlot(slotIdx)
        let copiedLen =
            try
                match ch.TryReadSlot(gen, slotIdx) with
                | ValueNone -> invalidOp (sprintf "DSL1 SHM slot %d gen %d unavailable" slotIdx gen)
                | ValueSome slot ->
                    if slot.ByteLen <> byteLen then
                        invalidOp (sprintf "DSL1 SHM slot byteLen mismatch: header=%d desc=%d" slot.ByteLen byteLen)
                    if byteLen > dlScratch.Length then
                        let nextCap = max byteLen (if dlScratch.Length = 0 then 65536 else dlScratch.Length * 2)
                        dlScratch <- GC.AllocateUninitializedArray<byte>(nextCap)
                    if byteLen > 0 then
                        ReadOnlySpan<byte>(slot.DataPtr.ToPointer(), byteLen).CopyTo(dlScratch.AsSpan(0, byteLen))
                    byteLen
            finally
                ch.UnpinSlot()
                ch.AckGen(gen)
        decodeCmdBufToFrame scrollX scrollY dlScratch 0 copiedLen
    let decodeFrameOrCmdBuf (scrollX: float) (scrollY: float) (arr: byte[]) (off: int) (len: int) : App.EngineVm.Frame =
        if len <= 0 then invalidOp "Empty frame response"
        let tag = arr.[off]
        if tag = 0x44uy then
            decodeShmDescriptor scrollX scrollY arr off len
        elif tag = 0x45uy then
            decodeCmdBufToFrame scrollX scrollY arr (off + 1) (len - 1)
        else
            App.EngineVm.decodeFrameSliceWithCache scrollX scrollY lastOps arr off len broker.ResolveImage
    let release () =
        lastOps <- []
        Interlocked.Exchange(&closed, 1) |> ignore
        if Interlocked.Exchange(&released, 1) = 0 then
            (worker :> IDisposable).Dispose()
            (broker :> IDisposable).Dispose()
    let appendBounded (queue: Queue<'T>) (values: 'T list) =
        for value in values do
            queue.Enqueue value
            if queue.Count > 128 then queue.Dequeue() |> ignore
    let pageConsoleTrace = Environment.GetEnvironmentVariable "BROWSER_PAGE_CONSOLE" = "1"
    let appendDiagnostics (snapshot: P.SnapshotSlice) =
        let lines = App.EngineVm.presentConsoleLines pageConsoleTrace snapshot.Console
        appendBounded console lines
        appendBounded network snapshot.Network
        appendBounded pendingConsole lines
        appendBounded pendingNetwork snapshot.Network
    let apply allowClosing (bytes: byte[]) : ArraySegment<byte> =
        let snapshot = P.decode bytes P.readSnapshotSlice
        lastTiming <- snapshot.Timing
        lock gate (fun () ->
            if Volatile.Read(&released) <> 0 || (not allowClosing && Volatile.Read(&closed) <> 0) then
                raise (ObjectDisposedException("EngineDocumentSession"))
            if commands.Count + snapshot.Commands.Length > 4096 then invalidOp "Window command queue limit exceeded"
            for command in snapshot.Commands do commands.Enqueue command
            refresh <- snapshot.Refresh
            wake <- snapshot.NextWakeDelayMs
            pending <- snapshot.HasPendingWork
            stats <- snapshot.Stats
            appendDiagnostics snapshot)
        snapshot.Result
    let call payload decode = task {
        if Volatile.Read(&closed) <> 0 then raise (ObjectDisposedException("EngineDocumentSession"))
        if Interlocked.CompareExchange(&busy, 1, 0) <> 0 then invalidOp "Concurrent document calls are not allowed"
        try
            try
                let! bytes = worker.CallAsync(payload, CancellationToken.None)
                let call = worker.LastCall
                let snapshot = apply false bytes
                let decoded = App.EngineAttribution.now ()
                let value = decode snapshot
                let finished = App.EngineAttribution.now ()
                attribute call lastTiming decoded finished
                return value
            with ex ->
                release ()
                return raise ex
        finally
            Volatile.Write(&busy, 0)
    }
    let unitResult (bytes: ArraySegment<byte>) =
        if bytes.Count <> 0 then invalidOp "Unexpected document operation result"
    do
        worker.Completion.ContinueWith(Action<Task<Result<unit,string>>>(fun _ ->
            if Volatile.Read(&closed) = 0 then release ()), TaskScheduler.Default) |> ignore

    member _.FrameAsync(width: float, height: float, scale: float, scrollX: float, scrollY: float) : Task<App.EngineVm.Frame> = task {
        let request = P.encode (fun w ->
            w.Byte 2
            for value in [ width; height; scale; scrollX; scrollY ] do W.writeFloat w value)
        return! call request (fun result ->
            let frame = decodeFrameOrCmdBuf scrollX scrollY result.Array result.Offset result.Count
            lastOps <- frame.Ops
            lock gate (fun () -> finiteAnimRemainingMs <- frame.FiniteAnimationRemainingMs)
            frame)
    }
    member _.InputAsync(input: W.InputEvent) : Task<W.InputResult> = task {
        return! call (P.encode (fun w -> w.Byte 4; W.writeInputEvent w input)) (fun result -> P.decodeSlice result.Array result.Offset result.Count W.readInputResult)
    }
    /// An input and, when it changed layout or paint, the frame at this view, in one call.
    member _.InputFrameAsync(input: W.InputEvent, width: float, height: float, scale: float,
                             scrollX: float, scrollY: float) : Task<W.InputResult * App.EngineVm.Frame option> = task {
        let request = P.encode (fun w ->
            w.Byte 10
            W.writeInputEvent w input
            for value in [ width; height; scale; scrollX; scrollY ] do W.writeFloat w value)
        return! call request (fun result ->
            let response, frameSeg =
                P.decodeSlice result.Array result.Offset result.Count (fun r ->
                    let response = W.readInputResult r
                    let frame = if W.readBool r then Some (P.readByteSlice r) else None
                    response, frame)
            response,
            frameSeg |> Option.map (fun seg ->
                let decoded = decodeFrameOrCmdBuf scrollX scrollY seg.Array seg.Offset seg.Count
                lastOps <- decoded.Ops
                lock gate (fun () -> finiteAnimRemainingMs <- decoded.FiniteAnimationRemainingMs)
                decoded))
    }
    /// A turn and the frame at this view after it, in one call.
    member _.PumpFrameAsync(width: float, height: float, scale: float, scrollX: float, scrollY: float) : Task<App.EngineVm.Frame> = task {
        let request = P.encode (fun w ->
            w.Byte 11
            for value in [ width; height; scale; scrollX; scrollY ] do W.writeFloat w value)
        return! call request (fun result ->
            let frame = decodeFrameOrCmdBuf scrollX scrollY result.Array result.Offset result.Count
            lastOps <- frame.Ops
            lock gate (fun () -> finiteAnimRemainingMs <- frame.FiniteAnimationRemainingMs)
            frame)
    }
    member _.PumpAsync() : Task = (task {
        do! call [| 5uy |] unitResult
    } :> Task)
    member _.PumpBurstAsync(maxTurns: int, maxMs: int) : Task = (task {
        let request = P.encode (fun w -> w.Byte 13; W.writeInt w maxTurns; W.writeInt w maxMs)
        do! call request unitResult
    } :> Task)
    member _.NavigateJavascriptAsync(scriptUrl: string) : Task = (task {
        do! call (P.encode (fun w -> w.Byte 6; W.writeString w scriptUrl)) unitResult
    } :> Task)
    /// The string completion value of `source` run in the page ("" when it is no string).
    member _.EvaluateStringAsync(source: string) : Task<string> = task {
        return! call (P.encode (fun w -> w.Byte 12; W.writeString w source)) (fun result -> P.decodeSlice result.Array result.Offset result.Count W.readString)
    }
    member _.AdvanceClockAsync(timeMs: int64) : Task = (task {
        do! call (P.encode (fun w -> w.Byte 7; P.writeInt64 w timeMs)) unitResult
    } :> Task)
    member _.RefreshDiagnosticsAsync() : Task = (task {
        do! call [| 8uy |] unitResult
    } :> Task)
    member _.RuntimeDiagnosticsAsync() : Task<string list> = task {
        return! call [| 9uy |] (fun result -> P.decodeSlice result.Array result.Offset result.Count P.readStrings)
    }
    member _.CurrentUrl = lock gate (fun () -> currentUrl)
    /// Warm same-origin document reset over the existing worker process (OpReset = 15uy).
    member _.ResetAsync(url: string, html: string, width: float, height: float, scale: float,
                        ?inputs: App.EngineVmInputs.ReplayInputs, ?navigationType: int) : Task = (task {
        if Volatile.Read(&closed) <> 0 then raise (ObjectDisposedException("EngineDocumentSession"))
        if Interlocked.CompareExchange(&busy, 1, 0) <> 0 then invalidOp "Concurrent document calls are not allowed"
        try
            try
                let navType = defaultArg navigationType 0
                broker.SetDocumentUrl url
                let request = P.encode (fun w ->
                    w.Byte (int P.OpReset)
                    W.writeString w url
                    W.writeString w html
                    W.writeFloat w width
                    W.writeFloat w height
                    W.writeFloat w scale
                    w.Byte navType
                    match inputs with
                    | None -> W.writeBool w false
                    | Some clock -> W.writeBool w true; P.writeInt64 w clock.NowMs)
                let! response = worker.CallAsync(request, CancellationToken.None)
                let callTiming = worker.LastCall
                let snapshot = P.decode response P.readSnapshotSlice
                let decoded = App.EngineAttribution.now ()
                lastTiming <- snapshot.Timing
                lock gate (fun () ->
                    if Volatile.Read(&released) <> 0 || Volatile.Read(&closed) <> 0 then
                        raise (ObjectDisposedException("EngineDocumentSession"))
                    lastOps <- []
                    currentUrl <- url
                    commands.Clear()
                    console.Clear()
                    network.Clear()
                    pendingConsole.Clear()
                    pendingNetwork.Clear()
                    finiteAnimRemainingMs <- 0
                    if snapshot.Commands.Length > 4096 then invalidOp "Window command queue limit exceeded"
                    for command in snapshot.Commands do commands.Enqueue command
                    refresh <- snapshot.Refresh
                    wake <- snapshot.NextWakeDelayMs
                    pending <- snapshot.HasPendingWork
                    stats <- snapshot.Stats
                    appendDiagnostics snapshot)
                if snapshot.Result.Count <> 0 then invalidOp "Unexpected document reset result"
                let finished = App.EngineAttribution.now ()
                attribute callTiming lastTiming decoded finished
            with ex ->
                release ()
                return raise ex
        finally
            Volatile.Write(&busy, 0)
    } :> Task)
    member _.TakeWindowCommands() = lock gate (fun () ->
        let result = commands |> Seq.toList
        commands.Clear()
        result)
    member _.Refresh = lock gate (fun () -> refresh)
    member _.NextWakeDelayMs = lock gate (fun () -> wake)
    member _.FiniteAnimationRemainingMs = lock gate (fun () -> finiteAnimRemainingMs)
    member _.HasPendingWork = lock gate (fun () -> pending) || broker.HasPendingWork
    member _.HasVideoFrame = broker.HasVideoFrame
    member _.ResolveImage(handle: int) : obj = broker.ResolveImage(handle)
    member _.Stats = lock gate (fun () -> stats)
    member _.ConsoleDiagnostics = lock gate (fun () -> console |> Seq.toList)
    member _.NetworkDiagnostics = lock gate (fun () -> network |> Seq.toList)
    member _.TakeDiagnostics() = lock gate (fun () ->
        let lines = pendingConsole |> Seq.toList
        let entries = pendingNetwork |> Seq.toList
        pendingConsole.Clear()
        pendingNetwork.Clear()
        lines, entries)
    member _.Diagnostics = worker.Diagnostics
    member _.WorkAvailable = available.Publish
    member _.Completion = worker.Completion
    member _.ProcessId = worker.ProcessId
    member _.CloseAsync() : Task = (task {
        if Interlocked.CompareExchange(&closed, 1, 0) = 0 then
            try
                let! response = worker.CloseAsync([| 3uy |], TimeSpan.FromSeconds(2.0))
                match response with
                | Some bytes when Volatile.Read(&released) = 0 -> unitResult (apply true bytes)
                | _ -> ()
            finally release ()
    } :> Task)
    interface IDisposable with member _.Dispose() = release ()

    /// Standalone documents have a fresh browsing context.
    static member StartAsync(url: string, html: string, width: float, height: float, scale: float,
                             ?inputs: App.EngineVmInputs.ReplayInputs, ?longWasmTest: bool,
                             ?coldWasm: (string * string), ?navigationType: int) : Task<Session> =
        Session.StartInTabAsync(None, url, html, width, height, scale, ?inputs = inputs,
                                ?longWasmTest = longWasmTest, ?coldWasm = coldWasm, ?navigationType = navigationType)

    /// Returns true when `s` contains an unpaired UTF-16 surrogate code unit.
    /// When false, UTF-8 round-trips `s` bit-identically.
    static member private HasLoneSurrogate (s: string) : bool =
        if String.IsNullOrEmpty s then false
        else
            let mutable i = 0
            let len = s.Length
            let mutable bad = false
            while not bad && i < len do
                let u = int s.[i]
                if u >= 0xD800 && u <= 0xDFFF then
                    if u <= 0xDBFF && i + 1 < len then
                        let low = int s.[i + 1]
                        if low >= 0xDC00 && low <= 0xDFFF then i <- i + 2
                        else bad <- true
                    else bad <- true
                else i <- i + 1
            bad

    static member private EncodeOpenEncoded
        (url: string) (html: string) (width: float) (height: float) (scale: float)
        (navigationType: int) (clockMs: int64 option) (longWasmTest: bool) (coldWasm: (string * string) option) : byte[] =
        let urlBytes = url.Length * 2
        let htmlIsUtf8 = not (Session.HasLoneSurrogate html)
        let htmlEnc = if htmlIsUtf8 then 1uy else 0uy
        let htmlByteLen =
            if htmlIsUtf8 then Text.Encoding.UTF8.GetByteCount(html)
            else html.Length * 2
        let coldExtra =
            if not longWasmTest then 0
            else
                match coldWasm with
                | None -> 1
                | Some (p, d) -> 1 + 4 + p.Length * 2 + 4 + d.Length * 2
        let total =
            1 + 4 + urlBytes + 1 + 4 + htmlByteLen + 24 + 1
            + (if clockMs.IsSome then 9 else 1) + 1 + coldExtra
        if total > App.EngineProcessTransport.MaxPayloadBytes then
            invalidOp "Wire payload exceeds limit"
        let buf = GC.AllocateUninitializedArray<byte>(total)
        let span = buf.AsSpan()
        let mutable pos = 0
        span.[pos] <- P.OpOpenEncoded; pos <- pos + 1
        let writeUtf16 (s: string) =
            let sp = buf.AsSpan()
            Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(sp.Slice(pos, 4), s.Length)
            pos <- pos + 4
            let n = s.Length * 2
            if n > 0 then
                Runtime.InteropServices.MemoryMarshal.AsBytes(s.AsSpan()).CopyTo(sp.Slice(pos, n))
                pos <- pos + n
        writeUtf16 url
        buf.[pos] <- htmlEnc; pos <- pos + 1
        Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(pos, 4), htmlByteLen)
        pos <- pos + 4
        if htmlByteLen > 0 then
            if htmlIsUtf8 then
                let written = Text.Encoding.UTF8.GetBytes(html.AsSpan(), buf.AsSpan(pos, htmlByteLen))
                if written <> htmlByteLen then invalidOp "UTF-8 encode length mismatch"
            else
                Runtime.InteropServices.MemoryMarshal.AsBytes(html.AsSpan()).CopyTo(buf.AsSpan(pos, htmlByteLen))
            pos <- pos + htmlByteLen
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(pos, 8), width); pos <- pos + 8
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(pos, 8), height); pos <- pos + 8
        Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(pos, 8), scale); pos <- pos + 8
        buf.[pos] <- byte navigationType; pos <- pos + 1
        match clockMs with
        | None -> buf.[pos] <- 0uy; pos <- pos + 1
        | Some ms ->
            buf.[pos] <- 1uy; pos <- pos + 1
            Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(pos, 8), ms); pos <- pos + 8
        buf.[pos] <- (if longWasmTest then 1uy else 0uy); pos <- pos + 1
        if longWasmTest then
            match coldWasm with
            | None -> buf.[pos] <- 0uy; pos <- pos + 1
            | Some (p, d) ->
                buf.[pos] <- 1uy; pos <- pos + 1
                writeUtf16 p
                writeUtf16 d
        buf

    static member StartInTabAsync(sessionStorage: App.IndexedDbHost.SessionStorage option,
                                  url: string, html: string, width: float, height: float, scale: float,
                                  ?inputs: App.EngineVmInputs.ReplayInputs, ?longWasmTest: bool,
                                  ?coldWasm: (string * string), ?navigationType: int) : Task<Session> = task {
        let longWasmTest = defaultArg longWasmTest false
        if coldWasm.IsSome && not longWasmTest then invalidOp "Cold Wasm requires a supervised document"
        let available = Event<unit>()
        let broker = new App.EngineNativeBroker.Session(inputs, onReady = (fun () -> available.Trigger()),
                                                       documentUrl = url, ?sessionStorage = sessionStorage)
        let mutable brokerOwned = true
        try
            let spawn = App.EngineAttribution.now ()
            let handler = fun payload token -> broker.HandleAsync(payload, token)
            let cold () = App.EngineProcessSupervisor.Worker.StartAsync(handler, TimeSpan.FromSeconds(30.0), TimeSpan.FromSeconds(30.0))
            // A spare worker started ahead of this navigation, if there is one and it came up.
            let! spare = task {
                match App.EngineProcessSupervisor.Spare.take () with
                | None -> return None
                | Some spare ->
                    try
                        let! worker = spare.Started
                        if worker.Completion.IsCompleted then
                            (worker :> IDisposable).Dispose()
                            return None
                        else
                            spare.Forward.Attach handler
                            return Some worker
                    with _ -> return None
            }
            let! worker = task {
                match spare with
                | Some worker -> return worker
                | None -> return! cold ()
            }
            broker.AttachSharedCanvas(worker.SharedCanvas)
            App.EngineAttribution.parent.Interval(
                (if spare.IsSome then "parent.worker-start-spare" else "parent.worker-start"), spawn, App.EngineAttribution.now ())
            let session = new Session(worker, broker, available, url)
            brokerOwned <- false
            try
                let navType = defaultArg navigationType 0
                let request =
                    if BitConverter.IsLittleEndian then
                        let clockMs = inputs |> Option.map (fun c -> c.NowMs)
                        Session.EncodeOpenEncoded url html width height scale navType clockMs longWasmTest coldWasm
                    else
                        P.encode (fun w ->
                            w.Byte 1
                            W.writeString w url
                            W.writeString w html
                            W.writeFloat w width
                            W.writeFloat w height
                            W.writeFloat w scale
                            w.Byte navType
                            match inputs with
                            | None -> W.writeBool w false
                            | Some clock -> W.writeBool w true; P.writeInt64 w clock.NowMs
                            W.writeBool w longWasmTest
                            if longWasmTest then
                                W.writeBool w coldWasm.IsSome
                                match coldWasm with
                                | Some (path, digest) -> W.writeString w path; W.writeString w digest
                                | None -> ())
                let! response = worker.CallAsync(request, CancellationToken.None)
                let call = worker.LastCall
                let snapshot = P.decode response P.readSnapshotSlice
                let decoded = App.EngineAttribution.now ()
                attribute call snapshot.Timing decoded decoded
                if snapshot.Result.Count <> 0 then invalidOp "Unexpected document open result"
                session.ApplyOpen(snapshot)
                if longWasmTest then
                    eprintfn "[engine-vm] supervised Wasm test budget active (worker %d)" worker.ProcessId
                // The next spare starts a while after this document has opened, not while it opens.
                App.EngineProcessSupervisor.Spare.replenishLater ()
                return session
            with ex ->
                (session :> IDisposable).Dispose()
                // A document process that ended takes its reason with it (a script
                // over its execution budget exits 124, a fault dies by a signal):
                // show the end of its output (drained once the worker is closed).
                let _ =
                    try
                        worker.Completion.Wait(TimeSpan.FromSeconds 3.0) |> ignore
                        eprintfn "[engine-vm] document open failed (process %d): %s; the end of its output:\n%s"
                            worker.ProcessId ex.Message worker.Diagnostics
                    with _ -> ()
                App.EngineProcessSupervisor.Spare.replenishLater ()
                return raise ex
        with ex ->
            if brokerOwned then (broker :> IDisposable).Dispose()
            return raise ex
    }
    member private _.ApplyOpen(snapshot: P.SnapshotSlice) =
        lock gate (fun () ->
            if Volatile.Read(&closed) <> 0 then raise (ObjectDisposedException("EngineDocumentSession"))
            for command in snapshot.Commands do commands.Enqueue command
            refresh <- snapshot.Refresh
            wake <- snapshot.NextWakeDelayMs
            pending <- snapshot.HasPendingWork
            stats <- snapshot.Stats
            appendDiagnostics snapshot)

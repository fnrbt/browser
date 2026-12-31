#nowarn "9"
#nowarn "51"
module App.EngineDocumentWorker

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Collections.Concurrent
open Microsoft.FSharp.NativeInterop
open App.EngineProcessTransport
open App.ShmRingTransport
module P = App.EngineDocumentProtocol
module W = Browser.VmWire

type private Operation =
    | Open of string * string * float * float * float * int * int64 option * bool * (string * string) option
    | OpenEncoded of string * ArraySegment<byte> * byte * float * float * float * int * int64 option * bool * (string * string) option
    | Reset of string * string * float * float * float * int * int64 option
    | Frame of float * float * float * float * float
    | Close
    | Input of W.InputEvent
    | Pump
    | Javascript of string
    | Advance of int64
    | Diagnostics
    | RuntimeDiagnostics
    | InputFrame of W.InputEvent * float * float * float * float * float
    | PumpFrame of float * float * float * float * float
    | Evaluate of string
    | PumpBurst of int * int

type private OpResult =
    | EmptyResult
    | BytesResult of byte[]
    | WriterResult of estimatedBytes: int * (W.Writer -> unit)

let private writeShmMessage (ch: ShmRingChannel) (kind: MessageKind) (requestId: int64) (payload: byte[]) (fds: int[]) =
    let prefix = NativePtr.stackalloc<byte> 8
    let prefixSpan = Span<byte>((NativePtr.toNativeInt prefix).ToPointer(), 8)
    BinaryPrimitives.WriteInt64LittleEndian(prefixSpan, requestId)
    let ok =
        ch.WriteVectored(
            byte kind,
            ReadOnlySpan<byte>((NativePtr.toNativeInt prefix).ToPointer(), 8),
            ReadOnlySpan<byte>(payload),
            ReadOnlySpan<byte>.Empty,
            fds,
            -1)
    if not ok then raise (EndOfStreamException("Shared-memory ring closed"))

let private readShmMessage (ch: ShmRingChannel) : (Message * int[]) option =
    ch.ReadScoped(-1, ScopedReadHandler(fun kindByte span fds ->
        if span.Length < 8 then
            if not (isNull fds) then
                for fd in fds do Js.Asm.LinuxIpc.closeFd fd
            raise (InvalidDataException("Truncated shm ring transport header"))
        let k = int kindByte
        if k < 1 || k > 5 then
            if not (isNull fds) then
                for fd in fds do Js.Asm.LinuxIpc.closeFd fd
            raise (InvalidDataException("Invalid shm ring message kind"))
        let requestId = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(0, 8))
        if requestId <= 0L then
            if not (isNull fds) then
                for fd in fds do Js.Asm.LinuxIpc.closeFd fd
            raise (InvalidDataException("Invalid shm ring request ID"))
        let payload =
            let body = span.Slice(8)
            if body.Length = 0 then [||] else body.ToArray()
        ({ Kind = enum<MessageKind> k; RequestId = requestId; Payload = payload }, fds)))

let private parse bytes =
    P.decode bytes (fun r ->
        match r.Byte() with
        | 1 ->
            let url, html = W.readString r, W.readString r
            let width, height, scale = W.readFloat r, W.readFloat r, W.readFloat r
            let navigationType = r.Byte()
            let clock = if W.readBool r then Some (P.readInt64 r) else None
            let supervised = W.readBool r
            let cold = if supervised && W.readBool r then Some(W.readString r, W.readString r) else None
            Open (url, html, width, height, scale, navigationType, clock, supervised, cold)
        | 14 ->
            let url = W.readString r
            let htmlEncoding = byte (r.Byte())
            let htmlByteLen = W.readInt r
            let htmlSeg = P.readByteSliceLen r htmlByteLen
            let width, height, scale = W.readFloat r, W.readFloat r, W.readFloat r
            let navigationType = r.Byte()
            let clock = if W.readBool r then Some (P.readInt64 r) else None
            let supervised = W.readBool r
            let cold = if supervised && W.readBool r then Some(W.readString r, W.readString r) else None
            OpenEncoded (url, htmlSeg, htmlEncoding, width, height, scale, navigationType, clock, supervised, cold)
        | 2 -> Frame (W.readFloat r, W.readFloat r, W.readFloat r, W.readFloat r, W.readFloat r)
        | 3 -> Close
        | 4 -> Input (W.readInputEvent r)
        | 5 -> Pump
        | 6 -> Javascript (W.readString r)
        | 7 -> Advance (P.readInt64 r)
        | 8 -> Diagnostics
        | 9 -> RuntimeDiagnostics
        | 10 ->
            let input = W.readInputEvent r
            InputFrame (input, W.readFloat r, W.readFloat r, W.readFloat r, W.readFloat r, W.readFloat r)
        | 11 -> PumpFrame (W.readFloat r, W.readFloat r, W.readFloat r, W.readFloat r, W.readFloat r)
        | 12 -> Evaluate (W.readString r)
        | 13 -> PumpBurst (W.readInt r, W.readInt r)
        | 15 (* P.OpReset *) ->
            let url, html = W.readString r, W.readString r
            let width, height, scale = W.readFloat r, W.readFloat r, W.readFloat r
            let navigationType = r.Byte()
            let clock = if W.readBool r then Some (P.readInt64 r) else None
            Reset (url, html, width, height, scale, navigationType, clock)
        | _ -> raise (InvalidDataException("Unknown document operation")))

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private installColdWasmHelper (path: string) (digest: string) : IDisposable =
    WasmEngine.Compile.installSupervisedColdModule path digest

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private beginSupervisedBudgetHelper () : IDisposable =
    WasmEngine.Compile.beginSupervisedDocumentOperation ()

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private runLoop (connection: Connection) (_sessionId: Guid) : int =
    try
        let mutable shmChannel : ShmRingChannel option = None
        let expectShmRing =
            OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("BROWSER_ENGINE_SHM_RING_ACTIVE") = "1"
        let closeFds (fds: int[]) =
            if not (isNull fds) then
                for fd in fds do Js.Asm.LinuxIpc.closeFd fd
        if expectShmRing then
            match connection.ReceiveWithFds() with
            | Some (msg, fds) when msg.Kind = MessageKind.RingInit && fds.Length = 2 ->
                try
                    shmChannel <- Some (ShmRingChannel.Attach(fds.[0], fds.[1], true))
                with _ ->
                    closeFds fds
            | Some (_, fds) ->
                closeFds fds
            | None ->
                raise (EndOfStreamException("Parent closed document pipe during ring handshake"))
        let canvasGate = obj()
        let mutable lazyCanvasShm : SharedCanvasShm option = None
        let dlShmGate = obj()
        let dlShmEnabled = Environment.GetEnvironmentVariable("BROWSER_DL_SHM") = "1"
        let mutable lazyDlShm : SharedDisplayListShm.Channel option = None
        let mutable lazyDlShmFailed = false
        let mutable dlFrameId = 0L
        use lifetime = new CancellationTokenSource()
        use requests = new BlockingCollection<Message * int64>(1)
        let gate = obj()
        let sendNativeGate = obj()
        let pending = Dictionary<int64, TaskCompletionSource<Message * int[]>>()
        let mutable nativeId = 0L
        let mutable expectedId = 2L
        let mutable busy = false
        let mutable running = 1
        let terminate (ex: exn) =
            let waiters = lock gate (fun () ->
                let items = pending.Values |> Seq.toArray
                pending.Clear()
                items)
            for p in waiters do p.TrySetException(ex) |> ignore
            try lifetime.Cancel() with _ -> ()
            requests.CompleteAdding()
            shmChannel |> Option.iter (fun ch -> try ch.Close() with _ -> ())
            // The VM thread might be executing uninterruptible page code.
            eprintfn "[document-worker] parent connection lost: %s" ex.Message
            Environment.Exit(1)
        let receiveNext () =
            match shmChannel with
            | Some ch -> readShmMessage ch
            | None -> connection.ReceiveWithFds()
        let sendTransport (kind: MessageKind) (requestId: int64) (payload: byte[]) =
            match shmChannel with
            | Some ch -> writeShmMessage ch kind requestId payload [||]
            | None -> connection.Send({ Kind = kind; RequestId = requestId; Payload = payload })
        let receive () =
            try
                while not lifetime.IsCancellationRequested do
                    match receiveNext () with
                    | None -> raise (EndOfStreamException("Parent closed document pipe"))
                    | Some (message, fds) ->
                        match message.Kind with
                        | MessageKind.Request ->
                            closeFds fds
                            let received = App.EngineAttribution.now ()
                            lock gate (fun () ->
                                if busy || message.RequestId <> expectedId then raise (InvalidDataException("Unexpected document request ID"))
                                if expectedId = Int64.MaxValue then raise (InvalidDataException("Document request IDs exhausted"))
                                expectedId <- expectedId + 1L
                                busy <- true
                                if not (requests.TryAdd((message, received))) then raise (InvalidDataException("Document request queue full")))
                        | MessageKind.NativeResponse | MessageKind.Failure ->
                            let promise = lock gate (fun () ->
                                match pending.TryGetValue message.RequestId with
                                | true, promise ->
                                    pending.Remove message.RequestId |> ignore
                                    promise
                                | false, _ ->
                                    closeFds fds
                                    raise (InvalidDataException("Unexpected native response ID")))
                            if not (promise.TrySetResult((message, fds))) then
                                closeFds fds
                        | _ ->
                            closeFds fds
                            raise (InvalidDataException("Unexpected parent message kind"))
            with ex ->
                if not lifetime.IsCancellationRequested then terminate ex
        let watchParent () =
            try
                while not lifetime.IsCancellationRequested do
                    match connection.Receive() with
                    | None -> raise (EndOfStreamException("Parent closed document pipe"))
                    | Some _ -> ()
            with ex ->
                if not lifetime.IsCancellationRequested then terminate ex
        let receiver = Thread(ThreadStart(receive), IsBackground = true, Name = "document-worker-receive")
        receiver.Start()
        if shmChannel.IsSome then
            let watcher = Thread(ThreadStart(watchParent), IsBackground = true, Name = "document-worker-parent-watch")
            watcher.Start()
        let invoke bytes =
            let promise = TaskCompletionSource<Message * int[]>(TaskCreationOptions.RunContinuationsAsynchronously)
            let started = App.EngineAttribution.now ()
            lock sendNativeGate (fun () ->
                let id = lock gate (fun () ->
                    if nativeId = Int64.MaxValue then invalidOp "Native request IDs exhausted"
                    nativeId <- nativeId + 1L
                    pending.[nativeId] <- promise
                    nativeId)
                sendTransport MessageKind.NativeRequest id bytes)
            let response, fds = promise.Task.GetAwaiter().GetResult()
            App.EngineAttribution.Child.recordNative bytes started (App.EngineAttribution.now ()) response.Payload.Length
            match response.Kind with
            | MessageKind.NativeResponse ->
                App.EngineVmHost.setPendingReceivedFds fds
                response.Payload
            | _ ->
                closeFds fds
                raise (IOException("Native request failed: " + Encoding.UTF8.GetString(response.Payload)))
        // Lazy memfd SharedCanvasShm allocation via broker op 12 (0 cost on non-canvas pages).
        let ensureCanvasShm (needBytes: int) : bool =
            lock canvasGate (fun () ->
                if lazyCanvasShm.IsSome then true
                elif not (OperatingSystem.IsLinux()) then false
                else
                    try
                        let w, doneWriting = App.EngineNativeProtocol.writer ()
                        w.Byte App.EngineNativeProtocol.Version
                        w.Byte 12
                        W.writeInt w needBytes
                        let reply = invoke (doneWriting ())
                        let fds = App.EngineVmHost.takePendingReceivedFds ()
                        try
                            let r = App.EngineNativeProtocol.reader reply
                            if r.Byte() = App.EngineNativeProtocol.Version && r.Byte() = 0 then
                                let cap = W.readInt r
                                App.EngineNativeProtocol.finish r
                                if fds.Length >= 1 then
                                    for i = 1 to fds.Length - 1 do
                                        Js.Asm.LinuxIpc.closeFd fds.[i]
                                    match SharedCanvasShm.AttachFd(fds.[0], cap) with
                                    | Some shm ->
                                        lazyCanvasShm <- Some shm
                                        App.BrowserDomBridge.setCanvasShm shm.BasePtr shm.Capacity
                                        true
                                    | None -> false
                                else false
                            else
                                closeFds fds
                                false
                        with _ ->
                            closeFds fds
                            false
                    with _ ->
                        false)
        App.BrowserDomBridge.setCanvasShmEnsurer ensureCanvasShm
        // Lazy double-buffered memfd SharedDisplayListShm allocation via broker op 13.
        let ensureDlShm (stride: int) : SharedDisplayListShm.Channel option =
            lock dlShmGate (fun () ->
                match lazyDlShm with
                | Some ch -> Some ch
                | None when not dlShmEnabled || lazyDlShmFailed || not (OperatingSystem.IsLinux()) -> None
                | None ->
                    try
                        let w, doneWriting = App.EngineNativeProtocol.writer ()
                        w.Byte App.EngineNativeProtocol.Version
                        w.Byte 13
                        W.writeInt w stride
                        let reply = invoke (doneWriting ())
                        let fds = App.EngineVmHost.takePendingReceivedFds ()
                        try
                            let r = App.EngineNativeProtocol.reader reply
                            if r.Byte() = App.EngineNativeProtocol.Version && r.Byte() = 0 then
                                let actualStride = W.readInt r
                                App.EngineNativeProtocol.finish r
                                if actualStride > 0 && fds.Length >= 1 then
                                    for i = 1 to fds.Length - 1 do
                                        Js.Asm.LinuxIpc.closeFd fds.[i]
                                    match SharedDisplayListShm.Channel.AttachFd(fds.[0], actualStride) with
                                    | Some ch ->
                                        lazyDlShm <- Some ch
                                        Some ch
                                    | None ->
                                        lazyDlShmFailed <- true
                                        None
                                else
                                    closeFds fds
                                    lazyDlShmFailed <- true
                                    None
                            else
                                closeFds fds
                                lazyDlShmFailed <- true
                                None
                        with _ ->
                            closeFds fds
                            lazyDlShmFailed <- true
                            None
                    with _ ->
                        lazyDlShmFailed <- true
                        None)
        let hasDsl1Magic (segments: ArraySegment<byte>[]) (totalBytes: int) =
            if totalBytes < 128 then false
            else
                let mutable got = 0
                let mutable magic = 0u
                let mutable i = 0
                while got < 4 && i < segments.Length do
                    let seg = segments.[i]
                    let mutable j = 0
                    while got < 4 && j < seg.Count do
                        magic <- magic ||| (uint32 seg.Array.[seg.Offset + j] <<< (got * 8))
                        got <- got + 1
                        j <- j + 1
                    i <- i + 1
                got = 4 && magic = Browser.VmWire.CmdBufMagic
        let tickCmdBufBytes (current: App.EngineVm.Document) (w: float) (h: float) (s: float) (x: float) (y: float) : byte[] =
            current.TickCmdBufWithSegments(w, h, s, x, y, fun segments totalBytes ->
                if not (hasDsl1Magic segments totalBytes) then
                    let raw = GC.AllocateUninitializedArray<byte>(totalBytes)
                    let mutable dstPos = 0
                    for seg in segments do
                        if seg.Count > 0 then
                            Buffer.BlockCopy(seg.Array, seg.Offset, raw, dstPos, seg.Count)
                            dstPos <- dstPos + seg.Count
                    raw
                else
                    let shmResult =
                        match ensureDlShm SharedDisplayListShm.DefaultSlotStride with
                        | None -> None
                        | Some ch when totalBytes > ch.SlotDataCapacity -> None
                        | Some ch ->
                            match ch.BeginWrite() with
                            | ValueNone -> None
                            | ValueSome struct (slotIdx, dataPtr, _) ->
                                let mutable dstPos = 0
                                for seg in segments do
                                    if seg.Count > 0 then
                                        ReadOnlySpan<byte>(seg.Array, seg.Offset, seg.Count)
                                            .CopyTo(Span<byte>((dataPtr + nativeint dstPos).ToPointer(), seg.Count))
                                        dstPos <- dstPos + seg.Count
                                let flags = Runtime.InteropServices.Marshal.ReadInt32(dataPtr, 0x20)
                                let frameId = Interlocked.Increment(&dlFrameId)
                                let gen = ch.Commit(slotIdx, frameId, 0L, uint32 flags, totalBytes)
                                let desc = GC.AllocateUninitializedArray<byte>(21)
                                desc.[0] <- 0x44uy
                                BinaryPrimitives.WriteInt32LittleEndian(desc.AsSpan(1, 4), slotIdx)
                                BinaryPrimitives.WriteInt64LittleEndian(desc.AsSpan(5, 8), gen)
                                BinaryPrimitives.WriteInt32LittleEndian(desc.AsSpan(13, 4), totalBytes)
                                BinaryPrimitives.WriteInt32LittleEndian(desc.AsSpan(17, 4), flags)
                                Some desc
                    match shmResult with
                    | Some desc -> desc
                    | None ->
                        let buf = GC.AllocateUninitializedArray<byte>(1 + totalBytes)
                        buf.[0] <- 0x45uy
                        let mutable dstPos = 1
                        for seg in segments do
                            if seg.Count > 0 then
                                Buffer.BlockCopy(seg.Array, seg.Offset, buf, dstPos, seg.Count)
                                dstPos <- dstPos + seg.Count
                        buf)
        use _releaseShm =
            { new IDisposable with
                member _.Dispose() =
                    App.BrowserDomBridge.setCanvasShmEnsurer (fun _ -> false)
                    App.EngineVmHost.disposeActiveFontShm ()
                    App.BrowserDomBridge.setCanvasShm 0n 0
                    lock canvasGate (fun () ->
                        lazyCanvasShm |> Option.iter (fun shm -> (shm :> IDisposable).Dispose())
                        lazyCanvasShm <- None)
                    lock dlShmGate (fun () ->
                        lazyDlShm |> Option.iter (fun ch -> (ch :> IDisposable).Dispose())
                        lazyDlShm <- None)
                    shmChannel |> Option.iter (fun ch -> try ch.Close() with _ -> ()) }
        let sendWakeFlag (flag: bool) =
            if not lifetime.IsCancellationRequested && Volatile.Read(&running) <> 0 then
                try
                    let w, doneWriting = App.EngineNativeProtocol.writer ()
                    w.Byte App.EngineNativeProtocol.Version
                    w.Byte 1
                    App.EngineNativeProtocol.writeBytes w [| byte W.DedicatedWorkerQuery; 5uy; (if flag then 1uy else 0uy) |]
                    invoke (doneWriting ()) |> ignore
                with
                | :? ObjectDisposedException | :? IOException -> ()
        let mutable inRequest = 0
        let mutable wakeSent = 0
        use _clearWake =
            { new IDisposable with
                member _.Dispose() = App.EngineVmHost.setLocalWorkerWakeCallback ignore }
        App.EngineVmHost.setLocalWorkerWakeCallback (fun () ->
            if Volatile.Read(&running) <> 0 && Volatile.Read(&inRequest) = 0 && Interlocked.CompareExchange(&wakeSent, 1, 0) = 0 then
                Task.Run(fun () -> try sendWakeFlag true with _ -> ()) |> ignore)
        App.EngineAttribution.Child.enabled <- true
        Js.Compile.Compile.jitThreadProbe <- fun point ->
            App.EngineAttribution.Child.mark
                (if point = 1 then App.EngineAttribution.Child.JitThreadStarted else App.EngineAttribution.Child.JitBodyReturned)
        Environment.SetEnvironmentVariable("JS_SNAPSHOT_REQUIRED", "1")
        use native = new App.EngineNativeClient.Session(invoke)
        // No Browser.EngineHost.install (the .NET engine's font store, a fontconfig query per
        // catalog family): a VM document installs its own store at every entry and asks the
        // parent for its fonts (native queries).
        App.EngineProfiling.install()
        App.EngineAttribution.StartLog.mark "worker" "profiling"
        let previousConsoleSink = Js.Runtime.Context.consoleOutputSink
        use consoleScope =
            { new IDisposable with
                member _.Dispose() = Js.Runtime.Context.consoleOutputSink <- previousConsoleSink }
        Js.Runtime.Context.consoleOutputSink <- App.BrowserDomBridge.collectConsoleOutput
        App.EngineVm.Document.InitializeWorker()
        App.EngineAttribution.StartLog.mark "worker" "initialized"
        // Payload [| 1uy |] acks SHM ring attach; empty payload indicates socket transport.
        connection.Send({ Kind = MessageKind.Response; RequestId = 1L; Payload = (if shmChannel.IsSome then [| 1uy |] else [||]) })
        let mutable document: App.EngineVm.Document option = None
        let mutable supervisedWasmTest = false
        let mutable cold: IDisposable = null
        use _releaseCold = { new IDisposable with member _.Dispose() = if not (isNull cold) then cold.Dispose() }
        let mutable replay: App.EngineVmInputs.ReplayInputs option = None
        let requireDocument () = document |> Option.defaultWith (fun () -> invalidOp "No open document")
        let bounded (s: string) = if s.Length > 1024 then s.Substring(0, 1024) else s
        while Volatile.Read(&running) <> 0 do
            let message, received = requests.Take(lifetime.Token)
            Volatile.Write(&inRequest, 1)
            try
                App.EngineAttribution.Child.reset ()
                let started = App.EngineAttribution.now ()
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.RequestStart
                let operation = parse message.Payload
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.RequestParsed
                // The current-user supervisor pipe checks the launch session and
                // request sequence. Only Open/OpenEncoded, before any page code, sets policy.
                match operation with
                | Open (_, _, _, _, _, _, _, longWasmTest, image)
                | OpenEncoded (_, _, _, _, _, _, _, _, longWasmTest, image) ->
                    if document.IsSome then invalidOp "Document already open"
                    supervisedWasmTest <- longWasmTest
                    match image with
                    | Some (path, digest) -> cold <- installColdWasmHelper path digest
                    | None -> ()
                | _ -> ()
                use _budget =
                    if supervisedWasmTest then beginSupervisedBudgetHelper ()
                    else null
                let result =
                    match operation with
                    | Open (url, html, width, height, scale, navigationType, clock, _, _) ->
                        App.EngineAttribution.StartLog.mark "worker" "open-start"
                        replay <- clock |> Option.map (fun now -> App.EngineVmInputs.ReplayInputs(now, Seq.empty))
                        match App.EngineVm.Document.TryCreate(url, html, width, height, scale, ?inputs = replay, nativeServices = native.Services, navigationType = navigationType) with
                        | Ok opened ->
                            App.EngineAttribution.StartLog.mark "worker" "open-done"
                            document <- Some opened; EmptyResult
                        | Error why -> failwithf "Document open failed: %s" why
                    | OpenEncoded (url, htmlSeg, htmlEncoding, width, height, scale, navigationType, clock, _, _) ->
                        App.EngineAttribution.StartLog.mark "worker" "open-start"
                        replay <- clock |> Option.map (fun now -> App.EngineVmInputs.ReplayInputs(now, Seq.empty))
                        match App.EngineVm.Document.TryCreateFromEncoded(url, htmlSeg.Array, htmlSeg.Offset, htmlEncoding, htmlSeg.Count, width, height, scale, ?inputs = replay, nativeServices = native.Services, navigationType = navigationType) with
                        | Ok opened ->
                            App.EngineAttribution.StartLog.mark "worker" "open-done"
                            document <- Some opened; EmptyResult
                        | Error why -> failwithf "Document open failed: %s" why
                    | Reset (url, html, width, height, scale, navigationType, clock) ->
                        if supervisedWasmTest then invalidOp "Cannot reset a supervised Wasm worker"
                        match document, clock with
                        | Some current, None ->
                            match current.ResetAndOpen(url, html, width, height, scale, navigationType) with
                            | Ok () -> EmptyResult
                            | Error why ->
                                current.Dispose()
                                document <- None
                                failwithf "Document reset failed: %s" why
                        | _ ->
                            document |> Option.iter (fun d -> d.Dispose())
                            document <- None
                            native.Services.ResetWorld()
                            replay <- clock |> Option.map (fun now -> App.EngineVmInputs.ReplayInputs(now, Seq.empty))
                            match App.EngineVm.Document.TryCreate(url, html, width, height, scale, ?inputs = replay, nativeServices = native.Services, navigationType = navigationType) with
                            | Ok opened ->
                                document <- Some opened
                                EmptyResult
                            | Error why -> failwithf "Document reset failed: %s" why
                    | Frame (w, h, s, x, y) ->
                        let current = requireDocument()
                        BytesResult (if dlShmEnabled then tickCmdBufBytes current w h s x y else current.TickBytes(w, h, s, x, y))
                    | Input input ->
                        let r = (requireDocument()).Input input
                        WriterResult (64, fun w -> W.writeInputResult w r)
                    | Pump -> (requireDocument()).Pump(); EmptyResult
                    | PumpBurst (maxTurns, maxMs) ->
                        let current = requireDocument()
                        let turnBudget = max 1 maxTurns
                        let timeBudgetMs = int64 (max 1 maxMs)
                        let sw = Diagnostics.Stopwatch.StartNew()
                        let mutable turns = 0
                        let mutable keepPumping = true
                        while keepPumping do
                            current.Pump()
                            turns <- turns + 1
                            let hasMoreWork =
                                current.HasScriptContinuation
                                || App.BrowserDomBridge.hasReadyWork()
                                || App.EngineVmHost.hasPendingLocalWorkerEvents()
                            keepPumping <-
                                turns < turnBudget
                                && sw.ElapsedMilliseconds < timeBudgetMs
                                && hasMoreWork
                                && not current.HasWindowCommands
                        EmptyResult
                    // An input and the frame it calls for in one call: the frame the parent would
                    // ask for next (the input changed layout or paint and does not navigate away).
                    | InputFrame (input, w, h, s, x, y) ->
                        let current = requireDocument()
                        let response = current.Input input
                        let frame =
                            if (response.LayoutDirty || response.PaintDirty) && response.Navigate.IsNone then
                                Some (if dlShmEnabled then tickCmdBufBytes current w h s x y else current.TickBytes(w, h, s, x, y))
                            else None
                        let est = 64 + (match frame with Some b -> b.Length + 8 | None -> 0)
                        WriterResult (est, fun writer ->
                            W.writeInputResult writer response
                            match frame with
                            | Some bytes -> W.writeBool writer true; P.writeBytesDirect writer bytes
                            | None -> W.writeBool writer false)
                    // A turn and the frame after it (the parent asks for one after every turn).
                    | PumpFrame (w, h, s, x, y) ->
                        let current = requireDocument()
                        current.Pump()
                        BytesResult (if dlShmEnabled then tickCmdBufBytes current w h s x y else current.TickBytes(w, h, s, x, y))
                    | Javascript script -> (requireDocument()).NavigateJavascript script; EmptyResult
                    | Evaluate source ->
                        let text = (requireDocument()).EvaluateString source
                        WriterResult (4 + text.Length * 2, fun w -> W.writeString w text)
                    | Advance time ->
                        match replay with
                        | Some clock -> clock.AdvanceTo time; EmptyResult
                        | None -> invalidOp "Clock advancement requires replay"
                    | Diagnostics -> requireDocument() |> ignore; EmptyResult
                    | RuntimeDiagnostics ->
                        requireDocument() |> ignore
                        let head = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.MicrotaskQueueHead)
                        let tail = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.MicrotaskQueueTail)
                        let profLines = App.EngineProfiling.reportLines ()
                        WriterResult (4096, fun w ->
                            P.writeStrings w
                                ([ sprintf "[browse-async] native=%s" (App.BrowserDomBridge.pendingWorkSummary())
                                   sprintf "[browse-microtasks] head=0x%X tail=0x%X" head tail ] @ profLines))
                    | Close ->
                        App.EngineProfiling.flush()
                        (requireDocument()).Dispose()
                        EmptyResult
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.RequestExecuted
                let current = document
                let commands = current |> Option.map (fun d -> d.TakeWindowCommands()) |> Option.defaultValue []
                if commands.Length > 4096 then invalidOp "Too many window commands"
                let refresh = current |> Option.bind (fun d -> d.Refresh)
                let delay = if operation = Close then -1 else current |> Option.bind (fun d -> d.NextWakeDelayMs) |> Option.map (fun n -> int (max 0L (min (int64 Int32.MaxValue) n))) |> Option.defaultValue -1
                let pendingWork =
                    operation <> Close && (current |> Option.exists (fun d ->
                        d.HasScriptContinuation || App.BrowserDomBridge.hasReadyWork() || App.EngineVmHost.hasPendingLocalWorkerEvents()))
                if not pendingWork && operation <> Close && Interlocked.Exchange(&wakeSent, 0) = 1 then
                    try sendWakeFlag false with _ -> ()
                let consoleLines, networkEntries =
                    current |> Option.map (fun d -> d.TakeDiagnostics()) |> Option.defaultValue ([], [])
                let console = consoleLines |> List.map bounded
                let network =
                    networkEntries
                    |> List.map (fun n -> { n with Url = bounded n.Url; Method = bounded n.Method })
                let stats: P.Stats = { ManagedAllocatedBytes = GC.GetTotalAllocatedBytes(false); MinorCollections = Js.Runtime.Builtins.gcMinorCount(); FullCollections = Js.Runtime.Builtins.gcFullCount() }
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.RequestCollected
                let prefixBytes = if shmChannel.IsSome then 8 else HeaderBytes
                let estResult =
                    match result with
                    | EmptyResult -> 0
                    | BytesResult b -> b.Length
                    | WriterResult (est, _) -> est
                use ms = new MemoryStream(prefixBytes + 4 + estResult + 1024)
                ms.SetLength(int64 prefixBytes)
                ms.Position <- int64 prefixBytes
                let w = W.createWriter 4096 MaxPayloadBytes (fun buffer count -> ms.Write(buffer, 0, count))
                match result with
                | EmptyResult ->
                    W.writeInt w 0
                | BytesResult b ->
                    P.writeBytesDirect w b
                | WriterResult (_, writeResult) ->
                    // Reserve 4-byte length slot; w.Written stays exact because W.writeInt writes 4 bytes.
                    W.writeInt w 0
                    W.flushWriter w
                    let resultStart = int ms.Position
                    writeResult w
                    W.flushWriter w
                    let resultLen = int ms.Position - resultStart
                    Rbt.Stdlib.BitConverter.WriteInt32LittleEndian(ms.GetBuffer(), prefixBytes, resultLen)
                P.writeSnapshotMetadata w commands refresh delay pendingWork console network stats
                W.flushWriter w
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.RequestEncoded
                let timing: P.Timing =
                    { Received = received; Started = started; Encoded = App.EngineAttribution.now ()
                      Buckets = App.EngineAttribution.Child.take () |> Array.toList }
                P.writeTiming w timing
                W.flushWriter w
                let totalLen = int ms.Length
                let frameBuf = ms.GetBuffer()
                lock gate (fun () -> busy <- false)
                Volatile.Write(&inRequest, 0)
                if operation = Close then
                    Volatile.Write(&running, 0)
                    Interlocked.Exchange(&wakeSent, 0) |> ignore
                elif App.EngineVmHost.hasPendingLocalWorkerEvents() && Interlocked.CompareExchange(&wakeSent, 1, 0) = 0 then
                    Task.Run(fun () -> try sendWakeFlag true with _ -> ()) |> ignore
                match shmChannel with
                | Some ch ->
                    BinaryPrimitives.WriteInt64LittleEndian(frameBuf.AsSpan(0, 8), message.RequestId)
                    if not (ch.Write(byte MessageKind.Response, ReadOnlySpan<byte>(frameBuf, 0, totalLen), [||], -1)) then
                        raise (EndOfStreamException("Shared-memory ring closed"))
                | None ->
                    connection.SendPreframed(MessageKind.Response, message.RequestId, frameBuf, totalLen)
            with ex ->
                let text = ex.ToString()
                let text = if text.Length > 4096 then text.Substring(0, 4096) else text
                try sendTransport MessageKind.Failure message.RequestId (Encoding.UTF8.GetBytes(text)) with _ -> ()
                Volatile.Write(&running, 0)
        App.EngineProfiling.flush()
        lifetime.Cancel()
        0
    with ex ->
        eprintfn "[document-worker] %O" ex
        1

let run (endpoint: string) (sessionText: string) : int =
    try
        Js.Asm.LinuxIpc.setParentDeathSigKill ()
        let sessionId = Guid.Parse sessionText
        use connection = connectClient endpoint sessionId 30000
        App.EngineAttribution.StartLog.mark "worker" "pipe-connected"
        runLoop connection sessionId
    with ex ->
        eprintfn "[document-worker] %O" ex
        1

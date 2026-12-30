module App.EngineDocumentWorker

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Collections.Concurrent
open App.EngineProcessTransport
module P = App.EngineDocumentProtocol
module W = Browser.VmWire

type private Operation =
    | Open of string * string * float * float * float * int * int64 option * bool * (string * string) option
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
        | _ -> raise (InvalidDataException("Unknown document operation")))

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private installColdWasmHelper (path: string) (digest: string) : IDisposable =
    WasmEngine.Compile.installSupervisedColdModule path digest

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private beginSupervisedBudgetHelper () : IDisposable =
    WasmEngine.Compile.beginSupervisedDocumentOperation ()

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private runLoop (connection: Connection) (sessionId: Guid) : int =
    try
        let sharedCanvas = SharedCanvasShm.Open(sessionId)
        use _releaseShm =
            { new IDisposable with
                member _.Dispose() =
                    App.EngineVmHost.disposeActiveFontShm ()
                    App.BrowserDomBridge.setCanvasShm 0n 0
                    sharedCanvas |> Option.iter (fun shm -> (shm :> IDisposable).Dispose()) }
        sharedCanvas |> Option.iter (fun shm -> App.BrowserDomBridge.setCanvasShm shm.BasePtr shm.Capacity)
        use lifetime = new CancellationTokenSource()
        use requests = new BlockingCollection<Message * int64>(1)
        let gate = obj()
        let sendNativeGate = obj()
        let pending = Dictionary<int64, TaskCompletionSource<Message * int[]>>()
        let mutable nativeId = 0L
        let mutable expectedId = 2L
        let mutable busy = false
        let closeFds (fds: int[]) =
            if not (isNull fds) then
                for fd in fds do Js.Asm.LinuxIpc.closeFd fd
        let terminate (ex: exn) =
            let waiters = lock gate (fun () ->
                let items = pending.Values |> Seq.toArray
                pending.Clear()
                items)
            for p in waiters do p.TrySetException(ex) |> ignore
            try lifetime.Cancel() with _ -> ()
            requests.CompleteAdding()
            // The VM thread might be executing uninterruptible page code.
            eprintfn "[document-worker] parent connection lost: %s" ex.Message
            Environment.Exit(1)
        let receive () =
            try
                while not lifetime.IsCancellationRequested do
                    match connection.ReceiveWithFds() with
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
        let receiver = Thread(ThreadStart(receive), IsBackground = true, Name = "document-worker-receive")
        receiver.Start()
        let invoke bytes =
            let promise = TaskCompletionSource<Message * int[]>(TaskCreationOptions.RunContinuationsAsynchronously)
            let started = App.EngineAttribution.now ()
            lock sendNativeGate (fun () ->
                let id = lock gate (fun () ->
                    if nativeId = Int64.MaxValue then invalidOp "Native request IDs exhausted"
                    nativeId <- nativeId + 1L
                    pending.[nativeId] <- promise
                    nativeId)
                connection.Send({ Kind = MessageKind.NativeRequest; RequestId = id; Payload = bytes }))
            let response, fds = promise.Task.GetAwaiter().GetResult()
            App.EngineAttribution.Child.recordNative bytes started (App.EngineAttribution.now ()) response.Payload.Length
            match response.Kind with
            | MessageKind.NativeResponse ->
                App.EngineVmHost.setPendingReceivedFds fds
                response.Payload
            | _ ->
                closeFds fds
                raise (IOException("Native request failed: " + Encoding.UTF8.GetString(response.Payload)))
        let sendWakeFlag (flag: bool) =
            let w, doneWriting = App.EngineNativeProtocol.writer ()
            w.Byte App.EngineNativeProtocol.Version
            w.Byte 1
            App.EngineNativeProtocol.writeBytes w [| byte W.DedicatedWorkerQuery; 5uy; (if flag then 1uy else 0uy) |]
            invoke (doneWriting ()) |> ignore
        let mutable inRequest = 0
        let mutable wakeSent = 0
        use _clearWake =
            { new IDisposable with
                member _.Dispose() = App.EngineVmHost.setLocalWorkerWakeCallback ignore }
        App.EngineVmHost.setLocalWorkerWakeCallback (fun () ->
            if Volatile.Read(&inRequest) = 0 && Interlocked.CompareExchange(&wakeSent, 1, 0) = 0 then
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
        connection.Send({ Kind = MessageKind.Response; RequestId = 1L; Payload = [||] })
        let mutable document: App.EngineVm.Document option = None
        let mutable supervisedWasmTest = false
        let mutable cold: IDisposable = null
        use _releaseCold = { new IDisposable with member _.Dispose() = if not (isNull cold) then cold.Dispose() }
        let mutable replay: App.EngineVmInputs.ReplayInputs option = None
        let requireDocument () = document |> Option.defaultWith (fun () -> invalidOp "No open document")
        let bounded (s: string) = if s.Length > 1024 then s.Substring(0, 1024) else s
        let mutable running = true
        while running do
            let message, received = requests.Take(lifetime.Token)
            Volatile.Write(&inRequest, 1)
            try
                App.EngineAttribution.Child.reset ()
                let started = App.EngineAttribution.now ()
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.RequestStart
                let operation = parse message.Payload
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.RequestParsed
                // The current-user supervisor pipe checks the launch session and
                // request sequence. Only Open, before any page code, sets policy.
                match operation with
                | Open (_, _, _, _, _, _, _, longWasmTest, image) ->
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
                            document <- Some opened; [||]
                        | Error why -> failwithf "Document open failed: %s" why
                    | Frame (w, h, s, x, y) -> (requireDocument()).TickBytes(w, h, s, x, y)
                    | Input input -> P.encode (fun w -> W.writeInputResult w ((requireDocument()).Input input))
                    | Pump -> (requireDocument()).Pump(); [||]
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
                        [||]
                    // An input and the frame it calls for in one call: the frame the parent would
                    // ask for next (the input changed layout or paint and does not navigate away).
                    | InputFrame (input, w, h, s, x, y) ->
                        let current = requireDocument()
                        let response = current.Input input
                        let frame =
                            if (response.LayoutDirty || response.PaintDirty) && response.Navigate.IsNone then
                                Some (current.TickBytes(w, h, s, x, y))
                            else None
                        P.encode (fun writer ->
                            W.writeInputResult writer response
                            match frame with
                            | Some bytes -> W.writeBool writer true; P.writeBytes writer bytes
                            | None -> W.writeBool writer false)
                    // A turn and the frame after it (the parent asks for one after every turn).
                    | PumpFrame (w, h, s, x, y) ->
                        let current = requireDocument()
                        current.Pump()
                        current.TickBytes(w, h, s, x, y)
                    | Javascript script -> (requireDocument()).NavigateJavascript script; [||]
                    | Evaluate source ->
                        let text = (requireDocument()).EvaluateString source
                        P.encode (fun w -> W.writeString w text)
                    | Advance time ->
                        match replay with
                        | Some clock -> clock.AdvanceTo time; [||]
                        | None -> invalidOp "Clock advancement requires replay"
                    | Diagnostics -> requireDocument() |> ignore; [||]
                    | RuntimeDiagnostics ->
                        requireDocument() |> ignore
                        let head = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.MicrotaskQueueHead)
                        let tail = Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.MicrotaskQueueTail)
                        let profLines = App.EngineProfiling.reportLines ()
                        P.encode (fun w ->
                            P.writeStrings w
                                ([ sprintf "[browse-async] native=%s" (App.BrowserDomBridge.pendingWorkSummary())
                                   sprintf "[browse-microtasks] head=0x%X tail=0x%X" head tail ] @ profLines))
                    | Close ->
                        App.EngineProfiling.flush()
                        (requireDocument()).Dispose()
                        [||]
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
                let snapshot: P.Snapshot = { Result = result; Commands = commands; Refresh = refresh; NextWakeDelayMs = delay; HasPendingWork = pendingWork; Console = console; Network = network; Stats = stats; Timing = P.noTiming }
                let body = P.encode (fun w -> P.writeSnapshot w snapshot)
                App.EngineAttribution.Child.mark App.EngineAttribution.Child.RequestEncoded
                let timing: P.Timing =
                    { Received = received; Started = started; Encoded = App.EngineAttribution.now ()
                      Buckets = App.EngineAttribution.Child.take () |> Array.toList }
                let payload = Array.append body (P.encode (fun w -> P.writeTiming w timing))
                lock gate (fun () -> busy <- false)
                Volatile.Write(&inRequest, 0)
                if operation <> Close && App.EngineVmHost.hasPendingLocalWorkerEvents() && Interlocked.CompareExchange(&wakeSent, 1, 0) = 0 then
                    Task.Run(fun () -> try sendWakeFlag true with _ -> ()) |> ignore
                connection.Send({ Kind = MessageKind.Response; RequestId = message.RequestId; Payload = payload })
                if operation = Close then running <- false
            with ex ->
                let text = ex.ToString()
                let text = if text.Length > 4096 then text.Substring(0, 4096) else text
                connection.Send({ Kind = MessageKind.Failure; RequestId = message.RequestId; Payload = Encoding.UTF8.GetBytes(text) })
                running <- false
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

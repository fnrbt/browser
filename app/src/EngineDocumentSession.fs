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

type Session private (worker: App.EngineProcessSupervisor.Worker, broker: App.EngineNativeBroker.Session, available: Event<unit>) =
    let gate = obj()
    let commands = Queue<App.BrowserDomBridge.VmWindowCommand>()
    let console = Queue<string>()
    let network = Queue<App.BrowserDomBridge.NetworkRecord>()
    let pendingConsole = Queue<string>()
    let pendingNetwork = Queue<App.BrowserDomBridge.NetworkRecord>()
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
    let appendDiagnostics (snapshot: P.Snapshot) =
        let lines = App.EngineVm.presentConsoleLines pageConsoleTrace snapshot.Console
        appendBounded console lines
        appendBounded network snapshot.Network
        appendBounded pendingConsole lines
        appendBounded pendingNetwork snapshot.Network
    let apply allowClosing (bytes: byte[]) =
        let snapshot = P.decode bytes P.readSnapshot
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
    let unitResult (bytes: byte[]) =
        if bytes.Length <> 0 then invalidOp "Unexpected document operation result"
    do
        worker.Completion.ContinueWith(Action<Task<Result<unit,string>>>(fun _ ->
            if Volatile.Read(&closed) = 0 then release ()), TaskScheduler.Default) |> ignore

    member _.FrameAsync(width: float, height: float, scale: float, scrollX: float, scrollY: float) : Task<App.EngineVm.Frame> = task {
        let request = P.encode (fun w ->
            w.Byte 2
            for value in [ width; height; scale; scrollX; scrollY ] do W.writeFloat w value)
        return! call request (fun result ->
            let frame = App.EngineVm.decodeFrameWithCache scrollX scrollY lastOps result broker.ResolveImage
            lastOps <- frame.Ops
            lock gate (fun () -> finiteAnimRemainingMs <- frame.FiniteAnimationRemainingMs)
            frame)
    }
    member _.InputAsync(input: W.InputEvent) : Task<W.InputResult> = task {
        return! call (P.encode (fun w -> w.Byte 4; W.writeInputEvent w input)) (fun result -> P.decode result W.readInputResult)
    }
    /// An input and, when it changed layout or paint, the frame at this view, in one call.
    member _.InputFrameAsync(input: W.InputEvent, width: float, height: float, scale: float,
                             scrollX: float, scrollY: float) : Task<W.InputResult * App.EngineVm.Frame option> = task {
        let request = P.encode (fun w ->
            w.Byte 10
            W.writeInputEvent w input
            for value in [ width; height; scale; scrollX; scrollY ] do W.writeFloat w value)
        return! call request (fun result ->
            P.decode result (fun r ->
                let response = W.readInputResult r
                let frame = if W.readBool r then Some (P.readBytes r) else None
                response, frame)
            |> fun (response, frame) ->
                response,
                frame |> Option.map (fun bytes ->
                    let decoded = App.EngineVm.decodeFrameWithCache scrollX scrollY lastOps bytes broker.ResolveImage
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
            let frame = App.EngineVm.decodeFrameWithCache scrollX scrollY lastOps result broker.ResolveImage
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
        return! call (P.encode (fun w -> w.Byte 12; W.writeString w source)) (fun result -> P.decode result W.readString)
    }
    member _.AdvanceClockAsync(timeMs: int64) : Task = (task {
        do! call (P.encode (fun w -> w.Byte 7; P.writeInt64 w timeMs)) unitResult
    } :> Task)
    member _.RefreshDiagnosticsAsync() : Task = (task {
        do! call [| 8uy |] unitResult
    } :> Task)
    member _.RuntimeDiagnosticsAsync() : Task<string list> = task {
        return! call [| 9uy |] (fun result -> P.decode result P.readStrings)
    }
    member _.TakeWindowCommands() = lock gate (fun () ->
        let result = commands |> Seq.toList
        commands.Clear()
        result)
    member _.Refresh = lock gate (fun () -> refresh)
    member _.NextWakeDelayMs = lock gate (fun () -> wake)
    member _.FiniteAnimationRemainingMs = lock gate (fun () -> finiteAnimRemainingMs)
    member _.HasPendingWork = lock gate (fun () -> pending) || broker.HasPendingWork
    member _.HasVideoFrame = broker.HasVideoFrame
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
            let session = new Session(worker, broker, available)
            brokerOwned <- false
            try
                let request = P.encode (fun w ->
                    w.Byte 1
                    W.writeString w url
                    W.writeString w html
                    W.writeFloat w width
                    W.writeFloat w height
                    W.writeFloat w scale
                    w.Byte (defaultArg navigationType 0)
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
                let snapshot = P.decode response P.readSnapshot
                let decoded = App.EngineAttribution.now ()
                attribute call snapshot.Timing decoded decoded
                if snapshot.Result.Length <> 0 then invalidOp "Unexpected document open result"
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
    member private _.ApplyOpen(snapshot: P.Snapshot) =
        lock gate (fun () ->
            if Volatile.Read(&closed) <> 0 then raise (ObjectDisposedException("EngineDocumentSession"))
            for command in snapshot.Commands do commands.Enqueue command
            refresh <- snapshot.Refresh
            wake <- snapshot.NextWakeDelayMs
            pending <- snapshot.HasPendingWork
            stats <- snapshot.Stats
            appendDiagnostics snapshot)

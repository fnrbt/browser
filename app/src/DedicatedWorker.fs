/// A dedicated worker never opens a document world. The browser owns the fetch,
/// process, deadline and two bounded FIFOs. Only script and clone bytes cross.
module App.DedicatedWorker

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open App.EngineProcessTransport
open App.ShmRingTransport
open Js.Compile.Compile
open Js.Asm

module W = Browser.VmWire
module Url = Browser.WhatwgUrl
module Ctx = Js.Runtime.Context
module Heap = Js.QuoteLang.JsHeap
module Protocol = App.EngineNativeProtocol

let private maxBytes = 4 * 1024 * 1024
// MessagePort destination + transfer count precede the clone payload.
let private maxMessageBytes = maxBytes + 8
let private maxWorkerFetchBytes = 12 * 1024 * 1024
let private maxQueue = 8 * 1024 * 1024
let private slots = new SemaphoreSlim(32, 32)

let private encode write =
    let writer, finish = Protocol.writer ()
    write writer
    finish ()

let private source (owner: string) (inputs: App.EngineVmInputs.ReplayInputs option) (url: string)
                   (blob: (string * byte[]) option) (token: CancellationToken) =
    token.ThrowIfCancellationRequested()
    let parse text = Url.parse text None |> Option.defaultWith (fun () -> invalidOp "Invalid script URL")
    let script = parse url
    let bytes, mime, location =
        match script.Scheme, blob with
        | "blob", Some (mime, bytes) -> bytes, Some mime, script
        | "data", None ->
            let segments, mime = Browser.HttpFetch.fetchByteSegmentsBounded url (int64 maxBytes) token
            match segments with
            | [ segment ] when segment.Offset = 0 && segment.Count = segment.Array.Length -> segment.Array, mime, script
            | _ -> invalidOp "Invalid data URL"
        | ("http" | "https"), None ->
            let document = parse owner
            let sameOrigin (target: Url.UrlRecord) =
                target.Scheme = document.Scheme && Url.origin target = Url.origin document
                && target.Username = "" && target.Password = ""
            if not (sameOrigin script) then invalidOp "Cross-origin script"
            let bytes, mime, effective =
                match inputs with
                | Some replay ->
                    let response = replay.ReadResource url
                    if response.Status < 200 || response.Status >= 300 then invalidOp "Worker request failed"
                    response.Bytes, response.ContentType, response.EffectiveUrl
                | None -> Browser.HttpFetch.fetchWorkerScript (Uri(Url.href document)) url (int64 maxBytes) token
            let target = parse effective
            if not (sameOrigin target) then invalidOp "Cross-origin redirect"
            bytes, mime, target
        | _ -> invalidOp "Unavailable worker URL"
    if bytes.Length > maxBytes then invalidOp "Worker script too large"
    let essence = (defaultArg mime "").Split(';').[0].Trim().ToLowerInvariant()
    match essence with
    | "application/javascript" | "text/javascript" | "application/ecmascript" | "text/ecmascript"
    | "application/x-javascript" | "text/x-javascript" | "application/x-ecmascript" | "text/x-ecmascript"
    | "text/jscript" | "text/livescript" -> ()
    | "" when script.Scheme = "blob" -> ()
    | _ -> invalidOp "Invalid worker script MIME type"
    bytes, location

let private initialRequest name isModule (location: Url.UrlRecord) (bytes: byte[]) =
    encode (fun w ->
        W.writeInt w bytes.Length
        W.writeString w name
        W.writeString w (Url.href location)
        W.writeString w (Url.origin location)
        W.writeString w (Url.getProtocol location)
        W.writeString w (Url.getHost location)
        W.writeString w (Url.getHostname location)
        W.writeString w (Url.getPort location)
        W.writeString w (Url.getPathname location)
        W.writeString w (Url.getSearch location)
        W.writeString w (Url.getHash location)
        W.writeBool w isModule
        W.writeBytesDirect w bytes)

/// Integration hook for Track 2 (`canBlock = true` on DedicatedWorkerGlobalScope).
let mutable onWorkerWorldInitialized: (unit -> unit) = ignore

module SharedFdStaging =
    let private gate = obj ()
    let private outgoingFds = ResizeArray<int>()
    let mutable private incomingFds : int[] = [||]
    let mutable private ipcMode = false

    let private closeArray (fds: int[]) =
        if not (isNull fds) then
            for fd in fds do
                if fd >= 0 then LinuxIpc.closeFd fd

    let private clearOutgoingUnsafe () =
        for fd in outgoingFds do
            if fd >= 0 then LinuxIpc.closeFd fd
        outgoingFds.Clear()

    let private clearIncomingUnsafe () =
        closeArray incomingFds
        incomingFds <- [||]

    let setIpcMode (mode: int) =
        lock gate (fun () ->
            match mode with
            | 0 ->
                ipcMode <- false
                clearOutgoingUnsafe ()
            | 1 ->
                clearOutgoingUnsafe ()
                ipcMode <- true
            | 2 ->
                // Incoming handles are indexed by the received fd array.
                // A local clone in the handler must not stage outgoing fds.
                ipcMode <- false
            | _ ->
                ipcMode <- false
                clearIncomingUnsafe ())

    let dupHandleToOutgoingFd (handleId: int) : int =
        lock gate (fun () ->
            if handleId <= 0 then -1
            elif not ipcMode then
                match Js.Runtime.SharedBuffer.SharedBufferRegistry.getDescriptor handleId with
                | Some _ -> -(handleId + 2)
                | None -> -1
            elif outgoingFds.Count >= 32 then -1
            else
                match Js.Runtime.SharedBuffer.SharedBufferRegistry.tryDupFdAndMeta handleId with
                | Some struct (dupedFd, _, _, _, _) ->
                    outgoingFds.Add dupedFd
                    outgoingFds.Count - 1
                | None -> -1)

    let takeOutgoingFds () : int[] =
        lock gate (fun () ->
            let fds = outgoingFds.ToArray()
            outgoingFds.Clear()
            fds)

    let setIncomingFds (fds: int[]) =
        lock gate (fun () ->
            clearIncomingUnsafe ()
            incomingFds <- if isNull fds then [||] else fds)

    let adoptIncomingFd (fdIndex: int) : int =
        let localOrFd =
            lock gate (fun () ->
                if fdIndex <= -2 then Choice1Of2 (-fdIndex - 2)
                elif fdIndex >= 0 && fdIndex < incomingFds.Length && incomingFds.[fdIndex] >= 0 then
                    let fd = incomingFds.[fdIndex]
                    incomingFds.[fdIndex] <- -1
                    Choice2Of2 fd
                else Choice1Of2 -1)
        match localOrFd with
        | Choice1Of2 localHid ->
            if localHid <= 0 then -1
            else
                match Js.Runtime.SharedBuffer.SharedBufferRegistry.getDescriptor localHid with
                | Some _ ->
                    Js.Runtime.SharedBuffer.SharedBufferRegistry.retain localHid
                    localHid
                | None -> -1
        | Choice2Of2 fd ->
            try
                let struct (hid, _, _, _) = Js.Runtime.SharedBuffer.SharedBufferRegistry.adoptFd fd -1L
                hid
            with _ ->
                LinuxIpc.closeFd fd
                -1

type private Mailbox =
    { Id: int
      Stop: CancellationTokenSource
      DocChannel: ShmRingChannel option
      mutable WorkerMemfd: int
      mutable WorkerSockFd: int
      Available: SemaphoreSlim
      Messages: Queue<byte[]>
      mutable Ended: bool }

let private concatSegmentsBounded (segments: ArraySegment<byte> list) (limit: int) : byte[] =
    let mutable total = 0
    for seg in segments do
        if not (isNull seg.Array) && seg.Count > 0 then
            if seg.Count > limit - total then invalidOp "Worker fetch response exceeds limit"
            total <- total + seg.Count
    let out = Array.zeroCreate<byte> total
    let mutable offset = 0
    for seg in segments do
        if not (isNull seg.Array) && seg.Count > 0 then
            Buffer.BlockCopy(seg.Array, seg.Offset, out, offset, seg.Count)
            offset <- offset + seg.Count
    out

let private fetchWorkerResource (owner: string) (inputs: App.EngineVmInputs.ReplayInputs option)
                                (baseUrl: string) (targetUrl: string) (httpMethod: string)
                                (headers: (string * string) list) (body: byte[] option)
                                (token: CancellationToken) : int * string * string * byte[] =
    token.ThrowIfCancellationRequested()
    let baseParsed =
        match Url.parse baseUrl None with
        | Some _ as b -> b
        | None -> Url.parse owner None
    let target =
        Url.parse targetUrl baseParsed
        |> Option.defaultWith (fun () -> invalidOp "Invalid URL in worker")
    let resolved = Url.href target
    match target.Scheme with
    | "data" ->
        let segments, mime = Browser.HttpFetch.fetchByteSegmentsBounded resolved (int64 maxWorkerFetchBytes) token
        let bytes = concatSegmentsBounded segments maxWorkerFetchBytes
        200, resolved, (defaultArg mime ""), bytes
    | "http" | "https" ->
        match inputs with
        | Some replay ->
            let resp = replay.ReadResource resolved
            if resp.Bytes.Length > maxWorkerFetchBytes then invalidOp "Worker fetch response exceeds limit"
            let eff = if String.IsNullOrEmpty resp.EffectiveUrl then resolved else resp.EffectiveUrl
            resp.Status, eff, (defaultArg resp.ContentType ""), resp.Bytes
        | None ->
            let reqBody =
                body |> Option.map (fun b -> Browser.HttpFetch.SegmentedRequestBody [ ArraySegment<byte>(b) ])
            let req : Browser.HttpFetch.HttpRequest =
                { Url = resolved
                  Method = (if String.IsNullOrWhiteSpace httpMethod then "GET" else httpMethod)
                  Headers = headers
                  Body = reqBody }
            let reqBase = if String.IsNullOrWhiteSpace baseUrl then owner else baseUrl
            let status, segments, mime = Browser.HttpFetch.fetchByteSegmentsWithRequest (Some reqBase) req token
            let bytes = concatSegmentsBounded segments maxWorkerFetchBytes
            status, resolved, (defaultArg mime ""), bytes
    | _ -> invalidOp ("Unsupported URL scheme in worker: " + target.Scheme)

let private closeFds (fds: int[]) =
    if not (isNull fds) then
        for fd in fds do
            if fd >= 0 then LinuxIpc.closeFd fd

let private consoleLevelName = function
    | 0uy -> "log"
    | 1uy -> "info"
    | 2uy -> "warn"
    | 3uy -> "error"
    | 4uy -> "debug"
    | _ -> "log"

/// A document replacement destroys the session, even on a crash or during startup.
type Session(owner: string, inputs: App.EngineVmInputs.ReplayInputs option, notify: unit -> unit, lifetime: CancellationToken) =
    let gate = obj ()
    let active = Dictionary<int, Mailbox>()
    let events = Queue<int * byte[] * int[]>()
    let mutable sentBytes = 0
    let mutable receivedBytes = 0
    let mutable nextId = 0
    let mutable disposed = false
    let mutable remoteWakePending = false

    let clear (box: Mailbox) =
        while box.Messages.Count > 0 do sentBytes <- sentBytes - box.Messages.Dequeue().Length

    let closeWorkerFds (box: Mailbox) =
        let mfd = Interlocked.Exchange(&box.WorkerMemfd, -1)
        let sfd = Interlocked.Exchange(&box.WorkerSockFd, -1)
        LinuxIpc.closeFd mfd
        LinuxIpc.closeFd sfd

    let enqueue id (payload: byte[]) (fds: int[]) =
        events.Enqueue(id, payload, fds)
        receivedBytes <- receivedBytes + payload.Length

    let publish (box: Mailbox) (payload: byte[]) (ct: CancellationToken) =
        if payload.Length >= 1 && (payload.[0] = 10uy || payload.[0] = 11uy) then
            let isLive = lock gate (fun () -> not box.Ended && active.ContainsKey box.Id)
            if not isLive then
                Task.FromResult (encode (fun w -> w.Byte 0; W.writeString w "Worker terminated"))
            else
                try
                    use linked = CancellationTokenSource.CreateLinkedTokenSource(ct, box.Stop.Token)
                    let r = Protocol.reader payload
                    match r.Byte () with
                    | 10 ->
                        let baseUrl = W.readString r
                        let targetUrl = W.readString r
                        Protocol.finish r
                        let status, _, _, bytes = fetchWorkerResource owner inputs baseUrl targetUrl "GET" [] None linked.Token
                        if status < 200 || status >= 300 then
                            Task.FromResult (encode (fun w -> w.Byte 0; W.writeString w (sprintf "importScripts failed with HTTP %d" status)))
                        else
                            Task.FromResult (encode (fun w -> w.Byte 1; W.writeBytesDirect w bytes))
                    | _ ->
                        let baseUrl = W.readString r
                        let targetUrl = W.readString r
                        let httpMethod = W.readString r
                        let hdrCount = W.readInt r
                        if hdrCount < 0 || hdrCount > 256 then invalidOp "Too many headers in worker fetch"
                        let headers = [ for _ in 1 .. hdrCount -> W.readString r, W.readString r ]
                        let hasBody = W.readBool r
                        let body = if hasBody then Some (W.readBytes r (r.Remaining ())) else None
                        Protocol.finish r
                        let status, effUrl, mime, bytes = fetchWorkerResource owner inputs baseUrl targetUrl httpMethod headers body linked.Token
                        Task.FromResult (encode (fun w ->
                            w.Byte 1
                            W.writeInt w status
                            W.writeString w effUrl
                            W.writeString w mime
                            W.writeBytesDirect w bytes))
                with ex ->
                    Task.FromResult (encode (fun w -> w.Byte 0; W.writeString w ex.Message))
        elif payload.Length >= 2 && payload.[0] = 12uy then
            try
                let r = Protocol.reader payload
                r.Byte() |> ignore
                let levelByte = byte (r.Byte())
                let text = W.readString r
                Protocol.finish r
                eprintfn "[worker-console] %s: %s" (consoleLevelName levelByte) text
            with _ -> ()
            Task.FromResult [| 1uy |]
        else
            let accepted =
                lock gate (fun () ->
                    if box.Ended || not (active.ContainsKey box.Id) || payload.Length < 1 || payload.Length > maxMessageBytes + 1
                       || events.Count >= 64 || payload.Length > maxQueue - receivedBytes then false
                    else
                        match payload.[0] with
                        | 1uy when payload.Length > 1 -> enqueue box.Id payload [||]; true
                        | 2uy when payload.Length <= 8197 ->
                            let r = Protocol.reader payload
                            r.Byte() |> ignore
                            W.readString r |> ignore
                            Protocol.finish r
                            enqueue box.Id payload [||]
                            true
                        | 4uy when payload.Length = 1 -> enqueue box.Id payload [||]; true
                        | _ -> false)
            if accepted then notify ()
            Task.FromResult [| if accepted then 1uy else 0uy |]

    let finish (box: Mailbox) (error: string option) =
        let queued =
            lock gate (fun () ->
                box.Ended <- true
                clear box
                if not (active.ContainsKey box.Id) then false
                else
                    // Reserve a terminal pair per live worker even if its mailbox is full.
                    match error with
                    | Some text -> enqueue box.Id (encode (fun w -> w.Byte 2; W.writeString w text)) [||]
                    | None -> ()
                    enqueue box.Id [| 3uy |] [||]
                    true)
        if queued then notify ()

    let startInProcessReader (box: Mailbox) (channel: ShmRingChannel) =
        let readerThread = Thread(ThreadStart(fun () ->
            let mutable cleanClosed = false
            let mutable running = true
            while running && not box.Stop.IsCancellationRequested do
                try
                    match channel.Read(250) with
                    | Some struct (kind, body, fds) ->
                        let full = Array.zeroCreate<byte> (1 + body.Length)
                        full.[0] <- kind
                        if body.Length > 0 then Buffer.BlockCopy(body, 0, full, 1, body.Length)
                        let accepted =
                            lock gate (fun () ->
                                // A ring write has already succeeded. Apply backpressure
                                // rather than dropping an accepted message or port credit.
                                while active.ContainsKey box.Id && full.Length <= maxMessageBytes + 1 &&
                                      (events.Count >= 64 || full.Length > maxQueue - receivedBytes) do
                                    Monitor.Wait gate |> ignore
                                if not (active.ContainsKey box.Id) || full.Length > maxMessageBytes + 1 then false
                                else
                                    enqueue box.Id full fds
                                    true)
                        if not accepted then closeFds fds
                        if accepted then notify ()
                        if kind = 3uy then
                            cleanClosed <- true
                            running <- false
                    | None ->
                        if channel.IsClosed || channel.IsPeerSocketClosed() then
                            if not cleanClosed then
                                finish box (Some "Worker execution failed or exceeded its limit")
                            running <- false
                with _ ->
                    if not cleanClosed then
                        finish box (Some "Worker execution failed or exceeded its limit")
                    running <- false), IsBackground = true, Name = "inproc-worker-shm-reader")
        readerThread.Start()

    let reportFailureViaRing (box: Mailbox) (text: string) =
        let mfd = Interlocked.Exchange(&box.WorkerMemfd, -1)
        let sfd = Interlocked.Exchange(&box.WorkerSockFd, -1)
        if mfd >= 0 && sfd >= 0 then
            try
                use ch = ShmRingChannel.Attach(mfd, sfd, true)
                let errPayload = encode (fun w -> W.writeString w text)
                ch.Write(2uy, ReadOnlySpan<byte>(errPayload), [||], 500) |> ignore
                ch.Write(3uy, ReadOnlySpan<byte>.Empty, [||], 500) |> ignore
            with _ ->
                LinuxIpc.closeFd mfd
                LinuxIpc.closeFd sfd
            true
        else
            LinuxIpc.closeFd mfd
            LinuxIpc.closeFd sfd
            false

    let serve (box: Mailbox) url name isModule blob : Task = task {
        App.EngineProcessSupervisor.beginDedicatedWorker ()
        let token = box.Stop.Token
        let mutable failure = "Worker script could not be loaded"
        try
            try
                let bytes, location = source owner inputs url blob token
                token.ThrowIfCancellationRequested()
                failure <- "Worker process could not start"
                use! child = App.EngineProcessSupervisor.ScriptSpare.takeOrStartAsync (publish box) token
                // The JS heap reserves the snapshot's virtual geometry. Bound its
                // resident pages as well as the managed heap, from outside the JIT.
                use memoryExceeded = new CancellationTokenSource()
                use monitor = Diagnostics.Process.GetProcessById(child.ProcessId)
                use memory = new Timer(TimerCallback(fun _ ->
                    try
                        monitor.Refresh()
                        if not monitor.HasExited && monitor.WorkingSet64 > 2048L * 1024L * 1024L then
                            memoryExceeded.Cancel()
                            (child :> IDisposable).Dispose()
                    with
                    | :? InvalidOperationException
                    | :? ComponentModel.Win32Exception
                    | :? ObjectDisposedException
                    | :? ArgumentException -> ()), null, 250, 250)
                // Also wake a worker that crashes between two turns, while idle.
                use wake = CancellationTokenSource.CreateLinkedTokenSource(token)
                child.Completion.ContinueWith(Action<Task<Result<unit,string>>>(fun _ ->
                    try wake.Cancel() with :? ObjectDisposedException -> ()), TaskScheduler.Default) |> ignore
                failure <- "Worker execution failed or exceeded its limit"
                if OperatingSystem.IsLinux() then
                    let mfd = Interlocked.Exchange(&box.WorkerMemfd, -1)
                    let sfd = Interlocked.Exchange(&box.WorkerSockFd, -1)
                    if mfd < 0 || sfd < 0 then invalidOp "Missing worker shm descriptors"
                    let req = initialRequest name isModule location bytes
                    let! ack =
                        try child.CallWithFdsAsync(req, [| mfd; sfd |], wake.Token)
                        finally
                            LinuxIpc.closeFd mfd
                            LinuxIpc.closeFd sfd
                    if ack.Length <> 0 then invalidOp "Invalid worker shm handshake"
                    use _killOnStop = token.Register(fun () -> (child :> IDisposable).Dispose())
                    let! outcome = child.Completion.WaitAsync(token)
                    match outcome with
                    | Error msg -> failwith msg
                    | Ok () when memoryExceeded.IsCancellationRequested -> failwith "Worker memory limit exceeded"
                    | Ok () -> ()
                    if box.DocChannel.IsSome then
                        lock gate (fun () -> box.Ended <- true; clear box)
                else
                    let mutable request = initialRequest name isModule location bytes
                    let mutable running = true
                    while running do
                        let! response = child.CallAsync(request, wake.Token)
                        request <- [||]
                        if response.Length <> 4 then invalidOp "Invalid worker response"
                        let delay = W.readInt (Protocol.reader response)
                        if delay = -2 then running <- false
                        else
                            let! message = box.Available.WaitAsync(delay, wake.Token)
                            if message then
                                request <- lock gate (fun () ->
                                    token.ThrowIfCancellationRequested()
                                    let bytes = box.Messages.Dequeue()
                                    sentBytes <- sentBytes - bytes.Length
                                    bytes)
                    finish box None
            with ex ->
                if not token.IsCancellationRequested then
                    eprintfn "[dedicated-worker] %s: %s" failure ex.Message
                    if not (OperatingSystem.IsLinux() && reportFailureViaRing box failure) then
                        finish box (Some failure)
        finally
            closeWorkerFds box
            lock gate (fun () ->
                box.Ended <- true
                box.Available.Dispose()
                box.Stop.Dispose())
            slots.Release() |> ignore
            App.EngineProcessSupervisor.endDedicatedWorker ()
    }

    let create url name isModule blob =
        let box = lock gate (fun () ->
            if disposed || active.Count >= 16 || nextId = Int32.MaxValue || not (slots.Wait 0) then
                invalidOp "Dedicated worker limit exceeded"
            nextId <- nextId + 1
            let docCh, workerMfd, workerSfd =
                if OperatingSystem.IsLinux() then
                    if App.EngineProcessSupervisor.isRemoteNativeCall () then
                        let struct (ringMemfd, docSockFd, workerSockFd) = ShmRingChannel.CreateRawPair()
                        let workerMemfd =
                            try LinuxIpc.dupFd ringMemfd
                            with _ ->
                                LinuxIpc.closeFd ringMemfd
                                LinuxIpc.closeFd docSockFd
                                LinuxIpc.closeFd workerSockFd
                                reraise()
                        App.EngineProcessSupervisor.attachOutgoingFds [| ringMemfd; docSockFd |]
                        None, workerMemfd, workerSockFd
                    else
                        let ch, workerMemfd, workerSockFd = ShmRingChannel.CreatePair()
                        Some ch, workerMemfd, workerSockFd
                else
                    None, -1, -1
            let box = { Id = nextId; Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime)
                        DocChannel = docCh; WorkerMemfd = workerMfd; WorkerSockFd = workerSfd
                        Available = new SemaphoreSlim(0); Messages = Queue<byte[]>(); Ended = false }
            active.Add(box.Id, box)
            box)
        box.DocChannel |> Option.iter (fun ch -> startInProcessReader box ch)
        Task.Run(Func<Task>(fun () -> serve box url name isModule blob)) |> ignore
        box.Id

    let terminate id =
        match active.TryGetValue id with
        | false, _ -> ()
        | true, box ->
            active.Remove id |> ignore
            Monitor.PulseAll gate
            clear box
            for _ in 1 .. events.Count do
                let source, payload, fds = events.Dequeue()
                if source = id then
                    receivedBytes <- receivedBytes - payload.Length
                    closeFds fds
                else events.Enqueue(source, payload, fds)
            box.DocChannel |> Option.iter (fun ch -> ch.Close())
            closeWorkerFds box
            if not box.Ended then box.Stop.CancelAsync() |> ignore

    member _.HasEvents = lock gate (fun () -> events.Count > 0 || remoteWakePending)

    member _.Query(r: W.Reader, w: W.Writer) =
        let rest limit =
            let n = r.Remaining ()
            if n > limit then invalidOp "Worker data exceeds limit"
            W.readBytes r n
        match r.Byte () with
        | 1 ->
            let url = W.readString r
            let name = W.readString r
            let isModule = W.readBool r
            if url.Length > 2 * 1024 * 1024 || name.Length > 65536 then invalidOp "Worker URL or name too large"
            let blob =
                if W.readBool r then
                    let mime = W.readString r
                    if mime.Length > 65536 then invalidOp "Worker MIME type too large"
                    Some (mime, rest maxBytes)
                else None
            Protocol.finish r
            let id = create url name isModule blob
            w.Byte 9
            W.writeInt w id
        | 2 ->
            let id = W.readInt r
            let bytes = rest maxMessageBytes
            let outFds = SharedFdStaging.takeOutgoingFds ()
            try
                let directChannel =
                    lock gate (fun () ->
                        match active.TryGetValue id with
                        | true, box when not box.Ended ->
                            match box.DocChannel with
                            | Some ch -> Some ch
                            | None ->
                                if outFds.Length > 0 || bytes.Length = 0 || box.Messages.Count >= 64 || bytes.Length > maxQueue - sentBytes then
                                    invalidOp "Worker message queue limit exceeded"
                                sentBytes <- sentBytes + bytes.Length
                                box.Messages.Enqueue bytes
                                box.Available.Release() |> ignore
                                None
                        | _ -> None)
                match directChannel with
                | Some ch when not ch.IsClosed ->
                    if bytes.Length = 0 then invalidOp "Worker message queue limit exceeded"
                    if not (ch.Write(1uy, ReadOnlySpan<byte>(bytes), outFds, 5000)) then
                        if not ch.IsClosed then invalidOp "Worker message queue limit exceeded"
                | _ -> ()
            finally closeFds outFds
            w.Byte 9
        | 3 ->
            let id = W.readInt r
            Protocol.finish r
            lock gate (fun () -> terminate id)
            w.Byte 9
        | 4 ->
            Protocol.finish r
            let event = lock gate (fun () ->
                if events.Count = 0 then None
                else
                    let id, payload, fds = events.Dequeue()
                    receivedBytes <- receivedBytes - payload.Length
                    Monitor.PulseAll gate
                    if payload.[0] = 3uy then active.Remove id |> ignore
                    Some (id, payload, fds))
            w.Byte 9
            match event with
            | None -> w.Byte 0
            | Some (id, payload, fds) ->
                SharedFdStaging.setIncomingFds fds
                w.Byte (int payload.[0])
                W.writeInt w id
                W.writeBytes w payload 1 (payload.Length - 1)
        | 5 ->
            let flag = r.Byte () <> 0
            Protocol.finish r
            lock gate (fun () -> remoteWakePending <- flag)
            if flag then notify ()
            w.Byte 9
        | _ -> invalidOp "Unknown worker operation"

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                disposed <- true
                for id in Seq.toArray active.Keys do terminate id)

// JS-only child. Only this trusted prelude is compiled with builtin access.
// The user script is a separate ordinary classic script with its own globals.
let private dispatchEntry jit =
    let dispatch =
        <@ Heap.call1Protected (Heap.runtimeScratchRoot0()) (Heap.undefined()) (Heap.runtimeScratchRoot1()) |> ignore
           Js.QuoteLang.HostTimer.microtaskCheckpoint() |> ignore
           Heap.undefined() @>
    let ir = Js.QuoteLang.Compile.compileGcQuotation dispatch.Raw
    let backend = Js.Asm.Backend.X64Backend() :> Js.Asm.BackendInterface.IBackend
    Marshal.GetDelegateForFunctionPointer<CompiledFuncWithHeap>(compileIRToMachineCode backend jit ir)

let private pin (bytes: byte[]) copy =
    let handle = GCHandle.Alloc(bytes, GCHandleType.Pinned)
    try copy (handle.AddrOfPinnedObject())
    finally handle.Free()

let run (endpoint: string) (session: string) =
    try
        use connection = connectClient endpoint (Guid.Parse session) 15000
        let send kind id payload = connection.Send { Kind = kind; RequestId = id; Payload = payload }
        let receiveWithFds kind id =
            match connection.ReceiveWithFds() with
            | Some (msg, fds) when msg.Kind = kind && msg.RequestId = id -> msg.Payload, fds
            | Some (_, fds) ->
                closeFds fds
                raise (EndOfStreamException("Unexpected worker transport message"))
            | None -> raise (EndOfStreamException("Worker pipe closed"))
        let receive kind id =
            let payload, fds = receiveWithFds kind id
            closeFds fds
            payload
        LinuxIpc.setParentDeathSigKill ()
        Environment.SetEnvironmentVariable("JS_SNAPSHOT_REQUIRED", "1")
        let jit = Js.Program.ensureJitInitialized()
        let replayDateMs =
            match Int64.TryParse(Environment.GetEnvironmentVariable("BROWSER_REPLAY_DATE_MS") |> Option.ofObj |> Option.defaultValue "") with
            | true, ms when ms >= 0L ->
                let baseTicks = Diagnostics.Stopwatch.GetTimestamp()
                Js.Compile.Compile.registerManagedPrimitiveI64ResultBuiltin0 jit "runtime_host_date_now_ms"
                    (Js.Compile.Compile.DomNullaryDelegate(fun () ->
                        let elapsedMs =
                            (Diagnostics.Stopwatch.GetTimestamp() - baseTicks) * 1000L
                            / Diagnostics.Stopwatch.Frequency
                        ms + elapsedMs))
                Some ms
            | _ -> None
        Js.Program.newWorldFromRuntimeImage()
        Js.Runtime.SharedBuffer.setAgentCanBlock true
        onWorkerWorldInitialized ()
        let workerStartTimestamp = Diagnostics.Stopwatch.GetTimestamp()
        let workerTimeOriginMs =
            match replayDateMs with
            | Some ms -> double ms
            | None -> double (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        let mutable incoming = ArraySegment<byte>.Empty
        let mutable size = 0
        let mutable closed = false
        let mutable delay = -1
        let mutable serial = 0L
        let mutable shmChannel : ShmRingChannel option = None
        let mutable workerBaseUrl = ""
        let mutable fetchScratch : byte[] = [||]
        let mutable metaScratch : byte[] = [||]
        let mutable fetchStatus = 0
        let mutable fetchEffectiveUrl = ""
        let mutable fetchContentType = ""
        let mutable fetchError = ""
        let stagedImportScripts = Dictionary<int, string>()
        let mutable nextImportScriptId = 0
        let takeWorkerImportScript (id: int) : string option =
            match stagedImportScripts.TryGetValue id with
            | true, src ->
                stagedImportScripts.Remove id |> ignore
                Some src
            | false, _ -> None
        let pendingNative = ConcurrentDictionary<int64, TaskCompletionSource<Result<byte[], string>>>()
        let sendNativeGate = obj ()
        let mutable nextNativeId = 10L
        let failPendingNative (reason: string) =
            for kv in pendingNative do
                match pendingNative.TryRemove(kv.Key) with
                | true, tcs -> tcs.TrySetResult(Error reason) |> ignore
                | false, _ -> ()
        let callParentNative (payload: byte[]) : Result<byte[], string> =
            if shmChannel.IsNone || closed then Error "Worker host connection unavailable"
            else
                let reqId = Interlocked.Increment(&nextNativeId)
                let tcs = TaskCompletionSource<Result<byte[], string>>(TaskCreationOptions.RunContinuationsAsynchronously)
                pendingNative.[reqId] <- tcs
                try
                    try
                        lock sendNativeGate (fun () -> send MessageKind.NativeRequest reqId payload)
                        if tcs.Task.Wait(30000) then tcs.Task.Result
                        else Error "Worker host request timed out"
                    with ex -> Error ex.Message
                finally
                    pendingNative.TryRemove(reqId) |> ignore
        let outgoingFds = ResizeArray<int>()
        let mutable incomingFds : int[] = [||]
        let clearOutgoingFds () =
            for fd in outgoingFds do
                if fd >= 0 then LinuxIpc.closeFd fd
            outgoingFds.Clear()
        let clearIncomingFds () =
            closeFds incomingFds
            incomingFds <- [||]
        let publish (bytes: byte[]) =
            let outFds =
                let arr = outgoingFds.ToArray()
                outgoingFds.Clear()
                arr
            try
                match shmChannel with
                | Some ch ->
                    if bytes.Length < 1 then 0L
                    else
                        let ok = ch.Write(bytes.[0], ReadOnlySpan<byte>(bytes, 1, bytes.Length - 1), outFds, 5000)
                        if ok then 1L
                        else
                            if ch.IsClosed then closed <- true
                            0L
                | None ->
                    serial <- serial + 1L
                    send MessageKind.NativeRequest serial bytes
                    let ack = receive MessageKind.NativeResponse serial
                    if ack.Length = 1 && ack.[0] = 1uy then 1L else 0L
            finally closeFds outFds
        let command (op: int64) (view: int64) (count: int64) =
            try
                match op with
                | 0L -> int64 size
                | 1L when incoming.Count > 0 ->
                    pin incoming.Array (fun p ->
                        int64 (App.BrowserWasm.copyNativeToTypedArray (int32 view) (p + nativeint incoming.Offset) incoming.Count))
                | 2L when not closed && count > 0L && count <= int64 maxMessageBytes + 1L ->
                    let bytes = Array.zeroCreate<byte> (int count)
                    let copied = pin bytes (fun p -> App.BrowserWasm.copyTypedArrayToNative (int32 view) p bytes.Length)
                    if copied = bytes.Length then publish bytes else 0L
                | 3L -> closed <- true; 1L
                | 4L -> delay <- int count; 1L
                | 5L ->
                    let handleId = int count
                    if handleId <= 0 || outgoingFds.Count >= 32 then -1L
                    else
                        match Js.Runtime.SharedBuffer.SharedBufferRegistry.tryDupFdAndMeta handleId with
                        | Some struct (dupedFd, _, _, _, _) ->
                            outgoingFds.Add dupedFd
                            int64 (outgoingFds.Count - 1)
                        | None -> -1L
                | 6L ->
                    clearOutgoingFds ()
                    1L
                | 7L ->
                    let fdIndex = int count
                    if fdIndex < 0 || fdIndex >= incomingFds.Length || incomingFds.[fdIndex] < 0 then -1L
                    else
                        let fd = incomingFds.[fdIndex]
                        incomingFds.[fdIndex] <- -1
                        try
                            let struct (hid, _, _, _) = Js.Runtime.SharedBuffer.SharedBufferRegistry.adoptFd fd -1L
                            int64 hid
                        with _ ->
                            LinuxIpc.closeFd fd
                            -1L
                | 8L when count >= 0L && count <= int64 maxBytes ->
                    let urlBytes = Array.zeroCreate<byte> (int count)
                    let copied =
                        if urlBytes.Length = 0 then 0
                        else pin urlBytes (fun p -> App.BrowserWasm.copyTypedArrayToNative (int32 view) p urlBytes.Length)
                    if copied <> urlBytes.Length then
                        fetchError <- "Failed to read importScripts URL"
                        -1L
                    else
                        let targetUrl = Text.Encoding.UTF8.GetString(urlBytes)
                        let req = encode (fun w -> w.Byte 10; W.writeString w workerBaseUrl; W.writeString w targetUrl)
                        match Js.Program.withoutExecutionBudget (fun () -> callParentNative req) with
                        | Error msg ->
                            fetchError <- msg
                            -1L
                        | Ok resp ->
                            try
                                let r = Protocol.reader resp
                                if r.Byte () <> 1 then
                                    fetchError <- W.readString r
                                    Protocol.finish r
                                    -1L
                                else
                                    let scriptBytes = W.readBytes r (r.Remaining ())
                                    Protocol.finish r
                                    let src = Text.Encoding.UTF8.GetString(scriptBytes).TrimStart('\uFEFF')
                                    nextImportScriptId <- nextImportScriptId + 1
                                    stagedImportScripts.[nextImportScriptId] <- src
                                    fetchError <- ""
                                    int64 nextImportScriptId
                            with ex ->
                                fetchError <- ex.Message
                                -1L
                | 9L when count > 0L && count <= int64 maxBytes ->
                    let reqBody = Array.zeroCreate<byte> (int count)
                    let copied = pin reqBody (fun p -> App.BrowserWasm.copyTypedArrayToNative (int32 view) p reqBody.Length)
                    if copied <> reqBody.Length then
                        fetchError <- "Failed to read fetch request"
                        -1L
                    else
                        let req =
                            encode (fun w ->
                                w.Byte 11
                                W.writeString w workerBaseUrl
                                W.writeBytesDirect w reqBody)
                        match Js.Program.withoutExecutionBudget (fun () -> callParentNative req) with
                        | Error msg ->
                            fetchError <- msg
                            -1L
                        | Ok resp ->
                            try
                                let r = Protocol.reader resp
                                if r.Byte () <> 1 then
                                    fetchError <- W.readString r
                                    Protocol.finish r
                                    -1L
                                else
                                    fetchStatus <- W.readInt r
                                    fetchEffectiveUrl <- W.readString r
                                    fetchContentType <- W.readString r
                                    fetchScratch <- W.readBytes r (r.Remaining ())
                                    Protocol.finish r
                                    fetchError <- ""
                                    int64 fetchScratch.Length
                            with ex ->
                                fetchError <- ex.Message
                                -1L
                | 10L ->
                    let data = fetchScratch
                    fetchScratch <- [||]
                    if data.Length = 0 then 0L
                    else pin data (fun p -> int64 (App.BrowserWasm.copyNativeToTypedArray (int32 view) p data.Length))
                | 11L ->
                    if count = 0L then
                        metaScratch <-
                            encode (fun w ->
                                W.writeInt w fetchStatus
                                W.writeString w fetchEffectiveUrl
                                W.writeString w fetchContentType
                                W.writeString w fetchError)
                        int64 metaScratch.Length
                    else
                        let data = metaScratch
                        metaScratch <- [||]
                        if data.Length = 0 then 0L
                        else pin data (fun p -> int64 (App.BrowserWasm.copyNativeToTypedArray (int32 view) p data.Length))
                | 12L when count >= 0L && count <= 65536L ->
                    let n = int count
                    if n = 0 then 0L
                    else
                        let buf = Array.zeroCreate<byte> n
                        Security.Cryptography.RandomNumberGenerator.Fill(buf.AsSpan())
                        pin buf (fun p -> int64 (App.BrowserWasm.copyNativeToTypedArray (int32 view) p n))
                | 13L when count > 0L && count <= 65536L ->
                    let raw = Array.zeroCreate<byte> (int count)
                    let copied = pin raw (fun p -> App.BrowserWasm.copyTypedArrayToNative (int32 view) p raw.Length)
                    if copied <> raw.Length then -1L
                    else
                        let text = Text.Encoding.UTF8.GetString(raw)
                        let sep = text.IndexOf('\u0000')
                        let input, baseStr =
                            if sep < 0 then text, workerBaseUrl
                            else text.Substring(0, sep), text.Substring(sep + 1)
                        let baseRec =
                            if String.IsNullOrEmpty baseStr then Url.parse workerBaseUrl None
                            else Url.parse baseStr None
                        match Url.parse input baseRec with
                        | None -> -1L
                        | Some u ->
                            let packed =
                                encode (fun w ->
                                    W.writeString w (Url.href u)
                                    W.writeString w (Url.origin u)
                                    W.writeString w (Url.getProtocol u)
                                    W.writeString w u.Username
                                    W.writeString w u.Password
                                    W.writeString w (Url.getHost u)
                                    W.writeString w (Url.getHostname u)
                                    W.writeString w (Url.getPort u)
                                    W.writeString w (Url.getPathname u)
                                    W.writeString w (Url.getSearch u)
                                    W.writeString w (Url.getHash u))
                            fetchScratch <- packed
                            int64 packed.Length
                | 14L -> int64 (max 1 (min 4 Environment.ProcessorCount))
                | 15L ->
                    let elapsedMs =
                        max 0.0 (double (Diagnostics.Stopwatch.GetTimestamp() - workerStartTimestamp) * 1000.0 / double Diagnostics.Stopwatch.Frequency)
                    if count = 8L then
                        let buf = Array.zeroCreate<byte> 8
                        Rbt.Stdlib.BitConverter.WriteInt64LittleEndian(buf, 0, System.BitConverter.DoubleToInt64Bits elapsedMs)
                        pin buf (fun p -> int64 (App.BrowserWasm.copyNativeToTypedArray (int32 view) p 8))
                    else
                        let elapsedUs = int64 (elapsedMs * 1000.0)
                        min 268435455L (max 0L elapsedUs)
                | 16L when count >= 1L && count <= 65536L ->
                    let raw = Array.zeroCreate<byte> (int count)
                    let copied = pin raw (fun p -> App.BrowserWasm.copyTypedArrayToNative (int32 view) p raw.Length)
                    if copied <> raw.Length then -1L
                    else
                        let levelByte = raw.[0]
                        let isWarnOrError = levelByte = 2uy || levelByte = 3uy
                        if isWarnOrError || Environment.GetEnvironmentVariable("BROWSER_PAGE_CONSOLE") = "1" then
                            let text =
                                if raw.Length > 1 then Text.Encoding.UTF8.GetString(raw, 1, raw.Length - 1)
                                else ""
                            let msg = encode (fun w -> w.Byte 12; w.Byte (int levelByte); W.writeString w text)
                            let forwarded =
                                if shmChannel.IsSome then
                                    match Js.Program.withoutExecutionBudget (fun () -> callParentNative msg) with
                                    | Ok _ -> true
                                    | Error _ -> false
                                else
                                    not closed && publish msg = 1L
                            if not forwarded then
                                eprintfn "[worker-console] %s: %s" (consoleLevelName levelByte) text
                        1L
                | 17L when count = 8L ->
                    let buf = Array.zeroCreate<byte> 8
                    Rbt.Stdlib.BitConverter.WriteInt64LittleEndian(buf, 0, System.BitConverter.DoubleToInt64Bits workerTimeOriginMs)
                    pin buf (fun p -> int64 (App.BrowserWasm.copyNativeToTypedArray (int32 view) p 8))
                | _ -> 0L
            with :? IOException -> closed <- true; 0L
        registerManagedHostBuiltin jit "browser_worker_io" [ HostArg.Smi; HostArg.Raw; HostArg.Smi ] HostResult.Smi (DomTernaryDelegate command)
        let dispatch = dispatchEntry jit
        // Only enforce a worker execution timeout when explicitly requested: Emscripten
        // pthreads legitimately block inside worker-event on Atomics.wait / loops.
        match Int32.TryParse(Environment.GetEnvironmentVariable("JS_BASELINE_EXEC_TIMEOUT_MS")) with
        | true, ms when ms > 0 -> Js.Program.enableExecutionBudget()
        | _ -> ()
        let execute label entry =
            let budget = Js.Program.beginBaselineExecutionTimeout label
            try runWithHeapNamedWithoutCheckpoint label entry
            finally Js.Program.endBaselineExecutionTimeout budget
        Js.Compile.Compile.registerClassicScriptSourceProvider jit takeWorkerImportScript
            (fun src -> Js.Program.withoutExecutionBudget (fun () -> Js.Program.compilePageScriptForNativeExecution jit src))
            (fun () -> Js.Program.beginBaselineExecutionTimeout "worker-import-script")
            Js.Program.endBaselineExecutionTimeout
        let install = compileWithBuiltinAccess true jit Browser.EmbeddedScripts.dedicatedWorker
        App.BrowserWasm.install jit
        Js.Program.runPageScriptForEffects Browser.EmbeddedScripts.textCoding
        send MessageKind.Response 1L [||]
        let first, initFds = receiveWithFds MessageKind.Request 2L
        if OperatingSystem.IsLinux() && initFds.Length = 2 then
            let ch =
                try ShmRingChannel.Attach(initFds.[0], initFds.[1], true)
                with _ ->
                    closeFds initFds
                    reraise()
            shmChannel <- Some ch
        elif initFds.Length > 0 then
            closeFds initFds
            invalidOp "Unexpected fd count on worker initialization"
        use _releaseChannel =
            { new IDisposable with
                member _.Dispose() =
                    shmChannel |> Option.iter (fun ch -> ch.Close())
                    shmChannel <- None }
        match shmChannel with
        | Some ch ->
            // Complete the handshake immediately so the parent's CallWithFdsAsync doesn't stay
            // pending across the worker's lifetime, and demux native responses while watching EOF.
            send MessageKind.Response 2L [||]
            let watcher = Thread(ThreadStart(fun () ->
                try
                    let mutable alive = true
                    while alive do
                        match connection.Receive() with
                        | None -> alive <- false
                        | Some msg ->
                            match pendingNative.TryRemove(msg.RequestId) with
                            | true, tcs ->
                                if msg.Kind = MessageKind.NativeResponse then
                                    tcs.TrySetResult(Ok msg.Payload) |> ignore
                                else
                                    let err =
                                        if msg.Payload.Length > 0 then Text.Encoding.UTF8.GetString(msg.Payload)
                                        else "Worker host request failed"
                                    tcs.TrySetResult(Error err) |> ignore
                            | false, _ -> ()
                with _ -> ()
                closed <- true
                failPendingNative "Worker parent connection closed"
                ch.Close()), IsBackground = true, Name = "worker-parent-watch")
            watcher.Start()
        | None -> ()
        let headerReader = Protocol.reader first
        let sourceLength = W.readInt headerReader
        if sourceLength < 0 || sourceLength > maxBytes || sourceLength > first.Length - 4 then
            invalidOp "Invalid worker source length"
        try
            W.readString headerReader |> ignore
            workerBaseUrl <- W.readString headerReader
        with _ -> ()
        let offset = first.Length - sourceLength
        let isModule = offset > 4 && first.[offset - 1] <> 0uy
        let metaEnd = if offset > 4 then offset - 1 else offset
        incoming <- ArraySegment<byte>(first, 4, metaEnd - 4)
        size <- incoming.Count
        let source = Text.Encoding.UTF8.GetString(first, offset, sourceLength).TrimStart('\uFEFF')
        let listener = execute "worker-install" install
        incoming <- ArraySegment<byte>.Empty
        let exceptionSlot = int Ctx.ContextOffsets.ExceptionValue
        if Ctx.readCtx64 exceptionSlot <> 0L || not (Js.Value.Tagged.isFunction (int32 listener)) then
            invalidOp "Worker installation failed"
        Js.Runtime.Roots.withRoots [| listener |] (fun rooted ->
            let deliver error =
                Ctx.writeCtx64 (int Ctx.ContextOffsets.RuntimeScratchRoot0) (rooted 0)
                Ctx.writeCtx64 (int Ctx.ContextOffsets.RuntimeScratchRoot1) error
                try
                    execute "worker-event" dispatch |> ignore
                    if Ctx.readCtx64 exceptionSlot <> 0L then invalidOp "Worker dispatch failed"
                finally
                    Ctx.writeCtx64 (int Ctx.ContextOffsets.RuntimeScratchRoot0) 0L
                    Ctx.writeCtx64 (int Ctx.ContextOffsets.RuntimeScratchRoot1) 0L
            let undefined = int64 Js.Value.Tagged.jsUndefined
            let reply id = send MessageKind.Response id (encode (fun w -> W.writeInt w (if closed then -2 else delay)))
            let program =
                if not isModule then
                    try Ok (Js.Program.compilePageScriptForNativeExecution jit source)
                    with ex ->
                        eprintfn "[dedicated-worker] script compilation: %s" ex.Message
                        Error ex.Message
                else
                    try
                        Js.Program.withoutExecutionBudget (fun () ->
                            let resolveSpecifier (baseUrl: string) (spec: string) =
                                match Url.parse spec (Url.parse baseUrl None) with
                                | Some u -> Url.href u
                                | None -> failwithf "Failed to resolve module specifier '%s'" spec
                            let fetchModule (modUrl: string) =
                                let req = encode (fun w -> w.Byte 10; W.writeString w workerBaseUrl; W.writeString w modUrl)
                                match callParentNative req with
                                | Error msg -> failwith msg
                                | Ok resp ->
                                    let mr = Protocol.reader resp
                                    if mr.Byte () <> 1 then
                                        let msg = W.readString mr
                                        Protocol.finish mr
                                        failwith msg
                                    let bytes = W.readBytes mr (mr.Remaining ())
                                    Protocol.finish mr
                                    Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')
                            let graph = Js.Compile.ModuleLoader.resolveModulesFromUrl resolveSpecifier workerBaseUrl workerBaseUrl source fetchModule
                            Ok (Js.Program.compileModuleGraphEntryForNativeExecution jit false graph))
                    with ex ->
                        eprintfn "[dedicated-worker] module compilation: %s" ex.Message
                        Error ex.Message
            match program with
            | Error detail ->
                let full =
                    if String.IsNullOrEmpty detail then "SyntaxError: Invalid worker script"
                    else "SyntaxError: Invalid worker script: " + detail
                let msg = if full.Length > 4096 then full.Substring(0, 4096) else full
                publish (encode (fun w -> w.Byte 2; W.writeString w msg)) |> ignore
                closed <- true
            | Ok address ->
                let entry = Marshal.GetDelegateForFunctionPointer<CompiledFuncWithHeap>(address)
                execute "worker-script" entry |> ignore
                let error = Ctx.readCtx64 exceptionSlot
                if error <> 0L then
                    size <- -1
                    deliver error
                elif not closed then
                    // The script's first microtask checkpoint, before any messages.
                    size <- -2
                    deliver undefined
            match shmChannel with
            | Some ch ->
                try
                    while not closed do
                        match ch.Read(delay) with
                        | Some struct (kind, payload, fds) ->
                            if kind = 1uy then
                                incoming <- ArraySegment<byte>(payload)
                                size <- payload.Length
                                clearIncomingFds ()
                                incomingFds <- fds
                                try deliver undefined
                                finally
                                    incoming <- ArraySegment<byte>.Empty
                                    clearIncomingFds ()
                            else
                                closeFds fds
                                if kind = 3uy then closed <- true
                        | None ->
                            if ch.IsClosed then
                                closed <- true
                            else
                                incoming <- ArraySegment<byte>.Empty
                                size <- 0
                                deliver undefined
                    if not ch.IsClosed then
                        ch.Write(3uy, ReadOnlySpan<byte>.Empty, [||], 500) |> ignore
                finally
                    clearIncomingFds ()
                    clearOutgoingFds ()
            | None ->
                reply 2L
                let mutable id = 3L
                while not closed do
                    incoming <- ArraySegment<byte>(receive MessageKind.Request id)
                    size <- incoming.Count
                    deliver undefined
                    incoming <- ArraySegment<byte>.Empty
                    reply id
                    id <- id + 1L)
        0
    with ex ->
        eprintfn "[dedicated-worker] %s" ex.Message
        1

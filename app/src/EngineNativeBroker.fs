/// Parent-owned native resources for one isolated document.
module App.EngineNativeBroker

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open App.EngineNativeProtocol

module W = Browser.VmWire

/// Sparse capacity for lazily allocated `memfd` SharedCanvasShm (matches CanvasRaster 16M px).
[<Literal>]
let CanvasShmSparseCapacity = 64 * 1024 * 1024

let private failResponse message = { Status = 0; Segments = []; ContentType = None; Error = message }

let private responseWithCapacity (initialCapacity: int) (write: W.Writer -> unit) =
    let w, doneWriting = writerWithCapacity initialCapacity
    w.Byte Version
    w.Byte 0
    write w
    doneWriting()

let private response (write: W.Writer -> unit) =
    responseWithCapacity 256 write

let private readRequestSlice (sr: SliceReader) : Browser.HttpFetch.HttpRequest =
    let r = sr.Reader
    let url = W.readString r
    let methodName = W.readString r
    let count = W.readInt r
    if count < 0 || count > 4096 || count > sr.Remaining / 8 then failwith "Invalid HTTP header count"
    let headers = [for _ in 1 .. count -> W.readString r, W.readString r]
    let body =
        match r.Byte() with
        | 0 -> None
        | 1 -> Some (Browser.HttpFetch.TextRequestBody(W.readString r))
        | 2 -> Some (Browser.HttpFetch.SegmentedRequestBody(sr.ReadSegmentSlices()))
        | _ -> failwith "Invalid HTTP body tag"
    { Url = url; Method = methodName; Headers = headers; Body = body }

type private PendingCompletion = {
    Completion: Completion
    Lease: Browser.HttpFetch.SegmentLease option
}

let private disposeLease (lease: Browser.HttpFetch.SegmentLease option) =
    match lease with
    | Some l -> l.Release()
    | None -> ()

type Session(inputs: App.EngineVmInputs.ReplayInputs option, ?onReady: unit -> unit,
             ?documentUrl: string, ?sessionStorage: App.IndexedDbHost.SessionStorage) =
    let gate = obj()
    let operationGate = obj()
    let mutable activeDocumentUrl = documentUrl
    let mutable cancellation = new CancellationTokenSource()
    let mutable media = new App.DocumentMediaServices.Session()
    let createHost () =
        let owner = new App.EngineVmHost.Session(media, ?inputs = inputs, ?onReady = onReady, ?documentUrl = activeDocumentUrl, cancellationToken = cancellation.Token, maxResourceFetches = 256, maxResourceBytes = int64 (MaxPayload - 4096))
        sessionStorage |> Option.iter (App.IndexedDbHost.bindSessionStorage owner)
        owner
    let mutable host = createHost ()
    let mutable sockets = new App.DocumentSocketServices.Session(?onReady = onReady)
    let mutable rtc = new Platform.WebRtcManager.Session(?onReady = onReady)
    let mutable sharedCanvas : App.EngineProcessTransport.SharedCanvasShm option = None
    let mutable sharedDisplayList : App.EngineProcessTransport.SharedDisplayListShm.Channel option = None
    let mutable lazyCanvasFd = -1
    let mutable lazyCanvasPtr = 0n
    let mutable lazyCanvasCapacity = 0
    let mutable canvasShmProvider : (int -> (App.EngineProcessTransport.SharedCanvasShm * int) option) option = None
    let fetches = Dictionary<int, Task<FetchResponse * Browser.HttpFetch.SegmentLease option>>()
    let completed = Queue<PendingCompletion>()
    let maxOutstanding = 256
    let mutable disposed = 0
    let mutable completedBytes = 0L
    let mutable worldGeneration = 0

    let disposeLazyCanvas () =
        let fd, ptr, cap = lazyCanvasFd, lazyCanvasPtr, lazyCanvasCapacity
        lazyCanvasFd <- -1
        lazyCanvasPtr <- 0n
        lazyCanvasCapacity <- 0
        if ptr <> 0n then try Js.Asm.LinuxIpc.munmapShared ptr (int64 cap) with _ -> ()
        if fd >= 0 then try Js.Asm.LinuxIpc.closeFd fd with _ -> ()

    let clearCompletedLocked () =
        while completed.Count > 0 do
            disposeLease (completed.Dequeue().Lease)
        completedBytes <- 0L

    let ensureLazyCanvasShm (_requestedBytes: int) : int =
        match sharedCanvas with
        | Some s -> s.Capacity
        | None when lazyCanvasFd >= 0 && lazyCanvasPtr <> 0n ->
            let dup = try Js.Asm.LinuxIpc.dupFd lazyCanvasFd with _ -> -1
            if dup >= 0 then App.EngineProcessSupervisor.attachOutgoingFds [| dup |]
            lazyCanvasCapacity
        | None ->
            match canvasShmProvider with
            | Some provider ->
                match provider CanvasShmSparseCapacity with
                | Some (s, dupFd) ->
                    if s.AddRef() then
                        sharedCanvas <- Some s
                        host.SetSharedCanvas(s.BasePtr, s.Capacity)
                        if dupFd >= 0 then App.EngineProcessSupervisor.attachOutgoingFds [| dupFd |]
                        s.Capacity
                    else
                        if dupFd >= 0 then Js.Asm.LinuxIpc.closeFd dupFd
                        0
                | None -> 0
            | None ->
                if OperatingSystem.IsLinux() then
                    let mutable fd = -1
                    let mutable ptr = 0n
                    try
                        fd <- Js.Asm.LinuxIpc.createMemfd "browser-canvas" (int64 CanvasShmSparseCapacity)
                        ptr <- Js.Asm.LinuxIpc.mmapShared fd (int64 CanvasShmSparseCapacity) 0L
                        lazyCanvasFd <- fd
                        lazyCanvasPtr <- ptr
                        lazyCanvasCapacity <- CanvasShmSparseCapacity
                        host.SetSharedCanvas(ptr, CanvasShmSparseCapacity)
                        let dup = Js.Asm.LinuxIpc.dupFd fd
                        if dup >= 0 then App.EngineProcessSupervisor.attachOutgoingFds [| dup |]
                        CanvasShmSparseCapacity
                    with _ ->
                        if ptr <> 0n then try Js.Asm.LinuxIpc.munmapShared ptr (int64 CanvasShmSparseCapacity) with _ -> ()
                        if fd >= 0 then try Js.Asm.LinuxIpc.closeFd fd with _ -> ()
                        lazyCanvasFd <- -1
                        lazyCanvasPtr <- 0n
                        lazyCanvasCapacity <- 0
                        0
                else 0

    let ensureLazyDisplayListShm (requestedStride: int) : int =
        if not (OperatingSystem.IsLinux()) || Environment.GetEnvironmentVariable("BROWSER_DL_SHM") <> "1" then 0
        else
            let stride =
                if requestedStride <= 0 then App.EngineProcessTransport.SharedDisplayListShm.DefaultSlotStride
                else min App.EngineProcessTransport.SharedDisplayListShm.MaxSlotBytes ((requestedStride + 4095) &&& ~~~4095)
            match sharedDisplayList with
            | Some ch when ch.SlotStride >= stride ->
                let dup = ch.DupFd()
                if dup >= 0 then
                    App.EngineProcessSupervisor.attachOutgoingFds [| dup |]
                    ch.SlotStride
                else 0
            | Some _ -> 0
            | None ->
                match App.EngineProcessTransport.SharedDisplayListShm.Channel.Create(stride) with
                | Some ch ->
                    let dup = ch.DupFd()
                    if dup >= 0 then
                        sharedDisplayList <- Some ch
                        App.EngineProcessSupervisor.attachOutgoingFds [| dup |]
                        ch.SlotStride
                    else
                        (ch :> IDisposable).Dispose()
                        0
                | None -> 0

    let notify() =
        match onReady with
        | Some callback -> try callback() with _ -> ()
        | None -> ()

    let checkOpen() = if Threading.Volatile.Read(&disposed) <> 0 then raise (ObjectDisposedException("EngineNativeBroker.Session"))

    let registerFetch id baseUrl request =
        lock gate (fun () ->
            checkOpen()
            if id <= 0 || fetches.ContainsKey id || fetches.Count + completed.Count >= maxOutstanding then
                failwith "Native fetch registration limit or duplicate ID"
            let generation = worldGeneration
            let token = cancellation.Token
            let pending : Task<FetchResponse * Browser.HttpFetch.SegmentLease option> =
                match inputs with
                | Some replay ->
                    let source = replay.Request(App.EngineVmInputs.Fetch(baseUrl, request))
                    task {
                        let! result = source
                        return { Status = result.Status; Segments = [ ArraySegment<byte>(result.Bytes) ]; ContentType = result.ContentType; Error = "" }, None
                    }
                | None ->
                    Task.Run<FetchResponse * Browser.HttpFetch.SegmentLease option>(fun () ->
                        try
                            let status, lease, contentType =
                                Browser.HttpFetch.fetchByteSegmentsPooledWithRequest (Some baseUrl) request token
                            { Status = status; Segments = lease.Segments; ContentType = contentType; Error = "" }, Some lease
                        with ex -> failResponse ex.Message, None)
            fetches.Add(id, pending)
            pending.ContinueWith(Action<Task<FetchResponse * Browser.HttpFetch.SegmentLease option>>(fun finished ->
                let mutable orphanLease : Browser.HttpFetch.SegmentLease option = None
                let ready =
                    lock gate (fun () ->
                        if disposed <> 0 || generation <> worldGeneration || not (fetches.Remove id) then
                            if finished.IsCompletedSuccessfully then orphanLease <- snd finished.Result
                            false
                        else
                            let result, lease =
                                if finished.IsCanceled then failResponse "Request cancelled", None
                                elif finished.IsFaulted then
                                    let error = if isNull finished.Exception.InnerException then finished.Exception.Message else finished.Exception.InnerException.Message
                                    failResponse error, None
                                else finished.Result
                            let bodySize = result.Segments |> List.sumBy (fun segment -> int64 segment.Count)
                            let result, lease, bodySize =
                                if bodySize > int64 (MaxPayload - 4096) || bodySize > int64 (MaxPayload - 4096) - completedBytes then
                                    orphanLease <- lease
                                    failResponse "Native fetch completion byte budget exceeded", None, 0L
                                else result, lease, bodySize
                            completedBytes <- completedBytes + bodySize
                            completed.Enqueue({ Completion = { Id = id; Response = result }; Lease = lease })
                            true)
                disposeLease orphanLease
                if ready then notify()), TaskContinuationOptions.ExecuteSynchronously) |> ignore)

    /// Update the URL passed to future `EngineVmHost.Session` instances created by `ResetWorld` (op 11).
    member _.SetDocumentUrl(url: string) =
        lock operationGate (fun () ->
            checkOpen()
            activeDocumentUrl <- Some url)

    /// Optional external factory for broker op 12 lazy `memfd` SharedCanvasShm allocation.
    /// Returns `Some (shm, dupFdToSend)` when allocated via `EngineProcessTransport.SharedCanvasShm`.
    member _.SetCanvasShmProvider(provider: (int -> (App.EngineProcessTransport.SharedCanvasShm * int) option) option) =
        lock operationGate (fun () ->
            checkOpen()
            canvasShmProvider <- provider)

    member _.AttachSharedCanvas(shm: App.EngineProcessTransport.SharedCanvasShm option) =
        lock operationGate (fun () ->
            checkOpen()
            host.SetSharedCanvas(0n, 0)
            sharedCanvas |> Option.iter (fun prev -> (prev :> IDisposable).Dispose())
            sharedCanvas <- None
            match shm with
            | Some s when s.AddRef() ->
                disposeLazyCanvas ()
                sharedCanvas <- Some s
                host.SetSharedCanvas(s.BasePtr, s.Capacity)
            | _ ->
                if lazyCanvasPtr <> 0n && lazyCanvasCapacity > 0 then
                    host.SetSharedCanvas(lazyCanvasPtr, lazyCanvasCapacity))
    member _.SharedDisplayList : App.EngineProcessTransport.SharedDisplayListShm.Channel option = sharedDisplayList
    member _.ResolveImage(handle: int) = host.ResolveImage(handle)
    member _.HasVideoFrame = host.HasVideoFrame
    member _.HasPendingWork =
        lock gate (fun () ->
            disposed = 0 && (completed.Count > 0 || sockets.TryPeekEvent().IsSome || rtc.HasPendingEvents
                             || host.HasReadyScriptFetches || host.HasReadyWebFonts || host.HasReadyMedia
                             || host.HasDirtyWebRtcFrames || host.HasWorkerEvents))

    member _.HandleAsync(payload: byte[], cancellationToken: CancellationToken) : Task<byte[]> =
        try
            cancellationToken.ThrowIfCancellationRequested()
            let sr = readerSliceFrom payload
            let r = sr.Reader
            if r.Byte() <> Version then failwith "Unsupported native message version"
            let operation = r.Byte()
            let result =
                lock operationGate (fun () ->
                    checkOpen()
                    let result =
                        match operation with
                        | 1 ->
                            let query = sr.ReadByteSlice()
                            let queryResult = App.EngineVmHost.executeQuerySlice host query
                            let bodyWireSize = queryResult.Body |> Option.map segmentsWireSize |> Option.defaultValue 0L
                            let est = min (int64 MaxPayload) (16L + int64 queryResult.Payload.Length + bodyWireSize)
                            responseWithCapacity (int est) (fun w ->
                                writeBytes w queryResult.Payload
                                W.writeBool w queryResult.Body.IsSome
                                queryResult.Body |> Option.iter (writeSegments w))
                        | 2 ->
                            let url = W.readString r
                            let bytes =
                                match inputs with
                                | Some replay ->
                                    let response = replay.ReadResource url
                                    if response.Status < 200 || response.Status >= 300 then failwithf "HTTP %d for %s" response.Status url
                                    response.Bytes
                                | None ->
                                    let bytes, _, _ = Browser.NetworkService.fetchBytesWithContentTypeAndEffectiveUrl url cancellation.Token
                                    bytes
                            let est = min (int64 MaxPayload) (16L + int64 bytes.Length)
                            responseWithCapacity (int est) (fun w -> writeBytes w bytes)
                        | 3 ->
                            let id = W.readInt r
                            let baseUrl = W.readString r
                            let request = readRequestSlice sr
                            sr.Finish() // Registration ack is ordered after replay Request registration.
                            registerFetch id baseUrl request
                            response ignore
                        | 4 ->
                            let entries = ResizeArray<Completion>()
                            let events = ResizeArray<NativeEvent>()
                            // Bound each poll independently; failure to encode a single
                            // oversized event consumes it and reports a transport error.
                            let next = lock gate (fun () -> if completed.Count = 0 then None else Some(completed.Peek()))
                            match next with
                            | Some entry -> entries.Add entry.Completion
                            | None ->
                                match sockets.TryPeekEvent() with
                                | Some(id, kind) -> events.Add(Socket(id, kind))
                                | None ->
                                    match rtc.TryPeekEvent() with
                                    | Some(id, kind) -> events.Add(Rtc(id, kind))
                                    | None -> ()
                            let pollPayload = { Fetches = List.ofSeq entries; Events = List.ofSeq events }
                            let est = min (int64 MaxPayload) (16L + pollWireSize pollPayload)
                            let mutable overflow = false
                            let bytes =
                                try responseWithCapacity (int est) (fun w -> writePoll w pollPayload)
                                with ex ->
                                    overflow <- true
                                    if entries.Count > 0 then
                                        let reason = if String.IsNullOrWhiteSpace ex.Message then "Native fetch completion exceeds 128 MiB" else ex.Message
                                        response (fun w ->
                                            writePoll w {
                                                Fetches = [{ Id = entries.[0].Id; Response = failResponse reason }]
                                                Events = [] })
                                    elif events.Count > 0 then
                                        let replacement =
                                            match events.[0] with
                                            | Socket(id, _) -> Socket(id, App.DocumentSocketServices.Error "Native socket event exceeds 128 MiB")
                                            | Rtc(id, _) -> Rtc(id, Platform.WebRtcManager.RtcError "Native RTC event exceeds 128 MiB")
                                        response (fun w -> writePoll w { Fetches = []; Events = [replacement] })
                                    else failwith "Native empty poll cannot be serialized"
                            if entries.Count > 0 then
                                let removed =
                                    lock gate (fun () ->
                                        let item = completed.Dequeue()
                                        completedBytes <- completedBytes - (item.Completion.Response.Segments |> List.sumBy (fun segment -> int64 segment.Count))
                                        item)
                                // Return pooled HTTP slabs strictly after `writePoll` finishes reading them.
                                disposeLease removed.Lease
                            elif events.Count > 0 then
                                match events.[0] with
                                | Socket(id, _) ->
                                    sockets.TakeEvent() |> ignore
                                    if overflow then sockets.Close(id, 1009) |> ignore
                                | Rtc _ -> rtc.TakeEvent() |> ignore
                            bytes
                        | 5 ->
                            let id, url = W.readInt r, W.readString r
                            let count = W.readInt r
                            if count < 0 || count > 64 || count > r.Remaining() / 4 then failwith "Invalid socket protocol count"
                            let protocols = [for _ in 1 .. count -> W.readString r]
                            let accepted = sockets.Connect(id, url, protocols)
                            response (fun w -> W.writeBool w accepted)
                        | 6 ->
                            let id, opcode, bytes = W.readInt r, W.readInt r, readBytes r
                            let accepted = sockets.Send(id, opcode, bytes)
                            response (fun w -> W.writeBool w accepted)
                        | 7 ->
                            let accepted = sockets.Close(W.readInt r, W.readInt r)
                            response (fun w -> W.writeBool w accepted)
                        | 8 ->
                            let op = r.Byte()
                            let result =
                                match op with
                                | 1 -> let count = W.readInt r in
                                       if count < 0 || count > 64 || count > r.Remaining() / 4 then failwith "Invalid ICE server count"
                                       Choice1Of2(rtc.CreatePeerConnection([for _ in 1 .. count -> W.readString r]))
                                | 2 -> Choice2Of2(rtc.CreateOffer(W.readInt r))
                                | 3 -> Choice2Of2(rtc.CreateAnswer(W.readInt r))
                                | 4 -> rtc.SetLocalDescription(W.readInt r, W.readString r, W.readString r); Choice1Of2 1
                                | 5 -> rtc.SetRemoteDescription(W.readInt r, W.readString r, W.readString r); Choice1Of2 1
                                | 6 -> rtc.AddIceCandidate(W.readInt r, W.readString r, W.readString r); Choice1Of2 1
                                | 7 -> rtc.ClosePeerConnection(W.readInt r); Choice1Of2 1
                                | 8 -> rtc.EnableMedia(W.readInt r); Choice1Of2 1
                                | 9 -> Choice1Of2(rtc.CreateDataChannel(W.readInt r, W.readString r))
                                | 10 -> rtc.SendDataChannelMessage(W.readInt r, W.readInt r, W.readString r); Choice1Of2 1
                                | 11 -> Choice2Of2(rtc.HandleRpc(W.readInt r, W.readString r, W.readString r))
                                | _ -> failwith "Invalid RTC operation"
                            response (fun w -> match result with Choice1Of2 n -> w.Byte 1; W.writeInt w n | Choice2Of2 text -> w.Byte 2; W.writeString w text)
                        | 9 ->
                            let op = r.Byte()
                            let id =
                                match op with
                                | 1 -> media.Create()
                                | 2 -> media.Append(W.readInt r, sr.ReadSegmentSlices())
                                | 3 -> if media.End(W.readInt r) then 1 else 0
                                | _ -> failwith "Invalid media operation"
                            response (fun w -> W.writeInt w id)
                        | 10 ->
                            let previous = sockets
                            sockets <- new App.DocumentSocketServices.Session(?onReady = onReady)
                            (previous :> IDisposable).Dispose()
                            response ignore
                        | 11 ->
                            // JS document replacement drops all previous native leases.
                            // Old HTTP jobs keep their old token and cannot publish into
                            // the replacement world's completion queue.
                            let oldCancellation, oldMedia, oldHost, oldSockets, oldRtc =
                                cancellation, media, host, sockets, rtc
                            lock gate (fun () ->
                                worldGeneration <- worldGeneration + 1
                                fetches.Clear()
                                clearCompletedLocked ())
                            let canceled = oldCancellation.CancelAsync()
                            (oldSockets :> IDisposable).Dispose()
                            oldRtc.Dispose()
                            (oldHost :> IDisposable).Dispose()
                            (oldMedia :> IDisposable).Dispose()
                            canceled.ContinueWith(Action<Task>(fun _ -> oldCancellation.Dispose())) |> ignore
                            cancellation <- new CancellationTokenSource()
                            media <- new App.DocumentMediaServices.Session()
                            host <- createHost ()
                            match sharedCanvas with
                            | Some s -> host.SetSharedCanvas(s.BasePtr, s.Capacity)
                            | None when lazyCanvasPtr <> 0n && lazyCanvasCapacity > 0 ->
                                host.SetSharedCanvas(lazyCanvasPtr, lazyCanvasCapacity)
                            | None -> ()
                            sockets <- new App.DocumentSocketServices.Session(?onReady = onReady)
                            rtc <- new Platform.WebRtcManager.Session(?onReady = onReady)
                            response ignore
                        | 12 ->
                            // Lazy sparse 64 MiB `memfd` SharedCanvasShm allocation (shared ABI op 12).
                            // Request:  [Version: u8][12: u8][requestedBytes: i32 LE]
                            // Response: [Version: u8][0: u8][capacity: i32 LE] + optional SCM_RIGHTS fd.
                            let requestedBytes = W.readInt r
                            let capacity = ensureLazyCanvasShm requestedBytes
                            response (fun w -> W.writeInt w capacity)
                        | 13 ->
                            // Lazy double-buffered `memfd` SharedDisplayListShm allocation (broker op 13).
                            // Request:  [Version: u8][13: u8][requestedSlotStride: i32 LE]
                            // Response: [Version: u8][0: u8][actualSlotStride: i32 LE] + optional SCM_RIGHTS fd.
                            let requestedStride = W.readInt r
                            let actualStride = ensureLazyDisplayListShm requestedStride
                            response (fun w -> W.writeInt w actualStride)
                        | _ -> failwith "Unknown native operation"
                    sr.Finish()
                    result)
            Task.FromResult result
        with ex -> Task.FromException<byte[]>(ex)

    interface IDisposable with
        member _.Dispose() =
            if Threading.Interlocked.Exchange(&disposed, 1) = 0 then
                cancellation.CancelAsync() |> ignore
                // A native query may be blocked. Invalidate immediately, then
                // release owners off the UI thread once that call unwinds.
                ThreadPool.QueueUserWorkItem(WaitCallback(fun _ ->
                    try
                        lock operationGate (fun () ->
                            let canceled = cancellation.CancelAsync()
                            lock gate (fun () ->
                                fetches.Clear()
                                clearCompletedLocked ())
                            (sockets :> IDisposable).Dispose()
                            rtc.Dispose()
                            host.SetSharedCanvas(0n, 0)
                            sharedCanvas |> Option.iter (fun s -> (s :> IDisposable).Dispose())
                            sharedCanvas <- None
                            sharedDisplayList |> Option.iter (fun ch -> (ch :> IDisposable).Dispose())
                            sharedDisplayList <- None
                            disposeLazyCanvas ()
                            (host :> IDisposable).Dispose()
                            (media :> IDisposable).Dispose()
                            try canceled.GetAwaiter().GetResult() with _ -> ()
                            cancellation.Dispose())
                    with ex -> eprintfn "[native-broker] cleanup failed: %s" ex.Message)) |> ignore

/// Parent-owned native resources for one isolated document.
module App.EngineNativeBroker

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open App.EngineNativeProtocol

module W = Browser.VmWire

let private failResponse message = { Status = 0; Segments = []; ContentType = None; Error = message }

let private response (write: W.Writer -> unit) =
    let w, doneWriting = writer()
    w.Byte Version
    w.Byte 0
    write w
    doneWriting()

let private readRequest (r: W.Reader) : Browser.HttpFetch.HttpRequest =
    let url = W.readString r
    let methodName = W.readString r
    let count = W.readInt r
    if count < 0 || count > 4096 || count > r.Remaining() / 8 then failwith "Invalid HTTP header count"
    let headers = [for _ in 1 .. count -> W.readString r, W.readString r]
    let body =
        match r.Byte() with
        | 0 -> None
        | 1 -> Some (Browser.HttpFetch.TextRequestBody(W.readString r))
        | 2 -> Some (Browser.HttpFetch.SegmentedRequestBody(readSegments r))
        | _ -> failwith "Invalid HTTP body tag"
    { Url = url; Method = methodName; Headers = headers; Body = body }

type Session(inputs: App.EngineVmInputs.ReplayInputs option, ?onReady: unit -> unit,
             ?documentUrl: string, ?sessionStorage: App.IndexedDbHost.SessionStorage) =
    let gate = obj()
    let operationGate = obj()
    let mutable cancellation = new CancellationTokenSource()
    let mutable media = new App.DocumentMediaServices.Session()
    let createHost () =
        let owner = new App.EngineVmHost.Session(media, ?inputs = inputs, ?onReady = onReady, ?documentUrl = documentUrl, cancellationToken = cancellation.Token, maxResourceFetches = 256, maxResourceBytes = int64 (MaxPayload - 4096))
        sessionStorage |> Option.iter (App.IndexedDbHost.bindSessionStorage owner)
        owner
    let mutable host = createHost ()
    let mutable sockets = new App.DocumentSocketServices.Session(?onReady = onReady)
    let mutable rtc = new Platform.WebRtcManager.Session(?onReady = onReady)
    let mutable sharedCanvas : App.EngineProcessTransport.SharedCanvasShm option = None
    let fetches = Dictionary<int, Task<FetchResponse>>()
    let completed = Queue<Completion>()
    let maxOutstanding = 256
    let mutable disposed = 0
    let mutable completedBytes = 0L
    let mutable worldGeneration = 0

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
            let pending : Task<FetchResponse> =
                match inputs with
                | Some replay ->
                    let source = replay.Request(App.EngineVmInputs.Fetch(baseUrl, request))
                    task {
                        let! result = source
                        return { Status = result.Status; Segments = [ ArraySegment<byte>(result.Bytes) ]; ContentType = result.ContentType; Error = "" }
                    }
                | None ->
                    Task.Run<FetchResponse>(fun () ->
                        try
                            let status, segments, contentType =
                                Browser.HttpFetch.fetchByteSegmentsWithRequest (Some baseUrl) request token
                            { Status = status; Segments = segments; ContentType = contentType; Error = "" }
                        with ex -> failResponse ex.Message)
            fetches.Add(id, pending)
            pending.ContinueWith(Action<Task<FetchResponse>>(fun finished ->
                let ready =
                    lock gate (fun () ->
                        if disposed <> 0 || generation <> worldGeneration || not (fetches.Remove id) then false
                        else
                            let result =
                                if finished.IsCanceled then failResponse "Request cancelled"
                                elif finished.IsFaulted then
                                    let error = if isNull finished.Exception.InnerException then finished.Exception.Message else finished.Exception.InnerException.Message
                                    failResponse error
                                else finished.Result
                            let bodySize = result.Segments |> List.sumBy (fun segment -> int64 segment.Count)
                            let result, bodySize =
                                if bodySize > int64 (MaxPayload - 4096) || bodySize > int64 (MaxPayload - 4096) - completedBytes then
                                    failResponse "Native fetch completion byte budget exceeded", 0L
                                else result, bodySize
                            completedBytes <- completedBytes + bodySize
                            completed.Enqueue({ Id = id; Response = result })
                            true)
                if ready then notify()), TaskContinuationOptions.ExecuteSynchronously) |> ignore)

    member _.AttachSharedCanvas(shm: App.EngineProcessTransport.SharedCanvasShm option) =
        lock operationGate (fun () ->
            checkOpen()
            host.SetSharedCanvas(0n, 0)
            sharedCanvas |> Option.iter (fun prev -> (prev :> IDisposable).Dispose())
            sharedCanvas <- None
            match shm with
            | Some s when s.AddRef() ->
                sharedCanvas <- Some s
                host.SetSharedCanvas(s.BasePtr, s.Capacity)
            | _ -> ())
    member _.ResolveImage(handle: int) = host.ResolveImage(handle)
    member _.HasVideoFrame = host.HasVideoFrame
    member _.HasPendingWork =
        lock gate (fun () ->
            disposed = 0 && (completed.Count > 0 || sockets.TryPeekEvent().IsSome || rtc.HasPendingEvents
                             || host.HasReadyScriptFetches || host.HasReadyWebFonts || host.HasReadyMedia
                             || host.HasWorkerEvents))

    member _.HandleAsync(payload: byte[], cancellationToken: CancellationToken) : Task<byte[]> =
        try
            cancellationToken.ThrowIfCancellationRequested()
            let r = reader payload
            if r.Byte() <> Version then failwith "Unsupported native message version"
            let operation = r.Byte()
            let result =
                lock operationGate (fun () ->
                    checkOpen()
                    let result =
                        match operation with
                        | 1 ->
                            let query = readBytes r
                            let queryResult = App.EngineVmHost.executeQuery host query
                            response (fun w ->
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
                            response (fun w -> writeBytes w bytes)
                        | 3 ->
                            let id = W.readInt r
                            let baseUrl = W.readString r
                            let request = readRequest r
                            finish r // Registration ack is ordered after replay Request registration.
                            registerFetch id baseUrl request
                            response ignore
                        | 4 ->
                            let entries = ResizeArray<Completion>()
                            let events = ResizeArray<NativeEvent>()
                            // Bound each poll independently; failure to encode a single
                            // oversized event consumes it and reports a transport error.
                            let next = lock gate (fun () -> if completed.Count = 0 then None else Some(completed.Peek()))
                            match next with
                            | Some entry -> entries.Add entry
                            | None ->
                                match sockets.TryPeekEvent() with
                                | Some(id, kind) -> events.Add(Socket(id, kind))
                                | None ->
                                    match rtc.TryPeekEvent() with
                                    | Some(id, kind) -> events.Add(Rtc(id, kind))
                                    | None -> ()
                            let mutable overflow = false
                            let bytes =
                                try response (fun w -> writePoll w { Fetches = List.ofSeq entries; Events = List.ofSeq events })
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
                                lock gate (fun () ->
                                    let removed = completed.Dequeue()
                                    completedBytes <- completedBytes - (removed.Response.Segments |> List.sumBy (fun segment -> int64 segment.Count)))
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
                                | 2 -> media.Append(W.readInt r, readSegments r)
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
                                completed.Clear()
                                completedBytes <- 0L)
                            let canceled = oldCancellation.CancelAsync()
                            (oldSockets :> IDisposable).Dispose()
                            oldRtc.Dispose()
                            (oldHost :> IDisposable).Dispose()
                            (oldMedia :> IDisposable).Dispose()
                            canceled.ContinueWith(Action<Task>(fun _ -> oldCancellation.Dispose())) |> ignore
                            cancellation <- new CancellationTokenSource()
                            media <- new App.DocumentMediaServices.Session()
                            host <- createHost ()
                            sharedCanvas |> Option.iter (fun s -> host.SetSharedCanvas(s.BasePtr, s.Capacity))
                            sockets <- new App.DocumentSocketServices.Session(?onReady = onReady)
                            rtc <- new Platform.WebRtcManager.Session(?onReady = onReady)
                            response ignore
                        | _ -> failwith "Unknown native operation"
                    finish r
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
                                completed.Clear()
                                completedBytes <- 0L)
                            (sockets :> IDisposable).Dispose()
                            rtc.Dispose()
                            host.SetSharedCanvas(0n, 0)
                            sharedCanvas |> Option.iter (fun s -> (s :> IDisposable).Dispose())
                            sharedCanvas <- None
                            (host :> IDisposable).Dispose()
                            (media :> IDisposable).Dispose()
                            try canceled.GetAwaiter().GetResult() with _ -> ()
                            cancellation.Dispose())
                    with ex -> eprintfn "[native-broker] cleanup failed: %s" ex.Message)) |> ignore

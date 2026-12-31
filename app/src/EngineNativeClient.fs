/// Child-side typed native services; all buffers and event dispatch remain local.
module App.EngineNativeClient

open System
open System.Collections.Generic
open System.Threading.Tasks
open App.EngineNativeProtocol

module W = Browser.VmWire

type Session(invoke: byte[] -> byte[]) =
    let gate = obj()
    let fetches = Dictionary<int, TaskCompletionSource<FetchResponse>>()
    let fetchLogIds = Dictionary<int, int>()
    let socketEvents = Queue<int * App.DocumentSocketServices.Event>()
    let rtcEvents = Queue<int * Platform.WebRtcManager.RtcEventKind>()
    let mutable disposed = false
    let mutable nextRemoteFetchId = 0
    /// A socket or peer connection was opened in this world: the parent may have events for it.
    let mutable eventSources = false

    let callWithCapacity initialCapacity operation writePayload readResult =
        if disposed then raise (ObjectDisposedException("EngineNativeClient.Session"))
        let w, doneWriting = writerWithCapacity initialCapacity
        w.Byte Version
        w.Byte operation
        writePayload w
        let bytes = invoke(doneWriting())
        let sr = readerSliceFrom bytes
        let r = sr.Reader
        if r.Byte() <> Version then failwith "Unsupported native response version"
        match r.Byte() with
        | 0 ->
            let result = readResult sr
            sr.Finish()
            result
        | 1 ->
            let message = W.readString r
            sr.Finish()
            failwith message
        | _ -> failwith "Invalid native response status"

    let call operation writePayload readResult =
        callWithCapacity 256 operation writePayload (fun sr -> readResult sr.Reader)

    let readInt r = W.readInt r
    let readBool r = W.readBool r
    let writeInt w n = W.writeInt w n
    let writeString w text = W.writeString w text
    let rtc tag writePayload readResult =
        call 8 (fun w -> w.Byte tag; writePayload w) (fun r ->
            let resultTag = r.Byte()
            match resultTag with
            | 1 -> readResult (Choice1Of2(W.readInt r))
            | 2 -> readResult (Choice2Of2(W.readString r))
            | _ -> failwith "Invalid RTC result tag")
    let rtcInt tag payload = rtc tag payload (function Choice1Of2 value -> value | _ -> failwith "Expected RTC integer result")
    let rtcText tag payload = rtc tag payload (function Choice2Of2 value -> value | _ -> failwith "Expected RTC text result")
    let rtcUnit tag payload = rtcInt tag payload |> ignore
    let media tag payload = call 9 (fun w -> w.Byte tag; payload w) readInt

    let query (bytes: byte[]) =
        let tag, resource =
            if isNull bytes || bytes.Length = 0 then 0, None
            else
                let r = reader bytes
                match r.Byte() with
                | 2 | 7 | 9 as tag -> tag, Some(W.readString r)
                | tag -> tag, None
        let isFinalCanvasBatch =
            not (isNull bytes) && bytes.Length >= 2 && int bytes.[0] = Browser.CanvasWire.QueryTag && bytes.[1] = 1uy
        // An image resource (7) is polled until it completes: only its completion is a network record.
        let logId = if tag = 7 then None else resource |> Option.map (fun url -> App.BrowserDomBridge.recordNetworkStart url "GET")
        let mutable status = 0
        let mutable bodySize = 0
        let mutable completed = false
        try
            let est = min (int64 MaxPayload) (16L + (if isNull bytes then 0L else int64 bytes.Length))
            let result =
                callWithCapacity (int est) 1 (fun w -> writeBytes w bytes) (fun sr ->
                    let payload = sr.ReadBytes()
                    let body = if W.readBool sr.Reader then Some(sr.ReadSegmentSlices()) else None
                    payload, body)
            let payload, body = result
            if isFinalCanvasBatch then App.BrowserDomBridge.resetCanvasShmCursor ()
            status <- if payload.Length > 0 && payload.[0] <> 2uy then 200 else 0
            bodySize <- body |> Option.map (List.sumBy (fun segment -> segment.Count)) |> Option.defaultValue 0
            completed <- payload.Length > 0 && payload.[0] <> 12uy
            result
        finally
            logId |> Option.iter (fun id -> App.BrowserDomBridge.recordNetworkComplete id status bodySize)
            match resource with
            | Some url when tag = 7 && completed ->
                App.BrowserDomBridge.recordNetworkComplete (App.BrowserDomBridge.recordNetworkStart url "GET") status bodySize
            | _ -> ()

    let fetch id baseUrl (request: Browser.HttpFetch.HttpRequest) =
        let source = TaskCompletionSource<FetchResponse>()
        let logId = App.BrowserDomBridge.recordNetworkStart request.Url request.Method
        try
            lock gate (fun () ->
                if id <= 0 || fetches.Count >= 256 then failwith "Invalid or excessive native fetch registration"
                if nextRemoteFetchId = Int32.MaxValue then failwith "Native fetch ID space exhausted"
                nextRemoteFetchId <- nextRemoteFetchId + 1
                let remoteId = nextRemoteFetchId
                // JS-local fetch IDs may restart when its world is replaced; the
                // broker only sees monotonically assigned transport IDs.
                let reqBodyCap =
                    match request.Body with
                    | None -> 0L
                    | Some (Browser.HttpFetch.TextRequestBody text) -> 4L + int64 text.Length * 2L
                    | Some (Browser.HttpFetch.SegmentedRequestBody segments) -> segmentsWireSize segments
                let est = min (int64 MaxPayload) (256L + reqBodyCap)
                callWithCapacity (int est) 3 (fun w ->
                    writeInt w remoteId
                    writeString w baseUrl
                    writeString w request.Url
                    writeString w request.Method
                    if request.Headers.Length > 4096 then failwith "Excessive HTTP request headers"
                    writeInt w request.Headers.Length
                    for name, value in request.Headers do writeString w name; writeString w value
                    match request.Body with
                    | None -> w.Byte 0
                    | Some (Browser.HttpFetch.TextRequestBody text) -> w.Byte 1; writeString w text
                    | Some (Browser.HttpFetch.SegmentedRequestBody segments) -> w.Byte 2; writeSegments w segments) (fun _ -> ())
                fetches.Add(remoteId, source)
                fetchLogIds.Add(remoteId, logId))
            source.Task
        with _ ->
            App.BrowserDomBridge.recordNetworkComplete logId 0 0
            reraise()

    let poll() =
      // Only a fetch in flight, a socket or a peer connection can have something waiting in the
      // parent; with none of them a poll is a round trip that answers nothing (each timer turn).
      if lock gate (fun () -> fetches.Count > 0 || eventSources) then
        let result = callWithCapacity 16 4 ignore readPollSlice
        lock gate (fun () ->
            if socketEvents.Count + rtcEvents.Count + result.Events.Length > 64 then failwith "Child native event queue limit exceeded"
            for completion in result.Fetches do
                match fetches.TryGetValue completion.Id with
                | true, source ->
                    fetches.Remove completion.Id |> ignore
                    match fetchLogIds.TryGetValue completion.Id with
                    | true, logId ->
                        fetchLogIds.Remove completion.Id |> ignore
                        let bytes = completion.Response.Segments |> List.sumBy (fun s -> s.Count)
                        App.BrowserDomBridge.recordNetworkComplete logId completion.Response.Status bytes
                    | _ -> ()
                    source.TrySetResult completion.Response |> ignore
                | _ -> failwith "Unregistered native fetch completion"
            for event in result.Events do
                match event with
                | Socket(id, kind) -> socketEvents.Enqueue(id, kind)
                | Rtc(id, kind) -> rtcEvents.Enqueue(id, kind))

    let services: Services = {
        Query = query
        ReadResource = fun url ->
            let id = App.BrowserDomBridge.recordNetworkStart url "GET"
            let mutable size = 0
            try
                let bytes = call 2 (fun w -> writeString w url) readBytes
                size <- bytes.Length
                bytes
            finally App.BrowserDomBridge.recordNetworkComplete id (if size > 0 then 200 else 0) size
        Fetch = fetch
        SocketConnect = fun id url protocols ->
            lock gate (fun () -> eventSources <- true)
            call 5 (fun w ->
                writeInt w id; writeString w url
                if protocols.Length > 64 then failwith "Excessive WebSocket protocols"
                writeInt w protocols.Length
                for protocol in protocols do writeString w protocol) readBool
        SocketSend = fun id opcode bytes ->
            let est = min (int64 MaxPayload) (24L + (if isNull bytes then 0L else int64 bytes.Length))
            callWithCapacity (int est) 6 (fun w -> writeInt w id; writeInt w opcode; writeBytes w bytes) (fun sr -> W.readBool sr.Reader)
        SocketClose = fun id code -> call 7 (fun w -> writeInt w id; writeInt w code) readBool
        SocketReset = fun () ->
            call 10 ignore (fun _ -> ())
            lock gate (fun () -> socketEvents.Clear())
        ResetWorld = fun () ->
            App.BrowserDomBridge.resetCanvasShmCursor ()
            call 11 ignore (fun _ -> ())
            lock gate (fun () ->
                for source in fetches.Values do source.TrySetCanceled() |> ignore
                for logId in fetchLogIds.Values do
                    App.BrowserDomBridge.recordNetworkComplete logId 0 0
                fetches.Clear()
                fetchLogIds.Clear()
                socketEvents.Clear()
                rtcEvents.Clear())
        RtcCreatePeer = fun servers ->
            lock gate (fun () -> eventSources <- true)
            rtcInt 1 (fun w ->
                if servers.Length > 64 then failwith "Excessive ICE servers"
                writeInt w servers.Length
                for server in servers do writeString w server)
        RtcCreateOffer = fun id -> rtcText 2 (fun w -> writeInt w id)
        RtcCreateAnswer = fun id -> rtcText 3 (fun w -> writeInt w id)
        RtcSetLocal = fun id kind sdp -> rtcUnit 4 (fun w -> writeInt w id; writeString w kind; writeString w sdp)
        RtcSetRemote = fun id kind sdp -> rtcUnit 5 (fun w -> writeInt w id; writeString w kind; writeString w sdp)
        RtcAddIce = fun id candidate mid -> rtcUnit 6 (fun w -> writeInt w id; writeString w candidate; writeString w mid)
        RtcClose = fun id -> rtcUnit 7 (fun w -> writeInt w id)
        RtcEnableMedia = fun id -> rtcUnit 8 (fun w -> writeInt w id)
        RtcCreateDataChannel = fun id label -> rtcInt 9 (fun w -> writeInt w id; writeString w label)
        RtcSendDataChannel = fun id dc data -> rtcUnit 10 (fun w -> writeInt w id; writeInt w dc; writeString w data)
        RtcRpc = fun id op argJson ->
            if op = "createPeerConnection" then lock gate (fun () -> eventSources <- true)
            rtcText 11 (fun w -> writeInt w id; writeString w op; writeString w argJson)
        MediaCreate = fun () -> media 1 ignore
        MediaAppend = fun id segments ->
            let est = min (int64 MaxPayload) (16L + segmentsWireSize segments)
            callWithCapacity (int est) 9 (fun w -> w.Byte 2; writeInt w id; writeSegments w segments) (fun sr -> readInt sr.Reader)
        MediaEnd = fun id -> media 3 (fun w -> writeInt w id) <> 0
        Poll = poll
        TakeSocketEvent = fun () -> lock gate (fun () -> if socketEvents.Count = 0 then None else Some(socketEvents.Dequeue()))
        TakeRtcEvent = fun () -> lock gate (fun () -> if rtcEvents.Count = 0 then None else Some(rtcEvents.Dequeue()))
    }

    member _.Services = services
    member _.Poll() = poll()

    /// Zero-copy slice variant of `Services.ReadResource` returning a borrowed view over the IPC buffer.
    member _.ReadResourceSlice(url: string) : ArraySegment<byte> =
        let id = App.BrowserDomBridge.recordNetworkStart url "GET"
        let mutable size = 0
        try
            let slice = callWithCapacity (max 64 (16 + url.Length * 2)) 2 (fun w -> writeString w url) (fun sr -> sr.ReadByteSlice())
            size <- slice.Count
            slice
        finally App.BrowserDomBridge.recordNetworkComplete id (if size > 0 then 200 else 0) size

    /// Lazily requests the parent-owned sparse 64 MiB `memfd` SharedCanvasShm via broker op 12.
    /// Returns `(capacity, receivedFds)` and synchronously takes pending received fds before any
    /// subsequent query clears them. Caller owns and must attach or close all returned fds.
    member _.EnsureCanvasShm(requestedBytes: int) : int * int[] =
        try
            let capacity = callWithCapacity 16 12 (fun w -> writeInt w requestedBytes) (fun sr -> readInt sr.Reader)
            let fds = App.EngineVmHost.takePendingReceivedFds ()
            capacity, fds
        with _ ->
            App.EngineVmHost.clearPendingReceivedFds ()
            reraise ()

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                if not disposed then
                    disposed <- true
                    for source in fetches.Values do source.TrySetCanceled() |> ignore
                    fetches.Clear()
                    fetchLogIds.Clear()
                    socketEvents.Clear()
                    rtcEvents.Clear())

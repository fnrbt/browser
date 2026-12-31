module App.DocumentSocketServices

open System
open System.Buffers
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Rbt.Http.WebSocket

/// Events contain only parent-owned data, never document heap values.
type Event =
    | Open of string
    | Message of opcode: int * bytes: byte[]
    | Close of code: int * reason: string
    | Error of string

type private Outgoing =
    | SendMessage of int * byte[]
    | SendClose of int

type private Connection = {
    Id: int
    mutable Socket: WsClient option
    Cancellation: CancellationTokenSource
    Outgoing: Queue<Outgoing>
    mutable Sending: bool
    mutable Closing: bool
    mutable Finished: bool
    mutable IncomingBytes: int
}

/// Owns all native WebSockets (Rbt.Http WsClient over Rbt.Tls) and their event
/// and send buffers for one document.
type Session(?onReady: unit -> unit) =
    let gate = obj()
    let connections = Dictionary<int, Connection>()
    let events = Queue<int * Event>()
    let terminals = Queue<int * Event>()
    let maxBytes = 16 * 1024 * 1024
    let maxEvents = 64
    let maxConnectionsAndDeferredEvents = 64
    let maxSends = 64
    let mutable pendingBytes = 0
    let mutable pendingSends = 0
    let mutable incomingBytes = 0
    let mutable disposed = false

    let notify () =
        match onReady with
        | Some callback ->
            ThreadPool.QueueUserWorkItem(WaitCallback(fun _ ->
                try callback() with _ -> ())) |> ignore
        | None -> ()

    let fillEvents () =
        while events.Count < maxEvents && terminals.Count > 0 do
            events.Enqueue(terminals.Dequeue())

    let isCurrent (conn: Connection) =
        match connections.TryGetValue conn.Id with
        | true, current -> Object.ReferenceEquals(current, conn)
        | _ -> false

    let releaseQueued (conn: Connection) =
        while conn.Outgoing.Count > 0 do
            match conn.Outgoing.Dequeue() with
            | SendMessage (_, bytes) ->
                pendingBytes <- pendingBytes - bytes.Length
                pendingSends <- pendingSends - 1
            | SendClose _ -> ()

    let stop (conn: Connection) =
        try conn.Cancellation.Cancel() with _ -> ()
        let sock = lock gate (fun () ->
            let s = conn.Socket
            conn.Socket <- None
            s)
        match sock with
        | Some ws ->
            try ws.Abort() with _ -> ()
            try (ws :> IDisposable).Dispose() with _ -> ()
        | None -> ()
        try conn.Cancellation.Dispose() with _ -> ()

    let finish (conn: Connection) (terminalEvents: Event list) =
        let stopped =
            lock gate (fun () ->
                if disposed || conn.Finished then false
                else
                    conn.Finished <- true
                    if isCurrent conn then connections.Remove conn.Id |> ignore
                    releaseQueued conn
                    incomingBytes <- incomingBytes - conn.IncomingBytes
                    conn.IncomingBytes <- 0
                    for kind in terminalEvents do terminals.Enqueue(conn.Id, kind)
                    fillEvents()
                    true)
        if stopped then
            stop conn
            if not terminalEvents.IsEmpty then notify()

    let fail conn message =
        finish conn [Error message; Close(1006, "")]

    let enqueue (conn: Connection) kind =
        let result =
            lock gate (fun () ->
                if disposed || conn.Finished then 0
                elif events.Count >= maxEvents || terminals.Count > 0 then 2
                else
                    match kind with
                    | Message _ -> conn.IncomingBytes <- 0
                    | _ -> ()
                    events.Enqueue(conn.Id, kind)
                    1)
        if result = 1 then notify()
        elif result = 2 then fail conn "WebSocket event queue limit exceeded"
        result = 1

    let reserveIncoming (conn: Connection) count =
        lock gate (fun () ->
            if disposed || conn.Finished then 0
            elif count > maxBytes - conn.IncomingBytes then 2
            elif count > maxBytes - incomingBytes then 3
            else
                conn.IncomingBytes <- conn.IncomingBytes + count
                incomingBytes <- incomingBytes + count
                1)

    let startTask (work: unit -> Task) =
        let running = Task.Run(Func<Task>(work))
        running.ContinueWith(Action<Task>(fun t -> if t.IsFaulted then ignore t.Exception), TaskContinuationOptions.ExecuteSynchronously) |> ignore

    let startSender (conn: Connection) =
        startTask (fun () ->
            task {
                try
                    let mutable running = true
                    while running do
                        let next, sock =
                            lock gate (fun () ->
                                if disposed || conn.Finished || conn.Outgoing.Count = 0 then
                                    conn.Sending <- false
                                    None, None
                                else
                                    match conn.Socket with
                                    | Some ws -> Some(conn.Outgoing.Dequeue()), Some ws
                                    | None ->
                                        conn.Sending <- false
                                        None, None)
                        match next, sock with
                        | None, _ | _, None -> running <- false
                        | Some(SendMessage(opcode, bytes)), Some ws ->
                            try
                                let kind = if opcode = 2 then WsOpcode.Binary else WsOpcode.Text
                                match! ws.SendAsync(kind, ReadOnlyMemory<byte>(bytes), true, conn.Cancellation.Token) with
                                | Result.Ok () -> ()
                                | Result.Error Rbt.Http.Cancelled when conn.Cancellation.IsCancellationRequested -> running <- false
                                | Result.Error err ->
                                    fail conn (err.ToString())
                                    running <- false
                            finally
                                lock gate (fun () ->
                                    pendingBytes <- pendingBytes - bytes.Length
                                    pendingSends <- pendingSends - 1)
                        | Some(SendClose code), Some ws ->
                            let c = if code > 0 then uint16 code else 1000us
                            do! ws.CloseAsync(c, "", conn.Cancellation.Token)
                with
                | :? OperationCanceledException when conn.Cancellation.IsCancellationRequested -> ()
                | ex -> fail conn ex.Message
            } :> Task)

    let startReceive (conn: Connection) (url: string) (protocols: string list) =
        startTask (fun () ->
            task {
                try
                    let cleanProtocols =
                        protocols |> List.map (fun p -> p.Trim()) |> List.filter (fun p -> p <> "")
                    match! Platform.BrowserHttp.connectWebSocket (Uri url) cleanProtocols [] conn.Cancellation.Token with
                    | Result.Error Rbt.Http.Cancelled when conn.Cancellation.IsCancellationRequested -> ()
                    | Result.Error err -> fail conn (err.ToString())
                    | Result.Ok ws ->
                        let attached, kickSender =
                            lock gate (fun () ->
                                if disposed || conn.Finished then false, false
                                else
                                    conn.Socket <- Some ws
                                    let kick = conn.Outgoing.Count > 0 && not conn.Sending
                                    if kick then conn.Sending <- true
                                    true, kick)
                        if not attached then
                            ws.Abort()
                            (ws :> IDisposable).Dispose()
                        else
                            if kickSender then startSender conn
                            let protocol = defaultArg ws.Subprotocol ""
                            if enqueue conn (Open protocol) then
                                // Pooled fragment slabs with in-slab coalescing; returned on fin or any exit.
                                let pool = ArrayPool<byte>.Shared
                                let fragments = ResizeArray<struct (byte[] * int)>()
                                let mutable fragTotal = 0
                                let releaseFragments () =
                                    for i = 0 to fragments.Count - 1 do
                                        let struct (slab, _) = fragments.[i]
                                        if not (isNull slab) && slab.Length > 0 then pool.Return(slab)
                                    fragments.Clear()
                                    fragTotal <- 0
                                let appendFragment (src: ReadOnlyMemory<byte>) =
                                    let mutable srcOff = 0
                                    let mutable rem = src.Length
                                    while rem > 0 do
                                        if fragments.Count > 0 then
                                            let lastIdx = fragments.Count - 1
                                            let struct (lastSlab, lastLen) = fragments.[lastIdx]
                                            let free = lastSlab.Length - lastLen
                                            if free > 0 then
                                                let take = min free rem
                                                src.Slice(srcOff, take).Span.CopyTo(lastSlab.AsSpan(lastLen, take))
                                                fragments.[lastIdx] <- struct (lastSlab, lastLen + take)
                                                srcOff <- srcOff + take
                                                rem <- rem - take
                                        if rem > 0 then
                                            let desired = max 4096 (min rem (1024 * 1024))
                                            let slab = pool.Rent(desired)
                                            let take = min slab.Length rem
                                            src.Slice(srcOff, take).Span.CopyTo(slab.AsSpan(0, take))
                                            fragments.Add(struct (slab, take))
                                            srcOff <- srcOff + take
                                            rem <- rem - take
                                    fragTotal <- fragTotal + src.Length
                                let coalesceFragments () =
                                    if fragTotal = 0 then
                                        releaseFragments ()
                                        Array.empty<byte>
                                    else
                                        let bytes = GC.AllocateUninitializedArray<byte>(fragTotal)
                                        let mutable off = 0
                                        for i = 0 to fragments.Count - 1 do
                                            let struct (slab, len) = fragments.[i]
                                            if len > 0 then
                                                Buffer.BlockCopy(slab, 0, bytes, off, len)
                                                off <- off + len
                                        releaseFragments ()
                                        bytes
                                try
                                    let mutable running = true
                                    while running do
                                        match! ws.ReceiveFrameAsync(conn.Cancellation.Token) with
                                        | Result.Error Rbt.Http.Cancelled when conn.Cancellation.IsCancellationRequested ->
                                            running <- false
                                        | Result.Error err ->
                                            fail conn (err.ToString())
                                            running <- false
                                        | Result.Ok (WsFrame.Close(code, reason)) ->
                                            finish conn [Close(int code, reason)]
                                            running <- false
                                        | Result.Ok (WsFrame.Data(opcode, payload, fin)) ->
                                            match reserveIncoming conn payload.Length with
                                            | 0 -> running <- false
                                            | 2 ->
                                                fail conn "WebSocket incoming message exceeds 16 MiB limit"
                                                running <- false
                                            | 3 ->
                                                fail conn "WebSocket incoming byte budget exceeded"
                                                running <- false
                                            | _ ->
                                                let opInt = match opcode with WsOpcode.Binary -> 2 | WsOpcode.Text -> 1
                                                if fin && fragments.Count = 0 then
                                                    // Fast path: single-frame message copied once into uninitialized exact-sized storage.
                                                    let bytes =
                                                        if payload.IsEmpty then Array.empty<byte>
                                                        else
                                                            let arr = GC.AllocateUninitializedArray<byte>(payload.Length)
                                                            payload.Span.CopyTo(arr.AsSpan())
                                                            arr
                                                    if not (enqueue conn (Message(opInt, bytes))) then running <- false
                                                else
                                                    if not payload.IsEmpty then
                                                        appendFragment payload
                                                    if fin then
                                                        let bytes = coalesceFragments ()
                                                        if not (enqueue conn (Message(opInt, bytes))) then running <- false
                                finally
                                    releaseFragments ()
                with
                | :? OperationCanceledException when conn.Cancellation.IsCancellationRequested -> ()
                | ex -> fail conn ex.Message
            } :> Task)

    member _.Connect(id: int, url: string, protocols: string list) : bool =
        if id <= 0 then false
        else
            let conn = {
                Id = id
                Socket = None
                Cancellation = new CancellationTokenSource()
                Outgoing = Queue<Outgoing>()
                Sending = false
                Closing = false
                Finished = false
                IncomingBytes = 0
            }
            let accepted = lock gate (fun () ->
                if disposed || connections.ContainsKey id || connections.Count + terminals.Count >= maxConnectionsAndDeferredEvents then false
                else
                    connections.Add(id, conn)
                    true)
            if accepted then startReceive conn url protocols
            else conn.Cancellation.Dispose()
            accepted

    member _.Send(id: int, opcode: int, bytes: byte[]) : bool =
        let mutable toStart = None
        let mutable toFail = None
        let accepted = lock gate (fun () ->
            match connections.TryGetValue id with
            | true, conn when not disposed && not conn.Finished ->
                if isNull bytes || (opcode <> 1 && opcode <> 2) then
                    toFail <- Some(conn, "Invalid WebSocket send")
                elif conn.Closing then
                    toFail <- Some(conn, "WebSocket is closing")
                elif bytes.Length > maxBytes || pendingBytes > maxBytes - bytes.Length || pendingSends >= maxSends then
                    toFail <- Some(conn, "WebSocket outgoing queue limit exceeded")
                else
                    pendingBytes <- pendingBytes + bytes.Length
                    pendingSends <- pendingSends + 1
                    conn.Outgoing.Enqueue(SendMessage(opcode, bytes))
                    if conn.Socket.IsSome && not conn.Sending then
                        conn.Sending <- true
                        toStart <- Some conn
                true
            | _ -> false)
        match toFail with Some(conn, message) -> fail conn message | None -> ()
        match toStart with Some conn -> startSender conn | None -> ()
        accepted

    member _.Close(id: int, code: int) : bool =
        let mutable toStart = None
        let accepted = lock gate (fun () ->
            match connections.TryGetValue id with
            | true, conn when not disposed && not conn.Finished ->
                if not conn.Closing then
                    conn.Closing <- true
                    conn.Outgoing.Enqueue(SendClose code)
                    if conn.Socket.IsSome && not conn.Sending then
                        conn.Sending <- true
                        toStart <- Some conn
                true
            | _ -> false)
        match toStart with Some conn -> startSender conn | None -> ()
        accepted

    member _.TryPeekEvent() : (int * Event) option =
        lock gate (fun () -> if events.Count = 0 then None else Some(events.Peek()))

    member _.TakeEvent() : (int * Event) option =
        lock gate (fun () ->
            if events.Count = 0 then None
            else
                let item = events.Dequeue()
                match snd item with
                | Message (_, bytes) -> incomingBytes <- incomingBytes - bytes.Length
                | _ -> ()
                fillEvents()
                Some item)

    interface IDisposable with
        member _.Dispose() =
            let owned = lock gate (fun () ->
                if disposed then [||]
                else
                    disposed <- true
                    let owned = connections.Values |> Seq.toArray
                    connections.Clear()
                    events.Clear()
                    terminals.Clear()
                    incomingBytes <- 0
                    for conn in owned do
                        conn.Finished <- true
                        conn.IncomingBytes <- 0
                        releaseQueued conn
                    owned)
            for conn in owned do stop conn

module App.DocumentSocketServices

open System
open System.Collections.Generic
open System.IO
open System.Net.WebSockets
open System.Threading
open System.Threading.Tasks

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
    Socket: ClientWebSocket
    Cancellation: CancellationTokenSource
    Outgoing: Queue<Outgoing>
    mutable Sending: bool
    mutable Closing: bool
    mutable Finished: bool
    mutable IncomingBytes: int
}

/// Owns all native WebSockets and their event and send buffers for one document.
type Session(?onReady: unit -> unit) =
    let gate = obj()
    let connections = Dictionary<int, Connection>()
    let events = Queue<int * Event>()
    // Terminal events wait here when the bounded event queue is full. Each failed
    // connection contributes at most one pair, and cannot generate more events.
    let terminals = Queue<int * Event>()
    let maxBytes = 16 * 1024 * 1024
    let maxEvents = 64
    // Bound deferred terminal events even if the consumer stops polling.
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
        try conn.Socket.Abort() with _ -> ()
        try conn.Socket.Dispose() with _ -> ()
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

    // Reserve before assembling fragments; completed messages keep the same
    // reservation until their event is taken by the consumer.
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
        // Every worker handles its own failures; the continuation observes even
        // unexpected faults (including faults in cleanup).
        let running = Task.Run(Func<Task>(work))
        running.ContinueWith(Action<Task>(fun t -> if t.IsFaulted then ignore t.Exception), TaskContinuationOptions.ExecuteSynchronously) |> ignore

    let startSender (conn: Connection) =
        startTask (fun () ->
            task {
                try
                    let mutable running = true
                    while running do
                        let next =
                            lock gate (fun () ->
                                if disposed || conn.Finished || conn.Outgoing.Count = 0 then
                                    conn.Sending <- false
                                    None
                                else Some(conn.Outgoing.Dequeue()))
                        match next with
                        | None -> running <- false
                        | Some(SendMessage(opcode, bytes)) ->
                            try
                                let kind = if opcode = 2 then WebSocketMessageType.Binary else WebSocketMessageType.Text
                                do! conn.Socket.SendAsync(ArraySegment<byte>(bytes), kind, true, conn.Cancellation.Token)
                            finally
                                lock gate (fun () ->
                                    pendingBytes <- pendingBytes - bytes.Length
                                    pendingSends <- pendingSends - 1)
                        | Some(SendClose code) ->
                            let status = enum<WebSocketCloseStatus>(if code > 0 then code else 1000)
                            do! conn.Socket.CloseOutputAsync(status, "", conn.Cancellation.Token)
                with
                | :? OperationCanceledException when conn.Cancellation.IsCancellationRequested -> ()
                | ex -> fail conn ex.Message
            } :> Task)

    let startReceive (conn: Connection) (url: string) (protocols: string list) =
        startTask (fun () ->
            task {
                try
                    for protocol in protocols do
                        let p = protocol.Trim()
                        if p <> "" then conn.Socket.Options.AddSubProtocol p
                    do! Platform.BrowserHttp.connectWebSocket conn.Socket (Uri url) conn.Cancellation.Token
                    let protocol = if isNull conn.Socket.SubProtocol then "" else conn.Socket.SubProtocol
                    if enqueue conn (Open protocol) then
                        let buffer = Array.zeroCreate<byte> 65536
                        use message = new MemoryStream()
                        let mutable running = true
                        while running do
                            let! result = conn.Socket.ReceiveAsync(ArraySegment<byte>(buffer), conn.Cancellation.Token)
                            if result.MessageType = WebSocketMessageType.Close then
                                let code = if conn.Socket.CloseStatus.HasValue then int conn.Socket.CloseStatus.Value else 1000
                                let reason = if isNull conn.Socket.CloseStatusDescription then "" else conn.Socket.CloseStatusDescription
                                finish conn [Close(code, reason)]
                                running <- false
                            else
                                match reserveIncoming conn result.Count with
                                | 0 -> running <- false
                                | 2 ->
                                    fail conn "WebSocket incoming message exceeds 16 MiB limit"
                                    running <- false
                                | 3 ->
                                    fail conn "WebSocket incoming byte budget exceeded"
                                    running <- false
                                | _ ->
                                    message.Write(buffer, 0, result.Count)
                                    if result.EndOfMessage then
                                        let opcode = if result.MessageType = WebSocketMessageType.Binary then 2 else 1
                                        let bytes = message.ToArray()
                                        message.SetLength(0L)
                                        message.Capacity <- 0
                                        if not (enqueue conn (Message(opcode, bytes))) then running <- false
                with
                | :? OperationCanceledException when conn.Cancellation.IsCancellationRequested -> ()
                | ex -> fail conn ex.Message
            } :> Task)

    member _.Connect(id: int, url: string, protocols: string list) : bool =
        if id <= 0 then false
        else
            let conn = {
                Id = id
                Socket = new ClientWebSocket()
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
            else
                conn.Socket.Dispose()
                conn.Cancellation.Dispose()
            accepted

    /// A true result means the request was processed, not necessarily sent:
    /// invalid sends and resource overflow produce Error and Close events.
    /// When queued, ownership of bytes transfers to the session; the caller
    /// must not mutate it after this method returns.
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
                    if not conn.Sending then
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
                    if not conn.Sending then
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

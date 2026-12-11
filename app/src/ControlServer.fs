/// Control protocol server for programmatic browser automation.
/// Uses named pipes (FIFOs) at /tmp/browser-ctl-{pid} and /tmp/browser-ctl-{pid}-resp.
module App.ControlServer

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Runtime.InteropServices
// =============================================================================
// FIFO creation via libc mkfifo
// =============================================================================

[<DllImport("libc", SetLastError = true)>]
extern int mkfifo(string path, uint32 mode)

[<DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi)>]
extern int private openFifo(string path, int flags)

[<DllImport("libc", EntryPoint = "read", SetLastError = true)>]
extern nativeint private readFifo(int fd, IntPtr buffer, unativeint count)

[<DllImport("libc", EntryPoint = "write", SetLastError = true)>]
extern nativeint private writeFifo(int fd, IntPtr buffer, unativeint count)

[<DllImport("libc", EntryPoint = "close", SetLastError = true)>]
extern int private closeFifo(int fd)

let private nonBlocking = 0x800
let private again = 11
let private interrupted = 4
let private noReader = 6
let private maxRequestBytes = 1024 * 1024
let private maxResponseBytes = 32 * 1024 * 1024
let private maxQueuedCommands = 32
let private ioTimeout = TimeSpan.FromSeconds 30.0
let private ioPause = 20

// =============================================================================
// Protocol types
// =============================================================================

type CommandId =
    | Screenshot = 1
    | Navigate = 2
    | GetUrl = 3
    | GetHtml = 4
    | GetCss = 5
    | Exit = 6
    | SetZoom = 7
    | GetZoom = 8
    | SetScroll = 9
    | GetScroll = 10
    | GetViewport = 11
    | Click = 12
    | KeyPress = 13
    | PointerMove = 14
    | PointerDown = 15
    | PointerUp = 16
    | PointerLeave = 17
    | GetShellGeometry = 18
    | SetVideoCapture = 19
    | StepVideoCapture = 20
    | AckVideoCapture = 21
    | AdvanceVideoClock = 22

type private PendingCommand = {
    CmdId: int
    Payload: byte[]
    Error: string option
}

type private OutgoingResponse = {
    CmdId: int
    Status: int
    Payload: byte[]
    IsExit: bool
}

type private CommandCompletion = {
    CmdId: int
    Status: int
    Payload: byte[]
}

// =============================================================================
// Binary protocol helpers
// =============================================================================

let private readU32 (buf: byte[]) (off: int) =
    (uint32 buf.[off] <<< 24) ||| (uint32 buf.[off+1] <<< 16) |||
    (uint32 buf.[off+2] <<< 8) ||| uint32 buf.[off+3]

let private writeU32 (v: uint32) (buf: byte[]) (off: int) =
    buf.[off] <- byte (v >>> 24)
    buf.[off+1] <- byte (v >>> 16)
    buf.[off+2] <- byte (v >>> 8)
    buf.[off+3] <- byte v

let private readExact (fd: int) (buf: byte[]) (cancellation: CancellationToken) =
    let pinned = GCHandle.Alloc(buf, GCHandleType.Pinned)
    try
        let mutable pos = 0
        let mutable lastProgress = DateTime.UtcNow
        let mutable reading = true
        while reading && pos < buf.Length && not cancellation.IsCancellationRequested do
            let n = int (readFifo(fd, IntPtr.Add(pinned.AddrOfPinnedObject(), pos), unativeint (buf.Length - pos)))
            if n > 0 then
                pos <- pos + n
                lastProgress <- DateTime.UtcNow
            elif n = 0 then
                reading <- false
            else
                let error = Marshal.GetLastWin32Error()
                if error = again || error = interrupted then
                    if DateTime.UtcNow - lastProgress >= ioTimeout then reading <- false
                    else cancellation.WaitHandle.WaitOne(ioPause) |> ignore
                else reading <- false
        pos = buf.Length && not cancellation.IsCancellationRequested
    finally
        pinned.Free()

// =============================================================================
// ControlServer
// =============================================================================

type ControlServer() =
    let inPath = sprintf "/tmp/browser-ctl-%d" (Environment.ProcessId)
    let respPath = sprintf "/tmp/browser-ctl-%d-resp" (Environment.ProcessId)
    let queue = ConcurrentQueue<PendingCommand>()
    let responses = ConcurrentQueue<OutgoingResponse>()
    let completions = ConcurrentQueue<CommandCompletion>()
    let slots = new SemaphoreSlim(maxQueuedCommands)
    let responseReady = new AutoResetEvent(false)
    let cancellation = new CancellationTokenSource()
    let mutable pendingAsync = false
    let mutable pendingExit = false
    let mutable exitWriteState = 0
    let mutable exitHandled = false
    let mutable started = false

    member private this.WakeUi() =
        if not cancellation.IsCancellationRequested then
            match this.OnCommandReceived with
            | Some cb -> try cb() with _ -> ()
            | None -> ()

    member private this.Defer<'T>(cmdId: int, task: Task<'T>, encode: 'T -> byte[]) =
        if isNull (box task) then invalidOp "Control handler returned a null task"
        if task.IsCompletedSuccessfully then
            try this.WriteResponse cmdId 0 (encode task.Result)
            with ex ->
                this.WriteResponse cmdId 1 (Text.Encoding.UTF8.GetBytes(ex.Message))
        else
            pendingAsync <- true
            task.ContinueWith(
                Action<Task<'T>>(fun finished ->
                    let completion =
                        if finished.IsCanceled then
                            { CmdId = cmdId; Status = 1; Payload = Text.Encoding.UTF8.GetBytes("Command canceled") }
                        elif finished.IsFaulted then
                            let error = finished.Exception.GetBaseException()
                            { CmdId = cmdId; Status = 1; Payload = Text.Encoding.UTF8.GetBytes(error.Message) }
                        else
                            try { CmdId = cmdId; Status = 0; Payload = encode finished.Result }
                            with ex ->
                                { CmdId = cmdId; Status = 1; Payload = Text.Encoding.UTF8.GetBytes(ex.Message) }
                    completions.Enqueue(completion)
                    this.WakeUi()),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default) |> ignore

    member private this.DeferUnit(cmdId: int, task: Task) =
        if isNull task then invalidOp "Control handler returned a null task"
        pendingAsync <- true
        task.ContinueWith(
            Action<Task>(fun finished ->
                let completion =
                    if finished.IsCanceled then
                        { CmdId = cmdId; Status = 1; Payload = Text.Encoding.UTF8.GetBytes("Command canceled") }
                    elif finished.IsFaulted then
                        { CmdId = cmdId; Status = 1; Payload = Text.Encoding.UTF8.GetBytes(finished.Exception.GetBaseException().Message) }
                    else
                        { CmdId = cmdId; Status = 0; Payload = Array.empty }
                completions.Enqueue(completion)
                this.WakeUi()),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default) |> ignore

    /// Callback to capture a screenshot as PNG bytes.
    /// The bool parameter is true for viewport-only (no chrome), false for full window.
    member val ScreenshotProvider: (bool -> Task<byte[]>) option = None with get, set

    /// Callback to navigate to a URL.
    member val NavigateHandler: (string -> unit) option = None with get, set

    /// Callback to get the current URL.
    member val GetUrlHandler: (unit -> string) option = None with get, set

    /// Callback to get the current HTML.
    member val GetHtmlHandler: (unit -> string) option = None with get, set

    /// Callback to get the current CSS (combined stylesheet text).
    member val GetCssHandler: (unit -> string) option = None with get, set

    /// Callback to exit the browser.
    member val ExitHandler: (unit -> unit) option = None with get, set

    /// Callback to set zoom level.
    member val SetZoomHandler: (float -> unit) option = None with get, set

    /// Callback to get zoom level.
    member val GetZoomHandler: (unit -> float) option = None with get, set

    /// Callback to set scroll offset.
    member val SetScrollHandler: (float -> unit) option = None with get, set

    /// Callback to get scroll offset.
    member val GetScrollHandler: (unit -> float) option = None with get, set

    /// Callback to get viewport dimensions (width, height).
    member val GetViewportHandler: (unit -> int * int) option = None with get, set

    /// Client-local rectangles of laid-out chrome and content, encoded as JSON.
    member val GetShellGeometryHandler: (unit -> byte[] option) option = None with get, set

    member val SetVideoCaptureHandler: (bool -> unit) option = None with get, set
    member val StepVideoCaptureHandler: (int64 -> Task<byte[]>) option = None with get, set
    member val AckVideoCaptureHandler: (int64 -> unit) option = None with get, set
    member val AdvanceVideoClockHandler: (string -> Task<byte[]>) option = None with get, set

    /// Callback to click content at viewport coordinates (x, y).
    /// Returns true if a target was hit/handled.
    member val ClickHandler: (float * float -> Task<bool>) option = None with get, set

    /// Callback to inject a key press into the browser/page.
    member val KeyPressHandler: (string -> Task<bool>) option = None with get, set
    /// Inject a full-window pointer event through the shell input handler.
    /// Command ID identifies move/down/up/leave; coordinates are physical window pixels.
    member val PointerHandler: (int * float * float -> Task) option = None with get, set

    /// Called when a command is enqueued — wire this to window.RequestRedraw()
    /// so the render loop wakes up and calls ProcessCommands.
    member val OnCommandReceived: (unit -> unit) option = None with get, set

    /// The FIFO path for sending commands to the browser.
    member _.InPath = inPath

    /// Only runnable UI work wakes the render loop, not an in-flight handler.
    member _.HasPendingCommands =
        not cancellation.IsCancellationRequested && not exitHandled
        && (not completions.IsEmpty || Volatile.Read(&exitWriteState) <> 0
            || (not pendingAsync && not pendingExit && not queue.IsEmpty))

    /// Start the server.
    member this.Start() =
        if started then invalidOp "Control server already started"
        started <- true
        try File.Delete(inPath) with _ -> ()
        try File.Delete(respPath) with _ -> ()
        if mkfifo(inPath, 0o660u) <> 0 then
            failwithf "[control] mkfifo %s failed: %d" inPath (Marshal.GetLastWin32Error())
        if mkfifo(respPath, 0o660u) <> 0 then
            failwithf "[control] mkfifo %s failed: %d" respPath (Marshal.GetLastWin32Error())
        eprintfn "[control] FIFOs: %s (in), %s (resp)" inPath respPath
        let reader = Thread(fun () -> this.ReadLoop())
        reader.IsBackground <- true
        reader.Name <- "ControlServerReader"
        let writer = Thread(fun () -> this.WriteLoop())
        writer.IsBackground <- true
        writer.Name <- "ControlServerWriter"
        reader.Start()
        writer.Start()

    member private this.ReadLoop() =
        let token = cancellation.Token
        while not token.IsCancellationRequested do
            // Keeping our read end open avoids missing a writer between EOF and reopen.
            let fd = openFifo(inPath, 2 ||| nonBlocking)
            if fd < 0 then
                if not token.IsCancellationRequested then token.WaitHandle.WaitOne(ioPause) |> ignore
            else
                try
                    try
                        let mutable connected = true
                        while connected && not token.IsCancellationRequested do
                            if slots.Wait(100, token) then
                                let header = Array.zeroCreate<byte> 8
                                if not (readExact fd header token) then
                                    slots.Release() |> ignore
                                    connected <- false
                                else
                                    let cmdId = int (readU32 header 0)
                                    let payloadLength = readU32 header 4
                                    if payloadLength > uint32 maxRequestBytes then
                                        queue.Enqueue({ CmdId = cmdId; Payload = Array.empty; Error = Some "Request payload too large" })
                                        this.WakeUi()
                                        // Reject the body before allocating or parsing it.
                                        connected <- false
                                    else
                                        let payload = Array.zeroCreate<byte> (int payloadLength)
                                        if not (readExact fd payload token) then
                                            slots.Release() |> ignore
                                            connected <- false
                                        else
                                            queue.Enqueue({ CmdId = cmdId; Payload = payload; Error = None })
                                            this.WakeUi()
                    with
                    | :? OperationCanceledException -> ()
                    | ex when not token.IsCancellationRequested ->
                        eprintfn "[control] Read error: %s" ex.Message
                finally
                    closeFifo(fd) |> ignore
                if not token.IsCancellationRequested then token.WaitHandle.WaitOne(ioPause) |> ignore

    member private _.WriteAll(fd: int, buffer: byte[], token: CancellationToken) =
        let pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned)
        try
            let mutable pos = 0
            let mutable lastProgress = DateTime.UtcNow
            let mutable writing = true
            while writing && pos < buffer.Length && not token.IsCancellationRequested do
                let n = int (writeFifo(fd, IntPtr.Add(pinned.AddrOfPinnedObject(), pos), unativeint (buffer.Length - pos)))
                if n > 0 then
                    pos <- pos + n
                    lastProgress <- DateTime.UtcNow
                else
                    let error = Marshal.GetLastWin32Error()
                    if n < 0 && (error = again || error = interrupted) && DateTime.UtcNow - lastProgress < ioTimeout then
                        token.WaitHandle.WaitOne(ioPause) |> ignore
                    else
                        writing <- false
            pos = buffer.Length && not token.IsCancellationRequested
        finally
            pinned.Free()

    member private this.WriteLoop() =
        let token = cancellation.Token
        let mutable fd = -1
        try
            let mutable response = Unchecked.defaultof<OutgoingResponse>
            while not token.IsCancellationRequested do
                if responses.TryDequeue(&response) then
                    let mutable deadline = DateTime.UtcNow + ioTimeout
                    while fd < 0 && DateTime.UtcNow < deadline && not token.IsCancellationRequested do
                        fd <- openFifo(respPath, 1 ||| nonBlocking)
                        if fd < 0 then
                            let error = Marshal.GetLastWin32Error()
                            if error <> noReader && error <> interrupted then deadline <- DateTime.UtcNow
                            else token.WaitHandle.WaitOne(ioPause) |> ignore
                    let mutable sent = false
                    if fd >= 0 && not token.IsCancellationRequested then
                        let header = Array.zeroCreate<byte> 12
                        writeU32 (uint32 response.CmdId) header 0
                        writeU32 (uint32 response.Status) header 4
                        writeU32 (uint32 response.Payload.Length) header 8
                        sent <- this.WriteAll(fd, header, token)
                                && this.WriteAll(fd, response.Payload, token)
                        if not sent then
                            closeFifo(fd) |> ignore
                            fd <- -1
                    if not sent && not token.IsCancellationRequested then
                        eprintfn "[control] Response %d could not be written" response.CmdId
                    slots.Release() |> ignore
                    if response.IsExit && not token.IsCancellationRequested then
                        Interlocked.Exchange(&exitWriteState, if sent then 1 else 2) |> ignore
                        this.WakeUi()
                else
                    WaitHandle.WaitAny([| responseReady :> WaitHandle; token.WaitHandle |]) |> ignore
        finally
            if fd >= 0 then closeFifo(fd) |> ignore

    /// Schedule a response; all FIFO operations are owned by the single writer.
    member private _.WriteResponse (cmdId: int) (status: int) (payload: byte[]) =
        let status, payload =
            if isNull payload || payload.Length > maxResponseBytes then
                1, Text.Encoding.UTF8.GetBytes("Response payload too large")
            else status, payload
        let isExit = cmdId = int CommandId.Exit && status = 0
        if isExit then pendingExit <- true
        responses.Enqueue({ CmdId = cmdId; Status = status; Payload = payload; IsExit = isExit })
        responseReady.Set() |> ignore
    /// Dispatch only while no previous asynchronous command or exit is pending.
    member private this.ProcessReadyCommands() =
        let mutable cmd = Unchecked.defaultof<PendingCommand>
        while not pendingAsync && not pendingExit && queue.TryDequeue(&cmd) do
            try
                match cmd.Error with
                | Some message -> invalidOp message
                | None -> ()
                match enum<CommandId> cmd.CmdId with
                | CommandId.Screenshot ->
                    match this.ScreenshotProvider with
                    | Some provider ->
                        let viewportOnly = cmd.Payload.Length > 0 && cmd.Payload.[0] = 1uy
                        this.Defer(cmd.CmdId, provider viewportOnly, id)
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No screenshot provider"))

                | CommandId.Navigate ->
                    match this.NavigateHandler with
                    | Some handler ->
                        let url = Text.Encoding.UTF8.GetString(cmd.Payload)
                        handler url
                        this.WriteResponse cmd.CmdId 0 Array.empty
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No navigate handler"))

                | CommandId.GetUrl ->
                    match this.GetUrlHandler with
                    | Some handler ->
                        let url = handler()
                        this.WriteResponse cmd.CmdId 0 (Text.Encoding.UTF8.GetBytes(url))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No URL handler"))

                | CommandId.GetHtml ->
                    match this.GetHtmlHandler with
                    | Some handler ->
                        let html = handler()
                        this.WriteResponse cmd.CmdId 0 (Text.Encoding.UTF8.GetBytes(html))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No HTML handler"))

                | CommandId.GetCss ->
                    match this.GetCssHandler with
                    | Some handler ->
                        let css = handler()
                        this.WriteResponse cmd.CmdId 0 (Text.Encoding.UTF8.GetBytes(css))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No CSS handler"))

                | CommandId.Exit ->
                    match this.ExitHandler with
                    | Some _ -> this.WriteResponse cmd.CmdId 0 Array.empty
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No exit handler"))

                | CommandId.SetZoom ->
                    match this.SetZoomHandler with
                    | Some handler ->
                        let level = Text.Encoding.UTF8.GetString(cmd.Payload) |> float
                        handler level
                        this.WriteResponse cmd.CmdId 0 Array.empty
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No zoom handler"))

                | CommandId.GetZoom ->
                    match this.GetZoomHandler with
                    | Some handler ->
                        let zoom = handler()
                        this.WriteResponse cmd.CmdId 0 (Text.Encoding.UTF8.GetBytes(string zoom))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No zoom handler"))

                | CommandId.SetScroll ->
                    match this.SetScrollHandler with
                    | Some handler ->
                        let offset = Text.Encoding.UTF8.GetString(cmd.Payload) |> float
                        handler offset
                        this.WriteResponse cmd.CmdId 0 Array.empty
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No scroll handler"))

                | CommandId.GetScroll ->
                    match this.GetScrollHandler with
                    | Some handler ->
                        let offset = handler()
                        this.WriteResponse cmd.CmdId 0 (Text.Encoding.UTF8.GetBytes(string offset))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No scroll handler"))

                | CommandId.GetViewport ->
                    match this.GetViewportHandler with
                    | Some handler ->
                        let (w, h) = handler()
                        this.WriteResponse cmd.CmdId 0 (Text.Encoding.UTF8.GetBytes(sprintf "%dx%d" w h))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No viewport handler"))

                | CommandId.Click ->
                    match this.ClickHandler with
                    | Some handler ->
                        let text = Text.Encoding.UTF8.GetString(cmd.Payload)
                        let parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        if parts.Length <> 2 then
                            this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("Invalid click payload (expected x,y)"))
                        else
                            match Double.TryParse(parts.[0].Trim()), Double.TryParse(parts.[1].Trim()) with
                            | (true, x), (true, y) ->
                                this.Defer(cmd.CmdId, handler (x, y),
                                    fun handled -> Text.Encoding.UTF8.GetBytes(if handled then "1" else "0"))
                            | _ ->
                                this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("Invalid click coordinates"))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No click handler"))

                | CommandId.KeyPress ->
                    match this.KeyPressHandler with
                    | Some handler ->
                        let key = Text.Encoding.UTF8.GetString(cmd.Payload)
                        this.Defer(cmd.CmdId, handler key,
                            fun handled -> Text.Encoding.UTF8.GetBytes(if handled then "1" else "0"))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No keypress handler"))

                | CommandId.PointerMove | CommandId.PointerDown | CommandId.PointerUp | CommandId.PointerLeave ->
                    match this.PointerHandler with
                    | Some handler ->
                        if cmd.CmdId = int CommandId.PointerLeave then
                            this.DeferUnit(cmd.CmdId, handler (cmd.CmdId, 0.0, 0.0))
                        else
                            let parts = Text.Encoding.UTF8.GetString(cmd.Payload).Split(',', StringSplitOptions.RemoveEmptyEntries)
                            if parts.Length <> 2 then
                                this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("Invalid pointer payload (expected x,y)"))
                            else
                                match Double.TryParse(parts.[0].Trim()), Double.TryParse(parts.[1].Trim()) with
                                | (true, x), (true, y) ->
                                    this.DeferUnit(cmd.CmdId, handler (cmd.CmdId, x, y))
                                | _ ->
                                    this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("Invalid pointer coordinates"))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No pointer handler"))

                | CommandId.GetShellGeometry ->
                    match this.GetShellGeometryHandler |> Option.bind (fun handler -> handler ()) with
                    | Some json -> this.WriteResponse cmd.CmdId 0 json
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("Shell geometry is not available"))

                | CommandId.SetVideoCapture ->
                    let enabled =
                        match Text.Encoding.UTF8.GetString(cmd.Payload) with
                        | "on" -> true
                        | "off" -> false
                        | _ -> invalidArg "mode" "Expected on or off"
                    match this.SetVideoCaptureHandler with
                    | Some handler ->
                        handler enabled
                        this.WriteResponse cmd.CmdId 0 Array.empty
                    | None -> invalidOp "Video capture requires a headed Wayland window"

                | CommandId.StepVideoCapture | CommandId.AckVideoCapture ->
                    let index =
                        match Int64.TryParse(Text.Encoding.UTF8.GetString(cmd.Payload), Globalization.NumberStyles.None,
                                             Globalization.CultureInfo.InvariantCulture) with
                        | true, index -> index
                        | _ -> invalidArg "frame" "Expected a nonnegative frame index"
                    if cmd.CmdId = int CommandId.StepVideoCapture then
                        match this.StepVideoCaptureHandler with
                        | Some handler -> this.Defer(cmd.CmdId, handler index, id)
                        | None -> invalidOp "Video capture requires a headed Wayland window"
                    else
                        match this.AckVideoCaptureHandler with
                        | Some handler ->
                            handler index
                            this.WriteResponse cmd.CmdId 0 Array.empty
                        | None -> invalidOp "Video capture requires a headed Wayland window"

                | CommandId.AdvanceVideoClock ->
                    let arg = Text.Encoding.UTF8.GetString(cmd.Payload)
                    match this.AdvanceVideoClockHandler with
                    | Some handler -> this.Defer(cmd.CmdId, handler arg, id)
                    | None -> invalidOp "Video clock requires a headed Wayland window"

                | _ ->
                    this.WriteResponse cmd.CmdId 1
                        (Text.Encoding.UTF8.GetBytes(sprintf "Unknown command: %d" cmd.CmdId))
            with ex ->
                eprintfn "[control] Command %d error: %s" cmd.CmdId ex.Message
                try this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes(ex.Message))
                with _ -> ()

    /// Harvest task results and invoke handlers only on the UI thread.
    member this.ProcessCommands() =
        if not cancellation.IsCancellationRequested && not exitHandled then
            let mutable completion = Unchecked.defaultof<CommandCompletion>
            if pendingAsync && completions.TryDequeue(&completion) then
                pendingAsync <- false
                this.WriteResponse completion.CmdId completion.Status completion.Payload
            if pendingExit then
                match Interlocked.Exchange(&exitWriteState, 0) with
                | 1 ->
                    pendingExit <- false
                    exitHandled <- true
                    match this.ExitHandler with
                    | Some handler -> handler()
                    | None -> ()
                | 2 -> pendingExit <- false
                | _ -> ()
            if not pendingAsync && not pendingExit && not exitHandled && not cancellation.IsCancellationRequested then
                this.ProcessReadyCommands()

    interface IDisposable with
        member _.Dispose() =
            if not cancellation.IsCancellationRequested then
                cancellation.Cancel()
                responseReady.Set() |> ignore
                try File.Delete(inPath) with _ -> ()
                try File.Delete(respPath) with _ -> ()

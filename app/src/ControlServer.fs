/// Control protocol server for programmatic browser automation.
/// Uses named pipes (FIFOs) at /tmp/browser-ctl-{pid} and /tmp/browser-ctl-{pid}-resp.
module App.ControlServer

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Runtime.InteropServices

// =============================================================================
// FIFO creation via libc mkfifo
// =============================================================================

[<DllImport("libc", SetLastError = true)>]
extern int mkfifo(string path, uint32 mode)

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

type private PendingCommand = {
    CmdId: int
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

let private readExact (stream: FileStream) (count: int) : byte[] option =
    let buf = Array.zeroCreate count
    let mutable pos = 0
    let mutable ok = true
    while ok && pos < count do
        let n = try stream.Read(buf, pos, count - pos) with _ -> 0
        if n = 0 then ok <- false
        else pos <- pos + n
    if ok then Some buf else None

// =============================================================================
// ControlServer
// =============================================================================

type ControlServer() =
    let inPath = sprintf "/tmp/browser-ctl-%d" (Environment.ProcessId)
    let respPath = sprintf "/tmp/browser-ctl-%d-resp" (Environment.ProcessId)
    let queue = ConcurrentQueue<PendingCommand>()
    let mutable readThread: Thread option = None
    let mutable respStream: FileStream option = None
    let mutable disposed = false

    /// Callback to capture a screenshot as PNG bytes.
    /// The bool parameter is true for viewport-only (no chrome), false for full window.
    member val ScreenshotProvider: (bool -> byte[]) option = None with get, set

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

    /// Callback to click content at viewport coordinates (x, y).
    /// Returns true if a target was hit/handled.
    member val ClickHandler: (float * float -> bool) option = None with get, set

    /// Callback to inject a key press into the browser/page.
    member val KeyPressHandler: (string -> bool) option = None with get, set
    /// Inject a full-window pointer event through the shell input handler.
    /// Command ID identifies move/down/up/leave; coordinates are physical window pixels.
    member val PointerHandler: (int * float * float -> unit) option = None with get, set

    /// Called when a command is enqueued — wire this to window.RequestRedraw()
    /// so the render loop wakes up and calls ProcessCommands.
    member val OnCommandReceived: (unit -> unit) option = None with get, set

    /// The FIFO path for sending commands to the browser.
    member _.InPath = inPath

    /// Whether there are unprocessed commands waiting in the queue.
    member _.HasPendingCommands = not queue.IsEmpty

    /// Start the server.
    member this.Start() =
        // Clean up stale FIFOs
        try File.Delete(inPath) with _ -> ()
        try File.Delete(respPath) with _ -> ()

        // Create FIFOs (mode 0o660)
        let rc1 = mkfifo(inPath, 0o660u)
        if rc1 <> 0 then
            eprintfn "[control] mkfifo %s failed: %d" inPath (Marshal.GetLastWin32Error())
        let rc2 = mkfifo(respPath, 0o660u)
        if rc2 <> 0 then
            eprintfn "[control] mkfifo %s failed: %d" respPath (Marshal.GetLastWin32Error())

        eprintfn "[control] FIFOs: %s (in), %s (resp)" inPath respPath

        let thread = Thread(fun () -> this.ReadLoop())
        thread.IsBackground <- true
        thread.Name <- "ControlServer"
        thread.Start()
        readThread <- Some thread

    member private this.ReadLoop() =
        while not disposed do
            try
                // Open blocks until a writer connects
                use inStream = new FileStream(inPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
                // Read commands until the writer closes
                let mutable eof = false
                while not eof && not disposed do
                    match readExact inStream 8 with
                    | Some header ->
                        let cmdId = int (readU32 header 0)
                        let payloadLen = int (readU32 header 4)
                        let payload =
                            if payloadLen > 0 then
                                match readExact inStream payloadLen with
                                | Some p -> p
                                | None -> eof <- true; Array.empty
                            else Array.empty
                        if not eof then
                            queue.Enqueue({ CmdId = cmdId; Payload = payload })
                            match this.OnCommandReceived with
                            | Some cb -> try cb() with _ -> ()
                            | None -> ()
                    | None -> eof <- true
            with
            | :? ObjectDisposedException -> ()
            | ex ->
                if not disposed then
                    eprintfn "[control] Read error: %s" ex.Message
                    Thread.Sleep(100)  // avoid tight loop on errors

    member private _.GetResponseStream() : FileStream =
        match respStream with
        | Some s -> s
        | None ->
            // Open blocks until a reader connects; this is fine because
            // we only send responses after receiving a command.
            let s = new FileStream(respPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)
            respStream <- Some s
            s

    /// Write a response to the response FIFO.
    member private this.WriteResponse (cmdId: int) (status: int) (payload: byte[]) =
        try
            let respStream = this.GetResponseStream()
            let header = Array.zeroCreate 12
            writeU32 (uint32 cmdId) header 0
            writeU32 (uint32 status) header 4
            writeU32 (uint32 payload.Length) header 8
            respStream.Write(header, 0, 12)
            if payload.Length > 0 then
                respStream.Write(payload, 0, payload.Length)
            respStream.Flush()
        with ex ->
            // Drop stale writer and allow reopen on next response.
            match respStream with
            | Some s ->
                try s.Dispose() with _ -> ()
                respStream <- None
            | None -> ()
            eprintfn "[control] Response write error: %s" ex.Message

    /// Process pending commands. Call this from the render/main loop.
    member this.ProcessCommands() =
        let mutable cmd = Unchecked.defaultof<PendingCommand>
        while queue.TryDequeue(&cmd) do
            try
                match enum<CommandId> cmd.CmdId with
                | CommandId.Screenshot ->
                    match this.ScreenshotProvider with
                    | Some provider ->
                        let viewportOnly = cmd.Payload.Length > 0 && cmd.Payload.[0] = 1uy
                        let png = provider viewportOnly
                        this.WriteResponse cmd.CmdId 0 png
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
                    this.WriteResponse cmd.CmdId 0 Array.empty
                    match this.ExitHandler with
                    | Some handler -> handler()
                    | None -> Environment.Exit(0)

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
                                let handled = handler (x, y)
                                this.WriteResponse cmd.CmdId 0 (Text.Encoding.UTF8.GetBytes(if handled then "1" else "0"))
                            | _ ->
                                this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("Invalid click coordinates"))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No click handler"))

                | CommandId.KeyPress ->
                    match this.KeyPressHandler with
                    | Some handler ->
                        let key = Text.Encoding.UTF8.GetString(cmd.Payload)
                        let handled = handler key
                        this.WriteResponse cmd.CmdId 0 (Text.Encoding.UTF8.GetBytes(if handled then "1" else "0"))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No keypress handler"))

                | CommandId.PointerMove | CommandId.PointerDown | CommandId.PointerUp | CommandId.PointerLeave ->
                    match this.PointerHandler with
                    | Some handler ->
                        if cmd.CmdId = int CommandId.PointerLeave then
                            handler (cmd.CmdId, 0.0, 0.0)
                            this.WriteResponse cmd.CmdId 0 Array.empty
                        else
                            let parts = Text.Encoding.UTF8.GetString(cmd.Payload).Split(',', StringSplitOptions.RemoveEmptyEntries)
                            if parts.Length <> 2 then
                                this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("Invalid pointer payload (expected x,y)"))
                            else
                                match Double.TryParse(parts.[0].Trim()), Double.TryParse(parts.[1].Trim()) with
                                | (true, x), (true, y) ->
                                    handler (cmd.CmdId, x, y)
                                    this.WriteResponse cmd.CmdId 0 Array.empty
                                | _ ->
                                    this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("Invalid pointer coordinates"))
                    | None ->
                        this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes("No pointer handler"))

                | _ ->
                    this.WriteResponse cmd.CmdId 1
                        (Text.Encoding.UTF8.GetBytes(sprintf "Unknown command: %d" cmd.CmdId))
            with ex ->
                eprintfn "[control] Command %d error: %s" cmd.CmdId ex.Message
                try this.WriteResponse cmd.CmdId 1 (Text.Encoding.UTF8.GetBytes(ex.Message))
                with _ -> ()

    interface IDisposable with
        member _.Dispose() =
            if not disposed then
                disposed <- true
                match respStream with
                | Some s ->
                    try s.Dispose() with _ -> ()
                    respStream <- None
                | None -> ()
                try File.Delete(inPath) with _ -> ()
                try File.Delete(respPath) with _ -> ()

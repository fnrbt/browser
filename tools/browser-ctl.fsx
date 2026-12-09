/// Browser control client — sends commands to a running browser instance via named pipes.
/// Usage:
///   dotnet fsi tools/browser-ctl.fsx screenshot /tmp/shot.png [--viewport] [--pid 12345]
///   dotnet fsi tools/browser-ctl.fsx navigate https://example.com [--pid 12345]
///   dotnet fsi tools/browser-ctl.fsx url [--pid 12345]

open System
open System.IO

// =============================================================================
// Protocol
// =============================================================================

let writeU32 (v: uint32) (buf: byte[]) (off: int) =
    buf.[off] <- byte (v >>> 24)
    buf.[off+1] <- byte (v >>> 16)
    buf.[off+2] <- byte (v >>> 8)
    buf.[off+3] <- byte v

let readU32 (buf: byte[]) (off: int) =
    (uint32 buf.[off] <<< 24) ||| (uint32 buf.[off+1] <<< 16) |||
    (uint32 buf.[off+2] <<< 8) ||| uint32 buf.[off+3]

let readExact (stream: FileStream) (count: int) =
    let buf = Array.zeroCreate count
    let mutable pos = 0
    while pos < count do
        let n = stream.Read(buf, pos, count - pos)
        if n = 0 then failwith "Pipe closed"
        pos <- pos + n
    buf

// =============================================================================
// Pipe path discovery
// =============================================================================

let findPipePaths (explicitPid: int option) =
    let pid =
        match explicitPid with
        | Some p -> p
        | None ->
            // Auto-detect: find any /tmp/browser-ctl-{digits} FIFO
            let candidates =
                Directory.GetFiles("/tmp", "browser-ctl-*")
                |> Array.filter (fun p ->
                    not (p.EndsWith("-resp")) &&
                    let name = Path.GetFileName(p)
                    let suffix = name.Substring("browser-ctl-".Length)
                    fst (Int32.TryParse(suffix)))
                |> Array.sortByDescending (fun p -> File.GetLastWriteTimeUtc(p))
            if candidates.Length = 0 then
                failwith "No browser control pipe found in /tmp. Is the browser running?"
            if candidates.Length > 1 then
                eprintfn "Multiple pipes found, using most recent: %s" candidates.[0]
            let name = Path.GetFileName(candidates.[0])
            int (name.Substring("browser-ctl-".Length))
    let inPath = sprintf "/tmp/browser-ctl-%d" pid
    let respPath = sprintf "/tmp/browser-ctl-%d-resp" pid
    if not (File.Exists(inPath)) then failwithf "Pipe not found: %s" inPath
    if not (File.Exists(respPath)) then failwithf "Response pipe not found: %s" respPath
    (inPath, respPath)

/// Send a command and read the response.
/// Opens the response FIFO for reading on a background thread first,
/// then writes the command, to avoid FIFO open-for-write blocking.
let sendAndReceive (inPath: string) (respPath: string) (cmdId: int) (payload: byte[]) =
    // Start reading the response pipe in background (opens it for reading,
    // which unblocks the server's open-for-write)
    let mutable result: (int * int * byte[]) option = None
    let mutable readError: exn option = None
    let readThread = System.Threading.Thread(fun () ->
        try
            use rs = new FileStream(respPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            let header = readExact rs 12
            let rCmdId = int (readU32 header 0)
            let status = int (readU32 header 4)
            let payloadLen = int (readU32 header 8)
            let respPayload =
                if payloadLen > 0 then readExact rs payloadLen
                else Array.empty
            result <- Some (rCmdId, status, respPayload)
        with ex ->
            readError <- Some ex)
    readThread.IsBackground <- true
    readThread.Start()

    // Small delay to ensure the read thread has opened the FIFO
    System.Threading.Thread.Sleep(50)

    // Send command
    use ws = new FileStream(inPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)
    let header = Array.zeroCreate 8
    writeU32 (uint32 cmdId) header 0
    writeU32 (uint32 payload.Length) header 4
    ws.Write(header, 0, 8)
    if payload.Length > 0 then
        ws.Write(payload, 0, payload.Length)
    ws.Flush()
    ws.Close()

    // Wait for response
    readThread.Join(30000) |> ignore
    match readError with
    | Some ex -> failwithf "Response read error: %s" ex.Message
    | None -> ()
    match result with
    | Some r -> r
    | None -> failwith "No response received (timeout)"

// =============================================================================
// Commands
// =============================================================================

let screenshot (inPath: string) (respPath: string) (outPath: string) (viewportOnly: bool) =
    let mode = if viewportOnly then [| 1uy |] else Array.empty
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 1 mode
    if status <> 0 then
        failwithf "Screenshot failed: %s" (Text.Encoding.UTF8.GetString(payload))
    File.WriteAllBytes(outPath, payload)
    let label = if viewportOnly then "viewport" else "full window"
    printfn "Screenshot saved: %s (%d bytes, %s)" outPath payload.Length label

let navigate (inPath: string) (respPath: string) (url: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 2 (Text.Encoding.UTF8.GetBytes(url))
    if status <> 0 then
        failwithf "Navigate failed: %s" (Text.Encoding.UTF8.GetString(payload))
    printfn "Navigated to: %s" url

let getUrl (inPath: string) (respPath: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 3 Array.empty
    if status <> 0 then
        failwithf "GetUrl failed: %s" (Text.Encoding.UTF8.GetString(payload))
    printfn "%s" (Text.Encoding.UTF8.GetString(payload))

let getHtml (inPath: string) (respPath: string) (outPath: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 4 Array.empty
    if status <> 0 then
        failwithf "GetHtml failed: %s" (Text.Encoding.UTF8.GetString(payload))
    File.WriteAllBytes(outPath, payload)
    printfn "HTML saved: %s (%d bytes)" outPath payload.Length

let getCss (inPath: string) (respPath: string) (outPath: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 5 Array.empty
    if status <> 0 then
        failwithf "GetCss failed: %s" (Text.Encoding.UTF8.GetString(payload))
    File.WriteAllBytes(outPath, payload)
    printfn "CSS saved: %s (%d bytes)" outPath payload.Length

let exitBrowser (inPath: string) (respPath: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 6 Array.empty
    if status <> 0 then
        failwithf "Exit failed: %s" (Text.Encoding.UTF8.GetString(payload))
    printfn "Browser exited."

let setZoom (inPath: string) (respPath: string) (level: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 7 (Text.Encoding.UTF8.GetBytes(level))
    if status <> 0 then
        failwithf "SetZoom failed: %s" (Text.Encoding.UTF8.GetString(payload))
    printfn "Zoom set to %s" level

let getZoom (inPath: string) (respPath: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 8 Array.empty
    if status <> 0 then
        failwithf "GetZoom failed: %s" (Text.Encoding.UTF8.GetString(payload))
    printfn "%s" (Text.Encoding.UTF8.GetString(payload))

let setScroll (inPath: string) (respPath: string) (offset: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 9 (Text.Encoding.UTF8.GetBytes(offset))
    if status <> 0 then
        failwithf "SetScroll failed: %s" (Text.Encoding.UTF8.GetString(payload))
    printfn "Scroll set to %s" offset

let getScroll (inPath: string) (respPath: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 10 Array.empty
    if status <> 0 then
        failwithf "GetScroll failed: %s" (Text.Encoding.UTF8.GetString(payload))
    printfn "%s" (Text.Encoding.UTF8.GetString(payload))

let getViewport (inPath: string) (respPath: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 11 Array.empty
    if status <> 0 then
        failwithf "GetViewport failed: %s" (Text.Encoding.UTF8.GetString(payload))
    printfn "%s" (Text.Encoding.UTF8.GetString(payload))

let click (inPath: string) (respPath: string) (x: string) (y: string) =
    let payload = Text.Encoding.UTF8.GetBytes(sprintf "%s,%s" x y)
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 12 payload
    if status <> 0 then
        failwithf "Click failed: %s" (Text.Encoding.UTF8.GetString(payload))
    printfn "Click handled: %s" (Text.Encoding.UTF8.GetString(payload))

let key (inPath: string) (respPath: string) (value: string) =
    let (_cmdId, status, payload) = sendAndReceive inPath respPath 13 (Text.Encoding.UTF8.GetBytes(value))
    if status <> 0 then
        failwithf "Key failed: %s" (Text.Encoding.UTF8.GetString(payload))
    printfn "Key handled: %s" (Text.Encoding.UTF8.GetString(payload))

/// Pointer coordinates are full-window physical pixels, including browser chrome.
let pointer (inPath: string) (respPath: string) (command: string) (x: string) (y: string) =
    let cmdId =
        match command with
        | "pointer-move" -> 14
        | "pointer-down" -> 15
        | "pointer-up" -> 16
        | "pointer-leave" -> 17
        | _ -> failwithf "Unknown pointer command: %s" command
    let payload =
        if cmdId = 17 then Array.empty
        else Text.Encoding.UTF8.GetBytes(sprintf "%s,%s" x y)
    let (_cmdId, status, response) = sendAndReceive inPath respPath cmdId payload
    if status <> 0 then
        failwithf "Pointer command failed: %s" (Text.Encoding.UTF8.GetString(response))
    printfn "Pointer %s sent." command

let videoCapture inPath respPath cmdId (value: string) =
    let (_, status, response) = sendAndReceive inPath respPath cmdId (Text.Encoding.UTF8.GetBytes(value))
    let message = Text.Encoding.UTF8.GetString(response)
    if status <> 0 then failwith message
    if cmdId = 20 then printfn "%s" message

// =============================================================================
// CLI
// =============================================================================

let args = fsi.CommandLineArgs |> Array.toList |> List.tail  // drop script name

// Parse flags: --pid, --viewport
let mutable explicitPid: int option = None
let mutable viewportOnly = false
let mutable filteredArgs = []
let mutable skipNext = false
for i = 0 to args.Length - 1 do
    if skipNext then
        skipNext <- false
    elif args.[i] = "--pid" && i + 1 < args.Length then
        explicitPid <- Some (int args.[i + 1])
        skipNext <- true
    elif args.[i] = "--viewport" then
        viewportOnly <- true
    else
        filteredArgs <- filteredArgs @ [args.[i]]

let (inPath, respPath) = findPipePaths explicitPid

match filteredArgs with
| "screenshot" :: outPath :: _ ->
    screenshot inPath respPath outPath viewportOnly
| "navigate" :: url :: _ ->
    navigate inPath respPath url
| "url" :: _ ->
    getUrl inPath respPath
| "html" :: outPath :: _ ->
    getHtml inPath respPath outPath
| "css" :: outPath :: _ ->
    getCss inPath respPath outPath
| "exit" :: _ ->
    exitBrowser inPath respPath
| "zoom" :: level :: _ ->
    setZoom inPath respPath level
| "get-zoom" :: _ ->
    getZoom inPath respPath
| "scroll" :: offset :: _ ->
    setScroll inPath respPath offset
| "get-scroll" :: _ ->
    getScroll inPath respPath
| "viewport" :: _ ->
    getViewport inPath respPath
| "click" :: x :: y :: _ ->
    click inPath respPath x y
| "key" :: value :: _ ->
    key inPath respPath value
| (("pointer-move" | "pointer-down" | "pointer-up") as command) :: x :: y :: _ ->
    pointer inPath respPath command x y
| "pointer-leave" :: _ ->
    pointer inPath respPath "pointer-leave" "" ""
| [ "video-capture"; mode ] ->
    videoCapture inPath respPath 19 mode
| [ "video-step"; index ] ->
    videoCapture inPath respPath 20 index
| [ "video-ack"; index ] ->
    videoCapture inPath respPath 21 index
| _ ->
    eprintfn "Usage:"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx screenshot /tmp/shot.png [--viewport] [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx navigate https://example.com [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx url [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx html /tmp/page.html [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx css /tmp/page.css [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx exit [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx zoom <level> [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx get-zoom [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx scroll <offset> [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx get-scroll [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx viewport [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx click <x> <y> [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx key <value> [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx pointer-move|pointer-down|pointer-up <window-x> <window-y> [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx pointer-leave [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx video-capture on|off [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx video-step <frame-index> [--pid PID]"
    eprintfn "  dotnet fsi tools/browser-ctl.fsx video-ack <frame-index> [--pid PID]"
    exit 1

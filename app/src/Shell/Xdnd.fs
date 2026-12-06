/// The window as an XDND drop target (X11, https://freedesktop.org/wiki/Specifications/XDND):
/// files dragged in from another application, as a text/uri-list. The window advertises
/// XdndAware (version 5), answers XdndPosition with XdndStatus (copy accepted) and keeps the
/// last position (the drop has none); at XdndDrop it asks for the selection into a property of
/// its own window and reads it when it is there (the platform layer passes this module client
/// messages only, not SelectionNotify, so the property is polled), then sends XdndFinished.
/// `BROWSER_XDND_TRACE=1` logs the protocol.
module App.Shell.Xdnd

open System
open Rbt.Platform

let private trace = Environment.GetEnvironmentVariable "BROWSER_XDND_TRACE" = "1"
let private log fmt = Printf.kprintf (fun s -> if trace then eprintfn "[xdnd] %s" s) fmt

let private names =
    [| "XdndAware"; "XdndEnter"; "XdndPosition"; "XdndStatus"; "XdndLeave"; "XdndDrop"; "XdndFinished"
       "XdndSelection"; "XdndActionCopy"; "text/uri-list"; "BROWSER_XDND_DROP"; "ATOM" |]

let private u16 (b: byte[]) (o: int) = int b.[o] ||| (int b.[o + 1] <<< 8)
let private i16 (b: byte[]) (o: int) = let v = u16 b o in if v >= 0x8000 then v - 0x10000 else v
let private u32 (b: byte[]) (o: int) = uint32 b.[o] ||| (uint32 b.[o + 1] <<< 8) ||| (uint32 b.[o + 2] <<< 16) ||| (uint32 b.[o + 3] <<< 24)
let private put16 (b: byte[]) (o: int) (v: int) = b.[o] <- byte v; b.[o + 1] <- byte (v >>> 8)
let private put32 (b: byte[]) (o: int) (v: uint32) =
    b.[o] <- byte v; b.[o + 1] <- byte (v >>> 8); b.[o + 2] <- byte (v >>> 16); b.[o + 3] <- byte (v >>> 24)

/// The paths of the file: URIs of a text/uri-list (comments and other schemes skipped).
let pathsOfUriList (text: string) : string list =
    text.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (fun l -> l.Trim())
    |> Array.filter (fun l -> l <> "" && not (l.StartsWith "#"))
    |> Array.choose (fun l ->
        match Uri.TryCreate(l, UriKind.Absolute) with
        | true, uri when uri.IsFile -> Some uri.LocalPath
        | _ -> None)
    |> Array.toList

/// A file's MIME type from its extension, as browsers give dropped and picked files; "" when
/// the extension is not a common one.
let mimeTypeOf (name: string) : string =
    match IO.Path.GetExtension(name).ToLowerInvariant() with
    | ".txt" | ".text" -> "text/plain" | ".html" | ".htm" -> "text/html" | ".css" -> "text/css"
    | ".js" | ".mjs" -> "text/javascript" | ".json" -> "application/json" | ".xml" -> "application/xml"
    | ".csv" -> "text/csv" | ".md" -> "text/markdown" | ".pdf" -> "application/pdf" | ".zip" -> "application/zip"
    | ".gz" -> "application/gzip" | ".png" -> "image/png" | ".jpg" | ".jpeg" -> "image/jpeg" | ".gif" -> "image/gif"
    | ".webp" -> "image/webp" | ".svg" -> "image/svg+xml" | ".ico" -> "image/x-icon" | ".bmp" -> "image/bmp"
    | ".avif" -> "image/avif" | ".mp3" -> "audio/mpeg" | ".wav" -> "audio/wav" | ".ogg" -> "audio/ogg"
    | ".mp4" -> "video/mp4" | ".webm" -> "video/webm" | ".wasm" -> "application/wasm"
    | _ -> ""

/// Makes the window a drop target. `onDrop x y paths`: window coordinates of the last position.
let install (window: X11Window.X11Window) (setTimeout: int -> (unit -> unit) -> unit)
            (onDrop: float -> float -> string list -> unit) =
    let client = window.Client
    let atoms : uint32[] = Array.zeroCreate names.Length
    let atom (name: string) = atoms.[Array.IndexOf(names, name)]
    let mutable source = 0u
    let mutable lastX, lastY = 0.0, 0.0
    let send (length: int) (fill: byte[] -> int -> unit) =
        let buffer = client.SendBuf
        let pos = client.SendPos
        Array.Clear(buffer, pos, length)
        fill buffer pos
        client.Send length
    let request (length: int) (fill: byte[] -> int -> unit) (reply: byte[] -> int -> unit) =
        let buffer = client.SendBuf
        let pos = client.SendPos
        Array.Clear(buffer, pos, length)
        fill buffer pos
        client.SendWithReply(length, fun b o _ -> reply b o)
    /// A client message to the drag source: type and data l0..l4.
    let toSource (messageType: string) (data: uint32[]) =
        send 44 (fun b p ->
            b.[p] <- 25uy
            put16 b (p + 2) 11
            put32 b (p + 4) source
            put32 b (p + 8) 0u
            let e = p + 12
            b.[e] <- 33uy
            b.[e + 1] <- 32uy
            put32 b (e + 4) source
            put32 b (e + 8) (atom messageType)
            for i in 0 .. data.Length - 1 do put32 b (e + 12 + 4 * i) data.[i])
    let finish (accepted: bool) =
        toSource "XdndFinished" [| window.WindowId; (if accepted then 1u else 0u); (if accepted then atom "XdndActionCopy" else 0u) |]
        source <- 0u
    // Reads the dropped uri-list from our property, polling until the source has written it.
    let rec readDrop (tries: int) =
        request 24 (fun b p ->
            b.[p] <- 20uy
            b.[p + 1] <- 1uy   // delete once read
            put16 b (p + 2) 6
            put32 b (p + 4) window.WindowId
            put32 b (p + 8) (atom "BROWSER_XDND_DROP")
            put32 b (p + 12) 0u
            put32 b (p + 16) 0u
            put32 b (p + 20) 0x100000u)
            (fun b o ->
                let kind = u32 b (o + 8)
                let length = int (u32 b (o + 16))
                log "property type=%d format=%d length=%d (try %d)" kind b.[o + 1] length tries
                if kind = 0u then
                    if tries < 100 then setTimeout 20 (fun () -> readDrop (tries + 1))
                    else
                        log "no selection data; drop abandoned"
                        finish false
                else
                    let text = Text.Encoding.UTF8.GetString(b, o + 32, length)
                    let paths = pathsOfUriList text
                    log "drop at %.0f,%.0f: %A" lastX lastY paths
                    finish (not paths.IsEmpty)
                    if not paths.IsEmpty then onDrop lastX lastY paths)
    let onMessage (b: byte[]) (o: int) : bool =
        let messageType = u32 b (o + 8)
        let l i = u32 b (o + 12 + 4 * i)
        if atoms.[0] = 0u || messageType = 0u then false
        elif messageType = atom "XdndEnter" then
            source <- l 0
            log "enter from 0x%x version %d" source (l 1 >>> 24)
            true
        elif messageType = atom "XdndPosition" then
            source <- l 0
            let rootX = int (l 2 >>> 16)
            let rootY = int (l 2 &&& 0xFFFFu)
            // TranslateCoordinates from the root window to ours.
            request 16 (fun b p ->
                b.[p] <- 40uy
                put16 b (p + 2) 4
                put32 b (p + 4) client.Setup.RootWindow
                put32 b (p + 8) window.WindowId
                put16 b (p + 12) rootX
                put16 b (p + 14) rootY)
                (fun r ro ->
                    lastX <- float (i16 r (ro + 12))
                    lastY <- float (i16 r (ro + 14))
                    log "position root %d,%d window %.0f,%.0f" rootX rootY lastX lastY)
            toSource "XdndStatus" [| window.WindowId; 1u; 0u; 0u; atom "XdndActionCopy" |]
            true
        elif messageType = atom "XdndLeave" then
            log "leave"
            source <- 0u
            true
        elif messageType = atom "XdndDrop" then
            source <- l 0
            log "drop from 0x%x" source
            // ConvertSelection of XdndSelection to text/uri-list into our property.
            send 24 (fun b p ->
                b.[p] <- 24uy
                put16 b (p + 2) 6
                put32 b (p + 4) window.WindowId
                put32 b (p + 8) (atom "XdndSelection")
                put32 b (p + 12) (atom "text/uri-list")
                put32 b (p + 16) (atom "BROWSER_XDND_DROP")
                put32 b (p + 20) (l 2))
            setTimeout 10 (fun () -> readDrop 0)
            true
        else false
    window.OnClientMessage <- Some (fun b o -> onMessage b o)
    // Intern the atoms, then advertise XdndAware = 5 on the window.
    let mutable pending = names.Length
    names |> Array.iteri (fun i name ->
        let bytes = Text.Encoding.ASCII.GetBytes name
        let padded = (bytes.Length + 3) &&& ~~~3
        request (8 + padded) (fun b p ->
            b.[p] <- 16uy
            put16 b (p + 2) (2 + padded / 4)
            put16 b (p + 4) bytes.Length
            Array.blit bytes 0 b (p + 8) bytes.Length)
            (fun r ro ->
                atoms.[i] <- u32 r (ro + 8)
                pending <- pending - 1
                if pending = 0 then
                    log "atoms %A" atoms
                    send 28 (fun b p ->
                        b.[p] <- 18uy
                        put16 b (p + 2) 7
                        put32 b (p + 4) window.WindowId
                        put32 b (p + 8) (atom "XdndAware")
                        put32 b (p + 12) (atom "ATOM")
                        b.[p + 16] <- 32uy
                        put32 b (p + 20) 1u
                        put32 b (p + 24) 5u)))

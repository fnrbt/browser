/// Async-aware image loader with caching.
/// First call returns Error "loading" (placeholder); when decode completes,
/// onImageReady triggers a redraw and the next paint gets the real framebuffer.
module Browser.ImageLoader

open System
open System.Collections.Concurrent
open Rbt.Renderer

type ImageCache = ConcurrentDictionary<string, Result<Framebuffer, string>>

let private cache = ImageCache()
/// Optional per-run byte source used by deterministic document replay.
let mutable private replayBytes: (string -> byte[]) option = None
let private replayCache = ImageCache()

let setReplayBytes source =
    replayCache.Clear()
    replayBytes <- source
    // The engine's completions came from the previous recording.
    Browser.ResourceStore.clear (Browser.ResourceStore.installed ())

/// True while a deterministic replay supplies the bytes: loads then complete at once.
let replaying () = replayBytes.IsSome


/// When true, loadImage blocks until the image is decoded (for headless rendering)
let mutable syncMode = false

/// Called (from a background thread) with the URL when a background load ends
/// without a decode, e.g. a failed download: loadImage now gives the final result.
/// Completed decodes are reported by Platform.ImageDecode's decoded listener.
let mutable onLoadSettled : string -> unit = ignore

let private undecoded = ConcurrentDictionary<string, Result<string * byte[], string>>()
let private httpLoadsInFlight = ConcurrentDictionary<string, byte>()

let private traceTimingEnabled () =
    Environment.GetEnvironmentVariable("BROWSER_TRACE_BROWSE_TIMING") = "1" ||
    Environment.GetEnvironmentVariable("BROWSER_TRACE_IMAGE_TIMING") = "1"

let private trimUrlForLog (url: string) =
    if String.IsNullOrEmpty(url) then url
    elif url.Length <= 160 then url
    else url.Substring(0, 157) + "..."

/// Guess file extension from URL path (strips query string) or Content-Type header
let private guessExtension (url: string) (contentType: string option) : string =
    // Check Content-Type first
    match contentType with
    | Some ct when ct.Contains("png") -> ".png"
    | Some ct when ct.Contains("jpeg") || ct.Contains("jpg") -> ".jpg"
    | Some ct when ct.Contains("gif") -> ".gif"
    | Some ct when ct.Contains("webp") -> ".webp"
    | Some ct when ct.Contains("svg") -> ".svg"
    | Some ct when ct.Contains("avif") -> ".avif"
    | Some ct when ct.Contains("ico") || ct.Contains("icon") -> ".ico"
    | Some ct when ct.Contains("bmp") -> ".bmp"
    | _ ->
        // Fall back to URL path extension
        let path =
            match Browser.WhatwgUrl.parse url None with
            | Some r -> Browser.WhatwgUrl.getPathname r
            | None -> url
        if path.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) then ".png"
        elif path.EndsWith(".jpg", System.StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", System.StringComparison.OrdinalIgnoreCase) then ".jpg"
        elif path.EndsWith(".gif", System.StringComparison.OrdinalIgnoreCase) then ".gif"
        elif path.EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase) then ".webp"
        elif path.EndsWith(".avif", System.StringComparison.OrdinalIgnoreCase) then ".avif"
        elif path.EndsWith(".svg", System.StringComparison.OrdinalIgnoreCase) then ".svg"
        elif path.EndsWith(".ico", System.StringComparison.OrdinalIgnoreCase) then ".ico"
        elif path.EndsWith(".bmp", System.StringComparison.OrdinalIgnoreCase) then ".bmp"
        else ".png"  // Default to .png so decoder tries to auto-detect

let private startHttpLoad (url: string) =
    if httpLoadsInFlight.TryAdd(url, 0uy) then
        cache.[url] <- Error "loading"
        let _ =
            backgroundTask {
                // Cache metadata and data-file lookups must not hold up a readiness query.
                do! System.Threading.Tasks.Task.Yield()
                let traceTiming = traceTimingEnabled()
                let sw = if traceTiming then Some (Diagnostics.Stopwatch.StartNew()) else None
                let logStage stage =
                    match sw with
                    | Some sw -> eprintfn "[browse-timing] image.%s=%dms url=%s" stage sw.ElapsedMilliseconds (trimUrlForLog url)
                    | None -> ()
                try
                    try
                        let! bytes, contentType = HttpFetch.fetchBytesWithContentTypeAsync url
                        logStage "fetch"
                        let rememberResponse () =
                            undecoded.[url] <- Ok (defaultArg contentType "", bytes)
                        if Platform.ImageDecode.requestDecodeBytes url bytes rememberResponse then
                            logStage "decodeQueued"
                        else
                            // The decoder already cached its initialization error.
                            rememberResponse()
                            onLoadSettled url
                    with ex ->
                        cache.[url] <- Error (sprintf "download failed: %s" ex.Message)
                        logStage "failed"
                        onLoadSettled url
                finally
                    let mutable ignored = 0uy
                    httpLoadsInFlight.TryRemove(url, &ignored) |> ignore
            }
        ()

/// Check if a URL points to an SVG file
let isSvgUrl (url: string) : bool =
    if url.StartsWith("data:image/svg+xml", System.StringComparison.OrdinalIgnoreCase) then true
    else
        let path =
            match Browser.WhatwgUrl.parse url None with
            | Some r -> Browser.WhatwgUrl.getPathname r
            | None -> url
        path.EndsWith(".svg", System.StringComparison.OrdinalIgnoreCase)

/// Cache for SVG text content
let private svgContentCache = ConcurrentDictionary<string, Result<string, string>>()

/// Extract local file path from a file:// URL, or return the string as-is
let private toLocalPath (url: string) : string =
    if url.StartsWith("file://") then
        try System.Uri(url).LocalPath
        with _ -> url
    else url

/// Load SVG content as text (for rendering through our own SVG pipeline)
let private loadSvgContentLive (url: string) : Result<string, string> =
    match svgContentCache.TryGetValue(url) with
    | true, result -> result
    | false, _ ->
        let result =
            if url.StartsWith("data:image/svg+xml", System.StringComparison.OrdinalIgnoreCase) then
                // data:image/svg+xml,<svg>...</svg> or data:image/svg+xml;base64,...
                let afterScheme = url.Substring(url.IndexOf(',') + 1)
                if url.Contains(";base64,") then
                    try Ok (System.Text.Encoding.UTF8.GetString(System.Convert.FromBase64String(afterScheme)))
                    with ex -> Error (sprintf "base64 decode failed: %s" ex.Message)
                else
                    try Ok (System.Uri.UnescapeDataString(afterScheme))
                    with ex -> Error (sprintf "data URI decode failed: %s" ex.Message)
            elif url.StartsWith("http://") || url.StartsWith("https://") then
                try Ok (HttpFetch.fetchString url)
                with ex -> Error (sprintf "download failed: %s" ex.Message)
            else
                try Ok (System.IO.File.ReadAllText(toLocalPath url))
                with ex -> Error (sprintf "read failed: %s" ex.Message)
        svgContentCache.[url] <- result
        result

/// Get the intrinsic dimensions of a cached image, if available.
let getImageSize (url: string) : (int * int) option =
    match cache.TryGetValue(url) with
    | true, Ok fb -> Some (fb.W, fb.H)
    | _ ->
        match Platform.ImageDecode.tryGetResult url with
        | Some (Ok fb) -> Some (fb.W, fb.H)
        | _ -> None

/// Optional filter function — set by BrowserApp to check adblock before image fetch
let mutable imageFilter : (string -> bool) option = None

let private decodeSvgDataUrl (url: string) : Result<string * byte[], string> =
    let comma = url.IndexOf(',')
    if comma < 0 then Error "download failed: Invalid data URL"
    else
        try
            let metadata = url.Substring("data:".Length, comma - "data:".Length)
            let payload = url.Substring(comma + 1)
            let parts = metadata.Split([| ';' |], StringSplitOptions.None)
            let isBase64 =
                parts
                |> Array.exists (fun part -> part.Equals("base64", StringComparison.OrdinalIgnoreCase))
            let firstPart = if parts.Length > 0 then parts.[0] else ""
            let parameters =
                parts
                |> Array.skip (if parts.Length > 0 then 1 else 0)
                |> Array.filter (fun part ->
                    not (String.IsNullOrWhiteSpace part)
                    && not (part.Equals("base64", StringComparison.OrdinalIgnoreCase)))
            let contentTypeParts =
                if String.IsNullOrWhiteSpace firstPart then [| "image/svg+xml" |]
                else Array.append [| firstPart |] parameters
            let decodedPayload = Uri.UnescapeDataString(payload)
            let bytes =
                if isBase64 then Convert.FromBase64String(decodedPayload)
                else Text.Encoding.UTF8.GetBytes(decodedPayload)
            Ok (String.Join(";", contentTypeParts), bytes)
        with ex ->
            Error (sprintf "download failed: %s" ex.Message)

/// Load image from URL or file path (async-aware with cache).
let private loadImageLive (url: string) : Result<Framebuffer, string> =
    // Check adblock filter before loading
    match imageFilter with
    | Some filter when not (filter url) ->
        Error "blocked"
    | _ ->
    // Check decoder cache first (completed async decodes land here)
    match Platform.ImageDecode.tryGetResult url with
    | Some result ->
        cache.[url] <- result
        result
    | None ->
        // Check local cache (for "loading" placeholders and prior results)
        match cache.TryGetValue(url) with
        | true, result -> result
        | false, _ ->
            // First request — start async decode
            printfn "Loading image: %s" url
            let isHttp = url.StartsWith("http://") || url.StartsWith("https://")
            let isSvgDataUrl = url.StartsWith("data:image/svg+xml", StringComparison.OrdinalIgnoreCase)
            if isHttp && not syncMode then
                startHttpLoad url
                Error "loading"
            elif isSvgDataUrl && not syncMode then
                match decodeSvgDataUrl url with
                | Error reason ->
                    let result = Error reason
                    cache.[url] <- result
                    result
                | Ok (contentType, bytes) ->
                    let rememberResponse () =
                        undecoded.[url] <- Ok (contentType, bytes)
                    if Platform.ImageDecode.requestDecodeBytes url bytes rememberResponse then
                        cache.[url] <- Error "loading"
                    else
                        // The decoder already cached its initialization error.
                        rememberResponse()
                        onLoadSettled url
                    Error "loading"
            elif syncMode then
                try
                    let result =
                        if isHttp then
                            let bytes, contentType = HttpFetch.fetchBytesWithContentType url
                            let decoded = Platform.ImageDecode.decodeBytesToFramebuffer bytes
                            match decoded with
                            | Ok _ -> ()
                            | Error _ -> undecoded.[url] <- Ok (defaultArg contentType "", bytes)
                            decoded
                        elif isSvgDataUrl then
                            match decodeSvgDataUrl url with
                            | Error reason -> Error reason
                            | Ok (contentType, bytes) ->
                                let decoded = Platform.ImageDecode.decodeBytesToFramebuffer bytes
                                match decoded with
                                | Ok _ -> ()
                                | Error _ -> undecoded.[url] <- Ok (contentType, bytes)
                                decoded
                        else
                            let path = HttpFetch.fetchToFile url
                            if String.IsNullOrEmpty(path) then Error "download failed"
                            else Platform.ImageDecode.decodeToFramebuffer path
                    cache.[url] <- result
                    result
                with ex ->
                    let result = Error (sprintf "download failed: %s" ex.Message)
                    cache.[url] <- result
                    result
            else
                match HttpFetch.tryGetCachedFile url with
                | Some path when path <> "" ->
                    if Platform.ImageDecode.requestDecode url path 4096 4096 4uy 50uy 50uy then
                        cache.[url] <- Error "loading"
                    Error "loading"
                | _ -> Error "download failed"
let loadSvgContent url =
    match replayBytes with
    | Some read -> Ok (System.Text.Encoding.UTF8.GetString(read url))
    | None -> loadSvgContentLive url

let loadImage url =
    match replayBytes with
    | Some read ->
        replayCache.GetOrAdd(url, fun key -> Platform.ImageDecode.decodeBytesToFramebuffer (read key))
    | None -> loadImageLive url


/// Extract an SVG's intrinsic pixel size from its root <svg> tag: the width and
/// height attributes when both are unit-less/px, otherwise the viewBox extent.
/// Used so an <img src="*.svg"> derives its auto dimension from the SVG's aspect
/// ratio (the raster bitmap cache knows nothing about SVGs).
let private svgIntrinsicSize (svgText: string) : (int * int) option =
    let isWs (c: char) = c = ' ' || c = '\t' || c = '\r' || c = '\n' || c = '\f'
    let isWordChar (c: char) = System.Char.IsLetterOrDigit(c) || c = '_'
    let rec findSvgTag (pos: int) =
        let idx = svgText.IndexOf("<svg", pos, System.StringComparison.OrdinalIgnoreCase)
        if idx < 0 then None
        else
            let after = idx + 4
            if after >= svgText.Length || not (isWordChar svgText.[after]) then
                let closeIdx = svgText.IndexOf('>', after)
                if closeIdx >= after then Some (svgText.Substring(after, closeIdx - after)) else None
            else
                findSvgTag after
    let tryAttr (attrStr: string) (name: string) : string option =
        let mutable pos = 0
        let mutable found = None
        while found.IsNone && pos < attrStr.Length do
            let idx = attrStr.IndexOf(name, pos, System.StringComparison.OrdinalIgnoreCase)
            if idx < 0 then
                pos <- attrStr.Length
            else
                let leftOk = idx = 0 || isWs attrStr.[idx - 1]
                let mutable p = idx + name.Length
                while p < attrStr.Length && isWs attrStr.[p] do p <- p + 1
                if leftOk && p < attrStr.Length && attrStr.[p] = '=' then
                    p <- p + 1
                    while p < attrStr.Length && isWs attrStr.[p] do p <- p + 1
                    if p < attrStr.Length && (attrStr.[p] = '"' || attrStr.[p] = '\'') then
                        let q = attrStr.[p]
                        let vStart = p + 1
                        let vEnd = attrStr.IndexOf(q, vStart)
                        if vEnd >= vStart then
                            found <- Some (attrStr.Substring(vStart, vEnd - vStart))
                        else
                            pos <- attrStr.Length
                    else
                        pos <- idx + name.Length
                else
                    pos <- idx + name.Length
        found
    match findSvgTag 0 with
    | None -> None
    | Some attrStr ->
        let px name =
            tryAttr attrStr name
            |> Option.bind (fun v ->
                match System.Double.TryParse(v.Trim().Replace("px", "")) with
                | true, n when n > 0.0 -> Some n
                | _ -> None)
        match px "width", px "height" with
        | Some w, Some h -> Some (int (round w), int (round h))
        | _ ->
            tryAttr attrStr "viewBox"
            |> Option.bind Browser.Svg.parseViewBox
            |> Option.bind (fun vb ->
                if vb.Width > 0.0 && vb.Height > 0.0 then Some (int (round vb.Width), int (round vb.Height)) else None)

/// Intrinsic-size lookup used by layout to derive an <img>'s auto dimension from
/// its aspect ratio. SVGs resolve their ratio from the SVG markup (viewBox /
/// width / height). For raster images in synchronous (headless) mode there is no
/// second layout pass after decode, so force the (cached) decode here — otherwise
/// the first and only layout sees no intrinsic size, falls back to a default
/// height, and paint stretches the bitmap to fill the wrong-aspect box. In async
/// mode this stays non-blocking; a relayout fires when the decode completes.
let private getImageSizeForLayoutLive (url: string) : (int * int) option =
    match getImageSize url with
    | Some sz -> Some sz
    | None ->
        if isSvgUrl url then
            match loadSvgContent url with
            | Ok text -> svgIntrinsicSize text
            | Error _ -> None
        elif syncMode then
            match loadImage url with
            | Ok fb -> Some (fb.W, fb.H)
            | Error _ -> None
        else None
let getImageSizeForLayout url =
    match replayBytes with
    | None -> getImageSizeForLayoutLive url
    | Some _ when isSvgUrl url ->
        match loadSvgContent url with
        | Ok text -> svgIntrinsicSize text
        | Error _ -> None
    | Some _ ->
        match loadImage url with
        | Ok fb -> Some (fb.W, fb.H)
        | Error _ -> None


/// Called (from a background thread) when a resource load the engine asked for has finished
/// outside the decoder (Platform.ImageDecode's listener reports decodes): the host delivers it
/// into the engine's store at its next settle.
let mutable onResourceReady : unit -> unit = ignore

/// An image resource as the host loaded it.
type ImageResource =
    | LoadedImage of Framebuffer
    /// Not decodable here: the content type ("" when unknown) and the bytes.
    | UndecodedImage of contentType: string * bytes: byte[]
    | FailedImage of string

let private undecodedInFlight = ConcurrentDictionary<string, byte>()

let private fetchUndecoded (url: string) : Result<string * byte[], string> =
    try
        let bytes, contentType = HttpFetch.fetchBytesWithContentType url
        Ok (defaultArg contentType "", bytes)
    with ex -> Error (sprintf "download failed: %s" ex.Message)

let private undecodedResource (url: string) : ImageResource option =
    let outcome result =
        match result with
        | Ok (contentType, bytes) -> UndecodedImage (contentType, bytes)
        | Error reason -> FailedImage reason
    match undecoded.TryGetValue url with
    | true, result -> Some (outcome result)
    | _ when syncMode ->
        let result = fetchUndecoded url
        undecoded.[url] <- result
        Some (outcome result)
    | _ ->
        if undecodedInFlight.TryAdd(url, 0uy) then
            backgroundTask {
                do! System.Threading.Tasks.Task.Yield()
                let! result = task {
                    try
                        let! bytes, contentType = HttpFetch.fetchBytesWithContentTypeAsync url
                        return Ok (defaultArg contentType "", bytes)
                    with ex -> return Error (sprintf "download failed: %s" ex.Message)
                }
                undecoded.[url] <- result
                let mutable ignored = 0uy
                undecodedInFlight.TryRemove(url, &ignored) |> ignore
                onResourceReady ()
            } |> ignore
        None

/// The engine's request for an image resource, without blocking (except in synchronous mode and
/// replay): None while it loads. A response the decoder rejects (an SVG document, an unsupported
/// format) comes back as its bytes; the engine decides what it is.
let tryLoadImageResource (url: string) : ImageResource option =
    match replayBytes with
    | Some read ->
        match (try Ok (read url) with ex -> Error ex.Message) with
        | Error reason -> Some (FailedImage reason)
        | Ok bytes ->
            match loadImage url with
            | Ok fb -> Some (LoadedImage fb)
            | Error _ -> Some (UndecodedImage ("", bytes))
    | None ->
        match loadImageLive url with
        | Ok fb -> Some (LoadedImage fb)
        | Error "loading" -> None
        | Error "blocked" -> Some (FailedImage "blocked")
        // The response did not arrive (an HTTP error status, a network failure): it fails as it
        // is. Fetching it again for its bytes would be a second request (one a server may not
        // answer the same way, or at all).
        | Error reason when reason.StartsWith "download failed" -> Some (FailedImage reason)
        | Error _ -> undecodedResource url

/// Drop cached entries for url across ImageLoader and Platform.ImageDecode. Any native memfd
/// lease stays alive via the ephemeron lease table until no live DrawImage/frame references it.
let evict (url: string) : unit =
    let mutable ignoredResult = Unchecked.defaultof<Result<Framebuffer, string>>
    cache.TryRemove(url, &ignoredResult) |> ignore
    replayCache.TryRemove(url, &ignoredResult) |> ignore
    let mutable ignoredUndecoded = Unchecked.defaultof<Result<string * byte[], string>>
    undecoded.TryRemove(url, &ignoredUndecoded) |> ignore
    let mutable ignoredSvg = Unchecked.defaultof<Result<string, string>>
    svgContentCache.TryRemove(url, &ignoredSvg) |> ignore
    Platform.ImageDecode.evict url

/// `tryLoadImageResource` as the engine's completion.
let tryLoadResource (url: string) : Browser.ResourceStore.ImageCompletion option =
    tryLoadImageResource url
    |> Option.map (fun resource ->
        match resource with
        | LoadedImage fb -> Browser.ResourceStore.Decoded (Browser.ImageHandles.ofFramebuffer fb)
        | UndecodedImage (contentType, bytes) ->
            Browser.ResourceStore.Undecoded (contentType, System.Text.Encoding.UTF8.GetString bytes)
        | FailedImage reason -> Browser.ResourceStore.LoadFailed reason)

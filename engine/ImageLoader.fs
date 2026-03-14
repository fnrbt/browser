/// Async-aware image loader with caching.
/// First call returns Error "loading" (placeholder); when decode completes,
/// onImageReady triggers a redraw and the next paint gets the real framebuffer.
module Browser.ImageLoader

open System.Collections.Concurrent
open Renderer

type ImageCache = ConcurrentDictionary<string, Result<Framebuffer, string>>

let private cache = ImageCache()

/// When true, loadImage blocks until the image is decoded (for headless rendering)
let mutable syncMode = false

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
        let path = try System.Uri(url).AbsolutePath with _ -> url
        if path.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) then ".png"
        elif path.EndsWith(".jpg", System.StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", System.StringComparison.OrdinalIgnoreCase) then ".jpg"
        elif path.EndsWith(".gif", System.StringComparison.OrdinalIgnoreCase) then ".gif"
        elif path.EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase) then ".webp"
        elif path.EndsWith(".avif", System.StringComparison.OrdinalIgnoreCase) then ".avif"
        elif path.EndsWith(".svg", System.StringComparison.OrdinalIgnoreCase) then ".svg"
        elif path.EndsWith(".ico", System.StringComparison.OrdinalIgnoreCase) then ".ico"
        elif path.EndsWith(".bmp", System.StringComparison.OrdinalIgnoreCase) then ".bmp"
        else ".png"  // Default to .png so decoder tries to auto-detect

/// Download a URL to a local file via the HTTP cache, returning the file path
let private downloadToLocal (url: string) : string =
    HttpFetch.fetchToFile url

/// Check if a URL points to an SVG file
let isSvgUrl (url: string) : bool =
    if url.StartsWith("data:image/svg+xml", System.StringComparison.OrdinalIgnoreCase) then true
    else
        let path = try System.Uri(url).AbsolutePath with _ -> url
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
let loadSvgContent (url: string) : Result<string, string> =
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

// Wire up image size lookup for layout's aspect ratio calculation
do Browser.IncrementalLayout.imageSizeLookup <- Some getImageSize

/// Optional filter function — set by BrowserApp to check adblock before image fetch
let mutable imageFilter : (string -> bool) option = None

/// Load image from URL or file path (async-aware with cache).
let loadImage (url: string) : Result<Framebuffer, string> =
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
            let filePath =
                if url.StartsWith("http://") || url.StartsWith("https://") then
                    try downloadToLocal url
                    with ex ->
                        let err = sprintf "download failed: %s" ex.Message
                        cache.[url] <- Error err
                        ""
                else toLocalPath url
            if filePath <> "" then
                // Max target size that fits in a decoder slot (16MB / 4 bytes = 2048x2048)
                let maxDim = 2048
                if syncMode then
                    // Synchronous: decode and wait for result
                    let result = Platform.ImageDecode.decodeToFramebuffer filePath
                    cache.[url] <- result
                    result
                else
                    // Async: start decode, return placeholder
                    // Use scale_down (fit=4) so images larger than maxDim are downscaled to fit
                    let submitted = Platform.ImageDecode.requestDecode url filePath maxDim maxDim 4uy 50uy 50uy
                    if submitted then
                        cache.[url] <- Error "loading"
                    // else: don't cache — next paint will retry
                    Error "loading"
            else
                // Download failed — error already stored in cache
                match cache.TryGetValue(url) with
                | true, err -> err
                | _ -> Error "download failed"

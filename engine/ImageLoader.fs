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
    | Some ct when ct.Contains("ico") || ct.Contains("icon") -> ".ico"
    | Some ct when ct.Contains("bmp") -> ".bmp"
    | _ ->
        // Fall back to URL path extension
        let path = try System.Uri(url).AbsolutePath with _ -> url
        if path.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) then ".png"
        elif path.EndsWith(".jpg", System.StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", System.StringComparison.OrdinalIgnoreCase) then ".jpg"
        elif path.EndsWith(".gif", System.StringComparison.OrdinalIgnoreCase) then ".gif"
        elif path.EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase) then ".webp"
        elif path.EndsWith(".svg", System.StringComparison.OrdinalIgnoreCase) then ".svg"
        elif path.EndsWith(".ico", System.StringComparison.OrdinalIgnoreCase) then ".ico"
        elif path.EndsWith(".bmp", System.StringComparison.OrdinalIgnoreCase) then ".bmp"
        else ".png"  // Default to .png so decoder tries to auto-detect

/// Download a URL to a temporary file, returning the temp path
let private downloadToTemp (url: string) : string =
    use client = new System.Net.Http.HttpClient()
    client.Timeout <- System.TimeSpan.FromSeconds(8.0)
    client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (compatible; BrowserBrowser/1.0)")
    let response = client.GetAsync(url).Result
    response.EnsureSuccessStatusCode() |> ignore
    let contentType =
        if response.Content.Headers.ContentType <> null then
            Some (response.Content.Headers.ContentType.MediaType)
        else None
    let bytes = response.Content.ReadAsByteArrayAsync().Result
    let ext = guessExtension url contentType
    let tempPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), System.Guid.NewGuid().ToString("N") + ext)
    System.IO.File.WriteAllBytes(tempPath, bytes)
    tempPath

/// Check if a URL points to an SVG file
let isSvgUrl (url: string) : bool =
    let path = try System.Uri(url).AbsolutePath with _ -> url
    path.EndsWith(".svg", System.StringComparison.OrdinalIgnoreCase)

/// Cache for SVG text content
let private svgContentCache = ConcurrentDictionary<string, Result<string, string>>()

/// Load SVG content as text (for rendering through our own SVG pipeline)
let loadSvgContent (url: string) : Result<string, string> =
    match svgContentCache.TryGetValue(url) with
    | true, result -> result
    | false, _ ->
        let result =
            if url.StartsWith("http://") || url.StartsWith("https://") then
                try
                    use client = new System.Net.Http.HttpClient()
                    client.Timeout <- System.TimeSpan.FromSeconds(8.0)
                    client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (compatible; BrowserBrowser/1.0)")
                    Ok (client.GetStringAsync(url).Result)
                with ex -> Error (sprintf "download failed: %s" ex.Message)
            else
                try Ok (System.IO.File.ReadAllText(url))
                with ex -> Error (sprintf "read failed: %s" ex.Message)
        svgContentCache.[url] <- result
        result

/// Load image from URL or file path (async-aware with cache).
let loadImage (url: string) : Result<Framebuffer, string> =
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
                    try downloadToTemp url
                    with ex ->
                        let err = sprintf "download failed: %s" ex.Message
                        cache.[url] <- Error err
                        ""
                else url
            if filePath <> "" then
                if syncMode then
                    // Synchronous: decode and wait for result
                    let result = Platform.ImageDecode.decodeToFramebuffer filePath
                    cache.[url] <- result
                    result
                else
                    // Async: start decode, return placeholder
                    Platform.ImageDecode.requestDecode url filePath 0 0 0uy 50uy 50uy
                    cache.[url] <- Error "loading"
                    Error "loading"
            else
                // Download failed — error already stored in cache
                match cache.TryGetValue(url) with
                | true, err -> err
                | _ -> Error "download failed"

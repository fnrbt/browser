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

/// Download a URL to a temporary file, returning the temp path
let private downloadToTemp (url: string) : string =
    use client = new System.Net.Http.HttpClient()
    client.Timeout <- System.TimeSpan.FromSeconds(10.0)
    let bytes = client.GetByteArrayAsync(url).Result
    let ext =
        if url.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) then ".png"
        elif url.EndsWith(".jpg", System.StringComparison.OrdinalIgnoreCase) || url.EndsWith(".jpeg", System.StringComparison.OrdinalIgnoreCase) then ".jpg"
        elif url.EndsWith(".gif", System.StringComparison.OrdinalIgnoreCase) then ".gif"
        elif url.EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase) then ".webp"
        elif url.EndsWith(".svg", System.StringComparison.OrdinalIgnoreCase) then ".svg"
        else ".img"
    let tempPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), System.Guid.NewGuid().ToString("N") + ext)
    System.IO.File.WriteAllBytes(tempPath, bytes)
    tempPath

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
                        Error err |> ignore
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
                Error "no file"

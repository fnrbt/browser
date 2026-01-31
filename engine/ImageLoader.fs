/// HTTP image loader with caching
module Browser.ImageLoader

open SkiaSharp
open System.Collections.Concurrent

type ImageCache = ConcurrentDictionary<string, Result<SKBitmap, string>>

let private cache = ImageCache()

/// Load image from URL or file path (cached)
let loadImage (url: string) : Result<SKBitmap, string> =
    let loader (urlKey: string) : Result<SKBitmap, string> =
        try
            printfn "Loading image: %s" urlKey

            // Check if it's a URL or a file path
            let bytes : byte[] =
                if urlKey.StartsWith("http://") || urlKey.StartsWith("https://") then
                    // HTTP/HTTPS URL
                    use client = new System.Net.Http.HttpClient()
                    client.Timeout <- System.TimeSpan.FromSeconds(10.0)
                    client.GetByteArrayAsync(urlKey).Result
                else
                    // Local file path
                    System.IO.File.ReadAllBytes(urlKey)

            let bitmap : SKBitmap = SKBitmap.Decode(bytes)
            if isNull bitmap then
                Error $"Failed to decode image: {urlKey}"
            else
                printfn "Image loaded: %dx%d - %s" bitmap.Width bitmap.Height urlKey
                Ok bitmap
        with ex ->
            Error $"Failed to load image {urlKey}: {ex.Message}"

    cache.GetOrAdd(url, System.Func<string, Result<SKBitmap, string>>(loader))

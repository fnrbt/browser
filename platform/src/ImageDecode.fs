/// Image decoding off the UI thread with managed Rbt.Image and an isolated
/// native worker for AVIF and JPEG XL.
/// Requests are queued and decoded by background worker threads; results land in a cache
/// keyed by URL and the onImageReady callback asks for a redraw, as before.
/// Pixels are BGRA premultiplied (Rbt.Renderer's framebuffer format).
module Platform.ImageDecode

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open Rbt.Renderer
open Rbt.Image

type private EncodedImage =
    | LocalFile of string
    | Download of byte[] * (unit -> unit)

type private Request =
    { Url: string
      Source: EncodedImage
      TargetW: int
      TargetH: int
      Fit: byte }

/// Largest image (pixels) decoded; larger ones are an error, as browsers refuse
/// absurd sizes. 16384 x 16384.
let private maxPixels = 268_435_456L

let private cache = ConcurrentDictionary<string, Result<Framebuffer, string>>()
let private pending = ConcurrentDictionary<string, byte>()
let private queue = new BlockingCollection<Request>(ConcurrentQueue<Request>())
let mutable private onReady: unit -> unit = ignore
let mutable private onDecoded: string -> unit = ignore
let mutable private started = 0

let private describe (e: DecodeError) =
    match e with
    | UnsupportedFormat ImageFormat.Unknown -> "unsupported format"
    | UnsupportedFormat f -> sprintf "unsupported format: %s" ((sprintf "%A" f).ToLowerInvariant())
    | UnsupportedFeature what -> sprintf "unsupported image feature: %s" what
    | InvalidData what -> sprintf "corrupt image: %s" what
    | Truncated -> "truncated image"
    | LimitExceeded what -> sprintf "image too large: %s" what
    | InternalError what -> sprintf "image decoder error: %s" what

let private looksLikeJxl (data: byte[]) =
    (data.Length >= 2 && data.[0] = 0xFFuy && data.[1] = 0x0Auy)
    || (data.Length >= 12
        && data.[0] = 0uy && data.[1] = 0uy && data.[2] = 0uy && data.[3] = 0x0Cuy
        && data.[4] = byte 'J' && data.[5] = byte 'X' && data.[6] = byte 'L' && data.[7] = byte ' '
        && data.[8] = 0x0Duy && data.[9] = 0x0Auy && data.[10] = 0x87uy && data.[11] = 0x0Auy)

let private looksLikeAvif (data: byte[]) =
    data.Length >= 12
    && data.[4] = byte 'f' && data.[5] = byte 't' && data.[6] = byte 'y' && data.[7] = byte 'p'
    && (
        (data.[8] = byte 'a' && data.[9] = byte 'v' && data.[10] = byte 'i' && (data.[11] = byte 'f' || data.[11] = byte 's'))
        || (data.[8] = byte 'm' && data.[9] = byte 'i' && data.[10] = byte 'f' && data.[11] = byte '1')
    )

let private decodeNativeLease format data : Result<Framebuffer * IDisposable option, string> =
    try
        let lease = MediaWorker.decodeImageLease data
        if lease.IsNative then Ok (lease.Framebuffer, Some (lease :> IDisposable))
        else Ok (lease.Framebuffer, None)
    with ex -> Error (sprintf "%s decode failed: %s" format ex.Message)

/// Decode recorded bytes with the same size and format handling as file decoding.
/// Managed Rbt.Image results wrap their pixel array zero-copy via Framebuffer.ofArray;
/// native AVIF/JXL results decode directly into a pooled memfd Framebuffer.fromNative lease.
let private decodeBytesCore (data: byte[]) (targetW: int) (targetH: int) (fit: byte) : Result<Framebuffer * IDisposable option, string> =
    let maxW, maxH =
        match fit with
        | 3uy -> 0, 0
        | 2uy when targetW > 0 && targetH > 0 ->
            // Cover: the scale is set by the axis that needs more pixels.
            match ImageDecoder.Probe data with
            | Ok info when info.Width > 0 && info.Height > 0 ->
                let s = max (float targetW / float info.Width) (float targetH / float info.Height)
                if s >= 1.0 then 0, 0
                else int (ceil (float info.Width * s)), int (ceil (float info.Height * s))
            | _ -> targetW, targetH
        | _ -> targetW, targetH
    let options =
        { DecodeOptions.Default with
            MaxWidth = max 0 maxW
            MaxHeight = max 0 maxH
            Limits = { DecodeLimits.Default with MaxPixels = maxPixels } }
    match ImageDecoder.Decode(data, options) with
    | Ok img ->
        let b = img.Frames.[0].Bitmap
        Ok (Framebuffer.ofArray b.Pixels b.Width b.Height, None)
    | Error (UnsupportedFormat ImageFormat.Avif) -> decodeNativeLease "AVIF" data
    | Error (UnsupportedFormat _) when looksLikeAvif data -> decodeNativeLease "AVIF" data
    | Error _ when looksLikeJxl data -> decodeNativeLease "JPEG XL" data
    | Error e -> Error (describe e)

let private decodeBytes (data: byte[]) (targetW: int) (targetH: int) (fit: byte) : Result<Framebuffer, string> =
    decodeBytesCore data targetW targetH fit |> Result.map fst

/// Decode bytes synchronously returning a disposable lease when backed by a native memfd slot
/// (None for managed array-backed images). Disposing the lease returns the slot immediately.
let decodeBytesToLease (data: byte[]) : Result<Framebuffer * IDisposable option, string> =
    decodeBytesCore data 4096 4096 4uy

/// Decode bytes synchronously without using the process-wide URL cache.
let decodeBytesToFramebuffer (data: byte[]) : Result<Framebuffer, string> =
    decodeBytes data 4096 4096 4uy

/// Decode a file. `fit`: 0=fill 1=contain 2=cover 3=none 4=scale_down.
let private decodeFile (path: string) (targetW: int) (targetH: int) (fit: byte) : Result<Framebuffer, string> =
    match (try Ok (File.ReadAllBytes path) with ex -> Error (sprintf "failed to read file: %s" ex.Message)) with
    | Error e -> Error e
    | Ok data -> decodeBytes data targetW targetH fit

let private worker () =
    for req in queue.GetConsumingEnumerable() do
        let result =
            try
                match req.Source with
                | LocalFile path -> decodeFile path req.TargetW req.TargetH req.Fit
                | Download (data, _) -> decodeBytes data req.TargetW req.TargetH req.Fit
            with ex -> Error (sprintf "image decoder error: %s" ex.Message)
        // Publish the original response for the SVG fallback before making a
        // decode failure visible to the resource polling thread.
        match req.Source, result with
        | Download (_, onRejected), Error _ -> onRejected()
        | _ -> ()
        cache.[req.Url] <- result
        let mutable ignored = 0uy
        pending.TryRemove(req.Url, &ignored) |> ignore
        try onDecoded req.Url with ex -> eprintfn "[image-decode] onDecoded failed: %s" ex.Message
        try onReady () with ex -> eprintfn "[image-decode] onImageReady failed: %s" ex.Message

/// Start the decode workers. Call once at startup. onImageReady is called from a
/// background thread when a decode completes.
let init (onImageReady: unit -> unit) =
    onReady <- onImageReady
    if Interlocked.Exchange(&started, 1) = 0 then
        let workers = max 1 (min 4 (Environment.ProcessorCount / 2))
        for i in 1 .. workers do
            let t = Thread(worker, 64 * 1024 * 1024)
            t.IsBackground <- true
            t.Name <- sprintf "image-decode-%d" i
            t.Start()

/// Called from a decode worker with the request URL each time a decode completes
/// (result in the cache, Ok or Error). One listener: the image-element load tracker.
let setDecodedListener (listener: string -> unit) = onDecoded <- listener

let private enqueue url source targetW targetH fit =
    if started = 0 then
        cache.[url] <- Error "decoder not initialized"
        false
    elif cache.ContainsKey url || not (pending.TryAdd(url, 0uy)) then true
    else
        queue.Add { Url = url; Source = source; TargetW = targetW; TargetH = targetH; Fit = fit }
        true

/// Start an async file decode. Crop arguments are accepted for compatibility.
let requestDecode (url: string) (filePath: string) (targetW: int) (targetH: int) (fit: byte) (_cropX: byte) (_cropY: byte) : bool =
    enqueue url (LocalFile filePath) targetW targetH fit

/// Decode the already fetched response. The HTTP cache need not retain its body.
let requestDecodeBytes url bytes onRejected =
    enqueue url (Download (bytes, onRejected)) 4096 4096 4uy

/// Check the cache for a previously decoded image.
let tryGetResult (url: string) : Result<Framebuffer, string> option =
    match cache.TryGetValue url with
    | true, r -> Some r
    | false, _ -> None

/// True while decodes are queued or running.
let hasPending () : bool = not pending.IsEmpty

/// True when the framebuffer is backed by an active native MediaWorker memfd lease.
let isNativeFramebuffer (fb: Framebuffer) : bool =
    MediaWorker.isNativeFramebuffer fb

/// Retains a native lease reference for fb if one exists (None for managed array-backed images).
let tryRetainLease (fb: Framebuffer) : IDisposable option =
    MediaWorker.tryRetainFramebuffer fb

/// Explicitly releases a caller's lease reference for fb. Only call when no live DrawImage
/// or frame can reference fb after this release.
let tryReleaseFramebuffer (fb: Framebuffer) : bool =
    MediaWorker.tryReleaseFramebuffer fb

/// Drop a cached URL entry so any backing native lease is reclaimed safely once no live
/// DrawImage, frame, or caller still references the Framebuffer.
let evict (url: string) : unit =
    let mutable ignored = Unchecked.defaultof<Result<Framebuffer, string>>
    cache.TryRemove(url, &ignored) |> ignore

/// Decode synchronously on the calling thread (blocks; cached by path).
/// Used by headless rendering and tests that don't run the async loop.
let decodeToFramebuffer (imagePath: string) : Result<Framebuffer, string> =
    match tryGetResult imagePath with
    | Some result -> result
    | None ->
        let result = decodeFile imagePath 4096 4096 4uy
        cache.[imagePath] <- result
        result

/// Image decoding off the UI thread with Rbt.Image (managed code; no helper process).
/// Requests are queued and decoded by background worker threads; results land in a cache
/// keyed by URL and the onImageReady callback asks for a redraw, as before.
/// Pixels are BGRA premultiplied (Rbt.Renderer's framebuffer format).
/// Formats Rbt.Image does not decode (AVIF, anything unrecognised) give
/// Error "unsupported format ...": the caller shows them as a broken image.
module Platform.ImageDecode

open System
open System.Collections.Concurrent
open System.IO
open System.Runtime.InteropServices
open System.Threading
open Rbt.Renderer
open Rbt.Image

#nowarn "9"

module private NativeHeif =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type HeifError =
        val mutable Code: int
        val mutable Subcode: int
        val mutable Message: nativeint

    [<DllImport("libheif.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint heif_context_alloc()

    [<DllImport("libheif.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern void heif_context_free(nativeint ctx)

    [<DllImport("libheif.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern HeifError heif_context_read_from_memory_without_copy(nativeint ctx, nativeint mem, unativeint size, nativeint options)

    [<DllImport("libheif.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern HeifError heif_context_get_primary_image_handle(nativeint ctx, nativeint& handle)

    [<DllImport("libheif.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern int heif_image_handle_get_width(nativeint handle)

    [<DllImport("libheif.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern int heif_image_handle_get_height(nativeint handle)

    [<DllImport("libheif.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern HeifError heif_decode_image(nativeint handle, nativeint& img, int colorspace, int chroma, nativeint options)

    [<DllImport("libheif.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint heif_image_get_plane_readonly(nativeint img, int channel, int& stride)

    [<DllImport("libheif.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern void heif_image_release(nativeint img)

    [<DllImport("libheif.so.1", CallingConvention = CallingConvention.Cdecl)>]
    extern void heif_image_handle_release(nativeint handle)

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

module private NativeJxl =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type JxlPixelFormat =
        val mutable NumChannels: uint32
        val mutable DataType: int
        val mutable Endianness: int
        val mutable Align: unativeint

    [<DllImport("libjxl.so.0.11", CallingConvention = CallingConvention.Cdecl)>]
    extern nativeint JxlDecoderCreate(nativeint memoryManager)

    [<DllImport("libjxl.so.0.11", CallingConvention = CallingConvention.Cdecl)>]
    extern unit JxlDecoderDestroy(nativeint dec)

    [<DllImport("libjxl.so.0.11", CallingConvention = CallingConvention.Cdecl)>]
    extern int JxlDecoderSubscribeEvents(nativeint dec, int eventsWanted)

    [<DllImport("libjxl.so.0.11", CallingConvention = CallingConvention.Cdecl)>]
    extern int JxlDecoderSetInput(nativeint dec, nativeint data, unativeint size)

    [<DllImport("libjxl.so.0.11", CallingConvention = CallingConvention.Cdecl)>]
    extern unit JxlDecoderCloseInput(nativeint dec)

    [<DllImport("libjxl.so.0.11", CallingConvention = CallingConvention.Cdecl)>]
    extern int JxlDecoderProcessInput(nativeint dec)

    [<DllImport("libjxl.so.0.11", CallingConvention = CallingConvention.Cdecl)>]
    extern int JxlDecoderGetBasicInfo(nativeint dec, nativeint info)

    [<DllImport("libjxl.so.0.11", CallingConvention = CallingConvention.Cdecl)>]
    extern int JxlDecoderImageOutBufferSize(nativeint dec, JxlPixelFormat& format, unativeint& size)

    [<DllImport("libjxl.so.0.11", CallingConvention = CallingConvention.Cdecl)>]
    extern int JxlDecoderSetImageOutBuffer(nativeint dec, JxlPixelFormat& format, nativeint buffer, unativeint size)

let private packRgbaRow (rowBuf: byte[]) (srcOffset: int) (pixels: uint32[]) (dstOffset: int) (w: int) =
    for x = 0 to w - 1 do
        let i = srcOffset + x * 4
        let r = rowBuf.[i]
        let g = rowBuf.[i + 1]
        let b = rowBuf.[i + 2]
        let a = rowBuf.[i + 3]
        if a = 255uy then
            pixels.[dstOffset + x] <- Pixel.pack b g r 255uy
        elif a = 0uy then
            pixels.[dstOffset + x] <- 0u
        else
            let ai = int a
            let pr = byte ((int r * ai + 127) / 255)
            let pg = byte ((int g * ai + 127) / 255)
            let pb = byte ((int b * ai + 127) / 255)
            pixels.[dstOffset + x] <- Pixel.pack pb pg pr a

let private looksLikeJxl (data: byte[]) =
    (data.Length >= 2 && data.[0] = 0xFFuy && data.[1] = 0x0Auy)
    || (data.Length >= 12
        && data.[0] = 0uy && data.[1] = 0uy && data.[2] = 0uy && data.[3] = 0x0Cuy
        && data.[4] = byte 'J' && data.[5] = byte 'X' && data.[6] = byte 'L' && data.[7] = byte ' '
        && data.[8] = 0x0Duy && data.[9] = 0x0Auy && data.[10] = 0x87uy && data.[11] = 0x0Auy)

let private tryDecodeJxl (data: byte[]) : Result<Framebuffer, string> =
    try
        let dec = NativeJxl.JxlDecoderCreate(0n)
        if dec = 0n then Error "failed to allocate JXL decoder"
        else
            let infoBuf = Array.zeroCreate<uint32> 64
            let dataPin = GCHandle.Alloc(data, GCHandleType.Pinned)
            let infoPin = GCHandle.Alloc(infoBuf, GCHandleType.Pinned)
            let mutable outPin = Unchecked.defaultof<GCHandle>
            let mutable outBuf: byte[] = null
            try
                if NativeJxl.JxlDecoderSubscribeEvents(dec, 0x40 ||| 0x1000) <> 0 then
                    Error "JXL subscribe events failed"
                elif NativeJxl.JxlDecoderSetInput(dec, dataPin.AddrOfPinnedObject(), unativeint data.Length) <> 0 then
                    Error "JXL set input failed"
                else
                    NativeJxl.JxlDecoderCloseInput(dec)
                    let mutable fmt = NativeJxl.JxlPixelFormat()
                    fmt.NumChannels <- 4u
                    fmt.DataType <- 2
                    fmt.Endianness <- 0
                    fmt.Align <- 0un
                    let mutable w = 0
                    let mutable h = 0
                    let mutable decoded = false
                    let mutable stopLoop = false
                    let mutable err: string option = None
                    while not stopLoop do
                        let status = NativeJxl.JxlDecoderProcessInput(dec)
                        if status = 0x40 then
                            if NativeJxl.JxlDecoderGetBasicInfo(dec, infoPin.AddrOfPinnedObject()) <> 0 then
                                err <- Some "JXL get basic info failed"
                                stopLoop <- true
                            else
                                w <- int infoBuf.[1]
                                h <- int infoBuf.[2]
                                if w <= 0 || h <= 0 then
                                    err <- Some "invalid JXL dimensions"
                                    stopLoop <- true
                                elif int64 w * int64 h > maxPixels then
                                    err <- Some "image too large: JXL exceeds limit"
                                    stopLoop <- true
                        elif status = 5 then
                            if w <= 0 || h <= 0 then
                                err <- Some "missing JXL basic info"
                                stopLoop <- true
                            else
                                let mutable bufSize = 0un
                                if NativeJxl.JxlDecoderImageOutBufferSize(dec, &fmt, &bufSize) <> 0 then
                                    err <- Some "JXL buffer size failed"
                                    stopLoop <- true
                                elif uint64 bufSize < uint64 w * uint64 h * 4UL then
                                    err <- Some "JXL buffer size too small"
                                    stopLoop <- true
                                else
                                    outBuf <- GC.AllocateUninitializedArray<byte>(int bufSize)
                                    outPin <- GCHandle.Alloc(outBuf, GCHandleType.Pinned)
                                    if NativeJxl.JxlDecoderSetImageOutBuffer(dec, &fmt, outPin.AddrOfPinnedObject(), bufSize) <> 0 then
                                        err <- Some "JXL set image out buffer failed"
                                        stopLoop <- true
                        elif status = 0x1000 then
                            decoded <- true
                            stopLoop <- true
                        elif status = 0 then
                            stopLoop <- true
                        else
                            err <- Some (sprintf "JXL decode error %d" status)
                            stopLoop <- true
                    match err with
                    | Some msg -> Error msg
                    | None when not decoded || isNull outBuf -> Error "JXL frame not decoded"
                    | None ->
                        let pixels = GC.AllocateUninitializedArray<uint32>(w * h)
                        for y = 0 to h - 1 do
                            let rowOff = y * w
                            packRgbaRow outBuf (rowOff * 4) pixels rowOff w
                        Ok (Framebuffer.ofArray pixels w h)
            finally
                if outPin.IsAllocated then outPin.Free()
                if infoPin.IsAllocated then infoPin.Free()
                if dataPin.IsAllocated then dataPin.Free()
                NativeJxl.JxlDecoderDestroy(dec)
    with ex ->
        Error (sprintf "JXL decode failed: %s" ex.Message)

let private looksLikeAvif (data: byte[]) =
    data.Length >= 12
    && data.[4] = byte 'f' && data.[5] = byte 't' && data.[6] = byte 'y' && data.[7] = byte 'p'
    && (
        (data.[8] = byte 'a' && data.[9] = byte 'v' && data.[10] = byte 'i' && (data.[11] = byte 'f' || data.[11] = byte 's'))
        || (data.[8] = byte 'm' && data.[9] = byte 'i' && data.[10] = byte 'f' && data.[11] = byte '1')
    )

let private errMessage (err: NativeHeif.HeifError) =
    if err.Message <> 0n then Marshal.PtrToStringUTF8(err.Message) |> Option.ofObj |> Option.defaultValue "AVIF decode error"
    else sprintf "AVIF error %d" err.Code

let private tryDecodeAvif (data: byte[]) : Result<Framebuffer, string> =
    try
        let ctx = NativeHeif.heif_context_alloc()
        if ctx = 0n then Error "failed to allocate AVIF context"
        else
            let mutable handle = 0n
            let mutable img = 0n
            let pin = GCHandle.Alloc(data, GCHandleType.Pinned)
            try
                let rErr = NativeHeif.heif_context_read_from_memory_without_copy(ctx, pin.AddrOfPinnedObject(), unativeint data.Length, 0n)
                if rErr.Code <> 0 then Error (errMessage rErr)
                else
                    let hErr = NativeHeif.heif_context_get_primary_image_handle(ctx, &handle)
                    if hErr.Code <> 0 || handle = 0n then Error (errMessage hErr)
                    else
                        let w = NativeHeif.heif_image_handle_get_width(handle)
                        let h = NativeHeif.heif_image_handle_get_height(handle)
                        if w <= 0 || h <= 0 then Error "invalid AVIF dimensions"
                        elif int64 w * int64 h > maxPixels then Error "image too large: AVIF exceeds limit"
                        else
                            let dErr = NativeHeif.heif_decode_image(handle, &img, 1, 11, 0n)
                            if dErr.Code <> 0 || img = 0n then Error (errMessage dErr)
                            else
                                let mutable stride = 0
                                let ptr = NativeHeif.heif_image_get_plane_readonly(img, 10, &stride)
                                if ptr = 0n || stride < w * 4 then Error "missing AVIF RGBA plane"
                                else
                                    let pixels = GC.AllocateUninitializedArray<uint32>(w * h)
                                    let rowBuf = Array.zeroCreate<byte> (w * 4)
                                    for y = 0 to h - 1 do
                                        Marshal.Copy(ptr + nativeint (y * stride), rowBuf, 0, w * 4)
                                        packRgbaRow rowBuf 0 pixels (y * w) w
                                    Ok (Framebuffer.ofArray pixels w h)
            finally
                if img <> 0n then NativeHeif.heif_image_release(img)
                if handle <> 0n then NativeHeif.heif_image_handle_release(handle)
                NativeHeif.heif_context_free(ctx)
                pin.Free()
    with ex ->
        Error (sprintf "AVIF decode failed: %s" ex.Message)

/// Decode recorded bytes with the same size and format handling as file decoding.
let private decodeBytes (data: byte[]) (targetW: int) (targetH: int) (fit: byte) : Result<Framebuffer, string> =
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
        Ok (Framebuffer.ofArray b.Pixels b.Width b.Height)
    | Error (UnsupportedFormat ImageFormat.Avif) ->
        tryDecodeAvif data
    | Error (UnsupportedFormat _) when looksLikeAvif data ->
        tryDecodeAvif data
    | Error _ when looksLikeJxl data ->
        tryDecodeJxl data
    | Error e -> Error (describe e)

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

/// Decode synchronously on the calling thread (blocks; cached by path).
/// Used by headless rendering and tests that don't run the async loop.
let decodeToFramebuffer (imagePath: string) : Result<Framebuffer, string> =
    match tryGetResult imagePath with
    | Some result -> result
    | None ->
        let result = decodeFile imagePath 4096 4096 4uy
        cache.[imagePath] <- result
        result

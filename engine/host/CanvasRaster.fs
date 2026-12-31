#nowarn "9"
/// Bitmap backing for the VM's 2D canvases. A published frame is never modified: both the
/// renderer and drawImage retain the framebuffer that was current at the time of their draw.
module Browser.CanvasRaster

open System
open System.Buffers
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Runtime.InteropServices
#if !RBT
open System.Runtime.Intrinsics
open System.Runtime.Intrinsics.X86
#endif
open Microsoft.FSharp.NativeInterop
open Browser.CanvasBacking
open Rbt.Renderer
open Rbt.Renderer.Types

let inline private encodePremul (r: byte) (g: byte) (b: byte) (a: byte) : uint32 =
    if a = 255uy then 0xFF000000u ||| (uint32 r <<< 16) ||| (uint32 g <<< 8) ||| uint32 b
    elif a = 0uy then 0u
    else
        let ai = int a
        (uint32 a <<< 24)
        ||| (uint32 ((int r * ai + 127) / 255) <<< 16)
        ||| (uint32 ((int g * ai + 127) / 255) <<< 8)
        ||| uint32 ((int b * ai + 127) / 255)

#if !RBT
let private bgraShuffleMask =
    Vector256.Create(
        2uy, 1uy, 0uy, 3uy, 6uy, 5uy, 4uy, 7uy, 10uy, 9uy, 8uy, 11uy, 14uy, 13uy, 12uy, 15uy,
        2uy, 1uy, 0uy, 3uy, 6uy, 5uy, 4uy, 7uy, 10uy, 9uy, 8uy, 11uy, 14uy, 13uy, 12uy, 15uy)

let private opaqueAlphaMask = Vector256.Create(0xFF000000u).AsByte()
#endif

let private copyRgbaToPremulBgra (src: nativeptr<byte>) (dst: nativeptr<uint32>) (count: int) : bool =
    let mutable i = 0
    let mutable allOpaque = true
#if !RBT
    if Avx2.IsSupported && count >= 8 then
        let simdLimit = count - 8
        let mask = opaqueAlphaMask
        let shuffle = bgraShuffleMask
        while i <= simdLimit do
            let v = Avx.LoadVector256(NativePtr.add src (i * 4))
            if Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(v, mask), mask)) = -1 then
                Avx.Store(NativePtr.add dst i, Avx2.Shuffle(v, shuffle).AsUInt32())
            else
                allOpaque <- false
                let mutable si = i * 4
                for k = 0 to 7 do
                    NativePtr.set dst (i + k)
                        (encodePremul
                            (NativePtr.get src si)
                            (NativePtr.get src (si + 1))
                            (NativePtr.get src (si + 2))
                            (NativePtr.get src (si + 3)))
                    si <- si + 4
            i <- i + 8
#endif
    while i < count do
        let si = i * 4
        let a = NativePtr.get src (si + 3)
        if a <> 255uy then allOpaque <- false
        NativePtr.set dst i
            (encodePremul
                (NativePtr.get src si)
                (NativePtr.get src (si + 1))
                (NativePtr.get src (si + 2))
                a)
        i <- i + 1
    allOpaque

let private copyRgbaToPremulBgraSpan (src: ReadOnlySpan<byte>) (dst: nativeptr<uint32>) (count: int) : bool =
    let mutable i = 0
    let mutable allOpaque = true
#if !RBT
    if Avx2.IsSupported && count >= 8 then
        let simdLimit = count - 8
        let mask = opaqueAlphaMask
        let shuffle = bgraShuffleMask
        while i <= simdLimit do
            let v = MemoryMarshal.Read<Vector256<byte>>(src.Slice(i * 4))
            if Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(v, mask), mask)) = -1 then
                Avx.Store(NativePtr.add dst i, Avx2.Shuffle(v, shuffle).AsUInt32())
            else
                allOpaque <- false
                let mutable si = i * 4
                for k = 0 to 7 do
                    NativePtr.set dst (i + k)
                        (encodePremul src.[si] src.[si + 1] src.[si + 2] src.[si + 3])
                    si <- si + 4
            i <- i + 8
#endif
    while i < count do
        let si = i * 4
        let a = src.[si + 3]
        if a <> 255uy then allOpaque <- false
        NativePtr.set dst i
            (encodePremul src.[si] src.[si + 1] src.[si + 2] a)
        i <- i + 1
    allOpaque

let inline private writeUnpremulRgba (pixel: uint32) (dst: Span<byte>) (di: int) =
    let a = int (Pixel.a pixel)
    if a = 255 then
        dst.[di] <- Pixel.r pixel
        dst.[di + 1] <- Pixel.g pixel
        dst.[di + 2] <- Pixel.b pixel
        dst.[di + 3] <- 255uy
    elif a > 0 then
        let half = a / 2
        dst.[di] <- byte (min 255 ((int (Pixel.r pixel) * 255 + half) / a))
        dst.[di + 1] <- byte (min 255 ((int (Pixel.g pixel) * 255 + half) / a))
        dst.[di + 2] <- byte (min 255 ((int (Pixel.b pixel) * 255 + half) / a))
        dst.[di + 3] <- byte a
    else
        dst.[di] <- 0uy
        dst.[di + 1] <- 0uy
        dst.[di + 2] <- 0uy
        dst.[di + 3] <- 0uy

let private crcTable =
    Array.init 256 (fun n ->
        let mutable c = uint32 n
        for _ = 0 to 7 do
            c <- if (c &&& 1u) <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1
        c)

let private crc32Span (tag: ReadOnlySpan<byte>) (data: ReadOnlySpan<byte>) =
    let mutable c = 0xFFFFFFFFu
    for i = 0 to tag.Length - 1 do
        c <- crcTable.[int ((c ^^^ uint32 tag.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
    for i = 0 to data.Length - 1 do
        c <- crcTable.[int ((c ^^^ uint32 data.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
    c ^^^ 0xFFFFFFFFu

let private pngSignature = [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
let private ihdrTag = [| byte 'I'; byte 'H'; byte 'D'; byte 'R' |]
let private idatTag = [| byte 'I'; byte 'D'; byte 'A'; byte 'T' |]
let private iendTag = [| byte 'I'; byte 'E'; byte 'N'; byte 'D' |]
// RFC 1950 empty zlib stream (CMF=0x78, FLG=0x9C, empty final fixed deflate block, Adler-32=1).
let private emptyZlibStream = [| 0x78uy; 0x9Cuy; 0x03uy; 0x00uy; 0x00uy; 0x00uy; 0x00uy; 0x01uy |]

let private writeBigEndian32 (stream: Stream) (value: uint32) =
    stream.WriteByte(byte (value >>> 24))
    stream.WriteByte(byte (value >>> 16))
    stream.WriteByte(byte (value >>> 8))
    stream.WriteByte(byte value)

let private writeChunk (stream: Stream) (tag: byte[]) (data: byte[]) (length: int) =
    writeBigEndian32 stream (uint32 length)
    stream.Write(tag, 0, 4)
    if length > 0 then stream.Write(data, 0, length)
    writeBigEndian32 stream (crc32Span (ReadOnlySpan<byte>(tag)) (ReadOnlySpan<byte>(data, 0, length)))

let private writeIdatBody (output: MemoryStream) (width: int) (height: int) (frame: Framebuffer option) =
    if width <= 0 || height <= 0 then
        output.Write(emptyZlibStream, 0, emptyZlibStream.Length)
    else
        let stride = 1 + width * 4
        use zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen = true)
        let rowBuf = ArrayPool<byte>.Shared.Rent(stride)
        try
            match frame with
            | Some fb when fb.W = width && fb.H = height ->
                let px = fb.Px.Span
                let rowSpan = rowBuf.AsSpan(0, stride)
                for y = 0 to height - 1 do
                    rowSpan.[0] <- 0uy
                    let srcRow = y * width
                    for x = 0 to width - 1 do
                        writeUnpremulRgba px.[srcRow + x] rowSpan (1 + x * 4)
                    zlib.Write(rowBuf, 0, stride)
            | _ ->
                rowBuf.AsSpan(0, stride).Clear()
                for _ = 0 to height - 1 do
                    zlib.Write(rowBuf, 0, stride)
        finally
            ArrayPool<byte>.Shared.Return(rowBuf)

let encodePng (width: int) (height: int) (frame: Framebuffer option) : byte[] =
    let est =
        if width > 0 && height > 0 then
            int (max 256L (min (1024L * 1024L) (int64 width * int64 height / 4L)))
        else 128
    use output = new MemoryStream(est)
    output.Write(pngSignature, 0, pngSignature.Length)
    let ihdr = Array.zeroCreate<byte> 13
    ihdr.[0] <- byte (width >>> 24); ihdr.[1] <- byte (width >>> 16); ihdr.[2] <- byte (width >>> 8); ihdr.[3] <- byte width
    ihdr.[4] <- byte (height >>> 24); ihdr.[5] <- byte (height >>> 16); ihdr.[6] <- byte (height >>> 8); ihdr.[7] <- byte height
    ihdr.[8] <- 8uy // bit depth
    ihdr.[9] <- 6uy // color type RGBA
    writeChunk output ihdrTag ihdr ihdr.Length
    let idatLenPos = output.Position
    writeBigEndian32 output 0u
    output.Write(idatTag, 0, 4)
    let idatStart = output.Position
    writeIdatBody output width height frame
    let idatEnd = output.Position
    let idatLen = int (idatEnd - idatStart)
    let idatCrc = crc32Span (ReadOnlySpan<byte>(idatTag)) (ReadOnlySpan<byte>(output.GetBuffer(), int idatStart, idatLen))
    writeBigEndian32 output idatCrc
    output.Position <- idatLenPos
    writeBigEndian32 output (uint32 idatLen)
    output.Position <- idatEnd + 4L
    writeChunk output iendTag [||] 0
    output.ToArray()

let private color (c: Browser.DrawOp.Color) = Color.rgba c.R c.G c.B c.A
let private fillRule evenOdd = if evenOdd then EvenOdd else NonZero

let private path segments =
    segments |> List.map (function
        | Segment.Move(x, y) -> MoveTo(vec2 x y)
        | Segment.Line(x, y) -> LineTo(vec2 x y)
        | Segment.Quadratic(a,b,c,d) -> QuadTo(vec2 a b, vec2 c d)
        | Segment.Cubic(a,b,c,d,e,f) -> CubicTo(vec2 a b, vec2 c d, vec2 e f)
        | Segment.Close -> Close)

let private stroke (p: Pen) : StrokeStyle =
    { Width = p.Width * 1.0<px>
      Cap = match p.Cap with "round" -> Round | "square" -> Square | _ -> Butt
      Join = match p.Join with "round" -> RoundJoin | "bevel" -> Bevel | _ -> Miter
      Paint = Solid (color p.Color)
      MiterLimit = p.Miter
      DashArray = List.map (fun d -> d * 1.0<px>) p.Dash
      DashOffset = p.Offset * 1.0<px> }

let private wrap (m: Matrix) clips commands =
    let transformed =
        if m = identity then commands
        else
            let matrix: Matrix3x2 = { M11 = m.A; M12 = m.B; M21 = m.C; M22 = m.D; DX = m.E; DY = m.F }
            [ Cmd.Group(matrix, 1., commands) ]
    (transformed, clips) ||> List.fold (fun inner clip -> [ Cmd.Clip(path clip.Geometry, fillRule clip.EvenOdd, inner) ])

let private clearColor = Color.rgba 0uy 0uy 0uy 0uy

let private raster width height commands =
    Scene.render (Raster.create()) width height (Cmd.Clear clearColor :: commands)

let private prior (frame: Framebuffer) =
    Cmd.Blit(frame, vec2 0. 0., 1.)

// Clear is destination-out regardless of drawing state. Rasterize its (possibly transformed
// and clipped) coverage with the same CPU renderer as the ordinary drawing operations.
let private eraseInPlace (frame: Framebuffer) (pixels: uint32[]) maskCommands =
    let mask = (raster frame.W frame.H maskCommands).Px.Span
    for i = 0 to pixels.Length - 1 do
        let coverage = int (Pixel.a mask.[i])
        if coverage = 255 then pixels.[i] <- 0u
        elif coverage > 0 then
            // The CPU renderer's framebuffers are premultiplied. Destination-out
            // removes all four channels by the same proportion.
            let p = pixels.[i]
            let keep = 255 - coverage
            let channel v = uint32 ((int v * keep + 127) / 255)
            pixels.[i] <- (channel (Pixel.a p) <<< 24) ||| (channel (Pixel.r p) <<< 16)
                          ||| (channel (Pixel.g p) <<< 8) ||| channel (Pixel.b p)

let private clipPutImageData (w: int) (h: int) (sw: int) (sh: int)
                             (dx: int) (dy: int) (dirtyX: int) (dirtyY: int) (dirtyW: int) (dirtyH: int)
                             (byteLen: int) =
    let mutable sx = dirtyX
    let mutable sy = dirtyY
    let mutable dw = dirtyW
    let mutable dh = dirtyH
    if dw < 0 then sx <- sx + dw; dw <- -dw
    if dh < 0 then sy <- sy + dh; dh <- -dh
    let x0 = max (max 0 sx) (-dx)
    let y0 = max (max 0 sy) (-dy)
    let x1 = min (min sw (sx + dw)) (w - dx)
    let y1 = min (min sh (sy + dh)) (h - dy)
    if x1 > x0 && y1 > y0 && sw > 0 && sh > 0 && int64 byteLen >= int64 sw * int64 sh * 4L then
        let fullOverwrite = dx = 0 && dy = 0 && x0 = 0 && y0 = 0 && x1 = w && y1 = h && sw = w && sh = h
        ValueSome (struct (x0, y0, x1, y1, fullOverwrite))
    else
        ValueNone

type private Surface =
    { Width: int; Height: int
      mutable Published: Framebuffer option
      mutable PublishedOpaque: bool
      /// True only while Published has not been handed out via Resolve/TryFramebuffer/Drawing.Image.
      mutable PublishedExclusive: bool
      Pending: ResizeArray<Cmd>
      Ring: uint32[] option array
      mutable RingNext: int
      mutable PublishedRingSlot: int }

type Session() =
    let canvases = Dictionary<int, Surface>()
    let mutable area = 0L
    let dirty = HashSet<int>()
    let mutable shmBase = 0n
    let mutable shmCapacity = 0

    let finish (s: Surface) =
        if s.Pending.Count > 0 then
            let cmds = List.ofSeq s.Pending
            let cmds = match s.Published with Some frame -> prior frame :: cmds | None -> cmds
            s.Published <- Some (raster s.Width s.Height cmds)
            s.PublishedOpaque <- false
            s.PublishedRingSlot <- -1
            s.PublishedExclusive <- true
            s.Pending.Clear()
        s.Published

    let reset node =
        match canvases.TryGetValue node with
        | true, s ->
            area <- area - int64 s.Width * int64 s.Height
            canvases.Remove node |> ignore
        | _ -> ()
        dirty.Remove node |> ignore

    let target id w h =
        match canvases.TryGetValue id with
        | true, s when s.Width = w && s.Height = h -> s
        | _ ->
            let pixels = int64 w * int64 h
            if id <= 0 || w <= 0 || h <= 0 || w > 16384 || h > 16384 || pixels > 16777216L then
                failwith "Invalid canvas backing dimensions"
            reset id
            if area + pixels > 67108864L then failwith "Canvas backing memory limit exceeded"
            let s =
                { Width = w; Height = h; Published = None; PublishedOpaque = false
                  PublishedExclusive = false; Pending = ResizeArray()
                  Ring = Array.create 3 None; RingNext = 0; PublishedRingSlot = -1 }
            canvases.[id] <- s
            area <- area + pixels
            s

    let rentRingSlot (s: Surface) (len: int) =
        let slot = s.RingNext
        s.RingNext <- (slot + 1) % s.Ring.Length
        let arr =
            match s.Ring.[slot] with
            | Some existing when existing.Length = len -> existing
            | _ ->
                let fresh = GC.AllocateUninitializedArray<uint32>(len)
                s.Ring.[slot] <- Some fresh
                fresh
        slot, arr

    let acquireFullWriteSlot (s: Surface) (len: int) =
        if s.PublishedExclusive && s.PublishedRingSlot >= 0 then
            match s.Ring.[s.PublishedRingSlot] with
            | Some existing when existing.Length = len -> s.PublishedRingSlot, existing
            | _ -> rentRingSlot s len
        else
            rentRingSlot s len

    let acquirePartialWriteArray (s: Surface) (existing: Framebuffer option) (len: int) : uint32[] =
        match existing with
        | Some frame when s.PublishedExclusive ->
            match Framebuffer.tryGetArray frame with
            | Some arr when arr.Length = len -> arr
            | _ ->
                let slot, out = rentRingSlot s len
                frame.Px.Span.CopyTo(out.AsSpan())
                s.Published <- Some (Framebuffer.ofArray out s.Width s.Height)
                s.PublishedRingSlot <- slot
                s.PublishedExclusive <- true
                out
        | Some frame ->
            let slot, out = rentRingSlot s len
            frame.Px.Span.CopyTo(out.AsSpan())
            s.Published <- Some (Framebuffer.ofArray out s.Width s.Height)
            s.PublishedRingSlot <- slot
            s.PublishedExclusive <- true
            out
        | None ->
            let slot, out = rentRingSlot s len
            out.AsSpan().Clear()
            s.Published <- Some (Framebuffer.ofArray out s.Width s.Height)
            s.PublishedRingSlot <- slot
            s.PublishedExclusive <- true
            out

    let applyPutImageData (surface: Surface) (id: int) (w: int) (h: int) (sw: int) (sh: int)
                          (dx: int) (dy: int) (dirtyX: int) (dirtyY: int) (dirtyW: int) (dirtyH: int)
                          (srcPtr: nativeptr<byte>) (byteLen: int) =
        match clipPutImageData w h sw sh dx dy dirtyX dirtyY dirtyW dirtyH byteLen with
        | ValueNone -> ()
        | ValueSome (struct (x0, y0, x1, y1, fullOverwrite)) ->
            if fullOverwrite then
                surface.Pending.Clear()
                dirty.Remove id |> ignore
                let slot, out = acquireFullWriteSlot surface (w * h)
                use pOut = fixed &out.[0]
                let allOpaque = copyRgbaToPremulBgra srcPtr pOut (w * h)
                let fb = Framebuffer.ofArray out w h
                surface.Published <- Some fb
                surface.PublishedOpaque <- allOpaque
                surface.PublishedRingSlot <- slot
                surface.PublishedExclusive <- true
                // Note: wire Rbt.Renderer.Types.Framebuffer.markOpaque fb once Rbt.Renderer exposes it.
            else
                let existing = finish surface
                dirty.Remove id |> ignore
                let out = acquirePartialWriteArray surface existing (w * h)
                use pOut = fixed &out.[0]
                let spanW = x1 - x0
                for row = y0 to y1 - 1 do
                    let dstRowBase = (dy + row) * w + dx + x0
                    let srcRowBase = (row * sw + x0) * 4
                    copyRgbaToPremulBgra (NativePtr.add srcPtr srcRowBase) (NativePtr.add pOut dstRowBase) spanW |> ignore
                surface.PublishedOpaque <- false

    let applyPutImageDataSpan (surface: Surface) (id: int) (w: int) (h: int) (sw: int) (sh: int)
                              (dx: int) (dy: int) (dirtyX: int) (dirtyY: int) (dirtyW: int) (dirtyH: int)
                              (src: ReadOnlySpan<byte>) =
        match clipPutImageData w h sw sh dx dy dirtyX dirtyY dirtyW dirtyH src.Length with
        | ValueNone -> ()
        | ValueSome (struct (x0, y0, x1, y1, fullOverwrite)) ->
            if fullOverwrite then
                surface.Pending.Clear()
                dirty.Remove id |> ignore
                let slot, out = acquireFullWriteSlot surface (w * h)
                use pOut = fixed &out.[0]
                let allOpaque = copyRgbaToPremulBgraSpan src pOut (w * h)
                let fb = Framebuffer.ofArray out w h
                surface.Published <- Some fb
                surface.PublishedOpaque <- allOpaque
                surface.PublishedRingSlot <- slot
                surface.PublishedExclusive <- true
                // Note: wire Rbt.Renderer.Types.Framebuffer.markOpaque fb once Rbt.Renderer exposes it.
            else
                let existing = finish surface
                dirty.Remove id |> ignore
                let out = acquirePartialWriteArray surface existing (w * h)
                use pOut = fixed &out.[0]
                let spanW = x1 - x0
                let rowBytes = spanW * 4
                for row = y0 to y1 - 1 do
                    let dstRowBase = (dy + row) * w + dx + x0
                    let srcRowBase = (row * sw + x0) * 4
                    copyRgbaToPremulBgraSpan (src.Slice(srcRowBase, rowBytes)) (NativePtr.add pOut dstRowBase) spanW |> ignore
                surface.PublishedOpaque <- false

    let glyphCommands (runs: TextRun list) fill pen =
        match pen with
        | None ->
            Browser.DrawOp.SetFillColor fill ::
                (runs |> List.map (fun r -> Browser.DrawOp.DrawGlyphs(r.Glyphs, r.Positions, r.Face, r.FontSize, r.Weight, false, "")))
            |> Browser.RendererBackend.translate
        | Some p ->
            [ for run in runs do
                let outline =
                    match Browser.FontCache.instanceOutline run.Face run.Weight run.FontSize with
                    | Some outline -> Some outline
                    | None -> Browser.FontCache.defaultOutline run.Face
                match outline with
                | Some outline ->
                    let scale = run.FontSize / Browser.FontCache.unitsPerEm run.Face
                    let glyphs =
                        [ for i in 0 .. run.Glyphs.Length - 1 do
                            let x, y = run.Positions.[i]
                            for segment in outline (int run.Glyphs.[i]) do
                                yield Text.translatePathSeg x y scale segment ]
                    yield Cmd.StrokePath(glyphs, stroke p)
                | None -> () ]

    member _.Apply(ops: BitmapOp list) =
        for op in ops do
            match op with
            | BitmapOp.Reset id -> reset id
            | BitmapOp.Paint(id, w, h, matrix, clips, drawing) ->
                let surface = target id w h
                let add commands =
                    surface.Pending.AddRange(wrap matrix clips commands)
                    dirty.Add id |> ignore
                match drawing with
                | Drawing.Fill(p, evenOdd, c) -> add [ Cmd.FillPath(path p, Solid (color c), fillRule evenOdd) ]
                | Drawing.Stroke(p, pen) -> add [ Cmd.StrokePath(path p, stroke pen) ]
                | Drawing.Text(runs, c, pen) -> add (glyphCommands runs c pen)
                | Drawing.Clear p ->
                    match finish surface with
                    | None -> ()
                    | Some frame ->
                        let mask = wrap matrix clips [ Cmd.FillPath(path p, Solid Color.white, NonZero) ]
                        let arr = acquirePartialWriteArray surface (Some frame) (frame.W * frame.H)
                        eraseInPlace frame arr mask
                        surface.PublishedOpaque <- false
                | Drawing.Image(source, sx, sy, sw, sh, dx, dy, dw, dh, smooth, alpha) ->
                    match canvases.TryGetValue source with
                    | true, image ->
                        // Flush the exact prefix that precedes this blit, including self-draws.
                        // Later changes produce a different immutable framebuffer.
                        match finish image with
                        | Some frame ->
                            if image.PublishedRingSlot >= 0 then
                                image.Ring.[image.PublishedRingSlot] <- None
                                image.PublishedRingSlot <- -1
                            image.PublishedExclusive <- false
                            let draw = Cmd.DrawImage(frame, rect sx sy sw sh, rect dx dy dw dh, smooth)
                            if alpha < 1. then add [ Cmd.Filtered([OpacityFilter alpha], [draw]) ]
                            else add [ draw ]
                        | None -> ()
                    | _ -> ()
                | Drawing.PutImageData(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, pixels) ->
                    if sw > 0 && sh > 0 && int64 pixels.Length >= int64 sw * int64 sh * 4L then
                        use pSrc = fixed &pixels.[0]
                        applyPutImageData surface id w h sw sh dx dy dirtyX dirtyY dirtyW dirtyH pSrc pixels.Length
                | Drawing.PutImageDataShm(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, shmOffset, byteLen) ->
                    if sw > 0 && sh > 0 && shmBase <> 0n && shmOffset >= 0 && int64 byteLen >= int64 sw * int64 sh * 4L && int64 shmOffset + int64 byteLen <= int64 shmCapacity then
                        let pSrc = NativePtr.ofNativeInt<byte> (shmBase + nativeint shmOffset)
                        applyPutImageData surface id w h sw sh dx dy dirtyX dirtyY dirtyW dirtyH pSrc byteLen
        for id in dirty do finish canvases.[id] |> ignore
        dirty.Clear()

    member _.PutImageData(id: int, w: int, h: int, sw: int, sh: int, dx: int, dy: int,
                          dirtyX: int, dirtyY: int, dirtyW: int, dirtyH: int, src: ReadOnlySpan<byte>) =
        let surface = target id w h
        if sw > 0 && sh > 0 && int64 src.Length >= int64 sw * int64 sh * 4L then
            applyPutImageDataSpan surface id w h sw sh dx dy dirtyX dirtyY dirtyW dirtyH src

    member _.SetSharedMemory(basePtr: nativeint, capacity: int) =
        shmBase <- basePtr
        shmCapacity <- if basePtr <> 0n && capacity > 0 then capacity else 0

    member _.TryFramebuffer(id: int) : Framebuffer option =
        match canvases.TryGetValue id with
        | true, s ->
            let fb = finish s
            if fb.IsSome then s.PublishedExclusive <- false
            fb
        | _ -> None

    member _.IsPublishedOpaque(id: int) : bool =
        match canvases.TryGetValue id with
        | true, s -> s.PublishedOpaque
        | _ -> false

    member _.ReadPixels(id: int, _w: int, _h: int, sx: int, sy: int, sw: int, sh: int, dst: Span<byte>) : int =
        if sw <= 0 || sh <= 0 then 0
        else
            let byteLen64 = int64 sw * int64 sh * 4L
            if byteLen64 > int64 Int32.MaxValue then invalidArg "sw" "ReadPixels region exceeds maximum buffer size"
            let byteLen = int byteLen64
            if dst.Length < byteLen then invalidArg "dst" "Destination buffer is too small for ReadPixels"
            let target = dst.Slice(0, byteLen)
            match canvases.TryGetValue id with
            | true, s ->
                match finish s with
                | Some frame ->
                    let x0 = max 0 (-sx)
                    let y0 = max 0 (-sy)
                    let x1 = min sw (frame.W - sx)
                    let y1 = min sh (frame.H - sy)
                    if x0 > 0 || y0 > 0 || x1 < sw || y1 < sh then
                        target.Clear()
                    let span = frame.Px.Span
                    for row = y0 to y1 - 1 do
                        let srcBase = (sy + row) * frame.W + sx
                        let dstBase = row * sw
                        for col = x0 to x1 - 1 do
                            writeUnpremulRgba span.[srcBase + col] target ((dstBase + col) * 4)
                | None -> target.Clear()
            | _ -> target.Clear()
            byteLen

    member this.ReadPixelsToShm(id: int, w: int, h: int, sx: int, sy: int, sw: int, sh: int, shmOffset: int) : int =
        if sw <= 0 || sh <= 0 then 0
        else
            let byteLen64 = int64 sw * int64 sh * 4L
            if shmBase = 0n || shmOffset < 0 || byteLen64 > int64 Int32.MaxValue || int64 shmOffset + byteLen64 > int64 shmCapacity then
                -1
            else
                let byteLen = int byteLen64
                let ptr = NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> (shmBase + nativeint shmOffset))
                this.ReadPixels(id, w, h, sx, sy, sw, sh, Span<byte>(ptr, byteLen))

    member this.ReadPixels(id: int, w: int, h: int, sx: int, sy: int, sw: int, sh: int) : byte[] =
        if sw <= 0 || sh <= 0 then [||]
        else
            let byteLen64 = int64 sw * int64 sh * 4L
            if byteLen64 > int64 Int32.MaxValue then invalidArg "sw" "ReadPixels region exceeds maximum buffer size"
            let out = GC.AllocateUninitializedArray<byte>(int byteLen64)
            this.ReadPixels(id, w, h, sx, sy, sw, sh, out.AsSpan()) |> ignore
            out

    member _.Resolve(id: int) =
        match canvases.TryGetValue id with
        | true, s ->
            match s.Published with
            | Some fb ->
                s.PublishedExclusive <- false
                fb
            | None -> failwithf "Canvas %d has no published bitmap" id
        | _ -> failwithf "Canvas %d does not belong to this document" id

    member _.Clear() =
        canvases.Clear()
        dirty.Clear()
        area <- 0L

#nowarn "9"
/// Bitmap backing for the VM's 2D canvases. A published frame is never modified: both the
/// renderer and drawImage retain the framebuffer that was current at the time of their draw.
module Browser.CanvasRaster

open System
open System.Collections.Generic
open System.IO
open System.IO.Compression
open System.Runtime.Intrinsics
open System.Runtime.Intrinsics.X86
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

let private bgraShuffleMask =
    Vector256.Create(
        2uy, 1uy, 0uy, 3uy, 6uy, 5uy, 4uy, 7uy, 10uy, 9uy, 8uy, 11uy, 14uy, 13uy, 12uy, 15uy,
        2uy, 1uy, 0uy, 3uy, 6uy, 5uy, 4uy, 7uy, 10uy, 9uy, 8uy, 11uy, 14uy, 13uy, 12uy, 15uy)

let private opaqueAlphaMask = Vector256.Create(0xFF000000u).AsByte()

let private copyRgbaToPremulBgra (src: nativeptr<byte>) (dst: nativeptr<uint32>) (count: int) =
    let mutable i = 0
    if Avx2.IsSupported && count >= 8 then
        let simdLimit = count - 8
        let mask = opaqueAlphaMask
        let shuffle = bgraShuffleMask
        while i <= simdLimit do
            let v = Avx.LoadVector256(NativePtr.add src (i * 4))
            if Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(v, mask), mask)) = -1 then
                Avx.Store(NativePtr.add dst i, Avx2.Shuffle(v, shuffle).AsUInt32())
            else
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
    while i < count do
        let si = i * 4
        NativePtr.set dst i
            (encodePremul
                (NativePtr.get src si)
                (NativePtr.get src (si + 1))
                (NativePtr.get src (si + 2))
                (NativePtr.get src (si + 3)))
        i <- i + 1

let inline private writeUnpremulRgba (pixel: uint32) (dst: byte[]) (di: int) =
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

let private crcTable =
    Array.init 256 (fun n ->
        let mutable c = uint32 n
        for _ = 0 to 7 do
            c <- if (c &&& 1u) <> 0u then 0xEDB88320u ^^^ (c >>> 1) else c >>> 1
        c)

let private crc32 (tag: byte[]) (data: byte[]) (length: int) =
    let mutable c = 0xFFFFFFFFu
    for i = 0 to tag.Length - 1 do
        c <- crcTable.[int ((c ^^^ uint32 tag.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
    for i = 0 to length - 1 do
        c <- crcTable.[int ((c ^^^ uint32 data.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
    c ^^^ 0xFFFFFFFFu

let private writeBigEndian32 (stream: Stream) (value: uint32) =
    stream.WriteByte(byte (value >>> 24))
    stream.WriteByte(byte (value >>> 16))
    stream.WriteByte(byte (value >>> 8))
    stream.WriteByte(byte value)

let private writeChunk (stream: Stream) (name: string) (data: byte[]) (length: int) =
    let tag = Text.Encoding.ASCII.GetBytes name
    writeBigEndian32 stream (uint32 length)
    stream.Write(tag, 0, 4)
    if length > 0 then stream.Write(data, 0, length)
    writeBigEndian32 stream (crc32 tag data length)

let encodePng (width: int) (height: int) (frame: Framebuffer option) : byte[] =
    use output = new MemoryStream()
    let signature = [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]
    output.Write(signature, 0, signature.Length)
    let ihdr = Array.zeroCreate<byte> 13
    ihdr.[0] <- byte (width >>> 24); ihdr.[1] <- byte (width >>> 16); ihdr.[2] <- byte (width >>> 8); ihdr.[3] <- byte width
    ihdr.[4] <- byte (height >>> 24); ihdr.[5] <- byte (height >>> 16); ihdr.[6] <- byte (height >>> 8); ihdr.[7] <- byte height
    ihdr.[8] <- 8uy // bit depth
    ihdr.[9] <- 6uy // color type RGBA
    writeChunk output "IHDR" ihdr ihdr.Length
    use idatBuffer = new MemoryStream()
    let row = Array.zeroCreate<byte> (1 + width * 4)
    use zlib = new ZLibStream(idatBuffer, CompressionLevel.Fastest, leaveOpen = true)
    match frame with
    | Some fb when fb.W = width && fb.H = height ->
        let px = fb.Px.Span
        for y = 0 to height - 1 do
            row.[0] <- 0uy
            let srcRow = y * width
            for x = 0 to width - 1 do
                writeUnpremulRgba px.[srcRow + x] row (1 + x * 4)
            zlib.Write(row, 0, row.Length)
    | _ ->
        for _ = 0 to height - 1 do
            zlib.Write(row, 0, row.Length)
    zlib.Dispose()
    let idatBytes = idatBuffer.GetBuffer()
    writeChunk output "IDAT" idatBytes (int idatBuffer.Length)
    writeChunk output "IEND" [||] 0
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

let private fullRect width height = rect 0. 0. (float width) (float height)

let private prior (frame: Framebuffer) =
    let bounds = fullRect frame.W frame.H
    Cmd.DrawImage(frame, bounds, bounds, false)

// Clear is destination-out regardless of drawing state. Rasterize its (possibly transformed
// and clipped) coverage with the same CPU renderer as the ordinary drawing operations.
let private erase (frame: Framebuffer) maskCommands =
    let mask = (raster frame.W frame.H maskCommands).Px.Span
    let pixels = frame.Px.ToArray()
    for i in 0 .. pixels.Length - 1 do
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
    Framebuffer.ofArray pixels frame.W frame.H

type private Surface =
    { Width: int; Height: int; mutable Published: Framebuffer option; Pending: ResizeArray<Cmd> }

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
            let s = { Width = w; Height = h; Published = None; Pending = ResizeArray() }
            canvases.[id] <- s
            area <- area + pixels
            s

    let applyPutImageData (surface: Surface) (id: int) (w: int) (h: int) (sw: int) (sh: int)
                          (dx: int) (dy: int) (dirtyX: int) (dirtyY: int) (dirtyW: int) (dirtyH: int)
                          (srcPtr: nativeptr<byte>) (byteLen: int) =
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
        if x1 > x0 && y1 > y0 && sw > 0 && sh > 0 && byteLen >= sw * sh * 4 then
            if dx = 0 && dy = 0 && x0 = 0 && y0 = 0 && x1 = w && y1 = h && sw = w && sh = h then
                surface.Pending.Clear()
                dirty.Remove id |> ignore
                let out = GC.AllocateUninitializedArray<uint32>(w * h)
                use pOut = fixed &out.[0]
                copyRgbaToPremulBgra srcPtr pOut (w * h)
                surface.Published <- Some (Framebuffer.ofArray out w h)
            else
                let existing = finish surface
                dirty.Remove id |> ignore
                let out =
                    match existing with
                    | Some frame -> frame.Px.ToArray()
                    | None -> Array.zeroCreate<uint32> (w * h)
                use pOut = fixed &out.[0]
                for row = y0 to y1 - 1 do
                    let dstRowBase = (dy + row) * w + dx + x0
                    let srcRowBase = (row * sw + x0) * 4
                    copyRgbaToPremulBgra (NativePtr.add srcPtr srcRowBase) (NativePtr.add pOut dstRowBase) (x1 - x0)
                surface.Published <- Some (Framebuffer.ofArray out w h)

    let glyphCommands (runs: TextRun list) fill pen =
        match pen with
        | None ->
            Browser.DrawOp.SetFillColor fill ::
                (runs |> List.map (fun r -> Browser.DrawOp.DrawGlyphs(r.Glyphs, r.Positions, r.Face, r.FontSize, r.Weight, false, "")))
            |> Browser.RendererBackend.translate
        | Some p ->
            [ for run in runs do
                let outline =
                    match Browser.FontCache.instanceOutline run.Face run.Weight with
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
                        surface.Published <- Some (erase frame mask)
                | Drawing.Image(source, sx, sy, sw, sh, dx, dy, dw, dh, smooth, alpha) ->
                    match canvases.TryGetValue source with
                    | true, image ->
                        // Flush the exact prefix that precedes this blit, including self-draws.
                        // Later changes produce a different immutable framebuffer.
                        match finish image with
                        | Some frame ->
                            let draw = Cmd.DrawImage(frame, rect sx sy sw sh, rect dx dy dw dh, smooth)
                            if alpha < 1. then add [ Cmd.Filtered([OpacityFilter alpha], [draw]) ]
                            else add [ draw ]
                        | None -> ()
                    | _ -> ()
                | Drawing.PutImageData(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, pixels) ->
                    if sw > 0 && sh > 0 && pixels.Length >= sw * sh * 4 then
                        use pSrc = fixed &pixels.[0]
                        applyPutImageData surface id w h sw sh dx dy dirtyX dirtyY dirtyW dirtyH pSrc pixels.Length
                | Drawing.PutImageDataShm(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, shmOffset, byteLen) ->
                    if sw > 0 && sh > 0 && shmBase <> 0n && shmOffset >= 0 && byteLen >= sw * sh * 4 && int64 shmOffset + int64 byteLen <= int64 shmCapacity then
                        let pSrc = NativePtr.ofNativeInt<byte> (shmBase + nativeint shmOffset)
                        applyPutImageData surface id w h sw sh dx dy dirtyX dirtyY dirtyW dirtyH pSrc byteLen
        for id in dirty do finish canvases.[id] |> ignore
        dirty.Clear()

    member _.SetSharedMemory(basePtr: nativeint, capacity: int) =
        shmBase <- basePtr
        shmCapacity <- if basePtr <> 0n && capacity > 0 then capacity else 0

    member _.TryFramebuffer(id: int) : Framebuffer option =
        match canvases.TryGetValue id with
        | true, s -> finish s
        | _ -> None

    member _.ReadPixels(id: int, _w: int, _h: int, sx: int, sy: int, sw: int, sh: int) : byte[] =
        if sw <= 0 || sh <= 0 then [||]
        else
            let out = Array.zeroCreate<byte> (sw * sh * 4)
            match canvases.TryGetValue id with
            | true, s ->
                match finish s with
                | Some frame ->
                    let span = frame.Px.Span
                    let x0 = max 0 (-sx)
                    let y0 = max 0 (-sy)
                    let x1 = min sw (frame.W - sx)
                    let y1 = min sh (frame.H - sy)
                    for row = y0 to y1 - 1 do
                        let srcBase = (sy + row) * frame.W + sx
                        let dstBase = row * sw
                        for col = x0 to x1 - 1 do
                            writeUnpremulRgba span.[srcBase + col] out ((dstBase + col) * 4)
                | None -> ()
            | _ -> ()
            out

    member _.Resolve(id: int) =
        match canvases.TryGetValue id with
        | true, s -> s.Published |> Option.defaultWith (fun () -> failwithf "Canvas %d has no published bitmap" id)
        | _ -> failwithf "Canvas %d does not belong to this document" id

    member _.Clear() =
        canvases.Clear()
        dirty.Clear()
        area <- 0L

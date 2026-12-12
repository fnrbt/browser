/// The canvas raster request contains display geometry and scalar bitmap IDs, never VM references.
module Browser.CanvasWire

open Browser.CanvasBacking
open Browser.DrawOp
open Browser.VmWire

[<Literal>]
let QueryTag = 27
[<Literal>]
let ReadPixelsTag = 28
[<Literal>]
let ToDataUrlTag = 29

let private writeList w (write: Writer -> 'a -> unit) values =
    writeInt w (List.length values)
    for value in values do write w value

let private count (r: Reader) minimumBytes =
    let n = readInt r
    if n < 0 || n > r.Remaining() / minimumBytes then failwith "Invalid canvas paint length"
    n

let private readList r minimumBytes read =
    let n = count r minimumBytes
    let mutable values = []
    for _ in 1 .. n do values <- read r :: values
    List.rev values

let private writeColor (w: Writer) (c: Color) =
    w.Byte (int c.R); w.Byte (int c.G); w.Byte (int c.B); w.Byte (int c.A)

let private readColor (r: Reader) =
    let a = byte (r.Byte())
    let b = byte (r.Byte())
    let c = byte (r.Byte())
    let d = byte (r.Byte())
    Color.rgba a b c d

let private writeSegment (w: Writer) seg =
    let f v = writeFloat w v
    match seg with
    | Segment.Move(x, y) -> w.Byte 0; f x; f y
    | Segment.Line(x, y) -> w.Byte 1; f x; f y
    | Segment.Quadratic(a,b,c,d) -> w.Byte 2; f a; f b; f c; f d
    | Segment.Cubic(a,b,c,d,e,f') -> w.Byte 3; f a; f b; f c; f d; f e; f f'
    | Segment.Close -> w.Byte 4

let private readSegment r =
    let f () = readFloat r
    match r.Byte() with
    | 0 -> Segment.Move(f(), f())
    | 1 -> Segment.Line(f(), f())
    | 2 -> Segment.Quadratic(f(), f(), f(), f())
    | 3 -> Segment.Cubic(f(), f(), f(), f(), f(), f())
    | 4 -> Segment.Close
    | _ -> failwith "Invalid canvas path segment"

let private writePath w = writeList w writeSegment
let private readPath r = readList r 1 readSegment

let private writeClip w (clip: ClipPath) =
    writeBool w clip.EvenOdd
    writePath w clip.Geometry

let private readClip r =
    let evenOdd = readBool r
    { Geometry = readPath r; EvenOdd = evenOdd }

let private writePen w (p: Pen) =
    writeColor w p.Color
    writeFloat w p.Width
    writeString w p.Cap
    writeString w p.Join
    writeFloat w p.Miter
    writeList w writeFloat p.Dash
    writeFloat w p.Offset

let private readPen r : Pen =
    { Color = readColor r; Width = readFloat r; Cap = readString r; Join = readString r
      Miter = readFloat r; Dash = readList r 8 readFloat; Offset = readFloat r }

let private writeRun w (run: TextRun) =
    writeFloat w run.FontSize
    writeInt w run.Face
    writeInt w run.Weight
    writeInt w run.Glyphs.Length
    for i in 0 .. run.Glyphs.Length - 1 do
        writeInt w (int run.Glyphs.[i])
        let x, y = run.Positions.[i]
        writeFloat w x
        writeFloat w y

let private readRun r : TextRun =
    let size = readFloat r
    let face = readInt r
    let weight = readInt r
    let n = count r 20
    let glyphs: uint16[] = Array.zeroCreate n
    let positions: (float * float)[] = Array.zeroCreate n
    for i in 0 .. n - 1 do
        glyphs.[i] <- uint16 (readInt r)
        positions.[i] <- readFloat r, readFloat r
    { FontSize = size; Face = face; Weight = weight; Glyphs = glyphs; Positions = positions }

let private writeOp (w: Writer) op =
    let f v = writeFloat w v
    match op with
    | BitmapOp.Reset node -> w.Byte 0; writeInt w node
    | BitmapOp.Paint(node, width, height, m, clips, drawing) ->
        w.Byte 1; writeInt w node; writeInt w width; writeInt w height
        f m.A; f m.B; f m.C; f m.D; f m.E; f m.F
        writeList w writeClip clips
        match drawing with
        | Drawing.Fill(path, evenOdd, color) -> w.Byte 0; writePath w path; writeBool w evenOdd; writeColor w color
        | Drawing.Stroke(path, pen) -> w.Byte 1; writePath w path; writePen w pen
        | Drawing.Clear path -> w.Byte 2; writePath w path
        | Drawing.Image(source, sx, sy, sw, sh, dx, dy, dw, dh, smooth, alpha) ->
            w.Byte 3; writeInt w source; f sx; f sy; f sw; f sh; f dx; f dy; f dw; f dh; writeBool w smooth; f alpha
        | Drawing.Text(runs, color, pen) ->
            w.Byte 4; writeList w writeRun runs; writeColor w color
            match pen with Some p -> writeBool w true; writePen w p | None -> writeBool w false
        | Drawing.PutImageData(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, pixels) ->
            w.Byte 5
            writeInt w sw; writeInt w sh; writeInt w dx; writeInt w dy
            writeInt w dirtyX; writeInt w dirtyY; writeInt w dirtyW; writeInt w dirtyH
            writeInt w pixels.Length
            writeBytesDirect w pixels
        | Drawing.PutImageDataShm(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, shmOffset, byteLen) ->
            w.Byte 6
            writeInt w sw; writeInt w sh; writeInt w dx; writeInt w dy
            writeInt w dirtyX; writeInt w dirtyY; writeInt w dirtyW; writeInt w dirtyH
            writeInt w shmOffset; writeInt w byteLen

let private readOp r =
    let f () = readFloat r
    let tag = r.Byte()
    let node = readInt r
    match tag with
    | 0 -> BitmapOp.Reset node
    | 1 ->
        let w = readInt r
        let h = readInt r
        let m = { A = f(); B = f(); C = f(); D = f(); E = f(); F = f() }
        let clips = readList r 5 readClip
        let drawing =
            match r.Byte() with
            | 0 -> Drawing.Fill(readPath r, readBool r, readColor r)
            | 1 -> Drawing.Stroke(readPath r, readPen r)
            | 2 -> Drawing.Clear(readPath r)
            | 3 -> Drawing.Image(readInt r, f(), f(), f(), f(), f(), f(), f(), f(), readBool r, f())
            | 4 ->
                let runs = readList r 20 readRun
                let color = readColor r
                Drawing.Text(runs, color, if readBool r then Some (readPen r) else None)
            | 5 ->
                let sw = readInt r
                let sh = readInt r
                let dx = readInt r
                let dy = readInt r
                let dirtyX = readInt r
                let dirtyY = readInt r
                let dirtyW = readInt r
                let dirtyH = readInt r
                let len = count r 1
                if sw <= 0 || sh <= 0 || int64 sw * int64 sh * 4L <> int64 len then
                    failwith "Invalid canvas ImageData dimensions"
                Drawing.PutImageData(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, readBytes r len)
            | 6 ->
                let sw = readInt r
                let sh = readInt r
                let dx = readInt r
                let dy = readInt r
                let dirtyX = readInt r
                let dirtyY = readInt r
                let dirtyW = readInt r
                let dirtyH = readInt r
                let shmOffset = readInt r
                let len = readInt r
                if sw <= 0 || sh <= 0 || shmOffset < 0 || int64 sw * int64 sh * 4L <> int64 len then
                    failwith "Invalid canvas shared ImageData dimensions"
                Drawing.PutImageDataShm(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, shmOffset, len)
            | _ -> failwith "Invalid canvas drawing tag"
        BitmapOp.Paint(node, w, h, m, clips, drawing)
    | _ -> failwith "Invalid canvas bitmap operation"

let writeOps w ops = writeList w writeOp ops
let readOps r = readList r 5 readOp

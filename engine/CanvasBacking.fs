/// Canvas state lives with the document. Only paint operations cross to the bitmap rasterizer.
module Browser.CanvasBacking

open System
open System.Collections.Generic
open Browser.DrawOp
open Browser.MutableDom

type Matrix = { A: float; B: float; C: float; D: float; E: float; F: float }

let identity = { A = 1.; B = 0.; C = 0.; D = 1.; E = 0.; F = 0. }

[<RequireQualifiedAccess>]
type Segment =
    | Move of float * float
    | Line of float * float
    | Quadratic of float * float * float * float
    | Cubic of float * float * float * float * float * float
    | Close

/// A path in its own coordinate space; snapshots share immutable segment lists.
type Path2D =
    private { mutable Reversed: Segment list
              mutable Forward: Segment list option
              mutable Head: (float * float) option
              mutable Point: (float * float) option
              mutable NeedsMove: bool }

let createPath () = { Reversed = []; Forward = Some []; Head = None; Point = None; NeedsMove = false }
let copyPath (path: Path2D) = { path with Reversed = path.Reversed }

let private segments (path: Path2D) =
    match path.Forward with
    | Some geometry -> geometry
    | None ->
        let geometry = List.rev path.Reversed
        path.Forward <- Some geometry
        geometry

let private beginPath (path: Path2D) =
    path.Reversed <- []
    path.Forward <- Some []
    path.Head <- None
    path.Point <- None
    path.NeedsMove <- false

type ClipPath = { Geometry: Segment list; EvenOdd: bool }

type Pen = { Color: Color; Width: float; Cap: string; Join: string; Miter: float; Dash: float list; Offset: float }

type TextRun = { FontSize: float; Glyphs: uint16[]; Positions: (float * float)[]; Face: int; Weight: int }

[<RequireQualifiedAccess>]
type Drawing =
    | Fill of Segment list * bool * Color
    | Stroke of Segment list * Pen
    | Clear of Segment list
    | Image of source: int * sx: float * sy: float * sw: float * sh: float * dx: float * dy: float * dw: float * dh: float * smooth: bool * alpha: float
    | Text of TextRun list * Color * Pen option
    | PutImageData of sw: int * sh: int * dx: int * dy: int * dirtyX: int * dirtyY: int * dirtyW: int * dirtyH: int * pixels: byte[]
    | PutImageDataShm of sw: int * sh: int * dx: int * dy: int * dirtyX: int * dirtyY: int * dirtyW: int * dirtyH: int * shmOffset: int * byteLen: int

[<RequireQualifiedAccess>]
type BitmapOp =
    | Reset of node: int
    | Paint of node: int * width: int * height: int * transform: Matrix * clips: ClipPath list * drawing: Drawing

type Command =
    | Save | Restore | Reset | BeginPath | ClosePath
    | MoveTo of float * float
    | LineTo of float * float
    | BezierCurveTo of float * float * float * float * float * float
    | QuadraticCurveTo of float * float * float * float
    | ArcTo of float * float * float * float * float
    | Rect of float * float * float * float
    | RoundRect of float * float * float * float * float[]
    | Ellipse of float * float * float * float * float * float * float * bool
    | Fill of bool | Stroke | Clip of bool
    | FillPath of Path2D * bool | StrokePath of Path2D | ClipPath of Path2D * bool
    | FillRect of float * float * float * float
    | StrokeRect of float * float * float * float
    | ClearRect of float * float * float * float
    | Transform of float * float * float * float * float * float
    | SetTransform of float * float * float * float * float * float
    | DrawImage of DomNode * float[]
    | SetFillStyle of string | SetStrokeStyle of string
    | SetLineWidth of float | SetGlobalAlpha of float
    | SetLineCap of string | SetLineJoin of string | SetMiterLimit of float
    | SetLineDash of float[] | SetLineDashOffset of float
    | SetImageSmoothingEnabled of bool
    | SetFont of string | SetTextAlign of string | SetTextBaseline of string
    | FillText of string * float * float * float option
    | StrokeText of string * float * float * float option
    | PutImageData of sw: int * sh: int * dx: int * dy: int * dirtyX: int * dirtyY: int * dirtyW: int * dirtyH: int * pixels: byte[]
    | PutImageDataShm of sw: int * sh: int * dx: int * dy: int * dirtyX: int * dirtyY: int * dirtyW: int * dirtyH: int * shmOffset: int * byteLen: int

type internal Font = { Css: string; Families: string list; Size: float; Weight: int; Italic: bool }

type internal State =
    { Transform: Matrix; Clips: ClipPath list
      Fill: Color; FillStyle: string; StrokeStyle: string; Pen: Pen; Alpha: float; Smoothing: bool
      Font: Font; TextAlign: string; TextBaseline: string }

let private defaultState =
    { Transform = identity; Clips = []; Fill = Color.black; FillStyle = "#000000"; StrokeStyle = "#000000"
      Pen = { Color = Color.black; Width = 1.; Cap = "butt"; Join = "miter"; Miter = 10.; Dash = []; Offset = 0. }
      Alpha = 1.; Smoothing = true; Font = { Css = "10px sans-serif"; Families = ["sans-serif"]; Size = 10.; Weight = 400; Italic = false }
      TextAlign = "start"; TextBaseline = "alphabetic" }

type internal Surface =
    { mutable Width: int; mutable Height: int; mutable HasBitmap: bool
      mutable State: State; mutable Saved: State list; Path: Path2D }

type Store =
    internal { Surfaces: Dictionary<int, Surface>
               mutable Pending: BitmapOp list
               mutable Version: int }

let create () = { Surfaces = Dictionary(); Pending = []; Version = 0 }
let mutable private current = create ()
let install (store: Store) = current <- store
let version (store: Store) = store.Version

let private enqueue op =
    current.Pending <- op :: current.Pending
    current.Version <- current.Version + 1

let takePending (store: Store) =
    let operations = List.rev store.Pending
    store.Pending <- []
    operations

/// HTML non-negative integer microsyntax (a decimal prefix, not CSS dimensions).
let parseDimension (fallback: int64) (value: string option) =
    match value with
    | None -> fallback
    | Some raw ->
        let whitespace c = c = ' ' || c = '\t' || c = '\r' || c = '\n' || c = '\u000c'
        let mutable p = 0
        while p < raw.Length && whitespace raw.[p] do p <- p + 1
        if p < raw.Length && raw.[p] = '+' then p <- p + 1
        let start = p
        let mutable value = 0L
        while p < raw.Length && raw.[p] >= '0' && raw.[p] <= '9' && value <= 2147483647L do
            value <- value * 10L + int64 (int raw.[p] - int '0')
            p <- p + 1
        if start = p || value > 2147483647L then fallback else value

let dimensions (node: DomNode) =
    parseDimension 300L (getAttribute node "width"), parseDimension 150L (getAttribute node "height")

let private bitmapDimensions node =
    let w, h = dimensions node
    // Keep a single backing below 64 MiB, including canvases with untrusted dimensions.
    if w = 0L || h = 0L || w > 16384L || h > 16384L || w * h > 16777216L then 0, 0
    else int w, int h

let private surface (node: DomNode) =
    match current.Surfaces.TryGetValue node.id with
    | true, value -> value
    | _ ->
        let w, h = bitmapDimensions node
        let value = { Width = w; Height = h; HasBitmap = false; State = defaultState; Saved = []; Path = createPath () }
        current.Surfaces.[node.id] <- value
        value

let init node = surface node |> ignore

let private resetPixels node (s: Surface) =
    if s.HasBitmap then
        enqueue (BitmapOp.Reset node)
        s.HasBitmap <- false

let private resetContext node (s: Surface) =
    resetPixels node s
    s.State <- defaultState
    s.Saved <- []
    beginPath s.Path

let resize (node: DomNode) =
    match current.Surfaces.TryGetValue node.id with
    | true, s ->
        let w, h = bitmapDimensions node
        s.Width <- w
        s.Height <- h
        resetContext node.id s
    | _ -> ()

/// Canvas handles occupy the negative range of the image handle namespace.
let frame (store: Store) node : ImageBitmap option =
    match store.Surfaces.TryGetValue node with
    | true, s when s.HasBitmap -> Some { W = s.Width; H = s.Height; Pixels = box (-node) }
    | _ -> None

let private mapPoint m x y = m.A * x + m.C * y + m.E, m.B * x + m.D * y + m.F

let private multiply m n =
    { A = m.A * n.A + m.C * n.B; B = m.B * n.A + m.D * n.B
      C = m.A * n.C + m.C * n.D; D = m.B * n.C + m.D * n.D
      E = m.A * n.E + m.C * n.F + m.E; F = m.B * n.E + m.D * n.F + m.F }
let private isFinite x = x >= -Double.MaxValue && x <= Double.MaxValue

let private inverse m =
    let det = m.A * m.D - m.B * m.C
    if det = 0. || not (isFinite det) then None
    else Some { A = m.D / det; B = -m.B / det; C = -m.C / det; D = m.A / det
                E = (m.C * m.F - m.D * m.E) / det; F = (m.B * m.E - m.A * m.F) / det }

let private mapSegment m segment =
    match segment with
    | Segment.Move(x, y) -> let u, v = mapPoint m x y in Segment.Move(u, v)
    | Segment.Line(x, y) -> let u, v = mapPoint m x y in Segment.Line(u, v)
    | Segment.Quadratic(x, y, x1, y1) ->
        let u, v = mapPoint m x y
        let p, q = mapPoint m x1 y1
        Segment.Quadratic(u, v, p, q)
    | Segment.Cubic(x, y, x1, y1, x2, y2) ->
        let u, v = mapPoint m x y
        let p, q = mapPoint m x1 y1
        let r, s = mapPoint m x2 y2
        Segment.Cubic(u, v, p, q, r, s)
    | Segment.Close -> Segment.Close

let private append (path: Path2D) segment =
    path.Reversed <- segment :: path.Reversed
    path.Forward <- None

let private move (path: Path2D) x y =
    append path (Segment.Move(x, y))
    path.Head <- Some(x, y)
    path.Point <- path.Head
    path.NeedsMove <- false

let private ensureSubpath (path: Path2D) x y =
    match path.Point with
    | None -> move path x y
    | Some (px, py) when path.NeedsMove -> move path px py
    | _ -> ()

let private line (path: Path2D) x y =
    match path.Point with
    | None -> move path x y
    | Some _ ->
        ensureSubpath path x y
        append path (Segment.Line(x, y))
        path.Point <- Some(x, y)

let private quadratic (path: Path2D) x y x1 y1 =
    ensureSubpath path x y
    append path (Segment.Quadratic(x, y, x1, y1))
    path.Point <- Some(x1, y1)

let private cubic (path: Path2D) x y x1 y1 x2 y2 =
    ensureSubpath path x y
    append path (Segment.Cubic(x, y, x1, y1, x2, y2))
    path.Point <- Some(x2, y2)

let private close (path: Path2D) =
    match path.Head with
    | Some _ when not path.NeedsMove ->
        append path Segment.Close
        path.Point <- path.Head
        path.NeedsMove <- true
    | _ -> ()

let private rectPath x y w h =
    [ Segment.Move(x, y); Segment.Line(x + w, y); Segment.Line(x + w, y + h); Segment.Line(x, y + h); Segment.Close ]

let private finite2 x y = isFinite x && isFinite y
let private finite4 x y a b = finite2 x y && finite2 a b
let private finite6 x y a b c d = finite4 x y a b && finite2 c d

let private ellipseMatrix m cx cy rx ry rotation =
    let c, s = cos rotation, sin rotation
    multiply m { A = rx * c; B = rx * s; C = -ry * s; D = ry * c; E = cx; F = cy }

let private arcCurve path transform angle delta endX endY =
    if delta <> 0. && isFinite delta then
        let steps = int (ceil (abs delta / (Math.PI / 2.)))
        let span = delta / float steps
        let k = 4. / 3. * tan (span / 4.)
        for i in 0 .. steps - 1 do
            let start = angle + float i * span
            let finish = start + span
            let x1, y1 = mapPoint transform (cos start - k * sin start) (sin start + k * cos start)
            let x2, y2 = mapPoint transform (cos finish + k * sin finish) (sin finish - k * cos finish)
            let x3, y3 = if i = steps - 1 then endX, endY else mapPoint transform (cos finish) (sin finish)
            cubic path x1 y1 x2 y2 x3 y3

let private ellipse path m cx cy rx ry rotation startAngle endAngle counterclockwise =
    let tau = 2. * Math.PI
    let diff = endAngle - startAngle
    let delta =
        if not counterclockwise then
            if diff >= tau then tau else let angle = diff % tau in if angle < 0. then angle + tau else angle
        else
            if diff <= -tau then -tau else let angle = diff % tau in if angle > 0. then angle - tau else angle
    let transform = ellipseMatrix m cx cy rx ry rotation
    let angle = startAngle % tau
    let x, y = mapPoint transform (cos angle) (sin angle)
    line path x y
    let endX, endY = if abs delta = tau then x, y else mapPoint transform (cos (angle + delta)) (sin (angle + delta))
    arcCurve path transform angle delta endX endY

let private arcTo (path: Path2D) m x y x2 y2 radius =
    let px, py = mapPoint m x y
    match path.Point, inverse m with
    | Some (sx, sy), Some inv ->
        let x0, y0 = mapPoint inv sx sy
        let ux, uy, vx, vy = x0 - x, y0 - y, x2 - x, y2 - y
        let uLength, vLength = sqrt (ux * ux + uy * uy), sqrt (vx * vx + vy * vy)
        if radius = 0. || uLength = 0. || vLength = 0. then line path px py
        else
            let ux, uy, vx, vy = ux / uLength, uy / uLength, vx / vLength, vy / vLength
            let cross = ux * vy - uy * vx
            if cross = 0. then line path px py
            else
                let distance = radius * max 0. (1. + ux * vx + uy * vy) / abs cross
                let tangentX, tangentY = x + ux * distance, y + uy * distance
                let direction = if cross > 0. then 1. else -1.
                let cx, cy = tangentX - uy * direction * radius, tangentY + ux * direction * radius
                if finite4 tangentX tangentY cx cy then
                    let x1, y1 = mapPoint m tangentX tangentY
                    let finishX, finishY = mapPoint m (x + vx * distance) (y + vy * distance)
                    let start = atan2 (-ux * direction) (uy * direction)
                    let delta = -atan2 cross (-(ux * vx + uy * vy))
                    line path x1 y1
                    arcCurve path (ellipseMatrix m cx cy radius radius 0.) start delta finishX finishY
    | _ -> line path px py

let private roundRect path m x y w h (radii: float[]) =
    // A negative width or height reflects both the corner assignment and path winding.
    let sx, sy = (if w < 0. then -1. else 1.), (if h < 0. then -1. else 1.)
    let m = if sx = 1. && sy = 1. then m else multiply m { identity with A = sx; D = sy; E = x - sx * x; F = y - sy * y }
    let w, h = abs w, abs h
    let ratio dimension radius = if radius > dimension then dimension / radius else 1.
    let k = min (min (ratio w (radii.[0] + radii.[2])) (ratio w (radii.[6] + radii.[4])))
                (min (ratio h (radii.[1] + radii.[7])) (ratio h (radii.[3] + radii.[5])))
    let tlx, tly = radii.[0] * k, radii.[1] * k
    let trx, try' = radii.[2] * k, radii.[3] * k
    let brx, bry = radii.[4] * k, radii.[5] * k
    let blx, bly = radii.[6] * k, radii.[7] * k
    let px, py = mapPoint m (x + tlx) y
    move path px py
    ellipse path m (x + w - trx) (y + try') trx try' 0. (-Math.PI / 2.) 0. false
    ellipse path m (x + w - brx) (y + h - bry) brx bry 0. 0. (Math.PI / 2.) false
    ellipse path m (x + blx) (y + h - bly) blx bly 0. (Math.PI / 2.) Math.PI false
    ellipse path m (x + tlx) (y + tly) tlx tly 0. Math.PI (1.5 * Math.PI) false
    close path
    path.Point <- Some (mapPoint m x y)

let private pathCommand path m op =
    let p x y = mapPoint m x y
    match op with
    | Command.BeginPath -> beginPath path
    | Command.ClosePath -> close path
    | Command.MoveTo(x, y) when finite2 x y -> let a, b = p x y in move path a b
    | Command.LineTo(x, y) when finite2 x y -> let a, b = p x y in line path a b
    | Command.BezierCurveTo(x, y, a, b, c, d) when finite6 x y a b c d ->
        let x, y = p x y
        let a, b = p a b
        let c, d = p c d
        cubic path x y a b c d
    | Command.QuadraticCurveTo(x, y, a, b) when finite4 x y a b ->
        let x, y = p x y
        let a, b = p a b
        quadratic path x y a b
    | Command.ArcTo(x, y, x2, y2, r) when finite4 x y x2 y2 && isFinite r && r >= 0. ->
        arcTo path m x y x2 y2 r
    | Command.Rect(x, y, w, h) when finite4 x y w h ->
        let a, b = p x y
        move path a b
        let a, b = p (x + w) y
        line path a b
        let a, b = p (x + w) (y + h)
        line path a b
        let a, b = p x (y + h)
        line path a b
        close path
    | Command.RoundRect(x, y, w, h, radii) when finite4 x y w h && radii.Length = 8 -> roundRect path m x y w h radii
    | Command.Ellipse(x, y, rx, ry, angle, startAngle, endAngle, ccw) when finite6 x y rx ry angle startAngle && isFinite endAngle && rx >= 0. && ry >= 0. ->
        ellipse path m x y rx ry angle startAngle endAngle ccw
    | _ -> ()

let executePath path op = pathCommand path identity op

let addPath (destination: Path2D) (source: Path2D) (a, b, c, d, e, f) =
    if not source.Reversed.IsEmpty && finite6 a b c d e f then
        let m = { A = a; B = b; C = c; D = d; E = e; F = f }
        if m = identity && destination.Reversed.IsEmpty then
            destination.Reversed <- source.Reversed
            destination.Forward <- source.Forward
            destination.NeedsMove <- true
            destination.Point <- source.Point
        else
            let mutable reversed = destination.Reversed
            if m = identity then
                for segment in segments source do reversed <- segment :: reversed
                destination.Point <- source.Point
            else
                for segment in segments source do reversed <- mapSegment m segment :: reversed
                destination.Point <- source.Point |> Option.map (fun (x, y) -> mapPoint m x y)
            destination.Reversed <- reversed
            destination.Forward <- None
            destination.NeedsMove <- true

let parsePath data =
    let path = createPath ()
    match SvgPath.parse data with
    | (SvgPath.MoveTo _ :: _) as commands ->
        for sub in SvgPath.toRenderCommands commands do
            for cmd, args in sub.Commands do
                match cmd, args with
                | "M", [x; y] -> move path x y
                | "L", [x; y] -> line path x y
                | "Q", [cx; cy; x; y] -> quadratic path cx cy x y
                | "C", [x1; y1; x2; y2; x; y] -> cubic path x1 y1 x2 y2 x y
                | "A", [rx; ry; rotation; large; sweep; x; y] ->
                    match path.Point with
                    | Some (px, py) when x <> px || y <> py ->
                        if rx = 0. || ry = 0. then line path x y
                        else
                            let arc = SvgPath.arcCenter px py x y rx ry rotation (large <> 0.) (sweep <> 0.)
                            let transform = ellipseMatrix identity arc.X arc.Y arc.Rx arc.Ry arc.Rotation
                            arcCurve path transform arc.Start arc.Sweep x y
                    | _ -> ()
                | "Z", _ -> close path
                | _ -> ()
        // SVG construction ends with a one-point subpath at the last point.
        // Materialize its move only when another segment extends it.
        path.NeedsMove <- true
    | _ -> ()
    path

let private opacity alpha (color: Color) =
    if alpha = 1. then color else { color with A = byte (Math.Round(float color.A * alpha)) }

let private paint node (s: Surface) matrix drawing =
    if s.Width > 0 && s.Height > 0 then
        enqueue (BitmapOp.Paint(node, s.Width, s.Height, matrix, s.State.Clips, drawing))
        s.HasBitmap <- true

let private fill s = opacity s.Alpha s.Fill
let private pen s = { s.Pen with Color = opacity s.Alpha s.Pen.Color }

let private canvasColor (text: string) =
    match CssParser.parseColorValue text with
    | None -> None
    | Some (r, g, b, a) ->
        let hex = "0123456789abcdef"
        let colorHex =
            if a <> 255uy then text.Trim()
            else String [| '#'; hex.[int r >>> 4]; hex.[int r &&& 15]; hex.[int g >>> 4]; hex.[int g &&& 15]; hex.[int b >>> 4]; hex.[int b &&& 15] |]
        Some (Color.rgba r g b a, colorHex)

let private parseFont (text: string) =
    let text = text.Trim()
    let mutable weight = 400
    let mutable italic = false
    let mutable start = 0
    let mutable result = None
    let mutable valid = true
    while start < text.Length && result.IsNone && valid do
        if Char.IsWhiteSpace text.[start] then start <- start + 1
        else
            let mutable e = start
            while e < text.Length && not (Char.IsWhiteSpace text.[e]) && text.[e] <> '/' do e <- e + 1
            let word = text.Substring(start, e - start).ToLowerInvariant()
            match CssParser.parseValue word with
            | CssParser.Length (_, _) ->
                match Units.resolveWithPercentageBase (Some 10.) { Units.Context.defaults with FontSize = 10. } (CssParser.parseValue word) with
                | Some size when size > 0. && isFinite size ->
                    let mutable familyAt = e
                    if familyAt < text.Length && text.[familyAt] = '/' then
                        familyAt <- familyAt + 1
                        while familyAt < text.Length && not (Char.IsWhiteSpace text.[familyAt]) do familyAt <- familyAt + 1
                    let family = text.Substring(familyAt).Trim()
                    if family <> "" then
                        let families = family.Split(',') |> Array.map (fun (f: string) -> f.Trim().Trim([| '"'; '\'' |])) |> Array.toList
                        result <- Some { Css = text; Families = families; Size = size; Weight = weight; Italic = italic }
                | _ -> ()
                valid <- false
            | _ ->
                match word with
                | "italic" | "oblique" -> italic <- true
                | "bold" -> weight <- 700
                | "normal" | "small-caps" -> ()
                | _ ->
                    match Int32.TryParse word with
                    | true, v when v > 0 && v <= 1000 -> weight <- v
                    | _ -> valid <- false
            start <- e
    result

/// The font family/variant part of the same CSS shorthand accepted by the drawing context.
let fontRequest text =
    parseFont text |> Option.map (fun font -> font.Families, font.Weight, font.Italic)

let private fontStyle font =
    { Style.Style.defaults with FontFamily = font.Families; FontSize = font.Size
                                FontWeight = Style.Weight font.Weight
                                FontStyle = if font.Italic then Style.Italic else Style.NormalStyle }

let measureText node text =
    let style = fontStyle (surface node).State.Font
    let width = Fonts.measureTextForStyle style text
    let above, below = Fonts.metricsForStyle style
    width, above, -below

let private drawText node (s: Surface) text x y maxWidth stroke =
    if text <> "" && finite2 x y && not (maxWidth |> Option.exists (fun w -> w <= 0. || not (isFinite w))) then
        let state = s.State
        let font = state.Font
        let width, ascender, descender = measureText node text
        let align =
            match state.TextAlign with
            | "center" -> width / 2.
            | "right" | "end" -> width
            | _ -> 0.
        let baseline =
            match state.TextBaseline with
            | "top" -> ascender
            | "hanging" -> ascender * 0.8
            | "middle" -> (ascender - descender) / 2.
            | "ideographic" | "bottom" -> -descender
            | _ -> 0.
        let factor = match maxWidth with Some m when m < width -> m / width | _ -> 1.
        let runs =
            Fonts.shapeForRendering font.Families font.Size font.Weight font.Italic text (-align) 0.
            |> Option.map (fun run -> { FontSize = font.Size; Glyphs = run.GlyphIds; Positions = run.Positions; Face = run.Face; Weight = run.Weight })
            |> Option.toList
        if not runs.IsEmpty then
            let matrix = multiply state.Transform { identity with A = factor; E = x; F = y + baseline }
            paint node.id s matrix (Drawing.Text(runs, fill state, if stroke then Some (pen state) else None))

let private drawImage node (s: Surface) (source: DomNode) (args: float[]) =
    match current.Surfaces.TryGetValue source.id with
    | true, image when image.HasBitmap && s.State.Alpha > 0. && Array.forall isFinite args ->
        let iw, ih = float image.Width, float image.Height
        let sx, sy, sw, sh, dx, dy, dw, dh =
            match args.Length with
            | 2 -> 0., 0., iw, ih, args.[0], args.[1], iw, ih
            | 4 -> 0., 0., iw, ih, args.[0], args.[1], args.[2], args.[3]
            | 8 -> args.[0], args.[1], args.[2], args.[3], args.[4], args.[5], args.[6], args.[7]
            | _ -> 0., 0., 0., 0., 0., 0., 0., 0.
        if sw <> 0. && sh <> 0. && dw <> 0. && dh <> 0. then
            let normalize p size = if size < 0. then p + size, -size else p, size
            let sx, sw = normalize sx sw
            let sy, sh = normalize sy sh
            let dx, dw = normalize dx dw
            let dy, dh = normalize dy dh
            let left, top = max 0. sx, max 0. sy
            let right, bottom = min iw (sx + sw), min ih (sy + sh)
            if left < right && top < bottom then
                let a, b = dw / sw, dh / sh
                let dx, dy = dx + (left - sx) * a, dy + (top - sy) * b
                let dw, dh = (right - left) * a, (bottom - top) * b
                paint node s s.State.Transform (Drawing.Image(source.id, left, top, right - left, bottom - top, dx, dy, dw, dh, s.State.Smoothing, s.State.Alpha))
    | _ -> ()

let execute (node: DomNode) op =
    let s = surface node
    let state = s.State
    let p x y = mapPoint state.Transform x y
    let id = node.id
    match op with
    | Command.Save -> s.Saved <- state :: s.Saved
    | Command.Restore ->
        match s.Saved with saved :: rest -> s.State <- saved; s.Saved <- rest | [] -> ()
    | Command.Reset -> resetContext id s
    | Command.Fill evenOdd when not s.Path.Reversed.IsEmpty && state.Alpha > 0. ->
        paint id s identity (Drawing.Fill(segments s.Path, evenOdd, fill state))
    | Command.Stroke when not s.Path.Reversed.IsEmpty && state.Alpha > 0. ->
        match inverse state.Transform with
        | Some m ->
            let path = segments s.Path
            paint id s state.Transform (Drawing.Stroke((if state.Transform = identity then path else List.map (mapSegment m) path), pen state))
        | None -> ()
    | Command.Clip evenOdd -> s.State <- { state with Clips = { Geometry = segments s.Path; EvenOdd = evenOdd } :: state.Clips }
    | Command.FillPath(path, evenOdd) when not path.Reversed.IsEmpty && state.Alpha > 0. ->
        paint id s state.Transform (Drawing.Fill(segments path, evenOdd, fill state))
    | Command.StrokePath path when not path.Reversed.IsEmpty && state.Alpha > 0. ->
        paint id s state.Transform (Drawing.Stroke(segments path, pen state))
    | Command.ClipPath(path, evenOdd) ->
        let geometry = segments path
        let geometry = if state.Transform = identity then geometry else List.map (mapSegment state.Transform) geometry
        s.State <- { state with Clips = { Geometry = geometry; EvenOdd = evenOdd } :: state.Clips }
    | Command.FillRect(x, y, w, h) when finite4 x y w h && w <> 0. && h <> 0. && state.Alpha > 0. ->
        paint id s state.Transform (Drawing.Fill(rectPath x y w h, false, fill state))
    | Command.StrokeRect(x, y, w, h) when finite4 x y w h && (w <> 0. || h <> 0.) && state.Alpha > 0. ->
        paint id s state.Transform (Drawing.Stroke(rectPath x y w h, pen state))
    | Command.ClearRect(x, y, w, h) when s.HasBitmap && finite4 x y w h && w <> 0. && h <> 0. ->
        let m = state.Transform
        let ax, ay = p x y
        let bx, by = p (x + w) (y + h)
        if state.Clips.IsEmpty && m.B = 0. && m.C = 0. && min ax bx <= 0. && min ay by <= 0.
            && max ax bx >= float s.Width && max ay by >= float s.Height then resetPixels id s
        else paint id s m (Drawing.Clear(rectPath x y w h))
    | Command.Transform(a, b, c, d, e, f) when finite6 a b c d e f ->
        s.State <- { state with Transform = multiply state.Transform { A = a; B = b; C = c; D = d; E = e; F = f } }
    | Command.SetTransform(a, b, c, d, e, f) when finite6 a b c d e f ->
        s.State <- { state with Transform = { A = a; B = b; C = c; D = d; E = e; F = f } }
    | Command.DrawImage(src, args) -> drawImage id s src args
    | Command.SetFillStyle text ->
        match canvasColor text with Some (color, css) -> s.State <- { state with FillStyle = css; Fill = color } | None -> ()
    | Command.SetStrokeStyle text ->
        match canvasColor text with Some (color, css) -> s.State <- { state with StrokeStyle = css; Pen = { state.Pen with Color = color } } | None -> ()
    | Command.SetLineWidth w when w > 0. && isFinite w -> s.State <- { state with Pen = { state.Pen with Width = w } }
    | Command.SetGlobalAlpha a when a >= 0. && a <= 1. -> s.State <- { state with Alpha = a }
    | Command.SetLineCap c when c = "butt" || c = "round" || c = "square" -> s.State <- { state with Pen = { state.Pen with Cap = c } }
    | Command.SetLineJoin j when j = "miter" || j = "round" || j = "bevel" -> s.State <- { state with Pen = { state.Pen with Join = j } }
    | Command.SetMiterLimit m when m > 0. && isFinite m -> s.State <- { state with Pen = { state.Pen with Miter = m } }
    | Command.SetLineDash d when Array.forall (fun v -> v >= 0. && isFinite v) d ->
        let dash = Array.toList d
        s.State <- { state with Pen = { state.Pen with Dash = if d.Length % 2 = 1 then dash @ dash else dash } }
    | Command.SetLineDashOffset o when isFinite o -> s.State <- { state with Pen = { state.Pen with Offset = o } }
    | Command.SetImageSmoothingEnabled value -> s.State <- { state with Smoothing = value }
    | Command.SetFont font -> match parseFont font with Some font -> s.State <- { state with Font = font } | None -> ()
    | Command.SetTextAlign a when a = "start" || a = "end" || a = "center" || a = "left" || a = "right" -> s.State <- { state with TextAlign = a }
    | Command.SetTextBaseline b when b = "top" || b = "hanging" || b = "middle" || b = "alphabetic" || b = "ideographic" || b = "bottom" ->
        s.State <- { state with TextBaseline = b }
    | Command.FillText(text, x, y, maxWidth) when state.Alpha > 0. -> drawText node s text x y maxWidth false
    | Command.StrokeText(text, x, y, maxWidth) when state.Alpha > 0. -> drawText node s text x y maxWidth true
    | Command.PutImageData(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, pixels)
        when s.Width > 0 && s.Height > 0 && pixels.Length >= sw * sh * 4 ->
        let mutable sx = dirtyX
        let mutable sy = dirtyY
        let mutable dw = dirtyW
        let mutable dh = dirtyH
        if dw < 0 then sx <- sx + dw; dw <- -dw
        if dh < 0 then sy <- sy + dh; dh <- -dh
        let x0 = max (max 0 sx) (-dx)
        let y0 = max (max 0 sy) (-dy)
        let x1 = min (min sw (sx + dw)) (s.Width - dx)
        let y1 = min (min sh (sy + dh)) (s.Height - dy)
        let cw = x1 - x0
        let ch = y1 - y0
        if cw > 0 && ch > 0 && sw > 0 && sh > 0 then
            let fullOverwrite = dx = 0 && dy = 0 && x0 = 0 && y0 = 0 && cw = s.Width && ch = s.Height && sw = s.Width && sh = s.Height
            if fullOverwrite then
                let referenced =
                    current.Pending
                    |> List.exists (function
                        | BitmapOp.Paint(_, _, _, _, _, Drawing.Image(source, _, _, _, _, _, _, _, _, _, _)) -> source = id
                        | _ -> false)
                if not referenced then
                    current.Pending <-
                        current.Pending
                        |> List.filter (function
                            | BitmapOp.Reset n
                            | BitmapOp.Paint(n, _, _, _, _, _) -> n <> id)
            enqueue (BitmapOp.Paint(id, s.Width, s.Height, identity, [], Drawing.PutImageData(sw, sh, dx, dy, x0, y0, cw, ch, pixels)))
            s.HasBitmap <- true
    | Command.PutImageDataShm(sw, sh, dx, dy, dirtyX, dirtyY, dirtyW, dirtyH, shmOffset, byteLen)
        when s.Width > 0 && s.Height > 0 && shmOffset >= 0 && byteLen >= sw * sh * 4 ->
        let mutable sx = dirtyX
        let mutable sy = dirtyY
        let mutable dw = dirtyW
        let mutable dh = dirtyH
        if dw < 0 then sx <- sx + dw; dw <- -dw
        if dh < 0 then sy <- sy + dh; dh <- -dh
        let x0 = max (max 0 sx) (-dx)
        let y0 = max (max 0 sy) (-dy)
        let x1 = min (min sw (sx + dw)) (s.Width - dx)
        let y1 = min (min sh (sy + dh)) (s.Height - dy)
        let cw = x1 - x0
        let ch = y1 - y0
        if cw > 0 && ch > 0 && sw > 0 && sh > 0 then
            let fullOverwrite = dx = 0 && dy = 0 && x0 = 0 && y0 = 0 && cw = s.Width && ch = s.Height && sw = s.Width && sh = s.Height
            if fullOverwrite then
                let referenced =
                    current.Pending
                    |> List.exists (function
                        | BitmapOp.Paint(_, _, _, _, _, Drawing.Image(source, _, _, _, _, _, _, _, _, _, _)) -> source = id
                        | _ -> false)
                if not referenced then
                    current.Pending <-
                        current.Pending
                        |> List.filter (function
                            | BitmapOp.Reset n
                            | BitmapOp.Paint(n, _, _, _, _, _) -> n <> id)
            enqueue (BitmapOp.Paint(id, s.Width, s.Height, identity, [], Drawing.PutImageDataShm(sw, sh, dx, dy, x0, y0, cw, ch, shmOffset, byteLen)))
            s.HasBitmap <- true
    | _ -> pathCommand s.Path state.Transform op

let getString node index =
    let state = (surface node).State
    match index with
    | 0 -> state.FillStyle | 1 -> state.StrokeStyle | 2 -> state.Pen.Cap | 3 -> state.Pen.Join
    | 4 -> state.Font.Css | 5 -> state.TextAlign | 6 -> state.TextBaseline
    | _ -> invalidArg "index" "Unknown canvas string attribute"

let getNumber node index =
    let state = (surface node).State
    match index with
    | 0 -> state.Pen.Width | 1 -> state.Alpha | 2 -> state.Pen.Miter | 3 -> state.Pen.Offset
    | _ -> invalidArg "index" "Unknown canvas numeric attribute"

let getImageSmoothingEnabled node = (surface node).State.Smoothing
let getLineDash node = (surface node).State.Pen.Dash |> List.toArray
let getTransform node =
    let m = (surface node).State.Transform
    [| m.A; m.B; m.C; m.D; m.E; m.F |]

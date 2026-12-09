/// Bitmap backing for the VM's 2D canvases. A published frame is never modified: both the
/// renderer and drawImage retain the framebuffer that was current at the time of their draw.
module Browser.CanvasRaster

open System.Collections.Generic
open Browser.CanvasBacking
open Rbt.Renderer
open Rbt.Renderer.Types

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
        for id in dirty do finish canvases.[id] |> ignore
        dirty.Clear()

    member _.Resolve(id: int) =
        match canvases.TryGetValue id with
        | true, s -> s.Published |> Option.defaultWith (fun () -> failwithf "Canvas %d has no published bitmap" id)
        | _ -> failwithf "Canvas %d does not belong to this document" id

    member _.Clear() =
        canvases.Clear()
        dirty.Clear()
        area <- 0L

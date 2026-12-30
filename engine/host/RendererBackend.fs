/// Execute DrawOps by translating to Rbt.Renderer.Cmd lists
/// This replaces SkiaBackend for rendering via the custom renderer
module Browser.RendererBackend

open System.Collections.Concurrent
open System.Runtime.CompilerServices
open Browser.DrawOp

// Module abbreviation to avoid name conflicts with DrawOp's Color, FillRule, Filter, etc.
module R = Rbt.Renderer.Types

// A 1:1 smooth DrawImage is almost a Blit, but the renderer normalizes pixel
// centres and then multiplies back. A one-ulp miss can truncate a channel by
// one. Keep those samples, including their alpha, exactly as Raster draws them.
let private canvasColumnCache = ConcurrentDictionary<int, bool * struct (int * float)[]>()

let private getCanvasAxisInfo (size: int) : bool * struct (int * float)[] =
    match canvasColumnCache.TryGetValue size with
    | true, info -> info
    | false, _ ->
        let columns = ResizeArray<struct (int * float)>()
        for i = 0 to size - 1 do
            let u = (float i + 0.5) / float size * float size - 0.5
            if u <> float i then columns.Add(struct (i, u))
        let info = (columns.Count = 0, columns.ToArray())
        if canvasColumnCache.Count < 64 then
            canvasColumnCache.TryAdd(size, info) |> ignore
        info

let private sampleCanvas (src: R.Framebuffer) =
    let inline coordinate size i = (float i + 0.5) / float size * float size - 0.5
    let exactW, columns = getCanvasAxisInfo src.W
    let exactH, _ = getCanvasAxisInfo src.H
    if exactW && exactH then src
    else
        // Usually only one axis misses its centre. Interpolate that pair
        // directly, retaining the renderer's truncation and channel order.
        let inline mix (a: uint32) (b: uint32) t =
            let inline channel x y = byte (float x + (float y - float x) * t)
            R.Pixel.pack (channel (R.Pixel.b a) (R.Pixel.b b)) (channel (R.Pixel.g a) (R.Pixel.g b))
                         (channel (R.Pixel.r a) (R.Pixel.r b)) (channel (R.Pixel.a a) (R.Pixel.a b))
        let pixels = System.GC.AllocateUninitializedArray<uint32>(src.W * src.H)
        let original = src.Px.Span
        for y = 0 to src.H - 1 do
            let row = y * src.W
            let v = coordinate src.H y
            if v = float y then
                original.Slice(row, src.W).CopyTo(System.Span<uint32>(pixels, row, src.W))
                for c = 0 to columns.Length - 1 do
                    let struct (x, u) = columns.[c]
                    let left = int (floor u)
                    let a = original.[row + max 0 left]
                    let b = original.[row + min (src.W - 1) (left + 1)]
                    pixels.[row + x] <- mix a b (u - float left)
            else
                let top = int (floor v)
                let a = max 0 top * src.W
                let b = min (src.H - 1) (top + 1) * src.W
                let t = v - float top
                for x = 0 to src.W - 1 do
                    pixels.[row + x] <- mix original.[a + x] original.[b + x] t
                for c = 0 to columns.Length - 1 do
                    let struct (x, u) = columns.[c]
                    pixels.[row + x] <- Rbt.Renderer.Raster.sampleBilinear src u v
        R.Framebuffer.ofArray pixels src.W src.H

// CanvasRaster publishes immutable snapshots. Sample lazily, after culling,
// and never change the pixels retained for readback or subsequent draws.
let private canvasSamples = ConditionalWeakTable<R.Framebuffer, Lazy<R.Framebuffer>>()

let internal registerCanvasFrame (frame: R.Framebuffer) =
    canvasSamples.GetValue(frame, fun src -> lazy (sampleCanvas src)) |> ignore
    frame

let private reducedImageCache =
    ConditionalWeakTable<R.Framebuffer, ConcurrentDictionary<struct (int * int * int * int * int * int), R.Framebuffer * R.Rect>>()

let private getReducedImage (srcFb: R.Framebuffer) (srcRect: R.Rect) (dstRect: R.Rect) (transform: R.Matrix3x2) : R.Framebuffer * R.Rect * R.Rect * bool =
    let sx, sy = float srcRect.Pos.X, float srcRect.Pos.Y
    let sw, sh = float srcRect.Size.X, float srcRect.Size.Y
    let dx, dy = float dstRect.Pos.X, float dstRect.Pos.Y
    let dw, dh = float dstRect.Size.X, float dstRect.Size.Y
    let xAxis = sqrt (transform.M11 * transform.M11 + transform.M12 * transform.M12)
    let yAxis = sqrt (transform.M21 * transform.M21 + transform.M22 * transform.M22)
    let determinant = abs (transform.M11 * transform.M22 - transform.M12 * transform.M21)
    let xLength = if yAxis > 0.0 then abs dw * determinant / yAxis else 0.0
    let yLength = if xAxis > 0.0 then abs dh * determinant / xAxis else 0.0
    let isAxisAlignedUnscaled =
        transform.M11 = 1.0 && transform.M12 = 0.0 && transform.M21 = 0.0 && transform.M22 = 1.0
    if srcFb.W <= 0 || srcFb.H <= 0 || sw <= 0.0 || sh <= 0.0 || xLength <= 0.0 || yLength <= 0.0 ||
       (xLength >= sw && yLength >= sh) then
        srcFb, srcRect, dstRect, true
    else
        let targetW =
            if isAxisAlignedUnscaled then float (max 1 (int (round (min sw xLength))))
            else min sw xLength
        let targetH =
            if isAxisAlignedUnscaled then float (max 1 (int (round (min sh yLength))))
            else min sh yLength
        let rw = max 1 (int (ceil targetW))
        let rh = max 1 (int (ceil targetH))
        let key =
            struct (
                int (round (sx * 100.0)),
                int (round (sy * 100.0)),
                int (round (sw * 100.0)),
                int (round (sh * 100.0)),
                rw,
                rh)
        let perFb = reducedImageCache.GetOrCreateValue(srcFb)
        let reducedFb, reducedSrc =
            perFb.GetOrAdd(key, fun _ ->
                let targetDst = R.rect dx dy (float rw) (float rh)
                Rbt.Renderer.ImageReduction.prepare srcFb srcRect targetDst R.Matrix3x2.identity)
        if isAxisAlignedUnscaled && xLength <= sw && yLength <= sh
           && abs (float reducedFb.W - dw) <= 1.0 && abs (float reducedFb.H - dh) <= 1.0 then
            // Pre-filtered to 1:1 device pixels; smooth=false hits tryDrawImageUnscaled span CopyTo
            // even at fractional dx/dy without losing prefilter quality.
            reducedFb, reducedSrc, R.rect dx dy (float reducedFb.W) (float reducedFb.H), false
        else
            reducedFb, reducedSrc, dstRect, true

// Prepare visible raster images after culling: substitute 1:1 canvas Blit and
// defer expensive ImageReduction downscaling until offscreen images are culled away.
let rec private prepareRasterCmd (m: R.Matrix3x2) (canCanvasBlit: bool) (cmd: Rbt.Renderer.Cmd) : Rbt.Renderer.Cmd =
    let inline integral (x: float) = float (int x) = x
    match cmd with
    | Rbt.Renderer.Cmd.DrawImage(src, region, dst, true) ->
        if canCanvasBlit
           && region.Pos.X = 0.0<R.px> && region.Pos.Y = 0.0<R.px>
           && float region.Size.X = float src.W && float region.Size.Y = float src.H
           && dst.Size = region.Size && integral (float dst.Pos.X) && integral (float dst.Pos.Y) then
            match canvasSamples.TryGetValue src with
            | true, samples -> Rbt.Renderer.Cmd.Blit(samples.Value, dst.Pos, 1.0)
            | _ ->
                let outFb, outSrc, outDst, smooth = getReducedImage src region dst m
                if obj.ReferenceEquals(outFb, src) && obj.ReferenceEquals(outSrc, region) && obj.ReferenceEquals(outDst, dst) && smooth then cmd
                else Rbt.Renderer.Cmd.DrawImage(outFb, outSrc, outDst, smooth)
        else
            let outFb, outSrc, outDst, smooth = getReducedImage src region dst m
            if obj.ReferenceEquals(outFb, src) && obj.ReferenceEquals(outSrc, region) && obj.ReferenceEquals(outDst, dst) && smooth then cmd
            else Rbt.Renderer.Cmd.DrawImage(outFb, outSrc, outDst, smooth)
    | Rbt.Renderer.Cmd.Group(gm, op, children) ->
        let children' = prepareRasterImages (R.Matrix3x2.multiply gm m) children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.Group(gm, op, children')
    | Rbt.Renderer.Cmd.Clip(p, r, children) ->
        let children' = prepareRasterImages m children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.Clip(p, r, children')
    | Rbt.Renderer.Cmd.Mask(mask, children) ->
        let children' = prepareRasterImages m children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.Mask(mask, children')
    | Rbt.Renderer.Cmd.Filtered(fs, children) ->
        let children' = prepareRasterImages m children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.Filtered(fs, children')
    | Rbt.Renderer.Cmd.Blend(bm, children) ->
        let children' = prepareRasterImages m children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.Blend(bm, children')
    | Rbt.Renderer.Cmd.AntiAlias(s, children) ->
        let children' = prepareRasterImages m children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.AntiAlias(s, children')
    | Rbt.Renderer.Cmd.BackdropFilter(p, r, fs, children) ->
        let children' = prepareRasterImages m children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.BackdropFilter(p, r, fs, children')
    | Rbt.Renderer.Cmd.TransparencyGroup(iso, ko, op, bm, mask, children) ->
        let children' = prepareRasterImages m children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.TransparencyGroup(iso, ko, op, bm, mask, children')
    | Rbt.Renderer.Cmd.ColorManagedGroup(conv, iso, ko, op, bm, mask, children) ->
        let children' = prepareRasterImages m children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.ColorManagedGroup(conv, iso, ko, op, bm, mask, children')
    | Rbt.Renderer.Cmd.ColorManagedGroup4(conv, iso, ko, op, bm, mask, children) ->
        let children' = prepareRasterImages m children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.ColorManagedGroup4(conv, iso, ko, op, bm, mask, children')
    | Rbt.Renderer.Cmd.SaveRestore children ->
        let children' = prepareRasterImages m children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.SaveRestore children'
    | other -> other

and prepareRasterImages (m: R.Matrix3x2) (commands: Rbt.Renderer.Cmd list) : Rbt.Renderer.Cmd list =
    let inline integral (x: float) = float (int x) = x
    let canCanvasBlit =
        m.M11 = 1.0 && m.M22 = 1.0 && m.M12 = 0.0 && m.M21 = 0.0
        && integral m.DX && integral m.DY
    let mutable cur = commands
    let mutable buf : ResizeArray<Rbt.Renderer.Cmd> = null
    while not cur.IsEmpty do
        let head = cur.Head
        let head' = prepareRasterCmd m canCanvasBlit head
        if not (isNull buf) then
            buf.Add(head')
        elif not (obj.ReferenceEquals(head', head)) then
            let b = ResizeArray<Rbt.Renderer.Cmd>()
            let mutable prefix = commands
            while not (obj.ReferenceEquals(prefix, cur)) do
                b.Add(prefix.Head)
                prefix <- prefix.Tail
            b.Add(head')
            buf <- b
        cur <- cur.Tail
    if isNull buf then commands
    else
        let mutable acc = []
        for i = buf.Count - 1 downto 0 do
            acc <- buf.[i] :: acc
        acc

// ============================================================================
// State tracking
// ============================================================================

type private RenderState = {
    mutable FillColor: R.Color
    mutable StrokeColor: R.Color
    mutable LineWidth: float
    mutable StrokeCap: R.LineCap
    mutable StrokeJoin: R.LineJoin
    mutable DashArray: float<R.px> list
    mutable DashOffset: float<R.px>
    mutable Opacity: float
    mutable FontFamilies: string list
    mutable FontSize: float
    mutable FontWeight: int
    mutable FontItalic: bool
}

let private createState () = {
    FillColor = R.Color.black
    StrokeColor = R.Color.black
    LineWidth = 1.0
    StrokeCap = R.Butt
    StrokeJoin = R.Miter
    DashArray = []
    DashOffset = 0.0<R.px>
    Opacity = 1.0
    FontFamilies = ["sans-serif"]
    FontSize = 16.0
    FontWeight = 400
    FontItalic = false
}

let private copyState (s: RenderState) = {
    FillColor = s.FillColor
    StrokeColor = s.StrokeColor
    LineWidth = s.LineWidth
    StrokeCap = s.StrokeCap
    StrokeJoin = s.StrokeJoin
    DashArray = s.DashArray
    DashOffset = s.DashOffset
    Opacity = s.Opacity
    FontFamilies = s.FontFamilies
    FontSize = s.FontSize
    FontWeight = s.FontWeight
    FontItalic = s.FontItalic
}

// ============================================================================
// Color conversion
// ============================================================================

let private toColor (c: DrawOp.Color) : R.Color =
    R.Color.rgba c.R c.G c.B c.A

let private applyOpacity (opacity: float) (c: R.Color) : R.Color =
    if opacity >= 1.0 then c
    else R.Color.rgba c.R c.G c.B (byte (float c.A * opacity))

let private toGradientStops (opacity: float) (stops: (float * DrawOp.Color) list) : R.GradientStop list =
    stops |> List.map (fun (offset, c) -> { R.Offset = offset; R.StopColor = applyOpacity opacity (toColor c) })

// ============================================================================
// SVG path cache
// ============================================================================

let private pathCache = System.Collections.Generic.Dictionary<string, R.PathSeg list * (float * float * float * float) option>()
let private pathCacheMaxEntries = 1024

let private computePathBounds (segs: R.PathSeg list) : (float * float * float * float) option =
    if List.isEmpty segs then None
    else
        let mutable minX = System.Double.PositiveInfinity
        let mutable minY = System.Double.PositiveInfinity
        let mutable maxX = System.Double.NegativeInfinity
        let mutable maxY = System.Double.NegativeInfinity
        let inline addPt x y =
            if x < minX then minX <- x
            if y < minY then minY <- y
            if x > maxX then maxX <- x
            if y > maxY then maxY <- y
        let mutable hasArc = false
        for seg in segs do
            match seg with
            | R.MoveTo p | R.LineTo p -> addPt (float p.X) (float p.Y)
            | R.QuadTo (cp, pt) ->
                addPt (float cp.X) (float cp.Y)
                addPt (float pt.X) (float pt.Y)
            | R.CubicTo (cp1, cp2, pt) ->
                addPt (float cp1.X) (float cp1.Y)
                addPt (float cp2.X) (float cp2.Y)
                addPt (float pt.X) (float pt.Y)
            | R.ArcTo _ -> hasArc <- true
            | R.Close -> ()
        if hasArc then
            minX <- System.Double.PositiveInfinity
            minY <- System.Double.PositiveInfinity
            maxX <- System.Double.NegativeInfinity
            maxY <- System.Double.NegativeInfinity
            for contour in Rbt.Renderer.Raster.flattenPath segs do
                for (x, y) in contour do
                    addPt x y
        if System.Double.IsFinite minX && System.Double.IsFinite minY
           && System.Double.IsFinite maxX && System.Double.IsFinite maxY
           && maxX > minX && maxY > minY then
            Some (minX, minY, maxX, maxY)
        else
            None

let private parseSvgPathWithBounds (data: string) : R.PathSeg list * (float * float * float * float) option =
    match pathCache.TryGetValue(data) with
    | true, cached -> cached
    | _ ->
        if pathCache.Count >= pathCacheMaxEntries then
            pathCache.Clear()
        let segs = Rbt.Renderer.SvgPath.parse data
        let entry = (segs, computePathBounds segs)
        pathCache.[data] <- entry
        entry

let private parseSvgPath (data: string) : R.PathSeg list =
    fst (parseSvgPathWithBounds data)

// ============================================================================
// Fill rule conversion
// ============================================================================

let private toFillRule (r: DrawOp.FillRule) : R.FillRule =
    match r with
    | DrawOp.NonZero -> R.NonZero
    | DrawOp.EvenOdd -> R.EvenOdd

// ============================================================================
// Stroke style helpers
// ============================================================================

let private makeStrokeStyle (state: RenderState) : R.StrokeStyle =
    { Width = state.LineWidth * 1.0<R.px>
      Cap = state.StrokeCap
      Join = state.StrokeJoin
      Paint = R.Solid (applyOpacity state.Opacity state.StrokeColor)
      DashArray = state.DashArray
      DashOffset = state.DashOffset
      MiterLimit = 4.0 }

// ============================================================================
// Polygon / polyline to path
// ============================================================================

let private pointsToPath (points: (float * float) list) (close: bool) : R.PathSeg list =
    match points with
    | [] -> []
    | (x, y) :: rest ->
        [ yield R.MoveTo(R.vec2 x y)
          for (px, py) in rest do yield R.LineTo(R.vec2 px py)
          if close then yield R.Close ]

// ============================================================================
// Rect to path
// ============================================================================

let private rectPath x y w h : R.PathSeg list =
    [ R.MoveTo(R.vec2 x y); R.LineTo(R.vec2 (x+w) y); R.LineTo(R.vec2 (x+w) (y+h)); R.LineTo(R.vec2 x (y+h)); R.Close ]

/// Fill path for a gradient background: a rounded rect when the box has a
/// border-radius (so the gradient clips to the corners), else a plain rect.
let private gradientFillPath x y w h (radius: float option) : R.PathSeg list =
    match radius with
    | Some r when r > 0.0 -> Rbt.Renderer.Raster.roundedRectPath (R.rect x y w h) (r * 1.0<R.px>)
    | _ -> rectPath x y w h

// ============================================================================
// Gradient angle to p0/p1 conversion
// ============================================================================

let private linearGradientEndpoints (x: float) (y: float) (w: float) (h: float) (angle: float) =
    let radians = (angle - 90.0) * System.Math.PI / 180.0
    let cssRad = angle * System.Math.PI / 180.0
    let cx = x + w / 2.0
    let cy = y + h / 2.0
    let halfLen = (abs (w * sin cssRad) + abs (h * cos cssRad)) / 2.0
    let p0 = R.vec2 (cx - halfLen * cos radians) (cy - halfLen * sin radians)
    let p1 = R.vec2 (cx + halfLen * cos radians) (cy + halfLen * sin radians)
    (p0, p1)

// ============================================================================
// Font resolution
// ============================================================================

let mutable private loadedFont: Rbt.Renderer.Text.FontData option = None

/// Rasterized variable-font glyph bitmaps for axis-aligned 1x text up to 48px.
/// Key: (face, weight, ppemQ4, glyphId, subXY, bgra). Value: None = empty glyph, Some (fb, bx0, by0).
let private varGlyphCache = ConcurrentDictionary<struct (int * int * int * int * int * uint32), (R.Framebuffer * int * int) option>()
let private varGlyphCacheMaxEntries = 8192

let private glyphOutlineBounds (segs: R.PathSeg list) (scale: float) (ox: float) (oy: float) : (int * int * int * int) option =
    if segs.IsEmpty then None
    else
        let mutable minX = System.Double.PositiveInfinity
        let mutable minY = System.Double.PositiveInfinity
        let mutable maxX = System.Double.NegativeInfinity
        let mutable maxY = System.Double.NegativeInfinity
        let inline addPt x y =
            if x < minX then minX <- x
            if y < minY then minY <- y
            if x > maxX then maxX <- x
            if y > maxY then maxY <- y
        for seg in segs do
            match seg with
            | R.MoveTo p | R.LineTo p ->
                addPt (ox + float p.X * scale) (oy + float p.Y * scale)
            | R.QuadTo (cp, pt) ->
                addPt (ox + float cp.X * scale) (oy + float cp.Y * scale)
                addPt (ox + float pt.X * scale) (oy + float pt.Y * scale)
            | R.CubicTo (cp1, cp2, pt) ->
                addPt (ox + float cp1.X * scale) (oy + float cp1.Y * scale)
                addPt (ox + float cp2.X * scale) (oy + float cp2.Y * scale)
                addPt (ox + float pt.X * scale) (oy + float pt.Y * scale)
            | R.ArcTo (_, _, _, _, _, pt) ->
                addPt (ox + float pt.X * scale) (oy + float pt.Y * scale)
            | R.Close -> ()
        if System.Double.IsFinite minX && System.Double.IsFinite minY
           && maxX > minX && maxY > minY then
            let bx0 = int (floor minX) - 1
            let by0 = int (floor minY) - 1
            let bx1 = int (ceil maxX) + 1
            let by1 = int (ceil maxY) + 1
            let w = bx1 - bx0
            let h = by1 - by0
            if w > 0 && h > 0 && w <= 128 && h <= 128 then Some (bx0, by0, w, h)
            else None
        else None

/// Glyphs of a variable face drawn away from its default instance, as one filled path of their
/// outlines at the weight's coordinate (Browser.FontCache.tryInstanceInfo); None for every other
/// face, which the renderer draws as glyphs.
let private instanceGlyphPathWithInfo (info: (float * (int -> R.PathSeg list)) option) (fontSize: float) (glyphIds: uint16[]) (positions: (float * float)[]) : R.PathSeg list option =
    match info with
    | Some (upem, outline) ->
        let scale = fontSize / upem
        Some [ for i in 0 .. glyphIds.Length - 1 do
                 let (gx, gy) = positions.[i]
                 for seg in outline (int glyphIds.[i]) do
                     yield Rbt.Renderer.Text.translatePathSeg gx gy scale seg ]
    | None -> None

let private varGlyphCmdsScratch =
    new System.Threading.ThreadLocal<ResizeArray<Rbt.Renderer.Cmd>>(fun () -> ResizeArray<Rbt.Renderer.Cmd>(64))

let private varGlyphBackendScratch =
    new System.Threading.ThreadLocal<Rbt.Renderer.Backend>(fun () -> Rbt.Renderer.Raster.create ())

let private tryEmitCachedVariableGlyphsWithInfo
    (face: int) (weight: int) (fontSize: float)
    (info: (float * (int -> R.PathSeg list)) option)
    (glyphIds: uint16[]) (positions: (float * float)[])
    (color: R.Color) (lin: R.Matrix3x2) (emit: Rbt.Renderer.Cmd -> unit) : bool =
    if lin.M11 <> 1.0 || lin.M22 <> 1.0 || lin.M12 <> 0.0 || lin.M21 <> 0.0
       || fontSize <= 0.0 || fontSize > 48.0 then
        false
    else
        match info with
        | None -> false
        | Some (upem, outline) ->
            if color.A = 0uy then true
            else
                let ppemQ4 = int (round (fontSize * 4.0))
                let scale = fontSize / upem
                let colorKey = (uint32 color.A <<< 24) ||| (uint32 color.R <<< 16) ||| (uint32 color.G <<< 8) ||| uint32 color.B
                let cmds = varGlyphCmdsScratch.Value
                cmds.Clear()
                let mutable allOk = true
                let mutable i = 0
                while allOk && i < glyphIds.Length do
                    let gid = int glyphIds.[i]
                    let (gx, gy) = positions.[i]
                    let fx = floor gx
                    let fy = floor gy
                    let subX = (int (floor ((gx - fx) * 4.0))) &&& 3
                    let subY = (int (floor ((gy - fy) * 4.0))) &&& 3
                    let subXY = subX ||| (subY <<< 2)
                    let key = struct (face, weight, ppemQ4, gid, subXY, colorKey)
                    match varGlyphCache.TryGetValue key with
                    | true, Some (fb, bx0, by0) ->
                        cmds.Add(Rbt.Renderer.Cmd.Blit(fb, R.vec2 (fx + float bx0) (fy + float by0), 1.0))
                    | true, None -> ()
                    | false, _ ->
                        let rawSegs = outline gid
                        if rawSegs.IsEmpty then
                            if varGlyphCache.Count < varGlyphCacheMaxEntries then
                                varGlyphCache.TryAdd(key, None) |> ignore
                        else
                            let ox = float subX * 0.25
                            let oy = float subY * 0.25
                            match glyphOutlineBounds rawSegs scale ox oy with
                            | None ->
                                allOk <- false
                            | Some (bx0, by0, w, h) ->
                                let translated =
                                    rawSegs |> List.map (Rbt.Renderer.Text.translatePathSeg (ox - float bx0) (oy - float by0) scale)
                                let backend = varGlyphBackendScratch.Value
                                backend.Init w h
                                backend.Submit
                                    [ Rbt.Renderer.Cmd.Clear (R.Color.rgba 0uy 0uy 0uy 0uy)
                                      Rbt.Renderer.Cmd.FillPath(translated, R.Solid color, R.NonZero) ]
                                let fb = backend.Finish()
                                if varGlyphCache.Count < varGlyphCacheMaxEntries then
                                    varGlyphCache.TryAdd(key, Some (fb, bx0, by0)) |> ignore
                                cmds.Add(Rbt.Renderer.Cmd.Blit(fb, R.vec2 (fx + float bx0) (fy + float by0), 1.0))
                    i <- i + 1
                if allOk then
                    for cmd in cmds do emit cmd
                    cmds.Clear()
                    true
                else
                    cmds.Clear()
                    false

let private getFont () =
    match loadedFont with
    | Some f -> f
    | None ->
        let candidates = [
            System.IO.Path.Combine(System.AppContext.BaseDirectory, "NotoSans-Regular.ttf")
            "NotoSans-Regular.ttf"
            "../rbt-renderer/NotoSans-Regular.ttf"
            "../../rbt-renderer/NotoSans-Regular.ttf"
            "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf"
            "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"
            "/usr/share/fonts/TTF/DejaVuSans.ttf" ]
        let path =
            candidates
            |> List.tryFind System.IO.File.Exists
            |> Option.defaultWith (fun () -> failwith "No font found for RendererBackend")
        let f = Rbt.Renderer.Text.loadFontFile path
        loadedFont <- Some f
        f

// ============================================================================
// Filter conversion
// ============================================================================

let private toFilter (f: DrawOp.Filter) : R.Filter =
    match f with
    | DrawOp.FilterGrayscale v -> R.Grayscale (float v)
    | DrawOp.FilterSepia v -> R.Sepia (float v)
    | DrawOp.FilterBrightness v -> R.Brightness (float v)
    | DrawOp.FilterContrast v -> R.Contrast (float v)
    | DrawOp.FilterSaturate v -> R.Saturate (float v)
    | DrawOp.FilterInvert v -> R.Invert (float v)
    | DrawOp.FilterOpacity v -> R.OpacityFilter (float v)
    | DrawOp.FilterBlur v -> R.Blur (int v)
    | DrawOp.FilterHueRotate v -> R.HueRotate (float v)

// ============================================================================
// Main translation
// ============================================================================

type ScrollTransform =
    | FixedLayer
    | StickyLayer of
        baseX: float * baseY: float * boxW: float * boxH: float *
        leftOpt: float option * rightOpt: float option * topOpt: float option * bottomOpt: float option *
        containingBlock: (float * float * float * float) option *
        portX: float * portY: float * portW: float * portH: float

type private ScrollNode =
    | StaticCmds of Rbt.Renderer.Cmd list
    | DynamicLayer of kind: ScrollTransform * children: ScrollNode list
    | WrapClip of path: R.PathSeg list * fillRule: R.FillRule * boundsClip: (R.PathSeg list) option * children: ScrollNode list
    | WrapMask of mask: Rbt.Renderer.Cmd list * boundsClip: (R.PathSeg list) option * children: ScrollNode list
    | WrapGroup of matrix: R.Matrix3x2 * children: ScrollNode list
    | WrapFilter of filters: R.Filter list * children: ScrollNode list
    | WrapBlend of mode: R.BlendMode * children: ScrollNode list

let mutable private nextFrameId = 0L
let private allocFrameId () = System.Threading.Interlocked.Increment(&nextFrameId)

type private PatchInfo =
    { BaseFrameId: int64
      Dirty: R.Rect
      Bg: R.Color
      PatchNodes: ScrollNode list
      Fallback: Lazy<ScrollNode list> }

type ScrollableCmds =
    private
        { Nodes: ScrollNode list
          HasScrollLayers: bool
          HasImages: bool
          FrameId: int64
          Patch: PatchInfo option }

let emptyScrollableCmds : ScrollableCmds =
    { Nodes = []
      HasScrollLayers = false
      HasImages = false
      FrameId = 0L
      Patch = None }

let mutable private lastScrollable : (float * ScrollableCmds) option = None

let private stickyDelta
    (baseX: float) (baseY: float) (boxW: float) (boxH: float)
    (leftOpt: float option) (rightOpt: float option) (topOpt: float option) (bottomOpt: float option)
    (containingBlock: (float * float * float * float) option)
    (portX: float) (portY: float) (portW: float) (portH: float)
    (sx: float) (sy: float) : float * float =
    let dx =
        match leftOpt, rightOpt with
        | Some l, _ ->
            let desired = max 0.0 (portX + l - baseX + sx)
            match containingBlock with
            | Some (cbX, _, cbW, _) -> min desired (max 0.0 (cbX + cbW - baseX - boxW))
            | None -> desired
        | None, Some r ->
            let desired = min 0.0 (portX + portW - r - boxW - baseX + sx)
            match containingBlock with
            | Some (cbX, _, _, _) -> max desired (min 0.0 (cbX - baseX))
            | None -> desired
        | None, None -> 0.0
    let dy =
        match topOpt, bottomOpt with
        | Some t, _ ->
            let desired = max 0.0 (portY + t - baseY + sy)
            match containingBlock with
            | Some (_, cbY, _, cbH) -> min desired (max 0.0 (cbY + cbH - baseY - boxH))
            | None -> desired
        | None, Some b ->
            min 0.0 (portY + portH - b - boxH - baseY + sy)
        | None, None -> 0.0
    if abs dx > 0.5 || abs dy > 0.5 then (dx, dy) else (0.0, 0.0)

let private evalScrollTransform (scrollX: float) (scrollY: float) (kind: ScrollTransform) : R.Matrix3x2 =
    let sx, sy = max 0.0 scrollX, max 0.0 scrollY
    match kind with
    | FixedLayer ->
        if sx = 0.0 && sy = 0.0 then R.Matrix3x2.identity
        else R.Matrix3x2.translate sx sy
    | StickyLayer (baseX, baseY, boxW, boxH, leftOpt, rightOpt, topOpt, bottomOpt, containingBlock, portX, portY, portW, portH) ->
        let dx, dy = stickyDelta baseX baseY boxW boxH leftOpt rightOpt topOpt bottomOpt containingBlock portX portY portW portH sx sy
        if dx = 0.0 && dy = 0.0 then R.Matrix3x2.identity
        else R.Matrix3x2.translate dx dy

let private resizeToList (items: ResizeArray<'T>) : 'T list =
    let mutable acc = []
    for i = items.Count - 1 downto 0 do
        acc <- items.[i] :: acc
    acc

let private dashedDashArray = [ 10.0<R.px>; 5.0<R.px> ]
let private dottedDashArray = [ 2.0<R.px>; 3.0<R.px> ]

let inline private addListToResize (out: ResizeArray<'T>) (items: 'T list) =
    let mutable cur = items
    while not cur.IsEmpty do
        out.Add cur.Head
        cur <- cur.Tail

let rec private resolveNodes (scrollX: float) (scrollY: float) (nodes: ScrollNode list) : Rbt.Renderer.Cmd list =
    match nodes with
    | [] -> []
    | [ StaticCmds cmds ] -> cmds
    | _ ->
        let out = ResizeArray<Rbt.Renderer.Cmd>()
        let mutable cur = nodes
        while not cur.IsEmpty do
            match cur.Head with
            | StaticCmds cmds ->
                addListToResize out cmds
            | DynamicLayer (kind, children) ->
                let childCmds = resolveNodes scrollX scrollY children
                if not childCmds.IsEmpty then
                    let m = evalScrollTransform scrollX scrollY kind
                    if m = R.Matrix3x2.identity then addListToResize out childCmds
                    else out.Add(Rbt.Renderer.Cmd.Group(m, 1.0, childCmds))
            | WrapClip (path, fillRule, boundsClip, children) ->
                let childCmds = resolveNodes scrollX scrollY children
                if not childCmds.IsEmpty then
                    let clipCmd = Rbt.Renderer.Cmd.Clip(path, fillRule, childCmds)
                    match boundsClip with
                    | Some bPath -> out.Add(Rbt.Renderer.Cmd.Clip(bPath, R.NonZero, [ clipCmd ]))
                    | None -> out.Add(clipCmd)
            | WrapMask (mask, boundsClip, children) ->
                let childCmds = resolveNodes scrollX scrollY children
                if not childCmds.IsEmpty then
                    let maskCmd = Rbt.Renderer.Cmd.Mask(mask, childCmds)
                    match boundsClip with
                    | Some bPath -> out.Add(Rbt.Renderer.Cmd.Clip(bPath, R.NonZero, [ maskCmd ]))
                    | None -> out.Add(maskCmd)
            | WrapGroup (matrix, children) ->
                let childCmds = resolveNodes scrollX scrollY children
                if not childCmds.IsEmpty then
                    if matrix = R.Matrix3x2.identity then addListToResize out childCmds
                    else out.Add(Rbt.Renderer.Cmd.Group(matrix, 1.0, childCmds))
            | WrapFilter (filters, children) ->
                let childCmds = resolveNodes scrollX scrollY children
                if not childCmds.IsEmpty then
                    out.Add(Rbt.Renderer.Cmd.Filtered(filters, childCmds))
            | WrapBlend (mode, children) ->
                let childCmds = resolveNodes scrollX scrollY children
                if not childCmds.IsEmpty then
                    out.Add(Rbt.Renderer.Cmd.Blend(mode, childCmds))
            cur <- cur.Tail
        resizeToList out

/// Resolve layers without assuming the transform a composing parent will apply.
let resolveForComposition (scrollX: float) (scrollY: float) (scrollable: ScrollableCmds) : Rbt.Renderer.Cmd list =
    match scrollable.Patch with
    | Some p ->
        let prevCmds = resolveNodes scrollX scrollY p.Fallback.Value
        let patchCmds = resolveNodes scrollX scrollY p.PatchNodes
        let clearAndPatch =
            Rbt.Renderer.Cmd.Clip(
                [ R.MoveTo (R.vec2 (float p.Dirty.Pos.X) (float p.Dirty.Pos.Y))
                  R.LineTo (R.vec2 (float (p.Dirty.Pos.X + p.Dirty.Size.X)) (float p.Dirty.Pos.Y))
                  R.LineTo (R.vec2 (float (p.Dirty.Pos.X + p.Dirty.Size.X)) (float (p.Dirty.Pos.Y + p.Dirty.Size.Y)))
                  R.LineTo (R.vec2 (float p.Dirty.Pos.X) (float (p.Dirty.Pos.Y + p.Dirty.Size.Y)))
                  R.Close ],
                R.NonZero,
                Rbt.Renderer.Cmd.Clear p.Bg :: patchCmds)
        prevCmds @ [ clearAndPatch ]
    | None ->
        if not scrollable.HasScrollLayers then
            match scrollable.Nodes with
            | [] -> []
            | [ StaticCmds cmds ] -> cmds
            | nodes -> resolveNodes scrollX scrollY nodes
        else
            resolveNodes scrollX scrollY scrollable.Nodes

/// A standalone, unzoomed viewport translated by the requested scroll.
let resolveScroll (scrollX: float) (scrollY: float) (scrollable: ScrollableCmds) =
    let m = R.Matrix3x2.translate (-scrollX) (-scrollY)
    let inline prep list = if scrollable.HasImages then prepareRasterImages m list else list
    match scrollable.Patch with
    | Some p ->
        let patchCmds = resolveNodes scrollX scrollY p.PatchNodes |> prep
        let fallback = lazy (
            let clearAndPatch =
                Rbt.Renderer.Cmd.Clip(
                    [ R.MoveTo (R.vec2 (float p.Dirty.Pos.X) (float p.Dirty.Pos.Y))
                      R.LineTo (R.vec2 (float (p.Dirty.Pos.X + p.Dirty.Size.X)) (float p.Dirty.Pos.Y))
                      R.LineTo (R.vec2 (float (p.Dirty.Pos.X + p.Dirty.Size.X)) (float (p.Dirty.Pos.Y + p.Dirty.Size.Y)))
                      R.LineTo (R.vec2 (float p.Dirty.Pos.X) (float (p.Dirty.Pos.Y + p.Dirty.Size.Y)))
                      R.Close ],
                    R.NonZero,
                    Rbt.Renderer.Cmd.Clear p.Bg :: patchCmds)
            (resolveNodes scrollX scrollY p.Fallback.Value |> prep) @ [ clearAndPatch ])
        [ Rbt.Renderer.Cmd.DamagePatch(scrollable.FrameId, p.BaseFrameId, Some p.Dirty, patchCmds, fallback) ]
    | None when scrollable.FrameId > 0L ->
        let prepared = resolveForComposition scrollX scrollY scrollable |> prep
        [ Rbt.Renderer.Cmd.DamagePatch(scrollable.FrameId, 0L, None, [], lazy prepared) ]
    | None ->
        resolveForComposition scrollX scrollY scrollable |> prep

type private CmdBuffer =
    { StaticBuf: ResizeArray<Rbt.Renderer.Cmd>
      mutable Nodes: ResizeArray<ScrollNode>
      mutable HasDynamic: bool }

let private newBuffer () =
    { StaticBuf = ResizeArray<Rbt.Renderer.Cmd>()
      Nodes = null
      HasDynamic = false }

let private flushStatic (buf: CmdBuffer) =
    if buf.StaticBuf.Count > 0 then
        if isNull buf.Nodes then buf.Nodes <- ResizeArray<ScrollNode>()
        buf.Nodes.Add(StaticCmds (resizeToList buf.StaticBuf))
        buf.StaticBuf.Clear()

let private addDynamicNode (buf: CmdBuffer) (node: ScrollNode) =
    flushStatic buf
    if isNull buf.Nodes then buf.Nodes <- ResizeArray<ScrollNode>()
    buf.Nodes.Add(node)
    buf.HasDynamic <- true

let private finishBufferNodes (buf: CmdBuffer) : ScrollNode list =
    if isNull buf.Nodes then
        if buf.StaticBuf.Count = 0 then []
        else
            let cmds = resizeToList buf.StaticBuf
            buf.StaticBuf.Clear()
            [ StaticCmds cmds ]
    else
        flushStatic buf
        resizeToList buf.Nodes

let private bufferIsEmpty (buf: CmdBuffer) =
    buf.StaticBuf.Count = 0 && (isNull buf.Nodes || buf.Nodes.Count = 0)

type private CommandScope =
    | SavedState of RenderState
    | TransformGroup of R.Matrix3x2 * CmdBuffer * prevLinear: R.Matrix3x2 * prevNonAxisDepth: int
    | ScrollGroup of ScrollTransform * CmdBuffer
    | ClipGroup of path: R.PathSeg list * bounds: (float * float * float * float) option * isRect: bool * empty: bool * saved: RenderState * parent: CmdBuffer
    | MaskGroup of mask: Rbt.Renderer.Cmd list * bounds: (float * float * float * float) option * saved: RenderState * parent: CmdBuffer
    | FilterGroup of R.Filter list * CmdBuffer
    | BlendGroup of R.BlendMode * CmdBuffer

let private luminanceToAlphaPass : R.PixelPass =
    fun w h src ->
        let count = w * h
        let dst = Array.zeroCreate<uint32> count
        for i = 0 to count - 1 do
            let p = src.[i]
            let a = (p >>> 24) &&& 0xFFu
            if a <> 0u then
                // Premultiplied BGRA channels already encode color * (alpha / 255).
                let r = float ((p >>> 16) &&& 0xFFu)
                let g = float ((p >>> 8) &&& 0xFFu)
                let b = float (p &&& 0xFFu)
                let lum = uint32 (min 255 (max 0 (int (System.Math.Round(0.2126 * r + 0.7152 * g + 0.0722 * b)))))
                dst.[i] <- lum <<< 24
        dst

let private toBlendMode (mode: string) : R.BlendMode =
    match mode with
    | "normal" -> R.Normal
    | "multiply" -> R.Multiply
    | "screen" -> R.Screen
    | "overlay" -> R.Overlay
    | "darken" -> R.Darken
    | "lighten" -> R.Lighten
    | "color-dodge" -> R.ColorDodge
    | "color-burn" -> R.ColorBurn
    | "hard-light" -> R.HardLight
    | "soft-light" -> R.SoftLight
    | "difference" -> R.Difference
    | "exclusion" -> R.Exclusion
    | "hue" -> R.Hue
    | "saturation" -> R.Saturation
    | "color" -> R.ColorMode
    | "luminosity" -> R.Luminosity
    | _ ->
        match mode.Trim().ToLowerInvariant() with
        | "multiply" -> R.Multiply
        | "screen" -> R.Screen
        | "overlay" -> R.Overlay
        | "darken" -> R.Darken
        | "lighten" -> R.Lighten
        | "color-dodge" -> R.ColorDodge
        | "color-burn" -> R.ColorBurn
        | "hard-light" -> R.HardLight
        | "soft-light" -> R.SoftLight
        | "difference" -> R.Difference
        | "exclusion" -> R.Exclusion
        | "hue" -> R.Hue
        | "saturation" -> R.Saturation
        | "color" -> R.ColorMode
        | "luminosity" -> R.Luminosity
        | _ -> R.Normal

/// Page zoom is applied at composition, outside the local transform stack.
let rec private translateScrollableInner (zoom: float) (ops: DrawOp list) : ScrollableCmds =
    let mutable state = createState()
    let mutable stateShared = false
    let inline ensureWritableState () =
        if stateShared then
            state <- copyState state
            stateShared <- false
    let mutable cmds = newBuffer()
    let mutable scopes : CommandScope list = []
    let mutable currentLinear = R.Matrix3x2.identity
    let mutable nonAxisAlignedDepth = 0
    let mutable lastGlyphFace = -1
    let mutable lastGlyphWeight = -1
    let mutable lastGlyphSize = System.Double.NaN
    let mutable lastGlyphVarInfo : (float * (int -> R.PathSeg list)) option = None
    let mutable lastFontFace = -1
    let mutable lastFontData = Unchecked.defaultof<_>

    // A clip opened inside a translated sticky box belongs to that transform,
    // not beside it. Conversely a viewBox transform inside an SVG viewport
    // clip moves the contents, not the clip. Preserve opening order for both.
    let push scope =
        scopes <- scope :: scopes
        cmds <- newBuffer()
    let transform matrix =
        if matrix <> R.Matrix3x2.identity then
            match scopes with
            | TransformGroup (prior, parent, savedLinear, savedNonAxis) :: rest when bufferIsEmpty cmds ->
                let combined = R.Matrix3x2.multiply matrix prior
                scopes <- TransformGroup (combined, parent, savedLinear, savedNonAxis) :: rest
                currentLinear <- R.Matrix3x2.multiply combined savedLinear
                nonAxisAlignedDepth <- savedNonAxis + (if combined.M12 <> 0.0 || combined.M21 <> 0.0 then 1 else 0)
            | _ ->
                let savedLinear = currentLinear
                let savedNonAxis = nonAxisAlignedDepth
                currentLinear <- R.Matrix3x2.multiply matrix savedLinear
                if matrix.M12 <> 0.0 || matrix.M21 <> 0.0 then
                    nonAxisAlignedDepth <- savedNonAxis + 1
                push (TransformGroup (matrix, cmds, savedLinear, savedNonAxis))
    let rec closeTransforms () =
        match scopes with
        | TransformGroup (matrix, parent, savedLinear, savedNonAxis) :: rest ->
            if not (bufferIsEmpty cmds) then
                if cmds.HasDynamic then
                    addDynamicNode parent (WrapGroup (matrix, finishBufferNodes cmds))
                elif matrix = R.Matrix3x2.identity then
                    parent.StaticBuf.AddRange(cmds.StaticBuf)
                else
                    parent.StaticBuf.Add(Rbt.Renderer.Cmd.Group(matrix, 1.0, resizeToList cmds.StaticBuf))
            cmds <- parent
            currentLinear <- savedLinear
            nonAxisAlignedDepth <- savedNonAxis
            scopes <- rest
            closeTransforms ()
        | ScrollGroup (kind, parent) :: rest ->
            if not (bufferIsEmpty cmds) then
                addDynamicNode parent (DynamicLayer (kind, finishBufferNodes cmds))
            cmds <- parent
            scopes <- rest
            closeTransforms ()
        | _ -> ()
    let mutable hasImages = false
    let emit cmd = cmds.StaticBuf.Add(cmd)
    // An image under the current opacity: nothing at 0, an opacity filter below 1.
    let emitImage cmd =
        if state.Opacity <= 0.0 then ()
        else
            hasImages <- true
            if state.Opacity < 1.0 then emit (Rbt.Renderer.Cmd.Filtered([ R.OpacityFilter state.Opacity ], [ cmd ]))
            else emit cmd

    for op in ops do
        match op with
        | Save ->
            stateShared <- true
            scopes <- SavedState state :: scopes

        | Restore | RestoreClip | RestoreLayer ->
            closeTransforms ()
            match scopes with
            | SavedState saved :: rest ->
                state <- saved
                stateShared <- true
                scopes <- rest
            | ClipGroup (path, bounds, isRect, empty, saved, parent) :: rest ->
                if not empty && not (bufferIsEmpty cmds) then
                    let boundsClip =
                        if isRect then None
                        else
                            match bounds with
                            | Some (minX, minY, maxX, maxY) when nonAxisAlignedDepth = 0 ->
                                let bx = floor minX - 1.0
                                let by = floor minY - 1.0
                                let bw = ceil maxX + 1.0 - bx
                                let bh = ceil maxY + 1.0 - by
                                Some (rectPath bx by bw bh)
                            | _ -> None
                    if cmds.HasDynamic then
                        addDynamicNode parent (WrapClip (path, R.NonZero, boundsClip, finishBufferNodes cmds))
                    else
                        let clipCmd = Rbt.Renderer.Cmd.Clip(path, R.NonZero, resizeToList cmds.StaticBuf)
                        match boundsClip with
                        | Some bPath -> parent.StaticBuf.Add(Rbt.Renderer.Cmd.Clip(bPath, R.NonZero, [ clipCmd ]))
                        | None -> parent.StaticBuf.Add(clipCmd)
                cmds <- parent
                state <- saved
                stateShared <- true
                scopes <- rest
            | MaskGroup (mask, bounds, saved, parent) :: rest ->
                if not mask.IsEmpty && not (bufferIsEmpty cmds) then
                    let boundsClip =
                        match bounds with
                        | Some (minX, minY, maxX, maxY) when nonAxisAlignedDepth = 0 ->
                            let bx = floor minX - 1.0
                            let by = floor minY - 1.0
                            let bw = ceil maxX + 1.0 - bx
                            let bh = ceil maxY + 1.0 - by
                            Some (rectPath bx by bw bh)
                        | _ -> None
                    if cmds.HasDynamic then
                        addDynamicNode parent (WrapMask (mask, boundsClip, finishBufferNodes cmds))
                    else
                        let maskCmd = Rbt.Renderer.Cmd.Mask(mask, resizeToList cmds.StaticBuf)
                        match boundsClip with
                        | Some bPath -> parent.StaticBuf.Add(Rbt.Renderer.Cmd.Clip(bPath, R.NonZero, [ maskCmd ]))
                        | None -> parent.StaticBuf.Add(maskCmd)
                cmds <- parent
                state <- saved
                stateShared <- true
                scopes <- rest
            | FilterGroup (filters, parent) :: rest ->
                if not (bufferIsEmpty cmds) then
                    if cmds.HasDynamic then
                        addDynamicNode parent (WrapFilter (filters, finishBufferNodes cmds))
                    else
                        parent.StaticBuf.Add(Rbt.Renderer.Cmd.Filtered(filters, resizeToList cmds.StaticBuf))
                cmds <- parent
                scopes <- rest
            | BlendGroup (mode, parent) :: rest ->
                if not (bufferIsEmpty cmds) then
                    if cmds.HasDynamic then
                        addDynamicNode parent (WrapBlend (mode, finishBufferNodes cmds))
                    else
                        parent.StaticBuf.Add(Rbt.Renderer.Cmd.Blend(mode, resizeToList cmds.StaticBuf))
                cmds <- parent
                scopes <- rest
            | _ -> ()

        | Translate(tx, ty) ->
            transform (R.Matrix3x2.translate tx ty)
        | TranslateViewportFixed ->
            push (ScrollGroup (FixedLayer, cmds))
        | TranslateViewportSticky(baseX, baseY, boxW, boxH, leftOpt, rightOpt, topOpt, bottomOpt, containingBlock, portX, portY, portW, portH) ->
            push (ScrollGroup (StickyLayer (baseX, baseY, boxW, boxH, leftOpt, rightOpt, topOpt, bottomOpt, containingBlock, portX, portY, portW, portH), cmds))
        | Rotate angle ->
            transform (R.Matrix3x2.rotate (angle * System.Math.PI / 180.0))
        | Scale(sx, sy) ->
            transform (R.Matrix3x2.scale sx sy)
        | Skew(ax, ay) ->
            let tx = System.Math.Tan(ax * System.Math.PI / 180.0)
            let ty = System.Math.Tan(ay * System.Math.PI / 180.0)
            transform { M11 = 1.0; M12 = ty; M21 = tx; M22 = 1.0; DX = 0.0; DY = 0.0 }
        | ConcatMatrix(a, b, c, d, e, f) ->
            transform { M11 = a; M12 = b; M21 = c; M22 = d; DX = e; DY = f }

        | SetFillColor c ->
            ensureWritableState ()
            state.FillColor <- toColor c

        | SetStrokeColor c ->
            ensureWritableState ()
            state.StrokeColor <- toColor c

        | SetLineWidth w ->
            ensureWritableState ()
            state.LineWidth <- w

        | SetStrokeCap cap ->
            ensureWritableState ()
            state.StrokeCap <-
                match cap with
                | "round" -> R.Round
                | "square" -> R.Square
                | _ -> R.Butt

        | SetStrokeJoin join ->
            ensureWritableState ()
            state.StrokeJoin <-
                match join with
                | "round" -> R.RoundJoin
                | "bevel" -> R.Bevel
                | _ -> R.Miter

        | SetStrokeDashArray(pattern, offset) ->
            ensureWritableState ()
            state.DashArray <- pattern |> List.map (fun v -> v * 1.0<R.px>)
            state.DashOffset <- offset * 1.0<R.px>

        | SetOpacity opacity ->
            ensureWritableState ()
            state.Opacity <- state.Opacity * max 0.0 (min 1.0 opacity)

        | SaveClip(x, y, w, h) ->
            let isEmpty = w <= 0.0 || h <= 0.0
            let path = if isEmpty then [] else rectPath x y w h
            stateShared <- true
            push (ClipGroup (path, None, true, isEmpty, state, cmds))

        | SaveClipPath pathData ->
            let path, bounds = parseSvgPathWithBounds pathData
            stateShared <- true
            push (ClipGroup (path, bounds, false, bounds.IsNone, state, cmds))

        | SaveClipPathUnion paths ->
            // Mask the content once. These fills contribute only coverage; neither
            // their winding nor the target's opacity crosses between siblings.
            let mutable unionBounds : (float * float * float * float) option = None
            let mask = paths |> List.map (fun p ->
                let segs, bounds = parseSvgPathWithBounds p.PathData
                let a,b,c,d,e,f = p.Matrix
                match bounds with
                | Some (minX, minY, maxX, maxY) ->
                    let x0, y0 = a * minX + c * minY + e, b * minX + d * minY + f
                    let x1, y1 = a * maxX + c * minY + e, b * maxX + d * minY + f
                    let x2, y2 = a * maxX + c * maxY + e, b * maxX + d * maxY + f
                    let x3, y3 = a * minX + c * maxY + e, b * minX + d * maxY + f
                    let bminX = min (min x0 x1) (min x2 x3)
                    let bminY = min (min y0 y1) (min y2 y3)
                    let bmaxX = max (max x0 x1) (max x2 x3)
                    let bmaxY = max (max y0 y1) (max y2 y3)
                    unionBounds <-
                        match unionBounds with
                        | None -> Some (bminX, bminY, bmaxX, bmaxY)
                        | Some (u0, v0, u1, v1) -> Some (min u0 bminX, min v0 bminY, max u1 bmaxX, max v1 bmaxY)
                | None -> ()
                let fill = Rbt.Renderer.Cmd.FillPath(segs, R.Solid R.Color.white, toFillRule p.Rule)
                let m: R.Matrix3x2 = { M11 = a; M12 = b; M21 = c; M22 = d; DX = e; DY = f }
                if m = R.Matrix3x2.identity then fill else Rbt.Renderer.Cmd.Group(m, 1., [fill]))
            stateShared <- true
            push (MaskGroup (mask, unionBounds, state, cmds))

        | SaveMask maskOps ->
            let maskCmds = translateScrollableInner zoom maskOps |> resolveForComposition 0.0 0.0
            stateShared <- true
            push (MaskGroup (maskCmds, None, state, cmds))

        | SaveMaskLuminance maskOps ->
            let innerCmds = translateScrollableInner zoom maskOps |> resolveForComposition 0.0 0.0
            let maskCmds =
                if innerCmds.IsEmpty then []
                else [ Rbt.Renderer.Cmd.Filtered([ R.Custom luminanceToAlphaPass ], innerCmds) ]
            stateShared <- true
            push (MaskGroup (maskCmds, None, state, cmds))

        | DrawOp.FillRect(x, y, w, h) ->
            let color = applyOpacity state.Opacity state.FillColor
            emit (Rbt.Renderer.Cmd.FillRect(R.rect x y w h, color))

        | DrawOp.StrokeRect(x, y, w, h) ->
            emit (Rbt.Renderer.Cmd.StrokeRect(R.rect x y w h, applyOpacity state.Opacity state.StrokeColor, state.LineWidth * 1.0<R.px>))

        | FillRoundRect(x, y, w, h, radius) ->
            let color = applyOpacity state.Opacity state.FillColor
            emit (Rbt.Renderer.Cmd.FillRoundedRect(R.rect x y w h, radius * 1.0<R.px>, color))

        | FillRoundRectPerCorner(x, y, w, h, tl, tr, br, bl) ->
            let color = applyOpacity state.Opacity state.FillColor
            emit (Rbt.Renderer.Cmd.FillRoundedRect4(R.rect x y w h, tl * 1.0<R.px>, tr * 1.0<R.px>, br * 1.0<R.px>, bl * 1.0<R.px>, color))

        | StrokeRoundRect(x, y, w, h, radius) ->
            emit (Rbt.Renderer.Cmd.StrokeRoundedRect(R.rect x y w h, radius * 1.0<R.px>, makeStrokeStyle state))

        | DrawLine(x1, y1, x2, y2, lineStyle) ->
            let color = applyOpacity state.Opacity state.StrokeColor
            match lineStyle with
            | DrawOp.Solid ->
                emit (Rbt.Renderer.Cmd.Line(R.vec2 x1 y1, R.vec2 x2 y2, color, state.LineWidth * 1.0<R.px>))
            | DrawOp.Dashed ->
                let style : R.StrokeStyle =
                    { Width = state.LineWidth * 1.0<R.px>
                      Cap = state.StrokeCap
                      Join = state.StrokeJoin
                      Paint = R.Solid color
                      DashArray = dashedDashArray
                      DashOffset = state.DashOffset
                      MiterLimit = 10.0 }
                emit (Rbt.Renderer.Cmd.StrokePath([R.MoveTo(R.vec2 x1 y1); R.LineTo(R.vec2 x2 y2)], style))
            | DrawOp.Dotted ->
                let style : R.StrokeStyle =
                    { Width = state.LineWidth * 1.0<R.px>
                      Cap = state.StrokeCap
                      Join = state.StrokeJoin
                      Paint = R.Solid color
                      DashArray = dottedDashArray
                      DashOffset = state.DashOffset
                      MiterLimit = 10.0 }
                emit (Rbt.Renderer.Cmd.StrokePath([R.MoveTo(R.vec2 x1 y1); R.LineTo(R.vec2 x2 y2)], style))
            | DrawOp.Double ->
                let gap = state.LineWidth
                emit (Rbt.Renderer.Cmd.Line(R.vec2 x1 y1, R.vec2 x2 y2, color, state.LineWidth * 1.0<R.px>))
                if abs (y2 - y1) < 0.1 then
                    emit (Rbt.Renderer.Cmd.Line(R.vec2 x1 (y1 + gap), R.vec2 x2 (y2 + gap), color, state.LineWidth * 1.0<R.px>))
                else
                    emit (Rbt.Renderer.Cmd.Line(R.vec2 (x1 + gap) y1, R.vec2 (x2 + gap) y2, color, state.LineWidth * 1.0<R.px>))
            | DrawOp.Wavy ->
                let style = makeStrokeStyle state
                let segs = [
                    yield R.MoveTo(R.vec2 x1 y1)
                    let mutable xPos = x1
                    let amplitude = 2.0
                    let wavelength = 6.0
                    let mutable up = true
                    while xPos < x2 do
                        let nextX = min (xPos + wavelength / 2.0) x2
                        let yOff = if up then -amplitude else amplitude
                        yield R.QuadTo(R.vec2 (xPos + wavelength / 4.0) (y1 + yOff), R.vec2 nextX y1)
                        xPos <- nextX
                        up <- not up ]
                emit (Rbt.Renderer.Cmd.StrokePath(segs, style))

        | DrawOp.FillCircle(x, y, radius) ->
            let color = applyOpacity state.Opacity state.FillColor
            emit (Rbt.Renderer.Cmd.FillCircle(R.vec2 x y, radius * 1.0<R.px>, color))

        | StrokeCircle(x, y, radius) ->
            let segs = Rbt.Renderer.Raster.ellipsePath x y radius radius
            emit (Rbt.Renderer.Cmd.StrokePath(segs, makeStrokeStyle state))

        | FillEllipse(cx, cy, rx, ry) ->
            let color = applyOpacity state.Opacity state.FillColor
            let segs = Rbt.Renderer.Raster.ellipsePath cx cy rx ry
            emit (Rbt.Renderer.Cmd.FillPath(segs, R.Solid color, R.EvenOdd))

        | StrokeEllipse(cx, cy, rx, ry) ->
            let segs = Rbt.Renderer.Raster.ellipsePath cx cy rx ry
            emit (Rbt.Renderer.Cmd.StrokePath(segs, makeStrokeStyle state))

        | FillPolygon points ->
            let color = applyOpacity state.Opacity state.FillColor
            let segs = pointsToPath points true
            emit (Rbt.Renderer.Cmd.FillPath(segs, R.Solid color, R.NonZero))

        | StrokePolygon points ->
            let segs = pointsToPath points true
            emit (Rbt.Renderer.Cmd.StrokePath(segs, makeStrokeStyle state))

        | StrokePolyline points ->
            let segs = pointsToPath points false
            emit (Rbt.Renderer.Cmd.StrokePath(segs, makeStrokeStyle state))

        | DrawOp.FillPath(pathData, fillRule) ->
            let color = applyOpacity state.Opacity state.FillColor
            let segs = parseSvgPath pathData
            emit (Rbt.Renderer.Cmd.FillPath(segs, R.Solid color, toFillRule fillRule))

        | FillPathWithLinearGradient(pathData, fillRule, x1, y1, x2, y2, stops, repeating) ->
            let segs = parseSvgPath pathData
            let spread = if repeating then R.Repeat else R.Pad
            let paint = R.LinearGradient(R.vec2 x1 y1, R.vec2 x2 y2, toGradientStops state.Opacity stops, spread)
            emit (Rbt.Renderer.Cmd.FillPath(segs, paint, toFillRule fillRule))

        | FillPathWithRadialGradient(pathData, fillRule, cx, cy, r, fx, fy, stops, repeating) ->
            let segs = parseSvgPath pathData
            let spread = if repeating then R.Repeat else R.Pad
            let paint = R.FocalRadialGradient(R.vec2 cx cy, r * 1.0<R.px>, R.vec2 fx fy, toGradientStops state.Opacity stops, spread)
            emit (Rbt.Renderer.Cmd.FillPath(segs, paint, toFillRule fillRule))

        | FillPathWithConicGradient(pathData, fillRule, fromAngle, cx, cy, stops, repeating) ->
            let segs = parseSvgPath pathData
            let startAngle = (fromAngle - 90.0) * System.Math.PI / 180.0
            let spread = if repeating then R.Repeat else R.Pad
            let paint = R.ConicGradient(R.vec2 cx cy, startAngle, toGradientStops state.Opacity stops, spread)
            emit (Rbt.Renderer.Cmd.FillPath(segs, paint, toFillRule fillRule))

        | DrawOp.StrokePath pathData ->
            let segs = parseSvgPath pathData
            emit (Rbt.Renderer.Cmd.StrokePath(segs, makeStrokeStyle state))

        // Text the engine did not shape (no fonts): the default face. The engine emits glyph runs
        // by face handle whenever it has fonts (Browser.Fonts).
        | FillText(text, x, y) ->
            let color = applyOpacity state.Opacity state.FillColor
            let runs = Rbt.Renderer.Text.layout (getFont()) state.FontSize text
            emit (Rbt.Renderer.Cmd.DrawGlyphs(R.vec2 x y, runs, R.Solid color))

        | DrawOp.DrawGlyphs(glyphIds, positions, face, fontSize, weight, _italic, _fallback) ->
          let color = applyOpacity state.Opacity state.FillColor
          let m = currentLinear
          let varInfo =
              if face = lastGlyphFace && weight = lastGlyphWeight && fontSize = lastGlyphSize then
                  lastGlyphVarInfo
              else
                  let info = Browser.FontCache.tryInstanceInfo face weight fontSize
                  lastGlyphFace <- face
                  lastGlyphWeight <- weight
                  lastGlyphSize <- fontSize
                  lastGlyphVarInfo <- info
                  info
          // Blit moves a cached bitmap's origin but never scales its pixels.
          if zoom <> 1.0 || not (tryEmitCachedVariableGlyphsWithInfo face weight fontSize varInfo glyphIds positions color m emit) then
            match instanceGlyphPathWithInfo varInfo fontSize glyphIds positions with
            | Some path -> emit (Rbt.Renderer.Cmd.FillPath(path, R.Solid color, R.NonZero))
            | None ->
              let font =
                  if face = lastFontFace then
                      lastFontData
                  else
                      let f = Browser.FontCache.fontData face |> Option.defaultWith getFont
                      lastFontFace <- face
                      lastFontData <- f
                      f
              // Snap glyph baselines to the device pixel row under 1:1 axis-aligned transforms so
              // horizontal strokes (e.g. bold cap crossbars) do not split across fractional scanlines.
              let snapY =
                  fontSize >= 4.0 && fontSize <= 48.0
                  && m.M11 = 1.0 && m.M12 = 0.0 && m.M21 = 0.0 && m.M22 = 1.0
              let glyphs = Array.zeroCreate<Rbt.Renderer.Text.PositionedGlyph> glyphIds.Length
              for i = 0 to glyphIds.Length - 1 do
                  let (gx, gy) = positions.[i]
                  let y = if snapY then System.Math.Round(gy + m.DY, System.MidpointRounding.AwayFromZero) - m.DY else gy
                  glyphs.[i] <-
                      { Rbt.Renderer.Text.GlyphId = int glyphIds.[i]
                        Rbt.Renderer.Text.X = gx
                        Rbt.Renderer.Text.Y = y
                        Rbt.Renderer.Text.XAdv = 0.0 }
              let run : Rbt.Renderer.Text.GlyphRun = {
                  Font = font
                  FontSize = fontSize
                  Glyphs = glyphs
                  Direction = Rbt.Shaper.Shaper.LeftToRight
              }
              emit (Rbt.Renderer.Cmd.DrawGlyphs(R.vec2 0.0 0.0, [run], R.Solid color))

        | SetFont(families, size, weight, italic) ->
            ensureWritableState ()
            state.FontFamilies <- families
            state.FontSize <- size
            state.FontWeight <- weight
            state.FontItalic <- italic

        // Images take the current opacity like every colour does: an <img> inside an opacity: 0
        // element (GitHub's hero before its fade-in) was drawn at full strength.
        | DrawOp.DrawImage(x, y, w, h, fb) ->
            let srcRect = R.rect 0.0 0.0 (float fb.W) (float fb.H)
            let dstRect = R.rect x y w h
            emitImage (Rbt.Renderer.Cmd.DrawImage(Browser.ImageHandles.framebufferOf fb, srcRect, dstRect, true))

        | DrawOp.DrawImageNearest(x, y, w, h, fb) ->
            let srcRect = R.rect 0.0 0.0 (float fb.W) (float fb.H)
            let dstRect = R.rect x y w h
            emitImage (Rbt.Renderer.Cmd.DrawImage(Browser.ImageHandles.framebufferOf fb, srcRect, dstRect, false))

        | DrawOp.DrawImageRegion(dx, dy, dw, dh, sx, sy, sw, sh, fb) ->
            let srcRect = R.rect sx sy sw sh
            let dstRect = R.rect dx dy dw dh
            emitImage (Rbt.Renderer.Cmd.DrawImage(Browser.ImageHandles.framebufferOf fb, srcRect, dstRect, true))

        // A sharp, unshifted inset shadow (inset 0 0 0 Npx) is an even-odd ring; shifted or
        // blurred inset shadows blur the inverted inner frame clipped to the outer padding box.
        | DrawBoxShadow(x, y, w, h, offsetX, offsetY, blur, spread, color, true, radius) ->
            let c = applyOpacity state.Opacity (toColor color)
            let clampR (r: float) (bw: float) (bh: float) = max 0.0 (min r (min bw bh / 2.0))
            let r = radius |> Option.defaultValue 0.0
            let outer = gradientFillPath x y w h (Some (clampR r w h))
            let iw, ih = w - 2.0 * spread, h - 2.0 * spread
            if iw <= 0.0 || ih <= 0.0 then
                emit (Rbt.Renderer.Cmd.FillPath(outer, R.Solid c, R.NonZero))
            elif blur <= 0.0 && offsetX = 0.0 && offsetY = 0.0 && spread > 0.0 then
                let ring = outer @ gradientFillPath (x + spread) (y + spread) iw ih (Some (clampR (max 0.0 (r - spread)) iw ih))
                emit (Rbt.Renderer.Cmd.FillPath(ring, R.Solid c, R.EvenOdd))
            elif blur <= 0.0 && r <= 0.01 then
                let ix0 = max x (min (x + w) (x + spread + offsetX))
                let ix1 = max ix0 (min (x + w) (x + spread + offsetX + iw))
                let iy0 = max y (min (y + h) (y + spread + offsetY))
                let iy1 = max iy0 (min (y + h) (y + spread + offsetY + ih))
                let mh = iy1 - iy0
                if iy0 > y + 0.001 then
                    emit (Rbt.Renderer.Cmd.FillRect(R.rect x y w (iy0 - y), c))
                if y + h > iy1 + 0.001 then
                    emit (Rbt.Renderer.Cmd.FillRect(R.rect x iy1 w (y + h - iy1), c))
                if mh > 0.001 && ix0 > x + 0.001 then
                    emit (Rbt.Renderer.Cmd.FillRect(R.rect x iy0 (ix0 - x) mh, c))
                if mh > 0.001 && x + w > ix1 + 0.001 then
                    emit (Rbt.Renderer.Cmd.FillRect(R.rect ix1 iy0 (x + w - ix1) mh, c))
            elif blur <= 0.0 then
                let inner = gradientFillPath (x + spread + offsetX) (y + spread + offsetY) iw ih (Some (clampR (max 0.0 (r - spread)) iw ih))
                let pad = abs offsetX + abs offsetY + abs spread + 4.0
                let big = rectPath (x - pad) (y - pad) (w + 2.0 * pad) (h + 2.0 * pad)
                emit (Rbt.Renderer.Cmd.Clip(outer, R.NonZero, [ Rbt.Renderer.Cmd.FillPath(big @ inner, R.Solid c, R.EvenOdd) ]))
            elif w > 0.0 && h > 0.0 then
                let rBlur = max 1 (int (System.Math.Round(blur * 0.5)))
                let pad = max 4 (int (ceil (abs offsetX + abs offsetY + float rBlur * 3.0 + abs spread + 4.0)))
                let bw = max 1 (int (ceil w))
                let bh = max 1 (int (ceil h))
                let sw = bw + 2 * pad
                let sh = bh + 2 * pad
                let inner = gradientFillPath (float pad + spread + offsetX) (float pad + spread + offsetY) iw ih (Some (clampR (max 0.0 (r - spread)) iw ih))
                let frame = rectPath 0.0 0.0 (float sw) (float sh) @ inner
                let backend = Rbt.Renderer.Raster.create ()
                backend.Init sw sh
                backend.Submit
                    [ Rbt.Renderer.Cmd.Clear (R.Color.rgba 0uy 0uy 0uy 0uy)
                      Rbt.Renderer.Cmd.Filtered([ R.Blur rBlur ], [ Rbt.Renderer.Cmd.FillPath(frame, R.Solid c, R.EvenOdd) ]) ]
                let shadowFb = backend.Finish()
                emit (Rbt.Renderer.Cmd.Clip(outer, R.NonZero, [
                    Rbt.Renderer.Cmd.DrawImage(shadowFb, R.rect (float pad) (float pad) w h, R.rect x y w h, false)
                ]))

        | DrawBoxShadow(x, y, w, h, offsetX, offsetY, blur, spread, color, inset, radius) ->
            let c = applyOpacity state.Opacity (toColor color)
            let cr = radius |> Option.map (fun r -> r * 1.0<R.px>)
            // CSS blur-radius is 2*sigma; Raster/GL 3-pass boxBlur has sigma ~ r + 0.5.
            let rBlur = if blur <= 0.0 then 0 else max 1 (int (blur * 0.5))
            let shadowCmd = Rbt.Renderer.Cmd.BoxShadow(R.rect x y w h, offsetX, offsetY, rBlur, spread * 1.0<R.px>, c, inset, cr)
            if not inset && w > 0.0 && h > 0.0 then
                let clampR (r: float) (bw: float) (bh: float) = max 0.0 (min r (min bw bh / 2.0))
                let pad = abs offsetX + abs offsetY + float rBlur * 3.0 + max 0.0 spread + 8.0
                let outer = rectPath (x - pad) (y - pad) (w + 2.0 * pad) (h + 2.0 * pad)
                let inner = gradientFillPath x y w h (radius |> Option.map (fun r -> clampR r w h))
                emit (Rbt.Renderer.Cmd.Clip(outer @ inner, R.EvenOdd, [ shadowCmd ]))
            else
                emit shadowCmd

        | DrawTextShadow(text, x, y, offsetX, offsetY, blur, color) ->
            let font = getFont()
            let c = applyOpacity state.Opacity (toColor color)
            let runs = Rbt.Renderer.Text.layout font state.FontSize text
            emit (Rbt.Renderer.Cmd.Filtered(
                [R.DropShadow(offsetX, offsetY, int blur, c)],
                [Rbt.Renderer.Cmd.DrawGlyphs(R.vec2 x y, runs, R.Solid c)]))

        | DrawTextShadowGlyphs(glyphIds, positions, face, fontSize, weight, _italic, offsetX, offsetY, blur, color) ->
          let varInfo =
              if face = lastGlyphFace && weight = lastGlyphWeight && fontSize = lastGlyphSize then
                  lastGlyphVarInfo
              else
                  let info = Browser.FontCache.tryInstanceInfo face weight fontSize
                  lastGlyphFace <- face
                  lastGlyphWeight <- weight
                  lastGlyphSize <- fontSize
                  lastGlyphVarInfo <- info
                  info
          match instanceGlyphPathWithInfo varInfo fontSize glyphIds positions with
          | Some path ->
            let c = applyOpacity state.Opacity (toColor color)
            emit (Rbt.Renderer.Cmd.Filtered(
                [R.DropShadow(offsetX, offsetY, int blur, c)],
                [Rbt.Renderer.Cmd.FillPath(path, R.Solid c, R.NonZero)]))
          | None ->
            // The glyph ids are the face's: drawn with it (it used to be the default face).
            let font =
                if face = lastFontFace then lastFontData
                else
                    let f = Browser.FontCache.fontData face |> Option.defaultWith getFont
                    lastFontFace <- face
                    lastFontData <- f
                    f
            let c = applyOpacity state.Opacity (toColor color)
            let glyphs =
                [| for i in 0 .. glyphIds.Length - 1 do
                    let (gx, gy) = positions.[i]
                    yield { Rbt.Renderer.Text.GlyphId = int glyphIds.[i]
                            Rbt.Renderer.Text.X = gx; Rbt.Renderer.Text.Y = gy; Rbt.Renderer.Text.XAdv = 0.0 } |]
            let run : Rbt.Renderer.Text.GlyphRun = {
                Font = font
                FontSize = fontSize
                Glyphs = glyphs
                Direction = Rbt.Shaper.Shaper.LeftToRight
            }
            emit (Rbt.Renderer.Cmd.Filtered(
                [R.DropShadow(offsetX, offsetY, int blur, c)],
                [Rbt.Renderer.Cmd.DrawGlyphs(R.vec2 0.0 0.0, [run], R.Solid c)]))

        | FillLinearGradient(x, y, w, h, angle, stops, radius, repeating) ->
            let (p0, p1) = linearGradientEndpoints x y w h angle
            let spread = if repeating then R.Repeat else R.Pad
            let paint = R.LinearGradient(p0, p1, toGradientStops state.Opacity stops, spread)
            emit (Rbt.Renderer.Cmd.FillPath(gradientFillPath x y w h radius, paint, R.NonZero))

        | FillRadialGradient(x, y, w, h, cx, cy, rx, ry, stops, radius, repeating) ->
            let spread = if repeating then R.Repeat else R.Pad
            let clipPath = gradientFillPath x y w h radius
            if rx > 0.0 && ry > 0.0 && abs (rx - ry) >= 0.01 && w > 0.0 && h > 0.0 then
                let gw = min 256 (max 2 (int (ceil w)))
                let gh = min 256 (max 2 (int (ceil h)))
                let gStops = toGradientStops state.Opacity stops |> List.sortBy (fun s -> s.Offset) |> List.toArray
                let pixels = System.GC.AllocateUninitializedArray<uint32>(gw * gh)
                let invRx = 1.0 / rx
                let invRy = 1.0 / ry
                let sampleEll (t: float) =
                    let t = if repeating then t - floor t else max 0.0 (min 1.0 t)
                    if gStops.Length = 0 then 0u
                    elif gStops.Length = 1 || t <= gStops.[0].Offset then R.Pixel.fromColorPremul gStops.[0].StopColor
                    elif t >= gStops.[gStops.Length - 1].Offset then R.Pixel.fromColorPremul gStops.[gStops.Length - 1].StopColor
                    else
                        let mutable idx = 0
                        while idx + 1 < gStops.Length - 1 && t > gStops.[idx + 1].Offset do idx <- idx + 1
                        let a = gStops.[idx]
                        let b = gStops.[idx + 1]
                        let f = if b.Offset = a.Offset then 0.0 else (t - a.Offset) / (b.Offset - a.Offset)
                        let a0 = float a.StopColor.A / 255.0
                        let a1 = float b.StopColor.A / 255.0
                        let alpha = a0 + (a1 - a0) * f
                        let pr = (float a.StopColor.R * a0) + (float b.StopColor.R * a1 - float a.StopColor.R * a0) * f
                        let pg = (float a.StopColor.G * a0) + (float b.StopColor.G * a1 - float a.StopColor.G * a0) * f
                        let pb = (float a.StopColor.B * a0) + (float b.StopColor.B * a1 - float a.StopColor.B * a0) * f
                        R.Pixel.pack (byte (max 0.0 (min 255.0 (round pb)))) (byte (max 0.0 (min 255.0 (round pg)))) (byte (max 0.0 (min 255.0 (round pr)))) (byte (max 0.0 (min 255.0 (round (alpha * 255.0)))))
                for py = 0 to gh - 1 do
                    let gy = (y + (float py + 0.5) / float gh * h - cy) * invRy
                    let row = py * gw
                    for px = 0 to gw - 1 do
                        let gx = (x + (float px + 0.5) / float gw * w - cx) * invRx
                        pixels.[row + px] <- sampleEll (sqrt (gx * gx + gy * gy))
                let gradFb = R.Framebuffer.ofArray pixels gw gh
                hasImages <- true
                emit (Rbt.Renderer.Cmd.Clip(clipPath, R.NonZero, [
                    Rbt.Renderer.Cmd.DrawImage(gradFb, R.rect 0.0 0.0 (float gw) (float gh), R.rect x y w h, true)
                ]))
            else
                let paint = R.RadialGradient(R.vec2 cx cy, (max 0.0 rx) * 1.0<R.px>, toGradientStops state.Opacity stops, spread)
                emit (Rbt.Renderer.Cmd.FillPath(clipPath, paint, R.NonZero))

        | FillConicGradient(x, y, w, h, fromAngle, atXPct, atYPct, stops, radius, _repeating) ->
            let cx = x + w * (atXPct / 100.0)
            let cy = y + h * (atYPct / 100.0)
            let startAngle = (fromAngle - 90.0) * System.Math.PI / 180.0
            let paint = R.ConicGradient(R.vec2 cx cy, startAngle, toGradientStops state.Opacity stops, R.Pad)
            emit (Rbt.Renderer.Cmd.FillPath(gradientFillPath x y w h radius, paint, R.NonZero))

        | SaveLayerWithFilters(_x, _y, _w, _h, filters) ->
            push (FilterGroup (List.map toFilter filters, cmds))

        | ApplyBackdropFilter(x, y, w, h, radius, filters) ->
            emit (Rbt.Renderer.Cmd.BackdropFilter(gradientFillPath x y w h radius, R.NonZero, List.map toFilter filters, []))

        | SaveLayerWithBlur blurRadius ->
            push (FilterGroup ([ R.Blur (int blurRadius) ], cmds))

        | SaveBlendMode mode ->
            push (BlendGroup (toBlendMode mode, cmds))

        | FillPathWithPattern(pathData, fillRule, patternOps, patternWidth, patternHeight) ->
            let segs = parseSvgPath pathData
            let patternCmds = translateScrollableInner zoom patternOps |> resolveForComposition 0.0 0.0
            let backend = Rbt.Renderer.Raster.create()
            let pw = max 1 (int (System.Math.Round patternWidth))
            let ph = max 1 (int (System.Math.Round patternHeight))
            backend.Init pw ph
            backend.Submit (Rbt.Renderer.Cmd.Clear (R.Color.rgba 0uy 0uy 0uy 0uy) :: patternCmds)
            let patternFb = backend.Finish()
            let sx = if float pw > 0.0 then patternWidth / float pw else 1.0
            let sy = if float ph > 0.0 then patternHeight / float ph else 1.0
            let patMatrix =
                if abs (sx - 1.0) > 1e-4 || abs (sy - 1.0) > 1e-4 then R.Matrix3x2.scale sx sy
                else R.Matrix3x2.identity
            let paint = R.TilingPaint(patternFb, patMatrix, R.Repeat, R.Repeat)
            emit (Rbt.Renderer.Cmd.FillPath(segs, paint, toFillRule fillRule))

    closeTransforms ()

    let nodes = finishBufferNodes cmds
    { Nodes = nodes; HasScrollLayers = cmds.HasDynamic; HasImages = hasImages; FrameId = 0L; Patch = None }

and translateScrollable (zoom: float) (ops: DrawOp list) : ScrollableCmds =
    match ops with
    | [ DrawOp.DamagePatch(x, y, w, h, bg, patchOps) ] ->
        let fid = allocFrameId ()
        let patchRes = translateScrollableInner zoom patchOps
        let dirty = R.rect x y w h
        let bgCol = toColor bg
        let patchInfo, prevHasImages =
            match lastScrollable with
            | Some (prevZoom, prev) when prevZoom = zoom && prev.FrameId > 0L ->
                let fallbackNodes =
                    match prev.Patch with
                    | Some pp ->
                        lazy (
                            let prevFull = pp.Fallback.Value
                            let prevPatch = resolveNodes 0.0 0.0 pp.PatchNodes
                            let cp =
                                Rbt.Renderer.Cmd.Clip(
                                    [ R.MoveTo (R.vec2 (float pp.Dirty.Pos.X) (float pp.Dirty.Pos.Y))
                                      R.LineTo (R.vec2 (float (pp.Dirty.Pos.X + pp.Dirty.Size.X)) (float pp.Dirty.Pos.Y))
                                      R.LineTo (R.vec2 (float (pp.Dirty.Pos.X + pp.Dirty.Size.X)) (float (pp.Dirty.Pos.Y + pp.Dirty.Size.Y)))
                                      R.LineTo (R.vec2 (float pp.Dirty.Pos.X) (float (pp.Dirty.Pos.Y + pp.Dirty.Size.Y)))
                                      R.Close ],
                                    R.NonZero,
                                    Rbt.Renderer.Cmd.Clear pp.Bg :: prevPatch)
                            prevFull @ [ StaticCmds [ cp ] ])
                    | None -> lazy prev.Nodes
                { BaseFrameId = prev.FrameId
                  Dirty = dirty
                  Bg = bgCol
                  PatchNodes = patchRes.Nodes
                  Fallback = fallbackNodes }, prev.HasImages
            | _ ->
                { BaseFrameId = 0L
                  Dirty = dirty
                  Bg = bgCol
                  PatchNodes = patchRes.Nodes
                  Fallback = lazy [] }, false
        let res = { Nodes = patchRes.Nodes; HasScrollLayers = patchRes.HasScrollLayers; HasImages = patchRes.HasImages || prevHasImages; FrameId = fid; Patch = Some patchInfo }
        lastScrollable <- Some (zoom, res)
        res
    | _ ->
        let fid = allocFrameId ()
        let inner = translateScrollableInner zoom ops
        let res = { inner with FrameId = fid; Patch = None }
        lastScrollable <- Some (zoom, res)
        res

and translateAt (scrollX: float) (scrollY: float) (ops: DrawOp list) : Rbt.Renderer.Cmd list =
    translateScrollableInner 1.0 ops |> resolveForComposition scrollX scrollY

and translate (ops: DrawOp list) : Rbt.Renderer.Cmd list =
    translateAt 0.0 0.0 ops

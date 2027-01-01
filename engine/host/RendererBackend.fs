/// Execute DrawOps by translating to Rbt.Renderer.Cmd lists
/// This replaces SkiaBackend for rendering via the custom renderer
module Browser.RendererBackend

open System.Collections.Concurrent
open System.Runtime.CompilerServices
open Browser.DrawOp

// Module abbreviation to avoid name conflicts with DrawOp's Color, FillRule, Filter, etc.
module R = Rbt.Renderer.Types

let private getReducedImage (srcFb: R.Framebuffer) (srcRect: R.Rect) (dstRect: R.Rect) (transform: R.Matrix3x2) : R.Framebuffer * R.Rect * R.Rect * bool =
    Rbt.Renderer.Raster.getReducedImageCached srcFb srcRect dstRect transform

// Prepare visible raster images after culling: defer expensive ImageReduction
// downscaling until offscreen images are culled away.
let rec private prepareRasterCmd (m: R.Matrix3x2) (cmd: Rbt.Renderer.Cmd) : Rbt.Renderer.Cmd =
    match cmd with
    | Rbt.Renderer.Cmd.DrawImage(src, region, dst, true) ->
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
    let mutable cur = commands
    let mutable buf : ResizeArray<Rbt.Renderer.Cmd> = null
    while not cur.IsEmpty do
        let head = cur.Head
        let head' = prepareRasterCmd m head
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

let private pathCache = System.Collections.Generic.Dictionary<string, R.PathSeg list * (float * float * float * float) option voption>()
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
    | true, (segs, ValueSome bounds) -> (segs, bounds)
    | true, (segs, ValueNone) ->
        let bounds = computePathBounds segs
        pathCache.[data] <- (segs, ValueSome bounds)
        (segs, bounds)
    | _ ->
        if pathCache.Count >= pathCacheMaxEntries then
            pathCache.Clear()
        let segs = Rbt.Renderer.SvgPath.parse data
        let bounds = computePathBounds segs
        pathCache.[data] <- (segs, ValueSome bounds)
        (segs, bounds)

let private parseSvgPath (data: string) : R.PathSeg list =
    match pathCache.TryGetValue(data) with
    | true, (segs, _) -> segs
    | _ ->
        if pathCache.Count >= pathCacheMaxEntries then
            pathCache.Clear()
        let segs = Rbt.Renderer.SvgPath.parse data
        pathCache.[data] <- (segs, ValueNone)
        segs

let private tryConstantStopColor (stops: R.GradientStop list) : R.Color voption =
    match stops with
    | [] -> ValueNone
    | first :: rest ->
        let c = first.StopColor
        let mutable same = true
        let mutable cur = rest
        while same && not cur.IsEmpty do
            if cur.Head.StopColor <> c then same <- false
            cur <- cur.Tail
        if same then ValueSome c else ValueNone

let private extractMaskBounds (maskCmds: Rbt.Renderer.Cmd list) : (float * float * float * float) option =
    let mutable hasBounds = false
    let mutable ok = not maskCmds.IsEmpty
    let mutable minX = System.Double.PositiveInfinity
    let mutable minY = System.Double.PositiveInfinity
    let mutable maxX = System.Double.NegativeInfinity
    let mutable maxY = System.Double.NegativeInfinity
    let unionRect x y w h =
        let x1 = x + w
        let y1 = y + h
        let lx = min x x1
        let rx = max x x1
        let ty = min y y1
        let by = max y y1
        if not hasBounds then
            hasBounds <- true
            minX <- lx; maxX <- rx
            minY <- ty; maxY <- by
        else
            if lx < minX then minX <- lx
            if rx > maxX then maxX <- rx
            if ty < minY then minY <- ty
            if by > maxY then maxY <- by
    let unionBox (m: R.Matrix3x2) (b0: float) (b1: float) (b2: float) (b3: float) =
        if m = R.Matrix3x2.identity then
            unionRect b0 b1 (b2 - b0) (b3 - b1)
        else
            let x0 = m.M11 * b0 + m.M21 * b1 + m.DX
            let y0 = m.M12 * b0 + m.M22 * b1 + m.DY
            let x1 = m.M11 * b2 + m.M21 * b1 + m.DX
            let y1 = m.M12 * b2 + m.M22 * b1 + m.DY
            let x2 = m.M11 * b2 + m.M21 * b3 + m.DX
            let y2 = m.M12 * b2 + m.M22 * b3 + m.DY
            let x3 = m.M11 * b0 + m.M21 * b3 + m.DX
            let y3 = m.M12 * b0 + m.M22 * b3 + m.DY
            let lx = min (min x0 x1) (min x2 x3)
            let rx = max (max x0 x1) (max x2 x3)
            let ty = min (min y0 y1) (min y2 y3)
            let by = max (max y0 y1) (max y2 y3)
            unionRect lx ty (rx - lx) (by - ty)
    let rec walk (m: R.Matrix3x2) (cmds: Rbt.Renderer.Cmd list) =
        for cmd in cmds do
            if ok then
                match cmd with
                | Rbt.Renderer.Cmd.FillRect(r, _) ->
                    let x = float r.Pos.X
                    let y = float r.Pos.Y
                    let w = float r.Size.X
                    let h = float r.Size.Y
                    unionBox m x y (x + w) (y + h)
                | Rbt.Renderer.Cmd.FillRoundedRect(r, _, _) ->
                    let x = float r.Pos.X
                    let y = float r.Pos.Y
                    let w = float r.Size.X
                    let h = float r.Size.Y
                    unionBox m x y (x + w) (y + h)
                | Rbt.Renderer.Cmd.FillPath(segs, _, _) ->
                    match computePathBounds segs with
                    | Some (b0, b1, b2, b3) -> unionBox m b0 b1 b2 b3
                    | None -> ()
                | Rbt.Renderer.Cmd.DrawImage(_, _, dst, _) ->
                    let x = float dst.Pos.X
                    let y = float dst.Pos.Y
                    let w = float dst.Size.X
                    let h = float dst.Size.Y
                    unionBox m x y (x + w) (y + h)
                | Rbt.Renderer.Cmd.Group(gm, _, children) ->
                    walk (R.Matrix3x2.multiply gm m) children
                | Rbt.Renderer.Cmd.Clip(_, _, children) ->
                    walk m children
                | _ -> ok <- false
    walk R.Matrix3x2.identity maskCmds
    if ok && hasBounds && System.Double.IsFinite minX && System.Double.IsFinite minY
       && System.Double.IsFinite maxX && System.Double.IsFinite maxY
       && maxX > minX && maxY > minY then
        Some (minX, minY, maxX, maxY)
    else None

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
          Patch: PatchInfo option
          mutable PreparedNodes: ScrollNode list option }

let emptyScrollableCmds : ScrollableCmds =
    { Nodes = []
      HasScrollLayers = false
      HasImages = false
      FrameId = 0L
      Patch = None
      PreparedNodes = None }

let scrollableStats (s: ScrollableCmds) : int * bool * bool =
    s.Nodes.Length, s.HasImages, s.HasScrollLayers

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
let private zeroVec2 = R.vec2 0.0 0.0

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
            | StaticCmds [] -> ()
            | StaticCmds [single] -> out.Add single
            | StaticCmds cmds -> out.Add(Rbt.Renderer.Cmd.Group(R.Matrix3x2.identity, 1.0, cmds))
            | DynamicLayer (kind, children) ->
                let childCmds = resolveNodes scrollX scrollY children
                if not childCmds.IsEmpty then
                    let m = evalScrollTransform scrollX scrollY kind
                    out.Add(Rbt.Renderer.Cmd.Group(m, 1.0, childCmds))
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

// Defer ImageReduction.prepare into Raster.fs after viewport culling by rewriting
// smooth DrawImage nodes to DrawImageReduced (zero eager downscaling of offscreen images).
let rec private deferRasterCmd (cmd: Rbt.Renderer.Cmd) : Rbt.Renderer.Cmd =
    match cmd with
    | Rbt.Renderer.Cmd.DrawImage(src, region, dst, true) ->
        Rbt.Renderer.Cmd.DrawImageReduced(src, region, dst, true)
    | Rbt.Renderer.Cmd.Group(gm, op, children) ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.Group(gm, op, children')
    | Rbt.Renderer.Cmd.Clip(p, r, children) ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.Clip(p, r, children')
    | Rbt.Renderer.Cmd.Mask(mask, children) ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.Mask(mask, children')
    | Rbt.Renderer.Cmd.Filtered(fs, children) ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.Filtered(fs, children')
    | Rbt.Renderer.Cmd.Blend(bm, children) ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.Blend(bm, children')
    | Rbt.Renderer.Cmd.AntiAlias(s, children) ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.AntiAlias(s, children')
    | Rbt.Renderer.Cmd.BackdropFilter(p, r, fs, children) ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.BackdropFilter(p, r, fs, children')
    | Rbt.Renderer.Cmd.TransparencyGroup(iso, ko, op, bm, mask, children) ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.TransparencyGroup(iso, ko, op, bm, mask, children')
    | Rbt.Renderer.Cmd.ColorManagedGroup(conv, iso, ko, op, bm, mask, children) ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.ColorManagedGroup(conv, iso, ko, op, bm, mask, children')
    | Rbt.Renderer.Cmd.ColorManagedGroup4(conv, iso, ko, op, bm, mask, children) ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.ColorManagedGroup4(conv, iso, ko, op, bm, mask, children')
    | Rbt.Renderer.Cmd.SaveRestore children ->
        let children' = deferRasterImages children
        if obj.ReferenceEquals(children', children) then cmd else Rbt.Renderer.Cmd.SaveRestore children'
    | other -> other

and private deferRasterImages (commands: Rbt.Renderer.Cmd list) : Rbt.Renderer.Cmd list =
    let mutable cur = commands
    let mutable buf : ResizeArray<Rbt.Renderer.Cmd> = null
    while not cur.IsEmpty do
        let head = cur.Head
        let head' = deferRasterCmd head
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

let rec private deferRasterNode (node: ScrollNode) : ScrollNode =
    match node with
    | StaticCmds cmds ->
        let cmds' = deferRasterImages cmds
        if obj.ReferenceEquals(cmds', cmds) then node else StaticCmds cmds'
    | DynamicLayer (kind, children) ->
        let children' = deferRasterNodes children
        if obj.ReferenceEquals(children', children) then node else DynamicLayer (kind, children')
    | WrapClip (path, fillRule, boundsClip, children) ->
        let children' = deferRasterNodes children
        if obj.ReferenceEquals(children', children) then node else WrapClip (path, fillRule, boundsClip, children')
    | WrapMask (mask, boundsClip, children) ->
        let children' = deferRasterNodes children
        if obj.ReferenceEquals(children', children) then node else WrapMask (mask, boundsClip, children')
    | WrapGroup (gm, children) ->
        let children' = deferRasterNodes children
        if obj.ReferenceEquals(children', children) then node else WrapGroup (gm, children')
    | WrapFilter (filters, children) ->
        let children' = deferRasterNodes children
        if obj.ReferenceEquals(children', children) then node else WrapFilter (filters, children')
    | WrapBlend (mode, children) ->
        let children' = deferRasterNodes children
        if obj.ReferenceEquals(children', children) then node else WrapBlend (mode, children')

and private deferRasterNodes (nodes: ScrollNode list) : ScrollNode list =
    let mutable cur = nodes
    let mutable buf : ResizeArray<ScrollNode> = null
    while not cur.IsEmpty do
        let head = cur.Head
        let head' = deferRasterNode head
        if not (isNull buf) then
            buf.Add(head')
        elif not (obj.ReferenceEquals(head', head)) then
            let b = ResizeArray<ScrollNode>()
            let mutable prefix = nodes
            while not (obj.ReferenceEquals(prefix, cur)) do
                b.Add(prefix.Head)
                prefix <- prefix.Tail
            b.Add(head')
            buf <- b
        cur <- cur.Tail
    if isNull buf then nodes
    else resizeToList buf

let private getPreparedNodes (s: ScrollableCmds) : ScrollNode list =
    if not s.HasImages then s.Nodes
    else
        match s.PreparedNodes with
        | Some pn -> pn
        | None ->
            // Defer ImageReduction.prepare to Raster.fs after viewport culling, preserving ReferenceEquals across scrolls.
            let pn = deferRasterNodes s.Nodes
            s.PreparedNodes <- Some pn
            pn

/// A standalone, unzoomed viewport translated by the requested scroll.
let resolveScroll (scrollX: float) (scrollY: float) (scrollable: ScrollableCmds) =
    let inline prep list = if scrollable.HasImages then deferRasterImages list else list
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
        let preparedNodes = getPreparedNodes scrollable
        let prepared =
            if not scrollable.HasScrollLayers then
                match preparedNodes with
                | [] -> []
                | [ StaticCmds cmds ] -> cmds
                | nodes -> resolveNodes scrollX scrollY nodes
            else
                resolveNodes scrollX scrollY preparedNodes
        [ Rbt.Renderer.Cmd.DamagePatch(scrollable.FrameId, 0L, None, [], lazy prepared) ]
    | None ->
        let preparedNodes = getPreparedNodes scrollable
        if not scrollable.HasScrollLayers then
            match preparedNodes with
            | [] -> []
            | [ StaticCmds cmds ] -> cmds
            | nodes -> resolveNodes scrollX scrollY nodes
        else
            resolveNodes scrollX scrollY preparedNodes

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
            if state.Opacity < 1.0 then
                let filtered = Rbt.Renderer.Cmd.Filtered([ R.OpacityFilter state.Opacity ], [ cmd ])
                match cmd with
                | Rbt.Renderer.Cmd.DrawImage(_, _, dst, _) when nonAxisAlignedDepth = 0 ->
                    let bx = floor (float dst.Pos.X)
                    let by = floor (float dst.Pos.Y)
                    let bw = ceil (float dst.Pos.X + float dst.Size.X) - bx
                    let bh = ceil (float dst.Pos.Y + float dst.Size.Y) - by
                    if bw > 0.0 && bh > 0.0 then
                        emit (Rbt.Renderer.Cmd.Clip(rectPath bx by bw bh, R.NonZero, [ filtered ]))
                    else
                        emit filtered
                | _ -> emit filtered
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
            let bounds = extractMaskBounds maskCmds
            stateShared <- true
            push (MaskGroup (maskCmds, bounds, state, cmds))

        | SaveMaskLuminance maskOps ->
            let innerCmds = translateScrollableInner zoom maskOps |> resolveForComposition 0.0 0.0
            let bounds = extractMaskBounds innerCmds
            let maskCmds =
                if innerCmds.IsEmpty then []
                else [ Rbt.Renderer.Cmd.Filtered([ R.Custom luminanceToAlphaPass ], innerCmds) ]
            stateShared <- true
            push (MaskGroup (maskCmds, bounds, state, cmds))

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
              let mutable lastGy = System.Double.NaN
              let mutable lastSnappedY = 0.0
              for i = 0 to glyphIds.Length - 1 do
                  let (gx, gy) = positions.[i]
                  let y =
                      if snapY then
                          if gy = lastGy then lastSnappedY
                          else
                              let sy = System.Math.Round(gy + m.DY, System.MidpointRounding.AwayFromZero) - m.DY
                              lastGy <- gy
                              lastSnappedY <- sy
                              sy
                      else gy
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
              emit (Rbt.Renderer.Cmd.DrawGlyphs(zeroVec2, [run], R.Solid color))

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
            let glyphs = Array.zeroCreate<Rbt.Renderer.Text.PositionedGlyph> glyphIds.Length
            for i = 0 to glyphIds.Length - 1 do
                let (gx, gy) = positions.[i]
                glyphs.[i] <-
                    { Rbt.Renderer.Text.GlyphId = int glyphIds.[i]
                      Rbt.Renderer.Text.X = gx
                      Rbt.Renderer.Text.Y = gy
                      Rbt.Renderer.Text.XAdv = 0.0 }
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
            let rawStops = toGradientStops state.Opacity stops
            match tryConstantStopColor rawStops with
            | ValueSome c ->
                match radius with
                | Some r when r > 0.0 ->
                    emit (Rbt.Renderer.Cmd.FillPath(gradientFillPath x y w h radius, R.Solid c, R.NonZero))
                | _ ->
                    emit (Rbt.Renderer.Cmd.FillRect(R.rect x y w h, c))
            | ValueNone ->
                let clipPath = gradientFillPath x y w h radius
                if rx > 0.0 && ry > 0.0 && abs (rx - ry) >= 0.01 && w > 0.0 && h > 0.0 then
                    let gw = min 256 (max 2 (int (ceil w)))
                    let gh = min 256 (max 2 (int (ceil h)))
                    let gStops =
                        match rawStops with
                        | [] -> [||]
                        | [s] -> [| s |]
                        | first :: rest ->
                            let mutable prev = first.Offset
                            let mutable sorted = true
                            let mutable count = 1
                            let mutable cur = rest
                            while not cur.IsEmpty do
                                let h = cur.Head
                                if h.Offset < prev then sorted <- false
                                prev <- h.Offset
                                count <- count + 1
                                cur <- cur.Tail
                            if sorted then
                                let arr = Array.zeroCreate<R.GradientStop> count
                                let mutable i = 0
                                let mutable c = rawStops
                                while not c.IsEmpty do
                                    arr.[i] <- c.Head
                                    i <- i + 1
                                    c <- c.Tail
                                arr
                            else
                                rawStops |> List.sortBy (fun s -> s.Offset) |> List.toArray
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
                    let paint = R.RadialGradient(R.vec2 cx cy, (max 0.0 rx) * 1.0<R.px>, rawStops, spread)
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
    { Nodes = nodes; HasScrollLayers = cmds.HasDynamic; HasImages = hasImages; FrameId = 0L; Patch = None; PreparedNodes = None }

and private buildPatchFromPrev (prevOpt: ScrollableCmds option) (dirty: R.Rect) (bgCol: R.Color) (patchRes: ScrollableCmds) : ScrollableCmds =
    let fid = allocFrameId ()
    let patchInfo, prevHasImages =
        match prevOpt with
        | Some prev when prev.FrameId > 0L ->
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
    { Nodes = patchRes.Nodes
      HasScrollLayers = patchRes.HasScrollLayers
      HasImages = patchRes.HasImages || prevHasImages
      FrameId = fid
      Patch = Some patchInfo
      PreparedNodes = None }

and translateScrollableWithPrev (prev: ScrollableCmds option) (zoom: float) (ops: DrawOp list) : ScrollableCmds =
    match ops with
    | [ DrawOp.DamagePatch(x, y, w, h, bg, patchOps) ] ->
        let patchRes = translateScrollableInner zoom patchOps
        buildPatchFromPrev prev (R.rect x y w h) (toColor bg) patchRes
    | _ ->
        let fid = allocFrameId ()
        let inner = translateScrollableInner zoom ops
        { inner with FrameId = fid; Patch = None }

and translateScrollable (zoom: float) (ops: DrawOp list) : ScrollableCmds =
    let prev =
        match lastScrollable with
        | Some (prevZoom, p) when prevZoom = zoom -> Some p
        | _ -> None
    let res = translateScrollableWithPrev prev zoom ops
    lastScrollable <- Some (zoom, res)
    res

and translateAt (scrollX: float) (scrollY: float) (ops: DrawOp list) : Rbt.Renderer.Cmd list =
    translateScrollableInner 1.0 ops |> resolveForComposition scrollX scrollY

and translate (ops: DrawOp list) : Rbt.Renderer.Cmd list =
    translateAt 0.0 0.0 ops

// ============================================================================
// Phase 2: Zero-DrawOp direct translator from "DSL1" CmdBufSlice -> ScrollableCmds
// ============================================================================

let private cbToFillRule (flags: int) : R.FillRule =
    if (flags &&& 1) = 0 then R.NonZero else R.EvenOdd

let private cbToColor (c: DrawOp.Color) : R.Color =
    R.Color.rgba c.R c.G c.B c.A

let private cbToFilter (tag: int) (v: float) : R.Filter =
    match tag with
    | 0 -> R.Grayscale (float v)
    | 1 -> R.Sepia (float v)
    | 2 -> R.Brightness (float v)
    | 3 -> R.Contrast (float v)
    | 4 -> R.Saturate (float v)
    | 5 -> R.Invert (float v)
    | 6 -> R.OpacityFilter (float v)
    | 7 -> R.Blur (int v)
    | 8 -> R.HueRotate (float v)
    | _ -> failwithf "Invalid CmdBuf filter tag %d" tag

let private cbReadGradientStops (opacity: float) (buf: Browser.VmWire.CmdBufSlice) (auxOff: int) (count: int) : R.GradientStop list =
    if count <= 0 then []
    else
        let b = Browser.VmWire.cmdBufAuxBase buf auxOff (count * 16)
        let mutable acc = []
        for i = count - 1 downto 0 do
            let p = b + i * 16
            let off = Browser.VmWire.cmdBufReadAuxFloat buf p
            let rgba = Browser.VmWire.cmdBufReadAuxUInt32 buf (p + 8)
            let c =
                R.Color.rgba
                    (byte (rgba &&& 255u))
                    (byte ((rgba >>> 8) &&& 255u))
                    (byte ((rgba >>> 16) &&& 255u))
                    (byte ((rgba >>> 24) &&& 255u))
            acc <- { R.Offset = off; R.StopColor = applyOpacity opacity c } :: acc
        acc

let private cbReadFilters (buf: Browser.VmWire.CmdBufSlice) (auxOff: int) (count: int) : R.Filter list =
    if count <= 0 then []
    else
        let b = Browser.VmWire.cmdBufAuxBase buf auxOff (count * 16)
        let mutable acc = []
        for i = count - 1 downto 0 do
            let p = b + i * 16
            let tag = Browser.VmWire.cmdBufReadAuxByte buf p
            let v = Browser.VmWire.cmdBufReadAuxFloat buf (p + 8)
            acc <- cbToFilter tag v :: acc
        acc

let private cbReadDashArray (buf: Browser.VmWire.CmdBufSlice) (auxOff: int) (count: int) : float<R.px> list =
    if count <= 0 then []
    else
        let b = Browser.VmWire.cmdBufAuxBase buf auxOff (count * 8)
        let mutable acc = []
        for i = count - 1 downto 0 do
            acc <- (Browser.VmWire.cmdBufReadAuxFloat buf (b + i * 8)) * 1.0<R.px> :: acc
        acc

let private cbReadFamilies (buf: Browser.VmWire.CmdBufSlice) (auxOff: int) (count: int) : string list =
    if count <= 0 then []
    else
        let b = Browser.VmWire.cmdBufAuxBase buf auxOff (count * 4)
        let mutable acc = []
        for i = count - 1 downto 0 do
            acc <- Browser.VmWire.cmdBufReadString buf (Browser.VmWire.cmdBufReadAuxInt buf (b + i * 4)) :: acc
        acc

let private cbPointsToPath (buf: Browser.VmWire.CmdBufSlice) (auxOff: int) (count: int) (close: bool) : R.PathSeg list =
    if count <= 0 then []
    else
        let b = Browser.VmWire.cmdBufAuxBase buf auxOff (count * 16)
        let mutable acc = if close then [ R.Close ] else []
        for i = count - 1 downto 1 do
            let p = b + i * 16
            let px = Browser.VmWire.cmdBufReadAuxFloat buf p
            let py = Browser.VmWire.cmdBufReadAuxFloat buf (p + 8)
            acc <- R.LineTo(R.vec2 px py) :: acc
        let x0 = Browser.VmWire.cmdBufReadAuxFloat buf b
        let y0 = Browser.VmWire.cmdBufReadAuxFloat buf (b + 8)
        R.MoveTo(R.vec2 x0 y0) :: acc

let private cbMaterializeGlyphArrays (buf: Browser.VmWire.CmdBufSlice) (glyphOff: int) : uint16[] * (float * float)[] =
    let idsSpan = Browser.VmWire.cmdBufReadGlyphIds buf glyphOff
    let posSpan = Browser.VmWire.cmdBufReadGlyphPosXY buf glyphOff
    let count = idsSpan.Length
    if count = 0 then [||], [||]
    else
        let ids = Array.zeroCreate<uint16> count
        let pos = Array.zeroCreate<float * float> count
        for i = 0 to count - 1 do
            ids.[i] <- idsSpan.[i]
            pos.[i] <- (posSpan.[i * 2], posSpan.[i * 2 + 1])
        ids, pos

let rec private translateCmdBufRange
    (zoom: float)
    (buf: Browser.VmWire.CmdBufSlice)
    (resolveImage: int -> obj)
    (startPos: int)
    (endPos: int)
    (depth: int) : ScrollableCmds =
    if depth >= 128 then failwith "CmdBuf nesting limit exceeded"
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
    let mutable hasImages = false
    let perFramePathCache = System.Collections.Generic.Dictionary<int, R.PathSeg list * (float * float * float * float) option>()

    let inline getPathWithBounds (pathOff: int) =
        match perFramePathCache.TryGetValue pathOff with
        | true, cached -> cached
        | _ ->
            let pathData = Browser.VmWire.cmdBufReadPath buf pathOff
            let entry = parseSvgPathWithBounds pathData
            perFramePathCache.[pathOff] <- entry
            entry

    let inline getPath (pathOff: int) = fst (getPathWithBounds pathOff)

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

    let emit cmd = cmds.StaticBuf.Add(cmd)
    let emitImage cmd =
        if state.Opacity <= 0.0 then ()
        else
            hasImages <- true
            if state.Opacity < 1.0 then
                let filtered = Rbt.Renderer.Cmd.Filtered([ R.OpacityFilter state.Opacity ], [ cmd ])
                match cmd with
                | Rbt.Renderer.Cmd.DrawImage(_, _, dst, _) when nonAxisAlignedDepth = 0 ->
                    let bx = floor (float dst.Pos.X)
                    let by = floor (float dst.Pos.Y)
                    let bw = ceil (float dst.Pos.X + float dst.Size.X) - bx
                    let bh = ceil (float dst.Pos.Y + float dst.Size.Y) - by
                    if bw > 0.0 && bh > 0.0 then
                        emit (Rbt.Renderer.Cmd.Clip(rectPath bx by bw bh, R.NonZero, [ filtered ]))
                    else
                        emit filtered
                | _ -> emit filtered
            else emit cmd

    let inline lookupVarInfo face weight fontSize =
        if face = lastGlyphFace && weight = lastGlyphWeight && fontSize = lastGlyphSize then
            lastGlyphVarInfo
        else
            let info = Browser.FontCache.tryInstanceInfo face weight fontSize
            lastGlyphFace <- face
            lastGlyphWeight <- weight
            lastGlyphSize <- fontSize
            lastGlyphVarInfo <- info
            info

    let inline lookupFont face =
        if face = lastFontFace then lastFontData
        else
            let f = Browser.FontCache.fontData face |> Option.defaultWith getFont
            lastFontFace <- face
            lastFontData <- f
            f

    let rec walk (rangeStart: int) (rangeEnd: int) =
        let mutable pos = rangeStart
        while pos < rangeEnd do
            let hdr = Browser.VmWire.cmdBufReadHeader buf pos
            let p = pos + 8
            let nextPos = p + hdr.ByteLen
            if nextPos > rangeEnd then failwith "Truncated CmdBuf record"
            match hdr.OpCode with
            | 0 -> // Save
                stateShared <- true
                scopes <- SavedState state :: scopes
            | 1 | 16 | 50 -> // Restore / RestoreClip / RestoreLayer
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
            | 2 -> // Translate
                transform (R.Matrix3x2.translate (Browser.VmWire.cmdBufReadFloat buf p) (Browser.VmWire.cmdBufReadFloat buf (p + 8)))
            | 3 -> // Rotate
                transform (R.Matrix3x2.rotate (Browser.VmWire.cmdBufReadFloat buf p * System.Math.PI / 180.0))
            | 4 -> // Scale
                transform (R.Matrix3x2.scale (Browser.VmWire.cmdBufReadFloat buf p) (Browser.VmWire.cmdBufReadFloat buf (p + 8)))
            | 5 -> // Skew
                let tx = System.Math.Tan(Browser.VmWire.cmdBufReadFloat buf p * System.Math.PI / 180.0)
                let ty = System.Math.Tan(Browser.VmWire.cmdBufReadFloat buf (p + 8) * System.Math.PI / 180.0)
                transform { M11 = 1.0; M12 = ty; M21 = tx; M22 = 1.0; DX = 0.0; DY = 0.0 }
            | 6 -> // ConcatMatrix
                transform {
                    M11 = Browser.VmWire.cmdBufReadFloat buf p
                    M12 = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                    M21 = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                    M22 = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                    DX = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                    DY = Browser.VmWire.cmdBufReadFloat buf (p + 40) }
            | 7 -> // SetFillColor
                ensureWritableState ()
                state.FillColor <- cbToColor (Browser.VmWire.cmdBufReadColor buf p)
            | 8 -> // SetStrokeColor
                ensureWritableState ()
                state.StrokeColor <- cbToColor (Browser.VmWire.cmdBufReadColor buf p)
            | 9 -> // SetLineWidth
                ensureWritableState ()
                state.LineWidth <- Browser.VmWire.cmdBufReadFloat buf p
            | 10 -> // SetStrokeCap
                ensureWritableState ()
                let cap = Browser.VmWire.cmdBufReadString buf (Browser.VmWire.cmdBufReadInt buf p)
                state.StrokeCap <- match cap with "round" -> R.Round | "square" -> R.Square | _ -> R.Butt
            | 11 -> // SetStrokeJoin
                ensureWritableState ()
                let join = Browser.VmWire.cmdBufReadString buf (Browser.VmWire.cmdBufReadInt buf p)
                state.StrokeJoin <- match join with "round" -> R.RoundJoin | "bevel" -> R.Bevel | _ -> R.Miter
            | 12 -> // SetStrokeDashArray
                ensureWritableState ()
                let off = Browser.VmWire.cmdBufReadFloat buf p
                state.DashArray <- cbReadDashArray buf (Browser.VmWire.cmdBufReadInt buf (p + 8)) (Browser.VmWire.cmdBufReadInt buf (p + 12))
                state.DashOffset <- off * 1.0<R.px>
            | 13 -> // SetOpacity
                ensureWritableState ()
                state.Opacity <- state.Opacity * max 0.0 (min 1.0 (Browser.VmWire.cmdBufReadFloat buf p))
            | 14 -> // SaveClip
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let isEmpty = w <= 0.0 || h <= 0.0
                let path = if isEmpty then [] else rectPath x y w h
                stateShared <- true
                push (ClipGroup (path, None, true, isEmpty, state, cmds))
            | 15 -> // SaveClipPath
                let path, bounds = getPathWithBounds (Browser.VmWire.cmdBufReadInt buf p)
                stateShared <- true
                push (ClipGroup (path, bounds, false, bounds.IsNone, state, cmds))
            | 17 -> // FillRect
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                emit (Rbt.Renderer.Cmd.FillRect(R.rect x y w h, applyOpacity state.Opacity state.FillColor))
            | 18 -> // StrokeRect
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                emit (Rbt.Renderer.Cmd.StrokeRect(R.rect x y w h, applyOpacity state.Opacity state.StrokeColor, state.LineWidth * 1.0<R.px>))
            | 19 -> // FillRoundRect
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let r = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                emit (Rbt.Renderer.Cmd.FillRoundedRect(R.rect x y w h, r * 1.0<R.px>, applyOpacity state.Opacity state.FillColor))
            | 20 -> // FillRoundRectPerCorner
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let tl = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                let tr = Browser.VmWire.cmdBufReadFloat buf (p + 40)
                let br = Browser.VmWire.cmdBufReadFloat buf (p + 48)
                let bl = Browser.VmWire.cmdBufReadFloat buf (p + 56)
                emit (Rbt.Renderer.Cmd.FillRoundedRect4(R.rect x y w h, tl * 1.0<R.px>, tr * 1.0<R.px>, br * 1.0<R.px>, bl * 1.0<R.px>, applyOpacity state.Opacity state.FillColor))
            | 21 -> // StrokeRoundRect
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let r = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                emit (Rbt.Renderer.Cmd.StrokeRoundedRect(R.rect x y w h, r * 1.0<R.px>, makeStrokeStyle state))
            | 22 -> // DrawLine
                let x1 = Browser.VmWire.cmdBufReadFloat buf p
                let y1 = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let x2 = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let y2 = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let color = applyOpacity state.Opacity state.StrokeColor
                match Browser.VmWire.cmdBufReadStyle hdr.Flags with
                | DrawOp.Solid ->
                    emit (Rbt.Renderer.Cmd.Line(R.vec2 x1 y1, R.vec2 x2 y2, color, state.LineWidth * 1.0<R.px>))
                | DrawOp.Dashed ->
                    let style : R.StrokeStyle =
                        { Width = state.LineWidth * 1.0<R.px>; Cap = state.StrokeCap; Join = state.StrokeJoin
                          Paint = R.Solid color; DashArray = dashedDashArray; DashOffset = state.DashOffset; MiterLimit = 10.0 }
                    emit (Rbt.Renderer.Cmd.StrokePath([R.MoveTo(R.vec2 x1 y1); R.LineTo(R.vec2 x2 y2)], style))
                | DrawOp.Dotted ->
                    let style : R.StrokeStyle =
                        { Width = state.LineWidth * 1.0<R.px>; Cap = state.StrokeCap; Join = state.StrokeJoin
                          Paint = R.Solid color; DashArray = dottedDashArray; DashOffset = state.DashOffset; MiterLimit = 10.0 }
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
                        let mutable up = true
                        while xPos < x2 do
                            let nextX = min (xPos + 3.0) x2
                            let yOff = if up then -2.0 else 2.0
                            yield R.QuadTo(R.vec2 (xPos + 1.5) (y1 + yOff), R.vec2 nextX y1)
                            xPos <- nextX
                            up <- not up ]
                    emit (Rbt.Renderer.Cmd.StrokePath(segs, style))
            | 23 -> // FillCircle
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let r = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                emit (Rbt.Renderer.Cmd.FillCircle(R.vec2 x y, r * 1.0<R.px>, applyOpacity state.Opacity state.FillColor))
            | 24 -> // StrokeCircle
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let r = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                emit (Rbt.Renderer.Cmd.StrokePath(Rbt.Renderer.Raster.ellipsePath x y r r, makeStrokeStyle state))
            | 25 -> // FillEllipse
                let cx = Browser.VmWire.cmdBufReadFloat buf p
                let cy = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let rx = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let ry = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                emit (Rbt.Renderer.Cmd.FillPath(Rbt.Renderer.Raster.ellipsePath cx cy rx ry, R.Solid (applyOpacity state.Opacity state.FillColor), R.EvenOdd))
            | 26 -> // StrokeEllipse
                let cx = Browser.VmWire.cmdBufReadFloat buf p
                let cy = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let rx = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let ry = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                emit (Rbt.Renderer.Cmd.StrokePath(Rbt.Renderer.Raster.ellipsePath cx cy rx ry, makeStrokeStyle state))
            | 27 -> // FillPolygon
                let segs = cbPointsToPath buf (Browser.VmWire.cmdBufReadInt buf p) (Browser.VmWire.cmdBufReadInt buf (p + 4)) true
                emit (Rbt.Renderer.Cmd.FillPath(segs, R.Solid (applyOpacity state.Opacity state.FillColor), R.NonZero))
            | 28 -> // StrokePolygon
                let segs = cbPointsToPath buf (Browser.VmWire.cmdBufReadInt buf p) (Browser.VmWire.cmdBufReadInt buf (p + 4)) true
                emit (Rbt.Renderer.Cmd.StrokePath(segs, makeStrokeStyle state))
            | 29 -> // StrokePolyline
                let segs = cbPointsToPath buf (Browser.VmWire.cmdBufReadInt buf p) (Browser.VmWire.cmdBufReadInt buf (p + 4)) false
                emit (Rbt.Renderer.Cmd.StrokePath(segs, makeStrokeStyle state))
            | 30 -> // FillPath
                let segs = getPath (Browser.VmWire.cmdBufReadInt buf p)
                emit (Rbt.Renderer.Cmd.FillPath(segs, R.Solid (applyOpacity state.Opacity state.FillColor), cbToFillRule hdr.Flags))
            | 31 -> // FillPathWithLinearGradient
                let x1 = Browser.VmWire.cmdBufReadFloat buf p
                let y1 = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let x2 = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let y2 = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let segs = getPath (Browser.VmWire.cmdBufReadInt buf (p + 32))
                let stops = cbReadGradientStops state.Opacity buf (Browser.VmWire.cmdBufReadInt buf (p + 36)) (Browser.VmWire.cmdBufReadInt buf (p + 40))
                let spread = if (hdr.Flags &&& 2) <> 0 then R.Repeat else R.Pad
                emit (Rbt.Renderer.Cmd.FillPath(segs, R.LinearGradient(R.vec2 x1 y1, R.vec2 x2 y2, stops, spread), cbToFillRule hdr.Flags))
            | 32 -> // FillPathWithRadialGradient
                let cx = Browser.VmWire.cmdBufReadFloat buf p
                let cy = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let r = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let fx = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let fy = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                let segs = getPath (Browser.VmWire.cmdBufReadInt buf (p + 40))
                let stops = cbReadGradientStops state.Opacity buf (Browser.VmWire.cmdBufReadInt buf (p + 44)) (Browser.VmWire.cmdBufReadInt buf (p + 48))
                let spread = if (hdr.Flags &&& 2) <> 0 then R.Repeat else R.Pad
                emit (Rbt.Renderer.Cmd.FillPath(segs, R.FocalRadialGradient(R.vec2 cx cy, r * 1.0<R.px>, R.vec2 fx fy, stops, spread), cbToFillRule hdr.Flags))
            | 33 -> // FillPathWithConicGradient
                let fromAngle = Browser.VmWire.cmdBufReadFloat buf p
                let cx = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let cy = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let segs = getPath (Browser.VmWire.cmdBufReadInt buf (p + 24))
                let stops = cbReadGradientStops state.Opacity buf (Browser.VmWire.cmdBufReadInt buf (p + 28)) (Browser.VmWire.cmdBufReadInt buf (p + 32))
                let spread = if (hdr.Flags &&& 2) <> 0 then R.Repeat else R.Pad
                emit (Rbt.Renderer.Cmd.FillPath(segs, R.ConicGradient(R.vec2 cx cy, (fromAngle - 90.0) * System.Math.PI / 180.0, stops, spread), cbToFillRule hdr.Flags))
            | 34 -> // StrokePath
                let segs = getPath (Browser.VmWire.cmdBufReadInt buf p)
                emit (Rbt.Renderer.Cmd.StrokePath(segs, makeStrokeStyle state))
            | 35 -> // FillText
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let text = Browser.VmWire.cmdBufReadString buf (Browser.VmWire.cmdBufReadInt buf (p + 16))
                let runs = Rbt.Renderer.Text.layout (getFont()) state.FontSize text
                emit (Rbt.Renderer.Cmd.DrawGlyphs(R.vec2 x y, runs, R.Solid (applyOpacity state.Opacity state.FillColor)))
            | 36 -> // DrawGlyphs (zero intermediate uint16[] / tuple[] on standard font path)
                let fontSize = Browser.VmWire.cmdBufReadFloat buf p
                let gOff = Browser.VmWire.cmdBufReadInt buf (p + 8)
                let face = Browser.VmWire.cmdBufReadInt buf (p + 12)
                let weight = Browser.VmWire.cmdBufReadInt buf (p + 16)
                let color = applyOpacity state.Opacity state.FillColor
                let m = currentLinear
                let varInfo = lookupVarInfo face weight fontSize
                let handledVar =
                    match varInfo with
                    | None -> false
                    | Some _ ->
                        let ids, posArr = cbMaterializeGlyphArrays buf gOff
                        if zoom = 1.0 && tryEmitCachedVariableGlyphsWithInfo face weight fontSize varInfo ids posArr color m emit then true
                        else
                            match instanceGlyphPathWithInfo varInfo fontSize ids posArr with
                            | Some path -> emit (Rbt.Renderer.Cmd.FillPath(path, R.Solid color, R.NonZero)); true
                            | None -> false
                if not handledVar then
                    let font = lookupFont face
                    let idsSpan = Browser.VmWire.cmdBufReadGlyphIds buf gOff
                    let posSpan = Browser.VmWire.cmdBufReadGlyphPosXY buf gOff
                    let count = idsSpan.Length
                    let snapY =
                        fontSize >= 4.0 && fontSize <= 48.0
                        && m.M11 = 1.0 && m.M12 = 0.0 && m.M21 = 0.0 && m.M22 = 1.0
                    let glyphs = Array.zeroCreate<Rbt.Renderer.Text.PositionedGlyph> count
                    let mutable lastGy = System.Double.NaN
                    let mutable lastSnappedY = 0.0
                    for i = 0 to count - 1 do
                        let gx = posSpan.[i * 2]
                        let gy = posSpan.[i * 2 + 1]
                        let y =
                            if snapY then
                                if gy = lastGy then lastSnappedY
                                else
                                    let sy = System.Math.Round(gy + m.DY, System.MidpointRounding.AwayFromZero) - m.DY
                                    lastGy <- gy
                                    lastSnappedY <- sy
                                    sy
                            else gy
                        glyphs.[i] <- { Rbt.Renderer.Text.GlyphId = int idsSpan.[i]; Rbt.Renderer.Text.X = gx; Rbt.Renderer.Text.Y = y; Rbt.Renderer.Text.XAdv = 0.0 }
                    let run : Rbt.Renderer.Text.GlyphRun = { Font = font; FontSize = fontSize; Glyphs = glyphs; Direction = Rbt.Shaper.Shaper.LeftToRight }
                    emit (Rbt.Renderer.Cmd.DrawGlyphs(zeroVec2, [run], R.Solid color))
            | 37 -> // SetFont
                ensureWritableState ()
                let size = Browser.VmWire.cmdBufReadFloat buf p
                let weight = Browser.VmWire.cmdBufReadInt buf (p + 8)
                state.FontFamilies <- cbReadFamilies buf (Browser.VmWire.cmdBufReadInt buf (p + 12)) (Browser.VmWire.cmdBufReadInt buf (p + 16))
                state.FontSize <- size
                state.FontWeight <- weight
                state.FontItalic <- (hdr.Flags &&& 1) <> 0
            | 38 -> // DrawImage
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let bmp : DrawOp.ImageBitmap = { W = Browser.VmWire.cmdBufReadInt buf (p + 32); H = Browser.VmWire.cmdBufReadInt buf (p + 36); Pixels = resolveImage (Browser.VmWire.cmdBufReadInt buf (p + 40)) }
                emitImage (Rbt.Renderer.Cmd.DrawImage(Browser.ImageHandles.framebufferOf bmp, R.rect 0.0 0.0 (float bmp.W) (float bmp.H), R.rect x y w h, true))
            | 39 -> // DrawImageNearest
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let bmp : DrawOp.ImageBitmap = { W = Browser.VmWire.cmdBufReadInt buf (p + 32); H = Browser.VmWire.cmdBufReadInt buf (p + 36); Pixels = resolveImage (Browser.VmWire.cmdBufReadInt buf (p + 40)) }
                emitImage (Rbt.Renderer.Cmd.DrawImage(Browser.ImageHandles.framebufferOf bmp, R.rect 0.0 0.0 (float bmp.W) (float bmp.H), R.rect x y w h, false))
            | 40 -> // DrawImageRegion
                let dx = Browser.VmWire.cmdBufReadFloat buf p
                let dy = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let dw = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let dh = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let sx = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                let sy = Browser.VmWire.cmdBufReadFloat buf (p + 40)
                let sw = Browser.VmWire.cmdBufReadFloat buf (p + 48)
                let sh = Browser.VmWire.cmdBufReadFloat buf (p + 56)
                let bmp : DrawOp.ImageBitmap = { W = Browser.VmWire.cmdBufReadInt buf (p + 64); H = Browser.VmWire.cmdBufReadInt buf (p + 68); Pixels = resolveImage (Browser.VmWire.cmdBufReadInt buf (p + 72)) }
                emitImage (Rbt.Renderer.Cmd.DrawImage(Browser.ImageHandles.framebufferOf bmp, R.rect sx sy sw sh, R.rect dx dy dw dh, true))
            | 41 -> // DrawBoxShadow
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let ox = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                let oy = Browser.VmWire.cmdBufReadFloat buf (p + 40)
                let blur = Browser.VmWire.cmdBufReadFloat buf (p + 48)
                let spread = Browser.VmWire.cmdBufReadFloat buf (p + 56)
                let inset = (hdr.Flags &&& 1) <> 0
                let radius = if (hdr.Flags &&& 2) <> 0 then Some (Browser.VmWire.cmdBufReadFloat buf (p + 64)) else None
                let c = applyOpacity state.Opacity (cbToColor (Browser.VmWire.cmdBufReadColor buf (p + 72)))
                if inset then
                    let clampR (r: float) (bw: float) (bh: float) = max 0.0 (min r (min bw bh / 2.0))
                    let r = radius |> Option.defaultValue 0.0
                    let outer = gradientFillPath x y w h (Some (clampR r w h))
                    let iw, ih = w - 2.0 * spread, h - 2.0 * spread
                    if iw <= 0.0 || ih <= 0.0 then
                        emit (Rbt.Renderer.Cmd.FillPath(outer, R.Solid c, R.NonZero))
                    elif blur <= 0.0 && ox = 0.0 && oy = 0.0 && spread > 0.0 then
                        let ring = outer @ gradientFillPath (x + spread) (y + spread) iw ih (Some (clampR (max 0.0 (r - spread)) iw ih))
                        emit (Rbt.Renderer.Cmd.FillPath(ring, R.Solid c, R.EvenOdd))
                    elif blur <= 0.0 && r <= 0.01 then
                        let ix0 = max x (min (x + w) (x + spread + ox))
                        let ix1 = max ix0 (min (x + w) (x + spread + ox + iw))
                        let iy0 = max y (min (y + h) (y + spread + oy))
                        let iy1 = max iy0 (min (y + h) (y + spread + oy + ih))
                        let mh = iy1 - iy0
                        if iy0 > y + 0.001 then emit (Rbt.Renderer.Cmd.FillRect(R.rect x y w (iy0 - y), c))
                        if y + h > iy1 + 0.001 then emit (Rbt.Renderer.Cmd.FillRect(R.rect x iy1 w (y + h - iy1), c))
                        if mh > 0.001 && ix0 > x + 0.001 then emit (Rbt.Renderer.Cmd.FillRect(R.rect x iy0 (ix0 - x) mh, c))
                        if mh > 0.001 && x + w > ix1 + 0.001 then emit (Rbt.Renderer.Cmd.FillRect(R.rect ix1 iy0 (x + w - ix1) mh, c))
                    elif blur <= 0.0 then
                        let inner = gradientFillPath (x + spread + ox) (y + spread + oy) iw ih (Some (clampR (max 0.0 (r - spread)) iw ih))
                        let pad = abs ox + abs oy + abs spread + 4.0
                        let big = rectPath (x - pad) (y - pad) (w + 2.0 * pad) (h + 2.0 * pad)
                        emit (Rbt.Renderer.Cmd.Clip(outer, R.NonZero, [ Rbt.Renderer.Cmd.FillPath(big @ inner, R.Solid c, R.EvenOdd) ]))
                    elif w > 0.0 && h > 0.0 then
                        let rBlur = max 1 (int (System.Math.Round(blur * 0.5)))
                        let pad = max 4 (int (ceil (abs ox + abs oy + float rBlur * 3.0 + abs spread + 4.0)))
                        let sw = max 1 (int (ceil w)) + 2 * pad
                        let sh = max 1 (int (ceil h)) + 2 * pad
                        let inner = gradientFillPath (float pad + spread + ox) (float pad + spread + oy) iw ih (Some (clampR (max 0.0 (r - spread)) iw ih))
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
                else
                    let cr = radius |> Option.map (fun r -> r * 1.0<R.px>)
                    let rBlur = if blur <= 0.0 then 0 else max 1 (int (blur * 0.5))
                    let shadowCmd = Rbt.Renderer.Cmd.BoxShadow(R.rect x y w h, ox, oy, rBlur, spread * 1.0<R.px>, c, false, cr)
                    if w > 0.0 && h > 0.0 then
                        let clampR (r: float) (bw: float) (bh: float) = max 0.0 (min r (min bw bh / 2.0))
                        let pad = abs ox + abs oy + float rBlur * 3.0 + max 0.0 spread + 8.0
                        let outer = rectPath (x - pad) (y - pad) (w + 2.0 * pad) (h + 2.0 * pad)
                        let inner = gradientFillPath x y w h (radius |> Option.map (fun r -> clampR r w h))
                        emit (Rbt.Renderer.Cmd.Clip(outer @ inner, R.EvenOdd, [ shadowCmd ]))
                    else emit shadowCmd
            | 42 -> // DrawTextShadow
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let ox = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let oy = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let blur = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                let text = Browser.VmWire.cmdBufReadString buf (Browser.VmWire.cmdBufReadInt buf (p + 40))
                let c = applyOpacity state.Opacity (cbToColor (Browser.VmWire.cmdBufReadColor buf (p + 44)))
                let runs = Rbt.Renderer.Text.layout (getFont()) state.FontSize text
                emit (Rbt.Renderer.Cmd.Filtered([R.DropShadow(ox, oy, int blur, c)], [Rbt.Renderer.Cmd.DrawGlyphs(R.vec2 x y, runs, R.Solid c)]))
            | 43 -> // DrawTextShadowGlyphs
                let fontSize = Browser.VmWire.cmdBufReadFloat buf p
                let ox = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let oy = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let blur = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let gOff = Browser.VmWire.cmdBufReadInt buf (p + 32)
                let face = Browser.VmWire.cmdBufReadInt buf (p + 36)
                let weight = Browser.VmWire.cmdBufReadInt buf (p + 40)
                let c = applyOpacity state.Opacity (cbToColor (Browser.VmWire.cmdBufReadColor buf (p + 44)))
                let varInfo = lookupVarInfo face weight fontSize
                match varInfo with
                | Some _ ->
                    let ids, posArr = cbMaterializeGlyphArrays buf gOff
                    match instanceGlyphPathWithInfo varInfo fontSize ids posArr with
                    | Some path ->
                        emit (Rbt.Renderer.Cmd.Filtered([R.DropShadow(ox, oy, int blur, c)], [Rbt.Renderer.Cmd.FillPath(path, R.Solid c, R.NonZero)]))
                    | None -> ()
                | None ->
                    let font = lookupFont face
                    let idsSpan = Browser.VmWire.cmdBufReadGlyphIds buf gOff
                    let posSpan = Browser.VmWire.cmdBufReadGlyphPosXY buf gOff
                    let count = idsSpan.Length
                    let glyphs = Array.zeroCreate<Rbt.Renderer.Text.PositionedGlyph> count
                    for i = 0 to count - 1 do
                        glyphs.[i] <- { Rbt.Renderer.Text.GlyphId = int idsSpan.[i]; Rbt.Renderer.Text.X = posSpan.[i * 2]; Rbt.Renderer.Text.Y = posSpan.[i * 2 + 1]; Rbt.Renderer.Text.XAdv = 0.0 }
                    let run : Rbt.Renderer.Text.GlyphRun = { Font = font; FontSize = fontSize; Glyphs = glyphs; Direction = Rbt.Shaper.Shaper.LeftToRight }
                    emit (Rbt.Renderer.Cmd.Filtered([R.DropShadow(ox, oy, int blur, c)], [Rbt.Renderer.Cmd.DrawGlyphs(R.vec2 0.0 0.0, [run], R.Solid c)]))
            | 44 -> // FillLinearGradient
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let angle = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                let radius = if (hdr.Flags &&& 1) <> 0 then Some (Browser.VmWire.cmdBufReadFloat buf (p + 40)) else None
                let stops = cbReadGradientStops state.Opacity buf (Browser.VmWire.cmdBufReadInt buf (p + 48)) (Browser.VmWire.cmdBufReadInt buf (p + 52))
                let p0, p1 = linearGradientEndpoints x y w h angle
                let spread = if (hdr.Flags &&& 2) <> 0 then R.Repeat else R.Pad
                emit (Rbt.Renderer.Cmd.FillPath(gradientFillPath x y w h radius, R.LinearGradient(p0, p1, stops, spread), R.NonZero))
            | 45 -> // FillRadialGradient
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let cx = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                let cy = Browser.VmWire.cmdBufReadFloat buf (p + 40)
                let rx = Browser.VmWire.cmdBufReadFloat buf (p + 48)
                let ry = Browser.VmWire.cmdBufReadFloat buf (p + 56)
                let radius = if (hdr.Flags &&& 1) <> 0 then Some (Browser.VmWire.cmdBufReadFloat buf (p + 64)) else None
                let repeating = (hdr.Flags &&& 2) <> 0
                let spread = if repeating then R.Repeat else R.Pad
                let stops = cbReadGradientStops state.Opacity buf (Browser.VmWire.cmdBufReadInt buf (p + 72)) (Browser.VmWire.cmdBufReadInt buf (p + 76))
                match tryConstantStopColor stops with
                | ValueSome c ->
                    match radius with
                    | Some r when r > 0.0 ->
                        emit (Rbt.Renderer.Cmd.FillPath(gradientFillPath x y w h radius, R.Solid c, R.NonZero))
                    | _ ->
                        emit (Rbt.Renderer.Cmd.FillRect(R.rect x y w h, c))
                | ValueNone ->
                    let clipPath = gradientFillPath x y w h radius
                    if rx > 0.0 && ry > 0.0 && abs (rx - ry) >= 0.01 && w > 0.0 && h > 0.0 then
                        let gw = min 256 (max 2 (int (ceil w)))
                        let gh = min 256 (max 2 (int (ceil h)))
                        let gStops = stops |> List.sortBy (fun s -> s.Offset) |> List.toArray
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
                        hasImages <- true
                        emit (Rbt.Renderer.Cmd.Clip(clipPath, R.NonZero, [
                            Rbt.Renderer.Cmd.DrawImage(R.Framebuffer.ofArray pixels gw gh, R.rect 0.0 0.0 (float gw) (float gh), R.rect x y w h, true)
                        ]))
                    else
                        emit (Rbt.Renderer.Cmd.FillPath(clipPath, R.RadialGradient(R.vec2 cx cy, (max 0.0 rx) * 1.0<R.px>, stops, spread), R.NonZero))
            | 46 -> // FillConicGradient
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let fromAngle = Browser.VmWire.cmdBufReadFloat buf (p + 32)
                let atXPct = Browser.VmWire.cmdBufReadFloat buf (p + 40)
                let atYPct = Browser.VmWire.cmdBufReadFloat buf (p + 48)
                let radius = if (hdr.Flags &&& 1) <> 0 then Some (Browser.VmWire.cmdBufReadFloat buf (p + 56)) else None
                let stops = cbReadGradientStops state.Opacity buf (Browser.VmWire.cmdBufReadInt buf (p + 64)) (Browser.VmWire.cmdBufReadInt buf (p + 68))
                let cx = x + w * (atXPct / 100.0)
                let cy = y + h * (atYPct / 100.0)
                emit (Rbt.Renderer.Cmd.FillPath(gradientFillPath x y w h radius, R.ConicGradient(R.vec2 cx cy, (fromAngle - 90.0) * System.Math.PI / 180.0, stops, R.Pad), R.NonZero))
            | 47 -> // SaveLayerWithFilters
                push (FilterGroup (cbReadFilters buf (Browser.VmWire.cmdBufReadInt buf (p + 32)) (Browser.VmWire.cmdBufReadInt buf (p + 36)), cmds))
            | 48 -> // SaveLayerWithBlur
                push (FilterGroup ([ R.Blur (int (Browser.VmWire.cmdBufReadFloat buf p)) ], cmds))
            | 49 -> // FillPathWithPattern
                let pwF = Browser.VmWire.cmdBufReadFloat buf p
                let phF = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let segs = getPath (Browser.VmWire.cmdBufReadInt buf (p + 16))
                let patternCmds = translateCmdBufRange zoom buf resolveImage (p + 24) nextPos (depth + 1) |> resolveForComposition 0.0 0.0
                let backend = Rbt.Renderer.Raster.create()
                let pw = max 1 (int (System.Math.Round pwF))
                let ph = max 1 (int (System.Math.Round phF))
                backend.Init pw ph
                backend.Submit (Rbt.Renderer.Cmd.Clear (R.Color.rgba 0uy 0uy 0uy 0uy) :: patternCmds)
                let patternFb = backend.Finish()
                let sx = if float pw > 0.0 then pwF / float pw else 1.0
                let sy = if float ph > 0.0 then phF / float ph else 1.0
                let patMatrix =
                    if abs (sx - 1.0) > 1e-4 || abs (sy - 1.0) > 1e-4 then R.Matrix3x2.scale sx sy
                    else R.Matrix3x2.identity
                emit (Rbt.Renderer.Cmd.FillPath(segs, R.TilingPaint(patternFb, patMatrix, R.Repeat, R.Repeat), cbToFillRule hdr.Flags))
            | 51 -> // SaveClipPathUnion
                let auxOff = Browser.VmWire.cmdBufReadInt buf p
                let count = Browser.VmWire.cmdBufReadInt buf (p + 4)
                let mutable unionBounds : (float * float * float * float) option = None
                let b = Browser.VmWire.cmdBufAuxBase buf auxOff (count * 56)
                let mask =
                    if count <= 0 then []
                    else
                        let mutable acc = []
                        for i = count - 1 downto 0 do
                            let fp = b + i * 56
                            let segs, bounds = getPathWithBounds (Browser.VmWire.cmdBufReadAuxInt buf fp)
                            let rule = cbToFillRule (Browser.VmWire.cmdBufReadAuxInt buf (fp + 4))
                            let a = Browser.VmWire.cmdBufReadAuxFloat buf (fp + 8)
                            let bM = Browser.VmWire.cmdBufReadAuxFloat buf (fp + 16)
                            let c = Browser.VmWire.cmdBufReadAuxFloat buf (fp + 24)
                            let d = Browser.VmWire.cmdBufReadAuxFloat buf (fp + 32)
                            let e = Browser.VmWire.cmdBufReadAuxFloat buf (fp + 40)
                            let f = Browser.VmWire.cmdBufReadAuxFloat buf (fp + 48)
                            match bounds with
                            | Some (minX, minY, maxX, maxY) ->
                                let x0, y0 = a * minX + c * minY + e, bM * minX + d * minY + f
                                let x1, y1 = a * maxX + c * minY + e, bM * maxX + d * minY + f
                                let x2, y2 = a * maxX + c * maxY + e, bM * maxX + d * maxY + f
                                let x3, y3 = a * minX + c * maxY + e, bM * maxX + d * maxY + f
                                let bminX = min (min x0 x1) (min x2 x3)
                                let bminY = min (min y0 y1) (min y2 y3)
                                let bmaxX = max (max x0 x1) (max x2 x3)
                                let bmaxY = max (max y0 y1) (max y2 y3)
                                unionBounds <-
                                    match unionBounds with
                                    | None -> Some (bminX, bminY, bmaxX, bmaxY)
                                    | Some (u0, v0, u1, v1) -> Some (min u0 bminX, min v0 bminY, max u1 bmaxX, max v1 bmaxY)
                            | None -> ()
                            let fill = Rbt.Renderer.Cmd.FillPath(segs, R.Solid R.Color.white, rule)
                            let m : R.Matrix3x2 = { M11 = a; M12 = bM; M21 = c; M22 = d; DX = e; DY = f }
                            acc <- (if m = R.Matrix3x2.identity then fill else Rbt.Renderer.Cmd.Group(m, 1.0, [fill])) :: acc
                        acc
                stateShared <- true
                push (MaskGroup (mask, unionBounds, state, cmds))
            | 52 -> // TranslateViewportFixed
                push (ScrollGroup (FixedLayer, cmds))
            | 53 -> // TranslateViewportSticky
                let f = hdr.Flags
                let baseX = Browser.VmWire.cmdBufReadFloat buf p
                let baseY = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let boxW = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let boxH = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let leftOpt = if (f &&& 1) <> 0 then Some (Browser.VmWire.cmdBufReadFloat buf (p + 32)) else None
                let rightOpt = if (f &&& 2) <> 0 then Some (Browser.VmWire.cmdBufReadFloat buf (p + 40)) else None
                let topOpt = if (f &&& 4) <> 0 then Some (Browser.VmWire.cmdBufReadFloat buf (p + 48)) else None
                let bottomOpt = if (f &&& 8) <> 0 then Some (Browser.VmWire.cmdBufReadFloat buf (p + 56)) else None
                let cb = if (f &&& 16) <> 0 then Some (Browser.VmWire.cmdBufReadFloat buf (p + 64), Browser.VmWire.cmdBufReadFloat buf (p + 72), Browser.VmWire.cmdBufReadFloat buf (p + 80), Browser.VmWire.cmdBufReadFloat buf (p + 88)) else None
                let portX = Browser.VmWire.cmdBufReadFloat buf (p + 96)
                let portY = Browser.VmWire.cmdBufReadFloat buf (p + 104)
                let portW = Browser.VmWire.cmdBufReadFloat buf (p + 112)
                let portH = Browser.VmWire.cmdBufReadFloat buf (p + 120)
                push (ScrollGroup (StickyLayer (baseX, baseY, boxW, boxH, leftOpt, rightOpt, topOpt, bottomOpt, cb, portX, portY, portW, portH), cmds))
            | 54 -> // SaveMask
                let maskCmds = translateCmdBufRange zoom buf resolveImage (p + 8) nextPos (depth + 1) |> resolveForComposition 0.0 0.0
                let bounds = extractMaskBounds maskCmds
                stateShared <- true
                push (MaskGroup (maskCmds, bounds, state, cmds))
            | 55 -> // SaveBlendMode
                let mode = Browser.VmWire.cmdBufReadString buf (Browser.VmWire.cmdBufReadInt buf p)
                push (BlendGroup (toBlendMode mode, cmds))
            | 56 -> // SaveMaskLuminance
                let innerCmds = translateCmdBufRange zoom buf resolveImage (p + 8) nextPos (depth + 1) |> resolveForComposition 0.0 0.0
                let bounds = extractMaskBounds innerCmds
                let maskCmds =
                    if innerCmds.IsEmpty then []
                    else [ Rbt.Renderer.Cmd.Filtered([ R.Custom luminanceToAlphaPass ], innerCmds) ]
                stateShared <- true
                push (MaskGroup (maskCmds, bounds, state, cmds))
            | 57 -> // ApplyBackdropFilter
                let x = Browser.VmWire.cmdBufReadFloat buf p
                let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
                let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
                let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
                let radius = if (hdr.Flags &&& 1) <> 0 then Some (Browser.VmWire.cmdBufReadFloat buf (p + 32)) else None
                let filters = cbReadFilters buf (Browser.VmWire.cmdBufReadInt buf (p + 40)) (Browser.VmWire.cmdBufReadInt buf (p + 44))
                emit (Rbt.Renderer.Cmd.BackdropFilter(gradientFillPath x y w h radius, R.NonZero, filters, []))
            | Browser.VmWire.CmdOpStaticGroupBegin ->
                walk (p + 8) nextPos
            | Browser.VmWire.CmdOpScopeEnd -> ()
            | 58 -> () // Handled at top level by translateScrollableFromCmdBuf
            | other -> failwithf "Unsupported CmdBuf opcode %d" other
            pos <- nextPos

    walk startPos endPos
    closeTransforms ()
    { Nodes = finishBufferNodes cmds; HasScrollLayers = cmds.HasDynamic; HasImages = hasImages; FrameId = 0L; Patch = None; PreparedNodes = None }

/// Phase 2 entry point (per-tab isolated): translates a flat "DSL1" CmdBufSlice directly into
/// ScrollableCmds using an explicit previous frame instead of module-global `lastScrollable`.
let translateScrollableFromCmdBufWithPrev (prev: ScrollableCmds option) (zoom: float) (buf: Browser.VmWire.CmdBufSlice) (resolveImage: int -> obj) : ScrollableCmds =
    let buildPatch (x: float) (y: float) (w: float) (h: float) (bgCol: R.Color) (patchStart: int) (patchEnd: int) =
        let patchRes = translateCmdBufRange zoom buf resolveImage patchStart patchEnd 0
        buildPatchFromPrev prev (R.rect x y w h) bgCol patchRes
    if (buf.Flags &&& Browser.VmWire.CmdBufFlagIsDamagePatch) <> 0 then
        match Browser.VmWire.cmdBufReadDirtyRect buf with
        | Some (x, y, w, h) -> buildPatch x y w h (cbToColor buf.Background) 0 buf.CmdLen
        | None ->
            let fid = allocFrameId ()
            let inner = translateCmdBufRange zoom buf resolveImage 0 buf.CmdLen 0
            { inner with FrameId = fid; Patch = None }
    elif buf.CmdLen >= 8 then
        let hdr = Browser.VmWire.cmdBufReadHeader buf 0
        if hdr.OpCode = 58 && 8 + hdr.ByteLen = buf.CmdLen then
            let p = 8
            let x = Browser.VmWire.cmdBufReadFloat buf p
            let y = Browser.VmWire.cmdBufReadFloat buf (p + 8)
            let w = Browser.VmWire.cmdBufReadFloat buf (p + 16)
            let h = Browser.VmWire.cmdBufReadFloat buf (p + 24)
            let bg = cbToColor (Browser.VmWire.cmdBufReadColor buf (p + 32))
            buildPatch x y w h bg (p + 40) buf.CmdLen
        else
            let fid = allocFrameId ()
            let inner = translateCmdBufRange zoom buf resolveImage 0 buf.CmdLen 0
            { inner with FrameId = fid; Patch = None }
    else
        let fid = allocFrameId ()
        { Nodes = []; HasScrollLayers = false; HasImages = false; FrameId = fid; Patch = None; PreparedNodes = None }

/// Phase 2 entry point: translates a flat "DSL1" CmdBufSlice directly into ScrollableCmds
/// with zero intermediate DrawOp or DrawOp list allocations.
let translateScrollableFromCmdBuf (zoom: float) (buf: Browser.VmWire.CmdBufSlice) (resolveImage: int -> obj) : ScrollableCmds =
    let prev =
        match lastScrollable with
        | Some (prevZoom, p) when prevZoom = zoom -> Some p
        | _ -> None
    let res = translateScrollableFromCmdBufWithPrev prev zoom buf resolveImage
    lastScrollable <- Some (zoom, res)
    res

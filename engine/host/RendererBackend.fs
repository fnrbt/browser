/// Execute DrawOps by translating to Rbt.Renderer.Cmd lists
/// This replaces SkiaBackend for rendering via the custom renderer
module Browser.RendererBackend

open Browser.DrawOp

// Module abbreviation to avoid name conflicts with DrawOp's Color, FillRule, Filter, etc.
module R = Rbt.Renderer.Types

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

let private toGradientStops (stops: (float * DrawOp.Color) list) : R.GradientStop list =
    stops |> List.map (fun (offset, c) -> { R.Offset = offset; R.StopColor = toColor c })

// ============================================================================
// SVG path cache
// ============================================================================

let private pathCache = System.Collections.Generic.Dictionary<string, R.PathSeg list>()
let private pathCacheMaxEntries = 1024

let private parseSvgPath (data: string) : R.PathSeg list =
    match pathCache.TryGetValue(data) with
    | true, segs -> segs
    | _ ->
        if pathCache.Count >= pathCacheMaxEntries then
            pathCache.Clear()
        let segs = Rbt.Renderer.SvgPath.parse data
        pathCache.[data] <- segs
        segs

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
    let cx = x + w / 2.0
    let cy = y + h / 2.0
    let diagonal = sqrt (w * w + h * h) / 2.0
    let p0 = R.vec2 (cx - diagonal * cos radians) (cy - diagonal * sin radians)
    let p1 = R.vec2 (cx + diagonal * cos radians) (cy + diagonal * sin radians)
    (p0, p1)

// ============================================================================
// Font resolution
// ============================================================================

let mutable private loadedFont: Rbt.Renderer.Text.FontData option = None

/// Glyphs of a variable face drawn away from its default instance, as one filled path of their
/// outlines at the weight's coordinate (Browser.FontCache.instanceOutline); None for every other
/// face, which the renderer draws as glyphs.
let private instanceGlyphPath (face: int) (weight: int) (fontSize: float) (glyphIds: uint16[]) (positions: (float * float)[]) : R.PathSeg list option =
    match Browser.FontCache.instanceOutline face weight with
    | Some outline ->
        let scale = fontSize / Browser.FontCache.unitsPerEm face
        Some [ for i in 0 .. glyphIds.Length - 1 do
                 let (gx, gy) = positions.[i]
                 for seg in outline (int glyphIds.[i]) do
                     yield Rbt.Renderer.Text.translatePathSeg gx gy scale seg ]
    | None -> None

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

/// Translate a list of DrawOps into a Rbt.Renderer.Cmd list
let rec translate (ops: DrawOp list) : Rbt.Renderer.Cmd list =
    let state = createState()
    let stateStack = System.Collections.Generic.Stack<RenderState>()
    let cmds = ResizeArray<Rbt.Renderer.Cmd>()

    // For nested clip/layer tracking
    let clipStack = System.Collections.Generic.Stack<ResizeArray<Rbt.Renderer.Cmd>>()
    let clipShapeStack = System.Collections.Generic.Stack<R.PathSeg list>()
    let layerStack = System.Collections.Generic.Stack<ResizeArray<Rbt.Renderer.Cmd> * DrawOp.Filter list>()

    // Transform tracking: stack of (transform, commandBuffer) for Save/Restore pairs with transforms
    let transformStack = System.Collections.Generic.Stack<R.Matrix3x2 * ResizeArray<Rbt.Renderer.Cmd>>()
    let mutable currentTransform = R.Matrix3x2.identity

    let output () =
        if transformStack.Count > 0 then snd (transformStack.Peek())
        elif clipStack.Count > 0 then clipStack.Peek()
        else cmds

    let emit cmd = (output()).Add(cmd)
    // An image under the current opacity: nothing at 0, an opacity filter below 1.
    let emitImage cmd =
        if state.Opacity <= 0.0 then ()
        elif state.Opacity < 1.0 then emit (Rbt.Renderer.Cmd.Filtered([ R.OpacityFilter state.Opacity ], [ cmd ]))
        else emit cmd

    for op in ops do
        match op with
        | Save ->
            stateStack.Push(copyState state)
            // Push transform context: save current transform and start a new command buffer
            transformStack.Push(currentTransform, ResizeArray<Rbt.Renderer.Cmd>())

        | Restore ->
            if stateStack.Count > 0 then
                let s = stateStack.Pop()
                state.FillColor <- s.FillColor
                state.StrokeColor <- s.StrokeColor
                state.LineWidth <- s.LineWidth
                state.StrokeCap <- s.StrokeCap
                state.StrokeJoin <- s.StrokeJoin
                state.DashArray <- s.DashArray
                state.DashOffset <- s.DashOffset
                state.Opacity <- s.Opacity
                state.FontFamilies <- s.FontFamilies
                state.FontSize <- s.FontSize
                state.FontWeight <- s.FontWeight
                state.FontItalic <- s.FontItalic
            // Pop transform context and wrap in Group if non-identity
            if transformStack.Count > 0 then
                let (savedTransform, buffer) = transformStack.Pop()
                let childCmds = buffer |> Seq.toList
                if currentTransform <> savedTransform && childCmds.Length > 0 then
                    // Compute relative transform (savedTransform^-1 * currentTransform)
                    let relTransform =
                        if savedTransform = R.Matrix3x2.identity then currentTransform
                        else R.Matrix3x2.multiply currentTransform (R.Matrix3x2.inverse savedTransform)
                    emit (Rbt.Renderer.Cmd.Group(relTransform, 1.0, childCmds))
                else
                    for cmd in childCmds do emit cmd
                currentTransform <- savedTransform

        | Translate(tx, ty) ->
            currentTransform <- R.Matrix3x2.multiply (R.Matrix3x2.translate tx ty) currentTransform
        | Rotate angle ->
            currentTransform <- R.Matrix3x2.multiply (R.Matrix3x2.rotate (angle * System.Math.PI / 180.0)) currentTransform
        | Scale(sx, sy) ->
            currentTransform <- R.Matrix3x2.multiply (R.Matrix3x2.scale sx sy) currentTransform
        | Skew(_, _) -> ()
        | ConcatMatrix(a, b, c, d, e, f) ->
            currentTransform <- R.Matrix3x2.multiply { M11 = a; M12 = b; M21 = c; M22 = d; DX = e; DY = f } currentTransform

        | SetFillColor c ->
            state.FillColor <- toColor c

        | SetStrokeColor c ->
            state.StrokeColor <- toColor c

        | SetLineWidth w ->
            state.LineWidth <- w

        | SetStrokeCap cap ->
            state.StrokeCap <-
                match cap with
                | "round" -> R.Round
                | "square" -> R.Square
                | _ -> R.Butt

        | SetStrokeJoin join ->
            state.StrokeJoin <-
                match join with
                | "round" -> R.RoundJoin
                | "bevel" -> R.Bevel
                | _ -> R.Miter

        | SetStrokeDashArray(pattern, offset) ->
            state.DashArray <- pattern |> List.map (fun v -> v * 1.0<R.px>)
            state.DashOffset <- offset * 1.0<R.px>

        | SetOpacity opacity ->
            state.Opacity <- opacity

        | SaveClip(x, y, w, h) ->
            let inner = ResizeArray<Rbt.Renderer.Cmd>()
            clipStack.Push(inner)
            clipShapeStack.Push(rectPath x y w h)
            stateStack.Push(copyState state)

        | SaveClipPath pathData ->
            let inner = ResizeArray<Rbt.Renderer.Cmd>()
            clipStack.Push(inner)
            clipShapeStack.Push(parseSvgPath pathData)
            stateStack.Push(copyState state)

        | RestoreClip ->
            if clipStack.Count > 0 then
                let inner = clipStack.Pop()
                let clipPath = if clipShapeStack.Count > 0 then clipShapeStack.Pop() else rectPath 0.0 0.0 99999.0 99999.0
                let clipCmds = Seq.toList inner
                emit (Rbt.Renderer.Cmd.Clip(clipPath, R.NonZero, clipCmds))
                if stateStack.Count > 0 then
                    let s = stateStack.Pop()
                    state.FillColor <- s.FillColor
                    state.StrokeColor <- s.StrokeColor
                    state.LineWidth <- s.LineWidth
                    state.Opacity <- s.Opacity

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
                let style = { makeStrokeStyle state with DashArray = [10.0<R.px>; 5.0<R.px>] }
                emit (Rbt.Renderer.Cmd.StrokePath([R.MoveTo(R.vec2 x1 y1); R.LineTo(R.vec2 x2 y2)], style))
            | DrawOp.Dotted ->
                let style = { makeStrokeStyle state with DashArray = [2.0<R.px>; 3.0<R.px>] }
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
            let paint = R.LinearGradient(R.vec2 x1 y1, R.vec2 x2 y2, toGradientStops stops, spread)
            emit (Rbt.Renderer.Cmd.FillPath(segs, paint, toFillRule fillRule))

        | FillPathWithRadialGradient(pathData, fillRule, cx, cy, r, fx, fy, stops, repeating) ->
            let segs = parseSvgPath pathData
            let spread = if repeating then R.Repeat else R.Pad
            let paint = R.FocalRadialGradient(R.vec2 cx cy, r * 1.0<R.px>, R.vec2 fx fy, toGradientStops stops, spread)
            emit (Rbt.Renderer.Cmd.FillPath(segs, paint, toFillRule fillRule))

        | FillPathWithConicGradient(pathData, fillRule, fromAngle, cx, cy, stops, repeating) ->
            let segs = parseSvgPath pathData
            let startAngle = (fromAngle - 90.0) * System.Math.PI / 180.0
            let spread = if repeating then R.Repeat else R.Pad
            let paint = R.ConicGradient(R.vec2 cx cy, startAngle, toGradientStops stops, spread)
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
          match instanceGlyphPath face weight fontSize glyphIds positions with
          | Some path -> emit (Rbt.Renderer.Cmd.FillPath(path, R.Solid color, R.NonZero))
          | None ->
            let font = Browser.FontCache.fontData face |> Option.defaultWith getFont
            let glyphs =
                [| for i in 0 .. glyphIds.Length - 1 do
                    let (gx, gy) = positions.[i]
                    yield { Rbt.Renderer.Text.GlyphId = int glyphIds.[i]
                            Rbt.Renderer.Text.X = gx
                            Rbt.Renderer.Text.Y = gy
                            Rbt.Renderer.Text.XAdv = 0.0 } |]
            let run : Rbt.Renderer.Text.GlyphRun = {
                Font = font
                FontSize = fontSize
                Glyphs = glyphs
                Direction = Rbt.Shaper.Shaper.LeftToRight
            }
            emit (Rbt.Renderer.Cmd.DrawGlyphs(R.vec2 0.0 0.0, [run], R.Solid color))

        | SetFont(families, size, weight, italic) ->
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

        // A sharp, unshifted inset shadow (inset 0 0 0 Npx: a stroke drawn inside the box) is a ring:
        // the box minus the box shrunk by the spread, filled even-odd (react.dev's secondary button,
        // box-shadow: inset 0 0 0 1px on a border-radius: 9999px pill, was drawn as a filled square).
        // Radii larger than half the box are clamped, as CSS does when they overlap. Blurred or
        // shifted inset shadows stay with the renderer.
        | DrawBoxShadow(x, y, w, h, offsetX, offsetY, blur, spread, color, true, radius)
            when blur <= 0.0 && offsetX = 0.0 && offsetY = 0.0 && spread > 0.0 ->
            let c = applyOpacity state.Opacity (toColor color)
            let clampR (r: float) (bw: float) (bh: float) = max 0.0 (min r (min bw bh / 2.0))
            let r = radius |> Option.defaultValue 0.0
            let outer = gradientFillPath x y w h (Some (clampR r w h))
            let iw, ih = w - 2.0 * spread, h - 2.0 * spread
            let ring =
                if iw <= 0.0 || ih <= 0.0 then outer
                else outer @ gradientFillPath (x + spread) (y + spread) iw ih (Some (clampR (max 0.0 (r - spread)) iw ih))
            emit (Rbt.Renderer.Cmd.FillPath(ring, R.Solid c, R.EvenOdd))

        | DrawBoxShadow(x, y, w, h, offsetX, offsetY, blur, spread, color, inset, radius) ->
            let c = toColor color
            let cr = radius |> Option.map (fun r -> r * 1.0<R.px>)
            emit (Rbt.Renderer.Cmd.BoxShadow(R.rect x y w h, offsetX, offsetY, int blur, spread * 1.0<R.px>, c, inset, cr))

        | DrawTextShadow(text, x, y, offsetX, offsetY, blur, color) ->
            let font = getFont()
            let c = toColor color
            let runs = Rbt.Renderer.Text.layout font state.FontSize text
            emit (Rbt.Renderer.Cmd.Filtered(
                [R.DropShadow(offsetX, offsetY, int blur, c)],
                [Rbt.Renderer.Cmd.DrawGlyphs(R.vec2 x y, runs, R.Solid c)]))

        | DrawTextShadowGlyphs(glyphIds, positions, face, fontSize, weight, _italic, offsetX, offsetY, blur, color) ->
          match instanceGlyphPath face weight fontSize glyphIds positions with
          | Some path ->
            let c = toColor color
            emit (Rbt.Renderer.Cmd.Filtered(
                [R.DropShadow(offsetX, offsetY, int blur, c)],
                [Rbt.Renderer.Cmd.FillPath(path, R.Solid c, R.NonZero)]))
          | None ->
            // The glyph ids are the face's: drawn with it (it used to be the default face).
            let font = Browser.FontCache.fontData face |> Option.defaultWith getFont
            let c = toColor color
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
            let paint = R.LinearGradient(p0, p1, toGradientStops stops, spread)
            emit (Rbt.Renderer.Cmd.FillPath(gradientFillPath x y w h radius, paint, R.NonZero))

        | FillRadialGradient(x, y, w, h, cx, cy, r, stops, radius, repeating) ->
            let spread = if repeating then R.Repeat else R.Pad
            let paint = R.RadialGradient(R.vec2 cx cy, (max 0.0 r) * 1.0<R.px>, toGradientStops stops, spread)
            emit (Rbt.Renderer.Cmd.FillPath(gradientFillPath x y w h radius, paint, R.NonZero))

        | FillConicGradient(x, y, w, h, fromAngle, atXPct, atYPct, stops, radius, _repeating) ->
            let cx = x + w * (atXPct / 100.0)
            let cy = y + h * (atYPct / 100.0)
            let startAngle = (fromAngle - 90.0) * System.Math.PI / 180.0
            let paint = R.ConicGradient(R.vec2 cx cy, startAngle, toGradientStops stops, R.Pad)
            emit (Rbt.Renderer.Cmd.FillPath(gradientFillPath x y w h radius, paint, R.NonZero))

        | SaveLayerWithFilters(_x, _y, _w, _h, filters) ->
            let inner = ResizeArray<Rbt.Renderer.Cmd>()
            layerStack.Push(inner, filters)
            clipStack.Push(inner)
            clipShapeStack.Push(rectPath 0.0 0.0 99999.0 99999.0)

        | SaveLayerWithBlur blurRadius ->
            let inner = ResizeArray<Rbt.Renderer.Cmd>()
            layerStack.Push(inner, [DrawOp.FilterBlur blurRadius])
            clipStack.Push(inner)
            clipShapeStack.Push(rectPath 0.0 0.0 99999.0 99999.0)

        | FillPathWithPattern(pathData, fillRule, patternOps, patternWidth, patternHeight) ->
            let segs = parseSvgPath pathData
            let patternCmds = translate patternOps
            let backend = Rbt.Renderer.Raster.create()
            backend.Init (int patternWidth) (int patternHeight)
            backend.Submit patternCmds
            let patternFb = backend.Finish()
            let paint = R.TilingPaint(patternFb, R.Matrix3x2.identity, R.Repeat, R.Repeat)
            emit (Rbt.Renderer.Cmd.FillPath(segs, paint, toFillRule fillRule))

        | RestoreLayer ->
            if layerStack.Count > 0 then
                let (inner, filters) = layerStack.Pop()
                if clipStack.Count > 0 then clipStack.Pop() |> ignore
                if clipShapeStack.Count > 0 then clipShapeStack.Pop() |> ignore
                let rendererFilters = filters |> List.map toFilter
                emit (Rbt.Renderer.Cmd.Filtered(rendererFilters, Seq.toList inner))

    Seq.toList cmds

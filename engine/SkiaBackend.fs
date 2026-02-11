/// Execute DrawOps with SkiaSharp
module Browser.SkiaBackend

open SkiaSharp
open Browser.DrawOp

/// Default fonts for generic families (platform-specific)
let genericFontDefaults : System.Collections.Generic.IDictionary<string, string list> =
    dict [
        "sans-serif", ["Arial"; "Helvetica"; "DejaVu Sans"; "Liberation Sans"]
        "serif", ["Times New Roman"; "Times"; "DejaVu Serif"; "Liberation Serif"]
        "monospace", ["Courier New"; "Courier"; "DejaVu Sans Mono"; "Liberation Mono"]
        "cursive", ["Comic Sans MS"; "Apple Chancery"; "URW Chancery L"]
        "fantasy", ["Impact"; "Copperplate"; "Desdemona"]
    ]

/// Try to match a font family using SKFontManager
let tryMatchFont (familyName: string) (fontStyle: SKFontStyle) : SKTypeface option =
    let typeface = SKTypeface.FromFamilyName(familyName, fontStyle)
    // Check if we got a valid typeface (not null and family name matches)
    if typeface <> null && typeface.FamilyName <> null then
        Some typeface
    else
        None

/// Find first available font from fallback chain
let findAvailableFont (families: string list) (fontStyle: SKFontStyle) : SKTypeface =
    let rec tryFonts (fonts: string list) : SKTypeface =
        match fonts with
        | [] ->
            // Last resort: use default typeface
            SKTypeface.Default
        | family :: rest ->
            let familyName = family.Trim()

            // Check if it's a generic family
            if genericFontDefaults.ContainsKey(familyName.ToLowerInvariant()) then
                // Try each default for this generic family
                let defaults = genericFontDefaults.[familyName.ToLowerInvariant()]
                match tryFonts defaults with  // defaults is already a list
                | tf when tf <> SKTypeface.Default -> tf
                | _ -> tryFonts rest
            else
                // Try specific font name
                match tryMatchFont familyName fontStyle with
                | Some tf -> tf
                | None -> tryFonts rest

    tryFonts families

type Context = {
    Canvas: SKCanvas
    Paint: SKPaint
    mutable Font: SKFont
    mutable Typeface: SKTypeface
    FontCache: System.Collections.Generic.Dictionary<string * int * bool, SKFont>
}

/// Execute a single draw operation
let rec execute (ctx: Context) (op: DrawOp) =
    match op with
    | Save ->
        ctx.Canvas.Save() |> ignore

    | Restore ->
        ctx.Canvas.Restore()

    | Translate (x, y) ->
        ctx.Canvas.Translate(float32 x, float32 y)

    | Rotate degrees ->
        ctx.Canvas.RotateDegrees(float32 degrees)

    | Scale (x, y) ->
        ctx.Canvas.Scale(float32 x, float32 y)

    | Skew (x, y) ->
        ctx.Canvas.Skew(float32 x, float32 y)

    | ConcatMatrix (a, b, c, d, e, f) ->
        // CSS matrix(a,b,c,d,e,f) represents:
        // | a c e |
        // | b d f |
        // | 0 0 1 |
        // SKMatrix uses: ScaleX=a, SkewX=c, TransX=e, SkewY=b, ScaleY=d, TransY=f
        let matrix = new SKMatrix(float32 a, float32 c, float32 e, float32 b, float32 d, float32 f, 0.0f, 0.0f, 1.0f)
        ctx.Canvas.Concat(ref matrix)

    | SetFillColor c ->
        ctx.Paint.Color <- new SKColor(c.R, c.G, c.B, c.A)

    | SetStrokeColor c ->
        ctx.Paint.Color <- new SKColor(c.R, c.G, c.B, c.A)
        ctx.Paint.Style <- SKPaintStyle.Stroke

    | SetLineWidth w ->
        ctx.Paint.StrokeWidth <- float32 w

    | SetStrokeCap cap ->
        ctx.Paint.StrokeCap <-
            match cap with
            | "round" -> SKStrokeCap.Round
            | "square" -> SKStrokeCap.Square
            | _ -> SKStrokeCap.Butt  // "butt" or default

    | SetStrokeJoin join ->
        ctx.Paint.StrokeJoin <-
            match join with
            | "round" -> SKStrokeJoin.Round
            | "bevel" -> SKStrokeJoin.Bevel
            | _ -> SKStrokeJoin.Miter  // "miter" or default

    | SetStrokeDashArray (pattern, offset) ->
        if pattern.IsEmpty then
            ctx.Paint.PathEffect <- null
        else
            let floatPattern = pattern |> List.map float32 |> Array.ofList
            ctx.Paint.PathEffect <- SKPathEffect.CreateDash(floatPattern, float32 offset)

    | SetOpacity opacity ->
        // Multiply current alpha by opacity
        let currentColor = ctx.Paint.Color
        let newAlpha = byte (float currentColor.Alpha * opacity)
        ctx.Paint.Color <- new SKColor(currentColor.Red, currentColor.Green, currentColor.Blue, newAlpha)

    | SaveClip (x, y, w, h) ->
        ctx.Canvas.Save() |> ignore
        let rect = SKRect.Create(float32 x, float32 y, float32 w, float32 h)
        ctx.Canvas.ClipRect(rect)

    | SaveClipPath pathData ->
        ctx.Canvas.Save() |> ignore
        use path = SKPath.ParseSvgPathData(pathData)
        if path <> null then
            ctx.Canvas.ClipPath(path)

    | RestoreClip ->
        ctx.Canvas.Restore()

    | FillRect (x, y, w, h) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        ctx.Canvas.DrawRect(float32 x, float32 y, float32 w, float32 h, ctx.Paint)

    | StrokeRect (x, y, w, h) ->
        ctx.Paint.Style <- SKPaintStyle.Stroke
        ctx.Canvas.DrawRect(float32 x, float32 y, float32 w, float32 h, ctx.Paint)

    | FillRoundRect (x, y, w, h, radius) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        let rect = SKRect.Create(float32 x, float32 y, float32 w, float32 h)
        let rrect = new SKRoundRect(rect, float32 radius, float32 radius)
        ctx.Canvas.DrawRoundRect(rrect, ctx.Paint)

    | FillRoundRectPerCorner (x, y, w, h, topLeft, topRight, bottomRight, bottomLeft) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        let rect = SKRect.Create(float32 x, float32 y, float32 w, float32 h)
        let rrect = new SKRoundRect()
        rrect.SetRectRadii(rect, [|
            new SKPoint(float32 topLeft, float32 topLeft)        // top-left
            new SKPoint(float32 topRight, float32 topRight)      // top-right
            new SKPoint(float32 bottomRight, float32 bottomRight) // bottom-right
            new SKPoint(float32 bottomLeft, float32 bottomLeft)  // bottom-left
        |])
        ctx.Canvas.DrawRoundRect(rrect, ctx.Paint)

    | StrokeRoundRect (x, y, w, h, radius) ->
        ctx.Paint.Style <- SKPaintStyle.Stroke
        let rect = SKRect.Create(float32 x, float32 y, float32 w, float32 h)
        let rrect = new SKRoundRect(rect, float32 radius, float32 radius)
        ctx.Canvas.DrawRoundRect(rrect, ctx.Paint)

    | DrawLine (x1, y1, x2, y2, lineStyle) ->
        ctx.Paint.Style <- SKPaintStyle.Stroke

        // Apply line style
        match lineStyle with
        | DrawOp.Solid ->
            ctx.Paint.PathEffect <- null
            ctx.Canvas.DrawLine(float32 x1, float32 y1, float32 x2, float32 y2, ctx.Paint)

        | DrawOp.Dashed ->
            // Dashed pattern: 10px dash, 5px gap
            use dashEffect = SKPathEffect.CreateDash([| 10.0f; 5.0f |], 0.0f)
            ctx.Paint.PathEffect <- dashEffect
            ctx.Canvas.DrawLine(float32 x1, float32 y1, float32 x2, float32 y2, ctx.Paint)
            ctx.Paint.PathEffect <- null

        | DrawOp.Dotted ->
            // Dotted pattern: 2px dot, 3px gap
            use dotEffect = SKPathEffect.CreateDash([| 2.0f; 3.0f |], 0.0f)
            ctx.Paint.PathEffect <- dotEffect
            ctx.Canvas.DrawLine(float32 x1, float32 y1, float32 x2, float32 y2, ctx.Paint)
            ctx.Paint.PathEffect <- null

        | DrawOp.Double ->
            // Double line: draw two parallel lines
            ctx.Paint.PathEffect <- null
            let lineWidth = ctx.Paint.StrokeWidth
            let gap = lineWidth

            // Determine if horizontal or vertical
            if abs (y2 - y1) < 0.1 then
                // Horizontal line
                ctx.Canvas.DrawLine(float32 x1, float32 y1, float32 x2, float32 y2, ctx.Paint)
                ctx.Canvas.DrawLine(float32 x1, float32 (y1 + float gap), float32 x2, float32 (y2 + float gap), ctx.Paint)
            else
                // Vertical line
                ctx.Canvas.DrawLine(float32 x1, float32 y1, float32 x2, float32 y2, ctx.Paint)
                ctx.Canvas.DrawLine(float32 (x1 + float gap), float32 y1, float32 (x2 + float gap), float32 y2, ctx.Paint)

        | DrawOp.Wavy ->
            // Wavy line: approximate with a sine wave path
            ctx.Paint.PathEffect <- null
            use path = new SKPath()
            let amplitude = 2.0f
            let wavelength = 6.0f
            let mutable xPos = float32 x1
            path.MoveTo(xPos, float32 y1)
            while xPos < float32 x2 do
                let nextX = min (xPos + wavelength / 2.0f) (float32 x2)
                let yOffset = if int ((xPos - float32 x1) / (wavelength / 2.0f)) % 2 = 0 then amplitude else -amplitude
                path.QuadTo(xPos + wavelength / 4.0f, float32 y1 + yOffset, nextX, float32 y1)
                xPos <- nextX
            ctx.Canvas.DrawPath(path, ctx.Paint)

    | FillCircle (x, y, radius) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        ctx.Canvas.DrawCircle(float32 x, float32 y, float32 radius, ctx.Paint)

    | StrokeCircle (x, y, radius) ->
        ctx.Paint.Style <- SKPaintStyle.Stroke
        ctx.Canvas.DrawCircle(float32 x, float32 y, float32 radius, ctx.Paint)

    | FillEllipse (cx, cy, rx, ry) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        let rect = SKRect.Create(float32 (cx - rx), float32 (cy - ry), float32 (rx * 2.0), float32 (ry * 2.0))
        ctx.Canvas.DrawOval(rect, ctx.Paint)

    | StrokeEllipse (cx, cy, rx, ry) ->
        ctx.Paint.Style <- SKPaintStyle.Stroke
        let rect = SKRect.Create(float32 (cx - rx), float32 (cy - ry), float32 (rx * 2.0), float32 (ry * 2.0))
        ctx.Canvas.DrawOval(rect, ctx.Paint)

    | FillPolygon points ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        use path = new SKPath()
        match points with
        | [] -> ()
        | (x, y) :: rest ->
            path.MoveTo(float32 x, float32 y)
            for (px, py) in rest do
                path.LineTo(float32 px, float32 py)
            path.Close()
            ctx.Canvas.DrawPath(path, ctx.Paint)

    | StrokePolygon points ->
        ctx.Paint.Style <- SKPaintStyle.Stroke
        use path = new SKPath()
        match points with
        | [] -> ()
        | (x, y) :: rest ->
            path.MoveTo(float32 x, float32 y)
            for (px, py) in rest do
                path.LineTo(float32 px, float32 py)
            path.Close()
            ctx.Canvas.DrawPath(path, ctx.Paint)

    | StrokePolyline points ->
        ctx.Paint.Style <- SKPaintStyle.Stroke
        use path = new SKPath()
        match points with
        | [] -> ()
        | (x, y) :: rest ->
            path.MoveTo(float32 x, float32 y)
            for (px, py) in rest do
                path.LineTo(float32 px, float32 py)
            // Don't close - polyline is open
            ctx.Canvas.DrawPath(path, ctx.Paint)

    | FillPath (pathData, fillRule) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        use path = SKPath.ParseSvgPathData(pathData)
        if path <> null then
            path.FillType <- match fillRule with
                             | DrawOp.NonZero -> SKPathFillType.Winding
                             | DrawOp.EvenOdd -> SKPathFillType.EvenOdd
            ctx.Canvas.DrawPath(path, ctx.Paint)

    | FillPathWithLinearGradient (pathData, fillRule, x1, y1, x2, y2, stops) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        use path = SKPath.ParseSvgPathData(pathData)
        if path <> null then
            path.FillType <- match fillRule with
                             | DrawOp.NonZero -> SKPathFillType.Winding
                             | DrawOp.EvenOdd -> SKPathFillType.EvenOdd
            let colors = stops |> List.map (fun (_, c) -> new SKColor(c.R, c.G, c.B, c.A)) |> Array.ofList
            let positions = stops |> List.map (fun (p, _) -> float32 p) |> Array.ofList
            use shader = SKShader.CreateLinearGradient(
                new SKPoint(float32 x1, float32 y1),
                new SKPoint(float32 x2, float32 y2),
                colors, positions, SKShaderTileMode.Clamp)
            let oldShader = ctx.Paint.Shader
            ctx.Paint.Shader <- shader
            ctx.Canvas.DrawPath(path, ctx.Paint)
            ctx.Paint.Shader <- oldShader

    | FillPathWithRadialGradient (pathData, fillRule, cx, cy, r, fx, fy, stops) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        use path = SKPath.ParseSvgPathData(pathData)
        if path <> null then
            path.FillType <- match fillRule with
                             | DrawOp.NonZero -> SKPathFillType.Winding
                             | DrawOp.EvenOdd -> SKPathFillType.EvenOdd
            let colors = stops |> List.map (fun (_, c) -> new SKColor(c.R, c.G, c.B, c.A)) |> Array.ofList
            let positions = stops |> List.map (fun (p, _) -> float32 p) |> Array.ofList
            // Two-point radial: center point with radius, focal point (fx, fy)
            use shader = SKShader.CreateTwoPointConicalGradient(
                new SKPoint(float32 fx, float32 fy), 0.0f,
                new SKPoint(float32 cx, float32 cy), float32 r,
                colors, positions, SKShaderTileMode.Clamp)
            let oldShader = ctx.Paint.Shader
            ctx.Paint.Shader <- shader
            ctx.Canvas.DrawPath(path, ctx.Paint)
            ctx.Paint.Shader <- oldShader

    | StrokePath pathData ->
        ctx.Paint.Style <- SKPaintStyle.Stroke
        use path = SKPath.ParseSvgPathData(pathData)
        if path <> null then
            ctx.Canvas.DrawPath(path, ctx.Paint)

    | FillText (text, x, y) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        ctx.Canvas.DrawText(text, float32 x, float32 y, ctx.Font, ctx.Paint)

    | DrawGlyphs (glyphIds, positions, families, size, weight, italic, _fallbackText) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        // Set up the correct font for this draw call
        execute ctx (SetFont (families, size, weight, italic))
        let builder = new SKTextBlobBuilder()
        let run = builder.AllocatePositionedRun(ctx.Font, glyphIds.Length)
        let glyphSpan = run.GetGlyphSpan()
        let posSpan = run.GetPositionSpan()
        for i in 0 .. glyphIds.Length - 1 do
            glyphSpan.[i] <- glyphIds.[i]
            let (px, py) = positions.[i]
            posSpan.[i] <- SKPoint(float32 px, float32 py)
        use blob = builder.Build()
        if blob <> null then
            ctx.Canvas.DrawText(blob, 0.0f, 0.0f, ctx.Paint)

    | SetFont (families, size, weight, italic) ->
        // Create cache key from first family in chain + weight + italic
        // (Using first family as key since fallback is deterministic)
        let cacheKey = (String.concat "," families, weight, italic)

        match ctx.FontCache.TryGetValue(cacheKey) with
        | (true, cachedFont) ->
            // Use cached font, just update size
            cachedFont.Size <- float32 size
            ctx.Font <- cachedFont
        | (false, _) ->
            // Create new font with proper style
            let fontWeight =
                if weight >= 700 then SKFontStyleWeight.Bold
                elif weight >= 600 then SKFontStyleWeight.SemiBold
                elif weight >= 500 then SKFontStyleWeight.Medium
                elif weight <= 300 then SKFontStyleWeight.Light
                else SKFontStyleWeight.Normal

            let fontSlant = if italic then SKFontStyleSlant.Italic else SKFontStyleSlant.Upright
            let fontStyle = new SKFontStyle(fontWeight, SKFontStyleWidth.Normal, fontSlant)

            // Find first available font from fallback chain
            let typeface = findAvailableFont families fontStyle

            let font = new SKFont(typeface, float32 size)
            font.Edging <- SKFontEdging.Antialias

            // Cache it
            ctx.FontCache.[cacheKey] <- font
            ctx.Font <- font

    | DrawImage (x, y, w, h, fb) ->
        ctx.Paint.Style <- SKPaintStyle.Fill
        let info = SKImageInfo(fb.W, fb.H, SKColorType.Bgra8888, SKAlphaType.Premul)
        use skBitmap = new SKBitmap(info)
        use pin = fb.Px.Pin()
        let ptr = Microsoft.FSharp.NativeInterop.NativePtr.toNativeInt (Microsoft.FSharp.NativeInterop.NativePtr.ofVoidPtr<byte> (pin.Pointer))
        skBitmap.InstallPixels(info, ptr, fb.W * 4) |> ignore
        let src = SKRect.Create(0.0f, 0.0f, float32 fb.W, float32 fb.H)
        let dest = SKRect.Create(float32 x, float32 y, float32 w, float32 h)
        ctx.Canvas.DrawBitmap(skBitmap, src, dest, ctx.Paint)

    | DrawBoxShadow (x, y, w, h, offsetX, offsetY, blur, spread, color, inset, radius) ->
        // Create shadow using SKImageFilter
        if not inset then
            // Outer shadow
            use shadowPaint = new SKPaint()
            shadowPaint.IsAntialias <- true
            shadowPaint.Style <- SKPaintStyle.Fill
            shadowPaint.Color <- new SKColor(color.R, color.G, color.B, color.A)

            // Create drop shadow filter
            use shadowFilter = SKImageFilter.CreateDropShadow(
                float32 offsetX, float32 offsetY,
                float32 (blur / 2.0), float32 (blur / 2.0),  // Sigma is half blur radius
                new SKColor(color.R, color.G, color.B, color.A))
            shadowPaint.ImageFilter <- shadowFilter

            // Draw shadow shape (adjusted for spread)
            let shadowX = float32 (x - spread)
            let shadowY = float32 (y - spread)
            let shadowW = float32 (w + spread * 2.0)
            let shadowH = float32 (h + spread * 2.0)

            match radius with
            | Some r when r > 0.0 ->
                let rect = SKRect.Create(shadowX, shadowY, shadowW, shadowH)
                let rrect = new SKRoundRect(rect, float32 r, float32 r)
                ctx.Canvas.DrawRoundRect(rrect, shadowPaint)
            | _ ->
                ctx.Canvas.DrawRect(shadowX, shadowY, shadowW, shadowH, shadowPaint)
        // Inset shadows not yet implemented (complex - requires clipping)

    | DrawTextShadow (text, x, y, offsetX, offsetY, blur, color) ->
        // Draw text shadow by rendering text with shadow filter
        use shadowPaint = new SKPaint()
        shadowPaint.IsAntialias <- true
        shadowPaint.Style <- SKPaintStyle.Fill
        shadowPaint.Color <- new SKColor(color.R, color.G, color.B, color.A)

        use shadowFilter = SKImageFilter.CreateDropShadow(
            float32 offsetX, float32 offsetY,
            float32 (blur / 2.0), float32 (blur / 2.0),
            new SKColor(color.R, color.G, color.B, color.A))
        shadowPaint.ImageFilter <- shadowFilter

        ctx.Canvas.DrawText(text, float32 x, float32 y, ctx.Font, shadowPaint)

    | DrawTextShadowGlyphs (glyphIds, positions, families, size, weight, italic, offsetX, offsetY, blur, color) ->
        // Set up font for glyph rendering
        execute ctx (SetFont (families, size, weight, italic))
        use shadowPaint = new SKPaint()
        shadowPaint.IsAntialias <- true
        shadowPaint.Style <- SKPaintStyle.Fill
        shadowPaint.Color <- new SKColor(color.R, color.G, color.B, color.A)

        use shadowFilter = SKImageFilter.CreateDropShadow(
            float32 offsetX, float32 offsetY,
            float32 (blur / 2.0), float32 (blur / 2.0),
            new SKColor(color.R, color.G, color.B, color.A))
        shadowPaint.ImageFilter <- shadowFilter

        let builder = new SKTextBlobBuilder()
        let run = builder.AllocatePositionedRun(ctx.Font, glyphIds.Length)
        let glyphSpan = run.GetGlyphSpan()
        let posSpan = run.GetPositionSpan()
        for i in 0 .. glyphIds.Length - 1 do
            glyphSpan.[i] <- glyphIds.[i]
            let (px, py) = positions.[i]
            posSpan.[i] <- SKPoint(float32 px, float32 py)
        use blob = builder.Build()
        if blob <> null then
            ctx.Canvas.DrawText(blob, 0.0f, 0.0f, shadowPaint)

    | FillLinearGradient (x, y, w, h, angle, stops, radius, repeating) ->
        // Create linear gradient shader
        // Convert angle to start/end points
        // 0 degrees = to top, 90 degrees = to right, etc.
        let radians = (angle - 90.0) * System.Math.PI / 180.0
        let cx = x + w / 2.0
        let cy = y + h / 2.0

        // For repeating gradients, use the actual stop positions to determine gradient length
        // For non-repeating, use the full diagonal
        let (startX, startY, endX, endY) =
            if repeating && stops.Length >= 2 then
                // Get first and last stop positions (0.0 to 1.0)
                let firstPos = fst (List.head stops)
                let lastPos = fst (List.last stops)
                let gradientLength = (lastPos - firstPos) * (sqrt (w * w + h * h))
                let halfLen = gradientLength / 2.0
                (cx - halfLen * cos radians, cy - halfLen * sin radians,
                 cx + halfLen * cos radians, cy + halfLen * sin radians)
            else
                let diagonal = sqrt (w * w + h * h) / 2.0
                (cx - diagonal * cos radians, cy - diagonal * sin radians,
                 cx + diagonal * cos radians, cy + diagonal * sin radians)

        let colors = stops |> List.map (fun (_, c) -> new SKColor(c.R, c.G, c.B, c.A)) |> Array.ofList
        let positions = stops |> List.map (fun (p, _) -> float32 p) |> Array.ofList

        let tileMode = if repeating then SKShaderTileMode.Repeat else SKShaderTileMode.Clamp

        use shader = SKShader.CreateLinearGradient(
            new SKPoint(float32 startX, float32 startY),
            new SKPoint(float32 endX, float32 endY),
            colors,
            positions,
            tileMode)

        use gradientPaint = new SKPaint()
        gradientPaint.IsAntialias <- true
        gradientPaint.Style <- SKPaintStyle.Fill
        gradientPaint.Shader <- shader

        match radius with
        | Some r when r > 0.0 ->
            ctx.Canvas.DrawRoundRect(float32 x, float32 y, float32 w, float32 h, float32 r, float32 r, gradientPaint)
        | _ ->
            ctx.Canvas.DrawRect(float32 x, float32 y, float32 w, float32 h, gradientPaint)

    | FillRadialGradient (x, y, w, h, stops, radius, repeating) ->
        // Create radial gradient shader (centered, elliptical)
        let cx = x + w / 2.0
        let cy = y + h / 2.0

        // For repeating gradients, use the last stop position to determine radius
        let r =
            if repeating && stops.Length >= 2 then
                let lastPos = fst (List.last stops)
                lastPos * (max w h / 2.0)
            else
                max w h / 2.0

        let colors = stops |> List.map (fun (_, c) -> new SKColor(c.R, c.G, c.B, c.A)) |> Array.ofList
        let positions = stops |> List.map (fun (p, _) -> float32 p) |> Array.ofList

        let tileMode = if repeating then SKShaderTileMode.Repeat else SKShaderTileMode.Clamp

        use shader = SKShader.CreateRadialGradient(
            new SKPoint(float32 cx, float32 cy),
            float32 r,
            colors,
            positions,
            tileMode)

        use gradientPaint = new SKPaint()
        gradientPaint.IsAntialias <- true
        gradientPaint.Style <- SKPaintStyle.Fill
        gradientPaint.Shader <- shader

        match radius with
        | Some rad when rad > 0.0 ->
            ctx.Canvas.DrawRoundRect(float32 x, float32 y, float32 w, float32 h, float32 rad, float32 rad, gradientPaint)
        | _ ->
            ctx.Canvas.DrawRect(float32 x, float32 y, float32 w, float32 h, gradientPaint)

    | FillConicGradient (x, y, w, h, fromAngle, atXPct, atYPct, stops, radius, repeating) ->
        // Create conic/sweep gradient shader
        // atX and atY are percentages (0-100) of the box dimensions
        let cx = x + w * (atXPct / 100.0)
        let cy = y + h * (atYPct / 100.0)

        let colors = stops |> List.map (fun (_, c) -> new SKColor(c.R, c.G, c.B, c.A)) |> Array.ofList
        let positions = stops |> List.map (fun (p, _) -> float32 p) |> Array.ofList

        // CreateSweepGradient uses start and end angles in degrees
        // CSS conic-gradient starts at top (12 o'clock), Skia starts at right (3 o'clock)
        // CSS 0deg = top, Skia 0deg = right, so we offset by -90
        let startAngle = float32 (fromAngle - 90.0)
        let endAngle = startAngle + 360.0f

        // Create sweep gradient with rotation to match CSS semantics
        use baseShader = SKShader.CreateSweepGradient(
            new SKPoint(float32 cx, float32 cy),
            colors,
            positions)

        // Rotate the shader by the start angle
        let rotationMatrix = SKMatrix.CreateRotationDegrees(startAngle, float32 cx, float32 cy)
        use shader = baseShader.WithLocalMatrix(rotationMatrix)

        use gradientPaint = new SKPaint()
        gradientPaint.IsAntialias <- true
        gradientPaint.Style <- SKPaintStyle.Fill
        gradientPaint.Shader <- shader

        match radius with
        | Some rad when rad > 0.0 ->
            ctx.Canvas.DrawRoundRect(float32 x, float32 y, float32 w, float32 h, float32 rad, float32 rad, gradientPaint)
        | _ ->
            ctx.Canvas.DrawRect(float32 x, float32 y, float32 w, float32 h, gradientPaint)

    | SaveLayerWithFilters (x, y, w, h, filters) ->
        // Create combined filter from list
        let createColorFilter (filter: DrawOp.Filter) : SKColorFilter option =
            match filter with
            | DrawOp.FilterGrayscale amount ->
                // Grayscale using luminance coefficients
                let inv = 1.0f - float32 amount
                let r = 0.2126f * float32 amount
                let g = 0.7152f * float32 amount
                let b = 0.0722f * float32 amount
                let matrix = [|
                    r + inv; r; r; 0.0f; 0.0f
                    g; g + inv; g; 0.0f; 0.0f
                    b; b; b + inv; 0.0f; 0.0f
                    0.0f; 0.0f; 0.0f; 1.0f; 0.0f
                |]
                Some (SKColorFilter.CreateColorMatrix(matrix))
            | DrawOp.FilterSepia amount ->
                // Sepia tone matrix
                let amt = float32 amount
                let inv = 1.0f - amt
                let matrix = [|
                    inv + 0.393f * amt; 0.349f * amt; 0.272f * amt; 0.0f; 0.0f
                    0.769f * amt; inv + 0.686f * amt; 0.534f * amt; 0.0f; 0.0f
                    0.189f * amt; 0.168f * amt; inv + 0.131f * amt; 0.0f; 0.0f
                    0.0f; 0.0f; 0.0f; 1.0f; 0.0f
                |]
                Some (SKColorFilter.CreateColorMatrix(matrix))
            | DrawOp.FilterBrightness amount ->
                let b = float32 amount
                let matrix = [|
                    b; 0.0f; 0.0f; 0.0f; 0.0f
                    0.0f; b; 0.0f; 0.0f; 0.0f
                    0.0f; 0.0f; b; 0.0f; 0.0f
                    0.0f; 0.0f; 0.0f; 1.0f; 0.0f
                |]
                Some (SKColorFilter.CreateColorMatrix(matrix))
            | DrawOp.FilterContrast amount ->
                let c = float32 amount
                let t = (1.0f - c) / 2.0f
                let matrix = [|
                    c; 0.0f; 0.0f; 0.0f; t
                    0.0f; c; 0.0f; 0.0f; t
                    0.0f; 0.0f; c; 0.0f; t
                    0.0f; 0.0f; 0.0f; 1.0f; 0.0f
                |]
                Some (SKColorFilter.CreateColorMatrix(matrix))
            | DrawOp.FilterSaturate amount ->
                let s = float32 amount
                let inv = 1.0f - s
                let r = 0.2126f * inv
                let g = 0.7152f * inv
                let b = 0.0722f * inv
                let matrix = [|
                    r + s; r; r; 0.0f; 0.0f
                    g; g + s; g; 0.0f; 0.0f
                    b; b; b + s; 0.0f; 0.0f
                    0.0f; 0.0f; 0.0f; 1.0f; 0.0f
                |]
                Some (SKColorFilter.CreateColorMatrix(matrix))
            | DrawOp.FilterInvert amount ->
                let inv = float32 amount
                let norm = 1.0f - inv
                let matrix = [|
                    norm - inv; 0.0f; 0.0f; 0.0f; inv
                    0.0f; norm - inv; 0.0f; 0.0f; inv
                    0.0f; 0.0f; norm - inv; 0.0f; inv
                    0.0f; 0.0f; 0.0f; 1.0f; 0.0f
                |]
                Some (SKColorFilter.CreateColorMatrix(matrix))
            | DrawOp.FilterHueRotate degrees ->
                let rad = float32 degrees * float32 System.Math.PI / 180.0f
                let cos = cos rad
                let sin = sin rad
                // Hue rotation matrix
                let matrix = [|
                    0.213f + cos * 0.787f - sin * 0.213f
                    0.715f - cos * 0.715f - sin * 0.715f
                    0.072f - cos * 0.072f + sin * 0.928f
                    0.0f; 0.0f
                    0.213f - cos * 0.213f + sin * 0.143f
                    0.715f + cos * 0.285f + sin * 0.140f
                    0.072f - cos * 0.072f - sin * 0.283f
                    0.0f; 0.0f
                    0.213f - cos * 0.213f - sin * 0.787f
                    0.715f - cos * 0.715f + sin * 0.715f
                    0.072f + cos * 0.928f + sin * 0.072f
                    0.0f; 0.0f
                    0.0f; 0.0f; 0.0f; 1.0f; 0.0f
                |]
                Some (SKColorFilter.CreateColorMatrix(matrix))
            | DrawOp.FilterOpacity amount ->
                let a = float32 amount
                let matrix = [|
                    1.0f; 0.0f; 0.0f; 0.0f; 0.0f
                    0.0f; 1.0f; 0.0f; 0.0f; 0.0f
                    0.0f; 0.0f; 1.0f; 0.0f; 0.0f
                    0.0f; 0.0f; 0.0f; a; 0.0f
                |]
                Some (SKColorFilter.CreateColorMatrix(matrix))
            | DrawOp.FilterBlur _ -> None  // Handled separately as image filter

        // Separate blur filters from color filters
        let blurFilters = filters |> List.choose (function DrawOp.FilterBlur r -> Some r | _ -> None)
        let colorFilters = filters |> List.choose createColorFilter

        // Combine color filters
        let combinedColorFilter =
            match colorFilters with
            | [] -> null
            | [f] -> f
            | first :: rest ->
                rest |> List.fold (fun acc f -> SKColorFilter.CreateCompose(f, acc)) first

        // Create image filter from color filter and blur
        let mutable imageFilter : SKImageFilter = null

        // Apply color filter as image filter
        if combinedColorFilter <> null then
            imageFilter <- SKImageFilter.CreateColorFilter(combinedColorFilter)

        // Apply blur on top
        for blurRadius in blurFilters do
            let sigma = float32 blurRadius / 2.0f  // CSS blur radius to Gaussian sigma
            let blurFilter = SKImageFilter.CreateBlur(sigma, sigma, imageFilter)
            imageFilter <- blurFilter

        // Save layer with the filter
        use layerPaint = new SKPaint()
        if imageFilter <> null then
            layerPaint.ImageFilter <- imageFilter

        let bounds = SKRect.Create(float32 x, float32 y, float32 w, float32 h)
        ctx.Canvas.SaveLayer(bounds, layerPaint) |> ignore

    | SaveLayerWithBlur blurRadius ->
        // Apply Gaussian blur using SKImageFilter
        let sigma = float32 blurRadius / 2.0f  // Convert radius to sigma
        use blurFilter = SKImageFilter.CreateBlur(sigma, sigma)
        use layerPaint = new SKPaint()
        layerPaint.ImageFilter <- blurFilter
        ctx.Canvas.SaveLayer(layerPaint) |> ignore

    | FillPathWithPattern (pathData, fillRule, patternOps, patternWidth, patternHeight) ->
        // Create pattern by rendering to a picture, then tiling
        ctx.Paint.Style <- SKPaintStyle.Fill
        use path = SKPath.ParseSvgPathData(pathData)
        if path <> null && patternWidth > 0.0 && patternHeight > 0.0 then
            path.FillType <- match fillRule with
                             | DrawOp.NonZero -> SKPathFillType.Winding
                             | DrawOp.EvenOdd -> SKPathFillType.EvenOdd

            // Record pattern content to a picture
            use recorder = new SKPictureRecorder()
            let recordCanvas = recorder.BeginRecording(SKRect.Create(float32 patternWidth, float32 patternHeight))

            // Create a temporary context for recording
            let recordPaint = new SKPaint(IsAntialias = true)
            let recordCtx = { ctx with Canvas = recordCanvas; Paint = recordPaint }
            for op in patternOps do
                execute recordCtx op

            use picture = recorder.EndRecording()

            // Create tiled shader from picture
            use shader = SKShader.CreatePicture(picture, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat)
            ctx.Paint.Shader <- shader
            ctx.Canvas.DrawPath(path, ctx.Paint)
            ctx.Paint.Shader <- null

    | RestoreLayer ->
        ctx.Canvas.Restore()

/// Render DrawOps to PNG file
let renderToPng (width: int) (height: int) (ops: DrawOp list) (path: string) =
    use surface = SKSurface.Create(new SKImageInfo(width, height))
    let canvas = surface.Canvas

    // White background
    canvas.Clear(SKColors.White)

    // Set up context
    use typeface = SKTypeface.FromFamilyName("Arial", SKFontStyle.Normal)
    use font = new SKFont(typeface, 16.0f)
    use paint = new SKPaint()
    paint.IsAntialias <- true
    paint.Color <- SKColors.Black

    let ctx = {
        Canvas = canvas
        Paint = paint
        Font = font
        Typeface = typeface
        FontCache = new System.Collections.Generic.Dictionary<string * int * bool, SKFont>()
    }

    // Execute all operations
    for op in ops do
        execute ctx op

    // Save to file
    use image = surface.Snapshot()
    use data = image.Encode(SKEncodedImageFormat.Png, 100)
    use stream = System.IO.File.OpenWrite(path)
    data.SaveTo(stream)

    printfn "Rendered to: %s" path

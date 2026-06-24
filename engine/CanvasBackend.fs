/// Execute DrawOps with HTML Canvas API (Fable-compatible)
module Browser.CanvasBackend

#if FABLE_COMPILER
open Fable.Core
open Fable.Core.JsInterop
open Browser.Types
open Browser.DrawOp

type Context = {
    Canvas: HTMLCanvasElement
    Ctx: CanvasRenderingContext2D
    mutable FillStyle: string
    mutable StrokeStyle: string
    mutable LineWidth: float
    mutable Font: string
    mutable GlobalAlpha: float
}

/// Convert Color to CSS color string
let colorToCss (c: Color) : string =
    sprintf "rgba(%d,%d,%d,%.2f)" (int c.R) (int c.G) (int c.B) (float c.A / 255.0)

/// Execute a single draw operation
let rec execute (ctx: Context) (op: DrawOp) =
    match op with
    | Save ->
        ctx.Ctx.save()

    | Restore ->
        ctx.Ctx.restore()

    | Translate (x, y) ->
        ctx.Ctx.translate(x, y)

    | Rotate degrees ->
        let radians = degrees * System.Math.PI / 180.0
        ctx.Ctx.rotate(radians)

    | Scale (x, y) ->
        ctx.Ctx.scale(x, y)

    | Skew (x, y) ->
        // Canvas doesn't have skew directly, use transform matrix
        // skewX: [1, tan(x), 0, 1, 0, 0]
        // skewY: [1, 0, tan(y), 1, 0, 0]
        let tanX = System.Math.Tan(x * System.Math.PI / 180.0)
        let tanY = System.Math.Tan(y * System.Math.PI / 180.0)
        ctx.Ctx.transform(1.0, tanY, tanX, 1.0, 0.0, 0.0)

    | SetFillColor c ->
        let css = colorToCss c
        ctx.FillStyle <- css
        ctx.Ctx.fillStyle <- !^css

    | SetStrokeColor c ->
        let css = colorToCss c
        ctx.StrokeStyle <- css
        ctx.Ctx.strokeStyle <- !^css

    | SetLineWidth w ->
        ctx.LineWidth <- w
        ctx.Ctx.lineWidth <- w

    | SetOpacity opacity ->
        ctx.GlobalAlpha <- opacity
        ctx.Ctx.globalAlpha <- opacity

    | SaveClip (x, y, w, h) ->
        ctx.Ctx.save()
        ctx.Ctx.beginPath()
        ctx.Ctx.rect(x, y, w, h)
        ctx.Ctx.clip()

    | RestoreClip ->
        ctx.Ctx.restore()

    | FillRect (x, y, w, h) ->
        ctx.Ctx.fillRect(x, y, w, h)

    | StrokeRect (x, y, w, h) ->
        ctx.Ctx.strokeRect(x, y, w, h)

    | FillRoundRect (x, y, w, h, radius) ->
        ctx.Ctx.beginPath()
        // Rounded rectangle path
        ctx.Ctx.moveTo(x + radius, y)
        ctx.Ctx.lineTo(x + w - radius, y)
        ctx.Ctx.arcTo(x + w, y, x + w, y + radius, radius)
        ctx.Ctx.lineTo(x + w, y + h - radius)
        ctx.Ctx.arcTo(x + w, y + h, x + w - radius, y + h, radius)
        ctx.Ctx.lineTo(x + radius, y + h)
        ctx.Ctx.arcTo(x, y + h, x, y + h - radius, radius)
        ctx.Ctx.lineTo(x, y + radius)
        ctx.Ctx.arcTo(x, y, x + radius, y, radius)
        ctx.Ctx.closePath()
        ctx.Ctx.fill()

    | FillRoundRectPerCorner (x, y, w, h, topLeft, topRight, bottomRight, bottomLeft) ->
        ctx.Ctx.beginPath()
        // Per-corner rounded rectangle path
        ctx.Ctx.moveTo(x + topLeft, y)
        ctx.Ctx.lineTo(x + w - topRight, y)
        ctx.Ctx.arcTo(x + w, y, x + w, y + topRight, topRight)
        ctx.Ctx.lineTo(x + w, y + h - bottomRight)
        ctx.Ctx.arcTo(x + w, y + h, x + w - bottomRight, y + h, bottomRight)
        ctx.Ctx.lineTo(x + bottomLeft, y + h)
        ctx.Ctx.arcTo(x, y + h, x, y + h - bottomLeft, bottomLeft)
        ctx.Ctx.lineTo(x, y + topLeft)
        ctx.Ctx.arcTo(x, y, x + topLeft, y, topLeft)
        ctx.Ctx.closePath()
        ctx.Ctx.fill()

    | StrokeRoundRect (x, y, w, h, radius) ->
        ctx.Ctx.beginPath()
        ctx.Ctx.moveTo(x + radius, y)
        ctx.Ctx.lineTo(x + w - radius, y)
        ctx.Ctx.arcTo(x + w, y, x + w, y + radius, radius)
        ctx.Ctx.lineTo(x + w, y + h - radius)
        ctx.Ctx.arcTo(x + w, y + h, x + w - radius, y + h, radius)
        ctx.Ctx.lineTo(x + radius, y + h)
        ctx.Ctx.arcTo(x, y + h, x, y + h - radius, radius)
        ctx.Ctx.lineTo(x, y + radius)
        ctx.Ctx.arcTo(x, y, x + radius, y, radius)
        ctx.Ctx.closePath()
        ctx.Ctx.stroke()

    | DrawLine (x1, y1, x2, y2, lineStyle) ->
        // Set line dash pattern based on style
        match lineStyle with
        | DrawOp.Solid ->
            ctx.Ctx.setLineDash([||])
        | DrawOp.Dashed ->
            ctx.Ctx.setLineDash([|10.0; 5.0|])
        | DrawOp.Dotted ->
            ctx.Ctx.setLineDash([|2.0; 3.0|])
        | DrawOp.Double ->
            // Draw two parallel lines
            ctx.Ctx.setLineDash([||])
        | DrawOp.Wavy ->
            // Wavy handled specially below
            ctx.Ctx.setLineDash([||])

        // For Wavy, draw a sine wave path
        match lineStyle with
        | DrawOp.Wavy ->
            let amplitude = 2.0
            let wavelength = 6.0
            ctx.Ctx.beginPath()
            ctx.Ctx.moveTo(x1, y1)
            let mutable xPos = x1
            while xPos < x2 do
                let nextX = min (xPos + wavelength / 2.0) x2
                let yOffset = if int ((xPos - x1) / (wavelength / 2.0)) % 2 = 0 then amplitude else -amplitude
                ctx.Ctx.quadraticCurveTo(xPos + wavelength / 4.0, y1 + yOffset, nextX, y1)
                xPos <- nextX
            ctx.Ctx.stroke()
        | _ ->
            ctx.Ctx.beginPath()
            ctx.Ctx.moveTo(x1, y1)
            ctx.Ctx.lineTo(x2, y2)
            ctx.Ctx.stroke()

        // For double, draw second line
        match lineStyle with
        | DrawOp.Double ->
            let gap = ctx.LineWidth
            if abs (y2 - y1) < 0.1 then
                // Horizontal
                ctx.Ctx.beginPath()
                ctx.Ctx.moveTo(x1, y1 + gap)
                ctx.Ctx.lineTo(x2, y2 + gap)
                ctx.Ctx.stroke()
            else
                // Vertical
                ctx.Ctx.beginPath()
                ctx.Ctx.moveTo(x1 + gap, y1)
                ctx.Ctx.lineTo(x2 + gap, y2)
                ctx.Ctx.stroke()
        | _ -> ()

        // Reset line dash
        ctx.Ctx.setLineDash([||])

    | FillCircle (x, y, radius) ->
        ctx.Ctx.beginPath()
        ctx.Ctx.arc(x, y, radius, 0.0, 2.0 * System.Math.PI)
        ctx.Ctx.fill()

    | StrokeCircle (x, y, radius) ->
        ctx.Ctx.beginPath()
        ctx.Ctx.arc(x, y, radius, 0.0, 2.0 * System.Math.PI)
        ctx.Ctx.stroke()

    | FillText (text, x, y) ->
        ctx.Ctx.fillText(text, x, y)

    | DrawGlyphs (_glyphIds, _positions, families, size, weight, italic, fallbackText) ->
        // Canvas API doesn't support glyph-level rendering; fall back to fillText
        execute ctx (SetFont (families, size, weight, italic))
        if _positions.Length > 0 then
            let (x, y) = _positions.[0]
            ctx.Ctx.fillText(fallbackText, x, y)

    | SetFont (families, size, weight, italic) ->
        // Build font string: [italic] [weight] sizepx family1, family2, ...
        let styleStr = if italic then "italic " else ""
        let weightStr = if weight <> 400 then sprintf "%d " weight else ""
        let familyStr = String.concat ", " families
        let fontStr = sprintf "%s%s%.0fpx %s" styleStr weightStr size familyStr
        ctx.Font <- fontStr
        ctx.Ctx.font <- fontStr

    | DrawImage (x, y, w, h, bitmap) ->
        // Note: In Fable/Canvas, we'd need to convert SKBitmap to HTMLImageElement
        // For now, this is a placeholder - full implementation would require image loading
        ()

    | DrawImageNearest (x, y, w, h, bitmap) ->
        // Note: In Fable/Canvas, we'd need to convert SKBitmap to HTMLImageElement
        // For now, this is a placeholder - full implementation would require image loading
        ()

    | DrawImageRegion (dx, dy, dw, dh, sx, sy, sw, sh, bitmap) ->
        // Canvas image drawing is a placeholder (see DrawImage above).
        ()

    | DrawBoxShadow (x, y, w, h, offsetX, offsetY, blur, spread, color, inset, radius) ->
        if not inset then
            // Set shadow properties
            ctx.Ctx.shadowOffsetX <- offsetX
            ctx.Ctx.shadowOffsetY <- offsetY
            ctx.Ctx.shadowBlur <- blur
            ctx.Ctx.shadowColor <- colorToCss color

            // Save current fill style
            let prevFill = ctx.FillStyle
            ctx.Ctx.fillStyle <- !^(colorToCss color)

            // Draw shadow shape (adjusted for spread)
            let shadowX = x - spread
            let shadowY = y - spread
            let shadowW = w + spread * 2.0
            let shadowH = h + spread * 2.0

            match radius with
            | Some r when r > 0.0 ->
                ctx.Ctx.beginPath()
                ctx.Ctx.moveTo(shadowX + r, shadowY)
                ctx.Ctx.lineTo(shadowX + shadowW - r, shadowY)
                ctx.Ctx.arcTo(shadowX + shadowW, shadowY, shadowX + shadowW, shadowY + r, r)
                ctx.Ctx.lineTo(shadowX + shadowW, shadowY + shadowH - r)
                ctx.Ctx.arcTo(shadowX + shadowW, shadowY + shadowH, shadowX + shadowW - r, shadowY + shadowH, r)
                ctx.Ctx.lineTo(shadowX + r, shadowY + shadowH)
                ctx.Ctx.arcTo(shadowX, shadowY + shadowH, shadowX, shadowY + shadowH - r, r)
                ctx.Ctx.lineTo(shadowX, shadowY + r)
                ctx.Ctx.arcTo(shadowX, shadowY, shadowX + r, shadowY, r)
                ctx.Ctx.closePath()
                ctx.Ctx.fill()
            | _ ->
                ctx.Ctx.fillRect(shadowX, shadowY, shadowW, shadowH)

            // Clear shadow
            ctx.Ctx.shadowOffsetX <- 0.0
            ctx.Ctx.shadowOffsetY <- 0.0
            ctx.Ctx.shadowBlur <- 0.0
            ctx.Ctx.shadowColor <- "transparent"

            // Restore fill style
            ctx.Ctx.fillStyle <- !^prevFill

    | DrawTextShadowGlyphs (_glyphIds, _positions, families, size, weight, italic, offsetX, offsetY, blur, color) ->
        // Canvas fallback: render as text shadow using first position
        execute ctx (SetFont (families, size, weight, italic))
        ctx.Ctx.shadowOffsetX <- offsetX
        ctx.Ctx.shadowOffsetY <- offsetY
        ctx.Ctx.shadowBlur <- blur
        ctx.Ctx.shadowColor <- colorToCss color
        // We don't have fallback text here, just skip
        ctx.Ctx.shadowOffsetX <- 0.0
        ctx.Ctx.shadowOffsetY <- 0.0
        ctx.Ctx.shadowBlur <- 0.0
        ctx.Ctx.shadowColor <- "transparent"

    | DrawTextShadow (text, x, y, offsetX, offsetY, blur, color) ->
        // Set shadow properties
        ctx.Ctx.shadowOffsetX <- offsetX
        ctx.Ctx.shadowOffsetY <- offsetY
        ctx.Ctx.shadowBlur <- blur
        ctx.Ctx.shadowColor <- colorToCss color

        // Draw text with shadow
        let prevFill = ctx.FillStyle
        ctx.Ctx.fillStyle <- !^(colorToCss color)
        ctx.Ctx.fillText(text, x, y)

        // Clear shadow
        ctx.Ctx.shadowOffsetX <- 0.0
        ctx.Ctx.shadowOffsetY <- 0.0
        ctx.Ctx.shadowBlur <- 0.0
        ctx.Ctx.shadowColor <- "transparent"

        // Restore fill style
        ctx.Ctx.fillStyle <- !^prevFill

    | FillLinearGradient (x, y, w, h, angle, stops, radius, _repeating) ->
        // Convert angle to start/end points (0 = to top, 90 = to right, etc.)
        // Note: Canvas API doesn't support repeating gradients natively
        let radians = (angle - 90.0) * System.Math.PI / 180.0
        let cx = x + w / 2.0
        let cy = y + h / 2.0
        let diagonal = sqrt (w * w + h * h) / 2.0
        let startX = cx - diagonal * cos radians
        let startY = cy - diagonal * sin radians
        let endX = cx + diagonal * cos radians
        let endY = cy + diagonal * sin radians

        let gradient = ctx.Ctx.createLinearGradient(startX, startY, endX, endY)
        for (pos, color) in stops do
            gradient.addColorStop(pos, colorToCss color)

        ctx.Ctx.fillStyle <- !^gradient
        match radius with
        | Some r when r > 0.0 ->
            ctx.Ctx.beginPath()
            ctx.Ctx.moveTo(x + r, y)
            ctx.Ctx.lineTo(x + w - r, y)
            ctx.Ctx.arcTo(x + w, y, x + w, y + r, r)
            ctx.Ctx.lineTo(x + w, y + h - r)
            ctx.Ctx.arcTo(x + w, y + h, x + w - r, y + h, r)
            ctx.Ctx.lineTo(x + r, y + h)
            ctx.Ctx.arcTo(x, y + h, x, y + h - r, r)
            ctx.Ctx.lineTo(x, y + r)
            ctx.Ctx.arcTo(x, y, x + r, y, r)
            ctx.Ctx.closePath()
            ctx.Ctx.fill()
        | _ ->
            ctx.Ctx.fillRect(x, y, w, h)

    | FillRadialGradient (x, y, w, h, cx, cy, r, stops, radius, _repeating) ->
        // cx/cy/r give the gradient geometry; radius is the box border-radius for clipping.
        // Note: Canvas API doesn't support repeating gradients natively
        let gradient = ctx.Ctx.createRadialGradient(cx, cy, 0.0, cx, cy, max 0.0 r)
        for (pos, color) in stops do
            gradient.addColorStop(pos, colorToCss color)

        ctx.Ctx.fillStyle <- !^gradient
        match radius with
        | Some rad when rad > 0.0 ->
            ctx.Ctx.beginPath()
            ctx.Ctx.moveTo(x + rad, y)
            ctx.Ctx.lineTo(x + w - rad, y)
            ctx.Ctx.arcTo(x + w, y, x + w, y + rad, rad)
            ctx.Ctx.lineTo(x + w, y + h - rad)
            ctx.Ctx.arcTo(x + w, y + h, x + w - rad, y + h, rad)
            ctx.Ctx.lineTo(x + rad, y + h)
            ctx.Ctx.arcTo(x, y + h, x, y + h - rad, rad)
            ctx.Ctx.lineTo(x, y + rad)
            ctx.Ctx.arcTo(x, y, x + rad, y, rad)
            ctx.Ctx.closePath()
            ctx.Ctx.fill()
        | _ ->
            ctx.Ctx.fillRect(x, y, w, h)

    | FillConicGradient (x, y, w, h, fromAngle, atXPct, atYPct, stops, radius, _repeating) ->
        // Create conic gradient
        // atX and atY are percentages (0-100) of the box dimensions
        let cx = x + w * (atXPct / 100.0)
        let cy = y + h * (atYPct / 100.0)
        // Convert CSS angle (0=top) to Canvas angle (0=right) - subtract 90 degrees
        // Canvas uses radians, CSS uses degrees
        let startAngleRad = (fromAngle - 90.0) * System.Math.PI / 180.0

        // createConicGradient(startAngle, x, y) - startAngle in radians
        let gradient = ctx.Ctx?createConicGradient(startAngleRad, cx, cy)
        for (pos, color) in stops do
            gradient?addColorStop(pos, colorToCss color)

        ctx.Ctx.fillStyle <- !^gradient
        match radius with
        | Some rad when rad > 0.0 ->
            ctx.Ctx.beginPath()
            ctx.Ctx.moveTo(x + rad, y)
            ctx.Ctx.lineTo(x + w - rad, y)
            ctx.Ctx.arcTo(x + w, y, x + w, y + rad, rad)
            ctx.Ctx.lineTo(x + w, y + h - rad)
            ctx.Ctx.arcTo(x + w, y + h, x + w - rad, y + h, rad)
            ctx.Ctx.lineTo(x + rad, y + h)
            ctx.Ctx.arcTo(x, y + h, x, y + h - rad, rad)
            ctx.Ctx.lineTo(x, y + rad)
            ctx.Ctx.arcTo(x, y, x + rad, y, rad)
            ctx.Ctx.closePath()
            ctx.Ctx.fill()
        | _ ->
            ctx.Ctx.fillRect(x, y, w, h)

/// Render DrawOps to a canvas element
let renderToCanvas (canvas: HTMLCanvasElement) (ops: DrawOp list) =
    let ctx2d = canvas.getContext_2d()

    // White background
    ctx2d.fillStyle <- !^"white"
    ctx2d.fillRect(0.0, 0.0, float canvas.width, float canvas.height)

    // Set up context
    let ctx = {
        Canvas = canvas
        Ctx = ctx2d
        FillStyle = "black"
        StrokeStyle = "black"
        LineWidth = 1.0
        Font = "16px Arial"
        GlobalAlpha = 1.0
    }

    // Set defaults
    ctx2d.fillStyle <- !^"black"
    ctx2d.strokeStyle <- !^"black"
    ctx2d.lineWidth <- 1.0
    ctx2d.font <- "16px Arial"

    // Execute all operations
    for op in ops do
        execute ctx op

/// Create a canvas element with given dimensions
[<Emit("document.createElement('canvas')")>]
let createCanvas() : HTMLCanvasElement = jsNative

/// Initialize canvas with width and height
let initCanvas (width: int) (height: int) : HTMLCanvasElement =
    let canvas = createCanvas()
    canvas.width <- float width
    canvas.height <- float height
    canvas

#else
// Stub for non-Fable compilation (so .NET can still compile this file)
module Stub =
    let renderToCanvas _ _ = failwith "CanvasBackend only available in Fable compilation"
    let initCanvas _ _ = failwith "CanvasBackend only available in Fable compilation"
#endif

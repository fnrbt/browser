/// A document rendered without scripts, from its HTML to the display list, and that display list
/// in a canonical text form. Both builds of the engine run this: the .NET build in the app and the
/// VM build through the FCS front-end (`--engine-diff`, docs/ARCHITECTURE-BOUNDARY.md "Plan for
/// item 5"). The oracle compares the two text forms.
module Browser.StaticRender

open Browser.DrawOp

/// The text of the document's <style> elements, in order. A template's contents are inert: a
/// <style> in a declarative shadow root styles that root only.
let extractStyleText (node: Dom.Node) : string list = Browser.ResourceStore.extractStyleText node

/// The host the oracle gives both engines, so that they are compared and not their hosts: no
/// fonts (text measured by TextMetrics's built-in estimate and painted as FillText), no images,
/// SVG documents, iframes, canvas or video.
let installOracleHost () =
    Browser.TextMetrics.clearMeasurer ()
    Browser.Fonts.install (Browser.Fonts.offline ())
    Browser.ResourceStore.install (Browser.ResourceStore.offline "oracle host: no resources")

/// HTML to display list: parse, the user-agent sheet, `linkedCss` (the text of the document's
/// linked stylesheets, which the host fetched), the <style> sheets, cascade and layout at the
/// viewport's size, paint. No scripts; no other external resources.
let renderDocument (html: string) (linkedCss: string) (width: float) (height: float) : DrawOp list =
    let dom = Browser.HtmlParser.parse html
    let root = Browser.MutableDom.fromDomNode (Browser.MutableDom.createFactory ()) dom
    // The user-agent sheet's rules are of user-agent origin, as in the browser.
    let uaSheet = Browser.CssParser.parse Browser.UserAgentCss.css
    Browser.Cascade.documentUaRuleCount <- uaSheet.Length
    Browser.Cascade.documentUserRuleCount <- 0
    let sheet = uaSheet @ Browser.CssParser.parse (linkedCss + "\n" + String.concat "\n" (extractStyleText dom))
    let ctx = { Browser.Units.Context.defaults with ViewportWidth = width; ViewportHeight = height }
    let stats = Browser.IncrementalLayout.createStats ()
    let (box, _, _, _) = Browser.IncrementalLayout.layoutRootOptimized root width height sheet ctx Map.empty stats
    Browser.Paint.paint box

/// `renderDocument` with no linked stylesheets.
let render (html: string) (width: float) (height: float) : DrawOp list = renderDocument html "" width height

// ---------------------------------------------------------------------------
// Canonical text form: one line per op, coordinates in px quantized to 1/64, so that two
// engines whose floating point differs below that compare equal. Image pixels are the host's:
// only the size is written.
// ---------------------------------------------------------------------------

let private px (v: float) : string =
    let q = int64 (System.Math.Round(v * 64.0))
    let sign = if q < 0L then "-" else ""
    let a = if q < 0L then -q else q
    let whole = a / 64L
    let frac = (a % 64L) * 15625L
    if frac = 0L then sign + string whole
    else
        let digits = string frac
        let padded = String.replicate (6 - digits.Length) "0" + digits
        sign + string whole + "." + padded.TrimEnd('0')

let private color (c: Color) =
    "#" + string (int c.R) + "," + string (int c.G) + "," + string (int c.B) + "," + string (int c.A)

let private flag (b: bool) = if b then "1" else "0"

let private quote (s: string) =
    "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\""

let private stops (s: (float * Color) list) =
    "[" + (s |> List.map (fun (offset, c) -> px offset + " " + color c) |> String.concat "; ") + "]"

let private points (ps: (float * float) list) =
    "[" + (ps |> List.map (fun (x, y) -> px x + " " + px y) |> String.concat "; ") + "]"

let private positions (ps: (float * float)[]) =
    "[" + (ps |> Array.toList |> List.map (fun (x, y) -> px x + " " + px y) |> String.concat "; ") + "]"

let private glyphIds (ids: uint16[]) =
    "[" + (ids |> Array.toList |> List.map (fun g -> string (int g)) |> String.concat " ") + "]"

let private families (fs: string list) = "[" + (fs |> List.map quote |> String.concat " ") + "]"

let private radius (r: float option) =
    match r with
    | Some v -> px v
    | None -> "none"

let private lineStyle (s: LineStyle) =
    match s with
    | Solid -> "solid"
    | Dashed -> "dashed"
    | Dotted -> "dotted"
    | Double -> "double"
    | Wavy -> "wavy"

let private fillRule (r: FillRule) =
    match r with
    | NonZero -> "nonzero"
    | EvenOdd -> "evenodd"

let private filter (f: Filter) =
    match f with
    | FilterGrayscale v -> "grayscale " + px v
    | FilterSepia v -> "sepia " + px v
    | FilterBrightness v -> "brightness " + px v
    | FilterContrast v -> "contrast " + px v
    | FilterSaturate v -> "saturate " + px v
    | FilterInvert v -> "invert " + px v
    | FilterOpacity v -> "opacity " + px v
    | FilterBlur v -> "blur " + px v
    | FilterHueRotate v -> "hue-rotate " + px v

let private image (b: ImageBitmap) = "image " + string b.W + "x" + string b.H

let private join (parts: string list) = String.concat " " parts

let rec private opLines (indent: string) (op: DrawOp) : string list =
    let line parts = [ indent + join parts ]
    match op with
    | Save -> line [ "Save" ]
    | Restore -> line [ "Restore" ]
    | Translate(x, y) -> line [ "Translate"; px x; px y ]
    | TranslateViewportFixed -> line [ "TranslateViewportFixed" ]
    | TranslateViewportSticky(baseX, baseY, _, _, _, _, _, _, _, _, _, _, _) ->
        line [ "TranslateViewportSticky"; px baseX; px baseY ]
    | Rotate d -> line [ "Rotate"; px d ]
    | Scale(x, y) -> line [ "Scale"; px x; px y ]
    | Skew(x, y) -> line [ "Skew"; px x; px y ]
    | ConcatMatrix(a, b, c, d, e, f) -> line [ "ConcatMatrix"; px a; px b; px c; px d; px e; px f ]
    | SetFillColor c -> line [ "SetFillColor"; color c ]
    | SetStrokeColor c -> line [ "SetStrokeColor"; color c ]
    | SetLineWidth w -> line [ "SetLineWidth"; px w ]
    | SetStrokeCap cap -> line [ "SetStrokeCap"; cap ]
    | SetStrokeJoin j -> line [ "SetStrokeJoin"; j ]
    | SetStrokeDashArray(pattern, offset) -> line [ "SetStrokeDashArray"; "[" + (pattern |> List.map px |> String.concat " ") + "]"; px offset ]
    | SetOpacity o -> line [ "SetOpacity"; px o ]
    | SaveClip(x, y, w, h) -> line [ "SaveClip"; px x; px y; px w; px h ]
    | SaveClipPath d -> line [ "SaveClipPath"; quote d ]
    | SaveClipPathUnion paths ->
        let figure (p: ClipFigure) =
            let a,b,c,d,e,f = p.Matrix
            join [quote p.PathData; fillRule p.Rule; px a; px b; px c; px d; px e; px f]
        line ("SaveClipPathUnion" :: List.map figure paths)
    | SaveMask ops -> line [ "SaveMask"; string ops.Length ]
    | SaveMaskLuminance ops -> line [ "SaveMaskLuminance"; string ops.Length ]
    | RestoreClip -> line [ "RestoreClip" ]
    | FillRect(x, y, w, h) -> line [ "FillRect"; px x; px y; px w; px h ]
    | StrokeRect(x, y, w, h) -> line [ "StrokeRect"; px x; px y; px w; px h ]
    | FillRoundRect(x, y, w, h, r) -> line [ "FillRoundRect"; px x; px y; px w; px h; px r ]
    | FillRoundRectPerCorner(x, y, w, h, tl, tr, br, bl) ->
        line [ "FillRoundRectPerCorner"; px x; px y; px w; px h; px tl; px tr; px br; px bl ]
    | StrokeRoundRect(x, y, w, h, r) -> line [ "StrokeRoundRect"; px x; px y; px w; px h; px r ]
    | DrawLine(x1, y1, x2, y2, s) -> line [ "DrawLine"; px x1; px y1; px x2; px y2; lineStyle s ]
    | FillCircle(x, y, r) -> line [ "FillCircle"; px x; px y; px r ]
    | StrokeCircle(x, y, r) -> line [ "StrokeCircle"; px x; px y; px r ]
    | FillEllipse(cx, cy, rx, ry) -> line [ "FillEllipse"; px cx; px cy; px rx; px ry ]
    | StrokeEllipse(cx, cy, rx, ry) -> line [ "StrokeEllipse"; px cx; px cy; px rx; px ry ]
    | FillPolygon ps -> line [ "FillPolygon"; points ps ]
    | StrokePolygon ps -> line [ "StrokePolygon"; points ps ]
    | StrokePolyline ps -> line [ "StrokePolyline"; points ps ]
    | FillPath(d, r) -> line [ "FillPath"; quote d; fillRule r ]
    | FillPathWithLinearGradient(d, r, x1, y1, x2, y2, s, rep) ->
        line [ "FillPathWithLinearGradient"; quote d; fillRule r; px x1; px y1; px x2; px y2; stops s; flag rep ]
    | FillPathWithRadialGradient(d, r, cx, cy, rr, fx, fy, s, rep) ->
        line [ "FillPathWithRadialGradient"; quote d; fillRule r; px cx; px cy; px rr; px fx; px fy; stops s; flag rep ]
    | FillPathWithConicGradient(d, r, a, cx, cy, s, rep) ->
        line [ "FillPathWithConicGradient"; quote d; fillRule r; px a; px cx; px cy; stops s; flag rep ]
    | StrokePath d -> line [ "StrokePath"; quote d ]
    | FillText(t, x, y) -> line [ "FillText"; quote t; px x; px y ]
    | DrawGlyphs(ids, pos, face, size, weight, italic, fallback) ->
        line [ "DrawGlyphs"; glyphIds ids; positions pos; "face=" + string face; px size; string weight; flag italic; quote fallback ]
    | SetFont(fs, size, weight, italic) -> line [ "SetFont"; families fs; px size; string weight; flag italic ]
    | DrawImage(x, y, w, h, b) -> line [ "DrawImage"; px x; px y; px w; px h; image b ]
    | DrawImageNearest(x, y, w, h, b) -> line [ "DrawImageNearest"; px x; px y; px w; px h; image b ]
    | DrawImageRegion(dx, dy, dw, dh, sx, sy, sw, sh, b) ->
        line [ "DrawImageRegion"; px dx; px dy; px dw; px dh; px sx; px sy; px sw; px sh; image b ]
    | DrawBoxShadow(x, y, w, h, ox, oy, blur, spread, c, inset, r) ->
        line [ "DrawBoxShadow"; px x; px y; px w; px h; px ox; px oy; px blur; px spread; color c; flag inset; radius r ]
    | DrawTextShadow(t, x, y, ox, oy, blur, c) -> line [ "DrawTextShadow"; quote t; px x; px y; px ox; px oy; px blur; color c ]
    | DrawTextShadowGlyphs(ids, pos, face, size, weight, italic, ox, oy, blur, c) ->
        line [ "DrawTextShadowGlyphs"; glyphIds ids; positions pos; "face=" + string face; px size; string weight; flag italic; px ox; px oy; px blur; color c ]
    | FillLinearGradient(x, y, w, h, angle, s, r, rep) ->
        line [ "FillLinearGradient"; px x; px y; px w; px h; px angle; stops s; radius r; flag rep ]
    | FillRadialGradient(x, y, w, h, cx, cy, rr, s, r, rep) ->
        line [ "FillRadialGradient"; px x; px y; px w; px h; px cx; px cy; px rr; stops s; radius r; flag rep ]
    | FillConicGradient(x, y, w, h, a, ax, ay, s, r, rep) ->
        line [ "FillConicGradient"; px x; px y; px w; px h; px a; px ax; px ay; stops s; radius r; flag rep ]
    | SaveLayerWithFilters(x, y, w, h, fs) ->
        line [ "SaveLayerWithFilters"; px x; px y; px w; px h; "[" + (fs |> List.map filter |> String.concat "; ") + "]" ]
    | SaveLayerWithBlur r -> line [ "SaveLayerWithBlur"; px r ]
    | SaveBlendMode m -> line [ "SaveBlendMode"; quote m ]
    | FillPathWithPattern(d, r, ops, pw, ph) ->
        (indent + join [ "FillPathWithPattern"; quote d; fillRule r; px pw; px ph; "{" ])
        :: (ops |> List.collect (opLines (indent + "  ")))
        @ [ indent + "}" ]
    | RestoreLayer -> line [ "RestoreLayer" ]

/// The display list in canonical text form, one op per line.
let toText (ops: DrawOp list) : string =
    ops |> List.collect (opLines "") |> String.concat "\n"

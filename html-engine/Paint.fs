/// Convert layout boxes to draw operations
module Browser.Paint

open System
open Browser.DrawOp
open Browser.IncrementalLayout
open Browser.SvgLayout

// --- Module-level mutable state (single-threaded event loop, matches Selection.fs pattern) ---

/// Scroll state per node (set by InteractiveWindow before painting)
let mutable scrollState: Map<Browser.MutableDom.NodeId, float * float> = Map.empty
let setScrollState s = scrollState <- s
// Optional VM paint context: inline layout can split one DOM text node into
// several boxes. The cursor tracks each fragment's position in the source text.
let mutable selectionTextNodes: Map<int, Browser.MutableDom.DomNode> option = None
let mutable selectionTextOffsets: Map<int, int> = Map.empty
let mutable private fixedDepth = 0


type ViewportPaintContext = {
    ScrollX: float
    ScrollY: float
    ViewportWidth: float
    ViewportHeight: float
}

let private defaultViewportPaintContext =
    { ScrollX = 0.0
      ScrollY = 0.0
      ViewportWidth = 0.0
      ViewportHeight = 0.0 }

let mutable viewportPaintContext = defaultViewportPaintContext
/// When true, root-viewport position:fixed and position:sticky emit scroll-independent
/// marker DrawOps so the host can update scroll without re-painting in the VM.
let mutable scrollIndependentLayers = false
let mutable overlayScrollbars = false
let mutable usedScrollDependentBackground = false

/// The top layer of the document being painted (CSS Position 4 §2), bottom first: each element's
/// node id and the style of its ::backdrop (if one is given). Set by the caller for one paint.
let mutable topLayer: (int * Browser.Style.Style option) list = []

let setViewportPaintContext scrollX scrollY viewportWidth viewportHeight =
    viewportPaintContext <-
        { ScrollX = max 0.0 scrollX
          ScrollY = max 0.0 scrollY
          ViewportWidth = max 0.0 viewportWidth
          ViewportHeight = max 0.0 viewportHeight }

/// Stack of (scrollX, scrollY, scrollportX, scrollportY, scrollportW, scrollportH)
/// for the nearest scrolling ancestor, used by position:sticky to offset a sticky
/// box back toward the scrollport edge.
let private stickyScrollCtx = System.Collections.Generic.Stack<float * float * float * float * float * float>()
/// Stack of containing block rects for sticky descendants. The paint-time sticky
/// path keeps layout at the natural position and clamps only the visual translate.
let private stickyContainingBlockCtx = System.Collections.Generic.Stack<float * float * float * float>()

/// Form values per node (set by InteractiveWindow before painting)
let mutable formValues: Map<Browser.MutableDom.NodeId, string> = Map.empty
let setFormValues v = formValues <- v

/// Style overrides for active CSS transitions (set by InteractiveWindow before painting)
let mutable styleOverrides: Map<Browser.MutableDom.NodeId, Browser.Style.Style> = Map.empty
let setStyleOverrides s = styleOverrides <- s

// Canvas and video pixels are the host's: it sets their current frames in ResourceStore before paint.

/// Forward reference for SVG image rendering (set after paintBoxWithContext is defined)
let mutable private renderSvgImageImpl : (ResourceStore.SvgSource -> float -> float -> float -> float -> DrawOp list) option = None

let private averageByte (a: byte) (b: byte) =
    byte ((int a + int b + 1) / 2)

let private midpointColor (a: Color) (b: Color) =
    Color.rgba
        (averageByte a.R b.R)
        (averageByte a.G b.G)
        (averageByte a.B b.B)
        (averageByte a.A b.A)

let private resolveGradientColorStops (lineLength: float option) (stops: Browser.Style.GradientColorStop list) =
    let count = stops.Length
    if count = 0 then []
    else
        let stopArr = Array.ofList stops
        let positions = Array.create count None
        for i = 0 to count - 1 do
            let stop = stopArr.[i]
            positions.[i] <-
                match stop.Position, stop.PositionPx, lineLength with
                | Some f, Some px, Some len when len > 0.0 -> Some (f + px / len)
                | Some f, _, _ -> Some f
                | None, Some px, Some len when len > 0.0 -> Some (px / len)
                | None, _, _ ->
                    if i = 0 then Some 0.0
                    elif i = count - 1 then Some 1.0
                    else None
        let mutable hasMax = false
        let mutable maxPos = 0.0
        for i = 0 to count - 1 do
            match positions.[i] with
            | Some p ->
                if hasMax && p < maxPos then
                    positions.[i] <- Some maxPos
                else
                    hasMax <- true
                    maxPos <- p
            | None -> ()
        for i = 1 to count - 2 do
            if positions.[i].IsNone then
                let mutable j = i + 1
                while j < count - 1 && positions.[j].IsNone do
                    j <- j + 1
                let startPos = positions.[i - 1] |> Option.defaultValue 0.0
                let endPos = positions.[j] |> Option.defaultValue 1.0
                let span = float (j - (i - 1))
                for k = i to j - 1 do
                    positions.[k] <- Some (startPos + (endPos - startPos) * float (k - (i - 1)) / span)
        let resolved =
            Array.init count (fun i ->
                let pos = positions.[i] |> Option.defaultValue (float i / float (max 1 (count - 1)))
                (pos, stopArr.[i].Color, stopArr.[i].InterpolationHint))
        let expanded = ResizeArray<float * Color>()
        for i = 0 to resolved.Length - 1 do
            let (pos, color, hint) = resolved.[i]
            expanded.Add(pos, color)
            match hint with
            | Some h when i + 1 < resolved.Length ->
                let (nextPos, nextColor, _) = resolved.[i + 1]
                let lo = min pos nextPos
                let hi = max pos nextPos
                if h > lo && h < hi then
                    expanded.Add(h, midpointColor color nextColor)
            | _ -> ()
        expanded |> Seq.toList

/// Render SVG content at a given position/size (delegates to impl set later). The slot is filled
/// by the module-level `do` at the end of this file; an empty slot means this file's
/// initialisation did not run (a compiler that drops `do` bindings), which must not paint nothing
/// silently.
let private renderSvgSource source (x: float) (y: float) (w: float) (h: float) : DrawOp list =
    match renderSvgImageImpl with
    | Some f -> f source x y w h
    | None -> failwith "Paint.renderSvgImage: SVG image rendering is not installed (Paint.fs module initialisation did not run)"

let renderSvgImage (svgText: string) x y w h =
    renderSvgSource { State = ResourceStore.Markup svgText } x y w h

/// Image documents need no HTML flow layout, but their SVG elements participate
/// in the same cascade as inline SVG, with the image's own stylesheet and root.
let private svgImageBox (root: Dom.Node) sheet width height =
    let rec build (ctx: Units.Context) parent (mc: Cascade.MatchContext) node : MLayoutBox option =
        match node with
        | Dom.Element (tag, _, attrs, children) ->
            let (style, computed) = Cascade.computeElementStyleIndexedResolved ctx sheet node parent None mc.SiblingCtx (Some mc) []
            let childCtx = Units.Context.withFontSizeAndLineHeight style.FontSize (style.FontSize * Option.defaultValue 1.15 style.LineHeight) ctx
            let tags = children |> List.choose (function Dom.Element (t, _, _, _) -> Some t | _ -> None)
            let counts = List.countBy id tags |> Map.ofList
            let ancestors = node :: mc.Ancestors
            let ancestorSiblings = (mc.SiblingCtx, mc.PrecedingSiblings, mc.FollowingSiblings) :: mc.AncestorSiblingCtxs
            let total = tags.Length
            let rec walk prev index byType acc = function
                | [] -> List.rev acc
                | child :: rest ->
                    let tag = Dom.Node.tagName child
                    let n = Map.tryFind tag byType |> Option.defaultValue 0
                    let isElement = match child with Dom.Element _ -> true | _ -> false
                    let pos: Cascade.SiblingContext =
                        { Index = index; TotalSiblings = total; TypeIndex = n
                          TypeCount = Map.tryFind tag counts |> Option.defaultValue 0; TagName = tag }
                    let childMc: Cascade.MatchContext =
                        { Ancestors = ancestors; AncestorSiblingCtxs = ancestorSiblings; PrecedingSiblings = prev
                          FollowingSiblings = rest; SiblingCtx = Some pos; IsRoot = false; HasFocusedDescendant = false; ShadowHost = None; AncestorBloom = ValueNone
                          ChildCount = if Dom.Node.children child |> List.exists (function Dom.Element _ -> true | Dom.Text s -> not (String.IsNullOrWhiteSpace s) | _ -> false) then 1 else 0 }
                    let acc = match build childCtx computed childMc child with Some b -> b :: acc | None -> acc
                    walk (child :: prev) (if isElement then index + 1 else index)
                         (if isElement then Map.add tag (n + 1) byType else byType) acc rest
            Some { nodeId = 0; tag = tag; text = None; attrs = Map.ofList attrs; computed = computed; style = style
                   x = 0.; y = 0.; width = 0.; height = 0.; children = walk [] 0 Map.empty [] children
                   recomputed = true; textPaint = NoText }
        | Dom.Text text ->
            Some { nodeId = 0; tag = "text"; text = Some text; attrs = Map.empty; computed = parent; style = Style.Style.defaults
                   x = 0.; y = 0.; width = 0.; height = 0.; children = []; recomputed = true; textPaint = NoText }
        | _ -> None
    let mc: Cascade.MatchContext =
        { Ancestors = []; AncestorSiblingCtxs = []; PrecedingSiblings = []; FollowingSiblings = []
          SiblingCtx = None; ChildCount = (Dom.Node.children root).Length; IsRoot = true; HasFocusedDescendant = false; ShadowHost = None; AncestorBloom = ValueNone }
    build { Units.Context.defaults with ViewportWidth = width; ViewportHeight = height } Map.empty mc root

/// Convert font weight to numeric value
let fontWeightToInt (weight: Style.FontWeight) : int =
    match weight with
    | Style.Normal -> 400
    | Style.Bold -> 700
    | Style.Weight w -> w

/// Convert font style to boolean italic flag
let fontStyleToItalic (style: Style.FontStyle) : bool =
    match style with
    | Style.Italic | Style.Oblique -> true
    | Style.NormalStyle -> false

/// Convert text decoration style to DrawOp line style
let decoStyleToLineStyle (style: Style.TextDecorationStyle) : LineStyle =
    match style with
    | Style.DecoSolid -> Solid
    | Style.DecoDashed -> Dashed
    | Style.DecoDotted -> Dotted
    | Style.DecoDouble -> Double
    | Style.DecoWavy -> Wavy

/// Calculate background rectangle based on background-clip
let private getBackgroundBoundsForClip (clip: Style.BackgroundClip) (x: float) (y: float) (width: float) (height: float) (style: Style.Style) : (float * float * float * float) =
    let padding = style.BoxModel.Padding
    let border = style.BoxModel.Border
    match clip with
    | Style.ClipBorderBox ->
        (x, y, width, height)
    | Style.ClipPaddingBox ->
        let bx = x + border.Left.Width
        let by = y + border.Top.Width
        let bw = width - border.Left.Width - border.Right.Width
        let bh = height - border.Top.Width - border.Bottom.Width
        (bx, by, bw, bh)
    | Style.ClipContentBox ->
        let bx = x + border.Left.Width + padding.Left
        let by = y + border.Top.Width + padding.Top
        let bw = width - border.Left.Width - border.Right.Width - padding.Left - padding.Right
        let bh = height - border.Top.Width - border.Bottom.Width - padding.Top - padding.Bottom
        (bx, by, bw, bh)
    | Style.ClipText ->
        (x, y, width, height)

let getBackgroundBounds (x: float) (y: float) (width: float) (height: float) (style: Style.Style) : (float * float * float * float) =
    let clip = style.BackgroundClip |> Option.defaultValue Style.ClipBorderBox
    getBackgroundBoundsForClip clip x y width height style

/// Background positioning area (background-origin). Unlike clip, this defaults to
/// padding-box: background-position and background-size resolve against this box.
let private getBackgroundOriginBoundsForOrigin (origin: Style.BackgroundClip) (x: float) (y: float) (width: float) (height: float) (style: Style.Style) : (float * float * float * float) =
    let padding = style.BoxModel.Padding
    let border = style.BoxModel.Border
    match origin with
    | Style.ClipBorderBox -> (x, y, width, height)
    | Style.ClipPaddingBox ->
        (x + border.Left.Width, y + border.Top.Width,
         width - border.Left.Width - border.Right.Width,
         height - border.Top.Width - border.Bottom.Width)
    | Style.ClipContentBox ->
        (x + border.Left.Width + padding.Left, y + border.Top.Width + padding.Top,
         width - border.Left.Width - border.Right.Width - padding.Left - padding.Right,
         height - border.Top.Width - border.Bottom.Width - padding.Top - padding.Bottom)
    | Style.ClipText ->
        (x, y, width, height)

let getBackgroundOriginBounds (x: float) (y: float) (width: float) (height: float) (style: Style.Style) : (float * float * float * float) =
    let origin = style.BackgroundOrigin |> Option.defaultValue Style.ClipPaddingBox
    getBackgroundOriginBoundsForOrigin origin x y width height style

/// Render text decoration line
let renderTextDecoration (ops: ResizeArray<DrawOp>) (deco: Style.TextDecoration) (textColor: Color) (fontSize: float) (baselineY: float) (startX: float) (endX: float) =
    match deco.Line with
    | Style.NoDecoration -> ()
    | _ ->
        let decoColor = deco.Color |> Option.defaultValue textColor
        let thickness = deco.Thickness |> Option.defaultValue 1.0
        let lineStyle = decoStyleToLineStyle deco.Style

        ops.Add(SetStrokeColor decoColor)
        ops.Add(SetLineWidth thickness)

        match deco.Line with
        | Style.Underline ->
            let decoY = baselineY + 2.0
            ops.Add(DrawLine(startX, decoY, endX, decoY, lineStyle))
        | Style.LineThrough ->
            let decoY = baselineY - fontSize * 0.35
            ops.Add(DrawLine(startX, decoY, endX, decoY, lineStyle))
        | Style.Overline ->
            let decoY = baselineY - fontSize * 0.85
            ops.Add(DrawLine(startX, decoY, endX, decoY, lineStyle))
        | Style.NoDecoration -> ()

/// Get effective border radius for all corners
/// Returns (topLeft, topRight, bottomRight, bottomLeft) or None if no radius
let getCornerRadii (style: Style.Style) : (float * float * float * float) option =
    let uniform = style.BorderRadius |> Option.defaultValue 0.0
    let topLeft = style.BorderTopLeftRadius |> Option.defaultValue uniform
    let topRight = style.BorderTopRightRadius |> Option.defaultValue uniform
    let bottomRight = style.BorderBottomRightRadius |> Option.defaultValue uniform
    let bottomLeft = style.BorderBottomLeftRadius |> Option.defaultValue uniform
    if topLeft > 0.0 || topRight > 0.0 || bottomRight > 0.0 || bottomLeft > 0.0 then
        Some (topLeft, topRight, bottomRight, bottomLeft)
    else
        None

/// SVG path data for a rounded rectangle (per-corner radii). Used to clip an
/// overflow:hidden container with border-radius (e.g. a rounded image thumbnail).
let roundedRectPathData (x: float) (y: float) (w: float) (h: float) (tl: float) (tr: float) (br: float) (bl: float) : string =
    let m = min (w / 2.0) (h / 2.0)
    let tl = max 0.0 (min tl m)
    let tr = max 0.0 (min tr m)
    let br = max 0.0 (min br m)
    let bl = max 0.0 (min bl m)
    let p = System.Text.StringBuilder()
    let app (s: string) = p.Append(s) |> ignore
    sprintf "M%g %g " (x + tl) y |> app
    sprintf "H%g " (x + w - tr) |> app
    sprintf "A%g %g 0 0 1 %g %g " tr tr (x + w) (y + tr) |> app
    sprintf "V%g " (y + h - br) |> app
    sprintf "A%g %g 0 0 1 %g %g " br br (x + w - br) (y + h) |> app
    sprintf "H%g " (x + bl) |> app
    sprintf "A%g %g 0 0 1 %g %g " bl bl x (y + h - bl) |> app
    sprintf "V%g " (y + tl) |> app
    sprintf "A%g %g 0 0 1 %g %g " tl tl (x + tl) y |> app
    app "Z"
    p.ToString()

/// Per-corner vertical (y) radii for elliptical corners; returns the (rx, ry) for each corner.
/// ry defaults to the corner's rx (circular) when no y radius is set. None when no radius at all.
let getCornerRadiiXY (style: Style.Style) : ((float*float) * (float*float) * (float*float) * (float*float)) option =
    match getCornerRadii style with
    | None -> None
    | Some (tlx, trx, brx, blx) ->
        let uy = style.BorderRadiusY
        let pick cy rx = (match cy with Some _ -> cy | None -> uy) |> Option.defaultValue rx
        Some ((tlx, pick style.BorderTopLeftRadiusY tlx),
              (trx, pick style.BorderTopRightRadiusY trx),
              (brx, pick style.BorderBottomRightRadiusY brx),
              (blx, pick style.BorderBottomLeftRadiusY blx))

let private resolvePercentageCornerRadii width height (style: Style.Style) =
    match style.BorderRadiusPercentages with
    | None -> style
    | Some (struct (tl, tr, br, bl)) ->
        let axis extent percentage fallback =
            match percentage with
            | ValueSome pct -> max 0.0 (extent * pct / 100.0)
            | ValueNone -> max 0.0 fallback
        let corner (struct (px, py)) x y =
            let x = axis width px (x |> Option.defaultValue (style.BorderRadius |> Option.defaultValue 0.0))
            let y = axis height py (y |> Option.defaultValue (style.BorderRadiusY |> Option.defaultValue x))
            struct (x, y)
        let struct (tlx, tly) = corner tl style.BorderTopLeftRadius style.BorderTopLeftRadiusY
        let struct (trx, try_) = corner tr style.BorderTopRightRadius style.BorderTopRightRadiusY
        let struct (brx, bry) = corner br style.BorderBottomRightRadius style.BorderBottomRightRadiusY
        let struct (blx, bly) = corner bl style.BorderBottomLeftRadius style.BorderBottomLeftRadiusY
        let fit extent sum = if sum > extent then extent / sum else 1.0
        // When two corners would overlap, CSS scales every radius by the same factor.
        let scale =
            min (fit width (tlx + trx)) (fit width (blx + brx))
            |> min (fit height (tly + bly))
            |> min (fit height (try_ + bry))
        let used value = Some (value * scale)
        { style with
            BorderTopLeftRadius = used tlx
            BorderTopRightRadius = used trx
            BorderBottomRightRadius = used brx
            BorderBottomLeftRadius = used blx
            BorderTopLeftRadiusY = used tly
            BorderTopRightRadiusY = used try_
            BorderBottomRightRadiusY = used bry
            BorderBottomLeftRadiusY = used bly
            BorderRadiusPercentages = None }

/// True when any corner has a vertical radius differing from its horizontal radius.
let hasEllipticalRadius (style: Style.Style) : bool =
    match getCornerRadiiXY style with
    | Some ((a1,a2),(b1,b2),(c1,c2),(d1,d2)) -> a1<>a2 || b1<>b2 || c1<>c2 || d1<>d2
    | None -> false

/// SVG path data for a rounded rect with elliptical (rx, ry) corners.
let roundedRectPathDataXY (x: float) (y: float) (w: float) (h: float)
                          ((tlx,tly):float*float) ((trx,try_):float*float)
                          ((brx,bry):float*float) ((blx,bly):float*float) : string =
    let mx = w / 2.0
    let my = h / 2.0
    let cx r = max 0.0 (min r mx)
    let cy r = max 0.0 (min r my)
    let tlx,tly = cx tlx, cy tly
    let trx,try_ = cx trx, cy try_
    let brx,bry = cx brx, cy bry
    let blx,bly = cx blx, cy bly
    let p = System.Text.StringBuilder()
    let app (s: string) = p.Append(s) |> ignore
    sprintf "M%g %g " (x + tlx) y |> app
    sprintf "H%g " (x + w - trx) |> app
    sprintf "A%g %g 0 0 1 %g %g " trx try_ (x + w) (y + try_) |> app
    sprintf "V%g " (y + h - bry) |> app
    sprintf "A%g %g 0 0 1 %g %g " brx bry (x + w - brx) (y + h) |> app
    sprintf "H%g " (x + blx) |> app
    sprintf "A%g %g 0 0 1 %g %g " blx bly x (y + h - bly) |> app
    sprintf "V%g " (y + tly) |> app
    sprintf "A%g %g 0 0 1 %g %g " tlx tly (x + tlx) y |> app
    app "Z"
    p.ToString()

let private saveBackgroundLayerClip (clip: Style.BackgroundClip) (ops: ResizeArray<DrawOp>) (x: float) (y: float) (width: float) (height: float) (style: Style.Style) =
    let (cx, cy, cw, ch) = getBackgroundBoundsForClip clip x y width height style
    if cw > 0.0 && ch > 0.0 then
        match getCornerRadii style with
        | Some (tl, tr, br, bl) ->
            if hasEllipticalRadius style then
                match getCornerRadiiXY style with
                | Some (a, b, c, d) -> ops.Add(SaveClipPath(roundedRectPathDataXY cx cy cw ch a b c d))
                | None -> ops.Add(SaveClip(cx, cy, cw, ch))
            else
                ops.Add(SaveClipPath(roundedRectPathData cx cy cw ch tl tr br bl))
        | None ->
            ops.Add(SaveClip(cx, cy, cw, ch))
        true
    else
        false

/// Fill a rectangle with optional per-corner radii
let fillRectWithRadius (x: float) (y: float) (w: float) (h: float) (style: Style.Style) : DrawOp =
    match getCornerRadii style with
    | Some (tl, tr, br, bl) ->
        if hasEllipticalRadius style then
            match getCornerRadiiXY style with
            | Some (a, b, c, d) -> FillPath(roundedRectPathDataXY x y w h a b c d, DrawOp.NonZero)
            | None -> FillRect(x, y, w, h)
        elif tl = tr && tr = br && br = bl then
            // All corners same, use simpler uniform radius
            FillRoundRect(x, y, w, h, tl)
        else
            // Per-corner radii
            FillRoundRectPerCorner(x, y, w, h, tl, tr, br, bl)
    | None ->
        FillRect(x, y, w, h)

let private adjustRadiusPair delta ((rx, ry): float * float) =
    (max 0.0 (rx + delta), max 0.0 (ry + delta))

let private isUniformCircular ((tlx, tly), (trx, try_), (brx, bry), (blx, bly)) =
    tlx = tly && trx = try_ && brx = bry && blx = bly &&
    tlx = trx && trx = brx && brx = blx

let private fillRectWithRadiusDelta (x: float) (y: float) (w: float) (h: float) (style: Style.Style) (delta: float) : DrawOp =
    match getCornerRadiiXY style with
    | Some (tl, tr, br, bl) ->
        let tl, tr, br, bl = adjustRadiusPair delta tl, adjustRadiusPair delta tr, adjustRadiusPair delta br, adjustRadiusPair delta bl
        if isUniformCircular (tl, tr, br, bl) then
            let r = fst tl
            FillRoundRect(x, y, w, h, r)
        else
            FillPath(roundedRectPathDataXY x y w h tl tr br bl, DrawOp.NonZero)
    | None ->
        FillRect(x, y, w, h)

let private strokeRectWithRadiusDelta (x: float) (y: float) (w: float) (h: float) (style: Style.Style) (delta: float) : DrawOp =
    match getCornerRadiiXY style with
    | Some (tl, tr, br, bl) ->
        let tl, tr, br, bl = adjustRadiusPair delta tl, adjustRadiusPair delta tr, adjustRadiusPair delta br, adjustRadiusPair delta bl
        if isUniformCircular (tl, tr, br, bl) then
            let r = fst tl
            StrokeRoundRect(x, y, w, h, r)
        else
            StrokePath(roundedRectPathDataXY x y w h tl tr br bl)
    | None ->
        StrokeRoundRect(x, y, w, h, 0.0)

/// Calculate background image dimensions based on background-size
let calculateBackgroundSize (bgSize: Style.BackgroundSize option) (boxWidth: float) (boxHeight: float) (imgWidth: float) (imgHeight: float) : float * float =
    let resolve axis basis =
        match axis with
        | Style.SizeAuto -> None
        | Style.SizePx px -> Some px
        | Style.SizePercent pct -> Some (basis * pct / 100.0)
        | Style.SizeCalc expr ->
            match Units.evalCalcTypedWithPercentageBase (Some basis) Units.Context.defaults expr with
            | Some (px, Units.CalcLengthPercentageValue) -> Some (max 0.0 px)
            | _ -> None
    match bgSize with
    | Some Style.Cover ->
        let scale = max (boxWidth / imgWidth) (boxHeight / imgHeight)
        (imgWidth * scale, imgHeight * scale)
    | Some Style.Contain ->
        let scale = min (boxWidth / imgWidth) (boxHeight / imgHeight)
        (imgWidth * scale, imgHeight * scale)
    | Some (Style.ExplicitSize(width, height)) ->
        match resolve width boxWidth, resolve height boxHeight with
        | Some w, Some h -> (w, h)
        | Some w, None ->
            let scale = w / imgWidth
            (w, imgHeight * scale)
        | None, Some h ->
            let scale = h / imgHeight
            (imgWidth * scale, h)
        | None, None -> (imgWidth, imgHeight)
    | Some Style.AutoSize | None -> (imgWidth, imgHeight)

/// Calculate background image position based on background-position
let calculateBackgroundPosition (bgPos: (float * float) option) (boxX: float) (boxY: float) (boxWidth: float) (boxHeight: float) (imgWidth: float) (imgHeight: float) : float * float =
    match bgPos with
    | Some (xPct, yPct) ->
        (boxX + (boxWidth - imgWidth) * xPct / 100.0,
         boxY + (boxHeight - imgHeight) * yPct / 100.0)
    | None -> (boxX, boxY)

let calculateBackgroundPositionValue (bgPos: Style.BackgroundPositionValue option) (boxX: float) (boxY: float) (boxWidth: float) (boxHeight: float) (imgWidth: float) (imgHeight: float) : float * float =
    match bgPos with
    | Some pos ->
        (boxX + (boxWidth - imgWidth) * pos.X.Percent / 100.0 + pos.X.Offset,
         boxY + (boxHeight - imgHeight) * pos.Y.Percent / 100.0 + pos.Y.Offset)
    | None -> (boxX, boxY)

type BackgroundTilePlan = {
    Xs: float list
    Ys: float list
    TileWidth: float
    TileHeight: float
}

let private repeatSpacePositions areaStart areaSize positionedStart tileSize =
    if tileSize <= 0.0 then [positionedStart]
    elif tileSize > areaSize then [areaStart + (areaSize - tileSize) / 2.0]
    else
        let count = max 1 (int (floor (areaSize / tileSize)))
        if count <= 1 then [positionedStart]
        else
            let gap = (areaSize - (float count * tileSize)) / float (count - 1)
            [ for i in 0 .. count - 1 -> areaStart + float i * (tileSize + gap) ]

let private repeatNormalPositions start areaStart areaSize tileSize =
    if tileSize <= 0.0 then [start]
    else
        let areaEnd = areaStart + areaSize
        let mutable first = start
        while first > areaStart do
            first <- first - tileSize
        while first + tileSize <= areaStart do
            first <- first + tileSize
        let positions = ResizeArray<float>()
        let mutable cur = first
        while cur < areaEnd do
            positions.Add(cur)
            cur <- cur + tileSize
        positions |> Seq.toList

let planBackgroundTiles (repeatMode: Style.BackgroundRepeat option) (originX: float) (originY: float) (originW: float) (originH: float) (posX: float) (posY: float) (tileW: float) (tileH: float) : BackgroundTilePlan =
    let normalX w = repeatNormalPositions posX originX originW w
    let normalY h = repeatNormalPositions posY originY originH h
    match repeatMode with
    | Some Style.RepeatX ->
        { Xs = normalX tileW; Ys = [posY]; TileWidth = tileW; TileHeight = tileH }
    | Some Style.RepeatY ->
        { Xs = [posX]; Ys = normalY tileH; TileWidth = tileW; TileHeight = tileH }
    | Some Style.Repeat ->
        { Xs = normalX tileW; Ys = normalY tileH; TileWidth = tileW; TileHeight = tileH }
    | Some Style.RepeatSpace ->
        { Xs = repeatSpacePositions originX originW posX tileW
          Ys = repeatSpacePositions originY originH posY tileH
          TileWidth = tileW
          TileHeight = tileH }
    | Some Style.RepeatRound ->
        let nearestPositiveCount area tile =
            if tile > 0.0 then max 1 (int (floor ((area / tile) + 0.5))) else 1
        let countX = nearestPositiveCount originW tileW
        let countY = nearestPositiveCount originH tileH
        let w = originW / float countX
        let h = originH / float countY
        { Xs = [ for i in 0 .. countX - 1 -> originX + float i * w ]
          Ys = [ for i in 0 .. countY - 1 -> originY + float i * h ]
          TileWidth = w
          TileHeight = h }
    | Some Style.NoRepeat | None ->
        { Xs = [posX]; Ys = [posY]; TileWidth = tileW; TileHeight = tileH }

type SvgUseScope = {
    Root: MLayoutBox
    Parent: SvgUseScope option
    mutable ById: Map<string, MLayoutBox> option
}

/// The current SVG user coordinate system and its referenced resources.
type SvgContext = {
    InViewport: bool
    Defs: Svg.SvgDefs
    UseScope: SvgUseScope option
    ActiveUses: string list
    CurrentColor: Color option
    InheritedFill: CssParser.Value option
    PatternContents: Map<string, MLayoutBox list>  // pattern children by id
    MaskContents: Map<string, MLayoutBox list>  // mask children by id
    ViewportW: float  // current SVG viewport width (for <use> default sizing)
    ViewportH: float
}

let emptySvgCtx = {
    InViewport = false
    Defs = Svg.SvgDefs.empty
    UseScope = None
    ActiveUses = []
    CurrentColor = None
    InheritedFill = None
    PatternContents = Map.empty
    MaskContents = Map.empty
    ViewportW = 0.0
    ViewportH = 0.0
}

let private svgOpacity box name =
    match svgProperty box name with
    | Some (CssParser.Length (n, "%")) -> max 0. (min 1. (n / 100.))
    | Some (CssParser.Length (n, "")) -> max 0. (min 1. n)
    | _ -> 1.

let private svgColor (svgCtx: SvgContext) (box: MLayoutBox) value opacity =
    let c =
        match value with
        | CssParser.Color (r,g,b,a) -> Color.rgba r g b a
        | CssParser.CurrentColor ->
            if box.attrs.ContainsKey "color" then box.style.Color
            else svgCtx.CurrentColor |> Option.defaultValue box.style.Color
        | _ -> Color.black
    if opacity = 1. then c else { c with A = byte (float c.A * opacity) }

let private isExplicitSvgFill (box: MLayoutBox) (v: CssParser.Value) =
    match v with
    | CssParser.Color (0uy, 0uy, 0uy, 255uy) -> box.attrs.ContainsKey "fill"
    | _ -> true

let private shapeFill (svgCtx: SvgContext) box =
    match svgProperty box "fill", svgCtx.InheritedFill with
    | Some v, Some inherited when not svgCtx.ActiveUses.IsEmpty && not (isExplicitSvgFill box v) ->
        inherited
    | Some v, _ -> v
    | None, Some inherited -> inherited
    | None, None -> CssParser.Color (0uy, 0uy, 0uy, 255uy)

let private isNoPaint = function
    | CssParser.Keyword s -> s.Equals("none", StringComparison.OrdinalIgnoreCase)
    | _ -> false

let private beginFill (ops: ResizeArray<DrawOp>) (svgCtx: SvgContext) box =
    let fill = shapeFill svgCtx box
    if isNoPaint fill then false else
    ops.Add(SetFillColor (svgColor svgCtx box fill (svgOpacity box "fill-opacity")))
    true

let private beginStroke (ops: ResizeArray<DrawOp>) box (ctx: SvgContext) =
    match svgProperty box "stroke" with
    | None -> false
    | Some stroke when isNoPaint stroke -> false
    | Some stroke ->
        let basis = sqrt ((ctx.ViewportW * ctx.ViewportW + ctx.ViewportH * ctx.ViewportH) / 2.)
        let length name fallback =
            match svgProperty box name with
            | Some (CssParser.Length (n, ("" | "px"))) -> n
            | Some (CssParser.Length (n, "%")) -> n * basis / 100.
            | Some (CssParser.Length (n, "em")) -> n * box.style.FontSize
            | _ -> fallback
        let width = length "stroke-width" 1.
        if width <= 0. then false else
        ops.Add(SetStrokeColor (svgColor ctx box stroke (svgOpacity box "stroke-opacity")))
        ops.Add(SetLineWidth width)
        match svgProperty box "stroke-linecap" with
        | Some (CssParser.Keyword cap) -> ops.Add(SetStrokeCap cap)
        | _ -> ()
        match svgProperty box "stroke-linejoin" with
        | Some (CssParser.Keyword join) -> ops.Add(SetStrokeJoin join)
        | _ -> ()
        match SvgLayout.strokeDashes box basis with
        | Some dash -> ops.Add(SetStrokeDashArray(Array.toList dash.Lengths, dash.Offset))
        | None -> ops.Add(SetStrokeDashArray([], 0.))
        true

/// Collect paint servers from a layout box.
let rec collectDefs (box: MLayoutBox) : Svg.SvgDefs =
    match box.tag with
    | "linearGradient" ->
        match box.attrs.TryFind "id" with
        | Some gradId ->
            let stops = box.children |> List.choose (fun c ->
                if c.tag = "stop" then Some c.attrs else None)
            let grad = Svg.Gradient.parseLinear box.attrs stops
            { Svg.SvgDefs.empty with Gradients = Map.add gradId grad Map.empty }
        | None -> Svg.SvgDefs.empty
    | "radialGradient" ->
        match box.attrs.TryFind "id" with
        | Some gradId ->
            let stops = box.children |> List.choose (fun c ->
                if c.tag = "stop" then Some c.attrs else None)
            let grad = Svg.Gradient.parseRadial box.attrs stops
            { Svg.SvgDefs.empty with Gradients = Map.add gradId grad Map.empty }
        | None -> Svg.SvgDefs.empty
    | "clipPath" -> Svg.SvgDefs.empty // Clip geometry is resolved in the referencing viewport.
    | "style" ->
        // Collect CSS text from style element
        let cssText = box.children |> List.choose (fun c -> c.text) |> String.concat "\n"
        if cssText.Length > 0 then
            { Svg.SvgDefs.empty with Stylesheets = [cssText] }
        else Svg.SvgDefs.empty
    | "marker" ->
        match box.attrs.TryFind "id" with
        | Some markerId ->
            let marker = Svg.Marker.parse box.attrs
            { Svg.SvgDefs.empty with Markers = Map.add markerId marker Map.empty }
        | None -> Svg.SvgDefs.empty
    | "pattern" ->
        match box.attrs.TryFind "id" with
        | Some patternId ->
            let pattern = Svg.Pattern.parse box.attrs
            { Svg.SvgDefs.empty with Patterns = Map.add patternId pattern Map.empty }
        | None -> Svg.SvgDefs.empty
    | "mask" ->
        match box.attrs.TryFind "id" with
        | Some maskId ->
            let mask = Svg.Mask.parse box.attrs
            { Svg.SvgDefs.empty with Masks = Map.add maskId mask Map.empty }
        | None -> Svg.SvgDefs.empty
    | "filter" ->
        match box.attrs.TryFind "id" with
        | Some filterId ->
            let children = box.children |> List.map (fun c -> (c.tag, c.attrs))
            let filter = Svg.Filter.parse box.attrs children
            { Svg.SvgDefs.empty with Filters = Map.add filterId filter Map.empty }
        | None -> Svg.SvgDefs.empty
    | "defs" ->
        // Collect all defs from children
        let defs : Svg.SvgDefs =
            box.children |> List.fold (fun (acc: Svg.SvgDefs) child ->
                let childDefs = collectDefs child
                { acc with
                    Gradients = Map.fold (fun m k v -> Map.add k v m) acc.Gradients childDefs.Gradients
                    Stylesheets = acc.Stylesheets @ childDefs.Stylesheets
                    Markers = Map.fold (fun m k v -> Map.add k v m) acc.Markers childDefs.Markers
                    Patterns = Map.fold (fun m k v -> Map.add k v m) acc.Patterns childDefs.Patterns
                    Masks = Map.fold (fun m k v -> Map.add k v m) acc.Masks childDefs.Masks
                    Filters = Map.fold (fun m k v -> Map.add k v m) acc.Filters childDefs.Filters }
            ) Svg.SvgDefs.empty
        // Resolve xlink:href on gradients: copy stops from referenced gradient
        let resolvedGradients =
            defs.Gradients |> Map.map (fun _id grad ->
                match grad with
                | Svg.LinearGradient (x1, y1, x2, y2, stops, units) when stops.IsEmpty ->
                    // Find the corresponding child element to check for href
                    let href =
                        box.children |> List.tryPick (fun c ->
                            match c.attrs.TryFind "id" with
                            | Some id when id = _id ->
                                c.attrs.TryFind "xlink:href"
                                |> Option.orElse (c.attrs.TryFind "href")
                                |> Option.map (fun h -> h.TrimStart('#'))
                            | _ -> None)
                    match href with
                    | Some refId ->
                        match defs.Gradients.TryFind refId with
                        | Some (Svg.LinearGradient (_, _, _, _, refStops, _)) when not refStops.IsEmpty ->
                            Svg.LinearGradient (x1, y1, x2, y2, refStops, units)
                        | Some (Svg.RadialGradient (_, _, _, _, _, refStops, _)) when not refStops.IsEmpty ->
                            Svg.LinearGradient (x1, y1, x2, y2, refStops, units)
                        | _ -> grad
                    | None -> grad
                | Svg.RadialGradient (cx, cy, r, fx, fy, stops, units) when stops.IsEmpty ->
                    let href =
                        box.children |> List.tryPick (fun c ->
                            match c.attrs.TryFind "id" with
                            | Some id when id = _id ->
                                c.attrs.TryFind "xlink:href"
                                |> Option.orElse (c.attrs.TryFind "href")
                                |> Option.map (fun h -> h.TrimStart('#'))
                            | _ -> None)
                    match href with
                    | Some refId ->
                        match defs.Gradients.TryFind refId with
                        | Some (Svg.LinearGradient (_, _, _, _, refStops, _)) when not refStops.IsEmpty ->
                            Svg.RadialGradient (cx, cy, r, fx, fy, refStops, units)
                        | Some (Svg.RadialGradient (_, _, _, _, _, refStops, _)) when not refStops.IsEmpty ->
                            Svg.RadialGradient (cx, cy, r, fx, fy, refStops, units)
                        | _ -> grad
                    | None -> grad
                | _ -> grad)
        { defs with Gradients = resolvedGradients }
    | _ ->
        // Recurse to find nested defs
        box.children |> List.fold (fun acc child ->
            let childDefs = collectDefs child
            { acc with
                Gradients = Map.fold (fun m k v -> Map.add k v m) acc.Gradients childDefs.Gradients
                Stylesheets = acc.Stylesheets @ childDefs.Stylesheets
                Markers = Map.fold (fun m k v -> Map.add k v m) acc.Markers childDefs.Markers
                Patterns = Map.fold (fun m k v -> Map.add k v m) acc.Patterns childDefs.Patterns
                Masks = Map.fold (fun m k v -> Map.add k v m) acc.Masks childDefs.Masks
                Filters = Map.fold (fun m k v -> Map.add k v m) acc.Filters childDefs.Filters }
        ) Svg.SvgDefs.empty

/// Build the SVG resource index lazily, in tree order.
let private lookupSvgId id (s: SvgUseScope) =
    let rec collect inSvg acc (box: MLayoutBox) =
        let inSvg = inSvg || box.tag = "svg"
        let acc =
            if not inSvg then acc else
            match box.attrs.TryFind "id" with
            | Some id when not (Map.containsKey id acc) -> Map.add id box acc
            | _ -> acc
        let childSvg = inSvg && box.tag <> "foreignObject"
        List.fold (fun m child -> collect childSvg m child) acc box.children
    let map =
        match s.ById with
        | Some m -> m
        | None ->
            let m = collect false Map.empty s.Root
            s.ById <- Some m
            m
    Map.tryFind id map

/// Keep the document fallback for use elements referencing a sibling symbol library.
let rec private resolveUse id scope =
    match scope with
    | None -> None
    | Some s ->
        match lookupSvgId id s with
        | Some box -> Some box
        | None -> resolveUse id s.Parent

/// Collect pattern contents (children) from a layout box
let rec collectPatternContents (box: MLayoutBox) : Map<string, MLayoutBox list> =
    match box.tag with
    | "pattern" ->
        match box.attrs.TryFind "id" with
        | Some patternId ->
            // Store the pattern's children for later rendering
            Map.add patternId box.children Map.empty
        | None -> Map.empty
    | "defs" ->
        // Collect all pattern contents from defs children
        box.children |> List.fold (fun acc child ->
            Map.fold (fun m k v -> Map.add k v m) acc (collectPatternContents child)
        ) Map.empty
    | _ ->
        // Recurse to find nested patterns
        box.children |> List.fold (fun acc child ->
            Map.fold (fun m k v -> Map.add k v m) acc (collectPatternContents child)
        ) Map.empty

/// Collect <mask> children by id from an SVG subtree
let rec collectMaskContents (box: MLayoutBox) : Map<string, MLayoutBox list> =
    match box.tag with
    | "mask" ->
        match box.attrs.TryFind "id" with
        | Some maskId -> Map.add maskId box.children Map.empty
        | None -> Map.empty
    | _ ->
        box.children |> List.fold (fun acc child ->
            Map.fold (fun m k v -> Map.add k v m) acc (collectMaskContents child)
        ) Map.empty

/// Parse xlink:href or href attribute to get id reference
let parseHref (attrs: Map<string, string>) : string option =
    let href =
        attrs.TryFind "href"
        |> Option.orElse (attrs.TryFind "xlink:href")
    href |> Option.bind (fun h ->
        if h.StartsWith("#") then Some (h.Substring(1))
        else None)

/// Apply clip-path if present on element
let private applyClipPath (ops: ResizeArray<DrawOp>) box (ctx: SvgContext) : bool =
    let resolve id = ctx.UseScope |> Option.bind (lookupSvgId id)
    match clipFigures box resolve ctx.ViewportW ctx.ViewportH with
    | Some [p] when p.Matrix = Svg.Geometry.identity && p.Rule = NonZero ->
        ops.Add(SaveClipPath p.PathData)
        true
    | Some paths ->
        ops.Add(SaveClipPathUnion paths)
        true
    | None -> false

/// Apply SVG filter if present on element (returns true if filter layer started)
let private applyFilter (ops: ResizeArray<DrawOp>) box (defs: Svg.SvgDefs) : bool =
    match svgProperty box "filter" with
    | Some (CssParser.Keyword filterRef) ->
        match Svg.Gradient.parseUrlRef filterRef with
        | Some filterId ->
            match defs.Filters.TryFind filterId with
            | Some filter ->
                // Check for feGaussianBlur in the filter primitives
                let blurRadius =
                    filter.Primitives
                    |> List.tryPick (fun (_, prim) ->
                        match prim with
                        | Svg.FeGaussianBlur stdDev -> Some stdDev
                        | _ -> None)
                match blurRadius with
                | Some radius when radius > 0.0 ->
                    ops.Add(SaveLayerWithBlur radius)
                    true
                | _ -> false
            | None -> false
        | None -> false
    | _ -> false

/// Check if shaped glyphs have any missing glyphs (glyph ID 0 = .notdef)
/// If there are missing glyphs, we should fall back to native rendering for font fallback
let private hasValidGlyphs (glyphIds: uint16[]) : bool =
    glyphIds.Length > 0 && not (Array.exists (fun g -> g = 0us) glyphIds)

/// Apply letter-spacing to glyph positions: shift each glyph by i * letterSpacing
let private applyLetterSpacing (positions: (float * float)[]) (letterSpacing: float) : (float * float)[] =
    if letterSpacing = 0.0 || positions.Length = 0 then positions
    else
        positions |> Array.mapi (fun i (gx, gy) -> (gx + float i * letterSpacing, gy))

/// Text that did not come through layout (form values, labels, alt text) in display order:
/// Browser.Fonts shapes text in display order, as layout hands it over (TextLayout.toVisualOrder).
let private displayOrder (style: Style.Style) (text: string) : string =
    TextLayout.toVisualOrder text (style.Direction = Some "rtl") style.UnicodeBidi

/// Emit shaped text: one face's glyph run (DrawGlyphs, by the face's host handle) when the face
/// has every glyph, otherwise a run per face of the family list's fallback chain
/// (Fonts.fallbackTextOps). With no fonts (the oracle) FillText. FillText on the Fable path.
let private emitShapedText (ops: ResizeArray<DrawOp>) (text: string) (x: float) (y: float) (families: string list) (fontSize: float) (weight: int) (italic: bool) (letterSpacing: float) =
#if !FABLE_COMPILER
    match Browser.Fonts.shapeForRendering families fontSize weight italic text x y with
    | Some run when hasValidGlyphs run.GlyphIds ->
        let positions = applyLetterSpacing run.Positions letterSpacing
        ops.Add(DrawGlyphs(run.GlyphIds, positions, run.Face, fontSize, run.Weight, italic, text))
        // Faux-bold: bold was requested but the family only ships a lighter face
        // (e.g. single-weight webfonts like Quando). Re-draw the run nudged ~3% of
        // the em sideways so the stems thicken, matching a real browser's synthesis.
        if run.SyntheticBold then
            // The glyph rasterizer snaps positions to whole pixels, so a sub-pixel
            // nudge is lost. Offset by at least a full pixel so the re-draw lands one
            // column over and the stems actually thicken.
            let dx = max 1.0 (fontSize * 0.04)
            let bolded = positions |> Array.map (fun (px, py) -> (px + dx, py))
            ops.Add(DrawGlyphs(run.GlyphIds, bolded, run.Face, fontSize, run.Weight, italic, text))
    | _ ->
        // Missing glyphs (or no fonts): per-glyph fallback across faces
        for op in Browser.Fonts.fallbackTextOps families fontSize weight italic text x y do ops.Add op
#else
    ops.Add(SetFont(families, fontSize, weight, italic))
    ops.Add(FillText(text, x, y))
#endif

/// Emit shaped text shadow: uses DrawTextShadowGlyphs on .NET path, DrawTextShadow on Fable path
let private emitShapedTextShadow (ops: ResizeArray<DrawOp>) (text: string) (x: float) (y: float) (families: string list) (fontSize: float) (weight: int) (italic: bool) (offsetX: float) (offsetY: float) (blur: float) (color: Color) (letterSpacing: float) =
#if !FABLE_COMPILER
    match Browser.Fonts.shapeForRendering families fontSize weight italic text x y with
    | Some run when hasValidGlyphs run.GlyphIds ->
        let positions = applyLetterSpacing run.Positions letterSpacing
        ops.Add(DrawTextShadowGlyphs(run.GlyphIds, positions, run.Face, fontSize, run.Weight, italic, offsetX, offsetY, blur, color))
    | _ ->
        ops.Add(DrawTextShadow(text, x, y, offsetX, offsetY, blur, color))
#else
    ops.Add(DrawTextShadow(text, x, y, offsetX, offsetY, blur, color))
#endif

/// Paint ruby annotation (furigana) element
/// Returns true if this was a ruby element and was painted, false otherwise
let private paintRuby (ops: ResizeArray<DrawOp>) (x: float) (y: float) (box: MLayoutBox) : bool =
    if box.tag <> "ruby" then false
    else
        // Separate children into base text and annotations
        let baseChildren = ResizeArray<MLayoutBox>()
        let rtChildren = ResizeArray<MLayoutBox>()

        for child in box.children do
            match child.tag with
            | "rt" -> rtChildren.Add(child)
            | "rp" -> ()  // Skip ruby parentheses (fallback only)
            | _ -> baseChildren.Add(child)

        // Get the style for sizing
        let style = box.style
        let baseSize = style.FontSize
        let annotationSize = baseSize * 0.5  // Annotation is 50% of base size

        // Calculate annotation height
        let annotationHeight = annotationSize * 1.2

        // Measure base text width
        let baseWidth =
            baseChildren
            |> Seq.sumBy (fun c ->
                match c.text with
                | Some t -> Browser.TextMetrics.measureTextForStyle style t
                | None -> c.width)

        // Measure annotation text
        let annotationText =
            rtChildren
            |> Seq.collect (fun rt ->
                rt.children |> Seq.choose (fun c -> c.text))
            |> Seq.fold (fun acc t -> acc + t) ""

        // If no annotation, just paint base normally
        if annotationText.Length = 0 then
            false  // Let normal painting handle it
        else
            // Create annotation style (smaller font)
            let annotationStyle = { style with FontSize = annotationSize }
            let annotationWidth = Browser.TextMetrics.measureTextForStyle annotationStyle annotationText

            // Calculate positions - center both annotation and base
            let totalWidth = max baseWidth annotationWidth
            let annotationX = x + (totalWidth - annotationWidth) / 2.0
            let baseX = x + (totalWidth - baseWidth) / 2.0

            // Y positions: annotation above base
            let annotationY = y
            let baseY = y + annotationHeight

            // Calculate baselines
            let annotationMetrics = Browser.TextMetrics.metricsForStyle annotationStyle
            let baseMetrics = Browser.TextMetrics.metricsForStyle style
            let annotationBaseline = annotationY + annotationMetrics.Ascender
            let baseBaseline = baseY + baseMetrics.Ascender

            // Paint annotation (smaller, above)
            ops.Add(SetFillColor style.Color)
            emitShapedText ops annotationText annotationX annotationBaseline style.FontFamily annotationSize (fontWeightToInt style.FontWeight) (fontStyleToItalic style.FontStyle) 0.0

            // Paint base text
            let mutable curX = baseX
            for child in baseChildren do
                match child.text with
                | Some t ->
                    emitShapedText ops t curX baseBaseline style.FontFamily baseSize (fontWeightToInt style.FontWeight) (fontStyleToItalic style.FontStyle) 0.0
                    curX <- curX + Browser.TextMetrics.measureTextForStyle style t
                | None ->
                    curX <- curX + child.width

            true  // Ruby was painted

/// Draw a placeholder outline for missing/failed images and iframes
let drawPlaceholder (ops: ResizeArray<DrawOp>) x y w h =
    ops.Add(SetStrokeColor (Color.gray 150uy))
    ops.Add(SetLineWidth 1.0)
    ops.Add(StrokeRect(x, y, w, h))

/// Rendered (width, height, x, y) of replaced content after object-fit and object-position.
let private objectFitRect (fit: Style.ObjectFit) (position: (float * float) option) (imgW: float) (imgH: float) contentX contentY contentW contentH =
    let positioned w h =
        let freeX, freeY = contentW - w, contentH - h
        match position with
        | Some (x, y) -> w, h, contentX + freeX * (x / 100.0), contentY + freeY * (y / 100.0)
        | None -> w, h, contentX + freeX * 0.5, contentY + freeY * 0.5
    match fit with
    | Style.ObjContain ->
        let scale = min (contentW / imgW) (contentH / imgH)
        positioned (imgW * scale) (imgH * scale)
    | Style.ObjCover ->
        let scale = max (contentW / imgW) (contentH / imgH)
        positioned (imgW * scale) (imgH * scale)
    | Style.ObjNone -> positioned imgW imgH
    | Style.ObjScaleDown ->
        if imgW <= contentW && imgH <= contentH then positioned imgW imgH
        else
            let scale = min (contentW / imgW) (contentH / imgH)
            positioned (imgW * scale) (imgH * scale)
    | Style.ObjFill -> (contentW, contentH, contentX, contentY)


let private tryFindAttrCI (name: string) (attrs: Map<string, string>) =
    attrs
    |> Seq.tryPick (fun kv ->
        if System.String.Equals(kv.Key, name, System.StringComparison.OrdinalIgnoreCase) then Some kv.Value
        else None)

let private tryParseIntAttr (name: string) (attrs: Map<string, string>) =
    match tryFindAttrCI name attrs with
    | Some value ->
        match System.Int32.TryParse(value.Trim()) with
        | true, n -> Some n
        | false, _ -> None
    | None -> None

let private isHtmlBooleanAttrPresent (name: string) (attrs: Map<string, string>) =
    tryFindAttrCI name attrs |> Option.isSome

/// Stack tracking current overflow clip width for text-overflow: ellipsis
let private clipWidthStack = System.Collections.Generic.Stack<float>()

/// Paint a layout box at absolute canvas coordinates with optional parent context
let private resolveMaskUrl (box: MLayoutBox) : string option =
    let maskVal prop =
        match Map.tryFind prop box.computed with
        | Some ((CssParser.Unresolved _ | CssParser.WithUrlBase _) as v) -> Some (Cascade.resolveVarFor prop box.computed v)
        | other -> other
    let urlOf prop =
        match maskVal prop with
        | Some (CssParser.Keyword s) ->
            let t = s.TrimStart()
            if t.Equals("none", StringComparison.OrdinalIgnoreCase) then None
            else
                match CssParser.CssScan.firstUrlArgument t with
                | Some u when not (u.StartsWith("#")) -> Some u
                | _ -> None
        | _ -> None
    urlOf "mask-image"
    |> Option.orElseWith (fun () -> urlOf "-webkit-mask-image")
    |> Option.orElseWith (fun () -> urlOf "mask")
    |> Option.orElseWith (fun () -> urlOf "-webkit-mask")

let private resolveMaskGradient (box: MLayoutBox) : Style.Gradient option =
    let maskVal prop =
        match Map.tryFind prop box.computed with
        | Some ((CssParser.Unresolved _ | CssParser.WithUrlBase _) as v) -> Some (Cascade.resolveVarFor prop box.computed v)
        | other -> other
    let gradOf prop =
        match maskVal prop with
        | Some (CssParser.Gradient g) -> Some (Cascade.convertGradientLayer g)
        | Some (CssParser.Gradients (g :: _)) -> Some (Cascade.convertGradientLayer g)
        | Some (CssParser.Keyword s) ->
            let t = s.Trim()
            if t.Equals("none", StringComparison.OrdinalIgnoreCase) || CssParser.CssScan.firstUrlArgument t |> Option.isSome then None
            else
                CssParser.parseGradientLayer t
                |> Option.orElseWith (fun () -> Cascade.extractGradientFunction t |> Option.bind CssParser.parseGradientLayer)
                |> Option.map Cascade.convertGradientLayer
        | _ -> None
    gradOf "mask-image"
    |> Option.orElseWith (fun () -> gradOf "-webkit-mask-image")
    |> Option.orElseWith (fun () -> gradOf "mask")
    |> Option.orElseWith (fun () -> gradOf "-webkit-mask")

let private emitGradientOps (ops: ResizeArray<DrawOp>) (gradient: Style.Gradient) (tx: float) (ty: float) (tw: float) (th: float) (tileRadius: float option) =
    match gradient with
    | Style.LinearGradient (dir, stops, repeating) ->
        let angle =
            match dir with
            | Style.ToTop -> 0.0
            | Style.ToBottom -> 180.0
            | Style.ToLeft -> 270.0
            | Style.ToRight -> 90.0
            | Style.ToTopLeft -> 315.0
            | Style.ToTopRight -> 45.0
            | Style.ToBottomLeft -> 225.0
            | Style.ToBottomRight -> 135.0
            | Style.Angle deg -> deg
        let rad = angle * System.Math.PI / 180.0
        let lineLen = abs (tw * sin rad) + abs (th * cos rad)
        let colorStops = resolveGradientColorStops (Some lineLen) stops
        ops.Add(FillLinearGradient(tx, ty, tw, th, angle, colorStops, tileRadius, repeating))
    | Style.RadialGradient (_shape, size, position, radiusPx, stops, repeating) ->
        let (atXpct, atYpct) = position |> Option.defaultValue (50.0, 50.0)
        let cx = tx + tw * atXpct / 100.0
        let cy = ty + th * atYpct / 100.0
        let r =
            match radiusPx with
            | Some rp -> rp
            | None ->
                let dl = abs (cx - tx)
                let dr = abs ((tx + tw) - cx)
                let dt = abs (cy - ty)
                let db = abs ((ty + th) - cy)
                match size with
                | Style.ClosestSide -> List.min [dl; dr; dt; db]
                | Style.FarthestSide -> List.max [dl; dr; dt; db]
                | Style.ClosestCorner ->
                    let mx = min dl dr
                    let my = min dt db
                    sqrt (mx * mx + my * my)
                | Style.FarthestCorner ->
                    let mx = max dl dr
                    let my = max dt db
                    sqrt (mx * mx + my * my)
        let colorStops = resolveGradientColorStops None stops
        ops.Add(FillRadialGradient(tx, ty, tw, th, cx, cy, max 0.0 r, colorStops, tileRadius, repeating))
    | Style.ConicGradient (fromAngle, atX, atY, stops, repeating) ->
        let colorStops = resolveGradientColorStops None stops
        ops.Add(FillConicGradient(tx, ty, tw, th, fromAngle, atX, atY, colorStops, tileRadius, repeating))

let private buildImageMaskOps (box: MLayoutBox) (style: Style.Style) (imgState: Browser.ResourceStore.ImageState) (x: float) (y: float) (w: float) (h: float) : DrawOp list =
    if w <= 0.0 || h <= 0.0 then [] else
    let maskVal prop =
        match Map.tryFind prop box.computed with
        | Some ((CssParser.Unresolved _ | CssParser.WithUrlBase _) as v) -> Some (Cascade.resolveVarFor prop box.computed v)
        | other -> other
    let parseMaskAxis (tok: CssParser.Value) =
        match tok with
        | CssParser.Keyword kw when kw.Equals("auto", StringComparison.OrdinalIgnoreCase) -> Some Style.SizeAuto
        | CssParser.Length (v, "%") -> Some (Style.SizePercent v)
        | CssParser.Length (v, "em") -> Some (Style.SizePx (v * style.FontSize))
        | CssParser.Length (v, "rem") -> Some (Style.SizePx (v * 16.0))
        | CssParser.Length (v, _) -> Some (Style.SizePx v)
        | CssParser.Calc _ ->
            match Units.resolveWithPercentageBase None Units.Context.defaults tok with
            | Some px -> Some (Style.SizePx px)
            | None -> None
        | _ -> None
    let parseMaskSize = function
        | Some (CssParser.Keyword s) ->
            let t = s.Trim().ToLowerInvariant()
            if t = "cover" then Some Style.Cover
            elif t = "contain" then Some Style.Contain
            elif t = "auto" then Some Style.AutoSize
            else
                let parts = t.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
                if parts.Length = 1 then
                    parseMaskAxis (CssParser.parseValue parts.[0]) |> Option.map (fun mw -> Style.ExplicitSize (mw, Style.SizeAuto))
                elif parts.Length >= 2 then
                    match parseMaskAxis (CssParser.parseValue parts.[0]), parseMaskAxis (CssParser.parseValue parts.[1]) with
                    | Some mw, Some mh -> Some (Style.ExplicitSize (mw, mh))
                    | _ -> None
                else None
        | Some (CssParser.Length _ as v) ->
            parseMaskAxis v |> Option.map (fun mw -> Style.ExplicitSize (mw, Style.SizeAuto))
        | _ -> None
    let maskSize =
        parseMaskSize (maskVal "mask-size")
        |> Option.orElseWith (fun () -> parseMaskSize (maskVal "-webkit-mask-size"))
    let parseMaskPos = function
        | Some (CssParser.Keyword s) -> Cascade.parseBackgroundPositionValues s |> List.tryHead
        | Some (CssParser.Length (v, "%")) -> Some { Style.X = { Style.Percent = v; Style.Offset = 0.0 }; Style.Y = { Style.Percent = 50.0; Style.Offset = 0.0 } }
        | Some (CssParser.Length (v, _)) -> Some { Style.X = { Style.Percent = 0.0; Style.Offset = v }; Style.Y = { Style.Percent = 50.0; Style.Offset = 0.0 } }
        | _ -> None
    let maskPosValue =
        parseMaskPos (maskVal "mask-position")
        |> Option.orElseWith (fun () -> parseMaskPos (maskVal "-webkit-mask-position"))
        |> Option.orElseWith (fun () ->
            match maskVal "mask" |> Option.orElseWith (fun () -> maskVal "-webkit-mask") with
            | Some (CssParser.Keyword s) when s.ToLowerInvariant().Contains("center") ->
                Cascade.parseBackgroundPositionValues "center" |> List.tryHead
            | _ -> None)
    let parseRepeat = function
        | Some (CssParser.Keyword s) ->
            let low = s.ToLowerInvariant()
            if low.Contains("no-repeat") then Some Style.NoRepeat
            elif low.Contains("repeat-x") then Some Style.RepeatX
            elif low.Contains("repeat-y") then Some Style.RepeatY
            elif low.Contains("repeat") then Some Style.Repeat
            else None
        | _ -> None
    let maskRepeat =
        parseRepeat (maskVal "mask-repeat")
        |> Option.orElseWith (fun () -> parseRepeat (maskVal "-webkit-mask-repeat"))
        |> Option.orElseWith (fun () -> parseRepeat (maskVal "mask"))
        |> Option.orElseWith (fun () -> parseRepeat (maskVal "-webkit-mask"))
    let maskOps = ResizeArray<DrawOp>()
    let placeTiles imgW imgH drawTile =
        let (finalW, finalH) = calculateBackgroundSize maskSize w h imgW imgH
        if finalW > 0.0 && finalH > 0.0 then
            let (posX, posY) =
                match maskPosValue with
                | Some _ -> calculateBackgroundPositionValue maskPosValue x y w h finalW finalH
                | None -> (x, y)
            let tiles = planBackgroundTiles maskRepeat x y w h posX posY finalW finalH
            let mutable drawn = 0
            for tileY in tiles.Ys do
                for tileX in tiles.Xs do
                    if drawn < 64 then
                        drawn <- drawn + 1
                        drawTile tileX tileY tiles.TileWidth tiles.TileHeight
    match imgState with
    | Browser.ResourceStore.SvgReady (source, Some (iw, ih)) when iw > 0 && ih > 0 ->
        let (finalW, finalH) = calculateBackgroundSize maskSize w h (float iw) (float ih)
        if finalW > 0.0 && finalH > 0.0 then
            let (posX, posY) =
                match maskPosValue with
                | Some _ -> calculateBackgroundPositionValue maskPosValue x y w h finalW finalH
                | None -> (x, y)
            let tiles = planBackgroundTiles maskRepeat x y w h posX posY finalW finalH
            let pw = max 1 (int (System.Math.Round tiles.TileWidth))
            let ph = max 1 (int (System.Math.Round tiles.TileHeight))
            let tileOps = renderSvgSource source 0.0 0.0 (float pw) (float ph)
            if not tileOps.IsEmpty then
                if tiles.Xs.Length <= 1 && tiles.Ys.Length <= 1 then
                    for ty in tiles.Ys do
                        for tx in tiles.Xs do
                            maskOps.Add(Save)
                            maskOps.Add(Translate(tx, ty))
                            if abs (tiles.TileWidth - float pw) > 0.01 || abs (tiles.TileHeight - float ph) > 0.01 then
                                maskOps.Add(Scale(tiles.TileWidth / float pw, tiles.TileHeight / float ph))
                            maskOps.AddRange(tileOps)
                            maskOps.Add(Restore)
                else
                    let rx, ry, rw, rh =
                        match maskRepeat with
                        | Some Style.RepeatX -> x, posY, w, tiles.TileHeight
                        | Some Style.RepeatY -> posX, y, tiles.TileWidth, h
                        | _ -> x, y, w, h
                    let relX = rx - posX
                    let relY = ry - posY
                    let rectPath = sprintf "M %g %g H %g V %g H %g Z" relX relY (relX + rw) (relY + rh) relX
                    maskOps.Add(Save)
                    maskOps.Add(Translate(posX, posY))
                    maskOps.Add(FillPathWithPattern(rectPath, DrawOp.NonZero, tileOps, tiles.TileWidth, tiles.TileHeight))
                    maskOps.Add(Restore)
    | Browser.ResourceStore.SvgReady (source, _) ->
        let (finalW, finalH) =
            match maskSize with
            | Some (Style.ExplicitSize _) -> calculateBackgroundSize maskSize w h w h
            | _ -> (w, h)
        if finalW > 0.0 && finalH > 0.0 then
            let (posX, posY) =
                match maskPosValue with
                | Some _ -> calculateBackgroundPositionValue maskPosValue x y w h finalW finalH
                | None -> (x, y)
            maskOps.AddRange(renderSvgSource source posX posY finalW finalH)
    | Browser.ResourceStore.ImageReady bitmap when bitmap.W > 0 && bitmap.H > 0 ->
        placeTiles (float bitmap.W) (float bitmap.H) (fun tx ty tw th -> maskOps.Add(DrawImage(tx, ty, tw, th, bitmap)))
    | _ -> ()
    maskOps |> List.ofSeq

let mutable private rootPropagatesBodyOverflow = false

/// Top-layer boxes met while painting the tree, which are painted after it (with what painting
/// them needs: their absolute origin, parent tag, index and SVG context).
let private deferredTopLayer =
    System.Collections.Generic.Dictionary<int, float * float * MLayoutBox * string * int * SvgContext>()

let rec private collectTextMaskOps (isRoot: bool) (absX: float) (absY: float) (box: MLayoutBox) (maskOps: ResizeArray<DrawOp>) =
    if box.style.Display = Style.DisplayNone then ()
    elif not isRoot && (box.style.Position = Style.Absolute || box.style.Position = Style.Fixed) then ()
    elif box.tag = "metadata" || box.tag.Contains(":") then ()
    else
        let style =
            if box.nodeId > 0 then
                match Map.tryFind box.nodeId styleOverrides with
                | Some s -> s
                | None -> box.style
            else box.style
        if (style.Opacity |> Option.exists (fun o -> o <= 0.0)) then ()
        else
            let bx = if isRoot then absX else absX + box.x
            let by = if isRoot then absY else absY + box.y
            let isVis =
                match style.Visibility with
                | Some Style.VisibilityHidden | Some Style.VisibilityCollapse -> false
                | _ -> true
            if isVis then
                match box.tag, box.text with
                | ("text" | "pseudo"), Some text when text <> "" ->
                    let whiteSpace = TextLayout.parseWhiteSpace style.WhiteSpace
                    let textAlign = TextLayout.parseTextAlignDir style.TextAlign (style.Direction = Some "rtl")
                    let transformedText = TextLayout.applyTextTransform text style.TextTransform
                    let letterSpacing = style.LetterSpacing |> Option.defaultValue 0.0
                    let textIndent = style.TextIndent |> Option.defaultValue 0.0
                    let textMetrics = Browser.TextMetrics.metricsForStyle style
                    let fw = fontWeightToInt style.FontWeight
                    let fi = fontStyleToItalic style.FontStyle
                    let fontHeight = textMetrics.Ascender + abs textMetrics.Descender
                    let mutable headerWritten = false
                    let ensureHeader () =
                        if not headerWritten then
                            headerWritten <- true
                            maskOps.Add(SetFillColor Color.white)
                            maskOps.Add(SetFont(style.FontFamily, style.FontSize, fw, fi))
                    match box.textPaint with
                    | PositionedText ->
                        if not (box.width = 0.0 && box.height = 0.0) &&
                           (whiteSpace <> TextLayout.PreLine && whiteSpace <> TextLayout.PreWrap ||
                            not (transformedText |> Seq.forall (fun c -> c = ' ' || c = '\t' || c = '\r'))) then
                            let fragmentX = bx + textIndent
                            let lineHeight = style.FontSize * (style.LineHeight |> Option.defaultValue 1.15)
                            if lineHeight >= 0.0 then
                                ensureHeader ()
                                let baselineY = by + (lineHeight - fontHeight) / 2.0 + textMetrics.Ascender
                                emitShapedText maskOps transformedText fragmentX baselineY style.FontFamily style.FontSize fw fi letterSpacing
                    | MeasuredText (lines, _) ->
                        for line in lines do
                            if line.Height >= 0.0 then
                                let lineX =
                                    match line.Words with
                                    | (_, offset) :: _ -> bx + offset + (if by = absY then textIndent else 0.0)
                                    | [] -> bx + (if by = absY then textIndent else 0.0)
                                let justify = textAlign = TextLayout.Justify && line.Words.Length > 1
                                let baselineY = by + line.Y + (line.Height - fontHeight) / 2.0 + textMetrics.Ascender
                                if justify then
                                    ensureHeader ()
                                    let firstOffset = match line.Words with (_, offset) :: _ -> offset | [] -> 0.0
                                    for (word, wordX) in line.Words do
                                        emitShapedText maskOps word.Text (lineX + wordX - firstOffset) baselineY style.FontFamily style.FontSize fw fi letterSpacing
                                elif line.Text.Length > 0 then
                                    ensureHeader ()
                                    emitShapedText maskOps line.Text lineX baselineY style.FontFamily style.FontSize fw fi letterSpacing
                    | NoText -> ()
                | _ -> ()
            for child in box.children do
                collectTextMaskOps false bx by child maskOps

let private parseCssClipPath (text: string) (x: float) (y: float) (w: float) (h: float) (fontSize: float) : string option =
    let s = text.Trim()
    let lower = s.ToLowerInvariant()
    let splitTopCommas (inner: string) =
        let items = ResizeArray<string>()
        let mutable start = 0
        let mutable depth = 0
        for i in 0 .. inner.Length - 1 do
            let ch = inner.[i]
            if ch = '(' then depth <- depth + 1
            elif ch = ')' && depth > 0 then depth <- depth - 1
            elif ch = ',' && depth = 0 then
                items.Add(inner.Substring(start, i - start).Trim())
                start <- i + 1
        let tail = inner.Substring(start).Trim()
        if tail <> "" then items.Add(tail)
        List.ofSeq items
    let splitWsTokens (part: string) =
        part.Split([| ' '; '\t'; '\r'; '\n' |], System.StringSplitOptions.RemoveEmptyEntries)
    let resolveCoord (tok: string) (origin: float) (span: float) (isRelative: bool) : float option =
        let t = tok.Trim().ToLowerInvariant()
        let baseOff = if isRelative then 0.0 else origin
        if t = "left" || t = "top" then Some baseOff
        elif t = "center" then Some (baseOff + span * 0.5)
        elif t = "right" || t = "bottom" then Some (baseOff + span)
        elif t.EndsWith("%") then
            match Double.TryParse(t.Substring(0, t.Length - 1), Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
            | true, pct -> Some (baseOff + span * pct / 100.0)
            | _ -> None
        elif t.EndsWith("px") then
            match Double.TryParse(t.Substring(0, t.Length - 2), Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
            | true, px -> Some (baseOff + px)
            | _ -> None
        elif t.EndsWith("rem") || t.EndsWith("em") then
            let suffixLen = if t.EndsWith("rem") then 3 else 2
            match Double.TryParse(t.Substring(0, t.Length - suffixLen), Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
            | true, em -> Some (baseOff + em * fontSize)
            | _ -> None
        else
            match Double.TryParse(t, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
            | true, n -> Some (baseOff + n)
            | _ -> None
    let resolvePair (t0: string) (t1: string) (isRel: bool) =
        match resolveCoord t0 x w isRel, resolveCoord t1 y h isRel with
        | Some px, Some py -> Some (px, py)
        | _ -> None
    if lower.StartsWith("shape(") && s.EndsWith(")") then
        let inner = s.Substring(6, s.Length - 7).Trim()
        let parts = splitTopCommas inner
        let cmds =
            match parts with
            | head :: rest when head.ToLowerInvariant() = "evenodd" || head.ToLowerInvariant() = "nonzero" -> rest
            | _ -> parts
        let sb = System.Text.StringBuilder()
        let appendNum (v: float) = sb.Append(sprintf "%g " v) |> ignore
        let mutable ok = not cmds.IsEmpty && w > 0.0 && h > 0.0
        for seg in cmds do
            if ok then
                let toks = splitWsTokens seg
                let tl = toks |> Array.map (fun t -> t.ToLowerInvariant())
                if tl.Length = 0 then ()
                elif tl.[0] = "close" then sb.Append("Z ") |> ignore
                elif tl.[0] = "from" && toks.Length >= 3 then
                    match resolvePair toks.[1] toks.[2] false with
                    | Some (px, py) -> sb.Append("M ") |> ignore; appendNum px; appendNum py
                    | None -> ok <- false
                elif (tl.[0] = "move" || tl.[0] = "line") && toks.Length >= 4 && (tl.[1] = "to" || tl.[1] = "by") then
                    let isRel = tl.[1] = "by"
                    let code =
                        if tl.[0] = "move" then (if isRel then "m " else "M ")
                        else (if isRel then "l " else "L ")
                    match resolvePair toks.[2] toks.[3] isRel with
                    | Some (px, py) -> sb.Append(code) |> ignore; appendNum px; appendNum py
                    | None -> ok <- false
                elif tl.[0] = "hline" && toks.Length >= 3 && (tl.[1] = "to" || tl.[1] = "by") then
                    let isRel = tl.[1] = "by"
                    match resolveCoord toks.[2] x w isRel with
                    | Some px -> sb.Append(if isRel then "h " else "H ") |> ignore; appendNum px
                    | None -> ok <- false
                elif tl.[0] = "vline" && toks.Length >= 3 && (tl.[1] = "to" || tl.[1] = "by") then
                    let isRel = tl.[1] = "by"
                    match resolveCoord toks.[2] y h isRel with
                    | Some py -> sb.Append(if isRel then "v " else "V ") |> ignore; appendNum py
                    | None -> ok <- false
                elif tl.[0] = "curve" && toks.Length >= 7 && (tl.[1] = "to" || tl.[1] = "by") && tl.[4] = "with" then
                    let isRel = tl.[1] = "by"
                    let sepIdx = Array.tryFindIndex ((=) "/") tl
                    match resolvePair toks.[2] toks.[3] isRel, resolvePair toks.[5] toks.[6] isRel with
                    | Some (ex, ey), Some (c1x, c1y) ->
                        match sepIdx with
                        | Some si when si + 2 < toks.Length ->
                            match resolvePair toks.[si + 1] toks.[si + 2] isRel with
                            | Some (c2x, c2y) ->
                                sb.Append(if isRel then "c " else "C ") |> ignore
                                appendNum c1x; appendNum c1y; appendNum c2x; appendNum c2y; appendNum ex; appendNum ey
                            | None -> ok <- false
                        | None ->
                            sb.Append(if isRel then "q " else "Q ") |> ignore
                            appendNum c1x; appendNum c1y; appendNum ex; appendNum ey
                        | _ -> ok <- false
                    | _ -> ok <- false
                elif tl.[0] = "smooth" && toks.Length >= 4 && (tl.[1] = "to" || tl.[1] = "by") then
                    let isRel = tl.[1] = "by"
                    match resolvePair toks.[2] toks.[3] isRel with
                    | Some (ex, ey) ->
                        if toks.Length >= 7 && tl.[4] = "with" then
                            match resolvePair toks.[5] toks.[6] isRel with
                            | Some (c2x, c2y) ->
                                sb.Append(if isRel then "s " else "S ") |> ignore
                                appendNum c2x; appendNum c2y; appendNum ex; appendNum ey
                            | None -> ok <- false
                        else
                            sb.Append(if isRel then "t " else "T ") |> ignore
                            appendNum ex; appendNum ey
                    | None -> ok <- false
                else
                    ok <- false
        let out =
            let t = sb.ToString().Trim()
            if t = "" || t.EndsWith("Z") then t else t + " Z"
        if ok && out <> "" then Some out else None
    elif lower.StartsWith("polygon(") && s.EndsWith(")") then
        let inner = s.Substring(8, s.Length - 9).Trim()
        let parts = splitTopCommas inner
        let pts =
            match parts with
            | head :: rest when head.ToLowerInvariant() = "evenodd" || head.ToLowerInvariant() = "nonzero" -> rest
            | _ -> parts
        let sb = System.Text.StringBuilder()
        let mutable ok = not pts.IsEmpty && w > 0.0 && h > 0.0
        let mutable idx = 0
        for p in pts do
            if ok then
                let toks = splitWsTokens p
                if toks.Length >= 2 then
                    match resolvePair toks.[0] toks.[1] false with
                    | Some (px, py) ->
                        sb.Append(if idx = 0 then "M " else "L ") |> ignore
                        sb.Append(sprintf "%g %g " px py) |> ignore
                        idx <- idx + 1
                    | None -> ok <- false
                else ok <- false
        if ok && idx > 0 then Some (sb.ToString() + "Z") else None
    elif lower.StartsWith("inset(") && s.EndsWith(")") then
        let inner = s.Substring(6, s.Length - 7).Trim()
        let toks = splitWsTokens inner
        let roundIdx = toks |> Array.tryFindIndex (fun t -> t.Equals("round", StringComparison.OrdinalIgnoreCase))
        let edgeToks =
            match roundIdx with
            | Some i -> toks.[0 .. i - 1]
            | None -> toks
        if edgeToks.Length >= 1 && edgeToks.Length <= 4 then
            let (ts, rs, bs, ls) =
                match edgeToks.Length with
                | 1 -> edgeToks.[0], edgeToks.[0], edgeToks.[0], edgeToks.[0]
                | 2 -> edgeToks.[0], edgeToks.[1], edgeToks.[0], edgeToks.[1]
                | 3 -> edgeToks.[0], edgeToks.[1], edgeToks.[2], edgeToks.[1]
                | _ -> edgeToks.[0], edgeToks.[1], edgeToks.[2], edgeToks.[3]
            match resolveCoord ts 0.0 h true, resolveCoord rs 0.0 w true, resolveCoord bs 0.0 h true, resolveCoord ls 0.0 w true with
            | Some topOff, Some rightOff, Some bottomOff, Some leftOff ->
                let x0 = x + leftOff
                let y0 = y + topOff
                let x1 = x + w - rightOff
                let y1 = y + h - bottomOff
                if x1 <= x0 || y1 <= y0 then
                    Some (sprintf "M %g %g Z" x0 y0)
                else
                    let rw = x1 - x0
                    let rh = y1 - y0
                    let roundR =
                        match roundIdx with
                        | Some i when i + 1 < toks.Length ->
                            match resolveCoord toks.[i + 1] 0.0 (min rw rh) true with
                            | Some r when r > 0.0 -> Some r
                            | _ -> None
                        | _ -> None
                    match roundR with
                    | Some r -> Some (roundedRectPathDataXY x0 y0 rw rh (r, r) (r, r) (r, r) (r, r))
                    | None -> Some (sprintf "M %g %g H %g V %g H %g Z" x0 y0 x1 y1 x0)
            | _ -> None
        else None
    else None

let rec paintBoxWithContext (stacking: StackingPlan option) (absX: float) (absY: float) (box: MLayoutBox) (parentTag: string option) (childIndex: int) (listMarkerValue: int option) (svgCtx: SvgContext) : DrawOp list =
    // Skip display:none elements entirely — layout gives them zero-size boxes
    // but without attrs, so paint code may misinterpret them (e.g. input type default)
    if box.style.Display = Style.DisplayNone then [] else
    let maskImageState =
        if svgCtx.InViewport then None
        else resolveMaskUrl box |> Option.map Browser.ResourceStore.image
    if (match maskImageState with Some (Browser.ResourceStore.ImagePending | Browser.ResourceStore.ImageFailed _) -> true | _ -> false) then [] else
    // Skip SVG metadata elements and their entire subtree (e.g. <metadata>, <dc:format>, <rdf:RDF>)
    if box.tag = "metadata" || box.tag.Contains(":") then [] else

    let ops = ResizeArray<DrawOp>()

    // Apply transition style overrides for visual properties
    let style =
        let computed =
            if box.nodeId > 0 then
                match Map.tryFind box.nodeId styleOverrides with
                | Some s -> s
                | None -> box.style
            else box.style
        resolvePercentageCornerRadii (max 0.0 box.width) (max 0.0 box.height) computed

    // CSS opacity: 0 hides the entire stacking-context subtree cleanly (never resurrected by descendants).
    if (style.Opacity |> Option.exists (fun o -> o <= 0.0)) then [] else

    // Only the outer SVG is an HTML box. Its graphics descendants draw in the
    // current SVG user coordinate system, never at their HTML flow positions.
    let baseX = if svgCtx.InViewport then 0. else absX + box.x
    let baseY = if svgCtx.InViewport then 0. else absY + box.y
    let x, y = baseX, baseY
    let svgLength name basis fallback = Svg.Geometry.length box.attrs name basis style.FontSize fallback
    let mutable childViewportW = svgCtx.ViewportW
    let mutable childViewportH = svgCtx.ViewportH
    // Fixed boxes are laid out against the viewport but the display list is in
    // document coordinates; keep them in the viewport when the host scrolls.
    let isFixed = style.Position = Style.Fixed
    let appliedFixed =
        isFixed && fixedDepth = 0 &&
        (scrollIndependentLayers || viewportPaintContext.ScrollX <> 0.0 || viewportPaintContext.ScrollY <> 0.0)
    if isFixed then fixedDepth <- fixedDepth + 1
    if appliedFixed then
        ops.Add(Save)
        if scrollIndependentLayers then ops.Add(TranslateViewportFixed)
        else ops.Add(Translate(viewportPaintContext.ScrollX, viewportPaintContext.ScrollY))


    // position:sticky — shift the box back toward the scrollport edge as the nearest
    // scrolling ancestor scrolls, then clamp the visual translation inside the sticky
    // containing block. Layout stays at the natural position.
    let appliedSticky =
        if style.Position = Style.Sticky && stickyScrollCtx.Count > 0 then
            let (sx, sy, portX, portY, portW, portH) = stickyScrollCtx.Peek()
            let containingBlock =
                if stickyContainingBlockCtx.Count > 0 then Some (stickyContainingBlockCtx.Peek())
                else None
            if scrollIndependentLayers && stickyScrollCtx.Count = 1
               && (style.Left.IsSome || style.Right.IsSome || style.Top.IsSome || style.Bottom.IsSome) then
                ops.Add(Save)
                ops.Add(TranslateViewportSticky(baseX, baseY, box.width, box.height, style.Left, style.Right, style.Top, style.Bottom, containingBlock, portX, portY, portW, portH))
                true
            else
                let dx =
                    match style.Left, style.Right with
                    | Some l, _ ->
                        let desired = max 0.0 (portX + l - baseX + sx)
                        match containingBlock with
                        | Some (cbX, _, cbW, _) -> min desired (max 0.0 (cbX + cbW - baseX - box.width))
                        | None -> desired
                    | None, Some r ->
                        let desired = min 0.0 (portX + portW - r - box.width - baseX + sx)
                        match containingBlock with
                        | Some (cbX, _, _, _) -> max desired (min 0.0 (cbX - baseX))
                        | None -> desired
                    | None, None -> 0.0
                let dy =
                    match style.Top, style.Bottom with
                    | Some t, _ ->
                        let desired = max 0.0 (portY + t - baseY + sy)
                        match containingBlock with
                        | Some (_, cbY, _, cbH) -> min desired (max 0.0 (cbY + cbH - baseY - box.height))
                        | None -> desired
                    | None, Some b ->
                        min 0.0 (portY + portH - b - box.height - baseY + sy)
                    | None, None -> 0.0
                if abs dx > 0.5 || abs dy > 0.5 then
                    ops.Add(Save)
                    ops.Add(Translate(dx, dy))
                    true
                else false
        else false


    // For inline elements, compute half-leading offset for background/border painting.
    // CSS: backgrounds/borders on inline non-replaced elements cover the content area
    // (approximately font-size), not the full line-height area.
    let (bgY, bgH) =
        if style.Display = Style.Inline && box.tag <> "text" && not box.children.IsEmpty then
            let lhMultiplier = style.LineHeight |> Option.defaultValue 1.15
            let halfLeading = max 0.0 (style.FontSize * (lhMultiplier - 1.0) / 2.0)
            (y + halfLeading, box.height - 2.0 * halfLeading)
        else
            (y, box.height)

    // Check visibility - if hidden, skip painting this element's visuals (but still paint children)
    let isVisible =
        match style.Visibility with
        | Some Style.VisibilityHidden | Some Style.VisibilityCollapse -> false
        | _ -> true

    // Track whether we applied opacity/transforms/filters (only when visible)
    let mutable appliedOpacity = false
    let mutable appliedTransforms = false
    let mutable appliedFilters = false
    let mutable appliedBlendMode = false
    let mutable appliedSvgTransform = false  // For SVG <g> and <svg> elements
    let mutable appliedSvgViewportClip = false  // For SVG viewport clip
    let mutable appliedSvgGroupClip = false  // For an SVG <g clip-path>
    let mutable appliedSvgGroupMask = false  // For an SVG <g mask>
    let mutable appliedSvgFilter = false  // For SVG filter attribute on groups

    // Helper to convert Style.FilterFunction to DrawOp.Filter
    let convertFilter (f: Style.FilterFunction) : DrawOp.Filter =
        match f with
        | Style.Grayscale v -> DrawOp.FilterGrayscale v
        | Style.Sepia v -> DrawOp.FilterSepia v
        | Style.Brightness v -> DrawOp.FilterBrightness v
        | Style.Contrast v -> DrawOp.FilterContrast v
        | Style.Saturate v -> DrawOp.FilterSaturate v
        | Style.Invert v -> DrawOp.FilterInvert v
        | Style.Opacity v -> DrawOp.FilterOpacity v
        | Style.Blur v -> DrawOp.FilterBlur v
        | Style.HueRotate v -> DrawOp.FilterHueRotate v

    // All visual painting is conditional on visibility
    if isVisible then
        match style.MixBlendMode with
        | Some mode when mode <> "normal" ->
            ops.Add(SaveBlendMode mode)
            appliedBlendMode <- true
        | _ -> ()

        // Apply filters (if any, wrap entire element in a layer)
        match style.Filter with
        | Some filters when not filters.IsEmpty ->
            let drawFilters = filters |> List.map convertFilter
            ops.Add(SaveLayerWithFilters(x, y, box.width, box.height, drawFilters))
            appliedFilters <- true
        | _ -> ()

        // Apply opacity (if < 1.0, wrap entire element)
        match style.Opacity with
        | Some op when op < 1.0 ->
            ops.Add(Save)
            ops.Add(SetOpacity op)
            appliedOpacity <- true
        | _ -> ()

        // Apply transforms
        let hasTransforms = style.Transform |> Option.map (not << List.isEmpty) |> Option.defaultValue false
        if hasTransforms then
            ops.Add(Save)
            appliedTransforms <- true

            let ox, oy = Style.transformOrigin style box.width box.height
            let originX = if svgCtx.InViewport then 0. else x + ox
            let originY = if svgCtx.InViewport then 0. else y + oy

            // Translate to origin
            ops.Add(Translate(originX, originY))

            // Apply each transform in order
            match style.Transform with
            | Some transforms ->
                for transform in transforms do
                    match transform with
                    | Style.Translate(tx, ty) -> ops.Add(Translate(tx, ty))
                    | Style.TranslatePercent(xPct, yPct) ->
                        let w,h = if svgCtx.InViewport then svgCtx.ViewportW,svgCtx.ViewportH else box.width,box.height
                        ops.Add(Translate(w * xPct / 100.0, h * yPct / 100.0))
                    | Style.Rotate deg -> ops.Add(Rotate deg)
                    | Style.Scale(sx, sy) -> ops.Add(Scale(sx, sy))
                    | Style.Skew(sx, sy) -> ops.Add(Skew(sx, sy))
                    | Style.Matrix(a, b, c, d, e, f) ->
                        ops.Add(ConcatMatrix(a, b, c, d, e, f))
                    // 3D transforms: 2D fallback
                    | Style.Translate3d(tx, ty, _) -> ops.Add(Translate(tx, ty))
                    | Style.Scale3d(sx, sy, _) -> ops.Add(Scale(sx, sy))
                    | Style.Perspective _ -> ()  // No-op in 2D
            | None -> ()

            // Translate back from origin
            ops.Add(Translate(-originX, -originY))

    let clipRect = Style.positionedClip style box.width box.height
    match clipRect with
    | ValueSome (struct (l,t,r,b)) -> ops.Add(SaveClip(x+l, y+t, max 0.0 (r-l), max 0.0 (b-t)))
    | ValueNone -> ()
    let mutable htmlClipPathApplied = false
    if not svgCtx.InViewport && box.tag <> "svg" then
        let clipVal =
            match Map.tryFind "clip-path" box.computed with
            | Some ((CssParser.Unresolved _ | CssParser.WithUrlBase _) as v) -> Some (Cascade.resolveVarFor "clip-path" box.computed v)
            | other -> other
        match clipVal with
        | Some (CssParser.Keyword clipText) ->
            match parseCssClipPath clipText x bgY box.width bgH style.FontSize with
            | Some pathData ->
                ops.Add(SaveClipPath pathData)
                htmlClipPathApplied <- true
            | None -> ()
        | _ -> ()
    let mutable imageMaskApplied = false
    match maskImageState with
    | Some imgState ->
        let maskOps = buildImageMaskOps box style imgState x bgY box.width bgH
        if not maskOps.IsEmpty then
            ops.Add(SaveMask maskOps)
            imageMaskApplied <- true
    | None when not svgCtx.InViewport ->
        match resolveMaskGradient box with
        | Some grad when box.width > 0.0 && bgH > 0.0 ->
            let maskOps = ResizeArray<DrawOp>()
            emitGradientOps maskOps grad x bgY box.width bgH None
            if maskOps.Count > 0 then
                ops.Add(SaveMask (List.ofSeq maskOps))
                imageMaskApplied <- true
        | _ -> ()
    | None -> ()

    let applySvgMask (targetOps: ResizeArray<DrawOp>) targetBox (ctx: SvgContext) : bool =
        let maskRef =
            match svgProperty targetBox "mask" with
            | Some (CssParser.Keyword s) -> Svg.Gradient.parseUrlRef s
            | _ -> targetBox.attrs.TryFind "mask" |> Option.bind Svg.Gradient.parseUrlRef
        match maskRef with
        | Some maskId ->
            match ctx.Defs.Masks.TryFind maskId, ctx.MaskContents.TryFind maskId with
            | Some maskDef, Some maskChildren when not maskChildren.IsEmpty ->
                let innerCtx = { ctx with Defs = { ctx.Defs with Masks = Map.remove maskId ctx.Defs.Masks } }
                let mOps =
                    maskChildren
                    |> List.collect (fun child -> paintBoxWithContext None 0.0 0.0 child (Some "mask") 0 None innerCtx)
                if mOps.IsEmpty then false
                else
                    let cssAlpha =
                        match ctx.UseScope |> Option.bind (lookupSvgId maskId) |> Option.bind (fun mBox -> svgProperty mBox "mask-type") with
                        | Some (CssParser.Keyword kw) -> kw.Trim().Equals("alpha", StringComparison.OrdinalIgnoreCase)
                        | _ -> false
                    if maskDef.MaskType = "alpha" || cssAlpha then
                        targetOps.Add(SaveMask mOps)
                    else
                        targetOps.Add(SaveMaskLuminance mOps)
                    true
            | _ -> false
        | None -> false

    if isVisible then

        // Outer shadows sit behind the background; inset shadows sit above it.
        let paintBoxShadows inset =
            match style.BoxShadow with
            | Some shadows ->
                for shadow in List.rev shadows do
                    if shadow.Inset = inset then
                        let radius = getCornerRadii style |> Option.map (fun (tl, _, _, _) -> tl) |> Option.defaultValue 0.0
                        ops.Add(DrawBoxShadow(x, bgY, box.width, bgH,
                                              shadow.OffsetX, shadow.OffsetY,
                                              shadow.BlurRadius, shadow.SpreadRadius,
                                              shadow.Color, shadow.Inset, Some radius))
            | None -> ()
        paintBoxShadows false

        // Background, painted bottom-up: color, then url image, then gradient layers.
        // CSS paints the first-listed background layer on top, so gradient layers are
        // emitted in reverse source order, all above any background-color/image.
        let layerClipFor i =
            match style.BackgroundClips with
            | [] -> style.BackgroundClip |> Option.defaultValue Style.ClipBorderBox
            | cs -> List.item (i % List.length cs) cs
        let hasClipText =
            style.BackgroundClip = Some Style.ClipText || List.exists ((=) Style.ClipText) style.BackgroundClips
        let textMaskOps =
            if hasClipText then
                let maskBuf = ResizeArray<DrawOp>()
                collectTextMaskOps true x y box maskBuf
                List.ofSeq maskBuf
            else []
        // Background-color layer (bottom-most)
        (match style.BackgroundColor with
         | Some bg ->
            let colorClip = style.BackgroundClip |> Option.defaultValue Style.ClipBorderBox
            if colorClip = Style.ClipText then
                if not textMaskOps.IsEmpty then
                    let (bx, by, bw, bh) = getBackgroundBoundsForClip Style.ClipBorderBox x bgY box.width bgH style
                    ops.Add(SaveMask textMaskOps)
                    ops.Add(SetFillColor bg)
                    ops.Add(fillRectWithRadius bx by bw bh style)
                    ops.Add(RestoreClip)
            else
                let (bx, by, bw, bh) = getBackgroundBounds x bgY box.width bgH style
                ops.Add(SetFillColor bg)
                ops.Add(fillRectWithRadius bx by bw bh style)
         | None -> ())
        // Background-image (url) layers, painted bottom-up so the first-listed layer is on top.
        let bgImageLayers =
            match style.BackgroundImages with
            | [] -> (match style.BackgroundImage with Some u -> [u] | None -> [])
            | xs -> xs
        // Per-layer position/size/repeat (each cycles if fewer values than layers).
        let layerPositionFor i =
            match style.BackgroundPositions with
            | [] -> style.BackgroundPosition
            | ps -> List.tryItem (i % List.length ps) ps
        let layerPositionValueFor i =
            match style.BackgroundPositionValues with
            | [] -> style.BackgroundPositionValue
            | ps -> List.tryItem (i % List.length ps) ps
        let layerSizeFor i =
            match style.BackgroundSizes with
            | [] -> style.BackgroundSize
            | ss -> List.tryItem (i % List.length ss) ss
        let layerRepeatFor i =
            match style.BackgroundRepeats with
            | [] -> style.BackgroundRepeat
            | rs -> List.tryItem (i % List.length rs) rs
        let layerOriginFor i =
            match style.BackgroundOrigins with
            | [] -> style.BackgroundOrigin |> Option.defaultValue Style.ClipPaddingBox
            | os -> List.item (i % List.length os) os
        // Use the resolved corner radius (getCornerRadii) rather than the raw
        // uniform field — the `border-radius` shorthand expands to the per-corner
        // longhands, so style.BorderRadius is None for e.g. `border-radius: 40px`.
        let bgRadius = match getCornerRadii style with Some (tl, _, _, _) -> Some tl | None -> None
        let emitImageLayer layerIdx url =
            let layerPosition = layerPositionFor layerIdx
            let layerPositionValue = layerPositionValueFor layerIdx
            let layerSize = layerSizeFor layerIdx
            let layerRepeat = layerRepeatFor layerIdx
            let layerOrigin = layerOriginFor layerIdx
            // background-size / -position / -repeat for an image of intrinsic size imgW x imgH:
            // calls drawTile for each tile. They resolve against the background-origin box
            // (default padding-box), except fixed backgrounds, whose positioning area is the viewport.
            let placeTiles (imgW: float) (imgH: float) (drawTile: float -> float -> float -> float -> unit) =
                let (ox, oy, ow, oh) =
                    match style.BackgroundAttachment with
                    | Some Style.AttachFixed when viewportPaintContext.ViewportWidth > 0.0 && viewportPaintContext.ViewportHeight > 0.0 ->
                        usedScrollDependentBackground <- true
                        (viewportPaintContext.ScrollX,
                         viewportPaintContext.ScrollY,
                         viewportPaintContext.ViewportWidth,
                         viewportPaintContext.ViewportHeight)
                    | _ -> getBackgroundOriginBoundsForOrigin layerOrigin x bgY box.width bgH style
                let (finalW, finalH) = calculateBackgroundSize layerSize ow oh imgW imgH
                if finalW > 0.0 && finalH > 0.0 then
                    let (posX, posY) =
                        match layerPositionValue with
                        | Some _ -> calculateBackgroundPositionValue layerPositionValue ox oy ow oh finalW finalH
                        | None -> calculateBackgroundPosition layerPosition ox oy ow oh finalW finalH
                    let tiles = planBackgroundTiles layerRepeat ox oy ow oh posX posY finalW finalH
                    for tileY in tiles.Ys do
                        for tileX in tiles.Xs do
                            drawTile tileX tileY tiles.TileWidth tiles.TileHeight
            match Browser.ResourceStore.image url with
            | Browser.ResourceStore.SvgReady (source, Some (w, h)) when w > 0 && h > 0 ->
                // An SVG with an intrinsic size is sized, positioned and tiled like a bitmap
                // (TodoMVC's 40x40 toggle circle at the left of each item, not stretched to the
                // whole label). Each tile renders the vector source again.
                // At most 1024 tiles: each is a full vector render, and a tiny repeated pattern over
                // a long page would otherwise emit hundreds of thousands of ops.
                let drawn = ref 0
                placeTiles (float w) (float h) (fun tx ty tw th ->
                    if drawn.Value < 1024 then
                        drawn.Value <- drawn.Value + 1
                        ops.AddRange(renderSvgSource source tx ty tw th))
            | Browser.ResourceStore.SvgReady (source, _) ->
                // No intrinsic size: the image fills the background area.
                ops.AddRange(renderSvgSource source x bgY box.width bgH)
            | Browser.ResourceStore.ImageReady bitmap ->
                placeTiles (float bitmap.W) (float bitmap.H) (fun tx ty tw th -> ops.Add(DrawImage(tx, ty, tw, th, bitmap)))
            | Browser.ResourceStore.ImagePending | Browser.ResourceStore.ImageFailed _ -> ()
        let emitGradientLayer layerIdx gradient =
            let paintGradientRect (tx: float) (ty: float) (tw: float) (th: float) =
                let tileRadius =
                    if abs (tx - x) < 0.5 && abs (ty - bgY) < 0.5 && abs (tw - box.width) < 0.5 && abs (th - bgH) < 0.5 then bgRadius
                    else None
                emitGradientOps ops gradient tx ty tw th tileRadius
            let layerPosition = layerPositionFor layerIdx
            let layerPositionValue = layerPositionValueFor layerIdx
            let layerSize = layerSizeFor layerIdx
            let layerRepeat = layerRepeatFor layerIdx
            let layerOrigin = layerOriginFor layerIdx
            let isDefaultPlacement =
                match layerSize with
                | None | Some Style.AutoSize | Some Style.Cover | Some Style.Contain -> true
                | _ -> false
            if isDefaultPlacement
               && layerPosition.IsNone
               && layerPositionValue.IsNone
               && layerOrigin = Style.ClipPaddingBox
               && style.BackgroundAttachment <> Some Style.AttachFixed then
                paintGradientRect x bgY box.width bgH
            else
                let (ox, oy, ow, oh) =
                    match style.BackgroundAttachment with
                    | Some Style.AttachFixed when viewportPaintContext.ViewportWidth > 0.0 && viewportPaintContext.ViewportHeight > 0.0 ->
                        usedScrollDependentBackground <- true
                        (viewportPaintContext.ScrollX,
                         viewportPaintContext.ScrollY,
                         viewportPaintContext.ViewportWidth,
                         viewportPaintContext.ViewportHeight)
                    | _ -> getBackgroundOriginBoundsForOrigin layerOrigin x bgY box.width bgH style
                let resolveGradAxis axis basis =
                    match axis with
                    | Style.SizeAuto -> basis
                    | Style.SizePx px -> max 0.0 px
                    | Style.SizePercent pct -> max 0.0 (basis * pct / 100.0)
                    | Style.SizeCalc expr ->
                        match Units.evalCalcTypedWithPercentageBase (Some basis) Units.Context.defaults expr with
                        | Some (px, Units.CalcLengthPercentageValue) -> max 0.0 px
                        | _ -> basis
                let (finalW, finalH) =
                    match layerSize with
                    | Some (Style.ExplicitSize (wAxis, hAxis)) -> (resolveGradAxis wAxis ow, resolveGradAxis hAxis oh)
                    | _ -> (ow, oh)
                if finalW > 0.0 && finalH > 0.0 then
                    let (posX, posY) =
                        match layerPositionValue with
                        | Some _ -> calculateBackgroundPositionValue layerPositionValue ox oy ow oh finalW finalH
                        | None -> calculateBackgroundPosition layerPosition ox oy ow oh finalW finalH
                    let tiles = planBackgroundTiles layerRepeat x bgY box.width bgH posX posY finalW finalH
                    let mutable drawn = 0
                    for tileY in tiles.Ys do
                        for tileX in tiles.Xs do
                            if drawn < 256 then
                                drawn <- drawn + 1
                                paintGradientRect tileX tileY tiles.TileWidth tiles.TileHeight
        let withBackgroundLayerClip layerIdx paintLayer =
            if layerClipFor layerIdx = Style.ClipText then
                if not textMaskOps.IsEmpty then
                    ops.Add(SaveMask textMaskOps)
                    paintLayer()
                    ops.Add(RestoreClip)
            else
                let didClip = saveBackgroundLayerClip (layerClipFor layerIdx) ops x bgY box.width bgH style
                paintLayer()
                if didClip then ops.Add(RestoreClip)
        match style.BackgroundLayers with
        | _ :: _ as layers ->
            for (layerIdx, layer) in List.rev (List.mapi (fun i layer -> (i, layer)) layers) do
                withBackgroundLayerClip layerIdx (fun () ->
                    match layer with
                    | Style.BackgroundUrl url -> emitImageLayer layerIdx url
                    | Style.BackgroundGradient gradient -> emitGradientLayer layerIdx gradient)
        | [] ->
            // Back-compat path for callers that still populate only the legacy split fields.
            for (layerIdx, url) in List.rev (List.mapi (fun i u -> (i, u)) bgImageLayers) do
                withBackgroundLayerClip layerIdx (fun () -> emitImageLayer layerIdx url)
            for (layerIdx, gradient) in List.rev (List.mapi (fun i g -> (i, g)) style.BackgroundGradients) do
                withBackgroundLayerClip layerIdx (fun () -> emitGradientLayer layerIdx gradient)

        paintBoxShadows true

        // Borders
        let borders = style.BoxModel.Border

        let borderStyleToLineStyle = function
            | BoxModel.Solid -> DrawOp.Solid
            | BoxModel.Dashed -> DrawOp.Dashed
            | BoxModel.Dotted -> DrawOp.Dotted
            | BoxModel.Double -> DrawOp.Double
            | BoxModel.Groove | BoxModel.Ridge | BoxModel.Inset | BoxModel.Outset -> DrawOp.Solid
            | BoxModel.NoBorder | BoxModel.Hidden -> DrawOp.Solid

        // 3D border styles shade each side toward light/dark to fake a bevel. The
        // "lead" sides (top, left) face the light source for outset/ridge.
        let darkenC (c: DrawOp.Color) =
            DrawOp.Color.rgba (byte (float c.R * 0.5)) (byte (float c.G * 0.5)) (byte (float c.B * 0.5)) c.A
        let lightenC (c: DrawOp.Color) =
            DrawOp.Color.rgba (byte (int c.R + (255 - int c.R) / 2)) (byte (int c.G + (255 - int c.G) / 2)) (byte (int c.B + (255 - int c.B) / 2)) c.A
        let bevelColor (s: BoxModel.BorderStyle) (baseC: DrawOp.Color) (isLead: bool) =
            match s with
            | BoxModel.Outset | BoxModel.Ridge -> if isLead then lightenC baseC else darkenC baseC
            | BoxModel.Inset | BoxModel.Groove -> if isLead then darkenC baseC else lightenC baseC
            | _ -> baseC
        // Styles that paint as a solid fill (vs a stroked dash/dot line).
        let isFillStyle = function
            | BoxModel.Solid | BoxModel.Groove | BoxModel.Ridge | BoxModel.Inset | BoxModel.Outset -> true
            | _ -> false
        let isDrawn = function
            | BoxModel.NoBorder | BoxModel.Hidden -> false
            | _ -> true

        // Draw borders. When border-radius is set and all 4 borders match,
        // use StrokeRoundRect for proper rounded corners.
        let bT = borders.Top.Width
        let bR = borders.Right.Width
        let bB = borders.Bottom.Width
        let bL = borders.Left.Width
        let hasRadius = getCornerRadii style |> Option.isSome
        let uniformStyle = borders.Top.Style = borders.Right.Style && borders.Right.Style = borders.Bottom.Style && borders.Bottom.Style = borders.Left.Style
        let allSolid = borders.Top.Style = BoxModel.Solid && uniformStyle
        let uniformWidth = bT = bR && bR = bB && bB = bL && bT > 0.0
        let uniformColor = borders.Top.Color = borders.Right.Color && borders.Right.Color = borders.Bottom.Color && borders.Bottom.Color = borders.Left.Color

        if hasRadius && allSolid && uniformWidth && uniformColor then
            // The "fill the whole border-box with border colour, then fill the
            // inner padding-box with the background" technique avoids AA seams at
            // the corners — but it only works for an OPAQUE background. For a
            // translucent (or absent) background it composites the background over
            // the opaque border colour instead of over what's actually behind the
            // box, making the fill look far stronger than it should (e.g. an 8%
            // tint reads ~45%). In that case the background was already painted
            // over the real backdrop above, so just stroke the border ring on top.
            let bgOpaque = match style.BackgroundColor with Some bg -> bg.A >= 255uy | None -> false
            if bgOpaque then
                ops.Add(SetFillColor borders.Top.Color)
                ops.Add(fillRectWithRadiusDelta x bgY box.width bgH style 0.0)
                match style.BackgroundColor with
                | Some bg ->
                    ops.Add(SetFillColor bg)
                    ops.Add(fillRectWithRadiusDelta (x + bT) (bgY + bT) (box.width - bT * 2.0) (bgH - bT * 2.0) style (-bT))
                | None -> ()
            else
                // Stroke the border ring centred on the border path, leaving the
                // already-painted (possibly translucent) background untouched.
                let half = bT / 2.0
                ops.Add(SetStrokeColor borders.Top.Color)
                ops.Add(SetLineWidth bT)
                ops.Add(strokeRectWithRadiusDelta (x + half) (bgY + half) (box.width - bT) (bgH - bT) style (-half))
        elif hasRadius && uniformStyle && uniformWidth && uniformColor && (borders.Top.Style = BoxModel.Dashed || borders.Top.Style = BoxModel.Dotted) then
            let half = bT / 2.0
            let dashPattern, cap =
                match borders.Top.Style with
                | BoxModel.Dotted -> [0.0; bT * 2.0], "round"
                | _ -> [bT * 3.0; bT * 1.5], "butt"
            ops.Add(Save)
            ops.Add(SetStrokeColor borders.Top.Color)
            ops.Add(SetLineWidth bT)
            ops.Add(SetStrokeCap cap)
            ops.Add(SetStrokeDashArray(dashPattern, 0.0))
            ops.Add(strokeRectWithRadiusDelta (x + half) (bgY + half) (box.width - bT) (bgH - bT) style (-half))
            ops.Add(Restore)
        elif hasRadius && allSolid && uniformWidth then
            // Non-uniform color border with radius: draw per-side using clip regions
            let half = bT / 2.0
            let sx = x + half
            let sy = bgY + half
            let sw = box.width - bT
            let sh = bgH - bT
            // Top side: clip to upper half
            if borders.Top.Style <> BoxModel.NoBorder && bT > 0.0 then
                ops.Add(SaveClip(x, bgY, box.width, bgH / 2.0))
                ops.Add(SetStrokeColor borders.Top.Color)
                ops.Add(SetLineWidth bT)
                ops.Add(strokeRectWithRadiusDelta sx sy sw sh style (-half))
                ops.Add(RestoreClip)
            // Bottom side: clip to lower half
            if borders.Bottom.Style <> BoxModel.NoBorder && bB > 0.0 then
                ops.Add(SaveClip(x, bgY + bgH / 2.0, box.width, bgH / 2.0))
                ops.Add(SetStrokeColor borders.Bottom.Color)
                ops.Add(SetLineWidth bT)
                ops.Add(strokeRectWithRadiusDelta sx sy sw sh style (-half))
                ops.Add(RestoreClip)
            // Right side: clip to right half
            if borders.Right.Style <> BoxModel.NoBorder && bR > 0.0 then
                ops.Add(SaveClip(x + box.width / 2.0, bgY, box.width / 2.0, bgH))
                ops.Add(SetStrokeColor borders.Right.Color)
                ops.Add(SetLineWidth bT)
                ops.Add(strokeRectWithRadiusDelta sx sy sw sh style (-half))
                ops.Add(RestoreClip)
            // Left side: clip to left half
            if borders.Left.Style <> BoxModel.NoBorder && bL > 0.0 then
                ops.Add(SaveClip(x, bgY, box.width / 2.0, bgH))
                ops.Add(SetStrokeColor borders.Left.Color)
                ops.Add(SetLineWidth bT)
                ops.Add(strokeRectWithRadiusDelta sx sy sw sh style (-half))
                ops.Add(RestoreClip)
        else
            // Per-side border drawing (no radius support for mixed borders).
            // Top/Left are the "lead" (light-facing) sides for outset/ridge bevels.
            if isDrawn borders.Top.Style && bT > 0.0 then
                if isFillStyle borders.Top.Style then
                    ops.Add(SetFillColor (bevelColor borders.Top.Style borders.Top.Color true))
                    ops.Add(FillRect(x, bgY, box.width, bT))
                else
                    ops.Add(SetStrokeColor borders.Top.Color)
                    ops.Add(SetLineWidth bT)
                    ops.Add(DrawLine(x, bgY + bT / 2.0, x + box.width, bgY + bT / 2.0, borderStyleToLineStyle borders.Top.Style))
            if isDrawn borders.Right.Style && bR > 0.0 then
                if isFillStyle borders.Right.Style then
                    ops.Add(SetFillColor (bevelColor borders.Right.Style borders.Right.Color false))
                    ops.Add(FillRect(x + box.width - bR, bgY, bR, bgH))
                else
                    ops.Add(SetStrokeColor borders.Right.Color)
                    ops.Add(SetLineWidth bR)
                    ops.Add(DrawLine(x + box.width - bR / 2.0, bgY, x + box.width - bR / 2.0, bgY + bgH, borderStyleToLineStyle borders.Right.Style))
            if isDrawn borders.Bottom.Style && bB > 0.0 then
                if isFillStyle borders.Bottom.Style then
                    ops.Add(SetFillColor (bevelColor borders.Bottom.Style borders.Bottom.Color false))
                    ops.Add(FillRect(x, bgY + bgH - bB, box.width, bB))
                else
                    ops.Add(SetStrokeColor borders.Bottom.Color)
                    ops.Add(SetLineWidth bB)
                    ops.Add(DrawLine(x, bgY + bgH - bB / 2.0, x + box.width, bgY + bgH - bB / 2.0, borderStyleToLineStyle borders.Bottom.Style))
            if isDrawn borders.Left.Style && bL > 0.0 then
                if isFillStyle borders.Left.Style then
                    ops.Add(SetFillColor (bevelColor borders.Left.Style borders.Left.Color true))
                    ops.Add(FillRect(x, bgY, bL, bgH))
                else
                    ops.Add(SetStrokeColor borders.Left.Color)
                    ops.Add(SetLineWidth bL)
                    ops.Add(DrawLine(x + bL / 2.0, bgY, x + bL / 2.0, bgY + bgH, borderStyleToLineStyle borders.Left.Style))

        // border-image (CSS Backgrounds §6) — a 9-slice image painted over the border box,
        // replacing the normal border. Drawn after the plain border so it covers it.
        let hasBorderImageArea = bT > 0.0 || bR > 0.0 || bB > 0.0 || bL > 0.0
        let paintBorderImage sourceSize emitRegion =
            if hasBorderImageArea then
                let sideTokens (spec: string option) (defaults: string * string * string * string) =
                    match spec with
                    | Some raw ->
                        let parts =
                            raw.Split([| ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                            |> Array.filter (fun p -> p <> "fill")
                        match parts with
                        | [| a |] -> (a, a, a, a)
                        | [| a; b |] -> (a, b, a, b)
                        | [| a; b; c |] -> (a, b, c, b)
                        | [| a; b; c; d |] -> (a, b, c, d)
                        | _ -> defaults
                    | None -> defaults
                let parseNumber (text: string) =
                    match Double.TryParse(text, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
                    | true, v -> Some v
                    | _ -> None
                let parsePx (text: string) =
                    let t = text.Trim().ToLowerInvariant()
                    if t.EndsWith("px") then parseNumber (t.Substring(0, t.Length - 2))
                    else None
                let parsePercent (text: string) basis =
                    let t = text.Trim().ToLowerInvariant()
                    if t.EndsWith("%") then
                        parseNumber (t.Substring(0, t.Length - 1)) |> Option.map (fun v -> v / 100.0 * basis)
                    else None
                let borderImageOutset (token: string) borderWidth =
                    let t = token.Trim().ToLowerInvariant()
                    match parsePx t with
                    | Some px -> max 0.0 px
                    | None ->
                        match parseNumber t with
                        | Some n -> max 0.0 (n * borderWidth)
                        | None -> 0.0
                let outTSpec, outRSpec, outBSpec, outLSpec =
                    sideTokens style.BorderImageOutset ("0", "0", "0", "0")
                let outT = borderImageOutset outTSpec bT
                let outR = borderImageOutset outRSpec bR
                let outB = borderImageOutset outBSpec bB
                let outL = borderImageOutset outLSpec bL
                let bx, by, bw, bh = x - outL, bgY - outT, box.width + outL + outR, bgH + outT + outB
                let iw, ih =
                    match sourceSize with
                    | Some (sw, sh) -> sw, sh
                    | None -> bw, bh
                if iw > 0.0 && ih > 0.0 && bw > 0.0 && bh > 0.0 then
                    let sliceSpec = style.BorderImageSlice |> Option.defaultValue "100%"
                    let fill = sliceSpec.Contains("fill")
                    let nums = Browser.CssParser.CssScan.numberTokens sliceSpec |> List.toArray
                    let sidePx (tok: string) (dim: float) =
                        if tok.EndsWith("%") then
                            match System.Double.TryParse(tok.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture) with
                            | true, v -> v / 100.0 * dim | _ -> dim
                        else
                            match System.Double.TryParse(tok, System.Globalization.CultureInfo.InvariantCulture) with
                            | true, v -> v | _ -> dim
                    let (st, sr, sb, sl) =
                        match nums with
                        | [| a |] -> (sidePx a ih, sidePx a iw, sidePx a ih, sidePx a iw)
                        | [| a; b |] -> (sidePx a ih, sidePx b iw, sidePx a ih, sidePx b iw)
                        | [| a; b; c |] -> (sidePx a ih, sidePx b iw, sidePx c ih, sidePx b iw)
                        | [| a; b; c; d |] -> (sidePx a ih, sidePx b iw, sidePx c ih, sidePx d iw)
                        | _ -> (ih, iw, ih, iw)
                    let st = min st ih
                    let sb = min sb ih
                    let sl = min sl iw
                    let sr = min sr iw
                    let borderImageWidth (token: string) borderWidth slicePx percentBasis =
                        let t = token.Trim().ToLowerInvariant()
                        if t = "auto" then max 0.0 slicePx
                        else
                            match parsePercent t percentBasis with
                            | Some px -> max 0.0 px
                            | None ->
                                match parsePx t with
                                | Some px -> max 0.0 px
                                | None ->
                                    match parseNumber t with
                                    | Some n -> max 0.0 (n * borderWidth)
                                    | None -> max 0.0 borderWidth
                    let widthTSpec, widthRSpec, widthBSpec, widthLSpec =
                        sideTokens style.BorderImageWidth ("1", "1", "1", "1")
                    let biT0 = borderImageWidth widthTSpec bT st bh
                    let biR0 = borderImageWidth widthRSpec bR sr bw
                    let biB0 = borderImageWidth widthBSpec bB sb bh
                    let biL0 = borderImageWidth widthLSpec bL sl bw
                    let scalePair a b total =
                        let sum = a + b
                        if sum > total && sum > 0.0 then
                            let f = max 0.0 total / sum
                            a * f, b * f
                        else a, b
                    let biL, biR = scalePair biL0 biR0 bw
                    let biT, biB = scalePair biT0 biB0 bh
                    let smw = max 0.0 (iw - sl - sr)
                    let smh = max 0.0 (ih - st - sb)
                    let dmw = max 0.0 (bw - biL - biR)
                    let dmh = max 0.0 (bh - biT - biB)
                    let region dx dy dw dh sxx syy sww shh =
                        if dw > 0.0 && dh > 0.0 && sww > 0.0 && shh > 0.0 then
                            emitRegion bx by bw bh dx dy dw dh sxx syy sww shh
                    let repeatH, repeatV =
                        match style.BorderImageRepeat with
                        | Some raw ->
                            let parts = raw.ToLowerInvariant().Split([| ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                            match parts with
                            | [| a |] -> a, a
                            | [| a; b |] -> a, b
                            | _ -> "stretch", "stretch"
                        | None -> "stretch", "stretch"
                    let tileHorizontal mode dx dy dw dh sx sy sw sh =
                        let stretch () = region dx dy dw dh sx sy sw sh
                        if dw <= 0.0 || dh <= 0.0 || sw <= 0.0 || sh <= 0.0 then ()
                        else
                            match mode with
                            | "repeat" ->
                                let tileW = sw
                                let mutable px = dx
                                let endX = dx + dw
                                while px < endX - 0.001 do
                                    let w = min tileW (endX - px)
                                    let srcW = sw * (w / tileW)
                                    region px dy w dh sx sy srcW sh
                                    px <- px + w
                            | "round" ->
                                let n = max 1 (int (Math.Round(dw / sw, MidpointRounding.AwayFromZero)))
                                let tileW = dw / float n
                                for i in 0 .. n - 1 do
                                    region (dx + float i * tileW) dy tileW dh sx sy sw sh
                            | "space" ->
                                let n = int (Math.Floor(dw / sw))
                                if n <= 0 then stretch ()
                                else
                                    let gap = (dw - float n * sw) / float (n + 1)
                                    for i in 0 .. n - 1 do
                                        region (dx + gap + float i * (sw + gap)) dy sw dh sx sy sw sh
                            | _ -> stretch ()
                    let tileVertical mode dx dy dw dh sx sy sw sh =
                        let stretch () = region dx dy dw dh sx sy sw sh
                        if dw <= 0.0 || dh <= 0.0 || sw <= 0.0 || sh <= 0.0 then ()
                        else
                            match mode with
                            | "repeat" ->
                                let tileH = sh
                                let mutable py = dy
                                let endY = dy + dh
                                while py < endY - 0.001 do
                                    let h = min tileH (endY - py)
                                    let srcH = sh * (h / tileH)
                                    region dx py dw h sx sy sw srcH
                                    py <- py + h
                            | "round" ->
                                let n = max 1 (int (Math.Round(dh / sh, MidpointRounding.AwayFromZero)))
                                let tileH = dh / float n
                                for i in 0 .. n - 1 do
                                    region dx (dy + float i * tileH) dw tileH sx sy sw sh
                            | "space" ->
                                let n = int (Math.Floor(dh / sh))
                                if n <= 0 then stretch ()
                                else
                                    let gap = (dh - float n * sh) / float (n + 1)
                                    for i in 0 .. n - 1 do
                                        region dx (dy + gap + float i * (sh + gap)) dw sh sx sy sw sh
                            | _ -> stretch ()
                    region bx by biL biT 0.0 0.0 sl st
                    region (bx + bw - biR) by biR biT (iw - sr) 0.0 sr st
                    region bx (by + bh - biB) biL biB 0.0 (ih - sb) sl sb
                    region (bx + bw - biR) (by + bh - biB) biR biB (iw - sr) (ih - sb) sr sb
                    tileHorizontal repeatH (bx + biL) by dmw biT sl 0.0 smw st
                    tileHorizontal repeatH (bx + biL) (by + bh - biB) dmw biB sl (ih - sb) smw sb
                    tileVertical repeatV bx (by + biT) biL dmh 0.0 st sl smh
                    tileVertical repeatV (bx + bw - biR) (by + biT) biR dmh (iw - sr) st sr smh
                    if fill then region (bx + biL) (by + biT) dmw dmh sl st smw smh
        let emitGradientBorderImage gradient =
            let angleOfDirection = function
                | Style.ToTop -> 0.0
                | Style.ToBottom -> 180.0
                | Style.ToLeft -> 270.0
                | Style.ToRight -> 90.0
                | Style.ToTopLeft -> 315.0
                | Style.ToTopRight -> 45.0
                | Style.ToBottomLeft -> 225.0
                | Style.ToBottomRight -> 135.0
                | Style.Angle deg -> deg
            let linearEndpoints x y w h angle =
                let radians = (angle - 90.0) * Math.PI / 180.0
                let cx = x + w / 2.0
                let cy = y + h / 2.0
                let diagonal = sqrt (w * w + h * h) / 2.0
                (cx - diagonal * cos radians, cy - diagonal * sin radians, cx + diagonal * cos radians, cy + diagonal * sin radians)
            paintBorderImage None (fun bx by bw bh dx dy dw dh _sx _sy _sw _sh ->
                let pathData = roundedRectPathData dx dy dw dh 0.0 0.0 0.0 0.0
                match gradient with
                | Style.LinearGradient (dir, stops, repeating) ->
                    let angle = angleOfDirection dir
                    let lineLen =
                        let rad = angle * Math.PI / 180.0
                        abs (bw * sin rad) + abs (bh * cos rad)
                    let colorStops = resolveGradientColorStops (Some lineLen) stops
                    let x1, y1, x2, y2 = linearEndpoints bx by bw bh angle
                    ops.Add(FillPathWithLinearGradient(pathData, DrawOp.NonZero, x1, y1, x2, y2, colorStops, repeating))
                | Style.RadialGradient (_shape, size, position, radiusPx, stops, repeating) ->
                    let atXpct, atYpct = position |> Option.defaultValue (50.0, 50.0)
                    let cx = bx + bw * atXpct / 100.0
                    let cy = by + bh * atYpct / 100.0
                    let r =
                        match radiusPx with
                        | Some rp -> rp
                        | None ->
                            let dl = abs (cx - bx)
                            let dr = abs ((bx + bw) - cx)
                            let dt = abs (cy - by)
                            let db = abs ((by + bh) - cy)
                            match size with
                            | Style.ClosestSide -> List.min [dl; dr; dt; db]
                            | Style.FarthestSide -> List.max [dl; dr; dt; db]
                            | Style.ClosestCorner ->
                                let mx = min dl dr
                                let my = min dt db
                                sqrt (mx * mx + my * my)
                            | Style.FarthestCorner ->
                                let mx = max dl dr
                                let my = max dt db
                                sqrt (mx * mx + my * my)
                    ops.Add(FillPathWithRadialGradient(pathData, DrawOp.NonZero, cx, cy, max 0.0 r, cx, cy, resolveGradientColorStops None stops, repeating))
                | Style.ConicGradient (fromAngle, atX, atY, stops, repeating) ->
                    let cx = bx + bw * atX / 100.0
                    let cy = by + bh * atY / 100.0
                    ops.Add(FillPathWithConicGradient(pathData, DrawOp.NonZero, fromAngle, cx, cy, resolveGradientColorStops None stops, repeating)))
        match style.BorderImageGradient, style.BorderImageSource with
        | Some gradient, _ when hasBorderImageArea ->
            emitGradientBorderImage gradient
        | None, Some url when hasBorderImageArea ->
            match Browser.ResourceStore.image url with
            | Browser.ResourceStore.SvgReady (source, intrinsic) ->
                let sourceSize = intrinsic |> Option.map (fun (w, h) -> float w, float h)
                paintBorderImage sourceSize (fun _ _ bw bh dx dy dw dh sx sy sw sh ->
                    let sourceW, sourceH = sourceSize |> Option.defaultValue (bw, bh)
                    if sourceW > 0.0 && sourceH > 0.0 && sw > 0.0 && sh > 0.0 then
                        let scaleX = dw / sw
                        let scaleY = dh / sh
                        let imageX = dx - sx * scaleX
                        let imageY = dy - sy * scaleY
                        ops.Add(SaveClip(dx, dy, dw, dh))
                        ops.AddRange(renderSvgSource source imageX imageY (sourceW * scaleX) (sourceH * scaleY))
                        ops.Add(RestoreClip))
            | Browser.ResourceStore.ImageReady bmp ->
                paintBorderImage (Some (float bmp.W, float bmp.H)) (fun _ _ _ _ dx dy dw dh sx sy sw sh ->
                    ops.Add(DrawImageRegion(dx, dy, dw, dh, sx, sy, sw, sh, bmp)))
            | Browser.ResourceStore.ImagePending | Browser.ResourceStore.ImageFailed _ -> ()
        | _ -> ()

        // Outline (drawn outside the border, doesn't affect layout)
        match style.OutlineStyle, style.OutlineWidth, style.OutlineColor with
        | Some outlineStyle, Some outlineWidth, Some outlineColor when outlineWidth > 0.0 ->
            let outlineOffset = style.OutlineOffset |> Option.defaultValue 0.0
            let outlineLineStyle =
                match outlineStyle with
                | "dashed" -> DrawOp.Dashed
                | "dotted" -> DrawOp.Dotted
                | "double" -> DrawOp.Double
                | _ -> DrawOp.Solid  // solid, groove, ridge, inset, outset all render as solid
            // Calculate outline position (outside border + offset)
            let ox = x - outlineWidth / 2.0 - outlineOffset
            let oy = bgY - outlineWidth / 2.0 - outlineOffset
            let ow = box.width + outlineWidth + outlineOffset * 2.0
            let oh = bgH + outlineWidth + outlineOffset * 2.0
            ops.Add(SetStrokeColor outlineColor)
            ops.Add(SetLineWidth outlineWidth)
            // When the box has a border-radius the outline follows the rounded corners
            // (its radius grows by the outline offset); otherwise four straight lines.
            match getCornerRadii style with
            | Some _ ->
                ops.Add(strokeRectWithRadiusDelta ox oy ow oh style (outlineOffset + outlineWidth / 2.0))
            | _ ->
                ops.Add(DrawLine(ox, oy, ox + ow, oy, outlineLineStyle))  // Top
                ops.Add(DrawLine(ox + ow, oy, ox + ow, oy + oh, outlineLineStyle))  // Right
                ops.Add(DrawLine(ox, oy + oh, ox + ow, oy + oh, outlineLineStyle))  // Bottom
                ops.Add(DrawLine(ox, oy, ox, oy + oh, outlineLineStyle))  // Left
        | _ -> ()

        // Content
        match box.tag, box.text with
        | ("text" | "pseudo"), Some text ->
            // Apply text transformation
            let transformedText = TextLayout.applyTextTransform text style.TextTransform

            // Get text layout parameters
            let glyphPositions = Browser.TextMetrics.glyphsForStyle style transformedText
            let letterSpacing = style.LetterSpacing |> Option.defaultValue 0.0
            // Helper: get x offset in pixels for a character index within the full text
            let charXOffset (charIdx: int) : float =
                if charIdx <= 0 || glyphPositions.Length = 0 then 0.0
                elif charIdx >= transformedText.Length then
                    // Past end: total width
                    let last = glyphPositions.[glyphPositions.Length - 1]
                    last.XOffset + last.Advance + float charIdx * letterSpacing
                else
                    // Find glyph whose cluster matches charIdx
                    let mutable found = false
                    let mutable result = 0.0
                    for g in glyphPositions do
                        if not found && g.Cluster >= charIdx then
                            result <- g.XOffset + float charIdx * letterSpacing
                            found <- true
                    if not found then
                        let last = glyphPositions.[glyphPositions.Length - 1]
                        last.XOffset + last.Advance + float charIdx * letterSpacing
                    else result
            // The inline formatter already positioned its fragments; standalone
            // boxes carry the lines made when layout measured them. Paint never
            // runs a second breaker or measures the words a second time.
            let whiteSpace = TextLayout.parseWhiteSpace style.WhiteSpace
            let textAlign = TextLayout.parseTextAlignDir style.TextAlign (style.Direction = Some "rtl")

            // Map each inline fragment back to its source node before applying
            // the selection. The legacy managed path keeps its original behavior.
            let selectionRange =
                match Browser.Selection.getSelection(), Browser.Selection.getDomRoot() with
                | Some sel, Some root ->
                    let norm = Browser.Selection.normalize root sel
                    match selectionTextNodes with
                    | Some nodes ->
                        match Map.tryFind box.nodeId nodes with
                        | Some node ->
                            match node.kind with
                            | Browser.MutableDom.TextNode original ->
                                let previous = Map.tryFind box.nodeId selectionTextOffsets |> Option.defaultValue 0
                                let mutable start = previous
                                if text.Length > 0 && previous <= original.Length then
                                    let found = original.Substring(previous).IndexOf(text, System.StringComparison.Ordinal)
                                    if found >= 0 then start <- previous + found
                                selectionTextOffsets <- Map.add box.nodeId (min original.Length (start + text.Length)) selectionTextOffsets
                                match Browser.Selection.getSelectionForNode norm box.nodeId original.Length root with
                                | Some (a, b) ->
                                    let a, b = max 0 (a - start), min transformedText.Length (b - start)
                                    if a < b then Some (a, b) else None
                                | None -> None
                            | _ -> None
                        | None -> None
                    | None -> Browser.Selection.getSelectionForNode norm box.nodeId transformedText.Length root
                | _ -> None

            // Set font once for all lines
            ops.Add(SetFillColor style.Color)
            ops.Add(SetFont(style.FontFamily, style.FontSize,
                            fontWeightToInt style.FontWeight,
                            fontStyleToItalic style.FontStyle))

            let textIndent = style.TextIndent |> Option.defaultValue 0.0
            let textMetrics = Browser.TextMetrics.metricsForStyle style
            let fw = fontWeightToInt style.FontWeight
            let fi = fontStyleToItalic style.FontStyle
            let paintShaped (content: string) px baselineY =
                match style.TextShadow with
                | Some shadows ->
                    for shadow in shadows do
                        emitShapedTextShadow ops content px baselineY style.FontFamily style.FontSize fw fi shadow.OffsetX shadow.OffsetY shadow.BlurRadius shadow.Color letterSpacing
                | None -> ()
                emitShapedText ops content px baselineY style.FontFamily style.FontSize fw fi letterSpacing

            // One line is either a complete positioned inline fragment or a line
            // prepared by layout for a standalone text/pseudo box.
            let renderLine (lineText: string) (lineWidth: float) (lineHeight: float)
                           (lineY: float) (lineStart: int) (lineX: float)
                           (words: (TextLayout.Word * float) list) (justify: bool) =
                // Empty hard-break lines can still own the caret. A zero line
                // height does not suppress glyph ink (CSS line-height: 0).
                if lineHeight >= 0.0 then
                    let fontHeight = textMetrics.Ascender + abs textMetrics.Descender
                    let baselineY = lineY + (lineHeight - fontHeight) / 2.0 + textMetrics.Ascender
                    let lineEnd = lineStart + lineText.Length
                    match selectionRange with
                    | Some (selStart, selEnd) ->
                        let hlStart = max selStart lineStart
                        let hlEnd = min selEnd lineEnd
                        if hlStart < hlEnd then
                            let hlX = lineX + charXOffset hlStart - charXOffset lineStart
                            let hlW = charXOffset hlEnd - charXOffset hlStart
                            ops.Add(SetFillColor (DrawOp.Color.rgba 51uy 144uy 255uy 102uy))
                            ops.Add(FillRect(hlX, lineY, hlW, lineHeight))
                            ops.Add(SetFillColor style.Color)
                    | None -> ()
                    match Browser.Selection.getCaretForNode box.nodeId transformedText.Length with
                    | Some caretOffset when Browser.Selection.caretVisible && caretOffset >= lineStart && caretOffset <= lineEnd ->
                        let caretX = lineX + charXOffset caretOffset - charXOffset lineStart
                        ops.Add(SetFillColor Color.black)
                        ops.Add(FillRect(caretX, lineY, 1.5, lineHeight))
                        ops.Add(SetFillColor style.Color)
                    | _ -> ()

                    if justify then
                        let mutable lastEnd = lineX
                        let firstOffset = match words with (_, offset) :: _ -> offset | [] -> 0.0
                        for (word, wordX) in words do
                            let wordX = lineX + wordX - firstOffset
                            paintShaped word.Text wordX baselineY
                            lastEnd <- wordX + word.Width
                        renderTextDecoration ops style.TextDecoration style.Color style.FontSize baselineY lineX lastEnd
                    else
                        // Ellipsis is a clipping paint effect, not a new line break.
                        let effectiveWidth =
                            if clipWidthStack.Count > 0 then min box.width (clipWidthStack.Peek())
                            else box.width
                        let (displayText, displayWidth) =
                            match style.TextOverflow with
                            | Some Style.TextOverflowEllipsis
                                when clipWidthStack.Count > 0 && whiteSpace = TextLayout.Nowrap && lineWidth > effectiveWidth ->
                                let ellipsis = "…"
                                let ellipsisWidth = Browser.TextMetrics.measureTextForStyle style ellipsis
                                let available = effectiveWidth - ellipsisWidth
                                if available <= 0.0 then ellipsis, ellipsisWidth
                                else
                                    let mutable charsToFit = 0
                                    for i = 1 to lineText.Length do
                                        let w = Browser.TextMetrics.measureTextForStyle style (lineText.Substring(0, i))
                                        if w + float (i - 1) * letterSpacing <= available then charsToFit <- i
                                    if charsToFit > 0 && charsToFit < lineText.Length then
                                        let truncated = lineText.Substring(0, charsToFit) + ellipsis
                                        let width = Browser.TextMetrics.measureTextForStyle style truncated + float (truncated.Length - 1) * letterSpacing
                                        truncated, width
                                    else ellipsis, ellipsisWidth
                            | _ -> lineText, lineWidth
                        let textX =
                            if displayWidth = lineWidth then lineX
                            else
                                match style.TextAlign with
                                | Some "center" -> lineX + (lineWidth - displayWidth) / 2.0
                                | Some "right" -> lineX + lineWidth - displayWidth
                                | _ -> lineX
                        if lineText.Length > 0 then
                            paintShaped displayText textX baselineY
                            renderTextDecoration ops style.TextDecoration style.Color style.FontSize baselineY textX (textX + displayWidth)

            let isFlexPseudo =
                box.tag = "pseudo"
                && (style.Display = Style.Flex || style.Display = Style.InlineFlex)
            match box.textPaint with
            | PositionedText ->
                // Keep collapsed signal boxes and pre-wrap/pre-line space-only
                // advances inkless; the inline formatter has already placed them.
                if not (box.width = 0.0 && box.height = 0.0) &&
                   (whiteSpace <> TextLayout.PreLine && whiteSpace <> TextLayout.PreWrap ||
                    not (transformedText |> Seq.forall (fun c -> c = ' ' || c = '\t' || c = '\r'))) then
                    // A retained inline run may have its container's aggregate
                    // height; its single paint line uses the style's line height.
                    let lineHeight = style.FontSize * (style.LineHeight |> Option.defaultValue 1.15)
                    let yOff =
                        if not isFlexPseudo then 0.0
                        else
                            match style.AlignItems with
                            | Some Style.AlignCenter -> max 0.0 ((box.height - lineHeight) / 2.0)
                            | Some Style.AlignFlexEnd -> max 0.0 (box.height - lineHeight)
                            | _ -> 0.0
                    let xOff =
                        if not isFlexPseudo then 0.0
                        else
                            match style.JustifyContent with
                            | Some Style.JustifyCenter ->
                                max 0.0 ((box.width - Browser.TextMetrics.measureTextForStyle style transformedText) / 2.0)
                            | _ -> 0.0
                    let fragmentX = x + textIndent + xOff
                    renderLine transformedText box.width lineHeight (y + yOff) 0 fragmentX [] false
            | MeasuredText (lines, _) ->
                let totalLinesH = if isFlexPseudo then lines |> List.sumBy (fun l -> l.Height) else 0.0
                let yOff =
                    if not isFlexPseudo then 0.0
                    else
                        match style.AlignItems with
                        | Some Style.AlignCenter -> max 0.0 ((box.height - totalLinesH) / 2.0)
                        | Some Style.AlignFlexEnd -> max 0.0 (box.height - totalLinesH)
                        | _ -> 0.0
                let mutable charsSoFar = 0
                let mutable lineIdx = 0
                for line in lines do
                    let centerXOff =
                        if isFlexPseudo && textAlign = TextLayout.Left && style.JustifyContent = Some Style.JustifyCenter then
                            max 0.0 ((box.width - line.Width) / 2.0)
                        else 0.0
                    let lineX =
                        match line.Words with
                        | (_, offset) :: _ -> x + offset + centerXOff + (if lineIdx = 0 then textIndent else 0.0)
                        | [] -> x + centerXOff + (if lineIdx = 0 then textIndent else 0.0)
                    let justify = textAlign = TextLayout.Justify && line.Words.Length > 1
                    renderLine line.Text line.Width line.Height (y + yOff + line.Y) charsSoFar lineX line.Words justify
                    charsSoFar <- charsSoFar + line.Text.Length + 1
                    lineIdx <- lineIdx + 1
            | NoText -> ()

        | "img", _ ->
            // Content area: inside borders and padding
            let imgBorder = style.BoxModel.Border
            let imgPad = style.BoxModel.Padding
            let contentX = x + imgBorder.Left.Width + imgPad.Left
            let contentY = y + imgBorder.Top.Width + imgPad.Top
            let contentW = box.width - imgBorder.Left.Width - imgBorder.Right.Width - imgPad.Left - imgPad.Right
            let contentH = box.height - imgBorder.Top.Width - imgBorder.Bottom.Width - imgPad.Top - imgPad.Bottom
            // Replaced content is clipped to its content edge, even when the
            // element has overflow:visible. This also crops object-fit:cover.
            let imageClip =
                match getCornerRadiiXY style with
                | Some ((tx,ty),(ux,uy),(vx,vy),(wx,wy)) ->
                    let l, r = contentX-x, imgBorder.Right.Width + imgPad.Right
                    let t, b = contentY-y, imgBorder.Bottom.Width + imgPad.Bottom
                    ops.Add(SaveClipPath(roundedRectPathDataXY contentX contentY contentW contentH
                                            (tx-l,ty-t) (ux-r,uy-t) (vx-r,vy-b) (wx-l,wy-b)))
                    true
                | None -> false

            // Try to load and display actual image
            match box.attrs.TryFind "src" with
            | Some url ->
                match Browser.ResourceStore.image url with
                | Browser.ResourceStore.SvgReady (source, _) ->
                    ops.AddRange(renderSvgSource source contentX contentY contentW contentH)
                | Browser.ResourceStore.ImageReady bitmap ->
                    let imgW = float bitmap.W
                    let imgH = float bitmap.H

                    // Calculate rendered dimensions based on object-fit (default fill)
                    let (renderW, renderH, renderX, renderY) =
                        objectFitRect (defaultArg style.ObjectFit Style.ObjFill) style.ObjectPosition imgW imgH contentX contentY contentW contentH

                    let crop = not imageClip && (renderX < contentX || renderY < contentY ||
                                                 renderX + renderW > contentX + contentW || renderY + renderH > contentY + contentH)
                    if crop then ops.Add(SaveClip(contentX, contentY, contentW, contentH))
                    ops.Add(DrawImage(renderX, renderY, renderW, renderH, bitmap))
                    if crop then ops.Add(RestoreClip)
                | Browser.ResourceStore.ImagePending ->
                    drawPlaceholder ops contentX contentY contentW contentH
                | Browser.ResourceStore.ImageFailed _ ->
                    // A broken image (undecodable, unsupported format such as AVIF,
                    // failed download): the outline and the alt text, clipped to the box.
                    drawPlaceholder ops contentX contentY contentW contentH
                    match box.attrs.TryFind "alt" with
                    | Some alt when alt.Trim() <> "" && contentW > 2.0 && contentH > 2.0 ->
                        let metrics = Browser.TextMetrics.metricsForStyle style
                        ops.Add(SaveClip(contentX, contentY, contentW, contentH))
                        ops.Add(SetFillColor style.Color)
                        emitShapedText ops (displayOrder style (alt.Trim())) (contentX + 2.0) (contentY + 2.0 + metrics.Ascender)
                            style.FontFamily style.FontSize (fontWeightToInt style.FontWeight) (fontStyleToItalic style.FontStyle) 0.0
                        ops.Add(RestoreClip)
                    | _ -> ()
            | None ->
                drawPlaceholder ops x y box.width box.height
            if imageClip then ops.Add(RestoreClip)

        | "canvas", _ ->
            // Canvas element: blit the JS-drawn framebuffer if available
            let border = style.BoxModel.Border
            let pad = style.BoxModel.Padding
            let contentX = x + border.Left.Width + pad.Left
            let contentY = y + border.Top.Width + pad.Top
            let contentW = box.width - border.Left.Width - border.Right.Width - pad.Left - pad.Right
            let contentH = box.height - border.Top.Width - border.Bottom.Width - pad.Top - pad.Bottom
            match Browser.ResourceStore.canvasFrame box.nodeId with
            | Some fb -> ops.Add(DrawImage(contentX, contentY, contentW, contentH, fb))
            | None -> ()

        | "video", _ ->
            // Video element: the latest decoded frame if there is one, else the poster
            // (object-fit, contain by default as in the UA stylesheet), else nothing:
            // a video with no frame and no poster is transparent.
            let border = style.BoxModel.Border
            let pad = style.BoxModel.Padding
            let contentX = x + border.Left.Width + pad.Left
            let contentY = y + border.Top.Width + pad.Top
            let contentW = box.width - border.Left.Width - border.Right.Width - pad.Left - pad.Right
            let contentH = box.height - border.Top.Width - border.Bottom.Width - pad.Top - pad.Bottom
            let drawFrame (fb: ImageBitmap) =
                let w, h, px, py =
                    objectFitRect (defaultArg style.ObjectFit Style.ObjContain) style.ObjectPosition (float fb.W) (float fb.H) contentX contentY contentW contentH
                let crop = px < contentX || py < contentY || px + w > contentX + contentW || py + h > contentY + contentH
                if crop then ops.Add(SaveClip(contentX, contentY, contentW, contentH))
                ops.Add(DrawImage(px, py, w, h, fb))
                if crop then ops.Add(RestoreClip)
            match Browser.ResourceStore.videoFrame box.nodeId with
            | Some fb when fb.W > 0 && fb.H > 0 -> drawFrame fb
            | _ ->
                match box.attrs.TryFind "poster" with
                | Some posterUrl when posterUrl <> "" ->
                    match Browser.ResourceStore.image posterUrl with
                    | Browser.ResourceStore.ImageReady fb when fb.W > 0 && fb.H > 0 -> drawFrame fb
                    | _ -> ()
                | _ -> ()

        | "hr", _ ->
            // Horizontal rule - draw a line
            // Use border color if set, otherwise use a default gray
            let defaultGray = Color.gray 160uy
            let borderColor =
                let topColor = style.BoxModel.Border.Top.Color
                if topColor.A > 0uy then topColor else defaultGray
            let borderWidth = max 1.0 style.BoxModel.Border.Top.Width
            // Draw line in the middle of the hr's height
            let lineY = y + (max 1.0 box.height) / 2.0
            ops.Add(SetStrokeColor borderColor)
            ops.Add(SetLineWidth borderWidth)
            ops.Add(DrawLine(x, lineY, x + box.width, lineY, DrawOp.Solid))

        | "iframe", _ ->
            // Iframe - load and render nested document
            // First draw a background and border for the iframe container
            ops.Add(SetFillColor (Color.rgb 255uy 255uy 255uy))
            ops.Add(FillRect(x, y, box.width, box.height))

            match box.attrs.TryFind "src" with
            | Some url ->
                match Browser.ResourceStore.document url with
                | Browser.ResourceStore.DocumentPending -> ()
                | Browser.ResourceStore.DocumentReady iframeDoc ->
                    // Parse the iframe's CSS
                    let iframeStylesheet = iframeDoc.Sheet |> Option.defaultWith (fun () -> CssParser.parse iframeDoc.Css)

                    // Convert DOM to mutable DOM for layout
                    let factory = MutableDom.createFactory()
                    let iframeMutableRoot = MutableDom.fromDomNode factory iframeDoc.Dom

                    // Layout the iframe content
                    let ctx = { Units.Context.defaults with QuirksMode = iframeDoc.QuirksMode }
                    let stats = IncrementalLayout.createStats()
                    let (iframeLayout, _) = IncrementalLayout.layoutRoot iframeMutableRoot box.width box.height iframeStylesheet ctx Map.empty stats

                    // Clip to iframe bounds
                    ops.Add(SaveClip(x, y, box.width, box.height))

                    // Paint iframe content with translation
                    ops.Add(Save)
                    ops.Add(Translate(x, y))
                    let ctx = { emptySvgCtx with UseScope = Some { Root = iframeLayout; Parent = None; ById = None } }
                    let iframeOps = paintBoxWithContext (Some (stackingPlan iframeLayout)) 0.0 0.0 iframeLayout None 0 None ctx
                    ops.AddRange(iframeOps)
                    ops.Add(Restore)

                    // Restore clip
                    ops.Add(RestoreClip)

                | Browser.ResourceStore.DocumentFailed err ->
                    printfn "Iframe load failed: %s" err
                    ops.Add(SetFillColor (Color.rgb 240uy 240uy 240uy))
                    ops.Add(FillRect(x, y, box.width, box.height))
                    drawPlaceholder ops x y box.width box.height
            | None ->
                // No src attribute - render fallback content (children) or placeholder
                if box.children.IsEmpty then
                    drawPlaceholder ops x y box.width box.height
                // Children will be rendered by the normal child rendering loop below

        // SVG primitive coordinates, including percentage bases and absent
        // geometry attributes, are the same ones used to report bounds and hits.
        | ("rect" | "circle" | "ellipse" | "line" | "polyline" | "polygon") as tag, _ ->
            let fill = shapeFill svgCtx box
            let fillRefId = match fill with CssParser.Keyword s -> Svg.Gradient.parseUrlRef s | _ -> None
            let emitFilledPathWithServer pathData fillRule boundsFn =
                let fillOpacity = svgOpacity box "fill-opacity"
                if not (isNoPaint fill) && fillOpacity > 0.0 then
                    match fillRefId with
                    | Some refId ->
                        match svgCtx.Defs.Gradients.TryFind refId with
                        | Some (Svg.LinearGradient (x1, y1, x2, y2, stops, units)) ->
                            let drawStops = stops |> List.map (fun s ->
                                let c = if s.Opacity < 1.0 || fillOpacity < 1.0
                                        then Color.rgba s.Color.R s.Color.G s.Color.B (byte (float s.Color.A * s.Opacity * fillOpacity))
                                        else s.Color
                                (s.Offset, c))
                            let (ax1, ay1, ax2, ay2) =
                                match units with
                                | Svg.ObjectBoundingBox ->
                                    let bx, by, bw, bh = boundsFn ()
                                    bx + x1 * bw, by + y1 * bh, bx + x2 * bw, by + y2 * bh
                                | Svg.UserSpaceOnUse -> (x1, y1, x2, y2)
                            ops.Add(FillPathWithLinearGradient (pathData, fillRule, ax1, ay1, ax2, ay2, drawStops, false))
                        | Some (Svg.RadialGradient (cx, cy, r, fx, fy, stops, units)) ->
                            let drawStops = stops |> List.map (fun s ->
                                let c = if s.Opacity < 1.0 || fillOpacity < 1.0
                                        then Color.rgba s.Color.R s.Color.G s.Color.B (byte (float s.Color.A * s.Opacity * fillOpacity))
                                        else s.Color
                                (s.Offset, c))
                            let (acx, acy, ar, afx, afy) =
                                match units with
                                | Svg.ObjectBoundingBox ->
                                    let bx, by, bw, bh = boundsFn ()
                                    bx + cx * bw, by + cy * bh, r * min bw bh, bx + fx * bw, by + fy * bh
                                | Svg.UserSpaceOnUse -> (cx, cy, r, fx, fy)
                            ops.Add(FillPathWithRadialGradient (pathData, fillRule, acx, acy, ar, afx, afy, drawStops, false))
                        | None ->
                            match svgCtx.Defs.Patterns.TryFind refId, svgCtx.PatternContents.TryFind refId with
                            | Some pattern, Some patternChildren when pattern.Width > 0.0 && pattern.Height > 0.0 ->
                                let rawOps =
                                    patternChildren
                                    |> List.collect (fun child -> paintBoxWithContext None 0.0 0.0 child None 0 None svgCtx)
                                let patternOps =
                                    if pattern.X <> 0.0 || pattern.Y <> 0.0 then
                                        [ Save; Translate(pattern.X, pattern.Y) ] @ rawOps @ [ Restore ]
                                    else rawOps
                                ops.Add(FillPathWithPattern (pathData, fillRule, patternOps, pattern.Width, pattern.Height))
                            | _ ->
                                ops.Add(SetFillColor Color.black)
                                ops.Add(FillPath (pathData, fillRule))
                    | None ->
                        ops.Add(SetFillColor (svgColor svgCtx box fill fillOpacity))
                        ops.Add(FillPath (pathData, fillRule))
            ops.Add(Save)
            let hasMask = applySvgMask ops box svgCtx
            if style.Transform.IsNone then
                match box.attrs.TryFind "transform" with
                | Some t -> for op in Svg.Transform.parse t |> List.collect Svg.Transform.toDrawOps do ops.Add(op)
                | None -> ()
            match tag with
            | "line" ->
                if beginStroke ops box svgCtx then
                    let x name = svgLength name svgCtx.ViewportW 0.
                    let y name = svgLength name svgCtx.ViewportH 0.
                    ops.Add(StrokePolyline [ (x "x1", y "y1"); (x "x2", y "y2") ])
            | "polyline" | "polygon" ->
                match box.attrs.TryFind "points" with
                | Some s ->
                    let points = Svg.Geometry.points s
                    if tag = "polygon" && fillRefId.IsSome && not points.IsEmpty then
                        let sb = System.Text.StringBuilder()
                        points |> List.iteri (fun idx (px, py) ->
                            sb.Append(if idx = 0 then "M " else "L ") |> ignore
                            sb.Append(sprintf "%g %g " px py) |> ignore)
                        sb.Append("Z") |> ignore
                        let minX = points |> List.map fst |> List.min
                        let maxX = points |> List.map fst |> List.max
                        let minY = points |> List.map snd |> List.min
                        let maxY = points |> List.map snd |> List.max
                        emitFilledPathWithServer (sb.ToString()) DrawOp.NonZero (fun () -> (minX, minY, maxX - minX, maxY - minY))
                    elif beginFill ops svgCtx box then ops.Add(FillPolygon points)
                    if beginStroke ops box svgCtx then
                        if tag = "polygon" then ops.Add(StrokePolygon points)
                        else ops.Add(StrokePolyline points)
                | None -> ()
            | _ ->
                match Svg.Geometry.shape tag box.attrs svgCtx.ViewportW svgCtx.ViewportH style.FontSize 0. with
                | Some (Svg.Geometry.Oval (cx,cy,rx,ry)) ->
                    if fillRefId.IsSome then
                        let ellipsePath =
                            sprintf "M %g %g A %g %g 0 1 0 %g %g A %g %g 0 1 0 %g %g Z"
                                (cx - rx) cy rx ry (cx + rx) cy rx ry (cx - rx) cy
                        emitFilledPathWithServer ellipsePath DrawOp.NonZero (fun () -> (cx - rx, cy - ry, rx * 2.0, ry * 2.0))
                    elif beginFill ops svgCtx box then
                        ops.Add(if tag = "circle" then FillCircle(cx,cy,rx) else FillEllipse(cx,cy,rx,ry))
                    if beginStroke ops box svgCtx then
                        ops.Add(if tag = "circle" then StrokeCircle(cx,cy,rx) else StrokeEllipse(cx,cy,rx,ry))
                | Some (Svg.Geometry.Rectangle (left,top,w,h,rx,ry)) ->
                    let useRounded = rx > 0. && ry > 0. && rx <> ry
                    let rectPath () =
                        if rx > 0. || ry > 0. then
                            let (ax, ay) = if useRounded then (rx, ry) else let r = min rx ry in (r, r)
                            roundedRectPathDataXY left top w h (ax, ay) (ax, ay) (ax, ay) (ax, ay)
                        else
                            sprintf "M %g %g H %g V %g H %g Z" left top (left + w) (top + h) left
                    if fillRefId.IsSome then
                        emitFilledPathWithServer (rectPath ()) DrawOp.NonZero (fun () -> (left, top, w, h))
                    elif useRounded then
                        let r = rx,ry
                        let path = roundedRectPathDataXY left top w h r r r r
                        if beginFill ops svgCtx box then ops.Add(FillPath(path, DrawOp.NonZero))
                        if beginStroke ops box svgCtx then ops.Add(StrokePath path)
                    else
                        let r = min rx ry
                        if beginFill ops svgCtx box then
                            ops.Add(if r > 0. then FillRoundRect(left,top,w,h,r) else FillRect(left,top,w,h))
                    if (fillRefId.IsSome || not useRounded) && beginStroke ops box svgCtx then
                        if useRounded then ops.Add(StrokePath (rectPath ()))
                        else
                            let r = min rx ry
                            ops.Add(if r > 0. then StrokeRoundRect(left,top,w,h,r) else StrokeRect(left,top,w,h))
                | _ -> ()
            if hasMask then ops.Add(RestoreClip)
            ops.Add(Restore)

        | "path", _ ->
            match box.attrs.TryFind "d" with
            | Some pathData ->
                let fill = shapeFill svgCtx box
                let fillOpacity = svgOpacity box "fill-opacity"
                let fillRule =
                    match svgProperty box "fill-rule" with
                    | Some (CssParser.Keyword "evenodd") -> DrawOp.EvenOdd
                    | _ -> DrawOp.NonZero
                ops.Add(Save)
                let hasMask = applySvgMask ops box svgCtx
                ops.Add(Translate(x, y))
                match (if style.Transform.IsNone then box.attrs.TryFind "transform" else None) with
                | Some t -> for op in Svg.Transform.parse t |> List.collect Svg.Transform.toDrawOps do ops.Add(op)
                | None -> ()
                // Apply filter if present (must be before clip-path)
                let hasFilter = applyFilter ops box svgCtx.Defs
                // Apply clip-path if present
                let hasClipPath = applyClipPath ops box svgCtx
                if not (isNoPaint fill) && fillOpacity > 0.0 then
                    let refId = match fill with CssParser.Keyword s -> Svg.Gradient.parseUrlRef s | _ -> None
                    match refId with
                    | Some refId ->
                        let pathBounds () =
                            Svg.Geometry.shape "path" box.attrs svgCtx.ViewportW svgCtx.ViewportH style.FontSize 1.
                            |> Option.map Svg.Geometry.bounds |> Option.defaultValue (0.,0.,0.,0.)
                        // First check for gradient
                        match svgCtx.Defs.Gradients.TryFind refId with
                        | Some (Svg.LinearGradient (x1, y1, x2, y2, stops, units)) ->
                            // Convert stops to DrawOp format with opacity
                            let drawStops = stops |> List.map (fun s ->
                                let c = if s.Opacity < 1.0 || fillOpacity < 1.0
                                        then Color.rgba s.Color.R s.Color.G s.Color.B (byte (float s.Color.A * s.Opacity * fillOpacity))
                                        else s.Color
                                (s.Offset, c))
                            let (ax1, ay1, ax2, ay2) =
                                match units with
                                | Svg.ObjectBoundingBox ->
                                    let bx,by,bw,bh = pathBounds ()
                                    bx + x1 * bw, by + y1 * bh, bx + x2 * bw, by + y2 * bh
                                | Svg.UserSpaceOnUse -> (x1, y1, x2, y2)
                            ops.Add(FillPathWithLinearGradient (pathData, fillRule, ax1, ay1, ax2, ay2, drawStops, false))
                        | Some (Svg.RadialGradient (cx, cy, r, fx, fy, stops, units)) ->
                            let drawStops = stops |> List.map (fun s ->
                                let c = if s.Opacity < 1.0 || fillOpacity < 1.0
                                        then Color.rgba s.Color.R s.Color.G s.Color.B (byte (float s.Color.A * s.Opacity * fillOpacity))
                                        else s.Color
                                (s.Offset, c))
                            let (acx, acy, ar, afx, afy) =
                                match units with
                                | Svg.ObjectBoundingBox ->
                                    let bx,by,bw,bh = pathBounds ()
                                    bx + cx * bw, by + cy * bh, r * min bw bh, bx + fx * bw, by + fy * bh
                                | Svg.UserSpaceOnUse -> (cx, cy, r, fx, fy)
                            ops.Add(FillPathWithRadialGradient (pathData, fillRule, acx, acy, ar, afx, afy, drawStops, false))
                        | None ->
                            // Not a gradient, check for pattern
                            match svgCtx.Defs.Patterns.TryFind refId, svgCtx.PatternContents.TryFind refId with
                            | Some pattern, Some patternChildren when pattern.Width > 0.0 && pattern.Height > 0.0 ->
                                // Render pattern children to DrawOps
                                let patternOps =
                                    patternChildren
                                    |> List.collect (fun child -> paintBoxWithContext None 0.0 0.0 child None 0 None svgCtx)
                                ops.Add(FillPathWithPattern (pathData, fillRule, patternOps, pattern.Width, pattern.Height))
                            | _ ->
                                // Reference not found, fall back to black
                                ops.Add(SetFillColor Color.black)
                                ops.Add(FillPath (pathData, fillRule))
                    | None ->
                        // Regular solid color fill
                        ops.Add(SetFillColor (svgColor svgCtx box fill fillOpacity))
                        ops.Add(FillPath (pathData, fillRule))
                if beginStroke ops box svgCtx then ops.Add(StrokePath pathData)
                if hasClipPath then ops.Add(RestoreClip)
                if hasFilter then ops.Add(RestoreLayer)
                if hasMask then ops.Add(RestoreClip)
                ops.Add(Restore)
            | None -> ()

        // SVG <text> element
        | "text", _ when box.attrs.ContainsKey "x" || box.attrs.ContainsKey "y" ->
            let dx = svgLength "dx" svgCtx.ViewportW 0.
            let dy = svgLength "dy" svgCtx.ViewportH 0.
            let mutable tx = svgLength "x" svgCtx.ViewportW 0. + dx
            let mutable ty = svgLength "y" svgCtx.ViewportH 0. + dy
            let fontSize = style.FontSize
            let fontFamily = style.FontFamily
            let fw = fontWeightToInt style.FontWeight
            let fi = fontStyleToItalic style.FontStyle
            // Get text content from first text child
            let textContent =
                box.children
                |> List.tryPick (fun c -> c.text)
                |> Option.defaultValue ""
            if textContent.Length > 0 && beginFill ops svgCtx box then
                let anchor =
                    match svgProperty box "text-anchor" with
                    | Some (CssParser.Keyword s) -> s.Trim().ToLowerInvariant()
                    | _ -> box.attrs.TryFind "text-anchor" |> Option.map (fun s -> s.Trim().ToLowerInvariant()) |> Option.defaultValue "start"
                if anchor = "middle" || anchor = "end" then
                    let adv = Browser.TextMetrics.measureTextForStyle style textContent
                    tx <- tx - (if anchor = "middle" then adv * 0.5 else adv)
                let baselineAttr =
                    match svgProperty box "dominant-baseline" with
                    | Some (CssParser.Keyword s) -> s.Trim().ToLowerInvariant()
                    | _ -> box.attrs.TryFind "dominant-baseline" |> Option.map (fun s -> s.Trim().ToLowerInvariant()) |> Option.defaultValue ""
                if baselineAttr = "central" || baselineAttr = "middle" then
                    let m = Browser.TextMetrics.metricsForStyle style
                    ty <- ty + (m.Ascender + m.Descender) * 0.5
                elif baselineAttr = "hanging" || baselineAttr = "text-before-edge" then
                    let m = Browser.TextMetrics.metricsForStyle style
                    ty <- ty + m.Ascender
                emitShapedText ops textContent (x + tx) (y + ty) fontFamily fontSize fw fi 0.0

        // SVG <use> element - references another element by id
        | "use", _ ->
            match parseHref box.attrs with
            | Some refId when not (List.contains refId svgCtx.ActiveUses) ->
                match resolveUse refId svgCtx.UseScope with
                | Some target ->
                    ops.Add(Save)
                    let hasMask = applySvgMask ops box svgCtx
                    let ux = svgLength "x" svgCtx.ViewportW 0.
                    let uy = svgLength "y" svgCtx.ViewportH 0.
                    match (if style.Transform.IsNone then box.attrs.TryFind "transform" else None) with
                    | Some t -> for op in Svg.Transform.parse t |> List.collect Svg.Transform.toDrawOps do ops.Add(op)
                    | None -> ()
                    ops.Add(Translate(ux, uy))
                    let useFill =
                        match svgProperty box "fill" with
                        | Some v when isExplicitSvgFill box v -> Some v
                        | v -> svgCtx.InheritedFill |> Option.orElse v
                    let instance = { svgCtx with ActiveUses = refId :: svgCtx.ActiveUses; CurrentColor = Some style.Color; InheritedFill = useFill }
                    match target.tag with
                    | "symbol" ->
                        // A symbol supplies a viewport, but is not itself painted.
                        let useW = svgLength "width" svgCtx.ViewportW svgCtx.ViewportW
                        let useH = svgLength "height" svgCtx.ViewportH svgCtx.ViewportH
                        if useW > 0. && useH > 0. then
                            let transforms, userW, userH = Svg.Geometry.viewport target.attrs useW useH
                            ops.Add(SaveClip(0., 0., useW, useH))
                            for t in transforms do
                                for op in Svg.Transform.toDrawOps t do ops.Add(op)
                            let childCtx = { instance with ViewportW = userW; ViewportH = userH }
                            target.children |> List.iteri (fun i child ->
                                ops.AddRange(paintBoxWithContext None 0. 0. child (Some target.tag) i None childCtx))
                            ops.Add(RestoreClip)
                    | "path" | "rect" | "circle" | "ellipse" | "line" | "polyline" | "polygon"
                    | "g" | "use" | "svg" | "a" | "text" | "image" | "foreignObject" ->
                        // Paint the target, not just its children: a primitive has
                        // none, and a group's own transform applies to all of them.
                        ops.AddRange(paintBoxWithContext None 0. 0. target (Some "use") 0 None instance)
                    | _ -> ()
                    if hasMask then ops.Add(RestoreClip)
                    ops.Add(Restore)
                | None -> ()
            | _ -> ()

        // SVG <symbol>, <defs>, and metadata elements - don't render directly
        | "symbol", _ | "defs", _ | "metadata", _ -> ()

        | _ -> ()

        // Draw <input> form controls
        if box.tag = "input" && box.nodeId > 0 then
            // CSS-aware form control color helpers
            let formBg fallback =
                style.BackgroundColor |> Option.defaultValue fallback
            let formBorderColor fallback =
                let b = style.BoxModel.Border.Top
                if b.Style <> BoxModel.NoBorder && b.Width > 0.0 then b.Color else fallback
            let formBorderWidth fallback =
                let b = style.BoxModel.Border.Top
                if b.Style <> BoxModel.NoBorder && b.Width > 0.0 then b.Width else fallback
            let formAccent fallback =
                style.AccentColor |> Option.defaultValue fallback

            let inputType =
                match box.attrs.TryFind "type" with
                | Some t -> t.ToLowerInvariant()
                | None -> "text"
            let isTextLike =
                match inputType with
                | "text" | "password" | "" | "search" | "email" | "url" | "tel" | "number"
                | "date" | "month" | "week" | "time" | "datetime-local" -> true
                | _ -> false
            // A label in the control's font, from its left edge, centred vertically in the box.
            let controlLabel (text: string) (tx: float) (color: Color) =
                let fontWeight = fontWeightToInt style.FontWeight
                let fontItalic = fontStyleToItalic style.FontStyle
                let fontFamilies = if style.FontFamily.IsEmpty then ["Arial"] else style.FontFamily
                let ty = y + style.FontSize + (box.height - style.FontSize) / 2.0 - 2.0
                ops.Add(SetFillColor color)
                emitShapedText ops (displayOrder style text) tx ty fontFamilies style.FontSize fontWeight fontItalic 0.0
            let numberAttr (name: string) =
                match box.attrs.TryFind name with
                | Some v ->
                    match System.Double.TryParse(v.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                    | true, f when not (System.Double.IsNaN f) && not (System.Double.IsInfinity f) -> Some f
                    | _ -> None
                | None -> None
            if isTextLike then
                // Get value (from formValues or from attribute)
                let value =
                    match Map.tryFind box.nodeId formValues with
                    | Some v -> v
                    | None ->
                        match box.attrs.TryFind "value" with
                        | Some v -> v
                        | None -> ""
                let placeholder =
                    match box.attrs.TryFind "placeholder" with
                    | Some p -> p
                    | None -> ""
                let displayText =
                    if value.Length > 0 then
                        if inputType = "password" then
                            String.replicate value.Length "\u2022"  // Bullet chars
                        else value
                    else placeholder
                let textColor =
                    if value.Length > 0 then style.Color
                    else style.PlaceholderColor |> Option.defaultValue (Color.rgb 169uy 169uy 169uy)
                let padLeft = style.BoxModel.Padding.Left
                let padRight = style.BoxModel.Padding.Right
                let insetLeft = max 0.0 style.BoxModel.Border.Left.Width
                let insetRight = max 0.0 style.BoxModel.Border.Right.Width
                let textX = x + insetLeft + (if padLeft > 0.0 then padLeft else 4.0)
                let textY = y + style.FontSize + (box.height - style.FontSize) / 2.0 - 2.0
                let fontWeight = fontWeightToInt style.FontWeight
                let fontItalic = fontStyleToItalic style.FontStyle
                let fontFamilies = if style.FontFamily.IsEmpty then ["Arial"] else style.FontFamily
                ops.Add(SetFillColor textColor)
                // Clip text to input bounds
                let clipL = x + insetLeft
                let clipW = max 0.0 (box.width - insetLeft - insetRight - padRight)
                ops.Add(SaveClip(clipL, y, clipW, box.height))
                emitShapedText ops (displayOrder style displayText) textX textY fontFamilies style.FontSize fontWeight fontItalic 0.0
                ops.Add(RestoreClip)
                // Draw caret if focused
                if Browser.Selection.hasEditFocus() && Browser.Selection.caretVisible then
                    match Browser.Selection.focusedEditableId with
                    | Some fid when fid = box.nodeId ->
                        match Browser.Selection.getCaretPosition() with
                        | Some pos ->
                            let caretIdx = min (max 0 pos.CharOffset) value.Length
                            let caretX = textX + Browser.TextMetrics.measureTextForStyle style (displayText.Substring(0, min caretIdx displayText.Length))
                            let caretColor = style.CaretColor |> Option.defaultValue style.Color
                            ops.Add(SetStrokeColor caretColor)
                            ops.Add(DrawLine(caretX, y + 3.0, caretX, y + box.height - 3.0, DrawOp.LineStyle.Solid))
                        | None ->
                            // Show caret at end if no position
                            let caretX = textX + Browser.TextMetrics.measureTextForStyle style displayText
                            let caretColor = style.CaretColor |> Option.defaultValue style.Color
                            ops.Add(SetStrokeColor caretColor)
                            ops.Add(DrawLine(caretX, y + 3.0, caretX, y + box.height - 3.0, DrawOp.LineStyle.Solid))
                    | _ -> ()
            elif inputType = "checkbox" then
                let boxSize = 14.0
                let bx = x + 1.0
                let by = y + (box.height - boxSize) / 2.0
                // Background
                ops.Add(SetFillColor(formBg Color.white))
                ops.Add(FillRect(bx, by, boxSize, boxSize))
                // Border
                ops.Add(SetStrokeColor(formBorderColor (Color.rgb 169uy 169uy 169uy)))
                ops.Add(SetLineWidth (formBorderWidth 1.0))
                ops.Add(StrokeRect(bx, by, boxSize, boxSize))
                // Check if checked (from formValues or DOM attribute)
                let isChecked =
                    match Map.tryFind box.nodeId formValues with
                    | Some v -> v = "true"
                    | None -> box.attrs.ContainsKey "checked"
                if isChecked then
                    // Draw checkmark: two lines forming a check
                    ops.Add(SetStrokeColor(formAccent (Color.rgb 33uy 33uy 33uy)))
                    ops.Add(SetLineWidth 2.0)
                    ops.Add(DrawLine(bx + 3.0, by + 7.0, bx + 6.0, by + 11.0, DrawOp.LineStyle.Solid))
                    ops.Add(DrawLine(bx + 6.0, by + 11.0, bx + 11.0, by + 3.0, DrawOp.LineStyle.Solid))
            elif inputType = "radio" then
                let r = 7.0
                let cx = x + 1.0 + r
                let cy = y + box.height / 2.0
                // Background circle
                ops.Add(SetFillColor(formBg Color.white))
                ops.Add(FillCircle(cx, cy, r))
                // Border circle
                ops.Add(SetStrokeColor(formBorderColor (Color.rgb 169uy 169uy 169uy)))
                ops.Add(SetLineWidth (formBorderWidth 1.0))
                ops.Add(StrokeCircle(cx, cy, r))
                // Check if checked
                let isChecked =
                    match Map.tryFind box.nodeId formValues with
                    | Some v -> v = "true"
                    | None -> box.attrs.ContainsKey "checked"
                if isChecked then
                    ops.Add(SetFillColor(formAccent (Color.rgb 33uy 33uy 33uy)))
                    ops.Add(FillCircle(cx, cy, 4.0))
            elif inputType = "submit" || inputType = "button" || inputType = "reset" then
                // Button-style input: background with border
                ops.Add(SetFillColor(formBg (Color.rgb 240uy 240uy 240uy)))
                ops.Add(fillRectWithRadius x y box.width box.height style)
                ops.Add(SetStrokeColor(formBorderColor (Color.rgb 169uy 169uy 169uy)))
                match getCornerRadii style with
                | Some (tl, _, _, _) -> ops.Add(StrokeRoundRect(x, y, box.width, box.height, tl))
                | None -> ops.Add(StrokeRect(x, y, box.width, box.height))
                let label =
                    match box.attrs.TryFind "value" with
                    | Some v -> v
                    | None ->
                        if inputType = "reset" then "Reset"
                        elif inputType = "submit" then "Submit"
                        else ""
                let fontWeight = fontWeightToInt style.FontWeight
                let fontItalic = fontStyleToItalic style.FontStyle
                let fontFamilies = if style.FontFamily.IsEmpty then ["Arial"] else style.FontFamily
                let textW = Browser.TextMetrics.measureTextForStyle style label
                let textX = x + (box.width - textW) / 2.0
                let textY = y + style.FontSize + (box.height - style.FontSize) / 2.0 - 2.0
                ops.Add(SetFillColor style.Color)
                emitShapedText ops (displayOrder style label) textX textY fontFamilies style.FontSize fontWeight fontItalic 0.0
            elif inputType = "color" then
                // A swatch of the value (a simple colour, "#000000" by default) inside a button frame.
                ops.Add(SetFillColor(formBg (Color.rgb 239uy 239uy 239uy)))
                ops.Add(fillRectWithRadius x y box.width box.height style)
                ops.Add(SetStrokeColor(formBorderColor (Color.rgb 169uy 169uy 169uy)))
                ops.Add(StrokeRect(x, y, box.width, box.height))
                let value = box.attrs.TryFind "value" |> Option.defaultValue "#000000"
                let hex (i: int) =
                    let digit (c: char) =
                        if c >= '0' && c <= '9' then int c - int '0'
                        elif c >= 'a' && c <= 'f' then int c - int 'a' + 10
                        elif c >= 'A' && c <= 'F' then int c - int 'A' + 10
                        else 0
                    if value.Length = 7 then byte (digit value.[i] * 16 + digit value.[i + 1]) else 0uy
                ops.Add(SetFillColor(Color.rgb (hex 1) (hex 3) (hex 5)))
                ops.Add(FillRect(x + 6.0, y + 5.0, max 0.0 (box.width - 12.0), max 0.0 (box.height - 10.0)))
                ops.Add(SetStrokeColor(Color.rgb 119uy 119uy 119uy))
                ops.Add(SetLineWidth 1.0)
                ops.Add(StrokeRect(x + 6.0, y + 5.0, max 0.0 (box.width - 12.0), max 0.0 (box.height - 10.0)))
            elif inputType = "range" then
                // A track filled up to the thumb, whose position is the value between min and max
                // (HTML: default min 0, max 100, value their midpoint).
                let lo = numberAttr "min" |> Option.defaultValue 0.0
                let hi = max lo (numberAttr "max" |> Option.defaultValue 100.0)
                let v = numberAttr "value" |> Option.defaultValue (lo + (hi - lo) / 2.0)
                let fraction = if hi > lo then (min hi (max lo v) - lo) / (hi - lo) else 0.0
                let r = 7.0
                let trackX = x + r
                let trackW = max 0.0 (box.width - 2.0 * r)
                let cy = y + box.height / 2.0
                let accent = formAccent (Color.rgb 0uy 117uy 255uy)
                ops.Add(SetFillColor(Color.rgb 239uy 239uy 239uy))
                ops.Add(FillRoundRect(trackX, cy - 2.0, trackW, 4.0, 2.0))
                ops.Add(SetStrokeColor(Color.rgb 178uy 178uy 178uy))
                ops.Add(SetLineWidth 1.0)
                ops.Add(StrokeRoundRect(trackX, cy - 2.0, trackW, 4.0, 2.0))
                let thumbX = trackX + fraction * trackW
                ops.Add(SetFillColor accent)
                ops.Add(FillRoundRect(trackX, cy - 2.0, thumbX - trackX, 4.0, 2.0))
                ops.Add(FillCircle(thumbX, cy, r))
            elif inputType = "file" then
                // A "Browse…" button and the selection: a name, a count, or none.
                let buttonLabel = "Browse\u2026"
                let buttonW = Browser.TextMetrics.measureTextForStyle style buttonLabel + 16.0
                ops.Add(SetFillColor(Color.rgb 240uy 240uy 240uy))
                ops.Add(FillRect(x, y, buttonW, box.height))
                ops.Add(SetStrokeColor(Color.rgb 169uy 169uy 169uy))
                ops.Add(SetLineWidth 1.0)
                ops.Add(StrokeRect(x, y, buttonW, box.height))
                controlLabel buttonLabel (x + 8.0) style.Color
                let names =
                    match box.attrs.TryFind " files" with
                    | Some joined when joined <> "" -> joined.Split('\n') |> List.ofArray
                    | _ -> []
                let status =
                    match names with
                    | [] -> if box.attrs.ContainsKey "multiple" then "No files selected." else "No file selected."
                    | [ name ] -> name
                    | many -> sprintf "%d files selected." (List.length many)
                ops.Add(SaveClip(x + buttonW, y, max 0.0 (box.width - buttonW), box.height))
                controlLabel status (x + buttonW + 6.0) style.Color
                ops.Add(RestoreClip)
            elif inputType = "image" then
                // Without its image, an image button shows its alternative text in a frame.
                ops.Add(SetStrokeColor(Color.rgb 169uy 169uy 169uy))
                ops.Add(SetLineWidth 1.0)
                ops.Add(StrokeRect(x, y, box.width, box.height))
                ops.Add(SaveClip(x, y, box.width, box.height))
                controlLabel (box.attrs.TryFind "alt" |> Option.defaultValue "") (x + 4.0) style.Color
                ops.Add(RestoreClip)
            // Disabled overlay for inputs
            if box.attrs.ContainsKey "disabled" then
                ops.Add(SetFillColor(Color.rgba 255uy 255uy 255uy 128uy))
                ops.Add(FillRect(x, y, box.width, box.height))

        // <progress> and <meter> (HTML §4.10.13-14): a gauge filled to the value's fraction.
        if (box.tag = "progress" || box.tag = "meter") && box.nodeId > 0 then
            let numberAttr (name: string) =
                match box.attrs.TryFind name with
                | Some v ->
                    match System.Double.TryParse(v.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                    | true, f when not (System.Double.IsNaN f) && not (System.Double.IsInfinity f) -> Some f
                    | _ -> None
                | None -> None
            let radius = min 4.0 (box.height / 2.0)
            ops.Add(SetFillColor(style.BackgroundColor |> Option.defaultValue (Color.rgb 239uy 239uy 239uy)))
            ops.Add(FillRoundRect(x, y, box.width, box.height, radius))
            ops.Add(SetStrokeColor(Color.rgb 178uy 178uy 178uy))
            ops.Add(SetLineWidth 1.0)
            ops.Add(StrokeRoundRect(x, y, box.width, box.height, radius))
            let fraction, fill =
                if box.tag = "progress" then
                    // Indeterminate (no value): an empty bar.
                    let hi = match numberAttr "max" with Some m when m > 0.0 -> m | _ -> 1.0
                    match numberAttr "value" with
                    | Some v -> (min hi (max 0.0 v)) / hi, style.AccentColor |> Option.defaultValue (Color.rgb 0uy 117uy 255uy)
                    | None -> 0.0, Color.rgb 0uy 117uy 255uy
                else
                    let lo = numberAttr "min" |> Option.defaultValue 0.0
                    let hi = max lo (numberAttr "max" |> Option.defaultValue 1.0)
                    let v = min hi (max lo (numberAttr "value" |> Option.defaultValue 0.0))
                    let low = numberAttr "low" |> Option.map (fun l -> min hi (max lo l)) |> Option.defaultValue lo
                    let high = numberAttr "high" |> Option.map (fun h -> min hi (max low h)) |> Option.defaultValue hi
                    let optimum = numberAttr "optimum" |> Option.map (fun o -> min hi (max lo o)) |> Option.defaultValue ((lo + hi) / 2.0)
                    // The region holding the optimum is good (green); the region next to it is
                    // suboptimal (yellow); the far one is even less good (red).
                    let region (n: float) = if n < low then 0 elif n > high then 2 else 1
                    let distance = abs (region v - region optimum)
                    let color =
                        if distance = 0 then Color.rgb 16uy 124uy 16uy
                        elif distance = 1 then Color.rgb 255uy 185uy 0uy
                        else Color.rgb 196uy 43uy 28uy
                    (if hi > lo then (v - lo) / (hi - lo) else 0.0), color
            if fraction > 0.0 then
                ops.Add(SetFillColor fill)
                ops.Add(FillRoundRect(x, y, box.width * fraction, box.height, radius))

        // <button>: its chrome is the UA stylesheet's background and border, painted above like any
        // box's, so an author's `background: none; border: 0` leaves nothing behind.
        if box.tag = "button" && box.nodeId > 0 then
            if box.attrs.ContainsKey "disabled" then
                ops.Add(SetFillColor(Color.rgba 255uy 255uy 255uy 128uy))
                ops.Add(FillRect(x, y, box.width, box.height))

        // Draw <select> elements
        if box.tag = "select" && box.nodeId > 0 then
            let selBg = style.BackgroundColor |> Option.defaultValue Color.white
            let selBc = let b = style.BoxModel.Border.Top in if b.Style <> BoxModel.NoBorder && b.Width > 0.0 then b.Color else Color.rgb 169uy 169uy 169uy
            ops.Add(SetFillColor selBg)
            ops.Add(fillRectWithRadius x y box.width box.height style)
            ops.Add(SetStrokeColor selBc)
            match getCornerRadii style with
            | Some (tl, _, _, _) -> ops.Add(StrokeRoundRect(x, y, box.width, box.height, tl))
            | None -> ops.Add(StrokeRect(x, y, box.width, box.height))
            match box.attrs.TryFind " listbox" with
            | Some listing ->
                // A list box: one row per option, the selected ones highlighted.
                let rowH = Browser.IncrementalLayout.listBoxRowHeight style.FontSize
                let rows = if listing = "" then [||] else listing.Split('\n')
                let fontWeight = fontWeightToInt style.FontWeight
                let fontItalic = fontStyleToItalic style.FontStyle
                let fontFamilies = if style.FontFamily.IsEmpty then ["Arial"] else style.FontFamily
                ops.Add(SaveClip(x + 1.0, y + 1.0, max 0.0 (box.width - 2.0), max 0.0 (box.height - 2.0)))
                rows |> Array.iteri (fun i row ->
                    let top = y + 2.0 + float i * rowH
                    if top < y + box.height then
                        let selected = row.StartsWith "1"
                        let text = if row.Length > 0 then row.Substring 1 else ""
                        if selected then
                            ops.Add(SetFillColor(Color.rgb 206uy 206uy 206uy))
                            ops.Add(FillRect(x + 1.0, top, max 0.0 (box.width - 2.0), rowH))
                        ops.Add(SetFillColor style.Color)
                        emitShapedText ops (displayOrder style text) (x + 4.0) (top + (rowH + style.FontSize) / 2.0 - 2.0) fontFamilies style.FontSize fontWeight fontItalic 0.0)
                ops.Add(RestoreClip)
            | None ->
                // Display selected option text
                let selectedText =
                    match Map.tryFind box.nodeId formValues with
                    | Some v -> v
                    | None ->
                        match box.attrs.TryFind "value" with
                        | Some v -> v
                        | None -> ""
                let fontWeight = fontWeightToInt style.FontWeight
                let fontItalic = fontStyleToItalic style.FontStyle
                let fontFamilies = if style.FontFamily.IsEmpty then ["Arial"] else style.FontFamily
                let textX = x + 4.0
                let textY = y + style.FontSize + (box.height - style.FontSize) / 2.0 - 2.0
                ops.Add(SetFillColor style.Color)
                ops.Add(SaveClip(x + 2.0, y, box.width - 20.0, box.height))
                emitShapedText ops (displayOrder style selectedText) textX textY fontFamilies style.FontSize fontWeight fontItalic 0.0
                ops.Add(RestoreClip)
                // Down arrow on right side
                let arrowX = x + box.width - 14.0
                let arrowY = y + box.height / 2.0 - 2.0
                ops.Add(SetStrokeColor(Color.rgb 100uy 100uy 100uy))
                ops.Add(SetLineWidth 1.5)
                ops.Add(DrawLine(arrowX, arrowY, arrowX + 4.0, arrowY + 4.0, DrawOp.LineStyle.Solid))
                ops.Add(DrawLine(arrowX + 4.0, arrowY + 4.0, arrowX + 8.0, arrowY, DrawOp.LineStyle.Solid))
            if box.attrs.ContainsKey "disabled" then
                ops.Add(SetFillColor(Color.rgba 255uy 255uy 255uy 128uy))
                ops.Add(FillRect(x, y, box.width, box.height))

        // Draw <textarea> elements
        if box.tag = "textarea" && box.nodeId > 0 then
            // The frame and background are CSS (the UA sheet gives a 1px gray border and a white
            // field), so an author `border: 0` / transparent background removes them.
            let taBorder = style.BoxModel.Border.Top
            let taBw = if taBorder.Style <> BoxModel.NoBorder && taBorder.Width > 0.0 then taBorder.Width else 0.0
            if taBw > 0.0 then
                ops.Add(SetStrokeColor taBorder.Color)
                ops.Add(SetLineWidth taBw)
                match getCornerRadii style with
                | Some (tl, _, _, _) -> ops.Add(StrokeRoundRect(x, y, box.width, box.height, tl))
                | None -> ops.Add(StrokeRect(x, y, box.width, box.height))
            match style.BackgroundColor with
            | Some taBg ->
                let inset = taBw
                ops.Add(SetFillColor taBg)
                match getCornerRadii style with
                | Some (tl, _, _, _) -> ops.Add(FillRoundRect(x + inset, y + inset, box.width - 2.0 * inset, box.height - 2.0 * inset, max 0.0 (tl - inset)))
                | None -> ops.Add(FillRect(x + inset, y + inset, box.width - 2.0 * inset, box.height - 2.0 * inset))
            | None -> ()
            // Get value
            let value =
                match Map.tryFind box.nodeId formValues with
                | Some v -> v
                | None ->
                    match box.attrs.TryFind "value" with
                    | Some v -> v
                    | None -> ""
            let placeholder =
                match box.attrs.TryFind "placeholder" with
                | Some p -> p
                | None -> ""
            let displayText = if value.Length > 0 then value else placeholder
            let textColor =
                if value.Length > 0 then style.Color
                else style.PlaceholderColor |> Option.defaultValue (Color.rgb 169uy 169uy 169uy)
            let fontWeight = fontWeightToInt style.FontWeight
            let fontItalic = fontStyleToItalic style.FontStyle
            let fontFamilies = if style.FontFamily.IsEmpty then ["Arial"] else style.FontFamily
            ops.Add(SetFillColor textColor)
            ops.Add(SaveClip(x + 2.0, y + 1.0, box.width - 4.0, box.height - 2.0))
            // Multi-line: split on newlines and render each line
            let lines = displayText.Split('\n')
            let lineH = style.FontSize * 1.5
            for i in 0 .. lines.Length - 1 do
                let lineY = y + style.FontSize + 2.0 + float i * lineH
                if lineY < y + box.height then
                    emitShapedText ops (displayOrder style lines.[i]) (x + 4.0) lineY fontFamilies style.FontSize fontWeight fontItalic 0.0
            ops.Add(RestoreClip)
            // Draw caret if focused
            if Browser.Selection.hasEditFocus() && Browser.Selection.caretVisible then
                match Browser.Selection.focusedEditableId with
                | Some fid when fid = box.nodeId ->
                    let caretX = x + 4.0 + Browser.TextMetrics.measureTextForStyle style displayText
                    let caretColor = style.CaretColor |> Option.defaultValue style.Color
                    ops.Add(SetStrokeColor caretColor)
                    ops.Add(DrawLine(caretX, y + 3.0, caretX, y + box.height - 3.0, DrawOp.LineStyle.Solid))
                | _ -> ()
            if box.attrs.ContainsKey "disabled" then
                ops.Add(SetFillColor(Color.rgba 255uy 255uy 255uy 128uy))
                ops.Add(FillRect(x, y, box.width, box.height))

        // Draw list markers for boxes whose computed display is list-item (CSS Lists §3).
        // The UA stylesheet gives <li> that display by default; author display overrides
        // must be authoritative here.
        if box.style.Display = Style.ListItem then
            // Determine marker position (inside vs outside)
            let isInside = style.ListStylePosition = Some Style.Inside
            let markerX text =
                if isInside then x
                else x - Browser.TextMetrics.measureTextForStyle style text - Browser.TextMetrics.measureTextForStyle style " "
            let markerY = y + style.FontSize  // Baseline aligned with text

            // Determine marker type (explicit or inherit from parent list type)
            let markerType =
                match style.ListStyleType with
                | Some t -> Some t
                | None ->
                    // Default based on parent element
                    match parentTag with
                    | Some "ul" -> Some Style.Disc
                    | Some "ol" -> Some Style.Decimal
                    // A non-list `display:list-item` defaults to the initial list-style-type, disc.
                    | _ -> Some Style.Disc
            let markerNumber = listMarkerValue |> Option.defaultValue (childIndex + 1)
            let alphaMarker upper n =
                if n <= 0 then string n
                else
                    let baseCode = if upper then int 'A' else int 'a'
                    string (char (baseCode + ((n - 1) % 26)))
            let romanMarker upper n =
                if n <= 0 then string n
                else
                    let numerals =
                        if upper then
                            [(1000, "M"); (900, "CM"); (500, "D"); (400, "CD");
                             (100, "C"); (90, "XC"); (50, "L"); (40, "XL");
                             (10, "X"); (9, "IX"); (5, "V"); (4, "IV"); (1, "I")]
                        else
                            [(1000, "m"); (900, "cm"); (500, "d"); (400, "cd");
                             (100, "c"); (90, "xc"); (50, "l"); (40, "xl");
                             (10, "x"); (9, "ix"); (5, "v"); (4, "iv"); (1, "i")]
                    let rec convert remaining result =
                        if remaining = 0 then result
                        else
                            let (value, numeral) = numerals |> List.find (fun (v, _) -> v <= remaining)
                            convert (remaining - value) (result + numeral)
                    convert n ""

            let bulletRadius = max 1.0 (style.FontSize * 0.1875)
            let bulletX = if isInside then x + bulletRadius else x - style.FontSize * 0.5 - bulletRadius
            match markerType with
            | Some Style.NoMarker -> ()
            | Some Style.Disc ->
                let bulletY = y + style.FontSize / 2.0
                ops.Add(SetFillColor style.Color)
                ops.Add(FillCircle(bulletX, bulletY, bulletRadius))
            | Some Style.Circle ->
                let bulletY = y + style.FontSize / 2.0
                ops.Add(SetStrokeColor style.Color)
                ops.Add(SetLineWidth 1.0)
                ops.Add(StrokeCircle(bulletX, bulletY, bulletRadius))
            | Some Style.Square ->
                let bulletY = y + style.FontSize / 2.0 - bulletRadius
                ops.Add(SetFillColor style.Color)
                ops.Add(FillRect(bulletX - bulletRadius, bulletY, bulletRadius * 2.0, bulletRadius * 2.0))
            | Some Style.DisclosureClosed ->
                let cy = y + style.FontSize / 2.0
                let cx = if isInside then x + 6.0 else x - 10.0
                ops.Add(SetFillColor style.Color)
                ops.Add(FillPolygon [(cx - 3.0, cy - 5.0); (cx - 3.0, cy + 5.0); (cx + 5.0, cy)])
            | Some Style.DisclosureOpen ->
                let cy = y + style.FontSize / 2.0
                let cx = if isInside then x + 6.0 else x - 10.0
                ops.Add(SetFillColor style.Color)
                ops.Add(FillPolygon [(cx - 5.0, cy - 3.0); (cx + 5.0, cy - 3.0); (cx, cy + 5.0)])
            | Some Style.Decimal ->
                let numberText = sprintf "%d." markerNumber
                ops.Add(SetFillColor style.Color)
                emitShapedText ops numberText (markerX numberText) markerY style.FontFamily style.FontSize (fontWeightToInt style.FontWeight) (fontStyleToItalic style.FontStyle) 0.0
            | Some Style.DecimalLeadingZero ->
                let numberText = sprintf "%02d." markerNumber
                ops.Add(SetFillColor style.Color)
                emitShapedText ops numberText (markerX numberText) markerY style.FontFamily style.FontSize (fontWeightToInt style.FontWeight) (fontStyleToItalic style.FontStyle) 0.0
            | Some Style.LowerAlpha ->
                let numberText = sprintf "%s." (alphaMarker false markerNumber)
                ops.Add(SetFillColor style.Color)
                emitShapedText ops numberText (markerX numberText) markerY style.FontFamily style.FontSize (fontWeightToInt style.FontWeight) (fontStyleToItalic style.FontStyle) 0.0
            | Some Style.UpperAlpha ->
                let numberText = sprintf "%s." (alphaMarker true markerNumber)
                ops.Add(SetFillColor style.Color)
                emitShapedText ops numberText (markerX numberText) markerY style.FontFamily style.FontSize (fontWeightToInt style.FontWeight) (fontStyleToItalic style.FontStyle) 0.0
            | Some Style.LowerRoman ->
                let numberText = sprintf "%s." (romanMarker false markerNumber)
                ops.Add(SetFillColor style.Color)
                emitShapedText ops numberText (markerX numberText) markerY style.FontFamily style.FontSize (fontWeightToInt style.FontWeight) (fontStyleToItalic style.FontStyle) 0.0
            | Some Style.UpperRoman ->
                let numberText = sprintf "%s." (romanMarker true markerNumber)
                ops.Add(SetFillColor style.Color)
                emitShapedText ops numberText (markerX numberText) markerY style.FontFamily style.FontSize (fontWeightToInt style.FontWeight) (fontStyleToItalic style.FontStyle) 0.0
            | None -> ()  // No parent list element

    // Unlike display:none, visibility:hidden permits visible children. Establish
    // their coordinate system and clip even if this container itself is hidden.
    if box.tag = "svg" || box.tag = "g" then
        let outer = box.tag = "svg" && not svgCtx.InViewport
        if box.tag = "g" then appliedSvgFilter <- applyFilter ops box svgCtx.Defs
        ops.Add(Save)
        appliedSvgTransform <- true
        if outer then ops.Add(Translate(x, y))
        if style.Transform.IsNone then
            match box.attrs.TryFind "transform" with
            | Some t ->
                let cx = if outer then box.width * 0.5 else 0.
                let cy = if outer then box.height * 0.5 else 0.
                if outer then ops.Add(Translate(cx, cy))
                for op in Svg.Transform.parse t |> List.collect Svg.Transform.toDrawOps do ops.Add(op)
                if outer then ops.Add(Translate(-cx, -cy))
            | None -> ()
        if box.tag = "g" then
            appliedSvgGroupMask <- applySvgMask ops box svgCtx
            appliedSvgGroupClip <- applyClipPath ops box svgCtx
        else
            let vpW, vpH =
                if svgCtx.InViewport then
                    ops.Add(Translate(svgLength "x" svgCtx.ViewportW 0., svgLength "y" svgCtx.ViewportH 0.))
                    svgLength "width" svgCtx.ViewportW svgCtx.ViewportW, svgLength "height" svgCtx.ViewportH svgCtx.ViewportH
                else
                    let pad, border = style.BoxModel.Padding, style.BoxModel.Border
                    let left, top = pad.Left + border.Left.Width, pad.Top + border.Top.Width
                    if left <> 0. || top <> 0. then ops.Add(Translate(left,top))
                    max 0. (box.width - left - pad.Right - border.Right.Width), max 0. (box.height - top - pad.Bottom - border.Bottom.Width)
            ops.Add(SaveClip(0.0, 0.0, vpW, vpH))
            appliedSvgViewportClip <- true
            let transforms, userW, userH = Svg.Geometry.viewport box.attrs vpW vpH
            childViewportW <- userW
            childViewportH <- userH
            for t in transforms do
                for op in Svg.Transform.toDrawOps t do ops.Add(op)

    // Root overflow is applied to the viewport, which the host already clips.
    // Clipping the root's document-space box as well cuts off scrolled content
    // when <html> itself is only as tall as the initial viewport.
    let hasOverflowClip =
        style.OverflowX = Some Style.Clip || style.OverflowY = Some Style.Clip

    let isPropagatedBody =
        rootPropagatesBodyOverflow && box.tag = "body" && parentTag = Some "html"

    let shouldClip =
        not appliedSvgViewportClip && not (box.tag = "html" && parentTag.IsNone) && not isPropagatedBody &&
        match style.OverflowX, style.OverflowY with
        | Some Style.Hidden, _ | _, Some Style.Hidden
        | Some Style.Scroll, _ | _, Some Style.Scroll
        | Some Style.Auto, _ | _, Some Style.Auto
        | Some Style.Clip, _ | _, Some Style.Clip -> true
        | _ -> false

    if shouldClip then
        let border = style.BoxModel.Border
        let padding = style.BoxModel.Padding
        let clipBox = if hasOverflowClip then style.OverflowClipBox |> Option.defaultValue Style.ClipPaddingBox else Style.ClipPaddingBox
        let clipMargin = if hasOverflowClip then style.OverflowClipMargin |> Option.defaultValue 0.0 else 0.0
        let (originX, originY, originWidth, originHeight) =
            match clipBox with
            | Style.ClipBorderBox ->
                (x, y, box.width, box.height)
            | Style.ClipPaddingBox | Style.ClipText ->
                (x + border.Left.Width,
                 y + border.Top.Width,
                 max 0.0 (box.width - border.Left.Width - border.Right.Width),
                 max 0.0 (box.height - border.Top.Width - border.Bottom.Width))
            | Style.ClipContentBox ->
                (x + border.Left.Width + padding.Left,
                 y + border.Top.Width + padding.Top,
                 max 0.0 (box.width - border.Left.Width - border.Right.Width - padding.Left - padding.Right),
                 max 0.0 (box.height - border.Top.Width - border.Bottom.Width - padding.Top - padding.Bottom))
        let clipX = originX - clipMargin
        let clipY = originY - clipMargin
        let clipWidth = originWidth + clipMargin * 2.0
        let clipHeight = originHeight + clipMargin * 2.0
        // Overflow clips to the padding box. For rounded boxes, approximate the
        // padding-box corner curve by reusing the existing radius path machinery.
        (match getCornerRadii style with
         | Some (tl, tr, br, bl) ->
            if hasEllipticalRadius style then
                match getCornerRadiiXY style with
                | Some (a, b, c, d) -> ops.Add(SaveClipPath (roundedRectPathDataXY clipX clipY clipWidth clipHeight a b c d))
                | None -> ops.Add(SaveClipPath (roundedRectPathData clipX clipY clipWidth clipHeight tl tr br bl))
            else ops.Add(SaveClipPath (roundedRectPathData clipX clipY clipWidth clipHeight tl tr br bl))
         | None -> ops.Add(SaveClip(clipX, clipY, clipWidth, clipHeight)))
        clipWidthStack.Push(clipWidth)

    // Apply scroll offset for this box
    let mutable scrollSx = 0.0
    let mutable scrollSy = 0.0
    let hasScrollOffset =
        if box.nodeId > 0 then
            match Map.tryFind box.nodeId scrollState with
            | Some (sx, sy) when sx <> 0.0 || sy <> 0.0 ->
                ops.Add(Save)
                ops.Add(Translate(-sx, -sy))
                scrollSx <- sx
                scrollSy <- sy
                true
            | _ -> false
        else false
    // Overflow hidden, auto and scroll establish a scroll container even at
    // offset zero; clip does not. The root scrollport is the viewport.
    let isStickyScrollContainer =
        box.tag <> "html" && not isPropagatedBody &&
        (match style.OverflowX, style.OverflowY with
         | Some Style.Hidden, _ | _, Some Style.Hidden
         | Some Style.Scroll, _ | _, Some Style.Scroll
         | Some Style.Auto, _ | _, Some Style.Auto -> true
         | _ -> false)
    if isStickyScrollContainer then
        let border = style.BoxModel.Border
        stickyScrollCtx.Push((scrollSx, scrollSy, x + border.Left.Width, y + border.Top.Width,
                              max 0.0 (box.width - border.Left.Width - border.Right.Width),
                              max 0.0 (box.height - border.Top.Width - border.Bottom.Width)))

    // Paint children (pass accumulated position and SVG context)
    // Merge current element's style into context for SVG elements
    let childSvgCtx =
        if box.tag = "svg" then
            // Collect paint servers from the SVG tree.
            let defs = collectDefs box
            let scope = if svgCtx.InViewport then svgCtx.UseScope else Some { Root = box; Parent = svgCtx.UseScope; ById = None }
            let patternContents = collectPatternContents box
            let maskContents = collectMaskContents box
            let svgFill =
                match svgProperty box "fill" with
                | Some v when isExplicitSvgFill box v -> Some v
                | v -> svgCtx.InheritedFill |> Option.orElse v
            { svgCtx with
                Defs =
                    { svgCtx.Defs with
                        Gradients = Map.fold (fun m k v -> Map.add k v m) svgCtx.Defs.Gradients defs.Gradients
                        Stylesheets = svgCtx.Defs.Stylesheets @ defs.Stylesheets
                        Markers = Map.fold (fun m k v -> Map.add k v m) svgCtx.Defs.Markers defs.Markers
                        Patterns = Map.fold (fun m k v -> Map.add k v m) svgCtx.Defs.Patterns defs.Patterns
                        Masks = Map.fold (fun m k v -> Map.add k v m) svgCtx.Defs.Masks defs.Masks
                        Filters = Map.fold (fun m k v -> Map.add k v m) svgCtx.Defs.Filters defs.Filters }
                UseScope = scope
                CurrentColor = Some box.style.Color
                InheritedFill = svgFill
                PatternContents = Map.fold (fun m k v -> Map.add k v m) svgCtx.PatternContents patternContents
                MaskContents = Map.fold (fun m k v -> Map.add k v m) svgCtx.MaskContents maskContents
                InViewport = true; ViewportW = childViewportW; ViewportH = childViewportH }
        elif box.tag = "foreignObject" then { svgCtx with InViewport = false }
        else
            if svgCtx.InViewport then
                match svgProperty box "fill" with
                | Some v when isExplicitSvgFill box v -> { svgCtx with InheritedFill = Some v }
                | _ -> svgCtx
            else svgCtx

    // Handle <math> MathML content (paint all math children internally)
    let mathHandled =
        if box.tag = "math" && box.nodeId > 0 then
            ops.AddRange(Browser.MathLayout.paintMath box.nodeId box.style box.attrs x y)
            true
        else false

    // Handle ruby elements specially
    let rubyHandled = paintRuby ops x y box

    // Paint children (unless ruby/math/svg-defs already handled them).
    // SVG <symbol>, <defs>, <metadata>, <title>, <desc> are non-rendering
    // containers — their content is only painted when referenced via <use>.
    let isSvgNonRenderingContainer =
        match box.tag with
        | "symbol" | "defs" | "metadata" | "title" | "desc"
        | "mask" | "clipPath" | "clippath" | "pattern" | "filter" | "marker"
        | "linearGradient" | "lineargradient" | "radialGradient" | "radialgradient" -> true
        | _ -> false
    if not rubyHandled && not mathHandled && not isSvgNonRenderingContainer then
        // SVG elements that applied their own transform use local coordinates for children
        let (childAbsX, childAbsY) = if appliedSvgTransform then (0.0, 0.0) else (x, y)
        let indexed = box.children |> List.mapi (fun i c -> (i, c))
        let isListItemBox (child: MLayoutBox) =
            child.style.Display = Style.ListItem
        let orderedListChildValues =
            if box.tag = "ol" then
                let listItems = indexed |> List.filter (fun (_, child) -> isListItemBox child)
                let reversed = isHtmlBooleanAttrPresent "reversed" box.attrs
                let start =
                    match tryParseIntAttr "start" box.attrs with
                    | Some n -> n
                    | None -> if reversed then listItems.Length else 1
                let step = if reversed then -1 else 1
                let values = System.Collections.Generic.Dictionary<int, int>()
                let mutable current = start
                for (idx, child) in indexed do
                    if isListItemBox child then
                        let markerValue = tryParseIntAttr "value" child.attrs |> Option.defaultValue current
                        values.[idx] <- markerValue
                        current <- markerValue + step
                values
            else System.Collections.Generic.Dictionary<int, int>()
        let sameDeco (a: Style.Style) (b: Style.Style) =
            let ca = a.TextDecoration.Color |> Option.defaultValue a.Color
            let cb = b.TextDecoration.Color |> Option.defaultValue b.Color
            a.TextDecoration = b.TextDecoration && ca = cb
        let mutable prevDecoWord: (float * float * Style.Style) option = None
        let paintChild ax ay parent idx (child: MLayoutBox) =
            let markerValue =
                match orderedListChildValues.TryGetValue idx with
                | true, value -> Some value
                | false, _ -> None
            // The top layer is emitted after ordinary stacking contexts, out
            // of ancestor clips and stacking (paintBox).
            if not topLayer.IsEmpty && child.nodeId > 0 && topLayer |> List.exists (fun (id, _) -> id = child.nodeId)
               && not (deferredTopLayer.ContainsKey child.nodeId) then
                prevDecoWord <- None
                deferredTopLayer.[child.nodeId] <- (ax, ay, child, parent, idx, childSvgCtx)
            else
                ops.AddRange(paintBoxWithContext stacking ax ay child (Some parent) idx markerValue childSvgCtx)
                let cStyle =
                    if child.nodeId > 0 then
                        Map.tryFind child.nodeId styleOverrides |> Option.defaultValue child.style
                    else child.style
                if child.tag = "text" && child.textPaint = PositionedText && child.width = 0.0 && child.height = 0.0 then
                    match prevDecoWord with
                    | Some (_, _, prevStyle) when not (sameDeco prevStyle cStyle) ->
                        prevDecoWord <- None
                    | _ -> ()
                elif child.tag = "text" && child.textPaint = PositionedText && child.width > 0.0 && child.height > 0.0
                     && cStyle.Display <> Style.DisplayNone
                     && cStyle.Visibility <> Some Style.VisibilityHidden
                     && cStyle.Visibility <> Some Style.VisibilityCollapse
                     && cStyle.TextDecoration.Line <> Style.NoDecoration
                     && (child.text |> Option.exists (fun t -> t <> "" && not (t |> Seq.forall (fun ch -> ch = ' ' || ch = '\t' || ch = '\r')))) then
                    let ti = cStyle.TextIndent |> Option.defaultValue 0.0
                    let startX = ax + child.x + ti
                    let endX = startX + child.width
                    let lh = cStyle.FontSize * (cStyle.LineHeight |> Option.defaultValue 1.15)
                    let m = Browser.TextMetrics.metricsForStyle cStyle
                    let by = ay + child.y + (lh - (m.Ascender + abs m.Descender)) / 2.0 + m.Ascender
                    match prevDecoWord with
                    | Some (prevEndX, prevBy, prevStyle)
                        when sameDeco prevStyle cStyle
                             && abs (by - prevBy) < 1.5
                             && startX > prevEndX + 0.05
                             && startX - prevEndX < max 40.0 (cStyle.FontSize * 3.0) ->
                            match cStyle.Opacity with
                            | Some o when o < 1.0 ->
                                ops.Add(Save)
                                ops.Add(SetOpacity o)
                                renderTextDecoration ops cStyle.TextDecoration cStyle.Color cStyle.FontSize by prevEndX startX
                                ops.Add(Restore)
                            | _ ->
                                renderTextDecoration ops cStyle.TextDecoration cStyle.Color cStyle.FontSize by prevEndX startX
                    | _ -> ()
                    prevDecoWord <- Some (endX, by, cStyle)
                else
                    prevDecoWord <- None
        stickyContainingBlockCtx.Push((x, y, box.width, box.height))
        try
            match stacking with
            | Some plan when plan.ContainsKey(box :> obj) ->
                for child in plan.[box :> obj] do
                    paintChild (childAbsX + child.OffsetX) (childAbsY + child.OffsetY) child.ParentTag child.SourceIndex child.Box
            | _ ->
                let ordered =
                    if indexed |> List.exists (fun (_, c) -> childStackLayer box c <> struct (0, 0)) then
                        indexed |> List.sortBy (fun (i, c) -> childStackLayer box c, i)
                    else indexed
                for (idx, child) in ordered do paintChild childAbsX childAbsY box.tag idx child
        finally
            stickyContainingBlockCtx.Pop() |> ignore

    // Draw column rules between multi-column columns
    if style.ColumnCount.IsSome || style.ColumnWidth.IsSome then
        let ruleWidth = style.ColumnRuleWidth |> Option.defaultValue 0.0
        let ruleStyle = style.ColumnRuleStyle |> Option.defaultValue "none"
        if ruleWidth > 0.0 && ruleStyle <> "none" then
            let ruleColor = style.ColumnRuleColor |> Option.defaultValue style.Color
            let colGap = style.ColumnGap |> Option.defaultValue 0.0
            let padding = style.BoxModel.Padding
            let border = style.BoxModel.Border
            let insetLeft = padding.Left + border.Left.Width
            let insetTop = padding.Top + border.Top.Width
            let availW = box.width - insetLeft - padding.Right - border.Right.Width
            let numCols =
                match style.ColumnCount with
                | Some c -> c
                | None ->
                    match style.ColumnWidth with
                    | Some w -> max 1 (int ((availW + colGap) / (w + colGap)))
                    | None -> 1
            let colWidth = (availW - colGap * float (numCols - 1)) / float numCols
            for i in 1 .. numCols - 1 do
                let ruleX = x + insetLeft + float i * (colWidth + colGap) - colGap / 2.0
                let ruleY = y + insetTop
                let ruleH = box.height - insetTop - padding.Bottom - border.Bottom.Width
                ops.Add(SetFillColor ruleColor)
                ops.Add(FillRect(ruleX - ruleWidth / 2.0, ruleY, ruleWidth, ruleH))

    // Restore scroll offset and its independently established scroll context.
    if hasScrollOffset then ops.Add(Restore)
    if isStickyScrollContainer then stickyScrollCtx.Pop() |> ignore

    // Restore clipping
    if shouldClip then
        ops.Add(RestoreClip)
        if clipWidthStack.Count > 0 then clipWidthStack.Pop() |> ignore

    // Restore an SVG group's clip-path. It was discarded, so a <g clip-path> left its clip on and
    // hid everything painted after it (Wikipedia's wordmark: the page stayed blank).
    if appliedSvgGroupClip then
        ops.Add(RestoreClip)
    if appliedSvgGroupMask then
        ops.Add(RestoreClip)

    // Restore SVG viewport clip (before restoring transform)
    if appliedSvgViewportClip then
        ops.Add(RestoreClip)

    // Restore SVG transform (after children painted)
    if appliedSvgTransform then
        ops.Add(Restore)

    // Restore SVG filter layer if applied to group
    if appliedSvgFilter then
        ops.Add(RestoreLayer)

    // Suppressing a scrollbar doesn't change the scrollport, clip or content offset.
    let scrollbarWidth = style.ScrollbarWidth
    let hScroll = Style.userScrollable style.OverflowX
    let vScroll = Style.userScrollable style.OverflowY
    if not overlayScrollbars && scrollbarWidth > 0.0 && (hScroll || vScroll) && box.tag <> "html" && not isPropagatedBody && not box.children.IsEmpty then
        let contentWidth, contentHeight = scrollContentSize box
        let scrollbarMinThumb = 20.0  // Minimum thumb size
        let thumbColor, trackColor =
            style.ScrollbarColor |> Option.defaultValue (Color.rgb 180uy 180uy 180uy, Color.rgb 240uy 240uy 240uy)

        // Look up actual scroll position for this node
        let (scrollX, scrollY) =
            if box.nodeId > 0 then
                match Map.tryFind box.nodeId scrollState with Some s -> s | None -> (0.0, 0.0)
            else (0.0, 0.0)

        // Vertical scrollbar
        if vScroll && contentHeight > box.height + 1.0 then
            let trackX = x + box.width - scrollbarWidth
            let trackY = y
            let trackHeight = box.height

            // Scrollbar track (light gray background)
            ops.Add(SetFillColor trackColor)
            ops.Add(FillRect(trackX, trackY, scrollbarWidth, trackHeight))

            // Scrollbar thumb (darker gray)
            let visibleRatio = box.height / contentHeight
            let thumbHeight = min trackHeight (max scrollbarMinThumb (trackHeight * visibleRatio))
            let maxScroll = contentHeight - box.height
            let scrollRatio = if maxScroll > 0.0 then scrollY / maxScroll else 0.0
            let thumbY = trackY + (trackHeight - thumbHeight) * (min 1.0 (max 0.0 scrollRatio))

            ops.Add(SetFillColor thumbColor)
            ops.Add(FillRect(trackX + 2.0, thumbY + 2.0, scrollbarWidth - 4.0, thumbHeight - 4.0))

        // Horizontal scrollbar
        if hScroll && contentWidth > box.width + 1.0 then
            let trackX = x
            let trackY = y + box.height - scrollbarWidth
            let trackWidth = box.width

            // Scrollbar track
            ops.Add(SetFillColor trackColor)
            ops.Add(FillRect(trackX, trackY, trackWidth, scrollbarWidth))

            // Scrollbar thumb
            let visibleRatio = box.width / contentWidth
            let thumbWidth = min trackWidth (max scrollbarMinThumb (trackWidth * visibleRatio))
            let maxScroll = contentWidth - box.width
            let scrollRatio = if maxScroll > 0.0 then scrollX / maxScroll else 0.0
            let thumbX = trackX + (trackWidth - thumbWidth) * (min 1.0 (max 0.0 scrollRatio))

            ops.Add(SetFillColor thumbColor)
            ops.Add(FillRect(thumbX + 2.0, trackY + 2.0, thumbWidth - 4.0, scrollbarWidth - 4.0))

    if imageMaskApplied then ops.Add(RestoreClip)
    if htmlClipPathApplied then ops.Add(RestoreClip)
    if clipRect.IsSome then ops.Add(RestoreClip)

    // Restore transforms (only if we applied them)
    if appliedTransforms then
        ops.Add(Restore)

    // Restore opacity (only if we applied it)
    if appliedOpacity then
        ops.Add(Restore)

    // Filter layers enclose the element's opacity and CSS transforms.
    if appliedFilters then
        ops.Add(RestoreLayer)
    if appliedBlendMode then
        ops.Add(RestoreLayer)

    // Restore the position:sticky translate (outermost, so restored last).
    if appliedSticky then
        ops.Add(Restore)
    if appliedFixed then
        ops.Add(Restore)
    if isFixed then fixedDepth <- fixedDepth - 1

    ops |> List.ofSeq

/// Paint a layout box at absolute canvas coordinates (public API).
/// Share document-wide SVG references across inline viewports.
let private paintBoxUsing (stacking: StackingPlan) (absX: float) (absY: float) (box: MLayoutBox) : DrawOp list =
    let prevPropagates = rootPropagatesBodyOverflow
    rootPropagatesBodyOverflow <-
        box.tag = "html"
        && (box.style.OverflowX |> Option.defaultValue Style.Visible) = Style.Visible
        && (box.style.OverflowY |> Option.defaultValue Style.Visible) = Style.Visible
    try
    stickyScrollCtx.Clear()
    stickyContainingBlockCtx.Clear()
    stickyScrollCtx.Push((viewportPaintContext.ScrollX, viewportPaintContext.ScrollY,
                          0.0, 0.0, viewportPaintContext.ViewportWidth, viewportPaintContext.ViewportHeight))
    fixedDepth <- 0
    deferredTopLayer.Clear()
    let ctx = { emptySvgCtx with UseScope = Some { Root = box; Parent = None; ById = None } }
    let ops = paintBoxWithContext (Some stacking) absX absY box None 0 None ctx
    if deferredTopLayer.Count = 0 then ops
    else
        // The top layer, bottom first: each element over its ::backdrop, which covers the
        // viewport (its position is fixed, its inset 0).
        let layered = ResizeArray<DrawOp>(ops)
        for (id, backdrop) in topLayer do
            match deferredTopLayer.TryGetValue id with
            | true, (x, y, child, parentTag, idx, svgCtx) ->
                match backdrop with
                | Some style ->
                    let opacity = style.Opacity |> Option.defaultValue 1.0
                    match style.BackgroundColor with
                    | Some color when color.A > 0uy && opacity > 0.0 ->
                        let v = viewportPaintContext
                        layered.Add(Save)
                        if opacity < 1.0 then layered.Add(SetOpacity opacity)
                        layered.Add(SetFillColor color)
                        if scrollIndependentLayers then
                            layered.Add(TranslateViewportFixed)
                            layered.Add(FillRect(0.0, 0.0, v.ViewportWidth, v.ViewportHeight))
                        else
                            layered.Add(FillRect(v.ScrollX, v.ScrollY, v.ViewportWidth, v.ViewportHeight))
                        layered.Add(Restore)
                    | _ -> ()
                | None -> ()
                fixedDepth <- 0
                layered.AddRange(paintBoxWithContext (Some stacking) x y child (Some parentTag) idx None svgCtx)
            | _ -> ()
        deferredTopLayer.Clear()
        List.ofSeq layered
    finally
        rootPropagatesBodyOverflow <- prevPropagates

let paintBox (absX: float) (absY: float) (box: MLayoutBox) : DrawOp list =
    paintBoxUsing (stackingPlan box) absX absY box

let paintWithStacking (stacking: StackingPlan) (box: MLayoutBox) : DrawOp list =
    paintBoxUsing stacking 0.0 0.0 box

/// Paint a layout box and its children
let paint (box: MLayoutBox) : DrawOp list =
    paintBox 0.0 0.0 box

// Set up the SVG image rendering implementation now that paintBoxWithContext is defined
do renderSvgImageImpl <- Some (fun source x y w h ->
    try
        match ResourceStore.parsedSvg source |> Option.bind (fun (root, sheet) -> svgImageBox root sheet w h) with
        | Some svgBox ->
            // Preserve intrinsic coordinates when painting an image into a different viewport.
            let attrs =
                if svgBox.attrs.ContainsKey "viewBox" then svgBox.attrs
                else
                    let ow = Svg.Geometry.length svgBox.attrs "width" w svgBox.style.FontSize 0.
                    let oh = Svg.Geometry.length svgBox.attrs "height" h svgBox.style.FontSize 0.
                    if ow > 0. && oh > 0. then Map.add "viewBox" (sprintf "0 0 %g %g" ow oh) svgBox.attrs
                    else svgBox.attrs
            let svgBox = { svgBox with width = w; height = h; attrs = attrs }
            let ops = paintBoxWithContext None 0.0 0.0 svgBox None 0 None emptySvgCtx
            [Save; Translate(x, y)] @ ops @ [Restore]
        | None -> []
    with
    | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
    | _ -> [])

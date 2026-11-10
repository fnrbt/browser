/// SVG rendering support - transforms, styles, coordinate systems
module Browser.Svg

// =============================================================================
// SVG Transform parser
// =============================================================================

type Transform =
    | Translate of float * float
    | Scale of float * float
    | Rotate of float * float * float  // angle, cx, cy
    | SkewX of float
    | SkewY of float
    | Matrix of float * float * float * float * float * float  // a b c d e f

module Transform =
    type private P = { Input: string; mutable Pos: int }

    let private eof p = p.Pos >= p.Input.Length
    let private peek p = if eof p then '\000' else p.Input.[p.Pos]
    let private advance p = p.Pos <- p.Pos + 1
    let private skip f p = while not (eof p) && f (peek p) do advance p

    let private isWs c = c = ' ' || c = '\t' || c = '\n' || c = '\r' || c = ','
    let private skipWs p = skip isWs p

    let private number p : float option =
        skipWs p
        if eof p then None
        else
            let start = p.Pos
            if peek p = '-' || peek p = '+' then advance p
            while not (eof p) && (peek p >= '0' && peek p <= '9') do advance p
            if not (eof p) && peek p = '.' then
                advance p
                while not (eof p) && (peek p >= '0' && peek p <= '9') do advance p
            if p.Pos = start then None
            else try Some (float (p.Input.Substring(start, p.Pos - start))) with _ -> None

    let private expect c p =
        skipWs p
        if peek p = c then advance p; true else false

    let private ident p =
        skipWs p
        let start = p.Pos
        while not (eof p) && System.Char.IsLetter (peek p) do advance p
        if p.Pos = start then None
        else Some (p.Input.Substring(start, p.Pos - start))

    let private parseOne p : Transform option =
        match ident p with
        | Some "translate" ->
            if not (expect '(' p) then None
            else
                match number p with
                | Some x ->
                    let y = number p |> Option.defaultValue 0.0
                    expect ')' p |> ignore
                    Some (Translate (x, y))
                | None -> None
        | Some "scale" ->
            if not (expect '(' p) then None
            else
                match number p with
                | Some x ->
                    let y = number p |> Option.defaultValue x
                    expect ')' p |> ignore
                    Some (Scale (x, y))
                | None -> None
        | Some "rotate" ->
            if not (expect '(' p) then None
            else
                match number p with
                | Some angle ->
                    let cx = number p |> Option.defaultValue 0.0
                    let cy = number p |> Option.defaultValue 0.0
                    expect ')' p |> ignore
                    Some (Rotate (angle, cx, cy))
                | None -> None
        | Some "skewX" ->
            if not (expect '(' p) then None
            else
                match number p with
                | Some a -> expect ')' p |> ignore; Some (SkewX a)
                | None -> None
        | Some "skewY" ->
            if not (expect '(' p) then None
            else
                match number p with
                | Some a -> expect ')' p |> ignore; Some (SkewY a)
                | None -> None
        | Some "matrix" ->
            if not (expect '(' p) then None
            else
                match number p, number p, number p, number p, number p, number p with
                | Some a, Some b, Some c, Some d, Some e, Some f ->
                    expect ')' p |> ignore
                    Some (Matrix (a, b, c, d, e, f))
                | _ -> None
        | _ -> None

    /// Parse SVG transform attribute
    let parse (s: string) : Transform list =
        let p = { Input = s; Pos = 0 }
        let result = ResizeArray<Transform>()
        while not (eof p) do
            skipWs p
            match parseOne p with
            | Some t -> result.Add t
            | None -> if not (eof p) then advance p
        List.ofSeq result

    /// Convert a single transform to a 2x3 affine matrix (a,b,c,d,e,f)
    let private toMatrix (t: Transform) : (float * float * float * float * float * float) =
        match t with
        | Translate (tx, ty) -> (1.0, 0.0, 0.0, 1.0, tx, ty)
        | Scale (sx, sy) -> (sx, 0.0, 0.0, sy, 0.0, 0.0)
        | Rotate (angle, cx, cy) ->
            let r = angle * System.Math.PI / 180.0
            let cs = cos r
            let sn = sin r
            (cs, sn, -sn, cs, cx - cs * cx + sn * cy, cy - sn * cx - cs * cy)
        | SkewX a -> (1.0, 0.0, tan (a * System.Math.PI / 180.0), 1.0, 0.0, 0.0)
        | SkewY a -> (1.0, tan (a * System.Math.PI / 180.0), 0.0, 1.0, 0.0, 0.0)
        | Matrix (a, b, c, d, e, f) -> (a, b, c, d, e, f)

    /// Multiply two affine matrices
    let private mulMatrix (a1, b1, c1, d1, e1, f1) (a2, b2, c2, d2, e2, f2) =
        (a1*a2 + c1*b2, b1*a2 + d1*b2,
         a1*c2 + c1*d2, b1*c2 + d1*d2,
         a1*e2 + c1*f2 + e1, b1*e2 + d1*f2 + f1)

    /// Compose a list of transforms into a single affine matrix
    let composeMatrix (transforms: Transform list) : (float * float * float * float * float * float) =
        transforms |> List.fold (fun acc t -> mulMatrix acc (toMatrix t)) (1.0, 0.0, 0.0, 1.0, 0.0, 0.0)

    /// Apply an affine matrix to a point
    let applyMatrix (a, b, c, d, e, f) (x, y) =
        (a * x + c * y + e, b * x + d * y + f)

    /// Convert transform to DrawOp commands
    let toDrawOps (t: Transform) : Browser.DrawOp.DrawOp list =
        match t with
        | Translate (x, y) -> [Browser.DrawOp.DrawOp.Translate (x, y)]
        | Scale (x, y) -> [Browser.DrawOp.DrawOp.Scale (x, y)]
        | Rotate (angle, 0.0, 0.0) -> [Browser.DrawOp.DrawOp.Rotate angle]
        | Rotate (angle, cx, cy) ->
            [Browser.DrawOp.DrawOp.Translate (cx, cy); Browser.DrawOp.DrawOp.Rotate angle; Browser.DrawOp.DrawOp.Translate (-cx, -cy)]
        | SkewX a -> [Browser.DrawOp.DrawOp.Skew (tan (a * System.Math.PI / 180.0), 0.0)]
        | SkewY a -> [Browser.DrawOp.DrawOp.Skew (0.0, tan (a * System.Math.PI / 180.0))]
        | Matrix (a, b, c, d, e, f) -> [Browser.DrawOp.DrawOp.ConcatMatrix (a, b, c, d, e, f)]

// =============================================================================
// SVG Style parsing
// =============================================================================

module Style =
    open Browser.DrawOp

    /// Parse SVG presentation attributes into fill/stroke info
    type SvgStyle = {
        Fill: Color option
        FillOpacity: float
        Stroke: Color option
        StrokeWidth: float
        StrokeOpacity: float
        StrokeLinecap: string option    // butt, round, square
        StrokeLinejoin: string option   // miter, round, bevel
        StrokeDasharray: float list option
        Opacity: float
    }

    let defaults = {
        Fill = Some Color.black
        FillOpacity = 1.0
        Stroke = None
        StrokeWidth = 1.0
        StrokeOpacity = 1.0
        StrokeLinecap = None
        StrokeLinejoin = None
        StrokeDasharray = None
        Opacity = 1.0
    }

    /// Parse color (reuse from Paint module or inline)
    let parseColor (s: string) : Color option =
        let s = s.Trim().ToLowerInvariant()
        match s with
        | "none" | "transparent" -> None
        | "black" -> Some (Color.rgb 0uy 0uy 0uy)
        | "white" -> Some (Color.rgb 255uy 255uy 255uy)
        | "red" -> Some (Color.rgb 255uy 0uy 0uy)
        | "green" -> Some (Color.rgb 0uy 128uy 0uy)
        | "blue" -> Some (Color.rgb 0uy 0uy 255uy)
        | "yellow" -> Some (Color.rgb 255uy 255uy 0uy)
        | "cyan" | "aqua" -> Some (Color.rgb 0uy 255uy 255uy)
        | "magenta" | "fuchsia" -> Some (Color.rgb 255uy 0uy 255uy)
        | "gray" | "grey" -> Some (Color.rgb 128uy 128uy 128uy)
        | "orange" -> Some (Color.rgb 255uy 165uy 0uy)
        | "purple" -> Some (Color.rgb 128uy 0uy 128uy)
        | "lime" -> Some (Color.rgb 0uy 255uy 0uy)
        | "navy" -> Some (Color.rgb 0uy 0uy 128uy)
        | "teal" -> Some (Color.rgb 0uy 128uy 128uy)
        | "maroon" -> Some (Color.rgb 128uy 0uy 0uy)
        | "olive" -> Some (Color.rgb 128uy 128uy 0uy)
        | "silver" -> Some (Color.rgb 192uy 192uy 192uy)
        | "currentColor" -> Some Color.black  // Would need context
        | _ when s.StartsWith("#") ->
            let hex = s.Substring(1)
            try
                if hex.Length = 3 then
                    let r = System.Convert.ToByte(hex.Substring(0, 1) + hex.Substring(0, 1), 16)
                    let g = System.Convert.ToByte(hex.Substring(1, 1) + hex.Substring(1, 1), 16)
                    let b = System.Convert.ToByte(hex.Substring(2, 1) + hex.Substring(2, 1), 16)
                    Some (Color.rgb r g b)
                elif hex.Length = 6 then
                    let r = System.Convert.ToByte(hex.Substring(0, 2), 16)
                    let g = System.Convert.ToByte(hex.Substring(2, 2), 16)
                    let b = System.Convert.ToByte(hex.Substring(4, 2), 16)
                    Some (Color.rgb r g b)
                else None
            with
            | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
            | _ -> None
        | _ when s.StartsWith("rgb(") ->
            let inner = s.Substring(4, s.Length - 5)
            let parts = inner.Split(',') |> Array.map (fun p -> p.Trim())
            if parts.Length = 3 then
                try
                    let r = byte (int parts.[0])
                    let g = byte (int parts.[1])
                    let b = byte (int parts.[2])
                    Some (Color.rgb r g b)
                with
                | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
                | _ -> None
            else None
        | _ -> None

    /// Parse style from attributes map
    let fromAttrs (attrs: Map<string, string>) : SvgStyle =
        let get key = attrs.TryFind key
        let getFloat key def = get key |> Option.bind (fun s -> try Some (float s) with _ -> None) |> Option.defaultValue def

        {
            Fill = get "fill" |> Option.bind parseColor |> Option.orElse (Some Color.black)
            FillOpacity = getFloat "fill-opacity" 1.0
            Stroke = get "stroke" |> Option.bind parseColor
            StrokeWidth = getFloat "stroke-width" 1.0
            StrokeOpacity = getFloat "stroke-opacity" 1.0
            StrokeLinecap = get "stroke-linecap"
            StrokeLinejoin = get "stroke-linejoin"
            StrokeDasharray = get "stroke-dasharray" |> Option.map (fun s ->
                s.Split([|' '; ','|], System.StringSplitOptions.RemoveEmptyEntries)
                |> Array.choose (fun n -> try Some (float n) with _ -> None)
                |> List.ofArray)
            Opacity = getFloat "opacity" 1.0
        }

// =============================================================================
// SVG Gradients
// =============================================================================

type GradientUnits = UserSpaceOnUse | ObjectBoundingBox

type GradientStop = { Offset: float; Color: Browser.DrawOp.Color; Opacity: float }

type SvgGradient =
    | LinearGradient of x1: float * y1: float * x2: float * y2: float * stops: GradientStop list * units: GradientUnits
    | RadialGradient of cx: float * cy: float * r: float * fx: float * fy: float * stops: GradientStop list * units: GradientUnits

/// ClipPath definition (stores path data to clip with)
type SvgClipPath = {
    Paths: string list  // SVG path d attributes
}

/// SVG definitions (gradients, clipPaths, etc.) - forward declaration placeholder
/// Markers are defined after ViewBox is available

module Gradient =
    open Browser.DrawOp

    /// Parse color for gradient stops
    let private parseStopColor (s: string) : Color =
        let s = s.Trim().ToLowerInvariant()
        match s with
        | "black" -> Color.rgb 0uy 0uy 0uy
        | "white" -> Color.rgb 255uy 255uy 255uy
        | "red" -> Color.rgb 255uy 0uy 0uy
        | "green" -> Color.rgb 0uy 128uy 0uy
        | "blue" -> Color.rgb 0uy 0uy 255uy
        | "yellow" -> Color.rgb 255uy 255uy 0uy
        | "orange" -> Color.rgb 255uy 165uy 0uy
        | "purple" -> Color.rgb 128uy 0uy 128uy
        | "gray" | "grey" -> Color.rgb 128uy 128uy 128uy
        | _ when s.StartsWith("#") ->
            let hex = s.Substring(1)
            try
                if hex.Length = 3 then
                    let r = System.Convert.ToByte(hex.Substring(0, 1) + hex.Substring(0, 1), 16)
                    let g = System.Convert.ToByte(hex.Substring(1, 1) + hex.Substring(1, 1), 16)
                    let b = System.Convert.ToByte(hex.Substring(2, 1) + hex.Substring(2, 1), 16)
                    Color.rgb r g b
                elif hex.Length = 6 then
                    let r = System.Convert.ToByte(hex.Substring(0, 2), 16)
                    let g = System.Convert.ToByte(hex.Substring(2, 2), 16)
                    let b = System.Convert.ToByte(hex.Substring(4, 2), 16)
                    Color.rgb r g b
                else Color.black
            with
            | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
            | _ -> Color.black
        | _ when s.StartsWith("rgb(") ->
            let inner = s.Substring(4, s.Length - 5)
            let parts = inner.Split(',') |> Array.map (fun p -> p.Trim())
            if parts.Length = 3 then
                try Color.rgb (byte (int parts.[0])) (byte (int parts.[1])) (byte (int parts.[2]))
                with
                | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
                | _ -> Color.black
            else Color.black
        | _ -> Color.black

    /// Parse offset percentage (0-1)
    let private parseOffset (s: string) : float =
        let s = s.Trim()
        if s.EndsWith("%") then
            try float (s.TrimEnd('%')) / 100.0 with _ -> 0.0
        else
            try float s with _ -> 0.0

    /// Parse gradient units
    let private parseUnits (s: string option) : GradientUnits =
        match s with
        | Some "userSpaceOnUse" -> UserSpaceOnUse
        | _ -> ObjectBoundingBox

    /// Get a stop attribute, checking both direct attribute and style attribute
    let private getStopAttr (attrs: Map<string, string>) (name: string) : string option =
        match attrs.TryFind name with
        | Some v -> Some v
        | None ->
            match attrs.TryFind "style" with
            | Some style ->
                style.Split(';')
                |> Array.tryPick (fun part ->
                    let part = part.Trim()
                    match part.IndexOf(':') with
                    | -1 -> None
                    | i ->
                        let key = part.Substring(0, i).Trim()
                        if key = name then Some (part.Substring(i + 1).Trim())
                        else None)
            | None -> None

    /// Parse stop elements into gradient stops
    let private parseStops (childStops: (Map<string, string>) list) : GradientStop list =
        childStops |> List.map (fun stopAttrs ->
            let offset = stopAttrs.TryFind "offset" |> Option.map parseOffset |> Option.defaultValue 0.0
            let stopColor = getStopAttr stopAttrs "stop-color" |> Option.map parseStopColor |> Option.defaultValue Color.black
            let opacity = getStopAttr stopAttrs "stop-opacity" |> Option.bind (fun s -> try Some (float s) with _ -> None) |> Option.defaultValue 1.0
            { Offset = offset; Color = stopColor; Opacity = opacity }
        )

    /// Parse a linearGradient element
    let parseLinear (attrs: Map<string, string>) (childStops: (Map<string, string>) list) : SvgGradient =
        let getF key def = attrs.TryFind key |> Option.bind (fun s -> try Some (float s) with _ -> None) |> Option.defaultValue def
        let getP key def =
            match attrs.TryFind key with
            | Some s when s.EndsWith("%") -> try float (s.TrimEnd('%')) / 100.0 with _ -> def
            | Some s -> try float s with _ -> def
            | None -> def
        let x1 = getP "x1" 0.0
        let y1 = getP "y1" 0.0
        let x2 = getP "x2" 1.0
        let y2 = getP "y2" 0.0
        // Apply gradientTransform to endpoints
        let (x1, y1, x2, y2) =
            match attrs.TryFind "gradientTransform" with
            | Some gt ->
                let m = Transform.composeMatrix (Transform.parse gt)
                let (tx1, ty1) = Transform.applyMatrix m (x1, y1)
                let (tx2, ty2) = Transform.applyMatrix m (x2, y2)
                (tx1, ty1, tx2, ty2)
            | None -> (x1, y1, x2, y2)
        let units = parseUnits (attrs.TryFind "gradientUnits")
        let stops = parseStops childStops
        LinearGradient (x1, y1, x2, y2, stops, units)

    /// Parse a radialGradient element
    let parseRadial (attrs: Map<string, string>) (childStops: (Map<string, string>) list) : SvgGradient =
        let getP key def =
            match attrs.TryFind key with
            | Some s when s.EndsWith("%") -> try float (s.TrimEnd('%')) / 100.0 with _ -> def
            | Some s -> try float s with _ -> def
            | None -> def
        let cx = getP "cx" 0.5
        let cy = getP "cy" 0.5
        let r = getP "r" 0.5
        let fx = getP "fx" cx
        let fy = getP "fy" cy
        // Apply gradientTransform to center/focus points and radius
        let (cx, cy, r, fx, fy) =
            match attrs.TryFind "gradientTransform" with
            | Some gt ->
                let m = Transform.composeMatrix (Transform.parse gt)
                let (tcx, tcy) = Transform.applyMatrix m (cx, cy)
                let (tfx, tfy) = Transform.applyMatrix m (fx, fy)
                // Scale radius by the average scale factor
                let (a, b, c, d, _, _) = m
                let scale = sqrt ((a*a + b*b + c*c + d*d) / 2.0)
                (tcx, tcy, r * scale, tfx, tfy)
            | None -> (cx, cy, r, fx, fy)
        let units = parseUnits (attrs.TryFind "gradientUnits")
        let stops = parseStops childStops
        RadialGradient (cx, cy, r, fx, fy, stops, units)

    /// Extract url(#id) reference
    let parseUrlRef (s: string) : string option =
        let s = s.Trim()
        if s.StartsWith("url(#") && s.EndsWith(")") then
            Some (s.Substring(5, s.Length - 6))
        else None

// =============================================================================
// ViewBox parsing
// =============================================================================

type ViewBox = { MinX: float; MinY: float; Width: float; Height: float }

let parseViewBox (s: string) : ViewBox option =
    let parts =
        s.Split([|' '; ','|], System.StringSplitOptions.RemoveEmptyEntries)
        |> Array.choose (fun n -> try Some (float n) with _ -> None)
    if parts.Length = 4 then
        Some { MinX = parts.[0]; MinY = parts.[1]; Width = parts.[2]; Height = parts.[3] }
    else None

/// Calculate transform to map viewBox to viewport
let viewBoxTransform (viewBox: ViewBox) (width: float) (height: float) (preserveAspectRatio: string option) : Transform list =
    let par = preserveAspectRatio |> Option.defaultValue "xMidYMid meet"
    let parts = par.Split(' ')
    let align = if parts.Length > 0 then parts.[0] else "xMidYMid"
    let meetOrSlice = if parts.Length > 1 then parts.[1] else "meet"

    if align = "none" then
        // Stretch to fit
        let sx = width / viewBox.Width
        let sy = height / viewBox.Height
        [Translate (-viewBox.MinX, -viewBox.MinY); Scale (sx, sy)]
    else
        // Uniform scaling
        let sx = width / viewBox.Width
        let sy = height / viewBox.Height
        let scale = if meetOrSlice = "slice" then max sx sy else min sx sy

        let scaledW = viewBox.Width * scale
        let scaledH = viewBox.Height * scale

        // Alignment
        let tx =
            if align.Contains("xMin") then 0.0
            elif align.Contains("xMax") then width - scaledW
            else (width - scaledW) / 2.0  // xMid

        let ty =
            if align.Contains("YMin") then 0.0
            elif align.Contains("YMax") then height - scaledH
            else (height - scaledH) / 2.0  // YMid

        // Emission order: most-recently-emitted is applied first to points.
        // Desired point transform: T(-minX,-minY) → S(scale) → T(tx,ty)
        // So emit in reverse: T(tx,ty) first, S(scale) second, T(-minX,-minY) last.
        [Translate (tx, ty); Scale (scale, scale); Translate (-viewBox.MinX, -viewBox.MinY)]

// =============================================================================
// SVG Marker
// =============================================================================

/// SVG Filter primitive types
type SvgFilterPrimitive =
    | FeGaussianBlur of stdDeviation: float
    | FeColorMatrix of matrixType: string * values: float list
    | FeOffset of dx: float * dy: float
    | FeFlood of floodColor: string * floodOpacity: float
    | FeBlend of mode: string
    | FeMerge
    | FeComposite of operator: string

/// SVG Filter definition
type SvgFilter = {
    X: float
    Y: float
    Width: float
    Height: float
    FilterUnits: string
    Primitives: (string * SvgFilterPrimitive) list  // (result name, primitive)
}

/// Mask definition
type SvgMask = {
    X: float
    Y: float
    Width: float
    Height: float
    MaskUnits: string  // "userSpaceOnUse" or "objectBoundingBox"
    MaskContentUnits: string  // "userSpaceOnUse" or "objectBoundingBox"
}

/// Pattern definition
type SvgPattern = {
    ViewBox: ViewBox option
    X: float
    Y: float
    Width: float
    Height: float
    PatternUnits: string  // "userSpaceOnUse" or "objectBoundingBox"
    PatternContentUnits: string  // "userSpaceOnUse" or "objectBoundingBox"
}

/// Marker definition
type SvgMarker = {
    ViewBox: ViewBox option
    RefX: float
    RefY: float
    MarkerWidth: float
    MarkerHeight: float
    Orient: string  // "auto", "auto-start-reverse", or angle
    MarkerUnits: string  // "strokeWidth" or "userSpaceOnUse"
}

/// SVG definitions (gradients, clipPaths, etc.)
type SvgDefs = {
    Gradients: Map<string, SvgGradient>
    ClipPaths: Map<string, SvgClipPath>
    Stylesheets: string list
    Markers: Map<string, SvgMarker>
    Patterns: Map<string, SvgPattern>
    Masks: Map<string, SvgMask>
    Filters: Map<string, SvgFilter>
}

module SvgDefs =
    let empty = { Gradients = Map.empty; ClipPaths = Map.empty; Stylesheets = []; Markers = Map.empty; Patterns = Map.empty; Masks = Map.empty; Filters = Map.empty }

module Filter =
    /// Parse a filter primitive from attributes and tag
    let parsePrimitive (tag: string) (attrs: Map<string, string>) : SvgFilterPrimitive option =
        let getF key def = attrs.TryFind key |> Option.bind (fun s -> try Some (float s) with _ -> None) |> Option.defaultValue def
        match tag with
        | "feGaussianBlur" ->
            let stdDev = getF "stdDeviation" 0.0
            Some (FeGaussianBlur stdDev)
        | "feOffset" ->
            let dx = getF "dx" 0.0
            let dy = getF "dy" 0.0
            Some (FeOffset (dx, dy))
        | "feFlood" ->
            let color = attrs.TryFind "flood-color" |> Option.defaultValue "black"
            let opacity = getF "flood-opacity" 1.0
            Some (FeFlood (color, opacity))
        | "feBlend" ->
            let mode = attrs.TryFind "mode" |> Option.defaultValue "normal"
            Some (FeBlend mode)
        | "feComposite" ->
            let op = attrs.TryFind "operator" |> Option.defaultValue "over"
            Some (FeComposite op)
        | "feMerge" -> Some FeMerge
        | "feColorMatrix" ->
            let matrixType = attrs.TryFind "type" |> Option.defaultValue "matrix"
            let values =
                attrs.TryFind "values"
                |> Option.map (fun s ->
                    s.Split([|' '; ','|], System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.choose (fun v -> try Some (float v) with _ -> None)
                    |> List.ofArray)
                |> Option.defaultValue []
            Some (FeColorMatrix (matrixType, values))
        | _ -> None

    /// Parse a filter element
    let parse (attrs: Map<string, string>) (children: (string * Map<string, string>) list) : SvgFilter =
        let getF key def = attrs.TryFind key |> Option.bind (fun s -> try Some (float s) with _ -> None) |> Option.defaultValue def
        let primitives =
            children
            |> List.choose (fun (tag, childAttrs) ->
                parsePrimitive tag childAttrs
                |> Option.map (fun p ->
                    let result = childAttrs.TryFind "result" |> Option.defaultValue ""
                    (result, p)))
        {
            X = getF "x" -0.1
            Y = getF "y" -0.1
            Width = getF "width" 1.2
            Height = getF "height" 1.2
            FilterUnits = attrs.TryFind "filterUnits" |> Option.defaultValue "objectBoundingBox"
            Primitives = primitives
        }

module Mask =
    /// Parse a mask element
    let parse (attrs: Map<string, string>) : SvgMask =
        let getF key def = attrs.TryFind key |> Option.bind (fun s -> try Some (float s) with _ -> None) |> Option.defaultValue def
        {
            X = getF "x" -0.1
            Y = getF "y" -0.1
            Width = getF "width" 1.2
            Height = getF "height" 1.2
            MaskUnits = attrs.TryFind "maskUnits" |> Option.defaultValue "objectBoundingBox"
            MaskContentUnits = attrs.TryFind "maskContentUnits" |> Option.defaultValue "userSpaceOnUse"
        }

module Pattern =
    /// Parse a pattern element
    let parse (attrs: Map<string, string>) : SvgPattern =
        let getF key def = attrs.TryFind key |> Option.bind (fun s -> try Some (float s) with _ -> None) |> Option.defaultValue def
        let viewBox = attrs.TryFind "viewBox" |> Option.bind parseViewBox
        {
            ViewBox = viewBox
            X = getF "x" 0.0
            Y = getF "y" 0.0
            Width = getF "width" 0.0
            Height = getF "height" 0.0
            PatternUnits = attrs.TryFind "patternUnits" |> Option.defaultValue "objectBoundingBox"
            PatternContentUnits = attrs.TryFind "patternContentUnits" |> Option.defaultValue "userSpaceOnUse"
        }

module Marker =
    /// Parse a marker element
    let parse (attrs: Map<string, string>) : SvgMarker =
        let getF key def = attrs.TryFind key |> Option.bind (fun s -> try Some (float s) with _ -> None) |> Option.defaultValue def
        let viewBox = attrs.TryFind "viewBox" |> Option.bind parseViewBox
        {
            ViewBox = viewBox
            RefX = getF "refX" 0.0
            RefY = getF "refY" 0.0
            MarkerWidth = getF "markerWidth" 3.0
            MarkerHeight = getF "markerHeight" 3.0
            Orient = attrs.TryFind "orient" |> Option.defaultValue "auto"
            MarkerUnits = attrs.TryFind "markerUnits" |> Option.defaultValue "strokeWidth"
        }

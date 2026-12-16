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
    let mulMatrix (a1, b1, c1, d1, e1, f1) (a2, b2, c2, d2, e2, f2) =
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
        if s.StartsWith("url(", System.StringComparison.OrdinalIgnoreCase) && s.EndsWith(")") then
            // CSS tokenization quotes the URL; presentation attributes can be unquoted.
            let arg = s.Substring(4, s.Length - 5).Trim()
            let n = arg.Length
            if n > 1 && arg.[0] = '#' then Some (arg.Substring(1))
            elif n > 3 && (arg.[0] = '"' || arg.[0] = '\'') && arg.[1] = '#' && arg.[n-1] = arg.[0] then
                Some (arg.Substring(2, n - 3))
            else None
        else None

// =============================================================================
// ViewBox parsing
// =============================================================================

type ViewBox = { MinX: float; MinY: float; Width: float; Height: float }

let parseViewBox (s: string) : ViewBox option =
    let parts =
        s.Split([|' '; ','; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
        |> Array.choose (fun n -> try Some (float n) with _ -> None)
    if parts.Length = 4 then
        Some { MinX = parts.[0]; MinY = parts.[1]; Width = parts.[2]; Height = parts.[3] }
    else None

/// Calculate transform to map viewBox to viewport
let viewBoxTransform (viewBox: ViewBox) (width: float) (height: float) (preserveAspectRatio: string option) : Transform list =
    let par = preserveAspectRatio |> Option.defaultValue "xMidYMid meet"
    let parts = par.Split([|' '; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
    let align = if parts.Length > 0 then parts.[0] else "xMidYMid"
    let meetOrSlice = if parts.Length > 1 then parts.[1] else "meet"

    if align = "none" then
        // Stretch to fit
        let sx = width / viewBox.Width
        let sy = height / viewBox.Height
        [Scale (sx, sy); Translate (-viewBox.MinX, -viewBox.MinY)]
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

/// Geometry in SVG user units. The layout boxes of descendants do not establish
/// coordinate systems; only a viewport or a graphics element's transform does.
module Geometry =
    type Affine = float * float * float * float * float * float
    let translation (x: float) (y: float) : Affine = 1., 0., 0., 1., x, y
    let identity = translation 0. 0.
    let invertPoint (a,b,c,d,e,f) (x,y) =
        let det = a*d - b*c
        if det = 0. then None else Some ((d*(x-e) - c*(y-f))/det, (a*(y-f) - b*(x-e))/det)

    let scalar (s: string) (basis: float) (fontSize: float) fallback =
        let text = s.Trim()
        let number, factor =
            if text.EndsWith("%") then text.Substring(0,text.Length-1), basis / 100.
            elif text.EndsWith("px") then text.Substring(0,text.Length-2), 1.
            elif text.EndsWith("em") then text.Substring(0,text.Length-2), fontSize
            else text, 1.
        match System.Double.TryParse number with
        | true, n when n >= -System.Double.MaxValue && n <= System.Double.MaxValue -> n * factor
        | _ -> fallback

    let length (attrs: Map<string,string>) name basis fontSize fallback =
        match attrs.TryFind name with Some s -> scalar s basis fontSize fallback | None -> fallback

    let viewport (attrs: Map<string,string>) width height =
        match attrs.TryFind "viewBox" |> Option.bind parseViewBox with
        | Some vb when vb.Width > 0. && vb.Height > 0. ->
            let ts = viewBoxTransform vb width height (attrs.TryFind "preserveAspectRatio")
            ts, vb.Width, vb.Height
        | Some vb when vb.Width = 0. || vb.Height = 0. -> [Scale (0.,0.)], 0., 0.
        | _ -> [], width, height

    let points (s: string) =
        let nums = s.Split([|' '; ','; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
        let mutable i = 0
        let mutable result = []
        while i + 1 < nums.Length do
            match System.Double.TryParse nums.[i], System.Double.TryParse nums.[i+1] with
            | (true,x),(true,y) -> result <- (x,y) :: result; i <- i + 2
            | _ -> i <- nums.Length
        List.rev result

    type Contour = { Points: (float * float) array; Closed: bool }
    type Shape =
        | Rectangle of x: float * y: float * width: float * height: float * rx: float * ry: float
        | Oval of cx: float * cy: float * rx: float * ry: float
        | Path of Contour list * (float * float * float * float)

    let bounds = function
        | Rectangle (x,y,w,h,_,_) -> x,y,w,h
        | Oval (cx,cy,rx,ry) -> cx-rx,cy-ry,2.*rx,2.*ry
        | Path (_,bbox) -> bbox

    // Subdivide curves to a fraction of a viewport pixel for winding and
    // stroke tests. Compute the object box at derivative roots, not from the
    // tessellation (a curve extrema need not be a polygon vertex).
    let private pathShape tolerance commands =
        let mutable left, top = infinity, infinity
        let mutable right, bottom = -infinity, -infinity
        let extend (x,y) =
            left <- min left x; right <- max right x
            top <- min top y; bottom <- max bottom y
        let mutable contours = []
        let mutable x, y = 0., 0.
        for sub in SvgPath.toRenderCommands commands do
            let pts = ResizeArray<float * float>()
            let add (px,py) = pts.Add((px,py)); extend (px,py)
            let curve maxSecondDerivative sample =
                // Linear interpolation error <= max |f''| / (8*n*n).
                let count = int (max 1. (min 4096. (ceil (sqrt (maxSecondDerivative / (8. * tolerance))))))
                for i in 1 .. count do add (sample (float i / float count))
            let root sample t = if t > 0. && t < 1. then extend (sample t)
            let extrema sample a b c =
                if a = 0. then
                    if b <> 0. then root sample (-c / b)
                else
                    let disc = b*b - 4.*a*c
                    if disc >= 0. then
                        root sample ((-b + sqrt disc)/(2.*a))
                        root sample ((-b - sqrt disc)/(2.*a))
            for cmd,args in sub.Commands do
                if pts.Count = 0 && cmd <> "M" then add (x,y)
                match cmd,args with
                | "M",[px;py] -> pts.Add((px,py)); x <- px; y <- py
                | "L",[px;py] -> add (px,py); x <- px; y <- py
                | "Q",[cx;cy;px;py] ->
                    let ax,ay = x-2.*cx+px, y-2.*cy+py
                    let bx,by = 2.*(cx-x), 2.*(cy-y)
                    let sample t = (ax*t+bx)*t+x, (ay*t+by)*t+y
                    extrema sample 0. (2.*ax) bx; extrema sample 0. (2.*ay) by
                    curve (2.*(abs ax + abs ay)) sample
                    x <- px; y <- py
                | "C",[x1;y1;x2;y2;px;py] ->
                    let ax,ay = px-x+3.*(x1-x2), py-y+3.*(y1-y2)
                    let bx,by = 3.*(x-2.*x1+x2), 3.*(y-2.*y1+y2)
                    let cx,cy = 3.*(x1-x), 3.*(y1-y)
                    let sample t = ((ax*t+bx)*t+cx)*t+x, ((ay*t+by)*t+cy)*t+y
                    extrema sample (3.*ax) (2.*bx) cx; extrema sample (3.*ay) (2.*by) cy
                    curve (max (abs (6.*ax+2.*bx) + abs (6.*ay+2.*by)) (2.*(abs bx + abs by))) sample
                    x <- px; y <- py
                | "A",[radiusX;radiusY;degrees;large;sweep;px;py] ->
                    if radiusX = 0. || radiusY = 0. then add (px,py)
                    elif px <> x || py <> y then
                        let arc = SvgPath.arcCenter x y px py radiusX radiusY degrees (large <> 0.) (sweep <> 0.)
                        let rx, ry = arc.Rx, arc.Ry
                        let cx, cy = arc.X, arc.Y
                        let a, delta = arc.Start, arc.Sweep
                        let c, s = cos arc.Rotation, sin arc.Rotation
                        let tau = 2. * System.Math.PI
                        let point t = cx+c*rx*cos t-s*ry*sin t, cy+s*rx*cos t+c*ry*sin t
                        let extreme angle =
                            let dist = if delta > 0. then angle-a else a-angle
                            let dist = (dist % tau + tau) % tau
                            if dist < abs delta then extend (point angle)
                        let ex,ey = atan2 (-s*ry) (c*rx), atan2 (c*ry) (s*rx)
                        extreme ex; extreme (ex+System.Math.PI); extreme ey; extreme (ey+System.Math.PI)
                        curve (delta*delta*max rx ry) (fun t -> if t = 1. then px,py else point (a+t*delta))
                    x <- px; y <- py
                | "Z",_ when pts.Count > 0 -> let sx,sy = pts.[0] in x <- sx; y <- sy
                | _ -> ()
            if pts.Count > 1 then
                extend pts.[0]
                contours <- { Points = pts.ToArray(); Closed = sub.Closed } :: contours
        if contours.IsEmpty then None else Some (Path (contours,(left,top,right-left,bottom-top)))

    let pathDataShape tolerance data = pathShape tolerance (SvgPath.parse data)

    let shape tag (attrs: Map<string,string>) width height fontSize tolerance =
        let x name = length attrs name width fontSize 0.
        let y name = length attrs name height fontSize 0.
        let oval rx ry = if rx > 0. && ry > 0. then Some (Oval (x "cx",y "cy",rx,ry)) else None
        let polygon closed (pts: (float * float) list) =
            match pts with
            | [] -> None
            | first :: tail ->
                let mutable l,t = first
                let mutable r,b = first
                for px,py in tail do
                    l <- min l px; r <- max r px; t <- min t py; b <- max b py
                Some (Path ([{Points = Array.ofList pts; Closed = closed}], (l,t,r-l,b-t)))
        match tag with
        | "circle" -> let r = length attrs "r" (sqrt ((width*width+height*height)/2.)) fontSize 0. in oval r r
        | "ellipse" -> oval (length attrs "rx" width fontSize (y "ry")) (length attrs "ry" height fontSize (x "rx"))
        | "rect" ->
            let w,h = x "width",y "height"
            if w <= 0. || h <= 0. then None else
            let rx = max 0. (min (0.5*w) (length attrs "rx" width fontSize (y "ry")))
            let ry = max 0. (min (0.5*h) (length attrs "ry" height fontSize (x "rx")))
            Some (Rectangle (x "x",y "y",w,h,rx,ry))
        | "line" -> polygon false [(x "x1", y "y1");(x "x2", y "y2")]
        | "polygon" | "polyline" -> attrs.TryFind "points" |> Option.bind (points >> polygon (tag = "polygon"))
        | "path" -> attrs.TryFind "d" |> Option.bind (pathDataShape tolerance)
        | _ -> None

    type Dashes = { Lengths: float array; Period: float; Offset: float }

    let dashPattern (text: string) basis fontSize offset =
        if text = "none" then None else
        let parts = text.Split([|' '; ','; '\t'; '\r'; '\n'|], System.StringSplitOptions.RemoveEmptyEntries)
        let nums = parts |> Array.map (fun s -> scalar s basis fontSize -1.)
        let period = Array.sum nums
        if period <= 0. || Array.exists (fun n -> n < 0.) nums then None else
        if nums.Length % 2 = 0 then Some { Lengths = nums; Period = period; Offset = offset }
        else Some { Lengths = Array.append nums nums; Period = period*2.; Offset = offset }

    let private dashAt pattern at =
        let mutable phase = (at + pattern.Offset) % pattern.Period
        if phase < 0. then phase <- phase + pattern.Period
        let mutable i = 0
        while i+1 < pattern.Lengths.Length && phase >= pattern.Lengths.[i] do
            phase <- phase - pattern.Lengths.[i]
            i <- i + 1
        i % 2 = 0, phase, pattern.Lengths.[i]-phase

    /// Only dashed primitives need a centerline in path order. Ordinary
    /// circles, ellipses and rectangles keep their analytic hit tests.
    let strokeOutline tolerance shape =
        match shape with
        | Path _ -> shape
        | _ ->
            let pts = ResizeArray<float * float>()
            let quadrant cx cy rx ry quarter =
                let n = int (max 1. (min 1024. (ceil (sqrt (max rx ry / (8.*tolerance)) * System.Math.PI/2.))))
                for i in 0 .. n do
                    let a = (quarter + float i/float n) * System.Math.PI/2.
                    pts.Add((cx + rx*cos a,cy + ry*sin a))
            match shape with
            | Oval (cx,cy,rx,ry) ->
                for q in 0 .. 3 do quadrant cx cy rx ry (float q)
            | Rectangle (x,y,w,h,rx,ry) when rx > 0. && ry > 0. ->
                pts.Add((x+rx,y))
                quadrant (x+w-rx) (y+ry) rx ry -1.
                quadrant (x+w-rx) (y+h-ry) rx ry 0.
                quadrant (x+rx) (y+h-ry) rx ry 1.
                quadrant (x+rx) (y+ry) rx ry 2.
            | Rectangle (x,y,w,h,_,_) ->
                pts.Add((x,y)); pts.Add((x+w,y)); pts.Add((x+w,y+h)); pts.Add((x,y+h))
            | _ -> ()
            Path ([{Points = pts.ToArray(); Closed = true}],bounds shape)

    // Distance to the nearest point on the ellipse (reflect into the first
    // quadrant). Bisect the Lagrange multiplier; the minor-axis singularity
    // for a point on the major axis has a separate closed form.
    let private ellipseDistance x y rx ry =
        let a,b,u,v = if rx >= ry then rx,ry,abs x,abs y else ry,rx,abs y,abs x
        if a = b then abs (sqrt (u*u+v*v) - a)
        elif v = 0. then
            let q = a*u / (a*a-b*b)
            if q >= 1. then abs (a-u)
            else let dx = a*q-u in sqrt (dx*dx+b*b*(1.-q*q))
        else
            let mutable lo = -b*b
            let mutable hi = a*u+b*v
            for _ in 1 .. 48 do
                let mid = (lo+hi)/2.
                let nx,ny = a*u/(mid+a*a), b*v/(mid+b*b)
                if nx*nx+ny*ny > 1. then lo <- mid else hi <- mid
            let dx,dy = a*a*u/(hi+a*a)-u, b*b*v/(hi+b*b)-v
            sqrt (dx*dx+dy*dy)

    let contains shape fill strokeWidth evenOdd cap join miterLimit dashes x y =
        let r = strokeWidth / 2.
        match shape with
        | Oval (cx,cy,rx,ry) ->
            let dx,dy = abs (x-cx),abs (y-cy)
            dx <= rx+r && dy <= ry+r &&
                ((fill && (dx/rx)*(dx/rx)+(dy/ry)*(dy/ry) <= 1.) ||
                 (r > 0. && ellipseDistance dx dy rx ry <= r))
        | Rectangle (left,top,w,h,rx,ry) ->
            let dx = abs (x-left-w/2.) - w/2.
            let dy = abs (y-top-h/2.) - h/2.
            if dx > r || dy > r then false
            elif rx > 0. && ry > 0. && dx > -rx && dy > -ry then
                let ax,ay = dx+rx,dy+ry
                (fill && (ax/rx)*(ax/rx)+(ay/ry)*(ay/ry) <= 1.) ||
                    (r > 0. && ellipseDistance ax ay rx ry <= r)
            elif dx > 0. && dy > 0. then
                if join = "round" then dx*dx+dy*dy <= r*r
                elif join = "bevel" || miterLimit < sqrt 2. then dx+dy <= r
                else true
            else (fill && dx <= 0. && dy <= 0.) || (r > 0. && max dx dy >= -r)
        | Path (contours,(l,t,w,h)) ->
            let expansion = if r > 0. then r * max 2. miterLimit else 0.
            if x < l-expansion || y < t-expansion || x > l+w+expansion || y > t+h+expansion then false else
            let mutable winding = 0
            let mutable hit = false
            let triangle ax ay bx by cx cy =
                let a = (bx-ax)*(y-ay)-(by-ay)*(x-ax)
                let b = (cx-bx)*(y-by)-(cy-by)*(x-bx)
                let c = (ax-cx)*(y-cy)-(ay-cy)*(x-cx)
                (a >= 0. && b >= 0. && c >= 0.) || (a <= 0. && b <= 0. && c <= 0.)
            for contour in contours do
                let pts = contour.Points
                let n = pts.Length
                let mutable distance = 0.
                for i in 0 .. n-1 do
                    let j = (i+1) % n
                    let ax,ay = pts.[i]
                    let bx,by = pts.[j]
                    let dx,dy = bx-ax,by-ay
                    let cross = dx*(y-ay) - dy*(x-ax)
                    let dot = (x-ax)*dx + (y-ay)*dy
                    let len2 = dx*dx+dy*dy
                    if fill && n >= 3 then
                        if ay <= y && by > y && cross > 0. then winding <- winding+1
                        elif ay > y && by <= y && cross < 0. then winding <- winding-1
                        if cross = 0. && len2 > 0. && dot >= 0. && dot <= len2 then hit <- true
                    if not hit && r > 0. && (j <> 0 || contour.Closed) then
                        let len = sqrt len2
                        let capBefore = not contour.Closed && i = 0
                        let capAfter = not contour.Closed && j = n-1
                        let before = if capBefore && cap = "square" then -r*len else 0.
                        let after = if capAfter && cap = "square" then len2+r*len else len2
                        let mutable painted = true
                        let mutable joinPainted = true
                        match dashes with
                        | Some pattern when len > 0. ->
                            // Look up the period at the projection, without generating
                            // potentially millions of dash segments on long paths.
                            let along = dot/len
                            let pos = max 0. (min len along)
                            let on,prev,next = dashAt pattern (distance+pos)
                            painted <- on
                            if not on && cap <> "butt" then
                                let d1 = if pos >= prev then abs (along-pos+prev) else infinity
                                let d2 = if pos+next <= len then abs (along-pos-next) else infinity
                                let gap = min d1 d2
                                let norm = cross/len
                                if cap = "round" then hit <- gap*gap+norm*norm <= r*r
                                else hit <- gap <= r && abs norm <= r
                            if not on && (prev = 0. || next = 0.) then painted <- true
                            distance <- distance+len
                            let endOn,inside,_ = dashAt pattern distance
                            joinPainted <- endOn && inside > 0.
                        | _ -> ()
                        if hit then ()
                        elif painted && len > 0. && dot >= before && dot <= after && abs cross <= r*len then hit <- true
                        elif painted && cap = "round" && ((capBefore && (x-ax)*(x-ax)+(y-ay)*(y-ay) <= r*r) ||
                                               (capAfter && (x-bx)*(x-bx)+(y-by)*(y-by) <= r*r)) then hit <- true
                        elif len = 0. && cap = "square" && capBefore && capAfter then hit <- abs (x-ax) <= r && abs (y-ay) <= r
                        elif joinPainted && not capAfter && len > 0. then
                            let cx,cy = pts.[(j+1)%n]
                            let ex,ey = cx-bx,cy-by
                            let lenNext = sqrt (ex*ex+ey*ey)
                            let turn = dx*ey-dy*ex
                            if turn <> 0. && lenNext > 0. then
                                let side = if turn > 0. then r else -r
                                let nx,ny = side*dy/len,-side*dx/len
                                let mx,my = side*ey/lenNext,-side*ex/lenNext
                                if join = "round" then hit <- (x-bx)*(x-bx)+(y-by)*(y-by) <= r*r
                                else
                                    hit <- triangle bx by (bx+nx) (by+ny) (bx+mx) (by+my)
                                    if not hit && join = "miter" then
                                        let k = ((mx-nx)*ey-(my-ny)*ex)/turn
                                        let ux,uy = nx+k*dx,ny+k*dy
                                        if ux*ux+uy*uy <= r*r*miterLimit*miterLimit then
                                            hit <- triangle (bx+nx) (by+ny) (bx+ux) (by+uy) (bx+mx) (by+my)
            hit || (fill && (if evenOdd then winding % 2 <> 0 else winding <> 0))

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
    MaskType: string  // "luminance" or "alpha"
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
    Stylesheets: string list
    Markers: Map<string, SvgMarker>
    Patterns: Map<string, SvgPattern>
    Masks: Map<string, SvgMask>
    Filters: Map<string, SvgFilter>
}

module SvgDefs =
    let empty = { Gradients = Map.empty; Stylesheets = []; Markers = Map.empty; Patterns = Map.empty; Masks = Map.empty; Filters = Map.empty }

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
        let getF key def =
            match attrs.TryFind key with
            | Some s ->
                let t = s.Trim()
                if t.EndsWith("%") then
                    match System.Double.TryParse(t.Substring(0, t.Length - 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                    | true, v -> v / 100.0
                    | _ -> def
                else
                    match System.Double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                    | true, v -> v
                    | _ -> def
            | None -> def
        let hasAlphaMaskTypeStyle (s: string) =
            s.Split(';')
            |> Array.exists (fun decl ->
                let colon = decl.IndexOf(':')
                if colon <= 0 then false
                else
                    let prop = decl.Substring(0, colon).Trim()
                    let rawVal = decl.Substring(colon + 1).Trim()
                    let bang = rawVal.IndexOf('!')
                    let value = if bang >= 0 then rawVal.Substring(0, bang).Trim() else rawVal
                    prop.Equals("mask-type", System.StringComparison.OrdinalIgnoreCase)
                    && value.Equals("alpha", System.StringComparison.OrdinalIgnoreCase))
        let maskType =
            match attrs.TryFind "mask-type" with
            | Some t when t.Trim().Equals("alpha", System.StringComparison.OrdinalIgnoreCase) -> "alpha"
            | _ ->
                match attrs.TryFind "style" with
                | Some s when hasAlphaMaskTypeStyle s -> "alpha"
                | _ -> "luminance"
        {
            X = getF "x" -0.1
            Y = getF "y" -0.1
            Width = getF "width" 1.2
            Height = getF "height" 1.2
            MaskUnits = attrs.TryFind "maskUnits" |> Option.defaultValue "objectBoundingBox"
            MaskContentUnits = attrs.TryFind "maskContentUnits" |> Option.defaultValue "userSpaceOnUse"
            MaskType = maskType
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

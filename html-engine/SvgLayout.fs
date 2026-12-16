/// Geometry of an SVG graphics tree, relative to its outer CSS border box.
module Browser.SvgLayout

open Browser.IncrementalLayout
open Browser.Svg.Geometry

type Bounds = float * float * float * float

let transformBounds (a,b,c,d,e,f) (x,y,w,h) : Bounds =
    a*x+c*y+e+min 0. (a*w)+min 0. (c*h), b*x+d*y+f+min 0. (b*w)+min 0. (d*h),
    abs (a*w)+abs (c*h), abs (b*w)+abs (d*h)

let private rectContains ((x,y,w,h): Bounds) px py = px >= x && px <= x+w && py >= y && py <= y+h

let private union ((x,y,w,h): Bounds) (l,t,rw,rh) =
    let left,top = min x l,min y t
    left,top,max (x+w) (l+rw)-left,max (y+h) (t+rh)-top

let private mul a b = Svg.Transform.mulMatrix a b
let private compose ts = Svg.Transform.composeMatrix ts

/// The same CSS transform list is used on HTML boxes (around their CSS origin)
/// and SVG graphics (around the SVG user origin unless explicitly changed).
let cssMatrix (transforms: Style.TransformFunction list) ox oy w h =
    let mutable m = translation ox oy
    for fn in transforms do
        let local =
            match fn with
            | Style.Translate (tx,ty) | Style.Translate3d (tx,ty,_) -> translation tx ty
            | Style.TranslatePercent (tx,ty) -> translation (w*tx/100.) (h*ty/100.)
            | Style.Scale (sx,sy) | Style.Scale3d (sx,sy,_) -> sx,0.,0.,sy,0.,0.
            | Style.Rotate angle -> let r = angle*System.Math.PI/180. in cos r,sin r,-sin r,cos r,0.,0.
            | Style.Skew (sx,sy) -> 1.,tan (sy*System.Math.PI/180.),tan (sx*System.Math.PI/180.),1.,0.,0.
            | Style.Matrix (a,b,c,d,e,f) -> a,b,c,d,e,f
            | Style.Perspective _ -> identity
        m <- mul m local
    mul m (translation -ox -oy)

/// Matrix of a CSS border box, in coordinates relative to its top-left.
/// An outer SVG's transform attribute transforms the border box as well.
let outerMatrix (box: MLayoutBox) : Affine option =
    let origin () = Style.transformOrigin box.style box.width box.height
    match box.style.Transform with
    | Some (_::_ as ts) ->
        let ox,oy = origin ()
        Some (cssMatrix ts ox oy box.width box.height)
    | None when box.tag = "svg" ->
        match box.attrs.TryFind "transform" with
        | Some t ->
            let ox,oy = origin ()
            let m = compose (Svg.Transform.parse t)
            Some (mul (translation ox oy) (mul m (translation -ox -oy)))
        | None -> None
    | _ -> None

let private transform (box: MLayoutBox) w h =
    match box.style.Transform with
    | Some ts ->
        cssMatrix ts 0. 0. w h
    | None ->
        match box.attrs.TryFind "transform" with
        | Some t -> compose (Svg.Transform.parse t)
        | None -> identity

let internal svgProperty (box: MLayoutBox) name =
    Map.tryFind name box.computed |> Option.map (Cascade.resolveVar box.computed)

let private clipShapePath (child: MLayoutBox) w h =
    match child.tag with
    | "path" -> child.attrs.TryFind "d"
    | "rect" ->
        match shape child.tag child.attrs w h child.style.FontSize 0. with
        | Some (Rectangle (x, y, rw, rh, rx, ry)) ->
            if rx = 0. || ry = 0. then
                Some (sprintf "M%g %g h%g v%g h%g Z" x y rw rh (-rw))
            else
                let dx, dy = rw - 2. * rx, rh - 2. * ry
                Some (String.concat " " [
                    sprintf "M%g %g h%g" (x + rx) y dx
                    sprintf "a%g %g 0 0 1 %g %g v%g" rx ry rx ry dy
                    sprintf "a%g %g 0 0 1 %g %g h%g" rx ry (-rx) ry (-dx)
                    sprintf "a%g %g 0 0 1 %g %g v%g" rx ry (-rx) (-ry) (-dy)
                    sprintf "a%g %g 0 0 1 %g %g Z" rx ry rx (-ry) ])
        | _ -> None
    | _ -> None

/// Presentation attributes participate in the cascade; never fall back to the
/// attribute when the winning declaration says "none" or names a missing clip.
let internal clipFigures box (resolve: string -> MLayoutBox option) w h : DrawOp.ClipFigure list option =
    match svgProperty box "clip-path" with
    | Some (CssParser.Keyword s) ->
        match Svg.Gradient.parseUrlRef s |> Option.bind resolve with
        | Some def when def.tag = "clipPath" ->
            let outer = transform def w h
            def.children |> List.choose (fun child ->
                if child.style.Display = Style.DisplayNone ||
                   child.style.Visibility = Some Style.VisibilityHidden || child.style.Visibility = Some Style.VisibilityCollapse then None
                else
                    clipShapePath child w h |> Option.map (fun data ->
                        let rule =
                            match svgProperty child "clip-rule" with
                            | Some (CssParser.Keyword "evenodd") -> DrawOp.EvenOdd
                            | _ -> DrawOp.NonZero
                        ({ PathData = data; Matrix = mul outer (transform child w h); Rule = rule } : DrawOp.ClipFigure)))
            |> Some // A real but empty clip excludes everything; an unresolved URL does not.
        | _ -> None
    | _ -> None

let internal strokeDashes (box: MLayoutBox) diagonal =
    match svgProperty box "stroke-dasharray" with
    | None | Some (CssParser.Keyword "none") -> None
    | Some pattern ->
        let offset =
            match svgProperty box "stroke-dashoffset" with
            | Some v -> Svg.Geometry.scalar (Cascade.valueToString v) diagonal box.style.FontSize 0.
            | None -> 0.
        dashPattern (Cascade.valueToString pattern) diagonal box.style.FontSize offset

type private HitStyle = {
    Box: bool; Fill: bool; Stroke: float; EvenOdd: bool; Cap: string; Join: string; Limit: float
    Dashes: Dashes option
}

let private hitStyle (box: MLayoutBox) w h =
    let get name fallback =
        match svgProperty box name with
        | Some v -> Cascade.valueToString v
        | None -> fallback
    let mode = box.style.PointerEvents |> Option.defaultValue "auto" |> fun s -> s.ToLowerInvariant()
    let visible = box.style.Visibility <> Some Style.VisibilityHidden && box.style.Visibility <> Some Style.VisibilityCollapse
    let fill,stroke =
        match mode with
        | "none" | "bounding-box" -> false,false
        | "fill" -> true,false
        | "stroke" -> false,true
        | "all" -> true,true
        | "visible" -> visible,visible
        | "visiblefill" -> visible,false
        | "visiblestroke" -> false,visible
        | _ ->
            let enabled = visible || mode = "painted"
            enabled && get "fill" "black" <> "none", enabled && get "stroke" "none" <> "none"
    let scalar name basis fallback =
        match svgProperty box name with
        | Some v -> Svg.Geometry.scalar (Cascade.valueToString v) basis box.style.FontSize fallback
        | None -> fallback
    let diagonal = sqrt ((w*w+h*h)/2.)
    { Box = mode = "bounding-box"; Fill = fill; EvenOdd = get "fill-rule" "nonzero" = "evenodd"
      Stroke = (if stroke then max 0. (scalar "stroke-width" diagonal 1.) else 0.)
      Cap = get "stroke-linecap" "butt"; Join = get "stroke-linejoin" "miter"; Limit = scalar "stroke-miterlimit" 1. 4.
      Dashes = (if stroke then strokeDashes box diagonal else None) }

type private Element = {
    Layout: MLayoutBox
    Matrix: Affine                // local user space -> parent user space
    Bounds: Bounds option         // object box, never the stroke or clip box
    Clip: Bounds option           // nested viewport, in this element's user space
    Shape: Shape option
    DashedOutline: Shape option
    ClipPath: (Affine * Shape * bool) list option
    Style: HitStyle
    Children: Element list
    Instance: bool                // a use element: do not publish instances as DOM nodes
}

type Scene = private {
    View: Affine                  // outer user space -> CSS border box
    Clip: Bounds                  // outer content viewport, in border-box coordinates
    Children: Element list
}

let private childBounds children =
    let mutable bbox = None
    for child in children do
        match child.Bounds with
        | None -> ()
        | Some b ->
            let b = transformBounds child.Matrix b
            bbox <- match bbox with None -> Some b | Some prev -> Some (union prev b)
    bbox

let build (root: MLayoutBox) =
    let border,pad = root.style.BoxModel.Border,root.style.BoxModel.Padding
    let left,top = border.Left.Width+pad.Left,border.Top.Width+pad.Top
    let w = max 0. (root.width-left-border.Right.Width-pad.Right)
    let h = max 0. (root.height-top-border.Bottom.Width-pad.Bottom)
    let ts,uw,uh = viewport root.attrs w h
    let view = mul (translation left top) (compose ts)
    let mutable refs = None
    let resolve id =
        let map =
            match refs with
            | Some m -> m
            | None ->
                let rec collect (box: MLayoutBox) acc =
                    let acc = match box.attrs.TryFind "id" with Some s when not (Map.containsKey s acc) -> Map.add s box acc | _ -> acc
                    List.fold (fun m c -> collect c m) acc box.children
                let m = collect root Map.empty
                refs <- Some m
                m
        Map.tryFind id map
    let tolerance parent local =
        let a,b,c,d,_,_ = mul parent local
        0.1 / max 0.000001 (max (abs a+abs b) (abs c+abs d))
    let rec element w h parent seen (box: MLayoutBox) =
        if box.style.Display = Style.DisplayNone then None else
        let font = box.style.FontSize
        let length name basis fallback = Svg.Geometry.length box.attrs name basis font fallback
        let mutable local = transform box w h
        let mutable clip = None
        let mutable childW, childH = w,h
        let mutable source = box.children
        let mutable chain = seen
        let mutable active = true
        let mutable shape = None
        let instance = box.tag = "use"
        match box.tag with
        | "svg" ->
            let x,y = length "x" w 0.,length "y" h 0.
            let nw,nh = length "width" w w,length "height" h h
            active <- nw > 0. && nh > 0.
            let ts,newW,newH = viewport box.attrs nw nh
            let vb = compose ts
            childW <- newW; childH <- newH
            local <- mul local (mul (translation x y) vb)
            match invertPoint vb (0.,0.), invertPoint vb (nw,nh) with
            | Some (l,t), Some (r,b) -> clip <- Some (l,t,r-l,b-t)
            | _ -> active <- false
        | "g" | "a" -> ()
        | "use" ->
            let href = box.attrs.TryFind "href" |> Option.orElse (box.attrs.TryFind "xlink:href")
            source <- []
            match href with
            | Some s when s.StartsWith("#") && not (List.contains s seen) ->
                match resolve (s.Substring(1)) with
                | Some refBox ->
                    chain <- s::seen
                    local <- mul local (translation (length "x" w 0.) (length "y" h 0.))
                    if refBox.tag = "symbol" then
                        let nw,nh = length "width" w w,length "height" h h
                        let ts,newW,newH = viewport refBox.attrs nw nh
                        let vb = compose ts
                        local <- mul local vb; childW <- newW; childH <- newH
                        match invertPoint vb (0.,0.),invertPoint vb (nw,nh) with
                        | Some (l,t),Some (r,b) -> clip <- Some (l,t,r-l,b-t)
                        | _ -> active <- false
                        source <- refBox.children
                    else source <- [refBox]
                | None -> ()
            | _ -> ()
        // Graphics primitives share their numeric attributes with paint.
        | "circle" | "ellipse" | "rect" | "line" | "polygon" | "polyline" | "path" ->
            shape <- Svg.Geometry.shape box.tag box.attrs w h font (tolerance parent local)
            source <- []
        | "text" when box.text.IsNone ->
            // SVG text hit cells use the font's ascent/descent, not painted glyph outlines.
            let text = box.children |> List.choose (fun c -> c.text) |> String.concat ""
            let tw = TextMetrics.measureTextForStyle box.style text
            if tw > 0. then
                let m = TextMetrics.metricsForStyle box.style
                shape <- Some (Rectangle (length "x" w 0.,length "y" h 0. - m.Ascender,tw,m.Ascender - m.Descender,0.,0.))
            source <- []
        | "foreignObject" | "image" ->
            let rw,rh = length "width" w 0.,length "height" h 0.
            if rw > 0. && rh > 0. then shape <- Some (Rectangle (length "x" w 0.,length "y" h 0.,rw,rh,0.,0.))
            source <- []
        | _ -> active <- false // definitions, titles, descriptions, text nodes
        if not active then None else
        let children =
            if source.IsEmpty then [] else siblings childW childH (mul parent local) chain source
        let bbox = match shape with Some s -> Some (Svg.Geometry.bounds s) | None -> childBounds children
        let style = hitStyle box w h
        let dashed =
            match shape,style.Dashes with
            | Some s,Some _ when style.Stroke > 0. -> Some (strokeOutline (tolerance parent local) s)
            | _ -> None
        // Keep each child's winding test in its own coordinate system. Oppositely
        // oriented siblings can overlap without subtracting from one another.
        let clipPath =
            if box.tag <> "g" && box.tag <> "path" then None else
            clipFigures box resolve w h |> Option.map (List.choose (fun figure ->
                let tol = tolerance parent (mul local figure.Matrix)
                pathDataShape tol figure.PathData
                |> Option.map (fun s -> figure.Matrix, s, figure.Rule = DrawOp.EvenOdd)))
        Some { Layout = box; Matrix = local; Bounds = bbox; Clip = clip; Shape = shape; ClipPath = clipPath
               Style = style; DashedOutline = dashed; Children = children; Instance = instance }
    and siblings w h parent seen boxes =
        // Store in front-to-back order for pointer moves; no reversal per hit
        // and no recursion down the length of a large sibling list.
        boxes |> List.fold (fun acc box ->
            match element w h parent seen box with Some el -> el::acc | None -> acc) []
    let children = if w > 0. && h > 0. then siblings uw uh view [] root.children else []
    { View = view; Clip = left,top,w,h; Children = children }

/// Visit actual DOM fragments (not use-instance shadow children). Compose the CSS
/// ancestors' matrix before taking a bounding rectangle, not after taking one.
let boxes scene toClient depth asRect parents emit =
    let outerClip = asRect (transformBounds toClient scene.Clip)
    let rec walk parent depth clips el =
        let matrix = mul parent el.Matrix
        let clipBounds = el.Clip |> Option.map (fun r -> asRect (transformBounds matrix r))
        match el.Bounds with
        | Some b ->
            let bbox = asRect (transformBounds matrix b)
            emit el.Layout.nodeId depth bbox (Option.defaultValue bbox clipBounds) clips
        | None -> ()
        if not el.Instance then
            let childClips = match clipBounds with Some clip -> (depth,clip)::clips | None -> clips
            for child in el.Children do walk matrix (depth+1) childClips child
    let userToClient = mul toClient scene.View
    let clips = (depth,outerClip)::parents
    for child in scene.Children do walk userToClient (depth+1) clips child

/// Observe the SVG geometry in its own user space, not its transformed client rect.
let localSizes scene (ids: Set<int>) emit =
    let rec walk el =
        if Set.contains el.Layout.nodeId ids then
            match el.Bounds with
            | Some (_, _, width, height) -> emit el.Layout.nodeId el.Layout.style width height
            | None -> ()
        if not el.Instance then
            for child in el.Children do walk child
    for child in scene.Children do walk child

/// x,y are local border-box CSS coordinates with CSS ancestor transforms removed.
/// The outer CSS box itself remains the caller's fallback target.
let hit scene x y =
    let rec test px py el =
        match invertPoint el.Matrix (px,py) with
        | Some (x,y) when (el.Clip |> Option.forall (fun r -> rectContains r x y)) &&
                          (el.ClipPath |> Option.forall (List.exists (fun (matrix,s,evenOdd) ->
                              match invertPoint matrix (x,y) with
                              | Some (cx,cy) -> contains s true 0. evenOdd "butt" "miter" 4. None cx cy
                              | None -> false))) ->
            match el.Children |> List.tryPick (test x y) with
            | Some child -> if el.Instance then Some el.Layout else Some child
            | None ->
                let s = el.Style
                if (s.Box && (el.Bounds |> Option.exists (fun b -> rectContains b x y))) ||
                   ((s.Fill || s.Stroke > 0.) && (el.Shape |> Option.exists (fun shape ->
                       match el.DashedOutline with
                       | Some outline ->
                           (s.Fill && contains shape true 0. s.EvenOdd s.Cap s.Join s.Limit None x y) ||
                           contains outline false s.Stroke false s.Cap s.Join s.Limit s.Dashes x y
                       | None -> contains shape s.Fill s.Stroke s.EvenOdd s.Cap s.Join s.Limit None x y))) then Some el.Layout else None
        | _ -> None
    if not (rectContains scene.Clip x y) then None else
    match invertPoint scene.View (x,y) with
    | Some (px,py) -> scene.Children |> List.tryPick (test px py)
    | _ -> None

/// SVG Path parser - clean functional style
module Browser.SvgPath

// =============================================================================
// Path Commands (the AST)
// =============================================================================

type Point = { X: float; Y: float }

type PathCmd =
    | MoveTo of Point * absolute: bool
    | LineTo of Point * absolute: bool
    | HLine of float * absolute: bool
    | VLine of float * absolute: bool
    | CubicTo of c1: Point * c2: Point * p: Point * absolute: bool
    | SmoothCubicTo of c2: Point * p: Point * absolute: bool
    | QuadTo of c: Point * p: Point * absolute: bool
    | SmoothQuadTo of Point * absolute: bool
    | Arc of rx: float * ry: float * rotation: float * largeArc: bool * sweep: bool * p: Point * absolute: bool
    | Close

// =============================================================================
// Parser State & Primitives
// =============================================================================

type Parser = { Input: string; mutable Pos: int }

let inline private eof p = p.Pos >= p.Input.Length
let inline private peek p = if eof p then '\000' else p.Input.[p.Pos]
let inline private advance p = p.Pos <- p.Pos + 1
let inline private skip f p = while not (eof p) && f (peek p) do advance p

let inline private isWs c = c = ' ' || c = '\t' || c = '\n' || c = '\r' || c = ','
let inline private isDigit c = c >= '0' && c <= '9'
let inline private isNumStart c = isDigit c || c = '-' || c = '+' || c = '.'

let private skipWs p = skip isWs p

let private number p : float option =
    skipWs p
    if eof p || not (isNumStart (peek p)) then None
    else
        let start = p.Pos
        if peek p = '-' || peek p = '+' then advance p
        while not (eof p) && isDigit (peek p) do advance p
        if not (eof p) && peek p = '.' then
            advance p
            while not (eof p) && isDigit (peek p) do advance p
        if not (eof p) && (peek p = 'e' || peek p = 'E') then
            advance p
            if not (eof p) && (peek p = '-' || peek p = '+') then advance p
            while not (eof p) && isDigit (peek p) do advance p
        try
            let value = float (p.Input.Substring(start, p.Pos - start))
            if value >= -System.Double.MaxValue && value <= System.Double.MaxValue then Some value else None
        with
        | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
        | _ -> None

let private flag p : bool option =
    skipWs p
    match peek p with
    | '0' -> advance p; Some false
    | '1' -> advance p; Some true
    | _ -> None

let private command p : char option =
    skipWs p
    let c = peek p
    if System.Char.IsLetter c then advance p; Some c else None

// =============================================================================
// Command parsers
// =============================================================================

let private point p =
    match number p with
    | Some x -> match number p with Some y -> Some { X = x; Y = y } | None -> None
    | None -> None

let private isAbs c = System.Char.IsUpper c

let private parseMoveTo abs p = point p |> Option.map (fun pt -> MoveTo (pt, abs))
let private parseLineTo abs p = point p |> Option.map (fun pt -> LineTo (pt, abs))
let private parseHLine abs p = number p |> Option.map (fun x -> HLine (x, abs))
let private parseVLine abs p = number p |> Option.map (fun y -> VLine (y, abs))

let private parseCubic abs p =
    match point p, point p, point p with
    | Some c1, Some c2, Some pt -> Some (CubicTo (c1, c2, pt, abs))
    | _ -> None

let private parseSmoothCubic abs p =
    match point p, point p with
    | Some c2, Some pt -> Some (SmoothCubicTo (c2, pt, abs))
    | _ -> None

let private parseQuad abs p =
    match point p, point p with
    | Some c, Some pt -> Some (QuadTo (c, pt, abs))
    | _ -> None

let private parseSmoothQuad abs p = point p |> Option.map (fun pt -> SmoothQuadTo (pt, abs))

let private parseArc abs p =
    match number p, number p, number p, flag p, flag p, point p with
    | Some rx, Some ry, Some rot, Some large, Some sweep, Some pt ->
        Some (Arc (rx, ry, rot, large, sweep, pt, abs))
    | _ -> None

let private parseClose _ = Some Close

// =============================================================================
// Main parser
// =============================================================================

let private getParser (c: char) : (bool -> Parser -> PathCmd option) option =
    match System.Char.ToUpper c with
    | 'M' -> Some parseMoveTo
    | 'L' -> Some parseLineTo
    | 'H' -> Some parseHLine
    | 'V' -> Some parseVLine
    | 'C' -> Some parseCubic
    | 'S' -> Some parseSmoothCubic
    | 'Q' -> Some parseQuad
    | 'T' -> Some parseSmoothQuad
    | 'A' -> Some parseArc
    | 'Z' -> Some (fun _ _ -> parseClose ())
    | _ -> None

/// Parse SVG path data string into command list
let parse (d: string) : PathCmd list =
    let p = { Input = d; Pos = 0 }
    let cmds = ResizeArray<PathCmd>()
    let mutable currentParser: (bool -> Parser -> PathCmd option) option = None
    let mutable currentAbs = true

    while not (eof p) do
        skipWs p
        if not (eof p) then
            match command p with
            | Some c ->
                match getParser c with
                | Some parser ->
                    match parser (isAbs c) p with
                    | Some cmd ->
                        cmds.Add cmd
                        currentAbs <- isAbs c
                        currentParser <-
                            match cmd with
                            | MoveTo _ -> Some parseLineTo
                            | Close -> None
                            | _ -> Some parser
                    | None -> p.Pos <- p.Input.Length
                | None -> p.Pos <- p.Input.Length
            | None ->
                // Repeat previous command with new args
                match currentParser with
                | Some parser ->
                    match parser currentAbs p with
                    | Some cmd -> cmds.Add cmd
                    | None -> p.Pos <- p.Input.Length
                | None -> p.Pos <- p.Input.Length

    cmds |> List.ofSeq

/// An SVG elliptical arc after converting endpoint parameters to center parameters.
/// The caller handles coincident endpoints and zero radii before converting.
type CenterArc =
    { X: float; Y: float; Rx: float; Ry: float; Rotation: float; Start: float; Sweep: float }

let arcCenter x y px py radiusX radiusY degrees large sweep =
    let rotation = (degrees % 360.) * System.Math.PI / 180.
    let c, s = cos rotation, sin rotation
    let dx, dy = x / 2. - px / 2., y / 2. - py / 2.
    let u, v = c * dx + s * dy, -s * dx + c * dy
    let rx, ry = abs radiusX, abs radiusY
    let adjust = max 1. (sqrt ((u / rx) * (u / rx) + (v / ry) * (v / ry)))
    let rx, ry = rx * adjust, ry * adjust
    let u, v = u / rx, v / ry
    let n = u * u + v * v
    let k = (if large = sweep then -1. else 1.) * sqrt (max 0. ((1. - n) / n))
    let cu, cv = k * v, -k * u
    let start = atan2 (v - cv) (u - cu)
    let delta = atan2 (-v - cv) (-u - cu) - start
    let tau = 2. * System.Math.PI
    let delta = if sweep && delta < 0. then delta + tau elif not sweep && delta > 0. then delta - tau else delta
    { X = c * rx * cu - s * ry * cv + (x / 2. + px / 2.)
      Y = s * rx * cu + c * ry * cv + (y / 2. + py / 2.)
      Rx = rx; Ry = ry; Rotation = rotation; Start = start; Sweep = delta }

// =============================================================================
// Path to normalized form (for rendering)
// =============================================================================

type SubPath = { Commands: (string * float list) list; Closed: bool }

let toRenderCommands (cmds: PathCmd list) : SubPath list =
    let subpaths = ResizeArray<SubPath>()
    let currentCmds = ResizeArray<string * float list>()
    let mutable curX, curY = 0.0, 0.0
    let mutable startX, startY = 0.0, 0.0
    let mutable lastC2 = None
    let mutable previousWasQuadratic = false

    let abs (pt: Point) isAbs =
        if isAbs then (pt.X, pt.Y) else (curX + pt.X, curY + pt.Y)

    let finishSubpath closed =
        if currentCmds.Count > 0 then
            subpaths.Add { Commands = List.ofSeq currentCmds; Closed = closed }
            currentCmds.Clear()

    for cmd in cmds do
        match cmd with
        | MoveTo (pt, isAbs) ->
            finishSubpath false
            let (x, y) = abs pt isAbs
            curX <- x; curY <- y; startX <- x; startY <- y
            currentCmds.Add ("M", [x; y])
            lastC2 <- None

        | LineTo (pt, isAbs) ->
            let (x, y) = abs pt isAbs
            currentCmds.Add ("L", [x; y])
            curX <- x; curY <- y; lastC2 <- None

        | HLine (v, isAbs) ->
            let x = if isAbs then v else curX + v
            currentCmds.Add ("L", [x; curY])
            curX <- x; lastC2 <- None

        | VLine (v, isAbs) ->
            let y = if isAbs then v else curY + v
            currentCmds.Add ("L", [curX; y])
            curY <- y; lastC2 <- None

        | CubicTo (c1, c2, pt, isAbs) ->
            let (x1, y1) = abs c1 isAbs
            let (x2, y2) = abs c2 isAbs
            let (x, y) = abs pt isAbs
            currentCmds.Add ("C", [x1; y1; x2; y2; x; y])
            curX <- x; curY <- y; lastC2 <- Some (x2, y2)

        | SmoothCubicTo (c2, pt, isAbs) ->
            let (x1, y1) = match lastC2 with Some (lx, ly) when not previousWasQuadratic -> (2.0*curX - lx, 2.0*curY - ly) | _ -> (curX, curY)
            let (x2, y2) = abs c2 isAbs
            let (x, y) = abs pt isAbs
            currentCmds.Add ("C", [x1; y1; x2; y2; x; y])
            curX <- x; curY <- y; lastC2 <- Some (x2, y2)

        | QuadTo (c, pt, isAbs) ->
            let (cx, cy) = abs c isAbs
            let (x, y) = abs pt isAbs
            currentCmds.Add ("Q", [cx; cy; x; y])
            curX <- x; curY <- y; lastC2 <- Some (cx, cy)

        | SmoothQuadTo (pt, isAbs) ->
            let (cx, cy) = match lastC2 with Some (lx, ly) when previousWasQuadratic -> (2.0*curX - lx, 2.0*curY - ly) | _ -> (curX, curY)
            let (x, y) = abs pt isAbs
            currentCmds.Add ("Q", [cx; cy; x; y])
            curX <- x; curY <- y; lastC2 <- Some (cx, cy)

        | Arc (rx, ry, rot, large, sweep, pt, isAbs) ->
            let (x, y) = abs pt isAbs
            currentCmds.Add ("A", [rx; ry; rot; (if large then 1.0 else 0.0); (if sweep then 1.0 else 0.0); x; y])
            curX <- x; curY <- y; lastC2 <- None

        | Close ->
            currentCmds.Add ("Z", [])
            finishSubpath true
            curX <- startX; curY <- startY; lastC2 <- None
        previousWasQuadratic <- match cmd with QuadTo _ | SmoothQuadTo _ -> true | _ -> false

    finishSubpath false
    List.ofSeq subpaths

/// Convert to normalized SVG path string
let toSvgString (cmds: PathCmd list) : string =
    let sb = System.Text.StringBuilder()
    for subpath in toRenderCommands cmds do
        for (cmd, args) in subpath.Commands do
            sb.Append(cmd) |> ignore
            for (i, a) in args |> List.indexed do
                if i > 0 then sb.Append(' ') |> ignore
                sb.Append(a) |> ignore
            sb.Append(' ') |> ignore
    sb.ToString().Trim()

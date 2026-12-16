/// Responsive image source selection (HTML "update the image data" / "select an image source"):
/// `srcset` and `sizes` parsing, `<picture>` source choice, candidate choice by device pixel
/// ratio. The core takes everything it needs in `Environment`; it has no host dependency, so it
/// compiles in the VM and gives the same answers there as under .NET.
namespace Browser

module ImageSource =

    type Descriptor =
        | Density of float
        | Width of int

    type Candidate = { Url: string; Descriptor: Descriptor }

    type Environment = {
        ViewportWidth: float
        ViewportHeight: float
        /// device pixels per CSS pixel (page zoom times display scale)
        DevicePixelRatio: float
        /// evaluates a media query / media condition at the viewport
        MediaMatches: string -> bool
    }

    // ---- srcset ---------------------------------------------------------------------------

    let private isWs (c: char) = c = ' ' || c = '\t' || c = '\n' || c = '\r' || c = '\012'

    let private isDigit (c: char) = c >= '0' && c <= '9'

    /// A valid non-negative integer ("12"), as digits only.
    let private parseNonNegInt (s: string) : int option =
        if s.Length = 0 || s.Length > 9 then None
        else
            let mutable ok = true
            let mutable v = 0
            for c in s do
                if isDigit c then v <- v * 10 + (int c - int '0') else ok <- false
            if ok then Some v else None

    /// A valid floating-point number: [-]digits[.digits][e[+-]digits].
    let private parseFloatStrict (s: string) : float option =
        let n = s.Length
        let mutable i = 0
        if i < n && s.[i] = '-' then i <- i + 1
        let intStart = i
        while i < n && isDigit s.[i] do i <- i + 1
        let intDigits = i - intStart
        let mutable fracDigits = 0
        if i < n && s.[i] = '.' then
            i <- i + 1
            let fs = i
            while i < n && isDigit s.[i] do i <- i + 1
            fracDigits <- i - fs
            if fracDigits = 0 then i <- -1
        if i < 0 || (intDigits = 0 && fracDigits = 0) then None
        else
            if i < n && (s.[i] = 'e' || s.[i] = 'E') then
                let mutable j = i + 1
                if j < n && (s.[j] = '+' || s.[j] = '-') then j <- j + 1
                let es = j
                while j < n && isDigit s.[j] do j <- j + 1
                if j > es then i <- j
            if i <> n then None
            else
                match System.Double.TryParse(s) with
                | (true, v) -> Some v
                | _ -> None

    let private parseDescriptors (tokens: string list) : Descriptor option =
        // None: an error, the candidate is dropped. Some (Density 1.0): no descriptor.
        let mutable width : int option = None
        let mutable density : float option = None
        let mutable error = false
        for t in tokens do
            if t.Length < 2 then error <- true
            else
                let last = t.[t.Length - 1]
                let body = t.Substring(0, t.Length - 1)
                if last = 'w' then
                    match parseNonNegInt body with
                    | Some w when w > 0 && width.IsNone && density.IsNone -> width <- Some w
                    | _ -> error <- true
                elif last = 'x' then
                    match parseFloatStrict body with
                    | Some d when d >= 0.0 && density.IsNone && width.IsNone -> density <- Some d
                    | _ -> error <- true
                else error <- true
        if error then None
        else
            match width, density with
            | Some w, _ -> Some (Width w)
            | None, Some d -> Some (Density d)
            | None, None -> Some (Density 1.0)

    /// The srcset parsing algorithm: URLs may contain commas; a URL followed by a comma has no
    /// descriptors; descriptors may contain parentheses. Invalid candidates are dropped.
    let parseSrcset (input: string) : Candidate list =
        let n = input.Length
        let result = System.Collections.Generic.List<Candidate>()
        let mutable pos = 0
        let mutable fin = false
        while not fin do
            while pos < n && (isWs input.[pos] || input.[pos] = ',') do pos <- pos + 1
            if pos >= n then fin <- true
            else
                let start = pos
                while pos < n && not (isWs input.[pos]) do pos <- pos + 1
                let mutable url = input.Substring(start, pos - start)
                let mutable tokens : string list = []
                if url.EndsWith(",") then
                    url <- url.TrimEnd(',')
                else
                    // descriptors up to a comma outside parentheses
                    let tokenBuf = System.Text.StringBuilder()
                    let toks = System.Collections.Generic.List<string>()
                    let mutable inParens = false
                    let mutable stop = false
                    while pos < n && not stop do
                        let c = input.[pos]
                        if inParens then
                            tokenBuf.Append(c) |> ignore
                            if c = ')' then inParens <- false
                        elif isWs c then
                            if tokenBuf.Length > 0 then
                                toks.Add(tokenBuf.ToString())
                                tokenBuf.Clear() |> ignore
                        elif c = ',' then
                            stop <- true
                        else
                            if c = '(' then inParens <- true
                            tokenBuf.Append(c) |> ignore
                        pos <- pos + 1
                    if tokenBuf.Length > 0 then toks.Add(tokenBuf.ToString())
                    tokens <- List.ofSeq toks
                if url.Length > 0 then
                    match parseDescriptors tokens with
                    | Some d -> result.Add({ Url = url; Descriptor = d })
                    | None -> ()
        List.ofSeq result

    /// Rewrites every URL of a srcset (to make them absolute against the document); descriptors
    /// are kept. A srcset with no valid candidate is returned as it is.
    let mapSrcsetUrls (f: string -> string) (srcset: string) : string =
        match parseSrcset srcset with
        | [] -> srcset
        | cands ->
            cands
            |> List.map (fun c ->
                match c.Descriptor with
                | Density d -> f c.Url + " " + string d + "x"
                | Width w -> f c.Url + " " + string w + "w")
            |> String.concat ", "

    // ---- sizes ----------------------------------------------------------------------------

    /// A CSS length for `sizes`: px, vw, vh, vmin, vmax, em, rem, 0, calc() with + - * / and
    /// parentheses, min(), max(), clamp(). em and rem are 16px. A percentage or an unknown
    /// unit is invalid.
    let evalLength (env: Environment) (text: string) : float option =
        let s = text.Trim()
        let n = s.Length
        let skipWs (p: int) =
            let mutable q = p
            while q < n && isWs s.[q] do q <- q + 1
            q
        let isIdent (c: char) = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '-' || c = '%'
        let unitScale (u: string) : float option =
            match u.ToLowerInvariant() with
            | "px" -> Some 1.0
            | "vw" -> Some (env.ViewportWidth / 100.0)
            | "vh" -> Some (env.ViewportHeight / 100.0)
            | "vmin" -> Some ((min env.ViewportWidth env.ViewportHeight) / 100.0)
            | "vmax" -> Some ((max env.ViewportWidth env.ViewportHeight) / 100.0)
            | "em" | "rem" -> Some 16.0
            | "in" -> Some 96.0
            | "cm" -> Some (96.0 / 2.54)
            | "mm" -> Some (96.0 / 25.4)
            | "pt" -> Some (96.0 / 72.0)
            | "pc" -> Some 16.0
            | _ -> None
        // each parser returns (value, next position)
        let rec expr (p0: int) : (float * int) option =
            match term p0 with
            | None -> None
            | Some (v0, p1) ->
                let mutable acc = v0
                let mutable p = p1
                let mutable ok = true
                let mutable go = true
                while go && ok do
                    let q = skipWs p
                    if q < n && (s.[q] = '+' || s.[q] = '-') then
                        match term (q + 1) with
                        | Some (v, r) ->
                            acc <- (if s.[q] = '+' then acc + v else acc - v)
                            p <- r
                        | None -> ok <- false
                    else go <- false
                if ok then Some (acc, p) else None
        and term (p0: int) : (float * int) option =
            match factor p0 with
            | None -> None
            | Some (v0, p1) ->
                let mutable acc = v0
                let mutable p = p1
                let mutable ok = true
                let mutable go = true
                while go && ok do
                    let q = skipWs p
                    if q < n && (s.[q] = '*' || s.[q] = '/') then
                        match factor (q + 1) with
                        | Some (v, r) ->
                            if s.[q] = '*' then acc <- acc * v
                            elif v = 0.0 then ok <- false
                            else acc <- acc / v
                            p <- r
                        | None -> ok <- false
                    else go <- false
                if ok then Some (acc, p) else None
        and args (p0: int) : (float list * int) option =
            // comma-separated expressions up to ')'
            let mutable vals : float list = []
            let mutable p = p0
            let mutable ok = true
            let mutable fin = false
            while ok && not fin do
                match expr p with
                | None -> ok <- false
                | Some (v, r) ->
                    vals <- v :: vals
                    let q = skipWs r
                    if q < n && s.[q] = ',' then p <- q + 1
                    elif q < n && s.[q] = ')' then
                        p <- q + 1
                        fin <- true
                    else ok <- false
            if ok then Some (List.rev vals, p) else None
        and factor (p0: int) : (float * int) option =
            let p = skipWs p0
            if p >= n then None
            elif s.[p] = '(' then
                match expr (p + 1) with
                | Some (v, r) ->
                    let q = skipWs r
                    if q < n && s.[q] = ')' then Some (v, q + 1) else None
                | None -> None
            elif s.[p] = '-' || s.[p] = '+' || s.[p] = '.' || isDigit s.[p] then
                let mutable q = p
                if s.[q] = '-' || s.[q] = '+' then q <- q + 1
                while q < n && (isDigit s.[q] || s.[q] = '.') do q <- q + 1
                // exponent only when followed by digits (not the unit "em")
                if q + 1 < n && (s.[q] = 'e' || s.[q] = 'E') && (isDigit s.[q + 1] || ((s.[q + 1] = '-' || s.[q + 1] = '+') && q + 2 < n && isDigit s.[q + 2])) then
                    q <- q + 2
                    while q < n && isDigit s.[q] do q <- q + 1
                let numText = s.Substring(p, q - p)
                let numText2 = if numText.StartsWith("+") then numText.Substring(1) else numText
                match parseFloatStrict (if numText2.StartsWith(".") then "0" + numText2 elif numText2.StartsWith("-.") then "-0" + numText2.Substring(1) else numText2) with
                | None -> None
                | Some num ->
                    let us = q
                    while q < n && isIdent s.[q] do q <- q + 1
                    let unitText = s.Substring(us, q - us)
                    if unitText = "" then Some (num, q)
                    else
                        match unitScale unitText with
                        | Some k -> Some (num * k, q)
                        | None -> None
            else
                let fs = p
                let mutable q = p
                while q < n && isIdent s.[q] do q <- q + 1
                if q < n && s.[q] = '(' && q > fs then
                    let name = s.Substring(fs, q - fs).ToLowerInvariant()
                    if name = "calc" then
                        match expr (q + 1) with
                        | Some (v, r) ->
                            let r2 = skipWs r
                            if r2 < n && s.[r2] = ')' then Some (v, r2 + 1) else None
                        | None -> None
                    else
                        match args (q + 1) with
                        | Some (vs, r) when not vs.IsEmpty ->
                            if name = "min" then Some (List.fold min (List.head vs) vs, r)
                            elif name = "max" then Some (List.fold max (List.head vs) vs, r)
                            elif name = "clamp" && vs.Length = 3 then
                                (match vs with
                                 | [ lo; mid; hi ] -> Some (max lo (min mid hi), r)
                                 | _ -> None)
                            else None
                        | _ -> None
                else None
        if n = 0 then None
        else
            match expr 0 with
            | Some (v, p) when skipWs p = n -> Some v
            | _ -> None

    /// Splits at top-level commas (outside parentheses).
    let private splitTopLevelCommas (s: string) : string list =
        let parts = System.Collections.Generic.List<string>()
        let sb = System.Text.StringBuilder()
        let mutable depth = 0
        for c in s do
            if c = '(' then
                depth <- depth + 1
                sb.Append(c) |> ignore
            elif c = ')' then
                if depth > 0 then depth <- depth - 1
                sb.Append(c) |> ignore
            elif c = ',' && depth = 0 then
                parts.Add(sb.ToString())
                sb.Clear() |> ignore
            else sb.Append(c) |> ignore
        parts.Add(sb.ToString())
        List.ofSeq parts

    /// The index just after the last top-level whitespace-separated component of an entry,
    /// i.e. where the source size value starts: a trailing length is the last token outside
    /// parentheses.
    let private splitSizeEntry (entry: string) : (string * string) =
        let e = entry.Trim()
        let mutable depth = 0
        let mutable lastWs = -1
        for i in 0 .. e.Length - 1 do
            let c = e.[i]
            if c = '(' then depth <- depth + 1
            elif c = ')' then (if depth > 0 then depth <- depth - 1)
            elif isWs c && depth = 0 then lastWs <- i
        // calc(...) values contain spaces only inside parentheses, so the last top-level
        // whitespace separates the condition from the value
        if lastWs < 0 then ("", e)
        else (e.Substring(0, lastWs).Trim(), e.Substring(lastWs + 1).Trim())

    /// The source size value in CSS pixels: the first entry whose media condition matches (or
    /// has none) and whose length is valid; 100vw when none does. For loading="lazy" images, a
    /// leading "auto" keyword selects the concrete fallback width (100vw).
    let sourceSizeForLoading (env: Environment) (isLazy: bool) (sizes: string option) : float =
        let fallback = env.ViewportWidth
        match sizes with
        | None -> fallback
        | Some text ->
            let entries = splitTopLevelCommas text |> List.filter (fun s -> s.Trim().Length > 0)
            let lazyAuto =
                isLazy &&
                match entries with
                | first :: _ -> first.Trim().ToLowerInvariant() = "auto"
                | [] -> false
            if lazyAuto then fallback
            else
                let mutable result : float option = None
                for entry in entries do
                    if result.IsNone then
                        let (cond, value) = splitSizeEntry entry
                        if cond = "" || env.MediaMatches cond then
                            match evalLength env value with
                            | Some v when v >= 0.0 -> result <- Some v
                            | _ -> ()
                match result with
                | Some v -> v
                | None -> fallback

    let sourceSize (env: Environment) (sizes: string option) : float =
        sourceSizeForLoading env false sizes

    // ---- selection ------------------------------------------------------------------------

    /// Image types we decode (Rbt.Image: PNG, JPEG, GIF, BMP, ICO, WebP) plus SVG, which the
    /// engine draws itself. AVIF and JPEG XL are not supported.
    let isSupportedImageType (mimeType: string) : bool =
        let semi = mimeType.IndexOf(';')
        let bare = (if semi >= 0 then mimeType.Substring(0, semi) else mimeType).Trim().ToLowerInvariant()
        match bare with
        | "image/png" | "image/apng" | "image/x-png"
        | "image/jpeg" | "image/jpg" | "image/pjpeg"
        | "image/gif" | "image/bmp" | "image/x-ms-bmp"
        | "image/x-icon" | "image/vnd.microsoft.icon" | "image/ico"
        | "image/webp" | "image/avif" | "image/jxl" | "image/svg+xml" -> true
        | _ -> false

    /// The candidate for a device pixel ratio: the first of the lowest density that is at least
    /// the ratio, else the highest density. Width descriptors become densities by the source size.
    let private pickCandidateWithLoading (env: Environment) (isLazy: bool) (sizes: string option) (candidates: Candidate list) : Candidate option =
        let hasWidth = candidates |> List.exists (fun c -> match c.Descriptor with Width _ -> true | _ -> false)
        let usable =
            if hasWidth then
                candidates |> List.filter (fun c -> match c.Descriptor with Width _ -> true | _ -> false)
            else candidates
        match usable with
        | [] -> None
        | _ ->
            let size = sourceSizeForLoading env isLazy sizes
            let density (c: Candidate) =
                match c.Descriptor with
                | Density d -> d
                | Width w -> if size > 0.0 then float w / size else System.Double.MaxValue
            // stable: equal densities keep document order, so the first wins
            let ordered = usable |> List.sortBy density
            let dpr = if env.DevicePixelRatio > 0.0 then env.DevicePixelRatio else 1.0
            match ordered |> List.tryFind (fun c -> density c >= dpr) with
            | Some c -> Some c
            | None -> Some (List.head (List.rev ordered))

    let pickCandidate (env: Environment) (sizes: string option) (candidates: Candidate list) : Candidate option =
        pickCandidateWithLoading env false sizes candidates

    let private candidateDensityWithLoading (env: Environment) (isLazy: bool) (sizes: string option) (c: Candidate) : float =
        match c.Descriptor with
        | Density d -> if d > 0.0 then d else 1.0
        | Width w ->
            let size = sourceSizeForLoading env isLazy sizes
            if size > 0.0 then float w / size else 1.0

    /// The pixel density of a chosen candidate (a width descriptor over the source size); the
    /// image's intrinsic size in CSS pixels is its natural size divided by it.
    let candidateDensity (env: Environment) (sizes: string option) (c: Candidate) : float =
        candidateDensityWithLoading env false sizes c

    /// The URL an `<img>` shows, with the density of the chosen candidate. `img` is its attribute map, `sources` the attribute maps of the
    /// `<source>` elements before it in its `<picture>` parent (empty when it has none).
    let selectSourceWithDensity (env: Environment) (img: Map<string, string>) (sources: Map<string, string> list) : (string * float) option =
        let get (m: Map<string, string>) (k: string) = Map.tryFind k m
        let isLazy =
            match get img "loading" with
            | Some v -> v.Trim().ToLowerInvariant() = "lazy"
            | None -> false
        let fromSource (src: Map<string, string>) : (string * float) option =
            match get src "srcset" with
            | None -> None
            | Some ss ->
                let mediaOk =
                    match get src "media" with
                    | Some m when m.Trim().Length > 0 -> env.MediaMatches (m.Trim())
                    | _ -> true
                let typeOk =
                    match get src "type" with
                    | Some t when t.Trim().Length > 0 -> isSupportedImageType t
                    | _ -> true
                if not mediaOk || not typeOk then None
                else
                    let effectiveSizes =
                        match get src "sizes" with
                        | Some _ as s -> s
                        | None -> get img "sizes"
                    match pickCandidateWithLoading env isLazy effectiveSizes (parseSrcset ss) with
                    | Some c -> Some (c.Url, candidateDensityWithLoading env isLazy effectiveSizes c)
                    | None -> None
        match sources |> List.tryPick fromSource with
        | Some url -> Some url
        | None ->
            let srcAttr =
                match get img "src" with
                | Some s when s.Trim().Length > 0 -> Some (s.Trim())
                | _ -> None
            let parsed =
                match get img "srcset" with
                | Some ss -> parseSrcset ss
                | None -> []
            let hasWidth = parsed |> List.exists (fun c -> match c.Descriptor with Width _ -> true | _ -> false)
            let candidates =
                match srcAttr with
                | Some s when not hasWidth -> parsed @ [ { Url = s; Descriptor = Density 1.0 } ]
                | _ -> parsed
            match pickCandidateWithLoading env isLazy (get img "sizes") candidates with
            | Some c -> Some (c.Url, candidateDensityWithLoading env isLazy (get img "sizes") c)
            | None ->
                match srcAttr with
                | Some u -> Some (u, 1.0)
                | None -> None

    let selectSource (env: Environment) (img: Map<string, string>) (sources: Map<string, string> list) : string option =
        match selectSourceWithDensity env img sources with
        | Some (u, _) -> Some u
        | None -> None

    // ---- on the DOM, with the layout's viewport -------------------------------------------

    let mutable private viewportWidth = 1024.0
    let mutable private viewportHeight = 768.0
    let mutable private devicePixelRatio = 1.0

    /// Set by layout (viewport, CSS pixels) and by the shell (zoom): what selection reads.
    let setViewport (width: float) (height: float) =
        viewportWidth <- width
        viewportHeight <- height

    let setDevicePixelRatio (ratio: float) = devicePixelRatio <- ratio

    let currentEnvironment () : Environment =
        let w = viewportWidth
        let h = viewportHeight
        { ViewportWidth = w
          ViewportHeight = h
          DevicePixelRatio = devicePixelRatio
          MediaMatches = fun q -> Cascade.evaluateMediaQuery q w h }

    /// The source `<source>` attribute maps before an `<img>` in its `<picture>` parent.
    let pictureSources (img: MutableDom.DomNode) : Map<string, string> list =
        match img.parent with
        | Some p ->
            match p.kind with
            | MutableDom.ElementNode ("picture", _, _, _) ->
                let rec before (siblings: MutableDom.DomNode list) (acc: Map<string, string> list) =
                    match siblings with
                    | [] -> List.rev acc
                    | s :: rest ->
                        if obj.ReferenceEquals(s, img) then List.rev acc
                        else
                            match s.kind with
                            | MutableDom.ElementNode ("source", attrs, _, _) -> before rest (attrs :: acc)
                            | _ -> before rest acc
                before p.children []
            | _ -> []
        | None -> []

    /// The selected URL and density of an `<img>` element node (its `src` when nothing better is chosen).
    let selectWithDensityForNode (img: MutableDom.DomNode) : (string * float) option =
        match img.kind with
        | MutableDom.ElementNode ("img", attrs, _, _) ->
            selectSourceWithDensity (currentEnvironment ()) attrs (pictureSources img)
        | _ -> None

    let selectForNode (img: MutableDom.DomNode) : string option =
        match selectWithDensityForNode img with
        | Some (u, _) -> Some u
        | None -> None

    /// The box attribute that carries the selected density to layout.
    let densityAttr = "__browser-image-density"

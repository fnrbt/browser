/// Script-free documents owned by the engine, including their resource discovery and layout state.
module Browser.VmDocument

open Browser

/// Operations on bytes and opaque host resources. None may call back into the VM.
type Host = {
    Resolve: string -> string -> string
    Fetch: string -> Result<string * string, string>
    FontFace: string -> string -> int -> bool -> unit
}

type Document = {
    Root: MutableDom.DomNode
    Sheet: CssParser.StyleSheet
    Title: string
    QuirksMode: int
    Refresh: (float * string) option
    Iframes: Map<string, Result<PaintHost.IframeDocument, string>>
    mutable Cache: IncrementalLayout.LayoutCache
    mutable LayoutPass: int
    mutable LastScale: float
    mutable AwaitingResources: bool
    mutable Layout: IncrementalLayout.MLayoutBox option
    mutable ViewWidth: float
    mutable ViewHeight: float
    mutable ScrollX: float
    mutable ScrollY: float
    mutable Hovered: MutableDom.DomNode option
    mutable Focused: MutableDom.DomNode option
    mutable Active: MutableDom.DomNode option
    mutable PressedLink: MutableDom.DomNode option
    mutable Selection: Selection.SelectionRange option
    mutable Selecting: bool
    mutable Dragged: bool
    mutable DownX: float
    mutable DownY: float
    Nodes: Map<MutableDom.NodeId, MutableDom.DomNode>
}

let private attr name attrs = attrs |> List.tryPick (fun (k, v) -> if k = name then Some v else None)

let private executableScript attrs =
    let kind = attr "type" attrs |> Option.defaultValue "" |> fun s -> s.Trim().ToLowerInvariant()
    let kind = (kind.Split([| ';' |])).[0].Trim()
    kind = "" || kind = "module" || kind = "text/javascript" || kind = "application/javascript"
    || kind = "application/ecmascript" || kind = "text/ecmascript" || kind = "text/jscript"
    || kind = "text/livescript" || kind = "text/javascript1.0" || kind = "text/javascript1.1"
    || kind = "text/javascript1.2" || kind = "text/javascript1.3" || kind = "text/javascript1.4"
    || kind = "text/javascript1.5" || kind = "application/x-javascript" || kind = "text/x-javascript"

let rec private refusal node =
    match node with
    | Dom.Element ("template", _, _, _) -> None
    | Dom.Element (tag, _, attrs, children) ->
        if tag = "script" && executableScript attrs
           && ((attr "src" attrs).IsSome || (children |> List.exists (function Dom.Text s -> not (System.String.IsNullOrWhiteSpace s) | _ -> false))) then
            Some "executable script"
        elif tag = "meta"
             && (attr "http-equiv" attrs |> Option.defaultValue "" |> fun s -> s.Trim().ToLowerInvariant()) = "refresh"
             && (attr "content" attrs |> Option.defaultValue "" |> fun s -> s.ToLowerInvariant().Contains("javascript:")) then
            Some "executable script attribute"
        elif tag = "iframe" && (attr "srcdoc" attrs).IsSome then Some "unsupported iframe srcdoc"
        elif attrs |> List.exists (fun (key, value) ->
            let key = key.ToLowerInvariant()
            (key.StartsWith("on") && key.Length > 2)
            || ((key = "href" || key = "src" || key = "action" || key = "formaction" || key = "xlink:href")
                && value.TrimStart().ToLowerInvariant().StartsWith("javascript:"))) then
            Some "executable script attribute"
        else children |> List.tryPick refusal
    | _ -> None

let rec private baseHref node =
    match node with
    | Dom.Element ("template", _, _, _) -> None
    | Dom.Element ("base", _, attrs, _) -> attr "href" attrs
    | Dom.Element (_, _, _, children) -> children |> List.tryPick baseHref
    | _ -> None

let rec private refresh node =
    match node with
    | Dom.Element ("template", _, _, _) -> None
    | Dom.Element ("meta", _, attrs, _) ->
        let equiv = attr "http-equiv" attrs |> Option.defaultValue "" |> fun s -> s.Trim().ToLowerInvariant()
        match equiv, attr "content" attrs with
        | "refresh", Some content ->
            let separator = content.IndexOf(";")
            let separator = if separator < 0 then content.IndexOf(",") else separator
            if separator < 0 then None
            else
                let delay = content.Substring(0, separator).Trim()
                let rest = content.Substring(separator + 1).Trim()
                let equals = rest.IndexOf("=")
                if equals < 0 || rest.Substring(0, equals).Trim().ToLowerInvariant() <> "url" then None
                else
                    match System.Double.TryParse delay with
                    | true, seconds when seconds >= 0.0 && seconds <= 5.0 ->
                        let target = rest.Substring(equals + 1).Trim().Trim([| '\''; '"' |])
                        if target = "" then None else Some (seconds, target)
                    | _ -> None
        | _ -> None
    | Dom.Element (_, _, _, children) -> children |> List.tryPick refresh
    | _ -> None

let rec private title node =
    match node with
    | Dom.Element ("title", _, _, children) ->
        Some (children |> List.choose (function Dom.Text s -> Some s | _ -> None) |> String.concat "")
    | Dom.Element ("template", _, _, _) -> None
    | Dom.Element (_, _, _, children) -> children |> List.tryPick title
    | _ -> None

let rec private resolveDom (host: Host) baseUrl node =
    match node with
    | Dom.Element (tag, ns, attrs, children) ->
        let attrs = attrs |> List.map (fun (key, value) ->
            if (tag = "img" && key = "src") || (tag = "iframe" && key = "src")
               || (tag = "a" && key = "href" && not (value.StartsWith("#"))) then
                key, host.Resolve baseUrl value
            elif (tag = "img" || tag = "source") && key = "srcset" then
                key, ImageSource.mapSrcsetUrls (host.Resolve baseUrl) value
            elif key = "style" then key, CssParser.CssScan.rewriteUrls (host.Resolve baseUrl) value
            else key, value)
        Dom.Element (tag, ns, attrs, children |> List.map (resolveDom host baseUrl))
    | _ -> node

let private wrapImport (rule: CssParser.ImportRule) items =
    let layered =
        match rule.Layer with
        | None -> items
        | Some CssParser.AnonymousImportLayer -> [ CssParser.LayerRule { Name = None; Items = items } ]
        | Some (CssParser.NamedImportLayer name) -> [ CssParser.LayerRule { Name = Some name; Items = items } ]
    match rule.MediaQuery with
    | Some media when media.Trim() <> "" -> [ CssParser.MediaRule { Query = media; Items = layered } ]
    | _ -> layered

let rec private parseSheet (host: Host) baseUrl visited text =
    let text = CssParser.CssScan.rewriteUrls (host.Resolve baseUrl) text
    CssParser.parse text
    |> List.collect (function
        | CssParser.ImportRule rule ->
            let url = host.Resolve baseUrl rule.Url
            if List.contains url visited then []
            else
                match host.Fetch url with
                | Error _ -> []
                | Ok (source, effective) -> parseSheet host effective (url :: visited) source |> wrapImport rule
        | item -> [ item ])

let private sheetSources node =
    let rec walk node =
        match node with
        | Dom.Element ("template", _, _, _) -> []
        | Dom.Element ("style", _, attrs, children) ->
            let css = children |> List.choose (function Dom.Text t -> Some t | _ -> None) |> String.concat "\n"
            [ Choice1Of2 (css, attr "media" attrs) ]
        | Dom.Element ("link", _, attrs, _) ->
            let rel = attr "rel" attrs |> Option.defaultValue "" |> fun s -> s.ToLowerInvariant().Split([| ' '; '\t'; '\r'; '\n' |])
            match attr "href" attrs with
            | Some href when Array.contains "stylesheet" rel && not (attrs |> List.exists (fun (k, _) -> k = "disabled")) ->
                [ Choice2Of2 (href, attr "media" attrs) ]
            | _ -> []
        | Dom.Element (_, _, _, children) -> children |> List.collect walk
        | _ -> []
    walk node

let private stylesheet (host: Host) baseUrl dom =
    let wrap (media: string option) items =
        match media with
        | Some m when m.Trim() <> "" && m.Trim().ToLowerInvariant() <> "all" ->
            [ CssParser.MediaRule { Query = m; Items = items } ]
        | _ -> items
    let sources = sheetSources dom |> List.collect (function
        | Choice1Of2 (text, media) -> parseSheet host baseUrl [] text |> wrap media
        | Choice2Of2 (href, media) ->
            let url = host.Resolve baseUrl href
            match host.Fetch url with
            | Ok (text, effective) -> parseSheet host effective [url] text |> wrap media
            | Error _ -> [])
    CssParser.parse UserAgentCss.css @ sources

let rec private allFontFaces sheet =
    sheet |> List.collect (function
        | CssParser.MediaRule m -> allFontFaces m.Items
        | CssParser.LayerRule l -> allFontFaces l.Items
        | CssParser.SupportsRule s -> allFontFaces s.Items
        | x -> Cascade.extractFontFaces [ x ])

let private registerFonts host sheet =
    for face in allFontFaces sheet do
        let urls = Cascade.extractFontUrls face.Src |> List.filter (fun u -> Cascade.fontUrlPriority u < 30) |> List.sortBy Cascade.fontUrlPriority
        match urls with
        | url :: _ ->
            let weights = [ face.Weight; face.WeightMax; 400; 700 ] |> List.filter (fun w -> w >= face.Weight && w <= face.WeightMax) |> List.distinct
            for weight in weights do host.FontFace url face.Family weight (face.Style = "italic")
        | [] -> ()

let private iframeSources dom =
    let rec walk node =
        match node with
        | Dom.Element ("template", _, _, _) -> []
        | Dom.Element ("iframe", _, attrs, _) -> attr "src" attrs |> Option.toList
        | Dom.Element (_, _, _, children) -> children |> List.collect walk
        | _ -> []
    walk dom

/// Parse and classify before constructing any state or requesting page subresources.
let create (host: Host) url html : Result<Document, string> =
    let rec prepare url html visited =
        let rawDom, quirks = HtmlParser.parseStaticVmDocument html
        match refusal rawDom with
        | Some reason -> Error (reason + " in " + url)
        | None ->
            let baseUrl = baseHref rawDom |> Option.map (host.Resolve url) |> Option.defaultValue url
            let dom = resolveDom host baseUrl rawDom
            let rec frames pending cache =
                match pending with
                | [] -> Ok cache
                | frameUrl :: rest when List.contains frameUrl visited || Map.containsKey frameUrl cache -> frames rest cache
                | frameUrl :: rest ->
                    match host.Fetch frameUrl with
                    | Error e -> frames rest (Map.add frameUrl (Error e) cache)
                    | Ok (body, effective) ->
                        match prepare effective body (frameUrl :: visited) with
                        | Error e -> Error e
                        | Ok (frameSheet, frameDom, frameQuirks, descendants) ->
                            let entry: PaintHost.IframeDocument =
                                { Dom = frameDom; Css = ""; Sheet = Some frameSheet; QuirksMode = frameQuirks }
                            let merged = Map.fold (fun m k v -> Map.add k v m) cache descendants |> Map.add frameUrl (Ok entry)
                            frames rest merged
            match frames (iframeSources dom) Map.empty with
            | Error e -> Error e
            | Ok iframes ->
                let sheet = stylesheet host baseUrl dom
                registerFonts host sheet
                Ok (sheet, dom, quirks, iframes)
    match prepare url html [url] with
    | Error e -> Error e
    | Ok (sheet, dom, quirks, frames) ->
        let baseUrl = baseHref dom |> Option.map (host.Resolve url) |> Option.defaultValue url
        let refresh = refresh dom |> Option.map (fun (delay, target) -> delay, host.Resolve baseUrl target)
        let root = MutableDom.fromDomNode (MutableDom.createFactory ()) dom
        let rec index nodes (node: MutableDom.DomNode) =
            node.children |> List.fold index (Map.add node.id node nodes)
        Ok { Root = root
             Sheet = sheet; Title = title dom |> Option.defaultValue ""; QuirksMode = quirks; Refresh = refresh; Iframes = frames
             Cache = Map.empty; LayoutPass = 0; LastScale = 0.0; AwaitingResources = false
             Layout = None; ViewWidth = 0.0; ViewHeight = 0.0; ScrollX = 0.0; ScrollY = 0.0
             Hovered = None; Focused = None; Active = None; PressedLink = None
             Selection = None; Selecting = false; Dragged = false; DownX = 0.0; DownY = 0.0
             Nodes = index Map.empty root }

let layout (doc: Document) width height =
    let ctx = { Units.Context.defaults with ViewportWidth = width; ViewportHeight = height; QuirksMode = doc.QuirksMode }
    let previousPass = IncrementalLayout.captureLayoutPass()
    IncrementalLayout.restoreLayoutPass doc.LayoutPass
    try
        let box, cache, _, _ = IncrementalLayout.layoutRootOptimized doc.Root width height doc.Sheet ctx doc.Cache (IncrementalLayout.createStats ())
        doc.Cache <- cache
        doc.LayoutPass <- IncrementalLayout.captureLayoutPass()
        box
    finally
        IncrementalLayout.restoreLayoutPass previousPass

// Layout coordinates are local to the parent, exactly as in Paint.paintBoxWithContext.
// The traversal follows painter stacking order and visits overflow-visible descendants
// even when the parent itself does not contain the point.
let private hit (doc: Document) vx vy =
    let px, py = vx + doc.ScrollX, vy + doc.ScrollY
    let mutable target: MutableDom.DomNode option = None
    let mutable textHit: Selection.TextPosition option = None
    let mutable offsets: Map<int, int> = Map.empty
    let mutable nearestDistance = System.Double.MaxValue
    let mutable nearestText: Selection.TextPosition option = None
    let mutable localDistance = System.Double.MaxValue
    let mutable localText: Selection.TextPosition option = None
    let rec withinTarget (node: MutableDom.DomNode) =
        match target with
        | Some owner when owner.id = node.id -> true
        | Some _ ->
            match node.parent with Some parent -> withinTarget parent | None -> false
        | None -> false
    let rec walk ax ay fixedAncestor clipped px py (box: IncrementalLayout.MLayoutBox) =
        if box.style.Display <> Style.DisplayNone then
            let fixedHere = box.style.Position = Style.Fixed && not fixedAncestor
            let x, y = ax + box.x, ay + box.y
            let mutable hx = px - (if fixedHere then doc.ScrollX else 0.0)
            let mutable hy = py - (if fixedHere then doc.ScrollY else 0.0)
            let mutable invertible = true
            let visible = box.style.Visibility <> Some Style.VisibilityHidden && box.style.Visibility <> Some Style.VisibilityCollapse
            if visible then
                match box.style.Transform with
                | Some transforms ->
                    let oxPct, oyPct = box.style.TransformOrigin |> Option.defaultValue (50.0, 50.0)
                    let ox, oy = x + box.width * oxPct / 100.0, y + box.height * oyPct / 100.0
                    hx <- hx - ox; hy <- hy - oy
                    for transform in transforms do
                        match transform with
                        | Style.Translate (tx, ty) | Style.Translate3d (tx, ty, _) -> hx <- hx - tx; hy <- hy - ty
                        | Style.TranslatePercent (tx, ty) -> hx <- hx - box.width * tx / 100.0; hy <- hy - box.height * ty / 100.0
                        | Style.Scale (sx, sy) | Style.Scale3d (sx, sy, _) ->
                            if sx = 0.0 || sy = 0.0 then invertible <- false
                            else hx <- hx / sx; hy <- hy / sy
                        | Style.Rotate degrees ->
                            let angle = degrees * System.Math.PI / 180.0
                            let c, s = System.Math.Cos angle, System.Math.Sin angle
                            let nx, ny = c * hx + s * hy, -s * hx + c * hy
                            hx <- nx; hy <- ny
                        | Style.Skew (sx, sy) ->
                            let a = System.Math.Tan (sx * System.Math.PI / 180.0)
                            let b = System.Math.Tan (sy * System.Math.PI / 180.0)
                            let det = 1.0 - a * b
                            if det = 0.0 then invertible <- false
                            else
                                let nx, ny = (hx - a * hy) / det, (hy - b * hx) / det
                                hx <- nx; hy <- ny
                        | Style.Matrix (a, b, c, d, e, f) ->
                            let det = a * d - b * c
                            if det = 0.0 then invertible <- false
                            else
                                let tx, ty = hx - e, hy - f
                                let nx, ny = (d * tx - c * ty) / det, (a * ty - b * tx) / det
                                hx <- nx; hy <- ny
                        | Style.Perspective _ -> ()
                    hx <- hx + ox; hy <- hy + oy
                | None -> ()
            let px, py = hx, hy
            let clipped = clipped || not invertible
            let inside = px >= x && px < x + box.width && py >= y && py < y + box.height
            let mutable start = 0
            if box.tag = "text" && box.nodeId > 0 then
                match box.text, Map.tryFind box.nodeId doc.Nodes with
                | Some fragment, Some node ->
                    match node.kind with
                    | MutableDom.TextNode original ->
                        let previous = Map.tryFind box.nodeId offsets |> Option.defaultValue 0
                        if fragment.Length > 0 && previous <= original.Length then
                            let found = original.Substring(previous).IndexOf(fragment, System.StringComparison.Ordinal)
                            start <- if found >= 0 then previous + found else previous
                        else start <- previous
                        offsets <- Map.add box.nodeId (min original.Length (start + fragment.Length)) offsets
                    | _ -> ()
                | _ -> ()
            // Visibility affects this box, but descendants can restore it.
            let acceptsPointer = box.style.PointerEvents <> Some "none" && visible
            if not clipped && inside && box.nodeId > 0 && acceptsPointer then
                match Map.tryFind box.nodeId doc.Nodes with
                | Some node ->
                    target <- Some node
                    textHit <- None
                    localDistance <- System.Double.MaxValue
                    localText <- None
                | None -> ()
            if not clipped && acceptsPointer && box.style.UserSelect <> Some "none" && box.tag = "text" && box.nodeId > 0 then
                match box.text with
                | Some text when text.Length > 0 ->
                    let dx = if px < x then x - px elif px > x + box.width then px - x - box.width else 0.0
                    let dy = if py < y then y - py elif py > y + box.height then py - y - box.height else 0.0
                    let distance = dx + dy * 2.0
                    // Prefer the element under the pointer over geometrically closer
                    // text in an unrelated column or fixed-position sibling.
                    let local =
                        doc.Selecting && (Map.tryFind box.nodeId doc.Nodes |> Option.exists withinTarget)
                    if inside || (doc.Selecting && (distance < nearestDistance || (local && distance < localDistance))) then
                        let glyphs = PaintHost.glyphsForStyle box.style text
                        let spacing = box.style.LetterSpacing |> Option.defaultValue 0.0
                        let mutable offset = text.Length
                        for glyph in glyphs do
                            let midpoint = glyph.XOffset + float glyph.Cluster * spacing + (glyph.Advance + spacing) / 2.0
                            if px - x < midpoint && glyph.Cluster < offset then offset <- glyph.Cluster
                        let position: Selection.TextPosition = { NodeId = box.nodeId; CharOffset = start + max 0 (min text.Length offset) }
                        if inside then textHit <- Some position
                        if distance < nearestDistance then nearestDistance <- distance; nearestText <- Some position
                        if local && distance < localDistance then localDistance <- distance; localText <- Some position
                | _ -> ()
            let clip =
                match box.style.OverflowX, box.style.OverflowY with
                | Some Style.Hidden, _ | _, Some Style.Hidden
                | Some Style.Scroll, _ | _, Some Style.Scroll
                | Some Style.Auto, _ | _, Some Style.Auto
                | Some Style.Clip, _ | _, Some Style.Clip -> true
                | _ -> false
            let border = box.style.BoxModel.Border
            let padding = box.style.BoxModel.Padding
            let isClip = box.style.OverflowX = Some Style.Clip || box.style.OverflowY = Some Style.Clip
            let clipBox = if isClip then box.style.OverflowClipBox |> Option.defaultValue Style.ClipPaddingBox else Style.ClipPaddingBox
            let margin = if isClip then box.style.OverflowClipMargin |> Option.defaultValue 0.0 else 0.0
            let left, top, right, bottom =
                match clipBox with
                | Style.ClipBorderBox -> 0.0, 0.0, 0.0, 0.0
                | Style.ClipPaddingBox -> border.Left.Width, border.Top.Width, border.Right.Width, border.Bottom.Width
                | Style.ClipContentBox -> border.Left.Width + padding.Left, border.Top.Width + padding.Top, border.Right.Width + padding.Right, border.Bottom.Width + padding.Bottom
            let inClip = px >= x + left - margin && px < x + box.width - right + margin
                         && py >= y + top - margin && py < y + box.height - bottom + margin
            let childClipped = clipped || (clip && not inClip)
            let bucket (child: IncrementalLayout.MLayoutBox) =
                if child.style.Position = Style.Static then 0
                else
                    match child.style.ZIndex with Some z when z < 0 -> -1 | Some z when z > 0 -> 1 | _ -> 0
            if box.children |> List.exists (fun child -> bucket child <> 0) then
                let ordered = box.children |> List.mapi (fun i child -> i, child)
                              |> List.sortBy (fun (i, child) -> bucket child, (if bucket child = 0 then 0 else child.style.ZIndex |> Option.defaultValue 0), i)
                for _, child in ordered do walk x y (fixedAncestor || fixedHere) childClipped px py child
            else
                for child in box.children do walk x y (fixedAncestor || fixedHere) childClipped px py child
    match doc.Layout with Some root -> walk 0.0 0.0 false false px py root | None -> ()
    target, (if textHit.IsSome then textHit
             elif doc.Selecting then if localText.IsSome then localText else nearestText
             else None)

let private sameNode a b =
    match a, b with Some (x: MutableDom.DomNode), Some (y: MutableDom.DomNode) -> x.id = y.id | None, None -> true | _ -> false

let rec private link node =
    match node with
    | None -> None
    | Some (n: MutableDom.DomNode) ->
        match n.kind with
        | MutableDom.ElementNode ("a", attrs, _, _) when Map.containsKey "href" attrs -> Some n
        | _ -> link n.parent

let private href node =
    node |> Option.bind (fun n -> MutableDom.getAttribute n "href") |> Option.defaultValue ""

let private focusable (node: MutableDom.DomNode) =
    match node.kind with
    | MutableDom.ElementNode (tag, attrs, _, _) ->
        if Map.containsKey "disabled" attrs then false
        else
            match Map.tryFind "tabindex" attrs with
            | Some value -> match System.Int32.TryParse value with true, n -> n >= 0 | _ -> false
            | None ->
                (tag = "a" && Map.containsKey "href" attrs)
                || tag = "button" || tag = "select" || tag = "textarea"
                || (tag = "input" && (Map.tryFind "type" attrs |> Option.defaultValue "" |> fun t -> t.ToLowerInvariant()) <> "hidden")
    | _ -> false

let private focusTarget node =
    let rec find n =
        match n with
        | Some (v: MutableDom.DomNode) when focusable v ||
            (MutableDom.getAttribute v "tabindex" |> Option.exists (fun value ->
                match System.Int32.TryParse value with true, _ -> (MutableDom.getAttribute v "disabled").IsNone | _ -> false)) -> Some v
        | Some v -> find v.parent
        | None -> None
    find node

let private setFocus (doc: Document) node =
    if sameNode doc.Focused node then false
    else
        doc.Focused |> Option.iter (fun n -> MutableDom.setFocused n false)
        node |> Option.iter (fun n -> MutableDom.setFocused n true)
        doc.Focused <- node
        true

let private setHover (doc: Document) node =
    if sameNode doc.Hovered node then false
    else
        let rec change value n =
            match n with
            | Some (v: MutableDom.DomNode) -> MutableDom.setHovered v value; change value v.parent
            | None -> ()
        change false doc.Hovered
        change true node
        doc.Hovered <- node
        true

let private fragmentPosition (doc: Document) fragment =
    let mutable found = None
    let rec walk ax ay (box: IncrementalLayout.MLayoutBox) =
        let x, y = ax + box.x, ay + box.y
        if found.IsNone && box.nodeId > 0 then
            match Map.tryFind box.nodeId doc.Nodes with
            | Some node when MutableDom.getAttribute node "id" = Some fragment || MutableDom.getAttribute node "name" = Some fragment -> found <- Some y
            | _ -> ()
        for child in box.children do walk x y child
    match doc.Layout with Some root -> walk 0.0 0.0 root | None -> ()
    found

let input (doc: Document) event : VmWire.InputResult =
    let mutable handled, layoutDirty, paintDirty = false, false, false
    let mutable hoveredLink = href (link doc.Hovered)
    let mutable navigate, scroll, clipboard = None, None, None
    let changed state = if state then layoutDirty <- true; paintDirty <- true
    let activate node =
        let url = href node
        if url <> "" then
            if url.StartsWith("#") then
                if url.Length = 1 then scroll <- Some 0.0
                else scroll <- fragmentPosition doc (url.Substring(1))
            else navigate <- Some url
    let rec activeChain value (node: MutableDom.DomNode) =
        MutableDom.setActive node value
        match node.parent with
        | Some parent -> activeChain value parent
        | None -> ()
    let clearActive () =
        match doc.Active with
        | Some n -> activeChain false n; doc.Active <- None; changed true
        | None -> ()
    let updateDrag x y text =
        if abs (x - doc.DownX) > 2.0 || abs (y - doc.DownY) > 2.0 then doc.Dragged <- true
        match doc.Selection, text with
        | Some selection, Some pos when doc.Selecting && selection.Focus <> pos ->
            doc.Selection <- Some { selection with Focus = pos }; paintDirty <- true
        | _ -> ()
    match event with
    | VmWire.LinkAt (x, y) ->
        let node, _ = hit doc x y
        hoveredLink <- href (link node)
    | VmWire.PointerMove (x, y) ->
        let node, text = hit doc x y
        changed (setHover doc node)
        hoveredLink <- href (link node)
        if doc.Selecting then updateDrag x y text
        handled <- node.IsSome || doc.Selecting
    | VmWire.PointerDown (x, y) ->
        let node, text = hit doc x y
        changed (setHover doc node)
        changed (setFocus doc (focusTarget node))
        clearActive ()
        doc.Active <- node
        node |> Option.iter (fun n -> activeChain true n; changed true)
        doc.PressedLink <- link node
        doc.DownX <- x; doc.DownY <- y; doc.Dragged <- false
        let old = doc.Selection
        doc.Selection <- text |> Option.map (fun pos -> { Selection.Anchor = pos; Focus = pos })
        doc.Selecting <- text.IsSome
        if old <> doc.Selection then paintDirty <- true
        hoveredLink <- href (link node)
        handled <- node.IsSome
    | VmWire.PointerUp (x, y) ->
        let node, text = hit doc x y
        if doc.Selecting then updateDrag x y text
        doc.Selecting <- false
        clearActive ()
        let target = link node
        if not doc.Dragged && doc.PressedLink.IsSome && sameNode doc.PressedLink target then activate target
        doc.PressedLink <- None
        hoveredLink <- href target
        handled <- node.IsSome || navigate.IsSome || scroll.IsSome
    | VmWire.PointerLeave ->
        changed (setHover doc None)
        hoveredLink <- ""
    | VmWire.Blur ->
        changed (setHover doc None)
        changed (setFocus doc None)
        clearActive ()
        doc.Selecting <- false; doc.PressedLink <- None; hoveredLink <- ""
    | VmWire.CopySelection ->
        match doc.Selection with
        | Some selection ->
            let text = Browser.Selection.extractText doc.Root (Browser.Selection.normalize doc.Root selection)
            if text <> "" then clipboard <- Some text; handled <- true
        | None -> ()
    | VmWire.KeyDown (key, shift, ctrl) ->
        if key = "Tab" && not ctrl then
            let rec collect (node: MutableDom.DomNode) =
                match Map.tryFind node.id doc.Cache with
                | None -> []
                | Some entry when entry.box.style.Display = Style.DisplayNone -> []
                | Some entry ->
                    let visibility = entry.box.style.Visibility
                    let visible = visibility <> Some Style.VisibilityHidden && visibility <> Some Style.VisibilityCollapse
                    (if visible && focusable node then [node] else []) @ (node.children |> List.collect collect)
            let nodes =
                collect doc.Root
                |> List.mapi (fun i node ->
                    let tab = MutableDom.getAttribute node "tabindex" |> Option.defaultValue "0"
                    let rank = match System.Int32.TryParse tab with true, n when n > 0 -> n | _ -> System.Int32.MaxValue
                    rank, i, node)
                |> List.sortBy (fun (rank, i, _) -> rank, i)
                |> List.map (fun (_, _, node) -> node)
            if not nodes.IsEmpty then
                let index = nodes |> List.tryFindIndex (fun n -> sameNode (Some n) doc.Focused)
                let count = List.length nodes
                let next =
                    match index with
                    | None -> if shift then count - 1 else 0
                    | Some i -> if shift then (i + count - 1) % count else (i + 1) % count
                changed (setFocus doc (Some (List.item next nodes)))
                handled <- true
        elif key = "Enter" then
            let target = link doc.Focused
            if target.IsSome then activate target; handled <- true
    { Handled = handled; LayoutDirty = layoutDirty; PaintDirty = paintDirty; HoveredLink = hoveredLink
      Navigate = navigate; ScrollY = scroll; Clipboard = clipboard }

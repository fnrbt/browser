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
    mutable LastScale: float
    mutable AwaitingResources: bool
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
        Ok { Root = MutableDom.fromDomNode (MutableDom.createFactory ()) dom
             Sheet = sheet; Title = title dom |> Option.defaultValue ""; QuirksMode = quirks; Refresh = refresh; Iframes = frames
             Cache = Map.empty; LastScale = 0.0; AwaitingResources = false }

let layout (doc: Document) width height =
    let ctx = { Units.Context.defaults with ViewportWidth = width; ViewportHeight = height; QuirksMode = doc.QuirksMode }
    let box, cache, _, _ = IncrementalLayout.layoutRootOptimized doc.Root width height doc.Sheet ctx doc.Cache (IncrementalLayout.createStats ())
    doc.Cache <- cache
    box

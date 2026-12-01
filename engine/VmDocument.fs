/// Live VM document: the parser, DOM, scripts and rendering share one mutable tree.
module Browser.VmDocument

open Browser
open Browser.MutableDom
open System.Collections.Generic
/// Operations on bytes and opaque host resources. None may call back into the VM.
type Host = {
    Resolve: string -> string -> string
    Fetch: string -> Result<string * string, string>
    /// Start independent stylesheet link requests together; Fetch consumes each result once.
    FetchSheets: string list -> unit
    FetchScript: string -> Result<(string * string) option, string>
    /// A web font's bytes and the host's handle for them (the host keeps them for raster).
    FontFace: string -> (int * byte[]) option
}

type ScriptStep =
    | RunScript of isModule: bool * source: string * effectiveUrl: string
    | WaitingResource
    | ParsingComplete

type ScriptJob = {
    Script: HtmlParser.PendingScript
    Module: bool
    Blocking: bool
    SourceUrl: string option
}
type ScriptCompletion =
    | ScriptPending
    | ScriptRunning
    | ScriptLoaded
    | ScriptFailed

type LifecycleEvent = {
    Target: DomNode option // None denotes the window.
    EventType: string
    Bubbles: bool
}



type Document = {
    Host: Host
    mutable Url: string
    Factory: NodeFactory
    DocumentNode: DomNode
    mutable Parser: HtmlParser.MutableParseState option
    mutable Root: DomNode
    mutable Sheet: CssParser.StyleSheet
    mutable Title: string
    mutable QuirksMode: int
    mutable Refresh: (float * string) option
    mutable Iframes: Map<string, Result<ResourceStore.IframeDocument, string>>
    /// The images and iframe documents layout and paint read; the host's completions arrive here.
    Resources: ResourceStore.Store
    /// The document's fonts: system answers and faces arrive here, web fonts register here.
    Fonts: Fonts.Store
    /// Web font bytes by URL (several weights can name one file).
    WebFontFaces: Dictionary<string, (int * byte[]) option>
    mutable Operations: Browser.JsValue option
    mutable CurrentScript: DomNode option
    mutable ReadyState: string
    mutable Cache: IncrementalLayout.LayoutCache
    mutable LayoutPass: int
    mutable LastScale: float
    mutable Layout: IncrementalLayout.MLayoutBox option
    /// Actual display:contents callbacks or injected subgrid tracks make selective image
    /// eviction unsafe for this document, including later layouts that hit its cache.
    mutable SelectiveImageUnsafe: bool
    mutable InvalidationVersion: int
    mutable ViewWidth: float
    mutable ViewHeight: float
    mutable ScrollX: float
    mutable ScrollY: float
    mutable Hovered: DomNode option
    mutable Focused: DomNode option
    mutable Active: DomNode option
    mutable PressedLink: DomNode option
    mutable PressedTarget: DomNode option
    mutable Selection: Selection.SelectionRange option
    mutable Selecting: bool
    mutable Dragged: bool
    mutable DownX: float
    mutable DownY: float
    mutable Nodes: Map<NodeId, DomNode>
    mutable BaseUrl: string
    mutable ParserFinished: bool
    mutable BlockingScript: ScriptJob option
    mutable RunningScript: ScriptJob option
    AsyncScripts: ResizeArray<ScriptJob>
    DeferredScripts: ResizeArray<ScriptJob>
    DynamicScripts: ResizeArray<ScriptJob>
    SeenScripts: HashSet<NodeId>
    ScriptStates: Dictionary<NodeId, ScriptCompletion>
    ScriptSources: Dictionary<string, Result<string * string, string>>
    StyleSources: Dictionary<string, Result<string * string, string>>
    IframeDescendants: Dictionary<string, Map<string, Result<ResourceStore.IframeDocument, string>>>
    /// The keys of the web font faces registered (Cascade.WebFontLoad.Key).
    RegisteredFonts: HashSet<string>
    mutable StyleKeys: (int * string * bool * string option) list
    LifecycleEvents: ResizeArray<LifecycleEvent>
    ResourceEvents: ResizeArray<LifecycleEvent>
    mutable ResumeParser: bool
    mutable DomContentLoaded: bool
    mutable PendingImages: DomNode list
    mutable PendingMedia: DomNode list
    mutable ResourcesDirty: bool
    mutable PendingStyles: bool
    mutable CopyBlocked: bool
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

let rec private iframeScriptDependency node =
    match node with
    | Dom.Element ("template", _, _, _) -> None
    | Dom.Element (tag, _, attrs, children) ->
        if tag = "script" && executableScript attrs
           && ((attr "src" attrs).IsSome || (children |> List.exists (function Dom.Text s -> not (System.String.IsNullOrWhiteSpace s) | _ -> false))) then
            Some "Executable iframe scripts require an iframe VM world"
        elif tag = "iframe" && (attr "srcdoc" attrs).IsSome then Some "Iframe srcdoc requires an iframe VM world"
        elif tag = "meta"
             && (attr "http-equiv" attrs |> Option.defaultValue "" |> fun s -> s.Trim().ToLowerInvariant()) = "refresh"
             && (attr "content" attrs |> Option.defaultValue "" |> fun s -> s.ToLowerInvariant().Contains("javascript:")) then
            Some "Executable iframe refresh requires an iframe VM world"
        elif attrs |> List.exists (fun (key, value) ->
            let key = key.ToLowerInvariant()
            (key.StartsWith("on") && key.Length > 2)
            || ((key = "href" || key = "src" || key = "action" || key = "formaction" || key = "xlink:href")
                && value.TrimStart().ToLowerInvariant().StartsWith("javascript:"))) then
            Some "Executable iframe attributes require an iframe VM world"
        else children |> List.tryPick iframeScriptDependency
    | _ -> None

let rec private baseHref node =
    match node with
    | Dom.Element ("template", _, _, _) -> None
    | Dom.Element ("base", _, attrs, _) -> attr "href" attrs
    | Dom.Element (_, _, _, children) -> children |> List.tryPick baseHref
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

let rec private parseSheetWith fetch (host: Host) baseUrl visited text =
    let text = CssParser.CssScan.rewriteUrls (host.Resolve baseUrl) text
    CssParser.parse text
    |> List.collect (function
        | CssParser.ImportRule rule ->
            let url = host.Resolve baseUrl rule.Url
            if List.contains url visited then []
            else
                match fetch url with
                | Error _ -> []
                | Ok (source, effective) -> parseSheetWith fetch host effective (url :: visited) source |> wrapImport rule
        | item -> [ item ])

let private parseSheet (host: Host) baseUrl visited text =
    parseSheetWith host.Fetch host baseUrl visited text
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
let private userAgentSheet = CssParser.parse UserAgentCss.css

/// Every sheet here begins with the user-agent sheet: its rules are of user-agent origin (an
/// author `a { color }` beats the UA's `a:link`). The cascade reads the count from Cascade, as
/// the .NET browser sets it for its documents.
let private useUserAgentOrigin () =
    Cascade.documentUaRuleCount <- userAgentSheet.Length
    Cascade.documentUserRuleCount <- 0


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
    userAgentSheet @ sources

let rec private allFontFaces sheet =
    sheet |> List.collect (function
        | CssParser.MediaRule m -> allFontFaces m.Items
        | CssParser.LayerRule l -> allFontFaces l.Items
        | CssParser.SupportsRule s -> allFontFaces s.Items
        | x -> Cascade.extractFontFaces [ x ])

/// The sheet's web fonts, as the .NET browser loads them (Cascade.webFontLoads: the order, one
/// face per family/weight/style and unicode-range), fetched now and registered in that order.
let private registerFonts (doc: Document) sheet =
    for load in Cascade.webFontLoads Some (allFontFaces sheet) do
        if doc.RegisteredFonts.Add load.Key then
            let loaded =
                match doc.WebFontFaces.TryGetValue load.Url with
                | true, known -> known
                | _ ->
                    let fetched = doc.Host.FontFace load.Url
                    doc.WebFontFaces.[load.Url] <- fetched
                    fetched
            match loaded with
            | Some (handle, bytes) ->
                Fonts.registerWebFontAt doc.Fonts load.Rank load.Family load.Weight load.Italic handle bytes |> ignore
            | None -> ()

let private iframeSources dom =
    let rec walk node =
        match node with
        | Dom.Element ("template", _, _, _) -> []
        | Dom.Element ("iframe", _, attrs, _) -> attr "src" attrs |> Option.toList
        | Dom.Element (_, _, _, children) -> children |> List.collect walk
        | _ -> []
    walk dom

let private fetchCached (cache: Dictionary<string, Result<string * string, string>>) (host: Host) url =
    match cache.TryGetValue url with
    | true, cached -> cached
    | _ ->
        let result = host.Fetch url
        if result <> Error "loading" then cache.[url] <- result
        result

/// Iframes still use the static painting path. Scripted frames remain an explicit resource error.
let rec private prepareIframe (host: Host) register url html visited =
    let raw, quirks = HtmlParser.parseStaticVmDocument html
    match iframeScriptDependency raw with
    | Some reason -> Error (reason + " in " + url)
    | None ->
        let baseUrl = baseHref raw |> Option.map (host.Resolve url) |> Option.defaultValue url
        let dom = resolveDom host baseUrl raw
        let sheet = stylesheet host baseUrl dom
        let rec frames sources found =
            match sources with
            | [] -> found
            | src :: rest ->
                let resolved = host.Resolve baseUrl src
                if List.contains resolved visited || Map.containsKey resolved found then frames rest found
                else
                    let result =
                        match host.Fetch resolved with
                        | Error error -> Error error
                        | Ok (source, effective) ->
                            match prepareIframe host register effective source (resolved :: visited) with
                            | Error error -> Error error
                            | Ok (childSheet, childDom, childQuirks, descendants) ->
                                let entry: ResourceStore.IframeDocument =
                                    { Dom = childDom; Css = ""; Sheet = Some childSheet; QuirksMode = childQuirks }
                                Ok (entry, descendants)
                    match result with
                    | Ok (entry, descendants) ->
                        let combined = Map.fold (fun acc key value -> Map.add key value acc) found descendants
                        frames rest (Map.add resolved (Ok entry) combined)
                    | Error error -> frames rest (Map.add resolved (Error error) found)
        let descendants = frames (iframeSources dom) Map.empty
        match descendants |> Map.toSeq |> Seq.tryPick (fun (_, status) ->
            match status with Error reason when reason.Contains("iframe VM world") -> Some reason | _ -> None) with
        | Some reason -> Error reason
        | None ->
            register sheet
            Ok (sheet, dom, quirks, descendants)

let private connected (doc: Document) (node: DomNode) =
    let rec ascend (current: DomNode) =
        if obj.ReferenceEquals(current, doc.DocumentNode) then true
        else match current.parent with Some parent -> ascend parent | None -> false
    ascend node

/// Refresh metadata by walking connected nodes, never freezing or retaining detached nodes.
let private refreshResourcesCore (doc: Document) =
    doc.Root <-
        doc.DocumentNode.children
        |> List.tryFind (fun node ->
            match node.kind with ElementNode ("html", _, _, _) -> true | _ -> false)
        |> Option.defaultValue doc.DocumentNode
    let mutable nodes = Map.empty
    let mutable baseHref = None
    let mutable title = None
    let mutable refresh = None
    let styles = ResizeArray<int * string * bool * string option>()
    let frames = ResizeArray<string>()
    let rec walk (node: DomNode) =
        nodes <- Map.add node.id node nodes
        match node.kind with
        | ElementNode ("template", _, _, _) -> ()
        | ElementNode (tag, attrs, _, _) ->
            if tag = "base" && baseHref.IsNone then baseHref <- Map.tryFind "href" attrs
            if tag = "img" && not (Map.containsKey node.id doc.Nodes)
               && not (doc.PendingImages |> List.exists (fun n -> n.id = node.id)) then
                doc.PendingImages <- node :: doc.PendingImages
            if tag = "title" && title.IsNone then title <- Some (MutableDom.getTextContent node)
            if tag = "style" then styles.Add(node.id, MutableDom.getTextContent node, false, Map.tryFind "media" attrs)
            if tag = "link" then
                let rel = Map.tryFind "rel" attrs |> Option.defaultValue ""
                if rel.Split([| ' '; '\t'; '\r'; '\n' |], System.StringSplitOptions.RemoveEmptyEntries)
                   |> Array.exists (fun part -> part.Equals("stylesheet", System.StringComparison.OrdinalIgnoreCase)) then
                    if not (Map.containsKey "disabled" attrs) then
                        match Map.tryFind "href" attrs with
                        | Some href -> styles.Add(node.id, href, true, Map.tryFind "media" attrs)
                        | None -> ()
            if tag = "meta" && refresh.IsNone &&
               (Map.tryFind "http-equiv" attrs |> Option.defaultValue "").Equals("refresh", System.StringComparison.OrdinalIgnoreCase) then
                match Map.tryFind "content" attrs with
                | Some content ->
                    let mutable separator = 0
                    while separator < content.Length && content.[separator] <> ';' && content.[separator] <> ',' do
                        separator <- separator + 1
                    if separator < content.Length then
                        let rest = content.Substring(separator + 1).Trim()
                        let equal = rest.IndexOf('=')
                        match System.Double.TryParse(content.Substring(0, separator).Trim()) with
                        | true, delay when delay >= 0.0 && delay <= 5.0 && equal > 0 &&
                                           rest.Substring(0, equal).Trim().Equals("url", System.StringComparison.OrdinalIgnoreCase) ->
                            let target = rest.Substring(equal + 1).Trim().Trim([| '\''; '"' |])
                            if target <> "" then refresh <- Some (delay, target)
                        | _ -> ()
                | None -> ()
            if tag = "iframe" then
                if Map.containsKey "srcdoc" attrs then
                    invalidOp "Unsupported iframe document: srcdoc requires an iframe VM world"
                match Map.tryFind "src" attrs with Some src -> frames.Add src | None -> ()
            for child in node.children do walk child
        | _ -> ()
    walk doc.DocumentNode
    doc.Nodes <- nodes
    let baseUrl = baseHref |> Option.map (doc.Host.Resolve doc.Url) |> Option.defaultValue doc.Url
    doc.Title <- title |> Option.defaultValue ""
    doc.Refresh <- refresh |> Option.map (fun (delay, target) -> delay, doc.Host.Resolve baseUrl target)
    let keys = List.ofSeq styles
    let mutable pendingResources = false
    if keys <> doc.StyleKeys || baseUrl <> doc.BaseUrl || doc.PendingStyles then
        doc.PendingStyles <- false
        let wrap media rules =
            match media with
            | Some m when m <> "" && m.ToLowerInvariant() <> "all" ->
                [ CssParser.MediaRule { Query = m; Items = rules } ]
            | _ -> rules
        let fetchSheet url =
            match fetchCached doc.StyleSources doc.Host url with
            | Error "loading" as pending ->
                doc.PendingStyles <- true
                pending
            | result -> result
        // Only already-discovered, uncached sibling links are independent. Keep imports on the
        // ordered parsing path: their URLs depend on the parent's effective response URL.
        let mutable linkCount = 0
        for _, _, isLink, _ in keys do
            if isLink then linkCount <- linkCount + 1
        let candidates = ResizeArray<string>()
        let resolvedLinks =
            if linkCount < 2 then None
            else
                let resolved = Dictionary<int, string>()
                let missing = HashSet<string>()
                for id, source, isLink, _ in keys do
                    if isLink then
                        let url = doc.Host.Resolve baseUrl source
                        resolved.[id] <- url
                        if not (doc.StyleSources.ContainsKey url) && missing.Add url then candidates.Add url
                Some resolved
        // Keep each group small enough that every prefetched body can complete even when an
        // earlier sheet imports a later sibling. A batch too large for the broker's wire
        // falls back to ordinary individual fetches, not a new stylesheet failure.
        let mutable nextBatch = 0
        let prefetchBatch () =
            let last = min candidates.Count (nextBatch + 8)
            let batch =
                [ for i in nextBatch .. last - 1 do
                    let url = candidates.[i]
                    if not (doc.StyleSources.ContainsKey url) then yield url ]
            nextBatch <- last
            let requestBytes =
                batch |> List.fold (fun size url -> size + 4L + int64 url.Length * 2L) 5L
            if List.length batch >= 2 && requestBytes < 16L * 1024L * 1024L - 4096L then
                doc.Host.FetchSheets batch
        if candidates.Count >= 2 then prefetchBatch ()
        let sheet =
            keys |> List.collect (fun (id, source, isLink, media) ->
                if isLink then
                    let url =
                        match resolvedLinks with
                        | Some resolved -> resolved.[id]
                        | None -> doc.Host.Resolve baseUrl source
                    if nextBatch < candidates.Count && candidates.[nextBatch] = url then prefetchBatch ()
                    match fetchSheet url with
                    | Ok (css, effective) -> parseSheetWith fetchSheet doc.Host effective [url] css |> wrap media
                    | Error _ -> []
                else parseSheetWith fetchSheet doc.Host baseUrl [] source |> wrap media)
        doc.Sheet <- userAgentSheet @ sheet
        registerFonts doc doc.Sheet
        doc.StyleKeys <- keys
        doc.Cache <- Map.empty
        doc.Layout <- None
    // Layout and JS share authored resource keys; switch their base before either can read them.
    if baseUrl <> doc.BaseUrl then
        for KeyValue(_, node) in nodes do
            match node.kind with
            | ElementNode ("img", _, _, _) ->
                node.imageRequestKey <- None
                if not (doc.PendingImages |> List.exists (fun n -> n.id = node.id)) then
                    doc.PendingImages <- node :: doc.PendingImages
            | _ -> ()
    ResourceStore.rebase doc.Resources baseUrl
    doc.BaseUrl <- baseUrl
    let mutable iframeMap = Map.empty
    let liveFrames = HashSet<string>()
    for src in frames do
        let url = doc.Host.Resolve baseUrl src
        liveFrames.Add url |> ignore
        match Map.tryFind url doc.Iframes with
        | Some (Error "loading") | None ->
            match doc.Host.Fetch url with
            | Error error ->
                if error = "loading" then pendingResources <- true
                iframeMap <- Map.add url (Error error) iframeMap
            | Ok (html, effective) ->
                match prepareIframe doc.Host (registerFonts doc) effective html [url; doc.Url] with
                | Error reason when reason.Contains("iframe VM world") ->
                    invalidOp ("Unsupported iframe document: " + reason)
                | Error error -> iframeMap <- Map.add url (Error error) iframeMap
                | Ok (sheet, dom, quirks, descendants) ->
                    let entry: ResourceStore.IframeDocument =
                        { Dom = dom; Css = ""; Sheet = Some sheet; QuirksMode = quirks }
                    doc.IframeDescendants.[url] <- descendants
                    if descendants |> Map.exists (fun _ value -> match value with Error "loading" -> true | _ -> false) then pendingResources <- true
                    iframeMap <- Map.fold (fun acc key value -> Map.add key value acc) iframeMap descendants
                    iframeMap <- Map.add url (Ok entry) iframeMap
        | Some cached ->
            match doc.IframeDescendants.TryGetValue url with
            | true, original ->
                let mutable descendants = original
                for KeyValue(childUrl, state) in original do
                    match state with
                    | Error "loading" ->
                        match doc.Host.Fetch childUrl with
                        | Error "loading" -> pendingResources <- true
                        | Error error -> descendants <- Map.add childUrl (Error error) descendants
                        | Ok (html, effective) ->
                            match prepareIframe doc.Host (registerFonts doc) effective html [childUrl; url; doc.Url] with
                            | Error reason when reason.Contains("iframe VM world") ->
                                invalidOp ("Unsupported iframe document: " + reason)
                            | Error error -> descendants <- Map.add childUrl (Error error) descendants
                            | Ok (sheet, dom, quirks, nested) ->
                                let entry: ResourceStore.IframeDocument =
                                    { Dom = dom; Css = ""; Sheet = Some sheet; QuirksMode = quirks }
                                descendants <- Map.fold (fun acc key value -> Map.add key value acc) descendants nested
                                descendants <- Map.add childUrl (Ok entry) descendants
                    | _ -> ()
                if descendants |> Map.exists (fun _ value -> match value with Error "loading" -> true | _ -> false) then pendingResources <- true
                doc.IframeDescendants.[url] <- descendants
                iframeMap <- Map.fold (fun acc key value -> Map.add key value acc) iframeMap descendants
            | _ -> ()
            iframeMap <- Map.add url cached iframeMap
    for key in doc.IframeDescendants.Keys |> Seq.toArray do
        if not (liveFrames.Contains key) then doc.IframeDescendants.Remove key |> ignore
    doc.Iframes <- iframeMap
    doc.Cache <- doc.Cache |> Map.filter (fun id _ -> Map.containsKey id nodes)
    doc.ResourcesDirty <- doc.PendingStyles || pendingResources

let refreshResources (doc: Document) =
    if doc.ResourcesDirty then refreshResourcesCore doc
/// History changes the document URL synchronously; a relative <base> and any
/// future resource URLs must resolve against the new URL in this same JS call.
let updateUrl (doc: Document) absoluteUrl =
    if doc.Url <> absoluteUrl then
        doc.Url <- absoluteUrl
        doc.ResourcesDirty <- true
        refreshResources doc


/// Begin with an unadvanced parser: install the JS world before the first parser mutation.
let create (host: Host) url html : Result<Document, string> =
    useUserAgentOrigin ()
    let factory = MutableDom.createFactory ()
    let parser = HtmlParser.startMutableDocument factory html
    let document = parser.DocumentNode
    Ok {
        Host = host; Url = url; Factory = factory; DocumentNode = document; Parser = Some parser
        Root = document; Sheet = userAgentSheet; Title = ""; QuirksMode = parser.Quirks
        Refresh = None; Iframes = Map.empty; Resources = ResourceStore.create (); Fonts = Fonts.create (); WebFontFaces = Dictionary(); Operations = None
        CurrentScript = None; ReadyState = "loading"
        Cache = Map.empty; LayoutPass = 0; LastScale = 0.0
        Layout = None; InvalidationVersion = 0; ViewWidth = 0.0; ViewHeight = 0.0; ScrollX = 0.0; ScrollY = 0.0
        Hovered = None; Focused = None; Active = None; PressedLink = None; PressedTarget = None
        Selection = None; Selecting = false; Dragged = false; DownX = 0.0; DownY = 0.0
        Nodes = Map.ofList [document.id, document]; BaseUrl = url
        ParserFinished = false; BlockingScript = None; RunningScript = None
        AsyncScripts = ResizeArray(); DeferredScripts = ResizeArray(); DynamicScripts = ResizeArray()
        SeenScripts = HashSet(); ScriptStates = Dictionary(); ScriptSources = Dictionary(); StyleSources = Dictionary()
        IframeDescendants = Dictionary(); RegisteredFonts = HashSet()
        StyleKeys = []; LifecycleEvents = ResizeArray(); ResourceEvents = ResizeArray()
        ResumeParser = false; DomContentLoaded = false
        PendingImages = []; PendingMedia = []; ResourcesDirty = true; PendingStyles = false; CopyBlocked = false
        SelectiveImageUnsafe = false }

let drainLifecycleEvents (doc: Document) =
    let events = List.ofSeq doc.LifecycleEvents
    doc.LifecycleEvents.Clear()
    events
let drainResourceEvents (doc: Document) =
    let events = List.ofSeq doc.ResourceEvents
    doc.ResourceEvents.Clear()
    events

let dispose (doc: Document) =
    doc.Factory.created <- None
    doc.Factory.hooks.record <- None
    doc.PendingImages <- []
    doc.PendingMedia <- []
    doc.Parser <- None
    doc.CurrentScript <- None
    doc.BlockingScript <- None
    doc.RunningScript <- None
    doc.AsyncScripts.Clear()
    doc.DeferredScripts.Clear()
    doc.DynamicScripts.Clear()
    doc.LifecycleEvents.Clear()
    doc.ResourceEvents.Clear()
    doc.Operations <- None
    doc.Nodes <- Map.empty
    doc.Cache <- Map.empty
    doc.Layout <- None
    doc.Iframes <- Map.empty
    ResourceStore.clear doc.Resources
    doc.IframeDescendants.Clear()
    doc.StyleSources.Clear()
    doc.ScriptSources.Clear()
    doc.ScriptStates.Clear()
    doc.SeenScripts.Clear()


let private changeReadyState (doc: Document) state =
    if doc.ReadyState <> state then
        doc.ReadyState <- state
        doc.LifecycleEvents.Add { Target = Some doc.DocumentNode; EventType = "readystatechange"; Bubbles = false }

let private scriptModule (script: HtmlParser.PendingScript) =
    script.Type |> Option.exists (fun t -> t.Trim().Equals("module", System.StringComparison.OrdinalIgnoreCase))

let private makeJob (doc: Document) blocking (script: HtmlParser.PendingScript) =
    doc.ScriptStates.[script.Node.id] <- ScriptPending
    { Script = script; Module = scriptModule script; Blocking = blocking
      SourceUrl = script.Src |> Option.map (doc.Host.Resolve doc.BaseUrl) }

let private scriptFromNode (node: DomNode) : HtmlParser.PendingScript =
    let property key = MutableDom.getAttribute node key
    { HtmlParser.PendingScript.Node = node
      Source = node.children |> List.choose (fun child ->
          match child.kind with TextNode text -> Some text | _ -> None) |> String.concat ""
      Src = property "src"; Type = property "type"
      Async = (property "async").IsSome; Defer = (property "defer").IsSome }

/// Dynamic classic inline scripts run at their insertion point, before append
/// returns. External and module scripts still enter the asynchronous scheduler.
let scriptAttached (doc: Document) (executeInline: string -> bool) (node: DomNode) =
    if connected doc node && not node.inertScript && not (doc.SeenScripts.Contains node.id) then
        match node.kind with
        | ElementNode ("script", _, _, _) ->
            let script = scriptFromNode node
            let kind = script.Type |> Option.defaultValue "" |> fun t -> t.Trim().Split(';').[0].Trim().ToLowerInvariant()
            if executableScript [ "type", kind ] && (script.Src.IsSome || script.Source <> "") then
                doc.SeenScripts.Add node.id |> ignore
                if script.Src.IsNone && kind <> "module" then
                    let enclosing = doc.CurrentScript
                    doc.CurrentScript <- Some node
                    doc.ScriptStates.[node.id] <- ScriptRunning
                    try
                        try
                            let succeeded = executeInline script.Source
                            doc.ScriptStates.[node.id] <- if succeeded then ScriptLoaded else ScriptFailed
                        with _ ->
                            doc.ScriptStates.[node.id] <- ScriptFailed
                            reraise ()
                    finally doc.CurrentScript <- enclosing
                else doc.DynamicScripts.Add(makeJob doc false script)
        | _ -> ()

/// A resource result may arrive at a checkpoint before any frame consumes it. Drop both the
/// rendered layout and its subtree cache so script geometry reads and the next frame see it.
/// Resource delivery itself does not change the DOM or require another resource refresh.
let invalidateResourceLayout (doc: Document) =
    doc.Layout <- None
    doc.Cache <- Map.empty

/// A decoded intrinsic size invalidates every width of each ancestor cached at the sizing
/// read. An unowned read or an actual hoisted-content/subgrid dependency keeps the old
/// full-clear behavior: those layout inputs are not safely keyed by a node's cache entry.
let invalidateIntrinsicImageLayout (doc: Document) (ids: HashSet<int>) : bool =
    if not doc.SelectiveImageUnsafe
       && not (doc.Layout |> Option.exists (fun box -> box.style.Display = Style.Contents)) then
        doc.Layout <- None
        for id in ids do doc.Cache <- Map.remove id doc.Cache
        true
    else
        invalidateResourceLayout doc
        false

let invalidate (doc: Document) (node: DomNode) =
    MutableDom.markDirty node
    doc.InvalidationVersion <- doc.InvalidationVersion + 1
    doc.Layout <- None
    doc.ResourcesDirty <- true

let writeDocument (doc: Document) html =
    match doc.RunningScript, doc.Parser with
    | Some script, Some parser when script.Blocking && not script.Module ->
        HtmlParser.writeMutableDocument parser html
    | _ -> invalidOp "document.write requires a running parser-blocking classic script"

let private scriptSource (doc: Document) (job: ScriptJob) =
    match job.SourceUrl with
    | None -> Ok (Some (job.Script.Source, doc.Url))
    | Some url ->
        match doc.ScriptSources.TryGetValue url with
        | true, Ok content -> Ok (Some content)
        | true, Error error -> Error error
        | _ ->
            match doc.Host.FetchScript url with
            | Ok (Some content) ->
                doc.ScriptSources.[url] <- Ok content
                Ok (Some content)
            | Ok None -> Ok None
            | Error error ->
                doc.ScriptSources.[url] <- Error error
                Error error
let private scriptFinished (doc: Document) (job: ScriptJob) success =
    doc.ScriptStates.[job.Script.Node.id] <- if success then ScriptLoaded else ScriptFailed
    if job.SourceUrl.IsSome || job.Module then
        doc.ResourceEvents.Add
            { Target = Some job.Script.Node
              EventType = (if success then "load" else "error")
              Bubbles = false }


let private startScript (doc: Document) (job: ScriptJob) source url =
    doc.ScriptStates.[job.Script.Node.id] <- ScriptRunning
    doc.RunningScript <- Some job
    doc.CurrentScript <- if job.Module then None else Some job.Script.Node
    RunScript (job.Module, source, url)

let scriptReadyState (doc: Document) (node: DomNode) =
    match doc.ScriptStates.TryGetValue node.id with
    | true, (ScriptLoaded | ScriptFailed) -> "complete"
    | _ -> "loading"

/// The parser resumes even if evaluation fails. Classic JS exceptions do not
/// turn a successfully fetched script into a resource error; module failures do.
let finishScript (doc: Document) executionSucceeded =
    match doc.RunningScript with
    | None -> invalidOp "No VM document script is running"
    | Some job ->
        doc.RunningScript <- None
        doc.CurrentScript <- None
        scriptFinished doc job (executionSucceeded || not job.Module)
        if job.Blocking then
            doc.BlockingScript <- None
            doc.ResumeParser <- true

let private tryQueue (doc: Document) (queue: ResizeArray<ScriptJob>) ordered =
    let mutable result = None
    let mutable index = 0
    while result.IsNone && index < queue.Count do
        let job = queue.[index]
        match scriptSource doc job with
        | Ok (Some (source, url)) ->
            queue.RemoveAt index
            result <- Some (startScript doc job source url)
        | Error error ->
            eprintfn "[vm-document] Script load failed: %s (%s)" (job.SourceUrl |> Option.defaultValue doc.Url) error
            scriptFinished doc job false
            queue.RemoveAt index
        | Ok None ->
            if ordered then index <- queue.Count else index <- index + 1
    result

let private handleParserStep (doc: Document) step =
    doc.QuirksMode <- match doc.Parser with Some parser -> parser.Quirks | None -> doc.QuirksMode
    doc.ResourcesDirty <- true
    refreshResources doc
    match step with
    | HtmlParser.Complete ->
        doc.ParserFinished <- true
        doc.Parser <- None
        changeReadyState doc "interactive"
    | HtmlParser.PausedScript script ->
        doc.SeenScripts.Add script.Node.id |> ignore
        doc.BlockingScript <- Some (makeJob doc true script)
    | HtmlParser.QueuedScript script ->
        doc.SeenScripts.Add script.Node.id |> ignore
        let job = makeJob doc false script
        if script.Async then doc.AsyncScripts.Add job else doc.DeferredScripts.Add job
        ignore (scriptSource doc job)
    | HtmlParser.ModuleScript script ->
        doc.SeenScripts.Add script.Node.id |> ignore
        let job = makeJob doc false script
        if script.Async then doc.AsyncScripts.Add job else doc.DeferredScripts.Add job
        ignore (scriptSource doc job)
/// Called after host resource polling; never advances the tokenizer or runs JS.
let resourceCheckpoint (doc: Document) =
    refreshResources doc
    if doc.ParserFinished && doc.BlockingScript.IsNone && doc.RunningScript.IsNone
       && doc.DeferredScripts.Count = 0 && doc.ResourceEvents.Count = 0
       && doc.LifecycleEvents.Count = 0 && not doc.DomContentLoaded then
        doc.DomContentLoaded <- true
        doc.LifecycleEvents.Add { Target = Some doc.DocumentNode; EventType = "DOMContentLoaded"; Bubbles = false }
    if doc.ParserFinished && doc.DomContentLoaded && doc.BlockingScript.IsNone
       && doc.RunningScript.IsNone && doc.AsyncScripts.Count = 0 && doc.DynamicScripts.Count = 0
       && doc.DeferredScripts.Count = 0 && doc.PendingImages.IsEmpty
       && doc.LifecycleEvents.Count = 0 && doc.ResourceEvents.Count = 0
       && not doc.ResourcesDirty && doc.ReadyState <> "complete" then
        changeReadyState doc "complete"
        doc.LifecycleEvents.Add { Target = None; EventType = "load"; Bubbles = false }


/// Advance production parsing and return the next runnable script or resource wait.
let advance (doc: Document) : ScriptStep =
    if doc.RunningScript.IsSome then invalidOp "Finish the current VM document script before advancing"
    refreshResources doc
    let mutable result: ScriptStep option = None
    let backgroundOrWait () =
        match tryQueue doc doc.AsyncScripts false with
        | Some script -> script
        | None ->
            match tryQueue doc doc.DynamicScripts false with
            | Some script -> script
            | None -> WaitingResource
    while result.IsNone && not doc.ParserFinished do
        match doc.BlockingScript with
        | Some job ->
            match scriptSource doc job with
            | Ok None -> result <- Some (backgroundOrWait ())
            | Ok (Some _) when doc.PendingStyles -> result <- Some (backgroundOrWait ())
            | Ok (Some (source, url)) -> result <- Some (startScript doc job source url)
            | Error error ->
                eprintfn "[vm-document] Script load failed: %s (%s)" (job.SourceUrl |> Option.defaultValue doc.Url) error
                scriptFinished doc job false
                doc.BlockingScript <- None
                doc.ResumeParser <- true
        | None ->
            let parser =
                match doc.Parser with
                | Some parser -> parser
                | None -> invalidOp "Parser state released before completion"
            let step =
                if doc.ResumeParser then
                    doc.ResumeParser <- false
                    HtmlParser.resumeMutableDocument parser
                else HtmlParser.advanceMutableDocument parser
            handleParserStep doc step
        refreshResources doc
        // A parser-blocking script has priority at its own pause point.
        if result.IsNone && doc.BlockingScript.IsNone then
            result <- tryQueue doc doc.DynamicScripts false
            if result.IsNone then result <- tryQueue doc doc.AsyncScripts false
    if result.IsNone then
        refreshResources doc
        result <- tryQueue doc doc.DynamicScripts false
    if result.IsNone then result <- tryQueue doc doc.AsyncScripts false
    if doc.ParserFinished then
        if result.IsNone then result <- tryQueue doc doc.DeferredScripts true
        resourceCheckpoint doc
    match result with
    | Some runnable -> runnable
    | None when doc.ParserFinished &&
                (doc.AsyncScripts.Count > 0 || doc.DeferredScripts.Count > 0 || doc.DynamicScripts.Count > 0 ||
                 not doc.PendingImages.IsEmpty || not doc.PendingMedia.IsEmpty ||
                 doc.LifecycleEvents.Count > 0 || doc.ResourceEvents.Count > 0 ||
                 doc.ReadyState <> "complete" || doc.ResourcesDirty) -> WaitingResource
    | None -> ParsingComplete

let layout (doc: Document) width height =
    refreshResources doc
    let ctx = { Units.Context.defaults with ViewportWidth = width; ViewportHeight = height; QuirksMode = doc.QuirksMode }
    let previousPass = IncrementalLayout.captureLayoutPass()
    IncrementalLayout.restoreLayoutPass doc.LayoutPass
    useUserAgentOrigin ()
    try
        let box, cache, _, _ =
            ResourceStore.withLayoutOwner doc.Resources doc.Root (fun () ->
                IncrementalLayout.layoutRootOptimized doc.Root width height doc.Sheet ctx doc.Cache (IncrementalLayout.createStats ()))
        doc.SelectiveImageUnsafe <-
            doc.SelectiveImageUnsafe || IncrementalLayout.selectiveImageUnsafeThisLayout ()
        doc.Cache <- cache
        doc.LayoutPass <- IncrementalLayout.captureLayoutPass()
        doc.Layout <- Some box
        doc.ViewWidth <- width
        doc.ViewHeight <- height
        box
    finally
        IncrementalLayout.restoreLayoutPass previousPass

let private ensureLayout (doc: Document) =
    refreshResources doc
    match doc.Layout with
    | Some box when not doc.Root.subtreeDirty -> box
    | _ -> layout doc (max 1.0 doc.ViewWidth) (max 1.0 doc.ViewHeight)

/// Layout coordinates are viewport-relative, backed by the current rendering boxes.
let layoutNode (doc: Document) (node: DomNode) : float * float * float * float =
    let root = ensureLayout doc
    if not (connected doc node) then 0.0, 0.0, 0.0, 0.0
    else
        let mutable found = None
        let rec visit ax ay (box: IncrementalLayout.MLayoutBox) =
            let x, y = ax + box.x, ay + box.y
            if box.nodeId = node.id then
                match found with
                | None -> found <- Some (x, y, x + box.width, y + box.height)
                | Some (left, top, right, bottom) ->
                    found <- Some (min left x, min top y, max right (x + box.width), max bottom (y + box.height))
            for child in box.children do visit x y child
        visit 0.0 0.0 root
        match found with
        | Some (left, top, right, bottom) ->
            let fixedPosition =
                Map.tryFind node.id doc.Cache
                |> Option.exists (fun entry -> entry.box.style.Position = Style.Fixed)
            let offsetX, offsetY = if fixedPosition then 0.0, 0.0 else doc.ScrollX, doc.ScrollY
            left - offsetX, top - offsetY, right - left, bottom - top
        | None -> 0.0, 0.0, 0.0, 0.0

/// Non-rendered subtrees (head, display:none) have no layout-cache entries.
/// Evaluate their selectors on demand using the same cascade as layout, without
/// retaining another DOM tree. Only :has selectors need descendant projections.
let private hiddenComputedStyle (doc: Document) (target: DomNode) =
    let includeDescendants = Cascade.stylesheetUsesHas doc.Sheet
    let rec project descendants (node: DomNode) =
        match node.kind with
        | TextNode text -> Dom.Text text
        | CommentNode text -> Dom.Comment text
        | ElementNode (tag, attrs, _, _) ->
            let children =
                if descendants then MutableDom.effectiveChildren node |> List.map (project true)
                else []
            Dom.Element (tag, node.namespaceKind, Map.toList attrs, children)
    let tag (node: DomNode) =
        match node.kind with ElementNode (name, _, _, _) -> Some name | _ -> None
    let siblings (node: DomNode) =
        match node.parent with
        | None -> None, [], []
        | Some parent ->
            let all = MutableDom.effectiveChildren parent
            let rec split preceding remaining =
                match remaining with
                | [] -> None
                | sibling :: following when obj.ReferenceEquals(sibling, node) -> Some (preceding, following)
                | sibling :: following -> split (sibling :: preceding) following
            match split [] all with
            | None -> None, [], []
            | Some (preceding, following) ->
                let elements = all |> List.filter (fun sibling -> (tag sibling).IsSome)
                let before = preceding |> List.filter (fun sibling -> (tag sibling).IsSome)
                let typeName = tag node |> Option.defaultValue ""
                let ofType nodes = nodes |> List.filter (fun sibling -> tag sibling = Some typeName) |> List.length
                let position: Cascade.SiblingContext =
                    { Index = before.Length; TotalSiblings = elements.Length
                      TypeIndex = ofType before; TypeCount = ofType elements; TagName = typeName }
                Some position, preceding, following
    let rec ancestors (node: DomNode) =
        match node.parent with
        | Some parent when not (obj.ReferenceEquals(parent, doc.DocumentNode)) -> parent :: ancestors parent
        | _ -> []
    let rec focusedDescendant (node: DomNode) =
        MutableDom.effectiveChildren node |> List.exists (fun child ->
            child.interactiveState.IsFocused || focusedDescendant child)
    let rec compute (node: DomNode) =
        match Map.tryFind node.id doc.Cache with
        | Some entry -> entry.box.computed
        | None ->
            let lineage = ancestors node
            let parentComputed =
                match node.parent with
                | Some parent when not (obj.ReferenceEquals(parent, doc.DocumentNode)) -> compute parent
                | _ -> Map.empty
            let fontSize =
                match Map.tryFind "font-size" parentComputed with
                | Some (CssParser.Length (px, "px")) -> px
                | _ -> Units.Context.defaults.FontSize
            let rootFont =
                match Map.tryFind doc.Root.id doc.Cache with
                | Some entry ->
                    match Map.tryFind "font-size" entry.box.computed with
                    | Some (CssParser.Length (px, "px")) -> px
                    | _ -> Units.Context.defaults.RootFontSize
                | None -> Units.Context.defaults.RootFontSize
            let ctx =
                { Units.Context.defaults with
                    ViewportWidth = doc.ViewWidth; ViewportHeight = doc.ViewHeight
                    ContainingWidth = Some doc.ViewWidth
                    QuirksMode = doc.QuirksMode; FontSize = fontSize; RootFontSize = rootFont }
            let sibling, preceding, following = siblings node
            let context: Cascade.MatchContext =
                { Ancestors = lineage |> List.map (project includeDescendants)
                  AncestorSiblingCtxs = lineage |> List.map (fun n -> let sibling, _, _ = siblings n in sibling)
                  PrecedingSiblings = preceding |> List.map (project includeDescendants)
                  FollowingSiblings = following |> List.map (project includeDescendants)
                  SiblingCtx = sibling
                  ChildCount = MutableDom.effectiveChildren node |> List.filter (fun n ->
                      match n.kind with
                      | CommentNode _ -> false
                      | TextNode text -> not (System.String.IsNullOrWhiteSpace text)
                      | _ -> true) |> List.length
                  IsRoot = obj.ReferenceEquals(node, doc.Root)
                  HasFocusedDescendant = focusedDescendant node }
            Cascade.computeElementStyle ctx doc.Sheet (project includeDescendants node)
                parentComputed (Some node.interactiveState) sibling (Some context)
    compute target

let computedStyle (doc: Document) (node: DomNode) (property: string) =
    ignore (ensureLayout doc)
    if not (connected doc node) then ""
    else
        let normalized = property.Trim()
        let name =
            if normalized = "cssFloat" then "float"
            elif normalized |> Seq.exists System.Char.IsUpper then
                let text = System.Text.StringBuilder(normalized.Length + 4)
                for ch in normalized do
                    if System.Char.IsUpper ch then
                        if text.Length > 0 && text.[text.Length - 1] <> '-' then text.Append('-') |> ignore
                        text.Append(System.Char.ToLowerInvariant ch) |> ignore
                    else text.Append(ch) |> ignore
                text.ToString()
            else normalized.ToLowerInvariant()
        let computed =
            match Map.tryFind node.id doc.Cache with
            | Some entry -> entry.box.computed
            | None -> hiddenComputedStyle doc node
        computed |> Map.tryFind name |> Option.map Cascade.valueToString |> Option.defaultValue ""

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
                        let glyphs = TextMetrics.glyphsForStyle box.style text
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

let private setFocus (doc: Document) (dispatch: DomNode -> DomNode option -> string -> bool -> bool -> bool) node =
    if sameNode doc.Focused node then false
    else
        let previous = doc.Focused
        previous |> Option.iter (fun n ->
            ignore (dispatch n node "blur" false false)
            MutableDom.setFocused n false)
        doc.Focused <- node
        node |> Option.iter (fun n ->
            MutableDom.setFocused n true
            ignore (dispatch n previous "focus" false false))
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

let inputWithEvents (doc: Document) (dispatch: DomNode -> DomNode option -> string -> bool -> bool -> bool) event : VmWire.InputResult =
    ignore (ensureLayout doc)
    let invalidationVersion = doc.InvalidationVersion
    let mutable handled, layoutDirty, paintDirty = false, false, false
    let mutable hoveredLink = href (link doc.Hovered)
    let mutable navigate, scroll, clipboard = None, None, None
    let changed state = if state then layoutDirty <- true; paintDirty <- true
    let rec target node =
        match node with
        | Some n ->
            match n.kind with
            | TextNode _ | CommentNode _ -> target n.parent
            | _ -> n
        | None -> doc.DocumentNode
    let activate node =
        let url = href node
        if url <> "" then
            if url.StartsWith("#") then
                if url.Length = 1 then scroll <- Some 0.0
                else scroll <- fragmentPosition doc (url.Substring(1))
            else navigate <- Some (doc.Host.Resolve doc.BaseUrl url)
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
        let previous = doc.Hovered
        if not (obj.ReferenceEquals(target previous, target node)) then
            previous |> Option.iter (fun n ->
                ignore (dispatch (target (Some n)) (node |> Option.map (fun _ -> target node)) "pointerout" true false)
                ignore (dispatch (target (Some n)) (node |> Option.map (fun _ -> target node)) "mouseout" true false))
            node |> Option.iter (fun n ->
                ignore (dispatch (target (Some n)) (previous |> Option.map (fun _ -> target previous)) "pointerover" true false)
                ignore (dispatch (target (Some n)) (previous |> Option.map (fun _ -> target previous)) "mouseover" true false))
        ignore (dispatch (target node) None "pointermove" true true)
        ignore (dispatch (target node) None "mousemove" true true)
        changed (setHover doc node)
        hoveredLink <- href (link node)
        if doc.Selecting then updateDrag x y text
        handled <- node.IsSome || doc.Selecting
    | VmWire.PointerDown (x, y) ->
        let node, text = hit doc x y
        let eventTarget = target node
        let pressedLink = link node
        let pointerDefault = dispatch eventTarget None "pointerdown" true true
        let mouseDefault = dispatch eventTarget None "mousedown" true true
        changed (setHover doc node)
        if pointerDefault && mouseDefault then changed (setFocus doc dispatch (focusTarget node))
        clearActive ()
        doc.Active <- node
        node |> Option.iter (fun n -> activeChain true n; changed true)
        doc.PressedTarget <- node |> Option.map (fun _ -> eventTarget)
        doc.PressedLink <- pressedLink
        doc.DownX <- x; doc.DownY <- y; doc.Dragged <- false
        if pointerDefault && mouseDefault then
            let old = doc.Selection
            doc.Selection <- text |> Option.map (fun pos -> { Selection.Anchor = pos; Focus = pos })
            doc.Selecting <- text.IsSome
            if old <> doc.Selection then paintDirty <- true
        hoveredLink <- href (link node)
        handled <- node.IsSome
    | VmWire.PointerUp (x, y) ->
        let node, text = hit doc x y
        let eventTarget = target node
        let linkTarget = link node
        ignore (dispatch eventTarget None "pointerup" true true)
        ignore (dispatch eventTarget None "mouseup" true true)
        if doc.Selecting then updateDrag x y text
        doc.Selecting <- false
        clearActive ()
        if not doc.Dragged && doc.PressedTarget.IsSome &&
           (sameNode doc.PressedTarget (Some eventTarget) || (doc.PressedLink.IsSome && sameNode doc.PressedLink linkTarget)) then
            let clickNode = if sameNode doc.PressedTarget (Some eventTarget) then eventTarget else doc.PressedLink.Value
            if dispatch clickNode None "click" true true &&
               doc.PressedLink.IsSome && sameNode doc.PressedLink linkTarget then
                activate linkTarget
        doc.PressedTarget <- None
        doc.PressedLink <- None
        hoveredLink <- href linkTarget
        handled <- node.IsSome || navigate.IsSome || scroll.IsSome
    | VmWire.PointerLeave ->
        doc.Hovered |> Option.iter (fun n ->
            ignore (dispatch (target (Some n)) None "pointerout" true false)
            ignore (dispatch (target (Some n)) None "mouseout" true false))
        changed (setHover doc None)
        hoveredLink <- ""
    | VmWire.Blur ->
        changed (setHover doc None)
        changed (setFocus doc dispatch None)
        clearActive ()
        doc.Selecting <- false; doc.PressedLink <- None; doc.PressedTarget <- None; hoveredLink <- ""
    | VmWire.CopySelection ->
        let allowCopy = not doc.CopyBlocked && dispatch (target doc.Focused) None "copy" true true
        doc.CopyBlocked <- false
        if allowCopy then
            match doc.Selection with
            | Some selection ->
                let text = Browser.Selection.extractText doc.Root (Browser.Selection.normalize doc.Root selection)
                if text <> "" then clipboard <- Some text; handled <- true
            | None -> ()
    | VmWire.KeyDown (key, shift, ctrl) ->
        let allowDefault = dispatch (target doc.Focused) None "keydown" true true
        handled <- not allowDefault
        doc.CopyBlocked <- ctrl && key.Equals("c", System.StringComparison.OrdinalIgnoreCase) && not allowDefault
        if allowDefault && key = "Tab" && not ctrl then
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
                changed (setFocus doc dispatch (Some (List.item next nodes)))
                handled <- true
        elif allowDefault && key = "Enter" then
            let target = link doc.Focused
            match target with
            | Some n when dispatch n None "click" true true -> activate target; handled <- true
            | _ -> ()
    if doc.InvalidationVersion <> invalidationVersion then
        layoutDirty <- true
        paintDirty <- true
    // Fragment-only targets stay document-local in the interaction protocol.
    let resolvedHoveredLink =
        if hoveredLink = "" || hoveredLink.StartsWith("#") then hoveredLink
        else doc.Host.Resolve doc.BaseUrl hoveredLink
    { Handled = handled; LayoutDirty = layoutDirty; PaintDirty = paintDirty; HoveredLink = resolvedHoveredLink
      Navigate = navigate; ScrollY = scroll; Clipboard = clipboard }

let input (doc: Document) event =
    inputWithEvents doc (fun _ _ _ _ _ -> true) event

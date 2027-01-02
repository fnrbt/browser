/// Live VM document: the parser, DOM, scripts and rendering share one mutable tree.
module Browser.VmDocument

open Browser
open Browser.MutableDom
open System.Collections.Generic
/// Text lives in the VM; a network buffer is borrowed from this document's host session.
type ScriptSource =
    | ScriptText of string
    | ScriptBuffer of int

/// The host's answer for a web font.
type FontAnswer =
    | FontLoaded of handle: int * bytes: byte[]
    | FontFailed
    | FontPending

/// Operations on bytes and opaque host resources. None may call back into the VM.
type Host = {
    Resolve: string -> string -> string
    Fetch: string -> Result<string * string, string>
    /// Start independent stylesheet link requests together; Fetch consumes each result once.
    FetchSheets: string list -> unit
    FetchScript: string -> Result<(ScriptSource * string) option, string>
    /// A web font's bytes and the host's handle for them (the host keeps them for raster).
    FontFace: string -> FontAnswer
    /// Batched web font fetch (same semantics as FontFace per URL).
    FontFaces: string[] -> FontAnswer[]
}

type ScriptStep =
    | RunScript of isModule: bool * source: ScriptSource * effectiveUrl: string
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


type ClientBox = {
    Bounds: DamageTracker.Rect
    RootBounds: DamageTracker.Rect
    Depth: int
    Clips: (int * DamageTracker.Rect) list
}


type private ClientFragments = {
    mutable Bounds: DamageTracker.Rect
    mutable Fragments: ClientBox list
    /// False while the only boxes carrying the node's id are text boxes: a text node's runs, or
    /// the margin/border/padding spacers a flattened inline element leaves (flattenInlineContent).
    mutable OwnBox: bool
}

type private SvgViewport = {
    Box: IncrementalLayout.MLayoutBox
    ToClient: Svg.Geometry.Affine
    Depth: int
    Clips: (int * DamageTracker.Rect) list
}

/// All fragments of one final layout in one viewport coordinate system. Inner scroll is
/// a persistent map: its identity changes on a wheel update, without dirtying layout.
type ClientBoxIndex = private {
    ScrollLeft: float
    ScrollTop: float
    InnerOffsets: Map<int, float * float>
    ByNode: Dictionary<int, ClientFragments>
    PendingSvg: Dictionary<int, SvgViewport list>
    // A partial index can only answer the observer set that selected it.
    Projection: (Set<int> * IncrementalLayout.MLayoutBox) option
}

/// Only the style-only CSSOM path may reuse this map; never a source of used geometry.
type StyleReadEntry = private {
    Target: DomNode
    Index: Cascade.IndexedStylesheet
    Media: Cascade.MediaEnvironment
    Width: float
    Height: float
    Quirks: int
    SelectorVersion: int
    HasContainerAncestor: bool
    Values: Map<string, CssParser.Value>
}

type ScrollbarProbeState = private {
    Published: IncrementalLayout.LayoutCache
    PublishedVersion: int
    ProbeCache: IncrementalLayout.LayoutCache
    ProbeContents: IncrementalLayout.ContentsRelayout
    ScrollbarWidth: float
    LastBottom: float
}

type Document = {
    Host: Host
    mutable Url: string
    /// Location components 2..10 for this exact Url. Allocated on first use.
    mutable LocationParts: string option array option
    /// Serialized document.cookie cache for the current Url, invalidated on setter/host updates.
    mutable CachedCookie: string option
    /// A fragment link changed Url during input: the window gets popstate and hashchange.
    mutable HashChanged: bool
    Factory: NodeFactory
    DocumentNode: DomNode
    mutable Parser: HtmlParser.MutableParseState option
    mutable Root: DomNode
    mutable Sheet: CssParser.StyleSheet
    mutable PointerStateDependencies: Set<Cascade.SelectorKey> * Set<Cascade.SelectorKey>
    mutable Title: string
    mutable QuirksMode: int
    mutable Refresh: (float * string) option
    mutable Iframes: Map<string, Result<ResourceStore.IframeDocument, string>>
    /// The images and iframe documents layout and paint read; the host's completions arrive here.
    Resources: ResourceStore.Store
    /// HTML 2D canvas backing state owned by this document.
    Canvases: CanvasBacking.Store
    /// The document's fonts: system answers and faces arrive here, web fonts register here.
    Fonts: Fonts.Store
    /// Web font bytes by URL (several weights can name one file).
    WebFontFaces: Dictionary<string, (int * byte[]) option>
    PendingWebFonts: HashSet<string>
    /// A web font of the sheet is still downloading: the next settle asks again, and the
    /// frame is not ready until it ends (the text is laid out with the fallback meanwhile).
    mutable PendingFonts: bool
    mutable OnFontSync: (unit -> unit) option
    mutable Operations: Browser.JsValue option
    mutable CurrentScript: DomNode option
    mutable ReadyState: string
    mutable Cache: IncrementalLayout.LayoutCache
    mutable CacheContents: IncrementalLayout.ContentsRelayout
    mutable StyleCache: Cascade.StyleCache option
    mutable StyleCacheSheet: CssParser.StyleSheet option
    mutable CachedCascades: (CssParser.StyleSheet * float * float * Cascade.MediaEnvironment * int * Dictionary<int, Map<string, CssParser.Value>>) option
    mutable CacheStyleSnapshot: (CssParser.StyleSheet * float * float * Cascade.MediaEnvironment * int * int) option
    mutable LastLayoutSnapshot: (CssParser.StyleSheet * float * float * Cascade.MediaEnvironment * int * int) option
    TextPrepCache: IncrementalLayout.TextPreparationCache
    FlexMeasurements: Dictionary<int, IncrementalLayout.FlexMeasurement>
    FlexFinalMemo: Dictionary<int, IncrementalLayout.FlexFinalEntry list>
    /// Full-width probe preceding the last classic-scrollbar pass, paired with the
    /// published narrow cache. Never resurrect a probe after external cache eviction.
    mutable ScrollbarProbe: ScrollbarProbeState option
    mutable LastScrollbarWidth: float
    mutable LastScrollbarBottom: float
    mutable RootAndBodyFontFamilies: string list
    mutable LastContentExtent: (IncrementalLayout.MLayoutBox * float * float) option
    /// Non-None only after a paint-only layout patch succeeded and all changed boxes
    /// are safe for 2D partial repaint: (prevRoot, newRoot, docSpaceDirtyRect).
    mutable LastPaintOnlyPatch: (IncrementalLayout.MLayoutBox * IncrementalLayout.MLayoutBox * DamageTracker.Rect) option
    mutable LayoutPass: int
    mutable LastScale: float
    mutable Layout: IncrementalLayout.MLayoutBox option
    mutable PrevLayout: IncrementalLayout.MLayoutBox option
    mutable PaintOrder: (IncrementalLayout.MLayoutBox * IncrementalLayout.StackingPlan) option
    mutable ClientBoxes: ClientBoxIndex option
    SvgScenes: Dictionary<int, SvgLayout.Scene>
    /// Actual display:contents callbacks or injected subgrid tracks make selective image
    /// eviction unsafe for this document, including later layouts that hit its cache.
    mutable SelectiveImageUnsafe: bool
    mutable InvalidationVersion: int
    mutable FontVersion: int
    mutable LastStyleRead: StyleReadEntry option
    mutable TraceLayout: (string -> unit) option
    mutable ProfileSelectors: bool
    mutable OverlayScrollbars: bool
    mutable CaptureScrollbar: (IncrementalLayout.MLayoutBox -> IncrementalLayout.MLayoutBox -> Dictionary<int,int> -> unit) option
    mutable LastLayoutChange: string
    mutable ViewWidth: float
    mutable ViewHeight: float
    mutable ScrollX: float
    mutable ScrollY: float
    mutable HasScrollStateContainers: bool
    mutable ScrollStateStuck: Map<int, int>
    mutable InnerScroll: Map<int, float * float>
    mutable Hovered: DomNode option
    mutable Focused: DomNode option
    mutable PendingTextChange: (DomNode * string) option
    mutable Active: DomNode option
    mutable PressedLink: DomNode option
    mutable PressedTarget: DomNode option
    mutable PrimaryButtonDown: bool
    mutable Selection: Selection.SelectionRange option
    mutable Selecting: bool
    mutable Dragged: bool
    mutable DownX: float
    mutable DownY: float
    mutable Nodes: Dictionary<NodeId, DomNode>
    mutable BaseUrl: string
    mutable BaseDirty: bool
    mutable ParserFinished: bool
    mutable BlockingScript: ScriptJob option
    mutable RunningScript: ScriptJob option
    AsyncScripts: ResizeArray<ScriptJob>
    DeferredScripts: ResizeArray<ScriptJob>
    DynamicScripts: ResizeArray<ScriptJob>
    SeenScripts: HashSet<NodeId>
    ScriptStates: Dictionary<NodeId, ScriptCompletion>
    ScriptSources: Dictionary<string, Result<ScriptSource * string, string>>
    /// The global's import map (HTML "register an import map" merges each one in).
    mutable ImportMap: ImportMap.ImportMap
    /// Import map scripts whose text failed to parse: the TypeError / SyntaxError messages
    /// to report on the window ("report an exception").
    ImportMapErrors: ResizeArray<string>
    /// The global's resolved module set: every specifier a module script resolved (the host
    /// resolves them and hands the entries back after each module script).
    ResolvedModules: ResizeArray<ImportMap.ResolvedRecord>
    StyleSources: Dictionary<string, Result<string * string, string>>
    SettledStyleLinks: Dictionary<int, string>
    IframeDescendants: Dictionary<string, Map<string, Result<ResourceStore.IframeDocument, string>>>
    /// The keys of the web font faces registered (Cascade.WebFontLoad.Key).
    RegisteredFonts: HashSet<string>
    mutable StyleKeys: (int * string * bool * string option) list
    mutable StyleEntries: (int * string * bool * string option * bool * CssParser.StyleSheet) list
    mutable FrameSources: string list
    StylePreloads: ResizeArray<int * string>
    LifecycleEvents: ResizeArray<LifecycleEvent>
    ResourceEvents: ResizeArray<LifecycleEvent>
    mutable ResumeParser: bool
    mutable DomContentLoaded: bool
    mutable PendingImages: DomNode list
    PendingImageIds: HashSet<NodeId>
    mutable PendingMedia: DomNode list
    mutable PendingAutoplay: DomNode list
    mutable ResourcesDirty: bool
    mutable PendingStyles: bool
    mutable PendingFrames: bool
    mutable CopyBlocked: bool
}

let private clearLayoutCache (doc: Document) =
    doc.Cache <- IncrementalLayout.emptyLayoutCache ()
    doc.CacheContents <- Map.empty
    doc.CacheStyleSnapshot <- None
    doc.LastLayoutSnapshot <- None
    doc.PrevLayout <- None
    doc.FlexMeasurements.Clear()
    doc.FlexFinalMemo.Clear()
    doc.ScrollbarProbe <- None
    doc.LastContentExtent <- None
    doc.LastPaintOnlyPatch <- None
    doc.SelectiveImageUnsafe <- false
    doc.DocumentNode.hooks.trackSplices <- false

let private evictNode (doc: Document) id =
    let published = doc.Cache
    let prevVer = published.Version
    IncrementalLayout.removeLayoutCache id doc.Cache
    doc.CacheContents <- Map.remove id doc.CacheContents
    doc.FlexMeasurements.Remove id |> ignore
    doc.FlexFinalMemo.Remove id |> ignore
    // Evict the same node at both widths, without discarding the probe's valid siblings.
    match doc.ScrollbarProbe with
    | Some state when obj.ReferenceEquals(state.Published, published) && state.PublishedVersion = prevVer ->
        if not (obj.ReferenceEquals(state.ProbeCache, published)) then
            IncrementalLayout.removeLayoutCache id state.ProbeCache
        doc.ScrollbarProbe <-
            Some { state with Published = doc.Cache; PublishedVersion = doc.Cache.Version; ProbeContents = Map.remove id state.ProbeContents }
    | _ -> doc.ScrollbarProbe <- None

let private attr name attrs = attrs |> List.tryPick (fun (k, v) -> if k = name then Some v else None)

let private executableScript attrs =
    match HtmlParser.scriptKind (attr "type" attrs) ((attr "nomodule" attrs).IsSome) with
    | HtmlParser.Classic | HtmlParser.Module -> true
    | HtmlParser.NoModuleClassic | HtmlParser.DataBlock -> false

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
    let sheet = CssParser.parseWithUrlBase baseUrl text
    let mutable hasImport = false
    let mutable scan = sheet
    while not hasImport && not scan.IsEmpty do
        match scan.Head with
        | CssParser.ImportRule _ -> hasImport <- true
        | _ -> ()
        scan <- scan.Tail
    if not hasImport then sheet
    else
        let out = ResizeArray<CssParser.StyleSheetItem>()
        let mutable cur = sheet
        while not cur.IsEmpty do
            match cur.Head with
            | CssParser.ImportRule rule ->
                let url = host.Resolve baseUrl rule.Url
                if not (List.contains url visited) then
                    match fetch url with
                    | Error _ -> ()
                    | Ok (source, effective) ->
                        let mutable imported = parseSheetWith fetch host effective (url :: visited) source |> wrapImport rule
                        while not imported.IsEmpty do
                            out.Add imported.Head
                            imported <- imported.Tail
            | item -> out.Add item
            cur <- cur.Tail
        let mutable acc = []
        let mutable i = out.Count - 1
        while i >= 0 do
            acc <- out.[i] :: acc
            i <- i - 1
        acc

let private parseSheet (host: Host) baseUrl visited text =
    parseSheetWith host.Fetch host baseUrl visited text
let private sheetSources node =
    let rec walk node =
        match node with
        | Dom.Element ("template", _, _, _) -> []
        | Dom.Element ("style", _, attrs, children) ->
            if MutableDom.isCssStyleType (attr "type" attrs) then
                let css = children |> List.choose (function Dom.Text t -> Some t | _ -> None) |> String.concat ""
                [ Choice1Of2 (css, attr "media" attrs) ]
            else []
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
let private userAgentPointerStateDeps = Cascade.pointerStateDependencies userAgentSheet

/// Every sheet here begins with the user-agent sheet: its rules are of user-agent origin (an
/// author `a { color }` beats the UA's `a:link`). The cascade reads the count from Cascade, as
/// the .NET browser sets it for its documents.
let private useUserAgentOrigin () =
    Cascade.documentUaRuleCount <- userAgentSheet.Length
    Cascade.documentUserRuleCount <- 0


let private userAgentSheetRev = List.rev userAgentSheet

let private prependUserAgentSheet (sheet: CssParser.StyleSheet) : CssParser.StyleSheet =
    let mutable acc = sheet
    let mutable rs = userAgentSheetRev
    while not rs.IsEmpty do
        acc <- rs.Head :: acc
        rs <- rs.Tail
    acc

let private stylesheet (host: Host) baseUrl dom =
    let wrap (media: string option) items =
        match media with
        | Some m when m.Trim() <> "" && m.Trim().ToLowerInvariant() <> "all" ->
            [ CssParser.MediaRule { Query = m; Items = items } ]
        | _ -> items
    let collected = ResizeArray<CssParser.StyleSheetItem>()
    let mutable srcs = sheetSources dom
    while not srcs.IsEmpty do
        let rules =
            match srcs.Head with
            | Choice1Of2 (text, media) -> parseSheet host baseUrl [] text |> wrap media
            | Choice2Of2 (href, media) ->
                let url = host.Resolve baseUrl href
                match host.Fetch url with
                | Ok (text, effective) -> parseSheet host effective [url] text |> wrap media
                | Error _ -> []
        let mutable r = rules
        while not r.IsEmpty do
            collected.Add r.Head
            r <- r.Tail
        srcs <- srcs.Tail
    let mutable acc = []
    let mutable i = collected.Count - 1
    while i >= 0 do
        acc <- collected.[i] :: acc
        i <- i - 1
    prependUserAgentSheet acc

let private allFontFaces sheet =
    let out = ResizeArray<Cascade.FontFaceDescriptor>()
    let rec walk (items: CssParser.StyleSheet) =
        let mutable cur = items
        while not cur.IsEmpty do
            match cur.Head with
            | CssParser.MediaRule m -> walk m.Items
            | CssParser.LayerRule l -> walk l.Items
            | CssParser.SupportsRule s -> walk s.Items
            | CssParser.FontFaceRule _ as item ->
                let mutable ffs = Cascade.extractFontFaces [ item ]
                while not ffs.IsEmpty do
                    out.Add ffs.Head
                    ffs <- ffs.Tail
            | _ -> ()
            cur <- cur.Tail
    walk sheet
    let mutable acc = []
    let mutable i = out.Count - 1
    while i >= 0 do
        acc <- out.[i] :: acc
        i <- i - 1
    acc

let fontFaces (doc: Document) = allFontFaces doc.Sheet

/// Both stylesheet and script fonts use the same resource request and decoded bytes.
let pollWebFont (doc: Document) url =
    match doc.WebFontFaces.TryGetValue url with
    | true, Some (handle, data) -> FontLoaded(handle, data)
    | true, None -> FontFailed
    | _ ->
        match doc.Host.FontFace url with
        | FontPending -> doc.PendingWebFonts.Add url |> ignore; FontPending
        | FontFailed ->
            doc.PendingWebFonts.Remove url |> ignore
            doc.WebFontFaces.[url] <- None
            FontFailed
        | FontLoaded (handle, data) as loaded ->
            doc.PendingWebFonts.Remove url |> ignore
            doc.WebFontFaces.[url] <- Some(handle, data)
            loaded

let private pollWebFontsBatch (doc: Document) (urls: string[]) : bool =
    let unique = ResizeArray<string>()
    let seen = HashSet<string>()
    for i = 0 to urls.Length - 1 do
        let u = urls.[i]
        if not (doc.WebFontFaces.ContainsKey u) && seen.Add u then
            unique.Add u
    if unique.Count = 0 then false
    elif unique.Count = 1 then
        match pollWebFont doc unique.[0] with
        | FontPending -> false
        | _ -> true
    else
        let mutable resolvedAny = false
        let mutable offset = 0
        while offset < unique.Count do
            let chunkLen = min 64 (unique.Count - offset)
            let chunk = Array.zeroCreate<string> chunkLen
            for i = 0 to chunkLen - 1 do
                chunk.[i] <- unique.[offset + i]
            let answers = doc.Host.FontFaces chunk
            for i = 0 to chunkLen - 1 do
                let u = chunk.[i]
                match answers.[i] with
                | FontPending -> doc.PendingWebFonts.Add u |> ignore
                | FontFailed ->
                    doc.PendingWebFonts.Remove u |> ignore
                    doc.WebFontFaces.[u] <- None
                    resolvedAny <- true
                | FontLoaded (handle, data) ->
                    doc.PendingWebFonts.Remove u |> ignore
                    doc.WebFontFaces.[u] <- Some (handle, data)
                    resolvedAny <- true
            offset <- offset + chunkLen
        resolvedAny

let private failedWebFontHandles = HashSet<int>()

/// The sheet's web fonts, as the .NET browser loads them (Cascade.webFontLoads: the order, one
/// face per family/weight/style and unicode-range), fetched now and registered in that order.
/// A face still downloading is registered at a later call (refreshResources asks again while
/// doc.PendingFonts); one that arrives drops the layout, laid out with the fallback face.
let private registerFonts (doc: Document) sheet =
    let loads = Cascade.webFontLoads Some (allFontFaces sheet)
    let toFetch = ResizeArray<string>()
    for load in loads do
        if not (doc.RegisteredFonts.Contains load.Key)
           && not (doc.WebFontFaces.ContainsKey load.Url) then
            toFetch.Add load.Url
    if toFetch.Count > 0 then
        pollWebFontsBatch doc (toFetch.ToArray()) |> ignore
    let mutable registeredAny = false
    for load in loads do
        if not (doc.RegisteredFonts.Contains load.Key) then
            if doc.PendingWebFonts.Contains load.Url && not (doc.WebFontFaces.ContainsKey load.Url) then
                doc.PendingFonts <- true
            else
                match pollWebFont doc load.Url with
                | FontPending -> doc.PendingFonts <- true
                | FontFailed -> doc.RegisteredFonts.Add load.Key |> ignore
                | FontLoaded (handle, bytes) ->
                    doc.RegisteredFonts.Add load.Key |> ignore
                    if Fonts.registerWebFontAt doc.Fonts load.Rank load.Family load.Weight load.Italic handle bytes then
                        registeredAny <- true
                    elif failedWebFontHandles.Add handle then
                        let reason =
                            match doc.Fonts.Faces.TryGetValue handle with
                            | true, Fonts.FaceFailed why -> why
                            | _ -> "unknown parse failure"
                        eprintfn "[vm-document] webfont registration failed family=%s weight=%d italic=%b handle=%d bytes=%d url=%s: %s"
                            load.Family load.Weight load.Italic handle bytes.Length load.Url reason
    if registeredAny then
        if doc.TraceLayout.IsSome then doc.LastLayoutChange <- "font"
        doc.Layout <- None
        doc.ClientBoxes <- None
        doc.StyleCache |> Option.iter Cascade.styleCacheInvalidateResolved

/// Retire completed native requests even if a stylesheet was detached during the download.
let pollOutstandingWebFonts (doc: Document) =
    if doc.PendingWebFonts.Count > 0 then
        let pendingArr = Array.zeroCreate<string> doc.PendingWebFonts.Count
        let mutable i = 0
        for url in doc.PendingWebFonts do
            pendingArr.[i] <- url
            i <- i + 1
        let resolvedAny = pollWebFontsBatch doc pendingArr
        if resolvedAny && doc.PendingFonts then
            doc.PendingFonts <- false
            registerFonts doc doc.Sheet
            doc.OnFontSync |> Option.iter (fun sync -> sync ())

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
                                    { Dom = childDom; EffectiveUrl = effective; Css = ""; Sheet = Some childSheet; QuirksMode = childQuirks }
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

let rememberImage (doc: Document) (node: DomNode) =
    if doc.PendingImageIds.Add node.id then
        doc.PendingImages <- node :: doc.PendingImages

let takePendingImages (doc: Document) =
    let pending = doc.PendingImages
    doc.PendingImages <- []
    doc.PendingImageIds.Clear()
    pending

let private rememberAutoplay (doc: Document) (node: DomNode) =
    match node.kind with
    | ElementNode ("video", attrs, _, _) when Map.containsKey "autoplay" attrs ->
        if not (doc.PendingAutoplay |> List.exists (fun pending -> pending.id = node.id)) then
            doc.PendingAutoplay <- node :: doc.PendingAutoplay
    | _ -> ()

let runPendingAutoplay (doc: Document) (start: DomNode -> unit) =
    if doc.ParserFinished then
        let pending = doc.PendingAutoplay
        doc.PendingAutoplay <- []
        for node in pending do
            if connected doc node then start node

let elementCreated (doc: Document) (node: DomNode) =
    match node.kind with
    | ElementNode ("img", attrs, _, _) when Map.containsKey "src" attrs || Map.containsKey "srcset" attrs ->
        rememberImage doc node
    | ElementNode ("video", attrs, _, _) ->
        rememberAutoplay doc node
        if Map.containsKey "poster" attrs then rememberImage doc node
    | _ -> ()

/// A URL getter needs only the first light-tree base, never styles, frames or pending loads.
let documentBaseUrl (doc: Document) =
    if doc.BaseDirty then
        let rec first (node: DomNode) =
            match node.kind with
            | ElementNode ("template", _, _, _) -> None
            | ElementNode ("base", attrs, _, _) when Map.containsKey "href" attrs -> Map.tryFind "href" attrs
            | ElementNode _ -> List.tryPick first node.children
            | _ -> None
        doc.BaseUrl <- first doc.DocumentNode |> Option.map (doc.Host.Resolve doc.Url) |> Option.defaultValue doc.Url
        doc.BaseDirty <- false
    doc.BaseUrl

let private invalidateBase (doc: Document) =
    doc.BaseDirty <- true
    doc.ResourcesDirty <- true

let private affectsMetadataText (node: DomNode) =
    let rec ascend (n: DomNode) =
        match n.kind with
        | ElementNode (("style" | "title"), _, _, _) -> true
        | _ -> match n.parent with Some p -> ascend p | None -> false
    ascend node

let invalidateLayout (doc: Document) (node: DomNode) =
    if connected doc node then
        doc.InvalidationVersion <- doc.InvalidationVersion + 1
        doc.LastStyleRead <- None
        doc.Layout <- None

let private setFragmentTarget (doc: Document) (target: DomNode option) =
    let hooks = doc.Factory.hooks
    let previous = hooks.fragmentTarget
    if not (obj.ReferenceEquals(previous, target)) then
        hooks.fragmentTarget <- target
        hooks.selectorStateVersion <- hooks.selectorStateVersion + 1
        doc.CacheStyleSnapshot <- None
        let changed node =
            MutableDom.markDirty node
            invalidateLayout doc node
        Option.iter changed previous
        Option.iter changed target

/// HTML's indicated element: prefer the first matching ID to a named anchor.
let private fragmentTarget (doc: Document) (fragment: string) =
    let rec anchor (node: DomNode) name =
        match node.kind with
        | ElementNode ("a", attrs, _, _) when node.namespaceKind = Dom.HTML && Map.tryFind "name" attrs = Some name -> Some node
        | _ -> node.children |> List.tryPick (fun child -> anchor child name)
    let find name =
        match MutableDom.getElementById doc.DocumentNode name with
        | Some node -> Some node
        | None -> anchor doc.DocumentNode name
    if fragment = "" then None
    else
        match find fragment with
        | None when fragment.Contains("%") -> find (WhatwgUrl.percentDecode fragment)
        | result -> result

let private pictureChanged doc (parent: DomNode) =
    match parent.kind with
    | ElementNode ("picture", _, _, _) ->
        for child in parent.children do
            match child.kind with ElementNode ("img", _, _, _) -> rememberImage doc child | _ -> ()
    | _ -> ()

let private traceNode (node: DomNode) =
    let tag = match node.kind with ElementNode (t, _, _, _) -> t | TextNode _ -> "#text" | CommentNode _ -> "#comment"
    tag + "#" + string node.id

let private valueChanged (doc: Document) (node: DomNode) attribute =
    invalidateLayout doc node
    if attribute <> Some "style" && connected doc node then
        doc.CacheStyleSnapshot <- None
    if doc.TraceLayout.IsSome && connected doc node then
        doc.LastLayoutChange <- string node.id + ":" + (attribute |> Option.defaultValue "#text")
        if doc.LayoutPass > 0 then
            doc.TraceLayout.Value ("mutate " + traceNode node + " " + (attribute |> Option.defaultValue "#text"))
    match node.kind, attribute with
    | ElementNode ("img", _, _, _), Some ("src" | "sizes" | "srcset" | "loading") -> rememberImage doc node
    | ElementNode ("source", _, _, _), Some ("srcset" | "sizes" | "media" | "type") ->
        match node.parent with Some p -> pictureChanged doc p | None -> ()
    | ElementNode ("video", _, _, _), Some "poster" -> rememberImage doc node
    | ElementNode ("video", _, _, _), Some ("autoplay" | "src") -> rememberAutoplay doc node
    | ElementNode ("base", _, _, _), Some "href" ->
        if doc.Nodes.ContainsKey node.id then invalidateBase doc
    | ElementNode ("link", _, _, _), Some ("rel" | "href" | "media" | "disabled" | "as")
    | ElementNode ("style", _, _, _), Some ("media" | "type")
    | ElementNode ("meta", _, _, _), Some ("http-equiv" | "content")
    | ElementNode ("iframe", _, _, _), Some ("src" | "srcdoc") ->
        if doc.Nodes.ContainsKey node.id then doc.ResourcesDirty <- true
    | TextNode _, None ->
        if not doc.ResourcesDirty && doc.Nodes.ContainsKey node.id && affectsMetadataText node then
            doc.ResourcesDirty <- true
    | _ -> ()

let rec private evictSubtree (doc: Document) (node: DomNode) =
    evictNode doc node.id
    for child in node.children do evictSubtree doc child
    match node.shadowRoot with Some root -> evictSubtree doc root | None -> ()

/// The mutation primitive reports both sides of moves, including parser changes, in order.
/// Update membership only for the changed subtrees. Shadow/fragment trees do not contribute
/// to light-tree metadata, but a connected shadow mutation still invalidates layout.
let private childrenChanged (doc: Document) (parent: DomNode) added removed =
    let inNodes = doc.Nodes.ContainsKey parent.id
    let isConnected = inNodes || connected doc parent
    if isConnected then
        if doc.Layout.IsSome || doc.Cache.Entries.Count > 0 then
            doc.InvalidationVersion <- doc.InvalidationVersion + 1
            if doc.LastStyleRead.IsSome then doc.LastStyleRead <- None
            if doc.Layout.IsSome then doc.Layout <- None
            if doc.CacheStyleSnapshot.IsSome then doc.CacheStyleSnapshot <- None
        else
            doc.InvalidationVersion <- doc.InvalidationVersion + 1
            if doc.LastStyleRead.IsSome then doc.LastStyleRead <- None
        if doc.TraceLayout.IsSome then
            doc.LastLayoutChange <- string parent.id + ":children"
            if doc.LayoutPass > 0 then
                let nodes xs = xs |> List.map traceNode |> String.concat ","
                doc.TraceLayout.Value ("children " + traceNode parent + " add=" + nodes added + " remove=" + nodes removed)
    match parent.kind with
    | ElementNode ("picture", _, _, _) ->
        let consider sourcesChanged (child: DomNode) =
            match child.kind with
            | ElementNode ("img", _, _, _) -> rememberImage doc child; sourcesChanged
            | ElementNode ("source", _, _, _) -> true
            | _ -> sourcesChanged
        if List.fold consider (List.fold consider false removed) added then pictureChanged doc parent
    | ElementNode ("video", _, _, _) when parent.mediaResource = 0 && not added.IsEmpty ->
        rememberAutoplay doc parent
    | _ -> ()
    if inNodes then
        match parent.kind with
        | ElementNode ("template", _, _, _) -> ()
        | _ ->
            if not doc.ResourcesDirty && affectsMetadataText parent then doc.ResourcesDirty <- true
            let rec membership adding (node: DomNode) =
                if adding then doc.Nodes.[node.id] <- node
                else
                    if MutableDom.isFragmentTarget node then setFragmentTarget doc None
                    doc.Nodes.Remove node.id |> ignore
                    evictNode doc node.id
                    if doc.Cache.Entries.Count > 0 || doc.ScrollbarProbe.IsSome then
                        match node.shadowRoot with Some root -> evictSubtree doc root | None -> ()
                match node.kind with
                | ElementNode ("template", _, _, _) -> ()
                | ElementNode (tag, attrs, _, _) ->
                    match tag with
                    | "base" -> invalidateBase doc
                    | "title" | "style" | "meta" | "iframe" -> doc.ResourcesDirty <- true
                    | "link" ->
                        doc.ResourcesDirty <- true
                        if not adding then doc.SettledStyleLinks.Remove node.id |> ignore
                    | "img" when adding -> rememberImage doc node
                    | "video" when adding ->
                        if node.mediaResource = 0 then rememberAutoplay doc node
                        if Map.containsKey "poster" attrs then rememberImage doc node
                    | _ -> ()
                    for child in node.children do membership adding child
                | _ -> ()
            for n in removed do membership false n
            for n in added do membership true n
            if obj.ReferenceEquals(parent, doc.DocumentNode) then
                doc.Root <-
                    parent.children
                    |> List.tryFind (fun n -> match n.kind with ElementNode ("html", _, _, _) -> true | _ -> false)
                    |> Option.defaultValue parent
    elif not removed.IsEmpty && (doc.Cache.Entries.Count > 0 || doc.ScrollbarProbe.IsSome) && isConnected then
        // Removed from a connected shadow tree: rendered, but never in the light-tree index.
        for node in removed do evictSubtree doc node

/// Rebuild ordered metadata only when a dependency changes. Polling a pending stylesheet
/// or frame reuses the discovered sources without walking the DOM again.
let private linkRelSeparators = [| ' '; '\t'; '\r'; '\n' |]

let private hasRelToken (tokens: string[]) (target: string) =
    let mutable found = false
    let mutable i = 0
    while not found && i < tokens.Length do
        if tokens.[i].Equals(target, System.StringComparison.OrdinalIgnoreCase) then found <- true
        i <- i + 1
    found

let private discoverResources (doc: Document) baseUrl =
    let mutable title = None
    let mutable refresh = None
    let styles = ResizeArray<int * string * bool * string option>()
    let frames = ResizeArray<string>()
    doc.StylePreloads.Clear()
    let rec walk (node: DomNode) =
        match node.kind with
        | ElementNode ("template", _, _, _) -> ()
        | ElementNode (tag, attrs, _, _) ->
            if tag = "title" && node.namespaceKind = Dom.HTML && title.IsNone then
                title <- Some (MutableDom.getTextContent node)
            if tag = "style" then
                match MutableDom.inlineStyleText node with
                | Some css -> styles.Add(node.id, css, false, Map.tryFind "media" attrs)
                | None -> ()
            if tag = "link" then
                let rel = Map.tryFind "rel" attrs |> Option.defaultValue ""
                let tokens = rel.Split(linkRelSeparators, System.StringSplitOptions.RemoveEmptyEntries)
                if hasRelToken tokens "stylesheet" then
                    if not (Map.containsKey "disabled" attrs) then
                        match Map.tryFind "href" attrs with
                        | Some href -> styles.Add(node.id, href, true, Map.tryFind "media" attrs)
                        | None -> ()
                elif hasRelToken tokens "preload" then
                    match Map.tryFind "as" attrs, Map.tryFind "href" attrs with
                    | Some kind, Some href when href <> "" && kind.Equals("style", System.StringComparison.OrdinalIgnoreCase) ->
                        doc.StylePreloads.Add(node.id, href)
                    | _ -> ()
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
            // A srcdoc frame needs a VM world of its own (not built yet): it stays empty, as a
            // scripted frame does, instead of failing the document that holds it.
            if tag = "iframe" && not (Map.containsKey "srcdoc" attrs) then
                match Map.tryFind "src" attrs with Some src -> frames.Add src | None -> ()
            for child in node.children do walk child
        | _ -> ()
    walk doc.DocumentNode
    // Each occurrence is a separate cascade slot, even when a sheet is repeated.
    // Node IDs are positive; negative positions cannot alias a link or style.
    let mutable position = 0
    for text, media in MutableDom.adoptedStyleSources doc.DocumentNode do
        position <- position - 1
        styles.Add(position, text, false, media)
    doc.Title <- title |> Option.defaultValue ""
    doc.Refresh <- refresh |> Option.map (fun (delay, target) -> delay, doc.Host.Resolve baseUrl target)
    doc.FrameSources <- List.ofSeq frames
    List.ofSeq styles

let private refreshResourcesCore (doc: Document) =
    let baseUrl = documentBaseUrl doc
    let baseChanged = baseUrl <> doc.Resources.Base
    let keys = if doc.ResourcesDirty then discoverResources doc baseUrl else doc.StyleKeys
    let keysChanged = doc.ResourcesDirty && keys <> doc.StyleKeys
    let mutable pendingResources = false
    let mutable pendingStyles = false
    let settleLink keyId targetId url ok =
        match doc.SettledStyleLinks.TryGetValue keyId with
        | true, prev when prev = url -> ()
        | _ ->
            doc.SettledStyleLinks.[keyId] <- url
            match doc.Nodes.TryGetValue targetId with
            | true, linkNode ->
                doc.ResourceEvents.Add
                    { Target = Some linkNode
                      EventType = (if ok then "load" else "error")
                      Bubbles = false }
            | _ -> ()
    if not (keysChanged || baseChanged || doc.PendingStyles) && doc.PendingFonts then
        doc.PendingFonts <- false
        registerFonts doc doc.Sheet
        doc.OnFontSync |> Option.iter (fun sync -> sync ())
    if keysChanged || baseChanged || doc.PendingStyles then
        let wrap media rules =
            match media with
            | Some m when m <> "" && m.ToLowerInvariant() <> "all" ->
                [ CssParser.MediaRule { Query = m; Items = rules } ]
            | _ -> rules
        let fetchSheet url =
            match fetchCached doc.StyleSources doc.Host url with
            | Error "loading" as pending ->
                pendingStyles <- true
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
        let oldSheet = doc.Sheet
        let oldEntries = doc.StyleEntries
        let hadCache = doc.Cache.Entries.Count > 0
        let reusableEntries =
            if baseChanged then None
            else
                let map = Dictionary<int * string * bool * string option, CssParser.StyleSheet>()
                for id, source, isLink, media, hadPending, rules in oldEntries do
                    if not hadPending then
                        map.[(id, source, isLink, media)] <- rules
                Some map
        let newEntries =
            keys |> List.map (fun ((id, source, isLink, media) as key) ->
                let mutable entryPending = false
                let fetchEntrySheet url =
                    let res = fetchSheet url
                    match res with
                    | Error "loading" -> entryPending <- true
                    | _ -> ()
                    res
                if isLink then
                    let url =
                        match resolvedLinks with
                        | Some resolved -> resolved.[id]
                        | None -> doc.Host.Resolve baseUrl source
                    if nextBatch < candidates.Count && candidates.[nextBatch] = url then prefetchBatch ()
                    match reusableEntries with
                    | Some map when map.ContainsKey key ->
                        settleLink id id url true
                        (id, source, isLink, media, false, map.[key])
                    | _ ->
                        let linkResult = fetchEntrySheet url
                        let rules =
                            match linkResult with
                            | Ok (css, effective) -> parseSheetWith fetchEntrySheet doc.Host effective [url] css |> wrap media
                            | Error _ -> []
                        match linkResult with
                        | Ok _ when not entryPending -> settleLink id id url true
                        | Error msg when msg <> "loading" -> settleLink id id url false
                        | _ -> ()
                        (id, source, isLink, media, entryPending, rules)
                else
                    match reusableEntries with
                    | Some map when map.ContainsKey key ->
                        (id, source, isLink, media, false, map.[key])
                    | _ ->
                        let rules = parseSheetWith fetchEntrySheet doc.Host baseUrl [] source |> wrap media
                        (id, source, isLink, media, entryPending, rules))
        let collectedRules = ResizeArray<CssParser.StyleSheetItem>()
        let mutable ecur = newEntries
        while not ecur.IsEmpty do
            let (_, _, _, _, _, rules) = ecur.Head
            let mutable r = rules
            while not r.IsEmpty do
                collectedRules.Add r.Head
                r <- r.Tail
            ecur <- ecur.Tail
        let mutable sheet = []
        let mutable ri = collectedRules.Count - 1
        while ri >= 0 do
            sheet <- collectedRules.[ri] :: sheet
            ri <- ri - 1
        let newSheet = prependUserAgentSheet sheet
        doc.Sheet <- newSheet
        doc.StyleEntries <- newEntries
        doc.PointerStateDependencies <-
            Cascade.mergePointerStateDeps Cascade.userAgentPointerStateDeps (Cascade.pointerStateDependencies sheet)
        doc.PendingFonts <- false
        registerFonts doc doc.Sheet
        doc.OnFontSync |> Option.iter (fun sync -> sync ())
        let fullClear (clearReason: string) =
            match doc.TraceLayout with Some trace -> trace ("evict stylesheet entries=" + string doc.Cache.Entries.Count + " reason=" + clearReason) | None -> ()
            doc.CachedCascades <- None
            clearLayoutCache doc
            doc.Layout <- None
        let rebindDocCaches () =
            let prevPublished = doc.Cache
            let prevVer = prevPublished.Version
            doc.Cache <- IncrementalLayout.rebindCacheSheet oldSheet newSheet prevPublished
            doc.FlexMeasurements.Clear()
            doc.FlexFinalMemo.Clear()
            match doc.ScrollbarProbe with
            | Some state when obj.ReferenceEquals(state.Published, prevPublished) && state.PublishedVersion = prevVer ->
                let probeCache' =
                    if obj.ReferenceEquals(state.ProbeCache, prevPublished) then doc.Cache
                    else IncrementalLayout.rebindCacheSheet oldSheet newSheet state.ProbeCache
                doc.ScrollbarProbe <- Some { state with Published = doc.Cache; PublishedVersion = doc.Cache.Version; ProbeCache = probeCache' }
            | _ -> doc.ScrollbarProbe <- None
        if hadCache && doc.Cache.Entries.Count > 0 && not baseChanged then
            let slotKeyOf (id, _, isLink, media, _, _) = (id, isLink, media)
            let oldBySlot = Dictionary<int * bool * string option, string * CssParser.StyleSheet>()
            let newBySlot = Dictionary<int * bool * string option, string * CssParser.StyleSheet>()
            let mutable slotsUnique = true
            for (_, source, _, _, hadPending, rules) as e in oldEntries do
                if not hadPending then
                    let sk = slotKeyOf e
                    if oldBySlot.ContainsKey sk then slotsUnique <- false
                    else oldBySlot.[sk] <- (source, rules)
            for (_, source, _, _, hadPending, rules) as e in newEntries do
                if not hadPending then
                    let sk = slotKeyOf e
                    if newBySlot.ContainsKey sk then slotsUnique <- false
                    else newBySlot.[sk] <- (source, rules)
            if slotsUnique then
                let commonSlots = HashSet<int * bool * string option>()
                for KeyValue(sk, _) in oldBySlot do
                    if newBySlot.ContainsKey sk then commonSlots.Add sk |> ignore
                let commonOld = oldEntries |> List.choose (fun ((_, _, _, _, hadPending, _) as e) -> let sk = slotKeyOf e in if not hadPending && commonSlots.Contains sk then Some sk else None)
                let commonNew = newEntries |> List.choose (fun ((_, _, _, _, entryPending, _) as e) -> let sk = slotKeyOf e in if not entryPending && commonSlots.Contains sk then Some sk else None)
                let rec containsLayerOrProperty (rules: CssParser.StyleSheet) =
                    rules |> List.exists (function
                        | CssParser.LayerRule _ | CssParser.LayerStatement _ | CssParser.PropertyRule _ -> true
                        | CssParser.MediaRule r -> containsLayerOrProperty r.Items
                        | CssParser.SupportsRule r -> containsLayerOrProperty r.Items
                        | CssParser.ContainerRule r -> containsLayerOrProperty r.Items
                        | CssParser.ScopeRule r -> containsLayerOrProperty r.Items
                        | _ -> false)
                let keptSlots = HashSet<int * bool * string option>()
                let movedSlots = ResizeArray<int * bool * string option>()
                let mutable orderLayerUnsafe = false
                if commonOld = commonNew then
                    for sk in commonNew do keptSlots.Add sk |> ignore
                else
                    let oldPos = Dictionary<int * bool * string option, int>()
                    let mutable i = 0
                    for sk in commonOld do
                        oldPos.[sk] <- i
                        i <- i + 1
                    let newArr = Array.ofList commonNew
                    let m = newArr.Length
                    let dp = Array.create m 1
                    let prev = Array.create m -1
                    let mutable bestLen = 0
                    let mutable bestEnd = -1
                    for j = 0 to m - 1 do
                        let pj = oldPos.[newArr.[j]]
                        for k = 0 to j - 1 do
                            if oldPos.[newArr.[k]] < pj && dp.[k] + 1 > dp.[j] then
                                dp.[j] <- dp.[k] + 1
                                prev.[j] <- k
                        if dp.[j] > bestLen then
                            bestLen <- dp.[j]
                            bestEnd <- j
                    let mutable cur = bestEnd
                    while cur >= 0 do
                        keptSlots.Add newArr.[cur] |> ignore
                        cur <- prev.[cur]
                    for sk in commonNew do
                        if not (keptSlots.Contains sk) then
                            movedSlots.Add sk
                            if not orderLayerUnsafe && (containsLayerOrProperty (snd oldBySlot.[sk]) || containsLayerOrProperty (snd newBySlot.[sk])) then
                                orderLayerUnsafe <- true
                if orderLayerUnsafe then
                    fullClear "order-layer"
                else
                    let deltaRulesBuf = ResizeArray<CssParser.StyleSheetItem>()
                    // A new `.dialog a` or `#settings a` rule cannot match
                    // without the required class or ID. Filter only
                    // the invalidation delta, never the installed sheet. Removed
                    // rules must still cover matches from before DOM mutations.
                    // ID-only selectors need no class tokenization, and a
                    // class-only sheet need not collect the document's IDs.
                    let mutable presentIds = None
                    let mutable presentClasses = None
                    let hasId id =
                        match presentIds with
                        | Some (ids: HashSet<string>) -> ids.Contains id
                        | None ->
                            let ids = HashSet<string>()
                            for KeyValue(_, n) in doc.Nodes do
                                match getAttribute n "id" with
                                | Some value -> ids.Add value |> ignore
                                | None -> ()
                            presentIds <- Some ids
                            ids.Contains id
                    let hasClass name =
                        match presentClasses with
                        | Some (classes: HashSet<string>) -> classes.Contains name
                        | None ->
                            let classes = HashSet<string>()
                            let ws = [|' '; '\t'; '\n'; '\r'; '\u000C'|]
                            // Repeated rows often share the entire class list.
                            let mutable previous = ""
                            for KeyValue(_, n) in doc.Nodes do
                                match getAttribute n "class" with
                                | Some value when value <> previous ->
                                    previous <- value
                                    for token in value.Split(ws, System.StringSplitOptions.RemoveEmptyEntries) do
                                        classes.Add token |> ignore
                                | _ -> ()
                            presentClasses <- Some classes
                            classes.Contains name
                    let rec possible selector =
                        match selector with
                        | CssParser.Combined (left, _, _) ->
                            match Cascade.getKeySelector left with
                            | CssParser.Class name -> hasClass name && possible left
                            | CssParser.Id id -> hasId id && possible left
                            | _ -> possible left
                        | _ -> true
                    for (_, _, _, _, _, rules) as e in oldEntries do
                        if not (commonSlots.Contains (slotKeyOf e)) then
                            for r in rules do deltaRulesBuf.Add r
                    for (_, _, _, _, _, rules) as e in newEntries do
                        let key = slotKeyOf e
                        if not (commonSlots.Contains key) then
                            let added = not (oldBySlot.ContainsKey key)
                            for r in rules do
                                match r with
                                | CssParser.NormalRule rule when added ->
                                    if List.exists possible rule.Selectors then deltaRulesBuf.Add r
                                | _ -> deltaRulesBuf.Add r
                    for sk in movedSlots do
                        let oSrc, oRules = oldBySlot.[sk]
                        let nSrc, nRules = newBySlot.[sk]
                        if oSrc = nSrc && oRules.Length = nRules.Length then
                            for r in nRules do deltaRulesBuf.Add r
                        else
                            for r in oRules do deltaRulesBuf.Add r
                            for r in nRules do deltaRulesBuf.Add r
                    for sk in commonNew do
                        if keptSlots.Contains sk then
                            let oSrc, oRules = oldBySlot.[sk]
                            let nSrc, nRules = newBySlot.[sk]
                            if oSrc <> nSrc || oRules.Length <> nRules.Length then
                                let oArr = Array.ofList oRules
                                let nArr = Array.ofList nRules
                                let minLen = min oArr.Length nArr.Length
                                let mutable prefix = 0
                                while prefix < minLen && (obj.ReferenceEquals(oArr.[prefix], nArr.[prefix]) || oArr.[prefix] = nArr.[prefix]) do
                                    prefix <- prefix + 1
                                let mutable oEnd = oArr.Length - 1
                                let mutable nEnd = nArr.Length - 1
                                while oEnd >= prefix && nEnd >= prefix && (obj.ReferenceEquals(oArr.[oEnd], nArr.[nEnd]) || oArr.[oEnd] = nArr.[nEnd]) do
                                    oEnd <- oEnd - 1
                                    nEnd <- nEnd - 1
                                for k = prefix to oEnd do deltaRulesBuf.Add oArr.[k]
                                for k = prefix to nEnd do deltaRulesBuf.Add nArr.[k]
                    let deltaRules = List.ofSeq deltaRulesBuf
                    if deltaRules.IsEmpty then
                        rebindDocCaches ()
                        match doc.TraceLayout with Some trace -> trace ("evict stylesheet-noop entries=" + string doc.Cache.Entries.Count) | None -> ()
                        doc.Layout <- None
                        doc.LastStyleRead <- None
                        doc.InvalidationVersion <- doc.InvalidationVersion + 1
                    else
                        match Cascade.analyzeDeltaRules deltaRules with
                        | Ok (selfSubjects, subtreeSubjects) ->
                            let selfNodes = ResizeArray<DomNode>()
                            let subtreeNodes = ResizeArray<DomNode>()
                            let affectedLimit = max 1500 (doc.Nodes.Count * 2 / 3)
                            let mutable totalAffected = 0
                            let rec countSubtree (n: DomNode) =
                                if totalAffected <= affectedLimit then
                                    totalAffected <- totalAffected + 1
                                    for c in n.children do countSubtree c
                            let checkSelf = not selfSubjects.IsEmpty
                            let checkSubtree = not subtreeSubjects.IsEmpty
                            if checkSelf || checkSubtree then
                                for KeyValue(_, node) in doc.Nodes do
                                    if totalAffected <= affectedLimit then
                                        if checkSubtree && IncrementalLayout.nodeMatchesDeltaSubjects subtreeSubjects node then
                                            subtreeNodes.Add node
                                            countSubtree node
                                        elif checkSelf && IncrementalLayout.nodeMatchesDeltaSubjects selfSubjects node then
                                            selfNodes.Add node
                                            totalAffected <- totalAffected + 1
                            if totalAffected <= affectedLimit then
                                for node in selfNodes do MutableDom.markDirtyWith MutableDom.DirtySelfOnly node
                                for node in subtreeNodes do MutableDom.markDirtyWith MutableDom.DirtyFull node
                                rebindDocCaches ()
                                doc.Layout <- None
                                doc.LastStyleRead <- None
                                doc.CacheStyleSnapshot <- None
                                doc.InvalidationVersion <- doc.InvalidationVersion + 1
                                match doc.TraceLayout with
                                | Some trace -> trace (sprintf "evict stylesheet-incremental matched=%d subtree=%d moved=%d rules=%d entries=%d" selfNodes.Count subtreeNodes.Count movedSlots.Count deltaRules.Length doc.Cache.Entries.Count)
                                | None -> ()
                            else fullClear (sprintf "matched=%d" totalAffected)
                        | Error why -> fullClear (sprintf "delta-unsafe(%d:%s)" deltaRules.Length why)
            else fullClear "duplicate-slots"
        else fullClear (if not hadCache || doc.Cache.Entries.Count = 0 then "empty" else "base-changed")
        if doc.TraceLayout.IsSome then doc.LastLayoutChange <- "stylesheet"
    let mutable preloadPending = false
    if doc.ResourcesDirty || baseChanged || doc.PendingStyles then
        // Keep stylesheet events ahead of preloads, without a second DOM walk.
        for id, href in doc.StylePreloads do
            let url = doc.Host.Resolve baseUrl href
            match doc.SettledStyleLinks.TryGetValue (-id) with
            | true, prev when prev = url -> ()
            | _ ->
                match fetchCached doc.StyleSources doc.Host url with
                | Ok _ -> settleLink (-id) id url true
                | Error "loading" -> preloadPending <- true
                | Error _ -> settleLink (-id) id url false
    if keysChanged || baseChanged || doc.PendingStyles || doc.ResourcesDirty then
        doc.PendingStyles <- pendingStyles || preloadPending
    // Layout and JS share authored resource keys; switch their base before either can read them.
    if baseChanged then
        for KeyValue(_, node) in doc.Nodes do
            match node.kind with
            | ElementNode ("img", _, _, _) ->
                node.imageRequestKey <- None
                rememberImage doc node
            | ElementNode ("video", attrs, _, _) when Map.containsKey "poster" attrs ->
                node.imageRequestKey <- None
                rememberImage doc node
            | _ -> ()
    ResourceStore.rebase doc.Resources baseUrl
    let mutable iframeMap = Map.empty
    let liveFrames = HashSet<string>()
    for src in doc.FrameSources do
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
                | Error error -> iframeMap <- Map.add url (Error error) iframeMap
                | Ok (sheet, dom, quirks, descendants) ->
                    let entry: ResourceStore.IframeDocument =
                        { Dom = dom; EffectiveUrl = effective; Css = ""; Sheet = Some sheet; QuirksMode = quirks }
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
                            | Error error -> descendants <- Map.add childUrl (Error error) descendants
                            | Ok (sheet, dom, quirks, nested) ->
                                let entry: ResourceStore.IframeDocument =
                                    { Dom = dom; EffectiveUrl = effective; Css = ""; Sheet = Some sheet; QuirksMode = quirks }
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
    doc.PendingFrames <- pendingResources
    doc.StyleKeys <- keys
    doc.ResourcesDirty <- false

let refreshResources (doc: Document) =
    if doc.ResourcesDirty || doc.PendingStyles || doc.PendingFrames || doc.PendingFonts then refreshResourcesCore doc
/// History changes the document URL synchronously; a relative <base> and any
/// future resource URLs must resolve against the new URL in this same JS call.
let updateUrl (doc: Document) absoluteUrl =
    if doc.Url <> absoluteUrl then
        doc.Url <- absoluteUrl
        doc.LocationParts <- None
        doc.CachedCookie <- None
        invalidateBase doc
        refreshResources doc


/// Attributes with HTML/SVG presentational, resource, control, slot, or metadata semantics
/// whose mutation may affect layout/paint even without matching an authored CSS selector.
let private presentationalLayoutAttrs =
    HashSet<string>(
        [ "style"; "class"; "id"; "hidden"; "dir"; "lang"; "xml:lang"; "slot"; "name"
          "width"; "height"; "src"; "srcset"; "sizes"; "poster"; "controls"; "autoplay"
          "muted"; "loop"; "preload"; "open"; "disabled"; "readonly"; "required"; "checked"
          "selected"; "multiple"; "value"; "placeholder"; "type"; "size"; "rows"; "cols"
          "colspan"; "rowspan"; "span"; "start"; "reversed"; "align"; "valign"; "bgcolor"
          "color"; "border"; "cellpadding"; "cellspacing"; "frameborder"; "marginwidth"
          "marginheight"; "hspace"; "vspace"; "nowrap"; "wrap"; "href"; "rel"; "media"
          "content"; "http-equiv"; "srcdoc"; "contenteditable"; "inert"; "popover"
          "tabindex"; "alt"; "label"; "summary"; "cite"; "for"; "min"; "max"; "step"
          "list"; "autocomplete"; "inputmode"; "enterkeyhint"; "role"; "viewbox"
          "preserveaspectratio"; "xmlns"; "xlink:href"; "d"; "x"; "y"; "x1"; "y1"
          "as"
          "x2"; "y2"; "cx"; "cy"; "r"; "rx"; "ry"; "fx"; "fy"; "dx"; "dy"; "points"
          "transform"; "fill"; "fill-opacity"; "fill-rule"; "stroke"; "stroke-width"
          "stroke-opacity"; "stroke-linecap"; "stroke-linejoin"; "stroke-dasharray"
          "stroke-dashoffset"; "opacity"; "clip-path"; "clip-rule"; "mask"; "filter"
          "stop-color"; "stop-opacity"; "offset"; "gradientunits"; "gradienttransform"
          "patternunits"; "patterntransform"; "marker-start"; "marker-mid"
          "marker-end"; "text-anchor"; "dominant-baseline"; "font-size"; "font-family"
          "font-weight"; "font-style"; "letter-spacing"; "word-spacing"; "visibility"
          "display"; "overflow"; "vector-effect"; "pathlength"; "decoding"; "loading"
          "ismap"; "usemap"; "shape"; "coords"; "headers"; "scope"; "abbr"; "axis"
          "char"; "charoff"; "rules"; "frame"; "compact"; "noshade"; "clear"; "face"
          "alink"; "link"; "vlink"; "text"; "background"; "topmargin"; "leftmargin"
          "rightmargin"; "bottommargin" ],
        System.StringComparer.Ordinal)

let private attrAffectsLayout (doc: Document) (node: DomNode) (key: string) : bool =
    if node.namespaceKind <> Dom.HTML || doc.ResourcesDirty || doc.PendingStyles || doc.Cache.Entries.Count = 0 then
        true
    else
        let lower = key.ToLowerInvariant()
        if presentationalLayoutAttrs.Contains lower || node.hooks.hostContextAttrs.Contains lower then
            true
        else
            let inTree =
                match MutableDom.shadowRootOf node with
                | Some sr ->
                    match IncrementalLayout.shadowSheetFeatures sr with
                    | Some sf -> sf.Attributes.Contains lower
                    | None -> true
                | None -> (Cascade.stylesheetSelectorFeatures doc.Sheet).Attributes.Contains lower
            if inTree then true
            else
                match node.shadowRoot with
                | Some sr ->
                    match IncrementalLayout.shadowSheetFeatures sr with
                    | Some sf -> sf.Attributes.Contains lower
                    | None -> true
                | None -> false

/// Begin with an unadvanced parser: install the JS world before the first parser mutation.
let create (host: Host) url html : Result<Document, string> =
    useUserAgentOrigin ()
    let factory = MutableDom.createFactory ()
    let parser = HtmlParser.startMutableDocument factory html
    let document = parser.DocumentNode
    let resources = ResourceStore.create ()
    let canvases = CanvasBacking.create ()
    resources.CanvasFrameFallback <- CanvasBacking.frame canvases
    resources.OnInstall <- fun () -> CanvasBacking.install canvases
    let doc = {
        Host = host; Url = url; Factory = factory; DocumentNode = document; Parser = Some parser
        LocationParts = None
        CachedCookie = None
        HashChanged = false
        Root = document; Sheet = userAgentSheet; Title = ""; QuirksMode = parser.Quirks
        PointerStateDependencies = userAgentPointerStateDeps
        Refresh = None; Iframes = Map.empty; Resources = resources; Canvases = canvases; Fonts = Fonts.create ()
        WebFontFaces = Dictionary(); PendingWebFonts = HashSet(); PendingFonts = false; OnFontSync = None; Operations = None
        CurrentScript = None; ReadyState = "loading"
        Cache = IncrementalLayout.emptyLayoutCache (); CacheContents = Map.empty; StyleCache = None; StyleCacheSheet = None; CachedCascades = None; CacheStyleSnapshot = None; LastLayoutSnapshot = None
        TextPrepCache = IncrementalLayout.createTextPreparationCache ()
        FlexMeasurements = Dictionary()
        FlexFinalMemo = Dictionary()
        LayoutPass = 0; LastScale = 0.0
        ScrollbarProbe = None
        LastScrollbarWidth = 0.0
        LastScrollbarBottom = 0.0
        RootAndBodyFontFamilies = []
        LastContentExtent = None
        LastPaintOnlyPatch = None
        LastStyleRead = None
        Layout = None; PrevLayout = None; InvalidationVersion = 0; FontVersion = 0; ViewWidth = 0.0; ViewHeight = 0.0; ScrollX = 0.0; ScrollY = 0.0
        HasScrollStateContainers = false; ScrollStateStuck = Map.empty
        PaintOrder = None
        TraceLayout = None; LastLayoutChange = "open"
        ProfileSelectors = false
        OverlayScrollbars = false
        CaptureScrollbar = None
        InnerScroll = Map.empty
        ClientBoxes = None; SvgScenes = Dictionary()
        Hovered = None; Focused = None; Active = None; PressedLink = None; PressedTarget = None
        PendingTextChange = None
        PrimaryButtonDown = false
        Selection = None; Selecting = false; Dragged = false; DownX = 0.0; DownY = 0.0
        Nodes = (let d = Dictionary<NodeId, DomNode>() in d.[document.id] <- document; d); BaseUrl = url; BaseDirty = false
        ParserFinished = false; BlockingScript = None; RunningScript = None
        AsyncScripts = ResizeArray(); DeferredScripts = ResizeArray(); DynamicScripts = ResizeArray()
        SeenScripts = HashSet(); ScriptStates = Dictionary(); ScriptSources = Dictionary(); StyleSources = Dictionary(); SettledStyleLinks = Dictionary()
        ImportMap = ImportMap.empty; ImportMapErrors = ResizeArray(); ResolvedModules = ResizeArray()
        IframeDescendants = Dictionary(); RegisteredFonts = HashSet()
        StyleKeys = []; StyleEntries = []; FrameSources = []; StylePreloads = ResizeArray()
        LifecycleEvents = ResizeArray(); ResourceEvents = ResizeArray()
        ResumeParser = false; DomContentLoaded = false
        PendingImages = []; PendingImageIds = HashSet(); PendingMedia = []
        PendingAutoplay = []
        ResourcesDirty = true; PendingStyles = false; PendingFrames = false; CopyBlocked = false
        SelectiveImageUnsafe = false }
    factory.hooks.childrenChanged <- Some (childrenChanged doc)
    factory.hooks.valueChanged <- Some (valueChanged doc)
    factory.hooks.stylesheetChanged <- Some (fun node ->
        invalidateLayout doc node
        if doc.Nodes.ContainsKey node.id then doc.ResourcesDirty <- true)
    factory.hooks.attrAffectsLayout <- Some (attrAffectsLayout doc)
    Ok doc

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
    doc.Factory.hooks.childrenChanged <- None
    doc.Factory.hooks.valueChanged <- None
    doc.Factory.hooks.stylesheetChanged <- None
    takePendingImages doc |> ignore
    doc.PendingMedia <- []
    doc.PendingAutoplay <- []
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
    doc.CachedCookie <- None
    doc.OnFontSync <- None
    doc.Nodes.Clear()
    clearLayoutCache doc
    doc.TextPrepCache.Clear()
    doc.LastStyleRead <- None
    doc.Layout <- None
    doc.ClientBoxes <- None
    doc.SvgScenes.Clear()
    doc.Iframes <- Map.empty
    ResourceStore.clear doc.Resources
    doc.IframeDescendants.Clear()
    doc.StyleKeys <- []
    doc.StyleEntries <- []
    doc.StyleSources.Clear()
    doc.ScriptSources.Clear()
    doc.ImportMap <- ImportMap.empty
    doc.ImportMapErrors.Clear()
    doc.ResolvedModules.Clear()
    doc.ScriptStates.Clear()
    doc.SeenScripts.Clear()


let private changeReadyState (doc: Document) state =
    if doc.ReadyState <> state then
        doc.ReadyState <- state
        doc.LifecycleEvents.Add { Target = Some doc.DocumentNode; EventType = "readystatechange"; Bubbles = false }

let private makeJob (doc: Document) blocking kind (script: HtmlParser.PendingScript) =
    // Prepared: "already started" (a clone of this script does not run).
    script.Node.inertScript <- true
    doc.ScriptStates.[script.Node.id] <- ScriptPending
    { Script = script; Module = (kind = HtmlParser.Module); Blocking = blocking
      SourceUrl = script.Src |> Option.map (fun url -> doc.Host.Resolve (documentBaseUrl doc) url) }

/// HTML prepare the script element for type "importmap": an external one fails with an error
/// event; an inline one is parsed against the document base URL and registered at once
/// ("register an import map": merged into the global's import map, without the rules that
/// would change how a specifier in the resolved module set resolves).
let private prepareImportMap (doc: Document) (script: HtmlParser.PendingScript) =
    match script.Src with
    | Some _ ->
        script.Node.inertScript <- true
        doc.SeenScripts.Add script.Node.id |> ignore
        doc.ResourceEvents.Add { Target = Some script.Node; EventType = "error"; Bubbles = false }
    | None when script.Source = "" -> ()
    | None ->
        script.Node.inertScript <- true
        doc.SeenScripts.Add script.Node.id |> ignore
        match ImportMap.parse script.Source (documentBaseUrl doc) with
        | Ok map -> doc.ImportMap <- ImportMap.merge doc.ImportMap (List.ofSeq doc.ResolvedModules) map
        | Error message -> doc.ImportMapErrors.Add message

/// Dynamic classic inline scripts run at their insertion point, before append
/// returns. External and module scripts still enter the asynchronous scheduler.
let scriptAttached (doc: Document) (executeInline: string -> bool) (node: DomNode) =
    if connected doc node && not node.inertScript && not (doc.SeenScripts.Contains node.id) then
        match node.kind with
        | ElementNode ("script", _, _, _) ->
            let script = HtmlParser.pendingScript node
            let kind = HtmlParser.scriptKind script.Type ((MutableDom.getAttribute node "nomodule").IsSome)
            if HtmlParser.isImportMapType script.Type && (script.Src.IsSome || script.Source <> "") then
                prepareImportMap doc script
            elif kind <> HtmlParser.DataBlock && (script.Src.IsSome || script.Source <> "") then
                doc.SeenScripts.Add node.id |> ignore
                node.inertScript <- true
                if kind = HtmlParser.NoModuleClassic then ()
                elif kind = HtmlParser.Classic && script.Src.IsNone then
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
                else doc.DynamicScripts.Add(makeJob doc false kind script)
        | _ -> ()

/// A resource result may arrive at a checkpoint before any frame consumes it. Drop both the
/// rendered layout and its subtree cache so script geometry reads and the next frame see it.
/// Resource delivery itself does not change the DOM or require another resource refresh.
let invalidateResourceLayout (doc: Document) =
    if doc.TraceLayout.IsSome then doc.LastLayoutChange <- "resource"
    match doc.TraceLayout with Some trace -> trace ("evict resource entries=" + string doc.Cache.Entries.Count) | None -> ()
    doc.Layout <- None
    clearLayoutCache doc

/// Font answers invalidate the current layout box tree and resolved StyleCache (for `ch`
/// units) without wiping `doc.Cache`, `FlexMeasurements`, `FlexFinalMemo`, `ScrollbarProbe`,
/// or `CachedCascades`: `IncrementalLayout` tracks `fontGeneration` + `fontMask` per cached
/// entry and CSS cascade does not depend on loaded font bytes.
let invalidateFontLayout (doc: Document) =
    if doc.TraceLayout.IsSome then doc.LastLayoutChange <- "font"
    match doc.TraceLayout with Some trace -> trace ("evict font (selective) entries=" + string doc.Cache.Entries.Count) | None -> ()
    doc.Layout <- None
    doc.PrevLayout <- None
    doc.ClientBoxes <- None
    doc.StyleCache |> Option.iter Cascade.styleCacheInvalidateResolved

let private positiveAttrFloat (name: string) (attrs: Map<string, string>) =
    match attrs.TryFind name with
    | Some s ->
        let trimmed = s.Trim()
        if trimmed.EndsWith("%") then None
        else
            match System.Double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
            | true, v when v > 0.0 -> Some v
            | _ -> None
    | None -> None

let private boxSizeInvariantForImage (box: IncrementalLayout.MLayoutBox) (completion: ResourceStore.ImageCompletion) =
    let s = box.style
    if box.tag = "video" then
        (s.Width.IsSome && s.Height.IsSome)
        || ((s.Width.IsSome || s.Height.IsSome) && s.AspectRatio.IsSome)
        || ((positiveAttrFloat "width" box.attrs).IsSome && (positiveAttrFloat "height" box.attrs).IsSome)
    elif box.tag = "img" then
        let hasWAttr = (positiveAttrFloat "width" box.attrs).IsSome
        let hasHAttr = (positiveAttrFloat "height" box.attrs).IsSome
        if s.Width.IsSome && s.Height.IsSome then true
        elif (s.Width.IsSome || s.Height.IsSome) && s.AspectRatio.IsSome then true
        elif s.Height.IsNone && hasWAttr && hasHAttr then true
        else
            let bm = s.BoxModel
            let borderH = bm.Border.Left.Width + bm.Border.Right.Width
            let borderV = bm.Border.Top.Width + bm.Border.Bottom.Width
            let padH = bm.Padding.Left + bm.Padding.Right
            let padV = bm.Padding.Top + bm.Padding.Bottom
            let contentW = max 0.0 (box.width - padH - borderH)
            let contentH = max 0.0 (box.height - padV - borderV)
            let intrinsicOpt =
                match completion with
                | ResourceStore.Decoded bmp when bmp.W > 0 && bmp.H > 0 ->
                    Some (float bmp.W, float bmp.H, true)
                | ResourceStore.Undecoded (ct, text) when ResourceStore.isSvgResponse ct text ->
                    match ResourceStore.svgIntrinsicSizeAndExplicit text with
                    | Some (w, h), isExplicit when w > 0 && h > 0 -> Some (float w, float h, isExplicit)
                    | _ -> None
                | _ -> None
            let density =
                match box.attrs.TryFind ImageSource.densityAttr with
                | Some t ->
                    match System.Double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                    | true, d when d > 0.0 -> d
                    | _ -> 1.0
                | None -> 1.0
            match intrinsicOpt with
            | None -> false
            | Some (nw, nh, isExplicit) ->
                let sw = nw / density
                let sh = nh / density
                if s.Width.IsSome && s.Height.IsNone then
                    bm.MinHeight.IsNone && bm.MaxHeight.IsNone && abs (contentW * sh / sw - contentH) < 0.5
                elif s.Width.IsNone && s.Height.IsSome then
                    bm.MinWidth.IsNone && bm.MaxWidth.IsNone && abs (contentH * sw / sh - contentW) < 0.5
                elif s.Width.IsNone && s.Height.IsNone && s.WidthKeyword.IsNone && s.HeightKeyword.IsNone && not hasWAttr && not hasHAttr then
                    isExplicit && bm.MinWidth.IsNone && bm.MaxWidth.IsNone && bm.MinHeight.IsNone && bm.MaxHeight.IsNone
                    && abs (sw - contentW) < 0.5 && abs (sh - contentH) < 0.5
                else false
    else false

/// True when delivering `completion` for `pathsOpt` can change an already-laid-out element's box.
/// When false, the caller only needs to mark paint dirty and skip layout/cascade invalidation.
let imageSettlementChangesLayout (doc: Document) (pathsOpt: HashSet<int> option) (completion: ResourceStore.ImageCompletion) : bool =
    match doc.Layout, pathsOpt with
    | Some root, Some paths when paths.Count > 0 ->
        let mutable foundTarget = false
        let mutable canChange = false
        let rec walk (b: IncrementalLayout.MLayoutBox) =
            if not canChange then
                if (b.tag = "img" || b.tag = "video") && paths.Contains b.nodeId then
                    foundTarget <- true
                    if not (boxSizeInvariantForImage b completion) then
                        canChange <- true
                for child in b.children do
                    if not canChange then walk child
        walk root
        not foundTarget || canChange
    | _ -> true

/// A decoded intrinsic size invalidates every width of each ancestor cached at the sizing
/// read. An unowned read or an actual hoisted-content/subgrid dependency keeps the old
/// full-clear behavior: those layout inputs are not safely keyed by a node's cache entry.
let invalidateIntrinsicImageLayout (doc: Document) (ids: HashSet<int>) : bool =
    if not doc.SelectiveImageUnsafe
       && not (doc.Layout |> Option.exists (fun box -> box.style.Display = Style.Contents)) then
        doc.Layout <- None
        if doc.TraceLayout.IsSome then doc.LastLayoutChange <- "image"
        match doc.TraceLayout with Some trace -> trace ("evict image ids=" + string ids.Count) | None -> ()
        let published = doc.Cache
        let prevVer = published.Version
        for id in ids do
            IncrementalLayout.removeLayoutCache id published
            doc.FlexMeasurements.Remove id |> ignore
            doc.FlexFinalMemo.Remove id |> ignore
        match doc.ScrollbarProbe with
        | Some state when obj.ReferenceEquals(state.Published, published) && state.PublishedVersion = prevVer ->
            if not (obj.ReferenceEquals(state.ProbeCache, published)) then
                for id in ids do IncrementalLayout.removeLayoutCache id state.ProbeCache
            doc.ScrollbarProbe <- Some { state with Published = published; PublishedVersion = published.Version }
        | _ -> doc.ScrollbarProbe <- None
        true
    else
        invalidateResourceLayout doc
        false

let invalidateVideoLayout (doc: Document) (node: DomNode) =
    MutableDom.markDirty node
    invalidateLayout doc node
    if doc.TraceLayout.IsSome && connected doc node then
        doc.LastLayoutChange <- "video"
        match doc.TraceLayout with Some trace -> trace ("evict video node=" + string node.id) | None -> ()

let writeDocument (doc: Document) html =
    match doc.RunningScript, doc.Parser with
    | Some script, Some parser when script.Blocking && not script.Module ->
        HtmlParser.writeMutableDocument parser html
    | _ -> invalidOp "document.write requires a running parser-blocking classic script"

let private scriptSource (doc: Document) (job: ScriptJob) =
    match job.SourceUrl with
    | None -> Ok (Some (ScriptText job.Script.Source, doc.Url))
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
    match step with
    | HtmlParser.Complete ->
        refreshResources doc
        doc.ParserFinished <- true
        doc.Parser <- None
        let hash = doc.Url.IndexOf('#')
        if hash >= 0 then setFragmentTarget doc (fragmentTarget doc (doc.Url.Substring(hash + 1)))
        changeReadyState doc "interactive"
    | HtmlParser.PausedScript script ->
        refreshResources doc
        doc.SeenScripts.Add script.Node.id |> ignore
        doc.BlockingScript <- Some (makeJob doc true HtmlParser.Classic script)
    | HtmlParser.QueuedScript script ->
        doc.SeenScripts.Add script.Node.id |> ignore
        let job = makeJob doc false HtmlParser.Classic script
        if script.Async then doc.AsyncScripts.Add job else doc.DeferredScripts.Add job
        ignore (scriptSource doc job)
    | HtmlParser.ImportMapScript script -> prepareImportMap doc script
    | HtmlParser.ModuleScript script ->
        doc.SeenScripts.Add script.Node.id |> ignore
        let job = makeJob doc false HtmlParser.Module script
        if script.Async then doc.AsyncScripts.Add job else doc.DeferredScripts.Add job
        ignore (scriptSource doc job)
/// Called after host resource polling; never advances the tokenizer or runs JS.
let resourceCheckpoint (doc: Document) =
    refreshResources doc
    if doc.ParserFinished && doc.BlockingScript.IsNone && doc.RunningScript.IsNone
       && doc.DeferredScripts.Count = 0 && doc.ResourceEvents.Count = 0
       && doc.LifecycleEvents.Count = 0 && not doc.DomContentLoaded then
        doc.DomContentLoaded <- true
        doc.LifecycleEvents.Add { Target = Some doc.DocumentNode; EventType = "DOMContentLoaded"; Bubbles = true }
    if doc.ParserFinished && doc.DomContentLoaded && doc.BlockingScript.IsNone
       && doc.RunningScript.IsNone && doc.AsyncScripts.Count = 0 && doc.DynamicScripts.Count = 0
       && doc.DeferredScripts.Count = 0 && doc.PendingImages.IsEmpty
       && doc.LifecycleEvents.Count = 0 && doc.ResourceEvents.Count = 0
       && not doc.ResourcesDirty && not doc.PendingStyles && not doc.PendingFrames && doc.ReadyState <> "complete" then
        changeReadyState doc "complete"
        doc.LifecycleEvents.Add { Target = None; EventType = "load"; Bubbles = false }


/// Advance production parsing and return the next runnable script or resource wait.
let advance (doc: Document) : ScriptStep =
    if doc.RunningScript.IsSome then invalidOp "Finish the current VM document script before advancing"
    refreshResources doc
    let mutable result: ScriptStep option = None
    let backgroundOrWait () =
        if doc.PendingStyles then WaitingResource
        else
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
            | Ok (Some _) when doc.PendingStyles -> result <- Some WaitingResource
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
        if doc.BlockingScript.IsSome then refreshResources doc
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
                 doc.ReadyState <> "complete" || doc.ResourcesDirty || doc.PendingStyles || doc.PendingFrames ||
                 doc.PendingFonts) -> WaitingResource
    | None -> ParsingComplete

let private computePaintOnlyPatch (doc: Document) (prevRoot: IncrementalLayout.MLayoutBox) (newRoot: IncrementalLayout.MLayoutBox) : (IncrementalLayout.MLayoutBox * IncrementalLayout.MLayoutBox * DamageTracker.Rect) option =
    let mutable ok = true
    let mutable hasRect = false
    let mutable minX = System.Double.PositiveInfinity
    let mutable minY = System.Double.PositiveInfinity
    let mutable maxX = System.Double.NegativeInfinity
    let mutable maxY = System.Double.NegativeInfinity
    let inline unionRect x y w h =
        if not hasRect then
            hasRect <- true
            minX <- x; minY <- y; maxX <- x + w; maxY <- y + h
        else
            if x < minX then minX <- x
            if y < minY then minY <- y
            if x + w > maxX then maxX <- x + w
            if y + h > maxY then maxY <- y + h
    let isUnsafeStyle (st: Browser.Style.Style) =
        st.Transform.IsSome
        || st.Filter.IsSome
        || st.BackdropFilter.IsSome
        || (st.MixBlendMode.IsSome && st.MixBlendMode <> Some "normal")
        || (st.Opacity |> Option.defaultValue 1.0) < 1.0
        || (st.StackPaintFlags &&& (Browser.Style.StackPaintClipPath ||| Browser.Style.StackPaintMask)) <> 0
        || st.Position = Browser.Style.Fixed
        || st.Position = Browser.Style.Sticky
    let unionBoxPaint (ax: float) (ay: float) (b: IncrementalLayout.MLayoutBox) (st: Browser.Style.Style) =
        let wPos = max 0.0 b.width
        let hPos = max 0.0 b.height
        let mutable lx = 0.0
        let mutable rx = wPos
        let mutable ty = 0.0
        let mutable by = hPos
        match st.OutlineWidth with
        | Some ow when ow > 0.0 ->
            let ext = ow + max 0.0 (st.OutlineOffset |> Option.defaultValue 0.0)
            lx <- min lx (-ext); rx <- max rx (wPos + ext)
            ty <- min ty (-ext); by <- max by (hPos + ext)
        | _ -> ()
        match st.BoxShadow with
        | Some shadows ->
            for sh in shadows do
                if not sh.Inset then
                    let pad = max 0.0 sh.BlurRadius * 3.0 + abs sh.SpreadRadius + 8.0
                    lx <- min lx (min 0.0 (sh.OffsetX - pad))
                    rx <- max rx (wPos + max 0.0 (sh.OffsetX + pad))
                    ty <- min ty (min 0.0 (sh.OffsetY - pad))
                    by <- max by (hPos + max 0.0 (sh.OffsetY + pad))
        | None -> ()
        match st.TextShadow with
        | Some tshadows ->
            for sh in tshadows do
                let pad = max 0.0 sh.BlurRadius * 3.0 + 4.0
                lx <- min lx (min 0.0 (sh.OffsetX - pad))
                rx <- max rx (wPos + max 0.0 (sh.OffsetX + pad))
                ty <- min ty (min 0.0 (sh.OffsetY - pad))
                by <- max by (hPos + max 0.0 (sh.OffsetY + pad))
        | None -> ()
        if b.tag = "text" then
            let overhang = max 2.0 (max 0.0 (st.FontSize - hPos) * 0.5 + 2.0)
            lx <- min lx (-overhang); rx <- max rx (wPos + overhang)
            ty <- min ty (-overhang); by <- max by (hPos + overhang)
        let pad = 4.0
        unionRect (ax + lx - pad) (ay + ty - pad) (rx - lx + pad * 2.0) (by - ty + pad * 2.0)
    let rec walk (ax: float) (ay: float) (oldBox: IncrementalLayout.MLayoutBox) (newBox: IncrementalLayout.MLayoutBox) =
        if not ok || obj.ReferenceEquals(oldBox, newBox) then ()
        elif oldBox.x <> newBox.x || oldBox.y <> newBox.y || oldBox.width <> newBox.width || oldBox.height <> newBox.height
             || oldBox.tag = "svg" || newBox.tag = "svg"
             || (newBox.nodeId > 0 && Map.containsKey newBox.nodeId doc.InnerScroll) then
            ok <- false
        else
            let styleChanged = not (obj.ReferenceEquals(oldBox.style, newBox.style))
            if isUnsafeStyle oldBox.style || isUnsafeStyle newBox.style
               || (styleChanged && (newBox.tag = "html" || newBox.tag = "body")) then
                ok <- false
            else
                let bx = ax + newBox.x
                let by = ay + newBox.y
                if styleChanged then
                    unionBoxPaint bx by oldBox oldBox.style
                    unionBoxPaint bx by newBox newBox.style
                let rec walkKids os ns =
                    if not ok then ()
                    else
                        match os, ns with
                        | [], [] -> ()
                        | oc :: orest, nc :: nrest ->
                            walk bx by oc nc
                            walkKids orest nrest
                        | _ -> ok <- false
                walkKids oldBox.children newBox.children
    walk 0.0 0.0 prevRoot newRoot
    if ok && hasRect && maxX > minX && maxY > minY then
        Some (prevRoot, newRoot, { x = minX; y = minY; width = maxX - minX; height = maxY - minY })
    else None

let private computeLayoutDamagePatch (doc: Document) (viewW: float) (viewH: float) (prevRoot: IncrementalLayout.MLayoutBox) (newRoot: IncrementalLayout.MLayoutBox) : (IncrementalLayout.MLayoutBox * IncrementalLayout.MLayoutBox * DamageTracker.Rect) option =
    let maxVisited = 4096
    let mutable visited = 0
    let mutable ok = true
    let mutable hasRect = false
    let mutable minX = System.Double.PositiveInfinity
    let mutable minY = System.Double.PositiveInfinity
    let mutable maxX = System.Double.NegativeInfinity
    let mutable maxY = System.Double.NegativeInfinity
    let unionRect x y w h =
        if not hasRect then
            hasRect <- true
            minX <- x; minY <- y; maxX <- x + w; maxY <- y + h
        else
            if x < minX then minX <- x
            if y < minY then minY <- y
            if x + w > maxX then maxX <- x + w
            if y + h > maxY then maxY <- y + h
    let isUnsafeStyle (st: Browser.Style.Style) =
        st.Transform.IsSome
        || st.Filter.IsSome
        || st.BackdropFilter.IsSome
        || (st.MixBlendMode.IsSome && st.MixBlendMode <> Some "normal")
        || (st.Opacity |> Option.defaultValue 1.0) < 1.0
        || (st.StackPaintFlags &&& (Browser.Style.StackPaintClipPath ||| Browser.Style.StackPaintMask)) <> 0
        || st.Position = Browser.Style.Fixed
        || st.Position = Browser.Style.Sticky
    let unionBoxPaint (ax: float) (ay: float) (b: IncrementalLayout.MLayoutBox) (st: Browser.Style.Style) =
        let wPos = max 0.0 b.width
        let hPos = max 0.0 b.height
        let mutable lx = 0.0
        let mutable rx = wPos
        let mutable ty = 0.0
        let mutable by = hPos
        match st.OutlineWidth with
        | Some ow when ow > 0.0 ->
            let ext = ow + max 0.0 (st.OutlineOffset |> Option.defaultValue 0.0)
            lx <- min lx (-ext); rx <- max rx (wPos + ext)
            ty <- min ty (-ext); by <- max by (hPos + ext)
        | _ -> ()
        match st.BoxShadow with
        | Some shadows ->
            for sh in shadows do
                if not sh.Inset then
                    let pad = max 0.0 sh.BlurRadius * 3.0 + abs sh.SpreadRadius + 8.0
                    lx <- min lx (min 0.0 (sh.OffsetX - pad))
                    rx <- max rx (wPos + max 0.0 (sh.OffsetX + pad))
                    ty <- min ty (min 0.0 (sh.OffsetY - pad))
                    by <- max by (hPos + max 0.0 (sh.OffsetY + pad))
        | None -> ()
        match st.TextShadow with
        | Some tshadows ->
            for sh in tshadows do
                let pad = max 0.0 sh.BlurRadius * 3.0 + 4.0
                lx <- min lx (min 0.0 (sh.OffsetX - pad))
                rx <- max rx (wPos + max 0.0 (sh.OffsetX + pad))
                ty <- min ty (min 0.0 (sh.OffsetY - pad))
                by <- max by (hPos + max 0.0 (sh.OffsetY + pad))
        | None -> ()
        if b.tag = "text" then
            let overhang = max 2.0 (max 0.0 (st.FontSize - hPos) * 0.5 + 2.0)
            lx <- min lx (-overhang); rx <- max rx (wPos + overhang)
            ty <- min ty (-overhang); by <- max by (hPos + overhang)
        let pad = 4.0
        unionRect (ax + lx - pad) (ay + ty - pad) (rx - lx + pad * 2.0) (by - ty + pad * 2.0)
    let rec unionSubtree (ax: float) (ay: float) (b: IncrementalLayout.MLayoutBox) =
        if not ok then ()
        else
            visited <- visited + 1
            if visited > maxVisited
               || b.tag = "svg"
               || isUnsafeStyle b.style
               || (b.nodeId > 0 && Map.containsKey b.nodeId doc.InnerScroll) then
                ok <- false
            else
                unionBoxPaint ax ay b b.style
                if not (Style.clipsOverflow b.style) then
                    let mutable cur = b.children
                    while ok && not cur.IsEmpty do
                        let c = cur.Head
                        unionSubtree (ax + c.x) (ay + c.y) c
                        cur <- cur.Tail
    let hasStackingChange (os: Browser.Style.Style) (ns: Browser.Style.Style) =
        os.ZIndex <> ns.ZIndex
        || os.Isolation <> ns.Isolation
        || os.StackPaintFlags <> ns.StackPaintFlags
        || os.Position <> ns.Position
    let hasHtmlBodyBgChange (tag: string) (os: Browser.Style.Style) (ns: Browser.Style.Style) =
        (tag = "html" || tag = "body")
        && (os.BackgroundColor <> ns.BackgroundColor || os.BackgroundImage <> ns.BackgroundImage)
    let rec walk (oax: float) (oay: float) (nax: float) (nay: float) (oldBox: IncrementalLayout.MLayoutBox) (newBox: IncrementalLayout.MLayoutBox) =
        if not ok || obj.ReferenceEquals(oldBox, newBox) then ()
        else
            visited <- visited + 1
            if visited > maxVisited
               || oldBox.tag = "svg" || newBox.tag = "svg"
               || isUnsafeStyle oldBox.style || isUnsafeStyle newBox.style
               || (oldBox.nodeId > 0 && Map.containsKey oldBox.nodeId doc.InnerScroll)
               || (newBox.nodeId > 0 && Map.containsKey newBox.nodeId doc.InnerScroll) then
                ok <- false
            else
                let obx = oax + oldBox.x
                let oby = oay + oldBox.y
                let nbx = nax + newBox.x
                let nby = nay + newBox.y
                let styleChanged =
                    not (obj.ReferenceEquals(oldBox.style, newBox.style))
                    && oldBox.style <> newBox.style
                if styleChanged && (hasStackingChange oldBox.style newBox.style
                                    || hasHtmlBodyBgChange oldBox.tag oldBox.style newBox.style
                                    || hasHtmlBodyBgChange newBox.tag oldBox.style newBox.style) then
                    ok <- false
                elif oldBox.x <> newBox.x || oldBox.y <> newBox.y
                     || oldBox.width <> newBox.width || oldBox.height <> newBox.height
                     || oldBox.tag <> newBox.tag then
                    if Style.clipsOverflow oldBox.style && Style.clipsOverflow newBox.style then
                        unionBoxPaint obx oby oldBox oldBox.style
                        unionBoxPaint nbx nby newBox newBox.style
                    else
                        unionSubtree obx oby oldBox
                        unionSubtree nbx nby newBox
                else
                    if styleChanged || oldBox.text <> newBox.text then
                        unionBoxPaint obx oby oldBox oldBox.style
                        unionBoxPaint nbx nby newBox newBox.style
                    if not (obj.ReferenceEquals(oldBox.children, newBox.children)) then
                        let mutable os = oldBox.children
                        let mutable ns = newBox.children
                        let mutable matched = true
                        while ok && matched && not os.IsEmpty && not ns.IsEmpty do
                            walk obx oby nbx nby os.Head ns.Head
                            os <- os.Tail
                            ns <- ns.Tail
                        while ok && not os.IsEmpty do
                            matched <- false
                            let c = os.Head
                            unionSubtree (obx + c.x) (oby + c.y) c
                            os <- os.Tail
                        while ok && not ns.IsEmpty do
                            matched <- false
                            let c = ns.Head
                            unionSubtree (nbx + c.x) (nby + c.y) c
                            ns <- ns.Tail
    walk 0.0 0.0 0.0 0.0 prevRoot newRoot
    let inline isFinite (x: float) = not (System.Double.IsNaN x || System.Double.IsInfinity x)
    let clipX0 = max doc.ScrollX minX
    let clipY0 = max doc.ScrollY minY
    let clipX1 = min (doc.ScrollX + viewW) maxX
    let clipY1 = min (doc.ScrollY + viewH) maxY
    let clipArea =
        if clipX1 > clipX0 && clipY1 > clipY0 then (clipX1 - clipX0) * (clipY1 - clipY0)
        else 0.0
    if ok && hasRect && maxX > minX && maxY > minY
       && isFinite minX && isFinite minY
       && isFinite maxX && isFinite maxY
       && clipArea <= 0.5 * viewW * viewH then
        Some (prevRoot, newRoot, { x = minX; y = minY; width = maxX - minX; height = maxY - minY })
    else None

let private computeSubtreeInkPatch
    (doc: Document)
    (prevRoot: IncrementalLayout.MLayoutBox)
    (newRoot: IncrementalLayout.MLayoutBox)
    (replaced: Dictionary<obj, IncrementalLayout.MLayoutBox>)
    (oldB: IncrementalLayout.MLayoutBox)
    (newB: IncrementalLayout.MLayoutBox)
    (absBX: float)
    (absBY: float)
    : (IncrementalLayout.MLayoutBox * IncrementalLayout.MLayoutBox * DamageTracker.Rect) option =
    let mutable ok =
        oldB.tag <> "svg" && oldB.tag <> "html" && oldB.tag <> "body"
        && newB.tag <> "svg" && newB.tag <> "html" && newB.tag <> "body"
    let mutable hasRect = false
    let mutable minX = System.Double.PositiveInfinity
    let mutable minY = System.Double.PositiveInfinity
    let mutable maxX = System.Double.NegativeInfinity
    let mutable maxY = System.Double.NegativeInfinity
    let isUnsafeStyle (st: Browser.Style.Style) =
        st.Transform.IsSome
        || st.Filter.IsSome
        || st.BackdropFilter.IsSome
        || (st.MixBlendMode.IsSome && st.MixBlendMode <> Some "normal")
        || (st.Opacity |> Option.defaultValue 1.0) < 1.0
        || (st.StackPaintFlags &&& (Browser.Style.StackPaintClipPath ||| Browser.Style.StackPaintMask)) <> 0
        || st.Position = Browser.Style.Fixed
        || st.Position = Browser.Style.Sticky
    let unionBoxPaint (ax: float) (ay: float) (b: IncrementalLayout.MLayoutBox) (st: Browser.Style.Style) =
        let wPos = max 0.0 b.width
        let hPos = max 0.0 b.height
        let mutable lx = 0.0
        let mutable rx = wPos
        let mutable ty = 0.0
        let mutable by = hPos
        match st.OutlineWidth with
        | Some ow when ow > 0.0 ->
            let ext = ow + max 0.0 (st.OutlineOffset |> Option.defaultValue 0.0)
            lx <- min lx (-ext); rx <- max rx (wPos + ext)
            ty <- min ty (-ext); by <- max by (hPos + ext)
        | _ -> ()
        match st.BoxShadow with
        | Some shadows ->
            for sh in shadows do
                if not sh.Inset then
                    let pad = max 0.0 sh.BlurRadius * 3.0 + abs sh.SpreadRadius + 8.0
                    lx <- min lx (min 0.0 (sh.OffsetX - pad))
                    rx <- max rx (wPos + max 0.0 (sh.OffsetX + pad))
                    ty <- min ty (min 0.0 (sh.OffsetY - pad))
                    by <- max by (hPos + max 0.0 (sh.OffsetY + pad))
        | None -> ()
        match st.TextShadow with
        | Some tshadows ->
            for sh in tshadows do
                let pad = max 0.0 sh.BlurRadius * 3.0 + 4.0
                lx <- min lx (min 0.0 (sh.OffsetX - pad))
                rx <- max rx (wPos + max 0.0 (sh.OffsetX + pad))
                ty <- min ty (min 0.0 (sh.OffsetY - pad))
                by <- max by (hPos + max 0.0 (sh.OffsetY + pad))
        | None -> ()
        if b.tag = "text" then
            let overhang = max 2.0 (max 0.0 (st.FontSize - hPos) * 0.5 + 2.0)
            lx <- min lx (-overhang); rx <- max rx (wPos + overhang)
            ty <- min ty (-overhang); by <- max by (hPos + overhang)
        let pad = 4.0
        let x = ax + lx - pad
        let y = ay + ty - pad
        let x1 = ax + rx + pad
        let y1 = ay + by + pad
        if not hasRect then
            hasRect <- true
            minX <- x; minY <- y; maxX <- x1; maxY <- y1
        else
            if x < minX then minX <- x
            if y < minY then minY <- y
            if x1 > maxX then maxX <- x1
            if y1 > maxY then maxY <- y1
    // O(depth): check every spine box recorded in replaced.
    if ok then
        for KeyValue(k, nb) in replaced do
            let ob = k :?> IncrementalLayout.MLayoutBox
            if isUnsafeStyle ob.style || isUnsafeStyle nb.style
               || (nb.nodeId > 0 && Map.containsKey nb.nodeId doc.InnerScroll) then
                ok <- false
    if ok then
        if Style.clipsOverflow oldB.style && Style.clipsOverflow newB.style then
            unionBoxPaint absBX absBY oldB oldB.style
            unionBoxPaint absBX absBY newB newB.style
        else
            let rec walkSub (ax: float) (ay: float) (b: IncrementalLayout.MLayoutBox) =
                if not ok then ()
                elif b.tag = "svg" || isUnsafeStyle b.style
                     || (b.nodeId > 0 && Map.containsKey b.nodeId doc.InnerScroll) then
                    ok <- false
                else
                    unionBoxPaint ax ay b b.style
                    if not (Style.clipsOverflow b.style) then
                        for c in b.children do
                            if ok then walkSub (ax + c.x) (ay + c.y) c
            walkSub absBX absBY oldB
            walkSub absBX absBY newB
    if ok && hasRect && maxX > minX && maxY > minY then
        Some (prevRoot, newRoot, { x = minX; y = minY; width = maxX - minX; height = maxY - minY })
    else None

let private layoutForCore reason settleFonts (doc: Document) width height =
    doc.LastStyleRead <- None
    doc.ClientBoxes <- None
    doc.SvgScenes.Clear()
    // Cached subtrees can contain media-query results and viewport-relative
    // values even when their own available width has not changed.
    if width <> doc.ViewWidth || height <> doc.ViewHeight then
        clearLayoutCache doc
        doc.LastScrollbarWidth <- 0.0
        doc.LastScrollbarBottom <- 0.0
    let pairedState =
        match doc.ScrollbarProbe with
        | Some state when obj.ReferenceEquals(doc.Cache, state.Published) && doc.Cache.Version = state.PublishedVersion -> Some state
        | _ -> None
    let probeCache, probeContents, paired =
        match pairedState with
        | Some state -> state.ProbeCache, state.ProbeContents, true
        | None when doc.Cache.Entries.Count = 0 ->
            doc.SelectiveImageUnsafe <- false
            doc.Cache, Map.empty, false
        | None -> doc.Cache, doc.CacheContents, false
    let ctx = { Units.Context.defaults with ViewportWidth = width; ViewportHeight = height; QuirksMode = doc.QuirksMode; ScrollX = doc.ScrollX; ScrollY = doc.ScrollY }
    let mediaEnv = Cascade.getMediaEnvironment ()
    let prevScrollbarWidth = doc.LastScrollbarWidth
    let prevLayoutForDamage = doc.PrevLayout
    let prevSnapForDamage = doc.LastLayoutSnapshot
    let prevHasScrollState = doc.HasScrollStateContainers
    let paintPatched =
        if not (doc.Root.dirty || doc.Root.subtreeDirty) || doc.Cache.Entries.Count = 0 || doc.HasScrollStateContainers
           || not doc.PendingImages.IsEmpty || doc.PendingFonts then None
        else
            match doc.PrevLayout, doc.LastLayoutSnapshot with
            | Some prevRoot, Some (snapSheet, snapW, snapH, snapEnv, snapFontVer, snapSelVer)
                when obj.ReferenceEquals(snapSheet, doc.Sheet)
                     && snapW = width && snapH = height && snapEnv = mediaEnv
                     && snapFontVer = doc.FontVersion
                     && snapSelVer = doc.Factory.hooks.selectorStateVersion ->
                let patchSw = if doc.TraceLayout.IsSome then Some (System.Diagnostics.Stopwatch.StartNew()) else None
                let applyPatch (label: string) newRoot newCache (touchedIds: HashSet<int>) (replaced: Dictionary<obj, IncrementalLayout.MLayoutBox>) dirtyOpt =
                    match patchSw, doc.TraceLayout with
                    | Some sw, Some trace ->
                        trace (sprintf "%s ms=%d touched=%d" label sw.ElapsedMilliseconds touchedIds.Count)
                    | _ -> ()
                    doc.Cache <- newCache
                    doc.Layout <- Some newRoot
                    doc.PrevLayout <- Some newRoot
                    doc.CachedCascades <- None
                    match doc.PaintOrder with
                    | Some (orderRoot, plan) when obj.ReferenceEquals(orderRoot, prevRoot) ->
                        doc.PaintOrder <- Some (newRoot, IncrementalLayout.rekeyStackingPlan plan replaced)
                    | _ -> ()
                    doc.LastPaintOnlyPatch <- dirtyOpt
                    for tid in touchedIds do
                        doc.FlexMeasurements.Remove tid |> ignore
                        doc.FlexFinalMemo.Remove tid |> ignore
                    match doc.ScrollbarProbe with
                    | Some state when obj.ReferenceEquals(state.Published, doc.Cache) && state.PublishedVersion = doc.Cache.Version -> ()
                    | Some state ->
                        if not (obj.ReferenceEquals(state.ProbeCache, newCache)) then
                            for tid in touchedIds do IncrementalLayout.removeLayoutCache tid state.ProbeCache
                        doc.ScrollbarProbe <- Some { state with Published = newCache; PublishedVersion = newCache.Version }
                    | None -> ()
                    IncrementalLayout.finishViewportLayout doc.Root
                    Some newRoot
                match IncrementalLayout.tryPatchPaintOnlyLayout doc.Root prevRoot doc.Cache doc.Sheet doc.StyleCache ctx with
                | Some (newRoot, newCache, touchedIds, replaced) ->
                    applyPatch "paint-only patch" newRoot newCache touchedIds replaced (computePaintOnlyPatch doc prevRoot newRoot)
                | None ->
                    let previousPass = IncrementalLayout.captureLayoutPass ()
                    IncrementalLayout.restoreLayoutPass doc.LayoutPass
                    useUserAgentOrigin ()
                    try
                        match IncrementalLayout.tryPatchContainedSubtree doc.Root prevRoot doc.Cache doc.Sheet doc.StyleCache ctx doc.InnerScroll with
                        | Some (newRoot, newCache, touchedIds, replaced, oldB, newB, absBX, absBY) ->
                            doc.LayoutPass <- IncrementalLayout.captureLayoutPass ()
                            applyPatch "contained-subtree patch" newRoot newCache touchedIds replaced
                                (computeSubtreeInkPatch doc prevRoot newRoot replaced oldB newB absBX absBY)
                        | None -> None
                    finally
                        IncrementalLayout.restoreLayoutPass previousPass
            | _ -> None
    match paintPatched with
    | Some patchedRoot -> patchedRoot
    | None ->
    doc.ScrollbarProbe <- None
    let previousPass = IncrementalLayout.captureLayoutPass()
    IncrementalLayout.restoreLayoutPass doc.LayoutPass
    useUserAgentOrigin ()
    try
        match doc.CachedCascades with
        | Some (_, _, _, env, _, _) when env <> mediaEnv ->
            doc.FlexMeasurements.Clear()
            doc.FlexFinalMemo.Clear()
        | _ -> ()
        let cachedCascadesDict =
            if doc.Root.dirty || doc.Root.subtreeDirty then
                Dictionary<int, Map<string, CssParser.Value>>()
            else
                match doc.CachedCascades with
                | Some (sheet, w, h, env, ver, dict)
                    when obj.ReferenceEquals(sheet, doc.Sheet)
                         && w = width && h = height && env = mediaEnv
                         && ver = doc.InvalidationVersion -> dict
                | _ -> Dictionary<int, Map<string, CssParser.Value>>()
        let selectors = IncrementalLayout.layoutSelectorsWithFlexCaches cachedCascadesDict doc.FlexMeasurements doc.FlexFinalMemo
        let wideEvaluations =
            if doc.ProfileSelectors && reason = "frame" then
                doc.ProfileSelectors <- false
                Some (HashSet<int>())
            else None
        let runLayout work pass available cache contents =
            let layoutSw = if doc.TraceLayout.IsSome then Some (System.Diagnostics.Stopwatch.StartNew()) else None
            let stats = IncrementalLayout.createStats ()
            if doc.TraceLayout.IsSome then stats.traceProfile <- true
            stats.selectors <- Some selectors
            let candidateReport =
                match wideEvaluations, doc.TraceLayout with
                | Some wide, Some trace ->
                    let rows = Cascade.CandidateTrace(HashIdentity.Reference)
                    let counts = Dictionary<string,int>()
                    let seen = HashSet<int>()
                    stats.candidateTrace <- Some rows
                    stats.traceEvaluation <- Some (fun n canonical container ->
                        let priorWide = available <> width && wide.Contains n.id
                        if available = width then wide.Add n.id |> ignore
                        let repeat = not (seen.Add n.id)
                        let kind = match n.kind with TextNode _ -> "text" | _ -> "element"
                        let why = if not canonical then "noncanonical" elif container then "container" else "first"
                        let k = why + "/" + kind + (if priorWide then "/wide" else "/new") + (if repeat then "/repeat" else "/once")
                        let count = match counts.TryGetValue k with true, v -> v | _ -> 0
                        counts.[k] <- count + 1)
                    Some (fun () ->
                        let sb = System.Text.StringBuilder()
                        let emit s =
                            sb.Append(s: string).Append('\n') |> ignore
                            if sb.Length >= 8192 then
                                trace (sb.ToString())
                                sb.Clear() |> ignore
                        for KeyValue(k, count) in counts do emit ("eval " + k + " " + string count)
                        for KeyValue(_, row) in rows do
                            row.Rule.Selectors |> List.iteri (fun i sel ->
                                let family =
                                    match Cascade.getKeySelector sel with
                                    | CssParser.Id _ -> "id" | CssParser.Class _ -> "class"
                                    | CssParser.Element _ -> "tag" | _ -> "universal"
                                emit (String.concat "\t" ["arm"; row.Source; string row.Order; string i; family
                                                          string row.Visits; string row.Hits.[i]; string row.Misses.[i]
                                                          string row.WrongKey.[i]; CssParser.selectorProfileLabel sel]))
                        if sb.Length > 0 then trace (sb.ToString()))
                | _ -> None
            match doc.TraceLayout with
            | Some trace ->
                stats.styleWork <- Some (Cascade.createStyleCacheWork ())
                stats.traceShadowSheet <- Some trace
                trace ("begin " + reason + " change=" + doc.LastLayoutChange + " width=" + string available +
                       " entries=" + string (cache: IncrementalLayout.LayoutCache).Entries.Count + " published=" + string doc.Cache.Entries.Count)
                if reason <> "frame" then
                    // Emit partial counts before a page-script watchdog can interrupt the pass.
                    let counts = Dictionary<string, int>()
                    let describe (node: DomNode) =
                        let tag = match node.kind with ElementNode (t, _, _, _) -> t | TextNode _ -> "#text" | CommentNode _ -> "#comment"
                        tag + "#" + string node.id
                    let record prefix (node: DomNode) why =
                        let key = prefix + why
                        let n = match counts.TryGetValue key with true, old -> old + 1 | _ -> 1
                        counts.[key] <- n
                        if n <= 4 || (n &&& (n - 1)) = 0 then
                            trace (key + " count=" + string n + " node=" + describe node +
                                   " parent=" + (node.parent |> Option.map describe |> Option.defaultValue "-"))
                    stats.traceMiss <- Some (record "miss:")
                    stats.traceDependent <- Some (record "mark:")
            | None -> ()
            match work with
            | Some (counts: Dictionary<int,int>) ->
                let previous = stats.traceMiss
                stats.traceMiss <- Some (fun n reason ->
                    let count = match counts.TryGetValue n.id with true, value -> value | _ -> 0
                    counts.[n.id] <- count + 1
                    match previous with Some trace -> trace n reason | None -> ())
            | None -> ()
            let previousTextTrace = doc.Fonts.TraceText
            let textTrace : Fonts.TextWork option =
                doc.TraceLayout |> Option.map (fun _ ->
                    { Widths = 0; Lookups = 0; Shapes = 0; Segments = 0; LineLayouts = 0; PreservedLineLayouts = 0 })
            doc.Fonts.TraceText <- textTrace
            let styleWork = stats.styleWork
            let existingStyleCache = doc.StyleCache
            let result, contents =
                try
                    ResourceStore.withLayoutOwner doc.Resources doc.Root (fun () ->
                        IncrementalLayout.withContentsRelayout contents (fun () ->
                            IncrementalLayout.layoutViewportPassWithStyleCache existingStyleCache pass doc.Root available height doc.Sheet ctx cache stats))
                finally
                    doc.Fonts.TraceText <- previousTextTrace
            let _, _, _, styles = result
            doc.StyleCache <- Some styles
            doc.StyleCacheSheet <- Some doc.Sheet
            match candidateReport with Some report -> report () | None -> ()
            match doc.TraceLayout, textTrace with
            | Some trace, Some t ->
                trace ("text widths=" + string t.Widths + " runLookups=" + string t.Lookups +
                       " shapes=" + string t.Shapes + " segmentations=" + string t.Segments +
                       " lineLayouts=" + string t.LineLayouts + " preserved=" + string t.PreservedLineLayouts)
            | _ -> ()
            match doc.TraceLayout, styleWork with
            | Some trace, Some w ->
                trace ("styleInputs width=" + string available + " hits=" + string w.InputHits +
                       " misses=" + string w.InputMisses + " presentationalBypasses=" + string w.PresentationalBypasses +
                       " keyHashes=" + string w.KeyHashes + " hashMapEntries=" + string w.HashMapEntries +
                       " keyEquals=" + string w.KeyEquals + " mapEquals=" + string w.MapEquals +
                       " sameMap=" + string w.SameMap + " distinctMapLeftEntries=" + string w.DistinctMapLeftEntries)
                trace ("styleIntern width=" + string available + " hits=" + string w.InternHits +
                       " misses=" + string w.InternMisses + " hitComputedEntries=" + string w.HitComputedEntries +
                       " missComputedEntries=" + string w.MissComputedEntries + " conversions=" + string w.Conversions)
            | _ -> ()
            match doc.TraceLayout with
            | Some trace ->
                let _, _, _, styles = result
                let toMs ticks = (ticks * 1000L) / System.Diagnostics.Stopwatch.Frequency
                let totalMs = match layoutSw with Some sw -> sw.ElapsedMilliseconds | None -> 0L
                trace (sprintf "end %s totalMs=%d cascadeMs=%d resolveMs=%d styleMs=%d pseudoMs=%d boxes=%d reused=%d styleHits=%d styleMisses=%d cascadeReuses=%d"
                           reason totalMs (toMs stats.cascadeTicks) (toMs stats.styleResolveTicks) (toMs stats.styleTicks) (toMs stats.pseudoTicks)
                           stats.layoutsComputed stats.cacheHits styles.Hits styles.Misses stats.matchReuses)
            | None -> ()
            result, contents
        let checkScrollbarState (rootBox: IncrementalLayout.MLayoutBox) =
            let html =
                if rootBox.tag = "html" then rootBox
                else
                    let mutable found = rootBox
                    let mutable cur = rootBox.children
                    while obj.ReferenceEquals(found, rootBox) && not cur.IsEmpty do
                        if cur.Head.tag = "html" then found <- cur.Head
                        cur <- cur.Tail
                    found
            let stBoxes = ResizeArray<IncrementalLayout.MLayoutBox>(64)
            let stAx = ResizeArray<float>(64)
            let stAy = ResizeArray<float>(64)
            let stExt = ResizeArray<bool>(64)
            stBoxes.Add rootBox
            stAx.Add 0.0
            stAy.Add 0.0
            stExt.Add true
            let mutable maxBottom = rootBox.y + rootBox.height
            let mutable maxExtW = rootBox.x + rootBox.width
            let mutable maxExtH = maxBottom
            while stBoxes.Count > 0 do
                let idx = stBoxes.Count - 1
                let box = stBoxes.[idx]
                let ax = stAx.[idx]
                let ay = stAy.[idx]
                let countExt = stExt.[idx]
                stBoxes.RemoveAt idx
                stAx.RemoveAt idx
                stAy.RemoveAt idx
                stExt.RemoveAt idx
                let x = ax + box.x
                let y = ay + box.y
                let ownW = x + box.width
                let ownH = y + box.height
                if ownH > maxBottom then maxBottom <- ownH
                if countExt then
                    if ownW > maxExtW then maxExtW <- ownW
                    if ownH > maxExtH then maxExtH <- ownH
                let isHtmlOrBody = box.tag = "html" || box.tag = "body"
                let clipsY =
                    not isHtmlOrBody &&
                    (match box.style.OverflowY with
                     | Some Style.Hidden | Some Style.Scroll | Some Style.Auto | Some Style.Clip -> true
                     | _ -> false)
                if not clipsY then
                    let clipsX =
                        not isHtmlOrBody &&
                        (match box.style.OverflowX with
                         | Some Style.Hidden | Some Style.Scroll | Some Style.Auto | Some Style.Clip -> true
                         | _ -> false)
                    let childExt = countExt && not clipsX
                    let mutable cur = box.children
                    while not cur.IsEmpty do
                        let child = cur.Head
                        if child.style.Position <> Style.Fixed then
                            stBoxes.Add child
                            stAx.Add x
                            stAy.Add y
                            stExt.Add childExt
                        cur <- cur.Tail
            let rootCanScroll =
                match html.style.OverflowY with
                | Some Style.Hidden | Some Style.Clip -> false
                | _ -> true
            let stable = match html.style.ScrollbarGutter with Some (Style.ScrollbarGutterStable _) -> true | _ -> false
            html, rootCanScroll, stable, maxBottom, maxExtW, maxExtH
        let noteUnsafe () =
            if not doc.SelectiveImageUnsafe && IncrementalLayout.selectiveImageUnsafeThisLayout () then
                match doc.TraceLayout with
                | Some trace -> trace ("selective-image-unsafe " + IncrementalLayout.selectiveImageUnsafeReasonThisLayout ())
                | None -> ()
            doc.SelectiveImageUnsafe <-
                doc.SelectiveImageUnsafe || IncrementalLayout.selectiveImageUnsafeThisLayout ()
        let mutable attemptedNarrow = None
        let hintScrollbar =
            if doc.CaptureScrollbar.IsNone && width = doc.ViewWidth && height = doc.ViewHeight then
                match pairedState with
                | Some state when state.ScrollbarWidth > 0.0 && width > state.ScrollbarWidth
                                  && state.LastBottom > height * 1.15 ->
                    Some (state.ScrollbarWidth, true, false)
                | None when doc.LastScrollbarWidth > 0.0 && width > doc.LastScrollbarWidth
                            && doc.LastScrollbarBottom > height * 1.15 ->
                    Some (doc.LastScrollbarWidth, false, false)
                | None when doc.Cache.Entries.Count = 0 && not doc.OverlayScrollbars
                            && doc.Factory.nextId > 512 ->
                    let swHint, updatedStyleCache, rootBodyFonts =
                        IncrementalLayout.rootScrollbarHintWithCache doc.StyleCache doc.Root doc.Sheet ctx width
                    match updatedStyleCache with
                    | Some sc ->
                        doc.StyleCache <- Some sc
                        doc.StyleCacheSheet <- Some doc.Sheet
                    | None -> ()
                    doc.RootAndBodyFontFamilies <- rootBodyFonts
                    match swHint with
                    | ValueSome sw when sw > 0.0 && width > sw -> Some (sw, false, true)
                    | _ -> None
                | _ -> None
            else None
        let steadyNarrow =
            match hintScrollbar with
            | Some (hintSw, isPaired, isColdSpeculative) ->
                let narrowPass = if isPaired then IncrementalLayout.ScrollbarProbe else IncrementalLayout.Standalone
                let (narrowBox0, narrowCache0, _, _), narrowContents0 =
                    runLayout None narrowPass (width - hintSw) doc.Cache doc.CacheContents
                noteUnsafe ()
                let mutable narrowBox = narrowBox0
                let mutable narrowCache = narrowCache0
                let mutable narrowContents = narrowContents0
                let mutable abortCold = false
                if isColdSpeculative then
                    let changed =
                        match settleFonts with
                        | Some settle when Fonts.hasPending doc.Fonts -> settle doc
                        | _ -> false
                    if changed then
                        let _, _, _, probeBottom, _, _ = checkScrollbarState narrowBox
                        if probeBottom > height * 2.0 then
                            let (nb2, nc2, _, _), ncont2 =
                                runLayout None narrowPass (width - hintSw) doc.Cache doc.CacheContents
                            noteUnsafe ()
                            narrowBox <- nb2
                            narrowCache <- nc2
                            narrowContents <- ncont2
                        else
                            abortCold <- true
                if abortCold then
                    None
                else
                    let threshold = if isColdSpeculative then height * 2.0 else height * 1.15
                    let narrowHtml, rootCanScroll, stable, narrowBottom, narrowExtW, narrowExtH = checkScrollbarState narrowBox
                    if rootCanScroll && not stable && narrowHtml.style.ScrollbarWidth = hintSw
                       && narrowBottom > threshold then
                        if isPaired then IncrementalLayout.finishViewportLayout doc.Root
                        doc.ScrollbarProbe <- Some {
                            Published = narrowCache
                            PublishedVersion = narrowCache.Version
                            ProbeCache = IncrementalLayout.emptyLayoutCache ()
                            ProbeContents = Map.empty
                            ScrollbarWidth = hintSw
                            LastBottom = narrowBottom
                        }
                        doc.LastScrollbarWidth <- hintSw
                        doc.LastScrollbarBottom <- narrowBottom
                        doc.LastContentExtent <- Some (narrowBox, narrowExtW, narrowExtH)
                        Some (narrowBox, narrowCache, narrowContents)
                    else
                        attemptedNarrow <- Some (narrowBox, narrowCache, narrowContents, hintSw, narrowBottom, narrowExtW, narrowExtH)
                        None
            | None -> None
        let rec chooseViewport () =
            match steadyNarrow with
            | Some res -> res
            | None ->
                let fallbackProbeCache, fallbackProbeContents, fallbackPaired =
                    match pairedState with
                    | Some state when state.ProbeCache.Entries.Count = 0 -> doc.Cache, doc.CacheContents, false
                    | _ -> probeCache, probeContents, paired
                let fallbackProbeCache =
                    match attemptedNarrow with
                    | Some (_, nc, _, _, _, _, _) when obj.ReferenceEquals(fallbackProbeCache, nc) ->
                        IncrementalLayout.cloneLayoutCache fallbackProbeCache
                    | _ -> fallbackProbeCache
                let probePass =
                    if attemptedNarrow.IsSome && fallbackPaired then IncrementalLayout.ScrollbarCommit
                    elif fallbackPaired then IncrementalLayout.ScrollbarProbe
                    else IncrementalLayout.Standalone
                let (first, firstCache, _, _), firstContents = runLayout None probePass width fallbackProbeCache fallbackProbeContents
                noteUnsafe ()
                let html, rootCanScroll, stable, firstBottom, firstExtW, firstExtH = checkScrollbarState first
                if not doc.OverlayScrollbars && rootCanScroll && not stable && html.style.ScrollbarWidth > 0.0 &&
                   width > html.style.ScrollbarWidth && firstBottom > height then
                    match doc.CaptureScrollbar, attemptedNarrow with
                    | None, Some (nb, nc, ncontents, sw, nbottom, nExtW, nExtH) when sw = html.style.ScrollbarWidth ->
                        let probeForStore =
                            if obj.ReferenceEquals(firstCache, nc) then IncrementalLayout.cloneLayoutCache firstCache
                            else firstCache
                        doc.ScrollbarProbe <- Some {
                            Published = nc
                            PublishedVersion = nc.Version
                            ProbeCache = probeForStore
                            ProbeContents = firstContents
                            ScrollbarWidth = sw
                            LastBottom = nbottom
                        }
                        doc.LastScrollbarWidth <- sw
                        doc.LastScrollbarBottom <- nbottom
                        doc.LastContentExtent <- Some (nb, nExtW, nExtH)
                        nb, nc, ncontents
                    | _ ->
                        // A cold width probe has discovered the system fonts. Settle them
                        // between passes so the required narrow layout uses the real faces.
                        let changed =
                            match settleFonts with
                            | Some settle when not fallbackPaired && attemptedNarrow.IsNone && doc.CaptureScrollbar.IsNone ->
                                settle doc
                            | _ -> false
                        let work = doc.CaptureScrollbar |> Option.map (fun _ -> Dictionary<int,int>())
                        let (b, c, _, _), contents =
                            if fallbackPaired && attemptedNarrow.IsNone then
                                let commitCache =
                                    if obj.ReferenceEquals(doc.Cache, firstCache) then IncrementalLayout.cloneLayoutCache doc.Cache
                                    else doc.Cache
                                runLayout work IncrementalLayout.ScrollbarCommit (width - html.style.ScrollbarWidth) commitCache doc.CacheContents
                            else
                                let narrowInCache = IncrementalLayout.cloneLayoutCache firstCache
                                runLayout work IncrementalLayout.Standalone (width - html.style.ScrollbarWidth) narrowInCache firstContents
                        match doc.CaptureScrollbar, work with
                        | Some capture, Some counts ->
                            doc.CaptureScrollbar <- None
                            capture first b counts
                        | _ -> ()
                        let narrowHtml, canScroll, isStable, narrowBottom, narrowExtW, narrowExtH = checkScrollbarState b
                        if changed && (not canScroll || isStable || narrowHtml.style.ScrollbarWidth <> html.style.ScrollbarWidth
                                       || narrowBottom <= height * 1.15) then
                            // Just as for a prior frame's hint, recheck marginal overflow
                            // at full width and reuse this pass if a scrollbar still fits.
                            attemptedNarrow <- Some (b, c, contents, html.style.ScrollbarWidth, narrowBottom, narrowExtW, narrowExtH)
                            chooseViewport ()
                        else
                            doc.ScrollbarProbe <- Some {
                                Published = c
                                PublishedVersion = c.Version
                                ProbeCache = firstCache
                                ProbeContents = firstContents
                                ScrollbarWidth = html.style.ScrollbarWidth
                                LastBottom = narrowBottom
                            }
                            doc.LastScrollbarWidth <- html.style.ScrollbarWidth
                            doc.LastScrollbarBottom <- narrowBottom
                            doc.LastContentExtent <- Some (b, narrowExtW, narrowExtH)
                            b, c, contents
                else
                    if fallbackPaired && attemptedNarrow.IsNone then IncrementalLayout.finishViewportLayout doc.Root
                    doc.LastScrollbarWidth <- 0.0
                    doc.LastScrollbarBottom <- firstBottom
                    doc.LastContentExtent <- Some (first, firstExtW, firstExtH)
                    first, firstCache, firstContents
        let box, cache, contents = chooseViewport ()
        noteUnsafe ()
        doc.SelectiveImageUnsafe <-
            doc.SelectiveImageUnsafe || IncrementalLayout.selectiveImageUnsafeThisLayout ()
        doc.Cache <- cache
        doc.CacheContents <- contents
        doc.CachedCascades <- Some (doc.Sheet, width, height, mediaEnv, doc.InvalidationVersion, selectors.Cascades)
        doc.CacheStyleSnapshot <- Some (doc.Sheet, width, height, mediaEnv, doc.FontVersion, doc.Factory.hooks.selectorStateVersion)
        doc.LastLayoutSnapshot <- Some (doc.Sheet, width, height, mediaEnv, doc.FontVersion, doc.Factory.hooks.selectorStateVersion)
        doc.LayoutPass <- IncrementalLayout.captureLayoutPass()
        let postHasScrollState = IncrementalLayout.lastLayoutHadScrollState ()
        let layoutDamagePatch =
            if prevHasScrollState || postHasScrollState
               || not doc.PendingImages.IsEmpty || doc.PendingFonts then None
            else
                match prevLayoutForDamage, prevSnapForDamage with
                | Some prevRoot, Some (snapSheet, snapW, snapH, snapEnv, snapFontVer, _)
                    when not (obj.ReferenceEquals(prevRoot, box))
                         && obj.ReferenceEquals(snapSheet, doc.Sheet)
                         && snapW = width && snapH = height
                         && snapEnv = mediaEnv
                         && snapFontVer = doc.FontVersion
                         && prevScrollbarWidth = doc.LastScrollbarWidth ->
                    computeLayoutDamagePatch doc width height prevRoot box
                | _ -> None
        doc.Layout <- Some box
        doc.PrevLayout <- Some box
        doc.LastPaintOnlyPatch <- layoutDamagePatch
        doc.ViewWidth <- width
        doc.ViewHeight <- height
        doc.HasScrollStateContainers <- postHasScrollState
        doc.ScrollStateStuck <-
            if doc.HasScrollStateContainers then
                IncrementalLayout.computeScrollStateStuckMap box doc.ScrollX doc.ScrollY width height
            else Map.empty
        box
    finally
        IncrementalLayout.restoreLayoutPass previousPass

let private layoutFor reason settleFonts doc width height =
    IncrementalLayout.withTextPreparationCache doc.TextPrepCache (fun () -> layoutForCore reason settleFonts doc width height)

/// Frame layout uses the resource snapshot already prepared by the caller.
let layout doc width height = layoutFor "frame" None doc width height

let layoutWithFontSettlement settle doc width height = layoutFor "frame" (Some settle) doc width height

let private ensureLayout reason (doc: Document) =
    refreshResources doc
    match doc.Layout with
    | Some box when not doc.Root.subtreeDirty -> box
    | _ -> layoutFor reason None doc (max 1.0 doc.ViewWidth) (max 1.0 doc.ViewHeight)


let private svgScene (doc: Document) (box: IncrementalLayout.MLayoutBox) =
    match doc.SvgScenes.TryGetValue box.nodeId with
    | true, scene -> scene
    | _ ->
        let scene = SvgLayout.build box
        doc.SvgScenes.[box.nodeId] <- scene
        scene

let private boxTransform (box: IncrementalLayout.MLayoutBox) x y =
    match SvgLayout.outerMatrix box with
    | Some (a,b,c,d,e,f) -> Some (a,b,c,d,e+x-a*x-c*y,f+y-b*x-d*y)
    | None -> None

let private asClientRect (x,y,w,h) : DamageTracker.Rect = { x = x; y = y; width = w; height = h }

type ResizeBox = {
    Content: DamageTracker.Rect
    BorderWidth: float
    BorderHeight: float
    Vertical: bool
}

/// Read used box sizes from the final layout, before CSS transforms or scrolling.
let resizeBoxes (doc: Document) (root: IncrementalLayout.MLayoutBox) (ids: Set<int>) =
    let mutable found = Map.empty
    let save id style x y w h borderWidth borderHeight =
        if not (Map.containsKey id found) then
            found <- Map.add id
                { Content = asClientRect (x, y, w, h)
                  BorderWidth = borderWidth; BorderHeight = borderHeight
                  Vertical = IncrementalLayout.isVerticalWritingMode style } found
    let rec walk (box: IncrementalLayout.MLayoutBox) =
        match box.style.Display with
        | Style.DisplayNone -> ()
        | display ->
            if Set.contains box.nodeId ids && box.tag <> "text" && display <> Style.Contents
               && (display <> Style.Inline || IncrementalLayout.isReplacedTag box.tag) then
                let border = box.style.BoxModel.Border
                let padding = box.style.BoxModel.Padding
                let width = max 0.0 (box.width - border.Left.Width - border.Right.Width - padding.Left - padding.Right)
                let height = max 0.0 (box.height - border.Top.Width - border.Bottom.Width - padding.Top - padding.Bottom)
                save box.nodeId box.style padding.Left padding.Top width height box.width box.height
            if box.tag = "svg" then
                SvgLayout.localSizes (svgScene doc box) ids (fun id style w h -> save id style 0.0 0.0 w h w h)
            else
                for child in box.children do walk child
    if not ids.IsEmpty then walk root
    found

let private addClientFragment (byNode: Dictionary<int, ClientFragments>) id ownBox depth bounds port parents =
    let fragment = { Bounds = bounds; RootBounds = port; Depth = depth; Clips = parents }
    match byNode.TryGetValue id with
    | true, entry ->
        entry.Bounds <- DamageTracker.unionRect entry.Bounds bounds
        entry.Fragments <- fragment :: entry.Fragments
        entry.OwnBox <- entry.OwnBox || ownBox
    | _ -> byNode.[id] <- { Bounds = bounds; Fragments = [fragment]; OwnBox = ownBox }

/// HTML queries need the outer SVG border box, not the shapes inside it.
let private indexClientBoxes (doc: Document) root projection =
    let byNode = Dictionary<int, ClientFragments>()
    let pending = Dictionary<int, SvgViewport list>()
    let hasInnerScroll = not doc.InnerScroll.IsEmpty
    let rect matrix x y width height =
        match matrix with
        | None -> asClientRect (x,y,width,height)
        | Some m -> asClientRect (SvgLayout.transformBounds m (x,y,width,height))
    let clips = function
        | Some Style.Hidden | Some Style.Scroll | Some Style.Auto | Some Style.Clip -> true
        | _ -> false
    let rec walk ax ay fixedAncestor inherited depth parents (box: IncrementalLayout.MLayoutBox) =
        if box.style.Display <> Style.DisplayNone then
            let fixedHere = box.style.Position = Style.Fixed && not fixedAncestor
            let x = ax + box.x + (if fixedHere then doc.ScrollX else 0.0)
            let y = ay + box.y + (if fixedHere then doc.ScrollY else 0.0)
            let matrix =
                match inherited, boxTransform box x y with
                | Some m,Some local -> Some (Svg.Transform.mulMatrix m local)
                | _, Some local -> Some local
                | _, None -> inherited
            let clip = clips box.style.OverflowX || clips box.style.OverflowY
            let bounds = rect matrix x y box.width box.height
            let port =
                if clip then
                    let b = box.style.BoxModel.Border
                    rect matrix (x + b.Left.Width) (y + b.Top.Width)
                        (max 0.0 (box.width - b.Left.Width - b.Right.Width))
                        (max 0.0 (box.height - b.Top.Width - b.Bottom.Width))
                else bounds
            addClientFragment byNode box.nodeId (box.tag <> "text") depth bounds port parents
            if box.tag = "svg" then
                let origin = Svg.Geometry.translation x y
                let toClient = match matrix with Some m -> Svg.Transform.mulMatrix m origin | None -> origin
                let viewport = { Box = box; ToClient = toClient; Depth = depth; Clips = parents }
                let previous = match pending.TryGetValue box.nodeId with true, xs -> xs | _ -> []
                pending.[box.nodeId] <- viewport :: previous
            else
                let childClips =
                    if clip && box.tag <> "html" && box.tag <> "body" then (depth, port) :: parents else parents
                let sx, sy =
                    if hasInnerScroll then
                        match Map.tryFind box.nodeId doc.InnerScroll with
                        | Some xy -> xy
                        | None -> 0.0, 0.0
                    else 0.0, 0.0
                for child in box.children do
                    walk (x - sx) (y - sy) (fixedAncestor || fixedHere) matrix (depth + 1) childClips child
    walk -doc.ScrollX -doc.ScrollY false None 0 [] root
    { ScrollLeft = doc.ScrollX; ScrollTop = doc.ScrollY; InnerOffsets = doc.InnerScroll; ByNode = byNode; PendingSvg = pending
      Projection = projection }

let private currentViewport (doc: Document) index =
    index.ScrollLeft = doc.ScrollX && index.ScrollTop = doc.ScrollY &&
    obj.ReferenceEquals(index.InnerOffsets, doc.InnerScroll)

let private clientBoxes (doc: Document) root =
    match doc.ClientBoxes with
    | Some index when index.Projection.IsNone && currentViewport doc index -> index
    | _ ->
        let index = indexClientBoxes doc root None
        doc.ClientBoxes <- Some index
        index

// Keep the layout paths to observed fragments, not their viewport coordinates.
// A scroll still runs the ordinary transform, fixed-position and clip logic.
// Layout clears ClientBoxes; changing the target set replaces the projection.
let private observerBoxes (doc: Document) (ids: Set<int>) =
    let sample tree =
        let index = indexClientBoxes doc tree (Some (ids, tree))
        doc.ClientBoxes <- Some index
        index
    match doc.ClientBoxes with
    | Some index when index.Projection.IsNone && currentViewport doc index -> index
    | Some ({ Projection = Some (previous, tree) } as index) when obj.ReferenceEquals(previous, ids) ->
        if currentViewport doc index then index else sample tree
    | _ ->
        let wanted = HashSet<int>()
        let rec includeNode (node: DomNode) =
            if wanted.Add node.id then
                // Flattened inlines borrow their children's and pseudo boxes.
                match doc.Cache.Entries.TryGetValue node.id with
                | true, entry when entry.box.style.Display = Style.Inline ->
                    wanted.Add (-node.id - 1000) |> ignore
                    wanted.Add (-node.id - 2000) |> ignore
                    for child in MutableDom.effectiveChildren node do includeNode child
                | _ -> ()
        for id in ids do
            match doc.Nodes.TryGetValue id with
            | true, node -> includeNode node
            | _ -> ()
        let rec select (box: IncrementalLayout.MLayoutBox) =
            // SVG descendants are expanded lazily from their viewport.
            if box.tag = "svg" then Some box
            else
                let children = List.choose select box.children
                if children.IsEmpty && not (wanted.Contains box.nodeId) then None
                else Some { box with children = children }
        let root = doc.Layout.Value
        sample { root with children = List.choose select root.children }

let private indexedFragments (doc: Document) (index: ClientBoxIndex) (node: DomNode) =
    match index.ByNode.TryGetValue node.id with
    | true, entry -> true, entry
    | miss when index.PendingSvg.Count = 0 -> miss
    | _ ->
        let rec expandAncestor (parent: DomNode option) =
            match parent with
            | Some p ->
                match index.PendingSvg.TryGetValue p.id with
                | true, viewports ->
                    for vp in List.rev viewports do
                        SvgLayout.boxes (svgScene doc vp.Box) vp.ToClient vp.Depth asClientRect vp.Clips (fun id depth bounds port clips ->
                            addClientFragment index.ByNode id true depth bounds port clips)
                    index.PendingSvg.Remove p.id |> ignore
                | _ -> expandAncestor p.parent
            | None -> ()
        expandAncestor node.parent
        index.ByNode.TryGetValue node.id

let rec private fragmentsFor (doc: Document) (index: ClientBoxIndex) (node: DomNode) =
    let found = indexedFragments doc index node
    let hasOwnBox = match found with | true, entry -> entry.OwnBox | _ -> false
    // A display:inline element without decoration is flattened into its parent's line boxes
    // (IncrementalLayout.flattenInlineContent): its words and atomic children keep their own
    // node ids, and only its horizontal margin/border/padding spacers keep its id. Its boxes
    // are then those of its content, as an inline box is the union of its fragments on each
    // line (CSSOM View getClientRects). display:contents generates no box and stays empty.
    let flattenedInline =
        not hasOwnBox &&
        (match node.kind with
         | ElementNode _ ->
             (match doc.Cache.Entries.TryGetValue node.id with
              | true, entry -> entry.box.style.Display = Style.Inline
              | _ -> false)
         | _ -> false)
    if not flattenedInline then found
    else
        let parts = ResizeArray<ClientFragments>()
        match found with
        | true, entry -> parts.Add entry
        | _ -> ()
        match index.ByNode.TryGetValue (-node.id - 1000) with
        | true, part -> parts.Add part
        | _ -> ()
        for child in MutableDom.effectiveChildren node do
            match fragmentsFor doc index child with
            | true, part -> parts.Add part
            | _ -> ()
        // ::after boxes carry the ids IncrementalLayout gives them (-id - 2000).
        match index.ByNode.TryGetValue (-node.id - 2000) with
        | true, part -> parts.Add part
        | _ -> ()
        if parts.Count = 0 then found
        else
            let mutable accBounds = parts.[0].Bounds
            let mutable accFrags = parts.[0].Fragments
            for i = 1 to parts.Count - 1 do
                let part = parts.[i]
                accBounds <- DamageTracker.unionRect accBounds part.Bounds
                accFrags <- part.Fragments @ accFrags
            let entry = { Bounds = accBounds; Fragments = accFrags; OwnBox = true }
            // Stored complete, so the next read of this layout's index finds it directly.
            index.ByNode.[node.id] <- entry
            true, entry

let intersectionBoxes (doc: Document) (ids: Set<int>) =
    // Sample the frame that was just painted. A resource that arrives during that frame
    // belongs to the next one; do not refresh and lay out again to sample intersections.
    let indexed = observerBoxes doc ids
    let mutable boxes = Map.empty
    for id in ids do
        match doc.Nodes.TryGetValue id with
        | true, node ->
            match fragmentsFor doc indexed node with
            | true, entry -> boxes <- Map.add id entry.Fragments boxes
            | _ -> ()
        | _ -> ()
    boxes

/// getBoundingClientRect and intersection entries use the same viewport space.
let layoutNode (doc: Document) (node: DomNode) : float * float * float * float =
    if not (connected doc node) then 0.0, 0.0, 0.0, 0.0
    else
        match fragmentsFor doc (clientBoxes doc (ensureLayout "geometry" doc)) node with
        | true, entry -> let b = entry.Bounds in b.x, b.y, b.width, b.height
        | _ -> 0.0, 0.0, 0.0, 0.0

/// An element's principal box for CSSOM View (§6.4, §7): its border box in client coordinates,
/// border widths, the scrollbars it shows, the size of its padding box with its scrollable
/// overflow, and its scroll offset.
type ElementMetrics =
    { X: float; Y: float; Width: float; Height: float
      BorderLeft: float; BorderTop: float; BorderRight: float; BorderBottom: float
      ScrollbarX: float; ScrollbarY: float
      ScrollWidth: float; ScrollHeight: float
      ScrollLeft: float; ScrollTop: float
      ScrollContainer: bool
      Position: Style.Position
      Inline: bool }

/// The metrics of an element's box; None when it has none (not connected, display: none).
let elementMetrics (doc: Document) (node: DomNode) : ElementMetrics option =
    if not (connected doc node) then None
    else
        let root = ensureLayout "geometry" doc
        match fragmentsFor doc (clientBoxes doc root) node, doc.Cache.Entries.TryGetValue node.id with
        | (true, entry), (true, cached) ->
            let box = cached.box
            let b = entry.Bounds
            let bm = box.style.BoxModel
            let clips overflow = match overflow with Some Style.Visible | Some Style.Clip | None -> false | _ -> true
            let scrollContainer = clips box.style.OverflowX || clips box.style.OverflowY
            let contentWidth, contentHeight = IncrementalLayout.scrollContentSize box
            let bar overflow overflows =
                match overflow with
                | Some Style.Scroll -> box.style.ScrollbarWidth
                | Some Style.Auto when overflows -> box.style.ScrollbarWidth
                | _ -> 0.0
            let scrollbarY = bar box.style.OverflowY (contentHeight > box.height)
            let scrollbarX = bar box.style.OverflowX (contentWidth > box.width)
            let clientWidth = max 0.0 (box.width - bm.Border.Left.Width - bm.Border.Right.Width - scrollbarY)
            let clientHeight = max 0.0 (box.height - bm.Border.Top.Width - bm.Border.Bottom.Width - scrollbarX)
            // The overflow is measured from the border-box origin; the padding box adds its
            // end padding after the content (CSS Overflow 3 §2.2).
            let scrollWidth =
                if contentWidth > box.width then max clientWidth (contentWidth - bm.Border.Left.Width + bm.Padding.Right)
                else clientWidth
            let scrollHeight =
                if contentHeight > box.height then max clientHeight (contentHeight - bm.Border.Top.Width + bm.Padding.Bottom)
                else clientHeight
            let sx, sy = Map.tryFind node.id doc.InnerScroll |> Option.defaultValue (0.0, 0.0)
            let inlineBox =
                box.style.Display = Style.Inline
                && not (match node.kind with ElementNode (("img" | "video" | "canvas" | "iframe" | "embed" | "object" | "input" | "select" | "textarea" | "button"), _, _, _) -> true | _ -> false)
            Some { X = b.x; Y = b.y; Width = b.width; Height = b.height
                   BorderLeft = bm.Border.Left.Width; BorderTop = bm.Border.Top.Width
                   BorderRight = bm.Border.Right.Width; BorderBottom = bm.Border.Bottom.Width
                   ScrollbarX = scrollbarX; ScrollbarY = scrollbarY
                   ScrollWidth = scrollWidth; ScrollHeight = scrollHeight
                   ScrollLeft = sx; ScrollTop = sy
                   ScrollContainer = scrollContainer && box.tag <> "html" && box.tag <> "body"
                   Position = box.style.Position
                   Inline = inlineBox }
        | (true, entry), (false, _) ->
            let b = entry.Bounds
            Some { X = b.x; Y = b.y; Width = b.width; Height = b.height
                   BorderLeft = 0.0; BorderTop = 0.0; BorderRight = 0.0; BorderBottom = 0.0
                   ScrollbarX = 0.0; ScrollbarY = 0.0; ScrollWidth = 0.0; ScrollHeight = 0.0
                   ScrollLeft = 0.0; ScrollTop = 0.0; ScrollContainer = false; Position = Style.Static; Inline = true }
        | _ -> None

/// Scroll a scroll container (CSSOM View §7: the scrollTop / scrollLeft setters, scroll()):
/// the offsets clamped to its scrollable overflow. A coordinate left None keeps its value.
let setElementScroll (doc: Document) (node: DomNode) (left: float option) (top: float option) =
    match elementMetrics doc node with
    | Some m when m.ScrollContainer ->
        let clientWidth = m.Width - m.BorderLeft - m.BorderRight - m.ScrollbarY
        let clientHeight = m.Height - m.BorderTop - m.BorderBottom - m.ScrollbarX
        let clamp value limit =
            if System.Double.IsNaN value then 0.0 else max 0.0 (min (max 0.0 limit) value)
        let nx = left |> Option.map (fun v -> clamp v (m.ScrollWidth - clientWidth)) |> Option.defaultValue m.ScrollLeft
        let ny = top |> Option.map (fun v -> clamp v (m.ScrollHeight - clientHeight)) |> Option.defaultValue m.ScrollTop
        if nx <> m.ScrollLeft || ny <> m.ScrollTop then
            doc.InnerScroll <- Map.add node.id (nx, ny) doc.InnerScroll
            // Repaint after the script's turn (the client-box index follows InnerScroll).
            doc.InvalidationVersion <- doc.InvalidationVersion + 1
    | _ -> ()

/// The document's scrollable size (the root's box with its overflow).
let documentScrollSize (doc: Document) : float * float =
    let root = ensureLayout "geometry" doc
    let w, h = IncrementalLayout.scrollContentSize root
    max w doc.ViewWidth, max h doc.ViewHeight

/// Resolve styles along the target's ancestry without constructing boxes. Selector
/// projections and per-node cascade steps are shared across reads while the layout cache,
/// stylesheet, invalidation version, selector state, media environment, and viewport match;
/// a DOM change increments InvalidationVersion and clears layout currency, so no read uses
/// stale entries.
type private ReadStyleStep =
    { Computed: Map<string, CssParser.Value>
      HasContainer: bool
      AncestorDirty: bool
      Next: (Units.Context * Dom.Node list * (Cascade.SiblingContext option * Dom.Node list * Dom.Node list) list * bool) option }

type private ReadStyleMemo =
    { Doc: obj
      Cache: obj
      CacheVersion: int
      Sheet: obj
      InvalidationVersion: int
      SelectorVersion: int
      Media: obj
      Width: float
      Height: float
      Quirks: int
      Deep: bool
      Projections: Dictionary<int, Dom.Node>
      Steps: Dictionary<int, ReadStyleStep> }

let mutable private readStyleMemo : ReadStyleMemo option = None

let private readStylesFor (doc: Document) (deep: bool) =
    let state = doc.Factory.hooks.selectorStateVersion
    let media = Cascade.getMediaEnvironment ()
    match readStyleMemo with
    | Some m when obj.ReferenceEquals(m.Doc, doc)
                  && obj.ReferenceEquals(m.Cache, doc.Cache)
                  && m.CacheVersion = doc.Cache.Version
                  && obj.ReferenceEquals(m.Sheet, doc.Sheet)
                  && m.InvalidationVersion = doc.InvalidationVersion
                  && m.SelectorVersion = state
                  && obj.ReferenceEquals(m.Media, media)
                  && m.Width = doc.ViewWidth
                  && m.Height = doc.ViewHeight
                  && m.Quirks = doc.QuirksMode
                  && m.Deep = deep -> m
    | _ ->
        let memo =
            { Doc = box doc
              Cache = box doc.Cache
              CacheVersion = doc.Cache.Version
              Sheet = box doc.Sheet
              InvalidationVersion = doc.InvalidationVersion
              SelectorVersion = state
              Media = box media
              Width = doc.ViewWidth
              Height = doc.ViewHeight
              Quirks = doc.QuirksMode
              Deep = deep
              Projections = Dictionary<int, Dom.Node>()
              Steps = Dictionary<int, ReadStyleStep>() }
        readStyleMemo <- Some memo
        memo

let private styleForReadChecked (doc: Document) (indexed: Cascade.IndexedStylesheet) layoutCurrent (target: DomNode) : Map<string, CssParser.Value> * bool =
    let deep = Cascade.stylesheetUsesHas doc.Sheet || Cascade.siblingReadsChildren doc.Sheet
    let memo = Some (readStylesFor doc deep)
    let mediaEnv = Cascade.getMediaEnvironment ()
    let cacheStyleValid =
        layoutCurrent
        || (doc.Cache.Entries.Count > 0
            && not doc.ResourcesDirty
            && not doc.PendingStyles
            && not (Cascade.stylesheetSelectorFeatures doc.Sheet).UsesStyleAttr
            && not doc.Factory.hooks.hostContextUsesStyle
            && match doc.CacheStyleSnapshot with
               | Some (sheet, w, h, env, fontVer, selVer) ->
                   obj.ReferenceEquals(sheet, doc.Sheet)
                   && w = doc.ViewWidth && h = doc.ViewHeight && env = mediaEnv
                   && fontVer = doc.FontVersion && selVer = doc.Factory.hooks.selectorStateVersion
               | None -> false)
    let cachedTarget =
        match memo with
        | Some m ->
            match m.Steps.TryGetValue target.id with
            | true, step -> Some step
            | _ -> None
        | None -> None
    match cachedTarget with
    | Some step ->
        match doc.TraceLayout with
        | Some trace -> trace ("style-read-path node=" + traceNode target + " cascades=0")
        | None -> ()
        step.Computed, step.HasContainer
    | None ->
        let projections =
            match memo with
            | Some m -> m.Projections
            | None -> Dictionary<int, Dom.Node>()
        let rec project (node: DomNode) =
            match projections.TryGetValue node.id with
            | true, elem -> elem
            | _ ->
                let elem =
                    match node.kind with
                    | TextNode text -> Dom.Text text
                    | CommentNode text -> Dom.Comment text
                    | ElementNode (tag, attrs, _, _) ->
                        let children = if deep then MutableDom.effectiveChildren node |> List.map project else []
                        Dom.Element (tag, node.namespaceKind, Map.toList (MutableDom.selectorAttrs node attrs), children)
                projections.[node.id] <- elem
                elem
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
                    let typeName = match tag node with Some t -> t | None -> ""
                    let mutable beforeElems = 0
                    let mutable beforeOfType = 0
                    for sibling in preceding do
                        match sibling.kind with
                        | ElementNode (name, _, _, _) ->
                            beforeElems <- beforeElems + 1
                            if name = typeName then beforeOfType <- beforeOfType + 1
                        | _ -> ()
                    let mutable totalElems = beforeElems
                    let mutable typeCount = beforeOfType
                    match node.kind with
                    | ElementNode (name, _, _, _) ->
                        totalElems <- totalElems + 1
                        if name = typeName then typeCount <- typeCount + 1
                    | _ -> ()
                    for sibling in following do
                        match sibling.kind with
                        | ElementNode (name, _, _, _) ->
                            totalElems <- totalElems + 1
                            if name = typeName then typeCount <- typeCount + 1
                        | _ -> ()
                    let position: Cascade.SiblingContext =
                        { Index = beforeElems; TotalSiblings = totalElems
                          TypeIndex = beforeOfType; TypeCount = typeCount; TagName = typeName }
                    Some position, preceding, following
        let hasElementChild (node: DomNode) =
            MutableDom.effectiveChildren node
            |> List.exists (fun child -> match child.kind with ElementNode _ -> true | _ -> false)
        let rec collectUncomputed (node: DomNode) acc =
            if obj.ReferenceEquals(node, doc.DocumentNode) then
                None, acc
            else
                match memo with
                | Some m ->
                    match m.Steps.TryGetValue node.id with
                    | true, { Computed = parentComputed; AncestorDirty = ancDirty; Next = Some (nextCtx, nextLineage, nextAncestorPositions, nextContainer) } ->
                        Some (parentComputed, ancDirty, nextCtx, nextLineage, nextAncestorPositions, nextContainer), acc
                    | _ ->
                        match node.parent with
                        | Some parent -> collectUncomputed parent (node :: acc)
                        | None -> None, node :: acc
                | None ->
                    match node.parent with
                    | Some parent -> collectUncomputed parent (node :: acc)
                    | None -> None, node :: acc
        let rec compute parentComputed (ctx: Units.Context) lineage ancestorPositions hasContainer ancestorDirty nodes =
            match nodes with
            | [] -> parentComputed, hasContainer
            | node :: rest ->
                let elem = project node
                let sibling, preceding, following =
                    if obj.ReferenceEquals(node, doc.Root) then None, [], [] else siblings node
                let context: Cascade.MatchContext =
                    { Ancestors = lineage
                      AncestorSiblingCtxs = ancestorPositions
                      PrecedingSiblings = preceding |> List.map project
                      FollowingSiblings = following |> List.map project
                      SiblingCtx = sibling
                      ChildCount = MutableDom.effectiveChildren node |> List.filter (fun n ->
                          match n.kind with
                          | CommentNode _ -> false
                          | TextNode text -> not (System.String.IsNullOrWhiteSpace text)
                          | _ -> true) |> List.length
                      IsRoot = obj.ReferenceEquals(node, doc.Root)
                      HasFocusedDescendant = node.focusedDescendants <> 0
                      ShadowHost =
                        match MutableDom.shadowRootOf node with
                        | Some root -> root.parent |> Option.map project
                        | None -> None
                      HasAncestorBloom = false; AncestorBloom0 = 0L; AncestorBloom1 = 0L; AncestorBloom2 = 0L; AncestorBloom3 = 0L }
                let nextAncestorDirty = ancestorDirty || node.dirtyFlags <> 0
                let cachedBox =
                    if cacheStyleValid && not nextAncestorDirty then
                        match doc.Cache.Entries.TryGetValue node.id with
                        | true, e -> Some e
                        | _ -> None
                    else None
                let computed, cachedStyle =
                    match cachedBox with
                    | Some entry -> entry.box.computed, Some entry.box.style
                    | None ->
                        Cascade.computeElementStyleIndexed ctx indexed elem parentComputed (Some node.interactiveState) sibling (Some context) [], None
                let needNext = not rest.IsEmpty || (memo.IsSome && hasElementChild node)
                let nextOpt =
                    if not needNext then None
                    else
                        let style =
                            match cachedStyle with
                            | Some s -> s
                            | None -> Cascade.valueToStyle ctx computed
                        let lh = style.FontSize * (style.LineHeight |> Option.defaultValue 1.15)
                        let next = { ctx with FontSize = style.FontSize; LineHeight = lh }
                        let next = if obj.ReferenceEquals(node, doc.Root) then { next with RootFontSize = style.FontSize; RootLineHeight = lh } else next
                        let nextContainer = hasContainer || (style.ContainerType.IsSome && style.ContainerType.Value <> "normal")
                        Some (next, elem :: lineage, (sibling, context.PrecedingSiblings, context.FollowingSiblings) :: ancestorPositions, nextContainer)
                match memo with
                | Some m -> m.Steps.[node.id] <- { Computed = computed; HasContainer = hasContainer; AncestorDirty = nextAncestorDirty; Next = nextOpt }
                | None -> ()
                match rest, nextOpt with
                | [], _ -> computed, hasContainer
                | _, Some (nextCtx, nextLineage, nextAncestorPositions, nextContainer) ->
                    compute computed nextCtx nextLineage nextAncestorPositions nextContainer nextAncestorDirty rest
                | _, None -> computed, hasContainer
        let baseCtx = { Units.Context.defaults with ViewportWidth = doc.ViewWidth; ViewportHeight = doc.ViewHeight; QuirksMode = doc.QuirksMode }
        let startState, path = collectUncomputed target []
        match doc.TraceLayout with
        | Some trace ->
            let initialDirty = match startState with Some (_, d, _, _, _, _) -> d | None -> false
            let mutable d = initialDirty
            let mutable cascades = 0
            for n in path do
                d <- d || n.dirtyFlags <> 0
                if not (cacheStyleValid && not d && doc.Cache.Entries.ContainsKey n.id) then
                    cascades <- cascades + 1
            trace ("style-read-path node=" + traceNode target + " cascades=" + string cascades)
        | None -> ()
        match startState with
        | Some (parentComputed, ancDirty, nextCtx, nextLineage, nextAncestorPositions, nextContainer) ->
            compute parentComputed nextCtx nextLineage nextAncestorPositions nextContainer ancDirty path
        | None ->
            compute Map.empty baseCtx [] [] false false path

let private styleForRead (doc: Document) (indexed: Cascade.IndexedStylesheet) layoutCurrent (target: DomNode) =
    fst (styleForReadChecked doc indexed layoutCurrent target)

let private paddingSide = function
    | "padding-top" | "padding-right" | "padding-bottom" | "padding-left" -> true
    | _ -> false

// CSSOM exposes used padding for a rendered box. A percentage cannot be
// serialized from its computed tokens; its basis is the containing block.
let private readLaidOutStyle name (entry: IncrementalLayout.CacheEntry) =
    if paddingSide name && entry.box.style.Display <> Style.DisplayNone && entry.box.style.Display <> Style.Contents then
        let sides = entry.box.style.BoxModel.Padding
        let px = match name with "padding-top" -> sides.Top | "padding-right" -> sides.Right | "padding-bottom" -> sides.Bottom | _ -> sides.Left
        Cascade.valueToString (CssParser.Length (px, "px"))
    else Cascade.computedValueText entry.box.computed name

/// The document's top layer, bottom first, for painting (Paint.topLayer): each connected
/// element's node id and the style of its ::backdrop.
let topLayerForPaint (doc: Document) : (int * Style.Style option) list =
    if MutableDom.topLayerSize () = 0 then []
    else
        let members =
            let xs = ResizeArray<DomNode>()
            for KeyValue(_, n) in doc.Nodes do
                if n.topLayer <> 0 && connected doc n then xs.Add n
            xs |> Seq.toList |> List.sortBy (fun n -> n.topLayer)
        if members.IsEmpty then []
        else
            useUserAgentOrigin ()
            let indexed = Cascade.indexStylesheetWithOriginsReused doc.Sheet Cascade.documentUaRuleCount Cascade.documentUserRuleCount
            let ctx = { Units.Context.defaults with ViewportWidth = doc.ViewWidth; ViewportHeight = doc.ViewHeight; QuirksMode = doc.QuirksMode }
            members |> List.map (fun n ->
                let backdrop =
                    match n.kind with
                    | ElementNode (tag, attrs, _, _) ->
                        let elem = Dom.Element (tag, n.namespaceKind, Map.toList (MutableDom.selectorAttrs n attrs), [])
                        Cascade.computeBackdropStyle ctx indexed elem
                    | _ -> None
                n.id, backdrop)

let computedStyle (doc: Document) (node: DomNode) (property: string) =
    match doc.TraceLayout with
    | Some trace ->
        trace ("read-style " + property + " node=" + traceNode node +
               " parent=" + (node.parent |> Option.map traceNode |> Option.defaultValue "-") +
               " class=" + (getAttribute node "class" |> Option.defaultValue "") +
               " style=" + (getAttribute node "style" |> Option.defaultValue ""))
    | None -> ()
    refreshResources doc
    if not (connected doc node) then ""
    else
        let normalized = property.Trim()
        let name =
            if normalized = "cssFloat" then "float"
            elif normalized.StartsWith("--") then normalized
            elif normalized |> Seq.exists System.Char.IsUpper then
                let text = System.Text.StringBuilder(normalized.Length + 4)
                for ch in normalized do
                    if System.Char.IsUpper ch then
                        if text.Length > 0 && text.[text.Length - 1] <> '-' then text.Append('-') |> ignore
                        text.Append(System.Char.ToLowerInvariant ch) |> ignore
                    else text.Append(ch) |> ignore
                text.ToString()
            else normalized.ToLowerInvariant()
        let layoutCurrent = doc.Layout.IsSome && not doc.Root.subtreeDirty
        let index () =
            useUserAgentOrigin ()
            Cascade.indexStylesheetWithOriginsReused doc.Sheet Cascade.documentUaRuleCount Cascade.documentUserRuleCount
        let afterLayout () =
            match doc.Cache.Entries.TryGetValue node.id with
            | true, entry -> readLaidOutStyle name entry
            | _ -> Cascade.computedValueText (styleForRead doc (index ()) true node) name
        if layoutCurrent then afterLayout () else
        let flush () =
            ignore (ensureLayout (if doc.TraceLayout.IsSome then "computedStyle:" + property else "computedStyle") doc)
            afterLayout ()
        let needsOnlyComputedValue =
            match name with
            | "color" | "background-color" | "opacity" | "visibility" | "direction"
            // CSSOM returns the background layers' computed values, not
            // their painted dimensions or positions within the box.
            | "background-image" | "background-size" | "background-position" | "background-repeat"
            | "background-origin" | "background-clip" | "background-attachment"
            | "font-family" | "font-weight" | "font-style" | "text-align"
            | "position" | "z-index" | "overflow" | "overflow-x" | "overflow-y"
            | "pointer-events" | "cursor" | "box-sizing" | "float" | "clear"
            | "white-space" | "text-transform" | "user-select"
            | "flex-direction" | "flex-wrap" | "justify-content" | "align-items" | "align-self"
            | "display" | "transform" | "transform-origin" | "translate" | "rotate" | "scale"
            | "perspective" | "perspective-origin" | "transform-style" | "backface-visibility"
            | "filter" | "backdrop-filter" | "will-change" | "clip-path" | "mask"
            | "outline-color" | "outline-style" | "outline-width" | "outline-offset"
            | "border-top-color" | "border-right-color" | "border-bottom-color" | "border-left-color"
            | "border-top-style" | "border-right-style" | "border-bottom-style" | "border-left-style"
            | "text-decoration-color" | "text-decoration-line" | "text-decoration-style"
            | "caret-color" | "accent-color" | "scrollbar-width"
            // Unlike padding, scroll-padding retains percentages in CSSOM.
            | "scroll-padding-top" | "scroll-padding-right" | "scroll-padding-bottom" | "scroll-padding-left"
            | "scroll-padding-block-start" | "scroll-padding-block-end"
            | "scroll-padding-inline-start" | "scroll-padding-inline-end"
            | "fill" | "fill-opacity" | "stroke" | "stroke-width" | "stroke-opacity"
            | "stop-color" | "stop-opacity" -> true
            | _ -> name.StartsWith("--")
        if not (needsOnlyComputedValue || paddingSide name) then flush () else
        let indexed = index ()
        let isInheritedReadProp =
            match name with
            | "color" | "visibility" | "direction"
            | "font-family" | "font-weight" | "font-style" | "text-align"
            | "white-space" | "text-transform" | "cursor" | "pointer-events" | "user-select" -> true
            | _ -> name.StartsWith("--")
        let rec anyShadowHost (n: DomNode option) =
            match n with
            | None -> false
            | Some cur -> cur.shadowRoot.IsSome || anyShadowHost cur.parent
        let shadowSensitive =
            if MutableDom.shadowRootOf node |> Option.isSome then true
            else
                let ownHost =
                    match node.shadowRoot with
                    | Some sr -> IncrementalLayout.shadowRootMayAffectProperty sr true name
                    | None -> false
                let rec slottedChain (cur: DomNode) =
                    match cur.parent with
                    | Some p when p.shadowRoot.IsSome ->
                        if IncrementalLayout.shadowRootMayAffectProperty p.shadowRoot.Value false name then true
                        else
                            match MutableDom.assignedSlot cur with
                            | Some slot -> slottedChain slot
                            | None -> false
                    | _ -> false
                let rec ancestorHost (cur: DomNode option) =
                    match cur with
                    | None -> false
                    | Some a ->
                        let hit =
                            match a.shadowRoot with
                            | Some sr -> IncrementalLayout.shadowRootMayAffectProperty sr true name
                            | None -> false
                        hit || ancestorHost a.parent
                ownHost || slottedChain node || (isInheritedReadProp && ancestorHost node.parent)
        if shadowSensitive then flush () else
        let media = Cascade.getMediaEnvironment ()
        let state = doc.Factory.hooks.selectorStateVersion
        let computed, hasContainerAncestor =
            match doc.LastStyleRead with
            | Some entry when obj.ReferenceEquals(entry.Target, node) && obj.ReferenceEquals(entry.Index, indexed)
                              && entry.SelectorVersion = state && obj.ReferenceEquals(entry.Media, media)
                              && entry.Width = doc.ViewWidth && entry.Height = doc.ViewHeight && entry.Quirks = doc.QuirksMode ->
                entry.Values, entry.HasContainerAncestor
            | _ ->
                let values, hasContainer = styleForReadChecked doc indexed false node
                if not hasContainer && not (anyShadowHost (Some node)) then
                    doc.LastStyleRead <- Some { Target = node; Index = indexed; Media = media
                                                Width = doc.ViewWidth; Height = doc.ViewHeight; Quirks = doc.QuirksMode
                                                SelectorVersion = state; HasContainerAncestor = false; Values = values }
                values, hasContainer
        if hasContainerAncestor && not indexed.ContainerRules.IsEmpty then flush () else
        let value = Map.tryFind name computed
        if needsOnlyComputedValue then Cascade.computedValueText computed name else
        match value |> Option.map (Cascade.resolveVar computed) with
        | Some (CssParser.Length (n, "px")) -> Cascade.valueToString (CssParser.Length (n, "px"))
        | Some (CssParser.Length (0., "")) -> "0px"
        | _ -> flush ()

// Layout coordinates are local to the parent, exactly as in Paint.paintBoxWithContext.
// The traversal follows painter stacking order and visits overflow-visible descendants
// even when the parent itself does not contain the point.
/// The topmost element of the document's top layer (a modal dialog): the rest of the
/// document is inert while it is there.
let private modalTop (doc: Document) : MutableDom.DomNode option =
    if MutableDom.topLayerSize () = 0 then None
    else
        let mutable best : DomNode option = None
        for KeyValue(_, n) in doc.Nodes do
            if n.topLayer <> 0 && connected doc n then
                match best with
                | Some b when b.topLayer >= n.topLayer -> ()
                | _ -> best <- Some n
        best

/// `node` lies outside the modal element `top` (inert: no pointer, focus or key events).
let private inertUnder (top: MutableDom.DomNode option) (node: MutableDom.DomNode) =
    match top with
    | Some t ->
        let rec within (n: MutableDom.DomNode) =
            obj.ReferenceEquals(n, t) || (match n.parent with Some p -> within p | None -> false)
        not (within node)
    | None -> false

let isElementRenderedVisible (doc: Document) (node: DomNode) : bool =
    refreshResources doc
    if not (connected doc node) || inertUnder (modalTop doc) node then false
    else
        useUserAgentOrigin ()
        let indexed = Cascade.indexStylesheetWithOriginsReused doc.Sheet Cascade.documentUaRuleCount Cascade.documentUserRuleCount
        let rec loop (isTarget: bool) (curOpt: DomNode option) =
            match curOpt with
            | None -> true
            | Some cur ->
                match cur.kind with
                | ElementNode (_, attrs, _, _) ->
                    if Map.containsKey "hidden" attrs || Map.containsKey "inert" attrs then false
                    else
                        let comp = styleForRead doc indexed false cur
                        if Map.tryFind "display" comp = Some (CssParser.Keyword "none") then false
                        elif isTarget then
                            match Map.tryFind "visibility" comp with
                            | Some (CssParser.Keyword "hidden") | Some (CssParser.Keyword "collapse") -> false
                            | _ -> loop false cur.parent
                        else
                            loop false cur.parent
                | _ -> loop false cur.parent
        loop true (Some node)

let stackingFor (doc: Document) root =
    match doc.PaintOrder with
    | Some (previous, plan) when obj.ReferenceEquals(previous, root) -> plan
    | _ ->
        let plan = IncrementalLayout.stackingPlan root
        doc.PaintOrder <- Some (root, plan)
        plan

let private hit (doc: Document) vx vy =
    let px, py = vx + doc.ScrollX, vy + doc.ScrollY
    let stacking = doc.Layout |> Option.map (stackingFor doc)
    let canvasRoot =
        match doc.Layout with
        | Some root when root.tag = "html" -> root.nodeId
        | _ -> -1
    let mutable target: MutableDom.DomNode option = None
    let mutable textHit: Selection.TextPosition option = None
    let mutable offsets: Map<int, int> = Map.empty
    let mutable nearestDistance = System.Double.MaxValue
    let mutable nearestText: Selection.TextPosition option = None
    let mutable localDistance = System.Double.MaxValue
    let mutable localText: Selection.TextPosition option = None
    // With a modal dialog in the top layer the rest of the document is inert: only the topmost
    // top-layer element's subtree takes the pointer, and a point outside it (on its ::backdrop)
    // hits the element itself.
    let topmost = modalTop doc
    let accepts (node: MutableDom.DomNode) = not (inertUnder topmost node)
    let rec withinTarget (node: MutableDom.DomNode) =
        match target with
        | Some owner when owner.id = node.id -> true
        | Some _ ->
            match node.parent with Some parent -> withinTarget parent | None -> false
        | None -> false
    let hasInnerScroll = not doc.InnerScroll.IsEmpty
    let rec walk ax ay fixedAncestor clipped px py (box: IncrementalLayout.MLayoutBox) =
        if box.style.Display <> Style.DisplayNone then
            let fixedHere = box.style.Position = Style.Fixed && not fixedAncestor
            // A viewport-fixed element is not clipped by an ancestor's overflow (e.g. body { overflow: hidden }).
            let clipped = if fixedHere then false else clipped
            let x, y = ax + box.x, ay + box.y
            let px = px - (if fixedHere then doc.ScrollX else 0.0)
            let py = py - (if fixedHere then doc.ScrollY else 0.0)
            let visible = box.style.Visibility <> Some Style.VisibilityHidden && box.style.Visibility <> Some Style.VisibilityCollapse
            let px,py,clipped =
                match boxTransform box x y with
                | Some matrix ->
                    match Svg.Geometry.invertPoint matrix (px,py) with
                    | Some (hx,hy) -> hx,hy,clipped
                    | None -> px,py,true
                | None -> px,py,clipped
            let clipped = clipped || not (Style.insidePositionedClip box.style box.width box.height (px-x) (py-y))
            let inside = px >= x && px < x + box.width && py >= y && py < y + box.height
            let mutable start = 0
            if box.tag = "text" && box.nodeId > 0 then
                match box.text, doc.Nodes.TryGetValue box.nodeId with
                | Some fragment, (true, node) ->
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
                match doc.Nodes.TryGetValue box.nodeId with
                | true, node when accepts node ->
                    target <- Some node
                    textHit <- None
                    localDistance <- System.Double.MaxValue
                    localText <- None
                | _ -> ()
            if not clipped && acceptsPointer && box.style.UserSelect <> Some "none" && box.tag = "text" && box.nodeId > 0 then
                match box.text with
                | Some text when text.Length > 0 ->
                    let dx = if px < x then x - px elif px > x + box.width then px - x - box.width else 0.0
                    let dy = if py < y then y - py elif py > y + box.height then py - y - box.height else 0.0
                    let distance = dx + dy * 2.0
                    // Prefer the element under the pointer over geometrically closer
                    // text in an unrelated column or fixed-position sibling.
                    let local =
                        doc.Selecting && (match doc.Nodes.TryGetValue box.nodeId with | true, n -> withinTarget n | _ -> false)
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
                // Like painting, apply root overflow at the viewport, not at the
                // unscrolled document box, which may be only one viewport tall.
                not (box.tag = "html" && box.nodeId = canvasRoot) &&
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
                | Style.ClipPaddingBox | Style.ClipText -> border.Left.Width, border.Top.Width, border.Right.Width, border.Bottom.Width
                | Style.ClipContentBox -> border.Left.Width + padding.Left, border.Top.Width + padding.Top, border.Right.Width + padding.Right, border.Bottom.Width + padding.Bottom
            let inClip = px >= x + left - margin && px < x + box.width - right + margin
                         && py >= y + top - margin && py < y + box.height - bottom + margin
            let overScrollbar =
                let thickness = box.style.ScrollbarWidth
                if inside && not clipped && acceptsPointer && box.tag <> "html" && thickness > 0.0 then
                    let horizontal = py >= y + box.height - thickness && Style.userScrollable box.style.OverflowX
                    let vertical = px >= x + box.width - thickness && Style.userScrollable box.style.OverflowY
                    if horizontal || vertical then
                        let w, h = IncrementalLayout.scrollContentSize box
                        (horizontal && w > box.width) || (vertical && h > box.height)
                    else false
                else false
            let childClipped = clipped || (clip && not inClip) || overScrollbar
            // Paint order: negative z-index, in-flow content, positioned boxes with z-index
            // auto / 0, then positive z-index (TodoMVC's transparent .toggle checkbox is
            // absolutely positioned before the label it covers).
            let sx, sy =
                if hasInnerScroll then
                    match Map.tryFind box.nodeId doc.InnerScroll with
                    | Some xy -> xy
                    | None -> 0.0, 0.0
                else 0.0, 0.0
            if box.tag = "svg" then
                if not childClipped && inside then
                    match SvgLayout.hit (svgScene doc box) (px-x) (py-y) with
                    | Some shape ->
                        match doc.Nodes.TryGetValue shape.nodeId with
                        | true, node when accepts node ->
                            target <- Some node
                            textHit <- None
                            localDistance <- System.Double.MaxValue
                            localText <- None
                        | _ -> ()
                    | None -> ()
            else
                match stacking with
                | Some plan when plan.ContainsKey(box :> obj) ->
                    for child in plan.[box :> obj] do
                        walk (x - sx + child.OffsetX) (y - sy + child.OffsetY) (fixedAncestor || fixedHere) childClipped px py child.Box
                | _ when box.children |> List.exists (fun child -> IncrementalLayout.childStackLayer box child <> struct (0, 0)) ->
                    let ordered = box.children |> List.mapi (fun i child -> i, child)
                                  |> List.sortBy (fun (i, child) -> IncrementalLayout.childStackLayer box child, i)
                    for _, child in ordered do walk (x - sx) (y - sy) (fixedAncestor || fixedHere) childClipped px py child
                | _ ->
                    for child in box.children do walk (x - sx) (y - sy) (fixedAncestor || fixedHere) childClipped px py child
    match doc.Layout with Some root -> walk 0.0 0.0 false false px py root | None -> ()
    if target.IsNone && topmost.IsSome then target <- topmost
    target, (if textHit.IsSome then textHit
             elif doc.Selecting then if localText.IsSome then localText else nearestText
             else None)

/// document.elementFromPoint (CSSOM View): the element hit at viewport point (x, y), None
/// outside the viewport. A text hit is its parent element; an element in a shadow tree is
/// retargeted to the host in the document's tree.
let elementFromPoint (doc: Document) (x: float) (y: float) : DomNode option =
    if x < 0.0 || y < 0.0 || x >= doc.ViewWidth || y >= doc.ViewHeight then None
    else
        ensureLayout "geometry" doc |> ignore
        let node, _ = hit doc x y
        let rec element (n: DomNode option) =
            match n with
            | Some n ->
                match n.kind with
                | ElementNode (tag, _, _, _) when not (tag.StartsWith("#", System.StringComparison.Ordinal)) -> Some n
                | _ -> element n.parent
            | None -> None
        let rec retarget (n: DomNode) =
            match MutableDom.shadowRootOf n with
            | Some root ->
                match root.parent with
                | Some host -> retarget host
                | None -> n
            | None -> n
        match element node with
        | Some n -> Some (retarget n)
        | None -> doc.Root |> Some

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

/// Editable text controls share the native editor. Textareas differ only in line breaks
/// and in what Enter does; the other form-control kinds do not accept character edits.
let private multiline (node: DomNode) =
    match node.kind with
    | ElementNode ("textarea", _, _, _) -> node.namespaceKind = Dom.HTML
    | _ -> false

let private isTextInput (node: DomNode) =
    match node.kind with
    | ElementNode (tag, attrs, _, _) when node.namespaceKind = Dom.HTML &&
            not (Map.containsKey "disabled" attrs) && not (Map.containsKey "readonly" attrs) ->
        if tag = "textarea" then true
        elif tag <> "input" then false
        else
            match (Map.tryFind "type" attrs |> Option.defaultValue "text").ToLowerInvariant() with
            | "" | "text" | "search" | "email" | "url" | "tel" | "password" | "number" -> true
            | _ -> false
    | _ -> false

let private commitTextChange (doc: Document) dispatch (node: DomNode) =
    match doc.PendingTextChange with
    | Some (edited, previous) when obj.ReferenceEquals(node, edited) ->
        doc.PendingTextChange <- None
        if controlValue node <> previous then dispatch node None "change" true false |> ignore
    | _ -> ()

let private isPrintableKey (key: string) =
    key.Length = 1 ||
    (key.Length = 2 && System.Char.IsHighSurrogate key.[0] && System.Char.IsLowSurrogate key.[1])

let private precedingCharacter (value: string) index =
    if index >= 2 && System.Char.IsLowSurrogate value.[index - 1] && System.Char.IsHighSurrogate value.[index - 2] then index - 2
    else max 0 (index - 1)

let private followingCharacter (value: string) index =
    if index + 1 < value.Length && System.Char.IsHighSurrogate value.[index] && System.Char.IsLowSurrogate value.[index + 1] then index + 2
    else min value.Length (index + 1)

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
        doc.CachedCascades <- None
        doc.CacheStyleSnapshot <- None
        let previous = doc.Focused
        doc.Focused <- None
        previous |> Option.iter (commitTextChange doc dispatch)
        previous |> Option.iter (fun n ->
            MutableDom.setFocused n false
            ignore (dispatch n node "focusout" true false)
            ignore (dispatch n node "blur" false false))
        doc.Focused <- node
        node |> Option.iter (fun n ->
            MutableDom.setFocused n true
            ignore (dispatch n previous "focusin" true false)
            ignore (dispatch n previous "focus" false false))
        true

let setProgrammaticFocus (doc: Document) dispatch (node: DomNode) focus =
    if focus then
        if connected doc node && not (inertUnder (modalTop doc) node) && isElementRenderedVisible doc node &&
           (getAttribute node "disabled").IsNone &&
           (focusable node ||
            (getAttribute node "tabindex" |> Option.exists (fun value ->
                match System.Int32.TryParse value with true, _ -> true | _ -> false))) then
            setFocus doc dispatch (Some node) |> ignore
    elif sameNode doc.Focused (Some node) then
        setFocus doc dispatch None |> ignore

/// Preserve shared ancestors instead of clearing and restoring their state.
/// Still record state even when no rule can observe it in the current sheet.
let private changePointerChain (doc: Document) update keys previous next =
    if not (sameNode previous next) then
        let rec depth d n =
            match n with Some (node: DomNode) -> depth (d + 1) node.parent | None -> d
        let mutable invalidated = false
        let change value (node: DomNode) =
            if update node value && MutableDom.nodeKind node = 1 then
                // Document stylesheet keys do not cover shadow-local rules.
                let outsideSheet = node.shadowRoot.IsSome || not (doc.Nodes.ContainsKey node.id)
                if outsideSheet || Cascade.pointerStateMayAffect keys node then
                    markDirty node
                    invalidated <- true
        let rec retain = function
            | Some (node: DomNode) ->
                // A listener may have reparented one of the targets; an
                // ancestor now shared by both paths need not already be set.
                change true node
                retain node.parent
            | None -> ()
        let rec walk a aDepth b bDepth =
            if sameNode a b then retain b
            else
                if aDepth > bDepth then
                    change false a.Value
                    walk a.Value.parent (aDepth - 1) b bDepth
                elif bDepth > aDepth then
                    change true b.Value
                    walk a aDepth b.Value.parent (bDepth - 1)
                else
                    change false a.Value
                    change true b.Value
                    walk a.Value.parent (aDepth - 1) b.Value.parent (bDepth - 1)
        walk previous (depth 0 previous) next (depth 0 next)
        if invalidated then
            // Dirty flags force synchronous layout reads to refresh. Keep the
            // published box until then, e.g. for fragment-link default actions.
            doc.InvalidationVersion <- doc.InvalidationVersion + 1
            doc.LastStyleRead <- None
            doc.CacheStyleSnapshot <- None

let private setHover (doc: Document) node =
    changePointerChain doc MutableDom.updateHovered (fst doc.PointerStateDependencies) doc.Hovered node
    doc.Hovered <- node

let private setActive (doc: Document) node =
    changePointerChain doc MutableDom.updateActive (snd doc.PointerStateDependencies) doc.Active node
    doc.Active <- node

let private fragmentPosition (doc: Document) (target: DomNode) =
    match doc.Layout with
    | None -> None
    | Some root ->
        // Flattened display:inline elements have no own box in doc.Layout; reuse fragmentsFor
        // (same viewport-relative bounds as getBoundingClientRect) and convert to document Y.
        let index = clientBoxes doc root
        match fragmentsFor doc index target with
        | true, entry -> Some (entry.Bounds.y + doc.ScrollY)
        | _ -> None

let private focusScrollTarget (doc: Document) (target: DomNode) : float option =
    if doc.ViewHeight <= 0.0 then None
    else
        match doc.Layout with
        | None -> None
        | Some root ->
            let mutable isFixed = false
            let mutable cur = Some target
            while cur.IsSome && not isFixed do
                let n = cur.Value
                match doc.Cache.Entries.TryGetValue n.id with
                | true, entry when entry.box.style.Position = Style.Fixed -> isFixed <- true
                | _ -> ()
                cur <- n.parent
            if isFixed then None
            else
                // Flattened display:inline elements have no own box in doc.Layout; reuse fragmentsFor
                // (same viewport-relative bounds as getBoundingClientRect) and convert to document Y.
                let index = clientBoxes doc root
                match fragmentsFor doc index target with
                | true, entry ->
                    let b = entry.Bounds
                    if b.width <= 0.0 && b.height <= 0.0 then None
                    else
                        let y = b.y + doc.ScrollY
                        let h = b.height
                        if y < doc.ScrollY || y + h > doc.ScrollY + doc.ViewHeight then
                            // Match Chromium's ScrollRectToVisible centering for offscreen focus targets.
                            let centered = y + h * 0.5 - doc.ViewHeight * 0.5
                            Some (max 0.0 centered)
                        else None
                | _ -> None

/// Follows a link's href: a fragment scrolls (and becomes the URL's fragment), anything else is
/// a navigation. What it asks of the host: the URL to navigate to, the position to scroll to.
let followHyperlink (doc: Document) (node: DomNode option) : string option * float option =
    let url = href node
    if url = "" then None, None
    elif url.StartsWith("#") then
        let target = fragmentTarget doc (url.Substring(1))
        let scroll = if url.Length = 1 then Some 0.0 else Option.bind (fragmentPosition doc) target
        setFragmentTarget doc target
        // Same-document navigation: the URL takes the new fragment (hash routers
        // such as TodoMVC's read location.hash on hashchange).
        let hashAt = doc.Url.IndexOf('#')
        let absolute = (if hashAt >= 0 then doc.Url.Substring(0, hashAt) else doc.Url) + url
        if absolute <> doc.Url then
            doc.Url <- absolute
            doc.LocationParts <- None
            doc.HashChanged <- true
        None, scroll
    else Some (doc.Host.Resolve (documentBaseUrl doc) url), None

/// An input event. `domActivation`: the DOM's dispatch runs the activation behaviour of a click
/// (a checkbox's toggle, a link) itself, and `implicitSubmit` a form's implicit submission
/// (Enter in a field); otherwise this does what it can. `fillFileInput` gives a file input the
/// files dropped on it.
let inputWithEvents (doc: Document) (layoutReady: unit -> unit) (domActivation: bool) (implicitSubmit: DomNode -> unit)
                    (fillFileInput: DomNode -> unit)
                    (dispatch: DomNode -> DomNode option -> string -> bool -> bool -> bool)
                    (dispatchEdit: DomNode -> string -> string -> string option -> bool) event : VmWire.InputResult =
    ignore (ensureLayout "input" doc)
    layoutReady ()
    let invalidationVersion = doc.InvalidationVersion
    let fontVersion = doc.FontVersion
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
    let keyboardTarget modal =
        match doc.Focused, modal with
        | Some node, _ | None, Some node -> node
        | None, None ->
            // UI Events: with no focused element, target the body, then the document element.
            let root = doc.DocumentNode.children |> List.tryFind (fun node -> MutableDom.nodeKind node = 1)
            match root with
            | Some ({ kind = ElementNode ("html", _, _, _); namespaceKind = Dom.HTML } as html) ->
                html.children
                |> List.tryFind (fun child ->
                    child.namespaceKind = Dom.HTML &&
                    (match child.kind with ElementNode (("body" | "frameset"), _, _, _) -> true | _ -> false))
                |> Option.defaultValue html
            | Some element -> element
            | None -> doc.DocumentNode
    let activate node =
        match followHyperlink doc node with
        | Some url, _ -> navigate <- Some url
        | None, Some y -> scroll <- Some y
        | None, None -> ()
    let clearActive () = setActive doc None
    let cancelPress () =
        clearActive ()
        doc.Selecting <- false
        doc.PrimaryButtonDown <- false
        doc.PressedLink <- None
        doc.PressedTarget <- None
    let updateDrag x y text =
        if abs (x - doc.DownX) > 2.0 || abs (y - doc.DownY) > 2.0 then doc.Dragged <- true
        match doc.Selection, text with
        | Some selection, Some pos when doc.Selecting && selection.Focus <> pos ->
            doc.Selection <- Some { selection with Focus = pos }; paintDirty <- true
        | _ -> ()
    let edit node inputType (data: string option) =
        let replacement =
            match data with
            | Some text when inputType = "insertFromPaste" ->
                if multiline node then text.Replace("\r\n", "\n").Replace("\r", "\n")
                else text.Replace("\r", "").Replace("\n", "")
            | Some text -> text
            | None when inputType = "insertLineBreak" -> "\n"
            | None -> ""
        let range current =
            let start, finish, _ = controlSelection node
            if start <> finish then start, finish
            elif inputType = "deleteContentBackward" then precedingCharacter current start, finish
            elif inputType = "deleteContentForward" then start, followingCharacter current finish
            else start, finish
        let current = controlEditText node
        let start, finish = range current
        if (start <> finish || replacement <> "") && dispatchEdit node "beforeinput" inputType data &&
           sameNode (Some node) doc.Focused && isTextInput node then
            let current = controlEditText node
            let start, finish = range current
            let updated = current.Substring(0, start) + replacement + current.Substring(finish)
            let caret = start + replacement.Length
            if updated <> current then
                if doc.PendingTextChange.IsNone then
                    doc.PendingTextChange <- Some (node, controlValue node)
                editControlValue node updated
                setControlSelection node caret caret "none"
                dispatchEdit node "input" inputType data |> ignore
                changed true
            else setControlSelection node caret caret "none"
    match event with
    | VmWire.Wheel (x, y, dx, dy) ->
        let node, _ = hit doc x y
        let rec scrollAncestor current =
            match current with
            | None -> false
            | Some (n: DomNode) ->
                match doc.Cache.Entries.TryGetValue n.id with
                | true, entry ->
                    let box = entry.box
                    let horizontal = dx <> 0.0 && Style.userScrollable box.style.OverflowX
                    let vertical = dy <> 0.0 && Style.userScrollable box.style.OverflowY
                    if (horizontal || vertical) && box.tag <> "html" then
                        let w, h = IncrementalLayout.scrollContentSize box
                        let sx, sy = Map.tryFind n.id doc.InnerScroll |> Option.defaultValue (0.0, 0.0)
                        let nx = if horizontal then max 0.0 (min (w - box.width) (sx + dx)) else sx
                        let ny = if vertical then max 0.0 (min (h - box.height) (sy + dy)) else sy
                        if nx <> sx || ny <> sy then
                            doc.InnerScroll <- Map.add n.id (nx, ny) doc.InnerScroll
                            ignore (dispatch n None "scroll" false false)
                            true
                        else scrollAncestor n.parent
                    else scrollAncestor n.parent
                | _ -> scrollAncestor n.parent
        if dispatch (target node) None "wheel" true true then
            // The wheel listener can change which ancestor is scrollable.
            if doc.Root.subtreeDirty then ignore (ensureLayout "wheel default action" doc)
            if scrollAncestor node then
                handled <- true
                paintDirty <- true
        else
            // A canceled wheel must not fall through to the shell's viewport scroll.
            handled <- true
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
        setHover doc node
        hoveredLink <- href (link node)
        if doc.Selecting then updateDrag x y text
        handled <- node.IsSome || doc.Selecting
    | VmWire.PointerDown (x, y) ->
        doc.PrimaryButtonDown <- true
        let node, text = hit doc x y
        let eventTarget = target node
        let pressedLink = link node
        let pointerDefault = dispatch eventTarget None "pointerdown" true true
        let mouseDefault = dispatch eventTarget None "mousedown" true true
        setHover doc node
        // An inert element (outside a modal dialog) takes no focus.
        if pointerDefault && mouseDefault then
            changed (setFocus doc dispatch (focusTarget node |> Option.filter (fun n -> not (inertUnder (modalTop doc) n))))
        setActive doc node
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
        doc.PrimaryButtonDown <- false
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
            // A checkbox or radio button toggles before its click is dispatched (the
            // listener sees the new state) and back if the click is cancelled.
            let toggled =
                match clickNode.kind with
                | MutableDom.ElementNode ("input", attrs, _, _) when not domActivation && not (Map.containsKey "disabled" attrs) ->
                    let kind = (Map.tryFind "type" attrs |> Option.defaultValue "").ToLowerInvariant()
                    let was = MutableDom.isChecked clickNode
                    if kind = "checkbox" then
                        MutableDom.setCheckedness clickNode (not was) true
                        Some was
                    elif kind = "radio" && not was then
                        MutableDom.setCheckedness clickNode true true
                        Some was
                    else None
                | _ -> None
            let allowed = dispatch clickNode None "click" true true
            match toggled with
            | Some was ->
                if not allowed then
                    MutableDom.setCheckedness clickNode was true
                else
                    ignore (dispatch clickNode None "input" true false)
                    ignore (dispatch clickNode None "change" true false)
                changed true
            | None -> ()
            if not domActivation && allowed && doc.PressedLink.IsSome && sameNode doc.PressedLink linkTarget then
                activate linkTarget
        doc.PressedTarget <- None
        doc.PressedLink <- None
        hoveredLink <- href linkTarget
        handled <- node.IsSome || navigate.IsSome || scroll.IsSome
    | VmWire.PointerLeave ->
        doc.Hovered |> Option.iter (fun n ->
            ignore (dispatch (target (Some n)) None "pointerout" true false)
            ignore (dispatch (target (Some n)) None "mouseout" true false))
        setHover doc None
        cancelPress ()
        hoveredLink <- ""
    | VmWire.Blur ->
        setHover doc None
        changed (setFocus doc dispatch None)
        cancelPress ()
        hoveredLink <- ""
    | VmWire.CopySelection ->
        let allowCopy = not doc.CopyBlocked && dispatch (target doc.Focused) None "copy" true true
        doc.CopyBlocked <- false
        if allowCopy then
            match doc.Selection with
            | Some selection ->
                let text = Browser.Selection.extractText doc.Root (Browser.Selection.normalize doc.Root selection)
                if text <> "" then clipboard <- Some text; handled <- true
            | None -> ()
    | VmWire.Paste text ->
        // Clipboard data is exposed by paste. Its uncanceled default edits the focused selection.
        let allowPaste = dispatch (target doc.Focused) None "paste" true true
        match doc.Focused with
        | Some node when allowPaste && text <> "" && isTextInput node -> edit node "insertFromPaste" (Some text)
        | _ -> ()
        handled <- true
    | VmWire.DropFiles (x, y, _) ->
        // Files dragged in from outside and dropped (HTML §6.11.5, the drag-and-drop
        // processing model at the drop): dragenter and dragover at the element under the
        // point; a canceled dragover accepts the drop and the element gets the drop event,
        // otherwise dragleave.
        // A file input is a drop target of its own: not canceled, the drop gives it the files
        // and it fires input and change, as when the user picks them.
        let node, _ = hit doc x y
        let eventTarget = target node
        let fileInput =
            match eventTarget.kind with
            | ElementNode (tag, _, _, _) ->
                tag.ToLowerInvariant() = "input"
                && (MutableDom.getAttribute eventTarget "type" |> Option.map (fun t -> t.Trim().ToLowerInvariant())) = Some "file"
                && (MutableDom.getAttribute eventTarget "disabled").IsNone
            | _ -> false
        ignore (dispatch eventTarget None "dragenter" true true)
        let accepted = not (dispatch eventTarget None "dragover" true true) || fileInput
        if accepted then
            let dropAllowed = dispatch eventTarget None "drop" true true
            if dropAllowed && fileInput then
                fillFileInput eventTarget
                ignore (dispatch eventTarget None "input" true false)
                ignore (dispatch eventTarget None "change" true false)
                changed true
        else ignore (dispatch eventTarget None "dragleave" true false)
        handled <- accepted
    | VmWire.KeyUp _ ->
        handled <- not (dispatch (keyboardTarget (modalTop doc)) None "keyup" true true)
    | VmWire.KeyDown (key, shift, ctrl) ->
        // A modal dialog makes the rest of the document inert: focus left outside it moves to
        // its first focusable descendant (the dialog focusing steps, run here at the next key),
        // and with nothing in it focused the keys go to the dialog.
        let top = modalTop doc
        let rec firstFocusable (n: MutableDom.DomNode) =
            if focusable n then Some n else n.children |> List.tryPick firstFocusable
        match top, doc.Focused with
        | Some t, focused when (match focused with Some f -> inertUnder top f | None -> true) ->
            changed (setFocus doc dispatch (t.children |> List.tryPick firstFocusable))
        | _ -> ()
        let keyTarget = keyboardTarget top
        let allowDefault = dispatch keyTarget None "keydown" true true
        let allowDefault =
            allowDefault &&
            (ctrl || (key <> "Enter" && not (isPrintableKey key))
             || dispatch keyTarget None "keypress" true true)
        handled <- not allowDefault
        doc.CopyBlocked <- ctrl && key.Equals("c", System.StringComparison.OrdinalIgnoreCase) && not allowDefault
        if allowDefault && key = "Tab" && not ctrl then
            let seen = System.Collections.Generic.HashSet<int>()
            let rec collect (node: MutableDom.DomNode) =
                if (MutableDom.getAttribute node "inert").IsSome then []
                else
                match doc.Cache.Entries.TryGetValue node.id with
                | false, _ -> []
                | true, entry when entry.box.style.Display = Style.DisplayNone -> []
                | true, entry ->
                    let visibility = entry.box.style.Visibility
                    let visible = visibility <> Some Style.VisibilityHidden && visibility <> Some Style.VisibilityCollapse
                    let own = if visible && focusable node && not (inertUnder top node) && seen.Add node.id then [node] else []
                    let shadow =
                        match node.shadowRoot with
                        | Some sr -> sr.children |> List.collect collect
                        | None -> []
                    let light = node.children |> List.collect collect
                    own @ shadow @ light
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
                let leaving =
                    top.IsNone &&
                    match index with
                    | Some i -> (not shift && i = count - 1) || (shift && i = 0)
                    | None -> false
                if leaving then
                    changed (setFocus doc dispatch None)
                    handled <- true
                else
                    let next =
                        match index with
                        | None -> if shift then count - 1 else 0
                        | Some i -> if shift then (i + count - 1) % count else (i + 1) % count
                    let target = List.item next nodes
                    changed (setFocus doc dispatch (Some target))
                    match focusScrollTarget doc target with
                    | Some y -> scroll <- Some y
                    | None -> ()
                    handled <- true
        elif allowDefault && (doc.Focused |> Option.exists isTextInput) then
            let node = doc.Focused.Value
            if ctrl && key.Equals("a", System.StringComparison.OrdinalIgnoreCase) then
                setControlSelection node 0 (controlEditText node).Length "none"
                handled <- true
            elif not ctrl then
                let current = controlEditText node
                let start, finish, direction = controlSelection node
                let moveCaret next =
                    if shift then
                        let anchor = if direction = "backward" then finish else start
                        setControlSelection node (min anchor next) (max anchor next) (if next < anchor then "backward" else "forward")
                    else setControlSelection node next next "none"
                    handled <- true
                let edge = if direction = "backward" then start else finish
                match key with
                | "Backspace" -> edit node "deleteContentBackward" None; handled <- true
                | "Delete" -> edit node "deleteContentForward" None; handled <- true
                | "ArrowLeft" -> moveCaret (if not shift && start <> finish then start else precedingCharacter current edge)
                | "ArrowRight" -> moveCaret (if not shift && start <> finish then finish else followingCharacter current edge)
                | "Home" ->
                    let mutable index = edge
                    if multiline node then
                        while index > 0 && current.[index - 1] <> '\n' do index <- index - 1
                    else index <- 0
                    moveCaret index
                | "End" ->
                    let mutable index = edge
                    if multiline node then
                        while index < current.Length && current.[index] <> '\n' do index <- index + 1
                    else index <- current.Length
                    moveCaret index
                | "Enter" when multiline node -> edit node "insertLineBreak" None; handled <- true
                | "Enter" ->
                    commitTextChange doc dispatch node
                    // Implicit submission applies to a single-line input, not a textarea.
                    let rec form n =
                        match n with
                        | Some v ->
                            match v.kind with
                            | ElementNode ("form", _, _, _) -> Some v
                            | _ -> form v.parent
                        | None -> None
                    match form node.parent with
                    | Some f when domActivation -> implicitSubmit f; handled <- true
                    | Some f -> ignore (dispatch f None "submit" true true); handled <- true
                    | None -> ()
                | _ when isPrintableKey key -> edit node "insertText" (Some key); handled <- true
                | _ -> ()
        elif allowDefault && key = "Enter" then
            let target = link doc.Focused
            match target with
            | Some n when domActivation -> ignore (dispatch n None "click" true true); handled <- true
            | Some n when dispatch n None "click" true true -> activate target; handled <- true
            | _ -> ()
    if doc.InvalidationVersion <> invalidationVersion || doc.FontVersion <> fontVersion then
        layoutDirty <- true
        paintDirty <- true
    // Fragment-only targets stay document-local in the interaction protocol.
    let resolvedHoveredLink =
        if hoveredLink = "" || hoveredLink.StartsWith("#") then hoveredLink
        else doc.Host.Resolve (documentBaseUrl doc) hoveredLink
    { Handled = handled; LayoutDirty = layoutDirty; PaintDirty = paintDirty; HoveredLink = resolvedHoveredLink
      Navigate = navigate; ScrollY = scroll; Clipboard = clipboard }

let input (doc: Document) event =
    inputWithEvents doc ignore false ignore ignore (fun _ _ _ _ _ -> true) (fun _ _ _ _ -> true) event

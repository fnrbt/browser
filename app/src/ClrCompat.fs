/// Fast .NET CLR rendering & visual-diff harness for site-compat recordings and HTML snapshots.
/// Runs Rbt.Html.Engine (VmDocument, Cascade, IncrementalLayout, Paint) + Rbt.Renderer directly on CLR
/// without compiling or loading the JS VM snapshot.
module App.ClrCompat

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open Rbt.Stdlib
open Rbt.Renderer

type private RecordedEntry =
    { Url: string
      EffectiveUrl: string
      StatusCode: int
      ContentType: string option
      Bytes: byte[] }

type private RenderMetrics =
    { Width: int
      Height: int
      Title: string
      ParseMs: float
      LayoutPaintMs: float
      RasterMs: float
      TotalMs: float
      CssRules: int
      DrawOps: int
      CacheHits: int
      CacheMisses: int
      MissingUrls: string list }

type private SeedArchive(seedDir: string option) =
    let cache = Dictionary<string, RecordedEntry option>(StringComparer.Ordinal)
    let decodedImages = Dictionary<string, Result<Framebuffer, string>>(StringComparer.Ordinal)
    let webFontCache = Dictionary<string, (int * byte[]) option>(StringComparer.Ordinal)
    let missingUrls = HashSet<string>(StringComparer.Ordinal)
    let mutable cacheHits = 0
    let mutable cacheMisses = 0

    let sha256Hex (text: string) =
        let bytes = SHA256.HashData(Encoding.UTF8.GetBytes text)
        Convert.ToHexString(bytes).ToLowerInvariant()

    let decodeDataUrl (url: string) : RecordedEntry option =
        try
            let comma = url.IndexOf(',')
            if comma < 0 then None
            else
                let meta = url.Substring("data:".Length, comma - "data:".Length)
                let payload = url.Substring(comma + 1)
                let parts = meta.Split(';')
                let isBase64 = parts |> Array.exists (fun p -> p.Equals("base64", StringComparison.OrdinalIgnoreCase))
                let mime =
                    if parts.Length > 0 && not (String.IsNullOrWhiteSpace parts.[0]) then Some parts.[0]
                    else Some "text/plain;charset=US-ASCII"
                let decoded = Uri.UnescapeDataString(payload)
                let bytes =
                    if isBase64 then Convert.FromBase64String(decoded)
                    else Encoding.UTF8.GetBytes(decoded)
                Some { Url = url; EffectiveUrl = url; StatusCode = 200; ContentType = mime; Bytes = bytes }
        with _ -> None

    let tryReadSeedKey (dir: string) (lookupUrl: string) : RecordedEntry option =
        let hash = sha256Hex lookupUrl
        let metaPath = Path.Combine(dir, hash + ".meta")
        let dataPath = Path.Combine(dir, hash + ".data")
        if not (File.Exists metaPath && File.Exists dataPath) then None
        else
            match Json.parse (File.ReadAllText metaPath) with
            | Ok root ->
                let getStr (name: string) =
                    Json.tryProp name root |> Option.bind Json.tryString
                let status =
                    Json.tryProp "StatusCode" root |> Option.bind Json.tryInt |> Option.defaultValue 200
                let effective = getStr "EffectiveUrl" |> Option.defaultValue lookupUrl
                let ct = getStr "ContentType"
                let bytes = File.ReadAllBytes dataPath
                Some { Url = lookupUrl; EffectiveUrl = effective; StatusCode = status; ContentType = ct; Bytes = bytes }
            | Error _ -> None

    member _.TryLookup(url: string) : RecordedEntry option =
        match cache.TryGetValue url with
        | true, entry -> entry
        | false, _ ->
            let entry =
                if String.IsNullOrEmpty url then None
                elif url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) then
                    decodeDataUrl url
                elif url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) then
                    try
                        let localPath = Uri(url).LocalPath
                        if File.Exists localPath then
                            Some { Url = url; EffectiveUrl = url; StatusCode = 200; ContentType = None; Bytes = File.ReadAllBytes localPath }
                        else None
                    with _ -> None
                else
                    match seedDir with
                    | None -> None
                    | Some dir ->
                        let exact = tryReadSeedKey dir url
                        match exact with
                        | Some _ -> exact
                        | None ->
                            let hashIdx = url.IndexOf('#')
                            if hashIdx > 0 then tryReadSeedKey dir (url.Substring(0, hashIdx))
                            else None
            match entry with
            | Some _ ->
                if not (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) then
                    cacheHits <- cacheHits + 1
            | None ->
                if url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                   || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) then
                    cacheMisses <- cacheMisses + 1
                    missingUrls.Add url |> ignore
            cache.[url] <- entry
            entry

    member this.DecodeText(entry: RecordedEntry) : string =
        let bytes = entry.Bytes
        if bytes.Length >= 3 && bytes.[0] = 0xEFuy && bytes.[1] = 0xBBuy && bytes.[2] = 0xBFuy then
            Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
        else
            Encoding.UTF8.GetString bytes

    member this.FetchText(url: string) : Result<string * string, string> =
        match this.TryLookup url with
        | Some entry when entry.StatusCode >= 200 && entry.StatusCode < 400 ->
            Ok (this.DecodeText entry, entry.EffectiveUrl)
        | Some entry -> Error (sprintf "HTTP %d" entry.StatusCode)
        | None -> Error "not in recording"

    member this.FetchFontFace(url: string) : Browser.VmDocument.FontAnswer =
        match webFontCache.TryGetValue url with
        | true, Some (handle, sfnt) -> Browser.VmDocument.FontLoaded(handle, sfnt)
        | true, None -> Browser.VmDocument.FontFailed
        | false, _ ->
            let answer =
                match this.TryLookup url with
                | Some entry when entry.StatusCode >= 200 && entry.StatusCode < 400 && entry.Bytes.Length > 0 ->
                    match Browser.FontCache.faceForBytes url entry.Bytes
                          |> Option.bind (fun h -> Browser.FontCache.bytesOf h |> Option.map (fun sfnt -> h, sfnt)) with
                    | Some (handle, sfnt) ->
                        webFontCache.[url] <- Some (handle, sfnt)
                        Browser.VmDocument.FontLoaded(handle, sfnt)
                    | None ->
                        webFontCache.[url] <- None
                        Browser.VmDocument.FontFailed
                | _ ->
                    webFontCache.[url] <- None
                    Browser.VmDocument.FontFailed
            answer

    member this.FetchImageCompletion(url: string) : Browser.ResourceStore.ImageCompletion =
        match this.TryLookup url with
        | None -> Browser.ResourceStore.LoadFailed "not in recording"
        | Some entry when entry.StatusCode < 200 || entry.StatusCode >= 400 ->
            Browser.ResourceStore.LoadFailed (sprintf "HTTP %d" entry.StatusCode)
        | Some entry ->
            let decoded =
                match decodedImages.TryGetValue url with
                | true, res -> res
                | false, _ ->
                    let res = Platform.ImageDecode.decodeBytesToFramebuffer entry.Bytes
                    decodedImages.[url] <- res
                    res
            match decoded with
            | Ok fb -> Browser.ResourceStore.Decoded (Browser.ImageHandles.ofFramebuffer fb)
            | Error _ ->
                let ct = entry.ContentType |> Option.defaultValue ""
                Browser.ResourceStore.Undecoded (ct, this.DecodeText entry)

    member _.CacheHits = cacheHits
    member _.CacheMisses = cacheMisses
    member _.MissingUrls = missingUrls |> Seq.sort |> Seq.toList

let private resolveUrl (baseUrl: string) (url: string) =
    if String.IsNullOrWhiteSpace baseUrl then url
    else Browser.WhatwgUrl.resolveOrKeep baseUrl url

let private prepareImageRequests (doc: Browser.VmDocument.Document) =
    Browser.VmDocument.refreshResources doc
    Browser.ImageSource.setViewport doc.ViewWidth doc.ViewHeight
    Browser.ImageSource.setDevicePixelRatio doc.LastScale
    let pending = Browser.VmDocument.takePendingImages doc
    pending |> List.fold (fun requests node ->
        let source = Browser.ImageSource.selectWithDensityForNode node
        let key = source |> Option.map fst
        if node.imageRequestKey <> key then
            let currentReady =
                match node.imageCurrentKey with
                | Some current ->
                    match doc.Resources.Images.TryGetValue current with
                    | true, Browser.ResourceStore.ImageReady _
                    | true, Browser.ResourceStore.SvgReady _ -> true
                    | _ -> false
                | None -> false
            if not currentReady then
                node.imageSource <- None
                node.imageCurrentKey <- None
            node.imageRequestKey <- key
            node.imageStatus <- if key.IsSome then 1 else 0
            if key.IsNone then
                node.imageSource <- None
                node.imageCurrentKey <- None
        (node, source, key) :: requests) []

let private settleDoc (doc: Browser.VmDocument.Document) (archive: SeedArchive) : bool =
    let mutable delivered = false
    let fonts = doc.Fonts
    let genBefore = fonts.Generation
    Browser.FontCache.settle fonts |> ignore
    let store = doc.Resources
    for url in Browser.ResourceStore.pendingImages store do
        let absolute =
            match store.ImageUrls.TryGetValue url with
            | true, v -> v
            | _ ->
                let v = resolveUrl store.Base url
                store.ImageUrls.[url] <- v
                v
        let completion = archive.FetchImageCompletion absolute
        Browser.ResourceStore.deliverImage store url completion
        delivered <- true
    for url in store.Documents.Keys |> Seq.toList do
        let absolute = resolveUrl store.Base url
        let frame =
            match Map.tryFind absolute doc.Iframes with
            | Some f -> f
            | None -> Error ("Iframe unavailable: " + absolute)
        Browser.ResourceStore.deliverPreparedDocument store url frame
        delivered <- true
    Browser.FontCache.settle fonts |> ignore
    delivered || fonts.Generation <> genBefore

let private settleImages (doc: Browser.VmDocument.Document) (archive: SeedArchive) =
    let requests = prepareImageRequests doc
    for node, source, _ in requests do
        if node.imageStatus = 1 then
            match source with
            | Some (url, _) -> Browser.ResourceStore.image url |> ignore
            | None -> ()
    let changed = settleDoc doc archive
    for node, source, key in requests do
        if node.imageStatus = 1 then
            let status =
                match source with
                | None -> 0
                | Some (url, _) ->
                    match doc.Resources.Images.TryGetValue url with
                    | true, Browser.ResourceStore.ImageReady _
                    | true, Browser.ResourceStore.SvgReady _ -> 2
                    | true, Browser.ResourceStore.ImageFailed _ -> 3
                    | _ -> 1
            match key with
            | Some url ->
                match doc.Resources.ImageUrls.TryGetValue url with
                | true, absolute when node.imageSource.IsNone || status <> 1 ->
                    if node.imageCurrentKey.IsSome && node.imageCurrentKey <> key then
                        Browser.MutableDom.markDirty node
                        doc.Layout <- None
                    node.imageSource <- Some absolute
                    node.imageCurrentKey <- key
                    node.imageCurrentDensity <- source |> Option.map snd |> Option.defaultValue 1.0
                | _ -> ()
            | None -> ()
            if status = 1 then Browser.VmDocument.rememberImage doc node
            else node.imageStatus <- status
    changed

let private canvasBackgroundAndOps (doc: Browser.VmDocument.Document) (root: Browser.IncrementalLayout.MLayoutBox) (width: float) (height: float) =
    let html = if root.tag = "html" then root else root.children |> List.tryFind (fun b -> b.tag = "html") |> Option.defaultValue root
    let body = html.children |> List.tryFind (fun b -> b.tag = "body")
    let opaqueBg (c: Browser.DrawOp.Color option) = c |> Option.filter (fun c -> c.A > 0uy)
    let bg =
        match opaqueBg html.style.BackgroundColor with
        | Some c -> c
        | None -> body |> Option.bind (fun b -> opaqueBg b.style.BackgroundColor) |> Option.defaultValue Browser.DrawOp.Color.white
    let imageUrl =
        match html.style.BackgroundImage with
        | Some url -> Some url
        | None -> body |> Option.bind (fun b -> b.style.BackgroundImage)
    let bgOps =
        match imageUrl with
        | Some url ->
            match Browser.ResourceStore.image url with
            | Browser.ResourceStore.ImageReady bitmap when bitmap.W > 0 && bitmap.H > 0 ->
                let iw, ih = float bitmap.W, float bitmap.H
                let s = max (width / iw) (height / ih)
                let w, h = iw * s, ih * s
                [ Browser.DrawOp.DrawImage((width - w) / 2.0, (height - h) / 2.0, w, h, bitmap) ]
            | _ -> []
        | None -> []
    Color.rgba bg.R bg.G bg.B bg.A, bgOps

let private paintDocumentViewport (doc: Browser.VmDocument.Document) (root: Browser.IncrementalLayout.MLayoutBox) (width: float) (height: float) =
    let bgColor, bgOps = canvasBackgroundAndOps doc root width height
    let topLayer = Browser.VmDocument.topLayerForPaint doc
    let oldSelection = Browser.Selection.currentSelection
    let oldRoot = Browser.Selection.domRoot
    let oldEditable = Browser.Selection.focusedEditableId
    let oldScroll = Browser.Paint.scrollState
    let oldViewport = Browser.Paint.viewportPaintContext
    let oldScrollIndependent = Browser.Paint.scrollIndependentLayers
    let oldOverlayScrollbars = Browser.Paint.overlayScrollbars
    let oldScrollDepBg = Browser.Paint.usedScrollDependentBackground
    let oldTextNodes = Browser.Paint.selectionTextNodes
    let oldTextOffsets = Browser.Paint.selectionTextOffsets
    let oldStyleOverrides = Browser.Paint.styleOverrides
    let ops =
        try
            Browser.Selection.currentSelection <- None
            Browser.Selection.domRoot <- Some doc.Root
            Browser.Selection.focusedEditableId <- None
            Browser.Paint.scrollState <- doc.InnerScroll
            Browser.Paint.setViewportPaintContext 0.0 0.0 width height
            Browser.Paint.scrollIndependentLayers <- true
            Browser.Paint.overlayScrollbars <- doc.OverlayScrollbars
            Browser.Paint.usedScrollDependentBackground <- false
            Browser.Paint.selectionTextNodes <- Some doc.Nodes
            Browser.Paint.selectionTextOffsets <- Map.empty
            Browser.Paint.topLayer <- topLayer
            Browser.Paint.styleOverrides <- Map.empty
            let stacking = Browser.VmDocument.stackingFor doc root
            bgOps @ Browser.Paint.paintWithStackingViewport (-height * 0.5) (height * 2.5) stacking root
        finally
            Browser.Selection.currentSelection <- oldSelection
            Browser.Selection.domRoot <- oldRoot
            Browser.Selection.focusedEditableId <- oldEditable
            Browser.Paint.scrollState <- oldScroll
            Browser.Paint.viewportPaintContext <- oldViewport
            Browser.Paint.scrollIndependentLayers <- oldScrollIndependent
            Browser.Paint.overlayScrollbars <- oldOverlayScrollbars
            Browser.Paint.usedScrollDependentBackground <- oldScrollDepBg
            Browser.Paint.selectionTextNodes <- oldTextNodes
            Browser.Paint.selectionTextOffsets <- oldTextOffsets
            Browser.Paint.styleOverrides <- oldStyleOverrides
            Browser.Paint.topLayer <- []
    bgColor, ops

let private renderDocumentCore backend (archive: SeedArchive) (url: string) (html: string) (width: int) (height: int) (overlayScrollbars: bool) : Framebuffer * RenderMetrics =
    let totalSw = Stopwatch.StartNew()
    let parseSw = Stopwatch.StartNew()
    let host : Browser.VmDocument.Host =
        { Resolve = resolveUrl
          Fetch = archive.FetchText
          FetchSheets = fun _ -> ()
          FetchScript = fun scriptUrl -> Ok (Some (Browser.VmDocument.ScriptText "", scriptUrl))
          FontFace = archive.FetchFontFace
          FontFaces = Array.map archive.FetchFontFace }
    match Browser.VmDocument.create host url html with
    | Error err -> failwithf "VmDocument.create failed for %s: %s" url err
    | Ok doc ->
        try
            doc.OverlayScrollbars <- overlayScrollbars
            doc.ViewWidth <- float width
            doc.ViewHeight <- float height
            doc.LastScale <- 1.0
            Browser.TextMetrics.clearMeasurer ()
            Browser.ResourceStore.install doc.Resources
            Browser.Fonts.install doc.Fonts
            Browser.CanvasBacking.install doc.Canvases
            Browser.ImageSource.setViewport (float width) (float height)
            Browser.ImageSource.setDevicePixelRatio 1.0
            doc.Fonts.Matches.Clear()
            Browser.FontCache.settle doc.Fonts |> ignore

            let mutable parsing = true
            let mutable steps = 0
            while parsing && steps < 8192 do
                steps <- steps + 1
                doc.LifecycleEvents.Clear()
                doc.ResourceEvents.Clear()
                match Browser.VmDocument.advance doc with
                | Browser.VmDocument.RunScript _ ->
                    Browser.VmDocument.finishScript doc true
                | Browser.VmDocument.WaitingResource ->
                    if not (settleImages doc archive) then
                        parsing <- false
                | Browser.VmDocument.ParsingComplete ->
                    parsing <- false
            doc.LifecycleEvents.Clear()
            doc.ResourceEvents.Clear()
            settleImages doc archive |> ignore
            let parseMs = parseSw.Elapsed.TotalMilliseconds

            let lpSw = Stopwatch.StartNew()
            let vw, vh = float width, float height
            let mutable bgColor = Color.white
            let mutable ops : Browser.DrawOp.DrawOp list = []
            let mutable round = 0
            let mutable doneSettling = false
            while not doneSettling && round < 6 do
                round <- round + 1
                let root = Browser.VmDocument.layout doc vw vh
                let bg, paintedOps = paintDocumentViewport doc root vw vh
                bgColor <- bg
                ops <- paintedOps
                let imagesChanged = settleImages doc archive
                if imagesChanged && round < 6 then
                    Browser.VmDocument.invalidateResourceLayout doc
                else
                    doneSettling <- true
            let layoutPaintMs = lpSw.Elapsed.TotalMilliseconds

            let rasterSw = Stopwatch.StartNew()
            let scrollable = Browser.RenderService.translateScrollable 1.0 ops
            let cmds =
                Browser.RenderService.resolveForComposition 0.0 0.0 scrollable
                |> App.BrowserApp.cullCommandsToViewport 0.0 0.0 vw vh Matrix3x2.identity
                |> Browser.RenderService.prepareRasterImages Matrix3x2.identity
            let allCmds = Cmd.Clear bgColor :: cmds
            let fb = Scene.render backend width height allCmds
            let rasterMs = rasterSw.Elapsed.TotalMilliseconds

            let metrics =
                { Width = width
                  Height = height
                  Title = doc.Title
                  ParseMs = parseMs
                  LayoutPaintMs = layoutPaintMs
                  RasterMs = rasterMs
                  TotalMs = totalSw.Elapsed.TotalMilliseconds
                  CssRules = doc.Sheet.Length
                  DrawOps = ops.Length
                  CacheHits = archive.CacheHits
                  CacheMisses = archive.CacheMisses
                  MissingUrls = archive.MissingUrls }
            fb, metrics
        finally
            Browser.VmDocument.dispose doc
            Browser.ResourceStore.install (Browser.ResourceStore.offline "clr-compat idle")

/// Exact match for `site-compat.py` pixel_diff:
/// round(100 * count(max(|r1-r2|, |g1-g2|, |b1-b2|) > 40) / total_pixels, 2)
let computeDiffPct (left: Framebuffer) (right: Framebuffer) : float =
    if left.W <> right.W || left.H <> right.H then
        failwithf "Viewport mismatch: %dx%d vs %dx%d" left.W left.H right.W right.H
    let lpx = left.Px.Span
    let rpx = right.Px.Span
    let total = left.W * left.H
    let mutable over40 = 0
    for i = 0 to total - 1 do
        let a = lpx.[i]
        let b = rpx.[i]
        let dr = abs (int (Pixel.r a) - int (Pixel.r b))
        let dg = abs (int (Pixel.g a) - int (Pixel.g b))
        let db = abs (int (Pixel.b a) - int (Pixel.b b))
        if max dr (max dg db) > 40 then
            over40 <- over40 + 1
    Math.Round(100.0 * float over40 / float total, 2)

let private makePairFramebuffer (left: Framebuffer) (right: Framebuffer) : Framebuffer =
    let w = left.W + right.W
    let h = max left.H right.H
    let pixels = Array.create (w * h) 0xFFFFFFFFu
    let lpx = left.Px.Span
    let rpx = right.Px.Span
    for y = 0 to left.H - 1 do
        for x = 0 to left.W - 1 do
            pixels.[y * w + x] <- lpx.[y * left.W + x]
    for y = 0 to right.H - 1 do
        for x = 0 to right.W - 1 do
            pixels.[y * w + left.W + x] <- rpx.[y * right.W + x]
    Framebuffer.ofArray pixels w h

let private decodePngFile (path: string) : Framebuffer =
    let bytes = File.ReadAllBytes path
    match Platform.ImageDecode.decodeBytesToFramebuffer bytes with
    | Ok fb -> fb
    | Error err -> failwithf "Failed to decode PNG %s: %s" path err

let private readCaptureUrl (recordingDir: string) : string option =
    let capPath = Path.Combine(recordingDir, "capture.json")
    if not (File.Exists capPath) then None
    else
        try
            match Json.parse (File.ReadAllText capPath) with
            | Ok root -> Json.tryProp "url" root |> Option.bind Json.tryString
            | Error _ -> None
        with _ -> None

let private readBrowserJsonDiff (path: string) : float option =
    if not (File.Exists path) then None
    else
        try
            match Json.parse (File.ReadAllText path) with
            | Ok root ->
                Json.tryProp "diff_pct" root
                |> Option.bind (Json.tryProp "initial")
                |> Option.bind Json.tryFloat
            | Error _ -> None
        with _ -> None

let private loadInitialDocument (archive: SeedArchive) (url: string) (htmlOverridePath: string option) : string * string =
    match htmlOverridePath with
    | Some path ->
        let html = File.ReadAllText path
        let effective =
            match archive.TryLookup url with
            | Some entry -> entry.EffectiveUrl
            | None -> url
        effective, html
    | None ->
        match archive.FetchText url with
        | Ok (html, effective) -> effective, html
        | Error err -> failwithf "Main document %s missing from recording: %s" url err

let private defaultHeightForWidth = function
    | 1280 -> 720
    | 390 -> 844
    | w -> int (Math.Round(float w * 9.0 / 16.0))

/// `App --clr-render <html-or-url> [--seed <recording-dir>] [--url <base-url>] [--width 1280] [--height 720] [--out /tmp/clr-render.png] [--ref chrome.png] [--pair pair.png] [--overlay-scrollbars 0|1]`
let runRender (args: string list) : int =
    let mutable sourceOpt : string option = None
    let mutable seedDir : string option = None
    let mutable baseUrlOpt : string option = None
    let mutable width = 1280
    let mutable height = 720
    let mutable outPath = "/tmp/clr-render.png"
    let mutable refPath : string option = None
    let mutable pairPath : string option = None
    let mutable overlayScrollbars = true
    let rec parse = function
        | [] -> ()
        | "--seed" :: v :: rest ->
            let candidate = Path.Combine(v, "seed")
            seedDir <- Some (if Directory.Exists candidate then candidate else v)
            if baseUrlOpt.IsNone then baseUrlOpt <- readCaptureUrl v
            parse rest
        | "--url" :: v :: rest -> baseUrlOpt <- Some v; parse rest
        | "--width" :: v :: rest -> width <- int v; parse rest
        | "--height" :: v :: rest -> height <- int v; parse rest
        | "--out" :: v :: rest -> outPath <- v; parse rest
        | "--ref" :: v :: rest -> refPath <- Some v; parse rest
        | "--pair" :: v :: rest -> pairPath <- Some v; parse rest
        | "--overlay-scrollbars" :: v :: rest -> overlayScrollbars <- (v <> "0" && v <> "false"); parse rest
        | x :: rest when sourceOpt.IsNone && not (x.StartsWith "--") -> sourceOpt <- Some x; parse rest
        | x :: _ -> failwithf "Unknown or invalid argument for --clr-render: %s" x
    parse args
    match sourceOpt with
    | None ->
        eprintfn "Usage: App --clr-render <html-file|url> [--seed <recording-dir>] [--url <base-url>] [--width W] [--height H] [--out out.png] [--ref ref.png] [--pair pair.png]"
        2
    | Some source ->
        let archive = SeedArchive(seedDir)
        let url, html =
            if source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) then
                let targetUrl = baseUrlOpt |> Option.defaultValue source
                loadInitialDocument archive targetUrl None
            else
                let fullPath = Path.GetFullPath source
                if not (File.Exists fullPath) then failwithf "HTML file not found: %s" fullPath
                let targetUrl = baseUrlOpt |> Option.defaultWith (fun () -> "file://" + fullPath)
                loadInitialDocument archive targetUrl (Some fullPath)
        let backend = Raster.create ()
        let fb, m = renderDocumentCore backend archive url html width height overlayScrollbars
        let outDir = Path.GetDirectoryName(Path.GetFullPath outPath)
        if not (String.IsNullOrEmpty outDir) then Directory.CreateDirectory outDir |> ignore
        App.Sim.ImageCompare.writePng outPath fb
        let refDiff =
            refPath |> Option.map (fun rp ->
                let refFb = decodePngFile rp
                let pct = computeDiffPct refFb fb
                pairPath |> Option.iter (fun pp ->
                    let pairDir = Path.GetDirectoryName(Path.GetFullPath pp)
                    if not (String.IsNullOrEmpty pairDir) then Directory.CreateDirectory pairDir |> ignore
                    App.Sim.ImageCompare.writePng pp (makePairFramebuffer refFb fb))
                pct)
        match refDiff with
        | Some pct ->
            printfn "[clr-render] %s (%dx%d) total=%.1fms (parse=%.1f layout+paint=%.1f raster=%.1f) rules=%d ops=%d hits=%d misses=%d diff_pct=%.2f%% -> %s"
                url width height m.TotalMs m.ParseMs m.LayoutPaintMs m.RasterMs m.CssRules m.DrawOps m.CacheHits m.CacheMisses pct outPath
        | None ->
            printfn "[clr-render] %s (%dx%d) total=%.1fms (parse=%.1f layout+paint=%.1f raster=%.1f) rules=%d ops=%d hits=%d misses=%d -> %s"
                url width height m.TotalMs m.ParseMs m.LayoutPaintMs m.RasterMs m.CssRules m.DrawOps m.CacheHits m.CacheMisses outPath
        0

/// `App --clr-compat <run-root> [--sites s1 s2 ...] [--widths 1280 390] [--out /tmp/clr-compat-out] [--html-dir dir] [--json report.jsonl] [--pair] [--overlay-scrollbars 0|1]`
let runCompat (args: string list) : int =
    let mutable rootOpt : string option = None
    let sites = ResizeArray<string>()
    let widths = ResizeArray<int>()
    let mutable outDir = "/tmp/clr-compat-out"
    let mutable htmlDir : string option = None
    let mutable jsonPath : string option = None
    let mutable writePairs = false
    let mutable overlayScrollbars = true
    let rec parse = function
        | [] -> ()
        | "--sites" :: rest ->
            let rec take = function
                | (x: string) :: tail when not (x.StartsWith "--") -> sites.Add x; take tail
                | tail -> parse tail
            take rest
        | "--widths" :: rest ->
            let rec take = function
                | (x: string) :: tail when not (x.StartsWith "--") ->
                    for part in x.Split(',', StringSplitOptions.RemoveEmptyEntries) do
                        widths.Add (int part)
                    take tail
                | tail -> parse tail
            take rest
        | "--out" :: v :: rest -> outDir <- v; parse rest
        | "--html-dir" :: v :: rest -> htmlDir <- Some v; parse rest
        | "--json" :: v :: rest -> jsonPath <- Some v; parse rest
        | "--pair" :: rest -> writePairs <- true; parse rest
        | "--overlay-scrollbars" :: v :: rest -> overlayScrollbars <- (v <> "0" && v <> "false"); parse rest
        | x :: rest when rootOpt.IsNone && not (x.StartsWith "--") -> rootOpt <- Some x; parse rest
        | x :: _ -> failwithf "Unknown argument for --clr-compat: %s" x
    parse args
    match rootOpt with
    | None ->
        eprintfn "Usage: App --clr-compat <run-root> [--sites s1 s2 ...] [--widths 1280 390] [--out /tmp/clr-compat-out] [--html-dir dir] [--json report.jsonl] [--pair]"
        2
    | Some rawRoot ->
        let runRoot = Path.GetFullPath rawRoot
        let recordingsDir = Path.Combine(runRoot, "recordings")
        let resultsDir = Path.Combine(runRoot, "results")
        if not (Directory.Exists recordingsDir) then
            failwithf "Recordings directory not found: %s" recordingsDir
        Directory.CreateDirectory outDir |> ignore
        let targetSites =
            if sites.Count > 0 then sites |> Seq.toList
            else
                Directory.GetDirectories recordingsDir
                |> Array.map Path.GetFileName
                |> Array.sort
                |> Array.toList
        let targetWidths =
            if widths.Count > 0 then widths |> Seq.toList
            else [ 1280; 390 ]

        let backend = Raster.create ()
        let batchSw = Stopwatch.StartNew()
        let jsonLines = ResizeArray<string>()
        let mutable okCount = 0
        let mutable errCount = 0

        printfn "%-14s %5s %8s %8s %8s %9s %9s %9s %5s %6s %5s %5s"
            "site" "width" "total_ms" "parse_ms" "l+p_ms" "clr_chr%" "brw_chr%" "clr_brw%" "rules" "ops" "hits" "miss"
        printfn "%s" (String.replicate 108 "-")

        for site in targetSites do
            let recDir = Path.Combine(recordingsDir, site)
            let seedDir = Path.Combine(recDir, "seed")
            match readCaptureUrl recDir with
            | None ->
                errCount <- errCount + 1
                eprintfn "[clr-compat] %s: missing capture.json in %s" site recDir
            | Some url when not (Directory.Exists seedDir) ->
                errCount <- errCount + 1
                eprintfn "[clr-compat] %s: missing seed dir %s" site seedDir
            | Some url ->
                for w in targetWidths do
                    let resDir = Path.Combine(resultsDir, site, string w)
                    let chromePng = Path.Combine(resDir, "chrome-initial.png")
                    let browsePng = Path.Combine(resDir, "browse-initial.png")
                    let browserJson = Path.Combine(resDir, "browser.json")
                    let chromeFbOpt = if File.Exists chromePng then Some (decodePngFile chromePng) else None
                    let browseFbOpt = if File.Exists browsePng then Some (decodePngFile browsePng) else None
                    let h =
                        match chromeFbOpt with
                        | Some (cfb: Framebuffer) when cfb.W = w -> cfb.H
                        | _ -> defaultHeightForWidth w
                    let htmlOverride =
                        htmlDir |> Option.bind (fun dir ->
                            let p1 = Path.Combine(dir, sprintf "%s-%d.html" site w)
                            let p2 = Path.Combine(dir, sprintf "%s.html" site)
                            if File.Exists p1 then Some p1
                            elif File.Exists p2 then Some p2
                            else None)
                    try
                        let archive = SeedArchive(Some seedDir)
                        let effectiveUrl, html = loadInitialDocument archive url htmlOverride
                        let fb, m = renderDocumentCore backend archive effectiveUrl html w h overlayScrollbars
                        let clrPngPath = Path.Combine(outDir, sprintf "%s-%d-clr.png" site w)
                        App.Sim.ImageCompare.writePng clrPngPath fb
                        let clrVsChrome = chromeFbOpt |> Option.map (fun refFb -> computeDiffPct refFb fb)
                        let clrVsBrowse = browseFbOpt |> Option.map (fun brFb -> computeDiffPct brFb fb)
                        let browseVsChrome =
                            match readBrowserJsonDiff browserJson with
                            | Some v -> Some v
                            | None ->
                                match chromeFbOpt, browseFbOpt with
                                | Some cfb, Some bfb -> Some (computeDiffPct cfb bfb)
                                | _ -> None
                        if writePairs then
                            match chromeFbOpt with
                            | Some refFb ->
                                let pairPath = Path.Combine(outDir, sprintf "%s-%d-pair.png" site w)
                                App.Sim.ImageCompare.writePng pairPath (makePairFramebuffer refFb fb)
                            | None -> ()
                        let fmtPct = function Some (v: float) -> sprintf "%8.2f%%" v | None -> "      n/a"
                        printfn "%-14s %5d %8.1f %8.1f %8.1f %s %s %s %5d %6d %5d %5d"
                            site w m.TotalMs m.ParseMs m.LayoutPaintMs
                            (fmtPct clrVsChrome) (fmtPct browseVsChrome) (fmtPct clrVsBrowse)
                            m.CssRules m.DrawOps m.CacheHits m.CacheMisses
                        okCount <- okCount + 1
                        let optFloat = function Some v -> Json.Number v | None -> Json.Null
                        let jsonObj =
                            Json.Object [
                                "site", Json.String site
                                "width", Json.Number (float w)
                                "height", Json.Number (float h)
                                "status", Json.String "ok"
                                "total_ms", Json.Number (Math.Round(m.TotalMs, 2))
                                "parse_ms", Json.Number (Math.Round(m.ParseMs, 2))
                                "layout_paint_ms", Json.Number (Math.Round(m.LayoutPaintMs, 2))
                                "raster_ms", Json.Number (Math.Round(m.RasterMs, 2))
                                "clr_vs_chrome_pct", optFloat clrVsChrome
                                "browse_vs_chrome_pct", optFloat browseVsChrome
                                "clr_vs_browse_pct", optFloat clrVsBrowse
                                "css_rules", Json.Number (float m.CssRules)
                                "draw_ops", Json.Number (float m.DrawOps)
                                "cache_hits", Json.Number (float m.CacheHits)
                                "cache_misses", Json.Number (float m.CacheMisses)
                                "out_png", Json.String clrPngPath
                            ]
                        jsonLines.Add(Json.stringify jsonObj)
                    with ex ->
                        errCount <- errCount + 1
                        eprintfn "[clr-compat] %s (%d): ERROR %s" site w ex.Message
                        let jsonObj =
                            Json.Object [
                                "site", Json.String site
                                "width", Json.Number (float w)
                                "status", Json.String "error"
                                "error", Json.String ex.Message
                            ]
                        jsonLines.Add(Json.stringify jsonObj)

        printfn "%s" (String.replicate 108 "-")
        printfn "[clr-compat] rendered %d job(s) (%d error(s)) in %.2fs -> %s"
            okCount errCount batchSw.Elapsed.TotalSeconds outDir
        jsonPath |> Option.iter (fun jp ->
            let jdir = Path.GetDirectoryName(Path.GetFullPath jp)
            if not (String.IsNullOrEmpty jdir) then Directory.CreateDirectory jdir |> ignore
            File.WriteAllLines(jp, jsonLines)
            printfn "[clr-compat] wrote report %s" jp)
        if errCount = 0 then 0 else 1

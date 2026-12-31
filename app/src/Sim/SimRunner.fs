/// Test harness for running simulation tests
module App.Sim.SimRunner

open Rbt.Renderer
open Platform
open Rbt.Platform
open App.Sim.SimWindow
open App.Sim.ImageCompare

// =============================================================================
// Configuration
// =============================================================================

type SimConfig = {
    Html: string
    Width: int
    Height: int
    Events: (int * InputEvent) list    // (ms, event)
    CaptureTimes: int list             // ms at which to capture
    BaseUrl: string                    // base URL for resolving relative resources
}

type SimResult = {
    Frames: (int * Framebuffer) list
    FinalFrame: Framebuffer option
}

// =============================================================================
// URL resolution helpers (for --render mode with local files)
// =============================================================================

/// Walk MutableDom tree rewriting relative URLs to absolute
let private resolveUrls (baseUrl: string) (node: Browser.MutableDom.DomNode) =
    let rec walk (n: Browser.MutableDom.DomNode) =
        match n.kind with
        | Browser.MutableDom.ElementNode(tag, attrs, styles, listeners) ->
            let mutable changed = false
            let mutable newAttrs = attrs
            if tag = "img" then
                match Map.tryFind "src" attrs with
                | Some src when not (Browser.UrlService.isAbsoluteUrl src) ->
                    newAttrs <- Map.add "src" (Browser.UrlService.resolve baseUrl src) newAttrs
                    changed <- true
                | _ -> ()
            if tag = "a" then
                match Map.tryFind "href" attrs with
                | Some href when not (Browser.UrlService.isAbsoluteUrl href) && not (href.StartsWith("#")) ->
                    newAttrs <- Map.add "href" (Browser.UrlService.resolve baseUrl href) newAttrs
                    changed <- true
                | _ -> ()
            if changed then
                n.kind <- Browser.MutableDom.ElementNode(tag, newAttrs, styles, listeners)
            for child in n.children do
                walk child
        | _ -> ()
    walk node

let private isCssWs (c: char) = c = ' ' || c = '\t' || c = '\r' || c = '\n' || c = '\f'

/// Resolve relative url() references in CSS text against a base URL
let private resolveCssUrls (cssBaseUrl: string) (cssText: string) : string =
    if cssBaseUrl = "" then cssText
    else
        let sb = System.Text.StringBuilder(cssText.Length)
        let mutable pos = 0
        while pos < cssText.Length do
            let idx = cssText.IndexOf("url(", pos, System.StringComparison.Ordinal)
            if idx < 0 then
                sb.Append(cssText, pos, cssText.Length - pos) |> ignore
                pos <- cssText.Length
            else
                sb.Append(cssText, pos, idx - pos) |> ignore
                let mutable p = idx + 4
                while p < cssText.Length && isCssWs cssText.[p] do p <- p + 1
                let mutable quote = '\000'
                if p < cssText.Length && (cssText.[p] = '"' || cssText.[p] = '\'') then
                    quote <- cssText.[p]
                    p <- p + 1
                let uStart = p
                let mutable ok = true
                while p < cssText.Length && ok do
                    let ch = cssText.[p]
                    if quote <> '\000' then
                        if ch = quote then ok <- false
                        else p <- p + 1
                    elif ch = ')' || ch = '"' || ch = '\'' then ok <- false
                    else p <- p + 1
                let uEnd = p
                let url = cssText.Substring(uStart, uEnd - uStart).Trim()
                if quote <> '\000' && p < cssText.Length && cssText.[p] = quote then p <- p + 1
                while p < cssText.Length && isCssWs cssText.[p] do p <- p + 1
                if url <> "" && p < cssText.Length && cssText.[p] = ')' then
                    let fullEnd = p + 1
                    if Browser.UrlService.isAbsoluteUrl url || url.StartsWith("data:") then
                        sb.Append(cssText, idx, fullEnd - idx) |> ignore
                    else
                        let resolved = Browser.UrlService.resolve cssBaseUrl url
                        sb.Append("url(\"").Append(resolved).Append("\")") |> ignore
                    pos <- fullEnd
                else
                    sb.Append(cssText, idx, 4) |> ignore
                    pos <- idx + 4
        sb.ToString()

/// Convert a file:// URL to a local file path, stripping query strings
let private toLocalPath (url: string) : string =
    if url.StartsWith("file://") then
        try
            let uri = System.Uri(url)
            uri.LocalPath
        with _ -> url
    else
        // Strip query string from bare paths
        match url.IndexOf('?') with
        | -1 -> url
        | i -> url.Substring(0, i)

/// Resolve @import directives by fetching and inlining the imported CSS.
/// Media queries and import layers are preserved as wrapper rules. Max 3 levels.
let rec private resolveImports (cssText: string) (baseUrl: string) (depth: int) : string =
    if depth > 3 then cssText
    else
        Browser.PageResourceService.inlineCssImports
            (fun resolvedUrl -> Browser.NetworkService.fetchString resolvedUrl)
            cssText
            baseUrl

/// Load external stylesheets referenced by <link rel="stylesheet"> and resolve their URLs
let private loadExternalCss (baseUrl: string) (dom: Browser.Dom.Node) : string =
    let linkedHrefs = Browser.ResourceDomService.extractLinkedStylesheets dom
    linkedHrefs
    |> List.map (fun href ->
        let resolvedHref =
            if Browser.UrlService.isAbsoluteUrl href then href
            else Browser.UrlService.resolve baseUrl href
        try
            let css = Browser.NetworkService.fetchString resolvedHref
            let css = resolveImports css resolvedHref 0
            resolveCssUrls resolvedHref css
        with ex ->
            eprintfn "[css] Failed to fetch stylesheet %s: %s" resolvedHref ex.Message
            "")
    |> String.concat "\n"

// =============================================================================
// Runner
// =============================================================================

/// Run a simulation with the given config, returns captured frames
let run (config: SimConfig) : SimResult =
    let window = SimWindow(config.Width, config.Height)

    // Set up captures
    window.SetCaptureTimes(config.CaptureTimes)
    window.InjectEvents(config.Events @ [max 1000 (config.CaptureTimes |> List.fold max 0) + 100, InputEvent.Close])

    let baseUrl = config.BaseUrl

    // Render the HTML content
    let contentCmds =
        try
            let dom = Browser.DomService.parseHtml config.Html
            let factory = Browser.MutableDomService.createFactory()
            let mutableRoot = Browser.MutableDomService.fromDomNode factory dom

            // Resolve relative URLs in DOM when a base URL is provided
            if baseUrl <> "" then
                resolveUrls baseUrl mutableRoot

            let sw = System.Diagnostics.Stopwatch.StartNew()
            eprintfn "[timing] starting render pipeline..."
            let defaultCss = Browser.UserAgentCss.css

            // Load external stylesheets with URL resolution
            eprintfn "[timing] loading external CSS..."
            let externalCss =
                if baseUrl <> "" then loadExternalCss baseUrl dom
                else ""
            eprintfn "[timing] CSS load: %dms (len=%d)" sw.ElapsedMilliseconds externalCss.Length; sw.Restart()

            // Inline CSS from <style> elements, with url() resolution
            let styleCss =
                Browser.ResourceDomService.extractStyleText dom |> String.concat "\n"
                |> resolveCssUrls baseUrl

            // Record how many leading rules are user-agent (prepended) for origin-aware cascading.
            Browser.Cascade.documentUaRuleCount <- (Browser.StyleService.parseStylesheet defaultCss).Length
            let stylesheet = Browser.StyleService.parseStylesheet (defaultCss + "\n" + externalCss + "\n" + styleCss)
            eprintfn "[timing] CSS parse: %dms (%d rules)" sw.ElapsedMilliseconds stylesheet.Length; sw.Restart()
            let ctx = Browser.StyleService.defaultsContext
            let stats = Browser.LayoutService.createStats()
            let ops =
                Browser.EngineResources.renderSettled (fun () ->
                    let (layoutBox, _) =
                        Browser.LayoutService.layoutRoot
                            mutableRoot (float config.Width) (float config.Height) stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats
                    eprintfn "[timing] layout: %dms" sw.ElapsedMilliseconds; sw.Restart()
                    Browser.RenderService.paint layoutBox)
            eprintfn "[timing] paint: %dms" sw.ElapsedMilliseconds; sw.Restart()
            Browser.RenderService.translate ops
        with ex ->
            eprintfn "Sim render error: %s" ex.Message
            [ Clear Color.white ]

    // Run window with content rendering
    (window :> IWindow).Run(
        (fun _ev -> ()),
        (fun w h ->
            [ Clear Color.white ] @ contentCmds))

    let captured =
        window.CapturedFrames
        |> Seq.map (fun kvp -> (kvp.Key, kvp.Value))
        |> Seq.sortBy fst
        |> Seq.toList

    { Frames = captured
      FinalFrame = window.LastFramebuffer }

// =============================================================================
// Convenience test helpers
// =============================================================================

/// Render HTML and capture a single frame at time 0
let renderOnce (html: string) (width: int) (height: int) : Framebuffer =
    let result = run { Html = html; Width = width; Height = height; Events = []; CaptureTimes = [0]; BaseUrl = "" }
    match result.Frames with
    | (_, fb) :: _ -> fb
    | [] ->
        match result.FinalFrame with
        | Some fb -> fb
        | None -> Framebuffer.create width height Color.black

/// Render HTML with a base URL for relative resource resolution
let renderOnceWithBase (html: string) (width: int) (height: int) (baseUrl: string) : Framebuffer =
    let result = run { Html = html; Width = width; Height = height; Events = []; CaptureTimes = [0]; BaseUrl = baseUrl }
    match result.Frames with
    | (_, fb) :: _ -> fb
    | [] ->
        match result.FinalFrame with
        | Some fb -> fb
        | None -> Framebuffer.create width height Color.black

/// Render HTML, capture frame, verify a pixel region has expected color
let verifyColor (html: string) (width: int) (height: int) (x: int) (y: int) (w: int) (h: int) (expectedColor: Color) (tolerance: int) : bool =
    let fb = renderOnce html width height
    let count = countColor fb x y w h expectedColor tolerance
    let total = w * h
    let ratio = float count / float total
    ratio > 0.5  // At least 50% of the region should match

/// Render HTML and save as PPM for visual inspection
let renderToPpm (html: string) (width: int) (height: int) (path: string) =
    let fb = renderOnce html width height
    writePpm path fb
    printfn "Wrote %s (%dx%d)" path width height

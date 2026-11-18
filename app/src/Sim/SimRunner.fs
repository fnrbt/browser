/// Test harness for running simulation tests
module App.Sim.SimRunner

open Rbt.Renderer
open Platform
open Rbt.Widgets.Platform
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

/// Resolve relative url() references in CSS text against a base URL
let private resolveCssUrls (cssBaseUrl: string) (cssText: string) : string =
    if cssBaseUrl = "" then cssText
    else
        let re = System.Text.RegularExpressions.Regex("""url\(\s*["']?([^"')]+)["']?\s*\)""")
        re.Replace(cssText, fun m ->
            let url = m.Groups.[1].Value.Trim()
            if Browser.UrlService.isAbsoluteUrl url || url.StartsWith("data:") then
                m.Value
            else
                let resolved = Browser.UrlService.resolve cssBaseUrl url
                sprintf "url(\"%s\")" resolved)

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
        let importRe = System.Text.RegularExpressions.Regex("""@import\s+(?:url\(\s*["']?([^"')]+)["']?\s*\)|["']([^"']+)["'])\s*([^;]*);""")
        let mutable result = cssText
        let mutable m = importRe.Match(result)
        while m.Success do
            let url =
                let urlValue = m.Groups.[1].Value.Trim()
                if urlValue <> "" then urlValue else m.Groups.[2].Value.Trim()
            // @import media query: wrap the inlined sheet in @media <query> {…}
            // so the existing media-rule evaluation gates it (CSS Cascade §3.1).
            let importLayer, mediaQuery = Browser.PageResourceService.parseImportPrelude m.Groups.[3].Value
            let imported =
                let resolvedUrl =
                    if Browser.UrlService.isAbsoluteUrl url then url
                    else Browser.UrlService.resolve baseUrl url
                let css =
                    try
                        let css = Browser.NetworkService.fetchString resolvedUrl
                        resolveImports css resolvedUrl (depth + 1)
                    with _ -> ""
                if css = "" then css
                else Browser.PageResourceService.wrapImportedCss importLayer mediaQuery css
            result <- result.Substring(0, m.Index) + imported + result.Substring(m.Index + m.Length)
            m <- importRe.Match(result, m.Index + imported.Length)
        result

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
                            mutableRoot (float config.Width) (float config.Height) stylesheet ctx Map.empty stats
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

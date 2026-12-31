module X11App.Control

open System
open System.IO
open Rbt.Renderer

// =============================================================================
// PNG encoding (standalone, from ImageCompare pattern)
// =============================================================================

let encodePng (fb: Framebuffer) : byte[] =
    use ms = new MemoryStream()
    let write (bytes: byte[]) = ms.Write(bytes, 0, bytes.Length)

    let crc32table =
        Array.init 256 (fun n ->
            let mutable c = uint32 n
            for _ = 0 to 7 do
                if c &&& 1u <> 0u then c <- 0xEDB88320u ^^^ (c >>> 1) else c <- c >>> 1
            c)
    let crc32 (data: byte[]) (offset: int) (length: int) =
        let mutable c = 0xFFFFFFFFu
        for i = offset to offset + length - 1 do
            c <- crc32table.[int ((c ^^^ uint32 data.[i]) &&& 0xFFu)] ^^^ (c >>> 8)
        c ^^^ 0xFFFFFFFFu

    let writeU32BE (v: uint32) (buf: byte[]) (off: int) =
        buf.[off] <- byte (v >>> 24); buf.[off+1] <- byte (v >>> 16)
        buf.[off+2] <- byte (v >>> 8); buf.[off+3] <- byte v

    let writeChunk (chunkType: string) (data: byte[]) =
        let lenBuf = Array.zeroCreate 4
        writeU32BE (uint32 data.Length) lenBuf 0
        write lenBuf
        let typeBytes = Text.Encoding.ASCII.GetBytes(chunkType)
        write typeBytes
        write data
        let crcBuf = Array.zeroCreate (4 + data.Length)
        Array.Copy(typeBytes, 0, crcBuf, 0, 4)
        Array.Copy(data, 0, crcBuf, 4, data.Length)
        let crcVal = crc32 crcBuf 0 crcBuf.Length
        let crcOut = Array.zeroCreate 4
        writeU32BE crcVal crcOut 0
        write crcOut

    // PNG signature
    write [| 137uy; 80uy; 78uy; 71uy; 13uy; 10uy; 26uy; 10uy |]

    // IHDR
    let ihdr = Array.zeroCreate 13
    writeU32BE (uint32 fb.W) ihdr 0
    writeU32BE (uint32 fb.H) ihdr 4
    ihdr.[8] <- 8uy; ihdr.[9] <- 2uy  // 8-bit RGB
    writeChunk "IHDR" ihdr

    // IDAT
    let rawData = Array.zeroCreate (fb.H * (1 + fb.W * 3))
    let fpx = fb.Px.Span
    for y = 0 to fb.H - 1 do
        let rowOff = y * (1 + fb.W * 3)
        rawData.[rowOff] <- 0uy
        for x = 0 to fb.W - 1 do
            let px = fpx.[y * fb.W + x]
            let off = rowOff + 1 + x * 3
            rawData.[off] <- Pixel.r px
            rawData.[off + 1] <- Pixel.g px
            rawData.[off + 2] <- Pixel.b px
    use zms = new MemoryStream()
    zms.WriteByte(0x78uy); zms.WriteByte(0x01uy)
    use deflate = new IO.Compression.DeflateStream(zms, IO.Compression.CompressionLevel.Fastest, true)
    deflate.Write(rawData, 0, rawData.Length)
    deflate.Close()
    let mutable a = 1u
    let mutable b = 0u
    for i = 0 to rawData.Length - 1 do
        a <- (a + uint32 rawData.[i]) % 65521u
        b <- (b + a) % 65521u
    let adler = (b <<< 16) ||| a
    let adlerBuf = Array.zeroCreate 4
    writeU32BE adler adlerBuf 0
    zms.Write(adlerBuf, 0, 4)
    writeChunk "IDAT" (zms.ToArray())

    writeChunk "IEND" [||]
    ms.ToArray()

// =============================================================================
// Headless browser state (no window needed)
// =============================================================================

type ControlState = {
    mutable DomRoot: Browser.MutableDom.DomNode option
    mutable Stylesheet: Browser.CssParser.StyleSheet
    mutable LayoutRoot: Browser.IncrementalLayout.MLayoutBox option
    mutable LayoutCache: Browser.IncrementalLayout.LayoutCache
    mutable ContentCmds: Cmd list
    mutable ContentHeight: float
    mutable ScrollY: float
    mutable ContentDirty: bool
    mutable CurrentUrl: string
    mutable Width: int
    mutable Height: int
    mutable Title: string
    RasterBackend: Backend
}

let createControlState width height = {
    DomRoot = None
    Stylesheet = Browser.CssParser.parse ""
    LayoutRoot = None
    LayoutCache = Browser.IncrementalLayout.emptyLayoutCache ()
    ContentCmds = []
    ContentHeight = 0.0
    ScrollY = 0.0
    ContentDirty = true
    CurrentUrl = ""
    Width = width
    Height = height
    Title = ""
    RasterBackend = Raster.create()
}

// =============================================================================
// Content pipeline (reused from Main.fs / BrowserApp.fs patterns)
// =============================================================================

let private defaultCss = Browser.UserAgentCss.css

let rec private resolveImports (cssText: string) (baseUrl: string) (depth: int) : string =
    if depth > 3 then cssText
    else
        let importRe = Text.RegularExpressions.Regex("""@import\s+url\(["']?([^"')]+)["']?\)([^;]*);""")
        let mutable result = cssText
        let mutable m = importRe.Match(result)
        while m.Success do
            let url = m.Groups.[1].Value.Trim()
            let mediaQuery = m.Groups.[2].Value.Trim().ToLower()
            let shouldSkip =
                mediaQuery.Contains("prefers-color-scheme: dark") ||
                mediaQuery.Contains("prefers-contrast: more")
            let imported =
                if shouldSkip then ""
                else
                    let resolvedUrl =
                        if Browser.UrlResolver.isAbsoluteUrl url then url
                        else Browser.UrlResolver.resolve baseUrl url
                    try
                        let css = Browser.HttpFetch.fetchString resolvedUrl
                        resolveImports css resolvedUrl (depth + 1)
                    with _ -> ""
            result <- result.Substring(0, m.Index) + imported + result.Substring(m.Index + m.Length)
            m <- importRe.Match(result, m.Index + imported.Length)
        result

let private resolveCssUrls (cssBaseUrl: string) (cssText: string) : string =
    if cssBaseUrl = "" then cssText
    else
        let re = Text.RegularExpressions.Regex("""url\(\s*["']?([^"')]+)["']?\s*\)""")
        re.Replace(cssText, fun m ->
            let url = m.Groups.[1].Value.Trim()
            if Browser.UrlResolver.isAbsoluteUrl url || url.StartsWith("data:") then
                m.Value
            else
                let resolved = Browser.UrlResolver.resolve cssBaseUrl url
                sprintf "url(\"%s\")" resolved)

let private resolveUrls (baseUrl: string) (node: Browser.MutableDom.DomNode) =
    let rec walk (n: Browser.MutableDom.DomNode) =
        match n.kind with
        | Browser.MutableDom.ElementNode(tag, attrs, styles, listeners) ->
            let mutable changed = false
            let mutable newAttrs = attrs
            if tag = "img" then
                match Map.tryFind "src" attrs with
                | Some src when not (Browser.UrlResolver.isAbsoluteUrl src) ->
                    newAttrs <- Map.add "src" (Browser.UrlResolver.resolve baseUrl src) newAttrs
                    changed <- true
                | _ -> ()
            if tag = "a" then
                match Map.tryFind "href" attrs with
                | Some href when not (Browser.UrlResolver.isAbsoluteUrl href) && not (href.StartsWith("#")) ->
                    newAttrs <- Map.add "href" (Browser.UrlResolver.resolve baseUrl href) newAttrs
                    changed <- true
                | _ -> ()
            if changed then
                n.kind <- Browser.MutableDom.ElementNode(tag, newAttrs, styles, listeners)
            for child in n.children do
                walk child
        | _ -> ()
    walk node

let private pageTitle (html: string) (url: string) : string =
    let lower = html.AsSpan()
    let mutable i = 0
    let mutable found = false
    let mutable startIdx = -1
    let mutable endIdx = -1
    while i < lower.Length - 7 && not found do
        if lower.[i] = '<' &&
           (lower.[i+1] = 't' || lower.[i+1] = 'T') &&
           (lower.[i+2] = 'i' || lower.[i+2] = 'I') &&
           (lower.[i+3] = 't' || lower.[i+3] = 'T') &&
           (lower.[i+4] = 'l' || lower.[i+4] = 'L') &&
           (lower.[i+5] = 'e' || lower.[i+5] = 'E') &&
           lower.[i+6] = '>' then
            startIdx <- i + 7
            let mutable j = startIdx
            while j < lower.Length - 8 && not found do
                if lower.[j] = '<' && lower.[j+1] = '/' &&
                   (lower.[j+2] = 't' || lower.[j+2] = 'T') &&
                   (lower.[j+3] = 'i' || lower.[j+3] = 'I') &&
                   (lower.[j+4] = 't' || lower.[j+4] = 'T') &&
                   (lower.[j+5] = 'l' || lower.[j+5] = 'L') &&
                   (lower.[j+6] = 'e' || lower.[j+6] = 'E') &&
                   lower.[j+7] = '>' then
                    endIdx <- j
                    found <- true
                j <- j + 1
        i <- i + 1
    if found && startIdx >= 0 && endIdx > startIdx then
        html.Substring(startIdx, endIdx - startIdx).Trim()
    else
        if url.Length > 0 then url else "Untitled"

let private loadContent (state: ControlState) (baseUrl: string) (html: string) =
    try
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom

        if baseUrl <> "" then
            resolveUrls baseUrl mutableRoot

        let inlineCss =
            Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
            |> resolveCssUrls baseUrl

        let linkedHrefs = Browser.IframeLoader.extractLinkedStylesheets dom
        let externalCss =
            linkedHrefs
            |> List.map (fun href ->
                let resolvedHref =
                    if Browser.UrlResolver.isAbsoluteUrl href then href
                    else Browser.UrlResolver.resolve baseUrl href
                try
                    let css = Browser.HttpFetch.fetchString resolvedHref
                    let css = resolveImports css resolvedHref 0
                    resolveCssUrls resolvedHref css
                with ex ->
                    eprintfn "[css] Failed to fetch stylesheet %s: %s" resolvedHref ex.Message
                    "")
            |> String.concat "\n"

        let combinedCss = defaultCss + "\n" + externalCss + "\n" + inlineCss
        let stylesheet = Browser.CssParser.parse combinedCss

        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot

        state.DomRoot <- Some mutableRoot
        state.Stylesheet <- stylesheet
        state.LayoutCache <- Browser.IncrementalLayout.emptyLayoutCache ()
        state.LayoutRoot <- None
        state.ScrollY <- 0.0
        state.ContentDirty <- true
        state.Title <- pageTitle html baseUrl
        true
    with ex ->
        eprintfn "[control] HTML parse error: %s" ex.Message
        false

let private updateContent (state: ControlState) =
    match state.DomRoot with
    | None -> ()
    | Some domRoot ->
        try
            let ctx = Browser.Units.Context.defaults
            let stats = Browser.IncrementalLayout.createStats()
            let (layoutBox, newCache) =
                Browser.IncrementalLayout.layoutRoot
                    domRoot (float state.Width) (float state.Height) state.Stylesheet ctx state.LayoutCache stats
            state.LayoutRoot <- Some layoutBox
            state.LayoutCache <- newCache
            state.ContentHeight <- layoutBox.height

            let ops = Browser.Paint.paint layoutBox
            state.ContentCmds <- Browser.RendererBackend.translate ops
            state.ContentDirty <- false
        with ex ->
            eprintfn "[control] Layout/paint error: %s" ex.Message
            state.ContentDirty <- false

// =============================================================================
// Rendering to framebuffer
// =============================================================================

let private renderToFramebuffer (state: ControlState) : Framebuffer =
    if state.ContentDirty then
        updateContent state

    let cmds =
        if state.ContentCmds.IsEmpty then
            [ Cmd.Clear Color.white ]
        else
            let maxScroll = max 0.0 (state.ContentHeight - float state.Height)
            state.ScrollY <- max 0.0 (min maxScroll state.ScrollY)
            [ Cmd.Clear Color.white
              Cmd.Group(Matrix3x2.translate 0.0 (-state.ScrollY), 1.0, state.ContentCmds) ]

    state.RasterBackend.Init state.Width state.Height
    state.RasterBackend.Submit cmds
    state.RasterBackend.Finish()

// =============================================================================
// Control protocol
//
// Commands (one per line on stdin):
//   navigate <url>        - fetch and render a page
//   render                - get PNG of current page
//   render <path>         - save PNG to file, respond with path
//   resize <w> <h>        - change viewport size
//   scroll <dy>           - scroll by dy pixels (positive = down)
//   scroll-to <y>         - scroll to absolute position
//   title                 - get page title
//   url                   - get current URL
//   content-height        - get content height
//   quit                  - exit
//
// Responses (on stdout):
//   ok                    - success (for navigate, resize, scroll, quit)
//   ok <info>             - success with data (for title, url, etc.)
//   error <message>       - failure
//   png <length>\n<bytes> - binary PNG data (for render without path)
//   png-file <path>       - PNG saved to file (for render with path)
//
// All diagnostic output goes to stderr.
// =============================================================================

let run (args: string[]) =
    let mutable width = 1024
    let mutable height = 768

    // Parse optional --width/--height from args after --control
    let mutable i = 0
    while i < args.Length do
        match args.[i] with
        | "--width" when i + 1 < args.Length ->
            width <- int args.[i + 1]; i <- i + 2
        | "--height" when i + 1 < args.Length ->
            height <- int args.[i + 1]; i <- i + 2
        | _ -> i <- i + 1

    // Init image decoder in sync mode
    try Platform.ImageDecode.init ignore
    with ex -> eprintfn "[img-decoder] init failed: %s" ex.Message
    Browser.ImageLoader.syncMode <- true

    let state = createControlState width height

    let stdout = Console.OpenStandardOutput()
    let stdoutWriter = new StreamWriter(stdout, Text.Encoding.UTF8, AutoFlush = true)
    let respond (s: string) = stdoutWriter.WriteLine(s)

    eprintfn "[control] Ready (%dx%d)" width height
    respond "ready"

    let mutable running = true
    while running do
        let line = Console.ReadLine()
        if line = null then
            running <- false
        else
            let parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)
            if parts.Length = 0 then () else
            let cmd = parts.[0].ToLower()
            let arg = if parts.Length > 1 then parts.[1].Trim() else ""

            match cmd with
            | "navigate" ->
                if arg = "" then
                    respond "error missing-url"
                else
                    let url =
                        if Browser.UrlResolver.isAbsoluteUrl arg then arg
                        elif state.CurrentUrl <> "" then Browser.UrlResolver.resolve state.CurrentUrl arg
                        else arg
                    try
                        eprintfn "[control] Navigating to %s" url
                        let html =
                            if url.StartsWith("data:") then
                                // data:text/html,<content> or data:text/html;base64,<content>
                                let afterScheme = url.Substring(5) // skip "data:"
                                let commaIdx = afterScheme.IndexOf(',')
                                if commaIdx >= 0 then
                                    let meta = afterScheme.Substring(0, commaIdx).ToLower()
                                    let payload = afterScheme.Substring(commaIdx + 1)
                                    if meta.Contains("base64") then
                                        let bytes = Convert.FromBase64String(payload)
                                        Text.Encoding.UTF8.GetString(bytes)
                                    else
                                        Uri.UnescapeDataString(payload)
                                else afterScheme
                            else
                                Browser.HttpFetch.fetchString url
                        if loadContent state url html then
                            state.CurrentUrl <- url
                            respond (sprintf "ok %s" state.Title)
                        else
                            respond "error parse-failed"
                    with ex ->
                        respond (sprintf "error %s" (ex.Message.Replace('\n', ' ')))

            | "render" ->
                eprintfn "[control] Rendering %dx%d" state.Width state.Height
                let fb = renderToFramebuffer state
                let pngBytes = encodePng fb
                if arg <> "" then
                    // Save to file
                    try
                        File.WriteAllBytes(arg, pngBytes)
                        respond (sprintf "png-file %s" arg)
                    with ex ->
                        respond (sprintf "error %s" (ex.Message.Replace('\n', ' ')))
                else
                    // Write binary to stdout
                    respond (sprintf "png %d" pngBytes.Length)
                    stdoutWriter.Flush()
                    stdout.Write(pngBytes, 0, pngBytes.Length)
                    stdout.Flush()

            | "resize" ->
                let sizeParts = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                if sizeParts.Length >= 2 then
                    match Int32.TryParse(sizeParts.[0]), Int32.TryParse(sizeParts.[1]) with
                    | (true, w), (true, h) when w > 0 && h > 0 ->
                        state.Width <- w
                        state.Height <- h
                        state.ContentDirty <- true
                        state.LayoutCache <- Browser.IncrementalLayout.emptyLayoutCache ()
                        respond "ok"
                    | _ -> respond "error invalid-dimensions"
                else respond "error usage: resize <w> <h>"

            | "load-html" ->
                // Read N lines of HTML from stdin, join with newlines
                // Usage: load-html <line-count>\n<line1>\n<line2>\n...
                match Int32.TryParse(arg) with
                | true, lineCount when lineCount > 0 ->
                    let lines = ResizeArray<string>()
                    for _ = 1 to lineCount do
                        let l = Console.ReadLine()
                        if l <> null then lines.Add(l)
                    let html = String.Join("\n", lines)
                    if loadContent state "" html then
                        state.CurrentUrl <- ""
                        respond (sprintf "ok %s" state.Title)
                    else
                        respond "error parse-failed"
                | _ -> respond "error usage: load-html <line-count>"

            | "scroll" ->
                match Double.TryParse(arg) with
                | true, dy ->
                    state.ScrollY <- state.ScrollY + dy
                    let maxScroll = max 0.0 (state.ContentHeight - float state.Height)
                    state.ScrollY <- max 0.0 (min maxScroll state.ScrollY)
                    respond (sprintf "ok %.0f" state.ScrollY)
                | _ -> respond "error invalid-scroll-value"

            | "scroll-to" ->
                match Double.TryParse(arg) with
                | true, y ->
                    state.ScrollY <- y
                    let maxScroll = max 0.0 (state.ContentHeight - float state.Height)
                    state.ScrollY <- max 0.0 (min maxScroll state.ScrollY)
                    respond (sprintf "ok %.0f" state.ScrollY)
                | _ -> respond "error invalid-scroll-value"

            | "title" ->
                respond (sprintf "ok %s" state.Title)

            | "url" ->
                respond (sprintf "ok %s" state.CurrentUrl)

            | "content-height" ->
                if state.ContentDirty then updateContent state
                respond (sprintf "ok %.0f" state.ContentHeight)

            | "quit" ->
                respond "ok"
                running <- false

            | _ ->
                respond (sprintf "error unknown-command: %s" cmd)

    eprintfn "[control] Exiting"
    0

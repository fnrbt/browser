/// Comprehensive web page rendering tests - fetch real sites, render, inspect
module App.Sim.WebTest

open System
open Renderer
open App.Sim.SimWindow
open App.Sim.SimRunner
open App.Sim.ImageCompare
open Platform

let private httpClient = lazy (
    let c = new Net.Http.HttpClient()
    c.Timeout <- TimeSpan.FromSeconds(15.0)
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 BrowserBrowser/1.0")
    c)

let private defaultCss = Browser.UserAgentCss.css

/// Walk MutableDom tree rewriting relative URLs to absolute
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

/// Full pipeline: fetch page + external CSS, parse, layout, paint, rasterize
let private renderUrl (url: string) (width: int) (height: int) : Framebuffer * string =
    let html =
        if Browser.UrlResolver.isHttpUrl url then
            httpClient.Value.GetStringAsync(url).Result
        else
            IO.File.ReadAllText(url)

    let dom = Browser.HtmlParser.parse html
    let factory = Browser.MutableDom.createFactory()
    let mutableRoot = Browser.MutableDom.fromDomNode factory dom

    // Resolve relative URLs
    if url <> "" then
        resolveUrls url mutableRoot

    // Collect CSS
    let inlineCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
    let linkedHrefs = Browser.IframeLoader.extractLinkedStylesheets dom
    let externalCss =
        linkedHrefs
        |> List.map (fun href ->
            let resolved =
                if Browser.UrlResolver.isAbsoluteUrl href then href
                else Browser.UrlResolver.resolve url href
            try
                if Browser.UrlResolver.isHttpUrl resolved then
                    httpClient.Value.GetStringAsync(resolved).Result
                else ""
            with ex ->
                eprintfn "  [css] Failed: %s (%s)" resolved ex.Message
                "")
        |> String.concat "\n"

    let combinedCss = defaultCss + "\n" + externalCss + "\n" + inlineCss
    let stylesheet = Browser.CssParser.parse combinedCss

    Browser.Interactive.clearRegistry()
    Browser.Interactive.registerNode mutableRoot

    let ctx = Browser.Units.Context.defaults
    let stats = Browser.IncrementalLayout.createStats()
    let (layoutBox, _) =
        Browser.IncrementalLayout.layoutRoot
            mutableRoot (float width) (float height) stylesheet ctx Map.empty stats
    let ops = Browser.Paint.paint layoutBox
    let cmds = Browser.RendererBackend.translate ops

    let window = SimWindow(width, height)
    let fb = window.RenderSingle(fun _w _h -> [ Clear Color.white ] @ cmds)
    (fb, html)

/// Render HTML with full pipeline including hover/scroll interaction
let private renderWithInteraction (html: string) (css: string) (width: int) (height: int)
    (events: (int * InputEvent) list) (captureTimes: int list) : (int * Framebuffer) list =

    let dom = Browser.HtmlParser.parse html
    let factory = Browser.MutableDom.createFactory()
    let mutableRoot = Browser.MutableDom.fromDomNode factory dom
    let inlineCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
    let combinedCss = defaultCss + "\n" + css + "\n" + inlineCss
    let stylesheet = Browser.CssParser.parse combinedCss

    Browser.Interactive.clearRegistry()
    Browser.Interactive.registerNode mutableRoot

    let mutable layoutCache : Browser.IncrementalLayout.LayoutCache = Map.empty
    let mutable layoutRoot : Browser.IncrementalLayout.MLayoutBox option = None
    let mutable contentCmds : Cmd list = []
    let mutable contentDirty = true
    let mutable scrollY = 0.0

    let updateLayout () =
        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (box, newCache) =
            Browser.IncrementalLayout.layoutRoot
                mutableRoot (float width) (float height) stylesheet ctx layoutCache stats
        layoutRoot <- Some box
        layoutCache <- newCache
        let ops = Browser.Paint.paint box
        contentCmds <- Browser.RendererBackend.translate ops
        contentDirty <- false

    // Force initial layout before the event loop starts
    updateLayout()

    let window = SimWindow(width, height)
    let iwindow = window :> IWindow
    window.SetCaptureTimes(captureTimes)
    let closeTime = (captureTimes |> List.fold max 0) + 200
    window.InjectEvents(events @ [closeTime, InputEvent.Close])

    iwindow.Run(
        (fun ev ->
            match ev with
            | MouseMove(x, y) ->
                match layoutRoot with
                | Some lr ->
                    let contentY = y + scrollY
                    let changed = Browser.Interactive.updateHoverState x contentY lr mutableRoot
                    if changed then
                        layoutCache <- Map.empty
                        contentDirty <- true
                        iwindow.RequestRedraw()
                | None -> ()
            | MouseScroll(_, dy) ->
                scrollY <- scrollY + dy * 40.0
                scrollY <- max 0.0 scrollY
                iwindow.RequestRedraw()
            | _ -> ()
            iwindow.RequestRedraw()),
        (fun w h ->
            if contentDirty then updateLayout()
            let clipPath = [ MoveTo(vec2 0.0 0.0); LineTo(vec2 (float w) 0.0)
                             LineTo(vec2 (float w) (float h)); LineTo(vec2 0.0 (float h)); PathSeg.Close ]
            [ Clear Color.white
              Clip(clipPath, NonZero,
                [ Group(Matrix3x2.translate 0.0 (-scrollY), 1.0, contentCmds) ]) ]))

    window.CapturedFrames
    |> Seq.map (fun kvp -> (kvp.Key, kvp.Value))
    |> Seq.sortBy fst
    |> Seq.toList

/// Analyze a framebuffer for common layout issues
let private analyzeLayout (fb: Framebuffer) (label: string) =
    let px = fb.Px.Span
    let mutable allWhite = true
    let mutable allBlack = true
    let mutable nonTransparent = 0
    let mutable hasColor = false
    for i = 0 to fb.Px.Length - 1 do
        let p = px.[i]
        let r, g, b, a = Pixel.r p, Pixel.g p, Pixel.b p, Pixel.a p
        if a > 0uy then nonTransparent <- nonTransparent + 1
        if r <> 255uy || g <> 255uy || b <> 255uy then allWhite <- false
        if r <> 0uy || g <> 0uy || b <> 0uy then allBlack <- false
        if r > 10uy || g > 10uy || b > 10uy then hasColor <- true

    let total = fb.Px.Length
    let pctVisible = float nonTransparent / float total * 100.0
    printfn "  [%s] %dx%d, visible=%.0f%%, allWhite=%b, allBlack=%b"
        label fb.W fb.H pctVisible allWhite allBlack

    // Check for horizontal overflow: look for non-white pixels at the right edge
    let mutable rightEdgeContent = 0
    for y = 0 to fb.H - 1 do
        let p = px.[y * fb.W + fb.W - 1]
        if Pixel.r p <> 255uy || Pixel.g p <> 255uy || Pixel.b p <> 255uy then
            rightEdgeContent <- rightEdgeContent + 1
    if rightEdgeContent > fb.H / 2 then
        printfn "  [%s] WARNING: Content touching right edge (%d/%d rows) - possible overflow" label rightEdgeContent fb.H

    // Check for content: at least top 200px should have some non-white pixels
    let mutable topContent = 0
    let checkH = min 200 fb.H
    for y = 0 to checkH - 1 do
        for x = 0 to fb.W - 1 do
            let p = px.[y * fb.W + x]
            if Pixel.r p <> 255uy || Pixel.g p <> 255uy || Pixel.b p <> 255uy then
                topContent <- topContent + 1
    if topContent < 100 then
        printfn "  [%s] WARNING: Very little content in top 200px (%d non-white pixels)" label topContent

let private outDir = "/tmp/browser-webtest"

/// Run all web tests
let runAll () =
    try IO.Directory.CreateDirectory(outDir) |> ignore with _ -> ()

    printfn ""
    printfn "=========================================="
    printfn " Web Page Rendering Tests"
    printfn "=========================================="

    // =========================================================================
    // 1. Fetch and render real websites
    // =========================================================================
    printfn ""
    printfn "--- Real Website Rendering ---"

    let sites = [
        ("example.com", "http://example.com")
        ("info.cern.ch", "http://info.cern.ch")
        ("motherfuckingwebsite", "http://motherfuckingwebsite.com")
    ]

    for (name, url) in sites do
        printf "  %-40s " name
        try
            let sw = Diagnostics.Stopwatch.StartNew()
            let (fb, html) = renderUrl url 1024 768
            let ms = sw.ElapsedMilliseconds
            let path = IO.Path.Combine(outDir, sprintf "%s.png" name)
            writePng path fb
            printfn "OK (%dms, %d chars)" ms html.Length
            analyzeLayout fb name
        with ex ->
            printfn "FAIL: %s" ex.Message

    // =========================================================================
    // 2. Tricky HTML layouts that stress the engine
    // =========================================================================
    printfn ""
    printfn "--- Layout Stress Tests ---"

    let layoutTests = [
        "table-basic", """<html><body style="margin:0;background:white">
            <table border="1" style="border-collapse:collapse">
                <tr><th style="padding:8px;background:#eee">Name</th><th style="padding:8px;background:#eee">Value</th></tr>
                <tr><td style="padding:8px">Alpha</td><td style="padding:8px">100</td></tr>
                <tr><td style="padding:8px">Beta</td><td style="padding:8px">200</td></tr>
            </table>
        </body></html>"""

        "nested-divs", """<html><body style="margin:0;background:white">
            <div style="padding:20px;background:#f0f0f0">
                <div style="padding:15px;background:#e0e0e0;margin-bottom:10px">
                    <div style="padding:10px;background:#d0d0d0">
                        <p style="margin:0">Deeply nested content</p>
                    </div>
                </div>
                <div style="padding:15px;background:#e0e0e0">
                    <p style="margin:0">Sibling div</p>
                </div>
            </div>
        </body></html>"""

        "float-layout", """<html><body style="margin:0;background:white">
            <div style="overflow:hidden;padding:10px">
                <div style="float:left;width:200px;height:100px;background:red;margin-right:10px"></div>
                <div style="float:left;width:200px;height:100px;background:blue;margin-right:10px"></div>
                <div style="float:left;width:200px;height:100px;background:green"></div>
            </div>
            <div style="clear:both;height:50px;background:yellow;margin-top:10px"></div>
        </body></html>"""

        "flexbox-wrap", """<html><body style="margin:0;background:white">
            <div style="display:flex;flex-wrap:wrap;gap:10px;padding:10px">
                <div style="width:150px;height:80px;background:#e74c3c"></div>
                <div style="width:150px;height:80px;background:#3498db"></div>
                <div style="width:150px;height:80px;background:#2ecc71"></div>
                <div style="width:150px;height:80px;background:#f39c12"></div>
                <div style="width:150px;height:80px;background:#9b59b6"></div>
                <div style="width:150px;height:80px;background:#1abc9c"></div>
            </div>
        </body></html>"""

        "flex-justify", """<html><body style="margin:0;background:white">
            <div style="display:flex;justify-content:space-between;padding:20px;background:#f8f8f8">
                <div style="width:80px;height:80px;background:red"></div>
                <div style="width:80px;height:80px;background:green"></div>
                <div style="width:80px;height:80px;background:blue"></div>
            </div>
            <div style="display:flex;justify-content:center;padding:20px;margin-top:10px;background:#f0f0f0">
                <div style="width:80px;height:80px;background:orange;margin:0 10px"></div>
                <div style="width:80px;height:80px;background:purple;margin:0 10px"></div>
            </div>
        </body></html>"""

        "percent-width", """<html><body style="margin:0;background:white">
            <div style="width:100%;background:#eee;padding:10px;box-sizing:border-box">
                <div style="width:50%;height:60px;background:red;display:inline-block"></div>
                <div style="width:25%;height:60px;background:blue;display:inline-block"></div>
            </div>
            <div style="width:80%;margin:10px auto;height:60px;background:green"></div>
        </body></html>"""

        "text-overflow", """<html><body style="margin:0;background:white">
            <div style="width:200px;padding:10px;background:#f0f0f0;margin:10px">
                <p style="margin:0;overflow:hidden;white-space:nowrap;text-overflow:ellipsis">
                    This is a very long line of text that should be truncated with an ellipsis
                </p>
            </div>
            <div style="width:200px;padding:10px;background:#e0e0e0;margin:10px">
                <p style="margin:0">This is a paragraph that should wrap normally within the container width</p>
            </div>
        </body></html>"""

        "list-styles", """<html><body style="margin:0;background:white;padding:20px">
            <h2 style="margin-top:0">Unordered List</h2>
            <ul>
                <li>First item</li>
                <li>Second item</li>
                <li>Third item with longer text</li>
            </ul>
            <h2>Ordered List</h2>
            <ol>
                <li>Step one</li>
                <li>Step two</li>
                <li>Step three</li>
            </ol>
        </body></html>"""

        "heading-sizes", """<html><body style="margin:0;background:white;padding:20px">
            <h1>Heading 1</h1>
            <h2>Heading 2</h2>
            <h3>Heading 3</h3>
            <h4>Heading 4</h4>
            <p>Regular paragraph text for comparison.</p>
            <small>Small text element</small>
        </body></html>"""

        "inline-elements", """<html><body style="margin:0;background:white;padding:20px">
            <p>This has <strong>bold</strong> and <em>italic</em> and
               <span style="color:red">colored</span> and
               <a href="#">linked</a> text inline.</p>
            <p>Another paragraph with <code style="background:#f0f0f0;padding:2px 4px">inline code</code> in it.</p>
        </body></html>"""

        "absolute-position", """<html><body style="margin:0;background:white">
            <div style="position:relative;width:400px;height:300px;background:#f0f0f0;margin:20px">
                <div style="position:absolute;top:10px;left:10px;width:100px;height:100px;background:red"></div>
                <div style="position:absolute;top:10px;right:10px;width:100px;height:100px;background:blue"></div>
                <div style="position:absolute;bottom:10px;left:50%;width:100px;height:100px;background:green;margin-left:-50px"></div>
            </div>
        </body></html>"""

        "border-radius", """<html><body style="margin:0;background:white;padding:20px">
            <div style="display:flex;gap:20px">
                <div style="width:100px;height:100px;background:red;border-radius:10px"></div>
                <div style="width:100px;height:100px;background:blue;border-radius:50%"></div>
                <div style="width:100px;height:100px;background:green;border-radius:20px 0"></div>
            </div>
        </body></html>"""

        "max-width", """<html><body style="margin:0;background:white">
            <div style="max-width:600px;margin:20px auto;padding:20px;background:#f8f8f8">
                <h1 style="margin-top:0">Centered Content</h1>
                <p>This container has max-width: 600px and is centered with auto margins.
                   It should not exceed 600px even on wide viewports.</p>
                <div style="display:flex;gap:10px">
                    <div style="flex:1;height:60px;background:#3498db"></div>
                    <div style="flex:1;height:60px;background:#e74c3c"></div>
                    <div style="flex:1;height:60px;background:#2ecc71"></div>
                </div>
            </div>
        </body></html>"""
    ]

    for (name, html) in layoutTests do
        printf "  %-40s " name
        try
            let fb = renderOnce html 1024 768
            let path = IO.Path.Combine(outDir, sprintf "layout-%s.png" name)
            writePng path fb
            printfn "OK"
            analyzeLayout fb name
        with ex ->
            printfn "FAIL: %s" ex.Message

    // =========================================================================
    // 3. Interaction tests (hover, scroll, click)
    // =========================================================================
    printfn ""
    printfn "--- Interaction Tests ---"

    // Hover test
    printf "  %-40s " "hover-button"
    try
        let html = """<html><head><style>
            body { margin:0; background:white; }
            .btn { width:200px; height:60px; background:#3498db; color:white;
                   display:flex; align-items:center; justify-content:center;
                   margin:20px; font-size:18px; }
            .btn:hover { background:#e74c3c; }
        </style></head><body>
            <div class="btn">Hover Me</div>
            <div class="btn">Button 2</div>
        </body></html>"""

        // Times must be multiples of 16 (SimWindow frame step)
        let events = [ (0, InputEvent.MouseMove(100.0, 50.0)); (160, InputEvent.MouseMove(100.0, 150.0)) ]
        let frames = renderWithInteraction html "" 400 300 events [0; 80; 160; 256]

        for (t, fb) in frames do
            let path = IO.Path.Combine(outDir, sprintf "interact-hover-t%d.png" t)
            writePng path fb

        // Check: at t=80, button 1 should be hovered (red)
        match frames |> List.tryFind (fun (t,_) -> t = 80) with
        | Some (_, fb80) ->
            let red = Color.rgba 231uy 76uy 60uy 255uy
            let redCount = countColor fb80 20 20 160 40 red 30
            printfn "OK (hover red pixels=%d, %d frames captured)" redCount frames.Length
        | None ->
            printfn "OK (%d frames captured: %A)" frames.Length (frames |> List.map fst)
    with ex ->
        printfn "FAIL: %s" ex.Message

    // Scroll test
    printf "  %-40s " "scroll-long-page"
    try
        let html = """<html><head><style>
            body { margin:0; background:white; }
            .section { height:200px; display:flex; align-items:center; justify-content:center; font-size:24px; }
        </style></head><body>
            <div class="section" style="background:#e74c3c;color:white">Section 1 (Red)</div>
            <div class="section" style="background:#3498db;color:white">Section 2 (Blue)</div>
            <div class="section" style="background:#2ecc71;color:white">Section 3 (Green)</div>
            <div class="section" style="background:#f39c12;color:white">Section 4 (Orange)</div>
            <div class="section" style="background:#9b59b6;color:white">Section 5 (Purple)</div>
        </body></html>"""

        // Times must be multiples of 16 (SimWindow frame step)
        let scrollEvents = [
            (0, InputEvent.MouseMove(200.0, 200.0))
            (96, InputEvent.MouseScroll(0.0, 5.0))
            (192, InputEvent.MouseScroll(0.0, 5.0))
            (288, InputEvent.MouseScroll(0.0, 5.0)) ]
        let frames = renderWithInteraction html "" 400 400 scrollEvents [0; 48; 112; 208; 304]

        for (t, fb) in frames do
            let path = IO.Path.Combine(outDir, sprintf "interact-scroll-t%d.png" t)
            writePng path fb
            analyzeLayout fb (sprintf "scroll-t%d" t)

        // At t=0 should see red section; after scrolling should see different sections
        let fb0 = frames |> List.find (fun (t,_) -> t = 0) |> snd
        let fbLast = frames |> List.last |> snd
        let cmp = compare fb0 fbLast
        printfn "OK (scroll changed %d/%d pixels, RMSE=%.1f)" cmp.DiffCount cmp.TotalPixels cmp.RMSE
    with ex ->
        printfn "FAIL: %s" ex.Message

    // =========================================================================
    // 4. External CSS test with test server
    // =========================================================================
    printfn ""
    printfn "--- External CSS + HTTP Tests ---"

    printf "  %-40s " "external-css-card-layout"
    try
        use server = new App.Sim.SimTests.TestHttpServer()
        server.AddRoute("/style.css", "text/css", """
            * { margin: 0; padding: 0; box-sizing: border-box; }
            body { font-family: sans-serif; background: #f5f5f5; padding: 20px; }
            .container { max-width: 800px; margin: 0 auto; }
            h1 { color: #333; margin-bottom: 20px; }
            .cards { display: flex; gap: 16px; flex-wrap: wrap; }
            .card { background: white; padding: 16px; width: 200px;
                    border: 1px solid #ddd; border-radius: 8px; }
            .card h3 { color: #2c3e50; margin-bottom: 8px; }
            .card p { color: #666; font-size: 14px; }
        """)
        server.Start()
        server.AddRoute("/", "text/html", sprintf """<html><head>
            <link rel="stylesheet" href="%s/style.css">
        </head><body>
            <div class="container">
                <h1>Card Layout</h1>
                <div class="cards">
                    <div class="card"><h3>Card 1</h3><p>Description of the first card item.</p></div>
                    <div class="card"><h3>Card 2</h3><p>Description of the second card item.</p></div>
                    <div class="card"><h3>Card 3</h3><p>Description of the third card item.</p></div>
                </div>
            </div>
        </body></html>""" server.BaseUrl)

        let (fb, _) = renderUrl (server.BaseUrl + "/") 1024 768
        let path = IO.Path.Combine(outDir, "http-card-layout.png")
        writePng path fb
        analyzeLayout fb "http-card-layout"
        printfn "OK"
    with ex ->
        printfn "FAIL: %s" ex.Message

    printf "  %-40s " "http-page-with-links"
    try
        use server = new App.Sim.SimTests.TestHttpServer()
        server.Start()
        server.AddRoute("/", "text/html", sprintf """<html><body style="margin:0;background:white;padding:20px">
            <h1>Navigation Test</h1>
            <p>Click a link:</p>
            <a href="%s/page2" style="color:blue;font-size:18px">Go to Page 2</a><br>
            <a href="%s/page3" style="color:green;font-size:18px">Go to Page 3</a>
        </body></html>""" server.BaseUrl server.BaseUrl)
        server.AddRoute("/page2", "text/html", """<html><body style="margin:0;background:#ffe0e0;padding:20px">
            <h1>Page 2</h1><p>You navigated here!</p></body></html>""")
        server.AddRoute("/page3", "text/html", """<html><body style="margin:0;background:#e0ffe0;padding:20px">
            <h1>Page 3</h1><p>Green page content.</p></body></html>""")

        // Render each page
        let (fb1, _) = renderUrl (server.BaseUrl + "/") 800 600
        let (fb2, _) = renderUrl (server.BaseUrl + "/page2") 800 600
        let (fb3, _) = renderUrl (server.BaseUrl + "/page3") 800 600
        writePng (IO.Path.Combine(outDir, "http-nav-page1.png")) fb1
        writePng (IO.Path.Combine(outDir, "http-nav-page2.png")) fb2
        writePng (IO.Path.Combine(outDir, "http-nav-page3.png")) fb3

        // page2 should have pink background, page3 green
        let pink = Color.rgba 255uy 224uy 224uy 255uy
        let green = Color.rgba 224uy 255uy 224uy 255uy
        let p2pink = countColor fb2 0 0 800 600 pink 20
        let p3green = countColor fb3 0 0 800 600 green 20
        printfn "OK (page2 pink=%d, page3 green=%d)" p2pink p3green
    with ex ->
        printfn "FAIL: %s" ex.Message

    printfn ""
    printfn "All PNG outputs saved to: %s" outDir
    printfn "=========================================="

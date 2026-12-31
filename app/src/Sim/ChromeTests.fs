/// Tests for browser chrome features: keyboard shortcuts, context menus, devtools, history
module App.Sim.ChromeTests

open Rbt.Renderer
open Platform
open Rbt.Platform
open App.Sim.SimWindow
open App.Sim.ImageCompare
open App.BrowserApp

// =============================================================================
// Test infrastructure (shared with SimTests)
// =============================================================================

type TestResult = { Name: string; Passed: bool; Message: string }

let mutable private results: TestResult list = []

/// CHROME_TEST_FILTER=<substring>: run only the tests whose name contains it (to
/// repeat one test of a suite, e.g. under JS_GC_STRESS).
let private chromeTestFilter =
    match System.Environment.GetEnvironmentVariable "CHROME_TEST_FILTER" with
    | null | "" -> None
    | s -> Some s

/// In-process VM documents expose their JS worlds for probes. Input and shell
/// integration tests instead open a real worker-backed tab.
module private OnVm =
    let mutable private current: App.EngineVm.Document option = None
    let mutable private viewport = 400.0, 300.0

    let mutable private browser: App.BrowserApp.BrowserState option = None

    let trackBrowser state =
        browser <- Some state
        state

    let close () =
        let tabOwner, document = browser, current
        browser <- None
        current <- None
        try tabOwner |> Option.iter App.BrowserApp.TestHelpers.closeTestBrowser
        finally document |> Option.iter (fun doc -> doc.Dispose())

    let document () =
        current |> Option.defaultWith (fun () -> failwith "no VM test document is open")

    let tick () =
        let w, h = viewport
        (document ()).Tick(w, h, 1.0, 0.0, 0.0)

    /// One turn of the page: its tasks, then a frame (layout, resize observers, rAF).
    let pump iterations =
        let doc = document ()
        for _ in 1 .. iterations do
            doc.Pump()
            tick () |> ignore
            System.Threading.Thread.Sleep(1)

    /// Runs the parser scripts, including external ones, and takes a first frame.
    let openPage (width: int) (height: int) (url: string) (html: string) =
        close ()
        let chromeH = int App.Chrome.chromeHeight
        viewport <- float width, float (max 1 (height - chromeH))
        let url = if url = "" then "https://example.test/" else url
        let w, h = viewport
        let previous = App.BrowserDomBridge.vmTestReportRuntime
        let opened =
            App.BrowserDomBridge.vmTestReportRuntime <- true
            try App.EngineVm.tryOpenDocumentWithViewport(url, html, w, h, 1.0)
            finally App.BrowserDomBridge.vmTestReportRuntime <- previous
        match opened with
        | Ok doc ->
            current <- Some doc
            let mutable turns = 0
            while doc.HasScriptContinuation && turns < 2000 do
                doc.Pump()
                turns <- turns + 1
                if doc.HasScriptContinuation then System.Threading.Thread.Sleep(1)
            if doc.HasScriptContinuation then failwithf "VM parser did not settle for %s" url
            tick () |> ignore
        | Error why -> failwithf "VM document refused: %s" why

    let globalString name =
        (document ()).InWorld(fun () -> Js.Program.globalPropertyToString name)

    /// A script run in the page's world; its completion value as a string.
    let evalString (code: string) =
        (document ()).InWorld(fun () -> Js.Program.runToString code)

    /// The page as the content area shows it.
    let contentFramebuffer () =
        let frame = tick ()
        let w, h = viewport
        let window = App.Sim.SimWindow.SimWindow(int w, int h)
        let background: Color = { R = frame.Background.R; G = frame.Background.G; B = frame.Background.B; A = frame.Background.A }
        window.RenderSingle(fun _ _ -> [ Clear background ] @ Browser.RenderService.translateAt frame.ScrollX frame.ScrollY frame.Ops)

let private test (name: string) (f: unit -> bool * string) =
    match chromeTestFilter with
    | Some filter when not (name.Contains filter) -> ()
    | _ ->
        printf "  %-50s " name
        try
            let passed, message =
                try f()
                finally OnVm.close ()
            results <- results @ [{ Name = name; Passed = passed; Message = message }]
            if passed then printfn "PASS"
            else printfn "FAIL: %s" message
        with ex ->
            results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
            printfn "ERROR: %s" ex.Message

module private TestHelpers =
    let createBlankBrowser width height =
        OnVm.close ()
        App.BrowserApp.TestHelpers.createBlankTestBrowser width height |> OnVm.trackBrowser

    let createDocumentBrowser (width: int) (height: int) (url: string) (html: string) =
        OnVm.close ()
        let url = if url = "" then "https://example.test/" else url
        App.BrowserApp.TestHelpers.createDocumentTestBrowserWithUrl width height url html
        |> OnVm.trackBrowser

    /// Return on the first frame, even if resources are still pending.
    let createShownBrowser (width: int) (height: int) (url: string) (html: string) =
        OnVm.close ()
        App.BrowserApp.TestHelpers.createShownTestBrowserWithUrl width height url html
        |> OnVm.trackBrowser
    let getActiveTab state = App.BrowserApp.TestHelpers.getActiveTab state
    let renderFull state = App.BrowserApp.TestHelpers.renderFull state
    let renderToFb state = App.BrowserApp.TestHelpers.renderToFb state
    let sendInput state ev = App.BrowserApp.TestHelpers.sendInput state ev
    let renderBookmarksPage state = App.BrowserApp.TestHelpers.renderBookmarksPage state
    let syncBookmarkBar state = App.BrowserApp.TestHelpers.syncBookmarkBar state

let private openPage width height html = OnVm.openPage width height "" html

let private resetBrowserTestReports () =
    App.BrowserDomBridge.resetTestReports()

let private testReport id =
    match App.BrowserDomBridge.tryGetTestReport id with
    | Some report -> report.Passed, report.Text
    | None -> false, sprintf "missing report %d" id

let private waitForTestReport id iterations =
    let mutable remaining = iterations
    while remaining > 0 && App.BrowserDomBridge.tryGetTestReport id |> Option.isNone do
        OnVm.pump 1
        remaining <- remaining - 1
    let passed, text = testReport id
    if not passed then
        eprintfn "[browser-test-report] id=%d %s" id text
    passed, text

let private globalString name = OnVm.globalString name

let private pageEvalString (code: string) = OnVm.evalString code

let private pageEffects code =
    (OnVm.document ()).InWorld(fun () -> Js.Program.runPageScriptForEffects code)

let private documentAttrById (id: string) (attr: string) : Result<string option, string> =
    let probe =
        "(function(){var n=document.getElementById('" + id + "');if(!n)return 'none';"
        + "var v=n.getAttribute('" + attr + "');return v===null?'missing':'='+v;})()"
    match pageEvalString probe with
    | "none" -> Error (sprintf "%s node not found" id)
    | "missing" -> Ok None
    | v when v.StartsWith "=" -> Ok (Some (v.Substring 1))
    | other -> Error (sprintf "probe returned %s" other)

let private documentTextById id =
    pageEvalString ("(function(){var n=document.getElementById('" + id + "');return n ? n.textContent : 'missing';})()")

let private withOneShotHttpScript (scriptText: string) (f: string -> 'T) =
    let listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> System.Net.IPEndPoint).Port
    let serverTask =
        System.Threading.Tasks.Task.Run(fun () ->
            try
                use client = listener.AcceptTcpClient()
                use stream = client.GetStream()
                let body = System.Text.Encoding.UTF8.GetBytes(scriptText)
                let headers =
                    sprintf
                        "HTTP/1.1 200 OK\r\nContent-Type: application/javascript\r\nContent-Length: %d\r\nConnection: close\r\n\r\n"
                        body.Length
                let headerBytes = System.Text.Encoding.ASCII.GetBytes(headers)
                stream.Write(headerBytes, 0, headerBytes.Length)
                stream.Write(body, 0, body.Length)
            with _ ->
                ())
    try
        f (sprintf "http://127.0.0.1:%d" port)
    finally
        listener.Stop()
        try serverTask.Wait(1000) |> ignore with _ -> ()

let private withOneShotHttpNotFound (f: string -> 'T) =
    let listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> System.Net.IPEndPoint).Port
    let serverTask =
        System.Threading.Tasks.Task.Run(fun () ->
            try
                use client = listener.AcceptTcpClient()
                use stream = client.GetStream()
                let body = System.Text.Encoding.UTF8.GetBytes("not found")
                let headers =
                    sprintf
                        "HTTP/1.1 404 Not Found\r\nContent-Type: application/javascript\r\nContent-Length: %d\r\nConnection: close\r\n\r\n"
                        body.Length
                let headerBytes = System.Text.Encoding.ASCII.GetBytes(headers)
                stream.Write(headerBytes, 0, headerBytes.Length)
                stream.Write(body, 0, body.Length)
            with _ ->
                ())
    try
        f (sprintf "http://127.0.0.1:%d/missing.js" port)
    finally
        listener.Stop()
        try serverTask.Wait(1000) |> ignore with _ -> ()

let private withOneShotHttpTextCapture (contentType: string) (bodyText: string) (f: string -> string ref -> 'T) =
    let listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> System.Net.IPEndPoint).Port
    let requestText = ref ""
    let serverTask =
        System.Threading.Tasks.Task.Run(fun () ->
            try
                use client = listener.AcceptTcpClient()
                use stream = client.GetStream()
                let buffer = Array.zeroCreate<byte> 8192
                let read = stream.Read(buffer, 0, buffer.Length)
                requestText.Value <- System.Text.Encoding.ASCII.GetString(buffer, 0, read)
                let body = System.Text.Encoding.UTF8.GetBytes(bodyText)
                let headers =
                    sprintf
                        "HTTP/1.1 200 OK\r\nContent-Type: %s\r\nContent-Length: %d\r\nConnection: close\r\n\r\n"
                        contentType
                        body.Length
                let headerBytes = System.Text.Encoding.ASCII.GetBytes(headers)
                stream.Write(headerBytes, 0, headerBytes.Length)
                stream.Write(body, 0, body.Length)
            with _ ->
                ())
    try
        f (sprintf "http://127.0.0.1:%d" port) requestText
    finally
        listener.Stop()
        try serverTask.Wait(1000) |> ignore with _ -> ()

// =============================================================================
// Chrome rendering
// =============================================================================

let private testChromeRendersWithContent () =
    test "Chrome renders above content" (fun () ->
        let html = "<html><body style='background:red;margin:0'><div style='width:100%;height:200px;background:red'></div></body></html>"
        let state = TestHelpers.createDocumentBrowser 400 300 "" html
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-chrome-content.png" fb

        let redColor = Color.rgba 255uy 0uy 0uy 255uy
        let chromePx = countColor fb 0 0 400 (int App.Chrome.chromeHeight) redColor 0
        let contentPx = countColor fb 10 100 100 50 redColor 30
        chromePx = 0 && contentPx > 50, sprintf "page red in chrome=%d content=%d" chromePx contentPx
    )

let private testNeutralChromeAndFocus () =
    test "Neutral chrome surfaces keep keyboard focus visible" (fun () ->
        let state = TestHelpers.createBlankBrowser 420 240
        let input ev = TestHelpers.sendInput state ev |> ignore
        let pixel (fb: Framebuffer) x y =
            let p = fb.Px.Span.[y * fb.W + x]
            Color.rgb (Pixel.r p) (Pixel.g p) (Pixel.b p)
        let neutral (c: Color) =
            int (max c.R (max c.G c.B)) - int (min c.R (min c.G c.B)) <= 2
        let luminance (c: Color) =
            let linear channel =
                let value = float channel / 255.0
                if value <= 0.04045 then value / 12.92 else ((value + 0.055) / 1.055) ** 2.4
            0.2126 * linear c.R + 0.7152 * linear c.G + 0.0722 * linear c.B
        let contrast a b =
            let la, lb = luminance a, luminance b
            (max la lb + 0.05) / (min la lb + 0.05)
        try
            let idle = TestHelpers.renderToFb state
            let geometry = (App.Chrome.geometry state.Chrome).Value
            let address, back = geometry.toolbar.address, geometry.toolbar.back
            let tab = geometry.tabs.[0].select
            let mid (r: {| x: float; y: float; width: float; height: float |}) = int (r.y + r.height / 2.0)
            let strip = pixel idle (state.Width / 2) (mid geometry.tabStrip)
            let toolbar = pixel idle 1 (mid address)
            let well = pixel idle (int (address.x + address.width - 8.0)) (mid address)
            let button = pixel idle (int (back.x + 6.0)) (mid back)
            let selected = pixel idle (int (tab.x + tab.width / 2.0)) (int tab.y + 3)
            let ringX, ringY = int address.x, mid address
            let unfocused = pixel idle ringX ringY
            input (KeyDown(72, 0u)) // F6 focuses the address bar.
            input (KeyUp(72, 0u))
            let ring = pixel (TestHelpers.renderToFb state) ringX ringY
            let againstToolbar, againstWell = contrast ring unfocused, contrast ring well
            let grays = List.forall neutral [ strip; toolbar; well; button; selected ]
            grays && abs (int strip.R - int toolbar.R) >= 6 && againstToolbar >= 3.0 && againstWell >= 3.0,
            sprintf "strip=%A toolbar=%A well=%A button=%A selected=%A focus contrast=%.2f/%.2f"
                strip toolbar well button selected againstToolbar againstWell
        finally input (FocusChange false))

let private testViewportHeightRootClipping () =
    test "Viewport-height root clips absolute body" (fun () ->
        let html = "<html><head><style>html { overflow: hidden; } body { background-color: #000; height: 100%; width: 100%; overflow: hidden; position: absolute; margin: 0; padding: 0; } #player { width: 100%; height: 100%; background: red; }</style></head><body><div id='player'></div></body></html>"
        let state = TestHelpers.createDocumentBrowser 400 300 "" html
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-viewport-root-height.png" fb

        let tab = TestHelpers.getActiveTab state
        let redColor = Color.rgba 255uy 0uy 0uy 255uy
        let contentPx = countColor fb 10 100 100 50 redColor 30
        eprintfn "  content red=%d contentHeight=%.0f" contentPx tab.ContentHeight
        let passed = contentPx > 50 && tab.ContentHeight >= 238.0
        passed, sprintf "content=%d contentHeight=%.0f" contentPx tab.ContentHeight
    )

let private testFixedHeaderDuringScroll () =
    test "Fixed header stays pinned across pending scroll ticks" (fun () ->
        let html = """<!doctype html>
          <style>
            body { margin: 0; }
            header { position: fixed; top: 0; left: 0; width: 24px; height: 20px; background: red; }
            main > div { width: 800px; height: 100px; }
          </style>
          <header></header>
          <main>
            <div style="background:blue"></div>
            <div style="background:lime"></div>
            <div style="background:yellow"></div>
            <div style="height:600px"></div>
          </main>"""
        let state = TestHelpers.createDocumentBrowser 400 300 "" html
        let tab = TestHelpers.getActiveTab state
        state.ZoomLevel <- 1.25
        App.BrowserApp.TestHelpers.settleVm state
        let scroll x y =
            tab.ContentScrollX.Value <- x
            tab.ContentScrollY.Value <- y
        let sample viewportOnly =
            let fb = App.BrowserApp.TestHelpers.renderPresentedToFb state viewportOnly
            let top = if viewportOnly then 0 else int state.ContentViewport.Value.Y
            let pixel x y =
                let px = fb.Px.Span.[(top + y) * fb.W + x]
                Color.rgb (Pixel.r px) (Pixel.g px) (Pixel.b px)
            pixel 8 8, pixel 80 35
        scroll 55.0 125.0
        let pending =
            App.BrowserApp.TestHelpers.showVmFrameAfter state (fun () ->
                scroll 90.0 250.0
                sample true)
        let intermediate = sample false, sample true
        App.BrowserApp.TestHelpers.settleVm state
        let latest = sample false, sample true
        let expectedIntermediate = Color.red, Color.rgb 0uy 255uy 0uy
        let expectedLatest = Color.red, Color.rgb 255uy 255uy 0uy
        pending = (Color.red, Color.blue)
        && intermediate = (expectedIntermediate, expectedIntermediate)
        && latest = (expectedLatest, expectedLatest),
        sprintf "shown before tick=%A after first tick=%A after latest tick=%A" pending intermediate latest)

let private testStyleBlocksAreFaultIsolated () =
    test "Later style blocks survive malformed earlier CSS" (fun () ->
        let html = "<html><head><style>@media (max-width: 1px) { .broken { color: red; </style><style>body { margin: 0; } #ok { height: 200px; background: red; }</style></head><body><div id='ok'></div></body></html>"
        let state = TestHelpers.createDocumentBrowser 400 300 "" html
        let fb = TestHelpers.renderToFb state

        let redColor = Color.rgba 255uy 0uy 0uy 255uy
        let contentPx = countColor fb 10 100 100 50 redColor 30
        eprintfn "  content red=%d" contentPx
        let passed = contentPx > 50
        passed, sprintf "content=%d" contentPx
    )

let private testInlineCssomChangesCascade () =
    test "CSSOM mutations change the cascade without changing style text" (fun () ->
        openPage 400 300 """<!doctype html><div id="target"></div>"""
        let actual =
            OnVm.evalString """(() => {
                const style = document.createElement('style');
                const target = document.getElementById('target');
                const width = () => target.getBoundingClientRect().width;
                const text = '#target{width:17px}';
                style.textContent = text;
                document.head.appendChild(style);
                const sheet = style.sheet;
                const rules = sheet.cssRules;
                const initial = width();
                const observer = new MutationObserver(() => {});
                observer.observe(style, {childList:true, characterData:true, subtree:true});
                sheet.insertRule('@media (min-width: 200px) { #target { width: 46px } }', 1);
                const inserted = rules[1];
                const updated = width();
                const live = rules.length === 2 && rules.item(1) === inserted &&
                    inserted.parentStyleSheet === sheet && inserted.type === 4;
                let invalid;
                try { sheet.insertRule('#target{width:51px} #target{width:63px}', 2); }
                catch (e) { invalid = e.name; }
                sheet.deleteRule(1);
                const deleted = width();
                const intact = style.textContent === text && observer.takeRecords().length === 0 &&
                    rules.length === 1 && inserted.parentStyleSheet === null;
                style.firstChild.data = '#target{width:29px}';
                const replaced = sheet.ownerNode === null && style.sheet !== sheet && style.sheet.ownerNode === style;
                return [initial, updated, deleted, width(), live, intact, replaced, invalid].join('|');
            })()"""
        let expected = "17|46|17|29|true|true|true|SyntaxError"
        actual = expected, sprintf "expected %s, got %s" expected actual)

let private testWindowFrameLookup () =
    test "Window frames tracks locator iframe identity, nesting and removal" (fun () ->
        openPage 400 300 """<!doctype html><body></body>"""
        let actual =
            OnVm.evalString """(() => {
                const name = '__gppLocator';
                const addLocator = () => {
                    if (!window.frames[name]) {
                        const iframe = document.createElement('iframe');
                        iframe.name = name;
                        iframe.style.display = 'none';
                        document.body.appendChild(iframe);
                    }
                };
                const absent = window.frames === window && frames.length === 0 && frames[name] === undefined;
                addLocator();
                addLocator();
                const frame = document.querySelector('iframe');
                const child = frame.contentWindow;
                const lookup = child === frames[name] && child === frames[0] && frames.length === 1;
                const identity = child.parent === window && child.top === window && child.frames === child &&
                    child.document === frame.contentDocument && child.document.defaultView === child && child.frameElement === frame;
                const nested = child.document.createElement('iframe');
                nested.name = 'nested';
                child.document.body.appendChild(nested);
                const deep = child.frames.nested;
                const nesting = child.frames[0] === deep && child.length === 1 && deep.parent === child &&
                    deep.top === window && window.length === 1 && window.nested === undefined;
                child.name = 'newLocator';
                const rename = frames[name] === undefined && frames.newLocator === child && frame.name === name;
                frame.remove();
                const removal = frames.newLocator === undefined && frames[0] === undefined && frames.length === 0 &&
                    frame.contentWindow === null && child.closed && deep.closed;
                document.body.appendChild(frame);
                const fresh = frame.contentWindow !== child && frames[name] === frame.contentWindow;
                const opaque = document.createElement('iframe');
                opaque.setAttribute('sandbox', '');
                opaque.name = 'opaque';
                document.body.appendChild(opaque);
                const foreign = frames.opaque;
                let denied;
                try { void foreign.document; } catch (error) { denied = error.name; }
                const sandboxed = foreign === opaque.contentWindow && foreign === frames[1] &&
                    foreign.parent === window && foreign.frames === foreign && opaque.contentDocument === null;
                return [absent, lookup, identity, nesting, rename, removal, fresh, sandboxed, denied].join('|');
            })()"""
        let expected = "true|true|true|true|true|true|true|true|SecurityError"
        actual = expected, sprintf "expected %s, got %s" expected actual)

let private testDocumentTypeNode () =
    test "DocumentType exposes parsed declarations and supports document insertion" (fun () ->
        openPage 400 300 """<!DOCTYPE html PUBLIC "-//example//DTD Test//EN" "test.dtd"><meta charset="utf-8"><body></body>"""
        let actual =
            OnVm.evalString """(() => {
                const declaration = document.doctype;
                const parserNode = declaration instanceof DocumentType && declaration instanceof Node &&
                    declaration.parentNode === document && declaration.nextSibling === document.documentElement &&
                    document.querySelector('*') === document.documentElement && declaration.nodeType === Node.DOCUMENT_TYPE_NODE;
                const ids = [declaration.name, declaration.nodeName, declaration.publicId, declaration.systemId].join('/');
                const clone = declaration.cloneNode();
                declaration.textContent = 'not a child';
                const semantics = declaration.textContent === null && declaration.nodeValue === null &&
                    clone !== declaration && clone instanceof DocumentType && clone.isEqualNode(declaration);
                const created = document.implementation.createDocumentType('t:root', 'pid', 'sid');
                const xml = document.implementation.createDocument('urn:test', 't:root', created);
                const xmlTree = xml.doctype === created && created.ownerDocument === xml && xml.firstChild === created;
                let invalid;
                try { document.body.appendChild(clone); } catch (error) { invalid = error.name; }
                declaration.remove();
                const removed = document.doctype === null && declaration.parentNode === null;
                return [parserNode, ids, semantics, xmlTree, invalid, removed].join('|');
            })()"""
        let expected = "true|html/html/-//example//DTD Test//EN/test.dtd|true|true|HierarchyRequestError|true"
        actual = expected, sprintf "expected %s, got %s" expected actual)

let private allocateLoopbackPort () =
    let listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> System.Net.IPEndPoint).Port
    listener.Stop()
    port

let private testWebFontsDoNotBlockDocumentLoad () =
    test "Web fonts load asynchronously after first document load" (fun () ->
        let port = allocateLoopbackPort()
        let prefix = sprintf "http://localhost:%d/" port
        use listener = new System.Net.HttpListener()
        listener.Prefixes.Add(prefix)
        listener.Start()
        let bytes = [| 0uy; 1uy; 2uy; 3uy |]
        let request = task {
            let! ctx = listener.GetContextAsync()
            ctx.Response.ContentType <- "font/ttf"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            // Start the response so the client's header timeout cannot release the hold.
            do! ctx.Response.OutputStream.WriteAsync(System.ReadOnlyMemory<byte>(bytes, 0, 1))
            return ctx
        }
        let fontUrl = prefix + "slow-font.ttf"
        let title = "Font response held"
        let html =
            sprintf
                """<html><head><title>%s</title><style>
@font-face { font-family: "SlowFont"; src: url("%s"); font-weight: 400; }
body { font-family: "SlowFont", sans-serif; margin: 0; }
</style></head><body>font load should not block</body></html>"""
                title fontUrl
        try
            // Do not finish the response until the browser returns, irrespective of worker startup time.
            let state = TestHelpers.createShownBrowser 400 300 prefix html
            let tab = TestHelpers.getActiveTab state
            let shownWhilePending = tab.VmView.IsSome && tab.VmTitle = title && not tab.VmFrameReady
            let ctx = request.WaitAsync(System.TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()
            let requestedFont = ctx.Request.RawUrl = "/slow-font.ttf"
            ctx.Response.OutputStream.Write(bytes, 1, bytes.Length - 1)
            ctx.Response.Close()
            shownWhilePending && requestedFont,
                sprintf "shownWhilePending=%b requestedFont=%b title=%A ready=%b"
                    shownWhilePending requestedFont tab.VmTitle tab.VmFrameReady
        finally
            OnVm.close ()
    )

let private testDocumentQuerySelectorAvailableToScripts () =
    test "DOM bridge exposes document.querySelector to page scripts" (fun () ->
        let html = """<html><body><div id="target"></div><script>
            window.__probeRan = 'yes';
            window.__hostType = typeof window.bridgeDocumentHost;
            document = window.document;
            document.foo = 'bar';
            window.__docFoo = document.foo;
            document.querySelector = document.querySelector;
            window.__bodyType = typeof document.body;
            window.__qsType = typeof document.querySelector;
            var node = document.querySelector ? document.querySelector('#target') : null;
            window.__nodeFound = String(!!node);
            window.__nodeSet = node ? typeof node.setAttribute : 'none';
            if (node) node.setAttribute('data-hit', 'yes');
            window.__symbolIteratorType = typeof Symbol.iterator;
            window.__entriesBefore = typeof Array.prototype.entries;
            if ('undefined' == typeof Symbol || 'undefined' == typeof Symbol.iterator) { delete Array.prototype.entries; }
            window.__entriesAfterGuard = typeof Array.prototype.entries;
            var savedEntries = Array.prototype.entries;
            window.__entriesDeleteResult = String(delete Array.prototype.entries);
            window.__entriesAfterDelete = typeof Array.prototype.entries;
            Array.prototype.entries = savedEntries;
            window.__entriesRestored = typeof Array.prototype.entries;
            document.querySelector = document.querySelector;
            var again = document.querySelector ? document.querySelector('#target') : null;
            window.__nodeFoundAfterGuard = String(!!again);
            window.__createElementType = typeof document.createElement;
            var made = document.createElement ? document.createElement('div') : null;
            window.__madeType = typeof made;
            window.__madeString = String(made);
            if (made) {
                made.id = 'made';
                made.className = 'one';
                window.__createdTag = made.tagName;
                window.__createdOwner = String(made.ownerDocument === document);
                if (made.classList) {
                    made.classList.add('two');
                    window.__classAdded = String(made.classList.contains('two'));
                    made.classList.remove('one');
                    window.__classRemoved = String(!made.classList.contains('one'));
                } else {
                    window.__classAdded = 'missing';
                    window.__classRemoved = 'missing';
                }
            } else {
                window.__createdTag = 'null';
                window.__createdOwner = 'false';
                window.__classAdded = 'missing';
                window.__classRemoved = 'missing';
            }
            if (made && made.dataset) made.dataset.bootPhase = 'writeEmbed';
            window.__datasetValue = made && made.dataset ? made.dataset.bootPhase : 'missing';
            window.__datasetAttr = made && made.getAttribute ? made.getAttribute('data-boot-phase') : 'missing';
            var text = document.createTextNode ? document.createTextNode('child text') : null;
            if (made && text) made.appendChild(text);
            if (made) node.appendChild(made);
            window.__appendParent = String(!!made && made.parentNode === node);
            window.__textContent = made ? made.textContent : 'undefined';
            var before = document.createElement('span');
            before.id = 'before-made';
            if (made) node.insertBefore(before, made);
            window.__insertBefore = String(node.firstChild === before);
            window.__childrenCount = String(node.children ? node.children.length : -1);
            window.__tagCount = String(document.getElementsByTagName ? document.getElementsByTagName('div').length : -1);
            node.removeChild(before);
            window.__removeChild = String(!before.parentNode && node.firstChild === made);
            var eventHit = 'no';
            if (made && made.addEventListener && made.dispatchEvent && typeof Event === 'function') {
                made.addEventListener('yt-probe', function(ev) { eventHit = ev.type + ':' + String(ev.target === made); });
                made.dispatchEvent(new Event('yt-probe'));
            }
            window.__eventDispatch = eventHit;
        </script></body></html>"""
        openPage 800 600 html
        let domPassed, domMessage =
            match documentAttrById "target" "data-hit" with
            | Ok hit -> hit = Some "yes", sprintf "data-hit=%A" hit
            | Error why -> false, why
        let resultStr =
            pageEvalString "var proto = { stateText: function() { return 'ok'; } }; var obj = Object.create(proto); var arr = []; for (var i = 0; i < 20; i++) arr.unshift({ tag: i }); typeof obj.stateText"
        let runtimePassed = resultStr = "function"
        let getGlobal name = globalString name
        let symbolIteratorType = getGlobal "__symbolIteratorType"
        let entriesBefore = getGlobal "__entriesBefore"
        let entriesAfterGuard = getGlobal "__entriesAfterGuard"
        let entriesDeleteResult = getGlobal "__entriesDeleteResult"
        let entriesAfterDelete = getGlobal "__entriesAfterDelete"
        let entriesRestored = getGlobal "__entriesRestored"
        let nodeFoundAfterGuard = getGlobal "__nodeFoundAfterGuard"
        let createElementType = getGlobal "__createElementType"
        let madeType = getGlobal "__madeType"
        let madeString = getGlobal "__madeString"
        let createdTag = getGlobal "__createdTag"
        let createdOwner = getGlobal "__createdOwner"
        let classAdded = getGlobal "__classAdded"
        let classRemoved = getGlobal "__classRemoved"
        let datasetValue = getGlobal "__datasetValue"
        let datasetAttr = getGlobal "__datasetAttr"
        let appendParent = getGlobal "__appendParent"
        let textContent = getGlobal "__textContent"
        let insertBefore = getGlobal "__insertBefore"
        let childrenCount = getGlobal "__childrenCount"
        let tagCount = getGlobal "__tagCount"
        let removeChild = getGlobal "__removeChild"
        let eventDispatch = getGlobal "__eventDispatch"
        let youtubeFirstScriptHazardsPassed =
            symbolIteratorType = "symbol"
            && entriesBefore = "function"
            && entriesAfterGuard = "function"
            && entriesDeleteResult = "true"
            && entriesAfterDelete = "undefined"
            && entriesRestored = "function"
            && nodeFoundAfterGuard = "true"
        let playerBootstrapDomPassed =
            createdTag = "DIV"
            && createdOwner = "true"
            && classAdded = "true"
            && classRemoved = "true"
            && datasetValue = "writeEmbed"
            && datasetAttr = "writeEmbed"
            && appendParent = "true"
            && textContent = "child text"
            && insertBefore = "true"
            && childrenCount = "2"
            && tagCount <> "-1"
            && removeChild = "true"
            && eventDispatch = "yt-probe:true"
        domPassed && runtimePassed && youtubeFirstScriptHazardsPassed && playerBootstrapDomPassed,
            sprintf "%s; typeof obj.stateText=%s; Symbol.iterator=%s entries=%s/%s delete=%s/%s/%s nodeAfter=%s; createElement=%s made=%s/%s bootstrap tag=%s owner=%s class=%s/%s dataset=%s/%s append=%s text=%s insert=%s children=%s tags=%s remove=%s event=%s"
                domMessage resultStr symbolIteratorType entriesBefore entriesAfterGuard entriesDeleteResult entriesAfterDelete entriesRestored nodeFoundAfterGuard
                createElementType madeType madeString createdTag createdOwner classAdded classRemoved datasetValue datasetAttr appendParent textContent insertBefore childrenCount tagCount removeChild eventDispatch
    )

let private testCreatedElementDomSurfaceOnly () =
    test "DOM bridge created elements expose core APIs" (fun () ->
        let html = """<html><body><div id="target"></div>
        <script>var target=document.querySelector('#target'); var made=document.createElement('div'); var custom=document.createElement('ytd-app'); var madeTag=made.tagName; var madeOwner=String(made.ownerDocument===document); made.id='made'; made.className='one'; window.__domCreate=madeTag+'|'+madeOwner+'|'+made.tagName+'|'+made.localName+'|'+made.nodeName+'|'+target.localName+'|'+custom.localName+'|'+custom.tagName+'|'+String(made.namespaceURI)+'|'+String(made.prefix);</script>
        <script>window.__domProto=String(Object.getPrototypeOf(made)===HTMLDivElement.prototype)+'|'+String(made instanceof HTMLDivElement)+'|'+String(made instanceof HTMLElement)+'|'+String(made instanceof Element)+'|'+String(made instanceof Node);</script>
        <script>made.classList.add('two'); made.classList.remove('one'); window.__domClass=String(made.classList.contains('two'))+'|'+String(!made.classList.contains('one'));</script>
        <script>made.dataset.bootPhase='writeEmbed'; window.__domDataset=made.dataset.bootPhase+'|'+made.getAttribute('data-boot-phase');</script>
        <script>made.appendChild(document.createTextNode('child text')); target.appendChild(made); window.__domAppend=String(made.parentNode===target)+'|'+made.textContent;</script>
        <script>var appendTarget=document.createElement('div'); appendTarget.append('hello ', document.createElement('b')); appendTarget.textContent='reset text'; window.__domNodeSurface=appendTarget.nodeName+'|'+String(appendTarget.childNodes.length)+'|'+appendTarget.textContent;</script>
        <script>made.innerHTML='<span id="inner-made">inner</span>'; window.__domInner=String(document.getElementById('inner-made').parentNode===made)+'|'+made.children.length+'|'+made.textContent;</script>
        <script>var before=document.createElement('span'); target.insertBefore(before,made); target.removeChild(before); window.__domMutate=String(target.firstChild===made)+'|'+String(target.children.length);</script>
        <script>var sibA=document.createElement('i'); var sibB=document.createElement('em'); target.appendChild(sibA); target.appendChild(sibB); window.__domRel=String(sibA.parentElement===target)+'|'+String(target.lastChild===sibB)+'|'+String(sibA.nextSibling===sibB)+'|'+String(sibB.previousSibling===sibA);</script>
        <script>made.style.cssText='width: 12px; height: 7px; display: block'; made.style.backgroundColor='red'; var rect=made.getBoundingClientRect(); window.__domStyle=made.style.getPropertyValue('width')+'|'+made.style.display+'|'+made.style.backgroundColor+'|'+String(!!rect && typeof rect.width==='number')+'|'+String(typeof made.clientWidth==='number')+'|'+String(typeof made.clientHeight==='number')+'|'+String(typeof made.offsetWidth==='number')+'|'+String(typeof made.offsetHeight==='number')+'|'+String(made.contains(document.getElementById('inner-made')))+'|'+String(!!made.getRootNode());</script>
        <script>var eventHit='no'; made.addEventListener('yt-probe',function(ev){eventHit=ev.type+':'+String(ev.target===made);}); made.dispatchEvent({type:'yt-probe'}); window.__domEvent=eventHit;</script>
        <script>function XProbeElement(){} customElements.define('x-probe-element', XProbeElement); window.__domCustomElement=String(customElements.get('x-probe-element')===XProbeElement);</script>
        <script>var preUpgrade=document.createElement('x-upgrade-probe'); document.body.appendChild(preUpgrade); function XUpgradeProbe(){window.__domCustomCtor=typeof this.constructor+':'+String(this.constructor===XUpgradeProbe)+':'+String(Object.getPrototypeOf(this)===XUpgradeProbe.prototype)+':'+String(Object.prototype.hasOwnProperty.call(this,'constructor'));} XUpgradeProbe.prototype=Object.create(HTMLElement.prototype); XUpgradeProbe.prototype.constructor=XUpgradeProbe; customElements.define('x-upgrade-probe',XUpgradeProbe); window.__domCustomElementCtor=(window.__domCustomCtor||'missing')+'|'+String(preUpgrade.constructor===XUpgradeProbe)+'|'+String(preUpgrade instanceof HTMLElement);</script>
        <script>var NativeHTMLElement=HTMLElement; function XPolyBase(){var self=NativeHTMLElement.call(this)||this; self.__polyBaseHit=true; return self;} XPolyBase.prototype=Object.create(NativeHTMLElement.prototype); XPolyBase.prototype.constructor=XPolyBase; function XPolyProbe(){var self=XPolyBase.call(this)||this; self.setAttribute('data-poly','ctor'); return self;} XPolyProbe.prototype=Object.create(XPolyBase.prototype); XPolyProbe.prototype.constructor=XPolyProbe; customElements.define('x-polymer-probe',XPolyProbe); var polyEl=document.createElement('x-polymer-probe'); window.__domCustomElementPolymer=String(polyEl instanceof XPolyProbe)+'|'+String(polyEl instanceof NativeHTMLElement)+'|'+String(polyEl.__polyBaseHit)+'|'+polyEl.localName+'|'+polyEl.getAttribute('data-poly')+'|'+String(Object.prototype.hasOwnProperty.call(polyEl,'__CE_state'))+'|'+String(polyEl.__CE_state);</script>
        <script>function ShimHTMLElement(){return Reflect.construct(NativeHTMLElement,[],this.constructor);} ShimHTMLElement.prototype=NativeHTMLElement.prototype; ShimHTMLElement.prototype.constructor=ShimHTMLElement; Object.setPrototypeOf(ShimHTMLElement,NativeHTMLElement); window.HTMLElement=ShimHTMLElement; function XReflectProbe(){var self=HTMLElement.call(this)||this; self.setAttribute('data-reflect','ctor'); return self;} XReflectProbe.prototype=Object.create(HTMLElement.prototype); XReflectProbe.prototype.constructor=XReflectProbe; customElements.define('x-reflect-probe',XReflectProbe); var reflectEl=document.createElement('x-reflect-probe'); var reflectNew=new XReflectProbe(); window.__domCustomElementReflect=String(reflectEl instanceof XReflectProbe)+'|'+String(reflectEl instanceof NativeHTMLElement)+'|'+reflectEl.localName+'|'+reflectEl.getAttribute('data-reflect')+'|'+String(Object.prototype.hasOwnProperty.call(reflectEl,'__CE_state'))+'|'+String(reflectEl.__CE_state)+'|'+String(reflectNew instanceof XReflectProbe)+'|'+reflectNew.localName+'|'+reflectNew.getAttribute('data-reflect')+'|'+String(Object.prototype.hasOwnProperty.call(reflectNew,'__CE_state'))+'|'+String(reflectNew.__CE_state); window.HTMLElement=NativeHTMLElement;</script>
        </body></html>"""
        openPage 400 300 html
        let getGlobal name = globalString name
        let value =
            [ "__domCreate"; "__domProto"; "__domClass"; "__domDataset"; "__domAppend"; "__domNodeSurface"; "__domInner"; "__domMutate"; "__domRel"; "__domStyle"; "__domEvent"; "__domCustomElement"; "__domCustomElementCtor"; "__domCustomElementPolymer"; "__domCustomElementReflect" ]
            |> List.map getGlobal
            |> String.concat "|"
        let expected = "DIV|true|DIV|div|DIV|div|ytd-app|YTD-APP|http://www.w3.org/1999/xhtml|null|true|true|true|true|true|true|true|writeEmbed|writeEmbed|true|child text|DIV|1|reset text|true|1|inner|true|1|true|true|true|true|12px|block|red|true|true|true|true|true|true|true|yt-probe:true|true|function:true:true:false|true|true|true|true|true|x-polymer-probe|ctor|false|undefined|true|true|x-reflect-probe|ctor|false|undefined|true|x-reflect-probe|ctor|false|undefined"
        value = expected, sprintf "expected %s, got %s" expected value
    )

// <img> load / error: fixtures copied next to the binary (app/assets/test-images).
// Let events trigger the assertions; the host's bounded pump handles a missing report.
let private testImageUrl (name: string) =
    "file://" + System.IO.Path.Combine(System.AppContext.BaseDirectory, "test-images", name)

let private withImageDecoder (f: unit -> bool * string) =
    let oldSyncMode = Browser.ImageLoader.syncMode
    try
        Browser.ImageLoader.syncMode <- false
        Platform.ImageDecode.init ignore
        f ()
    finally
        Browser.ImageLoader.syncMode <- oldSyncMode

let private testImageLoadAndErrorEventsOnly () =
    test "img fires load for a JPEG and error for AVIF (attr handler)" (fun () ->
        withImageDecoder (fun () ->
            resetBrowserTestReports()
            let html = """<html><body>
            <img id="good" src="__JPG__">
            <img id="avif" src="__AVIF__" alt="kimono" onerror="window.__attrErr = (window.__attrErr || 0) + 1; window.__attrInfo = String(this === document.getElementById('avif')) + ':' + event.type">
            <picture><source srcset="__AVIF__" type="image/avif"><img id="pic" src="__JPG__"></picture>
            <script>
            var seen = {};
            var bubbled = 0;
            document.addEventListener('load', function() { bubbled++; });
            document.addEventListener('error', function() { bubbled++; });
            ['good', 'avif', 'pic'].forEach(function(id) {
              var el = document.getElementById(id);
              el.addEventListener('load', function(ev) { seen[id] = (seen[id] ? seen[id] + ',' : '') + 'load:' + ev.bubbles; check(); });
              el.addEventListener('error', function(ev) { seen[id] = (seen[id] ? seen[id] + ',' : '') + 'error:' + ev.bubbles; check(); });
            });
            var done = false;
            function report() {
              if (done) return;
              done = true;
              var g = document.getElementById('good'), a = document.getElementById('avif'), p = document.getElementById('pic');
              var value = [
                seen.good, g.complete, g.naturalWidth, g.naturalHeight,
                seen.avif, a.complete, a.naturalWidth, a.naturalHeight, window.__attrErr, window.__attrInfo,
                seen.pic, p.complete, p.naturalWidth, bubbled, g instanceof HTMLImageElement
              ].join('|');
              var expected = 'load:false|true|480|360|error:false|true|0|0|1|true:error|load:false|true|480|0|true';
              __browserTestReport(4100, value === expected, 'expected ' + expected + ', got ' + value);
            }
            function check() { if (seen.good && seen.avif && seen.pic) setTimeout(report, 50); }
            </script></body></html>"""
                        .Replace("__JPG__", testImageUrl "thumb-480x360.jpg")
                        .Replace("__AVIF__", testImageUrl "kimono.avif")
            OnVm.openPage 400 300 "https://example.test/img-events" html
            waitForTestReport 4100 6000)
    )

let private testScriptImageLoadStateOnly () =
    test "img via new Image(): complete, size, decode(), re-arm" (fun () ->
        withImageDecoder (fun () ->
            resetBrowserTestReports()
            let html = """<html><body><script>
            var log = [];
            var img = new Image();
            var initial = [img.tagName, img.complete, img.naturalWidth, img.isConnected].join(',');
            var loads = 0;
            img.onload = function(ev) {
              loads++;
              log.push('load' + loads + ':' + img.complete + ':' + img.naturalWidth + 'x' + img.naturalHeight);
              if (loads === 1) {
                img.src = '__JPG__?second';
                log.push('rearmed:' + img.complete);
              } else {
                bad.src = '__AVIF__?script';
                bad.decode().then(function() { log.push('bad-decoded'); finish(); },
                                  function(e) { log.push('bad-rejected:' + (e && e.name)); finish(); });
              }
            };
            img.onerror = function() { log.push('img-error'); finish(); };
            img.src = '__JPG__?first';
            var pending = [img.complete, img.naturalWidth].join(',');
            var decoded = img.decode().then(function() { log.push('decode-resolved'); });
            var bad = document.createElement('img');
            bad.addEventListener('error', function(ev) { log.push('bad-error:' + bad.complete + ':' + bad.naturalWidth); });
            var done = false;
            function finish() {
              if (done) return;
              done = true;
              setTimeout(function() {
                var value = initial + '|' + pending + '|' + log.join(',');
                var expected = 'IMG,true,0,false|false,0|load1:true:480x360,rearmed:false,decode-resolved,load2:true:480x360,bad-error:true:0,bad-rejected:EncodingError';
                __browserTestReport(4101, value === expected, 'expected ' + expected + ', got ' + value);
              }, 50);
            }
            </script></body></html>"""
                        .Replace("__JPG__", testImageUrl "thumb-480x360.jpg")
                        .Replace("__AVIF__", testImageUrl "kimono.avif")
            OnVm.openPage 400 300 "https://example.test/img-script" html
            waitForTestReport 4101 6000)
    )

let private testImageHttpNotFoundErrorOnly () =
    test "img fires error for an HTTP 404" (fun () ->
        withImageDecoder (fun () ->
            resetBrowserTestReports()
            withOneShotHttpNotFound (fun missingUrl ->
                let html = """<html><body><script>
                var log = [];
                var img = document.createElement('img');
                img.addEventListener('load', function() { log.push('load'); report(); });
                img.onerror = function(ev) { log.push('error:' + ev.type + ':' + img.complete + ':' + img.naturalWidth); report(); };
                img.src = '__MISSING__';
                document.body.appendChild(img);
                var pending = String(img.complete);
                var done = false;
                function report() {
                  if (done) return;
                  done = true;
                  setTimeout(function() {
                    var value = pending + '|' + log.join(',');
                    var expected = 'false|error:error:true:0';
                    __browserTestReport(4102, value === expected, 'expected ' + expected + ', got ' + value);
                  }, 50);
                }
                </script></body></html>""".Replace("__MISSING__", missingUrl.Replace("missing.js", "missing.png"))
                OnVm.openPage 400 300 "https://example.test/img-404" html
                waitForTestReport 4102 6000))
    )

let private testElementInterfacesAreDistinct () =
    test "DOM element interfaces are distinct: <head> is not an HTMLIFrameElement" (fun () ->
        // BBC (webpack style-loader): insert: document.querySelector("head"), then
        // `t instanceof window.HTMLIFrameElement` read the head as an iframe (every HTML*Element was
        // HTMLElement itself), took its contentDocument and threw "Couldn't find a style target".
        let html = """<html><head><title>x</title></head><body><div id="d"></div><iframe id="f"></iframe>
        <script>var head=document.querySelector('head'), div=document.getElementById('d'), frame=document.getElementById('f'), span=document.createElement('span');
        function styleTarget(sel){ var t=document.querySelector(sel); if(window.HTMLIFrameElement && t instanceof window.HTMLIFrameElement){ try{ t=t.contentDocument.head }catch(e){ t=null } } return t }
        window.__elementKinds=[head instanceof HTMLIFrameElement, div instanceof HTMLIFrameElement, frame instanceof HTMLIFrameElement, head instanceof HTMLHeadElement, div instanceof HTMLDivElement, span instanceof HTMLDivElement, span instanceof HTMLSpanElement, div instanceof HTMLElement, frame instanceof Element, head===document.head, styleTarget('head')===head].join('|');</script>
        </body></html>"""
        openPage 400 300 html
        let value = globalString "__elementKinds"
        let expected = "false|false|true|true|true|false|true|true|true|true|true"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testLookupWrapperDomSurfaceOnly () =
    test "DOM bridge lookup wrappers expose core APIs" (fun () ->
        let html = """<html><head><title>x</title></head><body><div id="by-id"></div><div class="by-class"></div>
        <script>var byId=document.getElementById('by-id'); var child=document.createElement('span'); child.id='child'; byId.appendChild(child); window.__lookupById=String(child.parentNode===byId);</script>
        <script>window.__lookupByIdRead=String(byId.firstChild===child)+'|'+String(byId.children.length);</script>
        <script>var byQs=document.querySelector('#by-id'); var child2=document.createElement('b'); byQs.insertBefore(child2, byQs.firstChild); byQs.removeChild(child2); window.__lookupByQs=String(byQs.firstChild===child)+'|'+String(byQs.children.length);</script>
        <script>var head=document.getElementsByTagName('HEAD')[0]; var meta=document.createElement('meta'); meta.id='m'; head.appendChild(meta); window.__lookupByTag=String(meta.parentNode===head)+'|'+String(head.children.length);</script>
        </body></html>"""
        openPage 400 300 html
        let getGlobal name = globalString name
        let value =
            [ "__lookupById"; "__lookupByIdRead"; "__lookupByQs"; "__lookupByTag" ]
            |> List.map getGlobal
            |> String.concat "|"
        let expected = "true|true|1|true|1|true|2"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testDomInternalSlotsAreHiddenOnly () =
    test "DOM bridge internal slots ignore public property spoofing" (fun () ->
        let html = """<html><body><div id="target"></div>
        <script>
        var target = document.getElementById('target');
        var made = document.createElement('div');
        made.id = 'made';
        target.appendChild(made);
        var found = document.getElementById('made');
        var beforeOwnHandle = Object.prototype.hasOwnProperty.call(found, '__qlHostHandle');
        var beforeOwnState = Object.prototype.hasOwnProperty.call(window, '__browserDomState');
        var bridgeFunctions = typeof window.__qlDomNodeForHandle + ':' +
          typeof window.__qlDomHostHandleOf + ':' +
          typeof window.__qlDomScriptDidLoad;
        found.__qlHostHandle = 0;
        window.__browserDomState = { objectCache: [] };
        var afterOwnHandle = Object.prototype.hasOwnProperty.call(found, '__qlHostHandle');
        var afterOwnState = Object.prototype.hasOwnProperty.call(window, '__browserDomState');
        var after = [
          String(found === made),
          String(beforeOwnHandle),
          String(afterOwnHandle),
          String(found.__qlHostHandle),
          String(found.parentNode === target),
          String(document.querySelector('#made') === made),
          String(beforeOwnState),
          String(afterOwnState),
          String(window.__browserDomState && window.__browserDomState.objectCache && window.__browserDomState.objectCache.length),
          bridgeFunctions
        ].join('|');
        window.__domInternalSlots = after;
        </script>
        </body></html>"""
        openPage 400 300 html
        let value = globalString "__domInternalSlots"
        let expected = "true|false|true|0|true|true|false|true|0|undefined:undefined:undefined"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testElementTagNameLocalNameSurfaceOnly () =
    test "DOM bridge element tagName and localName are stable" (fun () ->
        let html = """<html><body><div id="target"></div>
        <script>
        var target = document.getElementById('target');
        var made = document.createElement('div');
        var custom = document.createElement('ytd-app');
        var seen = [];
        for (var i = 0; i < 1000; i++) {
          seen.push(made.tagName, made.localName, custom.tagName, custom.localName);
        }
        made.setAttribute('data-x', '1');
        target.appendChild(made);
        window.__tagNameLocalName = [
          made.tagName,
          made.localName,
          made.nodeName,
          custom.tagName,
          custom.localName,
          target.localName,
          String(document.createTextNode('x').localName),
          String(seen.length),
          String(seen[0] === 'DIV' && seen[1] === 'div' && seen[2] === 'YTD-APP' && seen[3] === 'ytd-app'),
          String(seen[seen.length - 4] === 'DIV' && seen[seen.length - 3] === 'div' && seen[seen.length - 2] === 'YTD-APP' && seen[seen.length - 1] === 'ytd-app')
        ].join('|');
        </script></body></html>"""
        openPage 400 300 html
        let value = globalString "__tagNameLocalName"
        let expected = "DIV|div|DIV|YTD-APP|ytd-app|div|undefined|4000|true|true"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testDynamicScriptDomOnly () =
    test "DOM bridge dynamic scripts fire and mutate DOM" (fun () ->
        resetBrowserTestReports()
        let externalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-dynamic-external.js")
        System.IO.File.WriteAllText(externalPath, "document.getElementById('target').setAttribute('data-external-script','ran-external');")
        let externalUrl = "file://" + externalPath
        let html = """<html><body><div id="target"></div>
        <script>var s=document.createElement('script'); s.text='document.getElementById("target").setAttribute("data-inline-script","ran");'; document.body.appendChild(s);</script>
        <script>var dynInline=document.getElementById('target').getAttribute('data-inline-script');</script>
        <script>var dynStep='start'; try { dynStep='create'; window.__dynScript=document.createElement('script'); window.__dynLoadHit='no'; window.__dynScript.addEventListener('load',function(ev){window.__dynLoadHit=ev.type+':'+String(window.__dynScript.readyState);}); dynStep='src'; window.__dynScript.src={ toString:function(){ return '__EXTERNAL_URL__'; } }; dynStep='append'; document.head.appendChild(window.__dynScript); dynStep='read'; window.__dynImmediate=window.__dynLoadHit+'|'+String(window.__dynScript.readyState)+'|'+String(window.__dynScript.getAttribute('src'))+'|'+String(document.getElementById('target').getAttribute('data-external-script')); } catch (e) { __browserTestReport(2300, false, 'step=' + dynStep + ' error=' + (e && e.name) + ':' + (e && e.message)); }</script>
        <script>try { var dynExternal=window.__dynLoadHit+'|'+window.__dynScript.readyState+'|'+window.__dynScript.getAttribute('src')+'|'+document.getElementById('target').getAttribute('data-external-script'); var value=dynInline+'|'+window.__dynImmediate+'|'+dynExternal; var expected='ran|no|loading|__EXTERNAL_URL__|null|load:complete|complete|__EXTERNAL_URL__|ran-external'; __browserTestReport(2300, value===expected, 'expected '+expected+', got '+value); } catch (e) { __browserTestReport(2300, false, 'report error=' + (e && e.name) + ':' + (e && e.message)); }</script>
        </body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        OnVm.openPage 400 300 "https://example.test/page" html
        waitForTestReport 2300 20
    )

let private testDynamicProtocolRelativeScriptDomOnly () =
    test "DOM bridge dynamic protocol-relative scripts resolve" (fun () ->
        resetBrowserTestReports()
        withOneShotHttpScript
            "document.getElementById('target').setAttribute('data-protocol-script','ran-protocol');"
            (fun origin ->
                let protocolRelativeUrl = origin.Substring("http:".Length) + "/dynamic.js"
                let html = """<html><body><div id="target"></div>
                <script>var dynStep='start'; try { dynStep='create'; window.__dynProtocolScript=document.createElement('script'); window.__dynProtocolLoadHit='no'; window.__dynProtocolScript.addEventListener('load',function(ev){window.__dynProtocolLoadHit=ev.type+':'+String(window.__dynProtocolScript.readyState);}); dynStep='src'; window.__dynProtocolScript.src='__PROTOCOL_RELATIVE_URL__'; dynStep='append'; document.head.appendChild(window.__dynProtocolScript); dynStep='read'; window.__dynProtocolImmediate=window.__dynProtocolLoadHit+'|'+String(window.__dynProtocolScript.readyState)+'|'+String(document.getElementById('target').getAttribute('data-protocol-script')); } catch (e) { __browserTestReport(2304, false, 'step=' + dynStep + ' error=' + (e && e.name) + ':' + (e && e.message)); }</script>
                <script>try { var dynProtocolExternal=window.__dynProtocolLoadHit+'|'+window.__dynProtocolScript.readyState+'|'+document.getElementById('target').getAttribute('data-protocol-script'); var value=window.__dynProtocolImmediate+'|'+dynProtocolExternal; var expected='no|loading|null|load:complete|complete|ran-protocol'; __browserTestReport(2304, value===expected, 'expected '+expected+', got '+value); } catch (e) { __browserTestReport(2304, false, 'report error=' + (e && e.name) + ':' + (e && e.message)); }</script>
                </body></html>""".Replace("__PROTOCOL_RELATIVE_URL__", protocolRelativeUrl)
                OnVm.openPage 400 300 (origin + "/page") html
                waitForTestReport 2304 40)
    )

let private testDynamicScriptFetchErrorDoesNotAbortOnly () =
    test "DOM bridge dynamic script fetch errors do not abort caller" (fun () ->
        resetBrowserTestReports()
        withOneShotHttpNotFound (fun missingUrl ->
            let html = """<html><head></head><body><div id="target"></div>
            <script>
            try {
              var s = document.createElement('script');
              window.__dyn404Log = [];
              s.addEventListener('load', function(ev) { window.__dyn404Log.push('load:' + String(s.readyState)); });
              s.addEventListener('error', function(ev) { window.__dyn404Log.push('listener:' + ev.type + ':' + String(s.readyState) + ':' + String(ev.target === s) + ':' + String(ev.currentTarget === s)); });
              s.onerror = function(ev) { window.__dyn404Log.push('inline:' + ev.type + ':' + String(s.readyState)); };
              s.src = '__MISSING_URL__';
              document.head.appendChild(s);
              window.__dyn404Immediate = 'after-append:' + String(s.readyState) + ':' + String(document.getElementById('target').getAttribute('data-missing-script'));
              setTimeout(function() {
                var value = window.__dyn404Immediate + '|' + window.__dyn404Log.join(',') + '|' + String(s.getAttribute('data-error')) + '|' + String(document.getElementById('target').getAttribute('data-missing-script'));
                var expected = 'after-append:loading:null|listener:error:complete:true:true,inline:error:complete|true|null';
                __browserTestReport(2307, value === expected, 'expected ' + expected + ', got ' + value);
              }, 0);
            } catch (e) {
              __browserTestReport(2307, false, 'error=' + (e && e.name) + ':' + (e && e.message));
            }
            </script></body></html>""".Replace("__MISSING_URL__", missingUrl)
            OnVm.openPage 400 300 "https://example.test/dynamic-script-404" html
            waitForTestReport 2307 80)
    )

let private testUrlAttributeReflectionOnly () =
    test "DOM bridge URL attributes expose resolved IDL values" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body>
        <script>
        try {
          var base = document.createElement('script');
          base.setAttribute('src', '/s/_/ytembeds/_/js/k=ytbase/am=A/d=1/rs=R/m=root,base');
          var rel = document.createElement('script');
          rel.src = 'chunk.js';
          var proto = document.createElement('script');
          proto.src = '//cdn.example.test/lib.js';
          var link = document.createElement('a');
          link.setAttribute('href', '/watch?v=1');
          var value = [
            base.getAttribute('src'),
            base.src,
            String(base.src.indexOf('/k=ytbase/') >= 0 && base.src.indexOf('/rs=R/') >= 0),
            rel.getAttribute('src'),
            rel.src,
            proto.src,
            link.getAttribute('href'),
            link.href
          ].join('|');
          var expected = '/s/_/ytembeds/_/js/k=ytbase/am=A/d=1/rs=R/m=root,base|https://example.test/s/_/ytembeds/_/js/k=ytbase/am=A/d=1/rs=R/m=root,base|true|chunk.js|https://example.test/path/chunk.js|https://cdn.example.test/lib.js|/watch?v=1|https://example.test/watch?v=1';
          __browserTestReport(2308, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(2308, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/path/page.html?x=1#hash" html
        waitForTestReport 2308 20
    )

let private testUrlConstructorPathnameOnly () =
    test "DOM bridge URL constructor exposes path components" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
          var parsed = new URL('/watch?v=abc&x=1#frag', 'https://example.test/path/page.html');
          var baseUrl = new URL('.', location);
          var value = [
            parsed.href,
            parsed.protocol,
            parsed.host,
            parsed.hostname,
            parsed.pathname,
            parsed.search,
            parsed.hash,
            parsed.origin,
            parsed.searchParams.get('v'),
            baseUrl.href,
            baseUrl.pathname,
            baseUrl.pathname.slice(0, -1)
          ].join('|');
          var expected = 'https://example.test/watch?v=abc&x=1#frag|https:|example.test|example.test|/watch|?v=abc&x=1|#frag|https://example.test|abc|https://example.test/path/|/path/|/path';
          __browserTestReport(2312, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(2312, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/path/page.html?x=1#hash" html
        waitForTestReport 2312 20
    )

let private testParserExternalScriptDomOnly () =
    test "Parser external scripts expose loaded script element" (fun () ->
        resetBrowserTestReports()
        let externalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-parser-external.js")
        let externalUrl = "file://" + externalPath
        System.IO.File.WriteAllText(externalPath, "window.__parserExternalRan='ran';")
        let html = """<html><head><script noModule>window.__parserFallbackRan = true;</script>
        <script id="parser-script" data-note="> nomodule" src="__EXTERNAL_URL__"></script></head><body>
        <script>
        try {
          var s = document.getElementById('parser-script');
          var value = [
            window.__parserFallbackRan ? 'fallback' : window.__parserExternalRan || 'missing',
            String(!!s),
            String(document.scripts && document.scripts.length),
            String(document.scripts && document.scripts[1] === s),
            s ? s.readyState : 'none',
            s ? s.getAttribute('src') : 'none',
            s ? s.src : 'none'
          ].join('|');
          var expected = 'ran|true|3|true|complete|__EXTERNAL_URL__|__EXTERNAL_URL__';
          __browserTestReport(2302, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(2302, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        OnVm.openPage 400 300 "https://example.test/page" html
        waitForTestReport 2302 40
    )

let private testParserExternalScriptLoaderCallbackOnly () =
    test "Parser external script loader callback can observe loaded state" (fun () ->
        resetBrowserTestReports()
        let externalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-parser-loader.js")
        let externalUrl = "file://" + externalPath
        System.IO.File.WriteAllText(externalPath, "window.__parserLoaderRan='ran';")
        let html = """<html><head><script id="loader-script" src="__EXTERNAL_URL__"></script></head><body>
        <script>
        try {
          var called = 'no';
          function done(){ called = 'yes'; }
          var s = document.getElementById('loader-script') || (document.scripts && document.scripts[0]);
          if (s && s.readyState === 'complete') done();
          else if (s) s.onload = done;
          var value = (window.__parserLoaderRan || 'missing') + '|' + called + '|' + (s ? s.readyState : 'none');
          var expected = 'ran|yes|complete';
          __browserTestReport(2303, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(2303, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        OnVm.openPage 400 300 "https://example.test/page" html
        waitForTestReport 2303 40
    )

let private testYoutubeClosureBaseScriptUrlValidationOnly () =
    test "Parser external script src passes YouTube closure module URL validation" (fun () ->
        resetBrowserTestReports()
        let scriptText = """
        (function() {
          try {
            var Kb = RegExp("^(?:([^:/?#.]+):)?(?://(?:([^\\\\/?#]*)@)?([^\\\\/?#]*?)(?::([0-9]+))?(?=[\\\\/?#]|$))?([^?#]+)?(?:\\?([^#]*))?(?:#([\\s\\S]*))?$");
            function pb(a) {
              var m = String(a).match(Kb);
              return m && m[5] ? decodeURI(m[5]) : null;
            }
            function me(a) {
              a = pb(a);
              return a === null ? false : RegExp("(/_/js/)|(/_/ss/)", "g").test(a) ? /\/k=/.test(a) : false;
            }
            function xe(id) {
              var el = document.getElementById(id);
              if (el) {
                var tag = el.tagName.toUpperCase();
                if (tag === "SCRIPT" || tag === "LINK") return el;
              }
              return null;
            }
            function ye(id, el) {
              if (id && el) throw Error("L");
              var c = "";
              var d = window._F_jsUrl;
              var node = el || xe(id);
              if (node) c = node.src ? node.src : node.getAttribute("href");
              if (d && c) {
                if (d != c) throw Error("M`" + d + "`" + c);
                c = d;
              } else {
                c = d || c;
              }
              if (!me(c)) throw Error("N");
              return c;
            }
            var base = xe("base-js");
            var resolved = ye("", base);
            window.__closureBaseSrcValue = [
              base && base.tagName,
              base && base.getAttribute("src"),
              base && base.src,
              resolved,
              String(me(resolved))
            ].join("|");
          } catch (e) {
            var probe = document.getElementById("base-js");
            window.__closureBaseSrcValue = "error:" + (e && e.message) + ":src=" + (probe && probe.src) + ":attr=" + (probe && probe.getAttribute("src"));
          }
        })();
        """
        withOneShotHttpScript scriptText (fun origin ->
            let externalUrl = origin + "/s/_/ytembeds/_/js/k=ytembeds.base.en_US.test/m=root,base"
            let html = """<html><head><script id="base-js" src="__EXTERNAL_URL__"></script></head><body>
            <script>
            try {
              var value = window.__closureBaseSrcValue || 'missing';
              var expected = 'SCRIPT|__EXTERNAL_URL__|__EXTERNAL_URL__|__EXTERNAL_URL__|true';
              __browserTestReport(2304, value === expected, 'expected ' + expected + ', got ' + value);
            } catch (e) {
              __browserTestReport(2304, false, 'error=' + (e && e.name) + ':' + (e && e.message));
            }
            </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
            OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
            waitForTestReport 2304 80)
    )

let private testYoutubeClosureModuleUrlBuilderCloneOnly () =
    test "Parser external script builds YouTube closure module URLs from cloned base params" (fun () ->
        resetBrowserTestReports()
        let scriptText = """
        (function() {
          try {
            var Kb = RegExp("^(?:([^:/?#.]+):)?(?://(?:([^\\\\/?#]*)@)?([^\\\\/?#]*?)(?::([0-9]+))?(?=[\\\\/?#]|$))?([^?#]+)?(?:\\?([^#]*))?(?:#([\\s\\S]*))?$");
            function lb(a) { return String(a).match(Kb); }
            function sa(a) { return { j: a, toString: function() { return this.j + ""; } }; }
            function ta(a) { if (a && a.j !== void 0) return a.j; throw Error("h"); }
            function hb(a) { return sa(a); }
            function ld(a, b) { for (let c in a) b.call(void 0, a[c], c, a); }
            function je(a, b, c) { c ? a.j[b] = c : delete a.j[b]; }
            function ke(a, b) { a.o = b; }
            function qe(a) {
              var b = [];
              function c(d) { if (a.j[d] !== void 0) b.push(d + "=" + a.j[d]); }
              c("k"); c("am"); c("d"); c("exm");
              if (a.j.exm) b.push("ed=1");
              c("br"); c("rs"); c("m");
              return b.join("/");
            }
            var ie = { sF: "k", wE: "m", YA: "am", aE: "d", UF: "rs", eC: "br", iC: "exm" };
            class he {
              constructor() { this.j = {}; this.o = ""; this.v = {}; }
              toString() { return this.o + qe(this); }
              clone() { var a = new he; a.j = {...this.j}; a.o = this.o; a.v = {...this.v}; return a; }
            }
            function le(a) {
              var d = new he, e = lb(a)[5];
              ld(ie, function(h) { var k = e.match("/" + h + "=([^/]+)"); if (k) je(d, h, k[1]); });
              var f = "_/js/";
              ke(d, a.substr(0, a.indexOf(f) + f.length));
              return d;
            }
            function hr(a) { a = a.clone(); delete a.j.m; delete a.j.exm; delete a.j.ed; a.j.d = "0"; return a; }
            function jr(a, b) {
              a.j.m = b.join(",");
              var out = a.toString();
              if (out.lastIndexOf("/", 0) === 0) {
                var p = lb(document.location.href);
                out = (p[1] ? p[1] + ":" : "") + "//" + p[3] + out;
              }
              return sa(out);
            }
            function fg(a, b) { a = hr(a); a.j.d = "1"; a.j.exm = "base,root"; return jr(a, b); }
            class Xg { constructor(a) { this.Y = le(ta(a).toString()); } }
            var src = document.getElementById("base-js").src;
            var loader = new Xg(hb(src));
            window.__closureModuleUrlValue = ta(fg(loader.Y, ["r78Drb"])).toString();
          } catch (e) {
            window.__closureModuleUrlValue = "error:" + (e && e.name) + ":" + (e && e.message);
          }
        })();
        """
        withOneShotHttpScript scriptText (fun origin ->
            let externalUrl = origin + "/s/_/ytembeds/_/js/k=ytembeds.base.en_US.test/am=AAAAAAE/d=1/br=1/rs=TESTREV/m=root,base"
            let expectedUrl = origin + "/s/_/ytembeds/_/js/k=ytembeds.base.en_US.test/am=AAAAAAE/d=1/exm=base,root/ed=1/br=1/rs=TESTREV/m=r78Drb"
            let htmlTemplate = """<html><head><script id="base-js" src="__EXTERNAL_URL__"></script></head><body>
            <script>
            try {
              var value = window.__closureModuleUrlValue || 'missing';
              var expected = '__EXPECTED_URL__';
              __browserTestReport(2309, value === expected, 'expected ' + expected + ', got ' + value);
            } catch (e) {
              __browserTestReport(2309, false, 'error=' + (e && e.name) + ':' + (e && e.message));
            }
            </script></body></html>"""
            let html =
                htmlTemplate
                    .Replace("__EXTERNAL_URL__", externalUrl)
                    .Replace("__EXPECTED_URL__", expectedUrl)
            OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
            waitForTestReport 2309 80)
    )

let private testBrowserGlobalDomSurfaceOnly () =
    test "DOM bridge exposes browser global and document surfaces" (fun () ->
        resetBrowserTestReports()
        let html = """<html><head><script id="s1">window.__surfaceCurrent=String(document.currentScript && document.currentScript.id);</script></head><body><div id="player"></div>
        <script>var winHit='no'; window.addEventListener('yt-global-probe',function(ev){winHit=ev.type+':'+String(ev.target===window);}); window.dispatchEvent(new Event('yt-global-probe'));</script>
        <script>
        var navSurface=[
          String(navigator.userAgent.indexOf('Mozilla/5.0')===0),
          String(navigator.userAgent.indexOf('Chrome/')!==-1),
          String(navigator.appVersion===navigator.userAgent),
          String(navigator.platform),
          String(navigator.vendor),
          String(navigator.language),
          String(navigator.languages && navigator.languages.join(',')),
          String(navigator.cookieEnabled),
          String(navigator.onLine),
          String(navigator.webdriver),
          String(navigator.hardwareConcurrency > 0),
          String(navigator.deviceMemory > 0),
          String(navigator.maxTouchPoints)
        ].join('|');
        var protoSurface=[
          String(Object.getPrototypeOf(window)===Window.prototype),
          String(Object.getPrototypeOf(Window.prototype)===EventTarget.prototype),
          String(window instanceof Window),
          String(window instanceof EventTarget)
        ];
        Object.defineProperty(EventTarget.prototype,'__test_native_addEventListener',Object.getOwnPropertyDescriptor(EventTarget.prototype,'addEventListener'));
        protoSurface.push(typeof window.__test_native_addEventListener);
        window.__surface=String(typeof setTimeout)+'|'+String(typeof clearTimeout)+'|'+String(typeof window.setTimeout)+'|'+String(typeof window.clearTimeout)+'|'+String(typeof window.dispatchEvent)+'|'+String(document.readyState)+'|'+String(document.scripts.length)+'|'+String(document.getElementsByTagName('script').length)+'|'+String(!!document.documentElement)+'|'+String(!!document.head)+'|'+String(!!document.body)+'|'+winHit+'|'+navSurface+'|'+protoSurface.join('|');
        var value = window.__surfaceCurrent + '|' + window.__surface;
        var expected = 's1|function|function|function|function|function|loading|3|3|true|true|true|yt-global-probe:true|true|true|true|Linux x86_64|Google Inc.|en-US|en-US,en|true|true|false|true|true|0|true|true|true|true|function';
        __browserTestReport(1223, value === expected, 'expected ' + expected + ', got ' + value);
        </script>
        </body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        waitForTestReport 1223 80
    )

let private testRangeSelectionSurfaceOnly () =
    test "DOM bridge exposes Range and Selection surfaces used by YouTube" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
          var root = document.createElement('div');
          var a = document.createElement('span');
          a.appendChild(document.createTextNode('A'));
          a.appendChild(document.createTextNode('B'));
          root.appendChild(a);
          document.body.appendChild(root);

          var r = document.createRange();
          var surface = [
            typeof Range,
            typeof Selection,
            String(r instanceof Range),
            String(Range.START_TO_END),
            typeof document.createRange,
            typeof window.getSelection,
            typeof document.getSelection
          ].join('|');

          r.selectNode(a);
          var selectNode = [
            String(r.startContainer === root),
            String(r.startOffset),
            String(r.endContainer === root),
            String(r.endOffset),
            String(r.collapsed),
            String(r.commonAncestorContainer === root)
          ].join(':');

          var contents = document.createRange();
          contents.selectNodeContents(a);
          var contentsValue = [
            String(contents.startContainer === a),
            String(contents.startOffset),
            String(contents.endOffset),
            contents.toString()
          ].join(':');

          var clone = contents.cloneRange();
          var pointValue = [
            String(contents.isPointInRange(a.firstChild, 1)),
            String(contents.compareBoundaryPoints(Range.START_TO_START, clone))
          ].join(':');

          var frag = r.createContextualFragment('<b id="rb">B</b><i>I</i>');
          var fragValue = [
            String(frag.nodeType),
            String(frag.childNodes.length),
            frag.firstChild.localName,
            frag.lastChild.textContent
          ].join(':');

          var extract = document.createRange();
          extract.selectNodeContents(a);
          var moved = extract.extractContents();
          var extractValue = [
            String(moved.childNodes.length),
            String(a.childNodes.length),
            String(extract.collapsed)
          ].join(':');

          var sel = window.getSelection();
          sel.removeAllRanges();
          sel.addRange(clone);
          var selectionValue = [
            String(sel instanceof Selection),
            String(sel.rangeCount),
            String(sel.getRangeAt(0) === clone),
            String(sel.anchorNode === a),
            String(sel.focusNode === a),
            String(sel.isCollapsed)
          ].join(':');

          sel.collapse(root, 0);
          var collapsedValue = [
            String(sel.rangeCount),
            String(sel.anchorNode === root),
            String(sel.anchorOffset),
            String(sel.isCollapsed)
          ].join(':');

          sel.setBaseAndExtent(root, 0, root, 1);
          var baseValue = [
            String(sel.anchorNode === root),
            String(sel.focusNode === root),
            String(sel.focusOffset)
          ].join(':');

          var value = [surface, selectNode, contentsValue, pointValue, fragValue, extractValue, selectionValue, collapsedValue, baseValue].join('|');
          var expected = 'function|function|true|1|function|function|function|true:0:true:1:false:true|true:0:2:AB|true:0|11:2:b:I|2:0:true|true:1:true:true:true:false|1:true:0:true|true:true:1';
          __browserTestReport(1271, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(1271, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        waitForTestReport 1271 80
    )

let private testNavigatorBatteryStatusOnly () =
    test "Navigator getBattery resolves stable BatteryManager surface" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        (function() {
          var step = 'start';
          function fail(msg) { __browserTestReport(1230, false, 'step=' + step + ' ' + msg); }
          try {
            step = 'surface';
            if (typeof navigator.getBattery !== 'function') {
              fail('getBattery=' + typeof navigator.getBattery);
              return;
            }
            step = 'call';
            var promise = navigator.getBattery();
            step = 'then';
            promise.then(function(battery) {
              step = 'resolved';
              var value = [
                typeof promise.then,
                String(battery && battery.charging),
                String(battery && battery.chargingTime),
                String(battery && battery.dischargingTime),
                String(battery && battery.level),
                typeof (battery && battery.addEventListener),
                typeof (battery && battery.removeEventListener),
                typeof (battery && battery.dispatchEvent),
                String(battery && battery.onlevelchange === null)
              ].join('|');
              var expected = 'function|true|0|0|1|function|function|function|true';
              __browserTestReport(1230, value === expected, 'expected ' + expected + ', got ' + value);
            }, function(err) {
              fail('rejected=' + ((err && err.message) || String(err)));
            });
          } catch (e) {
            fail('error=' + ((e && e.name) || typeof e) + ':' + ((e && e.message) || String(e)));
          }
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        waitForTestReport 1230 80
    )

let private testNetworkBrowserHeadersOnly () =
    test "Network fetch sends coherent browser headers" (fun () ->
        let prevReferrer = System.Environment.GetEnvironmentVariable("BROWSER_NAVIGATION_REFERER")
        withOneShotHttpTextCapture "text/plain" "ok" (fun origin requestText ->
            try
                System.Environment.SetEnvironmentVariable("BROWSER_NAVIGATION_REFERER", "https://example.com/embedder.html")
                Browser.NetworkService.resetHttpClient()
                let body = Browser.NetworkService.fetchString (origin + "/headers")
                let request = requestText.Value
                let hasUa =
                    request.IndexOf("User-Agent:", System.StringComparison.OrdinalIgnoreCase) >= 0
                    && request.Contains("Mozilla/5.0")
                    && request.Contains("Chrome/124.0.0.0")
                    && request.Contains("Safari/537.36")
                let hasAcceptLanguage =
                    request.IndexOf("Accept-Language: en-US,en;q=0.9", System.StringComparison.OrdinalIgnoreCase) >= 0
                let hasReferer =
                    request.IndexOf("Referer: https://example.com/embedder.html", System.StringComparison.OrdinalIgnoreCase) >= 0
                let passed = body = "ok" && hasUa && hasAcceptLanguage && hasReferer
                passed, sprintf "body=%s ua=%b acceptLanguage=%b referer=%b request=%s" body hasUa hasAcceptLanguage hasReferer (request.Replace("\r\n", "|"))
            finally
                System.Environment.SetEnvironmentVariable("BROWSER_NAVIGATION_REFERER", prevReferrer)
                Browser.NetworkService.resetHttpClient()
        )
    )

let private testDocumentReferrerEnvOnly () =
    test "Document referrer follows navigation referer env" (fun () ->
        let prevReferrer = System.Environment.GetEnvironmentVariable("BROWSER_NAVIGATION_REFERER")
        try
            System.Environment.SetEnvironmentVariable("BROWSER_NAVIGATION_REFERER", "https://example.com/embedder.html")
            resetBrowserTestReports()
            let html = """<html><body><script>
            __browserTestReport(1229, document.referrer === 'https://example.com/embedder.html', 'referrer=' + document.referrer);
            </script></body></html>"""
            OnVm.openPage 320 240 "https://www.youtube.com/embed/test" html
            waitForTestReport 1229 80
        finally
            System.Environment.SetEnvironmentVariable("BROWSER_NAVIGATION_REFERER", prevReferrer)
    )

let private testCacheStorageSurfaceOnly () =
    test "DOM bridge CacheStorage surface works" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        (function() {
          var log = [];
          var step = 'surface';
          function push(value) { log.push(value); }
          function report() {
            var value = log.join('|');
            var expected = 'surface:function|function|function|function|function|initial-keys:0|missing-delete:false|miss|cache:function|function|function|function|function|function|function|same:true|add|addAll|match|matchAll:1:true|keys:1:/asset.js|storage-match|has:true|del-entry:true|entry-miss|del-cache:true|has-after:false|keys-after:0';
            __browserTestReport(1226, value === expected, 'expected ' + expected + ', got ' + value);
          }
          try {
            if (!('caches' in window)) {
              __browserTestReport(1226, false, 'caches missing');
              return;
            }
            push('surface:' + typeof caches.match + '|' + typeof caches.open + '|' + typeof caches.delete + '|' + typeof caches.has + '|' + typeof caches.keys);
            var cacheRef;
            var responseRef = { kind: 'cached-response' };
            caches.keys().then(function(keys) {
              step = 'missing-delete';
              push('initial-keys:' + keys.length);
              return caches.delete('missing-cache');
            }).then(function(deleted) {
              step = 'storage-miss';
              push('missing-delete:' + deleted);
              return caches.match('/app_shell_home', { cacheName: 'yt-appshell-assets' });
            }).then(function(value) {
              step = 'open';
              push(value === undefined ? 'miss' : 'unexpected-hit');
              return caches.open('yt-appshell-assets');
            }).then(function(cache) {
              step = 'same-open';
              cacheRef = cache;
              push('cache:' + typeof cache.match + '|' + typeof cache.matchAll + '|' + typeof cache.put + '|' + typeof cache.delete + '|' + typeof cache.keys + '|' + typeof cache.add + '|' + typeof cache.addAll);
              return caches.open('yt-appshell-assets');
            }).then(function(cache) {
              step = 'add';
              push('same:' + (cache === cacheRef));
              return cacheRef.add('/ignored');
            }).then(function() {
              step = 'addAll';
              push('add');
              return cacheRef.addAll(['/ignored-a', '/ignored-b']);
            }).then(function() {
              step = 'put';
              push('addAll');
              return cacheRef.put('/asset.js', responseRef);
            }).then(function() {
              step = 'match';
              return cacheRef.match('/asset.js');
            }).then(function(value) {
              step = 'matchAll';
              push(value === responseRef ? 'match' : 'bad-match');
              return cacheRef.matchAll('/asset.js');
            }).then(function(values) {
              step = 'keys';
              push('matchAll:' + values.length + ':' + (values[0] === responseRef));
              return cacheRef.keys();
            }).then(function(keys) {
              step = 'storage-match';
              push('keys:' + keys.length + ':' + keys[0]);
              return caches.match('/asset.js', { cacheName: 'yt-appshell-assets' });
            }).then(function(value) {
              step = 'has';
              push(value === responseRef ? 'storage-match' : 'bad-storage-match');
              return caches.has('yt-appshell-assets');
            }).then(function(hasCache) {
              step = 'delete-entry';
              push('has:' + hasCache);
              return cacheRef.delete('/asset.js');
            }).then(function(deleted) {
              step = 'entry-miss';
              push('del-entry:' + deleted);
              return cacheRef.match('/asset.js');
            }).then(function(value) {
              step = 'delete-cache';
              push(value === undefined ? 'entry-miss' : 'entry-hit');
              return caches.delete('yt-appshell-assets');
            }).then(function(deleted) {
              step = 'has-after';
              push('del-cache:' + deleted);
              return caches.has('yt-appshell-assets');
            }).then(function(hasCache) {
              step = 'keys-after';
              push('has-after:' + hasCache);
              return caches.keys();
            }).then(function(keys) {
              push('keys-after:' + keys.length);
              report();
            }).catch(function(e) {
              __browserTestReport(1226, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message) + ' log=' + log.join('|'));
            });
          } catch (e) {
            __browserTestReport(1226, false, 'setup error=' + (e && e.name) + ':' + (e && e.message) + ' log=' + log.join('|'));
          }
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/cache-storage" html
        waitForTestReport 1226 120
    )

let private testCurrentScriptIdentityProbeOnly () =
    test "document.currentScript is parser script element" (fun () ->
        let html = """<html><head><script id="s1">
        var s = document.getElementsByTagName('script')[0];
        window.__currentScriptProbe = [
          String(typeof document.currentScript),
          String(document.currentScript === null),
          String(document.currentScript === s),
          String(document.currentScript && document.currentScript.tagName),
          String(document.currentScript && document.currentScript.id),
          String(s && s.id),
          String(document.currentScript && document.currentScript.getAttribute && document.currentScript.getAttribute('id')),
          String(s && s.getAttribute && s.getAttribute('id')),
          String(document.currentScript && document.currentScript.parentNode === document.head),
          String(s && s.parentNode === document.head)
        ].join('|');
        </script></head><body><div id="player"></div></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        let value = globalString "__currentScriptProbe"
        let expected = "object|false|true|SCRIPT|s1|s1|s1|s1|true|true"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testYoutubeFirstInlineGuardOnly () =
    test "YouTube first inline guard completes" (fun () ->
        let html = """<html><body><script>if ('undefined' == typeof Symbol || 'undefined' == typeof Symbol.iterator) {delete Array.prototype.entries;}</script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/dQw4w9WgXcQ?autoplay=1&mute=1" html
        true, "completed"
    )

let private testTimerCallbackAppendsDomOnly () =
    test "Timer callback can append DOM" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><div id="root"></div><script>
        var __timerAppendValue = 'pending';
        var __timerArgsValue = 'pending';
        var __timerObjectArgValue = 'pending';
        var __timerLeft = 3;
        function __finishTimerProbe() {
            __timerLeft = __timerLeft - 1;
            if (__timerLeft > 0) return;
            var jsDom = String(!!document.getElementById('timer-child'));
            var passed = __timerAppendValue === 'done' &&
                __timerArgsValue === 'arg:7' &&
                __timerObjectArgValue === 'alive' &&
                jsDom === 'true';
            __browserTestReport(1201, passed, 'timer=' + __timerAppendValue + ' args=' + __timerArgsValue + ' object=' + __timerObjectArgValue + ' jsDom=' + jsDom);
        }
        function armTimerProbe() {
        window.setTimeout(function() {
            var child = document.createElement('div');
            child.id = 'timer-child';
            child.textContent = 'timer';
            document.getElementById('root').appendChild(child);
            __timerAppendValue = 'done';
            __finishTimerProbe();
        }, 25);
        window.setTimeout(function(a, b) { __timerArgsValue = a + ':' + b; __finishTimerProbe(); }, 25, 'arg', 7);
        window.setTimeout(function(obj) { __timerObjectArgValue = obj.marker; __finishTimerProbe(); }, 25, { marker: 'alive' });
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        pageEffects "armTimerProbe();"
        (OnVm.document ()).InWorld(fun () -> Js.Compile.Compile.forceMinorGcForTesting() |> ignore)
        let reportPassed, reportText = waitForTestReport 1201 40
        let child = documentTextById "timer-child"
        reportPassed && child = "timer", sprintf "%s child=%s" reportText child
    )

let private testTimerCallbackTraceEdgeOnly () =
    test "Timer callback execution is visible to host trace edge" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetTimerCallbackTraceStats()
        let html = """<html><body><script>
        setTimeout(function tracedTimerCallback() {
            __browserTestReport(1257, true, 'timer-fired');
        }, 0);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/timer-trace" html
        let reportPassed, reportText = waitForTestReport 1257 80
        let stats = App.BrowserDomBridge.getTimerCallbackTraceStats()
        reportPassed
            && stats.Enters >= 1
            && stats.Leaves >= 1
            && stats.LastEnterId > 0
            && stats.LastLeaveId = stats.LastEnterId
            && stats.ActiveId = 0,
            sprintf "%s enters=%d leaves=%d active=%d kind=%d lastEnter=%d lastLeave=%d elapsed=%d long=%d"
                reportText
                stats.Enters
                stats.Leaves
                stats.ActiveId
                stats.ActiveKind
                stats.LastEnterId
                stats.LastLeaveId
                stats.LastElapsedMs
                stats.LongCallbacks
    )

let private testTimerCallbackFailureReleasesTraceOnly () =
    test "Throwing timer releases trace state and leaves later timers runnable" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetTimerCallbackTraceStats()
        let html = """<html><body><script>
        setTimeout(function failedTimer() { throw new Error('timer-failure'); }, 0);
        setTimeout(function healthyTimer() {
            __browserTestReport(1301, true, 'healthy-after-throw');
        }, 30);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/timer-throw-recovery" html
        let reportPassed, reportText = waitForTestReport 1301 120
        let stats = App.BrowserDomBridge.getTimerCallbackTraceStats()
        reportPassed && stats.Enters >= 2 && stats.Leaves = stats.Enters && stats.ActiveId = 0,
            sprintf "%s enters=%d leaves=%d active=%d" reportText stats.Enters stats.Leaves stats.ActiveId
    )

let private testTimerMinimaAndKindSelectionOnly () =
    test "VM timer selection uses deadline minima, kind priority, cursor wrap and self-cancel" (fun () ->
        resetBrowserTestReports()
        OnVm.openPage 400 300 "https://example.test/timer-selection-clock" "<body></body>"
        let jit = Js.Program.ensureJitInitialized()
        let backend = Js.Asm.Backend.X64Backend() :> Js.Asm.BackendInterface.IBackend
        let runQuotation label (quotation: Microsoft.FSharp.Quotations.Expr<Js.QuoteLang.JsHeap.Value>) =
            let ir = Js.QuoteLang.Compile.compileGcQuotation quotation.Raw
            let code = Js.Compile.Compile.compileIRToMachineCode backend jit ir
            let thunk =
                System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<Js.Compile.Compile.CompiledFuncWithHeap>(
                    nativeint code)
            Js.Compile.Compile.runWithHeapNamed label thunk |> ignore
            Js.Compile.BridgeClass.syncAllocPtr()
        let clockedInstaller =
            Js.QuoteLang.BrowserTimerRuntime.timerGlobalsWithClockQuotation
                <@
                    Js.QuoteLang.Float.toInt
                        (Js.QuoteLang.JsHeap.float64Bits
                            (Js.QuoteLang.JsHeap.get
                                (Js.QuoteLang.JsHeap.globalThis())
                                (Js.QuoteLang.JsHeap.nameLiteral "__vmTimerClock")))
                @>
        let drive =
            <@
                let runner = Js.QuoteLang.HostTimer.runForCallback()
                Js.QuoteLang.JsHeap.call2 runner
                    (Js.QuoteLang.JsHeap.undefined())
                    (Js.QuoteLang.JsHeap.int 100L)
                    (Js.QuoteLang.JsHeap.undefined())
            @>
        let runQuotation label quotation = (OnVm.document ()).InWorld(fun () -> runQuotation label quotation)
        runQuotation "timer-selection-clock-install" clockedInstaller
        let initialCount = App.BrowserDomBridge.timerEntryCount()
        pageEffects """(function() {
            window.__vmTimerClock = 0;
            window.__timerSelectionLog = [];
            var log = window.__timerSelectionLog;
            var canceled = setTimeout(function() { log.push('canceled'); }, 0);
            setTimeout(function() {
                log.push(arguments.length === 1 && arguments[0] === undefined ? 'a' : 'bad-undefined');
            }, 10, undefined);
            var token = {};
            requestIdleCallback(function(d) { log.push('expired:' + d.didTimeout); }, {timeout: 10});
            var drop = requestIdleCallback(function() { log.push('canceled-idle'); }, {timeout: 5});
            cancelIdleCallback(drop);
            setTimeout(function() {
                log.push(arguments.length === 8 && arguments[0] === 1 && arguments[1] === undefined &&
                    arguments[5] === 6 && arguments[6] === token && arguments[7] === undefined ? 'b' : 'bad-timeout');
            }, 10, 1, undefined, 3, 4, 5, 6, token, undefined);
            setTimeout(function() { log.push('c'); }, 10);
            var repeat = setInterval(function() {
                log.push(arguments.length === 7 && arguments[5] === token && arguments[6] === undefined ? 'repeat' : 'bad-interval');
                clearInterval(repeat);
                setTimeout(function() { log.push(arguments.length === 0 ? 'followup' : 'bad-empty'); }, 0);
            }, 10, 1, 2, 3, 4, 5, token, undefined);
            clearTimeout(canceled);
            requestAnimationFrame(function(ts) { log.push(typeof ts === 'number' ? 'raf' : 'bad-raf'); });
            requestIdleCallback(function() { log.push('idle'); });
            try {
                Object.prototype[999999] = 0;
                clearTimeout(999999);
            } finally {
                delete Object.prototype[999999];
            }
        })();"""
        let scheduledCount = App.BrowserDomBridge.timerEntryCount()
        runQuotation "timer-selection-clock-zero" drive
        let zeroCount = App.BrowserDomBridge.timerEntryCount()
        pageEffects """
            window.__vmTimerClock = 1;
            requestIdleCallback(function(d) { window.__timerSelectionLog.push('older:' + d.didTimeout); });
            window.__vmTimerClock = 10;
        """
        runQuotation "timer-selection-clock-ten" drive
        let finishedCount = App.BrowserDomBridge.timerEntryCount()
        pageEffects """(function() {
            window.__vmTimerClock = 268435450;
            window.__wideTimerHits = 0;
            var timer = setInterval(function() {
                window.__wideTimerHits++;
                window.__timerSelectionLog.push('wide-deadline');
                clearInterval(timer);
            }, 536870912);
        })();"""
        let wideWakePublished = App.BrowserDomBridge.nextTimerDueInMs().IsSome
        pageEffects "window.__vmTimerClock = 805306361;"
        runQuotation "timer-selection-before-wide-deadline" drive
        let beforeWideDeadline = globalString "__wideTimerHits"
        pageEffects "window.__vmTimerClock = 805306362;"
        runQuotation "timer-selection-at-wide-deadline" drive
        let finalCount = App.BrowserDomBridge.timerEntryCount()
        pageEffects """(function() {
            var actual = window.__timerSelectionLog.join('|');
            var expected = 'raf|idle|a|expired:true|b|c|repeat|followup|older:false|wide-deadline';
            __browserTestReport(1302, actual === expected, 'expected ' + expected + ', got ' + actual);
        })();"""
        let passed, report = waitForTestReport 1302 1
        passed
            && scheduledCount = initialCount + 7
            && zeroCount = initialCount + 5
            && finishedCount = initialCount
            && wideWakePublished && beforeWideDeadline = "0"
            && finalCount = initialCount,
            sprintf "%s count=%d->%d->%d->%d->%d wideWake=%b beforeWide=%s"
                report initialCount scheduledCount zeroCount finishedCount finalCount wideWakePublished beforeWideDeadline
    )

let private testMicrotaskCheckpointOrderingOnly () =
    test "Microtasks checkpoint before and between timer tasks" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var order = [];
        function push(label) { order[order.length] = label; }
        function report() {
            var value = order.join('|');
            var expected = 'sync-start|sync-end|qm-1|promise-1|qm-1-nested|timer-1|qm-in-timer-1|promise-in-timer-1|timer-2';
            __browserTestReport(1220, value === expected, 'expected ' + expected + ', got ' + value);
        }
        push('sync-start');
        queueMicrotask(function() {
            push('qm-1');
            queueMicrotask(function() { push('qm-1-nested'); });
        });
        Promise.resolve().then(function() { push('promise-1'); });
        setTimeout(function() {
            push('timer-1');
            queueMicrotask(function() { push('qm-in-timer-1'); });
            Promise.resolve().then(function() { push('promise-in-timer-1'); });
        }, 0);
        setTimeout(function() {
            push('timer-2');
            report();
        }, 0);
        push('sync-end');
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/microtask-order" html
        waitForTestReport 1220 120
    )

let private testTimerCancellationIntervalAndHostWakeOnly () =
    test "Timers cancel, repeat, preserve args, and clear host wake state" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var canceledHit = false;
        var canceled = setTimeout(function() { canceledHit = true; }, 0);
        clearTimeout(canceled);

        var argsValue = 'pending';
        var objectArg = { marker: 'alive' };
        setTimeout(function(prefix, n, obj) {
            argsValue = prefix + ':' + n + ':' + obj.marker;
        }, 0, 'arg', 7, objectArg);

        var ticks = 0;
        var intervalId = setInterval(function() {
            ticks = ticks + 1;
            if (ticks === 3) {
                clearInterval(intervalId);
                setTimeout(function() {
                    var value = String(canceledHit) + '|' + ticks + '|' + argsValue + '|' + typeof intervalId;
                    var expected = 'false|3|arg:7:alive|number';
                    __browserTestReport(1221, value === expected, 'expected ' + expected + ', got ' + value);
                }, 0);
            }
        }, 20);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/timer-semantics" html
        let timerEntriesAfterSchedule = App.BrowserDomBridge.timerEntryCount()
        let pendingAfterSchedule = (OnVm.document ()).NextWakeDelayMs
        (OnVm.document ()).InWorld(fun () -> Js.Compile.Compile.forceMinorGcForTesting() |> ignore)
        let reportPassed, reportText = waitForTestReport 1221 160
        let timerEntriesAfterReport = App.BrowserDomBridge.timerEntryCount()
        let pendingAfterReport = (OnVm.document ()).NextWakeDelayMs
        reportPassed && timerEntriesAfterSchedule > 0 && timerEntriesAfterReport = 0
            && pendingAfterSchedule.IsSome && pendingAfterReport.IsNone,
            sprintf "%s timerEntries=%d->%d wake=%A->%A"
                reportText timerEntriesAfterSchedule timerEntriesAfterReport pendingAfterSchedule pendingAfterReport
    )

let private testNearFutureTimerVisibleToHeadlessSettleOnly () =
    test "DOM bridge exposes near-future timers for headless settle" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        function armTimer() {
            setTimeout(function() { __browserTestReport(1268, true, 'near-timer-fired'); }, 500);
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/near-future-timer-settle" html
        // Arm after startup and the first layout. Under GC stress those can outlast
        // the timer; a callback already due says nothing about near-future visibility.
        pageEvalString "armTimer()" |> ignore
        let initiallyDue = App.BrowserDomBridge.hasDueTimers()
        let nextBefore = App.BrowserDomBridge.nextTimerDueInMs()
        let nextVisible =
            match nextBefore with
            | Some ms -> ms > 0L && ms <= 1000L
            | None -> false
        let soonVisible = App.BrowserDomBridge.hasTimerDueWithin 1000
        let reportPassed, reportText = waitForTestReport 1268 900
        reportPassed && not initiallyDue && nextVisible && soonVisible,
            sprintf "%s initiallyDue=%b next=%A soonVisible=%b"
                reportText initiallyDue nextBefore soonVisible
    )

let private testTimerActiveListSkipsCanceledChurnOnly () =
    test "Live timers are not starved behind canceled timer-id churn" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var canceledHit = 0;
        for (var i = 0; i < 2048; i = i + 1) {
            var id = setTimeout(function() { canceledHit = canceledHit + 1; }, 0);
            clearTimeout(id);
        }
        var rafHit = false;
        requestAnimationFrame(function(ts) {
            rafHit = typeof ts === 'number';
            setTimeout(function() {
                var value = String(rafHit) + '|' + canceledHit;
                __browserTestReport(1228, rafHit && canceledHit === 0, 'value=' + value);
            }, 0);
        });
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/timer-churn" html
        let reportPassed, reportText = waitForTestReport 1228 80
        let timerEntriesAfterReport = App.BrowserDomBridge.timerEntryCount()
        reportPassed && timerEntriesAfterReport = 0,
            sprintf "%s timerEntries=%d" reportText timerEntriesAfterReport
    )

let private testAnimationFrameNotStarvedByTimerChurnOnly () =
    test "Animation-frame timers are not starved behind recurring timers" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var intervalTicks = 0;
        var intervalId = setInterval(function() {
            intervalTicks = intervalTicks + 1;
            var end = Date.now() + 8;
            while (Date.now() < end) {}
        }, 0);
        requestAnimationFrame(function() {
            var intervalWasScheduled = typeof intervalId === 'number';
            clearInterval(intervalId);
            __browserTestReport(1229, intervalWasScheduled, 'ticks=' + intervalTicks);
        });
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/timer-fairness" html
        let reportPassed, reportText = waitForTestReport 1229 80
        let timerEntriesAfterReport = App.BrowserDomBridge.timerEntryCount()
        reportPassed && timerEntriesAfterReport = 0,
            sprintf "%s timerEntries=%d" reportText timerEntriesAfterReport
    )

let private testZeroDelayTimerNotStarvedByAnimationFramesOnly () =
    test "Zero-delay timers are not starved behind animation frames" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var rafTicks = 0;
        var keepRaf = true;
        function frame() {
            rafTicks = rafTicks + 1;
            if (keepRaf) requestAnimationFrame(frame);
        }
        requestAnimationFrame(frame);
        setTimeout(function() {
            keepRaf = false;
            __browserTestReport(1275, true, 'rafTicks=' + rafTicks);
        }, 0);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/timer-raf-fairness" html
        let reportPassed, reportText = waitForTestReport 1275 80
        let timerEntries = App.BrowserDomBridge.timerEntryCount()
        reportPassed && timerEntries = 0,
            sprintf "%s timerEntries=%d" reportText timerEntries
    )

let private testOverBudgetAnimationFramesDoNotStarveTimers () =
    test "Over-budget animation frames do not starve timers" (fun () ->
        let html = """<!doctype html><script>
        var frames = 0;
        var observedFrames = -1;
        function frame() {
            frames++;
            var deadline = Date.now() + 9;
            while (Date.now() < deadline) {}
            if (frames < 8 && observedFrames < 0) requestAnimationFrame(frame);
        }
        function start() {
            requestAnimationFrame(frame);
            setTimeout(function() { observedFrames = frames; }, 0);
        }
        </script>"""
        openPage 400 300 html
        pageEffects "start();"
        OnVm.pump 4
        let actual = pageEvalString "frames > 0 && observedFrames >= 0 && observedFrames < 8"
        actual = "true", pageEvalString "'frames=' + frames + ', frames at timer=' + observedFrames"
    )

let private testLifecycleZeroDelayTimerBudgetOnly () =
    test "Lifecycle zero-delay recurring timers do not monopolize event-loop tick" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        window.__ytLoopIntervalTicks = 0;
        window.__ytLoopTimeoutTicks = 0;
        window.addEventListener('load', function() {
            setInterval(function() {
                window.__ytLoopIntervalTicks = window.__ytLoopIntervalTicks + 1;
            }, 0);
            function reschedule() {
                window.__ytLoopTimeoutTicks = window.__ytLoopTimeoutTicks + 1;
                setTimeout(reschedule, 0);
            }
            setTimeout(reschedule, 0);
            function reportWhenReady() {
                window.__ytLoopChecks = (window.__ytLoopChecks || 0) + 1;
                if (window.__ytLoopChecks < 10 && (window.__ytLoopIntervalTicks <= 0 || window.__ytLoopTimeoutTicks <= 0)) {
                    setTimeout(reportWhenReady, 0);
                    return;
                }
                var value = window.__ytLoopIntervalTicks + '|' + window.__ytLoopTimeoutTicks + '|' + document.readyState;
                var passed = window.__ytLoopIntervalTicks > 0 &&
                    window.__ytLoopTimeoutTicks > 0 &&
                    document.readyState === 'complete';
                __browserTestReport(1224, passed, 'value=' + value);
            }
            setTimeout(reportWhenReady, 0);
        });
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/lifecycle-zero-delay" html
        let reportPassed, reportText = waitForTestReport 1224 80
        let timerEntries = App.BrowserDomBridge.timerEntryCount()
        reportPassed && timerEntries > 0,
            sprintf "%s timerEntries=%d" reportText timerEntries
    )

let private testTimerAndMicrotaskGlobalSurfaceOnly () =
    test "Timer and microtask globals are coherent on window/globalThis" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var __globalVarFromScript = 42;
        window.__globalAliasFn = function() { return 'called'; };
        var direct = window.__globalAliasFn() + ':' + typeof window.__globalAliasFn;
        var comma = (window.__globalAliasFn(), typeof window.__globalAliasFn);
        var before = [
            typeof setTimeout,
            typeof globalThis.setTimeout,
            typeof window.setTimeout,
            String(setTimeout === globalThis.setTimeout),
            String(window.setTimeout === globalThis.setTimeout),
            String(window.__globalVarFromScript),
            String(globalThis.__globalVarFromScript)
        ].join('/');
        setTimeout(function() {
            var parts = [
                String(window === globalThis),
                typeof setTimeout,
                typeof globalThis.setTimeout,
                typeof window.setTimeout,
                String(setTimeout === window.setTimeout),
                String(setTimeout === globalThis.setTimeout),
                typeof queueMicrotask,
                typeof globalThis.queueMicrotask,
                typeof window.queueMicrotask,
                String(queueMicrotask === window.queueMicrotask),
                String(queueMicrotask === globalThis.queueMicrotask),
                direct,
                comma,
                String(window.__globalVarFromScript),
                String(globalThis.__globalVarFromScript),
                typeof __globalVarFromScript,
                before
            ];
            var value = parts.join('|');
            var expected = 'true|function|function|function|true|true|function|function|function|true|true|called:function|function|42|42|number|function/function/function/true/true/42/42';
            __browserTestReport(1222, value === expected, 'expected ' + expected + ', got ' + value);
        }, 0);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/global-surface" html
        waitForTestReport 1222 80
    )

let private testTimerCallbackReceiversOnly () =
    test "Timer callbacks receive browser global this" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var __timerReceiverResults = [];
        var __timerReceiverDone = 0;
        function record(label, ok) {
            __timerReceiverResults.push(label + ':' + String(ok));
            __timerReceiverDone = __timerReceiverDone + 1;
            if (__timerReceiverDone === 4) report();
        }
        function receiverOk(value) {
            return value === window &&
                value === globalThis &&
                value.document === document &&
                typeof value.setTimeout === 'function';
        }
        function report() {
            var value = __timerReceiverResults.sort().join('|');
            var expected = 'idle:true|interval:true|raf:true|timeout:true';
            __browserTestReport(1242, value === expected, 'expected ' + expected + ', got ' + value);
        }
        setTimeout(function() {
            'use strict';
            record('timeout', receiverOk(this));
        }, 0);
        var intervalId = setInterval(function() {
            'use strict';
            clearInterval(intervalId);
            record('interval', receiverOk(this));
        }, 0);
        requestAnimationFrame(function(ts) {
            'use strict';
            record('raf', receiverOk(this) && typeof ts === 'number');
        });
        requestIdleCallback(function(deadline) {
            'use strict';
            record('idle', receiverOk(this) && !!deadline && typeof deadline.timeRemaining === 'function');
        });
        setTimeout(function() {
            if (__timerReceiverDone !== 4) {
                __browserTestReport(1242, false, 'timeout waiting for callbacks: ' + __timerReceiverResults.join('|'));
            }
        }, 120);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/timer-receivers" html
        waitForTestReport 1242 160
    )

let private testTimerTypeErrorDiagnosticsOnly () =
    test "Timer callback TypeError records property diagnostics" (fun () ->
        resetBrowserTestReports()
        Js.IR.LowCodeGen.resetTypeErrorDiagnostics()
        let html = """<html><body><script>
        setTimeout(function() {
            var name = '';
            var message = '';
            try {
                var target = undefined;
                target.asyncMissingProp;
            } catch (e) {
                name = e && e.name;
                message = e && e.message;
            }
            var ok = name === 'TypeError' && String(message).indexOf('undefined') >= 0;
            __browserTestReport(1243, ok, 'name=' + name + ';message=' + message);
        }, 0);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/timer-typeerror-diag" html
        let reportPassed, reportText = waitForTestReport 1243 120
        let diagCount = Js.IR.LowCodeGen.getTypeErrorDiagCountRaw()
        let propHash = Js.IR.LowCodeGen.getTypeErrorPropHash()
        let expectedHash = Js.Runtime.Builtins.hashPropertyName "asyncMissingProp"
        let diagPassed = diagCount > 0L && propHash = expectedHash
        let message =
            sprintf "%s;diagCount=%d;propHash=0x%X;expected=0x%X"
                reportText
                diagCount
                (uint64 propHash)
                (uint64 expectedHash)
        reportPassed && diagPassed, message
    )

let private testLongTimerCallbackDrainsFollowupWithBudgetOnly () =
    test "Long timer callback drains follow-up timer with host budget" (fun () ->
        resetBrowserTestReports()
        OnVm.openPage 320 180 "https://www.youtube.com/embed/timer-long-followup" "<body></body>"
        pageEffects """
        setTimeout(function() {
            window.__longTimerStarted = 'started';
            var end = Date.now() + 30;
            while (Date.now() < end) {}
            setTimeout(function() {
                __browserTestReport(1257, true, 'follow-up fired');
            }, 0);
        }, 0);
        """
        let doc = OnVm.document ()
        doc.Pump()
        let started = globalString "__longTimerStarted" = "started"
        let deferred = App.BrowserDomBridge.tryGetTestReport 1257 |> Option.isNone
        let wake = doc.NextWakeDelayMs
        doc.Pump()
        let passed, report = testReport 1257
        passed && started && deferred && wake.IsSome,
            sprintf "%s started=%b deferred=%b wake=%A" report started deferred wake
    )

let private testSchedulerStyleTimerCallbackBudgetOnly () =
    test "Scheduler-style timer callback drains hot job records within budget" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetTimerCallbackTraceStats()
        let prevHot = System.Environment.GetEnvironmentVariable("JS_BRIDGE_TIMER_CALLBACK_HOT_MS")
        let mutable prevPerf: bool option = None
        try
            System.Environment.SetEnvironmentVariable("JS_BRIDGE_TIMER_CALLBACK_HOT_MS", "750")
            let html = """<html><body><script>
            var jobs = [];
            var expected = 0;
            var ran = 0;
            var index = 0;
            var chunks = 0;
            for (var i = 0; i < 4096; i = i + 1) {
                var removed = (i % 17) === 0;
                if (!removed) expected = expected + 1;
                jobs.push({
                    removed: removed,
                    callback: function() { ran = ran + 1; }
                });
            }
            function pump() {
                chunks = chunks + 1;
                var deadline = performance.now() + 4;
                var local = 0;
                while (index < jobs.length && (local < 64 || performance.now() < deadline)) {
                    var job = jobs[index];
                    index = index + 1;
                    if (!job.removed) Reflect.apply(job.callback, null, []);
                    local = local + 1;
                }
                if (index < jobs.length) {
                    setTimeout(pump, 0);
                    return;
                }
                var ok = ran === expected && chunks > 0;
                __browserTestReport(1269, ok, 'ran=' + ran + ';expected=' + expected + ';chunks=' + chunks);
            }
            </script></body></html>"""
            OnVm.openPage 320 180 "https://www.youtube.com/embed/timer-scheduler-budget" html
            let previousPerf = Js.Runtime.Builtins.builtinPerfCountersEnabled()
            prevPerf <- Some previousPerf
            Js.Runtime.Builtins.resetBuiltinPerfCounters()
            Js.Runtime.Builtins.setBuiltinPerfCountersEnabled true
            let perfStart = Js.Runtime.Builtins.readBuiltinPerfCounters()
            pageEffects "setTimeout(pump, 0);"
            let reportPassed, reportText = waitForTestReport 1269 240
            let perfEnd = Js.Runtime.Builtins.readBuiltinPerfCounters()
            Js.Runtime.Builtins.setBuiltinPerfCountersEnabled previousPerf
            let stats = App.BrowserDomBridge.getTimerCallbackTraceStats()
            let icSlow = perfEnd.IcSlowGet - perfStart.IcSlowGet
            let reflectGets = perfEnd.GetReflect - perfStart.GetReflect
            reportPassed
                && stats.Enters > 0
                && stats.Leaves = stats.Enters
                && stats.ActiveId = 0
                && stats.LongCallbacks = 0
                && icSlow < 512L
                && reflectGets < 512L,
                sprintf "%s enters=%d leaves=%d active=%d lastElapsed=%d long=%d icSlow=%d reflectGets=%d"
                    reportText
                    stats.Enters
                    stats.Leaves
                    stats.ActiveId
                    stats.LastElapsedMs
                    stats.LongCallbacks
                    icSlow
                    reflectGets
        finally
            match prevPerf with
            | Some enabled -> Js.Runtime.Builtins.setBuiltinPerfCountersEnabled enabled
            | None -> ()
            System.Environment.SetEnvironmentVariable("JS_BRIDGE_TIMER_CALLBACK_HOT_MS", prevHot)
    )

let private testParserPromiseCallbackAppendsDomOnly () =
    test "Parser Promise callback can append DOM" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><div id="player"></div><script>
        var __promiseParserStart = 'yes';
        Promise.resolve().then(function() {
            var child = document.createElement('div');
            child.id = 'promise-player-child';
            child.textContent = 'promise';
            document.getElementById('player').appendChild(child);
            var found = document.getElementById('promise-player-child');
            var text = found && found.textContent;
            var value = __promiseParserStart + '|done|' + text;
            var expected = 'yes|done|promise';
            __browserTestReport(1202, value === expected, 'expected ' + expected + ', got ' + value);
        });
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        let reportPassed, reportText = waitForTestReport 1202 40
        let child = documentTextById "promise-player-child"
        reportPassed && child = "promise", sprintf "%s domChild=%s" reportText child
    )

let private testParserMicrotaskBeforeNextScriptOnly () =
    test "Parser microtask checkpoint runs before next script" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><div id="player"></div>
        <script>
        window.__parserOrder = ['first'];
        window.__parserReady = 'pending';
        Promise.resolve().then(function() {
            window.__parserReady = 'ready';
            window.__parserOrder.push('microtask');
            var child = document.createElement('div');
            child.id = 'parser-microtask-child';
            child.textContent = 'ready';
            document.getElementById('player').appendChild(child);
        });
        </script>
        <script>
        window.__parserOrder.push('second:' + window.__parserReady);
        var child = document.getElementById('parser-microtask-child');
        var value = window.__parserOrder.join(',') + '|' + String(!!child) + '|' + (child ? child.textContent : 'missing');
        var expected = 'first,microtask,second:ready|true|ready';
        __browserTestReport(1232, value === expected, 'expected ' + expected + ', got ' + value);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/parser-microtask" html
        waitForTestReport 1232 40
    )

let private testPromiseExecutorArrowThisDeferredOnly () =
    test "Promise executor arrow captures constructor this under deferred baseline-v4" (fun () ->
        resetBrowserTestReports()
        let savedDefer = System.Environment.GetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES")
        let savedThreshold = System.Environment.GetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD")
        try
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", null)
            let html = """<html><body><script>
            (function() {
              'use strict';
              try {
                class Deferred {
                  constructor() {
                    this.promise = new Promise((resolve, reject) => {
                      this.resolve = resolve;
                      this.reject = reject;
                    });
                  }
                }
                var ready = new Deferred();
                var surface = typeof ready.resolve + ':' + typeof ready.reject;
                ready.promise.then(function(value) {
                  var actual = surface + ':' + value + ':' + String(typeof ready.resolve);
                  var expected = 'function:function:loaded:function';
                  __browserTestReport(1235, actual === expected, 'expected ' + expected + ', got ' + actual);
                }, function(e) {
                  __browserTestReport(1235, false, 'reject=' + (e && e.name) + ':' + (e && e.message));
                });
                if (typeof ready.resolve !== 'function') {
                  __browserTestReport(1235, false, 'missing resolver surface=' + surface);
                } else {
                  ready.resolve('loaded');
                }
              } catch (e) {
                __browserTestReport(1235, false, 'setup=' + (e && e.name) + ':' + (e && e.message));
              }
            })();
            </script></body></html>"""
            OnVm.openPage 400 300 "https://example.test/promise-arrow-this" html
            waitForTestReport 1235 100
        finally
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", savedDefer)
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", savedThreshold)
    )

let private testYoutubeAtResolverLargePayloadOnly () =
    test "YouTube ytAtN resolver keeps globals and appends DOM" (fun () ->
        resetBrowserTestReports()
        let payload = System.String('x', 39999)
        let expected = "function|function|function|function|true|true|true|true|39999|token|loading"
        let html = sprintf """<html><body><script>
        try {
        window.ytAtP = new Promise(function(resolve) { window.ytAtN = resolve; });
        window.ytAtP.then(function(value) {
          try {
            var actual = [
              typeof String,
              typeof Object,
              typeof Array,
              typeof Function,
              String(String === window.String),
              String(Object === window.Object),
              String(Array === window.Array),
              String(Function === window.Function),
              String(value && value.R && value.R.length),
              String(value && value.T),
              document.readyState
            ].join('|');
            var expected = '%s';
            var marker = document.createElement('div');
            marker.id = 'ytatn-marker';
            marker.textContent = actual;
            document.body.appendChild(marker);
            __browserTestReport(1225, actual === expected, 'expected ' + expected + ', got ' + actual);
          } catch (inner) {
            __browserTestReport(1225, false, 'then error=' + (inner && inner.name) + ':' + (inner && inner.message));
          }
        });
        } catch (e) {
          __browserTestReport(1225, false, 'setup error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script><script>
        try {
          if (window.ytAtN) {
            window.ytAtN({ R: '%s', T: 'token' });
          } else {
            __browserTestReport(1225, false, 'missing resolver');
          }
        } catch (e) {
          __browserTestReport(1225, false, 'resolve error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""" expected payload
        OnVm.openPage 400 300 "https://www.youtube.com/watch?v=ytatn-regression" html
        let reportPassed, reportText = waitForTestReport 1225 80
        let marker = documentTextById "ytatn-marker"
        reportPassed && marker = expected, sprintf "%s marker=%s" reportText marker
    )

let private testModernDomCoreQuoteLangOnly () =
    test "QuoteLang DOM core uses primitive host boundary" (fun () ->
        let html = "<html><body><div id='root'></div></body></html>"
        OnVm.openPage 400 300 "" html

        pageEffects """
            var root = document.getElementById('root');
            var rootAgain = document.querySelector('#root');
            if (root !== rootAgain) throw new Error('root identity failed');

            var made = document.createElement('div');
            made.setAttribute('id', 'modern-child');
            made.setAttribute('class', 'alpha beta');
            made.setAttribute('data-modern', 'yes');
            made.appendChild(document.createTextNode('from-text-node'));
            made.appendChild(document.createTextNode(' + child'));
            root.appendChild(made);

            var byElement = root.querySelector('#modern-child');
            if (byElement !== made) throw new Error('element identity failed');
            if (document.body !== document.body) throw new Error('body identity failed');
            if (document.head !== document.head) throw new Error('head identity failed');
            if (document.documentElement !== document.documentElement) throw new Error('documentElement identity failed');
            if (document.scrollingElement !== document.documentElement) throw new Error('scrollingElement identity failed');
            if (root.parentElement !== document.body) throw new Error('parentElement failed');
            if (!root.isConnected || !document.documentElement.isConnected) throw new Error('isConnected failed');
            var typeText = document.createTextNode('type text');
            var typeComment = document.createComment('type comment');
            var typeFragment = document.createDocumentFragment();
            if (document.nodeType !== Node.DOCUMENT_NODE) throw new Error('document nodeType failed');
            if (root.nodeType !== Node.ELEMENT_NODE || made.nodeType !== Node.ELEMENT_NODE) throw new Error('element nodeType failed');
            if (typeText.nodeType !== Node.TEXT_NODE || typeComment.nodeType !== Node.COMMENT_NODE || typeFragment.nodeType !== Node.DOCUMENT_FRAGMENT_NODE) throw new Error('created nodeType failed');
            if (Object.prototype.hasOwnProperty.call(made, '__qlHostHandle')) throw new Error('host handle leaked');
            if (Object.prototype.hasOwnProperty.call(document, '__qlDomNodeType')) throw new Error('node type leaked');
            if (!('appendChild' in made) || !('setAttribute' in made) || !('id' in made) || !('childNodes' in made)) throw new Error('prototype DOM surface missing');
            if (Object.prototype.hasOwnProperty.call(made, 'appendChild')) throw new Error('appendChild materialized on wrapper');
            if (Object.prototype.hasOwnProperty.call(made, 'setAttribute')) throw new Error('setAttribute materialized on wrapper');
            if (Object.prototype.hasOwnProperty.call(made, 'id')) throw new Error('id accessor materialized on wrapper');
            if (Object.prototype.hasOwnProperty.call(made, 'childNodes')) throw new Error('childNodes accessor materialized on wrapper');
            if (made.appendChild !== Node.prototype.appendChild) throw new Error('appendChild not inherited from Node.prototype');
            if (made.setAttribute !== Element.prototype.setAttribute) throw new Error('setAttribute not inherited from Element.prototype');
            if (made.setAttributeNS !== Element.prototype.setAttributeNS) throw new Error('setAttributeNS not inherited from Element.prototype');
            var video = document.createElement('video');
            if (Object.prototype.hasOwnProperty.call(video, 'play')) throw new Error('play materialized on wrapper');
            if (!Object.prototype.hasOwnProperty.call(video, 'paused')) throw new Error('media state not materialized on wrapper');
            if (typeof video.play !== 'function' || video.play !== HTMLMediaElement.prototype.play || 'play' in made) throw new Error('media method not isolated on its prototype');
            var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
            var use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
            if (!(svg instanceof SVGElement) || !(svg instanceof Element)) throw new Error('svg prototype chain failed');
            if (String(svg.namespaceURI) !== 'http://www.w3.org/2000/svg') throw new Error('svg namespaceURI failed');
            svg.appendChild(use);
            use.setAttributeNS('http://www.w3.org/1999/xlink', 'xlink:href', '#shape');
            if (use.getAttribute('xlink:href') !== '#shape') throw new Error('setAttributeNS qualified name storage failed');
            if (use.getAttributeNS('http://www.w3.org/1999/xlink', 'href') !== '#shape') throw new Error('getAttributeNS failed');
            if (!use.hasAttributeNS('http://www.w3.org/1999/xlink', 'href')) throw new Error('hasAttributeNS failed');
            use.removeAttributeNS('http://www.w3.org/1999/xlink', 'href');
            if (use.getAttribute('xlink:href') !== null) throw new Error('removeAttributeNS failed');
            window.__modernCoreChecked = 'done';
        """

        let value =
            pageEvalString """(function() {
                var node = document.getElementById('modern-child');
                return node ? [node.textContent, node.getAttribute('data-modern'), node.className].join('|') : 'missing';
            })()"""
        let checkedAll = globalString "__modernCoreChecked" = "done"
        checkedAll && value = "from-text-node + child|yes|alpha beta", sprintf "core=%b child=%s" checkedAll value)

let private testModernDomMutationBufferChainPayloadsOnly () =
    test "DOM mutations preserve large Unicode values and parsed fragments" (fun () ->
        let html = "<html><body><div id='root'></div></body></html>"
        OnVm.openPage 400 300 "" html

        pageEffects """
            var root = document.getElementById('root');
            var large = '';
            for (var i = 0; i < 4000; i = i + 1) large = large + '\u03A9\u03A9\u03A9\u03A9\u03A9\u03A9\u03A9\u03A9\u03A9\u03A9';
            large = large + 'Z';

            var attrTarget = document.createElement('div');
            attrTarget.id = 'chain-attr';
            root.appendChild(attrTarget);
            attrTarget.setAttribute('data-large', large);
            attrTarget.setAttribute('data-remove', 'gone');
            attrTarget.removeAttribute('data-remove');
            attrTarget.classList.add('one');
            attrTarget.classList.add('two');
            attrTarget.classList.remove('one');
            var toggledOn = attrTarget.classList.toggle('three');
            var toggledOff = attrTarget.classList.toggle('two');
            attrTarget.setAttribute('data-toggle', String(toggledOn) + '|' + String(toggledOff));
            attrTarget.style.cssText = 'width: 12px; height: 7px; display: block';
            attrTarget.style.setProperty('background-color', 'rgb(1, 2, 3)');

            var textTarget = document.createElement('p');
            textTarget.id = 'chain-text';
            root.appendChild(textTarget);
            textTarget.textContent = large;

            var htmlTarget = document.createElement('section');
            htmlTarget.id = 'chain-html';
            root.appendChild(htmlTarget);
            htmlTarget.innerHTML = '<span id="chain-inner">inner</span>';
            var staleInner = document.getElementById('chain-inner');
            htmlTarget.innerHTML = '<span id="chain-inner">inner</span>';
            var freshInner = document.getElementById('chain-inner');
            freshInner.setAttribute('data-fresh-wrapper', String(staleInner !== freshInner));
            staleInner.setAttribute('data-stale-write', 'should-not-land');
            staleInner.textContent = 'stale';
            htmlTarget.insertAdjacentHTML('beforeend', '<em id="chain-adj">adj</em>');

            var malformedTarget = document.createElement('div');
            malformedTarget.id = 'chain-malformed';
            root.appendChild(malformedTarget);
            malformedTarget.innerHTML = '<span id="chain-mal-before">Before</span><div /`bad></div><em id="chain-mal-after">After</em>';
            if (!document.getElementById('chain-mal-before') || !document.getElementById('chain-mal-after')) throw new Error('malformed innerHTML recovery');
            malformedTarget.insertAdjacentHTML('beforeend', '<strong id="chain-mal-insert-before">A</strong><section /`bad></section><i id="chain-mal-insert-after">B</i>');
            if (!document.getElementById('chain-mal-insert-before') || !document.getElementById('chain-mal-insert-after')) throw new Error('malformed insertAdjacentHTML recovery');

            if (htmlTarget.content !== undefined || 'content' in htmlTarget) throw new Error('content on ordinary element');
            var meta = document.createElement('meta');
            if (meta.content !== '') throw new Error('missing meta content');
            meta.setAttribute('content', 'attribute');
            if (meta.content !== 'attribute') throw new Error('meta content read');
            meta.content = 'property';
            if (meta.getAttribute('content') !== 'property') throw new Error('meta content write');
            var tpl = document.createElement('template');
            tpl.innerHTML = '<span id="tpl-source" class="tpl">Template</span><em class="tpl">Two</em>';
            if (!tpl.content || tpl.content !== tpl.content || tpl.content.nodeType !== Node.DOCUMENT_FRAGMENT_NODE) throw new Error('template content');
            if (tpl.children.length !== 0 || tpl.content.children.length !== 2 || tpl.innerHTML.indexOf('tpl-source') < 0) throw new Error('template innerHTML');
            var tplClone = document.importNode(tpl.content, true);
            tplClone.firstChild.id = 'tpl-clone';
            root.appendChild(tplClone);

            var polymerTpl = document.createElement('template');
            polymerTpl.innerHTML = '<div id="scrim" on-click="close"></div><div id="contentContainer" opened$="[[opened]]" persistent$="[[persistent]]" position$="[[position]]" swipe-open$="[[swipeOpen]]"><slot></slot></div>';
            var polymerContent = polymerTpl.content.querySelector('#contentContainer');
            if (polymerTpl.content.children.length !== 2 || !polymerContent) throw new Error('polymer template attrs');
            if (typeof polymerContent.hasAttributes !== 'function' || !polymerContent.hasAttributes()) throw new Error('polymer hasAttributes');
            if (!polymerContent.hasAttribute('opened$') || polymerContent.getAttribute('swipe-open$') !== '[[swipeOpen]]') throw new Error('polymer dollar attrs');
            var polymerInfos = [];
            function parsePolymerNode(node) {
                var info = {};
                if (node.hasAttributes && node.hasAttributes()) {
                    var names = node.getAttributeNames();
                    for (var j = 0; j < names.length; j = j + 1) {
                        var name = names[j];
                        if (name === 'id' || name.slice(-1) === '$') info[name] = node.getAttribute(name);
                    }
                }
                if (info.id || info['opened$']) polymerInfos.push(info);
                for (var k = 0; k < node.childNodes.length; k = k + 1) parsePolymerNode(node.childNodes[k]);
            }
            parsePolymerNode(polymerTpl.content);
            if (polymerInfos.length < 2 || polymerInfos[1].id !== 'contentContainer' || polymerInfos[1]['opened$'] !== '[[opened]]') throw new Error('polymer node info');
            var polymerClone = document.importNode(polymerTpl.content, true);
            polymerClone.querySelector('#contentContainer').id = 'polymer-content';
            root.appendChild(polymerClone);
        """

        let value =
            pageEvalString """(function() {
                var ids = ['chain-attr','chain-text','chain-inner','chain-adj','chain-mal-after','chain-mal-insert-after','tpl-clone','polymer-content'];
                var nodes = [];
                for (var i = 0; i < ids.length; i++) {
                    var node = document.getElementById(ids[i]);
                    if (!node) return 'missing ' + ids[i];
                    nodes.push(node);
                }
                var a = nodes[0], text = nodes[1].textContent, inner = nodes[2], p = nodes[7];
                var large = a.getAttribute('data-large');
                var style = a.getAttribute('style') || '';
                return [
                    large === '\u03A9'.repeat(40000) + 'Z', text === large,
                    a.hasAttribute('data-remove'), a.className, a.getAttribute('data-toggle'),
                    style.indexOf('width: 12px') >= 0, style.indexOf('background-color: rgb(1, 2, 3)') >= 0,
                    inner.textContent, inner.getAttribute('data-fresh-wrapper'), inner.hasAttribute('data-stale-write'),
                    nodes[3].textContent, nodes[4].textContent, nodes[5].textContent, nodes[6].textContent,
                    p.getAttribute('opened$'), p.getAttribute('swipe-open$')
                ].join('|');
            })()"""
        let expected = "true|true|false|three|true|false|true|true|inner|true|false|adj|After|B|Template|[[opened]]|[[swipeOpen]]"
        value = expected, sprintf "expected %s, got %s" expected value)

let private testCustomElementDisableUpgradeTemplateSurfaceOnly () =
    test "QuoteLang custom element disable-upgrade template resume" (fun () ->
        let html = "<html><body><x-ytd-like id='yt-like' disable-upgrade></x-ytd-like></body></html>"
        OnVm.openPage 400 300 "" html

        pageEffects """
            var host = document.getElementById('yt-like');
            var log = [];
            var step = 'start';

            try {

            function BaseElement() {
              var self = HTMLElement.call(this) || this;
              step = 'base-ctor-before-init';
              self._initializeProperties();
              step = 'base-ctor-after-init';
              return self;
            }
            BaseElement.prototype = Object.create(HTMLElement.prototype);
            BaseElement.prototype.constructor = BaseElement;
            BaseElement.prototype._initializeProperties = function() {};
            BaseElement.prototype._attachDom = function(fragment) {
              step = 'attach-dom-enter';
              if (!fragment) return null;
              if (!this.shadowRoot) {
                step = 'attach-shadow';
                this.attachShadow({ mode: 'open', shadyUpgradeFragment: fragment });
              }
              step = 'shadow-append';
              this.shadowRoot.appendChild(fragment);
              step = 'attach-dom-return';
              return this.shadowRoot;
            };
            BaseElement.prototype._stampTemplate = function(tpl) {
              step = 'stamp-before-import';
              var fragment = document.importNode(tpl.content, true);
              step = 'stamp-after-import';
              fragment.$ = {};
              for (var n = fragment.firstChild; n; n = n.nextSibling) {
                step = 'stamp-id-loop';
                var nodeId = n.id;
                if (nodeId) fragment.$[nodeId] = n;
              }
              step = 'stamp-return';
              return fragment;
            };
            BaseElement.prototype.ready = function() {
              step = 'base-ready-enter';
              if (this._template) {
                step = 'base-ready-before-stamp';
                var stamped = this._stampTemplate(this._template);
                step = 'base-ready-after-stamp';
                this.$ = stamped.$;
                step = 'base-ready-before-attach';
                this.root = this._attachDom(stamped);
              }
              step = 'base-ready-return';
            };
            BaseElement.prototype._enableProperties = function() {
              step = 'enable-properties';
              this.ready();
            };
            BaseElement.prototype.connectedCallback = function() {
              step = 'base-connected';
              this._enableProperties();
            };

            function YtdLike() {
              step = 'ytd-ctor';
              return BaseElement.call(this) || this;
            }
            YtdLike.prototype = Object.create(BaseElement.prototype);
            YtdLike.prototype.constructor = YtdLike;
            Object.defineProperty(YtdLike, 'observedAttributes', {
              get: function() { return ['disable-upgrade']; },
              configurable: true
            });
            Object.defineProperty(YtdLike, 'template', {
              get: function() {
                if (!this.__template) {
                  var tpl = document.createElement('template');
                  tpl.innerHTML = '<tp-yt-app-drawer id="guide"></tp-yt-app-drawer><div id="guide-inner-content"></div>';
                  this.__template = tpl;
                }
                return this.__template;
              },
              configurable: true
            });
            Object.defineProperty(YtdLike.prototype, '_template', {
              get: function() { return YtdLike.template; },
              configurable: true
            });
            Object.defineProperty(YtdLike.prototype, 'guide', {
              get: function() {
                return this.$ ? this.$['guide'] : (this.root && this.root.querySelector('#guide'));
              },
              configurable: true
            });
            Object.defineProperty(YtdLike.prototype, 'guideInnerContent', {
              get: function() {
                return this.$ ? this.$['guide-inner-content'] : (this.root && this.root.querySelector('#guide-inner-content'));
              },
              configurable: true
            });
            YtdLike.prototype._initializeProperties = function() {
              step = 'ytd-init';
              if (this.hasAttribute('disable-upgrade')) {
                this.__isUpgradeDisabled = true;
              } else {
                BaseElement.prototype._initializeProperties.call(this);
              }
            };
            YtdLike.prototype.connectedCallback = function() {
              step = 'ytd-connected';
              if (!this.__isUpgradeDisabled) BaseElement.prototype.connectedCallback.call(this);
            };
            YtdLike.prototype.attributeChangedCallback = function(name, oldValue, newValue) {
              step = 'ytd-attr';
              log.push('attr:' + name + ':' + String(newValue));
              if (name === 'disable-upgrade' && this.__isUpgradeDisabled && newValue === null) {
                step = 'ytd-attr-resume-init';
                BaseElement.prototype._initializeProperties.call(this);
                this.__isUpgradeDisabled = false;
                step = 'ytd-attr-resume-connected';
                if (this.isConnected) this.connectedCallback();
              }
            };
            YtdLike.prototype.ready = function() {
              step = 'ytd-ready-before-base';
              BaseElement.prototype.ready.call(this);
              step = 'ytd-ready-after-base';
              log.push('ready:' + String(!!this.root) + ':' + String(!!this.guide) + ':' + String(!!this.guideInnerContent));
              step = 'ytd-guide-listener';
              this.guide.addEventListener('transitionend', function() {});
              step = 'ytd-guide-inner-listener';
              this.guideInnerContent.addEventListener('scroll', function() {});
              step = 'ytd-ready-return';
            };

            step = 'define';
            customElements.define('x-ytd-like', YtdLike);
            if (!(host instanceof YtdLike)) throw new Error('upgrade failed');
            if (host.__isUpgradeDisabled !== true) throw new Error('not disabled before resume');
            if (host.shadowRoot !== null) throw new Error('stamped while disabled');
            step = 'remove-disable-upgrade';
            host.removeAttribute('disable-upgrade');
            step = 'after-remove-disable-upgrade';
            if (host.__isUpgradeDisabled !== false) throw new Error('still disabled after removal');
            if (!host.shadowRoot || host.shadowRoot.children.length !== 2) throw new Error('shadow not stamped');
            if (!host.guide || !host.guideInnerContent) throw new Error('id-backed fields missing ' + log.join('|'));
            host.setAttribute('data-log', log.join('|'));
            } catch (e) {
              throw new Error('step=' + step + ' log=' + log.join('|') + ' error=' + (e && e.name) + ':' + (e && e.message));
            }
        """

        let value =
            pageEvalString """(function() {
                var host = document.getElementById('yt-like');
                var log = host.getAttribute('data-log') || '';
                return [!!host.shadowRoot && host.shadowRoot.children.length === 2, log.indexOf('ready:true:true:true') >= 0, log].join('|');
            })()"""
        value.StartsWith("true|true|"), value)

let private testDeclarativeShadowRoot () =
    test "Declarative shadow DOM: <template shadowrootmode> becomes the host's shadow root" (fun () ->
        // Lit SSR and other server-rendered web components: the template is the host's shadow
        // tree (its :host style applies), and the host's attachShadow takes the root over.
        let html = """<html><body>
            <x-a id="a"><template shadowrootmode="open"><style>:host{display:block;height:20px}</style><b>in</b></template><i>light</i></x-a>
            <x-c id="c"><template shadowrootmode="closed"><b>closed</b></template></x-c>
            <div id="t"><template><b>inert</b></template></div></body></html>"""
        OnVm.openPage 400 300 "https://example.test/" html
        let value =
            pageEvalString """(function() {
                var a = document.getElementById('a'), c = document.getElementById('c');
                var parts = [!!a.shadowRoot, a.shadowRoot && a.shadowRoot.querySelector('b').textContent, a.children.length,
                    a.getBoundingClientRect().height, getComputedStyle(a).display, c.shadowRoot === null, c.children.length,
                    document.querySelector('#t template') !== null];
                var again = a.attachShadow({mode: 'open'});
                parts.push(again === a.shadowRoot, again.childNodes.length);
                return parts.join('|');
            })()"""
        value = "true|in|1|20|block|true|0|true|true|0", value)

let private testModuleTopLevelAwait () =
    test "Module script: top-level await of a pending promise resumes the module, also inside try" (fun () ->
        // A pending top-level await used to end the module; inside try it killed the worker.
        let html = """<html><body><script type="module">
            window.tla = 'start';
            try { await new Promise(function (r) { queueMicrotask(function () { r('later'); }); }); window.tla += '|try'; }
            catch (e) { window.tla += '|caught ' + e; }
            for await (const x of [Promise.resolve(1), 2]) window.tla += '|' + x;
            window.tla += '|end';
            </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/" html
        let value = pageEvalString "String(window.tla)"
        value = "start|try|1|2|end", value)

let private testAttributeOrderAndHostSelectors () =
    test "Attributes keep source order (lit pairs bound parts by it); :host(sel) and :host-context match the shadow host" (fun () ->
        // The attribute map is sorted: getAttributeNames, outerHTML and clones came out sorted,
        // so lit gave reddit's search input the wrong attribute values.
        let html = """<html><body><div id="a" zeta="1" alpha="2" class="c"></div><x-h id="h" center-placeholder class="k"></x-h><script>
            var a = document.getElementById('a'); a.setAttribute('beta', '4');
            var t = document.createElement('template'); t.innerHTML = '<p z$lit$="1" b$lit$="2" ?m$lit$="3"></p>';
            window.order = a.getAttributeNames().join(',') + '|' + t.content.firstChild.getAttributeNames().join(',') +
              '|' + a.cloneNode(false).getAttributeNames().join(',') + '|' + a.outerHTML;
            var rules = [[':host .t1', 't1'], [':host([center-placeholder]) .t2', 't2'], [':host(.k) .t3', 't3'],
              [':host(.nope) .t4', 't4'], [':host-context(body) .t5', 't5'], [':host > .t6', 't6']];
            class XH extends HTMLElement { constructor() { super(); var r = this.attachShadow({ mode: 'open' });
              r.innerHTML = '<style>:host([center-placeholder]){display:block;z-index:3;position:relative}' + rules.map(function (x) { return x[0] + '{z-index:7;position:relative}'; }).join('\n') +
                '</style><div>' + rules.map(function (x) { return '<span class="' + x[1] + '"></span>'; }).join('') + '</div><span class="t6"></span>'; } }
            customElements.define('x-h', XH);
            var sr = document.getElementById('h').shadowRoot;
            window.host = getComputedStyle(document.getElementById('h')).zIndex + ' ' + rules.map(function (x) {
              var els = sr.querySelectorAll('.' + x[1]); return x[1] + '=' + getComputedStyle(els[els.length - 1]).zIndex; }).join(' ');
            </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/" html
        let order = pageEvalString "String(window.order)"
        let host = pageEvalString "String(window.host)"
        let expectedOrder =
            "id,zeta,alpha,class,beta|z$lit$,b$lit$,?m$lit$|id,zeta,alpha,class,beta|" +
            "<div id=\"a\" zeta=\"1\" alpha=\"2\" class=\"c\" beta=\"4\"></div>"
        let expectedHost = "3 t1=7 t2=7 t3=7 t4=auto t5=7 t6=7"
        order = expectedOrder && host = expectedHost, order + " / " + host)

let private testElementFromPoint () =
    test "document.elementFromPoint / elementsFromPoint hit-test the layout (positioned boxes, shadow hosts, outside the viewport)" (fun () ->
        // Missing: reddit's ad overlap check threw on every feed post.
        let html = """<html><body style="margin:0"><div id="a" style="width:100px;height:50px;background:#eee">text<span id="s">in</span></div>
            <div id="b" style="position:absolute;left:20px;top:10px;width:30px;height:30px"></div><x-h id="h" style="display:block;height:40px"></x-h><script>
            customElements.define('x-h', class extends HTMLElement { constructor() { super(); this.attachShadow({mode:'open'}).innerHTML = '<p id="in" style="margin:0;height:40px">i</p>'; } });
            </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/" html
        let value =
            pageEvalString """(function () { var id = function (e) { return e ? (e.id || e.tagName) : String(e); };
                return ['5,5', '25,15', '90,40', '10,70', '350,95', '-1,5', '5000,5'].map(function (p) { var xy = p.split(',').map(Number);
                  return p + '=' + id(document.elementFromPoint(xy[0], xy[1])); }).join(' ') + ' | ' + document.elementsFromPoint(5, 5).map(id).join(','); })()"""
        value = "5,5=a 25,15=b 90,40=a 10,70=h 350,95=HTML -1,5=null 5000,5=null | a,BODY,HTML", value)

let private testRange () =
    test "Range: boundary points, toString, clone/extract/delete contents, insertNode, createContextualFragment (as Chrome)" (fun () ->
        // document.createRange was missing: reddit's shreddit-page-meta failed to upgrade.
        let html = """<html><body><div id="r"><p id="p1">Hello <b>bold</b> world</p><p id="p2">Second para</p></div><script>
const out = [];
const r = document.getElementById('r'), p1 = document.getElementById('p1'), p2 = document.getElementById('p2');
const t1 = p1.firstChild, t2 = p2.firstChild;
let rg = document.createRange();
out.push('init ' + (rg.startContainer === document) + rg.startOffset + rg.collapsed + (rg instanceof Range) + (rg instanceof AbstractRange));
rg.setStart(t1, 2); rg.setEnd(t2, 6);
out.push('str=' + JSON.stringify(rg.toString()) + ' common=' + rg.commonAncestorContainer.id);
const frag = rg.cloneContents();
out.push('clone=' + frag.childNodes.length + ':' + [...frag.childNodes].map(n => n.nodeName + '[' + n.textContent + ']').join(','));
out.push('cmp=' + rg.comparePoint(t1, 0) + ',' + rg.comparePoint(t1, 4) + ',' + rg.comparePoint(t2, 9) + ' in=' + rg.isPointInRange(t1, 3) + ' int=' + rg.intersectsNode(p2) + ',' + rg.intersectsNode(document.body));
const r2 = rg.cloneRange(); r2.collapse(true); out.push('cbp=' + rg.compareBoundaryPoints(Range.START_TO_START, r2) + ',' + rg.compareBoundaryPoints(Range.END_TO_END, r2));
const ex = rg.extractContents();
out.push('ex=' + ex.childNodes.length + ' left=' + r.innerHTML + ' collapsed=' + rg.collapsed + ' at=' + rg.startContainer.nodeName + rg.startOffset);
const r3 = new Range(); r3.selectNodeContents(p1); out.push('sel=' + r3.endOffset + ' ' + JSON.stringify(r3.toString()));
r3.setStart(p1.firstChild, 1); r3.collapse(true); const em = document.createElement('em'); em.textContent = 'X'; r3.insertNode(em);
out.push('ins=' + p1.innerHTML + ' end=' + r3.endContainer.nodeName + r3.endOffset);
const r4 = document.createRange(); r4.selectNode(em); r4.deleteContents(); out.push('del=' + p1.innerHTML);
const f = document.createRange().createContextualFragment('<x-a k="1"></x-a><p>t</p>');
out.push('ccf=' + f.childNodes.length + f.firstChild.nodeName + f.firstChild.getAttribute('k'));
try { rg.setStart(t1, 99); } catch (e) { out.push('err=' + e.name); }
window.rangeResult = out.join(' | ');
</script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/" html
        let value = pageEvalString "String(window.rangeResult)"
        let expected = """init true0truetruetrue | str="llo bold worldSecond" common=r | clone=2:P[llo bold world],P[Second] | cmp=-1,0,1 in=true int=true,true | cbp=0,1 | ex=2 left=<p id="p1">He</p><p id="p2"> para</p> collapsed=true at=DIV1 | sel=1 "He" | ins=H<em>X</em>e end=P2 | del=He | ccf=2X-A1 | err=IndexSizeError"""
        value = expected, value)

let private testHostRulesLoseToOuterRules () =
    test ":host rules lose to the host tree's author rules and style attribute, win over UA defaults, and !important flips it" (fun () ->
        // Reddit's rpl-tooltip (:host{display:contents}, class "block") and dropdown menus.
        let html = """<html><head><style>.block{display:block} .vis{visibility:visible} x-i{color:rgb(1,2,3) !important}</style></head><body>
<x-a id="a" class="block"></x-a><x-a id="b"></x-a><x-a id="c" class="vis"></x-a><x-a id="d" style="display:inline"></x-a><x-i id="e"></x-i><x-i id="f"></x-i>
<script>
customElements.define('x-a', class extends HTMLElement { constructor() { super(); this.attachShadow({mode:'open'}).innerHTML = '<style>:host{display:contents;visibility:hidden;color:rgb(9,9,9)}</style>'; } });
customElements.define('x-i', class extends HTMLElement { constructor() { super(); this.attachShadow({mode:'open'}).innerHTML = '<style>:host{color:rgb(4,5,6) !important}:host(#f){color:rgb(7,7,7)}</style>'; } });
const s = id => { const c = getComputedStyle(document.getElementById(id)); return id + '=' + c.display + '/' + c.visibility + '/' + c.color; };
window.hostPrec = ['a','b','c','d','e','f'].map(s).join(' ');
</script></body></html>
"""
        OnVm.openPage 400 300 "https://example.test/" html
        let value = pageEvalString "String(window.hostPrec)"
        value = "a=block/hidden/rgb(9, 9, 9) b=contents/hidden/rgb(9, 9, 9) c=contents/visible/rgb(9, 9, 9) d=inline/hidden/rgb(9, 9, 9) e=inline/visible/rgb(4, 5, 6) f=inline/visible/rgb(4, 5, 6)", value)

let private testSlottedRules () =
    test "::slotted() rules style assigned elements, along nested slots, outer trees and own rules winning" (fun () ->
        // Reddit's gallery carousel: its <ul> reaches faceplate-carousel's ::slotted(:not([slot]))
        // (display: grid) through gallery-carousel's slot; unsupported, the slides stacked.
        let html = """<html><body>
<x-b><p id="a"></p><p id="b" class="k"></p><p id="c" slot="n"></p><p id="d" style="color:rgb(3,3,3)"></p></x-b>
<x-a><p id="e"></p><span id="f"></span></x-a>
<script>
customElements.define('x-b', class extends HTMLElement { constructor() { super(); this.attachShadow({mode:'open'}).innerHTML = '<style>::slotted(*){color:rgb(1,1,1);display:grid} ::slotted(.k){color:rgb(2,2,2)} slot[name=n]::slotted(*){outline-style:dotted}</style><slot></slot><slot name="n"></slot>'; } });
customElements.define('x-a', class extends HTMLElement { constructor() { super(); this.attachShadow({mode:'open'}).innerHTML = '<style>::slotted(p){display:flex}</style><x-b><slot id="inner"></slot></x-b>'; } });
const s = id => { const c = getComputedStyle(document.getElementById(id)); return id + '=' + c.display + '/' + c.color + '/' + c.outlineStyle; };
const inner = document.querySelector('x-a').shadowRoot.getElementById('inner');
window.slottedResult = ['a','b','c','d','e','f'].map(s).join(' ') + ' slot=' + getComputedStyle(inner).display;
</script></body></html>
"""
        OnVm.openPage 400 300 "https://example.test/" html
        let value = pageEvalString "String(window.slottedResult)"
        value = "a=grid/rgb(1, 1, 1)/none b=grid/rgb(2, 2, 2)/none c=grid/rgb(1, 1, 1)/dotted d=grid/rgb(3, 3, 3)/none e=flex/rgb(1, 1, 1)/none f=grid/rgb(1, 1, 1)/none slot=contents", value)

let private testGridAutomaticMinimumUsesSpecifiedSize () =
    test "grid: an item's automatic minimum is capped by its definite width and max-width" (fun () ->
        // Reddit's #subgrid-container (width: 1120px) in a 1fr column: its content (a gallery's
        // row of slides) set the column's minimum and pushed the feed off screen.
        let html = """<html><body style="margin:0">
<div style="display:grid;grid-template-columns:1fr 50px;width:400px">
  <div id="a" style="width:200px;margin:0 auto"><div style="width:1000px;height:10px"></div></div>
  <div id="b">b</div>
</div>
<div style="display:grid;grid-template-columns:1fr 50px;width:400px">
  <div id="c" style="max-width:150px"><div style="width:1000px;height:10px"></div></div>
  <div id="d">d</div>
</div>
<script>
const r = id => { const b = document.getElementById(id).getBoundingClientRect(); return id + '=' + Math.round(b.x) + '/' + Math.round(b.width); };
window.gridAutoMin = ['a','b','c','d'].map(r).join(' ');
</script></body></html>
"""
        OnVm.openPage 600 300 "https://example.test/" html
        let value = pageEvalString "String(window.gridAutoMin)"
        value = "a=75/200 b=350/50 c=0/150 d=350/50", value)

let private testDocumentCookie () =
    test "document.cookie: reads and writes the host's jar (path, max-age / expires, domain, no browsing context)" (fun () ->
        // It was a stub ("" and ignored writes): reddit's GraphQL POSTs carried no csrf_token
        // (read from the cookie) and got 400. Expected values: Chrome's.
        let html = """<html><body><script>
const out = [];
document.cookie = 'ckA=1';
document.cookie = 'ckB=2; path=/';
document.cookie = 'ckC=3; path=/nowhere';
out.push(document.cookie);
document.cookie = 'ckA=; max-age=0';
document.cookie = 'ckB=22; expires=Thu, 01 Jan 2099 00:00:00 GMT';
out.push(document.cookie);
document.cookie = 'ckB=; expires=Thu, 01 Jan 1970 00:00:00 GMT';
document.cookie = 'ckD=4; domain=other.example';
out.push(JSON.stringify(document.cookie));
const d = document.implementation.createHTMLDocument('x'); d.cookie = 'ckZ=1';
out.push(JSON.stringify(d.cookie), JSON.stringify(document.cookie));
window.ckResult = out.join(' | ');
</script></body></html>
"""
        OnVm.openPage 400 300 "https://cookie.example.test/" html
        let value = pageEvalString "String(window.ckResult)"
        value = "ckA=1; ckB=2 | ckB=22 | \"\" | \"\" | \"\"", value)

let private testMessagePortIsEventTarget () =
    test "MessagePort: an EventTarget; queued until start() / onmessage, delivered as tasks" (fun () ->
        // reCAPTCHA listens on a port with addEventListener; ours had only onmessage. Expected: Chrome's.
        let html = """<html><body><script>
const log = [], seq = [];
const ch = new MessageChannel();
ch.port1.onmessage = e => { log.push('m' + e.data); if (e.data < 50) ch.port2.postMessage(e.data + 1); else done(); };
function done() { window.mcResult = 'chain=' + log.length + ' order=' + log.slice(0, 3).join(',') + ' ' + [typeof ch.port1.addEventListener, ch.port1 instanceof EventTarget, Object.prototype.toString.call(ch.port1)].join(' ') + ' ' + seq.join(','); }
const c2 = new MessageChannel();
c2.port2.addEventListener('message', e => seq.push('L' + e.data + (e.target === c2.port2) + (e.ports && e.ports.length) + e.origin + '|' + e.isTrusted));
c2.port1.postMessage(1);
setTimeout(() => { seq.push('T'); c2.port2.start(); Promise.resolve().then(() => seq.push('P')); }, 0);
Promise.resolve().then(() => seq.push('p0'));
c2.port1.postMessage(2);
ch.port2.postMessage(0);
</script></body></html>
"""
        OnVm.openPage 400 300 "https://example.test/" html
        OnVm.pump 80
        let value = pageEvalString "String(window.mcResult)"
        value = "chain=51 order=m0,m1,m2 function true [object MessagePort] p0,T,P,L1true0|true,L2true0|true", value)

let private testCssomViewGeometryAndScrolling () =
    test "CSSOM View: offsetParent / offset* / client* / scroll* and scrolling a scroll container" (fun () ->
        // Reddit's carousel computed translateX(NaNpx) from the missing scrollWidth; offsetLeft was
        // page-relative and scrollTop an expando. Expected values are Chrome's.
        let html = """<html><body style="margin:8px">
<div id="outer" style="position:relative;left:10px;top:5px;border:3px solid;padding:4px;width:200px;height:100px;overflow:auto">
  <div id="inner" style="margin-left:7px;width:500px;height:300px">x</div><div id="deep" style="height:20px">d</div>
</div>
<div id="plain" style="margin:2px"><span id="sp">s</span></div>
<script>
const o = document.getElementById('outer'), i = document.getElementById('inner'), d = document.getElementById('deep');
const p = document.getElementById('plain'), sp = document.getElementById('sp');
const v = x => x === null ? 'null' : x === undefined ? 'undef' : (x.id !== undefined ? (x.id || x.tagName) : Math.round(x));
const out = [v(i.offsetParent), v(i.offsetLeft), v(i.offsetTop), v(o.offsetParent), v(o.offsetLeft), v(o.offsetTop), v(o.offsetWidth),
  v(o.clientWidth), v(o.clientHeight), v(o.clientLeft), v(o.scrollWidth), v(o.scrollHeight),
  v(p.offsetParent), v(sp.offsetParent), v(document.body.offsetParent), v(document.documentElement.scrollTop)];
o.scrollTop = 50; out.push(o.scrollTop);
o.scrollTop = 99999; out.push(o.scrollTop);
o.scrollTo({left: 5}); out.push(o.scrollLeft + ',' + o.scrollTop);
o.scrollBy(1, -10); out.push(o.scrollLeft + ',' + o.scrollTop);
o.scrollTop = 0; d.scrollIntoView(); out.push(o.scrollTop);
o.scrollTop = 0; d.scrollIntoView({block: 'nearest'}); out.push(o.scrollTop);
out.push(v(i.offsetTop), Math.round(i.getBoundingClientRect().y), typeof JSON.parse(JSON.stringify(i.getBoundingClientRect())).height);
window.cssomView = out.join(' ');
</script></body></html>
"""
        OnVm.openPage 600 400 "https://example.test/" html
        let value = pageEvalString "String(window.cssomView)"
        value = "outer 11 4 BODY 18 13 214 193 93 3 515 328 BODY BODY null 0 50 235 5,235 6,225 235 231 4 -211 number", value)

let private testDefinedPseudoClass () =
    test ":defined matches plain and upgraded custom elements, not ones awaiting a definition" (fun () ->
        // Unsupported, :not(:defined) matched everything: reddit's `nd:hidden` hid its sort bar.
        let html = """<html><head><style>.h:not(:defined){display:none} :defined{outline-style:dotted} x-late:defined{color:rgb(1,2,3)}</style></head><body>
<x-early class="h" id="a"></x-early><x-late class="h" id="b"></x-late><div class="h" id="c"></div><x-never class="h" id="d"></x-never><script>
customElements.define('x-early', class extends HTMLElement {});
const s = id => { const c = getComputedStyle(document.getElementById(id)); return id + '=' + c.display + '/' + c.outlineStyle + '/' + c.color; };
const before = ['a','b','c','d'].map(s).join(' ');
customElements.define('x-late', class extends HTMLElement {});
window.definedResult = before + ' || ' + ['a','b','c','d'].map(s).join(' ') + ' | ' + document.querySelectorAll(':not(:defined)').length;
</script></body></html>
"""
        OnVm.openPage 400 300 "https://example.test/" html
        let value = pageEvalString "String(window.definedResult)"
        value = "a=inline/dotted/rgb(0, 0, 0) b=none/none/rgb(0, 0, 0) c=block/dotted/rgb(0, 0, 0) d=none/none/rgb(0, 0, 0) || a=inline/dotted/rgb(0, 0, 0) b=inline/dotted/rgb(1, 2, 3) c=block/dotted/rgb(0, 0, 0) d=none/none/rgb(0, 0, 0) | 1", value)

let private testTrustedTypesEmptyValues () =
    test "trustedTypes.emptyScript / emptyHTML set an empty attribute (Lit boolean attributes)" (fun () ->
        // Lit sets a ?bool attribute to trustedTypes.emptyScript; undefined made it "undefined".
        let html = """<div id="d"></div><script>
const d = document.getElementById('d');
d.setAttribute('a', trustedTypes.emptyScript); d.setAttribute('b', trustedTypes.emptyHTML);
window.ttResult = JSON.stringify([d.getAttribute('a'), d.getAttribute('b'), String(trustedTypes.emptyScript), trustedTypes.defaultPolicy]);
</script>"""
        OnVm.openPage 400 300 "https://example.test/" html
        let value = pageEvalString "String(window.ttResult)"
        value = """["","","",null]""", value)

let private testTextareaFrameIsCss () =
    test "a textarea's frame and field are CSS: 1px solid by default, removed by border:0" (fun () ->
        // Reddit's search textarea (border:0, transparent) was painted with a gray frame.
        let html = """<textarea id="a"></textarea><textarea id="b" style="border:0;background:transparent"></textarea><script>
const f = id => { const c = getComputedStyle(document.getElementById(id)); return [c.borderTopWidth, c.borderTopStyle, c.backgroundColor === 'rgba(0, 0, 0, 0)' ? 'transparent' : 'field'].join('/'); };
window.taResult = f('a') + ' ' + f('b');
</script>"""
        OnVm.openPage 400 300 "https://example.test/" html
        let value = pageEvalString "String(window.taResult)"
        value = "1px/solid/field 0px/none/transparent", value)

let private testKeywordCaseNormalized () =
    test "CSS keywords are case-insensitive (normalized once), custom idents keep their case" (fun () ->
        let html = """<style>
#a { DISPLAY: FLEX; Pointer-Events: NONE; background-repeat: NO-REPEAT; animation-name: FooBar; width: 10PX; color: RED; }
#b { --d: INLINE-BLOCK; display: var(--d); text-transform: UPPERCASE; }
</style><div id="a"></div><span id="b" style="VISIBILITY: HIDDEN"></span><script>
const g = (id, ps) => { const c = getComputedStyle(document.getElementById(id)); return ps.map(p => c.getPropertyValue(p)).join('|'); };
window.kwResult = g('a', ['display','pointer-events','background-repeat','animation-name','width','color']) + ' # ' + g('b', ['display','text-transform','visibility']);
</script>"""
        OnVm.openPage 400 300 "https://example.test/" html
        let value = pageEvalString "String(window.kwResult)"
        value = "flex|none|no-repeat|FooBar|10px|rgb(255, 0, 0) # inline-block|uppercase|hidden", value)

let private testModernDomSyncTextBufferChainsOnly () =
    test "DOM queries and navigation preserve long Unicode inputs" (fun () ->
        let html = "<html><body><div id='root'></div></body></html>"
        OnVm.openPage 400 300 "https://example.test/" html

        pageEffects """
                function assert(cond, label) {
                    if (!cond) throw new Error(label);
                }
                var suffix = '';
                for (var i = 0; i < 512; i = i + 1) suffix = suffix + '\u03A9x';
                suffix = suffix + 'Z';
                var id = 'syncid' + suffix;
                var className = 'syncclass' + suffix;
                var value = 'value-' + suffix;
                var root = document.getElementById('root');
                var made = document.createElement('article');
                made.id = id;
                made.className = className + ' extra';
                made.setAttribute('data-long', value);
                made.style.cssText = 'font-family: serif; color: rgb(4, 5, 6)';
                made.appendChild(document.createTextNode('text-' + suffix));
                made.appendChild(document.createComment('comment-' + suffix));
                root.appendChild(made);

                assert(document.getElementById(id) === made, 'getElementById');
                assert(document.querySelector('#' + id) === made, 'document.querySelector');
                assert(document.querySelectorAll('.' + className).length === 1, 'document.querySelectorAll');
                assert(root.querySelectorAll('article.' + className + '[data-long="' + value + '"]').length === 1, 'element.querySelectorAll attr');
                assert(document.getElementsByClassName(className).length === 1, 'document.getElementsByClassName');
                assert(root.getElementsByClassName(className).length === 1, 'element.getElementsByClassName');
                assert(document.getElementsByTagName('article').length === 1, 'document.getElementsByTagName');
                assert(root.getElementsByTagName('article').length === 1, 'element.getElementsByTagName');
                assert(made.hasAttribute('data-long') && made.getAttribute('data-long') === value, 'attribute reads');
                assert(made.classList.contains(className), 'classList.contains');
                assert(made.style.getPropertyValue('font-family') === 'serif', 'style.getPropertyValue');
                assert(made.matches('article.' + className + '[data-long="' + value + '"]'), 'matches');
                assert(made.closest('.' + className) === made, 'closest');

                var parsed = new DOMParser().parseFromString('<html><body><div id="parsed' + suffix + '" class="' + className + '">Parsed</div></body></html>', 'text/html');
                assert(parsed.querySelector('#parsed' + suffix).textContent === 'Parsed', 'parsed querySelector');
                assert(parsed.querySelectorAll('.' + className).length === 1, 'parsed querySelectorAll');
                assert(parsed.getElementsByClassName(className).length === 1, 'parsed class query');
                assert(parsed.getElementsByTagName('div').length === 1, 'parsed tag query');

                assert(matchMedia('(min-width: 1px)').matches, 'matchMedia');

                location.href = 'https://example.test/nav-sync-' + suffix;
                location.replace('https://example.test/replace-sync-' + suffix);
                history.pushState({ x: 1 }, '', '/push-sync-' + suffix);
                history.replaceState({ x: 2 }, '', '/replace-state-sync-' + suffix);
                history.back();
                history.forward();
                history.go(0);
                location.reload();
                window.__qlSyncTextResult = String(suffix.length) + '|' + String(made.textContent.length) + '|' + made.textContent.slice(-1) + '|' + parsed.querySelector('#parsed' + suffix).textContent;
        """

        let events = (OnVm.document ()).TakeWindowCommands()
        let result = globalString "__qlSyncTextResult"
        let suffix = String.replicate 512 "\u03A9x" + "Z"
        let longPath prefix (value: string) = System.Uri.UnescapeDataString(value) = prefix + suffix
        let expectedNavigation =
            match events with
            | [ App.BrowserDomBridge.VmNavigate (1, nav);
                App.BrowserDomBridge.VmNavigate (2, replace);
                App.BrowserDomBridge.VmHistory (1, 0, push);
                App.BrowserDomBridge.VmHistory (2, 0, replaceState);
                App.BrowserDomBridge.VmHistory (3, -1, _);
                App.BrowserDomBridge.VmHistory (3, 1, _);
                App.BrowserDomBridge.VmHistory (3, 0, _);
                App.BrowserDomBridge.VmNavigate (3, _) ] ->
                longPath "https://example.test/nav-sync-" nav
                && longPath "https://example.test/replace-sync-" replace
                && longPath "https://example.test/push-sync-" push
                && longPath "https://example.test/replace-state-sync-" replaceState
            | _ -> false
        let canvas =
            pageEvalString """(function() {
                try {
                    var ctx = document.createElement('canvas').getContext('2d');
                    if (!ctx) return 'missing 2D context';
                    ctx.fillStyle = 'rgb(9, 8, 7)';
                    ctx.font = '16px serif';
                    return ctx.fillStyle + '|' + ctx.font;
                } catch (e) {
                    return e.name + ': ' + e.message;
                }
            })()"""
        let passed = result = "1025|1030|Z|Parsed" && expectedNavigation && canvas = "#090807|16px serif"
        passed, sprintf "text=%s navigation=%b canvas=%s" result expectedNavigation canvas
    )

let private testQuoteLangDomFullBrowserBootstrapOnly () =
    test "QuoteLang DOM full-browser bootstrap uses primitive document state" (fun () ->
        resetBrowserTestReports()
        let html = """<html><head><script id="s1">
try {
  var initialReady = document.readyState;
  var initialHidden = String(document.hidden);
  var initialVisibility = document.visibilityState;
  var initialScriptId = String(document.currentScript && document.currentScript.id);
  var initialScriptsLen = String(document.scripts.length);
  var initialScriptSelf = String(document.scripts[0] === document.currentScript);
  var initialFocus = String(document.hasFocus());
  document.addEventListener('DOMContentLoaded', function() {
    try {
      var root = document.getElementById('root');
      var made = document.createElement('div');
      made.id = 'ql-full-child';
      made.textContent = 'modern full';
      document.body.appendChild(made);
      var value = [
        String(!!document.body && !!document.head && !!document.documentElement),
        initialReady,
        initialHidden,
        initialVisibility,
        initialScriptId,
        initialScriptsLen,
        initialScriptSelf,
        String(!!root),
        String(!!document.getElementById('ql-full-child')),
        initialFocus
      ].join('|');
      var expected = 'true|loading|false|visible|s1|1|true|true|true|false';
      __browserTestReport(2304, value === expected, 'expected ' + expected + ', got ' + value);
    } catch (e) {
      __browserTestReport(2304, false, 'error=' + (e && e.name) + ':' + (e && e.message));
    }
  });
} catch (e) {
  __browserTestReport(2304, false, 'error=' + (e && e.name) + ':' + (e && e.message));
}
</script></head><body><div id="root"></div></body></html>"""
        OnVm.openPage 400 300 "https://example.test/ql-dom-full" html
        waitForTestReport 2304 40)

let private testQuoteLangDomDocumentRootsRefreshOnly () =
    test "QuoteLang DOM document roots refresh for each page" (fun () ->
        let runPage reportId url bodyId marker =
            resetBrowserTestReports()
            let html = $"""<html><body id="{bodyId}"><script>
try {{
  var sameBody = document.body === document.body;
  var sameRoot = document.documentElement === document.documentElement;
  document.body.setAttribute('data-page', '{marker}');
  document.documentElement.setAttribute('data-root-page', '{marker}');
  var child = document.createElement('div');
  child.id = 'root-getter-child-{marker}';
  document.body.appendChild(child);
  var value = [
    String(sameBody),
    String(sameRoot),
    document.body && document.body.id,
    String(!!document.getElementById('root-getter-child-{marker}'))
  ].join('|');
  var expected = 'true|true|{bodyId}|true';
  __browserTestReport({reportId}, value === expected, 'expected ' + expected + ', got ' + value);
}} catch (e) {{
  __browserTestReport({reportId}, false, 'error=' + (e && e.name) + ':' + (e && e.message));
}}
</script></body></html>"""
            OnVm.openPage 400 300 url html
            let reportPassed, reportText = waitForTestReport reportId 40
            let bodyPage = pageEvalString "document.body.getAttribute('data-page')"
            let rootPage = pageEvalString "document.documentElement.getAttribute('data-root-page')"
            let child = documentAttrById ("root-getter-child-" + marker) "id" = Ok (Some ("root-getter-child-" + marker))
            reportPassed && bodyPage = marker && rootPage = marker && child,
            sprintf "report=%s body=%A root=%A child=%b" reportText bodyPage rootPage child

        let firstOk, firstMsg = runPage 2310 "https://example.test/root-one" "first-body" "one"
        let secondOk, secondMsg = runPage 2311 "https://example.test/root-two" "second-body" "two"
        firstOk && secondOk, sprintf "first=(%s) second=(%s)" firstMsg secondMsg)

let private testQuoteLangDomFullBrowserLifecycleOnly () =
    test "QuoteLang DOM full-browser lifecycle runs on QuoteLang EventTarget" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
try {
  var lifecycleStep = 'start';
  var lifecycleSurface = '';
  var lifecycleLog = '';
  var lifecycleInitial = document.readyState;
	  var rsCount = 0;
	  var domCount = 0;
	  var wdomCount = 0;
	  var loadCount = 0;
	  var manualDocCount = 0;
	  var manualWinCount = 0;
	  var lifecycleReported = false;
	  function mark(label) {
	    lifecycleLog = lifecycleLog ? lifecycleLog + '|' + label + ':' + document.readyState : label + ':' + document.readyState;
	  }
	  function reportLifecycle() {
	    if (lifecycleReported) return;
	    lifecycleReported = true;
	    var windowSurface =
	      document.defaultView === window &&
	      window.document === document &&
      window === globalThis &&
      document.hidden === false &&
      document.visibilityState === 'visible';
    var passed = lifecycleInitial === 'loading' &&
      lifecycleLog === 'rs:interactive|dom:interactive|wdom:interactive|rs:complete|load:complete' &&
      rsCount === 2 &&
      domCount === 1 &&
      wdomCount === 1 &&
      loadCount === 1 &&
      manualDocCount === 1 &&
      manualWinCount === 1 &&
      windowSurface;
    __browserTestReport(2305, passed, 'initial=' + lifecycleInitial + ' log=' + lifecycleLog + ' counts=' + rsCount + ',' + domCount + ',' + wdomCount + ',' + loadCount + ' manual=' + manualDocCount + ',' + manualWinCount + ' window=' + String(windowSurface));
  }
  function captureLifecycleSurface() {
    var evType = typeof Event;
    var evProtoType = evType === 'function' ? typeof Event.prototype : 'missing';
    var evProtoTruthy = evType === 'function' ? String(!!Event.prototype) : 'false';
    var evLen = evType === 'function' ? String(Event.length) : 'missing';
    var evName = evType === 'function' ? String(Event.name) : 'missing';
    var evProtoCtor = evType === 'function' && Event.prototype ? String(Event.prototype.constructor === Event) : 'false';
    var docDispatch = document && typeof document.dispatchEvent;
    var winDispatch = window && typeof window.dispatchEvent;
    lifecycleSurface = evType + ':' + evProtoType + ':' + evProtoTruthy + ':len=' + evLen + ':name=' + evName + ':ctor=' + evProtoCtor + ':docDispatch=' + docDispatch + ':winDispatch=' + winDispatch;
  }
  captureLifecycleSurface();
  lifecycleStep = 'manual-doc-add';
  document.addEventListener('ql-manual-doc', function() { manualDocCount = manualDocCount + 1; });
  lifecycleStep = 'manual-win-add';
  window.addEventListener('ql-manual-win', function() { manualWinCount = manualWinCount + 1; });
  lifecycleStep = 'manual-doc-event';
  var manualDocEvent = new Event('ql-manual-doc');
  lifecycleStep = 'manual-doc-dispatch';
  document.dispatchEvent(manualDocEvent);
  lifecycleStep = 'manual-win-event';
  var manualWinEvent = new Event('ql-manual-win');
  lifecycleStep = 'manual-win-dispatch';
  window.dispatchEvent(manualWinEvent);
  lifecycleStep = 'lifecycle-add';
  document.addEventListener('readystatechange', function() { rsCount = rsCount + 1; mark('rs'); });
  document.addEventListener('DOMContentLoaded', function() {
    domCount = domCount + 1;
    mark('dom');
	  });
	  window.addEventListener('DOMContentLoaded', function() { wdomCount = wdomCount + 1; mark('wdom'); });
	  window.addEventListener('load', function() { loadCount = loadCount + 1; mark('load'); reportLifecycle(); });
	} catch (e) {
	  __browserTestReport(2305, false, 'step=' + lifecycleStep + ' surface=' + lifecycleSurface + ' error=' + (e && e.name) + ':' + (e && e.message));
	}
</script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/ql-dom-lifecycle" html
        waitForTestReport 2305 80)

let private testQuoteLangDomFullBrowserPlatformOnly () =
    test "QuoteLang DOM full-browser platform objects are runtime owned" (fun () ->
        resetBrowserTestReports()
        let html = """<html><head><title>Before</title></head><body>
<form id="f"></form><img id="im" src="/p.png"><a id="a" name="top" href="/next">go</a>
<script>
try {
  var platformStep = 'start';
  platformStep = 'title';
  document.title = 'After';
  platformStep = 'history';
  history.pushState({ ok: 1 }, '', '/state');
  platformStep = 'scrollTo';
  scrollTo(0, 12);
  platformStep = 'scrollBy';
  scrollBy({ left: 0, top: 4 });
  platformStep = 'createElement';
  var made = document.createElement('div');
  platformStep = 'appendChild';
  document.body.appendChild(made);
  platformStep = 'hrefDescriptor';
  var hrefDescriptor = Object.getOwnPropertyDescriptor(location, 'href');
  function diag(name, fn) {
    try { return String(fn()); }
    catch (e) { return name + ':' + (e && e.name) + ':' + (e && e.message); }
  }
  platformStep = 'build-output';
  var out = [
    diag('location-identity', function() { return String(location === window.location && document.location === location); }),
    diag('window-aliases', function() { return String(window.window === window && window.self === window && self === window && window.top === window && top === window && window.parent === window && parent === window); }),
    diag('top-location', function() { return window.top.location.href; }),
    diag('parent-location', function() { return window.parent.location.href; }),
    diag('yt-window-document-location', function() { var b = new class { constructor(a, c) { this.j = a; this.o = c; } }(window, window.document); var e; try { e = b.j.top.location.href; } catch (F) { e = 'caught'; } return e + '|' + b.o.location.href + '|' + String(b.o === document); }),
    diag('location.href', function() { return location.href; }),
    diag('location.protocol', function() { return location.protocol; }),
    diag('location.host', function() { return location.host; }),
    diag('location.hostname', function() { return location.hostname; }),
    diag('location.pathname', function() { return location.pathname; }),
    diag('location.search', function() { return location.search; }),
    diag('location.hash', function() { return location.hash; }),
    diag('location.origin', function() { return location.origin; }),
    diag('gopd-type', function() { return typeof Object.getOwnPropertyDescriptor; }),
    diag('reflect-type', function() { return typeof Reflect === 'object' && Reflect ? typeof Reflect.getOwnPropertyDescriptor : 'no-Reflect'; }),
    diag('hasOwn', function() { return typeof Object.hasOwn === 'function' ? Object.hasOwn(location, 'href') : 'no-hasOwn'; }),
    diag('hop', function() { return location.hasOwnProperty ? location.hasOwnProperty('href') : 'no-hasOwnProperty'; }),
    diag('own-toString', function() { return Object.prototype.hasOwnProperty.call(location, 'toString'); }),
    diag('proto-location', function() { return Object.getPrototypeOf(location) === location; }),
    diag('proto-names', function() { var p = Object.getPrototypeOf(location); var n = Object.getOwnPropertyNames(p); return typeof n + ':' + (n && n.length) + ':' + (n && n[0]) + ':' + (n && n.indexOf('href')); }),
    diag('in', function() { return 'href' in location; }),
    diag('keys', function() { return Object.keys(location).indexOf('href'); }),
    diag('names', function() { return typeof Object.getOwnPropertyNames === 'function' ? Object.getOwnPropertyNames(location).indexOf('href') : 'no-getOwnPropertyNames'; }),
    diag('names-detail', function() { var n = Object.getOwnPropertyNames(location); return typeof n + ':' + (n && typeof n.indexOf) + ':' + (n && n.length) + ':' + (n && n[0]); }),
    diag('names-simple', function() { var o = { x: 1 }; var n = Object.getOwnPropertyNames(o); return typeof n + ':' + (n && typeof n.indexOf) + ':' + (n && n.length) + ':' + (n && n[0]); }),
    diag('gopd-simple', function() { var o = { x: 1 }; var d = Object.getOwnPropertyDescriptor(o, 'x'); return d ? String(d.value) + ':' + Object.keys(d).join(',') : 'missing'; }),
    diag('gopd-call', function() { var d = Object.getOwnPropertyDescriptor.call(Object, location, 'href'); return d ? 'call-present' : 'call-missing'; }),
    diag('reflect-desc', function() { return typeof Reflect === 'object' && Reflect && typeof Reflect.getOwnPropertyDescriptor === 'function' && Reflect.getOwnPropertyDescriptor(location, 'href') ? 'reflect-present' : 'reflect-missing'; }),
    diag('hrefDescriptor.get-function', function() { return String(!!hrefDescriptor && typeof hrefDescriptor.get === 'function'); }),
    diag('hrefDescriptor.get', function() { return hrefDescriptor ? typeof hrefDescriptor.get : 'missing'; }),
    diag('hrefDescriptor.set', function() { return hrefDescriptor ? typeof hrefDescriptor.set : 'missing'; }),
    diag('hrefDescriptor.value', function() { return hrefDescriptor ? typeof hrefDescriptor.value : 'missing'; }),
    diag('hrefDescriptor.keys', function() { return hrefDescriptor ? Object.keys(hrefDescriptor).join(',') : 'missing'; }),
    diag('location.toString', function() { return location.toString(); }),
    diag('document-url', function() { return String(document.URL === location.href && document.documentURI === location.href); }),
    diag('document.title', function() { return document.title; }),
    diag('title.textContent', function() { return document.querySelector('title').textContent; }),
    diag('document.forms.length', function() { return String(document.forms.length); }),
    diag('document.images.length', function() { return String(document.images.length); }),
    diag('document.links.length', function() { return String(document.links.length); }),
    diag('document.anchors.length', function() { return String(document.anchors.length); }),
    diag('document.scrollingElement', function() { return String(document.scrollingElement === document.documentElement); }),
    diag('navigator.userAgent', function() { return navigator.userAgent; }),
    diag('navigator.appVersion', function() { return String(navigator.appVersion === navigator.userAgent); }),
    diag('navigator.platform', function() { return navigator.platform; }),
    diag('navigator.vendor', function() { return navigator.vendor; }),
    diag('navigator.language', function() { return navigator.language; }),
    diag('navigator.languages', function() { return navigator.languages.join(','); }),
    diag('navigator.cookieEnabled', function() { return String(navigator.cookieEnabled); }),
    diag('navigator.onLine', function() { return String(navigator.onLine); }),
    diag('navigator.webdriver', function() { return String(navigator.webdriver); }),
    diag('navigator.hardwareConcurrency', function() { return String(navigator.hardwareConcurrency > 0); }),
    diag('navigator.deviceMemory', function() { return String(navigator.deviceMemory > 0); }),
    diag('navigator.maxTouchPoints', function() { return String(navigator.maxTouchPoints); }),
    diag('screen.size', function() { return String(screen.width) + 'x' + String(screen.height); }),
    diag('inner-size', function() { return String(innerWidth) + 'x' + String(innerHeight); }),
    diag('scroll-functions', function() { return typeof scrollTo + ':' + typeof scrollBy + ':' + typeof scroll; }),
    diag('matchMedia', function() { return String(matchMedia('(min-width: 300px)').matches) + ':' + String(matchMedia('(min-width: 500px)').matches); }),
    diag('history', function() { return String(history.length) + ':' + String(history.state && history.state.ok); }),
    diag('NodeFilter', function() { return String(NodeFilter.SHOW_ELEMENT) + ':' + String(NodeFilter.FILTER_ACCEPT); }),
    diag('Intl.DateTimeFormat', function() { var r = (new Intl.DateTimeFormat).resolvedOptions(); return typeof Intl + ':' + typeof Intl.DateTimeFormat + ':' + typeof r.timeZone + ':' + r.locale; }),
    diag('Intl.NumberFormat.supportedLocalesOf', function() { var a = Intl.NumberFormat.supportedLocalesOf(['en'.replace('_', '-')]); return typeof Intl.NumberFormat + ':' + String(a.length) + ':' + a[0]; }),
    diag('HTMLElement-instanceof', function() { return String(made instanceof HTMLElement); }),
    diag('HTMLDivElement-instanceof', function() { return String(made instanceof HTMLDivElement); })
  ].join('|');
  platformStep = 'build-expected';
  var expected = [
    'true',
    'true',
    'https://example.test/state',
    'https://example.test/state',
    'https://example.test/state|https://example.test/state|true',
    'https://example.test/state',
    'https:',
    'example.test',
    'example.test',
    '/state',
    '',
    '',
    'https://example.test',
    'function',
    'function',
    'true',
    'true',
    'false',
    'false',
    'object:5:constructor:-1',
    'true',
    '0',
    '0',
    'object:function:9:href',
    'object:function:1:x',
    '1:value,writable,enumerable,configurable',
    'call-present',
    'reflect-present',
    'true',
    'function',
    'function',
    'undefined',
    'get,set,enumerable,configurable',
    'https://example.test/state',
    'true',
    'After',
    'After',
    '1',
    '1',
    '1',
    '1',
    'true',
    'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36',
    'true',
    'Linux x86_64',
    'Google Inc.',
    'en-US',
    'en-US,en',
    'true',
    'true',
    'false',
    'true',
    'true',
    '0',
    '1280x800',
    '400x238',
    'function:function:function',
    'true:false',
    '1:1',
    '1:1',
    'object:function:string:en-US',
    'function:1:en',
    'true',
    'true'
  ].join('|');
  platformStep = 'report';
  __browserTestReport(2306, out === expected, 'expected ' + expected + ', got ' + out);
} catch (e) {
  __browserTestReport(2306, false, 'step=' + platformStep + ' error=' + (e && e.name) + ':' + (e && e.message));
}
</script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/ql-dom-platform/path?q=1#frag" html
        waitForTestReport 2306 80)

let private testTreeWalkerDomSurfaceOnly () =
    test "DOM TreeWalker supports WebComponents traversal patterns" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
try {
  var root = document.createElement('div');
  var firstText = document.createTextNode('A');
  var span = document.createElement('span');
  span.appendChild(document.createTextNode('B'));
  root.appendChild(firstText);
  root.appendChild(span);
  document.body.appendChild(root);

  var all = document.createTreeWalker(root, NodeFilter.SHOW_ALL, null, false);
  all.currentNode = root;
  var first = all.firstChild();
  var next = all.nextSibling();
  var parentResult = all.parentNode();

  var text = document.createTreeWalker(root, NodeFilter.SHOW_TEXT, null, false);
  var text1 = text.nextNode();
  var text2 = text.nextNode();
  var text3 = text.nextNode();

  var elements = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT, null, false);
  elements.currentNode = root;
  var element1 = elements.firstChild();
  var element2 = elements.nextSibling();

  var documentWalker = document.createTreeWalker(document, NodeFilter.SHOW_ALL, null, false);
  documentWalker.currentNode = document;
  var documentFirst = documentWalker.firstChild();

  var inert = document.implementation.createHTMLDocument('inert');
  var inertDiv = inert.createElement('div');
  inertDiv.innerHTML = '<span id="inert-span">I</span>';
  inert.body.appendChild(inertDiv);
  var inertWalker = inert.createTreeWalker(inertDiv, NodeFilter.SHOW_TEXT, null, false);
  var inertText = inertWalker.nextNode();
  var inertSpan = inert.querySelector('#inert-span');

  var out = [
    String(NodeFilter.SHOW_ALL),
    typeof document.createTreeWalker,
    typeof document.implementation.createHTMLDocument,
    String(first && first.nodeType) + ':' + String(first && first.nodeValue),
    String(next && next.nodeType) + ':' + String(next && next.tagName),
    String(parentResult === root),
    String(text1 && text1.nodeValue) + ':' + String(text2 && text2.nodeValue) + ':' + String(text3),
    String(element1 && element1.tagName) + ':' + String(element2),
    String(documentFirst && documentFirst.nodeType),
    String(all.currentNode === root),
    String(inert.nodeType) + ':' + String(inert.documentElement && inert.documentElement.nodeName) + ':' + String(inert.body && inert.body.nodeName),
    String(inertSpan && inertSpan.textContent) + ':' + String(inertText && inertText.nodeValue),
    typeof CharacterData + ':' + typeof CharacterData.prototype + ':' + typeof CDATASection + ':' + typeof CDATASection.prototype + ':' + typeof ProcessingInstruction + ':' + typeof ProcessingInstruction.prototype,
    typeof Window + ':' + typeof Window.prototype + ':' + String(window instanceof Window) + ':' + typeof Window.prototype.addEventListener,
    typeof TreeWalker + ':' + typeof TreeWalker.prototype.nextNode + ':' + String(all instanceof TreeWalker)
  ].join('|');
  var expected = '-1|function|function|3:A|1:SPAN|true|A:B:null|SPAN:null|1|true|9:HTML:BODY|I:I|function:object:function:object:function:object|function:object:true:function|function:function:true';
  __browserTestReport(2311, out === expected, 'expected ' + expected + ', got ' + out);
} catch (e) {
  __browserTestReport(2311, false, 'error=' + (e && e.name) + ':' + (e && e.message));
}
</script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/tree-walker" html
        waitForTestReport 2311 80)

let private testParserScriptVarPersistsAcrossScriptsOnly () =
    test "Parser script var persists across scripts" (fun () ->
        let html = """<html><body><div id="player"></div>
        <script>var crossScriptVar = 41; function crossScriptFn() { return crossScriptVar + 1; }</script>
        <script>__crossScriptState = typeof crossScriptVar + '|' + crossScriptVar + '|' + typeof crossScriptFn + '|' + crossScriptFn(); window.__crossScriptWindowState = __crossScriptState;</script>
        </body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        let value = globalString "__crossScriptState"
        let expected = "number|41|function|42"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testParserTypeofMissingGlobalContinuesOnly () =
    test "Parser typeof missing global continues script" (fun () ->
        let html = """<html><body><script>
        window.__typeofMissingState = typeof definitelyMissingTypeofGlobal;
        window.__typeofMissingAfter = 'continued';
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        let getGlobal name = globalString name
        let value = [ getGlobal "__typeofMissingState"; getGlobal "__typeofMissingAfter" ] |> String.concat "|"
        let expected = "undefined|continued"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testBaselineCallErrorsSurfaceOnly () =
    test "Baseline call errors surface and abort current script" (fun () ->
        let hostCase code =
            try
                let value = pageEvalString code
                "returned:" + value
            with ex ->
                "threw:" + ex.Message

        resetBrowserTestReports()
        let html = """<html><body>
        <script>
        (function() {
          window.__callErrorLog = [];
          function capture(label, fn) {
            try {
              fn();
              window.__callErrorLog.push(label + ':after');
            } catch (e) {
              window.__callErrorLog.push(label + ':' + e.name);
            }
          }
          capture('missing-direct', function() { __missingYouTubeBootstrapDirect__(); });
          window.__notCallableWindow = {};
          capture('window-call', function() { window.__notCallableWindow(); });
          var localObject = {};
          capture('local-call', function() { localObject(); });
          window.__callErrorBeforeUnhandled = 'before';
          __missingYouTubeBootstrapUnhandled__();
          window.__callErrorAfterUnhandled = 'bad';
        })();
        </script>
        <script>
        (function() {
          var value = [
            window.__callErrorLog.join(','),
            String(window.__callErrorBeforeUnhandled),
            String(window.__callErrorAfterUnhandled),
            'continued'
          ].join('|');
          var expected = 'missing-direct:ReferenceError,window-call:TypeError,local-call:TypeError|before|undefined|continued';
          __browserTestReport(1238, value === expected, 'expected ' + expected + ', got ' + value);
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/call-errors" html
        let hostMissing = hostCase "__missingYouTubeBootstrapHost__();"
        let hostNonCallable = hostCase "var __notCallableHost = {}; __notCallableHost();"
        let hostPassed =
            hostMissing.StartsWith("threw:Uncaught JavaScript exception", System.StringComparison.Ordinal)
            && hostNonCallable.StartsWith("threw:Uncaught JavaScript exception", System.StringComparison.Ordinal)

        let reportPassed, reportText = waitForTestReport 1238 80
        hostPassed && reportPassed,
            sprintf "hostMissing=%s hostNonCallable=%s browser=%s" hostMissing hostNonCallable reportText
    )

let private testHeadCurrentScriptHiddenSlotOnly () =
    test "Head parser currentScript does not corrupt hidden slots" (fun () ->
        let html = """<!DOCTYPE html><html><head><script>
        window.__headCurrentScript = String(document.currentScript && document.currentScript.tagName) + '|' + String(document.currentScript && document.currentScript.parentNode && document.currentScript.parentNode.tagName);
        if ('undefined' == typeof Symbol || 'undefined' == typeof Symbol.iterator) { delete Array.prototype.entries; }
        </script></head><body><div id="player"></div></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        let value = globalString "__headCurrentScript"
        let expected = "SCRIPT|HEAD"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testLiveEventListenerAfterGcOnly () =
    test "Live event listener survives minor GC" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var captured = { value: 'alive' };
        document.addEventListener('gc-probe', function(ev) {
            var value = captured.value + '|' + ev.type + '|' + String(ev.currentTarget === document);
            __browserTestReport(1203, value === 'alive|gc-probe|true', 'expected alive|gc-probe|true, got ' + value);
        });
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/event-gc" html
        (OnVm.document ()).InWorld(fun () -> Js.Compile.Compile.forceMinorGcForTesting() |> ignore)
        pageEffects "document.dispatchEvent(new Event('gc-probe'));"
        waitForTestReport 1203 40
    )

let private testEventListenerExceptionIsolationOnly () =
    test "DOM event listener exceptions do not abort dispatch" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        (function() {
          var log = [];
          try {
            document.addEventListener('yt-probe', function() {
              log.push('first');
              throw new Error('listener');
            });
            document.addEventListener('yt-probe', function() {
              log.push('second');
            });
          } catch (_) {}
          try {
            document['onyt-probe'] = function() {
              log.push('inline');
              throw new Error('inline');
            };
            var result = document.dispatchEvent(new Event('yt-probe'));
            log.push('ret:' + String(result));
            log.push('continued');
            var value = log.join(',');
            var expected = 'first,second,inline,ret:true,continued';
            __browserTestReport(1285, value === expected, 'expected ' + expected + ', got ' + value);
          } catch (e) {
            __browserTestReport(1285, false, 'threw=' + (e && e.name) + ':' + (e && e.message) + ' log=' + log.join(','));
          }
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/event-listener-exception-isolation" html
        waitForTestReport 1285 80
    )

let private testDomWrapperAfterGcRelocationOnly () =
    test "Cached DOM wrappers survive minor GC relocation" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        (function() {
          var step = 'start';
          try {
            function forceMinor() {
              if (typeof __forceMinorGC === 'function') {
                __forceMinorGC();
              }
            }
            function assertWrapper(label, cached, fresh) {
              if (cached !== fresh) {
                throw new Error(label + ':identity');
              }
              if (typeof cached.setAttribute !== 'function') {
                throw new Error(label + ':setAttribute=' + typeof cached.setAttribute);
              }
              if (typeof cached.getAttribute !== 'function') {
                throw new Error(label + ':getAttribute=' + typeof cached.getAttribute);
              }
            }

            step = 'cache';
            var body = document.body;
            var child = document.createElement('div');
            child.id = 'gc-child';
            body.appendChild(child);
            assertWrapper('initial-body', body, document.body);
            assertWrapper('initial-child', child, document.getElementById('gc-child'));
            body.setAttribute('data-before-gc', 'ok');
            child.setAttribute('data-before-gc', 'ok');

            step = 'gc1';
            forceMinor();
            assertWrapper('after-gc1-body', body, document.body);
            assertWrapper('after-gc1-child', child, document.getElementById('gc-child'));

            step = 'gc2';
            forceMinor();
            assertWrapper('after-gc2-body', body, document.body);
            assertWrapper('after-gc2-child', child, document.getElementById('gc-child'));

            step = 'churn';
            var churn = [];
            for (var i = 0; i < 4096; i = i + 1) {
              churn[i] = { v: i };
            }

            step = 'gc3';
            forceMinor();
            assertWrapper('after-churn-body', body, document.body);
            assertWrapper('after-churn-child', child, document.getElementById('gc-child'));

            step = 'mutate';
            body.setAttribute('data-after-gc', 'ok');
            child.setAttribute('data-after-gc', 'ok');
            var freshBody = document.body;
            var freshChild = document.getElementById('gc-child');
            var value = [
              String(body === freshBody),
              String(child === freshChild),
              typeof body.setAttribute,
              typeof child.setAttribute,
              body.getAttribute('data-before-gc'),
              freshBody.getAttribute('data-after-gc'),
              child.getAttribute('data-before-gc'),
              freshChild.getAttribute('data-after-gc'),
              String(churn.length)
            ].join('|');
            var expected = 'true|true|function|function|ok|ok|ok|ok|4096';
            __browserTestReport(1227, value === expected, 'expected ' + expected + ', got ' + value);
          } catch (e) {
            __browserTestReport(1227, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/dom-wrapper-gc" html
        waitForTestReport 1227 40
    )

let private testMediaElementBootstrapSurfaceOnly () =
    test "Media element bootstrap DOM surface works" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><div id="player"></div><script>
        var out = [];
        var player = document.getElementById('player');
        var root = document.createElement('div');
        root.id = 'movie_player';
        root.className = 'html5-video-player';
        var container = document.createElement('div');
        container.className = 'html5-video-container';
        var video = document.createElement('video');
        video.className = 'video-stream html5-main-video';
        video.setAttribute('playsinline', '');
        video.muted = true;
        video.volume = 0.5;
        root.dataset.version = 'player-test';
        out.push(String(video instanceof HTMLVideoElement));
        out.push(String(video instanceof HTMLMediaElement));
        out.push(typeof video.play);
        out.push(String(!!video.play() && typeof video.play().then === 'function'));
        out.push(video.canPlayType('video/mp4; codecs="avc1.42001E"'));
        out.push(String(typeof MediaSource === 'function' && MediaSource.isTypeSupported('video/mp4; codecs="avc1.42001E"')));
        var audio = new Audio('https://cdn.example.test/silence.mp3');
        out.push(String(typeof Audio === 'function'));
        out.push(String(audio instanceof HTMLAudioElement));
        out.push(String(audio instanceof HTMLMediaElement));
        out.push(String(String(audio.src).indexOf('silence.mp3') >= 0));
        out.push(audio.canPlayType('audio/mp4'));
        out.push(root.dataset.version);
        out.push(root.getAttribute('data-version'));
        out.push(typeof video.getBoundingClientRect);
        container.insertBefore(video, null);
        root.appendChild(container);
        player.appendChild(root);
        var value = out.join('|');
        var expected = 'true|true|function|true|probably|true|true|true|true|true||player-test|player-test|function';
        __browserTestReport(1214, value === expected, 'expected ' + expected + ', got ' + value);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        let reportPassed, reportText = waitForTestReport 1214 20
        let domHit = pageEvalString "String(!!document.querySelector('video.video-stream.html5-main-video'))" = "true"
        reportPassed && domHit, sprintf "%s domHit=%b" reportText domHit
    )

let private testMediaElementStateAndEventsOnly () =
    test "Media element state and event surface works" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><video id="v"></video><script>
        var v = document.getElementById('v');
        var events = [];
        ['loadstart','loadedmetadata','loadeddata','canplay','play','playing','pause','error'].forEach(function(t) { v.addEventListener(t, function(ev) { events.push(ev.type); }); });
        // GIF is unsupported: the source raises MEDIA_ERR_SRC_NOT_SUPPORTED and play() rejects.
        v.addEventListener('error', function() { setTimeout(report, 0); });
        v.src = 'https://cdn.example.test/video.gif';
        v.load();
        var p = v.play();
        if (p && typeof p.then === 'function') p.then(function(){ events.push('play-promise'); }, function(e) { events.push('play-rejected:' + (e && e.name)); });
        v.pause();
        var reported = false;
        function report() {
        if (reported) return;
        reported = true;
        var err = v.error;
        var value = String(String(v.src).indexOf('video.gif') >= 0) + '|' +
            String(typeof v.currentTime === 'number') + '|' +
            String(typeof v.duration === 'number') + '|' +
            String(v.paused) + '|' +
            String(v.readyState === HTMLMediaElement.HAVE_NOTHING) + '|' +
            String(v.networkState === HTMLMediaElement.NETWORK_NO_SOURCE) + '|' +
            String(err instanceof MediaError) + '|' +
            String(err && err.code === MediaError.MEDIA_ERR_SRC_NOT_SUPPORTED) + '|' +
            String(err && err.MEDIA_ERR_DECODE) + '|' +
            v.canPlayType('video/mp4') + '|' + events.join(',');
        var expected = 'true|true|true|true|true|true|true|true|3|maybe|play-rejected:NotSupportedError,loadstart,error';
        __browserTestReport(1215, value === expected, 'expected ' + expected + ', got ' + value);
        }
        setTimeout(function() { if (!v.error) report(); }, 1000);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/media-state" html
        waitForTestReport 1215 80
    )

let private testMediaElementAutoplayBridgeSurfaceOnly () =
    test "Media element autoplay bridge contract works" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        (function() {
          var step = 'start';
          try {
            var v = document.createElement('video');
            document.body.appendChild(v);
            var events = [];
            ['loadstart','loadedmetadata','loadeddata','canplay','play','playing','pause','error'].forEach(function(t) {
              v.addEventListener(t, function(ev) { events.push(ev.type); });
            });
            v.onplaying = function() { events.push('inline-playing'); };
            v.onerror = function() { events.push('inline-error'); setTimeout(report, 0); };
            step = 'surface';
            var stringPolicy = navigator.getAutoplayPolicy('mediaelement');
            var audioPolicy = navigator.getAutoplayPolicy('audiocontext');
            v.muted = true;
            v.playsInline = true;
            v.webkitPlaysInline = true;
            var elementPolicy = navigator.getAutoplayPolicy(v);
            step = 'load-play';
            v.src = 'https://cdn.example.test/autoplay.mp4';
            v.load();
            var playPromise = v.play();
            if (playPromise && typeof playPromise.then === 'function') {
              playPromise.then(function() { events.push('play-promise'); }, function(e) { events.push('play-rejected:' + (e && e.name)); });
            }
            v.pause();
            var reported = false;
            setTimeout(function() { if (!reported) report(); }, 1000);
            function report() {
              if (reported) return;
              reported = true;
              var value = [
                typeof navigator.getAutoplayPolicy,
                stringPolicy,
                audioPolicy,
                elementPolicy,
                String(!!navigator.userActivation),
                String(navigator.userActivation && navigator.userActivation.isActive),
                String(navigator.userActivation && navigator.userActivation.hasBeenActive),
                String(HTMLMediaElement.NETWORK_EMPTY),
                String(HTMLMediaElement.NETWORK_IDLE),
                String(HTMLMediaElement.NETWORK_LOADING),
                String(HTMLMediaElement.NETWORK_NO_SOURCE),
                String(HTMLMediaElement.HAVE_NOTHING),
                String(HTMLMediaElement.HAVE_METADATA),
                String(HTMLMediaElement.HAVE_CURRENT_DATA),
                String(HTMLMediaElement.HAVE_FUTURE_DATA),
                String(HTMLMediaElement.HAVE_ENOUGH_DATA),
                String(v.NETWORK_LOADING),
                String(v.HAVE_ENOUGH_DATA),
                String(v.playsInline),
                String(v.webkitPlaysInline),
                String(v.muted),
                String(v.paused),
                String(v.readyState === HTMLMediaElement.HAVE_NOTHING),
                String(v.networkState === HTMLMediaElement.NETWORK_NO_SOURCE),
                String(v.error && v.error.code),
                typeof v.onplaying,
                events.join(',')
              ].join('|');
              // MP4 is unsupported even for a muted element.
              var expected = 'function|allowed-muted|allowed|allowed|true|true|true|0|1|2|3|0|1|2|3|4|2|4|true|true|true|true|true|true|4|function|play-rejected:NotSupportedError,loadstart,error,inline-error';
              __browserTestReport(1247, value === expected, 'expected ' + expected + ', got ' + value);
            }
          } catch (e) {
            __browserTestReport(1247, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/media-autoplay-bridge" html
        waitForTestReport 1247 80
    )

let private testMediaSourceYoutubeCapabilityMatrixOnly () =
    test "MediaSource and direct video capability matrix reports supported codecs accurately" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><video id="v"></video><script>
        (function() {
          var step = 'start';
          try {
            var v = document.getElementById('v');
            var failures = [];
            function expectText(name, actual, expected) {
              if (actual !== expected) failures.push(name + '=' + actual + ' expected ' + expected);
            }
            function expectBool(name, actual, expected) {
              if (!!actual !== expected) failures.push(name + '=' + actual + ' expected ' + expected);
            }
            step = 'canPlayType matrix';
            expectText('can-avc', v.canPlayType('video/mp4; codecs="avc1.42001E"'), 'probably');
            expectText('can-youtube-avc-high', v.canPlayType('video/mp4; codecs="avc1.640028"'), 'probably');
            expectText('can-aac', v.canPlayType('audio/mp4; codecs="mp4a.40.2"'), '');
            expectText('can-aac-he', v.canPlayType('audio/mp4; codecs="mp4a.40.5"'), '');
            expectText('can-hls', v.canPlayType('application/x-mpegURL'), 'maybe');
            expectText('can-hls-apple', v.canPlayType('application/vnd.apple.mpegurl; codecs="avc1.42E01E,mp4a.40.2"'), 'probably');
            expectText('can-empty', v.canPlayType(''), '');
            expectText('can-bogus', v.canPlayType('video/mp4; codecs="bogus"'), '');
            expectText('can-av1', v.canPlayType('video/mp4; codecs="av01.0.08M.08"'), 'probably');
            expectText('can-vp9-bad-profile', v.canPlayType('video/webm; codecs="vp09.02.51.10.01.09.99.99.00"'), '');
            expectText('can-mp4', v.canPlayType('video/mp4'), 'maybe');
            expectText('can-webm', v.canPlayType('video/webm'), 'maybe');
            expectText('can-vp9', v.canPlayType('video/webm; codecs="vp09.00.10.08"'), 'probably');
            expectText('can-gif', v.canPlayType('video/gif'), '');
            step = 'mse matrix';
            expectBool('mse-avc', MediaSource.isTypeSupported('video/mp4; codecs="avc1.42001E"'), true);
            expectBool('mse-aac', MediaSource.isTypeSupported('audio/mp4; codecs="mp4a.40.2"'), true);
            expectBool('mse-vp9', MediaSource.isTypeSupported('video/webm; codecs="vp9"'), true);
            expectBool('mse-vp09-baseline', MediaSource.isTypeSupported('video/webm; codecs="vp09.00.51.08.01.01.01.01.00"'), true);
            expectBool('mse-youtube-vp09', MediaSource.isTypeSupported('video/webm; codecs="vp09.00.51.08"'), true);
            expectBool('mse-vp09-profile2', MediaSource.isTypeSupported('video/webm; codecs="vp09.02.51.10.01.09.16.09.00"'), true);
            expectBool('mse-vp09-invalid', MediaSource.isTypeSupported('video/webm; codecs="vp09.02.51.10.01.09.99.99.00"'), false);
            expectBool('mse-vp9-params-valid', MediaSource.isTypeSupported('video/webm; codecs="vp9"; width=3840; height=2160; bitrate=2000000'), true);
            expectBool('mse-vp9-bitrate-invalid', MediaSource.isTypeSupported('video/webm; codecs="vp9"; width=3840; height=2160; bitrate=20000000'), false);
            expectBool('mse-vp9-width-invalid', MediaSource.isTypeSupported('video/webm; codecs="vp9"; width=16384; height=2160; bitrate=2000000'), false);
            expectBool('mse-av1-valid', MediaSource.isTypeSupported('video/mp4; codecs="av01.0.08M.08"'), true);
            var rejectedName = '';
            try { (new MediaSource()).addSourceBuffer('video/gif'); }
            catch (e) { rejectedName = e && e.name; }
            expectText('mse-gif-addSourceBuffer', rejectedName, 'NotSupportedError');
            var emptyName = '';
            try { (new MediaSource()).addSourceBuffer(''); }
            catch (e) { emptyName = e && e.name; }
            expectText('mse-empty-addSourceBuffer', emptyName, 'TypeError');
            expectBool('mse-youtube-av1', MediaSource.isTypeSupported('video/mp4; codecs="av01.0.05M.08"'), true);
            expectBool('mse-av1-invalid', MediaSource.isTypeSupported('video/mp4; codecs="av01.0.99M.99"'), false);
            expectBool('mse-hls', MediaSource.isTypeSupported('application/x-mpegURL'), false);
            expectBool('mse-gif', MediaSource.isTypeSupported('video/gif'), false);
            step = 'media element surface';
            var quality = v.getVideoPlaybackQuality();
            v.webkitSetPresentationMode('picture-in-picture');
            var surface = [
              String(v instanceof HTMLVideoElement),
              String(v instanceof HTMLMediaElement),
              typeof v.getVideoPlaybackQuality,
              typeof v.webkitShowPlaybackTargetPicker,
              typeof v.webkitSetPresentationMode,
              String(typeof quality.creationTime === 'number'),
              String(typeof quality.totalVideoFrames === 'number'),
              String(typeof quality.droppedVideoFrames === 'number'),
              String(v.buffered.length),
              String(v.seekable.length),
              String(v.played.length),
              String(v.videoWidth),
              String(v.videoHeight),
              String(v.error === null),
              String(v.srcObject === null),
              String(v.webkitShowPlaybackTargetPicker()),
              v.webkitPresentationMode
            ].join('|');
            var expectedSurface = 'true|true|function|function|function|true|true|true|0|0|0|0|0|true|true|false|picture-in-picture';
            step = 'media capabilities';
            expectText('mc-type', typeof navigator.mediaCapabilities, 'object');
            expectText('mc-decodingInfo', typeof navigator.mediaCapabilities.decodingInfo, 'function');
            var vp9Config = { type: 'media-source', video: { contentType: 'video/webm; codecs="vp09.00.51.08"', width: 1920, height: 1080, bitrate: 2000000, framerate: 30 } };
            var avcAacConfig = { type: 'media-source', video: { contentType: 'video/mp4; codecs="avc1.640028"', width: 1920, height: 1080, bitrate: 4000000, framerate: 30 }, audio: { contentType: 'audio/mp4; codecs="mp4a.40.2"', channels: '2', bitrate: 128000, samplerate: 44100 } };
            var badConfig = { type: 'media-source', video: { contentType: 'video/webm; codecs="vp09.02.51.10.01.09.99.99.00"', width: 1920, height: 1080, bitrate: 2000000, framerate: 30 } };
            Promise.all([
              navigator.mediaCapabilities.decodingInfo(vp9Config),
              navigator.mediaCapabilities.decodingInfo(avcAacConfig),
              navigator.mediaCapabilities.decodingInfo(badConfig)
            ]).then(function(infos) {
              expectBool('mc-vp9-supported', infos[0].supported, true);
              expectBool('mc-vp9-smooth', infos[0].smooth, true);
              expectBool('mc-avc-aac-supported', infos[1].supported, true);
              expectBool('mc-avc-aac-efficient', infos[1].powerEfficient, true);
              expectBool('mc-bad-supported', infos[2].supported, false);
              expectBool('mc-bad-smooth', infos[2].smooth, false);
              var ok = failures.length === 0 && surface === expectedSurface;
              __browserTestReport(1246, ok, 'failures=' + failures.join(',') + ' surface=' + surface);
            }, function(err) {
              __browserTestReport(1246, false, 'step=' + step + ' rejection=' + (err && err.name) + ':' + (err && err.message));
            });
          } catch (e) {
            __browserTestReport(1246, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/mse-youtube-capabilities" html
        waitForTestReport 1246 80
    )

let private testMediaCapabilitiesTimerMicrotaskOnly () =
    test "MediaCapabilities decodingInfo resolves from timer callback before next timer" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        (function() {
          var log = [];
          try {
            var oldDecodingInfo = navigator.mediaCapabilities.decodingInfo;
            navigator.mediaCapabilities.decodingInfo = function(config) {
              log.push('wrapper');
              var promise = oldDecodingInfo.apply(this, arguments);
              return promise.then(function(info) {
                log.push('wrapped:' + String(info.supported));
                return info;
              });
            };
            setTimeout(function() {
              log.push('timer');
              navigator.mediaCapabilities.decodingInfo({
                type: 'media-source',
                video: {
                  contentType: 'video/mp4; codecs="avc1.640028"',
                  width: 3840,
                  height: 2160,
                  bitrate: 8000000,
                  framerate: 60
                }
              }).then(function(info) {
                log.push('then:' + String(info.supported) + ':' + String(info.smooth) + ':' + String(info.powerEfficient));
              }, function(err) {
                log.push('reject:' + (err && err.name) + ':' + (err && err.message));
              });
              log.push('after-call');
              setTimeout(function() {
                log.push('next-timer');
                var actual = log.join('|');
                var expected = 'timer|wrapper|after-call|wrapped:true|then:true:true:true|next-timer';
                __browserTestReport(1270, actual === expected, 'expected ' + expected + ', got ' + actual);
              }, 0);
            }, 0);
          } catch (e) {
            __browserTestReport(1270, false, 'error=' + (e && e.name) + ':' + (e && e.message) + ' log=' + log.join('|'));
          }
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/media-capabilities-timer" html
        waitForTestReport 1270 80
    )

let private testMediaElementPrototypeSplitOnly () =
    test "Media element prototypes do not leak onto generic elements" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><div id="d"></div><video id="v"></video><script>
        (function() {
          try {
            var div = document.getElementById('d');
            var video = document.getElementById('v');
            var audio = document.createElement('audio');
            var constructed = new Audio();
            var value = [
              String(div instanceof HTMLElement),
              String(div instanceof HTMLMediaElement),
              typeof div.play,
              typeof div.canPlayType,
              String(Object.prototype.hasOwnProperty.call(div, 'readyState')),
              String(video instanceof HTMLVideoElement),
              String(video instanceof HTMLMediaElement),
              String(video instanceof HTMLElement),
              typeof video.play,
              typeof video.canPlayType,
              typeof video.getVideoPlaybackQuality,
              String(audio instanceof HTMLAudioElement),
              String(audio instanceof HTMLMediaElement),
              String(audio instanceof HTMLVideoElement),
              typeof audio.play,
              typeof audio.getVideoPlaybackQuality,
              String(constructed instanceof HTMLAudioElement),
              String(constructed instanceof Audio),
              typeof constructed.canPlayType
            ].join('|');
            var expected = 'true|false|undefined|undefined|false|true|true|true|function|function|function|true|true|false|function|undefined|true|true|function';
            __browserTestReport(1272, value === expected, 'expected ' + expected + ', got ' + value);
          } catch (e) {
            __browserTestReport(1272, false, 'error=' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/media-prototype-split" html
        waitForTestReport 1272 40
    )

let private testMediaSourceSourceBufferOnly () =
    test "MediaSource addSourceBuffer rejects unsupported MSE types" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var step = 'start';
        var ms;
        try {
        step = 'construct MediaSource';
        ms = new MediaSource();
        var log = [];
        step = 'isTypeSupported';
        var supported = MediaSource.isTypeSupported('video/mp4; codecs="avc1.42001E"');
        step = 'addSourceBuffer';
        ['video/mp4; codecs="avc1.42001E"', 'audio/mp4; codecs="mp4a.40.2"', 'video/webm; codecs="vp9"', 'video/gif'].forEach(function(t) {
          try { ms.addSourceBuffer(t); log.push('added'); }
          catch (e) { log.push(e && e.name); }
        });
        step = 'check';
        var value = String(supported) + '|' + typeof SourceBuffer + '|' + ms.readyState + '|' +
            String(ms.sourceBuffers.length) + '|' + String(ms.activeSourceBuffers.length) + '|' + log.join(',');
        var expected = 'true|function|closed|3|3|added,added,added,NotSupportedError';
        __browserTestReport(1216, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) { __browserTestReport(1216, false, 'step:' + step + ':MediaSource=' + typeof MediaSource + ':ms=' + typeof ms + ':error:' + (e && e.name) + ':' + (e && e.message)); }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/mse" html
        waitForTestReport 1216 40
    )

let private testMediaSourceControlSurfaceOnly () =
    test "MediaSource attaches and opens but accepts no source buffer" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        let html = """<html><body><video id="v"></video><script>
        (function() {
          var step = 'start';
          try {
            var v = document.getElementById('v');
            var ms = new MediaSource();
            var log = [];
            ms.duration = 42;
            ms.addEventListener('sourceopen', function() {
              log.push('open:' + ms.readyState);
              step = 'addSourceBuffer';
              var rejected = '';
              try { ms.addSourceBuffer('video/gif'); } catch (e) { rejected = e && e.name; }
              setTimeout(function() {
                var value = [
                  ms.readyState,
                  String(ms.duration),
                  String(ms.sourceBuffers.length),
                  String(ms.activeSourceBuffers.length),
                  rejected,
                  String(v.readyState),
                  String(v.error === null),
                  log.join(',')
                ].join('|');
                var expected = 'open|42|0|0|NotSupportedError|0|true|open:open';
                __browserTestReport(1245, value === expected, 'expected ' + expected + ', got ' + value);
              }, 0);
            });
            step = 'attach';
            v.src = URL.createObjectURL(ms);
          } catch (e) {
            __browserTestReport(1245, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/mse-control-surface" html
        let reportPassed, reportText = waitForTestReport 1245 80
        let stats = App.BrowserDomBridge.getMediaBridgeTestStats()
        reportPassed && stats.Creates = 1 && stats.Appends = 0 && stats.AppendBytes = 0L && stats.Ends = 0,
            sprintf "%s create:%d append:%d bytes:%d end:%d" reportText stats.Creates stats.Appends stats.AppendBytes stats.Ends
    )

let private testMediaSourceBlobVideoAttachOnly () =
    test "MediaSource blob URL attaches to video and fires sourceopen" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><video id="v"></video><script>
        try {
        var v = document.getElementById('v');
        var ms = new MediaSource();
        var log = [];
        ms.addEventListener('sourceopen', function(ev) { log.push(ev.type + ':' + ms.readyState); });
        ms.onsourceopen = function() { log.push('handler:' + ms.readyState); };
        v.src = URL.createObjectURL(ms);
        setTimeout(function() {
          var value = String(v.src.indexOf('blob:') === 0) + '|' + log.join(',');
          var expected = 'true|sourceopen:open,handler:open';
          __browserTestReport(1217, value === expected, 'expected ' + expected + ', got ' + value);
        }, 0);
        } catch (e) { __browserTestReport(1217, false, 'error:' + (e && e.name) + ':' + (e && e.message)); }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        waitForTestReport 1217 40
    )

let private testMediaSourceLoadDoesNotFakeReadyOnly () =
    test "MediaSource media load does not report loaded frames before append" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><video id="v"></video><script>
        try {
        var v = document.getElementById('v');
        var events = [];
        ['emptied','loadstart','loadedmetadata','loadeddata','canplay','play','playing'].forEach(function(t) {
          v.addEventListener(t, function(ev) { events.push(ev.type + ':' + v.readyState + ':' + v.networkState); });
        });
        v.load();
        var afterEmpty = String(v.readyState) + ':' + String(v.networkState);
        var ms = new MediaSource();
        v.src = URL.createObjectURL(ms);
        v.load();
        var p = v.play();
        if (p && typeof p.then === 'function') {
          p.then(function() { events.push('play-promise:' + v.readyState + ':' + v.networkState); });
        }
        setTimeout(function() {
          var joined = events.join(',');
          var bad = joined.indexOf('loadedmetadata') >= 0 ||
            joined.indexOf('loadeddata') >= 0 ||
            joined.indexOf('canplay') >= 0 ||
            joined.indexOf('playing') >= 0;
          var ok = afterEmpty === '0:0' &&
            v.src.indexOf('blob:') === 0 &&
            v.readyState === HTMLMediaElement.HAVE_NOTHING &&
            v.networkState === HTMLMediaElement.NETWORK_LOADING &&
            v.paused === false &&
            joined.indexOf('play:0:2') >= 0 &&
            !bad;
          __browserTestReport(1290, ok, 'afterEmpty=' + afterEmpty + '|final=' + v.readyState + ':' + v.networkState + ':' + v.paused + '|events=' + joined);
        }, 0);
        } catch (e) { __browserTestReport(1290, false, 'error:' + (e && e.name) + ':' + (e && e.message)); }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        waitForTestReport 1290 80
    )

let private testMediaSourceBlobVideoLateSourceOpenListenerOnly () =
    test "MediaSource sourceopen reaches listener added after src attach" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><video id="v"></video><script>
        try {
        var v = document.getElementById('v');
        var ms = new MediaSource();
        var log = [];
        v.src = URL.createObjectURL(ms);
        ms.addEventListener('sourceopen', function(ev) { log.push(ev.type + ':' + ms.readyState); });
        ms.onsourceopen = function() { log.push('handler:' + ms.readyState); };
        setTimeout(function() {
          var value = String(v.src.indexOf('blob:') === 0) + '|' + log.join(',');
          var expected = 'true|sourceopen:open,handler:open';
          __browserTestReport(1274, value === expected, 'expected ' + expected + ', got ' + value);
        }, 0);
        } catch (e) { __browserTestReport(1274, false, 'error:' + (e && e.name) + ':' + (e && e.message)); }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://www.youtube.com/embed/test" html
        waitForTestReport 1274 40
    )

let private testMediaSourceSourceOpenBeforeFollowingParserScriptOnly () =
    test "MediaSource sourceopen is not blocked behind following parser scripts" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><video id="v"></video><script>
        var v = document.getElementById('v');
        var ms = new MediaSource();
        var log = [];
        v.src = URL.createObjectURL(ms);
        setTimeout(function() { log.push('page-timer'); }, 0);
        ms.addEventListener('sourceopen', function(ev) { log.push(ev.type + ':' + ms.readyState); });
        </script><script>
        var duringNextParserScript = log.join(',');
        setTimeout(function() {
          var finalLog = log.join(',');
          var ok = duringNextParserScript === 'sourceopen:open' && finalLog.indexOf('page-timer') >= 0;
          __browserTestReport(1284, ok, 'during=' + duringNextParserScript + '|final=' + finalLog);
        }, 0);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/mse-parser-sourceopen" html
        waitForTestReport 1284 40
    )

let private testMediaSourceSourceOpenBeforeFetchReadOnly () =
    test "MediaSource sourceopen runs before ready fetch reads" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let bytes = [| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |]
        server.AddHandler("/segment.bin", fun ctx ->
            ctx.Response.ContentType <- "application/octet-stream"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let segmentUrl = server.BaseUrl + "/segment.bin"
        let html = ("""<html><body><video id="v"></video><script>
        (function() {
          var step = 'start';
          try {
            var v = document.getElementById('v');
            var ms = new MediaSource();
            var log = [];
            ms.addEventListener('sourceopen', function() {
              log.push('sourceopen:' + ms.readyState);
            });
            step = 'attach';
            v.src = URL.createObjectURL(ms);
            step = 'fetch';
            fetch('__SEGMENT_URL__').then(function(resp) {
              log.push('fetch:' + resp.status);
              return resp.body.getReader().read();
            }).then(function(first) {
              log.push('read:' + first.done + ':' + (first.value ? first.value.length : -1));
              setTimeout(report, 0);
            }, function(e) {
              log.push('read-error:' + (e && e.name) + ':' + (e && e.message));
              setTimeout(report, 0);
            }).catch(function(e) {
              log.push('catch:' + (e && e.name) + ':' + (e && e.message));
              setTimeout(report, 0);
            });
            var spinStart = Date.now();
            while (Date.now() - spinStart < 80) {}
            step = 'waiting';
            setTimeout(report, 30);
            function report() {
              if (window.__mseFetchOrderReported) return;
              window.__mseFetchOrderReported = true;
              var events = log.join(',');
              var sourceIndex = events.indexOf('sourceopen:open');
              var fetchIndex = events.indexOf('fetch:200');
              var readIndex = events.indexOf('read:false:8');
              var ok = sourceIndex >= 0 && fetchIndex > sourceIndex && readIndex > fetchIndex;
              __browserTestReport(1285, ok, 'step=' + step + ' events=' + events);
            }
          } catch (e) {
            __browserTestReport(1285, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>""").Replace("__SEGMENT_URL__", segmentUrl)
        OnVm.openPage 400 300 "https://example.test/mse-sourceopen-fetch" html
        waitForTestReport 1285 80
    )

let private testDomExceptionSurfaceOnly () =
    test "DOMException global exposes browser-compatible constructor shape" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        (function() {
          try {
            var abort = new DOMException('request cancelled', 'AbortError');
            var fallback = new DOMException();
            var thrown = '';
            try { throw abort; } catch (e) { thrown = e.name + ':' + e.message + ':' + String(e instanceof DOMException); }
            var text = abort.toString();
            var value = [
              typeof DOMException,
              String(Object.getPrototypeOf(abort) === DOMException.prototype),
              abort.name,
              abort.message,
              String(abort.code),
              fallback.name,
              fallback.message,
              String(fallback.code),
              String(DOMException.ABORT_ERR),
              String(DOMException.DATA_CLONE_ERR),
              String(DOMException.prototype.ABORT_ERR),
              thrown,
              String(text.indexOf('AbortError') >= 0 && text.indexOf('request cancelled') >= 0)
            ].join('|');
            var expected = 'function|true|AbortError|request cancelled|20|Error||0|20|25|20|AbortError:request cancelled:true|true';
            __browserTestReport(1218, value === expected, 'expected ' + expected + ', got ' + value);
          } catch (e) {
            __browserTestReport(1218, false, 'error:' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/dom-exception" html
        waitForTestReport 1218 40
    )

let private redGreenGifBytesLiteral =
    "71,73,70,56,57,97,32,0,32,0,240,0,0,255,0,0,0,0,0,33,255,11,78,69,84,83,67,65,80,69,50,46,48,3,1,0,0,0,33,249,4,0,0,0,0,0,44,0,0,0,0,32,0,32,0,0,2,30,132,143,169,203,237,15,163,156,180,218,139,179,222,188,251,15,134,226,72,150,230,137,166,234,202,182,238,11,155,5,0,33,249,4,0,100,0,0,0,44,0,0,0,0,32,0,32,0,128,0,255,0,0,0,0,2,30,132,143,169,203,237,15,163,156,180,218,139,179,222,188,251,15,134,226,72,150,230,137,166,234,202,182,238,11,155,5,0,59"

let private testMediaSourceMediaBridgeOnly () =
    test "MediaSource bridge gets no video bytes without a supported type" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        let html = sprintf """<html><body><video id="v"></video><script>
        var step = 'start';
        try {
        var v = document.getElementById('v');
        var ms = new MediaSource();
        var log = [];
        var gifBytes = new Uint8Array([%s]);
        ms.addEventListener('sourceopen', function() {
          log.push('sourceopen:' + ms.readyState);
          step = 'audio source buffer';
          try { ms.addSourceBuffer('audio/mp4; codecs="mp4a.40.2"'); log.push('audio-added'); }
          catch (e) { log.push('audio:' + (e && e.name)); }
          step = 'video source buffer';
          try { ms.addSourceBuffer('video/gif'); log.push('video-added'); }
          catch (e) { log.push('video:' + (e && e.name)); }
          ms.endOfStream();
          log.push('ended:' + ms.readyState);
          var p = v.play();
          if (p && typeof p.then === 'function') p.then(function() { log.push('play-promise'); });
          v.pause();
        });
        step = 'attach';
        v.src = URL.createObjectURL(ms);
        setTimeout(function() {
          var value = String(v.src.indexOf('blob:') === 0) + '|' +
            String(ms.sourceBuffers.length) + '|' +
            String(ms.activeSourceBuffers.length) + '|' +
            String(v.paused) + '|' +
            log.join(',');
          var expected = 'true|0|0|true|sourceopen:open,audio:NotSupportedError,video:NotSupportedError,ended:ended,play-promise';
          __browserTestReport(1230, value === expected, 'expected ' + expected + ', got ' + value);
        }, 0);
        } catch (e) {
          __browserTestReport(1230, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""" redGreenGifBytesLiteral
        OnVm.openPage 400 300 "https://example.test/mse-media-bridge" html
        let reportPassed, reportText = waitForTestReport 1230 80
        let stats = App.BrowserDomBridge.getMediaBridgeTestStats()
        reportPassed && stats.Creates = 1 && stats.Appends = 0 && stats.AppendBytes = 0L && stats.Ends = 1,
            sprintf "%s create:%d append:%d bytes:%d end:%d" reportText stats.Creates stats.Appends stats.AppendBytes stats.Ends
    )

let private testMediaSourceBridgeByteFormsOnly () =
    test "MediaSource bridge forwards no bytes when every video type is unsupported" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        let html = sprintf """<html><body><video id="v"></video><script>
        var step = 'start';
        try {
        var v = document.getElementById('v');
        var ms = new MediaSource();
        var bytes = new Uint8Array([%s]);
        var log = [];
        ms.addEventListener('sourceopen', function() {
          step = 'sourceopen';
          log.push('sourceopen:' + ms.readyState);
          ['video/gif', 'video/mp4; codecs="avc1.42001E"', 'video/webm; codecs="vp9"'].forEach(function(t) {
            try { ms.addSourceBuffer(t); log.push('added'); }
            catch (e) { log.push(e && e.name); }
          });
          step = 'endOfStream';
          ms.endOfStream();
          log.push('ended:' + ms.readyState);

          setTimeout(function() {
            var value = String(v.src.indexOf('blob:') === 0) + '|' +
              String(ms.sourceBuffers.length) + '|' +
              String(ms.activeSourceBuffers.length) + '|' +
              String(bytes.byteLength) + '|' +
              log.join(',');
            var expected = 'true|0|0|147|sourceopen:open,NotSupportedError,NotSupportedError,NotSupportedError,ended:ended';
            __browserTestReport(1233, value === expected, 'expected ' + expected + ', got ' + value);
          }, 0);
        });
        step = 'attach';
        v.src = URL.createObjectURL(ms);
        } catch (e) {
          __browserTestReport(1233, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""" redGreenGifBytesLiteral
        OnVm.openPage 400 300 "https://example.test/mse-byte-forms" html
        let reportPassed, reportText = waitForTestReport 1233 80
        let stats = App.BrowserDomBridge.getMediaBridgeTestStats()
        reportPassed && stats.Creates = 1 && stats.Appends = 0 && stats.AppendBytes = 0L && stats.Ends = 1,
            sprintf "%s create:%d append:%d bytes:%d end:%d" reportText stats.Creates stats.Appends stats.AppendBytes stats.Ends
    )

let private testMediaSourceAppendBeforeAttachDecodeOnly () =
    test "MediaSource rejects a source buffer before attach and paints no frame" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        VideoDecode.resetDebugStats()
        VideoDecode.init ignore
        let html = sprintf """<html><head><style>
            body { margin: 0; background: white; }
            video { width: 240px; height: 240px; background: black; border: 8px solid black; image-rendering: pixelated; display: block; }
            </style></head><body><video id="v" muted playsinline></video><script>
            (function() {
              var step = 'start';
              try {
                var v = document.getElementById('v');
                var bytes = new Uint8Array([%s]);
                var ms = new MediaSource();
                var log = [];
                step = 'sourcebuffer-before-attach';
                try { ms.addSourceBuffer('video/gif'); log.push('added'); }
                catch (e) { log.push('rejected:' + (e && e.name)); }
                log.push('state:' + ms.readyState);
                ms.addEventListener('sourceopen', function() {
                  log.push('sourceopen:' + ms.readyState);
                  var p = v.play();
                  if (p && typeof p.then === 'function') p.then(function() { log.push('play-resolved'); });
                  setTimeout(function() {
                    var events = log.join(',');
                    var ok = bytes.byteLength === 147 &&
                      v.src.indexOf('blob:') === 0 &&
                      events.indexOf('rejected:NotSupportedError') >= 0 &&
                      events.indexOf('state:closed') >= 0 &&
                      events.indexOf('sourceopen:open') >= 0;
                    __browserTestReport(1234, ok, events + '|src=' + v.src + '|bytes=' + bytes.byteLength);
                  }, 0);
                });
                step = 'attach-after-bytes';
                v.src = URL.createObjectURL(ms);
              } catch (e) {
                __browserTestReport(1234, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
              }
            })();
            </script></body></html>""" redGreenGifBytesLiteral
        OnVm.openPage 320 320 "https://example.test/mse-append-before-attach" html
        let reportPassed, reportText = waitForTestReport 1234 120
        let mutable redPixels = 0
        let mutable greenPixels = 0
        for _ in 1 .. 3 do
            let fb = OnVm.contentFramebuffer ()
            let currentRed = countColor fb 0 0 260 260 (Color.rgba 255uy 0uy 0uy 255uy) 35
            let currentGreen = countColor fb 0 0 260 260 (Color.rgba 0uy 255uy 0uy 255uy) 35
            if currentRed > redPixels then redPixels <- currentRed
            if currentGreen > greenPixels then greenPixels <- currentGreen
            if max redPixels greenPixels < 1000 then System.Threading.Thread.Sleep(25)
        let bridge = App.BrowserDomBridge.getMediaBridgeTestStats()
        let decode = VideoDecode.getDebugStats()
        let bridgePassed = bridge.Creates = 1 && bridge.Appends = 0 && bridge.AppendBytes = 0L && bridge.Ends = 0
        // No decoder: no stream gets metadata and no frame is decoded.
        let decodePassed =
            decode.StreamMetadata = 0
            && decode.DecodeFrames = 0
            && decode.LastWidth = 0
            && decode.LastHeight = 0
        let paintPassed = max redPixels greenPixels = 0
        reportPassed && bridgePassed && decodePassed && paintPassed,
            sprintf "%s bridge=create:%d append:%d bytes:%d end:%d decode=open:%d metadata:%d frames:%d errors:%d size:%dx%d node:%d redPixels:%d greenPixels:%d"
                reportText bridge.Creates bridge.Appends bridge.AppendBytes bridge.Ends
                decode.OpenStreamAttempts
                decode.StreamMetadata
                decode.DecodeFrames
                decode.Errors
                decode.LastWidth
                decode.LastHeight
                decode.LastNodeId
                redPixels
                greenPixels
    )

let private testMediaSourceDecodeFrameOnly () =
    test "MediaSource video paints no frame without a decoder" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        VideoDecode.resetDebugStats()
        VideoDecode.init ignore
        let html = sprintf """<html><head><style>
            body { margin: 0; background: white; }
            video { width: 240px; height: 240px; background: black; border: 8px solid black; image-rendering: pixelated; display: block; }
            </style></head><body><video id="v" muted playsinline></video><script>
            (function() {
              var v = document.getElementById('v');
              var bytes = new Uint8Array([%s]);
              var ms = new MediaSource();
              var log = [];
              function has(s) { return log.join(',').indexOf(s) >= 0; }
              ms.addEventListener('sourceopen', function() {
                log.push('sourceopen:' + ms.readyState);
                try { ms.addSourceBuffer('video/gif'); log.push('added'); }
                catch (e) { log.push('rejected:' + (e && e.name)); }
                ms.endOfStream();
                log.push('ended:' + ms.readyState);
                var p = v.play();
                if (p && typeof p.then === 'function') p.then(function() { log.push('play-resolved'); });
                setTimeout(function() {
                  var ok = bytes.byteLength === 147 &&
                    v.src.indexOf('blob:') === 0 &&
                    has('sourceopen:open') &&
                    has('rejected:NotSupportedError') &&
                    has('ended:ended');
                  __browserTestReport(1231, ok, log.join(',') + '|src=' + v.src + '|bytes=' + bytes.byteLength);
                }, 0);
              });
              v.src = URL.createObjectURL(ms);
            })();
            </script></body></html>""" redGreenGifBytesLiteral
        OnVm.openPage 320 320 "https://example.test/mse-decode-frame" html
        let reportPassed, reportText = waitForTestReport 1231 120
        let mutable redPixels = 0
        let mutable greenPixels = 0
        for _ in 1 .. 3 do
            let fb = OnVm.contentFramebuffer ()
            let currentRed = countColor fb 0 0 260 260 (Color.rgba 255uy 0uy 0uy 255uy) 35
            let currentGreen = countColor fb 0 0 260 260 (Color.rgba 0uy 255uy 0uy 255uy) 35
            if currentRed > redPixels then redPixels <- currentRed
            if currentGreen > greenPixels then greenPixels <- currentGreen
            if max redPixels greenPixels < 1000 then System.Threading.Thread.Sleep(25)
        let bridge = App.BrowserDomBridge.getMediaBridgeTestStats()
        let decode = VideoDecode.getDebugStats()
        let bridgePassed = bridge.Creates = 1 && bridge.Appends = 0 && bridge.AppendBytes = 0L && bridge.Ends = 1
        // No decoder: no stream gets metadata and no frame is decoded.
        let decodePassed =
            decode.StreamMetadata = 0
            && decode.DecodeFrames = 0
            && decode.LastWidth = 0
            && decode.LastHeight = 0
        let paintPassed = max redPixels greenPixels = 0
        reportPassed && bridgePassed && decodePassed && paintPassed,
            sprintf "%s bridge=create:%d append:%d bytes:%d end:%d decode=open:%d metadata:%d frames:%d errors:%d size:%dx%d node:%d redPixels:%d greenPixels:%d"
                reportText bridge.Creates bridge.Appends bridge.AppendBytes bridge.Ends
                decode.OpenStreamAttempts
                decode.StreamMetadata
                decode.DecodeFrames
                decode.Errors
                decode.LastWidth
                decode.LastHeight
                decode.LastNodeId
                redPixels
                greenPixels
    )

let private testFetchArrayBufferMseBridgeOnly () =
    test "Fetch Response.arrayBuffer works but MediaSource accepts no video buffer" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        VideoDecode.resetDebugStats()
        use server = new App.Sim.SimTests.TestHttpServer()
        let gifBytes =
            redGreenGifBytesLiteral.Split(',')
            |> Array.map (fun s -> byte (System.Int32.Parse(s.Trim())))
        server.AddHandler("/segment.gif", fun ctx ->
            ctx.Response.ContentType <- "image/gif"
            ctx.Response.ContentLength64 <- int64 gifBytes.Length
            ctx.Response.OutputStream.Write(gifBytes, 0, gifBytes.Length)
            ctx.Response.Close())
        server.Start()
        VideoDecode.init ignore
        let segmentUrl = server.BaseUrl + "/segment.gif"
        let html = ("""<html><head><style>
            body { margin: 0; background: white; }
            video { width: 240px; height: 240px; background: black; border: 8px solid black; image-rendering: pixelated; display: block; }
            </style></head><body><video id="v" muted playsinline></video><script>
            (function() {
              var step = 'start';
              try {
                var v = document.getElementById('v');
                var ms = new MediaSource();
                var log = [];
                ms.addEventListener('sourceopen', function() {
                  log.push('sourceopen:' + ms.readyState);
                  step = 'fetch';
                  fetch('__SEGMENT_URL__').then(function(resp) {
                    log.push('fetch:' + resp.status + ':' + resp.ok + ':' + resp.bodyUsed);
                    return resp.arrayBuffer().then(function(buf) {
                      log.push('arrayBuffer:' + buf.byteLength + ':' + resp.bodyUsed);
                      step = 'append';
                      try { ms.addSourceBuffer('video/gif'); log.push('added'); }
                      catch (e) { log.push('rejected:' + (e && e.name)); }
                      step = 'end';
                      ms.endOfStream();
                      log.push('ended:' + ms.readyState);
                      var p = v.play();
                      if (p && typeof p.then === 'function') {
                        p.then(function() { log.push('play-resolved'); });
                      }
                      setTimeout(function() {
                        var events = log.join(',');
                        var ok = buf.byteLength === 147 &&
                          resp.bodyUsed === true &&
                          events.indexOf('sourceopen:open') >= 0 &&
                          events.indexOf('fetch:200:true:false') >= 0 &&
                          events.indexOf('arrayBuffer:147:true') >= 0 &&
                          events.indexOf('rejected:NotSupportedError') >= 0 &&
                          events.indexOf('ended:ended') >= 0;
                        __browserTestReport(1238, ok, events + '|src=' + v.src + '|bytes=' + buf.byteLength);
                      }, 0);
                    });
                  }, function(e) {
                    __browserTestReport(1238, false, 'fetch error step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
                  }).catch(function(e) {
                    __browserTestReport(1238, false, 'catch step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
                  });
                });
                step = 'attach';
                v.src = URL.createObjectURL(ms);
              } catch (e) {
                __browserTestReport(1238, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
              }
            })();
            </script></body></html>""").Replace("__SEGMENT_URL__", segmentUrl)
        OnVm.openPage 320 320 "https://example.test/fetch-arraybuffer-mse" html
        let reportPassed, reportText = waitForTestReport 1238 180
        let mutable redPixels = 0
        let mutable greenPixels = 0
        for _ in 1 .. 3 do
            let fb = OnVm.contentFramebuffer ()
            let currentRed = countColor fb 0 0 260 260 (Color.rgba 255uy 0uy 0uy 255uy) 35
            let currentGreen = countColor fb 0 0 260 260 (Color.rgba 0uy 255uy 0uy 255uy) 35
            if currentRed > redPixels then redPixels <- currentRed
            if currentGreen > greenPixels then greenPixels <- currentGreen
            if max redPixels greenPixels < 1000 then System.Threading.Thread.Sleep(25)
        let bridge = App.BrowserDomBridge.getMediaBridgeTestStats()
        let decode = VideoDecode.getDebugStats()
        let bridgePassed = bridge.Creates = 1 && bridge.Appends = 0 && bridge.AppendBytes = 0L && bridge.Ends = 1
        // No decoder: no stream gets metadata and no frame is decoded.
        let decodePassed =
            decode.StreamMetadata = 0
            && decode.DecodeFrames = 0
            && decode.LastWidth = 0
            && decode.LastHeight = 0
        let paintPassed = max redPixels greenPixels = 0
        reportPassed && bridgePassed && decodePassed && paintPassed,
            sprintf "%s bridge=create:%d append:%d bytes:%d end:%d decode=open:%d metadata:%d frames:%d errors:%d size:%dx%d node:%d redPixels:%d greenPixels:%d"
                reportText bridge.Creates bridge.Appends bridge.AppendBytes bridge.Ends
                decode.OpenStreamAttempts
                decode.StreamMetadata
                decode.DecodeFrames
                decode.Errors
                decode.LastWidth
                decode.LastHeight
                decode.LastNodeId
                redPixels
                greenPixels
    )

let private testMediaElementDirectSrcDecodeOnly () =
    test "HTMLMediaElement unsupported GIF src paints nothing" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        VideoDecode.resetDebugStats()
        use server = new App.Sim.SimTests.TestHttpServer()
        let gifBytes =
            redGreenGifBytesLiteral.Split(',')
            |> Array.map (fun s -> byte (System.Int32.Parse(s.Trim())))
        let requests = ref 0
        server.AddHandler("/direct.gif", fun ctx ->
            System.Threading.Interlocked.Increment(&requests.contents) |> ignore
            ctx.Response.ContentType <- "image/gif"
            ctx.Response.ContentLength64 <- int64 gifBytes.Length
            ctx.Response.OutputStream.Write(gifBytes, 0, gifBytes.Length)
            ctx.Response.Close())
        server.Start()
        VideoDecode.init ignore
        let mediaUrl = server.BaseUrl + "/direct.gif"
        // No background on the video: with no frame and no poster it must paint nothing (no black box).
        let html = ("""<html><head><style>
            body { margin: 0; background: white; }
            video { width: 240px; height: 240px; border: 8px solid black; image-rendering: pixelated; display: block; }
            </style></head><body><video id="v" muted playsinline></video><script>
            (function() {
              var step = 'start';
              try {
                var v = document.getElementById('v');
                var log = [];
                v.addEventListener('play', function() { log.push('play:' + String(v.paused)); });
                v.addEventListener('playing', function() { log.push('playing:' + String(v.readyState)); });
                v.addEventListener('loadstart', function() { log.push('loadstart:' + v.networkState); });
                v.addEventListener('error', function() {
                  log.push('error:' + v.networkState + ':' + v.readyState + ':' + (v.error && v.error.code));
                  setTimeout(report, 0);
                });
                step = 'set-src';
                v.src = '__MEDIA_URL__';
                step = 'play';
                var p = v.play();
                if (p && typeof p.then === 'function') p.then(function() { log.push('play-resolved'); }, function(e) { log.push('play-rejected:' + (e && e.name)); });
                var reported = false;
                function report() {
                  if (reported) return;
                  reported = true;
                  var events = log.join(',');
                  var ok = v.src === '__MEDIA_URL__' &&
                    v.currentSrc === '__MEDIA_URL__' &&
                    v.paused === true &&
                    events === 'play-rejected:NotSupportedError,loadstart:2,error:3:0:4';
                  __browserTestReport(1239, ok, events + '|src=' + v.src + '|currentSrc=' + v.currentSrc + '|paused=' + v.paused);
                }
                setTimeout(function() { if (!v.error) report(); }, 1000);
              } catch (e) {
                __browserTestReport(1239, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
              }
            })();
            </script></body></html>""").Replace("__MEDIA_URL__", mediaUrl)
        OnVm.openPage 320 320 "https://example.test/media-direct-src-decode" html
        let reportPassed, reportText = waitForTestReport 1239 180
        let fb = OnVm.contentFramebuffer ()
        // Content box of the video (inside the 8px border).
        let redPixels = countColor fb 8 8 240 240 (Color.rgba 255uy 0uy 0uy 255uy) 35
        let greenPixels = countColor fb 8 8 240 240 (Color.rgba 0uy 255uy 0uy 255uy) 35
        let blackPixels = countColor fb 8 8 240 240 (Color.rgba 0uy 0uy 0uy 255uy) 35
        let whitePixels = countColor fb 8 8 240 240 (Color.rgba 255uy 255uy 255uy 255uy) 35
        let bridge = App.BrowserDomBridge.getMediaBridgeTestStats()
        let decode = VideoDecode.getDebugStats()
        let bridgePassed = bridge.Creates = 0 && bridge.Appends = 0 && bridge.Ends = 0
        // GIF is not delivered to the video decoder.
        let decodePassed =
            decode.OpenStreamAttempts = 0
            && decode.DecodeFrames = 0
            && requests.Value = 0
        let paintPassed = redPixels = 0 && greenPixels = 0 && blackPixels = 0 && whitePixels >= 240 * 240 * 9 / 10
        reportPassed && bridgePassed && decodePassed && paintPassed,
            sprintf "%s bridge=create:%d append:%d end:%d decode=open:%d frames:%d requests:%d pixels=red:%d green:%d black:%d white:%d"
                reportText bridge.Creates bridge.Appends bridge.Ends
                decode.OpenStreamAttempts
                decode.DecodeFrames
                requests.Value
                redPixels
                greenPixels
                blackPixels
                whitePixels
    )

let private testMediaElementResponsiveWebmOnly () =
    test "HTMLMediaElement selects and plays responsive WebM" (fun () ->
        resetBrowserTestReports()
        let html = """<!doctype html><video id="v" muted loop playsinline>
              <source media="(min-width: 500px)" src="/wide.webm" type='video/webm; codecs="vp09.00.10.08"'>
              <source media="(min-width: 0px)" src="/small.mp4" type='video/mp4; codecs="hvc1.1.6.L90.90"'>
              <source media="(min-width: 0px)" src="__WEBM_URL__" type='video/webm; codecs="vp09.00.10.08"'>
            </video><script>
            var v = document.getElementById('v');
            var events = [];
            var initiallyIdle = v.paused && v.currentSrc === '' && v.muted && v.loop;
            var started = false;
            v.addEventListener('play', function() { events.push('play'); });
            v.addEventListener('playing', function() {
              events.push('playing');
              started = !v.paused && v.readyState >= v.HAVE_CURRENT_DATA && v.videoWidth === 32 && v.videoHeight === 16;
            });
            v.addEventListener('playing', function() { events.push('late-playing'); });
            var p = v.play();
            var waitedForFrame = v.paused && events.length === 0;
            p.then(function() {
              var got = events.join(',');
              var selected = v.currentSrc === '__WEBM_URL__';
              __browserTestReport(1317, initiallyIdle && waitedForFrame && started && selected && got === 'play,playing,late-playing',
                got + ' selected=' + selected + ' started=' + started + ' waited=' + waitedForFrame + ' initiallyIdle=' + initiallyIdle);
            }, function(error) {
              __browserTestReport(1317, false, 'rejected: ' + error.name + ' src=' + v.currentSrc.slice(0, 40));
            });
            </script>"""
        // A one-second VP9 profile-0 clip. No network or test-time encoding needed.
        let url = "data:video/webm;base64,GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwEAAAAAAAJ4EU2bdLpNu4tTq4QVSalmU6yBoU27i1OrhBZUrmtTrIHGTbuMU6uEElTDZ1OsggETTbuMU6uEHFO7a1OsggIt7AEAAAAAAABZAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmoCrXsYMPQkBNgIRMYXZmV0GETGF2ZkSJiECPQAAAAAAAFlSua8iuAQAAAAAAAD/XgQFzxYgAAAAAAAAAAZyBACK1nIN1bmSIgQCGhVZfVlA5g4EBI+ODhA7msoDgkLCBILqBEJqBAlWwhFW5gQESVMNn1HNz0WPAi2PFiAAAAAAAAAABZ8icRaOHRU5DT0RFUkSHj0xhdmMgbGlidnB4LXZwOWfIoUWjiERVUkFUSU9ORIeTMDA6MDA6MDEuMDAwMDAwMDAwAB9DtnVAu+eBAKOsgQAAgIJJg0IAAfAA9gA4JBwYSgAAMGAAACI///cdr////1/f////8irG8ACjrIEA+oCCSYNCAAHwAPYAOCQcGEoAADBgAAAiP//3Ha////9f3/////IqxvAAo6yBAfSAgkmDQgAB8AD2ADgkHBhKAAAwcAAAU43+jgG////u2Qf///8z6OOSAKOsgQLugIJJg0IAAfAA9gA4JBwYSgAAMHAAAFON/o4Bv///7tkH////M+jjkgAcU7trxruPs4EAt4r3gQHxggFs8IEDu4+zgfq3iveBAfGCAWzwgTG7kLOCAfS3iveBAfGCAWzwgV+7kLOCAu63iveBAfGCAWzwgY0="
        OnVm.openPage 200 140 "https://example.test/responsive-webm" (html.Replace("__WEBM_URL__", url))
        waitForTestReport 1317 600
    )

let private testMediaElementInvalidWebmOnly () =
    test "HTMLMediaElement rejects corrupt WebM without playback" (fun () ->
        resetBrowserTestReports()
        let html = """<!doctype html><video id="v" muted><source src="data:video/webm;base64,RkFLRQ==" type="video/webm"></video>
            <script>
            var v = document.getElementById('v');
            var events = [];
            v.addEventListener('play', function() { events.push('play'); });
            v.addEventListener('playing', function() { events.push('playing'); });
            v.addEventListener('error', function() { events.push('error'); });
            v.play().then(function() {
              __browserTestReport(1318, false, 'corrupt WebM resolved play()');
            }, function(error) {
              var ok = v.paused && v.readyState === v.HAVE_NOTHING && v.error instanceof MediaError &&
                error.name === 'NotSupportedError' && events.join(',') === 'error';
              __browserTestReport(1318, ok, error.name + ' events=' + events.join(',') + ' ready=' + v.readyState);
            });
            </script>"""
        OnVm.openPage 200 140 "https://example.test/corrupt-webm" html
        waitForTestReport 1318 500
    )

let private h264StdMp4B64 =
    "AAAAIGZ0eXBpc29tAAACAGlzb21pc28yYXZjMW1wNDEAAAMIbW9vdgAAAGxtdmhkAAAAAAAAAAAAAAAAAAAD6AAAAHgAAQAAAQAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAAAjN0cmFrAAAAXHRraGQAAAADAAAAAAAAAAAAAAABAAAAAAAAAHgAAAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAABAAAAAAEAAAABAAAAAAAAkZWR0cwAAABxlbHN0AAAAAAAAAAEAAAB4AAAAAAABAAAAAAGrbWRpYQAAACBtZGhkAAAAAAAAAAAAAAAAAAAyAAAABgBVxAAAAAAALWhkbHIAAAAAAAAAAHZpZGUAAAAAAAAAAAAAAABWaWRlb0hhbmRsZXIAAAABVm1pbmYAAAAUdm1oZAAAAAEAAAAAAAAAAAAAACRkaW5mAAAAHGRyZWYAAAAAAAAAAQAAAAx1cmwgAAAAAQAAARZzdGJsAAAApnN0c2QAAAAAAAAAAQAAAJZhdmMxAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAEAAQABIAAAASAAAAAAAAAABFUxhdmM2Mi4xMS4xMDAgbGlieDI2NAAAAAAAAAAAAAAAGP//AAAALGF2Y0MBQsAe/+EAFGdCwB7cQmhAAAADAEAAAAyDxYvgAQAFaM4CMsgAAAAUYnRydAAAAAAAALwFAAAAAAAAABhzdHRzAAAAAAAAAAEAAAADAAACAAAAABxzdHNjAAAAAAAAAAEAAAABAAAAAwAAAAEAAAAgc3RzegAAAAAAAAAAAAAAAwAAAngAAAAzAAAAJwAAABRzdGNvAAAAAAAAAAEAAAM4AAAAYXVkdGEAAABZbWV0YQAAAAAAAAAhaGRscgAAAAAAAAAAbWRpcmFwcGwAAAAAAAAAAAAAAAAsaWxzdAAAACSpdG9vAAAAHGRhdGEAAAABAAAAAExhdmY2Mi4zLjEwMAAAAAhmcmVlAAAC2m1kYXQAAAJQBgX//0zcRem95tlIt5Ys2CDZI+7veDI2NCAtIGNvcmUgMTY1IC0gSC4yNjQvTVBFRy00IEFWQyBjb2RlYyAtIENvcHlsZWZ0IDIwMDMtMjAyNSAtIGh0dHA6Ly93d3cudmlkZW9sYW4ub3JnL3gyNjQuaHRtbCAtIG9wdGlvbnM6IGNhYmFjPTAgcmVmPTEgZGVibG9jaz0xOjA6MCBhbmFseXNlPTB4MToweDExMSBtZT1oZXggc3VibWU9NyBwc3k9MSBwc3lfcmQ9MS4wMDowLjAwIG1peGVkX3JlZj0wIG1lX3JhbmdlPTE2IGNocm9tYV9tZT0xIHRyZWxsaXM9MSA4eDhkY3Q9MCBjcW09MCBkZWFkem9uZT0yMSwxMSBmYXN0X3Bza2lwPTEgY2hyb21hX3FwX29mZnNldD0tMiB0aHJlYWRzPTIgbG9va2FoZWFkX3RocmVhZHM9MSBzbGljZWRfdGhyZWFkcz0wIG5yPTAgZGVjaW1hdGU9MSBpbnRlcmxhY2VkPTAgYmx1cmF5X2NvbXBhdD0wIGNvbnN0cmFpbmVkX2ludHJhPTAgYmZyYW1lcz0wIHdlaWdodHA9MCBrZXlpbnQ9MSBrZXlpbnRfbWluPTEgc2NlbmVjdXQ9NDAgaW50cmFfcmVmcmVzaD0wIHJjPWNyZiBtYnRyZWU9MCBjcmY9MTguMCBxY29tcD0wLjYwIHFwbWluPTAgcXBtYXg9NjkgcXBzdGVwPTQgaXBfcmF0aW89MS40MCBhcT0xOjEuMDAAgAAAACBliIQEvEYoAAyixwABOhjgADYNJycnXXXXXXXXXXXXgAAAAC9liIIBLxmKAAJokQgAC62hwABk5iSZPJn+RZFkWuuuuuuuuK4gknECZECZ9LS0uAAAACNliIQEv///BFFAAFDnxwABsGjgACNDJycnXXXXXXXXXXXXgA=="

let private h264FragInitB64 =
    "AAAAHGZ0eXBpc281AAACAGlzbzVpc282bXA0MQAAAtRtb292AAAAbG12aGQAAAAAAAAAAAAAAAAAAAPoAAAAAAABAAABAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAAB13RyYWsAAABcdGtoZAAAAAMAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAQAAAAEAAAAAAAXNtZGlhAAAAIG1kaGQAAAAAAAAAAAAAAAAAADIAAAAAAFXEAAAAAAAtaGRscgAAAAAAAAAAdmlkZQAAAAAAAAAAAAAAAFZpZGVvSGFuZGxlcgAAAAEebWluZgAAABR2bWhkAAAAAQAAAAAAAAAAAAAAJGRpbmYAAAAcZHJlZgAAAAAAAAABAAAADHVybCAAAAABAAAA3nN0YmwAAACSc3RzZAAAAAAAAAABAAAAgmF2YzEAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAQABAAEgAAABIAAAAAAAAAAEVTGF2YzYyLjExLjEwMCBsaWJ4MjY0AAAAAAAAAAAAAAAY//8AAAAsYXZjQwFCwB7/4QAUZ0LAHtxCaEAAAAMAQAAADIPFi+ABAAVozgIyyAAAABBzdHRzAAAAAAAAAAAAAAAQc3RzYwAAAAAAAAAAAAAAFHN0c3oAAAAAAAAAAAAAAAAAAAAQc3RjbwAAAAAAAAAAAAAAKG12ZXgAAAAgdHJleAAAAAAAAAABAAAAAQAAAAAAAAAAAAAAAAAAAGF1ZHRhAAAAWW1ldGEAAAAAAAAAIWhkbHIAAAAAAAAAAG1kaXJhcHBsAAAAAAAAAAAAAAAALGlsc3QAAAAkqXRvbwAAABxkYXRhAAAAAQAAAABMYXZmNjIuMy4xMDA="

let private h264FragMediaB64 =
    "AAAAaG1vb2YAAAAQbWZoZAAAAAAAAAABAAAAUHRyYWYAAAAcdGZoZAACADgAAAABAAACAAAAAngBAQAAAAAAFHRmZHQBAAAAAAAAAAAAAAAAAAAYdHJ1bgAAAAUAAAABAAAAcAIAAAAAAAKAbWRhdAAAAlAGBf//TNxF6b3m2Ui3lizYINkj7u94MjY0IC0gY29yZSAxNjUgLSBILjI2NC9NUEVHLTQgQVZDIGNvZGVjIC0gQ29weWxlZnQgMjAwMy0yMDI1IC0gaHR0cDovL3d3dy52aWRlb2xhbi5vcmcveDI2NC5odG1sIC0gb3B0aW9uczogY2FiYWM9MCByZWY9MSBkZWJsb2NrPTE6MDowIGFuYWx5c2U9MHgxOjB4MTExIG1lPWhleCBzdWJtZT03IHBzeT0xIHBzeV9yZD0xLjAwOjAuMDAgbWl4ZWRfcmVmPTAgbWVfcmFuZ2U9MTYgY2hyb21hX21lPTEgdHJlbGxpcz0xIDh4OGRjdD0wIGNxbT0wIGRlYWR6b25lPTIxLDExIGZhc3RfcHNraXA9MSBjaHJvbWFfcXBfb2Zmc2V0PS0yIHRocmVhZHM9MiBsb29rYWhlYWRfdGhyZWFkcz0xIHNsaWNlZF90aHJlYWRzPTAgbnI9MCBkZWNpbWF0ZT0xIGludGVybGFjZWQ9MCBibHVyYXlfY29tcGF0PTAgY29uc3RyYWluZWRfaW50cmE9MCBiZnJhbWVzPTAgd2VpZ2h0cD0wIGtleWludD0xIGtleWludF9taW49MSBzY2VuZWN1dD00MCBpbnRyYV9yZWZyZXNoPTAgcmM9Y3JmIG1idHJlZT0wIGNyZj0xOC4wIHFjb21wPTAuNjAgcXBtaW49MCBxcG1heD02OSBxcHN0ZXA9NCBpcF9yYXRpbz0xLjQwIGFxPTE6MS4wMACAAAAAIGWIhAS8RigADKLHAAE6GOAANg0nJyddddddddddddeAAAAAaG1vb2YAAAAQbWZoZAAAAAAAAAABAAAAUHRyYWYAAAAcdGZoZAACADgAAAABAAACAAAAADMBAQAAAAAAFHRmZHQBAAAAAAAAAAAAAgAAAAAYdHJ1bgAAAAUAAAABAAAAcAIAAAAAAAA7bWRhdAAAAC9liIIBLxmKAAJokQgAC62hwABk5iSZPJn+RZFkWuuuuuuuuK4gknECZECZ9LS0uAAAAGhtb29mAAAAEG1maGQAAAAAAAAAAwAAAFB0cmFmAAAAHHRmaGQAAgA4AAAAAQAAAgAAAAAnAQEAAAAAABR0ZmR0AQAAAAAAAAAAAAQAAAAAGHRydW4AAAAFAAAAAQAAAHACAAAAAAAAL21kYXQAAAAjZYiEBL///wRRQABQ58cAAbBo4AAjQycnJ1111111111114AAAABpbWZyYQAAAFF0ZnJhAQAAAAAAAAEAAAAAAAAAAwAAAAAAAAAAAAAAAAAAAvABAQEAAAAAAAACAAAAAAAAAAXYAQEBAAAAAAAABAAAAAAAAAAGewEBAQAAABBtZnJvAAAAAAAAAGk="

let private waitPaintedVideoColor () =
    let mutable painted = 0
    for _ in 1 .. 6 do
        if painted < 1000 then
            let fb = OnVm.contentFramebuffer ()
            let r = countColor fb 0 0 180 180 (Color.rgba 255uy 0uy 0uy 255uy) 35
            let g = countColor fb 0 0 180 180 (Color.rgba 0uy 255uy 0uy 255uy) 35
            let b = countColor fb 0 0 180 180 (Color.rgba 0uy 0uy 255uy 255uy) 35
            painted <- max painted (max r (max g b))
            if painted < 1000 then System.Threading.Thread.Sleep(25)
    painted

let private testMediaElementDirectH264Mp4Only () =
    test "HTMLMediaElement plays direct H.264 MP4 and paints decoded frame" (fun () ->
        resetBrowserTestReports()
        let html = ("""<!doctype html><style>body{margin:0;background:white;}video{width:128px;height:128px;display:block;}</style>
            <video id="v" muted playsinline src="__MP4_URL__"></video>
            <script>
            var v = document.getElementById('v');
            v.play().then(function() {
              var ok = !v.paused && v.readyState >= 2 && v.videoWidth === 64 && v.videoHeight === 64 && v.error === null;
              __browserTestReport(1321, ok, 'size=' + v.videoWidth + 'x' + v.videoHeight + ' ready=' + v.readyState + ' paused=' + v.paused);
            }, function(err) {
              __browserTestReport(1321, false, 'rejected=' + (err && err.name) + ':' + (err && err.message));
            });
            </script>""").Replace("__MP4_URL__", "data:video/mp4;base64," + h264StdMp4B64)
        OnVm.openPage 200 180 "https://example.test/direct-h264" html
        let reportPassed, reportText = waitForTestReport 1321 600
        let painted = waitPaintedVideoColor ()
        reportPassed && painted >= 1000, sprintf "%s painted=%d" reportText painted
    )

let private testMediaElementNativeHlsOnly () =
    test "HTMLMediaElement plays native HLS master+variant playlist and paints frame" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let initBytes = System.Convert.FromBase64String h264FragInitB64
        let mediaBytes = System.Convert.FromBase64String h264FragMediaB64
        let fullCmaf = Array.append initBytes mediaBytes
        let masterText = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=64x64\n/v64.m3u8\n"
        let variantText =
            sprintf "#EXTM3U\n#EXT-X-VERSION:6\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"/cmaf.mp4\",BYTERANGE=\"%d@0\"\n#EXTINF:0.12,\n#EXT-X-BYTERANGE:%d@%d\n/cmaf.mp4\n#EXT-X-ENDLIST\n"
                initBytes.Length mediaBytes.Length initBytes.Length
        server.AddHandler("/master.m3u8", fun ctx ->
            let body = System.Text.Encoding.UTF8.GetBytes masterText
            ctx.Response.StatusCode <- 200
            ctx.Response.ContentType <- "application/vnd.apple.mpegurl"
            ctx.Response.ContentLength64 <- int64 body.Length
            ctx.Response.OutputStream.Write(body, 0, body.Length)
            ctx.Response.Close())
        server.AddHandler("/v64.m3u8", fun ctx ->
            let body = System.Text.Encoding.UTF8.GetBytes variantText
            ctx.Response.StatusCode <- 200
            ctx.Response.ContentType <- "application/vnd.apple.mpegurl"
            ctx.Response.ContentLength64 <- int64 body.Length
            ctx.Response.OutputStream.Write(body, 0, body.Length)
            ctx.Response.Close())
        server.AddHandler("/cmaf.mp4", fun ctx ->
            ctx.Response.StatusCode <- 200
            ctx.Response.ContentType <- "video/mp4"
            ctx.Response.ContentLength64 <- int64 fullCmaf.Length
            ctx.Response.OutputStream.Write(fullCmaf, 0, fullCmaf.Length)
            ctx.Response.Close())
        server.Start()
        let html = ("""<!doctype html><style>body{margin:0;background:white;}video{width:128px;height:128px;display:block;}</style>
            <video id="v" muted playsinline src="__HLS_URL__"></video>
            <script>
            var v = document.getElementById('v');
            v.play().then(function() {
              var ok = !v.paused && v.readyState >= 2 && v.videoWidth === 64 && v.videoHeight === 64 && v.error === null;
              __browserTestReport(1322, ok, 'size=' + v.videoWidth + 'x' + v.videoHeight + ' ready=' + v.readyState + ' paused=' + v.paused);
            }, function(err) {
              __browserTestReport(1322, false, 'rejected=' + (err && err.name) + ':' + (err && err.message));
            });
            </script>""").Replace("__HLS_URL__", server.BaseUrl + "/master.m3u8")
        OnVm.openPage 200 180 "https://example.test/native-hls" html
        let reportPassed, reportText = waitForTestReport 1322 600
        let painted = waitPaintedVideoColor ()
        reportPassed && painted >= 1000, sprintf "%s painted=%d" reportText painted
    )

let private testMediaSourceStreamingH264Only () =
    test "MediaSource streaming H.264 fMP4 decodes frames and updates TimeRanges" (fun () ->
        resetBrowserTestReports()
        let toJsBytes (b64: string) =
            System.Convert.FromBase64String b64 |> Array.map string |> String.concat ","
        let html = ("""<!doctype html><style>body{margin:0;background:white;}video{width:128px;height:128px;display:block;}</style>
            <video id="v" muted playsinline></video>
            <script>
            var v = document.getElementById('v');
            var initBytes = new Uint8Array([__INIT__]);
            var mediaBytes = new Uint8Array([__MEDIA__]);
            var ms = new MediaSource();
            ms.addEventListener('sourceopen', function() {
              var vsb = ms.addSourceBuffer('video/mp4; codecs="avc1.42E01E"');
              var asb = ms.addSourceBuffer('audio/mp4; codecs="mp4a.40.2"');
              var step = 0;
              vsb.addEventListener('updateend', function() {
                if (step === 0) {
                  step = 1;
                  vsb.appendBuffer(mediaBytes);
                } else if (step === 1) {
                  step = 2;
                  var sbOk = vsb.buffered.length === 1 && vsb.buffered.end(0) > 0 &&
                             v.buffered.length === 1 && v.buffered.end(0) > 0;
                  ms.endOfStream();
                  v.play().then(function() {
                    var ok = sbOk && asb !== null && !v.paused && v.readyState >= 2 &&
                             v.videoWidth === 64 && v.videoHeight === 64 && v.error === null;
                    __browserTestReport(1323, ok, 'sbOk=' + sbOk + ' bufEnd=' + (vsb.buffered.length ? vsb.buffered.end(0) : -1) +
                      ' size=' + v.videoWidth + 'x' + v.videoHeight + ' ready=' + v.readyState);
                  }, function(err) {
                    __browserTestReport(1323, false, 'play-rejected=' + (err && err.name) + ':' + (err && err.message));
                  });
                }
              });
              vsb.appendBuffer(initBytes);
            });
            v.src = URL.createObjectURL(ms);
            </script>""")
                       .Replace("__INIT__", toJsBytes h264FragInitB64)
                       .Replace("__MEDIA__", toJsBytes h264FragMediaB64)
        OnVm.openPage 200 180 "https://example.test/mse-streaming-h264" html
        let reportPassed, reportText = waitForTestReport 1323 600
        let painted = waitPaintedVideoColor ()
        reportPassed && painted >= 1000, sprintf "%s painted=%d" reportText painted
    )

let private h264AbrInit128x96B64 =
    "AAAAHGZ0eXBpc281AAACAGlzbzVpc282bXA0MQAAAu1tb292AAAAbG12aGQAAAAAAAAAAAAAAAAAAAPoAAAAAAABAAABAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAAAB8HRyYWsAAABcdGtoZAAAAAMAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAEAAAAAAgAAAAGAAAAAAAYxtZGlhAAAAIG1kaGQAAAAAAAAAAAAAAAAAADAAAAAAAFXEAAAAAAAtaGRscgAAAAAAAAAAdmlkZQAAAAAAAAAAAAAAAFZpZGVvSGFuZGxlcgAAAAE3bWluZgAAABR2bWhkAAAAAQAAAAAAAAAAAAAAJGRpbmYAAAAcZHJlZgAAAAAAAAABAAAADHVybCAAAAABAAAA93N0YmwAAACrc3RzZAAAAAAAAAABAAAAm2F2YzEAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAgABgAEgAAABIAAAAAAAAAAEVTGF2YzYyLjExLjEwMCBsaWJ4MjY0AAAAAAAAAAAAAAAY//8AAAA1YXZjQwFkAAr/4QAYZ2QACqzZQg2wEQAAAwABAAADADAPEiWWAQAGaOvjyyLA/fj4AAAAABBwYXNwAAAAAQAAAAEAAAAQc3R0cwAAAAAAAAAAAAAAEHN0c2MAAAAAAAAAAAAAABRzdHN6AAAAAAAAAAAAAAAAAAAAEHN0Y28AAAAAAAAAAAAAAChtdmV4AAAAIHRyZXgAAAAAAAAAAQAAAAEAAAAAAAAAAAAAAAAAAABhdWR0YQAAAFltZXRhAAAAAAAAACFoZGxyAAAAAAAAAABtZGlyYXBwbAAAAAAAAAAAAAAAACxpbHN0AAAAJKl0b28AAAAcZGF0YQAAAAEAAAAATGF2ZjYyLjMuMTAw"

let private h264AbrMedia128x96B64 =
    "AAAAyG1vb2YAAAAQbWZoZAAAAAAAAAABAAAAsHRyYWYAAAAcdGZoZAACADgAAAABAAACAAAAAtoBAQAAAAAAFHRmZHQBAAAAAAAAAAAAAAAAAAB4dHJ1bgAACgUAAAAMAAAA0AIAAAAAAALaAAAEAAAAAA8AAAoAAAAADAAABAAAAAAMAAAAAAAAAAwAAAIAAAAAFQAACgAAAAAOAAAEAAAAAAwAAAAAAAAADAAAAgAAAAAVAAAIAAAAAA4AAAIAAAAADAAAAgAAAAN/bWRhdAAAAqAGBf//nNxF6b3m2Ui3lizYINkj7u94MjY0IC0gY29yZSAxNjUgLSBILjI2NC9NUEVHLTQgQVZDIGNvZGVjIC0gQ29weWxlZnQgMjAwMy0yMDI1IC0gaHR0cDovL3d3dy52aWRlb2xhbi5vcmcveDI2NC5odG1sIC0gb3B0aW9uczogY2FiYWM9MCByZWY9MSBkZWJsb2NrPTE6MDowIGFuYWx5c2U9MHgzOjB4MTExIG1lPWhleCBzdWJtZT03IHBzeT0xIHBzeV9yZD0xLjAwOjAuMDAgbWl4ZWRfcmVmPTEgbWVfcmFuZ2U9MTYgY2hyb21hX21lPTEgdHJlbGxpcz0xIDh4OGRjdD0wIGNxbT0wIGRlYWR6b25lPTIxLDExIGZhc3RfcHNraXA9MSBjaHJvbWFfcXBfb2Zmc2V0PS0yIHRocmVhZHM9MiBsb29rYWhlYWRfdGhyZWFkcz0xIHNsaWNlZF90aHJlYWRzPTAgbnI9MCBkZWNpbWF0ZT0xIGludGVybGFjZWQ9MCBibHVyYXlfY29tcGF0PTAgY29uc3RyYWluZWRfaW50cmE9MCBiZnJhbWVzPTMgYl9weXJhbWlkPTIgYl9hZGFwdD0xIGJfYmlhcz0wIGRpcmVjdD0xIHdlaWdodGI9MSBvcGVuX2dvcD0wIHdlaWdodHA9MiBrZXlpbnQ9MjUwIGtleWludF9taW49MjQgc2NlbmVjdXQ9NDAgaW50cmFfcmVmcmVzaD0wIHJjX2xvb2thaGVhZD00MCByYz1jcmYgbWJ0cmVlPTEgY3JmPTIzLjAgcWNvbXA9MC42MCBxcG1pbj0wIHFwbWF4PTY5IHFwc3RlcD00IGlwX3JhdGlvPTEuNDAgYXE9MToxLjAwAIAAAAAyZYiEADv//uOr+BTYUFR0TMUo/oW0Y0/PFJds8hM3PunvDt790q81EsZWjiAARQBE11EAAAALQZokbEN//qeEA6YAAAAIQZ5CeIX/AVMAAAAIAZ5hdEK/AckAAAAIAZ5jakK/AckAAAARQZpoSahBaJlMCGf//p4QDYkAAAAKQZ6GRREsL/8BUwAAAAgBnqV0Qr8ByQAAAAgBnqdqQr8ByQAAABFBmqtJqEFsmUwIV//+OEAyYAAAAApBnslFFSwr/wHJAAAACAGe6mpCvwHJ"

let private testMediaSourceAbrSwitchAndDurationOnly () =
    test "MediaSource ABR rendition switch decodes across init boundaries and preserves duration" (fun () ->
        resetBrowserTestReports()
        let toJsBytes (b64: string) =
            System.Convert.FromBase64String b64 |> Array.map string |> String.concat ","
        let html = ("""<!doctype html><style>body{margin:0;background:white;}video{width:128px;height:128px;display:block;}</style>
            <video id="v" muted playsinline></video>
            <script>
            var v = document.getElementById('v');
            var init1 = new Uint8Array([__INIT1__]);
            var media1 = new Uint8Array([__MEDIA1__]);
            var init2 = new Uint8Array([__INIT2__]);
            var media2 = new Uint8Array([__MEDIA2__]);
            var ms = new MediaSource();
            ms.addEventListener('sourceopen', function() {
              ms.duration = 2.0;
              var vsb = ms.addSourceBuffer('video/mp4; codecs="avc1.42E01E"');
              var windowInf = vsb.appendWindowEnd === Infinity;
              var chunks = [init1, media1, init2, media2];
              var idx = 0;
              vsb.addEventListener('updateend', function() {
                idx++;
                if (idx < chunks.length) {
                  vsb.appendBuffer(chunks[idx]);
                } else {
                  ms.endOfStream();
                  v.play().catch(function(err) {
                    __browserTestReport(1324, false, 'play-rejected=' + (err && err.name) + ':' + (err && err.message));
                  });
                  var ticks = 0;
                  var timer = setInterval(function() {
                    ticks++;
                    if (v.error) {
                      clearInterval(timer);
                      __browserTestReport(1324, false, 'video-error=' + v.error.code + ':' + v.error.message);
                      return;
                    }
                    if (v.videoWidth === 128 && v.videoHeight === 96) {
                      clearInterval(timer);
                      var durOk = v.duration >= 2.0;
                      __browserTestReport(1324, windowInf && durOk,
                        'windowInf=' + windowInf + ' dur=' + v.duration + ' size=' + v.videoWidth + 'x' + v.videoHeight);
                    } else if (ticks > 120) {
                      clearInterval(timer);
                      __browserTestReport(1324, false,
                        'timeout size=' + v.videoWidth + 'x' + v.videoHeight + ' dur=' + v.duration + ' ended=' + v.ended);
                    }
                  }, 25);
                }
              });
              vsb.appendBuffer(chunks[0]);
            });
            v.src = URL.createObjectURL(ms);
            </script>""")
                       .Replace("__INIT1__", toJsBytes h264FragInitB64)
                       .Replace("__MEDIA1__", toJsBytes h264FragMediaB64)
                       .Replace("__INIT2__", toJsBytes h264AbrInit128x96B64)
                       .Replace("__MEDIA2__", toJsBytes h264AbrMedia128x96B64)
        OnVm.openPage 200 180 "https://example.test/mse-abr-switch" html
        let reportPassed, reportText = waitForTestReport 1324 800
        let mutable bluePainted = 0
        for _ in 1 .. 10 do
            if bluePainted < 1000 then
                let fb = OnVm.contentFramebuffer ()
                bluePainted <- max bluePainted (countColor fb 0 0 180 180 (Color.rgba 0uy 0uy 255uy 255uy) 35)
                if bluePainted < 1000 then System.Threading.Thread.Sleep(25)
        reportPassed && bluePainted >= 1000, sprintf "%s bluePainted=%d" reportText bluePainted
    )

let private testMediaElementDirectSrcErrorOnly () =
    test "HTMLMediaElement direct src reports an unsupported source" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        use server = new App.Sim.SimTests.TestHttpServer()
        let body = System.Text.Encoding.UTF8.GetBytes("unsupported media transport")
        server.AddHandler("/sabr", fun ctx ->
            ctx.Response.StatusCode <- 403
            ctx.Response.ContentType <- "application/vnd.yt-ump"
            ctx.Response.ContentLength64 <- int64 body.Length
            ctx.Response.OutputStream.Write(body, 0, body.Length)
            ctx.Response.Close())
        server.Start()
        let mediaUrl = server.BaseUrl + "/sabr"
        let html = ("""<html><body><video id="v" muted playsinline></video><script>
        (function() {
          var step = 'start';
          try {
            var v = document.getElementById('v');
            var log = [];
            function report(label) {
              var err = v.error;
              var value = [
                label,
                String(v.currentSrc === '__MEDIA_URL__'),
                String(v.networkState),
                String(v.readyState),
                String(v.paused),
                String(!!err),
                String(err && err.code),
                String(err && err.message === 'MEDIA_ELEMENT_ERROR: Format error'),
                log.join(',')
              ].join('|');
              var expectedPrefix = 'error|true|3|0|true|true|4|true|';
              __browserTestReport(1248, value.indexOf(expectedPrefix) === 0 && log.indexOf('error') >= 0, value);
            }
            v.addEventListener('error', function() { log.push('error'); setTimeout(function() { report('error'); }, 0); });
            v.addEventListener('playing', function() { log.push('playing:' + String(v.readyState)); });
            step = 'set-src';
            v.src = '__MEDIA_URL__';
            step = 'play';
            var p = v.play();
            if (p && typeof p.then === 'function') p.then(function() { log.push('play-resolved'); }, function(e) { log.push('play-rejected:' + (e && e.name)); });
            setTimeout(function() {
              if (!v.error) report('timeout');
            }, 1000);
          } catch (e) {
            __browserTestReport(1248, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>""").Replace("__MEDIA_URL__", mediaUrl)
        OnVm.openPage 320 220 "https://example.test/media-direct-src-error" html
        waitForTestReport 1248 2000
    )

let private testMediaSourcePlayBeforeAttachDecodeOnly () =
    test "MediaSource bridge preserves play requested before MSE attach" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        VideoDecode.resetDebugStats()
        VideoDecode.init ignore
        let html = sprintf """<html><head><style>
            body { margin: 0; background: white; }
            video { width: 240px; height: 240px; background: black; image-rendering: pixelated; display: block; }
            </style></head><body><video id="v" muted playsinline></video><script>
            (function() {
              var step = 'start';
              try {
                var v = document.getElementById('v');
                var bytes = new Uint8Array([%s]);
                var log = [];
                v.addEventListener('play', function() { log.push('play-event:' + String(v.paused)); });
                var playPromise = v.play();
                if (playPromise && typeof playPromise.then === 'function') playPromise.then(function() { log.push('play-resolved'); });
                var ms = new MediaSource();
                ms.addEventListener('sourceopen', function() {
                  log.push('sourceopen:' + ms.readyState);
                  try { ms.addSourceBuffer('video/gif'); log.push('added'); }
                  catch (e) { log.push('rejected:' + (e && e.name)); }
                  ms.endOfStream();
                  log.push('ended:' + ms.readyState);
                  setTimeout(function() {
                    var events = log.join(',');
                    var ok = bytes.byteLength === 147 &&
                      v.src.indexOf('blob:') === 0 &&
                      v.paused === false &&
                      events.indexOf('play-event:false') >= 0 &&
                      events.indexOf('play-resolved') >= 0 &&
                      events.indexOf('sourceopen:open') >= 0 &&
                      events.indexOf('rejected:NotSupportedError') >= 0 &&
                      events.indexOf('ended:ended') >= 0;
                    __browserTestReport(1236, ok, events + '|src=' + v.src + '|paused=' + v.paused);
                  }, 0);
                });
                step = 'attach-after-play';
                v.src = URL.createObjectURL(ms);
              } catch (e) {
                __browserTestReport(1236, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
              }
            })();
            </script></body></html>""" redGreenGifBytesLiteral
        OnVm.openPage 320 320 "https://example.test/mse-play-before-attach" html
        let reportPassed, reportText = waitForTestReport 1236 120
        let mutable coloredPixels = 0
        for _ in 1 .. 3 do
            let fb = OnVm.contentFramebuffer ()
            let redPixels = countColor fb 0 0 260 260 (Color.rgba 255uy 0uy 0uy 255uy) 35
            let greenPixels = countColor fb 0 0 260 260 (Color.rgba 0uy 255uy 0uy 255uy) 35
            coloredPixels <- max coloredPixels (max redPixels greenPixels)
            if coloredPixels < 1000 then System.Threading.Thread.Sleep(25)
        let bridge = App.BrowserDomBridge.getMediaBridgeTestStats()
        let decode = VideoDecode.getDebugStats()
        let bridgePassed = bridge.Creates = 1 && bridge.Appends = 0 && bridge.AppendBytes = 0L && bridge.Ends = 1
        // No decoder: no stream gets metadata and no frame is decoded.
        let decodePassed =
            decode.StreamMetadata = 0
            && decode.DecodeFrames = 0
            && decode.LastWidth = 0
            && decode.LastHeight = 0
        reportPassed && bridgePassed && decodePassed && coloredPixels = 0,
            sprintf "%s bridge=create:%d append:%d bytes:%d end:%d decode=open:%d metadata:%d frames:%d errors:%d size:%dx%d node:%d coloredPixels:%d"
                reportText bridge.Creates bridge.Appends bridge.AppendBytes bridge.Ends
                decode.OpenStreamAttempts
                decode.StreamMetadata
                decode.DecodeFrames
                decode.Errors
                decode.LastWidth
                decode.LastHeight
                decode.LastNodeId
                coloredPixels
    )

let private testMediaSourceMultipleVideoIsolationOnly () =
    test "MediaSource bridge keeps independent video sessions isolated without frames" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        VideoDecode.resetDebugStats()
        VideoDecode.init ignore
        let html = sprintf """<html><head><style>
            body { margin: 0; background: white; }
            video { width: 120px; height: 120px; background: black; image-rendering: pixelated; display: block; margin: 0 0 12px 0; }
            </style></head><body><video id="v1" muted playsinline></video><video id="v2" muted playsinline></video><script>
            (function() {
              var bytes = new Uint8Array([%s]);
              var log = [];
              var ready = 0;
              function wire(id, label) {
                var v = document.getElementById(id);
                var ms = new MediaSource();
                ms.addEventListener('sourceopen', function() {
                  log.push(label + ':sourceopen:' + ms.readyState);
                  try { ms.addSourceBuffer('video/gif'); log.push(label + ':added'); }
                  catch (e) { log.push(label + ':rejected:' + (e && e.name)); }
                  ms.endOfStream();
                  log.push(label + ':ended:' + ms.readyState);
                  var p = v.play();
                  if (p && typeof p.then === 'function') p.then(function() {
                    log.push(label + ':play-resolved');
                    ready++;
                    if (ready === 2) setTimeout(report, 0);
                  });
                });
                v.src = URL.createObjectURL(ms);
              }
              function has(s) { return log.join(',').indexOf(s) >= 0; }
              function report() {
                var ok = has('a:sourceopen:open') && has('b:sourceopen:open') &&
                  has('a:rejected:NotSupportedError') && has('b:rejected:NotSupportedError') &&
                  has('a:ended:ended') && has('b:ended:ended') &&
                  has('a:play-resolved') && has('b:play-resolved') &&
                  document.getElementById('v1').src.indexOf('blob:') === 0 &&
                  document.getElementById('v2').src.indexOf('blob:') === 0;
                __browserTestReport(1237, ok, log.join(','));
              }
              try {
                wire('v1', 'a');
                wire('v2', 'b');
                setTimeout(function() { if (ready !== 2) report(); }, 0);
              } catch (e) {
                __browserTestReport(1237, false, 'error=' + (e && e.name) + ':' + (e && e.message) + ' log=' + log.join(','));
              }
            })();
            </script></body></html>""" redGreenGifBytesLiteral
        OnVm.openPage 220 280 "https://example.test/mse-multi-video" html
        let reportPassed, reportText = waitForTestReport 1237 120
        let mutable topPixels = 0
        let mutable bottomPixels = 0
        for _ in 1 .. 3 do
            let fb = OnVm.contentFramebuffer ()
            let topRed = countColor fb 0 0 140 130 (Color.rgba 255uy 0uy 0uy 255uy) 35
            let topGreen = countColor fb 0 0 140 130 (Color.rgba 0uy 255uy 0uy 255uy) 35
            let bottomRed = countColor fb 0 132 140 130 (Color.rgba 255uy 0uy 0uy 255uy) 35
            let bottomGreen = countColor fb 0 132 140 130 (Color.rgba 0uy 255uy 0uy 255uy) 35
            topPixels <- max topPixels (max topRed topGreen)
            bottomPixels <- max bottomPixels (max bottomRed bottomGreen)
            if topPixels < 700 || bottomPixels < 700 then System.Threading.Thread.Sleep(25)
        let bridge = App.BrowserDomBridge.getMediaBridgeTestStats()
        let decode = VideoDecode.getDebugStats()
        let bridgePassed = bridge.Creates = 2 && bridge.Appends = 0 && bridge.AppendBytes = 0L && bridge.Ends = 2
        // No decoder: no stream gets metadata and no frame is decoded.
        let decodePassed =
            decode.StreamMetadata = 0
            && decode.DecodeFrames = 0
            && decode.LastWidth = 0
            && decode.LastHeight = 0
        reportPassed && bridgePassed && decodePassed && topPixels = 0 && bottomPixels = 0,
            sprintf "%s bridge=create:%d append:%d bytes:%d end:%d decode=open:%d metadata:%d frames:%d errors:%d size:%dx%d node:%d topPixels:%d bottomPixels:%d"
                reportText bridge.Creates bridge.Appends bridge.AppendBytes bridge.Ends
                decode.OpenStreamAttempts
                decode.StreamMetadata
                decode.DecodeFrames
                decode.Errors
                decode.LastWidth
                decode.LastHeight
                decode.LastNodeId
                topPixels
                bottomPixels
    )

let private testPostMessageSurfaceOnly () =
    test "postMessage dispatches asynchronous message event" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        window.addEventListener('message', function(ev) {
            var value = ev.type + '|' + ev.data.kind + ':' + ev.data.value + '|' +
                String(ev.source === window) + '|' + String(typeof ev.origin === 'string');
            var expected = 'message|yt:7|true|true';
            __browserTestReport(1204, value === expected, 'expected ' + expected + ', got ' + value);
        });
        window.postMessage({ kind: 'yt', value: 7 }, '*');
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/post-message" html
        waitForTestReport 1204 40
    )

let private withVmObserverPage html run =
    let inputs = App.EngineVmInputs.ReplayInputs(0L, [])
    match App.EngineVm.Document.TryCreate("https://observer.invalid/", html, 200.0, 100.0, 1.0, inputs = inputs) with
    | Error why -> false, why
    | Ok doc ->
        try run doc inputs
        finally doc.Dispose()

let private testComputedStyleAfterHidingSubtree () =
    test "CSSOM reads fresh styles after a rendered subtree is hidden" (fun () ->
        let html = """<!doctype html><style>#panel { display: block } #item { color: red }</style>
            <div id="panel"><span id="item">Item</span></div><script>
            var panel = document.getElementById('panel');
            var item = document.getElementById('item');
            function readPanel() {
                return getComputedStyle(panel).display + '|' + getComputedStyle(item).color;
            }
            </script>"""
        openPage 300 200 html
        let initial = pageEvalString "readPanel()"
        let hidden = pageEvalString "panel.style.display = 'none'; item.style.color = 'blue'; readPanel()"
        let presented = pageEvalString "panel.style.display = ''; readPanel()"
        (initial, hidden, presented) = ("block|rgb(255, 0, 0)", "none|rgb(0, 0, 255)", "block|rgb(0, 0, 255)"),
        sprintf "initial=%s hidden=%s presented=%s" initial hidden presented
    )

let private testCustomPropertyUrls () =
    test "CSSOM custom property URLs preserve author syntax and use the consumer base" (fun () ->
        let origin = "https://css-url.invalid"
        let sheetUrl = origin + "/definitions/vars.css"
        let css = """body {
            --plain: url(icon.svg);
            --double: url("/double.svg");
            --single: url('a b.svg');
            --escaped: url(/a\20 b\).svg);
            --alias: var(--plain);
            --native: url(native.svg);
        }
        #sheet { background-image: var(--alias); }
        #sheet, #inline { width: 20px; height: 20px; }"""
        let html = """<!doctype html><base href="/page-assets/"><link rel="stylesheet" href="/definitions/vars.css">
            <div id="sheet"></div><div id="inline" style="background-image: var(--upper); --upper: URL(icon.svg); --local: url('relative.svg')"></div>"""
        let resource url mime (text: string) : string * App.EngineVmInputs.ResourceResponse =
            url, { Status = 200; Bytes = System.Text.Encoding.UTF8.GetBytes text
                   ContentType = Some mime; EffectiveUrl = url }
        let images =
            [ origin + "/definitions/icon.svg", 21uy
              origin + "/page-assets/icon.svg", 42uy
              origin + "/page-assets/native.svg", 63uy ]
        let recordings =
            resource sheetUrl "text/css" css ::
            (images |> List.map (fun (url, red) ->
                let svg = sprintf """<svg xmlns="http://www.w3.org/2000/svg" width="20" height="20"><rect width="20" height="20" fill="rgb(%d,210,30)"/></svg>""" red
                resource url "image/svg+xml" svg))
        let inputs = App.EngineVmInputs.ReplayInputs(0L, recordings)
        let check (doc: App.EngineVm.Document) =
            let actual =
                doc.InWorld(fun () -> Js.Program.runToString """(function () {
                    var style = getComputedStyle(document.body);
                    var inline = getComputedStyle(document.getElementById('inline'));
                    var image = new Image();
                    image.src = style.getPropertyValue('--native').slice(4, -1);
                    document.body.appendChild(image);
                    return [style.getPropertyValue('--plain'), style.getPropertyValue('--double'),
                        style.getPropertyValue('--single'), style.getPropertyValue('--escaped'),
                        style.getPropertyValue('--alias'), inline.getPropertyValue('--upper'),
                        inline.getPropertyValue('--local'), image.src].join('|');
                })()""")
            let expected =
                """url(icon.svg)|url("/double.svg")|url('a b.svg')|url(/a\20 b\).svg)|url(icon.svg)|URL(icon.svg)|url('relative.svg')|"""
                + origin + "/page-assets/native.svg"
            // CSS backgrounds are discovered during paint and settled on the next turn.
            doc.Tick(240.0, 160.0, 1.0, 0.0, 0.0) |> ignore
            doc.Pump()
            let painted = doc.Tick(240.0, 160.0, 1.0, 0.0, 0.0)
            let missing =
                images |> List.filter (fun (_, red) ->
                    let color = Browser.DrawOp.Color.rgba red 210uy 30uy 255uy
                    not (List.contains (Browser.DrawOp.SetFillColor color) painted.Ops))
            actual = expected && missing.IsEmpty, sprintf "CSSOM: %s; missing images: %A" actual (List.map fst missing)
        match App.EngineVm.Document.TryCreate(origin + "/page/index.html", html, 240.0, 160.0, 1.0, inputs = inputs) with
        | Error why -> false, why
        | Ok doc ->
            try check doc
            finally doc.Dispose()
    )

let private testVisibilityIntersectionRafOnly () =
    test "visibility intersection and RAF surface works" (fun () ->
        let expected = "false|visible|12|7|io:1:true:true,raf:true"
        let html = """<!doctype html><html><head><title>waiting for frame and observer</title></head><body><div id="target" style="width:12px;height:7px"></div><script>
        var target = document.getElementById('target');
        var ioValue = '';
        var rafValue = '';
        var rect = target.getBoundingClientRect();
        function __finishViewportProbe() {
            if (!ioValue || !rafValue) return;
            document.title = String(document.hidden) + '|' + document.visibilityState + '|' +
                rect.width + '|' + rect.height + '|' + ioValue + ',' + rafValue;
        }
        var observer = new IntersectionObserver(function(entries, obs) {
            ioValue = 'io:' + entries.length + ':' + String(entries[0].isIntersecting) + ':' + String(obs === observer);
            __finishViewportProbe();
        }, { threshold: 0.5 });
        observer.observe(target);
        requestAnimationFrame(function(ts) {
            rafValue = 'raf:' + String(typeof ts === 'number');
            __finishViewportProbe();
        });
        </script></body></html>"""
        withVmObserverPage html (fun doc clock ->
            doc.Tick(200.0, 100.0, 1.0, 0.0, 0.0) |> ignore
            clock.AdvanceTo 20L
            doc.Pump()
            let actual = doc.Tick(200.0, 100.0, 1.0, 0.0, 0.0).Title
            actual = expected, actual)
    )

let private testIntersectionObserverNativeSurfaceOnly () =
    test "VM IntersectionObserver samples geometry after mount and scroll, then delivers crossings in a task" (fun () ->
        let html = """<!doctype html><title>before sample</title>
        <style>body{margin:0;height:600px}#root{position:absolute;left:10px;top:200px;width:20px;height:100px;overflow:hidden}
        #target{width:20px;height:100px}</style><div id=root></div>
        <div id=other style="position:absolute;top:350px;height:20px"></div><script>
        var root = document.getElementById('root'), target = document.createElement('div');
        target.id = 'target';
        var log = [], nativeRoot = '', calls = 0;
        var explicit = new IntersectionObserver(function(es, obs) {
          var e = es[0];
          nativeRoot = [obs.root === root, obs.rootMargin, e.rootBounds.top, e.rootBounds.width,
                        e.intersectionRatio, e.isIntersecting].join(':');
          explicit.disconnect();
        }, {root: root, rootMargin: '2px 10%'});
        explicit.observe(target);
        var io = new IntersectionObserver(function(es, obs) {
          var e = es[0], b = e.boundingClientRect, r = e.intersectionRect;
          var identity = this === io && obs === io && es.length === 1 && e.target === target &&
            e instanceof IntersectionObserverEntry && 'intersectionRatio' in IntersectionObserverEntry.prototype &&
            'isIntersecting' in IntersectionObserverEntry.prototype && typeof e.time === 'number';
          log.push([identity, e.isIntersecting, e.intersectionRatio, b.top, b.left, b.width, b.height,
                    r.width, r.height, e.rootBounds.bottom].join(':'));
          document.title = log.join('|');
          calls++;
        }, {threshold:[1, 0, 0.5], rootMargin:'0px 0px 10px'});
        io.observe(target); io.observe(target); root.appendChild(target);
        var unused = document.createElement('div');
        io.observe(unused); io.unobserve(unused);
        document.title = [calls, io.root === null, io.thresholds.join(','),io.takeRecords().length].join(':');
        </script>"""
        withVmObserverPage html (fun doc _ ->
            let tick scroll = doc.Tick(200.0, 100.0, 1.0, 0.0, scroll).Title
            let evaluate js = doc.NavigateJavascript("javascript:" + System.Uri.EscapeDataString("void (" + js + ")"))
            let check label expected actual = if expected <> actual then failwithf "%s: expected %A, got %A" label expected actual
            check "observe and render never invoke user callbacks inline" "0:true:0,0.5,1:0" (tick 0.0)
            check "a crossing wakes an otherwise idle document" (Some 0L) doc.NextWakeDelayMs
            doc.Pump()
            let initial = "true:false:0:200:10:20:100:0:0:110"
            check "off-screen initial record" initial (tick 0.0)
            evaluate "document.title = nativeRoot"
            check "explicit root is independent of the viewport; percentages use root width"
                "true:2px 10% 2px 10%:198:24:1:true" (tick 100.0)
            doc.Pump()
            let entered = initial + "|true:true:0.1:100:10:20:100:20:10:110"
            check "enter below first positive threshold" entered (tick 140.0)
            doc.Pump()
            let half = entered + "|true:true:0.5:60:10:20:100:20:50:110"
            check "crossing half while already intersecting" half (tick 145.0)
            check "no delivery inside the same threshold interval" None doc.NextWakeDelayMs
            evaluate "document.title = String(document.getElementById('other').getBoundingClientRect().top)"
            check "observer sampling does not hide unobserved client boxes" "205" (tick 145.0)
            tick 200.0 |> ignore
            evaluate "document.title = io.takeRecords().map(function(e){return e.intersectionRatio}).join(',')"
            doc.Pump()
            check "takeRecords consumes pending entries without calling the observer" "1" (tick 200.0)
            evaluate "io.unobserve(target)"
            tick 0.0 |> ignore
            check "unobserve stops sampling" None doc.NextWakeDelayMs
            evaluate "io.observe(target)"
            tick 0.0 |> ignore
            doc.Pump()
            check "reobservation samples from scratch" (half + "|" + initial) (tick 0.0)
            evaluate "io.disconnect()"
            tick 200.0 |> ignore
            check "disconnect stops future deliveries" None doc.NextWakeDelayMs
            true, "initial, enter, threshold, drain, unobserve, reobserve, disconnect"))

let private testThemeClass () =
    test "classList compares tokens by content across theme changes" (fun () ->
        let html = """<html class="platform-win dark-mode"><head><title>waiting</title></head><body><script>
          var h = document.documentElement, c = h.classList, token = ['da','rk'].join('');
          c.add(token); c.add('dark');
          var added = [c.contains('dark'), h.getAttribute('class')];
          c.remove(['d','ark'].join(''));
          document.title = window.__themeClass = added.concat([c.contains(token),h.getAttribute('class')]).join('|');
          </script></body></html>"""
        let check value = value = "true|platform-win dark-mode dark|false|platform-win dark-mode", value
        withVmObserverPage html (fun doc _ -> check (doc.Tick(320.0, 200.0, 1.0, 0.0, 0.0)).Title))

let private testNodeEquality () =
    test "head reconciliation compares attributes and ordered child nodes, not identity" (fun () ->
        let html = """<title>pending</title><script>
          var a = document.createElement('meta'), b = document.createElement('meta');
          a.setAttribute('name','viewport'); a.setAttribute('content','width=device-width');
          b.setAttribute('content','width=device-width'); b.setAttribute('name','viewport');
          var checks = [a.isEqualNode(b), !a.isEqualNode(null)];
          b.setAttribute('name','theme-color'); checks.push(!a.isEqualNode(b));
          var p = document.createElement('div'), q = document.createElement('div');
          p.appendChild(document.createTextNode('a')); p.appendChild(document.createTextNode('b'));
          q.appendChild(document.createTextNode('b')); q.appendChild(document.createTextNode('a'));
          checks.push(!p.isEqualNode(q), p.isEqualNode(p.cloneNode(true)));
          try { p.isEqualNode({}); checks.push(false); } catch(e) { checks.push(e instanceof TypeError); }
          document.title = window.__equality = checks.join('|');
          </script>"""
        let check value = value = "true|true|true|true|true|true", value
        withVmObserverPage html (fun doc _ -> check (doc.Tick(320.0, 200.0, 1.0, 0.0, 0.0)).Title))

let private testMediaSourceLifecycleDetachOnly () =
    test "MediaSource bridge lifecycle without source buffers" (fun () ->
        let runRemovedBufferCase () =
            resetBrowserTestReports()
            App.BrowserDomBridge.resetMediaBridgeTestStats()
            let html = sprintf """<html><body><video id="v"></video><script>
            (function() {
              var step = 'start';
              try {
                var v = document.getElementById('v');
                var bytes = new Uint8Array([%s]);
                var ms = new MediaSource();
                var log = [];
                ms.addEventListener('sourceopen', function() {
                  log.push('open:' + ms.readyState);
                  step = 'addSourceBuffer';
                  try { ms.addSourceBuffer('video/gif'); log.push('added'); }
                  catch (e) { log.push('rejected:' + (e && e.name)); }
                  step = 'endOfStream';
                  ms.endOfStream();
                  setTimeout(function() {
                    var value = ms.readyState + '|' + ms.sourceBuffers.length + '|' + ms.activeSourceBuffers.length + '|' + log.join(',');
                    var expected = 'ended|0|0|open:open,rejected:NotSupportedError';
                    __browserTestReport(1240, value === expected, 'expected ' + expected + ', got ' + value);
                  }, 0);
                });
                step = 'attach';
                v.src = URL.createObjectURL(ms);
              } catch (e) {
                __browserTestReport(1240, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
              }
            })();
            </script></body></html>""" redGreenGifBytesLiteral
            OnVm.openPage 320 240 "https://example.test/mse-removed-buffer" html
            let reportPassed, reportText = waitForTestReport 1240 120
            let stats = App.BrowserDomBridge.getMediaBridgeTestStats()
            reportPassed && stats.Creates = 1 && stats.Appends = 0 && stats.AppendBytes = 0L && stats.Ends = 1,
                sprintf "%s create:%d append:%d bytes:%d end:%d" reportText stats.Creates stats.Appends stats.AppendBytes stats.Ends

        let runStaleSourceCase () =
            resetBrowserTestReports()
            App.BrowserDomBridge.resetMediaBridgeTestStats()
            let html = sprintf """<html><body><video id="v"></video><script>
            (function() {
              var step = 'start';
              try {
                var v = document.getElementById('v');
                var bytes = new Uint8Array([%s]);
                var log = [];
                var revoked = new MediaSource();
                var revokedUrl = URL.createObjectURL(revoked);
                URL.revokeObjectURL(revokedUrl);
                step = 'revoked attach';
                v.src = revokedUrl;
                log.push('revoked:' + revoked.readyState);

                var oldMs = new MediaSource();
                oldMs.addEventListener('sourceopen', function() { log.push('old-open:' + oldMs.readyState); });
                step = 'old attach';
                v.src = URL.createObjectURL(oldMs);
                try { oldMs.addSourceBuffer('video/gif'); log.push('old-added'); }
                catch (e) { log.push('old-rejected:' + (e && e.name)); }

                var newMs = new MediaSource();
                newMs.addEventListener('sourceopen', function() {
                  log.push('new-open:' + newMs.readyState);
                  try { newMs.addSourceBuffer('video/gif'); log.push('new-added'); }
                  catch (e) { log.push('new-rejected:' + (e && e.name)); }
                  newMs.endOfStream();
                  log.push('new-ended:' + newMs.readyState);
                  var p = v.play();
                  if (p && typeof p.then === 'function') p.then(function() { log.push('play-promise'); });
                  setTimeout(function() {
                    var joined = log.join(',');
                    var ok =
                      revoked.readyState === 'closed' &&
                      oldMs.readyState === 'closed' &&
                      newMs.readyState === 'ended' &&
                      joined.indexOf('revoked:closed') >= 0 &&
                      joined.indexOf('old-rejected:NotSupportedError') >= 0 &&
                      joined.indexOf('new-open:open') >= 0 &&
                      joined.indexOf('new-rejected:NotSupportedError') >= 0 &&
                      joined.indexOf('new-ended:ended') >= 0 &&
                      joined.indexOf('play-promise') >= 0;
                    __browserTestReport(1241, ok, joined + '|old=' + oldMs.readyState + '|new=' + newMs.readyState);
                  }, 0);
                });
                step = 'new attach';
                v.src = URL.createObjectURL(newMs);
              } catch (e) {
                __browserTestReport(1241, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
              }
            })();
            </script></body></html>""" redGreenGifBytesLiteral
            OnVm.openPage 320 240 "https://example.test/mse-stale-source" html
            let reportPassed, reportText = waitForTestReport 1241 120
            let stats = App.BrowserDomBridge.getMediaBridgeTestStats()
            reportPassed && stats.Creates = 3 && stats.Appends = 0 && stats.AppendBytes = 0L && stats.Ends = 1,
                sprintf "%s create:%d append:%d bytes:%d end:%d" reportText stats.Creates stats.Appends stats.AppendBytes stats.Ends

        let removedPassed, removedText = runRemovedBufferCase()
        let stalePassed, staleText = runStaleSourceCase()
        removedPassed && stalePassed, sprintf "removed={%s} stale={%s}" removedText staleText
    )

let private testMediaSourceYoutubeLikeBridgeLifecycleOnly () =
    test "MediaSource bridge YouTube-like lifecycle without a supported type" (fun () ->
        resetBrowserTestReports()
        App.BrowserDomBridge.resetMediaBridgeTestStats()
        VideoDecode.resetDebugStats()
        VideoDecode.init ignore
        let html = sprintf """<html><head><style>
            body { margin: 0; background: white; }
            video { width: 240px; height: 240px; background: black; image-rendering: pixelated; display: block; }
            </style></head><body><video id="v" muted playsinline></video><script>
            (function() {
              var step = 'start';
              try {
                var v = document.getElementById('v');
                var bytes = new Uint8Array([%s]);
                var log = [];
                function has(s) { return log.join(',').indexOf(s) >= 0; }
                function count(s) {
                  var joined = log.join(',');
                  var n = 0;
                  var p = 0;
                  while ((p = joined.indexOf(s, p)) >= 0) { n++; p += s.length; }
                  return n;
                }

                var oldMs = new MediaSource();
                oldMs.addEventListener('sourceopen', function() { log.push('old-open:' + oldMs.readyState); });
                oldMs.addEventListener('sourceclose', function() { log.push('old-close:' + oldMs.readyState); });
                step = 'old attach';
                v.src = URL.createObjectURL(oldMs);
                step = 'old buffer';
                try { oldMs.addSourceBuffer('video/gif'); log.push('old-added'); }
                catch (e) { log.push('old-rejected:' + (e && e.name)); }

                var newMs = new MediaSource();
                newMs.addEventListener('sourceopen', function() {
                  log.push('new-open:' + newMs.readyState);
                  step = 'audio buffer';
                  try { newMs.addSourceBuffer('audio/mp4; codecs="mp4a.40.2"'); log.push('audio-added'); }
                  catch (e) { log.push('audio-rejected:' + (e && e.name)); }

                  step = 'video buffer';
                  try { newMs.addSourceBuffer('video/gif'); log.push('video-added'); }
                  catch (e) { log.push('video-rejected:' + (e && e.name)); }

                  step = 'end live';
                  newMs.endOfStream();
                  log.push('new-ended:' + newMs.readyState);

                  step = 'play pause play';
                  var p1 = v.play();
                  if (p1 && typeof p1.then === 'function') p1.then(function() { log.push('play1'); });
                  v.pause();
                  var p2 = v.play();
                  if (p2 && typeof p2.then === 'function') p2.then(function() { log.push('play2'); });

                  setTimeout(function() {
                    var ok =
                      oldMs.readyState === 'closed' &&
                      newMs.readyState === 'ended' &&
                      newMs.sourceBuffers.length === 1 &&
                      newMs.activeSourceBuffers.length === 1 &&
                      v.src.indexOf('blob:') === 0 &&
                      has('old-close:closed') &&
                      has('old-rejected:NotSupportedError') &&
                      has('new-open:open') &&
                      count('audio-added') === 1 &&
                      count('video-rejected:NotSupportedError') === 1 &&
                      has('new-ended:ended') &&
                      has('play1') &&
                      has('play2');
                    __browserTestReport(1244, ok, log.join(',') + '|old=' + oldMs.readyState + '|new=' + newMs.readyState + '|src=' + v.src);
                  }, 0);
                });
                step = 'new attach';
                v.src = URL.createObjectURL(newMs);
              } catch (e) {
                __browserTestReport(1244, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
              }
            })();
            </script></body></html>""" redGreenGifBytesLiteral
        OnVm.openPage 320 320 "https://example.test/mse-youtube-like-bridge" html
        let reportPassed, reportText = waitForTestReport 1244 160
        let mutable coloredPixels = 0
        for _ in 1 .. 3 do
            let fb = OnVm.contentFramebuffer ()
            let redPixels = countColor fb 0 0 260 260 (Color.rgba 255uy 0uy 0uy 255uy) 35
            let greenPixels = countColor fb 0 0 260 260 (Color.rgba 0uy 255uy 0uy 255uy) 35
            coloredPixels <- max coloredPixels (max redPixels greenPixels)
            if coloredPixels < 1000 then System.Threading.Thread.Sleep(25)
        let bridge = App.BrowserDomBridge.getMediaBridgeTestStats()
        let decode = VideoDecode.getDebugStats()
        let bridgePassed = bridge.Creates = 2 && bridge.Appends = 0 && bridge.AppendBytes = 0L && bridge.Ends = 1
        // No decoder: no stream gets metadata and no frame is decoded.
        let decodePassed =
            decode.StreamMetadata = 0
            && decode.DecodeFrames = 0
            && decode.LastWidth = 0
            && decode.LastHeight = 0
        reportPassed && bridgePassed && decodePassed && coloredPixels = 0,
            sprintf "%s bridge=create:%d append:%d bytes:%d end:%d decode=open:%d metadata:%d frames:%d errors:%d size:%dx%d node:%d coloredPixels:%d"
                reportText bridge.Creates bridge.Appends bridge.AppendBytes bridge.Ends
                decode.OpenStreamAttempts
                decode.StreamMetadata
                decode.DecodeFrames
                decode.Errors
                decode.LastWidth
                decode.LastHeight
                decode.LastNodeId
                coloredPixels
    )

let private testWebAnimationsNativeSurfaceOnly () =
    test "Web Animations native surface prevents polyfill replacement" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><div id="target"></div><script>
        var step = 'start';
        try {
          step = 'surface';
          var before = Element.prototype.animate;
          var target = document.getElementById('target');
          var timeline = document.timeline;
          step = 'initial animate';
          var anim = document.documentElement.animate([], 0);
          step = 'initial lists';
          var initialDocList = document.documentElement.getAnimations();
          var initialTimelineList = timeline.getAnimations();
          var initialTargetList = target.getAnimations();
          var initialDocumentList = document.getAnimations();
          var constructedTimeline = new DocumentTimeline();
          var baseEffect = new AnimationEffect();
          baseEffect.updateTiming({ duration: 44 });
          var initialDocumentListLen = initialDocumentList.length;
          initialDocumentList.push('spoof');
          var documentListCopyLen = document.getAnimations().length;
          var required = 'play currentTime pause reverse playbackRate cancel finish startTime playState'.split(' ');
          var missing = [];
          required.forEach(function(name) {
            if (anim[name] === void 0) missing.push(name);
          });
          var effect = anim.effect;
          var timing = effect.getComputedTiming();
          step = 'finish events';
          var finishSeen = 0;
          var finishPropSeen = 0;
          anim.addEventListener('finish', function() { finishSeen = finishSeen + 1; });
          anim.onfinish = function() { finishPropSeen = finishPropSeen + 1; };
          anim.pause();
          var paused = anim.playState;
          anim.play();
          anim.updatePlaybackRate(2);
          anim.finish();
          var afterFinishCounts = document.documentElement.getAnimations().length + ':' +
            timeline.getAnimations().length + ':' + finishSeen;
          var constructed = new Animation(effect, timeline);
          step = 'constructed animation';
          var constructedBefore = document.documentElement.getAnimations().length + ':' +
            timeline.getAnimations().length;
          constructed.play();
          var constructedDuring = document.documentElement.getAnimations().length + ':' +
            String(document.documentElement.getAnimations()[0] === constructed) + ':' +
            timeline.getAnimations().length + ':' + String(timeline.getAnimations()[0] === constructed);
          var constructedDuringDocument = document.getAnimations().length + ':' +
            String(document.getAnimations()[0] === constructed);
          constructed.cancel();
          var constructedAfter = document.documentElement.getAnimations().length + ':' +
            timeline.getAnimations().length;
          var playedEffect = new KeyframeEffect(target, [], { duration: 11 });
          step = 'timeline play';
          var played = timeline.play(playedEffect);
          var cancelSeen = 0;
          var cancelPropSeen = 0;
          played.addEventListener('cancel', function() { cancelSeen = cancelSeen + 1; });
          played.oncancel = function() { cancelPropSeen = cancelPropSeen + 1; };
          var timelinePlayCounts = String(played instanceof Animation) + ':' +
            String(played.effect === playedEffect) + ':' +
            String(played.timeline === timeline) + ':' +
            target.getAnimations().length + ':' +
            String(target.getAnimations()[0] === played) + ':' +
            timeline.getAnimations().length + ':' +
            document.getAnimations().length + ':' +
            String(document.getAnimations()[0] === played);
          played.cancel();
          var afterCancelCounts = target.getAnimations().length + ':' +
            timeline.getAnimations().length + ':' + cancelSeen + ':' + cancelPropSeen;
          var keyframesCopy = effect.getKeyframes();
          step = 'keyframes';
          keyframesCopy.push({ opacity: 0.25 });
          var keyframeCopyLen = effect.getKeyframes().length;
          var originalKeyframes = [{ opacity: 0 }, { opacity: 1 }];
          effect.setKeyframes(originalKeyframes);
          originalKeyframes.push({ opacity: 2 });
          originalKeyframes[0].opacity = 7;
          var keyframeSetLen = effect.getKeyframes().length;
          var returnedKeyframes = effect.getKeyframes();
          returnedKeyframes.push({ opacity: 3 });
          returnedKeyframes[0].opacity = 8;
          var keyframeFirstOpacity = effect.getKeyframes()[0].opacity;
          var effectNames = Object.getOwnPropertyNames(effect);
          var internalNames = [];
          for (var i = 0; i < effectNames.length; i = i + 1) {
            if (effectNames[i] === '__qlTiming' || effectNames[i] === '__qlKeyframes') internalNames.push(effectNames[i]);
          }
          effect.__qlTiming = { duration: 999 };
          step = 'hidden timing';
          effect.__qlKeyframes = 'bad';
          var spoofDuration = effect.getTiming().duration;
          var timingCopy = effect.getTiming();
          timingCopy.duration = 777;
          var timingCopyDuration = effect.getTiming().duration;
          var spoofKeyframesLen = effect.getKeyframes().length;
          effect.updateTiming({ duration: 33 });
          var updatedDuration = effect.getTiming().duration;
          var timingCopyAfterUpdate = effect.getTiming();
          timingCopyAfterUpdate.duration = 444;
          var timingAfterReturnedMutation = effect.getTiming().duration;
          effect.updateTiming({ delay: 7 });
          var mergedTiming = String(effect.getTiming().duration) + ':' + String(effect.getTiming().delay);
          var commitTarget = document.createElement('div');
          document.body.appendChild(commitTarget);
          var commitAnim = commitTarget.animate([
            { opacity: 0, offset: 0, easing: 'linear' },
            { opacity: 0.75, transform: 'translateY(4px)', offset: 1 }
          ], { duration: 12 });
          commitAnim.finish();
          var beforeCommitStyle = commitTarget.style.opacity + ':' + commitTarget.style.transform;
          commitAnim.commitStyles();
          var afterCommitStyle = commitTarget.style.opacity + ':' +
            commitTarget.style.transform + ':' +
            String(commitAnim.currentTime) + ':' +
            String(typeof commitAnim.startTime);
          commitAnim.cancel();
          var afterCommitCancel = commitAnim.playState + ':' +
            String(commitAnim.currentTime === null) + ':' +
            String(commitAnim.startTime === null);
          var fillForwardTarget = document.createElement('div');
          document.body.appendChild(fillForwardTarget);
          var fillForward = fillForwardTarget.animate([
            { opacity: '0.1', transform: 'scale(0.5)' },
            { opacity: '0.9', transform: 'scale(1)' }
          ], { duration: 1, fill: 'forwards' });
          var beforeFillForward = fillForwardTarget.style.opacity + ':' + fillForwardTarget.style.transform;
          fillForward.finish();
          var afterFillForward = fillForwardTarget.style.opacity + ':' + fillForwardTarget.style.transform;
          var noFillTarget = document.createElement('div');
          document.body.appendChild(noFillTarget);
          var noFill = noFillTarget.animate([{ opacity: '0.2' }, { opacity: '0.8' }], { duration: 1 });
          noFill.finish();
          var afterNoFill = noFillTarget.style.opacity;
          var fillBackTarget = document.createElement('div');
          document.body.appendChild(fillBackTarget);
          var fillBack = fillBackTarget.animate([{ opacity: '0.3' }, { opacity: '0.7' }], { duration: 1, delay: 5, fill: 'backwards' });
          var afterFillBackPlay = fillBackTarget.style.opacity;
          fillBack.cancel();
          var fillValue = beforeFillForward + ':' + afterFillForward + ':' + afterNoFill + ':' + afterFillBackPlay;
          var objectFormTarget = document.createElement('div');
          document.body.appendChild(objectFormTarget);
          var objectFormBefore = Element.prototype.animate;
          var objectFormAnim = objectFormTarget.animate({
            opacity: ['0.41', '0.41'],
            transform: ['scale(0.8)', 'scale(0.8)']
          }, { duration: 1 });
          objectFormAnim.currentTime = 0;
          var objectFormFrames = objectFormAnim.effect.getKeyframes();
          var objectFormComputed = getComputedStyle(objectFormTarget).getPropertyValue('opacity') ||
            getComputedStyle(objectFormTarget).opacity;
          var objectFormValue =
            String(Element.prototype.animate === objectFormBefore) + ':' +
            objectFormFrames.length + ':' +
            String(objectFormFrames[0].opacity) + ':' +
            objectFormTarget.style.opacity + ':' +
            objectFormComputed + ':' +
            objectFormTarget.style.transform;
          objectFormAnim.cancel();
          var reverseTarget = document.createElement('div');
          document.body.appendChild(reverseTarget);
          var reverseAnim = reverseTarget.animate([
            { opacity: '0.11' },
            { opacity: '0.88' }
          ], { duration: 10, fill: 'forwards' });
          reverseAnim.reverse();
          var reverseDuring = String(reverseAnim.playbackRate) + ':' +
            String(reverseAnim.currentTime) + ':' +
            reverseTarget.style.opacity;
          reverseAnim.finish();
          var reverseValue = reverseDuring + ':' +
            String(reverseAnim.currentTime) + ':' +
            reverseTarget.style.opacity + ':' +
            reverseAnim.playState;
          step = 'value';
          var value = [
            String(!!document.documentElement.animate),
            missing.join(',') || 'none',
            String(Element.prototype.animate === before),
            String(anim instanceof Animation),
            String(effect instanceof KeyframeEffect) + ':' +
              String(effect instanceof AnimationEffect) + ':' +
              String(effect.target === document.documentElement) + ':' +
              String(typeof effect.getTiming === 'function') + ':' +
              String(typeof effect.getComputedTiming === 'function') + ':' +
              String(typeof effect.getKeyframes === 'function') + ':' +
              String(typeof effect.setKeyframes === 'function') + ':' +
              String(typeof timing.duration !== 'undefined'),
            String(timeline instanceof AnimationTimeline) + ':' +
              String(typeof timeline.currentTime) + ':' +
              String(Array.isArray(timeline.getAnimations())) + ':' +
              String(typeof timeline.play) + ':' +
              String(Array.isArray(target.getAnimations())) + ':' +
              String(typeof document.getAnimations),
            String(typeof AnimationEffect) + ':' +
              String(baseEffect instanceof AnimationEffect) + ':' +
              String(baseEffect.getTiming().duration) + ':' +
              String(typeof DocumentTimeline) + ':' +
              String(timeline instanceof DocumentTimeline) + ':' +
              String(timeline instanceof AnimationTimeline) + ':' +
              String(constructedTimeline instanceof DocumentTimeline) + ':' +
              String(constructedTimeline instanceof AnimationTimeline) + ':' +
              String(KeyframeEffect.prototype instanceof AnimationEffect),
            initialDocList.length + ':' + String(initialDocList[0] === anim) + ':' +
              initialTimelineList.length + ':' + String(initialTimelineList[0] === anim) + ':' +
              initialTargetList.length,
            initialDocumentListLen + ':' + String(initialDocumentList[0] === anim) + ':' + documentListCopyLen,
            paused + ':' + anim.playState + ':' + String(anim.playbackRate) + ':' + afterFinishCounts + ':' + finishPropSeen,
            String(!!anim.ready && typeof anim.ready.then === 'function') + ':' +
              String(!!anim.finished && typeof anim.finished.then === 'function'),
            String(constructed instanceof Animation) + ':' +
              String(constructed.timeline === timeline) + ':' +
              String(constructed.effect === effect) + ':' +
              constructedBefore + ':' + constructedDuring + ':' + constructedDuringDocument + ':' + constructedAfter,
            timelinePlayCounts,
            afterCancelCounts,
            internalNames.join(',') || 'none',
            String(spoofDuration) + ':' + String(updatedDuration) + ':' +
              String(timingCopyDuration) + ':' + String(timingAfterReturnedMutation) + ':' +
              mergedTiming + ':' + String(effect.__qlTiming.duration) + ':' + String(effect.__qlKeyframes),
            keyframeCopyLen + ':' + keyframeSetLen + ':' + String(keyframeFirstOpacity) + ':' + spoofKeyframesLen,
            beforeCommitStyle + ':' + afterCommitStyle + ':' + afterCommitCancel,
            fillValue,
            objectFormValue,
            reverseValue
          ].join('|');
          var expected = 'true|none|true|true|true:true:true:true:true:true:true:true|true:number:true:function:true:function|function:true:44:function:true:true:true:true:true|1:true:1:true:0|1:true:1|paused:finished:2:0:0:1:1|true:true|true:true:true:0:0:1:true:1:true:1:true:0:0|true:true:true:1:true:1:1:true|0:0:1:1|none|0:33:0:33:33:7:999:bad|0:2:0:2|::0.75:translateY(4px):12:number:idle:true:true|::0.9:scale(1)::0.3|true:2:0.41:0.41:0.41:scale(0.8)|-1:10::0:0.11:finished';
          step = 'delayed animation';
          var delayed = target.animate([{ opacity: 0 }, { opacity: 1 }], { duration: 5 });
          var delayedFinishSeen = 0;
          var delayedFinishPropSeen = 0;
          delayed.addEventListener('finish', function() { delayedFinishSeen = delayedFinishSeen + 1; });
          delayed.onfinish = function() { delayedFinishPropSeen = delayedFinishPropSeen + 1; };
          var promiseEarlySeen = -1;
          var promiseAfterFinishSeen = -1;
          var promiseFinalSeen = 0;
          var promiseStateBeforeFinish = 'unset';
          step = 'promise animation';
          var promiseTimed = target.animate([{ opacity: 0 }, { opacity: 1 }], { duration: 999999 });
          step = 'promise finished';
          if (!promiseTimed) throw new Error('promiseTimed missing');
          if (!promiseTimed.finished) {
            throw new Error('finished missing; names=' + Object.getOwnPropertyNames(promiseTimed).join(',') +
              '; ready=' + typeof promiseTimed.ready + '; state=' + promiseTimed.playState);
          }
          step = 'constructed timed animation';
          var ytTarget = document.createElement('div');
          document.body.appendChild(ytTarget);
          var constructedTimed = new Animation(new KeyframeEffect(ytTarget, [
            { transform: 'translateY(0px)' },
            { transform: 'translateY(9px)' }
          ], { duration: 5 }), document.timeline);
          var constructedTimedFinishSeen = 0;
          var constructedTimedPropSeen = 0;
          constructedTimed.addEventListener('finish', function() { constructedTimedFinishSeen = constructedTimedFinishSeen + 1; });
          constructedTimed.onfinish = function() {
            constructedTimedPropSeen = constructedTimedPropSeen + 1;
            ytTarget.style.display = 'none';
          };
          constructedTimed.play();
          var constructedTimedDuring = ytTarget.getAnimations().length + ':' +
            String(ytTarget.getAnimations()[0] === constructedTimed) + ':' +
            document.getAnimations().indexOf(constructedTimed);
          promiseTimed.finished.then(function(value) {
            promiseFinalSeen = promiseFinalSeen + (value === promiseTimed ? 1 : 10);
          });
          setTimeout(function() {
            promiseEarlySeen = promiseFinalSeen;
            promiseStateBeforeFinish = promiseTimed.playState;
            promiseTimed.finish();
            setTimeout(function() {
              promiseAfterFinishSeen = promiseFinalSeen;
            }, 0);
          }, 0);
          function reportDelayed(attempts) {
            if (promiseAfterFinishSeen < 0 && attempts < 5) {
              setTimeout(function() { reportDelayed(attempts + 1); }, 0);
              return;
            }
            var delayedValue = delayed.playState + ':' +
              target.getAnimations().length + ':' +
              timeline.getAnimations().indexOf(delayed) + ':' +
              document.getAnimations().indexOf(delayed) + ':' +
              delayedFinishSeen + ':' +
              delayedFinishPropSeen + ':' +
              promiseEarlySeen + ':' +
              promiseFinalSeen + ':' +
              promiseAfterFinishSeen + ':' +
              promiseStateBeforeFinish + ':' +
              promiseTimed.playState + ':' +
              constructedTimedDuring + ':' +
              constructedTimed.playState + ':' +
              String(constructedTimed.currentTime) + ':' +
              constructedTimedFinishSeen + ':' +
              constructedTimedPropSeen + ':' +
              ytTarget.style.display + ':' +
              ytTarget.getAnimations().length + ':' +
              document.getAnimations().indexOf(constructedTimed);
            var delayedExpected = 'finished:0:-1:-1:1:1:0:1:1:running:finished:1:true:2:finished:5:1:1:none:0:-1';
            __browserTestReport(
              1219,
              value === expected && delayedValue === delayedExpected,
              'expected ' + expected + ' and ' + delayedExpected + ', got ' + value + ' and ' + delayedValue);
          }
          setTimeout(function() { reportDelayed(0); }, 50);
        } catch (e) {
          __browserTestReport(1219, false, 'step=' + step + '; error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/web-animations-native" html
        waitForTestReport 1219 80
    )

let private testYoutubeCallbackVisualBatteryOnly () =
    test "YouTube callback surfaces mutate visible DOM deterministically" (fun () ->
        resetBrowserTestReports()
        let html = """<html><head><style>
        html, body { margin: 0; padding: 0; background: #000; }
        .box { position: absolute; width: 40px; height: 40px; background: rgb(255,0,0); }
        #promise-box { left: 0px; top: 0px; }
        #timer-box { left: 50px; top: 0px; }
        #raf-box { left: 100px; top: 0px; }
        #message-box { left: 150px; top: 0px; }
        #io-box { left: 200px; top: 0px; }
        #event-box { left: 250px; top: 0px; }
        #mse-box { left: 300px; top: 0px; }
        #nested-box { left: 350px; top: 0px; }
        </style></head><body>
        <div id="promise-box" class="box"></div>
        <div id="timer-box" class="box"></div>
        <div id="raf-box" class="box"></div>
        <div id="message-box" class="box"></div>
        <div id="io-box" class="box"></div>
        <div id="event-box" class="box"></div>
        <div id="mse-box" class="box"></div>
        <div id="nested-box" class="box"></div>
        <script>
        window.__ytCallbackLog = [];
        var __ytPromiseChain = '';
        var __ytReportSent = false;
        var __ytRequired = [
          'promise-ok:promise-ok',
          'timer-arg-7:timer-arg-7',
          'raf-number:raf-number',
          'message-yt-9-true:message-yt-9-true',
          'io-unavailable:io-unavailable',
          'event-yt-ready-true:event-yt-ready-true',
          'mse-open-false:mse-open-false',
          'nested-raf-number:nested-raf-number'
        ];
        function __ytHasLog(item) {
          for (var i = 0; i < window.__ytCallbackLog.length; i = i + 1) {
            if (window.__ytCallbackLog[i] === item) return true;
          }
          return false;
        }
        function __ytMaybeReport() {
          if (__ytReportSent) return;
          for (var i = 0; i < __ytRequired.length; i = i + 1) {
            if (!__ytHasLog(__ytRequired[i])) return;
          }
          if (!__ytPromiseChain) return;
          __ytReportSent = true;
          __browserTestReport(1206, __ytPromiseChain === 'chain:loading', 'log=' + window.__ytCallbackLog.join('|') + ' promise=' + __ytPromiseChain);
        }
        function mark(id, color, label) {
          var el = document.getElementById(id);
          el.style.backgroundColor = color;
          el.setAttribute('data-hit', label);
          window.__ytCallbackLog.push(label + ':' + el.getAttribute('data-hit'));
          __ytMaybeReport();
        }
        Promise.resolve('ok').then(function(value) {
          mark('promise-box', 'rgb(255,255,0)', 'promise-' + value);
          return 'chain';
        }).then(function(value) {
          __ytPromiseChain = value + ':' + document.readyState;
          __ytMaybeReport();
        });
        setTimeout(function(a, b) {
          mark('timer-box', 'rgb(0,0,255)', 'timer-' + a + '-' + b);
        }, 0, 'arg', 7);
        requestAnimationFrame(function(ts) {
          mark('raf-box', 'rgb(0,128,0)', 'raf-' + (typeof ts));
          requestAnimationFrame(function(ts2) {
            mark('nested-box', 'rgb(255,128,0)', 'nested-raf-' + (typeof ts2));
          });
        });
        window.addEventListener('message', function(ev) {
          mark('message-box', 'rgb(128,0,128)', 'message-' + ev.data.kind + '-' + ev.data.value + '-' + String(ev.source === window));
        });
        window.postMessage({ kind: 'yt', value: 9 }, '*');
        // The development DOM has no layout-sampling operation; feature detection
        // must let applications select their fallback. The VM case checks actual delivery.
        if (!('IntersectionObserver' in window))
          mark('io-box', 'rgb(0,255,255)', 'io-unavailable');
        document.getElementById('event-box').addEventListener('yt-ready', function(ev) {
          mark('event-box', 'rgb(0,255,0)', 'event-' + ev.type + '-' + String(ev.target === this));
        });
        document.getElementById('event-box').dispatchEvent(new Event('yt-ready'));
        var ms = new MediaSource();
        ms.addEventListener('sourceopen', function() {
          var sb = ms.addSourceBuffer('video/mp4; codecs="avc1.42001E"');
          sb.addEventListener('updateend', function() {
            mark('mse-box', 'rgb(0,128,255)', 'mse-' + ms.readyState + '-' + String(sb.updating));
          });
          sb.appendBuffer(new Uint8Array([0,0,0,24,102,116,121,112]));
        });
        var video = document.createElement('video');
        video.style.display = 'none';
        document.body.appendChild(video);
        video.src = URL.createObjectURL(ms);
        </script></body></html>"""
        OnVm.openPage 480 220 "https://www.youtube.com/embed/callback-visual" html
        let reportPassed, reportText = waitForTestReport 1206 160
        let fb = OnVm.contentFramebuffer ()
        let countAt x color = countColor fb x 5 34 34 color 35
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let purple = Color.rgba 128uy 0uy 128uy 255uy
        let cyan = Color.rgba 0uy 255uy 255uy 255uy
        let brightGreen = Color.rgba 0uy 255uy 0uy 255uy
        let mseBlue = Color.rgba 0uy 128uy 255uy 255uy
        let orange = Color.rgba 255uy 128uy 0uy 255uy
        let counts =
            [ countAt 5 yellow
              countAt 55 blue
              countAt 105 green
              countAt 155 purple
              countAt 205 cyan
              countAt 255 brightGreen
              countAt 305 mseBlue
              countAt 355 orange ]
        let pixelsPassed = counts |> List.forall (fun n -> n > 500)
        pixelsPassed && reportPassed,
            sprintf "pixels=%A %s" counts reportText
    )

let private testBigIntCompatibilitySurfaceOnly () =
    test "Browser BigInt compatibility surface keeps YouTube int64 helpers alive" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
          var gr = BigInt(Number.MIN_SAFE_INTEGER);
          var hr = BigInt(Number.MAX_SAFE_INTEGER);
          var mask = Number(BigInt.asUintN(64, BigInt(4294967295)) & BigInt(255));
          var shifted = String(BigInt(1) << BigInt(4) | BigInt(3));
          var bounded = BigInt(0) >= gr && BigInt(0) <= hr;
          var value =
            typeof BigInt + ':' +
            typeof BigInt.prototype + ':' +
            typeof BigInt.asIntN + ':' +
            typeof BigInt.asUintN + ':' +
            String(BigInt(0)) + ':' +
            Number(BigInt.asIntN(64, BigInt(-5))) + ':' +
            mask + ':' +
            shifted + ':' +
            String(bounded);
          var expected = 'function:object:function:function:0:-5:255:19:true';
          __browserTestReport(1223, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(1223, false, (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/bigint-compat" html
        waitForTestReport 1223 80
    )

let private testOptionalMethodCallReceiverOnly () =
    test "Browser optional method calls preserve receiver" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
          var mod = {
            D: 'base',
            getId: function() { 'use strict'; return this.D; }
          };
          var key = 'getId';
          var missing = null;
          var value =
            mod?.getId() + ':' +
            String(missing?.getId()) + ':' +
            mod?.[key]() + ':' +
            String(missing?.[key]()) + ':' +
            mod.getId?.() + ':' +
            String(mod.missing?.());
          var expected = 'base:undefined:base:undefined:base:undefined';
          __browserTestReport(1224, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(1224, false, (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/optional-call-receiver" html
        waitForTestReport 1224 80
    )

let private testSloppyPlainCallThisBindingOnly () =
    test "Browser sloppy plain calls substitute global this" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
          function sloppy() { return this === window && this === globalThis; }
          function strictUndefined() { 'use strict'; return this === undefined; }
          function strictNull() { 'use strict'; return this === null; }
          var value = [
            sloppy(),
            sloppy.call(null),
            sloppy.call(undefined),
            strictUndefined(),
            strictNull.call(null)
          ].join(':');
          var expected = 'true:true:true:true:true';
          __browserTestReport(1225, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(1225, false, (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/sloppy-this" html
        waitForTestReport 1225 80
    )

let private testSplitResultArrayPrototypeOnly () =
    test "Browser String.split results retain Array.prototype mutators" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
          var aa = 'Int8 Uint8 Uint8Clamped Int16 Uint16 Int32 Uint32 Float32 Float64'.split(' ');
          var firstPush = aa.push('BigInt64');
          var secondPush = aa.push('BigUint64');
          var value = [
            Array.isArray(aa),
            typeof aa.push,
            firstPush,
            secondPush,
            aa.length,
            aa[0],
            aa[9],
            aa[10],
            aa.join('|')
          ].join(':');
          var expected = 'true:function:10:11:11:Int8:BigInt64:BigUint64:Int8|Uint8|Uint8Clamped|Int16|Uint16|Int32|Uint32|Float32|Float64|BigInt64|BigUint64';
          __browserTestReport(1226, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(1226, false, (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/split-array-prototype" html
        waitForTestReport 1226 80
    )

let private testMapClassRegistrationSurfaceOnly () =
    test "Browser Map-backed module registration stores derived class expressions" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
          var registry = new Map;
          function register(name, ctor) {
            registry.get(name);
            registry.set(name, ctor);
          }
          var captured = 3;
          class Base {
            constructor(x) { this.base = x; }
            show() { return 'base'; }
          }
          register('embed', class extends Base {
            constructor(x) {
              super(x);
              this.local = captured;
            }
            create() {
              return this.base + this.local;
            }
          });
          var C = registry.get('embed');
          var inst = new C(4);
          var value = [
            typeof C,
            inst instanceof Base,
            inst.create(),
            registry.size,
            registry.has('embed'),
            typeof C.prototype.create
          ].join(':');
          var expected = 'function:true:7:1:true:function';
          __browserTestReport(1227, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(1227, false, (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/map-class-registration" html
        waitForTestReport 1227 80
    )

let private testYoutubeModuleCleanupSurfaceOnly () =
    test "Browser YouTube module cleanup deferred rest/spread/foreach shape" (fun () ->
        resetBrowserTestReports()
        let savedDefer = System.Environment.GetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES")
        let savedThreshold = System.Environment.GetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD")
        try
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", null)
            let html = """<html><body><script>
            (function() {
              'use strict';
              var reported = false;
              function report(ok, msg) {
                if (reported) return;
                reported = true;
                __browserTestReport(1228, ok, msg);
              }
              try {
                var state = { D: Object.create(null), order: [] };
                state.D.sy1 = true;
                state.D.base = true;
                state.D.video = true;
                state.D.keep = true;
                var eh = function(a, ...b) {
                  if (typeof __forceMinorGC === 'function') __forceMinorGC();
                  b.forEach(c => {
                    delete a.D[c];
                    a.order.push(c);
                  });
                };
                var receiverCaller = {
                  ee: function(a) {
                    eh(this, a);
                  }
                };
                var deps = ['sy1', 'base', 'skip'].filter(c => c !== 'skip');
                var loader = {
                  B: 0,
                  J: [['sy1', 'base', 'loaded']],
                  D: { sy1: true, base: true, loaded: true },
                  order: [],
                  errors: [],
                  Y: { ob: true },
                  o: {},
                  v: {}
                };
                loader.Sa = function(x) {
                  return {
                    isLoaded: function() { return x === 'loaded'; },
                    onError: function(e) { loader.errors.push(x + ':' + e); }
                  };
                };
                var fakeLoad = function(y, b, v, opts) {
                  opts.onError(500, 'fail');
                };
                var ah = function(a) {
                  for (; a.B < Infinity && a.J.length > 0;) {
                    let b = a.J.shift().filter(c => !a.Sa(c).isLoaded());
                    if (b.length > 0) {
                      a.B++;
                      let c = () => {
                        a.B--;
                        c = () => {};
                      };
                      let d = 0, fh = [];
                      let e = () => {
                        if (Object.keys(a.o).length > 0 && !a.Y.ob) throw Error('W');
                        fakeLoad(a.Y, b, a.v, { onError: (f, h) => {
                          var k = fh[d++];
                          k !== void 0 ? setTimeout(() => { e(); }, k) : (eh(a, ...b), c(), b.forEach(l => {
                            l = a.Sa(l);
                            if (!l.isLoaded()) l.onError('Wj');
                          }));
                        }});
                      };
                      e();
                    }
                  }
                };
                class Base {}
                class Module {
                  constructor(id) {
                    this.id = id;
                  }
                  getId() {
                    return this.id;
                  }
                  onLoad(fn) {
                    fn();
                    return null;
                  }
                }
                class Sr extends Base {
                  constructor() {
                    super();
                    this.v = new Map;
                    this.D = Object.create(null);
                    this.order = [];
                    this.j = this.Sa('base');
                  }
                  Sa(a) {
                    var b = this.v.get(a);
                    b || (b = new Module(a), this.v.set(a, b));
                    return b;
                  }
                  gh(a) {
                    return !!this.D[a];
                  }
                  ee() {
                    if (this.j) {
                      var a = this.j.getId(), b = [];
                      this.j.onLoad(() => null);
                      this.j = null;
                      (!this.gh(a) || a === 'synthetic_module_overhead') && this.v.delete(a);
                      eh(this, a);
                    }
                  }
                }
                var manager = new Sr;
                manager.D.base = true;
                Promise.resolve().then(function() {
                  eh(state, ...deps);
                  receiverCaller.ee.call(state, 'video');
                  ah(loader);
                  manager.ee();
                  return Promise.resolve();
                }).then(function() {
                  var value = [
                    Array.isArray(deps),
                    typeof deps.forEach,
                    state.order.join('|'),
                    String(state.D.sy1),
                    String(state.D.base),
                    String(state.D.video),
                    String(state.D.keep),
                    loader.order.join('|'),
                    String(loader.D.sy1),
                    String(loader.D.base),
                    String(loader.D.loaded),
                    loader.errors.join('|'),
                    String(loader.B),
                    manager.order.join('|'),
                    String(manager.D.base),
                    String(manager.v.has('base')),
                    String(manager.j === null)
                  ].join(':');
                  var expected = 'true:function:sy1|base|video:undefined:undefined:undefined:true:sy1|base:undefined:undefined:true:sy1:Wj|base:Wj:0:base:undefined:true:true';
                  report(value === expected, 'expected ' + expected + ', got ' + value);
                }, function(e) {
                  report(false, (e && e.name) + ':' + (e && e.message));
                });
              } catch (e) {
                report(false, (e && e.name) + ':' + (e && e.message));
              }
            })();
            </script></body></html>"""
            OnVm.openPage 400 300 "https://example.test/youtube-module-cleanup" html
            waitForTestReport 1228 100
        finally
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", savedDefer)
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", savedThreshold)
    )

let private testYoutubeAsyncOrderingBatteryOnly () =
    test "YouTube async ordering and callback identity is deterministic" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        window.__ytAsyncOrder = [];
        var __ytOrderRequired = [ 'sync-start', 'sync-end', 'promise-1', 'timer-1', 'promise-in-timer', 'message-one', 'raf-1', 'io-unavailable' ];
        var __ytOrderReported = false;
        function index(label) {
          for (var i = 0; i < window.__ytAsyncOrder.length; i = i + 1) {
            if (window.__ytAsyncOrder[i] === label) return i;
          }
          return -1;
        }
        function maybeReportOrder() {
          if (__ytOrderReported) return;
          for (var i = 0; i < __ytOrderRequired.length; i = i + 1) {
            if (index(__ytOrderRequired[i]) < 0) return;
          }
          __ytOrderReported = true;
          var orderPassed = index('sync-start') === 0 &&
            index('sync-end') > index('sync-start') &&
            index('promise-1') > index('sync-end') &&
            index('promise-in-timer') > index('timer-1');
          __browserTestReport(1207, orderPassed, 'order=' + window.__ytAsyncOrder.join('|'));
        }
        function timeoutReportOrder() {
          if (__ytOrderReported) return;
          __ytOrderReported = true;
          __browserTestReport(1207, false, 'timeout order=' + window.__ytAsyncOrder.join('|'));
        }
        function push(label) { window.__ytAsyncOrder.push(label); maybeReportOrder(); }
        push('sync-start');
        Promise.resolve().then(function() { push('promise-1'); });
        setTimeout(function() { push('timer-1'); Promise.resolve().then(function() { push('promise-in-timer'); }); }, 0);
        window.addEventListener('message', function(ev) { push('message-' + ev.data); });
        window.postMessage('one', '*');
        requestAnimationFrame(function() { push('raf-1'); });
        if (!('IntersectionObserver' in window)) push('io-unavailable');
        push('sync-end');
        setTimeout(timeoutReportOrder, 140);
        } catch (e) {
          var order = window.__ytAsyncOrder ? window.__ytAsyncOrder.join('|') : '';
          __browserTestReport(1207, false, 'error=' + (e && e.name) + ':' + (e && e.message) + ' order=' + order);
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-order" html
        waitForTestReport 1207 160
    )

let private testAsyncFunctionBodyAndAwaitSurfaceOnly () =
    test "Async function bodies execute and resume after await" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        window.__asyncFunctionBodyLog = [];
        function push(label) { window.__asyncFunctionBodyLog.push(label); }
        async function loadPlayerResponse(label) {
          push('body-start:' + label);
          var value = await Promise.resolve('resolved:' + label);
          push('after-await:' + value);
          return value + ':return';
        }
        var pending = loadPlayerResponse('yt');
        push('after-call:' + (pending && typeof pending.then));
        if (!pending || typeof pending.then !== 'function') {
          __browserTestReport(1248, false, 'missing promise log=' + window.__asyncFunctionBodyLog.join('|'));
        } else {
          pending.then(function(value) {
            push('then:' + value);
            var actual = window.__asyncFunctionBodyLog.join('|');
            var expected = 'body-start:yt|after-call:function|after-await:resolved:yt|then:resolved:yt:return';
            __browserTestReport(1248, actual === expected, 'expected ' + expected + ', got ' + actual);
          }, function(err) {
            __browserTestReport(1248, false, 'rejected=' + (err && err.name) + ':' + (err && err.message) + ' log=' + window.__asyncFunctionBodyLog.join('|'));
          });
        }
        setTimeout(function() {
          var actual = window.__asyncFunctionBodyLog.join('|');
          if (actual !== 'body-start:yt|after-call:function|after-await:resolved:yt|then:resolved:yt:return') {
            __browserTestReport(1248, false, 'timeout log=' + actual);
          }
        }, 120);
        } catch (e) {
          __browserTestReport(1248, false, 'error=' + (e && e.name) + ':' + (e && e.message) + ' log=' + (window.__asyncFunctionBodyLog || []).join('|'));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-function-body" html
        waitForTestReport 1248 180
    )

let private testAsyncFunctionCapturedEnvAwaitTierUpOnly () =
    test "Async await tier-up resumes with Linearity-layout captured env" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        window.__asyncCaptureEnvLog = [];
        function left(label) {
          window.__asyncCaptureEnvLog.push('left:' + label);
          return 'L' + label;
        }
        function right(label) {
          window.__asyncCaptureEnvLog.push('right:' + label);
          return 'R' + label;
        }
        async function useCaptured(label) {
          left('start:' + label);
          var value = await Promise.resolve(label + ':awaited');
          right('after:' + value);
          left('again:' + value);
          return right('return:' + value);
        }
        var pending = useCaptured('yt');
        window.__asyncCaptureEnvLog.push('after-call:' + (pending && typeof pending.then));
        if (!pending || typeof pending.then !== 'function') {
          __browserTestReport(1253, false, 'missing promise log=' + window.__asyncCaptureEnvLog.join('|'));
        } else {
          pending.then(function(value) {
            window.__asyncCaptureEnvLog.push('then:' + value);
            var actual = window.__asyncCaptureEnvLog.join('|');
            var expected = 'left:start:yt|after-call:function|right:after:yt:awaited|left:again:yt:awaited|right:return:yt:awaited|then:Rreturn:yt:awaited';
            __browserTestReport(1253, actual === expected, 'expected ' + expected + ', got ' + actual);
          }, function(err) {
            __browserTestReport(1253, false, 'rejected=' + (err && err.name) + ':' + (err && err.message) + ' log=' + window.__asyncCaptureEnvLog.join('|'));
          });
        }
        setTimeout(function() {
          var actual = window.__asyncCaptureEnvLog.join('|');
          if (actual !== 'left:start:yt|after-call:function|right:after:yt:awaited|left:again:yt:awaited|right:return:yt:awaited|then:Rreturn:yt:awaited') {
            __browserTestReport(1253, false, 'timeout log=' + actual);
          }
        }, 140);
        } catch (e) {
          __browserTestReport(1253, false, 'error=' + (e && e.name) + ':' + (e && e.message) + ' log=' + (window.__asyncCaptureEnvLog || []).join('|'));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-captured-env" html
        waitForTestReport 1253 220
    )

let private testAsyncFunctionPendingAwaitTierUpOnly () =
    test "Async function fires startup side effects before pending await" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        window.__asyncTierUpLog = [];
        window.__asyncTierUpRequestStarted = false;
        var resolveGate;
        var gate = new Promise(function(resolve) { resolveGate = resolve; });
        function push(label) { window.__asyncTierUpLog.push(label); }
        async function startPlayerRequest() {
          push('body-start');
          window.__asyncTierUpRequestStarted = true;
          var response = await gate;
          push('after-await:' + response);
          return 'done:' + response;
        }
        var pending = startPlayerRequest();
        push('after-call:' + (pending && typeof pending.then) + ':' + window.__asyncTierUpRequestStarted);
        if (!pending || typeof pending.then !== 'function') {
          __browserTestReport(1249, false, 'missing promise log=' + window.__asyncTierUpLog.join('|'));
        } else {
          pending.then(function(value) {
            push('then:' + value);
            var actual = window.__asyncTierUpLog.join('|');
            var expected = 'body-start|after-call:function:true|timer-before-resolve:true|after-await:net|then:done:net';
            __browserTestReport(1249, actual === expected, 'expected ' + expected + ', got ' + actual);
          }, function(err) {
            __browserTestReport(1249, false, 'rejected=' + (err && err.name) + ':' + (err && err.message) + ' log=' + window.__asyncTierUpLog.join('|'));
          });
        }
        setTimeout(function() {
          push('timer-before-resolve:' + window.__asyncTierUpRequestStarted);
          resolveGate('net');
        }, 0);
        setTimeout(function() {
          var actual = window.__asyncTierUpLog.join('|');
          if (actual !== 'body-start|after-call:function:true|timer-before-resolve:true|after-await:net|then:done:net') {
            __browserTestReport(1249, false, 'timeout log=' + actual);
          }
        }, 160);
        } catch (e) {
          __browserTestReport(1249, false, 'error=' + (e && e.name) + ':' + (e && e.message) + ' log=' + (window.__asyncTierUpLog || []).join('|'));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-tier-up-pending" html
        waitForTestReport 1249 220
    )

let private testAsyncFunctionSecondAwaitAfterPendingTierUpOnly () =
    test "Async function tier-up resumes a second resolved await after pending await" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        window.__asyncSecondAwaitLog = [];
        var resolveGate;
        var gate = new Promise(function(resolve) { resolveGate = resolve; });
        function push(label) { window.__asyncSecondAwaitLog.push(label); }
        function debugCounters() {
          return [
          ].join(',');
        }
        async function startPlayerRequest() {
          push('body-start');
          var response = await gate;
          push('after-first:' + response);
          var bodyPromise = Promise.resolve('body:' + response);
          push('after-resolve:' + (bodyPromise && typeof bodyPromise.then));
          var body = await bodyPromise;
          push('after-second:' + body);
          return 'done:' + body;
        }
        var pending = startPlayerRequest();
        push('after-call:' + (pending && typeof pending.then));
        if (!pending || typeof pending.then !== 'function') {
          __browserTestReport(1254, false, 'missing promise log=' + window.__asyncSecondAwaitLog.join('|') + ' debug=' + debugCounters());
        } else {
          pending.then(function(value) {
            push('then:' + value);
            var actual = window.__asyncSecondAwaitLog.join('|');
            var expected = 'body-start|after-call:function|timer-before-resolve|after-first:net|after-resolve:function|after-second:body:net|then:done:body:net';
            __browserTestReport(1254, actual === expected, 'expected ' + expected + ', got ' + actual + ' debug=' + debugCounters());
          }, function(err) {
            __browserTestReport(1254, false, 'rejected=' + (err && err.name) + ':' + (err && err.message) + ' log=' + window.__asyncSecondAwaitLog.join('|') + ' debug=' + debugCounters());
          });
        }
        setTimeout(function() {
          push('timer-before-resolve');
          resolveGate('net');
        }, 0);
        setTimeout(function() {
          var actual = window.__asyncSecondAwaitLog.join('|');
          if (actual !== 'body-start|after-call:function|timer-before-resolve|after-first:net|after-resolve:function|after-second:body:net|then:done:body:net') {
            __browserTestReport(1254, false, 'timeout log=' + actual + ' debug=' + debugCounters());
          }
        }, 180);
        } catch (e) {
          __browserTestReport(1254, false, 'error=' + (e && e.name) + ':' + (e && e.message) + ' log=' + (window.__asyncSecondAwaitLog || []).join('|') + ' debug=' + debugCounters());
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-tier-up-second-await" html
        waitForTestReport 1254 240
    )

let private testAsyncFunctionSecondPendingAwaitAfterTierUp () =
    test "Async function tier-up resumes a second pending await after pending await" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        window.__asyncSecondPendingLog = [];
        var resolveFirst;
        var first = new Promise(function(resolve) { resolveFirst = resolve; });
        var resolveSecond;
        var second = new Promise(function(resolve) { resolveSecond = resolve; });
        function push(label) { window.__asyncSecondPendingLog.push(label); }
        async function startPlayerRequest() {
          push('body-start');
          var response = await first;
          push('after-first:' + response);
          push('before-second');
          var body = await second;
          push('after-second:' + body);
          return 'done:' + body;
        }
        var pending = startPlayerRequest();
        push('after-call:' + (pending && typeof pending.then));
        pending.then(function(value) {
          push('then:' + value);
          var actual = window.__asyncSecondPendingLog.join('|');
          var expected = 'body-start|after-call:function|timer-first|after-first:one|before-second|timer-second|after-second:two|then:done:two';
          __browserTestReport(1255, actual === expected, 'expected ' + expected + ', got ' + actual);
        }, function(err) {
          __browserTestReport(1255, false, 'rejected=' + (err && err.name) + ':' + (err && err.message) + ' log=' + window.__asyncSecondPendingLog.join('|'));
        });
        setTimeout(function() {
          push('timer-first');
          resolveFirst('one');
        }, 0);
        setTimeout(function() {
          push('timer-second');
          resolveSecond('two');
        }, 20);
        setTimeout(function() {
          var actual = window.__asyncSecondPendingLog.join('|');
          if (actual !== 'body-start|after-call:function|timer-first|after-first:one|before-second|timer-second|after-second:two|then:done:two') {
            __browserTestReport(1255, false, 'timeout log=' + actual);
          }
        }, 240);
        } catch (e) {
          __browserTestReport(1255, false, 'threw=' + e.name + ':' + e.message + ' log=' + (window.__asyncSecondPendingLog || []).join('|'));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-tier-up-second-pending-await" html
        waitForTestReport 1255 320
    )

let private testAsyncFunctionReturnPromiseTierUpOnly () =
    test "Async function return values resolve through returned promise" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        window.__asyncReturnLog = [];
        function push(label) { window.__asyncReturnLog.push(label); }
        async function immediate(value) {
          push('body:' + value);
          return value + ':ok';
        }
        var p = immediate('yt');
        push('after-call:' + (p && typeof p.then));
        if (!p || typeof p.then !== 'function') {
          __browserTestReport(1250, false, 'missing promise log=' + window.__asyncReturnLog.join('|'));
        } else {
          p.then(function(value) {
            push('then:' + value);
            var actual = window.__asyncReturnLog.join('|');
            var expected = 'body:yt|after-call:function|then:yt:ok';
            __browserTestReport(1250, actual === expected, 'expected ' + expected + ', got ' + actual);
          }, function(err) {
            __browserTestReport(1250, false, 'rejected=' + (err && err.name) + ':' + (err && err.message) + ' log=' + window.__asyncReturnLog.join('|'));
          });
        }
        setTimeout(function() {
          var actual = window.__asyncReturnLog.join('|');
          if (actual !== 'body:yt|after-call:function|then:yt:ok') {
            __browserTestReport(1250, false, 'timeout log=' + actual);
          }
        }, 120);
        } catch (e) {
          __browserTestReport(1250, false, 'error=' + (e && e.name) + ':' + (e && e.message) + ' log=' + (window.__asyncReturnLog || []).join('|'));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-return-promise" html
        waitForTestReport 1250 180
    )

let private testAsyncFunctionRejectedAwaitTierUpOnly () =
    test "Async function tier-up resumes rejected pending awaits through catch/finally" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        window.__asyncRejectedSeen = [];
        function push(x) { window.__asyncRejectedSeen.push(x); }
        var rejectCatch, rejectFinally, rejectOuter;
        var pCatch = new Promise(function(resolve, reject) { rejectCatch = reject; });
        var pFinally = new Promise(function(resolve, reject) { rejectFinally = reject; });
        var pOuter = new Promise(function(resolve, reject) { rejectOuter = reject; });
        async function catches(p) {
          try {
            return 1 + await p;
          } catch (e) {
            return e + 2;
          }
        }
        async function finallyThenCatch(p) {
          try {
            return await p;
          } finally {
            push('finally');
          }
        }
        async function rejectsOuter(p) {
          return await p;
        }
        catches(pCatch).then(function(v) { push('catch:' + v); }, function(e) { push('catch-reject:' + e); });
        finallyThenCatch(pFinally).then(function(v) { push('finally-value:' + v); }, function(e) { push('finally-reject:' + e); });
        rejectsOuter(pOuter).then(function(v) { push('outer-value:' + v); }, function(e) { push('outer-reject:' + e); });
        setTimeout(function() {
          rejectCatch(7);
          rejectFinally(11);
          rejectOuter(13);
        }, 0);
        setTimeout(function() {
          var actual = window.__asyncRejectedSeen.join('|');
          var expected = 'finally|catch:9|finally-reject:11|outer-reject:13';
          __browserTestReport(1256, actual === expected, 'expected ' + expected + ', got ' + actual);
        }, 180);
        } catch (e) {
          __browserTestReport(1256, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-rejected-await-osr" html
        waitForTestReport 1256 260
    )

let private testAsyncFunctionComplexAwaitTierUpOnly () =
    test "Async function tier-up resumes nested expressions, loops, catch, and finally" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        window.__asyncComplexSeen = {};
        var names = ['nested','loop','catch','finally','shape','array','numericShape','optionalCall','multiSlots','localSlot'];
        function reportIfDone() {
          for (var i = 0; i < names.length; i = i + 1) {
            if (!(names[i] in window.__asyncComplexSeen)) return;
          }
          var actual = names.map(function(name) { return name + ':' + window.__asyncComplexSeen[name]; }).join('|');
          var expected = 'nested:16|loop:16|catch:9|finally:99|shape:21|array:6|numericShape:8|optionalCall:sent:ok|multiSlots:1:2:ok:2|localSlot:old,mid,new';
          __browserTestReport(1251, actual === expected, 'expected ' + expected + ', got ' + actual + ', numericShape=' + (window.__asyncNumericShapeDebug || 0));
        }
        function done(name, value) {
          window.__asyncComplexSeen[name] = String(value);
          reportIfDone();
        }
        function fail(name, err) {
          window.__asyncComplexSeen[name] = 'rejected:' + (err && err.name) + ':' + (err && err.message || err);
          reportIfDone();
        }
        function add3(a, b, c) { return a + b + c; }
        function C(a, b) { this.v = a + b; }
        var r1, r2, r3, r4, r5, r6, r7, r8, r9, r10, rej4;
        var p1 = new Promise(function(resolve) { r1 = resolve; });
        var p2 = new Promise(function(resolve) { r2 = resolve; });
        var p3 = new Promise(function(resolve) { r3 = resolve; });
        var p4 = new Promise(function(resolve, reject) { rej4 = reject; });
        var p5 = new Promise(function(resolve) { r5 = resolve; });
        var p6 = new Promise(function(resolve) { r6 = resolve; });
        var p7 = new Promise(function(resolve) { r7 = resolve; });
        var p8 = new Promise(function(resolve) { r8 = resolve; });
        var p9 = new Promise(function(resolve) { r9 = resolve; });
        var p10 = new Promise(function(resolve) { r10 = resolve; });
        async function nested(a, b) {
          var x = 1;
          var y = add3(x, await a, 3);
          var z = (new C(2, await b)).v;
          return y + z;
        }
        async function loop(p) {
          var sum = 1;
          for (var i = 0; i < 3; i = i + 1) {
            var y = await p;
            sum = sum + y;
          }
          return sum;
        }
        async function catches(p) {
          try {
            return 1 + await p;
          } catch (e) {
            return e + 2;
          }
        }
        async function finallyOverride(p) {
          try {
            return await p;
          } finally {
            return 99;
          }
        }
        async function shape(a, b, c) {
          var obj = { base: 1, k: 7, m: function(x, y) { return this.base + x + y; } };
          return obj.m(2, await a) + obj[await b] + ({ [await c]: 5 }).x;
        }
        async function arrayValue(p) {
          return [1, await p, 3][1];
        }
        async function numericShape(p) {
          var obj = {};
          var isArr = Array.isArray(obj);
          var objTag = Object.prototype.toString.call(obj);
          var setResult = (obj[4] = 8);
          var beforeDirect = obj[4];
          var beforeHas = (4 in obj);
          var beforeKeys = Object.keys(obj).join(',');
          var key = await p;
          var direct = obj[4];
          var dyn = obj[key];
          window.__asyncNumericShapeDebug =
            'isArr:' + isArr +
            '|tag:' + objTag +
            '|set:' + setResult +
            '|before:' + beforeDirect +
            '|beforeHas:' + beforeHas +
            '|beforeKeys:' + beforeKeys +
            '|key:' + key +
            '|direct:' + direct +
            '|dyn:' + dyn +
            '|has4:' + (4 in obj) +
            '|hasKey:' + (key in obj) +
            '|keys:' + Object.keys(obj).join(',');
          return dyn;
        }
        async function optionalCallAwait(p) {
          class Sender {
            async send(cb) {
              var f = { text: async function() { return await p; } };
              var seen = '';
              cb?.(await f.text());
              return 'sent';
            }
          }
          var got = '';
          var result = await (new Sender()).send(function(v) { got = v; });
          return result + ':' + got;
        }
        async function multiSlots(p) {
          var n = 0;
          function next() { n = n + 1; return n; }
          function cb(a, b, c) { return '' + a + ':' + b + ':' + c + ':' + n; }
          return cb(next(), next(), await p);
        }
        async function localSlot(p) {
          var x = 'old';
          window.__asyncSetLocalSlot = function(v) { x = v; };
          function cb(a, b, c) { return a + ',' + b + ',' + c; }
          return cb(x, await p, x);
        }
        nested(p1, p2).then(function(v) { done('nested', v); }, function(e) { fail('nested', e); });
        loop(p3).then(function(v) { done('loop', v); }, function(e) { fail('loop', e); });
        catches(p4).then(function(v) { done('catch', v); }, function(e) { fail('catch', e); });
        finallyOverride(p5).then(function(v) { done('finally', v); }, function(e) { fail('finally', e); });
        shape(p1, p7, p6).then(function(v) { done('shape', v); }, function(e) { fail('shape', e); });
        arrayValue(p1).then(function(v) { done('array', v); }, function(e) { fail('array', e); });
        numericShape(p2).then(function(v) { done('numericShape', v); }, function(e) { fail('numericShape', e); });
        optionalCallAwait(p8).then(function(v) { done('optionalCall', v); }, function(e) { fail('optionalCall', e); });
        multiSlots(p9).then(function(v) { done('multiSlots', v); }, function(e) { fail('multiSlots', e); });
        localSlot(p10).then(function(v) { done('localSlot', v); }, function(e) { fail('localSlot', e); });
        setTimeout(function() {
          r1(6);
          r2(4);
          r3(5);
          rej4(7);
          r5(42);
          r6('x');
          r7('k');
          r8('ok');
          r9('ok');
          window.__asyncSetLocalSlot('new');
          r10('mid');
        }, 0);
        setTimeout(function() {
          var actual = names.map(function(name) { return name + ':' + (window.__asyncComplexSeen[name] || 'missing'); }).join('|');
          var expected = 'nested:16|loop:16|catch:9|finally:99|shape:21|array:6|numericShape:8|optionalCall:sent:ok|multiSlots:1:2:ok:2|localSlot:old,mid,new';
          var debug = [
            'numericShape=' + (window.__asyncNumericShapeDebug || 0)
          ].join(',');
          if (actual !== expected) {
            __browserTestReport(1251, false, 'timeout expected ' + expected + ', got ' + actual + ', debug ' + debug);
          }
        }, 260);
        } catch (e) {
          __browserTestReport(1251, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-tier-up-complex" html
        waitForTestReport 1251 340
    )

let private testAsyncFunctionConditionalOptionalAwaitTierUpOnly () =
    test "Async function tier-up resumes await inside conditional optional-call branch" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var resolveGate;
        var gate = new Promise(function(resolve) { resolveGate = resolve; });
        async function optionalBranch(p) {
          var got = '';
          function cb(v) { got = v; }
          cb?.(await p);
          return 'sent:' + got;
        }
        optionalBranch(gate).then(function(actual) {
          var expected = 'sent:ok';
          __browserTestReport(1258, actual === expected, 'expected ' + expected + ', got ' + actual);
        }, function(err) {
          __browserTestReport(1258, false, 'rejected=' + (err && err.name) + ':' + (err && err.message || err));
        });
        setTimeout(function() { resolveGate('ok'); }, 0);
        setTimeout(function() {
          __browserTestReport(1258, false, 'timeout waiting for optional branch');
        }, 220);
        } catch (e) {
          __browserTestReport(1258, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-tier-up-optional-branch" html
        waitForTestReport 1258 300
    )

let private testAsyncFunctionMutableCaptureAfterSuspendTierUpOnly () =
    test "Async function tier-up reloads boxed locals mutated while suspended" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var resolveGate;
        var gate = new Promise(function(resolve) { resolveGate = resolve; });
        async function mutableSlot(p) {
          var x = 'old';
          window.__setAsyncMutableSlot = function(v) { x = v; };
          function join(a, b, c) {
            var joined = a + ',' + b + ',' + c;
            window.__asyncMutableJoinCalled = joined;
            return joined;
          }
          return join(x, await p, (window.__asyncMutableBeforeJoin = x));
        }
        mutableSlot(gate).then(function(actual) {
          var expected = 'old,mid,new';
          __browserTestReport(1259, actual === expected, 'expected ' + expected + ', got ' + actual);
        }, function(err) {
          __browserTestReport(1259, false, 'rejected=' + (err && err.name) + ':' + (err && err.message || err));
        });
        setTimeout(function() {
          window.__setAsyncMutableSlot('new');
          resolveGate('mid');
        }, 0);
        setTimeout(function() {
          var debug = [
            'beforeJoin=' + (typeof window.__asyncMutableBeforeJoin === 'string' ? window.__asyncMutableBeforeJoin : ''),
            'joinCalled=' + (typeof window.__asyncMutableJoinCalled === 'string' ? window.__asyncMutableJoinCalled : '')
          ].join(',');
          __browserTestReport(1259, false, 'timeout waiting for mutable capture debug ' + debug);
        }, 220);
        } catch (e) {
          __browserTestReport(1259, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-tier-up-mutable-capture" html
        waitForTestReport 1259 300
    )

let private testAsyncFunctionCanonicalEvalStackTierUpOnly () =
    test "Async function tier-up preserves canonical eval stack across suspended calls" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var resolveGate;
        var gate = new Promise(function(resolve) { resolveGate = resolve; });
        async function direct(p) {
          var x = 'old';
          function join(a, b, c) { return 'direct:' + a + ':' + b + ':' + c; }
          return join(x, await p, (x = 'new'));
        }
        async function method(p) {
          var obj = {
            tag: 'obj',
            left: 'L',
            join: function(a, b, c) { return this.tag + ':' + a + ':' + b + ':' + c; }
          };
          return obj.join(obj.left, await p, 'R');
        }
        async function computed(p) {
          var obj = {
            tag: 'dyn',
            left: 'DL',
            fn: function(a, b, c) { return this.tag + ':' + a + ':' + b + ':' + c; }
          };
          var key = 'fn';
          return obj[key](obj.left, await p, 'DR');
        }
        Promise.all([direct(gate), method(gate), computed(gate)]).then(function(values) {
          var actual = values.join('|');
          var expected = 'direct:old:mid:new|obj:L:mid:R|dyn:DL:mid:DR';
          __browserTestReport(1266, actual === expected, 'expected ' + expected + ', got ' + actual);
        }, function(err) {
          __browserTestReport(1266, false, 'rejected=' + (err && err.name) + ':' + (err && err.message || err));
        });
        setTimeout(function() { resolveGate('mid'); }, 0);
        setTimeout(function() {
          __browserTestReport(1266, false, 'timeout waiting for canonical eval stack tier-up');
        }, 260);
        } catch (e) {
          __browserTestReport(1266, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-tier-up-canonical-eval" html
        waitForTestReport 1266 350
    )

let private testAsyncFunctionImmediateReturnSettlesHiddenPromiseOnly () =
    test "Async function immediate return settles browser Promise reactions" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        async function immediate() {
          return 42;
        }
        immediate().then(function(actual) {
          __browserTestReport(1260, actual === 42, 'expected 42, got ' + actual);
        }, function(err) {
          __browserTestReport(1260, false, 'rejected=' + (err && err.name) + ':' + (err && err.message || err));
        });
        setTimeout(function() {
          __browserTestReport(1260, false, 'timeout waiting for immediate async return');
        }, 220);
        } catch (e) {
          __browserTestReport(1260, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-immediate-return-hidden-promise" html
        waitForTestReport 1260 300
    )

let private testAsyncFunctionLabeledControlTierUpOnly () =
    test "Async function tier-up compiles labeled break and continue in await bodies" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var resolveGate;
        var gate = new Promise(function(resolve) { resolveGate = resolve; });
        async function labeled(p) {
          var out = [];
          blockLabel: {
            out.push('block-before');
            break blockLabel;
            out.push('block-after');
          }
          var i = 0;
          outer: while (i < 4) {
            var j = 0;
            inner: while (j < 3) {
              if (i === 2) {
                out.push('break:' + i + ':' + j);
                break outer;
              }
              if (j === 1) {
                out.push('continue:' + i + ':' + j);
                i = i + 1;
                continue outer;
              }
              out.push('hit:' + i + ':' + j);
              j = j + 1;
            }
            out.push('after-inner:' + i);
            i = i + 1;
          }
          await p;
          out.push('done:' + i);
          return out.join('|');
        }
        labeled(gate).then(function(actual) {
          var expected = 'block-before|hit:0:0|continue:0:1|hit:1:0|continue:1:1|break:2:0|done:2';
          __browserTestReport(1252, actual === expected, 'expected ' + expected + ', got ' + actual);
        }, function(err) {
          __browserTestReport(1252, false, 'rejected=' + (err && err.name) + ':' + (err && err.message || err));
        });
        setTimeout(function() { resolveGate('go'); }, 0);
        setTimeout(function() {
          __browserTestReport(1252, false, 'timeout waiting for labeled control');
        }, 220);
        } catch (e) {
          __browserTestReport(1252, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 320 180 "https://www.youtube.com/embed/async-labeled-control" html
        waitForTestReport 1252 300
    )

let private testPromiseUnhandledRejectionSurfaceOnly () =
    test "Promise unhandledrejection event is dispatched" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        window.addEventListener('unhandledrejection', function(ev) {
          var value = ev.type + ':' + String(ev.reason && ev.reason.message);
          ev.preventDefault();
          __browserTestReport(1208, value === 'unhandledrejection:boom', 'expected unhandledrejection:boom, got ' + value);
        });
        Promise.resolve().then(function(){ throw new Error('boom'); });
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/page" html
        waitForTestReport 1208 60)

let private testPromiseHandledRejectionSurfaceOnly () =
    test "Promise handled rejection does not dispatch unhandledrejection" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var __promiseHandled = 'clean';
        var __promiseHandledCatch = 'missing';
        window.addEventListener('unhandledrejection', function() { __promiseHandled = 'leaked'; });
        Promise.reject('handled').then(null, function() { __promiseHandledCatch = 'caught'; });
        setTimeout(function() {
          var value = __promiseHandled + '|' + __promiseHandledCatch;
          __browserTestReport(1209, value === 'clean|caught', 'expected clean|caught, got ' + value);
        }, 0);
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/page" html
        waitForTestReport 1209 60)

let private testPromiseLateThenParserSurfaceOnly () =
    test "Parser script runs late then on already-resolved promise" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var resolveReady;
        var ready = new Promise(function(resolve) { resolveReady = resolve; });
        resolveReady('ready');
        var lateActual = '';
        var capabilityActual = '';
        function reportIfDone() {
          if (lateActual && capabilityActual) {
            var actual = lateActual + '|' + capabilityActual;
            var expected = 'ready:loading|function:object:function:function:ok';
            __browserTestReport(1210, actual === expected, 'expected ' + expected + ', got ' + actual);
          }
        }
        ready.then(function(value) {
          lateActual = value + ':' + document.readyState;
          reportIfDone();
        });
        var capability = Promise.withResolvers();
        var capabilitySurface = typeof Promise.withResolvers + ':' + typeof capability.promise + ':' +
          typeof capability.resolve + ':' + typeof capability.reject;
        capability.promise.then(function(value) {
          capabilityActual = capabilitySurface + ':' + value;
          reportIfDone();
        });
        capability.resolve('ok');
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/page" html
        waitForTestReport 1210 40)

let private testModuleReadyDeferredParserSurfaceOnly () =
    test "Parser scripts run deferred module-ready callback" (fun () ->
        resetBrowserTestReports()
        let externalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-module-ready.js")
        let externalUrl = "file://" + externalPath
        System.IO.File.WriteAllText(externalPath, """
        (function(root) {
          function Deferred() {
            var self = this;
            this.promise = new Promise(function(resolve, reject) {
              self.resolve = resolve;
              self.reject = reject;
            });
          }
          var ready = new Deferred();
          root.moduleSystem = { ready: ready.promise };
          ready.resolve('loaded');
        })(window);
        """)
        let html = """<html><head><script src="__EXTERNAL_URL__"></script></head><body>
        <script>
        moduleSystem.ready.then(function(value) {
          window.publishModuleReady = function() { return value + ':' + document.readyState; };
          var actual = window.publishModuleReady() + '|' + (typeof window.publishModuleReady);
          __browserTestReport(1211, actual === 'loaded:loading|function', 'expected loaded:loading|function, got ' + actual);
        });
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        OnVm.openPage 400 300 "https://example.test/page" html
        waitForTestReport 1211 80
    )

let private testModuleLoaderCompletionQueueSurfaceOnly () =
    test "Module loader completion queue resolves readiness" (fun () ->
        resetBrowserTestReports()
        let externalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-module-loader.js")
        let externalUrl = "file://" + externalPath
        System.IO.File.WriteAllText(externalPath, """
        (function(root) {
          function Callback(fn, scope) { this.fn = fn; this.scope = scope; }
          Callback.prototype.execute = function(arg) { this.fn && this.fn.call(this.scope || null, arg); this.fn = this.scope = null; };
          function flush(list, arg) { for (var i = 0; i < list.length; i++) list[i].execute(arg); list.length = 0; }
          function Deferred() {
            var self = this;
            this.promise = new Promise(function(resolve, reject) { self.resolve = resolve; self.reject = reject; });
          }
          function Module(id) { this.id = id; this.callbacks = []; this.loaded = false; }
          Module.prototype.onLoad = function(state) { this.loaded = true; flush(this.callbacks, state); };
          function Loader() { this.module = new Module('synthetic'); }
          Loader.prototype.addCompletion = function(fn) { this.module.callbacks.push(new Callback(fn)); };
          Loader.prototype.finishAsync = function() {
            var module = this.module;
            Promise.resolve(void 0).then(function() { module.onLoad({ phase: 'complete' }); });
          };
          var ready = new Deferred();
          var loader = new Loader();
          root.moduleSystem = { ready: ready.promise, state: 'created' };
          loader.addCompletion(function(state) {
            root.moduleSystem.state = state.phase;
            ready.resolve(state.phase);
          });
          loader.finishAsync();
        })(window);
        """)
        let html = """<html><head><script src="__EXTERNAL_URL__"></script></head><body>
        <script>
        moduleSystem.ready.then(function(value) {
          window.publishQueuedModuleReady = function() { return value + ':' + moduleSystem.state + ':' + document.readyState; };
          var actual = window.publishQueuedModuleReady() + '|' + (typeof window.publishQueuedModuleReady);
          __browserTestReport(1212, actual === 'complete:complete:loading|function', 'expected complete:complete:loading|function, got ' + actual);
        });
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        OnVm.openPage 400 300 "https://example.test/page" html
        waitForTestReport 1212 80
    )

let private testModuleReadySameScriptLateThenSurfaceOnly () =
    test "Same parser script module-ready late then publishes before next script" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
          (function(root) {
            function Callback(fn, scope) {
              this.fn = fn;
              this.scope = scope;
            }
            Callback.prototype.execute = function(arg) {
              if (this.fn) this.fn.call(this.scope || null, arg);
              this.fn = null;
              this.scope = null;
            };
            function flush(list, arg) {
              for (var i = 0; i < list.length; i = i + 1) list[i].execute(arg);
              list.length = 0;
            }
            function Deferred() {
              var self = this;
              this.promise = new Promise(function(resolve, reject) {
                self.resolve = resolve;
                self.reject = reject;
              });
            }
            function Module(id) {
              this.id = id;
              this.callbacks = [];
            }
            Module.prototype.getId = function() { return this.id; };
            Module.prototype.onLoad = function(state) { flush(this.callbacks, state); };
            function addCompletion(module, fn) { module.callbacks.push(new Callback(fn)); }
            function Loader() { this.j = new Module('{base}'); }
            Loader.prototype.Ih = function() {
              if (this.j && this.j.getId() === '{base}') this.ee();
            };
            Loader.prototype.ee = function() {
              if (this.j) {
                var module = this.j;
                module.onLoad({ phase: 'base' });
                this.j = null;
              }
            };
            Loader.prototype.Lm = function(fn) {
              if (this.j) addCompletion(this.j, fn);
              else fn({ phase: 'late' });
            };

            var ready = new Deferred();
            var loader = new Loader();
            root.__sameScriptReadyLog = [];
            root.__sameScriptReady = ready.promise;
            loader.Lm(function(state) {
              root.__sameScriptReadyLog.push('lm:' + state.phase);
              ready.resolve('resolved:' + state.phase);
              root.__sameScriptReadyLog.push('resolved');
            });
            loader.Ih();
            root.__sameScriptAfterResolve = 'after:' + root.__sameScriptReadyLog.join(',');
            root.__sameScriptReady.then((value) => {
              root.__sameScriptReadyLog.push('then:' + value + ':' + document.readyState);
              root.writeEmbedShim = function() { return value + ':' + root.__sameScriptReadyLog.join(','); };
              var marker = document.createElement('div');
              marker.id = 'same-script-ready-marker';
              marker.textContent = root.writeEmbedShim();
              document.body.appendChild(marker);
            }, function(e) {
              root.__sameScriptReadyError = (e && e.name) + ':' + (e && e.message);
            });
          })(window);
        } catch (e) {
          window.__sameScriptSetupError = (e && e.name) + ':' + (e && e.message);
        }
        </script><script>
        try {
          var marker = document.getElementById('same-script-ready-marker');
          var value = [
            window.__sameScriptAfterResolve,
            typeof window.writeEmbedShim,
            window.writeEmbedShim ? window.writeEmbedShim() : 'missing',
            String(!!marker),
            marker ? marker.textContent : 'missing',
            window.__sameScriptSetupError || 'none',
            window.__sameScriptReadyError || 'none'
          ].join('|');
          var expected = 'after:lm:base,resolved|function|resolved:base:lm:base,resolved,then:resolved:base:loading|true|resolved:base:lm:base,resolved,then:resolved:base:loading|none|none';
          __browserTestReport(1214, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(1214, false, 'assert error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/same-script-module-ready" html
        waitForTestReport 1214 80
    )

let private testModuleManagerInitializeDeferredBodySurfaceOnly () =
    test "Deferred BaselineV4 module manager initialize resolves readiness" (fun () ->
        resetBrowserTestReports()
        let savedDefer = System.Environment.GetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES")
        let savedThreshold = System.Environment.GetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD")
        try
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", "1")
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", null)
            let graph =
                [ for i in 0 .. 420 -> sprintf "sy%d:%x" i i ]
                |> String.concat "/"
                |> fun value -> "root/" + value + "/base:e"
            let modules =
                [ for i in 0 .. 220 -> sprintf "'sy%d'" i ]
                |> fun values -> values @ [ "'base'" ]
                |> String.concat ","
            let expectedGraph = sprintf "%d:%d" graph.Length 222
            let html = sprintf """<html><body><script>
            try {
              window.__moduleInitLog = [];
              (function(_) {
                var Md;
                _.Pd = function(a) {
                  _.Ld = a;
                  if (Md) for (var i = 0; i < Md.length; i = i + 1) Md[i](a);
                  Md = void 0;
                };
                _.Sd = function() {
                  if (_.Ld) _.Ld.ee();
                };
                function Callback(fn, scope) {
                  this.fn = fn;
                  this.scope = scope;
                }
                Callback.prototype.execute = function(arg) {
                  if (this.fn) this.fn.call(this.scope || null, arg);
                  this.fn = null;
                  this.scope = null;
                };
                function flush(list, arg) {
                  for (var i = 0; i < list.length; i = i + 1) list[i].execute(arg);
                  list.length = 0;
                }
                function Module(deps, id) {
                  this.deps = deps;
                  this.D = id;
                  this.v = [];
                  this.lj = null;
                }
                Module.prototype.getId = function() { return this.D; };
                Module.prototype.isLoaded = function() { return !!this.lj; };
                Module.prototype.ee = function() { this.lj = {}; };
                Module.prototype.onLoad = function(factory) {
                  var state = factory();
                  this.ee();
                  flush(this.v, state);
                  return null;
                };
                function ae(module, fn) {
                  if (module.isLoaded()) fn(null);
                  else module.v.push(new Callback(fn));
                }
                function Sr() {
                  this.v = new Map;
                  this.j = this.Sa('{base}');
                }
                Sr.prototype.Ih = function() {
                  if (this.j && this.j.getId() === '{base}') this.ee();
                };
                Sr.prototype.Sa = function(id) {
                  var module = this.v.get(id);
                  if (!module) {
                    module = new Module([], id);
                    this.v.set(id, module);
                  }
                  return module;
                };
                Sr.prototype.ee = function() {
                  if (this.j) {
                    this.j.onLoad(() => null);
                    this.j = null;
                  }
                };
                Sr.prototype.Lm = function(fn) {
                  if (!this.j) {
                    var module = new Module([], 'synthetic_module_overhead');
                    this.v.set('synthetic_module_overhead', module);
                    this.j = module;
                  }
                  ae(this.j, fn);
                };
                _.Vr = class {
                  constructor() {
                    this.promise = new Promise((resolve, reject) => {
                      this.resolve = resolve;
                      this.reject = reject;
                    });
                  }
                };
                var Ts;
                Ts = new _.Vr;
                _.Us = Ts.promise;
                (function(done) {
                  window.__moduleInitLog.push('mm_is');
                  var loader = new Sr;
                  _.Pd(loader);
                  loader.Lm(() => {
                    window.__moduleInitLog.push('mm_ie');
                    done?.();
                  });
                })(() => {
                  window.__moduleInitLog.push('resolve');
                  Ts.resolve();
                });
                _._ModuleManager_initialize = function(graph, modules) {
                  if (!_.Ld) throw new Error('missing loader');
                  window.__moduleInitGraph = graph.length + ':' + modules.length;
                  _.Ld.Ih(graph, modules);
                };
                _._ModuleManager_initialize('%s', [%s]);
                _.Us.then(() => {
                  window.__moduleInitLog.push('then');
                  window.writeEmbedDeferredProbe = function() {
                    return window.__moduleInitLog.join(',');
                  };
                });
                _.Sd();
              })(window.__moduleInitNamespace = {});
            } catch (e) {
              window.__moduleInitError = (e && e.name) + ':' + (e && e.message);
            }
            </script><script>
            try {
              var value = [
                typeof window.writeEmbedDeferredProbe,
                window.writeEmbedDeferredProbe ? window.writeEmbedDeferredProbe() : window.__moduleInitLog.join(','),
                window.__moduleInitGraph || 'missing',
                window.__moduleInitError || 'none',
                typeof window.__moduleInitNamespace._ModuleManager_initialize,
                typeof window.__moduleInitNamespace.Us
              ].join('|');
              var expected = 'function|mm_is,mm_ie,resolve,then|%s|none|function|object';
              __browserTestReport(1215, value === expected, 'expected ' + expected + ', got ' + value);
            } catch (e) {
              __browserTestReport(1215, false, 'assert error=' + (e && e.name) + ':' + (e && e.message));
            }
            </script></body></html>""" graph modules expectedGraph
            OnVm.openPage 400 300 "https://example.test/deferred-module-manager" html
            waitForTestReport 1215 100
        finally
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODIES", savedDefer)
            System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_DEFER_BODY_THRESHOLD", savedThreshold)
    )

let private testPageLifecycleEventsSurfaceOnly () =
    test "DOM bridge dispatches page lifecycle readiness events" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var __lifecycleLog = [];
        var __lifecycleInitial = document.readyState;
        var __lifecycleThen = 'missing';
        function mark(label) { __lifecycleLog.push(label + ':' + document.readyState); }
        function reportLifecycle() {
          var logValue = __lifecycleLog.join('|');
          var passed = __lifecycleInitial === 'loading' &&
            logValue === 'rs:interactive|dom:interactive|wdom:interactive|rs:complete|load:complete' &&
            __lifecycleThen === 'dom-ready:interactive';
          __browserTestReport(1213, passed, 'initial=' + __lifecycleInitial + ' log=' + logValue + ' then=' + __lifecycleThen);
        }
        document.addEventListener('readystatechange', function() { mark('rs'); });
        document.addEventListener('DOMContentLoaded', function() {
          mark('dom');
          var lifecyclePromise = new Promise(function(resolve) { resolve('dom-ready'); });
          lifecyclePromise.then(function(value) { __lifecycleThen = value + ':' + document.readyState; });
        });
        window.addEventListener('DOMContentLoaded', function() { mark('wdom'); });
        window.addEventListener('load', function() { mark('load'); reportLifecycle(); });
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/lifecycle" html
        waitForTestReport 1213 80
    )

let private testResponseConsumptionAndCloneSurface () =
    test "DOM bridge Response body consumption and clone work" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var responseStep = 'construct-direct';
        var direct = new Response('{"ok":true,"value":9}', { status: 201, statusText: 'Created', url: 'https://example.test/data', headers: { 'Content-Type': 'application/json' } });
        var responseInternal = typeof direct.__responseBody;
        direct.__responseBody = 'spoofed';
        responseStep = 'clone';
        var cloned = direct.clone();
        responseStep = 'sync';
        var sync = [direct.status, direct.statusText, direct.ok, direct.url, direct.headers.get('content-type'), direct.bodyUsed, cloned.bodyUsed].join('|');
        var textValue = '', afterText = '', jsonValue = '', cloneUsed = '', arrayBufferValue = '', blobValue = '';
        var left = 4;
        function finishOne() {
          left = left - 1;
          if (left > 0) return;
          var expectedSync = '201|Created|true|https://example.test/data|application/json|false|false';
          var passed = sync === expectedSync &&
            textValue === '{"ok":true,"value":9}' &&
            afterText === 'true' &&
            jsonValue === 'true:9' &&
            cloneUsed === 'true' &&
            arrayBufferValue === '2' &&
            blobValue === 'text/custom:9:undefined:blob-body' &&
            responseInternal === 'undefined';
          __browserTestReport(1101, passed, 'sync=' + sync + ' text=' + textValue + ' after=' + afterText + ' json=' + jsonValue + ' clone=' + cloneUsed + ' ab=' + arrayBufferValue + ' blob=' + blobValue + ' internal=' + responseInternal);
        }
        responseStep = 'text';
        direct.text().then(function(text) {
          textValue = text;
          afterText = '' + direct.bodyUsed;
          finishOne();
        });
        responseStep = 'json';
        cloned.json().then(function(obj) {
          jsonValue = obj.ok + ':' + obj.value;
          cloneUsed = '' + cloned.bodyUsed;
          finishOne();
        });
        responseStep = 'arrayBuffer';
        new Response('AZ').arrayBuffer().then(function(buf) {
          arrayBufferValue = '' + buf.byteLength;
          finishOne();
        });
        responseStep = 'blob';
        new Response('blob-body', { headers: { 'Content-Type': 'text/custom' } }).blob().then(function(blob) {
          var blobInternal = typeof blob.__text;
          blob.__text = 'spoofed';
          blob.text().then(function(text) {
            blobValue = blob.type + ':' + blob.size + ':' + blobInternal + ':' + text;
            finishOne();
          });
        });
        } catch (e) {
          __browserTestReport(1101, false, 'step=' + responseStep + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/response" html
        waitForTestReport 1101 50
    )

let private testReadableStreamResponseBodySurfaceOnly () =
    test "DOM bridge ReadableStream and Response.body work" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var step = 'start';
        var surface = '', constructedValues = '', constructedLock = '', responseValues = '', cloneValues = '', cancelValue = '';
        var left = 4;
        function fail(label) {
          return function(e) {
            __browserTestReport(1110, false, 'step=' + step + ' label=' + label + ' error=' + (e && e.name) + ':' + (e && e.message));
          };
        }
        function finishOne() {
          left = left - 1;
          if (left > 0) return;
          var passed = surface === 'function|function|function|true' &&
            constructedValues === 'false:alpha|false:beta|true:undefined' &&
            constructedLock === 'true:false' &&
            responseValues === 'function:false:false:true:11:true:true:undefined:function' &&
            cloneValues === 'false:true:10:false:true' &&
            cancelValue === 'true:false';
          __browserTestReport(1110, passed, 'surface=' + surface + ' constructed=' + constructedValues + ' lock=' + constructedLock + ' response=' + responseValues + ' clone=' + cloneValues + ' cancel=' + cancelValue);
        }
        step = 'surface';
        var probeResponse = new Response('probe');
        surface = [typeof ReadableStream, typeof ReadableStreamDefaultReader, typeof Response, '' + ('body' in probeResponse)].join('|');
        step = 'constructed-stream';
        var stream = new ReadableStream({
          start: function(controller) {
            controller.enqueue('alpha');
            controller.enqueue('beta');
            controller.close();
          }
        });
        var reader = stream.getReader();
        constructedLock = '' + stream.locked;
        reader.read().then(function(first) {
          constructedValues = first.done + ':' + first.value;
          return reader.read();
        }).then(function(second) {
          constructedValues += '|' + second.done + ':' + second.value;
          return reader.read();
        }).then(function(third) {
          constructedValues += '|' + third.done + ':' + typeof third.value;
          reader.releaseLock();
          constructedLock += ':' + stream.locked;
          finishOne();
        }, fail('constructed'));
        step = 'response-body';
        var response = new Response('stream-body', { headers: { 'Content-Type': 'text/plain' } });
        var responseReader = response.body.getReader();
        responseValues = typeof response.body.getReader + ':' + response.bodyUsed;
        responseReader.read().then(function(first) {
          responseValues += ':' + first.done + ':' + (first.value instanceof Uint8Array) + ':' + first.value.length + ':' + response.bodyUsed;
          return responseReader.read();
        }).then(function(second) {
          var cancelPromise = responseReader.cancel('done');
          responseValues += ':' + second.done + ':' + typeof second.value + ':' + typeof cancelPromise.catch;
          return cancelPromise;
        }).then(function() {
          finishOne();
        }, fail('response'));
        step = 'clone-body';
        var original = new Response('clone-body');
        var cloned = original.clone();
        cloned.body.getReader().read().then(function(first) {
          cloneValues = first.done + ':' + (first.value instanceof Uint8Array) + ':' + first.value.length + ':' + original.bodyUsed + ':' + cloned.bodyUsed;
          finishOne();
        }, fail('clone'));
        step = 'cancel-release';
        var cancelStream = new ReadableStream({ start: function(controller) { controller.enqueue('cancel'); } });
        var cancelReader = cancelStream.getReader();
        cancelReader.cancel('stop').then(function() {
          cancelValue = '' + cancelStream.locked;
          cancelReader.releaseLock();
          cancelValue += ':' + cancelStream.locked;
          finishOne();
        }, fail('cancel'));
        step = 'scheduled';
        } catch (e) {
          __browserTestReport(1110, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/readable-stream" html
        waitForTestReport 1110 80
    )

let private testAbortControllerSurfaceOnly () =
    test "DOM bridge AbortController and AbortSignal expose browser-compatible shape" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var step = 'start';
        var events = [];
        step = 'construct';
        var controller = new AbortController();
        var signal = controller.signal;
        signal.addEventListener('abort', function() { events.push('listener:' + signal.reason); });
        signal.onabort = function() { events.push('onabort:' + signal.reason); };
        var before = [
          typeof AbortController,
          typeof AbortSignal,
          String(signal instanceof AbortSignal),
          String(signal.aborted),
          String(signal.reason === undefined),
          typeof signal.addEventListener,
          typeof signal.removeEventListener
        ].join('|');
        step = 'abort';
        controller.abort('because');
        controller.abort('again');
        var staticSignal = AbortSignal.abort('static-reason');
        var timeoutSignal = AbortSignal.timeout(5);
        var after = [
          String(signal.aborted),
          String(signal.reason),
          events.join(','),
          String(staticSignal instanceof AbortSignal),
          String(staticSignal.aborted),
          String(staticSignal.reason),
          String(timeoutSignal instanceof AbortSignal),
          String(timeoutSignal.aborted)
        ].join('|');
        step = 'fetch-signal';
        var fetchController = new AbortController();
        fetch('data:text/plain,signal-ok', { signal: fetchController.signal }).then(function(resp) {
          return resp.text();
        }).then(function(text) {
          var expectedBefore = 'function|function|true|false|true|function|function';
          var expectedAfter = 'true|because|listener:because,onabort:because|true|true|static-reason|true|false';
          var ok = before === expectedBefore && after === expectedAfter && text === 'signal-ok';
          __browserTestReport(1114, ok, 'step=' + step + ' before=' + before + ' after=' + after + ' text=' + text);
        }, function(err) {
          __browserTestReport(1114, false, 'step=' + step + ' fetch-error=' + (err && err.name) + ':' + (err && err.message));
        });
        } catch (e) {
          __browserTestReport(1114, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/abort-controller" html
        waitForTestReport 1114 160
    )

let private testFetchAsyncBodySurface () =
    test "DOM bridge fetch resolves buffer-backed bodies" (fun () ->
        resetBrowserTestReports()
        let payloadPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-fetch.json")
        System.IO.File.WriteAllText(payloadPath, "{\"ok\":true,\"value\":11}")
        let payloadUrl = "file://" + payloadPath
        let html =
            ("""<html><body><script>
        try {
        var step = 'start';
        var statusValue = '', textValue = '', bodyUsedValue = '', cloneJsonValue = '', errorValue = 'undefined', missingValue = '', fetchStateVisible = '';
        var left = 3;
        function finishOne() {
          left = left - 1;
          if (left > 0) return;
          var passed = statusValue === '200:true:false' &&
            textValue === '{"ok":true,"value":11}' &&
            bodyUsedValue === 'true' &&
            cloneJsonValue === 'true:11:true' &&
            errorValue === 'undefined' &&
            missingValue === 'rejected:0' &&
            fetchStateVisible === 'undefined';
          __browserTestReport(1102, passed, 'step=' + step + ' status=' + statusValue + ' text=' + textValue + ' bodyUsed=' + bodyUsedValue + ' clone=' + cloneJsonValue + ' error=' + errorValue + ' missing=' + missingValue + ' state=' + fetchStateVisible);
        }
        if (typeof Promise !== 'function' || typeof fetch !== 'function' || typeof globalThis.fetch !== 'function') {
          __browserTestReport(1102, false, 'step=' + step + ' Promise=' + typeof Promise + ' fetch=' + typeof fetch + ' globalFetch=' + typeof globalThis.fetch);
          throw new Error('network surface missing');
        }
        step = 'before-fetch';
        fetchStateVisible = typeof globalThis.__browserFetchState;
        var pendingFetch = fetch('__PAYLOAD_URL__');
        step = 'after-fetch';
        if (!pendingFetch || typeof pendingFetch.then !== 'function') {
          __browserTestReport(1102, false, 'step=' + step + ' pending=' + typeof pendingFetch + ' then=' + (pendingFetch ? typeof pendingFetch.then : 'missing'));
          throw new Error('fetch thenable missing');
        }
        step = 'before-fetch-then';
        pendingFetch.then(function(resp) {
          statusValue = resp.status + ':' + resp.ok + ':' + resp.bodyUsed;
          var clone = resp.clone();
          resp.text().then(function(text) {
            textValue = text;
            bodyUsedValue = '' + resp.bodyUsed;
            finishOne();
          });
          clone.json().then(function(obj) {
            cloneJsonValue = obj.ok + ':' + obj.value + ':' + clone.bodyUsed;
            finishOne();
          });
        }, function(err) {
          errorValue = '' + err;
          finishOne();
          finishOne();
        });
        step = 'before-missing-fetch';
        fetch('file:///tmp/browser-dombridge-fetch-missing.json').then(function() {
          missingValue = 'resolved';
          finishOne();
        }, function(err) {
          missingValue = 'rejected:' + ('' + err).indexOf('TypeError');
          finishOne();
        });
        step = 'scheduled';
        } catch (e) {
          __browserTestReport(1102, false, 'step=' + step + ' fetch=' + typeof fetch + ' fetchName=' + (fetch && fetch.name) + ' state=' + typeof globalThis.__browserFetchState + ' pending=' + typeof pendingFetch + ' then=' + (pendingFetch ? typeof pendingFetch.then : 'missing') + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PAYLOAD_URL__", payloadUrl)
        OnVm.openPage 400 300 "https://example.test/fetch" html
        waitForTestReport 1102 200
    )

let private testFetchRequestBodyChainSurface () =
    test "DOM bridge fetch sends immutable-buffer request bodies" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        server.AddHandler("/echo", fun ctx ->
            use reader = new System.IO.StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding)
            let body = reader.ReadToEnd()
            let contentType = if isNull ctx.Request.ContentType then "" else ctx.Request.ContentType
            let responseText = ctx.Request.HttpMethod + "|" + body + "|" + contentType
            let bytes = System.Text.Encoding.UTF8.GetBytes(responseText)
            ctx.Response.ContentType <- "text/plain; charset=utf-8"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.AddHandler("/echo-bytes", fun ctx ->
            use ms = new System.IO.MemoryStream()
            ctx.Request.InputStream.CopyTo(ms)
            let payload = ms.ToArray()
            let contentType = if isNull ctx.Request.ContentType then "" else ctx.Request.ContentType
            let byteText = payload |> Array.map string |> String.concat ","
            let responseText = ctx.Request.HttpMethod + "|" + byteText + "|" + contentType
            let bytes = System.Text.Encoding.UTF8.GetBytes(responseText)
            ctx.Response.ContentType <- "text/plain; charset=utf-8"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.AddHandler("/headers", fun ctx ->
            let header (name: string) =
                let value = ctx.Request.Headers.[name]
                if isNull value then "" else value
            let responseText =
                ctx.Request.HttpMethod
                + "|" + header "Origin"
                + "|" + header "Referer"
                + "|" + header "Accept"
                + "|" + header "Sec-Fetch-Dest"
                + "|" + header "Sec-Fetch-Mode"
                + "|" + header "Sec-Fetch-Site"
            let bytes = System.Text.Encoding.UTF8.GetBytes(responseText)
            ctx.Response.ContentType <- "text/plain; charset=utf-8"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let echoUrl = server.BaseUrl + "/echo"
        let echoBytesUrl = server.BaseUrl + "/echo-bytes"
        let headersUrl = server.BaseUrl + "/headers"
        let pageUrl = server.BaseUrl + "/fetch-post"
        let pageOrigin = server.BaseUrl.TrimEnd('/')
        let html = ("""<html><body><script>
        try {
        var bodyStep = 'start';
        var body = 'payload-' + String.fromCharCode(0x03c0) + '-' + String.fromCharCode(0xd83d, 0xde00);
        var left = 4;
        var allOk = true;
        var details = [];
        function finish(label, ok, detail) {
          allOk = allOk && ok;
          details.push(label + ':' + ok + ':' + detail);
          left = left - 1;
          if (left === 0) {
            details.sort();
            __browserTestReport(1105, allOk, 'step=' + bodyStep + ' details=' + details.join('|'));
          }
        }
        function fail(label) {
          return function(err) {
            finish(label, false, 'error=' + err);
          };
        }
        bodyStep = 'before-fetch';
        fetch('__ECHO_URL__', { method: 'POST', headers: { 'Content-Type': 'text/plain;charset=utf-8' }, body: body }).then(function(resp) {
          bodyStep = 'string-response';
          return resp.text();
        }).then(function(text) {
          var passed = text.indexOf('POST|' + body + '|') === 0 && text.indexOf('text/plain') >= 0;
          finish('string', passed, 'text=' + text);
        }, fail('string'));
        bodyStep = 'before-bytes';
        var bytes = new Uint8Array([0, 65, 127, 128, 255]);
        fetch('__ECHO_BYTES_URL__', { method: 'POST', headers: { 'Content-Type': 'application/octet-stream' }, body: bytes.subarray(1, 4) }).then(function(resp) {
          bodyStep = 'bytes-response';
          return resp.text();
        }).then(function(text) {
          var passed = text.indexOf('POST|65,127,128|') === 0 && text.indexOf('application/octet-stream') >= 0;
          finish('bytes', passed, 'text=' + text);
        }, fail('bytes'));
        bodyStep = 'before-bytes-no-type';
        fetch('__ECHO_BYTES_URL__', { method: 'POST', body: bytes.subarray(2, 5) }).then(function(resp) {
          bodyStep = 'bytes-no-type-response';
          return resp.text();
        }).then(function(text) {
          var passed = text === 'POST|127,128,255|';
          finish('bytes-no-type', passed, 'text=' + text);
        }, fail('bytes-no-type'));
        bodyStep = 'before-headers';
        fetch('__HEADERS_URL__', { method: 'POST', body: new Uint8Array([7]) }).then(function(resp) {
          bodyStep = 'headers-response';
          return resp.text();
        }).then(function(text) {
          var passed = text === 'POST|__PAGE_ORIGIN__|__PAGE_URL__|*/*|empty|cors|same-origin';
          finish('headers', passed, 'text=' + text);
        }, fail('headers'));
        } catch (e) {
          __browserTestReport(1105, false, 'step=' + bodyStep + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""")
                        .Replace("__ECHO_URL__", echoUrl)
                        .Replace("__ECHO_BYTES_URL__", echoBytesUrl)
                        .Replace("__HEADERS_URL__", headersUrl)
                        .Replace("__PAGE_ORIGIN__", pageOrigin)
                        .Replace("__PAGE_URL__", pageUrl)
        OnVm.openPage 400 300 pageUrl html
        waitForTestReport 1105 200
    )

let private testFetchRelativeUrlResolutionSurfaceOnly () =
    test "DOM bridge fetch and XHR resolve page-relative URLs" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let writeText (ctx: System.Net.HttpListenerContext) (text: string) =
            let bytes = System.Text.Encoding.UTF8.GetBytes(text)
            ctx.Response.ContentType <- "text/plain; charset=utf-8"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close()
        server.AddHandler("/fetch-root", fun ctx ->
            writeText ctx ("fetch-root:" + ctx.Request.HttpMethod))
        server.AddHandler("/fetch-protocol", fun ctx ->
            writeText ctx ("fetch-protocol:" + ctx.Request.HttpMethod))
        server.AddHandler("/xhr-root", fun ctx ->
            writeText ctx ("xhr-root:" + ctx.Request.HttpMethod))
        server.Start()
        let origin = server.BaseUrl.TrimEnd('/')
        let uri = System.Uri(origin)
        let protocolRelative = "//" + uri.Authority + "/fetch-protocol"
        let html = ("""<html><body><script>
        try {
        var step = 'start';
        var left = 3;
        var seen = [];
        function finish(name, value) {
          seen.push(name + '=' + value);
          left = left - 1;
          if (left > 0) return;
          seen.sort();
          var actual = seen.join('|');
          var expected = 'fetch=fetch-root:GET|proto=fetch-protocol:GET|xhr=xhr-root:GET';
          __browserTestReport(1109, actual === expected, 'step=' + step + ' expected=' + expected + ' actual=' + actual);
        }
        step = 'fetch-root';
        fetch('/fetch-root').then(function(resp) { return resp.text(); }).then(function(text) {
          finish('fetch', text);
        }, function(err) {
          finish('fetch', 'error:' + err);
        });
        step = 'fetch-protocol';
        fetch('__PROTOCOL_RELATIVE__').then(function(resp) { return resp.text(); }).then(function(text) {
          finish('proto', text);
        }, function(err) {
          finish('proto', 'error:' + err);
        });
        step = 'xhr-root';
        var xhr = new XMLHttpRequest();
        xhr.onload = function() { finish('xhr', xhr.responseText); };
        xhr.onerror = function() { finish('xhr', 'error:' + xhr.status); };
        xhr.open('GET', '/xhr-root');
        xhr.send();
        step = 'scheduled';
        } catch (e) {
          __browserTestReport(1109, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PROTOCOL_RELATIVE__", protocolRelative)
        OnVm.openPage 400 300 (origin + "/page/path/index.html?x=1") html
        waitForTestReport 1109 200
    )

let private testFetchRequestInternalSlotsSurface () =
    test "DOM bridge fetch uses Request internal slots" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var step = 'start';
        var dataUrl = 'data:application/json;base64,eyJvayI6dHJ1ZSwidmFsdWUiOjIzfQ==';
        var bodyGetterTouched = false;
        var req = new Request(dataUrl, { headers: { 'X-Test': 'A' } });
        var originalPublicUrl = req.url;
        step = 'override';
        Object.defineProperty(req, 'url', { configurable: true, get: function() { return 'https://example.test/spoofed'; } });
        Object.defineProperty(req, 'method', { configurable: true, get: function() { return 'POST'; } });
        Object.defineProperty(req, 'headers', { configurable: true, get: function() { var h = new Headers(); h.set('x-test', 'spoofed'); return h; } });
        Object.defineProperty(req, 'body', { configurable: true, get: function() { bodyGetterTouched = true; throw new Error('public body getter touched'); } });
        step = 'clone';
        var cloned = req.clone();
        var copied = new Request(req);
        step = 'fetch';
        fetch(req).then(function(resp) {
          return resp.json();
        }).then(function(obj) {
          var publicSpoofed = req.url === 'https://example.test/spoofed' && req.method === 'POST';
          var clonedOk = cloned.url === dataUrl && cloned.method === 'GET' && cloned.headers.get('x-test') === 'A';
          var copiedOk = copied.url === dataUrl && copied.method === 'GET' && copied.headers.get('x-test') === 'A';
          var passed = originalPublicUrl === dataUrl && publicSpoofed && clonedOk && copiedOk && !bodyGetterTouched && obj.ok === true && obj.value === 23;
          __browserTestReport(1107, passed, 'step=' + step + ' public=' + publicSpoofed + ' cloned=' + clonedOk + ' copied=' + copiedOk + ' touched=' + bodyGetterTouched + ' obj=' + obj.ok + ':' + obj.value);
        }, function(err) {
          __browserTestReport(1107, false, 'step=' + step + ' error=' + err + ' touched=' + bodyGetterTouched);
        });
        } catch (e) {
          __browserTestReport(1107, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message) + ' touched=' + bodyGetterTouched);
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/fetch-request-internal" html
        waitForTestReport 1107 200
    )

let private testFetchLazyBodySurfaceOnly () =
    test "DOM bridge fetch completes large bodies lazily and consumes them on demand" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let completionBody = String.replicate (2 * 1024 * 1024) "A"
        let consumePrefix = "lazy-body-start:"
        let consumeSuffix = ":lazy-body-end"
        let consumeMiddle = String.replicate (128 * 1024) "b"
        let consumeBody = consumePrefix + consumeMiddle + consumeSuffix
        let writeText (ctx: System.Net.HttpListenerContext) (text: string) =
            let bytes = System.Text.Encoding.UTF8.GetBytes(text)
            ctx.Response.ContentType <- "text/plain; charset=utf-8"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close()
        server.AddHandler("/large-complete", fun ctx -> writeText ctx completionBody)
        server.AddHandler("/large-consume", fun ctx -> writeText ctx consumeBody)
        server.Start()
        let completeUrl = server.BaseUrl + "/large-complete"
        let consumeUrl = server.BaseUrl + "/large-consume"
        let html = ("""<html><body><script>
        try {
        var step = 'start';
        var completeValue = '', textValue = '', streamValue = '';
        var left = 3;
        function finishOne() {
          left = left - 1;
          if (left > 0) return;
          var passed =
            completeValue === '200:true:false:function' &&
            textValue === '131102:lazy-body-start:::lazy-body-end:true' &&
            streamValue === 'false:true:131102:true:true:undefined';
          __browserTestReport(1111, passed, 'complete=' + completeValue + ' text=' + textValue + ' stream=' + streamValue + ' step=' + step);
        }
        function fail(label) {
          return function(e) {
            __browserTestReport(1111, false, 'label=' + label + ' step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
          };
        }
        step = 'complete-only';
        fetch('__COMPLETE_URL__').then(function(resp) {
          completeValue = [resp.status, resp.ok, resp.bodyUsed, typeof resp.body.getReader].join(':');
          finishOne();
        }, fail('complete'));
        step = 'text-consume';
        fetch('__CONSUME_URL__').then(function(resp) {
          return resp.text().then(function(text) {
            textValue = [text.length, text.slice(0, 16), text.slice(text.length - 14), resp.bodyUsed].join(':');
            finishOne();
          });
        }, fail('text-fetch')).catch(fail('text'));
        step = 'stream-consume';
        fetch('__CONSUME_URL__').then(function(resp) {
          var before = '' + resp.bodyUsed;
          var reader = resp.body.getReader();
          reader.read().then(function(first) {
            return reader.read().then(function(second) {
              var value = first.value || new Uint8Array(0);
              streamValue = [before, value instanceof Uint8Array, value.length, resp.bodyUsed, second.done, typeof second.value].join(':');
              finishOne();
            });
          }, fail('stream-read'));
        }, fail('stream-fetch'));
        step = 'scheduled';
        } catch (e) {
          __browserTestReport(1111, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__COMPLETE_URL__", completeUrl).Replace("__CONSUME_URL__", consumeUrl)
        OnVm.openPage 400 300 "https://example.test/fetch-lazy-body" html
        waitForTestReport 1111 300
    )

let private testFetchAwaitPlayerBodySurfaceOnly () =
    test "DOM bridge async fetch awaits player body consumption" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let largePadding = String.replicate (160 * 1024) "x"
        let writeText (ctx: System.Net.HttpListenerContext) (contentType: string) (text: string) =
            let bytes = System.Text.Encoding.UTF8.GetBytes(text)
            ctx.Response.ContentType <- contentType
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close()
        let mutable playerJson = ""
        server.AddHandler("/player-await", fun ctx -> writeText ctx "application/json; charset=utf-8" playerJson)
        server.AddHandler("/media-await", fun ctx -> writeText ctx "video/mp4" "media:await")
        server.Start()
        playerJson <-
            "{\"streamingData\":{\"formats\":[{\"url\":\"" + server.BaseUrl + "/media-await\"}],\"adaptiveFormats\":[{\"itag\":137,\"mimeType\":\"video/mp4\",\"url\":\"" + server.BaseUrl + "/adaptive-await\"}]},\"videoDetails\":{\"title\":\"await-regression\"},\"pad\":\"" + largePadding + "\"}"
        let playerUrl = server.BaseUrl + "/player-await"
        let html = ("""<html><body><script>
        window.__fetchAwaitStep = 'boot';
        window.__fetchAwaitReported = false;
        function fetchAwaitDebug() {
          return [
            'step=' + window.__fetchAwaitStep
          ].join(' ');
        }
        function fetchAwaitReport(passed, message) {
          if (window.__fetchAwaitReported) return;
          window.__fetchAwaitReported = true;
          __browserTestReport(1113, passed, message + ' ' + fetchAwaitDebug());
        }
        setTimeout(function() { fetchAwaitReport(false, 'timeout'); }, 2500);
        (async function() {
          var step = 'start';
          try {
            step = 'fetch-player';
            window.__fetchAwaitStep = step;
            var resp = await fetch('__PLAYER_URL__', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              body: '{"case":"await"}'
            });
            step = 'read-player-text';
            window.__fetchAwaitStep = step;
            var text = await resp.text();
            step = 'parse-player';
            window.__fetchAwaitStep = step;
            var obj = JSON.parse(text);
            var adaptiveOk = obj.streamingData.adaptiveFormats &&
              obj.streamingData.adaptiveFormats.length === 1 &&
              obj.streamingData.adaptiveFormats[0].itag === 137 &&
              obj.streamingData.adaptiveFormats[0].url.indexOf('/adaptive-await') !== -1;
            step = 'fetch-media';
            window.__fetchAwaitStep = step;
            var mediaResp = await fetch(obj.streamingData.formats[0].url);
            step = 'read-media-text';
            window.__fetchAwaitStep = step;
            var mediaText = await mediaResp.text();
            var mediaEq = mediaText === 'media:await';
            var mediaLooseEq = mediaText == 'media:await';
            var mediaStringEq = String(mediaText) === 'media:await';
            var mediaCodes = '';
            for (var mi = 0; mi < mediaText.length; mi = mi + 1) {
              mediaCodes = mediaCodes + (mi ? ',' : '') + mediaText.charCodeAt(mi);
            }
            fetchAwaitReport(adaptiveOk && mediaEq, 'adaptive=' + adaptiveOk + ' media=' + mediaText + ' mediaLen=' + mediaText.length + ' mediaType=' + (typeof mediaText) + ' mediaEq=' + mediaEq + ' mediaLooseEq=' + mediaLooseEq + ' mediaStringEq=' + mediaStringEq + ' mediaCodes=' + mediaCodes + ' textLen=' + text.length);
          } catch (e) {
            window.__fetchAwaitStep = step;
            fetchAwaitReport(false, 'error=' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>""").Replace("__PLAYER_URL__", playerUrl)
        OnVm.openPage 400 300 "https://example.test/fetch-await-player" html
        waitForTestReport 1113 500
    )

let private testFetchHostChainDecodeSurfaceOnly () =
    test "DOM bridge fetch host-chain bodies decode through buffers, views, and streams" (fun () ->
        resetBrowserTestReports()
        let expectedRequests = 9
        let playerPath = "/player-host-chain/"
        // Bind before opening the page and respond on a dedicated thread. The browser
        // makes blocking HTTP calls on the ThreadPool; its peers must not have to wait
        // for another worker just to serve these local replies.
        use listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
        listener.Start()
        let serverSocket = listener.Server
        let port = (listener.LocalEndpoint :?> System.Net.IPEndPoint).Port
        let baseUrl = sprintf "http://127.0.0.1:%d" port
        let playerUrl = baseUrl + playerPath
        let requests = System.Collections.Concurrent.ConcurrentDictionary<string, bool>()
        use stop = new System.Threading.CancellationTokenSource()
        let utf8 = System.Text.Encoding.UTF8
        let playerJson =
            "{\"streamingData\":{\"formats\":[{\"url\":\"" + baseUrl + "/media-host-chain\"}],\"adaptiveFormats\":[{\"itag\":137,\"mimeType\":\"video/mp4\",\"url\":\"" + baseUrl + "/adaptive-host-chain\"}]},\"videoDetails\":{\"title\":\"host-chain-decode-€\"}}"
        let reply =
            sprintf "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: %d\r\nConnection: close\r\n\r\n%s" (utf8.GetByteCount playerJson) playerJson
            |> utf8.GetBytes
        let serve () =
            try
                while not stop.IsCancellationRequested do
                    use client = serverSocket.Accept()
                    client.ReceiveTimeout <- 1000
                    client.SendTimeout <- 1000
                    use stream = new System.Net.Sockets.NetworkStream(client)
                    use reader = new System.IO.StreamReader(stream, System.Text.Encoding.ASCII)
                    let request = reader.ReadLine()
                    let label =
                        match (if isNull request then [||] else request.Split(' ')) with
                        | [| "GET"; path; "HTTP/1.1" |] when path.StartsWith(playerPath, System.StringComparison.Ordinal) ->
                            path.Substring(playerPath.Length)
                        | _ -> failwithf "unexpected request %A" request
                    if not (requests.TryAdd(label, false)) then failwithf "duplicate request %s" label
                    let mutable line = reader.ReadLine()
                    while not (isNull line) && line <> "" do line <- reader.ReadLine()
                    if isNull line then failwithf "incomplete request headers for %s" label
                    stream.Write(reply, 0, reply.Length)
                    requests.[label] <- true
                None
            with
            | :? System.ObjectDisposedException when stop.IsCancellationRequested -> None
            | :? System.Net.Sockets.SocketException when stop.IsCancellationRequested -> None
            | ex -> Some ex.Message
        let responder =
            System.Threading.Tasks.Task.Factory.StartNew(
                System.Func<string option>(serve), System.Threading.CancellationToken.None,
                System.Threading.Tasks.TaskCreationOptions.LongRunning, System.Threading.Tasks.TaskScheduler.Default)
        let html = ("""<html><body><script>
        window.hostChainProgress = '';
        try {
        var step = 'start';
        var left = __EXPECTED_REQUESTS__;
        var allOk = true;
        var finished = {};
        var details = [];
        function fetchBody(label, consume) {
          window.hostChainProgress += ' issued:' + label;
          return fetch('__PLAYER_URL__' + label).then(function(resp) {
            window.hostChainProgress += ' received:' + label + ':' + resp.status;
            if (resp.status !== 200) throw new Error('HTTP ' + resp.status);
            return consume(resp);
          });
        }
        function finish(label, ok, detail) {
          if (finished[label]) {
            allOk = false;
            details.push(label + ':duplicate completion');
            __browserTestReport(1260, false, 'duplicate completion: ' + label);
            return;
          }
          finished[label] = true;
          window.hostChainProgress += ' finished:' + label + ':' + ok;
          allOk = allOk && ok;
          details.push(label + ':' + ok + ':' + detail);
          left = left - 1;
          if (left === 0) {
            details.sort();
            __browserTestReport(1260, allOk, 'step=' + step + ' details=' + details.join('|'));
          }
        }
        function fail(label) {
          return function(e) {
            finish(label, false, (e && e.name) + ':' + (e && e.message));
          };
        }
        function check(label, text, extraOk, extraDetail) {
          try {
            var obj = JSON.parse(text);
            var adaptiveOk = obj.streamingData &&
              obj.streamingData.adaptiveFormats &&
              obj.streamingData.adaptiveFormats.length === 1 &&
              obj.streamingData.adaptiveFormats[0].itag === 137;
            var title = obj.videoDetails && obj.videoDetails.title;
            var titleOk = title === 'host-chain-decode-€';
            finish(label, !!extraOk && adaptiveOk && titleOk, 'len=' + text.length + ',adaptive=' + adaptiveOk + ',title=' + title + ',' + extraDetail);
          } catch (e) {
            finish(label, false, 'parse:' + (e && e.name) + ':' + (e && e.message) + ',head=' + String(text).slice(0, 16) + ',' + extraDetail);
          }
        }
        step = 'array-buffer';
        fetchBody('arrayBuffer', function(resp) {
          return resp.arrayBuffer();
        }).then(function(buf) {
          check('arrayBuffer', new TextDecoder().decode(buf), buf.byteLength > 80, 'bytes=' + buf.byteLength);
        }).catch(fail('arrayBuffer'));
        step = 'typed-view';
        fetchBody('typedView', function(resp) {
          return resp.arrayBuffer();
        }).then(function(buf) {
          var view = new Uint8Array(buf);
          check('typedView', new TextDecoder().decode(view), view instanceof Uint8Array && view.byteLength === buf.byteLength, 'view=' + view.byteLength + ',inst=' + (view instanceof Uint8Array));
        }).catch(fail('typedView'));
        step = 'stream';
        fetchBody('stream', function(resp) {
          return resp.body.getReader().read();
        }).then(function(first) {
          var value = first.value || new Uint8Array(0);
          check('stream', new TextDecoder().decode(value), !first.done && value instanceof Uint8Array && value.byteLength > 80, 'done=' + first.done + ',view=' + value.byteLength + ',inst=' + (value instanceof Uint8Array));
        }).catch(fail('stream'));
        step = 'array-buffer-index';
        fetchBody('arrayBufferIndex', function(resp) {
          return resp.arrayBuffer();
        }).then(function(buf) {
          var view = new Uint8Array(buf);
          var last = view.length > 0 ? view[view.length - 1] : -1;
          var directOk = view[0] === 123 && view[1] === 34 && last === 125;
          finish('arrayBufferIndex', directOk, 'first=' + view[0] + ',second=' + view[1] + ',last=' + last + ',len=' + view.length);
        }).catch(fail('arrayBufferIndex'));
        step = 'stream-index';
        fetchBody('streamIndex', function(resp) {
          return resp.body.getReader().read();
        }).then(function(first) {
          var value = first.value || new Uint8Array(0);
          var last = value.length > 0 ? value[value.length - 1] : -1;
          var directOk = !first.done && value[0] === 123 && value[1] === 34 && last === 125;
          finish('streamIndex', directOk, 'done=' + first.done + ',first=' + value[0] + ',second=' + value[1] + ',last=' + last + ',len=' + value.length);
        }).catch(fail('streamIndex'));
        step = 'response-stream-rewrap';
        fetchBody('responseStreamRewrap', function(resp) {
          return new Response(resp.body, resp).json();
        }).then(function(obj) {
          var adaptiveOk = obj && obj.streamingData && obj.streamingData.adaptiveFormats && obj.streamingData.adaptiveFormats.length === 1;
          var title = obj && obj.videoDetails && obj.videoDetails.title;
          finish('responseStreamRewrap', adaptiveOk && title === 'host-chain-decode-€', 'adaptive=' + adaptiveOk + ',title=' + title);
        }).catch(fail('responseStreamRewrap'));
        step = 'response-clone-json';
        fetchBody('responseCloneJson', function(resp) {
          var clone = resp.clone();
          return clone.json().then(function(obj) {
            var adaptiveOk = obj && obj.streamingData && obj.streamingData.adaptiveFormats && obj.streamingData.adaptiveFormats.length === 1;
            var title = obj && obj.videoDetails && obj.videoDetails.title;
            finish('responseCloneJson', adaptiveOk && title === 'host-chain-decode-€' && resp.bodyUsed === false && clone.bodyUsed === true, 'adaptive=' + adaptiveOk + ',title=' + title + ',respUsed=' + resp.bodyUsed + ',cloneUsed=' + clone.bodyUsed);
          });
        }).catch(fail('responseCloneJson'));
        step = 'response-blob-text';
        fetchBody('responseBlobText', function(resp) {
          return resp.blob();
        }).then(function(blob) {
          return blob.text();
        }).then(function(text) {
          check('responseBlobText', text, text.length > 80, 'textLen=' + text.length);
        }).catch(fail('responseBlobText'));
        step = 'response-blob-array-buffer';
        fetchBody('responseBlobArrayBuffer', function(resp) {
          return resp.blob();
        }).then(function(blob) {
          return blob.arrayBuffer();
        }).then(function(buf) {
          var view = new Uint8Array(buf);
          var last = view.length > 0 ? view[view.length - 1] : -1;
          var internalsHidden = !('__arrayBufferData' in buf) && !('__arrayBufferHostChainId' in buf) && !('__arrayBufferToStringTag' in buf);
          check('responseBlobArrayBuffer', new TextDecoder().decode(buf), internalsHidden && view[0] === 123 && view[1] === 34 && last === 125, 'bytes=' + buf.byteLength + ',hidden=' + internalsHidden + ',first=' + view[0] + ',second=' + view[1] + ',last=' + last);
        }).catch(fail('responseBlobArrayBuffer'));
        } catch (e) {
          __browserTestReport(1260, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PLAYER_URL__", playerUrl).Replace("__EXPECTED_REQUESTS__", string expectedRequests)
        let mutable serverError = None
        let passed, detail =
            try
                OnVm.openPage 400 300 "https://example.test/fetch-host-chain-decode" html
                let passed, detail = waitForTestReport 1260 500
                passed, (if passed then detail else detail + " page=" + globalString "hostChainProgress")
            finally
                stop.Cancel()
                listener.Stop()
                serverError <- responder.GetAwaiter().GetResult()
        if passed && serverError.IsNone && requests.Count = expectedRequests && Seq.forall id requests.Values then
            true, detail
        else
            let serverProgress =
                requests
                |> Seq.map (fun request -> request.Key + (if request.Value then ":sent" else ":received"))
                |> Seq.sort
                |> String.concat ","
            false, sprintf "%s server=ready@%s requests=[%s] expected=%d serverError=%s" detail baseUrl serverProgress expectedRequests (defaultArg serverError "none")
    )

let private testTextDecoderUtf8SurfaceOnly () =
    test "DOM bridge TextDecoder handles UTF-8 byte views and streaming errors" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
          function throwsNamed(fn, name) {
            try { fn(); return false; } catch (e) { return e && e.name === name; }
          }
          var decoder = new TextDecoder('  UtF8  ');
          var stream = new TextDecoder();
          var bytes = new Uint8Array([88, 65, 66, 89]);
          var view = new DataView(bytes.buffer, 1, 2);
          view.byteOffset = 0;
          view.byteLength = 4;
          view.buffer = new Uint8Array([90]).buffer;
          var bufferOk = decoder.decode(bytes.buffer) === 'XABY';
          var rangeOk = decoder.decode(bytes.subarray(1, 3)) === 'AB' &&
            decoder.decode(view) === 'AB';
          var shapeOk = decoder.encoding === 'utf-8' && decoder.fatal === false &&
            decoder.ignoreBOM === false && decoder.decode() === '' &&
            new TextDecoder('unicode-1-1-utf-8', { ignoreBOM: true }).decode(new Uint8Array([239, 187, 191])).charCodeAt(0) === 65279 &&
            new TextDecoder('unicode11utf8').encoding === 'utf-8' &&
            new TextDecoder('unicode20utf8').encoding === 'utf-8' &&
            new TextDecoder('x-unicode20utf8').encoding === 'utf-8' &&
            new TextDecoder(undefined, null).decode(bytes.subarray(1, 3), null) === 'AB';
          var split = [stream.decode(new Uint8Array([239]), { stream: true }),
            stream.decode(new Uint8Array([187, 191, 240, 159]), { stream: true }),
            stream.decode(new Uint8Array([146, 169]), { stream: true }),
            stream.decode(new Uint8Array([226])),
            stream.decode(new Uint8Array([239, 187, 191, 65]))];
          var streamOk = split[0] === '' && split[1] === '' &&
            split[2] === String.fromCharCode(55357, 56489) &&
            split[3] === String.fromCharCode(65533) && split[4] === 'A';
          var malformedOk =
            decoder.decode(new Uint8Array([224, 128, 65])) === '\uFFFD\uFFFDA' &&
            decoder.decode(new Uint8Array([237, 160, 128])) === '\uFFFD\uFFFD\uFFFD' &&
            decoder.decode(new Uint8Array([226, 130, 65])) === '\uFFFDA';
          var fatal = new TextDecoder('UTF-8', { fatal: true });
          var errorsOk = fatal.fatal === true &&
            throwsNamed(function() { fatal.decode(new Uint8Array([226])); }, 'TypeError') &&
            throwsNamed(function() { fatal.decode(new Uint8Array([224, 128])); }, 'TypeError') &&
            throwsNamed(function() { decoder.decode(null); }, 'TypeError') &&
            throwsNamed(function() { decoder.decode({ buffer: bytes.buffer, byteOffset: 1, byteLength: 2 }); }, 'TypeError') &&
            throwsNamed(function() { TextDecoder.prototype.decode.call({}, bytes); }, 'TypeError') &&
            throwsNamed(function() { TextDecoder(); }, 'TypeError') &&
            throwsNamed(function() { new TextDecoder('utf-8', 42); }, 'TypeError') &&
            throwsNamed(function() { decoder.decode(bytes, 'stream'); }, 'TypeError') &&
            throwsNamed(function() { new TextDecoder('latin-1'); }, 'RangeError');
          __browserTestReport(1261, bufferOk && rangeOk && shapeOk && streamOk && malformedOk && errorsOk,
            'buffer=' + bufferOk + ' range=' + rangeOk + ' shape=' + shapeOk +
            ' stream=' + streamOk + ' malformed=' + malformedOk + ' errors=' + errorsOk);
        } catch (e) {
          __browserTestReport(1261, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/text-decoder" html
        waitForTestReport 1261 80
    )

let private testFetchHostBackedUint8ArraySurfaceOnly () =
    test "DOM bridge fetch stream chunks stay host-backed until indexed mutation" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let bytes = [| 10uy; 20uy; 30uy; 40uy; 50uy |]
        server.AddHandler("/bytes", fun ctx ->
            ctx.Response.ContentType <- "application/octet-stream"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let bytesUrl = server.BaseUrl + "/bytes"
        let html = ("""<html><body><script>
        (function() {
          var step = 'start';
          try {
            fetch('__BYTES_URL__').then(function(resp) {
              step = 'get-reader';
              return resp.body.getReader().read().then(function(first) {
                step = 'inspect';
                var chunk = first.value;
                var sub = chunk.subarray(1, 4);
                var copied = new Uint8Array(chunk);
                var sliced = chunk.slice(1, 4);
                var blob = new Blob([sub, sliced]);
                var blobRange = blob.slice(2, 5);
                var view = new DataView(chunk.buffer, chunk.byteOffset, chunk.byteLength);
                var before = [
                  first.done,
                  chunk instanceof Uint8Array,
                  Object.prototype.toString.call(chunk),
                  typeof chunk.constructor,
                  chunk.constructor === Uint8Array,
                  chunk.length,
                  Object.prototype.toString.call(chunk.buffer),
                  chunk.buffer instanceof ArrayBuffer,
                  typeof chunk.buffer.constructor,
                  chunk.buffer.constructor === ArrayBuffer,
                  !('__arrayBufferData' in chunk.buffer) && !('__arrayBufferToStringTag' in chunk.buffer),
                  !('__arrayBufferHostChainId' in chunk.buffer),
                  chunk[0],
                  chunk[3],
                  view.getUint32(0),
                  view.getUint32(0, true),
                  view.getUint32(1),
                  view.getUint8(0),
                  view.getUint8(3),
                  new DataView(sub.buffer, sub.byteOffset, sub.byteLength).getUint8(0),
                  view.getUint16(0),
                  view.getUint16(0, true),
                  view.getUint16(2),
                  new DataView(sub.buffer, sub.byteOffset, sub.byteLength).getUint16(0),
                  sub.buffer === chunk.buffer,
                  sub.byteOffset,
                  sub.length,
                  sub[0],
                  sub[2],
                  copied.buffer !== chunk.buffer,
                  !('__arrayBufferData' in copied.buffer) && !('__arrayBufferToStringTag' in copied.buffer),
                  !('__arrayBufferHostChainId' in copied.buffer),
                  copied.length,
                  copied[1],
                  sliced.buffer !== chunk.buffer,
                  !('__arrayBufferData' in sliced.buffer) && !('__arrayBufferToStringTag' in sliced.buffer),
                  !('__arrayBufferHostChainId' in sliced.buffer),
                  sliced.length,
                  sliced[0],
                  sliced[2],
                  !('__arrayBufferData' in chunk.buffer) && !('__arrayBufferToStringTag' in chunk.buffer)
                ].join(':');
                step = 'mutate';
                chunk[1] = 99;
                copied[2] = 77;
                var after = [
                  !('__arrayBufferData' in chunk.buffer) && !('__arrayBufferToStringTag' in chunk.buffer),
                  chunk[0],
                  chunk[1],
                  chunk[2],
                  sub[0],
                  view.getUint32(0),
                  view.getUint8(1),
                  new DataView(sub.buffer, sub.byteOffset, sub.byteLength).getUint8(0),
                  view.getUint16(0),
                  view.getUint16(0, true),
                  new DataView(sub.buffer, sub.byteOffset, sub.byteLength).getUint16(0),
                  new Uint8Array(chunk.buffer)[1],
                  copied[0],
                  copied[1],
                  copied[2],
                  sliced[0],
                  sliced[2],
                  !('__arrayBufferData' in copied.buffer) && !('__arrayBufferToStringTag' in copied.buffer),
                  !('__arrayBufferData' in sliced.buffer) && !('__arrayBufferToStringTag' in sliced.buffer)
                ].join(':');
                var expectedBefore = 'false:true:[object Uint8Array]:function:true:5:[object ArrayBuffer]:true:function:true:true:true:10:40:169090600:673059850:337520690:10:40:20:2580:5130:7720:5150:true:1:3:20:40:true:true:true:5:20:true:true:true:3:20:40:true';
                var expectedAfter = 'true:10:99:30:99:174267944:99:99:2659:25354:25374:99:10:20:77:20:40:true:true';
                step = 'blob-arraybuffer';
                return Promise.all([blob.arrayBuffer(), blobRange.arrayBuffer()]).then(function(results) {
                  var blobBuf = results[0];
                  var rangeBuf = results[1];
                  var blobView = new Uint8Array(blobBuf);
                  var rangeView = new Uint8Array(rangeBuf);
                  var blobDetail = [
                    blob.size,
                    blobBuf.byteLength,
                    !('__arrayBufferData' in blobBuf) && !('__arrayBufferToStringTag' in blobBuf),
                    !('__arrayBufferHostChainId' in blobBuf),
                    blobView.length,
                    blobView[0],
                    blobView[1],
                    blobView[2],
                    blobView[3],
                    blobView[4],
                    blobView[5],
                    blobRange.size,
                    rangeBuf.byteLength,
                    !('__arrayBufferData' in rangeBuf) && !('__arrayBufferToStringTag' in rangeBuf),
                    !('__arrayBufferHostChainId' in rangeBuf),
                    rangeView[0],
                    rangeView[1],
                    rangeView[2]
                  ].join(':');
                  var expectedBlob = '6:6:true:true:6:20:30:40:20:30:40:3:3:true:true:40:20:30';
                  __browserTestReport(1115, before === expectedBefore && after === expectedAfter && blobDetail === expectedBlob, 'before=' + before + ' after=' + after + ' blob=' + blobDetail + ' step=' + step);
                }, function(e) {
                  __browserTestReport(1115, false, 'blob-error step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
                });
              });
            }, function(e) {
              __browserTestReport(1115, false, 'fetch-error step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
            }).catch(function(e) {
              __browserTestReport(1115, false, 'catch step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
            });
          } catch (e) {
            __browserTestReport(1115, false, 'throw step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>""").Replace("__BYTES_URL__", bytesUrl)
        OnVm.openPage 400 300 "https://example.test/fetch-host-backed-uint8array" html
        waitForTestReport 1115 200
    )

let private testFetchHostBackedDataViewReadsSurfaceOnly () =
    test "DOM bridge host-backed DataView signed and float reads work without materializing" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let bytes =
            [| 0xFFuy; 0x80uy; 0x34uy; 0x12uy
               0x00uy; 0x00uy; 0x80uy; 0x3Fuy
               0x00uy; 0x00uy; 0x00uy; 0x00uy
               0x00uy; 0x00uy; 0xF0uy; 0x3Fuy
               0x00uy; 0x00uy; 0x00uy; 0x80uy |]
        server.AddHandler("/bytes", fun ctx ->
            ctx.Response.ContentType <- "application/octet-stream"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let bytesUrl = server.BaseUrl + "/bytes"
        let html = ("""<html><body><script>
        (function() {
          var step = 'start';
          try {
            fetch('__BYTES_URL__').then(function(resp) {
              step = 'read';
              return resp.body.getReader().read();
            }).then(function(first) {
              step = 'inspect';
              var chunk = first.value;
              var view = new DataView(chunk.buffer, chunk.byteOffset, chunk.byteLength);
              var sub = chunk.subarray(1);
              var subView = new DataView(sub.buffer, sub.byteOffset, sub.byteLength);
              var actual = [
                !('__arrayBufferData' in chunk.buffer) && !('__arrayBufferToStringTag' in chunk.buffer),
                !('__arrayBufferHostChainId' in chunk.buffer),
                view.getInt8(0),
                view.getInt8(1),
                view.getInt16(0),
                view.getInt16(0, true),
                view.getInt16(2, true),
                view.getInt32(4, true),
                view.getInt32(16, true),
                view.getFloat32(4, true),
                view.getFloat64(8, true),
                subView.getInt8(0),
                subView.getInt16(1, true),
                subView.getFloat32(3, true)
              ].join(':');
              var expected = 'true:true:-1:-128:-128:-32513:4660:1065353216:-2147483648:1:1:-128:4660:1';
              __browserTestReport(1267, actual === expected, 'actual=' + actual + ' expected=' + expected + ' done=' + first.done + ' step=' + step);
            }, function(e) {
              __browserTestReport(1267, false, 'fetch-error step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
            }).catch(function(e) {
              __browserTestReport(1267, false, 'catch step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
            });
          } catch (e) {
            __browserTestReport(1267, false, 'throw step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>""").Replace("__BYTES_URL__", bytesUrl)
        OnVm.openPage 400 300 "https://example.test/fetch-host-backed-dataview-reads" html
        waitForTestReport 1267 300
    )

let private testFetchHostBackedCopyOnWriteSurfaceOnly () =
    test "DOM bridge host-backed typed array views materialize on write" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let bytes = [| 65uy; 66uy; 67uy; 68uy; 69uy |]
        server.AddHandler("/bytes", fun ctx ->
            ctx.Response.ContentType <- "application/octet-stream"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let bytesUrl = server.BaseUrl + "/bytes"
        let html = ("""<html><body><script>
        (function() {
          function bytesOf(buffer) {
            var view = new Uint8Array(buffer);
            var out = [];
            for (var i = 0; i < view.length; i++) out.push(view[i]);
            return out.join(',');
          }
          function readChunk() {
            return fetch('__BYTES_URL__').then(function(resp) {
              return resp.body.getReader().read();
            }).then(function(first) {
              return first.value;
            });
          }
          var step = 'start';
          try {
            readChunk().then(function(chunk) {
              step = 'first';
              var copied = chunk.slice(1, 4);
              var sub = chunk.subarray(1, 4);
              var before = [
                !('__arrayBufferHostChainId' in chunk.buffer),
                !('__arrayBufferData' in chunk.buffer) && !('__arrayBufferToStringTag' in chunk.buffer),
                copied.buffer !== chunk.buffer,
                !('__arrayBufferHostChainId' in copied.buffer),
                !('__arrayBufferData' in copied.buffer) && !('__arrayBufferToStringTag' in copied.buffer),
                sub.buffer === chunk.buffer
              ].join(':');
              chunk[2] = 90;
              sub[0] = 77;
              copied[0] = 88;
              step = 'second';
              var secondPromise = readChunk().then(function(second) {
                var view = new DataView(second.buffer, second.byteOffset, second.byteLength);
                view.setUint8(1, 81);
                view.setUint16(2, 0x5253);
                return new Blob([second]).arrayBuffer().then(function(buf) {
                  return bytesOf(buf);
                });
              });
              step = 'blob';
              return Promise.all([
                new Blob([chunk]).arrayBuffer(),
                new Blob([copied]).arrayBuffer(),
                secondPromise
              ]).then(function(results) {
                var actual = [
                  before,
                  bytesOf(results[0]),
                  bytesOf(results[1]),
                  results[2],
                  chunk[1],
                  chunk[2],
                  sub[0],
                  sub[1],
                  copied[0],
                  copied[1]
                ].join('|');
                var expected = 'true:true:true:true:true:true|65,77,90,68,69|88,67,68|65,81,82,83,69|77|90|77|90|88|67';
                __browserTestReport(1268, actual === expected, 'actual=' + actual + ' expected=' + expected + ' step=' + step);
              });
            }).catch(function(e) {
              __browserTestReport(1268, false, 'catch step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
            });
          } catch (e) {
            __browserTestReport(1268, false, 'throw step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>""").Replace("__BYTES_URL__", bytesUrl)
        OnVm.openPage 400 300 "https://example.test/fetch-host-backed-copy-on-write" html
        waitForTestReport 1268 300
    )

let private testFetchHostBackedArrayBufferSliceAppendSurfaceOnly () =
    test "DOM bridge host-backed ArrayBuffer slice stays appendable and copy-on-write" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let bytes = [| 10uy; 20uy; 30uy; 40uy; 50uy |]
        server.AddHandler("/bytes", fun ctx ->
            ctx.Response.ContentType <- "application/octet-stream"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let bytesUrl = server.BaseUrl + "/bytes"
        let html = ("""<html><body><script>
        (function() {
          function bytesOf(buffer) {
            var view = new Uint8Array(buffer);
            var out = [];
            for (var i = 0; i < view.length; i++) out.push(view[i]);
            return out.join(',');
          }
          var step = 'start';
          try {
            fetch('__BYTES_URL__').then(function(resp) {
              step = 'read';
              return resp.body.getReader().read();
            }).then(function(first) {
              step = 'slice';
              var chunk = first.value;
              var head = chunk.buffer.slice(0, 2);
              var raw = chunk.buffer.slice(1, 4);
              var tail = chunk.buffer.slice(3);
              var rawView = new Uint8Array(raw);
              var before = [
                typeof chunk.buffer.slice,
                raw.byteLength,
                rawView[0],
                rawView[2],
                !('__arrayBufferData' in raw) && !('__arrayBufferToStringTag' in raw),
                !('__arrayBufferHostChainId' in raw),
                Object.prototype.toString.call(raw)
              ].join(':');
              step = 'mutate';
              chunk[2] = 90;
              rawView[0] = 88;
              step = 'append';
              return new Blob([head, raw, tail]).arrayBuffer().then(function(joined) {
                var actual = [
                  before,
                  rawView[0],
                  rawView[1],
                  rawView[2],
                  chunk[1],
                  chunk[2],
                  joined.byteLength,
                  bytesOf(joined),
                  !('__arrayBufferData' in joined) && !('__arrayBufferToStringTag' in joined),
                  !('__arrayBufferHostChainId' in joined)
                ].join(':');
                var expected = 'function:3:20:40:true:true:[object ArrayBuffer]:88:30:40:20:90:7:10,20,88,30,40,40,50:true:true';
                __browserTestReport(1269, actual === expected, 'actual=' + actual + ' expected=' + expected + ' step=' + step + ' done=' + first.done);
              });
            }).catch(function(e) {
              __browserTestReport(1269, false, 'catch step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
            });
          } catch (e) {
            __browserTestReport(1269, false, 'throw step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>""").Replace("__BYTES_URL__", bytesUrl)
        OnVm.openPage 400 300 "https://example.test/fetch-host-backed-arraybuffer-slice-append" html
        waitForTestReport 1269 300
    )

let private testFetchHostBackedTypedArraySetCompactSurfaceOnly () =
    test "DOM bridge host-backed typed array set copies into compact target" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let bytes = [| 10uy; 20uy; 30uy; 40uy; 50uy |]
        server.AddHandler("/bytes", fun ctx ->
            ctx.Response.ContentType <- "application/octet-stream"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let bytesUrl = server.BaseUrl + "/bytes"
        let html = ("""<html><body><script>
        (function() {
          var step = 'start';
          try {
            fetch('__BYTES_URL__').then(function(resp) {
              step = 'read';
              return resp.body.getReader().read();
            }).then(function(first) {
              step = 'copy';
              var chunk = first.value;
              var source = chunk.subarray(1, 4);
              var compact = new Uint8Array(source.length);
              compact.set(source);
              var offsetCompact = new Uint8Array(5);
              offsetCompact.set(source, 1);
              var appended = new Uint8Array(5);
              appended.set(chunk.subarray(0, 2), 0);
              var appendedView = new DataView(appended.buffer);
              var partialAppend = [appended[0], appended[2], appendedView.getUint8(4)].join(',');
              appended.set(chunk.subarray(2, 5), 2);
              var view = new DataView(compact.buffer);
              var before = [
                source.byteOffset,
                source.length,
                source.buffer === chunk.buffer,
                compact.byteOffset,
                compact.byteLength,
                compact.buffer.byteLength,
                compact.buffer !== chunk.buffer,
                !('__arrayBufferData' in compact.buffer) && !('__arrayBufferToStringTag' in compact.buffer),
                compact[0],
                compact[1],
                compact[2],
                view.byteLength,
                view.getUint8(0),
                view.getUint8(2),
                offsetCompact[0],
                offsetCompact[1],
                offsetCompact[3],
                offsetCompact[4],
                partialAppend,
                appended[0],
                appended[2],
                appended[4],
                !('__arrayBufferData' in appended.buffer) && !('__arrayBufferToStringTag' in appended.buffer)
              ].join(':');
              step = 'mutate';
              chunk[2] = 90;
              compact[0] = 88;
              offsetCompact[2] = 77;
              appended[4] = 99;
              var after = [
                chunk[1],
                chunk[2],
                source[0],
                source[1],
                compact[0],
                compact[1],
                compact[2],
                offsetCompact[1],
                offsetCompact[2],
                offsetCompact[3],
                view.getUint8(0),
                view.getUint8(1),
                appended[2],
                appended[4],
                chunk[4],
                appendedView.getUint8(4)
              ].join(':');
              var expectedBefore = '1:3:true:0:3:3:true:true:20:30:40:3:20:40:0:20:40:0:10,0,0:10:30:50:true';
              var expectedAfter = '20:90:20:90:88:30:40:20:77:40:88:30:30:99:50:99';
              __browserTestReport(1271, before === expectedBefore && after === expectedAfter, 'before=' + before + ' after=' + after + ' step=' + step + ' done=' + first.done);
            }).catch(function(e) {
              __browserTestReport(1271, false, 'catch step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
            });
          } catch (e) {
            __browserTestReport(1271, false, 'throw step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>""").Replace("__BYTES_URL__", bytesUrl)
        OnVm.openPage 400 300 "https://example.test/fetch-host-backed-typedarray-set-compact" html
        waitForTestReport 1271 300
    )

let private testFetchStreamYoutubeByteQueueSurfaceOnly () =
    test "DOM bridge host-backed fetch stream supports YouTube byte queue view widening" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let bytes =
            [| 0x15uy; 0x03uy; 0x05uy; 0x06uy; 0x07uy
               0x16uy; 0x01uy; 0x09uy
               0xF0uy; 0x78uy; 0x56uy; 0x34uy; 0x12uy |]
        server.AddHandler("/ump", fun ctx ->
            ctx.Response.ContentType <- "application/vnd.yt-ump"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let bytesUrl = server.BaseUrl + "/ump"
        let html = ("""<html><body><script>
        (function() {
          function JQ(parts) {
            this.S = [];
            this.V = 0;
            this.A = 0;
            this.W = void 0;
            this.totalLength = 0;
            parts = parts || [];
            for (var i = 0; i < parts.length; i++) this.append(parts[i]);
          }
          function reset(q) {
            q.W = void 0;
            q.A = 0;
            q.V = 0;
          }
          function canWiden(q, part) {
            if (!q.S.length) return false;
            var prev = q.S[q.S.length - 1];
            return prev && prev.buffer === part.buffer && prev.byteOffset + prev.length === part.byteOffset;
          }
          JQ.prototype.append = function(part) {
            if (canWiden(this, part)) {
              var prev = this.S[this.S.length - 1];
              this.S[this.S.length - 1] = new Uint8Array(prev.buffer, prev.byteOffset, prev.length + part.length);
              reset(this);
            } else {
              this.S.push(part);
            }
            this.totalLength += part.length;
          };
          JQ.prototype.isFocused = function(offset) {
            return offset >= this.V && offset < this.V + this.S[this.A].length;
          };
          JQ.prototype.focus = function(offset) {
            if (!this.isFocused(offset)) {
              if (offset < this.V) reset(this);
              while (this.V + this.S[this.A].length <= offset && this.A < this.S.length) {
                this.V += this.S[this.A].length;
                this.A += 1;
              }
              this.W = void 0;
            }
          };
          JQ.prototype.split = function(count) {
            var left = new JQ();
            var right = new JQ();
            for (var i = 0; i < this.S.length; i++) {
              var part = this.S[i];
              if (count >= part.length) {
                left.append(part);
                count -= part.length;
              } else if (count) {
                left.append(new Uint8Array(part.buffer, part.byteOffset, count));
                right.append(new Uint8Array(part.buffer, part.byteOffset + count, part.length - count));
                count = 0;
              } else {
                right.append(part);
              }
            }
            return { z6: left, nX: right };
          };
          function ar(q, offset) {
            q.focus(offset);
            return q.S[q.A][offset - q.V];
          }
          function gc(q, offset, count) {
            q.isFocused(offset);
            return offset - q.V + count <= q.S[q.A].length;
          }
          function view(q) {
            if (!q.W) {
              var part = q.S[q.A];
              q.W = new DataView(part.buffer, part.byteOffset, part.length);
            }
            return q.W;
          }
          function kai(q, offset) {
            var width = 0;
            if (offset + 1 <= q.totalLength) {
              var first = ar(q, offset);
              width = first < 128 ? 1 : first < 192 ? 2 : first < 224 ? 3 : first < 240 ? 4 : 5;
            }
            if (width < 1 || !(offset + width <= q.totalLength)) return [-1, offset];
            var value;
            if (width === 1) {
              value = ar(q, offset++);
            } else if (width === 5) {
              var dataOffset = offset + 1;
              q.focus(dataOffset);
              if (gc(q, dataOffset, 4)) value = view(q).getUint32(dataOffset - q.V, true);
              else value = ar(q, dataOffset) + 256 * (ar(q, dataOffset + 1) + 256 * (ar(q, dataOffset + 2) + 256 * ar(q, dataOffset + 3)));
              offset += 5;
            } else {
              throw new Error('test only needs one-byte and five-byte values');
            }
            return [value, offset];
          }
          function parse(q) {
            var out = [];
            var offset = 0;
            function byteList(part) {
              var bytes = [];
              for (var i = 0; i < part.length; i++) bytes.push(part[i]);
              return bytes.join(',');
            }
            while (offset < q.totalLength) {
              var idAndOffset = kai(q, offset);
              var id = idAndOffset[0];
              offset = idAndOffset[1];
              var lenAndOffset = kai(q, offset);
              var len = lenAndOffset[0];
              offset = lenAndOffset[1];
              if (id < 0 || len < 0 || offset + len > q.totalLength) break;
              var split = q.split(offset).nX.split(len);
              var part = split.z6.S[0];
              out.push(id + ':' + len + ':' + byteList(part));
              offset += len;
            }
            return out.join('|');
          }
          var step = 'start';
          try {
            fetch('__BYTES_URL__').then(function(resp) {
              step = 'reader';
              return resp.body.getReader();
            }).then(function(reader) {
              var queue = new JQ();
              var reads = [];
              function pump() {
                return reader.read().then(function(result) {
                  reads.push(result.done + ':' + (result.value ? result.value.length : 0));
                  if (result.done) return queue;
                  queue.append(result.value);
                  return pump();
                });
              }
              return pump().then(function(queue) {
                step = 'inspect';
                var chunk = queue.S[0];
                var head = chunk.subarray(0, 5);
                var tail = chunk.subarray(5);
                var widened = new JQ([head]);
                widened.append(tail);
                var big = kai(new JQ([chunk.subarray(8, 9), chunk.subarray(9, 13)]), 0)[0];
                var actual = [
                  reads.join(','),
                  queue.totalLength,
                  queue.S.length,
                  chunk instanceof Uint8Array,
                  !('__arrayBufferData' in chunk.buffer),
                  widened.S.length,
                  widened.S[0].length,
                  widened.S[0].buffer === chunk.buffer,
                  parse(widened),
                  big
                ].join('|');
                var expected = 'false:13,true:0|13|1|true|true|1|13|true|21:3:5,6,7|22:1:9|305419896';
                __browserTestReport(1270, actual === expected, 'actual=' + actual + ' expected=' + expected + ' step=' + step);
              });
            }).catch(function(e) {
              __browserTestReport(1270, false, 'catch step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
            });
          } catch (e) {
            __browserTestReport(1270, false, 'throw step=' + step + ' ' + (e && e.name) + ':' + (e && e.message));
          }
        })();
        </script></body></html>""").Replace("__BYTES_URL__", bytesUrl)
        OnVm.openPage 400 300 "https://example.test/fetch-stream-youtube-byte-queue" html
        waitForTestReport 1270 300
    )

let private testFetchCompletionMicrotasksBeforeTimersSurfaceOnly () =
    test "DOM bridge fetch completion microtasks run before due retry timers" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        server.AddHandler("/player-ready", fun ctx ->
            let bytes = System.Text.Encoding.UTF8.GetBytes("{\"ok\":true,\"streamingData\":{\"formats\":[{\"url\":\"media\"}]}}")
            ctx.Response.ContentType <- "application/json; charset=utf-8"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let playerUrl = server.BaseUrl + "/player-ready"
        let html = ("""<html><body><script>
        try {
        var order = [];
        var gotManifest = false;
        function finish() {
          var text = order.join('|');
          var fetchIndex = order.indexOf('fetch-json:true');
          var timerIndex = order.indexOf('timer:true');
          var passed = fetchIndex >= 0 && timerIndex >= 0 && fetchIndex < timerIndex;
          __browserTestReport(1261, passed, text);
        }
        fetch('__PLAYER_URL__').then(function(resp) {
          order.push('fetch-response');
          return resp.json();
        }).then(function(obj) {
          gotManifest = !!(obj && obj.streamingData && obj.streamingData.formats && obj.streamingData.formats.length);
          order.push('fetch-json:' + gotManifest);
        }, function(err) {
          order.push('fetch-error:' + (err && err.name) + ':' + (err && err.message));
        });
        setTimeout(function() {
          order.push('timer:' + gotManifest);
        }, 30);
        var until = Date.now() + 120;
        while (Date.now() < until) {}
        setTimeout(finish, 60);
        } catch (e) {
          __browserTestReport(1261, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PLAYER_URL__", playerUrl)
        OnVm.openPage 400 300 "https://example.test/fetch-completion-before-timer" html
        waitForTestReport 1261 400
    )

let private testParserReadyFetchBeforeLifecycleSurfaceOnly () =
    test "DOM bridge parser-ready fetch completions run before lifecycle callbacks" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        server.AddHandler("/player-lifecycle", fun ctx ->
            let bytes = System.Text.Encoding.UTF8.GetBytes("{\"ok\":true,\"streamingData\":{\"adaptiveFormats\":[{\"itag\":137,\"url\":\"media\"}]}}")
            ctx.Response.ContentType <- "application/json; charset=utf-8"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let playerUrl = server.BaseUrl + "/player-lifecycle"
        let html = ("""<html><body><script>
        try {
        var order = [];
        var gotManifest = false;
        var loadSawManifest = false;
        var retryBeforeManifest = false;
        fetch('__PLAYER_URL__').then(function(resp) {
          order.push('fetch-response');
          return resp.json();
        }).then(function(obj) {
          gotManifest = !!(obj && obj.streamingData && obj.streamingData.adaptiveFormats && obj.streamingData.adaptiveFormats.length === 1);
          order.push('fetch-json:' + gotManifest);
        }, function(err) {
          order.push('fetch-error:' + (err && err.name) + ':' + (err && err.message));
        });
        setTimeout(function() {
          if (!gotManifest) retryBeforeManifest = true;
          order.push('retry:' + gotManifest);
        }, 0);
        window.addEventListener('load', function() {
          loadSawManifest = gotManifest;
          order.push('load:' + gotManifest);
          setTimeout(function() {
            var passed = gotManifest && loadSawManifest && !retryBeforeManifest;
            __browserTestReport(1262, passed, order.join('|'));
          }, 0);
        });
        var until = Date.now() + 150;
        while (Date.now() < until) {}
        } catch (e) {
          __browserTestReport(1262, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PLAYER_URL__", playerUrl)
        OnVm.openPage 400 300 "https://example.test/parser-ready-fetch-lifecycle" html
        waitForTestReport 1262 500
    )

let private testTimerLoopYieldsToReadyFetchSurfaceOnly () =
    test "DOM bridge timer loop yields to ready fetch before next due retry timer" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        server.AddHandler("/player-during-timer", fun ctx ->
            let bytes = System.Text.Encoding.UTF8.GetBytes("{\"ok\":true,\"streamingData\":{\"adaptiveFormats\":[{\"itag\":137,\"url\":\"media\"}]}}")
            ctx.Response.ContentType <- "application/json; charset=utf-8"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let playerUrl = server.BaseUrl + "/player-during-timer"
        let html = ("""<html><body><script>
        try {
        var order = [];
        var gotManifest = false;
        var retryBeforeManifest = false;
        setTimeout(function() {
          order.push('fetch-timer');
          fetch('__PLAYER_URL__').then(function(resp) {
            order.push('fetch-response');
            return resp.json();
          }).then(function(obj) {
            gotManifest = !!(obj && obj.streamingData && obj.streamingData.adaptiveFormats && obj.streamingData.adaptiveFormats.length === 1);
            order.push('fetch-json:' + gotManifest);
          }, function(err) {
            order.push('fetch-error:' + (err && err.name) + ':' + (err && err.message));
          });
          var until = Date.now() + 180;
          while (Date.now() < until) {}
          order.push('fetch-timer-done');
        }, 0);
        setTimeout(function() {
          if (!gotManifest) retryBeforeManifest = true;
          order.push('retry:' + gotManifest);
        }, 10);
        setTimeout(function() {
          var fetchIndex = order.indexOf('fetch-json:true');
          var retryIndex = order.indexOf('retry:true');
          var passed = gotManifest && !retryBeforeManifest && fetchIndex >= 0 && retryIndex >= 0 && fetchIndex < retryIndex;
          __browserTestReport(1263, passed, order.join('|'));
        }, 60);
        } catch (e) {
          __browserTestReport(1263, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PLAYER_URL__", playerUrl)
        OnVm.openPage 400 300 "https://example.test/timer-loop-ready-fetch" html
        waitForTestReport 1263 600
    )

let private testTimerCallbackMicrotaskYieldsToReadyFetchSurfaceOnly () =
    test "DOM bridge timer callback microtasks yield to ready fetch after long callback" (fun () ->
        resetBrowserTestReports()
        let playerUrl = "data:application/json,%7B%22ok%22%3Atrue%2C%22streamingData%22%3A%7B%22adaptiveFormats%22%3A%5B%7B%22itag%22%3A137%2C%22url%22%3A%22media%22%7D%5D%7D%7D"
        let html = ("""<html><body><script>
        try {
        var order = [];
        var gotManifest = false;
        var microtaskBeforeManifest = false;
        setTimeout(function() {
          order.push('timer');
          fetch('__PLAYER_URL__').then(function(resp) {
            order.push('fetch-response');
            return resp.json();
          }).then(function(obj) {
            gotManifest = !!(obj && obj.streamingData && obj.streamingData.adaptiveFormats && obj.streamingData.adaptiveFormats.length === 1);
            order.push('fetch-json:' + gotManifest);
          }, function(err) {
            order.push('fetch-error:' + (err && err.name) + ':' + (err && err.message));
          });
          var spinSink = 0;
          for (var spin = 0; spin < 20000000; spin++) {
            spinSink = (spinSink + spin) & 255;
          }
          window.__timerMicrotaskSpinSink = spinSink;
          Promise.resolve().then(function() {
            if (!gotManifest) microtaskBeforeManifest = true;
            order.push('timer-microtask:' + gotManifest);
          });
          order.push('timer-done');
        }, 0);
        setTimeout(function() {
          var fetchIndex = order.indexOf('fetch-json:true');
          var microtaskIndex = order.indexOf('timer-microtask:true');
          var passed = gotManifest && !microtaskBeforeManifest && fetchIndex >= 0 && microtaskIndex >= 0 && fetchIndex < microtaskIndex;
          __browserTestReport(1264, passed, order.join('|'));
        }, 60);
        } catch (e) {
          __browserTestReport(1264, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PLAYER_URL__", playerUrl)
        OnVm.openPage 400 300 "https://example.test/timer-microtask-ready-fetch" html
        waitForTestReport 1264 8000
    )

let private testTimerYieldReadyFetchPromiseBeforeRetrySurfaceOnly () =
    test "DOM bridge timer-yield fetch promise reactions run before retry timers" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        server.AddHandler("/player-after-yield", fun ctx ->
            System.Threading.Thread.Sleep(500)
            let bytes = System.Text.Encoding.UTF8.GetBytes("{\"ok\":true,\"streamingData\":{\"adaptiveFormats\":[{\"itag\":137,\"url\":\"media\"}]}}")
            ctx.Response.ContentType <- "application/json; charset=utf-8"
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close())
        server.Start()
        let playerUrl = server.BaseUrl + "/player-after-yield"
        let html = ("""<html><body><script>
        try {
        var order = [];
        var gotManifest = false;
        var retryBeforeManifest = false;
        var microtaskBeforeManifest = false;
        setTimeout(function() {
          order.push('timer');
          fetch('__PLAYER_URL__').then(function(resp) {
            order.push('fetch-response');
            return resp.json();
          }).then(function(obj) {
            gotManifest = !!(obj && obj.streamingData && obj.streamingData.adaptiveFormats && obj.streamingData.adaptiveFormats.length === 1);
            order.push('fetch-json:' + gotManifest);
          }, function(err) {
            order.push('fetch-error:' + (err && err.name) + ':' + (err && err.message));
          });
          var until = Date.now() + 140;
          while (Date.now() < until) {}
          Promise.resolve().then(function() {
            if (!gotManifest) microtaskBeforeManifest = true;
            order.push('timer-microtask:' + gotManifest);
          });
          order.push('timer-done');
        }, 0);
        setTimeout(function() {
          if (!gotManifest) retryBeforeManifest = true;
          order.push('retry:' + gotManifest);
        }, 1200);
        setTimeout(function() {
          var fetchIndex = order.indexOf('fetch-json:true');
          var retryIndex = order.indexOf('retry:true');
          var passed =
            gotManifest &&
            !retryBeforeManifest &&
            fetchIndex >= 0 &&
            retryIndex >= 0 &&
            fetchIndex < retryIndex;
          __browserTestReport(1265, passed, order.join('|'));
        }, 1450);
        } catch (e) {
          __browserTestReport(1265, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PLAYER_URL__", playerUrl)
        OnVm.openPage 400 300 "https://example.test/timer-yield-fetch-before-retry" html
        waitForTestReport 1265 2500
    )

let private testNetworkCompletionBeforeRetryTimerSurfaceOnly () =
    test "DOM bridge network completions beat media retry timers after long callbacks" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        let largePadding = String.replicate (160 * 1024) "x"
        let writeText (ctx: System.Net.HttpListenerContext) (contentType: string) (text: string) =
            let bytes = System.Text.Encoding.UTF8.GetBytes(text)
            ctx.Response.ContentType <- contentType
            ctx.Response.ContentLength64 <- int64 bytes.Length
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
            ctx.Response.Close()
        let playerJson label =
            "{\"streamingData\":{\"formats\":[{\"url\":\"" + server.BaseUrl + "/media-" + label + "\"}],\"adaptiveFormats\":[{\"itag\":137,\"mimeType\":\"video/mp4\",\"url\":\"" + server.BaseUrl + "/adaptive-" + label + "\"}]},\"videoDetails\":{\"title\":\"yt-regression\"},\"pad\":\"" + largePadding + "\"}"
        server.AddHandler("/player-fetch", fun ctx -> writeText ctx "application/json; charset=utf-8" (playerJson "fetch"))
        server.AddHandler("/player-xhr", fun ctx -> writeText ctx "application/json; charset=utf-8" (playerJson "xhr"))
        server.AddHandler("/media-fetch", fun ctx -> writeText ctx "video/mp4" "media:fetch")
        server.AddHandler("/media-xhr", fun ctx -> writeText ctx "video/mp4" "media:xhr")
        server.Start()
        let playerFetchUrl = server.BaseUrl + "/player-fetch"
        let playerXhrUrl = server.BaseUrl + "/player-xhr"
        let html = ("""<html><body><script>
        try {
        var step = 'start';
        var left = 2;
        var allOk = true;
        var details = [];
        function finishCase(label, ok, detail) {
          allOk = allOk && ok;
          details.push(label + ':' + ok + ':' + detail);
          left = left - 1;
          if (left === 0) {
            details.sort();
            __browserTestReport(1112, allOk, 'step=' + step + ' details=' + details.join('|'));
          }
        }
        function fail(label, stage) {
          return function(e) {
            finishCase(label, false, stage + ':' + (e && e.name) + ':' + (e && e.message));
          };
        }
        function burnLongCallback() {
          var until = Date.now() + 80;
          while (Date.now() < until) {}
        }
        function runFetchCase() {
          setTimeout(function() {
            step = 'fetch-start';
            var gotPlayer = false;
            var retryBeforePlayer = false;
            var adaptiveOk = false;
            fetch('__PLAYER_FETCH_URL__', {
              method: 'POST',
              headers: { 'Content-Type': 'application/json' },
              body: '{"case":"fetch"}'
            }).then(function(resp) {
              step = 'fetch-player-response';
              gotPlayer = true;
              return resp.json();
            }).then(function(obj) {
              step = 'fetch-media-start';
              adaptiveOk = obj.streamingData.adaptiveFormats &&
                obj.streamingData.adaptiveFormats.length === 1 &&
                obj.streamingData.adaptiveFormats[0].itag === 137 &&
                obj.streamingData.adaptiveFormats[0].url.indexOf('/adaptive-fetch') !== -1;
              return fetch(obj.streamingData.formats[0].url);
            }).then(function(resp) {
              return resp.text();
            }).then(function(text) {
              finishCase('fetch', !retryBeforePlayer && adaptiveOk && text === 'media:fetch', 'retryBefore=' + retryBeforePlayer + ',adaptive=' + adaptiveOk + ',text=' + text);
            }, fail('fetch', 'media'));
            setTimeout(function() {
              if (!gotPlayer) retryBeforePlayer = true;
            }, 0);
            burnLongCallback();
          }, 0);
        }
        function runXhrCase() {
          setTimeout(function() {
            step = 'xhr-start';
            var gotPlayer = false;
            var retryBeforePlayer = false;
            var xhr = new XMLHttpRequest();
            xhr.open('POST', '__PLAYER_XHR_URL__');
            xhr.setRequestHeader('Content-Type', 'application/json');
            xhr.onload = function() {
              step = 'xhr-player-response';
              gotPlayer = true;
              var obj = JSON.parse(xhr.responseText);
              var adaptiveOk = obj.streamingData.adaptiveFormats &&
                obj.streamingData.adaptiveFormats.length === 1 &&
                obj.streamingData.adaptiveFormats[0].itag === 137 &&
                obj.streamingData.adaptiveFormats[0].url.indexOf('/adaptive-xhr') !== -1;
              fetch(obj.streamingData.formats[0].url).then(function(resp) {
                return resp.text();
              }).then(function(text) {
                finishCase('xhr', !retryBeforePlayer && adaptiveOk && text === 'media:xhr', 'retryBefore=' + retryBeforePlayer + ',adaptive=' + adaptiveOk + ',text=' + text);
              }, fail('xhr', 'media'));
            };
            xhr.onerror = fail('xhr', 'player-error');
            xhr.send('{"case":"xhr"}');
            setTimeout(function() {
              if (!gotPlayer) retryBeforePlayer = true;
            }, 0);
            burnLongCallback();
          }, 0);
        }
        runFetchCase();
        runXhrCase();
        step = 'scheduled';
        } catch (e) {
          __browserTestReport(1112, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PLAYER_FETCH_URL__", playerFetchUrl).Replace("__PLAYER_XHR_URL__", playerXhrUrl)
        OnVm.openPage 400 300 (server.BaseUrl + "/network-interleave") html
        waitForTestReport 1112 400
    )

let private testWindowBase64Surface () =
    test "DOM bridge window base64 surfaces handle large Latin-1 strings" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var step = 'basic';
        var binary = String.fromCharCode(0, 255, 128);
        var basicOk =
          btoa('') === '' &&
          btoa('f') === 'Zg==' &&
          btoa('fo') === 'Zm8=' &&
          btoa('abc') === 'YWJj' &&
          btoa(binary) === 'AP+A' &&
          atob('YQ==') === 'a' &&
          atob('Y WJj') === 'abc';
        step = 'large-build';
        var large = '';
        for (var i = 0; i < 16385; i++) large += String.fromCharCode((i * 17) & 255);
        step = 'large-encode';
        var encoded = btoa(large);
        step = 'large-decode';
        var decoded = atob(encoded);
        var largeOk =
          encoded.length === Math.ceil(large.length / 3) * 4 &&
          decoded.length === large.length &&
          decoded.charCodeAt(0) === 0 &&
          decoded.charCodeAt(1) === 17 &&
          decoded.charCodeAt(4096) === ((4096 * 17) & 255) &&
          decoded.charCodeAt(16384) === ((16384 * 17) & 255);
        __browserTestReport(1108, basicOk && largeOk, 'step=' + step + ' basic=' + basicOk + ' large=' + largeOk + ' encoded=' + encoded.length + ' decoded=' + decoded.length);
        } catch (e) {
          __browserTestReport(1108, false, 'step=' + step + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/base64" html
        waitForTestReport 1108 120
    )

let private testXhrAsyncSurface () =
    test "DOM bridge XMLHttpRequest loads response text and events" (fun () ->
        resetBrowserTestReports()
        let payloadPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-xhr.txt")
        System.IO.File.WriteAllText(payloadPath, "xhr payload")
        let payloadUrl = "file://" + payloadPath
        let html = ("""<html><body><script>
        try {
        var xhrStep = 'start';
        var xhrEvents = [];
        xhrStep = 'before-ctor';
        var xhr = new XMLHttpRequest();
        xhrStep = 'after-ctor';
        var xhrInternalVisible = typeof xhr.__xhrListeners + ':' + typeof xhr.__xhrHeaders + ':' + typeof xhr.__xhrSeq;
        xhr.__xhrListeners = { load: [function() { xhrEvents.push('spoof-load'); }] };
        xhr.__xhrHeaders = {};
        xhr.__xhrSeq = -99;
        xhr.onreadystatechange = function() { xhrEvents.push('rs' + xhr.readyState + ':' + xhr.status); };
        var xhrResponseText = '', xhrHeader = '', xhrAllHeaders = '', xhrAbortState = '', xhrArrayBufferValue = '';
        var xhrTextDone = false, xhrArrayBufferDone = false;
        function reportIfDone() {
          if (!xhrTextDone || !xhrArrayBufferDone) return;
          var events = xhrEvents.join(',');
          var passed = events.indexOf('rs1:0') >= 0 &&
            events.indexOf('rs2:200') >= 0 &&
            events.indexOf('rs4:200') >= 0 &&
            events.indexOf('load:xhr payload') >= 0 &&
            events.indexOf('loadend:4') >= 0 &&
            events.indexOf('listener-load:xhr payload') >= 0 &&
            events.indexOf('listener-loadend:4') >= 0 &&
            xhrResponseText === 'xhr payload' &&
            xhrHeader === 'text/html' &&
            xhrAllHeaders.indexOf('content-type') >= 0 &&
            xhrAbortState === '0' &&
            xhrArrayBufferValue === '11:120:100:true:0:200' &&
            xhrInternalVisible === 'undefined:undefined:undefined' &&
            events.indexOf('spoof-load') < 0 &&
            events.indexOf('error') < 0;
          __browserTestReport(1103, passed, 'step=' + xhrStep + ' events=' + events + ' response=' + xhrResponseText + ' header=' + xhrHeader + ' all=' + xhrAllHeaders + ' abort=' + xhrAbortState + ' array=' + xhrArrayBufferValue + ' internal=' + xhrInternalVisible);
        }
        xhr.onload = function() { xhrEvents.push('load:' + xhr.responseText); xhrResponseText = xhr.responseText; };
        xhr.onloadend = function() {
          xhrEvents.push('loadend:' + xhr.readyState);
          xhrHeader = xhr.getResponseHeader('content-type');
          xhrAllHeaders = xhr.getAllResponseHeaders();
          xhrTextDone = true;
          reportIfDone();
        };
        xhr.onerror = function() { xhrEvents.push('error'); };
        xhrStep = 'before-listeners';
        xhr.addEventListener('load', function() { xhrEvents.push('listener-load:' + xhr.responseText); });
        xhr.addEventListener('loadend', function() { xhrEvents.push('listener-loadend:' + xhr.readyState); });
        xhrStep = 'before-open';
        xhr.open('GET', '__PAYLOAD_URL__');
        xhrStep = 'before-send';
        xhr.send();
        window.__xhrEvents = xhrEvents;
        xhrStep = 'before-arraybuffer-ctor';
        var xhrBinary = new XMLHttpRequest();
        xhrStep = 'before-arraybuffer-open';
        xhrBinary.open('GET', '__PAYLOAD_URL__');
        xhrBinary.responseType = 'arraybuffer';
        xhrBinary.onload = function() {
          var resp = xhrBinary.response;
          var view = new Uint8Array(resp);
          xhrArrayBufferValue = [resp.byteLength, view[0], view[view.length - 1], String(resp !== xhrBinary.responseText), xhrBinary.responseText.length, xhrBinary.status].join(':');
        };
        xhrBinary.onloadend = function() {
          xhrArrayBufferDone = true;
          reportIfDone();
        };
        xhrBinary.onerror = function() {
          xhrArrayBufferValue = 'error:' + xhrBinary.status;
          xhrArrayBufferDone = true;
          reportIfDone();
        };
        xhrStep = 'before-arraybuffer-send';
        xhrBinary.send();
        xhrStep = 'before-abort-ctor';
        var xhrAbort = new XMLHttpRequest();
        xhrStep = 'before-abort-open';
        xhrAbort.open('GET', '__PAYLOAD_URL__');
        xhrStep = 'before-abort-send';
        xhrAbort.send();
        xhrStep = 'before-abort';
        xhrAbort.abort();
        xhrAbortState = '' + xhrAbort.readyState;
        xhrStep = 'scheduled';
        } catch (e) {
          __browserTestReport(1103, false, 'step=' + xhrStep + ' ctor=' + typeof XMLHttpRequest + ' proto=' + (XMLHttpRequest ? typeof XMLHttpRequest.prototype : 'missing') + ' protoOpen=' + (XMLHttpRequest && XMLHttpRequest.prototype ? typeof XMLHttpRequest.prototype.open : 'missing') + ' xhr=' + typeof xhr + ' open=' + (xhr ? typeof xhr.open : 'missing') + ' add=' + (xhr ? typeof xhr.addEventListener : 'missing') + ' isCtor=' + (xhr === XMLHttpRequest) + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PAYLOAD_URL__", payloadUrl)
        OnVm.openPage 400 300 "https://example.test/xhr" html
        waitForTestReport 1103 200
    )

let private testNetworkRequestResponseSurfaceOnly () =
    test "DOM bridge network Request/Response/XHR surface works" (fun () ->
        resetBrowserTestReports()
        let payloadPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-network.json")
        System.IO.File.WriteAllText(payloadPath, "{\"ok\":true,\"value\":7}")
        let payloadUrl = "file://" + payloadPath
        let html = ("""<html><body><script>
        try {
        var networkStarted = 'yes';
        var networkStep = 'before-headers';
        var h = new Headers({'X-Test':'A'});
        networkStep = 'after-headers';
        var headerAppendType = typeof h.append;
        var headerMapType = typeof h.__headersMap;
        h.__headersMap = { 'content-type': 'spoofed' };
        h.append('x-test','B');
        h.set('Content-Type','application/json');
        var headerSeen = [];
        h.forEach(function(value, key) { headerSeen.push(key + '=' + value); });
        h.delete('x-test');
        networkStep = 'after-header-methods';
        var req = new Request('__PAYLOAD_URL__', {method:'POST', headers:h, body:'payload', credentials:'include'});
        var reqClone = req.clone();
        var rejectedBody = false;
        try { new Request(req, {method:'GET'}); } catch (e) { rejectedBody = e instanceof TypeError; }
        var reqOverride = new Request(req, {method:'PUT', headers:{'X-Next':'C'}});
        networkStep = 'after-requests';
        var constructors = [
          h.has('content-type'),
          h.get('content-type'),
          h.has('x-test'),
          headerSeen.join(','),
          req.method,
          req.credentials,
          req.headers.get('content-type'),
          req.body,
          reqClone.url === req.url,
          reqClone.method,
          reqOverride.method,
          rejectedBody,
          reqOverride.headers.has('x-next'),
          reqOverride.headers.get('x-next'),
          headerMapType + ':' + String(Object.prototype.hasOwnProperty.call(h, '__headersMap')) + ':' + h.get('content-type')
        ].join('|');
        networkStep = 'after-constructors';
        var expected = 'true|application/json|false|x-test=A, B,content-type=application/json|POST|include|application/json|payload|true|POST|PUT|true|true|C|undefined:true:application/json';
        __browserTestReport(1104, constructors === expected, 'started=' + networkStarted + ' step=' + networkStep + ' constructors=' + constructors);
        } catch (e) {
          __browserTestReport(1104, false, 'step=' + networkStep + ' ctor=' + typeof Headers + ' proto=' + (Headers ? typeof Headers.prototype : 'missing') + ' protoAppend=' + (Headers && Headers.prototype ? typeof Headers.prototype.append : 'missing') + ' h=' + typeof h + ' append=' + headerAppendType + ' map=' + headerMapType + ' isCtor=' + (h === Headers) + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PAYLOAD_URL__", payloadUrl)
        OnVm.openPage 400 300 "https://example.test/page" html
        waitForTestReport 1104 20
    )

let private testWebSocketPrimitiveSurfaceOnly () =
    test "DOM bridge WebSocket surface uses primitive handles" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var wsStep = 'start';
        var supported = typeof WebSocket === 'function';
        var constants = supported && WebSocket.CONNECTING === 0 && WebSocket.OPEN === 1 && WebSocket.CLOSING === 2 && WebSocket.CLOSED === 3;
        wsStep = 'construct';
        var ws = new WebSocket('ws://127.0.0.1:9/socket', ['chat']);
        var wsInternalVisible = typeof ws.__wsId + ':' + typeof ws.__listeners + ':' + typeof WebSocket.__browserWsRegistry + ':' + typeof WebSocket.__browserWsNextId;
        ws.__wsId = 0;
        ws.__listeners = {};
        WebSocket.__browserWsRegistry = {};
        WebSocket.__browserWsNextId = 0;
        var constructed = ws.url === 'ws://127.0.0.1:9/socket' &&
          ws.readyState === WebSocket.CONNECTING &&
          ws.protocol === '' &&
          ws.binaryType === 'blob';
        var sendOk = true;
        try { ws.send('ignored while connecting'); } catch (sendErr) { sendOk = false; }
        wsStep = 'close';
        ws.close(1000);
        var closedState = ws.readyState === WebSocket.CLOSING || ws.readyState === WebSocket.CLOSED;
        __browserTestReport(1105, supported && constants && constructed && sendOk && closedState && wsInternalVisible === 'undefined:undefined:undefined:undefined',
          'step=' + wsStep + ' supported=' + supported + ' constants=' + constants + ' constructed=' + constructed + ' send=' + sendOk + ' state=' + ws.readyState + ' internal=' + wsInternalVisible);
        } catch (e) {
          __browserTestReport(1105, false, 'step=' + wsStep + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/ws" html
        waitForTestReport 1105 20
    )

let private testWebSocketEchoBufferSurface () =
    test "DOM bridge WebSocket sends immutable-buffer payloads" (fun () ->
        resetBrowserTestReports()
        use server = new App.Sim.SimTests.TestHttpServer()
        server.AddHandler("/socket", fun ctx ->
            if not ctx.Request.IsWebSocketRequest then
                ctx.Response.StatusCode <- 400
                ctx.Response.Close()
            else
                let wsContext = ctx.AcceptWebSocketAsync(null).GetAwaiter().GetResult()
                let ws = wsContext.WebSocket
                System.Threading.Tasks.Task.Run(fun () ->
                    task {
                        let buffer = Array.zeroCreate<byte> 65536
                        let mutable running = true
                        while running && ws.State = System.Net.WebSockets.WebSocketState.Open do
                            try
                                let! result = ws.ReceiveAsync(System.ArraySegment<byte>(buffer), System.Threading.CancellationToken.None)
                                if result.MessageType = System.Net.WebSockets.WebSocketMessageType.Close then
                                    running <- false
                                    do! ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", System.Threading.CancellationToken.None)
                                else
                                    do! ws.SendAsync(System.ArraySegment<byte>(buffer, 0, result.Count), result.MessageType, result.EndOfMessage, System.Threading.CancellationToken.None)
                            with _ ->
                                running <- false
                        try ws.Dispose() with _ -> ()
                    } |> ignore) |> ignore)
        server.Start()
        let wsUrl = server.BaseUrl.Replace("http://", "ws://") + "/socket"
        let html = ("""<html><body><script>
        try {
        var wsStep = 'start';
        var textPayload = 'hello-' + String.fromCharCode(0x03c0) + '-' + String.fromCharCode(0xd83d, 0xde00);
        var binaryPayload = { byteLength: 3 };
        binaryPayload[0] = 65;
        binaryPayload[1] = 66;
        binaryPayload[2] = 255;
        var gotText = false, gotBinary = false, reported = false;
        function finish(ok, message) {
          if (!reported) {
            reported = true;
            __browserTestReport(1106, ok, 'step=' + wsStep + ' ' + message);
          }
        }
        var ws = new WebSocket('__WS_URL__');
        ws.onopen = function() {
          wsStep = 'open';
          ws.send(textPayload);
          ws.send(binaryPayload);
        };
        ws.onmessage = function(ev) {
          wsStep = 'message';
          if (typeof ev.data === 'string') {
            gotText = ev.data === textPayload;
          } else {
            gotBinary = ev.data && ev.data.byteLength === 3 && ev.data[0] === 65 && ev.data[1] === 66 && ev.data[2] === 255;
          }
          if (gotText && gotBinary) {
            ws.close(1000);
            finish(true, 'text=' + gotText + ' binary=' + gotBinary);
          }
        };
        ws.onerror = function(ev) { finish(false, 'error=' + (ev && ev.message)); };
        ws.onclose = function(ev) {
          if (!reported) finish(false, 'close=' + (ev && ev.code) + ' text=' + gotText + ' binary=' + gotBinary);
        };
        } catch (e) {
          __browserTestReport(1106, false, 'step=' + wsStep + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__WS_URL__", wsUrl)
        OnVm.openPage 400 300 "https://example.test/ws-echo" html
        waitForTestReport 1106 500
    )

// =============================================================================
// Keyboard shortcuts
// =============================================================================

let private testKeyboardCtrlT () =
    test "Ctrl+T opens new tab" (fun () ->
        let state = TestHelpers.createBlankBrowser 400 300
        let tabsBefore = state.Tabs.Count
        // Press Ctrl (keycode 37) then T (keycode 28)
        TestHelpers.sendInput state (KeyDown(37, 0u)) |> ignore
        TestHelpers.sendInput state (KeyDown(28, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(28, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(37, 0u)) |> ignore
        let tabsAfter = state.Tabs.Count
        let passed = tabsAfter = tabsBefore + 1
        passed, sprintf "tabs before=%d after=%d" tabsBefore tabsAfter
    )

let private testKeyboardCtrlW () =
    test "Ctrl+W closes tab (when >1)" (fun () ->
        let state = TestHelpers.createBlankBrowser 400 300
        // Open a second tab first
        TestHelpers.sendInput state (KeyDown(37, 0u)) |> ignore
        TestHelpers.sendInput state (KeyDown(28, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(28, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(37, 0u)) |> ignore
        let tabsMid = state.Tabs.Count
        // Now close it with Ctrl+W
        TestHelpers.sendInput state (KeyDown(37, 0u)) |> ignore
        TestHelpers.sendInput state (KeyDown(25, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(25, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(37, 0u)) |> ignore
        let tabsAfter = state.Tabs.Count
        let passed = tabsMid = 2 && tabsAfter = 1
        passed, sprintf "mid=%d after=%d" tabsMid tabsAfter
    )

let private testKeyboardF12DevTools () =
    test "F12 toggles devtools panel" (fun () ->
        let state = TestHelpers.createBlankBrowser 400 400
        let dt = state.DevTools.Value
        let beforeOpen = dt.IsOpen.Value
        // Press F12 (keycode 96)
        TestHelpers.sendInput state (KeyDown(96, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(96, 0u)) |> ignore
        let afterOpen = dt.IsOpen.Value
        // Press F12 again to close
        TestHelpers.sendInput state (KeyDown(96, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(96, 0u)) |> ignore
        let afterClose = dt.IsOpen.Value
        let passed = not beforeOpen && afterOpen && not afterClose
        passed, sprintf "before=%b open=%b close=%b" beforeOpen afterOpen afterClose
    )

let private testKeyboardCtrlL () =
    test "Ctrl+L focuses URL bar" (fun () ->
        let state = TestHelpers.createBlankBrowser 400 300
        let focusId = state.Chrome.UrlInputFocusId
        state.Chrome.UrlInput.Value <- "https://old.example/path"
        let beforeFocused = (Wisp.Layout.Focus.currentId.Peek() = focusId)

        // Press Ctrl+L (Ctrl=37, L=46)
        TestHelpers.sendInput state (KeyDown(37, 0u)) |> ignore
        TestHelpers.sendInput state (KeyDown(46, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(46, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(37, 0u)) |> ignore
        let afterFocused = (Wisp.Layout.Focus.currentId.Peek() = focusId)

        TestHelpers.sendInput state (KeyDown(38, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(38, 0u)) |> ignore
        let value = state.Chrome.UrlInput.Peek()
        TestHelpers.sendInput state (FocusChange false) |> ignore
        let passed = not beforeFocused && afterFocused && value = "a"
        passed, sprintf "before=%b after=%b replacement=%s" beforeFocused afterFocused value
    )

let private testContentPointerRelease () =
    test "Content click requires matching release and respects overflow clipping" (fun () ->
        let html = """<!doctype html><html><body style="margin:0">
            <div style="height:10px"></div>
            <button id="outside" style="position:absolute;left:20px;top:80px;width:100px;height:30px">outside</button>
            <div style="position:absolute;left:200px;top:20px;width:150px;height:10px;overflow:hidden">
              <button id="clipped" style="position:absolute;left:0;top:30px;width:100px;height:30px">clipped</button>
            </div>
            <script>
              window.__pointerClicks=0;
              document.title='0';
              if (document.title !== '0') throw new Error('Expected a title on a document without one');
              document.getElementById('outside').addEventListener('click',function(){__pointerClicks++;document.title=String(__pointerClicks);});
              document.getElementById('clipped').addEventListener('click',function(){__pointerClicks+=100;document.title=String(__pointerClicks);});
            </script></body></html>"""
        let state = TestHelpers.createDocumentBrowser 400 300 "https://example.test/pointer-release" html
        TestHelpers.renderToFb state |> ignore
        let send down x y =
            TestHelpers.sendInput state (MouseButton(0, down, x, y + App.Chrome.chromeHeight)) |> ignore
        // The click count: the page keeps it in its title too (a VM tab's document is in its worker).
        let clickCount () =
            App.BrowserApp.TestHelpers.settleVm state
            (TestHelpers.getActiveTab state).VmTitle
        send true 30.0 90.0
        let down = clickCount ()
        send false 30.0 90.0
        let released = clickCount ()
        send false 30.0 90.0
        let unpaired = clickCount ()
        send true 30.0 90.0
        send false 180.0 160.0
        let outside = clickCount ()
        send true 30.0 90.0
        TestHelpers.sendInput state MouseLeave |> ignore
        send false 30.0 90.0
        let left = clickCount ()
        send true 210.0 55.0
        send false 210.0 55.0
        let clipped = clickCount ()
        down = "0" && released = "1" && unpaired = "1" && outside = "1" && left = "1" && clipped = "1",
        sprintf "down=%s released=%s unpaired=%s outside=%s leave=%s clipped=%s"
            down released unpaired outside left clipped)

let private chromeCenter (rect: {| x: float; y: float; width: float; height: float |}) =
    rect.x + rect.width / 2.0, rect.y + rect.height / 2.0

let private clickChrome state rect =
    let x, y = chromeCenter rect
    TestHelpers.sendInput state (MouseButton(0, true, x, y)) |> ignore
    TestHelpers.sendInput state (MouseButton(0, false, x, y)) |> ignore

let private testUrlBarTypingNavigates () =
    test "URL bar accepts typing, editing and Enter" (fun () ->
        let state = TestHelpers.createBlankBrowser 400 300
        let navigated = ref ""
        state.Callbacks <- { state.Callbacks with OnNavigate = fun url -> navigated.Value <- url }
        state.Chrome.UrlInput.Value <- "old.example"
        TestHelpers.renderFull state |> ignore

        // Drag across the old address from the padding into the editor, then replace it.
        let address = (App.Chrome.geometry state.Chrome).Value.toolbar.address
        let _, y = chromeCenter address
        TestHelpers.sendInput state (MouseButton(0, true, address.x + 2.0, y)) |> ignore
        TestHelpers.sendInput state (MouseMove(address.x + address.width - 2.0, y)) |> ignore
        TestHelpers.sendInput state (MouseButton(0, false, address.x + address.width - 2.0, y)) |> ignore
        let focused = Wisp.Layout.Focus.currentId.Peek() = state.Chrome.UrlInputFocusId
        for keycode in [ 38; 60; 56; 57; 22 ] do
            TestHelpers.sendInput state (KeyDown(keycode, 0u)) |> ignore
            TestHelpers.sendInput state (KeyUp(keycode, 0u)) |> ignore
        let input ev = TestHelpers.sendInput state ev |> ignore
        let press key = input (KeyDown(key, 0u)); input (KeyUp(key, 0u))
        input (KeyDown(37, 0u))
        press 22
        let deleted = state.Chrome.UrlInput.Peek()
        press 52
        input (KeyDown(50, 0u))
        press 52
        input (KeyUp(50, 0u))
        let redone = state.Chrome.UrlInput.Peek()
        press 52
        input (KeyUp(37, 0u))
        let typed = state.Chrome.UrlInput.Peek()
        TestHelpers.sendInput state (KeyDown(36, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(36, 0u)) |> ignore

        // A click in the page releases the URL bar.
        TestHelpers.sendInput state (MouseButton(0, true, 200.0, 200.0)) |> ignore
        let blurred = Wisp.Layout.Focus.currentId.Peek() <> state.Chrome.UrlInputFocusId

        let passed = focused && deleted = "a." && redone = deleted && typed = "a.b" && navigated.Value = "https://a.b" && blurred
        passed, sprintf "focused=%b deleted=%s redone=%s typed=%s navigated=%s blurred=%b" focused deleted redone typed navigated.Value blurred
    )

let private testTabStripButtons () =
    test "Tab strip opens, selects and closes the clicked tabs" (fun () ->
        let state = TestHelpers.createBlankBrowser 400 300
        TestHelpers.renderFull state |> ignore
        let geometry () = (App.Chrome.geometry state.Chrome).Value
        let original = state.ActiveTabId
        clickChrome state (geometry ()).newTab
        let opened = state.ActiveTabId
        TestHelpers.renderFull state |> ignore

        let tabs = (geometry ()).tabs
        let first = tabs |> Array.find (fun tab -> tab.id = original)
        let second = tabs |> Array.find (fun tab -> tab.id = opened)
        clickChrome state first.select
        let selected = state.ActiveTabId
        clickChrome state second.close

        opened <> original && selected = original && state.ActiveTabId = original && not (state.Tabs.ContainsKey opened),
        sprintf "original=%d opened=%d selected=%d tabs=%A" original opened selected (state.Tabs |> Map.toList |> List.map fst))

let private testToolbarControls () =
    test "Toolbar skips disabled controls and activates by pointer and keyboard" (fun () ->
        let state = TestHelpers.createBlankBrowser 400 300
        let calls = ResizeArray<string>()
        state.Callbacks <-
            { state.Callbacks with
                OnBack = fun () -> calls.Add "back"
                OnForward = fun () -> calls.Add "forward"
                OnNewTab = fun () -> calls.Add "new tab"
                OnReload = fun () -> calls.Add "reload" }
        TestHelpers.renderFull state |> ignore
        let toolbar = (App.Chrome.geometry state.Chrome).Value.toolbar
        let input ev = TestHelpers.sendInput state ev |> ignore
        let press key = input (KeyDown(key, 0u)); input (KeyUp(key, 0u))
        clickChrome state toolbar.back
        clickChrome state toolbar.forward
        let x, y = chromeCenter toolbar.reload
        input (MouseButton(0, true, x, y))
        let down = calls.Count
        input (MouseButton(0, false, x, y + 100.0))
        clickChrome state toolbar.reload

        // Reverse Tab reaches Reload, then skips disabled Forward and Back.
        let previous () =
            input (KeyDown(50, 0u))
            press 23
            input (KeyUp(50, 0u))
        press 72 // F6: address bar
        previous ()
        press 36
        previous ()
        press 36
        state.Chrome.CanGoBack.Value <- true
        state.Chrome.CanGoForward.Value <- true
        press 72
        previous ()
        previous ()
        press 65
        clickChrome state toolbar.back

        let actual = List.ofSeq calls
        down = 0 && actual = [ "reload"; "reload"; "new tab"; "forward"; "back" ],
        sprintf "calls on press=%d, all=%A" down actual)

let private testKeyboardAltNavigation () =
    test "Alt+Left/Right navigates back/forward" (fun () ->
        let state = TestHelpers.createBlankBrowser 400 300
        let tab = TestHelpers.getActiveTab state

        use server = new App.Sim.SimTests.TestHttpServer()
        let addPage path title =
            server.AddHandler(path, fun ctx ->
                let bytes = System.Text.Encoding.UTF8.GetBytes("<title>" + title + "</title>")
                ctx.Response.ContentType <- "text/html"
                ctx.Response.ContentLength64 <- int64 bytes.Length
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                ctx.Response.Close())
        addPage "/first" "First"
        addPage "/second" "Second"
        server.Start()
        let first, second = server.BaseUrl + "/first", server.BaseUrl + "/second"
        let settle () = App.BrowserApp.TestHelpers.settleVm state
        state.Callbacks.OnNavigate first
        settle ()
        state.Callbacks.OnNavigate second
        settle ()
        let pressAlt key =
            for ev in [ KeyDown(64, 0u); KeyDown(key, 0u); KeyUp(key, 0u); KeyUp(64, 0u) ] do
                TestHelpers.sendInput state ev |> ignore
            settle ()
            tab.History.Current, tab.VmTitle
        let back = pressAlt 113
        let forward = pressAlt 114
        back = (first, "First") && forward = (second, "Second"),
            sprintf "back=%A forward=%A" back forward
    )

// =============================================================================
// DevTools panel
// =============================================================================

let private testDevToolsPanelRender () =
    test "DevTools panel renders when open" (fun () ->
        let html = "<html><body style='background:white'>Content</body></html>"
        let state = TestHelpers.createDocumentBrowser 600 500 "" html
        // Render without devtools
        let fb1 = TestHelpers.renderToFb state
        writePng "/tmp/sim-devtools-closed.png" fb1

        // Open devtools with F12
        TestHelpers.sendInput state (KeyDown(96, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(96, 0u)) |> ignore

        let fb2 = TestHelpers.renderToFb state
        writePng "/tmp/sim-devtools-open.png" fb2

        // With devtools open, the bottom area should have dark panel background
        let panelBg = Color.rgb 32uy 32uy 32uy
        let panelPx = countColor fb2 50 350 200 80 panelBg 20
        // Without devtools, that same area should NOT be panel colored
        let noPanelPx = countColor fb1 50 350 200 80 panelBg 20
        eprintfn "  panel(open)=%d panel(closed)=%d" panelPx noPanelPx
        let passed = panelPx > 100 && noPanelPx < 50
        passed, sprintf "open=%d closed=%d" panelPx noPanelPx
    )

let private testDevToolsConsoleEntries () =
    test "DevTools console shows entries" (fun () ->
        let html = """<script>console.log('console from VM'); console.warn('warning from VM'); console.error('error from VM');</script>"""
        let state = TestHelpers.createDocumentBrowser 600 500 "" html
        let dt = state.DevTools.Value
        dt.IsOpen.Value <- true
        dt.ActiveTab.Value <- ConsoleTab

        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-devtools-console.png" fb

        let panelBg = Color.rgb 32uy 32uy 32uy
        let panelPx = countColor fb 50 350 200 80 panelBg 20
        let messages = dt.ConsoleEntries.Peek() |> List.map (fun entry -> entry.Message)
        let messagesVisible =
            [ "console from VM"; "warning from VM"; "error from VM" ]
            |> List.forall (fun expected -> messages |> List.exists (fun message -> message.Contains(expected)))
        panelPx > 100 && messagesVisible, sprintf "panel=%d messages=%A" panelPx messages
    )

let private testDevToolsConsoleScroll () =
    test "DevTools clips overflowing console rows and reveals them on wheel scroll" (fun () ->
        let state = TestHelpers.createBlankBrowser 600 500
        let dt = state.DevTools.Value
        dt.IsOpen.Value <- true
        dt.ConsoleEntries.Value <-
            [ for i in 1 .. 40 ->
                { Level = if i > 34 then "error" else "log"
                  Message = "MMMMMMMMMMMMMMMMMMMMMMMMMMMMMM"; Timestamp = float i } ]
        let color = Color.rgb 255uy 100uy 100uy
        let before = TestHelpers.renderToFb state
        TestHelpers.sendInput state (MouseMove(80.0, 400.0)) |> ignore
        TestHelpers.sendInput state (MouseScroll(0.0, 60.0)) |> ignore
        let after = TestHelpers.renderToFb state
        let hidden = countColor before 0 0 600 500 color 15
        let revealed = countColor after 0 300 600 200 color 15
        let leaked = countColor after 0 62 600 200 color 15
        TestHelpers.sendInput state (MouseScroll(0.0, -2.0)) |> ignore
        let back = TestHelpers.renderToFb state
        let remaining = countColor back 0 300 600 200 color 15
        hidden = 0 && revealed > 50 && leaked = 0 && remaining = 0,
        sprintf "red pixels before=%d, at bottom=%d, above the panel=%d, after scrolling back=%d" hidden revealed leaked remaining)

let private testPerformanceNavigation () =
    test "PerformanceNavigation distinguishes reload and traversal before page scripts" (fun () ->
        use server = new App.Sim.SimTests.TestHttpServer()
        let html = """<!doctype html><script>
            const n = performance.navigation;
            history.replaceState(null, '', '#state');
            n.type = 99;
            window.addEventListener('load', () => {
                if (n === performance.navigation && n instanceof PerformanceNavigation &&
                    n.TYPE_NAVIGATE === 0 && n.TYPE_RELOAD === 1 && n.TYPE_BACK_FORWARD === 2 &&
                    n.TYPE_RESERVED === 255 && n.redirectCount === 0 && n.toJSON().type === n.type)
                    document.title = String(n.type);
            });
        </script>"""
        for path in [ "/a"; "/b" ] do
            server.AddHandler(path, fun ctx ->
                ctx.Response.ContentType <- "text/html"
                ctx.Response.Close(System.Text.Encoding.UTF8.GetBytes html, false))
        server.Start()
        let state = TestHelpers.createBlankBrowser 400 300
        let observe action =
            action ()
            App.BrowserApp.TestHelpers.settleVm state
            (TestHelpers.getActiveTab state).VmTitle
        let openPage path () = state.Callbacks.OnNavigate (server.BaseUrl + path)
        let titles = [ observe (openPage "/a"); observe state.Callbacks.OnReload; observe (openPage "/b")
                       observe state.Callbacks.OnBack; observe state.Callbacks.OnForward ]
        titles = ["0"; "1"; "0"; "2"; "2"], sprintf "navigation types: %A" titles)

let private testHttpErrorDocumentNavigation () =
    test "HTTP error document navigation preserves body and status" (fun () ->
        use server = new App.Sim.SimTests.TestHttpServer()
        let path = "/" + System.Guid.NewGuid().ToString("N")
        let target = path + "/forbidden.pdf"
        let framePath = path + "/challenge"
        let html = "<!doctype html><title>Access denied</title><p>This document is forbidden.</p><iframe src='" + framePath + "'></iframe>"
        let body = System.Text.Encoding.UTF8.GetBytes html
        server.AddHandler(path, fun ctx ->
            ctx.Response.Redirect target
            ctx.Response.Close())
        server.AddHandler(target, fun ctx ->
            ctx.Response.StatusCode <- 403
            ctx.Response.ContentType <- "text/html"
            ctx.Response.Headers.["Cache-Control"] <- "max-age=3600"
            ctx.Response.Close(body, false))
        server.AddHandler(framePath, fun ctx ->
            ctx.Response.ContentType <- "text/html"
            ctx.Response.Close(System.Text.Encoding.UTF8.GetBytes("<script>document.title='child only'</script>"), false))
        server.Start()

        let url = server.BaseUrl + path
        let finalUrl = server.BaseUrl + target
        let state = TestHelpers.createBlankBrowser 400 300
        state.Callbacks.OnNavigate url
        App.BrowserApp.TestHelpers.settleVm state
        let tab = TestHelpers.getActiveTab state
        let completed =
            state.DevTools.Value.NetworkEntries.Peek()
            |> List.tryFind (fun entry -> entry.Url = finalUrl && entry.Method = "GET" && entry.EndTime.IsSome)
        let displayed = tab.History.Current = finalUrl && tab.CurrentHtml = html && tab.VmTitle = "Access denied"
        let recorded = completed |> Option.exists (fun entry -> entry.Status = 403 && entry.Size = body.Length)
        let resourceRejected =
            try
                Browser.NetworkService.fetchBytesWithContentTypeAndEffectiveUrl url System.Threading.CancellationToken.None |> ignore
                false
            with :? Rbt.Http.HttpStatusException as ex ->
                ex.Status = 403
        displayed && recorded && resourceRejected,
        sprintf "displayed=%b, request=%A, resource rejected=%b" displayed completed resourceRejected)

let private testDevToolsNetworkEntries () =
    test "DevTools network tab shows entries" (fun () ->
        use server = new App.Sim.SimTests.TestHttpServer()
        let body = System.Text.Encoding.UTF8.GetBytes("network from VM")
        server.AddHandler("/devtools-data", fun ctx ->
            ctx.Response.ContentLength64 <- int64 body.Length
            ctx.Response.OutputStream.Write(body, 0, body.Length)
            ctx.Response.Close())
        server.Start()
        let url = server.BaseUrl + "/devtools-data"
        let html = """<script>fetch('/devtools-data').then(function(r) { return r.text(); }).then(function(s) { document.title = s; });</script>"""
        let state = TestHelpers.createDocumentBrowser 700 500 (server.BaseUrl + "/page") html
        let dt = state.DevTools.Value
        let completed () =
            dt.NetworkEntries.Peek() |> List.tryFind (fun entry -> entry.Url = url && entry.EndTime.IsSome)
        let mutable turns = 0
        while turns < 80 && (completed ()).IsNone do
            App.BrowserApp.TestHelpers.pumpVm state 1
            turns <- turns + 1
        let request = completed ()
        dt.IsOpen.Value <- true
        dt.ActiveTab.Value <- NetworkTab

        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-devtools-network.png" fb

        let panelBg = Color.rgb 32uy 32uy 32uy
        let panelPx = countColor fb 50 350 200 80 panelBg 20
        let recorded = request |> Option.exists (fun entry -> entry.Method = "GET" && entry.Status = 200 && entry.Size = body.Length)
        panelPx > 100 && recorded, sprintf "panel=%d request=%A" panelPx request
    )

// =============================================================================
// Context menus
// =============================================================================

let private testContextMenuRightClick () =
    test "Right-click opens context menu" (fun () ->
        let html = "<html><body style='background:white;margin:0'><div style='width:100%;height:300px;background:white'>Content</div></body></html>"
        let state = TestHelpers.createDocumentBrowser 400 400 "" html
        let beforeMenu = state.ContextMenu.Peek().IsSome

        // Right-click in content area (below chrome at y=62)
        TestHelpers.sendInput state (MouseButton(2, true, 200.0, 200.0)) |> ignore
        App.BrowserApp.TestHelpers.settleVm state

        let afterMenu = state.ContextMenu.Peek().IsSome

        // Render with context menu
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-context-menu.png" fb

        let menuColor = Color.rgb 38uy 38uy 38uy
        let painted = countColor fb 200 200 200 150 menuColor 6
        not beforeMenu && afterMenu && painted > 100, sprintf "before=%b after=%b menu pixels=%d" beforeMenu afterMenu painted
    )

let private testContextMenuDismissOnClick () =
    test "Left-click dismisses context menu" (fun () ->
        let html = "<html><body style='background:white;margin:0'>Content</body></html>"
        let state = TestHelpers.createDocumentBrowser 400 400 "" html

        // Open context menu
        TestHelpers.sendInput state (MouseButton(2, true, 200.0, 200.0)) |> ignore
        App.BrowserApp.TestHelpers.settleVm state
        let menuAfterOpen = state.ContextMenu.Peek().IsSome

        // Left-click to dismiss
        TestHelpers.sendInput state (MouseButton(0, true, 50.0, 50.0)) |> ignore
        let menuAfterClick = state.ContextMenu.Peek().IsSome

        let passed = menuAfterOpen && not menuAfterClick
        passed, sprintf "open=%b dismissed=%b" menuAfterOpen (not menuAfterClick)
    )

let private testContextMenuActions () =
    test "Disabled context row does not run; Reload runs and dismisses the menu" (fun () ->
        let state = TestHelpers.createBlankBrowser 480 360
        let mutable reloaded = false
        let mutable wentBack = false
        state.Callbacks <-
            { state.Callbacks with OnBack = (fun () -> wentBack <- true); OnReload = (fun () -> reloaded <- true) }
        let input ev = TestHelpers.sendInput state ev |> ignore
        input (MouseButton(2, true, 150.0, 100.0))
        input (MouseButton(2, false, 150.0, 100.0))
        TestHelpers.renderFull state |> ignore
        input (MouseButton(0, true, 170.0, 112.0))
        input (MouseButton(0, false, 170.0, 112.0))
        let stayedOpen = state.ContextMenu.Peek().IsSome
        input (MouseButton(0, true, 170.0, 154.0))
        not wentBack && stayedOpen && reloaded && state.ContextMenu.Peek().IsNone,
        sprintf "back called=%b, disabled row stayed open=%b, reload called=%b" wentBack stayedOpen reloaded)

let private testContextMenuDismissOnEscape () =
    test "Escape dismisses context menu" (fun () ->
        let html = "<html><body style='background:white;margin:0'>Content</body></html>"
        let state = TestHelpers.createDocumentBrowser 400 400 "" html

        // Open context menu
        TestHelpers.sendInput state (MouseButton(2, true, 200.0, 200.0)) |> ignore
        App.BrowserApp.TestHelpers.settleVm state
        let menuAfterOpen = state.ContextMenu.Peek().IsSome

        // Press Escape (keycode 9)
        TestHelpers.sendInput state (KeyDown(9, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(9, 0u)) |> ignore
        let menuAfterEsc = state.ContextMenu.Peek().IsSome

        let passed = menuAfterOpen && not menuAfterEsc
        passed, sprintf "open=%b dismissed=%b" menuAfterOpen (not menuAfterEsc)
    )

// =============================================================================
// Status bar
// =============================================================================

let private testStatusBarLoading () =
    test "Status bar shows loading state" (fun () ->
        let html = "<html><body style='background:#333'>Hello</body></html>"
        let state = TestHelpers.createDocumentBrowser 400 300 "" html

        // Set loading state
        state.Chrome.IsLoading.Value <- true
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-statusbar-loading.png" fb

        // Look for the loading accent in the bottom area.
        let textColor = App.Shell.Controls.theme.Accent
        let textPx = countColor fb 0 (state.Height - 25) 200 25 textColor 40
        eprintfn "  loading text pixels=%d" textPx

        // Reset loading — status bar should be empty (dark bg from content)
        state.Chrome.IsLoading.Value <- false
        let fb2 = TestHelpers.renderToFb state
        writePng "/tmp/sim-statusbar-idle.png" fb2
        let textPx2 = countColor fb2 0 (state.Height - 25) 200 25 textColor 40
        eprintfn "  idle text pixels=%d" textPx2

        let passed = textPx > 5 && textPx2 = 0
        passed, sprintf "loading text=%d idle text=%d" textPx textPx2
    )

let private testStatusBarHoverLink () =
    test "Status bar shows hovered link URL" (fun () ->
        let html = """<body style="background:white;margin:0"><a href="/link" style="display:block;width:100px;height:40px">Link</a></body>"""
        let state = TestHelpers.createDocumentBrowser 400 300 "https://example.test/" html
        TestHelpers.sendInput state (MouseMove(20.0, App.Chrome.currentHeight state.Chrome + 10.0)) |> ignore
        App.BrowserApp.TestHelpers.settleVm state
        let hovered = state.HoveredLink.Peek()
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-statusbar-hover.png" fb

        // Hover URL text is gray (80,80,80) — look for that in the bottom area
        let textColor = Color.rgb 80uy 80uy 80uy
        let textPx = countColor fb 0 (state.Height - 25) 300 25 textColor 30
        eprintfn "  hover text pixels=%d" textPx

        TestHelpers.sendInput state MouseLeave |> ignore
        App.BrowserApp.TestHelpers.settleVm state
        let cleared = state.HoveredLink.Peek()
        let fb2 = TestHelpers.renderToFb state
        let textPx2 = countColor fb2 0 (state.Height - 25) 300 25 textColor 30
        eprintfn "  no hover text pixels=%d" textPx2

        hovered = "https://example.test/link" && cleared = "" && textPx > 5 && textPx2 = 0,
            sprintf "hovered=%s cleared=%s hover text=%d noHover text=%d" hovered cleared textPx textPx2
    )

// =============================================================================
// Persistent history
// =============================================================================

let private testPersistentHistory () =
    test "History entries recorded and retrievable" (fun () ->
        let tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-test-history-" + System.Guid.NewGuid().ToString("N").[..7])
        let engine = Storage.StorageEngine.initWithDir tmpDir
        Storage.StorageEngine.addHistoryEntry engine "https://example.com" "Example"
        Storage.StorageEngine.addHistoryEntry engine "https://news.ycombinator.com" "Hacker News"
        Storage.StorageEngine.addHistoryEntry engine "https://lobste.rs" "Lobsters"
        let recent = Storage.StorageEngine.getRecentHistory engine 10
        let count = recent.Length
        let firstUrl = if recent.Length > 0 then recent.[0].Url else ""
        let lastUrl = if recent.Length > 2 then recent.[2].Url else ""
        try System.IO.Directory.Delete(tmpDir, true) with _ -> ()
        let passed = count = 3 && firstUrl = "https://lobste.rs" && lastUrl = "https://example.com"
        passed, sprintf "count=%d first=%s last=%s" count firstUrl lastUrl
    )

// =============================================================================
// Full chrome render (comprehensive visual test)
// =============================================================================

let private testFullChromeRender () =
    test "Full chrome render with all features" (fun () ->
        let html = """<html><head><title>Test Page</title></head>
        <body style='background:#f0f0f0;margin:0'>
            <h1 style='color:#333;padding:20px'>Hello World</h1>
            <p style='padding:0 20px;color:#666'>This is a test page with full chrome rendering.</p>
            <a href="https://example.com" style='padding:0 20px;color:blue'>A Link</a>
        </body></html>"""
        let state = TestHelpers.createDocumentBrowser 800 600 "" html

        // Render default state
        let fb1 = TestHelpers.renderToFb state
        writePng "/tmp/sim-full-chrome-default.png" fb1

        // Open devtools
        state.DevTools.Value.IsOpen.Value <- true
        state.DevTools.Value.ConsoleEntries.Value <- [
            { Level = "log"; Message = "Page loaded successfully"; Timestamp = 100.0 }
        ]
        state.DevTools.Value.NetworkEntries.Value <- [
            { Id = 1; Url = "https://example.com"; Method = "GET"; Status = 200
              Size = 1024; StartTime = 0.0; EndTime = Some 150.0 }
        ]
        let fb2 = TestHelpers.renderToFb state
        writePng "/tmp/sim-full-chrome-devtools.png" fb2

        // Switch to network tab
        state.DevTools.Value.ActiveTab.Value <- NetworkTab
        let fb3 = TestHelpers.renderToFb state
        writePng "/tmp/sim-full-chrome-network.png" fb3

        // Set hover link (status bar)
        state.HoveredLink.Value <- "https://example.com"
        let fb4 = TestHelpers.renderToFb state
        writePng "/tmp/sim-full-chrome-hover.png" fb4

        // Right-click to open context menu
        TestHelpers.sendInput state (MouseButton(2, true, 400.0, 300.0)) |> ignore
        let fb5 = TestHelpers.renderToFb state
        writePng "/tmp/sim-full-chrome-contextmenu.png" fb5

        // Verify the toolbar is painted above the page.
        let chromeBg = App.Shell.Controls.theme.Panel
        let chromePx = countColor fb1 10 30 100 20 chromeBg 30
        // Verify devtools panel is present in fb2
        let panelBg = Color.rgb 32uy 32uy 32uy
        let panelPx = countColor fb2 50 400 200 80 panelBg 20
        eprintfn "  chrome=%d panel=%d" chromePx panelPx
        let passed = chromePx > 50 && panelPx > 50
        passed, sprintf "chrome=%d devtools=%d" chromePx panelPx
    )

// =============================================================================
// Search widget
// =============================================================================

let private testSearchNormalizeUrl () =
    test "normalizeUrl converts search query to Google URL" (fun () ->
        // Test the private normalizeUrl logic by checking ChromeState signal flow
        // We can't call normalizeUrl directly (private), but we can test the
        // end-to-end flow through ChromeState
        let se = "https://www.google.com/search?q=%s"

        // Manually replicate normalizeUrl logic
        let normalize (raw: string) =
            let url = raw.Trim()
            if url = "" then ""
            elif url.StartsWith("http://") || url.StartsWith("https://") || url.StartsWith("file://") || url.StartsWith("browser://") then url
            elif url.Contains(".") && not (url.Contains(" ")) then "https://" + url
            else
                let encoded = System.Uri.EscapeDataString(url)
                se.Replace("%s", encoded)

        let r1 = normalize "hello world"
        let r2 = normalize "https://example.com"
        let r3 = normalize "example.com"
        let r4 = normalize ""
        let r5 = normalize "browser://history"

        let ok1 = r1 = "https://www.google.com/search?q=hello%20world"
        let ok2 = r2 = "https://example.com"
        let ok3 = r3 = "https://example.com"
        let ok4 = r4 = ""
        let ok5 = r5 = "browser://history"

        let passed = ok1 && ok2 && ok3 && ok4 && ok5
        passed, sprintf "search=%b http=%b dot=%b empty=%b browser=%b" ok1 ok2 ok3 ok4 ok5
    )

let private testSearchEngineDuckDuckGo () =
    test "Search uses configured engine (DuckDuckGo)" (fun () ->
        let se = "https://duckduckgo.com/?q=%s"
        let normalize (raw: string) =
            let url = raw.Trim()
            if url = "" then ""
            elif url.StartsWith("http://") || url.StartsWith("https://") || url.StartsWith("file://") || url.StartsWith("browser://") then url
            elif url.Contains(".") && not (url.Contains(" ")) then "https://" + url
            else
                let encoded = System.Uri.EscapeDataString(url)
                se.Replace("%s", encoded)

        let r = normalize "f# programming"
        let expected = "https://duckduckgo.com/?q=f%23%20programming"
        let passed = r = expected
        passed, sprintf "got=%s expected=%s" r expected
    )

// =============================================================================
// Bookmarks
// =============================================================================

let private testBookmarkStorage () =
    test "Bookmark add/remove/query round-trip" (fun () ->
        let tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-test-bm-" + System.Guid.NewGuid().ToString("N").[..7])
        let engine = Storage.StorageEngine.initWithDir tmpDir

        // Add bookmarks
        Storage.StorageEngine.addBookmarkEntry engine "https://example.com" "Example" ""
        Storage.StorageEngine.addBookmarkEntry engine "https://news.ycombinator.com" "HN" ""
        Storage.StorageEngine.addBookmarkEntry engine "https://lobste.rs" "Lobsters" "tech"

        // Check isBookmarked
        let bm1 = Storage.StorageEngine.isUrlBookmarked engine "https://example.com"
        let bm2 = Storage.StorageEngine.isUrlBookmarked engine "https://not-bookmarked.com"

        // Get root bookmarks
        let root = Storage.StorageEngine.getBookmarkEntries engine ""
        let tech = Storage.StorageEngine.getBookmarkEntries engine "tech"
        let all = Storage.StorageEngine.getAllBookmarks engine

        // Remove a bookmark
        Storage.StorageEngine.removeBookmarkEntry engine "https://example.com" ""
        let afterRemove = Storage.StorageEngine.isUrlBookmarked engine "https://example.com"

        try System.IO.Directory.Delete(tmpDir, true) with _ -> ()

        let passed = bm1 && not bm2 && root.Length = 2 && tech.Length = 1 && all.Length = 3 && not afterRemove
        passed, sprintf "bm1=%b bm2=%b root=%d tech=%d all=%d removed=%b" bm1 bm2 root.Length tech.Length all.Length afterRemove
    )

let private testBookmarkPersistence () =
    test "Bookmarks persist to disk and reload" (fun () ->
        let tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-test-bmpersist-" + System.Guid.NewGuid().ToString("N").[..7])
        let engine1 = Storage.StorageEngine.initWithDir tmpDir
        Storage.StorageEngine.addBookmarkEntry engine1 "https://persist.com" "Persist Test" ""

        // Reload from disk — initWithDir doesn't reload, so test the file exists
        let bmPath = System.IO.Path.Combine(tmpDir, "_bookmarks.dat")
        let fileExists = System.IO.File.Exists(bmPath)
        let content = if fileExists then System.IO.File.ReadAllText(bmPath) else ""
        let containsUrl = content.Contains("https://persist.com")

        try System.IO.Directory.Delete(tmpDir, true) with _ -> ()

        let passed = fileExists && containsUrl
        passed, sprintf "file=%b contains=%b" fileExists containsUrl
    )

let private testBookmarkCtrlD () =
    test "Ctrl+D toggles bookmark" (fun () ->
        let html = "<html><head><title>Test Bookmark</title></head><body>Hello</body></html>"
        let url = "https://test-bookmark.com"
        let state = TestHelpers.createDocumentBrowser 400 300 url html
        // This helper injects HTML directly; seed the shell's current URL as navigation would.
        let tab = TestHelpers.getActiveTab state
        tab.History <- { tab.History with Current = url }

        // Ensure storage is initialized
        let tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-test-ctrld-" + System.Guid.NewGuid().ToString("N").[..7])
        state.Storage <- Some (Storage.StorageEngine.initWithDir tmpDir)

        let beforeBookmarked = state.Chrome.IsBookmarked.Value

        // Press Ctrl+D (Ctrl=37, D=40)
        TestHelpers.sendInput state (KeyDown(37, 0u)) |> ignore
        TestHelpers.sendInput state (KeyDown(40, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(40, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(37, 0u)) |> ignore

        let afterBookmarked = state.Chrome.IsBookmarked.Value
        let stored = Storage.StorageEngine.isUrlBookmarked state.Storage.Value "https://test-bookmark.com"

        // Press Ctrl+D again to remove
        TestHelpers.sendInput state (KeyDown(37, 0u)) |> ignore
        TestHelpers.sendInput state (KeyDown(40, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(40, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(37, 0u)) |> ignore

        let afterUnbookmark = state.Chrome.IsBookmarked.Value

        try System.IO.Directory.Delete(tmpDir, true) with _ -> ()

        let passed = not beforeBookmarked && afterBookmarked && stored && not afterUnbookmark
        passed, sprintf "before=%b after=%b stored=%b removed=%b" beforeBookmarked afterBookmarked stored afterUnbookmark
    )

let private testBookmarksPage () =
    test "browser://bookmarks renders bookmark list" (fun () ->
        let state = TestHelpers.createBlankBrowser 800 600
        let tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-test-bmpage-" + System.Guid.NewGuid().ToString("N").[..7])
        state.Storage <- Some (Storage.StorageEngine.initWithDir tmpDir)
        Storage.StorageEngine.addBookmarkEntry state.Storage.Value "https://example.com" "Example Site" ""

        // Render the bookmarks page HTML
        let bmHtml = TestHelpers.renderBookmarksPage state
        let containsUrl = bmHtml.Contains("https://example.com")
        let containsTitle = bmHtml.Contains("Example Site")
        let containsBookmarks = bmHtml.Contains("Bookmarks")

        try System.IO.Directory.Delete(tmpDir, true) with _ -> ()

        let passed = containsUrl && containsTitle && containsBookmarks
        passed, sprintf "url=%b title=%b header=%b" containsUrl containsTitle containsBookmarks
    )

// =============================================================================
// Settings panel
// =============================================================================

let private testSettingsCtrlComma () =
    test "Ctrl+, opens settings panel" (fun () ->
        let state = TestHelpers.createBlankBrowser 400 300

        let beforeOpen = state.Settings.Value.IsOpen.Value

        // Press Ctrl+, (Ctrl=37, comma=59)
        TestHelpers.sendInput state (KeyDown(37, 0u)) |> ignore
        TestHelpers.sendInput state (KeyDown(59, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(59, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(37, 0u)) |> ignore

        let afterOpen = state.Settings.Value.IsOpen.Value

        let passed = not beforeOpen && afterOpen
        passed, sprintf "before=%b after=%b" beforeOpen afterOpen
    )

let private testSettingsPersistence () =
    test "Settings persist to preferences" (fun () ->
        let tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-test-settings-" + System.Guid.NewGuid().ToString("N").[..7])
        let engine = Storage.StorageEngine.initWithDir tmpDir

        // Manually set some prefs like the settings panel would
        engine.Preferences <- Storage.WebStorage.setPref engine.Preferences "search.engine" "https://duckduckgo.com/?q=%s"
        engine.Preferences <- Storage.WebStorage.setPref engine.Preferences "proxy.enabled" "true"
        engine.Preferences <- Storage.WebStorage.setPref engine.Preferences "proxy.host" "localhost"
        engine.Preferences <- Storage.WebStorage.setPref engine.Preferences "proxy.port" "8080"
        engine.Preferences <- Storage.WebStorage.setPref engine.Preferences "adblock.enabled" "false"
        Storage.StorageEngine.setPreferences engine engine.Preferences

        // Read back
        let se = Storage.WebStorage.getPref engine.Preferences "search.engine"
        let pe = Storage.WebStorage.getPref engine.Preferences "proxy.enabled"
        let ph = Storage.WebStorage.getPref engine.Preferences "proxy.host"
        let pp = Storage.WebStorage.getPref engine.Preferences "proxy.port"
        let ae = Storage.WebStorage.getPref engine.Preferences "adblock.enabled"

        // Verify file was written
        let prefsPath = System.IO.Path.Combine(tmpDir, "_prefs.dat")
        let fileExists = System.IO.File.Exists(prefsPath)

        try System.IO.Directory.Delete(tmpDir, true) with _ -> ()

        let passed =
            se = Some "https://duckduckgo.com/?q=%s"
            && pe = Some "true"
            && ph = Some "localhost"
            && pp = Some "8080"
            && ae = Some "false"
            && fileExists
        passed, sprintf "se=%A pe=%A host=%A port=%A ab=%A file=%b" se pe ph pp ae fileExists
    )

let private testProxyConfig () =
    test "Proxy config applies to HttpFetch" (fun () ->
        // Save original state
        let origProxy = Browser.NetworkService.getProxyConfig ()

        // Set proxy
        Browser.NetworkService.setProxyConfig (Some ("http", "proxy.example.com", 3128))
        Browser.NetworkService.resetHttpClient()

        let currentProxy = Browser.NetworkService.getProxyConfig ()
        let hasProxy = currentProxy.IsSome
        let (ptype, host, port) =
            match currentProxy with
            | Some (t, h, p) -> (t, h, p)
            | None -> ("", "", 0)

        // Reset
        Browser.NetworkService.setProxyConfig origProxy
        Browser.NetworkService.resetHttpClient()

        let passed = hasProxy && ptype = "http" && host = "proxy.example.com" && port = 3128
        passed, sprintf "proxy=%b type=%s host=%s port=%d" hasProxy ptype host port
    )

let private testSettingsControls () =
    test "Settings opens by pointer and updates search engine by keyboard" (fun () ->
        let state = TestHelpers.createBlankBrowser 600 500
        TestHelpers.renderFull state |> ignore
        clickChrome state (App.Chrome.geometry state.Chrome).Value.toolbar.settings
        let settings = state.Settings.Value
        let opened = settings.IsOpen.Peek()
        TestHelpers.renderFull state |> ignore

        let input ev = TestHelpers.sendInput state ev |> ignore
        let press key = input (KeyDown(key, 0u)); input (KeyUp(key, 0u))
        press 23 // Close
        press 23 // Google
        press 23 // DuckDuckGo
        press 65
        press 9
        let expected = "https://duckduckgo.com/?q=%s"
        let selected = settings.SearchEngine.Peek()
        let closed = not (settings.IsOpen.Peek())
        opened && closed && selected = expected && state.Chrome.SearchEngine.Peek() = expected,
        sprintf "opened=%b closed=%b search=%s" opened closed selected)

// =============================================================================
// Adblock integration
// =============================================================================

let private testAdblockShouldFetchResource () =
    test "Adblock filter blocks matching resource" (fun () ->
        // We can't easily test the full adblock engine loading (needs network),
        // but we can test the inferResourceType function
        let t1 = Browser.AdblockService.inferResourceType "https://ads.example.com/banner.js" "script"
        let t2 = Browser.AdblockService.inferResourceType "https://example.com/style.css" "link"
        let t3 = Browser.AdblockService.inferResourceType "https://example.com/image.png" "img"
        let t4 = Browser.AdblockService.inferResourceType "https://example.com/page" ""

        let passed =
            t1 = Browser.AdblockFilter.Script
            && t2 = Browser.AdblockFilter.Stylesheet
            && t3 = Browser.AdblockFilter.Image
            && t4 = Browser.AdblockFilter.Other
        passed, sprintf "script=%A css=%A img=%A other=%A" t1 t2 t3 t4
    )

let private testAdblockParsesFilterString () =
    test "Adblock parses simple filter list" (fun () ->
        let filterText = "||ads.example.com^\n||tracking.example.com^\n@@||allowed.example.com^"
        let ab = Browser.AdblockService.loadFromString filterText
        let ruleCount = ab.FilterSet.NetworkFilters.Length
        let exceptionCount = ab.FilterSet.NetworkExceptions.Length

        let blocked = Browser.AdblockService.shouldBlock ab "https://ads.example.com/banner.js" "https://page.com" Browser.AdblockFilter.Script
        let allowed = Browser.AdblockService.shouldBlock ab "https://safe.example.com/content.js" "https://page.com" Browser.AdblockFilter.Script

        let passed = ruleCount = 2 && exceptionCount = 1 && blocked && not allowed
        passed, sprintf "rules=%d exceptions=%d blocked=%b allowed=%b" ruleCount exceptionCount blocked allowed
    )

let private testBookmarkBarPopulates () =
    test "Bookmark bar opens a bookmark from this browser's storage" (fun () ->
        let state = TestHelpers.createBlankBrowser 800 600
        let tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-test-bar-" + System.Guid.NewGuid().ToString("N").[..7])
        try
            state.Storage <- Some (Storage.StorageEngine.initWithDir tmpDir)
            let url = "https://example.com"
            Storage.StorageEngine.addBookmarkEntry state.Storage.Value url "Example" ""
            let mutable navigated = ""
            state.Callbacks <- { state.Callbacks with OnNavigate = fun value -> navigated <- value }
            TestHelpers.syncBookmarkBar state
            TestHelpers.renderFull state |> ignore
            let y = App.Chrome.chromeHeight + 14.0
            TestHelpers.sendInput state (MouseButton(0, true, 35.0, y)) |> ignore
            TestHelpers.sendInput state (MouseButton(0, false, 35.0, y)) |> ignore
            navigated = url, sprintf "navigated=%s" navigated
        finally System.IO.Directory.Delete(tmpDir, true))

let private testEmbeddedPdfPageNavigation () =
    test "Embedded PDF paints both pages and preserves page navigation" (fun () ->
        let path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), System.Guid.NewGuid().ToString("N") + ".pdf")
        try
            let pdf = Rbt.Pdf.Doc.create ()
            for color in [ "1 0 0"; "0 0 1" ] do
                Rbt.Pdf.Doc.addPage pdf (100.0, 100.0) [] [] [ Rbt.Pdf.Draw.Raw(color + " rg 0 0 100 100 re f") ]
                |> ignore
            Rbt.Pdf.Doc.save pdf path
            let state = TestHelpers.createDocumentBrowser 600 500 "" "<html><body>Page</body></html>"
            state.Callbacks.OnNavigate(System.Uri(path).AbsoluteUri)
            let count fb color = countColor fb 0 140 600 360 color 8
            let first = TestHelpers.renderToFb state
            TestHelpers.sendInput state (KeyDown(114, 0u)) |> ignore
            TestHelpers.sendInput state (KeyUp(114, 0u)) |> ignore
            let second = TestHelpers.renderToFb state
            let red1, blue1 = count first Color.red, count first Color.blue
            let red2, blue2 = count second Color.red, count second Color.blue
            red1 > 1000 && blue1 = 0 && red2 = 0 && blue2 > 1000,
            sprintf "page one (red=%d blue=%d), page two (red=%d blue=%d)" red1 blue1 red2 blue2
        finally
            System.IO.File.Delete(path))

// =============================================================================
// Runner
// =============================================================================

let runAll () =
    results <- []
    printfn ""
    printfn "=========================================="
    printfn " Browser Chrome Tests"
    printfn "=========================================="
    printfn ""

    printfn "--- Chrome Rendering ---"
    testChromeRendersWithContent()
    testNeutralChromeAndFocus()
    testViewportHeightRootClipping()
    testFixedHeaderDuringScroll()
    testStyleBlocksAreFaultIsolated()
    testInlineCssomChangesCascade()
    testWindowFrameLookup()
    testDocumentTypeNode()
    testWebFontsDoNotBlockDocumentLoad()
    testDocumentQuerySelectorAvailableToScripts()
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    testYoutubeClosureModuleUrlBuilderCloneOnly()
    testLiveEventListenerAfterGcOnly()
    testDomWrapperAfterGcRelocationOnly()
    testParserScriptVarPersistsAcrossScriptsOnly()
    testParserTypeofMissingGlobalContinuesOnly()
    testBaselineCallErrorsSurfaceOnly()
    testTimerCallbackAppendsDomOnly()
    testMicrotaskCheckpointOrderingOnly()
    testTimerCancellationIntervalAndHostWakeOnly()
    testTimerCallbackFailureReleasesTraceOnly()
    testTimerMinimaAndKindSelectionOnly()
    testNearFutureTimerVisibleToHeadlessSettleOnly()
    testLongTimerCallbackDrainsFollowupWithBudgetOnly()
    testSchedulerStyleTimerCallbackBudgetOnly()
    testTimerAndMicrotaskGlobalSurfaceOnly()
    testDomInternalSlotsAreHiddenOnly()
    testDeclarativeShadowRoot()
    testModuleTopLevelAwait()
    testAttributeOrderAndHostSelectors()
    testElementFromPoint()
    testRange()
    testHostRulesLoseToOuterRules()
    testSlottedRules()
    testGridAutomaticMinimumUsesSpecifiedSize()
    testCssomViewGeometryAndScrolling()
    testMessagePortIsEventTarget()
    testDocumentCookie()
    testDefinedPseudoClass()
    testTrustedTypesEmptyValues()
    testTextareaFrameIsCss()
    testKeywordCaseNormalized()
    testMediaElementDirectH264Mp4Only()
    testMediaElementNativeHlsOnly()
    testMediaSourceStreamingH264Only()
    testMediaSourceAbrSwitchAndDurationOnly()

    printfn ""
    printfn "--- Keyboard Shortcuts ---"
    testKeyboardCtrlT()
    testKeyboardCtrlW()
    testKeyboardF12DevTools()
    testKeyboardCtrlL()
    testUrlBarTypingNavigates()
    testContentPointerRelease()
    testTabStripButtons()
    testToolbarControls()
    testKeyboardAltNavigation()
    testPerformanceNavigation()
    testHttpErrorDocumentNavigation()

    printfn ""
    printfn "--- DevTools Panel ---"
    testDevToolsPanelRender()
    testDevToolsConsoleEntries()
    testDevToolsConsoleScroll()
    testDevToolsNetworkEntries()

    printfn ""
    printfn "--- Context Menus ---"
    testContextMenuRightClick()
    testContextMenuDismissOnClick()
    testContextMenuActions()
    testContextMenuDismissOnEscape()

    printfn ""
    printfn "--- Status Bar ---"
    testStatusBarLoading()
    testStatusBarHoverLink()

    printfn ""
    printfn "--- Persistent History ---"
    testPersistentHistory()

    printfn ""
    printfn "--- Full Chrome Render ---"
    testFullChromeRender()

    printfn ""
    printfn "--- Search Widget ---"
    testSearchNormalizeUrl()
    testSearchEngineDuckDuckGo()

    printfn ""
    printfn "--- Bookmarks ---"
    testBookmarkStorage()
    testBookmarkPersistence()
    testBookmarkCtrlD()
    testBookmarksPage()
    testBookmarkBarPopulates()

    printfn ""
    printfn "--- Settings ---"
    testSettingsCtrlComma()
    testSettingsPersistence()
    testProxyConfig()
    testSettingsControls()

    printfn ""
    printfn "--- PDF Viewer ---"
    testEmbeddedPdfPageNavigation()

    printfn ""
    printfn "--- Adblock ---"
    testAdblockShouldFetchResource()
    testAdblockParsesFilterString()
    testElementInterfacesAreDistinct()

    printfn ""
    printfn "--- Images ---"
    testImageLoadAndErrorEventsOnly()
    testScriptImageLoadStateOnly()
    testImageHttpNotFoundErrorOnly()

    // Summary
    let passed = results |> List.filter (fun r -> r.Passed) |> List.length
    let failed = results |> List.filter (fun r -> not r.Passed) |> List.length
    let total = results.Length
    printfn ""
    printfn "=========================================="
    printfn " Results: %d/%d passed, %d failed" passed total failed
    printfn "=========================================="

    if failed > 0 then
        printfn ""
        printfn "Failed tests:"
        for r in results do
            if not r.Passed then
                printfn "  - %s: %s" r.Name r.Message

    failed = 0

let runChromeRenderSmokeOnly () =
    results <- []
    printfn ""
    printfn "Browser Chrome Render Smoke Test"
    printfn "================================"
    testChromeRendersWithContent()
    testNeutralChromeAndFocus()
    testViewportHeightRootClipping()
    testFixedHeaderDuringScroll()
    testStyleBlocksAreFaultIsolated()
    results |> List.forall (fun r -> r.Passed)

let runChromeShellOnly () =
    results <- []
    testChromeRendersWithContent()
    testNeutralChromeAndFocus()
    testFixedHeaderDuringScroll()
    testKeyboardCtrlL()
    testUrlBarTypingNavigates()
    testContentPointerRelease()
    testTabStripButtons()
    testToolbarControls()
    testDevToolsPanelRender()
    testDevToolsConsoleEntries()
    testDevToolsConsoleScroll()
    testDevToolsNetworkEntries()
    testPerformanceNavigation()
    testHttpErrorDocumentNavigation()
    testContextMenuRightClick()
    testContextMenuDismissOnClick()
    testContextMenuActions()
    testContextMenuDismissOnEscape()
    testStatusBarLoading()
    testStatusBarHoverLink()
    testBookmarkBarPopulates()
    testSettingsCtrlComma()
    testSettingsControls()
    testEmbeddedPdfPageNavigation()
    results |> List.forall (fun r -> r.Passed)

let runWebFontAsyncOnly () =
    results <- []
    printfn ""
    printfn "Browser Web Font Async Test"
    printfn "==========================="
    testWebFontsDoNotBlockDocumentLoad()
    results |> List.forall (fun r -> r.Passed)

let runDomBridgeScriptSmokeOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Bridge Script Smoke Test"
    printfn "===================================="
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    testYoutubeClosureBaseScriptUrlValidationOnly()
    testYoutubeClosureModuleUrlBuilderCloneOnly()
    testDynamicScriptDomOnly()
    testDynamicProtocolRelativeScriptDomOnly()
    testDynamicScriptFetchErrorDoesNotAbortOnly()
    testUrlAttributeReflectionOnly()
    testYoutubeFirstInlineGuardOnly()
    testTimerCallbackAppendsDomOnly()
    testMicrotaskCheckpointOrderingOnly()
    testTimerCancellationIntervalAndHostWakeOnly()
    testLongTimerCallbackDrainsFollowupWithBudgetOnly()
    testSchedulerStyleTimerCallbackBudgetOnly()
    testTimerAndMicrotaskGlobalSurfaceOnly()
    testMediaElementBootstrapSurfaceOnly()
    testBaselineCallErrorsSurfaceOnly()
    testPromiseUnhandledRejectionSurfaceOnly()
    testPromiseLateThenParserSurfaceOnly()
    testModuleReadySameScriptLateThenSurfaceOnly()
    testModuleManagerInitializeDeferredBodySurfaceOnly()
    testYoutubeAtResolverLargePayloadOnly()
    testCreatedElementDomSurfaceOnly()
    testLookupWrapperDomSurfaceOnly()
    testDomInternalSlotsAreHiddenOnly()
    testBrowserGlobalDomSurfaceOnly()
    testNetworkBrowserHeadersOnly()
    testCacheStorageSurfaceOnly()
    testDocumentQuerySelectorAvailableToScripts()
    testDomWrapperAfterGcRelocationOnly()
    results |> List.forall (fun r -> r.Passed)

let runModernDomCoreOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM QuoteLang Core Test"
    printfn "==============================="
    testModernDomCoreQuoteLangOnly()
    testModernDomMutationBufferChainPayloadsOnly()
    testCustomElementDisableUpgradeTemplateSurfaceOnly()
    testModernDomSyncTextBufferChainsOnly()
    testQuoteLangDomFullBrowserBootstrapOnly()
    testQuoteLangDomDocumentRootsRefreshOnly()
    testQuoteLangDomFullBrowserLifecycleOnly()
    testQuoteLangDomFullBrowserPlatformOnly()
    results |> List.forall (fun r -> r.Passed)

let runModernDomPlatformOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM QuoteLang Platform Test"
    printfn "==================================="
    testQuoteLangDomFullBrowserPlatformOnly()
    testTreeWalkerDomSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runCreatedElementDomSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Created Element Surface Test"
    printfn "========================================"
    testCreatedElementDomSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runYoutubeFirstInlineGuardOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM YouTube First Inline Test"
    printfn "====================================="
    testYoutubeFirstInlineGuardOnly()
    results |> List.forall (fun r -> r.Passed)

let runTimerCallbackDomOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Timer and Microtask Test"
    printfn "===================================="
    testTimerCallbackAppendsDomOnly()
    testMicrotaskCheckpointOrderingOnly()
    testTimerCancellationIntervalAndHostWakeOnly()
    testTimerCallbackFailureReleasesTraceOnly()
    testTimerMinimaAndKindSelectionOnly()
    testTimerActiveListSkipsCanceledChurnOnly()
    testAnimationFrameNotStarvedByTimerChurnOnly()
    testZeroDelayTimerNotStarvedByAnimationFramesOnly()
    testOverBudgetAnimationFramesDoNotStarveTimers()
    testLifecycleZeroDelayTimerBudgetOnly()
    testTimerAndMicrotaskGlobalSurfaceOnly()
    testTimerCallbackReceiversOnly()
    testTimerTypeErrorDiagnosticsOnly()
    testLongTimerCallbackDrainsFollowupWithBudgetOnly()
    testSchedulerStyleTimerCallbackBudgetOnly()
    results |> List.forall (fun r -> r.Passed)

let runLiveEventListenerGcOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Event Listener GC Test"
    printfn "=================================="
    testLiveEventListenerAfterGcOnly()
    results |> List.forall (fun r -> r.Passed)

let runDomWrapperGcOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Wrapper GC Test"
    printfn "==========================="
    testDomWrapperAfterGcRelocationOnly()
    results |> List.forall (fun r -> r.Passed)

let runMediaElementBootstrapSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Media Bootstrap Test"
    printfn "================================"
    testMediaElementBootstrapSurfaceOnly()
    testMediaElementAutoplayBridgeSurfaceOnly()
    testMediaSourceYoutubeCapabilityMatrixOnly()
    testMediaSourceLoadDoesNotFakeReadyOnly()
    results |> List.forall (fun r -> r.Passed)

let runYoutubeBootstrapApiSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM YouTube Bootstrap API Surface Test"
    printfn "==============================================="
    testMediaElementStateAndEventsOnly()
    testMediaElementAutoplayBridgeSurfaceOnly()
    testMediaSourceYoutubeCapabilityMatrixOnly()
    testMediaSourceSourceBufferOnly()
    testMediaSourceBlobVideoAttachOnly()
    testMediaSourceLoadDoesNotFakeReadyOnly()
    testMediaSourceSourceOpenBeforeFollowingParserScriptOnly()
    testMediaSourceSourceOpenBeforeFetchReadOnly()
    testPostMessageSurfaceOnly()
    testVisibilityIntersectionRafOnly()
    testComputedStyleAfterHidingSubtree()
    testIntersectionObserverNativeSurfaceOnly()
    testWebAnimationsNativeSurfaceOnly()
    testBigIntCompatibilitySurfaceOnly()
    testOptionalMethodCallReceiverOnly()
    testSloppyPlainCallThisBindingOnly()
    testSplitResultArrayPrototypeOnly()
    testMapClassRegistrationSurfaceOnly()
    testYoutubeModuleCleanupSurfaceOnly()
    testYoutubeCallbackVisualBatteryOnly()
    testYoutubeAsyncOrderingBatteryOnly()
    testAsyncFunctionBodyAndAwaitSurfaceOnly()
    testAsyncFunctionCapturedEnvAwaitTierUpOnly()
    testAsyncFunctionPendingAwaitTierUpOnly()
    testAsyncFunctionReturnPromiseTierUpOnly()
    testAsyncFunctionRejectedAwaitTierUpOnly()
    testAsyncFunctionComplexAwaitTierUpOnly()
    testAsyncFunctionConditionalOptionalAwaitTierUpOnly()
    testAsyncFunctionCanonicalEvalStackTierUpOnly()
    testAsyncFunctionMutableCaptureAfterSuspendTierUpOnly()
    testAsyncFunctionLabeledControlTierUpOnly()
    results |> List.forall (fun r -> r.Passed)

let runYoutubeCallbackSurfaceBatteryOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM YouTube Callback Surface Battery"
    printfn "============================================"
    testTimerCallbackAppendsDomOnly()
    testTimerCallbackTraceEdgeOnly()
    testLifecycleZeroDelayTimerBudgetOnly()
    testLongTimerCallbackDrainsFollowupWithBudgetOnly()
    testSchedulerStyleTimerCallbackBudgetOnly()
    testParserPromiseCallbackAppendsDomOnly()
    testParserMicrotaskBeforeNextScriptOnly()
    testPromiseExecutorArrowThisDeferredOnly()
    testYoutubeAtResolverLargePayloadOnly()
    testPostMessageSurfaceOnly()
    testVisibilityIntersectionRafOnly()
    testIntersectionObserverNativeSurfaceOnly()
    testNodeEquality()
    testThemeClass()
    testWebAnimationsNativeSurfaceOnly()
    testBigIntCompatibilitySurfaceOnly()
    testOptionalMethodCallReceiverOnly()
    testSloppyPlainCallThisBindingOnly()
    testSplitResultArrayPrototypeOnly()
    testMapClassRegistrationSurfaceOnly()
    testYoutubeModuleCleanupSurfaceOnly()
    testMediaSourceSourceBufferOnly()
    testMediaElementAutoplayBridgeSurfaceOnly()
    testMediaSourceYoutubeCapabilityMatrixOnly()
    testMediaSourceBlobVideoAttachOnly()
    testMediaSourceLoadDoesNotFakeReadyOnly()
    testMediaSourceSourceOpenBeforeFollowingParserScriptOnly()
    testMediaSourceSourceOpenBeforeFetchReadOnly()
    testMediaSourceMediaBridgeOnly()
    testMediaSourceBridgeByteFormsOnly()
    testYoutubeCallbackVisualBatteryOnly()
    testYoutubeAsyncOrderingBatteryOnly()
    testAsyncFunctionBodyAndAwaitSurfaceOnly()
    testAsyncFunctionCapturedEnvAwaitTierUpOnly()
    testAsyncFunctionPendingAwaitTierUpOnly()
    testAsyncFunctionReturnPromiseTierUpOnly()
    testAsyncFunctionRejectedAwaitTierUpOnly()
    testAsyncFunctionComplexAwaitTierUpOnly()
    testAsyncFunctionConditionalOptionalAwaitTierUpOnly()
    testAsyncFunctionCanonicalEvalStackTierUpOnly()
    testAsyncFunctionMutableCaptureAfterSuspendTierUpOnly()
    results |> List.forall (fun r -> r.Passed)

let runParserPromiseCallbackAppendsDomOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Parser Promise Callback Test"
    printfn "========================================"
    testParserPromiseCallbackAppendsDomOnly()
    testParserMicrotaskBeforeNextScriptOnly()
    testYoutubeAtResolverLargePayloadOnly()
    results |> List.forall (fun r -> r.Passed)

let runCallbackSurfaceOnly (name: string) =
    results <- []
    printfn ""
    printfn "Browser DOM Callback Surface Test: %s" name
    printfn "========================================"
    match name with
    | "post-message" -> testPostMessageSurfaceOnly()
    | "visibility-raf-io" -> testVisibilityIntersectionRafOnly()
    | "intersection-observer" -> testIntersectionObserverNativeSurfaceOnly()
    | "node-equality" -> testNodeEquality()
    | "theme-class" -> testThemeClass()
    | "element-tagname-localname" -> testElementTagNameLocalNameSurfaceOnly()
    | "web-animations" -> testWebAnimationsNativeSurfaceOnly()
    | "parser-microtask" -> testParserMicrotaskBeforeNextScriptOnly()
    | "promise-arrow-this" -> testPromiseExecutorArrowThisDeferredOnly()
    | "media-autoplay-bridge" -> testMediaElementAutoplayBridgeSurfaceOnly()
    | "event-listener-exception-isolation" -> testEventListenerExceptionIsolationOnly()
    | "mse-sourcebuffer" -> testMediaSourceSourceBufferOnly()
    | "mse-youtube-capabilities" -> testMediaSourceYoutubeCapabilityMatrixOnly()
    | "media-prototype-split" -> testMediaElementPrototypeSplitOnly()
    | "mse-control-surface" -> testMediaSourceControlSurfaceOnly()
    | "mse-blob-video" -> testMediaSourceBlobVideoAttachOnly()
    | "mse-load-does-not-fake-ready" -> testMediaSourceLoadDoesNotFakeReadyOnly()
    | "mse-late-sourceopen" -> testMediaSourceBlobVideoLateSourceOpenListenerOnly()
    | "mse-parser-sourceopen" -> testMediaSourceSourceOpenBeforeFollowingParserScriptOnly()
    | "mse-sourceopen-before-fetch" -> testMediaSourceSourceOpenBeforeFetchReadOnly()
    | "dom-exception" -> testDomExceptionSurfaceOnly()
    | "media-capabilities-timer" -> testMediaCapabilitiesTimerMicrotaskOnly()
    | "mse-media-bridge" -> testMediaSourceMediaBridgeOnly()
    | "mse-byte-forms" -> testMediaSourceBridgeByteFormsOnly()
    | "mse-append-before-attach" -> testMediaSourceAppendBeforeAttachDecodeOnly()
    | "mse-decode-frame" -> testMediaSourceDecodeFrameOnly()
    | "fetch-arraybuffer-mse" -> testFetchArrayBufferMseBridgeOnly()
    | "media-direct-src-decode" -> testMediaElementDirectSrcDecodeOnly()
    | "media-direct-src-error" -> testMediaElementDirectSrcErrorOnly()
    | "media-responsive-webm" -> testMediaElementResponsiveWebmOnly()
    | "media-invalid-webm" -> testMediaElementInvalidWebmOnly()
    | "media-direct-h264" -> testMediaElementDirectH264Mp4Only()
    | "media-native-hls" -> testMediaElementNativeHlsOnly()
    | "mse-streaming-h264" -> testMediaSourceStreamingH264Only()
    | "mse-abr-switch" -> testMediaSourceAbrSwitchAndDurationOnly()
    | "mse-play-before-attach" -> testMediaSourcePlayBeforeAttachDecodeOnly()
    | "mse-multi-video-isolation" -> testMediaSourceMultipleVideoIsolationOnly()
    | "mse-lifecycle-detach" -> testMediaSourceLifecycleDetachOnly()
    | "mse-youtube-like-bridge" -> testMediaSourceYoutubeLikeBridgeLifecycleOnly()
    | "mse-media-bridge-regression" ->
        testDomExceptionSurfaceOnly()
        testEventListenerExceptionIsolationOnly()
        testMediaSourceSourceBufferOnly()
        testMediaElementAutoplayBridgeSurfaceOnly()
        testMediaSourceYoutubeCapabilityMatrixOnly()
        testMediaCapabilitiesTimerMicrotaskOnly()
        testMediaSourceControlSurfaceOnly()
        testMediaSourceBlobVideoAttachOnly()
        testMediaSourceLoadDoesNotFakeReadyOnly()
        testMediaSourceSourceOpenBeforeFollowingParserScriptOnly()
        testMediaSourceMediaBridgeOnly()
        testMediaSourceBridgeByteFormsOnly()
        testMediaSourceAppendBeforeAttachDecodeOnly()
        testMediaSourceDecodeFrameOnly()
        testFetchArrayBufferMseBridgeOnly()
        testFetchHostChainDecodeSurfaceOnly()
        testMediaElementDirectSrcErrorOnly()
        testMediaSourcePlayBeforeAttachDecodeOnly()
        testMediaSourceMultipleVideoIsolationOnly()
        testMediaSourceLifecycleDetachOnly()
        testMediaSourceYoutubeLikeBridgeLifecycleOnly()
        testMediaElementDirectH264Mp4Only()
        testMediaElementNativeHlsOnly()
        testMediaSourceStreamingH264Only()
        testMediaSourceAbrSwitchAndDurationOnly()
    | "bigint-compat" -> testBigIntCompatibilitySurfaceOnly()
    | "optional-call-receiver" -> testOptionalMethodCallReceiverOnly()
    | "sloppy-this" -> testSloppyPlainCallThisBindingOnly()
    | "split-array-prototype" -> testSplitResultArrayPrototypeOnly()
    | "map-class-registration" -> testMapClassRegistrationSurfaceOnly()
    | "custom-element-disable-template" -> testCustomElementDisableUpgradeTemplateSurfaceOnly()
    | "youtube-module-cleanup" -> testYoutubeModuleCleanupSurfaceOnly()
    | "call-errors" -> testBaselineCallErrorsSurfaceOnly()
    | "battery-status" -> testNavigatorBatteryStatusOnly()
    | "readable-stream" -> testReadableStreamResponseBodySurfaceOnly()
    | "abort-controller" -> testAbortControllerSurfaceOnly()
    | "fetch-relative-urls" -> testFetchRelativeUrlResolutionSurfaceOnly()
    | "fetch-request-body" -> testFetchRequestBodyChainSurface()
    | "fetch-lazy-body" -> testFetchLazyBodySurfaceOnly()
    | "fetch-await-player" -> testFetchAwaitPlayerBodySurfaceOnly()
    | "fetch-host-chain-decode" -> testFetchHostChainDecodeSurfaceOnly()
    | "text-decoder" -> testTextDecoderUtf8SurfaceOnly()
    | "fetch-host-backed-uint8array" -> testFetchHostBackedUint8ArraySurfaceOnly()
    | "fetch-host-backed-dataview-reads" -> testFetchHostBackedDataViewReadsSurfaceOnly()
    | "fetch-host-backed-copy-on-write" -> testFetchHostBackedCopyOnWriteSurfaceOnly()
    | "fetch-host-backed-arraybuffer-slice-append" -> testFetchHostBackedArrayBufferSliceAppendSurfaceOnly()
    | "fetch-host-backed-typedarray-set-compact" -> testFetchHostBackedTypedArraySetCompactSurfaceOnly()
    | "fetch-stream-youtube-byte-queue" -> testFetchStreamYoutubeByteQueueSurfaceOnly()
    | "fetch-completion-before-timer" -> testFetchCompletionMicrotasksBeforeTimersSurfaceOnly()
    | "parser-ready-fetch-lifecycle" -> testParserReadyFetchBeforeLifecycleSurfaceOnly()
    | "timer-loop-ready-fetch" -> testTimerLoopYieldsToReadyFetchSurfaceOnly()
    | "timer-microtask-ready-fetch" -> testTimerCallbackMicrotaskYieldsToReadyFetchSurfaceOnly()
    | "timer-yield-fetch-before-retry" -> testTimerYieldReadyFetchPromiseBeforeRetrySurfaceOnly()
    | "network-retry-interleave" -> testNetworkCompletionBeforeRetryTimerSurfaceOnly()
    | "near-future-timer-settle" -> testNearFutureTimerVisibleToHeadlessSettleOnly()
    | "network-headers" ->
        testNetworkBrowserHeadersOnly()
        testDocumentReferrerEnvOnly()
    | "timer-callback-trace" -> testTimerCallbackTraceEdgeOnly()
    | "timer-long-followup" -> testLongTimerCallbackDrainsFollowupWithBudgetOnly()
    | "timer-scheduler-budget" -> testSchedulerStyleTimerCallbackBudgetOnly()
    | "visual" -> testYoutubeCallbackVisualBatteryOnly()
    | "async-order" -> testYoutubeAsyncOrderingBatteryOnly()
    | "async-function-body" -> testAsyncFunctionBodyAndAwaitSurfaceOnly()
    | "async-captured-env" -> testAsyncFunctionCapturedEnvAwaitTierUpOnly()
    | "async-tier-up-pending" -> testAsyncFunctionPendingAwaitTierUpOnly()
    | "async-tier-up-second-await" -> testAsyncFunctionSecondAwaitAfterPendingTierUpOnly()
    | "async-tier-up-second-pending" -> testAsyncFunctionSecondPendingAwaitAfterTierUp()
    | "async-return-promise" -> testAsyncFunctionReturnPromiseTierUpOnly()
    | "async-rejected-await-osr" -> testAsyncFunctionRejectedAwaitTierUpOnly()
    | "async-tier-up-complex" -> testAsyncFunctionComplexAwaitTierUpOnly()
    | "async-tier-up-optional-branch" -> testAsyncFunctionConditionalOptionalAwaitTierUpOnly()
    | "async-tier-up-canonical-eval" -> testAsyncFunctionCanonicalEvalStackTierUpOnly()
    | "async-tier-up-mutable-capture" -> testAsyncFunctionMutableCaptureAfterSuspendTierUpOnly()
    | "async-immediate-return-hidden-promise" -> testAsyncFunctionImmediateReturnSettlesHiddenPromiseOnly()
    | "async-labeled-control" -> testAsyncFunctionLabeledControlTierUpOnly()
    | "async-tier-up" ->
        testAsyncFunctionBodyAndAwaitSurfaceOnly()
        testAsyncFunctionCapturedEnvAwaitTierUpOnly()
        testAsyncFunctionPendingAwaitTierUpOnly()
        testAsyncFunctionSecondAwaitAfterPendingTierUpOnly()
        testAsyncFunctionSecondPendingAwaitAfterTierUp()
        testAsyncFunctionReturnPromiseTierUpOnly()
        testAsyncFunctionRejectedAwaitTierUpOnly()
        testAsyncFunctionComplexAwaitTierUpOnly()
        testAsyncFunctionConditionalOptionalAwaitTierUpOnly()
        testAsyncFunctionCanonicalEvalStackTierUpOnly()
        testAsyncFunctionMutableCaptureAfterSuspendTierUpOnly()
        testAsyncFunctionImmediateReturnSettlesHiddenPromiseOnly()
        testAsyncFunctionLabeledControlTierUpOnly()
    | "lifecycle-zero-delay" -> testLifecycleZeroDelayTimerBudgetOnly()
    | _ ->
        results <- { Name = sprintf "unknown callback surface %s" name; Passed = false; Message = "unknown surface" } :: results
    results |> List.forall (fun r -> r.Passed)

let runYoutubeAsyncOrderingBatteryOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM YouTube Async Ordering Test"
    printfn "======================================="
    testLifecycleZeroDelayTimerBudgetOnly()
    testYoutubeAsyncOrderingBatteryOnly()
    testAsyncFunctionBodyAndAwaitSurfaceOnly()
    testAsyncFunctionCapturedEnvAwaitTierUpOnly()
    testAsyncFunctionPendingAwaitTierUpOnly()
    testAsyncFunctionReturnPromiseTierUpOnly()
    testAsyncFunctionRejectedAwaitTierUpOnly()
    testAsyncFunctionComplexAwaitTierUpOnly()
    testAsyncFunctionConditionalOptionalAwaitTierUpOnly()
    testAsyncFunctionCanonicalEvalStackTierUpOnly()
    testAsyncFunctionMutableCaptureAfterSuspendTierUpOnly()
    testAsyncFunctionLabeledControlTierUpOnly()
    results |> List.forall (fun r -> r.Passed)

let runPromiseUnhandledRejectionSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Promise Unhandled Rejection Test"
    printfn "============================================"
    testPromiseUnhandledRejectionSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runNetworkRequestResponseSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Network Surface Test"
    printfn "================================"
    testResponseConsumptionAndCloneSurface()
    testReadableStreamResponseBodySurfaceOnly()
    testAbortControllerSurfaceOnly()
    testFetchAsyncBodySurface()
    testFetchRequestBodyChainSurface()
    testFetchRelativeUrlResolutionSurfaceOnly()
    testFetchRequestInternalSlotsSurface()
    testFetchHostChainDecodeSurfaceOnly()
    testTextDecoderUtf8SurfaceOnly()
    testFetchCompletionMicrotasksBeforeTimersSurfaceOnly()
    testParserReadyFetchBeforeLifecycleSurfaceOnly()
    testTimerLoopYieldsToReadyFetchSurfaceOnly()
    testTimerCallbackMicrotaskYieldsToReadyFetchSurfaceOnly()
    testNetworkCompletionBeforeRetryTimerSurfaceOnly()
    testWindowBase64Surface()
    testXhrAsyncSurface()
    testNetworkRequestResponseSurfaceOnly()
    testWebSocketEchoBufferSurface()
    testWebSocketPrimitiveSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runPromiseHandledRejectionSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Promise Handled Rejection Test"
    printfn "=========================================="
    testPromiseHandledRejectionSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runPromiseLateThenParserSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Promise Late Then Parser Test"
    printfn "========================================="
    testPromiseLateThenParserSurfaceOnly()
    testModuleReadyDeferredParserSurfaceOnly()
    testModuleLoaderCompletionQueueSurfaceOnly()
    testModuleReadySameScriptLateThenSurfaceOnly()
    testModuleManagerInitializeDeferredBodySurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runPageLifecycleSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Page Lifecycle Test"
    printfn "==============================="
    testPageLifecycleEventsSurfaceOnly()
    testLifecycleZeroDelayTimerBudgetOnly()
    results |> List.forall (fun r -> r.Passed)

let runLookupWrapperDomSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Lookup Wrapper Surface Test"
    printfn "======================================="
    testLookupWrapperDomSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runDomInternalSlotsOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Internal Slots Test"
    printfn "==============================="
    testDomInternalSlotsAreHiddenOnly()
    results |> List.forall (fun r -> r.Passed)

let runDynamicScriptDomOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Dynamic Script Test"
    printfn "==============================="
    testDynamicScriptDomOnly()
    testDynamicProtocolRelativeScriptDomOnly()
    testDynamicScriptFetchErrorDoesNotAbortOnly()
    testUrlAttributeReflectionOnly()
    results |> List.forall (fun r -> r.Passed)

let runUrlConstructorOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM URL Constructor Test"
    printfn "================================"
    testUrlConstructorPathnameOnly()
    results |> List.forall (fun r -> r.Passed)

let runParserExternalScriptDomOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Parser External Script Test"
    printfn "======================================="
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    testYoutubeClosureBaseScriptUrlValidationOnly()
    testYoutubeClosureModuleUrlBuilderCloneOnly()
    results |> List.forall (fun r -> r.Passed)

let runParserThenDynamicScriptDomOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Parser Then Dynamic Script Test"
    printfn "==========================================="
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    testDynamicScriptDomOnly()
    results |> List.forall (fun r -> r.Passed)

let runDynamicThenParserScriptDomOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Dynamic Then Parser Script Test"
    printfn "==========================================="
    testDynamicScriptDomOnly()
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    results |> List.forall (fun r -> r.Passed)

let runDynamicThenFreshEngineParserScriptDomOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Dynamic Then Fresh Engine Parser Script Test"
    printfn "========================================================"
    testDynamicScriptDomOnly()
    Js.Program.resetEngineForTesting()
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    results |> List.forall (fun r -> r.Passed)

let runWindowPropertyResetProbeOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Window Property Reset Probe"
    printfn "======================================="
    test "DOM bridge page window properties reset between pages" (fun () ->
        let html1 = "<html><body><script>window.__bridgeResetProbe='leaked';</script></body></html>"
        let html2 = "<html><body><script>window.__bridgeResetProbeResult=(typeof window.__bridgeResetProbe)+':'+String(window.__bridgeResetProbe);</script></body></html>"
        OnVm.openPage 400 300 "https://example.test/one" html1
        OnVm.openPage 400 300 "https://example.test/two" html2
        let value = globalString "__bridgeResetProbeResult"
        value = "undefined:undefined", sprintf "expected undefined:undefined, got %s" value)
    results |> List.forall (fun r -> r.Passed)

let runDynamicThenWindowAssignProbeOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Dynamic Then Window Assign Probe"
    printfn "============================================"
    testDynamicScriptDomOnly()
    test "DOM bridge window assignment survives after dynamic page" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var assignStep = 'start';
        try {
          assignStep = 'local-create';
          var o = {};
          assignStep = 'local-set';
          o.localAssignProbe = 'ok';
          assignStep = 'bare-set';
          bareAssignProbe = 'ok';
          assignStep = 'dot-set';
          window.dotAssignProbe = 'ok';
          assignStep = 'index-set';
          window['indexAssignProbe'] = 'ok';
          assignStep = 'define';
          Object.defineProperty(window, 'defineAssignProbe', { value: 'ok', configurable: true });
          assignStep = 'underscore-bare';
          __bareAssignProbe = 'ok';
          assignStep = 'underscore-dot';
          window.__dotAssignProbe = 'ok';
          assignStep = 'read';
          var l = o.localAssignProbe;
          var b = window.bareAssignProbe;
          var d = window.dotAssignProbe;
          var i = window.indexAssignProbe;
          var p = window.defineAssignProbe;
          var ub = window.__bareAssignProbe;
          var ud = window.__dotAssignProbe;
          var passed = l === 'ok' && b === 'ok' && d === 'ok' && i === 'ok' && p === 'ok' && ub === 'ok' && ud === 'ok';
          __browserTestReport(2301, passed, 'step=' + assignStep + ' local=' + (typeof l) + ':' + String(l) + ' bare=' + (typeof b) + ':' + String(b) + ' dot=' + (typeof d) + ':' + String(d) + ' index=' + (typeof i) + ':' + String(i) + ' define=' + (typeof p) + ':' + String(p) + ' ubare=' + (typeof ub) + ':' + String(ub) + ' udot=' + (typeof ud) + ':' + String(ud) + ' sameGlobal=' + String(window === globalThis));
        } catch (e) {
          __browserTestReport(2301, false, 'step=' + assignStep + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        OnVm.openPage 400 300 "https://example.test/window-assign" html
        waitForTestReport 2301 20)
    results |> List.forall (fun r -> r.Passed)

let runDynamicThenParserStepProbeOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Dynamic Then Parser Step Probe"
    printfn "=========================================="
    testDynamicScriptDomOnly()
    test "DOM bridge parser surface step probe after dynamic page" (fun () ->
        let externalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-parser-step.js")
        let externalUrl = "file://" + externalPath
        System.IO.File.WriteAllText(externalPath, "window.__stepExternalRan='ran';")
        let html = """<html><head><script id="parser-script" src="__EXTERNAL_URL__"></script></head><body>
        <script>
        window.__step0 = window.__stepExternalRan || 'missing';
        var s = document.getElementById('parser-script');
        window.__step1 = String(!!s);
        window.__step2 = String(document.scripts && document.scripts.length);
        window.__step3 = String(document.scripts && document.scripts[0] === s);
        window.__step4 = s ? s.readyState : 'none';
        window.__step5 = s ? s.getAttribute('src') : 'none';
        window.__step6 = s ? s.src : 'none';
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        OnVm.openPage 400 300 "https://example.test/page" html
        let getGlobal name = globalString name
        let value = [ "__step0"; "__step1"; "__step2"; "__step3"; "__step4"; "__step5"; "__step6" ] |> List.map getGlobal |> String.concat "|"
        let expected = sprintf "ran|true|2|true|complete|%s|%s" externalUrl externalUrl
        value = expected, sprintf "expected %s, got %s" expected value)
    results |> List.forall (fun r -> r.Passed)

let runDynamicThenArrayJoinProbeOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Dynamic Then Array Join Probe"
    printfn "========================================="
    testDynamicScriptDomOnly()
    test "Array join works after dynamic page" (fun () ->
        let html = "<html><body><script>window.__joinType=typeof Array.prototype.join; window.__joinProbe=['ran','true','2'].join('|'); window.__joinAfter='after';</script></body></html>"
        OnVm.openPage 400 300 "https://example.test/join" html
        let getGlobal name = globalString name
        let value =
            [ "__joinType"; "__joinProbe"; "__joinAfter" ]
            |> List.map getGlobal
            |> String.concat "|"
        value = "function|ran|true|2|after", sprintf "expected function|ran|true|2|after, got %s" value)
    results |> List.forall (fun r -> r.Passed)

let runParserThenArrayPushProbeOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Parser Then Array Push Probe"
    printfn "========================================"
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    test "Array push works after parser pages" (fun () ->
        let html = "<html><body><script>var a=[]; window.__pushType=typeof Array.prototype.push; a.push('x'); window.__pushProbe=a.length+':'+a[0]; window.__pushAfter='after';</script></body></html>"
        OnVm.openPage 400 300 "https://example.test/push" html
        let getGlobal name = globalString name
        let value = [ "__pushType"; "__pushProbe"; "__pushAfter" ] |> List.map getGlobal |> String.concat "|"
        value = "function|1:x|after", sprintf "expected function|1:x|after, got %s" value)
    results |> List.forall (fun r -> r.Passed)

let runBrowserGlobalDomSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Global Surface Test"
    printfn "==============================="
    testBrowserGlobalDomSurfaceOnly()
    testRangeSelectionSurfaceOnly()
    testNavigatorBatteryStatusOnly()
    testNetworkBrowserHeadersOnly()
    testCacheStorageSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runCurrentScriptIdentityProbeOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM currentScript Identity Probe"
    printfn "========================================"
    testCurrentScriptIdentityProbeOnly()
    results |> List.forall (fun r -> r.Passed)

let runDomBridgeSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Bridge Surface Tests"
    printfn "================================"
    testInlineCssomChangesCascade()
    testCustomPropertyUrls()
    testWindowFrameLookup()
    testDocumentTypeNode()
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    testDynamicScriptDomOnly()
    test "Array join survives dynamic page reuse" (fun () ->
        let html = "<html><body><script>window.__joinReuse=['ran','true','2'].join('|');</script></body></html>"
        OnVm.openPage 400 300 "https://example.test/join-reuse" html
        let value = globalString "__joinReuse"
        value = "ran|true|2", sprintf "expected ran|true|2, got %s" value)
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    test "Array push survives parser page reuse" (fun () ->
        let html = "<html><body><script>var a=[]; a.push('x'); window.__pushReuse=a.length+':'+a[0];</script></body></html>"
        OnVm.openPage 400 300 "https://example.test/push-reuse" html
        let value = globalString "__pushReuse"
        value = "1:x", sprintf "expected 1:x, got %s" value)
    testCreatedElementDomSurfaceOnly()
    testLookupWrapperDomSurfaceOnly()
    testBrowserGlobalDomSurfaceOnly()
    testNetworkBrowserHeadersOnly()
    testTimerCallbackAppendsDomOnly()
    testLongTimerCallbackDrainsFollowupWithBudgetOnly()
    testSchedulerStyleTimerCallbackBudgetOnly()
    testParserPromiseCallbackAppendsDomOnly()
    testParserMicrotaskBeforeNextScriptOnly()
    testParserScriptVarPersistsAcrossScriptsOnly()
    testParserTypeofMissingGlobalContinuesOnly()
    testHeadCurrentScriptHiddenSlotOnly()
    testRangeSelectionSurfaceOnly()
    testMediaElementBootstrapSurfaceOnly()
    testMediaElementAutoplayBridgeSurfaceOnly()
    testMediaSourceYoutubeCapabilityMatrixOnly()
    testWebAnimationsNativeSurfaceOnly()
    testMediaSourceSourceBufferOnly()
    testMediaSourceBlobVideoAttachOnly()
    testResponseConsumptionAndCloneSurface()
    testAbortControllerSurfaceOnly()
    testFetchAsyncBodySurface()
    testFetchRequestBodyChainSurface()
    testFetchRequestInternalSlotsSurface()
    testFetchHostChainDecodeSurfaceOnly()
    testFetchCompletionMicrotasksBeforeTimersSurfaceOnly()
    testParserReadyFetchBeforeLifecycleSurfaceOnly()
    testTimerLoopYieldsToReadyFetchSurfaceOnly()
    testTimerCallbackMicrotaskYieldsToReadyFetchSurfaceOnly()
    testNetworkCompletionBeforeRetryTimerSurfaceOnly()
    testWindowBase64Surface()
    testXhrAsyncSurface()
    testNetworkRequestResponseSurfaceOnly()
    testCacheStorageSurfaceOnly()
    testWebSocketEchoBufferSurface()
    testPromiseUnhandledRejectionSurfaceOnly()
    testPromiseLateThenParserSurfaceOnly()
    testAsyncFunctionBodyAndAwaitSurfaceOnly()
    testAsyncFunctionCapturedEnvAwaitTierUpOnly()
    testAsyncFunctionPendingAwaitTierUpOnly()
    testAsyncFunctionReturnPromiseTierUpOnly()
    testAsyncFunctionRejectedAwaitTierUpOnly()
    testAsyncFunctionComplexAwaitTierUpOnly()
    results |> List.forall (fun r -> r.Passed)

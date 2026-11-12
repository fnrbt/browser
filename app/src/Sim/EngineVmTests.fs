/// Requires the build-time engine snapshot; runs through the production buffer boundary.
module App.Sim.EngineVmTests

let private runInteractions () =
    let check name expected actual =
        if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
    let source =
        """<!doctype html><html><head><style>
        body{margin:0;height:1200px;font-family:sans-serif}
        a{display:block;width:200px;height:40px;background:#112233}
        #first{position:absolute;left:40px;top:30px}
        #second{position:absolute;left:40px;top:110px}
        #fixed{position:fixed;left:300px;top:30px}
        #first:hover{background:#cc3300}
        #first:focus{background:#33cc00}
        #second:focus{background:#6633cc}
        #first:active{background:#dd88bb}
        #transformed{position:absolute;left:300px;top:180px;transform:translate(30px,0) scale(.5)}
        #target{position:absolute;top:600px}
        </style></head><body><div>
        <a href="/hidden" tabindex=1 style="display:none">Hidden</a>
        <a href="/invisible" tabindex=1 style="position:absolute;visibility:hidden">Invisible</a>
        <a id=first href="/one" tabindex=1>First link</a>
        <a id=second href="#target" tabindex=2>Second link</a>
        <a id=fixed href="/fixed" tabindex=-1>Fixed link</a>
        <a id=transformed href="/transformed" tabindex=-1>Transformed link</a>
        <div id=target>Target</div></div></body></html>"""
    let openDocument html =
        match App.EngineVm.tryOpenDocument("https://example.invalid/interaction", html) with
        | Ok document -> document
        | Error reason -> failwithf "Interaction document refused: %s" reason
    let first = openDocument source
    try
        let frame scroll = first.Tick(600.0, 300.0, 1.0, 0.0, scroll)
        let hasColor r g b (frame: App.EngineVm.Frame) =
            frame.Ops |> List.exists (function
                | Browser.DrawOp.SetFillColor color -> color.R = r && color.G = g && color.B = b
                | _ -> false)
        frame 0.0 |> ignore
        let move = first.Input(Browser.VmWire.PointerMove(50.0, 40.0))
        check "nested link hit" "https://example.invalid/one" move.HoveredLink
        check "hover invalidates layout" true move.LayoutDirty
        check "hover style rendered" true (frame 0.0 |> hasColor 204uy 51uy 0uy)
        first.Input(Browser.VmWire.PointerLeave) |> ignore
        check "leave clears hover style" false (frame 0.0 |> hasColor 204uy 51uy 0uy)
        first.Input(Browser.VmWire.KeyDown("Tab", false, false)) |> ignore
        check "keyboard focus style" true (frame 0.0 |> hasColor 51uy 204uy 0uy)
        first.Input(Browser.VmWire.KeyDown("Tab", false, false)) |> ignore
        check "second keyboard focus style" true (frame 0.0 |> hasColor 102uy 51uy 204uy)
        first.Input(Browser.VmWire.KeyDown("Tab", true, false)) |> ignore
        check "reverse focus activates first link" (Some "https://example.invalid/one")
            (first.Input(Browser.VmWire.KeyDown("Enter", false, false))).Navigate
        first.Input(Browser.VmWire.PointerDown(40.1, 40.0)) |> ignore
        first.Input(Browser.VmWire.PointerMove(239.0, 40.0)) |> ignore
        check "drag selection suppresses link activation" None
            (first.Input(Browser.VmWire.PointerUp(239.0, 40.0))).Navigate
        check "selection extracts text through ancestor nodes" (Some "First link")
            (first.Input(Browser.VmWire.CopySelection)).Clipboard
        let second = openDocument "<p>Other world</p>"
        try
            second.Tick(600.0, 300.0, 1.0, 0.0, 0.0) |> ignore
            Js.Compile.Compile.forceFullCollection() |> ignore
            check "focus survives world switch and full collection" (Some "https://example.invalid/one")
                (first.Input(Browser.VmWire.KeyDown("Enter", false, false))).Navigate
            check "selection survives world switch and full collection" (Some "First link")
                (first.Input(Browser.VmWire.CopySelection)).Clipboard
        finally second.Dispose()
        first.Input(Browser.VmWire.Blur) |> ignore
        check "blur clears focus style" false (frame 0.0 |> hasColor 51uy 204uy 0uy)
        first.Input(Browser.VmWire.PointerDown(50.0, 40.0)) |> ignore
        check "text hit activates ancestor link style" true (frame 0.0 |> hasColor 221uy 136uy 187uy)
        check "outside release does not activate link" None
            (first.Input(Browser.VmWire.PointerUp(590.0, 290.0))).Navigate
        check "outside release clears active style" false (frame 0.0 |> hasColor 221uy 136uy 187uy)
        first.Input(Browser.VmWire.PointerDown(50.0, 40.0)) |> ignore
        check "same-target release activates link" (Some "https://example.invalid/one")
            (first.Input(Browser.VmWire.PointerUp(50.0, 40.0))).Navigate
        first.Input(Browser.VmWire.Blur) |> ignore
        frame 0.0 |> ignore
        check "transformed link hit uses painted coordinates" "https://example.invalid/transformed"
            (first.Input(Browser.VmWire.LinkAt(410.0, 200.0))).HoveredLink
        check "untransformed location does not hit moved link" ""
            (first.Input(Browser.VmWire.LinkAt(305.0, 190.0))).HoveredLink
        frame 100.0 |> ignore
        check "scrolled link hit uses viewport coordinates" "#target"
            (first.Input(Browser.VmWire.LinkAt(50.0, 20.0))).HoveredLink
        check "fixed link stays in viewport coordinates" "https://example.invalid/fixed"
            (first.Input(Browser.VmWire.LinkAt(310.0, 40.0))).HoveredLink
        first.Input(Browser.VmWire.PointerDown(50.0, 20.0)) |> ignore
        let fragment = first.Input(Browser.VmWire.PointerUp(50.0, 20.0))
        check "fragment stays in document" None fragment.Navigate
        check "fragment scroll target" (Some 600.0) fragment.ScrollY
        printfn "PASS engine-vm interaction: hover, focus order, blur, link release, viewport/fixed hits, fragment scroll, world isolation"
    finally first.Dispose()

let run () =
    let check name expected actual =
        if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
    let openDocument html =
        match App.EngineVm.tryOpenDocument("https://example.invalid/static", html) with
        | Ok document -> document
        | Error reason -> failwithf "VM document unexpectedly refused: %s" reason
    let source text color =
        "<!doctype html><html><head><title>" + text + "</title><style>" +
        "body{margin:12px;font-family:sans-serif} .panel{width:70%;padding:8px;background:" + color +
        "} @media(max-width:500px){.panel{width:140px}}</style></head><body><div class=panel>" + text +
        "</div></body></html>"
    try
        App.EngineVm.configureVm()
        let firstHtml = source "Document A" "#ccddff"
        let secondHtml = source "Document B" "#ffeecc"
        printfn "CASE engine-vm: open first document"
        let first = openDocument firstHtml
        try
            let assertFrame name html (document: App.EngineVm.Document) width =
                printfn "CASE engine-vm: %s" name
                let actual = document.Tick(width, 400.0, 1.0, 0.0, 0.0)
                let expected = Browser.StaticRender.renderDocument html "" width 400.0 |> Browser.StaticRender.toText
                check name expected (Browser.StaticRender.toText actual.Ops)
                actual
            let initial = assertFrame "first frame" firstHtml first 800.0
            check "first title" "Document A" initial.Title
            assertFrame "narrow viewport" firstHtml first 320.0 |> ignore
            check "restore viewport" (Browser.StaticRender.toText initial.Ops)
                (assertFrame "wide viewport again" firstHtml first 800.0 |> fun frame -> Browser.StaticRender.toText frame.Ops)
            printfn "CASE engine-vm: open second document"
            let second = openDocument secondHtml
            try
                assertFrame "second document" secondHtml second 600.0 |> ignore
                printfn "CASE engine-vm: full collection"
                Js.Compile.Compile.forceFullCollection() |> ignore
                assertFrame "first document after second world" firstHtml first 800.0 |> ignore
                printfn "CASE engine-vm: restore managed JS world"
                App.EngineVm.activateDotNetWorld()
                Js.Program.runPageScriptForEffects "globalThis.__vmLifecycle = {value: 37};"
                assertFrame "VM after managed JS" firstHtml first 320.0 |> ignore
                App.EngineVm.activateDotNetWorld()
                check "managed JS world restored" "37" (Js.Program.runPageScriptToString "__vmLifecycle.value")
                Js.Program.runPageScriptForEffects "__vmLifecycle.value = 42;"
                assertFrame "second document retained" secondHtml second 600.0 |> ignore
                App.EngineVm.activateDotNetWorld()
                check "managed JS mutation retained" "42" (Js.Program.runPageScriptToString "__vmLifecycle.value")
            finally second.Dispose()
            printfn "CASE engine-vm: parser prefix, shared mutations and events"
            let scripted = openDocument """<!doctype html><html><head><title>initial</title></head><body>
                <a id="link" href="/next" style="display:block;width:200px;height:40px;background:#112233">link</a>
                <script>
                window.prefix = document.getElementById('later') === null;
                document.getElementById('link').addEventListener('click', function(e) {
                    e.preventDefault(); document.title = 'clicked';
                    this.style.backgroundColor = '#cc3300';
                });
                </script><div id="later"></div>
                <script>document.title = window.prefix && document.getElementById('later') ? 'prefix' : 'bad';</script>
                </body></html>"""
            try
                let frame () = scripted.Tick(400.0, 300.0, 1.0, 0.0, 0.0)
                check "parser prefix visibility" "prefix" (frame()).Title
                scripted.Input(Browser.VmWire.PointerDown(20.0, 20.0)) |> ignore
                let result = scripted.Input(Browser.VmWire.PointerUp(20.0, 20.0))
                check "preventDefault suppresses navigation" None result.Navigate
                let clicked = frame()
                check "event callback shares document world" "clicked" clicked.Title
                check "event mutation reaches layout" true
                    (clicked.Ops |> List.exists (function
                        | Browser.DrawOp.SetFillColor c -> c.R = 204uy && c.G = 51uy && c.B = 0uy
                        | _ -> false))
                let timerDoc = openDocument """<html><head><title>before</title></head><body>
                    <script>setTimeout(function(){document.title='timer';}, 0);</script></body></html>"""
                try
                    timerDoc.Pump()
                    check "timer executes in its owning document" "timer"
                        (timerDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                    check "another document keeps its own world" "clicked" (frame()).Title
                finally timerDoc.Dispose()
            finally scripted.Dispose()
            let scriptTurns = openDocument """<!doctype html><html><head><title>pending</title></head><body>
                <script>
                    window.turnOrder = ['first'];
                    queueMicrotask(function(){turnOrder.push('job');});
                    setTimeout(function(){turnOrder.push('timer');document.title=turnOrder.join('|');},0);
                </script>
                <script>turnOrder.push('second');document.title=turnOrder.join('|');</script>
                </body></html>"""
            try
                check "initial parser drive checkpoints scripts without running page timers"
                    "first|job|second" (scriptTurns.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                scriptTurns.Pump()
                check "ordinary document drive runs the pending page timer"
                    "first|job|second|timer" (scriptTurns.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            finally scriptTurns.Dispose()
            let failedTurn = openDocument """<!doctype html><html><head><title>pending</title></head><body>
                <script>
                    window.failedTurnJob = false;
                    queueMicrotask(function(){window.failedTurnJob=true;});
                    throw {message:'top-level failure'};
                </script>
                <script>document.title=window.failedTurnJob?'continued-after-job':'missing-job';</script>
                </body></html>"""
            try
                check "throwing top-level script checkpoints before the next parser script"
                    "continued-after-job" (failedTurn.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            finally failedTurn.Dispose()
            let timerFailure = openDocument """<!doctype html><html><head><title>pending</title></head><body>
                <script>
                    var timerError = {message:'timer failure'};
                    window.timerErrorSeen = false;
                    window.reportError = function(error) { window.timerErrorSeen = error === timerError; };
                    setTimeout(function(){throw timerError;}, 0);
                    setTimeout(function(){
                        document.title = window.timerErrorSeen ? 'timer-recovered' : 'timer-unreported';
                    }, 0);
                </script></body></html>"""
            try
                timerFailure.Pump()
                timerFailure.Pump()
                check "throwing VM timer reports its original error and leaves later turns runnable"
                    "timer-recovered" (timerFailure.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            finally timerFailure.Dispose()
            let keyMutation = openDocument """<!doctype html><html><body>
                <div id="keyboard-panel" style="width:60px;height:40px;background:#112233"></div>
                <script>
                document.addEventListener('keydown', function(e) {
                    var panel = document.getElementById('keyboard-panel');
                    panel.style.width = '120px';
                    panel.style.backgroundColor = '#cc3300';
                    if (panel.getBoundingClientRect().width === 120) e.preventDefault();
                });
                </script></body></html>"""
            try
                let frame () = keyMutation.Tick(400.0, 300.0, 1.0, 0.0, 0.0)
                let hasColor r g b (painted: App.EngineVm.Frame) =
                    painted.Ops |> List.exists (function
                        | Browser.DrawOp.SetFillColor c -> c.R = r && c.G = g && c.B = b
                        | _ -> false)
                check "keyboard mutation starts unpainted" false (frame () |> hasColor 204uy 51uy 0uy)
                let result = keyMutation.Input(Browser.VmWire.KeyDown("x", false, false))
                check "keydown callback geometry followed by preventDefault is handled" true result.Handled
                check "keydown callback mutation requests layout after synchronous geometry" true result.LayoutDirty
                check "keydown callback mutation requests paint after synchronous geometry" true result.PaintDirty
                check "keydown callback mutation reaches next painted frame" true (frame () |> hasColor 204uy 51uy 0uy)
            finally keyMutation.Dispose()
            let reentrant = openDocument """<!doctype html><html><head><title>pending</title></head><body><script>
                var outerScript = document.currentScript;
                window.sharedTarget = document.createElement('div');
                sharedTarget.id = 'shared:literal id';
                sharedTarget.setAttribute('data-value', 'before');
                var inherited = Object.create(Object.getPrototypeOf(sharedTarget));
                inherited.marker = 41;
                Object.setPrototypeOf(sharedTarget, inherited);
                document.body.appendChild(sharedTarget);
                var observer = new MutationObserver(function(records) {
                    var valid = window.inlineSeen && window.nestedSeen && window.callbackWidth === 120
                        && document.getElementById('shared:literal id') === sharedTarget
                        && sharedTarget.ownerDocument === document && sharedTarget.marker === 41
                        && sharedTarget instanceof HTMLElement
                        && records.length === 1 && records[0].target === sharedTarget
                        && records[0].attributeName === 'data-value' && records[0].oldValue === 'before';
                    document.title = valid ? 'same-world' : 'bad-shared-state';
                });
                observer.observe(sharedTarget, {attributes:true, attributeOldValue:true, attributeFilter:['data-value']});
                sharedTarget.addEventListener('probe', function() {
                    this.style.width = '120px';
                    window.callbackWidth = this.getBoundingClientRect().width;
                    this.appendChild(document.createTextNode('reentrant'));
                });
                window.inserted = document.createElement('script');
                inserted.textContent = "'use strict'; var nestedStrictGlobal = 17; let nestedLexical = 23; __forceMinorGC(); window.nestedSeen = document.currentScript === inserted; sharedTarget.setAttribute('data-value','after'); sharedTarget.dispatchEvent(new Event('probe'));";
                document.body.appendChild(inserted);
                window.inlineSeen = nestedSeen && document.currentScript === outerScript
                    && window.nestedStrictGlobal === 17 && nestedLexical === 23
                    && !Object.prototype.hasOwnProperty.call(window, 'nestedLexical');
                </script></body></html>"""
            try
                check "shared identity, prototype, synchronous reentry, geometry and mutation records"
                    "same-world" (reentrant.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            finally reentrant.Dispose()
            let scriptFailures = openDocument """<!doctype html><html><head><title>pending</title></head><body><script>
                var outer = {value: 19};
                var OriginalSyntaxError = SyntaxError;
                window.SyntaxError = function FakeSyntaxError() {};
                window.thrownReported = false;
                window.syntaxReported = false;
                window.reportError = function(error) {
                    if (error === 'nested-failure') window.thrownReported = true;
                    else if (error instanceof OriginalSyntaxError && error.name === 'SyntaxError')
                        window.syntaxReported = true;
                };
                function insert(source) {
                    var script = document.createElement('script');
                    script.textContent = source;
                    document.body.appendChild(script);
                }
                insert("throw 'nested-failure'; window.unreachableAfterThrow = true;");
                insert("function {");
                insert("window.afterFailedScripts = true;");
                document.title = window.thrownReported && window.syntaxReported
                    && !window.unreachableAfterThrow && window.afterFailedScripts
                    && outer.value === 19 ? 'contained' : 'bad-containment';
                </script></body></html>"""
            try
                check "nested throw and syntax failure leave the outer script running"
                    "contained" (scriptFailures.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            finally scriptFailures.Dispose()
            let inlineHandler = openDocument """<!doctype html><html><head><title>pending</title></head><body>
                <a id="inline" href="/should-not-navigate" style="display:block;width:200px;height:40px"
                   onclick="document.title = this.id + ':' + event.type; return false;">link</a>
                </body></html>"""
            try
                inlineHandler.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                inlineHandler.Input(Browser.VmWire.PointerDown(20.0, 20.0)) |> ignore
                let clicked = inlineHandler.Input(Browser.VmWire.PointerUp(20.0, 20.0))
                check "inline handler return false cancels navigation" None clicked.Navigate
                check "inline handler receives element this and event argument" "inline:click"
                    (inlineHandler.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            finally inlineHandler.Dispose()
            let scriptsDirectory = System.IO.Directory.CreateTempSubdirectory("browser-vm-parser-")
            try
                System.IO.File.WriteAllText(System.IO.Path.Combine(scriptsDirectory.FullName, "blocking.js"),
                    "order.push(document.getElementById('later') === null ? 'blocking' : 'bad-prefix'); document.write(\"<span id='written'>written</span>\");")
                System.IO.File.WriteAllText(System.IO.Path.Combine(scriptsDirectory.FullName, "defer.js"),
                    "order.push('defer'); document.title = order.join(',') + '|' + document.readyState;")
                let url = System.Uri(System.IO.Path.Combine(scriptsDirectory.FullName, "page.html")).AbsoluteUri
                let html = """<!doctype html><html><head><title>waiting</title></head><body>
                    <script>window.order = [];</script>
                    <script defer src="defer.js"></script>
                    <script src="blocking.js"></script><div id="later"></div>
                    <script>order.push(document.getElementById('written') ? 'write' : 'missing-write'); order.push('body');</script>
                    </body></html>"""
                let parserDocument =
                    match App.EngineVm.tryOpenDocument(url, html) with
                    | Ok document -> document
                    | Error reason -> failwith reason
                try
                    let timeout = System.Diagnostics.Stopwatch.StartNew()
                    let mutable title = "waiting"
                    while title = "waiting" && timeout.ElapsedMilliseconds < 30000L do
                        parserDocument.Pump()
                        title <- (parserDocument.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                        if title = "waiting" then System.Threading.Thread.Sleep 1
                    check "external parser barrier, document.write insertion and defer order"
                        "blocking,write,body,defer|interactive" title
                finally parserDocument.Dispose()
                System.IO.File.WriteAllText(System.IO.Path.Combine(scriptsDirectory.FullName, "dep.mjs"),
                    "window.moduleOrder.push('dependency'); export const answer = 41;")
                System.IO.File.WriteAllText(System.IO.Path.Combine(scriptsDirectory.FullName, "entry.mjs"),
                    "import {answer} from './dep.mjs'; window.moduleOrder.push('module:'+answer); queueMicrotask(function(){moduleOrder.push('job');document.title=moduleOrder.join('|');});")
                let moduleHtml = """<!doctype html><html><head><title>waiting</title></head><body>
                    <script>window.moduleOrder=['classic'];</script>
                    <script type="module" src="entry.mjs"></script>
                    <script>moduleOrder.push('body');</script></body></html>"""
                let moduleDocument =
                    match App.EngineVm.tryOpenDocument(url, moduleHtml) with
                    | Ok document -> document
                    | Error reason -> failwith reason
                try
                    let timeout = System.Diagnostics.Stopwatch.StartNew()
                    let mutable title = "waiting"
                    while title = "waiting" && timeout.ElapsedMilliseconds < 30000L do
                        moduleDocument.Pump()
                        title <- (moduleDocument.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                        if title = "waiting" then System.Threading.Thread.Sleep 1
                    check "compiled module graph follows parser scripts and checkpoints its jobs"
                        "classic|body|dependency|module:41|job" title
                finally moduleDocument.Dispose()
                for directory, content in [ "", "original"; "history", "history"; "base", "base" ] do
                    let path = System.IO.Path.Combine(scriptsDirectory.FullName, directory)
                    System.IO.Directory.CreateDirectory(path) |> ignore
                    System.IO.File.WriteAllText(System.IO.Path.Combine(path, "payload.txt"), content)
                let fetchHtml = """<!doctype html><html><head><title>waiting</title></head><body><script>
                    var results = [], completed = 0;
                    function receive(index, text) {
                        results[index] = text;
                        if (++completed === 2) document.title = results.join('|');
                    }
                    function failure(error) { document.title = 'fetch-failed:' + error; }
                    history.pushState({}, '', 'history/page.html');
                    fetch('payload.txt').then(function(response){return response.text();})
                        .then(function(text){receive(0, text);}, failure);
                    var base = document.createElement('base');
                    base.setAttribute('href', '../base/');
                    document.head.appendChild(base);
                    fetch('payload.txt').then(function(response){return response.text();})
                        .then(function(text){receive(1, text);}, failure);
                    </script></body></html>"""
                let fetchDocument =
                    match App.EngineVm.tryOpenDocument(url, fetchHtml) with
                    | Ok document -> document
                    | Error reason -> failwith reason
                try
                    let timeout = System.Diagnostics.Stopwatch.StartNew()
                    let mutable title = "waiting"
                    while title = "waiting" && timeout.ElapsedMilliseconds < 30000L do
                        fetchDocument.Pump()
                        title <- (fetchDocument.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                        if title = "waiting" then System.Threading.Thread.Sleep 1
                    check "relative fetch captures VM history and base changes in the same script turn"
                        "history|base" title
                finally fetchDocument.Dispose()
            finally System.IO.Directory.Delete(scriptsDirectory.FullName, true)
            let javascriptUrl = openDocument """<!doctype html><html><head><title>before</title></head><body>
                <a href="javascript:document.title%3D%27ran%27%3Bvoid%200"
                   style="display:block;width:200px;height:40px">effects</a>
                <a href="javascript:setTimeout(function()%7Bdocument.title%3D%27stale%27%7D%2C0)%3B%27%3Ctitle%3Ereplaced%3C/title%3E%3Cp%3Enew%3C/p%3E%27"
                   style="display:block;width:200px;height:40px">replace</a>
                </body></html>"""
            try
                javascriptUrl.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                javascriptUrl.Input(Browser.VmWire.PointerDown(20.0, 20.0)) |> ignore
                let effects = javascriptUrl.Input(Browser.VmWire.PointerUp(20.0, 20.0))
                check "javascript URL never navigates to network" None effects.Navigate
                check "non-string completion preserves document" "ran"
                    (javascriptUrl.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                javascriptUrl.Input(Browser.VmWire.PointerDown(20.0, 60.0)) |> ignore
                let replacement = javascriptUrl.Input(Browser.VmWire.PointerUp(20.0, 60.0))
                check "javascript string completion stays in document" None replacement.Navigate
                check "javascript string completion replaces document" "replaced"
                    (javascriptUrl.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                javascriptUrl.Pump()
                check "replacement discards old timers" "replaced"
                    (javascriptUrl.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            finally javascriptUrl.Dispose()
            let windowDoc = openDocument """<html><head><title>initial</title></head><body><script>
                document.title = document.URL + '|' + location.host + '|' + innerWidth;
                setTimeout(function(){ location.assign('/next'); }, 0);
                </script></body></html>"""
            try
                check "VM window URL and initial viewport"
                    "https://example.invalid/static|example.invalid|800"
                    (windowDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                windowDoc.Pump()
                check "VM navigation is queued outside the JIT"
                    [App.BrowserDomBridge.VmNavigate(1, "/next")] (windowDoc.TakeWindowCommands())
            finally windowDoc.Dispose()
            let historyDoc = openDocument """<!doctype html><html><head><title>pending</title></head><body>
                <button style="display:block;width:200px;height:40px" onclick="document.title=location.href+'|'+document.URL+'|'+innerWidth+'x'+innerHeight">read state</button>
                <script>history.pushState(null,'','/changed?x=1#part');</script></body></html>"""
            try
                historyDoc.Tick(320.0, 240.0, 1.0, 0.0, 0.0) |> ignore
                historyDoc.Input(Browser.VmWire.PointerDown(20.0, 20.0)) |> ignore
                historyDoc.Input(Browser.VmWire.PointerUp(20.0, 20.0)) |> ignore
                check "history URL and resized viewport are authoritative in the VM world"
                    "https://example.invalid/changed?x=1#part|https://example.invalid/changed?x=1#part|320x240"
                    (historyDoc.Tick(320.0, 240.0, 1.0, 0.0, 0.0)).Title
                historyDoc.NavigateJavascript "javascript:document.title%3D%27checkpoint-only%27%3BsetTimeout(function()%7Bdocument.title%3D%27later-timer%27%7D%2C0)%3Bvoid%200"
                check "non-replacing javascript URL does not run ordinary timers"
                    "checkpoint-only" (historyDoc.Tick(320.0, 240.0, 1.0, 0.0, 0.0)).Title
                historyDoc.Pump()
                check "javascript URL timer waits for an ordinary drive"
                    "later-timer" (historyDoc.Tick(320.0, 240.0, 1.0, 0.0, 0.0)).Title
            finally historyDoc.Dispose()
            printfn "CASE engine-vm: open inert content"
            let inert = openDocument "<!doctype html><title>inert</title><template><script>document.title='template-ran'</script></template><script type='application/json'>document.title='data-ran'</script><p>inert</p>"
            try
                check "template and non-JavaScript data remain inert" "inert"
                    (inert.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            finally inert.Dispose()
            Js.Compile.Compile.forceFullCollection() |> ignore
            assertFrame "first survives refusals and disposal" firstHtml first 800.0 |> ignore
        finally first.Dispose()
        let mutable rejected = false
        try first.Tick(800.0, 400.0, 1.0, 0.0, 0.0) |> ignore
        with :? System.InvalidOperationException -> rejected <- true
        check "disposed document rejects tick" true rejected
        runInteractions()
        printfn "PASS engine-vm lifecycle: VM/.NET frames, resize, document switching, managed JS preservation, script classification, disposal"
        true
    with ex ->
        eprintfn "FAIL engine-vm lifecycle: %s" ex.Message
        false

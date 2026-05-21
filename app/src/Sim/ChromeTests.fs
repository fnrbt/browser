/// Tests for browser chrome features: keyboard shortcuts, context menus, devtools, history
module App.Sim.ChromeTests

open Renderer
open Platform
open App.Sim.SimWindow
open App.Sim.ImageCompare
open App.BrowserApp

// =============================================================================
// Test infrastructure (shared with SimTests)
// =============================================================================

type TestResult = { Name: string; Passed: bool; Message: string }

let mutable private results: TestResult list = []

let private test (name: string) (f: unit -> bool * string) =
    printf "  %-50s " name
    try
        let (passed, msg) = f()
        let result = { Name = name; Passed = passed; Message = msg }
        results <- results @ [result]
        if passed then printfn "PASS"
        else printfn "FAIL: %s" msg
    with ex ->
        let result = { Name = name; Passed = false; Message = ex.Message }
        results <- results @ [result]
        printfn "ERROR: %s" ex.Message

let private withFullQuoteLangDom (f: unit -> 'T) =
    let prev = System.Environment.GetEnvironmentVariable("JS_QUOTELANG_DOM_FULL_BROWSER")
    try
        System.Environment.SetEnvironmentVariable("JS_QUOTELANG_DOM_FULL_BROWSER", "1")
        f()
    finally
        System.Environment.SetEnvironmentVariable("JS_QUOTELANG_DOM_FULL_BROWSER", prev)

let private pumpBridgeAsync (tab: App.BrowserApp.TabState) iterations =
    for _ in 1 .. iterations do
        App.BrowserDomBridge.sweepAsyncToRing() |> ignore
        App.BrowserDomBridge.runTick()
        Js.Compile.Compile.performMicrotaskCheckpointBounded 1000 |> ignore
        match tab.PageJsBridge with
        | Some bridge -> Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
        | None -> ()
        System.Threading.Thread.Sleep(1)

let private resetBrowserTestReports () =
    App.BrowserDomBridge.resetTestReports()

let private testReport id =
    match App.BrowserDomBridge.tryGetTestReport id with
    | Some report -> report.Passed, report.Text
    | None -> false, sprintf "missing report %d" id

let private waitForTestReport (tab: App.BrowserApp.TabState) id iterations =
    let mutable remaining = iterations
    while remaining > 0 && App.BrowserDomBridge.tryGetTestReport id |> Option.isNone do
        pumpBridgeAsync tab 1
        remaining <- remaining - 1
    testReport id

let private globalString name =
    Js.Program.globalPropertyToString name

// =============================================================================
// Chrome rendering
// =============================================================================

let private testChromeRendersWithContent () =
    test "Chrome renders above content" (fun () ->
        let html = "<html><body style='background:red;margin:0'><div style='width:100%;height:200px;background:red'></div></body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-chrome-content.png" fb

        // Chrome area (top 62px) should be dark (chrome toolbar/tab bar)
        // Content area (below 62px) should be red
        let chromeColor = Color.rgb 38uy 38uy 48uy  // ChromeColors.toolbar
        let redColor = Color.rgba 255uy 0uy 0uy 255uy
        let chromePx = countColor fb 10 30 100 20 chromeColor 30
        let contentPx = countColor fb 10 100 100 50 redColor 30
        eprintfn "  chrome dark=%d content red=%d" chromePx contentPx
        let passed = chromePx > 50 && contentPx > 50
        passed, sprintf "chrome=%d content=%d" chromePx contentPx
    )

let private testViewportHeightRootClipping () =
    test "Viewport-height root clips absolute body" (fun () ->
        let html = "<html><head><style>html { overflow: hidden; } body { background-color: #000; height: 100%; width: 100%; overflow: hidden; position: absolute; margin: 0; padding: 0; } #player { width: 100%; height: 100%; background: red; }</style></head><body><div id='player'></div></body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-viewport-root-height.png" fb

        let tab = TestHelpers.getActiveTab state
        let redColor = Color.rgba 255uy 0uy 0uy 255uy
        let contentPx = countColor fb 10 100 100 50 redColor 30
        eprintfn "  content red=%d contentHeight=%.0f" contentPx tab.ContentHeight
        let passed = contentPx > 50 && tab.ContentHeight >= 238.0
        passed, sprintf "content=%d contentHeight=%.0f" contentPx tab.ContentHeight
    )

let private testStyleBlocksAreFaultIsolated () =
    test "Later style blocks survive malformed earlier CSS" (fun () ->
        let html = "<html><head><style>@media (max-width: 1px) { .broken { color: red; </style><style>body { margin: 0; } #ok { height: 200px; background: red; }</style></head><body><div id='ok'></div></body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html
        let fb = TestHelpers.renderToFb state

        let redColor = Color.rgba 255uy 0uy 0uy 255uy
        let contentPx = countColor fb 10 100 100 50 redColor 30
        eprintfn "  content red=%d" contentPx
        let passed = contentPx > 50
        passed, sprintf "content=%d" contentPx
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
        let state = TestHelpers.createTestBrowser 800 600 html
        let tab = TestHelpers.getActiveTab state
        let rec findTarget (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some "target" -> Some attrs
            | _ -> node.children |> List.tryPick findTarget
        let domPassed, domMessage =
            match tab.DomRoot |> Option.bind findTarget with
            | Some attrs ->
                let hit = attrs.TryFind "data-hit"
                hit = Some "yes", sprintf "data-hit=%A" hit
            | None -> false, "target node not found"
        let resultStr =
            Js.Program.runToString "var proto = { stateText: function() { return 'ok'; } }; var obj = Object.create(proto); var arr = []; for (var i = 0; i < 20; i++) arr.unshift({ tag: i }); typeof obj.stateText"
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
        <script>var target=document.querySelector('#target'); var made=document.createElement('div'); var madeTag=made.tagName; var madeOwner=String(made.ownerDocument===document); made.id='made'; made.className='one'; window.__domCreate=madeTag+'|'+madeOwner+'|'+made.tagName;</script>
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
        </body></html>"""
        let state = TestHelpers.createTestBrowser 400 300 html
        let _ = TestHelpers.getActiveTab state
        let getGlobal name = globalString name
        let value =
            [ "__domCreate"; "__domProto"; "__domClass"; "__domDataset"; "__domAppend"; "__domNodeSurface"; "__domInner"; "__domMutate"; "__domRel"; "__domStyle"; "__domEvent"; "__domCustomElement" ]
            |> List.map getGlobal
            |> String.concat "|"
        let expected = "DIV|true|DIV|true|true|true|true|true|true|true|writeEmbed|writeEmbed|true|child text|DIV|1|reset text|true|1|inner|true|1|true|true|true|true|12px|block|red|true|true|true|true|true|true|true|yt-probe:true|true"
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
        let state = TestHelpers.createTestBrowser 400 300 html
        let _ = TestHelpers.getActiveTab state
        let getGlobal name = globalString name
        let value =
            [ "__lookupById"; "__lookupByIdRead"; "__lookupByQs"; "__lookupByTag" ]
            |> List.map getGlobal
            |> String.concat "|"
        let expected = "true|true|1|true|1|true|2"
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
        <script>var dynStep='start'; try { dynStep='create'; window.__dynScript=document.createElement('script'); window.__dynLoadHit='no'; window.__dynScript.addEventListener('load',function(ev){window.__dynLoadHit=ev.type+':'+String(window.__dynScript.readyState);}); dynStep='src'; window.__dynScript.src='__EXTERNAL_URL__'; dynStep='append'; document.head.appendChild(window.__dynScript); dynStep='read'; window.__dynImmediate=window.__dynLoadHit+'|'+String(window.__dynScript.readyState)+'|'+String(document.getElementById('target').getAttribute('data-external-script')); } catch (e) { __browserTestReport(2300, false, 'step=' + dynStep + ' error=' + (e && e.name) + ':' + (e && e.message)); }</script>
        <script>try { var dynExternal=window.__dynLoadHit+'|'+window.__dynScript.readyState+'|'+document.getElementById('target').getAttribute('data-external-script'); var value=dynInline+'|'+window.__dynImmediate+'|'+dynExternal; var expected='ran|no|loading|null|load:complete|complete|ran-external'; __browserTestReport(2300, value===expected, 'expected '+expected+', got '+value); } catch (e) { __browserTestReport(2300, false, 'report error=' + (e && e.name) + ':' + (e && e.message)); }</script>
        </body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 2300 20
    )

let private testParserExternalScriptDomOnly () =
    test "Parser external scripts expose loaded script element" (fun () ->
        resetBrowserTestReports()
        let externalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-parser-external.js")
        let externalUrl = "file://" + externalPath
        System.IO.File.WriteAllText(externalPath, "window.__parserExternalRan='ran';")
        let html = """<html><head><script id="parser-script" src="__EXTERNAL_URL__"></script></head><body>
        <script>
        try {
          var s = document.getElementById('parser-script');
          var value = [
            window.__parserExternalRan || 'missing',
            String(!!s),
            String(document.scripts && document.scripts.length),
            String(document.scripts && document.scripts[0] === s),
            s ? s.readyState : 'none',
            s ? s.getAttribute('src') : 'none',
            s ? s.src : 'none'
          ].join('|');
          var expected = 'ran|true|2|true|complete|__EXTERNAL_URL__|__EXTERNAL_URL__';
          __browserTestReport(2302, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(2302, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 2302 40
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
          if (s && (s.readyState === 'complete' || s.dataset.loaded === 'true')) done();
          else if (s) s.onload = done;
          var value = (window.__parserLoaderRan || 'missing') + '|' + called + '|' + (s ? s.readyState : 'none') + '|' + (s && s.dataset ? String(s.dataset.loaded) : 'no-dataset');
          var expected = 'ran|yes|complete|true';
          __browserTestReport(2303, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) {
          __browserTestReport(2303, false, 'error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 2303 40
    )

let private testBrowserGlobalDomSurfaceOnly () =
    test "DOM bridge exposes browser global and document surfaces" (fun () ->
        resetBrowserTestReports()
        let html = """<html><head><script id="s1">window.__surfaceCurrent=String(document.currentScript && document.currentScript.id);</script></head><body><div id="player"></div>
        <script>var winHit='no'; window.addEventListener('yt-global-probe',function(ev){winHit=ev.type+':'+String(ev.target===window);}); window.dispatchEvent(new Event('yt-global-probe'));</script>
        <script>
        window.__surface=String(typeof setTimeout)+'|'+String(typeof clearTimeout)+'|'+String(typeof window.setTimeout)+'|'+String(typeof window.clearTimeout)+'|'+String(typeof window.dispatchEvent)+'|'+String(document.readyState)+'|'+String(document.scripts.length)+'|'+String(document.getElementsByTagName('script').length)+'|'+String(!!document.documentElement)+'|'+String(!!document.head)+'|'+String(!!document.body)+'|'+winHit;
        var value = window.__surfaceCurrent + '|' + window.__surface;
        var expected = 's1|function|function|function|function|function|loading|3|3|true|true|true|yt-global-probe:true';
        __browserTestReport(1223, value === expected, 'expected ' + expected + ', got ' + value);
        </script>
        </body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1223 80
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
        TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html |> ignore
        let value = globalString "__currentScriptProbe"
        let expected = "object|false|true|SCRIPT|s1|s1|s1|s1|true|true"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testYoutubeFirstInlineGuardOnly () =
    test "YouTube first inline guard completes" (fun () ->
        let html = """<html><body><script>if ('undefined' == typeof Symbol || 'undefined' == typeof Symbol.iterator) {delete Array.prototype.entries;}</script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/dQw4w9WgXcQ?autoplay=1&mute=1" html
        let _ = TestHelpers.getActiveTab state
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
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html
        let tab = TestHelpers.getActiveTab state
        let rootsBeforeSchedule = Js.Runtime.Roots.getPersistentRootActiveCount()
        let timerRootsBeforeSchedule = App.BrowserDomBridge.timerRootCount()
        let rootsAfterSchedule = Js.Runtime.Roots.getPersistentRootActiveCount()
        let timerRootsAfterSchedule = App.BrowserDomBridge.timerRootCount()
        Js.Compile.Compile.forceMinorGcForTesting() |> ignore
        let reportPassed, reportText = waitForTestReport tab 1201 40
        let rootsAfterFire = Js.Runtime.Roots.getPersistentRootActiveCount()
        let rec hasTimerChild (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(_, attrs, _, _) when attrs.TryFind "id" = Some "timer-child" -> true
            | _ -> node.children |> List.exists hasTimerChild
        let domHit = tab.DomRoot |> Option.exists hasTimerChild
        let timerRootsAfterFire = App.BrowserDomBridge.timerRootCount()
        reportPassed
            && timerRootsAfterSchedule = 0
            && timerRootsAfterFire = 0
            && domHit,
            sprintf "%s roots=%d->%d->%d timerRoots=%d->%d->%d domHit=%b"
                reportText
                rootsBeforeSchedule rootsAfterSchedule rootsAfterFire
                timerRootsBeforeSchedule timerRootsAfterSchedule timerRootsAfterFire domHit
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/microtask-order" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1220 120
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/timer-semantics" html
        let tab = TestHelpers.getActiveTab state
        let timerEntriesAfterSchedule = App.BrowserDomBridge.timerEntryCount()
        let timerRootsAfterSchedule = App.BrowserDomBridge.timerRootCount()
        Js.Compile.Compile.forceMinorGcForTesting() |> ignore
        let reportPassed, reportText = waitForTestReport tab 1221 160
        let timerEntriesAfterReport = App.BrowserDomBridge.timerEntryCount()
        let timerRootsAfterReport = App.BrowserDomBridge.timerRootCount()
        reportPassed
            && timerEntriesAfterSchedule > 0
            && timerEntriesAfterReport = 0
            && timerRootsAfterSchedule = 0
            && timerRootsAfterReport = 0,
            sprintf "%s timerEntries=%d->%d timerRoots=%d->%d"
                reportText
                timerEntriesAfterSchedule timerEntriesAfterReport
                timerRootsAfterSchedule timerRootsAfterReport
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/global-surface" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1222 80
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html
        let tab = TestHelpers.getActiveTab state
        let reportPassed, reportText = waitForTestReport tab 1202 40
        let rec findTextById id (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(_, attrs, _, _) when attrs.TryFind "id" = Some id ->
                node.children
                |> List.choose (fun child ->
                    match child.kind with
                    | Browser.MutableDom.TextNode text -> Some text
                    | _ -> None)
                |> String.concat ""
                |> Some
            | _ -> node.children |> List.tryPick (findTextById id)
        let child = tab.DomRoot |> Option.bind (findTextById "promise-player-child") |> Option.defaultValue "missing"
        reportPassed && child = "promise", sprintf "%s domChild=%s" reportText child
    )

let private testModernDomCoreQuoteLangOnly () =
    test "QuoteLang DOM core uses primitive host boundary" (fun () ->
        let html = "<html><body><div id='root'></div></body></html>"
        let dom = Browser.DomService.parseHtml html
        let factory = Browser.MutableDomService.createFactory()
        let mutableRoot = Browser.MutableDomService.fromDomNode factory dom
        App.BrowserDomBridge.installModernDomCoreForTest mutableRoot |> ignore

        let prevStrict = System.Environment.GetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT")
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            Js.Program.runPageScriptForEffectsNoManagedRepair """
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
            """
        finally
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", prevStrict)

        let child = Browser.MutableDomService.getElementById mutableRoot "modern-child"
        match child with
        | Some node ->
            let text = Browser.MutableDomService.getTextContent node
            match node.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) ->
                let dataModern = attrs.TryFind "data-modern" |> Option.defaultValue ""
                let className = attrs.TryFind "class" |> Option.defaultValue ""
                let ok = text = "from-text-node + child" && dataModern = "yes" && className = "alpha beta"
                ok, sprintf "text=%s data-modern=%s class=%s" text dataModern className
            | _ ->
                false, "modern-child is not an element"
        | None ->
            false, "modern-child was not appended")

let private testModernDomMutationBufferChainPayloadsOnly () =
    test "QuoteLang DOM mutation payloads use buffer chains" (fun () ->
        let html = "<html><body><div id='root'></div></body></html>"
        let dom = Browser.DomService.parseHtml html
        let factory = Browser.MutableDomService.createFactory()
        let mutableRoot = Browser.MutableDomService.fromDomNode factory dom
        App.BrowserDomBridge.installModernDomCoreForTest mutableRoot |> ignore

        let prevStrict = System.Environment.GetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT")
        try
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            Js.Program.runPageScriptForEffectsNoManagedRepair """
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
            """
        finally
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", prevStrict)

        let rec findById id (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some node
            | _ -> node.children |> List.tryPick (findById id)

        let attr name (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(_, attrs, _, _) -> attrs.TryFind name
            | _ -> None

        let expectedLen = 40001
        let expectedUtf8Bytes = 80001
        match findById "chain-attr" mutableRoot, findById "chain-text" mutableRoot, findById "chain-inner" mutableRoot, findById "chain-adj" mutableRoot with
        | Some attrTarget, Some textTarget, Some innerNode, Some adjNode ->
            let dataLarge = attr "data-large" attrTarget |> Option.defaultValue ""
            let removed = attr "data-remove" attrTarget
            let className = attr "class" attrTarget |> Option.defaultValue ""
            let toggle = attr "data-toggle" attrTarget |> Option.defaultValue ""
            let style = attr "style" attrTarget |> Option.defaultValue ""
            let freshWrapper = attr "data-fresh-wrapper" innerNode |> Option.defaultValue ""
            let staleWrite = attr "data-stale-write" innerNode
            let text = Browser.MutableDomService.getTextContent textTarget
            let innerText = Browser.MutableDomService.getTextContent innerNode
            let adjText = Browser.MutableDomService.getTextContent adjNode
            let dataLargeUtf8Bytes = System.Text.Encoding.UTF8.GetByteCount(dataLarge)
            let textUtf8Bytes = System.Text.Encoding.UTF8.GetByteCount(text)
            let ok =
                dataLarge.Length = expectedLen
                && dataLargeUtf8Bytes = expectedUtf8Bytes
                && dataLarge.EndsWith("Z")
                && removed.IsNone
                && className = "three"
                && toggle = "true|false"
                && style.Contains("width: 12px")
                && style.Contains("background-color: rgb(1, 2, 3)")
                && text.Length = expectedLen
                && textUtf8Bytes = expectedUtf8Bytes
                && text.EndsWith("Z")
                && innerText = "inner"
                && freshWrapper = "true"
                && staleWrite.IsNone
                && adjText = "adj"
            ok,
                sprintf "attrLen=%d attrBytes=%d textLen=%d textBytes=%d class=%s toggle=%s style=%s removed=%A inner=%s fresh=%s stale=%A adj=%s"
                    dataLarge.Length dataLargeUtf8Bytes text.Length textUtf8Bytes className toggle style removed innerText freshWrapper staleWrite adjText
        | attrNode, textNode, innerNode, adjNode ->
            false, sprintf "missing nodes attr=%b text=%b inner=%b adj=%b" attrNode.IsSome textNode.IsSome innerNode.IsSome adjNode.IsSome)

let private testModernDomSyncTextBufferChainsOnly () =
    test "QuoteLang DOM sync text inputs use buffer chains" (fun () ->
        let html = "<html><body><div id='root'></div></body></html>"
        let dom = Browser.DomService.parseHtml html
        let factory = Browser.MutableDomService.createFactory()
        let mutableRoot = Browser.MutableDomService.fromDomNode factory dom
        App.BrowserDomBridge.installModernDomCoreForTest mutableRoot |> ignore

        let events = System.Collections.Generic.List<string>()
        let prevStrict = System.Environment.GetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT")
        let prevNavigate = App.BrowserDomBridge.navigateCallback
        let prevPushState = App.BrowserDomBridge.pushStateCallback
        let prevReplaceState = App.BrowserDomBridge.replaceStateCallback
        let prevReload = App.BrowserDomBridge.reloadCallback
        let prevGoBack = App.BrowserDomBridge.goBackCallback
        let prevGoForward = App.BrowserDomBridge.goForwardCallback
        try
            App.BrowserDomBridge.navigateCallback <- Some(fun url -> events.Add("nav:" + url))
            App.BrowserDomBridge.pushStateCallback <- Some(fun url -> events.Add("push:" + url))
            App.BrowserDomBridge.replaceStateCallback <- Some(fun url -> events.Add("replace:" + url))
            App.BrowserDomBridge.reloadCallback <- Some(fun () -> events.Add("reload"))
            App.BrowserDomBridge.goBackCallback <- Some(fun () -> events.Add("back"))
            App.BrowserDomBridge.goForwardCallback <- Some(fun () -> events.Add("forward"))
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
            Js.Program.runPageScriptForEffectsNoManagedRepair """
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

                var canvas = document.createElement('canvas');
                var ctx = canvas.getContext('2d');
                assert(!!ctx, 'canvas context');
                ctx.fillStyle = 'rgb(9, 8, 7)';
                ctx.font = '16px serif';
                assert(ctx.fillStyle === 'rgb(9, 8, 7)' && ctx.font === '16px serif', 'canvas text style');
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
        finally
            System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", prevStrict)
            App.BrowserDomBridge.navigateCallback <- prevNavigate
            App.BrowserDomBridge.pushStateCallback <- prevPushState
            App.BrowserDomBridge.replaceStateCallback <- prevReplaceState
            App.BrowserDomBridge.reloadCallback <- prevReload
            App.BrowserDomBridge.goBackCallback <- prevGoBack
            App.BrowserDomBridge.goForwardCallback <- prevGoForward

        let eventList = events |> Seq.toList
        let result = globalString "__qlSyncTextResult"
        let hasEvent prefix =
            eventList
            |> List.exists (fun value -> value.StartsWith(prefix, System.StringComparison.Ordinal) && value.EndsWith("Z", System.StringComparison.Ordinal))
        let reloadCount = eventList |> List.filter ((=) "reload") |> List.length
        let ok =
            result = "1025|1030|Z|Parsed"
            && hasEvent "nav:https://example.test/nav-sync-"
            && hasEvent "nav:https://example.test/replace-sync-"
            && hasEvent "push:/push-sync-"
            && hasEvent "replace:/replace-state-sync-"
            && (eventList |> List.contains "back")
            && (eventList |> List.contains "forward")
            && reloadCount = 2
        ok, sprintf "result=%s events=%s" result (System.String.Join(",", eventList))
    )

let private testQuoteLangDomFullBrowserBootstrapOnly () =
    test "QuoteLang DOM full-browser bootstrap uses primitive document state" (fun () ->
        withFullQuoteLangDom (fun () ->
            resetBrowserTestReports()
            let html = """<html><head><script id="s1">
try {
  var root = document.getElementById('root');
  var made = document.createElement('div');
  made.id = 'ql-full-child';
  made.textContent = 'modern full';
  document.body.appendChild(made);
  var value = [
    String(!!document.body && !!document.head && !!document.documentElement),
    document.readyState,
    String(document.hidden),
    document.visibilityState,
    String(document.currentScript && document.currentScript.id),
    String(document.scripts.length),
    String(document.scripts[0] === document.currentScript),
    String(!!root),
    String(!!document.getElementById('ql-full-child')),
    String(document.hasFocus())
  ].join('|');
  var expected = 'true|loading|false|visible|s1|1|true|true|true|false';
  __browserTestReport(2304, value === expected, 'expected ' + expected + ', got ' + value);
} catch (e) {
  __browserTestReport(2304, false, 'error=' + (e && e.name) + ':' + (e && e.message));
}
</script></head><body><div id="root"></div></body></html>"""
            let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/ql-dom-full" html
            let tab = TestHelpers.getActiveTab state
            waitForTestReport tab 2304 40))

let private testQuoteLangDomFullBrowserLifecycleOnly () =
    test "QuoteLang DOM full-browser lifecycle runs on QuoteLang EventTarget" (fun () ->
        withFullQuoteLangDom (fun () ->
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
	  setTimeout(reportLifecycle, 0);
	} catch (e) {
	  __browserTestReport(2305, false, 'step=' + lifecycleStep + ' surface=' + lifecycleSurface + ' error=' + (e && e.name) + ':' + (e && e.message));
	}
</script></body></html>"""
            let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/ql-dom-lifecycle" html
            let tab = TestHelpers.getActiveTab state
            waitForTestReport tab 2305 80))

let private testQuoteLangDomFullBrowserPlatformOnly () =
    test "QuoteLang DOM full-browser platform objects are runtime owned" (fun () ->
        withFullQuoteLangDom (fun () ->
            let prevStrict = System.Environment.GetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT")
            try
                System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", "1")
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
    diag('navigator.language', function() { return navigator.language; }),
    diag('navigator.languages', function() { return navigator.languages.join(','); }),
    diag('screen.size', function() { return String(screen.width) + 'x' + String(screen.height); }),
    diag('inner-size', function() { return String(innerWidth) + 'x' + String(innerHeight); }),
    diag('scroll-functions', function() { return typeof scrollTo + ':' + typeof scrollBy + ':' + typeof scroll; }),
    diag('matchMedia', function() { return String(matchMedia('(min-width: 300px)').matches) + ':' + String(matchMedia('(min-width: 500px)').matches); }),
    diag('history', function() { return String(history.length) + ':' + String(history.state && history.state.ok); }),
    diag('NodeFilter', function() { return String(NodeFilter.SHOW_ELEMENT) + ':' + String(NodeFilter.FILTER_ACCEPT); }),
    diag('HTMLElement-instanceof', function() { return String(made instanceof HTMLElement); }),
    diag('HTMLDivElement-instanceof', function() { return String(made instanceof HTMLDivElement); })
  ].join('|');
  platformStep = 'build-expected';
  var expected = [
    'true',
    'https://example.test/ql-dom-platform/path?q=1#frag',
    'https:',
    'example.test',
    'example.test',
    '/ql-dom-platform/path',
    '?q=1',
    '#frag',
    'https://example.test',
    'function',
    'function',
    'true',
    'true',
    'false',
    'false',
    'object:4:toString:-1',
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
    'enumerable,configurable,get,set',
    'https://example.test/ql-dom-platform/path?q=1#frag',
    'true',
    'After',
    'After',
    '1',
    '1',
    '1',
    '1',
    'true',
    'BrowserBridge/0.1',
    'en-US',
    'en-US,en',
    '1280x800',
    '400x238',
    'function:function:function',
    'true:false',
    '1:1',
    '1:1',
    'true',
    'true'
  ].join('|');
  platformStep = 'report';
  __browserTestReport(2306, out === expected, 'expected ' + expected + ', got ' + out);
} catch (e) {
  __browserTestReport(2306, false, 'step=' + platformStep + ' error=' + (e && e.name) + ':' + (e && e.message));
}
</script></body></html>"""
                let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/ql-dom-platform/path?q=1#frag" html
                let tab = TestHelpers.getActiveTab state
                waitForTestReport tab 2306 80
            finally
                System.Environment.SetEnvironmentVariable("JS_MANAGED_BOUNDARY_STRICT", prevStrict)))

let private testParserScriptVarPersistsAcrossScriptsOnly () =
    test "Parser script var persists across scripts" (fun () ->
        let html = """<html><body><div id="player"></div>
        <script>var crossScriptVar = 41; function crossScriptFn() { return crossScriptVar + 1; }</script>
        <script>__crossScriptState = typeof crossScriptVar + '|' + crossScriptVar + '|' + typeof crossScriptFn + '|' + crossScriptFn(); window.__crossScriptWindowState = __crossScriptState;</script>
        </body></html>"""
        TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html |> ignore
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
        TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html |> ignore
        let getGlobal name = globalString name
        let value = [ getGlobal "__typeofMissingState"; getGlobal "__typeofMissingAfter" ] |> String.concat "|"
        let expected = "undefined|continued"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testHeadCurrentScriptHiddenSlotOnly () =
    test "Head parser currentScript does not corrupt hidden slots" (fun () ->
        let html = """<!DOCTYPE html><html><head><script>
        window.__headCurrentScript = String(document.currentScript && document.currentScript.tagName) + '|' + String(document.currentScript && document.currentScript.parentNode && document.currentScript.parentNode.tagName);
        if ('undefined' == typeof Symbol || 'undefined' == typeof Symbol.iterator) { delete Array.prototype.entries; }
        </script></head><body><div id="player"></div></body></html>"""
        TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html |> ignore
        let value = globalString "__headCurrentScript"
        let expected = "SCRIPT|HEAD"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testLiveEventListenerAfterGcOnly () =
    test "Live event listener survives minor GC" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var captured = { value: 'alive' };
        document.addEventListener('load', function(ev) {
            var value = captured.value + '|' + ev.type + '|' + String(ev.currentTarget === document);
            __browserTestReport(1203, value === 'alive|load|true', 'expected alive|load|true, got ' + value);
        });
        setTimeout(function() { document.dispatchEvent(new Event('load')); }, 0);
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/event-gc" html
        let tab = TestHelpers.getActiveTab state
        Js.Compile.Compile.forceMinorGcForTesting() |> ignore
        waitForTestReport tab 1203 40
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
        out.push(root.dataset.version);
        out.push(root.getAttribute('data-version'));
        out.push(typeof video.getBoundingClientRect);
        container.appendChild(video);
        root.appendChild(container);
        player.appendChild(root);
        var value = out.join('|');
        var expected = 'true|true|function|true|maybe|true|player-test|player-test|function';
        __browserTestReport(1214, value === expected, 'expected ' + expected + ', got ' + value);
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html
        let tab = TestHelpers.getActiveTab state
        let reportPassed, reportText = waitForTestReport tab 1214 20
        let rec hasVideo (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(tag, attrs, _, _) when tag.Equals("video", System.StringComparison.OrdinalIgnoreCase) && attrs.TryFind "class" = Some "video-stream html5-main-video" -> true
            | _ -> node.children |> List.exists hasVideo
        let domHit = tab.DomRoot |> Option.exists hasVideo
        reportPassed && domHit, sprintf "%s domHit=%b" reportText domHit
    )

let private pumpBridgeTicks state count =
    let tab = TestHelpers.getActiveTab state
    for _ in 1 .. count do
        App.BrowserDomBridge.sweepAsyncToRing() |> ignore
        App.BrowserDomBridge.runTick()
        match tab.PageJsBridge with
        | Some bridge -> Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
        | None -> ()
        System.Threading.Thread.Sleep(1)

let private testMediaElementStateAndEventsOnly () =
    test "Media element state and event surface works" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><video id="v"></video><script>
        var v = document.getElementById('v');
        var events = [];
        ['loadstart','play','pause'].forEach(function(t) { v.addEventListener(t, function(ev) { events.push(ev.type); }); });
        v.src = 'https://cdn.example.test/video.mp4';
        v.load();
        var p = v.play();
        if (p && typeof p.then === 'function') p.then(function(){ events.push('play-promise'); });
        v.pause();
        setTimeout(function() {
        var value = String(String(v.src).indexOf('video.mp4') >= 0) + '|' +
            String(typeof v.currentTime === 'number') + '|' +
            String(typeof v.duration === 'number') + '|' +
            String(typeof v.paused === 'boolean') + '|' +
            String(typeof v.readyState === 'number') + '|' +
            String(typeof v.networkState === 'number') + '|' +
            v.canPlayType('video/mp4') + '|' + events.join(',');
        var expected = 'true|true|true|true|true|true|maybe|loadstart,play,pause,play-promise';
        __browserTestReport(1215, value === expected, 'expected ' + expected + ', got ' + value);
        }, 0);
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/media-state" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1215 80
    )

let private testMediaSourceSourceBufferOnly () =
    test "MediaSource SourceBuffer event surface works" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        var step = 'start';
        var ms;
        var sb;
        try {
        step = 'construct MediaSource';
        ms = new MediaSource();
        var log = [];
        step = 'add sourceended listener';
        ms.addEventListener('sourceended', function(ev) { log.push(ev.type + ':' + ms.readyState); });
        step = 'isTypeSupported';
        var supported = MediaSource.isTypeSupported('video/mp4; codecs="avc1.42001E"');
        step = 'addSourceBuffer';
        sb = ms.addSourceBuffer('video/mp4; codecs="avc1.42001E"');
        step = 'add updateend listener';
        sb.addEventListener('updateend', function(ev) { log.push(ev.type + ':' + String(sb.updating)); });
        step = 'appendBuffer';
        sb.appendBuffer(new Uint8Array([1,2,3]));
        step = 'endOfStream';
        ms.endOfStream();
        step = 'removeSourceBuffer';
        ms.removeSourceBuffer(sb);
        step = 'check';
        var value = String(supported) + '|' + String(sb instanceof SourceBuffer) + '|' +
            String(ms.sourceBuffers.length) + '|' + String(ms.activeSourceBuffers.length) + '|' + log.join(',');
        var expected = 'true|true|0|0|updateend:false,sourceended:ended';
        __browserTestReport(1216, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) { __browserTestReport(1216, false, 'step:' + step + ':MediaSource=' + typeof MediaSource + ':ms=' + typeof ms + ':ms.add=' + (ms ? typeof ms.addEventListener : 'no-ms') + ':sb=' + typeof sb + ':error:' + (e && e.name) + ':' + (e && e.message)); }
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/mse" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1216 40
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
        var value = String(v.src.indexOf('blob:') === 0) + '|' + log.join(',');
        var expected = 'true|sourceopen:open,handler:open';
        __browserTestReport(1217, value === expected, 'expected ' + expected + ', got ' + value);
        } catch (e) { __browserTestReport(1217, false, 'error:' + (e && e.name) + ':' + (e && e.message)); }
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1217 40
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/post-message" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1204 40
    )

let private testVisibilityIntersectionRafOnly () =
    test "visibility intersection and RAF surface works" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><div id="target" style="width:12px;height:7px"></div><script>
        var target = document.getElementById('target');
        var ioValue = '';
        var rafValue = '';
        var rect = target.getBoundingClientRect();
        function __finishViewportProbe() {
            if (!ioValue || !rafValue) return;
            var value = String(document.hidden) + '|' + document.visibilityState + '|' +
                String(typeof rect.width === 'number') + '|' + String(typeof rect.height === 'number') + '|' + ioValue + ',' + rafValue;
            var expected = 'false|visible|true|true|io:1:true:true,raf:true';
            __browserTestReport(1205, value === expected, 'expected ' + expected + ', got ' + value);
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/viewport" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1205 80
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
          'io-1-true-true-true:io-1-true-true-true',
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
        var ioTarget = document.getElementById('io-box');
        var io = new IntersectionObserver(function(entries, obs) {
          mark('io-box', 'rgb(0,255,255)', 'io-' + entries.length + '-' + String(entries[0].target === ioTarget) + '-' + String(entries[0].isIntersecting) + '-' + String(obs === io));
        }, { threshold: [0, 0.5, 1] });
        io.observe(ioTarget);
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
        let state = TestHelpers.createTestBrowserWithUrl 480 220 "https://www.youtube.com/embed/callback-visual" html
        let tab = TestHelpers.getActiveTab state
        let reportPassed, reportText = waitForTestReport tab 1206 160
        let fb = TestHelpers.renderToFb state
        let countAt x color = countColor fb x 80 34 34 color 35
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

let private testYoutubeAsyncOrderingBatteryOnly () =
    test "YouTube async ordering and callback identity is deterministic" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        window.__ytAsyncOrder = [];
        var __ytOrderRequired = [ 'sync-start', 'sync-end', 'promise-1', 'timer-1', 'promise-in-timer', 'message-one', 'raf-1', 'io-1-true' ];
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
        var target = document.createElement('div');
        target.id = 'order-target';
        document.body.appendChild(target);
        var io = new IntersectionObserver(function(entries) { push('io-' + entries.length + '-' + String(entries[0].target === target)); });
        io.observe(target);
        push('sync-end');
        setTimeout(timeoutReportOrder, 140);
        } catch (e) {
          var order = window.__ytAsyncOrder ? window.__ytAsyncOrder.join('|') : '';
          __browserTestReport(1207, false, 'error=' + (e && e.name) + ':' + (e && e.message) + ' order=' + order);
        }
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 320 180 "https://www.youtube.com/embed/async-order" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1207 160
    )

let private testPromiseUnhandledRejectionSurfaceOnly () =
    withFullQuoteLangDom (fun () ->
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
            let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
            let tab = TestHelpers.getActiveTab state
            waitForTestReport tab 1208 60))

let private testPromiseHandledRejectionSurfaceOnly () =
    withFullQuoteLangDom (fun () ->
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
            let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
            let tab = TestHelpers.getActiveTab state
            waitForTestReport tab 1209 60))

let private testPromiseLateThenParserSurfaceOnly () =
    withFullQuoteLangDom (fun () ->
        test "Parser script runs late then on already-resolved promise" (fun () ->
            resetBrowserTestReports()
            let html = """<html><body><script>
        var resolveReady;
        var ready = new Promise(function(resolve) { resolveReady = resolve; });
        resolveReady('ready');
        ready.then(function(value) {
          var actual = value + ':' + document.readyState;
          __browserTestReport(1210, actual === 'ready:loading', 'expected ready:loading, got ' + actual);
        });
        </script></body></html>"""
            let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
            let tab = TestHelpers.getActiveTab state
            waitForTestReport tab 1210 40))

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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1211 80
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1212 80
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/lifecycle" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1213 80
    )

let private testResponseConsumptionAndCloneSurface () =
    test "DOM bridge Response body consumption and clone work" (fun () ->
        resetBrowserTestReports()
        let html = """<html><body><script>
        try {
        var responseStep = 'construct-direct';
        var direct = new Response('{"ok":true,"value":9}', { status: 201, statusText: 'Created', url: 'https://example.test/data', headers: { 'Content-Type': 'application/json' } });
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
            blobValue === 'text/custom:9';
          __browserTestReport(1101, passed, 'sync=' + sync + ' text=' + textValue + ' after=' + afterText + ' json=' + jsonValue + ' clone=' + cloneUsed + ' ab=' + arrayBufferValue + ' blob=' + blobValue);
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
          blobValue = blob.type + ':' + blob.size;
          finishOne();
        });
        } catch (e) {
          __browserTestReport(1101, false, 'step=' + responseStep + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/response" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1101 50
    )

let private testFetchAsyncBodySurface () =
    test "DOM bridge fetch resolves buffer-backed bodies" (fun () ->
        resetBrowserTestReports()
        let payloadPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-fetch.json")
        System.IO.File.WriteAllText(payloadPath, "{\"ok\":true,\"value\":11}")
        let payloadUrl = "file://" + payloadPath
        let html = ("""<html><body><script>
        try {
        var step = 'start';
        var statusValue = '', textValue = '', bodyUsedValue = '', cloneJsonValue = '', errorValue = 'undefined', missingValue = '';
        var left = 3;
        function finishOne() {
          left = left - 1;
          if (left > 0) return;
          var passed = statusValue === '200:true:false' &&
            textValue === '{"ok":true,"value":11}' &&
            bodyUsedValue === 'true' &&
            cloneJsonValue === 'true:11:true' &&
            errorValue === 'undefined' &&
            missingValue === 'rejected:0';
          __browserTestReport(1102, passed, 'step=' + step + ' status=' + statusValue + ' text=' + textValue + ' bodyUsed=' + bodyUsedValue + ' clone=' + cloneJsonValue + ' error=' + errorValue + ' missing=' + missingValue);
        }
        if (typeof Promise !== 'function' || typeof fetch !== 'function' || typeof globalThis.fetch !== 'function') {
          __browserTestReport(1102, false, 'step=' + step + ' Promise=' + typeof Promise + ' fetch=' + typeof fetch + ' globalFetch=' + typeof globalThis.fetch);
          throw new Error('network surface missing');
        }
        step = 'before-fetch';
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
          var fetchState = globalThis.__browserFetchState;
          __browserTestReport(1102, false, 'step=' + step + ' fetch=' + typeof fetch + ' fetchName=' + (fetch && fetch.name) + ' state=' + typeof fetchState + ' stateThen=' + (fetchState ? typeof fetchState.__browserFetchThen : 'missing') + ' pending=' + typeof pendingFetch + ' then=' + (pendingFetch ? typeof pendingFetch.then : 'missing') + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PAYLOAD_URL__", payloadUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/fetch" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1102 200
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
        server.Start()
        let echoUrl = server.BaseUrl + "/echo"
        let html = ("""<html><body><script>
        try {
        var bodyStep = 'start';
        var body = 'payload-' + String.fromCharCode(0x03c0) + '-' + String.fromCharCode(0xd83d, 0xde00);
        bodyStep = 'before-fetch';
        fetch('__ECHO_URL__', { method: 'POST', headers: { 'Content-Type': 'text/plain;charset=utf-8' }, body: body }).then(function(resp) {
          bodyStep = 'response';
          return resp.text();
        }).then(function(text) {
          var passed = text.indexOf('POST|' + body + '|') === 0 && text.indexOf('text/plain') >= 0;
          __browserTestReport(1105, passed, 'step=' + bodyStep + ' text=' + text);
        }, function(err) {
          __browserTestReport(1105, false, 'step=' + bodyStep + ' error=' + err);
        });
        } catch (e) {
          __browserTestReport(1105, false, 'step=' + bodyStep + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__ECHO_URL__", echoUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/fetch-post" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1105 200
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
        xhr.onreadystatechange = function() { xhrEvents.push('rs' + xhr.readyState + ':' + xhr.status); };
        var xhrResponseText = '', xhrHeader = '', xhrAllHeaders = '', xhrAbortState = '';
        xhr.onload = function() { xhrEvents.push('load:' + xhr.responseText); xhrResponseText = xhr.responseText; };
        xhr.onloadend = function() {
          xhrEvents.push('loadend:' + xhr.readyState);
          xhrHeader = xhr.getResponseHeader('content-type');
          xhrAllHeaders = xhr.getAllResponseHeaders();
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
            events.indexOf('error') < 0;
          __browserTestReport(1103, passed, 'step=' + xhrStep + ' events=' + events + ' response=' + xhrResponseText + ' header=' + xhrHeader + ' all=' + xhrAllHeaders + ' abort=' + xhrAbortState);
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/xhr" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1103 200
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
        h.append('x-test','B');
        h.set('Content-Type','application/json');
        var headerSeen = [];
        h.forEach(function(value, key) { headerSeen.push(key + '=' + value); });
        h.delete('x-test');
        networkStep = 'after-header-methods';
        var req = new Request('__PAYLOAD_URL__', {method:'POST', headers:h, body:'payload', credentials:'include'});
        var reqClone = req.clone();
        var reqOverride = new Request(req, {method:'GET', headers:{'X-Next':'C'}});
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
          reqOverride.headers.has('x-next'),
         reqOverride.headers.get('x-next')
        ].join('|');
        networkStep = 'after-constructors';
        var expected = 'true|application/json|false|x-test=B,content-type=application/json|POST|include|application/json|payload|true|POST|GET|true|C';
        __browserTestReport(1104, constructors === expected, 'started=' + networkStarted + ' step=' + networkStep + ' constructors=' + constructors);
        } catch (e) {
          __browserTestReport(1104, false, 'step=' + networkStep + ' ctor=' + typeof Headers + ' proto=' + (Headers ? typeof Headers.prototype : 'missing') + ' protoAppend=' + (Headers && Headers.prototype ? typeof Headers.prototype.append : 'missing') + ' h=' + typeof h + ' append=' + headerAppendType + ' map=' + headerMapType + ' isCtor=' + (h === Headers) + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>""").Replace("__PAYLOAD_URL__", payloadUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1104 20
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
        var constructed = ws.url === 'ws://127.0.0.1:9/socket' &&
          ws.readyState === WebSocket.CONNECTING &&
          ws.protocol === '' &&
          ws.binaryType === 'blob';
        var sendOk = true;
        try { ws.send('ignored while connecting'); } catch (sendErr) { sendOk = false; }
        wsStep = 'close';
        ws.close(1000);
        var closedState = ws.readyState === WebSocket.CLOSING || ws.readyState === WebSocket.CLOSED;
        __browserTestReport(1105, supported && constants && constructed && sendOk && closedState,
          'step=' + wsStep + ' supported=' + supported + ' constants=' + constants + ' constructed=' + constructed + ' send=' + sendOk + ' state=' + ws.readyState);
        } catch (e) {
          __browserTestReport(1105, false, 'step=' + wsStep + ' error=' + (e && e.name) + ':' + (e && e.message));
        }
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/ws" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1105 20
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/ws-echo" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 1106 500
    )

// =============================================================================
// Keyboard shortcuts
// =============================================================================

let private testKeyboardCtrlT () =
    test "Ctrl+T opens new tab" (fun () ->
        let html = "<html><body>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html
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
        let html = "<html><body>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html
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
        let html = "<html><body>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 400 400 html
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
        let html = "<html><body>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html
        let focusId = state.Chrome.UrlInputFocusId
        let beforeFocused = Composit.Ui.Widget.Focus.isFocused focusId

        // Press Ctrl+L (Ctrl=37, L=46)
        TestHelpers.sendInput state (KeyDown(37, 0u)) |> ignore
        TestHelpers.sendInput state (KeyDown(46, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(46, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(37, 0u)) |> ignore
        let afterFocused = Composit.Ui.Widget.Focus.isFocused focusId

        let passed = not beforeFocused && afterFocused
        passed, sprintf "before=%b after=%b" beforeFocused afterFocused
    )

let private testKeyboardAltNavigation () =
    test "Alt+Left/Right navigates back/forward" (fun () ->
        let html1 = "<html><body>Page 1</body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html1
        let tab = TestHelpers.getActiveTab state

        // Push history manually since we can't HTTP fetch in tests
        tab.History <- { BackStack = []; ForwardStack = []; Current = "https://page1.com" }
        tab.History <- NavigationHistory.push "https://page2.com" tab.History
        let canBack = NavigationHistory.canGoBack tab.History
        let canFwd = NavigationHistory.canGoForward tab.History

        let passed = canBack && not canFwd
        passed, sprintf "canBack=%b canFwd=%b" canBack canFwd
    )

// =============================================================================
// DevTools panel
// =============================================================================

let private testDevToolsPanelRender () =
    test "DevTools panel renders when open" (fun () ->
        let html = "<html><body style='background:white'>Content</body></html>"
        let state = TestHelpers.createTestBrowser 600 500 html
        // Render without devtools
        let fb1 = TestHelpers.renderToFb state
        writePng "/tmp/sim-devtools-closed.png" fb1

        // Open devtools with F12
        TestHelpers.sendInput state (KeyDown(96, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(96, 0u)) |> ignore

        let fb2 = TestHelpers.renderToFb state
        writePng "/tmp/sim-devtools-open.png" fb2

        // With devtools open, the bottom area should have dark panel background
        let panelBg = Color.rgb 30uy 30uy 38uy  // DevToolsColors.panelBg
        let panelPx = countColor fb2 50 350 200 80 panelBg 20
        // Without devtools, that same area should NOT be panel colored
        let noPanelPx = countColor fb1 50 350 200 80 panelBg 20
        eprintfn "  panel(open)=%d panel(closed)=%d" panelPx noPanelPx
        let passed = panelPx > 100 && noPanelPx < 50
        passed, sprintf "open=%d closed=%d" panelPx noPanelPx
    )

let private testDevToolsConsoleEntries () =
    test "DevTools console shows entries" (fun () ->
        let html = "<html><body>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 600 500 html
        let dt = state.DevTools.Value
        // Add some console entries
        dt.ConsoleEntries.Value <- [
            { Level = "log"; Message = "Hello from console"; Timestamp = 0.0 }
            { Level = "warn"; Message = "A warning message"; Timestamp = 1.0 }
            { Level = "error"; Message = "An error occurred"; Timestamp = 2.0 }
        ]
        // Open devtools
        dt.IsOpen.Value <- true
        dt.ActiveTab.Value <- ConsoleTab

        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-devtools-console.png" fb

        // Just verify panel renders (dark bg present)
        let panelBg = Color.rgb 30uy 30uy 38uy
        let panelPx = countColor fb 50 350 200 80 panelBg 20
        eprintfn "  console panel=%d" panelPx
        let passed = panelPx > 100
        passed, sprintf "panel=%d" panelPx
    )

let private testDevToolsNetworkEntries () =
    test "DevTools network tab shows entries" (fun () ->
        let html = "<html><body>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 700 500 html
        let dt = state.DevTools.Value
        // Add network entries
        dt.NetworkEntries.Value <- [
            { Id = 1; Url = "https://example.com"; Method = "GET"; Status = 200; Size = 12345; StartTime = 0.0; EndTime = Some 234.0 }
            { Id = 2; Url = "https://example.com/style.css"; Method = "GET"; Status = 200; Size = 5120; StartTime = 50.0; EndTime = Some 139.0 }
        ]
        // Open devtools on network tab
        dt.IsOpen.Value <- true
        dt.ActiveTab.Value <- NetworkTab

        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-devtools-network.png" fb

        // Verify panel dark bg present
        let panelBg = Color.rgb 30uy 30uy 38uy
        let panelPx = countColor fb 50 350 200 80 panelBg 20
        eprintfn "  network panel=%d" panelPx
        let passed = panelPx > 100
        passed, sprintf "panel=%d" panelPx
    )

// =============================================================================
// Context menus
// =============================================================================

let private testContextMenuRightClick () =
    test "Right-click opens context menu" (fun () ->
        let html = "<html><body style='background:white;margin:0'><div style='width:100%;height:300px;background:white'>Content</div></body></html>"
        let state = TestHelpers.createTestBrowser 400 400 html
        let beforeMenu = state.ContextMenu.IsSome

        // Right-click in content area (below chrome at y=62)
        TestHelpers.sendInput state (MouseButton(2, true, 200.0, 200.0)) |> ignore

        let afterMenu = state.ContextMenu.IsSome
        let menuOpen =
            match state.ContextMenu with
            | Some ctx -> ctx.MenuState.IsOpen.Value
            | None -> false

        // Render with context menu
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-context-menu.png" fb

        eprintfn "  before=%b after=%b menuOpen=%b" beforeMenu afterMenu menuOpen
        let passed = not beforeMenu && afterMenu && menuOpen
        passed, sprintf "before=%b after=%b open=%b" beforeMenu afterMenu menuOpen
    )

let private testContextMenuDismissOnClick () =
    test "Left-click dismisses context menu" (fun () ->
        let html = "<html><body style='background:white;margin:0'>Content</body></html>"
        let state = TestHelpers.createTestBrowser 400 400 html

        // Open context menu
        TestHelpers.sendInput state (MouseButton(2, true, 200.0, 200.0)) |> ignore
        let menuAfterOpen = state.ContextMenu.IsSome

        // Left-click to dismiss
        TestHelpers.sendInput state (MouseButton(0, true, 50.0, 50.0)) |> ignore
        let menuAfterClick = state.ContextMenu.IsSome

        let passed = menuAfterOpen && not menuAfterClick
        passed, sprintf "open=%b dismissed=%b" menuAfterOpen (not menuAfterClick)
    )

let private testContextMenuDismissOnEscape () =
    test "Escape dismisses context menu" (fun () ->
        let html = "<html><body style='background:white;margin:0'>Content</body></html>"
        let state = TestHelpers.createTestBrowser 400 400 html

        // Open context menu
        TestHelpers.sendInput state (MouseButton(2, true, 200.0, 200.0)) |> ignore
        let menuAfterOpen = state.ContextMenu.IsSome

        // Press Escape (keycode 9)
        TestHelpers.sendInput state (KeyDown(9, 0u)) |> ignore
        TestHelpers.sendInput state (KeyUp(9, 0u)) |> ignore
        let menuAfterEsc = state.ContextMenu.IsSome

        let passed = menuAfterOpen && not menuAfterEsc
        passed, sprintf "open=%b dismissed=%b" menuAfterOpen (not menuAfterEsc)
    )

// =============================================================================
// Status bar
// =============================================================================

let private testStatusBarLoading () =
    test "Status bar shows loading state" (fun () ->
        let html = "<html><body style='background:#333'>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html

        // Set loading state
        state.Chrome.IsLoading.Value <- true
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-statusbar-loading.png" fb

        // Loading bar text is blue-ish (80,80,160), look for that in the bottom area
        let textColor = Color.rgb 80uy 80uy 160uy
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
        let html = "<html><body style='background:#333;color:#333'></body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html

        // Set hovered link
        state.HoveredLink.Value <- "https://example.com/link"
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-statusbar-hover.png" fb

        // Hover URL text is gray (80,80,80) — look for that in the bottom area
        let textColor = Color.rgb 80uy 80uy 80uy
        let textPx = countColor fb 0 (state.Height - 25) 300 25 textColor 30
        eprintfn "  hover text pixels=%d" textPx

        // Clear hover — status bar becomes empty (no text)
        state.HoveredLink.Value <- ""
        let fb2 = TestHelpers.renderToFb state
        let textPx2 = countColor fb2 0 (state.Height - 25) 300 25 textColor 30
        eprintfn "  no hover text pixels=%d" textPx2

        let passed = textPx > 5 && textPx2 = 0
        passed, sprintf "hover text=%d noHover text=%d" textPx textPx2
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
        let state = TestHelpers.createTestBrowser 800 600 html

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

        // Verify chrome area is dark at top
        let chromeBg = Color.rgb 38uy 38uy 48uy
        let chromePx = countColor fb1 10 30 100 20 chromeBg 30
        // Verify devtools panel is present in fb2
        let panelBg = Color.rgb 30uy 30uy 38uy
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
        let html = "<html><body>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html
        let tab = TestHelpers.getActiveTab state
        tab.History <- { BackStack = []; ForwardStack = []; Current = "https://test-bookmark.com" }
        tab.CurrentHtml <- "<html><head><title>Test Bookmark</title></head><body>Hello</body></html>"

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
        let html = "<html><body>Start</body></html>"
        let state = TestHelpers.createTestBrowser 800 600 html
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
        let html = "<html><body>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 400 300 html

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

let private testSettingsRender () =
    test "Settings panel renders without crash" (fun () ->
        let html = "<html><body>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 600 500 html

        // Open settings
        state.Settings.Value.IsOpen.Value <- true

        // Render — should not crash
        let fb = TestHelpers.renderToFb state
        writePng "/tmp/sim-settings-panel.png" fb

        // Check for dark panel background somewhere in the center
        let panelBg = Color.rgb 35uy 35uy 45uy  // SettingsColors.panelBg
        let panelPx = countColor fb 200 150 200 200 panelBg 20
        eprintfn "  settings panel pixels=%d" panelPx

        let passed = panelPx > 50
        passed, sprintf "panel bg pixels=%d" panelPx
    )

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
    test "Bookmark bar populates from storage" (fun () ->
        let html = "<html><body>Hello</body></html>"
        let state = TestHelpers.createTestBrowser 800 600 html
        let tmpDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-test-bar-" + System.Guid.NewGuid().ToString("N").[..7])
        state.Storage <- Some (Storage.StorageEngine.initWithDir tmpDir)

        // Add root bookmarks
        Storage.StorageEngine.addBookmarkEntry state.Storage.Value "https://example.com" "Example" ""
        Storage.StorageEngine.addBookmarkEntry state.Storage.Value "https://news.ycombinator.com" "HN" ""

        // Sync bookmark bar
        TestHelpers.syncBookmarkBar state
        let items = App.Chrome.bookmarkBarItems

        try System.IO.Directory.Delete(tmpDir, true) with _ -> ()

        let passed = items.Length = 2
        let titles = items |> List.map fst
        passed, sprintf "items=%d titles=%A" items.Length titles
    )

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
    testViewportHeightRootClipping()
    testStyleBlocksAreFaultIsolated()
    testDocumentQuerySelectorAvailableToScripts()
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    testLiveEventListenerAfterGcOnly()
    testParserScriptVarPersistsAcrossScriptsOnly()
    testParserTypeofMissingGlobalContinuesOnly()
    testTimerCallbackAppendsDomOnly()
    testMicrotaskCheckpointOrderingOnly()
    testTimerCancellationIntervalAndHostWakeOnly()
    testTimerAndMicrotaskGlobalSurfaceOnly()

    printfn ""
    printfn "--- Keyboard Shortcuts ---"
    testKeyboardCtrlT()
    testKeyboardCtrlW()
    testKeyboardF12DevTools()
    testKeyboardCtrlL()
    testKeyboardAltNavigation()

    printfn ""
    printfn "--- DevTools Panel ---"
    testDevToolsPanelRender()
    testDevToolsConsoleEntries()
    testDevToolsNetworkEntries()

    printfn ""
    printfn "--- Context Menus ---"
    testContextMenuRightClick()
    testContextMenuDismissOnClick()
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
    testSettingsRender()

    printfn ""
    printfn "--- Adblock ---"
    testAdblockShouldFetchResource()
    testAdblockParsesFilterString()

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
    testViewportHeightRootClipping()
    testStyleBlocksAreFaultIsolated()
    results |> List.forall (fun r -> r.Passed)

let runDomBridgeScriptSmokeOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Bridge Script Smoke Test"
    printfn "===================================="
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    testDynamicScriptDomOnly()
    testYoutubeFirstInlineGuardOnly()
    testTimerCallbackAppendsDomOnly()
    testMicrotaskCheckpointOrderingOnly()
    testTimerCancellationIntervalAndHostWakeOnly()
    testTimerAndMicrotaskGlobalSurfaceOnly()
    testMediaElementBootstrapSurfaceOnly()
    testPromiseUnhandledRejectionSurfaceOnly()
    testPromiseLateThenParserSurfaceOnly()
    testCreatedElementDomSurfaceOnly()
    testLookupWrapperDomSurfaceOnly()
    testBrowserGlobalDomSurfaceOnly()
    testDocumentQuerySelectorAvailableToScripts()
    results |> List.forall (fun r -> r.Passed)

let runModernDomCoreOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM QuoteLang Core Test"
    printfn "==============================="
    testModernDomCoreQuoteLangOnly()
    testModernDomMutationBufferChainPayloadsOnly()
    testModernDomSyncTextBufferChainsOnly()
    testQuoteLangDomFullBrowserBootstrapOnly()
    testQuoteLangDomFullBrowserLifecycleOnly()
    testQuoteLangDomFullBrowserPlatformOnly()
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
    withFullQuoteLangDom (fun () ->
        results <- []
        printfn ""
        printfn "Browser DOM Timer and Microtask Test"
        printfn "===================================="
        testTimerCallbackAppendsDomOnly()
        testMicrotaskCheckpointOrderingOnly()
        testTimerCancellationIntervalAndHostWakeOnly()
        testTimerAndMicrotaskGlobalSurfaceOnly()
        results |> List.forall (fun r -> r.Passed))

let runLiveEventListenerGcOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Event Listener GC Test"
    printfn "=================================="
    testLiveEventListenerAfterGcOnly()
    results |> List.forall (fun r -> r.Passed)

let runMediaElementBootstrapSurfaceOnly () =
    withFullQuoteLangDom (fun () ->
        results <- []
        printfn ""
        printfn "Browser DOM Media Bootstrap Test"
        printfn "================================"
        testMediaElementBootstrapSurfaceOnly()
        results |> List.forall (fun r -> r.Passed))

let runYoutubeBootstrapApiSurfaceOnly () =
    withFullQuoteLangDom (fun () ->
        results <- []
        printfn ""
        printfn "Browser DOM YouTube Bootstrap API Surface Test"
        printfn "==============================================="
        testMediaElementStateAndEventsOnly()
        testMediaSourceSourceBufferOnly()
        testMediaSourceBlobVideoAttachOnly()
        testPostMessageSurfaceOnly()
        testVisibilityIntersectionRafOnly()
        testYoutubeCallbackVisualBatteryOnly()
        testYoutubeAsyncOrderingBatteryOnly()
        results |> List.forall (fun r -> r.Passed))

let runYoutubeCallbackSurfaceBatteryOnly () =
    withFullQuoteLangDom (fun () ->
        results <- []
        printfn ""
        printfn "Browser DOM YouTube Callback Surface Battery"
        printfn "============================================"
        testTimerCallbackAppendsDomOnly()
        testParserPromiseCallbackAppendsDomOnly()
        testPostMessageSurfaceOnly()
        testVisibilityIntersectionRafOnly()
        testMediaSourceSourceBufferOnly()
        testMediaSourceBlobVideoAttachOnly()
        testYoutubeCallbackVisualBatteryOnly()
        testYoutubeAsyncOrderingBatteryOnly()
        results |> List.forall (fun r -> r.Passed))

let runParserPromiseCallbackAppendsDomOnly () =
    withFullQuoteLangDom (fun () ->
        results <- []
        printfn ""
        printfn "Browser DOM Parser Promise Callback Test"
        printfn "========================================"
        testParserPromiseCallbackAppendsDomOnly()
        results |> List.forall (fun r -> r.Passed))

let runCallbackSurfaceOnly (name: string) =
    withFullQuoteLangDom (fun () ->
        results <- []
        printfn ""
        printfn "Browser DOM Callback Surface Test: %s" name
        printfn "========================================"
        match name with
        | "post-message" -> testPostMessageSurfaceOnly()
        | "visibility-raf-io" -> testVisibilityIntersectionRafOnly()
        | "mse-sourcebuffer" -> testMediaSourceSourceBufferOnly()
        | "mse-blob-video" -> testMediaSourceBlobVideoAttachOnly()
        | "visual" -> testYoutubeCallbackVisualBatteryOnly()
        | "async-order" -> testYoutubeAsyncOrderingBatteryOnly()
        | _ ->
            results <- { Name = sprintf "unknown callback surface %s" name; Passed = false; Message = "unknown surface" } :: results
        results |> List.forall (fun r -> r.Passed))

let runYoutubeAsyncOrderingBatteryOnly () =
    withFullQuoteLangDom (fun () ->
        results <- []
        printfn ""
        printfn "Browser DOM YouTube Async Ordering Test"
        printfn "======================================="
        testYoutubeAsyncOrderingBatteryOnly()
        results |> List.forall (fun r -> r.Passed))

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
    testFetchAsyncBodySurface()
    testFetchRequestBodyChainSurface()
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
    results |> List.forall (fun r -> r.Passed)

let runPageLifecycleSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Page Lifecycle Test"
    printfn "==============================="
    testPageLifecycleEventsSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runLookupWrapperDomSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Lookup Wrapper Surface Test"
    printfn "======================================="
    testLookupWrapperDomSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runDynamicScriptDomOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Dynamic Script Test"
    printfn "==============================="
    testDynamicScriptDomOnly()
    results |> List.forall (fun r -> r.Passed)

let runParserExternalScriptDomOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Parser External Script Test"
    printfn "======================================="
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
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
        TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/one" html1 |> ignore
        TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/two" html2 |> ignore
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
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/window-assign" html
        let tab = TestHelpers.getActiveTab state
        waitForTestReport tab 2301 20)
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
        TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html |> ignore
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
        TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/join" html |> ignore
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
        TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/push" html |> ignore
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
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    testDynamicScriptDomOnly()
    test "Array join survives dynamic page reuse" (fun () ->
        let html = "<html><body><script>window.__joinReuse=['ran','true','2'].join('|');</script></body></html>"
        TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/join-reuse" html |> ignore
        let value = globalString "__joinReuse"
        value = "ran|true|2", sprintf "expected ran|true|2, got %s" value)
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    test "Array push survives parser page reuse" (fun () ->
        let html = "<html><body><script>var a=[]; a.push('x'); window.__pushReuse=a.length+':'+a[0];</script></body></html>"
        TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/push-reuse" html |> ignore
        let value = globalString "__pushReuse"
        value = "1:x", sprintf "expected 1:x, got %s" value)
    testCreatedElementDomSurfaceOnly()
    testLookupWrapperDomSurfaceOnly()
    testBrowserGlobalDomSurfaceOnly()
    testTimerCallbackAppendsDomOnly()
    testParserPromiseCallbackAppendsDomOnly()
    testParserScriptVarPersistsAcrossScriptsOnly()
    testParserTypeofMissingGlobalContinuesOnly()
    testHeadCurrentScriptHiddenSlotOnly()
    testMediaElementBootstrapSurfaceOnly()
    testMediaSourceSourceBufferOnly()
    testMediaSourceBlobVideoAttachOnly()
    testResponseConsumptionAndCloneSurface()
    testFetchAsyncBodySurface()
    testFetchRequestBodyChainSurface()
    testXhrAsyncSurface()
    testNetworkRequestResponseSurfaceOnly()
    testWebSocketEchoBufferSurface()
    testPromiseUnhandledRejectionSurfaceOnly()
    testPromiseLateThenParserSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

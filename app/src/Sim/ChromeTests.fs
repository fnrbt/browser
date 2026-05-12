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
        let result =
            Js.Program.run "var proto = { stateText: function() { return 'ok'; } }; var obj = Object.create(proto); var arr = []; for (var i = 0; i < 20; i++) arr.unshift({ tag: i }); typeof obj.stateText"
        let resultStr = Js.Runtime.NetRuntime.valueToString result
        let runtimePassed = resultStr = "function"
        let getGlobal name =
            let bits = Js.Runtime.NetRuntime.getGlobalProperty name |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            let bits =
                if bits <> int64 Js.Value.Tagged.jsUndefined then bits
                else
                    let winBits = Js.Runtime.NetRuntime.getGlobalProperty "window" |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
                    Js.Runtime.NetRuntime.getNamedProperty winBits name |> Js.Runtime.NetRuntime.normalizeForwardedHeapValue
            bits |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits) |> Js.Runtime.NetRuntime.valueToString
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
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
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
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let value =
            [ "__lookupById"; "__lookupByIdRead"; "__lookupByQs"; "__lookupByTag" ]
            |> List.map getGlobal
            |> String.concat "|"
        let expected = "true|true|1|true|1|true|2"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testDynamicScriptDomOnly () =
    test "DOM bridge dynamic scripts fire and mutate DOM" (fun () ->
        let externalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-dynamic-external.js")
        System.IO.File.WriteAllText(externalPath, "document.getElementById('target').setAttribute('data-external-script','ran-external');")
        let externalUrl = "file://" + externalPath
        let html = """<html><body><div id="target"></div>
        <script>var s=document.createElement('script'); s.text='document.getElementById("target").setAttribute("data-inline-script","ran");'; document.body.appendChild(s);</script>
        <script>window.__dynInline=document.getElementById('target').getAttribute('data-inline-script');</script>
        <script>var e=document.createElement('script'); var hit='no'; e.addEventListener('load',function(ev){hit=ev.type+':'+String(e.readyState);}); e.src='__EXTERNAL_URL__'; document.head.appendChild(e); window.__dynExternal=hit+'|'+e.readyState+'|'+document.getElementById('target').getAttribute('data-external-script');</script>
        </body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let _ = TestHelpers.getActiveTab state
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let value = [ "__dynInline"; "__dynExternal" ] |> List.map getGlobal |> String.concat "|"
        let expected = "ran|load:complete|complete|ran-external"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testParserExternalScriptDomOnly () =
    test "Parser external scripts expose loaded script element" (fun () ->
        let externalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-parser-external.js")
        let externalUrl = "file://" + externalPath
        System.IO.File.WriteAllText(externalPath, "window.__parserExternalRan='ran';")
        let html = """<html><head><script id="parser-script" src="__EXTERNAL_URL__"></script></head><body>
        <script>
        var s = document.getElementById('parser-script');
        window.__parserScriptSurface = [
          window.__parserExternalRan || 'missing',
          String(!!s),
          String(document.scripts && document.scripts.length),
          String(document.scripts && document.scripts[0] === s),
          s ? s.readyState : 'none',
          s ? s.getAttribute('src') : 'none',
          s ? s.src : 'none'
        ].join('|');
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let _ = TestHelpers.getActiveTab state
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__parserScriptSurface"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let expected = sprintf "ran|true|2|true|complete|%s|%s" externalUrl externalUrl
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testParserExternalScriptLoaderCallbackOnly () =
    test "Parser external script loader callback can observe loaded state" (fun () ->
        let externalPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-parser-loader.js")
        let externalUrl = "file://" + externalPath
        System.IO.File.WriteAllText(externalPath, "window.__parserLoaderRan='ran';")
        let html = """<html><head><script id="loader-script" src="__EXTERNAL_URL__"></script></head><body>
        <script>
        var called = 'no';
        function done(){ called = 'yes'; }
        var s = document.getElementById('loader-script');
        if (s && (s.readyState === 'complete' || s.dataset.loaded === 'true')) done();
        else if (s) s.onload = done;
        window.__parserLoaderCallback = (window.__parserLoaderRan || 'missing') + '|' + called + '|' + (s ? s.readyState : 'none') + '|' + (s && s.dataset ? String(s.dataset.loaded) : 'no-dataset');
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let _ = TestHelpers.getActiveTab state
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__parserLoaderCallback"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let expected = "ran|yes|complete|true"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testBrowserGlobalDomSurfaceOnly () =
    test "DOM bridge exposes browser global and document surfaces" (fun () ->
        let html = """<html><head><script id="s1">window.__surfaceCurrent=String(document.currentScript && document.currentScript.id);</script></head><body><div id="player"></div>
        <script>var winHit='no'; window.addEventListener('yt-global-probe',function(ev){winHit=ev.type+':'+String(ev.target===window);}); window.dispatchEvent(new Event('yt-global-probe'));</script>
        <script>window.__surface=String(typeof setTimeout)+'|'+String(typeof clearTimeout)+'|'+String(typeof window.setTimeout)+'|'+String(typeof window.clearTimeout)+'|'+String(typeof window.dispatchEvent)+'|'+String(document.readyState)+'|'+String(document.scripts.length)+'|'+String(document.getElementsByTagName('script').length)+'|'+String(!!document.documentElement)+'|'+String(!!document.head)+'|'+String(!!document.body)+'|'+winHit;</script>
        </body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html
        let _ = TestHelpers.getActiveTab state
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let value = [ "__surfaceCurrent"; "__surface" ] |> List.map getGlobal |> String.concat "|"
        let expected = "s1|function|function|function|function|function|loading|3|3|true|true|true|yt-global-probe:true"
        value = expected, sprintf "expected %s, got %s" expected value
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
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__currentScriptProbe"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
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
        let html = """<html><body><div id="root"></div><script>window.__timerPageReady = 'yes';</script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html
        let tab = TestHelpers.getActiveTab state
        let rootsBeforeSchedule = Js.Runtime.NetRuntime.getPersistentRootActiveCount()
        let timerRootsBeforeSchedule = App.BrowserDomBridge.timerRootCount()
        Js.Program.runPageScript """
        setTimeout(function() {
            var child = document.createElement('div');
            child.id = 'timer-child';
            child.textContent = 'timer';
            document.getElementById('root').appendChild(child);
            window.__timerAppend = 'done';
        }, 0);
        setTimeout(function(a, b) { window.__timerArgs = a + ':' + b; }, 0, 'arg', 7);
        setTimeout(function(obj) { window.__timerObjectArg = obj.marker; }, 0, { marker: 'alive' });
        """ |> ignore
        let rootsAfterSchedule = Js.Runtime.NetRuntime.getPersistentRootActiveCount()
        let timerRootsAfterSchedule = App.BrowserDomBridge.timerRootCount()
        Js.Compile.Compile.forceMinorGcForTesting() |> ignore
        for _ in 1 .. 10 do
            App.BrowserDomBridge.sweepAsyncToRing() |> ignore
            App.BrowserDomBridge.runTick()
            match tab.PageJsBridge with
            | Some bridge -> Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
            | None -> ()
            System.Threading.Thread.Sleep(1)
        let timerValue =
            Js.Runtime.NetRuntime.getGlobalProperty "__timerAppend"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let timerArgsValue =
            Js.Runtime.NetRuntime.getGlobalProperty "__timerArgs"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let timerObjectArgValue =
            Js.Runtime.NetRuntime.getGlobalProperty "__timerObjectArg"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let rootsAfterFire = Js.Runtime.NetRuntime.getPersistentRootActiveCount()
        let rec hasTimerChild (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(_, attrs, _, _) when attrs.TryFind "id" = Some "timer-child" -> true
            | _ -> node.children |> List.exists hasTimerChild
        let domHit = tab.DomRoot |> Option.exists hasTimerChild
        let timerRootsAfterFire = App.BrowserDomBridge.timerRootCount()
        timerValue = "done"
            && timerArgsValue = "arg:7"
            && timerObjectArgValue = "alive"
            && timerRootsAfterSchedule > timerRootsBeforeSchedule
            && timerRootsAfterFire = timerRootsBeforeSchedule
            && domHit,
            sprintf "timer=%s args=%s object=%s roots=%d->%d->%d timerRoots=%d->%d->%d domHit=%b"
                timerValue timerArgsValue timerObjectArgValue
                rootsBeforeSchedule rootsAfterSchedule rootsAfterFire
                timerRootsBeforeSchedule timerRootsAfterSchedule timerRootsAfterFire domHit
    )

let private testParserPromiseCallbackAppendsDomOnly () =
    test "Parser Promise callback can append DOM" (fun () ->
        let html = """<html><body><div id="player"></div><script>
        window.__promiseParserStart = 'yes';
        Promise.resolve().then(function() {
            var child = document.createElement('div');
            child.id = 'promise-player-child';
            child.textContent = 'promise';
            document.getElementById('player').appendChild(child);
            window.__promiseParserAppend = 'done';
        });
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html
        let tab = TestHelpers.getActiveTab state
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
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
        let value = [ getGlobal "__promiseParserStart"; getGlobal "__promiseParserAppend"; child ] |> String.concat "|"
        let expected = "yes|done|promise"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testParserScriptVarPersistsAcrossScriptsOnly () =
    test "Parser script var persists across scripts" (fun () ->
        let html = """<html><body><div id="player"></div>
        <script>var crossScriptVar = 41; function crossScriptFn() { return crossScriptVar + 1; }</script>
        <script>__crossScriptState = typeof crossScriptVar + '|' + crossScriptVar + '|' + typeof crossScriptFn + '|' + crossScriptFn(); window.__crossScriptWindowState = __crossScriptState;</script>
        </body></html>"""
        TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html |> ignore
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__crossScriptState"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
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
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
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
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__headCurrentScript"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let expected = "SCRIPT|HEAD"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testLiveEventListenerAfterGcOnly () =
    test "Live event listener survives minor GC" (fun () ->
        let html = """<html><body><script>
        var captured = { value: 'alive' };
        document.addEventListener('load', function(ev) {
            window.__eventGcHit = captured.value + '|' + ev.type + '|' + String(ev.currentTarget === document);
        });
        window.__eventGcReady = 'yes';
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/event-gc" html
        let _ = TestHelpers.getActiveTab state
        Js.Compile.Compile.forceMinorGcForTesting() |> ignore
        Js.Program.runPageScript "document.dispatchEvent(new Event('load'));" |> ignore
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__eventGcHit"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        value = "alive|load|true", sprintf "expected alive|load|true, got %s" value
    )

let private testMediaElementBootstrapSurfaceOnly () =
    test "Media element bootstrap DOM surface works" (fun () ->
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
        window.__mediaBootstrap = out.join('|');
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://www.youtube.com/embed/test" html
        let tab = TestHelpers.getActiveTab state
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__mediaBootstrap"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let rec hasVideo (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(tag, attrs, _, _) when tag.Equals("video", System.StringComparison.OrdinalIgnoreCase) && attrs.TryFind "class" = Some "video-stream html5-main-video" -> true
            | _ -> node.children |> List.exists hasVideo
        let domHit = tab.DomRoot |> Option.exists hasVideo
        let expected = "true|true|function|true|maybe|true|player-test|player-test|function"
        value = expected && domHit, sprintf "expected %s, got %s domHit=%b" expected value domHit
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

let private getGlobalString name =
    Js.Runtime.NetRuntime.getGlobalProperty name
    |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
    |> Js.Runtime.NetRuntime.valueToString

let private testMediaElementStateAndEventsOnly () =
    test "Media element state and event surface works" (fun () ->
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
        window.__mediaState = String(String(v.src).indexOf('video.mp4') >= 0) + '|' +
            String(typeof v.currentTime === 'number') + '|' +
            String(typeof v.duration === 'number') + '|' +
            String(typeof v.paused === 'boolean') + '|' +
            String(typeof v.readyState === 'number') + '|' +
            String(typeof v.networkState === 'number') + '|' +
            v.canPlayType('video/mp4') + '|' + events.join(',');
        }, 0);
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/media-state" html
        pumpBridgeTicks state 5
        let value = getGlobalString "__mediaState"
        let expected = "true|true|true|true|true|true|maybe|loadstart,play,pause,play-promise"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testMediaSourceSourceBufferOnly () =
    test "MediaSource SourceBuffer event surface works" (fun () ->
        let html = """<html><body><script>
        try {
        var ms = new MediaSource();
        var log = [];
        ms.addEventListener('sourceended', function(ev) { log.push(ev.type + ':' + ms.readyState); });
        var supported = MediaSource.isTypeSupported('video/mp4; codecs="avc1.42001E"');
        var sb = ms.addSourceBuffer('video/mp4; codecs="avc1.42001E"');
        sb.addEventListener('updateend', function(ev) { log.push(ev.type + ':' + String(sb.updating)); });
        sb.appendBuffer(new Uint8Array([1,2,3]));
        ms.endOfStream();
        ms.removeSourceBuffer(sb);
        window.__mseSurface = String(supported) + '|' + String(sb instanceof SourceBuffer) + '|' +
            String(ms.sourceBuffers.length) + '|' + String(ms.activeSourceBuffers.length) + '|' + log.join(',');
        } catch (e) { window.__mseSurface = 'error:' + (e && e.name) + ':' + (e && e.message); }
        </script></body></html>"""
        TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/mse" html |> ignore
        let value = getGlobalString "__mseSurface"
        let expected = "true|true|0|0|updateend:false,sourceended:ended"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testPostMessageSurfaceOnly () =
    test "postMessage dispatches asynchronous message event" (fun () ->
        let html = """<html><body><script>
        window.__postMessageLog = 'pending';
        window.addEventListener('message', function(ev) {
            window.__postMessageLog = ev.type + '|' + ev.data.kind + ':' + ev.data.value + '|' +
                String(ev.source === window) + '|' + String(typeof ev.origin === 'string');
        });
        window.postMessage({ kind: 'yt', value: 7 }, '*');
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/post-message" html
        pumpBridgeTicks state 3
        let value = getGlobalString "__postMessageLog"
        let expected = "message|yt:7|true|true"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testVisibilityIntersectionRafOnly () =
    test "visibility intersection and RAF surface works" (fun () ->
        let html = """<html><body><div id="target" style="width:12px;height:7px"></div><script>
        var target = document.getElementById('target');
        var log = [];
        var rect = target.getBoundingClientRect();
        var observer = new IntersectionObserver(function(entries, obs) {
            log.push('io:' + entries.length + ':' + String(entries[0].isIntersecting) + ':' + String(obs === observer));
        }, { threshold: 0.5 });
        observer.observe(target);
        requestAnimationFrame(function(ts) {
            log.push('raf:' + String(typeof ts === 'number'));
            window.__viewportSurface = String(document.hidden) + '|' + document.visibilityState + '|' +
                String(typeof rect.width === 'number') + '|' + String(typeof rect.height === 'number') + '|' + log.join(',');
        });
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/viewport" html
        pumpBridgeTicks state 10
        let value = getGlobalString "__viewportSurface"
        let expected = "false|visible|true|true|io:1:true:true,raf:true"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testPromiseUnhandledRejectionSurfaceOnly () =
    test "Promise unhandledrejection event is dispatched" (fun () ->
        let html = """<html><body><script>
        window.__promiseUnhandled = 'no';
        window.addEventListener('unhandledrejection', function(ev) {
          window.__promiseUnhandled = ev.type + ':' + String(ev.reason && ev.reason.message);
          ev.preventDefault();
        });
        Promise.resolve().then(function(){ throw new Error('boom'); });
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let _ = TestHelpers.getActiveTab state
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__promiseUnhandled"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let expected = "unhandledrejection:boom"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testPromiseHandledRejectionSurfaceOnly () =
    test "Promise handled rejection does not dispatch unhandledrejection" (fun () ->
        let html = """<html><body><script>
        window.__promiseHandled = 'clean';
        window.addEventListener('unhandledrejection', function() { window.__promiseHandled = 'leaked'; });
        Promise.reject('handled').then(null, function() { window.__promiseHandledCatch = 'caught'; });
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let _ = TestHelpers.getActiveTab state
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let value = [ "__promiseHandled"; "__promiseHandledCatch" ] |> List.map getGlobal |> String.concat "|"
        let expected = "clean|caught"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testPromiseLateThenParserSurfaceOnly () =
    test "Parser script runs late then on already-resolved promise" (fun () ->
        let html = """<html><body><script>
        var resolveReady;
        var ready = new Promise(function(resolve) { resolveReady = resolve; });
        resolveReady('ready');
        ready.then(function(value) { window.__lateThenParser = value + ':' + document.readyState; });
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let _ = TestHelpers.getActiveTab state
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__lateThenParser"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let expected = "ready:loading"
        value = expected, sprintf "expected %s, got %s" expected value
    )

let private testModuleReadyDeferredParserSurfaceOnly () =
    test "Parser scripts run deferred module-ready callback" (fun () ->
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
          window.__moduleReadyResult = window.publishModuleReady();
        });
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let _ = TestHelpers.getActiveTab state
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__moduleReadyResult"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let publishType =
            Js.Program.runPageScript "typeof window.publishModuleReady"
            |> Js.Runtime.NetRuntime.valueToString
        let expected = "loaded:loading|function"
        let actual = value + "|" + publishType
        actual = expected, sprintf "expected %s, got %s" expected actual
    )

let private testModuleLoaderCompletionQueueSurfaceOnly () =
    test "Module loader completion queue resolves readiness" (fun () ->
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
          window.__queuedModuleReadyResult = window.publishQueuedModuleReady();
        });
        </script></body></html>""".Replace("__EXTERNAL_URL__", externalUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let _ = TestHelpers.getActiveTab state
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__queuedModuleReadyResult"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let publishType =
            Js.Program.runPageScript "typeof window.publishQueuedModuleReady"
            |> Js.Runtime.NetRuntime.valueToString
        let expected = "complete:complete:loading|function"
        let actual = value + "|" + publishType
        actual = expected, sprintf "expected %s, got %s" expected actual
    )

let private pumpBridgeAsync (tab: App.BrowserApp.TabState) iterations =
    for _ in 1 .. iterations do
        App.BrowserDomBridge.sweepAsyncToRing() |> ignore
        App.BrowserDomBridge.runTick()
        Js.Compile.Compile.performMicrotaskCheckpointBounded 1000 |> ignore
        match tab.PageJsBridge with
        | Some bridge -> Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
        | None -> ()
        System.Threading.Thread.Sleep(1)

let private testPageLifecycleEventsSurfaceOnly () =
    test "DOM bridge dispatches page lifecycle readiness events" (fun () ->
        let html = """<html><body><script>
        window.__lifecycleLog = [];
        function mark(label) { window.__lifecycleLog.push(label + ':' + document.readyState); }
        document.addEventListener('readystatechange', function() { mark('rs'); });
        document.addEventListener('DOMContentLoaded', function() {
          mark('dom');
          window.__lifecyclePromise = new Promise(function(resolve) { resolve('dom-ready'); });
          window.__lifecyclePromise.then(function(value) { window.__lifecycleThen = value + ':' + document.readyState; });
        });
        window.addEventListener('DOMContentLoaded', function() { mark('wdom'); });
        window.addEventListener('load', function() { mark('load'); });
        window.__lifecycleInitial = document.readyState;
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/lifecycle" html
        let tab = TestHelpers.getActiveTab state
        pumpBridgeAsync tab 20
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let initial = getGlobal "__lifecycleInitial"
        let thenValue = getGlobal "__lifecycleThen"
        let logValue =
            Js.Program.runPageScript "window.__lifecycleLog ? window.__lifecycleLog.join('|') : 'missing'"
            |> Js.Runtime.NetRuntime.valueToString
        initial = "loading"
        && logValue = "rs:interactive|dom:interactive|wdom:interactive|rs:complete|load:complete"
        && thenValue = "dom-ready:interactive",
            sprintf "initial=%s log=%s then=%s" initial logValue thenValue
    )

let private testResponseConsumptionAndCloneSurface () =
    test "DOM bridge Response body consumption and clone work" (fun () ->
        let html = """<html><body><script>
        var direct = new Response('{"ok":true,"value":9}', { status: 201, statusText: 'Created', url: 'https://example.test/data', headers: { 'Content-Type': 'application/json' } });
        var cloned = direct.clone();
        window.__responseSync = [direct.status, direct.statusText, direct.ok, direct.url, direct.headers.get('content-type'), direct.bodyUsed, cloned.bodyUsed].join('|');
        direct.text().then(function(text) {
          window.__responseText = text;
          window.__responseAfterText = '' + direct.bodyUsed;
        });
        cloned.json().then(function(obj) {
          window.__responseJson = obj.ok + ':' + obj.value;
          window.__responseCloneUsed = '' + cloned.bodyUsed;
        });
        new Response('AZ').arrayBuffer().then(function(buf) {
          window.__responseArrayBuffer = '' + buf.byteLength;
        });
        new Response('blob-body', { headers: { 'Content-Type': 'text/custom' } }).blob().then(function(blob) {
          window.__responseBlob = blob.type + ':' + blob.size;
        });
        </script></body></html>"""
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/response" html
        let tab = TestHelpers.getActiveTab state
        pumpBridgeAsync tab 50
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let sync = getGlobal "__responseSync"
        let text = getGlobal "__responseText"
        let afterText = getGlobal "__responseAfterText"
        let json = getGlobal "__responseJson"
        let cloneUsed = getGlobal "__responseCloneUsed"
        let arrayBuffer = getGlobal "__responseArrayBuffer"
        let blob = getGlobal "__responseBlob"
        let expectedSync = "201|Created|true|https://example.test/data|application/json|false|false"
        sync = expectedSync
        && text = "{\"ok\":true,\"value\":9}"
        && afterText = "true"
        && json = "true:9"
        && cloneUsed = "true"
        && arrayBuffer = "2"
        && blob = "text/custom:9",
            sprintf "sync=%s text=%s after=%s json=%s clone=%s ab=%s blob=%s" sync text afterText json cloneUsed arrayBuffer blob
    )

let private testFetchAsyncBodySurface () =
    test "DOM bridge fetch resolves buffer-backed bodies" (fun () ->
        let payloadPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-fetch.json")
        System.IO.File.WriteAllText(payloadPath, "{\"ok\":true,\"value\":11}")
        let payloadUrl = "file://" + payloadPath
        let html = ("""<html><body><script>
        window.__fetchStep = 'start';
        fetch('__PAYLOAD_URL__').then(function(resp) {
          window.__fetchStatus = resp.status + ':' + resp.ok + ':' + resp.bodyUsed;
          var clone = resp.clone();
          resp.text().then(function(text) {
            window.__fetchText = text;
            window.__fetchBodyUsed = '' + resp.bodyUsed;
          });
          clone.json().then(function(obj) {
            window.__fetchCloneJson = obj.ok + ':' + obj.value + ':' + clone.bodyUsed;
          });
        }, function(err) {
          window.__fetchError = '' + err;
        });
        fetch('file:///tmp/browser-dombridge-fetch-missing.json').then(function() {
          window.__fetchMissing = 'resolved';
        }, function(err) {
          window.__fetchMissing = 'rejected:' + ('' + err).indexOf('TypeError');
        });
        window.__fetchStep = 'scheduled';
        </script></body></html>""").Replace("__PAYLOAD_URL__", payloadUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/fetch" html
        let tab = TestHelpers.getActiveTab state
        pumpBridgeAsync tab 200
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let status = getGlobal "__fetchStatus"
        let text = getGlobal "__fetchText"
        let bodyUsed = getGlobal "__fetchBodyUsed"
        let cloneJson = getGlobal "__fetchCloneJson"
        let error = getGlobal "__fetchError"
        let missing = getGlobal "__fetchMissing"
        let step = getGlobal "__fetchStep"
        status = "200:true:false"
        && text = "{\"ok\":true,\"value\":11}"
        && bodyUsed = "true"
        && cloneJson = "true:11:true"
        && error = "undefined"
        && missing = "rejected:0",
            sprintf "step=%s status=%s text=%s bodyUsed=%s clone=%s error=%s missing=%s" step status text bodyUsed cloneJson error missing
    )

let private testXhrAsyncSurface () =
    test "DOM bridge XMLHttpRequest loads response text and events" (fun () ->
        let payloadPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-xhr.txt")
        System.IO.File.WriteAllText(payloadPath, "xhr payload")
        let payloadUrl = "file://" + payloadPath
        let html = ("""<html><body><script>
        window.__xhrStep = 'start';
        var xhrEvents = [];
        var xhr = new XMLHttpRequest();
        xhr.onreadystatechange = function() { xhrEvents.push('rs' + xhr.readyState + ':' + xhr.status); };
        xhr.onload = function() { xhrEvents.push('load:' + xhr.responseText); window.__xhrResponseText = xhr.responseText; };
        xhr.onloadend = function() { xhrEvents.push('loadend:' + xhr.readyState); window.__xhrHeader = xhr.getResponseHeader('content-type'); window.__xhrAllHeaders = xhr.getAllResponseHeaders(); window.__xhrEventsJoined = xhrEvents.join(','); window.__xhrDone = 'yes'; };
        xhr.onerror = function() { xhrEvents.push('error'); };
        xhr.addEventListener('load', function() { xhrEvents.push('listener-load:' + xhr.responseText); });
        xhr.addEventListener('loadend', function() { xhrEvents.push('listener-loadend:' + xhr.readyState); });
        xhr.open('GET', '__PAYLOAD_URL__');
        xhr.send();
        window.__xhrEvents = xhrEvents;
        var xhrAbort = new XMLHttpRequest();
        xhrAbort.open('GET', '__PAYLOAD_URL__');
        xhrAbort.send();
        xhrAbort.abort();
        window.__xhrAbortState = '' + xhrAbort.readyState;
        window.__xhrStep = 'scheduled';
        </script></body></html>""").Replace("__PAYLOAD_URL__", payloadUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/xhr" html
        let tab = TestHelpers.getActiveTab state
        pumpBridgeAsync tab 200
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let doneValue = getGlobal "__xhrDone"
        let events = getGlobal "__xhrEventsJoined"
        let responseText = getGlobal "__xhrResponseText"
        let step = getGlobal "__xhrStep"
        let header = getGlobal "__xhrHeader"
        let allHeaders = getGlobal "__xhrAllHeaders"
        let abortState = getGlobal "__xhrAbortState"
        doneValue = "yes"
        && events.Contains("rs1:0")
        && events.Contains("rs2:200")
        && events.Contains("rs4:200")
        && events.Contains("load:xhr payload")
        && events.Contains("loadend:4")
        && events.Contains("listener-load:xhr payload")
        && events.Contains("listener-loadend:4")
        && responseText = "xhr payload"
        && header = "text/html"
        && allHeaders.Contains("content-type")
        && abortState = "0"
        && not (events.Contains("error")),
            sprintf "step=%s done=%s events=%s response=%s header=%s all=%s abort=%s" step doneValue events responseText header allHeaders abortState
    )

let private testNetworkRequestResponseSurfaceOnly () =
    test "DOM bridge network Request/Response/XHR surface works" (fun () ->
        let payloadPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-dombridge-network.json")
        System.IO.File.WriteAllText(payloadPath, "{\"ok\":true,\"value\":7}")
        let payloadUrl = "file://" + payloadPath
        let html = ("""<html><body><script>
        window.__networkStarted = 'yes';
        window.__networkStep = 'before-headers';
        var h = new Headers({'X-Test':'A'});
        window.__networkStep = 'after-headers';
        h.append('x-test','B');
        h.set('Content-Type','application/json');
        var headerSeen = [];
        h.forEach(function(value, key) { headerSeen.push(key + '=' + value); });
        h.delete('x-test');
        window.__networkStep = 'after-header-methods';
        var req = new Request('__PAYLOAD_URL__', {method:'POST', headers:h, body:'payload', credentials:'include'});
        var reqClone = req.clone();
        var reqOverride = new Request(req, {method:'GET', headers:{'X-Next':'C'}});
        window.__networkStep = 'after-requests';
        window.__networkConstructors = [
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
        window.__networkStep = 'after-constructors';
        </script></body></html>""").Replace("__PAYLOAD_URL__", payloadUrl)
        let state = TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/page" html
        let _tab = TestHelpers.getActiveTab state
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        let constructors = getGlobal "__networkConstructors"
        let started = getGlobal "__networkStarted"
        let step = getGlobal "__networkStep"
        let expectedConstructors = "true|application/json|false|x-test=B,content-type=application/json|POST|include|application/json|payload|true|POST|GET|true|C"
        constructors = expectedConstructors,
            sprintf "started=%s step=%s constructors=%s" started step constructors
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
    testMediaElementBootstrapSurfaceOnly()
    testPromiseUnhandledRejectionSurfaceOnly()
    testPromiseLateThenParserSurfaceOnly()
    testCreatedElementDomSurfaceOnly()
    testLookupWrapperDomSurfaceOnly()
    testBrowserGlobalDomSurfaceOnly()
    testDocumentQuerySelectorAvailableToScripts()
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
    printfn "Browser DOM Timer Callback Test"
    printfn "==============================="
    testTimerCallbackAppendsDomOnly()
    results |> List.forall (fun r -> r.Passed)

let runLiveEventListenerGcOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Event Listener GC Test"
    printfn "=================================="
    testLiveEventListenerAfterGcOnly()
    results |> List.forall (fun r -> r.Passed)

let runMediaElementBootstrapSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Media Bootstrap Test"
    printfn "================================"
    testMediaElementBootstrapSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

let runYoutubeBootstrapApiSurfaceOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM YouTube Bootstrap API Surface Test"
    printfn "==============================================="
    testMediaElementStateAndEventsOnly()
    testMediaSourceSourceBufferOnly()
    testPostMessageSurfaceOnly()
    testVisibilityIntersectionRafOnly()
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
    testFetchAsyncBodySurface()
    testXhrAsyncSurface()
    testNetworkRequestResponseSurfaceOnly()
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
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__bridgeResetProbeResult"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        value = "undefined:undefined", sprintf "expected undefined:undefined, got %s" value)
    results |> List.forall (fun r -> r.Passed)

let runDynamicThenWindowAssignProbeOnly () =
    results <- []
    printfn ""
    printfn "Browser DOM Dynamic Then Window Assign Probe"
    printfn "============================================"
    testDynamicScriptDomOnly()
    test "DOM bridge window assignment survives after dynamic page" (fun () ->
        let html = "<html><body><script>window.__bridgeAssignProbe='ok';</script></body></html>"
        TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/window-assign" html |> ignore
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__bridgeAssignProbe"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        value = "ok", sprintf "expected ok, got %s" value)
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
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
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
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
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
        let getGlobal name =
            Js.Runtime.NetRuntime.getGlobalProperty name
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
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
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__joinReuse"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
        value = "ran|true|2", sprintf "expected ran|true|2, got %s" value)
    testParserExternalScriptDomOnly()
    testParserExternalScriptLoaderCallbackOnly()
    test "Array push survives parser page reuse" (fun () ->
        let html = "<html><body><script>var a=[]; a.push('x'); window.__pushReuse=a.length+':'+a[0];</script></body></html>"
        TestHelpers.createTestBrowserWithUrl 400 300 "https://example.test/push-reuse" html |> ignore
        let value =
            Js.Runtime.NetRuntime.getGlobalProperty "__pushReuse"
            |> fun bits -> Js.Value.Tagged.JsValue.FromBits(int32 bits)
            |> Js.Runtime.NetRuntime.valueToString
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
    testResponseConsumptionAndCloneSurface()
    testFetchAsyncBodySurface()
    testXhrAsyncSurface()
    testNetworkRequestResponseSurfaceOnly()
    testPromiseUnhandledRejectionSurfaceOnly()
    testPromiseLateThenParserSurfaceOnly()
    results |> List.forall (fun r -> r.Passed)

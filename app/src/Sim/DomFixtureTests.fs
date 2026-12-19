/// Table-driven DOM fixtures that combine script execution, DOM queries, and
/// post-mutation pixel checks.
module App.Sim.DomFixtureTests

open Rbt.Renderer
open App.Sim.ImageCompare

type private FixtureMode =
    | PageHtml
    | PageScript of script: string
    | PageScriptWithActions of script: string * action: (App.EngineVm.Document -> string list)
    | AfterMinorGc of script: string * later: string
    | ManagedOracle of action: (Browser.MutableDom.NodeFactory -> Browser.MutableDom.DomNode -> unit)

type private DomQueryExpectation = {
    Name: string
    Selector: string
    Count: int option
    Text: string option
    Attributes: (string * string) list
    TagName: string option
}

type private PixelExpectation = {
    Name: string
    X: int
    Y: int
    Width: int
    Height: int
    Color: Color
    Tolerance: int
    MinCount: int
}

type private DomFixture = {
    Name: string
    Html: string
    Url: string
    Width: int
    Height: int
    Mode: FixtureMode
    PumpIterations: int
    Queries: DomQueryExpectation list
    Pixels: PixelExpectation list
}

type private TestResult = { Name: string; Passed: bool; Message: string }

let mutable private results: TestResult list = []

let private test (name: string) (f: unit -> bool * string) =
    printf "  %-50s " name
    try
        let passed, msg = f()
        results <- results @ [{ Name = name; Passed = passed; Message = msg }]
        if passed then printfn "PASS"
        else printfn "FAIL: %s" msg
    with ex ->
        results <- results @ [{ Name = name; Passed = false; Message = ex.Message }]
        printfn "ERROR: %s" ex.Message

let private query selector =
    { Name = selector
      Selector = selector
      Count = None
      Text = None
      Attributes = []
      TagName = None }

let private withCount count q = { q with Count = Some count }
let private withText text q = { q with Text = Some text }
let private withAttr name value q = { q with Attributes = q.Attributes @ [ name, value ] }
let private withTag tag q = { q with TagName = Some tag }

let private pixel name x y w h color tolerance minCount =
    { Name = name
      X = x
      Y = y
      Width = w
      Height = h
      Color = color
      Tolerance = tolerance
      MinCount = minCount }

let private textOf (node: Browser.MutableDom.DomNode) =
    Browser.MutableDomService.getTextContent node

let private tagAndAttrs (node: Browser.MutableDom.DomNode) =
    match node.kind with
    | Browser.MutableDom.ElementNode(tag, attrs, _, _) -> Some(tag, attrs)
    | _ -> None

let private renderMutableRoot parsed width height (root: Browser.MutableDom.DomNode) =
    let styleCss = Browser.ResourceDomService.extractStyleText parsed |> String.concat "\n"
    let stylesheet = Browser.StyleService.parseStylesheet (Browser.UserAgentCss.css + "\n" + styleCss)
    let ctx = Browser.StyleService.defaultsContext
    let stats = Browser.LayoutService.createStats()
    let layoutBox, _ =
        Browser.LayoutService.layoutRoot root (float width) (float height) stylesheet ctx Map.empty stats
    let cmds = Browser.RenderService.paint layoutBox |> Browser.RenderService.translate
    let window = App.Sim.SimWindow.SimWindow(width, height)
    window.RenderSingle(fun _ _ -> [ Clear Color.white ] @ cmds)

let private runManagedOracle fixture action =
    let parsed = Browser.DomService.parseHtml fixture.Html
    let factory = Browser.MutableDomService.createFactory()
    let root = Browser.MutableDomService.fromDomNode factory parsed
    action factory root
    root, renderMutableRoot parsed fixture.Width fixture.Height root

let private checkQueries root expectations =
    expectations
    |> List.collect (fun expected ->
        let nodes = Browser.QueryService.querySelectorAll root expected.Selector
        let countFailures =
            match expected.Count with
            | Some count when nodes.Length <> count ->
                [ sprintf "%s count expected %d, got %d" expected.Name count nodes.Length ]
            | _ -> []
        let needsFirstNode =
            expected.Text.IsSome || not expected.Attributes.IsEmpty || expected.TagName.IsSome
        let firstFailures =
            if not needsFirstNode then
                []
            else
                match nodes |> List.tryHead with
                | None -> [ sprintf "%s missing first match for %s" expected.Name expected.Selector ]
                | Some node ->
                    let textFailures =
                        match expected.Text with
                        | Some text when textOf node <> text ->
                            [ sprintf "%s text expected %A, got %A" expected.Name text (textOf node) ]
                        | _ -> []
                    let tagFailures =
                        match expected.TagName, tagAndAttrs node with
                        | Some tag, Some(actualTag, _) when not (actualTag.Equals(tag, System.StringComparison.OrdinalIgnoreCase)) ->
                            [ sprintf "%s tag expected %s, got %s" expected.Name tag actualTag ]
                        | Some tag, None -> [ sprintf "%s expected element tag %s, got non-element" expected.Name tag ]
                        | _ -> []
                    let attrFailures =
                        match tagAndAttrs node with
                        | Some(_, attrs) ->
                            expected.Attributes
                            |> List.choose (fun (name, value) ->
                                match attrs.TryFind name with
                                | Some actual when actual = value -> None
                                | Some actual -> Some(sprintf "%s attr %s expected %A, got %A" expected.Name name value actual)
                                | None -> Some(sprintf "%s missing attr %s" expected.Name name))
                        | None when expected.Attributes.IsEmpty -> []
                        | None -> [ sprintf "%s expected element attributes, got non-element" expected.Name ]
                    textFailures @ tagFailures @ attrFailures
        countFailures @ firstFailures)

let private checkPixels fb expectations =
    expectations
    |> List.choose (fun expected ->
        let count =
            countColor
                fb
                expected.X
                expected.Y
                expected.Width
                expected.Height
                expected.Color
                expected.Tolerance
        if count >= expected.MinCount then
            None
        else
            Some(sprintf "%s pixels expected >= %d, got %d" expected.Name expected.MinCount count))

let private queryOnVm (doc: App.EngineVm.Document) (expected: DomQueryExpectation) =
    let quote (text: string) = System.Text.Json.JsonSerializer.Serialize text
    let attrNames = expected.Attributes |> List.map (fst >> quote) |> String.concat ","
    let selector = quote expected.Selector
    let template =
        "(function () { var nodes = document.querySelectorAll(__SELECTOR__), first = nodes[0], out = [String(nodes.length)]; if (first) { out.push(first.textContent, first.nodeType === 1 ? first.localName : ''); [__ATTRS__].forEach(function (name) { var v = first.nodeType === 1 ? first.getAttribute(name) : null; out.push(v === null ? '\u0002' : v); }); } return JSON.stringify(out); })()"
    let probe = template.Replace("__SELECTOR__", selector).Replace("__ATTRS__", attrNames)
    let reply =
        doc.InWorld(fun () -> Js.Program.runPageScriptStringCompletion probe)
        |> Option.defaultWith (fun () -> failwithf "%s: the query probe returned nothing" expected.Name)
    let parts = System.Text.Json.JsonSerializer.Deserialize<string[]> reply
    let count = int parts.[0]
    let countFailures =
        match expected.Count with
        | Some c when count <> c -> [ sprintf "%s count expected %d, got %d" expected.Name c count ]
        | _ -> []
    let needsFirstNode = expected.Text.IsSome || not expected.Attributes.IsEmpty || expected.TagName.IsSome
    let firstFailures =
        if not needsFirstNode then []
        elif parts.Length < 3 then [ sprintf "%s missing first match for %s" expected.Name expected.Selector ]
        else
            let text, tag = parts.[1], parts.[2]
            let textFailures =
                match expected.Text with
                | Some t when text <> t -> [ sprintf "%s text expected %A, got %A" expected.Name t text ]
                | _ -> []
            let tagFailures =
                match expected.TagName with
                | Some t when tag = "" -> [ sprintf "%s expected element tag %s, got non-element" expected.Name t ]
                | Some t when not (tag.Equals(t, System.StringComparison.OrdinalIgnoreCase)) ->
                    [ sprintf "%s tag expected %s, got %s" expected.Name t tag ]
                | _ -> []
            let attrFailures =
                expected.Attributes |> List.mapi (fun i (name, value) ->
                    let actual = parts.[3 + i]
                    if actual = "\u0002" then Some (sprintf "%s missing attr %s" expected.Name name)
                    elif actual <> value then Some (sprintf "%s attr %s expected %A, got %A" expected.Name name value actual)
                    else None)
                |> List.choose id
            textFailures @ tagFailures @ attrFailures
    countFailures @ firstFailures

let private settleFailures failures =
    if List.isEmpty failures then true, "ok"
    else false, String.concat "; " failures

/// A VM fixture runs its script in the parser and receives input and paints in the same world.
let private runVmFixture fixture (script: string option) afterScript =
    let html =
        match script with
        | None -> fixture.Html
        | Some code ->
            // The script text as one classic script; "</script" inside it is escaped.
            let tag = "<script>" + code.Replace("</script", "<\\/script") + "</script>"
            let at = fixture.Html.LastIndexOf("</body>", System.StringComparison.OrdinalIgnoreCase)
            if at >= 0 then fixture.Html.Insert(at, tag) else fixture.Html + tag
    let w, h = float fixture.Width, float fixture.Height
    let previousTestReport = App.BrowserDomBridge.vmTestReportRuntime
    let opened =
        App.BrowserDomBridge.vmTestReportRuntime <- true
        try App.EngineVm.tryOpenDocumentWithViewport(fixture.Url, html, w, h, 1.0)
        finally App.BrowserDomBridge.vmTestReportRuntime <- previousTestReport
    match opened with
    | Error why -> false, sprintf "VM document refused: %s" why
    | Ok doc ->
        try
            let mutable turns = 0
            while doc.HasScriptContinuation && turns < 2000 do
                doc.Pump()
                turns <- turns + 1
                System.Threading.Thread.Sleep(1)
            if doc.HasScriptContinuation then
                failwith "VM parser did not complete"
            for _ in 1 .. max 1 fixture.PumpIterations do
                doc.Tick(w, h, 1.0, 0.0, 0.0) |> ignore
                doc.Pump()
                System.Threading.Thread.Sleep(1)
            let actionFailures = afterScript doc
            doc.Pump()
            let frame = doc.Tick(w, h, 1.0, 0.0, 0.0)
            let background: Color = { R = frame.Background.R; G = frame.Background.G; B = frame.Background.B; A = frame.Background.A }
            let window = App.Sim.SimWindow.SimWindow(fixture.Width, fixture.Height)
            let fb = window.RenderSingle(fun _ _ -> [ Clear background ] @ Browser.RenderService.translateAt frame.ScrollX frame.ScrollY frame.Ops)
            let queryFailures = fixture.Queries |> List.collect (queryOnVm doc)
            let console, _ = doc.TakeDiagnostics()
            let scriptFailures =
                console
                |> List.choose (fun line ->
                    match App.EngineVm.classifyConsoleLine line with
                    | App.EngineVm.PageConsoleLine.Uncaught (url, message) ->
                        Some (sprintf "uncaught script error (%s): %s" url message)
                    | App.EngineVm.PageConsoleLine.Output _ | App.EngineVm.PageConsoleLine.Stack _ -> None)
            settleFailures (scriptFailures @ actionFailures @ queryFailures @ checkPixels fb fixture.Pixels)
        finally
            doc.Dispose()

let private runFixture fixture =
    match fixture.Mode with
    | ManagedOracle action ->
        let root, fb = runManagedOracle fixture action
        settleFailures (checkQueries root fixture.Queries @ checkPixels fb fixture.Pixels)
    | PageHtml -> runVmFixture fixture None (fun _ -> [])
    | PageScript script -> runVmFixture fixture (Some script) (fun _ -> [])
    | PageScriptWithActions (script, action) -> runVmFixture fixture (Some script) action
    | AfterMinorGc (script, later) ->
        runVmFixture fixture (Some script) (fun doc ->
            doc.InWorld(fun () ->
                Js.Compile.Compile.forceMinorGcForTesting () |> ignore
                match Js.Program.runPageScriptStringCompletion later with
                | Some "ok" -> []
                | Some detail -> [ sprintf "post-GC script: %s" detail ]
                | None -> [ "post-GC script did not complete" ]))

let private fullBrowserAsyncMutationFixture =
    { Name = "full browser async mutation queries and pixels"
      Url = "https://example.test/dom-fixture/full"
      Width = 220
      Height = 120
      Mode = PageHtml
      PumpIterations = 80
      Html = """<html><head><style>
body { margin: 0; background: white; }
#fixture-root { width: 180px; height: 80px; background: #eeeeee; }
.fixture-child { width: 90px; height: 44px; background: rgb(51, 102, 255); color: white; font-size: 12px; }
</style></head><body><div id="fixture-root"></div><script>
(function() {
setTimeout(function() {
  var root = document.getElementById('fixture-root');
  var child = document.createElement('div');
  child.setAttribute('id', 'fixture-child');
  child.setAttribute('class', 'fixture-child');
  child.setAttribute('data-fixture', 'full');
  child.appendChild(document.createTextNode('full fixture'));
  root.appendChild(child);
}, 0);
})();
</script></body></html>"""
      Queries =
        [ query "#fixture-child"
          |> withCount 1
          |> withTag "div"
          |> withText "full fixture"
          |> withAttr "data-fixture" "full"
          |> withAttr "class" "fixture-child" ]
      Pixels =
        [ pixel "full fixture blue child" 0 0 90 44 (Color.rgba 51uy 102uy 255uy 255uy) 35 1200 ] }

let private modernQuoteDomMutationFixture =
    { Name = "modern quotelang dom mutation queries and pixels"
      Url = "https://example.test/dom-fixture/modern"
      Width = 220
      Height = 120
      PumpIterations = 0
      Mode =
        PageScript """
var root = document.getElementById('fixture-root');
var rootAgain = document.querySelector('#fixture-root');
var modernCheck = 'ok';
function modernOk(value, label) { if (!value && modernCheck === 'ok') modernCheck = label; }
modernOk(root === rootAgain, 'root identity');
var child = document.createElement('div');
child.setAttribute('id', 'modern-fixture-child');
child.setAttribute('class', 'modern-fixture-child');
child.setAttribute('data-fixture', 'modern');
child.appendChild(document.createTextNode('modern fixture'));
root.appendChild(child);
var found = document.querySelector('#modern-fixture-child');
modernOk(found === child, 'child identity');
root.setAttribute('data-modern-check', modernCheck);
"""
      Html = """<html><head><style>
body { margin: 0; background: white; }
#fixture-root { width: 180px; height: 80px; background: #eeeeee; }
.modern-fixture-child { width: 92px; height: 46px; background: rgb(0, 128, 0); color: white; font-size: 12px; }
</style></head><body><div id="fixture-root"></div></body></html>"""
      Queries =
        [ query "#modern-fixture-child"
          |> withCount 1
          |> withTag "div"
          |> withText "modern fixture"
          |> withAttr "data-fixture" "modern"
          |> withAttr "class" "modern-fixture-child"
          query "#fixture-root"
          |> withCount 1
          |> withAttr "data-modern-check" "ok" ]
      Pixels =
        [ pixel "modern fixture green child" 0 0 92 46 (Color.rgba 0uy 128uy 0uy 255uy) 35 1300 ] }

let private hostDomMutationAndQueryFixture =
    let action (factory: Browser.MutableDom.NodeFactory) (root: Browser.MutableDom.DomNode) =
        let fixtureRoot =
            Browser.MutableDom.getElementById root "fixture-root"
            |> Option.defaultWith (fun () -> failwith "missing fixture root")
        let el tag = Browser.MutableDom.createElement factory tag []
        let text value = Browser.MutableDom.createText factory value
        let comment value = Browser.MutableDom.createComment factory value
        let setAttr node name value = Browser.MutableDom.setAttribute node name value
        let resetText node value =
            Browser.MutableDom.clearChildren node
            Browser.MutableDom.appendChild node (text value)

        let first = el "div"
        setAttr first "id" "first"
        setAttr first "class" "first active"
        setAttr first "data-kind" "alpha"
        setAttr first "title" "temporary"
        Browser.MutableDom.removeAttribute first "title"
        Browser.MutableDom.appendChild first (text "First text")
        Browser.MutableDom.appendChild first (comment "ignored")
        Browser.MutableDom.appendChild fixtureRoot first

        let fragA = el "span"
        setAttr fragA "id" "frag-a"
        setAttr fragA "class" "frag query-target"
        Browser.MutableDom.appendChild fragA (text "A")
        let fragB = el "span"
        setAttr fragB "id" "frag-b"
        setAttr fragB "class" "frag"
        Browser.MutableDom.appendChild fragB (text "B")
        Browser.MutableDom.appendChild fixtureRoot fragA
        Browser.MutableDom.appendChild fixtureRoot fragB

        let before = el "span"
        setAttr before "id" "before-frag-b"
        Browser.MutableDom.insertBefore fixtureRoot before fragB

        let replacement = el "div"
        setAttr replacement "id" "replacement"
        setAttr replacement "class" "query-target"
        Browser.MutableDom.appendChild replacement (text "Replacement")
        Browser.MutableDom.replaceChild fixtureRoot replacement before

        let newParent = el "div"
        setAttr newParent "id" "new-parent"
        Browser.MutableDom.appendChild fixtureRoot newParent
        Browser.MutableDom.appendChild newParent fragA
        Browser.MutableDom.removeChild fixtureRoot fragB

        let htmlBox = el "div"
        setAttr htmlBox "id" "html-box"
        let htmlOne = el "span"
        setAttr htmlOne "class" "from-html"
        setAttr htmlOne "data-x" "1"
        Browser.MutableDom.appendChild htmlOne (text "HTML")
        let htmlTwo = el "span"
        setAttr htmlTwo "class" "from-html second"
        Browser.MutableDom.appendChild htmlTwo (text "Two")
        Browser.MutableDom.appendChild htmlBox htmlOne
        Browser.MutableDom.appendChild htmlBox htmlTwo
        Browser.MutableDom.appendChild fixtureRoot htmlBox

        resetText replacement "Reset"
        let adjacent = el "span"
        setAttr adjacent "id" "adjacent"
        setAttr adjacent "class" "query-target"
        Browser.MutableDom.appendChild adjacent (text "Adjacent")
        match Browser.MutableDom.getNextSibling replacement with
        | Some next -> Browser.MutableDom.insertBefore fixtureRoot adjacent next
        | None -> Browser.MutableDom.appendChild fixtureRoot adjacent
        Browser.MutableDom.setStyle replacement "background-color" "rgb(200, 10, 20)"

    { Name = "host dom mutation and query service surface"
      Url = "https://example.test/dom-fixture/host-surface"
      Width = 260
      Height = 180
      Mode = ManagedOracle action
      PumpIterations = 0
      Html = """<html><head><style>
body { margin: 0; background: white; font-size: 12px; }
#fixture-root { width: 240px; min-height: 160px; background: #f4f4f4; }
.seed { display: none; }
#first { display: block; width: 96px; height: 36px; background: rgb(180, 30, 60); color: white; }
#new-parent { display: block; width: 96px; min-height: 20px; background: #dddddd; }
</style></head><body>
<div id="fixture-root">
  <p id="seed-a" class="seed primary" data-role="primary extra"><span id="nested" class="nested">seed</span></p>
  <p id="seed-b" class="seed secondary" data-role="secondary">seed b</p>
</div>
</body></html>"""
      Queries =
        [ query "#seed-a.primary[data-role~=\"primary\"]" |> withCount 1
          query "#fixture-root .nested" |> withCount 1
          query "#fixture-root > #first"
          |> withCount 1
          |> withTag "div"
          |> withText "First text"
          |> withAttr "data-kind" "alpha"
          query "#first.active:first-of-type" |> withCount 1
          query "#new-parent #frag-a"
          |> withCount 1
          |> withTag "span"
          |> withText "A"
          query "#frag-b" |> withCount 0
          query "#html-box .from-html" |> withCount 2
          query "#replacement + #adjacent" |> withCount 1
          query "#replacement"
          |> withCount 1
          |> withTag "div"
          |> withText "Reset"
          query "[data-kind^=\"alp\"], [data-x=\"1\"]" |> withCount 2
          query ".query-target:not(#missing)" |> withCount 3 ]
      Pixels =
        [ pixel "host dom surface class-driven paint" 0 0 96 36 (Color.rgba 180uy 30uy 60uy 255uy) 35 900 ] }

let private modernQuoteDomSurfaceFixture =
    { Name = "modern quotelang dom handle mutation and query surface"
      Url = "https://example.test/dom-fixture/modern-surface"
      Width = 240
      Height = 180
      PumpIterations = 0
      Mode =
        PageScript """
var root = document.getElementById('fixture-root');
var rootAgain = document.querySelector('#fixture-root');
var surfaceCheck = 'ok';
function surfaceOk(value, label) { if (!value && surfaceCheck === 'ok') surfaceCheck = label; }
surfaceOk(!!root && root === rootAgain, 'root query identity');
surfaceOk(!!document.body && !!document.documentElement, 'document root handles');
surfaceOk(!!document.head && document.head.tagName === 'HEAD', 'document head handle');
surfaceOk(document.readyState === 'loading' && document.currentScript !== null, 'document parser script state');
surfaceOk(document.scripts.length === 1 && document.scripts[0] === document.currentScript && document.hasFocus() === false, 'document script/focus primitives');
var encoder = new TextEncoder();
var encoded = encoder.encode('A\u00A2\u20AC');
var encodedSummary = 'len=' + encoded.length + ' bytes=' + encoded[0] + ',' + encoded[1] + ',' + encoded[2] + ',' + encoded[3] + ',' + encoded[4] + ',' + encoded[5];
surfaceOk(encoded.length === 6 && encoded[0] === 65 && encoded[1] === 194 && encoded[2] === 162 && encoded[3] === 226 && encoded[4] === 130 && encoded[5] === 172, 'TextEncoder utf8 bytes ' + encodedSummary);
var encodeIntoTarget = [0, 0, 0, 0];
var encodeIntoResult = encoder.encodeInto('Az', encodeIntoTarget);
surfaceOk(encodeIntoResult.read === 2 && encodeIntoResult.written === 2 && encodeIntoTarget[0] === 65 && encodeIntoTarget[1] === 122, 'TextEncoder encodeInto');
var decoder = new TextDecoder();
surfaceOk(decoder.decode(encoded) === 'A\u00A2\u20AC', 'TextDecoder utf8 decode');
	var abortController = new AbortController();
	surfaceOk(typeof AbortSignal === 'function' && typeof AbortSignal.prototype === 'object', 'AbortSignal constructor shape');
	surfaceOk(typeof AbortSignal.prototype.throwIfAborted === 'function', 'AbortSignal prototype throwIfAborted');
	surfaceOk(typeof AbortSignal.abort === 'function' && typeof AbortSignal.timeout === 'function' && typeof AbortSignal.any === 'function', 'AbortSignal static methods');
	surfaceOk(abortController.signal && abortController.signal.aborted === false, 'AbortController signal initial');
	surfaceOk(typeof abortController.signal.throwIfAborted === 'function', 'AbortController signal throwIfAborted');
	abortController.abort('stop');
	surfaceOk(abortController.signal.aborted === true && abortController.signal.reason === 'stop', 'AbortController abort');
	var alreadyAborted = AbortSignal.abort('done');
	var neverAborted = AbortSignal.timeout(10);
	var anyAborted = AbortSignal.any([neverAborted, alreadyAborted]);
	surfaceOk(alreadyAborted.aborted === true && neverAborted.aborted === false && anyAborted.aborted === true && anyAborted.reason === 'done', 'AbortSignal statics');
var params = new URLSearchParams('?b=2&a=1&b=3&space=hello+world&encoded=a%2Bb');
surfaceOk(params.size === 5, 'URLSearchParams size ' + params.size);
surfaceOk(params.get('b') === '2', 'URLSearchParams first value ' + params.get('b'));
surfaceOk(params.getAll('b').length === 2, 'URLSearchParams repeated value count ' + params.getAll('b').length);
surfaceOk(params.has('a'), 'URLSearchParams has key');
surfaceOk(params.get('space') === 'hello world' && params.get('encoded') === 'a+b', 'URLSearchParams decode');
params.append('c', 'see');
params.set('b', '4');
params.delete('space');
var paramsForEach = '';
params.forEach(function(value, key, self) { if (self === params) paramsForEach = paramsForEach + key + ':' + value + ';'; }, {});
params.sort();
var paramEntries = Array.from(params.entries());
var paramKeys = Array.from(params.keys());
var paramValues = Array.from(params.values());
surfaceOk(params.size === 4 && params.getAll('b').length === 1 && paramsForEach.indexOf('encoded:a+b;') >= 0, 'URLSearchParams mutation');
surfaceOk(paramEntries.length === 4 && paramEntries[0][0] === 'a' && paramKeys[0] === 'a' && paramValues[0] === '1', 'URLSearchParams entries');
surfaceOk(params.toString() === 'a=1&b=4&c=see&encoded=a%2Bb', 'URLSearchParams toString');
var parsedUrl = new URL('/watch?v=abc&x=1#frag', 'https://example.test/');
surfaceOk(parsedUrl.pathname === '/watch' && parsedUrl.search === '?v=abc&x=1' && parsedUrl.hash === '#frag' && parsedUrl.searchParams.get('v') === 'abc', 'URL searchParams');
var fd = new FormData();
fd.append('a', '1');
fd.append('a', '2');
fd.set('b', 'bee');
var fdForEach = '';
fd.forEach(function(value, key, self) { if (self === fd) fdForEach = fdForEach + key + ':' + value + ':' + (this && this.marker) + ';'; }, { marker: 'ctx' });
var fdEntries = Array.from(fd.entries());
var fdKeys = Array.from(fd.keys());
var fdValues = Array.from(fd.values());
surfaceOk(fd.get('a') === '1' && fd.getAll('a').length === 2 && fd.has('b') && fdEntries.length === 3 && fdKeys[0] === 'a' && fdValues[2] === 'bee' && fdForEach.indexOf('b:bee:ctx;') >= 0, 'FormData entries');
fd.delete('a');
surfaceOk(!fd.has('a') && new URLSearchParams(fd).toString() === 'b=bee', 'FormData mutation');
var form = document.createElement('form');
var formInput = document.createElement('input');
formInput.name = 'field';
formInput.value = 'value';
var formCheck = document.createElement('input');
formCheck.type = 'checkbox';
formCheck.name = 'flag';
formCheck.value = 'yes';
formCheck.checked = true;
var formUnchecked = document.createElement('input');
formUnchecked.type = 'checkbox';
formUnchecked.name = 'skip';
formUnchecked.value = 'no';
form.appendChild(formInput);
form.appendChild(formCheck);
form.appendChild(formUnchecked);
var formFd = new FormData(form);
surfaceOk(formFd.get('field') === 'value' && formFd.get('flag') === 'yes' && formFd.has('skip') === false, 'FormData form constructor');
var blob = new Blob(['hel', 'lo'], { type: 'text/plain' });
var file = new File(['pay', 'load'], 'sample.txt', { type: 'text/plain', lastModified: 123 });
var blobTextResult = 'pending';
blob.text().then(function(text) { blobTextResult = text; });
__browserTestRunFor(5);
surfaceOk(blob.size === 5 && blob.type === 'text/plain' && blobTextResult === 'hello', 'Blob text promise');
var splitBlob = new Blob('split-path'.split(''));
var splitBlobText = 'pending';
splitBlob.text().then(function(text) { splitBlobText = text; });
__browserTestRunFor(5);
surfaceOk(splitBlob.size === 10 && splitBlobText === 'split-path', 'Blob split string parts');
var nestedBlob = new Blob([blob, '!']);
var nestedBlobText = 'pending';
nestedBlob.text().then(function(text) { nestedBlobText = text; });
__browserTestRunFor(5);
surfaceOk(nestedBlob.size === 6 && nestedBlobText === 'hello!', 'Blob nested blob parts');
var sliceTextResult = 'pending';
var blobSlice = blob.slice(1, 4, 'text/custom');
blobSlice.text().then(function(text) { sliceTextResult = text; });
__browserTestRunFor(5);
surfaceOk(blobSlice.size === 3 && blobSlice.type === 'text/custom' && sliceTextResult === 'ell', 'Blob slice');
surfaceOk(file.name === 'sample.txt' && file.size === 7 && file.type === 'text/plain' && file.lastModified === 123, 'File constructor');
var reader = new FileReader();
var fileReaderLoad = 'pending';
var fileReaderInline = 'pending';
var fileReaderEnd = 'pending';
reader.addEventListener('load', function(ev) { fileReaderLoad = 'event:' + (ev.target === reader ? 'true' : 'false') + ':' + (this === reader ? 'true' : 'false') + ':' + reader.readyState; });
reader.onload = function(ev) { fileReaderInline = reader.result + ':' + (ev.target === reader ? 'true' : 'false'); };
reader.onloadend = function(ev) { fileReaderEnd = ev.type + ':' + reader.readyState; };
reader.readAsText(blob);
__browserTestRunFor(5);
surfaceOk(FileReader.EMPTY === 0 && FileReader.LOADING === 1 && FileReader.DONE === 2 && fileReaderLoad === 'event:true:true:2' && fileReaderInline === 'hello:true' && fileReaderEnd === 'loadend:2', 'FileReader readAsText');
var dataReader = new FileReader();
dataReader.readAsDataURL(blob);
__browserTestRunFor(5);
surfaceOk(dataReader.result === 'data:text/plain;base64,aGVsbG8=', 'FileReader readAsDataURL');
var bytesReader = new FileReader();
bytesReader.readAsArrayBuffer(blob);
__browserTestRunFor(5);
var bytesView = new Uint8Array(bytesReader.result);
surfaceOk(bytesReader.result.byteLength === 5 && bytesView.length === 5 && bytesView[0] === 104 && bytesView[4] === 111, 'FileReader readAsArrayBuffer');
var abortReader = new FileReader();
var abortLog = 'pending';
abortReader.onabort = function(ev) { abortLog = ev.type + ':' + (ev.target === abortReader ? 'true' : 'false'); };
abortReader.abort();
surfaceOk(abortReader.readyState === 2 && abortLog === 'abort:true', 'FileReader abort');
var abortDuringReadReader = new FileReader();
var abortDuringReadLog = 'pending';
abortDuringReadReader.onload = function() { abortDuringReadLog = 'loaded'; };
abortDuringReadReader.onabort = function(ev) { abortDuringReadLog = ev.type + ':' + abortDuringReadReader.readyState; };
abortDuringReadReader.readAsText(blob);
abortDuringReadReader.abort();
__browserTestRunFor(5);
surfaceOk(abortDuringReadLog === 'abort:2' && abortDuringReadReader.result === null, 'FileReader abort cancels queued read');

var seedA = document.getElementById('seed-a');
var seedB = document.getElementById('seed-b');
var nestedSeed = document.getElementById('nested-seed');
surfaceOk(document.querySelector('#seed-a') === seedA, 'document query seed identity');
surfaceOk(document.querySelectorAll('.seed').length === 2, 'document querySelectorAll count');
surfaceOk(document.getElementsByClassName('seed').length === 2, 'document class query count');
surfaceOk(document.getElementsByTagName('p').length === 2, 'document tag query count');
surfaceOk(root.querySelectorAll('p.seed[data-role~="primary"]').length === 1, 'element querySelectorAll attr count');
surfaceOk(seedA.matches('p.seed.primary[data-role~="primary"]'), 'matches');
surfaceOk(nestedSeed.closest('#fixture-root') === root, 'closest');
surfaceOk(root.ownerDocument === document && seedA.ownerDocument === document && document.ownerDocument === null, 'ownerDocument');
surfaceOk(seedA.parentElement === root && nestedSeed.parentElement === seedA, 'parentElement child links');
surfaceOk(root.parentElement === document.body, 'parentElement body link');
surfaceOk(document.documentElement.parentElement === null, 'parentElement documentElement null');
surfaceOk(root.firstElementChild === seedA && root.lastElementChild === seedB && seedA.nextElementSibling === seedB && seedB.previousElementSibling === seedA && nestedSeed.parentElement === seedA, 'element structural getters');
surfaceOk(document.isConnected && document.body.isConnected && document.contains(root) && document.contains(nestedSeed), 'document connectivity surface');
var connectedProbe = document.createElement('div');
surfaceOk(!connectedProbe.isConnected && root.isConnected && nestedSeed.isConnected, 'Node.isConnected initial states');
root.appendChild(connectedProbe);
surfaceOk(connectedProbe.isConnected, 'Node.isConnected after append');
root.removeChild(connectedProbe);
surfaceOk(!connectedProbe.isConnected, 'Node.isConnected after remove');

function ObservedFixtureBase() {}
Object.defineProperties(ObservedFixtureBase, {
  observedAttributes: { configurable: true, enumerable: true, get: function() { return ['data-watch']; } }
});
function ObservedFixtureChild() {}
ObservedFixtureChild.prototype = Object.create(ObservedFixtureBase.prototype);
ObservedFixtureChild.prototype.constructor = ObservedFixtureChild;
var observedDescriptor = Object.getOwnPropertyDescriptor(ObservedFixtureBase, 'observedAttributes');
var observedFinder = function(ctor) {
  for (; ctor;) {
    var descriptor = Object.getOwnPropertyDescriptor(ctor, 'observedAttributes');
    if (descriptor) return descriptor.get;
    ctor = Object.getPrototypeOf(ctor.prototype).constructor;
  }
  return function() { return []; };
};
surfaceOk(
  !!observedDescriptor &&
  typeof observedDescriptor.get === 'function' &&
  observedDescriptor.get.call(ObservedFixtureBase)[0] === 'data-watch' &&
  observedFinder(ObservedFixtureChild).call(ObservedFixtureChild)[0] === 'data-watch' &&
  HTMLElement !== Element &&
  HTMLElement.prototype !== Element.prototype &&
  Object.getPrototypeOf(HTMLElement.prototype).constructor === Element &&
  Object.getPrototypeOf(Element.prototype).constructor === Node &&
  Object.getPrototypeOf(Node.prototype).constructor === EventTarget,
  'constructor accessor descriptors and DOM prototype walk'
);
function StaticAccessorFixture() {}
Object.defineProperties(StaticAccessorFixture, {
  template: { configurable: true, enumerable: true, get: function() { return 'static-template'; } }
});
surfaceOk(('template' in StaticAccessorFixture) && Object.prototype.hasOwnProperty.call(StaticAccessorFixture, 'template') && StaticAccessorFixture.template === 'static-template', 'function static accessor existence');

var NativeHTMLElementForProtoWalk = HTMLElement;
function ShimHTMLElementForProtoWalk() {
  return NativeHTMLElementForProtoWalk.call(this) || this;
}
ShimHTMLElementForProtoWalk.prototype = NativeHTMLElementForProtoWalk.prototype;
ShimHTMLElementForProtoWalk.prototype.constructor = ShimHTMLElementForProtoWalk;
Object.setPrototypeOf(ShimHTMLElementForProtoWalk, NativeHTMLElementForProtoWalk);
window.HTMLElement = ShimHTMLElementForProtoWalk;
function ObservedShimFixtureBase() {}
Object.defineProperties(ObservedShimFixtureBase, {
  observedAttributes: { configurable: true, enumerable: true, get: function() { return ['data-shim-watch']; } }
});
ObservedShimFixtureBase.prototype = Object.create(HTMLElement.prototype);
ObservedShimFixtureBase.prototype.constructor = ObservedShimFixtureBase;
function ObservedShimFixtureChild() {}
ObservedShimFixtureChild.prototype = Object.create(ObservedShimFixtureBase.prototype);
ObservedShimFixtureChild.prototype.constructor = ObservedShimFixtureChild;
surfaceOk(
  Element.prototype.constructor === Element &&
  Object.getPrototypeOf(NativeHTMLElementForProtoWalk.prototype).constructor === Element &&
  observedFinder(ObservedShimFixtureChild).call(ObservedShimFixtureChild)[0] === 'data-shim-watch',
  'custom elements adapter keeps DOM prototype walk isolated'
);
window.HTMLElement = NativeHTMLElementForProtoWalk;

var ceLog = [];
function FixtureElement() {
  ceLog.push('ctor:' + this.tagName);
  this.setAttribute('data-ctor', 'yes');
}
FixtureElement.observedAttributes = ['data-watch'];
FixtureElement.prototype = Object.create(HTMLElement.prototype);
FixtureElement.prototype.constructor = FixtureElement;
FixtureElement.prototype.connectedCallback = function() {
  ceLog.push('connected');
  this.setAttribute('data-connected', 'yes');
};
FixtureElement.prototype.disconnectedCallback = function() {
  ceLog.push('disconnected');
};
FixtureElement.prototype.attributeChangedCallback = function(name, oldValue, newValue) {
  ceLog.push('attr:' + name + ':' + oldValue + ':' + newValue);
  this.setAttribute('data-attr', newValue);
};
customElements.define('x-fixture-element', FixtureElement);
var customElement = document.createElement('x-fixture-element');
surfaceOk(customElements.get('x-fixture-element') === FixtureElement && customElement instanceof FixtureElement, 'customElements define/get/prototype');
customElement.setAttribute('id', 'custom-fixture');
customElement.setAttribute('data-watch', 'one');
root.appendChild(customElement);
customElement.setAttribute('data-watch', 'two');
root.removeChild(customElement);
root.appendChild(customElement);
var whenDefinedResult = 'pending';
customElements.whenDefined('x-fixture-element').then(function(ctor) { whenDefinedResult = ctor === FixtureElement ? 'ok' : 'bad'; });
__browserTestRunFor(5);
surfaceOk(whenDefinedResult === 'ok' && customElement.getAttribute('data-ctor') === 'yes' && customElement.getAttribute('data-connected') === 'yes' && customElement.getAttribute('data-attr') === 'two' && ceLog.indexOf('connected') >= 0 && ceLog.indexOf('disconnected') >= 0, 'customElements lifecycle');

var parsedLog = [];
function ParsedFixtureElement() {
  parsedLog.push('ctor:' + this.id);
  this.setAttribute('data-ctor', 'yes');
}
ParsedFixtureElement.observedAttributes = ['data-watch'];
ParsedFixtureElement.prototype = Object.create(HTMLElement.prototype);
ParsedFixtureElement.prototype.constructor = ParsedFixtureElement;
ParsedFixtureElement.prototype.connectedCallback = function() {
  parsedLog.push('connected:' + this.id);
  this.setAttribute('data-connected', 'yes');
  if (!document.getElementById('parsed-fixture-child')) {
    var parsedChild = document.createElement('span');
    parsedChild.setAttribute('id', 'parsed-fixture-child');
    this.appendChild(parsedChild);
  }
};
ParsedFixtureElement.prototype.attributeChangedCallback = function(name, oldValue, newValue) {
  parsedLog.push('attr:' + name + ':' + oldValue + ':' + newValue);
  this.setAttribute('data-attr', newValue);
};
customElements.define('x-parsed-fixture', ParsedFixtureElement);
var parsedFixture = document.getElementById('parsed-fixture');
surfaceOk(parsedFixture instanceof ParsedFixtureElement && parsedFixture.getAttribute('data-ctor') === 'yes' && parsedFixture.getAttribute('data-connected') === 'yes' && parsedFixture.getAttribute('data-attr') === 'initial' && !!document.getElementById('parsed-fixture-child') && parsedLog.join('|') === 'ctor:parsed-fixture|attr:data-watch:null:initial|connected:parsed-fixture', 'customElements parsed upgrade lifecycle ' + parsedLog.join('|'));

var classicLifecycleLog = [];
function ClassicAttachedFixture() {
  classicLifecycleLog.push('ctor:' + this.id);
}
ClassicAttachedFixture.prototype = Object.create(HTMLElement.prototype);
ClassicAttachedFixture.prototype.constructor = ClassicAttachedFixture;
ClassicAttachedFixture.prototype.attached = function() {
  classicLifecycleLog.push('attached:' + this.id);
  this.setAttribute('data-attached', 'yes');
};
ClassicAttachedFixture.prototype.detached = function() {
  classicLifecycleLog.push('detached:' + this.id);
  this.setAttribute('data-detached', 'yes');
};
customElements.define('x-classic-attached-fixture', ClassicAttachedFixture);
var classicAttachedFixture = document.getElementById('classic-attached-fixture');
root.appendChild(classicAttachedFixture);
root.removeChild(classicAttachedFixture);
root.appendChild(classicAttachedFixture);
surfaceOk(classicAttachedFixture instanceof ClassicAttachedFixture && classicAttachedFixture.getAttribute('data-attached') === 'yes' && classicAttachedFixture.getAttribute('data-detached') === 'yes' && classicLifecycleLog.join('|') === 'ctor:classic-attached-fixture|attached:classic-attached-fixture|detached:classic-attached-fixture|attached:classic-attached-fixture', 'customElements attached/detached lifecycle ' + classicLifecycleLog.join('|'));

var patchedLog = [];
function PatchedControllerFixture() {
  var host = this;
  patchedLog.push('ctor:' + this.id);
  this.usePatchedLifecycles = true;
  this.lifecycleIsConnected = false;
  this.polymerController = {
    connectedCallback: function() {
      patchedLog.push('connected:' + host.id + ':' + String(this === host.polymerController) + ':' + String(host.lifecycleIsConnected));
      host.setAttribute('data-patched-connected', 'yes');
      if (!document.getElementById('patched-controller-child')) {
        var patchedChild = document.createElement('div');
        patchedChild.setAttribute('id', 'patched-controller-child');
        patchedChild.textContent = 'patched';
        host.appendChild(patchedChild);
      }
    },
    disconnectedCallback: function() {
      patchedLog.push('disconnected:' + host.id + ':' + String(this === host.polymerController) + ':' + String(host.lifecycleIsConnected));
      host.setAttribute('data-patched-disconnected', 'yes');
    }
  };
}
PatchedControllerFixture.prototype = Object.create(HTMLElement.prototype);
PatchedControllerFixture.prototype.constructor = PatchedControllerFixture;
customElements.define('x-patched-controller-fixture', PatchedControllerFixture);
var patchedFixture = document.getElementById('patched-controller-fixture');
root.appendChild(patchedFixture);
root.removeChild(patchedFixture);
root.appendChild(patchedFixture);
surfaceOk(patchedFixture instanceof PatchedControllerFixture && patchedFixture.getAttribute('data-patched-connected') === 'yes' && patchedFixture.getAttribute('data-patched-disconnected') === 'yes' && !!document.getElementById('patched-controller-child') && patchedLog.join('|') === 'ctor:patched-controller-fixture|connected:patched-controller-fixture:true:true|disconnected:patched-controller-fixture:true:false|connected:patched-controller-fixture:true:true', 'customElements patched controller lifecycle ' + patchedLog.join('|'));

var disableUpgradeLog = [];
function DisableUpgradeFixture() {
  this.__isUpgradeDisabled = this.hasAttribute('disable-upgrade');
  disableUpgradeLog.push('ctor:' + String(this.__isUpgradeDisabled) + ':' + String(this.isConnected));
}
DisableUpgradeFixture.observedAttributes = ['disable-upgrade'];
DisableUpgradeFixture.prototype = Object.create(HTMLElement.prototype);
DisableUpgradeFixture.prototype.constructor = DisableUpgradeFixture;
DisableUpgradeFixture.prototype.connectedCallback = function() {
  if (this.__isUpgradeDisabled) {
    disableUpgradeLog.push('connected-blocked:' + String(this.isConnected));
    return;
  }
  disableUpgradeLog.push('connected-ready:' + String(this.isConnected));
  this.setAttribute('data-resumed', String(this.isConnected));
  if (!document.getElementById('disable-upgrade-child')) {
    var resumedChild = document.createElement('span');
    resumedChild.setAttribute('id', 'disable-upgrade-child');
    resumedChild.textContent = 'resumed';
    this.appendChild(resumedChild);
  }
};
DisableUpgradeFixture.prototype.attributeChangedCallback = function(name, oldValue, newValue) {
  disableUpgradeLog.push('attr:' + name + ':' + String(newValue === null) + ':' + String(this.isConnected));
  if (name === 'disable-upgrade' && newValue === null) {
    this.__isUpgradeDisabled = false;
    if (this.isConnected) this.connectedCallback();
  }
};
customElements.define('x-disable-upgrade-fixture', DisableUpgradeFixture);
var disableUpgradeFixture = document.getElementById('disable-upgrade-fixture');
surfaceOk(disableUpgradeFixture instanceof DisableUpgradeFixture && disableUpgradeFixture.__isUpgradeDisabled === true && disableUpgradeFixture.getAttribute('data-resumed') === null && !document.getElementById('disable-upgrade-child'), 'customElements disable-upgrade stays blocked before attribute removal ' + disableUpgradeLog.join('|'));
disableUpgradeFixture.removeAttribute('disable-upgrade');
surfaceOk(disableUpgradeFixture.__isUpgradeDisabled === false && !disableUpgradeFixture.hasAttribute('disable-upgrade') && disableUpgradeFixture.getAttribute('data-resumed') === 'true' && !!document.getElementById('disable-upgrade-child') && disableUpgradeLog.indexOf('connected-ready:true') >= 0, 'customElements disable-upgrade resumes on connected removal ' + disableUpgradeLog.join('|'));

var attrOverrideLog = [];
function AttributeOverrideFixture() {}
AttributeOverrideFixture.observedAttributes = ['data-override'];
AttributeOverrideFixture.prototype = Object.create(HTMLElement.prototype);
AttributeOverrideFixture.prototype.constructor = AttributeOverrideFixture;
AttributeOverrideFixture.prototype.setAttribute = function(name, value) {
  attrOverrideLog.push('set:' + name + ':' + value);
  return HTMLElement.prototype.setAttribute.call(this, name, value);
};
AttributeOverrideFixture.prototype.removeAttribute = function(name) {
  attrOverrideLog.push('remove:' + name);
  return HTMLElement.prototype.removeAttribute.call(this, name);
};
AttributeOverrideFixture.prototype.attributeChangedCallback = function(name, oldValue, newValue) {
  attrOverrideLog.push('attr:' + name + ':' + String(oldValue) + ':' + String(newValue));
};
customElements.define('x-attr-override-fixture', AttributeOverrideFixture);
var attrOverrideFixture = document.getElementById('attr-override-fixture');
attrOverrideFixture.setAttribute('data-override', 'one');
attrOverrideFixture.removeAttribute('data-override');
surfaceOk(attrOverrideFixture instanceof AttributeOverrideFixture && !Object.prototype.hasOwnProperty.call(attrOverrideFixture, 'removeAttribute') && !Object.prototype.hasOwnProperty.call(attrOverrideFixture, 'setAttribute') && attrOverrideLog.join('|') === 'set:data-override:one|attr:data-override:null:one|remove:data-override|attr:data-override:one:null', 'customElements prototype attribute overrides ' + attrOverrideLog.join('|'));

var child = document.createElement('section');
child.setAttribute('id', 'modern-surface-child');
child.setAttribute('class', 'modern-surface-child query-target');
child.setAttribute('data-kind', 'modern');
child.setAttribute('data-temp', 'remove-me');
surfaceOk(child.getAttribute('data-kind') === 'modern' && child.hasAttribute('data-temp'), 'attribute read before remove');
surfaceOk(child.id === 'modern-surface-child' && child.className === 'modern-surface-child query-target', 'id/className accessors');
surfaceOk(child.tagName === 'SECTION' && child.nodeName === 'SECTION', 'tag/node names');
var text = document.createTextNode('modern surface');
child.appendChild(text);
var comment = document.createComment('ignored');
child.appendChild(comment);
root.appendChild(child);
var eventPixel = document.createElement('div');
eventPixel.setAttribute('id', 'modern-event-pixel');
eventPixel.setAttribute('class', 'event-pixel-box');
eventPixel.style.setProperty('background-color', 'rgb(180, 20, 20)');
root.appendChild(eventPixel);
var cloneSource = document.createElement('div');
cloneSource.setAttribute('class', 'clone-source');
cloneSource.setAttribute('data-clone', 'source');
var cloneSourceChild = document.createElement('em');
cloneSourceChild.setAttribute('class', 'clone-child');
cloneSourceChild.appendChild(document.createTextNode('Clone child'));
cloneSource.appendChild(cloneSourceChild);
var shallowClone = cloneSource.cloneNode(false);
shallowClone.setAttribute('id', 'modern-shallow-clone');
shallowClone.setAttribute('class', 'clone-box shallow');
shallowClone.textContent = 'Shallow';
root.appendChild(shallowClone);
var deepClone = cloneSource.cloneNode(true);
deepClone.setAttribute('id', 'modern-deep-clone');
deepClone.setAttribute('class', 'clone-box deep');
deepClone.setAttribute('data-clone', 'deep');
root.appendChild(deepClone);
surfaceOk(shallowClone !== cloneSource && shallowClone.children.length === 0 && shallowClone.textContent === 'Shallow' && shallowClone.getAttribute('data-clone') === 'source', 'cloneNode shallow');
surfaceOk(deepClone !== cloneSource && deepClone.firstChild !== cloneSource.firstChild && deepClone.children.length === 1 && deepClone.textContent === 'Clone child' && deepClone.getAttribute('data-clone') === 'deep', 'cloneNode deep');
surfaceOk(child.parentNode === root && child.firstChild === text && child.lastChild === comment, 'append relationship');
surfaceOk(text.nextSibling === comment && comment.previousSibling === text && comment.nodeType === 8, 'sibling/comment relationship');
surfaceOk(child.childNodes.length === 2 && child.children.length === 0 && child.textContent === 'modern surface', 'child/text getters before nested');
child.removeAttribute('data-temp');
surfaceOk(!child.hasAttribute('data-temp') && child.getAttribute('data-temp') === null, 'removeAttribute readback');

var nested = document.createElement('span');
nested.setAttribute('id', 'modern-nested');
nested.setAttribute('class', 'nested query-target');
nested.appendChild(document.createTextNode('nested'));
child.appendChild(nested);
surfaceOk(child.childNodes.length === 3 && child.children.length === 1 && child.children[0] === nested, 'child collections after nested');
var siblingSnapshot = child.childNodes;
var siblingParking = document.createElement('div');
siblingParking.appendChild(comment);
surfaceOk(text.nextSibling === nested && nested.previousSibling === text && comment.previousSibling === null && comment.nextSibling === null, 'both sides relink across reparent');
child.removeChild(text);
surfaceOk(nested.previousSibling === null && text.previousSibling === null && text.nextSibling === null && siblingSnapshot[0] === text && siblingSnapshot[1] === comment && siblingSnapshot[2] === nested, 'removal endpoints and ordered child snapshot');
child.insertBefore(text, nested);
child.insertBefore(comment, nested);
surfaceOk(child.textContent === 'modern surfacenested', 'textContent getter after nested');
child.className = 'modern-surface-child query-target renamed';
surfaceOk(child.getAttribute('class') === 'modern-surface-child query-target renamed', 'className setter');
child.classList.add('active');
child.classList.remove('renamed');
var toggleOn = child.classList.toggle('toggle');
var toggleOff = child.classList.toggle('toggle');
surfaceOk(child.classList.contains('active') && !child.classList.contains('renamed') && toggleOn === true && toggleOff === false && child.getAttribute('class') === 'modern-surface-child query-target active', 'classList methods');
child.dataset.bootPhase = 'modern-dataset';
child.dataset.loaded = 'true';
surfaceOk(child.dataset.bootPhase === 'modern-dataset' && child.dataset.loaded === 'true' && child.dataset.failed === undefined && child.getAttribute('data-boot-phase') === 'modern-dataset' && child.getAttribute('data-loaded') === 'true', 'dataset child accessors');
root.dataset.version = 'fixture-v1';
surfaceOk(root.dataset.version === 'fixture-v1' && root.getAttribute('data-version') === 'fixture-v1', 'dataset root version');
var reflected = document.createElement('a');
reflected.id = 'modern-reflected';
reflected.href = 'https://example.test/path';
reflected.title = 'Reflected';
reflected.name = 'anchor-name';
reflected.disabled = true;
var reflectedDisabledOn = reflected.disabled && reflected.hasAttribute('disabled');
reflected.disabled = false;
root.appendChild(reflected);
var input = document.createElement('input');
input.id = 'modern-input';
input.type = 'checkbox';
input.value = 'yes';
input.placeholder = 'choose';
input.checked = true;
root.appendChild(input);
surfaceOk(reflected.href === 'https://example.test/path' && reflected.title === 'Reflected' && reflected.name === 'anchor-name' && reflectedDisabledOn && reflected.disabled === false && !reflected.hasAttribute('disabled'), 'reflected string/bool accessors');
surfaceOk(input.type === 'checkbox' && input.value === 'yes' && input.placeholder === 'choose' && input.checked === true && input.getAttribute('checked') === '', 'reflected input accessors');
var eventLog = '';
function addEventLog(part) { eventLog = eventLog === '' ? part : eventLog + '|' + part; }
function modernListener(ev) { addEventLog(ev.type + ':' + (ev.target === child ? 'true' : 'false') + ':' + (ev.currentTarget === child ? 'true' : 'false')); ev.preventDefault(); }
function removedListener() { addEventLog('removed'); }
child.addEventListener('modern-event', modernListener);
child.addEventListener('modern-event', modernListener);
child.addEventListener('modern-event', removedListener);
child.removeEventListener('modern-event', removedListener);
var eventObj = new Event('modern-event', { cancelable: true });
var dispatchResult = child.dispatchEvent(eventObj);
var objectListener = { handleEvent: function(ev) { addEventLog('obj:' + ev.type + ':' + (this === objectListener ? 'true' : 'false')); } };
child.addEventListener('object-event', objectListener);
child.dispatchEvent(new Event('object-event'));
child.onmoderninline = function(ev) { addEventLog('inline:' + ev.type + ':' + (ev.target === child ? 'true' : 'false')); };
child.dispatchEvent(new Event('moderninline'));
var documentHit = 'none';
document.addEventListener('modern-doc', function(ev) { documentHit = ev.type + ':' + (ev.target === document ? 'true' : 'false'); });
document.dispatchEvent(new Event('modern-doc'));
var windowHit = 'none';
var windowType = typeof window;
var windowSameGlobal = window === globalThis ? 'true' : 'false';
var windowAddType = typeof window.addEventListener;
var globalAddType = typeof globalThis.addEventListener;
window.addEventListener('modern-window', function(ev) { windowHit = ev.type + ':' + (ev.target === window ? 'true' : 'false'); });
window.dispatchEvent(new Event('modern-window'));
surfaceOk(eventLog === 'modern-event:true:true|obj:object-event:true|inline:moderninline:true' && dispatchResult === false && eventObj.defaultPrevented === true && eventObj.currentTarget === null, 'event target dispatch');
surfaceOk(documentHit === 'modern-doc:true' && windowHit === 'modern-window:true', 'document/window event targets doc=' + documentHit + ' window=' + windowHit + ' windowType=' + windowType + ' sameGlobal=' + windowSameGlobal + ' winAdd=' + windowAddType + ' globalAdd=' + globalAddType);
var propagationLog = '';
function addPropagationLog(part) { propagationLog = propagationLog === '' ? part : propagationLog + '|' + part; }
function rootCapture(ev) { addPropagationLog('root-capture:' + ev.eventPhase + ':' + (ev.currentTarget === root ? 'true' : 'false') + ':' + (ev.target === eventPixel ? 'true' : 'false')); }
function rootBubble(ev) { addPropagationLog('root-bubble:' + ev.eventPhase + ':' + (ev.currentTarget === root ? 'true' : 'false')); }
function targetCapture(ev) { addPropagationLog('target-capture:' + ev.eventPhase); }
function targetOnce(ev) { addPropagationLog('target-once:' + ev.eventPhase); eventPixel.style.setProperty('background-color', 'rgb(40, 90, 210)'); ev.preventDefault(); }
root.addEventListener('paint-probe', rootCapture, { capture: true });
root.addEventListener('paint-probe', rootBubble);
eventPixel.addEventListener('paint-probe', targetCapture, true);
eventPixel.addEventListener('paint-probe', targetOnce, { once: true });
eventPixel['onpaint-probe'] = function(ev) { addPropagationLog('inline:' + ev.eventPhase); };
var firstPaintEvent = new Event('paint-probe', { bubbles: true, cancelable: true });
var firstPaintResult = eventPixel.dispatchEvent(firstPaintEvent);
var secondPaintResult = eventPixel.dispatchEvent(new Event('paint-probe', { bubbles: true, cancelable: true }));
surfaceOk(propagationLog === 'root-capture:1:true:true|target-capture:2|target-once:2|inline:2|root-bubble:3:true|root-capture:1:true:true|target-capture:2|inline:2|root-bubble:3:true' && firstPaintResult === false && secondPaintResult === true && firstPaintEvent.defaultPrevented === true && firstPaintEvent.composedPath()[0] === eventPixel, 'event propagation/options');
var stopLog = '';
root.addEventListener('stop-probe', function() { stopLog = 'root'; });
eventPixel.addEventListener('stop-probe', function(ev) { stopLog = 'target'; ev.stopPropagation(); });
eventPixel.dispatchEvent(new Event('stop-probe', { bubbles: true }));
surfaceOk(stopLog === 'target', 'event stopPropagation');
var removedCaptureLog = 'none';
function removedCapture() { removedCaptureLog = 'hit'; }
root.addEventListener('remove-probe', removedCapture, true);
root.removeEventListener('remove-probe', removedCapture, { capture: true });
eventPixel.dispatchEvent(new Event('remove-probe', { bubbles: true }));
surfaceOk(removedCaptureLog === 'none', 'event remove capture');
var customEvent = new CustomEvent('custom-probe', { detail: 'payload', bubbles: true });
var mouseEvent = new MouseEvent('click', { clientX: 31, clientY: 32, button: 1, buttons: 1, ctrlKey: true });
var keyboardEvent = new KeyboardEvent('keydown', { key: 'A', code: 'KeyA', ctrlKey: true, keyCode: 65 });
var messageEvent = new MessageEvent('message', { data: 'hello', origin: 'https://example.test' });
var inputEvent = new InputEvent('input', { data: 'x', inputType: 'insertText' });
var wheelEvent = new WheelEvent('wheel', { deltaX: 4, deltaY: 9, deltaZ: 0 });
surfaceOk(customEvent.detail === 'payload' && mouseEvent.clientX === 31 && mouseEvent.clientY === 32 && mouseEvent.button === 1 && mouseEvent.ctrlKey === true && keyboardEvent.key === 'A' && keyboardEvent.code === 'KeyA' && keyboardEvent.ctrlKey === true && keyboardEvent.keyCode === 65 && keyboardEvent.which === 65 && messageEvent.data === 'hello' && messageEvent.origin === 'https://example.test' && inputEvent.data === 'x' && inputEvent.inputType === 'insertText' && wheelEvent.deltaY === 9, 'event subclasses');
var attrNames = child.getAttributeNames();
var sawDataKind = false;
for (var attrNameIndex = 0; attrNameIndex < attrNames.length; attrNameIndex = attrNameIndex + 1) {
  if (attrNames[attrNameIndex] === 'data-kind') sawDataKind = true;
}
var sawDataKindAttr = false;
for (var attrIndex = 0; attrIndex < child.attributes.length; attrIndex = attrIndex + 1) {
  if (child.attributes[attrIndex].name === 'data-kind' && child.attributes[attrIndex].value === 'modern') sawDataKindAttr = true;
}
surfaceOk(attrNames.length === 5 && sawDataKind && child.attributes.length === 5 && sawDataKindAttr, 'attribute enumeration');

surfaceOk(document.querySelector('#modern-surface-child') === child, 'document query child identity');
surfaceOk(root.querySelector('.nested') === nested, 'element query nested identity');
var universalNodes = root.querySelectorAll('*');
var universalElementsOnly = universalNodes.length > 0;
for (var universalIndex = 0; universalIndex < universalNodes.length; universalIndex = universalIndex + 1) {
  if (universalNodes[universalIndex] === root || universalNodes[universalIndex].nodeType !== 1) universalElementsOnly = false;
}
surfaceOk(universalElementsOnly, 'universal selector elements only');
surfaceOk(root.getElementsByClassName('query-target').length === 2, 'element class query count before fragment');
surfaceOk(root.getElementsByTagName('span').length === 2, 'element tag query count before fragment');

var frag = document.createDocumentFragment();
var fragA = document.createElement('span');
fragA.setAttribute('id', 'modern-frag-a');
fragA.setAttribute('class', 'frag query-target');
fragA.appendChild(document.createTextNode('A'));
var fragB = document.createElement('span');
fragB.setAttribute('id', 'modern-frag-b');
fragB.setAttribute('class', 'frag');
fragB.appendChild(document.createTextNode('B'));
frag.appendChild(fragA);
frag.appendChild(fragB);
root.appendChild(frag);
surfaceOk(fragA.parentNode === root && fragB.parentNode === root && root.contains(fragA), 'fragment append');

var before = document.createElement('span');
before.setAttribute('id', 'modern-before-frag-b');
root.insertBefore(before, fragB);
surfaceOk(before.nextSibling === fragB && fragB.previousSibling === before, 'insertBefore links');

var replacement = document.createElement('div');
replacement.setAttribute('id', 'modern-replacement');
replacement.setAttribute('class', 'query-target');
replacement.appendChild(document.createTextNode('Replacement'));
var old = root.replaceChild(replacement, before);
surfaceOk(old === before && before.parentNode === null && replacement.parentNode === root, 'replaceChild');

var newParent = document.createElement('div');
newParent.setAttribute('id', 'modern-new-parent');
root.appendChild(newParent);
newParent.appendChild(fragA);
surfaceOk(fragA.parentNode === newParent && newParent.contains(fragA) && root.querySelector('#modern-frag-a') === fragA, 'reparent');

var removed = root.removeChild(fragB);
surfaceOk(removed === fragB && fragB.parentNode === null && document.querySelector('#modern-frag-b') === null, 'removeChild');

var htmlBox = document.createElement('div');
htmlBox.setAttribute('id', 'modern-html-box');
htmlBox.innerHTML = '<span class="from-html" data-x="1">HTML</span><span class="from-html second">Two</span>';
root.appendChild(htmlBox);
surfaceOk(htmlBox.children.length === 2 && htmlBox.querySelectorAll('.from-html').length === 2 && htmlBox.textContent === 'HTMLTwo', 'innerHTML parse/query');
var template = document.createElement('template');
template.innerHTML = '<span id="modern-template-source">Template</span><em>Two</em>';
surfaceOk(template.content && template.content === template.content && template.content.nodeType === Node.DOCUMENT_FRAGMENT_NODE && template.children.length === 0 && template.content.children.length === 2, 'template content');
var templateElementClone = template.cloneNode(true);
var templateElementCloneChild = templateElementClone.content.querySelector('#modern-template-source');
surfaceOk(templateElementClone !== template && templateElementClone.content !== template.content && templateElementClone.children.length === 0 && templateElementClone.content.children.length === 2 && templateElementCloneChild && templateElementCloneChild.textContent === 'Template', 'template element deep clone content');
var templateElementShallowClone = template.cloneNode(false);
surfaceOk(templateElementShallowClone.content && templateElementShallowClone.content.children.length === 0, 'template element shallow clone content empty');
var templateClone = document.importNode(template.content, true);
templateClone.firstChild.id = 'modern-template-clone';
root.appendChild(templateClone);
surfaceOk(root.querySelector('#modern-template-clone').textContent === 'Template', 'template content clone');
var shadowHost = document.createElement('div');
shadowHost.setAttribute('id', 'modern-shadow-host');
root.appendChild(shadowHost);
var shadowRoot = shadowHost.attachShadow({mode: 'open'});
var shadowChild = document.createElement('span');
shadowChild.setAttribute('id', 'modern-shadow-child');
shadowChild.textContent = 'Shadow';
shadowRoot.appendChild(shadowChild);
surfaceOk(shadowRoot instanceof DocumentFragment && shadowRoot instanceof ShadowRoot && shadowRoot.host === shadowHost && shadowRoot.mode === 'open', 'shadow root prototype and host');
surfaceOk(shadowHost.shadowRoot === shadowRoot && shadowRoot.parentNode === null && shadowChild.parentNode === shadowRoot && shadowChild.getRootNode() === shadowRoot, 'shadow root links');
surfaceOk(shadowRoot.childNodes.length === 1 && shadowRoot.children.length === 1 && shadowRoot.querySelector('#modern-shadow-child') === shadowChild && shadowHost.querySelector('#modern-shadow-child') === null, 'shadow root query boundary');
surfaceOk(shadowChild.isConnected === true, 'shadow child connectivity');
var nativeShadowRootCtor = ShadowRoot;
function PolyShadowRoot() {}
PolyShadowRoot.prototype = Object.create(DocumentFragment.prototype);
window.ShadowRoot = PolyShadowRoot;
var polyShadowHost = document.createElement('div');
root.appendChild(polyShadowHost);
var polyShadowRoot = polyShadowHost.attachShadow({mode: 'closed'});
surfaceOk(polyShadowRoot instanceof ShadowRoot && polyShadowRoot.host === polyShadowHost && polyShadowRoot.mode === 'closed' && polyShadowHost.shadowRoot === null, 'shadow root survives constructor replacement');
window.ShadowRoot = nativeShadowRootCtor;
var parsedDoc = new DOMParser().parseFromString('<html><body><div id="parsed-one" data-p="ok">Parsed</div></body></html>', 'text/html');
var parsedNode = parsedDoc.getElementById('parsed-one');
var serializedParsed = new XMLSerializer().serializeToString(parsedNode);
surfaceOk(!!parsedDoc.documentElement && !!parsedDoc.body && parsedNode && parsedDoc.querySelector('#parsed-one') === parsedNode && parsedDoc.querySelectorAll('div').length === 1 && parsedDoc.getElementsByTagName('div').length === 1 && serializedParsed.indexOf('data-p="ok"') >= 0 && serializedParsed.indexOf('Parsed') >= 0, 'DOMParser/XMLSerializer');
root.setAttribute('data-parser-check', parsedNode ? parsedNode.getAttribute('data-p') : 'missing');

replacement.textContent = 'Reset';
replacement.style.setProperty('background-color', 'rgb(200, 10, 20)');
surfaceOk(replacement.textContent === 'Reset' && replacement.childNodes.length === 1 && replacement.getAttribute('style') === 'background-color: rgb(200, 10, 20)' && replacement.style.getPropertyValue('background-color') === 'rgb(200, 10, 20)' && replacement.style.backgroundColor === 'rgb(200, 10, 20)', 'text/style readback');
replacement.insertAdjacentHTML('afterend', '<span id="modern-adjacent" class="query-target">Adjacent</span>');
surfaceOk(root.querySelector('#modern-adjacent').previousSibling === replacement, 'insertAdjacentHTML');
surfaceOk(root.querySelectorAll('#fixture-root > .query-target, #fixture-root .frag').length === 4, 'selector list count');
root.setAttribute('data-modern-surface-check', surfaceCheck);
"""
      Html = """<html><head><style>
body { margin: 0; background: white; font-size: 12px; }
#fixture-root { width: 220px; min-height: 100px; background: #eeeeee; }
.seed { display: none; }
.modern-surface-child { display: block; width: 104px; height: 42px; background: rgb(20, 150, 110); color: white; }
.event-pixel-box { display: block; width: 104px; height: 24px; background: rgb(180, 20, 20); }
.clone-box { display: block; width: 104px; height: 22px; background: rgb(150, 80, 10); color: white; }
.clone-box.deep { background: rgb(30, 120, 170); }
</style></head><body><div id="fixture-root">
  <p id="seed-a" class="seed primary" data-role="primary extra"><span id="nested-seed" class="nested-seed">seed</span></p>
  <p id="seed-b" class="seed secondary" data-role="secondary">seed b</p>
</div><x-parsed-fixture id="parsed-fixture" data-watch="initial"></x-parsed-fixture><x-classic-attached-fixture id="classic-attached-fixture"></x-classic-attached-fixture><x-patched-controller-fixture id="patched-controller-fixture"></x-patched-controller-fixture><x-disable-upgrade-fixture id="disable-upgrade-fixture" disable-upgrade></x-disable-upgrade-fixture><x-attr-override-fixture id="attr-override-fixture"></x-attr-override-fixture></body></html>"""
      Queries =
        [ query "#custom-fixture"
          |> withCount 1
          |> withTag "x-fixture-element"
          |> withAttr "data-ctor" "yes"
          |> withAttr "data-connected" "yes"
          |> withAttr "data-attr" "two"
          query "#parsed-fixture"
          |> withCount 1
          |> withTag "x-parsed-fixture"
          |> withAttr "data-ctor" "yes"
          |> withAttr "data-connected" "yes"
          |> withAttr "data-attr" "initial"
          query "#parsed-fixture-child" |> withCount 1
          query "#classic-attached-fixture"
          |> withCount 1
          |> withTag "x-classic-attached-fixture"
          |> withAttr "data-attached" "yes"
          |> withAttr "data-detached" "yes"
          query "#patched-controller-fixture"
          |> withCount 1
          |> withTag "x-patched-controller-fixture"
          |> withAttr "data-patched-connected" "yes"
          |> withAttr "data-patched-disconnected" "yes"
          query "#patched-controller-child" |> withCount 1 |> withText "patched"
          query "#disable-upgrade-fixture"
          |> withCount 1
          |> withTag "x-disable-upgrade-fixture"
          |> withAttr "data-resumed" "true"
          query "#disable-upgrade-child" |> withCount 1 |> withText "resumed"
          query "#modern-surface-child"
          |> withCount 1
          |> withTag "section"
          |> withText "modern surfacenested"
          |> withAttr "data-kind" "modern"
          |> withAttr "data-boot-phase" "modern-dataset"
          |> withAttr "data-loaded" "true"
          |> withAttr "class" "modern-surface-child query-target active"
          query "#modern-surface-child[data-temp]" |> withCount 0
          query "#modern-reflected"
          |> withCount 1
          |> withTag "a"
          |> withAttr "href" "https://example.test/path"
          |> withAttr "title" "Reflected"
          |> withAttr "name" "anchor-name"
          query "#modern-reflected[disabled]" |> withCount 0
          query "#modern-input"
          |> withCount 1
          |> withTag "input"
          |> withAttr "type" "checkbox"
          |> withAttr "value" "yes"
          |> withAttr "placeholder" "choose"
          |> withAttr "checked" ""
          query "#modern-event-pixel"
          |> withCount 1
          |> withTag "div"
          |> withAttr "style" "background-color: rgb(40, 90, 210)"
          query "#modern-shallow-clone"
          |> withCount 1
          |> withTag "div"
          |> withText "Shallow"
          |> withAttr "data-clone" "source"
          |> withAttr "class" "clone-box shallow"
          query "#modern-shallow-clone .clone-child" |> withCount 0
          query "#modern-deep-clone"
          |> withCount 1
          |> withTag "div"
          |> withText "Clone child"
          |> withAttr "data-clone" "deep"
          |> withAttr "class" "clone-box deep"
          query "#modern-deep-clone .clone-child"
          |> withCount 1
          |> withTag "em"
          |> withText "Clone child"
          query "#modern-surface-child .nested"
          |> withCount 1
          |> withTag "span"
          |> withText "nested"
          query "#modern-new-parent #modern-frag-a"
          |> withCount 1
          |> withTag "span"
          |> withText "A"
          query "#modern-frag-b" |> withCount 0
          query "#modern-replacement"
          |> withCount 1
          |> withTag "div"
          |> withText "Reset"
          |> withAttr "style" "background-color: rgb(200, 10, 20)"
          query "#modern-html-box .from-html" |> withCount 2
          query "#modern-adjacent.query-target"
          |> withCount 1
          |> withText "Adjacent"
          query "#modern-shadow-host" |> withCount 1 |> withTag "div"
          query "#modern-shadow-child" |> withCount 0
          query ".query-target" |> withCount 5
          query "#fixture-root > .query-target, #fixture-root .frag" |> withCount 4
          query "#fixture-root"
          |> withCount 1
          |> withAttr "data-version" "fixture-v1"
          |> withAttr "data-parser-check" "ok"
          |> withAttr "data-modern-surface-check" "ok" ]
      Pixels =
        [ pixel "modern dom surface handle paint" 0 0 104 42 (Color.rgba 20uy 150uy 110uy 255uy) 35 1100
          pixel "modern event propagated paint" 0 42 104 24 (Color.rgba 40uy 90uy 210uy 255uy) 35 700
          pixel "modern shallow clone paint" 0 66 104 22 (Color.rgba 150uy 80uy 10uy 255uy) 35 600
          pixel "modern deep clone paint" 0 88 104 22 (Color.rgba 30uy 120uy 170uy 255uy) 35 600 ] }

let private domHostEventsFixture =
    { Name = "native host input, viewport and custom events"
      Url = "https://example.test/dom-fixture/host-events"
      Width = 200
      Height = 120
      Html = """<html><head><style>
body { margin: 0; background: white; }
#host-click { display: block; width: 104px; height: 24px; background-color: rgb(110, 30, 30); }
#host-input { display: block; box-sizing: border-box; margin: 0; border: 0; width: 104px; height: 24px; background-color: rgb(120, 35, 35); }
#host-scroll { width: 104px; height: 24px; overflow-y: scroll; }
#host-scroll-content { display: block; height: 64px; }
</style></head><body>
<a id="host-click" href="/must-not-navigate"></a>
<input id="host-input">
<div id="host-scroll"><span id="host-scroll-content"></span></div>
</body></html>"""
      PumpIterations = 0
      Mode =
        PageScriptWithActions(
            """
var hostClick = document.getElementById('host-click');
var hostInput = document.getElementById('host-input');
var hostScroll = document.getElementById('host-scroll');
var scrollContent = document.getElementById('host-scroll-content');
hostClick.addEventListener('click', function (ev) {
    hostClick.style.backgroundColor = 'rgb(20, 180, 60)';
    hostClick.setAttribute('data-click', ev.isTrusted && ev.clientX === 7 && ev.clientY === 8 ? 'ok' : 'bad');
    ev.preventDefault();
});
hostInput.addEventListener('focusin', function (ev) {
    hostInput.setAttribute('data-focusin', ev.target === hostInput ? 'ok' : 'bad');
});
hostInput.addEventListener('focus', function (ev) {
    hostInput.setAttribute('data-focus', ev.target === hostInput ? 'ok' : 'bad');
    hostInput.setAttribute('data-active', document.activeElement === hostInput ? 'ok' : 'bad');
});
hostInput.addEventListener('blur', function (ev) {
    hostInput.setAttribute('data-blur', ev.target === hostInput ? 'ok' : 'bad');
});
hostInput.addEventListener('paste', function (ev) {
    hostInput.setAttribute('data-paste', ev.clipboardData.getData('text/plain') === 'host-data' ? 'ok' : 'bad');
});
hostInput.addEventListener('beforeinput', function (ev) {
    hostInput.setAttribute('data-beforeinput', ev.data === 'host-data' && ev.inputType === 'insertFromPaste' &&
        ev.cancelable && hostInput.value === '' ? 'ok' : 'bad');
});
hostInput.addEventListener('input', function (ev) {
    hostInput.setAttribute('data-input', ev.target === hostInput && ev.data === 'host-data' && hostInput.value === 'host-data' ? 'ok' : 'bad');
});
document.addEventListener('keydown', function (ev) {
    if (ev.key === 'K' && ev.ctrlKey === true && ev.target === hostInput) {
        hostInput.setAttribute('data-key', 'ok');
        ev.preventDefault();
    }
});
hostScroll.addEventListener('wheel', function (ev) {
    if (ev.deltaY === 7) {
        ev.preventDefault();
        return;
    }
    hostScroll.setAttribute('data-wheel', (ev.target === hostScroll || ev.target === scrollContent) && ev.deltaX === 0 && ev.deltaY === 22 ? 'ok' : 'bad');
});
hostScroll.addEventListener('scroll', function (ev) {
    hostScroll.setAttribute('data-scroll', ev.target === hostScroll ? 'ok' : 'bad');
});
window.addEventListener('resize', function () {
    var prior = hostInput.getAttribute('data-resize') || '';
    hostInput.setAttribute('data-resize', prior + window.innerWidth + 'x' + window.innerHeight + ';');
});
hostInput.addEventListener('custom-probe', function (ev) {
    hostInput.setAttribute('data-custom', ev.type === 'custom-probe' && ev.detail === 'payload' ? 'ok' : 'bad');
    hostInput.style.backgroundColor = 'rgb(70, 60, 210)';
    ev.preventDefault();
});
document.addEventListener('custom-probe', function (ev) {
    hostInput.setAttribute('data-custom-bubbled', ev.target === hostInput ? 'ok' : 'bad');
});
document.addEventListener('custom-flags', function () {
    hostInput.setAttribute('data-custom-flags-bubbled', 'bad');
});
hostInput.addEventListener('custom-flags', function (ev) {
    hostInput.setAttribute('data-custom-flags', !ev.bubbles && !ev.cancelable ? 'ok' : 'bad');
    ev.preventDefault();
});
var canceled = hostInput.dispatchEvent(new CustomEvent('custom-probe', { detail: 'payload', bubbles: true, cancelable: true }));
var noncancelable = hostInput.dispatchEvent(new CustomEvent('custom-flags'));
hostInput.setAttribute('data-custom-results', canceled === false && noncancelable === true ? 'ok' : 'bad');
""",
            fun doc ->
                let click x y =
                    doc.Input(Browser.VmWire.PointerDown(x, y)) |> ignore
                    doc.Input(Browser.VmWire.PointerUp(x, y))
                let clicked = click 7.0 8.0
                click 7.0 30.0 |> ignore
                let key = doc.Input(Browser.VmWire.KeyDown("K", false, true))
                doc.Input(Browser.VmWire.Paste "host-data") |> ignore
                doc.Input Browser.VmWire.Blur |> ignore
                let sample script = doc.InWorld(fun () -> Js.Program.runPageScriptStringCompletion script)
                let beforeScroll = sample "String(scrollContent.getBoundingClientRect().top)"
                let canceledWheel = doc.Input(Browser.VmWire.Wheel(7.0, 55.0, 0.0, 7.0))
                let afterCancel = sample "String(scrollContent.getBoundingClientRect().top)"
                let wheel = doc.Input(Browser.VmWire.Wheel(7.0, 55.0, 0.0, 22.0))
                let afterScroll = sample "String(scrollContent.getBoundingClientRect().top)"
                doc.Tick(333.0, 222.0, 1.0, 0.0, 0.0) |> ignore
                doc.Pump()
                let viewport = sample "String(window.innerWidth) + 'x' + String(window.innerHeight)"
                let active = sample "document.activeElement === document.body ? 'body' : 'not body'"
                [ if not clicked.Handled || clicked.Navigate.IsSome then
                      sprintf "canceled link click should be handled without navigation: %A" clicked
                  if not key.Handled then
                      "canceled control-key press was not handled"
                  if not canceledWheel.Handled || beforeScroll <> afterCancel then
                      sprintf "canceled wheel should not scroll: before=%A after=%A handled=%b" beforeScroll afterCancel canceledWheel.Handled
                  if not wheel.Handled || beforeScroll <> Some "48" || afterScroll <> Some "26" then
                      sprintf "wheel should scroll content by 22px: before=%A after=%A handled=%b" beforeScroll afterScroll wheel.Handled
                  if viewport <> Some "333x222" then
                      sprintf "VM viewport did not resize: %A" viewport
                  if active <> Some "body" then
                      sprintf "focused input did not return focus to the body on blur: %A" active ])
      Queries =
        [ query "#host-click" |> withCount 1 |> withTag "a" |> withAttr "data-click" "ok"
          query "#host-input" |> withCount 1 |> withTag "input"
          |> withAttr "data-focusin" "ok" |> withAttr "data-focus" "ok" |> withAttr "data-active" "ok"
          |> withAttr "data-blur" "ok" |> withAttr "data-paste" "ok"
          |> withAttr "data-beforeinput" "ok" |> withAttr "data-input" "ok"
          |> withAttr "data-key" "ok" |> withAttr "data-resize" "333x222;200x120;"
          |> withAttr "data-custom" "ok" |> withAttr "data-custom-bubbled" "ok"
          |> withAttr "data-custom-flags" "ok" |> withAttr "data-custom-results" "ok"
          query "#host-input[data-custom-flags-bubbled]" |> withCount 0
          query "#host-scroll" |> withCount 1 |> withAttr "data-wheel" "ok" |> withAttr "data-scroll" "ok" ]
      Pixels =
        [ pixel "native click paint" 0 0 104 24 (Color.rgba 20uy 180uy 60uy 255uy) 35 700
          pixel "custom event paint" 0 24 104 24 (Color.rgba 70uy 60uy 210uy 255uy) 35 700 ] }

let private modernQuoteDomComputedStyleFixture =
    { Name = "modern quotelang generic css declaration surface"
      Url = "https://example.test/dom-fixture/modern-computed-style"
      Width = 180
      Height = 100
      PumpIterations = 0
      Mode =
        PageScript """
var root = document.getElementById('fixture-root');
var target = document.getElementById('target');
var inline = document.getElementById('inline-style');
var failures = [];
function check(value, label) { if (!value) failures.push(label); }

var rootStyle = getComputedStyle(document.documentElement);
check(rootStyle.fontSize === '16px', 'root fontSize=' + rootStyle.fontSize);
check(rootStyle.fontSize.replace('px', '') === '16', 'root fontSize replace');
check(rootStyle.getPropertyValue('font-size') === '16px', 'root getPropertyValue font-size=' + rootStyle.getPropertyValue('font-size'));
check(typeof rootStyle.then === 'undefined', 'root style then=' + rootStyle.then);

var targetStyle = getComputedStyle(target);
check('fontSize' in targetStyle, 'fontSize in computed style');
check(targetStyle.fontSize === '24px', 'target fontSize=' + targetStyle.fontSize);
check(targetStyle.getPropertyValue('font-size') === '24px', 'target getPropertyValue font-size=' + targetStyle.getPropertyValue('font-size'));
check(targetStyle.backgroundColor === 'rgb(30, 40, 50)', 'target backgroundColor=' + targetStyle.backgroundColor);
check(targetStyle['background-color'] === 'rgb(30, 40, 50)', 'target background-color=' + targetStyle['background-color']);
check(targetStyle.paddingTop === '7px' && targetStyle['padding-top'] === '7px', 'target paddingTop=' + targetStyle.paddingTop + '/' + targetStyle['padding-top']);
check(targetStyle.paddingLeft === '11px' && targetStyle['padding-left'] === '11px', 'target paddingLeft=' + targetStyle.paddingLeft + '/' + targetStyle['padding-left']);
check(targetStyle.boxSizing === 'border-box' && targetStyle['box-sizing'] === 'border-box', 'target boxSizing=' + targetStyle.boxSizing);
check(targetStyle.overflowY === 'auto' && targetStyle['overflow-y'] === 'auto', 'target overflowY=' + targetStyle.overflowY);
check(targetStyle.direction === 'rtl', 'target direction=' + targetStyle.direction);

check(inline.style.fontSize === '18px', 'inline style.fontSize=' + inline.style.fontSize);
check(inline.style['font-size'] === '18px', 'inline style font-size=' + inline.style['font-size']);
inline.style.backgroundColor = 'rgb(1, 2, 3)';
inline.style.paddingTop = '5px';
inline.style.setProperty('marginLeft', '9px');
inline.style['border-left-width'] = '3px';
inline.style['margin-right'] = '4px';
check(inline.style.backgroundColor === 'rgb(1, 2, 3)', 'inline style.backgroundColor=' + inline.style.backgroundColor);
check(inline.style['background-color'] === 'rgb(1, 2, 3)', 'inline style background-color=' + inline.style['background-color']);
check(inline.style.paddingTop === '5px' && inline.style['padding-top'] === '5px', 'inline style paddingTop=' + inline.style.paddingTop + '/' + inline.style['padding-top']);
check(inline.style.marginLeft === '9px' && inline.style['margin-left'] === '9px', 'inline style marginLeft=' + inline.style.marginLeft + '/' + inline.style['margin-left']);
check(inline.style.borderLeftWidth === '3px' && inline.style['border-left-width'] === '3px', 'inline style borderLeftWidth=' + inline.style.borderLeftWidth + '/' + inline.style['border-left-width']);
check(inline.style.marginRight === '4px' && inline.style['margin-right'] === '4px', 'inline style marginRight=' + inline.style.marginRight + '/' + inline.style['margin-right']);
inline.style.cssText = 'font-size: 19px; background-color: rgb(4, 5, 6); padding-top: 6px';
check(inline.style.fontSize === '19px' && inline.style['font-size'] === '19px', 'cssText fontSize=' + inline.style.fontSize + '/' + inline.style['font-size']);
check(inline.style.backgroundColor === 'rgb(4, 5, 6)' && inline.style['background-color'] === 'rgb(4, 5, 6)', 'cssText backgroundColor=' + inline.style.backgroundColor + '/' + inline.style['background-color']);
check(inline.style.paddingTop === '6px' && inline.style['padding-top'] === '6px', 'cssText paddingTop=' + inline.style.paddingTop + '/' + inline.style['padding-top']);
check(getComputedStyle(inline).fontSize === '19px', 'inline computed fontSize=' + getComputedStyle(inline).fontSize);
check(getComputedStyle(inline).backgroundColor === 'rgb(4, 5, 6)', 'inline computed backgroundColor=' + getComputedStyle(inline).backgroundColor);

root.setAttribute('data-style-check', failures.length === 0 ? 'ok' : failures.join('|'));
"""
      Html = """<html><head><style>
html { font-size: 16px; }
body { margin: 0; background: white; }
#fixture-root { font-size: 24px; color: rgb(10, 20, 30); }
#target {
  background-color: rgb(30, 40, 50);
  padding-top: 7px;
  padding-left: 11px;
  box-sizing: border-box;
  overflow-y: auto;
  direction: rtl;
}
</style></head><body><div id="fixture-root"><div id="target">target</div><div id="inline-style" style="font-size: 18px">inline</div></div></body></html>"""
      Queries =
        [ query "#fixture-root"
          |> withCount 1
          |> withAttr "data-style-check" "ok" ]
      Pixels = [] }

let private modernQuoteDomCanvasFixture =
    { Name = "modern quotelang canvas draws through primitive host boundary"
      Url = "https://example.test/dom-fixture/modern-canvas"
      Width = 96
      Height = 64
      PumpIterations = 0
      Mode =
        PageScript """
var root = document.getElementById('fixture-root');
var canvas = document.getElementById('fixture-canvas');
var check = 'ok';
var ctx = canvas.getContext('2d');
if (!ctx || typeof ctx.fillRect !== 'function') check = 'context';
if (typeof CanvasRenderingContext2D !== 'function') check = 'constructor';
if (ctx) {
  ctx.fillStyle = 'rgb(255, 0, 0)';
  ctx.fillRect(0, 0, 32, 20);
  ctx.strokeStyle = 'rgb(0, 0, 255)';
  ctx.lineWidth = 4;
  ctx.strokeRect(36, 4, 20, 18);
  ctx.beginPath();
  ctx.moveTo(4, 30);
  ctx.lineTo(60, 30);
  ctx.stroke();
  if (canvas.getContext('2d') !== ctx) check = 'cache';
}
root.setAttribute('data-canvas-check', check);
"""
      Html = """<html><head><style>
body { margin: 0; background: white; }
#fixture-root { display: block; width: 96px; height: 64px; background: white; }
#fixture-canvas { display: block; width: 64px; height: 40px; }
</style></head><body><div id="fixture-root"><canvas id="fixture-canvas" width="64" height="40"></canvas></div></body></html>"""
      Queries =
        [ query "#fixture-root"
          |> withCount 1
          |> withAttr "data-canvas-check" "ok"
          query "#fixture-canvas" |> withCount 1 |> withTag "canvas" ]
      Pixels =
        [ pixel "modern canvas red fillRect" 0 0 32 20 (Color.rgba 255uy 0uy 0uy 255uy) 25 500
          pixel "modern canvas blue stroke" 34 2 26 24 (Color.rgba 0uy 0uy 255uy 255uy) 35 60 ] }

let private modernQuoteDomImageDataFixture =
    { Name = "modern quotelang canvas ImageData and toDataURL"
      Url = "https://example.test/dom-fixture/modern-canvas-imagedata"
      Width = 32
      Height = 32
      PumpIterations = 0
      Mode =
        PageScript """
var root = document.getElementById('fixture-root');
var canvas = document.getElementById('fixture-canvas');
var ctx = canvas.getContext('2d');
var ok = true;
// 1. fillRect flush + getImageData readback
ctx.fillStyle = 'rgb(0, 255, 0)';
ctx.fillRect(0, 0, 8, 8);
var g = ctx.getImageData(1, 1, 2, 2);
if (g.width !== 2 || g.height !== 2 || g.data[0] !== 0 || g.data[1] !== 255 || g.data[2] !== 0 || g.data[3] !== 255) ok = false;
// 2. createImageData(w, h) & createImageData(existing)
var full = ctx.createImageData(8, 8);
var cloned = ctx.createImageData(full);
if (cloned.width !== 8 || cloned.height !== 8 || cloned.data.length !== 256) ok = false;
for (var i = 0; i < 64; i++) {
  full.data[i * 4 + 0] = 200;
  full.data[i * 4 + 1] = 100;
  full.data[i * 4 + 2] = 50;
  full.data[i * 4 + 3] = 255;
}
ctx.putImageData(full, 0, 0);
var fullBack = ctx.getImageData(0, 0, 8, 8);
if (fullBack.data[0] !== 200 || fullBack.data[1] !== 100 || fullBack.data[2] !== 50 || fullBack.data[3] !== 255) ok = false;
// 3. Partial dirty rect + alpha premul/unpremul round-trip
var patch = ctx.createImageData(4, 4);
var pi = (1 * 4 + 2) * 4;
patch.data[pi + 0] = 20;
patch.data[pi + 1] = 80;
patch.data[pi + 2] = 240;
patch.data[pi + 3] = 200;
ctx.putImageData(patch, 2, 3, 2, 1, 1, 1);
// Dest pixel is (dx + dirtyX, dy + dirtyY) = (4, 4)
var partialBack = ctx.getImageData(4, 4, 1, 1);
if (Math.abs(partialBack.data[0] - 20) > 2 || Math.abs(partialBack.data[1] - 80) > 2 ||
    Math.abs(partialBack.data[2] - 240) > 2 || partialBack.data[3] !== 200) ok = false;
var corner = ctx.getImageData(0, 0, 1, 1);
if (corner.data[0] !== 200 || corner.data[1] !== 100 || corner.data[2] !== 50 || corner.data[3] !== 255) ok = false;
// 4. Reset to solid opaque for toDataURL + pixel assertion
var solid = ctx.createImageData(8, 8);
for (var k = 0; k < 64; k++) {
  solid.data[k * 4 + 0] = 12;
  solid.data[k * 4 + 1] = 34;
  solid.data[k * 4 + 2] = 210;
  solid.data[k * 4 + 3] = 255;
}
ctx.putImageData(solid, 0, 0);
var url = canvas.toDataURL('image/png');
if (typeof url !== 'string' || url.indexOf('data:image/png;base64,') !== 0 || url.length < 40) ok = false;
root.setAttribute('data-imagedata-check', ok ? 'ok' : 'fail');
"""
      Html = """<html><head><style>
body { margin: 0; background: white; }
#fixture-root { display: block; width: 32px; height: 32px; background: white; }
#fixture-canvas { display: block; width: 8px; height: 8px; }
</style></head><body><div id="fixture-root"><canvas id="fixture-canvas" width="8" height="8"></canvas></div></body></html>"""
      Queries =
        [ query "#fixture-root"
          |> withCount 1
          |> withAttr "data-imagedata-check" "ok" ]
      Pixels =
        [ pixel "putImageData solid pixel" 0 0 8 8 (Color.rgba 12uy 34uy 210uy 255uy) 5 64 ] }

let private fragmentTargetFixture =
    { Name = "fragment target queries and CSS agree on the first decoded ID"
      Url = "https://example.test/target#hello%20world"
      Html = """<!doctype html><style>div{width:11px}div:target{width:53px}</style>
<body><a name="hello world"></a><div id="hello world"><i></i></div><div id="hello world"></div></body>"""
      Width = 200
      Height = 120
      Mode = PageScript """
document.addEventListener('DOMContentLoaded', function () {
    const node = document.querySelector(':target');
    const first = document.querySelector('div');
    if (node !== first || document.querySelectorAll(':TARGET').length !== 1) throw Error('target identity');
    if (first.matches(':not(:target)') || first.firstChild.closest(':target') !== first) throw Error('matching');
    document.body.setAttribute('data-width', first.getBoundingClientRect().width);
});
"""
      PumpIterations = 3
      Queries = [ query "body" |> withAttr "data-width" "53" ]
      Pixels = [] }

let private requestSignalFixture =
    { Name = "Request signal follows abort through copies without aliasing the caller"
      Url = "https://example.test/request"
      Html = "<!doctype html><body></body>"
      Width = 200
      Height = 120
      Mode = PageScript """
const ctrl = new AbortController();
const request = new Request(document.URL, {get signal() { return ctrl.signal; }});
const cloned = request.clone(), copy = new Request(request), independent = new Request(request, {signal:null});
if (!(request.signal instanceof AbortSignal) || request.signal === ctrl.signal ||
    cloned.signal === request.signal || copy.signal === request.signal || request.signal.aborted) throw Error('identity');
let calls = 0;
cloned.signal.addEventListener('abort', () => { calls++; });
const reason = {};
ctrl.abort(reason);
if (calls !== 1 || cloned.signal.reason !== reason || !copy.signal.aborted || independent.signal.aborted ||
    request.signal.reason !== reason || request.clone().signal.reason !== reason) throw Error('propagation');
let rejected = false;
try { new Request(document.URL, {signal:{}}); } catch(e) { rejected = e instanceof TypeError; }
if (rejected && !new Request(document.URL).signal.aborted) document.body.setAttribute('data-signal', 'ok');
"""
      PumpIterations = 0
      Queries = [ query "body" |> withAttr "data-signal" "ok" ]
      Pixels = [] }

let private linkHrefFixture =
    { Name = "link href reflects against the current base while document.domain follows the origin"
      Url = "https://sub.example.test:8443/page"
      Html = """<!doctype html><head><base href="https://assets.example.test/images/">
<link rel="icon" type="image/svg+xml" href="icon.svg"></head><body></body>"""
      Width = 200
      Height = 120
      Mode = PageScript """
var icon = document.querySelector('link[rel="icon"]');
document.body.setAttribute('data-domain', document.domain);
document.body.setAttribute('data-icon', icon.href);
icon.href = '../dark.svg';
document.body.setAttribute('data-raw', icon.getAttribute('href'));
document.querySelector('base').setAttribute('href', 'https://cdn.example.test/a/b/');
document.body.setAttribute('data-resolved', icon.href);
icon.setAttribute('href', '');
document.body.setAttribute('data-empty', icon.href);
icon.removeAttribute('href');
document.body.setAttribute('data-missing', icon.href === '' ? 'yes' : 'no');
"""
      PumpIterations = 0
      Queries =
        [ query "body" |> withAttr "data-domain" "sub.example.test"
          |> withAttr "data-icon" "https://assets.example.test/images/icon.svg"
          |> withAttr "data-raw" "../dark.svg"
          |> withAttr "data-resolved" "https://cdn.example.test/a/dark.svg"
          |> withAttr "data-empty" "https://cdn.example.test/a/b/"
          |> withAttr "data-missing" "yes" ]
      Pixels = [] }

let private thinDomSurfaceFixture =
    { Name = "document API mutation, identity and traversal"
      Html = """<html><head><style>
#sbox { position: absolute; left: 0; top: 90px; width: 120px; height: 20px; }
</style></head><body><div id="host"></div></body></html>"""
      Url = "https://example.test/thin-dom-surface"
      Width = 200
      Height = 120
      Mode =
        PageScript(
            "var d = document.createElement('div');\n"
            + "d.setAttribute('id', 'made');\n"
            + "d.appendChild(document.createTextNode('hello'));\n"
            + "document.body.appendChild(d);\n"
            + "var f = document.getElementById('made');\n"
            + "f.setAttribute('data-same', f === d ? 'yes' : 'no');\n"
            + "var q = document.querySelector('#made');\n"
            + "q.setAttribute('data-q', q === d ? 'yes' : 'no');\n"
            + "var h = document.getElementById('host');\n"
            + "if (h) { h.setAttribute('data-found', 'yes'); }\n"
            + "d.textContent = 'replaced';\n"
            + "var readsOk = (d.textContent === 'replaced')\n"
            + "  && (d.getAttribute('id') === 'made')\n"
            + "  && (d.getAttribute('nope') === null)\n"
            + "  && (d.parentNode === document.body)\n"
            + "  && (d.childNodes.length === 1 && d.firstChild.nodeType === Node.TEXT_NODE)\n"
            + "  && (document.body.childNodes.length >= 2);\n"
            + "d.setAttribute('data-reads', readsOk ? 'yes' : 'no');\n"
            // Batch 2: fragments, scoped/multi queries, classList, id/className,
            // head/documentElement, innerHTML (incl. write->read coherence).
            + "var frag = document.createDocumentFragment();\n"
            + "var li1 = document.createElement('li'); li1.className = 'item';\n"
            + "var li2 = document.createElement('li'); li2.classList.add('item');\n"
            + "frag.appendChild(li1); frag.appendChild(li2);\n"
            + "var list = document.createElement('ul'); list.setAttribute('id', 'list');\n"
            + "list.appendChild(frag);\n"
            + "document.body.appendChild(list);\n"
            + "list.setAttribute('data-qsa', '' + document.querySelectorAll('.item').length);\n"
            + "list.setAttribute('data-tags', '' + list.getElementsByTagName('li').length);\n"
            + "list.setAttribute('data-qsid', list.querySelector('.item') === li1 ? 'y' : 'n');\n"
            + "list.setAttribute('data-cl1', li1.classList.contains('item') ? 'y' : 'n');\n"
            + "list.setAttribute('data-cl2', li2.classList.contains('nope') ? 'y' : 'n');\n"
            + "list.setAttribute('data-de', document.documentElement !== null ? 'y' : 'n');\n"
            + "list.setAttribute('data-head', document.head !== null ? 'y' : 'n');\n"
            + "var docLoc = document.location;\n"
            + "var locOk = docLoc === location && docLoc === window.location\n"
            + "  && typeof docLoc.hostname === 'string'\n"
            + "  && document.URL === location.href && document.documentURI === location.href\n"
            + "  && document.referrer === '';\n"
            + "var docNodeOk = document.nodeType === 9 && document.nodeName === '#document'\n"
            + "  && document.ownerDocument === null && document.parentNode === null && document.parentElement === null;\n"
            + "var docVisibilityOk = document.hidden === false && document.visibilityState === 'visible';\n"
            + "var locDiag = (docLoc === location ? 'L' : 'l') + (docLoc === window.location ? 'W' : 'w')\n"
            + "  + ':' + typeof docLoc + ':' + typeof location + ':' + typeof window.location\n"
            + "  + ':' + (docLoc ? typeof docLoc.hostname : 'none')\n"
            + "  + ':' + (document.URL === location.href ? 'U' : 'u')\n"
            + "  + ':' + (document.documentURI === location.href ? 'D' : 'd');\n"
            + "list.setAttribute('data-loc', locOk ? 'y' : locDiag);\n"
            + "list.setAttribute('data-docnode', docNodeOk ? 'y' : 'n');\n"
            + "list.setAttribute('data-vis', docVisibilityOk ? 'y' : 'n');\n"
            + "list.setAttribute('data-id0', li1.id === '' ? 'y' : 'n');\n"
            + "li1.id = 'x1';\n"
            + "list.setAttribute('data-id1', li1.id === 'x1' ? 'y' : 'n');\n"
            + "list.setAttribute('data-cn', li1.className === 'item' ? 'y' : 'n');\n"
            + "var matchOk = li1.matches('.item') && li1.matchesSelector('#x1') && li1.webkitMatchesSelector('li') && !li1.msMatchesSelector('.missing');\n"
            + "list.setAttribute('data-match', matchOk ? 'y' : 'n');\n"
            + "var srcProbe = document.createElement('script');\n"
            + "var srcOk = srcProbe.src === '';\n"
            + "srcProbe.src = '/thin-dom-fixture.js?x=1';\n"
            + "srcOk = srcOk && srcProbe.src === new URL('/thin-dom-fixture.js?x=1', document.URL).href && srcProbe.getAttribute('src') === '/thin-dom-fixture.js?x=1';\n"
            + "srcProbe.setAttribute('src', '');\n"
            + "srcOk = srcOk && srcProbe.src === new URL('', document.baseURI).href;\n"
            + "srcProbe.removeAttribute('src');\n"
            + "srcOk = srcOk && srcProbe.src === '';\n"
            + "list.setAttribute('data-src', srcOk ? 'y' : 'n');\n"
            + "var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');\n"
            + "var use = document.createElementNS('http://www.w3.org/2000/svg', 'use');\n"
            + "var xlink = 'http://www.w3.org/1999/xlink';\n"
            + "use.setAttributeNS(xlink, 'xlink:href', '#thin-shape');\n"
            + "var nsOk = svg.namespaceURI === 'http://www.w3.org/2000/svg'\n"
            + "  && svg.localName === 'svg' && svg.prefix === null\n"
            + "  && use.getAttribute('href') === null && use.getAttribute('xlink:href') === '#thin-shape'\n"
            + "  && use.getAttributeNS(xlink, 'href') === '#thin-shape'\n"
            + "  && use.hasAttributeNS(xlink, 'href')\n"
            + "  && use.setAttributeNS === Element.prototype.setAttributeNS;\n"
            + "use.setAttribute('href', '#plain-shape');\n"
            + "use.removeAttributeNS(xlink, 'href');\n"
            + "nsOk = nsOk && !use.hasAttributeNS(xlink, 'href')\n"
            + "  && use.getAttribute('xlink:href') === null && use.getAttribute('href') === '#plain-shape';\n"
            + "list.setAttribute('data-ns', nsOk ? 'y' : 'n');\n"
            + "var box = document.createElement('div'); box.setAttribute('id', 'box');\n"
            + "box.innerHTML = '<span class=\"inner\">hi</span><b>bold</b>';\n"
            + "document.body.appendChild(box);\n"
            + "box.setAttribute('data-ih', box.querySelectorAll('.inner').length === 1 && box.innerHTML.indexOf('bold') >= 0 ? 'yes' : 'no');\n"
            // Batch 3: style proxy (write->read coherence), node basics, removeChild.
            + "var sbox = document.createElement('div'); sbox.setAttribute('id', 'sbox');\n"
            + "sbox.style.backgroundColor = 'red';\n"
            + "sbox.style.setProperty('border-left-width', '3px');\n"
            + "var oldBorder = sbox.style.removeProperty('border-left-width');\n"
            + "document.body.appendChild(sbox);\n"
            + "var ok3 = sbox.style.backgroundColor === 'red'\n"
            + "  && oldBorder === '3px' && sbox.style.getPropertyValue('border-left-width') === ''\n"
            + "  && sbox.nodeType === 1 && sbox.tagName === 'DIV'\n"
            + "  && list.firstChild === li1 && list.lastChild === li2 && li1.nextSibling === li2\n"
            + "  && list.children.length === 2 && list.childElementCount === 2\n"
            + "  && list.firstElementChild === li1 && list.lastElementChild === li2\n"
            + "  && li1.nextElementSibling === li2 && li2.previousElementSibling === li1;\n"
            + "list.removeChild(li2);\n"
            + "ok3 = ok3 && list.childNodes.length === 1;\n"
            + "sbox.setAttribute('data-batch3', ok3 ? 'yes' : 'no');\n"
            // Batch 4: ctor globals — instanceof + prototype patching (what
            // ShadyDOM/web-animations polyfills do).
            + "var inst = (sbox instanceof HTMLElement) && (sbox instanceof Element)\n"
            + "  && (sbox instanceof Node) && (sbox instanceof EventTarget)\n"
            + "  && Element.prototype !== HTMLElement.prototype;\n"
            + "Element.prototype.__thinPatch = function () { return this.tagName; };\n"
            + "var patched = sbox.__thinPatch() === 'DIV';\n"
            + "var origAppend = Node.prototype.appendChild;\n"
            + "var sawPatch = 'no';\n"
            + "Node.prototype.appendChild = function (c) { sawPatch = 'yes'; return origAppend.call(this, c); };\n"
            + "sbox.appendChild(document.createTextNode('patched-append'));\n"
            + "Node.prototype.appendChild = origAppend;\n"
            + "sbox.setAttribute('data-proto', (inst && patched && sawPatch === 'yes') ? 'yes' : 'no');\n"
            // Shadow roots used by Polymer selector decorators to query stamped template refs.
            + "var shost = document.createElement('div'); shost.setAttribute('id', 'thin-shadow-host'); document.body.appendChild(shost);\n"
            + "var sroot = shost.attachShadow({mode: 'open'});\n"
            + "var schild = document.createElement('span'); schild.setAttribute('id', 'thin-shadow-child'); sroot.appendChild(schild);\n"
            + "var shInstDf = sroot instanceof DocumentFragment;\n"
            + "var shInstSr = sroot instanceof ShadowRoot;\n"
            + "var shInst = shInstDf && shInstSr;\n"
            + "var shHost = sroot.host === shost && sroot.mode === 'open' && shost.shadowRoot === sroot;\n"
            + "var shParentNode = schild.parentNode === sroot;\n"
            + "var shRootNode = schild.getRootNode() === sroot;\n"
            + "var shParent = shParentNode && shRootNode;\n"
            + "var shQuery = sroot.querySelector('#thin-shadow-child') === schild && shost.querySelector('#thin-shadow-child') === null;\n"
            + "sbox.setAttribute('data-shadow', (shInst && shHost && shParent && shQuery) ? 'yes' : 'no');\n")
      PumpIterations = 0
      Queries =
        [ query "body > #made" |> withCount 1 |> withTag "div" |> withText "replaced"
          |> withAttr "data-same" "yes" |> withAttr "data-q" "yes" |> withAttr "data-reads" "yes"
          query "#host" |> withCount 1 |> withAttr "data-found" "yes"
          query "#list" |> withCount 1
          |> withAttr "data-qsa" "2" |> withAttr "data-tags" "2"
          |> withAttr "data-qsid" "y" |> withAttr "data-cl1" "y" |> withAttr "data-cl2" "n"
          |> withAttr "data-de" "y" |> withAttr "data-head" "y"
          |> withAttr "data-id0" "y" |> withAttr "data-id1" "y" |> withAttr "data-cn" "y"
          |> withAttr "data-match" "y" |> withAttr "data-loc" "y" |> withAttr "data-src" "y"
          |> withAttr "data-ns" "y" |> withAttr "data-docnode" "y" |> withAttr "data-vis" "y"
          query "#list > li" |> withCount 1
          query "#box" |> withCount 1 |> withAttr "data-ih" "yes"
          query "#sbox" |> withCount 1 |> withText "patched-append"
          |> withAttr "data-batch3" "yes" |> withAttr "data-proto" "yes" |> withAttr "data-shadow" "yes" ]
      Pixels = [ pixel "inline background reaches paint" 0 90 120 20 (Color.rgba 255uy 0uy 0uy 255uy) 20 1300 ] }

let private domWrapperLifecycleFixture =
    { Name = "document wrapper preserves identity across minor GC"
      Html = "<html><body></body></html>"
      Url = "https://example.test/dom-fixture/wrapper-lifecycle"
      Width = 200
      Height = 120
      Mode =
        AfterMinorGc(
            """
var keeper = document.createElement('div');
keeper.id = 'keeper';
document.body.appendChild(keeper);
for (var i = 0; i < 30000; i++) document.createElement('span');
""",
            """
var found = document.getElementById('keeper');
found.setAttribute('data-same', found === keeper ? 'yes' : 'no');
'ok';
"""
        )
      PumpIterations = 0
      Queries = [ query "body > #keeper" |> withCount 1 |> withAttr "data-same" "yes" ]
      Pixels = [] }

let private domClickDelegationFixture =
    { Name = "native click dispatch and document delegation"
      Html = "<html><body></body></html>"
      Url = "https://example.test/thin-dom-events"
      Width = 200
      Height = 120
      Mode =
        PageScriptWithActions(
            "var btn = document.createElement('button');\n"
            + "btn.setAttribute('id', 'btn');\n"
            + "btn.style.cssText = 'position: absolute; left: 0; top: 0; width: 60px; height: 30px';\n"
            + "document.body.appendChild(btn);\n"
            + "btn.addEventListener('click', function (ev) {\n"
            + "  btn.setAttribute('data-clicked', ev && ev.type === 'click' ? 'yes' : 'typeless');\n"
            + "});\n"
            + "btn.setAttribute('data-winadd', typeof window.addEventListener === 'function' ? 'y' : 'n');\n"
            + "var direct = 'no';\n"
            + "btn.addEventListener('probe', function () { direct = 'yes'; });\n"
            + "try { btn.dispatchEvent(new Event('probe')); } catch (e) { btn.setAttribute('data-err', String(e)); }\n"
            + "btn.setAttribute('data-direct', direct);\n"
            // Event delegation (the YT pattern): a document-level listener must
            // see clicks on thin elements via the bubble path.
            + "document.addEventListener('click', function (ev) {\n"
            + "  btn.setAttribute('data-delegated', ev && ev.target === btn ? 'yes' : 'wrong-target');\n"
            + "});\n"
            + "btn.setAttribute('data-parent', btn.parentNode === document.body ? 'y' : 'n');\n"
            + "btn.setAttribute('data-evb', (new Event('x', { bubbles: true })).bubbles === true ? 'y' : 'n');\n"
            + "var bubbled = 'no';\n"
            + "document.addEventListener('probe2', function () { bubbled = 'yes'; });\n"
            + "var bodyBubbled = 'no';\n"
            + "document.body.addEventListener('probe2', function () { bodyBubbled = 'yes'; });\n"
            + "btn.dispatchEvent(new Event('probe2', { bubbles: true }));\n"
            + "btn.setAttribute('data-bubble', bubbled);\n"
            + "btn.setAttribute('data-bubble-body', bodyBubbled);\n",
            fun doc ->
                doc.Input(Browser.VmWire.PointerDown(5.0, 5.0)) |> ignore
                doc.Input(Browser.VmWire.PointerUp(5.0, 5.0)) |> ignore
                [])
      PumpIterations = 0
      Queries =
        [ query "#btn" |> withCount 1 |> withTag "button"
          |> withAttr "data-clicked" "yes" |> withAttr "data-delegated" "yes"
          |> withAttr "data-winadd" "y" |> withAttr "data-direct" "yes"
          |> withAttr "data-parent" "y" |> withAttr "data-evb" "y"
          |> withAttr "data-bubble" "yes" |> withAttr "data-bubble-body" "yes"
          query "#btn[data-err]" |> withCount 0 ]
      Pixels = [] }

let private domCustomElementsFixture =
    { Name = "custom elements upgrade existing wrappers"
      Html = "<html><body><x-thin-ce id='thin-ce'></x-thin-ce><x-thin-disabled-ce id='thin-disabled-ce' disable-upgrade data-watch='before'></x-thin-disabled-ce></body></html>"
      Url = "https://example.test/thin-dom-custom-elements"
      Width = 200
      Height = 120
      Mode =
        PageScript(
            "var before = document.getElementById('thin-ce');\n"
            + "class XThinCe extends HTMLElement {\n"
            + "  constructor() {\n"
            + "    super();\n"
            + "    this.constructed = true;\n"
            + "    this.sameWrapperAtConstruction = this === before;\n"
            + "  }\n"
            + "  connectedCallback() {\n"
            + "    this.setAttribute('data-ctor', this.constructed ? 'yes' : 'no');\n"
            + "    this.setAttribute('data-same', this.sameWrapperAtConstruction ? 'yes' : 'no');\n"
            + "    this.setAttribute('data-connected', String(this.isConnected));\n"
            + "  }\n"
            + "}\n"
            + "customElements.define('x-thin-ce', XThinCe);\n"
            + "var after = document.getElementById('thin-ce');\n"
            + "after.setAttribute('data-inst', after instanceof XThinCe ? 'yes' : 'no');\n"
            + "after.setAttribute('data-same-wrapper', after === before ? 'yes' : 'no');\n"
            + "var made = document.createElement('x-thin-ce');\n"
            + "made.id = 'made-ce';\n"
            + "made.setAttribute('data-made-inst', made instanceof XThinCe && made.constructed ? 'yes' : 'no');\n"
            + "document.body.appendChild(made);\n"
            + "var htmlHost = document.createElement('div');\n"
            + "htmlHost.id = 'html-host';\n"
            + "document.body.appendChild(htmlHost);\n"
            + "htmlHost.innerHTML = '<x-thin-ce id=\"html-ce\"></x-thin-ce>';\n"
            + "var htmlCe = document.getElementById('html-ce');\n"
            + "htmlCe.setAttribute('data-html-inst', htmlCe instanceof XThinCe ? 'yes' : 'no');\n"
            + "class XThinDisabledCe extends HTMLElement {\n"
            + "  constructor() {\n"
            + "    super();\n"
            + "    this.constructed = true;\n"
            + "    this.upgradeDisabled = false;\n"
            + "  }\n"
            + "  static get observedAttributes() { return ['disable-upgrade', 'data-watch']; }\n"
            + "  created() {\n"
            + "    this.hostElement = this;\n"
            + "    this.setAttribute('data-created', 'yes');\n"
            + "  }\n"
            + "  _takeAttributes() {\n"
            + "    this.setAttribute('data-take', String(this.hostElement.attributes.length));\n"
            + "  }\n"
            + "  connectedCallback() {\n"
            + "    if (this.upgradeDisabled) { this.suppressedConnection = true; return; }\n"
            + "    this._takeAttributes();\n"
            + "    this.setAttribute('data-disabled-ctor', this.constructed ? 'yes' : 'no');\n"
            + "    this.setAttribute('data-disabled-connected', 'yes');\n"
            + "  }\n"
            + "  attributeChangedCallback(name, oldValue, newValue) {\n"
            + "    if (name !== 'disable-upgrade') return;\n"
            + "    this.upgradeDisabled = newValue !== null;\n"
            + "    if (!this.upgradeDisabled && oldValue !== null) {\n"
            + "      this.created();\n"
            + "      if (this.isConnected) this.connectedCallback();\n"
            + "    }\n"
            + "  }\n"
            + "}\n"
            + "customElements.define('x-thin-disabled-ce', XThinDisabledCe);\n"
            + "var disabledCe = document.getElementById('thin-disabled-ce');\n"
            + "disabledCe.setAttribute('data-disabled-before', disabledCe.suppressedConnection && !disabledCe.hasAttribute('data-disabled-connected') && !disabledCe.hasAttribute('data-take') ? 'yes' : 'bad');\n"
            + "disabledCe.removeAttribute('disable-upgrade');\n"
            + "disabledCe.setAttribute('data-disabled-inst', disabledCe instanceof XThinDisabledCe ? 'yes' : 'no');\n")
      PumpIterations = 0
      Queries =
        [ query "#thin-ce" |> withCount 1 |> withTag "x-thin-ce"
          |> withAttr "data-inst" "yes" |> withAttr "data-ctor" "yes" |> withAttr "data-connected" "true"
          |> withAttr "data-same" "yes" |> withAttr "data-same-wrapper" "yes"
          query "#made-ce" |> withCount 1 |> withTag "x-thin-ce"
          |> withAttr "data-made-inst" "yes" |> withAttr "data-ctor" "yes" |> withAttr "data-connected" "true"
          query "#html-ce" |> withCount 1 |> withTag "x-thin-ce"
          |> withAttr "data-html-inst" "yes" |> withAttr "data-ctor" "yes" |> withAttr "data-connected" "true"
          query "#thin-disabled-ce[data-take]:not([disable-upgrade])" |> withCount 1 |> withTag "x-thin-disabled-ce"
          |> withAttr "data-disabled-inst" "yes" |> withAttr "data-disabled-ctor" "yes"
          |> withAttr "data-disabled-before" "yes" |> withAttr "data-created" "yes" |> withAttr "data-take" "4"
          |> withAttr "data-disabled-connected" "yes" ]
      Pixels = [] }

let private thinDomImageDataScript = """
var retainedImage = (function () {
    function check(ok, detail) { if (!ok) throw new Error(detail); }
    function rejects(f, name) {
        try { f(); } catch (e) { check(e.name === name, 'unexpected ' + e.name); return; }
        throw new Error('expected ' + name);
    }
    var buffer = new ArrayBuffer(20);
    var view = new Uint8ClampedArray(buffer, 4, 8);
    var image = new ImageData(view, 1);
    check(image instanceof ImageData && image.width === 1 && image.height === 2, 'inferred dimensions');
    check(image.data === view && image.data.buffer === buffer && image.data.byteOffset === 4, 'view identity');
    var explicit = new ImageData(view, 2, 1);
    explicit.data[7] = 187;
    check(image.data[7] === 187, 'shared pixels');
    var blank = new ImageData(2, 3);
    check(blank.data instanceof Uint8ClampedArray && blank.data.length === 24 && blank.data[23] === 0, 'blank pixels');
    image.width = 9; image.height = 7; image.data = blank.data;
    check(image.width === 1 && image.height === 2 && image.data === view, 'readonly attributes');
    rejects(function () { ImageData(view, 1); }, 'TypeError');
    rejects(function () { new ImageData(new Uint8Array(8), 1); }, 'TypeError');
    rejects(function () { new ImageData(new Uint8ClampedArray(3), 1); }, 'InvalidStateError');
    rejects(function () { new ImageData(view, 3); }, 'IndexSizeError');
    rejects(function () { new ImageData(view, 2, 2); }, 'IndexSizeError');
    rejects(function () { new ImageData(0, 1); }, 'IndexSizeError');
    return image;
})();
"""

let private thinDomImageDataLater = """
if (retainedImage.data[7] !== 187 || retainedImage.data.byteOffset !== 4)
    throw new Error('ImageData view did not survive minor GC');
document.body.setAttribute('data-pixels', 'retained');
'ok';
"""

let private thinDomImageDataFixture =
    { Name = "thin dom ImageData RGBA8"
      Html = "<html><body></body></html>"
      Url = "https://example.test/image-data"
      Width = 100
      Height = 100
      Mode = AfterMinorGc(thinDomImageDataScript, thinDomImageDataLater)
      PumpIterations = 0
      Queries = [ query "body" |> withAttr "data-pixels" "retained" ]
      Pixels = [] }

let private domCssStyleSheetScript = """
(function () {
    function check(ok, detail) { if (!ok) throw new Error(detail); }
    var sheet = new CSSStyleSheet();
    check(sheet instanceof CSSStyleSheet && sheet instanceof StyleSheet, 'instanceof');
    check(sheet.ownerNode === null && sheet.disabled === false, 'defaults');
    var dis = new CSSStyleSheet({ disabled: true });
    check(dis.disabled === true, 'disabled option');
    var idx = sheet.insertRule('div { color: red; }');
    check(idx === 0 && sheet.cssRules.length === 1, 'insertRule');
    sheet.deleteRule(0);
    check(sheet.cssRules.length === 0, 'deleteRule');
    sheet.replaceSync('@import "x.css"; p { margin: 0; } span { padding: 0; }');
    check(sheet.cssRules.length === 2, 'replaceSync skips @import and adds 2 rules');
    document.body.setAttribute('data-sync', 'ok');
    sheet.replace('a { color: blue; }').then(function (resolved) {
        check(resolved === sheet && sheet.cssRules.length === 1, 'replace resolves to sheet');
        document.body.setAttribute('data-replace', 'ok');
    });
})();
"""

let private domCssStyleSheetFixture =
    { Name = "constructable CSSStyleSheet"
      Html = "<html><body></body></html>"
      Url = "https://example.test/css-style-sheet"
      Width = 100
      Height = 100
      Mode = PageScript domCssStyleSheetScript
      PumpIterations = 3
      Queries =
        [ query "body"
          |> withAttr "data-sync" "ok"
          |> withAttr "data-replace" "ok" ]
      Pixels = [] }

let private adoptedSheetCascadeFixture =
    { Name = "adoptedStyleSheets document and shadow cascade"
      Html = """<!doctype html><style>body{margin:0}.box{width:11px;height:20px}</style>
<body><div class="box" id="light"></div><div id="host"></div><div id="other"></div></body>"""
      Url = "https://example.test/adopted-cascade"
      Width = 160
      Height = 100
      PumpIterations = 3
      Mode = PageScript """
(function () {
    function check(ok, detail) { if (!ok) throw new Error(detail); }
    function makeRoot(id, mode) {
        var root = document.getElementById(id).attachShadow({mode: mode});
        root.innerHTML = '<style>.box{width:17px;height:20px}</style><div class="box"></div>';
        return root;
    }
    var light = document.getElementById('light');
    var open = makeRoot('host', 'open'), closed = makeRoot('other', 'closed');
    var first = open.querySelector('.box'), second = closed.querySelector('.box');
    function widths(a, b, c, step) {
        var sizes = [light.getBoundingClientRect().width, first.getBoundingClientRect().width, second.getBoundingClientRect().width];
        check(sizes[0] === a && sizes[1] === b && sizes[2] === c, step + ': ' + sizes.join(','));
    }
    var shared = new CSSStyleSheet(), local = new CSSStyleSheet();
    shared.replaceSync('.box{width:31px}');
    local.replaceSync('.box{width:47px}');
    widths(11, 17, 17, 'initial');
    document.adoptedStyleSheets = [shared, local];
    widths(47, 17, 17, 'document order and scope');
    check(open.adoptedStyleSheets !== closed.adoptedStyleSheets, 'distinct root lists');
    open.adoptedStyleSheets = [local, shared, local];
    closed.adoptedStyleSheets.push(shared);
    widths(47, 47, 31, 'shadow order and duplicate');
    var late = document.createElement('style');
    late.textContent = '.box{width:23px}';
    document.head.appendChild(late);
    var lateShadow = document.createElement('style');
    lateShadow.textContent = '.box{width:17px}';
    open.appendChild(lateShadow);
    widths(47, 47, 31, 'adopted sheets follow later style elements');
    open.adoptedStyleSheets.pop();
    document.adoptedStyleSheets.reverse();
    widths(31, 31, 31, 'reordered');
    shared.replaceSync('.box{width:53px}');
    widths(53, 53, 53, 'replaceSync');
    shared.insertRule('.box{width:69px}', 1);
    widths(69, 69, 69, 'insertRule');
    shared.deleteRule(1);
    widths(53, 53, 53, 'deleteRule');
    shared.disabled = true;
    widths(47, 47, 17, 'disabled');
    open.adoptedStyleSheets.length = 0;
    shared.disabled = false;
    widths(53, 17, 53, 'removed adopter');
    var host = document.getElementById('other');
    host.remove();
    shared.replaceSync('.box{width:73px}');
    document.body.appendChild(host);
    widths(73, 17, 73, 'reattached');
    shared.replace('.box{width:89px;background:rgb(20,150,110)}').then(function (sheet) {
        check(sheet === shared, 'replace result');
        widths(89, 17, 89, 'replace');
        document.body.setAttribute('data-adopted', 'ok');
    });
})();
"""
      Queries = [ query "body" |> withAttr "data-adopted" "ok" ]
      Pixels =
        [ pixel "adopted document background" 0 0 88 20 (Color.rgba 20uy 150uy 110uy 255uy) 10 1400
          pixel "adopted shadow background" 0 40 88 20 (Color.rgba 20uy 150uy 110uy 255uy) 10 1400 ] }

let private adoptedSheetListFixture =
    { Name = "adoptedStyleSheets observable list and validation"
      Html = """<!doctype html><style id="ordinary">#target{width:10px}</style><body><div id="target"></div></body>"""
      Url = "https://example.test/adopted-list"
      Width = 160
      Height = 100
      PumpIterations = 3
      Mode = AfterMinorGc("""
var adoptionCheck = (function () {
    function check(ok, detail) { if (!ok) throw new Error(detail); }
    function rejects(fn, name) {
        try { fn(); } catch (e) { check(e.name === name, 'expected ' + name + ', got ' + e.name); return; }
        throw new Error('expected ' + name);
    }
    var list = document.adoptedStyleSheets, target = document.getElementById('target');
    var a = new CSSStyleSheet(), b = new CSSStyleSheet();
    a.replaceSync('#target{width:25px}');
    b.replaceSync('#target{width:45px}');
    function width(n, label) {
        var w = target.getBoundingClientRect().width;
        check(w === n, label + ': width ' + w);
    }
    check(Array.isArray(list) && list.length === 0, 'initial array');
    check(list.push(a, b) === 2 && list[1] === b, 'push');
    width(45, 'push');
    document.adoptedStyleSheets = list;
    check(list === document.adoptedStyleSheets && [...list][0] === a && list.length === 2, 'self assignment');
    document.adoptedStyleSheets = new Set([b, a]);
    check(list[0] === b && list[1] === a, 'iterable assignment');
    width(25, 'set');
    list.push(a);
    var removed = list.splice(0, 3, b);
    check(removed[1] === a && removed[2] === a && list.length === 1, 'splice');
    width(45, 'splice');
    list[0] = a;
    width(25, 'index');
    list.unshift(b);
    check(list.shift() === b && list.length === 1, 'shift');
    Object.defineProperty(list, '1', {value: b});
    width(45, 'defineProperty');
    check(!Reflect.set(list, '3', a) && !Reflect.set(list, 'length', 4), 'no holes');
    check(!Reflect.deleteProperty(list, '0') && !Reflect.defineProperty(list, '0', {writable:false}), 'dense descriptors');
    check(!Reflect.preventExtensions(list), 'always extensible');
    rejects(function () { list.length = -1; }, 'RangeError');
    rejects(function () { document.adoptedStyleSheets = [b, {}]; }, 'TypeError');
    rejects(function () { document.adoptedStyleSheets = {0:a, length:1}; }, 'TypeError');
    rejects(function () { list.push(null); }, 'TypeError');
    check(list[0] === a && list[1] === b && list.length === 2, 'failed conversion preserves list');
    check(delete list[1] && list.length === 1, 'delete last');
    width(25, 'delete last');
    var style = document.getElementById('ordinary'), inline = style.sheet;
    rejects(function () { list[0] = inline; }, 'NotAllowedError');
    rejects(function () { a.insertRule('@import "ignored.css";'); }, 'SyntaxError');
    rejects(function () { inline.replaceSync(''); }, 'NotAllowedError');
    inline.replace('').catch(function (e) { document.body.setAttribute('data-reject', e.name); });
    style.remove();
    rejects(function () { list.push(inline); }, 'NotAllowedError');
    var foreign = document.implementation.createDocument(null, '', null);
    rejects(function () { foreign.adoptedStyleSheets = [a]; }, 'NotAllowedError');
    var host = document.createElement('div'), root = host.attachShadow({mode: 'open'});
    root.adoptedStyleSheets = [a];
    var held = root.adoptedStyleSheets;
    foreign.adoptNode(host);
    check(held.length === 0 && held === root.adoptedStyleSheets, 'moving host resets list');
    rejects(function () { held.push(a); }, 'NotAllowedError');
    return function () {
        check(document.adoptedStyleSheets === list && list[0] === a, 'retained identity');
        a.replaceSync('#target{width:71px}');
        width(71, 'retained mutation');
        document.body.setAttribute('data-list', 'ok');
    };
})();
""", "adoptionCheck(); 'ok';")
      Queries = [ query "body" |> withAttr "data-list" "ok" |> withAttr "data-reject" "NotAllowedError" ]
      Pixels = [] }

let private webLocksApiFixture =
    { Name = "Web Locks API navigator.locks"
      Html = """<!doctype html><html><body><div id="out"></div></body></html>"""
      Url = "https://example.test/web-locks"
      Width = 160
      Height = 80
      PumpIterations = 30
      Mode =
        PageScript """
(async function () {
    function check(ok, detail) { if (!ok) throw new Error(detail); }
    async function expectReject(p, expectedName, label) {
        var rejected = false;
        try {
            await p;
        } catch (e) {
            rejected = true;
            check(e && e.name === expectedName, label + ': expected ' + expectedName + ', got ' + (e && e.name));
        }
        check(rejected, label + ': expected rejection with ' + expectedName);
    }

    // 1. Presence, SameObject, prototype / constructor surface
    check('locks' in navigator, 'locks in navigator');
    check(navigator.locks === navigator.locks, 'SameObject');
    check(typeof Lock === 'function' && typeof LockManager === 'function', 'constructors exist');
    check(navigator.locks instanceof LockManager, 'instanceof LockManager');
    check(Object.prototype.toString.call(navigator.locks) === '[object LockManager]', 'LockManager tag');
    check(LockManager.prototype.request.length === 2, 'request.length');
    check(LockManager.prototype.query.length === 0, 'query.length');

    var ctorErr = false;
    try { new Lock(); } catch (e) { ctorErr = e instanceof TypeError; }
    check(ctorErr, 'new Lock throws TypeError');
    ctorErr = false;
    try { new LockManager(); } catch (e) { ctorErr = e instanceof TypeError; }
    check(ctorErr, 'new LockManager throws TypeError');

    var getterErr = false;
    try { Object.getOwnPropertyDescriptor(Navigator.prototype, 'locks').get.call({}); } catch (e) { getterErr = e instanceof TypeError; }
    check(getterErr, 'Navigator.prototype.locks receiver check');

    await expectReject(navigator.locks.request.call({}, 'x', function () {}), 'TypeError', 'request receiver');
    await expectReject(navigator.locks.query.call({}), 'TypeError', 'query receiver');

    // 2. Async grant contract + Lock interface + return/throw propagation
    var syncRan = false;
    var pSync = navigator.locks.request('alpha', function (lock) {
        syncRan = true;
        check(lock instanceof Lock, 'lock instanceof Lock');
        check(Object.prototype.toString.call(lock) === '[object Lock]', 'Lock tag');
        check(lock.name === 'alpha' && lock.mode === 'exclusive', 'Lock name/mode');
        var lockGetterErr = false;
        try { Object.getOwnPropertyDescriptor(Lock.prototype, 'name').get.call({}); } catch (e) { lockGetterErr = e instanceof TypeError; }
        check(lockGetterErr, 'Lock.prototype.name receiver check');
        return 42;
    });
    check(!syncRan, 'callback must not run synchronously');
    check((await pSync) === 42 && syncRan, 'resolved value');

    await expectReject(navigator.locks.request('err-lock', function () {
        throw new RangeError('boom');
    }), 'RangeError', 'sync throw rejects');
    // Lock must have been released after sync throw
    check((await navigator.locks.request('err-lock', { ifAvailable: true }, function (l) { return l !== null; })) === true, 'released after throw');

    // 3. Exclusive serialization order
    var serialOrder = [];
    var release1;
    var pSerial1 = navigator.locks.request('serial', function () {
        serialOrder.push('1-in');
        return new Promise(function (resolve) {
            release1 = function () {
                serialOrder.push('1-out');
                resolve('first');
            };
        });
    });
    var pSerial2 = navigator.locks.request('serial', function () {
        serialOrder.push('2-in');
        serialOrder.push('2-out');
        return 'second';
    });
    await navigator.locks.query();
    check(serialOrder.join(',') === '1-in', 'serial2 waits while serial1 held');
    release1();
    check((await pSerial1) === 'first' && (await pSerial2) === 'second', 'serial results');
    check(serialOrder.join(',') === '1-in,1-out,2-in,2-out', 'serial FIFO order: ' + serialOrder.join(','));

    // 4. Shared concurrency vs exclusive barrier (and FIFO fairness)
    var sharedEvents = [];
    var relS1, relS2, relE1;
    var pS1 = navigator.locks.request('rw', { mode: 'shared' }, function (l) {
        check(l.mode === 'shared', 'shared mode');
        sharedEvents.push('s1-in');
        return new Promise(function (r) { relS1 = function () { sharedEvents.push('s1-out'); r(); }; });
    });
    var pS2 = navigator.locks.request('rw', { mode: 'shared' }, function () {
        sharedEvents.push('s2-in');
        return new Promise(function (r) { relS2 = function () { sharedEvents.push('s2-out'); r(); }; });
    });
    var pE1 = navigator.locks.request('rw', { mode: 'exclusive' }, function () {
        sharedEvents.push('e1-in');
        return new Promise(function (r) { relE1 = function () { sharedEvents.push('e1-out'); r(); }; });
    });
    var pS3 = navigator.locks.request('rw', { mode: 'shared' }, function () {
        sharedEvents.push('s3');
    });
    await navigator.locks.query();
    check(sharedEvents.join(',') === 's1-in,s2-in', 'shared runs concurrently, exclusive waits: ' + sharedEvents.join(','));
    relS1();
    await pS1;
    check(sharedEvents.indexOf('e1-in') === -1, 'exclusive waits for s2');
    relS2();
    await pS2;
    await navigator.locks.query();
    check(sharedEvents.indexOf('e1-in') >= 0 && sharedEvents.indexOf('s3') === -1, 's3 queued behind exclusive barrier');
    relE1();
    await Promise.all([pE1, pS3]);
    check(sharedEvents[sharedEvents.length - 1] === 's3', 's3 ran after e1');

    // 5. ifAvailable: true
    var relBusy;
    var pBusy = navigator.locks.request('avail', function () {
        return new Promise(function (r) { relBusy = r; });
    });
    var gotBusy = await navigator.locks.request('avail', { ifAvailable: true }, function (l) {
        return l === null ? 'unavailable' : 'got';
    });
    check(gotBusy === 'unavailable', 'ifAvailable receives null when held');
    relBusy();
    await pBusy;
    var gotFree = await navigator.locks.request('avail', { ifAvailable: true }, function (l) {
        return l !== null && l.name === 'avail' ? 'acquired' : 'bad';
    });
    check(gotFree === 'acquired', 'ifAvailable acquires when free');

    // 6. steal: true + broken holder does not release new owner
    var stealOrder = [];
    var relBroken;
    var pBroken = navigator.locks.request('steal-res', function () {
        stealOrder.push('holder-in');
        return new Promise(function (r) { relBroken = function () { stealOrder.push('holder-settle'); r('broken-ok'); }; });
    });
    var relQueued;
    var pQueued = navigator.locks.request('steal-res', function () {
        stealOrder.push('queued-in');
        return new Promise(function (r) { relQueued = function () { stealOrder.push('queued-out'); r('queued-ok'); }; });
    });
    var relStealer;
    var pStealer = navigator.locks.request('steal-res', { steal: true }, function () {
        stealOrder.push('stealer-in');
        return new Promise(function (r) { relStealer = function () { stealOrder.push('stealer-out'); r('stealer-ok'); }; });
    });
    await navigator.locks.query();
    check(stealOrder.join(',') === 'holder-in,stealer-in', 'stealer ran before queued: ' + stealOrder.join(','));
    relStealer();
    check((await pStealer) === 'stealer-ok', 'stealer result');
    await navigator.locks.query();
    check(stealOrder.indexOf('queued-in') >= 0, 'queued acquired after stealer released');
    // Now settle broken holder while queued STILL holds 'steal-res': must NOT release queued!
    relBroken();
    check((await pBroken) === 'broken-ok', 'broken holder still settles its own promise');
    var busyWhileQueued = await navigator.locks.request('steal-res', { ifAvailable: true }, function (l) { return l === null; });
    check(busyWhileQueued === true, 'broken holder settlement must not release queued owner');
    relQueued();
    check((await pQueued) === 'queued-ok', 'queued result');

    // 7. AbortSignal: pre-aborted, sync-aborted, pending-aborted (unblocking behind), post-grant abort ignored
    await expectReject(
        navigator.locks.request('ab1', { signal: AbortSignal.abort(new DOMException('pre', 'AbortError')) }, function () {
            check(false, 'pre-aborted callback must not run');
        }),
        'AbortError',
        'pre-aborted signal');

    var acSync = new AbortController();
    var pAcSync = navigator.locks.request('ab-sync', { signal: acSync.signal }, function () {
        check(false, 'sync-aborted callback must not run');
    });
    acSync.abort(new DOMException('early', 'AbortError'));
    await expectReject(pAcSync, 'AbortError', 'sync-aborted signal');

    var relAbHold;
    var pAbHold = navigator.locks.request('ab-queue', { mode: 'shared' }, function () {
        return new Promise(function (r) { relAbHold = r; });
    });
    var acPending = new AbortController();
    var pAbPending = navigator.locks.request('ab-queue', { mode: 'exclusive', signal: acPending.signal }, function () {
        check(false, 'pending-aborted callback must not run');
    });
    var ranBehindAborted = false;
    var pBehind = navigator.locks.request('ab-queue', { mode: 'shared' }, function () {
        ranBehindAborted = true;
        return 'unblocked';
    });
    await navigator.locks.query();
    check(!ranBehindAborted, 'shared behind exclusive waits before abort');
    acPending.abort(new DOMException('cancelled', 'AbortError'));
    await expectReject(pAbPending, 'AbortError', 'pending-aborted signal');
    check((await pBehind) === 'unblocked' && ranBehindAborted, 'aborting exclusive unblocks shared behind it');
    relAbHold();
    await pAbHold;

    var acGranted = new AbortController();
    var pGranted = navigator.locks.request('ab-granted', { signal: acGranted.signal }, async function () {
        acGranted.abort();
        return 'still-ok';
    });
    check((await pGranted) === 'still-ok', 'abort after grant does not reject');

    // 8. Validation rejections (NotSupportedError & TypeError)
    await expectReject(navigator.locks.request('-reserved', function () {}), 'NotSupportedError', 'reserved prefix');
    await expectReject(navigator.locks.request('v', { steal: true, ifAvailable: true }, function () {}), 'NotSupportedError', 'steal + ifAvailable');
    await expectReject(navigator.locks.request('v', { steal: true, mode: 'shared' }, function () {}), 'NotSupportedError', 'steal + shared');
    await expectReject(navigator.locks.request('v', { steal: true, signal: (new AbortController()).signal }, function () {}), 'NotSupportedError', 'steal + signal');
    await expectReject(navigator.locks.request('v', { ifAvailable: true, signal: (new AbortController()).signal }, function () {}), 'NotSupportedError', 'ifAvailable + signal');
    await expectReject(navigator.locks.request('v', { mode: 'invalid' }, function () {}), 'TypeError', 'invalid mode');
    await expectReject(navigator.locks.request('v', { signal: {} }, function () {}), 'TypeError', 'invalid signal');
    await expectReject(navigator.locks.request('v'), 'TypeError', 'too few arguments');
    await expectReject(navigator.locks.request('v', 123), 'TypeError', 'non-callable callback');
    await expectReject(navigator.locks.request(Symbol('sym'), function () {}), 'TypeError', 'Symbol name');

    // 9. query() snapshot of held & pending + Vimeo webLockApiRunner pattern
    var relQ1, relQ2;
    var pQ1 = navigator.locks.request('q-lock', function () {
        return new Promise(function (r) { relQ1 = r; });
    });
    var pQ2 = navigator.locks.request('q-lock', { mode: 'shared' }, function () {
        return new Promise(function (r) { relQ2 = r; });
    });
    var vimeoRan = false;
    navigator.locks.request('vimeo-forever', async function () {
        await Promise.resolve();
        vimeoRan = true;
        return new Promise(function () {});
    });
    var snap = await navigator.locks.query();
    check(vimeoRan === true, 'vimeo-style never-settling lock runs promptly');
    var qHeld = snap.held.filter(function (x) { return x.name === 'q-lock'; });
    var qPend = snap.pending.filter(function (x) { return x.name === 'q-lock'; });
    check(qHeld.length === 1 && qHeld[0].mode === 'exclusive', 'query held snapshot');
    check(qPend.length === 1 && qPend[0].mode === 'shared', 'query pending snapshot');
    relQ1();
    await pQ1;
    relQ2();
    await pQ2;

    document.getElementById('out').setAttribute('data-weblocks', 'ok');
})();
"""
      Queries = [ query "#out" |> withAttr "data-weblocks" "ok" ]
      Pixels = [] }

let private webLocksGcFixture =
    { Name = "Web Locks survive minor GC"
      Html = """<!doctype html><html><body><div id="gc-out"></div></body></html>"""
      Url = "https://example.test/web-locks-gc"
      Width = 160
      Height = 80
      PumpIterations = 10
      Mode =
        PageScriptWithActions(
            """
var gcRelease;
var gcAc = new AbortController();
var gcResult = [];
navigator.locks.request('gc-lock', function (lock) {
    gcResult.push('h:' + lock.name);
    return new Promise(function (r) { gcRelease = r; });
});
var pGcNext = navigator.locks.request('gc-lock', function (lock) {
    gcResult.push('n:' + lock.name);
    return 'next-ok';
});
var pGcAbort = navigator.locks.request('gc-lock', { signal: gcAc.signal }, function () {
    gcResult.push('bad');
}).catch(function (e) {
    gcResult.push('a:' + e.name);
    return 'aborted';
});
function finishLocksAfterGc() {
    gcAc.abort(new DOMException('gc-abort', 'AbortError'));
    gcRelease('held-ok');
    Promise.all([pGcNext, pGcAbort]).then(function () {
        if (gcResult.join(',') === 'h:gc-lock,a:AbortError,n:gc-lock') {
            document.getElementById('gc-out').setAttribute('data-gc-locks', 'ok');
        }
    });
}
""",
            fun doc ->
                doc.InWorld(fun () ->
                    Js.Compile.Compile.forceMinorGcForTesting () |> ignore
                    Js.Program.runPageScriptStringCompletion "finishLocksAfterGc()" |> ignore)
                for _ in 1 .. 15 do
                    doc.Pump()
                [])
      Queries = [ query "#gc-out" |> withAttr "data-gc-locks" "ok" ]
      Pixels = [] }

let private mutationObserverSubtreeAndFilteringFixture =
    { Name = "MutationObserver subtree filtering and disconnected nodes"
      Html = """<!doctype html><html><body><div id="mo-root"><div id="mo-branch"><span id="mo-leaf">init</span></div></div><div id="mo-out"></div></body></html>"""
      Url = "https://example.test/mo-subtree-filter"
      Width = 200
      Height = 100
      PumpIterations = 6
      Mode =
        PageScript
            """
(function () {
    function check(ok, msg) { if (!ok) throw new Error(msg); }
    var root = document.getElementById('mo-root');
    var branch = document.getElementById('mo-branch');
    var leaf = document.getElementById('mo-leaf');
    var textNode = leaf.firstChild;

    var keepLogs = [];
    var otherLogs = [];
    var childLogs = [];
    var charLogs = [];

    var keepObs = new MutationObserver(function (records) {
        for (var i = 0; i < records.length; i++) {
            var r = records[i];
            keepLogs.push(r.type + ':' + r.target.id + ':' + r.attributeName + ':' + String(r.oldValue));
        }
    });
    var otherObs = new MutationObserver(function (records) {
        for (var i = 0; i < records.length; i++) {
            var r = records[i];
            otherLogs.push(r.type + ':' + r.target.id + ':' + r.attributeName);
        }
    });
    var childObs = new MutationObserver(function (records) {
        for (var i = 0; i < records.length; i++) {
            var r = records[i];
            childLogs.push(r.type + ':' + r.target.id + ':+' + r.addedNodes.length + ':-' + r.removedNodes.length);
        }
    });
    var charObs = new MutationObserver(function (records) {
        for (var i = 0; i < records.length; i++) {
            var r = records[i];
            charLogs.push(r.type + ':' + String(r.oldValue));
        }
    });

    keepObs.observe(root, { subtree: true, attributes: true, attributeFilter: ['data-keep'], attributeOldValue: true });
    otherObs.observe(root, { subtree: true, attributes: true, attributeFilter: ['data-other'] });
    childObs.observe(root, { subtree: true, childList: true });
    charObs.observe(root, { subtree: true, characterData: true, characterDataOldValue: true });

    // Filtered out by attributeFilter and ignored by childList-only / characterData-only observers.
    leaf.setAttribute('data-ignored', 'nope');
    leaf.setAttribute('data-keep', 'v1');
    leaf.setAttribute('data-keep', 'v2');
    leaf.setAttribute('data-other', 'o1');

    // Disconnected node mutations must not trigger subtree observers until attached.
    var detached = document.createElement('em');
    detached.setAttribute('id', 'mo-detached');
    detached.setAttribute('data-keep', 'while-detached');
    branch.appendChild(detached);
    detached.setAttribute('data-keep', 'while-attached');
    branch.removeChild(detached);
    detached.setAttribute('data-keep', 'after-detach');

    textNode.data = 'updated';

    Promise.resolve().then(function () {
        check(
            keepLogs.join('|') === 'attributes:mo-leaf:data-keep:null|attributes:mo-leaf:data-keep:v1|attributes:mo-detached:data-keep:while-detached|attributes:mo-detached:data-keep:while-attached',
            'keepLogs mismatch: ' + keepLogs.join('|'));
        check(
            otherLogs.join('|') === 'attributes:mo-leaf:data-other',
            'otherLogs mismatch: ' + otherLogs.join('|'));
        check(
            childLogs.join('|') === 'childList:mo-branch:+1:-0|childList:mo-branch:+0:-1',
            'childLogs mismatch: ' + childLogs.join('|'));
        check(
            charLogs.join('|') === 'characterData:init',
            'charLogs mismatch: ' + charLogs.join('|'));

        // Disconnect keepObs and replace charObs options on the same target (clearing characterData bit).
        keepLogs.length = 0;
        childLogs.length = 0;
        charLogs.length = 0;
        keepObs.disconnect();
        charObs.observe(root, { subtree: true, childList: true });

        leaf.setAttribute('data-keep', 'v3');
        textNode.data = 'updated-again';
        var tail = document.createElement('b');
        branch.appendChild(tail);

        return Promise.resolve().then(function () {
            check(keepLogs.length === 0, 'disconnected observer received records');
            check(childLogs.join('|') === 'childList:mo-branch:+1:-0', 'childObs after disconnect mismatch: ' + childLogs.join('|'));
            check(charLogs.join('|') === 'childList:null', 'charObs replaced options mismatch: ' + charLogs.join('|'));
            document.getElementById('mo-out').setAttribute('data-mo', 'ok');
        });
    });
})();
"""
      Queries = [ query "#mo-out" |> withAttr "data-mo" "ok" ]
      Pixels = [] }

let private intersectionObserverLifecycleFixture =
    { Name = "IntersectionObserver target count and frame delivery"
      Html = """<!doctype html><html><body style="margin:0"><div id="io-a" style="width:40px;height:40px;background:rgb(10,120,40)"></div><div id="io-b" style="width:40px;height:40px;background:rgb(20,80,160)"></div><div id="io-out"></div></body></html>"""
      Url = "https://example.test/io-lifecycle"
      Width = 200
      Height = 120
      PumpIterations = 3
      Mode =
        PageScriptWithActions(
            """
var ioA = document.getElementById('io-a');
var ioB = document.getElementById('io-b');
var ioDeliveries = [];
var ioObserver = new IntersectionObserver(function (entries) {
    for (var i = 0; i < entries.length; i++) {
        ioDeliveries.push(entries[i].target.id + ':' + String(entries[i].isIntersecting));
    }
});
var ioEmptyObserver = new IntersectionObserver(function (entries) {
    ioDeliveries.push('empty:' + entries.length);
});
window.__ioPhase = function (step) {
    if (step === 'check0') {
        if (ioDeliveries.length !== 0) return 'expected 0 deliveries before observe, got ' + ioDeliveries.length;
        ioObserver.observe(ioA);
        return 'ok';
    }
    if (step === 'check1') {
        if (ioDeliveries.join(',') !== 'io-a:true') return 'expected initial io-a:true, got ' + ioDeliveries.join(',');
        // Duplicate observe + unobserving non-observed target + unobserving ioA.
        ioObserver.observe(ioA);
        ioObserver.unobserve(ioB);
        ioObserver.unobserve(ioA);
        ioB.style.height = '60px';
        return 'ok';
    }
    if (step === 'check2') {
        if (ioDeliveries.length !== 1) return 'expected no delivery after unobserve, got ' + ioDeliveries.join(',');
        ioObserver.observe(ioA);
        ioObserver.observe(ioB);
        ioObserver.disconnect();
        return 'ok';
    }
    if (step === 'check3') {
        if (ioDeliveries.length !== 1) return 'expected no delivery after disconnect, got ' + ioDeliveries.join(',');
        ioObserver.observe(ioA);
        return 'ok';
    }
    if (step === 'check4') {
        if (ioDeliveries.join(',') !== 'io-a:true,io-a:true') return 'expected re-observe delivery, got ' + ioDeliveries.join(',');
        document.getElementById('io-out').setAttribute('data-io', 'ok');
        return 'ok';
    }
    return 'unknown step';
};
""",
            fun doc ->
                let runStep (step: string) =
                    let res =
                        doc.InWorld(fun () ->
                            Js.Program.runPageScriptStringCompletion (sprintf "window.__ioPhase('%s')" step))
                    match res with
                    | Some "ok" -> []
                    | Some err -> [ sprintf "%s: %s" step err ]
                    | None -> [ sprintf "%s: script returned nothing" step ]
                let pumpFrames () =
                    for _ in 1 .. 4 do
                        doc.Tick(200.0, 120.0, 1.0, 0.0, 0.0) |> ignore
                        doc.Pump()
                        System.Threading.Thread.Sleep(2)
                let f0 = runStep "check0"
                pumpFrames ()
                let f1 = runStep "check1"
                pumpFrames ()
                let f2 = runStep "check2"
                pumpFrames ()
                let f3 = runStep "check3"
                pumpFrames ()
                let f4 = runStep "check4"
                f0 @ f1 @ f2 @ f3 @ f4)
      Queries = [ query "#io-out" |> withAttr "data-io" "ok" ]
      Pixels = [] }

let private customElementAttributeOldValueFixture =
    { Name = "Custom element attributeChangedCallback oldValue accuracy"
      Html = """<!doctype html><html><body><div id="plain-el"></div><div id="ce-old-out"></div></body></html>"""
      Url = "https://example.test/ce-old-value"
      Width = 200
      Height = 100
      PumpIterations = 0
      Mode =
        PageScript
            """
(function () {
    function check(ok, msg) { if (!ok) throw new Error(msg); }
    var plain = document.getElementById('plain-el');
    plain.setAttribute('data-fast', 'one');
    plain.setAttribute('data-fast', 'two');
    plain.removeAttribute('data-fast');
    check(plain.getAttribute('data-fast') === null, 'plain element attribute removal');

    var log = [];
    class OldValueEl extends HTMLElement {
        static get observedAttributes() { return ['data-a', 'data-b']; }
        attributeChangedCallback(name, oldValue, newValue) {
            log.push(name + ':' + String(oldValue) + ':' + String(newValue));
        }
    }
    customElements.define('x-old-value', OldValueEl);

    var el = document.createElement('x-old-value');
    el.setAttribute('data-a', 'first');
    el.setAttribute('data-a', 'second');
    el.setAttribute('data-unobserved', 'ignored');
    el.removeAttribute('data-a');
    el.removeAttribute('data-a');
    el.setAttribute('data-b', '');
    el.removeAttribute('data-b');

    check(
        log.join('|') === 'data-a:null:first|data-a:first:second|data-a:second:null|data-b:null:|data-b::null',
        'oldValue log mismatch: ' + log.join('|'));

    var subLog = [];
    class SubOldValueEl extends OldValueEl {
        attributeChangedCallback(name, oldValue, newValue) {
            subLog.push('sub:' + name + ':' + String(oldValue) + ':' + String(newValue));
        }
    }
    customElements.define('x-sub-old-value', SubOldValueEl);
    var sub = document.createElement('x-sub-old-value');
    sub.setAttribute('data-a', 'alpha');
    sub.removeAttribute('data-a');
    check(
        subLog.join('|') === 'sub:data-a:null:alpha|sub:data-a:alpha:null',
        'subclass oldValue log mismatch: ' + subLog.join('|'));

    document.getElementById('ce-old-out').setAttribute('data-ce-old', 'ok');
})();
"""
      Queries = [ query "#ce-old-out" |> withAttr "data-ce-old" "ok" ]
      Pixels = [] }

let private shadowRootTraversalFixture =
    { Name = "ShadowRoot parentNode and childNodes traversal"
      Html = """<!doctype html><html><body><div id="sr-wrap"><div id="sr-host"></div><div id="sr-closed-host"></div></div><div id="sr-out"></div></body></html>"""
      Url = "https://example.test/shadow-traversal"
      Width = 200
      Height = 100
      PumpIterations = 0
      Mode =
        PageScript
            """
(function () {
    function check(ok, msg) { if (!ok) throw new Error(msg); }
    var wrap = document.getElementById('sr-wrap');
    var host = document.getElementById('sr-host');
    var closedHost = document.getElementById('sr-closed-host');

    check(wrap.parentNode === document.body, 'regular element parentNode');
    check(host.parentNode === wrap, 'host parentNode');

    var sr = host.attachShadow({ mode: 'open' });
    check(sr.parentNode === null, 'open ShadowRoot parentNode must be null');

    var first = document.createElement('div');
    var nested = document.createElement('span');
    var text = document.createTextNode('leaf');
    nested.appendChild(text);
    first.appendChild(nested);
    var second = document.createElement('p');
    sr.appendChild(first);
    sr.appendChild(second);

    check(sr.childNodes.length === 2, 'ShadowRoot childNodes length');
    check(sr.childNodes[0] === first && sr.childNodes[1] === second, 'ShadowRoot childNodes entries');
    check(first.parentNode === sr, 'first child parentNode is ShadowRoot');
    check(nested.parentNode === first, 'nested parentNode is first');
    check(text.parentNode === nested, 'text parentNode is nested');
    check(text.parentNode.parentNode.parentNode === sr, 'multi-hop parentNode reaches ShadowRoot');
    check(text.parentNode.parentNode.parentNode.parentNode === null, 'traversal stops at ShadowRoot');

    sr.removeChild(second);
    check(sr.childNodes.length === 1 && sr.childNodes[0] === first, 'ShadowRoot childNodes after removeChild');

    var closedSr = closedHost.attachShadow({ mode: 'closed' });
    var closedChild = document.createElement('span');
    closedSr.appendChild(closedChild);
    check(closedSr.parentNode === null, 'closed ShadowRoot parentNode must be null');
    check(closedSr.childNodes.length === 1 && closedSr.childNodes[0] === closedChild, 'closed ShadowRoot childNodes');
    check(closedChild.parentNode === closedSr && closedChild.parentNode.parentNode === null, 'closed ShadowRoot traversal');

    document.getElementById('sr-out').setAttribute('data-sr', 'ok');
})();
"""
      Queries = [ query "#sr-out" |> withAttr "data-sr" "ok" ]
      Pixels = [] }

let private fixtures =
    [ fullBrowserAsyncMutationFixture
      modernQuoteDomMutationFixture
      hostDomMutationAndQueryFixture
      modernQuoteDomSurfaceFixture
      domHostEventsFixture
      modernQuoteDomComputedStyleFixture
      modernQuoteDomCanvasFixture
      modernQuoteDomImageDataFixture
      fragmentTargetFixture
      requestSignalFixture
      linkHrefFixture
      thinDomSurfaceFixture
      thinDomImageDataFixture
      domCssStyleSheetFixture
      adoptedSheetCascadeFixture
      adoptedSheetListFixture
      domWrapperLifecycleFixture
      domClickDelegationFixture
      domCustomElementsFixture
      webLocksApiFixture
      webLocksGcFixture
      mutationObserverSubtreeAndFilteringFixture
      intersectionObserverLifecycleFixture
      customElementAttributeOldValueFixture
      shadowRootTraversalFixture ]

let runAll () =
    results <- []
    printfn ""
    printfn "=========================================="
    printfn " DOM Fixture Tests"
    printfn "=========================================="
    printfn ""

    // DOM_FIXTURE_FILTER=<substring> narrows the run to matching fixtures (debug loop).
    let filter =
        match System.Environment.GetEnvironmentVariable("DOM_FIXTURE_FILTER") with
        | null | "" -> None
        | f -> Some f
    let selected (name: string) =
        match filter with
        | None -> true
        | Some f -> name.Contains(f, System.StringComparison.OrdinalIgnoreCase)

    for fixture in fixtures do
        if selected fixture.Name then
            test fixture.Name (fun () -> runFixture fixture)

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

    // A filter that matches nothing must not read as a green suite.
    failed = 0 && total > 0

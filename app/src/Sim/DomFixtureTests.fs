/// Table-driven DOM fixtures that combine script execution, DOM queries, and
/// post-mutation pixel checks.
module App.Sim.DomFixtureTests

open Rbt.Renderer
open App.Sim.ImageCompare

module DomRing = Browser.DomCommandRing

type FixtureMode =
    | FullBrowser
    | ModernQuoteDomCore of script: string
    | ModernQuoteDomCoreWithHostActions of script: string * action: (App.BrowserDomBridge.PageJsBridge -> Browser.MutableDom.DomNode -> unit)
    | HostDomActions of action: (Browser.MutableDom.NodeFactory -> Browser.MutableDom.DomNode -> unit)
    | ThinDomProbe of script: string * action: (Browser.MutableDom.DomNode -> unit)
    | ThinDomSurface of script: string * action: (App.BrowserDomBridge.PageJsBridge -> Browser.MutableDom.DomNode -> unit)
    /// A page script, then a minor collection and a second page script: both engines run it.
    | ThinDomSurfaceThenScript of script: string * later: string

type DomQueryExpectation = {
    Name: string
    Selector: string
    Count: int option
    Text: string option
    Attributes: (string * string) list
    TagName: string option
}

type PixelExpectation = {
    Name: string
    X: int
    Y: int
    Width: int
    Height: int
    Color: Color
    Tolerance: int
    MinCount: int
}

type ReportExpectation = {
    Name: string
    Id: int
}

type DomFixture = {
    Name: string
    Html: string
    Url: string
    Width: int
    Height: int
    Mode: FixtureMode
    PumpIterations: int
    Queries: DomQueryExpectation list
    Pixels: PixelExpectation list
    Reports: ReportExpectation list
}

type private FixtureArtifacts = {
    Root: Browser.MutableDom.DomNode
    Framebuffer: Framebuffer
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

let private report name id = { Name = name; Id = id }

let private textOf (node: Browser.MutableDom.DomNode) =
    Browser.MutableDomService.getTextContent node

let private tagAndAttrs (node: Browser.MutableDom.DomNode) =
    match node.kind with
    | Browser.MutableDom.ElementNode(tag, attrs, _, _) -> Some(tag, attrs)
    | _ -> None

let private renderMutableRoot html width height (root: Browser.MutableDom.DomNode) =
    let parsed = Browser.DomService.parseHtml html
    let styleCss = Browser.ResourceDomService.extractStyleText parsed |> String.concat "\n"
    let stylesheet = Browser.StyleService.parseStylesheet (Browser.UserAgentCss.css + "\n" + styleCss)
    let ctx = Browser.StyleService.defaultsContext
    let stats = Browser.LayoutService.createStats()
    let layoutBox, _ =
        Browser.LayoutService.layoutRoot root (float width) (float height) stylesheet ctx Map.empty stats
    let ops =
        Browser.RenderService.setCanvasFramebuffers (Some (App.BrowserDomBridge.getCanvasFramebuffers()))
        try
            Browser.RenderService.paint layoutBox
        finally
            Browser.RenderService.setCanvasFramebuffers None
    let cmds = Browser.RenderService.translate ops
    let window = App.Sim.SimWindow.SimWindow(width, height)
    window.RenderSingle(fun _ _ -> [ Clear Color.white ] @ cmds)

let private pumpBrowserAsync (state: App.BrowserApp.BrowserState) iterations =
    let tab = App.BrowserApp.TestHelpers.getActiveTab state
    for _ in 1 .. iterations do
        if App.BrowserDomBridge.sweepAsyncToRing() then
            tab.ContentDirty <- true
        App.BrowserDomBridge.runTick()
        App.BrowserDomBridge.runMicrotaskCheckpointIfSafe 1000
        match tab.PageJsBridge with
        | Some bridge -> Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
        | None -> ()
        System.Threading.Thread.Sleep(1)

let private runFullBrowserFixture fixture =
    App.BrowserDomBridge.resetTestReports()
    let chromeH = int App.Chrome.chromeHeight
    let state =
        App.BrowserApp.TestHelpers.createTestBrowserWithUrl
            fixture.Width
            (fixture.Height + chromeH)
            fixture.Url
            fixture.Html
    if fixture.PumpIterations > 0 then
        pumpBrowserAsync state fixture.PumpIterations
    let fb = App.BrowserApp.TestHelpers.renderContentToFb state
    let root =
        App.BrowserApp.TestHelpers.getActiveTab state
        |> fun tab -> tab.DomRoot |> Option.defaultWith (fun () -> failwith "fixture did not produce a DOM root")
    { Root = root; Framebuffer = fb }

let private runModernQuoteDomFixture fixture script hostAction =
    let parsed = Browser.DomService.parseHtml fixture.Html
    let factory = Browser.MutableDomService.createFactory()
    let root = Browser.MutableDomService.fromDomNode factory parsed
    let styleCss = Browser.ResourceDomService.extractStyleText parsed |> String.concat "\n"
    let stylesheet = Browser.StyleService.parseStylesheet (Browser.UserAgentCss.css + "\n" + styleCss)
    App.BrowserDomBridge.setStyleContext stylesheet (Some root)
    let bridge = App.BrowserDomBridge.installModernDomCoreForTest root

    Js.Program.runPageScriptForEffects script
    // DOM mutations are batched in the command ring; the browser applies them
    // at script completion (and before layout). This harness runs the script
    // directly, so it has to do the same before anything reads the tree.
    Browser.DomCommandRing.flushIfPending ()
    match hostAction with
    | Some action ->
        action bridge root
        Browser.DomCommandRing.flushIfPending ()
    | None -> ()

    let fb = renderMutableRoot fixture.Html fixture.Width fixture.Height root
    { Root = root; Framebuffer = fb }

let private runThinDomFixture fixture script (action: App.BrowserDomBridge.PageJsBridge -> Browser.MutableDom.DomNode -> unit) installThin =
    let parsed = Browser.DomService.parseHtml fixture.Html
    let factory = Browser.MutableDomService.createFactory()
    let root = Browser.MutableDomService.fromDomNode factory parsed
    let styleCss = Browser.ResourceDomService.extractStyleText parsed |> String.concat "\n"
    let stylesheet = Browser.StyleService.parseStylesheet (Browser.UserAgentCss.css + "\n" + styleCss)
    App.BrowserDomBridge.setStyleContext stylesheet (Some root)
    let bridge = App.BrowserDomBridge.installModernDomCoreForTest root
    installThin root factory

    Js.Program.runPageScriptForEffects script
    action bridge root

    let fb = renderMutableRoot fixture.Html fixture.Width fixture.Height root
    { Root = root; Framebuffer = fb }

let private runHostDomFixture fixture action =
    let parsed = Browser.DomService.parseHtml fixture.Html
    let factory = Browser.MutableDomService.createFactory()
    let root = Browser.MutableDomService.fromDomNode factory parsed
    action factory root
    let fb = renderMutableRoot fixture.Html fixture.Width fixture.Height root
    { Root = root; Framebuffer = fb }

let private runFixtureActions fixture =
    match fixture.Mode with
    | FullBrowser -> runFullBrowserFixture fixture
    | ModernQuoteDomCore script -> runModernQuoteDomFixture fixture script None
    | ModernQuoteDomCoreWithHostActions(script, action) -> runModernQuoteDomFixture fixture script (Some action)
    | HostDomActions action -> runHostDomFixture fixture action
    | ThinDomProbe(script, action) -> runThinDomFixture fixture script (fun _bridge root -> action root) App.BrowserDomBridge.installThinDomProbe
    | ThinDomSurface(script, action) -> runThinDomFixture fixture script action App.BrowserDomBridge.installThinDomSurface
    | ThinDomSurfaceThenScript(script, later) ->
        let action _ _ =
            Js.Compile.Compile.forceMinorGcForTesting () |> ignore
            Js.Program.runPageScriptForEffects later |> ignore
            Browser.DomCommandRing.flush () |> ignore
        runThinDomFixture fixture script action App.BrowserDomBridge.installThinDomSurface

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

let private checkReports expectations =
    expectations
    |> List.choose (fun expected ->
        match App.BrowserDomBridge.tryGetTestReport expected.Id with
        | Some report when report.Passed -> None
        | Some report -> Some(sprintf "%s report failed: %s" expected.Name report.Text)
        | None -> Some(sprintf "%s missing report %d" expected.Name expected.Id))

let private runFixture fixture =
    let artifacts = runFixtureActions fixture
    let failures =
        checkReports fixture.Reports
        @ checkQueries artifacts.Root fixture.Queries
        @ checkPixels artifacts.Framebuffer fixture.Pixels
    if failures.IsEmpty then
        true, "ok"
    else
        false, String.concat "; " failures

/// `--engine=vm`: a fixture's page is a VM document in this process. Its script (the modes
/// that run one against a managed tree) runs as the page's last parser script; reports,
/// queries and pixels are checked as on the ring, the queries by a probe script in the page's
/// world. A host action works on the ring's managed tree or handle table, which a VM page
/// does not have: such a fixture runs without it and says so. A fixture with no page script
/// (HostDomActions) involves no page engine and runs as on the ring.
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

let private runFixtureOnVm fixture =
    let script, hostAction =
        match fixture.Mode with
        | FullBrowser -> None, false
        | ModernQuoteDomCore script -> Some script, false
        | ModernQuoteDomCoreWithHostActions(script, _) -> Some script, true
        | ThinDomProbe(script, _) -> Some script, true
        | ThinDomSurface(script, _) -> Some script, true
        | ThinDomSurfaceThenScript(script, _) -> Some script, false
        | HostDomActions _ -> None, false
    match fixture.Mode with
    | HostDomActions _ -> runFixture fixture
    | _ ->
    App.BrowserDomBridge.resetTestReports()
    App.BrowserDomBridge.vmTestReportRuntime <- true
    let html =
        match script with
        | None -> fixture.Html
        | Some code ->
            // The script text as one classic script; "</script" inside it is escaped.
            let tag = "<script>" + code.Replace("</script", "<\\/script") + "</script>"
            let at = fixture.Html.LastIndexOf("</body>", System.StringComparison.OrdinalIgnoreCase)
            if at >= 0 then fixture.Html.Insert(at, tag) else fixture.Html + tag
    let w, h = float fixture.Width, float fixture.Height
    match App.EngineVm.tryOpenDocumentWithViewport(fixture.Url, html, w, h, 1.0) with
    | Error why -> false, sprintf "VM document refused: %s" why
    | Ok doc ->
        try
            let mutable turns = 0
            while doc.HasScriptContinuation && turns < 2000 do
                doc.Pump()
                turns <- turns + 1
                System.Threading.Thread.Sleep(1)
            for _ in 1 .. max 1 fixture.PumpIterations do
                doc.Tick(w, h, 1.0, 0.0, 0.0) |> ignore
                doc.Pump()
                System.Threading.Thread.Sleep(1)
            match fixture.Mode with
            | ThinDomSurfaceThenScript(_, later) ->
                doc.InWorld(fun () ->
                    Js.Compile.Compile.forceMinorGcForTesting () |> ignore
                    Js.Program.runPageScriptForEffects later |> ignore)
                doc.Pump()
            | _ -> ()
            let frame = doc.Tick(w, h, 1.0, 0.0, 0.0)
            let background: Color = { R = frame.Background.R; G = frame.Background.G; B = frame.Background.B; A = frame.Background.A }
            let window = App.Sim.SimWindow.SimWindow(fixture.Width, fixture.Height)
            let fb = window.RenderSingle(fun _ _ -> [ Clear background ] @ Browser.RenderService.translate frame.Ops)
            let failures =
                checkReports fixture.Reports
                @ (fixture.Queries |> List.collect (queryOnVm doc))
                @ checkPixels fb fixture.Pixels
            if not failures.IsEmpty then false, String.concat "; " failures
            elif hostAction then true, "ok (its host action works on the ring's managed tree: not run on the VM)"
            else true, "ok"
        finally
            doc.Dispose()

let private fullBrowserAsyncMutationFixture =
    { Name = "full browser async mutation queries and pixels"
      Url = "https://example.test/dom-fixture/full"
      Width = 220
      Height = 120
      Mode = FullBrowser
      PumpIterations = 80
      Html = """<html><head><style>
body { margin: 0; background: white; }
#fixture-root { width: 180px; height: 80px; background: #eeeeee; }
.fixture-child { width: 90px; height: 44px; background: rgb(51, 102, 255); color: white; font-size: 12px; }
</style></head><body><div id="fixture-root"></div><script>
(function() {
setTimeout(function() {
  try {
    var root = document.getElementById('fixture-root');
    var child = document.createElement('div');
    child.setAttribute('id', 'fixture-child');
    child.setAttribute('class', 'fixture-child');
    child.setAttribute('data-fixture', 'full');
    child.appendChild(document.createTextNode('full fixture'));
    root.appendChild(child);
  } catch (e) {
  }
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
        [ pixel "full fixture blue child" 0 0 90 44 (Color.rgba 51uy 102uy 255uy 255uy) 35 1200 ]
      Reports = [] }

let private modernQuoteDomMutationFixture =
    { Name = "modern quotelang dom mutation queries and pixels"
      Url = "https://example.test/dom-fixture/modern"
      Width = 220
      Height = 120
      PumpIterations = 0
      Mode =
        ModernQuoteDomCore """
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
        [ pixel "modern fixture green child" 0 0 92 46 (Color.rgba 0uy 128uy 0uy 255uy) 35 1300 ]
      Reports = [] }

let private fullBrowserDomSurfaceFixture =
    { Name = "full browser dom mutation and query surface"
      Url = "https://example.test/dom-fixture/full-surface"
      Width = 260
      Height = 180
      Mode = FullBrowser
      PumpIterations = 80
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
<script>
(function() {
setTimeout(function() {
  var failures = [];
  function ok(value, label) { if (!value) failures.push(label); }
  function check(label, fn) {
    try {
      if (!fn()) failures.push(label);
    } catch (e) {
      failures.push(label + ':' + (e && e.name) + ':' + (e && e.message));
    }
  }
  try {
    var root = document.getElementById('fixture-root');
    var seedA = document.getElementById('seed-a');
    var nested = document.getElementById('nested');

    check('document roots', function() { return !!document.body && !!document.documentElement; });
    check('getElementById', function() { return document.getElementById('fixture-root') === root; });
    check('document.querySelector', function() { return document.querySelector('#seed-a') === seedA; });
    check('document.querySelectorAll class', function() { return document.querySelectorAll('.seed').length === 2; });
    check('document.getElementsByClassName', function() { return document.getElementsByClassName('seed').length === 2; });
    check('document.getElementsByTagName', function() { return document.getElementsByTagName('p').length === 2; });
    check('element.querySelector', function() { return root.querySelector('.nested') === nested; });
    check('element.querySelectorAll attr contains', function() { return root.querySelectorAll('p.seed[data-role~="primary"]').length === 1; });
    check('matches', function() { return seedA.matches('p.seed.primary[data-role~="primary"]'); });
    check('closest', function() { return nested.closest('#fixture-root') === root; });

    var first = document.createElement('div');
    var text = document.createTextNode('First text');
    var comment = document.createComment('ignored');
    first.appendChild(text);
    first.appendChild(comment);
    root.appendChild(first);
    first.setAttribute('id', 'first');
    first.setAttribute('class', 'item first');
    first.setAttribute('data-kind', 'alpha');
    first.setAttribute('title', 'temporary');
    check('universal selector elements only', function() {
      var all = root.querySelectorAll('*');
      if (!all.length || all[0] !== root) return false;
      for (var ui = 0; ui < all.length; ui++) if (all[ui].nodeType !== 1) return false;
      return true;
    });
    check('set/get/hasAttribute', function() { return first.getAttribute('data-kind') === 'alpha' && first.hasAttribute('title'); });
    first.removeAttribute('title');
    check('removeAttribute', function() { return !first.hasAttribute('title'); });
    first.classList.add('active');
    first.classList.add('first');
    first.classList.remove('item');
    var toggleOn = first.classList.toggle ? first.classList.toggle('toggle') : (first.classList.add('toggle'), true);
    var toggleOff = first.classList.toggle ? first.classList.toggle('toggle') : (first.classList.remove('toggle'), false);
    check('classList add/remove/toggle', function() { return first.classList.contains('active') && !first.classList.contains('item') && toggleOn === true && toggleOff === false; });
    check('append text/comment', function() { return first.parentNode === root && first.textContent === 'First text' && comment.nodeType === 8 && first.childNodes.length === 2; });

    var frag = document.createDocumentFragment();
    var fragA = document.createElement('span');
    fragA.setAttribute('id', 'frag-a');
    fragA.setAttribute('class', 'frag query-target');
    fragA.appendChild(document.createTextNode('A'));
    var fragB = document.createElement('span');
    fragB.setAttribute('id', 'frag-b');
    fragB.setAttribute('class', 'frag');
    fragB.appendChild(document.createTextNode('B'));
    frag.appendChild(fragA);
    frag.appendChild(fragB);
    root.appendChild(frag);
    check('documentFragment append', function() { return fragA.parentNode === root && fragB.parentNode === root; });

    var before = document.createElement('span');
    before.id = 'before-frag-b';
    root.insertBefore(before, fragB);
    check('insertBefore sibling links', function() { return before.nextSibling === fragB && fragB.previousSibling === before; });

    var replacement = document.createElement('div');
    replacement.setAttribute('id', 'replacement');
    replacement.setAttribute('class', 'query-target');
    replacement.appendChild(document.createTextNode('Replacement'));
    var old = root.replaceChild(replacement, before);
    check('replaceChild', function() { return old === before && !before.parentNode && replacement.parentNode === root; });

    var newParent = document.createElement('div');
    newParent.setAttribute('id', 'new-parent');
    root.appendChild(newParent);
    newParent.appendChild(fragA);
    check('reparent and contains', function() { return fragA.parentNode === newParent && newParent.contains(fragA) && root.querySelector('#frag-a') === fragA; });

    var removed = root.removeChild(fragB);
    check('removeChild', function() { return removed === fragB && !fragB.parentNode && document.querySelector('#frag-b') === null; });

    var htmlBox = document.createElement('div');
    htmlBox.setAttribute('id', 'html-box');
    htmlBox.innerHTML = '<span class="from-html" data-x="1">HTML</span><span class="from-html second">Two</span>';
    root.appendChild(htmlBox);
    check('innerHTML parse/query', function() { return htmlBox.children.length === 2 && htmlBox.querySelectorAll('.from-html').length === 2 && htmlBox.textContent === 'HTMLTwo'; });

    replacement.textContent = 'Reset';
    check('textContent replacement', function() { return replacement.childNodes.length === 1 && replacement.textContent === 'Reset'; });
    replacement.insertAdjacentHTML('afterend', '<span id="adjacent" class="query-target">Adjacent</span>');
    check('insertAdjacentHTML', function() { var adjacent = root.querySelector('#adjacent'); return adjacent && adjacent.previousSibling === replacement; });
    replacement.style.setProperty('background-color', 'rgb(200, 10, 20)');
    check('style setProperty', function() { return replacement.getAttribute('style').indexOf('background-color') >= 0; });

    var complexCount = root.querySelectorAll('#fixture-root > .query-target, #fixture-root .from-html').length;
    check('selector list query count ' + complexCount, function() { return complexCount === 4; });
    check('attribute operator queries', function() { return root.querySelectorAll('[data-kind^="alp"], [data-x="1"]').length === 2; });
    check('not pseudo query', function() { return root.querySelectorAll('.query-target:not(#missing)').length === 3; });
    check('relationship getters', function() { return root.children.length >= 5 && root.firstChild && root.lastChild && replacement.nextSibling && replacement.nextSibling.id === 'adjacent'; });

    __browserTestReport(5110, failures.length === 0, failures.join('|'));
  } catch (e) {
    __browserTestReport(5110, false, 'error=' + (e && e.name) + ':' + (e && e.message));
  }
}, 0);
})();
</script></body></html>"""
      Queries =
        [ query "#first"
          |> withCount 1
          |> withTag "div"
          |> withText "First text"
          |> withAttr "data-kind" "alpha"
          query "#first.active.first" |> withCount 1
          query "#new-parent #frag-a"
          |> withCount 1
          |> withTag "span"
          |> withText "A"
          query "#frag-b" |> withCount 0
          query "#html-box .from-html" |> withCount 2
          query "#replacement"
          |> withCount 1
          |> withTag "div"
          |> withText "Reset"
          query "#adjacent.query-target"
          |> withCount 1
          |> withText "Adjacent"
          query "[data-kind^=\"alp\"], [data-x=\"1\"]" |> withCount 2
          query ".query-target:not(#missing)" |> withCount 3 ]
      Pixels =
        [ pixel "full dom surface class-driven paint" 0 0 96 36 (Color.rgba 180uy 30uy 60uy 255uy) 35 900 ]
      Reports = [ report "full dom surface browser report" 5110 ] }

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
      Mode = HostDomActions action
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
        [ pixel "host dom surface class-driven paint" 0 0 96 36 (Color.rgba 180uy 30uy 60uy 255uy) 35 900 ]
      Reports = [] }

let private modernQuoteDomSurfaceFixture =
    { Name = "modern quotelang dom handle mutation and query surface"
      Url = "https://example.test/dom-fixture/modern-surface"
      Width = 240
      Height = 180
      PumpIterations = 0
      Mode =
        ModernQuoteDomCoreWithHostActions(
          """
var root = document.getElementById('fixture-root');
var rootAgain = document.querySelector('#fixture-root');
var surfaceCheck = 'ok';
function surfaceOk(value, label) { if (!value && surfaceCheck === 'ok') surfaceCheck = label; }
surfaceOk(!!root && root === rootAgain, 'root query identity');
surfaceOk(!!document.body && !!document.documentElement, 'document root handles');
surfaceOk(!!document.head && document.head.tagName === 'HEAD', 'document head handle');
surfaceOk(document.readyState === 'loading' && document.currentScript === null, 'document parser primitive state');
surfaceOk(document.scripts.length === 0 && document.hasFocus() === false, 'document script/focus primitives');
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
var paramEntries = params.entries();
var paramKeys = params.keys();
var paramValues = params.values();
surfaceOk(params.size === 4 && params.getAll('b').length === 1 && paramsForEach.indexOf('encoded:a+b;') >= 0, 'URLSearchParams mutation');
surfaceOk(paramEntries.length === 4 && paramEntries[0][0] === 'a' && paramKeys[0] === 'a' && paramValues[0] === '1', 'URLSearchParams entries');
surfaceOk(params.toString() === 'a=1&b=4&c=see&encoded=a%2Bb', 'URLSearchParams toString');
var parsedUrl = new URL('/watch?v=abc&x=1#frag');
surfaceOk(parsedUrl.pathname === '/watch' && parsedUrl.search === '?v=abc&x=1' && parsedUrl.hash === '#frag' && parsedUrl.searchParams.get('v') === 'abc', 'URL searchParams');
var fd = new FormData();
fd.append('a', '1');
fd.append('a', '2');
fd.set('b', 'bee');
var fdForEach = '';
fd.forEach(function(value, key, self) { if (self === fd) fdForEach = fdForEach + key + ':' + value + ':' + (this && this.marker) + ';'; }, { marker: 'ctx' });
var fdEntries = fd.entries();
var fdKeys = fd.keys();
var fdValues = fd.values();
surfaceOk(fd.get('a') === '1' && fd.getAll('a').length === 2 && fd.has('b') && fdEntries.length === 3 && fdKeys[0] === 'a' && fdValues[2] === 'bee' && fdForEach.indexOf('b:bee:ctx;') >= 0, 'FormData entries');
fd.delete('a');
surfaceOk(!fd.has('a') && fd.toString() === 'b=bee', 'FormData mutation');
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
surfaceOk(bytesReader.result.length === 5 && bytesReader.result[0] === 104 && bytesReader.result[4] === 111, 'FileReader readAsArrayBuffer');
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
var hostClickBox = document.createElement('div');
hostClickBox.setAttribute('id', 'host-click-box');
hostClickBox.setAttribute('class', 'host-click-box');
hostClickBox.style.setProperty('background-color', 'rgb(110, 30, 30)');
root.appendChild(hostClickBox);
var hostRingBox = document.createElement('div');
hostRingBox.setAttribute('id', 'host-ring-box');
hostRingBox.setAttribute('class', 'host-ring-box');
hostRingBox.style.setProperty('background-color', 'rgb(120, 35, 35)');
root.appendChild(hostRingBox);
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
hostClickBox.addEventListener('click', function(ev) {
  hostClickBox.style.setProperty('background-color', 'rgb(20, 180, 60)');
  hostClickBox.setAttribute('data-host-clicked', 'yes');
  hostClickBox.setAttribute('data-host-click-pos', ev.clientX === 7 && ev.clientY === 8 ? 'ok' : 'bad');
  ev.preventDefault();
});
hostRingBox.addEventListener('input', function(ev) {
  hostRingBox.setAttribute('data-host-input', ev.data === 'ring-data' ? 'ok' : 'bad');
});
hostRingBox.addEventListener('wheel', function(ev) {
  hostRingBox.setAttribute('data-host-wheel', ev.deltaX === 3 && ev.deltaY === 12 ? 'ok' : 'bad');
});
hostRingBox.addEventListener('scroll', function(ev) {
  hostRingBox.setAttribute('data-host-scroll', ev.scrollX === 11 && ev.scrollY === 22 ? 'ok' : 'bad');
});
hostRingBox.addEventListener('focusin', function(ev) {
  hostRingBox.setAttribute('data-host-focusin', ev.target === hostRingBox ? 'ok' : 'bad');
});
hostRingBox.addEventListener('focus', function(ev) {
  hostRingBox.setAttribute('data-host-focus', ev.target === hostRingBox ? 'ok' : 'bad');
  hostRingBox.setAttribute('data-host-active', document.activeElement === hostRingBox ? 'ok' : 'bad');
});
hostRingBox.addEventListener('blur', function(ev) {
  hostRingBox.setAttribute('data-host-blur', document.activeElement === null ? 'ok' : 'bad');
});
hostRingBox.addEventListener('host-custom', function(ev) {
  hostRingBox.setAttribute('data-host-custom', ev.type === 'host-custom' ? 'ok' : 'bad');
  hostRingBox.style.setProperty('background-color', 'rgb(70, 60, 210)');
  ev.preventDefault();
});
root.addEventListener('host-custom-flags', function(ev) {
  hostRingBox.setAttribute('data-host-custom-bubbled', 'bad');
});
hostRingBox.addEventListener('host-custom-flags', function(ev) {
  hostRingBox.setAttribute('data-host-custom-flags', ev.bubbles === false && ev.cancelable === false ? 'ok' : 'bad');
  ev.preventDefault();
});
document.addEventListener('keydown', function(ev) {
  if (ev.key === 'K' && ev.ctrlKey === true) {
    hostRingBox.setAttribute('data-host-key', 'ok');
    ev.preventDefault();
  }
});
window.addEventListener('resize', function(ev) {
  hostRingBox.setAttribute('data-host-resize', ev.width === 333 && ev.height === 222 ? 'ok' : 'bad');
});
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
var universalElementsOnly = universalNodes.length > 0 && universalNodes[0] === root;
for (var universalIndex = 0; universalIndex < universalNodes.length; universalIndex = universalIndex + 1) {
  if (universalNodes[universalIndex].nodeType !== 1) universalElementsOnly = false;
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
""",
          fun bridge rootNode ->
              match Browser.QueryService.querySelector rootNode "#host-click-box" with
              | Some target ->
                  match App.BrowserDomBridge.dispatchClickToJs bridge target 7.0 8.0 ignore with
                  | Some false -> ()
                  | other -> failwithf "host click expected preventDefault false result, got %A" other
              | None -> failwith "host click target missing"
              match Browser.QueryService.querySelector rootNode "#host-ring-box" with
              | Some target ->
                  let handle = bridge.Handles.GetOrAllocate target
                  Browser.NativeBridge.sendInputEvent bridge.Region 0 handle handle "ring-data" |> ignore
                  Browser.NativeBridge.sendWheelEvent bridge.Region 0 handle handle 3.0f 12.0f 0.0f |> ignore
                  Browser.NativeBridge.sendScrollEvent bridge.Region 0 handle handle 11.0f 22.0f |> ignore
                  Browser.NativeBridge.sendResizeEvent bridge.Region 0 333 222 |> ignore
                  App.BrowserDomBridge.runTick()
                  Browser.NativeBridge.processMessages bridge.Region bridge.Handles |> ignore
                  match App.BrowserDomBridge.dispatchKeyToJs None "keydown" "K" true false ignore with
                  | Some false -> ()
                  | other -> failwithf "host key expected preventDefault false result, got %A" other
                  match App.BrowserDomBridge.dispatchFocusChangeToJs bridge None (Some target) ignore with
                  | Some focusHandle when focusHandle = handle -> ()
                  | other -> failwithf "host focus expected handle %d, got %A" handle other
                  match App.BrowserDomBridge.dispatchFocusChangeToJs bridge (Some handle) None ignore with
                  | None -> ()
                  | other -> failwithf "host blur expected no focused handle, got %A" other
                  match App.BrowserDomBridge.dispatchHostEventToJs bridge target "host-custom" true true ignore with
                  | Some false -> ()
                  | other -> failwithf "host custom expected preventDefault false result, got %A" other
                  match App.BrowserDomBridge.dispatchHostEventToJs bridge target "host-custom-flags" false false ignore with
                  | Some true -> ()
                  | other -> failwithf "host non-cancelable custom expected true result, got %A" other
              | None -> failwith "host ring target missing")
      Html = """<html><head><style>
body { margin: 0; background: white; font-size: 12px; }
#fixture-root { width: 220px; min-height: 100px; background: #eeeeee; }
.seed { display: none; }
.modern-surface-child { display: block; width: 104px; height: 42px; background: rgb(20, 150, 110); color: white; }
.event-pixel-box { display: block; width: 104px; height: 24px; background: rgb(180, 20, 20); }
.host-click-box { display: block; width: 104px; height: 24px; background: rgb(110, 30, 30); }
.host-ring-box { display: block; width: 104px; height: 24px; background: rgb(120, 35, 35); }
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
          query "#host-click-box"
          |> withCount 1
          |> withTag "div"
          |> withAttr "data-host-clicked" "yes"
          |> withAttr "data-host-click-pos" "ok"
          |> withAttr "style" "background-color: rgb(20, 180, 60)"
          query "#host-ring-box"
          |> withCount 1
          |> withTag "div"
          |> withAttr "data-host-input" "ok"
          |> withAttr "data-host-wheel" "ok"
          |> withAttr "data-host-scroll" "ok"
          |> withAttr "data-host-resize" "ok"
          |> withAttr "data-host-key" "ok"
          |> withAttr "data-host-focusin" "ok"
          |> withAttr "data-host-focus" "ok"
          |> withAttr "data-host-active" "ok"
          |> withAttr "data-host-blur" "ok"
          |> withAttr "data-host-custom" "ok"
          |> withAttr "data-host-custom-flags" "ok"
          |> withAttr "style" "background-color: rgb(70, 60, 210)"
          query "#host-ring-box[data-host-custom-bubbled]" |> withCount 0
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
          pixel "modern host click paint" 0 66 104 24 (Color.rgba 20uy 180uy 60uy 255uy) 35 700
          pixel "modern host ring event paint" 0 90 104 24 (Color.rgba 70uy 60uy 210uy 255uy) 35 700
          pixel "modern shallow clone paint" 0 114 104 22 (Color.rgba 150uy 80uy 10uy 255uy) 35 600
          pixel "modern deep clone paint" 0 136 104 22 (Color.rgba 30uy 120uy 170uy 255uy) 35 600 ]
      Reports = [] }

let private modernQuoteDomComputedStyleFixture =
    { Name = "modern quotelang generic css declaration surface"
      Url = "https://example.test/dom-fixture/modern-computed-style"
      Width = 180
      Height = 100
      PumpIterations = 0
      Mode =
        ModernQuoteDomCore
          """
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
      Pixels = []
      Reports = [] }

let private modernQuoteDomCanvasFixture =
    { Name = "modern quotelang canvas draws through primitive host boundary"
      Url = "https://example.test/dom-fixture/modern-canvas"
      Width = 96
      Height = 64
      PumpIterations = 0
      Mode =
        ModernQuoteDomCore
          """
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
          pixel "modern canvas blue stroke" 34 2 26 24 (Color.rgba 0uy 0uy 255uy 255uy) 35 60 ]
      Reports = [] }

/// P1 thin-DOM probe: a JS script drives the native-enqueue globals
/// (__domCreateEl/__domSetAttr/__domCreateText/__domAppendChild via DomRing.*
/// markers -> command ring, no crossing); the action flushes and asserts the
/// managed Browser.MutableDom tree. End-to-end proof through the real engine.
let private thinDomProbeFixture =
    let rec findDivMade (node: Browser.MutableDom.DomNode) =
        let here =
            match node.kind with
            | Browser.MutableDom.ElementNode("div", attrs, _, _) when Map.tryFind "id" attrs = Some "made" ->
                node.children
                |> List.exists (fun c ->
                    match c.kind with
                    | Browser.MutableDom.TextNode "hello" -> true
                    | _ -> false)
            | _ -> false
        here || (node.children |> List.exists findDivMade)
    { Name = "thin dom probe (P1 native enqueue)"
      Html = "<html><body></body></html>"
      Url = "https://example.test/thin-dom-probe"
      Width = 200
      Height = 120
      Mode =
        ThinDomProbe(
            "var id = __domCreateEl('div');\n"
            + "__domSetAttr(id, 'id', 'made');\n"
            + "var t = __domCreateText('hello');\n"
            + "__domAppendChild(id, t);\n"
            + "__domAppendChild(__domBodyId(), id);\n",
            fun root ->
                Browser.DomCommandRing.flush () |> ignore
                if not (findDivMade root) then
                    let rec describe (node: Browser.MutableDom.DomNode) =
                        let self =
                            match node.kind with
                            | Browser.MutableDom.ElementNode(tag, attrs, _, _) ->
                                sprintf "<%s %s>" tag (attrs |> Map.toList |> List.map (fun (k, v) -> sprintf "%s=%A" k v) |> String.concat " ")
                            | Browser.MutableDom.TextNode text -> sprintf "%A" text
                            | _ -> "?"
                        self + "[" + (node.children |> List.map describe |> String.concat ",") + "]"
                    failwithf "thin probe: <div id='made'>hello</div> not found in tree after flush; tree=%s" (describe root))
      PumpIterations = 0
      Queries = []
      Pixels = []
      Reports = [] }

/// Thin DOM surface (P1): real DOM API (document.createElement / setAttribute /
/// createTextNode / appendChild / body / getElementById / querySelector) backed
/// by the command ring. getElementById/querySelector are managed crossings that
/// flush first; `data-same`/`data-q` assert wrapper IDENTITY (query result ===
/// the wrapper that created the node) across the JS-minted-id round trip.
let private thinDomSurfaceFixture =
    let rec findById (idVal: string) (node: Browser.MutableDom.DomNode) =
        let here =
            match node.kind with
            | Browser.MutableDom.ElementNode(_, attrs, _, _) when Map.tryFind "id" attrs = Some idVal -> Some node
            | _ -> None
        match here with
        | Some n -> Some n
        | None -> node.children |> List.tryPick (findById idVal)
    { Name = "thin dom surface (P1 document API)"
      Html = "<html><head></head><body><div id='host'></div></body></html>"
      Url = "https://example.test/thin-dom-surface"
      Width = 200
      Height = 120
      Mode =
        ThinDomSurface(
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
            + "  && document.URL === location.href && document.documentURI === location.href;\n"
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
            + "srcOk = srcOk && srcProbe.src === '/thin-dom-fixture.js?x=1' && srcProbe.getAttribute('src') === '/thin-dom-fixture.js?x=1';\n"
            + "list.setAttribute('data-src', srcOk ? 'y' : 'n');\n"
            + "var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');\n"
            + "var use = document.createElementNS('http://www.w3.org/2000/svg', 'use');\n"
            + "use.setAttributeNS('http://www.w3.org/1999/xlink', 'xlink:href', '#thin-shape');\n"
            + "var nsOk = svg.namespaceURI === 'http://www.w3.org/2000/svg'\n"
            + "  && svg.localName === 'svg' && svg.prefix === null\n"
            + "  && use.getAttribute('href') === '#thin-shape'\n"
            + "  && use.getAttributeNS('http://www.w3.org/1999/xlink', 'href') === '#thin-shape'\n"
            + "  && use.hasAttributeNS('http://www.w3.org/1999/xlink', 'href')\n"
            + "  && use.setAttributeNS === Element.prototype.setAttributeNS;\n"
            + "list.setAttribute('data-ns', nsOk ? 'y' : 'n');\n"
            + "var ok2 = list.getAttribute('data-qsa') === '2' && list.getAttribute('data-tags') === '2'\n"
            + "  && list.getAttribute('data-qsid') === 'y' && list.getAttribute('data-cl1') === 'y'\n"
            + "  && list.getAttribute('data-cl2') === 'n' && list.getAttribute('data-de') === 'y'\n"
            + "  && list.getAttribute('data-head') === 'y' && list.getAttribute('data-id0') === 'y'\n"
            + "  && list.getAttribute('data-id1') === 'y' && list.getAttribute('data-cn') === 'y'\n"
            + "  && list.getAttribute('data-match') === 'y'\n"
            + "  && list.getAttribute('data-loc') === 'y' && list.getAttribute('data-src') === 'y'\n"
            + "  && list.getAttribute('data-ns') === 'y' && list.getAttribute('data-docnode') === 'y'\n"
            + "  && list.getAttribute('data-vis') === 'y';\n"
            + "list.setAttribute('data-batch2', ok2 ? 'yes' : 'no');\n"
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
            + "sbox.setAttribute('data-proto-detail', 'inst=' + inst + ',patched=' + patched + ',saw=' + sawPatch);\n"
            + "sbox.setAttribute('data-proto', (inst && patched && sawPatch === 'yes') ? 'yes' : 'no');\n"
            // Batch 5: shadow roots through the thin wrappers (Polymer selector
            // decorators query these roots for stamped template refs).
            + "var shost = document.createElement('div'); shost.setAttribute('id', 'thin-shadow-host'); document.body.appendChild(shost);\n"
            + "var sroot = shost.attachShadow({mode: 'open'});\n"
            + "var schild = document.createElement('span'); schild.setAttribute('id', 'thin-shadow-child'); sroot.appendChild(schild);\n"
            + "var shInstDf = sroot instanceof DocumentFragment;\n"
            + "var shInstSr = sroot instanceof ShadowRoot;\n"
            + "var shProtoSr = Object.getPrototypeOf(sroot) === ShadowRoot.prototype;\n"
            + "var shInst = shInstDf && shInstSr;\n"
            + "var shHost = sroot.host === shost && sroot.mode === 'open' && shost.shadowRoot === sroot;\n"
            + "var shParentNode = schild.parentNode === sroot;\n"
            + "var shRootNode = schild.getRootNode() === sroot;\n"
            + "var shParent = shParentNode && shRootNode;\n"
            + "var shQuery = sroot.querySelector('#thin-shadow-child') === schild && shost.querySelector('#thin-shadow-child') === null;\n"
            + "sbox.setAttribute('data-shadow-detail', 'df=' + shInstDf + ',sr=' + shInstSr + ',proto=' + shProtoSr + ',host=' + shHost + ',parentNode=' + shParentNode + ',rootNode=' + shRootNode + ',query=' + shQuery);\n"
            + "sbox.setAttribute('data-shadow', (shInst && shHost && shParent && shQuery) ? 'yes' : 'no');\n"
            // Polyfill-prerequisite probe (diagnostic, reported not asserted):
            // y=ok, n=falsy, e=threw.
            + "function __p(fn) { try { return fn() ? 'y' : 'n'; } catch (e) { return 'e'; } }\n"
            + "var probes = 'gcs:' + __p(function(){ return typeof window.getComputedStyle === 'function'; })\n"
            + "  + ',gcsCall:' + __p(function(){ var s = window.getComputedStyle(document.documentElement); return s && s.getPropertyValue('color') !== undefined; })\n"
            + "  + ',impl:' + __p(function(){ return !!document.implementation; })\n"
            + "  + ',tw:' + __p(function(){ return typeof document.createTreeWalker === 'function'; })\n"
            + "  + ',ce:' + __p(function(){ return typeof customElements !== 'undefined' && !!customElements; })\n"
            + "  + ',mo:' + __p(function(){ return typeof MutationObserver === 'function'; })\n"
            + "  + ',gopd:' + __p(function(){ var dd = Object.getOwnPropertyDescriptor(Element.prototype, 'innerHTML'); return !!(dd && dd.get); })\n"
            + "  + ',raf:' + __p(function(){ return typeof requestAnimationFrame === 'function'; })\n"
            + "  + ',perf:' + __p(function(){ return !!(window.performance && window.performance.now); })\n"
            + "  + ',cens:' + __p(function(){ return typeof document.createElementNS === 'function'; })\n"
            + "  + ',ccom:' + __p(function(){ return typeof document.createComment === 'function'; })\n"
            + "  + ',anim:' + __p(function(){ return typeof sbox.animate === 'function'; })\n"
            + "  + ',shadow:' + __p(function(){ return typeof sbox.attachShadow === 'function'; })\n"
            + "  + ',cs:' + __p(function(){ return 'currentScript' in document; })\n"
            + "  + ',ready:' + __p(function(){ return typeof document.readyState === 'string'; })\n"
            + "  + ',cookie:' + __p(function(){ return typeof document.cookie === 'string'; });\n"
            + "sbox.setAttribute('data-probes', probes);\n",
            fun _bridge root ->
                Browser.DomCommandRing.flush () |> ignore
                match findById "made" root with
                | Some made ->
                    (match made.kind with
                     | Browser.MutableDom.ElementNode(tag, attrs, _, _) ->
                         if tag <> "div" then failwithf "thin surface: tag=%s" tag
                         if Map.tryFind "data-same" attrs <> Some "yes" then
                             failwithf "thin surface: identity broken (data-same=%A)" (Map.tryFind "data-same" attrs)
                         if Map.tryFind "data-q" attrs <> Some "yes" then
                             failwithf "thin surface: querySelector identity broken (data-q=%A)" (Map.tryFind "data-q" attrs)
                         if Map.tryFind "data-reads" attrs <> Some "yes" then
                             failwithf "thin surface: read delegates broken (data-reads=%A)" (Map.tryFind "data-reads" attrs)
                         let textOk =
                             made.children
                             |> List.exists (fun c -> match c.kind with Browser.MutableDom.TextNode "replaced" -> true | _ -> false)
                         if not textOk then failwith "thin surface: textContent setter didn't replace text child"
                         if made.parent |> Option.isNone then failwith "thin surface: div detached"
                     | _ -> failwith "thin surface: #made is not an element")
                    match findById "host" root with
                    | Some host ->
                        (match host.kind with
                         | Browser.MutableDom.ElementNode(_, attrs, _, _) when Map.tryFind "data-found" attrs = Some "yes" -> ()
                         | _ -> failwith "thin surface: parsed-tree node (#host) not reachable via getElementById")
                    | None -> failwith "thin surface: #host vanished"
                    (match findById "list" root with
                     | Some list ->
                         (match list.kind with
                          | Browser.MutableDom.ElementNode(_, attrs, _, _) ->
                              if Map.tryFind "data-batch2" attrs <> Some "yes" then
                                  let probe k = Map.tryFind k attrs |> Option.defaultValue "?"
                                  failwithf "thin surface: batch2 broken (qsa=%s tags=%s qsid=%s cl1=%s cl2=%s de=%s head=%s loc=%s docnode=%s vis=%s id0=%s id1=%s cn=%s match=%s src=%s ns=%s)"
                                      (probe "data-qsa") (probe "data-tags") (probe "data-qsid") (probe "data-cl1") (probe "data-cl2")
                                      (probe "data-de") (probe "data-head") (probe "data-loc") (probe "data-docnode") (probe "data-vis") (probe "data-id0") (probe "data-id1") (probe "data-cn")
                                      (probe "data-match") (probe "data-src") (probe "data-ns")
                              if list.children.Length <> 1 then
                                  failwithf "thin surface: fragment/removeChild broken (li count=%d, expected 1 after removeChild)" list.children.Length
                          | _ -> failwith "thin surface: #list not an element")
                     | None -> failwith "thin surface: #list missing")
                    (match findById "box" root with
                     | Some box ->
                         (match box.kind with
                          | Browser.MutableDom.ElementNode(_, attrs, _, _) ->
                              if Map.tryFind "data-ih" attrs <> Some "yes" then
                                  failwithf "thin surface: innerHTML broken (data-ih=%A)" (Map.tryFind "data-ih" attrs)
                          | _ -> failwith "thin surface: #box not an element")
                     | None -> failwith "thin surface: #box missing")
                    (match findById "sbox" root with
                     | Some sbox ->
                         (match sbox.kind with
                          | Browser.MutableDom.ElementNode(_, attrs, styles, _) ->
                              if Map.tryFind "data-batch3" attrs <> Some "yes" then
                                  failwithf "thin surface: batch3 (style/node basics/removeChild) broken (data-batch3=%A)" (Map.tryFind "data-batch3" attrs)
                              if Map.tryFind "background-color" styles <> Some "red" then
                                  failwithf "thin surface: style not applied managed-side (styles=%A)" (Map.toList styles)
                              if Map.tryFind "data-proto" attrs <> Some "yes" then
                                  failwithf "thin surface: ctor globals / prototype chain broken (data-proto=%A detail=%A)" (Map.tryFind "data-proto" attrs) (Map.tryFind "data-proto-detail" attrs)
                              if Map.tryFind "data-shadow" attrs <> Some "yes" then
                                  failwithf "thin surface: shadow root surface broken (data-shadow=%A detail=%A)" (Map.tryFind "data-shadow" attrs) (Map.tryFind "data-shadow-detail" attrs)
                              eprintfn "[thin-probes] %s" (Map.tryFind "data-probes" attrs |> Option.defaultValue "?")
                              let textOk =
                                  sbox.children |> List.exists (fun c ->
                                      match c.kind with Browser.MutableDom.TextNode "patched-append" -> true | _ -> false)
                              if not textOk then failwith "thin surface: patched appendChild didn't delegate to original"
                          | _ -> failwith "thin surface: #sbox not an element")
                     | None -> failwith "thin surface: #sbox missing")
                | None -> failwith "thin surface: #made not found after flush")
      PumpIterations = 0
      Queries = []
      Pixels = []
      Reports = [] }

/// P2 lifecycle: churn 30k detached wrappers (no JS refs -> dead young), force a
/// minor GC (collector's weak-table cleaner clears their entries and batches the
/// ids into the drop ring), flush (managed reclaims detached-AND-dropped registry
/// entries). Asserts the registry shrinks back to the survivors and that the kept
/// wrapper's identity survives GC moves (weak entry forwarded, f === keeper).
let private thinDomLifecycleFixture =
    let rec findById (idVal: string) (node: Browser.MutableDom.DomNode) =
        let here =
            match node.kind with
            | Browser.MutableDom.ElementNode(_, attrs, _, _) when Map.tryFind "id" attrs = Some idVal -> Some node
            | _ -> None
        match here with
        | Some n -> Some n
        | None -> node.children |> List.tryPick (findById idVal)
    { Name = "thin dom lifecycle (P2 GC cleaner + reclaim)"
      Html = "<html><body></body></html>"
      Url = "https://example.test/thin-dom-lifecycle"
      Width = 200
      Height = 120
      Mode =
        ThinDomSurface(
            "var keeper = document.createElement('div');\n"
            + "keeper.setAttribute('id', 'keeper');\n"
            + "document.body.appendChild(keeper);\n"
            + "for (var i = 0; i < 30000; i++) { document.createElement('span'); }\n"
            + "var f = document.getElementById('keeper');\n"
            + "f.setAttribute('data-same', f === keeper ? 'yes' : 'no');\n",
            fun _bridge root ->
                Browser.DomCommandRing.flush () |> ignore          // apply remaining creates
                let before = Browser.DomCommandRing.registryCount ()
                Js.Compile.Compile.forceMinorGcForTesting ()       // span wrappers die -> drop ring
                Browser.DomCommandRing.flush () |> ignore          // process drops -> reclaim
                let after = Browser.DomCommandRing.registryCount ()
                // NOTE: `before` may already be small — script-time GCs plus the
                // mid-script getElementById flush reclaim spans early (desired).
                if after > 20 then
                    failwithf "thin lifecycle: registry not reclaimed (before=%d after=%d)" before after
                match findById "keeper" root with
                | Some keeper ->
                    (match keeper.kind with
                     | Browser.MutableDom.ElementNode(_, attrs, _, _) ->
                         if Map.tryFind "data-same" attrs <> Some "yes" then
                             failwithf "thin lifecycle: identity across GC broken (data-same=%A)" (Map.tryFind "data-same" attrs)
                     | _ -> failwith "thin lifecycle: keeper not an element")
                    if keeper.parent |> Option.isNone then failwith "thin lifecycle: keeper detached"
                | None -> failwith "thin lifecycle: keeper missing after reclaim")
      PumpIterations = 0
      Queries = []
      Pixels = []
      Reports = [] }

/// P3 events: a real ring-dispatched click on a thin wrapper. Script registers a
/// listener via the delegated legacy EventTarget machinery (hidden-slot storage on
/// the THIN wrapper + pin); the action sends a mouse event through the actual
/// shared-memory ring (sendMouseEvent) and pumps. The dispatch thunk resolves the
/// target through the thin nodeForHandle override (handle -> registry id -> weak
/// cache -> the SAME wrapper the script used), fires the listener, which mutates
/// via the command ring; the pump-end flush applies it.
let private thinDomEventsFixture =
    let rec findById (idVal: string) (node: Browser.MutableDom.DomNode) =
        let here =
            match node.kind with
            | Browser.MutableDom.ElementNode(_, attrs, _, _) when Map.tryFind "id" attrs = Some idVal -> Some node
            | _ -> None
        match here with
        | Some n -> Some n
        | None -> node.children |> List.tryPick (findById idVal)
    { Name = "thin dom events (P3 ring click dispatch)"
      Html = "<html><body></body></html>"
      Url = "https://example.test/thin-dom-events"
      Width = 200
      Height = 120
      Mode =
        ThinDomSurface(
            "var btn = document.createElement('button');\n"
            + "btn.setAttribute('id', 'btn');\n"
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
            fun bridge root ->
                Browser.DomCommandRing.flush () |> ignore
                match findById "btn" root with
                | Some btnNode ->
                    let handle = bridge.Handles.GetOrAllocate btnNode
                    // subType 4 dispatches as "click" (1=mousedown, 2=mouseup, 3=mousemove, 5=dblclick).
                    Browser.NativeBridge.sendMouseEvent bridge.Region 4us 1 handle handle 1.0f 1.0f 0us 0us |> ignore
                    App.BrowserDomBridge.runTick ()
                    Browser.DomCommandRing.flush () |> ignore
                    (match btnNode.kind with
                     | Browser.MutableDom.ElementNode(_, attrs, _, _) ->
                         (match Map.tryFind "data-clicked" attrs with
                          | Some "yes" -> ()
                          | other ->
                              failwithf "thin events: click listener did not fire (data-clicked=%A winadd=%A direct=%A err=%A)"
                                  other (Map.tryFind "data-winadd" attrs) (Map.tryFind "data-direct" attrs) (Map.tryFind "data-err" attrs))
                         match Map.tryFind "data-delegated" attrs with
                         | Some "yes" -> ()
                         | other ->
                             failwithf "thin events: document delegation (bubble) broken (data-delegated=%A parent=%A jsbubble=%A bodyBubble=%A evb=%A dbg=%A)"
                                 other (Map.tryFind "data-parent" attrs) (Map.tryFind "data-bubble" attrs)
                                 (Map.tryFind "data-bubble-body" attrs) (Map.tryFind "data-evb" attrs)
                                 (Map.tryFind "data-dbg" attrs)
                     | _ -> failwith "thin events: btn not an element")
                | None -> failwith "thin events: btn missing after flush")
      PumpIterations = 0
      Queries = []
      Pixels = []
      Reports = [] }

/// P3 custom-elements interop: the legacy CustomElementRegistry walks managed
/// handles, but thin-DOM page code sees ring-cached wrappers. Defining a custom
/// element must upgrade that SAME thin wrapper rather than a parallel legacy
/// wrapper, or parsed YouTube shells (`ytd-app`) never become component
/// instances.
let private thinDomCustomElementsFixture =
    let rec findById (idVal: string) (node: Browser.MutableDom.DomNode) =
        let here =
            match node.kind with
            | Browser.MutableDom.ElementNode(_, attrs, _, _) when Map.tryFind "id" attrs = Some idVal -> Some node
            | _ -> None
        match here with
        | Some n -> Some n
        | None -> node.children |> List.tryPick (findById idVal)
    { Name = "thin dom custom elements upgrade parsed wrapper"
      Html = "<html><body><x-thin-ce id='thin-ce'></x-thin-ce><x-thin-disabled-ce id='thin-disabled-ce' disable-upgrade data-watch='before'></x-thin-disabled-ce></body></html>"
      Url = "https://example.test/thin-dom-custom-elements"
      Width = 200
      Height = 120
      Mode =
        ThinDomSurface(
            "var before = document.getElementById('thin-ce');\n"
            + "function XThinCe() {\n"
            + "  this.setAttribute('data-ctor', 'yes');\n"
            + "  this.setAttribute('data-same', this === before ? 'yes' : 'no');\n"
            + "  return this;\n"
            + "}\n"
            + "XThinCe.prototype = Object.create(HTMLElement.prototype);\n"
            + "XThinCe.prototype.constructor = XThinCe;\n"
            + "XThinCe.prototype.connectedCallback = function () { this.setAttribute('data-connected', String(this.isConnected)); };\n"
            + "customElements.define('x-thin-ce', XThinCe);\n"
            + "var after = document.getElementById('thin-ce');\n"
            + "after.setAttribute('data-inst', after instanceof XThinCe ? 'yes' : 'no');\n"
            + "after.setAttribute('data-same-wrapper', after === before ? 'yes' : 'no');\n"
            + "var made = document.createElement('x-thin-ce');\n"
            + "made.id = 'made-ce';\n"
            + "document.body.appendChild(made);\n"
            + "made.setAttribute('data-made-inst', made instanceof XThinCe ? 'yes' : 'no');\n"
            + "var htmlHost = document.createElement('div');\n"
            + "htmlHost.id = 'html-host';\n"
            + "document.body.appendChild(htmlHost);\n"
            + "htmlHost.innerHTML = '<x-thin-ce id=\"html-ce\"></x-thin-ce>';\n"
            + "var htmlCe = document.getElementById('html-ce');\n"
            + "htmlCe.setAttribute('data-html-inst', htmlCe instanceof XThinCe ? 'yes' : 'no');\n"
            + "function XThinDisabledCe() {\n"
            + "  this.__isUpgradeDisabled = this.hasAttribute('disable-upgrade');\n"
            + "  this.__needsAttributesAtConnected = true;\n"
            + "  this.setAttribute('data-disabled-ctor', 'yes');\n"
            + "}\n"
            + "XThinDisabledCe.observedAttributes = ['disable-upgrade', 'data-watch'];\n"
            + "XThinDisabledCe.prototype = Object.create(HTMLElement.prototype);\n"
            + "XThinDisabledCe.prototype.constructor = XThinDisabledCe;\n"
            + "XThinDisabledCe.prototype.created = function () {\n"
            + "  this.hostElement = this;\n"
            + "  this.polymerController = this;\n"
            + "  this.setAttribute('data-created', 'yes');\n"
            + "};\n"
            + "XThinDisabledCe.prototype._takeAttributes = function () {\n"
            + "  this.setAttribute('data-take', String(this.hostElement.attributes.length));\n"
            + "};\n"
            + "XThinDisabledCe.prototype.connectedCallback = function () {\n"
            + "  if (this.__needsAttributesAtConnected) this._takeAttributes();\n"
            + "  if (this.__isUpgradeDisabled) { this.setAttribute('data-disabled-connected', 'bad'); return; }\n"
            + "  this.setAttribute('data-disabled-connected', 'yes');\n"
            + "};\n"
            + "XThinDisabledCe.prototype.attributeChangedCallback = function (name, oldValue, newValue) {\n"
            + "  if (name === 'disable-upgrade' && this.__isUpgradeDisabled && newValue === null) {\n"
            + "    this.created();\n"
            + "    this.__isUpgradeDisabled = false;\n"
            + "    if (this.isConnected) this.connectedCallback();\n"
            + "  }\n"
            + "};\n"
            + "customElements.define('x-thin-disabled-ce', XThinDisabledCe);\n"
            + "var disabledCe = document.getElementById('thin-disabled-ce');\n"
            + "disabledCe.setAttribute('data-disabled-before', disabledCe.hasAttribute('data-disabled-connected') ? 'bad' : 'yes');\n"
            + "disabledCe.removeAttribute('disable-upgrade');\n"
            + "disabledCe.setAttribute('data-disabled-inst', disabledCe instanceof XThinDisabledCe ? 'yes' : 'no');\n",
            fun _bridge root ->
                Browser.DomCommandRing.flush () |> ignore
                let assertElement id check =
                    match findById id root with
                    | Some host ->
                        match host.kind with
                        | Browser.MutableDom.ElementNode(_, attrs, _, _) -> check attrs
                        | _ -> failwithf "thin custom-elements: #%s not an element" id
                    | None -> failwithf "thin custom-elements: #%s missing" id
                assertElement "thin-ce" (fun attrs ->
                    let attr name = Map.tryFind name attrs
                    if attr "data-inst" <> Some "yes"
                       || attr "data-ctor" <> Some "yes"
                       || attr "data-connected" <> Some "true"
                       || attr "data-same" <> Some "yes"
                       || attr "data-same-wrapper" <> Some "yes" then
                        failwithf "thin custom-elements parsed upgrade broken attrs=%A" (Map.toList attrs))
                assertElement "made-ce" (fun attrs ->
                    let attr name = Map.tryFind name attrs
                    if attr "data-made-inst" <> Some "yes"
                       || attr "data-ctor" <> Some "yes"
                       || attr "data-connected" <> Some "true" then
                        failwithf "thin custom-elements append upgrade broken attrs=%A" (Map.toList attrs))
                assertElement "html-ce" (fun attrs ->
                    let attr name = Map.tryFind name attrs
                    if attr "data-html-inst" <> Some "yes"
                       || attr "data-ctor" <> Some "yes"
                       || attr "data-connected" <> Some "true" then
                        failwithf "thin custom-elements innerHTML upgrade broken attrs=%A" (Map.toList attrs))
                assertElement "thin-disabled-ce" (fun attrs ->
                    let attr name = Map.tryFind name attrs
                    if attr "data-disabled-inst" <> Some "yes"
                       || attr "data-disabled-ctor" <> Some "yes"
                       || attr "data-disabled-before" <> Some "yes"
                       || attr "data-created" <> Some "yes"
                       || attr "data-disabled-connected" <> Some "yes"
                       || Option.isNone (attr "data-take")
                       || Option.isSome (attr "disable-upgrade") then
                        failwithf "thin custom-elements disable-upgrade deferral broken attrs=%A" (Map.toList attrs)))
      PumpIterations = 0
      Queries = []
      Pixels = []
      Reports = [] }

/// TEMPORARY diagnostic: run the real webcomponents-sd polyfill (or a bisected
/// prefix at /tmp/webcomponents-sd.js) inside the thin DOM to localize the YT
/// polyfill failure. Reports; never fails the suite. Delete when YT boots.
let private thinDomPolyfillDiagFixture =
    let polyfill =
        try System.IO.File.ReadAllText "/tmp/webcomponents-sd.js" with _ -> ""
    { Name = "thin dom polyfill diag (webcomponents-sd)"
      Html = "<html><head></head><body></body></html>"
      Url = "https://example.test/thin-dom-polyfill"
      Width = 100
      Height = 60
      Mode =
        ThinDomSurface(
            (if polyfill = "" then "/* no polyfill file; skipped */"
             else
                // Diag-env shims for globals the TEST install omits but the real
                // browser provides (network runtime not installed in ForTest).
                "try {\n"
                + "if (typeof XMLHttpRequest === 'undefined') { window.XMLHttpRequest = function () { this.readyState = 0; }; window.XMLHttpRequest.prototype = { open: function () {}, send: function () {}, setRequestHeader: function () {}, abort: function () {}, addEventListener: function () {}, getResponseHeader: function () { return null; } }; }\n"
                + polyfill
                + "\ndocument.body.setAttribute('data-sd', 'loaded');\n} catch (e) { document.body.setAttribute('data-sd', 'threw: ' + e.message + ' mg=' + e.missingGlobalName); }"),
            fun _bridge root ->
                Browser.DomCommandRing.flush () |> ignore
                let rec findBody (n: Browser.MutableDom.DomNode) =
                    match n.kind with
                    | Browser.MutableDom.ElementNode("body", _, _, _) -> Some n
                    | _ -> n.children |> List.tryPick findBody
                match findBody root with
                | Some body ->
                    (match body.kind with
                     | Browser.MutableDom.ElementNode(_, attrs, _, _) ->
                         eprintfn "[polyfill-diag] data-sd=%s retAddr=0x%X propHash=0x%X reason=%d aux=0x%X callSite=0x%X"
                             (Map.tryFind "data-sd" attrs |> Option.defaultValue "NONE" |> fun s -> s.Replace("\n", "\\n"))
                             (Js.IR.LowCodeGen.getTypeErrorRetAddr())
                             (Js.IR.LowCodeGen.getTypeErrorPropHash())
                             (Js.IR.LowCodeGen.getTypeErrorReason())
                             (Js.IR.LowCodeGen.getTypeErrorAux())
                             (Js.IR.LowCodeGen.getTypeErrorCallSite())
                         let h = Js.IR.LowCodeGen.getTypeErrorPropHash()
                         if h <> 0L then
                             eprintfn "[polyfill-diag] propName=%s"
                                 (Js.Runtime.StructuredClone.tryGetPropertyName h |> Option.defaultValue "?")
                     | _ -> ())
                | None -> eprintfn "[polyfill-diag] no body")
      PumpIterations = 0
      Queries = []
      Pixels = []
      Reports = [] }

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
if (retainedImage.data[7] === 187 && retainedImage.data.byteOffset === 4)
    document.body.setAttribute('data-pixels', 'retained');
"""

let private thinDomImageDataFixture =
    { Name = "thin dom ImageData RGBA8"
      Html = "<html><body></body></html>"
      Url = "https://example.test/image-data"
      Width = 100
      Height = 100
      Mode = ThinDomSurfaceThenScript(thinDomImageDataScript, thinDomImageDataLater)
      PumpIterations = 0
      Queries = [ query "body" |> withAttr "data-pixels" "retained" ]
      Pixels = []
      Reports = [] }

let private fixtures =
    [ fullBrowserAsyncMutationFixture
      modernQuoteDomMutationFixture
      hostDomMutationAndQueryFixture
      modernQuoteDomSurfaceFixture
      modernQuoteDomComputedStyleFixture
      modernQuoteDomCanvasFixture
      thinDomProbeFixture
      thinDomSurfaceFixture
      thinDomImageDataFixture
      thinDomLifecycleFixture
      thinDomEventsFixture
      thinDomCustomElementsFixture
      thinDomPolyfillDiagFixture ]

/// P1 tracer bullet: write commands into the DOM command ring (via the managed
/// enqueue mirror — the JS-side native enqueue lands later), drain them through
/// the applier, and assert the resulting Browser.MutableDom tree. Exercises the
/// arena, JS-minted ids (top-bit partition), the id->node registry, and the
/// applier end-to-end with no QuoteLang involved.
let private commandRingApplierTest () : bool * string =
    DomRing.reset ()
    let factory = Browser.MutableDom.createFactory ()
    let root = Browser.MutableDom.createElement factory "root" []
    let rootId = DomRing.registerManaged root
    let divId = DomRing.JsIdBit ||| 1L
    let txtId = DomRing.JsIdBit ||| 2L
    DomRing.enqueueCreateElement divId (DomRing.chainOfString "div")
    DomRing.enqueueSetAttr divId (DomRing.chainOfString "id") (DomRing.chainOfString "made")
    DomRing.enqueueCreateText txtId (DomRing.chainOfString "hello")
    DomRing.enqueueAppendChild divId txtId
    DomRing.enqueueAppendChild rootId divId
    let applied = DomRing.drain factory
    match root.children with
    | [ child ] ->
        match child.kind with
        | Browser.MutableDom.ElementNode(tag, attrs, _, _) ->
            let tagOk = tag = "div"
            let attrOk = Map.tryFind "id" attrs = Some "made"
            let textOk =
                match child.children with
                | [ t ] -> (match t.kind with | Browser.MutableDom.TextNode s -> s = "hello" | _ -> false)
                | _ -> false
            let dirtyCleared = not (DomRing.isDirty ())
            if applied = 5 && tagOk && attrOk && textOk && dirtyCleared then
                true, sprintf "applied=%d div#made>'hello' ok, dirty cleared" applied
            else
                false, sprintf "applied=%d tagOk=%b attrOk=%b textOk=%b dirtyCleared=%b" applied tagOk attrOk textOk dirtyCleared
        | _ -> false, "root's child is not an element node"
    | other -> false, sprintf "root has %d children (expected 1)" (List.length other)

/// Fast diag loop: only the polyfill fixture (for thin-DOM gap bisection).
let runThinDomPolyfillDiagOnly () =
    results <- []
    test thinDomPolyfillDiagFixture.Name (fun () -> runFixture thinDomPolyfillDiagFixture)
    results |> List.forall (fun r -> r.Passed)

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

    let onVm = App.EngineVm.isRequested
    if onVm then printfn " (on the VM: a VM document per fixture)"
    for fixture in fixtures do
        if selected fixture.Name then
            test fixture.Name (fun () -> if onVm then runFixtureOnVm fixture else runFixture fixture)

    // The command ring's own test: there is no ring on the VM path.
    if selected "dom command ring applier (P1)" && not onVm then
        test "dom command ring applier (P1)" commandRingApplierTest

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

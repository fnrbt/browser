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
            for html in [ "<script>globalThis.executed = true;</script>";
                          "<img onerror='globalThis.executed = true'>";
                          "<a href='javascript:void(0)'>link</a>" ] do
                printfn "CASE engine-vm: refuse executable content"
                match App.EngineVm.tryOpenDocument("https://example.invalid/script", html) with
                | Error _ -> ()
                | Ok unexpected -> unexpected.Dispose(); failwith "Executable content was accepted as script-free"
            printfn "CASE engine-vm: open inert content"
            let inert = openDocument "<!doctype html><template><script>throw 1</script></template><script type='application/json'>{}</script><p>inert</p>"
            try inert.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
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

/// Requires the build-time engine snapshot; runs through the production buffer boundary.
module App.Sim.EngineVmTests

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
        printfn "PASS engine-vm lifecycle: VM/.NET frames, resize, document switching, managed JS preservation, script classification, disposal"
        true
    with ex ->
        eprintfn "FAIL engine-vm lifecycle: %s" ex.Message
        false

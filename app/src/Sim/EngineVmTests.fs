/// Requires the build-time engine snapshot; runs through the production buffer boundary.
module App.Sim.EngineVmTests

open System

let private checkInsetGridPointerTargets () =
    let html = """<!doctype html><style>
        body { margin:0 }
        main { display:flex; position:relative; width:300px; height:200px }
        canvas, #overlay { position:absolute; width:100%; height:100% }
        #overlay { pointer-events:none }
        #controls { position:absolute; inset:10px; display:grid;
                    grid-template-columns:minmax(0,1fr) var(--middle, 60px) minmax(0,1fr);
                    grid-template-rows:30px minmax(0,1fr) 20px;
                    pointer-events:var(--hitTest, auto) }
        #tool { grid-column:2; grid-row:1; pointer-events:auto }
        #icon-slot { width:18px }
        #footer { grid-column:1; grid-row:3 }
        </style><main>
            <canvas id="scene" width="300" height="200"></canvas>
            <div id="overlay"><div id="controls" style="--middle:100px">
                <div id="tool"><div id="icon-slot"><svg id="icon" viewBox="0 0 6 3"><rect width="6" height="3"/></svg></div></div><div id="footer"></div>
            </div></div>
        </main><script>
        function rect(id) {
            var r = document.getElementById(id).getBoundingClientRect();
            return [r.left, r.top, r.width, r.height].join(',');
        }
        var before = rect('tool');
        var style = document.getElementById('controls').style;
        style.removeProperty('--middle');
        style.setProperty('--hitTest', 'none');
        var icon = document.getElementById('icon').getBoundingClientRect();
        document.title = [before, rect('tool'), rect('footer'), rect('scene'), icon.width + 'x' + icon.height].join('|');
        document.addEventListener('pointerdown', e => { document.title += '|' + e.target.id; });
        </script>"""
    match App.EngineVm.tryOpenDocument("https://example.invalid/inset-grid", html) with
    | Error reason -> failwith reason
    | Ok doc ->
        try
            let frame () = doc.Tick(320.0, 220.0, 1.0, 0.0, 0.0)
            frame () |> ignore
            doc.Input(Browser.VmWire.PointerDown(145.0, 25.0)) |> ignore
            doc.Input(Browser.VmWire.PointerUp(145.0, 25.0)) |> ignore
            doc.Input(Browser.VmWire.PointerDown(145.0, 120.0)) |> ignore
            let actual = (frame ()).Title
            let expected = "100,10,100,30|120,10,60,30|10,170,110,20|0,0,300,200|18x9|tool|scene"
            if actual <> expected then
                failwithf "Inset grid descendant geometry and pointer targets: expected %s, got %s" expected actual
        finally doc.Dispose()

let private checkPointerStateGeometry () =
    let html = """<!doctype html><title>waiting</title><style>
        body{margin:0}
        #surface{width:100px;height:40px}
        @media (min-width:1px) {
            #surface:not(:hover){width:80px}
            #surface:is(:active){width:120px}
        }
        #surface[data-expanded]{height:58px}
        #old-zone,#new-zone{position:absolute;top:100px;width:36px;height:20px}
        #old-zone{left:8px}
        #new-zone{left:80px}
        #new-zone:hover{width:56px}
        #old-hit,#new-hit{display:block;width:100%;height:12px}
        </style><div id=surface data-probe=old></div>
        <div id=old-zone><i id=old-hit></i></div><div id=new-zone><i id=new-hit></i></div>
        <script>
        var surface = document.getElementById('surface'), observed = [];
        var zone = document.getElementById('new-zone'), oldHit = document.getElementById('old-hit');
        document.addEventListener('pointermove', e => {
            if (e.target.id === 'new-hit') zone.appendChild(oldHit);
        });
        new MutationObserver(records => {
            for (var r of records) observed.push(r.oldValue);
        }).observe(surface,{attributes:true,attributeOldValue:true,attributeFilter:['data-probe']});
        document.addEventListener('keydown', e => {
            if (e.key === 'h') {
                document.title = String(zone.getBoundingClientRect().width);
                return;
            }
            if (e.key === 'x') {
                surface.setAttribute('data-probe','old');
                surface.setAttribute('data-expanded','');
                surface.style.borderTop = '2px solid black';
            }
            var r = surface.getBoundingClientRect();
            document.title = r.width + 'x' + r.height + '|' + observed.join(',');
        });
        </script>"""
    match App.EngineVm.tryOpenDocument("https://example.invalid/pointer-state", html) with
    | Error reason -> failwith reason
    | Ok doc ->
        try
            let title () = (doc.Tick(320.0, 180.0, 1.0, 0.0, 0.0)).Title
            let input event = doc.Input(event)
            let check key expected =
                input (Browser.VmWire.KeyDown(key, false, false)) |> ignore
                let actual = title ()
                if actual <> expected then
                    failwithf "Pointer state and synchronous geometry: expected %s, got %s" expected actual
            title () |> ignore
            let idle = input (Browser.VmWire.PointerMove(200., 20.))
            if idle.LayoutDirty then failwith "Unstyled pointer state requested layout"
            check "g" "80x40|"
            input (Browser.VmWire.PointerMove(20., 20.)) |> ignore
            check "g" "100x40|"
            input (Browser.VmWire.PointerDown(20., 20.)) |> ignore
            check "g" "120x40|"
            input (Browser.VmWire.PointerUp(20., 20.)) |> ignore
            check "x" "100x60|"
            input (Browser.VmWire.PointerLeave) |> ignore
            check "g" "80x60|old"
            input (Browser.VmWire.PointerMove(12., 105.)) |> ignore
            input (Browser.VmWire.PointerMove(84., 105.)) |> ignore
            check "h" "56"
        finally doc.Dispose()

let runPointerDrag () =
    App.EngineVm.configureVm()
    let html = """<!doctype html><title>waiting</title><style>body{margin:0}div{width:120px;height:80px}</style>
        <div></div><script>
        var pointer, path = [];
        for (var name of ['pointerdown', 'pointermove', 'pointerup']) {
            document.addEventListener(name, e => {
                if (e.type === 'pointerdown') pointer = e.pointerId;
                if (pointer === e.pointerId && e.isPrimary && e.pointerType === 'mouse')
                    path.push([e.type, e.target.localName, e.button, e.buttons, e.pressure].join(':'));
                document.title = path.join('|');
            });
        }</script>"""
    match App.EngineVm.tryOpenDocument("https://example.invalid/pointer-drag", html) with
    | Error reason -> eprintfn "FAIL engine-vm pointer drag: %s" reason; false
    | Ok doc ->
        try
            let frame () = doc.Tick(320.0, 180.0, 1.0, 0.0, 0.0)
            frame () |> ignore
            doc.Input(Browser.VmWire.PointerDown(20.0, 30.0)) |> ignore
            doc.Input(Browser.VmWire.PointerMove(150.0, 35.0)) |> ignore
            doc.Input(Browser.VmWire.PointerUp(150.0, 35.0)) |> ignore
            doc.Input(Browser.VmWire.PointerMove(25.0, 35.0)) |> ignore
            let actual = (frame ()).Title
            if actual = "pointerdown:div:0:1:0.5|pointermove:body:-1:1:0.5|pointerup:body:0:0:0|pointermove:div:-1:0:0" then
                checkInsetGridPointerTargets ()
                checkPointerStateGeometry ()
                printfn "PASS engine-vm pointer drag, pointer-state styles and synchronous geometry"; true
            else eprintfn "FAIL engine-vm pointer drag: %s" actual; false
        finally doc.Dispose()

let runCrypto () =
    App.EngineVm.configureVm()
    let html = """<!doctype html><title>waiting</title><script>
        var whole = new Uint8Array(36);
        whole[0] = 51; whole[1] = 102; whole[34] = 153; whole[35] = 204;
        var part = new Uint16Array(whole.buffer, 2, 16);
        Object.defineProperty(part, 'byteLength', {value: 70000});
        Object.defineProperty(part, 'byteOffset', {value: 0});
        var same = crypto.getRandomValues(part) === part;
        var first = Array.from(whole).join(',');
        crypto.getRandomValues(part);
        var second = Array.from(whole).join(',');
        var firstId = crypto.getRandomValues(new Uint8Array(24)).join(',');
        var secondId = crypto.getRandomValues(new Uint8Array(24)).join(',');
        var uuid = crypto.randomUUID();
        function rejected(value) {
            try { crypto.getRandomValues(value); return 'accepted'; }
            catch (e) { return e.name; }
        }
        document.title = [same, first !== second, firstId !== secondId,
            whole[0], whole[1], whole[34], whole[35],
            /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(uuid),
            uuid !== crypto.randomUUID(), rejected(new Float32Array(2)), rejected({length: 1}),
            rejected(new Uint8Array(65537))].join('|');
        </script>"""
    match App.EngineVm.tryOpenDocument("https://example.invalid/crypto", html) with
    | Error reason -> eprintfn "FAIL engine-vm crypto: %s" reason; false
    | Ok doc ->
        try
            let actual = (doc.Tick(320., 180., 1., 0., 0.)).Title
            let expected = "true|true|true|51|102|153|204|true|true|TypeMismatchError|TypeError|QuotaExceededError"
            if actual = expected then
                printfn "PASS engine-vm crypto: independent IDs, bounded view writes and UUIDs"
                true
            else eprintfn "FAIL engine-vm crypto: expected %s, got %s" expected actual; false
        finally doc.Dispose()

let runKeyboardTarget () =
    App.EngineVm.configureVm()
    let html = """<!doctype html><title>waiting</title><body><button id="button">button</button>
        <script>
        document.addEventListener('keydown', e => {
            if (e.key === 'ArrowLeft' && e.target === document.body) {
                document.title = 'body-down';
                document.querySelector('button').focus();
            }
        });
        document.addEventListener('keyup', e => {
            if (e.key === 'ArrowLeft' && e.target.id === 'button') document.title += '|button-up';
        });
        </script>"""
    match App.EngineVm.tryOpenDocument("https://example.invalid/keyboard-target", html) with
    | Error reason -> eprintfn "FAIL engine-vm keyboard targets: %s" reason; false
    | Ok doc ->
        try
            let frame () = doc.Tick(320.0, 180.0, 1.0, 0.0, 0.0)
            frame () |> ignore
            doc.Input(Browser.VmWire.KeyDown("ArrowLeft", false, false)) |> ignore
            doc.Input(Browser.VmWire.KeyUp("ArrowLeft", false, false)) |> ignore
            let actual = (frame ()).Title
            if actual = "body-down|button-up" then
                printfn "PASS engine-vm keyboard targets"; true
            else
                eprintfn "FAIL engine-vm keyboard targets: %s" actual; false
        finally doc.Dispose()

let private checkDevicePixelRatio () =
    let html = """<!doctype html><title>waiting</title>
        <style>#wrap{position:relative;width:120px;height:120px}#mounted{position:absolute;top:0;left:0}</style>
        <div id="wrap"></div><script>
        var wrap = document.getElementById('wrap');
        var mounted = document.createElement('div');
        mounted.id = 'mounted';
        wrap.appendChild(mounted);
        function measure() {
            var rect = wrap.getBoundingClientRect();
            var ratio = window.devicePixelRatio;
            var width = Math.floor(rect.width * ratio / 8) * 8 / ratio;
            mounted.style.width = width + 'px';
            mounted.style.height = (width * rect.height / rect.width) + 'px';
            var size = mounted.getBoundingClientRect();
            document.title = ratio + '|' + Math.round(size.width * 100) + 'x' + Math.round(size.height * 100);
        }
        window.addEventListener('resize', measure);
        measure();
        </script>"""
    match App.EngineVm.tryOpenDocumentWithViewport("https://example.invalid/device-pixel-ratio", html, 500.0, 375.0, 1.25) with
    | Error reason -> failwith reason
    | Ok doc ->
        try
            let initial = (doc.Tick(500.0, 375.0, 1.25, 0.0, 0.0)).Title
            let resized = (doc.Tick(640.0, 480.0, 2.0, 0.0, 0.0)).Title
            if initial <> "1.25|11520x11520" || resized <> "2|12000x12000" then
                failwithf "unexpected mounted size at initial scale and after zoom: %s; %s" initial resized
            printfn "PASS engine-vm device pixel ratio and hydrated geometry"
        finally doc.Dispose()

let runDevicePixelRatio () =
    try
        App.EngineVm.configureVm()
        checkDevicePixelRatio ()
        true
    with ex ->
        eprintfn "FAIL engine-vm device pixel ratio: %s" ex.Message
        false

let runCanvasPixels () =
    let html = """<!doctype html><style>
        html,body { margin:0;background:white }
        canvas { display:block;position:absolute;left:0;top:0;width:60px;height:32px }
        </style><canvas id="stage" width="60" height="32"><button style="position:absolute;left:0;top:25px;width:10px;height:7px;background:red;border:0">Fallback</button></canvas><script>
        var stage = document.getElementById('stage');
        var ctx = stage.getContext('2d');
        var source = document.createElement('canvas');
        source.width = source.height = 4;
        var off = source.getContext('2d');
        // Keep this detached bitmap across frames, with the context obtained
        // both before resizing and again by the painter.
        var cached = document.createElement('canvas');
        var setup = cached.getContext('2d');
        cached.width = 20;
        cached.height = 16;
        setup.save();
        setup.translate(4, 5);
        var painter = cached.getContext('2d');
        painter.beginPath();
        painter.moveTo(0, 0);
        painter.bezierCurveTo(3, 0, 7, 0, 10, 0);
        painter.lineTo(10, 7);
        painter.lineTo(0, 7);
        painter.closePath();
        painter.lineWidth = 4;
        painter.strokeStyle = '#1b1b1f';
        painter.stroke();
        setup.restore();
        function draw(x) {
            ctx.clearRect(0, 0, 60, 32);
            ctx.save();
            ctx.translate(x, 4);
            ctx.beginPath();
            ctx.rect(0, 0, 12, 10);
            ctx.fillStyle = '#ff0000';
            ctx.fill();
            ctx.strokeStyle = '#0000ff';
            ctx.lineWidth = 2;
            ctx.stroke();
            ctx.restore();
            ctx.save();
            ctx.setTransform(1, 0, 0, 1, x, 14);
            ctx.drawImage(cached, 0, 0, 20, 16);
            ctx.restore();
        }
        draw(4);
        off.fillStyle = '#00ff00';
        off.fillRect(0, 0, 4, 4);
        ctx.imageSmoothingEnabled = false;
        ctx.drawImage(source, 0, 0, 4, 4, 30, 4, 8, 8);
        off.fillStyle = '#0000ff';
        off.fillRect(0, 0, 4, 4);
        ctx.drawImage(source, 42, 4);
        source.height = 8;
        ctx.drawImage(source, 50, 4);
        ctx.save();
        ctx.translate(30, 4);
        ctx.beginPath();
        ctx.rect(1, 1, 3, 4);
        ctx.clip();
        ctx.clearRect(0, 0, 8, 8);
        ctx.restore();
        ctx.save();
        ctx.globalAlpha = 0.5;
        ctx.fillStyle = '#ff0000';
        ctx.fillRect(55, 20, 4, 6);
        ctx.restore();
        document.addEventListener('keydown', event => {
            if (event.key === 'ArrowRight') draw(20);
            if (event.key === 'ArrowLeft') draw(4);
            if (event.key === 'r') {
                ctx.fillStyle = '#0000ff';
                ctx.translate(20, 0);
                ctx.save();
                ctx.rect(20, 20, 8, 8);
                stage.width = stage.width;
                ctx.restore();
                ctx.fill();
                ctx.fillRect(1, 20, 4, 4);
            }
        });
        </script>"""
    let wait (task: Threading.Tasks.Task<'T>) = task.WaitAsync(TimeSpan.FromSeconds 6.).GetAwaiter().GetResult()
    let draw (frame: App.EngineVm.Frame) =
        let b = frame.Background
        let background = Rbt.Renderer.Types.Color.rgba b.R b.G b.B b.A
        Rbt.Renderer.Scene.render (Rbt.Renderer.Raster.create()) 60 32
            (Rbt.Renderer.Cmd.Clear background :: Browser.RendererBackend.translateAt frame.ScrollX frame.ScrollY frame.Ops)
    let pixel (fb: Rbt.Renderer.Types.Framebuffer) x y r g b =
        let expected = Rbt.Renderer.Types.Color.rgb r g b
        if not (ImageCompare.pixelMatches fb x y expected 0) then
            failwithf "canvas pixel (%d,%d): expected %A, got %08x" x y expected fb.Px.Span.[y * fb.W + x]
    try
        use doc = App.EngineDocumentSession.Session.StartAsync("https://example.invalid/canvas-pixels", html, 60., 32., 1.) |> wait
        let first = doc.PumpFrameAsync(60., 32., 1., 0., 0.) |> wait
        let input key =
            let result, frame = doc.InputFrameAsync(Browser.VmWire.KeyDown(key, false, false), 60., 32., 1., 0., 0.) |> wait
            match result.PaintDirty, frame with
            | true, Some rendered -> draw rendered
            | _ -> failwithf "Canvas-only input %s did not publish a paint frame" key
        let initial = draw first
        pixel initial 5 28 255uy 255uy 255uy
        pixel initial 8 8 255uy 0uy 0uy
        pixel initial 4 8 0uy 0uy 255uy
        pixel initial 13 19 27uy 27uy 31uy
        pixel initial 13 22 255uy 255uy 255uy
        pixel initial 36 7 0uy 255uy 0uy
        pixel initial 32 7 255uy 255uy 255uy
        pixel initial 43 6 0uy 0uy 255uy
        pixel initial 51 6 255uy 255uy 255uy
        pixel initial 56 22 255uy 127uy 127uy
        let moved = input "ArrowRight"
        pixel moved 8 8 255uy 255uy 255uy
        pixel moved 24 8 255uy 0uy 0uy
        pixel moved 36 7 255uy 255uy 255uy
        pixel moved 13 19 255uy 255uy 255uy
        pixel moved 29 19 27uy 27uy 31uy
        let undone = input "ArrowLeft"
        pixel undone 8 8 255uy 0uy 0uy
        pixel undone 24 8 255uy 255uy 255uy
        pixel undone 13 19 27uy 27uy 31uy
        pixel undone 29 19 255uy 255uy 255uy
        let resized = input "r"
        pixel resized 8 8 255uy 255uy 255uy
        pixel resized 2 21 0uy 0uy 0uy
        pixel resized 22 21 255uy 255uy 255uy
        pixel (draw first) 36 7 0uy 255uy 0uy
        printfn "PASS engine-vm canvas pixels: move, undo, resize, clip and offscreen snapshots"
        true
    with ex ->
        eprintfn "FAIL engine-vm canvas pixels: %O" ex
        false

let runFontLoading () =
    let html = """<!doctype html><title>waiting</title>
        <style>body { font: 24px "VM Font Probe", sans-serif }</style><p>PROBE</p>
        <script>
        var set = document.fonts;
        var good = new FontFace("VM Font Probe", "url(broken.ttf), url(real.ttf)", {unicodeRange:"U+0041-005A"});
        var bad = new FontFace("VM Bad Probe", "url(broken.ttf)");
        var font = '24px "VM Font Probe"';
        var initial = !set.has(good) && set === document.fonts && set.add(good) === set
                   && set.has(good) && good.status === 'unloaded'
                   && !set.check(font, 'PROBE') && set.check(font, 'lower');
        var loaded = good.loaded;
        var match = set.load(font, 'PROBE');
        var starting = good.status === 'loading' && set.status === 'loading' && good.load() === loaded;
        Promise.all([match, loaded, bad.load().then(
            () => 'unexpected success', error => error.name
        )]).then(([faces, face, reason]) => {
            var ok = initial && starting && faces.length === 1 && faces[0] === good && face === good
                  && good.status === 'loaded' && bad.status === 'error' && reason === 'NetworkError'
                  && set.check(font, 'PROBE') && set.status === 'loaded';
            document.title = ok ? 'loaded' : 'wrong|' + [initial, starting, faces.length, good.status, bad.status, reason].join(',');
        });
        document.addEventListener('keydown', function(e) {
            if (e.key === 'x') document.title = set.delete(good) && !set.has(good) && good.status === 'loaded'
                ? 'removed' : 'wrong removal';
        });
        </script>"""
    let wait (task: Threading.Tasks.Task<'T>) = task.WaitAsync(TimeSpan.FromSeconds 7.).GetAwaiter().GetResult()
    let url = "https://example.invalid/font-list/"
    let response name bytes : App.EngineVmInputs.ResourceResponse =
        { Status = 200; Bytes = bytes; ContentType = Some "font/ttf"; EffectiveUrl = url + name }
    let face (frame: App.EngineVm.Frame) =
        frame.Ops
        |> List.tryPick (function Browser.DrawOp.DrawGlyphs(_, _, handle, _, _, _, "PROBE") -> Some handle | _ -> None)
        |> Option.defaultWith (fun () -> failwith "Font probe emitted no glyph run")
    try
        let bytes = IO.File.ReadAllBytes(IO.Path.Combine(AppContext.BaseDirectory, "NotoSans-Regular.ttf"))
        let inputs =
            App.EngineVmInputs.ReplayInputs(0L,
                [url + "broken.ttf", response "broken.ttf" [|0uy; 1uy; 2uy; 3uy|]
                 url + "real.ttf", response "real.ttf" bytes])
        use doc = App.EngineDocumentSession.Session.StartAsync(url, html, 220., 100., 1., inputs = inputs) |> wait
        let loaded = doc.PumpFrameAsync(220., 100., 1., 0., 0.) |> wait
        if loaded.Title <> "loaded" then failwithf "Font load did not fulfill and reject as expected: %s" loaded.Title
        let _, removed = doc.InputFrameAsync(Browser.VmWire.KeyDown("x", false, false), 220., 100., 1., 0., 0.) |> wait
        match removed with
        | Some frame when frame.Title = "removed" && face frame <> face loaded -> ()
        | _ -> failwith "Deleting the loaded font did not remove its face from paint"

        // Batch 61: real Source Sans Pro Web (.woff2 with cmap Format 12 + Format 4, BASE, GPOS Type 9, GSUB 1/4/6)
        // with USA @font-face descriptors (weight 300 missing + weight 400 present + duplicate URL across rules).
        let sourceSansWoff2 =
            Convert.FromBase64String(
                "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")
        let usaUrl = "https://example.invalid/usa-font-probe/"
        let usaHtml = """<!doctype html><html><head><style>
            @font-face{font-family:"Source Sans Pro Web";font-style:normal;font-weight:300;font-display:fallback;src:url(sourcesanspro-light-webfont.woff2)format("woff2")}
            @font-face{font-family:"Source Sans Pro Web";font-style:normal;font-weight:400;font-display:fallback;src:url(sourcesanspro-regular-webfont.woff2)format("woff2"),url(sourcesanspro-regular-webfont.ttf)format("truetype")}
            @font-face{font-family:"Source Sans Pro Web Dup";font-style:normal;font-weight:400;font-display:fallback;src:url(sourcesanspro-regular-webfont.woff2)format("woff2")}
            body{font-family:"Source Sans Pro Web",Helvetica Neue,Helvetica,Roboto,Arial,sans-serif;font-size:24px}
            .dup{font-family:"Source Sans Pro Web Dup",sans-serif}
            .fb{font-family:"Missing Fallback Probe",sans-serif}
            </style></head><body><p>government</p><p class="dup">programs</p><p class="fb">fallback</p></body></html>"""
        let usaInputs =
            App.EngineVmInputs.ReplayInputs(0L,
                [usaUrl + "sourcesanspro-light-webfont.woff2",
                 { Status = 404; Bytes = [||]; ContentType = Some "text/plain"; EffectiveUrl = usaUrl + "sourcesanspro-light-webfont.woff2" }
                 usaUrl + "sourcesanspro-regular-webfont.woff2",
                 { Status = 200; Bytes = sourceSansWoff2; ContentType = Some "font/woff2"; EffectiveUrl = usaUrl + "sourcesanspro-regular-webfont.woff2" }])
        App.EngineAttribution.parent.Take() |> ignore
        let usaFrame, buckets =
            use usaDoc = App.EngineDocumentSession.Session.StartAsync(usaUrl, usaHtml, 390., 200., 1., inputs = usaInputs) |> wait
            let _ = usaDoc.PumpFrameAsync(390., 200., 1., 0., 0.) |> wait
            let f2 = usaDoc.PumpFrameAsync(390., 200., 1., 0., 0.) |> wait
            f2, App.EngineAttribution.parent.Take()
        let loadFontFaceCount =
            buckets
            |> Array.tryFind (fun b -> b.Name = "native.query.load-font-face")
            |> Option.map (fun b -> b.Count)
            |> Option.defaultValue 0L
        let loadFontBatchCount =
            buckets
            |> Array.tryFind (fun b -> b.Name = "native.query.load-font-faces-batch")
            |> Option.map (fun b -> b.Count)
            |> Option.defaultValue 0L
        if loadFontBatchCount <> 1L || loadFontFaceCount <> 0L then
            failwithf "Expected 1 batched load-font-faces-batch query and 0 single load-font-face queries (deduped across 3 @font-face rules and 2 frames), got batch=%d single=%d" loadFontBatchCount loadFontFaceCount
        let runFor text =
            usaFrame.Ops
            |> List.tryPick (function Browser.DrawOp.DrawGlyphs(gids, _, handle, _, _, _, t) when t = text -> Some(handle, gids) | _ -> None)
            |> Option.defaultWith (fun () -> failwithf "Missing DrawGlyphs run for %s" text)
        let govHandle, govGids = runFor "government"
        let dupHandle, dupGids = runFor "programs"
        let fbHandle, _ = runFor "fallback"
        let expectedBytes =
            Browser.FontCache.faceForBytes (usaUrl + "sourcesanspro-regular-webfont.woff2") sourceSansWoff2
            |> Option.bind Browser.FontCache.bytesOf
            |> Option.defaultWith (fun () -> failwith "Host FontCache failed to decode sourcesanspro-regular-webfont.woff2")
        let govBytes = Browser.FontCache.bytesOf govHandle
        if govHandle = fbHandle || govBytes.IsNone || not (System.Linq.Enumerable.SequenceEqual(govBytes.Value, expectedBytes)) then
            failwithf "Source Sans Pro Web did not resolve to decoded webfont bytes (got gov=%d fb=%d)" govHandle fbHandle
        if dupHandle <> govHandle then
            failwithf "Duplicate @font-face rule resolved to %d instead of %d" dupHandle govHandle
        if govGids.Length = 0 || int govGids.[0] <> 34 || dupGids.Length < 4 || int dupGids.[3] <> 34 then
            failwithf "Expected double-story 'g' glyph ID 34 > 0 in Source Sans Pro Web, got gov.[0]=%d dup.[3]=%d"
                (if govGids.Length > 0 then int govGids.[0] else -1)
                (if dupGids.Length > 3 then int dupGids.[3] else -1)

        printfn "PASS engine-vm font loading: source fallback, rejection, CSS registration and removal"
        true
    with ex ->
        eprintfn "FAIL engine-vm font loading: %O" ex
        false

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
        let scroller = openDocument """<!doctype html><title>geometry</title><style>
            body{margin:0;height:500px} #scroll{width:100px;height:60px;overflow:auto;transform:translate(7px,5px)}
            a{display:block;height:60px} #pin{position:fixed;left:180px;top:9px;width:1px;height:1px}
            </style><div id=scroll><a href=/top>top</a><a id=bottom href=/bottom>bottom</a></div><div id=pin></div>
            <div><span id=edges style="padding:0 4px"><i style="display:inline-block;width:40px;height:10px"></i></span></div>
            <script>
            var bottomLink=document.getElementById('bottom'), samples=[], clipped=-1;
            function record(entries) { if (entries.length) clipped=entries[entries.length-1].intersectionRect.height; }
            var observer=new IntersectionObserver(record, {threshold:[0,0.5,1]}); observer.observe(bottomLink);
            document.addEventListener('keydown', function(e) {
                record(observer.takeRecords());
                var r=bottomLink.getBoundingClientRect(), pin=document.getElementById('pin').getBoundingClientRect();
                var edges=document.getElementById('edges').getBoundingClientRect();
                samples.push([r.left,r.top,pin.top,edges.width,clipped].join(','));
                if (e.key==='s') {
                    bottomLink.style.height='24px';
                    samples.push(bottomLink.getBoundingClientRect().height);
                    document.title=samples.join('|');
                }
            });</script>"""
        try
            scroller.Tick(300.0, 200.0, 1.0, 0.0, 0.0) |> ignore
            let sample key = scroller.Input(Browser.VmWire.KeyDown(key, false, false)) |> ignore
            sample "x"
            check "initial scrollport hit" "https://example.invalid/top"
                (scroller.Input(Browser.VmWire.LinkAt(20.0, 20.0))).HoveredLink
            check "wheel scrolls inner scrollport" true
                (scroller.Input(Browser.VmWire.Wheel(20.0, 20.0, 0.0, 60.0))).Handled
            // Script sees the wheel offset before the next frame/observer sample.
            sample "x"
            scroller.Tick(300.0, 200.0, 1.0, 0.0, 0.0) |> ignore
            check "hit follows inner scroll" "https://example.invalid/bottom"
                (scroller.Input(Browser.VmWire.LinkAt(20.0, 20.0))).HoveredLink
            check "wheel chains at scroll boundary" false
                (scroller.Input(Browser.VmWire.Wheel(20.0, 20.0, 0.0, 60.0))).Handled
            scroller.Tick(300.0, 200.0, 1.0, 0.0, 30.0) |> ignore
            sample "s"
            check "rects and observer clips track both scrolls, fixed boxes, inline fragments and synchronous mutation"
                "7,65,9,48,0|7,5,9,48,0|7,-25,9,48,35|24" (scroller.Tick(300.0, 200.0, 1.0, 0.0, 30.0)).Title
        finally scroller.Dispose()
        let dropdown = openDocument """<!doctype html><style>
            body { margin: 0; } button { display: block; width: 100px; height: 30px; }
            </style><button data-menu="first">First</button><button data-menu="second">Second</button>
            <div id="first" hidden><a href="/first">First link</a></div>
            <div id="second" hidden><a href="/second">Second link</a></div>
            <script>
            const controls = {length: 0};
            Array.prototype.push.apply(controls, document.querySelectorAll('button'));
            for (let i = 0; i < controls.length; i++) {
                controls[i].addEventListener('click', function () {
                    document.getElementById(this.getAttribute('data-menu')).removeAttribute('hidden');
                });
            }
            document.addEventListener('keyup', function (event) {
                if (event instanceof KeyboardEvent && event.key === 'Escape' && event.target === controls[1]) {
                    document.getElementById('second').setAttribute('hidden', '');
                }
            });
            </script>"""
        try
            dropdown.Tick(300.0, 200.0, 1.0, 0.0, 0.0) |> ignore
            let menuLink () = (dropdown.Input(Browser.VmWire.LinkAt(18.0, 68.0))).HoveredLink
            check "a hidden menu is not clickable" "" (menuLink ())
            dropdown.Input(Browser.VmWire.PointerDown(30.0, 45.0)) |> ignore
            dropdown.Input(Browser.VmWire.PointerUp(30.0, 45.0)) |> ignore
            dropdown.Tick(300.0, 200.0, 1.0, 0.0, 0.0) |> ignore
            check "listeners installed through NodeList push/apply reveal the clicked menu"
                "https://example.invalid/second" (menuLink ())
            dropdown.Input(Browser.VmWire.KeyDown("Escape", false, false)) |> ignore
            check "pressing Escape leaves the menu open until release"
                "https://example.invalid/second" (menuLink ())
            let released = dropdown.Input(Browser.VmWire.KeyUp("Escape", false, false))
            check "bubbling key release from the focused control invalidates layout" true released.LayoutDirty
            dropdown.Tick(300.0, 200.0, 1.0, 0.0, 0.0) |> ignore
            check "Escape release hides the menu" "" (menuLink ())
        finally dropdown.Dispose()
        let rotated = openDocument """<!doctype html><title>collapsed</title><style>
            html{height:100%;overflow-x:hidden} body{margin:0}
            section{position:relative;width:250px;height:200px}
            a{position:absolute;right:20px;bottom:0;width:100px;height:20px;z-index:2;
                transform:rotate(90deg);transform-origin:top right}
            </style><div style="height:500px"></div><section><a id=toggle>toggle</a></section>
            <script>var toggle=document.getElementById('toggle');
            toggle.addEventListener('click',function(){
                document.title=document.title==='collapsed'?'expanded':'collapsed';
            });</script>"""
        try
            let render () = rotated.Tick(300.0, 200.0, 1.0, 0.0, 500.0).Title
            let click x y =
                rotated.Input(Browser.VmWire.PointerDown(x, y)) |> ignore
                rotated.Input(Browser.VmWire.PointerUp(x, y)) |> ignore
                render ()
            render () |> ignore
            check "scrolled corner-origin rotation receives clicks through root overflow" "expanded" (click 220.0 100.0)
            check "point inside center-origin rotation misses the control" "expanded" (click 180.0 180.0)
            check "same painted control receives the second click" "collapsed" (click 220.0 100.0)
        finally rotated.Dispose()
        let update = openDocument """<title>initial</title><p id="counter">server<!--boundary--></p><script>
            document.addEventListener('keydown', () => Promise.resolve().then(() => {
                const p = document.getElementById('counter'), text = p.firstChild, comment = p.lastChild;
                const before = [text.nodeValue, comment.data, p.nodeValue === null];
                p.nodeValue = 'ignored';
                text.nodeValue = 1; comment.data = 'after';
                document.title = before.concat([p.textContent, text.data, comment.nodeValue]).join('|');
            }));
            </script>"""
        try
            update.Tick(300.0, 200.0, 1.0, 0.0, 0.0) |> ignore
            let change = update.Input(Browser.VmWire.KeyDown("x", false, false))
            check "input microtask schedules its changed frame" true change.LayoutDirty
            check "hydrated text and comments share underlying character data" "server|boundary|true|1|1|after"
                (update.Tick(300.0, 200.0, 1.0, 0.0, 0.0)).Title
        finally update.Dispose()
        printfn "PASS engine-vm interaction: hover, focus order, blur, link release, viewport/fixed hits, fragment scroll, world isolation"
    finally first.Dispose()

/// The document remains unready while an HTTP image response is held, then its
/// decoded dimensions, paint and load events arrive together on either drive order.
let private runDelayedImage () =
    let check name expected actual =
        if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
    let pngPath =
        System.IO.Path.Combine(System.AppContext.BaseDirectory, "..", "..", "..", "..",
                               "tests", "rendering", "picture-srcset", "red-1x.png")
    let jpegPath =
        System.IO.Path.Combine(System.AppContext.BaseDirectory, "test-images", "thumb-480x360.jpg")
    // The headed browser starts these workers at startup. This standalone VM test
    // must do the same before asking ImageLoader to queue an asynchronous decode.
    Platform.ImageDecode.init ignore
    let runOrdering pumpFirst pumpBeforeAnyFrame imagePath contentType cacheControl bitmapSize =
        let image = System.IO.File.ReadAllBytes imagePath
        let reference =
            match Platform.ImageDecode.decodeBytesToFramebuffer image with
            | Ok bitmap -> bitmap
            | Error reason -> failwithf "Delayed-image fixture cannot be decoded: %s" reason
        let imageWidth, imageHeight = bitmapSize
        let loadedTitle = sprintf "1|0|1|%dx%d|%dx%d|false|true" imageWidth imageHeight imageWidth imageHeight
        use listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
        listener.Start()
        let port = (listener.LocalEndpoint :?> System.Net.IPEndPoint).Port
        let imagePath = sprintf "/image-%s%s" (System.Guid.NewGuid().ToString("N")) (System.IO.Path.GetExtension imagePath)
        use stop = new System.Threading.CancellationTokenSource()
        let requested = System.Threading.Tasks.TaskCompletionSource<unit>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
        let release = System.Threading.Tasks.TaskCompletionSource<unit>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
        let handlers = ResizeArray<System.Threading.Tasks.Task>()
        let requestCount = [| 0 |]
        let serve (client: System.Net.Sockets.TcpClient) = task {
            use client = client
            use stream = client.GetStream()
            use reader = new System.IO.StreamReader(stream, System.Text.Encoding.ASCII, false, 1024, true)
            let! requestLine = reader.ReadLineAsync(stop.Token)
            if requestLine <> sprintf "GET %s HTTP/1.1" imagePath then
                failwithf "Unexpected image request: %A" requestLine
            let mutable reading = true
            while reading do
                let! line = reader.ReadLineAsync(stop.Token)
                if isNull line then failwith "Unexpected image request EOF"
                reading <- line <> ""
            System.Threading.Interlocked.Increment(&requestCount.[0]) |> ignore
            let header = System.Text.Encoding.ASCII.GetBytes(
                sprintf "HTTP/1.1 200 OK\r\nContent-Type: %s\r\nContent-Length: %d\r\nCache-Control: %s\r\nConnection: close\r\n\r\n"
                    contentType image.Length cacheControl)
            do! stream.WriteAsync(header.AsMemory(), stop.Token)
            do! stream.FlushAsync(stop.Token)
            requested.TrySetResult(()) |> ignore
            do! release.Task.WaitAsync(stop.Token)
            do! stream.WriteAsync(image.AsMemory(), stop.Token)
            do! stream.FlushAsync(stop.Token)
        }
        let server = task {
            while not stop.IsCancellationRequested do
                let! client = listener.AcceptTcpClientAsync(stop.Token)
                handlers.Add(serve client)
        }
        let url = sprintf "http://127.0.0.1:%d/page.html" port
        let imageUrl = sprintf "http://127.0.0.1:%d%s" port imagePath
        let html = sprintf """<!doctype html><html><head><title>0|0|0|0x0|0x0|false|false</title></head><body><script>
            var loads=0, errors=0, windowLoads=0, natural='0x0', rect='0x0';
            var pendingComplete=true, loadedComplete=false;
            function report() {
                document.title=loads+'|'+errors+'|'+windowLoads+'|'+natural+'|'+rect+'|'+pendingComplete+'|'+loadedComplete;
            }
            window.addEventListener('load', function() { windowLoads++; report(); });
            var img=document.createElement('img');
            img.addEventListener('load', function() {
                loads++; natural=img.naturalWidth+'x'+img.naturalHeight;
                var r=img.getBoundingClientRect(); rect=r.width+'x'+r.height;
                loadedComplete=img.complete; report();
            });
            img.addEventListener('error', function() { errors++; report(); });
            img.src='%s'; document.body.appendChild(img);
            pendingComplete=img.complete; report();
            </script></body></html>""" imagePath
        let mutable document: App.EngineVm.Document option = None
        try
            let doc =
                match App.EngineVm.tryOpenDocument(url, html) with
                | Ok value -> value
                | Error reason -> failwithf "Delayed-image document refused: %s" reason
            document <- Some doc
            let mutable tickCount = 0
            let tick () =
                tickCount <- tickCount + 1
                doc.Tick(640.0, 480.0, 1.0, 0.0, 0.0)
            let drive () =
                if pumpFirst then
                    doc.Pump()
                    tick ()
                else
                    let frame = tick ()
                    doc.Pump()
                    frame
            let deadline = System.Diagnostics.Stopwatch.StartNew()
            while not requested.Task.IsCompleted && deadline.ElapsedMilliseconds < 10000L do
                if pumpBeforeAnyFrame then doc.Pump() else drive () |> ignore
                System.Threading.Thread.Sleep 1
            if not requested.Task.IsCompleted then failwith "Delayed image request deadline"
            requested.Task.GetAwaiter().GetResult()
            let painted (frame: App.EngineVm.Frame) =
                frame.Ops |> List.exists (function
                    | Browser.DrawOp.DrawImage(_, _, w, h, bitmap)
                    | Browser.DrawOp.DrawImageNearest(_, _, w, h, bitmap) ->
                        if w <> float imageWidth || h <> float imageHeight || (bitmap.W, bitmap.H) <> bitmapSize then false
                        else
                            let painted = Browser.ImageHandles.framebufferOf bitmap
                            let middle = (imageHeight / 2) * imageWidth + imageWidth / 2
                            painted.Px.Span.[middle] = reference.Px.Span.[middle]
                    | _ -> false)
            if not pumpBeforeAnyFrame then
                // The request can start during Pump after the last frame.
                drive () |> ignore
                let attributionWasEnabled = App.EngineAttribution.Child.enabled
                App.EngineAttribution.Child.enabled <- true
                App.EngineAttribution.Child.reset ()
                try
                    for _ in 1 .. 4 do
                        let frame = drive ()
                        check "pending image keeps frame unready" false frame.Ready
                        check "pending image has no events and complete is false" "0|0|0|0x0|0x0|false|false" frame.Title
                        check "pending image is not painted" false
                            (frame.Ops |> List.exists (function Browser.DrawOp.DrawImage _ | Browser.DrawOp.DrawImageNearest _ -> true | _ -> false))
                    let buckets = App.EngineAttribution.Child.take ()
                    let count name =
                        buckets |> Array.tryFind (fun bucket -> bucket.Name = name)
                        |> Option.map (fun bucket -> bucket.Count) |> Option.defaultValue 0L
                    check "held image reuses layout on four ticks" 4L (count "worker.vm.frame.layout-reuse")
                    check "held image does not relayout" 0L (count "worker.vm.frame.style-layout")
                    printfn "PASS held-image layout (%s): reuse=%d relayout=%d" (if pumpFirst then "pump-first" else "tick-first")
                        (count "worker.vm.frame.layout-reuse") (count "worker.vm.frame.style-layout")
                finally
                    App.EngineAttribution.Child.reset ()
                    App.EngineAttribution.Child.enabled <- attributionWasEnabled
            else
                check "pump-only image has not taken a frame" 0 tickCount
            release.TrySetResult(()) |> ignore
            let mutable decoded = Platform.ImageDecode.tryGetResult imageUrl
            while decoded.IsNone && deadline.ElapsedMilliseconds < 20000L do
                System.Threading.Thread.Sleep 1
                decoded <- Platform.ImageDecode.tryGetResult imageUrl
            match decoded with
            | Some (Ok bitmap) -> check "HTTP image decoder dimensions" bitmapSize (bitmap.W, bitmap.H)
            | Some (Error reason) -> failwithf "HTTP image decoder failed: %s" reason
            | None -> failwith "HTTP image decoder did not complete"
            let mutable frame =
                if pumpFirst then
                    doc.Pump()
                    if pumpBeforeAnyFrame then
                        check "pump-only completion precedes first frame" 0 tickCount
                    tick ()
                else
                    let first = tick ()
                    check "frame-first delivery paints decoded image at intrinsic size" true (painted first)
                    if first.Ready then
                        check "first ready frame has delivered load events and geometry"
                            loadedTitle first.Title
                    doc.Pump()
                    tick ()
            if pumpBeforeAnyFrame then
                check "pump-only first frame ready" true frame.Ready
                check "pump-only first frame callback geometry" loadedTitle frame.Title
                check "pump-only first frame paints intrinsic bitmap" true (painted frame)
            while not frame.Ready && deadline.ElapsedMilliseconds < 20000L do
                System.Threading.Thread.Sleep 1
                frame <- drive ()
            check "completed image frame ready" true frame.Ready
            check "image/window loads, onload natural and rect dimensions, complete timing" loadedTitle frame.Title
            check "completed image painted at intrinsic size" true (painted frame)
            for _ in 1 .. 4 do
                let stable = drive ()
                check "image remains ready" true stable.Ready
                check "image events and dimensions remain exactly once" loadedTitle stable.Title
                check "image remains painted" true (painted stable)
            check "successful image does not need a fallback HTTP request" 1
                (System.Threading.Volatile.Read(&requestCount.[0]))
        finally
            document |> Option.iter (fun doc -> doc.Dispose())
            stop.Cancel()
            listener.Stop()
            try server.WaitAsync(System.TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()
            with
            | :? System.OperationCanceledException -> ()
            | :? System.ObjectDisposedException when stop.IsCancellationRequested -> ()
            | :? System.Net.Sockets.SocketException when stop.IsCancellationRequested -> ()
            try
                System.Threading.Tasks.Task.WhenAll(handlers).WaitAsync(System.TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()
            with :? System.OperationCanceledException -> ()
    runOrdering false false pngPath "image/png" "public, max-age=60" (100, 60)
    runOrdering true false pngPath "image/png" "public, max-age=60" (100, 60)
    // Like a cold photo request, there is no reusable encoded body on disk.
    runOrdering true true jpegPath "image/jpeg" "no-store" (480, 360)

/// Measure only synchronous JS walks in the compiled DOM world. Document setup,
/// warmup, endpoint lookup, result checks and painting are outside the timer.
let runSiblingWalks () =
    let widths = [16; 64; 256]
    let markup width =
        let nodes = String.replicate (width / 4) "<i></i>t<!--c--><b></b>"
        sprintf "<div id='w%d'>%s</div>" width nodes
    let source = "<!doctype html><title>pending</title><body>" + (widths |> List.map markup |> String.concat "") + """
        <script>
        var width, first, last, reads;
        function selectWidth(w) {
            var parent = document.getElementById('w' + w);
            width = w; first = parent.firstChild; last = parent.lastChild;
        }
        function walk(forward, rounds) {
            var total = 0;
            for (var r = 0; r < rounds; ++r) {
                var n = forward ? first : last, count = 0;
                while (n !== null && count < width) {
                    n = forward ? n.nextSibling : n.previousSibling;
                    ++count;
                }
                if (count !== width || n !== null) return -1;
                total += count;
            }
            return total;
        }
        function linksOK() {
            var f = document.createDocumentFragment(), p = document.createElement('div');
            var a = document.createElement('i'), t = document.createTextNode('a'),
                c = document.createComment('b'), b = document.createElement('b');
            f.appendChild(t); f.appendChild(c); p.appendChild(a); p.appendChild(b);
            p.insertBefore(f, b);
            var all = p.childNodes, elements = p.children;
            if (f.firstChild !== null || a.previousSibling !== null || a.nextSibling !== t ||
                t.previousSibling !== a || t.nextSibling !== c || c.previousSibling !== t ||
                c.nextSibling !== b || b.previousSibling !== c || b.nextSibling !== null ||
                a.nextElementSibling !== b || b.previousElementSibling !== a) return false;
            f.appendChild(t); p.removeChild(c); p.insertBefore(b, a);
            if (t.previousSibling !== null || t.nextSibling !== null || c.previousSibling !== null ||
                c.nextSibling !== null || b.previousSibling !== null || b.nextSibling !== a ||
                a.previousSibling !== b || a.nextSibling !== null) return false;
            p.textContent = '';
            // childNodes and children are live (DOM): empty once the children are gone.
            return p.firstChild === null && a.previousSibling === null && b.nextSibling === null &&
                all.length === 0 && all[0] === undefined && elements.length === 0 && elements[0] === undefined;
        }
        document.title = linksOK() ? 'links-ok' : 'links-failed';
        </script></body>"""
    try
        App.EngineVm.configureVm()
        let doc =
            match App.EngineVm.tryOpenDocument("https://example.invalid/sibling-walk", source) with
            | Ok d -> d
            | Error why -> failwith why
        try
            let title () = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            let run js = doc.NavigateJavascript("javascript:" + js + ";void 0")
            let require expected =
                let actual = title ()
                if actual <> expected then failwithf "expected %s, got %s" expected actual
            require "links-ok"
            for width in widths do
                run (sprintf "selectWidth(%d)" width)
                for forward, getter in [ "true", "nextSibling"; "false", "previousSibling" ] do
                    run (sprintf "reads = walk(%s, 1); document.title = String(reads)" forward)
                    require (string width)
                    let rounds = 4
                    let command = sprintf "javascript:reads = walk(%s, %d);void 0" forward rounds
                    let clock = System.Diagnostics.Stopwatch.StartNew()
                    doc.NavigateJavascript command
                    clock.Stop()
                    run "document.title = String(reads)"
                    require (string (rounds * width))
                    printfn "sibling-walk getter=%s width=%d walks=%d reads=%d elapsedMs=%.3f" getter width rounds (rounds * width) clock.Elapsed.TotalMilliseconds
            true
        finally doc.Dispose()
    with ex ->
        eprintfn "FAIL engine-vm sibling walks: %s" ex.Message
        false

let private runResizeObserver () =
    let source = """<!doctype html><title>pending</title><style>
        #target { width:40px; height:20px; padding:2px 3px; border:1px solid; }
        </style><div id="target"></div><script>
        var target = document.getElementById('target'), messages = [];
        function record(label, entry) {
            var r = entry.contentRect, c = entry.contentBoxSize[0], b = entry.borderBoxSize[0];
            messages.push([label, entry.target === target, r.left, r.top, r.width, r.height,
                c.inlineSize, b.inlineSize, entry.devicePixelContentBoxSize[0].inlineSize].join(','));
            document.title = messages.join('|');
        }
        var content = new ResizeObserver(function(entries, observer) {
            record(this === observer && observer === content ? 'content' : 'wrong', entries[0]);
        });
        var border = new ResizeObserver(function(entries) { record('border', entries[0]); });
        content.observe(target);
        border.observe(target, {box:'border-box'});
        document.addEventListener('keydown', function(e) {
            if (e.key === 't') target.style.transform = 'scale(2)';
            if (e.key === 'p') target.style.paddingLeft = '8px';
            if (e.key === 'u') { content.unobserve(target); target.style.width = '50px'; }
            if (e.key === 'd') { border.disconnect(); target.style.width = '60px'; }
        });
        </script>"""
    match App.EngineVm.tryOpenDocument("https://example.invalid/resize-observer", source) with
    | Error why ->
        eprintfn "FAIL engine-vm resize observer: %s" why
        false
    | Ok doc ->
        try
            let tick () = (doc.Tick(400.0, 300.0, 2.0, 0.0, 0.0)).Title
            let key k =
                doc.Input(Browser.VmWire.KeyDown(k, false, false)) |> ignore
                tick ()
            let initial = tick ()
            let transformed = key "t"
            let padding = key "p"
            let unobserved = key "u"
            let disconnected = key "d"
            let expected = "content,true,3,2,40,20,40,48,80|border,true,3,2,40,20,40,48,80"
            let padded = expected + "|border,true,8,2,40,20,40,53,80"
            let remaining = padded + "|border,true,8,2,50,20,50,63,100"
            let ok = initial = expected && transformed = expected && padding = padded && unobserved = remaining && disconnected = remaining
            if ok then printfn "PASS engine-vm resize observer: observes the selected layout box until disconnected"
            else eprintfn "FAIL engine-vm resize observer: %A" [initial; transformed; padding; unobserved; disconnected]
            ok
        finally doc.Dispose()

let private runBatch50BrowserSpeedAndCompat () =
    // 1. Plain-object staticNodeList (querySelectorAll): indexing, non-enumerable length, NodeList prototype & iteration
    let qsaSource = """<!doctype html><title>pending</title>
        <div id="qsa"><i id="i1">a</i><i id="i2">b</i></div>
        <script>
        var all = document.querySelectorAll('#qsa i');
        var empty = document.querySelectorAll('.none');
        var lenDesc = Object.getOwnPropertyDescriptor(all, 'length');
        var fe = [];
        all.forEach(function (node, idx, list) { fe.push(idx + ':' + node.id + ':' + (list === all)); });
        var fof = [];
        for (var node of all) fof.push(node.id);
        var entries = Array.from(all.entries()).map(function (e) { return e[0] + ':' + e[1].id; }).join(',');
        var keys = Array.from(all.keys()).join(',');
        var values = Array.from(all.values()).map(function (n) { return n.id; }).join(',');
        var spread = [...all].map(function (n) { return n.id; }).join(',');
        var fromArr = Array.from(all, function (n) { return n.id; }).join(',');
        document.getElementById('i1').remove();
        document.title = [
            all instanceof NodeList,
            all.length,
            all[0].id,
            all[1].id,
            all[2] === undefined,
            lenDesc && lenDesc.enumerable === false && lenDesc.value === 2,
            Object.keys(all).join(','),
            all.item(0).id,
            all.item(1).id,
            all.item(9) === null,
            fe.join(','),
            fof.join(','),
            entries,
            keys,
            values,
            spread,
            fromArr,
            empty instanceof NodeList && empty.length === 0 && Object.keys(empty).length === 0 && empty.item(0) === null
        ].join('|');
        </script>"""
    let qsaOk =
        match App.EngineVm.tryOpenDocument("https://example.invalid/b50-qsa", qsaSource) with
        | Error why ->
            eprintfn "FAIL batch50 staticNodeList open: %s" why
            false
        | Ok doc ->
            try
                let title = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                let expected = "true|2|i1|i2|true|true|0,1|i1|i2|true|0:i1:true,1:i2:true|i1,i2|0:i1,1:i2|0,1|i1,i2|i1,i2|i1,i2|true"
                if title = expected then true
                else
                    eprintfn "FAIL batch50 staticNodeList: expected %s, got %s" expected title
                    false
            finally doc.Dispose()

    // 2. 3-heap BrowserTimerRuntime ordering, cancellation, rAF/idle & self-clearing interval
    let timerSource = """<!doctype html><title>pending</title><script>
        var log = [];
        var cRoot = setTimeout(function () { log.push('bad-root'); }, 0);
        var cMid = setTimeout(function () { log.push('bad-mid'); }, 15);
        setTimeout(function (a, b, c, d, e) {
            log.push(arguments.length === 5 && b === undefined && d === null ? a + c + e.n : 'bad-args');
        }, 30, 't', undefined, 3, null, { n: 0 });
        setTimeout(function () { log.push('t10a'); }, 10);
        setTimeout(function () { log.push('t10b'); }, 10);
        var rep = setInterval(function () { log.push('int10'); clearInterval(rep); }, 10);
        clearTimeout(cRoot);
        clearTimeout(cMid);
        requestAnimationFrame(function () { log.push('raf0'); });
        requestIdleCallback(function () { log.push('idle0'); });
        function publish() { document.title = log.join(','); }
        publish();
        </script>"""
    let timerOk =
        let clock = App.EngineVmInputs.ReplayInputs(0L, [])
        match App.EngineVm.Document.TryCreate("https://example.invalid/b50-timers", timerSource, 400.0, 300.0, 1.0, inputs = clock) with
        | Error why ->
            eprintfn "FAIL batch50 timers open: %s" why
            false
        | Ok doc ->
            try
                doc.Pump()
                let t0 = doc.EvaluateString("publish(); document.title")
                clock.AdvanceTo 10L
                doc.Pump()
                let t10 = doc.EvaluateString("publish(); document.title")
                clock.AdvanceTo 30L
                doc.Pump()
                let t30 = doc.EvaluateString("publish(); document.title")
                let ok =
                    t0 = "raf0,idle0"
                    && t10 = "raf0,idle0,t10a,t10b,int10"
                    && t30 = "raf0,idle0,t10a,t10b,int10,t30"
                if not ok then
                    eprintfn "FAIL batch50 timers: t0=%s t10=%s t30=%s" t0 t10 t30
                ok
            finally doc.Dispose()

    // 2b. Separate idleHeap priority: setTimeout(0), rAF, and markBrowserTask / IntersectionObserver run before non-timed-out requestIdleCallback
    let idlePrioritySource = """<!doctype html><title>pending</title>
        <div id="obs" style="width:20px;height:20px"></div>
        <script>
        var log = [];
        requestIdleCallback(function (d) {
            var rem = d.timeRemaining();
            log.push('idle:' + d.didTimeout + ':' + (rem >= 0 && rem <= 50));
        });
        requestIdleCallback(function (d) {
            log.push('idleZero:' + d.didTimeout);
        }, { timeout: 0 });
        setTimeout(function () { log.push('t0'); }, 0);
        requestAnimationFrame(function () { log.push('raf'); });
        new IntersectionObserver(function (entries) {
            if (entries.length > 0) log.push('io');
        }).observe(document.getElementById('obs'));
        function publish() { document.title = log.join(','); }
        </script>"""
    let idlePriorityOk =
        let clock = App.EngineVmInputs.ReplayInputs(0L, [])
        match App.EngineVm.Document.TryCreate("https://example.invalid/b65-idle-priority", idlePrioritySource, 400.0, 300.0, 1.0, inputs = clock) with
        | Error why ->
            eprintfn "FAIL batch65 idle priority open: %s" why
            false
        | Ok doc ->
            try
                doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                doc.Pump()
                let actual = doc.EvaluateString("publish(); document.title")
                let expected = "raf,t0,io,idle:false:true,idleZero:false"
                if actual = expected then true
                else
                    eprintfn "FAIL batch65 idle priority: expected %s, got %s" expected actual
                    false
            finally doc.Dispose()

    // 2c. requestIdleCallback timeout option: fires with didTimeout === true after 20ms and preempts later non-idle tasks; normal idle has didTimeout === false
    let idleTimeoutSource = """<!doctype html><title>pending</title><script>
        var log = [];
        requestIdleCallback(function (d) {
            var rem = d.timeRemaining();
            log.push('normal:' + d.didTimeout + ':' + (rem >= 0 && rem <= 50));
        });
        setTimeout(function () {
            log.push('t20');
            setTimeout(function () { log.push('t20followup'); }, 0);
            requestIdleCallback(function (d) {
                log.push('lateIdle:' + d.didTimeout);
            });
        }, 20);
        requestIdleCallback(function (d) {
            var rem = d.timeRemaining();
            log.push('timeout20:' + d.didTimeout + ':' + (rem >= 0 && rem <= 50));
        }, { timeout: 20 });
        function publish() { document.title = log.join(','); }
        publish();
        </script>"""
    let idleTimeoutOk =
        let clock = App.EngineVmInputs.ReplayInputs(0L, [])
        match App.EngineVm.Document.TryCreate("https://example.invalid/b65-idle-timeout", idleTimeoutSource, 400.0, 300.0, 1.0, inputs = clock) with
        | Error why ->
            eprintfn "FAIL batch65 idle timeout open: %s" why
            false
        | Ok doc ->
            try
                doc.Pump()
                let t0 = doc.EvaluateString("publish(); document.title")
                clock.AdvanceTo 20L
                doc.Pump()
                let t20 = doc.EvaluateString("publish(); document.title")
                let ok =
                    t0 = "normal:false:true"
                    && t20 = "normal:false:true,t20,timeout20:true:true,t20followup,lateIdle:false"
                if not ok then
                    eprintfn "FAIL batch65 idle timeout: t0=%s t20=%s" t0 t20
                ok
            finally doc.Dispose()

    // 3. ResizeObserver: re-observe inside callback defers cleanly without loop error; real shrink loop still fires error
    let roSource = """<!doctype html><title>pending</title>
        <div id="reobs" style="width:40px;height:20px"></div>
        <div id="shrink" style="width:80px;height:20px"></div>
        <script>
        var errs = [], reHits = 0, shrinkHits = 0;
        window.addEventListener('error', function (e) { errs.push(String(e.message || 'error')); });
        var el = document.getElementById('reobs');
        var ro = new ResizeObserver(function () {
            reHits++;
            if (reHits === 1) {
                ro.unobserve(el);
                ro.observe(el);
            }
        });
        ro.observe(el);
        window.__startShrink = function () {
            var s = document.getElementById('shrink');
            var ro2 = new ResizeObserver(function () {
                shrinkHits++;
                s.style.width = (80 - shrinkHits * 10) + 'px';
            });
            ro2.observe(s);
        };
        </script>"""
    let roOk =
        match App.EngineVm.tryOpenDocument("https://example.invalid/b50-ro", roSource) with
        | Error why ->
            eprintfn "FAIL batch50 resize observer open: %s" why
            false
        | Ok doc ->
            try
                doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                let after1 = doc.EvaluateString("reHits + '|' + errs.length")
                doc.Pump()
                doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                let after2 = doc.EvaluateString("reHits + '|' + errs.length")
                doc.EvaluateString("__startShrink(); ''") |> ignore
                doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                let afterShrink = doc.EvaluateString("errs.length + '|' + (errs[0] || '')")
                let ok =
                    after1 = "1|0"
                    && after2 = "2|0"
                    && afterShrink.StartsWith("1|ResizeObserver", System.StringComparison.Ordinal)
                if not ok then
                    eprintfn "FAIL batch50 resize observer: after1=%s after2=%s afterShrink=%s" after1 after2 afterShrink
                ok
            finally doc.Dispose()

    // 4. BROWSER_REPLAY_DATE_MS pins Date.now() and new Date()
    let prevReplay = System.Environment.GetEnvironmentVariable("BROWSER_REPLAY_DATE_MS")
    let replayMs = 1577836800000L
    let dateOk =
        try
            System.Environment.SetEnvironmentVariable("BROWSER_REPLAY_DATE_MS", string replayMs)
            let dateHtml = """<!doctype html><title>pending</title><script>
                var now = Date.now();
                document.title = new Date().getUTCFullYear() + '|' + (now >= 1577836800000 && now < 1577836860000);
                </script>"""
            match App.EngineVm.tryOpenDocument("https://example.invalid/b50-date", dateHtml) with
            | Error why ->
                eprintfn "FAIL batch50 replay date open: %s" why
                false
            | Ok doc ->
                try
                    let title = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                    if title = "2020|true" then true
                    else
                        eprintfn "FAIL batch50 replay date: got %s" title
                        false
                finally doc.Dispose()
        finally
            System.Environment.SetEnvironmentVariable("BROWSER_REPLAY_DATE_MS", prevReplay)

    let allOk = qsaOk && timerOk && idlePriorityOk && idleTimeoutOk && roOk && dateOk
    if allOk then printfn "PASS engine-vm batch50: staticNodeList, 3-heap timers, ResizeObserver re-observe, replay Date"
    allOk

let private runTextEditing () =
    let source = """<!doctype html><title>pending</title>
        <form><input id="single"><textarea id="multi"></textarea><button>Done</button></form>
        <script>
        var single = document.getElementById('single'), multi = document.getElementById('multi'), log = [];
        function record(message) { log.push(message); document.title = log.join('|'); }
        multi.value = 'YZ';
        multi.setSelectionRange(0, 1);
        document.addEventListener('keypress', function(e) {
            if (e.key === 'a') record('keypress:' + e.which + ':' + e.target.value);
        });
        document.addEventListener('beforeinput', function(e) {
            if (e.data === 'x') { e.preventDefault(); record('canceled:' + e.target.value); }
        });
        document.addEventListener('input', function(e) {
            var t = e.target;
            var data = e.data === null ? '' : e.data.split('\r\n').join('~');
            record([t.id,e.inputType,data,t.value.split('\n').join('/'),t.selectionStart,t.selectionEnd].join(':'));
        });
        document.addEventListener('change', function(e) {
            record('change:' + e.target.id + ':' + e.target.value.split('\n').join('/'));
        });
        document.querySelector('form').addEventListener('submit', function(e) { e.preventDefault(); record('submit'); });
        single.focus();
        </script>"""
    match App.EngineVm.tryOpenDocument("https://example.invalid/text-editing", source) with
    | Error why ->
        eprintfn "FAIL engine-vm text editing: %s" why
        false
    | Ok doc ->
        try
            doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
            let key k =
                doc.Input(Browser.VmWire.KeyDown(k, false, false)) |> ignore
                doc.Input(Browser.VmWire.KeyUp(k, false, false)) |> ignore
            for k in [ "a"; "x"; "Enter"; "Tab"; "b"; "Enter"; "Backspace" ] do key k
            doc.Input(Browser.VmWire.Paste "\r\nc") |> ignore
            key "Tab"
            let actual = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            let expected =
                "keypress:97:|single:insertText:a:a:1:1|canceled:a|change:single:a|submit|" +
                "multi:insertText:b:bZ:1:1|multi:insertLineBreak::b/Z:2:2|multi:deleteContentBackward::bZ:1:1|" +
                "multi:insertFromPaste:~c:b/cZ:3:3|change:multi:b/cZ"
            let ok = actual = expected
            if ok then printfn "PASS engine-vm text editing: single-line commit and multiline selection, keyboard and paste"
            else eprintfn "FAIL engine-vm text editing: got %A expected %A" actual expected
            ok
        finally doc.Dispose()

/// The DOM members bound from WebIDL in F# (engine/dom, docs/DOM-BINDINGS-DESIGN.md), each
/// against the value a browser gives. The page puts the mismatches in its title.
/// A page script's console output and its uncaught errors reach the host: inline and classic
/// scripts, a task (timer), and the DOM change a script made after logging.
let private runPageConsole () =
    let source = """<!doctype html><title>console</title><body><p id=p>before</p>
        <script>console.log('page-log', 1 + 2); console.warn('page-warn');</script>
        <script>document.getElementById('p').textContent = 'after'; throw new TypeError('page-boom');</script>
        <script>setTimeout(function () { console.log('timer-log'); null.x; }, 0);</script>
        <script>document.title = document.getElementById('p').textContent;</script></body>"""
    // As in the document worker: the page's console goes to the host's collection, not stdout.
    let previousSink = Js.Runtime.Context.consoleOutputSink
    Js.Runtime.Context.consoleOutputSink <- App.BrowserDomBridge.collectConsoleOutput
    let doc =
        match App.EngineVm.tryOpenDocument("https://example.invalid/console", source) with
        | Ok d -> d
        | Error why ->
            Js.Runtime.Context.consoleOutputSink <- previousSink
            failwith why
    try
        let title = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
        doc.Pump()
        doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
        let raw, _ = doc.TakeDiagnostics()
        let lines = App.EngineVm.presentConsoleLines false raw
        let expected =
            [ "page-log 3"; "page-warn"; "Uncaught TypeError: page-boom"; "timer-log"
              "Uncaught TypeError: Cannot read properties of null" ]
        let uncaught =
            raw |> List.choose (fun line ->
                match App.EngineVm.classifyConsoleLine line with
                | App.EngineVm.PageConsoleLine.Uncaught (url, message) -> Some (url + " " + message)
                | _ -> None)
        let ok =
            title = "after" && lines = expected
            && uncaught = [ "https://example.invalid/console TypeError: page-boom"
                            " TypeError: Cannot read properties of null" ]
        if ok then printfn "PASS engine-vm page console: console output and uncaught errors reach the host"
        else eprintfn "FAIL engine-vm page console: title=%s lines=%A uncaught=%A" title lines uncaught
        ok
    finally
        try doc.Dispose()
        finally Js.Runtime.Context.consoleOutputSink <- previousSink

/// HTML "report an exception" and unhandled rejections on the VM: an uncaught script error fires
/// an ErrorEvent at the window (message, filename, lineno, colno, error) and calls window.onerror
/// with five arguments; returning true cancels it and the host gets no report. A rejection no
/// handler takes by the end of the microtask checkpoint fires unhandledrejection (a
/// PromiseRejectionEvent, cancelable; not canceled, the host reports "(in promise)"); a handler
/// added later fires rejectionhandled.
let private runErrorEvents () =
    let url = "https://example.invalid/errors"
    let source = """<!doctype html><title>pending</title><body>
        <script>
        window.log = [];
        window.addEventListener('error', function (e) {
            log.push(['listener', e instanceof ErrorEvent, e.message, e.filename, e.lineno, e.colno,
                      e.error && e.error.message, e.cancelable, e.isTrusted].join(','));
        });
        window.onerror = function (msg, src, line, col, err) {
            log.push(['onerror', msg, src, line, col, err && err.message].join(','));
            return err && err.message === 'quiet';
        };
        window.addEventListener('unhandledrejection', function (e) {
            log.push(['unhandled', e instanceof PromiseRejectionEvent, e.reason, e.promise instanceof Promise, e.cancelable].join(','));
            if (e.reason === 'quiet') e.preventDefault();
        });
        window.addEventListener('rejectionhandled', function (e) {
            log.push(['handled', e.reason, e.cancelable].join(','));
            document.title = log.join('|');
        });
        </script>
        <script>throw new Error('loud');</script>
        <script>throw new Error('quiet');</script>
        <script>
        Promise.reject('quiet');
        window.late = Promise.reject('late');
        Promise.reject('caught-at-once').catch(function () {});
        var chained = Promise.reject('caught-in-a-job');
        Promise.resolve().then(function () { chained.catch(function () {}); });
        setTimeout(function () { window.late.catch(function () {}); }, 0);
        </script></body>"""
    let previousSink = Js.Runtime.Context.consoleOutputSink
    Js.Runtime.Context.consoleOutputSink <- App.BrowserDomBridge.collectConsoleOutput
    let doc =
        match App.EngineVm.tryOpenDocument(url, source) with
        | Ok d -> d
        | Error why ->
            Js.Runtime.Context.consoleOutputSink <- previousSink
            failwith why
    try
        doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
        doc.Pump()
        doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
        doc.Pump()
        let title = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
        let raw, _ = doc.TakeDiagnostics()
        let uncaught =
            raw |> List.choose (fun line ->
                match App.EngineVm.classifyConsoleLine line with
                | App.EngineVm.PageConsoleLine.Uncaught (source, message) -> Some (source + " " + message)
                | _ -> None)
        // lineno / colno: the throwing statement's line and column within its script
        // (from the error's stack; Events.reportException).
        let expectedTitle =
            String.concat "|" [
                sprintf "listener,true,Uncaught Error: loud,%s,1,1,loud,true,true" url
                sprintf "onerror,Uncaught Error: loud,%s,1,1,loud" url
                sprintf "listener,true,Uncaught Error: quiet,%s,1,1,quiet,true,true" url
                sprintf "onerror,Uncaught Error: quiet,%s,1,1,quiet" url
                "unhandled,true,quiet,true,true"
                "unhandled,true,late,true,true"
                "handled,late,false" ]
        let expectedUncaught = [ url + " Error: loud"; " (in promise) late" ]
        let ok = title = expectedTitle && uncaught = expectedUncaught
        if ok then printfn "PASS engine-vm error events: ErrorEvent, onerror, unhandledrejection, rejectionhandled"
        else eprintfn "FAIL engine-vm error events: title=%s uncaught=%A" title uncaught
        ok
    finally
        try doc.Dispose()
        finally Js.Runtime.Context.consoleOutputSink <- previousSink

/// WPT import-maps/data-driven (tests/wpt-import-maps, WPT commit d29e99be) against
/// engine/ImportMap.fs: each leaf parses its import map against importMapBaseURL and checks
/// expectedParsedImportMap (null: the parse throws) or resolves every specifier of
/// expectedResults against baseURL (null: a TypeError). Prints the pass count; passes when every
/// case passes.
let private runWptImportMaps () =
    let dir = IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tests", "wpt-import-maps")
    let mutable passed = 0
    let failures = ResizeArray<string>()
    let check name ok = if ok then passed <- passed + 1 else failures.Add name
    let entries (e: Text.Json.JsonElement) =
        if e.ValueKind = Text.Json.JsonValueKind.Object then
            [ for p in e.EnumerateObject() -> p.Name, p.Value ]
        else []
    let specifierMap (e: Text.Json.JsonElement) =
        entries e
        |> List.map (fun (k, v) -> k, (if v.ValueKind = Text.Json.JsonValueKind.String then Some (v.GetString()) else None))
        |> List.sort
    let rec run (name: string) (inherited: Map<string, Text.Json.JsonElement>) (node: Text.Json.JsonElement) =
        let props =
            entries node |> List.fold (fun (m: Map<string, Text.Json.JsonElement>) (k, v) -> if k = "tests" then m else Map.add k v m) inherited
        match node.TryGetProperty "tests" with
        | true, children ->
            for childName, child in entries children do run (name + ": " + childName) props child
        | _ ->
            let mapText =
                let m = props.["importMap"]
                if m.ValueKind = Text.Json.JsonValueKind.String then m.GetString() else m.GetRawText()
            let parsed = Browser.ImportMap.parse mapText (props.["importMapBaseURL"].GetString())
            match props.TryFind "expectedParsedImportMap" with
            | Some expected when expected.ValueKind = Text.Json.JsonValueKind.Null ->
                check (name + " (parse throws)") (Result.isError parsed)
            | Some expected ->
                match parsed with
                | Ok map ->
                    let imports = match expected.TryGetProperty "imports" with | true, i -> specifierMap i | _ -> []
                    let scopes =
                        match expected.TryGetProperty "scopes" with
                        | true, s -> entries s |> List.map (fun (k, v) -> k, specifierMap v) |> List.sort
                        | _ -> []
                    let actualScopes = map.Scopes |> List.map (fun (k, v) -> k, List.sort v) |> List.sort
                    check (sprintf "%s (parsed %A %A)" name map.Imports map.Scopes)
                        (List.sort map.Imports = imports && actualScopes = scopes)
                | Error e -> check (name + " (parse failed: " + e + ")") false
            | None -> ()
            match props.TryFind "expectedResults" with
            | Some results ->
                let baseUrl = props.["baseURL"].GetString()
                for specifier, expected in entries results do
                    let actual =
                        match parsed with
                        | Ok map -> Browser.ImportMap.resolveSpecifier map baseUrl specifier
                        | Error e -> Error e
                    let ok =
                        match actual with
                        | Ok url -> expected.ValueKind = Text.Json.JsonValueKind.String && expected.GetString() = url
                        | Error e -> expected.ValueKind = Text.Json.JsonValueKind.Null && e.StartsWith "TypeError"
                    check (sprintf "%s: %s -> %A" name specifier actual) ok
            | None -> ()
    let files = IO.Directory.GetFiles(dir, "*.json") |> Array.sort
    for file in files do
        use json = Text.Json.JsonDocument.Parse(IO.File.ReadAllText file)
        run (IO.Path.GetFileNameWithoutExtension file) Map.empty json.RootElement
    printfn "engine-vm wpt import maps: %d/%d (%d files)" passed (passed + failures.Count) files.Length
    if failures.Count = 0 && files.Length > 0 then
        printfn "PASS engine-vm wpt import maps"
        true
    else
        for failure in failures do eprintfn "FAIL engine-vm wpt import maps: %s" failure
        false

/// The URL Standard's web-platform-tests (tests/wpt-url, fetched from the web-platform-tests
/// repository: url/resources/*.json) through the VM's URL and URLSearchParams: every case of
/// urltestdata.json (as url-constructor.any.js), setters_tests.json (url-setters.any.js),
/// toascii.json and IdnaTestV2.json (the host of "https://<input>/x", as toascii.window.js and
/// IdnaTestV2.window.js, which skips the empty input). Prints the pass counts; passes when every
/// case passes.
let private runWptUrl () =
    let dir = IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tests", "wpt-url")
    let read (name: string) = IO.File.ReadAllText(IO.Path.Combine(dir, name))
    // Each data file, and each chunk of cases, is its own classic script: every script stays well
    // within the execution budget, also under GC stress.
    let chunk = 100
    let lengthOf (json: string) = (System.Text.Json.JsonDocument.Parse json).RootElement.GetArrayLength()
    let setterCount (json: string) =
        let root = (System.Text.Json.JsonDocument.Parse json).RootElement
        root.EnumerateObject() |> Seq.filter (fun p -> p.Name <> "comment") |> Seq.sumBy (fun p -> p.Value.GetArrayLength())
    let urltestdata, setters, toascii, idna =
        read "urltestdata.json", read "setters_tests.json", read "toascii.json", read "IdnaTestV2.json"
    let script (body: string) = "<script>\n" + body + "\n</script>\n"
    let chunks (name: string) (array: string) (check: string) (count: int) =
        [ for from in 0 .. chunk .. count - 1 ->
            script (sprintf "count('%s', %s.slice(%d, %d), %s);" name array from (from + chunk) check) ]
        |> String.concat ""
    let source =
        "<!doctype html><title>pending</title><body>\n"
        + script ("var urltestdata = " + urltestdata + ";")
        + script ("var setters = " + setters + ";")
        + script ("var toascii = " + toascii + ";")
        + script ("var idna = " + idna + ";")
        + script """
        var failures = [], counts = {}, order = [];
        function count(name, cases, check) {
            if (!(name in counts)) { counts[name] = { pass: 0, total: 0 }; order.push(name); }
            var n = counts[name];
            cases.forEach(function (c) {
                if (typeof c !== 'object') return;
                // As IdnaTestV2.window.js: an empty input cannot be tested through new URL().
                if (name === 'IdnaTestV2' && c.input === '') return;
                n.total++;
                var why;
                try { why = check(c); } catch (e) { why = 'threw ' + e; }
                if (why) { if (failures.length < 40) failures.push(name + ' ' + JSON.stringify(c.input) + ': ' + why); }
                else n.pass++;
            });
        }
        var props = ['href', 'origin', 'protocol', 'username', 'password', 'host', 'hostname', 'port', 'pathname', 'search', 'hash'];
        function urlCheck(c) {
            var url;
            try { url = c.base === null ? new URL(c.input) : new URL(c.input, c.base); }
            catch (e) { return c.failure && e instanceof TypeError ? '' : 'threw ' + e; }
            if (c.failure) return 'parsed ' + url.href;
            if (URL.canParse(c.input, c.base === null ? undefined : c.base) !== true) return 'canParse';
            for (var i = 0; i < props.length; i++) {
                var p = props[i];
                if (p in c && url[p] !== c[p]) return p + '=' + url[p] + ' want ' + c[p];
            }
            if ('searchParams' in c && url.searchParams.toString() !== c.searchParams) return 'searchParams=' + url.searchParams;
            if (String(url) !== url.href || url.toJSON() !== url.href) return 'stringifier';
            return '';
        }
        var setterCases = [];
        Object.keys(setters).forEach(function (attr) {
            if (attr === 'comment') return;
            setters[attr].forEach(function (c) { setterCases.push({ attr: attr, input: attr + ' ' + c.href + ' <- ' + c.new_value, c: c }); });
        });
        function setterCheck(s) {
            var url = new URL(s.c.href);
            url[s.attr] = s.c.new_value;
            for (var p in s.c.expected) if (url[p] !== s.c.expected[p]) return p + '=' + url[p] + ' want ' + s.c.expected[p];
            return '';
        }
        function hostCheck(c) {
            var url;
            try { url = new URL('https://' + c.input + '/x'); }
            catch (e) { return c.output === null ? '' : 'threw ' + e; }
            if (c.output === null) return 'parsed ' + url.host;
            return url.host === c.output && url.hostname === c.output && url.pathname === '/x' ? '' : 'host=' + url.host + ' want ' + c.output;
        }
        """
        + chunks "urltestdata" "urltestdata" "urlCheck" (lengthOf urltestdata)
        + chunks "setters" "setterCases" "setterCheck" (setterCount setters)
        + chunks "toascii" "toascii" "hostCheck" (lengthOf toascii)
        + chunks "IdnaTestV2" "idna" "hostCheck" (lengthOf idna)
        + script """
        var sp = new URLSearchParams('?a=1&b=2&a=3');
        sp.append('c', 'x y'); sp.delete('b'); sp.set('a', '\u00e9'); sp.sort();
        var u = new URL('https://h/p?z=1');
        u.searchParams.append('q', 'w');
        var iter = []; for (var kv of new URLSearchParams([['k', 'v'], ['k2', 'v2']])) iter.push(kv.join(':'));
        var params = [sp.toString(), sp.get('a'), sp.getAll('a').length, sp.has('c'), sp.size, u.href,
            new URLSearchParams({ x: '1', y: '2' }).toString(), iter.join(','), Array.from(sp.keys()).join(),
            Object.prototype.toString.call(sp.entries()), typeof webkitURL, URL.parse('nope') === null].join('|');
        var wantParams = 'a=%C3%A9&c=x+y|\u00e9|1|true|2|https://h/p?z=1&q=w|x=1&y=2|k:v,k2:v2|a,c|[object URLSearchParams Iterator]|function|true';
        if (params !== wantParams) failures.push('URLSearchParams: ' + params);
        var live = new URLSearchParams('a=1&b=2&b=3&c=4');
        var seen = [];
        live.forEach(function (value, key, target) {
            seen.push(key + value);
            if (key === 'a') {
                target.delete('b', '2');
                target.append('d', '5');
            } else if (key === 'b') {
                target.delete('a');
            }
        });
        if (seen.join() !== 'a1,b3,d5') failures.push('URLSearchParams live forEach: ' + seen);
        u.search = '?z=0&b=1&a=2&b=3';
        var entries = u.searchParams.entries(), values = u.searchParams.values();
        var steps = [entries.next().value.join('')];
        u.searchParams.sort();
        steps.push(entries.next().value.join(''), values.next().value);
        u.searchParams.set('b', '4');
        steps.push(values.next().value, entries.next().value.join(''));
        u.href = 'https://h/?p=5&q=6&r=7&s=8';
        steps.push(entries.next().value.join(''));
        u.search = '?t=9';
        steps.push(values.next().done);
        if (steps.join() !== 'z0,b1,2,4,z0,s8,true') failures.push('URLSearchParams live iterators: ' + steps);
        var many = new URLSearchParams(), total = 0, position = 0;
        for (var j = 0; j < 2048; ++j) many.append('k', String(j));
        many.forEach(function (v) { total += Number(v); });
        for (var v of many.values()) if (v === String(position)) ++position;
        if (total !== 2096128 || position !== 2048) failures.push('URLSearchParams traversal: ' + total + '/' + position);
        document.title = order.map(function (k) { return k + ' ' + counts[k].pass + '/' + counts[k].total; }).join(', ')
            + (failures.length ? ' || ' + failures.join(' || ') : '');
        """
        + "</body>"
    let doc =
        match App.EngineVm.tryOpenDocument("https://example.invalid/wpt-url", source) with
        | Ok d -> d
        | Error why -> failwith why
    try
        let mutable title = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
        let mutable ticks = 1
        while title = "pending" && ticks < 200 do
            doc.Pump()
            title <- (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            ticks <- ticks + 1
        let parts = title.Split(" || ")
        printfn "engine-vm WPT URL: %s" parts.[0]
        let counts = parts.[0].Split(", ")
        let allPass =
            counts.Length = 4
            && counts |> Array.forall (fun c ->
                let n = c.Substring(c.LastIndexOf ' ' + 1).Split('/')
                n.Length = 2 && n.[0] = n.[1])
        if allPass && parts.Length = 1 then
            printfn "PASS engine-vm WPT URL"
            true
        else
            for failure in parts |> Array.skip 1 do eprintfn "FAIL engine-vm WPT URL: %s" failure
            if parts.Length = 1 then eprintfn "FAIL engine-vm WPT URL: %s" title
            false
    finally doc.Dispose()

let runCanvas () =
    let source = """<!doctype html><title>pending</title><style>
        body{margin:0;background:white}canvas{display:block}
        </style><canvas id="target" width="64" height="48"></canvas><script>
        const surface = document.getElementById('target'), ctx = surface.getContext('2d');
        const tile = document.createElement('canvas'), layer = document.createElement('canvas');
        tile.width = tile.height = 16;
        layer.width = layer.height = 32;
        const ink = tile.getContext('2d'), offscreen = layer.getContext('2d');
        ink.translate(3, 4);
        ink.beginPath(); ink.rect(0, 0, 8, 8);
        // Path coordinates are fixed when appended, not by the transform at fill().
        ink.resetTransform();
        ink.fillStyle = '#ff0000'; ink.fill();
        offscreen.imageSmoothingEnabled = false;
        offscreen.drawImage(tile, 0, 0, 32, 32);
        ctx.drawImage(layer, 6, 8, 16, 16, 8, 8, 16, 16);
        function move() {
            ctx.clearRect(0, 0, surface.width, surface.height);
            ctx.drawImage(tile, 32, 20);
        }
        function resize() {
            ctx.save(); ctx.translate(5, 6); ctx.scale(2, 3);
            const matrix = ctx.getTransform();
            matrix.e = 7;
            if (matrix.m41 !== 7 || ctx.getTransform().e !== 5) throw new Error('transform snapshot');
            ctx.setTransform(matrix);
            if (ctx.getTransform().e !== 7 || ctx.getTransform().d !== 3) throw new Error('transform round trip');
            ctx.restore();
            if (!ctx.getTransform().isIdentity) throw new Error('transform restore');
            ctx.setLineDash([2, 3, 4]);
            ctx.save(); ctx.setLineDash([9, 10]); ctx.restore();
            if (ctx.getLineDash().join(',') !== '2,3,4,2,3,4') throw new Error('dash restore');
            ctx.font = '12px monospace';
            const small = ctx.measureText('Hello');
            ctx.font = '24px monospace';
            const large = ctx.measureText('Hello');
            if (!(large.width > small.width && large.actualBoundingBoxAscent > 0)) throw new Error('text metrics');
            ctx.save(); ctx.lineWidth = 7;
            surface.width = surface.width;
            ctx.restore();
            if (ctx.lineWidth !== 1 || ctx.getLineDash().length !== 0 || surface.getContext('2d') !== ctx)
                throw new Error('resize state and identity');
            document.title = 'resized';
        }
        function renderPaths() {
            const source = new Path2D('M2 2h20v20H2z M8 8h8v8H8z');
            const copy = new Path2D(source);
            source.rect(24, 2, 12, 12);
            ctx.beginPath(); ctx.rect(30, 28, 4, 4);
            ctx.fillStyle = '#ff0000';
            ctx.translate(4, 4); ctx.fill(copy, 'evenodd'); ctx.resetTransform();
            ctx.fill(); // Filling a Path2D does not replace the context's current path.
            const clip = new Path2D();
            clip.addPath(copy, {e: 34, f: 3});
            ctx.save(); ctx.clip(clip, 'evenodd');
            clip.rect(0, 0, 4, 4); // The active clip is already fixed.
            ctx.fillStyle = '#0000ff'; ctx.fillRect(0, 0, 64, 48); ctx.restore();
            const line = new Path2D();
            line.moveTo(3, 4); line.lineTo(16, 4);
            ctx.save(); ctx.translate(8, 34); ctx.strokeStyle = '#0000ff';
            ctx.lineWidth = 4; ctx.stroke(line); ctx.restore();
            ctx.fill(new Path2D('M48 36a5 5 0 1 0 10 0a5 5 0 1 0 -10 0z'));
            document.title = 'paths';
        }
        document.title = 'painted';
        </script>"""
    try
        App.EngineVm.configureVm()
        let doc =
            match App.EngineVm.tryOpenDocument("https://example.invalid/canvas-2d", source) with
            | Ok d -> d
            | Error why -> failwith why
        try
            let white = Rbt.Renderer.Types.Color.white
            let red = Rbt.Renderer.Types.Color.rgb 255uy 0uy 0uy
            let blue = Rbt.Renderer.Types.Color.rgb 0uy 0uy 255uy
            let assertFrame title points =
                let frame = doc.Tick(64.0, 48.0, 1.0, 0.0, 0.0)
                if frame.Title <> title then failwithf "expected canvas phase %s, got %s" title frame.Title
                let fb =
                    Rbt.Renderer.Scene.render (Rbt.Renderer.Raster.create()) 64 48
                        (Rbt.Renderer.Cmd.Clear white :: Browser.RendererBackend.translateAt frame.ScrollX frame.ScrollY frame.Ops)
                for x, y, color in points do
                    if not (ImageCompare.pixelMatches fb x y color 0) then
                        failwithf "canvas phase %s: unexpected pixel at (%d, %d)" title x y
            assertFrame "painted" [ 12, 12, red; 26, 12, white; 36, 26, white ]
            doc.NavigateJavascript("javascript:move();void 0")
            assertFrame "painted" [ 12, 12, white; 36, 26, red ]
            doc.NavigateJavascript("javascript:resize();void 0")
            assertFrame "resized" [ 12, 12, white; 36, 26, white ]
            doc.NavigateJavascript("javascript:renderPaths();void 0")
            assertFrame "paths"
                [ 8, 8, red; 16, 16, white; 30, 10, white; 31, 29, red
                  39, 8, blue; 46, 15, white; 2, 2, white; 17, 38, blue; 53, 36, red; 46, 36, white ]
            doc.NavigateJavascript("""javascript:(function(){
                const img = ctx.createImageData(64, 48);
                for (let i = 0; i < 64 * 48; i++) {
                    img.data[i * 4 + 0] = 17;
                    img.data[i * 4 + 1] = 136;
                    img.data[i * 4 + 2] = 221;
                    img.data[i * 4 + 3] = 255;
                }
                ctx.putImageData(img, 0, 0);
                const got = ctx.getImageData(10, 10, 1, 1);
                if (got.data[0] !== 17 || got.data[1] !== 136 || got.data[2] !== 221 || got.data[3] !== 255)
                    throw new Error('getImageData mismatch');
                document.title = surface.toDataURL('image/png');
            })();void 0""")
            let pngFrame = doc.Tick(64.0, 48.0, 1.0, 0.0, 0.0)
            let prefix = "data:image/png;base64,"
            if not (pngFrame.Title.StartsWith prefix) then
                failwithf "expected data:image/png;base64, URL, got %s" pngFrame.Title
            let pngBytes = System.Convert.FromBase64String(pngFrame.Title.Substring(prefix.Length))
            match Platform.ImageDecode.decodeBytesToFramebuffer pngBytes with
            | Error err -> failwithf "canvas toDataURL PNG decode failed: %s" err
            | Ok decoded ->
                if decoded.W <> 64 || decoded.H <> 48 then
                    failwithf "canvas toDataURL decoded dimensions %dx%d mismatch" decoded.W decoded.H
                let expectedColor = Rbt.Renderer.Types.Color.rgb 17uy 136uy 221uy
                if not (ImageCompare.pixelMatches decoded 10 10 expectedColor 0) then
                    failwith "canvas toDataURL decoded pixel mismatch"
            printfn "PASS engine-vm canvas bitmap, redraw, reset, and Path2D"
            true
        finally doc.Dispose()
    with ex ->
        eprintfn "FAIL engine-vm canvas bitmap, redraw, reset, and Path2D: %s" ex.Message
        false

let runWasmThreadsWorkers () =
    let source = """<!doctype html><title>pending</title><script>
        var failures = [];
        function assert(name, cond) { if (!cond) failures.push(name); }
        // 1. Main thread cannot block in Atomics.wait (canBlock = false).
        var probe = new Int32Array(new SharedArrayBuffer(16));
        var mainWaitThrew = false;
        try { Atomics.wait(probe, 0, 0, 1); } catch (e) { mainWaitThrew = (e && e.name === 'TypeError'); }
        assert('main-thread Atomics.wait TypeError', mainWaitThrew);

        // 2. SharedArrayBuffer + shared WebAssembly.Memory (initial=1, max=4 pages).
        var sab = new SharedArrayBuffer(64);
        var view = new Int32Array(sab);
        var mem = new WebAssembly.Memory({ initial: 1, maximum: 4, shared: true });
        assert('mem.buffer instanceof SharedArrayBuffer', mem.buffer instanceof SharedArrayBuffer);
        assert('mem.buffer tag', Object.prototype.toString.call(mem.buffer) === '[object SharedArrayBuffer]');

        // 3b. DOM globals blocking css-tricks, vue, techcrunch.
        assert('Highlight + CSS.highlights', typeof Highlight === 'function' && CSS.highlights && typeof CSS.highlights.set === 'function');
        var hl = new Highlight(document.createRange());
        CSS.highlights.set('code', hl);
        assert('Highlight size & get', CSS.highlights.get('code') === hl && hl.size === 1);
        var iframeEl = document.createElement('iframe');
        assert('iframe.sandbox present', 'sandbox' in iframeEl);
        assert('iframe.sandbox.supports', iframeEl.sandbox.supports('allow-scripts') === true && iframeEl.sandbox.supports('bogus') === false);
        var aEl = document.createElement('a');
        assert('a.relList.supports', aEl.relList && aEl.relList.supports('noopener') === true);
        assert('SVGAnimatedString global', typeof SVGAnimatedString === 'function');
        var cloned = structuredClone({ sab: sab, mem: mem });
        assert('structuredClone sab instanceof SharedArrayBuffer', cloned.sab instanceof SharedArrayBuffer);
        Atomics.store(new Int32Array(cloned.sab), 4, 321);
        assert('structuredClone sab aliases storage', Atomics.load(view, 4) === 321);

        var wasmBytes = new Uint8Array([
            0,97,115,109, 1,0,0,0,
            1,4, 1, 96,0,0,
            2,16, 1, 3,101,110,118, 6,109,101,109,111,114,121, 2, 3, 1, 4,
            3,2, 1, 0,
            7,7, 1, 3,105,110,99, 0,0,
            10,38, 1, 36,
              1, 1,127,
              2,64,
              3,64,
                32,0, 65,136,39, 79, 13,1,
                65,0, 65,1, 254,30,2,0, 26,
                32,0, 65,1, 106, 33,0,
                12,0,
              11,
              11,
              11
        ]);
        var bulkWasmBytes = new Uint8Array([
            0,97,115,109, 1,0,0,0,
            1,5, 1, 96,0,1,127,
            3,2, 1, 0,
            5,3, 1, 0,1,
            7,7, 1, 3,114,117,110, 0,0,
            12,1, 1,
            10,55, 1, 53, 0,
              65,16, 65,42, 65,4, 252,11,0,
              65,32, 65,16, 65,4, 252,10,0,0,
              68,0,0,0,162,148,26,109,66, 252,2, 65,1, 106,
              68,0,0,0,162,148,26,109,194, 252,2, 106,
              65,35, 45,0,0, 106,
              11,
            11,4, 1, 1,1,7
        ]);
        var add2WasmBytes = new Uint8Array([
            0,97,115,109, 1,0,0,0,
            1,7, 1, 96,2,127,127,1,127,
            3,2, 1, 0,
            7,8, 1, 4,97,100,100,50, 0,0,
            10,9, 1, 7, 0, 32,0, 32,1, 106, 11
        ]);
        var add2Inst = new WebAssembly.Instance(new WebAssembly.Module(add2WasmBytes));
        assert('wasm export 2-arg length & name', add2Inst.exports.add2.length === 2 && add2Inst.exports.add2.name === '0' && add2Inst.exports.add2(19, 23) === 42);
        var tblWasmBytes = new Uint8Array([
            0,97,115,109, 1,0,0,0,
            1,7, 1, 96,2,127,127,1,127,
            3,2, 1, 0,
            4,4, 1, 112, 0, 1,
            7,14, 2, 3,116,98,108, 1,0, 4,99,97,108,108, 0,0,
            10,13, 1, 11, 0, 32,0, 65,23, 32,1, 17,0,0, 11
        ]);
        var tblInst = new WebAssembly.Instance(new WebAssembly.Module(tblWasmBytes));
        var tbl = tblInst.exports.tbl;
        assert('wasm table grow', tbl.grow(1) === 1 && tbl.length === 2);
        var tblSetThrewType = false;
        try { tbl.set(1, function () { return 0; }); } catch (e) { tblSetThrewType = e instanceof TypeError; }
        assert('wasm table.set rejects plain JS function', tblSetThrewType);
        tbl.set(1, add2Inst.exports.add2);
        assert('wasm table.get cross-instance', tbl.get(1) === add2Inst.exports.add2);
        assert('wasm call_indirect cross-instance', tblInst.exports.call(19, 1) === 42);
        tbl.set(1, null);
        assert('wasm table.set null', tbl.get(1) === null);
        var divEl = document.createElement('div');
        assert('DOM Symbol.toStringTag', Object.prototype.toString.call(divEl) === '[object HTMLDivElement]' && Object.prototype.toString.call(document.createElement('dialog')) === '[object HTMLDialogElement]' && (Object.prototype.toString.call(document) === '[object Document]' || Object.prototype.toString.call(document) === '[object HTMLDocument]'));
        assert('Element.checkVisibility detached', divEl.checkVisibility() === false);
        document.documentElement.appendChild(divEl);
        assert('Element.checkVisibility connected', divEl.checkVisibility() === true);
        divEl.setAttribute('hidden', '');
        assert('HTMLElement.hidden getter true', divEl.hidden === true && divEl.checkVisibility() === false);
        divEl.hidden = false;
        assert('HTMLElement.hidden setter false', divEl.hidden === false && !divEl.hasAttribute('hidden') && divEl.checkVisibility() === true);
        divEl.hidden = 'until-found';
        assert('HTMLElement.hidden until-found', divEl.hidden === 'until-found' && divEl.getAttribute('hidden') === 'until-found');
        divEl.remove();

        var workerCode = [
            'importScripts("data:application/javascript,self.__imp=99;");',
            'self.onmessage = function (e) {',
            '  var d = e.data;',
            '  var qmRan = false; queueMicrotask(function () { qmRan = true; });',
            '  var perfOk = typeof performance === "object" && typeof performance.now === "function"',
            '    && typeof performance.timeOrigin === "number" && performance.now() >= 0;',
            '  var bulkInst = new WebAssembly.Instance(new WebAssembly.Module(d.bulkWasmBytes));',
            '  var bulkOk = bulkInst.exports.run() === 42 && bulkInst.exports.run.length === 0;',
            '  var sp = new URL("/a?b=1&a=2", "https://example.invalid/").searchParams;',
            '  var hdrs = new Headers({"X-Test": "1"});',
            '  var okApi = self.__imp === 99 && typeof fetch === "function" && typeof structuredClone === "function"',
            '    && sp.get("b") === "1" && sp.size === 2 && Array.from(sp.entries()).length === 2',
            '    && Array.from(hdrs.entries())[0][0] === "x-test"',
            '    && atob(btoa("hi")) === "hi" && crypto.randomUUID().length === 36',
            '    && navigator.hardwareConcurrency >= 1 && (self instanceof EventTarget)',
            '    && (structuredClone({ x: 7, s: d.sab }).s instanceof SharedArrayBuffer)',
            '    && perfOk && bulkOk && typeof queueMicrotask === "function";',
            '  var jsView = new Int32Array(d.sab);',
            '  var inst = new WebAssembly.Instance(new WebAssembly.Module(d.wasmBytes), { env: { memory: d.mem } });',
            '  inst.exports.inc();',
            '  for (var i = 0; i < 5000; i++) Atomics.add(jsView, 0, 1);',
            '  var replySab = new SharedArrayBuffer(16);',
            '  new Int32Array(replySab)[0] = 700 + d.workerId;',
            '  Atomics.add(jsView, 1, 1);',
            '  Promise.resolve().then(function () {',
            '    self.postMessage({ phase: "ready", workerId: d.workerId, okApi: okApi && qmRan });',
            '    var waitRes = Atomics.wait(jsView, 2, 0, 5000);',
            '    self.postMessage({ phase: "done", workerId: d.workerId, waitRes: waitRes, replySab: replySab });',
            '  });',
            '};'
        ].join('\n');
        var workerUrl = URL.createObjectURL(new Blob([workerCode], { type: 'application/javascript' }));
        var w1 = new Worker(workerUrl);
        var w2 = new Worker(workerUrl);
        var modUrl = URL.createObjectURL(new Blob(['export const v = 7;\nself.postMessage("mod:" + v);\n'], { type: 'application/javascript' }));
        var wm = new Worker(modUrl, { type: 'module' });
        window.__readyCount = 0;
        window.__doneCount = 0;
        window.__modMsg = '';
        window.__replyVals = [];
        window.__waitResults = [];
        function onWorkerError(e) { failures.push('worker error: ' + (e && e.message)); }
        w1.onerror = onWorkerError;
        w2.onerror = onWorkerError;
        wm.onerror = onWorkerError;
        wm.onmessage = function (e) { window.__modMsg = e.data; };
        function handleMsg(e) {
            var m = e.data;
            if (m.phase === 'ready') {
                assert('worker globals & importScripts #' + m.workerId, m.okApi === true);
                window.__readyCount++;
            } else if (m.phase === 'done') {
                window.__doneCount++;
                window.__waitResults.push(m.waitRes);
                window.__replyVals.push((m.replySab instanceof SharedArrayBuffer) ? new Int32Array(m.replySab)[0] : -1);
            }
        }
        w1.onmessage = handleMsg;
        w2.onmessage = handleMsg;
        w1.postMessage({ workerId: 1, sab: sab, mem: mem, wasmBytes: wasmBytes, bulkWasmBytes: bulkWasmBytes });
        w2.postMessage({ workerId: 2, sab: sab, mem: mem, wasmBytes: wasmBytes, bulkWasmBytes: bulkWasmBytes });
        window.__wakeWorkers = function () {
            Atomics.store(view, 2, 1);
            window.__notified = Atomics.notify(view, 2, 2);
        };
        window.__finishWasmWorkers = function () {
            assert('worker 1/2 count', window.__doneCount === 2);
            assert('wait results ok', window.__waitResults.join(',') === 'ok,ok');
            assert('js sab atomic total === 10000 (' + Atomics.load(view, 0) + ')', Atomics.load(view, 0) === 10000);
            assert('wasm mem atomic total === 10000 (' + Atomics.load(new Int32Array(mem.buffer), 0) + ')', Atomics.load(new Int32Array(mem.buffer), 0) === 10000);
            window.__replyVals.sort();
            assert('worker->doc SAB transfer', window.__replyVals.join(',') === '701,702');
            var beforeBuf = mem.buffer;
            var prevPages = mem.grow(1);
            assert('shared grow prevPages=1', prevPages === 1);
            assert('shared grow creates new mem.buffer wrapper', mem.buffer !== beforeBuf);
            assert('shared grow keeps prior buffer live and aliased', beforeBuf.byteLength > 0 && Atomics.load(new Int32Array(beforeBuf), 0) === 10000);
            assert('shared grow updates byteLength', mem.buffer.byteLength === 2 * 65536);
            assert('module worker message', window.__modMsg === 'mod:7');
            w1.terminate();
            w2.terminate();
            wm.terminate();
            URL.revokeObjectURL(workerUrl);
            URL.revokeObjectURL(modUrl);
            document.title = failures.length ? failures.join(' || ') : 'ok';
        };
        document.title = 'init';
        </script>"""
    try
        App.EngineVm.configureVm()
        let doc =
            match App.EngineVm.tryOpenDocument("https://example.invalid/wasm-threads", source) with
            | Ok d -> d
            | Error why -> failwith why
        try
            let sw = Diagnostics.Stopwatch.StartNew()
            while (doc.EvaluateString("String(window.__readyCount)") <> "2" || doc.EvaluateString("String(window.__modMsg)") <> "mod:7") && sw.ElapsedMilliseconds < 8000L do
                doc.Pump()
                Threading.Thread.Sleep 25
            if doc.EvaluateString("String(window.__readyCount)") <> "2" || doc.EvaluateString("String(window.__modMsg)") <> "mod:7" then
                let errs = doc.EvaluateString("failures.join(' || ')")
                failwithf "Workers never became ready (readyCount=%s, modMsg=%s, failures=%s)" (doc.EvaluateString("String(window.__readyCount)")) (doc.EvaluateString("String(window.__modMsg)")) errs
            Threading.Thread.Sleep 60
            doc.NavigateJavascript("javascript:window.__wakeWorkers();void 0")
            while doc.EvaluateString("String(window.__doneCount)") <> "2" && sw.ElapsedMilliseconds < 10000L do
                doc.Pump()
                Threading.Thread.Sleep 25
            doc.NavigateJavascript("javascript:window.__finishWasmWorkers();void 0")
            let title = (doc.Tick(200.0, 100.0, 1.0, 0.0, 0.0)).Title
            if title = "ok" then
                printfn "PASS engine-vm wasm threads + SharedArrayBuffer + 2 dedicated workers (10000+10000 atomic ops)"
                true
            else
                eprintfn "FAIL engine-vm wasm threads workers: %s" title
                false
        finally doc.Dispose()
    with ex ->
        eprintfn "FAIL engine-vm wasm threads workers: %O" ex
        false

let runCmdBufRoundTrip () =
    let html = """<!doctype html><title>DSL1 Roundtrip</title>
        <style>
          body { margin: 0; background: #f4f6f8; font: 14px sans-serif; color: #1a202c; }
          .card { margin: 16px; padding: 12px; background: #ffffff; border: 2px solid #336699; border-radius: 8px; box-shadow: 0 2px 4px rgba(0,0,0,0.2); }
          h1 { margin: 0 0 8px 0; font-size: 18px; color: #0d47a1; }
          p { margin: 0; line-height: 1.4; }
        </style>
        <body><div class="card"><h1>Hello DSL1</h1><p>Flat command buffer round-trip check.</p></div></body>"""
    let flatten (segments: ArraySegment<byte>[]) (total: int) =
        let buf = Array.zeroCreate<byte> total
        let mutable off = 0
        for seg in segments do
            if seg.Count > 0 then
                Buffer.BlockCopy(seg.Array, seg.Offset, buf, off, seg.Count)
                off <- off + seg.Count
        buf
    let resolveImage (_: int) : obj = null
    try
        App.EngineVm.configureVm()
        match App.EngineVm.tryOpenDocument("https://example.invalid/dsl1-a", html),
              App.EngineVm.tryOpenDocument("https://example.invalid/dsl1-b", html) with
        | Ok docCmd, Ok docLegacy ->
            try
                let cmdBytes = docCmd.TickCmdBufWithSegments(400.0, 300.0, 1.0, 0.0, 0.0, flatten)
                let legacyBytes = docLegacy.TickBytes(400.0, 300.0, 1.0, 0.0, 0.0)
                let legacyFrame = App.EngineVm.decodeFrame legacyBytes resolveImage
                match App.EngineVm.decodeCmdBufFrameSlice 0.0 0.0 cmdBytes 0 cmdBytes.Length with
                | Error why ->
                    eprintfn "FAIL engine-vm dsl1 roundtrip: decodeCmdBufFrameSlice failed: %s" why
                    false
                | Ok meta ->
                    let cmdOps = Browser.VmWire.decodeDrawOpsFromCmdBuf meta.CmdBuf resolveImage
                    let metaMatch =
                        meta.Title = legacyFrame.Title
                        && meta.Ready = legacyFrame.Ready
                        && meta.Background = legacyFrame.Background
                        && meta.ContentWidth = legacyFrame.ContentWidth
                        && meta.ContentHeight = legacyFrame.ContentHeight
                        && meta.ScrollbarWidth = legacyFrame.ScrollbarWidth
                        && meta.ScrollbarColor = legacyFrame.ScrollbarColor
                    let opsMatch = cmdOps = legacyFrame.Ops && not cmdOps.IsEmpty
                    let trCmd = Browser.RenderService.translateScrollableFromCmdBufWithPrev None 1.0 meta.CmdBuf resolveImage
                    let trLegacy = Browser.RenderService.translateScrollableWithPrev None 1.0 legacyFrame.Ops
                    let nCmd, imgCmd, layersCmd = Browser.RenderService.scrollableStats trCmd
                    let nLeg, imgLeg, layersLeg = Browser.RenderService.scrollableStats trLegacy
                    let trMatch =
                        nCmd = nLeg && imgCmd = imgLeg && layersCmd = layersLeg
                    if metaMatch && opsMatch && trMatch then
                        printfn "PASS engine-vm dsl1 roundtrip: %d ops, metadata + DrawOp + translateScrollable parity" cmdOps.Length
                        true
                    else
                        eprintfn "FAIL engine-vm dsl1 roundtrip: meta=%b ops=%b (%d vs %d) tr=%b (%d vs %d)"
                            metaMatch opsMatch cmdOps.Length legacyFrame.Ops.Length trMatch nCmd nLeg
                        false
            finally
                docCmd.Dispose()
                docLegacy.Dispose()
        | Error why, _ | _, Error why ->
            eprintfn "FAIL engine-vm dsl1 roundtrip: %s" why
            false
    with ex ->
        eprintfn "FAIL engine-vm dsl1 roundtrip: %O" ex
        false

let runWebRtcMediaLoopback () =
    let hasNonUniformPixels (fb: Rbt.Renderer.Types.Framebuffer) =
        let total = fb.W * fb.H
        if total <= 1 then false
        else
            let span = fb.Px.Span
            let first = span.[0]
            let mutable differs = false
            let mutable i = 1
            while not differs && i < total do
                if span.[i] <> first then differs <- true
                i <- i + 1
            differs
    let source = """<!doctype html><title>pending</title><body><video id="remote" autoplay muted style="width:320px;height:240px"></video>
        <script>
        window.__rtcMediaState = 'init';
        window.__rtcMediaError = '';
        window.__rtcRemoteNodeId = 0;
        window.__rtcMediaCleanup = function () {};
        (async function () {
          try {
            var v = document.getElementById('remote');
            window.__rtcRemoteNodeId = (typeof v.__browserNodeId === 'function') ? v.__browserNodeId() : 0;
            var stream = await navigator.mediaDevices.getUserMedia({
              video: { width: 320, height: 240, frameRate: 15 },
              audio: true,
              synthetic: true
            });
            if (!stream || stream.getVideoTracks().length < 1 || stream.getAudioTracks().length < 1) {
              throw new Error('missing synthetic A/V tracks');
            }
            var pc1 = new RTCPeerConnection({ iceServers: [] });
            var pc2 = new RTCPeerConnection({ iceServers: [] });
            var videoTransceiver = null;
            stream.getTracks().forEach(function (track) {
              var sender = pc1.addTrack(track, stream);
              if (track.kind === 'video' && typeof pc1.getTransceivers === 'function') {
                var tx = pc1.getTransceivers();
                for (var i = 0; i < tx.length; i++) {
                  if (tx[i].sender === sender) videoTransceiver = tx[i];
                }
              }
            });
            if (typeof RTCRtpSender !== 'undefined' && typeof RTCRtpSender.getCapabilities === 'function' && videoTransceiver && typeof videoTransceiver.setCodecPreferences === 'function') {
              var caps = RTCRtpSender.getCapabilities('video');
              if (caps && Array.isArray(caps.codecs)) {
                var vp9 = caps.codecs.filter(function (c) { return /vp9/i.test(c.mimeType || ''); });
                var vp8 = caps.codecs.filter(function (c) { return /vp8/i.test(c.mimeType || ''); });
                if (vp9.length > 0) videoTransceiver.setCodecPreferences(vp9.concat(vp8));
                else if (vp8.length > 0) videoTransceiver.setCodecPreferences(vp8);
              }
            }
            var gotText = '';
            var gotBin = '';
            var dc1 = pc1.createDataChannel('smoke', { ordered: true });
            pc1.onicecandidate = function (e) { if (e.candidate) pc2.addIceCandidate(e.candidate); };
            pc2.onicecandidate = function (e) { if (e.candidate) pc1.addIceCandidate(e.candidate); };
            pc2.ontrack = function (e) {
              if (e.streams && e.streams[0] && v.srcObject !== e.streams[0]) {
                v.srcObject = e.streams[0];
              }
            };
            pc2.ondatachannel = function (e) {
              var dc2 = e.channel;
              dc2.binaryType = 'arraybuffer';
              dc2.onmessage = function (m) {
                if (typeof m.data === 'string') dc2.send('ack:' + m.data);
                else if (m.data instanceof ArrayBuffer) gotBin = Array.prototype.join.call(new Uint8Array(m.data), ',');
              };
            };
            dc1.onopen = function () {
              dc1.send('ping');
              dc1.send(new Uint8Array([9, 8, 7]).buffer);
            };
            dc1.onmessage = function (m) { gotText = String(m.data); };
            window.__rtcMediaCleanup = function () {
              try { pc1.close(); } catch (_) {}
              try { pc2.close(); } catch (_) {}
              try { stream.getTracks().forEach(function (t) { t.stop(); }); } catch (_) {}
            };
            var offer = await pc1.createOffer();
            await pc1.setLocalDescription(offer);
            await pc2.setRemoteDescription(offer);
            var answer = await pc2.createAnswer();
            await pc2.setLocalDescription(answer);
            await pc1.setRemoteDescription(answer);
            window.__rtcMediaPollBusy = false;
            window.__rtcMediaCheck = function () {
              if (window.__rtcMediaPollBusy || window.__rtcMediaState !== 'negotiated') return;
              if (gotText !== 'ack:ping' || gotBin !== '9,8,7') return;
              window.__rtcMediaPollBusy = true;
              Promise.all([pc1.getStats(), pc2.getStats()]).then(function (pair) {
                var s1 = pair[0], s2 = pair[1];
                var audioSent = 0, videoSent = 0, audioRecv = 0, videoRecv = 0, framesDecoded = 0, hasDc = false;
                s1.forEach(function (entry) {
                  if (entry.type === 'outbound-rtp') {
                    var k = entry.kind || entry.mediaType || '';
                    if (k === 'audio') audioSent = Math.max(audioSent, entry.bytesSent || 0);
                    if (k === 'video') videoSent = Math.max(videoSent, entry.bytesSent || 0);
                  }
                  if (entry.type === 'data-channel' && entry.label === 'smoke') hasDc = true;
                });
                s2.forEach(function (entry) {
                  if (entry.type === 'inbound-rtp') {
                    var k = entry.kind || entry.mediaType || '';
                    if (k === 'audio') audioRecv = Math.max(audioRecv, entry.bytesReceived || 0);
                    if (k === 'video') {
                      videoRecv = Math.max(videoRecv, entry.bytesReceived || 0);
                      framesDecoded = Math.max(framesDecoded, entry.framesDecoded || 0);
                    }
                  }
                });
                if (hasDc && audioSent > 0 && videoSent > 0 && audioRecv > 0 && videoRecv > 0 && framesDecoded > 0) {
                  window.__rtcMediaState = 'ok';
                }
                window.__rtcMediaPollBusy = false;
              }).catch(function (e) {
                window.__rtcMediaError = String(e && e.stack ? e.stack : e);
                window.__rtcMediaState = 'fail';
                window.__rtcMediaPollBusy = false;
              });
            };
            window.__rtcMediaState = 'negotiated';
          } catch (e) {
            window.__rtcMediaError = String(e && e.stack ? e.stack : e);
            window.__rtcMediaState = 'fail';
          }
        })();
        </script></body>"""
    try
        App.EngineVm.configureVm()
        match App.EngineVm.tryOpenDocument("https://example.invalid/webrtc-media-loopback", source) with
        | Error why -> failwith why
        | Ok doc ->
            try
                let sw = Diagnostics.Stopwatch.StartNew()
                let mutable st = doc.EvaluateString("String(window.__rtcMediaState)")
                let mutable frameOk = false
                while (st <> "ok" || not frameOk) && st <> "fail" && sw.ElapsedMilliseconds < 12000L do
                    doc.Pump()
                    doc.Tick(320.0, 240.0, 1.0, 0.0, 0.0) |> ignore
                    if st = "negotiated" then
                        doc.EvaluateString("if (typeof window.__rtcMediaCheck === 'function') window.__rtcMediaCheck(); 'ok'") |> ignore
                    if st = "ok" then
                        let nodeId =
                            match Int32.TryParse(doc.EvaluateString("String(window.__rtcRemoteNodeId)")) with
                            | true, id -> id
                            | _ -> 0
                        if nodeId > 0 then
                            match Platform.VideoDecode.getFramebuffers() with
                            | Some fbs ->
                                match fbs.TryGetValue(nodeId) with
                                | true, fb when fb.W > 0 && fb.H > 0 && hasNonUniformPixels fb -> frameOk <- true
                                | _ -> ()
                            | None -> ()
                    if (st <> "ok" || not frameOk) && st <> "fail" then
                        Threading.Thread.Sleep 25
                    st <- doc.EvaluateString("String(window.__rtcMediaState)")
                if st = "ok" && frameOk then
                    printfn "PASS engine-vm webrtc media loopback: VP9/VP8 + Opus + DataChannel + srcObject non-uniform video frame"
                    true
                else
                    let err = doc.EvaluateString("String(window.__rtcMediaError)")
                    eprintfn "FAIL engine-vm webrtc media loopback: state=%s frameOk=%b error=%s" st frameOk err
                    false
            finally
                try doc.EvaluateString("window.__rtcMediaCleanup(); 'ok'") |> ignore with _ -> ()
                doc.Dispose()
    with ex ->
        eprintfn "FAIL engine-vm webrtc media loopback: %O" ex
        false

let runWebRtcLoopback () =
    let source = """<!doctype html><title>pending</title><body><video id="v" autoplay muted></video>
        <script>
        window.__rtcState = 'init';
        window.__rtcError = '';
        (async function () {
          try {
            var v = document.getElementById('v');
            if (v.srcObject !== null) throw new Error('expected initial srcObject === null');
            var stream = await navigator.mediaDevices.getUserMedia({ video: true, audio: false, synthetic: true });
            if (!stream || stream.getVideoTracks().length < 1) throw new Error('missing synthetic video track');
            v.srcObject = stream;
            if (v.srcObject !== stream) throw new Error('expected srcObject setter/getter round-trip');
            var devs = await navigator.mediaDevices.enumerateDevices();
            if (!Array.isArray(devs)) throw new Error('enumerateDevices did not return array');

            var pc1 = new RTCPeerConnection({ iceServers: [] });
            var pc2 = new RTCPeerConnection({ iceServers: [] });
            var gotTextFrom2 = '';
            var gotBinFrom1 = '';
            var dc1 = pc1.createDataChannel('loop', { ordered: true });
            var dc2Ref = null;

            pc1.onicecandidate = function (e) {
              if (e.candidate) pc2.addIceCandidate(e.candidate);
            };
            pc2.onicecandidate = function (e) {
              if (e.candidate) pc1.addIceCandidate(e.candidate);
            };
            pc2.ondatachannel = function (e) {
              dc2Ref = e.channel;
              dc2Ref.binaryType = 'arraybuffer';
              dc2Ref.onmessage = function (m) {
                if (typeof m.data === 'string') {
                  dc2Ref.send('ack:' + m.data);
                } else if (m.data instanceof ArrayBuffer) {
                  var u = new Uint8Array(m.data);
                  gotBinFrom1 = Array.prototype.join.call(u, ',');
                }
              };
            };
            dc1.onopen = function () {
              dc1.send('ping');
              dc1.send(new Uint8Array([9, 8, 7]).buffer);
            };
            dc1.onmessage = function (m) {
              gotTextFrom2 = String(m.data);
            };

            var offer = await pc1.createOffer();
            await pc1.setLocalDescription(offer);
            await pc2.setRemoteDescription(offer);
            var answer = await pc2.createAnswer();
            await pc2.setLocalDescription(answer);
            await pc1.setRemoteDescription(answer);

            window.__rtcWait = function () {
              if (gotTextFrom2 === 'ack:ping' && gotBinFrom1 === '9,8,7') {
                pc1.getStats().then(function (stats) {
                  var hasDc = false;
                  stats.forEach(function (entry) {
                    if (entry.type === 'data-channel' && entry.label === 'loop') hasDc = true;
                  });
                  if (!hasDc) {
                    window.__rtcError = 'missing data-channel stats';
                    window.__rtcState = 'fail';
                  } else {
                    pc1.close();
                    pc2.close();
                    stream.getTracks().forEach(function (t) { t.stop(); });
                    window.__rtcState = 'ok';
                  }
                });
              }
            };
            window.__rtcState = 'negotiated';
          } catch (e) {
            window.__rtcError = String(e && e.stack ? e.stack : e);
            window.__rtcState = 'fail';
          }
        })();
        </script></body>"""
    try
        App.EngineVm.configureVm()
        match App.EngineVm.tryOpenDocument("https://example.invalid/webrtc-loopback", source) with
        | Error why -> failwith why
        | Ok doc ->
            try
                let sw = Diagnostics.Stopwatch.StartNew()
                let mutable st = doc.EvaluateString("String(window.__rtcState)")
                while st <> "ok" && st <> "fail" && sw.ElapsedMilliseconds < 9000L do
                    doc.Pump()
                    if st = "negotiated" then
                        doc.EvaluateString("if (typeof window.__rtcWait === 'function') window.__rtcWait(); 'ok'") |> ignore
                    Threading.Thread.Sleep 20
                    st <- doc.EvaluateString("String(window.__rtcState)")
                if st = "ok" then
                    printfn "PASS engine-vm webrtc: RTCPeerConnection + RTCDataChannel (text+binary) + getStats + MediaDevices + srcObject"
                    true
                else
                    let err = doc.EvaluateString("String(window.__rtcError)")
                    eprintfn "FAIL engine-vm webrtc: state=%s error=%s" st err
                    false
            finally doc.Dispose()
    with ex ->
        eprintfn "FAIL engine-vm webrtc: %O" ex
        false

let runDomBindings () =
    let source = """<!doctype html><title>pending</title><body><div id=host><p id=a>A</p><!--c--><p id=b>B</p></div>
        <template id=tpl><x-t></x-t><span>s</span><script>window.tplRan = (window.tplRan || 0) + 1</script></template>
        <script>
        var failures = [];
        function t(name, expected, f) {
            var r;
            try { r = String(f()); } catch (e) { r = 'THROW ' + (e && e.name); }
            if (r !== expected) failures.push(name + ': got ' + r + ' expected ' + expected);
        }
        var host = document.getElementById('host'), a = document.getElementById('a'), b = document.getElementById('b');
        t('prototypes', 'function,function,function,true,true', function () { return [typeof Text, typeof CharacterData, typeof Comment,
            Object.getPrototypeOf(Text.prototype) === CharacterData.prototype, Object.getPrototypeOf(CharacterData.prototype) === Node.prototype].join(); });
        t('instanceof', 'true,true,true,true,false,[object Text],[object Comment]', function () {
            var x = document.createTextNode('x'), c = document.createComment('y');
            return [x instanceof Text, x instanceof CharacterData, x instanceof Node, c instanceof Comment, c instanceof Text, String(x), String(c)].join(); });
        t('constructors', 'hi,3,8,true,true', function () { var x = new Text('hi'), c = new Comment();
            return [x.data, x.nodeType, c.nodeType, c.data === '', x.ownerDocument === document].join(); });
        t('illegal constructor', 'THROW TypeError', function () { return new CharacterData(); });
        t('illegal invocation', 'THROW TypeError', function () { return Object.getOwnPropertyDescriptor(Node.prototype, 'nodeType').get.call({}); });
        t('constants', '1,8,4,3', function () { return [Node.ELEMENT_NODE, Node.prototype.COMMENT_NODE, a.DOCUMENT_POSITION_FOLLOWING, Text.TEXT_NODE].join(); });
        t('nodeName', 'P,#document-fragment,#document,#text,#comment', function () {
            return [a.nodeName, document.createDocumentFragment().nodeName, document.nodeName, a.firstChild.nodeName, host.childNodes[1].nodeName].join(); });
        t('DocumentFragment constructor and TreeWalker', '11,#document-fragment,1,true,TypeError,function,function,true,B', function () {
            var f = new DocumentFragment(); f.appendChild(document.createElement('i'));
            var callNoNew = ''; try { DocumentFragment(); } catch (e) { callNoNew = e.name; }
            var d = document.createElement('div'); d.innerHTML = '<span>A</span><b>B</b>';
            var w = document.createTreeWalker(d, NodeFilter.SHOW_ELEMENT, null, false);
            var e1 = w.nextNode(), e2 = TreeWalker.prototype.nextNode.call(w);
            return [f.nodeType, f.nodeName, f.childNodes.length, f instanceof DocumentFragment,
                    callNoNew, typeof TreeWalker, typeof TreeWalker.prototype.nextNode, w instanceof TreeWalker,
                    e1 && e2 && e2.textContent].join(); });
        t('XMLSerializer', 'function,function,<span xmlns="http://www.w3.org/1999/xhtml" a="1&amp;2">x&lt;y</span>,t&amp;u,<i xmlns="http://www.w3.org/1999/xhtml">1</i><b xmlns="http://www.w3.org/1999/xhtml">2</b>,TypeError,TypeError', function () {
            var s = new XMLSerializer();
            var el = document.createElement('span'); el.setAttribute('a', '1&2'); el.textContent = 'x<y';
            var frag = new DocumentFragment(); frag.appendChild(document.createElement('i')).textContent = '1';
            frag.appendChild(document.createElement('b')).textContent = '2';
            var callNoNew = ''; try { XMLSerializer(); } catch (e) { callNoNew = e.name; }
            var badRecv = ''; try { XMLSerializer.prototype.serializeToString.call({}, el); } catch (e) { badRecv = e.name; }
            return [typeof XMLSerializer, typeof XMLSerializer.prototype.serializeToString,
                    s.serializeToString(el), s.serializeToString(document.createTextNode('t&u')),
                    s.serializeToString(frag), callNoNew, badRecv].join(); });
        t('DOMImplementation', 'function,true,true,function,function,function,Hi,html,true,true,TypeError', function () {
            var d = document.implementation.createHTMLDocument('Hi');
            var dt = DOMImplementation.prototype.createDocumentType.call(document.implementation, 'html', '', '');
            var x = DOMImplementation.prototype.createDocument.call(document.implementation, 'http://example.test', 'root', null);
            var callNew = ''; try { new DOMImplementation(); } catch (e) { callNew = e.name; }
            return [typeof DOMImplementation, document.implementation instanceof DOMImplementation,
                    document.implementation.hasFeature('HTML', '2.0'),
                    typeof DOMImplementation.prototype.createHTMLDocument,
                    typeof DOMImplementation.prototype.createDocument,
                    typeof DOMImplementation.prototype.createDocumentType,
                    d.title, d.doctype && d.doctype.name, d.implementation instanceof DOMImplementation,
                    x.documentElement && x.documentElement.nodeName === 'root' && !!dt,
                    callNew].join(); });
        t('airgap descriptors', 'function|true|https://example.test/sub/|function|function|function|function|function|function|function|function', function () {
            var base = document.createElement('base');
            var hrefDesc = Object.getOwnPropertyDescriptor(HTMLBaseElement.prototype, 'href');
            hrefDesc.set.call(base, 'https://example.test/sub/');
            var navDesc = Object.getOwnPropertyDescriptor(Navigator.prototype, 'languages');
            var langs = navDesc && navDesc.get.call(navigator);
            var hds = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'dataset');
            var sds = Object.getOwnPropertyDescriptor(SVGElement.prototype, 'dataset');
            var xrs = Object.getOwnPropertyDescriptor(XMLHttpRequest.prototype, 'readyState');
            var ahs = Object.getOwnPropertyDescriptor(HTMLAnchorElement.prototype, 'href');
            var sss = Object.getOwnPropertyDescriptor(HTMLScriptElement.prototype, 'src');
            var ifs = Object.getOwnPropertyDescriptor(HTMLIFrameElement.prototype, 'src');
            return [typeof Navigator, navigator instanceof Navigator && Array.isArray(langs),
                    hrefDesc.get.call(base), typeof hrefDesc.set, typeof navDesc.get,
                    typeof (hds && hds.get), typeof (sds && sds.get), typeof (xrs && xrs.get),
                    typeof (ahs && ahs.set), typeof (sss && sss.set) + '|' + typeof (ifs && ifs.set)].join('|'); });
        t('Audio and Image constructors', 'true|true|SOURCE|https://example.test/x.mp3|true|10x20', function () {
            var a = new Audio('https://example.test/x.mp3');
            var s = document.createElement('source');
            s.type = 'audio/mpeg';
            s.src = 'https://example.test/y.mp3';
            a.appendChild(s);
            var noNewThrows = false;
            try { Audio(); } catch (e) { noNewThrows = e instanceof TypeError; }
            var im = new Image(10, 20);
            return [a instanceof HTMLAudioElement, a instanceof Node, a.firstChild && a.firstChild.nodeName,
                    a.getAttribute('src'), noNewThrows && (im instanceof HTMLImageElement),
                    im.getAttribute('width') + 'x' + im.getAttribute('height')].join('|'); });
        t('StorageEvent and IDBIndex globals', 'true|true|k|a|b|https://example.test/|k2|function|function|false', function () {
            var ev = new StorageEvent('storage', { key: 'k', oldValue: 'a', newValue: 'b', url: 'https://example.test/' });
            ev.initStorageEvent('storage', false, false, 'k2', 'oa', 'nb', 'https://example.test/2', null);
            var ev2 = new StorageEvent('storage', { key: 'k', oldValue: 'a', newValue: 'b', url: 'https://example.test/' });
            return [ev instanceof Event, ev instanceof StorageEvent, ev2.key, ev2.oldValue, ev2.newValue, ev2.url,
                    ev.key, typeof IDBIndex, typeof IDBIndex.prototype.get, ({}) instanceof IDBIndex].join('|'); });
        t('Request prototype accessors and SVG subclasses', 'function|https://example.test/r|POST|function|object|same-origin|false|false|TypeError|true|true|true|true|true|false|false|0|0|0|0|function|function|function', function () {
            var r = new Request('https://example.test/r', { method: 'POST' });
            var desc = Object.getOwnPropertyDescriptor(Request.prototype, 'url');
            var ownUrl = Object.prototype.hasOwnProperty.call(r, 'url');
            var badThrow = 'no';
            try { desc.get.call({}); } catch (e) { badThrow = e instanceof TypeError ? 'TypeError' : e.name; }
            var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
            var svga = document.createElementNS('http://www.w3.org/2000/svg', 'a');
            var div = document.createElement('div');
            var popoverMatch = div.matches(':popover-open');
            var rect = svg.createSVGRect();
            return [typeof (desc && desc.get), r.url, r.method, typeof (r.headers && r.headers.get), typeof r.body,
                    r.credentials, r.bodyUsed, ownUrl, badThrow,
                    svg instanceof SVGSVGElement, svg instanceof SVGGraphicsElement,
                    svga instanceof SVGAElement, svga instanceof SVGGraphicsElement, svga instanceof SVGElement,
                    div instanceof SVGElement, popoverMatch,
                    rect.x, rect.y, rect.width, rect.height,
                    typeof svg.createSVGPoint, typeof svg.createSVGMatrix, typeof svg.createSVGNumber].join('|'); });
        t('Performance interfaces and link.relList.supports', 'true|function|true|number|function|function|function|true|false', function () {
            var link = document.createElement('link');
            return [performance instanceof Performance,
                    typeof Performance.prototype.getEntries,
                    Array.isArray(Performance.prototype.getEntries.call(performance)),
                    typeof performance.timeOrigin,
                    typeof PerformanceEntry,
                    typeof PerformanceResourceTiming,
                    typeof PerformanceObserverEntryList.prototype.getEntries,
                    link.relList.supports('modulepreload'),
                    link.relList.supports('bogus')].join('|'); });
        t('SecurityPolicyViolationEvent and anchor URL utils', 'true|true|script-src|enforce|403|www.npr.org|/path/to|?a=1|#frag|https:|8443|www.npr.org:8443|https://www.npr.org:8443|https://www.npr.org:8443/next?b=2#frag|/sub|true|true|navigation', function () {
            var spv = new SecurityPolicyViolationEvent('securitypolicyviolation', { effectiveDirective: 'script-src', statusCode: 403 });
            var a = document.createElement('a');
            a.href = 'https://www.npr.org:8443/path/to?a=1#frag';
            var before = [a.hostname, a.pathname, a.search, a.hash, a.protocol, a.port, a.host, a.origin];
            a.pathname = '/next';
            a.search = '?b=2';
            var area = document.createElement('area');
            area.href = 'https://example.test/sub';
            var nav = performance.getEntriesByType('navigation')[0];
            return [spv instanceof Event, spv instanceof SecurityPolicyViolationEvent, spv.effectiveDirective, spv.disposition, spv.statusCode]
                .concat(before)
                .concat([a.toString(), area.pathname, nav instanceof PerformanceNavigationTiming, nav instanceof PerformanceEntry, nav.entryType])
                .join('|'); });
        t('Performance EventTarget and script.text', 'true|seen|true|updated', function () {
            var got = '';
            EventTarget.prototype.addEventListener.call(performance, 'resourcetimingbufferfull', function () { got = 'seen'; });
            EventTarget.prototype.dispatchEvent.call(performance, new Event('resourcetimingbufferfull'));
            var sc = document.createElement('script');
            sc.type = 'application/json';
            sc.appendChild(document.createTextNode('{"ok":true}'));
            var parsedOk = JSON.parse(sc.text).ok;
            sc.text = 'updated';
            return [performance instanceof EventTarget, got, parsedOk, sc.text].join('|'); });
        t('window.document getter, Image ctor, and video currentSrc', 'true|IMG|string', function () {
            var docDesc = Object.getOwnPropertyDescriptor(window, 'document');
            var docViaGetter = docDesc && typeof docDesc.get === 'function' ? docDesc.get.call(window) : null;
            var img = new Image(10, 20);
            var v = document.createElement('video');
            v.muted = true;
            v.autoplay = true;
            var src = document.createElement('source');
            src.src = 'https://example.invalid/v.mp4';
            v.appendChild(src);
            v.load();
            return [docViaGetter === document, img.tagName, typeof v.currentSrc].join('|'); });
        t('cross-origin iframe allowlist, Range rects, and Document open/write/close', 'function|function|function|function|object|ok|SecurityError|1|number|number|0|function|function|function|function|ok', function () {
            var xf = document.createElement('iframe');
            xf.src = 'https://other.invalid/frame.html';
            document.body.appendChild(xf);
            var w = xf.contentWindow;
            var pm = 'ok';
            try { w.postMessage('hi', '*'); } catch (e) { pm = e.name; }
            var secErr = 'none';
            try { void w.document; } catch (e) { secErr = e.name; }
            xf.remove();
            var span = document.createElement('span');
            span.textContent = 'hello';
            document.body.appendChild(span);
            var rng = document.createRange();
            rng.setStart(span.firstChild, 1);
            rng.setEnd(span.firstChild, 4);
            var rects = rng.getClientRects();
            var rect = rng.getBoundingClientRect();
            rng.collapse(true);
            var collapsed = rng.getClientRects();
            span.remove();
            var sf = document.createElement('iframe');
            document.body.appendChild(sf);
            var sd = sf.contentDocument;
            sd.open();
            sd.write('<p id="w">ok</p>');
            sd.writeln('tail');
            sd.close();
            var wEl = sd.getElementById('w');
            var wText = wEl ? wEl.textContent : 'missing';
            sf.remove();
            return [typeof w.postMessage, typeof w.focus, typeof w.blur, typeof w.close, typeof w.location, pm, secErr,
                rects.length, typeof rects.item(0).width, typeof rect.width, collapsed.length,
                typeof Document.prototype.open, typeof Document.prototype.write, typeof Document.prototype.writeln, typeof Document.prototype.close, wText].join('|'); });
        t('display-none getComputedStyle :has memoization invalidation and Canvas drawImage sources', 'relative|absolute|fixed|undefined|undefined|TypeError', function () {
            var styleEl = document.createElement('style');
            styleEl.textContent = '.memo-wrap:has(.memo-flag) .memo-a { position: relative; } .memo-wrap:has(.memo-flag) .memo-b { position: absolute; } .memo-wrap.memo-flip:has(.memo-flag) .memo-b { position: fixed; }';
            document.head.appendChild(styleEl);
            var wrap = document.createElement('div');
            wrap.className = 'memo-wrap';
            wrap.style.display = 'none';
            var flag = document.createElement('span');
            flag.className = 'memo-flag';
            var ma = document.createElement('span');
            ma.className = 'memo-a';
            var mb = document.createElement('span');
            mb.className = 'memo-b';
            wrap.appendChild(flag);
            wrap.appendChild(ma);
            wrap.appendChild(mb);
            document.body.appendChild(wrap);
            var p1 = getComputedStyle(ma).position;
            var p2 = getComputedStyle(mb).position;
            wrap.className = 'memo-wrap memo-flip';
            var p3 = getComputedStyle(mb).position;
            wrap.remove();
            styleEl.remove();
            var cvs = document.createElement('canvas');
            cvs.width = 10; cvs.height = 10;
            var ctx = cvs.getContext('2d');
            var imgRes = typeof ctx.drawImage(document.createElement('img'), 0, 0);
            var vidRes = typeof ctx.drawImage(document.createElement('video'), 0, 0);
            var divErr = 'none';
            try { ctx.drawImage(document.createElement('div'), 0, 0); } catch (e) { divErr = e.name; }
            return [p1, p2, p3, imgRes, vidRes, divErr].join('|'); });
        t('empty :has text/comment boundaries and @property inheritance/fallback', '7|7|1|1|7|1|7|24px|12px|16px|20px|12px|8px', function () {
            var styleEl = document.createElement('style');
            styleEl.textContent = '.empty-box { z-index: 1; } .empty-box:has(>div:only-child:empty) { z-index: 7; } ' +
                '@property --reg-noinh { syntax: "<length>"; inherits: false; initial-value: 12px; } ' +
                '@property --reg-inh { syntax: "<length>"; inherits: true; initial-value: 8px; } ' +
                '.reg-parent { --reg-noinh: 24px; --reg-inh: 16px; } .reg-valid { --reg-noinh: 20px; } .reg-bad { --reg-noinh: bad; }';
            document.head.appendChild(styleEl);
            var box = document.createElement('div');
            box.className = 'empty-box';
            var inner = document.createElement('div');
            box.appendChild(inner);
            document.body.appendChild(box);
            var z0 = getComputedStyle(box).zIndex;
            var cmt = document.createComment('c');
            inner.appendChild(cmt);
            var zC = getComputedStyle(box).zIndex;
            var txt = document.createTextNode('hi');
            inner.appendChild(txt);
            var z1 = getComputedStyle(box).zIndex;
            txt.data = 'hello';
            var z2 = getComputedStyle(box).zIndex;
            txt.data = ' ';
            var zW = getComputedStyle(box).zIndex;
            txt.data = 'x';
            var z3 = getComputedStyle(box).zIndex;
            inner.removeChild(txt);
            var zR = getComputedStyle(box).zIndex;
            box.remove();
            var rp = document.createElement('div');
            rp.className = 'reg-parent';
            var rc = document.createElement('div');
            var rv = document.createElement('div');
            rv.className = 'reg-valid';
            var rb = document.createElement('div');
            rb.className = 'reg-bad';
            rp.appendChild(rc); rp.appendChild(rv); rp.appendChild(rb);
            var rd = document.createElement('div');
            document.body.appendChild(rp); document.body.appendChild(rd);
            var out = [
                z0, zC, z1, z2, zW, z3, zR,
                getComputedStyle(rp).getPropertyValue('--reg-noinh').trim(),
                getComputedStyle(rc).getPropertyValue('--reg-noinh').trim(),
                getComputedStyle(rc).getPropertyValue('--reg-inh').trim(),
                getComputedStyle(rv).getPropertyValue('--reg-noinh').trim(),
                getComputedStyle(rb).getPropertyValue('--reg-noinh').trim(),
                getComputedStyle(rd).getPropertyValue('--reg-inh').trim()
            ];
            rp.remove(); rd.remove(); styleEl.remove();
            return out.join('|'); });
        t('ElementInternals and CustomStateSet', 'true|NotSupportedError|TypeError|true|true|true|2|a,b|a,b|true|0|FORM|null|true|true||false|true|true|null|button|null|Close|50', function () {
            var form = document.createElement('form');
            var el = document.createElement('div');
            form.appendChild(el);
            var ei = el.attachInternals();
            var dupErr = 'none';
            try { el.attachInternals(); } catch (e) { dupErr = e.name; }
            var recvErr = 'none';
            try { HTMLElement.prototype.attachInternals.call({}); } catch (e) { recvErr = e.name; }
            var srBefore = ei.shadowRoot === null;
            var sr = el.attachShadow({ mode: 'closed' });
            var srAfter = ei.shadowRoot === sr;
            ei.states.add('a').add('b');
            var sizeBefore = ei.states.size;
            var seen = [];
            ei.states.forEach(function (v) { seen.push(v); });
            var spread = [...ei.states].join(',');
            var hasA = ei.states.has('a');
            ei.states.delete('b');
            ei.states.clear();
            var orphan = document.createElement('div').attachInternals();
            ei.setFormValue('x', 'y');
            ei.setValidity({});
            var role0 = ei.role;
            ei.role = 'button';
            var role1 = ei.role;
            ei.role = null;
            ei.ariaLabel = 'Close';
            ei.ariaValueNow = '50';
            return [ei instanceof ElementInternals, dupErr, recvErr, srBefore, srAfter,
                    ei.states instanceof CustomStateSet, sizeBefore, seen.join(','), spread, hasA, ei.states.size,
                    ei.form.tagName, String(orphan.form), ei.validity instanceof ValidityState, ei.validity.valid,
                    ei.validationMessage, ei.willValidate, ei.checkValidity(), ei.reportValidity(),
                    String(role0), role1, String(ei.role), ei.ariaLabel, ei.ariaValueNow].join('|'); });
        t('Popover API and :popover-open', 'null|auto|auto|manual|manual|false|NotSupportedError|NotSupportedError|NotSupportedError|1|7|false|2|true|7|3|1|4', function () {
            var styleEl = document.createElement('style');
            styleEl.textContent = '.pop { z-index: 1; } .pop:popover-open { z-index: 7; }';
            document.head.appendChild(styleEl);
            var pop = document.createElement('div');
            pop.className = 'pop';
            document.body.appendChild(pop);
            var p0 = String(pop.popover);
            pop.popover = '';
            var p1 = pop.popover;
            pop.popover = 'AUTO';
            var p2 = pop.popover;
            pop.popover = 'manual';
            var p3 = pop.popover;
            pop.popover = 'other';
            var p4 = pop.popover;
            pop.popover = null;
            var hasAfterNull = pop.hasAttribute('popover');
            var e1 = 'none', e2 = 'none', e3 = 'none';
            try { pop.showPopover(); } catch (e) { e1 = e.name; }
            try { pop.hidePopover(); } catch (e) { e2 = e.name; }
            try { pop.togglePopover(); } catch (e) { e3 = e.name; }
            pop.popover = 'auto';
            var toggles = 0;
            pop.addEventListener('toggle', function () { toggles++; });
            pop.showPopover();
            pop.showPopover();
            var tg1 = toggles;
            var zOpen = getComputedStyle(pop).zIndex;
            var tClosed = pop.togglePopover();
            var tg2 = toggles;
            var tOpen = pop.togglePopover(true);
            var tg3 = toggles;
            var zOpen2 = getComputedStyle(pop).zIndex;
            pop.hidePopover();
            pop.hidePopover();
            var tg4 = toggles;
            var zClosed = getComputedStyle(pop).zIndex;
            pop.remove();
            styleEl.remove();
            return [p0, p1, p2, p3, p4, hasAfterNull, e1, e2, e3, tg1, zOpen, tClosed, tg2, tOpen, zOpen2, tg3, zClosed, tg4].join('|'); });
        t('window.name, navigator plugins/mimeTypes, Canvas2D, title, CSSStyleDeclaration', '|matomo|123|child||true|true|true|true|0|null|null|undefined|0|false|0|0|source-over|multiply|false|false|false|false|true|true|IndexSizeError|IndexSizeError|IndexSizeError|true|a b|a b|function|true|true', function () {
            var n0 = window.name;
            window.name = 'matomo';
            var n1 = window.name;
            window.name = 123;
            var n2 = window.name;
            window.name = '';
            var ifr = document.createElement('iframe');
            document.body.appendChild(ifr);
            ifr.contentWindow.name = 'child';
            var childName = ifr.contentWindow.name;
            var rootNameAfter = window.name;
            ifr.remove();
            var pl = navigator.plugins, mt = navigator.mimeTypes;
            var cvs = document.createElement('canvas');
            var ctx = cvs.getContext('2d');
            var gco0 = ctx.globalCompositeOperation;
            ctx.globalCompositeOperation = 'multiply';
            var gco1 = ctx.globalCompositeOperation;
            var lg = ctx.createLinearGradient(0, 0, 10, 10);
            var rg = ctx.createRadialGradient(0, 0, 1, 5, 5, 10);
            lg.addColorStop(0, '#000');
            lg.addColorStop(1, '#fff');
            var errNeg = 'none', errHigh = 'none', errNan = 'none';
            try { lg.addColorStop(-0.1, '#000'); } catch (e) { errNeg = e.name; }
            try { lg.addColorStop(1.1, '#000'); } catch (e) { errHigh = e.name; }
            try { lg.addColorStop(NaN, '#000'); } catch (e) { errNan = e.name; }
            ctx.fillStyle = lg;
            var fillOk = true;
            var savedTitle = document.title;
            document.querySelector('title').textContent = ' \t\n\f\r a \r\n\t\f  b  \t ';
            var collapsedTitle = document.title;
            document.title = savedTitle;
            var htmlDocTitle = document.implementation.createHTMLDocument('  a\n\t\fb  ').title;
            var div = document.createElement('div');
            return [n0, n1, n2, childName, rootNameAfter,
                    pl === navigator.plugins, mt === navigator.mimeTypes,
                    pl instanceof PluginArray, mt instanceof MimeTypeArray,
                    pl.length, String(pl.item(0)), String(pl.namedItem('x')), String(pl.refresh()),
                    mt.length, 'refresh' in mt, [...pl].length, [...mt].length,
                    gco0, gco1, ctx.isPointInPath(1, 1), ctx.isPointInPath(), ctx.isPointInStroke(1, 1), ctx.isPointInStroke(),
                    lg instanceof CanvasGradient, rg instanceof CanvasGradient, errNeg, errHigh, errNan, fillOk,
                    collapsedTitle, htmlDocTitle,
                    typeof CSSStyleDeclaration, div.style instanceof CSSStyleDeclaration, getComputedStyle(div) instanceof CSSStyleDeclaration].join('|'); });
        t('atob unpadded base64', 'a|ab|abc|a|ab|hello|ceil|floor|parseInt', function () {
            return [atob('YQ'), atob('YWI'), atob('YWJj'), atob('YQ=='), atob('YWI='), atob('aGVsbG8'), atob('Y2VpbA'), atob('Zmxvb3I'), atob('cGFyc2VJbnQ')].join('|'); });
        t('CharacterData', '<ello world|11|ell|llo world', function () { var x = new Text('hello');
            x.appendData(' world'); x.insertData(0, '>'); x.deleteData(1, 1); x.replaceData(0, 1, '<');
            return [x.data, x.length, x.substringData(1, 3), x.substringData(2, 100)].join('|'); });
        t('offset past the end', 'THROW IndexSizeError', function () { return new Text('ab').substringData(5, 1); });
        t('negative offset wraps', 'THROW IndexSizeError', function () { return new Text('ab').deleteData(-1, 1); });
        t('data = null', '""', function () { var x = new Text('q'); x.data = null; return JSON.stringify(x.data); });
        t('splitText', '2,ab,cdef,true,abcdef', function () { var p = document.createElement('p'); p.textContent = 'abcdef';
            var r = p.firstChild.splitText(2); return [p.childNodes.length, p.firstChild.data, r.data, r.previousSibling === p.firstChild, p.firstChild.wholeText].join(); });
        t('before/after', '<p id="a">A</p><!--c-->x<i></i><p id="b">B</p>y', function () { b.before('x', document.createElement('i')); b.after('y'); return host.innerHTML; });
        t('replaceWith', '<p id="a">A</p><!--c-->xZW<p id="b">B</p>y', function () { host.querySelector('i').replaceWith('Z', 'W'); return host.innerHTML; });
        t('remove', '<p id="a">A</p>xZW<p id="b">B</p>y', function () { host.childNodes[1].remove(); return host.innerHTML; });
        t('append/prepend', '01<br>2|1|BR', function () { var d = document.createElement('div');
            d.append('1', document.createElement('br'), '2'); d.prepend('0'); return [d.innerHTML, d.childElementCount, d.firstElementChild.nodeName].join('|'); });
        t('replaceChildren', 'only', function () { var d = document.createElement('div'); d.innerHTML = '<a></a><b></b>'; d.replaceChildren('only'); return d.innerHTML; });
        t('toggleAttribute', 'true,true,false,false,true,true,<div x=""></div>', function () { var d = document.createElement('div');
            return [d.toggleAttribute('hidden'), d.hasAttribute('hidden'), d.toggleAttribute('hidden'), d.hasAttribute('hidden'),
                    d.toggleAttribute('x', true), d.toggleAttribute('x', true), d.outerHTML].join(); });
        t('insertAdjacent', 'T<span></span><em></em>', function () { var d = document.createElement('div'); d.innerHTML = '<span></span>';
            var s = d.firstChild; s.insertAdjacentText('beforebegin', 'T'); s.insertAdjacentElement('afterend', document.createElement('em')); return d.innerHTML; });
        t('element siblings', 'P,a,true,true,', function () { return [a.nextElementSibling && a.nextElementSibling.nodeName,
            b.previousElementSibling && b.previousElementSibling.id, a.parentElement === host, document.documentElement.parentNode === document,
            document.documentElement.parentElement].join(); });
        t('compareDocumentPosition', '4,2,20,10,0,1', function () { return [a.compareDocumentPosition(b), b.compareDocumentPosition(a),
            host.compareDocumentPosition(a), a.compareDocumentPosition(host), a.compareDocumentPosition(a),
            a.compareDocumentPosition(document.createElement('x')) & 1].join(); });
        t('normalize', '2,ab,1', function () { var d = document.createElement('div'); d.append('a', 'b', '');
            d.appendChild(document.createElement('i')).append('c', 'd'); d.normalize(); return [d.childNodes.length, d.firstChild.data, d.lastChild.childNodes.length].join(); });
        t('namespaces', 'http://www.w3.org/1999/xhtml,true,,true,true,string', function () { return [document.documentElement.lookupNamespaceURI(null),
            a.isDefaultNamespace('http://www.w3.org/1999/xhtml'), a.lookupPrefix('x'), a.isSameNode(a), a.hasChildNodes(), typeof a.baseURI].join(); });
        t('feature detection', 'true,true,true,true,false', function () { return ['before' in a, 'after' in new Text(''), 'replaceChildren' in document,
            'toggleAttribute' in a, 'moveBefore' in a].join(); });
        t('canvas context feature detection', 'true,true,true,false,true,true,true', function () {
            var canvas = document.createElement('canvas');
            var ctx = canvas.getContext('2d');
            return [canvas instanceof HTMLCanvasElement, canvas.getContext('unknown') === null,
                    canvas.getContext('webgl') === null, 'getContext' in a, ctx instanceof CanvasRenderingContext2D,
                    ctx.canvas === canvas, canvas.getContext('2d') === ctx].join();
        });
        t('canvas context requires an argument', 'THROW TypeError', function () {
            return document.createElement('canvas').getContext();
        });
        t('canvas context requires a canvas receiver', 'THROW TypeError', function () {
            return HTMLCanvasElement.prototype.getContext.call(a, '2d');
        });
        t('canvas context converts the context ID', 'id converted', function () {
            var canvas = document.createElement('canvas');
            try { canvas.getContext({toString: function () { throw new Error('id converted'); }}); }
            catch (e) { return e.message; }
            return 'not converted';
        });
        t('template anchor', '8,4,U', function () { var tp = document.createElement('template'); tp.innerHTML = '<!> <i>x</i>';
            var f = tp.content.cloneNode(true), anchor = f.firstChild; anchor.before(document.createElement('u'));
            return [anchor.nodeType, f.childNodes.length, f.firstChild.nodeName].join(); });
        t('too few arguments', 'THROW TypeError,THROW TypeError,THROW TypeError', function () {
            var r = [];
            try { a.compareDocumentPosition(); r.push('none'); } catch (e) { r.push('THROW ' + e.name); }
            try { new Text('ab').substringData(0); r.push('none'); } catch (e) { r.push('THROW ' + e.name); }
            try { a.compareDocumentPosition(undefined); r.push('none'); } catch (e) { r.push('THROW ' + e.name); }
            return r.join(); });
        t('extra arguments and lengths', 'ab,true,1,2,0,1', function () { var x = new Text('abc');
            return [x.substringData(0, 2, 'extra', 4, 5, 6, 7, 8), a.isSameNode(a, 1, 2), Node.prototype.compareDocumentPosition.length,
                    CharacterData.prototype.substringData.length, Node.prototype.hasChildNodes.length, Element.prototype.toggleAttribute.length].join(); });
        t('DOMException', 'IndexSizeError,1,true,true,IndexSizeError: m', function () { var e = new DOMException('m', 'IndexSizeError');
            return [e.name, e.code, e instanceof DOMException, e instanceof Error, String(e)].join(); });
        // Tree mutation validity (DOM 4.2.3).
        t('pre-insert: second document element', 'THROW HierarchyRequestError', function () { return document.appendChild(document.createElement('x')); });
        t('pre-insert: text into document', 'THROW HierarchyRequestError', function () { return document.appendChild(new Text('t')); });
        t('pre-insert: ancestor', 'THROW HierarchyRequestError', function () { return a.appendChild(host); });
        t('pre-insert: into a Text', 'THROW HierarchyRequestError', function () { return new Text('a').appendChild(new Text('b')); });
        t('pre-insert: a document', 'THROW HierarchyRequestError', function () { return host.appendChild(document); });
        t('pre-insert: child not a child', 'THROW NotFoundError', function () { return host.insertBefore(new Text('x'), document.createElement('q')); });
        t('pre-remove: not a child', 'THROW NotFoundError', function () { return host.removeChild(document.createElement('q')); });
        t('replace: not a child', 'THROW NotFoundError', function () { return host.replaceChild(new Text('n'), document.createElement('q')); });
        t('replace: two elements in document', 'THROW HierarchyRequestError', function () {
            var f = document.createDocumentFragment(); f.append(document.createElement('a'), document.createElement('b'));
            return document.replaceChild(f, document.documentElement); });
        t('fragment insertion empties it', '0,2,I', function () { var f = document.createDocumentFragment(), d = document.createElement('div');
            f.append(document.createElement('i'), 'x'); d.appendChild(f); return [f.childNodes.length, d.childNodes.length, d.firstChild.nodeName].join(); });
        t('textContent replaces', '1,abc,0', function () { var d = document.createElement('div'); d.innerHTML = '<i>x</i><b>y</b>';
            var i = d.firstChild; d.textContent = 'abc'; return [d.childNodes.length, d.textContent, i.parentNode === null ? 0 : 1].join(); });
        t('adoptNode/importNode', 'true,true,false,P,1', function () { var other = new DOMParser().parseFromString('<p>q</p>', 'text/html');
            var p = other.querySelector('p'), imported = document.importNode(p, true), adopted = document.adoptNode(p);
            return [imported.ownerDocument === document, adopted.ownerDocument === document, imported === p, imported.nodeName, imported.childNodes.length].join(); });
        // Live collections, NamedNodeMap, DOMTokenList. `instanceof` goes through the Proxy's
        // [[GetPrototypeOf]] (its target's prototype is the interface prototype).
        t('childNodes/children', '3,2,true,true,true,3,SPAN,true', function () { var d = document.createElement('div'), kids = d.childNodes, ch = d.children;
            d.innerHTML = '<p class="a b"></p>t<span class="a"></span>';
            return [kids.length, ch.length, kids === d.childNodes, kids instanceof NodeList, ch instanceof HTMLCollection, kids[1].nodeType, ch.item(1).nodeName, ch[5] === undefined].join(); });
        t('live getElementsBy*', '2,3,1,2,P/SPAN/P,1,1,true', function () { var d = document.createElement('div');
            d.innerHTML = '<p class="a b" id=one></p>t<span class="a" name=two></span>';
            var byClass = d.getElementsByClassName('a'), byTag = d.getElementsByTagName('p'), r = [byClass.length];
            d.appendChild(document.createElement('p')).className = 'a';
            r.push(byClass.length, d.getElementsByClassName('a b').length, byTag.length, Array.prototype.map.call(byClass, function (e) { return e.nodeName; }).join('/'));
            r.push(d.children.namedItem('one') === d.firstChild ? 1 : 0, 'one' in d.children ? 1 : 0);
            r.push(d.children.one === d.firstChild);
            return r.join(); });
        t('static querySelectorAll', '2,2,true', function () { var d = document.createElement('div'); d.innerHTML = '<i></i><i></i>';
            var all = d.querySelectorAll('i'); d.removeChild(d.firstChild); return [all.length, [...all].length, all instanceof NodeList].join(); });
        t('query scope filters direct region children', 'b/a,true,true,n/b/a,n/a,b', function () {
            var d = document.createElement('div');
            d.innerHTML = '<p><i data-region-item id=n></i></p><i data-region-item id=b></i><!--gap--><i data-region-item id=a></i>';
            function ids(nodes) { return Array.from(nodes, function (e) { return e.id; }).join('/'); }
            var direct = d.querySelectorAll(':scope > [data-region-item]');
            return [ids(direct), d.querySelector(':scope > [data-region-item]') === direct[0], d.querySelector(':scope') === null,
                ids(d.querySelectorAll(':scope > [data-region-item], #n, #a')),
                ids(d.querySelectorAll(':scope > #b + #a, :scope > p > #n')),
                ids(d.querySelectorAll(':scope > p ~ #b'))].join(); });
        t('negative scopes preserve their original receiver', 'nested,true,true,true', function () {
            var d = document.createElement('div');
            d.className = 'root';
            d.innerHTML = '<p><i id=nested></i></p><i id=direct></i>';
            var nested = d.querySelector(':not(:scope) > i');
            return [nested.id, d.querySelector(':scope > i:not(:scope, #nested)') === d.lastChild,
                d.querySelector(':not(:scope.root) > #direct') === null,
                d.querySelector(':scope > i:not(:scope > #direct)') === null].join(); });
        t('document scope is the document element, fragments have no scope element', 'true,true,true,0,0,true', function () {
            var frag = document.createDocumentFragment(), child = document.createElement('i');
            frag.appendChild(child);
            return [document.querySelector(':scope') === document.documentElement, document.querySelector(':SCOPE > body') === document.body,
                frag.querySelector(':scope') === null, frag.querySelectorAll(':scope > i').length,
                frag.querySelectorAll(':not(:scope) > i').length, frag.querySelector('i:not(:scope)') === child].join(); });
        t('collection instanceof', 'true,true,false,false,false,false', function () { var d = document.createElement('div');
            return [d.attributes instanceof NamedNodeMap, d.classList instanceof DOMTokenList, d.childNodes instanceof HTMLCollection,
                d.children instanceof NodeList, NodeList.hasOwnProperty(Symbol.hasInstance), [] instanceof NodeList].join(); });
        t('querySelector syntax error', 'THROW SyntaxError', function () { return document.querySelector(''); });
        t('iteration', 'P|I|x-y|2', function () { var d = document.createElement('div'); d.innerHTML = '<p></p><i></i>'; var names = [];
            for (var n of d.childNodes) names.push(n.nodeName); d.childNodes.forEach(function () {});
            var e = document.createElement('i'); e.className = 'x y';
            return [names.join('|'), Array.from(e.classList).join('-'), d.children.length].join('|'); });
        t('attributes', '2,b,1,c:2,true,b|a', function () { var e = document.createElement('i'); e.setAttribute('b', '1'); e.setAttribute('a', '2');
            var map = e.attributes, attr = map.getNamedItem('b'), r = [map.length, map[0].name, map.b.value];
            e.setAttribute('c', '3'); attr.value = '9';
            var c = map.removeNamedItem('c'); r.push(c.name + ':' + map.length, e.getAttribute('b') === '9', e.getAttributeNames().join('|'));
            return r.join(); });
        t('attribute order and NS', 'z,y,x|svg:fill|http://n|q', function () { var e = document.createElement('i');
            e.setAttribute('z', '1'); e.setAttribute('y', '1'); e.setAttribute('x', '1');
            e.setAttributeNS('http://n', 'svg:fill', 'q');
            return [e.getAttributeNames().slice(0, 3).join(), e.getAttributeNames()[3], e.attributes[3].namespaceURI, e.getAttributeNS('http://n', 'fill')].join('|'); });
        t('classList', 'q r|true|q|false|r s|2|s|r s', function () { var e = document.createElement('i'), c = e.classList;
            c.add('q', 'r'); var r = [e.className, c.contains('r')]; c.remove('r'); r.push(c.value); r.push(c.toggle('q')); c.value = 'r s';
            r.push(String(c), c.length, c.item(1), e.getAttribute('class')); return r.join('|'); });
        t('classList errors', 'THROW SyntaxError', function () { return document.createElement('i').classList.add(''); });
        t('closest/matches', 'DIV,true,', function () { var d = document.createElement('div'); d.innerHTML = '<p><i></i></p>'; var i = d.querySelector('i');
            return [i.closest('div').nodeName, i.matches('p > i'), i.closest('span')].join(); });
        t('closest and matches scope to the original element', 'true,true,true,true,true,true,true', function () {
            var d = document.createElement('div');
            d.innerHTML = '<p><i></i></p>';
            var i = d.querySelector('i');
            return [i.matches('p > :scope'), !i.matches(':scope > i'), !i.matches(':not(:scope)'),
                i.closest(':scope') === i, i.closest('p:scope') === null, i.closest('p:not(:scope)') === i.parentElement,
                i.closest('p:not(:scope) > :scope') === i].join(); });
        t('setAttribute name', 'THROW InvalidCharacterError', function () { return document.createElement('i').setAttribute('a b', '1'); });
        t('createElementNS', 'http://www.w3.org/2000/svg,svg,circle,svg:circle', function () { var c = document.createElementNS('http://www.w3.org/2000/svg', 'svg:circle');
            return [c.namespaceURI, c.prefix, c.localName, c.tagName].join(); });
        // Custom elements.
        var ce = [];
        class XA extends HTMLElement {
            static get observedAttributes() { return ['foo']; }
            constructor() { super(); ce.push('ctor:' + this.getAttribute('foo')); }
            connectedCallback() { ce.push('connected'); }
            disconnectedCallback() { ce.push('disconnected'); }
            adoptedCallback() { ce.push('adopted'); }
            attributeChangedCallback(n, o, v) { ce.push('attr:' + n + ':' + o + ':' + v); }
        }
        var early = document.createElement('div'); early.innerHTML = '<x-a></x-a>';
        var pre = document.createElement('x-a'); pre.setAttribute('foo', '1'); pre.setAttribute('bar', '2'); document.body.appendChild(pre);
        t('CE upgrade on define', 'ctor:1,attr:foo:null:1,connected,true', function () { ce = []; customElements.define('x-a', XA); return ce.concat([pre instanceof XA]).join(); });
        t('CE attributeChanged observed only', 'attr:foo:1:3', function () { ce = []; pre.setAttribute('foo', '3'); pre.setAttribute('bar', '3'); return ce.join(); });
        t('CE disconnect/connect', 'disconnected,connected', function () { ce = []; pre.remove(); document.body.appendChild(pre); return ce.join(); });
        t('CE createElement', 'ctor:null,true,X-A', function () { ce = []; var c = document.createElement('x-a'); return ce.concat([c instanceof XA, c.tagName]).join(); });
        t('CE cloneNode', 'ctor:3,attr:foo:null:3,true,true', function () { ce = []; var c = pre.cloneNode(true); return ce.concat([c instanceof XA, c !== pre]).join(); });
        t('CE adopt', 'adopted', function () { var c = document.createElement('x-a'), other = new DOMParser().parseFromString('', 'text/html'); ce = []; other.adoptNode(c); return ce.join(); });
        t('CE registry', 'true,x-a,,', function () { return [customElements.get('x-a') === XA, customElements.getName(XA), customElements.get('x-z'), customElements.getName(function () {})].join(); });
        t('CE define twice', 'THROW NotSupportedError', function () { customElements.define('x-a', class extends HTMLElement {}); });
        t('CE invalid name', 'THROW SyntaxError', function () { customElements.define('nodash', class extends HTMLElement {}); });
        t('CE illegal constructor', 'THROW TypeError', function () { return new HTMLElement(); });
        t('CE upgrade()', 'false,ctor:null,true', function () { var before = early.firstChild instanceof XA; ce = [];
            customElements.upgrade(early); return [before].concat(ce, [early.firstChild instanceof XA]).join(); });
        t('CE innerHTML of a detached element upgrades', 'ctor:null,true', function () { var d = document.createElement('div'); ce = [];
            d.innerHTML = '<x-a></x-a>'; return ce.concat([d.firstChild instanceof XA]).join(); });
        t('CE innerHTML disconnects', 'ctor:null,connected|disconnected', function () { var d = document.createElement('div'); document.body.appendChild(d);
            ce = []; d.innerHTML = '<x-a></x-a>'; var r = [ce.join()]; ce = []; d.innerHTML = ''; r.push(ce.join()); d.remove(); return r.join('|'); });
        // Custom element construction (HTML element constructors): `new`, synchronous
        // createElement and upgrades all construct the class; super() returns the element.
        t('CE new', 'ctor:null,X-A,true,true,false,0|connected|disconnected', function () { ce = []; var n = new XA();
            var r = [ce.concat([n.tagName, n instanceof XA, n instanceof HTMLElement, n.isConnected, n.attributes.length]).join()];
            ce = []; document.body.appendChild(n); r.push(ce.join()); ce = []; n.remove(); r.push(ce.join()); return r.join('|'); });
        t('CE new twice gives two elements', 'false,true', function () { var a1 = new XA(), a2 = new XA(); return [a1 === a2, a2 instanceof XA].join(); });
        class XB extends HTMLElement { constructor() { super(); this.setAttribute('k', 'v'); } }
        customElements.define('x-b', XB);
        t('CE attributes in the constructor', 'v,true|X-B,false', function () { var n = new XB(), c = document.createElement('x-b');
            return [n.getAttribute('k'), n instanceof XB].join() + '|' + [c.tagName, c instanceof XB].join(); });
        var pendingC = document.body.appendChild(document.createElement('x-c'));
        class XC extends HTMLElement { constructor() { super(); return document.createElement('div'); } }
        t('CE constructor returning another element', 'true|DIV|X-C,false', function () { customElements.define('x-c', XC);
            return [pendingC instanceof XC, new XC().nodeName, [document.createElement('x-c').tagName, document.createElement('x-c') instanceof XC].join()].join('|'); });
        var twice = [], pendingD = document.body.appendChild(document.createElement('x-d'));
        class XD extends HTMLElement { constructor() { super(); try { super(); twice.push('none'); } catch (e) { twice.push(e instanceof ReferenceError ? 'ReferenceError' : (e && e.name) || String(e)); } } }
        t('CE second super()', 'InvalidStateError,true|ReferenceError', function () { customElements.define('x-d', XD); var r = [twice.concat([pendingD instanceof XD]).join()];
            twice = []; new XD(); r.push(twice.join()); return r.join('|'); });
        t('CE customized built-in', 'P,true,true|P,true|THROW TypeError', function () {
            class XP extends HTMLParagraphElement {}
            customElements.define('x-p', XP, { extends: 'p' });
            var n = new XP(), c = document.createElement('p', { is: 'x-p' }), r = [n.tagName, n instanceof XP, n instanceof HTMLParagraphElement].join();
            r += '|' + [c.tagName, c instanceof XP].join();
            try { new (class extends HTMLDivElement {})(); r += '|none'; } catch (e) { r += '|THROW ' + e.name; }
            return r; });
        // A special URL's empty path serializes as '/' (react.dev's hydration compared paths built from it).
        t('URL empty special path', 'https://a.example/,/,https://a.example/?q#h,http://b.example:8/', function () {
            return [new URL('https://a.example').href, new URL('https://a.example').pathname, new URL('https://a.example?q#h').href,
                String(new URL('http://b.example:8'))].join(); });
        // Template contents belong to the document's inert template document (HTML §4.12.3).
        t('template inert document', 'true,true,true,9,true,true,true', function () {
            var tp = document.createElement('template'); tp.innerHTML = '<p>x</p>'; var inert = tp.content.ownerDocument;
            var parsed = document.getElementById('tpl').content;
            return [inert !== document, tp.content.firstChild.ownerDocument === inert,
                document.createElement('template').content.ownerDocument === inert, inert.nodeType,
                inert.createElement('template').content.ownerDocument === inert, parsed.ownerDocument === inert,
                parsed.querySelector('span').ownerDocument === inert].join(); });
        // DOM "type" of a document: the template document is HTML like its document; an XML
        // document (createDocument) keeps createElement's case and does not uppercase tagName.
        t('document type html and xml', 'DIV,div,true,Root,Foo,Foo,null,p,A,null,X', function () {
            var inert = document.createElement('template').content.ownerDocument;
            var d = inert.createElement('DIV');
            var x = document.implementation.createDocument(null, 'Root', null);
            var e = x.createElement('Foo');
            var c = x.cloneNode(false).createElement('A');
            var h = x.createElementNS('http://www.w3.org/1999/xhtml', 'p');
            h.setAttribute('X', '1');
            return [d.tagName, d.localName, d.namespaceURI === 'http://www.w3.org/1999/xhtml',
                x.documentElement.tagName, e.tagName, e.localName, String(e.namespaceURI), h.tagName,
                c.tagName, String(h.getAttribute('x')), h.getAttributeNames()[0]].join(); });
        t('template importNode and adoptNode', 'true,true,1,true,0', function () {
            var tp = document.createElement('template'); tp.innerHTML = '<p>x</p><i></i>'; var inert = tp.content.ownerDocument;
            var copy = document.importNode(tp.content, true);
            var r = [copy.firstChild.ownerDocument === document, tp.content.firstChild.ownerDocument === inert];
            var p = tp.content.firstChild; document.adoptNode(p);
            r.push(tp.content.childNodes.length, p.ownerDocument === document);
            var holder = document.body.appendChild(document.createElement('div')); holder.appendChild(tp.content);
            r.push(tp.content.childNodes.length); holder.remove(); return r.join(); });
        t('template clone and adopt', 'true,true,true,true,true', function () {
            var tp = document.createElement('template'); tp.innerHTML = '<b>y</b>'; var inert = tp.content.ownerDocument;
            var other = new DOMParser().parseFromString('', 'text/html');
            var otherInert = other.createElement('template').content.ownerDocument;
            var c = tp.cloneNode(true), imported = other.importNode(tp, true);
            var r = [c.content.ownerDocument === inert, imported.content.ownerDocument === otherInert && otherInert !== inert,
                imported.content.firstChild.ownerDocument === otherInert];
            other.adoptNode(tp); r.push(tp.content.ownerDocument === otherInert, tp.content.firstChild.ownerDocument === otherInert);
            return r.join(); });
        class XT extends HTMLElement { constructor() { super(); this.up = true; } }
        t('template custom elements wait for adoption', 'false,false,false,true,false,true', function () {
            customElements.define('x-t', XT);
            var parsed = document.getElementById('tpl').content.querySelector('x-t');
            var tp = document.createElement('template'); tp.innerHTML = '<x-t></x-t>';
            var made = tp.content.ownerDocument.createElement('x-t');
            var copy = document.importNode(tp.content, true);
            var r = [parsed instanceof XT, tp.content.firstChild instanceof XT, made instanceof XT, copy.firstChild instanceof XT];
            var moved = tp.content.firstChild; document.adoptNode(moved); r.push(moved instanceof XT);
            document.body.appendChild(moved); r.push(moved instanceof XT && moved.up === true); moved.remove();
            return r.join(); });
        // HTML "prepare the script element" / script cloning steps: a parsed template's script was never
        // started, so its import and the original itself run once inserted; innerHTML scripts are
        // "already started" (fragment parser), and so is a clone of a script that ran.
        t('template scripts run once inserted', 'undefined,undefined,1,2,1', function () {
            var before = typeof window.tplRan;
            var tp = document.createElement('template'); tp.innerHTML = '<script>window.tplRan2 = 1<\/script>';
            document.body.appendChild(tp);
            var holder = document.body.appendChild(document.createElement('div'));
            holder.appendChild(document.importNode(tp.content, true));
            var parsed = document.getElementById('tpl').content;
            holder.appendChild(document.importNode(parsed, true));
            var afterImport = window.tplRan;
            holder.appendChild(parsed);
            var afterMove = window.tplRan;
            var ran = document.createElement('script'); ran.textContent = 'window.tplRuns = (window.tplRuns || 0) + 1';
            holder.appendChild(ran); holder.appendChild(ran.cloneNode(true));
            holder.remove(); tp.remove();
            return [before, typeof window.tplRan2, afterImport, afterMove, window.tplRuns].join(); });
        // Members whose QuoteLang VM implementation was removed: what a node, an element and the
        // document reach must be the F# binding, which rejects a foreign receiver with "Illegal
        // invocation" (the QuoteLang members answer otherwise: matchesSelector is the control).
        t('F# owns the members QuoteLang no longer implements on the VM', 'control ok|', function () {
            var probe = function (o, n) {
                var d; while (o && !(d = Object.getOwnPropertyDescriptor(o, n))) o = Object.getPrototypeOf(o);
                if (!d) return 'missing';
                var f = d.get || d.value;
                try { f.call({}, document.createElement('i'), document.createElement('i'), 'v'); return 'no throw'; }
                catch (e) { return e && e.message === 'Illegal invocation' ? 'F#' : 'other: ' + (e && e.message); } };
            var bad = [], div = document.createElement('div'), text = new Text('x');
            [['appendChild', div], ['insertBefore', div], ['removeChild', div], ['replaceChild', div], ['cloneNode', div], ['contains', div],
             ['isEqualNode', div], ['ownerDocument', div], ['getRootNode', div], ['nodeName', text], ['setAttributeNS', div], ['remove', div],
             ['closest', div], ['insertAdjacentHTML', div], ['innerHTML', div], ['outerHTML', div], ['classList', div], ['tagName', div],
             ['localName', div], ['namespaceURI', div], ['prefix', div], ['createElement', document], ['createElementNS', document],
             ['createTextNode', document], ['createComment', document], ['createDocumentFragment', document], ['getElementById', document],
             ['querySelector', document], ['querySelectorAll', document], ['getElementsByTagName', document], ['getElementsByClassName', document],
             ['head', document], ['importNode', document]].forEach(function (m) { var r = probe(m[1], m[0]); if (r !== 'F#') bad.push(m[0] + ': ' + r); });
            return [probe(div, 'matchesSelector') === 'F#' ? 'control failed' : 'control ok'].concat(bad).join('|') + (bad.length ? '' : '|'); });
        // Markup members (innerHTML, outerHTML, insertAdjacentHTML) in F#.
        t('innerHTML null and template', ',<b>t</b>,0,1,B,null', function () { var d = document.createElement('div'); d.innerHTML = '<i></i>'; d.innerHTML = null;
            var tp = document.createElement('template'); tp.innerHTML = '<b>t</b>';
            return [d.innerHTML, tp.innerHTML, tp.childNodes.length, tp.content.childNodes.length, tp.content.firstChild.nodeName, String(tp.firstChild)].join(); });
        // A template's markup children live in its content; DOM tree operations act on the template.
        t('template content', '0,1,P,true|1,1,<p>x</p>,u|2,1,<p>x</p><p>y</p>|1,1,P,U,u,false|content', function () {
            var d = document.createElement('div'); d.innerHTML = '<template><p>x</p></template>'; var tp = d.firstChild;
            var r = [[tp.childNodes.length, tp.content.childNodes.length, tp.content.firstChild.nodeName, tp.content.firstChild.parentNode === tp.content].join()];
            tp.appendChild(document.createElement('u')).textContent = 'u';
            r.push([tp.childNodes.length, tp.content.childNodes.length, tp.innerHTML, tp.textContent].join());
            tp.insertAdjacentHTML('beforeend', '<i></i>'); tp.content.appendChild(document.createElement('p')).textContent = 'y';
            r.push([tp.childNodes.length, tp.children.length - 1, tp.innerHTML].join());
            tp.lastChild.remove(); tp.content.lastChild.remove();
            var c = tp.cloneNode(true), shallow = tp.cloneNode(false);
            r.push([c.content.childNodes.length, c.childNodes.length, c.content.firstChild.nodeName, c.firstChild.nodeName, c.textContent, c.content.firstChild === tp.content.firstChild].join());
            var mo = new MutationObserver(function () {}); mo.observe(tp.content, { childList: true });
            tp.innerHTML = '<a></a>'; var recs = mo.takeRecords(); mo.disconnect();
            r.push(recs.length === 1 && recs[0].target === tp.content && shallow.content.childNodes.length === 0 ? 'content' : 'records ' + recs.length);
            return r.join('|'); });
        t('innerHTML of a script is text', '1,3,<b>x</b>', function () { var s = document.createElement('script'); s.innerHTML = '<b>x</b>';
            return [s.childNodes.length, s.firstChild.nodeType, s.innerHTML].join(); });
        t('outerHTML', '<p id="q"><i>x</i></p>|<u>1</u><u>2</u>t|true', function () { var d = document.createElement('div'); d.innerHTML = '<p id=q><i>x</i></p>t';
            var p = d.firstChild, before = p.outerHTML; p.outerHTML = '<u>1</u><u>2</u>'; return [before, d.innerHTML, p.parentNode === null].join('|'); });
        t('outerHTML without parent', '<p></p>', function () { var p = document.createElement('p'); p.outerHTML = '<b></b>'; return p.outerHTML; });
        t('outerHTML under the document', 'THROW NoModificationAllowedError', function () { document.documentElement.outerHTML = '<html></html>'; });
        t('insertAdjacentHTML', '<s></s>s<p>1z<em></em>0</p>e<!--a-->', function () { var d = document.createElement('div'); d.innerHTML = '<p>0</p>';
            var p = d.firstChild; p.insertAdjacentHTML('beforebegin', '<s></s>s'); p.insertAdjacentHTML('afterbegin', '1z<em></em>');
            p.insertAdjacentHTML('afterend', '<!--a-->'); p.insertAdjacentHTML('afterEnd', 'e'); return d.innerHTML; });
        t('insertAdjacentHTML errors', 'THROW SyntaxError,THROW NoModificationAllowedError', function () { var p = document.createElement('p'), r = [];
            try { p.insertAdjacentHTML('inside', 'x'); r.push('none'); } catch (e) { r.push('THROW ' + e.name); }
            try { p.insertAdjacentHTML('afterend', 'x'); r.push('none'); } catch (e) { r.push('THROW ' + e.name); }
            return r.join(); });
        var html = [], htmlContent = [], htmlTarget = document.createElement('div'); document.body.appendChild(htmlTarget);
        try {
        htmlTarget.innerHTML = '<p>1</p><p>2</p>';
        var htmlObserver = new MutationObserver(function (records) {
            records.forEach(function (r) {
                var names = function (list) { return Array.prototype.map.call(list, function (n) { return n.nodeName; }).join(','); };
                html.push(r.type + ':' + (r.target === htmlTarget ? 'T' : r.target.nodeName) + ':' + r.addedNodes.length + '+' + names(r.addedNodes)
                          + ':' + r.removedNodes.length + '-' + names(r.removedNodes)); }); });
        htmlObserver.observe(htmlTarget, { childList: true, subtree: true });
        htmlTarget.innerHTML = '<i>x</i>t<b>y</b><!--c-->';
        htmlContent.push(htmlTarget.innerHTML);
        htmlTarget.firstChild.outerHTML = '<u>1</u><u>2</u>';
        htmlTarget.querySelector('b').insertAdjacentHTML('afterend', '<s></s>s');
        htmlTarget.firstChild.insertAdjacentHTML('beforeend', 'z<em></em>');
        htmlContent.push(htmlTarget.innerHTML);
        htmlTarget.innerHTML = '';
        htmlContent.push(htmlTarget.innerHTML, htmlTarget.childNodes.length);
        } catch (e) { failures.push('markup setup: ' + (e && e.name) + ': ' + (e && e.message) + ' step ' + htmlContent.length + ' ' + html.length); }
        // Mutation observers, checked after their microtask.
        var mo = [], target = document.createElement('div'); document.body.appendChild(target);
        var observer = new MutationObserver(function (records, self) {
            records.forEach(function (r) {
                var names = function (list) { return Array.prototype.map.call(list, function (n) { return n.nodeName; }).join(','); };
                mo.push(r.type + ':' + (r.attributeName || '') + ':' + r.oldValue + ':+' + names(r.addedNodes) + '-' + names(r.removedNodes)
                        + ':' + (r.previousSibling && r.previousSibling.nodeName) + ':' + (r.nextSibling && r.nextSibling.nodeName) + ':' + (self === observer));
            }); });
        observer.observe(target, { childList: true, attributeOldValue: true, characterDataOldValue: true, subtree: true });
        target.setAttribute('x', '1');
        target.setAttribute('x', '2');
        var t1 = target.appendChild(new Text('hi'));
        t1.data = 'ho';
        var frag = document.createDocumentFragment(); frag.append(document.createElement('i'), document.createElement('b'));
        target.appendChild(frag);
        target.replaceChild(document.createElement('u'), t1);
        target.textContent = '';
        var taken = new MutationObserver(function () { mo.push('taken observer called'); });
        taken.observe(target, { attributes: true, attributeFilter: ['keep'] });
        target.setAttribute('drop', '1'); target.setAttribute('keep', '1');
        var takenRecords = taken.takeRecords();
        var outer = document.createElement('div'), inner = outer.appendChild(document.createElement('span')), transient = [];
        new MutationObserver(function (records) { records.forEach(function (r) { transient.push(r.target.nodeName + ':' + (r.attributeName || r.type)); }); })
            .observe(outer, { subtree: true, attributes: true, childList: true });
        outer.removeChild(inner); inner.setAttribute('y', '1');
        var order = [];
        Promise.resolve().then(function () { order.push('promise'); });
        new MutationObserver(function () { order.push('mo'); }).observe(outer, { attributes: true });
        outer.setAttribute('o', '1');
        // After the mutation observer microtask (queued with the first record above).
        queueMicrotask(function () {
            inner.setAttribute('z', '1');
            queueMicrotask(function () {
                t('MO records', [
                    'attributes:x:null:+-:null:null:true', 'attributes:x:1:+-:null:null:true', 'childList::null:+#text-:null:null:true',
                    'characterData::hi:+-:null:null:true', 'childList::null:+I,B-:#text:null:true', 'childList::null:+U-#text:null:I:true',
                    'childList::null:+-U,I,B:null:null:true', 'attributes:drop:null:+-:null:null:true',
                    'attributes:keep:null:+-:null:null:true'].join('/'), function () { return mo.join('/'); });
                t('MO takeRecords and attributeFilter', '1,keep', function () { return [takenRecords.length, takenRecords[0] && takenRecords[0].attributeName].join(); });
                t('MO transient observer', 'DIV:childList,SPAN:y,DIV:o', function () { return transient.join(); });
                t('MO microtask order', 'mo,promise', function () { return order.join(); });
                t('CE innerHTML upgrade', 'ctor:5,attr:foo:null:5,connected', function () { return ceInner.join(); });
                t('markup MO records', ['childList:T:4+I,#text,B,#comment:2-P,P', 'childList:T:2+U,U:1-I', 'childList:T:2+S,#text:0-',
                    'childList:U:2+#text,EM:0-', 'childList:T:0+:7-U,U,#text,B,S,#text,#comment'].join('/'), function () { return html.join('/'); });
                t('markup content', '<i>x</i>t<b>y</b><!--c-->|<u>1z<em></em></u><u>2</u>t<b>y</b><s></s>s<!--c-->||0', function () { return htmlContent.join('|'); });
                t('intl number 64-bit', '625,791,629,091', function () { return new Intl.NumberFormat('en-US').format(625791629091); });
                t('intl datetimeformat', 'December 11, 2026|Dec 12', function () {
                    return [
                        new Intl.DateTimeFormat('en-US', { year: 'numeric', month: 'long', day: 'numeric', timeZone: 'UTC' }).format(new Date('2026-12-11T12:00:00Z')),
                        new Intl.DateTimeFormat('en-US', { month: 'short', day: 'numeric', timeZone: 'UTC' }).format(new Date('2026-12-12T12:00:00Z'))
                    ].join('|');
                });
                t('date toLocale', 'Dec 11', function () {
                    return new Date('2026-12-11T12:00:00Z').toLocaleDateString('en-US', { month: 'short', day: 'numeric', timeZone: 'UTC' });
                });
                t('style setter', 'red', function () {
                    var s = document.createElement('div');
                    s.style = 'color: red';
                    return s.style.color;
                });
                t('track and media textTracks', '1|showing|true|0|hidden|ok', function () {
                    var v = document.createElement('video');
                    var tr = document.createElement('track');
                    tr.kind = 'captions'; tr.srclang = 'en'; tr.default = true;
                    v.appendChild(tr);
                    var list = v.textTracks;
                    var mode0 = list[0].mode;
                    list[0].mode = 'hidden';
                    return [list.length, mode0, list[0] === tr.track, tr.readyState, list[0].mode, typeof tr.track.addCue === 'function' ? 'ok' : 'no'].join('|');
                });
                t('new.target strict', 'call|ctor|other', function () {
                    function G() { 'use strict'; return new.target === G ? 'ctor' : (new.target === undefined ? 'call' : 'other'); }
                    var obj = { fn: G };
                    return [G(), (new G()).toString ? (function () { function C() { 'use strict'; this.k = new.target === C ? 'ctor' : 'other'; } return (new C()).k; })() : 'err', (function () { function D() { 'use strict'; this.k = new.target === Date ? 'other' : 'bad'; } return Reflect.construct(D, [], Date).k; })()].join('|');
                });
                t('intl datetimeformat en-CA', '2026-12-12', function () {
                    return new Intl.DateTimeFormat('en-CA', { timeZone: 'America/New_York', year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date('2026-12-13T02:50:00Z'));
                });
                t('bind fast and slow', '42:10|42:15', function () {
                    var obj = { v: 42 };
                    var f = function (a, b) { return this.v + ':' + (a + b); };
                    var b0 = f.bind(obj);
                    var b1 = f.bind(obj, 10);
                    return b0(4, 6) + '|' + b1(5);
                });
                t('negative smi setter return', '-1|-42|-134217728', function () {
                    var o = { _v: 0, set x(v) { this._v = v; return 999; } };
                    var p = {};
                    return [(o.x = -1), (p.a = -42), (o.x = -134217728)].join('|');
                });
                t('block-scoped class decl', '2', function () {
                    'use strict';
                    var r = 0;
                    if (true) { class C { a() { return 1; } } r += new C().a(); }
                    if (true) { class C { a() { return 2; } } r = new C().a(); }
                    return String(r);
                });
                t('regex Pattern_Syntax', 'true|true|false', function () {
                    return [/\p{Pattern_Syntax}/u.test('!'), /\p{Pat_Syn}/u.test('='), /\p{Pattern_Syntax}/u.test('a')].join('|');
                });
                t('DOMRect mutable and static', 'true|1|2|3|4|10|20|30|40|10|40|60|20|5|6|7|8', function () {
                    var r = new DOMRect(1, 2, 3, 4);
                    var isRo = r instanceof DOMRectReadOnly;
                    var init = [r.x, r.y, r.width, r.height].join('|');
                    r.x = 10; r.y = 20; r.width = 30; r.height = 40;
                    var f = DOMRect.fromRect({ x: 5, y: 6, width: 7, height: 8 });
                    return [isRo, init, r.x, r.y, r.width, r.height, r.left, r.right, r.bottom, r.top, f.x, f.y, f.width, f.height].join('|');
                });
                t('NodeIterator SHOW_COMMENT and Array toSorted/toReversed', 'c1|c2|c2|c1|1,2,3|3,1,2|3,2,1|1,2,3', function () {
                    var box = document.createElement('div');
                    box.appendChild(document.createComment('c1'));
                    var span = document.createElement('span');
                    span.appendChild(document.createComment('c2'));
                    box.appendChild(span);
                    var it = document.createNodeIterator(box, NodeFilter.SHOW_COMMENT);
                    var n1 = it.nextNode().data, n2 = it.nextNode().data, p1 = it.previousNode().data, p2 = it.previousNode().data;
                    var a = [3, 1, 2], s = a.toSorted(), b = [1, 2, 3], rev = b.toReversed();
                    return [n1, n2, p1, p2, s.join(','), a.join(','), rev.join(','), b.join(',')].join('|');
                });
                t('HTMLImageElement width and height attrs', '0|0|45|19|45|19', function () {
                    var im = new Image();
                    var z = [im.width, im.height];
                    im.width = 45; im.height = 19;
                    return z.concat([im.width, im.height, im.getAttribute('width'), im.getAttribute('height')]).join('|');
                });
                t('Intl NumberFormat percent and DisplayNames', '1.765399%|25%|percent|English|Swedish|English|United States|undefined', function () {
                    var pct = new Intl.NumberFormat('en-US', { style: 'percent', minimumFractionDigits: 6, maximumFractionDigits: 6 });
                    var pdef = new Intl.NumberFormat('en-US', { style: 'percent' });
                    var dl = new Intl.DisplayNames(['en'], { type: 'language' });
                    var dr = new Intl.DisplayNames(['en'], { type: 'region' });
                    var dn = new Intl.DisplayNames(['en'], { type: 'region', fallback: 'none' });
                    return [
                        pct.format(0.01765399),
                        pdef.format(0.25),
                        pdef.resolvedOptions().style,
                        dl.of('en'),
                        dl.of('sv'),
                        dl.of('en-US'),
                        dr.of('US'),
                        String(dn.of('ZZ'))
                    ].join('|');
                });
                t('HTMLElement innerText and matchMedia', 'hi|not all|false||true', function () {
                    var d = document.createElement('div');
                    d.innerText = 'hi';
                    var m1 = window.matchMedia({});
                    var m2 = window.matchMedia('');
                    return [d.innerText, m1.media, m1.matches, m2.media, m2.matches].join('|');
                });
                t('intl numberformat 1e12 and compact', '1,000,000,000,000|1 trillion|53M|1.5M', function () {
                    return [
                        new Intl.NumberFormat('en-US').format(1e12),
                        new Intl.NumberFormat('en-US', { notation: 'compact', compactDisplay: 'long', maximumFractionDigits: 1 }).format(1e12),
                        new Intl.NumberFormat('en-US', { notation: 'compact' }).format(53000000),
                        new Intl.NumberFormat('en-US', { notation: 'compact' }).format(1500000)
                    ].join('|');
                });
                t('jquery large html regex match', 'true|9011', function () {
                    var html = '<div>' + 'a'.repeat(9000) + '</div>\n';
                    var m = /^(?:\s*(<[\w\W]+>)[^>]*|#([\w-]+))$/.exec(html);
                    return [!!m, m ? m[1].length : 0].join('|');
                });
                t('JSON.parse large integers above 29-bit Smi', '1797124697000|-1797124697000|268435455|268435456|-268435456|-268435457', function () {
                    return [
                        JSON.parse('1797124697000'),
                        JSON.parse('-1797124697000'),
                        JSON.parse('268435455'),
                        JSON.parse('268435456'),
                        JSON.parse('-268435456'),
                        JSON.parse('-268435457')
                    ].join('|');
                });
                t('DOMParser XML MIME and Number precision/toLocaleString', 'feed|1|Hi|1.84|95,030', function () {
                    var xmlDoc = new DOMParser().parseFromString('<feed><entry><title>Hi</title><link href="x"/></entry></feed>', 'application/xml');
                    var rootTag = xmlDoc.documentElement ? xmlDoc.documentElement.tagName.toLowerCase() : '';
                    var entries = xmlDoc.querySelectorAll(':root > entry');
                    var title = entries.length ? entries[0].querySelector('title').textContent : '';
                    var pf = parseFloat((1.84).toFixed(2)).toString();
                    var ls = (95030).toLocaleString('en-US');
                    return [rootTag, entries.length, title, pf, ls].join('|');
                });
                t('strict block function decl does not clobber outer param', 'svelte-1fj0bgn|11|22', function () {
                    'use strict';
                    function jo(e, r, i) {
                        var d = {};
                        for (let a in r) {
                            if (r[a] != null) {
                                function i(...args) { return e[a].apply(this, args); }
                                d[a] = i;
                            }
                        }
                        return i + '|' + d.x(10) + '|' + d.y(20);
                    }
                    var obj = { x: function (v) { return v + 1; }, y: function (v) { return v + 2; } };
                    return jo(obj, { x: 1, y: 1 }, 'svelte-1fj0bgn');
                });
                document.title = failures.length ? failures.join(' || ') : 'ok';
            });
        });
        var ceInner = [];
        (function () { var holder = document.createElement('div'); document.body.appendChild(holder); var saved = ce; ce = ceInner;
            holder.innerHTML = '<x-a foo=5></x-a>';
            Promise.resolve().then(function () { ce = saved; }); })();
        </script></body>"""
    try
        App.EngineVm.configureVm()
        let doc =
            match App.EngineVm.tryOpenDocument("https://example.invalid/dom-bindings", source) with
            | Ok d -> d
            | Error why -> failwith why
        let bindings =
            try
                let title = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                if title = "ok" then
                    printfn "PASS engine-vm dom bindings"
                    true
                else
                    for failure in title.Split(" || ") do eprintfn "FAIL engine-vm dom bindings: %s" failure
                    false
            finally doc.Dispose()
        bindings && runCanvas () && runResizeObserver () && runBatch50BrowserSpeedAndCompat () && runTextEditing () && runPageConsole () && runErrorEvents () && runWptUrl () && runWptImportMaps () && runWasmThreadsWorkers () && runWebRtcLoopback () && runCmdBufRoundTrip () && runWebRtcMediaLoopback ()
    with ex ->
        eprintfn "FAIL engine-vm dom bindings: %s" ex.Message
        false

/// DOM events in F# (engine/dom/Events.fs): listeners, dispatch through the tree, shadow roots
/// and the window, event handlers (IDL and content attributes), AbortSignal, the events the host
/// fires (a click, a key, the lifecycle events).
let runDomEvents () =
    let source = """<!doctype html><title>pending</title>
        <body onload="lifecycle.push('body-onload:' + (event.target === document) + ':' + (this === window))">
        <div id=outer><div id=inner><button id=btn style="position:absolute;left:10px;top:10px;width:100px;height:40px"
            onclick="clicks.push('attr:' + event.type + ':' + event.isTrusted + ':' + (this === btn))">B</button></div></div>
        <a id=lnk href="https://example.invalid/next" style="position:absolute;left:10px;top:100px;width:100px;height:30px;display:block">L</a>
        <a id=lnk2 href="https://example.invalid/blocked" onclick="return false" style="position:absolute;left:10px;top:150px;width:100px;height:30px;display:block">M</a>
        <div id=selectable style="position:absolute;left:20px;top:200px;font:20px monospace">selectable text</div>
        <script>
        var failures = [], lifecycle = [], clicks = [];
        function t(name, expected, f) {
            var r;
            try { r = String(f()); } catch (e) { r = 'THROW ' + (e && e.name) + ' ' + (e && e.message); }
            if (r !== expected) failures.push(name + ': got ' + r + ' expected ' + expected);
        }
        var btn = document.getElementById('btn'), outer = document.getElementById('outer'), inner = document.getElementById('inner');
        document.addEventListener('DOMContentLoaded', function (e) { lifecycle.push('dcl:' + e.isTrusted + ':' + (e.target === document)); });
        document.onreadystatechange = function () { lifecycle.push('rs:' + document.readyState); };
        window.addEventListener('load', function (e) {
            lifecycle.push('load:' + (e.target === document) + ':' + (e.currentTarget === window) + ':' + e.eventPhase); });
        t('interfaces', 'function,function,true,true,true,true,true,2', function () {
            return [typeof EventTarget, typeof CustomEvent, Object.getPrototypeOf(Node.prototype) === EventTarget.prototype,
                new MouseEvent('x') instanceof UIEvent, new UIEvent('x') instanceof Event, window instanceof EventTarget,
                document instanceof EventTarget, Event.AT_TARGET].join(); });
        t('interface constructors versus exported operations', 'true,true,true,true', function () {
            function constructible(f) {
                try { Reflect.construct(Object, [], f); return true; }
                catch (e) { if (!(e instanceof TypeError)) throw e; return false; }
            }
            return [constructible(Event), constructible(Option), !constructible(Event.prototype.preventDefault),
                    !constructible(HTMLSelectElement.prototype.remove)].join(); });
        t('event defaults', 'x,false,false,false,false,0,null,null,true,false,number,false', function () { var e = new Event('x');
            return [e.type, e.bubbles, e.cancelable, e.composed, e.defaultPrevented, e.eventPhase, String(e.target), String(e.currentTarget),
                e.returnValue, e.isTrusted, typeof e.timeStamp, e.cancelBubble].join(); });
        t('event init', 'true,true,true', function () { var e = new Event('x', { bubbles: 1, cancelable: 'y', composed: {} });
            return [e.bubbles, e.cancelable, e.composed].join(); });
        t('event constructor errors', 'THROW TypeError,THROW TypeError', function () { var r = [];
            try { new Event(); r.push('none'); } catch (e) { r.push('THROW ' + e.name); }
            try { Event('x'); r.push('none'); } catch (e) { r.push('THROW ' + e.name); }
            return r.join(); });
        t('capture/bubble order', 'w-c1,d-c1,o-c1,i-c2,i-b2,o-b3,d-b3,w-b3|w-c1,d-c1,o-c1,i-c2,i-b2', function () {
            var r = [];
            function on(target, name, capture) { target.addEventListener('order', function (e) { r.push(name + e.eventPhase); }, capture); }
            on(window, 'w-c', true); on(window, 'w-b', false); on(document, 'd-c', true); on(document, 'd-b', false);
            on(outer, 'o-c', true); on(outer, 'o-b', false); on(inner, 'i-b', false); on(inner, 'i-c', true);
            inner.dispatchEvent(new Event('order', { bubbles: true })); r.push('|');
            inner.dispatchEvent(new Event('order'));
            return r.join().replace(',|,', '|'); });
        t('composedPath', 'DIV,DIV,BODY,HTML,#document,window|0', function () { var p, e = new Event('cp');
            inner.addEventListener('cp', function (ev) { p = ev.composedPath().map(function (n) { return n === window ? 'window' : n.nodeName; }); });
            inner.dispatchEvent(e); return p.join() + '|' + e.composedPath().length; });
        t('stopPropagation / stopImmediatePropagation', 'a,b,A|true,false', function () {
            var d = document.createElement('div'), c = d.appendChild(document.createElement('span')), r = [];
            c.addEventListener('y', function (e) { r.push('a'); e.stopPropagation(); });
            c.addEventListener('y', function () { r.push('b'); });
            d.addEventListener('y', function () { r.push('parent'); });
            c.dispatchEvent(new Event('y', { bubbles: true }));
            c.addEventListener('z', function (e) { r.push('A'); e.stopImmediatePropagation(); });
            c.addEventListener('z', function () { r.push('B'); });
            d.addEventListener('z', function () { r.push('P'); });
            c.dispatchEvent(new Event('z', { bubbles: true }));
            var during, e = new Event('w', { bubbles: true });
            c.addEventListener('w', function (ev) { ev.cancelBubble = true; during = ev.cancelBubble; });
            d.addEventListener('w', function () { r.push('W'); });
            c.dispatchEvent(e);
            return r.join() + '|' + during + ',' + e.cancelBubble; });
        t('once', '1,1', function () { var n = 0, m = 0, et = new EventTarget();
            et.addEventListener('o', function () { n++; }, { once: true });
            et.dispatchEvent(new Event('o')); et.dispatchEvent(new Event('o'));
            et.addEventListener('p', function () { m++; if (m < 3) et.dispatchEvent(new Event('p')); }, { once: true });
            et.dispatchEvent(new Event('p'));
            return [n, m].join(); });
        t('duplicate listeners', '2', function () { var n = 0, et = new EventTarget(); function f() { n++; }
            et.addEventListener('d', f); et.addEventListener('d', f, false); et.addEventListener('d', f, { capture: true });
            et.dispatchEvent(new Event('d')); return n; });
        t('passive ignores preventDefault', 'false,true|true,false,false', function () { var et = new EventTarget(), passive, active;
            et.addEventListener('q', function (e) { e.preventDefault(); passive = e.defaultPrevented; }, { passive: true });
            var notCanceled = et.dispatchEvent(new Event('q', { cancelable: true }));
            et.addEventListener('r', function (e) { e.returnValue = false; active = e.defaultPrevented; });
            var e = new Event('r', { cancelable: true }), result = et.dispatchEvent(e);
            return [passive, notCanceled].join() + '|' + [active, result, e.returnValue].join(); });
        t('signal abort', '1,true,AbortError,abort:true,0,r,THROW', function () { var ac = new AbortController(), k = 0, et = new EventTarget(), r = [];
            et.addEventListener('s', function () { k++; }, { signal: ac.signal });
            ac.signal.onabort = function (e) { r.push('abort:' + e.isTrusted); };
            et.dispatchEvent(new Event('s')); ac.abort(); et.dispatchEvent(new Event('s'));
            var late = 0; et.addEventListener('s', function () { late++; }, { signal: ac.signal }); et.dispatchEvent(new Event('s'));
            var thrown; try { AbortSignal.abort('r').throwIfAborted(); } catch (x) { thrown = 'THROW'; }
            return [k, ac.signal.aborted, ac.signal.reason.name, r.join(), late, AbortSignal.abort('r').reason, thrown].join(); });
        t('AbortSignal.any', 'false,true,x', function () { var a = new AbortController(), b = new AbortController(), any = AbortSignal.any([a.signal, b.signal]);
            var before = any.aborted; b.abort('x'); return [before, any.aborted, any.reason].join(); });
        t('remove during dispatch', 'a,|,a,c', function () { var et = new EventTarget(), r = [];
            function a() { r.push('a'); et.removeEventListener('x', b); et.addEventListener('x', c); }
            function b() { r.push('b'); }
            function c() { r.push('c'); }
            et.addEventListener('x', a); et.addEventListener('x', b);
            et.dispatchEvent(new Event('x')); r.push('|'); et.dispatchEvent(new Event('x'));
            return r.join(); });
        t('re-entrant dispatch', 'o1:2,i:inner,o2:outer:true,InvalidStateError', function () { var et = new EventTarget(), r = [];
            et.addEventListener('outer', function (e) { r.push('o1:' + e.eventPhase); et.dispatchEvent(new Event('inner'));
                r.push('o2:' + e.type + ':' + (e.currentTarget === et)); });
            et.addEventListener('inner', function (e) { r.push('i:' + e.type); });
            var ev = new Event('again');
            et.addEventListener('again', function () { try { et.dispatchEvent(ev); r.push('no'); } catch (x) { r.push(x.name); } });
            et.dispatchEvent(new Event('outer')); et.dispatchEvent(ev);
            return r.join(); });
        t('handleEvent objects', 'obj:true', function () { var et = new EventTarget(), r = [];
            var o = { handleEvent: function (e) { r.push('obj:' + (this === o)); } };
            et.addEventListener('h', o); et.dispatchEvent(new Event('h')); return r.join(); });
        t('listener exceptions are reported', 'error:thrown:true,after,true', function () { var et = new EventTarget(), r = [];
            et.addEventListener('e', function () { throw new Error('thrown'); });
            et.addEventListener('e', function () { r.push('after'); });
            window.addEventListener('error', function (e) { r.push('error:' + e.error.message + ':' + (e instanceof ErrorEvent)); e.preventDefault(); }, { once: true });
            var result = et.dispatchEvent(new Event('e'));
            return r.join() + ',' + result; });
        t('handler position', 'L1,P2,L2|L1,L2,P3', function () { var h = document.createElement('div'), r = [];
            h.addEventListener('click', function () { r.push('L1'); });
            h.onclick = function () { r.push('P'); };
            h.addEventListener('click', function () { r.push('L2'); });
            h.onclick = function () { r.push('P2'); };
            h.dispatchEvent(new MouseEvent('click')); r.push('|');
            h.onclick = null; h.onclick = function () { r.push('P3'); };
            h.dispatchEvent(new MouseEvent('click'));
            return r.join().replace(',|,', '|'); });
        t('content attribute handler', 'function,onclick,attr:true:click,false,true,null,null', function () {
            var g = document.createElement('div'), r = [];
            window.__r = r;
            g.setAttribute('onclick', '__r.push("attr:" + (this === g2) + ":" + event.type); return false;');
            window.g2 = g;
            var kind = typeof g.onclick, name = g.onclick.name, e = new Event('click', { cancelable: true }), result = g.dispatchEvent(e);
            g.removeAttribute('onclick'); var removed = g.onclick;
            g.onclick = 'x';
            return [kind, name, r.join(), result, e.defaultPrevented, String(removed), String(g.onclick)].join(); });
        t('content attribute is lazy and ordered', 'L1,A,L2|L1,L2', function () { var g = document.createElement('div'), r = [];
            window.__r2 = r;
            g.addEventListener('x', function () { r.push('L1'); });
            g.setAttribute('onx', 'bogus');
            g.setAttribute('onclick', '__r2.push("A")');
            g.addEventListener('click', function () { r.push('L1'); });
            r.length = 0;
            var h = document.createElement('div'); h.addEventListener('click', function () { r.push('L1'); });
            h.setAttribute('onclick', '__r2.push("A")'); h.addEventListener('click', function () { r.push('L2'); });
            h.dispatchEvent(new Event('click')); r.push('|');
            h.removeAttribute('onclick'); h.dispatchEvent(new Event('click'));
            return r.join().replace(',|,', '|'); });
        t('content attribute scope', 'DIV,x', function () { var g = document.createElement('div'); g.id = 'x'; window.__s = [];
            g.setAttribute('onclick', '__s.push(nodeName, id)'); g.dispatchEvent(new Event('click')); return __s.join(); });
        t('window.event', 'undefined,true,true,true,undefined,undefined', function () {
            var d = document.createElement('div'), seen = [];
            d.addEventListener('x', function (e) {
                seen.push(window.event === e);
                d.addEventListener('y', function (f) { seen.push(window.event === f); });
                d.dispatchEvent(new Event('y'));
                seen.push(window.event === e); });
            seen.push(String(window.event)); d.dispatchEvent(new Event('x')); seen.push(String(window.event));
            var host = document.createElement('div'), sr = host.attachShadow({ mode: 'open' }), sp = sr.appendChild(document.createElement('span'));
            sp.addEventListener('z', function () { seen.push(String(window.event)); });
            sp.dispatchEvent(new Event('z'));
            return seen.join(); });
        t('slots in the event path', 'slot:true,root:true,host:true|SPAN>SLOT>#document-fragment>DIV>BODY>HTML>#document>window|true,true', function () {
            var host = document.createElement('div'); document.body.appendChild(host);
            var sr = host.attachShadow({ mode: 'open' }), slot = sr.appendChild(document.createElement('slot')), other = sr.appendChild(document.createElement('slot'));
            slot.setAttribute('name', 'a');
            var child = host.appendChild(document.createElement('span')); child.setAttribute('slot', 'a');
            var r = [], path;
            slot.addEventListener('e', function (e) { r.push('slot:' + (e.target === child)); });
            sr.addEventListener('e', function (e) { r.push('root:' + (e.target === child)); });
            host.addEventListener('e', function (e) { r.push('host:' + (e.target === child)); });
            child.addEventListener('e', function (e) { path = e.composedPath().map(function (n) { return n.nodeName || 'window'; }).join('>'); });
            child.dispatchEvent(new Event('e', { bubbles: true }));
            var assigned = child.assignedSlot === slot, text = host.appendChild(document.createTextNode('t')).assignedSlot === other;
            host.remove();
            return r.join() + '|' + path + '|' + assigned + ',' + text; });
        t('isTrusted unforgeable', 'true,false,false,true,true,boolean,false:boolean', function () {
            var e = new Event('x'), d = Object.getOwnPropertyDescriptor(e, 'isTrusted'), c = new CustomEvent('y');
            var threw = (delete e.isTrusted) + ':' + typeof e.isTrusted;
            return [!!d && typeof d.get === 'function', d.configurable, 'isTrusted' in Event.prototype, d.enumerable,
                Object.getOwnPropertyDescriptor(c, 'isTrusted').get === d.get, typeof c.isTrusted, threw].join(); });
        t('no microtask checkpoint inside script dispatch', 'first,second', function () {
            var d = document.createElement('div'), r = [];
            d.addEventListener('m', function () { Promise.resolve().then(function () { r.push('micro'); }); r.push('first'); });
            d.addEventListener('m', function () { r.push('second'); });
            d.dispatchEvent(new Event('m'));
            return r.join(); });
        t('checkbox activation', 'true,input+change|false,true,', function () {
            var cb = document.createElement('input'), ev = [], r = [];
            cb.setAttribute('type', 'checkbox'); document.body.appendChild(cb);
            cb.addEventListener('input', function (e) { ev.push(e.type); });
            cb.addEventListener('change', function (e) { ev.push(e.type); });
            cb.click(); r.push(cb.checked, ev.join('+')); ev = [];
            var seen;
            cb.addEventListener('click', function (e) { seen = cb.checked; e.preventDefault(); });
            cb.click(); cb.remove();
            return r.join() + '|' + [seen, cb.checked, ev.join('+')].join(); });
        t('submit button activation', 'submit:true:true,|', function () {
            var f = document.createElement('form'), b = f.appendChild(document.createElement('button')), r = [];
            document.body.appendChild(f);
            f.addEventListener('submit', function (e) { r.push('submit:' + (e.submitter === b) + ':' + e.isTrusted); e.preventDefault(); });
            b.click(); r.push('|');
            b.addEventListener('click', function (e) { e.preventDefault(); }); b.click();
            f.remove(); return r.join(); });
        t('svg and frameset handlers', 'function,true,true,true,true,true,true', function () {
            var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg'), hit = 0;
            svg.onclick = function () { hit++; }; svg.dispatchEvent(new Event('click'));
            var r = [typeof svg.onclick, hit === 1, svg instanceof SVGElement, !(document.createElement('div') instanceof SVGElement)];
            svg.setAttribute('onclick', 'window.__svgThis = this'); svg.dispatchEvent(new Event('click'));
            var fs = document.createElement('frameset'), f = function () {};
            fs.onhashchange = f; var same = window.onhashchange === f; window.onhashchange = null;
            r.push(fs instanceof HTMLFrameSetElement, same, window.__svgThis === svg);
            return r.join(); });
        t('handler body cannot break out', 'null,0,null,0,null,0', function () { var g = document.createElement('div'), r = [];
            window.__inj = 0;
            var quiet = function (e) { e.preventDefault(); }; window.addEventListener('error', quiet);
            ['}); __inj = 1; (function(){', '*/ __inj = 2; /*', '} __inj = 3; {'].forEach(function (body) {
                g.setAttribute('onclick', body); r.push(String(g.onclick)); g.dispatchEvent(new Event('click')); r.push(__inj); });
            window.removeEventListener('error', quiet);
            return r.join(); });
        t('handler scope order', 'input,form,doc|el,doc', function () {
            var f = document.createElement('form'), i = f.appendChild(document.createElement('input')), d = document.createElement('div'), r = [];
            window.__r3 = r; document.__s = 'doc'; f.__s = 'form'; i.__s = 'input'; f.__f = 'form'; document.__f = 'doc'; document.__d = 'doc'; d.__s = 'el';
            i.setAttribute('onclick', '__r3.push(__s, __f, __d)'); i.dispatchEvent(new Event('click')); r.push('|');
            d.setAttribute('onclick', '__r3.push(__s, __f)'); d.dispatchEvent(new Event('click'));
            delete document.__s; delete document.__f; delete document.__d;
            return r.join().replace(',|,', '|'); });
        t('handler this and return false', 'true,false,true', function () { var g = document.createElement('div'), r = [];
            window.__g4 = g; window.__r4 = r;
            g.setAttribute('onclick', '__r4.push(this === __g4); return false;');
            var e = new Event('click', { cancelable: true }), result = g.dispatchEvent(e);
            return [r[0], result, e.defaultPrevented].join(); });
        t('window onerror content attribute parameters', 'function,string,,0,0,x,true', function () {
            document.body.setAttribute('onerror', 'window.__oe = [typeof event, source, lineno, colno, error && error.message].join(); return true;');
            var kind = typeof window.onerror;
            reportError(new Error('x'));
            document.body.removeAttribute('onerror');
            return [kind, window.__oe.split(',')[0] === 'string' ? 'string' : window.__oe].concat(window.__oe.split(',').slice(1)).concat([window.onerror === null]).join(); });
        t('handler syntax error', 'null', function () { var g = document.createElement('div');
            window.addEventListener('error', function (e) { e.preventDefault(); }, { once: true });
            g.setAttribute('onclick', 'this is not javascript('); return g.onclick; });
        t('body reflects window handlers', 'true,true,false', function () { var f = function () {};
            document.body.onresize = f; var same = window.onresize === f; window.onresize = null;
            document.body.onclick = f; return [same, document.body.onclick === f, window.onclick === f].join(); });
        t('onerror arguments', 'string,boom,true', function () { var r = [];
            window.onerror = function (msg, src, line, col, err) { r.push(typeof msg, err && err.message); return true; };
            reportError(new Error('boom')); window.onerror = null;
            return r.concat([typeof window.onerror === 'object']).join(); });
        t('CustomEvent detail', '1,true,null,c,9', function () { var ce = new CustomEvent('c', { detail: { x: 1 } });
            var old = new CustomEvent('o'); old.initCustomEvent('o', false, false, 9);
            return [ce.detail.x, ce instanceof Event, String(new CustomEvent('c').detail), ce.type, old.detail].join(); });
        t('new EventTarget and subclasses', 'true,7,true,my,3,true', function () {
            class Emitter extends EventTarget { constructor() { super(); this.v = 7; } }
            class MyEvent extends Event { constructor() { super('my'); this.extra = 3; } }
            var em = new Emitter(), got;
            em.addEventListener('my', function (e) { got = e.target === em && this === em && e instanceof MyEvent; });
            var ev = new MyEvent(); em.dispatchEvent(ev);
            return [em instanceof EventTarget, em.v, got, ev.type, ev.extra, ev instanceof Event].join(); });
        t('detached tree', 'DIV1,I2,P3,DIV3|I,P,DIV', function () {
            var root = document.createElement('div'), mid = root.appendChild(document.createElement('p')), leaf = mid.appendChild(document.createElement('i')), r = [], p;
            root.addEventListener('d', function (e) { r.push(e.currentTarget.nodeName + e.eventPhase); }, true);
            [leaf, mid, root].forEach(function (n) { n.addEventListener('d', function (e) { r.push(e.currentTarget.nodeName + e.eventPhase); }); });
            document.addEventListener('d', function () { r.push('document'); });
            leaf.addEventListener('d', function (e) { p = e.composedPath().map(function (n) { return n.nodeName; }); });
            leaf.dispatchEvent(new Event('d', { bubbles: true }));
            return r.join() + '|' + p.join(); });
        t('shadow retargeting', 'span:true,host:true,doc:true|span:true', function () {
            var host = document.createElement('div'); document.body.appendChild(host);
            var sr = host.attachShadow({ mode: 'open' }), sp = document.createElement('span'); sr.appendChild(sp);
            var r = [];
            host.addEventListener('s', function (e) { r.push('host:' + (e.target === host)); });
            sp.addEventListener('s', function (e) { r.push('span:' + (e.target === sp)); });
            document.addEventListener('s', function (e) { r.push('doc:' + (e.target === host)); });
            sp.dispatchEvent(new Event('s', { bubbles: true, composed: true })); r.push('|');
            sp.dispatchEvent(new Event('s', { bubbles: true }));
            host.remove();
            return r.join().replace(',|,', '|'); });
        t('MouseEvent init', '5,6,2,true,null,MouseEvent,13,0', function () {
            var e = new MouseEvent('click', { clientX: 5, clientY: 6, button: 2, ctrlKey: true });
            var k = new KeyboardEvent('keydown', { key: 'Enter', keyCode: 13 });
            return [e.clientX, e.y, e.button, e.getModifierState('Control'), String(e.relatedTarget), e.constructor.name, k.keyCode, k.location].join(); });
        document.addEventListener('mousedown', function (e) {
            clicks.push('down:' + e.isTrusted + ':' + (e instanceof MouseEvent) + ':' + e.clientX + ':' + (e.target === btn) + ':' + e.composed); }, true);
        btn.addEventListener('click', function (e) { clicks.push('click:' + e.isTrusted + ':' + e.eventPhase + ':' + e.button); });
        var order = [];
        btn.addEventListener('click', function () { Promise.resolve().then(function () { order.push('micro'); }); order.push('first'); });
        btn.addEventListener('click', function () { order.push('second'); });
        document.addEventListener('keydown', function (e) {
            t('host click', 'down:true:true:30:true:true,attr:click:true:true,click:true:2:0', function () { return clicks.slice(0, 3).join(); });
            t('host key', 'true,q,81,true', function () { return [e instanceof KeyboardEvent, e.key, e.keyCode, e.isTrusted].join(); });
            t('microtask checkpoint after a host listener', 'first,micro,second', function () { return order.join(); });
            t('lifecycle', 'dcl:true:true,rs:complete,body-onload:true:true,load:true:true:2', function () {
                return lifecycle.filter(function (x) { return x !== 'rs:interactive'; }).join(); });
            t('pointer text selection can be cleared from script', 'true,true,true,1,Range,false,true|0,None,true,true,', function () {
                var sel = document.getSelection(), text = document.getElementById('selectable').firstChild;
                var before = [sel === window.getSelection(), sel.anchorNode === text, sel.focusNode === text,
                    sel.rangeCount, sel.type, sel.isCollapsed, String(sel).length > 0];
                sel.removeAllRanges();
                return before.join() + '|' + [sel.rangeCount, sel.type, sel.isCollapsed, sel.anchorNode === null, String(sel)].join();
            });
            document.title = failures.length ? failures.join(' || ') : 'ok';
        });
        </script></body>"""
    try
        App.EngineVm.configureVm()
        let doc =
            match App.EngineVm.tryOpenDocument("https://example.invalid/dom-events", source) with
            | Ok d -> d
            | Error why -> failwith why
        try
            // Parsing, then the resource checkpoints that fire DOMContentLoaded and load.
            for _ in 1 .. 3 do
                doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                doc.Pump()
            doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
            doc.Input(Browser.VmWire.PointerDown(30.0, 20.0)) |> ignore
            doc.Input(Browser.VmWire.PointerUp(30.0, 20.0)) |> ignore
            // A link's activation behaviour (followed in the input's result), and a canceled one.
            let clickAt y =
                doc.Input(Browser.VmWire.PointerDown(30.0, y)) |> ignore
                (doc.Input(Browser.VmWire.PointerUp(30.0, y))).Navigate
            let followed = clickAt 110.0
            let blocked = clickAt 160.0
            doc.Input(Browser.VmWire.PointerDown(21.0, 210.0)) |> ignore
            doc.Input(Browser.VmWire.PointerMove(120.0, 210.0)) |> ignore
            doc.Input(Browser.VmWire.PointerUp(120.0, 210.0)) |> ignore
            doc.Input(Browser.VmWire.KeyDown("q", false, false)) |> ignore
            let title = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            let linkFailures =
                [ if followed <> Some "https://example.invalid/next" then sprintf "link activation: got %A" followed
                  if blocked.IsSome then sprintf "canceled link activation: got %A" blocked ]
            for failure in linkFailures do eprintfn "FAIL engine-vm dom events: %s" failure
            let dynamicStylesheetEventsOk =
                let directory = System.IO.Directory.CreateTempSubdirectory("browser-vm-link-events-")
                try
                    System.IO.File.WriteAllText(System.IO.Path.Combine(directory.FullName, "good.css"), "#box { width: 73px; height: 10px; }")
                    let html = """<!doctype html><html><head><title>waiting</title></head><body><div id="box"></div><script>
                        var results = [];
                        function addSheet(href, label) {
                            var link = document.createElement('link');
                            link.rel = 'stylesheet';
                            link.addEventListener('load', function () { results.push(label + ':load'); check(); });
                            link.addEventListener('error', function () { results.push(label + ':error'); check(); });
                            link.href = href;
                            document.head.appendChild(link);
                        }
                        function check() {
                            if (results.length === 2) {
                                results.sort();
                                document.title = results.join('|') + '|' + Math.round(document.getElementById('box').getBoundingClientRect().width);
                            }
                        }
                        addSheet('good.css', 'good');
                        addSheet('missing.css', 'missing');
                    </script></body></html>"""
                    let url = System.Uri(System.IO.Path.Combine(directory.FullName, "index.html")).AbsoluteUri
                    match App.EngineVm.tryOpenDocument(url, html) with
                    | Error why -> eprintfn "FAIL engine-vm dynamic link events: %s" why; false
                    | Ok linkDoc ->
                        try
                            let sw = System.Diagnostics.Stopwatch.StartNew()
                            let mutable title2 = "waiting"
                            while title2 = "waiting" && sw.ElapsedMilliseconds < 4000L do
                                linkDoc.Pump()
                                title2 <- (linkDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                                if title2 = "waiting" then System.Threading.Thread.Sleep 1
                            if title2 = "good:load|missing:error|73" then true
                            else
                                eprintfn "FAIL engine-vm dynamic link events: expected good:load|missing:error|73, got %s" title2
                                false
                        finally linkDoc.Dispose()
                finally directory.Delete true
            let webAnimationsOk =
                let html = """<!doctype html><html><head><title>waiting</title></head><body><div id="a"></div><script>
                    var log = [];
                    var unhandled = 0;
                    window.addEventListener('unhandledrejection', function () { unhandled++; });
                    var el = document.getElementById('a');
                    var finishedDone = false, canceledDone = false, promiseDone = false;
                    var a1 = el.animate([{ opacity: 1 }, { opacity: 0 }], { duration: 10 });
                    a1.onfinish = function () { log.push('finish:' + a1.playState); finishedDone = true; maybeDone(); };
                    a1.finished.then(function (v) { log.push('promise:' + (v === a1)); promiseDone = true; maybeDone(); });
                    var a2 = el.animate([{ opacity: 1 }, { opacity: 0 }], { duration: 500 });
                    a2.oncancel = function () { log.push('cancel:' + a2.playState); canceledDone = true; maybeDone(); };
                    a2.onfinish = function () { log.push('unexpected-finish'); };
                    a2.cancel();
                    function maybeDone() {
                        if (finishedDone && canceledDone && promiseDone) {
                            document.title = log.join('|') + '|unhandled:' + unhandled;
                        }
                    }
                </script></body></html>"""
                match App.EngineVm.tryOpenDocument("https://example.invalid/waapi", html) with
                | Error why -> eprintfn "FAIL engine-vm web animations: %s" why; false
                | Ok waDoc ->
                    try
                        let sw = System.Diagnostics.Stopwatch.StartNew()
                        let mutable title2 = "waiting"
                        while title2 = "waiting" && sw.ElapsedMilliseconds < 4000L do
                            waDoc.Pump()
                            title2 <- (waDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                            if title2 = "waiting" then System.Threading.Thread.Sleep 1
                        let expected = "cancel:idle|finish:finished|promise:true|unhandled:0"
                        if title2 = expected then true
                        else
                            eprintfn "FAIL engine-vm web animations: expected %s, got %s" expected title2
                            false
                    finally waDoc.Dispose()
            let dclMicrotaskOk =
                let html = """<!doctype html><html><head><title>waiting</title></head><body><script>
                    var ranAfter = false;
                    window.addEventListener('DOMContentLoaded', function () {
                        queueMicrotask(function () { throw new Error('boom_dcl'); });
                        queueMicrotask(function () { ranAfter = true; });
                    });
                    setTimeout(function () {
                        document.title = 'after:' + ranAfter;
                    }, 30);
                </script></body></html>"""
                match App.EngineVm.tryOpenDocument("https://example.invalid/dcl-microtask", html) with
                | Error why -> eprintfn "FAIL engine-vm dcl microtask: %s" why; false
                | Ok dclDoc ->
                    try
                        let sw = System.Diagnostics.Stopwatch.StartNew()
                        let mutable title2 = "waiting"
                        while title2 = "waiting" && sw.ElapsedMilliseconds < 4000L do
                            dclDoc.Pump()
                            title2 <- (dclDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                            if title2 = "waiting" then System.Threading.Thread.Sleep 1
                        if title2 = "after:true" then true
                        else
                            eprintfn "FAIL engine-vm dcl microtask: expected after:true, got %s" title2
                            false
                    finally dclDoc.Dispose()
            let batch7AsyncOk =
                let html = """<!doctype html><html><head><title>waiting</title></head><body><script>
                    var res = {};
                    window.addEventListener('load', function () {
                        setTimeout(function () {
                            var nav = performance.getEntriesByType('navigation')[0];
                            res.nav = !!(nav && nav.domContentLoadedEventStart > 0 && nav.loadEventEnd > 0);
                            checkDone();
                        }, 0);
                    });
                    var ctrl;
                    var s = new ReadableStream({ start: function(c) { ctrl = c; res.dsOpen = c.desiredSize; c.enqueue('a'); } });
                    var pair = s.tee();
                    var r1 = pair[0].getReader(), r2 = pair[1].getReader();
                    Promise.all([
                        r1.read().then(function(x1) {
                            return r1.read().then(function(x2) {
                                return r1.read().then(function(x3) { return x1.value + x2.value + ':' + x3.done; });
                            });
                        }),
                        r2.read().then(function(y1) {
                            return r2.read().then(function(y2) {
                                return r2.read().then(function(y3) { return y1.value + y2.value + ':' + y3.done; });
                            });
                        })
                    ]).then(function(vals) {
                        res.tee = vals[0] + '|' + vals[1] + ':' + ctrl.desiredSize;
                        checkDone();
                    });
                    ctrl.enqueue('b');
                    ctrl.close();

                    class UpperTransform extends TransformStream {
                        constructor() {
                            super({
                                async transform(chunk, controller) {
                                    controller.enqueue(chunk.toUpperCase());
                                }
                            });
                        }
                    }
                    var enc = new TextEncoder();
                    var srcStream = new ReadableStream({
                        start: function(c) {
                            c.enqueue(enc.encode('hi '));
                            c.enqueue(enc.encode('rsc'));
                            c.close();
                        }
                    });
                    var piped = srcStream.pipeThrough(new TextDecoderStream()).pipeThrough(new UpperTransform()).pipeThrough(new TextEncoderStream());
                    var pReader = piped.getReader();
                    var decOut = new TextDecoder();
                    function drainPipe(acc) {
                        return pReader.read().then(function(r) {
                            if (r.done) return acc;
                            return drainPipe(acc + decOut.decode(r.value, { stream: true }));
                        });
                    }
                    drainPipe('').then(function(txt) {
                        res.pipe = txt + ':' + (piped instanceof ReadableStream);
                        checkDone();
                    });

                    var wm = new WeakMap();
                    var dbName = 'batch7_idx_db_' + Date.now() + '_' + Math.floor(Math.random() * 1e6);
                    var req = indexedDB.open(dbName, 1);
                    req.onupgradeneeded = function(ev) {
                        var db = req.result;
                        var store = db.createObjectStore('items', { keyPath: 'id' });
                        var p = new Proxy(store, { get: function(t, k) { var v = t[k]; return typeof v === 'function' ? v.bind(t) : v; } });
                        wm.set(p, store);
                        for (var i = 0; i < 16; i++) wm.set({}, i);
                        res.wm = wm.has(p) && wm.get(p) === store;
                        var idx = store.createIndex('byName', 'name', { unique: false });
                        store.createIndex('tempIdx', ['a', 'b']);
                        res.hasIdxBefore = store.indexNames.contains('byName') && store.indexNames.contains('tempIdx');
                        store.deleteIndex('tempIdx');
                        res.hasIdxAfter = store.indexNames.contains('byName') && !store.indexNames.contains('tempIdx');
                        var opened = store.index('byName');
                        res.idxMeta = [opened instanceof IDBIndex, opened.name, opened.objectStore === store, opened.keyPath, opened.multiEntry, opened.unique].join(',');
                        store.put({ id: 1, name: 'alice' });
                        store.put({ id: 2, name: 'bob' });
                    };
                    req.onsuccess = function() {
                        var db = req.result;
                        var tx = db.transaction('items', 'readonly');
                        var idx = tx.objectStore('items').index('byName');
                        var g = idx.get('bob');
                        var c = idx.count();
                        g.onsuccess = function() { res.got = g.result && g.result.id; };
                        c.onsuccess = function() { res.cnt = c.result; };
                        tx.oncomplete = function() {
                            res.idbDone = true;
                            res.storeIter = Array.from(db.objectStoreNames).join(',');
                            db.close();
                            indexedDB.deleteDatabase(dbName);
                            checkDone();
                        };
                    };
                    function checkDone() {
                        if (res.nav && res.tee && res.idbDone && res.pipe) {
                            document.title = [res.nav, res.dsOpen, res.tee, res.pipe, res.storeIter, res.wm, res.hasIdxBefore, res.hasIdxAfter, res.idxMeta, res.got, res.cnt].join('|');
                        }
                    }
                </script></body></html>"""
                match App.EngineVm.tryOpenDocument("https://example.invalid/batch7-async", html) with
                | Error why -> eprintfn "FAIL engine-vm batch7 async: %s" why; false
                | Ok asyncDoc ->
                    try
                        let sw = System.Diagnostics.Stopwatch.StartNew()
                        let mutable title2 = "waiting"
                        while title2 = "waiting" && sw.ElapsedMilliseconds < 4000L do
                            asyncDoc.Pump()
                            title2 <- (asyncDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                            if title2 = "waiting" then System.Threading.Thread.Sleep 1
                        let expected = "true|1|ab:true|ab:true:0|HI RSC:true|items|true|true|true|true,byName,true,name,false,false|2|2"
                        if title2 = expected then true
                        else
                            eprintfn "FAIL engine-vm batch7 async: expected %s, got %s" expected title2
                            false
                    finally asyncDoc.Dispose()
            let autofocusPortOk =
                let html = """<!doctype html><html><head><title>waiting</title></head><body><input id="hid" type="hidden" autofocus><button disabled autofocus>x</button><input id="dispnone" autofocus style="display:none"><input id="af" autofocus><script>
                    window.addEventListener('DOMContentLoaded', function () {
                        var c1 = new MessageChannel(), c2 = new MessageChannel();
                        var out = [document.activeElement ? document.activeElement.id : 'none'];
                        c1.port2.onmessage = function (e) {
                            out.push(String(e.ports && e.ports.length === 1 && e.ports[0] === e.data.p));
                            e.ports[0].postMessage('pong');
                        };
                        c2.port1.onmessage = function (e) {
                            out.push(e.data);
                            document.title = out.join('|');
                        };
                        c1.port1.postMessage({ p: c2.port2 }, [c2.port2]);
                        try { c1.port1.postMessage(c2.port2, [c2.port2]); out.push('NOERR'); } catch (e) { out.push(e.name); }
                    });
                </script></body></html>"""
                match App.EngineVm.tryOpenDocument("https://example.invalid/autofocus-port", html) with
                | Error why -> eprintfn "FAIL engine-vm autofocus+port: %s" why; false
                | Ok apDoc ->
                    try
                        let sw = System.Diagnostics.Stopwatch.StartNew()
                        let mutable title2 = "waiting"
                        while title2 = "waiting" && sw.ElapsedMilliseconds < 4000L do
                            apDoc.Pump()
                            title2 <- (apDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                            if title2 = "waiting" then System.Threading.Thread.Sleep 1
                        let expected = "af|DataCloneError|true|pong"
                        if title2 = expected then true
                        else
                            eprintfn "FAIL engine-vm autofocus+port: expected %s, got %s" expected title2
                            false
                    finally apDoc.Dispose()
            let shadowTabOk =
                let html = """<!doctype html><html><head><title>tab</title></head><body><div id="host"></div><script>
                    var h = document.getElementById('host');
                    var sr = h.attachShadow({ mode: 'open' });
                    var b = document.createElement('button');
                    b.id = 'sbtn';
                    b.textContent = 'Go';
                    b.addEventListener('focus', function () { window.__shadowFocusId = b.id; });
                    sr.appendChild(b);
                </script></body></html>"""
                match App.EngineVm.tryOpenDocument("https://example.invalid/shadow-tab", html) with
                | Error why -> eprintfn "FAIL engine-vm shadow-tab: %s" why; false
                | Ok sDoc ->
                    try
                        sDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                        sDoc.Input(Browser.VmWire.KeyDown("Tab", false, false)) |> ignore
                        sDoc.Pump()
                        sDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                        let active =
                            sDoc.EvaluateString("document.activeElement.id + '|' + document.getElementById('host').shadowRoot.activeElement.id + '|' + String(document.getElementById('host').shadowRoot.getElementById('sbtn').matches(':focus')) + '|' + String(document.getElementById('host').matches(':focus-within')) + '|' + String(window.__shadowFocusId)")
                        if active = "host|sbtn|true|true|sbtn" then true
                        else
                            eprintfn "FAIL engine-vm shadow-tab: expected host|sbtn|true|true|sbtn, got %s" active
                            false
                    finally sDoc.Dispose()
            let preloadStylesheetOk =
                let directory = System.IO.Directory.CreateTempSubdirectory("browser-vm-preload-css-")
                try
                    System.IO.File.WriteAllText(System.IO.Path.Combine(directory.FullName, "pre.css"), "#pbox { width: 91px; height: 12px; }")
                    let html = """<!doctype html><html><head><title>waiting</title><link id="pl" rel="preload" as="style" href="pre.css" onload="this.onload=null;this.rel='stylesheet'"></head><body><div id="pbox"></div><script>
                        function checkPreload() {
                            var w = Math.round(document.getElementById('pbox').getBoundingClientRect().width);
                            if (w === 91) document.title = 'preload:' + w + ':' + document.getElementById('pl').rel;
                        }
                        window.addEventListener('load', function () { setTimeout(checkPreload, 20); });
                    </script></body></html>"""
                    let url = System.Uri(System.IO.Path.Combine(directory.FullName, "index.html")).AbsoluteUri
                    match App.EngineVm.tryOpenDocument(url, html) with
                    | Error why -> eprintfn "FAIL engine-vm preload stylesheet: %s" why; false
                    | Ok pDoc ->
                        try
                            let sw = System.Diagnostics.Stopwatch.StartNew()
                            let mutable title2 = "waiting"
                            while title2 = "waiting" && sw.ElapsedMilliseconds < 4000L do
                                pDoc.Pump()
                                title2 <- (pDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                                if title2 = "waiting" then System.Threading.Thread.Sleep 1
                            if title2 = "preload:91:stylesheet" then true
                            else
                                eprintfn "FAIL engine-vm preload stylesheet: expected preload:91:stylesheet, got %s" title2
                                false
                        finally pDoc.Dispose()
                finally directory.Delete(true)
            let nonModalTabOutOk =
                let html = """<!doctype html><html><body><button id="b1">1</button><button id="b2">2</button></body></html>"""
                match App.EngineVm.tryOpenDocument("https://example.invalid/tabout.html", html) with
                | Error why -> eprintfn "FAIL engine-vm tabout: %s" why; false
                | Ok tDoc ->
                    try
                        tDoc.EvaluateString("document.getElementById('b2').focus();") |> ignore
                        tDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                        tDoc.Input(Browser.VmWire.KeyDown("Tab", false, false)) |> ignore
                        tDoc.Pump()
                        tDoc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                        let tag = tDoc.EvaluateString("document.activeElement.tagName")
                        if tag = "BODY" then true
                        else
                            eprintfn "FAIL engine-vm non-modal tabout: expected BODY, got %s" tag
                            false
                    finally tDoc.Dispose()
            if title = "ok" && linkFailures.IsEmpty && dynamicStylesheetEventsOk && webAnimationsOk && dclMicrotaskOk && batch7AsyncOk && autofocusPortOk && shadowTabOk && preloadStylesheetOk && nonModalTabOutOk then
                printfn "PASS engine-vm dom events"
                true
            else
                if title <> "ok" then
                    for failure in title.Split(" || ") do eprintfn "FAIL engine-vm dom events: %s" failure
                false
        finally doc.Dispose()
    with ex ->
        eprintfn "FAIL engine-vm dom events: %s" ex.Message
        false

/// Form submission (HTML §4.10.21), reset and label activation in the F# DOM: the entry list and
/// its encodings reach the host as window commands (GET a navigation with the query, POST a
/// submission with the body); implicit submission from the host's Enter.
let runFormSubmission () =
    let source = """<!doctype html><title>pending</title><body>
        <form id=f1 action="/search?old=1#frag" method=get>
          <input name=q value="a b&amp;c=é">
          <input type=checkbox name=c1 value=v1 checked><input type=checkbox name=c2>
          <input type=radio name=r value=r1><input type=radio name=r value=r2 checked>
          <select name=s><option>one</option><option selected value=2>two</option></select>
          <select name=m multiple><option selected>x</option><option selected> y </option><option>z</option></select>
          <textarea name=t>line1
line2</textarea>
          <input name=d disabled value=no><fieldset disabled><input name=fd value=no></fieldset>
          <input type=hidden name=_charset_><button name=b1 value=one>B1</button><button name=b2 value=two id=b2>B2</button>
          <input type=reset id=rst>
        </form>
        <form id=f2 action="https://example.invalid/post" method=post><input name=a value="1&amp;2"><input name=n value="x y"></form>
        <form id=f3 action="https://example.invalid/mp" method=post enctype="multipart/form-data"><input name='na"me' value=v><input type=file name=up></form>
        <form id=f4 action="https://example.invalid/tp" method=post enctype="text/plain"><input name=k value=v><button id=b4 formmethod=get formaction="https://example.invalid/override">x</button></form>
        <form id=f5 action="https://example.invalid/enter"><input id=field name=e value=typed style="position:absolute;left:10px;top:200px;width:200px;height:30px"><input type=submit name=go value=Go></form>
        <form id=f6><label id=lab for=cbx>Label</label><input type=checkbox id=cbx name=cb></form>
        <form id=f8><input name=a value=1><input type=file name=up><button id=b8 name=s value=go>go</button></form>
        <form id=f9 action="https://example.invalid/v" method=post><input name=r required><button id=b9 formnovalidate>nv</button></form>
        <dialog id=dlg><form method=dialog id=fdlg><button id=bd value=yes>ok</button></form></dialog>
        <form id=f7><input id=v7 value=d><textarea id=t7>tt</textarea><select id=s7><option>o1</option><option selected>o2</option></select><input type=checkbox id=c7 checked></form>
        <script>
        var failures = [];
        function t(name, expected, f) {
            var r;
            try { r = String(f()); } catch (e) { r = 'THROW ' + (e && e.name) + ' ' + (e && e.message); }
            if (r !== expected) failures.push(name + ': got ' + r + ' expected ' + expected);
        }
        function $(id) { return document.getElementById(id); }
        t('interfaces', 'true,false,function,function', function () {
            return [$('f1') instanceof HTMLFormElement, $('b2') instanceof HTMLFormElement, typeof $('f1').requestSubmit, typeof $('b2').click].join(); });
        t('reset restores the defaults', 'false,true|true,false|reset:true', function () {
            var c1 = document.querySelector('[name=c1]'), c2 = document.querySelector('[name=c2]'), r = [];
            c1.click(); c2.click(); r.push([c1.checked, c2.checked].join());
            var cancel = function (e) { e.preventDefault(); };
            $('f1').addEventListener('reset', cancel); $('rst').click(); $('f1').removeEventListener('reset', cancel);
            var seen = '';
            $('f1').addEventListener('reset', function (e) { seen = 'reset:' + e.isTrusted; });
            $('rst').click();
            r.push([c1.checked, c2.checked].join(), seen);
            return r.join('|'); });
        t('label activation', 'true,false,false', function () {
            $('lab').click(); var a = $('cbx').checked;
            $('cbx').click(); return [a, $('cbx').checked, $('cbx').hasAttribute('checked')].join(); });
        t('value state', 'a,a,b,a,a,b,d,b,b', function () {
            var i = document.createElement('input'); i.setAttribute('value', 'a');
            var r = [i.value, i.defaultValue];
            i.value = 'b'; r.push(i.value, i.getAttribute('value'), i.defaultValue);
            i.setAttribute('value', 'c'); r.push(i.value);
            i.defaultValue = 'd'; r.push(i.getAttribute('value'), i.value);
            r.push(i.cloneNode().value);
            return r.join(); });
        t('value follows the default until set', 'x,y,on,v', function () {
            var i = document.createElement('input'); i.setAttribute('value', 'x'); var a = i.value;
            i.setAttribute('value', 'y');
            var c = document.createElement('input'); c.type = 'checkbox'; var on = c.value; c.value = 'v';
            return [a, i.value, on, c.getAttribute('value')].join(); });
        t('checkedness', 'false,true,false,true,true,false', function () {
            var c = document.createElement('input'); c.type = 'checkbox';
            var r = [c.checked];
            c.setAttribute('checked', ''); r.push(c.checked);
            c.checked = false; r.push(c.checked, c.hasAttribute('checked'), c.defaultChecked);
            c.removeAttribute('checked'); c.setAttribute('checked', ''); r.push(c.checked);
            return r.join(); });
        t('radio group', 'true,false|false,true|true,false', function () {
            var f = document.createElement('form');
            f.innerHTML = '<input type=radio name=g value=1 checked><input type=radio name=g value=2><input type=radio name=h value=3>';
            var a = f.children[0], b = f.children[1], r = [[a.checked, b.checked].join()];
            b.checked = true; r.push([a.checked, b.checked].join());
            f.children[2].checked = true; a.checked = true; r.push([a.checked, b.checked].join());
            return r.join('|'); });
        t('textarea', 'abc,abc,xyz,abc,abc|def,xyz,3', function () {
            var ta = document.createElement('textarea'); ta.textContent = 'abc';
            var r = [ta.value, ta.defaultValue];
            ta.value = 'xyz'; r.push(ta.value, ta.defaultValue, ta.textContent);
            ta.defaultValue = 'def'; return r.join() + '|' + [ta.textContent, ta.value, ta.textLength].join(); });
        t('selectedness', 'b,1,2,false,true,true,true,-1,a,true', function () {
            var s = document.createElement('select');
            s.innerHTML = '<option value=a>A</option><option value=b selected>B</option><option value=c>C</option>';
            var r = [s.value, s.selectedIndex];
            s.value = 'c'; r.push(s.selectedIndex, s.children[1].selected, s.children[1].defaultSelected, s.children[2].selected);
            s.selectedIndex = -1; r.push(s.value === '', s.selectedIndex);
            s.children[0].selected = true; r.push(s.value, s.children[0] instanceof HTMLOptionElement);
            return r.join(); });
        t('reset state', 'n,nt,o1,false|d,tt,o2,true', function () {
            $('v7').value = 'n'; $('t7').value = 'nt'; $('s7').value = 'o1'; $('c7').checked = false;
            var r = [$('v7').value, $('t7').value, $('s7').value, $('c7').checked].join();
            $('f7').reset();
            return r + '|' + [$('v7').value, $('t7').value, $('s7').value, $('c7').checked].join(); });
        t(':checked', '2,1,2', function () {
            var f = $('f7'), a = f.querySelectorAll(':checked').length;
            $('c7').checked = false; var b = f.querySelectorAll(':checked').length;
            $('c7').checked = true; return [a, b, f.querySelectorAll(':checked').length].join(); });
        t('validity', 'true,true,false,false,1,true,true,true,bad,false,true,true,true,false', function () {
            var i = document.createElement('input'); i.required = true;
            var r = [i.willValidate, i.validity.valueMissing, i.validity.valid, i.checkValidity()];
            var fired = 0; i.addEventListener('invalid', function (e) { if (e.cancelable && !e.bubbles) fired++; });
            i.checkValidity(); r.push(fired);
            i.value = 'x'; r.push(i.validity.valid, i.validity === i.validity);
            i.setCustomValidity('bad'); r.push(i.validity.customError, i.validationMessage, i.checkValidity());
            i.setCustomValidity('');
            i.type = 'email'; r.push(i.validity.typeMismatch);
            i.value = 'a@b.c'; r.push(i.validity.valid);
            i.setAttribute('pattern', '[0-9]+'); r.push(i.validity.patternMismatch);
            i.disabled = true; r.push(i.willValidate);
            return r.join(); });
        t('FormData from a form', 'a=1;up=[file:,application/octet-stream];|a=1;up=[file:,application/octet-stream];s=go;|added', function () {
            var seen = '';
            $('f8').addEventListener('formdata', function (e) {
                if (e.formData instanceof FormData && e.bubbles && !e.cancelable && e.isTrusted) seen = 'added'; });
            function dump(fd) {
                var r = '';
                fd.forEach(function (v, k) { r += k + '=' + (typeof v === 'string' ? v : '[file:' + v.name + ',' + v.type + ']') + ';'; });
                return r; }
            return [dump(new FormData($('f8'))), dump(new FormData($('f8'), $('b8'))), seen].join('|'); });
        t('FormData methods', 'x,y,z|w|false,true|k=w|k|w', function () {
            var fd = new FormData(); fd.append('k', 'x'); fd.append('k', 'y'); fd.set('j', 'z');
            var r = [fd.getAll('k').join() + ',' + fd.get('j')];
            fd.set('k', 'w'); r.push(fd.getAll('k').join());
            fd.delete('j'); r.push([fd.has('j'), fd.has('k')].join());
            var e = []; for (var p of fd) e.push(p[0] + '=' + p[1]); r.push(e.join());
            r.push(Array.from(fd.keys()).join(), Array.from(fd.values()).join());
            return r.join('|'); });
        t('FormData errors', 'TypeError,NotFoundError,InvalidStateError', function () {
            var r = [];
            try { new FormData($('f8'), $('f8').querySelector('input')); } catch (e) { r.push(e.name); }
            try { new FormData($('f8'), $('b2')); } catch (e) { r.push(e.name); }
            var h = function () { try { new FormData($('f8')); } catch (e) { r.push(e.name); } };
            $('f8').addEventListener('formdata', h); new FormData($('f8')); $('f8').removeEventListener('formdata', h);
            return r.join(); });
        t('form checkValidity', 'false,1,true,true', function () {
            var f = document.createElement('form'); f.innerHTML = '<input required><input><button></button>';
            var n = 0; f.firstChild.addEventListener('invalid', function () { n++; });
            var a = f.checkValidity(); f.firstChild.value = 'v';
            return [a, n, f.reportValidity(), f.lastChild.willValidate].join(); });
        t('blob', '6,text/plain,3,,2,text/x,true,false,TypeError', function () {
            var b = new Blob(['h\u00e9', new Uint8Array([108, 108]), new Blob(['o'])], { type: 'Text/Plain' });
            var s = b.slice(1, 4), e = b.slice(-2, 100, 'TEXT/X');
            var r = [b.size, b.type, s.size, s.type, e.size, e.type, b instanceof Blob, b instanceof File];
            try { new Blob('x'); } catch (x) { r.push(x.name); }
            return r.join(); });
        t('file', 'n.txt,true,true,42,2,,application/octet-stream', function () {
            var f = new File(['ab'], 'n.txt', { lastModified: 42 });
            var g = new File([], '', { type: 'application/octet-stream' });
            return [f.name, f instanceof Blob, f instanceof File, f.lastModified, f.size, g.name, g.type].join(); });
        t('FormData blobs', 'blob,true,3|n,n,true|TypeError|f.bin', function () {
            var fd = new FormData(); fd.append('a', new Blob(['xyz']));
            var v = fd.get('a'), r = [[v.name, v instanceof File, v.size].join()];
            var file = new File(['q'], 'n'); fd.append('b', file); fd.set('c', file);
            r.push([fd.get('b').name, fd.get('c').name, fd.get('b') === file].join());
            try { fd.append('d', 'text', 'name'); } catch (e) { r.push(e.name); }
            fd.set('a', file, 'f.bin'); r.push(fd.get('a').name);
            return r.join('|'); });
        t('indeterminate', 'true,false|false,true|true,false', function () {
            var c = document.createElement('input'); c.type = 'checkbox'; c.indeterminate = true;
            var r = [[c.indeterminate, c.hasAttribute('indeterminate')].join()];
            c.click(); r.push([c.indeterminate, c.checked].join());
            c.indeterminate = true; c.addEventListener('click', function (e) { e.preventDefault(); }); c.click();
            r.push([c.indeterminate, !c.checked].join());
            return r.join('|'); });
        t('select options', '2,2,true,true,0,a,1,a|2,cv|3,z|4,A|7,|2|0,-1', function () {
            var s = document.createElement('select'); s.innerHTML = '<option>a</option><option>b</option>';
            var o = s.options, r = [[o.length, s.length, o instanceof HTMLOptionsCollection, o === s.options, s.selectedIndex, s.value,
                                    s.selectedOptions.length, s.selectedOptions[0].text].join()];
            o.add(new Option('c', 'cv', false, true)); r.push([s.selectedIndex, s.value].join());
            s.add(new Option('z'), 0); r.push([s.selectedIndex, o[0].text].join());
            o[1] = new Option('A'); r.push([o.length, o[1].text].join());
            o[6] = new Option('g'); r.push([o.length, o[5].text].join());
            o.length = 2; r.push(o.length);
            s.remove(0); o.remove(0); r.push([o.length, s.selectedIndex].join());
            return r.join('|'); });
        t('Option', 'function,true,true,false,true,t,v', function () {
            var a = new Option('t', 'v', true), b = new Option('t', 'v', true, true);
            return [typeof Option, Option.prototype === HTMLOptionElement.prototype, a.defaultSelected, a.selected, b.selected, a.text, a.value].join(); });
        t('selectedness setting algorithm', '0|1|b,1', function () {
            var s = document.createElement('select'); s.innerHTML = '<option>a</option><option>b</option>';
            var o = document.createElement('option'); o.setAttribute('selected', ''); s.insertBefore(o, s.firstChild);
            var r = [s.selectedIndex];
            var t2 = document.createElement('select'); t2.innerHTML = '<option>a</option><option>b</option>';
            t2.insertBefore(document.createElement('option'), t2.firstChild); r.push(t2.selectedIndex);
            var u = document.createElement('select'); u.innerHTML = '<option>a</option><option>b</option>';
            u.children[1].setAttribute('selected', ''); r.push([u.value, u.selectedOptions.length].join());
            return r.join('|'); });
        t('radio insertion', 'false,true|false,true', function () {
            var f = document.createElement('form'); f.innerHTML = '<input type=radio name=g checked><input type=radio name=g>';
            var c = document.createElement('input'); c.type = 'radio'; c.name = 'g'; c.checked = true; f.appendChild(c);
            var r = [[f.children[0].checked, c.checked].join()];
            var h = document.createElement('form'); h.innerHTML = '<input type=radio name=h checked><input type=radio name=h checked>';
            r.push([h.children[0].checked, h.children[1].checked].join());
            return r.join('|'); });
        var asyncResults = [];
        var blob = new Blob(['h\u00e9llo']);
        blob.text().then(function (v) { asyncResults.push('text:' + v); });
        blob.arrayBuffer().then(function (v) { asyncResults.push('ab:' + v.byteLength + ':' + new Uint8Array(v)[1]); });
        blob.stream().getReader().read().then(function (x) { asyncResults.push('stream:' + x.value.length); });
        var reader = new FileReader(), order = [];
        ['loadstart', 'progress', 'load', 'loadend'].forEach(function (n) { reader.addEventListener(n, function (e) { order.push(n + (e instanceof ProgressEvent ? '' : '?')); }); });
        reader.onload = function () { asyncResults.push('reader:' + order.join() + ':' + reader.result + ':' + reader.readyState); };
        reader.readAsText(blob);
        var urlReader = new FileReader();
        urlReader.onloadend = function () { asyncResults.push('url:' + urlReader.result); };
        urlReader.readAsDataURL(new Blob(['ab'], { type: 'text/plain' }));
        var aborted = new FileReader(), abortOrder = [];
        ['load', 'abort', 'loadend'].forEach(function (n) { aborted.addEventListener(n, function () { abortOrder.push(n); }); });
        aborted.readAsArrayBuffer(blob); aborted.abort();
        asyncResults.push('abort:' + abortOrder.join() + ':' + aborted.result + ':' + aborted.readyState);
        var closes = 0, cancels = 0;
        $('dlg').addEventListener('close', function (e) { if (!e.cancelable && !e.bubbles) closes++; });
        $('dlg').addEventListener('cancel', function (e) { if (e.cancelable) cancels++; });
        t('dialog', 'false,true,true,InvalidStateError,false,x,true,false,yes,true,false,n,true', function () {
            var d = $('dlg'), r = [d.open, d.returnValue === ''];
            d.show(); r.push(d.open);
            try { d.showModal(); } catch (e) { r.push(e.name); }
            d.close('x'); r.push(d.open, d.returnValue);
            d.showModal(); r.push(d.open); $('bd').click(); r.push(d.open, d.returnValue);
            d.showModal(); var h = function (e) { e.preventDefault(); };
            d.addEventListener('cancel', h); d.requestClose('n'); r.push(d.open);
            d.removeEventListener('cancel', h); d.requestClose('n'); r.push(d.open, d.returnValue);
            r.push(d instanceof HTMLDialogElement);
            d.showModal();
            return r.join(); });
        t('requestSubmit errors', 'NotFoundError,TypeError', function () {
            var r = [];
            try { $('f2').requestSubmit($('b2')); } catch (e) { r.push(e.name); }
            try { $('f2').requestSubmit($('f2').querySelector('input')); } catch (e) { r.push(e.name); }
            return r.join(); });
        var submits = [];
        ['f1', 'f2', 'f3', 'f4'].forEach(function (id) {
            $(id).addEventListener('submit', function (e) { submits.push(id + ':' + (e.submitter ? e.submitter.id || e.submitter.tagName : 'null')); }); });
        document.addEventListener('keydown', function (e) {
            if (e.key !== 'q') return;
            $('b2').click();
            $('f2').requestSubmit();
            $('b4').click();
            $('f4').requestSubmit();
            var cancel = function (e) { e.preventDefault(); };
            $('f2').addEventListener('submit', cancel); $('f2').requestSubmit(); $('f2').removeEventListener('submit', cancel);
            var invalids = 0;
            $('f9').querySelector('input').addEventListener('invalid', function () { invalids++; });
            $('f3').addEventListener('formdata', function (e) {
                e.formData.append('x', '1'); e.formData.append('f', new File(['ab\u00e9'], 'n.txt', { type: 'text/plain' })); });
            $('f3').submit();
            $('f9').requestSubmit();
            $('f9').submit();
            $('b9').click();
            $('f9').noValidate = true; $('f9').requestSubmit();
            t('validation blocks submission', '1,true', function () { return [invalids, $('f9').noValidate].join(); });
            t('escape closes the modal dialog', 'false,3,true', function () { return [$('dlg').open, cancels, closes >= 3].join(); });
            t('submit events', 'f1:b2,f2:null,f4:b4,f4:null,f2:null', function () { return submits.join(); });
            t('typing sets the value, not the attribute', 'typedx,typed', function () {
                return [$('field').value, $('field').getAttribute('value')].join(); });
            t('async blobs', 'ab:6:195|abort:abort,loadend:null:2|reader:loadstart,progress,load:h\u00e9llo:2|stream:6|text:h\u00e9llo|url:data:text/plain;base64,YWI=', function () {
                return asyncResults.sort().join('|'); });
            t('user edit states', 'true,false|true,false|true,|false', function () {
                var f = $('field'), r = [];
                f.maxLength = 3; r.push([f.validity.tooLong, f.checkValidity()].join()); f.removeAttribute('maxlength');
                f.minLength = 10; r.push([f.validity.tooShort, f.validity.valid].join()); f.removeAttribute('minlength');
                f.type = 'number'; r.push([f.validity.badInput, f.value].join()); f.type = 'text';
                f.value = 'abcdef'; f.maxLength = 3; r.push(f.validity.tooLong); f.removeAttribute('maxlength');
                return r.join('|'); });
            document.title = failures.length ? failures.join(' || ') : 'ok';
        });
        </script></body>"""
    try
        App.EngineVm.configureVm()
        let doc =
            match App.EngineVm.tryOpenDocument("https://example.invalid/forms", source) with
            | Ok d -> d
            | Error why -> failwith why
        try
            for _ in 1 .. 3 do
                doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                doc.Pump()
            doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
            // Escape closes the modal dialog the script left open (the rest of the document is
            // inert while it is open). Then implicit submission: Enter in a field of a form with a
            // submit button.
            doc.Input(Browser.VmWire.KeyDown("Escape", false, false)) |> ignore
            doc.Pump()
            doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
            doc.Input(Browser.VmWire.PointerDown(30.0, 210.0)) |> ignore
            doc.Input(Browser.VmWire.PointerUp(30.0, 210.0)) |> ignore
            doc.Input(Browser.VmWire.KeyDown("x", false, false)) |> ignore
            doc.Input(Browser.VmWire.KeyDown("Enter", false, false)) |> ignore
            doc.Pump()
            doc.Input(Browser.VmWire.KeyDown("q", false, false)) |> ignore
            let title = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            let boundary = "----BrowserFormBoundary7MA4YWxkTrZu0gW"
            let expected =
                [ App.BrowserDomBridge.VmNavigate(1, "https://example.invalid/enter?e=typedx&go=Go")
                  App.BrowserDomBridge.VmNavigate(1, "https://example.invalid/search?q=a+b%26c%3D%C3%A9&c1=v1&r=r2&s=2&m=x&m=y&t=line1%0D%0Aline2&_charset_=UTF-8&b2=two#frag")
                  App.BrowserDomBridge.VmSubmit("https://example.invalid/post", "application/x-www-form-urlencoded", "a=1%262&n=x+y")
                  App.BrowserDomBridge.VmNavigate(1, "https://example.invalid/override?k=v")
                  App.BrowserDomBridge.VmSubmit("https://example.invalid/tp", "text/plain", "k=v\r\n")
                  App.BrowserDomBridge.VmSubmit("https://example.invalid/mp", "multipart/form-data; boundary=" + boundary,
                                                "--" + boundary + "\r\nContent-Disposition: form-data; name=\"na%22me\"\r\n\r\nv\r\n--"
                                                + boundary + "\r\nContent-Disposition: form-data; name=\"up\"; filename=\"\"\r\nContent-Type: application/octet-stream\r\n\r\n\r\n--"
                                                + boundary + "\r\nContent-Disposition: form-data; name=\"x\"\r\n\r\n1\r\n--"
                                                + boundary + "\r\nContent-Disposition: form-data; name=\"f\"; filename=\"n.txt\"\r\nContent-Type: text/plain\r\n\r\nab\u00c3\u00a9\r\n--"
                                                + boundary + "--\r\n")
                  App.BrowserDomBridge.VmSubmit("https://example.invalid/v", "application/x-www-form-urlencoded", "r=")
                  App.BrowserDomBridge.VmSubmit("https://example.invalid/v", "application/x-www-form-urlencoded", "r=")
                  App.BrowserDomBridge.VmSubmit("https://example.invalid/v", "application/x-www-form-urlencoded", "r=") ]
            let commands =
                doc.TakeWindowCommands()
                |> List.filter (function App.BrowserDomBridge.VmNavigate _ | App.BrowserDomBridge.VmSubmit _ -> true | _ -> false)
            let failures =
                [ if title <> "ok" then yield! title.Split(" || ")
                  if commands <> expected then
                      yield sprintf "window commands: got %A expected %A" commands expected ]
            if failures.IsEmpty then
                printfn "PASS engine-vm form submission"
                true
            else
                for failure in failures do eprintfn "FAIL engine-vm form submission: %s" failure
                false
        finally doc.Dispose()
    with ex ->
        eprintfn "FAIL engine-vm form submission: %s" ex.Message
        false

/// Form controls and files on the VM path: a select's indexed getter and setter, FileList and
/// input.files, blob URLs, FileReader.readAsText encodings, value sanitization of the date and
/// time types and their badInput.
let runFormControls () =
    let source = """<!doctype html><title>pending</title><body>
        <select id=s><option>a</option><option>b</option></select>
        <input type=file id=fi><input type=file id=fi2><input id=tx>
        <input id=field style="position:absolute;left:10px;top:200px;width:200px;height:30px">
        <input type=file id=dropin multiple style="position:absolute;left:300px;top:100px;width:100px;height:30px">
        <div style="position:relative;z-index:5;overflow:hidden;width:20px;height:20px"><dialog id=dlg><button id=inner>in</button></dialog></div>
        <button id=outside style="position:absolute;left:300px;top:250px;width:50px;height:30px">out</button>
        <script>
        var failures = [];
        function t(name, expected, f) {
            var r;
            try { r = String(f()); } catch (e) { r = 'THROW ' + (e && e.name) + ' ' + (e && e.message); }
            if (r !== expected) failures.push(name + ': got ' + r + ' expected ' + expected);
        }
        function $(id) { return document.getElementById(id); }
        t('select indices', 'A,B,undefined,true,2,true,true,false,0:1,x,3,true,c,2,false', function () {
            var s = $('s'), r = [s[0].text.toUpperCase(), s[1].text.toUpperCase(), String(s[2]), s[0] === s.options[0], s.length,
                                 0 in s, '1' in s, 2 in s, Object.keys(s).filter(function (k) { return /^[0-9]+$/.test(k); }).join(':')];
            var o = document.createElement('option'); o.text = 'x'; s.add(o); r.push(s[2].text, s.length, 2 in s);
            var c = document.createElement('option'); c.text = 'c'; s[0] = c; r.push(s[0].text);
            s[2] = null; r.push(s.length, 2 in s);
            return r.join(); });
        t('select prototype', 'true,true,function,b,true', function () {
            var s = $('s');
            return [s instanceof HTMLSelectElement, Object.getPrototypeOf(s) === HTMLSelectElement.prototype, typeof s.item,
                    s.item(1).text, HTMLSelectElement.prototype[0] === undefined].join(); });
        </script><script>
        t('files', 'object,0,true,,,,true,,TypeError,true,true', function () {
            var f = $('fi'), r = [typeof f.files, f.files.length, f.files === f.files, f.files.item(0), f.files[0], $('tx').files];
            var other = $('fi2').files; f.files = other; r.push(f.files === other, f.value);
            try { new FileList(); r.push('no'); } catch (e) { r.push(e.name); }
            f.files = null; r.push(f.files === other, f.files instanceof FileList);
            return r.join(); });
        t('blob urls', 'true,true,,true,true', function () {
            var u = URL.createObjectURL(new Blob(['x']));
            var v = URL.createObjectURL(new File(['y'], 'n.txt'));
            return [/^blob:https:\/\/example\.invalid\/[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(u),
                    v.indexOf('blob:https://example.invalid/') === 0, URL.revokeObjectURL(u), u !== v, Math.random() !== Math.random()].join(); });
        </script><script>
        t('sanitization', ',2024-02-29,,2024-02,2020-W53,,,12:30:05.5,2024-01-02T03:04,2024-01-02T03:04:05,#000000,#abcdef', function () {
            var d = document.createElement('input'), r = [];
            function v(type, value) { d.type = type; d.value = value; r.push(d.value); }
            v('date', '2024-02-30'); v('date', '2024-02-29'); v('month', '2024-13'); v('month', '2024-02');
            v('week', '2020-W53'); v('week', '2021-W53'); v('time', '23:59:60'); v('time', '12:30:05.5');
            v('datetime-local', '2024-01-02 03:04:00'); v('datetime-local', '2024-01-02T03:04:05');
            v('color', 'red'); v('color', '#ABCDEF');
            return r.join(); });
        </script><script>
        t('modal', 'false,true,true,false,false,true', function () {
            var d = $('dlg'), home = d.parentNode, r = [d.matches(':modal')];
            d.showModal(); r.push(d.matches(':modal'), document.querySelector(':modal') === d);
            d.close(); r.push(d.matches(':modal'));
            d.show(); r.push(d.matches(':modal')); d.close();
            d.showModal(); d.remove(); r.push(!d.matches(':modal') && !d.open === false);
            home.appendChild(d); d.close();
            return r.join(); });
        var clicks = [];
        $('outside').addEventListener('click', function () { clicks.push('outside'); });
        $('dlg').addEventListener('click', function (e) { clicks.push('dialog:' + e.target.id); });
        var keys = [], focuses = [];
        document.addEventListener('keydown', function (e) { if (e.key === 'k' || e.key === 'Tab') keys.push(e.key + ':' + e.target.id); });
        document.addEventListener('focus', function (e) { focuses.push(e.target.id); }, true);
        </script><script>
        var fetched = [];
        var fu = URL.createObjectURL(new Blob(['{"a":1}'], { type: 'application/json' }));
        fetch(fu).then(function (r) { fetched.push(r.status, r.headers.get('content-type')); return r.json(); })
                 .then(function (j) { fetched.push(j.a); }, function (e) { fetched.push('json ' + e); });
        var gone = URL.createObjectURL(new Blob(['x'])); URL.revokeObjectURL(gone);
        fetch(gone).then(function () { fetched.push('no'); }, function (e) { fetched.push(e.name); });
        var reads = [];
        function read(name, bytes, label, type) {
            var reader = new FileReader();
            reader.onload = function () {
                var codes = [];
                for (var i = 0; i < reader.result.length; i++) codes.push(reader.result.charCodeAt(i).toString(16));
                reads.push(name + ':' + codes.join(' '));
            };
            var blob = new Blob([new Uint8Array(bytes)], type ? { type: type } : undefined);
            if (label === undefined) reader.readAsText(blob); else reader.readAsText(blob, label);
        }
        read('1252', [0xe9, 0x80, 0x41], 'windows-1252');
        read('latin1-label', [0x80], ' Latin1 ');
        read('utf16le', [0x68, 0, 0x69, 0], 'utf-16le');
        read('utf16be', [0, 0x68, 0, 0x69], 'utf-16be');
        read('utf16-odd', [0x41, 0, 0x42], 'utf-16');
        read('bom', [0xef, 0xbb, 0xbf, 0x41], 'windows-1252');
        read('bom16', [0xfe, 0xff, 0, 0x42], 'utf-8');
        read('charset', [0xe9], undefined, 'text/plain;charset=iso-8859-1');
        read('unknown', [0xc3, 0xa9], 'bogus');
        read('user-defined', [0x80, 0x41], 'x-user-defined');
        read('8859-15', [0xa4, 0xe9], 'iso-8859-15');
        read('sjis', [0x82, 0xa0], 'shift_jis');
        read('eucjp', [0xa4, 0xa2], 'euc-jp');
        read('gbk', [0xc4, 0xe3], 'gbk');
        read('gb4', [0x81, 0x30, 0x81, 0x30], 'gb18030');
        read('big5', [0xa4, 0x40, 0x87, 0x40, 0x87, 0x45], 'big5');
        read('euckr', [0xb0, 0xa1], 'euc-kr');
        read('koi8', [0xc1], 'koi8-r');
        </script><script>
        var decoded = (function () {
            var r = [], hexes = function (s) { var o = []; for (var i = 0; i < s.length; i++) o.push(s.charCodeAt(i).toString(16)); return o.join(' '); };
            var d = new TextDecoder('Shift_JIS'); r.push(d.encoding, d.fatal, d.ignoreBOM);
            r.push(hexes(d.decode(new Uint8Array([0x41, 0x82]), { stream: true }) + '|' + d.decode(new Uint8Array([0xa0, 0x42]))));
            try { new TextDecoder('euc-kr', { fatal: true }).decode(new Uint8Array([0xff])); r.push('nothrow'); } catch (e) { r.push(e.name); }
            try { new TextDecoder('bogus'); } catch (e) { r.push(e.name); }
            try { new TextDecoder('iso-2022-kr'); } catch (e) { r.push(e.name); }
            r.push(new TextDecoder('latin2').encoding, new TextDecoder(' ascii ').encoding, new TextDecoder('x-gbk').encoding);
            r.push(new TextDecoder().decode(new Uint8Array([0xef, 0xbb, 0xbf, 0x61])).length,
                   new TextDecoder('utf-8', { ignoreBOM: true }).decode(new Uint8Array([0xef, 0xbb, 0xbf, 0x61])).length);
            r.push(hexes(new TextDecoder('iso-2022-jp').decode(new Uint8Array([0x1b, 0x24, 0x42, 0x24, 0x22, 0x1b, 0x28, 0x42, 0x41]))));
            return r.join();
        })();
        </script><script>
        t('data transfer', 'none,none,0,0,text/plain+text/html,hello,hello,text/html+text/plain,again,file,text/plain,3,text/html+text/plain+Files,1,a.txt,true,a.txt,NotSupportedError,text/plain+Files,Files,1,0,0,true,copy,copyMove,1,b.bin,true,true,', function () {
            var r = [], dt = new DataTransfer();
            r.push(dt.dropEffect, dt.effectAllowed, dt.items.length, dt.types.length);
            dt.setData('Text', 'hello'); dt.setData('text/html', '<b>');
            r.push(dt.types.join('+'), dt.getData('text/plain'), dt.getData('TEXT'));
            dt.setData('text', 'again'); r.push(dt.types.join('+'), dt.getData('text'));
            var f = new File(['abc'], 'a.txt', { type: 'Text/Plain' });
            var item = dt.items.add(f);
            r.push(item.kind, item.type, dt.items.length, dt.types.join('+'), dt.files.length, dt.files[0].name, dt.items[2] === item, item.getAsFile().name);
            try { dt.items.add('x', 'text/html'); r.push('no'); } catch (e) { r.push(e.name); }
            dt.clearData('text/html'); r.push(dt.types.join('+'));
            dt.clearData(); r.push(dt.types.join('+'), dt.items.length);
            dt.items.remove(0); r.push(dt.items.length, dt.files.length, dt.items[0] === undefined);
            dt.dropEffect = 'bogus'; dt.dropEffect = 'copy'; dt.effectAllowed = 'copyMove'; r.push(dt.dropEffect, dt.effectAllowed);
            dt.items.add(new File(['zz'], 'b.bin'));
            var inp = document.createElement('input'); inp.type = 'file'; inp.files = dt.files; r.push(inp.files.length, inp.files[0].name);
            var de = new DragEvent('drop', { dataTransfer: dt }); r.push(de.dataTransfer === dt, de instanceof MouseEvent);
            r.push(new ClipboardEvent('paste').clipboardData);
            return r.join(); });
        // Files dropped by the host, a paste and a copy the page fills in.
        var drags = [], pastes = [], overs = 0, heldDrop = null, heldPaste = null;
        ['dragenter', 'dragover', 'dragleave', 'drop'].forEach(function (type) {
            document.addEventListener(type, function (e) {
              if (e.target.id === 'dropin') return;
              try {
                var dt = e.dataTransfer;
                if (type === 'dragover') { overs++; if (overs === 2) e.preventDefault(); }
                var s = type + ':' + (e instanceof DragEvent) + ':' + dt.types.join('+') + ':' + dt.items.length + ':' + dt.files.length;
                if (type === 'drop') {
                    s += ':' + dt.files[0].name + ':' + dt.files[0].size + ':' + dt.items[0].kind + ':' + dt.getData('text/plain');
                    e.preventDefault(); heldDrop = dt;
                }
                drags.push(s);
              } catch (x) { drags.push(type + ' THROW ' + x.message); }
            });
        });
        var dropped = [];
        $('dropin').addEventListener('input', function (e) { dropped.push('input:' + e.target.files.length); });
        $('dropin').addEventListener('change', function (e) {
            var f = e.target.files; dropped.push('change:' + f[0].name + '+' + f[1].name + ':' + e.target.value); });
        document.addEventListener('paste', function (e) {
            var cd = e.clipboardData;
            pastes.push(e.target.id + ':' + (e instanceof ClipboardEvent) + ':' + cd.types.join('+') + ':' + cd.getData('text') + ':' + cd.items[0].kind);
            if (cd.getData('text') === 'blocked') e.preventDefault();
            heldPaste = cd;
        });
        $('field').addEventListener('input', function () { if (pastes.length) pastes.push('input:' + $('field').value); });
        document.addEventListener('copy', function (e) { e.clipboardData.setData('text/plain', 'custom'); e.preventDefault(); });
        document.addEventListener('keydown', function (e) {
            if (e.key === 'm') { e.preventDefault(); $('dlg').showModal(); return; }
            if (e.key !== 'q') return;
            e.preventDefault();
            // The modal dialog is laid out by now (the host ticked after 'm').
            t('modal dialog is fixed', 'true', function () { return getComputedStyle($('dlg')).position === 'fixed'; });
            $('dlg').close();
            var f = $('field'), r = [];
            ['date', 'month', 'week', 'time', 'datetime-local', 'number', 'color', 'text'].forEach(function (type) {
                f.type = type; r.push(type + ':' + f.validity.badInput + ':' + f.value);
            });
            f.type = 'date';
            t('bad input', 'date:true:,month:true:,week:true:,time:true:,datetime-local:true:,number:true:,color:false:#000000,text:false:xpq|Please enter a valid value. The field is incomplete or has an invalid date.', function () {
                return r.join() + '|' + f.validationMessage; });
            f.type = 'text';
            t('inert outside the modal dialog', 'dialog:dlg', function () { return clicks.join(); });
            t('keys and focus stay in the modal dialog', 'k:inner,Tab:inner|field,inner', function () { return keys.join() + '|' + focuses.join(); });
            t('blob fetch', '1,200,TypeError,application/json', function () { return fetched.map(String).sort().join(); });
            t('drops', 'dragenter:true:Files:1:0,dragover:true:Files:1:0,dragleave:true:Files:1:0,dragenter:true:Files:1:0,dragover:true:Files:1:0,drop:true:Files:1:1:d.txt:3:file:|0,0,0', function () {
                return drags.join() + '|' + (heldDrop && [heldDrop.items.length, heldDrop.files.length, heldDrop.types.length].join()); });
            t('dropped on a file input', 'input:2,change:a.txt+b.png:C:\\fakepath\\a.txt', function () { return dropped.join(); });
            t('pastes', 'field:true:text/plain:blocked:string,field:true:text/plain:pq:string,input:xpq|,0', function () {
                return pastes.join() + '|' + [heldPaste.getData('text'), heldPaste.items.length].join(); });
            t('text decoder', 'shift_jis,false,false,41 7c 3042 42,TypeError,RangeError,RangeError,iso-8859-2,windows-1252,gbk,1,2,3042 41', function () { return decoded; });
            t('reads', '1252:e9 20ac 41|8859-15:20ac e9|big5:4e00 43f0 d85c de67|bom16:42|bom:41|charset:e9|eucjp:3042|euckr:ac00|gb4:80|gbk:4f60|koi8:430|latin1-label:20ac|sjis:3042|unknown:e9|user-defined:f780 41|utf16-odd:41 fffd|utf16be:68 69|utf16le:68 69', function () {
                return reads.sort().join('|'); });
            document.title = failures.length ? failures.join(' || ') : 'ok';
        });
        </script></body>"""
    try
        App.EngineVm.configureVm()
        let doc =
            match App.EngineVm.tryOpenDocument("https://example.invalid/controls", source) with
            | Ok d -> d
            | Error why -> failwith why
        try
            for _ in 1 .. 3 do
                doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
                doc.Pump()
            doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
            doc.Input(Browser.VmWire.PointerDown(30.0, 210.0)) |> ignore
            doc.Input(Browser.VmWire.PointerUp(30.0, 210.0)) |> ignore
            doc.Input(Browser.VmWire.KeyDown("x", false, false)) |> ignore
            // A file dragged in and not accepted, then accepted and dropped; two pastes (the
            // page cancels the first); a copy the page fills in.
            let dropped = [ "d.txt", "text/plain", Text.Encoding.ASCII.GetBytes "hi!" ]
            doc.Input(Browser.VmWire.DropFiles(30.0, 210.0, dropped)) |> ignore
            let accepted = (doc.Input(Browser.VmWire.DropFiles(30.0, 210.0, dropped))).Handled
            doc.Input(Browser.VmWire.DropFiles(350.0, 115.0, [ "a.txt", "text/plain", [| 65uy |]; "b.png", "image/png", [| 1uy; 2uy |] ])) |> ignore
            doc.Input(Browser.VmWire.Paste "blocked") |> ignore
            doc.Input(Browser.VmWire.Paste "pq") |> ignore
            let copied = (doc.Input(Browser.VmWire.CopySelection)).Clipboard
            if not accepted then eprintfn "FAIL engine-vm form controls: the accepted drop is not handled"
            if copied <> Some "custom" then eprintfn "FAIL engine-vm form controls: copy gave %A" copied
            doc.Pump()
            // A modal dialog: a click on the button outside it lands on the dialog (backdrop).
            doc.Input(Browser.VmWire.KeyDown("m", false, false)) |> ignore
            doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0) |> ignore
            doc.Input(Browser.VmWire.PointerDown(320.0, 260.0)) |> ignore
            doc.Input(Browser.VmWire.PointerUp(320.0, 260.0)) |> ignore
            doc.Pump()
            // Keys: the focused field is inert now; focus moves into the dialog, and Tab
            // cycles only through the dialog's focusable elements.
            doc.Input(Browser.VmWire.KeyDown("k", false, false)) |> ignore
            doc.Input(Browser.VmWire.KeyDown("Tab", false, false)) |> ignore
            doc.Pump()
            doc.Input(Browser.VmWire.KeyDown("q", false, false)) |> ignore
            let title = (doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
            if title = "ok" && accepted && copied = Some "custom" then
                printfn "PASS engine-vm form controls"
                true
            else
                for failure in title.Split(" || ") do eprintfn "FAIL engine-vm form controls: %s" failure
                false
        finally doc.Dispose()
    with ex ->
        eprintfn "FAIL engine-vm form controls: %s" ex.Message
        false

/// Observe the real tag-17 requests, not JS property access counts. Forward every
/// request to the production broker; the fixture and both document URLs are local inputs.
let private checkLocationComponents () =
    let html = IO.File.ReadAllText(IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
                                                  "tests", "rendering", "location-components.html"))
    let root = "https://location.invalid/page"
    let before, after = root + "?a#one", root + "?b#two"
    let sample url query hash = String.concat "|" [url; "/page"; query; hash; ""]
    let a, b = sample before "?a" "#one", sample after "?b" "#two"
    let exercise url change expectedSamples expectedKeys =
        let inputs = App.EngineVmInputs.ReplayInputs(0L, [])
        use broker = new App.EngineNativeBroker.Session(Some inputs)
        use client = new App.EngineNativeClient.Session(fun bytes ->
            broker.HandleAsync(bytes, Threading.CancellationToken.None).GetAwaiter().GetResult())
        let native = client.Services
        let requests = ResizeArray<string * int>()
        let services =
            { native with
                Query = fun bytes ->
                    if bytes.[0] = 17uy then
                        let r = App.EngineNativeProtocol.reader bytes
                        r.Byte() |> ignore
                        let url = Browser.VmWire.readString r
                        requests.Add(url, Browser.VmWire.readInt r)
                    native.Query bytes }
        let doc =
            match App.EngineVm.Document.TryCreate(url, html, 320., 240., 1., inputs = inputs, nativeServices = services) with
            | Ok doc -> doc
            | Error why -> failwith why
        try
            doc.NavigateJavascript(if change then "javascript:sampleLocation(true);void 0"
                                   else "javascript:sampleLocation(false);void 0")
            let title = (doc.Tick(320., 240., 1., 0., 0.)).Title
            let expected = String.concat ";" (expectedSamples @ ["1"; "2"])
            if title <> expected then failwithf "location reads: expected %A, got %A" expected title
            // Count this fixture's keys (including href, which needs no trip).
            let actual =
                requests |> Seq.filter (fun (_, part) -> part = 1 || (part >= 5 && part <= 8))
                |> Seq.sort |> Seq.toList
            if actual <> List.sort expectedKeys then
                failwithf "native location requests: expected %A, got %A" expectedKeys actual
        finally doc.Dispose()
    // The VM computes the components with the URL Standard parser (engine/WhatwgUrl.fs): no
    // tag-17 query reaches the host.
    exercise before true [a; a; b; b] []
    exercise after false [b; b] []
    printfn "PASS engine-vm location: repeated reads, synchronous history, fresh document, user getter; components computed in the VM (no tag 17)"

let runLocationComponents () =
    try
        App.EngineVm.configureVm()
        checkLocationComponents()
        true
    with ex ->
        eprintfn "FAIL engine-vm location: %s" ex.Message
        false

let private checkDynamicModuleImport () =
    let directory = System.IO.Directory.CreateTempSubdirectory("browser-vm-import-")
    try
        let write path (text: string) =
            let target = System.IO.Path.Combine(directory.FullName, path)
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName target) |> ignore
            System.IO.File.WriteAllText(target, text)
        write "base/pkg/dep.mjs" """
            globalThis.depRuns++;
            export let answer = 41;
            export default function initModule() { return ++answer; }
        """
        write "base/pkg/early.mjs" "globalThis.earlyRuns++; export const token = {};"
        write "base/entry/relative.mjs" "export const location = 'module-and-classic-referrer';"
        write "base/entry/classic.js" "globalThis.fromClassic = function () { return import('./relative.mjs'); };"
        write "base/pkg/throw.mjs" "globalThis.throwRuns++; throw globalThis.moduleFault;"
        write "base/pkg/link.mjs" "import {absent} from './dep.mjs'; export {absent};"
        write "base/entry/main.mjs" """
            import * as before from 'fixture';
            import * as earlyStatic from '../pkg/early.mjs';
            (async function () {
                try {
                    const specifier = ['fix', 'ture'].join('');
                    const ns = await import(specifier);
                    const again = await import('../pkg/dep.mjs');
                    const early = await globalThis.earlyImport;
                    const sibling = await import('./relative.mjs');
                    const fromClassic = await globalThis.fromClassic();
                    const updated = ns.default() === 42 && before.answer === 42;
                    let rejected = 0;
                    for (const path of ['unknown', '../pkg/missing.mjs', '../pkg/link.mjs']) {
                        try { await import(path); } catch (e) { if (e instanceof TypeError) rejected++; }
                    }
                    for (let i = 0; i < 2; i++) {
                        try { await import('../pkg/throw.mjs'); } catch (e) { if (e === globalThis.moduleFault) rejected++; }
                    }
                    try { await import({toString() { throw globalThis.moduleFault; }}); }
                    catch (e) { if (e === globalThis.moduleFault) rejected++; }
                    document.title = [
                        ns === before && ns === again, updated, Object.getPrototypeOf(ns) === null,
                        Object.prototype.toString.call(ns), early === earlyStatic,
                        sibling === fromClassic && sibling.location === 'module-and-classic-referrer',
                        globalThis.depRuns, globalThis.earlyRuns, globalThis.throwRuns, rejected
                    ].join('|');
                } catch (error) { document.title = 'unexpected:' + error; }
            })();
        """
        let url = System.Uri(System.IO.Path.Combine(directory.FullName, "page.html")).AbsoluteUri
        let html = """<!doctype html><title>waiting</title><base href="./base/">
            <script type="importmap">{"imports":{"fixture":"./pkg/dep.mjs"}}</script>
            <script>
                globalThis.depRuns = globalThis.earlyRuns = globalThis.throwRuns = 0;
                globalThis.moduleFault = {};
                globalThis.earlyImport = import('./pkg/early.mjs');
            </script>
            <script src="./entry/classic.js"></script>
            <script type="module" src="./entry/main.mjs"></script>"""
        let document =
            match App.EngineVm.tryOpenDocument(url, html) with
            | Ok document -> document
            | Error reason -> failwith reason
        try
            let timeout = System.Diagnostics.Stopwatch.StartNew()
            let mutable title = "waiting"
            while title = "waiting" && timeout.ElapsedMilliseconds < 8000L do
                document.Pump()
                title <- (document.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                if title = "waiting" then System.Threading.Thread.Sleep 1
            let expected = "true|true|true|[object Module]|true|true|1|1|1|6"
            if title <> expected then failwithf "dynamic module import: expected %s, got %s" expected title
            printfn "PASS engine-vm dynamic import: namespace, URL/referrer, shared evaluation, rejection"
        finally document.Dispose()
    finally directory.Delete true

let runDynamicModuleImport () =
    try
        App.EngineVm.configureVm()
        checkDynamicModuleImport()
        true
    with ex ->
        eprintfn "FAIL engine-vm dynamic import: %s" ex.Message
        false

let private checkPaintViewportCulling () =
    let check name expected actual =
        if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
    let html =
        """<!doctype html><html><head><style>
            body { margin: 0; position: relative; height: 1400px; }
            #svg-top { position: absolute; left: 0; top: 20px; width: 40px; height: 40px; }
            #svg-off { position: absolute; left: 0; top: 900px; width: 40px; height: 40px; }
            #xform-off { position: absolute; left: 60px; top: 900px; width: 40px; height: 40px; transform: translate(10px, 20px) rotate(15deg); background: rgb(211, 22, 23); }
            #filter-off { position: absolute; left: 120px; top: 900px; width: 40px; height: 40px; filter: blur(8px); background: rgb(24, 212, 25); }
            #xform-on { position: absolute; left: 0; top: 620px; width: 40px; height: 40px; transform: translateY(-200px); background: rgb(31, 32, 213); }
            #rot-on { position: absolute; left: 0; top: 580px; width: 200px; height: 20px; transform-origin: 0 0; transform: rotate(-45deg); background: rgb(33, 214, 34); }
            #blur-on { position: absolute; left: 220px; top: 575px; width: 40px; height: 40px; filter: blur(15px); background: rgb(215, 35, 36); }
            #pin-fixed { position: fixed; right: 10px; top: 10px; width: 30px; height: 20px; background: rgb(220, 220, 40); }
            #dedup-wrap { position: absolute; left: 0; top: 100px; color: rgb(44, 55, 66); font-size: 14px; font-family: sans-serif; }
        </style></head><body>
            <svg id="svg-top" viewBox="0 0 40 40"><g transform="translate(2, 2)"><rect width="36" height="36" fill="rgb(12, 202, 13)"/></g></svg>
            <svg id="svg-off" viewBox="0 0 40 40"><g transform="translate(2, 2)"><rect width="36" height="36" fill="rgb(201, 11, 12)"/></g></svg>
            <div id="xform-off"></div>
            <div id="filter-off"></div>
            <div id="xform-on"></div>
            <div id="rot-on"></div>
            <div id="blur-on"></div>
            <div id="pin-fixed"></div>
            <div id="dedup-wrap"><span>alpha</span> <span>beta</span> <span>gamma</span></div>
        </body></html>"""
    match App.EngineVm.tryOpenDocument("https://example.invalid/paint-cull", html) with
    | Error reason -> failwithf "Paint culling document refused: %s" reason
    | Ok doc ->
        try
            let hasColor r g b (frame: App.EngineVm.Frame) =
                frame.Ops |> List.exists (function
                    | Browser.DrawOp.SetFillColor c -> c.R = r && c.G = g && c.B = b
                    | _ -> false)
            let countColor r g b (frame: App.EngineVm.Frame) =
                frame.Ops |> List.sumBy (function
                    | Browser.DrawOp.SetFillColor c when c.R = r && c.G = g && c.B = b -> 1
                    | _ -> 0)
            // Viewport height 200 at scrollY=0 gives ready cull band [-100, 556] (bandStep=256) in VmEntry.
            let mutable lastOps = []
            let tickReady scrollY =
                let mutable frame = doc.Tick(400.0, 200.0, 1.0, 0.0, scrollY)
                if not frame.OpsUnchanged then lastOps <- frame.Ops
                else frame <- { frame with Ops = lastOps }
                let mutable tries = 0
                while not frame.Ready && tries < 4 do
                    doc.Pump()
                    let next = doc.Tick(400.0, 200.0, 1.0, 0.0, scrollY)
                    if not next.OpsUnchanged then lastOps <- next.Ops
                    frame <- if next.OpsUnchanged then { next with Ops = lastOps } else next
                    tries <- tries + 1
                frame
            let topFrame = tickReady 0.0
            check "onscreen svg paints at top" true (hasColor 12uy 202uy 13uy topFrame)
            check "offscreen svg culled at top" false (hasColor 201uy 11uy 12uy topFrame)
            check "offscreen static transform culled at top" false (hasColor 211uy 22uy 23uy topFrame)
            check "offscreen static filter culled at top" false (hasColor 24uy 212uy 25uy topFrame)
            check "offscreen box translated into viewport still paints" true (hasColor 31uy 32uy 213uy topFrame)
            check "offscreen wide box rotated into viewport still paints" true (hasColor 33uy 214uy 34uy topFrame)
            check "offscreen box blur-expanded into viewport still paints" true (hasColor 215uy 35uy 36uy topFrame)
            check "fixed box remains pinned at top" true (hasColor 220uy 220uy 40uy topFrame)
            check "consecutive identical text fill color emitted once" 1 (countColor 44uy 55uy 66uy topFrame)

            let scrolledFrame = tickReady 900.0
            check "top svg culled when scrolled down" false (hasColor 12uy 202uy 13uy scrolledFrame)
            check "offscreen svg paints when scrolled into view" true (hasColor 201uy 11uy 12uy scrolledFrame)
            check "offscreen static transform paints when scrolled into view" true (hasColor 211uy 22uy 23uy scrolledFrame)
            check "offscreen static filter paints when scrolled into view" true (hasColor 24uy 212uy 25uy scrolledFrame)
            check "fixed box remains pinned when scrolled" true (hasColor 220uy 220uy 40uy scrolledFrame)

            let topFrameAgain = tickReady 0.0
            check "memoized cull plan preserves top svg on scroll back" true (hasColor 12uy 202uy 13uy topFrameAgain)
            check "memoized cull plan culls offscreen svg on scroll back" false (hasColor 201uy 11uy 12uy topFrameAgain)
        finally doc.Dispose()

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
        checkDynamicModuleImport()
        checkDevicePixelRatio ()
        let firstHtml = source "Document A" "#ccddff"
        let secondHtml = source "Document B" "#ffeecc"
        printfn "CASE engine-vm: open first document"
        let first = openDocument firstHtml
        try
            let assertFrame name html (document: App.EngineVm.Document) width =
                printfn "CASE engine-vm: %s" name
                let mutable actual = document.Tick(width, 400.0, 1.0, 0.0, 0.0)
                let mutable tries = 0
                while not actual.Ready && tries < 4 do
                    document.Pump()
                    let next = document.Tick(width, 400.0, 1.0, 0.0, 0.0)
                    actual <- if next.OpsUnchanged then { next with Ops = actual.Ops } else next
                    tries <- tries + 1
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
                first.InWorld(fun () -> Js.Program.runPageScriptForEffects "globalThis.__vmLifecycle = {value: 37};")
                check "second world isolated" "undefined" (second.InWorld(fun () -> Js.Program.runPageScriptToString "typeof __vmLifecycle"))
                first.InWorld(fun () -> Js.Program.runPageScriptForEffects "__vmLifecycle.value += 5;")
                assertFrame "second document retained" secondHtml second 600.0 |> ignore
                check "first document mutation retained" "42" (first.InWorld(fun () -> Js.Program.runPageScriptToString "__vmLifecycle.value"))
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
                let wrappers = openDocument """<!doctype html><title>before</title>
                    <div id="probe" style="width:123px"></div>
                    <script>
                    var el = document.getElementById('probe'), key = 'probeValue';
                    var missing = !(key in el.dataset);
                    el.dataset[key] = 'forwarded';
                    var datasetOK = missing && key in el.dataset &&
                        el.dataset.probeValue === 'forwarded' &&
                        el.getAttribute('data-probe-value') === 'forwarded';
                    el.style.setProperty('height', '17px');
                    var inlineOK = parseInt(el.style.height, 10) === 17 &&
                        parseInt(el.style.getPropertyValue('height'), 10) === 17;
                    var computed = getComputedStyle(el), writeRejected = false, methodRejected = false;
                    try { computed.width = '99px'; } catch (e) { writeRejected = e instanceof TypeError; }
                    try { computed.setProperty('width', '99px'); } catch (e) { methodRejected = e instanceof TypeError; }
                    var computedOK = parseInt(computed.width, 10) === 123 &&
                        parseInt(computed.getPropertyValue('width'), 10) === 123 &&
                        writeRejected && methodRejected;
                    el.style.paddingTop = '7px';
                    var fixedPadding = computed.paddingTop === '7px';
                    var probeParent = document.createElement('div');
                    el.parentNode.appendChild(probeParent); probeParent.appendChild(el);
                    probeParent.style.width = '310px'; el.style.paddingTop = '10%';
                    document.title = [datasetOK, inlineOK, computedOK, fixedPadding, computed.paddingTop].join(':');
                    </script>"""
                try
                    check "VM dataset, inline style and live resolved computed style" "true:true:true:true:31px"
                        (wrappers.Tick(400.0, 300.0, 1.0, 0.0, 0.0)).Title
                finally wrappers.Dispose()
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
                    window.addEventListener('error', function(event) { window.timerErrorSeen = event.error === timerError; });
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
                window.addEventListener('error', function(event) {
                    var error = event.error;
                    if (error === 'nested-failure') window.thrownReported = true;
                    else if (error instanceof OriginalSyntaxError && error.name === 'SyntaxError')
                        window.syntaxReported = true;
                });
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
        checkLocationComponents()
        checkPaintViewportCulling()
        runDelayedImage()
        printfn "PASS engine-vm lifecycle: VM/.NET frames, resize, isolated document worlds, scripts, delayed image, disposal"
        true
    with ex ->
        eprintfn "FAIL engine-vm lifecycle: %s" ex.Message
        false

/// Explicit clocks and byte deliveries, against the same compiled document entry used by a
/// headed VM tab. Each case is played twice from independent, freshly initialized worlds.
let runReplay () =
    let check name expected actual =
        if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
    let response (url: string) (body: string) : App.EngineVmInputs.ResourceResponse =
        { Status = 200; Bytes = System.Text.Encoding.UTF8.GetBytes body
          ContentType = Some "text/plain"; EffectiveUrl = url }
    let frame (doc: App.EngineVm.Document) = doc.Tick(400.0, 300.0, 1.0, 0.0, 0.0)
    let openReplay url html inputs =
        match App.EngineVm.Document.TryCreate(url, html, 400.0, 300.0, 1.0, inputs = inputs) with
        | Ok doc -> doc
        | Error reason -> failwithf "Replay document refused: %s" reason
    let requests (inputs: App.EngineVmInputs.ReplayInputs) =
        inputs.PendingResources
        |> Array.map (fun entry -> entry.Request)
        |> Array.sortBy (function
            | App.EngineVmInputs.Url url -> url
            | App.EngineVmInputs.Fetch(_, request) -> request.Url)
        |> Array.toList
    let completeUrl (inputs: App.EngineVmInputs.ReplayInputs) url =
        let pending =
            inputs.PendingResources
            |> Array.filter (fun entry -> entry.Request = App.EngineVmInputs.Url url)
        check ("pending " + url) 1 pending.Length
        check ("deliver " + url) true
            (inputs.TryComplete(pending.[0].Id, Ok (inputs.ReadResource url)))
    let pendingFetch (inputs: App.EngineVmInputs.ReplayInputs) expectedUrl =
        let matches =
            inputs.PendingResources
            |> Array.filter (fun entry ->
                match entry.Request with
                | App.EngineVmInputs.Fetch(_, request) -> request.Url = expectedUrl
                | _ -> false)
        check ("pending fetch " + expectedUrl) 1 matches.Length
        matches.[0]
    let completeFetch (inputs: App.EngineVmInputs.ReplayInputs) expectedUrl body =
        let pending = pendingFetch inputs expectedUrl
        check ("deliver fetch " + expectedUrl) true
            (inputs.TryComplete(pending.Id, Ok (response expectedUrl body)))
    let coloredRects color (painted: App.EngineVm.Frame) =
        let mutable fill = Browser.DrawOp.Color.black
        [ for op in painted.Ops do
            match op with
            | Browser.DrawOp.SetFillColor value -> fill <- value
            | Browser.DrawOp.FillRect(x, y, width, height) when fill = color ->
                yield x, y, width, height
            | _ -> () ]
    let recordTrace () =
        let trace = ResizeArray<string * string>()
        let observe name expected actual =
            check name expected actual
            trace.Add(name, sprintf "%A" actual)
        let parserUrl = "https://replay.invalid/parser/page.html"
        let resource name = "https://replay.invalid/parser/" + name
        let scripts =
            [ resource "async.js", response (resource "async.js")
                "order.push('async');queueMicrotask(function(){order.push('async-job');document.title=order.join('|');});"
              resource "blocking.js", response (resource "blocking.js")
                "order.push(document.getElementById('later')===null?'blocking':'bad-prefix');queueMicrotask(function(){order.push('blocking-job');document.title=order.join('|');});setTimeout(function(){throw {message:'boom'};},25);setTimeout(function(){order.push('timer');queueMicrotask(function(){order.push('timer-job');document.title=order.join('|');});},25);"
              resource "defer.js", response (resource "defer.js")
                "order.push('defer');document.title=order.join('|');" ]
        let inputs = App.EngineVmInputs.ReplayInputs(0L, scripts)
        let html =
            """<!doctype html><html><head><title>waiting</title></head><body>
            <script>window.order=['start'];window.addEventListener('error',function(event){order.push(event.error.message==='boom'?'reported':'wrong-error');});</script>
            <script defer src="defer.js"></script><script async src="async.js"></script>
            <script src="blocking.js"></script><div id="later"></div>
            <script>order.push(document.getElementById('later')?'body':'bad-body');document.title=order.join('|');</script>
            </body></html>"""
        let parser = openReplay parserUrl html inputs
        try
            observe "parser waits at blocking script" ("waiting", false) (let f = frame parser in f.Title, f.Ready)
            observe "three script requests"
                ([ "async.js"; "blocking.js"; "defer.js" ] |> List.map resource |> List.sort |> List.map App.EngineVmInputs.Url)
                (requests inputs)
            observe "no timer before blocking script" None parser.NextWakeDelayMs
            completeUrl inputs (resource "async.js")
            parser.Pump()
            observe "async bypasses parser barrier and checkpoints"
                ("start|async|async-job", false) (let f = frame parser in f.Title, f.Ready)
            observe "blocking and defer still pending"
                ([ resource "blocking.js"; resource "defer.js" ]
                 |> List.sort |> List.map App.EngineVmInputs.Url)
                (requests inputs)
            completeUrl inputs (resource "blocking.js")
            parser.Pump()
            let beforeDefer = "start|async|async-job|blocking|blocking-job|body"
            observe "parser resumes after blocking job" beforeDefer (frame parser).Title
            observe "equal-deadline timer wake" (Some 25L) parser.NextWakeDelayMs
            completeUrl inputs (resource "defer.js")
            parser.Pump()
            let beforeTimers = beforeDefer + "|defer"
            observe "defer executes after body" beforeTimers (frame parser).Title
            for _ in 1 .. 4 do parser.Pump()
            observe "resource-complete frame" true (frame parser).Ready
            inputs.AdvanceTo 24L
            observe "timer remaining at 24ms" (Some 1L) parser.NextWakeDelayMs
            parser.Pump()
            observe "no early timer" beforeTimers (frame parser).Title
            inputs.AdvanceTo 25L
            observe "equal deadlines now due" (Some 0L) parser.NextWakeDelayMs
            parser.Pump()
            parser.Pump()
            observe "throwing timer recovery preserves the next task and its checkpoint"
                (beforeTimers + "|reported|timer|timer-job") (frame parser).Title
            observe "timers exhausted" None parser.NextWakeDelayMs
            observe "no navigation from parser case" [] (parser.TakeWindowCommands())
        finally parser.Dispose()
        let otUrl = resource "ot-stub.js"
        let modUrl = resource "head-mod.js"
        let consentCssUrl = resource "consent.css"
        let headCssUrl = resource "head.css"
        let cssResponse url body = { response url body with ContentType = Some "text/css" }
        let dynamicHeadInputs =
            App.EngineVmInputs.ReplayInputs(0L, [
                otUrl, response otUrl "if(window.__armOt){events.push('ot-exec');}else{events.push('warm');}"
                modUrl, response modUrl "events.push('mod');document.title=events.join('|');document.body.appendChild(document.createElement('span'));"
                consentCssUrl, cssResponse consentCssUrl "body{margin:0}"
                headCssUrl, cssResponse headCssUrl "body{color:#111}" ])
        let dynamicHeadHtml =
            """<!doctype html><html><head><title>waiting</title>
            <script>
              window.events=[]; window.errors=[];
              window.addEventListener('error',function(e){
                errors.push(e.error?e.error.name:String(e.message));
                document.title='err:'+errors.join(',');
              });
            </script>
            <script src="ot-stub.js"></script>
            <script>
              window.__armOt = true;
              var link = document.createElement('link');
              link.rel = 'stylesheet'; link.href = 'consent.css';
              document.head.appendChild(link);
              var stub = document.createElement('script');
              stub.src = 'ot-stub.js';
              stub.onload = function(){
                events.push('ot-onload:' + (document.body !== null));
                window.__obs = new MutationObserver(function(records){
                  for(var i=0;i<records.length;i++)
                    for(var j=0;j<records[i].addedNodes.length;j++)
                      events.push('obs:' + records[i].addedNodes[j].tagName);
                  document.title = errors.length + ':' + events.join('|');
                });
                window.__obs.observe(document.body, { childList: true });
                document.title = errors.length + ':' + events.join('|');
              };
              document.head.appendChild(stub);
            </script>
            <script type="module" src="head-mod.js"></script>
            <link rel="stylesheet" href="head.css">
            <script>events.push('utag:' + (document.body === null));</script>
            </head><body><div id="mount"></div></body></html>"""
        let dynamicHead = openReplay parserUrl dynamicHeadHtml dynamicHeadInputs
        try
            completeUrl dynamicHeadInputs otUrl
            dynamicHead.Pump()
            observe "cached dynamic head script waits across head modules"
                ("waiting", [ App.EngineVmInputs.Url modUrl ])
                ((frame dynamicHead).Title, requests dynamicHeadInputs)
            completeUrl dynamicHeadInputs modUrl
            dynamicHead.Pump()
            observe "dynamic head script onload runs after body exists and observes mutations"
                "0:warm|utag:true|ot-exec|ot-onload:true|mod|obs:SPAN"
                (frame dynamicHead).Title
        finally dynamicHead.Dispose()
        let codeUrl, badUrl, emptyUrl = resource "unicode.js", resource "bad.js", resource "empty.js"
        let code = response codeUrl ""
        let bytes =
            Array.concat [ System.Text.Encoding.UTF8.GetBytes "var sample='水𝄞"
                           // The resource decoder consumes the entire invalid surrogate sequence as U+FFFD.
                           [| 0xeduy; 0xa0uy; 0x80uy; 0uy |]
                           System.Text.Encoding.UTF8.GetBytes "'; seen.push([sample.length,sample.charCodeAt(1),sample.charCodeAt(3),sample.charCodeAt(4)].join(':'));" ]
        let sourceInputs = App.EngineVmInputs.ReplayInputs(0L, [
            codeUrl, { code with Bytes = bytes }; badUrl, response badUrl "function {"; emptyUrl, response emptyUrl "" ])
        let sources = openReplay parserUrl """<!doctype html><title>sources</title><body><script>
            window.seen=[]; window.addEventListener('error',function(event){seen.push(event.error.name);});
            var s=document.createElement('script');
            s.textContent="seen.push('" + String.fromCharCode(55296) + "'.charCodeAt(0));";
            document.body.appendChild(s);
            </script><script src="unicode.js"></script><script src="unicode.js"></script>
            <script src="bad.js"></script><script src="bad.js"></script><script src="empty.js"></script>
            <script>document.title=seen.join('|');</script>""" sourceInputs
        try
            for url in [codeUrl; badUrl; emptyUrl] do
                completeUrl sourceInputs url
                sources.Pump()
            observe "inline, cached successful and failed, and empty script sources"
                "65533|5:55348:65533:0|5:55348:65533:0|SyntaxError|SyntaxError" (frame sources).Title
            observe "repeated script entries consume the cached body without a new request" [] (requests sourceInputs)
        finally sources.Dispose()
        let fallbackInputs = App.EngineVmInputs.ReplayInputs(0L, [])
        let fallback =
            openReplay "https://replay.invalid/nomodule/page.html"
                """<!doctype html><title>waiting</title>
                <script>window.ran=[];</script>
                <script id="legacy" noModule="false" src="parser-fallback.js"></script>
                <script nomodule>ran.push('parser-fallback');</script>
                <body><script>
                  var legacy = document.getElementById('legacy');
                  if (legacy.noModule && legacy.hasAttribute('nomodule')) ran.push('present');
                  legacy.noModule = false;
                  var external = document.createElement('script');
                  external.noModule = true; external.src = 'dynamic-fallback.js';
                  document.body.appendChild(external);
                  var inline = document.createElement('script');
                  inline.setAttribute('nomodule',''); inline.textContent = "ran.push('dynamic-fallback')";
                  document.body.appendChild(inline); inline.removeAttribute('nomodule');
                </script>
                <script type="module" nomodule>ran.push('module');document.title=ran.join('|');</script>
                </body>""" fallbackInputs
        try
            fallback.Pump()
            observe "nomodule classics skip execution without suppressing modules" "present|module" (frame fallback).Title
            observe "parser and dynamic nomodule classics do not fetch" [] (requests fallbackInputs)
        finally fallback.Dispose()
        let dependencyUrl = "https://replay.invalid/modules/dependency.js"
        let moduleInputs =
            App.EngineVmInputs.ReplayInputs(0L, [
                dependencyUrl, response dependencyUrl "export const answer = 41;" ])
        let moduleDoc =
            openReplay "https://replay.invalid/modules/page.html"
                """<!doctype html><title>waiting</title><script type="module">
            import {answer} from './dependency.js';
            document.title='module:'+answer;
            </script>""" moduleInputs
        try
            moduleDoc.Pump()
            observe "module imports use recorded dependency bytes" "module:41" (frame moduleDoc).Title
        finally moduleDoc.Dispose()
        let scopedUrl = "https://replay.invalid/modules/scoped.js"
        let mapInputs =
            App.EngineVmInputs.ReplayInputs(0L, [
                dependencyUrl, response dependencyUrl "export const answer = 41;"
                scopedUrl, response scopedUrl "import {answer} from 'dep'; export const scoped = 'scoped:' + answer;" ])
        let mapDoc =
            openReplay "https://replay.invalid/maps/page.html"
                """<!doctype html><title>waiting</title><base href="/modules/">
            <script>window.seen=[]; window.addEventListener('error',function(event){seen.push(event.error.name);});</script>
            <script type="importmap">{"imports":{"dep":"./scoped.js","lib/":"./"},"scopes":{"./scoped.js":{"dep":"./dependency.js"}}}</script>
            <script type="importmap">{"imports":{"dep":"/elsewhere.js","other":"./dependency.js"}}</script>
            <script type="importmap">{imports: {}}</script>
            <script type="importmap">[]</script>
            <script type="module">
            import {scoped} from 'dep';
            import {answer} from 'lib/dependency.js';
            import {answer as other} from 'other';
            document.title=seen.join('|')+'|'+scoped+'|'+answer+'|'+other;
            </script>""" mapInputs
        try
            mapDoc.Pump()
            observe "import maps merge, scope by module URL, resolve against the base URL, report parse errors"
                "SyntaxError|TypeError|scoped:41|41|41" (frame mapDoc).Title
        finally mapDoc.Dispose()
        let resolvedInputs =
            App.EngineVmInputs.ReplayInputs(0L, [
                dependencyUrl, response dependencyUrl "export const answer = 41;"
                scopedUrl, response scopedUrl "export const scoped = 'wrong';" ])
        let resolvedDoc =
            openReplay "https://replay.invalid/maps/resolved.html"
                """<!doctype html><title>waiting</title><base href="/modules/">
            <script>window.seen=[];</script>
            <script type="importmap">{"imports":{"dep":"./dependency.js"}}</script>
            <script type="module">
            import {answer} from 'dep';
            import {answer as direct} from './dependency.js';
            seen.push('first:'+answer+':'+direct);
            var map=document.createElement('script'); map.type='importmap';
            map.textContent=JSON.stringify({
              imports:{"./dependency.js":"./scoped.js","/modules/":"./elsewhere/","fresh":"./dependency.js"},
              scopes:{"./":{"./dependency.js":"./scoped.js","other":"./dependency.js"}}});
            document.head.appendChild(map);
            var second=document.createElement('script'); second.type='module';
            second.textContent="import {answer} from 'fresh'; import {answer as direct} from './dependency.js';"
              + "import {answer as other} from 'other'; seen.push('second:'+answer+':'+direct+':'+other);"
              + "document.title=seen.join('|');";
            document.head.appendChild(second);
            </script>""" resolvedInputs
        try
            resolvedDoc.Pump()
            observe "a later import map loses the rules that would change an already resolved specifier"
                "first:41:41|second:41:41:41" (frame resolvedDoc).Title
        finally resolvedDoc.Dispose()
        let entryUrl = resource "redirect.js"
        let effectiveEntry = "https://replay.invalid/modules/redirected.js"
        let redirectedInputs = App.EngineVmInputs.ReplayInputs(0L, [
            entryUrl, response effectiveEntry "import {value} from './dependency.js'; document.title=value;"
            dependencyUrl, response dependencyUrl "export const value='redirect:水𝄞';" ])
        let redirected = openReplay parserUrl """<title>pending</title><script type="module" src="redirect.js"></script>""" redirectedInputs
        try
            completeUrl redirectedInputs entryUrl
            redirected.Pump()
            observe "transferred module resolves relative to its effective URL" "redirect:水𝄞" (frame redirected).Title
        finally redirected.Dispose()
        let arrivalInputs = App.EngineVmInputs.ReplayInputs(0L, [])
        let arrival =
            openReplay "https://replay.invalid/arrival/page.html"
                """<!doctype html><title>waiting</title><script>
            window.arrivals=[];
            fetch('/first').then(function(r){return r.text();}).then(function(value){
              arrivals.push('first:'+value);document.title=arrivals.join('|');
            });
            fetch('/second').then(function(r){return r.text();}).then(function(value){
              arrivals.push('second:'+value);document.title=arrivals.join('|');
            });
            </script>""" arrivalInputs
        try
            observe "two fetches registered before delivery" 2 arrivalInputs.PendingResources.Length
            pendingFetch arrivalInputs "https://replay.invalid/first" |> ignore
            pendingFetch arrivalInputs "https://replay.invalid/second" |> ignore
            arrivalInputs.AdvanceTo 8L
            completeFetch arrivalInputs "https://replay.invalid/second" "two"
            arrivalInputs.AdvanceTo 9L
            completeFetch arrivalInputs "https://replay.invalid/first" "one"
            observe "both arrivals settled before the VM turn" [] (requests arrivalInputs)
            observe "resource reactions wait for VM checkpoint" "waiting" (frame arrival).Title
            arrival.Pump()
            observe "fetch jobs follow delivery, not registration, order"
                "second:two|first:one" (frame arrival).Title
            observe "arrival case makes no navigation" [] (arrival.TakeWindowCommands())
        finally arrival.Dispose()
        let missingUrl = "https://replay.invalid/errors/missing.js"
        let failedInputs = App.EngineVmInputs.ReplayInputs(0L, [])
        let failed =
            openReplay "https://replay.invalid/errors/page.html"
                """<!doctype html><title>waiting</title><script src="missing.js"></script>
            <script>document.title='continued';
            fetch('/reject').then(function(){document.title='incorrectly-resolved';},
                                  function(){document.title='rejected';});
            window.addEventListener('unhandledrejection', () => { document.title += '|unhandled'; });
            var calls = [], caught;
            var wrapped = new Proxy(fetch('/wrapped'), {
                get(target, key) {
                    if (key !== 'then') return target[key];
                    return new Proxy(new Proxy(target.then, {
                        apply(fn, receiver, args) {
                            calls.push(receiver === wrapped ? 'apply' : 'wrong receiver');
                            return Reflect.apply(fn, target, args);
                        }
                    }), {});
                }
            });
            try { Promise.prototype.then.call(wrapped); }
            catch (e) { calls.push(e.name); }
            wrapped.catch(e => { caught = e; });
            (async function () {
                try { await wrapped; document.title += '|incorrectly-resolved'; }
                catch (e) { document.title += '|' + calls.join(',') + '|' + (caught === e) + ':' + e.name; }
            })();
            </script>""" failedInputs
        try
            observe "failed parser resource is pending"
                [ App.EngineVmInputs.Url missingUrl ] (requests failedInputs)
            let pending = failedInputs.PendingResources
            observe "error delivery is accepted" true
                (failedInputs.TryComplete(pending.[0].Id, Error "recorded resource failure"))
            failed.Pump()
            observe "failed script does not block following parser script"
                "continued" (frame failed).Title
            let rejected = pendingFetch failedInputs "https://replay.invalid/reject"
            check "deliver recorded fetch failure" true
                (failedInputs.TryComplete(rejected.Id, Error "recorded fetch failure"))
            failed.Pump()
            observe "failed fetch rejects its promise" "rejected" (frame failed).Title
            let wrapped = pendingFetch failedInputs "https://replay.invalid/wrapped"
            check "deliver wrapped fetch failure" true
                (failedInputs.TryComplete(wrapped.Id, Error "recorded wrapped failure"))
            failed.Pump()
            observe "catch and await call proxied then with the wrapper and handle the same rejection"
                "rejected|TypeError,apply,apply|true:TypeError" (frame failed).Title
            observe "failed resources no longer pending" [] (requests failedInputs)
        finally failed.Dispose()
        let urlA = "https://replay.invalid/a/page.html"
        let urlB = "https://replay.invalid/b/page.html"
        let aInputs = App.EngineVmInputs.ReplayInputs(0L, [])
        let bInputs = App.EngineVmInputs.ReplayInputs(0L, [])
        let aHtml =
            """<!doctype html><html><head><title>A</title><style>
            body{margin:0}#panel{position:absolute;left:14px;top:9px;width:60px;height:40px;background:#112233}
            </style></head><body><div id="panel"></div><script>
            window.events=['A'];
            document.addEventListener('keydown',function(e){
              if(e.key==='a'){
                var panel=document.getElementById('panel');
                panel.style.width='120px';panel.style.backgroundColor='#cc3300';
                setTimeout(function(){events.push('timer');document.title=events.join('|');},13);
                fetch('/a').then(function(r){return r.text();}).then(function(v){
                  events.push('fetch:'+v);document.title=events.join('|');
                });e.preventDefault();
              } else if(e.key==='n'){
                fetch('/late');
                setTimeout(function(){
                  events.push('navigate');document.title=events.join('|');location.assign('/away');
                },7);
                setTimeout(function(){events.push('stale');document.title=events.join('|');},7);
              }
            });
            </script></body></html>"""
        let bHtml =
            """<!doctype html><html><head><title>B</title></head><body><script>
            window.events=['B'];
            setTimeout(function(){events.push('timer');document.title=events.join('|');},19);
            fetch('/b').then(function(r){return r.text();}).then(function(v){
              events.push('fetch:'+v);document.title=events.join('|');
            });
            </script></body></html>"""
        let a = openReplay urlA aHtml aInputs
        try
            let b = openReplay urlB bHtml bInputs
            try
                observe "world B initially waits 19ms" (Some 19L) b.NextWakeDelayMs
                observe "world A starts with no timers" None a.NextWakeDelayMs
                aInputs.AdvanceTo 5000000000L
                let input = a.Input(Browser.VmWire.KeyDown("a", false, false))
                observe "real keydown is handled and invalidates rendering"
                    (true, true, true) (input.Handled, input.LayoutDirty, input.PaintDirty)
                observe "keydown changed the painted rectangle"
                    [ 14.0, 9.0, 120.0, 40.0 ]
                    (frame a |> coloredRects (Browser.DrawOp.Color.rgb 204uy 51uy 0uy))
                observe "late clock produces exact timer delay" (Some 13L) a.NextWakeDelayMs
                observe "world B clock survives world A activation" (Some 19L) b.NextWakeDelayMs
                observe "independent fetches remain pending" 2
                    (aInputs.PendingResources.Length + bInputs.PendingResources.Length)
                completeFetch bInputs "https://replay.invalid/b" "b"
                b.Pump()
                observe "B fetch checkpoint" "B|fetch:b" (frame b).Title
                observe "A has not received B bytes" "A" (frame a).Title
                bInputs.AdvanceTo 19L
                b.Pump()
                observe "B timer fires in B's clock" "B|fetch:b|timer" (frame b).Title
                observe "B has no wake left" None b.NextWakeDelayMs
                aInputs.AdvanceTo 5000000012L
                observe "A timer still awaits one virtual millisecond" (Some 1L) a.NextWakeDelayMs
                a.Pump()
                observe "A does not fire early" "A" (frame a).Title
                aInputs.AdvanceTo 5000000013L
                a.Pump()
                observe "A wide-clock timer fires" "A|timer" (frame a).Title
                completeFetch aInputs "https://replay.invalid/a" "a"
                a.Pump()
                observe "A fetch completes only in A" "A|timer|fetch:a" (frame a).Title
                observe "B retained its previous title" "B|fetch:b|timer" (frame b).Title
                a.Input(Browser.VmWire.KeyDown("n", false, false)) |> ignore
                observe "navigation and stale timer share a deadline" (Some 7L) a.NextWakeDelayMs
                let late = aInputs.PendingResources
                observe "navigation leaves one outstanding delivery" 1 late.Length
                aInputs.AdvanceTo 5000000020L
                a.Pump()
                observe "navigation wins the equal-deadline timer"
                    "A|timer|fetch:a|navigate" (frame a).Title
                a.Pump()
                observe "queued navigation suppresses later callback"
                    "A|timer|fetch:a|navigate" (frame a).Title
                observe "navigation is queued for the native shell"
                    [ App.BrowserDomBridge.VmNavigate(1, "/away") ] (a.TakeWindowCommands())
                observe "navigation command consumed" [] (a.TakeWindowCommands())
                observe "other world unaffected by navigation" "B|fetch:b|timer" (frame b).Title
                a.Dispose()
                observe "disposing navigated world cancels delivery" false
                    (aInputs.TryComplete(late.[0].Id, Ok (response urlA "too-late")))
                observe "world B remains usable after world A disposal" "B|fetch:b|timer" (frame b).Title
            finally b.Dispose()
        finally a.Dispose()
        let replacementUrl = "https://replay.invalid/replacement/page.html"
        let replacementInputs = App.EngineVmInputs.ReplayInputs(0L, [])
        let oldHtml =
            """<!doctype html><title>old</title><script>
            fetch('/old');setTimeout(function(){document.title='stale';},11);
            </script>"""
        let replace = openReplay replacementUrl oldHtml replacementInputs
        try
            observe "old document has a pending fetch" 1 replacementInputs.PendingResources.Length
            observe "old timer scheduled" (Some 11L) replace.NextWakeDelayMs
            let oldRequest = replacementInputs.PendingResources.[0]
            replacementInputs.AdvanceTo 5L
            let newHtml =
                """<title>new</title><script>
                fetch("/new").then(function(r){return r.text();}).then(function(v){document.title="new-fetch:"+v;});
                setTimeout(function(){document.title="new-timer";},13);
                </script>"""
            let javascript = "'" + newHtml.Replace("\r", "").Replace("\n", "") + "'"
            replace.NavigateJavascript("javascript:" + System.Uri.EscapeDataString javascript)
            observe "javascript string completion replaces the document" "new" (frame replace).Title
            observe "replaced document's clock starts at current replay time" (Some 13L) replace.NextWakeDelayMs
            observe "late old fetch cannot complete after replacement" false
                (replacementInputs.TryComplete(oldRequest.Id, Ok (response replacementUrl "old")))
            let newRequests = replacementInputs.PendingResources
            observe "replacement creates one new pending fetch" 1 newRequests.Length
            observe "replacement does not reuse canceled request IDs" true
                (newRequests.[0].Id > oldRequest.Id)
            completeFetch replacementInputs "https://replay.invalid/new" "ok"
            replace.Pump()
            observe "replacement fetch runs in new world" "new-fetch:ok" (frame replace).Title
            replacementInputs.AdvanceTo 18L
            replace.Pump()
            observe "replacement timer runs, stale timer is gone" "new-timer" (frame replace).Title
            observe "replacement timer exhausted" None replace.NextWakeDelayMs
            observe "replacement makes no shell navigation" [] (replace.TakeWindowCommands())
        finally replace.Dispose()
        let imageUrl = "https://replay.invalid/images/red.png"
        let imageRecording file =
            let bytes =
                System.IO.File.ReadAllBytes(
                    System.IO.Path.Combine(System.AppContext.BaseDirectory, "..", "..", "..", "..",
                                          "tests", "rendering", "picture-srcset", file))
            { response imageUrl "" with Bytes = bytes; ContentType = Some "image/png" }
        let attributedFrame doc =
            let wasEnabled = App.EngineAttribution.Child.enabled
            App.EngineAttribution.Child.enabled <- true
            App.EngineAttribution.Child.reset ()
            try
                let painted = frame doc
                painted, App.EngineAttribution.Child.take ()
            finally
                App.EngineAttribution.Child.reset ()
                App.EngineAttribution.Child.enabled <- wasEnabled
        let bucketCount name (buckets: App.EngineAttribution.Bucket array) =
            buckets |> Array.tryFind (fun bucket -> bucket.Name = name)
            |> Option.map (fun bucket -> bucket.Count) |> Option.defaultValue 0L
        let imageInputs = App.EngineVmInputs.ReplayInputs(0L, [ imageUrl, imageRecording "red-1x.png" ])
        let imageHtml =
            """<!doctype html><html><head><style>body{margin:0}</style></head><body>
            <img src="red.png" style="position:absolute;left:11px;top:17px;width:100px;height:60px">
            </body></html>"""
        let imageDoc = openReplay "https://replay.invalid/images/page.html" imageHtml imageInputs
        let imagePixelsMatch color (painted: App.EngineVm.Frame) =
            [ for op in painted.Ops do
                match op with
                | Browser.DrawOp.DrawImage(_, _, _, _, bitmap)
                | Browser.DrawOp.DrawImageNearest(_, _, _, _, bitmap) ->
                    let fb = Browser.ImageHandles.framebufferOf bitmap
                    yield App.Sim.ImageCompare.pixelMatches fb (fb.W / 2) (fb.H / 2) color 0
                | _ -> () ]
        let red: Rbt.Renderer.Types.Color = { R = 220uy; G = 40uy; B = 40uy; A = 255uy }
        let blue: Rbt.Renderer.Types.Color = { R = 40uy; G = 60uy; B = 220uy; A = 255uy }
        try
            let painted, buckets = attributedFrame imageDoc
            observe "fixed-size replay image first frame performs one layout" 1L
                (bucketCount "worker.vm.frame.style-layout" buckets)
            observe "already decoded fixed-size image needs no extra paint" 0L
                (bucketCount "worker.vm.frame.layout-reuse" buckets)
            let images =
                [ for op in painted.Ops do
                    match op with
                    | Browser.DrawOp.DrawImage(x, y, width, height, bitmap) ->
                        yield (x, y, width, height, bitmap.W, bitmap.H)
                    | _ -> () ]
            observe "recorded PNG is decoded natively and painted at authored geometry"
                [ 11.0, 17.0, 100.0, 60.0, 100, 60 ] images
            observe "image case uses no async resource requests" [] (requests imageInputs)
            observe "recorded red PNG pixels reach the display list" [ true ] (imagePixelsMatch red (frame imageDoc))
            let blueInputs = App.EngineVmInputs.ReplayInputs(0L, [ imageUrl, imageRecording "blue-fallback.png" ])
            let blueDoc = openReplay "https://replay.invalid/images/page.html" imageHtml blueInputs
            try
                blueDoc.Pump()
                observe "same URL uses the second world's recorded blue bytes" [ true ] (imagePixelsMatch blue (frame blueDoc))
                observe "reactivating the first world preserves its red bytes" [ true ] (imagePixelsMatch red (frame imageDoc))
            finally blueDoc.Dispose()
            observe "disposing another image world preserves the first" [ true ] (imagePixelsMatch red (frame imageDoc))
        finally imageDoc.Dispose()
        let fallbackUrl = "https://replay.invalid/images/blue.png"
        let pictureInputs =
            App.EngineVmInputs.ReplayInputs(0L,
                [ imageUrl, imageRecording "red-1x.png"
                  fallbackUrl, { imageRecording "blue-fallback.png" with EffectiveUrl = fallbackUrl } ])
        let pictureDoc =
            openReplay "https://replay.invalid/images/page.html"
                """<!doctype html><html><head><title>starting</title><style>
                body { margin: 0; }
                .row { display: flex; width: 320px; }
                .contents { display: contents; }
                .contents > .card { display: flex; flex-direction: column; width: 100%; }
                .card-body { display: flex; flex-direction: row-reverse; width: 100%; }
                .media { flex: 0 0 200px; }
                .headline { flex: 1; }
                picture { display: block; position: relative; padding-top: 80%; }
                picture > img { display: block; position: absolute; top: 0; left: 0; width: 100%; height: 100%; }
                </style></head><body>
                <div class="row"><div class="contents"><article class="card"><div class="card-body">
                <div class="media"><picture><source id="small" media="(max-width:500px)"><img id="photo"></picture></div>
                <div class="headline">Headline</div></div></article></div></div>
                <script>
                var photo=document.getElementById('photo');
                var blank=photo.currentSrc;
                photo.src='blue.png';
                document.getElementById('small').setAttribute('srcset','red.png');
                // The attributes are set, but the queued selection has not run in this task.
                document.title='before:['+blank+']['+photo.currentSrc+']['+photo.currentSrc+']';
                document.addEventListener('keydown',function(){
                    document.title=photo.src+'|'+photo.currentSrc+'|'+photo.currentSrc;
                });
                </script></body></html>""" pictureInputs
        try
            let tick width = pictureDoc.Tick(width, 300.0, 1.0, 0.0, 0.0)
            let small = tick 400.0
            observe "currentSrc reads do not start a request before image selection" "before:[][][]" small.Title
            let checkPicture label width url color painted =
                observe (label + " paints the selected recorded bitmap before JS reads currentSrc")
                    [ true ] (imagePixelsMatch color painted)
                let destinations =
                    painted.Ops |> List.choose (function
                        | Browser.DrawOp.DrawImage(x, y, w, h, _) -> Some (x, y, w, h)
                        | _ -> None)
                observe (label + " paints inside the flex card's assigned width")
                    [ 120.0, 0.0, 200.0, 160.0 ] destinations
                pictureDoc.Input(Browser.VmWire.KeyDown("i", false, false)) |> ignore
                let after = tick width
                observe (label + " reflects the absolute fallback src and stable currentSrc")
                    (fallbackUrl + "|" + url + "|" + url) after.Title
                observe (label + " keeps the selected bitmap after repeated currentSrc reads")
                    [ true ] (imagePixelsMatch color after)
            checkPicture "narrow picture" 400.0 imageUrl red small
            checkPicture "resized picture" 640.0 fallbackUrl blue (tick 640.0)
        finally pictureDoc.Dispose()
        let intrinsicInputs = App.EngineVmInputs.ReplayInputs(0L, [ imageUrl, imageRecording "red-1x.png" ])
        let intrinsicDoc =
            openReplay "https://replay.invalid/images/page.html"
                """<!doctype html><html><head><style>body{margin:0}</style></head><body><img src="red.png"></body></html>""" intrinsicInputs
        try
            let painted, buckets = attributedFrame intrinsicDoc
            observe "already decoded intrinsic image is laid out just once" 1L
                (bucketCount "worker.vm.frame.style-layout" buckets)
            let images =
                [ for op in painted.Ops do
                    match op with
                    | Browser.DrawOp.DrawImage(_, _, width, height, bitmap) ->
                        let fb = Browser.ImageHandles.framebufferOf bitmap
                        let red: Rbt.Renderer.Types.Color = { R = 220uy; G = 40uy; B = 40uy; A = 255uy }
                        yield (width, height, bitmap.W, bitmap.H,
                               App.Sim.ImageCompare.pixelMatches fb (fb.W / 2) (fb.H / 2) red 0)
                    | _ -> () ]
            observe "undimensioned replay image settles at intrinsic geometry"
                [ 100.0, 60.0, 100, 60, true ] images
        finally intrinsicDoc.Dispose()
        let clippedDoc =
            openReplay "https://replay.invalid/images/page.html"
                """<!doctype html><style>body{margin:0;background:white}
                img{position:absolute;top:8px;width:40px;height:40px;object-fit:cover}
                .round{left:16px;border-radius:100%}.square{left:88px}</style>
                <img class=round src=red.png><img class=square src=red.png>"""
                (App.EngineVmInputs.ReplayInputs(0L, [ imageUrl, imageRecording "red-1x.png" ]))
        try
            clippedDoc.Pump()
            let painted = frame clippedDoc
            let white = Rbt.Renderer.Types.Color.white
            let fb = Rbt.Renderer.Scene.render (Rbt.Renderer.Raster.create()) 160 64
                         (Rbt.Renderer.Cmd.Clear white :: Browser.RendererBackend.translateAt painted.ScrollX painted.ScrollY painted.Ops)
            let matches x y color = App.Sim.ImageCompare.pixelMatches fb x y color 0
            observe "round photo crops its corners; square cover photo crops only outside its box"
                [true;true;true;true;true] [matches 17 9 white; matches 36 28 red; matches 87 28 white;
                                           matches 89 9 red; matches 128 28 white]
        finally clippedDoc.Dispose()
        // Unlike <img>, a CSS background first requests its image while rendering. Even a
        // replay completion must not cause another paint before delivering the first frame.
        let backgroundInputs = App.EngineVmInputs.ReplayInputs(0L, [ imageUrl, imageRecording "red-1x.png" ])
        let backgroundDoc =
            openReplay "https://replay.invalid/images/page.html"
                """<!doctype html><style>
                body{margin:0}main{height:60px;width:100px;background-color:lime;background-image:url(red.png);background-repeat:no-repeat}
                </style><main></main>"""
                backgroundInputs
        try
            backgroundDoc.Pump()
            let first = frame backgroundDoc
            let background = Browser.DrawOp.Color.rgba 0uy 255uy 0uy 255uy
            observe "first frame paints the element while its background image is pending"
                (false, [ 0.0, 0.0, 100.0, 60.0 ], []) (first.Ready, coloredRects background first, imagePixelsMatch red first)
            let next = frame backgroundDoc
            observe "next frame paints the completed CSS background" (true, [ true ])
                (next.Ready, imagePixelsMatch red next)
        finally backgroundDoc.Dispose()
        // Model a saturated image connection: the first image admitted can complete,
        // while the next response is held. The first story must paint before the later one.
        let laterUrl = "https://replay.invalid/images/blue.png"
        let priorityInputs =
            App.EngineVmInputs.ReplayInputs(0L,
                [ imageUrl, imageRecording "red-1x.png"
                  laterUrl, { imageRecording "blue-fallback.png" with EffectiveUrl = laterUrl } ])
        use priorityBroker = new App.EngineNativeBroker.Session(Some priorityInputs)
        use priorityClient =
            new App.EngineNativeClient.Session(fun bytes ->
                priorityBroker.HandleAsync(bytes, System.Threading.CancellationToken.None).GetAwaiter().GetResult())
        let priorityTransport = priorityClient.Services
        let mutable firstPhoto = None
        let mutable releaseLater = false
        let priorityServices =
            { priorityTransport with
                Query = fun bytes ->
                    let r = App.EngineNativeProtocol.reader bytes
                    if r.Byte() <> 7 || releaseLater then priorityTransport.Query bytes
                    else
                        let url = Browser.VmWire.readString r
                        if firstPhoto.IsNone then firstPhoto <- Some url
                        if firstPhoto = Some url then priorityTransport.Query bytes else [| 12uy |], None }
        let priorityDoc =
            match App.EngineVm.Document.TryCreate("https://replay.invalid/images/page.html",
                """<!doctype html><picture><source media="(min-width:300px)" srcset="red.png">
                <img src="blue.png" width="100" height="60"></picture>
                <div style="height:100px"></div><img src="blue.png" width="100" height="60" loading="lazy">""",
                400.0, 300.0, 1.0, inputs = priorityInputs, nativeServices = priorityServices) with
            | Ok doc -> doc
            | Error reason -> failwithf "Photo admission document refused: %s" reason
        let mutable lastPriorityOps : Browser.DrawOp.DrawOp list = []
        let priorityFrame () =
            let decoded = App.EngineVm.decodeFrameWithCache 0.0 0.0 lastPriorityOps (priorityDoc.TickBytes(400.0, 300.0, 1.0, 0.0, 0.0)) priorityBroker.ResolveImage
            lastPriorityOps <- decoded.Ops
            decoded
        try
            let first = priorityFrame ()
            observe "first story photo paints while the later photo is held" (false, [ true ])
                (first.Ready, imagePixelsMatch red first)
            releaseLater <- true
            let completed = priorityFrame ()
            observe "later photo paints after its response is released" [ false; true ] (imagePixelsMatch blue completed)
        finally priorityDoc.Dispose()
        // Hold the native image poll, rather than the replay resource request: images use
        // the synchronous native query path and ReplayInputs cannot delay that response.
        let delayedInputs = App.EngineVmInputs.ReplayInputs(0L, [ imageUrl, imageRecording "red-1x.png" ])
        use delayedBroker = new App.EngineNativeBroker.Session(Some delayedInputs)
        use delayedClient =
            new App.EngineNativeClient.Session(fun bytes ->
                delayedBroker.HandleAsync(bytes, System.Threading.CancellationToken.None).GetAwaiter().GetResult())
        let mutable released = false
        let mutable heldPolls = 0
        let originalServices = delayedClient.Services
        let delayedServices =
            { originalServices with
                Query = fun bytes ->
                    let r = App.EngineNativeProtocol.reader bytes
                    if r.Byte() = 7 && Browser.VmWire.readString r = imageUrl && not released then
                        heldPolls <- heldPolls + 1
                        [| 12uy |], None
                    else originalServices.Query bytes }
        let delayedHtml =
            """<!doctype html><html><head><style>body{margin:0}</style></head><body>
            <img src="red.png"><div id="host"></div><div id="hidden" style="display:none"><img src="red.png"></div>
            <script>
            var root=document.getElementById('host').attachShadow({mode:'open'});
            var shadowImage=document.createElement('img');shadowImage.src='red.png';root.appendChild(shadowImage);
            document.addEventListener('keydown',function(e){
              if(e.key==='r') document.getElementById('hidden').style.display='block';
            });
            </script></body></html>"""
        let delayedDoc =
            match App.EngineVm.Document.TryCreate("https://replay.invalid/images/page.html", delayedHtml,
                                                  400.0, 300.0, 1.0, inputs = delayedInputs,
                                                  nativeServices = delayedServices) with
            | Ok doc -> doc
            | Error reason -> failwithf "Delayed replay document refused: %s" reason
        let mutable lastDelayedOps : Browser.DrawOp.DrawOp list = []
        let delayedFrame width =
            let decoded = App.EngineVm.decodeFrameWithCache 0.0 0.0 lastDelayedOps (delayedDoc.TickBytes(width, 300.0, 1.0, 0.0, 0.0)) delayedBroker.ResolveImage
            lastDelayedOps <- decoded.Ops
            decoded
        let imageGeometry (painted: App.EngineVm.Frame) =
            [ for op in painted.Ops do
                match op with
                | Browser.DrawOp.DrawImage(_, _, width, height, bitmap)
                | Browser.DrawOp.DrawImageNearest(_, _, width, height, bitmap) ->
                    let fb = Browser.ImageHandles.framebufferOf bitmap
                    let red: Rbt.Renderer.Types.Color = { R = 220uy; G = 40uy; B = 40uy; A = 255uy }
                    yield width, height, App.Sim.ImageCompare.pixelMatches fb (fb.W / 2) (fb.H / 2) red 0
                | _ -> () ]
        try
            observe "shared delayed image has no painted pixels before delivery" [] (delayedFrame 400.0 |> imageGeometry)
            observe "shared delayed image was actually held" true (heldPolls > 0)
            released <- true
            observe "shared delayed image updates light and shadow intrinsic geometry"
                [ 100.0, 60.0, true; 100.0, 60.0, true ] (delayedFrame 400.0 |> imageGeometry)
            delayedDoc.Input(Browser.VmWire.KeyDown("r", false, false)) |> ignore
            observe "reopened subtree uses delivered image intrinsic geometry"
                [ 100.0, 60.0, true; 100.0, 60.0, true; 100.0, 60.0, true ]
                (delayedFrame 200.0 |> imageGeometry)
        finally delayedDoc.Dispose()
        let rebasedUrl = "https://replay.invalid/other/red.png"
        let rebaseInputs =
            App.EngineVmInputs.ReplayInputs(0L,
                [ imageUrl, imageRecording "red-1x.png"
                  rebasedUrl, { imageRecording "blue-fallback.png" with EffectiveUrl = rebasedUrl } ])
        let rebaseHtml =
            """<!doctype html><html><head><title>scheduled</title></head><body><img id="old" src="red.png"><script>
            setTimeout(function() {
                try {
                    document.title = 'timer';
                    var oldWidth = document.getElementById('old').naturalWidth;
                    history.replaceState(null, '', '/other/page.html');
                    var fresh = document.createElement('img');
                    fresh.src = 'red.png';
                    document.title = oldWidth + '|' + fresh.complete + '|' + fresh.naturalWidth;
                } catch (e) { document.title = 'error:' + e; }
            }, 10);
            </script></body></html>"""
        let rebaseDoc = openReplay "https://replay.invalid/images/page.html" rebaseHtml rebaseInputs
        try
            rebaseDoc.Pump()
            frame rebaseDoc |> ignore
            rebaseInputs.AdvanceTo 10L
            rebaseDoc.Pump()
            observe "relative image lookup after history rebase does not reuse old bytes"
                "100|false|0" (frame rebaseDoc).Title
        finally rebaseDoc.Dispose()
        // SVG images are rendered by the engine itself (Paint.fs, through a function slot that a
        // module-level `do` fills): an SVG file and an SVG data URL must draw their shapes, not
        // only take their size.
        let svgUrl = "https://replay.invalid/images/shape.svg"
        let svgMarkup color =
            sprintf "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"40\" height=\"30\"><rect x=\"0\" y=\"0\" width=\"40\" height=\"30\" fill=\"%s\"/></svg>" color
        let dataUrl = "data:image/svg+xml," + System.Uri.EscapeDataString(svgMarkup "rgb(200,10,140)")
        let svgResponse url (text: string) : App.EngineVmInputs.ResourceResponse =
            { response url "" with Bytes = System.Text.Encoding.UTF8.GetBytes text; ContentType = Some "image/svg+xml" }
        let svgInputs =
            App.EngineVmInputs.ReplayInputs(0L,
                [ svgUrl, svgResponse svgUrl (svgMarkup "rgb(10,200,30)")
                  dataUrl, svgResponse dataUrl (svgMarkup "rgb(200,10,140)") ])
        let svgHtml =
            sprintf """<!doctype html><html><head><style>body{margin:0}</style></head><body>
            <img src="shape.svg" style="position:absolute;left:11px;top:17px;width:40px;height:30px">
            <img src="%s" style="position:absolute;left:71px;top:17px;width:40px;height:30px">
            </body></html>""" dataUrl
        let svgDoc = openReplay "https://replay.invalid/images/svg.html" svgHtml svgInputs
        try
            svgDoc.Pump()
            let painted = frame svgDoc
            let fills color =
                painted.Ops |> List.filter (fun op -> op = Browser.DrawOp.SetFillColor color) |> List.length
            let translations =
                [ for op in painted.Ops do
                    match op with
                    | Browser.DrawOp.Translate(x, y) -> yield x, y
                    | _ -> () ]
            observe "SVG file image draws its shape" true (fills (Browser.DrawOp.Color.rgba 10uy 200uy 30uy 255uy) > 0)
            observe "SVG data URL image draws its shape" true (fills (Browser.DrawOp.Color.rgba 200uy 10uy 140uy 255uy) > 0)
            observe "SVG images are placed at their boxes" true
                (List.contains (11.0, 17.0) translations && List.contains (71.0, 17.0) translations)
        finally svgDoc.Dispose()
        trace |> Seq.toList
    try
        App.EngineVm.configureVm()
        for file, expected in
            [ "test_wasm_page.html", "WASM PASS"; "test_wasm_memory.html", "WASM MEMORY PASS"
              "test_wasm_control.html", "WASM CONTROL PASS"; "test_wasm_state.html", "WASM STATE PASS"
              "test_wasm_table.html", "WASM TABLE PASS"; "test_wasm_i64.html", "WASM I64 PASS"
              "test_wasm_float.html", "WASM FLOAT PASS"; "test_wasm_live_memory.html", "WASM LIVE MEMORY PASS"
              "test_wasm_memory_capacity.html", "WASM CAPACITY PASS"
              "test_wasm_memory_grow.html", "WASM GROW PASS"; "test_wasm_imports.html", "WASM IMPORT PASS"
              "test_wasm_import_float.html", "WASM IMPORT FLOAT PASS"
              "test_wasm_export_float.html", "WASM EXPORT FLOAT PASS" ] do
            let html = System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "test-pages", file))
            let doc = openReplay ("https://replay.invalid/" + file) html (App.EngineVmInputs.ReplayInputs(0L, []))
            try
                let mutable pumps = 0
                while pumps < 50 && (pumps = 0 || doc.NextWakeDelayMs = Some 0L) do
                    doc.Pump()
                    pumps <- pumps + 1
                check file expected (frame doc).Title
            finally doc.Dispose()
        let wasmUrl = "https://replay.invalid/add.wasm"
        let wasmBytes = Convert.FromHexString("0061736d0100000001070160027f7f017f030201000707010361646400000a09010700200020016a0b")
        let wasmResponse = { response wasmUrl "" with Bytes = wasmBytes; ContentType = Some "application/wasm" }
        let fetchInputs = App.EngineVmInputs.ReplayInputs(0L, [])
        let fetched = openReplay "https://replay.invalid/loader.html"
                          """<!doctype html><title>waiting</title><script>
                          fetch('/add.wasm').then(function(r){return r.arrayBuffer();})
                            .then(function(b){
                              var reader = new Uint8Array([0,97,115,109,1,0,0,0,1,5,1,96,0,1,127,3,2,1,0,
                                5,4,1,1,1,1,7,9,2,1,109,2,0,1,102,0,0,10,9,1,7,0,65,0,40,2,0,11]);
                              var e = new WebAssembly.Instance(new WebAssembly.Module(reader)).exports;
                              new Uint8Array(e.m.buffer).set(new Uint8Array(b));
                              if(e.f() !== 0x6d736100) throw new Error('network copy into live Wasm memory');
                              return WebAssembly.instantiate(b);
                            })
                            .then(function(m){document.title='sum:'+m.instance.exports.add(19,23);})
                            .catch(function(e){document.title=String(e);});
                          </script>""" fetchInputs
        try
            let pending = pendingFetch fetchInputs wasmUrl
            check "deliver recorded binary fetch" true (fetchInputs.TryComplete(pending.Id, Ok wasmResponse))
            fetched.Pump()
            check "Wasm consumes a recorded binary fetch" "sum:42" (frame fetched).Title
        finally fetched.Dispose()
        let first = recordTrace()
        check "fresh-world replay is identical" first (recordTrace())
        printfn "PASS engine-vm replay: deterministic compiled driver"
        true
    with ex ->
        eprintfn "FAIL engine-vm replay: %s" ex.Message
        false

/// Exercises the shared display decoder independently of the VM snapshot.
let runWireTests () =
    let check name expected actual =
        if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
    let encode write =
        use bytes = new System.IO.MemoryStream()
        let writer = Browser.VmWire.createWriter 256 System.Int32.MaxValue
                         (fun buffer count -> bytes.Write(buffer, 0, count))
        write writer
        Browser.VmWire.flushWriter writer
        bytes.ToArray()
    let decode (bytes: byte[]) read =
        let mutable offset = 0
        let reader: Browser.VmWire.Reader =
            { Byte = fun () ->
                if offset >= bytes.Length then failwith "Truncated wire test input"
                let value = int bytes.[offset]
                offset <- offset + 1
                value
              Remaining = fun () -> bytes.Length - offset
              ReadBytes = fun count ->
                if count < 0 || count > bytes.Length - offset then failwith "Truncated wire test input"
                let slice = Array.zeroCreate<byte> count
                if count > 0 then
                    Array.Copy(bytes, offset, slice, 0, count)
                    offset <- offset + count
                slice
              ReadString = fun count ->
                if count < 0 || count * 2 > bytes.Length - offset then failwith "Truncated wire test input"
                let s = Browser.VmWire.readUtf16FromBytes bytes offset count
                offset <- offset + count * 2
                s }
        let value = read reader
        check "complete wire consumption" bytes.Length offset
        value
    let rejected name bytes read =
        let error =
            try
                decode bytes read |> ignore
                None
            with ex -> Some ex
        match error with
        | Some (:? System.OutOfMemoryException as ex) -> raise ex
        | Some _ -> ()
        | None -> failwithf "%s: malformed wire input accepted" name
    let patterns depth =
        encode (fun w ->
            Browser.VmWire.writeInt w 1
            for _ in 1 .. depth do
                w.Byte 49
                Browser.VmWire.writeString w ""
                w.Byte 0
                Browser.VmWire.writeInt w 1
            w.Byte 0
            for _ in 1 .. depth do
                Browser.VmWire.writeFloat w 3.0
                Browser.VmWire.writeFloat w 4.0)
    try
        let golden =
            [| 0xfeuy; 0xffuy; 0xffuy; 0xffuy
               0x42uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0xf8uy; 0x7fuy
               0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0x80uy
               4uy; 0uy; 0uy; 0uy; 0x41uy; 0uy; 0uy; 0xd8uy
               0uy; 0xdcuy; 0xffuy; 0xdfuy; 1uy |]
        let nanBits = 0x7ff8000000000042L
        // Construct the lone surrogate at runtime: compiled string literals can replace it.
        let goldenText = String [| 'A'; char 0xd800; char 0xdc00; char 0xdfff |]
        let writeGolden (w: Browser.VmWire.Writer) =
            Browser.VmWire.writeInt w -2
            Browser.VmWire.writeFloat w (System.BitConverter.Int64BitsToDouble nanBits)
            Browser.VmWire.writeFloat w -0.0
            Browser.VmWire.writeString w goldenText
            Browser.VmWire.writeBool w true
        check "golden scalar bytes" golden (encode writeGolden)
        for capacity in [ 1; 3; 8; 9; 32 ] do
            let chunks = ResizeArray<byte[]>()
            let w = Browser.VmWire.createWriter capacity golden.Length
                        (fun buffer count -> chunks.Add(Array.sub buffer 0 count))
            writeGolden w
            Browser.VmWire.flushWriter w
            Browser.VmWire.flushWriter w
            check "chunk count" ((golden.Length + capacity - 1) / capacity) chunks.Count
            check "chunk boundaries" golden (chunks |> Seq.collect id |> Seq.toArray)
            for i = 0 to chunks.Count - 1 do
                check "chunk size" (min capacity (golden.Length - i * capacity)) chunks.[i].Length
        let longBlock = Array.init 77 (fun i -> byte (i * 3))
        for capacity in [ 1; 3; 8; 9; 32 ] do
            let chunks = ResizeArray<byte[]>()
            let w = Browser.VmWire.createWriter capacity 79
                        (fun buffer count -> chunks.Add(Array.sub buffer 0 count))
            w.Byte 0xa5
            Browser.VmWire.writeBytes w longBlock 0 longBlock.Length
            w.Byte 0x5a
            Browser.VmWire.flushWriter w
            check "bulk across chunks" (Array.concat [| [| 0xa5uy |]; longBlock; [| 0x5auy |] |])
                (chunks |> Seq.collect id |> Seq.toArray)
            check "bulk chunk count" ((79 + capacity - 1) / capacity) chunks.Count
        let bounded = Browser.VmWire.createWriter 3 8 (fun _ _ -> ())
        bounded.Byte 0xa5
        let rejectedString =
            try Browser.VmWire.writeString bounded "AB"; false
            with _ -> true
        check "UTF-16 guard rejects whole field" true rejectedString
        check "UTF-16 guard retains byte count" 1 (Browser.VmWire.written bounded)
        check "UTF-16 guard retains buffered byte" 0xa5uy bounded.Buffer.[0]
        let fixedChunks = ResizeArray<byte[]>()
        let fixedWriter =
            Browser.VmWire.createWriter 3 7 (fun buffer count -> fixedChunks.Add(Array.sub buffer 0 count))
        Browser.VmWire.writeInt fixedWriter 0x12345678
        let before = Browser.VmWire.written fixedWriter
        let rejectedInt =
            try Browser.VmWire.writeInt fixedWriter 42; false
            with _ -> true
        let rejectedFloat =
            try Browser.VmWire.writeFloat fixedWriter 1.0; false
            with _ -> true
        check "fixed-width guards reject with three bytes free" (true, true) (rejectedInt, rejectedFloat)
        check "fixed-width guards retain byte count" before (Browser.VmWire.written fixedWriter)
        Browser.VmWire.flushWriter fixedWriter
        check "fixed-width guards retain bytes" [| 0x78uy; 0x56uy; 0x34uy; 0x12uy |]
            (fixedChunks |> Seq.collect id |> Seq.toArray)
        let block = [| 2uy; 3uy; 4uy; 5uy; 6uy |]
        let bulkChunks = ResizeArray<byte[]>()
        let bulk = Browser.VmWire.createWriter 4 7 (fun buffer count -> bulkChunks.Add(Array.sub buffer 0 count))
        bulk.Byte 1
        Browser.VmWire.writeBytes bulk block 1 4
        bulk.Byte 7
        bulk.Byte 8
        let overflow =
            try bulk.Byte 9; false
            with _ -> true
        check "capacity guard rejects overflow" true overflow
        check "capacity guard retains byte count" 7 (Browser.VmWire.written bulk)
        let oversizedField =
            try Browser.VmWire.writeInt bulk 42; false
            with _ -> true
        check "fixed-width guard rejects whole field" true oversizedField
        let oversizedBlock =
            try Browser.VmWire.writeBytes bulk block 0 block.Length; false
            with _ -> true
        check "bulk guard rejects whole field" true oversizedBlock
        Browser.VmWire.flushWriter bulk
        check "bulk chunk sizes" [ 4; 3 ] (bulkChunks |> Seq.map (fun chunk -> chunk.Length) |> Seq.toList)
        check "bulk bytes" [| 1uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |]
            (bulkChunks |> Seq.collect id |> Seq.toArray)
        let decodedBits = decode golden (fun r ->
            let n = Browser.VmWire.readInt r
            let nan = Browser.VmWire.readFloat r |> System.BitConverter.DoubleToInt64Bits
            let negZero = Browser.VmWire.readFloat r |> System.BitConverter.DoubleToInt64Bits
            let text = Browser.VmWire.readString r
            let bit = Browser.VmWire.readBool r
            n, nan, negZero, text, bit)
        check "golden floats and UTF-16 code units"
            (-2, nanBits, System.Int64.MinValue, goldenText, true) decodedBits
        rejected "huge top-level list" (encode (fun w -> Browser.VmWire.writeInt w System.Int32.MaxValue))
            (fun r -> Browser.VmWire.readDrawOps r (fun _ -> null))
        rejected "huge glyph ID array" (encode (fun w ->
            Browser.VmWire.writeInt w 1; w.Byte 36; Browser.VmWire.writeInt w System.Int32.MaxValue))
            (fun r -> Browser.VmWire.readDrawOps r (fun _ -> null))
        rejected "truncated glyph positions" (encode (fun w ->
            Browser.VmWire.writeInt w 1; w.Byte 36
            Browser.VmWire.writeInt w 1; w.Byte 42; w.Byte 0
            Browser.VmWire.writeInt w System.Int32.MaxValue))
            (fun r -> Browser.VmWire.readDrawOps r (fun _ -> null))
        rejected "huge UTF-16 string" (encode (fun w -> Browser.VmWire.writeInt w System.Int32.MaxValue))
            Browser.VmWire.readString
        rejected "negative glyph ID count" (encode (fun w ->
            Browser.VmWire.writeInt w 1; w.Byte 36; Browser.VmWire.writeInt w -1))
            (fun r -> Browser.VmWire.readDrawOps r (fun _ -> null))
        rejected "negative UTF-16 length" (encode (fun w -> Browser.VmWire.writeInt w -1))
            Browser.VmWire.readString
        rejected "truncated UTF-16 string" (encode (fun w ->
            Browser.VmWire.writeInt w 2; w.Byte 65; w.Byte 0))
            Browser.VmWire.readString
        rejected "excessive nested patterns" (patterns 129)
            (fun r -> Browser.VmWire.readDrawOps r (fun _ -> null))
        let legalBoundary = patterns 128
        let rec patternDepth ops =
            match ops with
            | [ Browser.DrawOp.FillPathWithPattern(_, _, nested, _, _) ] -> 1 + patternDepth nested
            | [ Browser.DrawOp.Save ] -> 0
            | _ -> failwith "Unexpected decoded pattern content"
        check "pattern depth boundary" 128
            (decode legalBoundary (fun r -> Browser.VmWire.readDrawOps r (fun _ -> null)) |> patternDepth)
        let original: Browser.DrawOp.DrawOp list =
            [ Browser.DrawOp.FillPathWithPattern(
                "M0 0 🐢", Browser.DrawOp.EvenOdd,
                [ Browser.DrawOp.DrawGlyphs(
                    [| 42us; 65535us |], [| 1.5, -2.0; 3.0, 4.5 |],
                    7, 12.0, 700, true, "猫😀")
                  Browser.DrawOp.FillPathWithPattern(
                    "M1 1", Browser.DrawOp.NonZero,
                    [ Browser.DrawOp.FillText("世界🌎", 2.0, 3.0) ], 4.0, 5.0) ],
                8.0, 9.0) ]
        let encoded = encode (fun w -> Browser.VmWire.writeDrawOps w (fun _ -> 0) original)
        let decoded = decode encoded (fun r -> Browser.VmWire.readDrawOps r (fun _ -> null))
        check "nested Unicode glyph round trip" original decoded
        printfn "PASS engine-vm wire: golden bytes, chunk boundaries, capacity, bounded lengths and nesting, Unicode glyph round trip"
        true
    with ex ->
        eprintfn "FAIL engine-vm wire: %s" ex.Message
        false

module private NativeServiceChecks =
    open System
    open System.IO
    open System.Net
    open System.Net.Sockets
    open System.Net.WebSockets
    open System.Threading
    open System.Threading.Tasks

    let private check name expected actual =
        if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
    let private deadline = TimeSpan.FromSeconds 10.0
    let private awaitResult (work: Task<'T>) = work.WaitAsync(deadline).GetAwaiter().GetResult()
    let private awaitTask (work: Task) = work.WaitAsync(deadline).GetAwaiter().GetResult()

    let private httpCancellation (fetch: string -> CancellationToken -> unit) () =
        let listener = new TcpListener(IPAddress.Loopback, 0)
        listener.Start()
        let port = (listener.LocalEndpoint :?> IPEndPoint).Port
        use stopServer = new CancellationTokenSource()
        use cancelRequest = new CancellationTokenSource()
        let headersSent = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let server = task {
            use! client = listener.AcceptTcpClientAsync(stopServer.Token)
            use stream = client.GetStream()
            use reader = new StreamReader(stream, Text.Encoding.UTF8, false, 1024, true)
            let mutable reading = true
            while reading do
                let! line = reader.ReadLineAsync(stopServer.Token)
                if isNull line then failwith "Unexpected HTTP request EOF"
                reading <- line <> ""
            let bytes = Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\nx")
            do! stream.WriteAsync(bytes.AsMemory(), stopServer.Token)
            do! stream.FlushAsync(stopServer.Token)
            headersSent.SetResult()
            try do! Task.Delay(Timeout.Infinite, stopServer.Token)
            with :? OperationCanceledException -> ()
        }
        try
            let url = sprintf "http://127.0.0.1:%d/cancel" port
            let pending = Task.Run(fun () -> fetch url cancelRequest.Token)
            awaitResult headersSent.Task
            cancelRequest.Cancel()
            let canceled =
                try awaitTask pending; false
                with :? OperationCanceledException -> true
            check "active HTTP body read canceled" true canceled
        finally
            cancelRequest.Cancel()
            stopServer.Cancel()
            listener.Stop()
            try awaitTask server with :? OperationCanceledException -> ()

    let private mediaOwnership () =
        use first = new App.DocumentMediaServices.Session()
        use second = new App.DocumentMediaServices.Session()
        let a, b = first.Create(), second.Create()
        let decoderA, decoderB = first.Attach(a, 1), second.Attach(b, 1)
        check "decoder IDs are process-unique" false (decoderA = decoderB)
        let before =
            Platform.VideoDecode.getSessionState decoderB
            |> Option.defaultWith (fun () -> failwith "Media decoder was not opened")
        first.ReleaseDecoder decoderB
        check "foreign decoder release rejected" (Some before) (Platform.VideoDecode.getSessionState decoderB)
        (first :> IDisposable).Dispose()
        check "owned decoder removed" None (Platform.VideoDecode.getSessionState decoderA)
        check "other decoder survives" (Some before) (Platform.VideoDecode.getSessionState decoderB)

    let private rtcOwnership () =
        let first, second = Platform.WebRtcManager.Session(), Platform.WebRtcManager.Session()
        let identity offer =
            let parsed = Platform.WebRtcManager.Sdp.parseAnswer offer
            parsed.IceUfrag, parsed.IcePwd, parsed.Fingerprint
        try
            let a, b = first.CreatePeerConnection([]), second.CreatePeerConnection([])
            let before = second.CreateOffer b |> identity
            while second.TakeEvent().IsSome do ()
            first.ClosePeerConnection a
            check "originating session receives close" true first.HasPendingEvents
            check "other session receives no close" false second.HasPendingEvents
            for _ in 1 .. 64 do
                first.CreatePeerConnection([]) |> first.ClosePeerConnection
            match first.TakeEvent() with
            | Some (_, Platform.WebRtcManager.RtcError _) -> ()
            | event -> failwithf "Expected terminal RTC overflow, got %A" event
            check "overflow replaces partial event stream" None (first.TakeEvent())
            let closed =
                try first.CreatePeerConnection([]) |> ignore; false
                with :? InvalidOperationException -> true
            check "overflowed RTC owner rejects new peers" true closed
            first.Dispose()
            check "other peer identity survives" before (second.CreateOffer b |> identity)
            let liveState = second.GetConnectionState b
            check "other peer remains live" true (liveState = "new" || liveState = "connecting")
        finally
            first.Dispose()
            second.Dispose()

    let private rtcLoopbackDataChannel () =
        use ready = new AutoResetEvent(false)
        let session = new Platform.WebRtcManager.Session(onReady = fun () -> ready.Set() |> ignore)
        try
            let parse (json: string) = System.Text.Json.JsonDocument.Parse(json)
            let p1 = (parse (session.HandleRpc(0, "createPeerConnection", "{}"))).RootElement.GetProperty("pcId").GetInt32()
            let p2 = (parse (session.HandleRpc(0, "createPeerConnection", "{}"))).RootElement.GetProperty("pcId").GetInt32()
            let dcRes = parse (session.HandleRpc(p1, "createDataChannel", """{"label":"svc-test","ordered":true}"""))
            let dc1Id = dcRes.RootElement.GetProperty("dcId").GetInt32()
            let offerDoc = parse (session.HandleRpc(p1, "createOffer", "{}"))
            let offerSdp = offerDoc.RootElement.GetProperty("sdp").GetString()
            let offerPayload = System.Text.Json.JsonSerializer.Serialize({| ``type`` = "offer"; sdp = offerSdp |})
            ignore (session.HandleRpc(p1, "setLocalDescription", offerPayload))
            ignore (session.HandleRpc(p2, "setRemoteDescription", offerPayload))
            let ansDoc = parse (session.HandleRpc(p2, "createAnswer", "{}"))
            let ansSdp = ansDoc.RootElement.GetProperty("sdp").GetString()
            let ansPayload = System.Text.Json.JsonSerializer.Serialize({| ``type`` = "answer"; sdp = ansSdp |})
            ignore (session.HandleRpc(p2, "setLocalDescription", ansPayload))
            ignore (session.HandleRpc(p1, "setRemoteDescription", ansPayload))

            let mutable dc1Open = false
            let mutable dc2Id = -1
            let mutable gotText = false
            let mutable gotBin = false
            let mutable sent = false
            let sw = Diagnostics.Stopwatch.StartNew()
            while (not gotText || not gotBin) && sw.Elapsed < deadline do
                let mutable had = false
                match session.TakeEvent() with
                | Some (pcId, kind) ->
                    had <- true
                    match Platform.WebRtcManager.serializeEventToJson pcId kind with
                    | Some json ->
                        use ev = System.Text.Json.JsonDocument.Parse(json)
                        let root = ev.RootElement
                        match root.GetProperty("kind").GetString() with
                        | "icecandidate" ->
                            let cand = root.GetProperty("candidate").GetString()
                            if not (String.IsNullOrEmpty cand) then
                                let mid = root.GetProperty("sdpMid").GetString()
                                let target = if pcId = p1 then p2 else p1
                                let arg = System.Text.Json.JsonSerializer.Serialize({| candidate = cand; sdpMid = mid |})
                                ignore (session.HandleRpc(target, "addIceCandidate", arg))
                        | "datachannel" ->
                            let did = root.GetProperty("dcId").GetInt32()
                            if pcId = p1 then dc1Open <- true
                            elif pcId = p2 then dc2Id <- did
                        | "dcmessage" ->
                            let isBin = root.GetProperty("isBinary").GetBoolean()
                            let data = root.GetProperty("data").GetString()
                            if not isBin && pcId = p2 && data = "hello-svc" then gotText <- true
                            elif isBin && pcId = p1 && data = Convert.ToBase64String([| 10uy; 20uy; 30uy |]) then gotBin <- true
                        | _ -> ()
                    | None -> ()
                | None -> ()
                if not sent && dc1Open && dc2Id >= 0 then
                    sent <- true
                    let m1 = System.Text.Json.JsonSerializer.Serialize({| dcId = dc1Id; data = "hello-svc"; isBinary = false |})
                    let m2 = System.Text.Json.JsonSerializer.Serialize({| dcId = dc2Id; data = Convert.ToBase64String([| 10uy; 20uy; 30uy |]); isBinary = true |})
                    ignore (session.HandleRpc(p1, "sendDataChannel", m1))
                    ignore (session.HandleRpc(p2, "sendDataChannel", m2))
                if not had then
                    ready.WaitOne(20) |> ignore
            check "service loopback text" true gotText
            check "service loopback binary" true gotBin
            let statsDoc = parse (session.HandleRpc(p1, "getStats", "{}"))
            check "service loopback stats ok" true (statsDoc.RootElement.GetProperty("ok").GetBoolean())
        finally
            session.Dispose()

    let private socketOwnership () =
        let reserve = new TcpListener(IPAddress.Loopback, 0)
        reserve.Start()
        let port = (reserve.LocalEndpoint :?> IPEndPoint).Port
        reserve.Stop()
        use listener = new HttpListener()
        listener.Prefixes.Add(sprintf "http://127.0.0.1:%d/" port)
        listener.Start()
        let url = sprintf "ws://127.0.0.1:%d/" port
        use ready = new AutoResetEvent(false)
        let notify () = ready.Set() |> ignore
        use first = new App.DocumentSocketServices.Session(onReady = notify)
        use second = new App.DocumentSocketServices.Session(onReady = notify)
        let next (owner: App.DocumentSocketServices.Session) =
            let elapsed = Diagnostics.Stopwatch.StartNew()
            let mutable value = owner.TakeEvent()
            while value.IsNone && elapsed.Elapsed < deadline do
                ready.WaitOne(deadline - elapsed.Elapsed |> max TimeSpan.Zero) |> ignore
                value <- owner.TakeEvent()
            value |> Option.defaultWith (fun () -> failwith "WebSocket event deadline")
        let accept () = task {
            let! request = listener.GetContextAsync()
            let! upgraded = request.AcceptWebSocketAsync(null)
            return upgraded.WebSocket
        }
        let send (socket: WebSocket) (bytes: byte[]) kind last =
            socket.SendAsync(ArraySegment<byte>(bytes), kind, last, CancellationToken.None) |> awaitTask
        let receive (socket: WebSocket) =
            let bytes = Array.zeroCreate<byte> 64
            let result = socket.ReceiveAsync(ArraySegment<byte>(bytes), CancellationToken.None) |> awaitResult
            result, bytes.[0 .. result.Count - 1]
        let acceptingA = accept()
        check "socket A accepted" true (first.Connect(1, url, []))
        use peerA = awaitResult acceptingA
        check "socket A opened" (1, App.DocumentSocketServices.Open "") (next first)
        let acceptingB = accept()
        check "socket B accepted" true (second.Connect(1, url, []))
        use peerB = awaitResult acceptingB
        check "socket B opened" (1, App.DocumentSocketServices.Open "") (next second)
        send peerA [| 0uy; 255uy |] WebSocketMessageType.Binary false
        send peerA [| 42uy |] WebSocketMessageType.Binary true
        check "fragmented binary message" (1, App.DocumentSocketServices.Message(2, [| 0uy; 255uy; 42uy |])) (next first)
        check "socket events isolated" None (second.TryPeekEvent())
        check "owned send accepted" true (first.Send(1, 2, [| 7uy; 8uy; 9uy |]))
        let received, bytes = receive peerA
        check "sent opcode" WebSocketMessageType.Binary received.MessageType
        check "sent bytes" [| 7uy; 8uy; 9uy |] bytes
        (first :> IDisposable).Dispose()
        send peerB (Text.Encoding.UTF8.GetBytes "alive") WebSocketMessageType.Text true
        check "other socket survives disposal"
            (1, App.DocumentSocketServices.Message(1, Text.Encoding.UTF8.GetBytes "alive")) (next second)
        check "close accepted" true (second.Close(1, 1000))
        let closing, _ = receive peerB
        check "close sent" WebSocketMessageType.Close closing.MessageType
        peerB.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None) |> awaitTask
        check "close completed" (1, App.DocumentSocketServices.Close(1000, "")) (next second)

    let run () =
        [ "HTTP cancellation", httpCancellation (fun url token ->
              let request: Browser.HttpFetch.HttpRequest = { Url = url; Method = "GET"; Headers = []; Body = None }
              Browser.HttpFetch.fetchByteSegmentsWithRequest None request token |> ignore)
          "resource cancellation", httpCancellation (fun url token ->
              Browser.HttpFetch.fetchByteSegmentsWithEffectiveUrl url token |> ignore)
          "media ownership", mediaOwnership
          "RTC ownership", rtcOwnership
          "RTC loopback DataChannel", rtcLoopbackDataChannel
          "WebSocket ownership", socketOwnership ]
        |> List.map (fun (name, test) ->
            try
                test()
                printfn "PASS engine native services: %s" name
                true
            with ex ->
                eprintfn "FAIL engine native services: %s: %O" name ex
                false)
        |> List.forall id

let runNativeServiceTests () = NativeServiceChecks.run()

module private ColdWasmCheck =
    module A = WasmEngine.Ast

    let run () =
        // 65 functions (once past the page admission limit, now an ordinary
        // page module). The export calls another defined function which calls
        // the JS import: both adapter relocations execute.
        let bytes =
            { A.emptyModule with
                Types = [{ Params = []; Results = [A.I32] }]
                Imports = [{ Module = "e"; Name = "h"; Desc = A.ImportFunc 0 }]
                Functions = List.replicate 65 0
                Code = List.init 65 (fun i ->
                    { TypeIdx = 0; Locals = []; Body = [if i = 0 then A.Call 0 elif i = 64 then A.Call 1 else A.I32Const i] })
                Exports = [{ Name = "f"; Desc = A.ExportFunc 65 }] }
            |> WasmEngine.Gen.generate
        let source = IO.Path.GetTempFileName()
        try
            IO.File.WriteAllBytes(source, bytes)
            use image = App.EngineProcessSupervisor.ColdWasm.prepare source
            let path, _ = image.Descriptor
            try
                use _bad = WasmEngine.Compile.installSupervisedColdModule path (String('0',64))
                failwith "Cold Wasm accepted a mismatched artifact digest"
            with :? InvalidOperationException as ex when ex.Message = "Cold Wasm artifact digest mismatch" -> ()
            let page = """<!doctype html><title>pending</title><script>
            var bytes=new Uint8Array([SOURCE]);
            function run(){try{
              var m=new WebAssembly.Module(bytes);
              return new WebAssembly.Instance(m,{e:{h:function(){return 42}}}).exports.f();
            } catch(e){return e instanceof WebAssembly.CompileError?'rejected':String(e)}}
            var first=run(), second=run(); bytes[bytes.length-2]=0;
            document.title=[first,second,run()].join(':');
            </script>""".Replace("SOURCE", String.Join<byte>(",", bytes))
            // The third run's byte change (call 1 -> call 0) still validates: a
            // mismatched source falls back to an ordinary compile, as a page's does.
            for supervised, expected in [false, "42:42:42"; true, "42:42:42"] do
                use session =
                    App.EngineDocumentSession.Session.StartAsync("https://example.invalid/checked", page, 320., 200., 1.,
                        longWasmTest = supervised, ?coldWasm = (if supervised then Some image.Descriptor else None))
                        .GetAwaiter().GetResult()
                let frame = session.FrameAsync(320., 200., 1., 0., 0.).GetAwaiter().GetResult()
                if frame.Title <> expected then failwithf "Cold Wasm expected %s, got %s (%A)" expected frame.Title session.ConsoleDiagnostics
            printfn "PASS supervised cold Wasm: real import, repeated matches, ordinary and mismatched source/image rejection"
        finally IO.File.Delete(source)

/// Same page and binaries, differing only in the embedding's Open request.
let runWasmWorkerBudgetTests () =
    let html = """<!doctype html><title>pending</title><script>
    var header=[0,97,115,109,1,0,0,0,1,6,1,96,1,127,1,127];
    function unary(body) {
        var bytes=header.concat([3,2,1,0,7,5,1,1,102,0,0,10,body.length+2,1,body.length],body);
        return new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array(bytes))).exports.f;
    }
    var count=unary([0,3,127,32,0,65,1,107,34,0,13,0,65,42,11,11]);
    // f(x) = h(x) + x, with the import entering a different Wasm instance.
    var imported=new WebAssembly.Module(new Uint8Array(header.concat(
        [2,7,1,1,101,1,104,0,0,3,2,1,0,7,5,1,1,102,0,1,10,11,1,9,0,32,0,16,0,32,0,106,11])));
    var relay=new WebAssembly.Instance(imported,{e:{h:function(x){return count(x);}}}).exports.f;
    var hang=new WebAssembly.Instance(imported,{e:{h:function(){while(true){}}}}).exports.f;
    // A branching call tree: 2^24-1 entries at depth 24 fit long fuel and
    // depth, but the extra 90 body instructions per entry exhaust work.
    var body=[0]; for(var j=0;j<90;j++)body.push(1);
    var tree=unary(body.concat([32,0,4,127,32,0,65,1,107,16,0,32,0,65,1,107,16,0,106,5,65,1,11,11]));
    function result(fn,n) {
        try {return fn(n);}
        catch(e) {
            if (e instanceof WebAssembly.RuntimeError && e.message==='WebAssembly execution budget exhausted')return 'budget';
            if (e instanceof RangeError && e.message==='Maximum call stack size exceeded')return 'depth';
            return 'unexpected '+e;
        }
    }
    document.title='ready';
    </script>"""
    let await (work: Threading.Tasks.Task<'T>) =
        work.WaitAsync(TimeSpan.FromSeconds 40.0).GetAwaiter().GetResult()
    let wait (work: Threading.Tasks.Task) =
        work.WaitAsync(TimeSpan.FromSeconds 40.0).GetAwaiter().GetResult()
    let start longWasmTest =
        App.EngineDocumentSession.Session.StartAsync("https://example.invalid/budget", html, 320.0, 200.0, 1.0, longWasmTest = longWasmTest)
        |> await
    let checkTitle (worker: App.EngineDocumentSession.Session) expected =
        let frame = worker.FrameAsync(320.0, 200.0, 1.0, 0.0, 0.0) |> await
        if frame.Title <> expected then failwithf "Expected %s, got %s (%A)" expected frame.Title worker.ConsoleDiagnostics
    let exercise (worker: App.EngineDocumentSession.Session) script expected =
        worker.NavigateJavascriptAsync("javascript:document.title=" + script + ";void 0") |> wait
        checkTitle worker expected
    try
        ColdWasmCheck.run ()
        // Neither a managed browse nor a direct worker invocation may select
        // the test policy via argv. Reject both before opening a URL/pipe.
        for args in [ ["--vm-long-wasm-test"; "--browse"; "--control"; "about:blank"]
                      ["--engine-document-worker"; "no-parent"; Guid.NewGuid().ToString(); "--vm-long-wasm-test"] ] do
            let info = Diagnostics.ProcessStartInfo("dotnet", UseShellExecute = false)
            info.ArgumentList.Add(Reflection.Assembly.GetExecutingAssembly().Location)
            for arg in args do info.ArgumentList.Add(arg)
            use probe = Diagnostics.Process.Start(info)
            if not (probe.WaitForExit(5000)) then
                probe.Kill(true)
                failwithf "Unsupervised launch did not refuse %A" args
            if probe.ExitCode <> 2 then failwithf "Unsupervised launch returned %d for %A" probe.ExitCode args
        use ordinary = start false
        use controlled = start true
        checkTitle ordinary "ready"
        checkTitle controlled "ready"
        // A page entry has no execution budget; the supervised one keeps it.
        exercise ordinary "[result(count,99999),result(count,100000),result(count,2)].join(',')" "42,42,42"
        exercise controlled "[result(count,37500000),result(relay,37500000),result(count,1)].join(',')" "42,budget,budget"
        exercise controlled "[result(tree,16),result(tree,32),result(tree,23)].join(',')" "65536,depth,budget"
        exercise controlled "String(result(count,100001))" "42"
        // An import that never returns cannot reach any Wasm fuel check.
        let hung = controlled.NavigateJavascriptAsync("javascript:hang(1)")
        exercise ordinary "String(result(count,10000001))" "42"
        try wait hung; failwith "Non-returning import escaped its operation deadline"
        with :? OperationCanceledException -> ()
        match await controlled.Completion with
        | Ok () -> failwith "Expected deadline to terminate document process"
        | Error _ -> ()
        exercise ordinary "String(result(count,1))" "42"
        exercise ordinary
            "String(new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array([0,97,115,109,1,0,0,0,5,4,1,0,128,8,7,5,1,1,109,2,0]))).exports.m.buffer.byteLength)"
            "67108864"
        printfn "PASS Wasm worker budgets: ordinary (unbounded), supervised fuel/work/depth, reentry, fresh operation, watchdog isolation"
        true
    with ex ->
        eprintfn "FAIL Wasm worker budgets: %O" ex
        false

let runWorkerTests () =
    let check name expected actual =
        if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
    let awaitResult (work: System.Threading.Tasks.Task<'T>) =
        work.WaitAsync(System.TimeSpan.FromSeconds 40.0).GetAwaiter().GetResult()
    let awaitTask (work: System.Threading.Tasks.Task) =
        work.WaitAsync(System.TimeSpan.FromSeconds 40.0).GetAwaiter().GetResult()
    let source = """<!doctype html><html><head><title>initial</title></head>
        <body style="margin:0"><a id="link" href="/next"
        style="display:block;width:200px;height:40px;background:#112233">link</a>
        <script>
        document.getElementById('link').addEventListener('mousedown',function(){this.textContent='pressed';});
        document.getElementById('link').addEventListener('mouseup',function(){this.textContent='released';});
        document.getElementById('link').addEventListener('click',function(e){
            e.preventDefault();document.title='clicked';this.style.backgroundColor='#cc3300';
            setTimeout(function(){document.title='timer';},100);
        });
        fetch('/data').then(function(r){return r.text();}).then(function(t){document.title=t;});
        </script></body></html>"""
    let clock = App.EngineVmInputs.ReplayInputs(0L, [])
    let frame (session: App.EngineDocumentSession.Session) =
        session.FrameAsync(400.0, 300.0, 1.0, 0.0, 0.0) |> awaitResult
    let start html =
        App.EngineDocumentSession.Session.StartAsync("https://example.invalid/worker", html, 400.0, 300.0, 1.0)
        |> awaitResult
    let deferredBurst () =
        let labels = "abcdefghijklmnop"
        let scripts = labels |> Seq.map (fun c ->
            sprintf "<script type=module>queueMicrotask(function(){document.title+='%c';});</script>" c)
        use session = start ("<!doctype html><title>order:</title>" + String.concat "" scripts)
        let partial = (frame session).Title
        let expected = "order:" + labels
        check "a ready script burst yields a usable prefix" true
            (partial <> "order:" && partial <> expected && expected.StartsWith(partial, System.StringComparison.Ordinal))
        let mutable turns = 0
        while session.HasPendingWork && turns < labels.Length do
            session.PumpAsync() |> awaitTask
            turns <- turns + 1
        check "continuation without timers or network finishes in script and microtask order" expected (frame session).Title
        check "script continuation does not busy-poll after completion" false session.HasPendingWork
    let pumpBurst () =
        let labels = "abcdefghijklmnop"
        let scripts = labels |> Seq.map (fun c ->
            sprintf "<script type=module>queueMicrotask(function(){document.title+='%c';});</script>" c)
        use session = start ("<!doctype html><title>burst:</title>" + String.concat "" scripts)
        let partial = (frame session).Title
        let expected = "burst:" + labels
        check "pumpBurst initial frame is partial" true
            (partial <> "burst:" && partial <> expected && expected.StartsWith(partial, System.StringComparison.Ordinal))
        session.PumpBurstAsync(64, 500) |> awaitTask
        check "pumpBurst drains continuation burst in one IPC call" expected (frame session).Title
        check "pumpBurst leaves no pending work after completion" false session.HasPendingWork
        let cmdScripts =
            [ for i in 1 .. 16 do
                if i = 10 then yield "<script type=module>window.scrollTo(0, 25);</script>"
                else yield sprintf "<script type=module>document.title+='%d';</script>" i ]
            |> String.concat ""
        use cmdSession = start ("<!doctype html><title>cmd:</title><body style=\"height:2000px\">" + cmdScripts + "</body>")
        cmdSession.PumpBurstAsync(64, 500) |> awaitTask
        let cmds = cmdSession.TakeWindowCommands()
        check "pumpBurst stops and surfaces window commands" true
            (cmds |> List.exists (function App.BrowserDomBridge.VmScroll (_, _, y) -> abs (y - 25.0) < 0.1 | _ -> false))
    let stylesheetSiblings () =
        use listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
        listener.Start()
        let port = (listener.LocalEndpoint :?> System.Net.IPEndPoint).Port
        use stop = new System.Threading.CancellationTokenSource()
        let signal () = System.Threading.Tasks.TaskCompletionSource<unit>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously)
        let arrivedA, arrivedB, releaseA, releaseB, sentB = signal(), signal(), signal(), signal(), signal()
        let serve (client: System.Net.Sockets.TcpClient) = task {
            use client = client
            use stream = client.GetStream()
            use reader = new System.IO.StreamReader(stream, System.Text.Encoding.ASCII, false, 1024, true)
            let! request = reader.ReadLineAsync(stop.Token)
            let mutable line = "header"
            while line <> "" do
                let! next = reader.ReadLineAsync(stop.Token)
                if isNull next then failwithf "Stylesheet request EOF: %A" request
                line <- next
            let arrived, release, css, sent =
                match request with
                | "GET /a.css HTTP/1.1" ->
                    arrivedA, releaseA, "#a { width: 31px; height: 10px; background: #112233 } #winner { width: 41px; height: 10px; background: #445566 }", None
                | "GET /b.css HTTP/1.1" ->
                    arrivedB, releaseB, "#b { width: 32px; height: 10px; background: #778899 } #winner { width: 42px; height: 10px; background: #aabbcc }", Some sentB
                | _ -> failwithf "Unexpected stylesheet request: %A" request
            if not (arrived.TrySetResult(())) then failwithf "Duplicate stylesheet request: %s" request
            let body = System.Text.Encoding.UTF8.GetBytes css
            let headers = System.Text.Encoding.ASCII.GetBytes(
                sprintf "HTTP/1.1 200 OK\r\nContent-Type: text/css\r\nContent-Length: %d\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n" body.Length)
            do! stream.WriteAsync(headers.AsMemory(), stop.Token)
            do! stream.FlushAsync(stop.Token)
            do! release.Task.WaitAsync(stop.Token)
            do! stream.WriteAsync(body.AsMemory(), stop.Token)
            do! stream.FlushAsync(stop.Token)
            sent |> Option.iter (fun s -> s.TrySetResult(()) |> ignore)
        }
        let server = task {
            let! a = listener.AcceptTcpClientAsync(stop.Token)
            let first = serve a
            let! b = listener.AcceptTcpClientAsync(stop.Token)
            let second = serve b
            do! System.Threading.Tasks.Task.WhenAll([| first :> System.Threading.Tasks.Task; second :> System.Threading.Tasks.Task |])
        }
        let html = """<!doctype html><html><head><title>before</title><link rel="stylesheet" href="/a.css"><link rel="stylesheet" href="/a.css"><link rel="stylesheet" href="/b.css"></head>
            <body><div id="a"></div><div id="b"></div><div id="winner"></div><script>
            document.title = document.getElementById('a').getBoundingClientRect().width + '|' +
                document.getElementById('b').getBoundingClientRect().width + '|' +
                document.getElementById('winner').getBoundingClientRect().width;
            </script></body></html>"""
        let opening = App.EngineDocumentSession.Session.StartAsync(
                          sprintf "http://127.0.0.1:%d/page" port, html, 400.0, 300.0, 1.0)
        let mutable owned = false
        let waitFor name (work: System.Threading.Tasks.Task) =
            try awaitTask work
            with ex ->
                failwithf "%s: %s (A arrived=%b, B arrived=%b, B sent=%b, server=%A, opening=%A)"
                    name ex.Message arrivedA.Task.IsCompleted arrivedB.Task.IsCompleted sentB.Task.IsCompleted server.Status opening.Status
        try
            waitFor "stylesheet A request deadline" arrivedA.Task
            waitFor "stylesheet B request deadline while both bodies held" arrivedB.Task
            releaseB.TrySetResult(()) |> ignore
            waitFor "stylesheet B body deadline" sentB.Task
            releaseA.TrySetResult(()) |> ignore
            use session = awaitResult opening
            owned <- true
            let initial = frame session
            check "blocking script sees both stylesheets and later cascade winner" "31|32|42" initial.Title
            let hasColor r g b =
                initial.Ops |> List.exists (function
                    | Browser.DrawOp.SetFillColor c -> c.R = r && c.G = g && c.B = b
                    | _ -> false)
            check "first frame contains stylesheet A marker" true (hasColor 17uy 34uy 51uy)
            check "first frame contains stylesheet B marker" true (hasColor 119uy 136uy 153uy)
            check "first frame contains later cascade winner" true (hasColor 170uy 187uy 204uy)
            waitFor "stylesheet server completion" server
            session.CloseAsync() |> awaitTask
        finally
            stop.Cancel()
            listener.Stop()
            if not owned then
                opening.ContinueWith(fun (work: System.Threading.Tasks.Task<App.EngineDocumentSession.Session>) ->
                    if work.Status = System.Threading.Tasks.TaskStatus.RanToCompletion then
                        (work.Result :> System.IDisposable).Dispose()) |> ignore
            try awaitTask server with _ -> ()
    try
        stylesheetSiblings ()
        deferredBurst ()
        pumpBurst ()
        use first =
            App.EngineDocumentSession.Session.StartAsync(
                "https://example.invalid/worker", source, 400.0, 300.0, 1.0, inputs = clock)
            |> awaitResult
        check "worker is outside parent" false (first.ProcessId = System.Environment.ProcessId)
        check "initial worker title" "initial" (frame first).Title
        let pending = clock.PendingResources
        check "fetch registered before open completion" 1 pending.Length
        let response: App.EngineVmInputs.ResourceResponse =
            { Status = 200; Bytes = System.Text.Encoding.UTF8.GetBytes "fetched"
              ContentType = Some "text/plain"; EffectiveUrl = "https://example.invalid/data" }
        check "fetch completion accepted" true (clock.TryComplete(pending.[0].Id, Ok response))
        first.PumpAsync() |> awaitTask
        check "parent fetch reaches child promise and DOM" "fetched" (frame first).Title
        first.InputAsync(Browser.VmWire.PointerDown(12.0, 8.0)) |> awaitResult |> ignore
        check "press does not dispatch click" "fetched" (frame first).Title
        let click = first.InputAsync(Browser.VmWire.PointerUp(12.0, 8.0)) |> awaitResult
        check "child preventDefault suppresses navigation" None click.Navigate
        let clicked = frame first
        check "click survives text replacement in press and release handlers" "clicked" clicked.Title
        check "child style mutation reaches parent display" true
            (clicked.Ops |> List.exists (function
                | Browser.DrawOp.SetFillColor c -> c.R = 204uy && c.G = 51uy && c.B = 0uy
                | _ -> false))
        first.AdvanceClockAsync(99L) |> awaitTask
        first.PumpAsync() |> awaitTask
        check "timer does not fire early" "clicked" (frame first).Title
        first.AdvanceClockAsync(100L) |> awaitTask
        first.PumpAsync() |> awaitTask
        check "timer fires in child" "timer" (frame first).Title
        first.TakeDiagnostics() |> ignore
        first.NavigateJavascriptAsync("javascript:for(var i=0;i<160;i++){console.log('drain-row-'+i)}") |> awaitTask
        let batch, _ = first.TakeDiagnostics()
        check "diagnostic history is bounded" 128 batch.Length
        check "diagnostic history keeps newest output" true (batch |> List.last |> fun line -> line.Contains("drain-row-159"))
        check "diagnostics drain once" ([], []) (first.TakeDiagnostics())
        first.NavigateJavascriptAsync("javascript:console.log('after-rollover')") |> awaitTask
        let next, _ = first.TakeDiagnostics()
        check "history rollover does not replay old console entries" 1 next.Length
        check "new output survives rollover" true (next.Head.Contains("after-rollover"))
        use second = start "<html><head><title>second</title></head><body>Second worker</body></html>"
        check "documents have separate processes" false (first.ProcessId = second.ProcessId)
        check "second document title" "second" (frame second).Title
        use crashed = System.Diagnostics.Process.GetProcessById(second.ProcessId)
        crashed.Kill(true)
        match awaitResult second.Completion with
        | Error _ -> ()
        | Ok () -> failwith "Unexpected success after worker crash"
        check "other worker survives crash" "timer" (frame first).Title
        use replacement = start "<html><head><title>recovered</title></head><body>Replacement worker</body></html>"
        check "new document opens after worker crash" "recovered" (frame replacement).Title
        let hung = replacement.NavigateJavascriptAsync("javascript:while(true){}")
        let rejected =
            try awaitTask hung; false
            with :? System.OperationCanceledException -> true
        check "nonterminating script is terminated by supervisor" true rejected
        match awaitResult replacement.Completion with
        | Error _ -> ()
        | Ok () -> failwith "Unexpected success after worker deadline"
        check "other worker survives nonterminating script" "timer" (frame first).Title
        first.CloseAsync() |> awaitTask
        check "graceful close completes" (Ok ()) (awaitResult first.Completion)
        printfn "PASS document worker: fetch, input, display, timers, crash isolation, deadline, recovery and close"
        true
    with ex ->
        eprintfn "FAIL document worker: %O" ex
        false

let runVideoPlaybackTest () =
    // A 16x16, 2 fps VP9 WebM: two red frames followed by two blue frames.
    let clip =
        "GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwH/////////EU2bdKtNu4tTq4QVSalmU6yBoU27i1OrhBZUrmtTrIHLTbuMU6uEElTDZ1OsggEY7AEAAAAAAABoAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmpSrXsYMPQkBNgIxMYXZmNjIuMy4xMDBXQYxMYXZmNjIuMy4xMDAWVK5ryK4BAAAAAAAAP9eBAXPFiEyVL5mXCxHAnIEAIrWcg3VuZIiBAIaFVl9WUDmDgQEj44OEHc1lAOCQsIEQuoEQmoECVbCEVbmBARJUw2fbc3OfY8CAZ8iZRaOHRU5DT0RFUkSHjExhdmY2Mi4zLjEwMHNztmPAi2PFiEyVL5mXCxHAZ8ilRaOHRU5DT0RFUkSHmExhdmM2Mi4xMS4xMDAgbGlidnB4LXZwOR9DtnVAiueBAKOrgQAAgIJJg0IAAPAA9gA4JBwYSgAAMGAAABC///cdr////1/f////8irAAKOrgQH0gIJJg0IAAPAA9gA4JBwYSgAAMGAAABC///cdr////1/f////8irAAKOrgQPogIJJg0IAAPAA9gA4JBwYSgAAMGAAABC///wQsf////8irP///n/AAB9DtnWx54IF3KOrgQAAgIJJg0IAAPAA9gA4JBwYSgAAMGAAABC///wQsf////8irP///n/AAA=="
    // Red pixels with three alpha bands (0, 128, 255) in WebM BlockAdditional.
    let alphaClip =
        "GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwEAAAAAAAIxEU2bdLpNu4tTq4QVSalmU6yBoU27i1OrhBZUrmtTrIHWTbuMU6uEElTDZ1OsggEnTbuMU6uEHFO7a1OsggIb7AEAAAAAAABZAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmsCrXsYMPQkBNgIxMYXZmNjIuMy4xMDBXQYxMYXZmNjIuMy4xMDBEiYhAf0AAAAAAABZUrmvMrgEAAAAAAABD14EBc8WI5Q3Di1/kqAOcgQAitZyDdW5kiIEAhoVWX1ZQOYOBASPjg4QdzWUA4JSwgRC6gRCagQJTwIEBVbCEVbmBARJUw2dAf3Nzn2PAgGfImUWjh0VOQ09ERVJEh4xMYXZmNjIuMy4xMDBzc9pjwItjxYjlDcOLX+SoA2fIpUWjh0VOQ09ERVJEh5hMYXZjNjIuMTEuMTAwIGxpYnZweC12cDlnyKFFo4hEVVJBVElPTkSHkzAwOjAwOjAwLjUwMDAwMDAwMAAfQ7Z16ueBAKDlobGBAAAAgkmDQgAA8AD2ADgkHBgAAAAgAABXR///+blQN////+sFoP////2cJgd3zxxAdaGvpq3ugQGlqIJJg0IAAPAA9gA4JBwYAAAAIAAAWXV///+6fnfsYAoF////dK9AAAAcU7trkbuPs4EAt4r3gQHxggGs8IED"
    let html =
        ("""<!doctype html><title>waiting</title><style>
        body { margin: 0; min-height: 80px; background: white; } section { display: flex; width: 64px; }
        video { display: block; width: 100%; background: #112233; }
        </style><section><video id=v muted autoplay loop playsinline>
        <source id=s type='video/webm; codecs="vp9"' src="data:video/webm;base64,CLIP"></video></section>
        <script>var v = document.getElementById('v');
        v.addEventListener('playing', function () {
            document.title = v.videoWidth + 'x' + v.videoHeight + ':' + v.offsetWidth + 'x' + v.offsetHeight;
        });</script>""").Replace("CLIP", clip)
    let timeout = TimeSpan.FromSeconds 15.0
    let awaitResult (operation: Threading.Tasks.Task<'T>) =
        operation.WaitAsync(timeout).GetAwaiter().GetResult()
    let awaitTask (operation: Threading.Tasks.Task) =
        operation.WaitAsync(timeout).GetAwaiter().GetResult()
    let run (gl: Rbt.Renderer.GlBackend.PersistentGlBackend option) =
        use document =
            App.EngineDocumentSession.Session.StartAsync("https://example.invalid/video", html, 80.0, 80.0, 1.0)
            |> awaitResult
        let window = App.Sim.SimWindow.SimWindow(80, 80)
        let checkPixels (frame: App.EngineVm.Frame) samples =
            let commands = Browser.RenderService.translateAt frame.ScrollX frame.ScrollY frame.Ops
            let raster = window.RenderSingle(fun _ _ -> commands)
            let ready = samples |> List.forall (fun (x, y, color, tolerance) ->
                ImageCompare.pixelMatches raster x y color tolerance)
            // Poll only the CPU oracle. GLES must match this exact frame, not a later
            // frame whose swapped color or stale texture happens to match the target.
            match gl with
            | Some renderer when ready ->
                let backend = renderer.Backend
                backend.Init 80 80
                backend.Submit commands
                backend.Finish() |> ignore
                let pixels = renderer.Readback()
                for x, y, color, tolerance in samples do
                    if not (ImageCompare.pixelMatches pixels x y color tolerance) then
                        failwithf "GLES video at (%d,%d): expected %A, got %08x (Raster %08x)"
                            x y color pixels.Px.Span.[y * pixels.W + x] raster.Px.Span.[y * raster.W + x]
            | _ -> ()
            ready
        let pump () =
            document.PumpFrameAsync(80.0, 80.0, 1.0, 0.0, 0.0) |> awaitResult
        let waitForColor color =
            let white = Rbt.Renderer.Types.Color.rgb 255uy 255uy 255uy
            let samples =
                [ 32, 32, color, 25; 0, 0, color, 25; 63, 63, color, 25
                  64, 32, white, 0; 32, 64, white, 0 ]
            let elapsed = Diagnostics.Stopwatch.StartNew()
            let mutable seen = false
            let mutable title = ""
            while not seen && elapsed.ElapsedMilliseconds < 4000L do
                let frame = pump ()
                title <- frame.Title
                seen <- title = "16x16:64x64" && checkPixels frame samples
                if not seen then Threading.Thread.Sleep 15
            if not seen then
                let pixels = window.LastFramebuffer |> Option.map (fun raster ->
                    samples |> List.map (fun (x, y, _, _) -> x, y, raster.Px.Span.[y * raster.W + x]))
                failwithf "Expected 64x64 painted video color %A; got pixels %A, title %A, console %A"
                    color pixels title document.ConsoleDiagnostics
        waitForColor (Rbt.Renderer.Types.Color.rgb 255uy 0uy 0uy)
        waitForColor (Rbt.Renderer.Types.Color.rgb 0uy 0uy 255uy)
        // Switching to virtual clock mid-playback must snapshot elapsed wall position rather than stalling behind FramePtsUs.
        Platform.VideoDecode.setVirtualClock true
        try
            if not (Platform.VideoDecode.advanceVirtualClock 550_000L) then
                failwith "Enabling virtual clock mid-playback reset playback position behind already-decoded frames"
        finally
            Platform.VideoDecode.setVirtualClock false
        waitForColor (Rbt.Renderer.Types.Color.rgb 255uy 0uy 0uy)
        document.NavigateJavascriptAsync("javascript:v.removeChild(document.getElementById('s'));v.load();document.title=String(v.offsetHeight);void 0") |> awaitTask
        let background = Rbt.Renderer.Types.Color.rgb 17uy 34uy 51uy
        let cleared = pump ()
        if cleared.Title <> "150" || not (checkPixels cleared [ 32, 32, background, 0 ]) then
            failwith "Removing the video source did not clear its painted frame and intrinsic size"
        document.NavigateJavascriptAsync($"javascript:v.loop=false;v.src='data:video/webm;base64,{alphaClip}';v.play();void 0") |> awaitTask
        let bands =
            [ 8, 50, background, 0
              32, 50, Rbt.Renderer.Types.Color.rgb 128uy 17uy 25uy, 8
              56, 50, Rbt.Renderer.Types.Color.rgb 239uy 0uy 0uy, 8 ]
        let elapsed = Diagnostics.Stopwatch.StartNew()
        let mutable alphaDrawn = false
        while not alphaDrawn && elapsed.ElapsedMilliseconds < 4000L do
            let frame = pump ()
            alphaDrawn <- frame.Title = "16x16:64x64" && checkPixels frame bands
            if not alphaDrawn then Threading.Thread.Sleep 15
        if not alphaDrawn then failwith "WebM transparent, partial-alpha, and opaque bands did not composite over the CSS background"
        let backends = if gl.IsSome then "Raster + persistent GLES" else "Raster"
        printfn "PASS direct VP9 WebM (%s): successive frames, intrinsic sizing, source removal and alpha compositing" backends
        true
    try
        if Environment.GetEnvironmentVariable("BROWSER_GLES") = "1" then
            let gl = Rbt.Renderer.GlBackend.createPersistent 80 80
            try run (Some gl)
            finally gl.Destroy()
        else run None
    with ex ->
        eprintfn "FAIL direct VP9 WebM: %O" ex
        false

let private checkCaptureViewportGeometry () =
    let rect = Rbt.Renderer.Types.rect
    let point = Rbt.Renderer.Types.vec2
    let mk pixel = Rbt.Renderer.Types.Framebuffer.ofArray [| pixel |] 1 1
    let hero, other = mk 0xFFFF0000u, mk 0xFF0000FFu
    let draw fb y = Rbt.Renderer.Cmd.DrawImage(fb, rect 0.0 0.0 1.0 1.0, rect 5.0 y 5.0 5.0, false)
    let pageClip =
        let move x y = Rbt.Renderer.Types.PathSeg.MoveTo(point x y)
        let line x y = Rbt.Renderer.Types.PathSeg.LineTo(point x y)
        [ move 0.0 20.0; line 80.0 20.0; line 80.0 80.0; line 0.0 80.0; Rbt.Renderer.Types.PathSeg.Close ]
    let visibleAt scroll =
        let group xform children = Rbt.Renderer.Cmd.Group(xform, 1.0, children)
        let page = group (Rbt.Renderer.Types.Matrix3x2.scale 2.0 2.0) [ draw hero 115.0; draw other 101.0 ]
        let scrolled = group (Rbt.Renderer.Types.Matrix3x2.translate 0.0 (-scroll)) [ page ]
        let commands = [ Rbt.Renderer.Cmd.Clip(pageClip, Rbt.Renderer.Types.NonZero, [ scrolled ]) ]
        let draws fb = App.BrowserApp.drawsVideoFrame (rect 0.0 0.0 80.0 80.0) fb commands
        draws hero, draws other
    if visibleAt 200.0 <> (true, false) then failwith "A video behind the browser chrome was treated as visible"
    if visibleAt 185.0 <> (true, true) then failwith "Two videos intersecting the page clip must both remain candidates"
    if visibleAt 300.0 <> (false, false) then failwith "Videos scrolled fully outside the window were treated as visible"

let runVideoCaptureTest () =
    // Three different frames, 25 fps; the fourth step wraps without resetting the capture index.
    let clip = "GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwH/////////EU2bdKtNu4tTq4QVSalmU6yBoU27i1OrhBZUrmtTrIHLTbuMU6uEElTDZ1OsggEY7AEAAAAAAABoAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmpSrXsYMPQkBNgIxMYXZmNjIuMy4xMDBXQYxMYXZmNjIuMy4xMDAWVK5ryK4BAAAAAAAAP9eBAXPFiJVH1zpAmksFnIEAIrWcg3VuZIiBAIaFVl9WUDmDgQEj44OEAmJaAOCQsIEQuoEQmoECVbCEVbmBARJUw2fbc3OfY8CAZ8iZRaOHRU5DT0RFUkSHjExhdmY2Mi4zLjEwMHNztmPAi2PFiJVH1zpAmksFZ8ilRaOHRU5DT0RFUkSHmExhdmM2Mi4xMS4xMDAgbGlidnB4LXZwOR9DtnXz54EAo6uBAACAgkmDQgAA8AD2ADgkHBhKAAAwYAAAEL//9x2v////X9/////yKsAAo5+BACgAhgBAkvABQAAADGAAAADJ34f///ehf///uQgAo6CBAFAAhgBAkvABO4AADGAAAAES//+trv///+TT//egAA=="
    let html = $"""<!doctype html><style>body {{ margin: 0 }} video {{ width:64px;height:64px }}</style>
        <video muted autoplay loop playsinline src="data:video/webm;base64,{clip}"></video>"""
    let awaitResult (task: Threading.Tasks.Task<'T>) = task.WaitAsync(TimeSpan.FromSeconds 5.0).GetAwaiter().GetResult()
    Platform.VideoDecode.setExternalClock true
    try
        try
            checkCaptureViewportGeometry ()
            use document =
                App.EngineDocumentSession.Session.StartAsync("https://example.invalid/capture", html, 80.0, 80.0, 1.0)
                |> awaitResult
            let window = App.Sim.SimWindow.SimWindow(80, 80)
            let waitForFrame sessionId index expectedPts color =
                let elapsed = Diagnostics.Stopwatch.StartNew()
                let mutable found = None
                while found.IsNone && elapsed.ElapsedMilliseconds < 4000L do
                    let page = document.PumpFrameAsync(80.0, 80.0, 1.0, 0.0, 0.0) |> awaitResult
                    let commands = Browser.RenderService.translateAt page.ScrollX page.ScrollY page.Ops
                    let draws pixels = App.BrowserApp.drawsVideoFrame (Rbt.Renderer.Types.rect 0.0 0.0 80.0 80.0) pixels commands
                    let step =
                        match sessionId with
                        | None -> Platform.VideoDecode.findCaptureFrame draws
                        | Some id -> Platform.VideoDecode.stepCaptureFrame id index
                    match step with
                    | Platform.VideoDecode.Current frame when draws frame.Pixels ->
                        let actual = frame.Frame, frame.PtsUs, frame.FpsNum, frame.FpsDen
                        let expected = index, expectedPts, 25, 1
                        if actual <> expected then failwithf "Capture frame timing: expected %A, got %A" expected actual
                        let raster = window.RenderSingle(fun _ _ -> commands)
                        if not (ImageCompare.pixelMatches raster 32 32 color 25) then
                            failwithf "Incorrect painted color for frame %d (pixel %08x)" index raster.Px.Span.[32 * raster.W + 32]
                        found <- Some frame.SessionId
                    | Platform.VideoDecode.Unavailable message -> failwith message
                    | _ -> Threading.Thread.Sleep 10
                found |> Option.defaultWith (fun () -> failwithf "Video frame %d never reached the page display list" index)
            let red = Rbt.Renderer.Types.Color.rgb 255uy 0uy 0uy
            let green = Rbt.Renderer.Types.Color.rgb 0uy 255uy 0uy
            let blue = Rbt.Renderer.Types.Color.rgb 0uy 0uy 255uy
            let session = Some (waitForFrame None 0L 0L red)
            Threading.Thread.Sleep 200
            waitForFrame session 0L 0L red |> ignore
            waitForFrame session 1L 40_000L green |> ignore
            waitForFrame session 2L 80_000L blue |> ignore
            waitForFrame session 3L 0L red |> ignore
            printfn "PASS external video capture: held frame, distinct 25 fps source frames and loop"
            true
        with ex ->
            eprintfn "FAIL external video capture: %O" ex
            false
    finally
        Platform.VideoDecode.setExternalClock false

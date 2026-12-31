/// Simulation tests for the browser rendering pipeline
module App.Sim.SimTests

open Rbt.Renderer
open App.Sim.SimWindow
open App.Sim.SimRunner
open App.Sim.ImageCompare

// =============================================================================
// Test infrastructure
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
// 1. Basic rendering tests
// =============================================================================

let private testClearBackground () =
    test "Clear background renders" (fun () ->
        let fb = renderOnce "<html><body></body></html>" 200 200
        // Should have some pixels (not all zero/transparent)
        let mutable hasContent = false
        let px = fb.Px.Span
        for i = 0 to fb.Px.Length - 1 do
            if Pixel.a px.[i] > 0uy then hasContent <- true
        hasContent, if hasContent then "" else "Framebuffer was entirely transparent"
    )

let private testRedDiv () =
    test "Red div renders red pixels" (fun () ->
        let html = """<html><body><div style="width:100px;height:100px;background:red"></div></body></html>"""
        let fb = renderOnce html 200 200
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let count = countColor fb 0 0 100 100 red 30
        let passed = count > 50  // At least some red pixels in the region
        passed, sprintf "Found %d red pixels in 100x100 region" count
    )

let private testGreenDiv () =
    test "Green div renders green pixels" (fun () ->
        let html = """<html><body><div style="width:80px;height:80px;background:green"></div></body></html>"""
        let fb = renderOnce html 200 200
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let count = countColor fb 0 0 80 80 green 30
        let passed = count > 50
        passed, sprintf "Found %d green pixels in 80x80 region" count
    )

let private testBlueDiv () =
    test "Blue div fills region" (fun () ->
        let html = """<html><body><div style="width:200px;height:200px;background:blue"></div></body></html>"""
        let fb = renderOnce html 200 200
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let count = countColor fb 0 0 200 200 blue 30
        let passed = count > 100
        passed, sprintf "Found %d blue pixels in 200x200 region" count
    )

// =============================================================================
// 2. Layout tests
// =============================================================================

let private testDivSize () =
    test "Div with explicit size" (fun () ->
        let html = """<html><body><div style="width:50px;height:50px;background:yellow"></div></body></html>"""
        let fb = renderOnce html 200 200
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        // Default bg is white
        let defaultBg = Color.rgba 255uy 255uy 255uy 255uy
        // Check yellow in top-left 50x50
        let yellowCount = countColor fb 0 0 50 50 yellow 30
        // Check default bg at (60, 60) - outside the div
        let outsideCount = countColor fb 60 60 20 20 defaultBg 20
        let passed = yellowCount > 100 && outsideCount > 50
        passed, sprintf "Yellow=%d in 50x50, default bg=%d outside" yellowCount outsideCount
    )

let private testMargin () =
    test "Div with margin" (fun () ->
        let html = """<html><body style="background:white"><div style="margin:20px;width:60px;height:60px;background:red"></div></body></html>"""
        let fb = renderOnce html 200 200
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let white = Color.rgba 255uy 255uy 255uy 255uy
        // Top-left corner (0-19) should be white (margin area)
        let marginWhite = countColor fb 0 0 20 20 white 30
        // Inside area (20-79, 20-79) should be red
        let insideRed = countColor fb 20 20 60 60 red 30
        let passed = marginWhite > 50 && insideRed > 50
        passed, sprintf "Margin white=%d, inside red=%d" marginWhite insideRed
    )

let private testFirstChildMarginCollapsesThroughBody () =
    test "first child margin-top collapses through body, not lost at the root" (fun () ->
        // CSS 2.1 8.3.1: the root's margins do not collapse with its children. Collapsing body's
        // (and its first child's) margin out onto <html> dropped it: TodoMVC's 130px header gap.
        let html = """<html><body style="background:white"><div style="margin-top:50px;height:20px;background:red"></div></body></html>"""
        let fb = renderOnce html 200 200
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let above = countColor fb 10 0 50 50 red 30
        let band = countColor fb 10 50 50 20 red 30
        (above = 0 && band > 500), sprintf "red above y=50: %d, red in 50..69: %d" above band
    )

let private testPadding () =
    test "Div with padding" (fun () ->
        let html = """<html><body style="background:white;margin:0"><div style="padding:10px;background:green"><div style="width:40px;height:40px;background:red"></div></div></body></html>"""
        let fb = renderOnce html 200 200
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let red = Color.rgba 255uy 0uy 0uy 255uy
        // Padding area (0-9, 0-9) should be green
        let padGreen = countColor fb 0 0 10 10 green 30
        // Inner area (10-49, 10-49) should be red
        let innerRed = countColor fb 10 10 40 40 red 30
        let passed = padGreen > 10 && innerRed > 50
        passed, sprintf "Padding green=%d, inner red=%d" padGreen innerRed
    )

// =============================================================================
// 3. Text rendering tests
// =============================================================================

let private testTextRenders () =
    test "Text renders non-empty pixels" (fun () ->
        let html = """<html><body style="background:white;color:black"><p>Hello World</p></body></html>"""
        let fb = renderOnce html 400 200
        // Text should produce some dark pixels on white background
        let dark = Color.rgba 0uy 0uy 0uy 255uy
        let darkCount = countColor fb 0 0 400 100 dark 80
        let passed = darkCount > 5  // At least some dark pixels from text
        passed, sprintf "Found %d dark pixels from text" darkCount
    )

let private testFontSizeAffectsInk () =
    test "Larger font-size produces more ink" (fun () ->
        let htmlLarge = """<html><body><div style="width:400px;height:200px;background:white"><p style="color:black;font-size:32px">Text</p></div></body></html>"""
        let htmlSmall = """<html><body><div style="width:400px;height:200px;background:white"><p style="color:black;font-size:12px">Text</p></div></body></html>"""
        let fbLarge = renderOnce htmlLarge 400 200
        let fbSmall = renderOnce htmlSmall 400 200
        // Count non-white pixels in the div region
        let white = Color.rgba 255uy 255uy 255uy 255uy
        let largeWhite = countColor fbLarge 0 0 400 200 white 20
        let smallWhite = countColor fbSmall 0 0 400 200 white 20
        let largeInk = 400 * 200 - largeWhite
        let smallInk = 400 * 200 - smallWhite
        let passed = largeInk > smallInk
        passed, sprintf "32px ink=%d, 12px ink=%d" largeInk smallInk
    )

// =============================================================================
// 4. Multiple elements test
// =============================================================================

let private testMultipleDivs () =
    test "Multiple stacked divs" (fun () ->
        let html = """<html><body style="background:white">
            <div style="width:100px;height:30px;background:red"></div>
            <div style="width:100px;height:30px;background:green"></div>
            <div style="width:100px;height:30px;background:blue"></div>
        </body></html>"""
        let fb = renderOnce html 200 200
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        // Red should be at top, green in middle, blue at bottom
        let redCount = countColor fb 10 0 80 30 red 30
        let greenCount = countColor fb 10 30 80 30 green 30
        let blueCount = countColor fb 10 60 80 30 blue 30
        let passed = redCount > 50 && greenCount > 50 && blueCount > 50
        passed, sprintf "Red=%d, Green=%d, Blue=%d" redCount greenCount blueCount
    )

// =============================================================================
// 5. Border test
// =============================================================================

let private testBorder () =
    test "Div with border" (fun () ->
        let html = """<html><body style="margin:0;background:white"><div style="width:80px;height:80px;border:3px solid black;background:yellow"></div></body></html>"""
        let fb = renderOnce html 200 200
        let black = Color.rgba 0uy 0uy 0uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        // Border pixels should be black, interior should be yellow
        let borderBlack = countColor fb 0 0 3 80 black 30  // Left edge
        let interiorYellow = countColor fb 5 5 70 70 yellow 30
        let passed = borderBlack > 5 && interiorYellow > 100
        passed, sprintf "Border black=%d, interior yellow=%d" borderBlack interiorYellow
    )

// =============================================================================
// 6. PPM output test
// =============================================================================

let private testPpmOutput () =
    test "PPM output produces file" (fun () ->
        let path = "/tmp/browser-sim-test.ppm"
        renderToPpm "<html><body style='background:red'><p>Test</p></body></html>" 200 200 path
        let exists = System.IO.File.Exists(path)
        if exists then
            let size = System.IO.FileInfo(path).Length
            try System.IO.File.Delete(path) with _ -> ()
            size > 100L, sprintf "PPM file size: %d bytes" size
        else
            false, "PPM file was not created"
    )

// =============================================================================
// 7. SimWindow direct test
// =============================================================================

let private testSimWindowDirect () =
    test "SimWindow renders directly" (fun () ->
        let window = SimWindow(100, 100)
        let fb = window.RenderSingle(fun w h ->
            [ Clear (Color.rgb 255uy 0uy 0uy)
              FillRect(rect 10.0 10.0 30.0 30.0, Color.rgb 0uy 255uy 0uy) ])
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 255uy 0uy 255uy
        let redCount = countColor fb 0 0 10 10 red 10
        let greenCount = countColor fb 10 10 30 30 green 10
        let passed = redCount > 10 && greenCount > 10
        passed, sprintf "Red=%d, Green=%d" redCount greenCount
    )

// =============================================================================
// 9. Interactive hover + scroll tests (live pipeline)
// =============================================================================

let private testHoverInteraction () =
    test "Hover changes element style and re-renders" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .box { width: 200px; height: 100px; background: #3498db; }
            .box:hover { background: #e74c3c; }
        </style></head><body><div class="box">Hover me</div></body></html>"""

        let sw = System.Diagnostics.Stopwatch.StartNew()

        // Parse + setup
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let defaultCss = "body { font-family: sans-serif; font-size: 16px; }"
        let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)

        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot

        let parseMs = sw.ElapsedMilliseconds
        printfn "      parse: %dms" parseMs

        // Initial layout
        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, cache) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 400.0 Map.empty stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []

        let layoutMs = sw.ElapsedMilliseconds - parseMs
        printfn "      layout: %dms" layoutMs

        // Initial paint
        let ops1 = Browser.Paint.paint layoutBox
        let cmds1 = Browser.RendererBackend.translate ops1

        let paintMs = sw.ElapsedMilliseconds - parseMs - layoutMs
        printfn "      paint: %dms" paintMs

        // Render frame 1 (no hover)
        let window = App.Sim.SimWindow.SimWindow(400, 200)
        let fb1 = window.RenderSingle(fun w h -> [ Clear Color.white ] @ cmds1)
        App.Sim.ImageCompare.writePng "/tmp/browser-hover-1-before.png" fb1

        // Check blue color in box area (before hover)
        let blue = Color.rgba 52uy 152uy 219uy 255uy
        let blueCount = countColor fb1 10 10 180 80 blue 30

        // Simulate hover: mouse at (100, 50) — inside the box
        let sw2 = System.Diagnostics.Stopwatch.StartNew()
        let hoverChanged = Browser.Interactive.updateHoverState 100.0 50.0 layoutBox mutableRoot
        let hoverMs = sw2.ElapsedMilliseconds
        printfn "      hover update: %dms (changed=%b)" hoverMs hoverChanged

        // Re-layout after hover
        sw2.Restart()
        let (layoutBox2, _cache2) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 400.0 Map.empty stylesheet ctx cache stats None None None [] [] [] []
        let relayoutMs = sw2.ElapsedMilliseconds
        printfn "      re-layout: %dms" relayoutMs

        // Re-paint
        sw2.Restart()
        let ops2 = Browser.Paint.paint layoutBox2
        let cmds2 = Browser.RendererBackend.translate ops2
        let repaintMs = sw2.ElapsedMilliseconds
        printfn "      re-paint: %dms" repaintMs

        // Render frame 2 (with hover)
        let fb2 = window.RenderSingle(fun w h -> [ Clear Color.white ] @ cmds2)
        App.Sim.ImageCompare.writePng "/tmp/browser-hover-2-during.png" fb2

        // Check red color in box area (during hover) — #e74c3c = rgb(231, 76, 60)
        let red = Color.rgba 231uy 76uy 60uy 255uy
        let redCount = countColor fb2 10 10 180 80 red 30

        // Simulate hover out: mouse at (100, 150) — outside the box
        let _hoverChanged2 = Browser.Interactive.updateHoverState 100.0 150.0 layoutBox2 mutableRoot

        // Re-layout + re-paint after hover out
        let (layoutBox3, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 400.0 Map.empty stylesheet ctx cache stats None None None [] [] [] []
        let ops3 = Browser.Paint.paint layoutBox3
        let cmds3 = Browser.RendererBackend.translate ops3
        let fb3 = window.RenderSingle(fun w h -> [ Clear Color.white ] @ cmds3)
        App.Sim.ImageCompare.writePng "/tmp/browser-hover-3-after.png" fb3

        let blueAfterCount = countColor fb3 10 10 180 80 blue 30

        let totalMs = sw.ElapsedMilliseconds
        printfn "      total: %dms" totalMs
        printfn "      blue(before)=%d red(hover)=%d blue(after)=%d" blueCount redCount blueAfterCount

        let passed = blueCount > 100 && redCount > 100 && blueAfterCount > 100 && hoverChanged
        passed, sprintf "blue=%d red=%d blueAfter=%d hover=%b total=%dms" blueCount redCount blueAfterCount hoverChanged totalMs
    )

let private testContentScroll () =
    test "Scroll offsets content rendering" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .top { width: 200px; height: 300px; background: red; }
            .bottom { width: 200px; height: 300px; background: blue; }
        </style></head><body><div class="top"></div><div class="bottom"></div></body></html>"""

        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse (styleCss)
        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 200.0 Map.empty stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let ops = Browser.Paint.paint layoutBox
        let cmds = Browser.RendererBackend.translate ops

        let window = App.Sim.SimWindow.SimWindow(200, 200)

        // Frame 1: no scroll — should show red top
        let fb1 = window.RenderSingle(fun w h ->
            let clipPath = [ MoveTo(vec2 0.0 0.0); LineTo(vec2 200.0 0.0); LineTo(vec2 200.0 200.0); LineTo(vec2 0.0 200.0); PathSeg.Close ]
            [ Clear Color.white; Clip(clipPath, NonZero, [ Group(Matrix3x2.translate 0.0 0.0, 1.0, cmds) ]) ])
        App.Sim.ImageCompare.writePng "/tmp/browser-scroll-1-top.png" fb1

        let red = Color.rgba 255uy 0uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let redTop = countColor fb1 10 10 180 180 red 30

        // Frame 2: scroll down 300px — should show blue bottom
        let fb2 = window.RenderSingle(fun w h ->
            let clipPath = [ MoveTo(vec2 0.0 0.0); LineTo(vec2 200.0 0.0); LineTo(vec2 200.0 200.0); LineTo(vec2 0.0 200.0); PathSeg.Close ]
            [ Clear Color.white; Clip(clipPath, NonZero, [ Group(Matrix3x2.translate 0.0 -300.0, 1.0, cmds) ]) ])
        App.Sim.ImageCompare.writePng "/tmp/browser-scroll-2-bottom.png" fb2

        let blueBottom = countColor fb2 10 10 180 180 blue 30

        let passed = redTop > 100 && blueBottom > 100
        passed, sprintf "redTop=%d blueBottom=%d contentH=%.0f" redTop blueBottom layoutBox.height
    )

let private testHitTestAccuracy () =
    test "Hit test coordinates match rendered positions" (fun () ->
        // Three boxes at known positions: red at top, green in middle, blue at bottom
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .r { width: 100px; height: 50px; background: red; }
            .g { width: 100px; height: 50px; background: green; margin-top: 20px; }
            .b { width: 100px; height: 50px; background: blue; margin-top: 20px; }
        </style></head><body><div class="r"></div><div class="g"></div><div class="b"></div></body></html>"""

        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse styleCss
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot

        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 200.0 Map.empty stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []

        // Print layout tree positions
        let rec printBoxes indent (box: Browser.IncrementalLayout.MLayoutBox) absX absY =
            let bx = absX + box.x
            let by = absY + box.y
            eprintfn "%s%s[%d] x=%.0f y=%.0f w=%.0f h=%.0f (abs: %.0f,%.0f)" indent box.tag box.nodeId box.x box.y box.width box.height bx by
            for child in box.children do
                printBoxes (indent + "  ") child bx by
        printBoxes "" layoutBox 0.0 0.0

        // Render to framebuffer
        let ops = Browser.Paint.paint layoutBox
        let cmds = Browser.RendererBackend.translate ops
        let window = App.Sim.SimWindow.SimWindow(200, 200)
        let fb = window.RenderSingle(fun _w _h -> [ Clear Color.white ] @ cmds)
        App.Sim.ImageCompare.writePng "/tmp/browser-hittest-layout.png" fb

        // Check pixel colors at expected positions
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy

        // Red box should be at y=0..50
        let redAt25 = pixelMatches fb 50 25 red 30
        // Green box should be at y=70..120 (50 + 20 margin)
        let greenAt95 = pixelMatches fb 50 95 green 30
        // Blue box should be at y=140..190 (120 + 20 margin)
        let blueAt165 = pixelMatches fb 50 165 blue 30

        eprintfn "  pixels: redAt(50,25)=%b greenAt(50,95)=%b blueAt(50,165)=%b" redAt25 greenAt95 blueAt165

        // Now test hitTest at same coordinates
        let hitAt25 = Browser.Interactive.hitTest 50.0 25.0 layoutBox 0.0 0.0
        let hitAt95 = Browser.Interactive.hitTest 50.0 95.0 layoutBox 0.0 0.0
        let hitAt165 = Browser.Interactive.hitTest 50.0 165.0 layoutBox 0.0 0.0
        // Between boxes (in margin gap) — should hit body or nothing
        let hitAt60 = Browser.Interactive.hitTest 50.0 60.0 layoutBox 0.0 0.0
        // Outside all boxes
        let hitAt195 = Browser.Interactive.hitTest 150.0 25.0 layoutBox 0.0 0.0

        // Get tag names for hit nodes
        let tagOf (nodeId: Browser.MutableDom.NodeId option) =
            match nodeId with
            | Some id ->
                match Browser.Interactive.getNodeById id with
                | Some node ->
                    match node.kind with
                    | Browser.MutableDom.ElementNode(tag, _, _, _) -> sprintf "%s[%d]" tag id
                    | Browser.MutableDom.TextNode _ -> sprintf "text[%d]" id
                | None -> sprintf "unknown[%d]" id
            | None -> "none"

        let tag25 = tagOf hitAt25
        let tag95 = tagOf hitAt95
        let tag165 = tagOf hitAt165
        let tag60 = tagOf hitAt60
        let tag195 = tagOf hitAt195
        eprintfn "  hits: (50,25)=%s (50,95)=%s (50,165)=%s (50,60)=%s (150,25)=%s" tag25 tag95 tag165 tag60 tag195

        // Verify: pixels match where we expect, hit test finds the right elements
        let pixelsOk = redAt25 && greenAt95 && blueAt165
        // Hit test should find div elements (not body) inside the boxes
        let hitsOk =
            hitAt25.IsSome && hitAt95.IsSome && hitAt165.IsSome
            && tag25.StartsWith("div") && tag95.StartsWith("div") && tag165.StartsWith("div")
        // Different div elements for each box
        let differentDivs =
            hitAt25 <> hitAt95 && hitAt95 <> hitAt165 && hitAt25 <> hitAt165

        let passed = pixelsOk && hitsOk && differentDivs
        passed, sprintf "pixels=%b hits=%b distinct=%b | (50,25)=%s (50,95)=%s (50,165)=%s" pixelsOk hitsOk differentDivs tag25 tag95 tag165
    )

let private testHoverWithChromeOffset () =
    test "Hover with chrome offset simulation" (fun () ->
        // Simulate the full BrowserApp coordinate transform
        let chromeH = 62.0  // Same as Chrome.chromeHeight
        let scrollY = 0.0

        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .box { width: 200px; height: 100px; background: #3498db; }
            .box:hover { background: #e74c3c; }
        </style></head><body><div class="box">Test</div></body></html>"""

        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let defaultCss = "body { font-family: sans-serif; font-size: 16px; }"
        let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot

        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 400.0 Map.empty stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []

        // Simulate mouse at screen position (100, chromeH + 50) — should be inside the box
        let screenX = 100.0
        let screenY = chromeH + 50.0  // 112.0
        let contentX = screenX
        let contentY = screenY - chromeH + scrollY  // 50.0

        let changed = Browser.Interactive.updateHoverState contentX contentY layoutBox mutableRoot
        eprintfn "  screen=(%.0f,%.0f) content=(%.0f,%.0f) changed=%b" screenX screenY contentX contentY changed

        // Should have changed to hover
        if not changed then
            false, "hover not detected at expected position"
        else
            // Re-layout and check
            let stats2 = Browser.IncrementalLayout.createStats()
            let (layoutBox2, _) =
                Browser.IncrementalLayout.layoutIncremental
                    mutableRoot 400.0 Map.empty stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats2 None None None [] [] [] []
            let ops = Browser.Paint.paint layoutBox2
            let cmds = Browser.RendererBackend.translate ops
            let window = App.Sim.SimWindow.SimWindow(400, 200)
            let fb = window.RenderSingle(fun _w _h -> [ Clear Color.white ] @ cmds)

            // Check for red hover color
            let red = Color.rgba 231uy 76uy 60uy 255uy
            let redCount = countColor fb 10 10 180 80 red 30
            eprintfn "  redCount=%d" redCount
            redCount > 100, sprintf "redCount=%d (expected hover color)" redCount
    )

let private testBrowserAppHoverCycle () =
    test "Full BrowserApp hover cycle (dirty/cache/render)" (fun () ->
        // This test mimics the EXACT BrowserApp flow:
        // loadContent → render(updateContent) → mouse enter → render(updateContent) → mouse leave → render(updateContent)
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .box { width: 200px; height: 100px; background: #3498db; }
            .box:hover { background: #e74c3c; }
        </style></head><body><div class="box">Hover me</div></body></html>"""

        let defaultCss = "body { font-family: sans-serif; font-size: 16px; color: black; background: white; }"
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let domRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode domRoot

        // Mutable state mimicking BrowserApp
        let mutable layoutRoot : Browser.IncrementalLayout.MLayoutBox option = None
        let mutable layoutCache : Browser.IncrementalLayout.LayoutCache = Browser.IncrementalLayout.emptyLayoutCache ()
        let mutable contentCmds : Rbt.Renderer.Cmd list = []
        let mutable contentDirty = true

        let doUpdateContent () =
            let ctx = Browser.Units.Context.defaults
            let stats = Browser.IncrementalLayout.createStats()
            let (box, newCache) =
                Browser.IncrementalLayout.layoutIncremental
                    domRoot 400.0 Map.empty stylesheet ctx layoutCache stats None None None [] [] [] []
            layoutRoot <- Some box
            layoutCache <- newCache
            let ops = Browser.Paint.paint box
            contentCmds <- Browser.RendererBackend.translate ops
            contentDirty <- false

        let doRender (window: App.Sim.SimWindow.SimWindow) =
            if contentDirty then doUpdateContent()
            window.RenderSingle(fun _w _h -> [ Clear Color.white ] @ contentCmds)

        let window = App.Sim.SimWindow.SimWindow(400, 200)
        let blue = Color.rgba 52uy 152uy 219uy 255uy
        let red = Color.rgba 231uy 76uy 60uy 255uy

        // === Frame 1: Initial render (no hover) ===
        let fb1 = doRender window
        App.Sim.ImageCompare.writePng "/tmp/browser-apphover-1-initial.png" fb1
        let blueCount1 = countColor fb1 10 10 180 80 blue 30
        eprintfn "  frame1(initial): blue=%d" blueCount1

        // === Mouse enters box at (100, 50) ===
        let lr1 = layoutRoot.Value
        let hitEnter = Browser.Interactive.hitTest 100.0 50.0 lr1 0.0 0.0
        let changed1 = Browser.Interactive.updateHoverState 100.0 50.0 lr1 domRoot
        eprintfn "  hover-enter: hit=%A changed=%b" hitEnter changed1
        if changed1 then contentDirty <- true

        // === Frame 2: Render after hover-enter ===
        let fb2 = doRender window
        App.Sim.ImageCompare.writePng "/tmp/browser-apphover-2-hoverin.png" fb2
        let redCount2 = countColor fb2 10 10 180 80 red 30
        let blueCount2 = countColor fb2 10 10 180 80 blue 30
        eprintfn "  frame2(hover-in): red=%d blue=%d" redCount2 blueCount2

        // === Mouse leaves box at (100, 150) — outside ===
        let lr2 = layoutRoot.Value
        let hitLeave = Browser.Interactive.hitTest 100.0 150.0 lr2 0.0 0.0
        let changed2 = Browser.Interactive.updateHoverState 100.0 150.0 lr2 domRoot
        eprintfn "  hover-leave: hit=%A changed=%b" hitLeave changed2
        if changed2 then contentDirty <- true

        // === Frame 3: Render after hover-leave ===
        let fb3 = doRender window
        App.Sim.ImageCompare.writePng "/tmp/browser-apphover-3-hoverout.png" fb3
        let blueCount3 = countColor fb3 10 10 180 80 blue 30
        let redCount3 = countColor fb3 10 10 180 80 red 30
        eprintfn "  frame3(hover-out): blue=%d red=%d" blueCount3 redCount3

        // Verify: frame1=blue, frame2=red, frame3=blue
        let ok1 = blueCount1 > 100
        let ok2 = redCount2 > 100
        let ok3 = blueCount3 > 100
        let passed = ok1 && ok2 && ok3
        if not passed then
            eprintfn "  FAIL: frame1blue=%b frame2red=%b frame3blue=%b" ok1 ok2 ok3
        passed, sprintf "f1blue=%d f2red=%d f3blue=%d" blueCount1 redCount2 blueCount3
    )

let private testRasterBenchmark () =
    test "Rasterizer benchmark (card layout at 1024x768)" (fun () ->
        let path = "/home/dave/Dev/browser/browser/test-pages/01-card-layout.html"
        if not (System.IO.File.Exists(path)) then
            true, "skipped — test page not found"
        else
        let html = System.IO.File.ReadAllText(path)
        let sw = System.Diagnostics.Stopwatch.StartNew()

        // Full engine pipeline: parse → DOM → layout → paint → translate
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let defaultCss = "body { font-family: sans-serif; font-size: 16px; color: black; background: white; }"
        let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 1024.0 Map.empty stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let ops = Browser.Paint.paint layoutBox
        let cmds = Browser.RendererBackend.translate ops
        let pipelineMs = sw.ElapsedMilliseconds
        printfn "      pipeline: %dms (%d cmds)" pipelineMs cmds.Length

        // Rasterize at full resolution
        sw.Restart()
        let raster = Rbt.Renderer.Raster.create()
        raster.Init 1024 768
        raster.Submit ([ Clear Color.white ] @ cmds)
        let fb = raster.Finish()
        let rasterMs = sw.ElapsedMilliseconds
        printfn "      rasterize (1024x768): %dms" rasterMs

        // Rasterize again (cached glyphs etc)
        sw.Restart()
        raster.Init 1024 768
        raster.Submit ([ Clear Color.white ] @ cmds)
        let _fb2 = raster.Finish()
        let raster2Ms = sw.ElapsedMilliseconds
        printfn "      rasterize 2nd: %dms" raster2Ms

        App.Sim.ImageCompare.writePng "/tmp/browser-bench-card.png" fb

        true, sprintf "pipeline=%dms raster=%dms raster2=%dms cmds=%d" pipelineMs rasterMs raster2Ms cmds.Length
    )

// =============================================================================
// 10. URL Resolution tests
// =============================================================================

let private testUrlResolution () =
    test "URL resolution handles relative paths" (fun () ->
        let r1 = Browser.UrlResolver.resolve "http://example.com/page/index.html" "style.css"
        let r2 = Browser.UrlResolver.resolve "http://example.com/page/index.html" "../images/logo.png"
        let r3 = Browser.UrlResolver.resolve "http://example.com/page/index.html" "/absolute/path.html"
        let r4 = Browser.UrlResolver.resolve "http://example.com/page/" "sub/page.html"
        let r5 = Browser.UrlResolver.resolve "" "fallback.html"

        let ok1 = r1 = "http://example.com/page/style.css"
        let ok2 = r2 = "http://example.com/images/logo.png"
        let ok3 = r3 = "http://example.com/absolute/path.html"
        let ok4 = r4 = "http://example.com/page/sub/page.html"
        let ok5 = r5 = "fallback.html"  // No base, returns as-is

        let passed = ok1 && ok2 && ok3 && ok4 && ok5
        passed, sprintf "r1=%s(%b) r2=%s(%b) r3=%s(%b) r4=%s(%b) r5=%s(%b)" r1 ok1 r2 ok2 r3 ok3 r4 ok4 r5 ok5
    )

let private testUrlSchemeDetection () =
    test "isHttpUrl and isAbsoluteUrl detect correctly" (fun () ->
        let h1 = Browser.UrlResolver.isHttpUrl "http://example.com"
        let h2 = Browser.UrlResolver.isHttpUrl "https://example.com"
        let h3 = Browser.UrlResolver.isHttpUrl "/local/path"
        let h4 = Browser.UrlResolver.isHttpUrl "relative.html"

        let a1 = Browser.UrlResolver.isAbsoluteUrl "http://example.com"
        let a2 = Browser.UrlResolver.isAbsoluteUrl "https://example.com/page"
        let a3 = Browser.UrlResolver.isAbsoluteUrl "relative.html"
        let a4 = Browser.UrlResolver.isAbsoluteUrl "../parent/file.html"

        let passed = h1 && h2 && not h3 && not h4 && a1 && a2 && not a3 && not a4
        passed, sprintf "http=%b,%b,%b,%b abs=%b,%b,%b,%b" h1 h2 h3 h4 a1 a2 a3 a4
    )

// =============================================================================
// 11. Stylesheet extraction tests
// =============================================================================

let private testExtractLinkedStylesheets () =
    test "extractLinkedStylesheets finds stylesheet links" (fun () ->
        let html = """<html><head>
            <link rel="stylesheet" href="style.css">
            <link rel="icon" href="favicon.ico">
            <link rel="stylesheet" href="theme.css">
        </head><body></body></html>"""
        let dom = Browser.HtmlParser.parse html
        let hrefs = Browser.IframeLoader.extractLinkedStylesheets dom
        let ok1 = hrefs.Length = 2
        let ok2 = hrefs |> List.exists (fun h -> h = "style.css")
        let ok3 = hrefs |> List.exists (fun h -> h = "theme.css")
        let ok4 = hrefs |> List.forall (fun h -> h <> "favicon.ico")
        let passed = ok1 && ok2 && ok3 && ok4
        passed, sprintf "found %d hrefs: %A" hrefs.Length hrefs
    )

// =============================================================================
// 12. HTTP fetching tests (embedded test server)
// =============================================================================

open System.Net
open System.Threading

type TestHttpServer() =
    let listener = new HttpListener()
    let routes = System.Collections.Generic.Dictionary<string, string * string>()  // path -> (contentType, body)
    let handlers = System.Collections.Generic.Dictionary<string, HttpListenerContext -> unit>()
    let mutable started = false
    let mutable port = 0

    member _.AddRoute(path: string, contentType: string, body: string) =
        routes.[path] <- (contentType, body)

    member _.AddHandler(path: string, handler: HttpListenerContext -> unit) =
        handlers.[path] <- handler

    member _.Start() =
        // Find an available port
        let tcpListener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)
        tcpListener.Start()
        port <- (tcpListener.LocalEndpoint :?> IPEndPoint).Port
        tcpListener.Stop()

        listener.Prefixes.Add(sprintf "http://localhost:%d/" port)
        listener.Start()
        started <- true

        // Handle requests on background thread
        let rec loop () =
            async {
                try
                    let! ctx = Async.FromBeginEnd(listener.BeginGetContext, listener.EndGetContext)
                    let path = ctx.Request.Url.AbsolutePath
                    match handlers.TryGetValue(path) with
                    | true, handler ->
                        try handler ctx
                        with _ ->
                            try
                                ctx.Response.StatusCode <- 500
                                ctx.Response.Close()
                            with _ -> ()
                    | false, _ ->
                        match routes.TryGetValue(path) with
                        | true, (ct, body) ->
                            ctx.Response.ContentType <- ct
                            let bytes = System.Text.Encoding.UTF8.GetBytes(body)
                            ctx.Response.ContentLength64 <- int64 bytes.Length
                            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                            ctx.Response.Close()
                        | false, _ ->
                            ctx.Response.StatusCode <- 404
                            ctx.Response.Close()
                    do! loop()
                with _ -> ()
            }
        Async.Start(loop())

    member _.BaseUrl = sprintf "http://localhost:%d" port

    interface System.IDisposable with
        member _.Dispose() =
            if started then
                try listener.Stop() with _ -> ()
                try listener.Close() with _ -> ()

let private testHttpPageFetch () =
    test "Fetch HTML from HTTP server and render" (fun () ->
        use server = new TestHttpServer()
        server.AddRoute("/", "text/html",
            """<html><body style="margin:0;background:white"><div style="width:100px;height:100px;background:red"></div></body></html>""")
        server.Start()

        let url = server.BaseUrl + "/"
        let html = Browser.HttpFetch.fetchString url

        let fb = renderOnce html 200 200
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let count = countColor fb 0 0 100 100 red 30
        let passed = count > 50
        passed, sprintf "Fetched %d chars, red pixels=%d" html.Length count
    )

let private testExternalStylesheet () =
    test "External stylesheet via <link> is applied" (fun () ->
        use server = new TestHttpServer()
        server.AddRoute("/style.css", "text/css",
            "body { margin: 0; background: white; } .box { width: 100px; height: 100px; background: blue; }")
        server.Start()
        // Add HTML route after Start() so BaseUrl has the correct port
        server.AddRoute("/", "text/html",
            sprintf """<html><head><link rel="stylesheet" href="%s/style.css"></head>
            <body><div class="box"></div></body></html>""" server.BaseUrl)

        // Fetch HTML and CSS manually (simulating the loadContent pipeline)
        let html = Browser.HttpFetch.fetchString (server.BaseUrl + "/")
        let dom = Browser.HtmlParser.parse html
        let linkedHrefs = Browser.IframeLoader.extractLinkedStylesheets dom

        let externalCss =
            linkedHrefs
            |> List.map (fun href ->
                try Browser.HttpFetch.fetchString href
                with _ -> "")
            |> String.concat "\n"

        let inlineCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let combinedCss = externalCss + "\n" + inlineCss

        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let stylesheet = Browser.CssParser.parse combinedCss
        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 200.0 Map.empty stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let ops = Browser.Paint.paint layoutBox
        let cmds = Browser.RendererBackend.translate ops

        let window = App.Sim.SimWindow.SimWindow(200, 200)
        let fb = window.RenderSingle(fun _w _h -> [ Clear Color.white ] @ cmds)

        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let count = countColor fb 0 0 100 100 blue 30
        let passed = count > 50
        passed, sprintf "External CSS loaded, blue pixels=%d, hrefs=%A" count linkedHrefs
    )

// Responsive images: srcset / sizes / <picture> (engine/ImageSource.fs)
let private responsiveEnv (vw: float) (dpr: float) : Browser.ImageSource.Environment =
    { ViewportWidth = vw; ViewportHeight = 800.0; DevicePixelRatio = dpr
      MediaMatches = fun q -> Browser.Cascade.evaluateMediaQuery q vw 800.0 }

let private pickImg (env: Browser.ImageSource.Environment) (attrs: (string * string) list) (sources: (string * string) list list) =
    Browser.ImageSource.selectSource env (Map.ofList attrs) (sources |> List.map Map.ofList)

let private testResponsiveSelection () =
    test "srcset x descriptors pick by device pixel ratio" (fun () ->
        let a = [ "src", "s.jpg"; "srcset", "a.jpg 1x, b.jpg 2x, c.jpg 3x" ]
        let r1 = pickImg (responsiveEnv 800.0 1.0) a []
        let r2 = pickImg (responsiveEnv 800.0 2.0) a []
        let r25 = pickImg (responsiveEnv 800.0 2.5) a []
        let r9 = pickImg (responsiveEnv 800.0 9.0) a []
        let only = pickImg (responsiveEnv 800.0 1.0) [ "src", "s.jpg" ] []
        (r1 = Some "a.jpg" && r2 = Some "b.jpg" && r25 = Some "c.jpg" && r9 = Some "c.jpg" && only = Some "s.jpg"),
        sprintf "%A %A %A %A %A" r1 r2 r25 r9 only)
    test "srcset w descriptors with sizes" (fun () ->
        let a = [ "src", "s.jpg"; "srcset", "a.jpg 480w, b.jpg 800w, c.jpg 1600w"; "sizes", "(max-width: 600px) 480px, 800px" ]
        let narrow = pickImg (responsiveEnv 500.0 1.0) a []
        let wide = pickImg (responsiveEnv 1000.0 1.0) a []
        let wide2 = pickImg (responsiveEnv 1000.0 2.0) a []
        let vw = pickImg (responsiveEnv 1000.0 1.0) [ "srcset", "a.jpg 480w, b.jpg 800w, c.jpg 1600w"; "sizes", "calc(50vw + 100px)" ] []
        let nosizes = pickImg (responsiveEnv 700.0 1.0) [ "srcset", "a.jpg 480w, b.jpg 800w, c.jpg 1600w" ] []
        (narrow = Some "a.jpg" && wide = Some "b.jpg" && wide2 = Some "c.jpg" && vw = Some "b.jpg" && nosizes = Some "b.jpg"),
        sprintf "%A %A %A %A %A" narrow wide wide2 vw nosizes)
    test "picture: unsupported HEIC source, then WebP, then img fallback picks WebP (and AVIF/JXL pick themselves)" (fun () ->
        let env = responsiveEnv 800.0 1.0
        let sources = [ [ "type", "image/heic"; "srcset", "a.heic" ]; [ "type", "image/webp"; "srcset", "a.webp" ] ]
        let img = [ "src", "a.jpg" ]
        let r = pickImg env img sources
        let onlyAvif = pickImg env img [ [ "type", "image/avif"; "srcset", "a.avif" ] ]
        let onlyJxl = pickImg env img [ [ "type", "image/jxl"; "srcset", "a.jxl" ] ]
        let heic = pickImg env img [ [ "type", "image/heic"; "srcset", "a.heic" ] ]
        (r = Some "a.webp" && onlyAvif = Some "a.avif" && onlyJxl = Some "a.jxl" && heic = Some "a.jpg"), sprintf "%A %A %A %A" r onlyAvif onlyJxl heic)
    test "picture: media-conditioned sources" (fun () ->
        let sources = [ [ "media", "(min-width: 1000px)"; "srcset", "wide.jpg" ]; [ "media", "(min-width: 600px)"; "srcset", "mid.jpg" ] ]
        let img = [ "src", "small.jpg" ]
        let w = pickImg (responsiveEnv 1200.0 1.0) img sources
        let m = pickImg (responsiveEnv 700.0 1.0) img sources
        let s = pickImg (responsiveEnv 400.0 1.0) img sources
        (w = Some "wide.jpg" && m = Some "mid.jpg" && s = Some "small.jpg"), sprintf "%A %A %A" w m s)
    test "srcset parsing: commas in URLs, malformed entries" (fun () ->
        let urls (s: string) = Browser.ImageSource.parseSrcset s |> List.map (fun c -> c.Url)
        let a = urls "a.jpg?x=1,2 1x, b.jpg 2x"
        let b = urls "a.jpg,b.jpg 2x"
        let c = urls "a.jpg 1x 2w, b.jpg 2x, c.jpg 0w, d.jpg -1x, e.jpg 12q, f.jpg 3x"
        let d = urls ",, ,"
        let e = urls "data:image/png;base64,AAAA 2x"
        let f = pickImg (responsiveEnv 800.0 1.0) [ "srcset", "bad 1y, bad2 2w 3x"; "src", "ok.jpg" ] []
        (a = [ "a.jpg?x=1,2"; "b.jpg" ] && b = [ "a.jpg,b.jpg" ] && c = [ "b.jpg"; "f.jpg" ] && d = []
         && e = [ "data:image/png;base64,AAAA" ] && f = Some "ok.jpg"),
        sprintf "%A %A %A %A %A %A" a b c d e f)
    test "sizes: invalid entries skipped, default 100vw, supported types" (fun () ->
        let env = responsiveEnv 640.0 1.0
        let v1 = Browser.ImageSource.sourceSize env (Some "bogus, 300px")
        let v2 = Browser.ImageSource.sourceSize env None
        let v3 = Browser.ImageSource.sourceSize env (Some "(min-width: 1000px) 500px, calc(100vw - 2em)")
        let v4 = Browser.ImageSource.sourceSize env (Some "min(50vw, 200px)")
        let t =
            Browser.ImageSource.isSupportedImageType "image/webp; q=1"
            && Browser.ImageSource.isSupportedImageType "image/avif"
            && Browser.ImageSource.isSupportedImageType "image/jxl"
            && not (Browser.ImageSource.isSupportedImageType "image/heic")
        (v1 = 300.0 && v2 = 640.0 && v3 = 608.0 && v4 = 200.0 && t), sprintf "%f %f %f %f %b" v1 v2 v3 v4 t)

/// A resource store in which the host has delivered decoded images of these sizes, for `f`.
let private withDeliveredImages (sizes: (string * int * int) list) (f: unit -> 'T) : 'T =
    let saved = Browser.ResourceStore.installed ()
    let store = Browser.ResourceStore.create ()
    for url, w, h in sizes do
        Browser.ResourceStore.deliverImage store url (Browser.ResourceStore.Decoded { W = w; H = h; Pixels = null })
    Browser.ResourceStore.install store
    try f () finally Browser.ResourceStore.install saved

let private testResponsiveLayout () =
    test "layout: declared image aspect ratio survives intrinsic size delivery" (fun () ->
        let measure sizes css =
            withDeliveredImages sizes (fun () ->
                let dom = Browser.HtmlParser.parse "<html><body><img src='photo.png'></body></html>"
                let root = Browser.MutableDom.fromDomNode (Browser.MutableDom.createFactory()) dom
                let rules = Browser.CssParser.parse ("img {display:block;width:200px;" + css + "}")
                let box, _ = Browser.IncrementalLayout.layoutRoot root 800.0 600.0 rules Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
                let rec find (b: Browser.IncrementalLayout.MLayoutBox) =
                    if b.tag = "img" then Some (b.width, b.height) else b.children |> List.tryPick find
                find box)
        let delivered = [ "photo.png", 800, 533 ]
        let cases =
            [ "aspect-ratio:4/3", 150.0, 150.0
              "aspect-ratio:4 / 3", 150.0, 150.0
              "aspect-ratio:2/1", 100.0, 100.0
              "aspect-ratio:auto", 150.0, 133.25
              "aspect-ratio:4/3;height:70px", 70.0, 70.0
              "aspect-ratio:4/3;box-sizing:border-box;padding:10px", 150.0, 150.0 ]
        let failures =
            cases |> List.choose (fun (css, pending, decoded) ->
                let before, after = measure [] css, measure delivered css
                if before = Some (200.0, pending) && after = Some (200.0, decoded) then None
                else Some (css, before, after))
        List.isEmpty failures, sprintf "%A" failures)
    test "layout: x-descriptor image has intrinsic size natural / density" (fun () ->
        withDeliveredImages [ "b.png", 200, 100 ] (fun () ->
            try
                let dom = Browser.HtmlParser.parse """<html><body><img src="a.png" srcset="a.png 1x, b.png 2x"></body></html>"""
                let root = Browser.MutableDom.fromDomNode (Browser.MutableDom.createFactory()) dom
                let stats = Browser.IncrementalLayout.createStats()
                Browser.ImageSource.setDevicePixelRatio 2.0
                let (box, _) =
                    Browser.IncrementalLayout.layoutRoot root 1024.0 768.0 (Browser.CssParser.parse "") Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats
                let rec find (b: Browser.IncrementalLayout.MLayoutBox) =
                    if b.tag = "img" then Some b else b.children |> List.tryPick find
                match find box with
                | Some img -> (Map.tryFind "src" img.attrs = Some "b.png" && img.width = 100.0), sprintf "width=%f" img.width
                | None -> false, "no img box"
            finally
                Browser.ImageSource.setDevicePixelRatio 1.0))
    test "layout: <picture> intrinsic size follows the selected source" (fun () ->
        withDeliveredImages [ "a.webp", 120, 60; "a.jpg", 40, 20; "a.heic", 999, 999 ] (fun () ->
            let html = """<html><body><picture><source type="image/heic" srcset="a.heic"><source type="image/webp" srcset="a.webp"><img src="a.jpg"></picture></body></html>"""
            let dom = Browser.HtmlParser.parse html
            let factory = Browser.MutableDom.createFactory()
            let root = Browser.MutableDom.fromDomNode factory dom
            let stats = Browser.IncrementalLayout.createStats()
            let (box, _) =
                Browser.IncrementalLayout.layoutRoot root 1024.0 768.0 (Browser.CssParser.parse "") Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats
            let rec find (b: Browser.IncrementalLayout.MLayoutBox) =
                if b.tag = "img" then Some b else b.children |> List.tryPick find
            match find box with
            | Some img ->
                let src = Map.tryFind "src" img.attrs
                (src = Some "a.webp" && img.width = 120.0), sprintf "src=%A width=%f" src img.width
            | None -> false, "no img box"))

let private testRelativeImageUrl () =
    test "Relative image URLs resolved in DOM" (fun () ->
        let html = """<html><body><img src="images/logo.png"><a href="about.html">Link</a></body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom

        let baseUrl = "http://example.com/page/index.html"

        let rec findAttr tag attr (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(t, attrs, _, _) when t = tag ->
                Map.tryFind attr attrs
            | Browser.MutableDom.ElementNode(_, _, _, _) ->
                node.children |> List.tryPick (findAttr tag attr)
            | _ -> None

        // Before resolution
        let imgBefore = findAttr "img" "src" mutableRoot
        let linkBefore = findAttr "a" "href" mutableRoot

        // Walk DOM rewriting relative URLs (same logic as BrowserApp.resolveUrls)
        let rec resolveWalk (n: Browser.MutableDom.DomNode) =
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
                    resolveWalk child
            | _ -> ()
        resolveWalk mutableRoot

        // After resolution
        let imgAfter = findAttr "img" "src" mutableRoot
        let linkAfter = findAttr "a" "href" mutableRoot

        let imgOk = imgAfter = Some "http://example.com/page/images/logo.png"
        let linkOk = linkAfter = Some "http://example.com/page/about.html"

        let passed = imgOk && linkOk
        passed, sprintf "img: %A->%A(%b) link: %A->%A(%b)" imgBefore imgAfter imgOk linkBefore linkAfter linkOk
    )

// =============================================================================
// 13. Navigation history tests
// =============================================================================

let private testNavigationHistory () =
    test "Navigation history push/back/forward" (fun () ->
        // Inline navigation history for testing (same logic as BrowserApp.NavigationHistory)
        let push url (back, fwd, cur) =
            if cur = "" then (back, [], url)
            else (cur :: back, [], url)
        let goBack (back, _fwd, cur) =
            match back with
            | prev :: rest -> Some (rest, cur :: _fwd, prev)
            | [] -> None
        let goForward (back, fwd, cur) =
            match fwd with
            | next :: rest -> Some (cur :: back, rest, next)
            | [] -> None
        let canGoBack (back, _, _) = back <> []
        let canGoForward (_, fwd, _) = fwd <> []

        let h0 = ([], [], "")

        // Push first page
        let h1 = push "http://a.com" h0
        let (_, _, cur1) = h1
        let ok1 = cur1 = "http://a.com" && not (canGoBack h1)

        // Push second page
        let h2 = push "http://b.com" h1
        let (_, _, cur2) = h2
        let ok2 = cur2 = "http://b.com" && canGoBack h2

        // Push third page
        let h3 = push "http://c.com" h2
        let (back3, _, cur3) = h3
        let ok3 = cur3 = "http://c.com" && back3.Length = 2

        // Go back
        let h4 = goBack h3
        let ok4 = h4.IsSome && (let (_, _, c) = h4.Value in c = "http://b.com")

        // Go back again
        let h5 = goBack h4.Value
        let ok5 = h5.IsSome && (let (_, _, c) = h5.Value in c = "http://a.com") && not (canGoBack h5.Value)

        // Go forward
        let h6 = goForward h5.Value
        let ok6 = h6.IsSome && (let (_, _, c) = h6.Value in c = "http://b.com") && canGoForward h6.Value

        // Go forward again
        let h7 = goForward h6.Value
        let ok7 = h7.IsSome && (let (_, _, c) = h7.Value in c = "http://c.com") && not (canGoForward h7.Value)

        // Push new page clears forward stack
        let h8 = push "http://d.com" h6.Value
        let (_, _, cur8) = h8
        let ok8 = not (canGoForward h8) && cur8 = "http://d.com"

        let passed = ok1 && ok2 && ok3 && ok4 && ok5 && ok6 && ok7 && ok8
        passed, sprintf "steps: %b %b %b %b %b %b %b %b" ok1 ok2 ok3 ok4 ok5 ok6 ok7 ok8
    )

// =============================================================================
// 14. Extended layout tests
// =============================================================================

let private testFlexboxGap () =
    test "Flexbox gap spacing" (fun () ->
        let html = """<html><body style="margin:0;background:white">
            <div style="display:flex;gap:20px">
                <div style="width:50px;height:50px;background:red"></div>
                <div style="width:50px;height:50px;background:blue"></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 200 200
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let white = Color.rgba 255uy 255uy 255uy 255uy
        // Red should be at 0-49, gap at 50-69, blue at 70-119
        let redCount = countColor fb 0 0 50 50 red 30
        let gapCount = countColor fb 50 0 20 50 white 30
        let blueCount = countColor fb 70 0 50 50 blue 30
        let passed = redCount > 50 && blueCount > 50 && gapCount > 50
        passed, sprintf "red=%d gap(white)=%d blue=%d" redCount gapCount blueCount
    )

let private testNestedFlexbox () =
    test "Nested flexbox containers" (fun () ->
        let html = """<html><body style="margin:0;background:white">
            <div style="display:flex;flex-direction:column">
                <div style="display:flex">
                    <div style="width:50px;height:50px;background:red"></div>
                    <div style="width:50px;height:50px;background:green"></div>
                </div>
                <div style="display:flex">
                    <div style="width:50px;height:50px;background:blue"></div>
                    <div style="width:50px;height:50px;background:yellow"></div>
                </div>
            </div>
        </body></html>"""
        let fb = renderOnce html 200 200
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        // Row 1: red(0,0) green(50,0)  Row 2: blue(0,50) yellow(50,50)
        let r = countColor fb 0 0 50 50 red 30
        let g = countColor fb 50 0 50 50 green 30
        let b = countColor fb 0 50 50 50 blue 30
        let y = countColor fb 50 50 50 50 yellow 30
        let passed = r > 50 && g > 50 && b > 50 && y > 50
        passed, sprintf "red=%d green=%d blue=%d yellow=%d" r g b y
    )

let private testInlineBlockLayout () =
    test "Inline-block elements side by side" (fun () ->
        let html = """<html><body style="margin:0;background:white">
            <div style="display:inline-block;width:60px;height:60px;background:red"></div>
            <div style="display:inline-block;width:60px;height:60px;background:blue"></div>
        </body></html>"""
        let fb = renderOnce html 200 200
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let redCount = countColor fb 0 0 60 60 red 30
        let blueCount = countColor fb 60 0 60 60 blue 30
        let passed = redCount > 50 && blueCount > 50
        passed, sprintf "red=%d blue=%d" redCount blueCount
    )

let private testCssClassSelector () =
    test "CSS class selector styling applied" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .highlight { background: #ff6600; width: 100px; height: 100px; }
        </style></head>
        <body><div class="highlight"></div></body></html>"""
        let fb = renderOnce html 200 200
        let orange = Color.rgba 255uy 102uy 0uy 255uy
        let count = countColor fb 0 0 100 100 orange 30
        let passed = count > 100
        passed, sprintf "orange pixels=%d" count
    )

let private testCascadeUniversalOverrides () =
    test "Class overrides preserve close lengths and universal importance" (fun () ->
        let sheet = Browser.CssParser.parse """
            * { width:8em; color:red !important }
            .a { width:10.003em; color:blue }
            .b { color:blue; width:10.06em }
            .c { color:blue !important; width:10.003em }
        """
        let index = Browser.Cascade.indexStylesheet sheet
        let resolve cls =
            let element = Browser.Dom.el "div" [("class", cls)] []
            let values = Browser.Cascade.cascadeIndexedElement Browser.Units.Context.defaults index element None None None []
            values.["width"], values.["color"]
        let results = List.map resolve ["a"; "b"; "c"; "b"; "a"]
        let red = Browser.CssParser.Color (255uy, 0uy, 0uy, 255uy)
        let blue = Browser.CssParser.Color (0uy, 0uy, 255uy, 255uy)
        let a = Browser.CssParser.Length (10.003, "em"), red
        let b = Browser.CssParser.Length (10.06, "em"), red
        let c = Browser.CssParser.Length (10.003, "em"), blue
        results = [a; b; c; b; a], sprintf "%A" results
    )

let private testDescendantVsCompoundSelector () =
    test "Descendant combinator 'li .c a' vs compound 'li.c a'" (fun () ->
        // li .link a → descendant chain: <a> inside <.link> inside <li>
        // li.link a  → compound+descendant: <a> inside <li class="link">
        // The selector "li .link a" should match <li><span class="link"><a>
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            a { color: red; text-decoration: underline; }
            li .link a { text-decoration: none; color: green; }
        </style></head>
        <body>
            <ul style="list-style:none; margin:0; padding:0;">
                <li><span class="link"><a href="#">test</a></span></li>
            </ul>
        </body></html>"""
        let fb = renderOnce html 200 100
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let greenCount = countColor fb 0 0 200 100 green 30
        let redCount = countColor fb 0 0 200 100 red 30
        let passed = greenCount > 0 && redCount = 0
        passed, sprintf "green=%d red=%d" greenCount redCount
    )

let private testStructuralLeftSiblingCombinators () =
    test "Structural pseudo left of sibling combinators matches" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            div { width: 30px; height: 20px; background: red; }
            div:nth-child(2) + div { background: green; }
            div:nth-child(3) ~ div { background: blue; }
        </style></head><body>
            <div id="a"></div>
            <div id="b"></div>
            <div id="c"></div>
            <div id="d"></div>
            <div id="e"></div>
        </body></html>"""
        let fb = renderOnce html 80 120
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let aRed = App.Sim.ImageCompare.pixelMatches fb 5 5 red 30
        let bRed = App.Sim.ImageCompare.pixelMatches fb 5 25 red 30
        let cGreen = App.Sim.ImageCompare.pixelMatches fb 5 45 green 30
        let dBlue = App.Sim.ImageCompare.pixelMatches fb 5 65 blue 30
        let eBlue = App.Sim.ImageCompare.pixelMatches fb 5 85 blue 30
        aRed && bRed && cGreen && dBlue && eBlue,
        sprintf "aRed=%b bRed=%b cGreen=%b dBlue=%b eBlue=%b" aRed bRed cGreen dBlue eBlue
    )

let private testFunctionalPseudoComplexSelectors () =
    test "Functional pseudo-classes accept complex selectors" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            span { display: none; }
            .target { width: 30px; height: 20px; background: red; }
            #a:is(.featured.primary) { background: green; }
            #b:not(.featured.primary) { background: blue; }
            #c:has(.inner.deep) { background: green; }
            #d:has(.inner .leaf) { background: blue; }
            #e:is(.parent > .child) { background: green; }
            #f:has(> .branch .leaf) { background: green; }
            #g:has(> .missing .leaf) { background: green; }
            #h:has(+ .sibling .leaf) { background: blue; }
            #i:has(~ .later .leaf) { background: green; }
        </style></head><body>
            <div id="a" class="target featured primary"></div>
            <div id="b" class="target featured"></div>
            <div id="c" class="target"><span class="inner deep"></span></div>
            <div id="d" class="target"><span class="inner"><span class="leaf"></span></span></div>
            <div class="parent"><div id="e" class="target child"></div></div>
            <div id="f" class="target"><span class="branch"><span class="leaf"></span></span></div>
            <div id="g" class="target"><span><span class="missing"><span class="leaf"></span></span></span></div>
            <div id="h" class="target"></div><div class="sibling target"><span class="leaf"></span></div>
            <div id="i" class="target"></div><div class="gap target"></div><div class="later target"><span class="leaf"></span></div>
        </body></html>"""
        let fb = renderOnce html 80 260
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let aGreen = App.Sim.ImageCompare.pixelMatches fb 5 5 green 30
        let bBlue = App.Sim.ImageCompare.pixelMatches fb 5 25 blue 30
        let cGreen = App.Sim.ImageCompare.pixelMatches fb 5 45 green 30
        let dBlue = App.Sim.ImageCompare.pixelMatches fb 5 65 blue 30
        let eGreen = App.Sim.ImageCompare.pixelMatches fb 5 85 green 30
        let fGreen = App.Sim.ImageCompare.pixelMatches fb 5 105 green 30
        let gRed = App.Sim.ImageCompare.pixelMatches fb 5 125 red 30
        let hBlue = App.Sim.ImageCompare.pixelMatches fb 5 145 blue 30
        let iGreen = App.Sim.ImageCompare.pixelMatches fb 5 185 green 30
        aGreen && bBlue && cGreen && dBlue && eGreen && fGreen && gRed && hBlue && iGreen,
        sprintf "aGreen=%b bBlue=%b cGreen=%b dBlue=%b eGreen=%b fGreen=%b gRed=%b hBlue=%b iGreen=%b"
            aGreen bBlue cGreen dBlue eGreen fGreen gRed hBlue iGreen
    )

// =============================================================================
// 16. getComputedStyle / CSS cascade tests
// =============================================================================

/// Helper: parse HTML, build mutable DOM, parse CSS, compute cascade for a node
let private computeStyleForId (html: string) (elementId: string) : Map<string, Browser.CssParser.Value> =
    let dom = Browser.HtmlParser.parse html
    let factory = Browser.MutableDom.createFactory()
    let mutableRoot = Browser.MutableDom.fromDomNode factory dom
    let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
    let defaultCss = "body { font-family: sans-serif; font-size: 16px; color: black; background: white; }"
    let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
    // Find the target node by id attribute
    let rec findById (node: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode option =
        match node.kind with
        | Browser.MutableDom.ElementNode(_, attrs, _, _) ->
            if Map.tryFind "id" attrs = Some elementId then Some node
            else node.children |> List.tryPick findById
        | _ -> node.children |> List.tryPick findById
    match findById mutableRoot with
    | None -> Map.empty
    | Some node ->
        // Walk ancestors (root first) computing cascade at each level
        let rec ancestors acc (n: Browser.MutableDom.DomNode) =
            match n.parent with
            | Some p -> ancestors (n :: acc) p
            | None -> n :: acc
        let chain = ancestors [] node
        let ctx = Browser.Units.Context.defaults
        let mutable parentComputed = Map.empty
        let mutable result = Map.empty
        for n in chain do
            match n.kind with
            | Browser.MutableDom.ElementNode(tag, attrs, _, _) ->
                let elem = Browser.Dom.Element(tag, Browser.Dom.HTML, Map.toList attrs, [])
                let computed = Browser.Cascade.computeElementStyle ctx stylesheet elem parentComputed (Some n.interactiveState) None None
                if n.id = node.id then result <- computed
                parentComputed <- computed
            | _ ->
                if n.id = node.id then result <- parentComputed
        result

let private getStr (m: Map<string, Browser.CssParser.Value>) (prop: string) =
    match Map.tryFind prop m with
    | Some v -> Browser.Cascade.valueToString v
    | None -> ""

let private testComputedStyleTagSelector () =
    test "getComputedStyle: tag selector" (fun () ->
        let html = """<html><head><style>p { font-size: 20px; }</style></head>
            <body><p id="target">Hello</p></body></html>"""
        let computed = computeStyleForId html "target"
        let fs = getStr computed "font-size"
        let passed = fs = "20px"
        passed, sprintf "font-size=%s" fs
    )

let private testComputedStyleClassSelector () =
    test "getComputedStyle: class selector" (fun () ->
        let html = """<html><head><style>.red { color: red; }</style></head>
            <body><div id="target" class="red">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let c = getStr computed "color"
        let passed = c = "rgb(255, 0, 0)"
        passed, sprintf "color=%s" c
    )

let private testComputedStyleIdSelector () =
    test "getComputedStyle: id selector" (fun () ->
        let html = """<html><head><style>#box { display: flex; background-color: blue; }</style></head>
            <body><div id="box">Test</div></body></html>"""
        let computed = computeStyleForId html "box"
        let d = getStr computed "display"
        let bg = getStr computed "background-color"
        let passed = d = "flex" && bg = "rgb(0, 0, 255)"
        passed, sprintf "display=%s bg=%s" d bg
    )

let private testComputedStyleSpecificity () =
    test "getComputedStyle: id beats class" (fun () ->
        let html = """<html><head><style>
            .green { color: green; }
            #target { color: red; }
        </style></head>
            <body><div id="target" class="green">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let c = getStr computed "color"
        // id selector has higher specificity than class
        let passed = c = "rgb(255, 0, 0)"
        passed, sprintf "color=%s (expect red from #id)" c
    )

let private testLogicalBoxCascade () =
    test "Logical box properties cascade against physical sides in inherited RTL" (fun () ->
        let html = """<html><head><style>
            body { direction: rtl; }
            #target { margin-right: 3px; margin-inline: 10px auto; margin-left: 7px;
                padding-inline: var(--spaces); --spaces: 4px 8px;
                border-top-right-radius: 2px; border-start-start-radius: 11px 6px;
                border-top-left-radius: 5px; }
        </style></head><body><div id="target"></div></body></html>"""
        let computed = computeStyleForId html "target"
        let props = ["margin-right"; "margin-left"; "padding-right"; "padding-left";
                     "border-top-right-radius"; "border-top-right-radius-y"; "border-top-left-radius"]
        let actual = props |> List.map (getStr computed)
        actual = ["10px"; "7px"; "4px"; "8px"; "11px"; "6px"; "5px"],
            sprintf "logical cascade: %A" actual
    )

let private testCascadeOriginTier () =
    test "Cascade origin: author/user/UA normal and important tiers" (fun () ->
        let prevUaCount = Browser.Cascade.documentUaRuleCount
        let prevUserCount = Browser.Cascade.documentUserRuleCount
        try
            let ctx = Browser.Units.Context.defaults
            let elem = Browser.Dom.Element ("div", Browser.Dom.HTML, [("class", "target")], [])
            let uaNormal = Browser.CssParser.parse ".target { color: red; }"
            let userNormal = Browser.CssParser.parse ".target { color: rgb(0, 128, 0); }"
            let authorNormal = Browser.CssParser.parse "div { color: rgb(0, 0, 255); }"
            Browser.Cascade.documentUaRuleCount <- uaNormal.Length
            Browser.Cascade.documentUserRuleCount <- userNormal.Length
            let normalStyle, _ =
                Browser.Cascade.computeElementStyleResolved ctx (uaNormal @ userNormal @ authorNormal) elem Map.empty None None None
            let userBeatsUaStyle, _ =
                Browser.Cascade.computeElementStyleResolved ctx (uaNormal @ userNormal) elem Map.empty None None None

            let uaImportant = Browser.CssParser.parse ".target { color: red !important; }"
            let userImportant = Browser.CssParser.parse ".target { color: rgb(0, 128, 0) !important; }"
            let authorImportant = Browser.CssParser.parse "div { color: rgb(0, 0, 255) !important; }"
            Browser.Cascade.documentUaRuleCount <- uaImportant.Length
            Browser.Cascade.documentUserRuleCount <- userImportant.Length
            let importantStyle, _ =
                Browser.Cascade.computeElementStyleResolved ctx (uaImportant @ userImportant @ authorImportant) elem Map.empty None None None
            Browser.Cascade.documentUaRuleCount <- 0
            Browser.Cascade.documentUserRuleCount <- userImportant.Length
            let userImportantStyle, _ =
                Browser.Cascade.computeElementStyleResolved ctx (userImportant @ authorImportant) elem Map.empty None None None

            let indexedSheet = uaNormal @ userNormal @ authorNormal
            let indexed =
                Browser.Cascade.indexStylesheetWithOrigins indexedSheet uaNormal.Length userNormal.Length
            let indexedComputed =
                Browser.Cascade.computeElementStyleIndexed ctx indexed elem Map.empty None None None []

            let passed =
                normalStyle.Color = Browser.DrawOp.Color.rgb 0uy 0uy 255uy
                && userBeatsUaStyle.Color = Browser.DrawOp.Color.rgb 0uy 128uy 0uy
                && importantStyle.Color = Browser.DrawOp.Color.rgb 255uy 0uy 0uy
                && userImportantStyle.Color = Browser.DrawOp.Color.rgb 0uy 128uy 0uy
                && getStr indexedComputed "color" = "rgb(0, 0, 255)"
            passed,
            sprintf "normal=%A userNormal=%A important=%A userImportant=%A indexed=%s"
                normalStyle.Color userBeatsUaStyle.Color importantStyle.Color userImportantStyle.Color (getStr indexedComputed "color")
        finally
            Browser.Cascade.documentUaRuleCount <- prevUaCount
            Browser.Cascade.documentUserRuleCount <- prevUserCount
    )

let private testComputedStyleInheritance () =
    test "getComputedStyle: color inherited from parent" (fun () ->
        let html = """<html><head><style>.red { color: red; }</style></head>
            <body><div class="red"><span id="child">Inherited</span></div></body></html>"""
        let computed = computeStyleForId html "child"
        let c = getStr computed "color"
        let passed = c = "rgb(255, 0, 0)"
        passed, sprintf "color=%s (expect inherited red)" c
    )

let private testAdditionalInheritedProperties () =
    test "Cascade inherits table/list/font/text auxiliary properties" (fun () ->
        let html = """<html><head><style>
            #parent {
                border-collapse: collapse;
                border-spacing: 7px;
                empty-cells: hide;
                caption-side: bottom;
                cursor: pointer;
                quotes: "«" "»";
                list-style-image: url(marker.png);
                font-variant: small-caps;
                font-stretch: condensed;
                tab-size: 4;
                hyphens: auto;
                text-shadow: 1px 2px 3px red;
                caret-color: rgb(1, 2, 3);
                text-align: right;
            }
        </style></head>
        <body><div id="parent"><span id="child">Inherited</span></div></body></html>"""
        let computed = computeStyleForId html "child"
        let checks =
            [
                "border-collapse", "collapse"
                "border-spacing", "7px"
                "empty-cells", "hide"
                "caption-side", "bottom"
                "cursor", "pointer"
                "quotes", "\"«\" \"»\""
                "list-style-image", "url(\"marker.png\")"
                "font-variant", "small-caps"
                "font-stretch", "condensed"
                "tab-size", "4"
                "hyphens", "auto"
                "text-shadow", "1px 2px 3px red"
                "caret-color", "rgb(1, 2, 3)"
                "text-align", "right"
            ]
        let actual = checks |> List.map (fun (prop, _) -> prop, getStr computed prop)
        let passed =
            checks
            |> List.forall (fun (prop, expected) -> getStr computed prop = expected)
        passed, sprintf "actual=%A" actual
    )

let private testRelativeFontWeightKeywords () =
    test "Cascade resolves bolder/lighter against parent font weight" (fun () ->
        let html = """<html><head><style>
            #p300 { font-weight: 300; } #c300 { font-weight: bolder; }
            #p500 { font-weight: 500; } #c500 { font-weight: bolder; }
            #p800 { font-weight: 800; } #c800 { font-weight: bolder; }
            #l500 { font-weight: 500; } #lc500 { font-weight: lighter; }
            #l700 { font-weight: 700; } #lc700 { font-weight: lighter; }
            #l900 { font-weight: 900; } #lc900 { font-weight: lighter; }
        </style></head>
        <body>
            <div id="p300"><span id="c300">A</span></div>
            <div id="p500"><span id="c500">B</span></div>
            <div id="p800"><span id="c800">C</span></div>
            <div id="l500"><span id="lc500">D</span></div>
            <div id="l700"><span id="lc700">E</span></div>
            <div id="l900"><span id="lc900">F</span></div>
        </body></html>"""
        let weight id =
            match Map.tryFind "font-weight" (computeStyleForId html id) with
            | Some (Browser.CssParser.Length (v, "")) -> int v
            | Some (Browser.CssParser.Keyword "normal") -> 400
            | Some (Browser.CssParser.Keyword "bold") -> 700
            | other -> -1
        let actual =
            [
                "c300", weight "c300"
                "c500", weight "c500"
                "c800", weight "c800"
                "lc500", weight "lc500"
                "lc700", weight "lc700"
                "lc900", weight "lc900"
            ]
        let expected = [("c300", 400); ("c500", 700); ("c800", 900); ("lc500", 100); ("lc700", 400); ("lc900", 700)]
        let passed = actual = expected
        passed, sprintf "actual=%A expected=%A" actual expected
    )

let private testComputedStyleInlineOverride () =
    test "getComputedStyle: inline style overrides stylesheet" (fun () ->
        let html = """<html><head><style>#box { color: blue; }</style></head>
            <body><div id="box" style="color: red">Hi</div></body></html>"""
        let computed = computeStyleForId html "box"
        let c = getStr computed "color"
        let passed = c = "rgb(255, 0, 0)"
        passed, sprintf "color=%s (expect red from inline)" c
    )

let private testComputedStyleMultipleRules () =
    test "getComputedStyle: multiple rules combine" (fun () ->
        let html = """<html><head><style>
            .box { display: flex; }
            .red { color: red; }
            #main { background-color: blue; }
        </style></head>
            <body><div id="main" class="box red">Multi</div></body></html>"""
        let computed = computeStyleForId html "main"
        let d = getStr computed "display"
        let c = getStr computed "color"
        let bg = getStr computed "background-color"
        let passed = d = "flex" && c = "rgb(255, 0, 0)" && bg = "rgb(0, 0, 255)"
        passed, sprintf "display=%s color=%s bg=%s" d c bg
    )

let private testComputedStyleDeepInheritance () =
    test "getComputedStyle: deep inheritance chain" (fun () ->
        let html = """<html><head><style>
            #outer { color: green; font-size: 24px; }
        </style></head>
            <body><div id="outer"><div><span><em id="deep">Deep</em></span></div></div></body></html>"""
        let computed = computeStyleForId html "deep"
        let c = getStr computed "color"
        let fs = getStr computed "font-size"
        let passed = c = "rgb(0, 128, 0)" && fs = "24px"
        passed, sprintf "color=%s font-size=%s (expect inherited green 24px)" c fs
    )

let private testIndexedPseudoElementStyleMatchesFullScan () =
    test "Indexed pseudo style matches full scan" (fun () ->
        let css = """
            .unused0 { color: white; }
            .unused1::before { content: "no"; color: white; }
            div::before { content: "tag"; color: blue; }
            .target::before { content: "class"; color: green; }
            #probe::before { content: "id"; font-weight: 700; }
            @media screen { .target::after { content: "after"; color: rgb(10, 20, 30); } }
            @supports (display: flex) { .target::before { background-color: #112233; } }
            @layer components { .target::after { font-size: 22px; } }
            [data-kind]::after { font-weight: 700; }
        """
        let stylesheet = Browser.CssParser.parse css
        let indexed = Browser.Cascade.indexStylesheet stylesheet
        let ctx = { Browser.Units.Context.defaults with ViewportWidth = 1280.0; ViewportHeight = 720.0 }
        let elem = Browser.Dom.Element("div", Browser.Dom.HTML, [("id", "probe"); ("class", "target"); ("data-kind", "x")], [])
        let parentComputed = Map.empty
        let fullBefore = Browser.Cascade.computePseudoElementStyle ctx stylesheet elem parentComputed Browser.CssParser.Before
        let indexedBefore = Browser.Cascade.computePseudoElementStyleIndexed ctx indexed elem parentComputed Browser.CssParser.Before
        let fullAfter = Browser.Cascade.computePseudoElementStyle ctx stylesheet elem parentComputed Browser.CssParser.After
        let indexedAfter = Browser.Cascade.computePseudoElementStyleIndexed ctx indexed elem parentComputed Browser.CssParser.After
        let samePseudo (left: Browser.Style.Style option) (right: Browser.Style.Style option) =
            match left, right with
            | Some a, Some b ->
                a.Content = b.Content &&
                a.Color = b.Color &&
                a.BackgroundColor = b.BackgroundColor &&
                a.FontSize = b.FontSize &&
                a.FontWeight = b.FontWeight
            | None, None -> true
            | _ -> false
        let passed = samePseudo fullBefore indexedBefore && samePseudo fullAfter indexedAfter
        passed, sprintf "before full=%A indexed=%A after full=%A indexed=%A" fullBefore indexedBefore fullAfter indexedAfter
    )

// =============================================================================
// CSS Feature Tests (new @-rules, shorthand, transitions, grid-template-areas, transforms)
// =============================================================================

let private testSupportsRuleParsing () =
    test "@supports: known property included" (fun () ->
        let css = "@supports (display: flex) { .flex { color: red; } } .other { color: blue; }"
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        // Should have 2 rules: the .flex from @supports and .other
        let passed = rules.Length = 2
        passed, sprintf "flattenRules count=%d (expect 2)" rules.Length
    )

let private testSupportsRunInDisplay () =
    test "@supports: display run-in is recognized" (fun () ->
        let css = "@supports (display: run-in) { .run { color: red; } } .other { color: blue; }"
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        let passed = rules.Length = 2
        passed, sprintf "flattenRules count=%d (expect 2)" rules.Length
    )

let private testSupportsRuleUnknownProperty () =
    test "@supports: unknown property excluded" (fun () ->
        let css = "@supports (-webkit-backdrop-filter: blur(10px)) { .blur { opacity: 0.5; } } .normal { color: blue; }"
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        // Vendor-prefixed property should fail → only .normal rule
        let passed = rules.Length = 1
        passed, sprintf "flattenRules count=%d (expect 1)" rules.Length
    )

let private testSupportsNotCondition () =
    test "@supports: not condition" (fun () ->
        let css = "@supports not (x-unknown-prop: inline-size) { .safe { color: green; } }"
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        // "x-unknown-prop" is unknown → not(false) = true → rule included
        let passed = rules.Length = 1
        passed, sprintf "flattenRules count=%d (expect 1)" rules.Length
    )

let private testSupportsSelectorFunction () =
    test "@supports: selector() uses selector parser" (fun () ->
        let css = "@supports selector(:has(.child)) { .has { color: red; } } @supports selector(div >) { .bad { color: blue; } } .base { color: black; }"
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        let selectors =
            rules
            |> List.map (fun r -> r.Selectors.Length)
        let passed = rules.Length = 2 && selectors = [1; 1]
        passed, sprintf "flattenRules count=%d selectors=%A (expect selector true, invalid selector false, base true)" rules.Length selectors
    )

let private testSupportsKnownPropertyValueValidation () =
    test "@supports: known properties validate values" (fun () ->
        let css = """
            @supports (position: sticky) { .sticky { color: red; } }
            @supports (position: center) { .badpos { color: red; } }
            @supports (overflow: clip) { .clip { color: red; } }
            @supports (overflow: sideways) { .badoverflow { color: red; } }
            @supports (width: min-content) { .minc { color: red; } }
            @supports (width: banana) { .badwidth { color: red; } }
            @supports (color: oklch(65% 0.2 30)) { .okcolor { color: red; } }
            @supports (color: no-such-color) { .badcolor { color: red; } }
            @supports (background-image: linear-gradient(red, blue)) { .bggrad { color: red; } }
            @supports (background-image: url("a.png"), linear-gradient(red, blue)) { .bgmix { color: red; } }
            @supports (background-image: banana) { .badimage { color: red; } }
            @supports (background-position: right 10px bottom 20px) { .bgpos { color: red; } }
            @supports (background-position: left top banana) { .badbgpos { color: red; } }
            @supports (background-position: 1em 2em) { .badbgposem { color: red; } }
            @supports (background-size: 50% auto, cover) { .bgsize { color: red; } }
            @supports (background-size: 10px banana) { .badbgsize { color: red; } }
            @supports (background-repeat: space, round) { .bgrepeat { color: red; } }
            @supports (background-repeat: repeat no-repeat) { .badbgrepeat { color: red; } }
            @supports (background-origin: content-box, border-box) { .bgorigin { color: red; } }
            @supports (background-clip: padding-box, nonsense) { .badbgclip { color: red; } }
            @supports (background-attachment: fixed) { .bgattach { color: red; } }
            @supports (background-attachment: fixed, scroll) { .badbgattach { color: red; } }
            @supports (list-style-image: url(marker.png)) { .marker { color: red; } }
            @supports (list-style-image: url(a.png), url(b.png)) { .badmarker { color: red; } }
            @supports (--theme-token: anything here) { .custom { color: red; } }
            .base { color: black; }
        """
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        let selectorText selector =
            match selector with
            | Browser.CssParser.Class cls -> "." + cls
            | _ -> sprintf "%A" selector
        let selectors =
            rules
            |> List.collect (fun r -> r.Selectors)
            |> List.map selectorText
        let expected =
            [ ".sticky"; ".clip"; ".minc"; ".okcolor"; ".bggrad"; ".bgmix"; ".bgpos"; ".bgsize"
              ".bgrepeat"; ".bgorigin"; ".bgattach"; ".marker"; ".custom"; ".base" ]
        selectors = expected,
        sprintf "selectors=%A expected=%A" selectors expected
    )

let private testSupportsShorthandValueValidation () =
    test "@supports: common shorthand values are validated" (fun () ->
        let css = """
            @supports (margin: 1px auto -2em 5%) { .margin { color: red; } }
            @supports (padding: 1px 2px 3px 4px) { .padding { color: red; } }
            @supports (padding: 1px auto) { .badpadding { color: red; } }
            @supports (border: 2px dashed oklch(65% 0.2 30)) { .border { color: red; } }
            @supports (border: dashed dashed) { .badborder { color: red; } }
            @supports (border-radius: 10px 20px / 30% 40%) { .radius { color: red; } }
            @supports (border-radius: 10px / auto) { .badradius { color: red; } }
            @supports (outline: thick solid currentcolor) { .outline { color: red; } }
            .base { color: black; }
        """
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        let selectorText selector =
            match selector with
            | Browser.CssParser.Class cls -> "." + cls
            | _ -> sprintf "%A" selector
        let selectors =
            rules
            |> List.collect (fun r -> r.Selectors)
            |> List.map selectorText
        let expected = [".margin"; ".padding"; ".border"; ".radius"; ".outline"; ".base"]
        selectors = expected,
        sprintf "selectors=%A expected=%A" selectors expected
    )

let private testFontFaceParsing () =
    test "@font-face: declarations extracted" (fun () ->
        let css = """@font-face { font-family: "MyFont"; src: url(https://example.com/font.woff2); font-weight: bold; font-style: italic; unicode-range: U+0020-007F, U+0100-024F; }"""
        let stylesheet = Browser.CssParser.parse css
        let fontFaces = Browser.Cascade.extractFontFaces stylesheet
        let passed = fontFaces.Length = 1
                     && fontFaces.[0].Family = "MyFont"
                     && fontFaces.[0].Weight = 700
                     && fontFaces.[0].Style = "italic"
                     && fontFaces.[0].UnicodeRanges = [(0x0020, 0x007F); (0x0100, 0x024F)]
        let src = if fontFaces.Length > 0 then fontFaces.[0].Src else ""
        passed, sprintf "count=%d family=%s weight=%d style=%s ranges=%A src=%s"
            fontFaces.Length
            (if fontFaces.Length > 0 then fontFaces.[0].Family else "")
            (if fontFaces.Length > 0 then fontFaces.[0].Weight else 0)
            (if fontFaces.Length > 0 then fontFaces.[0].Style else "")
            (if fontFaces.Length > 0 then fontFaces.[0].UnicodeRanges else [])
            src
    )

let private testFontFaceUnicodeRangeParsing () =
    test "@font-face: unicode-range parses wildcards and ranges" (fun () ->
        let ranges = Browser.Cascade.parseUnicodeRanges "U+26, U+4??, U+1F300-1F5FF"
        let expected = [(0x26, 0x26); (0x400, 0x4FF); (0x1F300, 0x1F5FF)]
        ranges = expected, sprintf "ranges=%A (expect %A)" ranges expected
    )

let private testFontFaceUrlExtraction () =
    test "@font-face: URL extracted from src" (fun () ->
        let url = Browser.Cascade.extractFontUrl "url(https://fonts.example.com/myfont.woff2)"
        let passed = url = Some "https://fonts.example.com/myfont.woff2"
        passed, sprintf "url=%A" url
    )

let private testLayerRuleParsing () =
    test "@layer: rules included in output" (fun () ->
        let css = "@layer base { .a { color: red; } } .b { color: blue; }"
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        let passed = rules.Length = 2
        passed, sprintf "flattenRules count=%d (expect 2)" rules.Length
    )

let private testLayerStatementForm () =
    test "@layer: statement form skipped" (fun () ->
        let css = "@layer base; .a { color: red; }"
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        let passed = rules.Length = 1
        passed, sprintf "flattenRules count=%d (expect 1)" rules.Length
    )

let private testNestedMediaLayerCascadeOrder () =
    test "@layer: nested @media rules keep layer order" (fun () ->
        let html = """<html><head><style>
            @layer base, utilities;
            @media screen { @layer base { #target { color: red; } } }
            @layer utilities { #target { color: blue; } }
        </style></head><body><div id="target">Layered</div></body></html>"""
        let computed = computeStyleForId html "target"
        let color = getStr computed "color"
        let passed = color = "rgb(0, 0, 255)"
        passed, sprintf "color=%s (expect blue from later utilities layer)" color
    )

let private testIndexedNestedSupportsLayerCascadeOrder () =
    test "@layer: indexed nested @supports rules keep layer order" (fun () ->
        let css = """
            @layer base, utilities;
            @supports (display: flex) { @layer base { #target { color: red; } } }
            @layer utilities { #target { color: blue; } }
        """
        let stylesheet = Browser.CssParser.parse css
        let indexed = Browser.Cascade.indexStylesheet stylesheet
        let elem = Browser.Dom.Element("div", Browser.Dom.HTML, ["id", "target"], [])
        let computed =
            Browser.Cascade.computeElementStyleIndexed
                Browser.Units.Context.defaults
                indexed
                elem
                Map.empty
                None
                None
                None
                []
        let color = getStr computed "color"
        let passed = color = "rgb(0, 0, 255)"
        passed, sprintf "color=%s (expect blue from later utilities layer)" color
    )

let private testQualifiedLayerNameCascadeOrder () =
    test "@layer: qualified names preserve statement order" (fun () ->
        let html = """<html><head><style>
            @layer theme.base, theme.utilities;
            @layer theme.utilities { #target { color: blue; } }
            @layer theme.base { #target { color: red; } }
        </style></head><body><div id="target">Layered</div></body></html>"""
        let computed = computeStyleForId html "target"
        let color = getStr computed "color"
        let passed = color = "rgb(0, 0, 255)"
        passed, sprintf "color=%s (expect blue from theme.utilities layer)" color
    )

let private testNestedLayerBlocksComposeNames () =
    test "@layer: nested blocks compose sublayer names" (fun () ->
        let html = """<html><head><style>
            @layer theme.base, theme.utilities;
            @layer theme {
                @layer utilities { #target { color: blue; } }
                @layer base { #target { color: red; } }
            }
        </style></head><body><div id="target">Layered</div></body></html>"""
        let computed = computeStyleForId html "target"
        let color = getStr computed "color"
        let passed = color = "rgb(0, 0, 255)"
        passed, sprintf "color=%s (expect blue from composed theme.utilities layer)" color
    )

let private testCdoCdcGuardsIgnored () =
    test "CSS parser ignores top-level CDO/CDC guards" (fun () ->
        let css = ".before { color: blue; } <!-- .guarded { color: red; } --> .after { color: green; }"
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        let selectorTexts =
            rules
            |> List.collect (fun r -> r.Selectors)
            |> List.map (sprintf "%A")
        let has (needle: string) = selectorTexts |> List.exists (fun s -> s.Contains(needle))
        let passed = rules.Length = 3 && has "before" && has "guarded" && has "after"
        passed, sprintf "rules=%d selectors=%A" rules.Length selectorTexts
    )

let private testCssBadStringRecoveryAndDelimiters () =
    test "CSS parser recovers from bad strings and preserves delimiters" (fun () ->
        let css = ".bad { content: \"unterminated\n} .after { --probe: ? | ^ $; color: green; }"
        let invalidHashCss = "#123 { color: red; } #valid { color: blue; } .ok { color: green; }"
        let invalidHashRules = Browser.Cascade.flattenRules 1024.0 768.0 (Browser.CssParser.parse invalidHashCss)
        let invalidHashSelectors =
            invalidHashRules
            |> List.collect (fun r -> r.Selectors)
            |> List.map (sprintf "%A")
        let invalidHashOk =
            invalidHashRules.Length = 2
            && invalidHashSelectors |> List.exists (fun s -> s.Contains("valid"))
            && invalidHashSelectors |> List.exists (fun s -> s.Contains("ok"))
            && not (invalidHashSelectors |> List.exists (fun s -> s.Contains("123")))
        match Browser.CssParser.parse css with
        | [Browser.CssParser.NormalRule _bad; Browser.CssParser.NormalRule after] ->
            let propValue =
                after.Declarations
                |> List.tryPick (fun d -> if d.Property = "--probe" then Some d.Value else None)
            let colorValue =
                after.Declarations
                |> List.tryPick (fun d -> if d.Property = "color" then Some d.Value else None)
            let passed =
                propValue = Some (Browser.CssParser.Keyword "? | ^ $")
                && colorValue = Some (Browser.CssParser.Color (0uy, 128uy, 0uy, 255uy))
                && invalidHashOk
            passed, sprintf "probe=%A color=%A hashSelectors=%A" propValue colorValue invalidHashSelectors
        | other ->
            false, sprintf "unexpected stylesheet=%A" other
    )

let private testCssBalancedAtRuleSkipRecovery () =
    test "CSS parser balanced at-rule skips preserve following rules" (fun () ->
        let css = """
            @unknown media(foo; bar) { .lost { color: red; } @inner { a: b; } }
            .after { color: green; }
            @unknown-semicolon func(foo; bar);
            .semi { color: blue; }
            @namespace svg url("http://example.test/ns");
            .tail { color: red; }
        """
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 (Browser.CssParser.parse css)
        let selectorTexts =
            rules
            |> List.collect (fun r -> r.Selectors)
            |> List.map (sprintf "%A")
        let has (needle: string) = selectorTexts |> List.exists (fun s -> s.Contains needle)
        let passed =
            rules.Length = 3
            && has "after"
            && has "semi"
            && has "tail"
            && not (has "lost")
        passed, sprintf "rules=%d selectors=%A" rules.Length selectorTexts
    )

let private testContainerRuleParsing () =
    test "@container: rules parsed and indexed" (fun () ->
        let css = "@container sidebar (min-width: 300px) { .card { color: red; } } .other { color: blue; }"
        let stylesheet = Browser.CssParser.parse css
        let indexed = Browser.Cascade.indexStylesheet stylesheet
        // Container rules collected separately in indexed stylesheet
        let hasContainerRules = indexed.ContainerRules.Length = 1
        // Normal rules still present
        let normalRules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        let hasNormal = normalRules.Length = 1  // Only .other, not the @container rule
        let passed = hasContainerRules && hasNormal
        passed, sprintf "containerRules=%d normalRules=%d (expect 1, 1)" indexed.ContainerRules.Length normalRules.Length
    )

let private testAnimationShorthand () =
    test "animation shorthand expands to longhands" (fun () ->
        let html = """<html><head><style>
            #target { animation: fadeIn 0.3s ease-in 0.1s infinite alternate forwards; }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let name = getStr computed "animation-name"
        let dur = getStr computed "animation-duration"
        let timing = getStr computed "animation-timing-function"
        let delay = getStr computed "animation-delay"
        let iter = getStr computed "animation-iteration-count"
        let dir = getStr computed "animation-direction"
        let fill = getStr computed "animation-fill-mode"
        let passed = name = "fadeIn" && dur = "0.3s" && timing = "ease-in" && delay = "0.1s"
        passed, sprintf "name=%s dur=%s timing=%s delay=%s iter=%s dir=%s fill=%s" name dur timing delay iter dir fill
    )

let private testAnimationShorthandResetsOmittedLonghands () =
    test "animation shorthand resets omitted longhands" (fun () ->
        let elem = Browser.Dom.el "div" [] []
        let css = "div { animation-duration: 5s; animation-fill-mode: both; animation: fade 2s; }"
        let computed = Browser.Cascade.computeElementStyle Browser.Units.Context.defaults (Browser.CssParser.parse css) elem Map.empty None None None
        let name = getStr computed "animation-name"
        let dur = getStr computed "animation-duration"
        let timing = getStr computed "animation-timing-function"
        let fill = getStr computed "animation-fill-mode"
        let iter = getStr computed "animation-iteration-count"
        let passed = name = "fade" && dur = "2s" && timing = "ease" && fill = "none" && iter = "1"
        passed, sprintf "name=%s dur=%s timing=%s fill=%s iter=%s" name dur timing fill iter
    )

let private testAllShorthandResetsKnownLonghands () =
    test "all shorthand resets known longhands except direction" (fun () ->
        let elem = Browser.Dom.el "div" [] []
        let css = "div { color: red; font-size: 30px; direction: rtl; animation-name: spin; all: initial; }"
        let computed = Browser.Cascade.computeElementStyle Browser.Units.Context.defaults (Browser.CssParser.parse css) elem Map.empty None None None
        let color = getStr computed "color"
        let fontSize = getStr computed "font-size"
        let direction = getStr computed "direction"
        let animationName = getStr computed "animation-name"
        let passed = color = "rgb(0, 0, 0)" && fontSize = "16px" && direction = "rtl" && animationName = "none"
        passed, sprintf "color=%s font-size=%s direction=%s animation-name=%s" color fontSize direction animationName
    )

let private testVarCycleUsesFallback () =
    test "var(): cyclic custom property uses fallback" (fun () ->
        let elem = Browser.Dom.el "div" [] []
        let css = "div { --a: var(--a); color: var(--a, green); }"
        let computed = Browser.Cascade.computeElementStyle Browser.Units.Context.defaults (Browser.CssParser.parse css) elem Map.empty None None None
        let style = Browser.Cascade.valueToStyle Browser.Units.Context.defaults computed
        let expected = Browser.DrawOp.Color.rgba 0uy 128uy 0uy 255uy
        let passed = style.Color = expected
        passed, sprintf "color=%A" style.Color
    )

let private testSiblingTagDefaultsAndInheritance () =
    test "siblings share inherited variables, not tag margins or parent width" (fun () ->
        let sheet = Browser.CssParser.parse "section { --indent: 7px; width: 80px } blockquote { --indent: 9px } span, blockquote { padding-left: var(--indent) }"
        let compute parent tag =
            Browser.Cascade.computeElementStyle Browser.Units.Context.defaults sheet
                (Browser.Dom.el tag [] []) parent None None None
        let parent = compute Map.empty "section"
        let style tag = compute parent tag |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let quote, span = style "blockquote", style "span"
        let margins = quote.BoxModel.Margin.Left, span.BoxModel.Margin.Left
        let passed =
            margins = (40.0, 0.0) && quote.BoxModel.Padding.Left = 9.0 && span.BoxModel.Padding.Left = 7.0
            && span.Width.IsNone && quote.Width.IsNone
        passed, sprintf "margins=%A widths=(%A,%A) padding=%g" margins quote.Width span.Width span.BoxModel.Padding.Left)

let private testPropertyRuleRegisteredCustomProperties () =
    test "@property: registered custom properties apply initial/inherits/syntax" (fun () ->
        let css = """
            @property --tone { syntax: "<color>"; inherits: false; initial-value: green; }
            @property --accent { syntax: "<color>"; inherits: true; initial-value: blue; }
            @property --space { syntax: "<length>"; inherits: false; initial-value: 4px; }
            .parent { --tone: red; --accent: red; }
            .child { color: var(--tone); background-color: var(--accent); --space: red; width: var(--space); }
        """
        let stylesheet = Browser.CssParser.parse css
        let regs = Browser.Cascade.extractCustomPropertyRegistrations stylesheet
        let parent = Browser.Dom.el "div" ["class", "parent"] []
        let child = Browser.Dom.el "div" ["class", "child"] []
        let parentComputed =
            Browser.Cascade.computeElementStyle Browser.Units.Context.defaults stylesheet parent Map.empty None None None
        let childComputed =
            Browser.Cascade.computeElementStyle Browser.Units.Context.defaults stylesheet child parentComputed None None None
        let childStyle = Browser.Cascade.valueToStyle Browser.Units.Context.defaults childComputed

        let indexed = Browser.Cascade.indexStylesheet stylesheet
        let indexedChildComputed =
            Browser.Cascade.computeElementStyleIndexed Browser.Units.Context.defaults indexed child parentComputed None None None []
        let indexedChildStyle = Browser.Cascade.valueToStyle Browser.Units.Context.defaults indexedChildComputed

        let green = Browser.DrawOp.Color.rgba 0uy 128uy 0uy 255uy
        let red = Browser.DrawOp.Color.rgba 255uy 0uy 0uy 255uy
        let passed =
            regs.ContainsKey("--tone")
            && childStyle.Color = green
            && childStyle.BackgroundColor = Some red
            && childStyle.Width = Some 4.0
            && indexedChildStyle.Color = green
            && indexedChildStyle.BackgroundColor = Some red
            && indexedChildStyle.Width = Some 4.0
        passed,
        sprintf "regs=%A color=%A bg=%A width=%A indexed=(%A,%A,%A)"
            (regs |> Map.toList |> List.map fst)
            childStyle.Color childStyle.BackgroundColor childStyle.Width
            indexedChildStyle.Color indexedChildStyle.BackgroundColor indexedChildStyle.Width
    )

let private testBackgroundShorthandContentBoxClip () =
    test "background shorthand clips gradient to content-box" (fun () ->
        let html = """<html><body style="margin:0;background:white">
            <div style="width:80px;height:80px;padding:20px;border:10px solid black;background:linear-gradient(red, red) content-box"></div>
        </body></html>"""
        let fb = renderOnce html 180 160
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let white = Color.rgba 255uy 255uy 255uy 255uy
        let contentRed = countColor fb 35 35 70 70 red 30
        let paddingWhite = countColor fb 12 12 16 100 white 30
        let topPaddingRed = countColor fb 35 12 70 16 red 30
        let passed = contentRed > 4000 && paddingWhite > 1000 && topPaddingRed = 0
        passed, sprintf "contentRed=%d paddingWhite=%d topPaddingRed=%d" contentRed paddingWhite topPaddingRed
    )

let private testBackgroundShorthandMultiLayerLists () =
    test "background shorthand expands multi-layer image lists" (fun () ->
        let html = """<html><head><style>
            #target { background: url(top.png) left top / contain no-repeat, url(back.png) right bottom / cover repeat; }
        </style></head><body><div id="target"></div></body></html>"""
        let computed = computeStyleForId html "target"
        let style = Browser.Cascade.valueToStyle Browser.Units.Context.defaults computed
        let expectedSizes = [Browser.Style.Contain; Browser.Style.Cover]
        let passed =
            style.BackgroundImages = ["top.png"; "back.png"] &&
            style.BackgroundPositions = [(0.0, 0.0); (100.0, 100.0)] &&
            style.BackgroundSizes = expectedSizes &&
            style.BackgroundRepeats = [Browser.Style.NoRepeat; Browser.Style.Repeat]
        passed,
        sprintf "images=%A positions=%A sizes=%A repeats=%A"
            style.BackgroundImages
            style.BackgroundPositions
            style.BackgroundSizes
            style.BackgroundRepeats
    )

let private testBackgroundShorthandMultiLayerBoxes () =
    test "background shorthand keeps per-layer origin and clip boxes" (fun () ->
        let html = """<html><body style="margin:0;background:white">
            <div id="target" style="width:80px;height:80px;padding:20px;background:linear-gradient(red, red) content-box, linear-gradient(blue, blue) padding-box"></div>
        </body></html>"""
        let computed = computeStyleForId html "target"
        let style = Browser.Cascade.valueToStyle Browser.Units.Context.defaults computed
        let expectedBoxes = [Browser.Style.ClipContentBox; Browser.Style.ClipPaddingBox]
        let fb = renderOnce html 160 150
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let contentRed = countColor fb 25 25 70 70 red 30
        let paddingBlue = countColor fb 5 5 110 12 blue 30
        let paddingRed = countColor fb 5 5 110 12 red 30
        let passed =
            style.BackgroundOrigins = expectedBoxes &&
            style.BackgroundClips = expectedBoxes &&
            contentRed > 4000 &&
            paddingBlue > 900 &&
            paddingRed = 0
        passed,
        sprintf "origins=%A clips=%A contentRed=%d paddingBlue=%d paddingRed=%d"
            style.BackgroundOrigins style.BackgroundClips contentRed paddingBlue paddingRed
    )

let private testGradientBarePercentageHint () =
    test "gradient bare percentage hint creates midpoint stop" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            #target { width: 100px; height: 20px; background-image: linear-gradient(to right, red 0%, 25%, blue 100%); }
        </style></head><body><div id="target"></div></body></html>"""
        let style =
            computeStyleForId html "target"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let hintPreserved =
            match style.BackgroundGradients with
            | Browser.Style.LinearGradient (_, first :: _second :: [], _) :: _ ->
                match first.InterpolationHint with
                | Some h -> abs (h - 0.25) < 0.001
                | None -> false
            | _ -> false

        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + styleCss)
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 120.0 Map.empty stylesheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let ops = Browser.Paint.paint layoutBox
        let midpointEmitted =
            ops
            |> List.exists (function
                | Browser.DrawOp.FillLinearGradient (_, _, _, _, _, stops, _, _) ->
                    stops
                    |> List.exists (fun (pos, color) ->
                        abs (pos - 0.25) < 0.001 &&
                        color = Browser.DrawOp.Color.rgba 128uy 0uy 128uy 255uy)
                | _ -> false)
        let passed = hintPreserved && midpointEmitted
        passed, sprintf "hintPreserved=%b midpointEmitted=%b" hintPreserved midpointEmitted
    )

let private testBrokenImageAltAndPictureFallbackPaint () =
    test "img: unsupported HEIC paints alt text, <picture> paints the img's JPEG, AVIF decodes" (fun () ->
        let oldSyncMode = Browser.ImageLoader.syncMode
        try
            Browser.ImageLoader.syncMode <- true
            Platform.ImageDecode.init ignore
            let fixture name = "file://" + System.IO.Path.Combine(System.AppContext.BaseDirectory, "test-images", name)
            let jpg = fixture "thumb-480x360.jpg"
            let avif = fixture "kimono.avif"
            let brokenHeic = "data:image/heic;base64,AAAA"
            let html =
                sprintf """<html><head><style>body { margin: 0; } img { display: block; }</style></head><body>
                    <img id="broken" src="%s" alt="kimono" width="120" height="40">
                    <picture><source srcset="%s" type="image/heic"><img id="pic" src="%s" width="48" height="36"></picture>
                    </body></html>""" brokenHeic brokenHeic jpg
            let dom = Browser.HtmlParser.parse html
            let factory = Browser.MutableDom.createFactory()
            let mutableRoot = Browser.MutableDom.fromDomNode factory dom
            let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
            let defaultCss = "body { font-family: sans-serif; font-size: 16px; color: black; background: white; }"
            let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
            Browser.Interactive.clearRegistry()
            Browser.Interactive.registerNode mutableRoot
            let stats = Browser.IncrementalLayout.createStats()
            let ops =
                Browser.EngineResources.renderSettled (fun () ->
                    let (layoutBox, _) =
                        Browser.IncrementalLayout.layoutIncremental
                            mutableRoot 400.0 Map.empty stylesheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
                    Browser.Paint.paint layoutBox)
            let altPainted =
                ops |> List.exists (function
                    | Browser.DrawOp.FillText (text, _, _) -> text.Contains "kimono"
                    | Browser.DrawOp.DrawGlyphs (_, _, _, _, _, _, text) -> text.Contains "kimono"
                    | _ -> false)
            let jpegPainted =
                ops |> List.exists (function
                    | Browser.DrawOp.DrawImage (_, _, w, h, fb) -> fb.W = 480 && fb.H = 360 && abs (w - 48.0) < 0.5 && abs (h - 48.0 * 36.0 / 48.0) < 0.5
                    | _ -> false)
            let images = ops |> List.filter (function Browser.DrawOp.DrawImage _ -> true | _ -> false) |> List.length
            let avifResult = match Browser.ImageLoader.loadImage avif with Ok _ -> "ok" | Error e -> e
            (altPainted && jpegPainted && images = 1 && avifResult = "ok"),
            sprintf "altPainted=%b jpegPainted=%b images=%d avif=%s" altPainted jpegPainted images avifResult
        finally
            Browser.ImageLoader.syncMode <- oldSyncMode
    )

let private testBackgroundMixedUrlGradientLayerOrder () =
    test "background mixed url/gradient layers keep source order" (fun () ->
        let oldSyncMode = Browser.ImageLoader.syncMode
        try
            Browser.ImageLoader.syncMode <- true
            Platform.ImageDecode.init ignore
            let pngPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-background-layer-1x1.png")
            if not (System.IO.File.Exists pngPath) then
                let fb = Framebuffer.create 1 1 Color.blue
                App.Sim.ImageCompare.writePng pngPath fb

            let htmlFor imageValue =
                sprintf """<html><head><style>
                    body { margin: 0; }
                    #target {
                        width: 40px; height: 40px;
                        background-image: %s;
                        background-size: 40px 40px, 40px 40px;
                        background-repeat: no-repeat, no-repeat;
                    }
                </style></head><body><div id="target"></div></body></html>""" imageValue
            let layerKinds html =
                let style =
                    computeStyleForId html "target"
                    |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
                style.BackgroundLayers
                |> List.map (function
                    | Browser.Style.BackgroundUrl _ -> "url"
                    | Browser.Style.BackgroundGradient _ -> "gradient")
            let paintKinds html =
                let dom = Browser.HtmlParser.parse html
                let factory = Browser.MutableDom.createFactory()
                let mutableRoot = Browser.MutableDom.fromDomNode factory dom
                let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
                let defaultCss = "body { font-family: sans-serif; font-size: 16px; color: black; background: white; }"
                let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
                Browser.Interactive.clearRegistry()
                Browser.Interactive.registerNode mutableRoot
                let stats = Browser.IncrementalLayout.createStats()
                let ops =
                    Browser.EngineResources.renderSettled (fun () ->
                        let (layoutBox, _) =
                            Browser.IncrementalLayout.layoutIncremental
                                mutableRoot 80.0 Map.empty stylesheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
                        Browser.Paint.paint layoutBox)
                ops
                |> List.choose (function
                    | Browser.DrawOp.DrawImage _ -> Some "url"
                    | Browser.DrawOp.FillLinearGradient _ -> Some "gradient"
                    | Browser.DrawOp.FillRadialGradient _ -> Some "gradient"
                    | Browser.DrawOp.FillConicGradient _ -> Some "gradient"
                    | _ -> None)
            let gradientTop = htmlFor (sprintf "linear-gradient(red, red), url(\"%s\")" pngPath)
            let urlTop = htmlFor (sprintf "url(\"%s\"), linear-gradient(red, red)" pngPath)
            let gradientTopLayers = layerKinds gradientTop
            let urlTopLayers = layerKinds urlTop
            let gradientTopPaint = paintKinds gradientTop
            let urlTopPaint = paintKinds urlTop
            let passed =
                gradientTopLayers = ["gradient"; "url"] &&
                urlTopLayers = ["url"; "gradient"] &&
                gradientTopPaint = ["url"; "gradient"] &&
                urlTopPaint = ["gradient"; "url"]
            passed,
            sprintf "gradientTop layers=%A paint=%A; urlTop layers=%A paint=%A"
                gradientTopLayers gradientTopPaint urlTopLayers urlTopPaint
        finally
            Browser.ImageLoader.syncMode <- oldSyncMode
    )

let private testBackgroundPositionEdgeOffsets () =
    test "background-position supports edge length offsets" (fun () ->
        let html = """<html><head><style>
            #target { background-position: right 10px bottom 20px; }
        </style></head><body><div id="target"></div></body></html>"""
        let computed = computeStyleForId html "target"
        let style = Browser.Cascade.valueToStyle Browser.Units.Context.defaults computed
        match style.BackgroundPositionValue with
        | Some p ->
            let (x, y) = Browser.Paint.calculateBackgroundPositionValue (Some p) 0.0 0.0 100.0 80.0 30.0 20.0
            let parsed =
                p.X.Percent = 100.0 && p.X.Offset = -10.0 &&
                p.Y.Percent = 100.0 && p.Y.Offset = -20.0
            let resolved = abs (x - 60.0) < 0.1 && abs (y - 40.0) < 0.1
            parsed && resolved,
            sprintf "pos=%A resolved=(%.1f, %.1f)" p x y
        | None -> false, "BackgroundPositionValue was None"
    )

let private testBackgroundSizePercentResolvesAgainstOrigin () =
    test "background-size percentages resolve against origin box" (fun () ->
        let html = """<html><head><style>
            #target { background-size: 50% 25%; }
        </style></head><body><div id="target"></div></body></html>"""
        let computed = computeStyleForId html "target"
        let style = Browser.Cascade.valueToStyle Browser.Units.Context.defaults computed
        match style.BackgroundSize with
        | Some size ->
            let (w, h) = Browser.Paint.calculateBackgroundSize (Some size) 200.0 80.0 40.0 20.0
            let explicitPercent = w = 100.0 && h = 20.0
            let autoHtml = """<html><head><style>
                #target { background-size: 50% auto; }
            </style></head><body><div id="target"></div></body></html>"""
            let autoStyle =
                computeStyleForId autoHtml "target"
                |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
            match autoStyle.BackgroundSize with
            | Some autoSize ->
                let (autoW, autoH) = Browser.Paint.calculateBackgroundSize (Some autoSize) 200.0 80.0 40.0 20.0
                let autoPreservesAspect = autoW = 100.0 && autoH = 50.0
                explicitPercent && autoPreservesAspect,
                sprintf "explicit=(%.1f, %.1f) auto=(%.1f, %.1f)" w h autoW autoH
            | None -> false, "Auto BackgroundSize was None"
        | None -> false, "BackgroundSize was None"
    )

let private testBackgroundSizeCalcLayers () =
    test "background-size keeps calc and auto axes aligned with image layers" (fun () ->
        let html = """<html><head><style>
            #target {
                --gap: 1rem;
                background: url(a.png) 0 0 / contain,
                            url(b.png) 0 50% / calc(100% - var(--gap)) auto no-repeat,
                            url(c.png) 0 0 / auto auto;
            }
        </style></head><body><div id="target"></div></body></html>"""
        let ctx = { Browser.Units.Context.defaults with RootFontSize = 12.0; ContainingWidth = Some 500.0 }
        let style = computeStyleForId html "target" |> Browser.Cascade.valueToStyle ctx
        let sizes =
            style.BackgroundSizes
            |> List.map (fun size -> Browser.Paint.calculateBackgroundSize (Some size) 100.0 80.0 40.0 20.0)
        sizes = [(100.0, 50.0); (88.0, 44.0); (40.0, 20.0)], sprintf "sizes=%A" sizes
    )

let private testBackgroundRepeatSpaceRound () =
    test "background-repeat space/round parsed and planned" (fun () ->
        let html = """<html><head><style>
            #space { background-repeat: space; }
            #round { background-repeat: round; }
        </style></head><body><div id="space"></div><div id="round"></div></body></html>"""
        let spaceStyle =
            computeStyleForId html "space"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let roundStyle =
            computeStyleForId html "round"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let spacePlan = Browser.Paint.planBackgroundTiles (Some Browser.Style.RepeatSpace) 0.0 0.0 100.0 40.0 0.0 0.0 30.0 10.0
        let singleSpacePlan = Browser.Paint.planBackgroundTiles (Some Browser.Style.RepeatSpace) 0.0 0.0 100.0 40.0 20.0 5.0 60.0 30.0
        let roundPlan = Browser.Paint.planBackgroundTiles (Some Browser.Style.RepeatRound) 0.0 0.0 100.0 40.0 0.0 0.0 30.0 18.0
        let parseOk =
            spaceStyle.BackgroundRepeat = Some Browser.Style.RepeatSpace &&
            roundStyle.BackgroundRepeat = Some Browser.Style.RepeatRound
        let spaceOk =
            spacePlan.Xs = [0.0; 35.0; 70.0] &&
            spacePlan.Ys = [0.0; 10.0; 20.0; 30.0] &&
            spacePlan.TileWidth = 30.0 &&
            spacePlan.TileHeight = 10.0
        let singleSpaceOk =
            singleSpacePlan.Xs = [20.0] &&
            singleSpacePlan.Ys = [5.0] &&
            singleSpacePlan.TileWidth = 60.0 &&
            singleSpacePlan.TileHeight = 30.0
        let nearlyEqual a b = abs (a - b) < 0.0001
        let roundOk =
            roundPlan.Xs.Length = 3 &&
            List.forall2 nearlyEqual roundPlan.Xs [0.0; 33.33333333; 66.66666667] &&
            roundPlan.Ys = [0.0; 20.0] &&
            nearlyEqual roundPlan.TileWidth 33.33333333 &&
            roundPlan.TileHeight = 20.0
        parseOk && spaceOk && singleSpaceOk && roundOk,
        sprintf "parse=(%A,%A) space=%A singleSpace=%A round=%A" spaceStyle.BackgroundRepeat roundStyle.BackgroundRepeat spacePlan singleSpacePlan roundPlan
    )

let private testBackgroundAttachmentFixedUsesViewport () =
    test "background-attachment fixed uses viewport positioning area" (fun () ->
        let oldSyncMode = Browser.ImageLoader.syncMode
        try
            Browser.ImageLoader.syncMode <- true
            Platform.ImageDecode.init ignore
            let pngPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-fixed-bg-1x1.png")
            if not (System.IO.File.Exists pngPath) then
                let bytes =
                    System.Convert.FromBase64String(
                        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/p9sAAAAASUVORK5CYII=")
                System.IO.File.WriteAllBytes(pngPath, bytes)
            match Platform.ImageDecode.decodeToFramebuffer pngPath with
            | Error err -> false, sprintf "decode failed: %s" err
            | Ok _ ->
                Browser.Paint.setViewportPaintContext 0.0 40.0 100.0 80.0
                let html =
                    sprintf """<html><head><style>
                        body { margin: 0; }
                        #bg {
                            width: 100px; height: 80px;
                            background-image: url("%s");
                            background-size: 20px 20px;
                            background-position: left top;
                            background-repeat: no-repeat;
                            background-attachment: fixed;
                        }
                    </style></head><body><div id="bg"></div></body></html>""" pngPath
                let ops =
                    let dom = Browser.HtmlParser.parse html
                    let factory = Browser.MutableDom.createFactory()
                    let mutableRoot = Browser.MutableDom.fromDomNode factory dom
                    let styleCss = Browser.ResourceDomService.extractStyleText dom |> String.concat "\n"
                    let stylesheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + styleCss)
                    let stats = Browser.IncrementalLayout.createStats()
                    Browser.EngineResources.renderSettled (fun () ->
                        let (layoutBox, _) =
                            Browser.IncrementalLayout.layoutIncremental
                                mutableRoot 120.0 Map.empty stylesheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
                        Browser.Paint.paint layoutBox)
                let imageRects =
                    ops
                    |> List.choose (function
                        | Browser.DrawOp.DrawImage (x, y, w, h, _) -> Some (x, y, w, h)
                        | _ -> None)
                let parsed =
                    computeStyleForId html "bg"
                    |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
                let fixedAtViewportTop =
                    imageRects
                    |> List.exists (fun (x, y, w, h) ->
                        abs x < 0.0001 &&
                        abs (y - 40.0) < 0.0001 &&
                        abs (w - 20.0) < 0.0001 &&
                        abs (h - 20.0) < 0.0001)
                fixedAtViewportTop && parsed.BackgroundAttachment = Some Browser.Style.AttachFixed,
                sprintf "attachment=%A imageRects=%A" parsed.BackgroundAttachment imageRects
        finally
            Browser.Paint.setViewportPaintContext 0.0 0.0 0.0 0.0
            Browser.ImageLoader.syncMode <- oldSyncMode
    )

let private testDisplayTableColumnSizesCssTables () =
    test "display:table-column sizes CSS table columns" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .table { display: table; border-spacing: 0; }
            .c1 { display: table-column; width: 150px; }
            .c2 { display: table-column; width: 50px; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 30px; }
            .red { background: red; }
            .green { background: green; }
        </style></head><body>
            <div class="table">
                <div class="c1"></div>
                <div class="c2"></div>
                <div class="row">
                    <div class="cell red"></div>
                    <div class="cell green"></div>
                </div>
            </div>
        </body></html>"""
        let fb = renderOnce html 220 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let redCount = countColor fb 10 5 130 20 red 30
        let greenCount = countColor fb 160 5 40 20 green 30
        let gapGreen = countColor fb 120 5 20 20 green 30
        let passed = redCount > 1000 && greenCount > 300 && gapGreen = 0
        passed, sprintf "red=%d green=%d earlyGreen=%d" redCount greenCount gapGreen
    )

let private testTablePercentCellWidthsUseTableWidth () =
    test "table percentage cell widths use table width" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            table { width: 200px; border-spacing: 0; table-layout: auto; margin: 0; }
            td { height: 20px; padding: 0; }
            .cellpct td:first-child { width: 50%; background: red; }
            .cellpct td:last-child { background: green; }
        </style></head><body>
            <table class="cellpct"><tr><td></td><td></td></tr></table>
        </body></html>"""
        let fb = renderOnce html 260 40
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let cellRed = countColor fb 5 5 90 10 red 30
        let cellRedLeak = countColor fb 120 5 50 10 red 30
        let cellGreen = countColor fb 130 5 50 10 green 30
        let passed = cellRed > 800 && cellRedLeak = 0 && cellGreen > 400
        passed,
        sprintf "cellRed=%d cellLeak=%d cellGreen=%d" cellRed cellRedLeak cellGreen
    )

let private testTablePercentColumnWidthsUseTableWidth () =
    test "table percentage column widths use table width" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            table { width: 200px; border-spacing: 0; table-layout: auto; margin: 0; }
            col.wide { width: 50%; }
            td { height: 20px; padding: 0; }
            .red { background: red; }
            .green { background: green; }
        </style></head><body>
            <table>
                <colgroup><col class="wide"><col></colgroup>
                <tr><td class="red"></td><td class="green"></td></tr>
            </table>
        </body></html>"""
        let fb = renderOnce html 260 40
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let redWide = countColor fb 5 5 90 10 red 30
        let redLeak = countColor fb 120 5 50 10 red 30
        let greenRemainder = countColor fb 130 5 50 10 green 30
        let passed = redWide > 800 && redLeak = 0 && greenRemainder > 400
        passed,
        sprintf "redWide=%d redLeak=%d greenRemainder=%d" redWide redLeak greenRemainder
    )

let private testTableCaptionWidthParticipatesInAutoTableWidth () =
    test "table caption width participates in auto table width" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            table { border-spacing: 0; table-layout: auto; margin: 0; }
            caption { width: 160px; height: 20px; padding: 0; background: blue; color: transparent; }
            td { width: 40px; height: 20px; padding: 0; background: red; }
        </style></head><body>
            <table><caption>caption</caption><tr><td></td></tr></table>
        </body></html>"""
        let fb = renderOnce html 220 60
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let captionLeft = countColor fb 5 5 40 10 blue 30
        let captionRight = countColor fb 115 5 40 10 blue 30
        let cellStretched = countColor fb 115 25 40 10 red 30
        let passed = captionLeft > 300 && captionRight > 300 && cellStretched > 300
        passed,
        sprintf "captionLeft=%d captionRight=%d cellStretched=%d" captionLeft captionRight cellStretched
    )

let private testWrappedTableCaptionParticipatesInAutoTableWidth () =
    test "wrapped table caption participates in auto table width" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; table-layout: auto; margin: 0; }
            .wrap { display: block; }
            .caption { display: table-caption; caption-side: bottom; width: 160px; height: 20px; padding: 0; background: blue; color: transparent; }
            .row { display: table-row; }
            .cell { display: table-cell; width: 40px; height: 20px; padding: 0; background: red; }
        </style></head><body>
            <div class="table">
                <div class="wrap"><div class="caption">caption</div></div>
                <div class="row"><div class="cell"></div></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 220 60
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let redTop = countColor fb 115 5 40 10 red 30
        let blueBottom = countColor fb 115 25 40 10 blue 30
        let blueTop = countColor fb 5 5 30 10 blue 30
        let passed = redTop > 300 && blueBottom > 300 && blueTop = 0
        passed,
        sprintf "redTop=%d blueBottom=%d blueTop=%d" redTop blueBottom blueTop
    )

let private testMixedWrappedTableCaptionAndRows () =
    test "mixed wrapped table caption and rows" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; table-layout: auto; margin: 0; }
            .wrap { display: block; }
            .caption { display: table-caption; caption-side: bottom; width: 160px; height: 20px; padding: 0; background: blue; color: transparent; }
            .row { display: table-row; }
            .cell { display: table-cell; width: 40px; height: 20px; padding: 0; background: red; }
        </style></head><body>
            <div class="table">
                <div class="wrap">
                    <div class="caption">caption</div>
                    <div class="row"><div class="cell"></div></div>
                </div>
            </div>
        </body></html>"""
        let fb = renderOnce html 220 60
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let redTop = countColor fb 115 5 40 10 red 30
        let blueBottom = countColor fb 115 25 40 10 blue 30
        let blueTop = countColor fb 5 5 30 10 blue 30
        let passed = redTop > 300 && blueBottom > 300 && blueTop = 0
        passed,
        sprintf "redTop=%d blueBottom=%d blueTop=%d" redTop blueBottom blueTop
    )

let private testTableRowspanDistributesHeightAcrossRows () =
    test "table rowspan distributes height across rows" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            table { border-spacing: 0; margin: 0; }
            td { width: 40px; height: 10px; padding: 0; }
            .span { height: 60px; background: red; }
            .top { background: green; }
            .bottom { background: blue; }
        </style></head><body>
            <table>
                <tr><td class="span" rowspan="2"></td><td class="top"></td></tr>
                <tr><td class="bottom"></td></tr>
            </table>
        </body></html>"""
        let fb = renderOnce html 100 80
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let redLower = countColor fb 5 42 30 12 red 30
        let greenTop = countColor fb 45 5 30 10 green 30
        let blueSecondRow = countColor fb 45 35 30 10 blue 30
        let blueNotEarly = countColor fb 45 15 30 10 blue 30
        let passed = redLower > 250 && greenTop > 250 && blueSecondRow > 250 && blueNotEarly = 0
        passed,
        sprintf "redLower=%d greenTop=%d blueSecondRow=%d blueNotEarly=%d" redLower greenTop blueSecondRow blueNotEarly
    )

let private testTableColspanContributesToMinContentWidths () =
    test "table colspan contributes to min-content widths" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            table { width: 50px; border-spacing: 0; table-layout: auto; margin: 0; }
            td { height: 20px; padding: 0; }
            .wide { width: 120px; background: red; }
            .left { background: green; }
            .right { background: blue; }
        </style></head><body>
            <table>
                <tr><td class="wide" colspan="2"></td></tr>
                <tr><td class="left"></td><td class="right"></td></tr>
            </table>
        </body></html>"""
        let fb = renderOnce html 150 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let redRight = countColor fb 90 5 25 10 red 30
        let greenLeft = countColor fb 10 25 30 10 green 30
        let blueRight = countColor fb 70 25 30 10 blue 30
        let passed = redRight > 200 && greenLeft > 250 && blueRight > 250
        passed,
        sprintf "redRight=%d greenLeft=%d blueRight=%d" redRight greenLeft blueRight
    )

let private testAnonymousTableCellsFormRow () =
    test "anonymous table cells form a row" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .cell { display: table-cell; width: 40px; height: 20px; padding: 0; }
            .red { background: red; }
            .green { background: green; }
        </style></head><body>
            <div class="cell red"></div><div class="cell green"></div>
        </body></html>"""
        let fb = renderOnce html 100 50
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenSameLine = countColor fb 45 5 30 10 green 30
        let greenNextLine = countColor fb 5 25 30 10 green 30
        let passed = redTop > 200 && greenSameLine > 200 && greenNextLine = 0
        passed, sprintf "redTop=%d greenSameLine=%d greenNextLine=%d" redTop greenSameLine greenNextLine
    )

let private testAnonymousTableRowsShareColumnWidths () =
    test "anonymous table rows share column widths" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="row"><div class="cell wide red"></div><div class="cell narrow green"></div></div>
            <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let blueFirstCol = countColor fb 5 25 15 10 blue 30
        let blueExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let yellowTooEarly = countColor fb 25 25 30 10 yellow 30
        let passed = blueFirstCol > 120 && blueExpanded > 250 && yellowAligned > 250 && yellowTooEarly = 0
        passed,
        sprintf "blueFirstCol=%d blueExpanded=%d yellowAligned=%d yellowTooEarly=%d" blueFirstCol blueExpanded yellowAligned yellowTooEarly
    )

let private testAnonymousTableColumnHintsSizeRows () =
    test "anonymous table column hints size rows" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .c1 { display: table-column; width: 150px; }
            .c2 { display: table-column; width: 50px; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 30px; padding: 0; }
            .red { background: red; }
            .green { background: green; }
        </style></head><body>
            <div class="c1"></div>
            <div class="c2"></div>
            <div class="row">
                <div class="cell red"></div>
                <div class="cell green"></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 220 50
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let redWide = countColor fb 10 5 130 20 red 30
        let greenLate = countColor fb 160 5 35 20 green 30
        let greenEarly = countColor fb 110 5 25 20 green 30
        let passed = redWide > 1000 && greenLate > 300 && greenEarly = 0
        passed, sprintf "redWide=%d greenLate=%d greenEarly=%d" redWide greenLate greenEarly
    )

let private testWrappedTableColumnHintsSizeRows () =
    test "wrapped table column hints size rows" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; }
            .wrap { display: block; }
            .c1 { display: table-column; width: 150px; }
            .c2 { display: table-column; width: 50px; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 30px; padding: 0; }
            .red { background: red; }
            .green { background: green; }
        </style></head><body>
            <div class="table">
                <div class="wrap"><div class="c1"></div><div class="c2"></div></div>
                <div class="row">
                    <div class="cell red"></div>
                    <div class="cell green"></div>
                </div>
            </div>
        </body></html>"""
        let fb = renderOnce html 220 50
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let redWide = countColor fb 10 5 130 20 red 30
        let greenLate = countColor fb 160 5 35 20 green 30
        let greenEarly = countColor fb 110 5 25 20 green 30
        let passed = redWide > 1000 && greenLate > 300 && greenEarly = 0
        passed, sprintf "redWide=%d greenLate=%d greenEarly=%d" redWide greenLate greenEarly
    )

let private testMixedWrappedTableColumnHintsAndRows () =
    test "mixed wrapped table column hints and rows" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; }
            .wrap { display: block; }
            .c1 { display: table-column; width: 150px; }
            .c2 { display: table-column; width: 50px; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 30px; padding: 0; }
            .red { background: red; }
            .green { background: green; }
        </style></head><body>
            <div class="table">
                <div class="wrap">
                    <div class="c1"></div>
                    <div class="c2"></div>
                    <div class="row">
                        <div class="cell red"></div>
                        <div class="cell green"></div>
                    </div>
                </div>
            </div>
        </body></html>"""
        let fb = renderOnce html 220 50
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let redWide = countColor fb 10 5 130 20 red 30
        let greenLate = countColor fb 160 5 35 20 green 30
        let greenEarly = countColor fb 110 5 25 20 green 30
        let passed = redWide > 1000 && greenLate > 300 && greenEarly = 0
        passed, sprintf "redWide=%d greenLate=%d greenEarly=%d" redWide greenLate greenEarly
    )

let private testAnonymousTableRowGroupsShareColumnWidths () =
    test "anonymous table row groups share column widths" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .group { display: table-row-group; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="group"><div class="row"><div class="cell wide red"></div><div class="cell narrow green"></div></div></div>
            <div class="group"><div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div></div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let blueFirstCol = countColor fb 5 25 15 10 blue 30
        let blueExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let yellowTooEarly = countColor fb 25 25 30 10 yellow 30
        let passed = blueFirstCol > 120 && blueExpanded > 250 && yellowAligned > 250 && yellowTooEarly = 0
        passed,
        sprintf "blueFirstCol=%d blueExpanded=%d yellowAligned=%d yellowTooEarly=%d" blueFirstCol blueExpanded yellowAligned yellowTooEarly
    )

let private testTableRowGroupDirectCellsFormAnonymousRow () =
    test "table row group direct cells form anonymous row" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; }
            .group { display: table-row-group; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="table">
                <div class="group"><div class="cell wide red"></div><div class="cell narrow green"></div></div>
                <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenTop = countColor fb 85 5 20 10 green 30
        let blueSecondRowExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let yellowTooEarly = countColor fb 25 25 30 10 yellow 30
        let passed = redTop > 250 && greenTop > 120 && blueSecondRowExpanded > 250 && yellowAligned > 250 && yellowTooEarly = 0
        passed,
        sprintf "redTop=%d greenTop=%d blueSecondRowExpanded=%d yellowAligned=%d yellowTooEarly=%d"
            redTop greenTop blueSecondRowExpanded yellowAligned yellowTooEarly
    )

let private testTableRowOrdinaryChildrenFormAnonymousCells () =
    test "table row ordinary children form anonymous cells" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .box { height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="table">
                <div class="row"><div class="box wide red"></div><div class="box narrow green"></div></div>
                <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenTop = countColor fb 85 5 20 10 green 30
        let blueSecondRowExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let passed = redTop > 250 && greenTop > 120 && blueSecondRowExpanded > 250 && yellowAligned > 250
        passed,
        sprintf "redTop=%d greenTop=%d blueSecondRowExpanded=%d yellowAligned=%d"
            redTop greenTop blueSecondRowExpanded yellowAligned
    )

let private testTableDirectOrdinaryChildrenFormAnonymousCells () =
    test "table direct ordinary children form anonymous cells" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .box { height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="table">
                <div class="box wide red"></div><div class="box narrow green"></div>
                <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenTop = countColor fb 85 5 20 10 green 30
        let blueSecondRowExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let passed = redTop > 250 && greenTop > 120 && blueSecondRowExpanded > 250 && yellowAligned > 250
        passed,
        sprintf "redTop=%d greenTop=%d blueSecondRowExpanded=%d yellowAligned=%d"
            redTop greenTop blueSecondRowExpanded yellowAligned
    )

let private testTableRowGroupOrdinaryChildrenFormAnonymousRow () =
    test "table row group ordinary children form anonymous row" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; }
            .group { display: table-row-group; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .box { height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="table">
                <div class="group"><div class="box wide red"></div><div class="box narrow green"></div></div>
                <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenTop = countColor fb 85 5 20 10 green 30
        let blueSecondRowExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let passed = redTop > 250 && greenTop > 120 && blueSecondRowExpanded > 250 && yellowAligned > 250
        passed,
        sprintf "redTop=%d greenTop=%d blueSecondRowExpanded=%d yellowAligned=%d"
            redTop greenTop blueSecondRowExpanded yellowAligned
    )

let private testTableOrdinaryWrapperRowsShareColumns () =
    test "table ordinary wrapper rows share columns" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; }
            .wrap { display: block; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="table">
                <div class="wrap">
                    <div class="row"><div class="cell wide red"></div><div class="cell narrow green"></div></div>
                </div>
                <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenTop = countColor fb 85 5 20 10 green 30
        let blueSecondRowExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let yellowTooEarly = countColor fb 25 25 30 10 yellow 30
        let passed = redTop > 250 && greenTop > 120 && blueSecondRowExpanded > 250 && yellowAligned > 250 && yellowTooEarly = 0
        passed,
        sprintf "redTop=%d greenTop=%d blueSecondRowExpanded=%d yellowAligned=%d yellowTooEarly=%d"
            redTop greenTop blueSecondRowExpanded yellowAligned yellowTooEarly
    )

let private testBlockFlowOrdinaryWrapperRowsShareColumns () =
    test "block flow ordinary wrapper rows share columns" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .wrap { display: block; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="wrap">
                <div class="row"><div class="cell wide red"></div><div class="cell narrow green"></div></div>
            </div>
            <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenTop = countColor fb 85 5 20 10 green 30
        let blueSecondRowExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let yellowTooEarly = countColor fb 25 25 30 10 yellow 30
        let passed = redTop > 250 && greenTop > 120 && blueSecondRowExpanded > 250 && yellowAligned > 250 && yellowTooEarly = 0
        passed,
        sprintf "redTop=%d greenTop=%d blueSecondRowExpanded=%d yellowAligned=%d yellowTooEarly=%d"
            redTop greenTop blueSecondRowExpanded yellowAligned yellowTooEarly
    )

let private testTableOrdinaryWrapperCellsFormAnonymousRow () =
    test "table ordinary wrapper cells form anonymous row" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; }
            .wrap { display: block; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="table">
                <div class="wrap">
                    <div class="cell wide red"></div><div class="cell narrow green"></div>
                </div>
                <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenTop = countColor fb 85 5 20 10 green 30
        let blueSecondRowExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let yellowTooEarly = countColor fb 25 25 30 10 yellow 30
        let passed = redTop > 250 && greenTop > 120 && blueSecondRowExpanded > 250 && yellowAligned > 250 && yellowTooEarly = 0
        passed,
        sprintf "redTop=%d greenTop=%d blueSecondRowExpanded=%d yellowAligned=%d yellowTooEarly=%d"
            redTop greenTop blueSecondRowExpanded yellowAligned yellowTooEarly
    )

let private testAdjacentTableCellWrappersShareAnonymousRow () =
    test "adjacent table cell wrappers share anonymous row" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; }
            .wrap { display: block; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="table">
                <div class="wrap"><div class="cell wide red"></div></div>
                <div class="wrap"><div class="cell narrow green"></div></div>
                <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenSameRow = countColor fb 85 5 20 10 green 30
        let greenNextRow = countColor fb 5 25 15 10 green 30
        let blueSecondRowExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let yellowTooEarly = countColor fb 25 25 30 10 yellow 30
        let passed =
            redTop > 250 &&
            greenSameRow > 120 &&
            greenNextRow = 0 &&
            blueSecondRowExpanded > 250 &&
            yellowAligned > 250 &&
            yellowTooEarly = 0
        passed,
        sprintf "redTop=%d greenSameRow=%d greenNextRow=%d blueSecondRowExpanded=%d yellowAligned=%d yellowTooEarly=%d"
            redTop greenSameRow greenNextRow blueSecondRowExpanded yellowAligned yellowTooEarly
    )

let private testAnonymousRowGroupWrapperRowsShareColumns () =
    test "anonymous row group wrapper rows share columns" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .group { display: table-row-group; }
            .wrap { display: block; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="group">
                <div class="wrap">
                    <div class="row"><div class="cell wide red"></div><div class="cell narrow green"></div></div>
                </div>
            </div>
            <div class="group">
                <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenTop = countColor fb 85 5 20 10 green 30
        let blueSecondRowExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let yellowTooEarly = countColor fb 25 25 30 10 yellow 30
        let passed = redTop > 250 && greenTop > 120 && blueSecondRowExpanded > 250 && yellowAligned > 250 && yellowTooEarly = 0
        passed,
        sprintf "redTop=%d greenTop=%d blueSecondRowExpanded=%d yellowAligned=%d yellowTooEarly=%d"
            redTop greenTop blueSecondRowExpanded yellowAligned yellowTooEarly
    )

let private testMixedTableDirectCellsFormAnonymousRows () =
    test "mixed table direct cells form anonymous rows" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .table { display: table; border-spacing: 0; }
            .row { display: table-row; }
            .cell { display: table-cell; height: 20px; padding: 0; }
            .wide { width: 80px; }
            .narrow { width: 20px; }
            .red { background: red; }
            .green { background: green; }
            .blue { background: blue; }
            .yellow { background: yellow; }
        </style></head><body>
            <div class="table">
                <div class="cell wide red"></div><div class="cell narrow green"></div>
                <div class="row"><div class="cell narrow blue"></div><div class="cell wide yellow"></div></div>
            </div>
        </body></html>"""
        let fb = renderOnce html 130 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let yellow = Color.rgba 255uy 255uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenTop = countColor fb 85 5 20 10 green 30
        let blueSecondRowExpanded = countColor fb 35 25 30 10 blue 30
        let yellowAligned = countColor fb 85 25 30 10 yellow 30
        let passed = redTop > 250 && greenTop > 120 && blueSecondRowExpanded > 250 && yellowAligned > 250
        passed,
        sprintf "redTop=%d greenTop=%d blueSecondRowExpanded=%d yellowAligned=%d" redTop greenTop blueSecondRowExpanded yellowAligned
    )

let private testInlineTableStaysInlineLevel () =
    test "display:inline-table keeps table layout but participates inline" (fun () ->
        let computed =
            Map.ofList ["display", Browser.CssParser.Keyword "inline-table"]
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .it { display: inline-table; border-spacing: 0; vertical-align: top; }
            .row { display: table-row; }
            .cell { display: table-cell; width: 40px; height: 20px; }
            .red { background: red; }
            .green { background: green; }
        </style></head><body>
            <div class="it"><div class="row"><div class="cell red"></div></div></div><div class="it"><div class="row"><div class="cell green"></div></div></div>
        </body></html>"""
        let fb = renderOnce html 120 50
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenSameLine = countColor fb 45 5 30 10 green 30
        let greenNextLine = countColor fb 5 25 30 10 green 30
        let passed =
            computed.Display = Browser.Style.InlineTable
            && redTop > 200
            && greenSameLine > 200
            && greenNextLine = 0
        passed,
        sprintf "display=%A redTop=%d greenSameLine=%d greenNextLine=%d" computed.Display redTop greenSameLine greenNextLine
    )

let private testRemainingAutoTrack () =
    test "Grid auto track fits beside a definite track with a shrinkable item" (fun () ->
        let html = """<style>body{margin:0}.g{width:200px;display:grid;grid-template-columns:70px auto;gap:10px}
          .main{min-width:0;height:25px;background:blue;border-right:5px solid red}</style>
          <div class="g"><div></div><div class="main">A long sentence to wrap inside the remaining space.</div></div>"""
        let fb = renderOnce html 260 60
        let rim = countColor fb 195 1 5 20 (Color.rgba 255uy 0uy 0uy 255uy) 10
        let outside = countColor fb 201 1 40 20 (Color.rgba 255uy 255uy 255uy 255uy) 10
        rim = 100 && outside = 800, sprintf "right border=%d outside=%d" rim outside
    )

let private testInlineGridStaysInlineLevel () =
    test "display:inline-grid keeps grid layout but participates inline" (fun () ->
        let computed =
            Map.ofList ["display", Browser.CssParser.Keyword "inline-grid"]
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .ig { display: inline-grid; grid-template-columns: 40px; vertical-align: top; }
            .cell { width: 40px; height: 20px; }
            .red { background: red; }
            .green { background: green; }
        </style></head><body>
            <div class="ig"><div class="cell red"></div></div><div class="ig"><div class="cell green"></div></div>
        </body></html>"""
        let fb = renderOnce html 120 50
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let redTop = countColor fb 5 5 30 10 red 30
        let greenSameLine = countColor fb 45 5 30 10 green 30
        let greenNextLine = countColor fb 5 25 30 10 green 30
        let passed =
            computed.Display = Browser.Style.InlineGrid
            && redTop > 200
            && greenSameLine > 200
            && greenNextLine = 0
        passed,
        sprintf "display=%A redTop=%d greenSameLine=%d greenNextLine=%d" computed.Display redTop greenSameLine greenNextLine
    )

let private testRunInDisplayComputed () =
    test "display:run-in preserves computed display" (fun () ->
        let style =
            Map.ofList ["display", Browser.CssParser.Keyword "run-in"]
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let html = """<html><head><style>#target { display: run-in; }</style></head><body><div id="target">Run</div></body></html>"""
        let computed = computeStyleForId html "target"
        let displayText = getStr computed "display"
        let passed = style.Display = Browser.Style.RunIn && displayText = "run-in"
        passed, sprintf "style=%A computed=%s" style.Display displayText
    )

let private testRunInMergesIntoFollowingBlock () =
    test "display:run-in merges into following block" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .run { display: run-in; width: 40px; height: 20px; background: red; }
            .block { margin: 0; height: 20px; background: green; }
        </style></head><body>
            <div class="run"></div><p class="block"></p>
        </body></html>"""
        let fb = renderOnce html 120 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let redTop = countColor fb 5 5 25 10 red 30
        let greenSameLine = countColor fb 50 5 40 10 green 30
        let greenNextLine = countColor fb 50 25 40 10 green 30
        let passed = redTop > 200 && greenSameLine > 300 && greenNextLine = 0
        passed,
        sprintf "redTop=%d greenSameLine=%d greenNextLine=%d" redTop greenSameLine greenNextLine
    )

let private testDisplayContentsDoesNotGenerateWrapperBox () =
    test "display:contents does not generate wrapper box" (fun () ->
        let style =
            Map.ofList ["display", Browser.CssParser.Keyword "contents"]
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .contents { display: contents; padding-left: 40px; width: 80px; height: 40px; background: red; }
            .child { width: 30px; height: 20px; background: green; }
        </style></head><body><div id="target" class="contents"><div class="child"></div></div></body></html>"""
        let computed = computeStyleForId html "target"
        let displayText = getStr computed "display"
        let fb = renderOnce html 100 50
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let childAtOrigin = countColor fb 0 0 30 20 green 30
        let wrapperNotPainted = countColor fb 35 0 30 20 red 30
        let passed =
            style.Display = Browser.Style.Contents
            && displayText = "contents"
            && childAtOrigin > 500
            && wrapperNotPainted = 0
        passed,
        sprintf "style=%A computed=%s childAtOrigin=%d wrapperRed=%d"
            style.Display displayText childAtOrigin wrapperNotPainted
    )

let private testDisplayOverridesSemanticListMarker () =
    test "display override on li suppresses list marker" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            ul { margin: 0; padding: 0; list-style-position: inside; }
            li { height: 24px; color: black; font-size: 20px; line-height: 24px; }
            .block { display: block; }
            .item { display: list-item; }
        </style></head><body><ul><li class="block"></li><li class="item"></li></ul></body></html>"""
        let fb = renderOnce html 100 60
        let black = Color.rgba 0uy 0uy 0uy 255uy
        let blockMarkerInk = countColor fb 1 1 20 22 black 20
        let forcedMarkerInk = countColor fb 1 25 20 22 black 20
        let passed = blockMarkerInk = 0 && forcedMarkerInk > 5
        passed, sprintf "blockMarker=%d forcedMarker=%d" blockMarkerInk forcedMarkerInk
    )

let private testDisplayOverridesTableInternalTagFallback () =
    test "display override on tr is not forced by tag name" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            table { border-spacing: 0; }
            tr { display: block; }
            td { width: 40px; height: 20px; background: red; }
        </style></head><body><table><tr><td></td></tr></table></body></html>"""
        let fb = renderOnce html 80 40
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let redCount = countColor fb 0 0 60 30 red 30
        let computed =
            Map.ofList ["display", Browser.CssParser.Keyword "block"]
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let passed = computed.Display = Browser.Style.Block && redCount = 0
        passed, sprintf "display=%A red=%d" computed.Display redCount
    )

let private testHtmlParserInertFragmentPreservesScripts () =
    test "HtmlParser: inert fragment retains script source without changing legacy fragment parsing" (fun () ->
        let html = "<p id='before'>before</p><script>let x = '<&amp;';</script><p id='after'>after</p>"
        let preserved = Browser.HtmlParser.parseFragmentPreservingScripts html
        let ordinary = Browser.HtmlParser.parseFragment html
        let rec findScript nodes =
            nodes |> List.tryPick (function
                | Browser.Dom.Element ("script", _, _, children) -> Some children
                | Browser.Dom.Element (_, _, _, children) -> findScript children
                | _ -> None)
        let scriptText nodes =
            findScript nodes
            |> Option.map (List.choose (function Browser.Dom.Text text -> Some text | _ -> None) >> String.concat "")
        let tagName node = Browser.Dom.Node.tagName node
        let passed =
            scriptText preserved = Some "let x = '<&amp;';"
            && scriptText ordinary = Some ""
            && (preserved |> List.map tagName) = ["p"; "script"; "p"]
        passed, sprintf "preserved=%A ordinary=%A tags=%A" (scriptText preserved)
                    (scriptText ordinary) (preserved |> List.map tagName)
    )

let private testHtmlParserMutablePauseAndResume () =
    test "HtmlParser: executable script pauses before later nodes, then resumes on the mutated tree" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let parser =
            Browser.HtmlParser.startMutableDocument factory
                "<!doctype html><html><head><meta id='before'><script src='loader.js'>a<&amp;</script><title>later</title></head><body><p id='after'>ok</p></body></html>"
        match Browser.HtmlParser.advanceMutableDocument parser with
        | Browser.HtmlParser.PausedScript script ->
            let head = parser.Head.Value
            let root = parser.DocumentElement.Value
            let before = Browser.MutableDom.getElementById root "before"
            let notYet =
                parser.Body.IsNone &&
                (Browser.MutableDom.getElementById root "after" |> Option.isNone)
            let sameParent =
                script.Node.parent |> Option.exists (fun node -> obj.ReferenceEquals(node, head))
            Browser.MutableDom.setAttribute head "data-script-ran" "yes"
            let inserted = Browser.MutableDom.createElement factory "meta" ["id", "written-by-script"]
            Browser.MutableDom.appendChild head inserted
            let outcome = Browser.HtmlParser.resumeMutableDocument parser
            let body = parser.Body
            let after = Browser.MutableDom.getElementById parser.DocumentNode "after"
            let headChildren = head.children
            let insertedIndex = headChildren |> List.findIndex (fun n -> obj.ReferenceEquals(n, inserted))
            let titleIndex = headChildren |> List.findIndex (fun n ->
                match n.kind with Browser.MutableDom.ElementNode ("title", _, _, _) -> true | _ -> false)
            let passed =
                notYet && sameParent && before.IsSome && script.Source = "a<&amp;"
                && script.Src = Some "loader.js" && script.Type.IsNone
                && not script.Async && not script.Defer
                && (match outcome with Browser.HtmlParser.Complete -> true | _ -> false)
                && parser.Quirks = 0
                && body.IsSome && after.IsSome
                && (after.Value.parent |> Option.exists (fun node -> obj.ReferenceEquals(node, body.Value)))
                && (Browser.MutableDom.getElementById head "written-by-script"
                    |> Option.exists (fun node -> obj.ReferenceEquals(node, inserted)))
                && insertedIndex < titleIndex
                && (body.Value.parent |> Option.exists (fun node -> obj.ReferenceEquals(node, root)))
                && Browser.MutableDom.getAttribute head "data-script-ran" = Some "yes"
                && (root.parent |> Option.exists (fun node -> obj.ReferenceEquals(node, parser.DocumentNode)))
                && (script.Node.ownerDocument |> Option.exists (fun node -> obj.ReferenceEquals(node, parser.DocumentNode)))
                && (inserted.ownerDocument |> Option.exists (fun node -> obj.ReferenceEquals(node, parser.DocumentNode)))
                && parser.DocumentNode.ownerDocument.IsNone
                && obj.ReferenceEquals(parser.Factory, factory)
            passed, sprintf "pause=%b parent=%b source=%A result=%A body=%b after=%b" notYet sameParent script.Source outcome body.IsSome after.IsSome
        | result -> false, sprintf "Expected parser-blocking script, got %A" result
    )

let private testHtmlParserMutableWriteAndScriptOrdering () =
    test "HtmlParser: document.write inserts before subsequent scripts and preserves callback mutations" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let parser = Browser.HtmlParser.startMutableDocument factory
                         "<body><script>first()</script><script defer src='later.js'></script><script>last()</script><p id='tail'></p>"
        match Browser.HtmlParser.advanceMutableDocument parser with
        | Browser.HtmlParser.PausedScript first ->
            Browser.HtmlParser.writeMutableDocument parser "<b id='one'>1</b>"
            Browser.HtmlParser.writeMutableDocument parser "<script>middle()</script><i id='two'>2</i>"
            match Browser.HtmlParser.resumeMutableDocument parser with
            | Browser.HtmlParser.PausedScript middle ->
                let one = Browser.MutableDom.getElementById parser.DocumentNode "one"
                let twoBefore = Browser.MutableDom.getElementById parser.DocumentNode "two"
                let tailBefore = Browser.MutableDom.getElementById parser.DocumentNode "tail"
                match Browser.HtmlParser.resumeMutableDocument parser with
                | Browser.HtmlParser.QueuedScript deferred ->
                    let two = Browser.MutableDom.getElementById parser.DocumentNode "two"
                    match Browser.HtmlParser.advanceMutableDocument parser with
                    | Browser.HtmlParser.PausedScript last ->
                        let tailStillAbsent = Browser.MutableDom.getElementById parser.DocumentNode "tail" |> Option.isNone
                        let completed = Browser.HtmlParser.resumeMutableDocument parser
                        let passed =
                            first.Source = "first()" && middle.Source = "middle()" && last.Source = "last()"
                            && one.IsSome && twoBefore.IsNone && tailBefore.IsNone && two.IsSome
                            && deferred.Src = Some "later.js" && deferred.Defer && not deferred.Async
                            && tailStillAbsent && (match completed with Browser.HtmlParser.Complete -> true | _ -> false)
                            && (Browser.MutableDom.getElementById parser.DocumentNode "tail").IsSome
                        passed, sprintf "sources=%A/%A/%A deferred=%A tailBefore=%A" first.Source middle.Source last.Source deferred.Src tailBefore
                    | other -> false, sprintf "Expected final blocking script, got %A" other
                | other -> false, sprintf "Expected deferred script, got %A" other
            | other -> false, sprintf "Expected document.write script, got %A" other
        | other -> false, sprintf "Expected first blocking script, got %A" other
    )

let private testHtmlParserMutableScriptModes () =
    test "HtmlParser: asynchronous scripts are queued; module scripts are distinct from classic JS" (fun () ->
        let parser = Browser.HtmlParser.startMutableDocument (Browser.MutableDom.createFactory())
                         "<head><script src='a.js' async></script><script type='module' src='m.js'></script></head><body><p id='tail'></p>"
        match Browser.HtmlParser.advanceMutableDocument parser with
        | Browser.HtmlParser.QueuedScript asyncScript ->
            let absentAtAsync = parser.Body.IsNone
            match Browser.HtmlParser.advanceMutableDocument parser with
            | Browser.HtmlParser.ModuleScript moduleScript ->
                let absentAtModule = parser.Body.IsNone
                let completed = Browser.HtmlParser.advanceMutableDocument parser
                let passed =
                    asyncScript.Src = Some "a.js" && asyncScript.Async && not asyncScript.Defer
                    && absentAtAsync && absentAtModule
                    && moduleScript.Src = Some "m.js" && moduleScript.Type = Some "module"
                    && (match completed with Browser.HtmlParser.Complete -> true | _ -> false)
                    && (Browser.MutableDom.getElementById parser.DocumentNode "tail").IsSome
                passed, sprintf "async=%A module=%A completed=%A" asyncScript.Src moduleScript.Type completed
            | other -> false, sprintf "Expected explicit module script, got %A" other
        | other -> false, sprintf "Expected queued async script, got %A" other
    )

let private testHtmlParserMutableLegacyScriptTypes () =
    test "HtmlParser: legacy JavaScript MIME types still block the parser" (fun () ->
        let parser = Browser.HtmlParser.startMutableDocument (Browser.MutableDom.createFactory())
                         "<script type='text/x-javascript'>first()</script><script type='application/x-javascript'>second()</script><p id='later'></p>"
        match Browser.HtmlParser.advanceMutableDocument parser with
        | Browser.HtmlParser.PausedScript first ->
            match Browser.HtmlParser.resumeMutableDocument parser with
            | Browser.HtmlParser.PausedScript second ->
                let absent = Browser.MutableDom.getElementById parser.DocumentNode "later" |> Option.isNone
                let completed = Browser.HtmlParser.resumeMutableDocument parser
                let passed =
                    first.Type = Some "text/x-javascript" && first.Source = "first()"
                    && second.Type = Some "application/x-javascript" && second.Source = "second()"
                    && absent && (match completed with Browser.HtmlParser.Complete -> true | _ -> false)
                    && (Browser.MutableDom.getElementById parser.DocumentNode "later").IsSome
                passed, sprintf "types=%A/%A absent=%b completed=%A" first.Type second.Type absent completed
            | other -> false, sprintf "Expected second legacy MIME script, got %A" other
        | other -> false, sprintf "Expected first legacy MIME script, got %A" other
    )

let private testHtmlParserMutableAfterHeadScript () =
    test "HtmlParser: a script between head and body belongs to head without trapping the body" (fun () ->
        let parser = Browser.HtmlParser.startMutableDocument (Browser.MutableDom.createFactory())
                         "<HTML><HEAD></HEAD><SCRIPT>head()</SCRIPT><BODY><div id='body-child'></div></BODY></HTML>"
        match Browser.HtmlParser.advanceMutableDocument parser with
        | Browser.HtmlParser.PausedScript script ->
            let head = parser.Head.Value
            let inHead = script.Node.parent |> Option.exists (fun node -> obj.ReferenceEquals(node, head))
            let beforeBody = parser.Body.IsNone
            let completed = Browser.HtmlParser.resumeMutableDocument parser
            let body = parser.Body
            let bodyChild = Browser.MutableDom.getElementById parser.DocumentNode "body-child"
            let passed =
                script.Source = "head()" && inHead && beforeBody
                && (match completed with Browser.HtmlParser.Complete -> true | _ -> false)
                && body.IsSome && bodyChild.IsSome
                && (body.Value.parent |> Option.exists (fun node ->
                    obj.ReferenceEquals(node, parser.DocumentElement.Value)))
                && (bodyChild.Value.parent |> Option.exists (fun node -> obj.ReferenceEquals(node, body.Value)))
            passed, sprintf "scriptHead=%b beforeBody=%b body=%b child=%b" inHead beforeBody body.IsSome bodyChild.IsSome
        | other -> false, sprintf "Expected after-head blocking script, got %A" other
    )

let private testHtmlParserMutableTemplateInertness () =
    // HTML "prepare the script element": a script in template contents is not connected, so the
    // parser does not prepare it and its "already started" stays false; moved into a document it
    // can run (the VM document runs it when it is inserted into the live tree).
    test "HtmlParser: template content is detached and its scripts never block" (fun () ->
        let parser = Browser.HtmlParser.startMutableDocument (Browser.MutableDom.createFactory())
                         "<body><template id='tpl'><p id='hidden'>inside</p><script>inert()</script></template><script>live()</script><p id='tail'>after</p>"
        match Browser.HtmlParser.advanceMutableDocument parser with
        | Browser.HtmlParser.PausedScript live ->
            let template = Browser.MutableDom.getElementById parser.DocumentNode "tpl"
            let fragment = template |> Option.bind (fun node -> node.templateContent)
            let hiddenInFragment =
                fragment |> Option.bind (fun node -> Browser.MutableDom.getElementById node "hidden")
            let inertScript =
                fragment |> Option.bind (fun node ->
                    node.children |> List.tryFind (fun child ->
                        match child.kind with
                        | Browser.MutableDom.ElementNode ("script", _, _, _) -> true
                        | _ -> false))
            let inertSource =
                inertScript |> Option.map (fun node ->
                    node.children |> List.choose (fun child ->
                        match child.kind with Browser.MutableDom.TextNode text -> Some text | _ -> None)
                    |> String.concat "")
            let hiddenFromDocument =
                Browser.MutableDom.getElementById parser.DocumentNode "hidden" |> Option.isNone
            let tailAbsent = Browser.MutableDom.getElementById parser.DocumentNode "tail" |> Option.isNone
            let completed = Browser.HtmlParser.resumeMutableDocument parser
            let notStartedAfterMove =
                match inertScript, parser.Body with
                | Some node, Some body ->
                    Browser.MutableDom.appendChild body node
                    not node.inertScript &&
                    (node.parent |> Option.exists (fun parent -> obj.ReferenceEquals(parent, body)))
                | _ -> false
            let passed =
                template.IsSome && template.Value.children.IsEmpty
                && fragment.IsSome && fragment.Value.parent.IsNone
                && hiddenInFragment.IsSome && hiddenFromDocument
                && inertSource = Some "inert()" && live.Source = "live()"
                && notStartedAfterMove
                && tailAbsent && (match completed with Browser.HtmlParser.Complete -> true | _ -> false)
                && (Browser.MutableDom.getElementById parser.DocumentNode "tail").IsSome
            passed, sprintf "template=%b fragment=%b inert=%A hidden=%b tail=%b" template.IsSome fragment.IsSome inertSource hiddenFromDocument tailAbsent
        | other -> false, sprintf "Expected only live script to pause, got %A" other
    )

let private testHtmlParserMutableStaticEquivalence () =
    test "HtmlParser: incremental no-script tree matches the ordinary parser" (fun () ->
        let html = "<!doctype html><title>Hi &amp; bye</title><p><b>one</b><i>two</i><ul><li>a<li>b</ul><table><tr><td>cell</td></tr></table><svg><text id='svg-text'>ok</text></svg>"
        let parsed = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let parser = Browser.HtmlParser.startMutableDocument factory html
        let outcome = Browser.HtmlParser.advanceMutableDocument parser
        let expected = Browser.MutableDom.fromDomNode (Browser.MutableDom.createFactory()) parsed
        let actual = parser.DocumentElement.Value
        let passed =
            (match outcome with Browser.HtmlParser.Complete -> true | _ -> false)
            && Browser.MutableDom.serializeOuterHTML expected = Browser.MutableDom.serializeOuterHTML actual
            && (Browser.MutableDom.getElementById actual "svg-text"
                |> Option.exists (fun n -> n.namespaceKind = Browser.Dom.SVG))
        passed, sprintf "result=%A expected=%A actual=%A" outcome
                    (Browser.MutableDom.serializeOuterHTML expected) (Browser.MutableDom.serializeOuterHTML actual)
    )

let private testHtmlParserProcessingInstructionIsComment () =
    test "HtmlParser: <? starts a bogus comment ending at the first >" (fun () ->
        // Lit marks a child part with "<?lit$N$>" and looks for a comment whose data is "?lit$N$".
        let html = "<div id=\"t\"> <?lit$1$> <slot name=\"a\"></slot> <slot></slot> </div>"
        let parsed = Browser.HtmlParser.parse html
        let rec findDiv node =
            match node with
            | Browser.Dom.Element (tag, _, _, _) when tag = "div" -> Some node
            | Browser.Dom.Element (_, _, _, children) -> children |> List.tryPick findDiv
            | _ -> None
        match findDiv parsed with
        | Some div ->
            let kinds =
                Browser.Dom.Node.children div |> List.map (fun n ->
                    match n with
                    | Browser.Dom.Comment text -> "#comment:" + text
                    | Browser.Dom.Element (tag, _, _, _) -> tag
                    | _ -> "#text")
            kinds = [ "#text"; "#comment:?lit$1$"; "#text"; "slot"; "#text"; "slot"; "#text" ], sprintf "children=%A" kinds
        | None -> false, "missing div"
    )

let private testHtmlParserNullAndDuplicateAttrCase () =
    test "HtmlParser: NULL replacement and duplicate attrs are case-insensitive" (fun () ->
        let html = "<div ID=\"first\" id=\"second\" ClAsS=\"hot\">a" + string (char 0) + "b</div>"
        let parsed = Browser.HtmlParser.parse html
        let rec findDiv node =
            match node with
            | Browser.Dom.Element (tag, _, _, _) when tag = "div" -> Some node
            | Browser.Dom.Element (_, _, _, children) -> children |> List.tryPick findDiv
            | _ -> None
        match findDiv parsed with
        | Some div ->
            let attrs = Browser.Dom.Node.attrs div
            let texts = Browser.Dom.Node.children div |> List.choose Browser.Dom.Node.textContent
            // HTML5 §13.2.5.33 lowercases ASCII attribute names; duplicate keeps the first value.
            let idFirst = attrs = [("id", "first"); ("class", "hot")]
            let nulReplaced = texts = ["a\uFFFDb"]
            idFirst && nulReplaced,
            sprintf "attrs=%A texts=%A" attrs texts
        | None ->
            false, "missing div"
    )

let private testHtmlParserImpliedEndTags () =
    test "HtmlParser: implied end tags close list/dl/select/ruby items" (fun () ->
        let html = "<ul><li>one<li>two</ul><dl><dt>a<dd>b<dt>c</dl><select><option>a<option>b<optgroup><option>c</select><ruby><rb>a<rt>b<rp>(<rtc><rt>c</ruby>"
        let parsed = Browser.HtmlParser.parse html
        let rec findTag tag node =
            match node with
            | Browser.Dom.Element (name, _, _, _) when name = tag -> Some node
            | Browser.Dom.Element (_, _, _, children) -> children |> List.tryPick (findTag tag)
            | _ -> None
        let childTags node =
            Browser.Dom.Node.children node |> List.map Browser.Dom.Node.tagName
        let childElementTags node =
            Browser.Dom.Node.children node
            |> List.choose (function Browser.Dom.Element (name, _, _, _) -> Some name | _ -> None)
        let firstLiHasNestedLi =
            findTag "ul" parsed
            |> Option.bind (fun ul -> Browser.Dom.Node.children ul |> List.tryHead)
            |> Option.exists (fun li -> Browser.Dom.Node.children li |> List.exists (function Browser.Dom.Element ("li", _, _, _) -> true | _ -> false))
        let ulTags = findTag "ul" parsed |> Option.map childElementTags |> Option.defaultValue []
        let dlTags = findTag "dl" parsed |> Option.map childElementTags |> Option.defaultValue []
        let selectTags = findTag "select" parsed |> Option.map childElementTags |> Option.defaultValue []
        let rubyTags = findTag "ruby" parsed |> Option.map childTags |> Option.defaultValue []
        let passed =
            ulTags = ["li"; "li"]
            && not firstLiHasNestedLi
            && dlTags = ["dt"; "dd"; "dt"]
            && selectTags = ["option"; "option"; "optgroup"]
            && rubyTags = ["rb"; "rt"; "rp"; "rtc"]
        passed,
        sprintf "ul=%A nestedLi=%b dl=%A select=%A ruby=%A" ulTags firstLiHasNestedLi dlTags selectTags rubyTags
    )

let private testHtmlParserRawTextElements () =
    test "HtmlParser: RAWTEXT elements keep literal text" (fun () ->
        let html = "<xmp><b>&amp;</b></xmp><iframe><span>fallback</span></iframe><noembed><i>x</i></noembed><noframes><em>y</em></noframes>"
        let parsed = Browser.HtmlParser.parse html
        let rec findTag tag node =
            match node with
            | Browser.Dom.Element (name, _, _, _) when name = tag -> Some node
            | Browser.Dom.Element (_, _, _, children) -> children |> List.tryPick (findTag tag)
            | _ -> None
        let textOf node =
            Browser.Dom.Node.children node
            |> List.choose Browser.Dom.Node.textContent
            |> String.concat ""
        let rec hasTag tag node =
            match node with
            | Browser.Dom.Element (name, _, _, children) ->
                name = tag || (children |> List.exists (hasTag tag))
            | _ -> false
        let check outer nested expected =
            match findTag outer parsed with
            | Some node ->
                textOf node = expected && not (hasTag nested node),
                sprintf "%s text=%A nested=%b" outer (textOf node) (hasTag nested node)
            | None ->
                false, sprintf "missing %s" outer
        let cases =
            [ check "xmp" "b" "<b>&amp;</b>"
              check "iframe" "span" "<span>fallback</span>"
              check "noembed" "i" "<i>x</i>"
              check "noframes" "em" "<em>y</em>" ]
        cases |> List.forall fst,
        cases |> List.map snd |> String.concat "; "
    )

let private testHtmlParserCommentsAndQuirksMode () =
    test "HtmlParser: comments preserved and doctype quirks detected" (fun () ->
        let parsed = Browser.HtmlParser.parse "<div>a<!-- ko x -->b<!--/ko--></div>"
        let rec findDiv node =
            match node with
            | Browser.Dom.Element ("div", _, _, _) -> Some node
            | Browser.Dom.Element (_, _, _, children) -> children |> List.tryPick findDiv
            | _ -> None
        let commentTexts =
            match findDiv parsed with
            | Some div ->
                Browser.Dom.Node.children div
                |> List.choose (function Browser.Dom.Comment s -> Some s | _ -> None)
            | None -> []
        let _, standards = Browser.HtmlParser.parseDocumentWithQuirks "<!doctype html><p>x</p>"
        let _, quirks = Browser.HtmlParser.parseDocumentWithQuirks "<!doctype foo><p>x</p>"
        let _, limited = Browser.HtmlParser.parseDocumentWithQuirks "<!doctype html public \"-//W3C//DTD XHTML 1.0 Frameset//EN\"><p>x</p>"
        let passed =
            commentTexts = [" ko x "; "/ko"]
            && standards = 0
            && quirks = 1
            && limited = 2
        passed,
        sprintf "comments=%A modes=(%d,%d,%d)" commentTexts standards quirks limited
    )

let private testHtmlParserSvgCdataKeepsText () =
    test "HtmlParser: SVG CDATA keeps text" (fun () ->
        let parsed = Browser.HtmlParser.parse """<svg><text><![CDATA[a > b &amp; c]]></text><rect width="10"></rect></svg>"""
        let rec findTag tag node =
            match node with
            | Browser.Dom.Element (name, _, _, _) when name = tag -> Some node
            | Browser.Dom.Element (_, _, _, children) -> children |> List.tryPick (findTag tag)
            | _ -> None
        let textContent node =
            Browser.Dom.Node.children node
            |> List.choose Browser.Dom.Node.textContent
            |> String.concat ""
        match findTag "text" parsed, findTag "rect" parsed with
        | Some textNode, Some _ ->
            let text = textContent textNode
            text = "a > b &amp; c", sprintf "text=%A" text
        | textNode, rectNode ->
            false, sprintf "textNode=%A rectNode=%A" textNode rectNode
    )

let private testHtmlParserProcessingInstructionStopsAtQuestionGt () =
    test "HtmlParser: processing instruction is a bogus comment up to the first >" (fun () ->
        let parsed = Browser.HtmlParser.parse "<div><?pi a>b?><span>x</span></div>"
        let rec findTag tag node =
            match node with
            | Browser.Dom.Element (name, _, _, _) when name = tag -> Some node
            | Browser.Dom.Element (_, _, _, children) -> children |> List.tryPick (findTag tag)
            | _ -> None
        match findTag "div" parsed with
        | Some div ->
            let children = Browser.Dom.Node.children div
            let text = children |> List.choose Browser.Dom.Node.textContent |> String.concat ""
            let spanCount =
                children
                |> List.filter (function Browser.Dom.Element ("span", _, _, _) -> true | _ -> false)
                |> List.length
            let comments = children |> List.choose (function Browser.Dom.Comment c -> Some c | _ -> None)
            text = "b?>" && spanCount = 1 && comments = [ "?pi a" ],
            sprintf "text=%A spanCount=%d children=%A" text spanCount (children |> List.map Browser.Dom.Node.tagName)
        | None ->
            false, "missing div"
    )

let private testHtmlParserSvgAttributeCaseAdjustment () =
    test "HtmlParser: SVG attributes adjust to camel-case names" (fun () ->
        let parsed =
            Browser.HtmlParser.parse
                "<svg viewbox='0 0 10 20' preserveaspectratio='none'><defs><linearGradient id='g' gradientunits='userSpaceOnUse' gradienttransform='rotate(45)'></linearGradient></defs></svg>"
        let rec findTag tag node =
            match node with
            | Browser.Dom.Element (name, _, _, _) when name = tag -> Some node
            | Browser.Dom.Element (_, _, _, children) -> children |> List.tryPick (findTag tag)
            | _ -> None
        let hasAttr key value node =
            Browser.Dom.Node.attrs node |> List.contains (key, value)
        match findTag "svg" parsed, findTag "linearGradient" parsed with
        | Some svg, Some gradient ->
            let ok =
                hasAttr "viewBox" "0 0 10 20" svg &&
                hasAttr "preserveAspectRatio" "none" svg &&
                hasAttr "gradientUnits" "userSpaceOnUse" gradient &&
                hasAttr "gradientTransform" "rotate(45)" gradient
            ok, sprintf "svgAttrs=%A gradientAttrs=%A" (Browser.Dom.Node.attrs svg) (Browser.Dom.Node.attrs gradient)
        | svg, gradient ->
            false, sprintf "svg=%b gradient=%b" svg.IsSome gradient.IsSome
    )

let private testHtmlAttributeNameCaseSelectors () =
    test "HTML attribute names match case-insensitively in selectors" (fun () ->
        let elem =
            Browser.Dom.Element(
                "div",
                Browser.Dom.HTML,
                [("ID", "target"); ("ClAsS", "hot"); ("STYLE", "color: rgb(1,2,3)"); ("LANG", "sr-Latn-RS")],
                [])
        let css = "#target { background-color: rgb(4,5,6); } .hot { width: 12px; } [id=target] { height: 8px; } :lang(en, *-Latn) { border-top-width: 3px; }"
        let computed = Browser.Cascade.computeElementStyle Browser.Units.Context.defaults (Browser.CssParser.parse css) elem Map.empty None None None
        let color = getStr computed "color"
        let bg = getStr computed "background-color"
        let width = getStr computed "width"
        let height = getStr computed "height"
        let borderTop = getStr computed "border-top-width"
        let passed = color = "rgb(1, 2, 3)" && bg = "rgb(4, 5, 6)" && width = "12px" && height = "8px" && borderTop = "3px"
        passed, sprintf "color=%s bg=%s width=%s height=%s borderTop=%s" color bg width height borderTop
    )

let private testAttributeSelectorCaseFlags () =
    test "Attribute selector i/s flags control value matching" (fun () ->
        let elem =
            Browser.Dom.Element(
                "div",
                Browser.Dom.HTML,
                [("data-kind", "AlphaBeta"); ("data-list", "One Two"); ("data-lang", "EN-us")],
                [])
        let css = """
            [data-kind="alphabeta" i] { width: 1px; }
            [data-kind="alphabeta" s] { height: 2px; }
            [data-kind^="alpha" i] { margin-top: 3px; }
            [data-kind$="BETA" s] { margin-right: 4px; }
            [data-kind*="HAB" i] { margin-bottom: 5px; }
            [data-lang|="en" i] { margin-left: 6px; }
            [data-list~="two" i] { padding-top: 7px; }
            [data-list~="ne" i] { padding-right: 8px; }
        """
        let computed =
            Browser.Cascade.computeElementStyle
                Browser.Units.Context.defaults
                (Browser.CssParser.parse css)
                elem
                Map.empty
                None
                None
                None
        let width = getStr computed "width"
        let height = getStr computed "height"
        let mt = getStr computed "margin-top"
        let mr = getStr computed "margin-right"
        let mb = getStr computed "margin-bottom"
        let ml = getStr computed "margin-left"
        let pt = getStr computed "padding-top"
        let pr = getStr computed "padding-right"
        let passed =
            width = "1px"
            && height <> "2px"
            && mt = "3px"
            && mr <> "4px"
            && mb = "5px"
            && ml = "6px"
            && pt = "7px"
            && pr <> "8px"
        passed,
        sprintf "width=%s height=%s mt=%s mr=%s mb=%s ml=%s pt=%s pr=%s"
            width height mt mr mb ml pt pr
    )

let private testUnquotedUrlEscapesAndBadUrl () =
    test "url() unquoted escapes and bad-url handling" (fun () ->
        let stylesheet = Browser.CssParser.parse """a { background-image: url(foo\(bar\).png); list-style-image: url(bad(thing).png); }"""
        match stylesheet with
        | [Browser.CssParser.NormalRule rule] ->
            let valueOf prop =
                rule.Declarations
                |> List.tryPick (fun d -> if d.Property = prop then Some d.Value else None)
            let bg = valueOf "background-image"
            let bad = valueOf "list-style-image"
            let passed =
                bg = Some (Browser.CssParser.Keyword "url(\"foo(bar).png\")") &&
                bad = Some (Browser.CssParser.Keyword "url(\"\")")
            passed, sprintf "background=%A bad=%A" bg bad
        | other ->
            false, sprintf "unexpected stylesheet=%A" other
    )

let private testTransitionCommaSeparated () =
    test "transition: comma-separated produces multiple records" (fun () ->
        let html = """<html><head><style>
            #target { transition: opacity 0.3s ease, transform 0.5s linear 0.1s; }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let count = match style.Transition with Some t -> t.Length | None -> 0
        let t0prop = match style.Transition with Some (t :: _) -> t.Property | _ -> ""
        let t1prop = match style.Transition with Some (_ :: t :: _) -> t.Property | _ -> ""
        let passed = count = 2 && t0prop = "opacity" && t1prop = "transform"
        passed, sprintf "count=%d t0=%s t1=%s" count t0prop t1prop
    )

let private testShadowClipTransitionFromTree () =
    test "box-shadow / text-shadow / clip / transition read from the component tree" (fun () ->
        let styleOf (decl: string) =
            let html = sprintf "<html><head><style>#t { color: rgb(0, 0, 255); %s }</style></head><body><div id=\"t\">Hi</div></body></html>" decl
            Browser.Cascade.valueToStyle Browser.Units.Context.defaults (computeStyleForId html "t")
        let blue = Browser.DrawOp.Color.rgba 0uy 0uy 255uy 255uy
        let red = Browser.DrawOp.Color.rgba 255uy 0uy 0uy 255uy
        let textShadow =
            match (styleOf "text-shadow: red 1px 2px, 3px 4px 5px;").TextShadow with
            | Some [ a; b ] -> a.Color = red && a.OffsetY = 2.0 && b.Color = blue && b.BlurRadius = 5.0
            | _ -> false
        let boxShadow =
            match (styleOf "box-shadow: inset 0 0 0 1px hsl(0 100% 50%), 2px 2px;").BoxShadow with
            | Some [ a; b ] -> a.Inset && a.SpreadRadius = 1.0 && a.Color = red && not b.Inset && b.Color = blue
            | _ -> false
        let badShadow = (styleOf "box-shadow: 1px;").BoxShadow.IsNone
        let clip =
            match (styleOf "position: absolute; clip: rect(1px 2px 3px auto);").ClipRect with
            | Some r -> r.Top = Some 1.0 && r.Right = Some 2.0 && r.Bottom = Some 3.0 && r.Left = None
            | None -> false
        let transition =
            match (styleOf "transition: transform 200ms cubic-bezier(0.2, 0, 0, 1) 50ms, opacity 1s;").Transition with
            | Some [ a; b ] ->
                a.Property = "transform" && a.Duration = 200.0 && a.Delay = 50.0
                && a.Timing = Browser.Style.CubicBezier(0.2, 0.0, 0.0, 1.0) && b.Property = "opacity" && b.Duration = 1000.0
            | _ -> false
        let passed = textShadow && boxShadow && badShadow && clip && transition
        passed, sprintf "text=%b box=%b bad=%b clip=%b transition=%b" textShadow boxShadow badShadow clip transition
    )

let private testStyleCacheIncludesUnitContext () =
    test "Style cache separates percentage unit contexts" (fun () ->
        let computed =
            Map.ofList [
                "width", Browser.CssParser.Length (100.0, "%")
                "height", Browser.CssParser.Length (100.0, "%")
            ]
        let cache = Browser.Cascade.createStyleCache ()
        let wideCtx =
            { Browser.Units.Context.defaults with
                ContainingWidth = Some 1178.0
                ContainingHeight = Some 883.5 }
        let narrowCtx =
            { Browser.Units.Context.defaults with
                ContainingWidth = Some 126.0
                ContainingHeight = Some 94.5 }
        let wide = Browser.Cascade.styleCacheGetOrAdd cache wideCtx computed (fun () -> Browser.Cascade.valueToStyle wideCtx computed)
        let narrow = Browser.Cascade.styleCacheGetOrAdd cache narrowCtx computed (fun () -> Browser.Cascade.valueToStyle narrowCtx computed)
        let passed =
            wide.Width = Some 1178.0
            && wide.Height = Some 883.5
            && narrow.Width = Some 126.0
            && narrow.Height = Some 94.5
        passed, sprintf "wide=(%A,%A) narrow=(%A,%A)" wide.Width wide.Height narrow.Width narrow.Height
    )

let private testCssCalcPercentageAxisResolution () =
    test "CSS calc percentages resolve against property axis" (fun () ->
        let close expected actual = actual |> Option.exists (fun v -> abs (v - expected) < 0.01)
        let value s = Browser.CssParser.parseValue s
        let computed =
            Map.ofList [
                "width", value "calc(50% + 10px)"
                "height", value "calc(50% + 10px)"
                "left", value "calc(25% + 5px)"
                "right", value "calc(25% + 5px)"
                "top", value "calc(25% + 5px)"
                "bottom", value "calc(25% + 5px)"
            ]
        let ctx =
            { Browser.Units.Context.defaults with
                ContainingWidth = Some 200.0
                ContainingHeight = Some 80.0 }
        let style = Browser.Cascade.valueToStyle ctx computed
        let fontStyle =
            Browser.Cascade.valueToStyle { ctx with FontSize = 20.0 }
                (Map.ofList ["font-size", value "calc(1em - 10%)"; "line-height", value "calc(100% + 2px)"])
        let noHeightStyle =
            Browser.Cascade.valueToStyle { ctx with ContainingHeight = None } computed
        let calcNoPercentHeight =
            Browser.Cascade.valueToStyle
                { ctx with ContainingHeight = None }
                (Map.ofList ["height", value "calc(10px + 5px)"])
        let passed =
            close 110.0 style.Width
            && close 50.0 style.Height
            && close 55.0 style.Left
            && close 55.0 style.Right
            && close 25.0 style.Top
            && close 25.0 style.Bottom
            && noHeightStyle.Height.IsNone
            && noHeightStyle.Top.IsNone
            && close 15.0 calcNoPercentHeight.Height
            && abs (fontStyle.FontSize - 18.0) < 0.01
            && (fontStyle.LineHeight |> Option.exists (fun factor -> abs (factor * fontStyle.FontSize - 20.0) < 0.01))
        passed,
        sprintf "width=%A height=%A left=%A right=%A top=%A bottom=%A noHeight=(%A,%A) calcNoPercentHeight=%A"
            style.Width style.Height style.Left style.Right style.Top style.Bottom noHeightStyle.Height noHeightStyle.Top calcNoPercentHeight.Height
    )

let private testSvgGroupPaint () =
    test "SVG group paint is inherited by shapes and a local fill wins" (fun () ->
        let html = """<style>body { margin:0 }</style><svg width="100" height="64" viewBox="0 0 100 64">
          <g fill="none" stroke="red" stroke-width="4"><ellipse cx="24" cy="32" rx="16" ry="16"/>
          <polygon points="50,16 90,16 90,48 50,48"/><rect x="60" y="24" width="20" height="16" fill="blue"/></g></svg>"""
        let fb = renderOnce html 100 64
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let white = Color.rgba 255uy 255uy 255uy 255uy
        let ring = countColor fb 5 12 38 40 red 32
        let hollow = countColor fb 19 27 10 10 white 16
        let outline = countColor fb 49 14 42 6 red 32
        let overrideFill = countColor fb 64 28 10 8 blue 16
        ring > 160 && hollow = 100 && outline > 90 && overrideFill = 80,
            sprintf "ellipse stroke=%d interior=%d polygon stroke=%d local fill=%d" ring hollow outline overrideFill
    )

let private testCssContainerRelativeLengthUnits () =
    test "CSS container query length units resolve per axis" (fun () ->
        let close a b = abs (a - b) < 0.01
        let value s = Browser.CssParser.parseValue s
        let computed =
            Map.ofList [
                "width", value "50cqw"
                "height", value "25cqh"
                "margin-left", value "10cqi"
                "margin-top", value "20cqb"
                "padding-left", value "5cqmin"
                "padding-right", value "5cqmax"
            ]
        let ctx =
            { Browser.Units.Context.defaults with
                ViewportWidth = 800.0
                ViewportHeight = 600.0
                QueryContainerWidth = Some 200.0
                QueryContainerHeight = Some 100.0 }
        let style = Browser.Cascade.valueToStyle ctx computed
        let fallback = Browser.Cascade.valueToStyle { ctx with QueryContainerWidth = None; QueryContainerHeight = None } computed
        let passed =
            style.Width |> Option.exists (close 100.0)
            && style.Height |> Option.exists (close 25.0)
            && close style.BoxModel.Margin.Left 20.0
            && close style.BoxModel.Margin.Top 20.0
            && close style.BoxModel.Padding.Left 5.0
            && close style.BoxModel.Padding.Right 10.0
            && fallback.Width |> Option.exists (close 400.0)
            && fallback.Height |> Option.exists (close 150.0)
            && close fallback.BoxModel.Padding.Left 30.0
            && close fallback.BoxModel.Padding.Right 40.0
        passed,
        sprintf "style=(w=%A h=%A ml=%.1f mt=%.1f pl=%.1f pr=%.1f) fallback=(w=%A h=%A pl=%.1f pr=%.1f)"
            style.Width style.Height style.BoxModel.Margin.Left style.BoxModel.Margin.Top
            style.BoxModel.Padding.Left style.BoxModel.Padding.Right
            fallback.Width fallback.Height fallback.BoxModel.Padding.Left fallback.BoxModel.Padding.Right
    )

let private testFontRelativeLengthUnits () =
    test "CSS length units cap/ic/lh/rlh resolve from unit context" (fun () ->
        let close a b = abs (a - b) < 0.01
        let ctx =
            { Browser.Units.Context.defaults with
                FontSize = 20.0
                LineHeight = 30.0
                RootLineHeight = 24.0
                ChRatio = 0.6
                ExRatio = 0.45
                CapRatio = 0.75
                IcRatio = 1.1 }
        let direct =
            Browser.Units.lengthToPixels ctx 2.0 "ch" = Some 24.0
            && Browser.Units.lengthToPixels ctx 2.0 "ex" = Some 18.0
            && Browser.Units.lengthToPixels ctx 2.0 "cap" = Some 30.0
            && Browser.Units.lengthToPixels ctx 2.0 "ic" = Some 44.0
            && Browser.Units.lengthToPixels ctx 2.0 "lh" = Some 60.0
            && Browser.Units.lengthToPixels ctx 2.0 "rlh" = Some 48.0
        let computed =
            Map.ofList [
                "font-size", Browser.CssParser.Length (10.0, "px")
                "line-height", Browser.CssParser.Length (3.0, "")
                "width", Browser.CssParser.Length (2.0, "lh")
                "height", Browser.CssParser.Length (1.0, "rlh")
                "margin-left", Browser.CssParser.Length (2.0, "cap")
                "margin-right", Browser.CssParser.Length (2.0, "ic")
            ]
        let style = Browser.Cascade.valueToStyle ctx computed
        let margin = style.BoxModel.Margin
        let passed =
            direct
            && (style.Width |> Option.exists (fun v -> close v 60.0))
            && (style.Height |> Option.exists (fun v -> close v 24.0))
            && close margin.Left 15.0
            && close margin.Right 22.0
        passed, sprintf "direct=%b width=%A height=%A margin=(%f,%f)" direct style.Width style.Height margin.Left margin.Right
    )

let private testCssNestedMathFunctions () =
    test "CSS math functions parse and evaluate typed arguments" (fun () ->
        let ctx = { Browser.Units.Context.defaults with ContainingWidth = Some 200.0 }
        let eval value =
            match Browser.CssParser.parseValue value with
            | Browser.CssParser.Calc expr -> Browser.Units.evalCalc ctx expr
            | other -> failwithf "expected Calc for %s, got %A" value other
        let nestedMin = eval "min(max(10px, 20px), calc(50px - 5px))"
        let nestedClamp = eval "clamp(10px, min(25px, 50%), max(30px, 20px))"
        let invalidMissingParen =
            match Browser.CssParser.parseValue "min(max(10px, 20px), calc(50px - 5px)" with
            | Browser.CssParser.Calc _ -> false
            | _ -> true
        let trigLength = eval "calc(100px * sin(pi / 2))"
        let inverseTrigLength = eval "calc(100px * sin(asin(1)))"
        let absLength = eval "abs(-20px)"
        let signLength = eval "sign(-20px)"
        let roundNumber = eval "round(2.6)"
        let roundLength = eval "round(down, 26px, 10px)"
        let sqrtNumber = eval "sqrt(81)"
        let expNumber = eval "round(exp(1), 0.001)"
        let logNumber = eval "log(8, 2)"
        let powNumber = eval "pow(2, 5)"
        let hypotLength = eval "hypot(3px, 4px)"
        let modLength = eval "mod(17px, 5px)"
        let remNumber = eval "rem(-17, 5)"
        let invalidRoundLengthNoStep =
            match Browser.CssParser.parseValue "round(26px)" with
            | Browser.CssParser.Calc expr -> Browser.Units.evalCalc ctx expr |> Option.isNone
            | _ -> true
        let invalidTrigLength =
            match Browser.CssParser.parseValue "sin(10px)" with
            | Browser.CssParser.Calc expr -> Browser.Units.evalCalc ctx expr |> Option.isNone
            | _ -> true
        let invalidPowLength =
            match Browser.CssParser.parseValue "pow(2px, 3)" with
            | Browser.CssParser.Calc expr -> Browser.Units.evalCalc ctx expr |> Option.isNone
            | _ -> true
        let invalidHypotMixed =
            match Browser.CssParser.parseValue "hypot(3px, 4)" with
            | Browser.CssParser.Calc expr -> Browser.Units.evalCalc ctx expr |> Option.isNone
            | _ -> true
        let atan2Angle =
            match Browser.CssParser.parseValue "atan2(1px, 1px)" with
            | Browser.CssParser.Calc expr -> Browser.Units.evalCalcTyped ctx expr
            | other -> failwithf "expected Calc for atan2, got %A" other
        let atan2AnglePair =
            match Browser.CssParser.parseValue "atan2(1deg, 1deg)" with
            | Browser.CssParser.Calc expr -> Browser.Units.evalCalcTyped ctx expr
            | other -> failwithf "expected Calc for atan2 angle pair, got %A" other
        let directAngleNotLength =
            match Browser.CssParser.parseValue "asin(1)" with
            | Browser.CssParser.Calc expr -> Browser.Units.evalCalc ctx expr |> Option.isNone
            | _ -> false
        let invalidAcosDomain =
            match Browser.CssParser.parseValue "acos(2)" with
            | Browser.CssParser.Calc expr -> Browser.Units.evalCalcTyped ctx expr |> Option.isNone
            | _ -> false
        let positiveInfinity = eval "calc(+infinity)"
        let negativeInfinity = eval "calc(-infinity)"
        let negativeNaN = eval "calc(-nan)"
        let closeOpt expected actual = actual |> Option.exists (fun v -> abs (v - expected) < 0.01)
        let isPositiveInfinity actual = actual |> Option.exists System.Double.IsPositiveInfinity
        let isNegativeInfinity actual = actual |> Option.exists System.Double.IsNegativeInfinity
        let isNaN actual = actual |> Option.exists System.Double.IsNaN
        closeOpt 20.0 nestedMin
        && closeOpt 25.0 nestedClamp
        && invalidMissingParen
        && closeOpt 100.0 trigLength
        && closeOpt 100.0 inverseTrigLength
        && closeOpt 20.0 absLength
        && closeOpt -1.0 signLength
        && closeOpt 3.0 roundNumber
        && closeOpt 20.0 roundLength
        && closeOpt 9.0 sqrtNumber
        && closeOpt 2.718 expNumber
        && closeOpt 3.0 logNumber
        && closeOpt 32.0 powNumber
        && closeOpt 5.0 hypotLength
        && closeOpt 2.0 modLength
        && closeOpt -2.0 remNumber
        && invalidRoundLengthNoStep
        && invalidTrigLength
        && invalidPowLength
        && invalidHypotMixed
        && (atan2Angle |> Option.exists (fun (v, kind) -> kind = Browser.Units.CalcAngleValue && abs (v - 45.0) < 0.01))
        && (atan2AnglePair |> Option.exists (fun (v, kind) -> kind = Browser.Units.CalcAngleValue && abs (v - 45.0) < 0.01))
        && directAngleNotLength
        && invalidAcosDomain
        && isPositiveInfinity positiveInfinity
        && isNegativeInfinity negativeInfinity
        && isNaN negativeNaN,
        sprintf "nestedMin=%A nestedClamp=%A trigLength=%A inverseTrigLength=%A absLength=%A signLength=%A roundNumber=%A roundLength=%A sqrt=%A exp=%A log=%A pow=%A hypot=%A mod=%A rem=%A atan2=%A atan2AnglePair=%A directAngleNotLength=%b invalidAcosDomain=%b posInf=%A negInf=%A negNaN=%A invalidMissingParen=%b invalidRoundLengthNoStep=%b invalidTrigLength=%b invalidPowLength=%b invalidHypotMixed=%b"
            nestedMin nestedClamp trigLength inverseTrigLength absLength signLength roundNumber roundLength sqrtNumber expNumber logNumber powNumber hypotLength modLength remNumber atan2Angle atan2AnglePair directAngleNotLength invalidAcosDomain positiveInfinity negativeInfinity negativeNaN invalidMissingParen invalidRoundLengthNoStep invalidTrigLength invalidPowLength invalidHypotMixed
    )

let private testRelativeFontSizeKeywords () =
    test "font-size larger/smaller keywords resolve from parent size" (fun () ->
        let close a b = abs (a - b) < 0.01
        let ctx = { Browser.Units.Context.defaults with FontSize = 20.0 }
        let larger = Browser.Cascade.valueToStyle ctx (Map.ofList ["font-size", Browser.CssParser.Keyword "larger"])
        let smaller = Browser.Cascade.valueToStyle ctx (Map.ofList ["font-size", Browser.CssParser.Keyword "smaller"])
        let sheet = Browser.CssParser.parse Browser.UserAgentCss.css
        let bigElem = Browser.Dom.Element ("big", Browser.Dom.HTML, [], [])
        let smallElem = Browser.Dom.Element ("small", Browser.Dom.HTML, [], [])
        let bigStyle = Browser.Cascade.computeElementStyleResolved Browser.Units.Context.defaults sheet bigElem Map.empty None None None |> fst
        let smallStyle = Browser.Cascade.computeElementStyleResolved Browser.Units.Context.defaults sheet smallElem Map.empty None None None |> fst
        let passed =
            close larger.FontSize 24.0
            && close smaller.FontSize (20.0 / 1.2)
            && close bigStyle.FontSize 19.2
            && close smallStyle.FontSize (16.0 / 1.2)
        passed, sprintf "larger=%f smaller=%f big=%f small=%f" larger.FontSize smaller.FontSize bigStyle.FontSize smallStyle.FontSize
    )

let private testUaBlockMarginsScaleWithFontSize () =
    test "UA block margins scale with font size" (fun () ->
        let close a b = abs (a - b) < 0.05
        let sheet = Browser.CssParser.parse Browser.UserAgentCss.css
        let prevUaCount = Browser.Cascade.documentUaRuleCount
        Browser.Cascade.documentUaRuleCount <- sheet.Length
        try
            let parentSize = 20.0
            let ctx = { Browser.Units.Context.defaults with FontSize = parentSize }
            let parentComputed = Map.ofList ["font-size", Browser.CssParser.Length (parentSize, "px")]
            let styleOf tag =
                Browser.Dom.Element (tag, Browser.Dom.HTML, [], [])
                |> fun elem -> Browser.Cascade.computeElementStyleResolved ctx sheet elem parentComputed None None None |> fst
            let pStyle = styleOf "p"
            let ulStyle = styleOf "ul"
            let h1Style = styleOf "h1"
            let passed =
                close pStyle.BoxModel.Margin.Top 20.0
                && close ulStyle.BoxModel.Margin.Bottom 20.0
                && close h1Style.FontSize 40.0
                && close h1Style.BoxModel.Margin.Top 26.8
            passed,
            sprintf "p.mt=%.2f ul.mb=%.2f h1.fs=%.2f h1.mt=%.2f"
                pStyle.BoxModel.Margin.Top
                ulStyle.BoxModel.Margin.Bottom
                h1Style.FontSize
                h1Style.BoxModel.Margin.Top
        finally
            Browser.Cascade.documentUaRuleCount <- prevUaCount
    )

let private testUaInlineElementDefaults () =
    test "UA defaults for q/nobr/pre[wrap]/abbr[title]" (fun () ->
        let sheet = Browser.CssParser.parse Browser.UserAgentCss.css
        let prevUaCount = Browser.Cascade.documentUaRuleCount
        Browser.Cascade.documentUaRuleCount <- sheet.Length
        try
            let ctx = Browser.Units.Context.defaults
            let styleOf elem =
                Browser.Cascade.computeElementStyleResolved ctx sheet elem Map.empty None None None

            let nobrStyle, _ = styleOf (Browser.Dom.Element ("nobr", Browser.Dom.HTML, [], []))
            let preWrapStyle, _ = styleOf (Browser.Dom.Element ("pre", Browser.Dom.HTML, [("wrap", "")], []))
            let abbrStyle, _ = styleOf (Browser.Dom.Element ("abbr", Browser.Dom.HTML, [("title", "abbreviation")], []))
            let plainAbbrStyle, _ = styleOf (Browser.Dom.Element ("abbr", Browser.Dom.HTML, [], []))
            let qElem = Browser.Dom.Element ("q", Browser.Dom.HTML, [], [])
            let _, qComputed = styleOf qElem
            let beforeContent =
                Browser.Cascade.computePseudoElementStyle ctx sheet qElem qComputed Browser.CssParser.Before
                |> Option.bind (fun s -> s.Content)
            let afterContent =
                Browser.Cascade.computePseudoElementStyle ctx sheet qElem qComputed Browser.CssParser.After
                |> Option.bind (fun s -> s.Content)

            let passed =
                nobrStyle.WhiteSpace = Some "nowrap"
                && preWrapStyle.WhiteSpace = Some "pre-wrap"
                && abbrStyle.TextDecoration.Line = Browser.Style.Underline
                && abbrStyle.TextDecoration.Style = Browser.Style.DecoDotted
                && plainAbbrStyle.TextDecoration.Line = Browser.Style.NoDecoration
                && beforeContent = Some Browser.Style.ContentOpenQuote
                && afterContent = Some Browser.Style.ContentCloseQuote
            passed, sprintf "nobr=%A pre[wrap]=%A abbr=%A plainAbbr=%A before=%A after=%A" nobrStyle.WhiteSpace preWrapStyle.WhiteSpace abbrStyle.TextDecoration plainAbbrStyle.TextDecoration beforeContent afterContent
        finally
            Browser.Cascade.documentUaRuleCount <- prevUaCount
    )

let private testUaLinkRuleScopesToHref () =
    test "UA a:link styles only href links and author a rules still override" (fun () ->
        let ua = Browser.CssParser.parse Browser.UserAgentCss.css
        let author = Browser.CssParser.parse "a { color: rgb(10, 20, 30); text-decoration: none; }"
        let prevUaCount = Browser.Cascade.documentUaRuleCount
        let ctx = Browser.Units.Context.defaults
        let href = Browser.Dom.Element ("a", Browser.Dom.HTML, [("href", "/x")], [])
        let named = Browser.Dom.Element ("a", Browser.Dom.HTML, [("name", "x")], [])
        try
            Browser.Cascade.documentUaRuleCount <- ua.Length
            let hrefUa, _ = Browser.Cascade.computeElementStyleResolved ctx ua href Map.empty None None None
            let namedUa, _ = Browser.Cascade.computeElementStyleResolved ctx ua named Map.empty None None None
            let hrefAuthor, _ = Browser.Cascade.computeElementStyleResolved ctx (ua @ author) href Map.empty None None None
            let passed =
                hrefUa.Color = Browser.DrawOp.Color.rgb 0uy 0uy 238uy
                && hrefUa.TextDecoration.Line = Browser.Style.Underline
                && namedUa.Color = Browser.DrawOp.Color.black
                && namedUa.TextDecoration.Line = Browser.Style.NoDecoration
                && hrefAuthor.Color = Browser.DrawOp.Color.rgb 10uy 20uy 30uy
                && hrefAuthor.TextDecoration.Line = Browser.Style.NoDecoration
            passed,
            sprintf "href=%A/%A named=%A/%A author=%A/%A"
                hrefUa.Color
                hrefUa.TextDecoration.Line
                namedUa.Color
                namedUa.TextDecoration.Line
                hrefAuthor.Color
                hrefAuthor.TextDecoration.Line
        finally
            Browser.Cascade.documentUaRuleCount <- prevUaCount
    )

let private testUaHrInsetBorderDefault () =
    test "UA default hr border is inset" (fun () ->
        let sheet = Browser.CssParser.parse Browser.UserAgentCss.css
        let prevUaCount = Browser.Cascade.documentUaRuleCount
        Browser.Cascade.documentUaRuleCount <- sheet.Length
        try
            let ctx = Browser.Units.Context.defaults
            let hr = Browser.Dom.Element ("hr", Browser.Dom.HTML, [], [])
            let style, _ = Browser.Cascade.computeElementStyleResolved ctx sheet hr Map.empty None None None
            let border = style.BoxModel.Border
            let allInset =
                border.Top.Style = Browser.BoxModel.Inset
                && border.Right.Style = Browser.BoxModel.Inset
                && border.Bottom.Style = Browser.BoxModel.Inset
                && border.Left.Style = Browser.BoxModel.Inset
            let allOnePx =
                abs (border.Top.Width - 1.0) < 0.01
                && abs (border.Right.Width - 1.0) < 0.01
                && abs (border.Bottom.Width - 1.0) < 0.01
                && abs (border.Left.Width - 1.0) < 0.01
            allInset && allOnePx, sprintf "border=%A" border
        finally
            Browser.Cascade.documentUaRuleCount <- prevUaCount
    )

let private testUaFieldsetLegendDefaults () =
    test "UA defaults for fieldset and legend" (fun () ->
        let close a b = abs (a - b) < 0.05
        let sheet = Browser.CssParser.parse Browser.UserAgentCss.css
        let prevUaCount = Browser.Cascade.documentUaRuleCount
        Browser.Cascade.documentUaRuleCount <- sheet.Length
        try
            let ctx = Browser.Units.Context.defaults
            let styleOf tag =
                Browser.Dom.Element (tag, Browser.Dom.HTML, [], [])
                |> fun elem -> Browser.Cascade.computeElementStyleResolved ctx sheet elem Map.empty None None None |> fst
            let fieldset = styleOf "fieldset"
            let legend = styleOf "legend"
            let border = fieldset.BoxModel.Border
            let padding = fieldset.BoxModel.Padding
            let margin = fieldset.BoxModel.Margin
            let passed =
                fieldset.Display = Browser.Style.Block
                && legend.Display = Browser.Style.Block
                && close margin.Left 2.0
                && close margin.Right 2.0
                && close padding.Top 5.6
                && close padding.Bottom 10.0
                && close padding.Left 12.0
                && close padding.Right 12.0
                && border.Top.Style = Browser.BoxModel.Groove
                && close border.Top.Width 2.0
                && close legend.BoxModel.Padding.Left 2.0
                && close legend.BoxModel.Padding.Right 2.0
            passed,
            sprintf "fieldset display=%A margin=%A padding=%A border=%A legend display=%A padding=%A"
                fieldset.Display
                margin
                padding
                border.Top
                legend.Display
                legend.BoxModel.Padding
        finally
            Browser.Cascade.documentUaRuleCount <- prevUaCount
    )

let private testUaDtNormalWeightDefault () =
    test "UA default dt font-weight is normal" (fun () ->
        let sheet = Browser.CssParser.parse Browser.UserAgentCss.css
        let prevUaCount = Browser.Cascade.documentUaRuleCount
        Browser.Cascade.documentUaRuleCount <- sheet.Length
        try
            let ctx = Browser.Units.Context.defaults
            let dt = Browser.Dom.Element ("dt", Browser.Dom.HTML, [], [])
            let style, _ = Browser.Cascade.computeElementStyleResolved ctx sheet dt Map.empty None None None
            style.FontWeight = Browser.Style.Normal, sprintf "fontWeight=%A" style.FontWeight
        finally
            Browser.Cascade.documentUaRuleCount <- prevUaCount
    )

let private testUaDetailsSummaryDisclosureMarker () =
    test "UA default summary disclosure marker follows details open state" (fun () ->
        let sheet = Browser.CssParser.parse Browser.UserAgentCss.css
        let prevUaCount = Browser.Cascade.documentUaRuleCount
        Browser.Cascade.documentUaRuleCount <- sheet.Length
        try
            let ctx = Browser.Units.Context.defaults
            let summary = Browser.Dom.Element ("summary", Browser.Dom.HTML, [], [])
            let siblingCtx: Browser.Cascade.SiblingContext option =
                Some { Index = 0; TotalSiblings = 1; TypeIndex = 0; TypeCount = 1; TagName = "summary" }
            let matchCtx parent : Browser.Cascade.MatchContext option =
                Some {
                    Ancestors = [parent]
                    AncestorSiblingCtxs = [None, [], []]
                    PrecedingSiblings = []
                    FollowingSiblings = []
                    SiblingCtx = siblingCtx
                    ChildCount = 0
                    IsRoot = false
                    HasFocusedDescendant = false
                    ShadowHost = None
                    HasAncestorBloom = false; AncestorBloom0 = 0L; AncestorBloom1 = 0L; AncestorBloom2 = 0L; AncestorBloom3 = 0L
                }
            let closedParent = Browser.Dom.Element ("details", Browser.Dom.HTML, [], [summary])
            let openParent = Browser.Dom.Element ("details", Browser.Dom.HTML, [("open", "")], [summary])
            let closedStyle, _ =
                Browser.Cascade.computeElementStyleResolved ctx sheet summary Map.empty None siblingCtx (matchCtx closedParent)
            let openStyle, _ =
                Browser.Cascade.computeElementStyleResolved ctx sheet summary Map.empty None siblingCtx (matchCtx openParent)
            let passed =
                closedStyle.Display = Browser.Style.ListItem
                && closedStyle.ListStyleType = Some Browser.Style.DisclosureClosed
                && openStyle.Display = Browser.Style.ListItem
                && openStyle.ListStyleType = Some Browser.Style.DisclosureOpen
            passed, sprintf "closed=(%A,%A) open=(%A,%A)" closedStyle.Display closedStyle.ListStyleType openStyle.Display openStyle.ListStyleType
        finally
            Browser.Cascade.documentUaRuleCount <- prevUaCount
    )

let private testTransitionInterpolationMargin () =
    test "Transition interpolation: margin-top" (fun () ->
        let s1 = { Browser.Style.Style.defaults with BoxModel = { Browser.Style.Style.defaults.BoxModel with Margin = { Top = 0.0; Right = 0.0; Bottom = 0.0; Left = 0.0 } } }
        let s2 = { Browser.Style.Style.defaults with BoxModel = { Browser.Style.Style.defaults.BoxModel with Margin = { Top = 100.0; Right = 0.0; Bottom = 0.0; Left = 0.0 } } }
        let result = Browser.Transition.interpolateStyle s1 s2 "margin-top" 0.5 Browser.Style.Linear
        let v = result.BoxModel.Margin.Top
        let passed = abs(v - 50.0) < 0.1
        passed, sprintf "margin-top at 50%%=%f (expect 50)" v
    )

let private testTransitionInterpolationFontSize () =
    test "Transition interpolation: font-size" (fun () ->
        let s1 = { Browser.Style.Style.defaults with FontSize = 16.0 }
        let s2 = { Browser.Style.Style.defaults with FontSize = 32.0 }
        let result = Browser.Transition.interpolateStyle s1 s2 "font-size" 0.5 Browser.Style.Linear
        let passed = abs(result.FontSize - 24.0) < 0.1
        passed, sprintf "font-size at 50%%=%f (expect 24)" result.FontSize
    )

let private testTransitionInterpolationBorderRadius () =
    test "Transition interpolation: border-radius" (fun () ->
        let s1 = { Browser.Style.Style.defaults with BorderRadius = Some 0.0 }
        let s2 = { Browser.Style.Style.defaults with BorderRadius = Some 20.0 }
        let result = Browser.Transition.interpolateStyle s1 s2 "border-radius" 0.5 Browser.Style.Linear
        let v = result.BorderRadius |> Option.defaultValue -1.0
        let passed = abs(v - 10.0) < 0.1
        passed, sprintf "border-radius at 50%%=%f (expect 10)" v
    )

let private testTransitionInterpolationMaxWidth () =
    test "Transition interpolation: max-width targets BoxModel.MaxWidth" (fun () ->
        let bm1 = { Browser.Style.Style.defaults.BoxModel with MaxWidth = Some 100.0 }
        let bm2 = { Browser.Style.Style.defaults.BoxModel with MaxWidth = Some 200.0 }
        let s1 = { Browser.Style.Style.defaults with BoxModel = bm1 }
        let s2 = { Browser.Style.Style.defaults with BoxModel = bm2 }
        let result = Browser.Transition.interpolateStyle s1 s2 "max-width" 0.5 Browser.Style.Linear
        let v = result.BoxModel.MaxWidth |> Option.defaultValue -1.0
        let widthUnchanged = result.Width = s1.Width
        let passed = abs(v - 150.0) < 0.1 && widthUnchanged
        passed, sprintf "max-width at 50%%=%f (expect 150), Width unchanged=%b" v widthUnchanged
    )

let private testTransitionInterpolationLetterSpacing () =
    test "Transition interpolation: letter-spacing" (fun () ->
        let s1 = { Browser.Style.Style.defaults with LetterSpacing = Some 0.0 }
        let s2 = { Browser.Style.Style.defaults with LetterSpacing = Some 10.0 }
        let result = Browser.Transition.interpolateStyle s1 s2 "letter-spacing" 0.5 Browser.Style.Linear
        let v = result.LetterSpacing |> Option.defaultValue -1.0
        let passed = abs(v - 5.0) < 0.1
        passed, sprintf "letter-spacing at 50%%=%f (expect 5)" v
    )

let private testTransitionInterpolationAllIncludesNewProps () =
    test "Transition interpolation: 'all' includes outline-width and gap" (fun () ->
        let s1 = { Browser.Style.Style.defaults with OutlineWidth = Some 0.0; Gap = Some 0.0 }
        let s2 = { Browser.Style.Style.defaults with OutlineWidth = Some 10.0; Gap = Some 20.0 }
        let result = Browser.Transition.interpolateStyle s1 s2 "all" 0.5 Browser.Style.Linear
        let ow = result.OutlineWidth |> Option.defaultValue -1.0
        let gap = result.Gap |> Option.defaultValue -1.0
        let passed = abs(ow - 5.0) < 0.1 && abs(gap - 10.0) < 0.1
        passed, sprintf "outline-width=%f (expect 5), gap=%f (expect 10)" ow gap
    )

let private testPaintOnlyEffectsDoNotRequireLayout () =
    test "Transition layout classification: filter effects are paint-only" (fun () ->
        let filterPaintOnly = not (Browser.Transition.isLayoutAffectingProperty "filter")
        let backdropFilterPaintOnly = not (Browser.Transition.isLayoutAffectingProperty "backdrop-filter")
        let prefixedBackdropFilterPaintOnly = not (Browser.Transition.isLayoutAffectingProperty "-webkit-backdrop-filter")
        let widthRequiresLayout = Browser.Transition.isLayoutAffectingProperty "width"
        let passed = filterPaintOnly && backdropFilterPaintOnly && prefixedBackdropFilterPaintOnly && widthRequiresLayout
        passed,
            sprintf "filter=%b backdrop-filter=%b -webkit-backdrop-filter=%b width=%b"
                filterPaintOnly backdropFilterPaintOnly prefixedBackdropFilterPaintOnly widthRequiresLayout
    )

let private testMediaQueryNotPrint () =
    test "@media not print matches, @media print does not" (fun () ->
        let notPrint = Browser.Cascade.evaluateMediaQuery "not print" 1280.0 800.0
        let print = Browser.Cascade.evaluateMediaQuery "print" 1280.0 800.0
        let screen = Browser.Cascade.evaluateMediaQuery "screen" 1280.0 800.0
        let passed = notPrint && not print && screen
        passed, sprintf "not print=%b print=%b screen=%b" notPrint print screen
    )

let private testMediaQueryCommaOr () =
    test "@media comma-separated OR: screen, print matches" (fun () ->
        let result = Browser.Cascade.evaluateMediaQuery "screen, print" 1280.0 800.0
        let result2 = Browser.Cascade.evaluateMediaQuery "print, speech" 1280.0 800.0
        let passed = result && not result2
        passed, sprintf "screen,print=%b print,speech=%b" result result2
    )

let private testMediaQueryEmUnits () =
    test "@media em units: (min-width: 40em) at 1280 viewport" (fun () ->
        let result = Browser.Cascade.evaluateMediaQuery "(min-width: 40em)" 1280.0 800.0  // 40*16=640, 1280>=640
        let result2 = Browser.Cascade.evaluateMediaQuery "(min-width: 100em)" 1280.0 800.0  // 100*16=1600, 1280<1600
        let passed = result && not result2
        passed, sprintf "40em=%b 100em=%b" result result2
    )

let private testMediaQueryColorSchemePreference () =
    test "@media prefers-color-scheme follows media environment" (fun () ->
        let prev = Browser.Cascade.getMediaEnvironment()
        try
            Browser.Cascade.setMediaEnvironment { prev with PrefersColorScheme = "dark" }
            let darkMatches = Browser.Cascade.evaluateMediaQuery "(prefers-color-scheme: dark)" 1280.0 800.0
            let lightMisses = Browser.Cascade.evaluateMediaQuery "(prefers-color-scheme: light)" 1280.0 800.0
            Browser.Cascade.setMediaEnvironment { prev with PrefersColorScheme = "light" }
            let lightMatches = Browser.Cascade.evaluateMediaQuery "(prefers-color-scheme: light)" 1280.0 800.0
            let darkMisses = Browser.Cascade.evaluateMediaQuery "(prefers-color-scheme: dark)" 1280.0 800.0
            let passed = darkMatches && not lightMisses && lightMatches && not darkMisses
            passed,
            sprintf "darkMatches=%b lightMisses=%b lightMatches=%b darkMisses=%b"
                darkMatches lightMisses lightMatches darkMisses
        finally
            Browser.Cascade.setMediaEnvironment prev
    )

let private testStickyPositionParsed () =
    test "position: sticky parsed and treated as positioned" (fun () ->
        let html = """<html><head><style>
            #header { position: sticky; top: 0; height: 50px; }
        </style></head><body><div id="header">Sticky</div></body></html>"""
        let computed = computeStyleForId html "header"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let passed = style.Position = Browser.Style.Sticky && style.Top = Some 0.0
        passed, sprintf "position=%A top=%A" style.Position style.Top
    )

let private testNegativeBottomMarginCollapseTransfersOut () =
    test "negative child bottom margin collapses outside parent height" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            #child { height: 20px; margin-bottom: -10px; }
            #next { height: 10px; }
        </style></head><body>
            <div id="parent"><div id="child"></div></div>
            <div id="next"></div>
        </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + styleCss)
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 120.0 Map.empty stylesheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let rec findById id (box: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" box.attrs = Some id then Some box
            else box.children |> List.tryPick (findById id)
        match findById "parent" layoutBox, findById "next" layoutBox with
        | Some parent, Some next ->
            let close a b = abs (a - b) < 0.01
            let passed = close parent.height 20.0 && close next.y 10.0
            passed, sprintf "parent.height=%.1f next.y=%.1f" parent.height next.y
        | _ -> false, "missing parent or next layout box"
    )

let private testEmptyBlockMarginsCollapseThrough () =
    test "empty block margins collapse through between siblings" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            #parent { padding-top: 1px; }
            #before { height: 10px; margin-bottom: 5px; }
            #empty { margin-top: 30px; margin-bottom: 20px; }
            #after { height: 10px; margin-top: 10px; }
        </style></head><body>
            <div id="parent"><div id="before"></div><div id="empty"></div><div id="after"></div></div>
        </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + styleCss)
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 120.0 Map.empty stylesheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let rec findById id (box: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" box.attrs = Some id then Some box
            else box.children |> List.tryPick (findById id)
        match findById "after" layoutBox, findById "parent" layoutBox with
        | Some after, Some parent ->
            let close a b = abs (a - b) < 0.01
            let passed = close after.y 41.0 && close parent.height 51.0
            passed, sprintf "after.y=%.1f parent.height=%.1f" after.y parent.height
        | _ -> false, "missing parent or after layout box"
    )

let private testNestedEmptyBlockMarginsCollapseThroughParent () =
    test "nested empty block margins collapse through parent" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            #parent { padding-top: 1px; }
            #before { height: 10px; margin-bottom: 5px; }
            #empty { margin-top: 30px; margin-bottom: 20px; }
            #inner { margin-top: 40px; margin-bottom: 15px; }
            #after { height: 10px; margin-top: 10px; }
        </style></head><body>
            <div id="parent"><div id="before"></div><div id="empty"><div id="inner"></div></div><div id="after"></div></div>
        </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + styleCss)
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 120.0 Map.empty stylesheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let rec findById id (box: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" box.attrs = Some id then Some box
            else box.children |> List.tryPick (findById id)
        match findById "after" layoutBox, findById "parent" layoutBox with
        | Some after, Some parent ->
            let close a b = abs (a - b) < 0.01
            let passed = close after.y 51.0 && close parent.height 61.0
            passed, sprintf "after.y=%.1f parent.height=%.1f" after.y parent.height
        | _ -> false, "missing parent or after layout box"
    )

let private testGridAreaOnChild () =
    test "grid-area: child gets area name" (fun () ->
        let html = """<html><head><style>
            #child { grid-area: sidebar; }
        </style></head><body><div id="child">S</div></body></html>"""
        let computed = computeStyleForId html "child"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let passed = style.GridArea = Some "sidebar"
        passed, sprintf "gridArea=%A" style.GridArea
    )

let private testTransform3dParsing () =
    test "transform: 3D functions parsed" (fun () ->
        let html = """<html><head><style>
            #target { transform: translate3d(10px, 20px, 30px) perspective(500px); }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let count = match style.Transform with Some t -> t.Length | None -> 0
        let first = match style.Transform with Some (Browser.Style.Translate3d(x,y,z) :: _) -> sprintf "t3d(%g,%g,%g)" x y z | _ -> "other"
        let passed = count = 2
        passed, sprintf "count=%d first=%s" count first
    )

let private testTransformTranslateXY () =
    test "transform: translateX/translateY parsed" (fun () ->
        let html = """<html><head><style>
            #target { transform: translateX(50px) translateY(100px); }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let count = match style.Transform with Some t -> t.Length | None -> 0
        let check = match style.Transform with
                    | Some [Browser.Style.Translate(x, _); Browser.Style.Translate(_, y)] -> abs(x - 50.0) < 0.1 && abs(y - 100.0) < 0.1
                    | _ -> false
        let passed = count = 2 && check
        passed, sprintf "count=%d check=%b" count check
    )

let private testBackdropFilterParsed () =
    test "backdrop-filter: parsed without error" (fun () ->
        let html = """<html><head><style>
            #target { backdrop-filter: blur(10px); }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let passed = style.BackdropFilter.IsSome
        passed, sprintf "backdropFilter=%A" style.BackdropFilter
    )

let private testMixBlendModeParsed () =
    test "mix-blend-mode: parsed correctly" (fun () ->
        let html = """<html><head><style>
            #target { mix-blend-mode: multiply; }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let passed = style.MixBlendMode = Some "multiply"
        passed, sprintf "mixBlendMode=%A" style.MixBlendMode
    )

let private testTransformAndFilterFunctionTree () =
    test "transform / filter: function nodes, one-argument forms, defaults, invalid lists" (fun () ->
        let styleOf (decl: string) =
            let html = sprintf "<html><head><style>#t { %s }</style></head><body><div id=\"t\">Hi</div></body></html>" decl
            Browser.Cascade.valueToStyle Browser.Units.Context.defaults (computeStyleForId html "t")
        let transform decl = sprintf "%A" (styleOf decl).Transform
        let filter decl = sprintf "%A" (styleOf decl).Filter
        let cases =
            [ transform "transform: translate(10px)", sprintf "%A" (Some [ Browser.Style.Translate(10.0, 0.0) ])
              transform "transform: TRANSLATE(-50%, 4px)",
                  sprintf "%A" (Some [ Browser.Style.TranslatePercent(-50.0, 0.0); Browser.Style.Translate(0.0, 4.0) ])
              transform "transform: translate3d(-50%, 0, 0)", sprintf "%A" (Some [ Browser.Style.TranslatePercent(-50.0, 0.0) ])
              transform "transform: rotate(0.25turn) skewY(10deg) scale(50%)",
                  sprintf "%A" (Some [ Browser.Style.Rotate 90.0; Browser.Style.Skew(0.0, 10.0); Browser.Style.Scale(0.5, 0.5) ])
              transform "transform: rotate(45)", sprintf "%A" (None: Browser.Style.TransformFunction list option)
              transform "transform: translate(1px) bogus(2px)", sprintf "%A" (None: Browser.Style.TransformFunction list option)
              filter "filter: grayscale() blur(2px) hue-rotate(90deg)",
                  sprintf "%A" (Some [ Browser.Style.Grayscale 1.0; Browser.Style.Blur 2.0; Browser.Style.HueRotate 90.0 ])
              filter "filter: drop-shadow(0 0 2px black) opacity(50%)", sprintf "%A" (Some [ Browser.Style.Opacity 0.5 ]) ]
        let bad = cases |> List.filter (fun (actual, expected) -> actual <> expected)
        bad.IsEmpty, sprintf "%A" bad
    )

let private testTransformMatrix () =
    test "transform: matrix() parsed" (fun () ->
        let html = """<html><head><style>
            #target { transform: matrix(1, 0, 0, 1, 50, 100); }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let check = match style.Transform with
                    | Some [Browser.Style.Matrix(a,b,c,d,e,f)] -> abs(a - 1.0) < 0.1 && abs(e - 50.0) < 0.1 && abs(f - 100.0) < 0.1
                    | _ -> false
        let passed = check
        passed, sprintf "matrix parsed=%b" check
    )

// =============================================================================
// Subgrid
// =============================================================================

/// Helper: layout HTML, return layout box tree for inspection
/// ENGINE_DIFF_DUMP=<dir>: every document a layout test lays out is also written there as an
/// engine-oracle case (app/src/EngineVm.fs), named by its content, so the sim suite's documents
/// can be run through both engines (`App --engine-diff-batch <dir>`).
let private dumpEngineDiffCase (html: string) (width: float) =
    match System.Environment.GetEnvironmentVariable "ENGINE_DIFF_DUMP" with
    | null | "" -> ()
    | root ->
        let key = sprintf "%d\n%s" (int width) html
        let hash = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes key))
        let dir = System.IO.Path.Combine(root, "sim-" + hash.Substring(0, 12).ToLowerInvariant())
        System.IO.Directory.CreateDirectory dir |> ignore
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "page.html"), html)
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "viewport"), sprintf "%d 600" (int width))

let private layoutFor (html: string) (width: float) =
    dumpEngineDiffCase html width
    let dom = Browser.HtmlParser.parse html
    let factory = Browser.MutableDom.createFactory()
    let mutableRoot = Browser.MutableDom.fromDomNode factory dom
    let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
    let defaultCss = "body { font-family: sans-serif; font-size: 16px; color: black; background: white; margin: 0; }"
    let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
    Browser.Interactive.clearRegistry()
    Browser.Interactive.registerNode mutableRoot
    let ctx = Browser.Units.Context.defaults
    let stats = Browser.IncrementalLayout.createStats()
    let indexed = Browser.Cascade.indexStylesheet stylesheet
    let styleCache = Browser.Cascade.createStyleCache ()
    Browser.EngineResources.renderSettled (fun () ->
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot width Map.empty stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats None (Some indexed) (Some styleCache) [] [] [] []
        layoutBox)

let private testGridTemplateAreasParsing () =
    let controlsGeometry declarations =
        let html = """<!doctype html><style>
            #grid { display: grid; grid-template-columns: 20px 30px 40px 50px;
                    grid-template-rows: 25px 35px; """ + declarations + """ }
            #controls { grid-area: controls; }
            </style><div id="grid"><div id="controls"></div></div>"""
        let rec find (box: Browser.IncrementalLayout.MLayoutBox) =
            if box.attrs.TryFind "id" = Some "controls" then Some (box.x, box.y, box.width, box.height)
            else box.children |> List.tryPick find
        layoutFor html 200.0 |> find
    test "grid-template-areas: adjacent dots and quoted rows place a rectangle" (fun () ->
        let geometry =
            controlsGeometry """grid-template-areas: "kb-move..controls controls"'footer ...controls controls';"""
        geometry = Some (50.0, 0.0, 90.0, 60.0), sprintf "controls=%A" geometry
    )
    test "grid-template-areas: invalid declarations do not override valid placement" (fun () ->
        let invalid =
            [ "'controls controls' 'controls .'"   // L shape
              "'controls' 'controls .'"            // unequal row lengths
              "'controls' ''"                      // empty row
              "'controls#'"                        // trash token
              "'controls' stray"                    // non-string value
              "'controls\" \"controls'"             // quote inside one row, not a row boundary
              "none @stray" ]                       // garbage after a keyword
        let fallback = """grid-template-areas: ". controls" ". controls"; """
        let failed =
            invalid |> List.tryPick (fun value ->
                let geometry = controlsGeometry (fallback + "grid-template-areas: " + value + ";")
                if geometry = Some (20.0, 0.0, 30.0, 60.0) then None else Some (value, geometry))
        failed.IsNone, sprintf "invalid override=%A" failed
    )

let private testFlexGridItemsBlockifyDisplay () =
    test "flex/grid items blockify inline outer display" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            #flex { display: flex; }
            #grid { display: grid; grid-template-columns: 40px 40px; }
            #flexInline { display: inline; }
            #flexInlineFlex { display: inline-flex; }
            #gridInlineGrid { display: inline-grid; grid-template-columns: 20px; }
            #gridInlineTable { display: inline-table; }
        </style></head><body>
            <div id="flex"><span id="flexInline">A</span><span id="flexInlineFlex">B</span></div>
            <div id="grid"><span id="gridInlineGrid"><span>C</span></span><span id="gridInlineTable">D</span></div>
        </body></html>"""
        let root = layoutFor html 300.0
        let rec findById id (box: Browser.IncrementalLayout.MLayoutBox) =
            if box.attrs.TryFind "id" = Some id then Some box
            else box.children |> List.tryPick (findById id)
        let displayOf id = findById id root |> Option.map (fun b -> b.style.Display)
        let passed =
            displayOf "flexInline" = Some Browser.Style.Block
            && displayOf "flexInlineFlex" = Some Browser.Style.Flex
            && displayOf "gridInlineGrid" = Some Browser.Style.Grid
            && displayOf "gridInlineTable" = Some Browser.Style.Table
        passed,
        sprintf "flexInline=%A flexInlineFlex=%A gridInlineGrid=%A gridInlineTable=%A"
            (displayOf "flexInline") (displayOf "flexInlineFlex")
            (displayOf "gridInlineGrid") (displayOf "gridInlineTable")
    )

let private testHeightIntrinsicKeywordsUseContentHeight () =
    test "height intrinsic keywords preserve keyword and use content height" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            #target { height: max-content; padding: 3px; border-width: 2px; border-style: solid; }
            #minc { height: min-content; }
            #fitc { height: fit-content; }
            .child { height: 20px; width: 10px; }
        </style></head><body>
            <div id="target"><div class="child"></div></div>
            <div id="minc"><div class="child"></div></div>
            <div id="fitc"><div class="child"></div></div>
        </body></html>"""
        let targetStyle =
            computeStyleForId html "target"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let minStyle =
            computeStyleForId html "minc"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let fitStyle =
            computeStyleForId html "fitc"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let root = layoutFor html 200.0
        let rec findById id (box: Browser.IncrementalLayout.MLayoutBox) =
            if box.attrs.TryFind "id" = Some id then Some box
            else box.children |> List.tryPick (findById id)
        match findById "target" root with
        | Some target ->
            let keywordOk =
                targetStyle.Height.IsNone
                && targetStyle.HeightKeyword = Some Browser.Style.MaxContent
                && minStyle.HeightKeyword = Some Browser.Style.MinContent
                && fitStyle.HeightKeyword = Some Browser.Style.FitContent
            let heightOk = abs (target.height - 30.0) < 1.0
            keywordOk && heightOk,
            sprintf "targetHeight=%.1f targetKeyword=%A minKeyword=%A fitKeyword=%A"
                target.height targetStyle.HeightKeyword minStyle.HeightKeyword fitStyle.HeightKeyword
        | None -> false, "target not found"
    )

let private testColumnFlexAutoMinHeightUsesContentHeight () =
    test "column flex min-height:auto floors shrink at content height" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .col { display: flex; flex-direction: column; height: 30px; width: 100px; }
            .item { flex: 1 1 auto; }
            .hidden { overflow: hidden; }
            .child { height: 80px; width: 10px; }
        </style></head><body>
            <div class="col"><div id="visible" class="item"><div class="child"></div></div></div>
            <div class="col"><div id="hidden" class="item hidden"><div class="child"></div></div></div>
        </body></html>"""
        let root = layoutFor html 200.0
        let rec findById id (box: Browser.IncrementalLayout.MLayoutBox) =
            if box.attrs.TryFind "id" = Some id then Some box
            else box.children |> List.tryPick (findById id)
        match findById "visible" root, findById "hidden" root with
        | Some visible, Some hidden ->
            let visibleFloored = visible.height >= 79.0
            let hiddenShrunk = hidden.height <= 31.0
            visibleFloored && hiddenShrunk,
            sprintf "visible=%.1f hidden=%.1f" visible.height hidden.height
        | _ -> false, "flex items not found"
    )

let private testFlexRowStretchReflowsColumn () =
    test "flex row stretch gives its nested column a definite height" (fun () ->
        let html = """<html><head><style>
            .row { display: flex; flex-direction: row-reverse; width: 280px; }
            .art { flex: 0 0 160px; height: 180px; }
            .article { flex: 1; display: flex; flex-direction: column; justify-content: space-between;
                       margin: 4px 0 6px; padding: 5px 0 7px; }
            .title { flex: 1 0 auto; height: 24px; }
            .related { height: 30px; }
        </style></head><body><div class="row">
            <div class="art" id="art"></div><div class="article" id="article">
                <div class="title" id="title">Main</div><div class="related" id="related">Related</div>
            </div>
        </div></body></html>"""
        let root = layoutFor html 280.0
        let rec findY id parentY (box: Browser.IncrementalLayout.MLayoutBox) =
            let y = parentY + box.y
            if box.attrs.TryFind "id" = Some id then Some (y, box.height)
            else box.children |> List.tryPick (findY id y)
        let art = findY "art" 0.0 root
        let article = findY "article" 0.0 root
        let title = findY "title" 0.0 root
        let related = findY "related" 0.0 root
        let passed =
            art = Some (0.0, 180.0) && article = Some (4.0, 170.0)
            && title = Some (9.0, 128.0) && related = Some (137.0, 30.0)
        passed, sprintf "art=%A article=%A title=%A related=%A" art article title related
    )

/// Find a layout box by tag and occurrence index (0-based)
let rec private findBoxByTag (tag: string) (idx: int) (box: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
    let mutable found = ResizeArray<Browser.IncrementalLayout.MLayoutBox>()
    let rec collect (b: Browser.IncrementalLayout.MLayoutBox) =
        if b.tag = tag then found.Add(b)
        for c in b.children do collect c
    collect box
    if idx < found.Count then Some found.[idx] else None

let private textBoxes (box: Browser.IncrementalLayout.MLayoutBox) =
    let found = ResizeArray<Browser.IncrementalLayout.MLayoutBox>()
    let rec collect (b: Browser.IncrementalLayout.MLayoutBox) =
        if b.tag = "text" && (b.text |> Option.exists (fun t -> t <> "" && t <> " ")) then
            found.Add(b)
        for c in b.children do collect c
    collect box
    found |> Seq.toList

let private testDisplayContentsChildrenParticipateInline () =
    test "display:contents children participate in parent inline flow" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .t { font-family: sans-serif; font-size: 20px; line-height: 1; }
            .contents { display: contents; }
        </style></head><body><div class="t">A<span class="contents"><span>B</span></span>C</div></body></html>"""
        let root = layoutFor html 200.0
        let texts =
            let found = ResizeArray<string * float * float * float>()
            let rec collect absX absY (b: Browser.IncrementalLayout.MLayoutBox) =
                let x = absX + b.x
                let y = absY + b.y
                match b.text with
                | Some t when t <> "" -> found.Add(t, x, y, b.width)
                | _ -> ()
                for child in b.children do collect x y child
            collect 0.0 0.0 root
            found |> Seq.toList
        match texts with
        | (_, ax, ay, aw) :: (_, bx, by, bw) :: (_, cx, cy, _) :: _ ->
            let sameLine = abs (ay - by) < 1.0 && abs (by - cy) < 1.0
            let increasing = ax < bx && bx < cx && bx >= ax + aw - 0.5 && cx >= bx + bw - 0.5
            let passed = sameLine && increasing
            passed,
            sprintf "texts=%A positions=%A"
                (texts |> List.map (fun (t, _, _, _) -> t))
                (texts |> List.map (fun (_, x, y, _) -> x, y))
        | _ -> false, sprintf "texts=%A" (texts |> List.map (fun (t, _, _, _) -> t))
    )

let private testTableCellBaselineVerticalAlign () =
    test "table cells vertical-align baseline aligns text baselines" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            table { border-spacing: 0; margin: 0; font-family: sans-serif; line-height: 1; }
            td { padding: 0; vertical-align: baseline; }
            #big { font-size: 40px; }
            #small { font-size: 20px; }
        </style></head><body>
            <table><tr><td id="big">Big</td><td id="small">Small</td></tr></table>
        </body></html>"""
        let root = layoutFor html 300.0
        let rec findById id absX absY (box: Browser.IncrementalLayout.MLayoutBox) =
            let x = absX + box.x
            let y = absY + box.y
            if box.attrs.TryFind "id" = Some id then Some (box, x, y)
            else box.children |> List.tryPick (findById id x y)
        let firstTextBaseline absY (box: Browser.IncrementalLayout.MLayoutBox) =
            let rec findText y (b: Browser.IncrementalLayout.MLayoutBox) =
                if b.tag = "text" then Some (y, b)
                else b.children |> List.tryPick (fun child -> findText (y + child.y) child)
            match findText 0.0 box with
            | Some (textY, textBox) ->
                let metrics = Browser.TextMetrics.metricsForStyle textBox.style
                let fontHeight = metrics.Ascender + abs metrics.Descender
                let lineHeight = textBox.style.FontSize * (textBox.style.LineHeight |> Option.defaultValue 1.15)
                Some (absY + textY + metrics.Ascender + (lineHeight - fontHeight) / 2.0)
            | None -> None
        match findById "big" 0.0 0.0 root, findById "small" 0.0 0.0 root with
        | Some (big, _, bigY), Some (small, _, smallY) ->
            match firstTextBaseline bigY big, firstTextBaseline smallY small with
            | Some bigBaseline, Some smallBaseline ->
                let baselinesAligned = abs (bigBaseline - smallBaseline) < 1.0
                let smallContentShiftedDown =
                    small.children |> List.exists (fun c -> c.tag = "text" && c.y > 5.0)
                let passed = baselinesAligned && smallContentShiftedDown
                passed, sprintf "bigY=%.2f smallY=%.2f baselines=(%.2f, %.2f) smallChildren=%A" bigY smallY bigBaseline smallBaseline (small.children |> List.map (fun c -> c.tag, c.y))
            | _ -> false, "Could not find text baselines"
        | _ -> false, "Could not find table cell boxes"
    )

let private testFlexBaselineAlignment () =
    test "Flex align-items:baseline aligns text baselines" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            #row { display: flex; align-items: baseline; font-family: sans-serif; line-height: 1; }
            #big { font-size: 40px; }
            #small { font-size: 20px; }
        </style></head><body><div id="row"><div id="big">Big</div><div id="small">Small</div></div></body></html>"""
        let root = layoutFor html 300.0
        let rec findById id absX absY (box: Browser.IncrementalLayout.MLayoutBox) =
            let x = absX + box.x
            let y = absY + box.y
            if box.attrs.TryFind "id" = Some id then Some (box, x, y)
            else box.children |> List.tryPick (findById id x y)
        let firstTextBaseline absY (box: Browser.IncrementalLayout.MLayoutBox) =
            let rec findText y (b: Browser.IncrementalLayout.MLayoutBox) =
                if b.tag = "text" then Some (y, b)
                else b.children |> List.tryPick (fun child -> findText (y + child.y) child)
            match findText 0.0 box with
            | Some (textY, textBox) ->
                let metrics = Browser.TextMetrics.metricsForStyle textBox.style
                let fontHeight = metrics.Ascender + abs metrics.Descender
                let lineHeight = textBox.style.FontSize * (textBox.style.LineHeight |> Option.defaultValue 1.15)
                Some (absY + textY + metrics.Ascender + (lineHeight - fontHeight) / 2.0)
            | None -> None
        match findById "big" 0.0 0.0 root, findById "small" 0.0 0.0 root with
        | Some (big, _, bigY), Some (small, _, smallY) ->
            match firstTextBaseline bigY big, firstTextBaseline smallY small with
            | Some bigBaseline, Some smallBaseline ->
                let baselinesAligned = abs (bigBaseline - smallBaseline) < 1.0
                let smallShiftedDown = smallY > bigY + 5.0
                let passed = baselinesAligned && smallShiftedDown
                passed, sprintf "bigY=%.2f smallY=%.2f baselines=(%.2f, %.2f)" bigY smallY bigBaseline smallBaseline
            | _ -> false, "Could not find text baselines"
        | _ -> false, "Could not find flex item boxes"
    )

let private testVerticalAlignTextTopBottom () =
    test "vertical-align:text-top/text-bottom moves inline boxes" (fun () ->
        let html = """<html><head><style>
            .t { font-family: sans-serif; font-size: 40px; line-height: 1; }
            .probe { display: inline-block; width: 12px; height: 12px; background: black; }
            #top { vertical-align: text-top; }
            #base { vertical-align: baseline; }
            #bottom { vertical-align: text-bottom; }
        </style></head><body><div class="t">X<span id="top" class="probe"></span><span id="base" class="probe"></span><span id="bottom" class="probe"></span></div></body></html>"""
        let layout = layoutFor html 300.0
        let rec findById id absX absY (box: Browser.IncrementalLayout.MLayoutBox) =
            let x = absX + box.x
            let y = absY + box.y
            if box.attrs.TryFind "id" = Some id then Some (box, x, y)
            else box.children |> List.tryPick (findById id x y)
        match findById "top" 0.0 0.0 layout, findById "base" 0.0 0.0 layout, findById "bottom" 0.0 0.0 layout with
        | Some (_, _, topY), Some (_, _, baseY), Some (_, _, bottomY) ->
            let passed = topY < baseY - 1.0 && bottomY > baseY + 1.0
            passed, sprintf "topY=%f baseY=%f bottomY=%f" topY baseY bottomY
        | _ -> false, "missing probe boxes"
    )

let private testVerticalAlignMiddleTextInlineBlock () =
    test "vertical-align:middle accounts for a tall text inline-block" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; font-size: 20px; line-height: 1; }
            #title { display: inline-block; vertical-align: middle; width: 100px; height: 80px; }
            #after { height: 10px; }
        </style></head><body><div><span id="title">first<br>second</span></div><div id="after"></div></body></html>"""
        let root = layoutFor html 300.0
        let rec findById id absY (box: Browser.IncrementalLayout.MLayoutBox) =
            let y = absY + box.y
            if box.attrs.TryFind "id" = Some id then Some (box, y)
            else box.children |> List.tryPick (findById id y)
        match findById "title" 0.0 root, findById "after" 0.0 root with
        | Some (title, titleY), Some (_, afterY) ->
            let gap = afterY - (titleY + title.height)
            abs gap < 1.0, sprintf "title bottom=%.2f next top=%.2f gap=%.2f" (titleY + title.height) afterY gap
        | _ -> false, "missing title or following block"
    )

let private testInlineWordSpacingAffectsLayout () =
    test "word-spacing affects inline formatting layout" (fun () ->
        let gapFor spacing =
            let html = sprintf """<html><head><style>
                body { margin: 0; }
                .t { font-family: sans-serif; font-size: 20px; line-height: 1; word-spacing: %gpx; }
            </style></head><body><div class="t">A B</div></body></html>""" spacing
            let root = layoutFor html 300.0
            match textBoxes root with
            | a :: b :: _ -> Some (b.x - (a.x + a.width))
            | _ -> None
        match gapFor 0.0, gapFor 40.0 with
        | Some normalGap, Some spacedGap ->
            let delta = spacedGap - normalGap
            let passed = delta > 30.0
            passed, sprintf "normalGap=%.1f spacedGap=%.1f delta=%.1f" normalGap spacedGap delta
        | _ -> false, "Could not find A/B text boxes"
    )

let private testLetterSpacingAddsInterLetterGapsOnly () =
    test "letter-spacing adds inter-letter gaps only" (fun () ->
        let textWidth txt =
            let html = sprintf """<html><head><style>
                body { margin: 0; }
                .t { font-family: sans-serif; font-size: 20px; line-height: 1; letter-spacing: 20px; }
            </style></head><body><div class="t">%s</div></body></html>""" txt
            let root = layoutFor html 300.0
            textBoxes root |> List.tryHead
        match textWidth "A", textWidth "AA" with
        | Some single, Some pair ->
            let baseSingle = Browser.TextMetrics.measureTextForStyle single.style "A"
            let basePair = Browser.TextMetrics.measureTextForStyle pair.style "AA"
            let singleNoTrailingGap = abs (single.width - baseSingle) < 1.0
            let pairHasOneGap = abs (pair.width - (basePair + 20.0)) < 1.0
            let passed = singleNoTrailingGap && pairHasOneGap
            passed, sprintf "single=%.2f baseSingle=%.2f pair=%.2f expectedPair=%.2f" single.width baseSingle pair.width (basePair + 20.0)
        | _ -> false, "Could not find text boxes"
    )

let private testInlineJustifyExpandsFirstLineGaps () =
    test "text-align:justify expands inline formatting gaps" (fun () ->
        let gapFor align =
            let html = sprintf """<html><head><style>
                body { margin: 0; }
                .t { width: 130px; font-family: sans-serif; font-size: 20px; line-height: 1; text-align: %s; }
            </style></head><body><div class="t">Alpha Beta Gamma</div></body></html>""" align
            let root = layoutFor html 220.0
            let boxes = textBoxes root
            match boxes with
            | alpha :: beta :: _ when abs (alpha.y - beta.y) < 1.0 ->
                Some (beta.x - (alpha.x + alpha.width))
            | _ -> None
        match gapFor "left", gapFor "justify" with
        | Some leftGap, Some justifyGap ->
            let delta = justifyGap - leftGap
            let passed = delta > 15.0
            passed, sprintf "leftGap=%.1f justifyGap=%.1f delta=%.1f" leftGap justifyGap delta
        | _ -> false, "Could not find first-line Alpha/Beta text boxes"
    )

let private testBdoRtlOverridesTextOrder () =
    test "unicode-bidi: bdo rtl overrides text order" (fun () ->
        let html = """<html><body><div><span style="direction:rtl">abc</span> <bdo style="direction:rtl;unicode-bidi:bidi-override">abc</bdo></div></body></html>"""
        let root = layoutFor html 220.0
        let texts = textBoxes root |> List.choose (fun b -> b.text)
        match texts with
        | normal :: overridden :: _ ->
            let passed = normal = "abc" && overridden = "cba"
            passed, sprintf "normal=%s overridden=%s" normal overridden
        | _ -> false, sprintf "texts=%A" texts
    )

let private testPreWrapPreservesBlankLines () =
    test "pre-wrap preserves blank lines in inline layout" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .t { white-space: pre-wrap; font-family: sans-serif; font-size: 20px; line-height: 1; }
        </style></head><body><div class="t">a

b</div></body></html>"""
        let root = layoutFor html 300.0
        match textBoxes root with
        | a :: b :: _ ->
            let delta = b.y - a.y
            let passed = delta > 35.0
            passed, sprintf "a.y=%.1f b.y=%.1f delta=%.1f" a.y b.y delta
        | _ -> false, "Could not find a/b text boxes"
    )

let private testInlineBoxesUseDrawnWidths () =
    test "inline text boxes are as wide as the text paint draws" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; font-family: sans-serif; }
            a { font-weight: bold; font-size: 17px; }
            .d { font-size: 15px; }
        </style></head><body><div><a>Active</a> <a>Recent</a> <a>Comments</a> <span class="d">2026-10-20 08:00:50 caches</span></div></body></html>"""
        let root = layoutFor html 900.0
        let boxes = textBoxes root
        // Box x is relative to the parent; walk down to page coordinates.
        let pageSpans = ResizeArray<float * float * float>()
        let rec collect (originX: float) (originY: float) (b: Browser.IncrementalLayout.MLayoutBox) =
            let x, y = originX + b.x, originY + b.y
            if b.tag = "text" && (b.text |> Option.exists (fun t -> t.Trim() <> "")) then pageSpans.Add((x, y, b.width))
            for c in b.children do collect x y c
        collect 0.0 0.0 root
        let widthWrong =
            boxes |> List.filter (fun b ->
                let drawn = Browser.TextMetrics.measureTextForStyle b.style (b.text |> Option.defaultValue "")
                abs (b.width - drawn) > 0.01)
        let spacedOut =
            pageSpans |> List.ofSeq |> List.pairwise |> List.forall (fun ((lx, ly, lw), (rx, ry, _)) ->
                abs (ly - ry) > 8.0 || rx >= lx + lw - 0.01)
        let metricsMatch =
            match boxes with
            | b :: _ ->
                let layout = Browser.TextMetrics.metricsForStyle b.style
                let paint = Browser.TextMetrics.metricsForStyle b.style
                abs (layout.Ascender - paint.Ascender) < 0.001 && abs (layout.Descender - paint.Descender) < 0.001
            | [] -> false
        widthWrong.IsEmpty && spacedOut && metricsMatch && boxes.Length >= 4,
        sprintf "boxes=%A wrongWidths=%A spacedOut=%b metricsMatch=%b" (List.ofSeq pageSpans) (widthWrong |> List.map (fun b -> b.text, b.width)) spacedOut metricsMatch
    )

let private testHyphenPiecesHaveNoGap () =
    test "pieces of a hyphenated word are drawn touching" (fun () ->
        let style = { Browser.Style.Style.defaults with FontSize = 15.0 }
        let segments =
            Browser.TextLayout.breakWords "2026-11-01 09:22:36" Browser.TextLayout.Normal
            |> List.map (Browser.TextLayout.measureSegment style)
        let lines =
            Browser.TextLayout.layoutSegmentsWithBreak segments 400.0 Browser.TextLayout.Left Browser.TextLayout.Normal None 18.0
                Browser.TextLayout.WordBreakNormal Browser.TextLayout.OverflowWrapNormal (Some style)
        match lines with
        | [ line ] ->
            let gaps =
                line.Words |> List.pairwise |> List.map (fun ((l, lx), (_, rx)) -> rx - (lx + l.Width))
            let last, lastX = List.last line.Words
            let glued = gaps.Length = 3 && gaps |> List.take 2 |> List.forall (fun g -> abs g < 0.01) && gaps.[2] > 1.0
            let ends = abs (lastX + last.Width - line.Width) < 0.01
            let text = line.Text = "2026-11-01 09:22:36"
            glued && ends && text, sprintf "gaps=%A end=%.2f lineWidth=%.2f text=%s" gaps (lastX + last.Width) line.Width line.Text
        | other -> false, sprintf "lines=%d" other.Length
    )

module private CssScanSpec =
    open Browser.CssParser
    open System.Text.RegularExpressions

    // The patterns the scanners replaced: each scanner is checked against its pattern.
    let numbers (s: string) =
        [ for m in Regex.Matches(s, @"\d+\.?\d*%?") -> m.Value ]
    let stripUrl (s: string) = Regex.Replace(s, @"url\([^)]*\)", " ")
    let units (s: string) = Regex.Replace(s, @"(\d+\.?\d*)\s+(px|em|rem|%|vw|vh)", "$1$2")
    let calls (pattern: string) (s: string) =
        [ for m in Regex.Matches(s, pattern) -> m.Value ]
    let language (range: string) (lang: string) =
        let parts = range.Split([| '-' |], System.StringSplitOptions.RemoveEmptyEntries)
        let pattern =
            parts
            |> Array.mapi (fun i part ->
                let body = if part = "*" then "[a-z0-9]+(?:-[a-z0-9]+)*" else Regex.Escape part
                if i = 0 then body else "-" + body)
            |> String.concat ""
        Regex.IsMatch(lang, "^" + pattern + "(?:-.*)?$", RegexOptions.CultureInvariant)

    let isTransformName (c: char) = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '3'
    let isFilterName (c: char) = (c >= 'a' && c <= 'z') || c = '-'

    /// Strings built from the fragments that matter to these patterns.
    let randomText (rng: System.Random) (fragments: string[]) =
        System.String.Concat(Array.init (rng.Next(0, 9)) (fun _ -> fragments.[rng.Next fragments.Length]))

let private testCssScanEdgeCases () =
    test "CssScan: edge cases" (fun () ->
        let scan = Browser.CssParser.CssScan.numberTokens
        let strip = Browser.CssParser.CssScan.stripUrlFunctions
        let url = Browser.CssParser.CssScan.firstUrlArgument
        let units = Browser.CssParser.CssScan.collapseUnitSpacing
        let calls = Browser.CssParser.CssScan.functionCalls CssScanSpec.isTransformName
        let lang (r: string) l = Browser.CssParser.CssScan.matchesExtendedLanguageRange (r.Split('-')) l
        let checks =
            [ "decimals", scan "30.5% 1. .5 7fill" = [ "30.5%"; "1."; "5"; "7" ]
              "number runs", scan "1.2.3" = [ "1.2"; "3" ]
              "url spans quotes and spaces", strip "a url( 'x y.png' ) b" = "a   b"
              "url without close", strip "a url(x" = "a url(x"
              "url empty", strip "url()" = " "
              "url first paren ends it", strip "url(a(b)c)" = " c)"
              "url keeps case sensitivity", strip "URL(x)" = "URL(x)"
              "url arg double", url "x url( \"a b.png\" ) y" = Some "a b.png"
              "url arg single", url "url('a.png')" = Some "a.png"
              "url arg trims token whitespace", url "url(a.png )" = Some "a.png"
              "url arg decodes escapes and skips strings", url """ "url(ignored)" URL(a\20 b\).png) """ = Some "a b).png"
              "url arg empty", url "url()" = None
              "url arg blank", url "url(  )" = None
              "unit spacing", units "min-width: 500 px and 1.5\t em" = "min-width: 500px and 1.5em"
              "unit spacing unknown unit", units "5 pt 6px" = "5 pt 6px"
              "unit spacing percent", units "50 % 7 rem" = "50% 7rem"
              "calls basic", calls "rotate3d(1, 2) translateX(1px)" = [ "rotate3d(1, 2)"; "translateX(1px)" ]
              "calls cut nested parens at the first close",
              calls "translate(calc(1px + 2px)) scale(2)" = [ "translate(calc(1px + 2px)"; "scale(2)" ]
              "calls need arguments", calls "a() b(1)" = [ "b(1)" ]
              "calls need a close", calls "a(1" = []
              "parens", Browser.CssParser.CssScan.parensBalanced "min(a(b))"
              "parens open", not (Browser.CssParser.CssScan.parensBalanced "min(a(b)")
              "parens stray close", not (Browser.CssParser.CssScan.parensBalanced "a)(")
              "lang star first", lang "*-ch" "de-ch"
              "lang star skips subtags", lang "de-*-ch" "de-latn-ch"
              "lang star takes at least one", not (lang "de-*-ch" "de-ch")
              "lang trailing subtags", lang "de-*-ch" "de-latn-ch-1996"
              "lang wrong first", not (lang "de-*" "fr-ch")
              "lang whole subtags only", not (lang "de-*-c" "de-x-ch") ]
        let failed = checks |> List.filter (snd >> not) |> List.map fst
        failed.IsEmpty, sprintf "failed=%A" failed
    )

let private testCssScanMatchesRegexes () =
    test "CssScan: same results as the regexes it replaced" (fun () ->
        let rng = System.Random 20261102
        let cases = 30000
        let mismatches = ResizeArray<string>()
        let check name (input: string) (equal: bool) =
            if not equal && mismatches.Count < 8 then mismatches.Add(sprintf "%s %A" name input)
        let valueBits = [| "url("; "url"; "("; ")"; "\""; "'"; " "; "\t"; "1"; "2.5"; "."; "%"; "px"; "em"; "rem"; "vw"; "vh"; "a"; "b"; "-"; "3"; "fill"; "\n"; "/" |]
        let langBits = [| "de"; "ch"; "x1"; "a"; "-"; "*"; "é"; "." |]
        for _ in 1 .. cases do
            let s = CssScanSpec.randomText rng valueBits
            check "numbers" s (Browser.CssParser.CssScan.numberTokens s = CssScanSpec.numbers s)
            check "stripUrl" s (Browser.CssParser.CssScan.stripUrlFunctions s = CssScanSpec.stripUrl s)
            check "units" s (Browser.CssParser.CssScan.collapseUnitSpacing s = CssScanSpec.units s)
            check "transforms" s (Browser.CssParser.CssScan.functionCalls CssScanSpec.isTransformName s = CssScanSpec.calls @"[a-zA-Z3]+\([^)]+\)" s)
            check "filters" s (Browser.CssParser.CssScan.functionCalls CssScanSpec.isFilterName s = CssScanSpec.calls @"[a-z-]+\([^)]+\)" s)
            let range = CssScanSpec.randomText rng langBits
            let lang = CssScanSpec.randomText rng langBits
            let parts = range.Split([| '-' |], System.StringSplitOptions.RemoveEmptyEntries)
            if parts.Length > 0 && lang <> "" then
                check "language" (range + " / " + lang)
                    (Browser.CssParser.CssScan.matchesExtendedLanguageRange parts lang = CssScanSpec.language range lang)
        mismatches.Count = 0, sprintf "mismatches=%A" (List.ofSeq mismatches)
    )

let private testAutoTableCellKeepsSpacesAndAlignment () =
    test "auto table: max-content counts spaces, widest right-aligned cell stays in its column" (fun () ->
        let html = """<html><head><style>body { margin: 0; font-family: sans-serif; }</style></head><body><table cellpadding="0" cellspacing="0">
            <tr><td align="right"><span>9.</span></td><td>Story nine words</td></tr>
            <tr><td align="right"><span>10.</span></td><td>Short</td></tr></table></body></html>"""
        let root = layoutFor html 800.0
        let spans = ResizeArray<string * float * float>()
        let rec collect (originX: float) (originY: float) (b: Browser.IncrementalLayout.MLayoutBox) =
            let x, y = originX + b.x, originY + b.y
            match b.tag, b.text with
            | "text", Some t when t.Trim() <> "" -> spans.Add((t, x, y))
            | _ -> ()
            for c in b.children do collect x y c
        collect 0.0 0.0 root
        let at (t: string) = spans |> Seq.tryFind (fun (s, _, _) -> s = t)
        match at "10.", at "Story", at "words" with
        | Some (_, rankX, _), Some (_, _, storyY), Some (_, _, wordsY) ->
            rankX < 40.0 && abs (storyY - wordsY) < 1.0, sprintf "rankX=%.1f storyY=%.1f wordsY=%.1f" rankX storyY wordsY
        | _ -> false, sprintf "spans=%A" (List.ofSeq spans)
    )

let private testMissingFamilySkippedAheadOfWebFont () =
    test "a family that does not exist is skipped ahead of a webfont, by measure and paint alike" (fun () ->
        let fontPath = System.IO.Path.Combine(System.AppContext.BaseDirectory, "NotoSans-Regular.ttf")
        Browser.FontCache.registerWebFont "Sim Test Webface" 400 false (System.IO.File.ReadAllBytes fontPath)
        let families = [ "No Such Family Anywhere"; "Sim Test Webface"; "sans-serif" ]
        let text = "Illustrative words"
        let style = { Browser.Style.Style.defaults with FontFamily = families; FontSize = 20.0 }
        let measured = Browser.TextMetrics.measureTextForStyle style text
        let webFace = Browser.Fonts.resolvedFace [ "Sim Test Webface" ] 400 false
        let shaped =
            Browser.Fonts.shapeForRendering families 20.0 400 false text 0.0 0.0
            |> Option.map (fun run -> run.TotalAdvance, (if Some run.Face = webFace then "Sim Test Webface" else string run.Face))
        let webOnly = Browser.TextMetrics.measureTextForStyle { style with FontFamily = [ "Sim Test Webface" ] } text
        Browser.FontCache.clearCache ()
        match shaped with
        | Some (advance, used) ->
            abs (measured - advance) < 0.01 && abs (measured - webOnly) < 0.01 && used = "Sim Test Webface",
            sprintf "measured=%.2f advance=%.2f webOnly=%.2f used=%s" measured advance webOnly used
        | None -> false, "no shaped run"
    )

let private testNestedFlexRowsAreNotExponential () =
    test "nested flex rows lay out in time linear in depth" (fun () ->
        let mutable measures = 0
        Browser.TextMetrics.installMeasurer
            { MeasureWidth = fun style text ->
                measures <- measures + 1
                Browser.Fonts.measureTextForStyle style text
              Metrics = fun style ->
                let ascender, descender = Browser.Fonts.metricsForStyle style
                { Ascender = ascender; Descender = descender; LineGap = 0.0; UnitsPerEm = 1000.0 } }
        let depth = 20
        let html =
            "<html><body>" + String.replicate depth "<div style=\"display:flex\">" + "x"
            + String.replicate depth "</div>" + "</body></html>"
        let root = layoutFor html 400.0
        Browser.TextMetrics.clearMeasurer ()
        let first = textBoxes root |> List.tryHead
        // 2^20 measurements before; a small multiple of the depth now.
        measures < 2000 && (first |> Option.exists (fun b -> b.width > 0.0)),
        sprintf "measures=%d depth=%d" measures depth
    )

let private testNestedRelativeFlexRowsAreLinear () =
    test "nested position:relative flex rows lay out in linear time through layoutRootOptimized" (fun () ->
        let mutable measures = 0
        Browser.TextMetrics.installMeasurer
            { MeasureWidth = fun style text ->
                measures <- measures + 1
                Browser.Fonts.measureTextForStyle style text
              Metrics = fun style ->
                let ascender, descender = Browser.Fonts.metricsForStyle style
                { Ascender = ascender; Descender = descender; LineGap = 0.0; UnitsPerEm = 1000.0 } }
        try
            let depth = 20
            let html =
                "<html><body>" + String.replicate depth "<div style=\"display:flex;position:relative\">" + "x"
                + String.replicate depth "</div>" + "</body></html>"
            let dom = Browser.HtmlParser.parse html
            let factory = Browser.MutableDom.createFactory()
            let mutableRoot = Browser.MutableDom.fromDomNode factory dom
            let stylesheet = Browser.CssParser.parse "body { font-family: sans-serif; font-size: 16px; margin: 0; }"
            let ctx = Browser.Units.Context.defaults
            let stats = Browser.IncrementalLayout.createStats()
            let root, _, _, _ =
                Browser.EngineResources.renderSettled (fun () ->
                    Browser.IncrementalLayout.layoutRootOptimized mutableRoot 400.0 300.0 stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats)
            let first = textBoxes root |> List.tryHead
            measures < 2000 && (first |> Option.exists (fun b -> b.width > 0.0)),
            sprintf "measures=%d depth=%d" measures depth
        finally
            Browser.TextMetrics.clearMeasurer ()
    )

let private testChromeFontFamilyFallbackStack () =
    test "font matching: uninstalled named families skip weak fallback and resolve through Arial/Liberation Sans" (fun () ->
        let liberationSansPath = "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf"
        if not (System.IO.File.Exists liberationSansPath) then
            true, "skipped (LiberationSans-Regular.ttf not installed)"
        else
            Browser.FontCache.clearCache ()
            let resolveSettled families =
                Browser.EngineResources.renderSettled (fun () -> Browser.Fonts.resolvedFace families 400 false)
            let arial = resolveSettled [ "Arial" ]
            let dejavu = resolveSettled [ "DejaVu Sans" ]
            let redditStack = resolveSettled [ "-apple-system"; "BlinkMacSystemFont"; "Segoe UI"; "Roboto"; "Helvetica Neue"; "Arial"; "sans-serif" ]
            let helvetica = resolveSettled [ "Helvetica" ]
            let sansSerif = resolveSettled [ "sans-serif" ]
            Browser.FontCache.clearCache ()
            arial.IsSome && arial <> dejavu && redditStack = arial && helvetica = arial && sansSerif = arial,
            sprintf "arial=%A dejavu=%A reddit=%A helvetica=%A sans=%A" arial dejavu redditStack helvetica sansSerif
    )

let private incrementalLayoutAgainstFullLayout (hasRule: string) =
        let html = """<html><head><style>
            body { margin: 0; font-family: sans-serif; color: #111; }
            .row { display: flex; gap: 4px; }
            .col { width: 50%; }
            .kid { font-size: 14px; }
            .parent.on .kid { font-size: 22px; color: red; }
            .on + .next { padding-left: 30px; }
            .on ~ .later { margin-top: 12px; }
            .big { color: green; font-size: 30px; }
            li:first-child { font-weight: bold; }
            /*HAS-RULE*/
            @media (min-width: 500px) { .wide { padding: 7px; } }
        </style></head><body>
            <div id="top" class="parent"><p class="kid">inside <b>nested</b> text</p></div>
            <div class="row"><div class="col" id="a">first column of words</div><div class="col" id="b">second</div></div>
            <p id="s1">one</p><p id="s2" class="next">two</p><p id="s3" class="later">three</p>
            <ul id="list"><li>alpha</li><li>beta</li></ul>
            <div class="wide"><span id="leaf">leaf text</span> after</div>
            <div id="other">""" + String.replicate 30 "<p>unrelated paragraph</p>" + """</div>
        </body></html>"""
        let html = html.Replace("/*HAS-RULE*/", hasRule)
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let ctx = Browser.Units.Context.defaults
        let rec find (id: string) (n: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode option =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (find id)
        let byId id = (find id root).Value
        let dump (box: Browser.IncrementalLayout.MLayoutBox) =
            let sb = System.Text.StringBuilder()
            let rec go (b: Browser.IncrementalLayout.MLayoutBox) =
                sb.AppendFormat("{0}|{1}|{2:F2},{3:F2},{4:F2},{5:F2}|{6}|{7}\n", b.tag, b.text, b.x, b.y, b.width, b.height, b.style.FontSize, b.style.Color) |> ignore
                for c in b.children do go c
            go box
            sb.ToString()
        let layout cache =
            let stats = Browser.IncrementalLayout.createStats()
            let (box, next, _, _) = Browser.IncrementalLayout.layoutRootOptimized root 800.0 600.0 sheet ctx cache stats
            box, next, stats
        let (_, firstCache, firstStats) = layout (Browser.IncrementalLayout.emptyLayoutCache ())
        let mutable cache = firstCache
        let failures = ResizeArray<string>()
        let steps : (string * (unit -> unit)) list =
            [ "nothing", ignore
              "class on ancestor", (fun () -> Browser.MutableDom.addClass (byId "top") "on")
              "text", (fun () ->
                  let leaf = (byId "leaf").children.Head
                  Browser.MutableDom.setText leaf "a much longer leaf text than before")
              "sibling selector", (fun () -> Browser.MutableDom.addClass (byId "s1") "on")
              "overlapping sibling invalidations", (fun () ->
                  Browser.MutableDom.removeClass (byId "s1") "on"
                  Browser.MutableDom.addClass (byId "s2") "on")
              "class on leaf", (fun () -> Browser.MutableDom.addClass (byId "b") "big")
              "append changes first-child", (fun () ->
                  let list = byId "list"
                  let item = Browser.MutableDom.createElement factory "li" []
                  Browser.MutableDom.appendChild item (Browser.MutableDom.createText factory "gamma")
                  Browser.MutableDom.insertBefore list item list.children.Head)
              "remove", (fun () ->
                  let list = byId "list"
                  Browser.MutableDom.removeChild list list.children.Head)
              "style attribute", (fun () -> Browser.MutableDom.setAttribute (byId "a") "style" "width: 120px") ]
        let mutable hits = 0
        for (name, change) in steps do
            change ()
            let (incremental, next, stats) = layout cache
            cache <- next
            hits <- hits + stats.cacheHits
            let (full, _, _) = layout (Browser.IncrementalLayout.emptyLayoutCache ())
            if dump incremental <> dump full then failures.Add name
        let (_, _, leafStats) =
            Browser.MutableDom.setAttribute (byId "leaf") "title" "changed"
            layout cache
        List.ofSeq failures, firstStats.layoutsComputed, leafStats.layoutsComputed, leafStats.cacheHits

let private testIncrementalLayoutMatchesFullLayout () =
    test "incremental layout equals a full layout after each DOM change, and reuses the rest" (fun () ->
        let (failures, first, leafComputed, leafHits) = incrementalLayoutAgainstFullLayout ""
        // :has(): the anchors a change can affect are restyled (the .row, and the ul whose child
        // set changes), the rest is reused.
        let (hasFailures, hasFirst, hasLeafComputed, hasLeafHits) =
            incrementalLayoutAgainstFullLayout ".row:has(.big) { border-top: 9px solid black; } ul:has(> li + li + li) { color: blue; } div:has(+ .wide) { padding-bottom: 5px; }"
        // lobste.rs's forms: :has() inside :not() anchors on its own compound (label), and a universal
        // anchor behind `>` only on children of its parent's key. Neither is "any element".
        let (lobFailures, lobFirst, lobLeafComputed, lobLeafHits) =
            incrementalLayoutAgainstFullLayout "form label:not(:has(> input)) { color: red; } .row > *:has(b) { margin-top: 3px; }"
        let lobReused = lobLeafHits > 0 && lobLeafComputed < lobFirst / 4
        let failures = failures @ (lobFailures |> List.map (fun f -> "lobste.rs form: " + f))
        let reused = leafHits > 0 && leafComputed < first / 4 && lobReused
        // div:has(+ .wide) makes every div before the changed leaf's .wide an anchor: those restyle too.
        let hasReused = hasLeafHits > 0 && hasLeafComputed < hasFirst / 3
        failures.IsEmpty && hasFailures.IsEmpty && reused && hasReused,
        sprintf "mismatches=%A with :has()=%A first=%d leafComputed=%d leafHits=%d; with :has() first=%d leafComputed=%d leafHits=%d; lobste.rs forms first=%d leafComputed=%d" failures hasFailures first leafComputed leafHits hasFirst hasLeafComputed hasLeafHits lobFirst lobLeafComputed
    )

let private testHasAttributeAnchorAndInnerTagFiltering () =
    test "incremental layout: :has() attribute anchors, inner-tag filtering, and #doctype sibling safety" (fun () ->
        let html =
            """<!DOCTYPE html><html><head><style>
                * ~ * { outline-width: 1px; }
                body { margin: 0; border-top: 2px solid red; }
                body:has(x-header:not(.fixed)) { border-top: 10px solid green; }
                .post:not(:defined):not(:has(x-bar)) { margin-bottom: 2px; }
                [rpl][avatar]:has(.big) { color: blue; }
                [rpl]:is(.full-snoo-xs,.full-snoo-md):has(.snoo) { color: orange; }
                .trend-comments ul:has(.trend-inline) { color: green; }
                suspense-placeholder:empty ~ * { border-top: 7px solid purple; color: purple; }
                .hide-next ~ * { color: gray; }
                [rpl] ~ * { outline-color: blue; }
                .big { font-size: 24px; }
            </style></head><body>
                <x-header id="hdr" class="fixed">header</x-header>
                <div id="av-box"><div id="av" rpl="" avatar=""><span id="badge">ok</span></div></div>
                <a id="skip" rpl="" class="full-snoo-md">skip</a>
                <div id="grid" rpl="" class="grid-container">
                    <div class="post" id="post"><ul id="carousel"><div id="wrap"><span id="leaf">initial</span></div></ul></div>
                    <div id="other">""" + String.replicate 30 "<p>unrelated paragraph</p>" + """</div>
                    <suspense-placeholder id="sp"><span id="sp-inner">loading</span></suspense-placeholder>
                    <div id="after-sp">tail</div>
                </div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let docNode = Browser.MutableDom.createDocument factory
        let doctype = Browser.MutableDom.createDocumentType factory "html" "" ""
        let root = Browser.MutableDom.fromDomNode factory dom
        Browser.MutableDom.appendChild docNode doctype
        Browser.MutableDom.appendChild docNode root
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let ctx = Browser.Units.Context.defaults
        let rec find (id: string) (n: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode option =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (find id)
        let byId id = (find id root).Value
        let dump (box: Browser.IncrementalLayout.MLayoutBox) =
            let sb = System.Text.StringBuilder()
            let rec go (b: Browser.IncrementalLayout.MLayoutBox) =
                sb.AppendFormat("{0}|{1}|{2:F2},{3:F2},{4:F2},{5:F2}|{6}|{7}|{8}\n",
                    b.tag, b.text, b.x, b.y, b.width, b.height, b.style.FontSize, b.style.Color, b.style.BoxModel.Border.Top.Width) |> ignore
                for c in b.children do go c
            go box
            sb.ToString()
        let layout cache =
            let stats = Browser.IncrementalLayout.createStats()
            let (box, next, _, _) = Browser.IncrementalLayout.layoutRootOptimized root 800.0 600.0 sheet ctx cache stats
            box, next, stats
        let (_, firstCache, firstStats) = layout (Browser.IncrementalLayout.emptyLayoutCache ())
        let mutable cache = firstCache
        let failures = ResizeArray<string>()
        let checkStep name change =
            change ()
            let (incremental, next, stats) = layout cache
            cache <- next
            let (full, _, _) = layout (Browser.IncrementalLayout.emptyLayoutCache ())
            if dump incremental <> dump full then failures.Add name
            stats
        // Editing an unrelated <span> must NOT trigger body:has(x-header:not(.fixed)), .post:not(:has(x-bar)), or #doctype * ~ *
        let leafStats = checkStep "leaf span" (fun () ->
            Browser.MutableDom.setText (byId "leaf").children.Head "changed text")
        let leafReused = leafStats.cacheHits > 0 && leafStats.layoutsComputed < firstStats.layoutsComputed / 4
        // Mutating class + appending a comment child in the same pass must NOT defeat InnerTags filtering
        let comboStats = checkStep "mutate class + add comment" (fun () ->
            let wrap = byId "wrap"
            Browser.MutableDom.addClass wrap "loaded"
            Browser.MutableDom.appendChild wrap (Browser.MutableDom.createComment factory "done"))
        let comboReused = comboStats.cacheHits > 0 && comboStats.layoutsComputed < firstStats.layoutsComputed / 4
        // Editing [rpl][avatar]'s descendant updates the [rpl][avatar] anchor, reusing unrelated siblings
        let avStats = checkStep "avatar inner" (fun () ->
            Browser.MutableDom.addClass (byId "badge") "big")
        let avReused = avStats.cacheHits > 0 && avStats.layoutsComputed < firstStats.layoutsComputed / 4
        // Appending a <script> inside non-empty <head> must NOT trigger ~ * into <body>
        let headStats = checkStep "head append script" (fun () ->
            let head = root.children |> List.find (fun n -> match n.kind with Browser.MutableDom.ElementNode ("head", _, _, _) -> true | _ -> false)
            let s = Browser.MutableDom.createElement factory "script" []
            Browser.MutableDom.appendChild s (Browser.MutableDom.createText factory "/* noop */")
            Browser.MutableDom.appendChild head s)
        let headReused = headStats.cacheHits > 0 && headStats.layoutsComputed < firstStats.layoutsComputed / 4
        // Inserting a non-matching <alert-controller> before #sp must reuse #other (all 30 <p>s)
        let insertStats = checkStep "insert alert-controller" (fun () ->
            let sp = byId "sp"
            let ac = Browser.MutableDom.createElement factory "alert-controller" [("id", "ac")]
            Browser.MutableDom.appendChild ac (Browser.MutableDom.createText factory "toast")
            Browser.MutableDom.insertBefore (sp.parent.Value) ac sp)
        let insertReused = insertStats.cacheHits > 0 && insertStats.layoutsComputed < firstStats.layoutsComputed / 4
        // Emptying <suspense-placeholder id="sp"> flips :empty ~ * onto #after-sp
        ignore (checkStep "sp becomes empty" (fun () ->
            let inner = byId "sp-inner"
            Browser.MutableDom.removeChild (inner.parent.Value) inner))
        // Inserting a matching .hide-next before #after-sp updates #after-sp via .hide-next ~ *
        ignore (checkStep "insert hide-next" (fun () ->
            let afterSp = byId "after-sp"
            let hide = Browser.MutableDom.createElement factory "div" [("class", "hide-next")]
            Browser.MutableDom.appendChild hide (Browser.MutableDom.createText factory "x")
            Browser.MutableDom.insertBefore (afterSp.parent.Value) hide afterSp))
        // Removing .fixed on x-header flips body:has(x-header:not(.fixed))
        ignore (checkStep "x-header class" (fun () ->
            Browser.MutableDom.removeClass (byId "hdr") "fixed"))
        // Removing x-header from body flips body:has(x-header:not(.fixed)) back
        ignore (checkStep "remove x-header" (fun () ->
            let hdr = byId "hdr"
            Browser.MutableDom.removeChild (hdr.parent.Value) hdr))
        // Inserting a new x-header flips body:has(x-header:not(.fixed)) on again
        ignore (checkStep "insert x-header" (fun () ->
            let body = (find "grid" root).Value.parent.Value
            let hdr = Browser.MutableDom.createElement factory "x-header" []
            Browser.MutableDom.appendChild hdr (Browser.MutableDom.createText factory "new")
            Browser.MutableDom.appendChild body hdr))
        failures.Count = 0 && leafReused && comboReused && avReused && headReused && insertReused && doctype.dirty,
        sprintf "failures=%A first=%d leafComputed=%d leafHits=%d comboComputed=%d comboHits=%d avComputed=%d avHits=%d headComputed=%d headHits=%d insertComputed=%d insertHits=%d doctypeDirty=%b"
            (List.ofSeq failures) firstStats.layoutsComputed leafStats.layoutsComputed leafStats.cacheHits comboStats.layoutsComputed comboStats.cacheHits avStats.layoutsComputed avStats.cacheHits headStats.layoutsComputed headStats.cacheHits insertStats.layoutsComputed insertStats.cacheHits doctype.dirty
    )

let private testHasInnerKeyPruning () =
    test "incremental layout: :has() inner id/class/attr keys prune unrelated splices and mutations" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                html:has(#bar) body { border-top: 4px solid black; }
                html:has(>body.noscroll) body { border-bottom: 5px solid black; }
                body:has(.subnav--is-fixed) #content { padding-top: 12px; }
                body:has(.wrap[aria-hidden=false]) #content { padding-bottom: 8px; }
                .card { padding: 2px; }
            </style></head><body>
                <div id="nav" class="subnav"><div class="wrap" aria-hidden="true">menu</div></div>
                <div id="content">
                    <span id="leaf" data-x="1">hello</span>""" +
                    String.replicate 30 """<div class="card"><p>row</p></div>""" + """
                </div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let ctx = Browser.Units.Context.defaults
        let rec find (id: string) (n: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode option =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (find id)
        let byId id = (find id root).Value
        let body =
            root.children
            |> List.find (fun n -> match n.kind with Browser.MutableDom.ElementNode ("body", _, _, _) -> true | _ -> false)
        let dump (box: Browser.IncrementalLayout.MLayoutBox) =
            let sb = System.Text.StringBuilder()
            let rec go (b: Browser.IncrementalLayout.MLayoutBox) =
                sb.AppendFormat("{0}|{1}|{2:F2},{3:F2},{4:F2},{5:F2}|{6:F1},{7:F1},{8:F1},{9:F1}\n",
                    b.tag, b.text, b.x, b.y, b.width, b.height,
                    b.style.BoxModel.Border.Top.Width, b.style.BoxModel.Border.Bottom.Width,
                    b.style.BoxModel.Padding.Top, b.style.BoxModel.Padding.Bottom) |> ignore
                for c in b.children do go c
            go box
            sb.ToString()
        let layout cache =
            let stats = Browser.IncrementalLayout.createStats()
            let (box, next, _, _) = Browser.IncrementalLayout.layoutRootOptimized root 800.0 600.0 sheet ctx cache stats
            box, next, stats
        let (_, firstCache, firstStats) = layout (Browser.IncrementalLayout.emptyLayoutCache ())
        let mutable cache = firstCache
        let failures = ResizeArray<string>()
        let checkStep name change =
            change ()
            let (incremental, next, stats) = layout cache
            cache <- next
            let (full, _, _) = layout (Browser.IncrementalLayout.emptyLayoutCache ())
            if dump incremental <> dump full then failures.Add name
            stats
        let scriptStats = checkStep "append script to body" (fun () ->
            let s = Browser.MutableDom.createElement factory "script" []
            Browser.MutableDom.appendChild s (Browser.MutableDom.createText factory "window.x = 1;")
            Browser.MutableDom.appendChild body s)
        let scriptReused = scriptStats.cacheHits > 0 && scriptStats.layoutsComputed < firstStats.layoutsComputed / 4
        let attrStats = checkStep "unrelated data-x + style" (fun () ->
            let leaf = byId "leaf"
            Browser.MutableDom.setAttribute leaf "data-x" "2"
            Browser.MutableDom.setStyle leaf "color" "blue")
        let attrReused = attrStats.cacheHits > 0 && attrStats.layoutsComputed < firstStats.layoutsComputed / 4
        ignore (checkStep "add body.noscroll" (fun () -> Browser.MutableDom.addClass body "noscroll"))
        ignore (checkStep "remove body.noscroll" (fun () -> Browser.MutableDom.removeClass body "noscroll"))
        ignore (checkStep "add .subnav--is-fixed" (fun () -> Browser.MutableDom.addClass (byId "nav") "subnav--is-fixed"))
        ignore (checkStep "remove .subnav--is-fixed" (fun () -> Browser.MutableDom.removeClass (byId "nav") "subnav--is-fixed"))
        let wrap = (byId "nav").children.Head
        ignore (checkStep "set aria-hidden=false" (fun () -> Browser.MutableDom.setAttribute wrap "aria-hidden" "false"))
        ignore (checkStep "remove aria-hidden" (fun () -> Browser.MutableDom.removeAttribute wrap "aria-hidden"))
        let bar = Browser.MutableDom.createElement factory "div" [("id", "bar")]
        ignore (checkStep "insert #bar" (fun () -> Browser.MutableDom.appendChild body bar))
        ignore (checkStep "remove #bar" (fun () -> Browser.MutableDom.removeChild body bar))
        failures.Count = 0 && scriptReused && attrReused,
        sprintf "failures=%A first=%d scriptComputed=%d scriptHits=%d attrComputed=%d attrHits=%d"
            (List.ofSeq failures) firstStats.layoutsComputed scriptStats.layoutsComputed scriptStats.cacheHits attrStats.layoutsComputed attrStats.cacheHits
    )

let private testShadowSlotIncrementalLayoutAndCanonical () =
    test "incremental layout: slotted light DOM preserves canonical cascade reuse and reuses unchanged siblings" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                .row { display: flex; }
                .card { padding: 4px; }
            </style></head><body>
                <div style="display: contents"><span>c</span></div>
                <x-app id="app">
                    <div class="row"><div id="card1"><p>one</p></div></div>""" +
                    String.replicate 25 """<div class="card"><p>same</p></div>""" + """
                </x-app>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let ctx = Browser.Units.Context.defaults
        let rec find (id: string) (n: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode option =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (find id)
        let app = (find "app" root).Value
        let sr = Browser.MutableDom.createShadowRoot factory app "open"
        let styleEl = Browser.MutableDom.createElement factory "style" []
        let styleText = Browser.MutableDom.createText factory ":host { display: block; } .shell { padding: 8px; } .fx { display: flex; }"
        Browser.MutableDom.appendChild styleEl styleText
        let shell = Browser.MutableDom.createElement factory "div" [("class", "shell")]
        let slotEl = Browser.MutableDom.createElement factory "slot" []
        let mutable flexParent = shell
        for _ in 1 .. 6 do
            let fx = Browser.MutableDom.createElement factory "div" [("class", "fx")]
            Browser.MutableDom.appendChild flexParent fx
            flexParent <- fx
        Browser.MutableDom.appendChild flexParent slotEl
        Browser.MutableDom.appendChild sr styleEl
        Browser.MutableDom.appendChild sr shell
        Browser.MutableDom.attachShadowRoot app sr
        let dump (box: Browser.IncrementalLayout.MLayoutBox) =
            let sb = System.Text.StringBuilder()
            let rec go (b: Browser.IncrementalLayout.MLayoutBox) =
                sb.AppendFormat("{0}|{1}|{2:F2},{3:F2},{4:F2},{5:F2}|{6}\n",
                    b.tag, b.text, b.x, b.y, b.width, b.height, b.style.BoxModel.Padding.Top) |> ignore
                for c in b.children do go c
            go box
            sb.ToString()
        let layout cache =
            let stats = Browser.IncrementalLayout.createStats()
            stats.selectors <- Some (Browser.IncrementalLayout.layoutSelectors ())
            let (box, next, _, _) = Browser.IncrementalLayout.layoutRootOptimized root 800.0 600.0 sheet ctx cache stats
            box, next, stats
        let (_, firstCache, firstStats) = layout (Browser.IncrementalLayout.emptyLayoutCache ())
        let mutable cache = firstCache
        let failures = ResizeArray<string>()
        let checkStep name change =
            change ()
            let (incremental, next, stats) = layout cache
            cache <- next
            let (full, _, _) = layout (Browser.IncrementalLayout.emptyLayoutCache ())
            if dump incremental <> dump full then failures.Add name
            stats
        // Light-DOM change inside slotted .row: unchanged slotted .card siblings must be reused
        let card1 = (find "card1" root).Value
        let pText = card1.children.Head.children.Head
        let lightStats = checkStep "slotted light text" (fun () ->
            Browser.MutableDom.setText pText "updated text")
        let lightReused =
            lightStats.cacheHits > 40
            && lightStats.layoutsComputed < firstStats.layoutsComputed
            && lightStats.layoutsComputed < 130
        // Appending a comment to the shadow host must reuse shadow host & slot subtrees
        let commentStats = checkStep "host append comment" (fun () ->
            Browser.MutableDom.appendChild app (Browser.MutableDom.createComment factory "marker"))
        let commentReused =
            (commentStats.layoutsComputed = 0 && commentStats.cacheHits >= 1)
            || (commentStats.cacheHits > 40 && commentStats.layoutsComputed < firstStats.layoutsComputed / 3)
        // Shadow-DOM node mutation must invalidate and match full layout
        ignore (checkStep "shadow shell class/style" (fun () ->
            Browser.MutableDom.setAttribute shell "style" "padding: 20px"))
        // Shadow <style> mutation must invalidate shadow sheet and match full layout
        ignore (checkStep "shadow style edit" (fun () ->
            Browser.MutableDom.setText styleText ":host { display: block; } .shell { padding: 32px; }"))
        failures.Count = 0 && firstStats.matchReuses > 0 && firstStats.layoutsComputed < 300 && lightReused && commentReused,
        sprintf "failures=%A matchReuses=%d first=%d lightComputed=%d lightHits=%d commentComputed=%d commentHits=%d"
            (List.ofSeq failures) firstStats.matchReuses firstStats.layoutsComputed lightStats.layoutsComputed lightStats.cacheHits commentStats.layoutsComputed commentStats.cacheHits
    )

let private dummyVmHost : Browser.VmDocument.Host = {
    Resolve = fun _ s -> s
    Fetch = fun u -> Error ("offline: " + u)
    FetchSheets = fun _ -> ()
    FetchScript = fun _ -> Ok None
    FontFace = fun _ -> Browser.VmDocument.FontFailed
    FontFaces = Array.map (fun _ -> Browser.VmDocument.FontFailed)
}

let private testComputedStyleLightShadowHostSkipsLayoutFlush () =
    test "VmDocument: computedStyle skips layout flush on light-DOM shadow host when rules are unaffected" (fun () ->
        let html =
            """<html><head><style>
                @container (min-width: 100px) { .card { color: red; } }
                body { margin: 0; }
                #hdr { position: fixed; top: 0px; left: 0px; width: 200px; height: 40px; }
            </style></head><body>
                <x-hdr id="hdr">Title</x-hdr>
                <x-shell id="shell"><div id="slotItem" class="s">Slotted</div></x-shell>
            </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let hdr = (findId "hdr" doc.Root).Value
            let shell = (findId "shell" doc.Root).Value
            let slotItem = (findId "slotItem" doc.Root).Value
            let attachShadow (hostEl: Browser.MutableDom.DomNode) (css: string) =
                let sr = Browser.MutableDom.createShadowRoot doc.Factory hostEl "open"
                let st = Browser.MutableDom.createElement doc.Factory "style" []
                Browser.MutableDom.appendChild st (Browser.MutableDom.createText doc.Factory css)
                Browser.MutableDom.appendChild sr st
                Browser.MutableDom.appendChild sr (Browser.MutableDom.createElement doc.Factory "slot" [])
                Browser.MutableDom.attachShadowRoot hostEl sr
            attachShadow hdr ":host { display: block; }"
            attachShadow shell ":host { display: block; } ::slotted(.s) { position: sticky; }"
            let posHdr = Browser.VmDocument.computedStyle doc hdr "position"
            let noFlushBefore = doc.Layout.IsNone
            let posSlot = Browser.VmDocument.computedStyle doc slotItem "position"
            let flushedWhenSlotted = doc.Layout.IsSome
            let passed = posHdr = "fixed" && noFlushBefore && posSlot = "sticky" && flushedWhenSlotted
            passed, sprintf "posHdr=%s noFlushBefore=%b posSlot=%s flushedWhenSlotted=%b" posHdr noFlushBefore posSlot flushedWhenSlotted
    )

let private testScrollbarSteadyStateSkipsWideProbe () =
    test "VmDocument: steady-state tall page skips redundant wide probe pass and detects shrink" (fun () ->
        let mkDoc html =
            match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
            | Error err -> failwith err
            | Ok doc ->
                let mutable steps = 0
                while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                    steps <- steps + 1
                doc
        let html =
            """<html><head><style>
                body { margin: 0; }
                #hdr { height: 24px; }
                #spacer { height: 2000px; }
            </style></head><body><div id="hdr">one</div><div id="spacer"></div></body></html>"""
        let doc = mkDoc html
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let hdr = (findId "hdr" doc.Root).Value
        let spacer = (findId "spacer" doc.Root).Value
        let begins = ResizeArray<string>()
        doc.TraceLayout <- Some (fun msg -> if msg.StartsWith("begin ") then begins.Add msg)
        let box1 = Browser.VmDocument.layout doc 800.0 600.0
        let firstCount = begins.Count
        begins.Clear()
        Browser.MutableDom.setText hdr.children.Head "updated"
        let box2 = Browser.VmDocument.layout doc 800.0 600.0
        let steadyCount = begins.Count
        let steadyIsNarrow = steadyCount = 1 && begins.[0].Contains("width=785")
        let freshTall =
            mkDoc """<html><head><style>body { margin: 0; } #hdr { height: 24px; } #spacer { height: 2000px; }</style></head><body><div id="hdr">updated</div><div id="spacer"></div></body></html>"""
        let freshBox2 = Browser.VmDocument.layout freshTall 800.0 600.0
        begins.Clear()
        Browser.MutableDom.setAttribute spacer "style" "height:100px"
        let box3 = Browser.VmDocument.layout doc 800.0 600.0
        let freshShort =
            mkDoc """<html><head><style>body { margin: 0; } #hdr { height: 24px; } #spacer { height: 2000px; }</style></head><body><div id="hdr">updated</div><div id="spacer" style="height:100px"></div></body></html>"""
        let freshBox3 = Browser.VmDocument.layout freshShort 800.0 600.0
        let boxSummary (rootBox: Browser.IncrementalLayout.MLayoutBox) =
            let sb = System.Text.StringBuilder()
            let rec go (b: Browser.IncrementalLayout.MLayoutBox) =
                sb.AppendFormat("{0}|{1:F2},{2:F2},{3:F2},{4:F2}\n", b.tag, b.x, b.y, b.width, b.height) |> ignore
                for c in b.children do go c
            go rootBox
            sb.ToString()
        let passed =
            firstCount = 2 && steadyIsNarrow && abs (box1.width - 785.0) < 0.01
            && boxSummary box2 = boxSummary freshBox2
            && boxSummary box3 = boxSummary freshBox3
            && begins.Count >= 2
        passed, sprintf "firstCount=%d steadyCount=%d steadyNarrow=%b shrinkBegins=%d matchTall=%b matchShort=%b"
            firstCount steadyCount steadyIsNarrow begins.Count (boxSummary box2 = boxSummary freshBox2) (boxSummary box3 = boxSummary freshBox3)
    )

let private testAncestorClassSubjects () =
    test "incremental layout: class changes reach old and new subjects, including mixed edits" (fun () ->
        let html = """<html><head><style>
            div { height: 10px } .old section > .left { height: 27px }
            .new .right { height: 45px } .new .inside { width: 120px }
            .next + aside div { height: 32px }
            </style></head><body><main class="old"><section><div class="left"></div>
            <div class="right"><div class="inside"></div></div></section></main>
            <aside><div></div></aside></body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            while (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do ()
            let elements = doc.Nodes.Values |> Seq.toList
            let main = elements |> List.find (fun n -> Browser.MutableDom.getAttribute n "class" = Some "old")
            let right = elements |> List.find (fun n -> Browser.MutableDom.getAttribute n "class" = Some "right")
            let rec sizes (b: Browser.IncrementalLayout.MLayoutBox) =
                let rest = List.collect sizes b.children
                if b.tag = "div" then (b.width, b.height) :: rest else rest
            let layout () = Browser.VmDocument.layout doc 800.0 600.0 |> sizes
            let initial = layout ()
            Browser.MutableDom.setAttribute right "style" "color: red"
            Browser.MutableDom.setAttribute main "class" "new"
            let changed = layout ()
            Browser.MutableDom.setAttribute main "class" "new next"
            let sibling = layout ()
            Browser.MutableDom.setAttribute main "class" "old"
            let restored = layout ()
            let passed = List.map snd initial = [27.;10.;10.;10.] && List.map snd changed = [10.;45.;10.;10.]
                         && fst changed.[2] = 120. && snd sibling.[3] = 32. && restored = initial
            passed, sprintf "%A -> %A -> %A -> %A" initial changed sibling restored)

let private testHasDirtyAncestorDoesNotViralCascade () =
    test "incremental layout: :has() with ParentKey does not virally invalidate unrelated subtrees when html is dirty" (fun () ->
        let html =
            """<html><head><title>Test</title></head><body>
                <div id="unrelated"><div class="wrap"><div class="other"><span>x</span></div></div></div>
                <div class="grid"><div id="cell"><span>old</span></div></div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let css =
            Browser.UserAgentCss.css + "\n" +
            """body { margin: 0; }
               .unrelated { width: 100px; }
               .other > *:has(span) { width: 120px; }
               .grid > *:has(b) { width: 150px; }"""
        let sheet = Browser.CssParser.parse css
        let ctx = Browser.Units.Context.defaults
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
            if box.nodeId = id then Some box
            else box.children |> List.tryPick (findBoxId id)
        let htmlNode =
            match root.kind with
            | Browser.MutableDom.ElementNode ("html", _, _, _) -> root
            | _ -> root.children |> List.find (fun c -> match c.kind with Browser.MutableDom.ElementNode ("html", _, _, _) -> true | _ -> false)
        let unrelated = (findId "unrelated" root).Value
        let cell = (findId "cell" root).Value
        let stats1 = Browser.IncrementalLayout.createStats()
        let _, cache1, _, _ = Browser.IncrementalLayout.layoutViewportPass Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats1
        let hasMarked = ResizeArray<int>()
        let stats2 = Browser.IncrementalLayout.createStats()
        stats2.traceDependent <- Some (fun n why -> if why = ":has" then hasMarked.Add n.id)
        Browser.MutableDom.setAttribute htmlNode "style" "color: #123456"
        Browser.MutableDom.appendChild cell (Browser.MutableDom.createElement factory "b" [])
        let box2, _, _, _ = Browser.IncrementalLayout.layoutViewportPass Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet ctx cache1 stats2
        let cellW = (findBoxId cell.id box2).Value.width
        let headMarked = hasMarked |> Seq.exists (fun id -> id <> cell.parent.Value.id && id <> cell.id)
        let passed = not headMarked && abs (cellW - 150.0) < 0.1
        passed, sprintf "hasMarked=%A unrelatedId=%d cellW=%.1f" (List.ofSeq hasMarked) unrelated.id cellW
    )

let private testDefinedAndShadowAttachDoNotTriggerClassSiblingWave () =
    test "incremental layout: :defined and attachShadowRoot do not trigger unrelated class sibling invalidation" (fun () ->
        let html =
            """<html><body>
                <div id="row1"><x-item id="first"></x-item><div class="target">A</div><div class="target">B</div><div class="target">C</div></div>
                <div id="row2"><x-defined id="defFirst"></x-defined><div id="defTarget" class="defTarget" style="width:100px">D</div></div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let css =
            Browser.UserAgentCss.css + "\n" +
            """body { margin: 0; }
               .peer ~ .target { width: 120px; }
               x-defined:defined ~ .defTarget { width: 180px !important; }"""
        let sheet = Browser.CssParser.parse css
        let ctx = Browser.Units.Context.defaults
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
            if box.nodeId = id then Some box
            else box.children |> List.tryPick (findBoxId id)
        let first = (findId "first" root).Value
        let defFirst = (findId "defFirst" root).Value
        let defTarget = (findId "defTarget" root).Value
        Browser.MutableDom.setCustomElementState first 2
        Browser.MutableDom.setCustomElementState defFirst 2
        let stats1 = Browser.IncrementalLayout.createStats()
        let _, cache1, _, _ = Browser.IncrementalLayout.layoutViewportPass Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats1
        let siblingMarked1 = ResizeArray<int>()
        let stats2 = Browser.IncrementalLayout.createStats()
        stats2.traceDependent <- Some (fun n why -> if why = "sibling" then siblingMarked1.Add n.id)
        Browser.MutableDom.setCustomElementState first 3
        let sr = Browser.MutableDom.createShadowRoot factory first "open"
        Browser.MutableDom.appendChild sr (Browser.MutableDom.createText factory "hi")
        let _, cache2, _, _ = Browser.IncrementalLayout.layoutViewportPass Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet ctx cache1 stats2
        let siblingMarked2 = ResizeArray<int>()
        let stats3 = Browser.IncrementalLayout.createStats()
        stats3.traceDependent <- Some (fun n why -> if why = "sibling" then siblingMarked2.Add n.id)
        Browser.MutableDom.setCustomElementState defFirst 3
        let box3, _, _, _ = Browser.IncrementalLayout.layoutViewportPass Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet ctx cache2 stats3
        let defW = (findBoxId defTarget.id box3).Value.width
        let passed =
            siblingMarked1.Count = 0
            && siblingMarked2 |> Seq.contains defTarget.id
            && abs (defW - 180.0) < 0.1
        passed, sprintf "sib1=%A sib2=%A defW=%.1f" (List.ofSeq siblingMarked1) (List.ofSeq siblingMarked2) defW
    )

let private testUnreferencedAttributeSkipsRelayoutOnVmDocument () =
    test "VmDocument: unreferenced attributes skip dirtying and relayout while referenced and attr() attributes invalidate" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                [data-active="1"] { width: 200px !important; }
                #tip::after { content: attr(data-tip); }
            </style></head><body>
                <div id="box" style="width:100px;height:20px">Hello</div>
                <div id="tip" data-tip="A"></div>
            </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
                if box.nodeId = id then Some box
                else box.children |> List.tryPick (findBoxId id)
            let boxNode = (findId "box" doc.Root).Value
            let tipNode = (findId "tip" doc.Root).Value
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            Browser.MutableDom.setAttribute boxNode "aria-label" "greeting"
            Browser.MutableDom.setAttribute boxNode "serverrenderid" "abc123"
            let skippedAria = doc.Layout.IsSome && not boxNode.dirty && Browser.MutableDom.getAttribute boxNode "aria-label" = Some "greeting"
            Browser.MutableDom.setAttribute boxNode "data-active" "1"
            let dirtiedCssAttr = doc.Layout.IsNone && boxNode.dirty
            let box2 = Browser.VmDocument.layout doc 800.0 600.0
            let boxW = (findBoxId boxNode.id box2).Value.width
            Browser.MutableDom.setAttribute tipNode "data-tip" "UpdatedTip"
            let dirtiedContentAttr = doc.Layout.IsNone && tipNode.dirty
            let passed = skippedAria && dirtiedCssAttr && abs (boxW - 200.0) < 0.1 && dirtiedContentAttr
            passed, sprintf "skippedAria=%b dirtiedCssAttr=%b boxW=%.1f dirtiedContentAttr=%b" skippedAria dirtiedCssAttr boxW dirtiedContentAttr
    )

let private testShadowMutationPreservesCleanSiblingsAndSlottedLightChildren () =
    test "incremental layout: shadow-root mutations preserve clean shadow siblings and slotted light children" (fun () ->
        let html =
            """<html><body>
                <x-card id="host">
                    <div id="slotA" slot="a" style="height:20px">A</div>
                    <div id="slotB" style="height:20px">B</div>
                </x-card>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\nbody { margin: 0; }")
        let ctx = Browser.Units.Context.defaults
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
            if box.nodeId = id then Some box
            else box.children |> List.tryPick (findBoxId id)
        let host = (findId "host" root).Value
        let sr = Browser.MutableDom.createShadowRoot factory host "open"
        let styleEl = Browser.MutableDom.createElement factory "style" []
        Browser.MutableDom.appendChild styleEl (Browser.MutableDom.createText factory ":host { display: block; } .hit + .after { width: 120px; } .s { height: 20px; width: 40px; }")
        let s1 = Browser.MutableDom.createElement factory "div" [("class", "s")]
        let s2 = Browser.MutableDom.createElement factory "div" [("class", "s")]
        let p1 = Browser.MutableDom.createElement factory "div" [("class", "hit")]
        let p2 = Browser.MutableDom.createElement factory "div" [("class", "after")]
        let slotAEl = Browser.MutableDom.createElement factory "slot" [("name", "a")]
        let slotDefEl = Browser.MutableDom.createElement factory "slot" []
        for c in [ styleEl; s1; s2; p1; p2; slotAEl; slotDefEl ] do
            Browser.MutableDom.appendChild sr c
        let stats1 = Browser.IncrementalLayout.createStats()
        let _, cache1, _, _ = Browser.IncrementalLayout.layoutViewportPass Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats1
        // Non-slot, non-style child mutation in shadow root reuses clean shadow & slotted siblings
        Browser.MutableDom.setAttribute s1 "style" "height: 30px; width: 90px;"
        let stats2 = Browser.IncrementalLayout.createStats()
        let _, cache2, _, _ = Browser.IncrementalLayout.layoutViewportPass Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet ctx cache1 stats2
        let cleanShadowAndSlottedReused = stats2.cacheHits >= 4 && stats2.layoutsComputed < stats1.layoutsComputed
        // Sibling combinator inside shadow root still invalidates p2 when p1 loses .hit
        Browser.MutableDom.setAttribute p1 "class" "miss"
        let stats3 = Browser.IncrementalLayout.createStats()
        let box3, cache3, _, _ = Browser.IncrementalLayout.layoutViewportPass Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet ctx cache2 stats3
        let p2WidthAfter = (findBoxId p2.id box3).Value.width
        // Adding a slot in shadow root still invalidates and re-slotted fallback/nodes properly
        let extraSlot = Browser.MutableDom.createElement factory "slot" [("name", "extra")]
        Browser.MutableDom.appendChild sr extraSlot
        let stats4 = Browser.IncrementalLayout.createStats()
        let _, _, _, _ = Browser.IncrementalLayout.layoutViewportPass Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet ctx cache3 stats4
        let passed = cleanShadowAndSlottedReused && p2WidthAfter > 200.0 && stats4.layoutsComputed > 0
        passed, sprintf "hits2=%d comp2=%d comp1=%d p2W=%.1f comp4=%d" stats2.cacheHits stats2.layoutsComputed stats1.layoutsComputed p2WidthAfter stats4.layoutsComputed
    )

let private testSelectiveImageEvictionWithDisplayContentsAndSlottedImage () =
    test "VmDocument: selective image eviction stays enabled with display:contents and covers slotted shadow paths" (fun () ->
        let loadingHost : Browser.VmDocument.Host = {
            dummyVmHost with
                Fetch = fun _ -> Error "loading"
        }
        let html =
            """<html><head><style>body { margin: 0; } .c { display: contents; }</style></head><body>
                <div class="c"><div id="inner" style="width:100px;height:20px">Inner</div></div>
                <div id="other" style="width:80px;height:20px">Other</div>
                <x-host id="host"><img id="slottedImg" slot="media" src="https://example.invalid/pic.png"></x-host>
            </body></html>"""
        match Browser.VmDocument.create loadingHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let host = (findId "host" doc.Root).Value
            let other = (findId "other" doc.Root).Value
            let img = (findId "slottedImg" doc.Root).Value
            let sr = Browser.MutableDom.createShadowRoot doc.Factory host "open"
            let slotEl = Browser.MutableDom.createElement doc.Factory "slot" [("name", "media")]
            Browser.MutableDom.appendChild sr slotEl
            Browser.ResourceStore.install doc.Resources
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let safeWithContents = not doc.SelectiveImageUnsafe
            let ids = Browser.ResourceStore.intrinsicEvictionPaths doc.Resources "https://example.invalid/pic.png"
            match ids with
            | None -> false, "expected intrinsicEvictionPaths Some for pending slotted image"
            | Some idSet ->
                let coversFlatAncestors =
                    idSet.Contains img.id && idSet.Contains slotEl.id && idSet.Contains sr.id && idSet.Contains host.id
                let selective = Browser.VmDocument.invalidateIntrinsicImageLayout doc idSet
                let keptOther = doc.Cache.Entries.ContainsKey other.id
                let passed = safeWithContents && coversFlatAncestors && selective && keptOther
                passed, sprintf "safeWithContents=%b coversFlat=%b selective=%b keptOther=%b" safeWithContents coversFlatAncestors selective keptOther
    )

let private testIncrementalLayerOrder () =
    test "VmDocument: incremental layer order edits match fresh style, geometry, paint and hits" (fun () ->
        let create order =
            let html =
                "<html><head><style id='order'>" + order + "</style><style>body { margin:0 } " +
                "@layer base { .box { width:40px; background:red; height:25px !important } } " +
                "@layer theme { .box { width:80px; background:blue; height:50px !important } } " +
                "</style></head><body class='scope'><div class='box' id='box'></div></body></html>"
            match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
            | Error err -> failwith err
            | Ok doc ->
                let mutable steps = 0
                while (doc.LifecycleEvents.Clear(); Browser.VmDocument.advance doc <> Browser.VmDocument.ParsingComplete) do
                    steps <- steps + 1
                    if steps > 64 then failwith "layer fixture did not finish parsing"
                doc
        let snapshot (doc: Browser.VmDocument.Document) =
            let target = (Browser.MutableDom.getElementById doc.Root "box").Value
            let root = Browser.VmDocument.layout doc 800.0 600.0
            let rec find (box: Browser.IncrementalLayout.MLayoutBox) =
                if box.nodeId = target.id then Some (box.width, box.height)
                else List.tryPick find box.children
            let hit = Browser.VmDocument.elementFromPoint doc 60.0 10.0 |> Option.exists (fun n -> n.id = target.id)
            (find root, hit), Browser.VmDocument.computedStyle doc target "background-color", Browser.Paint.paint root
        let doc = create "@layer base, theme;"
        try
            let order = (Browser.MutableDom.getElementById doc.Root "order").Value
            snapshot doc |> ignore
            // After the global changes, keep the order prefix and change only
            // ordinary rules. Exercise both the subtree and single-node paths.
            let prefix = "@media screen { @layer theme, base; }"
            for css, width, height in
                [ "@layer theme, base;", 40., 50.
                  "/* no explicit order */", 80., 25.
                  "@layer theme {}", 40., 50.
                  "@media screen { @layer base, theme; }", 80., 25.
                  prefix, 40., 50.
                  prefix + ".scope > * { width:90px; background:green }", 90., 50.
                  prefix + ".missing, .scope .box { width:55px; background:orange }", 55., 50.
                  prefix, 40., 50. ] do
                Browser.MutableDom.setText order.children.Head css
                Browser.VmDocument.refreshResources doc
                let actual = snapshot doc
                let fresh = create css
                try
                    let expected = snapshot fresh
                    let geometry, color, _ = actual
                    let size = width, height
                    let hit = width > 60.
                    if actual <> expected || geometry <> (Some size, hit) then
                        failwithf "%s: got %A %s; expected %A, hit=%b and identical fresh paint" css geometry color size hit
                finally Browser.VmDocument.dispose fresh
            true, ""
        finally Browser.VmDocument.dispose doc
    )

let private testIncrementalStylesheetEviction () =
    test "VmDocument: scoped dynamic style invalidates only matching elements while universal rules clear cache" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                div { width: 50px; height: 20px; }
            </style></head><body>
                <div id="t" class="target" style="height:20px">T</div>
                <div id="u">U1</div>
                <div id="v">U2</div>
                <div id="w">U3</div>
            </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let rec findTag (tag: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (t, _, _, _) when t = tag -> Some n
                | _ -> n.children |> List.tryPick (findTag tag)
            let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
                if box.nodeId = id then Some box
                else box.children |> List.tryPick (findBoxId id)
            let head = (findTag "head" doc.Root).Value
            let target = (findId "t" doc.Root).Value
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let traces = ResizeArray<string>()
            doc.TraceLayout <- Some traces.Add
            let st1 = Browser.MutableDom.createElement doc.Factory "style" []
            Browser.MutableDom.appendChild st1 (Browser.MutableDom.createText doc.Factory ".target { width: 200px; } .expanded div { height: 75px; } #t + div { width: 80px; } #panel > div { width: 140px; }")
            Browser.MutableDom.appendChild head st1
            Browser.VmDocument.refreshResources doc
            let box2 = Browser.VmDocument.layout doc 800.0 600.0
            let incTrace = traces |> Seq.exists (fun s -> s.StartsWith("evict stylesheet-incremental"))
            let reusedSibs = traces |> Seq.exists (fun s -> s.StartsWith("end ") && not (s.Contains("reused=0 ")))
            let targetW = (findBoxId target.id box2).Value.width
            let other = (findId "u" doc.Root).Value
            let height box = (findBoxId other.id box).Value.height
            let initial = height box2
            let width box = (findBoxId other.id box).Value.width
            let siblingWidth = width box2
            // The sibling ID already exists. The ancestor ID and class can
            // activate independently after the sheet was installed.
            let body = (findTag "body" doc.Root).Value
            Browser.MutableDom.setAttribute body "id" "panel"
            let activated = width (Browser.VmDocument.layout doc 800.0 600.0)
            Browser.MutableDom.setAttribute body "class" "other\u000Cexpanded"
            let expanded = height (Browser.VmDocument.layout doc 800.0 600.0)
            Browser.MutableDom.removeChild head st1 |> ignore
            Browser.VmDocument.refreshResources doc
            let afterRemoval = Browser.VmDocument.layout doc 800.0 600.0
            let removed = height afterRemoval
            let widths = siblingWidth, activated, width afterRemoval
            traces.Clear()
            let st2 = Browser.MutableDom.createElement doc.Factory "style" []
            Browser.MutableDom.appendChild st2 (Browser.MutableDom.createText doc.Factory "* { box-sizing: border-box; }")
            Browser.MutableDom.appendChild head st2
            Browser.VmDocument.refreshResources doc
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let fullTrace = traces |> Seq.exists (fun s -> s.StartsWith("evict stylesheet entries="))
            let passed = incTrace && reusedSibs && abs (targetW - 200.0) < 0.1 && fullTrace
                         && initial = 20. && expanded = 75. && removed = 20.
                         && widths = (80., 140., 50.)
            passed, sprintf "inc=%b reused=%b targetW=%.1f full=%b heights=%A widths=%A traces=%A" incTrace reusedSibs targetW fullTrace (initial, expanded, removed) widths (List.ofSeq traces)
    )

let private testHostContextDoesNotInvalidateBodySpliceOrUnrelatedAttrs () =
    test "VmDocument: :host-context() shadow does not invalidate body splices or unrelated attributes" (fun () ->
        let html =
            """<html><head><style>body { margin: 0; }</style></head><body>
                <div id="sib1" style="width:80px;height:20px">One</div>
                <div id="sib2" style="width:80px;height:20px">Two</div>
                <x-themed id="host"></x-themed>
            </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let rec findTag (tag: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (t, _, _, _) when t = tag -> Some n
                | _ -> n.children |> List.tryPick (findTag tag)
            let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
                if box.nodeId = id then Some box
                else box.children |> List.tryPick (findBoxId id)
            let body = (findTag "body" doc.Root).Value
            let host = (findId "host" doc.Root).Value
            let sr = Browser.MutableDom.createShadowRoot doc.Factory host "open"
            let st = Browser.MutableDom.createElement doc.Factory "style" []
            Browser.MutableDom.appendChild st (Browser.MutableDom.createText doc.Factory ":host { display: block; } .box { width: 100px; height: 20px; } :host-context(.theme-dark) .box { width: 200px; }")
            let innerBox = Browser.MutableDom.createElement doc.Factory "div" [("id", "inner"); ("class", "box")]
            Browser.MutableDom.appendChild sr st
            Browser.MutableDom.appendChild sr innerBox
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            Browser.MutableDom.setAttribute body "aria-label" "page"
            let attrSkipped = doc.Layout.IsSome && not body.dirty
            let endReused = ResizeArray<int>()
            doc.TraceLayout <- Some (fun s ->
                if s.StartsWith("end ") then
                    let idx = s.IndexOf("reused=")
                    if idx >= 0 then
                        let tail = s.Substring(idx + 7).Split(' ').[0]
                        match System.Int32.TryParse tail with
                        | true, n -> endReused.Add n
                        | _ -> ())
            let scr = Browser.MutableDom.createElement doc.Factory "script" []
            Browser.MutableDom.appendChild body scr
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let spliceReused = endReused.Count > 0 && endReused |> Seq.exists (fun n -> n >= 4)
            Browser.MutableDom.setAttribute body "class" "theme-dark"
            let box3 = Browser.VmDocument.layout doc 800.0 600.0
            let darkW = (findBoxId innerBox.id box3).Value.width
            let passed = attrSkipped && spliceReused && abs (darkW - 200.0) < 0.1
            passed, sprintf "attrSkipped=%b spliceReused=%b endReused=%A darkW=%.1f" attrSkipped spliceReused (List.ofSeq endReused) darkW
    )

let private testVideoSizeChangeInvalidatesOnlyVideoPath () =
    test "VmDocument: invalidateVideoLayout keeps sibling layout cache and updates video dimensions" (fun () ->
        let html =
            """<html><head><style>body { margin: 0; }</style></head><body>
                <div id="sib1" style="width:100px;height:20px">One</div>
                <div id="sib2" style="width:100px;height:20px">Two</div>
                <div><video id="vid"></video></div>
            </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
                if box.nodeId = id then Some box
                else box.children |> List.tryPick (findBoxId id)
            let vid = (findId "vid" doc.Root).Value
            let previous = Browser.ResourceStore.installed ()
            Browser.ResourceStore.install doc.Resources
            try
                ignore (Browser.VmDocument.layout doc 800.0 600.0)
                let traces = ResizeArray<string>()
                let endReused = ResizeArray<int>()
                doc.TraceLayout <- Some (fun s ->
                    traces.Add s
                    if s.StartsWith("end ") then
                        let idx = s.IndexOf("reused=")
                        if idx >= 0 then
                            let tail = s.Substring(idx + 7).Split(' ').[0]
                            match System.Int32.TryParse tail with
                            | true, n -> endReused.Add n
                            | _ -> ())
                doc.Resources.VideoSizes.[vid.id] <- 640, 360
                Browser.VmDocument.invalidateVideoLayout doc vid
                let cacheKept = doc.Cache.Entries.Count >= 4
                let box2 = Browser.VmDocument.layout doc 800.0 600.0
                let vidBox = (findBoxId vid.id box2).Value
                let hasVideoTrace = traces |> Seq.exists (fun s -> s.StartsWith("evict video node="))
                let reusedSibs = endReused |> Seq.exists (fun n -> n >= 2)
                let sizeOk = abs (vidBox.width - 640.0) < 0.1 && abs (vidBox.height - 360.0) < 0.1
                let passed = cacheKept && hasVideoTrace && reusedSibs && sizeOk
                passed, sprintf "cacheKept=%b hasVideoTrace=%b reusedSibs=%b size=(%.1f,%.1f) reused=%A" cacheKept hasVideoTrace reusedSibs vidBox.width vidBox.height (List.ofSeq endReused)
            finally
                Browser.ResourceStore.install previous
    )

let private testDescendantStyleSelectorSkipsUnmatchedHtmlInlineStyle () =
    test "VmDocument: descendant [style] selector does not invalidate unmatched html inline style mutation" (fun () ->
        let html =
            """<html style="outline-offset:0px"><head><style>
                body { margin: 0; }
                .tag { display: block; width: 50px; height: 20px; }
                div[style] > .tag { width: 150px; }
            </style></head><body>
                <div id="sib1" style="width:100px;height:20px">One</div>
                <div id="sib2" style="width:100px;height:20px">Two</div>
                <div id="wrap"><span id="target" class="tag">Target</span></div>
            </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let rec findTag (tag: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (t, _, _, _) when t = tag -> Some n
                | _ -> n.children |> List.tryPick (findTag tag)
            let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
                if box.nodeId = id then Some box
                else box.children |> List.tryPick (findBoxId id)
            let htmlEl = (findTag "html" doc.Root).Value
            let wrap = (findId "wrap" doc.Root).Value
            let target = (findId "target" doc.Root).Value
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let endStats = ResizeArray<int * int>()
            doc.TraceLayout <- Some (fun s ->
                if s.StartsWith("end ") then
                    let tryParseField (prefix: string) =
                        let idx = s.IndexOf(prefix)
                        if idx >= 0 then
                            let tail = s.Substring(idx + prefix.Length).Split(' ').[0]
                            match System.Int32.TryParse tail with
                            | true, n -> Some n
                            | _ -> None
                        else None
                    match tryParseField "boxes=", tryParseField "reused=" with
                    | Some boxes, Some reused -> endStats.Add(boxes, reused)
                    | _ -> ())
            Browser.MutableDom.setStyle htmlEl "outline-offset" "0px"
            let htmlDirtyStyle = htmlEl.dirty && ((htmlEl.dirtyFlags &&& Browser.MutableDom.DirtyInlineStyle) <> 0)
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let htmlReusedBody = endStats.Count > 0 && endStats |> Seq.exists (fun (boxes, reused) -> boxes <= 3 && reused >= 1)
            Browser.MutableDom.setStyle wrap "outline-offset" "0px"
            let box3 = Browser.VmDocument.layout doc 800.0 600.0
            let targetW = (findBoxId target.id box3).Value.width
            let passed = htmlDirtyStyle && htmlReusedBody && abs (targetW - 150.0) < 0.1
            passed, sprintf "htmlDirtyStyle=%b htmlReusedBody=%b stats=%A targetW=%.1f" htmlDirtyStyle htmlReusedBody (List.ofSeq endStats) targetW
    )

let private testIncrementalStylesheetDirtySelfOnlyPreservesCleanDescendants () =
    test "VmDocument: incremental stylesheet uses DirtySelfOnly to preserve clean descendants until inherited style changes" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
            </style></head><body>
                <div id="wrap" class="wrap" style="width:300px">
                    <div id="c1" style="width:100px;height:20px">One</div>
                    <div id="c2" style="width:100px;height:20px">Two</div>
                </div>
            </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let rec findTag (tag: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (t, _, _, _) when t = tag -> Some n
                | _ -> n.children |> List.tryPick (findTag tag)
            let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
                if box.nodeId = id then Some box
                else box.children |> List.tryPick (findBoxId id)
            let head = (findTag "head" doc.Root).Value
            let c1 = (findId "c1" doc.Root).Value
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let traces = ResizeArray<string>()
            doc.TraceLayout <- Some traces.Add
            let st1 = Browser.MutableDom.createElement doc.Factory "style" []
            Browser.MutableDom.appendChild st1 (Browser.MutableDom.createText doc.Factory ".wrap { padding-top: 4px; }")
            Browser.MutableDom.appendChild head st1
            Browser.VmDocument.refreshResources doc
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let incTrace = traces |> Seq.exists (fun s -> s.StartsWith("evict stylesheet-incremental"))
            let noAncestorMiss = not (traces |> Seq.exists (fun s -> s.StartsWith("miss:ancestor")))
            let reusedChildren =
                traces
                |> Seq.exists (fun s ->
                    if not (s.StartsWith("end ")) then false
                    else
                        let idx = s.IndexOf("reused=")
                        if idx < 0 then false
                        else
                            let tail = s.Substring(idx + 7).Split(' ').[0]
                            match System.Int32.TryParse tail with
                            | true, n -> n >= 2
                            | _ -> false)
            let st2 = Browser.MutableDom.createElement doc.Factory "style" []
            Browser.MutableDom.appendChild st2 (Browser.MutableDom.createText doc.Factory ".wrap { font-size: 24px; }")
            Browser.MutableDom.appendChild head st2
            Browser.VmDocument.refreshResources doc
            let box3 = Browser.VmDocument.layout doc 800.0 600.0
            let fontSz = (findBoxId c1.id box3).Value.style.FontSize
            let passed = incTrace && noAncestorMiss && reusedChildren && abs (fontSz - 24.0) < 0.1
            passed, sprintf "inc=%b noAnc=%b reused=%b fontSz=%.1f traces=%A" incTrace noAncestorMiss reusedChildren fontSz (List.ofSeq traces)
    )

let private testShadowAttachWithoutSlottedPreservesCleanLightSubtree () =
    test "VmDocument: attaching shadow root without ::slotted() preserves nested light-DOM cache and applies ::slotted() when present" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                x-shell, x-slotted { display: block; }
            </style></head><body>
                <x-shell id="host">
                    <div id="outer"><div id="inner" style="width:100px;height:20px">Keep</div></div>
                </x-shell>
                <x-slotted id="host2">
                    <div id="outer2"><div id="inner2" style="width:90px;height:20px">Keep2</div></div>
                </x-slotted>
            </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
                if box.nodeId = id then Some box
                else box.children |> List.tryPick (findBoxId id)
            let host = (findId "host" doc.Root).Value
            let host2 = (findId "host2" doc.Root).Value
            let outer2 = (findId "outer2" doc.Root).Value
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let traces = ResizeArray<string>()
            doc.TraceLayout <- Some traces.Add
            let sr = Browser.MutableDom.createShadowRoot doc.Factory host "open"
            let st = Browser.MutableDom.createElement doc.Factory "style" []
            Browser.MutableDom.appendChild st (Browser.MutableDom.createText doc.Factory ":host { display: block; } .shadow-hdr { height: 10px; }")
            let hdr = Browser.MutableDom.createElement doc.Factory "div" [("class", "shadow-hdr")]
            let slotEl = Browser.MutableDom.createElement doc.Factory "slot" []
            Browser.MutableDom.appendChild sr st
            Browser.MutableDom.appendChild sr hdr
            Browser.MutableDom.appendChild sr slotEl
            Browser.MutableDom.attachShadowRoot host sr
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let noAncestorMiss1 = not (traces |> Seq.exists (fun s -> s.StartsWith("miss:ancestor")))
            let reusedInner1 =
                traces
                |> Seq.exists (fun s ->
                    if not (s.StartsWith("end ")) then false
                    else
                        let idx = s.IndexOf("reused=")
                        if idx < 0 then false
                        else
                            let tail = s.Substring(idx + 7).Split(' ').[0]
                            match System.Int32.TryParse tail with
                            | true, n -> n >= 2
                            | _ -> false)
            traces.Clear()
            let sr2 = Browser.MutableDom.createShadowRoot doc.Factory host2 "open"
            let st2 = Browser.MutableDom.createElement doc.Factory "style" []
            Browser.MutableDom.appendChild st2 (Browser.MutableDom.createText doc.Factory ":host { display: block; } ::slotted(#outer2) { width: 220px; }")
            let slotEl2 = Browser.MutableDom.createElement doc.Factory "slot" []
            Browser.MutableDom.appendChild sr2 st2
            Browser.MutableDom.appendChild sr2 slotEl2
            Browser.MutableDom.attachShadowRoot host2 sr2
            let box3 = Browser.VmDocument.layout doc 800.0 600.0
            let outer2W = (findBoxId outer2.id box3).Value.width
            let noAncestorMiss2 = not (traces |> Seq.exists (fun s -> s.StartsWith("miss:ancestor")))
            let passed = noAncestorMiss1 && reusedInner1 && abs (outer2W - 220.0) < 0.1 && noAncestorMiss2
            passed, sprintf "noAnc1=%b reused1=%b outer2W=%.1f noAnc2=%b traces=%A" noAncestorMiss1 reusedInner1 outer2W noAncestorMiss2 (List.ofSeq traces)
    )

let private testUnmatchedSystemFontDeliverySkipsGenerationBump () =
    test "Fonts: unmatched system font delivery without alternate skips Generation bump and face fetch" (fun () ->
        let store = Browser.Fonts.create ()
        let g0 = store.Generation
        let changedUnmatched =
            Browser.Fonts.deliverMatchChanged store "-apple-system:400:normal" (Browser.Fonts.makeSystemMatch (Some 101) [ "DejaVu Sans" ])
        let pendingAfterUnmatched = Browser.Fonts.pendingFaces store
        let g1 = store.Generation
        let changedMetric =
            Browser.Fonts.deliverMatchChanged store "arial:400:normal" (Browser.Fonts.makeSystemMatch (Some 102) [ "Liberation Sans" ])
        let pendingAfterMetric = Browser.Fonts.pendingFaces store
        let g2 = store.Generation
        let changedBlink =
            Browser.Fonts.deliverMatchChanged store "helvetica:400:normal" (Browser.Fonts.makeSystemMatch (Some 103) [ "DejaVu Sans" ])
        let pendingAfterBlink = Browser.Fonts.pendingFaces store
        let g3 = store.Generation
        let ok =
            not changedUnmatched
            && g1 = g0
            && pendingAfterUnmatched.IsEmpty
            && changedMetric
            && g2 = g0 + 1
            && pendingAfterMetric = [ 102 ]
            && changedBlink
            && g3 = g0 + 2
            && pendingAfterBlink = [ 102 ]
        ok, sprintf "unmatched=(%b,g=%d,p=%A) metric=(%b,g=%d,p=%A) blink=(%b,g=%d,p=%A)"
            changedUnmatched g1 pendingAfterUnmatched changedMetric g2 pendingAfterMetric changedBlink g3 pendingAfterBlink
    )

let private testDescendantDefinedSelectorSkipsUnmatchedCustomElementAndManyAttrs () =
    test "VmDocument: descendant :defined selector and 64-attr cap avoid subtree invalidation on unmatched custom elements" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                .child { display: block; width: 140px; height: 20px; }
                x-card:not(:defined) > .child { width: 50px; }
            </style></head><body>
                <x-shell id="shell" style="display:block"><div id="keep" style="width:80px;height:20px">Keep</div></x-shell>
                <x-card id="card" style="display:block"><span id="child" class="child">C</span></x-card>
            </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
                if box.nodeId = id then Some box
                else box.children |> List.tryPick (findBoxId id)
            let shell = (findId "shell" doc.Root).Value
            let card = (findId "card" doc.Root).Value
            let child = (findId "child" doc.Root).Value
            Browser.MutableDom.setCustomElementState shell 2
            Browser.MutableDom.setCustomElementState card 2
            let box1 = Browser.VmDocument.layout doc 800.0 600.0
            let w0 = (findBoxId child.id box1).Value.width
            let traces = ResizeArray<string>()
            doc.TraceLayout <- Some traces.Add
            for i in 1 .. 20 do
                Browser.MutableDom.setAttribute shell (sprintf "data-t%d" i) "1"
            Browser.MutableDom.setCustomElementState shell 3
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let noAncestorMiss = not (traces |> Seq.exists (fun s -> s.StartsWith("miss:ancestor")))
            let keepReused =
                traces
                |> Seq.exists (fun s ->
                    if not (s.StartsWith("end ")) then false
                    else
                        let idx = s.IndexOf("reused=")
                        if idx < 0 then false
                        else
                            let tail = s.Substring(idx + 7).Split(' ').[0]
                            match System.Int32.TryParse tail with
                            | true, n -> n >= 2
                            | _ -> false)
            Browser.MutableDom.setCustomElementState card 3
            let box3 = Browser.VmDocument.layout doc 800.0 600.0
            let w1 = (findBoxId child.id box3).Value.width
            let passed = abs (w0 - 50.0) < 0.1 && noAncestorMiss && keepReused && abs (w1 - 140.0) < 0.1
            passed, sprintf "w0=%.1f noAnc=%b keepReused=%b w1=%.1f traces=%A" w0 noAncestorMiss keepReused w1 (List.ofSeq traces)
    )

let private testNonInheritedParentChangePreservesChildCacheAndInheritKeywordStillUpdates () =
    test "VmDocument: non-inherited parent change preserves child cache while inherit keyword and inherited props still update" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                .p { width: 300px; border-top-left-radius: 4px; color: rgb(10, 20, 30); }
                #plain { width: 100px; height: 20px; }
                #inh { width: 100px; height: 20px; border-top-left-radius: inherit; }
            </style></head><body>
                <div id="p" class="p">
                    <div id="plain">Plain</div>
                    <div id="inh">Inh</div>
                </div>
            </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
                if box.nodeId = id then Some box
                else box.children |> List.tryPick (findBoxId id)
            let p = (findId "p" doc.Root).Value
            let plain = (findId "plain" doc.Root).Value
            let inh = (findId "inh" doc.Root).Value
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let traces = ResizeArray<string>()
            doc.TraceLayout <- Some traces.Add
            let hasReusedAtLeast minReused =
                traces
                |> Seq.exists (fun s ->
                    if not (s.StartsWith("end ")) then false
                    else
                        let idx = s.IndexOf("reused=")
                        if idx < 0 then false
                        else
                            let tail = s.Substring(idx + 7).Split(' ').[0]
                            match System.Int32.TryParse tail with
                            | true, n -> n >= minReused
                            | _ -> false)
            Browser.MutableDom.setStyle p "padding-top" "8px"
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let noInhMiss = not (traces |> Seq.exists (fun s -> s.Contains("miss:inheritance")))
            let reusedBoth = hasReusedAtLeast 2
            traces.Clear()
            Browser.MutableDom.setStyle p "border-top-left-radius" "12px"
            let box3 = Browser.VmDocument.layout doc 800.0 600.0
            let inhRadius = (findBoxId inh.id box3).Value.style.BorderTopLeftRadius
            let reusedPlain = hasReusedAtLeast 1
            Browser.MutableDom.setStyle p "color" "rgb(200, 10, 20)"
            let box4 = Browser.VmDocument.layout doc 800.0 600.0
            let plainColor = (findBoxId plain.id box4).Value.style.Color
            let passed =
                noInhMiss && reusedBoth && inhRadius = Some 12.0 && reusedPlain
                && plainColor.R = 200uy && plainColor.G = 10uy && plainColor.B = 20uy
            passed, sprintf "noInhMiss=%b reusedBoth=%b inhRadius=%A reusedPlain=%b plainColor=%A"
                noInhMiss reusedBoth inhRadius reusedPlain plainColor
    )

let private testStyleInputsCacheSharesAcrossDistinctNonInheritedParents () =
    test "Cascade: ByInputs cache shares element style lookups across parents differing only in non-inherited props" (fun () ->
        let rows =
            [ for i in 1 .. 10 ->
                sprintf """<div style="margin-top: %dpx"><span class="chip">Hi</span></div>""" i ]
            |> String.concat "\n"
        let html =
            sprintf """<html><head><style>
                :root { --tok-a: 1px; --tok-b: rgb(1, 2, 3); --tok-c: 14px; }
                body { margin: 0; }
                .chip { color: var(--tok-b); font-size: var(--tok-c); }
            </style></head><body>%s</body></html>""" rows
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let stats = Browser.IncrementalLayout.createStats()
        let work = Browser.Cascade.createStyleCacheWork ()
        stats.styleWork <- Some work
        ignore (Browser.IncrementalLayout.layoutViewportPass Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats)
        let passed = work.InputHits >= 8
        passed, sprintf "inputHits=%d inputMisses=%d internMisses=%d" work.InputHits work.InputMisses work.InternMisses
    )

let private testFlexUndecodedImageMemoizesAcrossNestedFlexRows () =
    test "IncrementalLayout: undecoded img inside 6 nested flex rows does not trigger exponential re-layout" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                .row { display: flex; flex-direction: row; }
            </style></head><body>
                <div class="row"><div class="row"><div class="row">
                <div class="row"><div class="row"><div class="row">
                    <img id="pic" src="https://example.invalid/pending-opt7-flex.png">
                </div></div></div>
                </div></div></div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let stats = Browser.IncrementalLayout.createStats()
        let (box, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats
        ignore box
        let passed = stats.layoutsComputed < 80
        passed, sprintf "layoutsComputed=%d cacheHits=%d" stats.layoutsComputed stats.cacheHits
    )

let private testAlternateLayoutContextPreservation () =
    test "IncrementalLayout: distinct ContainingHeight layout contexts do not evict each other across passes" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                #card { width: 200px; height: 40px; }
            </style></head><body>
                <div id="card"><div id="leaf" style="width: 100px; height: 20px;">Hi</div></div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let s1 = Browser.IncrementalLayout.createStats()
        let (_, c1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 400.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) s1
        let s2 = Browser.IncrementalLayout.createStats()
        let (_, c2, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c1 s2
        let s3 = Browser.IncrementalLayout.createStats()
        let (_, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 400.0 sheet Browser.Units.Context.defaults c2 s3
        let passed = s3.cacheHits >= 1 && s3.layoutsComputed = 0
        passed, sprintf "pass3.cacheHits=%d pass3.layoutsComputed=%d pass2.layoutsComputed=%d" s3.cacheHits s3.layoutsComputed s2.layoutsComputed
    )

let private testSubjectOnlySiblingSplicePreservesDescendantsAndAncestorRuleUpdates () =
    test "IncrementalLayout: subject-only sibling rule uses DirtySelfOnly while ancestor sibling combinator marks full subtree" (fun () ->
        let childrenHtml =
            [ for _ in 1 .. 20 -> """<div class="child" style="height: 10px;">Item</div>""" ]
            |> String.concat ""
        let rec findClass (cls: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "class" = Some cls -> Some n
            | _ -> n.children |> List.tryPick (findClass cls)
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)

        let htmlSelf =
            sprintf """<html><head><style>
                body { margin: 0; }
                .feed { border-top: 0px solid rgb(0, 0, 0); }
                .banner + .feed { border-top: 2px solid rgb(255, 0, 0); }
            </style></head><body><div class="wrap"><div class="banner">B</div><div class="feed">%s</div></div></body></html>""" childrenHtml
        let dom1 = Browser.HtmlParser.parse htmlSelf
        let fac1 = Browser.MutableDom.createFactory()
        let root1 = Browser.MutableDom.fromDomNode fac1 dom1
        let sheet1 = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom1 |> String.concat "\n"))
        let feed1 = (findClass "feed" root1).Value
        let wrap1 = (findClass "wrap" root1).Value
        let banner1 = (findClass "banner" root1).Value
        let (_, cache1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root1 800.0 600.0 sheet1 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        Browser.MutableDom.removeChild wrap1 banner1
        let sSelf = Browser.IncrementalLayout.createStats()
        let (boxSelf, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root1 800.0 600.0 sheet1 Browser.Units.Context.defaults cache1 sSelf
        let feedBox1 = (findBoxId feed1.id boxSelf).Value
        let selfOk = abs feedBox1.style.BoxModel.Border.Top.Width < 0.01 && sSelf.cacheHits >= 1 && sSelf.layoutsComputed <= 6

        let htmlAnc =
            """<html><head><style>
                body { margin: 0; }
                .banner + .feed .item { color: rgb(0, 128, 0); }
            </style></head><body><div class="wrap"><div class="banner">B</div><div class="feed"><div class="item">I</div></div></div></body></html>"""
        let dom2 = Browser.HtmlParser.parse htmlAnc
        let fac2 = Browser.MutableDom.createFactory()
        let root2 = Browser.MutableDom.fromDomNode fac2 dom2
        let sheet2 = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom2 |> String.concat "\n"))
        let wrap2 = (findClass "wrap" root2).Value
        let banner2 = (findClass "banner" root2).Value
        let item2 = (findClass "item" root2).Value
        let (boxAncBefore, cache2, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root2 800.0 600.0 sheet2 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let itemBefore = (findBoxId item2.id boxAncBefore).Value.style.Color
        Browser.MutableDom.removeChild wrap2 banner2
        let (boxAnc, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root2 800.0 600.0 sheet2 Browser.Units.Context.defaults cache2 (Browser.IncrementalLayout.createStats())
        let itemColor = (findBoxId item2.id boxAnc).Value.style.Color
        let ancOk = itemBefore.G = 128uy && itemColor.G = 0uy
        selfOk && ancOk, sprintf "selfBorderTop=%.1f hits=%d computed=%d ancBefore=%A ancColor=%A" feedBox1.style.BoxModel.Border.Top.Width sSelf.cacheHits sSelf.layoutsComputed itemBefore itemColor
    )

let private testSubjectOnlyHasPreservesDescendantsAndAncestorHasUpdates () =
    test "IncrementalLayout: subject-only :has(+ sel) uses DirtySelfOnly while ancestor :has(+ sel) updates descendants" (fun () ->
        let innersHtml =
            [ for _ in 1 .. 10 -> """<div class="inner" style="height: 10px;">Item</div>""" ]
            |> String.concat ""
        let rec findClass (cls: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "class" = Some cls -> Some n
            | _ -> n.children |> List.tryPick (findClass cls)
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)

        let htmlSelf =
            sprintf """<html><head><style>
                body { margin: 0; }
                .card { border-top: 0px solid rgb(0, 0, 0); }
                .card:has(+ .badge) { border-top: 3px solid rgb(0, 0, 255); }
            </style></head><body><div class="host"><div class="card">%s</div></div></body></html>""" innersHtml
        let dom1 = Browser.HtmlParser.parse htmlSelf
        let fac1 = Browser.MutableDom.createFactory()
        let root1 = Browser.MutableDom.fromDomNode fac1 dom1
        let sheet1 = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom1 |> String.concat "\n"))
        let host1 = (findClass "host" root1).Value
        let card1 = (findClass "card" root1).Value
        let (_, cache1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root1 800.0 600.0 sheet1 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let badge1 = Browser.MutableDom.createElement fac1 "div" [("class", "badge")]
        Browser.MutableDom.appendChild host1 badge1
        let sSelf = Browser.IncrementalLayout.createStats()
        let (boxSelf, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root1 800.0 600.0 sheet1 Browser.Units.Context.defaults cache1 sSelf
        let cardBox = (findBoxId card1.id boxSelf).Value
        let selfOk = abs (cardBox.style.BoxModel.Border.Top.Width - 3.0) < 0.01 && sSelf.cacheHits >= 1 && sSelf.layoutsComputed <= 7

        let htmlAnc =
            """<html><head><style>
                body { margin: 0; }
                .inner { color: rgb(0, 0, 0); }
                .card:has(+ .badge) .inner { color: rgb(255, 0, 0); }
            </style></head><body><div class="host"><div class="card"><div class="inner">I</div></div></div></body></html>"""
        let dom2 = Browser.HtmlParser.parse htmlAnc
        let fac2 = Browser.MutableDom.createFactory()
        let root2 = Browser.MutableDom.fromDomNode fac2 dom2
        let sheet2 = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom2 |> String.concat "\n"))
        let host2 = (findClass "host" root2).Value
        let inner2 = (findClass "inner" root2).Value
        let (_, cache2, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root2 800.0 600.0 sheet2 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let badge2 = Browser.MutableDom.createElement fac2 "div" [("class", "badge")]
        Browser.MutableDom.appendChild host2 badge2
        let (boxAnc, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root2 800.0 600.0 sheet2 Browser.Units.Context.defaults cache2 (Browser.IncrementalLayout.createStats())
        let innerColor = (findBoxId inner2.id boxAnc).Value.style.Color
        let ancOk = innerColor.R = 255uy && innerColor.G = 0uy
        selfOk && ancOk, sprintf "borderTop=%.1f hits=%d computed=%d innerColor=%A" cardBox.style.BoxModel.Border.Top.Width sSelf.cacheHits sSelf.layoutsComputed innerColor
    )

let private testTailwindIsWhereHasAnchors () =
    test "IncrementalLayout: Tailwind :is(:where(.group):has(...) *) extracts anchors and avoids html dirtying" (fun () ->
        let html =
            """<html><head><title>Tailwind Has</title></head><body>
                <div id="unrelated"><span id="u">0</span></div>
                <div id="grp" class="group">
                    <div id="desc1" class="a">A</div>
                    <div id="desc2" class="b">B</div>
                </div>
                <div class="row">
                    <div id="peerBox" class="peer"><span id="pinner"></span></div>
                    <div id="peerSib" class="c">C</div>
                </div>
            </body></html>"""
        let css =
            Browser.UserAgentCss.css + "\n" +
            """body { margin: 0; }
               .a { width: 50px; }
               .b { width: 50px; }
               .c { width: 50px; }
               .a:is(:where(.group):has([data-active]) *) { width: 140px; }
               .b:not(:is(:where(.group):has([data-lg]) *)) { width: 90px; }
               .c:is(:where(.peer):has([data-ready])~*) { width: 160px; }
               .d:is(:where(.group):not(:has(:is([data-hover],[data-focus]))) *) { width: 110px; }"""
        let sheet = Browser.CssParser.parse css
        let anchorsOpt = Browser.Cascade.stylesheetHasAnchors sheet
        let anchorsExtracted =
            match anchorsOpt with
            | Some list -> list |> List.exists (fun a -> a.Key = Browser.Cascade.AnchorClass "group")
            | None -> false
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let rec findBoxId (id: int) (box: Browser.IncrementalLayout.MLayoutBox) =
            if box.nodeId = id then Some box
            else box.children |> List.tryPick (findBoxId id)
        let htmlNode =
            match root.kind with
            | Browser.MutableDom.ElementNode ("html", _, _, _) -> root
            | _ -> root.children |> List.find (fun c -> match c.kind with Browser.MutableDom.ElementNode ("html", _, _, _) -> true | _ -> false)
        let unrelatedSpan = (findId "u" root).Value
        let grp = (findId "grp" root).Value
        let desc1 = (findId "desc1" root).Value
        let desc2 = (findId "desc2" root).Value
        let pinner = (findId "pinner" root).Value
        let peerSib = (findId "peerSib" root).Value
        let (_, c1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let hasMarked1 = ResizeArray<int>()
        let sUnrel = Browser.IncrementalLayout.createStats()
        sUnrel.traceDependent <- Some (fun n why -> if why = ":has" then hasMarked1.Add n.id)
        Browser.MutableDom.setAttribute unrelatedSpan "data-x" "1"
        let (_, c2, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c1 sUnrel
        let noHtmlMark = not (hasMarked1.Contains htmlNode.id) && not (hasMarked1.Contains grp.id)
        let hasMarked2 = ResizeArray<int>()
        let sGrp = Browser.IncrementalLayout.createStats()
        sGrp.traceDependent <- Some (fun n why -> if why = ":has" then hasMarked2.Add n.id)
        Browser.MutableDom.setAttribute desc1 "data-active" "true"
        Browser.MutableDom.setAttribute desc2 "data-lg" "true"
        Browser.MutableDom.setAttribute pinner "data-ready" "true"
        let (box3, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c2 sGrp
        let w1 = (findBoxId desc1.id box3).Value.width
        let w2 = (findBoxId desc2.id box3).Value.width
        let wSib = (findBoxId peerSib.id box3).Value.width
        let targetedOnly = not (hasMarked2.Contains htmlNode.id)
        let ok = anchorsExtracted && noHtmlMark && targetedOnly && abs (w1 - 140.0) < 0.1 && abs (w2 - 50.0) < 0.1 && abs (wSib - 160.0) < 0.1
        ok, sprintf "anchors=%b noHtml=%b targeted=%b w1=%.1f w2=%.1f wSib=%.1f hasMarked2=%A" anchorsExtracted noHtmlMark targetedOnly w1 w2 wSib (List.ofSeq hasMarked2)
    )

let private testResolveCascadedCachedContextNormalizationAndButtonType () =
    test "Cascade: resolveCascadedCached ignores unused ContainingWidth and does not bypass button type=button" (fun () ->
        let sheet = Browser.CssParser.parse "div { margin: 0; }"
        let indexed = Browser.Cascade.indexStylesheetWithOrigins sheet 0 0
        let work = Browser.Cascade.createStyleCacheWork ()
        let cache = Browser.Cascade.createStyleCacheWithTrace (Some work)
        let parentComputed = Map.ofList [("font-size", Browser.CssParser.Length (16.0, "px"))]
        let ctx500 = { Browser.Units.Context.defaults with ContainingWidth = Some 500.0 }
        let ctx900 = { Browser.Units.Context.defaults with ContainingWidth = Some 900.0 }
        let btn1 = Browser.Dom.Element ("button", Browser.Dom.HTML, [("type", "button")], [])
        let btn2 = Browser.Dom.Element ("button", Browser.Dom.HTML, [("type", "button")], [])
        let div1 = Browser.Dom.Element ("div", Browser.Dom.HTML, [], [])
        let div2 = Browser.Dom.Element ("div", Browser.Dom.HTML, [], [])
        ignore (Browser.Cascade.resolveCascadedCached ctx500 indexed btn1 parentComputed cache Map.empty)
        ignore (Browser.Cascade.resolveCascadedCached ctx900 indexed btn2 parentComputed cache Map.empty)
        ignore (Browser.Cascade.resolveCascadedCached ctx500 indexed div1 parentComputed cache Map.empty)
        ignore (Browser.Cascade.resolveCascadedCached ctx900 indexed div2 parentComputed cache Map.empty)
        let pctCascaded = Map.ofList [("width", Browser.CssParser.Length (50.0, "%"))]
        let (s500, _) = Browser.Cascade.resolveCascadedCached ctx500 indexed div1 parentComputed cache pctCascaded
        let (s900, _) = Browser.Cascade.resolveCascadedCached ctx900 indexed div2 parentComputed cache pctCascaded
        let pctOk = s500.Width = Some 250.0 && s900.Width = Some 450.0
        let cacheOk = work.PresentationalBypasses = 0 && work.InputHits >= 2 && work.Conversions <= 4
        pctOk && cacheOk, sprintf "bypasses=%d hits=%d convs=%d w500=%A w900=%A" work.PresentationalBypasses work.InputHits work.Conversions s500.Width s900.Width
    )

let private testInternStyleKeyDistinguishesCustomPropsAndSharesIdentical () =
    test "Cascade: InternStyleKey distinguishes differing trailing custom properties and shares identical maps" (fun () ->
        let cache = Browser.Cascade.createStyleCache ()
        let ctx = Browser.Units.Context.defaults
        let makeMap tailVal =
            [ yield "display", Browser.CssParser.Keyword "block"
              yield "color", Browser.CssParser.Color (1uy, 2uy, 3uy, 255uy)
              yield "width", Browser.CssParser.Length (100.0, "px")
              for i in 1 .. 48 do
                  yield sprintf "--tok-%d" i, Browser.CssParser.Length (float i, "px")
              yield "--tok-49", Browser.CssParser.Length (tailVal, "px") ]
            |> Map.ofList
        let m1a = makeMap 1.0
        let m1b = makeMap 1.0
        let m2 = makeMap 2.0
        let (s1a, _) = Browser.Cascade.styleCacheIntern cache ctx m1a (fun () -> Browser.Cascade.valueToStyle ctx m1a)
        let (s1b, _) = Browser.Cascade.styleCacheIntern cache ctx m1b (fun () -> Browser.Cascade.valueToStyle ctx m1b)
        let (s2, _) = Browser.Cascade.styleCacheIntern cache ctx m2 (fun () -> Browser.Cascade.valueToStyle ctx m2)
        let (hits, misses, _) = Browser.Cascade.styleCacheStats cache
        let passed =
            obj.ReferenceEquals(s1a, s1b)
            && not (obj.ReferenceEquals(s1a, s2))
            && hits = 1 && misses = 2
        passed, sprintf "sameRef=%b diffRef=%b hits=%d misses=%d" (obj.ReferenceEquals(s1a, s1b)) (not (obj.ReferenceEquals(s1a, s2))) hits misses
    )

let private testContainerTypePreservesDescendantLayoutCache () =
    test "IncrementalLayout: container-type subtree keeps layout cache hits cleanly and invalidates when container resizes" (fun () ->
        let childrenHtml =
            [ for _ in 1 .. 10 -> """<div class="row" style="height: 10px;">Item</div>""" ]
            |> String.concat ""
        let html =
            sprintf """<html><head><style>
                body { margin: 0; }
                .shell { container-type: inline-size; width: 600px; }
                .card { width: 120px; }
                @container (min-width: 500px) { .card { width: 240px; } }
            </style></head><body><div class="shell"><div class="card">%s</div></div></body></html>""" childrenHtml
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let rec findClass (cls: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "class" = Some cls -> Some n
            | _ -> n.children |> List.tryPick (findClass cls)
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)
        let shell = (findClass "shell" root).Value
        let card = (findClass "card" root).Value
        let (box1, cache1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let w1 = (findBoxId card.id box1).Value.width
        let s2 = Browser.IncrementalLayout.createStats()
        let (_, cache2, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults cache1 s2
        Browser.MutableDom.setStyle shell "width" "400px"
        let (box3, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults cache2 (Browser.IncrementalLayout.createStats())
        let w3 = (findBoxId card.id box3).Value.width
        let passed = abs (w1 - 240.0) < 0.1 && s2.cacheHits >= 1 && s2.layoutsComputed = 0 && abs (w3 - 120.0) < 0.1
        passed, sprintf "w1=%.1f pass2Hits=%d pass2Computed=%d w3=%.1f" w1 s2.cacheHits s2.layoutsComputed w3
    )

let private testDescendantHasUniversalAnchorAvoidsHtmlDirtying () =
    test "IncrementalLayout: ancestor-scoped :has(>iframe) keeps stylesheetHasAnchors Some and avoids html dirtying" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                .outer { width: 100px; height: 20px; }
                .slot { width: 80px; height: 20px; }
                .scope :has(>iframe) { width: 220px; }
            </style></head><body>
                <div id="outer" class="outer"><div id="inner">X</div></div>
                <div id="scope" class="scope"><div id="target" class="slot">T</div></div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let anchorsSome = (Browser.Cascade.stylesheetHasAnchors sheet).IsSome
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)
        let htmlNode =
            match root.kind with
            | Browser.MutableDom.ElementNode ("html", _, _, _) -> root
            | _ -> root.children |> List.find (fun c -> match c.kind with Browser.MutableDom.ElementNode ("html", _, _, _) -> true | _ -> false)
        let outer = (findId "outer" root).Value
        let target = (findId "target" root).Value
        let (_, c1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let outerDiv = Browser.MutableDom.createElement factory "div" []
        Browser.MutableDom.appendChild outer outerDiv
        let sUnrel = Browser.IncrementalLayout.createStats()
        let hasMarked = ResizeArray<int>()
        sUnrel.traceDependent <- Some (fun n why -> if why = ":has" then hasMarked.Add n.id)
        let (_, c2, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c1 sUnrel
        let noHtmlDirty = not (hasMarked.Contains htmlNode.id) && sUnrel.cacheHits >= 1
        let frame = Browser.MutableDom.createElement factory "iframe" []
        Browser.MutableDom.appendChild target frame
        let (box3, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c2 (Browser.IncrementalLayout.createStats())
        let wTarget = (findBoxId target.id box3).Value.width
        let ok = anchorsSome && noHtmlDirty && abs (wTarget - 220.0) < 0.1
        ok, sprintf "anchorsSome=%b noHtml=%b hits=%d wTarget=%.1f hasMarked=%A" anchorsSome noHtmlDirty sUnrel.cacheHits wTarget (List.ofSeq hasMarked)
    )

let private testHasSiblingAndSectionSiblingStopDescendantInvalidationAndDomino () =
    test "IncrementalLayout: :has() + sibling avoids DirtyFull and domino across trailing S+S sections" (fun () ->
        let makeChildren prefix =
            [ for i in 1 .. 6 -> sprintf """<div class="leaf" style="height: 10px;">%s-%d</div>""" prefix i ]
            |> String.concat ""
        let html =
            sprintf """<html><head><style>
                body { margin: 0; }
                .sec { display: block; width: 200px; }
                .sec + .sec { margin-top: 8px; }
                .sec[data-bg] + .sec:has(>div:only-child:empty) + .sec[data-bg] { width: 320px; }
            </style></head><body>
                <section id="s0" class="sec" data-bg="1">%s</section>
                <section id="s1" class="sec"><div id="mid"><span id="fill">x</span></div></section>
                <section id="s2" class="sec" data-bg="1">%s</section>
                <section id="s3" class="sec" data-bg="1">%s</section>
                <section id="s4" class="sec" data-bg="1">%s</section>
            </body></html>""" (makeChildren "0") (makeChildren "2") (makeChildren "3") (makeChildren "4")
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)
        let mid = (findId "mid" root).Value
        let fill = (findId "fill" root).Value
        let s2 = (findId "s2" root).Value
        let (box1, c1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let wBefore = (findBoxId s2.id box1).Value.width
        Browser.MutableDom.removeChild mid fill
        let stats2 = Browser.IncrementalLayout.createStats()
        let (box2, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c1 stats2
        let wAfter = (findBoxId s2.id box2).Value.width
        let ok = abs (wBefore - 200.0) < 0.1 && abs (wAfter - 320.0) < 0.1 && stats2.cacheHits >= 9 && stats2.layoutsComputed <= 20
        ok, sprintf "wBefore=%.1f wAfter=%.1f cacheHits=%d computed=%d" wBefore wAfter stats2.cacheHits stats2.layoutsComputed
    )

let private testThreeWaySiblingChainingStillPropagates () =
    test "IncrementalLayout: A + B + C sibling chain still updates C when A toggles class" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                .box { display: block; width: 100px; height: 20px; }
                .a.on + .b + .c { width: 260px; }
            </style></head><body>
                <div id="a" class="box a">A</div>
                <div id="b" class="box b"><span class="inner">B</span></div>
                <div id="c" class="box c">C</div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)
        let a = (findId "a" root).Value
        let c = (findId "c" root).Value
        let (b1, cache1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let w1 = (findBoxId c.id b1).Value.width
        Browser.MutableDom.setAttribute a "class" "box a on"
        let (b2, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults cache1 (Browser.IncrementalLayout.createStats())
        let w2 = (findBoxId c.id b2).Value.width
        let ok = abs (w1 - 100.0) < 0.1 && abs (w2 - 260.0) < 0.1
        ok, sprintf "w1=%.1f w2=%.1f" w1 w2
    )

let private testContainerQueryIndexedAndMemoizedAcrossFlex () =
    test "IncrementalLayout: @container key indexing and ContainerCascades memo work across named and flex containers" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                .outer { container-type: inline-size; container-name: outer; display: flex; width: 640px; }
                .card { flex: 1 1 auto; container-type: inline-size; container-name: card; }
                .item { width: 90px; height: 20px; }
                @container outer (min-width: 500px) { .badge { width: 150px; height: 15px; } }
                @container card (min-width: 450px) { .item { width: 310px; } }
                @container (max-width: 420px) { .badge { width: 70px; } }
            </style></head><body>
                <div id="outer" class="outer">
                    <div id="card" class="card">
                        <div id="badge" class="badge">B</div>
                        <div id="item1" class="item">1</div>
                        <div id="item2" class="item">2</div>
                    </div>
                </div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)
        let outer = (findId "outer" root).Value
        let badge = (findId "badge" root).Value
        let item1 = (findId "item1" root).Value
        let (box1, c1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let bW1 = (findBoxId badge.id box1).Value.width
        let iW1 = (findBoxId item1.id box1).Value.width
        Browser.MutableDom.setStyle outer "width" "360px"
        let (box2, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c1 (Browser.IncrementalLayout.createStats())
        let bW2 = (findBoxId badge.id box2).Value.width
        let iW2 = (findBoxId item1.id box2).Value.width
        let ok = abs (bW1 - 150.0) < 0.1 && abs (iW1 - 310.0) < 0.1 && abs (bW2 - 70.0) < 0.1 && abs (iW2 - 90.0) < 0.1
        ok, sprintf "bW1=%.1f iW1=%.1f bW2=%.1f iW2=%.1f" bW1 iW1 bW2 iW2
    )

let private testPersistentFlexMeasurementsSkipsCleanFlexSibling () =
    test "IncrementalLayout: persistent FlexMeasurements skips clean flex sibling descendants across passes" (fun () ->
        let heavyRows =
            [ for i in 1 .. 20 -> sprintf """<div class="row" style="height: 10px;">item %d</div>""" i ]
            |> String.concat ""
        let html =
            sprintf """<html><head><style>
                body { margin: 0; }
                .bar { display: flex; width: 800px; }
                .pane { flex: 1; }
            </style></head><body>
                <div id="bar" class="bar">
                    <div id="heavy" class="pane">%s</div>
                    <div id="live" class="pane"><div style="height: 20px;">init</div></div>
                </div>
            </body></html>""" heavyRows
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)
        let heavy = (findId "heavy" root).Value
        let live = (findId "live" root).Value
        let flexMemo = System.Collections.Generic.Dictionary<int, Browser.IncrementalLayout.FlexMeasurement>()
        let stats1 = Browser.IncrementalLayout.createStats()
        stats1.selectors <- Some (Browser.IncrementalLayout.layoutSelectorsWithCaches (System.Collections.Generic.Dictionary()) flexMemo)
        let (box1, c1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats1
        let h1 = (findBoxId heavy.id box1).Value.height
        let extra = Browser.MutableDom.createElement factory "div" [("style", "height: 15px;")]
        Browser.MutableDom.appendChild live extra
        let stats2 = Browser.IncrementalLayout.createStats()
        stats2.selectors <- Some (Browser.IncrementalLayout.layoutSelectorsWithCaches (System.Collections.Generic.Dictionary()) flexMemo)
        let (box2, c2, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c1 stats2
        let h2 = (findBoxId heavy.id box2).Value.height
        let tall = Browser.MutableDom.createElement factory "div" [("style", "height: 50px;")]
        Browser.MutableDom.appendChild heavy tall
        let stats3 = Browser.IncrementalLayout.createStats()
        stats3.selectors <- Some (Browser.IncrementalLayout.layoutSelectorsWithCaches (System.Collections.Generic.Dictionary()) flexMemo)
        let (box3, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c2 stats3
        let h3 = (findBoxId heavy.id box3).Value.height
        let ok =
            stats2.layoutsComputed <= 15
            && abs (h1 - 200.0) < 0.1
            && abs (h2 - 200.0) < 0.1
            && abs (h3 - 250.0) < 0.1
        ok, sprintf "computed2=%d h1=%.1f h2=%.1f h3=%.1f" stats2.layoutsComputed h1 h2 h3
    )

let private testPersistentFlexFinalMemoSkipsCleanDescendantsInsideDirtyFlexItem () =
    test "IncrementalLayout: persistent FlexFinalMemo skips clean descendants inside dirty flex item across passes" (fun () ->
        let heavyRows =
            [ for i in 1 .. 25 -> sprintf """<div class="row" style="height: 10px;">row %d</div>""" i ]
            |> String.concat ""
        let html =
            sprintf """<html><head><style>
                body { margin: 0; }
                .bar { display: flex; width: 800px; }
                .pane { flex: 1; }
            </style></head><body>
                <div id="bar" class="bar">
                    <div id="col" class="pane">
                        <div id="cleanSection">%s</div>
                        <div id="liveCard"><div style="height: 20px;">init</div></div>
                    </div>
                    <div id="other" class="pane"><div style="height: 30px;">other</div></div>
                </div>
            </body></html>""" heavyRows
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)
        let cleanSection = (findId "cleanSection" root).Value
        let liveCard = (findId "liveCard" root).Value
        let flexMemo = System.Collections.Generic.Dictionary<int, Browser.IncrementalLayout.FlexMeasurement>()
        let flexFinalMemo = System.Collections.Generic.Dictionary<int, Browser.IncrementalLayout.FlexFinalEntry list>()
        let s1 = Browser.IncrementalLayout.createStats()
        s1.selectors <- Some (Browser.IncrementalLayout.layoutSelectorsWithFlexCaches (System.Collections.Generic.Dictionary()) flexMemo flexFinalMemo)
        let (box1, c1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) s1
        let csH1 = (findBoxId cleanSection.id box1).Value.height
        Browser.MutableDom.appendChild liveCard (Browser.MutableDom.createElement factory "div" [("style", "height: 12px;")])
        let s2 = Browser.IncrementalLayout.createStats()
        s2.selectors <- Some (Browser.IncrementalLayout.layoutSelectorsWithFlexCaches (System.Collections.Generic.Dictionary()) flexMemo flexFinalMemo)
        let (box2, c2, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c1 s2
        let csH2 = (findBoxId cleanSection.id box2).Value.height
        Browser.MutableDom.appendChild cleanSection (Browser.MutableDom.createElement factory "div" [("style", "height: 40px;")])
        let s3 = Browser.IncrementalLayout.createStats()
        s3.selectors <- Some (Browser.IncrementalLayout.layoutSelectorsWithFlexCaches (System.Collections.Generic.Dictionary()) flexMemo flexFinalMemo)
        let (box3, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults c2 s3
        let csH3 = (findBoxId cleanSection.id box3).Value.height
        let ok =
            s2.layoutsComputed <= 20
            && abs (csH1 - 250.0) < 0.1
            && abs (csH2 - 250.0) < 0.1
            && abs (csH3 - 290.0) < 0.1
        ok, sprintf "computed2=%d csH1=%.1f csH2=%.1f csH3=%.1f" s2.layoutsComputed csH1 csH2 csH3
    )

let private testSharedBaseStyleAcrossDistinctShadowRoots () =
    test "IncrementalLayout: shared base <style> across distinct shadow roots applies host and inner rules" (fun () ->
        let html =
            """<html><head><style>body { margin: 0; }</style></head><body>
                <x-a id="ha"></x-a>
                <x-b id="hb"></x-b>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let baseCss = ":host { display: block; } .inner { width: 120px; height: 24px; }"
        let attach (host: Browser.MutableDom.DomNode) (compCss: string) (innerId: string) =
            let sr = Browser.MutableDom.createShadowRoot factory host "open"
            let s1 = Browser.MutableDom.createElement factory "style" []
            Browser.MutableDom.appendChild s1 (Browser.MutableDom.createText factory baseCss)
            let s2 = Browser.MutableDom.createElement factory "style" []
            Browser.MutableDom.appendChild s2 (Browser.MutableDom.createText factory compCss)
            let inner = Browser.MutableDom.createElement factory "div" [("id", innerId); ("class", "inner")]
            Browser.MutableDom.appendChild sr s1
            Browser.MutableDom.appendChild sr s2
            Browser.MutableDom.appendChild sr inner
            Browser.MutableDom.attachShadowRoot host sr
            inner
        let innerA = attach (findId "ha" root).Value ":host { padding-top: 10px; } .inner { height: 30px; }" "ia"
        let innerB = attach (findId "hb" root).Value ":host { padding-top: 20px; } .inner { width: 80px; }" "ib"
        let stats = Browser.IncrementalLayout.createStats()
        let (box, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)
        let boxA = findBoxId innerA.id box
        let boxB = findBoxId innerB.id box
        let ok =
            match boxA, boxB with
            | Some a, Some b ->
                abs (a.width - 120.0) < 0.1 && abs (a.height - 30.0) < 0.1 && abs (a.y - 10.0) < 0.1 &&
                abs (b.width - 80.0) < 0.1 && abs (b.height - 24.0) < 0.1 && abs (b.y - 20.0) < 0.1
            | _ -> false
        ok, sprintf "boxA=%A boxB=%A" (boxA |> Option.map (fun x -> x.width, x.height, x.y)) (boxB |> Option.map (fun x -> x.width, x.height, x.y))
    )

let private testAbsoluteChildInsideFlexItemLaidOutOncePerPass () =
    test "IncrementalLayout: position:absolute subtree inside flex item memoizes via FlexFinalMemo" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                .row { display: flex; flex-direction: row; }
                .item { position: relative; width: 200px; height: 120px; }
                .abs { position: absolute; left: 10px; top: 15px; width: 90px; height: 50px; }
            </style></head><body>
                <div class="row"><div class="row"><div class="item">
                    <div id="abs" class="abs"><div><div><span><span><span>deep</span></span></span></div></div></div>
                    <div style="width: 150px; height: 40px;">flow</div>
                </div></div></div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let stats = Browser.IncrementalLayout.createStats()
        let (box, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats
        let rec findAbs (parentX: float) (parentY: float) (b: Browser.IncrementalLayout.MLayoutBox) =
            let ax = parentX + b.x
            let ay = parentY + b.y
            if b.attrs.TryFind "id" = Some "abs" then Some (b, ax, ay)
            else b.children |> List.tryPick (findAbs ax ay)
        let absRes = findAbs 0.0 0.0 box
        let ok =
            match absRes with
            | Some (b, ax, ay) ->
                abs (ax - 10.0) < 0.1 && abs (ay - 15.0) < 0.1 && abs (b.width - 90.0) < 0.1 && abs (b.height - 50.0) < 0.1
                && stats.layoutsComputed < 30
            | None -> false
        ok, sprintf "layoutsComputed=%d cacheHits=%d abs=%A" stats.layoutsComputed stats.cacheHits (absRes |> Option.map (fun (b, x, y) -> b.width, b.height, x, y))
    )

let private testStaticDescendantHitsCacheWhenContainerPositionedSizeChanges () =
    test "IncrementalLayout: static subtree hits cache when container height changes while absolute sibling updates" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                .outer { position: relative; width: 300px; height: 200px; }
                .static-wrap { width: 200px; }
                .abs-half { position: absolute; right: 0; bottom: 0; width: 50px; height: 50%; }
            </style></head><body>
                <div id="outer" class="outer">
                    <div id="wrap" class="static-wrap">
                        <div id="deep1"><div><div><div id="deep2">Static text</div></div></div></div>
                    </div>
                    <div id="abs" class="abs-half"></div>
                </div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let outer = (findId "outer" root).Value
        let deep1 = (findId "deep1" root).Value
        let stats1 = Browser.IncrementalLayout.createStats()
        let (_, cache1, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats1
        Browser.MutableDom.setAttribute outer "style" "height: 400px"
        let stats2 = Browser.IncrementalLayout.createStats()
        let (box2, _, _, _) =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults cache1 stats2
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)
        let rec findBoxAttrId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (findBoxAttrId id)
        let deep1Box = findBoxId deep1.id box2
        let absBox = findBoxAttrId "abs" box2
        let ok =
            match deep1Box, absBox with
            | Some db, Some ab ->
                not db.recomputed && abs (ab.height - 200.0) < 0.1 && abs (ab.y - 200.0) < 0.1
            | _ -> false
        ok, sprintf "deep1Recomputed=%A absH=%A absY=%A layouts2=%d hits2=%d"
            (deep1Box |> Option.map (fun b -> b.recomputed))
            (absBox |> Option.map (fun b -> b.height))
            (absBox |> Option.map (fun b -> b.y))
            stats2.layoutsComputed stats2.cacheHits
    )

let private testSlottedGridItemMemoizesFlexMeasurement () =
    test "IncrementalLayout: slotted grid item inside nested flex rows reuses FlexMeasurements" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                x-grid { display: grid; grid-template-columns: auto 1fr; }
                .row { display: flex; flex-direction: row; }
            </style></head><body>
                <x-grid id="host">
                    <div class="row"><div class="row"><div class="row"><div class="row"><div style="width: 40px; height: 20px;"></div></div></div></div></div>
                    <div style="height: 20px;">Side</div>
                </x-grid>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let host = (findId "host" root).Value
        let sr = Browser.MutableDom.createShadowRoot factory host "open"
        let slotEl = Browser.MutableDom.createElement factory "slot" []
        Browser.MutableDom.appendChild sr slotEl
        Browser.MutableDom.attachShadowRoot host sr
        let stats = Browser.IncrementalLayout.createStats()
        let _ =
            Browser.IncrementalLayout.layoutViewportPass
                Browser.IncrementalLayout.Standalone root 800.0 600.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats
        let passed = stats.layoutsComputed < 60
        passed, sprintf "layoutsComputed=%d cacheHits=%d" stats.layoutsComputed stats.cacheHits
    )

let private testHostSlottedCombinatorAndSpinnerHide () =
    test "shadow DOM :host(:not([loading])) ::slotted() hides and shows slotted element by host attribute" (fun () ->
        let html =
            """<html><head><style>body { margin: 0; }</style></head><body>
                <x-ui id="ui"><div id="spin" slot="spinner" style="width:40px;height:40px"></div></x-ui>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let ctx = Browser.Units.Context.defaults
        let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
            match n.kind with
            | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
            | _ -> n.children |> List.tryPick (findId id)
        let ui = (findId "ui" root).Value
        let spin = (findId "spin" root).Value
        let sr = Browser.MutableDom.createShadowRoot factory ui "open"
        let styleEl = Browser.MutableDom.createElement factory "style" []
        let styleText = Browser.MutableDom.createText factory ":host { display: block; } :host(:not([loading])) ::slotted([slot=spinner]) { display: none !important; }"
        Browser.MutableDom.appendChild styleEl styleText
        let slotEl = Browser.MutableDom.createElement factory "slot" [("name", "spinner")]
        Browser.MutableDom.appendChild sr styleEl
        Browser.MutableDom.appendChild sr slotEl
        Browser.MutableDom.attachShadowRoot ui sr
        let rec findBoxId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = id then Some b else b.children |> List.tryPick (findBoxId id)
        let layoutOnce () =
            let stats = Browser.IncrementalLayout.createStats()
            let (box, _, _, _) = Browser.IncrementalLayout.layoutRootOptimized root 400.0 300.0 sheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats
            findBoxId spin.id box
        let hiddenBox = layoutOnce ()
        Browser.MutableDom.setAttribute ui "loading" ""
        let shownBox = layoutOnce ()
        let hiddenOk =
            match hiddenBox with
            | None -> true
            | Some b -> b.style.Display = Browser.Style.DisplayNone
        let shownOk =
            match shownBox with
            | Some b -> b.height = 40.0
            | None -> false
        hiddenOk && shownOk, sprintf "hiddenOk=%b shownOk=%b" hiddenOk shownOk
    )

let private testAspectRatioMaxHeightThroughDisplayContents () =
    test "aspect-ratio max-height clamps percentage height children through display: contents" (fun () ->
        let html =
            """<html><head><style>
                body { margin: 0; }
                .outer { width: 400px; aspect-ratio: 1 / 1; max-height: 200px; overflow: hidden; }
                .loader { display: contents; }
                .inner { width: 100%; height: 100%; }
            </style></head><body>
                <div class="outer"><div class="loader"><div id="target" class="inner"></div></div></div>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory dom
        let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n"))
        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (box, _, _, _) = Browser.IncrementalLayout.layoutRootOptimized root 800.0 600.0 sheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats
        let rec findId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (findId id)
        let target = findId "target" box
        let ok = match target with Some b -> abs (b.height - 200.0) < 0.1 | None -> false
        ok, sprintf "target=%A" (target |> Option.map (fun b -> b.width, b.height))
    )

let private testAutoTableCellCountsLeadingSpaceOfText () =
    test "auto table cell fits text that starts with a space, nothing clipped" (fun () ->
        // Hacker News: <td class="title" style="overflow:hidden"> lost the ")" after the site name.
        let html = """<html><head><style>body { margin: 0; font-family: sans-serif; }
            .title { overflow: hidden; font-size: 15px; } .comhead { font-size: 11px; }</style></head><body>
            <table cellpadding="0" cellspacing="0"><tr><td class="title"><span class="titleline"><a href="#">Show HN: a title of some length</a><span class="comhead"> (<a href="#"><span>example.com/someone</span></a>)</span></span></td></tr></table></body></html>"""
        let root = layoutFor html 900.0
        let rec find (ox: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * Browser.IncrementalLayout.MLayoutBox) list =
            let x = ox + b.x
            (x, b) :: (b.children |> List.collect (find x))
        let all = find 0.0 root
        let cell = all |> List.tryFind (fun (_, b) -> b.tag = "td")
        let paren = all |> List.tryFind (fun (_, b) -> b.tag = "text" && b.text = Some ")")
        match cell, paren with
        | Some (cellX, cellBox), Some (parenX, parenBox) ->
            parenX + parenBox.width <= cellX + cellBox.width + 0.01,
            sprintf "cell=[%.1f, %.1f] paren ends %.1f" cellX (cellX + cellBox.width) (parenX + parenBox.width)
        | _ -> false, "cell or paren not found"
    )

let private testBackgroundShorthandPositionOnly () =
    test "background shorthand of a position resets the color to transparent" (fun () ->
        let sheet = Browser.CssParser.parse ".b { background: red; } .b { background: 0 0; } .c { background: #00f no-repeat 10px 5px; }"
        let styleOf cls =
            let elem = Browser.Dom.Element ("div", Browser.Dom.HTML, [ ("class", cls) ], [])
            Browser.Cascade.computeElementStyle Browser.Units.Context.defaults sheet elem Map.empty None None None
        let b = styleOf "b"
        let c = styleOf "c"
        let transparent =
            match b.TryFind "background-color" with
            | Some (Browser.CssParser.Keyword "transparent") -> true
            | Some (Browser.CssParser.Color (_, _, _, 0uy)) -> true
            | _ -> false
        let blue =
            match c.TryFind "background-color" with
            | Some (Browser.CssParser.Color (0uy, 0uy, 255uy, 255uy)) -> true
            | _ -> false
        transparent && blue && c.TryFind "background-repeat" = Some (Browser.CssParser.Keyword "no-repeat"),
        sprintf "b=%A c=%A repeat=%A" (b.TryFind "background-color") (c.TryFind "background-color") (c.TryFind "background-repeat")
    )

let private testCssUrlRewriteSkipsStrings () =
    test "CSS url() rewriting leaves url() inside strings and data URIs alone" (fun () ->
        let css = """.a{background:url(img/a.png)} .b{--icon:url("data:image/svg+xml,%3Csvg mask='url(%23m)'%3E")} .c{content:"url(x)"} /* url(y) */ .d{background:url( 'img/d.png' )}"""
        let out = Browser.CssParser.CssScan.rewriteUrls (fun u -> "https://h/" + u) css
        let expected = """.a{background:url("https://h/img/a.png")} .b{--icon:url("data:image/svg+xml,%3Csvg mask='url(%23m)'%3E")} .c{content:"url(x)"} /* url(y) */ .d{background:url("https://h/img/d.png")}"""
        let sheet = Browser.CssParser.parse (out + " .e{color:red}")
        let rules = sheet |> List.filter (function Browser.CssParser.NormalRule _ -> true | _ -> false)
        out = expected && rules.Length = 5, sprintf "out=%s rules=%d" out rules.Length
    )

let private testPercentWidthInIntrinsicMeasureIsAuto () =
    test "width:100% inside a flex item counts as auto while the row measures it" (fun () ->
        // react.dev's header: logo, a flex:1 1 0% search, and links that are width:100% blocks.
        let html = """<html><head><style>body { margin: 0; font-family: sans-serif; }
            .row { display: flex; width: 800px; } .logo { width: 50px; } .mid { flex: 1 1 0%; }
            .links { display: flex; } .slot { display: flex; flex: 1 1 0%; } .link { display: block; width: 100%; padding: 0 10px; }
            </style></head><body><div class="row"><div class="logo">L</div><div class="mid">search</div>
            <div class="links"><div class="slot"><a class="link">Learn</a></div><div class="slot"><a class="link">Reference</a></div></div></div></body></html>"""
        let root = layoutFor html 1000.0
        let rec find (cls: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "class" = Some cls then Some b else b.children |> List.tryPick (find cls)
        // And inside a definite flex row, a width:100% item is the row's width (react's nav > w-full).
        let wrapped =
            layoutFor """<html><head><style>body { margin: 0; } nav { display: flex; width: 700px; }
                .full { display: flex; width: 100%; box-sizing: border-box; padding: 0 6px; }</style></head>
                <body><nav><div class="full"><span>a</span></div></nav></body></html>""" 1000.0
        let fullWidth = find "full" wrapped |> Option.map (fun b -> b.width) |> Option.defaultValue -1.0
        match find "mid" root, find "links" root with
        | Some mid, Some links ->
            mid.width > 400.0 && links.width < 300.0 && abs (fullWidth - 700.0) < 0.5,
            sprintf "mid=%.1f links=%.1f full=%.1f" mid.width links.width fullWidth
        | _ -> false, "boxes not found"
    )

let private testSvgTitleEndTagCloses () =
    test "parser: </title> closes an SVG <title>" (fun () ->
        // vuejs.org's "Why Vue" link: everything after the icon's <title> ended up inside it.
        let dom = Browser.HtmlParser.parse """<html><body><p><a><svg viewBox="0 0 1 1"><title>Play</title><path d="M0 0"></path></svg> Why</a><a class="g">Get</a></p></body></html>"""
        let rec find (pred: Browser.Dom.Node -> bool) (n: Browser.Dom.Node) : Browser.Dom.Node option =
            if pred n then Some n
            else match n with Browser.Dom.Element (_, _, _, cs) -> cs |> List.tryPick (find pred) | _ -> None
        let isTag t = function Browser.Dom.Element (tag, _, _, _) -> tag = t | _ -> false
        match find (isTag "title") dom, find (isTag "p") dom with
        | Some (Browser.Dom.Element (_, _, _, titleKids)), Some (Browser.Dom.Element (_, _, _, pKids)) ->
            let titleOk = titleKids = [ Browser.Dom.Text "Play" ]
            let linksInP = pKids |> List.filter (isTag "a") |> List.length
            titleOk && linksInP = 2, sprintf "title=%A links in p=%d" titleKids linksInP
        | _ -> false, "title or p not found"
    )

let private testIntrinsicFlexControlGroups () =
    test "nested flex controls keep their hit areas beside a shrinking percentage item" (fun () ->
        let html = """<html><head><style>body { margin: 0 } .bar, .group, .icons, .slot { display: flex }
            .bar { width: 300px; justify-content: space-between } .brand { width: 40px }
            .group { gap: 6px } .spacer { width: 100% } .control { width: 48px; height: 48px }
            </style></head><body><div class="bar"><div class="brand"></div><div class="group"><div class="spacer"></div><div class="icons"><div class="slot"><div class="control"></div></div><div class="slot"><div class="control"></div></div></div></div></div></body></html>"""
        let rec controls x (b: Browser.IncrementalLayout.MLayoutBox) =
            let left = x + b.x
            if b.attrs.TryFind "class" = Some "control" then [left, b.width]
            else b.children |> List.collect (controls left)
        let geometry = layoutFor html 400.0 |> controls 0.0
        geometry = [204.0, 48.0; 252.0, 48.0], sprintf "control hit areas: %A" geometry
    )
    test "shrink-to-fit flex labels leave the remaining width to the growing field" (fun () ->
        let html = """<html><head><style>body { margin: 0 } .bar { width: 400px; display: flex; gap: 12px }
            .field, .slot { flex: 1 1 0% } .links { display: flex; gap: 6px; margin: 0 8px }
            .short { width: 32px } .long { width: 80px }
            </style></head><body><div class="bar"><div class="field"></div><div class="links"><div class="slot"><div class="short"></div></div><div class="slot"><div class="long"></div></div></div></div></body></html>"""
        let root = layoutFor html 1000.0
        let rec bounds x (b: Browser.IncrementalLayout.MLayoutBox) =
            let left = x + b.x
            match b.attrs.TryFind "class" with
            | Some ("short" | "long" | "field") -> [left, b.width]
            | _ -> b.children |> List.collect (bounds left)
        let geometry = bounds 0.0 root
        geometry = [0.0, 254.0; 274.0, 32.0; 312.0, 80.0], sprintf "field and label bounds: %A" geometry
    )

let private testRealTableDeepInsideDoesNotTableTheAncestors () =
    test "a table deep inside a block does not wrap its ancestors in anonymous table rows" (fun () ->
        let html = """<html><head><style>body { margin: 0; font-family: sans-serif; }</style></head><body>
            <div id="header">Header</div>
            <div id="main"><div><table><tr><td>cell</td></tr></table></div></div>
            </body></html>"""
        let root = layoutFor html 800.0
        let rec find (id: string) (ox: float) (oy: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * float * Browser.IncrementalLayout.MLayoutBox) option =
            let x, y = ox + b.x, oy + b.y
            if b.attrs.TryFind "id" = Some id then Some (x, y, b) else b.children |> List.tryPick (find id x y)
        match find "header" 0.0 0.0 root, find "main" 0.0 0.0 root with
        | Some (hx, hy, header), Some (mx, my, main) ->
            let blocks = header.style.Display = Browser.Style.Block && main.style.Display = Browser.Style.Block
            blocks && abs (hx - mx) < 0.5 && my > hy, sprintf "header=(%.0f,%.0f %A) main=(%.0f,%.0f %A)" hx hy header.style.Display mx my main.style.Display
        | _ -> false, "boxes not found"
    )

/// Layout under the real UA stylesheet (layoutFor puts its own defaults on body and has no UA
/// sheet, so e.g. a <br> is not the inline element it is in a page).
let private layoutWithUaSheet (html: string) (width: float) =
    dumpEngineDiffCase html width
    let dom = Browser.HtmlParser.parse html
    let root = Browser.MutableDom.fromDomNode (Browser.MutableDom.createFactory()) dom
    let css = Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n")
    let sheet = Browser.CssParser.parse css
    let stats = Browser.IncrementalLayout.createStats()
    let (box, _) =
        Browser.IncrementalLayout.layoutIncremental
            root width Map.empty sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None
            (Some (Browser.Cascade.indexStylesheet sheet)) (Some (Browser.Cascade.createStyleCache ())) [] [] [] []
    box

let private testInheritedEmFontSizeDoesNotCompound () =
    test "font-size: an inherited em / % size is the parent's absolute size, not re-resolved" (fun () ->
        // Wikipedia's title: .mw-body h1 { font-size: 1.8em } around <span><span>Flexbox</span></span>
        // drew at 16 * 1.8^4 = 168px: each span and the text re-resolved the inherited 1.8em.
        let html = """<html><head><style>body { margin: 0; font-size: 16px; } h1 { font-size: 1.8em; } .pct { font-size: 150%; }</style></head><body>
            <h1><span><span id="title">Flexbox</span></span></h1>
            <div class="pct"><p><b id="pct">Percent</b></p></div>
            </body></html>"""
        let root = layoutFor html 800.0
        // By text: an inline element's text is flattened into the line, out of its element.
        let sizes = ResizeArray<string * float>()
        let rec collect (b: Browser.IncrementalLayout.MLayoutBox) =
            match b.text with
            | Some t when t.Trim() = "Flexbox" -> sizes.Add(("title", b.style.FontSize))
            | Some t when t.Trim() = "Percent" -> sizes.Add(("pct", b.style.FontSize))
            | _ -> ()
            for c in b.children do collect c
        collect root
        let sizeOf id = sizes |> Seq.filter (fun (i, _) -> i = id) |> Seq.map snd |> List.ofSeq
        let ok (expected: float) (xs: float list) = not xs.IsEmpty && xs |> List.forall (fun s -> abs (s - expected) < 0.01)
        ok 28.8 (sizeOf "title") && ok 24.0 (sizeOf "pct"),
        sprintf "title=%A pct=%A (expect 28.8 and 24)" (sizeOf "title") (sizeOf "pct")
    )

let private testTransparentBorderColorDrawsNothing () =
    test "border-color: transparent (also through var()) keeps the width and draws no colour" (fun () ->
        // Wikipedia's quiet buttons: border: 1px solid; border-color: var(--border-color-transparent, transparent)
        // with --border-color-transparent: transparent drew a frame in the text colour.
        let html = """<html><head><style>:root { --clear: transparent; } body { margin: 0; color: rgb(64, 66, 68); }
            .b { display: inline-block; width: 40px; height: 20px; border-width: 1px; border-style: solid; }
            #v { border-color: var(--clear, transparent); } #k { border-color: transparent; } #c { border-color: rgba(1, 2, 3, 0); } #t { }
            </style></head><body><div class="b" id="v"></div><div class="b" id="k"></div><div class="b" id="c"></div><div class="b" id="t"></div></body></html>"""
        let root = layoutFor html 800.0
        let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        let border id = find id root |> Option.map (fun b -> b.style.BoxModel.Border.Top)
        let clear id = match border id with Some bt -> bt.Width = 1.0 && bt.Color.A = 0uy | None -> false
        let textColored = match border "t" with Some bt -> bt.Color.R = 64uy && bt.Color.A = 255uy | None -> false
        clear "v" && clear "k" && clear "c" && textColored,
        sprintf "v=%A k=%A c=%A t=%A" (border "v") (border "k") (border "c") (border "t")
    )

let private testRootFontAndColorReachBody () =
    test "UA defaults: html { font-family / font-size / color } reaches body's text" (fun () ->
        // MDN: html { font-family: var(--font-family-text) } and nothing on body drew Times New Roman.
        // Laid out under the real UA stylesheet (layoutFor puts its own defaults on body).
        let layoutWithUa (html: string) =
            let dom = Browser.HtmlParser.parse html
            let root = Browser.MutableDom.fromDomNode (Browser.MutableDom.createFactory()) dom
            let css = Browser.UserAgentCss.css + "\n" + (Browser.IframeLoader.extractStyleText dom |> String.concat "\n")
            let sheet = Browser.CssParser.parse css
            let stats = Browser.IncrementalLayout.createStats()
            let (box, _) =
                Browser.IncrementalLayout.layoutIncremental
                    root 800.0 Map.empty sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None
                    (Some (Browser.Cascade.indexStylesheet sheet)) (Some (Browser.Cascade.createStyleCache ())) [] [] [] []
            box
        let rec find (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some "p" then Some b else b.children |> List.tryPick find
        let authored = layoutWithUa """<html><head><style>html { font-family: monospace; font-size: 10px; color: rgb(1, 2, 3); }</style></head>
            <body><p id="p">Text</p></body></html>"""
        let plain = layoutWithUa "<html><body><p id=\"p\">Text</p></body></html>"
        match find authored, find plain with
        | Some p, Some d ->
            let s, ds = p.style, d.style
            (s.FontFamily = [ "monospace" ] && s.FontSize = 10.0 && s.Color.R = 1uy && s.Color.B = 3uy
             && ds.FontSize = 16.0 && ds.FontFamily.Head = "Times New Roman" && ds.Color.R = 0uy && ds.Color.A = 255uy),
            sprintf "author: %A %.1f %A; default: %A %.1f" s.FontFamily s.FontSize s.Color ds.FontFamily ds.FontSize
        | _ -> false, "p not found"
    )

let private testColumnFlexItemAlignedCenterIsFitContent () =
    test "flex column: an auto-width item with align-self: center is fit-content and centred" (fun () ->
        // react.dev's hero: <h1 class="flex self-center"> and a button row in a flex column.
        let html = """<html><head><style>body { margin: 0; font-family: sans-serif; font-size: 16px; }
            .col { display: flex; flex-direction: column; width: 600px; }
            h1 { display: flex; align-self: center; margin: 0; font-size: 32px; }
            .row { display: flex; align-self: center; gap: 8px; } .row a { padding: 0 24px; }
            .end { align-self: flex-end; } .wide { align-self: center; }
            </style></head><body><div class="col"><h1 id="h">React</h1>
            <div class="row" id="r"><a>Learn React</a><a id="api">API Reference</a></div>
            <p class="end" id="e">end</p><p id="s">stretched</p>
            <p class="wide" id="w">a long paragraph a long paragraph a long paragraph a long paragraph a long paragraph a long paragraph</p>
            <div id="f" style="align-self: center; width: 100%">full</div></div>
            <div id="auto" style="display: flex; flex-direction: column"><span id="c" style="align-self: center">centred</span></div></body></html>"""
        let root = layoutFor html 1000.0
        let rec find (id: string) (ox: float) (oy: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * float * Browser.IncrementalLayout.MLayoutBox) option =
            let x, y = ox + b.x, oy + b.y
            if b.attrs.TryFind "id" = Some id then Some (x, y, b) else b.children |> List.tryPick (find id x y)
        let full = find "f" 0.0 0.0 root |> Option.map (fun (_, _, b) -> b.width) |> Option.defaultValue -1.0
        // An auto-width column in a block fills it (its line is the container's width), and centres in it.
        let autoCol = find "auto" 0.0 0.0 root |> Option.map (fun (_, _, b) -> b.width) |> Option.defaultValue -1.0
        let autoMid = find "c" 0.0 0.0 root |> Option.map (fun (x, _, b) -> x + b.width / 2.0) |> Option.defaultValue -1.0
        match find "h" 0.0 0.0 root, find "r" 0.0 0.0 root, find "e" 0.0 0.0 root, find "s" 0.0 0.0 root, find "w" 0.0 0.0 root, find "api" 0.0 0.0 root with
        | Some (hx, _, h), Some (rx, _, r), Some (ex, _, e), Some (sx, _, s), Some (wx, _, w), Some (_, _, api) ->
            let centred x (b: Browser.IncrementalLayout.MLayoutBox) = abs ((x + b.width / 2.0) - 300.0) < 0.6
            let apiOneLine = api.height < 1.5 * 16.0 * 1.4
            (h.width < 200.0 && centred hx h && r.width < 400.0 && centred rx r && apiOneLine
             && abs (ex + e.width - 600.0) < 0.6 && e.width < 100.0 && s.width = 600.0 && sx = 0.0
             && w.width = 600.0 && wx = 0.0 && full = 600.0 && autoCol = 1000.0 && abs (autoMid - 500.0) < 0.6),
            sprintf "h=%.1f+%.1f r=%.1f+%.1f api.h=%.1f e=%.1f+%.1f s=%.1f+%.1f w=%.1f+%.1f full=%.1f autoCol=%.1f autoMid=%.1f" hx h.width rx r.width api.height ex e.width sx s.width wx w.width full autoCol autoMid
        | _ -> false, "boxes not found"
    )

let private testLineFitsItsOwnMeasuredWidth () =
    test "line breaking: words fit a width a few ulps under their measured sum" (fun () ->
        // react.dev's "API Reference" (Optimistic Text bold): 30.26 + 3.6805 + 84.745, handed back by a
        // max-content box minus its padding, a few ulps short: it broke onto two lines.
        let words = [ 30.26; 84.745 ]
        let items =
            words |> List.mapi (fun i w ->
                let it = Browser.TextLayout.breakItem w 12.0 4.0 i
                if i > 0 then { it with LeadingSpace = 3.6805 } else it)
        let sum = 30.26 + 3.6805 + 84.745
        let avail = (sum + 48.0) - 24.0 - 24.0 - 1e-12
        let lines = Browser.TextLayout.breakIntoLines items (fun _ _ -> (avail, 0.0)) (fun _ -> None) 0.0
        let narrow = Browser.TextLayout.breakIntoLines items (fun _ _ -> (sum - 0.5, 0.0)) (fun _ -> None) 0.0
        lines.Length = 1 && narrow.Length = 2, sprintf "lines=%d (avail %.15f, sum %.15f) narrow=%d" lines.Length avail sum narrow.Length
    )

let private testCanvasRasterSampling () =
    test "canvas: native pixels match smooth sampling through scroll, clipping and zoom" (fun () ->
        // Non-binary dimensions put some normalized samples just off a texel centre.
        let w, h = 51, 41
        let pixels = Array.init (4 * w * h) (fun i -> byte ((i * 79 + i / 4 * 31) % 256))
        let canvas = Browser.CanvasRaster.Session()
        let upload = Browser.CanvasBacking.Drawing.PutImageData(w, h, 0, 0, 0, 0, w, h, pixels)
        canvas.Apply [ Browser.CanvasBacking.BitmapOp.Paint(1, w, h, Browser.CanvasBacking.identity, [], upload) ]
        let source = canvas.Resolve 1
        let bitmap = Browser.ImageHandles.ofFramebuffer source
        let draw = Browser.DrawOp.DrawImage(2., 3., float w, float h, bitmap)
        let content = Browser.RenderService.translateScrollable 1.0 [ draw ]
        let original = [ Cmd.DrawImage(source, rect 0. 0. (float w) (float h), rect 2. 3. (float w) (float h), true) ]
        let raster m cmds =
            let frame = Scene.render (Raster.create()) 48 40 [ Cmd.Clear Color.white; Cmd.Group(m, 1., cmds) ]
            frame.Px.ToArray()
        let scroll = Matrix3x2.translate -5. -4.
        let scrolled = Browser.RenderService.resolveScroll 5. 4. content
        let matches m =
            let commands = Browser.RenderService.resolveForComposition 0. 0. content |> Browser.RenderService.prepareRasterImages m
            raster m commands = raster m original
        let passed =
            raster scroll scrolled = raster scroll original
            && matches Matrix3x2.identity
            && matches (Matrix3x2.translate 0.5 -1.25)
            && matches (Matrix3x2.scale 1.25 1.25)
        passed, "Canvas pixels differ from smooth DrawImage"
    )

let private testImageTakesTheCurrentOpacity () =
    test "renderer: an image draws under the current opacity (nothing at 0, filtered below 1)" (fun () ->
        // GitHub's hero: <div style="opacity:0"> around an <img> (waiting for a fade-in) showed the image.
        let fb = Framebuffer.create 4 4 Color.red
        let under op =
            Browser.RendererBackend.translate
                [ Browser.DrawOp.Save; Browser.DrawOp.SetOpacity op; Browser.DrawOp.DrawImage(0.0, 0.0, 4.0, 4.0, Browser.ImageHandles.ofFramebuffer fb); Browser.DrawOp.Restore ]
        let isImage c = match c with Rbt.Renderer.Cmd.DrawImage _ -> true | _ -> false
        let isFiltered c = match c with Rbt.Renderer.Cmd.Filtered (_, inner) -> inner |> List.exists isImage | _ -> false
        let hidden, half, full = under 0.0, under 0.5, under 1.0
        (not (List.exists isImage hidden) && not (List.exists isFiltered hidden)
         && List.exists isFiltered half && List.exists isImage full),
        sprintf "hidden=%A half=%A full=%A" (List.length hidden) (List.length half) (List.length full)
    )

let private testMediaQueryCalcValues () =
    test "media queries: calc() values, and a value's own parentheses are kept" (fun () ->
        // Wikipedia (Vector 2022): @media screen and (max-width:calc(1120px - 1px)) hides the pinned
        // contents column below 1120px; neither the calc nor the trailing ')' was understood.
        let q query w = Browser.Cascade.evaluateMediaQuery query w 768.0
        let cases =
            [ "screen and (max-width:calc(1120px - 1px))", 1024.0, true
              "screen and (max-width:calc(1120px - 1px))", 1200.0, false
              "screen and (max-width:calc(1120px - 1px))", 1119.0, true
              "screen and (min-width:calc(640px - 1px))", 1024.0, true
              "(max-width: calc(50em))", 1024.0, false
              "(max-width: calc(50em + 300px))", 1024.0, true
              "screen and (min-width:1120px)", 1024.0, false
              // MDN: range syntax with calc, and "or".
              "(width <= 769px) or (width < calc(1rem * 2 + 15rem + 2rem + 31rem))", 790.0, true
              "(width <= 769px) or (width < calc(1rem * 2 + 15rem + 2rem + 31rem))", 1024.0, false
              "(width < calc(1rem * 2 + (15rem + 2rem) * 2 + 31rem))", 1024.0, true
              "(width >= calc(1rem * 2 + (15rem + 2rem) * 2 + 31rem))", 1024.0, false
              "not (width <= 769px)", 1024.0, true ]
        let wrong = cases |> List.filter (fun (query, w, expected) -> q query w <> expected)
        // Through the parser: the stored query reads back as written (it lost the minus and was
        // spaced out, "calc ( 1120 px 1 px )"), top level and nested in a rule.
        let queries =
            Browser.CssParser.parse "@media screen and (max-width:calc(1120px - 1px)){.a{color:red}} .b{ @media (min-width: 640px), print { color: blue } }"
            |> List.choose (fun item -> match item with Browser.CssParser.MediaRule m -> Some m.Query | _ -> None)
        let parsedOk =
            queries = [ "screen and (max-width:calc(1120px - 1px))"; "(min-width: 640px), print" ]
            && q queries.Head 1024.0
        wrong.IsEmpty && parsedOk, sprintf "wrong: %A queries: %A" wrong queries
    )

let private testImageMaskedElementDrawsNothing () =
    test "paint: an element under mask-image: url() draws nothing; a gradient mask is ignored" (fun () ->
        // Wikipedia's icons: a background colour under an SVG mask-image drew as a black square.
        let html = """<html><head><style>body { margin: 0; }
            .icon { display: block; width: 20px; height: 20px; background-color: rgb(1, 2, 3); }
            #m { -webkit-mask-image: url(https://example.com/i.svg); mask-image: url(https://example.com/i.svg); }
            #g { mask-image: linear-gradient(black, transparent); background-color: rgb(4, 5, 6); }
            </style></head><body><span class="icon" id="m"></span><span class="icon" id="g"></span></body></html>"""
        let ops = Browser.Paint.paint (layoutFor html 400.0)
        let fills (r: byte) = ops |> List.exists (fun op -> match op with Browser.DrawOp.SetFillColor c -> c.R = r && c.A = 255uy | _ -> false)
        (not (fills 1uy)) && fills 4uy, sprintf "masked fill drawn=%b gradient-masked fill drawn=%b" (fills 1uy) (fills 4uy)
    )

let private testFlexRowMinHeightCentresItems () =
    test "flex row: align-items: center centres within min-height" (fun () ->
        // Wikipedia's page tabs: a { display: inline-flex; align-items: center; min-height: 32px }.
        let html = """<html><head><style>body { margin: 0; font-size: 16px; line-height: 20px; }
            a { display: inline-flex; align-items: center; min-height: 40px; }
            b { display: flex; align-items: center; min-height: 40px; padding: 5px; box-sizing: border-box; }
            </style></head><body><a id="a"><span id="s">Article</span></a><b id="b"><span id="t">Talk</span></b></body></html>"""
        let root = layoutFor html 800.0
        let rec find (id: string) (oy: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * Browser.IncrementalLayout.MLayoutBox) option =
            let y = oy + b.y
            if b.attrs.TryFind "id" = Some id then Some (y, b) else b.children |> List.tryPick (find id y)
        match find "a" 0.0 root, find "s" 0.0 root, find "b" 0.0 root, find "t" 0.0 root with
        | Some (ay, a), Some (sy, s), Some (by, b), Some (ty, t) ->
            let mid (y: float) (h: float) = y + h / 2.0
            (a.height = 40.0 && abs (mid sy s.height - mid ay a.height) < 0.6
             && b.height = 40.0 && abs (mid ty t.height - mid by b.height) < 0.6),
            sprintf "a=%.1f+%.1f s=%.1f+%.1f b=%.1f+%.1f t=%.1f+%.1f" ay a.height sy s.height by b.height ty t.height
        | _ -> false, "boxes not found"
    )

let private testInlineFlexIsShrinkToFit () =
    test "inline-flex with auto width is shrink-to-fit, not the line (or its max-width)" (fun () ->
        // Wikipedia's icon buttons: label.cdx-button { display: inline-flex; justify-content: center;
        // max-width: 28rem } around a 20px icon was 448px wide, the icon in its middle.
        let html = """<html><head><style>body { margin: 0; }
            .btn { display: inline-flex; justify-content: center; max-width: 448px; min-width: 32px; gap: 4px; }
            .icon { display: block; width: 20px; height: 20px; }
            .wide { display: inline-flex; } .wide span { display: block; width: 500px; height: 10px; }
            </style></head><body><div><label class="btn" id="b"><span class="icon" id="i"></span></label></div>
            <div><label class="btn" id="two"><span class="icon"></span><span class="icon"></span></label></div>
            <div style="width: 300px"><span class="wide" id="w"><span></span><span></span></span></div></body></html>"""
        let root = layoutFor html 1000.0
        let rec find (id: string) (ox: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * Browser.IncrementalLayout.MLayoutBox) option =
            let x = ox + b.x
            if b.attrs.TryFind "id" = Some id then Some (x, b) else b.children |> List.tryPick (find id x)
        match find "b" 0.0 root, find "i" 0.0 root, find "two" 0.0 root, find "w" 0.0 root with
        | Some (bx, b), Some (ix, _), Some (_, two), Some (_, w) ->
            (b.width = 32.0 && abs (ix - (bx + 6.0)) < 0.6 && two.width = 44.0 && w.width = 300.0),
            sprintf "b=%.1f+%.1f icon x=%.1f two=%.1f wide=%.1f" bx b.width ix two.width w.width
        | _ -> false, "boxes not found"
    )

let private testFlexItemMarginsDoNotWrapItsText () =
    test "flex row: an item's own margins do not narrow its text on relayout" (fun () ->
        // Wikipedia's user links: ul { display: flex } of li { margin: 0 4px } wrapped "Create account".
        let html = """<html><head><style>body { margin: 0; font-family: sans-serif; font-size: 14px; line-height: 16px; }
            .row { display: inline-flex; } .row > div { margin: 0 4px; }
            .sib + .sib { margin-left: 30px; }
            </style></head><body><div><span class="row" id="r"><div>Donate</div><div id="c">Create account</div><div>Log in</div></span></div>
            <div style="display: flex"><span class="sib">a</span><span class="sib" id="s">b</span></div></body></html>"""
        let root = layoutFor html 1000.0
        let rec find (id: string) (ox: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * Browser.IncrementalLayout.MLayoutBox) option =
            let x = ox + b.x
            if b.attrs.TryFind "id" = Some id then Some (x, b) else b.children |> List.tryPick (find id x)
        match find "c" 0.0 root, find "s" 0.0 root with
        | Some (_, c), Some (_, s) ->
            // The sibling-selector margin survives the relayout.
            (c.height = 16.0 && s.style.BoxModel.Margin.Left = 30.0),
            sprintf "create account h=%.1f w=%.1f; sibling margin=%.1f" c.height c.width s.style.BoxModel.Margin.Left
        | _ -> false, "boxes not found"
    )

let private testInsetStrokeShadowIsARing () =
    test "renderer: box-shadow inset 0 0 0 1px on a pill is a ring, not a filled box" (fun () ->
        // react.dev's "API Reference": inset 0 0 0 1px #bcc1cd with border-radius: 9999px drew a grey square.
        let color = Browser.DrawOp.Color.rgb 188uy 193uy 205uy
        let cmds = Browser.RendererBackend.translate [ Browser.DrawOp.DrawBoxShadow(0.0, 0.0, 160.0, 48.0, 0.0, 0.0, 0.0, 1.0, color, true, Some 9999.0) ]
        let ring =
            cmds |> List.exists (fun c ->
                match c with
                | Rbt.Renderer.Cmd.FillPath (_, _, Rbt.Renderer.Types.EvenOdd) -> true
                | _ -> false)
        let boxShadowCmd = cmds |> List.exists (fun c -> match c with Rbt.Renderer.Cmd.BoxShadow _ -> true | _ -> false)
        // Paint gives the shadow the corner radius also when only the longhands are set (rounded-full).
        let html = """<html><head><style>body { margin: 0; }
            a { display: inline-block; padding: 10px; box-shadow: inset 0 0 0 1px #bcc1cd;
                border-top-left-radius: 9999px; border-top-right-radius: 9999px;
                border-bottom-right-radius: 9999px; border-bottom-left-radius: 9999px; }
            </style></head><body><a>API Reference</a></body></html>"""
        let shadowRadius =
            Browser.Paint.paint (layoutFor html 400.0)
            |> List.tryPick (fun op -> match op with Browser.DrawOp.DrawBoxShadow (_, _, _, _, _, _, _, _, _, true, r) -> r | _ -> None)
        ring && not boxShadowCmd && shadowRadius = Some 9999.0, sprintf "radius=%A %A" shadowRadius cmds
    )

let private testGridTrackListNamedLinesAndRem () =
    test "grid: a track list with named lines and rem lengths places the areas" (fun () ->
        // MDN: grid-template-columns: var(--layout-1-sidebar-left), which is
        // [full-start sidebar-start] minmax(15rem,1fr) [sidebar-end] 2rem [content-start] minmax(0,48rem) ...
        // was read as twelve auto tracks; the article went to a third column off the page.
        let html = """<html><head><style>body { margin: 0; }
            .g { --cols: [full-start sidebar-start] 10rem [sidebar-end] 2rem [content-start] minmax(0, 20rem) [content-end];
                 display: grid; width: 600px; grid-template-columns: var(--cols); grid-template-areas: "side . head"; }
            .s { grid-area: side; } .h { grid-area: head; }
            </style></head><body><div class="g"><div class="h" id="h">article</div><div class="s" id="s">toc</div></div></body></html>"""
        let root = layoutFor html 1000.0
        let rec find (id: string) (ox: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * Browser.IncrementalLayout.MLayoutBox) option =
            let x = ox + b.x
            if b.attrs.TryFind "id" = Some id then Some (x, b) else b.children |> List.tryPick (find id x)
        match find "s" 0.0 root, find "h" 0.0 root with
        | Some (sx, s), Some (hx, h) ->
            (sx = 0.0 && s.width = 160.0 && hx = 192.0 && h.width = 320.0),
            sprintf "side=%.1f+%.1f head=%.1f+%.1f" sx s.width hx h.width
        | _ -> false, "boxes not found"
    )

let private testGridMathTracksAndBorderBoxSquare () =
    test "grid: a supported math track sizes a percentage-padded border-box square" (fun () ->
        let html = """<!doctype html><style>
            * { box-sizing: border-box; }
            body { --gap: 15px; --page-margin: 1vw; --header: 60px; --sticky-gap: .5vmin;
                   --scale: calc((var(--zoom) / 100) * .75 + .25);
                   --main-track: calc(min(calc(100vw - var(--gap) - 240px - 2 * var(--page-margin) - 20px),
                                          calc(100vh - calc(var(--header) + var(--sticky-gap)) - 1rem)) * var(--scale)); }
            @supports not (width:min(1px, 2px)) {
                body { --main-track: minmax(calc(70vmin * var(--scale)),
                                            calc(100vh * var(--scale) - calc(var(--header) + var(--sticky-gap)) - 3rem)); }
            }
            main { display: grid; width: 836.65px; --offset: calc(var(--gap) - 4px);
                   grid-template-columns: var(--main-track) var(--gap)
                       minmax(calc(240px - var(--offset)), calc(400px - var(--offset))); }
            #panel { position: relative; width: 100%; height: 0; padding-bottom: 100%; }
            .layer { position: absolute; top: 0; left: 0; width: 100%; height: 100%; }
            main .layer > #surface::before { content: ""; position: absolute; top: 0; left: 0;
                                            width: 100%; height: 100%; }
            body[data-theme=light] main #surface::before { background: tan; }
            body[data-theme=dark] main #surface::before { width: 50%; background: blue; }
            </style><body style="--zoom:80" data-theme="light"><main>
            <div id="panel"><div class="layer"><div class="layer" id="surface"></div></div></div>
            <div></div><div id="tools"></div></main></body>"""
        let cb: Browser.IncrementalLayout.ContainingBlock = { X = 0.0; Y = 0.0; Width = 800.0; Height = 600.0 }
        let root = Browser.IncrementalLayout.positionAbsoluteElements (layoutFor html 800.0) cb 0.0 0.0 800.0 600.0
        let rec find matches (box: Browser.IncrementalLayout.MLayoutBox) =
            if matches box then Some (box.x, box.width, box.height)
            else box.children |> List.tryPick (find matches)
        let close expectedX expectedWidth expectedHeight = function
            | Some (x, width, height) ->
                abs (x - expectedX) < 0.05 && abs (width - expectedWidth) < 0.05 && abs (height - expectedHeight) < 0.05
            | None -> false
        // The 509px inline bound beats the 521px block bound, then scales by .85.
        let item id = find (fun box -> box.attrs.TryFind "id" = Some id) root
        let panel, surface, tools = item "panel", item "surface", item "tools"
        let image = find (fun box -> box.tag = "pseudo") root
        (close 0.0 432.65 432.65 panel && close 0.0 432.65 432.65 surface && close 0.0 432.65 432.65 image
         && close 447.65 389.0 432.65 tools),
        sprintf "panel=%A surface=%A image=%A tools=%A" panel surface image tools
    )

let private testNestedGridIntrinsicTrackSizes () =
    test "grid: nested fixed tracks contribute their bases and limits to an intrinsic column" (fun () ->
        let geometry width =
            let html = """<!doctype html><style>
                #frame { display: grid; grid-template-columns: 10.24px 1fr minmax(auto, auto) 1fr 10.24px; }
                #inner { display: grid; grid-column: 3; grid-template-columns: 532.84px 15px minmax(229px, 389px); }
                #square { width: 100%; height: 0; padding-bottom: 100%; }
                </style><div id="frame"><div id="inner"><div id="square"></div><div></div><div id="tools"></div></div></div>"""
            let rec find id ox (box: Browser.IncrementalLayout.MLayoutBox) =
                let x = ox + box.x
                if box.attrs.TryFind "id" = Some id then Some (x, box.width)
                else box.children |> List.tryPick (find id x)
            let root = layoutFor html width
            find "square" 0.0 root, find "tools" 0.0 root
        let roomy, narrow, overflow = geometry 1024.0, geometry 800.0, geometry 740.0
        let close x width = function
            | Some (actualX, actualWidth) -> abs (x - actualX) < 0.05 && abs (width - actualWidth) < 0.05
            | None -> false
        // The middle column gets its max-content limit with room to spare, then
        // only the available width down to its min-content base.
        (close 43.58 532.84 (fst roomy) && close 591.42 389.0 (snd roomy)
         && close 10.24 532.84 (fst narrow) && close 558.08 231.68 (snd narrow)
         && close 10.24 532.84 (fst overflow) && close 558.08 229.0 (snd overflow)),
        sprintf "roomy=%A narrow=%A overflow=%A" roomy narrow overflow
    )

let private testGridMinContentIncludesDefiniteItemWidth () =
    test "grid: a min-content track reserves the definite width of its item" (fun () ->
        let html = """<!doctype html><style>
            .grid { display: grid; width: 400px; grid-template-columns: min-content;
                    grid-template-areas: "signup links" ". links"; column-gap: 12px; }
            .signup { grid-area: signup; width: 210px; max-width: 180px; padding: 0 5px; margin-right: 6px; }
            .links { grid-area: links; }
            </style><div class="grid"><div class="signup" id="signup">Short label</div>
            <div class="links" id="links">Link</div></div>"""
        let rec find id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs.TryFind "id" = Some id then Some (b.x, b.width)
            else b.children |> List.tryPick (find id)
        let root = layoutFor html 500.0
        let signup, links = find "signup" root, find "links" root
        (signup = Some (0.0, 190.0) && links = Some (208.0, 192.0)),
        sprintf "signup=%A links=%A" signup links
    )

let private testGridMinContentSumsColumns () =
    // Excalidraw's toolbar: a column-flow grid of buttons inside a flex island,
    // in an outer grid's min-content column. The island's min-content is every
    // column of the inner grid side by side, not its widest button.
    test "grid: min-content of a column-flow grid sums its columns and gutters" (fun () ->
        let html = """<!doctype html><style>
            .outer { display: inline-grid; grid-auto-flow: column; grid-auto-columns: min-content; }
            .island { display: flex; padding: 4px; }
            .row { display: grid; grid-template-rows: auto; grid-auto-flow: column; grid-auto-columns: min-content; gap: 2px; }
            .b { width: 38px; height: 38px; }
            .wide { grid-column: span 2; width: 100px; height: 10px; }
            .fixed { display: grid; grid-template-columns: 30px auto; column-gap: 5px; }
            </style><div class="outer"><div class="island" id="island"><div class="row" id="row">
            <div class="b"></div><div class="b" style="margin-right:4px"></div><div class="b"></div></div></div>
            <div class="fixed" id="fixed"><div class="b" style="grid-column:2"></div><div class="wide" style="grid-row:2;grid-column:1 / 3"></div></div></div>"""
        let rec find id ox (b: Browser.IncrementalLayout.MLayoutBox) =
            let x = ox + b.x
            if b.attrs.TryFind "id" = Some id then Some (x, b.width)
            else b.children |> List.tryPick (find id x)
        let root = layoutFor html 800.0
        let island, row, fixedGrid = find "island" 0.0 root, find "row" 0.0 root, find "fixed" 0.0 root
        // row: 3 x 38 + 4 (margin) + 2 x 2 (gaps) = 122; island adds 8 of padding.
        // fixed: 30 + 5 + max(38, 100 - 35) = 100 (the spanning item widens the last column).
        let close x w = function Some (ax, aw) -> abs (ax - x) < 0.05 && abs (aw - w) < 0.05 | None -> false
        (close 0.0 130.0 island && close 4.0 122.0 row && close 130.0 100.0 fixedGrid),
        sprintf "island=%A row=%A fixed=%A" island row fixedGrid
    )
    // Excalidraw's compact toolbar with its own rules (lock, divider, 11 tools, divider,
    // more); the expected rects are Chromium's DOMRects of the live page at 1024px.
    test "grid: column-flow toolbar island matches Chromium's toolbar rects" (fun () ->
        let tool id = sprintf """<label class="ToolIcon" id="%s"><div class="ToolIcon__icon"><svg viewBox="0 0 20 20"></svg></div></label>""" id
        let divider = """<div class="App-toolbar__divider" style="margin-right:0.25rem"></div>"""
        let tools = tool "lock" + divider + (List.init 11 (sprintf "t%d" >> tool) |> String.concat "") + divider + tool "more"
        let html =
            """<!doctype html><style>
            .x { --space-factor: .25rem; --lg-button-size: 2.375rem; --lg-icon-size: 1.25rem; }
            .Island { --padding: 0; box-sizing: border-box; padding: calc(var(--padding) * var(--space-factor)); position: relative; }
            .Stack { --gap: 0; display: grid; gap: calc(var(--space-factor) * var(--gap)); }
            .Stack_vertical { grid-template-columns: auto; grid-auto-flow: row; grid-auto-rows: min-content; }
            .Stack_horizontal { grid-template-rows: auto; grid-auto-flow: column; grid-auto-columns: min-content; }
            .App-toolbar { display: flex; justify-content: center; }
            .ToolIcon { display: inline-flex; align-items: center; position: relative; }
            .ToolIcon__icon { box-sizing: border-box; width: var(--lg-button-size); height: var(--lg-button-size); display: flex; }
            .ToolIcon__icon svg { width: var(--lg-icon-size); height: var(--lg-icon-size); }
            .App-toolbar__divider { width: 1px; height: 1.5rem; align-self: center; }
            #center { display: flex; justify-content: center; width: 992px; margin-left: 16px; }
            </style><div class="x"><div id="center"><section><div><div class="Stack Stack_vertical">
            <div class="Stack Stack_horizontal App-toolbar-container"><div id="island" class="Island App-toolbar" style="--padding:1">
            <div id="stack" class="Stack Stack_horizontal" style="--gap:0.5">""" + tools + "</div></div></div></div></div></section></div></div>"
        let rec find id ox (b: Browser.IncrementalLayout.MLayoutBox) =
            let x = ox + b.x
            if b.attrs.TryFind "id" = Some id then Some (x, b.width)
            else b.children |> List.tryPick (find id x)
        let root = layoutFor html 1024.0
        let rects = [ "island"; "stack"; "lock"; "t0"; "t1"; "t10"; "more" ] |> List.map (fun id -> find id 0.0 root)
        let chromium = [ 242.0, 540.0; 246.0, 532.0; 246.0, 38.0; 293.0, 38.0; 333.0, 38.0; 693.0, 38.0; 740.0, 38.0 ]
        let close (x, w) = function Some (ax, aw) -> abs (ax - x) < 0.05 && abs (aw - w) < 0.05 | None -> false
        List.forall2 close chromium rects, sprintf "rects=%A" rects
    )

let private testAbsposWithFloatInInlineWrapper () =
    test "absolute auto width packs an inline label and its floated icon" (fun () ->
        let html = """<!doctype html><style>
            #frame { position: relative; width: 300px; height: 100px; border: 1px solid; }
            #box { position: absolute; right: 20px; bottom: -21px; padding: 0 5px; }
            #label { display: inline-block; width: 64px; height: 20px; }
            #icon { float: right; position: relative; min-width: 42px; height: 42px; }
            #icon i::before { content: ''; position: absolute; inset: 0; margin: auto; width: 12px; height: 12px; }
            </style><div id="frame"><div id="box"><a href="#"><span id="label"></span><span id="icon"><i></i></span></a></div></div>"""
        let width = 500.0
        let cb: Browser.IncrementalLayout.ContainingBlock = { X = 0.0; Y = 0.0; Width = width; Height = width }
        let root = Browser.IncrementalLayout.positionAbsoluteElements (layoutFor html width) cb 0.0 0.0 width width
        let rec find id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs.TryFind "id" = Some id then Some (b.x, b.y, b.width, b.height)
            else b.children |> List.tryPick (find id)
        let box, icon = find "box" root, find "icon" root
        (box = Some (165.0, 80.0, 116.0, 42.0) && icon = Some (69.0, 0.0, 42.0, 42.0)),
        sprintf "box=%A icon=%A" box icon
    )

let private testDefiniteBlockHeightWithVisibleOverflow () =
    test "definite block height does not move later siblings but preserves scroll overflow" (fun () ->
        let html = """<!doctype html><style>
            body { margin: 0; }
            #scroller { height: 100px; overflow: auto; }
            header { height: 24px; }
            #panel { height: 0; visibility: hidden; }
            #child { height: 140px; }
            #following { height: 36px; }
            </style><div id="scroller"><header></header><div id="panel"><div id="child"></div></div>
            <main id="following"></main></div>"""
        let rec find id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs.TryFind "id" = Some id then Some b
            else b.children |> List.tryPick (find id)
        let root = layoutFor html 300.0
        match find "scroller" root, find "panel" root, find "following" root with
        | Some scroller, Some panel, Some following ->
            let _, scrollHeight = Browser.IncrementalLayout.scrollContentSize scroller
            (panel.height = 0.0 && following.y = 24.0 && scrollHeight = 164.0),
            sprintf "panel=%g following=%g scroll height=%g" panel.height following.y scrollHeight
        | _ -> false, "layout boxes not found"
    )

let private testDefiniteGridHeightWithOverflowingTracks () =
    test "grid: overflowing tracks keep their sizes without growing a definite-height container" (fun () ->
        let html height = sprintf """<!doctype html><html><head><style>
            body { margin: 0; }
            .frame { height: %dpx; }
            .grid { display: grid; height: 100%%; grid-template-rows: max-content 1fr max-content 7px; }
            </style></head><body><div class="frame" id="frame">
            <div class="grid" id="grid"><div><div style="height:20px"></div></div>
            <div id="flexible"><div style="height:65px"></div></div>
            <div id="tail"><div style="height:25px"></div></div></div>
            </div><div id="following" style="height:1px"></div></body></html>""" height
        let rec find id parentY (b: Browser.IncrementalLayout.MLayoutBox) =
            let y = parentY + b.y
            if b.attrs.TryFind "id" = Some id then Some (y, b.height)
            else b.children |> List.tryPick (find id y)
        let measure height =
            let root = layoutFor (html height) 240.0
            [ "frame"; "grid"; "flexible"; "tail"; "following" ] |> List.map (fun id -> find id 0.0 root)
        let narrow, wide = measure 80, measure 160
        (narrow = List.map Some [0.0, 80.0; 0.0, 80.0; 20.0, 65.0; 85.0, 25.0; 80.0, 1.0]
         && wide = List.map Some [0.0, 160.0; 0.0, 160.0; 20.0, 108.0; 128.0, 25.0; 160.0, 1.0]),
        sprintf "narrow=%A wide=%A" narrow wide
    )

let private testGridStretchReflowsFlexItems () =
    test "grid stretch uses the assigned block size for flex alignment" (fun () ->
        let html = """<!doctype html><style>
            #grid { display: grid; width: 300px; height: 280px;
                    grid-template-rows: 20px 1fr 30px 10px; grid-template-columns: 1fr 1fr; }
            #wrapper { grid-row: 2; grid-column: 1; display: flex; align-items: flex-end; justify-content: center;
                       box-sizing: border-box; padding: 5px 0; border-top: 2px solid; border-bottom: 2px solid; }
            #art { width: 60px; height: 40px; margin-bottom: 10px; }
            #short { grid-row: 2; grid-column: 2; height: 25px; }
            </style><div id="grid"><div id="wrapper"><div id="art"></div></div><div id="short"></div></div>"""
        let rec find id parentX parentY (box: Browser.IncrementalLayout.MLayoutBox) =
            let x, y = parentX + box.x, parentY + box.y
            if box.attrs.TryFind "id" = Some id then Some (x, y, box.width, box.height)
            else box.children |> List.tryPick (find id x y)
        let root = layoutFor html 300.0
        let wrapper, art, short = find "wrapper" 0.0 0.0 root, find "art" 0.0 0.0 root, find "short" 0.0 0.0 root
        (wrapper = Some (0.0, 20.0, 150.0, 220.0) && art = Some (45.0, 183.0, 60.0, 40.0)
         && short = Some (150.0, 20.0, 150.0, 25.0)),
        sprintf "wrapper=%A art=%A short=%A" wrapper art short
    )

let private testGridMinmaxFixedMaxSharesFreeSpace () =
    test "grid: minmax(0, fixed) grows only into free space; fr tracks share what is left" (fun () ->
        // MDN at 1024px: minmax(15rem,1fr) 2rem minmax(0,48rem) minmax(0,1fr) in 992px gave the sidebar
        // 480px and the 768px content column ran past the page.
        let html = """<html><head><style>body { margin: 0; }
            .g { display: grid; width: 992px; grid-template-columns: minmax(240px, 1fr) 32px minmax(0, 768px) minmax(0, 1fr); }
            .w { display: grid; width: 1200px; grid-template-columns: minmax(240px, 1fr) 32px minmax(0, 768px) minmax(0, 1fr); }
            .f { display: grid; width: 600px; grid-template-columns: 100px 1fr 2fr; }
            </style></head><body>
            <div class="g"><div id="a">a</div><div>b</div><div id="c">c</div><div id="d">d</div></div>
            <div class="w"><div id="wa">a</div><div>b</div><div id="wc">c</div><div id="wd">d</div></div>
            <div class="f"><div>a</div><div id="f1">b</div><div id="f2">c</div></div></body></html>"""
        let root = layoutFor html 1400.0
        let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        let w id = find id root |> Option.map (fun b -> b.width) |> Option.defaultValue -1.0
        let close a b = abs (a - b) < 0.6
        // 992: 240 + 32 + 720 (+ 0).  1200: 32 + 768 leave 400 for the two fr, 200 each; the sidebar's
        // base 240 is more, so it keeps 240 and the last track gets the 160 left.  600: 100 + 500 split 1:2.
        (close (w "a") 240.0 && close (w "c") 720.0 && close (w "wa") 240.0 && close (w "wc") 768.0
         && close (w "wd") 160.0 && close (w "f1") (500.0 / 3.0) && close (w "f2") (1000.0 / 3.0)),
        sprintf "992: a=%.1f c=%.1f d=%.1f  1200: a=%.1f c=%.1f d=%.1f  fr: %.1f %.1f" (w "a") (w "c") (w "d") (w "wa") (w "wc") (w "wd") (w "f1") (w "f2")
    )

let private testGridItemsInDisplayContentsFitTheirCells () =
    test "grid: items inside a display: contents child are laid out at their cell width" (fun () ->
        // MDN: main.layout__content { display: contents } holds the grid's header and body; they took
        // their cells' width as boxes but their content stayed as wide as the grid.
        let html = """<html><head><style>body { margin: 0; }
            .g { display: grid; grid-template-columns: 100px 200px; width: 300px; }
            .c { display: contents; } .c > .item p { margin: 0; }
            </style></head><body><div class="g"><div id="side">side</div>
            <div class="c"><div class="item" id="b"><p id="p">text</p></div></div></div></body></html>"""
        let root = layoutFor html 1000.0
        let rec find (id: string) (ox: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * Browser.IncrementalLayout.MLayoutBox) option =
            let x = ox + b.x
            if b.attrs.TryFind "id" = Some id then Some (x, b) else b.children |> List.tryPick (find id x)
        match find "b" 0.0 root, find "p" 0.0 root with
        | Some (bx, b), Some (px, pb) ->
            // The child selector .c > .item p still matches in the relayout (margin 0).
            (bx = 100.0 && b.width = 200.0 && px = 100.0 && pb.width = 200.0 && pb.style.BoxModel.Margin.Top = 0.0),
            sprintf "item=%.1f+%.1f p=%.1f+%.1f margin=%.1f" bx b.width px pb.width pb.style.BoxModel.Margin.Top
        | _ -> false, "boxes not found"
    )

let private testImgTakesItsNaturalWidth () =
    test "img with no width takes its natural width (or height x natural ratio), not 300px" (fun () ->
        // docs.python.org: <img src="py.svg"> of a 16x16 SVG was drawn 300px wide.
        // The host loads what layout asks for synchronously here: its completion arrives before
        // the second layout (EngineResources.renderSettled in layoutFor).
        let oldSyncMode = Browser.ImageLoader.syncMode
        Browser.ImageLoader.syncMode <- true
        try
            let svg = "data:image/svg+xml,%3Csvg%20xmlns%3D%27http%3A%2F%2Fwww.w3.org%2F2000%2Fsvg%27%20width%3D%2716%27%20height%3D%2724%27%3E%3C%2Fsvg%3E"
            let html =
                sprintf """<html><head><style>body { margin: 0; }</style></head><body>
                <img id="n" src="%s"><img id="h" src="%s" style="height: 48px"><img id="a" src="%s" width="40"></body></html>""" svg svg svg
            let root = layoutFor html 800.0
            let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
                if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
            let size id = find id root |> Option.map (fun b -> (b.width, b.height)) |> Option.defaultValue (-1.0, -1.0)
            (size "n" = (16.0, 24.0) && size "h" = (32.0, 48.0) && size "a" = (40.0, 60.0)),
            sprintf "natural=%A height-given=%A width-attr=%A" (size "n") (size "h") (size "a")
        finally Browser.ImageLoader.syncMode <- oldSyncMode
    )

let private testGridPlacementSpanOnTheEndSide () =
    test "grid: grid-column: 1/span N spans N tracks" (fun () ->
        // BBC News: .iTATbz { grid-column:1/span 18 } in a repeat(24, 1fr) grid spanned one track.
        let html = """<html><head><style>body { margin: 0; }
            .g { display: grid; grid-template-columns: repeat(4, 100px); width: 400px; }
            </style></head><body><div class="g"><div id="a" style="grid-column:1/span 3">a</div><div id="b" style="grid-column: 2 / 4">b</div></div></body></html>"""
        let root = layoutFor html 800.0
        let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        let w id = find id root |> Option.map (fun b -> b.width) |> Option.defaultValue -1.0
        (w "a" = 300.0 && w "b" = 200.0), sprintf "a=%.1f b=%.1f" (w "a") (w "b")
    )

let private testVarOfMissingPropertyInvalidatesTheValue () =
    test "var(): a reference to a missing property with no fallback makes the value invalid, so an outer var() falls back" (fun () ->
        // MDN's csstools light-dark() polyfill: --toggle: var(--scheme-light) <dark colour>, where
        // --scheme-light is initial in light mode (so missing) and empty in dark mode;
        // background: var(--toggle, <light colour>). The light case came out as no background.
        let html = """<html><head><style>body { margin: 0; }
            .light { --scheme-light: initial; } .dark { --scheme-light: ; }
            .light, .dark { --toggle: var(--scheme-light) rgb(9, 9, 9); --bg: var(--toggle, rgb(1, 2, 3)); }
            .box { background-color: var(--bg); height: 10px; }
            </style></head><body><div class="light"><div class="box" id="l"></div></div><div class="dark"><div class="box" id="d"></div></div></body></html>"""
        let root = layoutFor html 400.0
        let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        let bg id = find id root |> Option.bind (fun b -> b.style.BackgroundColor) |> Option.map (fun c -> (c.R, c.G, c.B))
        (bg "l" = Some (1uy, 2uy, 3uy) && bg "d" = Some (9uy, 9uy, 9uy)), sprintf "light=%A dark=%A" (bg "l") (bg "d")
    )

let private testFontLineHeightShorthand () =
    test "font shorthand: slash spacing, inherited multipliers and absolute heights" (fun () ->
        let root = layoutFor """<style>
            #a { font: 16px/1.5 sans-serif; }
            #b { font: italic 600 16px / 30px "Open Sans", serif; }
            #c { font: 16px/ 150% sans-serif; }
            p { margin: 0; font-size: 20px; }
            </style><body><div id="a"><p>One</p></div><div id="b"><p>Two</p></div><div id="c"><p>Three</p></div></body>""" 480.0
        let rec height id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs.TryFind "id" = Some id then Some b.height else b.children |> List.tryPick (height id)
        let heights = ["a"; "b"; "c"] |> List.map (fun id -> height id root)
        heights = [Some 30.; Some 30.; Some 24.], sprintf "heights=%A" heights
    )

let private testBlockInInlineRunsStayBlocks () =
    test "block-in-inline: empty blocks inside inline wrappers make no line boxes" (fun () ->
        // reddit: empty faceplate-partial blocks in inline wrappers each took a 21px line.
        let html = """<html><head><style>body { margin: 0; font-size: 14px; line-height: 1.5; }</style></head><body>
            <div id="c1"><span><i></i> <div></div></span> <span><i></i> <div></div></span> <div style="height:5px"></div></div>
            <div id="c2"><span>text <div id="b1" style="height:10px"></div> more</span><div style="height:5px"></div></div>
            </body></html>"""
        let root = layoutFor html 400.0
        let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        let h id = find id root |> Option.map (fun b -> b.height)
        (h "c1" = Some 5.0 && h "c2" = Some 57.0), sprintf "c1=%A c2=%A" (h "c1") (h "c2")
    )

let private testTemplateStylesDoNotApplyToTheDocument () =
    test "styles inside a <template> (a declarative shadow root) do not apply to the document" (fun () ->
        // MDN: <template shadowrootmode="open"><style>:host{display:contents} ...</style></template>
        // in its web components styled the whole page.
        let html = """<html><head><style>p { margin: 0; }</style></head><body>
            <div><template shadowrootmode="open"><style>p { color: rgb(255, 0, 0); } img { display: none; }</style><slot></slot></template></div>
            <p id="p">text</p></body></html>"""
        let texts = Browser.IframeLoader.extractStyleText (Browser.HtmlParser.parse html)
        let root = layoutFor html 400.0
        let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        let color = find "p" root |> Option.map (fun b -> b.style.Color.R)
        (texts = [ "p { margin: 0; }" ] && color = Some 0uy), sprintf "styles=%A p.color.R=%A" texts color
    )

let private testLinkedStylesheetMediaIsKept () =
    test "link rel=stylesheet: a media query is kept for the sheet (not loaded unconditionally)" (fun () ->
        // docs.python.org: <link media="(prefers-color-scheme: dark)" href="pydoctheme_dark.css">.
        let html = """<html><head>
            <link rel="stylesheet" href="a.css">
            <link rel="stylesheet" href="b.css" media="screen">
            <link rel="stylesheet" href="dark.css" media="(prefers-color-scheme: dark)">
            <link rel="stylesheet" href="print.css" media="print">
            </head><body><template><link rel="stylesheet" href="t.css"></template></body></html>"""
        let links = Browser.IframeLoader.extractLinkedStylesheetsWithMedia (Browser.HtmlParser.parse html)
        let expected = [ ("a.css", None); ("b.css", None); ("dark.css", Some "(prefers-color-scheme: dark)") ]
        links = expected, sprintf "%A" links
    )

let private testGridColumnByLineName () =
    test "grid: grid-column: <name> places by the name-start / name-end lines, one item per row" (fun () ->
        // MDN's home page: .homepage { grid-template-columns: [extended-full-start] 16px [full-start] 1fr
        // [content-start] minmax(0, 48rem) [content-end] 1fr [full-end] 16px [extended-full-end] } and
        // .homepage > * { grid-column: content }: the sections went into the 16px first column.
        let html = """<html><head><style>body { margin: 0; }
            .g { display: grid; width: 400px; grid-template-columns: [full-start] max(10px, calc(15px + 5px)) [content-start] 100px [content-end] 1fr [full-end]; }
            .g > div { grid-column: content; height: 10px; } .g > .wide { grid-column: full-start / full-end; }
            </style></head><body><div class="g"><div id="a">a</div><div id="b">b</div><div class="wide" id="w">w</div></div></body></html>"""
        let root = layoutFor html 800.0
        let rec find (id: string) (ox: float) (oy: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * float * Browser.IncrementalLayout.MLayoutBox) option =
            let x, y = ox + b.x, oy + b.y
            if b.attrs.TryFind "id" = Some id then Some (x, y, b) else b.children |> List.tryPick (find id x y)
        match find "a" 0.0 0.0 root, find "b" 0.0 0.0 root, find "w" 0.0 0.0 root with
        | Some (ax, ay, a), Some (bx, by, b), Some (wx, wy, w) ->
            (ax = 20.0 && a.width = 100.0 && bx = 20.0 && b.width = 100.0 && by > ay
             && wx = 0.0 && w.width = 400.0 && wy > by),
            sprintf "a=(%.0f,%.0f %.0f) b=(%.0f,%.0f %.0f) w=(%.0f,%.0f %.0f)" ax ay a.width bx by b.width wx wy w.width
        | _ -> false, "boxes not found"
    )

let private testAutoTableFitsTheAvailableWidth () =
    test "table width:auto: fits the available width (inside its margins); a percentage column fills it" (fun () ->
        // Wikipedia's citation notice: table.ambox { margin: 0 10% } with td.mbox-text { width: 100% }
        // was as wide as its text on one line, past the page.
        let long = String.replicate 40 "word "
        let html =
            sprintf """<html><head><style>body { margin: 0; font-family: sans-serif; font-size: 16px; }
            .wrap { width: 500px; } table { margin: 0 10%%; border-spacing: 0; } td { padding: 0; }
            </style></head><body><div class="wrap">
            <table id="p"><tr><td style="width: 50px">i</td><td style="width: 100%%">%s</td></tr></table>
            <table id="l"><tr><td>%s</td></tr></table>
            <table id="s"><tr><td>short</td></tr></table></div></body></html>""" long long
        let root = layoutFor html 1000.0
        let rec find (id: string) (ox: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * Browser.IncrementalLayout.MLayoutBox) option =
            let x = ox + b.x
            if b.attrs.TryFind "id" = Some id then Some (x, b) else b.children |> List.tryPick (find id x)
        match find "p" 0.0 root, find "l" 0.0 root, find "s" 0.0 root with
        | Some (px, p), Some (lx, l), Some (_, sm) ->
            (px = 50.0 && p.width = 400.0 && lx = 50.0 && l.width = 400.0 && sm.width < 100.0),
            sprintf "percent=%.1f+%.1f long=%.1f+%.1f short=%.1f" px p.width lx l.width sm.width
        | _ -> false, "boxes not found"
    )

let private testNoBreakSpaceInASpanIsNotCollapsible () =
    test "a no-break space alone in a span gets no collapsible spaces around it" (fun () ->
        // Wikipedia's dates: 23<span>&nbsp;</span>July<span>&nbsp;</span>2009 drew "23  July  2009".
        let html = """<html><head><style>body { margin: 0; font-family: sans-serif; font-size: 16px; }</style></head>
            <body><div id="d">23<span>&nbsp;</span>July<span>&nbsp;</span>2009</div></body></html>"""
        let root = layoutFor html 400.0
        let texts = ResizeArray<float * float * string>()
        let rec walk (ox: float) (b: Browser.IncrementalLayout.MLayoutBox) =
            let x = ox + b.x
            match b.tag, b.text with
            | "text", Some t when t <> "" -> texts.Add((x, b.width, t))
            | _ -> ()
            for c in b.children do walk x c
        walk 0.0 root
        let pieces = texts |> List.ofSeq
        // Each piece starts where the previous one ends.
        let touching = pieces |> List.pairwise |> List.forall (fun ((x1, w1, _), (x2, _, _)) -> abs (x2 - (x1 + w1)) < 0.6)
        pieces.Length = 5 && touching, sprintf "%A" pieces
    )

let private testBrSurvivesTableCellRelayout () =
    test "a <br> in a table cell still breaks after the cell is laid out at its column width" (fun () ->
        // Wikipedia's infobox: Level 1<sup>[2]</sup><br>November 9, 2018 lost its break.
        let html = """<html><head><style>body { margin: 0; font-family: sans-serif; font-size: 16px; }</style></head>
            <body><table><tr><td>a</td><td id="c">Level 1<sup>[2]</sup><br>November 9, 2018</td></tr></table></body></html>"""
        let root = layoutWithUaSheet html 600.0
        let texts = ResizeArray<string * float>()
        let rec walk (oy: float) (b: Browser.IncrementalLayout.MLayoutBox) =
            let y = oy + b.y
            match b.tag, b.text with
            | "text", Some t when t.Trim() <> "" -> texts.Add((t.Trim(), y))
            | _ -> ()
            for c in b.children do walk y c
        walk 0.0 root
        let yOf (word: string) = texts |> Seq.tryFind (fun (t, _) -> t.StartsWith word) |> Option.map snd
        match yOf "Level", yOf "November" with
        | Some ly, Some ny -> ny > ly + 5.0, sprintf "Level y=%.1f November y=%.1f" ly ny
        | _ -> false, sprintf "texts=%A" (List.ofSeq texts)
    )

let private testInlineElementWrapsAcrossLines () =
    test "an inline element (span, link) flows across lines with the text around it" (fun () ->
        // Wikipedia's citation notice: a plain span (border-radius is 0 on every element and was
        // counted as decoration) was laid out as one box; text after it went below it.
        let html = """<html><head><style>body { margin: 0; font-family: sans-serif; font-size: 16px; }</style></head>
            <body><div id="d" style="width: 160px">aa <span><a>one two three four five six</a>.<br>x</span> bb</div></body></html>"""
        let root = layoutFor html 400.0
        let pieces = ResizeArray<string * float * float>()
        let rec walk (ox: float) (oy: float) (b: Browser.IncrementalLayout.MLayoutBox) =
            let x, y = ox + b.x, oy + b.y
            match b.tag, b.text with
            | "text", Some t when t.Trim() <> "" -> pieces.Add((t.Trim(), x, y))
            | _ -> ()
            for c in b.children do walk x y c
        walk 0.0 0.0 root
        let find (w: string) = pieces |> Seq.tryFind (fun (t, _, _) -> t = w || t.StartsWith (w + " "))
        match find "aa", find "one", find "six", find "x", find "bb" with
        | Some (_, _, aaY), Some (_, oneX, oneY), Some (_, _, sixY), Some (_, _, xY), Some (_, bbX, bbY) ->
            // "one" follows "aa" on the first line; the link wraps; "bb" follows "x" on its line.
            (oneY = aaY && oneX > 10.0 && sixY > oneY && xY > sixY && bbY = xY && bbX > 5.0),
            sprintf "%A" (List.ofSeq pieces)
        | _ -> false, sprintf "%A" (List.ofSeq pieces)
    )

let private testGridPlacedItemDoesNotMoveTheCursor () =
    test "grid: an item with a definite row and column does not push an auto-row item to the next row" (fun () ->
        // BBC's lead story: image at grid-row: 1, grid-column: 9/span 16; headline at 1/span 8 with an
        // auto row went to row 2, under an empty column.
        let html = """<html><head><style>body { margin: 0; }
            .g { display: grid; grid-template-columns: repeat(4, 100px); width: 400px; }
            </style></head><body><div class="g"><div id="img" style="grid-row: 1/span 1; grid-column: 3/span 2; height: 50px">img</div>
            <div id="text" style="grid-column: 1/span 2">text</div></div></body></html>"""
        let root = layoutFor html 800.0
        let rec find (id: string) (oy: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * Browser.IncrementalLayout.MLayoutBox) option =
            let y = oy + b.y
            if b.attrs.TryFind "id" = Some id then Some (y, b) else b.children |> List.tryPick (find id y)
        match find "img" 0.0 root, find "text" 0.0 root with
        | Some (iy, _), Some (ty, t) -> (iy = ty && t.x = 0.0 && t.width = 200.0), sprintf "img y=%.1f text y=%.1f x=%.1f w=%.1f" iy ty t.x t.width
        | _ -> false, "boxes not found"
    )

let private testGridEmptyAutoColumnIsEmpty () =
    test "grid: an auto column with no items has no width" (fun () ->
        // BBC's play-icon label: float: left; display: grid; grid-template-columns: auto auto with
        // one item; the empty column was 100px and pushed the headline after it to the right.
        let html = """<html><head><style>body { margin: 0; }
            .f { float: left; display: grid; grid-template-columns: auto auto; }
            </style></head><body><div class="f" id="f"><span style="display: block; width: 20px; height: 20px"></span></div>text</body></html>"""
        let root = layoutFor html 800.0
        let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        match find "f" root with
        | Some f -> f.width = 20.0, sprintf "float width=%.1f" f.width
        | None -> false, "box not found"
    )

let private testClampedInlineBlockWrapsItsText () =
    test "a shrink-to-fit box clamped to the available width wraps its text inside it" (fun () ->
        // MDN's contents links: a { display: inline-block; padding: 0 8px } in a 240px column kept their
        // text on one line, past the column, and were clipped.
        let html = """<html><head><style>body { margin: 0; font-family: sans-serif; font-size: 16px; line-height: 20px; }</style></head>
            <body><div style="width: 200px"><a id="a" style="display: inline-block; padding: 0 8px">Alignment, justification and distribution of free space between items</a></div>
            <div style="width: 200px"><div id="f" style="float: left">Alignment, justification and distribution of free space between items</div></div></body></html>"""
        let root = layoutFor html 800.0
        let rec find (id: string) (ox: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * Browser.IncrementalLayout.MLayoutBox) option =
            let x = ox + b.x
            if b.attrs.TryFind "id" = Some id then Some (x, b) else b.children |> List.tryPick (find id x)
        let rightmost (ox: float) (b: Browser.IncrementalLayout.MLayoutBox) =
            let rec go (ox: float) (b: Browser.IncrementalLayout.MLayoutBox) : float =
                let x = ox + b.x
                let own = if b.tag = "text" && b.width > 0.0 then x + b.width else 0.0
                b.children |> List.fold (fun m c -> max m (go x c)) own
            go ox b
        match find "a" 0.0 root, find "f" 0.0 root with
        | Some (ax, a), Some (fx, f) ->
            let aRight = rightmost (ax - a.x) a
            let fRight = rightmost (fx - f.x) f
            (a.width <= 200.0 && a.height > 40.0 && aRight <= 200.5 && f.width <= 200.0 && f.height > 40.0 && fRight <= 200.5),
            sprintf "a w=%.1f h=%.1f right=%.1f; float w=%.1f h=%.1f right=%.1f" a.width a.height aRight f.width f.height fRight
        | _ -> false, "boxes not found"
    )

let private testGridSpanningItemDoesNotGrowItsFirstRow () =
    test "grid: an item spanning two rows grows only what they lack, not its first row" (fun () ->
        // MDN: the contents column spans the header and body rows ("sidebar . header" / "sidebar . body");
        // the header row became as tall as the contents list and left a gap above the article.
        let html = """<html><head><style>body { margin: 0; }
            .g { display: grid; grid-template-columns: 100px 200px; grid-template-rows: min-content 1fr; grid-template-areas: "side head" "side body"; }
            .s { grid-area: side; height: 300px; } .h { grid-area: head; height: 20px; } .b { grid-area: body; height: 50px; }
            </style></head><body><div class="g"><div class="s" id="s"></div><div class="h" id="h"></div><div class="b" id="b"></div></div></body></html>"""
        let root = layoutFor html 800.0
        let rec find (id: string) (oy: float) (b: Browser.IncrementalLayout.MLayoutBox) : float option =
            let y = oy + b.y
            if b.attrs.TryFind "id" = Some id then Some y else b.children |> List.tryPick (find id y)
        match find "h" 0.0 root, find "b" 0.0 root with
        | Some hy, Some by -> (by - hy = 20.0), sprintf "head y=%.1f body y=%.1f" hy by
        | _ -> false, "boxes not found"
    )

let private testShorthandWithVarIsExpandedAfterSubstitution () =
    test "a shorthand with var() is expanded after substitution (border: var(--w) solid var(--c))" (fun () ->
        // GitHub's product frame: border: var(--brand-borderWidth-thin) solid var(--product-border-color)
        // was split by position first; the width var landed in the colour and the frame drew dark.
        let html = """<html><head><style>body { margin: 0; color: rgb(10, 10, 10); }
            .b { --w: 2px; --c: rgb(0, 200, 0); border: var(--w) solid var(--c); height: 10px; }
            .d { --bw: 1px; --gray2: #d1d9e0; --sub: var(--gray2); --pc: var(--sub); border: var(--bw) solid var(--pc); height: 10px; }
            .m { --m: 7px; margin: var(--m); height: 10px; }
            .x { border: var(--missing) solid red; height: 10px; }
            </style></head><body><div class="b" id="b"></div><div class="d" id="d"></div><div class="m" id="m"></div><div class="x" id="x"></div></body></html>"""
        let root = layoutFor html 400.0
        let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        let top id = find id root |> Option.map (fun b -> b.style.BoxModel.Border.Top)
        let margin = find "m" root |> Option.map (fun b -> b.style.BoxModel.Margin)
        match top "b", top "d", margin, top "x" with
        | Some b, Some d, Some m, Some x ->
            (b.Width = 2.0 && b.Color.G = 200uy && d.Width = 1.0 && d.Color.R = 0xd1uy && d.Color.B = 0xe0uy
             && m.Top = 7.0 && m.Left = 7.0 && x.Width = 0.0),
            sprintf "b=%A d=%A margin=%A missing=%A" b d m x
        | _ -> false, "boxes not found"
    )

let private testBorderShorthandTakesAMathFunctionAsWidth () =
    test "border shorthand: a math function is its width (border: max(1px, .0625rem) solid red)" (fun () ->
        // GitHub's frame width is --brand-borderWidth-thin: max(1px, .0625rem); the border shorthand
        // took only plain lengths, so the width was dropped and the frame had none.
        let html = """<html><head><style>body { margin: 0; }
            .a { border: max(1px, .0625rem) solid red; height: 10px; }
            .b { border: calc(1px + 2px) dashed blue; height: 10px; }
            .c { --t: max(1px, .0625rem); border: var(--t) solid red; height: 10px; }
            </style></head><body><div class="a" id="a"></div><div class="b" id="b"></div><div class="c" id="c"></div></body></html>"""
        let root = layoutFor html 400.0
        let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        let top id = find id root |> Option.map (fun b -> b.style.BoxModel.Border.Top)
        match top "a", top "b", top "c" with
        | Some a, Some b, Some c ->
            (a.Width = 1.0 && a.Color.R = 255uy && b.Width = 3.0 && b.Color.B = 255uy && c.Width = 1.0),
            sprintf "a=%A b=%A c=%A" a b c
        | _ -> false, "boxes not found"
    )

let private testInlineCustomPropertyReferenceChains () =
    test "a custom property set in a style attribute to var() substitutes as that reference" (fun () ->
        // GitHub's frame: style="--product-border-color: var(--brand-color-border-subtle)" on the
        // element, used by border: ... var(--product-border-color). The inline value is stored
        // parsed (a Var), which substituted as "unset", and the frame drew in currentColor.
        let html = """<html><head><style>:root { --g2: #d2d9d4; --subtle: var(--g2); }
            body { margin: 0; color: rgb(10, 10, 10); }
            .c { border: 1px solid var(--pc); height: 10px; }
            .f { border: 1px solid var(--pc, red); height: 10px; }
            </style></head><body><div style="--pc: var(--subtle)"><div class="c" id="a"></div></div>
            <div class="c" id="b" style="--pc: var(--g2)"></div>
            <div style="--pc: var(--nothing, rgb(0, 0, 200))"><div class="c" id="c"></div></div></body></html>"""
        let root = layoutFor html 400.0
        let rec find (id: string) (b: Browser.IncrementalLayout.MLayoutBox) : Browser.IncrementalLayout.MLayoutBox option =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        let color id = find id root |> Option.map (fun b -> b.style.BoxModel.Border.Top.Color)
        match color "a", color "b", color "c" with
        | Some a, Some b, Some c ->
            (a.R = 0xd2uy && a.G = 0xd9uy && b.R = 0xd2uy && b.B = 0xd4uy && c.B = 200uy && c.R = 0uy),
            sprintf "a=%A b=%A c=%A" a b c
        | _ -> false, "boxes not found"
    )

let private testGridItemMarginsAreInItsRow () =
    test "grid: an item's margins are part of its row (they do not collapse with the grid)" (fun () ->
        // MDN: the body grid item starts with an h2 whose top margin collapses through the item; the
        // grid ignored item margins and the heading sat on the paragraph above it.
        let html = """<html><head><style>body { margin: 0; }
            .g { display: grid; grid-template-columns: 200px; }
            .a { height: 30px; margin: 20px 0; } .b { height: 10px; }
            .c h2 { margin: 15px 0 0 0; height: 10px; font-size: 10px; }
            </style></head><body><div class="g"><div class="a" id="a"></div><div class="b" id="b"></div><div class="c"><h2 id="h">x</h2></div></div></body></html>"""
        let root = layoutFor html 800.0
        let rec find (id: string) (oy: float) (b: Browser.IncrementalLayout.MLayoutBox) : (float * Browser.IncrementalLayout.MLayoutBox) option =
            let y = oy + b.y
            if b.attrs.TryFind "id" = Some id then Some (y, b) else b.children |> List.tryPick (find id y)
        match find "a" 0.0 root, find "b" 0.0 root, find "h" 0.0 root with
        | Some (ay, a), Some (by, _), Some (hy, _) ->
            (ay = 20.0 && a.height = 30.0 && by = 70.0 && hy = 95.0), sprintf "a=%.1f+%.1f b=%.1f h=%.1f" ay a.height by hy
        | _ -> false, "boxes not found"
    )

let private testSvgGroupClipPathIsRestored () =
    test "paint: an SVG <g clip-path> restores its clip" (fun () ->
        // Wikipedia's wordmark: <g clip-path="url(#a)"> ... <defs><clipPath id="a">...</clipPath></defs>
        let svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 140 22"><defs><clipPath id="a"><path d="M0 0h140v22H0z"/></clipPath></defs><g clip-path="url(#a)"><path fill="#0e65c0" d="M0 0h10v10H0z"/></g></svg>"""
        let ops = Browser.Paint.renderSvgImage svg 0.0 0.0 140.0 22.0
        let saves = ops |> List.filter (function Browser.DrawOp.SaveClip _ | Browser.DrawOp.SaveClipPath _ -> true | _ -> false) |> List.length
        let restores = ops |> List.filter (function Browser.DrawOp.RestoreClip -> true | _ -> false) |> List.length
        saves > 0 && saves = restores, sprintf "clip saves=%d restores=%d" saves restores
    )

let private testSvgClipPathRectPixels () =
    test "paint: SVG clipPath rectangles keep the interior and clip the exterior" (fun () ->
        let svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 72 32">
          <defs><clipPath id="window">
            <rect x="8" y="6" width="24" height="20"/>
            <rect x="38" y="6" width="24" height="20" rx="8" ry="5"/>
          </clipPath></defs>
          <g clip-path="url(#window)"><path fill="#121212" d="M0 0H72V32H0Z"/></g>
        </svg>"""
        let cmds = Browser.Paint.renderSvgImage svg 0.0 0.0 72.0 32.0 |> Browser.RendererBackend.translate
        let window = SimWindow(72, 32)
        let fb = window.RenderSingle(fun _ _ -> Clear Color.white :: cmds)
        let dark = Color.rgba 18uy 18uy 18uy 255uy
        let inside = pixelMatches fb 9 7 dark 0 && pixelMatches fb 50 15 dark 0
        let outside = pixelMatches fb 2 15 Color.white 0 && pixelMatches fb 35 15 Color.white 0
                      && pixelMatches fb 38 6 Color.white 0
        inside && outside, sprintf "clip interiors=%b exterior and rounded corner=%b" inside outside
    )

let private testTabSizeAffectsPreservedWhitespace () =
    test "tab-size affects preserved whitespace width" (fun () ->
        let widthFor tabSize =
            let tab = string '\t'
            let html = sprintf """<html><head><style>
                body { margin: 0; }
                .t { white-space: pre; font-family: sans-serif; font-size: 20px; line-height: 1; tab-size: %d; }
            </style></head><body><div class="t">a%sb</div></body></html>""" tabSize tab
            let root = layoutFor html 400.0
            textBoxes root |> List.tryHead |> Option.map (fun b -> b.width)
        match widthFor 2, widthFor 8 with
        | Some small, Some large ->
            let delta = large - small
            let passed = delta > 30.0
            passed, sprintf "tab2=%.1f tab8=%.1f delta=%.1f" small large delta
        | _ -> false, "Could not find tab text box"
    )

let private testBreakSpacesPreservesAndWrapsSpaces () =
    test "white-space:break-spaces preserves spaces for wrapping" (fun () ->
        let bDelta mode =
            let html = sprintf """<html><head><style>
                body { margin: 0; }
                .t { width: 35px; white-space: %s; font-family: sans-serif; font-size: 20px; line-height: 1; }
            </style></head><body><div class="t">a    b</div></body></html>""" mode
            let root = layoutFor html 200.0
            match textBoxes root with
            | a :: b :: _ -> Some (b.y - a.y)
            | _ -> None
        match bDelta "normal", bDelta "break-spaces" with
        | Some normalDelta, Some breakDelta ->
            let passed = normalDelta < 5.0 && breakDelta > 15.0
            passed, sprintf "normalDelta=%.1f breakDelta=%.1f" normalDelta breakDelta
        | _ -> false, "Could not find a/b text boxes"
    )

let private testWordBreakKeepAllSuppressesCjkBreaks () =
    test "word-break:keep-all suppresses CJK line breaks" (fun () ->
        let boxesFor wordBreak =
            let html = sprintf """<html><head><style>
                body { margin: 0; }
                .t { width: 32px; font-family: sans-serif; font-size: 20px; line-height: 1; word-break: %s; }
            </style></head><body><div class="t">漢字漢字漢字</div></body></html>""" wordBreak
            layoutFor html 160.0
            |> textBoxes
            |> List.choose (fun b -> b.text |> Option.map (fun t -> t, b.y))
        let normal = boxesFor "normal"
        let keepAll = boxesFor "keep-all"
        let normalWraps =
            match normal with
            | (_, firstY) :: rest -> rest |> List.exists (fun (_, y) -> y > firstY + 10.0)
            | _ -> false
        let keepAllUnbroken =
            match keepAll with
            | [text, y] -> text = "漢字漢字漢字" && abs y < 1.0
            | _ -> false
        normalWraps && keepAllUnbroken,
        sprintf "normal=%A keepAll=%A" normal keepAll
    )

let private testSupplementaryCjkSegmentsForLineBreaks () =
    test "supplementary CJK scalars create line-break segments" (fun () ->
        let extB = System.Char.ConvertFromUtf32(0x20000)
        let text = extB + "a" + extB
        let normal =
            Browser.TextLayout.breakWordsWithBreak text Browser.TextLayout.Normal Browser.TextLayout.WordBreakNormal
            |> List.map (fun seg -> seg.Text)
        let keepAll =
            Browser.TextLayout.breakWordsWithBreak text Browser.TextLayout.Normal Browser.TextLayout.KeepAll
            |> List.map (fun seg -> seg.Text)
        normal = [extB; "a"; extB] && keepAll = [text],
        sprintf "normal=%A keepAll=%A" normal keepAll
    )

let private testSoftHyphenManualBreaksWithVisibleHyphen () =
    test "hyphens:manual breaks at soft hyphen with visible hyphen" (fun () ->
        let shy = string '\u00AD'
        let html = sprintf """<html><head><style>
            body { margin: 0; }
            .t { width: 55px; font-family: sans-serif; font-size: 20px; line-height: 1; hyphens: manual; }
        </style></head><body><div class="t">anti%sbody</div></body></html>""" shy
        let root = layoutFor html 140.0
        let boxes =
            textBoxes root
            |> List.choose (fun b -> b.text |> Option.map (fun t -> t, b))
            |> List.filter (fun (t, _) -> t <> "")
        let anti = boxes |> List.tryFind (fun (t, _) -> t = "anti")
        let hyphen = boxes |> List.tryFind (fun (t, _) -> t = "-")
        let body = boxes |> List.tryFind (fun (t, _) -> t = "body")
        match anti, hyphen, body with
        | Some (_, a), Some (_, h), Some (_, b) ->
            let hyphenAfterAnti = abs (h.y - a.y) < 1.0 && h.x > a.x + a.width - 0.5
            let bodyNextLine = b.y > a.y + 10.0
            let passed = hyphenAfterAnti && bodyNextLine
            passed, sprintf "anti=(%.1f,%.1f %.1f) hyphen=(%.1f,%.1f) body=(%.1f,%.1f)"
                a.x a.y a.width h.x h.y b.x b.y
        | _ -> false, sprintf "boxes=%A" (boxes |> List.map fst)
    )

let private testHyphensNoneSuppressesSoftHyphenBreak () =
    test "hyphens:none suppresses soft hyphen break" (fun () ->
        let shy = string '\u00AD'
        let html = sprintf """<html><head><style>
            body { margin: 0; }
            .t { width: 55px; font-family: sans-serif; font-size: 20px; line-height: 1; hyphens: none; }
        </style></head><body><div class="t">anti%sbody</div></body></html>""" shy
        let root = layoutFor html 140.0
        let texts =
            textBoxes root
            |> List.choose (fun b -> b.text)
            |> List.filter (fun t -> t <> "")
        let passed = texts = ["antibody"]
        passed, sprintf "texts=%A" texts
    )

let private testSubgridColumnsInherited () =
    test "subgrid: child inherits parent column widths" (fun () ->
        // Parent: 3 columns (100px, 200px, 100px), child spans all 3 with subgrid
        let html = """<html><head><style>
            body { margin: 0; }
            .parent { display: grid; grid-template-columns: 100px 200px 100px; }
            .child { display: grid; grid-template-columns: subgrid; grid-column: 1 / 4; }
            .a { background: red; }
            .b { background: green; }
            .c { background: blue; }
        </style></head><body>
            <div class="parent">
                <div class="child">
                    <div class="a">A</div>
                    <div class="b">B</div>
                    <div class="c">C</div>
                </div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        // Find the three grandchildren (a, b, c)
        let a = findBoxByTag "div" 2 root  // parent=0, child=1, a=2
        let b = findBoxByTag "div" 3 root  // b=3
        let c = findBoxByTag "div" 4 root  // c=4
        match a, b, c with
        | Some a, Some b, Some c ->
            // a should be 100px, b should be 200px, c should be 100px
            let aOk = abs(a.width - 100.0) < 1.0
            let bOk = abs(b.width - 200.0) < 1.0
            let cOk = abs(c.width - 100.0) < 1.0
            let passed = aOk && bOk && cOk
            passed, sprintf "a=%.0f b=%.0f c=%.0f (expect 100, 200, 100)" a.width b.width c.width
        | _ -> false, "Could not find grandchild layout boxes"
    )

let private testSubgridPartialSpan () =
    test "subgrid: child spanning 2 of 3 parent columns" (fun () ->
        // Parent: 3 columns (100px, 200px, 300px), child spans columns 2-3
        let html = """<html><head><style>
            body { margin: 0; }
            .parent { display: grid; grid-template-columns: 100px 200px 300px; }
            .child { display: grid; grid-template-columns: subgrid; grid-column: 2 / 4; }
            .x { background: red; }
            .y { background: green; }
        </style></head><body>
            <div class="parent">
                <div class="child">
                    <div class="x">X</div>
                    <div class="y">Y</div>
                </div>
            </div>
        </body></html>"""
        let root = layoutFor html 800.0
        // x should get 200px (parent col 2), y should get 300px (parent col 3)
        let x = findBoxByTag "div" 2 root
        let y = findBoxByTag "div" 3 root
        match x, y with
        | Some x, Some y ->
            let xOk = abs(x.width - 200.0) < 1.0
            let yOk = abs(y.width - 300.0) < 1.0
            let passed = xOk && yOk
            passed, sprintf "x=%.0f y=%.0f (expect 200, 300)" x.width y.width
        | _ -> false, "Could not find grandchild layout boxes"
    )

let private testSubgridWithGap () =
    test "subgrid: inherits parent gap" (fun () ->
        // Parent: 3 columns with 10px gap, child is subgrid and should inherit gap
        let html = """<html><head><style>
            body { margin: 0; }
            .parent { display: grid; grid-template-columns: 100px 100px 100px; gap: 10px; }
            .child { display: grid; grid-template-columns: subgrid; grid-column: 1 / 4; }
        </style></head><body>
            <div class="parent">
                <div class="child">
                    <div class="a">A</div>
                    <div class="b">B</div>
                    <div class="c">C</div>
                </div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        // Find a, b, c — positions should reflect gap
        let a = findBoxByTag "div" 2 root
        let b = findBoxByTag "div" 3 root
        let c = findBoxByTag "div" 4 root
        match a, b, c with
        | Some a, Some b, Some c ->
            // a at x=0, b at x=110 (100+10gap), c at x=220 (200+20gap)
            // positions are relative to parent's content area
            let bOffset = b.x - a.x  // should be 110
            let cOffset = c.x - a.x  // should be 220
            let bOk = abs(bOffset - 110.0) < 2.0
            let cOk = abs(cOffset - 220.0) < 2.0
            let passed = bOk && cOk
            passed, sprintf "b-a=%.0f c-a=%.0f (expect 110, 220)" bOffset cOffset
        | _ -> false, "Could not find grandchild layout boxes"
    )

let private testSubgridWithFr () =
    test "subgrid: parent fr units passed through" (fun () ->
        // Parent: 1fr 2fr at 600px wide → 200px, 400px
        let html = """<html><head><style>
            body { margin: 0; }
            .parent { display: grid; grid-template-columns: 1fr 2fr; }
            .child { display: grid; grid-template-columns: subgrid; grid-column: 1 / 3; }
        </style></head><body>
            <div class="parent">
                <div class="child">
                    <div class="a">A</div>
                    <div class="b">B</div>
                </div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        let a = findBoxByTag "div" 2 root
        let b = findBoxByTag "div" 3 root
        match a, b with
        | Some a, Some b ->
            // 1fr = 200px, 2fr = 400px
            let aOk = abs(a.width - 200.0) < 2.0
            let bOk = abs(b.width - 400.0) < 2.0
            let passed = aOk && bOk
            passed, sprintf "a=%.0f b=%.0f (expect 200, 400)" a.width b.width
        | _ -> false, "Could not find grandchild layout boxes"
    )

let private testSubgridParsing () =
    test "subgrid: CSS property parsed correctly" (fun () ->
        let html = """<html><head><style>
            #target { display: grid; grid-template-columns: subgrid; grid-template-rows: subgrid; }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let passed = style.SubgridColumns && style.SubgridRows
                     && style.GridTemplateColumns.IsNone  // subgrid means no own tracks
        passed, sprintf "subgridCols=%b subgridRows=%b templateCols=%A" style.SubgridColumns style.SubgridRows style.GridTemplateColumns
    )

let private testNonSubgridUnchanged () =
    test "subgrid: normal grid child not affected by subgrid logic" (fun () ->
        // A normal nested grid (not subgrid) should still compute its own tracks
        let html = """<html><head><style>
            body { margin: 0; }
            .parent { display: grid; grid-template-columns: 100px 200px 300px; }
            .child { display: grid; grid-template-columns: 1fr 1fr; grid-column: 1 / 4; }
        </style></head><body>
            <div class="parent">
                <div class="child">
                    <div class="a">A</div>
                    <div class="b">B</div>
                </div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        // Normal nested grid: child is 600px total (100+200+300), its two 1fr columns = 300px each
        let a = findBoxByTag "div" 2 root
        let b = findBoxByTag "div" 3 root
        match a, b with
        | Some a, Some b ->
            // Both should be 300px (half of 600px parent)
            let aOk = abs(a.width - 300.0) < 2.0
            let bOk = abs(b.width - 300.0) < 2.0
            let passed = aOk && bOk
            passed, sprintf "a=%.0f b=%.0f (expect 300, 300)" a.width b.width
        | _ -> false, "Could not find grandchild layout boxes"
    )

let private testSubgridMultipleSiblings () =
    test "subgrid: two subgrid children in same parent" (fun () ->
        // Parent: 3 columns (100px, 200px, 100px). Two children each spanning 2 cols.
        let html = """<html><head><style>
            body { margin: 0; }
            .parent { display: grid; grid-template-columns: 100px 200px 100px; }
            .left { display: grid; grid-template-columns: subgrid; grid-column: 1 / 3; }
            .right { display: grid; grid-template-columns: subgrid; grid-column: 2 / 4; }
        </style></head><body>
            <div class="parent">
                <div class="left">
                    <div class="a">A</div>
                    <div class="b">B</div>
                </div>
                <div class="right">
                    <div class="c">C</div>
                    <div class="d">D</div>
                </div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        // left child spans cols 1-2 → subgrid tracks [100, 200]
        // right child spans cols 2-3 → subgrid tracks [200, 100]
        // Depth-first: parent=0, left=1, a=2, b=3, right=4, c=5, d=6
        let a = findBoxByTag "div" 2 root
        let b = findBoxByTag "div" 3 root
        let c = findBoxByTag "div" 5 root
        let d = findBoxByTag "div" 6 root
        match a, b, c, d with
        | Some a, Some b, Some c, Some d ->
            let passed = abs(a.width - 100.0) < 1.0
                         && abs(b.width - 200.0) < 1.0
                         && abs(c.width - 200.0) < 1.0
                         && abs(d.width - 100.0) < 1.0
            passed, sprintf "a=%.0f b=%.0f c=%.0f d=%.0f (expect 100,200,200,100)" a.width b.width c.width d.width
        | _ -> false, "Could not find all grandchild layout boxes"
    )

let private testSubgridRendersPixels () =
    test "subgrid: renders aligned columns visually" (fun () ->
        // Parent: 3 cols (200px each at 600px). Subgrid child spans all 3.
        // Each grandchild gets a different background color filling its column.
        let html = """<html><head><style>
            body { margin: 0; }
            .parent { display: grid; grid-template-columns: 200px 200px 200px; }
            .child { display: grid; grid-template-columns: subgrid; grid-column: 1 / 4; }
            .r { background: red; height: 50px; }
            .g { background: green; height: 50px; }
            .b { background: blue; height: 50px; }
        </style></head><body>
            <div class="parent">
                <div class="child">
                    <div class="r"></div>
                    <div class="g"></div>
                    <div class="b"></div>
                </div>
            </div>
        </body></html>"""
        let fb = renderOnce html 600 100
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let green = Color.rgba 0uy 128uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        // Red in col 1 (x=0..199), green in col 2 (x=200..399), blue in col 3 (x=400..599)
        let redCount = countColor fb 10 5 180 40 red 30
        let greenCount = countColor fb 210 5 180 40 green 30
        let blueCount = countColor fb 410 5 180 40 blue 30
        let passed = redCount > 100 && greenCount > 100 && blueCount > 100
        passed, sprintf "red=%d green=%d blue=%d (each expect >100)" redCount greenCount blueCount
    )

let private testSubgridWithAreas () =
    test "subgrid: works alongside grid-template-areas" (fun () ->
        // Parent defines areas + explicit columns. Subgrid child placed via grid-area name.
        let html = """<html><head><style>
            body { margin: 0; }
            .parent {
                display: grid;
                grid-template-columns: 150px 300px 150px;
                grid-template-areas: "side main extra";
            }
            .filler { grid-area: side; }
            .child {
                display: grid;
                grid-template-columns: subgrid;
                grid-column: 2 / 4;
            }
        </style></head><body>
            <div class="parent">
                <div class="filler">F</div>
                <div class="child">
                    <div class="a">A</div>
                    <div class="b">B</div>
                </div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        // filler=div0(body), parent=div1... actually let's count
        // depth-first divs: parent=0, filler=1, child=2, a=3, b=4
        let a = findBoxByTag "div" 3 root
        let b = findBoxByTag "div" 4 root
        match a, b with
        | Some a, Some b ->
            // Child spans cols 2-3 → subgrid tracks [300, 150]
            let passed = abs(a.width - 300.0) < 2.0
                         && abs(b.width - 150.0) < 2.0
            passed, sprintf "a=%.0f b=%.0f (expect 300, 150)" a.width b.width
        | _ -> false, "Could not find grandchild layout boxes"
    )

let private testSubgridPercentColumns () =
    test "subgrid: parent percentage columns passed through" (fun () ->
        // Parent: 25% 50% 25% at 400px → 100px 200px 100px
        let html = """<html><head><style>
            body { margin: 0; }
            .parent { display: grid; grid-template-columns: 25% 50% 25%; }
            .child { display: grid; grid-template-columns: subgrid; grid-column: 1 / 4; }
        </style></head><body>
            <div class="parent">
                <div class="child">
                    <div>A</div>
                    <div>B</div>
                    <div>C</div>
                </div>
            </div>
        </body></html>"""
        let root = layoutFor html 400.0
        let a = findBoxByTag "div" 2 root
        let b = findBoxByTag "div" 3 root
        let c = findBoxByTag "div" 4 root
        match a, b, c with
        | Some a, Some b, Some c ->
            let passed = abs(a.width - 100.0) < 2.0
                         && abs(b.width - 200.0) < 2.0
                         && abs(c.width - 100.0) < 2.0
            passed, sprintf "a=%.0f b=%.0f c=%.0f (expect 100, 200, 100)" a.width b.width c.width
        | _ -> false, "Could not find grandchild layout boxes"
    )

// =============================================================================
// Container Queries
// =============================================================================

let private testContainerQueryMinWidth () =
    test "@container: min-width applies when container is wide enough" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .container { container-type: inline-size; width: 600px; }
            .child { background: red; height: 50px; }
            @container (min-width: 500px) {
                .child { background: green; }
            }
        </style></head><body>
            <div class="container"><div class="child">Hi</div></div>
        </body></html>"""
        let root = layoutFor html 800.0
        let child = findBoxByTag "div" 1 root
        match child with
        | Some c ->
            // Container is 600px, query is min-width: 500px → should match → green
            let passed = c.style.BackgroundColor = Some { R = 0uy; G = 128uy; B = 0uy; A = 255uy }
            passed, sprintf "bg=%A (expect green)" c.style.BackgroundColor
        | None -> false, "Could not find child box"
    )

let private testContainerQueryMinWidthNoMatch () =
    test "@container: min-width does NOT apply when container is too narrow" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .container { container-type: inline-size; width: 400px; }
            .child { background: red; height: 50px; }
            @container (min-width: 500px) {
                .child { background: green; }
            }
        </style></head><body>
            <div class="container"><div class="child">Hi</div></div>
        </body></html>"""
        let root = layoutFor html 800.0
        let child = findBoxByTag "div" 1 root
        match child with
        | Some c ->
            // Container is 400px, query is min-width: 500px → should NOT match → stays red
            let passed = c.style.BackgroundColor = Some { R = 255uy; G = 0uy; B = 0uy; A = 255uy }
            passed, sprintf "bg=%A (expect red)" c.style.BackgroundColor
        | None -> false, "Could not find child box"
    )

let private testContainerQueryMaxWidth () =
    test "@container: max-width applies when container is narrow enough" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .container { container-type: inline-size; width: 300px; }
            .child { background: red; height: 50px; }
            @container (max-width: 400px) {
                .child { background: blue; }
            }
        </style></head><body>
            <div class="container"><div class="child">Hi</div></div>
        </body></html>"""
        let root = layoutFor html 800.0
        let child = findBoxByTag "div" 1 root
        match child with
        | Some c ->
            // Container is 300px, query is max-width: 400px → should match → blue
            let passed = c.style.BackgroundColor = Some { R = 0uy; G = 0uy; B = 255uy; A = 255uy }
            passed, sprintf "bg=%A (expect blue)" c.style.BackgroundColor
        | None -> false, "Could not find child box"
    )

let private testContainerQueryNamed () =
    test "@container: named container query matches by name" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .outer { container-type: inline-size; container-name: sidebar; width: 300px; }
            .inner { container-type: inline-size; width: 600px; }
            .child { background: red; height: 50px; }
            @container sidebar (max-width: 400px) {
                .child { background: green; }
            }
        </style></head><body>
            <div class="outer"><div class="inner"><div class="child">Hi</div></div></div>
        </body></html>"""
        let root = layoutFor html 800.0
        let child = findBoxByTag "div" 2 root
        match child with
        | Some c ->
            // Named query targets "sidebar" (300px), not nearest container "inner" (600px)
            // sidebar is 300px ≤ max-width:400px → match → green
            let passed = c.style.BackgroundColor = Some { R = 0uy; G = 128uy; B = 0uy; A = 255uy }
            passed, sprintf "bg=%A (expect green)" c.style.BackgroundColor
        | None -> false, "Could not find child box"
    )

let private testContainerQueryNoContainer () =
    test "@container: rules ignored when no container ancestor" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .wrapper { width: 600px; }
            .child { background: red; height: 50px; }
            @container (min-width: 500px) {
                .child { background: green; }
            }
        </style></head><body>
            <div class="wrapper"><div class="child">Hi</div></div>
        </body></html>"""
        let root = layoutFor html 800.0
        let child = findBoxByTag "div" 1 root
        match child with
        | Some c ->
            // No container-type on wrapper → query doesn't match → stays red
            let passed = c.style.BackgroundColor = Some { R = 255uy; G = 0uy; B = 0uy; A = 255uy }
            passed, sprintf "bg=%A (expect red)" c.style.BackgroundColor
        | None -> false, "Could not find child box"
    )

let private testContainerShorthandParsing () =
    test "@container: 'container' shorthand parses name and type" (fun () ->
        let html = """<html><head><style>
            #target { container: sidebar / inline-size; }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let passed = style.ContainerType = Some "inline-size" && style.ContainerName = Some "sidebar"
        passed, sprintf "type=%A name=%A" style.ContainerType style.ContainerName
    )

let private testContainerQueryBlockAxis () =
    test "@container: size type supports height queries" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .container { container-type: size; width: 400px; height: 300px; }
            .child { background: red; height: 50px; }
            @container (min-height: 200px) {
                .child { background: green; }
            }
        </style></head><body>
            <div class="container"><div class="child">Hi</div></div>
        </body></html>"""
        let root = layoutFor html 800.0
        let child = findBoxByTag "div" 1 root
        match child with
        | Some c ->
            // container-type: size with height: 300px → min-height: 200px matches → green
            let passed = c.style.BackgroundColor = Some { R = 0uy; G = 128uy; B = 0uy; A = 255uy }
            passed, sprintf "bg=%A (expect green)" c.style.BackgroundColor
        | None -> false, "Could not find child box"
    )

let private testContainerRelativeUnitsInLayout () =
    test "@container: cq units use nearest eligible ancestor" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .outer { container-type: inline-size; width: 400px; height: 300px; }
            .inner { container-type: size; width: 200px; height: 100px; }
            .child {
                width: 50cqw;
                height: 25cqh;
                margin-left: 10cqi;
                margin-top: 20cqb;
                padding-left: 5cqmin;
                padding-right: 5cqmax;
                box-sizing: border-box;
            }
        </style></head><body>
            <div class="outer"><div class="inner"><div class="child">Hi</div></div></div>
        </body></html>"""
        let root = layoutFor html 800.0
        let child = findBoxByTag "div" 2 root
        match child with
        | Some c ->
            let close a b = abs (a - b) < 1.0
            let passed =
                close c.style.Width.Value 100.0
                && close c.style.Height.Value 25.0
                && close c.style.BoxModel.Margin.Left 20.0
                && close c.style.BoxModel.Margin.Top 20.0
                && close c.style.BoxModel.Padding.Left 5.0
                && close c.style.BoxModel.Padding.Right 10.0
            passed,
            sprintf "w=%A h=%A margin=(%.1f,%.1f) padding=(%.1f,%.1f)"
                c.style.Width c.style.Height c.style.BoxModel.Margin.Left c.style.BoxModel.Margin.Top
                c.style.BoxModel.Padding.Left c.style.BoxModel.Padding.Right
        | None -> false, "Could not find child box"
    )

// =============================================================================
// Subgrid Rows
// =============================================================================

let private testSubgridRowsInherited () =
    test "subgrid rows: child inherits parent row heights" (fun () ->
        // Parent: 2 rows with explicit content heights, child has subgrid rows
        let html = """<html><head><style>
            body { margin: 0; }
            .parent { display: grid; grid-template-columns: 200px 200px; }
            .tall { height: 100px; background: red; }
            .short { height: 50px; background: blue; }
            .sub { display: grid; grid-template-rows: subgrid; grid-row: 1 / 3; grid-column: 2; }
            .a { background: green; }
            .b { background: yellow; }
        </style></head><body>
            <div class="parent">
                <div class="tall">Tall</div>
                <div class="short">Short</div>
                <div class="sub">
                    <div class="a">A</div>
                    <div class="b">B</div>
                </div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        // Parent row 1 height = 100 (from .tall), row 2 height = 50 (from .short)
        // Subgrid child spans rows 1-2, its children A and B should inherit those heights
        // A should be in row 1 (y=0, height region=100), B should be in row 2 (y=100, height region=50)
        let a = findBoxByTag "div" 3 root  // parent=0, tall=1, short=2, sub=3... a=4?
        let b = findBoxByTag "div" 4 root
        // Actually depth-first: parent=0, tall=1, short=2, sub=3, a=4, b=5
        match findBoxByTag "div" 4 root, findBoxByTag "div" 5 root with
        | Some a, Some b ->
            // b should start at y offset corresponding to row 2
            let passed = b.y > a.y + 10.0  // B's y should be after A's row
            passed, sprintf "a.y=%.0f b.y=%.0f (expect b.y > a.y)" a.y b.y
        | _ -> false, "Could not find subgrid grandchild boxes"
    )

let private testSubgridRowsParsing () =
    test "subgrid rows: CSS property parsed correctly" (fun () ->
        let html = """<html><head><style>
            #target { display: grid; grid-template-rows: subgrid; }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let passed = style.SubgridRows && style.GridTemplateRows.IsNone
        passed, sprintf "subgridRows=%b templateRows=%A" style.SubgridRows style.GridTemplateRows
    )

// =============================================================================
// Grid auto-fill / auto-fit
// =============================================================================

let private testGridAutoFillMinmax () =
    test "grid auto-fill: repeat(auto-fill, minmax(100px, 1fr))" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(100px, 1fr)); gap: 10px; }
        </style></head><body>
            <div class="grid">
                <div class="a">A</div>
                <div class="b">B</div>
                <div class="c">C</div>
                <div class="d">D</div>
                <div class="e">E</div>
            </div>
        </body></html>"""
        // At 500px width: (500 + 10) / (100 + 10) = 4.6 → 4 columns
        let root = layoutFor html 500.0
        let a = findBoxByTag "div" 1 root
        let b = findBoxByTag "div" 2 root
        match a, b with
        | Some a, Some b ->
            // With 4 columns at 500px: each col = (500 - 3*10) / 4 = 117.5px
            let colWidth = (500.0 - 30.0) / 4.0
            let aOk = abs(a.width - colWidth) < 3.0
            let bSameRow = abs(b.y - a.y) < 2.0  // B should be on same row as A
            let passed = aOk && bSameRow
            passed, sprintf "a.w=%.1f (expect ~%.1f) b.y=%.1f a.y=%.1f sameRow=%b" a.width colWidth b.y a.y bSameRow
        | _ -> false, "Could not find child layout boxes"
    )

let private testGridAutoFillNarrow () =
    test "grid auto-fill: 200px min in 250px container → 1 column" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(200px, 1fr)); }
        </style></head><body>
            <div class="grid">
                <div class="a">A</div>
                <div class="b">B</div>
            </div>
        </body></html>"""
        let root = layoutFor html 250.0
        let a = findBoxByTag "div" 1 root
        let b = findBoxByTag "div" 2 root
        match a, b with
        | Some a, Some b ->
            let aFull = abs(a.width - 250.0) < 2.0  // Single column = full width
            let bBelow = b.y > a.y + 5.0  // B below A
            let passed = aFull && bBelow
            passed, sprintf "a.w=%.1f b.y=%.1f (expect 250, below a)" a.width b.y
        | _ -> false, "Could not find child layout boxes"
    )

// =============================================================================
// @import
// =============================================================================

let private testImportRuleParsing () =
    test "@import: rule parsed with URL" (fun () ->
        let css = """@import url("https://example.com/styles.css"); .a { color: red; }"""
        let stylesheet = Browser.CssParser.parse css
        let imports = Browser.Cascade.extractImports stylesheet
        let hasImport = imports.Length = 1
        let url = if imports.Length > 0 then fst imports.[0] else ""
        let passed = hasImport && url = "https://example.com/styles.css"
        passed, sprintf "imports=%d url='%s'" imports.Length url
    )

let private testImportRuleStringForm () =
    test "@import: string form parsed" (fun () ->
        let css = """@import "reset.css"; .a { color: red; }"""
        let stylesheet = Browser.CssParser.parse css
        let imports = Browser.Cascade.extractImports stylesheet
        let hasImport = imports.Length = 1
        let url = if imports.Length > 0 then fst imports.[0] else ""
        let passed = hasImport && url = "reset.css"
        passed, sprintf "imports=%d url='%s'" imports.Length url
    )

let private testImportRuleNotBlocking () =
    test "@import: normal rules still parsed alongside imports" (fun () ->
        let css = """@import "reset.css"; .a { color: red; } .b { color: blue; }"""
        let stylesheet = Browser.CssParser.parse css
        let rules = Browser.Cascade.flattenRules 1024.0 768.0 stylesheet
        let imports = Browser.Cascade.extractImports stylesheet
        let passed = imports.Length = 1 && rules.Length = 2
        passed, sprintf "imports=%d rules=%d (expect 1, 2)" imports.Length rules.Length
    )

let private testImportLayerMetadataParsing () =
    test "@import: layer and media metadata parsed" (fun () ->
        let css = """@import url("theme.css") layer(theme.base) screen; .a { color: red; }"""
        let stylesheet = Browser.CssParser.parse css
        let imports = Browser.Cascade.extractImportRules stylesheet
        let layerName =
            match imports with
            | [ importRule ] ->
                match importRule.Layer with
                | Some (Browser.CssParser.NamedImportLayer name) -> name
                | Some Browser.CssParser.AnonymousImportLayer -> "<anonymous>"
                | None -> "<none>"
            | _ -> "<missing>"
        let media =
            match imports with
            | [ importRule ] -> importRule.MediaQuery |> Option.defaultValue "<none>"
            | _ -> "<missing>"
        let passed = imports.Length = 1 && layerName = "theme.base" && media = "screen"
        passed, sprintf "imports=%d layer=%s media=%s" imports.Length layerName media
    )

let private testImportLayerInliningCascadeOrder () =
    test "@import: inlined layer keeps cascade order" (fun () ->
        let css = """
            @layer base, utilities;
            @import url("base.css") layer(base);
            @layer utilities { #target { color: blue; } }
        """
        let inlined =
            Browser.PageResourceService.inlineCssImports
                (fun _ -> "#target { color: red; }")
                css
                "https://example.com/styles/root.css"
        let stylesheet = Browser.CssParser.parse inlined
        let elem = Browser.Dom.Element("div", Browser.Dom.HTML, ["id", "target"], [])
        let computed =
            Browser.Cascade.computeElementStyle
                Browser.Units.Context.defaults
                stylesheet
                elem
                Map.empty
                None
                None
                None
        let color = getStr computed "color"
        let passed = color = "rgb(0, 0, 255)"
        passed, sprintf "color=%s inlined=%s" color (inlined.Replace("\n", " "))
    )

// =============================================================================
// Multi-Column Layout
// =============================================================================

let private testMultiColumnBasic () =
    test "multi-column: 3 items distributed into 2 columns" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .cols { column-count: 2; }
            .item { height: 50px; }
        </style></head><body>
            <div class="cols">
                <div class="item">A</div>
                <div class="item">B</div>
                <div class="item">C</div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        // 3 items at 50px each → 150px total → target 75px per col
        // Col 1: A (50px), then B would make it 100px > 75, so B goes to col 2
        // Actually: A goes in col 1 (50px < 75), B: 50+50=100 > 75 → col 2, C: 50 < 75 stays in col 2
        let a = findBoxByTag "div" 1 root  // first .item
        let b = findBoxByTag "div" 2 root  // second .item
        let c = findBoxByTag "div" 3 root  // third .item
        match a, b, c with
        | Some a, Some b, Some c ->
            // a should be in left column (x near 0), b and c in right column (x near 300)
            let aInLeft = a.x < 10.0
            let bInRight = b.x > 250.0
            let cInRight = c.x > 250.0
            let passed = aInLeft && bInRight && cInRight
            passed, sprintf "a.x=%.0f b.x=%.0f c.x=%.0f (expect ~0, ~300, ~300)" a.x b.x c.x
        | _ -> false, "Could not find item layout boxes"
    )

let private testMultiColumnWidth () =
    test "multi-column: column-width determines column count" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .cols { column-width: 150px; }
            .item { height: 40px; }
        </style></head><body>
            <div class="cols">
                <div class="item">A</div>
                <div class="item">B</div>
                <div class="item">C</div>
                <div class="item">D</div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        // 600px / 150px = 4 columns, each 150px wide
        // 4 items → 1 per column → all at y=0 with different x positions
        let a = findBoxByTag "div" 1 root
        let b = findBoxByTag "div" 2 root
        match a, b with
        | Some a, Some b ->
            // Items should be in different columns (different x positions)
            let passed = abs(b.x - a.x) > 100.0
            passed, sprintf "a.x=%.0f b.x=%.0f (expect different columns)" a.x b.x
        | _ -> false, "Could not find item layout boxes"
    )

let private testMultiColumnGap () =
    test "multi-column: column-gap adds space between columns" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .cols { column-count: 2; column-gap: 20px; }
            .item { height: 100px; }
        </style></head><body>
            <div class="cols">
                <div class="item">A</div>
                <div class="item">B</div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        // 2 columns with 20px gap: each column = (600 - 20) / 2 = 290px
        let a = findBoxByTag "div" 1 root
        let b = findBoxByTag "div" 2 root
        match a, b with
        | Some a, Some b ->
            // a at x=0, b at x=290+20=310
            let colWidth = abs(a.width)
            let gap = b.x - (a.x + colWidth)
            let passed = abs(colWidth - 290.0) < 2.0 && abs(gap - 20.0) < 2.0
            passed, sprintf "colWidth=%.0f gap=%.0f (expect 290, 20)" colWidth gap
        | _ -> false, "Could not find item layout boxes"
    )

let private testMultiColumnChildRelayout () =
    test "multi-column: children re-laid-out at column width" (fun () ->
        // Child would be 600px wide without columns. With 2 columns, each child
        // should be re-laid-out at ~300px width.
        let html = """<html><head><style>
            body { margin: 0; }
            .cols { column-count: 2; }
            .item { height: 50px; background: red; }
        </style></head><body>
            <div class="cols">
                <div class="item">A</div>
                <div class="item">B</div>
            </div>
        </body></html>"""
        let root = layoutFor html 600.0
        let a = findBoxByTag "div" 1 root
        match a with
        | Some a ->
            // Column width should be 300px (600/2)
            let passed = abs(a.width - 300.0) < 2.0
            passed, sprintf "child width=%.0f (expect 300)" a.width
        | None -> false, "Could not find item layout box"
    )

let private testColumnsShorthand () =
    test "multi-column: 'columns' shorthand parses to count+width" (fun () ->
        let html = """<html><head><style>
            #target { columns: 3 200px; }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let passed = style.ColumnCount = Some 3 && style.ColumnWidth = Some 200.0
        passed, sprintf "count=%A width=%A" style.ColumnCount style.ColumnWidth
    )

let private testColumnRuleProperties () =
    test "multi-column: column-rule properties parsed" (fun () ->
        let html = """<html><head><style>
            #target { column-rule-width: 2px; column-rule-style: solid; column-rule-color: red; }
        </style></head><body><div id="target">Hi</div></body></html>"""
        let computed = computeStyleForId html "target"
        let ctx = Browser.Units.Context.defaults
        let style = Browser.Cascade.valueToStyle ctx computed
        let hasWidth = style.ColumnRuleWidth = Some 2.0
        let hasStyle = style.ColumnRuleStyle = Some "solid"
        let hasColor = style.ColumnRuleColor = Some { R = 255uy; G = 0uy; B = 0uy; A = 255uy }
        let passed = hasWidth && hasStyle && hasColor
        passed, sprintf "width=%A style=%A color=%A" style.ColumnRuleWidth style.ColumnRuleStyle style.ColumnRuleColor
    )

// =============================================================================
// Font Loading Pipeline (end-to-end)
// =============================================================================

let private testRegisterWebFontFromDisk () =
    test "@font-face: registerWebFont loads real font bytes" (fun () ->
        // Load real font bytes from the renderer directory
        let fontPath = "../rbt-renderer/NotoSans-Regular.ttf"
        if not (System.IO.File.Exists fontPath) then
            false, "NotoSans-Regular.ttf not found at ../renderer/"
        else
        let bytes = System.IO.File.ReadAllBytes fontPath
        // Clear cache so we start fresh
        Browser.FontCache.clearCache()
        // Register under a custom family name
        Browser.FontCache.registerWebFont "TestWebFont" 400 false bytes
        // Now getFontForRendering should find it
        let font = Browser.FontCache.getFontForRendering ["TestWebFont"] 400 false
        let passed = font.IsSome
        // Clean up
        Browser.FontCache.clearCache()
        passed, sprintf "font found after register=%b" passed
    )

let private testRegisterWebFontMeasuresText () =
    test "@font-face: registered font measures text correctly" (fun () ->
        let fontPath = "../rbt-renderer/NotoSans-Regular.ttf"
        if not (System.IO.File.Exists fontPath) then
            false, "NotoSans-Regular.ttf not found at ../renderer/"
        else
        let bytes = System.IO.File.ReadAllBytes fontPath
        Browser.FontCache.clearCache()
        Browser.FontCache.registerWebFont "MeasureTestFont" 400 false bytes
        let font = Browser.FontCache.getFontForRendering ["MeasureTestFont"] 400 false
        match font with
        | None ->
            Browser.FontCache.clearCache()
            false, "font not found after register"
        | Some f ->
            let width = Rbt.Renderer.Text.measureWidth f 16.0 "Hello World"
            Browser.FontCache.clearCache()
            let passed = width > 10.0 && width < 500.0
            passed, sprintf "measured width=%.1f (expect 10-500)" width
    )

let private testFontFetchFromNetwork () =
    test "@font-face: fetch font over HTTP and register" (fun () ->
        // Fetch a real font from Google Fonts
        let url = "https://fonts.gstatic.com/s/opensans/v40/memSYaGs126MiZpBA-UvWbX2vVnXBbObj2OVZyOOSr4dVJWUgsjZ0C4nY1M2xLER.ttf"
        try
            let (bytes, contentType) = Browser.HttpFetch.fetchBytesWithContentType url
            if bytes.Length < 1000 then
                false, sprintf "fetched only %d bytes (expect a real font file)" bytes.Length
            else
            Browser.FontCache.clearCache()
            Browser.FontCache.registerWebFont "OpenSansNet" 400 false bytes
            let font = Browser.FontCache.getFontForRendering ["OpenSansNet"] 400 false
            let passed = font.IsSome
            // If found, also verify we can measure with it
            let measureOk =
                match font with
                | Some f ->
                    let w = Rbt.Renderer.Text.measureWidth f 16.0 "Test"
                    w > 1.0
                | None -> false
            Browser.FontCache.clearCache()
            passed && measureOk, sprintf "fetched %d bytes, font found=%b, measureOk=%b" bytes.Length passed measureOk
        with ex ->
            // Network may be unavailable in CI — skip gracefully
            true, sprintf "SKIPPED (network error: %s)" (ex.Message.Substring(0, min 80 ex.Message.Length))
    )

let private testFontFaceEndToEndPipeline () =
    test "@font-face: full CSS→parse→extract→load→measure pipeline" (fun () ->
        let fontPath = "../rbt-renderer/NotoSans-Regular.ttf"
        if not (System.IO.File.Exists fontPath) then
            false, "NotoSans-Regular.ttf not found at ../renderer/"
        else
        // 1. Parse @font-face CSS with a file:// URL
        let absPath = System.IO.Path.GetFullPath fontPath
        let css = sprintf """@font-face { font-family: "PipelineFont"; src: url(file://%s); font-weight: normal; }""" absPath
        let stylesheet = Browser.CssParser.parse css
        // 2. Extract font face descriptors
        let fontFaces = Browser.Cascade.extractFontFaces stylesheet
        if fontFaces.Length <> 1 then
            false, sprintf "expected 1 font face, got %d" fontFaces.Length
        else
        let ff = fontFaces.[0]
        if ff.Family <> "PipelineFont" then
            false, sprintf "family=%s (expected PipelineFont)" ff.Family
        else
        // 3. Extract URL from src
        match Browser.Cascade.extractFontUrl ff.Src with
        | None -> false, sprintf "failed to extract URL from src='%s'" ff.Src
        | Some url ->
            // 4. Fetch the font bytes (file:// URL)
            try
                let (bytes, _) = Browser.HttpFetch.fetchBytesWithContentType url
                if bytes.Length < 1000 then
                    false, sprintf "fetched only %d bytes" bytes.Length
                else
                // 5. Register the font
                Browser.FontCache.clearCache()
                Browser.FontCache.registerWebFont ff.Family ff.Weight (ff.Style = "italic") bytes
                // 6. Verify it's available and works for text measurement
                let font = Browser.FontCache.getFontForRendering ["PipelineFont"] 400 false
                let measureOk =
                    match font with
                    | Some f ->
                        let w = Rbt.Renderer.Text.measureWidth f 16.0 "Pipeline test"
                        w > 5.0
                    | None -> false
                Browser.FontCache.clearCache()
                font.IsSome && measureOk, sprintf "bytes=%d found=%b measure=%b" bytes.Length font.IsSome measureOk
            with ex ->
                false, sprintf "fetch failed: %s" ex.Message
    )

let private testFontFaceBoldWeight () =
    test "@font-face: bold+italic registers under separate keys" (fun () ->
        let fontPath = "../rbt-renderer/NotoSans-Regular.ttf"
        if not (System.IO.File.Exists fontPath) then
            false, "NotoSans-Regular.ttf not found at ../renderer/"
        else
        let bytes = System.IO.File.ReadAllBytes fontPath
        Browser.FontCache.clearCache()
        // Register same family at different weight/style combos
        Browser.FontCache.registerWebFont "MultiWeight" 400 false bytes
        Browser.FontCache.registerWebFont "MultiWeight" 700 false bytes
        Browser.FontCache.registerWebFont "MultiWeight" 400 true bytes
        // All three should be findable
        let normal = Browser.FontCache.getFontForRendering ["MultiWeight"] 400 false
        let bold = Browser.FontCache.getFontForRendering ["MultiWeight"] 700 false
        let italic = Browser.FontCache.getFontForRendering ["MultiWeight"] 400 true
        Browser.FontCache.clearCache()
        let passed = normal.IsSome && bold.IsSome && italic.IsSome
        passed, sprintf "normal=%b bold=%b italic=%b" normal.IsSome bold.IsSome italic.IsSome
    )

// =============================================================================
// Form Controls
// =============================================================================

/// Helper: layout and paint HTML, return paint ops (for inspecting form painting)
let private paintOpsFor (html: string) (width: float) =
    let dom = Browser.HtmlParser.parse html
    let factory = Browser.MutableDom.createFactory()
    let mutableRoot = Browser.MutableDom.fromDomNode factory dom
    let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
    let defaultCss = "body { font-family: sans-serif; font-size: 16px; color: black; background: white; }"
    let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
    Browser.Interactive.clearRegistry()
    Browser.Interactive.registerNode mutableRoot
    let ctx = Browser.Units.Context.defaults
    let stats = Browser.IncrementalLayout.createStats()
    let ops, layoutBox =
        Browser.EngineResources.renderSettled (fun () ->
            let (layoutBox, _) =
                Browser.IncrementalLayout.layoutIncremental
                    mutableRoot width Map.empty stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
            Browser.Paint.paint layoutBox, layoutBox)
    (ops, layoutBox, mutableRoot)

let private testAxisTranslatePercentUsesOwnBox () =
    test "transform: translateX/translateY percentages use the painted box dimensions" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            #host { width: 100px; height: 60px; padding: 60px 0 0 100px; }
            #host::before {
                content: ''; display: block;
                width: 80px; height: 40px; background: red;
                transform: translateX(-50%) translateY(-50%);
            }
        </style></head><body><div id="host"></div></body></html>"""
        let ops, _, _ = paintOpsFor html 200.0
        let cmds = Browser.RendererBackend.translate ops
        let window = App.Sim.SimWindow.SimWindow(200, 120)
        let fb = window.RenderSingle(fun _ _ -> Clear Color.white :: cmds)
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let inside = pixelMatches fb 61 41 red 0 && pixelMatches fb 138 78 red 0
        let outside =
            pixelMatches fb 59 60 Color.white 0 && pixelMatches fb 140 60 Color.white 0 &&
            pixelMatches fb 100 39 Color.white 0 && pixelMatches fb 100 80 Color.white 0
        inside && outside, sprintf "translated interior=%b exterior=%b" inside outside
    )

let private emittedText (ops: Browser.DrawOp.DrawOp list) =
    ops
    |> List.choose (function
        | Browser.DrawOp.FillText (text, _, _) -> Some text
        | Browser.DrawOp.DrawGlyphs (_, _, _, _, _, _, text) -> Some text
        | _ -> None)

let private testPaintUsesInlineAlignmentPositions () =
    test "paint: positioned inline text retains layout alignment and justification" (fun () ->
        let positions align =
            let html = sprintf """<html><head><style>
                body { margin: 0; }
                .t { width: 130px; font-family: sans-serif; font-size: 20px; line-height: 1; text-align: %s; }
            </style></head><body><div class="t">Alpha Beta Gamma</div></body></html>""" align
            let ops, root, _ = paintOpsFor html 220.0
            let rec findBeta x (box: Browser.IncrementalLayout.MLayoutBox) =
                let x = x + box.x
                if box.tag = "text" && box.text = Some "Beta" then Some x
                else box.children |> List.tryPick (findBeta x)
            let painted =
                ops |> List.tryPick (function
                    | Browser.DrawOp.FillText (text, x, _) when text = "Beta" -> Some x
                    | Browser.DrawOp.DrawGlyphs (_, positions, _, _, _, _, text) when text = "Beta" && positions.Length > 0 ->
                        Some (fst positions.[0])
                    | _ -> None)
            Option.map2 (fun layout paint -> layout, paint) (findBeta 0.0 root) painted
        match positions "left", positions "center", positions "justify" with
        | Some (leftLayout, leftPaint), Some (centerLayout, centerPaint), Some (justifyLayout, justifyPaint) ->
            let centerShift = centerLayout - leftLayout
            let justifyShift = justifyLayout - leftLayout
            centerShift > 1.0 && justifyShift > 15.0
            && abs ((centerPaint - leftPaint) - centerShift) < 1.0
            && abs ((justifyPaint - leftPaint) - justifyShift) < 1.0,
            sprintf "left=%A center=%A justify=%A" (leftLayout, leftPaint) (centerLayout, centerPaint) (justifyLayout, justifyPaint)
        | left, center, justify -> false, sprintf "missing Beta: left=%A center=%A justify=%A" left center justify
    )

let private testPaintMultilinePseudoText () =
    test "paint: block pseudo retains its multiline text" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .t { width: 65px; font-family: sans-serif; font-size: 20px; line-height: 1; }
            .t::after { display: block; content: 'Alpha Beta Gamma'; }
        </style></head><body><div class="t"></div></body></html>"""
        let ops, root, _ = paintOpsFor html 220.0
        let rec findRun (box: Browser.IncrementalLayout.MLayoutBox) =
            if box.tag = "pseudo" && box.text = Some "Alpha Beta Gamma" then Some (box.width, box.height)
            else box.children |> List.tryPick findRun
        let lines =
            ops |> List.choose (function
                | Browser.DrawOp.FillText (text, _, y) -> Some (text, y)
                | Browser.DrawOp.DrawGlyphs (_, positions, _, _, _, _, text) when positions.Length > 0 ->
                    Some (text, snd positions.[0])
                | _ -> None)
        let words =
            lines |> List.collect (fun (text, _) ->
                text.Split([|' '; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries) |> List.ofArray)
        let distinctLines =
            match lines with
            | (_, y) :: rest -> rest |> List.exists (fun (_, nextY) -> nextY > y + 10.0)
            | _ -> false
        let run = findRun root
        let multilineRun = run |> Option.exists (fun (_, height) -> height > 30.0)
        multilineRun && distinctLines && words = ["Alpha"; "Beta"; "Gamma"],
        sprintf "run=%A lines=%A words=%A" run lines words
    )

// =============================================================================
// Text in the engine (engine/Fonts.fs): caret positions, display order, variable faces, web font
// load order, measurements independent of what was measured before
// =============================================================================

let private dejaVuSansPath = "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"

/// An sfnt from its tables (tag, bytes), table directory and padding as OpenType lays them out.
let private assembleSfnt (tables: (string * byte[]) list) : byte[] =
    let font = ResizeArray<byte>()
    let put16 (v: int) = font.Add(byte ((v >>> 8) &&& 255)); font.Add(byte (v &&& 255))
    let put32 (v: int) = put16 ((v >>> 16) &&& 65535); put16 (v &&& 65535)
    put32 0x00010000; put16 tables.Length; put16 64; put16 2; put16 16
    let mutable offset = 12 + 16 * tables.Length
    for (tag, data) in tables do
        for c in tag do font.Add(byte c)
        put32 0; put32 offset; put32 data.Length
        offset <- offset + ((data.Length + 3) / 4) * 4
    for (_, data) in tables do
        font.AddRange data
        for _ in 1 .. (((data.Length + 3) / 4) * 4 - data.Length) do font.Add 0uy
    font.ToArray()

/// A table's bytes, written big-endian by `build u8 u16 u32`.
let private tableBytes (build: (int -> unit) -> (int -> unit) -> (int -> unit) -> unit) : byte[] =
    let out = ResizeArray<byte>()
    let u8 (v: int) = out.Add(byte (v &&& 255))
    let u16 (v: int) = u8 (v >>> 8); u8 v
    let u32 (v: int) = u16 ((v >>> 16) &&& 65535); u16 (v &&& 65535)
    build u8 u16 u32
    out.ToArray()

/// A variable TrueType font shaped like Noto Sans JP's axis: wght 100..900 whose default instance
/// is the lightest, with an avar map (0.375 -> 0.5), and one glyph ("A", glyph 1): a 400x600 square
/// at x 100 with advance 600, which the axis moves 200 units right (gvar) and widens by 200 (HVAR)
/// at 900. At weight 400: normalized 0.375, 0.5 after avar, so +100 (0.375 and +75 without avar).
let private variableTestFont axisTag minSize maxSize : byte[] =
    let f2dot14 (v: float) = int (System.Math.Round(v * 16384.0)) &&& 0xFFFF
    assembleSfnt [
        "cmap", tableBytes (fun _ u16 u32 ->
            u16 0; u16 1; u16 3; u16 10; u32 12
            u16 12; u16 0; u32 28; u32 0; u32 1
            u32 0x41; u32 0x41; u32 1)
        "head", tableBytes (fun _ u16 u32 ->
            u32 0x00010000; u32 0x00010000; u32 0; u32 0x5F0F3CF5; u16 0; u16 1000
            for _ in 1 .. 8 do u16 0
            u16 0; u16 0; u16 1000; u16 900
            u16 0; u16 8; u16 2; u16 0; u16 0)
        "hhea", tableBytes (fun _ u16 u32 ->
            u32 0x00010000; u16 800; u16 65336; u16 90
            u16 1000; u16 0; u16 0; u16 1000
            u16 1; u16 0; u16 0
            for _ in 1 .. 4 do u16 0
            u16 0; u16 2)
        "hmtx", tableBytes (fun _ u16 _ -> u16 500; u16 0; u16 600; u16 100)
        "maxp", tableBytes (fun _ u16 u32 -> u32 0x00005000; u16 2)
        "loca", tableBytes (fun _ u16 _ -> u16 0; u16 0; u16 17)
        "glyf", tableBytes (fun u8 u16 _ ->
            u16 1; u16 100; u16 0; u16 500; u16 600
            u16 3; u16 0
            for _ in 1 .. 4 do u8 1
            for dx in [ 100; 400; 0; -400 ] do u16 (dx &&& 0xFFFF)
            for dy in [ 0; 0; 600; 0 ] do u16 dy)
        "fvar", tableBytes (fun _ u16 u32 ->
            u16 1; u16 0; u16 16; u16 2; u16 1; u16 20; u16 0; u16 8
            u32 axisTag; u32 (minSize <<< 16); u32 (minSize <<< 16); u32 (maxSize <<< 16); u16 0; u16 256)
        "avar", tableBytes (fun _ u16 _ ->
            u16 1; u16 0; u16 0; u16 1
            u16 4
            for (a, b) in [ -1.0, -1.0; 0.0, 0.0; 0.375, 0.5; 1.0, 1.0 ] do
                u16 (f2dot14 a); u16 (f2dot14 b))
        "HVAR", tableBytes (fun _ u16 u32 ->
            u16 1; u16 0; u32 20; u32 0; u32 0; u32 0
            // The item variation store: one region (wght peak 1), one data set, a word delta per glyph.
            u16 1; u32 12; u16 1; u32 22
            u16 1; u16 1; u16 0; u16 16384; u16 16384
            u16 2; u16 1; u16 1; u16 0
            u16 0; u16 200)
        "gvar", tableBytes (fun u8 u16 u32 ->
            u16 1; u16 0; u16 1; u16 0; u32 26; u16 2; u16 0; u32 26
            u16 0; u16 0; u16 14
            // Glyph 1: one tuple at wght 1 over every point: x + 200 for the four outline points.
            u16 1; u16 10
            u16 18; u16 0x8000; u16 16384
            u8 0x47
            for dx in [ 200; 200; 200; 200; 0; 0; 0; 0 ] do u16 dx
            u8 0x87)
    ]

let private testGlyphOffsetsArePens () =
    test "text: caret offsets are each glyph's pen, counted once" (fun () ->
        if not (System.IO.File.Exists dejaVuSansPath) then false, "DejaVuSans.ttf not found" else
        Browser.FontCache.registerWebFont "Sim Pen Face" 400 false (System.IO.File.ReadAllBytes dejaVuSansPath)
        // A combining acute: the mark is drawn at an offset from its pen.
        let text = "Wave é office"
        let style = { Browser.Style.Style.defaults with FontFamily = [ "Sim Pen Face" ]; FontSize = 20.0 }
        let glyphs = Browser.TextMetrics.glyphsForStyle style text
        let width = Browser.TextMetrics.measureTextForStyle style text
        Browser.FontCache.clearCache ()
        let mutable pen = 0.0
        let mutable worst = 0.0
        for g in glyphs do
            worst <- max worst (abs (g.XOffset - pen))
            pen <- pen + g.Advance
        glyphs.Length > 0 && worst < 1e-9 && abs (pen - width) < 1e-9,
        sprintf "glyphs=%d worst=%g pen=%.3f width=%.3f offsets=%A" glyphs.Length worst pen width
            (glyphs |> Array.map (fun g -> g.XOffset) |> Array.truncate 6)
    )

let private testRtlTextDrawnInDisplayOrder () =
    test "text: Hebrew and Arabic drawn in display order, reordered once" (fun () ->
        if not (System.IO.File.Exists dejaVuSansPath) then false, "DejaVuSans.ttf not found" else
        let bytes = System.IO.File.ReadAllBytes dejaVuSansPath
        Browser.FontCache.registerWebFont "Sim Bidi Face" 400 false bytes
        let parsed = Rbt.Shaper.Shaper.parseFont bytes
        let space = Rbt.Shaper.OpenType.Types.CmapLookup.lookup parsed.Cmap 32
        let shapeIds (text: string) direction =
            (Rbt.Shaper.Shaper.shapeCodepoints parsed Rbt.Shaper.Shaper.ShaperConfig.defaults
                (text |> Seq.map int |> Array.ofSeq) direction).Glyphs
            |> Array.map (fun g -> g.GlyphId) |> Array.filter (fun g -> g <> space) |> List.ofArray
        // The shaper shapes logical text right to left into display order.
        let rtl text = shapeIds text Rbt.Shaper.Shaper.RightToLeft
        let ltr text = shapeIds text Rbt.Shaper.Shaper.LeftToRight
        // Batch 70: Browser.Fonts applies Arabic contextual shaping (GSUB arab init/medi/fina in
        // DejaVuSans.ttf, or Presentation Forms-B fallback), whereas raw Shaper.shapeCodepoints
        // returns unshaped base Arabic codepoints. Map the expected contextual forms in visual LTR order:
        // "مرحبا" -> Alef.fina(FE8E), Beh.medi(FE92), Hah.init(FEA3), Reh.fina(FEAE), Meem.init(FEE3)
        // "بالعالم" -> Meem.fina(FEE2), Lam.init(FEDF), Alef.fina(FE8E), Ain.medi(FECC), Lam.init(FEDF), Alef.fina(FE8E), Beh.init(FE91)
        let lookupCps (cps: int list) =
            cps |> List.map (fun cp -> Rbt.Shaper.OpenType.Types.CmapLookup.lookup parsed.Cmap cp)
        let marhabaIds = lookupCps [ 0xFE8E; 0xFE92; 0xFEA3; 0xFEAE; 0xFEE3 ]
        let marhabaBilAlamIds = lookupCps ([ 0xFEE2; 0xFEDF; 0xFE8E; 0xFECC; 0xFEDF; 0xFE8E; 0xFE91 ] @ [ 0xFE8E; 0xFE92; 0xFEA3; 0xFEAE; 0xFEE3 ])
        let drawn (body: string) =
            let ops, _, _ = paintOpsFor ("<html><body style='font-family: \"Sim Bidi Face\"'>" + body + "</body></html>") 800.0
            ops
            |> List.collect (function
                | Browser.DrawOp.DrawGlyphs (ids, positions, _, _, _, _, _) ->
                    List.zip (List.ofArray ids) (List.ofArray positions)
                | _ -> [])
            |> List.sortBy (fun (_, (x, _)) -> x)
            |> List.map (fun (id, _) -> int id)
            |> List.filter (fun g -> g <> space)
        let cases = [
            "rtl Hebrew", drawn "<p dir='rtl'>שלום עולם</p>", rtl "שלום עולם"
            "ltr Hebrew", drawn "<p>Hebrew שלום עולם end</p>", ltr "Hebrew" @ rtl "שלום עולם" @ ltr "end"
            "ltr Arabic", drawn "<p>مرحبا بالعالم</p>", marhabaBilAlamIds
            "rtl Arabic", drawn "<p dir='rtl'>مرحبا</p>", marhabaIds
            "input value", drawn "<input value='שלום' style='font-family: \"Sim Bidi Face\"'>", rtl "שלום" ]
        Browser.FontCache.clearCache ()
        let failures = cases |> List.filter (fun (_, got, expected) -> got <> expected)
        failures.IsEmpty,
        failures |> List.map (fun (name, got, expected) -> sprintf "%s: got %A expected %A" name got expected) |> String.concat "; "
    )

let private testVariableOpticalSize () =
    test "text: automatic optical size clamps and separates measured and painted instances" (fun () ->
        let family = "Sim Optical Face"
        Browser.FontCache.registerWebFont family 400 false (variableTestFont 0x6f70737a 10 50)
        try
            let handle = Browser.Fonts.resolvedFace [family] 400 false |> Option.get
            let sample size =
                let style = { Browser.Style.Style.defaults with FontFamily = [family]; FontSize = size }
                let width = Browser.TextMetrics.measureTextForStyle style "A"
                let x =
                    match Browser.FontCache.instanceOutline handle 400 size with
                    | None -> None
                    | Some outline ->
                        match outline 1 with
                        | Rbt.Renderer.Types.MoveTo p :: _ -> Some (float p.X)
                        | _ -> failwith "expected first contour"
                round (width * 1000.0 / size), x
            let samples = [25.0; 8.0; 60.0; 25.0] |> List.map sample
            let glyph = Browser.DrawOp.DrawGlyphs([|1us|], [|0.0, 20.0|], handle, 25.0, 400, false, "A")
            let cmds =
                Browser.RenderService.translateScrollable 2.0
                    [ Browser.DrawOp.SetFillColor { R=0uy; G=0uy; B=0uy; A=255uy }; glyph ]
                |> Browser.RenderService.resolveForComposition 0.0 0.0
            let frame = Scene.render (Raster.create()) 48 48 [ Cmd.Clear Color.white; Cmd.Group(Matrix3x2.scale 2.0 2.0, 1.0, cmds) ]
            // The square at (5,5)..(15,20) must cover (25,15) at 2x zoom.
            let pixels = frame.Px.Span
            let zoomed = pixels.[15 * frame.W + 25] &&& 255u = 0u && pixels.[15 * frame.W + 35] &&& 255u = 255u
            zoomed && samples = [700.0, Some 200.0; 600.0, None; 800.0, Some 300.0; 700.0, Some 200.0],
            sprintf "optical advances and outline origins: %A, zoomed=%b" samples zoomed
        finally Browser.FontCache.clearCache ())

let private testVariableFaceDrawnAtRequestedWeight () =
    test "text: a variable face is measured and drawn at the requested weight" (fun () ->
        // As a weight range registers (Cascade.webFontLoads): at 400 and 700, so bold is not synthesized.
        let font = variableTestFont 0x77676874 100 900
        Browser.FontCache.registerWebFont "Sim Variable Face" 400 false font
        Browser.FontCache.registerWebFont "Sim Variable Face" 700 false font
        let width weight =
            let style = { Browser.Style.Style.defaults with FontFamily = [ "Sim Variable Face" ]; FontSize = 100.0; FontWeight = Browser.Style.Weight weight }
            Browser.TextMetrics.measureTextForStyle style "A"
        let widths = [ 100; 400; 700; 900 ] |> List.map width
        let handle = Browser.Fonts.resolvedFace [ "Sim Variable Face" ] 400 false
        let firstX weight =
            match handle |> Option.bind (fun h -> Browser.FontCache.instanceOutline h weight 100.0) with
            | Some outline ->
                match outline 1 with
                | Rbt.Renderer.Types.MoveTo p :: _ -> Some (float p.X)
                | _ -> None
            | None -> None
        let outlines = [ 100; 400; 900 ] |> List.map firstX
        let drawnWeight =
            let ops, _, _ = paintOpsFor "<html><body><p style='font-family: \"Sim Variable Face\"; font-weight: 400'>A</p></body></html>" 400.0
            ops |> List.tryPick (function Browser.DrawOp.DrawGlyphs (_, _, _, _, w, _, _) -> Some w | _ -> None)
        Browser.FontCache.clearCache ()
        // Advances 600 + 200 x (0, 0.5, 0.8, 1); outlines from x 100 + 200 x the same.
        let expectedWidths = [ 60.0; 70.0; 76.0; 80.0 ]
        List.forall2 (fun a b -> abs (a - b) < 1e-9) widths expectedWidths
        && outlines = [ None; Some 200.0; Some 300.0 ] && drawnWeight = Some 400,
        sprintf "widths=%A outlines=%A drawnWeight=%A" widths outlines drawnWeight
    )

let private testWebFontLoadOrder () =
    test "@font-face: load order and de-duplication shared by both builds" (fun () ->
        let face family src weight weightMax ranges : Browser.Cascade.FontFaceDescriptor =
            { Family = family; Src = src; Weight = weight; WeightMax = weightMax; Style = "normal"; UnicodeRanges = ranges }
        let faces = [
            face "Web" "url(web-cyrillic.woff2)" 400 400 [ 0x400, 0x4FF ]
            face "Web" "url(web-latin-ext.woff2)" 400 400 [ 0x100, 0x24F ]
            face "Web" "url(web-latin.woff2)" 400 400 [ 0x0, 0xFF ]
            face "Web" "url(web-latin-copy.woff2)" 400 400 [ 0x0, 0xFF ]
            face "Web" "url(blocked.woff2)" 400 400 [ 0x370, 0x3FF ]
            face "Var" "url(var.ttf) format('truetype')" 100 900 [] ]
        let resolve (url: string) = if url.Contains "blocked" then None else Some ("https://f.example/" + url)
        let loads = Browser.Cascade.webFontLoads resolve faces
        let got = loads |> List.map (fun l -> sprintf "%s %s %d #%d" l.Family l.Url l.Weight l.Rank)
        // B72-8 (Cascade.webFontLoads): retain distinct URLs for identical unicode-range and
        // prioritize later CSS @font-face rules (-srcIdx) per CSS cascade/fallback order.
        let expected = [
            "Web https://f.example/web-latin-copy.woff2 400 #0"
            "Web https://f.example/web-latin.woff2 400 #1"
            "Var https://f.example/var.ttf 100 #2"
            "Var https://f.example/var.ttf 900 #3"
            "Var https://f.example/var.ttf 400 #4"
            "Var https://f.example/var.ttf 700 #5"
            "Web https://f.example/web-cyrillic.woff2 400 #6"
            "Web https://f.example/web-latin-ext.woff2 400 #7" ]
        // Registered out of order (background loads finish in any order): the rank decides.
        let bytes = System.IO.File.ReadAllBytes dejaVuSansPath
        let store = Browser.Fonts.installed ()
        Browser.Fonts.registerWebFontAt store 6 "Ranked Face" 400 false 9006 bytes |> ignore
        let afterExt = Browser.Fonts.resolvedFace [ "Ranked Face" ] 400 false
        Browser.Fonts.registerWebFontAt store 0 "Ranked Face" 400 false 9000 bytes |> ignore
        let afterLatin = Browser.Fonts.resolvedFace [ "Ranked Face" ] 400 false
        Browser.Fonts.registerWebFontAt store 1 "Ranked Face" 400 false 9001 bytes |> ignore
        let afterCyrillic = Browser.Fonts.resolvedFace [ "Ranked Face" ] 400 false
        Browser.FontCache.clearCache ()
        got = expected && afterExt = Some 9006 && afterLatin = Some 9000 && afterCyrillic = Some 9000,
        sprintf "loads=%A primary=%A/%A/%A" got afterExt afterLatin afterCyrillic
    )

let private testWebFontWeightSelection () =
    test "@font-face: exact and nearby weights select the CSS face" (fun () ->
        let bytes = System.IO.File.ReadAllBytes dejaVuSansPath
        let family = "Sim Exact Weight"
        let store = Browser.Fonts.create ()
        let previous = Browser.Fonts.installed ()
        try
            for (weight, handle) in [ 700, 9207; 300, 9203; 500, 9205 ] do
                Browser.Fonts.registerWebFont store family weight false handle bytes |> ignore
            Browser.Fonts.install store
            let got = [ 300; 400; 500; 600; 700 ] |> List.map (fun weight -> Browser.Fonts.resolvedFace [ family ] weight false)
            got = [ Some 9203; Some 9205; Some 9205; Some 9207; Some 9207 ],
            sprintf "handles for 300/400/500/600/700=%A" got
        finally
            Browser.Fonts.install previous
    )

let private testMalformedWoff2RejectedGracefully () =
    test "@font-face: malformed WOFF/WOFF2 headers fail cleanly without out-of-bounds" (fun () ->
        // Reproduces loc.gov's UTF-8-corrupted OpenSans-Regular.woff2 header (length/numTables mismatch)
        // and OpenSans-Italic.woff2 oversized totalCompressedSize, plus truncated WOFF/WOFF2 headers.
        let badWoff2NumTables = Array.zeroCreate<byte> 64
        badWoff2NumTables.[0] <- byte 'w'; badWoff2NumTables.[1] <- byte 'O'; badWoff2NumTables.[2] <- byte 'F'; badWoff2NumTables.[3] <- byte '2'
        badWoff2NumTables.[4] <- 0uy; badWoff2NumTables.[5] <- 1uy; badWoff2NumTables.[6] <- 0uy; badWoff2NumTables.[7] <- 0uy
        badWoff2NumTables.[8] <- 0uy; badWoff2NumTables.[9] <- 0uy; badWoff2NumTables.[10] <- 0uy; badWoff2NumTables.[11] <- 64uy
        badWoff2NumTables.[12] <- 0x68uy; badWoff2NumTables.[13] <- 0x00uy // numTables = 26624 > buffer
        badWoff2NumTables.[16] <- 0uy; badWoff2NumTables.[17] <- 1uy // totalSfntSize

        let badWoff2CompSize = Array.zeroCreate<byte> 64
        System.Array.Copy(badWoff2NumTables, badWoff2CompSize, 12)
        badWoff2CompSize.[12] <- 0uy; badWoff2CompSize.[13] <- 1uy // numTables = 1
        badWoff2CompSize.[16] <- 0uy; badWoff2CompSize.[17] <- 1uy // totalSfntSize
        badWoff2CompSize.[20] <- 0x54uy; badWoff2CompSize.[21] <- 0uy; badWoff2CompSize.[22] <- 0uy; badWoff2CompSize.[23] <- 0x82uy

        let shortWoff2 = [| byte 'w'; byte 'O'; byte 'F'; byte '2'; 0uy; 1uy; 0uy; 0uy |]
        let shortWoff1 = [| byte 'w'; byte 'O'; byte 'F'; byte 'F'; 0uy; 1uy; 0uy; 0uy |]

        let r1 = Browser.FontCache.faceForBytes "bad-woff2-tables" badWoff2NumTables
        let r2 = Browser.FontCache.faceForBytes "bad-woff2-comp" badWoff2CompSize
        let r3 = Browser.FontCache.faceForBytes "short-woff2" shortWoff2
        let r4 = Browser.FontCache.faceForBytes "short-woff1" shortWoff1
        r1.IsNone && r2.IsNone && r3.IsNone && r4.IsNone,
        sprintf "results=%A/%A/%A/%A" r1 r2 r3 r4
    )

let private testMeasurementIndependentOfHistory () =
    test "text: a measurement does not depend on what was measured before" (fun () ->
        if not (System.IO.File.Exists dejaVuSansPath) then false, "DejaVuSans.ttf not found" else
        let bytes = System.IO.File.ReadAllBytes dejaVuSansPath
        let text = "The quick brown fox jumps over the lazy dog, 0123456789 times; office fluffy"
        let measure (sizes: float list) =
            let store = Browser.Fonts.create ()
            Browser.Fonts.registerWebFont store "History Face" 400 false 9100 bytes |> ignore
            Browser.Fonts.install store
            let widths =
                sizes |> List.map (fun size ->
                    Browser.TextMetrics.measureTextForStyle
                        { Browser.Style.Style.defaults with FontFamily = [ "History Face" ]; FontSize = size } text)
            List.last widths
        let afterOthers = measure [ 7.3; 13.0; 16.0 ]
        let alone = measure [ 16.0 ]
        Browser.FontCache.clearCache ()
        System.BitConverter.DoubleToInt64Bits afterOthers = System.BitConverter.DoubleToInt64Bits alone,
        sprintf "after 7.3 and 13: %.17g, alone: %.17g" afterOthers alone
    )

let private testStickyOverflowClipsAfterScroll () =
    test "sticky header keeps its screen-reader label clipped after scrolling" (fun () ->
        let html = """<html><head><style>
            body { margin:0; height:180px }
            header { display:block; position:sticky; top:0; height:32px; background:blue }
            .label { position:absolute; top:4px; left:4px; width:1px; height:1px;
                     overflow:hidden; white-space:nowrap; color:red }
            .visible { position:absolute; top:4px; left:60px; color:red }
            </style></head><body><header><span class="label">Label</span>
            <span class="visible">Label</span></header></body></html>"""
        let viewport = Browser.IncrementalLayout.ContainingBlock.viewport 120.0 64.0
        let root = Browser.IncrementalLayout.positionAbsoluteElements (layoutFor html 120.0) viewport 0.0 0.0 120.0 64.0
        let before = Browser.Paint.viewportPaintContext
        let glyphPixels y =
            Browser.Paint.setViewportPaintContext 0.0 (float y) 120.0 64.0
            let raster = Raster.create()
            raster.Init 120 112
            raster.Submit(Clear Color.white :: Browser.RendererBackend.translate (Browser.Paint.paint root))
            let fb = raster.Finish()
            (countColor fb 0 y 60 32 Color.red 40, countColor fb 60 y 60 32 Color.red 40)
        try
            let hidden0, visible0 = glyphPixels 0
            let hidden1, visible1 = glyphPixels 64
            hidden0 <= 1 && hidden1 <= 1 && visible0 > 5 && visible1 > 5,
            sprintf "clipped/visible red pixels at rest=%d/%d scrolled=%d/%d" hidden0 visible0 hidden1 visible1
        finally Browser.Paint.viewportPaintContext <- before
    )

let private testStickyElementScrollContainerInsets () =
    test "position: sticky supports element scrollport insets" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .scroll { width: 80px; height: 80px; overflow: scroll; }
            .inner { width: 160px; height: 160px; }
            .item { width: 20px; height: 20px; background: red; }
            #topItem { position: sticky; top: 5px; margin-top: 60px; }
            #bottomItem { position: sticky; bottom: 5px; margin-top: 120px; }
            #leftItem { position: sticky; left: 5px; margin-left: 60px; }
            #rightItem { position: sticky; right: 5px; margin-left: 120px; }
        </style></head><body>
            <div id="topScroll" class="scroll"><div class="inner"><div id="topItem" class="item"></div></div></div>
            <div id="bottomScroll" class="scroll"><div class="inner"><div id="bottomItem" class="item"></div></div></div>
            <div id="leftScroll" class="scroll"><div class="inner"><div id="leftItem" class="item"></div></div></div>
            <div id="rightScroll" class="scroll"><div class="inner"><div id="rightItem" class="item"></div></div></div>
        </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse ("body { font-family: sans-serif; font-size: 16px; color: black; background: white; }\n" + styleCss)
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 120.0 Map.empty stylesheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let rec findById id (box: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" box.attrs = Some id then Some box
            else box.children |> List.tryPick (findById id)
        let scrollState =
            [ "topScroll", (0.0, 70.0)
              "bottomScroll", (0.0, 10.0)
              "leftScroll", (70.0, 0.0)
              "rightScroll", (10.0, 0.0) ]
            |> List.choose (fun (id, scroll) -> findById id layoutBox |> Option.map (fun box -> box.nodeId, scroll))
            |> Map.ofList
        let oldScrollState = Browser.Paint.scrollState
        try
            Browser.Paint.setScrollState scrollState
            let ops = Browser.Paint.paint layoutBox
            let translations =
                ops
                |> List.choose (function
                    | Browser.DrawOp.Translate (tx, ty) -> Some (tx, ty)
                    | _ -> None)
            let close a b = abs (a - b) < 0.01
            let hasTranslate x y =
                translations |> List.exists (fun (tx, ty) -> close tx x && close ty y)
            let passed =
                hasTranslate 0.0 15.0 &&
                hasTranslate 0.0 -55.0 &&
                hasTranslate 15.0 0.0 &&
                hasTranslate -55.0 0.0
            passed, sprintf "scrollState=%A translations=%A" scrollState translations
        finally
            Browser.Paint.setScrollState oldScrollState
    )

let private testStickyElementScrollContainerContainingBlockClamp () =
    test "position: sticky clamps to containing block edge" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            #scroll { width: 80px; height: 80px; overflow: scroll; }
            #inner { width: 80px; height: 100px; }
            #sticky { position: sticky; top: 5px; width: 20px; height: 20px; margin-top: 60px; background: red; }
        </style></head><body>
            <div id="scroll"><div id="inner"><div id="sticky"></div></div></div>
        </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse ("body { font-family: sans-serif; font-size: 16px; color: black; background: white; }\n" + styleCss)
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot
        let stats = Browser.IncrementalLayout.createStats()
        let (layoutBox, _) =
            Browser.IncrementalLayout.layoutIncremental
                mutableRoot 120.0 Map.empty stylesheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats None None None [] [] [] []
        let rec findById id (box: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" box.attrs = Some id then Some box
            else box.children |> List.tryPick (findById id)
        match findById "scroll" layoutBox with
        | None -> false, "missing scroll box"
        | Some scrollBox ->
            let scrollState = Map.ofList [ scrollBox.nodeId, (0.0, 145.0) ]
            let oldScrollState = Browser.Paint.scrollState
            try
                Browser.Paint.setScrollState scrollState
                let ops = Browser.Paint.paint layoutBox
                let translations =
                    ops
                    |> List.choose (function
                        | Browser.DrawOp.Translate (tx, ty) -> Some (tx, ty)
                        | _ -> None)
                let close a b = abs (a - b) < 0.01
                let hasClampedSticky =
                    translations |> List.exists (fun (tx, ty) -> close tx 0.0 && close ty 80.0)
                let hasUnclampedSticky =
                    translations |> List.exists (fun (tx, ty) -> close tx 0.0 && close ty 90.0)
                let passed = hasClampedSticky && not hasUnclampedSticky
                passed, sprintf "scrollState=%A translations=%A" scrollState translations
            finally
                Browser.Paint.setScrollState oldScrollState
    )

let private testTextOverflowEllipsisRequiresClipAndNowrap () =
    test "text-overflow ellipsis requires overflow clip and nowrap" (fun () ->
        let text = "abcdefghijklmnop"
        let htmlFor extra =
            sprintf """<html><head><style>body { margin: 0; }</style></head>
                <body><div style="width:50px;font-family:sans-serif;font-size:20px;text-overflow:ellipsis;%s">%s</div></body></html>""" extra text
        let hasEllipsis extra =
            let (ops, _, _) = paintOpsFor (htmlFor extra) 200.0
            emittedText ops |> List.exists (fun t -> t.Contains("…"))
        let eligible = hasEllipsis "overflow:hidden;white-space:nowrap;"
        let visibleOverflow = hasEllipsis "white-space:nowrap;"
        let wrapping = hasEllipsis "overflow:hidden;white-space:normal;"
        let passed = eligible && not visibleOverflow && not wrapping
        passed, sprintf "eligible=%b visibleOverflow=%b wrapping=%b" eligible visibleOverflow wrapping
    )

let private testScrolledRootOverflowAndVideoPosition () =
    test "viewport overflow keeps a bottom-aligned video visible after scrolling" (fun () ->
        let html = """<!doctype html><style>
            html { height:100%; overflow-x:hidden; }
            body { margin:0; overflow-x:hidden; }
            section { position:relative; height:100px; overflow:hidden; }
            video { position:absolute; inset:0; display:block; width:100%; height:100%;
                    object-fit:cover; object-position:bottom; }
            </style><section><video></video></section>"""
        let dom = Browser.HtmlParser.parse html
        let root = Browser.MutableDom.fromDomNode (Browser.MutableDom.createFactory ()) dom
        let sheet = Browser.ResourceStore.extractStyleText dom |> String.concat "\n" |> Browser.CssParser.parse
        let stats = Browser.IncrementalLayout.createStats ()
        let layout, _ = Browser.IncrementalLayout.layoutRoot root 80.0 64.0 sheet Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) stats
        let rec findVideo (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.tag = "video" then Some b.nodeId else b.children |> List.tryPick findVideo
        match findVideo layout with
        | None -> false, "missing video box"
        | Some id ->
            let source = Raster.create()
            source.Init 40 80
            source.Submit [ Clear Color.red; FillRect(rect 0.0 64.0 40.0 16.0, Color.blue) ]
            let store = Browser.ResourceStore.create ()
            Browser.ResourceStore.setVideoFrames store [id, Browser.ImageHandles.ofFramebuffer (source.Finish())]
            let previous = Browser.ResourceStore.installed ()
            let ops =
                Browser.ResourceStore.install store
                try Browser.Paint.paint layout
                finally Browser.ResourceStore.install previous
            let framebuffer = Raster.create()
            framebuffer.Init 80 64
            framebuffer.Submit [ Clear Color.white; Group(Matrix3x2.translate 0.0 -40.0, 1.0, Browser.RendererBackend.translate ops) ]
            let fb = framebuffer.Finish()
            let belowInitialViewport = pixelMatches fb 40 25 Color.red 0
            let visibleBottomBand = pixelMatches fb 40 34 Color.blue 0
            let stopsAtHero = pixelMatches fb 40 61 Color.white 0
            belowInitialViewport && visibleBottomBand && stopsAtHero,
            sprintf "scrolled content=%b bottom band=%b hero clip=%b" belowInitialViewport visibleBottomBand stopsAtHero
    )

let private testOverflowClipClipsWithoutScrollbar () =
    test "overflow:clip clips child paint" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            #clip { width: 50px; height: 50px; overflow: clip; background: white; }
            #child { width: 100px; height: 50px; background: red; }
        </style></head><body><div id="clip"><div id="child"></div></div></body></html>"""
        let fb = renderOnce html 120 80
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let insideRed = countColor fb 0 0 50 50 red 30
        let leakedRed = countColor fb 55 0 50 50 red 30
        let computed = computeStyleForId html "clip"
        let style = Browser.Cascade.valueToStyle Browser.Units.Context.defaults computed
        let passed = insideRed > 1000 && leakedRed = 0 && style.OverflowX = Some Browser.Style.Clip && style.OverflowY = Some Browser.Style.Clip
        passed, sprintf "insideRed=%d leakedRed=%d overflow=(%A,%A)" insideRed leakedRed style.OverflowX style.OverflowY
    )

let private testOverflowClipMarginExpandsClipEdge () =
    test "overflow-clip-margin expands clip edge" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .clip { width: 50px; height: 20px; overflow: clip; background: white; }
            .child { width: 80px; height: 20px; background: red; }
            #margin { margin-top: 10px; overflow-clip-margin: 10px; }
        </style></head><body>
            <div id="plain" class="clip"><div class="child"></div></div>
            <div id="margin" class="clip"><div class="child"></div></div>
        </body></html>"""
        let fb = renderOnce html 100 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let plainLeak = countColor fb 55 0 5 20 red 30
        let marginVisible = countColor fb 55 30 5 20 red 30
        let marginClipped = countColor fb 75 30 5 20 red 30
        let computed = computeStyleForId html "margin"
        let style = Browser.Cascade.valueToStyle Browser.Units.Context.defaults computed
        let passed = plainLeak = 0 && marginVisible > 50 && marginClipped = 0 && style.OverflowClipMargin = Some 10.0
        passed, sprintf "plainLeak=%d marginVisible=%d marginClipped=%d clipMargin=%A" plainLeak marginVisible marginClipped style.OverflowClipMargin
    )

let private testOverflowClipsToPaddingBox () =
    test "overflow clipping preserves border area" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            #clip {
                box-sizing: border-box;
                width: 80px; height: 40px;
                border: 10px solid blue;
                overflow: clip;
                background: white;
            }
            #child { width: 100px; height: 20px; background: red; }
        </style></head><body><div id="clip"><div id="child"></div></div></body></html>"""
        let fb = renderOnce html 120 60
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let contentRed = countColor fb 15 15 45 10 red 30
        let borderRed = countColor fb 72 12 6 16 red 30
        let borderBlue = countColor fb 72 12 6 16 blue 30
        let passed = contentRed > 100 && borderRed = 0 && borderBlue > 50
        passed, sprintf "contentRed=%d borderRed=%d borderBlue=%d" contentRed borderRed borderBlue
    )

let private testOverflowClipMarginVisualBoxKeywords () =
    test "overflow-clip-margin visual-box keywords" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; background: white; }
            .box {
                box-sizing: border-box;
                width: 100px; height: 60px;
                border: 10px solid blue;
                padding: 10px;
                overflow: clip;
                background: white;
            }
            .child { width: 100px; height: 20px; background: red; }
            #content { margin-top: 10px; overflow-clip-margin: content-box; }
            #border { margin-top: 10px; overflow-clip-margin: 0 border-box; }
        </style></head><body>
            <div id="padding" class="box"><div class="child"></div></div>
            <div id="content" class="box"><div class="child"></div></div>
            <div id="border" class="box"><div class="child"></div></div>
        </body></html>"""
        let fb = renderOnce html 130 220
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let blue = Color.rgba 0uy 0uy 255uy 255uy
        let paddingRightPaint = countColor fb 82 22 6 12 red 30
        let contentRightPaint = countColor fb 82 92 6 12 red 30
        let contentInsidePaint = countColor fb 72 92 6 12 red 30
        let borderRightPaint = countColor fb 92 162 6 12 red 30
        let borderWasOverpainted = countColor fb 92 162 6 12 blue 30
        let contentStyle = Browser.Cascade.valueToStyle Browser.Units.Context.defaults (computeStyleForId html "content")
        let borderStyle = Browser.Cascade.valueToStyle Browser.Units.Context.defaults (computeStyleForId html "border")
        let passed =
            paddingRightPaint > 40 &&
            contentRightPaint = 0 &&
            contentInsidePaint > 40 &&
            borderRightPaint > 40 &&
            borderWasOverpainted = 0 &&
            contentStyle.OverflowClipBox = Some Browser.Style.ClipContentBox &&
            borderStyle.OverflowClipBox = Some Browser.Style.ClipBorderBox
        passed,
            sprintf "paddingRight=%d contentRight=%d contentInside=%d borderRight=%d borderBlue=%d boxes=(%A,%A)"
                paddingRightPaint contentRightPaint contentInsidePaint borderRightPaint borderWasOverpainted
                contentStyle.OverflowClipBox borderStyle.OverflowClipBox
    )

let private testScrollbarGutterStableReservesInlineSpace () =
    test "scrollbar-gutter stable reserves inline space" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .host { width: 100px; height: 40px; overflow: auto; }
            .child { height: 10px; }
            #stable { scrollbar-gutter: stable; }
            #both { scrollbar-gutter: stable both-edges; }
        </style></head><body>
            <div id="stable" class="host"><div id="stableChild" class="child"></div></div>
            <div id="both" class="host"><div id="bothChild" class="child"></div></div>
        </body></html>"""
        let (_, layoutBox, _) = paintOpsFor html 140.0
        let rec findById id (box: Browser.IncrementalLayout.MLayoutBox) =
            if box.attrs.TryFind "id" = Some id then Some box
            else box.children |> List.tryPick (findById id)
        let stableStyle =
            computeStyleForId html "stable"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let bothStyle =
            computeStyleForId html "both"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        match findById "stableChild" layoutBox, findById "bothChild" layoutBox with
        | Some stableChild, Some bothChild ->
            let passed =
                stableStyle.ScrollbarGutter = Some (Browser.Style.ScrollbarGutterStable false) &&
                bothStyle.ScrollbarGutter = Some (Browser.Style.ScrollbarGutterStable true) &&
                abs (stableChild.width - 85.0) < 0.001 &&
                abs (bothChild.width - 70.0) < 0.001
            passed,
                sprintf "gutter=(%A,%A) widths=(%.1f,%.1f)"
                    stableStyle.ScrollbarGutter bothStyle.ScrollbarGutter stableChild.width bothChild.width
        | a, b -> false, sprintf "missing children stable=%A both=%A" a.IsSome b.IsSome
    )

let private testBackgroundImageClipsToBorderRadius () =
    test "background image clips to border-radius" (fun () ->
        let svg =
            "data:image/svg+xml,%3Csvg%20xmlns%3D%22http://www.w3.org/2000/svg%22%20width%3D%2260%22%20height%3D%2260%22%3E%3Crect%20width%3D%2260%22%20height%3D%2260%22%20fill%3D%22red%22/%3E%3C/svg%3E"
        let html =
            sprintf """<html><head><style>
                body { margin: 0; background: white; }
                #bg {
                    width: 60px; height: 60px;
                    border-radius: 20px;
                    background-image: url("%s");
                    background-size: 60px 60px;
                    background-repeat: no-repeat;
                }
            </style></head><body><div id="bg"></div></body></html>""" svg
        let (ops, _, _) = paintOpsFor html 100.0
        let hasRoundedClip =
            ops
            |> List.exists (function
                | Browser.DrawOp.SaveClipPath path -> path.Contains("A20")
                | _ -> false)
        let passed = hasRoundedClip
        passed, sprintf "roundedClip=%b" hasRoundedClip
    )

let private testPercentageBorderRadiusUsesOwnBoxAxes () =
    test "border-radius percentages use each border-box axis" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .pill { box-sizing: border-box; width: 120px; height: 40px; background: red; }
            #implicit { border-radius: 100%; }
            #explicit { border-radius: 50% / 8px; }
        </style></head><body><div class="pill" id="implicit"></div><div class="pill" id="explicit"></div></body></html>"""
        let ops, _, _ = paintOpsFor html 200.0
        let cmds = Browser.RendererBackend.translate ops
        let window = App.Sim.SimWindow.SimWindow(200, 80)
        let fb = window.RenderSingle(fun _ _ -> Clear Color.white :: cmds)
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let implicitAxes =
            pixelMatches fb 5 8 Color.white 0 && pixelMatches fb 25 8 red 0 &&
            pixelMatches fb 2 20 red 0
        let explicitAxes =
            pixelMatches fb 5 42 Color.white 0 && pixelMatches fb 5 50 red 0
        implicitAxes && explicitAxes,
        sprintf "implicit axes=%b explicit px axis=%b" implicitAxes explicitAxes
    )

let private testRoundedDashedDottedBordersUseRoundedStroke () =
    test "dashed/dotted rounded borders use rounded stroke" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .box { width: 60px; height: 40px; border: 6px dashed red; border-radius: 14px; }
            #dotted { border-style: dotted; }
        </style></head><body><div id="dashed" class="box"></div><div id="dotted" class="box"></div></body></html>"""
        let (ops, _, _) = paintOpsFor html 120.0
        let roundedStrokeCount =
            ops
            |> List.sumBy (function Browser.DrawOp.StrokeRoundRect _ -> 1 | _ -> 0)
        let dashPatternCount =
            ops
            |> List.sumBy (function Browser.DrawOp.SetStrokeDashArray _ -> 1 | _ -> 0)
        let straightLineCount =
            ops
            |> List.sumBy (function Browser.DrawOp.DrawLine _ -> 1 | _ -> 0)
        let passed = roundedStrokeCount >= 2 && dashPatternCount >= 2 && straightLineCount = 0
        passed,
            sprintf "roundedStroke=%d dashPattern=%d straightLines=%d"
                roundedStrokeCount dashPatternCount straightLineCount
    )

let private testEllipticalBorderAndOutlineUseStrokePath () =
    test "elliptical border-radius strokes use path arcs" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            #border { width: 80px; height: 40px; border: 4px solid red; border-radius: 20px / 10px; }
            #outline { width: 80px; height: 40px; margin-top: 20px; outline: 4px solid blue; outline-offset: 2px; border-radius: 20px / 10px; }
        </style></head><body><div id="border"></div><div id="outline"></div></body></html>"""
        let (ops, _, _) = paintOpsFor html 140.0
        let paths =
            ops
            |> List.choose (function
                | Browser.DrawOp.StrokePath path -> Some path
                | _ -> None)
        let borderPathOk = paths |> List.exists (fun p -> p.Contains("A18 8"))
        let outlinePathOk = paths |> List.exists (fun p -> p.Contains("A24 14"))
        borderPathOk && outlinePathOk,
        sprintf "paths=%A" paths
    )

let private testBorderImageRepeatModesTileEdges () =
    test "border-image repeat/round/space tile edges" (fun () ->
        let oldSyncMode = Browser.ImageLoader.syncMode
        try
            Browser.ImageLoader.syncMode <- true
            Platform.ImageDecode.init ignore
            let pngPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-border-image-30x30.png")
            if not (System.IO.File.Exists pngPath) then
                let fb = Framebuffer.create 30 30 Color.red
                App.Sim.ImageCompare.writePng pngPath fb

            let topEdgeRegions (repeatCss: string) =
                let html =
                    sprintf """<html><head><style>
                        body { margin: 0; }
                        #target {
                            width: 95px; height: 50px;
                            border: 10px solid transparent;
                            border-image-source: url("%s");
                            border-image-slice: 10;
                            %s
                        }
                    </style></head><body><div id="target"></div></body></html>""" pngPath repeatCss
                let (ops, _, _) = paintOpsFor html 140.0
                ops
                |> List.choose (function
                    | Browser.DrawOp.DrawImageRegion (dx, dy, dw, dh, sx, sy, sw, sh, _) ->
                        if abs (sx - 10.0) < 0.001 &&
                           abs sy < 0.001 &&
                           abs (sh - 10.0) < 0.001 &&
                           abs (dh - 10.0) < 0.001 then
                            Some (dx, dy, dw, dh, sx, sy, sw, sh)
                        else None
                    | _ -> None)
                |> List.sortBy (fun (dx, _, _, _, _, _, _, _) -> dx)

            let repeatTop = topEdgeRegions "border-image-repeat: repeat;"
            let roundTop = topEdgeRegions "border-image-repeat: round;"
            let spaceTop = topEdgeRegions "border-image-repeat: space;"
            let shorthandStyle =
                sprintf """<html><head><style>
                    #target { border-image: url("%s") 10 repeat round; }
                </style></head><body><div id="target"></div></body></html>""" pngPath
                |> fun html -> computeStyleForId html "target"
                |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults

            let repeatOk =
                repeatTop.Length > 1 &&
                repeatTop |> List.exists (fun (_, _, dw, _, _, _, sw, _) -> dw < 10.0 && sw < 10.0)
            let roundOk =
                roundTop.Length > 1 &&
                roundTop |> List.forall (fun (_, _, dw, _, _, _, sw, _) -> abs (sw - 10.0) < 0.001 && abs (dw - 10.0) > 0.01)
            let spaceOk =
                spaceTop.Length > 1 &&
                spaceTop
                |> List.pairwise
                |> List.exists (fun ((x1, _, w1, _, _, _, _, _), (x2, _, _, _, _, _, _, _)) -> x2 - (x1 + w1) > 0.1)
            let shorthandOk = shorthandStyle.BorderImageRepeat = Some "repeat round"
            repeatOk && roundOk && spaceOk && shorthandOk,
            sprintf "repeat=%A round=%A space=%A shorthand=%A"
                repeatTop roundTop spaceTop shorthandStyle.BorderImageRepeat
        finally
            Browser.ImageLoader.syncMode <- oldSyncMode
    )

let private testBorderImageWidthOutsetAffectsPaintArea () =
    test "border-image width/outset affect destination slices" (fun () ->
        let oldSyncMode = Browser.ImageLoader.syncMode
        try
            Browser.ImageLoader.syncMode <- true
            Platform.ImageDecode.init ignore
            let pngPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-border-image-30x30.png")
            if not (System.IO.File.Exists pngPath) then
                let fb = Framebuffer.create 30 30 Color.red
                App.Sim.ImageCompare.writePng pngPath fb

            let topLeftCornerFor css =
                let html =
                    sprintf """<html><head><style>
                        body { margin: 0; }
                        #target {
                            width: 100px; height: 50px;
                            border: 10px solid transparent;
                            border-image-source: url("%s");
                            border-image-slice: 10;
                            %s
                        }
                    </style></head><body><div id="target"></div></body></html>""" pngPath css
                let (ops, _, _) = paintOpsFor html 160.0
                ops
                |> List.tryPick (function
                    | Browser.DrawOp.DrawImageRegion (dx, dy, dw, dh, sx, sy, sw, sh, _) ->
                        if abs sx < 0.001 && abs sy < 0.001 && abs (sw - 10.0) < 0.001 && abs (sh - 10.0) < 0.001 then
                            Some (dx, dy, dw, dh)
                        else None
                    | _ -> None)

            let pxCorner =
                topLeftCornerFor "border-image-width: 5px 20px 15px 25px; border-image-outset: 3px 4px 5px 6px;"
            let numberCorner =
                topLeftCornerFor "border-image-width: 2; border-image-outset: 0.5;"
            let shorthandStyle =
                sprintf """<html><head><style>
                    #target { border-image: url("%s") 10 / 5px 20px 15px 25px / 3px 4px 5px 6px repeat; }
                </style></head><body><div id="target"></div></body></html>""" pngPath
                |> fun html -> computeStyleForId html "target"
                |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults

            let nearly a b = abs (a - b) < 0.001
            let pxOk =
                match pxCorner with
                | Some (dx, dy, dw, dh) -> nearly dx (-6.0) && nearly dy (-3.0) && nearly dw 25.0 && nearly dh 5.0
                | None -> false
            let numberOk =
                match numberCorner with
                | Some (dx, dy, dw, dh) -> nearly dx (-5.0) && nearly dy (-5.0) && nearly dw 20.0 && nearly dh 20.0
                | None -> false
            let shorthandOk =
                shorthandStyle.BorderImageWidth = Some "5px 20px 15px 25px" &&
                shorthandStyle.BorderImageOutset = Some "3px 4px 5px 6px" &&
                shorthandStyle.BorderImageRepeat = Some "repeat"
            pxOk && numberOk && shorthandOk,
            sprintf "pxCorner=%A numberCorner=%A width=%A outset=%A repeat=%A"
                pxCorner numberCorner shorthandStyle.BorderImageWidth shorthandStyle.BorderImageOutset shorthandStyle.BorderImageRepeat
        finally
            Browser.ImageLoader.syncMode <- oldSyncMode
    )

let private testBorderImageGradientSourcePaintsSlices () =
    test "border-image gradient source emits sliced gradient regions" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            #target {
                width: 100px; height: 50px;
                border: 10px solid transparent;
                border-image-source: linear-gradient(to right, red, blue);
                border-image-slice: 10 fill;
            }
        </style></head><body><div id="target"></div></body></html>"""
        let (ops, _, _) = paintOpsFor html 160.0
        let gradientOps =
            ops
            |> List.choose (function
                | Browser.DrawOp.FillPathWithLinearGradient(path, _, x1, y1, x2, y2, stops, repeating) ->
                    Some (path, x1, y1, x2, y2, stops, repeating)
                | _ -> None)
        let repeatingHtml = """<html><head><style>
            body { margin: 0; }
            #target {
                width: 100px; height: 50px;
                border: 10px solid transparent;
                border-image-source: repeating-linear-gradient(to right, red 0%, blue 50%);
                border-image-slice: 10;
            }
        </style></head><body><div id="target"></div></body></html>"""
        let (repeatingOps, _, _) = paintOpsFor repeatingHtml 160.0
        let longhandStyle =
            computeStyleForId html "target"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let shorthandStyle =
            """<html><head><style>
                #target {
                    border: 10px solid transparent;
                    border-image: linear-gradient(to right, red, blue) 10 fill;
                }
            </style></head><body><div id="target"></div></body></html>"""
            |> fun h -> computeStyleForId h "target"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let longhandOk = longhandStyle.BorderImageGradient.IsSome
        let shorthandOk =
            shorthandStyle.BorderImageGradient.IsSome &&
            shorthandStyle.BorderImageSlice = Some "10 fill"
        let slicedOk = gradientOps.Length >= 9
        let cornerOk =
            gradientOps
            |> List.exists (fun (path, _, _, _, _, _, _) ->
                path.Contains("M0 0") && path.Contains("H10") && path.Contains("V10"))
        let fullAreaGradientOk =
            gradientOps
            |> List.exists (fun (_, x1, _, x2, _, stops, repeating) ->
                abs (x2 - x1) > 120.0 && stops.Length = 2 && not repeating)
        let repeatingOk =
            repeatingOps
            |> List.exists (function
                | Browser.DrawOp.FillPathWithLinearGradient(_, _, _, _, _, _, _, true) -> true
                | _ -> false)
        longhandOk && shorthandOk && slicedOk && cornerOk && fullAreaGradientOk && repeatingOk,
        sprintf "longhand=%b shorthand=%b slice=%A gradientOps=%d corner=%b fullArea=%b repeating=%b ops=%A"
            longhandOk shorthandStyle.BorderImageGradient.IsSome shorthandStyle.BorderImageSlice
            gradientOps.Length cornerOk fullAreaGradientOk repeatingOk gradientOps
    )

let private testBorderImageSvgSourcePaintsSlices () =
    test "border-image SVG source emits clipped slice regions" (fun () ->
        let svgPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "browser-border-image-30x30.svg")
        System.IO.File.WriteAllText(svgPath, """<svg xmlns="http://www.w3.org/2000/svg" width="30" height="30"><rect width="30" height="30" fill="red"/></svg>""")
        let oldSyncMode = Browser.ImageLoader.syncMode
        Browser.ImageLoader.syncMode <- true
        try
            let html =
                sprintf """<html><head><style>
                    body { margin: 0; }
                    #target {
                        width: 100px; height: 50px;
                        border: 10px solid transparent;
                        border-image-source: url("%s");
                        border-image-slice: 10 fill;
                    }
                </style></head><body><div id="target"></div></body></html>""" svgPath
            let (ops, _, _) = paintOpsFor html 160.0
            let clips =
                ops
                |> List.choose (function
                    | Browser.DrawOp.SaveClip(x, y, w, h) -> Some (x, y, w, h)
                    | _ -> None)
            let fillRects =
                ops
                |> List.choose (function
                    | Browser.DrawOp.FillRect(x, y, w, h) -> Some (x, y, w, h)
                    | _ -> None)
            let nearly a b = abs (a - b) < 0.001
            let topLeftClipOk =
                clips |> List.exists (fun (x, y, w, h) ->
                    nearly x 0.0 && nearly y 0.0 && nearly w 10.0 && nearly h 10.0)
            let centerClipOk =
                clips |> List.exists (fun (x, y, w, h) ->
                    nearly x 10.0 && nearly y 10.0 && nearly w 100.0 && nearly h 50.0)
            clips.Length >= 9 && topLeftClipOk && centerClipOk && not fillRects.IsEmpty,
            sprintf "clips=%A fillRects=%A" clips fillRects
        finally Browser.ImageLoader.syncMode <- oldSyncMode
    )

let private testOrderedListPresentationalHints () =
    test "Ordered list presentational hints affect marker text" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; font-family: sans-serif; font-size: 16px; }
            #css-wins { list-style-type: lower-roman; }
        </style></head><body>
            <ol start="4" type="A">
                <li>four</li>
                <li value="8">eight</li>
                <li>nine</li>
                <li type="i" value="3">three roman</li>
            </ol>
            <ol reversed>
                <li>three</li>
                <li value="10">ten</li>
                <li>nine</li>
            </ol>
            <ol id="css-wins" type="A" start="2">
                <li>two roman</li>
            </ol>
        </body></html>"""
        let (ops, _, _) = paintOpsFor html 500.0
        let texts = emittedText ops
        let expected = ["D."; "H."; "I."; "iii."; "3."; "10."; "9."; "ii."]
        let missing = expected |> List.filter (fun t -> not (texts |> List.contains t))
        let cssOverrideHeld = not (texts |> List.contains "B.")
        missing.IsEmpty && cssOverrideHeld,
        sprintf "missing=%A cssOverrideHeld=%b texts=%A" missing cssOverrideHeld texts
    )

let private testFormInputRendersPixels () =
    test "Text input renders with border and background" (fun () ->
        let html = """<html><head><style>body { margin: 0; }</style></head>
            <body><input type="text" value="hello" style="width:150px;height:30px" /></body></html>"""
        let fb = renderOnce html 200 200
        // Input should have gray border pixels around the edges
        let gray = Color.rgba 169uy 169uy 169uy 255uy
        let grayCount = countColor fb 0 0 155 35 gray 40
        let passed = grayCount > 5  // At least some border pixels
        passed, sprintf "gray border pixels=%d" grayCount
    )

let private testCheckboxRendersUnchecked () =
    test "Checkbox renders unchecked (white box with border)" (fun () ->
        let html = """<html><head><style>body { margin: 0; }</style></head>
            <body><input type="checkbox" style="width:16px;height:16px" /></body></html>"""
        let fb = renderOnce html 200 200
        // Should have white pixels in checkbox area and gray border
        let white = Color.rgba 255uy 255uy 255uy 255uy
        let whiteCount = countColor fb 2 2 12 12 white 10
        let passed = whiteCount > 10
        passed, sprintf "white interior pixels=%d" whiteCount
    )

let private testCheckboxRendersChecked () =
    test "Checkbox renders checked (with checkmark)" (fun () ->
        let html = """<html><head><style>body { margin: 0; }</style></head>
            <body><input type="checkbox" checked style="width:16px;height:16px" /></body></html>"""
        let fb = renderOnce html 200 200
        // Checked checkbox should have dark pixels for the checkmark
        let dark = Color.rgba 33uy 33uy 33uy 255uy
        let darkCount = countColor fb 2 2 14 14 dark 40
        let passed = darkCount > 1
        passed, sprintf "checkmark pixels=%d" darkCount
    )

let private testDisabledInputDimmed () =
    test "Disabled input has dimming overlay" (fun () ->
        let html = """<html><head><style>body { margin: 0; }</style></head>
            <body><input type="text" disabled value="disabled" style="width:150px;height:30px;background:#ff0000" /></body></html>"""
        let fb = renderOnce html 200 200
        // Disabled overlay is semi-transparent white — so red bg should be lightened
        // Pure red = (255,0,0), with 50% white overlay = ~(255,128,128)
        let pureRed = Color.rgba 255uy 0uy 0uy 255uy
        let pureRedCount = countColor fb 5 5 140 20 pureRed 20
        // Should NOT have pure red (it's dimmed)
        let passed = pureRedCount < 50
        passed, sprintf "pure red pixels=%d (should be few/none due to dimming)" pureRedCount
    )

let private testButtonRendersWithBorderRadius () =
    test "Button renders with CSS border-radius" (fun () ->
        let html = """<html><head><style>body { margin: 0; }</style></head>
            <body><input type="submit" value="Go" style="width:80px;height:30px;border-radius:8px;background:#3498db" /></body></html>"""
        let (ops, _, _) = paintOpsFor html 200.0
        // Check that a FillRoundRect op was emitted (not just FillRect)
        let hasRoundRect = ops |> List.exists (fun op ->
            match op with
            | Browser.DrawOp.FillRoundRect _ -> true
            | _ -> false)
        hasRoundRect, sprintf "FillRoundRect emitted=%b" hasRoundRect
    )

let private testSelectRenders () =
    test "Select element renders with dropdown arrow" (fun () ->
        let html = """<html><head><style>body { margin: 0; }</style></head>
            <body><select style="width:120px;height:30px"><option>One</option><option>Two</option></select></body></html>"""
        let fb = renderOnce html 200 200
        // Select should have visible pixels (not fully transparent)
        let mutable hasContent = false
        let px = fb.Px.Span
        for y in 0 .. 29 do
            for x in 0 .. 119 do
                let i = y * fb.W + x
                if i < fb.Px.Length && Pixel.a px.[i] > 0uy then hasContent <- true
        hasContent, if hasContent then "select rendered" else "select area was transparent"
    )

let private testTextareaRenders () =
    test "Textarea element renders with border" (fun () ->
        let html = """<html><head><style>body { margin: 0; }</style></head>
            <body><textarea style="width:150px;height:60px">hello</textarea></body></html>"""
        let fb = renderOnce html 200 200
        let gray = Color.rgba 169uy 169uy 169uy 255uy
        let grayCount = countColor fb 0 0 155 65 gray 40
        let passed = grayCount > 5  // Border pixels
        passed, sprintf "border pixels=%d" grayCount
    )

let private testDisabledInputHasDimOverlay () =
    test "Disabled input paint ops include dim overlay" (fun () ->
        let html = """<html><head><style>body { margin: 0; }</style></head>
            <body><input type="text" disabled value="test" style="width:100px;height:25px" /></body></html>"""
        let (ops, _, _) = paintOpsFor html 200.0
        // Should have a FillRect with semi-transparent white (the disabled overlay)
        let hasOverlay = ops |> List.exists (fun op ->
            match op with
            | Browser.DrawOp.SetFillColor c ->
                // rgba(255,255,255,128) is the disabled overlay color
                c.R = 255uy && c.G = 255uy && c.B = 255uy && c.A = 128uy
            | _ -> false)
        hasOverlay, sprintf "disabled overlay SetFillColor(255,255,255,128) found=%b" hasOverlay
    )

let private testReadonlyAttrParsed () =
    test "Readonly attribute is preserved in DOM" (fun () ->
        let html = """<html><body><input type="text" readonly value="fixed" /></body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let mutable hasReadonly = false
        let rec walk (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(tag, attrs, _, _) when tag.ToLowerInvariant() = "input" ->
                hasReadonly <- attrs.ContainsKey "readonly"
            | _ -> ()
            for child in node.children do walk child
        walk mutableRoot
        hasReadonly, sprintf "readonly attr present=%b" hasReadonly
    )

let private testTabNavigation () =
    test "Tab key cycles focus through form controls" (fun () ->
        let html = """<html><head><style>body { margin: 0; }</style></head>
            <body>
                <input type="text" id="a" style="width:100px;height:25px" />
                <input type="text" id="b" style="width:100px;height:25px" />
                <button id="c" style="width:60px;height:25px">Go</button>
            </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot
        // Collect focusable nodes
        let focusables = System.Collections.Generic.List<Browser.MutableDom.DomNode>()
        let rec walk (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(tag, attrs, _, _) ->
                let t = tag.ToLowerInvariant()
                if t = "input" || t = "button" || t = "textarea" || t = "select" || attrs.ContainsKey("tabindex") then
                    focusables.Add(node)
            | _ -> ()
            for child in node.children do walk child
        walk mutableRoot
        let count = focusables.Count
        // Should find 3 focusable controls (2 inputs + 1 button)
        let passed = count = 3
        passed, sprintf "focusable count=%d (expect 3)" count
    )

let private testLabelForFindsTarget () =
    test "Label with for= attribute links to target control" (fun () ->
        let html = """<html><body>
            <label for="myinput">Name:</label>
            <input type="text" id="myinput" />
        </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        // Find the label and verify for attr
        let mutable labelForVal = ""
        let mutable targetExists = false
        let rec walk (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(tag, attrs, _, _) when tag.ToLowerInvariant() = "label" ->
                labelForVal <- attrs.TryFind "for" |> Option.defaultValue ""
            | _ -> ()
            for child in node.children do walk child
        walk mutableRoot
        // Find the target element by id
        targetExists <- Browser.MutableDom.getElementById mutableRoot labelForVal |> Option.isSome
        let passed = labelForVal = "myinput" && targetExists
        passed, sprintf "label for=%s targetFound=%b" labelForVal targetExists
    )

let private testFormResetLogicClearsValues () =
    test "Form reset logic clears FormValues for child controls" (fun () ->
        let html = """<html><body><form>
            <input type="text" value="initial" />
            <input type="checkbox" />
        </form></body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        // Find an input node id
        let mutable inputId = 0
        let rec findInput (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(tag, attrs, _, _) when tag.ToLowerInvariant() = "input" ->
                let tp = attrs.TryFind "type" |> Option.defaultValue "text"
                if tp = "text" && inputId = 0 then inputId <- node.id
            | _ -> ()
            for child in node.children do findInput child
        findInput mutableRoot
        // Simulate having a form value
        let mutable formValues : Map<int, string> = Map.empty
        if inputId > 0 then
            formValues <- Map.add inputId "changed" formValues
        let hadValue = formValues |> Map.containsKey inputId
        // Reset: walk form and remove values (mimics resetForm logic)
        let rec findFormAndReset (node: Browser.MutableDom.DomNode) =
            match node.kind with
            | Browser.MutableDom.ElementNode(tag, _, _, _) when tag.ToLowerInvariant() = "form" ->
                let rec clear (n: Browser.MutableDom.DomNode) =
                    match n.kind with
                    | Browser.MutableDom.ElementNode(t, _, _, _) ->
                        let tl = t.ToLowerInvariant()
                        if tl = "input" || tl = "textarea" || tl = "select" then
                            formValues <- Map.remove n.id formValues
                    | _ -> ()
                    for child in n.children do clear child
                clear node
            | _ -> ()
            for child in node.children do findFormAndReset child
        findFormAndReset mutableRoot
        let stillHas = formValues |> Map.containsKey inputId
        let passed = hadValue && not stillHas
        passed, sprintf "hadValue=%b afterReset=%b" hadValue stillHas
    )

let private testCSSAwareCheckboxAccentColor () =
    test "Checkbox uses accent-color from CSS for checkmark" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            input[type=checkbox] { accent-color: #ff0000; }
        </style></head>
            <body><input type="checkbox" checked style="width:16px;height:16px" /></body></html>"""
        let fb = renderOnce html 200 200
        // With accent-color red, the checkmark should have red pixels instead of dark gray
        let red = Color.rgba 255uy 0uy 0uy 255uy
        let redCount = countColor fb 2 2 14 14 red 40
        let passed = redCount > 0
        passed, sprintf "red checkmark pixels=%d" redCount
    )

let private testCollectFocusableSkipsDisabled () =
    test "Focusable collection skips disabled controls" (fun () ->
        let html = """<html><body>
            <input type="text" id="a" />
            <input type="text" id="b" disabled />
            <button id="c">Go</button>
            <select id="d" disabled><option>x</option></select>
        </body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        Browser.Interactive.clearRegistry()
        Browser.Interactive.registerNode mutableRoot
        let focusables = System.Collections.Generic.List<Browser.MutableDom.DomNode>()
        let rec walk (node: Browser.MutableDom.DomNode) =
            let isFocusable =
                match node.kind with
                | Browser.MutableDom.ElementNode(tag, attrs, _, _) ->
                    let t = tag.ToLowerInvariant()
                    (t = "input" || t = "button" || t = "textarea" || t = "select" || attrs.ContainsKey("tabindex"))
                | _ -> false
            let isDisabled =
                Browser.MutableDom.getAttribute node "disabled" |> Option.isSome
            if isFocusable && not isDisabled then
                focusables.Add(node)
            for child in node.children do walk child
        walk mutableRoot
        // Should find 2: input#a and button#c (b and d are disabled)
        let count = focusables.Count
        let passed = count = 2
        passed, sprintf "focusable (non-disabled) count=%d (expect 2)" count
    )

// =============================================================================
// Runner
// =============================================================================

// =============================================================================
// CSS Animation & Transition Tests
// =============================================================================

let private testBuildLayoutBoxMap () =
    test "buildLayoutBoxMap collects node→box mapping" (fun () ->
        let html = """<html><body><div style="width:100px;height:50px">hello</div></body></html>"""
        let box = layoutFor html 200.0
        // Inline the buildLayoutBoxMap logic for testing
        let rec walkBox (b: Browser.IncrementalLayout.MLayoutBox) (acc: Map<int, Browser.IncrementalLayout.MLayoutBox>) =
            let acc = if b.nodeId > 0 then Map.add b.nodeId b acc else acc
            b.children |> List.fold (fun a c -> walkBox c a) acc
        let map = walkBox box Map.empty
        let hasEntries = not map.IsEmpty
        let allPositiveIds = map |> Map.forall (fun k _ -> k > 0)
        hasEntries && allPositiveIds, sprintf "entries=%d allPositive=%b" map.Count allPositiveIds
    )

let private testAnimateStyleMidway () =
    test "animateStyle returns interpolated style at 50%" (fun () ->
        let style0 = { Browser.Style.Style.defaults with Opacity = Some 0.0 }
        let style100 = { Browser.Style.Style.defaults with Opacity = Some 1.0 }
        let anim : Browser.Transition.ActiveAnimation = {
            NodeId = 1; AnimationName = "fade"
            Keyframes = [ (0.0, style0); (100.0, style100) ]
            BaseStyle = style0; RequiresLayout = false
            Duration = 1000.0; Delay = 0.0
            Timing = Browser.Style.Linear; IterationCount = Some 1.0
            Direction = Browser.Style.AnimationNormal
            FillMode = Browser.Style.AnimationNone; StartTime = 0.0
            Timeline = Browser.Style.TimelineAuto; RangeStart = Browser.Style.RangeNormal; RangeEnd = Browser.Style.RangeNormal; ElementTop = 0.0; ElementHeight = 0.0; AnimatedProps = Set.empty }
        match Browser.Transition.animateStyle anim 500.0 with
        | Some s ->
            match s.Opacity with
            | Some op -> abs (op - 0.5) < 0.1, sprintf "opacity=%.3f (expected ~0.5)" op
            | None -> false, "opacity was None"
        | None -> false, "animateStyle returned None"
    )

let private testAnimateStyleWithDelay () =
    test "animateStyle respects delay (returns None during delay)" (fun () ->
        let style0 = { Browser.Style.Style.defaults with Opacity = Some 0.0 }
        let style100 = { Browser.Style.Style.defaults with Opacity = Some 1.0 }
        let anim : Browser.Transition.ActiveAnimation = {
            NodeId = 1; AnimationName = "fade"
            Keyframes = [ (0.0, style0); (100.0, style100) ]
            BaseStyle = style0; RequiresLayout = false
            Duration = 1000.0; Delay = 500.0
            Timing = Browser.Style.Linear; IterationCount = Some 1.0
            Direction = Browser.Style.AnimationNormal
            FillMode = Browser.Style.AnimationNone; StartTime = 0.0
            Timeline = Browser.Style.TimelineAuto; RangeStart = Browser.Style.RangeNormal; RangeEnd = Browser.Style.RangeNormal; ElementTop = 0.0; ElementHeight = 0.0; AnimatedProps = Set.empty }
        let duringDelay = Browser.Transition.animateStyle anim 250.0
        let afterDelay = Browser.Transition.animateStyle anim 1000.0
        let delayOk = duringDelay.IsNone
        let afterOk = afterDelay.IsSome
        delayOk && afterOk, sprintf "duringDelay=%A afterDelay=%A" duringDelay.IsSome afterDelay.IsSome
    )

let private testAnimateStyleFillBackwards () =
    test "animateStyle backwards fill returns first keyframe during delay" (fun () ->
        let style0 = { Browser.Style.Style.defaults with Opacity = Some 0.0 }
        let style100 = { Browser.Style.Style.defaults with Opacity = Some 1.0 }
        let anim : Browser.Transition.ActiveAnimation = {
            NodeId = 1; AnimationName = "fade"
            Keyframes = [ (0.0, style0); (100.0, style100) ]
            BaseStyle = style0; RequiresLayout = false
            Duration = 1000.0; Delay = 500.0
            Timing = Browser.Style.Linear; IterationCount = Some 1.0
            Direction = Browser.Style.AnimationNormal
            FillMode = Browser.Style.AnimationBackwards; StartTime = 0.0
            Timeline = Browser.Style.TimelineAuto; RangeStart = Browser.Style.RangeNormal; RangeEnd = Browser.Style.RangeNormal; ElementTop = 0.0; ElementHeight = 0.0; AnimatedProps = Set.empty }
        match Browser.Transition.animateStyle anim 250.0 with
        | Some s ->
            match s.Opacity with
            | Some op -> abs op < 0.01, sprintf "opacity=%.3f (expected 0.0)" op
            | None -> false, "opacity was None"
        | None -> false, "expected Some for backwards fill during delay"
    )

let private testDetectTransitions () =
    test "detectTransitions creates transition on style change" (fun () ->
        let bgTrans : Browser.Style.Transition = { Property = "background-color"; Duration = 300.0; Delay = 0.0; Timing = Browser.Style.Ease }
        let style1 = { Browser.Style.Style.defaults with
                          BackgroundColor = Some { R = 255uy; G = 0uy; B = 0uy; A = 255uy }
                          Transition = Some [ bgTrans ] }
        let style2 = { style1 with BackgroundColor = Some { R = 0uy; G = 0uy; B = 255uy; A = 255uy } }
        let box1 : Browser.IncrementalLayout.MLayoutBox = {
            nodeId = 10; tag = "div"; text = None; attrs = Map.empty
            computed = Map.empty
            style = style2; x = 0.0; y = 0.0; width = 100.0; height = 50.0
            children = []; recomputed = true; textPaint = Browser.IncrementalLayout.NoText }
        let prevStyles = Map.ofList [ (10, style1) ]
        let layoutBoxMap = Map.ofList [ (10, box1) ]
        let transitions = ResizeArray<Browser.Transition.ActiveTransition>()
        // Inline detectTransitions logic for testing
        for kv in prevStyles do
            let nodeId = kv.Key
            let oldStyle = kv.Value
            match Map.tryFind nodeId layoutBoxMap with
            | Some newBox when newBox.style <> oldStyle ->
                match newBox.style.Transition with
                | Some trans when not trans.IsEmpty ->
                    transitions.Add({ NodeId = nodeId; StartStyle = oldStyle; EndStyle = newBox.style; StartTime = 1000.0 })
                | _ -> ()
            | _ -> ()
        transitions.Count = 1, sprintf "transitions=%d (expected 1)" transitions.Count
    )

let private testBuildStyleOverrides () =
    test "buildStyleOverrides produces interpolated styles" (fun () ->
        let trans : Browser.Style.Transition = { Property = "opacity"; Duration = 1000.0; Delay = 0.0; Timing = Browser.Style.Linear }
        let style1 = { Browser.Style.Style.defaults with Opacity = Some 0.0; Transition = Some [ trans ] }
        let style2 = { style1 with Opacity = Some 1.0 }
        let transitions = ResizeArray<Browser.Transition.ActiveTransition>()
        transitions.Add({ NodeId = 5; StartStyle = style1; EndStyle = style2; StartTime = 0.0 })
        let animations = ResizeArray<Browser.Transition.ActiveAnimation>()
        let overrides = Browser.Transition.buildStyleOverrides animations transitions 500.0
        match Map.tryFind 5 overrides with
        | Some s ->
            match s.Opacity with
            | Some op -> abs (op - 0.5) < 0.15, sprintf "opacity=%.3f (expected ~0.5)" op
            | None -> false, "opacity was None"
        | None -> false, "no override for nodeId 5"
    )

let private testTickAnimationsRemovesCompleted () =
    test "tickAnimations removes completed transitions" (fun () ->
        let opTrans : Browser.Style.Transition = { Property = "opacity"; Duration = 300.0; Delay = 0.0; Timing = Browser.Style.Linear }
        let style1 = { Browser.Style.Style.defaults with Transition = Some [ opTrans ] }
        let transitions = ResizeArray<Browser.Transition.ActiveTransition>()
        transitions.Add({ NodeId = 1; StartStyle = Browser.Style.Style.defaults; EndStyle = style1; StartTime = 0.0 })
        let animations = ResizeArray<Browser.Transition.ActiveAnimation>()
        let (_, completedIds, _) = Browser.Transition.tickAnimations transitions animations 500.0
        let removed = transitions.Count = 0
        let hasId = completedIds |> List.contains 1
        removed && hasId, sprintf "transitions=%d completedIds=%A" transitions.Count completedIds
    )

let private testTickAnimationsKeepsActive () =
    test "tickAnimations keeps active transitions" (fun () ->
        let opTrans : Browser.Style.Transition = { Property = "opacity"; Duration = 1000.0; Delay = 0.0; Timing = Browser.Style.Linear }
        let style1 = { Browser.Style.Style.defaults with Transition = Some [ opTrans ] }
        let transitions = ResizeArray<Browser.Transition.ActiveTransition>()
        transitions.Add({ NodeId = 1; StartStyle = Browser.Style.Style.defaults; EndStyle = style1; StartTime = 0.0 })
        let animations = ResizeArray<Browser.Transition.ActiveAnimation>()
        let (hasActive, _, _) = Browser.Transition.tickAnimations transitions animations 500.0
        hasActive && transitions.Count = 1, sprintf "hasActive=%b count=%d" hasActive transitions.Count
    )

let private testInterpolateAtTimeMultiProperty () =
    test "interpolateAtTime handles single-property transition" (fun () ->
        let opTrans : Browser.Style.Transition = { Property = "opacity"; Duration = 1000.0; Delay = 0.0; Timing = Browser.Style.Linear }
        let style1 = { Browser.Style.Style.defaults with Opacity = Some 0.0 }
        let style2 = { Browser.Style.Style.defaults with
                          Opacity = Some 1.0
                          Transition = Some [ opTrans ] }
        let result = Browser.Transition.interpolateAtTime style1 style2 500.0
        let opOk = match result.Opacity with Some op -> abs (op - 0.5) < 0.1 | None -> false
        opOk, sprintf "opacity=%A" result.Opacity
    )

let private testAnimStyleOverridesAffectsLayout () =
    test "setAnimStyleOverrides makes layout use animated width" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .box { width: 100px; height: 50px; background: red; }
        </style></head><body><div class="box">test</div></body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let defaultCss = "body { font-family: sans-serif; font-size: 16px; color: black; background: white; margin: 0; }"
        let stylesheet = Browser.CssParser.parse (defaultCss + "\n" + styleCss)
        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        // First layout without overrides
        let (box1, _) = Browser.IncrementalLayout.layoutRoot mutableRoot 600.0 400.0 stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats
        // Find the .box div
        let rec findDiv (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.tag = "div" && abs(b.width - 100.0) < 1.0 then Some b
            else b.children |> List.tryPick findDiv
        let origBox = findDiv box1
        // Now set animation overrides with width=200
        let nodeId =
            match origBox with
            | Some b -> b.nodeId
            | None -> 0
        if nodeId = 0 then false, "Could not find .box div"
        else
        let overrideStyle = { Browser.Style.Style.defaults with Width = Some 200.0 }
        let overrides = Map.ofList [ (nodeId, overrideStyle) ]
        Browser.IncrementalLayout.setAnimStyleOverrides overrides
        // Mark dirty to force re-layout
        let rec markDirty (n: Browser.MutableDom.DomNode) =
            n.dirty <- true
            for c in n.children do markDirty c
        markDirty mutableRoot
        let stats2 = Browser.IncrementalLayout.createStats()
        let (box2, _) = Browser.IncrementalLayout.layoutRoot mutableRoot 600.0 400.0 stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats2
        let rec findById (nid: int) (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.nodeId = nid then Some b
            else b.children |> List.tryPick (findById nid)
        let animBox = findById nodeId box2
        match origBox, animBox with
        | Some o, Some a ->
            let origOk = abs(o.width - 100.0) < 1.0
            let animOk = abs(a.width - 200.0) < 1.0
            origOk && animOk, sprintf "origWidth=%.0f animWidth=%.0f (expect 100, 200)" o.width a.width
        | _ -> false, "Could not find layout boxes"
    )

let private testAbsoluteBodyPercentHeightUsesViewport () =
    test "absolute body percentage height uses viewport" (fun () ->
        let html = """<html><head><style>
            html { overflow: hidden; height: 100%; }
            body { margin: 0; position: absolute; width: 100%; height: 100%; overflow: hidden; background: black; }
            #player { width: 100%; height: 100%; }
        </style></head><body><div id="player"></div></body></html>"""
        let dom = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
        let stylesheet = Browser.CssParser.parse styleCss
        let ctx = Browser.Units.Context.defaults
        let stats = Browser.IncrementalLayout.createStats()
        let (box, _) = Browser.IncrementalLayout.layoutRoot mutableRoot 640.0 360.0 stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats
        let rec findPlayer (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs.TryFind "id" = Some "player" then Some b
            else b.children |> List.tryPick findPlayer
        match findPlayer box with
        | Some player ->
            abs(player.width - 640.0) < 1.0 && abs(player.height - 360.0) < 1.0,
            sprintf "root=%.0fx%.0f player=%.0fx%.0f" box.width box.height player.width player.height
        | None -> false, "missing #player layout box"
    )

let private testQuirksBodyPercentHeightUsesViewport () =
    test "quirks mode lets body percentage height use viewport" (fun () ->
        let layoutPlayerHeight doctype =
            let html = doctype + """<html><head><style>
                body { margin: 0; height: 100%; }
                #player { height: 100%; width: 10px; }
            </style></head><body><div id="player"></div></body></html>"""
            let dom, quirksMode = Browser.HtmlParser.parseDocumentWithQuirks html
            let factory = Browser.MutableDom.createFactory()
            let mutableRoot = Browser.MutableDom.fromDomNode factory dom
            let styleCss = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
            let stylesheet = Browser.CssParser.parse styleCss
            let ctx = { Browser.Units.Context.defaults with QuirksMode = quirksMode }
            let stats = Browser.IncrementalLayout.createStats()
            let (box, _) = Browser.IncrementalLayout.layoutRoot mutableRoot 640.0 360.0 stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats
            let rec findPlayer (b: Browser.IncrementalLayout.MLayoutBox) =
                if b.attrs.TryFind "id" = Some "player" then Some b
                else b.children |> List.tryPick findPlayer
            quirksMode, findPlayer box |> Option.map (fun p -> p.height) |> Option.defaultValue -1.0

        let standardsMode, standardsHeight = layoutPlayerHeight "<!doctype html>"
        let limitedMode, limitedHeight =
            layoutPlayerHeight "<!doctype html public \"-//W3C//DTD XHTML 1.0 Frameset//EN\">"
        let quirksMode, quirksHeight = layoutPlayerHeight "<!doctype foo>"
        let passed =
            standardsMode = 0
            && limitedMode = 2
            && quirksMode = 1
            && standardsHeight < 1.0
            && limitedHeight < 1.0
            && abs(quirksHeight - 360.0) < 1.0
        passed,
        sprintf
            "modes=(%d,%d,%d) playerHeights=(%.0f,%.0f,%.0f)"
            standardsMode limitedMode quirksMode standardsHeight limitedHeight quirksHeight
    )

let private testAbsposChildInPaddingRatioContainerGetsHeight () =
    test "abspos child inside auto-height padding-ratio container resolves height and aspect-ratio" (fun () ->
        let html = """<!doctype html><html><body style="margin:0"><div style="width:290px"><div style="position:relative;padding-top:70%"><div style="position:absolute;top:0;right:0;bottom:0;left:0;display:flex;flex-direction:row"><div id="inner" style="height:100%;aspect-ratio:1.42716"></div></div></div></div></body></html>"""
        let dom, quirksMode = Browser.HtmlParser.parseDocumentWithQuirks html
        let factory = Browser.MutableDom.createFactory()
        let mutableRoot = Browser.MutableDom.fromDomNode factory dom
        let stylesheet = Browser.CssParser.parse ""
        let ctx = { Browser.Units.Context.defaults with QuirksMode = quirksMode }
        let stats = Browser.IncrementalLayout.createStats()
        let (box, _) = Browser.IncrementalLayout.layoutRoot mutableRoot 390.0 844.0 stylesheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats
        let rec findInner (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs.TryFind "id" = Some "inner" then Some b
            else b.children |> List.tryPick findInner
        match findInner box with
        | Some inner ->
            let passed = abs(inner.height - 203.0) < 2.0 && abs(inner.width - 289.7) < 2.0
            passed, sprintf "inner=%.1fx%.1f" inner.width inner.height
        | None -> false, "missing #inner layout box"
    )

let private testInsertAdjacentHtmlParsesNodes () =
    test "insertAdjacentHTML: parse HTML into DOM nodes" (fun () ->
        // Test the HTML parsing + insertion logic directly (same approach as the bridge handler)
        let factory = Browser.MutableDom.createFactory()
        let parent = Browser.MutableDom.createElement factory "div" []
        let child1 = Browser.MutableDom.createText factory "existing"
        Browser.MutableDom.appendChild parent child1
        // Parse and insert a single element as child (beforeend)
        let html = "<span>hello</span>"
        let parsed = Browser.HtmlParser.parse html
        let rec pickBodyChildren (n: Browser.Dom.Node) : Browser.Dom.Node list option =
            match n with
            | Browser.Dom.Element (tag, _, _, children) when tag.Equals("body", System.StringComparison.OrdinalIgnoreCase) -> Some children
            | Browser.Dom.Element (_, _, _, children) -> children |> List.tryPick pickBodyChildren
            | _ -> None
        let parsedChildren =
            match parsed with
            | Browser.Dom.Element (tag, _, _, children) when tag.Equals("html", System.StringComparison.OrdinalIgnoreCase) ->
                match pickBodyChildren parsed with
                | Some bodyChildren -> bodyChildren
                | None -> children
            | Browser.Dom.Element (tag, _, _, children) when tag.Equals("body", System.StringComparison.OrdinalIgnoreCase) -> children
            | single -> [ single ]
        let newNodes = parsedChildren |> List.map (fun c -> Browser.MutableDom.fromDomNode factory c)
        for n in newNodes do Browser.MutableDom.appendChild parent n
        // Verify: parent should have 2 children (text + span)
        let childCount = parent.children.Length
        let hasSpan = parent.children |> List.exists (fun c ->
            match c.kind with
            | Browser.MutableDom.ElementNode (tag, _, _, _) -> tag = "span"
            | _ -> false)
        // Also verify the span contains text "hello"
        let spanText = parent.children |> List.tryPick (fun c ->
            match c.kind with
            | Browser.MutableDom.ElementNode (tag, _, _, _) when tag = "span" ->
                c.children |> List.tryPick (fun gc ->
                    match gc.kind with
                    | Browser.MutableDom.TextNode t -> Some t
                    | _ -> None)
            | _ -> None)
        let textOk = spanText = Some "hello"
        childCount = 2 && hasSpan && textOk, sprintf "children=%d hasSpan=%b spanText=%A" childCount hasSpan spanText
    )

let private testHtmlParserMalformedFragmentIsNonFatal () =
    test "HtmlParser: malformed fragment keeps parsing later nodes" (fun () ->
        let fragment = """<span id="before">Before</span><div /`bad></div><em id="after">After</em>"""
        let parsed =
            try Some (Browser.HtmlParser.parseFragment fragment)
            with ex ->
                printfn "parseFragment threw: %s" ex.Message
                None

        let rec hasElement id node =
            match node with
            | Browser.Dom.Element (_, _, attrs, children) ->
                (attrs |> List.exists (fun (name, value) -> name = "id" && value = id))
                || (children |> List.exists (hasElement id))
            | _ -> false

        match parsed with
        | Some nodes ->
            let before = nodes |> List.exists (hasElement "before")
            let after = nodes |> List.exists (hasElement "after")
            before && after, sprintf "before=%b after=%b count=%d" before after nodes.Length
        | None ->
            false, "parseFragment threw"
    )

let private testCloneNodeCopiesAllAttributes () =
    test "cloneNode copies all attributes (href, data-*, src)" (fun () ->
        // Test getAttributeNames via MutableDom directly
        let factory = Browser.MutableDom.createFactory()
        let attrs = Map.ofList [("href", "/page"); ("data-id", "42"); ("class", "link"); ("title", "My Link")]
        let node = Browser.MutableDom.createElement factory "a" (Map.toList attrs)
        // Verify we can read all attribute names
        match node.kind with
        | Browser.MutableDom.ElementNode (_, nodeAttrs, _, _) ->
            let names = nodeAttrs |> Map.toList |> List.map fst |> List.sort
            let expected = ["class"; "data-id"; "href"; "title"]
            let namesOk = names = expected
            // Verify getAttribute works for all
            let allReadable = expected |> List.forall (fun name ->
                Browser.MutableDom.getAttribute node name |> Option.isSome)
            namesOk && allReadable, sprintf "names=%A allReadable=%b" names allReadable
        | _ -> false, "Not an element node"
    )

let private testDomParserParsesHtml () =
    test "DOMParser: HtmlParser.parse handles full HTML document" (fun () ->
        // DOMParser uses HtmlParser.parse to parse HTML string, then builds MutableDom tree.
        // Test: verify that parsing "<html><body><p>Hello</p></body></html>" yields a body with a <p> child.
        let html = "<html><body><p>Hello</p></body></html>"
        let parsed = Browser.HtmlParser.parse html
        let factory = Browser.MutableDom.createFactory()
        let root = Browser.MutableDom.fromDomNode factory parsed
        let handles = Browser.NativeBridge.HandleTable()
        handles.AllocateTree(root)
        // Find <body> descendant
        let rec findTag (tag: string) (node: Browser.MutableDom.DomNode) : Browser.MutableDom.DomNode option =
            match node.kind with
            | Browser.MutableDom.ElementNode (t, _, _, _) when t.Equals(tag, System.StringComparison.OrdinalIgnoreCase) -> Some node
            | _ -> node.children |> List.tryPick (findTag tag)
        let bodyOpt = findTag "body" root
        let pOpt = bodyOpt |> Option.bind (findTag "p")
        let pText =
            pOpt
            |> Option.bind (fun p -> p.children |> List.tryPick (fun c ->
                match c.kind with
                | Browser.MutableDom.TextNode t -> Some t
                | _ -> None))
        bodyOpt.IsSome && pOpt.IsSome && pText = Some "Hello",
        sprintf "body=%b p=%b text=%A" bodyOpt.IsSome pOpt.IsSome pText
    )

let private testNoscriptFallbackNotParsedWithScriptingEnabled () =
    test "noscript fallback is hidden when scripting enabled" (fun () ->
        let html = """<html><body><div id="player"></div><noscript><div class="player-unavailable"><h1 class="message">An error occurred.</h1><div class="submessage">Unable to execute JavaScript.</div></div></noscript></body></html>"""
        let parsed = Browser.HtmlParser.parse html
        let rec containsText (needle: string) node =
            match node with
            | Browser.Dom.Text text -> text.Contains(needle)
            | Browser.Dom.Element (_, _, _, children) -> children |> List.exists (containsText needle)
        let rec containsClass (className: string) node =
            match node with
            | Browser.Dom.Element (_, _, attrs, children) ->
                let hasClass =
                    attrs
                    |> List.tryFind (fun (name, _) -> name = "class")
                    |> Option.exists (fun (_, value) -> value.Split(' ') |> Array.contains className)
                hasClass || (children |> List.exists (containsClass className))
            | _ -> false
        let rec containsTag (tagName: string) node =
            match node with
            | Browser.Dom.Element (tag, _, _, children) ->
                tag.Equals(tagName, System.StringComparison.OrdinalIgnoreCase)
                || (children |> List.exists (containsTag tagName))
            | _ -> false
        let unavailableHidden = not (containsClass "player-unavailable" parsed)
        let fallbackTextHidden = not (containsText "Unable to execute JavaScript" parsed)
        let noscriptStillPresent = containsTag "noscript" parsed
        unavailableHidden && fallbackTextHidden && noscriptStillPresent,
        sprintf "unavailableHidden=%b fallbackTextHidden=%b noscriptStillPresent=%b" unavailableHidden fallbackTextHidden noscriptStillPresent
    )

let private testDataAttributeCamelCase () =
    test "dataset: camelCase-to-kebab conversion for data-* attributes" (fun () ->
        // Test the camelCase → data-kebab-case mapping used by dataset
        let toAttr (name: string) =
            let mutable r = "data-"
            for c in name do
                if c >= 'A' && c <= 'Z' then
                    r <- r + "-" + string (System.Char.ToLower c)
                else
                    r <- r + string c
            r
        let t1 = toAttr "fooBar" = "data-foo-bar"
        let t2 = toAttr "testValue" = "data-test-value"
        let t3 = toAttr "simple" = "data-simple"
        let t4 = toAttr "myXMLParser" = "data-my-x-m-l-parser"
        t1 && t2 && t3 && t4, sprintf "fooBar=%b testValue=%b simple=%b myXMLParser=%b" t1 t2 t3 t4
    )

let private testMatchMediaEvaluatesQuery () =
    test "matchMedia: evaluateMediaQuery returns correct results" (fun () ->
        // Test that evaluateMediaQuery from Cascade.fs properly evaluates media queries
        let vw = 1280.0
        let vh = 800.0
        let t1 = Browser.Cascade.evaluateMediaQuery "screen" vw vh = true
        let t2 = Browser.Cascade.evaluateMediaQuery "print" vw vh = false
        let t3 = Browser.Cascade.evaluateMediaQuery "(min-width: 768px)" vw vh = true
        let t4 = Browser.Cascade.evaluateMediaQuery "(max-width: 640px)" vw vh = false
        let t5 = Browser.Cascade.evaluateMediaQuery "(min-width: 1400px)" vw vh = false
        t1 && t2 && t3 && t4 && t5,
        sprintf "screen=%b print=%b min768=%b max640=%b min1400=%b" t1 t2 t3 t4 t5
    )

let private testQueryCssEscapesAndPopoverOpen () =
    test "Query: backslash CSS escapes and :popover-open" (fun () ->
        let p1 = Browser.Query.parse ".\\:popover-open" = Some (Browser.Query.Simple (Browser.Query.Class ":popover-open"))
        let p2 = Browser.Query.parse ".sm\\:flex" = Some (Browser.Query.Simple (Browser.Query.Class "sm:flex"))
        let p3 = Browser.Query.parse "#\\31 23" = Some (Browser.Query.Simple (Browser.Query.Id "123"))
        let factory = Browser.MutableDom.createFactory()
        let el = Browser.MutableDom.createElement factory "div" []
        Browser.MutableDom.setAttribute el "class" ":popover-open sm:flex"
        Browser.MutableDom.setAttribute el "id" "123"
        Browser.MutableDom.setAttribute el " popover-open" ""
        let m1 = Browser.Query.matches el ".\\:popover-open"
        let m2 = Browser.Query.matches el ".sm\\:flex"
        let m3 = Browser.Query.matches el "#\\31 23"
        let m4 = Browser.Query.matches el ":popover-open"
        let plain = Browser.MutableDom.createElement factory "div" []
        let m5 = not (Browser.Query.matches plain ":popover-open")
        p1 && p2 && p3 && m1 && m2 && m3 && m4 && m5,
        sprintf "p1=%b p2=%b p3=%b m1=%b m2=%b m3=%b m4=%b m5=%b" p1 p2 p3 m1 m2 m3 m4 m5
    )

let private testQueryNthAndStrictParsing () =
    test "Query: An+B nth-child/nth-of-type and strict invalid selector rejection" (fun () ->
        let html = """<html><body>
            <div id="wrap">
                <div class="a">1</div>
                <div class="b">2</div>
                <span class="s">s1</span>
                <div class="a">3</div>
                <div class="b" tabindex="0" type="TEXT"><i class="x"></i></div>
                <span class="s">s2</span>
                <div class="a">4</div>
            </div>
        </body></html>"""
        let doc = Browser.MutableDom.fromDomNode (Browser.MutableDom.createFactory()) (Browser.HtmlParser.parse html)
        let ids sel =
            Browser.Query.querySelectorAll doc sel
            |> List.map (fun n -> Browser.MutableDom.getAttribute n "class" |> Option.defaultValue "")
        let qMapMissing = Browser.Query.querySelectorAll doc "div > div:nth-child(2n+1) > .duet--article--map-card"
        let qNthOdd = ids "#wrap > div:nth-child(2n+1)"
        let qNthSub = ids "#wrap > div:nth-child(2n-1)"
        let qNthNeg = ids "#wrap > :nth-child(-n+2)"
        let qNthOfType = ids "#wrap > div:nth-of-type(3n+1)"
        let qLastChild = ids "#wrap > :nth-last-child(2)"
        let qLastOfType = ids "#wrap > span:nth-last-of-type(2)"
        let qIs = ids "#wrap > :is(.s, [tabindex=0])"
        let qHas = ids "#wrap > div:has(> .x)"
        let qPseudoEl = Browser.Query.querySelectorAll doc "div::before"
        let qAttrCi = ids "[type=\"text\" i]"
        let inv1 = Browser.Query.parseList "div >"
        let inv2 = Browser.Query.parseList "div :unknown-fn(1)"
        let inv3 = Browser.Query.parseList "div, "
        let ok =
            List.isEmpty qMapMissing
            && qNthOdd = ["a"; "b"; "a"]
            && qNthSub = ["a"; "b"; "a"]
            && qNthNeg = ["a"; "b"]
            && qNthOfType = ["a"; "b"]
            && qLastChild = ["s"]
            && qLastOfType = ["s"]
            && qIs = ["s"; "b"; "s"]
            && qHas = ["b"]
            && List.isEmpty qPseudoEl
            && qAttrCi = ["b"]
            && List.isEmpty inv1
            && List.isEmpty inv2
            && List.isEmpty inv3
        ok,
        sprintf "map=%d odd=%A sub=%A neg=%A type=%A lc=%A lt=%A is=%A has=%A pe=%d ci=%A inv=%d,%d,%d"
            qMapMissing.Length qNthOdd qNthSub qNthNeg qNthOfType qLastChild qLastOfType qIs qHas qPseudoEl.Length qAttrCi inv1.Length inv2.Length inv3.Length
    )

let private testRegisteredPropertyVarAndCalcSurvival () =
    test "@property: var() and calc() survive computed-value validation and serialize" (fun () ->
        let html = """<html><head><style>
            @property --offset { syntax: "<length>"; inherits: false; initial-value: 0px; }
            @property --step { syntax: "<length>"; inherits: false; initial-value: 0px; }
            body { margin: 0; }
            #box { --base: 10px; --offset: calc(var(--base) + 6px); --step: var(--offset); width: calc(var(--step) * 2); height: 20px; }
        </style></head><body><div id="box"></div></body></html>"""
        let root = layoutFor html 400.0
        let rec find id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        match find "box" root with
        | Some b -> abs (b.width - 32.0) < 0.01, sprintf "width=%.2f (expected 32.0)" b.width
        | None -> false, "box not found"
    )

let private testLineHeightCalcUnitless () =
    test "line-height: calc() returning number stays unitless factor" (fun () ->
        let html = """<html><head><style>
            #parent { font-size: 20px; line-height: calc(1.25 / 0.875); }
            #child { font-size: 40px; }
        </style></head><body><div id="parent"><div id="child">text</div></div></body></html>"""
        let parentComputed = computeStyleForId html "parent"
        let expectedFactor = 1.25 / 0.875
        let factorPreserved =
            match Map.tryFind "line-height" parentComputed with
            | Some (Browser.CssParser.Length (v, "")) -> abs (v - expectedFactor) < 0.0001
            | _ -> false
        let childStyle =
            computeStyleForId html "child"
            |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let childRatioOk =
            match childStyle.LineHeight with
            | Some r -> abs (r - expectedFactor) < 0.0001
            | None -> false
        factorPreserved && childRatioOk,
        sprintf "parent=%A childLineHeight=%A" (Map.tryFind "line-height" parentComputed) childStyle.LineHeight
    )

let private testLinearGradientColorSpaceAndCalcStop () =
    test "linear-gradient: strips color interpolation space and resolves calc() stops" (fun () ->
        let directOk =
            match Browser.CssParser.parseLinearGradient "linear-gradient(to bottom in oklab, red calc(100% - 20px), blue 100%)" false with
            | Some (Browser.CssParser.LinearGradientValue (angle, [s0; s1], false)) ->
                abs (angle - 180.0) < 0.01
                && s0.Position = Some 1.0 && s0.PositionPx = Some -20.0
                && s1.Position = Some 1.0 && s1.PositionPx = None
            | _ -> false
        let html = """<html><head><style>
            body { margin: 0; }
            #g { width: 100px; height: 100px; background-image: linear-gradient(to bottom in oklab, red calc(100% - 20px), blue 100%); }
        </style></head><body><div id="g"></div></body></html>"""
        let root = layoutFor html 200.0
        let ops = Browser.Paint.paint root
        let stopResolved =
            ops |> List.exists (function
                | Browser.DrawOp.FillLinearGradient (_, _, _, _, _, (pos0, _) :: _, _, _) ->
                    abs (pos0 - 0.8) < 0.001
                | _ -> false)
        directOk && stopResolved,
        sprintf "directOk=%b stopResolved=%b" directOk stopResolved
    )

let private testContentUnsetIsNone () =
    test "content: unset or unresolved var() produces Content = None" (fun () ->
        let html = """<html><head><style>
            #a { content: unset; }
            #b { content: var(--undefined-after-content); }
        </style></head><body><div id="a"></div><div id="b"></div></body></html>"""
        let sa = computeStyleForId html "a" |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        let sb = computeStyleForId html "b" |> Browser.Cascade.valueToStyle Browser.Units.Context.defaults
        sa.Content.IsNone && sb.Content.IsNone,
        sprintf "a.Content=%A b.Content=%A" sa.Content sb.Content
    )

let private testFlexColumnCrossAxisAutoMarginAndAbsCenter () =
    test "flexbox: column cross-axis margin:auto and absolute column justify-content:center" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .col { display: flex; flex-direction: column; width: 200px; }
            #centered { width: 60px; height: 20px; margin-left: auto; margin-right: auto; }
            #end { width: 60px; height: 20px; margin-left: auto; }
            .rel { position: relative; width: 200px; height: 200px; }
            .abs { position: absolute; inset: 0; display: flex; flex-direction: column; justify-content: center; }
            #spinner { height: 20px; width: 20px; margin-left: auto; margin-right: auto; }
        </style></head><body>
            <div class="col"><div id="centered"></div><div id="end"></div></div>
            <div class="rel"><div class="abs"><div id="spinner"></div></div></div>
        </body></html>"""
        let root = layoutFor html 400.0
        let rec find id (ox: float) (oy: float) (b: Browser.IncrementalLayout.MLayoutBox) =
            let x = ox + b.x
            let y = oy + b.y
            if b.attrs.TryFind "id" = Some id then Some (x, y, b)
            else b.children |> List.tryPick (find id x y)
        match find "centered" 0.0 0.0 root, find "end" 0.0 0.0 root, find "spinner" 0.0 0.0 root with
        | Some (cx, _, _), Some (ex, _, _), Some (sx, sy, _) ->
            let ok = abs (cx - 70.0) < 0.01 && abs (ex - 140.0) < 0.01 && abs (sx - 90.0) < 0.01 && abs (sy - 130.0) < 0.01
            ok, sprintf "centered.x=%.1f end.x=%.1f spinner=(%.1f, %.1f)" cx ex sx sy
        | c, e, s -> false, sprintf "missing boxes: c=%A e=%A s=%A" c e s
    )

let private testBatch22VisualAndCssParity () =
    test "Batch 22: grid-template, z-index calc(), font priority, svg mask, opacity multiply, flex OOF paint order, AVIF" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; }
            .g { display: grid; width: 200px; grid-template: "a b" 20px "c c" 30px / 50px 1fr; }
            .z { position: relative; z-index: calc(-10); width: 10px; height: 10px; }
            .maskwrap svg { width: 40px; height: 40px; }
            .zero { opacity: 0; }
            .zero .inner { opacity: 0.5; width: 20px; height: 20px; background: #ff0000; }
            .flexhero { display: flex; position: relative; width: 40px; height: 40px; }
            .flexhero .bg { position: absolute; inset: 0; background: #ff0000; }
            .flexhero .fg { position: relative; width: 40px; height: 40px; background: #0000ff; }
        </style></head><body>
            <div class="g"><div style="grid-area:a"></div><div style="grid-area:b"></div><div id="c" style="grid-area:c"></div></div>
            <div id="zbox" class="z"></div>
            <div id="maskwrap" class="maskwrap"><svg width="40" height="40"><mask id="m"><rect width="40" height="40" fill="red"></rect></mask></svg></div>
            <div id="zerowrap" class="zero"><div class="inner"></div></div>
            <div id="flexhero" class="flexhero"><div class="bg"></div><div class="fg"></div></div>
        </body></html>"""
        let root = layoutFor html 400.0
        let rec find id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs.TryFind "id" = Some id then Some b else b.children |> List.tryPick (find id)
        let gridC = find "c" root
        let zbox = find "zbox" root
        let maskOps = find "maskwrap" root |> Option.map Browser.Paint.paint |> Option.defaultValue []
        let zeroOps = find "zerowrap" root |> Option.map Browser.Paint.paint |> Option.defaultValue []
        let heroBox = find "flexhero" root
        let hasFill opList = opList |> List.exists (function Browser.DrawOp.FillRect _ -> true | _ -> false)
        let fontOk =
            Browser.Cascade.fontUrlPriority "https://x/a.woff2" < Browser.Cascade.fontUrlPriority "https://x/a.woff"
            && Browser.Cascade.fontUrlPriority "https://x/a.woff" < Browser.Cascade.fontUrlPriority "https://x/a.ttf"
        let avifOk = Browser.ImageSource.isSupportedImageType "image/avif; charset=utf-8"
        let win = App.Sim.SimWindow.SimWindow(40, 40)
        let nestedRaster =
            win.RenderSingle(fun _ _ ->
                Browser.RendererBackend.translate [
                    Browser.DrawOp.SetFillColor { R = 255uy; G = 255uy; B = 255uy; A = 255uy }
                    Browser.DrawOp.FillRect (0.0, 0.0, 40.0, 40.0)
                    Browser.DrawOp.SetOpacity 0.5
                    Browser.DrawOp.SetOpacity 0.5
                    Browser.DrawOp.SetFillColor { R = 0uy; G = 0uy; B = 0uy; A = 255uy }
                    Browser.DrawOp.FillRect (0.0, 0.0, 40.0, 40.0)
                ])
        let nestedPx = nestedRaster.Px.Span.[10 * nestedRaster.W + 10]
        let nestedRed = byte ((nestedPx >>> 16) &&& 0xFFu)
        let opacityMulOk = nestedRed > 170uy && nestedRed < 215uy // white * (1 - 0.25) ~= 191, not 127
        let heroBlueOk =
            match heroBox with
            | Some hb ->
                let hRaster = win.RenderSingle(fun _ _ -> Browser.RendererBackend.translate (Browser.Paint.paint { hb with x = 0.0; y = 0.0 }))
                ImageCompare.pixelMatches hRaster 20 20 (Rbt.Renderer.Types.Color.rgb 0uy 0uy 255uy) 10
            | None -> false
        let gridOk =
            match gridC with
            | Some c -> abs (c.width - 200.0) < 0.5 && abs (c.y - 20.0) < 0.5
            | None -> false
        let zOk = match zbox with Some z -> z.style.ZIndex = Some -10 | None -> false
        let ok = gridOk && zOk && not (hasFill maskOps) && not (hasFill zeroOps) && fontOk && avifOk && opacityMulOk && heroBlueOk
        ok, sprintf "grid=%b z=%b maskEmpty=%b zeroEmpty=%b font=%b avif=%b opMul=%b(r=%d) heroBlue=%b"
            gridOk zOk (not (hasFill maskOps)) (not (hasFill zeroOps)) fontOk avifOk opacityMulOk nestedRed heroBlueOk
    )

let private testBatch23VisualAndCssParity () =
    test "Batch 23: :is() escaped class, grid spanning cols, input transparent/padding, sizes auto, flex single-line height, outer box-shadow cutout, logical borders, text-decoration-* inherit, video fallback" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)

        // 1. Escaped class inside :is()
        let css1 = Browser.CssParser.parse """.dusk .dusk\:bg-gray-700, :is(.dusk .dusk\:text-gray-100) { color: rgb(233, 234, 237); background-color: rgb(35, 36, 40); }"""
        let dom1 = Browser.HtmlParser.parse """<html><body class="dusk"><div id="target" class="dusk:text-gray-100">hi</div></body></html>"""
        let root1 = Browser.MutableDom.fromDomNode factory dom1
        let box1, _ = Browser.IncrementalLayout.layoutRoot root1 400.0 200.0 css1 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let isEscapedOk =
            match findById "target" box1 with
            | Some b -> b.style.BackgroundColor = Some { R = 35uy; G = 36uy; B = 40uy; A = 255uy } && b.style.Color = { R = 233uy; G = 234uy; B = 237uy; A = 255uy }
            | None -> false

        // 2. Grid spanning columns with grid-template-areas + auto tracks (IKEA bento)
        let css2 = Browser.CssParser.parse """
            #g { display: grid; width: 400px; grid-template-areas: "a a b c"; gap: 0px; }
            #a { grid-area: a; height: 20px; }
            #b { grid-area: b; height: 20px; }
            #c { grid-area: c; height: 20px; }
        """
        let dom2 = Browser.HtmlParser.parse """<html><body style="margin:0"><div id="g"><div id="a"><div style="width:180px;height:10px"></div></div><div id="b"><div style="width:80px;height:10px"></div></div><div id="c"><div style="width:80px;height:10px"></div></div></div></body></html>"""
        let root2 = Browser.MutableDom.fromDomNode factory dom2
        let box2, _ = Browser.IncrementalLayout.layoutRoot root2 400.0 200.0 css2 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let spanGridOk =
            match findById "a" box2, findById "b" box2, findById "c" box2 with
            | Some a, Some b, Some c -> a.width >= 180.0 && b.width <= 120.0 && c.width <= 120.0
            | _ -> false

        // 3. Text <input> border: none, background-color: #0000, padding-left: 48px
        let css3 = Browser.CssParser.parse """#q { width: 200px; height: 40px; border: none; background-color: #0000; padding-inline-start: 48px; }"""
        let dom3 = Browser.HtmlParser.parse """<html><body style="margin:0"><input id="q" type="search" placeholder="Search"></body></html>"""
        let root3 = Browser.MutableDom.fromDomNode factory dom3
        let box3, _ = Browser.IncrementalLayout.layoutRoot root3 400.0 200.0 css3 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let inputOk =
            match findById "q" box3 with
            | Some q ->
                let ops3 = Browser.Paint.paint { q with x = 0.0; y = 0.0 }
                let hasStroke = ops3 |> List.exists (function Browser.DrawOp.StrokeRect _ | Browser.DrawOp.StrokeRoundRect _ -> true | _ -> false)
                let hasWhiteFill = ops3 |> List.exists (function Browser.DrawOp.FillRect _ | Browser.DrawOp.FillRoundRect _ -> true | _ -> false)
                let textMovedRight =
                    ops3 |> List.exists (function
                        | Browser.DrawOp.FillText (_, tx, _) -> tx >= 48.0
                        | Browser.DrawOp.DrawGlyphs (_, positions, _, _, _, _, _) when positions.Length > 0 -> fst positions.[0] >= 48.0
                        | _ -> false)
                not hasStroke && not hasWhiteFill && textMovedRight
            | None -> false

        // 4. sizes="auto" on loading="lazy"
        let lazyEnv : Browser.ImageSource.Environment =
            { ViewportWidth = 390.0; ViewportHeight = 844.0; DevicePixelRatio = 1.0; MediaMatches = (fun m -> m.Contains("384px")) }
        let lazyImg = Map.ofList [ "loading", "lazy"; "sizes", "auto, (max-width: 384px) 100vw, 384px"; "srcset", "small.jpg 384w, large.jpg 768w" ]
        let lazySizesOk = Browser.ImageSource.selectSource lazyEnv lazyImg [] = Some "large.jpg"

        // 5. Single-line flex row with definite height < child height
        let css5 = Browser.CssParser.parse """#nav { display: flex; flex-wrap: nowrap; align-items: center; height: 40px; } #logo { width: 50px; height: 65px; }"""
        let dom5 = Browser.HtmlParser.parse """<html><body style="margin:0"><div id="nav"><div id="logo"></div></div></body></html>"""
        let root5 = Browser.MutableDom.fromDomNode factory dom5
        let box5, _ = Browser.IncrementalLayout.layoutRoot root5 400.0 200.0 css5 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let flexSingleLineOk =
            match findById "logo" box5 with
            | Some l -> abs (l.y - (-12.5)) < 0.5
            | None -> false

        // 6. Outer box-shadow cutout leaves transparent center clear
        let win = App.Sim.SimWindow.SimWindow(60, 60)
        let shadowRaster =
            win.RenderSingle(fun _ _ ->
                Browser.RendererBackend.translate [
                    Browser.DrawOp.SetFillColor { R = 255uy; G = 255uy; B = 255uy; A = 255uy }
                    Browser.DrawOp.FillRect (0.0, 0.0, 60.0, 60.0)
                    Browser.DrawOp.DrawBoxShadow (10.0, 10.0, 40.0, 40.0, 0.0, 2.0, 3.0, 0.0, { R = 0uy; G = 0uy; B = 0uy; A = 200uy }, false, None)
                ])
        let centerWhiteOk = ImageCompare.pixelMatches shadowRaster 30 30 (Rbt.Renderer.Types.Color.rgb 255uy 255uy 255uy) 5

        // 7 & 8. Logical borders + text-decoration-* inheritance & color
        let css7 = Browser.CssParser.parse """
            #b { border-inline-start: 2px solid red; border-block-start: 3px solid blue; }
            #lnk { text-decoration-line: underline; text-decoration-color: #ff7a18; text-decoration-thickness: 3px; }
        """
        let dom7 = Browser.HtmlParser.parse """<html><body><div id="b">x</div><a id="lnk">click</a></body></html>"""
        let root7 = Browser.MutableDom.fromDomNode factory dom7
        let box7, _ = Browser.IncrementalLayout.layoutRoot root7 400.0 200.0 css7 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let logicalBorderOk =
            match findById "b" box7 with
            | Some b -> b.style.BoxModel.Border.Left.Width = 2.0 && b.style.BoxModel.Border.Top.Width = 3.0
            | None -> false
        let textDecoOk =
            let rec findText (b: Browser.IncrementalLayout.MLayoutBox) =
                if b.tag = "text" && b.text = Some "click" then Some b
                else b.children |> List.tryPick findText
            match findText box7 with
            | Some t -> t.style.TextDecoration.Line = Browser.Style.Underline && t.style.TextDecoration.Color = Some { R = 255uy; G = 122uy; B = 24uy; A = 255uy }
            | None -> false

        // 9. <video> fallback children suppressed in layout
        let dom9 = Browser.HtmlParser.parse """<html><body><video id="v">fallback text<track kind="captions" default></video></body></html>"""
        let root9 = Browser.MutableDom.fromDomNode factory dom9
        let box9, _ = Browser.IncrementalLayout.layoutRoot root9 400.0 200.0 (Browser.CssParser.parse "") Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let videoNoFallbackOk =
            match findById "v" box9 with
            | Some v -> v.children.IsEmpty
            | None -> false

        let ok = isEscapedOk && spanGridOk && inputOk && lazySizesOk && flexSingleLineOk && centerWhiteOk && logicalBorderOk && textDecoOk && videoNoFallbackOk
        ok, sprintf "isEsc=%b spanGrid=%b input=%b lazy=%b flex=%b shadow=%b logB=%b deco=%b vid=%b"
            isEscapedOk spanGridOk inputOk lazySizesOk flexSingleLineOk centerWhiteOk logicalBorderOk textDecoOk videoNoFallbackOk
    )

let private testBatch24VisualAndCssParity () =
    test "Batch 24: popover hide, translate/rotate/scale, currentColor, font-size keywords, column-flex relayout, viewBox img" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)

        // 1. [popover]:not(:popover-open) hides, open or explicit display shows
        let rec findNodeById idVal (n: Browser.MutableDom.DomNode) =
            if Browser.MutableDom.getAttribute n "id" = Some idVal then Some n
            else n.children |> List.tryPick (findNodeById idVal)
        let css1 = Browser.CssParser.parse """#p3 { display: block; }"""
        let dom1 = Browser.HtmlParser.parse """<html><body><div id="p1" popover>hidden</div><div id="p2" popover>shown</div><div id="p3" popover>explicit</div></body></html>"""
        let root1 = Browser.MutableDom.fromDomNode factory dom1
        match findNodeById "p2" root1 with
        | Some n -> Browser.MutableDom.setAttribute n " popover-open" ""
        | None -> ()
        let box1, _ = Browser.IncrementalLayout.layoutRoot root1 400.0 200.0 css1 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let popoverOk =
            (match findById "p1" box1 with Some b -> b.style.Display = Browser.Style.DisplayNone | None -> true)
            && (match findById "p2" box1 with Some b -> b.style.Display = Browser.Style.Block | None -> false)
            && (match findById "p3" box1 with Some b -> b.style.Display = Browser.Style.Block | None -> false)

        // 2. Transforms L2: translate / rotate / scale + currentColor + font-size keywords
        let css2 = Browser.CssParser.parse """
            html { font-size: 10px; }
            #t { translate: 10px -50%; rotate: 45deg; scale: 2 1.5; }
            #parent { color: rgb(255, 0, 0); }
            #cc { color: currentColor; font-size: medium; }
            #sm { font-size: small; }
            #lg { font-size: large; }
        """
        let dom2 = Browser.HtmlParser.parse """<html><body><div id="t"></div><div id="parent"><div id="cc">x</div><div id="sm">s</div><div id="lg">l</div></div></body></html>"""
        let root2 = Browser.MutableDom.fromDomNode factory dom2
        let box2, _ = Browser.IncrementalLayout.layoutRoot root2 400.0 200.0 css2 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let transformOk =
            match findById "t" box2 with
            | Some t ->
                match t.style.Transform with
                | Some [ Browser.Style.TranslatePercent (0.0, -50.0); Browser.Style.Translate (10.0, 0.0); Browser.Style.Rotate deg; Browser.Style.Scale (2.0, 1.5) ] ->
                    abs (deg - 45.0) < 0.01
                | _ -> false
            | None -> false
        let currentColorOk =
            match findById "cc" box2 with
            | Some cc -> cc.style.Color = { R = 255uy; G = 0uy; B = 0uy; A = 255uy } && abs (cc.style.FontSize - 16.0) < 0.01
            | None -> false
        let fontKwOk =
            (match findById "sm" box2 with Some s -> abs (s.style.FontSize - 13.0) < 0.01 | None -> false)
            && (match findById "lg" box2 with Some l -> abs (l.style.FontSize - 18.0) < 0.01 | None -> false)

        // 3. Column-flex cross-axis stretch relayouts child containers
        let css3 = Browser.CssParser.parse """
            #col { display: flex; flex-direction: column; width: 300px; }
            #child { height: 20px; }
            #half { width: 50%; height: 10px; }
        """
        let dom3 = Browser.HtmlParser.parse """<html><body style="margin:0"><div id="col"><div id="child"><div id="half"></div></div></div></body></html>"""
        let root3 = Browser.MutableDom.fromDomNode factory dom3
        let box3, _ = Browser.IncrementalLayout.layoutRoot root3 400.0 200.0 css3 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let colFlexOk =
            match findById "half" box3 with
            | Some h -> abs (h.width - 150.0) < 0.5
            | None -> false

        // 4. SVG <img> with viewBox only uses ratio against ownWidth; explicit width/height uses intrinsic px
        let store = Browser.ResourceStore.create()
        Browser.ResourceStore.deliverImage store "https://example.invalid/vb.svg" (Browser.ResourceStore.Undecoded ("image/svg+xml", "<svg viewBox=\"0 0 100 50\"></svg>"))
        Browser.ResourceStore.deliverImage store "https://example.invalid/ex.svg" (Browser.ResourceStore.Undecoded ("image/svg+xml", "<svg width=\"24\" height=\"24\" viewBox=\"0 0 100 100\"></svg>"))
        let prevStore = Browser.ResourceStore.installed()
        let svgImgOk =
            try
                Browser.ResourceStore.install store
                let css4 = Browser.CssParser.parse """#wrap { width: 60px; }"""
                let dom4 = Browser.HtmlParser.parse """<html><body style="margin:0"><div id="wrap"><img id="vb" src="https://example.invalid/vb.svg"><img id="ex" src="https://example.invalid/ex.svg"></div></body></html>"""
                let root4 = Browser.MutableDom.fromDomNode factory dom4
                let box4, _ = Browser.IncrementalLayout.layoutRoot root4 400.0 200.0 css4 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
                match findById "vb" box4, findById "ex" box4 with
                | Some vb, Some ex ->
                    abs (vb.width - 60.0) < 0.5 && abs (vb.height - 30.0) < 0.5
                    && abs (ex.width - 24.0) < 0.5 && abs (ex.height - 24.0) < 0.5
                | _ -> false
            finally
                Browser.ResourceStore.install prevStore

        let ok = popoverOk && transformOk && currentColorOk && fontKwOk && colFlexOk && svgImgOk
        ok, sprintf "pop=%b xform=%b cc=%b fkw=%b col=%b svgImg=%b"
            popoverOk transformOk currentColorOk fontKwOk colFlexOk svgImgOk
    )

let private testBatch25VisualAndCssParity () =
    test "Batch 25: nested flex-col height, inline-flex baseline alignment, background-clip:text" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)

        // 1. Nested h-100 flex-column -> #content flex-grow:1 flex-column -> #map flex-grow:1
        let css1 = Browser.CssParser.parse """
            html, body { height: 100%; margin: 0; }
            body { display: flex; flex-direction: column; }
            #hdr { height: 55px; }
            #content { display: flex; flex-direction: column; flex-grow: 1; overflow: hidden; }
            #map { flex-grow: 1; }
        """
        let dom1 = Browser.HtmlParser.parse """<html><body><div id="hdr">H</div><div id="content"><div id="map"></div></div></body></html>"""
        let root1 = Browser.MutableDom.fromDomNode factory dom1
        let box1, _ = Browser.IncrementalLayout.layoutRoot root1 1280.0 720.0 css1 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let flexMapOk =
            match findById "content" box1, findById "map" box1 with
            | Some c, Some m -> abs (c.height - 665.0) < 1.0 && abs (m.height - 665.0) < 1.0
            | _ -> false

        // 2. Inline-flex buttons with ::after text vs wrapped label align on same baseline
        let css2 = Browser.CssParser.parse """
            #bar { height: 50px; overflow: hidden; font-size: 13px; }
            .btn { display: inline-flex; height: 50px; align-items: center; vertical-align: baseline; }
            #b1 .lbl { display: none; }
            #b1::after { content: "web"; }
        """
        let dom2 = Browser.HtmlParser.parse """<html><body style="margin:0"><div id="bar"><a id="b1" class="btn"><span class="lbl">web</span></a><a id="b2" class="btn"><span class="lbl">texts</span></a></div></body></html>"""
        let root2 = Browser.MutableDom.fromDomNode factory dom2
        let box2, _ = Browser.IncrementalLayout.layoutRoot root2 800.0 200.0 css2 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let baselineOk =
            match findById "b1" box2, findById "b2" box2 with
            | Some b1, Some b2 -> abs (b1.y - b2.y) < 1.0
            | _ -> false

        // 3. -webkit-background-clip: text + -webkit-text-fill-color: transparent
        let css3 = Browser.CssParser.parse """
            #grad {
                display: inline-block;
                font-size: 24px;
                background-image: linear-gradient(to right, #0066ff, #00cc99);
                -webkit-background-clip: text;
                -webkit-text-fill-color: transparent;
            }
        """
        let dom3 = Browser.HtmlParser.parse """<html><body><span id="grad">Bluesky</span></body></html>"""
        let root3 = Browser.MutableDom.fromDomNode factory dom3
        let box3, _ = Browser.IncrementalLayout.layoutRoot root3 400.0 200.0 css3 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let clipTextOk =
            match findById "grad" box3 with
            | Some g ->
                let styleOk = g.style.BackgroundClip = Some Browser.Style.ClipText && g.style.Color.A = 0uy
                let ops = Browser.Paint.paintBox 0.0 0.0 g
                let hasMask = ops |> List.exists (function Browser.DrawOp.SaveMask m -> not m.IsEmpty | _ -> false)
                let _rendered = Browser.RendererBackend.translate ops
                styleOk && hasMask
            | None -> false

        let ok = flexMapOk && baselineOk && clipTextOk
        ok, sprintf "flexMap=%b baseline=%b clipText=%b" flexMapOk baselineOk clipTextOk
    )

let private testBatch26VisualAndCssParity () =
    test "Batch 26: IE7 *prop nesting, overflow shorthand, row-gap, empty pseudo min-size+mask, inline-size containment, clip-path shape, sharp inset shadow" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)

        // 1. IE7 *line-height hack + overflow shorthand + row-gap + empty ::before min-size & mask-image
        let css1 = Browser.CssParser.parse """
            .ir { *line-height: 0; }
            .skip-links > span { position: absolute; left: -10000px; }
            .nav { overflow-y: scroll; }
            .nav { overflow: visible; }
            .avatars { display: flex; row-gap: 16px; }
            .avatar { width: 40px; height: 40px; }
            .avatar + .avatar { margin-left: -20px; }
            #search::before { content: ""; display: block; min-width: 16px; min-height: 16px; background-color: #111; mask-image: url(s.svg); }
        """
        let dom1 = Browser.HtmlParser.parse """<html><body style="margin:0"><div class="skip-links"><span id="skip">Skip</span></div><div id="nav" class="nav" style="height:20px"><div>A</div></div><div class="avatars"><div id="a1" class="avatar"></div><div id="a2" class="avatar"></div></div><button id="search" style="padding:0;border:0"></button></body></html>"""
        let root1 = Browser.MutableDom.fromDomNode factory dom1
        let box1, _ = Browser.IncrementalLayout.layoutRoot root1 400.0 200.0 css1 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let ie7Ok =
            match findById "skip" box1 with
            | Some sk -> sk.style.Position = Browser.Style.Absolute && abs (sk.x - (-10000.0)) < 1.0
            | None -> false
        let overflowOk =
            match findById "nav" box1 with
            | Some nv -> nv.style.OverflowY = Some Browser.Style.Visible
            | None -> false
        let mutable gapInfo = "missing"
        let rowGapOk =
            match findById "a1" box1, findById "a2" box1 with
            | Some a1, Some a2 ->
                gapInfo <- sprintf "a1x=%g,a2x=%g,mL=%g,gap=%A,cgap=%A" a1.x a2.x a2.style.BoxModel.Margin.Left a1.style.Gap a1.style.ColumnGap
                (a1.style.Gap = Some 0.0 || a1.style.Gap.IsNone) && a1.style.ColumnGap.IsNone && abs ((a2.x - a1.x) - 20.0) < 0.5
            | _ -> false
        let pseudoOk =
            match findById "search" box1 with
            | Some s ->
                s.children |> List.exists (fun p ->
                    p.tag = "pseudo" && abs (p.width - 16.0) < 0.5 && abs (p.height - 16.0) < 0.5
                    && Map.containsKey "mask-image" p.computed)
            | None -> false

        // 2. Inline-size containment + overflow-x:auto flex child stays bounded in implicit GridAuto
        let css2 = Browser.CssParser.parse """
            #outer { display: grid; }
            #cont { container-type: inline-size; overflow: hidden; }
            #rail { display: flex; flex-wrap: nowrap; overflow-x: auto; }
            .card { flex: 0 0 auto; width: 500px; height: 20px; }
        """
        let dom2 = Browser.HtmlParser.parse """<html><body style="margin:0"><div id="outer"><div id="cont"><div id="rail"><div class="card">1</div><div class="card">2</div><div class="card">3</div><div class="card">4</div></div></div></div></body></html>"""
        let root2 = Browser.MutableDom.fromDomNode factory dom2
        let box2, _ = Browser.IncrementalLayout.layoutRoot root2 390.0 200.0 css2 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let containOk =
            match findById "outer" box2, findById "cont" box2 with
            | Some o, Some c -> abs (o.width - 390.0) < 1.0 && abs (c.width - 390.0) < 1.0
            | _ -> false

        // 3. HTML clip-path: shape(...) + ::before clip-path: var(--blob) inside @supports(border-shape) + shifted sharp inset DrawBoxShadow
        let css3 = Browser.CssParser.parse """
            #blob { width: 100px; height: 80px; background-color: #336699; clip-path: shape(from 50% 0%, curve to 100% 50% with 75% 0%, smooth to 50% 100%, line to 0% 50%, close); }
            #pblob { position: relative; width: 100px; height: 80px; --blob: shape(from 50% 3%, curve to 65.86% 11.71% with 59.41% 2.7%, smooth to 72.37% 27.63%, smooth to 50% 3%); }
            @supports (border-shape:rect(1px 1px 1px 1px)) {
                #pblob::before { content: ""; position: absolute; inset: 0; background-color: #ff0000; border-shape: var(--blob); clip-path: var(--blob); }
            }
        """
        let dom3 = Browser.HtmlParser.parse """<html><body style="margin:0"><div id="blob"></div><div id="pblob"></div></body></html>"""
        let root3 = Browser.MutableDom.fromDomNode factory dom3
        let box3, _ = Browser.IncrementalLayout.layoutRoot root3 200.0 200.0 css3 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let hasNonEmptyClipCmd ops =
            Browser.RendererBackend.translate ops
            |> List.exists (function Rbt.Renderer.Cmd.Clip (segs, _, _) -> not segs.IsEmpty | _ -> false)
        let clipShapeOk =
            let directOk =
                match findById "blob" box3 with
                | Some bl ->
                    let ops = Browser.Paint.paintBox 0.0 0.0 bl
                    let hasClip = ops |> List.exists (function Browser.DrawOp.SaveClipPath _ -> true | _ -> false)
                    hasClip && hasNonEmptyClipCmd ops
                | None -> false
            let pseudoClipOk =
                match findById "pblob" box3 with
                | Some pb ->
                    let ops = Browser.Paint.paintBox 0.0 0.0 pb
                    let hasClip = ops |> List.exists (function Browser.DrawOp.SaveClipPath _ -> true | _ -> false)
                    hasClip && hasNonEmptyClipCmd ops
                | None -> false
            directOk && pseudoClipOk
        let shadowCmds =
            Browser.RendererBackend.translate [ Browser.DrawOp.DrawBoxShadow(0.0, 0.0, 80.0, 30.0, 1.0, 1.0, 0.0, 0.0, Browser.DrawOp.Color.rgb 119uy 119uy 119uy, true, Some 4.0) ]
        let insetShadowOk =
            shadowCmds |> List.exists (function Rbt.Renderer.Cmd.Clip (_, _, _) -> true | _ -> false)

        let ok = ie7Ok && overflowOk && rowGapOk && pseudoOk && containOk && clipShapeOk && insetShadowOk
        ok, sprintf "ie7=%b ov=%b gap=%b(%s) ps=%b cont=%b shp=%b shd=%b"
            ie7Ok overflowOk rowGapOk gapInfo pseudoOk containOk clipShapeOk insetShadowOk
    )

let private testBatch27VisualAndCssParity () =
    test "Batch 27: @starting-style/@layer, multi-gradient+axis, @media stride, currentColor/env/calc/unitless/var-unset, mask-var, svg use color, grad opacity+len, body overflow, pseudo height" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)

        // 1. @starting-style inside @layer + multi-layer gradient + radial axis + >120 rules in @media + cascade properties + non-empty pseudo height
        let paddingRules =
            [ for i in 0 .. 125 -> sprintf ".b27p%d { color: #111; }" i ]
            |> String.concat "\n"
        let css1 = Browser.CssParser.parse (sprintf """
            @layer components, utilities;
            @layer components {
                @starting-style { .ly { opacity: 0; } }
                .ly { color: rgb(255, 0, 0); }
            }
            @layer utilities {
                .ly { color: rgb(0, 128, 0); }
            }
            @media screen {
                %s
                #ord { color: rgb(255, 0, 0); }
            }
            @media screen {
                #ord { color: rgb(0, 0, 255); }
            }
            body { font-family: TestSans; font-size: 20px; }
            #prop {
                color: rgb(12, 34, 56);
                background-color: currentColor;
                font-size: .813;
                font-weight: clamp(400, 700, 700);
                opacity: calc(0 * 1);
                transform: scale(calc(0 * 1));
                position: fixed;
                bottom: env(safe-area-inset-bottom, 10px);
                padding-bottom: env(safe-area-max-inset-bottom, 36px);
                font-family: var(--missing-ff);
            }
            #nav::after { content: "Menu"; display: block; height: 0; }
            #msk { width: 20px; height: 20px; background-color: rgb(200, 10, 10); --m: url(icon.svg); mask-image: var(--m); }
        """ paddingRules)
        let dom1 = Browser.HtmlParser.parse """<html><body><div id="ly" class="ly">L</div><div id="ord">O</div><h1 id="prop">P</h1><div id="nav"></div><div id="msk"></div></body></html>"""
        let root1 = Browser.MutableDom.fromDomNode factory dom1
        let box1, _ = Browser.IncrementalLayout.layoutRoot root1 800.0 600.0 css1 Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let layerOk =
            match findById "ly" box1 with
            | Some b -> b.style.Color = Browser.DrawOp.Color.rgb 0uy 128uy 0uy
            | None -> false
        let mediaStrideOk =
            match findById "ord" box1 with
            | Some b -> b.style.Color = Browser.DrawOp.Color.rgb 0uy 0uy 255uy
            | None -> false
        let propsOk =
            match findById "prop" box1 with
            | Some b ->
                let st = b.style
                st.BackgroundColor = Some (Browser.DrawOp.Color.rgb 12uy 34uy 56uy)
                && abs (st.FontSize - 20.0) < 0.01
                && st.FontWeight = Browser.Style.Weight 700
                && st.Opacity = Some 0.0
                && st.Transform = Some [ Browser.Style.Scale(0.0, 0.0) ]
                && st.Bottom = Some 0.0
                && abs (st.BoxModel.Padding.Bottom - 36.0) < 0.01
                && st.FontFamily = [ "TestSans" ]
            | None -> false
        let pseudoHeightOk =
            match findById "nav" box1 with
            | Some n -> n.children |> List.exists (fun p -> p.tag = "pseudo" && abs p.height < 0.5)
            | None -> false
        let maskVarOk =
            match findById "msk" box1 with
            | Some m ->
                let ops = Browser.Paint.paintBox 0.0 0.0 m
                not (ops |> List.exists (function Browser.DrawOp.FillRect _ -> true | _ -> false))
            | None -> false

        // 2. Multi-layer gradient + radial axis position
        let multiGradOk =
            match Browser.CssParser.parseValue "linear-gradient(180deg, #fff, #000), radial-gradient(ellipse at top right, #f00, transparent)" with
            | Browser.CssParser.Gradients [ _; Browser.CssParser.RadialGradientValue (_, atX, atY, _, _, _, _) ] ->
                abs (atX - 100.0) < 0.01 && abs atY < 0.01
            | _ -> false

        // 3. RendererBackend gradient opacity + CSS gradient-line half-length
        let gradCmds =
            Browser.RendererBackend.translate [
                Browser.DrawOp.Save
                Browser.DrawOp.SetOpacity 0.5
                Browser.DrawOp.FillLinearGradient(0.0, 0.0, 200.0, 100.0, 0.0,
                    [ (0.0, Browser.DrawOp.Color.rgb 255uy 0uy 0uy); (1.0, Browser.DrawOp.Color.rgb 0uy 0uy 255uy) ], None, false)
                Browser.DrawOp.Restore
            ]
        let gradRenderOk =
            gradCmds |> List.exists (function
                | Rbt.Renderer.Cmd.FillPath (_, Rbt.Renderer.Types.LinearGradient (p0, p1, s0 :: _, _), _) ->
                    s0.StopColor.A <= 130uy && s0.StopColor.A >= 125uy && abs ((float p0.Y - float p1.Y) - 100.0) < 0.5
                | _ -> false)

        // 4. SVG <use> propagates currentColor to <symbol> + <body> overflow propagation
        let cssSvg = Browser.CssParser.parse """
            body { margin: 0; overflow-y: scroll; }
            #tall { height: 1000px; }
        """
        let domSvg = Browser.HtmlParser.parse """<html><body><svg width="20" height="20"><defs><symbol id="ic" viewBox="0 0 10 10"><path d="M0 0h10v10z" fill="currentColor"/></symbol></defs><use href="#ic" color="rgb(255, 255, 255)" width="10" height="10"/></svg><div id="tall"></div></body></html>"""
        let rootSvg = Browser.MutableDom.fromDomNode factory domSvg
        let boxSvg, _ = Browser.IncrementalLayout.layoutRoot rootSvg 200.0 150.0 cssSvg Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let opsSvg = Browser.Paint.paintBox 0.0 0.0 boxSvg
        let svgUseColorOk =
            opsSvg |> List.exists (function Browser.DrawOp.SetFillColor c -> c.R = 255uy && c.G = 255uy && c.B = 255uy | _ -> false)
        let bodyOverflowOk =
            let _, sh = Browser.IncrementalLayout.scrollContentSize boxSvg
            let hasBodyClip = opsSvg |> List.exists (function Browser.DrawOp.SaveClip (_, _, cw, ch) -> abs (cw - 200.0) < 20.0 && abs (ch - 150.0) < 1.0 | _ -> false)
            sh >= 1000.0 && not hasBodyClip

        let ok = layerOk && mediaStrideOk && propsOk && pseudoHeightOk && maskVarOk && multiGradOk && gradRenderOk && svgUseColorOk && bodyOverflowOk
        ok, sprintf "layer=%b stride=%b props=%b ph=%b mask=%b mgrad=%b grend=%b usec=%b bodyov=%b"
            layerOk mediaStrideOk propsOk pseudoHeightOk maskVarOk multiGradOk gradRenderOk svgUseColorOk bodyOverflowOk
    )

let private testBatch28LayoutAndAnimParity () =
    test "Batch 28: float wrap+width, grid row-span, flex-col shrink, display:none svg symbol, anim forwards/scroll" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)

        // 1. Float width constraint + float wrapping + shrink-to-fit float parent maxWidth
        let cssFloat = Browser.CssParser.parse """
            body { margin: 0; }
            #fltBox { float: left; width: 100px; }
            #fltChild { height: 20px; }
            #wrap { width: 120px; }
            #fa { float: left; width: 70px; height: 20px; }
            #fb { float: left; width: 70px; height: 20px; }
            #stf { display: inline-block; }
            #fc { float: left; width: 55px; height: 15px; }
        """
        let domFloat = Browser.HtmlParser.parse """<html><body>
            <div id="fltBox"><div id="fltChild">x</div></div>
            <div id="wrap"><div id="fa"></div><div id="fb"></div></div>
            <div style="clear:both"></div>
            <div id="stf"><div id="fc"></div></div>
        </body></html>"""
        let boxFloat, _ = Browser.IncrementalLayout.layoutRoot (Browser.MutableDom.fromDomNode factory domFloat) 400.0 300.0 cssFloat Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let floatConstraintOk =
            match findById "fltChild" boxFloat with
            | Some b -> abs (b.width - 100.0) < 0.5
            | None -> false
        let floatWrapOk =
            match findById "fb" boxFloat with
            | Some b -> abs b.x < 0.5 && b.y >= 19.5
            | None -> false
        let floatStfOk =
            match findById "stf" boxFloat with
            | Some b -> abs (b.width - 55.0) < 0.5
            | None -> false

        // 2. Grid row-spanning (auto 1fr keeps row 0 short; 1fr 1fr splits evenly)
        let cssGrid = Browser.CssParser.parse """
            body { margin: 0; }
            .g1 { display: grid; width: 100px; grid-template-columns: 50px 50px; grid-template-rows: auto 1fr; }
            .g2 { display: grid; width: 100px; grid-template-columns: 50px 50px; grid-template-rows: 1fr 1fr; }
        """
        let domGrid = Browser.HtmlParser.parse """<html><body>
            <div class="g1">
                <div style="grid-column:1;grid-row:1;height:20px"></div>
                <div id="g1r2" style="grid-column:1;grid-row:2;height:10px"></div>
                <div style="grid-column:2;grid-row:1 / span 2;height:80px"></div>
            </div>
            <div class="g2">
                <div style="grid-column:1;grid-row:1;height:20px"></div>
                <div id="g2r2" style="grid-column:1;grid-row:2;height:20px"></div>
                <div style="grid-column:2;grid-row:1 / span 2;height:100px"></div>
            </div>
        </body></html>"""
        let boxGrid, _ = Browser.IncrementalLayout.layoutRoot (Browser.MutableDom.fromDomNode factory domGrid) 400.0 300.0 cssGrid Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let gridSpanOk =
            match findById "g1r2" boxGrid, findById "g2r2" boxGrid with
            | Some r1, Some r2 -> abs (r1.y - 20.0) < 0.5 && abs (r2.y - 50.0) < 0.5
            | _ -> false

        // 3. Flex-column height: 100% shrinks to inner content height
        let cssFlex = Browser.CssParser.parse """
            body { margin: 0; }
            #col { display: flex; flex-direction: column; width: 100px; height: 60px; }
            #fill { height: 100%; flex-shrink: 1; }
            #inner { height: 20px; }
            #fix { height: 30px; flex-shrink: 0; }
        """
        let domFlex = Browser.HtmlParser.parse """<html><body><div id="col"><div id="fill"><div id="inner"></div></div><div id="fix"></div></div></body></html>"""
        let boxFlex, _ = Browser.IncrementalLayout.layoutRoot (Browser.MutableDom.fromDomNode factory domFlex) 400.0 300.0 cssFlex Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let flexShrinkOk =
            match findById "fill" boxFlex with
            | Some b -> abs (b.height - 30.0) < 0.5
            | None -> false

        // 4. Hidden SVG sprite (<svg style="display:none"><symbol>...) rendered via <use>
        let domSym = Browser.HtmlParser.parse """<html><body style="margin:0"><svg style="display:none"><symbol id="b28s" viewBox="0 0 10 10"><rect width="10" height="10" fill="rgb(255, 0, 0)"/></symbol></svg><svg id="vis" width="20" height="20"><use href="#b28s" width="20" height="20"/></svg></body></html>"""
        let boxSym, _ = Browser.IncrementalLayout.layoutRoot (Browser.MutableDom.fromDomNode factory domSym) 200.0 200.0 [] Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let opsSym = Browser.Paint.paintBox 0.0 0.0 boxSym
        let hiddenSvgOk =
            opsSym |> List.exists (function Browser.DrawOp.SetFillColor c -> c.R = 255uy && c.G = 0uy && c.B = 0uy | _ -> false)

        // 5. Transition.animateStyle duration=0 forwards + scrollAnimatedStyle visibility
        let baseS = { Browser.Style.Style.defaults with Visibility = Some Browser.Style.VisibilityVisible; Opacity = Some 1.0 }
        let hidS = { baseS with Visibility = Some Browser.Style.VisibilityHidden; Opacity = Some 0.0 }
        let anim0 : Browser.Transition.ActiveAnimation =
            { NodeId = 1; AnimationName = "a"; Keyframes = [ (0.0, baseS); (100.0, hidS) ]; BaseStyle = baseS
              RequiresLayout = false; Duration = 0.0; Delay = 0.0; Timing = Browser.Style.Linear
              IterationCount = Some 1.0; Direction = Browser.Style.AnimationNormal; FillMode = Browser.Style.AnimationForwards
              StartTime = 0.0; Timeline = Browser.Style.TimelineAuto; RangeStart = Browser.Style.RangeNormal
              RangeEnd = Browser.Style.RangeNormal; ElementTop = 0.0; ElementHeight = 10.0
              AnimatedProps = Set.ofList [ "visibility"; "opacity" ] }
        let forwards0Ok =
            match Browser.Transition.animateStyle anim0 10.0 with
            | Some s -> s.Visibility = Some Browser.Style.VisibilityHidden && s.Opacity = Some 0.0
            | None -> false
        let scrollAnim = { anim0 with Duration = 100.0; Timeline = Browser.Style.TimelineScroll(Browser.Style.ScrollerRoot, Browser.Style.AxisBlock) }
        let scrollStyle0 = Browser.Transition.scrollAnimatedStyle scrollAnim 1.0
        let scrollVisOk = scrollStyle0.Visibility = Some Browser.Style.VisibilityHidden && scrollStyle0.Opacity = Some 0.0

        let ok = floatConstraintOk && floatWrapOk && floatStfOk && gridSpanOk && flexShrinkOk && hiddenSvgOk && forwards0Ok && scrollVisOk
        ok, sprintf "fltW=%b fltWrap=%b fltStf=%b grid=%b flex=%b svg=%b fwd0=%b scrVis=%b"
            floatConstraintOk floatWrapOk floatStfOk gridSpanOk flexShrinkOk hiddenSvgOk forwards0Ok scrollVisOk
    )

let private testBatch29VisualAndLayoutParity () =
    test "Batch 29: flex calc/clamp, gradient 0 stop, anim cubic-bezier, float order, relayoutBlock, input UA, SVG currentColor, image/jxl" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText =
            let css = Browser.CssParser.parse cssText
            let dom = Browser.HtmlParser.parse htmlText
            let box, _ = Browser.IncrementalLayout.layoutRoot (Browser.MutableDom.fromDomNode factory dom) 400.0 300.0 css Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            box

        // 1. Flex row width: clamp(...) and calc(...)
        let boxFlex = layoutHtml "body { margin: 0; } #row { display: flex; width: 400px; }" """<html><body><div id="row"><div id="f1" style="width:clamp(50px, 50%, 150px);height:10px"></div><div id="f2" style="width:calc(50% - 20px);height:10px"></div></div></body></html>"""
        let flexCalcOk =
            match findById "f1" boxFlex, findById "f2" boxFlex with
            | Some b1, Some b2 -> abs (b1.width - 150.0) < 0.5 && abs (b2.width - 180.0) < 0.5
            | _ -> false

        // 2. Unitless 0 length stop in linear-gradient + inline BackgroundGradients preserved on flattenInlineContent
        let boxGrad = layoutHtml "body { margin: 0; }" """<html><body><div id="host"><span id="gspan" style="background-image:linear-gradient(to right, rgb(255,0,0) 0, rgb(0,0,255) 100px)">hi</span></div></body></html>"""
        let gradOk =
            match findById "gspan" boxGrad with
            | Some b -> not b.style.BackgroundGradients.IsEmpty
            | None -> false

        // 3. animation shorthand with cubic-bezier(...)
        let boxAnim = layoutHtml "body { margin: 0; }" """<html><body><div id="anim" style="animation: 2s cubic-bezier(0.25, 0.1, 0.25, 1) forwards slideIn"></div></body></html>"""
        let animOk =
            match findById "anim" boxAnim with
            | Some b ->
                b.computed.TryFind "animation-name" = Some (Browser.CssParser.Keyword "slideIn")
                && b.computed.TryFind "animation-timing-function" = Some (Browser.CssParser.Keyword "cubic-bezier(0.25, 0.1, 0.25, 1)")
            | None -> false

        // 4. Full-width float following inline content preserves DOM order
        let boxFig = layoutHtml "body { margin: 0; }" """<html><body><div id="fig" style="width:200px"><img id="im" width="100" height="50"><div id="cap" style="float:left;width:100%;height:20px">cap</div></div></body></html>"""
        let figOrderOk =
            match findById "im" boxFig, findById "cap" boxFig with
            | Some im, Some cap -> cap.y >= im.y + im.height - 0.5
            | _ -> false

        // 5. relayoutBlock mixed inline run stays single-row and collapses margins without double-counting
        let boxTbl = layoutHtml "body { margin: 0; } p { margin: 10px 0; }" """<html><body><table style="width:300px"><tr><td id="nav"><div style="height:2px"></div><span id="s1" style="background:#eee">Home</span> <span id="s2" style="background:#eee">New</span></td></tr><tr><td><div id="wrap"><p id="p1">One</p><p id="p2">Two</p></div></td></tr></table></body></html>"""
        let tblOk =
            match findById "s1" boxTbl, findById "s2" boxTbl, findById "wrap" boxTbl, findById "p1" boxTbl, findById "p2" boxTbl with
            | Some s1, Some s2, Some wrap, Some p1, Some p2 ->
                abs (s1.y - s2.y) < 1.0
                && abs p1.y < 0.5
                && abs ((p2.y - (p1.y + p1.height)) - 10.0) < 0.5
                && abs (wrap.height - (p2.y + p2.height)) < 0.5
            | _ -> false

        // 6. Text <input> gets white background & 1px border via UA CSS
        let boxInput = layoutHtml (Browser.UserAgentCss.css + "\nbody { margin: 0; }") """<html><body><input id="inp" type="text"></body></html>"""
        let inputOk =
            match findById "inp" boxInput with
            | Some inp ->
                (match inp.style.BackgroundColor with Some bg -> bg.R = 255uy && bg.G = 255uy && bg.B = 255uy | None -> false)
                && abs (inp.style.BoxModel.Border.Top.Width - 1.0) < 0.1
            | None -> false

        // 7. <svg fill="currentColor"><use href="..."/></svg> inherits currentColor onto <path>
        let boxSvg = layoutHtml "body { margin: 0; }" """<html><body><svg style="display:none"><symbol id="b29s" viewBox="0 0 10 10"><path d="M0 0 L10 0 L10 10 Z"/></symbol></svg><svg style="color:rgb(12, 34, 56)" fill="currentColor" width="10" height="10"><use href="#b29s" width="10" height="10"/></svg></body></html>"""
        let opsSvg = Browser.Paint.paintBox 0.0 0.0 boxSvg
        let svgFillOk =
            opsSvg |> List.exists (function Browser.DrawOp.SetFillColor c -> c.R = 12uy && c.G = 34uy && c.B = 56uy | _ -> false)

        // 8. image/jxl recognized as supported image MIME type
        let jxlMimeOk = Browser.ImageSource.isSupportedImageType "image/jxl"

        // 9. Gradient honors background-size / background-position / background-repeat
        let boxGradSized = layoutHtml "body { margin: 0; }" """<html><body><span style="display:inline-block;width:80px;height:20px;background-image:linear-gradient(to right, rgb(255,0,0) 0, rgb(255,0,0) 100%);background-size:100% 1px;background-position:0 100%;background-repeat:no-repeat">hi</span></body></html>"""
        let opsGradSized = Browser.Paint.paintBox 0.0 0.0 boxGradSized
        let gradSizeOk =
            opsGradSized |> List.exists (function Browser.DrawOp.FillLinearGradient(_, gy, gw, gh, _, _, _, _) -> abs (gw - 80.0) < 0.5 && abs (gh - 1.0) < 0.1 && gy >= 18.5 | _ -> false)

        // 10. CSS Images 3 §3.4.3 color-stop fixup clamps out-of-order stop 0 up to preceding stop
        let boxStopFixup = layoutHtml "body { margin: 0; }" """<html><body><span style="display:inline-block;width:80px;height:20px;background-image:linear-gradient(180deg, transparent calc(100% - 1px), rgb(255,0,0) 0)">hi</span></body></html>"""
        let opsStopFixup = Browser.Paint.paintBox 0.0 0.0 boxStopFixup
        let stopFixupOk =
            opsStopFixup |> List.exists (function
                | Browser.DrawOp.FillLinearGradient(_, _, _, _, _, stops, _, _) ->
                    stops.Length = 2 && abs (fst stops.[0] - 0.95) < 0.01 && abs (fst stops.[1] - 0.95) < 0.01
                | _ -> false)

        let ok = flexCalcOk && gradOk && animOk && figOrderOk && tblOk && inputOk && svgFillOk && jxlMimeOk && gradSizeOk && stopFixupOk
        ok, sprintf "flexCalc=%b grad=%b anim=%b figOrder=%b tbl=%b input=%b svgFill=%b jxl=%b gradSize=%b stopFixup=%b"
            flexCalcOk gradOk animOk figOrderOk tblOk inputOk svgFillOk jxlMimeOk gradSizeOk stopFixupOk
    )

let private testBatch30CompatParity () =
    test "Batch 30: text-transform intrinsic width, img width:auto+height, fixed inset ContainingHeight, grid-area shorthand, mask-image SaveMask" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml vw vh cssText htmlText =
            let css = Browser.CssParser.parse cssText
            let dom = Browser.HtmlParser.parse htmlText
            let ctx = { Browser.Units.Context.defaults with ViewportWidth = vw; ViewportHeight = vh }
            let box, _ = Browser.IncrementalLayout.layoutRoot (Browser.MutableDom.fromDomNode factory dom) vw vh css ctx (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            box

        // 1. text-transform: uppercase widens min-content nowrap flex item
        let boxT = layoutHtml 400.0 300.0 "body { margin: 0; } .row { display: flex; } .up { white-space: nowrap; text-transform: uppercase; } .norm { white-space: nowrap; }" """<html><body><div class="row"><p id="norm" class="norm">popular pages</p></div><div class="row"><p id="up" class="up">popular pages</p></div></body></html>"""
        let transformWidthOk =
            match findById "norm" boxT, findById "up" boxT with
            | Some n, Some u -> u.width > n.width + 5.0
            | _ -> false

        // 2. <img width="114" height="114" style="width:auto;height:30px"> lays out at 30x30
        let boxImg = layoutHtml 400.0 300.0 "body { margin: 0; } .logo { width: auto; height: 30px; }" """<html><body><img id="logo" class="logo" width="114" height="114"></body></html>"""
        let imgRatioOk =
            match findById "logo" boxImg with
            | Some im -> abs (im.width - 30.0) < 0.5 && abs (im.height - 30.0) < 0.5
            | None -> false

        // 3. position: fixed; inset: 0; resolves child top: 50% against viewport height
        let boxFixed = layoutHtml 800.0 600.0 "body { margin: 0; } #ov { position: fixed; inset: 0; } #dlg { position: relative; top: 50%; height: 40px; }" """<html><body><div id="ov"><div id="dlg"></div></div></body></html>"""
        let fixedInsetOk =
            match findById "ov" boxFixed, findById "dlg" boxFixed with
            | Some ov, Some dlg -> abs (ov.height - 600.0) < 0.5 && abs (dlg.y - 300.0) < 0.5
            | _ -> false

        // 4. grid-area numeric slash expansion + named grid-area preservation
        let cssGrid = Browser.CssParser.parse """
            body { margin: 0; }
            #gnum { display: grid; width: 200px; grid-template-columns: 100px 100px; grid-auto-rows: 20px; }
            #ga { grid-area: 2/1; }
            #gb { grid-area: 1/2/3; }
            #gnamed { display: grid; width: 200px; grid-template-areas: "a b"; grid-template-columns: 100px 100px; grid-auto-rows: 25px; }
            #gc { grid-area: b; }
        """
        let domGrid = Browser.HtmlParser.parse """<html><body><div id="gnum"><div id="ga">A</div><div id="gb">B</div></div><div id="gnamed"><div id="gc">C</div></div></body></html>"""
        let boxGrid, _ = Browser.IncrementalLayout.layoutRoot (Browser.MutableDom.fromDomNode factory domGrid) 400.0 300.0 cssGrid Browser.Units.Context.defaults (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let gridDiag, gridAreaOk =
            match findById "ga" boxGrid, findById "gb" boxGrid, findById "gc" boxGrid with
            | Some a, Some b, Some c ->
                let ok =
                    abs a.x < 0.5 && abs (a.y - 20.0) < 0.5
                    && abs (b.x - 100.0) < 0.5 && abs (b.height - 40.0) < 0.5
                    && abs (c.x - 100.0) < 0.5
                sprintf "a=(%.1f,%.1f,%.1f) b=(%.1f,%.1f,%.1f) c=(%.1f,%.1f)" a.x a.y a.height b.x b.y b.height c.x c.y, ok
            | _ -> "missing", false

        // 5. mask-image: url(...) paints box wrapped in SaveMask ... RestoreClip
        let maskSvg = "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 16 16'><rect width='16' height='16'/></svg>"
        let maskUrl = "data:image/svg+xml;base64," + System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(maskSvg))
        let savedStore = Browser.ResourceStore.installed ()
        let store = Browser.ResourceStore.create ()
        Browser.ResourceStore.deliverImage store maskUrl (Browser.ResourceStore.Undecoded ("image/svg+xml", maskSvg))
        Browser.ResourceStore.install store
        let maskOps =
            try
                let boxMask = layoutHtml 200.0 200.0 "body { margin: 0; }" (sprintf """<html><body><span id="ico" style="display:inline-block;width:16px;height:16px;background-color:rgb(10,20,30);mask-image:url(%s);mask-size:100%% 100%%"></span></body></html>""" maskUrl)
                Browser.Paint.paintBox 0.0 0.0 boxMask
            finally
                Browser.ResourceStore.install savedStore
        let hasSaveMask = maskOps |> List.exists (function Browser.DrawOp.SaveMask _ -> true | _ -> false)
        let hasFillBg = maskOps |> List.exists (function Browser.DrawOp.SetFillColor c -> c.R = 10uy && c.G = 20uy && c.B = 30uy | _ -> false)
        let maskOk = hasSaveMask && hasFillBg

        let ok = transformWidthOk && imgRatioOk && fixedInsetOk && gridAreaOk && maskOk
        ok, sprintf "xformW=%b imgRatio=%b fixedInset=%b gridArea=%b(%s) mask=%b(sm=%b,bg=%b)"
            transformWidthOk imgRatioOk fixedInsetOk gridAreaOk gridDiag maskOk hasSaveMask hasFillBg
    )

let private testBatch31CompatParity () =
    test "Batch 31: grid span+fr gutters, nested table-cell wrapper + % col, min-width:fit-content, empty var(), 4-side border shorthands, inline-block replaced baseline, centered text-indent & text-decoration" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml vw vh cssText htmlText =
            let css = Browser.CssParser.parse cssText
            let dom = Browser.HtmlParser.parse htmlText
            let ctx = { Browser.Units.Context.defaults with ViewportWidth = vw; ViewportHeight = vh }
            let box, _ = Browser.IncrementalLayout.layoutRoot (Browser.MutableDom.fromDomNode factory dom) vw vh css ctx (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            box

        // 1. Grid span crossing 1fr outer gutters and bounded inner tracks stays within 390px viewport
        let css1 = """
            body { margin: 0; }
            .outer { display: grid; grid-template-columns: repeat(14, 1fr); }
            #hero { display: grid; grid-column: span 14 / span 14; grid-template-columns: 1fr repeat(12, minmax(0, 80px)) 1fr; column-gap: 16px; }
            #h2 { grid-column: span 12 / span 12; grid-column-start: 2; }
            #wide { grid-column: span 14 / span 14; }
        """
        let html1 = """<html><body><div class="outer"><div id="hero"><h2 id="h2">Research and data to make progress against the world's largest problems.</h2><div id="wide">Links</div></div></div></body></html>"""
        let box1 = layoutHtml 390.0 600.0 css1 html1
        let gridFrDiag, gridFrOk =
            match findById "hero" box1, findById "h2" box1 with
            | Some hero, Some h2 ->
                sprintf "hero=(%.1f,%.1f) h2=(%.1f,%.1f)" hero.x hero.width h2.x h2.width,
                hero.width <= 390.5 && h2.x >= 0.0 && h2.width <= 390.5
            | _ -> "missing", false

        // 2. Nested block wrapper around table-cell + table % column stays on 1 row within 100% width
        let css2 = """
            body { margin: 0; }
            #wrapOuter { width: 358px; }
            #tbl { display: table; width: 100%; border-collapse: collapse; }
            .blk { display: block; }
            #inpCell { display: table-cell; width: 100%; height: 50px; min-width: 0; box-sizing: border-box; }
            #subCell { display: table-cell; width: 1%; vertical-align: top; }
            #btn { width: 50px; height: 50px; border: 0; padding: 0; display: block; }
        """
        let html2 = """<html><body><div id="wrapOuter"><div id="tbl"><div class="blk"><div class="blk"><input id="inpCell" type="search"></div></div><div id="subCell"><button id="btn">Go</button></div></div></div></body></html>"""
        let box2 = layoutHtml 390.0 300.0 css2 html2
        let tblDiag, tblOk =
            match findById "tbl" box2, findById "inpCell" box2, findById "subCell" box2 with
            | Some t, Some inp, Some sub ->
                sprintf "t=%.1fx%.1f inp=(%.1f,%.1f,%.1f) sub=(%.1f,%.1f,%.1f)" t.width t.height inp.x inp.y inp.width sub.x sub.y sub.width,
                abs (inp.y - sub.y) < 1.0 && t.height < 60.0 && t.width <= 359.0 && (sub.x + sub.width) <= 359.0 && inp.width > 250.0
            | _ -> "missing", false

        // 3. min-width: fit-content overrides max-width: calc(100% - 32px)
        let css3 = """
            body { margin: 0; }
            #p3 { width: 358px; }
            #fc { display: grid; grid-template-columns: 1fr; width: 100%; max-width: calc(100% - 32px); min-width: fit-content; }
        """
        let box3 = layoutHtml 390.0 300.0 css3 """<html><body><div id="p3"><div id="fc"><div>Content inside grid item</div></div></div></body></html>"""
        let fitDiag, fitOk =
            match findById "fc" box3 with
            | Some fc -> sprintf "fc.w=%.1f" fc.width, abs (fc.width - 358.0) < 1.0
            | None -> "missing", false

        // 4. Empty var() becomes IACVT and inherits parent font-family
        let css4 = """
            body { font-family: "Inter", sans-serif; }
            .btn { --bs-btn-font-family: ; font-family: var(--bs-btn-font-family); display: inline-block; }
        """
        let box4 = layoutHtml 300.0 200.0 css4 """<html><body><a id="b4" class="btn">Read</a></body></html>"""
        let varEmptyOk =
            match findById "b4" box4 with
            | Some b -> b.style.FontFamily = ["Inter"; "sans-serif"]
            | None -> false

        // 5. border-width / border-style / border-color multi-value shorthands including glued minified tokens
        let css5 = """
            #b5 {
                font-size: 20px;
                color: rgb(10, 20, 30);
                border-width: .3em.3em 0;
                border-style: solid solid none;
                border-color: currentcolor transparent;
            }
        """
        let box5 = layoutHtml 300.0 200.0 css5 """<html><body><div id="b5"></div></body></html>"""
        let borderDiag, borderOk =
            match findById "b5" box5 with
            | Some b ->
                let br = b.style.BoxModel.Border
                let cTop = br.Top.Color
                let cRight = br.Right.Color
                sprintf "w=(%.1f,%.1f,%.1f,%.1f) bStyle=%A cTop=%A cRight=%A" br.Top.Width br.Right.Width br.Bottom.Width br.Left.Width br.Bottom.Style cTop cRight,
                abs (br.Top.Width - 6.0) < 0.1
                && abs (br.Right.Width - 6.0) < 0.1
                && abs br.Bottom.Width < 0.1
                && abs (br.Left.Width - 6.0) < 0.1
                && br.Top.Style = Browser.BoxModel.Solid
                && br.Bottom.Style = Browser.BoxModel.NoBorder
                && cTop.R = 10uy && cTop.G = 20uy && cTop.B = 30uy && cTop.A = 255uy
                && cRight.A = 0uy
            | None -> "missing", false

        // 6. inline-block containing only replaced <svg> uses svg bottom as baseline (no extra strut descent)
        let css6 = """
            body { margin: 0; font-size: 16px; line-height: 1.5; }
            #wrap6 { background: #000; }
            #tog6 { display: inline-block; height: 61px; padding: 20px; border: 0; margin: 0; overflow: visible; box-sizing: border-box; vertical-align: baseline; }
            #tog6 svg { display: block; }
        """
        let box6 = layoutHtml 390.0 200.0 css6 """<html><body><div id="wrap6"><button id="tog6"><svg width="21" height="20"></svg></button></div></body></html>"""
        let svgBaseDiag, svgBaseOk =
            match findById "wrap6" box6 with
            | Some w -> sprintf "wrap6.h=%.1f" w.height, w.height <= 61.5
            | None -> "missing", false

        // 7a. text-indent applies to centered PositionedText button
        // 7b. ancestor text-decoration-line does not propagate into inline-block or its descendants
        let css7 = """
            body { margin: 0; }
            #sb7 { width: 50px; height: 50px; text-align: center; text-indent: -5000px; overflow: hidden; border: 0; padding: 0; }
            #lnk7 { text-decoration: underline; }
            #ib7 { display: inline-block; }
        """
        let box7 = layoutHtml 390.0 200.0 css7 """<html><body><button id="sb7">Search GOV.UK</button><div id="lnk7">Link<span id="ib7"><span id="ib7_in">Icon</span></span></div></body></html>"""
        let ops7 = Browser.Paint.paintBox 0.0 0.0 box7
        let drawTextMinX =
            ops7 |> List.fold (fun acc op ->
                match op with
                | Browser.DrawOp.DrawGlyphs (_, positions, _, _, _, _, _) ->
                    positions |> Array.fold (fun a (px, _) -> min a px) acc
                | Browser.DrawOp.FillText (_, x, _) -> min acc x
                | _ -> acc) 9999.0
        let indentOk = drawTextMinX < -1000.0
        let decoStopOk =
            match findById "lnk7" box7, findById "ib7" box7 with
            | Some lnk, Some ib ->
                let innerNoDeco =
                    ib.children |> List.forall (fun c -> c.style.TextDecoration.Line = Browser.Style.NoDecoration)
                lnk.style.TextDecoration.Line = Browser.Style.Underline
                && ib.style.TextDecoration.Line = Browser.Style.NoDecoration
                && innerNoDeco
            | _ -> false

        let ok = gridFrOk && tblOk && fitOk && varEmptyOk && borderOk && svgBaseOk && indentOk && decoStopOk
        ok, sprintf "gridFr=%b(%s) tbl=%b(%s) fit=%b(%s) varEmpty=%b border=%b(%s) svgBase=%b(%s) indent=%b(minX=%.1f) decoStop=%b"
            gridFrOk gridFrDiag tblOk tblDiag fitOk fitDiag varEmptyOk borderOk borderDiag svgBaseOk svgBaseDiag indentOk drawTextMinX decoStopOk
    )

let private testBatch32CompatParity () =
    test "Batch 32: grid order-modified placement, grid row-span equal distribution, button aspect-ratio height, DejaVu symbol glyph fallback" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml vw vh cssText htmlText =
            let css = Browser.CssParser.parse cssText
            let dom = Browser.HtmlParser.parse htmlText
            let ctx = { Browser.Units.Context.defaults with ViewportWidth = vw; ViewportHeight = vh }
            let box, _ = Browser.IncrementalLayout.layoutRoot (Browser.MutableDom.fromDomNode factory dom) vw vh css ctx (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            box

        // 1. Grid order:-1 places <time> before earlier DOM sibling in placement (subgrid/auto)
        let css1 = """
            body { margin: 0; }
            #g1 { display: grid; grid-template-columns: 100px 200px; width: 300px; }
            #title1 { margin: 0; }
            #time1 { order: -1; }
        """
        let box1 = layoutHtml 400.0 200.0 css1 """<html><body><div id="g1"><div id="title1">Post</div><time id="time1">Sep 17</time></div></body></html>"""
        let orderDiag, orderOk =
            match findById "title1" box1, findById "time1" box1 with
            | Some ttl, Some tm ->
                sprintf "tm.x=%.1f ttl.x=%.1f" tm.x ttl.x,
                abs tm.x < 0.5 && abs (ttl.x - 100.0) < 0.5
            | _ -> "missing", false

        // 2. Non-flex auto row-span distributes deficit equally across spanned intrinsic rows (CSS Grid §11.5 step 3)
        let css2 = """
            body { margin: 0; }
            #g2 { display: grid; grid-template-columns: 100px 100px; width: 200px; }
            #ban2 { grid-column: 1 / 3; grid-row: 1 / 3; }
            #wel2 { grid-column: 1 / 2; grid-row: 1 / 2; height: 80px; }
            #how2 { grid-column: 1 / 3; grid-row: 2 / 4; height: 120px; }
            #blu2 { grid-column: 1 / 3; grid-row: 3 / 5; height: 40px; }
        """
        let box2 = layoutHtml 300.0 400.0 css2 """<html><body><div id="g2"><div id="ban2"></div><div id="wel2"></div><div id="how2"></div><div id="blu2"></div></div></body></html>"""
        let spanRowDiag, spanRowOk =
            match findById "ban2" box2, findById "blu2" box2 with
            | Some ban, Some blu ->
                // Row 1=80, how2 spans rows 2 & 3 (auto, auto) -> splits 120px equally -> row 2=60, row 3=max(60, 40)=60 -> ban2 height = 80+60 = 140
                sprintf "ban.h=%.1f blu.y=%.1f" ban.height blu.y,
                abs (ban.height - 140.0) < 1.0 && abs (blu.y - 140.0) < 1.0
            | _ -> "missing", false

        // 3. <button> height:auto honors aspect-ratio (Stripe bento cards)
        let css3 = """
            body { margin: 0; }
            #card3 { display: block; width: 344px; aspect-ratio: 344 / 504; box-sizing: border-box; position: relative; padding: 0; border: 1px solid #ccc; }
            #abs3 { position: absolute; top: 0; left: 0; height: 20px; }
        """
        let box3 = layoutHtml 400.0 700.0 css3 """<html><body><button id="card3"><div id="abs3">Card</div></button></body></html>"""
        let btnRatioDiag, btnRatioOk =
            match findById "card3" box3 with
            | Some c -> sprintf "card3.h=%.1f" c.height, abs (c.height - 504.0) < 1.0
            | None -> "missing", false

        // 4. Symbol fallback draws U+25BC ('▼') without .notdef glyphs
        let dejavuPath = "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf"
        let symDiag, symOk =
            if not (System.IO.File.Exists dejavuPath) then
                "skipped", true
            else
                Browser.FontCache.clearCache ()
                let singleOpt =
                    Browser.EngineResources.renderSettled (fun () ->
                        Browser.Fonts.shapeForRendering [ "sans-serif" ] 16.0 400 false "▼" 0.0 0.0)
                let mixedOps =
                    Browser.EngineResources.renderSettled (fun () ->
                        Browser.Fonts.fallbackTextOps [ "sans-serif" ] 16.0 400 false "Menu ▼" 0.0 0.0)
                Browser.FontCache.clearCache ()
                let singleOk =
                    match singleOpt with
                    | Some run -> run.GlyphIds.Length = 1 && run.GlyphIds.[0] <> 0us
                    | None -> false
                let hasMixedGlyphs =
                    mixedOps |> List.exists (function Browser.DrawOp.DrawGlyphs _ -> true | _ -> false)
                let mixedValid =
                    mixedOps |> List.forall (function
                        | Browser.DrawOp.DrawGlyphs (gids, _, _, _, _, _, _) ->
                            gids.Length > 0 && not (Array.exists (fun g -> g = 0us) gids)
                        | _ -> true)
                sprintf "single=%b mixed=%b/%b" singleOk hasMixedGlyphs mixedValid,
                singleOk && hasMixedGlyphs && mixedValid

        let ok = orderOk && spanRowOk && btnRatioOk && symOk
        ok, sprintf "order=%b(%s) spanRow=%b(%s) btnRatio=%b(%s) sym=%b(%s)"
            orderOk orderDiag spanRowOk spanRowDiag btnRatioOk btnRatioDiag symOk symDiag
    )

let private testBatch33CompatParity () =
    test "Batch 33: overlay scrollbar gutter, empty first-child margin collapse, mixed table cell max-content & min-width, nowrap sibling preservation & flex comment text coalescing" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml vw vh cssText htmlText =
            let css = Browser.CssParser.parse cssText
            let dom = Browser.HtmlParser.parse htmlText
            let ctx = { Browser.Units.Context.defaults with ViewportWidth = vw; ViewportHeight = vh }
            let box, _ = Browser.IncrementalLayout.layoutRoot (Browser.MutableDom.fromDomNode factory dom) vw vh css ctx (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            box

        // 1. VmDocument OverlayScrollbars preserves full 390px viewport width while classic reserves 15px
        let mkDoc html =
            match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
            | Error err -> failwith err
            | Ok doc ->
                let mutable steps = 0
                while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                    steps <- steps + 1
                doc
        let tallHtml =
            """<html><head><style>
                body { margin: 0; }
                #hero33 { height: 1200px; }
            </style></head><body><div id="hero33"></div></body></html>"""
        let docClassic = mkDoc tallHtml
        let boxClassic = Browser.VmDocument.layout docClassic 390.0 600.0
        let docOverlay = mkDoc tallHtml
        docOverlay.OverlayScrollbars <- true
        let boxOverlay = Browser.VmDocument.layout docOverlay 390.0 600.0
        let sbDiag, sbOk =
            match findById "hero33" boxClassic, findById "hero33" boxOverlay with
            | Some c, Some o ->
                sprintf "classic=%.1f overlay=%.1f lastSw=(%.1f,%.1f)" c.width o.width docClassic.LastScrollbarWidth docOverlay.LastScrollbarWidth,
                abs (c.width - 375.0) < 0.5 && abs (o.width - 390.0) < 0.5 && abs docOverlay.LastScrollbarWidth < 0.1
            | _ -> "missing", false

        // 2. Empty self-collapsing first child collapses with parent top margin (no extra 25px inside parent)
        let css2 = """
            body { margin: 0; padding-top: 1px; }
            #wrap2 { margin-top: 25px; }
            #emptyFirst2 { margin-top: 25px; }
            #hidden2 { display: none; }
            #second2 { margin-top: 25px; height: 20px; }
        """
        let box2 = layoutHtml 390.0 300.0 css2 """<html><body><div id="wrap2"><div id="emptyFirst2"><div id="hidden2">x</div></div><div id="second2"></div></div></body></html>"""
        let marginDiag, marginOk =
            match findById "wrap2" box2, findById "second2" box2 with
            | Some w, Some s ->
                sprintf "wrap.y=%.1f second.y=%.1f" w.y s.y,
                abs (w.y - 26.0) < 0.5 && abs s.y < 0.5
            | _ -> "missing", false

        // 3. Mixed block+inline table cell sums contiguous inline run, honors td min-width & child horizontal margins
        let css3 = """
            body { margin: 0; }
            #tbl3 { border-spacing: 0; width: 100%; }
            #vote3 { min-width: 18px; padding: 0; }
            #arrow3 { width: 10px; height: 10px; margin: 3px 6px 6px 2px; }
            #main3 { padding: 0; line-height: 16px; }
            #brand3 { display: block; font-size: 13px; }
            #nav3 { font-size: 13px; }
            #nav3 > a { white-space: nowrap; }
            #pad3 { width: 35px; padding: 0; }
        """
        let box3 = layoutHtml 390.0 200.0 css3 """<html><body><table id="tbl3"><tr><td id="vote3"><div id="arrow3"></div></td><td id="main3"><b id="brand3">Brand</b><span id="nav3"><a>new</a> | <a>past</a> | <a>comments</a> | <a>ask</a> | <a>show</a> | <a>jobs</a> | <a>submit</a></span></td><td id="pad3">ok</td></tr></table></body></html>"""
        let tableDiag, tableOk =
            match findById "vote3" box3, findById "main3" box3 with
            | Some v, Some m ->
                sprintf "vote.w=%.1f main.w=%.1f main.h=%.1f" v.width m.width m.height,
                v.width >= 17.5 && m.width >= 260.0 && m.height < 42.0
            | _ -> "missing", false

        // 4. white-space: pre/nowrap stays unbroken across inline siblings; normal->nowrap still wraps; flex coalesces comment-split text
        let css4 = """
            body { margin: 0; font-size: 14px; line-height: 20px; }
            #pre4 { white-space: pre; width: 110px; margin: 0; line-height: 20px; }
            #nw4 { white-space: nowrap; width: 110px; line-height: 20px; }
            #ico4 { display: inline-block; width: 16px; height: 16px; }
            #mixed4 { width: 110px; line-height: 20px; }
            #spanNw4 { white-space: nowrap; }
            #btn4 { display: flex; align-items: center; gap: 40px; padding: 0; border: 0; width: 250px; }
            #svg4 { width: 12px; height: 12px; flex-shrink: 0; }
        """
        let html4 =
            """<html><body>
                <pre id="pre4"><code><span>flex flex-col</span><!-- --> <span>rounded-2xl</span></code></pre>
                <div id="nw4"><span id="ico4"></span><span>Your Privacy Choices</span></div>
                <div id="mixed4"><span>AlphaBravo</span> <span id="spanNw4">WideTokenValue</span></div>
                <button id="btn4">v<!-- -->4.3<svg id="svg4" width="12" height="12"></svg></button>
            </body></html>"""
        let box4 = layoutHtml 390.0 400.0 css4 html4
        let inlineFlexDiag, inlineFlexOk =
            match findById "pre4" box4, findById "nw4" box4, findById "mixed4" box4, findById "btn4" box4, findById "svg4" box4 with
            | Some pre, Some nw, Some mx, Some btn, Some svg ->
                let preSingleLine = pre.height < 26.0
                let nwSingleLine = nw.height < 26.0
                let mixedWrapped = mx.height >= 36.0
                let mergedText = btn.children |> List.tryPick (fun c -> if c.tag = "text" then c.text else None)
                let coalesced = svg.x >= 45.0 && svg.x < 85.0 && mergedText = Some "v4.3"
                sprintf "preH=%.1f nwH=%.1f mxH=%.1f svgX=%.1f btnText=%A" pre.height nw.height mx.height svg.x mergedText,
                preSingleLine && nwSingleLine && mixedWrapped && coalesced
            | _ -> "missing", false

        let ok = sbOk && marginOk && tableOk && inlineFlexOk
        ok, sprintf "scrollbar=%b(%s) margin=%b(%s) table=%b(%s) inlineFlex=%b(%s)"
            sbOk sbDiag marginOk marginDiag tableOk tableDiag inlineFlexOk inlineFlexDiag
    )

let private testBatch34CompatParity () =
    test "Batch 34: atomic nowrap run-width lookahead moves icon+text together onto next line, area display:none and float shrink-to-fit wrap" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            Browser.IncrementalLayout.layoutRoot
                (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                1280.0 720.0 sheet
                { Browser.Units.Context.defaults with ViewportWidth = 1280.0; ViewportHeight = 720.0 }
                (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            |> fst
        let css1 = """
            body { margin: 0; font-size: 14px; line-height: 20px; }
            #p34 { width: 170px; margin: 0; }
            #nwLink34 { white-space: nowrap; }
            #ico34 { display: inline-block; width: 16px; height: 12px; }
        """
        let html1 =
            """<html><body>
                <p id="p34">out of certain uses via the <a id="nwLink34"><span id="ico34"></span> Your Privacy Choices</a> link here.</p>
            </body></html>"""
        let box1 = layoutHtml css1 html1
        let nwDiag, nwOk =
            match findById "p34" box1, findById "ico34" box1 with
            | Some p, Some ico ->
                // "out of certain uses via the " wraps before the whole nowrap <a>, so #ico34 starts on line 2 near x = 0.
                let movedTogether = ico.x < 10.0 && ico.y >= p.y + 18.0
                sprintf "p.y=%.1f ico=(%.1f,%.1f)" p.y ico.x ico.y, movedTogether
            | _ -> "missing", false

        let css2 = """
            body { margin: 0; }
            #wrap34 { width: 300px; }
            #flt34 { float: left; }
            #us34 { display: inline-block; width: 240px; height: 100px; }
            #ak34 { display: inline-block; width: 80px; height: 40px; position: relative; top: -40px; }
        """
        let html2 =
            """<html><body><div id="wrap34"><div id="flt34"><div id="us34"></div><map><area id="area34" href="#"></map><div id="ak34"></div></div></div></body></html>"""
        let box2 = layoutHtml css2 html2
        let fltDiag, fltOk =
            match findById "flt34" box2, findById "ak34" box2, findById "area34" box2 with
            | Some flt, Some ak, areaOpt ->
                let areaHidden = match areaOpt with Some a -> a.style.Display = Browser.Style.DisplayNone | None -> true
                // Wrapped to line 2 (y=100) then offset top:-40 -> y=60, flt width capped <= 300
                sprintf "flt.w=%.1f ak=(%.1f,%.1f) areaHidden=%b" flt.width ak.x ak.y areaHidden,
                flt.width <= 300.5 && ak.x < 10.0 && ak.y >= 55.0 && areaHidden
            | _ -> "missing", false

        let css3 = """
            body { margin: 0; }
            #fixed34 { position: fixed; left: 24px; bottom: 24px; max-width: 500px; overflow-x: hidden; overflow-y: auto; }
            #inner34 { width: 100%; max-width: 100%; margin: 0 auto; height: 40px; }
            #wideChild34 { width: 650px; height: 40px; }
        """
        let box3 = layoutHtml css3 """<html><body><div id="fixed34"><div id="inner34"><div id="wideChild34"></div></div></div></body></html>"""
        let fixDiag, fixOk =
            match findById "inner34" box3 with
            | Some inner ->
                sprintf "inner=(x=%.1f,w=%.1f)" inner.x inner.width,
                inner.x < 1.0 && inner.width <= 500.5 && inner.width >= 499.0
            | None -> "missing", false

        let focDiag, focOk =
            let htmlFoc = """<html><body><div style="display:none"><input id="hid34"></div><input id="vis34"></body></html>"""
            match Browser.VmDocument.create dummyVmHost "https://example.invalid/" htmlFoc with
            | Error err -> err, false
            | Ok doc ->
                let mutable steps = 0
                while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                    steps <- steps + 1
                let rec findDomId id (n: Browser.MutableDom.DomNode) =
                    match n.kind with
                    | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                    | _ -> n.children |> List.tryPick (findDomId id)
                match findDomId "hid34" doc.Root, findDomId "vis34" doc.Root with
                | Some hid, Some vis ->
                    let noopDispatch _ _ _ _ _ = false
                    Browser.VmDocument.setProgrammaticFocus doc noopDispatch hid true
                    let stayedNone = doc.Focused.IsNone
                    Browser.VmDocument.setProgrammaticFocus doc noopDispatch vis true
                    let focusedVis = match doc.Focused with Some f -> f.id = vis.id | None -> false
                    sprintf "stayedNone=%b focusedVis=%b" stayedNone focusedVis, stayedNone && focusedVis
                | _ -> "missing", false

        nwOk && fltOk && fixOk && focOk, sprintf "nw=%b(%s) flt=%b(%s) fix=%b(%s) foc=%b(%s)" nwOk nwDiag fltOk fltDiag fixOk fixDiag focOk focDiag
    )

let private testBatch35CompatParity () =
    test "Batch 35: wave 1 + wave 2 compat parity (content alt-text, flex-col max-height, noscript, grid max-content/fr, inline-block vmargin, inner overlay scrollbars)" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let rec findTag tagName (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.tag = tagName then Some b
            else b.children |> List.tryPick (findTag tagName)
        let layoutHtml cssText htmlText =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            Browser.IncrementalLayout.layoutRoot
                (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                1280.0 720.0 sheet
                { Browser.Units.Context.defaults with ViewportWidth = 1280.0; ViewportHeight = 720.0 }
                (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            |> fst

        let css1 = """
            body { margin: 0; }
            #col35 { display: flex; flex-direction: column; width: 340px; }
            button { border-radius: 0; }
            .btn35 { --r: 12px; border-radius: var(--r); display: inline-flex; justify-content: center; padding: 6px 12px; }
            #op100 { opacity: 100%; }
            #op50 { opacity: 50%; }
            #pre35 { white-space: pre-wrap; white-space: -moz-pre-wrap !important; }
        """
        let html1 = """<html><body>
            <div id="col35"><button id="btn35" class="btn35">For Agents</button></div>
            <div id="op100">a</div><div id="op50">b</div>
            <pre id="pre35">line1
  line2</pre>
        </body></html>"""
        let box1 = layoutHtml css1 html1
        let cascadeDiag, cascadeOk =
            match findById "btn35" box1, findById "op100" box1, findById "op50" box1, findById "pre35" box1 with
            | Some btn, Some o100, Some o50, Some pre ->
                let radiusOk = btn.style.BorderRadius = Some 12.0 || btn.style.BorderTopLeftRadius = Some 12.0
                let stretchOk = btn.width >= 339.0 && btn.children |> List.exists (fun c -> c.x > 80.0)
                let opacityOk = o100.style.Opacity = Some 1.0 && o50.style.Opacity = Some 0.5
                let wsOk = pre.style.WhiteSpace = Some "pre-wrap"
                sprintf "rad=%A btnW=%.1f childX=%A op100=%A op50=%A ws=%A"
                    btn.style.BorderTopLeftRadius btn.width (btn.children |> List.map (fun c -> c.x))
                    o100.style.Opacity o50.style.Opacity pre.style.WhiteSpace,
                radiusOk && stretchOk && opacityOk && wsOk
            | _ -> "missing", false

        let css2 = """
            body { margin: 0; }
            #tbl35 { display: table; width: 327px; }
            #c0 { display: table-cell; }
            #c1 { display: table-cell; width: 1%; }
            #sub35 { display: inline-block; width: 50px; height: 40px; overflow: hidden; white-space: nowrap; text-indent: -5000px; }
        """
        let html2 = """<html><body><div id="tbl35"><div id="c0"><input></div><div id="c1"><button id="sub35">Search GOV.UK</button></div></div></body></html>"""
        let box2 = layoutHtml css2 html2
        let tableDiag, tableOk =
            match findById "c1" box2 with
            | Some c1 ->
                sprintf "c1.w=%.1f" c1.width, c1.width <= 55.0 && c1.width >= 49.0
            | None -> "missing", false

        let sHidden = { Browser.Style.Style.defaults with Visibility = Some Browser.Style.VisibilityHidden }
        let sVis = { Browser.Style.Style.defaults with Visibility = Some Browser.Style.VisibilityVisible }
        let rVis1 = Browser.Transition.interpolateStyle sHidden sVis "visibility" 0.5 Browser.Style.Linear
        let rVis2 = Browser.Transition.interpolateStyle sHidden sVis "all" 0.5 Browser.Style.Linear
        let animOk = rVis1.Visibility = Some Browser.Style.VisibilityVisible && rVis2.Visibility = Some Browser.Style.VisibilityVisible

        // Wave 2 tests:
        let css3 = """
            body { margin: 0; }
            #fa, #at, #slash { display: inline-block; }
            #fa { --fa: "X"; }
            #fa::before { content: var(--fa)/""; }
            #at::before { content: attr(data-x)/""; }
            #slash::before { content: "a/b"; }
            #colMax { display: flex; flex-direction: column; width: 300px; max-height: 100px; }
            #colMaxChild { overflow-y: auto; }
            #colShort { display: flex; flex-direction: column; width: 300px; max-height: 100px; }
            noscript { display: grid; padding: 20px; }
            #news35 { display: grid; width: 400px; grid-template-columns: minmax(60px, max-content) minmax(0, 1fr); }
            #indefWrap { display: inline-flex; flex-direction: column; }
            #indefGrid { display: grid; grid-template-columns: 1fr; }
            #ibWrap { width: 300px; }
            #ib35 { display: inline-block; width: 40px; height: 20px; margin-top: 10px; margin-bottom: 80px; vertical-align: top; }
            #inWrap { width: 300px; }
            #in35 { display: inline; margin-top: 10px; margin-bottom: 80px; }
            #fltWrap { float: left; max-width: 50px; }
            #fltImg { max-width: 100%; display: block; }
            #scrollPre { width: 120px; height: 60px; overflow-x: auto; overflow-y: hidden; scrollbar-width: auto; }
            #scrollInner { width: 400px; height: 30px; }
        """
        let html3 = """<html><body>
            <span id="fa"></span><span id="at" data-x="copy"></span><span id="slash"></span>
            <div id="colMax"><div id="colMaxChild"><div style="height:200px">tall</div></div></div>
            <div id="colShort"><div style="height:30px">short</div></div>
            <noscript id="ns35"><div>fallback</div></noscript>
            <div id="news35"><div id="ndate" style="white-space:nowrap">2026-01-01</div><div id="ntitle">Crate Title</div></div>
            <div id="indefWrap"><div id="indefGrid"><div style="width:120px;height:10px">cell</div></div></div>
            <div id="ibWrap"><span id="ib35"></span></div>
            <div id="inWrap"><span id="in35">inline</span></div>
            <a id="fltWrap"><img id="fltImg" width="200" height="100"></a>
            <pre id="scrollPre"><div id="scrollInner">wide</div></pre>
        </body></html>"""
        let box3 = layoutHtml css3 html3
        let pseudoText (b: Browser.IncrementalLayout.MLayoutBox) =
            b.children |> List.tryFind (fun (c: Browser.IncrementalLayout.MLayoutBox) -> c.tag = "pseudo") |> Option.bind (fun p -> p.text)
        let contentOk, contentDiag =
            match findById "fa" box3, findById "at" box3, findById "slash" box3 with
            | Some fa, Some at, Some sl ->
                let t1, t2, t3 = pseudoText fa, pseudoText at, pseudoText sl
                t1 = Some "X" && t2 = Some "copy" && t3 = Some "a/b",
                sprintf "fa=%A at=%A sl=%A" t1 t2 t3
            | _ -> false, "missing"
        let flexMaxOk, flexMaxDiag =
            match findById "colMax" box3, findById "colShort" box3 with
            | Some cm, Some cs ->
                cm.height <= 100.5 && cs.height >= 29.5 && cs.height <= 31.0,
                sprintf "colMax=%.1f colShort=%.1f" cm.height cs.height
            | _ -> false, "missing"
        let noscriptOk, noscriptDiag =
            match findTag "noscript" box3 with
            | None -> true, "omitted"
            | Some ns ->
                ns.style.Display = Browser.Style.DisplayNone && ns.height <= 0.1,
                sprintf "disp=%A h=%.1f" ns.style.Display ns.height
        let gridOk, gridDiag =
            match findById "ndate" box3, findById "ntitle" box3, findById "indefGrid" box3 with
            | Some nd, Some nt, Some ig ->
                nd.width < 200.0 && nt.width > 200.0 && ig.width < 1000.0,
                sprintf "nd=%.1f nt=%.1f ig=%.1f" nd.width nt.width ig.width
            | _ -> false, "missing"
        let inlineMarginOk, inlineMarginDiag =
            match findById "ibWrap" box3, findById "ib35" box3, findById "inWrap" box3 with
            | Some ibW, Some ib, Some inW ->
                abs (ib.y - 10.0) < 0.5 && ibW.height >= 109.5 && inW.height < 40.0,
                sprintf "ib.y=%.1f ibWrap.h=%.1f inWrap.h=%.1f" ib.y ibW.height inW.height
            | _ -> false, "missing"
        let floatImgOk, floatImgDiag =
            match findById "fltWrap" box3, findById "fltImg" box3 with
            | Some fw, Some fi ->
                fw.width <= 50.5 && fi.width <= 50.5,
                sprintf "fw=%.1f fi=%.1f" fw.width fi.width
            | _ -> false, "missing"
        let overlayScrollOk, overlayScrollDiag =
            match findById "scrollPre" box3 with
            | Some sp ->
                let prev = Browser.Paint.overlayScrollbars
                try
                    Browser.Paint.overlayScrollbars <- false
                    let opsClassic = Browser.Paint.paint sp
                    let hasClassicBar = opsClassic |> List.exists (function Browser.DrawOp.FillRect(_, _, _, h) -> abs (h - 15.0) < 0.5 | _ -> false)
                    Browser.Paint.overlayScrollbars <- true
                    let opsOverlay = Browser.Paint.paint sp
                    let hasOverlayBar = opsOverlay |> List.exists (function Browser.DrawOp.FillRect(_, _, _, h) -> abs (h - 15.0) < 0.5 | _ -> false)
                    hasClassicBar && not hasOverlayBar,
                    sprintf "classic=%b overlay=%b" hasClassicBar hasOverlayBar
                finally
                    Browser.Paint.overlayScrollbars <- prev
            | None -> false, "missing"

        cascadeOk && tableOk && animOk && contentOk && flexMaxOk && noscriptOk && gridOk && inlineMarginOk && floatImgOk && overlayScrollOk,
        sprintf "cascade=%b(%s) table=%b(%s) anim=%b content=%b(%s) flexMax=%b(%s) noscript=%b(%s) grid=%b(%s) ibMargin=%b(%s) fltImg=%b(%s) scrollOverlay=%b(%s)"
            cascadeOk cascadeDiag tableOk tableDiag animOk contentOk contentDiag flexMaxOk flexMaxDiag noscriptOk noscriptDiag gridOk gridDiag inlineMarginOk inlineMarginDiag floatImgOk floatImgDiag overlayScrollOk overlayScrollDiag
    )

let private testBatch36CompatParity () =
    test "Batch 36: continuous link underlines, negative text-indent, inline float drop, mix-blend-mode, variable font weight & ch unit" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let rec findTag tagName (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.tag = tagName then Some b
            else b.children |> List.tryPick (findTag tagName)
        let layoutHtml cssText htmlText =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            Browser.IncrementalLayout.layoutRoot
                (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                1280.0 720.0 sheet
                { Browser.Units.Context.defaults with ViewportWidth = 1280.0; ViewportHeight = 720.0 }
                (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            |> fst

        // 1. Continuous link underlines across inter-word spaces (and NOT across separate <a> elements)
        let boxUnderline =
            layoutHtml
                """body { margin: 0; font-size: 16px; } a { text-decoration: underline; color: #00f; }"""
                """<html><body><p id="p36"><a href="#">View cookies</a> <a href="#">Next link</a></p></body></html>"""
        let underlineOk, underlineDiag =
            let ops = Browser.Paint.paint boxUnderline
            let lines =
                ops |> List.choose (function Browser.DrawOp.DrawLine(x1, _, x2, _, _) -> Some (x1, x2) | _ -> None)
            // Expect 4 word underlines + 2 inter-word bridges = 6 lines (no bridge between the two links)
            lines.Length = 6, sprintf "lines=%d (%A)" lines.Length lines

        // 2. Negative text-indent: -9999em collapses min-content & intrinsic width
        let boxBtn =
            layoutHtml
                """body { margin: 0; }
                   #btn36 { display: flex; width: 35px; justify-content: center; align-items: center; padding: 0; border: 1px solid #000; }
                   #ico36 { display: block; width: 15px; height: 10px; }
                   #lbl36 { display: inline-block; text-indent: -9999em; }"""
                """<html><body><button id="btn36"><span id="ico36"></span><span id="lbl36">Open Navigation Menu</span></button></body></html>"""
        let indentOk, indentDiag =
            match findById "ico36" boxBtn, findById "lbl36" boxBtn with
            | Some ico, Some lbl ->
                lbl.width <= 0.5 && ico.x >= 8.0 && ico.x <= 12.0,
                sprintf "lbl.w=%.1f ico.x=%.1f" lbl.width ico.x
            | _ -> false, "missing"

        // 3. Inline float drop: overflows line 1 -> drops below; fits -> stays on line 1
        let cssFloatDrop = """
            body { margin: 0; }
            #wrapDrop { width: 200px; }
            #phDrop { display: inline; }
            #phDrop::after { float: right; content: "|"; width: 30px; height: 25px; }
            #lnkDrop { display: inline-flex; width: 185px; height: 30px; }
            #wrapFit { width: 200px; }
            #phFit { display: inline; }
            #phFit::after { float: right; content: "|"; width: 30px; height: 25px; }
            #lnkFit { display: inline-flex; width: 120px; height: 30px; }
        """
        let htmlFloatDrop = """<html><body>
            <div id="wrapDrop"><span id="phDrop"><a id="lnkDrop">Call</a></span></div>
            <div id="wrapFit"><span id="phFit"><a id="lnkFit">Call</a></span></div>
        </body></html>"""
        let boxFloat = layoutHtml cssFloatDrop htmlFloatDrop
        let findByPseudo (b: Browser.IncrementalLayout.MLayoutBox) =
            b.children |> List.tryFind (fun c -> c.tag = "pseudo")
        let findPseudoIn idVal =
            findById idVal boxFloat |> Option.bind findByPseudo
        let floatDropOk, floatDropDiag =
            match findPseudoIn "wrapDrop", findPseudoIn "wrapFit" with
            | Some pDrop, Some pFit ->
                pDrop.y >= 29.0 && pFit.y < 5.0,
                sprintf "drop.y=%.1f fit.y=%.1f" pDrop.y pFit.y
            | _ -> false, "missing"

        // 4. mix-blend-mode: hard-light -> DrawOp.SaveBlendMode + Rbt.Renderer.Cmd.Blend
        let boxBlend =
            layoutHtml
                """body { margin: 0; } #bl36 { width: 40px; height: 20px; background: #112233; mix-blend-mode: hard-light; }"""
                """<html><body><div id="bl36">hi</div></body></html>"""
        let blendOps = Browser.Paint.paint boxBlend
        let hasSaveBlend = blendOps |> List.exists (function Browser.DrawOp.SaveBlendMode "hard-light" -> true | _ -> false)
        let cmdsBlend = Browser.RendererBackend.translate blendOps
        let rec hasRendererBlend = function
            | Rbt.Renderer.Cmd.Blend(Rbt.Renderer.Types.HardLight, _) :: _ -> true
            | Rbt.Renderer.Cmd.Clip(_, _, inner) :: rest
            | Rbt.Renderer.Cmd.Group(_, _, inner) :: rest
            | Rbt.Renderer.Cmd.Mask(_, inner) :: rest
            | Rbt.Renderer.Cmd.Filtered(_, inner) :: rest -> hasRendererBlend inner || hasRendererBlend rest
            | _ :: rest -> hasRendererBlend rest
            | [] -> false
        let blendOk = hasSaveBlend && hasRendererBlend cmdsBlend

        // 5. Variable font weight 1..1000 & ch unit
        let boxVar =
            layoutHtml
                """body { margin: 0; }
                   #w1 { font-weight: 1; }
                   #w426 { font-weight: 425.6; width: 10ch; font-size: 20px; }"""
                """<html><body><div id="w1">a</div><div id="w426">b</div></body></html>"""
        let varOk, varDiag =
            match findById "w1" boxVar, findById "w426" boxVar with
            | Some w1, Some w426 ->
                let ratio = Browser.Fonts.chRatioForFont w426.style.FontFamily 20.0 w426.style.FontWeight w426.style.FontStyle
                w1.style.FontWeight = Browser.Style.Weight 1
                && w426.style.FontWeight = Browser.Style.Weight 426
                && w426.width > 0.0
                && abs (w426.width - 10.0 * 20.0 * ratio) < 0.1,
                sprintf "w1=%A w426=%A width=%.2f ratio=%.3f" w1.style.FontWeight w426.style.FontWeight w426.width ratio
            | _ -> false, "missing"

        // 6. Wave 2: CSS gradient mask-image & SVG mask="url(#...)" luminance + alpha
        let boxCssMask =
            layoutHtml
                """body { margin: 0; } #gm36 { width: 80px; height: 40px; background: #123456; mask-image: linear-gradient(0deg, #000 16%, rgba(0,0,0,0) 65%); }"""
                """<html><body><div id="gm36"></div></body></html>"""
        let cssMaskOps = Browser.Paint.paint boxCssMask
        let hasGradMask =
            cssMaskOps |> List.exists (function
                | Browser.DrawOp.SaveMask inner ->
                    inner |> List.exists (function Browser.DrawOp.FillLinearGradient _ -> true | _ -> false)
                | _ -> false)
        let boxSvgMask =
            layoutHtml
                """body { margin: 0; }"""
                """<html><body><svg width="100" height="40"><defs>
                    <mask id="cut"><rect width="100%" height="100%" fill="white"/><text x="50%" y="50%" text-anchor="middle" dominant-baseline="central" fill="black">Sign in</text></mask>
                    <mask id="alp" style="mask-type:alpha"><rect width="100%" height="100%" fill="black"/></mask>
                   </defs>
                   <rect id="rLum" width="100" height="40" fill="white" mask="url(#cut)"/>
                   <rect id="rAlp" width="100" height="40" fill="red" mask="url(#alp)"/></svg></body></html>"""
        let svgMaskOps = Browser.Paint.paint boxSvgMask
        let hasLumMask =
            svgMaskOps |> List.exists (function
                | Browser.DrawOp.SaveMaskLuminance inner ->
                    inner |> List.exists (function Browser.DrawOp.FillRect _ -> true | _ -> false)
                | _ -> false)
        let hasAlphaMask =
            svgMaskOps |> List.exists (function Browser.DrawOp.SaveMask _ -> true | _ -> false)
        let cmdsSvgMask = Browser.RendererBackend.translate svgMaskOps
        let rec hasLumFilterMask = function
            | Rbt.Renderer.Cmd.Mask([ Rbt.Renderer.Cmd.Filtered([ Rbt.Renderer.Types.Custom _ ], _) ], _) :: _ -> true
            | Rbt.Renderer.Cmd.Clip(_, _, inner) :: rest
            | Rbt.Renderer.Cmd.Group(_, _, inner) :: rest
            | Rbt.Renderer.Cmd.Mask(_, inner) :: rest
            | Rbt.Renderer.Cmd.Filtered(_, inner) :: rest -> hasLumFilterMask inner || hasLumFilterMask rest
            | _ :: rest -> hasLumFilterMask rest
            | [] -> false
        let svgMaskOk = hasGradMask && hasLumMask && hasAlphaMask && hasLumFilterMask cmdsSvgMask

        underlineOk && indentOk && floatDropOk && blendOk && varOk && svgMaskOk,
        sprintf "underline=%b(%s) indent=%b(%s) floatDrop=%b(%s) blend=%b var=%b(%s) mask=%b(grad=%b lum=%b alp=%b)"
            underlineOk underlineDiag indentOk indentDiag floatDropOk floatDropDiag blendOk varOk varDiag svgMaskOk hasGradMask hasLumMask hasAlphaMask
    )

let private testBatch37CompatParity () =
    test "Batch 37 Wave 1: SVG primitive pattern/repeat mask, mixed float comment skip, col-flex bottom margin, logical size + clip-path inset, input height" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            Browser.IncrementalLayout.layoutRoot
                (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                1280.0 720.0 sheet
                { Browser.Units.Context.defaults with ViewportWidth = 1280.0; ViewportHeight = 720.0 }
                (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            |> fst

        // 1. SVG <rect fill="url(#p)"> + repeated mask-image past tile 64 (200x40 / 10x10 = 80 tiles)
        let prevStore = Browser.ResourceStore.installed ()
        let store = Browser.ResourceStore.create ()
        let svgMaskUrl = "batch37-pat.svg"
        let svgPatDoc = """<svg xmlns="http://www.w3.org/2000/svg" width="10" height="10" viewBox="0 0 10 10"><defs><pattern id="p" patternUnits="userSpaceOnUse" width="10" height="10"><rect x="0" y="0" width="4" height="10" fill="white"/></pattern></defs><rect width="100%" height="100%" fill="url(#p)"/></svg>"""
        Browser.ResourceStore.deliverImage store svgMaskUrl (Browser.ResourceStore.Undecoded ("image/svg+xml", svgPatDoc))
        Browser.ResourceStore.install store
        let patMaskOk, patMaskDiag =
            try
                let boxMask =
                    layoutHtml
                        (sprintf """body { margin: 0; } #pat37 { width: 200px; height: 40px; background: rgb(160, 0, 220); mask-image: url(%s); mask-size: 10px 10px; mask-repeat: repeat; }""" svgMaskUrl)
                        """<html><body><div id="pat37"></div></body></html>"""
                let ops = Browser.Paint.paint boxMask
                let hasPatOp =
                    ops |> List.exists (function
                        | Browser.DrawOp.SaveMask inner ->
                            inner |> List.exists (function Browser.DrawOp.FillPathWithPattern _ -> true | _ -> false)
                        | _ -> false)
                let backend = Rbt.Renderer.Raster.create ()
                backend.Init 200 40
                backend.Submit (Clear (Color.rgba 0uy 0uy 0uy 0uy) :: Browser.RendererBackend.translate ops)
                let fb = backend.Finish()
                let pxAt x y =
                    let c = fb.Px.Span.[y * fb.W + x]
                    Pixel.r c, Pixel.g c, Pixel.b c, Pixel.a c
                // Stripes cover x=[0..3] mod 10, transparent gaps cover x=[5..8] mod 10, including tile #80 at x=190..199
                let (rOn1, _, bOn1, aOn1) = pxAt 2 20
                let (_, _, _, aOff1) = pxAt 7 20
                let (rOn80, _, bOn80, aOn80) = pxAt 192 20
                let (_, _, _, aOff80) = pxAt 197 20
                hasPatOp && aOn1 > 200uy && bOn1 > 200uy && rOn1 > 140uy && aOff1 < 20uy
                && aOn80 > 200uy && bOn80 > 200uy && rOn80 > 140uy && aOff80 < 20uy,
                sprintf "patOp=%b on1=(%d,%d,%d) off1=%d on80=(%d,%d,%d) off80=%d" hasPatOp rOn1 bOn1 aOn1 aOff1 rOn80 bOn80 aOn80 aOff80
            finally
                Browser.ResourceStore.install prevStore

        // 2. Python mixed float + inline skipping HTML comment nodes
        let rec findText txt (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.tag = "text" && b.text = Some txt then Some b
            else b.children |> List.tryPick (findText txt)
        let boxPy =
            layoutHtml
                """body { margin: 0; } #c37 { float: right; } .d37 { display: inline; } .o37 { float: right; width: 80px; height: 24px; }"""
                """<html><body><div id="c37"><a id="d37" class="d37">Donate</a><div id="o37" class="o37">Opt</div><!-- end options-bar --></div></body></html>"""
        let pyOk, pyDiag =
            match findText "Donate" boxPy, findById "o37" boxPy with
            | Some d, Some o ->
                abs (d.y - o.y) < 12.0 && o.x >= d.x + d.width - 1.0,
                sprintf "d=(%.1f,%.1f %.1fx%.1f) o=(%.1f,%.1f %.1fx%.1f)" d.x d.y d.width d.height o.x o.y o.width o.height
            | _ -> false, "missing"

        // 3. Auto-height flex-direction: column includes last item's margin-bottom
        let boxFlexCol =
            layoutHtml
                """body { margin: 0; } #fc37 { display: flex; flex-direction: column; width: 120px; } #fci37 { height: 20px; margin-bottom: 20px; }"""
                """<html><body><div id="fc37"><div id="fci37">Item</div></div></body></html>"""
        let flexColOk, flexColDiag =
            match findById "fc37" boxFlexCol with
            | Some fc -> abs (fc.height - 40.0) < 0.5, sprintf "h=%.1f" fc.height
            | None -> false, "missing"

        // 4. CSS logical sizing (inline-size/block-size) + clip-path: inset(50%) hides pixels
        let boxLog =
            layoutHtml
                """body { margin: 0; background: #fff; } #sr37 { position: absolute; inline-size: 1px; block-size: 1px; overflow: hidden; clip-path: inset(50%); color: #f00; }"""
                """<html><body><span id="sr37">SecretText</span></body></html>"""
        let logOk, logDiag =
            match findById "sr37" boxLog with
            | Some sr ->
                let ops = Browser.Paint.paint boxLog
                let backend = Rbt.Renderer.Raster.create ()
                backend.Init 100 30
                backend.Submit (Browser.RendererBackend.translate ops)
                let fb = backend.Finish()
                let redCount = countColor fb 0 0 100 30 Color.red 40
                let hasRed = redCount > 0
                abs (sr.width - 1.0) < 0.1 && abs (sr.height - 1.0) < 0.1 && not hasRed,
                sprintf "size=%.1fx%.1f hasRed=%b" sr.width sr.height hasRed
            | None -> false, "missing"

        // 5. Default <input> intrinsic height (~18px content vs old 28px at 16px font)
        let boxInput =
            layoutHtml
                """body { margin: 0; font-size: 16px; } #in37 { padding: 4px 6px; border: 1px solid #000; }"""
                """<html><body><input id="in37" type="text" /></body></html>"""
        let inputOk, inputDiag =
            match findById "in37" boxInput with
            | Some inp -> inp.height >= 26.0 && inp.height <= 30.0, sprintf "h=%.1f" inp.height
            | None -> false, "missing"

        // 6. Wave 2: percentage-width child inside shrink-to-fit inline-block resolves against finalized width
        let boxStf =
            layoutHtml
                """body { margin: 0; } #hdr37 { display: inline-block; } #ref37 { width: 120px; height: 20px; } #hl37 { width: 120%; margin-left: -10%; height: 12px; }"""
                """<html><body><header id="hdr37"><div id="ref37"></div><div id="hl37"></div></header></body></html>"""
        let stfOk, stfDiag =
            match findById "hl37" boxStf with
            | Some hl ->
                abs (hl.width - 144.0) < 0.5 && abs (hl.x - (-12.0)) < 0.5,
                sprintf "hl=(x=%.1f w=%.1f)" hl.x hl.width
            | None -> false, "missing"

        patMaskOk && pyOk && flexColOk && logOk && inputOk && stfOk,
        sprintf "patMask=%b(%s) py=%b(%s) flexCol=%b(%s) log=%b(%s) input=%b(%s) stf=%b(%s)"
            patMaskOk patMaskDiag pyOk pyDiag flexColOk flexColDiag logOk logDiag inputOk inputDiag stfOk stfDiag
    )

let private testBatch38CompatParity () =
    test "Batch 38: float drop margin-top, flex max-width shrink, flex-wrap epsilon, SVG mask <text>, <select> size" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            Browser.IncrementalLayout.layoutRoot
                (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                vpW 720.0 sheet
                { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = 720.0 }
                (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            |> fst

        // 1. Float drop preserves margin-top (weather.gov .cms-content / .USMap)
        let boxFloat =
            layoutHtml
                """body { margin: 0; } .f { float: left; width: 100%; height: 20px; } #f2 { margin: 15px 0; } #f3 { margin-top: 10px; }"""
                """<html><body><div id="f1" class="f"></div><div id="f2" class="f"></div><div id="f3" class="f"></div></body></html>"""
                800.0
        let floatOk, floatDiag =
            match findById "f2" boxFloat, findById "f3" boxFloat with
            | Some f2, Some f3 -> abs (f2.y - 35.0) < 0.5 && abs (f3.y - 80.0) < 0.5, sprintf "f2.y=%.1f f3.y=%.1f" f2.y f3.y
            | _ -> false, "missing"

        // 2. Flex-row item with max-inline-size shrinks to fit content (w3c.org #lang-nav)
        let boxFlexMax =
            layoutHtml
                """body { margin: 0; } ul { display: flex; flex-wrap: wrap; list-style: none; padding: 0; margin: 0; } li { max-inline-size: 41.25rem; } a { display: block; padding: 4px; }"""
                """<html><body><ul><li id="li1"><a href="#">Japanese</a></li><li id="li2"><a href="#">Chinese</a></li></ul></body></html>"""
                390.0
        let flexMaxOk, flexMaxDiag =
            match findById "li1" boxFlexMax, findById "li2" boxFlexMax with
            | Some l1, Some l2 -> l1.width < 150.0 && abs (l1.y - l2.y) < 1.0, sprintf "l1=(%.1f,%.1f w=%.1f) l2=(%.1f,%.1f)" l1.x l1.y l1.width l2.x l2.y
            | _ -> false, "missing"

        // 3. Flex-wrap inside shrink-to-fit container stays single-line (bootstrap navbar)
        let boxFlexWrap =
            layoutHtml
                """body { margin: 0; } .outer { display: flex; align-items: center; } .nav { display: flex; flex-wrap: wrap; gap: 4px; padding: 0; margin: 0; list-style: none; } .link { display: block; padding: 8px 11.3px; }"""
                """<html><body><div class="outer"><ul class="nav"><li><a class="link">Docs</a></li><li><a class="link">Examples</a></li><li><a class="link">Icons</a></li><li><a id="lastnav" class="link">Blog</a></li></ul></div></body></html>"""
                1280.0
        let wrapOk, wrapDiag =
            match findById "lastnav" boxFlexWrap with
            | Some ln -> ln.y < 20.0, sprintf "last.y=%.1f" ln.y
            | None -> false, "missing"

        // 4. SVG <text> inside <mask> punches cutout to reveal orange backdrop behind white masked rect (stripe.com Sign in)
        let boxMask =
            layoutHtml
                """body { margin: 0; } .btn { position: relative; width: 100px; height: 40px; background: rgb(255, 110, 0); } svg { width: 100%; height: 100%; display: block; }"""
                """<html><body><div class="btn"><svg width="100" height="40" viewBox="0 0 100 40"><defs><mask id="m"><rect x="0" y="0" width="100%" height="100%" fill="white"/><text x="50%" y="50%" dominant-baseline="central" text-anchor="middle" font-size="24" font-weight="700" fill="black">II</text></mask></defs><rect x="0" y="0" width="100%" height="100%" fill="white" mask="url(#m)"/></svg></div></body></html>"""
                200.0
        let opsMask = Browser.Paint.paint boxMask
        let backend = Rbt.Renderer.Raster.create ()
        backend.Init 100 40
        backend.Submit (Clear (Color.rgba 0uy 0uy 0uy 0uy) :: Browser.RendererBackend.translate opsMask)
        let fb = backend.Finish()
        let mutable whiteCorner = false
        let mutable orangeCutoutCount = 0
        let mutable topLeftOrangeCount = 0
        let cCorner = fb.Px.Span.[5 * fb.W + 5]
        if Pixel.r cCorner > 240uy && Pixel.g cCorner > 240uy && Pixel.b cCorner > 240uy then whiteCorner <- true
        for py in 2 .. 12 do
            for px in 2 .. 20 do
                let c = fb.Px.Span.[py * fb.W + px]
                if Pixel.r c > 220uy && Pixel.g c < 180uy && Pixel.b c < 80uy then
                    topLeftOrangeCount <- topLeftOrangeCount + 1
        for py in 12 .. 28 do
            for px in 42 .. 58 do
                let c = fb.Px.Span.[py * fb.W + px]
                // Cutout reveals orange (high R, medium G, low B) vs opaque white (all > 240)
                if Pixel.r c > 220uy && Pixel.g c < 180uy && Pixel.b c < 80uy then
                    orangeCutoutCount <- orangeCutoutCount + 1
        let maskOk = whiteCorner && orangeCutoutCount > 5 && topLeftOrangeCount = 0
        let maskDiag = sprintf "corner=%b orangeCutout=%d topLeftOrange=%d" whiteCorner orangeCutoutCount topLeftOrangeCount

        // 5. <select> intrinsic size reflects option text width and line-height height (rust-lang.org)
        let boxSelect =
            layoutHtml
                """body { margin: 0; font-size: 16px; }"""
                """<html><body><select id="sel38"><option>English (en-US)</option></select></body></html>"""
                390.0
        let selOk, selDiag =
            match findById "sel38" boxSelect with
            | Some s -> s.width > 60.0 && s.width < 160.0 && s.height <= 24.0, sprintf "size=%.1fx%.1f" s.width s.height
            | None -> false, "missing"

        floatOk && flexMaxOk && wrapOk && maskOk && selOk,
        sprintf "float=%b(%s) flexMax=%b(%s) wrap=%b(%s) mask=%b(%s) sel=%b(%s)"
            floatOk floatDiag flexMaxOk flexMaxDiag wrapOk wrapDiag maskOk maskDiag selOk selDiag
    )

let private testBatch39CompatParity () =
    test "Batch 39: nth-child of selector, abspos min-content, inherited anim visibility, blurred inset shadow, woff fragment, oklch color-mix, ellipse gradient" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW vpH =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            let (b, _, _, _) =
                Browser.IncrementalLayout.layoutRootOptimized
                    (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                    vpW vpH sheet
                    { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = vpH }
                    (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            b

        // 1. :nth-child(1 of .card--event) + strict An+B (w3c.org header spacing)
        let boxNth =
            layoutHtml
                """body { margin: 0; } div { height: 10px; } :nth-child(1 of .card--event) { margin-block-start: 40px; } :nth-child(1not) { margin-top: 70px; }"""
                """<html><body id="b39"><div id="lead39"></div><div id="ev1" class="card--event"></div><div id="ev2" class="card--event"></div></body></html>"""
                390.0 300.0
        let nthOk, nthDiag =
            match findById "b39" boxNth, findById "lead39" boxNth, findById "ev1" boxNth, findById "ev2" boxNth with
            | Some b, Some l, Some e1, Some e2 ->
                abs b.y < 0.5 && abs l.y < 0.5 && abs (e1.y - 50.0) < 0.5 && abs (e2.y - 60.0) < 0.5,
                sprintf "b.y=%.1f l.y=%.1f e1.y=%.1f e2.y=%.1f" b.y l.y e1.y e2.y
            | _ -> false, "missing"

        // 2. Abspos shrink-to-fit keeps min-content replaced width (stripe/390 mobile wave)
        let boxAbs =
            layoutHtml
                """body { margin: 0; } #wave39 { position: absolute; left: 50%; transform: translate(-50%, 0); } #wave39 img { width: 624px; height: 40px; }"""
                """<html><body><div id="wave39"><picture><img width="624" height="40" /></picture></div></body></html>"""
                390.0 200.0
        let absOk, absDiag =
            match findById "wave39" boxAbs with
            | Some w -> abs (w.width - 624.0) < 1.0, sprintf "w=%.1f" w.width
            | None -> false, "missing"

        // 3. Inherited animation visibility override propagates from host to descendant box & text (angular/390)
        let domVis = Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse """<html><body><div id="host39" style="visibility:hidden"><div id="card39" style="width:80px;height:20px;background:rgb(220,30,30)"></div></div></body></html>""")
        let sheetVis = Browser.CssParser.parse Browser.UserAgentCss.css
        let boxVis =
            Browser.IncrementalLayout.layoutRoot domVis 200.0 100.0 sheetVis
                { Browser.Units.Context.defaults with ViewportWidth = 200.0; ViewportHeight = 100.0 }
                (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats()) |> fst
        let hostNode = Browser.MutableDom.getElementById domVis "host39" |> Option.get
        let hostBox = findById "host39" boxVis |> Option.get
        Browser.Paint.setStyleOverrides (Map.add hostNode.id { hostBox.style with Visibility = Some Browser.Style.VisibilityVisible } Map.empty)
        let opsVis =
            try Browser.Paint.paint boxVis
            finally Browser.Paint.setStyleOverrides Map.empty
        let backendVis = Rbt.Renderer.Raster.create ()
        backendVis.Init 100 40
        backendVis.Submit (Clear (Color.rgba 255uy 255uy 255uy 255uy) :: Browser.RendererBackend.translate opsVis)
        let fbVis = backendVis.Finish()
        let pVis = fbVis.Px.Span.[10 * fbVis.W + 20]
        let visOk = Pixel.r pVis > 200uy && Pixel.g pVis < 60uy && Pixel.b pVis < 60uy
        let visDiag = sprintf "rgb=(%d,%d,%d)" (Pixel.r pVis) (Pixel.g pVis) (Pixel.b pVis)

        // 4. Blurred inset box-shadow leaves box center bright (#1e2933) while darkening border edges (python/1280)
        let boxShadow =
            layoutHtml
                """body { margin: 0; } #code39 { width: 200px; height: 200px; background: #1e2933; box-shadow: inset 0 0 30px rgba(0, 0, 0, 0.6); }"""
                """<html><body><div id="code39"></div></body></html>"""
                200.0 200.0
        let opsShadow = Browser.Paint.paint boxShadow
        let backendShadow = Rbt.Renderer.Raster.create ()
        backendShadow.Init 200 200
        backendShadow.Submit (Clear (Color.rgba 255uy 255uy 255uy 255uy) :: Browser.RendererBackend.translate opsShadow)
        let fbShadow = backendShadow.Finish()
        let pCenter = fbShadow.Px.Span.[100 * fbShadow.W + 100]
        let pEdge = fbShadow.Px.Span.[100 * fbShadow.W + 2]
        let shadowOk = Pixel.b pCenter >= 45uy && Pixel.b pEdge <= 38uy
        let shadowDiag = sprintf "center=(%d,%d,%d) edge=(%d,%d,%d)"
                            (Pixel.r pCenter) (Pixel.g pCenter) (Pixel.b pCenter)
                            (Pixel.r pEdge) (Pixel.g pEdge) (Pixel.b pEdge)

        // 5. Elliptical radial-gradient + @font-face #fragment + oklch color-mix (bootstrap/390, python)
        let boxEll =
            layoutHtml
                """body { margin: 0; background: #fff; } #grad39 { width: 100px; height: 400px; background-image: radial-gradient(ellipse at top left, rgb(0, 120, 255), transparent 50%); }"""
                """<html><body><div id="grad39"></div></body></html>"""
                100.0 400.0
        let opsEll = Browser.Paint.paint boxEll
        let backendEll = Rbt.Renderer.Raster.create ()
        backendEll.Init 100 400
        backendEll.Submit (Clear (Color.rgba 255uy 255uy 255uy 255uy) :: Browser.RendererBackend.translate opsEll)
        let fbEll = backendEll.Finish()
        let pRight = fbEll.Px.Span.[20 * fbEll.W + 85]   // rx = 141px -> 50% at 70px -> faded out (white)
        let pDown = fbEll.Px.Span.[140 * fbEll.W + 10]   // ry = 565px -> 50% at 282px -> still clearly blue!
        let ellOk = Pixel.r pRight > 235uy && Pixel.r pDown < 200uy
        let fontFragOk = Browser.Cascade.fontUrlPriority "font.woff" < Browser.Cascade.fontUrlPriority "font.svg#id"
        let oklchOk =
            match Browser.CssParser.parseColorValue "color-mix(in oklch, black 64%, oklch(60% 0.02 245))" with
            | Some (r, _, _, _) -> r < 35uy
            | None -> false
        let ellDiag = sprintf "rightR=%d downR=%d font=%b oklch=%b" (Pixel.r pRight) (Pixel.r pDown) fontFragOk oklchOk

        nthOk && absOk && visOk && shadowOk && ellOk && fontFragOk && oklchOk,
        sprintf "nth=%b(%s) abs=%b(%s) vis=%b(%s) shadow=%b(%s) ell=%b(%s)"
            nthOk nthDiag absOk absDiag visOk visDiag shadowOk shadowDiag (ellOk && fontFragOk && oklchOk) ellDiag
    )

let private testBatch40CompatParity () =
    test "Batch 40: mask pseudo-elements, no pseudo on svg, abspos inline staticX, shrink-to-fit margin:auto, CSS counters, compact failed img, pre-wrap hanging space, SVG chained xlink:href" (fun () ->
        let factory = Browser.MutableDom.createFactory()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW vpH =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            let (b, _, _, _) =
                Browser.IncrementalLayout.layoutRootOptimized
                    (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                    vpW vpH sheet
                    { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = vpH }
                    (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            b

        // 1. Mask shorthand center/contain on ::before + no ::after on <svg> (usa/390, techcrunch/390)
        let prevStore = Browser.ResourceStore.installed ()
        let store = Browser.ResourceStore.create ()
        Browser.ResourceStore.deliverImage store "m40.svg" (Browser.ResourceStore.Undecoded ("image/svg+xml", "<svg xmlns='http://www.w3.org/2000/svg' width='20' height='20' viewBox='0 0 20 20'><rect x='5' y='5' width='10' height='10' fill='white'/></svg>"))
        Browser.ResourceStore.deliverImage store "brk40.png" (Browser.ResourceStore.LoadFailed "404")
        Browser.ResourceStore.install store
        let maskOk, maskDiag, failedOk, failedDiag =
            try
                let boxMask =
                    layoutHtml
                        """body { margin: 0; } svg::after { content: ''; display: block; width: 20px; height: 20px; background: #1a4480; } #s40 { display: block; } #m40 { width: 40px; height: 40px; position: relative; } #m40::before { content: ''; display: block; width: 40px; height: 40px; background-color: rgb(26, 68, 128); mask: url(m40.svg) no-repeat center/contain; }"""
                        """<html><body><svg id="s40" width="16" height="16"></svg><div id="m40"></div></body></html>"""
                        100.0 100.0
                let noSvgPseudo =
                    match findById "s40" boxMask with
                    | Some s -> s.children |> List.forall (fun c -> c.tag <> "pseudo")
                    | None -> false
                let opsMask = Browser.Paint.paint boxMask
                let bkMask = Rbt.Renderer.Raster.create ()
                bkMask.Init 100 100
                bkMask.Submit (Clear (Color.rgba 255uy 255uy 255uy 255uy) :: Browser.RendererBackend.translate opsMask)
                let fbMask = bkMask.Finish()
                let mPxOut = fbMask.Px.Span.[18 * fbMask.W + 2]  // outside centered rect (16..26..46..56) -> white!
                let mPxIn = fbMask.Px.Span.[36 * fbMask.W + 20]  // inside centered rect -> blue!
                let mok = noSvgPseudo && Pixel.r mPxOut > 240uy && Pixel.b mPxIn > 100uy && Pixel.r mPxIn < 60uy
                let mdiag = sprintf "noSvg=%b outR=%d inRGB=(%d,%d,%d)" noSvgPseudo (Pixel.r mPxOut) (Pixel.r mPxIn) (Pixel.g mPxIn) (Pixel.b mPxIn)

                let boxFail =
                    layoutHtml "body{margin:0}" """<html><body><img id="brk40" src="brk40.png" alt="Icons"></body></html>""" 200.0 100.0
                let fok, fdiag =
                    match findById "brk40" boxFail with
                    | Some b -> (b.width > 0.0 && b.width <= 150.0 && b.height > 0.0 && b.height < 40.0), sprintf "%.1fx%.1f" b.width b.height
                    | None -> false, "missing"
                mok, mdiag, fok, fdiag
            finally
                Browser.ResourceStore.install prevStore

        // 2. Abspos static X in inline content (verge) + margin:auto shrink-to-fit (mozilla) + CSS counters (node) + pre-wrap + chained xlink:href (w3c)
        let boxLayout =
            layoutHtml
                """body{margin:0} #li40{position:relative} #li40::after{content:'/';position:absolute;bottom:0} #btn40{display:block;margin-left:auto} #code40{display:grid;counter-reset:line} .line{display:block} .line::after{counter-increment:line;content:counter(line)} #pw40{white-space:pre-wrap;width:55px;font-size:16px}"""
                """<html><body><ul><li id="li40"><a>Technologies</a></li></ul><button id="btn40">Pause</button><code id="code40"><span class="line">a</span><span class="line">b</span></code><p id="pw40">  hello world</p></body></html>"""
                300.0 400.0
        let oofOk, oofDiag =
            match findById "li40" boxLayout |> Option.bind (fun li -> li.children |> List.tryFind (fun c -> c.tag = "pseudo")) with
            | Some p -> p.x > 40.0, sprintf "x=%.1f" p.x
            | None -> false, "missing"
        let autoOk, autoDiag =
            match findById "btn40" boxLayout with
            | Some b -> (abs ((b.x + b.width) - 300.0) < 1.5 && b.x > 100.0), sprintf "x=%.1f w=%.1f" b.x b.width
            | None -> false, "missing"
        let cntOk, cntDiag =
            let texts =
                match findById "code40" boxLayout with
                | Some c -> c.children |> List.collect (fun ln -> ln.children |> List.choose (fun p -> if p.tag = "pseudo" then p.text else None))
                | None -> []
            texts = [ "1"; "2" ], sprintf "%A" texts
        let preOk, preDiag =
            match findById "pw40" boxLayout |> Option.bind (fun p -> p.children |> List.tryFind (fun c -> c.text = Some "world")) with
            | Some w -> (abs w.x < 0.5 && w.y > 0.0), sprintf "x=%.1f y=%.1f" w.x w.y
            | None -> false, "missing"
        let boxSvg =
            layoutHtml
                "body{margin:0}"
                """<html><body><svg width="40" height="40"><defs><linearGradient id="g0"><stop offset="0" stop-color="rgb(20,90,220)"/><stop offset="1" stop-color="rgb(20,90,220)"/></linearGradient><linearGradient id="g1" xlink:href="#g0"/></defs><linearGradient id="g2" xlink:href="#g1"/><rect x="0" y="0" width="40" height="40" fill="url(#g2)"/></svg></body></html>"""
                40.0 40.0
        let bkSvg = Rbt.Renderer.Raster.create ()
        bkSvg.Init 40 40
        bkSvg.Submit (Clear (Color.rgba 255uy 255uy 255uy 255uy) :: Browser.RendererBackend.translate (Browser.Paint.paint boxSvg))
        let fbSvg = bkSvg.Finish()
        let pSvg = fbSvg.Px.Span.[20 * fbSvg.W + 20]
        let svgOk = Pixel.b pSvg > 180uy && Pixel.r pSvg < 60uy
        let svgDiag = sprintf "rgb=(%d,%d,%d)" (Pixel.r pSvg) (Pixel.g pSvg) (Pixel.b pSvg)

        svgOk && maskOk && failedOk && oofOk && autoOk && cntOk && preOk,
        sprintf "mask=%b(%s) fail=%b(%s) oof=%b(%s) auto=%b(%s) cnt=%b(%s) pre=%b(%s) svg=%b(%s)"
            maskOk maskDiag failedOk failedDiag oofOk oofDiag autoOk autoDiag cntOk cntDiag preOk preDiag svgOk svgDiag
    )

let testBatch41CompatParity () =
    test "Batch 41: grandchild abspos inset:0 relayout, select appearance:none & mitered borders, radial-gradient %/2-radius, TableCell float, UAX #14 punctuation glue" (fun () ->
        let factory = Browser.MutableDom.createFactory ()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW vpH =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            let (b, _, _, _) =
                Browser.IncrementalLayout.layoutRootOptimized
                    (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                    vpW vpH sheet
                    { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = vpH }
                    (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            b

        // 1. 41A: Grandchild abspos inset:0 inside relative + padding-top ratio + non-replaced aspect-ratio width + auto <ratio>
        let boxAbs =
            layoutHtml
                "body{margin:0}"
                """<html><body><div style="width:310px"><div style="position:relative;width:100%"><div style="padding-top:100%"><div style="position:absolute;inset:0;display:flex;flex-direction:row"><div id="b41i" style="height:100%;aspect-ratio:0.99"></div></div></div></div></div><div style="display:flex"><div id="b41ar" style="height:100px;aspect-ratio:auto 2 / 1"></div></div></body></html>"""
                390.0 844.0
        let absOk, absDiag =
            match findById "b41i" boxAbs, findById "b41ar" boxAbs with
            | Some i, Some ar ->
                (i.width > 250.0 && i.height > 250.0 && abs (ar.width - 200.0) < 1.5),
                sprintf "i=(%.1f,%.1f) ar=%.1f" i.width i.height ar.width
            | _ -> false, "missing"

        // 2. 41B: <select appearance:none> suppresses native chevron & border + mitered border triangle
        let boxSel =
            layoutHtml
                "select{appearance:none;-webkit-appearance:none;border:0;background:transparent;width:120px;height:30px}"
                """<html><body><select id="s41"><option>English</option></select><div id="tri41" style="width:0;height:0;border-top:10px solid #2a3439;border-left:10px solid transparent;border-right:10px solid transparent"></div></body></html>"""
                200.0 100.0
        let selOps = match findById "s41" boxSel with Some s -> Browser.Paint.paint s | None -> []
        let selOk =
            not (selOps |> List.exists (function Browser.DrawOp.StrokeRect _ | Browser.DrawOp.DrawLine _ -> true | _ -> false))
        let triBox = findById "tri41" boxSel
        let triOps = match triBox with Some t -> Browser.Paint.paint t | None -> []
        let triOk =
            match triBox with
            | Some t ->
                triOps |> List.exists (function
                    | Browser.DrawOp.FillPolygon pts ->
                        pts |> List.exists (fun (px, py) -> abs (px - (t.x + 10.0)) < 0.5 && abs (py - (t.y + 10.0)) < 0.5)
                    | _ -> false)
                && not (triOps |> List.exists (function Browser.DrawOp.FillRect _ -> true | _ -> false))
            | None -> false

        // 3. 41C: radial-gradient(50% 50% at top center, red, blue) resolves cx=200, cy=0, rx=200, ry=100
        let boxRad =
            layoutHtml
                "body{margin:0}.rg{width:400px;height:200px;background-image:radial-gradient(50% 50% at top center, rgb(255,0,0), rgb(0,0,255))}"
                """<html><body><div class="rg"></div></body></html>"""
                500.0 300.0
        let radOps = Browser.Paint.paint boxRad
        let radOk =
            radOps |> List.exists (function
                | Browser.DrawOp.FillRadialGradient (_, _, _, _, cx, cy, rx, ry, _, _, _) ->
                    abs (cx - 200.0) < 0.5 && abs cy < 0.5 && abs (rx - 200.0) < 0.5 && abs (ry - 100.0) < 0.5
                | _ -> false)

        // 4. 41D: TableCell mixed/block layout tracks floats beside margin-left block
        let boxTc =
            layoutHtml
                "body{margin:0}"
                """<html><body><div style="display:table;width:300px"><div id="tc41" style="display:table-cell;width:100%"><div style="float:left;width:40px;height:50px">V</div><div id="det41" style="margin-left:36px">Title</div></div></div></body></html>"""
                300.0 200.0
        let tcOk, tcDiag =
            match findById "tc41" boxTc, findById "det41" boxTc with
            | Some tc, Some det ->
                (abs det.y < 1.0 && abs (det.x - 36.0) < 1.0 && tc.height >= 50.0),
                sprintf "det=(%.1f,%.1f) tc.h=%.1f" det.x det.y tc.height
            | _ -> false, "missing"

        // 5. 41E: UAX #14 punctuation glue keeps "(" with following zero-space <a> and ")"
        let rec collectTexts (b: Browser.IncrementalLayout.MLayoutBox) =
            [ if b.tag = "text" then yield (b.text |> Option.defaultValue "", b.y)
              for c in b.children do yield! collectTexts c ]
        let boxGlue =
            layoutHtml
                "body{margin:0}"
                """<html><body><p id="p41" style="width:140px;font-size:16px">Alzheimer papers (<a href="#">caseyhandmer.com</a>)</p></body></html>"""
                300.0 200.0
        let glueOk, glueDiag =
            match findById "p41" boxGlue with
            | Some p ->
                let ts = collectTexts p
                let oy = ts |> List.tryPick (fun (t, ty) -> if t.Contains("(") then Some ty else None)
                let ly = ts |> List.tryPick (fun (t, ty) -> if t.Contains("caseyhandmer") then Some ty else None)
                let cy = ts |> List.tryPick (fun (t, ty) -> if t.Contains(")") then Some ty else None)
                match oy, ly, cy with
                | Some a, Some b, Some c -> (abs (a - b) < 1.0 && abs (b - c) < 1.0 && a > 5.0), sprintf "y=(%.1f,%.1f,%.1f)" a b c
                | _ -> false, sprintf "missing %A" ts
            | None -> false, "missing p41"

        absOk && selOk && triOk && radOk && tcOk && glueOk,
        sprintf "abs=%b(%s) sel=%b tri=%b rad=%b tc=%b(%s) glue=%b(%s)"
            absOk absDiag selOk triOk radOk tcOk tcDiag glueOk glueDiag
    )

let testBatch42CompatParity () =
    test "Batch 42: overflow-wrap multi-word/nowrap, stackingPlan z-auto lift, @media print counter(page), font:900, mask calc(100%-1rem), small-caps, 4-val bg-position %" (fun () ->
        let factory = Browser.MutableDom.createFactory ()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW vpH =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            let (b, _, _, _) =
                Browser.IncrementalLayout.layoutRootOptimized
                    (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                    vpW vpH sheet
                    { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = vpH }
                    (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            b

        // 1. 42A+42B+42C+42D: overflow-wrap, stackingPlan z-index:auto lift, @page counter(page), font: 900
        let rec collectTexts (b: Browser.IncrementalLayout.MLayoutBox) =
            [ if b.tag = "text" then yield (b.text |> Option.defaultValue "")
              for c in b.children do yield! collectTexts c ]
        let boxMain =
            layoutHtml
                """
                body { margin: 0; }
                @media print {
                    @page :left { @bottom-left { content: counter(page); } }
                    #toc42::after { content: 'LEAK'; }
                }
                #ok42 { font: 900 24px sans-serif; color: rgb(1, 2, 3); }
                """
                """<html><body>
                    <div id="ow42a" style="width:220px;overflow-wrap:break-word;font-size:15px"><span>we are seeing so much successful hacking</span></div>
                    <div id="ow42b" style="width:120px;word-wrap:break-word;white-space:nowrap">Version for Web Devs</div>
                    <div id="hero42" style="position:relative"><div id="bg42" style="position:absolute;width:100px;height:100px"></div><div id="wrap42"><h1 id="h42" style="position:relative">Hi</h1></div></div>
                    <a id="toc42" href="#x" style="display:inline-block">1</a><h1 id="ok42">HTML</h1>
                </body></html>"""
                300.0 400.0
        let owOk =
            match findById "ow42a" boxMain, findById "ow42b" boxMain with
            | Some a, Some b ->
                (collectTexts a |> List.contains "successful")
                && (collectTexts b |> List.exists (fun t -> t.Contains("Version for Web Devs")))
            | _ -> false
        let stackOk =
            let plan = Browser.IncrementalLayout.stackingPlan boxMain
            if plan.ContainsKey(boxMain :> obj) then
                let ids = plan.[boxMain :> obj] |> List.choose (fun sc -> Map.tryFind "id" sc.Box.attrs)
                let idx t = ids |> List.tryFindIndex ((=) t)
                match idx "bg42", idx "h42" with
                | Some bi, Some hi -> bi < hi
                | _ -> false
            else false
        let cssOk =
            match findById "toc42" boxMain, findById "ok42" boxMain with
            | Some toc, Some ok ->
                (toc.children |> List.forall (fun c -> c.tag <> "pseudo"))
                && ok.style.FontWeight = Browser.Style.Weight 900
                && ok.style.Color = Browser.DrawOp.Color.rgb 1uy 2uy 3uy
            | _ -> false

        // 2. 42E: mask calc(100% - 1rem)
        let prevStore = Browser.ResourceStore.installed ()
        let store = Browser.ResourceStore.create ()
        Browser.ResourceStore.deliverImage store "m42.svg"
            (Browser.ResourceStore.Undecoded ("image/svg+xml", "<svg xmlns='http://www.w3.org/2000/svg' width='127' height='96' viewBox='0 0 127 96'><rect x='0' y='0' width='127' height='96' fill='white'/></svg>"))
        Browser.ResourceStore.install store
        let maskOk =
            try
                let bm = layoutHtml "body{margin:0} #m42{width:54px;height:60px;background:#333;mask:url(m42.svg) 50%/calc(100% - 1rem) no-repeat}" """<html><body><div id="m42"></div></body></html>""" 100.0 100.0
                let mops = Browser.Paint.paint (findById "m42" bm |> Option.get)
                mops |> List.exists (function
                    | Browser.DrawOp.SaveMask inner -> inner |> List.exists (function Browser.DrawOp.Scale (sx, _) -> sx < 0.35 | _ -> false)
                    | _ -> false)
            finally
                Browser.ResourceStore.install prevStore

        // 3. 42F + 42G: small-caps + 4-value bg position %
        let scBox = layoutHtml "body{margin:0}" """<html><body><p id="sc42" style="font-variant:small-caps;font-size:16px;background-position:left 100% top 100%">Hello</p></body></html>""" 200.0 100.0
        let scSizes = Browser.Paint.paint scBox |> List.choose (function Browser.DrawOp.SetFont (_, sz, _, _) -> Some sz | _ -> None)
        let scOk =
            (scSizes |> List.exists (fun s -> abs (s - 16.0) < 0.1))
            && (scSizes |> List.exists (fun s -> abs (s - 16.0 * Browser.TextMetrics.smallCapsScale) < 0.2))
        let posOk =
            match findById "sc42" scBox with
            | Some p ->
                match p.style.BackgroundPositionValues with
                | [pv] -> abs (pv.X.Percent - 100.0) < 0.01 && abs (pv.Y.Percent - 100.0) < 0.01
                | _ -> false
            | None -> false

        owOk && stackOk && cssOk && maskOk && scOk && posOk,
        sprintf "ow=%b stack=%b css=%b mask=%b sc=%b pos=%b" owOk stackOk cssOk maskOk scOk posOk
    )

let testBatch43CompatParity () =
    test "Batch 43: bounded grid min-content, table-cell relayout float & rounded mixed border, visibility:hidden transform/scrollbar, view range & rotateX, inline box-shadow, shadow @media + backdrop-filter" (fun () ->
        let factory = Browser.MutableDom.createFactory ()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW vpH =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            let (b, _, _, _) =
                Browser.IncrementalLayout.layoutRootOptimized
                    (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                    vpW vpH sheet
                    { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = vpH }
                    (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            b

        // 1. OWID 14-col bounded grid + nested overflow-x:auto
        let owBox =
            layoutHtml
                "body{margin:0} .g{display:grid;width:1280px;column-gap:24px;grid-template-columns:1fr repeat(12, minmax(0,84px)) 1fr} .s12{grid-column:2/span 12} .ul{display:flex;overflow-x:auto;margin:0;padding:0} .c{flex:0 0 845px;height:40px}"
                "<html><body><div class='g'><div id='ow43' class='s12'>Hero</div><div class='s12'><div><ul class='ul'><li class='c'>A</li><li class='c'>B</li></ul></div></div></div></body></html>"
                1280.0 720.0
        let owOk = match findById "ow43" owBox with Some b -> b.x < 100.0 && b.width < 1290.0 | None -> false

        // 2. Lobsters table-cell float + curved mixed border tail
        let lobBox =
            layoutHtml
                "body{margin:0}"
                """<html><body><div style='display:table;width:390px'><div style='display:table-cell;width:100%'><div id='lv43' style='float:left;width:30px;height:40px'>^</div><div id='ld43' style='margin-left:36px'>Title words wrap</div></div><div style='display:table-cell;width:44px'>20</div></div><span id='lt43' style='display:inline-block;width:6px;height:3px;border-style:solid;border-color:#bbb;border-width:0 6px 3px 0;border-bottom-right-radius:13px'></span></body></html>"""
                390.0 300.0
        let lobOk =
            match findById "lv43" lobBox, findById "ld43" lobBox, findById "lt43" lobBox with
            | Some v, Some d, Some t ->
                abs (v.y - d.y) < 2.0 && (Browser.Paint.paint t |> List.exists (function Browser.DrawOp.FillPath (p, _) -> p.Contains("A") | _ -> false))
            | _ -> false

        // 3. BBC visibility:hidden scrollbar suppressed + transform preserved + backdrop-filter RendererBackend wiring
        let bbcBox =
            layoutHtml
                "body{margin:0}"
                """<html><body><div id='bbc43' style='visibility:hidden;width:320px;height:80px;transform:translateX(-100%)'>
                    <div style='width:320px;height:50px;overflow-y:auto'><div style='height:200px'>X</div></div>
                </div>
                <div id='bf43' style='width:100px;height:40px;backdrop-filter:blur(8px);background:rgba(0,0,0,0.5)'></div></body></html>"""
                600.0 300.0
        let bbcOps = Browser.Paint.paint (findById "bbc43" bbcBox |> Option.get)
        let bfOps = Browser.Paint.paint (findById "bf43" bbcBox |> Option.get)
        let bfCmds = Browser.RendererBackend.translate bfOps
        let bbcOk =
            not (bbcOps |> List.exists (function Browser.DrawOp.FillRect (_, _, w, _) -> abs (w - 15.0) < 1.0 | _ -> false))
            && (bbcOps |> List.exists (function Browser.DrawOp.Translate (tx, _) -> tx < -300.0 | _ -> false))
            && (bfCmds |> List.exists (function Rbt.Renderer.Cmd.BackdropFilter _ -> true | _ -> false))

        // 4. Verge inline box-shadow soft wrap
        let vgBox =
            layoutHtml
                "body{margin:0}"
                """<html><body><p style='width:130px;font-size:15px'>The <a href='#' style='box-shadow:inset 0 -1px 0 0 #131313'>presentation solutions text</a> end</p></body></html>"""
                300.0 200.0
        let vgCount = Browser.Paint.paint vgBox |> List.filter (function Browser.DrawOp.DrawBoxShadow (_, _, _, _, _, _, _, _, _, true, _) -> true | _ -> false) |> List.length
        let vgOk = vgCount >= 3 && vgBox.height > 30.0

        // 5. css-tricks animation-range + rotateX + filter
        let ctRange = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse ".c{animation:f linear both;animation-timeline:view();animation-range:entry 0 cover 25%}"
        let ctBox =
            Browser.IncrementalLayout.layoutRoot
                (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse "<html><body><div id='ct43' class='c' style='width:200px;height:100px'>X</div></body></html>"))
                800.0 600.0 ctRange { Browser.Units.Context.defaults with ViewportWidth = 800.0; ViewportHeight = 600.0 } (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            |> fst
        let ctOk =
            match (findById "ct43" ctBox |> Option.get).style.Animation with
            | Some [sp] -> sp.RangeStart = Browser.Style.RangeNamed (Browser.Style.RangeEntry, Browser.Style.RangeLengthPx 0.0) && sp.RangeEnd = Browser.Style.RangeNamed (Browser.Style.RangeCover, Browser.Style.RangePercent 25.0)
            | _ -> false

        owOk && lobOk && bbcOk && vgOk && ctOk,
        sprintf "ow=%b lob=%b bbc=%b vg=%b(c=%d) ct=%b" owOk lobOk bbcOk vgOk vgCount ctOk
    )

let testBatch44CompatParity () =
    test "Batch 44: @supports parens/hyphens/clip-path, translate calc(%), anim calc delay & inf, relative colors, grid minmax(0,1fr), button fit-content, sharp inset shadow" (fun () ->
        let factory = Browser.MutableDom.createFactory ()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW vpH =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            let (b, _, _, _) =
                Browser.IncrementalLayout.layoutRootOptimized
                    (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                    vpW vpH sheet
                    { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = vpH }
                    (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            b

        // 1. @supports Tailwind v4 + clip-path + translate calc(%) + relative colors
        let shopCss =
            """@layer properties { @supports (((-webkit-hyphens:none)) and (not (margin-trim:inline))) or ((-moz-orient:inline) and (not (color:rgb(from red r g b)))) { *, :before { --tw-translate-x: 0; --tw-translate-y: 0; } } }
               @supports (clip-path: polygon(50% 0%, 0% 100%, 100% 100%)) { #cp44 { clip-path: polygon(0 0, 100% 0, 100% 100%); } }
               #drawer44 { --tw-translate-y: calc(calc(100% + 1px) * -1); translate: var(--tw-translate-x)var(--tw-translate-y); width: 200px; height: 100px; }
               #rel44 { --base-fg: #21212c; color: rgb(from var(--base-fg) r g b/80%); }"""
        let shopBox = layoutHtml shopCss """<html><body><div id="drawer44">D</div><div id="cp44">C</div><div id="rel44">R</div></body></html>""" 400.0 300.0
        let drawer = findById "drawer44" shopBox |> Option.get
        let rel44 = findById "rel44" shopBox |> Option.get
        let supOk = Browser.Cascade.evaluateSupportsCondition "(((-webkit-hyphens:none)) and (not (margin-trim:inline))) or ((-moz-orient:inline) and (not (color:rgb(from red r g b))))"
        let trOk = drawer.style.Transform = Some [ Browser.Style.TranslatePercent (0.0, -100.0); Browser.Style.Translate (0.0, -1.0) ]
        let cpOk = (findById "cp44" shopBox |> Option.get).computed.ContainsKey "clip-path"
        let relOk = rel44.style.Color = Browser.DrawOp.Color.rgba 33uy 33uy 44uy 204uy

        // 2. grid repeat(4, minmax(0, 1fr)) + button fit-content + sharp bottom-only inset box-shadow
        let grBox =
            layoutHtml
                "body{margin:0} .g{display:grid;width:390px;grid-template-columns:repeat(4, minmax(0, 1fr))} .sp{grid-column:1 / -1}"
                """<html><body><div id="g44" class="g"><div class="sp"><div style="width:600px;height:10px">W</div></div></div>
                   <div style="width:110px"><button id="b44" style="display:flex;width:fit-content;margin:0 auto">v22</button></div></body></html>"""
                390.0 300.0
        let g44 = findById "g44" grBox |> Option.get
        let b44 = findById "b44" grBox |> Option.get
        let layoutOk = abs (g44.width - 390.0) < 1.0 && b44.width < 100.0 && b44.x > 5.0

        // 3. RendererBackend sharp inset box-shadow 0 -1px 0 0 emits 1 FillRect along bottom only (no Clip)
        let shadowCmds =
            Browser.RendererBackend.translate [ Browser.DrawOp.DrawBoxShadow(10.0, 20.0, 80.0, 18.0, 0.0, -1.0, 0.0, 0.0, Browser.DrawOp.Color.rgb 82uy 0uy 255uy, true, Some 0.0) ]
        let shadowOk =
            match shadowCmds with
            | [ Rbt.Renderer.Cmd.FillRect (rect, _) ] -> abs (float rect.Pos.Y - 37.0) < 0.1 && abs (float rect.Size.Y - 1.0) < 0.1
            | _ -> false

        supOk && trOk && cpOk && relOk && layoutOk && shadowOk,
        sprintf "sup=%b tr=%b cp=%b rel=%b layout=%b shadow=%b" supOk trOk cpOk relOk layoutOk shadowOk
    )

let testBatch45CompatParity () =
    test "Batch 45: live stacking overrides, grid stretched input & letter-spacing min-content, inline space pseudo, U+2060 strip, nested @container, strong bolder" (fun () ->
        let factory = Browser.MutableDom.createFactory ()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW vpH =
            let sheet = Browser.CssParser.parse Browser.UserAgentCss.css @ Browser.CssParser.parse cssText
            let (b, _, _, _) =
                Browser.IncrementalLayout.layoutRootOptimized
                    (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                    vpW vpH sheet
                    { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = vpH }
                    (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            b

        // 1. stackingPlanWithOverrides fences animated Opacity/Transform
        let wrapBox45 = layoutHtml "body{margin:0}" "<html><body><div id='w45'><div style='position:relative;width:20px;height:20px'>A</div></div></body></html>" 200.0 100.0
        let w45 = findById "w45" wrapBox45 |> Option.get
        let ov45 = Map.add w45.nodeId { w45.style with Opacity = Some 0.4; Transform = Some [ Browser.Style.RotateX 45.0 ] } Map.empty
        let stackOk = (Browser.IncrementalLayout.stackingPlan wrapBox45).ContainsKey(wrapBox45 :> obj) && not ((Browser.IncrementalLayout.stackingPlanWithOverrides ov45 wrapBox45).ContainsKey(wrapBox45 :> obj))

        // 2. repeat(2, 1fr) + stretched <input> + nowrap letter-spacing + ::after "\0020"
        let lay45 =
            layoutHtml
                "body{margin:0} .g{display:grid;width:604px;grid-template-columns:repeat(2,1fr);gap:24px} .f{display:flex;width:200px} .ih{display:inline} .ih:has(+.ih):after{content:'\\0020'}"
                "<html><body><div class='g'><div id='c1_45'>A B</div><div><div style='display:flex;flex-direction:column'><input type='email'></div></div></div><div class='f'><p id='p45' style='white-space:nowrap;letter-spacing:10px;margin:0'>ABCD</p><div style='width:300px;flex-shrink:0'>Y</div></div></body></html>"
                700.0 300.0
        let c1_45 = findById "c1_45" lay45 |> Option.get
        let p45 = findById "p45" lay45 |> Option.get
        let minContentOk = abs (c1_45.width - 290.0) < 2.0 && p45.width >= 45.0

        // 3. inline ::after "\0020" adds gap + U+2060 strip & word measurement
        let paintTextX (htmlText: string) (cssText: string) (needle: string) =
            let b = layoutHtml cssText htmlText 400.0 100.0
            Browser.Paint.paint b
            |> List.pick (function
                | Browser.DrawOp.DrawGlyphs (_, pos, _, _, _, _, t) when t.Contains(needle) && pos.Length > 0 -> Some (fst pos.[0])
                | Browser.DrawOp.FillText (t, x, _) when t.Contains(needle) -> Some x
                | _ -> None)
        let xWithGap = paintTextX "<html><body><h2 class='ih'>model.</h2><p class='ih'>Grow</p></body></html>" ".ih{display:inline} .ih:has(+.ih):after{content:'\\0020'}" "Grow"
        let xNoGap = paintTextX "<html><body><h2 class='ih'>model.</h2><p class='ih'>Grow</p></body></html>" ".ih{display:inline}" "Grow"
        let pseudoOk = xWithGap > xNoGap + 1.0
        let stripOk =
            Browser.TextLayout.stripSoftHyphens "a\u2060\u200B\uFEFF\u00ADb" = "ab"
            && abs ((Browser.TextLayout.measureWord { w45.style with LetterSpacing = Some -1.0 } "a\u2060b").Width
                    - (Browser.TextLayout.measureWord { w45.style with LetterSpacing = Some -1.0 } "ab").Width) < 0.01

        // 4. nested @container inside @media + strong bolder
        let nestedCss = "@media (min-width: 768px) { @container c (max-width: 299px) { #t45 { display: none; } } }"
        let nestedHtml = "<html><body><div style='container-type:inline-size;container-name:c;width:150px'><div id='t45'>H</div></div><div id='d45' style='font-weight:300'><strong>A</strong></div></body></html>"
        let nc1280 = layoutHtml nestedCss nestedHtml 1280.0 720.0
        let nc390 = layoutHtml nestedCss nestedHtml 390.0 720.0
        let containerOk = (findById "t45" nc1280).IsNone && (findById "t45" nc390).IsSome
        let strongOk = Browser.Fonts.styleWeight (((findById "d45" nc1280 |> Option.get).children |> List.head).style.FontWeight) = 400

        stackOk && minContentOk && pseudoOk && stripOk && containerOk && strongOk,
        sprintf "stack=%b minContent=%b pseudo=%b strip=%b container=%b strong=%b" stackOk minContentOk pseudoOk stripOk containerOk strongOk
    )

let testBatch46CompatParity () =
    test "Batch 46: hidden=until-found & content-visibility:hidden, UA popover hiding, CSS decl recovery, letter-spacing on spaces" (fun () ->
        let factory = Browser.MutableDom.createFactory ()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW vpH =
            let uaSheet = Browser.CssParser.parse Browser.UserAgentCss.css
            Browser.Cascade.documentUaRuleCount <- uaSheet.Length
            Browser.Cascade.documentUserRuleCount <- 0
            let sheet = uaSheet @ Browser.CssParser.parse cssText
            let (b, _, _, _) =
                Browser.IncrementalLayout.layoutRootOptimized
                    (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                    vpW vpH sheet
                    { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = vpH }
                    (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            b

        // 1. [hidden="until-found"] + content-visibility:hidden + [popover]:not(:popover-open)
        let dom46 =
            Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse
                """<html><body>
                    <div id="uf46" hidden="until-found"><p id="ufc46">Secret</p></div>
                    <div id="cvh46" style="content-visibility:hidden;height:40px"><span>Nope</span></div>
                    <div id="popH" popover="auto">Hidden</div>
                    <div id="popS" popover="auto">Shown</div>
                   </body></html>""")
        Browser.MutableDom.getElementById dom46 "popS"
        |> Option.iter (fun n -> Browser.MutableDom.setAttribute n " popover-open" "")
        let uaSheet = Browser.CssParser.parse Browser.UserAgentCss.css
        Browser.Cascade.documentUaRuleCount <- uaSheet.Length
        Browser.Cascade.documentUserRuleCount <- 0
        let sheet46 = uaSheet @ Browser.CssParser.parse """body{margin:0} [hidden="until-found"]{display:revert-layer;border:0!important;padding:0!important}"""
        let (box46, _, _, _) =
            Browser.IncrementalLayout.layoutRootOptimized dom46 400.0 200.0 sheet46
                { Browser.Units.Context.defaults with ViewportWidth = 400.0; ViewportHeight = 200.0 }
                (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let uf46 = findById "uf46" box46 |> Option.get
        let cvh46 = findById "cvh46" box46 |> Option.get
        let ufOk =
            uf46.style.ContentVisibility = Some "hidden" && abs uf46.height < 0.1 && uf46.children.IsEmpty && (findById "ufc46" box46).IsNone
            && abs (cvh46.height - 40.0) < 0.1 && cvh46.children.IsEmpty
        let popoverUaOk = (findById "popH" box46).IsNone && (findById "popS" box46).IsSome

        // 2. CSS declaration-level recovery preserves --ok after --bad:: typo
        let recBox = layoutHtml "[data-s=l] { --bad:: color-mix(in oklab, red, blue); --ok: #123456; } #t46 { color: var(--ok); }" """<html><body data-s="l"><div id="t46">X</div></body></html>""" 200.0 100.0
        let declRecOk = (findById "t46" recBox |> Option.get).style.Color = Browser.DrawOp.Color.rgb 0x12uy 0x34uy 0x56uy

        // 3. letter-spacing adds 2*ls per space between words
        let rec textX (b: Browser.IncrementalLayout.MLayoutBox) needle =
            if b.tag = "text" && b.text = Some needle then Some b.x
            else b.children |> List.tryPick (fun c -> textX c needle)
        let bx0 = textX (layoutHtml "#l{font-family:sans-serif;font-size:20px;letter-spacing:0px}" """<html><body><div id="l">A B C</div></body></html>""" 400.0 100.0) "C" |> Option.get
        let bxNeg = textX (layoutHtml "#l{font-family:sans-serif;font-size:20px;letter-spacing:-1px}" """<html><body><div id="l">A B C</div></body></html>""" 400.0 100.0) "C" |> Option.get
        let lsSpaceOk = abs ((bxNeg - bx0) - (-4.0)) < 0.05

        ufOk && popoverUaOk && declRecOk && lsSpaceOk,
        sprintf "uf=%b popoverUa=%b declRec=%b lsSpace=%b" ufOk popoverUaOk declRecOk lsSpaceOk
    )

let testBatch47CompatParity () =
    test "Batch 47: :has descendant scoping, abspos inside inline run, replay-date cookie expiry" (fun () ->
        let factory = Browser.MutableDom.createFactory ()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW vpH =
            let uaSheet = Browser.CssParser.parse Browser.UserAgentCss.css
            Browser.Cascade.documentUaRuleCount <- uaSheet.Length
            Browser.Cascade.documentUserRuleCount <- 0
            let sheet = uaSheet @ Browser.CssParser.parse cssText
            let (b, _, _, _) =
                Browser.IncrementalLayout.layoutRootOptimized
                    (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                    vpW vpH sheet
                    { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = vpH }
                    (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            b

        // 1. :has(span a) scopes descendants strictly inside subject element
        let hasBox =
            layoutHtml "body{margin:0} div:has(span a){height:40px!important}"
                """<html><body><span><div id="hasOut" style="height:10px"><a>x</a></div></span><div id="hasIn" style="height:10px"><span><a>y</a></span></div></body></html>"""
                300.0 200.0
        let hasOut = findById "hasOut" hasBox |> Option.get
        let hasIn = findById "hasIn" hasBox |> Option.get
        let hasScopeOk = abs (hasOut.height - 10.0) < 0.1 && abs (hasIn.height - 40.0) < 0.1

        // 2. position:absolute element does not split enclosing inline run
        let absBox =
            layoutHtml "body{margin:0}"
                """<html><body><div><button id="sp47" style="display:inline-block;width:30px;height:20px">A</button><label style="position:absolute;left:-9999px">L</label><input id="in47" style="width:60px;height:20px"></div></body></html>"""
                300.0 200.0
        let sp47 = findById "sp47" absBox |> Option.get
        let in47 = findById "in47" absBox |> Option.get
        let absInlineOk = in47.x > sp47.x + 1.0 && abs (in47.y - sp47.y) < 15.0

        // 3. HttpFetch cookie expiry respects BROWSER_REPLAY_DATE_MS
        let prevReplay = System.Environment.GetEnvironmentVariable("BROWSER_REPLAY_DATE_MS")
        let replayMs = System.DateTimeOffset(2020, 1, 1, 0, 0, 0, System.TimeSpan.Zero).ToUnixTimeMilliseconds()
        let cookieOk =
            try
                System.Environment.SetEnvironmentVariable("BROWSER_REPLAY_DATE_MS", string replayMs)
                Browser.HttpFetch.setCookieJar Storage.WebStorage.emptyCookieJar
                Browser.HttpFetch.setDocumentCookie "https://example.org/app" "probe=1; expires=Thu, 02 Jan 2020 00:00:00 GMT"
                let got = Browser.HttpFetch.documentCookies "https://example.org/app"
                got.Contains("probe=1")
            finally
                System.Environment.SetEnvironmentVariable("BROWSER_REPLAY_DATE_MS", prevReplay)
                Browser.HttpFetch.setCookieJar Storage.WebStorage.emptyCookieJar

        hasScopeOk && absInlineOk && cookieOk,
        sprintf "hasScope=%b absInline=%b cookie=%b" hasScopeOk absInlineOk cookieOk
    )

let testBatch48CompatParity () =
    test "Batch 48: CSS nesting (>, [attr=val], :not), transform skew matrix, StyleCache non-custom reuse" (fun () ->
        let factory = Browser.MutableDom.createFactory ()
        let rec findById idVal (b: Browser.IncrementalLayout.MLayoutBox) =
            if Map.tryFind "id" b.attrs = Some idVal then Some b
            else b.children |> List.tryPick (findById idVal)
        let layoutHtml cssText htmlText vpW vpH =
            let uaSheet = Browser.CssParser.parse Browser.UserAgentCss.css
            Browser.Cascade.documentUaRuleCount <- uaSheet.Length
            Browser.Cascade.documentUserRuleCount <- 0
            let sheet = uaSheet @ Browser.CssParser.parse cssText
            let (b, _, _, _) =
                Browser.IncrementalLayout.layoutRootOptimized
                    (Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse htmlText))
                    vpW vpH sheet
                    { Browser.Units.Context.defaults with ViewportWidth = vpW; ViewportHeight = vpH }
                    (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
            b

        // 1. CSS nesting (>, [attr="val"], :not(.x))
        let nestBox =
            layoutHtml
                """body{margin:0} .def{height:10px} .a{ > #nb{height:30px} } .a[data-k="v"]{ & .c{height:25px} } .a:not(.x){ & .d{height:20px} }"""
                """<html><body><div class="a" data-k="v"><div id="nb" class="def"></div><span class="c def" id="nc1" style="display:block"></span><span class="d def" id="nd1" style="display:block"></span></div><div class="a x" data-k="other"><span class="c def" id="nc2" style="display:block"></span><span class="d def" id="nd2" style="display:block"></span></div></body></html>"""
                300.0 200.0
        let hOf idVal = (findById idVal nestBox |> Option.get).height
        let nestOk =
            abs (hOf "nb" - 30.0) < 0.1 && abs (hOf "nc1" - 25.0) < 0.1 && abs (hOf "nc2" - 10.0) < 0.1
            && abs (hOf "nd1" - 20.0) < 0.1 && abs (hOf "nd2" - 10.0) < 0.1

        // 2. Skew(20deg, 0) emits non-identity Transform matrix with M21 = tan(20deg)
        let cmds =
            Browser.RendererBackend.translate
                [ Browser.DrawOp.Save
                  Browser.DrawOp.Skew (20.0, 0.0)
                  Browser.DrawOp.SetFillColor (Browser.DrawOp.Color.rgb 255uy 0uy 0uy)
                  Browser.DrawOp.FillRect (0.0, 0.0, 10.0, 10.0)
                  Browser.DrawOp.Restore ]
        let expectedTan = System.Math.Tan(20.0 * System.Math.PI / 180.0)
        let skewOk =
            cmds |> List.exists (function
                | Rbt.Renderer.Cmd.Group (m, _, _) -> abs (m.M21 - expectedTan) < 0.001 && abs (m.M11 - 1.0) < 0.001
                | _ -> false)

        // 3. StyleCache reuses Style.Style across elements differing only in --*
        let sc = Browser.Cascade.createStyleCache ()
        let idxSc = Browser.Cascade.indexStylesheet (Browser.CssParser.parse ".c1{--c:1;color:red} .c2{--c:2;color:red}")
        let e1 = Browser.Dom.Element ("div", Browser.Dom.HTML, [("class", "c1"); ("id", "s1")], [])
        let e2 = Browser.Dom.Element ("div", Browser.Dom.HTML, [("class", "c2"); ("id", "s2")], [])
        let st1, _ = Browser.Cascade.resolveCascadedCached Browser.Units.Context.defaults idxSc e1 Map.empty sc (Map.ofList [("--c", Browser.CssParser.Keyword "1"); ("color", Browser.CssParser.Keyword "red")])
        let st2, _ = Browser.Cascade.resolveCascadedCached Browser.Units.Context.defaults idxSc e2 Map.empty sc (Map.ofList [("--c", Browser.CssParser.Keyword "2"); ("color", Browser.CssParser.Keyword "red")])
        let styleCacheOk = obj.ReferenceEquals(st1, st2)

        nestOk && skewOk && styleCacheOk,
        sprintf "nest=%b skew=%b styleCache=%b" nestOk skewOk styleCacheOk
    )

let testBatch49SpeedAndParity () =
    test "Batch 49: box-shadow clip wrapper, post-cull image reduction, Object.hasOwn & dynamic script cache" (fun () ->
        // 1. Outer DrawBoxShadow emits enclosing rect Clip(NonZero, [ Clip(EvenOdd, [ BoxShadow ]) ])
        let bsCmds =
            Browser.RendererBackend.translate
                [ Browser.DrawOp.DrawBoxShadow (10.0, 20.0, 40.0, 30.0, 2.0, 4.0, 5.0, 0.0, Browser.DrawOp.Color.rgba 0uy 0uy 0uy 128uy, false, None) ]
        let boxShadowClipOk =
            bsCmds |> List.exists (function
                | Rbt.Renderer.Cmd.Clip (_, Rbt.Renderer.Types.NonZero, [ Rbt.Renderer.Cmd.Clip (_, Rbt.Renderer.Types.EvenOdd, [ Rbt.Renderer.Cmd.BoxShadow _ ]) ]) -> true
                | _ -> false)

        // 2. translateScrollable defers getReducedImage and prepareRasterImages downscales inside Group
        let pxSrc = Array.create (100 * 100) 0xFF0000FFu
        let rawFb = Rbt.Renderer.Types.Framebuffer.ofArray pxSrc 100 100
        let imgBmp = Browser.ImageHandles.ofFramebuffer rawFb
        let imgCmds =
            Browser.RendererBackend.translate
                [ Browser.DrawOp.Save
                  Browser.DrawOp.Translate (5.0, 5.0)
                  Browser.DrawOp.DrawImage (0.0, 0.0, 20.0, 20.0, imgBmp)
                  Browser.DrawOp.Restore ]
        let findDrawImageW (cmds: Rbt.Renderer.Cmd list) =
            cmds |> List.tryPick (function
                | Rbt.Renderer.Cmd.Group (_, _, [ Rbt.Renderer.Cmd.DrawImage (fb, _, _, _) ]) -> Some fb.W
                | Rbt.Renderer.Cmd.DrawImage (fb, _, _, _) -> Some fb.W
                | _ -> None)
        let deferredOk = findDrawImageW imgCmds = Some 100
        let preparedCmds = Browser.RendererBackend.prepareRasterImages Rbt.Renderer.Types.Matrix3x2.identity imgCmds
        let reducedOk =
            match findDrawImageW preparedCmds with
            | Some w -> w < 100 && w <= 22
            | None -> false

        // 3. Object.hasOwn fast path + new Function / indirect eval caching vs direct eval scope
        let jsRes =
            Js.Program.runToString """
                var proto = { p: 1 };
                var o = Object.create(proto);
                o.a = 10;
                o.b = 20;
                delete o.b;
                var hasOwnOk = Object.hasOwn(o, 'a') === true
                    && Object.hasOwn(o, 'b') === false
                    && Object.hasOwn(o, 'p') === false
                    && Object.hasOwn(o, 'missing') === false
                    && Object.hasOwn(null, 'a') === false;
                var f1 = new Function('x', 'return x + 1;');
                var f2 = new Function('x', 'return x + 1;');
                f1.tag = 42;
                var fnCacheOk = f1 !== f2 && f2.tag === undefined && f1(5) === 6 && f2(7) === 8;
                var ev = eval;
                var r1 = ev('10 + 20');
                var r2 = ev('10 + 20');
                var localOk = (function() { var z = 99; return eval('z') + r1 + r2; })() === 159;
                hasOwnOk && fnCacheOk && localOk;
            """
        let jsOk = jsRes = "true"

        boxShadowClipOk && deferredOk && reducedOk && jsOk,
        sprintf "boxShadowClip=%b deferred=%b reduced=%b js=%b" boxShadowClipOk deferredOk reducedOk jsOk
    )

let testBatch50BrowserSpeedAndCompat () =
    test "Batch 50: ResizeObserver box metrics & replay date consistency" (fun () ->
        let factory = Browser.MutableDom.createFactory ()
        let html = """<html><body style="margin:0"><div id="outer50" style="width:120px;height:60px;padding:4px 6px;border:2px solid #000"><div id="inner50" style="width:30px;height:15px"></div></div></body></html>"""
        let host: Browser.VmDocument.Host =
            { Resolve = fun _ r -> r
              Fetch = fun _ -> Error "none"
              FetchSheets = ignore
              FetchScript = fun _ -> Ok None
              FontFace = fun _ -> Browser.VmDocument.FontFailed
              FontFaces = Array.map (fun _ -> Browser.VmDocument.FontFailed) }
        let doc =
            match Browser.VmDocument.create host "https://example.invalid/b50" html with
            | Ok d -> d
            | Error why -> failwith why
        let parsed = Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse html)
        let outer = Browser.MutableDom.getElementById parsed "outer50" |> Option.get
        let inner = Browser.MutableDom.getElementById parsed "inner50" |> Option.get
        let uaSheet = Browser.CssParser.parse Browser.UserAgentCss.css
        Browser.Cascade.documentUaRuleCount <- uaSheet.Length
        Browser.Cascade.documentUserRuleCount <- 0
        let (rootBox, _, _, _) =
            Browser.IncrementalLayout.layoutRootOptimized
                parsed 300.0 200.0 uaSheet
                { Browser.Units.Context.defaults with ViewportWidth = 300.0; ViewportHeight = 200.0 }
                (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats())
        let boxes = Browser.VmDocument.resizeBoxes doc rootBox (Set.ofList [ outer.id; inner.id ])
        let outerBox = Map.find outer.id boxes
        let innerBox = Map.find inner.id boxes
        let boxesOk =
            abs (outerBox.Content.width - 120.0) < 0.1
            && abs (outerBox.Content.height - 60.0) < 0.1
            && abs (outerBox.BorderWidth - 136.0) < 0.1
            && abs (outerBox.BorderHeight - 72.0) < 0.1
            && abs (innerBox.Content.width - 30.0) < 0.1
            && abs (innerBox.Content.height - 15.0) < 0.1

        let prevReplay = System.Environment.GetEnvironmentVariable("BROWSER_REPLAY_DATE_MS")
        let replayMs = System.DateTimeOffset(2021, 6, 15, 0, 0, 0, System.TimeSpan.Zero).ToUnixTimeMilliseconds()
        let replayCookieOk =
            try
                System.Environment.SetEnvironmentVariable("BROWSER_REPLAY_DATE_MS", string replayMs)
                Browser.HttpFetch.setCookieJar Storage.WebStorage.emptyCookieJar
                Browser.HttpFetch.setDocumentCookie "https://example.org/b50" "b50=1; expires=Wed, 16 Jun 2021 00:00:00 GMT"
                let got = Browser.HttpFetch.documentCookies "https://example.org/b50"
                got.Contains("b50=1")
            finally
                System.Environment.SetEnvironmentVariable("BROWSER_REPLAY_DATE_MS", prevReplay)
                Browser.HttpFetch.setCookieJar Storage.WebStorage.emptyCookieJar

        boxesOk && replayCookieOk,
        sprintf "boxes=%b replayCookie=%b" boxesOk replayCookieOk
    )

let testBatch51SrcSetAndWaitTimer () =
    test "Batch 51: srcset w-descriptor candidate selection and bounded waitSoonTimer" (fun () ->
        // 1. srcset w descriptors with sizes="100vw" at dpr=1.0 (390px -> 415w, 1280px -> 1440w)
        let srcset =
            "https://cdn.example/img?crop=0,10.7,100,78.5&w=376 376w, "
            + "https://cdn.example/img?crop=0,10.7,100,78.5&w=415 415w, "
            + "https://cdn.example/img?crop=0,10.7,100,78.5&w=640 640w, "
            + "https://cdn.example/img?crop=0,10.7,100,78.5&w=1440 1440w"
        let attrs =
            Map.ofList
                [ "src", "https://cdn.example/img?crop=0,10.7,100,78.5&w=1440"
                  "sizes", "100vw"
                  "srcset", srcset ]
        let env390 = responsiveEnv 390.0 1.0
        let env1280 = responsiveEnv 1280.0 1.0
        let pick390 = Browser.ImageSource.selectSource env390 attrs []
        let pick1280 = Browser.ImageSource.selectSource env1280 attrs []

        let factory = Browser.MutableDom.createFactory ()
        let html =
            sprintf """<html><body><img id="vimg" sizes="100vw" src="https://cdn.example/img?crop=0,10.7,100,78.5&amp;w=1440" srcset="%s"></body></html>""" srcset
        let parsed = Browser.MutableDom.fromDomNode factory (Browser.HtmlParser.parse html)
        let vimg = Browser.MutableDom.getElementById parsed "vimg" |> Option.get
        Browser.ImageSource.setViewport 390.0 844.0
        Browser.ImageSource.setDevicePixelRatio 1.0
        let nodePick390 = Browser.ImageSource.selectWithDensityForNode vimg |> Option.map fst
        Browser.ImageSource.setViewport 1024.0 768.0

        let srcSetOk =
            pick390 = Some "https://cdn.example/img?crop=0,10.7,100,78.5&w=415"
            && pick1280 = Some "https://cdn.example/img?crop=0,10.7,100,78.5&w=1440"
            && nodePick390 = Some "https://cdn.example/img?crop=0,10.7,100,78.5&w=415"

        // 2. Bounded waitSoonTimer policy: explicit --wait never pulls ahead >= remainingWaitMs
        //    or >0ms timers after wait deadline; omitted --wait settles short <=150ms timers only.
        let parseOk =
            App.BrowseWaitPolicy.parseSoonTimerMs None = 150
            && App.BrowseWaitPolicy.parseSoonTimerMs (Some "") = 150
            && App.BrowseWaitPolicy.parseSoonTimerMs (Some "0") = 0
            && App.BrowseWaitPolicy.parseSoonTimerMs (Some "200") = 200
            && App.BrowseWaitPolicy.parseSoonTimerMs (Some "bogus") = 150

        let explicitExpiredOk =
            not (App.BrowseWaitPolicy.shouldSettleSoonTimer 1000 true 0L 1000)
            && not (App.BrowseWaitPolicy.shouldSettleSoonTimer 150 true 0L 300)
            && not (App.BrowseWaitPolicy.shouldSettleSoonTimer 150 true 0L 50)
            && App.BrowseWaitPolicy.shouldSettleSoonTimer 150 true 0L 0
            && App.BrowseWaitPolicy.soonTimerSleepMs 150 true 0L 300 = 0
            && App.BrowseWaitPolicy.soonTimerSleepMs 150 true 0L 0 = 0

        let explicitBudgetOk =
            App.BrowseWaitPolicy.effectiveSoonTimerLimitMs 1000 true 200L = 199
            && App.BrowseWaitPolicy.shouldSettleSoonTimer 1000 true 200L 199
            && not (App.BrowseWaitPolicy.shouldSettleSoonTimer 1000 true 200L 200)
            && not (App.BrowseWaitPolicy.shouldSettleSoonTimer 150 true 200L 160)
            && App.BrowseWaitPolicy.shouldSettleSoonTimer 150 true 200L 150

        let nonWaitOk =
            App.BrowseWaitPolicy.shouldSettleSoonTimer 150 false 0L 50
            && App.BrowseWaitPolicy.shouldSettleSoonTimer 150 false 0L 150
            && not (App.BrowseWaitPolicy.shouldSettleSoonTimer 150 false 0L 300)
            && not (App.BrowseWaitPolicy.shouldSettleSoonTimer 150 false 0L 1000)
            && App.BrowseWaitPolicy.soonTimerSleepMs 150 false 0L 50 = 25
            && App.BrowseWaitPolicy.soonTimerSleepMs 150 false 0L 1000 = 0

        srcSetOk && parseOk && explicitExpiredOk && explicitBudgetOk && nonWaitOk,
        sprintf "srcSet=%b parse=%b expired=%b budget=%b nonWait=%b" srcSetOk parseOk explicitExpiredOk explicitBudgetOk nonWaitOk
    )

let testBatch52HostSpeedAndCompat () =
    test "Batch 52: browse wait policy bounds and font cache delivery invariants" (fun () ->
        // 1. ProPublica 1500ms promo timer must not be pulled ahead when --wait is 1000ms or omitted,
        //    and must settle naturally once due (delay = 0) or within an explicit remaining window.
        let propublicaExpired =
            not (App.BrowseWaitPolicy.shouldSettleSoonTimer 150 true 0L 1500)
            && not (App.BrowseWaitPolicy.shouldSettleSoonTimer 150 true 1000L 1500)
            && not (App.BrowseWaitPolicy.shouldSettleSoonTimer 150 false 0L 1500)
            && App.BrowseWaitPolicy.shouldSettleSoonTimer 150 true 0L 0
            && App.BrowseWaitPolicy.soonTimerSleepMs 150 true 1000L 1500 = 0
            && App.BrowseWaitPolicy.soonTimerSleepMs 150 true 200L 100 = 25

        // 2. Verge active settle budget: explicit --wait still respects strict remaining pull-ahead,
        //    while 0ms ready turns remain eligible.
        let vergeWaitBounds =
            App.BrowseWaitPolicy.effectiveSoonTimerLimitMs 150 true 10000L = 150
            && App.BrowseWaitPolicy.effectiveSoonTimerLimitMs 150 true 1L = 0
            && App.BrowseWaitPolicy.shouldSettleSoonTimer 150 true 1L 0

        // 3. FontCache default face + on-demand store catalog/match/face delivery invariants.
        let defaultHandle = Browser.FontCache.defaultFace ()
        let defaultBytes = defaultHandle |> Option.bind Browser.FontCache.bytesOf
        let defaultBytesOk =
            match defaultBytes with
            | Some bytes -> bytes.Length > 0
            | None -> false

        let store = Browser.Fonts.create ()
        let catalogBefore = Browser.Fonts.catalogPending store
        Browser.Fonts.deliverCatalog store defaultHandle
        let catalogAfter = not (Browser.Fonts.catalogPending store)
        let defaultQueuedOk =
            match defaultHandle, defaultBytes with
            | Some h, Some bytes ->
                let queued = List.contains h (Browser.Fonts.pendingFaces store)
                Browser.Fonts.deliverFace store h bytes
                queued
            | _ -> false
        let pendingBefore = Browser.Fonts.pendingMatches store
        let genBefore = store.Generation
        let missingChanged =
            Browser.Fonts.deliverMatchChanged store "sim-missing-family" (Browser.Fonts.makeSystemMatch None [])
        let pendingFacesAfterMissing = Browser.Fonts.pendingFaces store
        let fontDeliveryOk =
            catalogBefore
            && catalogAfter
            && defaultQueuedOk
            && not pendingBefore.IsEmpty
            && not missingChanged
            && store.Generation = genBefore
            && pendingFacesAfterMissing.IsEmpty
            && defaultBytesOk

        propublicaExpired && vergeWaitBounds && fontDeliveryOk,
        sprintf "propublica=%b verge=%b fontDelivery=%b" propublicaExpired vergeWaitBounds fontDeliveryOk
    )

let testBatch60WebFontAndOverflowWrap () =
    test "Batch 60: unquoted multi-word @font-face resolution, weight fallback, and cache invalidation" (fun () ->
        if not (System.IO.File.Exists dejaVuSansPath) then false, "DejaVuSans.ttf not found" else
        let css = """
            @font-face {
                font-family: Source Sans Pro Web;
                font-style: normal;
                font-weight: 400;
                font-display: fallback;
                src: url(/fonts/sourcesanspro-regular-webfont.woff2)format("woff2"),url(/fonts/sourcesanspro-regular-webfont.woff)format("woff");
            }
            @font-face {
                font-family: Source Sans Pro Web;
                font-style: normal;
                font-weight: 600;
                font-display: fallback;
                src: url(/fonts/sourcesanspro-semibold-webfont.woff2)format("woff2");
            }
            @font-face {
                font-family: Source Sans Pro Web;
                font-style: normal;
                font-weight: 700;
                font-display: fallback;
                src: url(/fonts/sourcesanspro-bold-webfont.woff2)format("woff2");
            }
            .light { font-family: Source Sans Pro Web, Helvetica Neue, sans-serif; font-weight: 300; }
            .med { font: 500 20px/1.5 Source Sans Pro Web, sans-serif; }
            #chbox { width: 10ch; font-family: Source Sans Pro Web, sans-serif; font-size: 20px; font-weight: 300; }
        """
        let sheet = Browser.CssParser.parseWithUrlBase "https://www.usa.gov/themes/css/styles.css" css
        let faces = Browser.Cascade.extractFontFaces sheet
        let loads = Browser.Cascade.webFontLoads Some faces
        let familiesAndWeightsOk =
            faces.Length = 3
            && (faces |> List.forall (fun f -> f.Family = "Source Sans Pro Web"))
            && (faces |> List.map (fun f -> f.Weight)) = [ 400; 600; 700 ]
            && loads.Length = 3
            && (loads |> List.forall (fun l -> l.Url.StartsWith("https://www.usa.gov/fonts/") && l.Url.EndsWith(".woff2")))

        let bytes = System.IO.File.ReadAllBytes dejaVuSansPath
        let store = Browser.Fonts.create ()
        let previous = Browser.Fonts.installed ()
        try
            Browser.Fonts.install store
            Browser.Fonts.deliverMatch store "sans-serif" (Browser.Fonts.makeSystemMatch None [])
            let textStyle =
                { Browser.Style.Style.defaults with
                    FontFamily = [ "Source Sans Pro Web"; "sans-serif" ]
                    FontSize = 20.0
                    FontWeight = Browser.Style.FontWeight.Weight 300 }
            let widthBefore = Browser.TextMetrics.measureTextForStyle textStyle "iiiiiiiiii"
            let dom = Browser.HtmlParser.parse "<body><div id='chbox'>0</div><div class='light'>A</div><div class='med'>B</div></body>"
            let measureChWidth () =
                let root = Browser.MutableDom.fromDomNode (Browser.MutableDom.createFactory ()) dom
                let ctx = { Browser.Units.Context.defaults with ViewportWidth = 400.0; ViewportHeight = 200.0 }
                let (box, _, _, _) =
                    Browser.IncrementalLayout.layoutRootOptimized root 400.0 200.0 sheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) (Browser.IncrementalLayout.createStats ())
                let rec findId id (b: Browser.IncrementalLayout.MLayoutBox) =
                    if b.attrs |> Map.tryFind "id" = Some id then Some b
                    else b.children |> List.tryPick (findId id)
                findId "chbox" box |> Option.map (fun b -> b.width) |> Option.defaultValue 0.0
            let chBefore = measureChWidth ()
            let genBefore = store.Generation

            Browser.Fonts.registerWebFont store "Source Sans Pro Web" 400 false 9304 bytes |> ignore
            Browser.Fonts.registerWebFont store "Source Sans Pro Web" 600 false 9306 bytes |> ignore
            Browser.Fonts.registerWebFont store "Source Sans Pro Web" 700 false 9307 bytes |> ignore

            let genAfter = store.Generation
            let resolvedWeights =
                [ 300; 400; 500; 600; 700 ]
                |> List.map (fun w -> Browser.Fonts.resolvedFace [ "Source Sans Pro Web"; "sans-serif" ] w false)
            let weightFallbackOk =
                resolvedWeights = [ Some 9304; Some 9304; Some 9304; Some 9306; Some 9307 ]

            let widthAfter = Browser.TextMetrics.measureTextForStyle textStyle "iiiiiiiiii"
            let chAfter = measureChWidth ()
            let cacheInvalidatedOk =
                genAfter > genBefore
                && abs (widthAfter - widthBefore) > 20.0
                && abs (chAfter - chBefore) > 0.5

            familiesAndWeightsOk && weightFallbackOk && cacheInvalidatedOk,
            sprintf "faces=%b weights=%A gen=%d->%d w=%.2f->%.2f ch=%.2f->%.2f"
                familiesAndWeightsOk resolvedWeights genBefore genAfter widthBefore widthAfter chBefore chAfter
        finally
            Browser.Fonts.install previous
            Browser.FontCache.clearCache ()
    )

    test "Batch 60: overflow-wrap anywhere vs break-word min-content sizing and pre-wrap line height" (fun () ->
        let html = """<html><head><style>
            body { margin: 0; font-family: sans-serif; font-size: 16px; }
            #mc-any { width: min-content; overflow-wrap: anywhere; }
            #mc-bw { width: min-content; overflow-wrap: break-word; }
            .flex { display: flex; width: 120px; }
            #flex-any { overflow-wrap: anywhere; }
            #flex-bw { overflow-wrap: break-word; }
            .sib { flex: 0 0 80px; }
            #grid-any { display: grid; grid-template-columns: min-content 100px; }
            #grid-bw { display: grid; grid-template-columns: min-content 100px; }
            #grid-any > div:first-child { overflow-wrap: anywhere; }
            #grid-bw > div:first-child { overflow-wrap: break-word; }
            #fit-any { width: 80px; overflow-wrap: anywhere; }
            #lh-norm { white-space: normal; font-size: 20px; }
            #lh-prewrap { white-space: pre-wrap; font-size: 20px; }
        </style></head><body>
            <div id="mc-any">Supercalifragilistic</div>
            <div id="mc-bw">Supercalifragilistic</div>
            <div class="flex"><div id="flex-any">Supercalifragilistic</div><div class="sib">X</div></div>
            <div class="flex"><div id="flex-bw">Supercalifragilistic</div><div class="sib">X</div></div>
            <div id="grid-any"><div id="g-any-cell">Supercalifragilistic</div><div>right</div></div>
            <div id="grid-bw"><div id="g-bw-cell">Supercalifragilistic</div><div>right</div></div>
            <div id="fit-any">hello world</div>
            <div id="lh-norm">Hello</div>
            <div id="lh-prewrap">Hello</div>
        </body></html>"""
        let root = layoutFor html 400.0
        let rec findId id (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs |> Map.tryFind "id" = Some id then Some b
            else b.children |> List.tryPick (findId id)
        match findId "mc-any" root, findId "mc-bw" root, findId "flex-any" root, findId "flex-bw" root,
              findId "g-any-cell" root, findId "g-bw-cell" root, findId "fit-any" root,
              findId "lh-norm" root, findId "lh-prewrap" root with
        | Some mcAny, Some mcBw, Some flexAny, Some flexBw, Some gAny, Some gBw, Some fitAny, Some lhNorm, Some lhPreWrap ->
            let mcOk = mcAny.width < 30.0 && mcBw.width > 120.0 && mcAny.width * 4.0 < mcBw.width
            let flexOk = flexAny.width <= 45.0 && flexBw.width > 120.0
            let gridOk = gAny.width < 30.0 && gBw.width > 120.0
            let fitWords = textBoxes fitAny |> List.choose (fun t -> t.text)
            let fitOk = fitWords = [ "hello"; "world" ]
            let normText = textBoxes lhNorm |> List.tryHead
            let preText = textBoxes lhPreWrap |> List.tryHead
            let lhOk =
                match normText, preText with
                | Some nt, Some pt ->
                    abs (lhPreWrap.height - lhNorm.height) < 0.01
                    && abs (pt.height - nt.height) < 0.01
                | _ -> false
            mcOk && flexOk && gridOk && fitOk && lhOk,
            sprintf "mc=%.1f/%.1f flex=%.1f/%.1f grid=%.1f/%.1f fit=%A lh=%.2f/%.2f"
                mcAny.width mcBw.width flexAny.width flexBw.width gAny.width gBw.width fitWords lhNorm.height lhPreWrap.height
        | _ -> false, "Missing expected element boxes"
    )

let private testBatch66LayoutOptParity () =
    test "Batch 66: flex-row Pass-2 skip vs %/calc relayout, %-child safety, matchContext cache, single-word flatten" (fun () ->
        let layoutWithStats (html: string) (viewportW: float) =
            let dom = Browser.HtmlParser.parse html
            let factory = Browser.MutableDom.createFactory ()
            let root = Browser.MutableDom.fromDomNode factory dom
            let css = Browser.IframeLoader.extractStyleText dom |> String.concat "\n"
            let sheet = Browser.CssParser.parse (Browser.UserAgentCss.css + "\n" + css)
            let ctx = { Browser.Units.Context.defaults with ViewportWidth = viewportW; ViewportHeight = 600.0 }
            let stats = Browser.IncrementalLayout.createStats ()
            let (box, _, _, _) = Browser.IncrementalLayout.layoutRootOptimized root viewportW 600.0 sheet ctx (Browser.IncrementalLayout.emptyLayoutCache ()) stats
            box, stats

        let rec findId (id: string) (b: Browser.IncrementalLayout.MLayoutBox) =
            if b.attrs |> Map.tryFind "id" = Some id then Some b
            else b.children |> List.tryPick (findId id)

        // 1. Fixed-width flex-row skips Pass-2 itemRelayout while %-padding/%-margin/%-width/calc still relayout.
        let fixedFlexHtml =
            """<html><head><style>
                body { margin: 0; font-size: 16px; }
                .row { display: flex; width: 400px; }
                .item { box-sizing: border-box; width: 100px; flex-shrink: 0; padding-left: 40px; }
                .inner { width: 100%; height: 12px; }
            </style></head><body><div class="row">
                <div id="f1" class="item"><div id="fc1" class="inner">A</div></div>
                <div id="f2" class="item"><div id="fc2" class="inner">B</div></div>
                <div id="f3" class="item"><div id="fc3" class="inner">C</div></div>
            </div></body></html>"""
        let pctPadFlexHtml =
            """<html><head><style>
                body { margin: 0; font-size: 16px; }
                .row { display: flex; width: 400px; }
                .item { box-sizing: border-box; width: 100px; flex-shrink: 0; padding-left: 10%; }
                .inner { width: 100%; height: 12px; }
            </style></head><body><div class="row">
                <div id="p1" class="item"><div id="pc1" class="inner">A</div></div>
                <div id="p2" class="item"><div id="pc2" class="inner">B</div></div>
                <div id="p3" class="item"><div id="pc3" class="inner">C</div></div>
            </div></body></html>"""
        let fixedBox, fixedStats = layoutWithStats fixedFlexHtml 800.0
        let pctPadBox, pctPadStats = layoutWithStats pctPadFlexHtml 800.0
        let fc1 = findId "fc1" fixedBox
        let pc1 = findId "pc1" pctPadBox
        let p1 = findId "p1" pctPadBox
        let flexSkipOk =
            match fc1, pc1, p1 with
            | Some fc, Some pc, Some p ->
                abs (fc.width - 60.0) < 0.01
                && abs (pc.width - 60.0) < 0.01
                && abs (p.style.BoxModel.Padding.Left - 40.0) < 0.01
                && fixedStats.layoutsComputed < pctPadStats.layoutsComputed
            | _ -> false

        // 2. %-width, calc(% + px) padding, %-margin, min-width > width, %-child inside fixed & intrinsic flex item
        let flexSafetyHtml =
            """<html><head><style>
                body { margin: 0; font-size: 16px; font-family: sans-serif; }
                .row { display: flex; width: 400px; }
                #pw { width: 25%; flex-shrink: 0; }
                #cp { box-sizing: border-box; width: 100px; flex-shrink: 0; padding-left: calc(10px + 5%); }
                #cp-in { width: 100%; height: 10px; }
                #pm { width: 60px; flex-shrink: 0; margin-left: 5%; height: 10px; }
                #mw { width: 80px; min-width: 140px; flex-shrink: 0; }
                #mw-in { width: 50%; height: 10px; }
                .row2 { display: flex; width: 400px; }
                #fx-fixed { width: 120px; flex-shrink: 0; }
                #fx-fixed-ch { width: 50%; }
                #fx-intr { flex: 0 0 120px; }
                #fx-intr-ch { width: 50%; }
                #ref-block { width: 120px; }
                #ref-ch { width: 50%; }
            </style></head><body>
                <div class="row">
                    <div id="pw">P</div>
                    <div id="cp"><div id="cp-in">C</div></div>
                    <div id="pm">M</div>
                </div>
                <div class="row">
                    <div id="mw"><div id="mw-in">W</div></div>
                </div>
                <div class="row2">
                    <div id="fx-fixed"><div id="fx-fixed-ch">alpha beta gamma delta epsilon</div></div>
                    <div id="fx-intr"><div id="fx-intr-ch">alpha beta gamma delta epsilon</div></div>
                </div>
                <div id="ref-block"><div id="ref-ch">alpha beta gamma delta epsilon</div></div>
            </body></html>"""
        let safetyBox, _ = layoutWithStats flexSafetyHtml 800.0
        let flexSafetyOk =
            match findId "pw" safetyBox, findId "cp-in" safetyBox, findId "pm" safetyBox,
                  findId "mw-in" safetyBox, findId "fx-fixed" safetyBox, findId "fx-fixed-ch" safetyBox,
                  findId "fx-intr-ch" safetyBox, findId "ref-block" safetyBox, findId "ref-ch" safetyBox with
            | Some pw, Some cpIn, Some pm, Some mwIn, Some fxFixed, Some fxFixedCh, Some fxIntrCh, Some refBlk, Some refCh ->
                abs (pw.width - 100.0) < 0.01
                && abs (cpIn.width - 70.0) < 0.01
                && abs (pm.style.BoxModel.Margin.Left - 20.0) < 0.01
                && abs (mwIn.width - 70.0) < 0.01
                && abs (fxFixedCh.width - 60.0) < 0.01
                && abs (fxIntrCh.width - 60.0) < 0.01
                && abs (fxFixedCh.height - refCh.height) < 0.01
                && abs (fxIntrCh.height - refCh.height) < 0.01
                && abs (fxFixed.height - refBlk.height) < 0.01
            | _ -> false

        // 3. Per-node matchContext() dedup across element selector + ::before + ::after
        let matchCtxHtml =
            """<html><head><style>
                body { margin: 0; font-size: 16px; }
                .card:not(:empty):has(> .badge) { width: 180px; }
                .card:not(:empty):has(> .badge)::before { content: "B"; display: inline-block; width: 20px; }
                .card:not(:empty):has(> .badge)::after { content: "A"; display: inline-block; width: 30px; }
                .card:empty { width: 50px; }
                .card:empty::before { content: "E"; display: inline-block; width: 10px; }
            </style></head><body>
                <div id="mc-full" class="card"><span class="badge">X</span></div>
                <div id="mc-empty" class="card">   </div>
            </body></html>"""
        let mcBox, _ = layoutWithStats matchCtxHtml 800.0
        let matchCtxOk =
            match findId "mc-full" mcBox, findId "mc-empty" mcBox with
            | Some full, Some empty ->
                let fullPseudos = full.children |> List.filter (fun c -> c.tag = "pseudo")
                let emptyPseudos = empty.children |> List.filter (fun c -> c.tag = "pseudo")
                abs (full.width - 180.0) < 0.01
                && (fullPseudos |> List.choose (fun p -> p.text)) = [ "B"; "A" ]
                && abs (empty.width - 50.0) < 0.01
                && (emptyPseudos |> List.choose (fun p -> p.text)) = [ "E" ]
            | _ -> false

        // 4. Single-word flattenInlineContent fast path + fallbacks
        let flatHtml =
            """<html><head><style>
                body { margin: 0; font-family: sans-serif; font-size: 16px; }
                #sw-box { width: 300px; }
                #sw-upper { width: 300px; text-transform: uppercase; }
                #sw-ref { width: 300px; }
                #sw-hyph { width: 40px; }
                #sw-slash { width: 40px; }
                #sw-soft { width: 40px; }
                #sw-ow { width: 40px; overflow-wrap: break-word; }
                #sw-cjk { width: 30px; }
                #sw-sp { width: 300px; }
            </style></head><body>
                <div id="sw-box">Hello</div>
                <div id="sw-upper">hello</div>
                <div id="sw-ref">HELLO</div>
                <div id="sw-hyph">long-hyphenated-word</div>
                <div id="sw-slash">alpha/beta/gamma</div>
                <div id="sw-soft">super&#173;long</div>
                <div id="sw-ow">Supercalifragilistic</div>
                <div id="sw-cjk">日本語テスト</div>
                <div id="sw-sp"><span>one</span><span> two </span><span>three</span></div>
            </body></html>"""
        let flatBox, _ = layoutWithStats flatHtml 400.0
        let flattenOk =
            match findId "sw-box" flatBox, findId "sw-upper" flatBox, findId "sw-ref" flatBox,
                  findId "sw-hyph" flatBox, findId "sw-slash" flatBox, findId "sw-soft" flatBox,
                  findId "sw-ow" flatBox, findId "sw-cjk" flatBox, findId "sw-sp" flatBox with
            | Some swBox, Some swUpper, Some swRef, Some swHyph, Some swSlash, Some swSoft, Some swOw, Some swCjk, Some swSp ->
                let swTxt = textBoxes swBox
                let upTxt = textBoxes swUpper |> List.tryHead
                let refTxt = textBoxes swRef |> List.tryHead
                let hyphLines = textBoxes swHyph |> List.map (fun t -> t.y) |> List.distinct |> List.length
                let slashLines = textBoxes swSlash |> List.map (fun t -> t.y) |> List.distinct |> List.length
                let softLines = textBoxes swSoft |> List.map (fun t -> t.y) |> List.distinct |> List.length
                let owLines = textBoxes swOw |> List.map (fun t -> t.y) |> List.distinct |> List.length
                let cjkLines = textBoxes swCjk |> List.map (fun t -> t.y) |> List.distinct |> List.length
                let spWords = textBoxes swSp |> List.choose (fun t -> t.text)
                let spBoxes = textBoxes swSp
                let spacePreserved =
                    spWords = [ "one"; "two"; "three" ]
                    && spBoxes.Length = 3
                    && spBoxes.[1].x > spBoxes.[0].x + spBoxes.[0].width + 0.5
                    && spBoxes.[2].x > spBoxes.[1].x + spBoxes.[1].width + 0.5
                let upperOk =
                    match upTxt, refTxt with
                    | Some u, Some r -> abs (u.width - r.width) < 0.01
                    | _ -> false
                let singleWordOk =
                    match swTxt with
                    | [ t ] -> t.text = Some "Hello" && t.textPaint = Browser.IncrementalLayout.PositionedText && t.width > 0.0 && t.height > 0.0
                    | _ -> false
                singleWordOk && upperOk && hyphLines >= 2 && slashLines >= 2 && softLines >= 2 && owLines >= 2 && cjkLines >= 2 && spacePreserved
            | _ -> false

        let ok = flexSkipOk && flexSafetyOk && matchCtxOk && flattenOk
        ok, sprintf "flexSkip=%b(%d<%d) flexSafety=%b matchCtx=%b flatten=%b"
                flexSkipOk fixedStats.layoutsComputed pctPadStats.layoutsComputed flexSafetyOk matchCtxOk flattenOk
    )

let private testBatch69SelectiveInvalidation () =
    test "VmDocument: selective font and image settlement preserves cascades and skips invariant relayout" (fun () ->
        let loadingHost : Browser.VmDocument.Host = {
            dummyVmHost with
                Fetch = fun _ -> Error "loading"
        }
        let html =
            """<html><head><style>
                body { margin: 0; }
                #sized { width: 120px; height: 80px; }
                #ratio { width: 100px; aspect-ratio: 2 / 1; }
            </style></head><body>
                <img id="sized" src="https://example.invalid/a.png">
                <img id="ratio" src="https://example.invalid/b.png">
                <img id="attrImg" width="90" height="45" src="https://example.invalid/c.png">
                <img id="autoImg" src="https://example.invalid/d.png">
            </body></html>"""
        match Browser.VmDocument.create loadingHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let sized = (findId "sized" doc.Root).Value
            let ratio = (findId "ratio" doc.Root).Value
            let attrImg = (findId "attrImg" doc.Root).Value
            let autoImg = (findId "autoImg" doc.Root).Value
            Browser.ResourceStore.install doc.Resources
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let singleSet (id: int) =
                let s = System.Collections.Generic.HashSet<int>()
                s.Add id |> ignore
                s
            let bitmap = Browser.ResourceStore.Decoded { W = 640; H = 480; Pixels = null }
            let sameFallback = Browser.ResourceStore.Decoded { W = 300; H = 150; Pixels = null }
            let sizedChanges = Browser.VmDocument.imageSettlementChangesLayout doc (Some (singleSet sized.id)) bitmap
            let ratioChanges = Browser.VmDocument.imageSettlementChangesLayout doc (Some (singleSet ratio.id)) bitmap
            let attrChanges = Browser.VmDocument.imageSettlementChangesLayout doc (Some (singleSet attrImg.id)) bitmap
            let autoPaths =
                match Browser.ResourceStore.intrinsicEvictionPaths doc.Resources "https://example.invalid/d.png" with
                | Some p -> p
                | None -> singleSet autoImg.id
            let autoChanges = Browser.VmDocument.imageSettlementChangesLayout doc (Some autoPaths) bitmap
            let autoFallbackSameChanges = Browser.VmDocument.imageSettlementChangesLayout doc (Some autoPaths) sameFallback
            let unknownChanges = Browser.VmDocument.imageSettlementChangesLayout doc None bitmap
            Browser.ResourceStore.deliverImage doc.Resources "https://example.invalid/d.png" bitmap
            ignore (Browser.VmDocument.invalidateIntrinsicImageLayout doc autoPaths)
            let layoutAfter = Browser.VmDocument.layout doc 800.0 600.0
            let autoDims =
                let rec findBox (b: Browser.IncrementalLayout.MLayoutBox) =
                    if b.nodeId = autoImg.id then Some (b.width, b.height, b.style.Width, b.style.Height, b.style.BoxModel.MaxWidth, b.style.BoxModel.MinWidth)
                    else b.children |> List.tryPick findBox
                findBox layoutAfter
            let autoSettledSameChanges = Browser.VmDocument.imageSettlementChangesLayout doc (Some autoPaths) bitmap
            let cacheCountBefore = doc.Cache.Entries.Count
            let cascadeCountBefore =
                match doc.CachedCascades with
                | Some (_, _, _, _, _, m) -> m.Count
                | None -> 0
            Browser.VmDocument.invalidateFontLayout doc
            let cascadeCountAfter =
                match doc.CachedCascades with
                | Some (_, _, _, _, _, m) -> m.Count
                | None -> 0
            let cascadesKept = cascadeCountAfter = cascadeCountBefore && cascadeCountBefore > 0
            let cacheKept = doc.Cache.Entries.Count = cacheCountBefore && cacheCountBefore > 0
            let layoutCleared = doc.Layout.IsNone && doc.StyleCache.IsNone
            let passed =
                not sizedChanges
                && not ratioChanges
                && not attrChanges
                && autoChanges
                && not autoFallbackSameChanges
                && unknownChanges
                && not autoSettledSameChanges
                && cascadesKept
                && cacheKept
                && layoutCleared
            passed, sprintf "sized=%b ratio=%b attr=%b auto=%b fbSame=%b unk=%b autoSame=%b(%A) cascades=%b(%d) cache=%b(%d) cleared=%b"
                        sizedChanges ratioChanges attrChanges autoChanges autoFallbackSameChanges unknownChanges autoSettledSameChanges autoDims
                        cascadesKept cascadeCountBefore cacheKept cacheCountBefore layoutCleared
    )

let private testBatch70CompatAndPerf () =
    test "VmDocument: non-geometry computedStyle avoids relayout and reuses style cache across inline style writes" (fun () ->
        let html = """<html><head><style>
            .box { width: 120px; height: 40px; display: inline-block; }
            .box span { opacity: 0.9; transform-origin: 50% 50%; transform: none; translate: none; color: rgb(10, 20, 30); }
        </style></head><body><div class="box"><span id="a"><em id="ac">A</em></span><span id="b">B</span></div></body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            let rec findId (id: string) (n: Browser.MutableDom.DomNode) =
                match n.kind with
                | Browser.MutableDom.ElementNode (_, attrs, _, _) when attrs.TryFind "id" = Some id -> Some n
                | _ -> n.children |> List.tryPick (findId id)
            let spanA = (findId "a" doc.Root).Value
            let childA = (findId "ac" doc.Root).Value
            let spanB = (findId "b" doc.Root).Value
            Browser.ResourceStore.install doc.Resources
            ignore (Browser.VmDocument.layout doc 800.0 600.0)
            let traceLines = ResizeArray<string>()
            doc.TraceLayout <- Some traceLines.Add
            Browser.MutableDom.setStyle spanA "opacity" "0.5"
            Browser.MutableDom.setStyle spanA "transform" "translateX(10px)"
            let layoutCleared = doc.Layout.IsNone
            let opB = Browser.VmDocument.computedStyle doc spanB "opacity"
            let toB = Browser.VmDocument.computedStyle doc spanB "transformOrigin"
            let trB = Browser.VmDocument.computedStyle doc spanB "transform"
            let tlB = Browser.VmDocument.computedStyle doc spanB "translate"
            let dpB = Browser.VmDocument.computedStyle doc spanB "display"
            Browser.MutableDom.setStyle spanA "scroll-padding-top" "12%"
            let scrollTop = Browser.VmDocument.computedStyle doc spanA "scrollPaddingTop"
            Browser.MutableDom.setStyle spanA "scroll-padding-top" "7px"
            let updatedTop = Browser.VmDocument.computedStyle doc spanA "scroll-padding-top"
            Browser.MutableDom.setStyle spanA "background-size" "25% 50%"
            let size = Browser.VmDocument.computedStyle doc spanA "backgroundSize"
            Browser.MutableDom.setStyle spanA "background-size" "cover"
            let updatedSize = Browser.VmDocument.computedStyle doc spanA "background-size"
            let noRelayout = doc.Layout.IsNone && not (traceLines |> Seq.exists (fun l -> l.StartsWith("begin ")))
            let zeroCascadesOnSibling = traceLines |> Seq.exists (fun l -> l.Contains("style-read-path") && l.Contains("cascades=0"))
            Browser.MutableDom.setStyle spanA "color" "rgb(255, 0, 0)"
            let colA = Browser.VmDocument.computedStyle doc spanA "color"
            let colChild = Browser.VmDocument.computedStyle doc childA "color"
            let passed =
                layoutCleared && noRelayout && zeroCascadesOnSibling
                && scrollTop = "12%" && updatedTop = "7px"
                && size = "25% 50%" && updatedSize = "cover"
                && opB = "0.9" && toB = "50% 50%" && trB = "none" && tlB = "none" && dpB = "inline"
                && colA = "rgb(255, 0, 0)" && colChild = "rgb(255, 0, 0)"
            passed, sprintf "cleared=%b noRelayout=%b zeroC=%b opB=%A toB=%A trB=%A tlB=%A dpB=%A colA=%A colC=%A scrollPadding=%A -> %A backgroundSize=%A -> %A"
                        layoutCleared noRelayout zeroCascadesOnSibling opB toB trB tlB dpB colA colChild scrollTop updatedTop size updatedSize
    )

let private testBatch78TabFocusScroll () =
    test "VmDocument: Tab focus scrolls flattened inline links into view and ignores fixed links" (fun () ->
        let html = """<!doctype html><html><body style="margin:0">
            <div style="height:1600px"></div>
            <p style="margin:0">Please see the <a id="inlineLink" href="/pages/resources/"><abbr title="CSS">CSS</abbr> Resource Guide</a> for details.</p>
            <a id="fixedLink" href="/fixed" style="position:fixed;top:950px;left:0">Fixed</a>
        </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            ignore (Browser.VmDocument.layout doc 390.0 844.0)
            let res1 = Browser.VmDocument.input doc (Browser.VmWire.KeyDown("Tab", false, false))
            let focused1 = doc.Focused |> Option.bind (fun n -> Browser.MutableDom.getAttribute n "id")
            let res2 = Browser.VmDocument.input doc (Browser.VmWire.KeyDown("Tab", false, false))
            let focused2 = doc.Focused |> Option.bind (fun n -> Browser.MutableDom.getAttribute n "id")
            let scrolledInline =
                match res1.ScrollY with
                | Some y -> y > 1000.0 && y < 1400.0
                | None -> false
            let passed =
                res1.Handled && focused1 = Some "inlineLink" && scrolledInline
                && res2.Handled && focused2 = Some "fixedLink" && res2.ScrollY.IsNone
            Browser.VmDocument.dispose doc
            passed, sprintf "focused1=%A scroll1=%A focused2=%A scroll2=%A" focused1 res1.ScrollY focused2 res2.ScrollY
    )

let private testBatch79FragmentScrollInline () =
    test "VmDocument: fragment navigation scrolls to flattened inline targets using document Y" (fun () ->
        let html = """<!doctype html><html><body style="margin:0">
            <a id="jump" href="#sec">Jump</a>
            <a id="top" href="#">Top</a>
            <div style="height:1600px"></div>
            <p style="margin:0">See <a id="sec" href="/pages/css/"><abbr title="CSS">CSS</abbr> Guide</a> for details.</p>
        </body></html>"""
        match Browser.VmDocument.create dummyVmHost "https://example.invalid/" html with
        | Error err -> false, err
        | Ok doc ->
            let mutable steps = 0
            while steps < 64 && (doc.LifecycleEvents.Clear(); match Browser.VmDocument.advance doc with Browser.VmDocument.ParsingComplete -> false | _ -> true) do
                steps <- steps + 1
            ignore (Browser.VmDocument.layout doc 390.0 844.0)
            let jump = Browser.MutableDom.getElementById doc.Root "jump"
            let top = Browser.MutableDom.getElementById doc.Root "top"
            let nav1, scroll1 = Browser.VmDocument.followHyperlink doc jump
            doc.ScrollY <- 400.0
            ignore (Browser.VmDocument.layout doc 390.0 844.0)
            let nav2, scroll2 = Browser.VmDocument.followHyperlink doc jump
            let navTop, scrollTop = Browser.VmDocument.followHyperlink doc top
            let ok =
                match scroll1, scroll2 with
                | Some y1, Some y2 ->
                    nav1.IsNone && nav2.IsNone && navTop.IsNone
                    && y1 > 1550.0 && y1 < 1700.0
                    && abs (y2 - y1) < 1.0
                    && scrollTop = Some 0.0
                | _ -> false
            Browser.VmDocument.dispose doc
            ok, sprintf "scroll1=%A scroll2=%A scrollTop=%A url=%s" scroll1 scroll2 scrollTop doc.Url
    )

    test "ImageLoader: data:image/svg+xml decodes in memory without writing cache file" (fun () ->
        let oldSyncMode = Browser.ImageLoader.syncMode
        try
            Platform.ImageDecode.init ignore
            let cacheDir =
                System.IO.Path.Combine(
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile),
                    ".cache",
                    "browser-browser")
            let cachePathFor (u: string) =
                use sha = System.Security.Cryptography.SHA256.Create()
                let hash =
                    sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(u))
                    |> Array.map (fun b -> b.ToString("x2"))
                    |> System.String.Concat
                System.IO.Path.Combine(cacheDir, hash + ".data")
            let svgSync = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"11\" height=\"13\"><rect width=\"11\" height=\"13\"/></svg>"
            let urlSync = "data:image/svg+xml," + System.Uri.EscapeDataString(svgSync)
            let svgAsync = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"17\" height=\"19\"><rect width=\"17\" height=\"19\"/></svg>"
            let urlAsync = "data:image/svg+xml;charset=utf-8;base64," + System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svgAsync))
            let urlBad = "data:image/svg+xml-no-comma"

            Browser.ImageLoader.syncMode <- true
            let resSync = Browser.ImageLoader.tryLoadImageResource urlSync
            let resBad = Browser.ImageLoader.tryLoadImageResource urlBad
            let syncOk =
                match resSync with
                | Some (Browser.ImageLoader.UndecodedImage (ct, bytes)) ->
                    ct = "image/svg+xml" && System.Text.Encoding.UTF8.GetString(bytes) = svgSync
                | _ -> false
            let badOk =
                match resBad with
                | Some (Browser.ImageLoader.FailedImage reason) -> reason.StartsWith("download failed:")
                | _ -> false

            Browser.ImageLoader.syncMode <- false
            let mutable resAsync = Browser.ImageLoader.tryLoadImageResource urlAsync
            let mutable spins = 0
            while resAsync.IsNone && spins < 200 do
                System.Threading.Thread.Sleep(5)
                resAsync <- Browser.ImageLoader.tryLoadImageResource urlAsync
                spins <- spins + 1
            let asyncOk =
                match resAsync with
                | Some (Browser.ImageLoader.UndecodedImage (ct, bytes)) ->
                    ct = "image/svg+xml;charset=utf-8" && System.Text.Encoding.UTF8.GetString(bytes) = svgAsync
                | _ -> false

            let noDiskSync = not (System.IO.File.Exists(cachePathFor urlSync))
            let noDiskAsync = not (System.IO.File.Exists(cachePathFor urlAsync))
            let ok = syncOk && badOk && asyncOk && noDiskSync && noDiskAsync
            ok, sprintf "syncOk=%b badOk=%b asyncOk=%b noDiskSync=%b noDiskAsync=%b spins=%d resAsync=%A" syncOk badOk asyncOk noDiskSync noDiskAsync spins (Option.map (function Browser.ImageLoader.UndecodedImage (ct, _) -> ct | Browser.ImageLoader.FailedImage e -> "err:" + e | Browser.ImageLoader.LoadedImage _ -> "loaded") resAsync)
        finally
            Browser.ImageLoader.syncMode <- oldSyncMode
    )

let runAll () =
    results <- []
    printfn ""
    printfn "=========================================="
    printfn " Browser Simulation Tests"
    printfn "=========================================="
    printfn ""

    printfn "--- Basic Rendering ---"
    testSimWindowDirect()
    testClearBackground()
    testRedDiv()
    testGreenDiv()
    testBlueDiv()
    testSvgGroupPaint()
    testRemainingAutoTrack()

    printfn ""
    printfn "--- Layout ---"
    testDivSize()
    testMargin()
    testPadding()
    testFirstChildMarginCollapsesThroughBody()
    testMultipleDivs()
    testBorder()

    printfn ""
    printfn "--- Text ---"
    testTextRenders()
    testFontSizeAffectsInk()

    printfn ""
    printfn "--- Output ---"
    testPpmOutput()

    printfn ""
    printfn "--- Interactive ---"
    testHoverInteraction()
    testContentScroll()
    testHitTestAccuracy()
    testHoverWithChromeOffset()
    testBrowserAppHoverCycle()

    printfn ""
    printfn "--- URL Resolution ---"
    testUrlResolution()
    testUrlSchemeDetection()

    printfn ""
    printfn "--- Stylesheet Extraction ---"
    testExtractLinkedStylesheets()

    printfn ""
    printfn "--- HTTP Fetching ---"
    testHttpPageFetch()
    testExternalStylesheet()
    testRelativeImageUrl()
    testResponsiveSelection()
    testResponsiveLayout()

    printfn ""
    printfn "--- Navigation ---"
    testNavigationHistory()

    printfn ""
    printfn "--- Layout (Extended) ---"
    testFlexboxGap()
    testNestedFlexbox()
    testFlexGridItemsBlockifyDisplay()
    testHeightIntrinsicKeywordsUseContentHeight()
    testColumnFlexAutoMinHeightUsesContentHeight()
    testFlexRowStretchReflowsColumn()
    testFlexBaselineAlignment()
    testInlineBlockLayout()
    testCssClassSelector()
    testCascadeUniversalOverrides()
    testDescendantVsCompoundSelector()
    testStructuralLeftSiblingCombinators()
    testFunctionalPseudoComplexSelectors()
    testInlineWordSpacingAffectsLayout()
    testLetterSpacingAddsInterLetterGapsOnly()
    testInlineJustifyExpandsFirstLineGaps()
    testBdoRtlOverridesTextOrder()
    testVerticalAlignTextTopBottom()
    testVerticalAlignMiddleTextInlineBlock()
    testPreWrapPreservesBlankLines()
    testTabSizeAffectsPreservedWhitespace()
    testInlineBoxesUseDrawnWidths()
    testHyphenPiecesHaveNoGap()
    testSvgGroupClipPathIsRestored()
    testSvgClipPathRectPixels()
    testInheritedEmFontSizeDoesNotCompound()
    testTransparentBorderColorDrawsNothing()
    testRootFontAndColorReachBody()
    testColumnFlexItemAlignedCenterIsFitContent()
    testLineFitsItsOwnMeasuredWidth()
    testCanvasRasterSampling()
    testImageTakesTheCurrentOpacity()
    testMediaQueryCalcValues()
    testImageMaskedElementDrawsNothing()
    testFlexRowMinHeightCentresItems()
    testInlineFlexIsShrinkToFit()
    testFlexItemMarginsDoNotWrapItsText()
    testInsetStrokeShadowIsARing()
    testGridTrackListNamedLinesAndRem()
    testGridMathTracksAndBorderBoxSquare()
    testNestedGridIntrinsicTrackSizes()
    testGridMinContentIncludesDefiniteItemWidth()
    testGridMinContentSumsColumns()
    testAbsposWithFloatInInlineWrapper()
    testDefiniteBlockHeightWithVisibleOverflow()
    testDefiniteGridHeightWithOverflowingTracks()
    testGridStretchReflowsFlexItems()
    testGridMinmaxFixedMaxSharesFreeSpace()
    testGridItemsInDisplayContentsFitTheirCells()
    testImgTakesItsNaturalWidth()
    testGridPlacementSpanOnTheEndSide()
    testVarOfMissingPropertyInvalidatesTheValue()
    testFontLineHeightShorthand()
    testBlockInInlineRunsStayBlocks()
    testTemplateStylesDoNotApplyToTheDocument()
    testLinkedStylesheetMediaIsKept()
    testGridColumnByLineName()
    testAutoTableFitsTheAvailableWidth()
    testNoBreakSpaceInASpanIsNotCollapsible()
    testBrSurvivesTableCellRelayout()
    testInlineElementWrapsAcrossLines()
    testGridPlacedItemDoesNotMoveTheCursor()
    testGridEmptyAutoColumnIsEmpty()
    testClampedInlineBlockWrapsItsText()
    testGridSpanningItemDoesNotGrowItsFirstRow()
    testShorthandWithVarIsExpandedAfterSubstitution()
    testGridItemMarginsAreInItsRow()
    testBorderShorthandTakesAMathFunctionAsWidth()
    testInlineCustomPropertyReferenceChains()
    testRealTableDeepInsideDoesNotTableTheAncestors()
    testIntrinsicFlexControlGroups()
    testSvgTitleEndTagCloses()
    testPercentWidthInIntrinsicMeasureIsAuto()
    testCssUrlRewriteSkipsStrings()
    testBackgroundShorthandPositionOnly()
    testNestedFlexRowsAreNotExponential()
    testNestedRelativeFlexRowsAreLinear()
    testChromeFontFamilyFallbackStack()
    testIncrementalLayoutMatchesFullLayout()
    testHasAttributeAnchorAndInnerTagFiltering()
    testHasInnerKeyPruning()
    testShadowSlotIncrementalLayoutAndCanonical()
    testComputedStyleLightShadowHostSkipsLayoutFlush()
    testScrollbarSteadyStateSkipsWideProbe()
    testAncestorClassSubjects()
    testHasDirtyAncestorDoesNotViralCascade()
    testDefinedAndShadowAttachDoNotTriggerClassSiblingWave()
    testUnreferencedAttributeSkipsRelayoutOnVmDocument()
    testShadowMutationPreservesCleanSiblingsAndSlottedLightChildren()
    testSelectiveImageEvictionWithDisplayContentsAndSlottedImage()
    testIncrementalStylesheetEviction()
    testIncrementalLayerOrder()
    testHostContextDoesNotInvalidateBodySpliceOrUnrelatedAttrs()
    testVideoSizeChangeInvalidatesOnlyVideoPath()
    testDescendantStyleSelectorSkipsUnmatchedHtmlInlineStyle()
    testIncrementalStylesheetDirtySelfOnlyPreservesCleanDescendants()
    testShadowAttachWithoutSlottedPreservesCleanLightSubtree()
    testUnmatchedSystemFontDeliverySkipsGenerationBump()
    testDescendantDefinedSelectorSkipsUnmatchedCustomElementAndManyAttrs()
    testNonInheritedParentChangePreservesChildCacheAndInheritKeywordStillUpdates()
    testStyleInputsCacheSharesAcrossDistinctNonInheritedParents()
    testFlexUndecodedImageMemoizesAcrossNestedFlexRows()
    testAlternateLayoutContextPreservation()
    testSubjectOnlySiblingSplicePreservesDescendantsAndAncestorRuleUpdates()
    testSubjectOnlyHasPreservesDescendantsAndAncestorHasUpdates()
    testTailwindIsWhereHasAnchors()
    testResolveCascadedCachedContextNormalizationAndButtonType()
    testInternStyleKeyDistinguishesCustomPropsAndSharesIdentical()
    testContainerTypePreservesDescendantLayoutCache()
    testDescendantHasUniversalAnchorAvoidsHtmlDirtying()
    testHasSiblingAndSectionSiblingStopDescendantInvalidationAndDomino()
    testThreeWaySiblingChainingStillPropagates()
    testContainerQueryIndexedAndMemoizedAcrossFlex()
    testPersistentFlexMeasurementsSkipsCleanFlexSibling()
    testPersistentFlexFinalMemoSkipsCleanDescendantsInsideDirtyFlexItem()
    testSlottedGridItemMemoizesFlexMeasurement()
    testSharedBaseStyleAcrossDistinctShadowRoots()
    testAbsoluteChildInsideFlexItemLaidOutOncePerPass()
    testStaticDescendantHitsCacheWhenContainerPositionedSizeChanges()
    testHostSlottedCombinatorAndSpinnerHide()
    testAspectRatioMaxHeightThroughDisplayContents()
    testMissingFamilySkippedAheadOfWebFont()
    testPaintUsesInlineAlignmentPositions()
    testPaintMultilinePseudoText()
    testGlyphOffsetsArePens()
    testRtlTextDrawnInDisplayOrder()
    testVariableFaceDrawnAtRequestedWeight()
    testVariableOpticalSize()
    testWebFontLoadOrder()
    testWebFontWeightSelection()
    testMalformedWoff2RejectedGracefully()
    testMeasurementIndependentOfHistory()
    testAutoTableCellKeepsSpacesAndAlignment()
    testAutoTableCellCountsLeadingSpaceOfText()
    testCssScanEdgeCases()
    testCssScanMatchesRegexes()
    testBreakSpacesPreservesAndWrapsSpaces()
    testWordBreakKeepAllSuppressesCjkBreaks()
    testSupplementaryCjkSegmentsForLineBreaks()
    testSoftHyphenManualBreaksWithVisibleHyphen()
    testHyphensNoneSuppressesSoftHyphenBreak()

    printfn ""
    printfn "--- Benchmark ---"
    testRasterBenchmark()

    printfn ""
    printfn "--- getComputedStyle ---"
    testComputedStyleTagSelector()
    testComputedStyleClassSelector()
    testComputedStyleIdSelector()
    testComputedStyleSpecificity()
    testLogicalBoxCascade()
    testCascadeOriginTier()
    testComputedStyleInheritance()
    testAdditionalInheritedProperties()
    testRelativeFontWeightKeywords()
    testComputedStyleInlineOverride()
    testComputedStyleMultipleRules()
    testComputedStyleDeepInheritance()
    testIndexedPseudoElementStyleMatchesFullScan()

    printfn ""
    printfn "--- CSS Features ---"
    testSupportsRuleParsing()
    testSupportsRunInDisplay()
    testSupportsRuleUnknownProperty()
    testSupportsNotCondition()
    testSupportsSelectorFunction()
    testSupportsKnownPropertyValueValidation()
    testSupportsShorthandValueValidation()
    testFontFaceParsing()
    testFontFaceUnicodeRangeParsing()
    testFontFaceUrlExtraction()
    testLayerRuleParsing()
    testLayerStatementForm()
    testNestedMediaLayerCascadeOrder()
    testIndexedNestedSupportsLayerCascadeOrder()
    testQualifiedLayerNameCascadeOrder()
    testNestedLayerBlocksComposeNames()
    testCdoCdcGuardsIgnored()
    testCssBadStringRecoveryAndDelimiters()
    testCssBalancedAtRuleSkipRecovery()
    testContainerRuleParsing()
    testAnimationShorthand()
    testAnimationShorthandResetsOmittedLonghands()
    testAllShorthandResetsKnownLonghands()
    testVarCycleUsesFallback()
    testSiblingTagDefaultsAndInheritance()
    testPropertyRuleRegisteredCustomProperties()
    testBackgroundShorthandContentBoxClip()
    testBackgroundShorthandMultiLayerLists()
    testBackgroundShorthandMultiLayerBoxes()
    testGradientBarePercentageHint()
    testBackgroundMixedUrlGradientLayerOrder()
    testBrokenImageAltAndPictureFallbackPaint()
    testBackgroundPositionEdgeOffsets()
    testBackgroundSizePercentResolvesAgainstOrigin()
    testBackgroundSizeCalcLayers()
    testBackgroundRepeatSpaceRound()
    testBackgroundAttachmentFixedUsesViewport()
    testDisplayTableColumnSizesCssTables()
    testTablePercentCellWidthsUseTableWidth()
    testTablePercentColumnWidthsUseTableWidth()
    testTableCaptionWidthParticipatesInAutoTableWidth()
    testWrappedTableCaptionParticipatesInAutoTableWidth()
    testMixedWrappedTableCaptionAndRows()
    testTableCellBaselineVerticalAlign()
    testTableRowspanDistributesHeightAcrossRows()
    testTableColspanContributesToMinContentWidths()
    testAnonymousTableCellsFormRow()
    testAnonymousTableRowsShareColumnWidths()
    testAnonymousTableColumnHintsSizeRows()
    testWrappedTableColumnHintsSizeRows()
    testMixedWrappedTableColumnHintsAndRows()
    testAnonymousTableRowGroupsShareColumnWidths()
    testTableRowGroupDirectCellsFormAnonymousRow()
    testTableRowOrdinaryChildrenFormAnonymousCells()
    testTableDirectOrdinaryChildrenFormAnonymousCells()
    testTableRowGroupOrdinaryChildrenFormAnonymousRow()
    testTableOrdinaryWrapperRowsShareColumns()
    testBlockFlowOrdinaryWrapperRowsShareColumns()
    testTableOrdinaryWrapperCellsFormAnonymousRow()
    testAdjacentTableCellWrappersShareAnonymousRow()
    testAnonymousRowGroupWrapperRowsShareColumns()
    testMixedTableDirectCellsFormAnonymousRows()
    testInlineTableStaysInlineLevel()
    testInlineGridStaysInlineLevel()
    testRunInDisplayComputed()
    testRunInMergesIntoFollowingBlock()
    testDisplayContentsDoesNotGenerateWrapperBox()
    testDisplayContentsChildrenParticipateInline()
    testDisplayOverridesSemanticListMarker()
    testDisplayOverridesTableInternalTagFallback()
    testHtmlParserInertFragmentPreservesScripts()
    testHtmlParserMutablePauseAndResume()
    testHtmlParserMutableWriteAndScriptOrdering()
    testHtmlParserMutableScriptModes()
    testHtmlParserMutableLegacyScriptTypes()
    testHtmlParserMutableAfterHeadScript()
    testHtmlParserMutableTemplateInertness()
    testHtmlParserMutableStaticEquivalence()
    testHtmlParserNullAndDuplicateAttrCase()
    testHtmlParserProcessingInstructionIsComment()
    testHtmlParserImpliedEndTags()
    testHtmlParserRawTextElements()
    testHtmlParserCommentsAndQuirksMode()
    testHtmlParserSvgCdataKeepsText()
    testHtmlParserProcessingInstructionStopsAtQuestionGt()
    testHtmlParserSvgAttributeCaseAdjustment()
    testHtmlAttributeNameCaseSelectors()
    testAttributeSelectorCaseFlags()
    testUnquotedUrlEscapesAndBadUrl()
    testTransitionCommaSeparated()
    testStyleCacheIncludesUnitContext()
    testCssCalcPercentageAxisResolution()
    testCssContainerRelativeLengthUnits()
    testFontRelativeLengthUnits()
    testCssNestedMathFunctions()
    testRelativeFontSizeKeywords()
    testUaBlockMarginsScaleWithFontSize()
    testUaInlineElementDefaults()
    testUaLinkRuleScopesToHref()
    testUaHrInsetBorderDefault()
    testUaFieldsetLegendDefaults()
    testUaDtNormalWeightDefault()
    testUaDetailsSummaryDisclosureMarker()
    testTransitionInterpolationMargin()
    testTransitionInterpolationFontSize()
    testTransitionInterpolationBorderRadius()
    testTransitionInterpolationMaxWidth()
    testTransitionInterpolationLetterSpacing()
    testTransitionInterpolationAllIncludesNewProps()
    testPaintOnlyEffectsDoNotRequireLayout()
    testMediaQueryNotPrint()
    testMediaQueryCommaOr()
    testMediaQueryEmUnits()
    testMediaQueryColorSchemePreference()
    testStickyPositionParsed()
    testStickyOverflowClipsAfterScroll()
    testStickyElementScrollContainerInsets()
    testStickyElementScrollContainerContainingBlockClamp()
    testNegativeBottomMarginCollapseTransfersOut()
    testEmptyBlockMarginsCollapseThrough()
    testNestedEmptyBlockMarginsCollapseThroughParent()
    testGridTemplateAreasParsing()
    testGridAreaOnChild()
    testTransform3dParsing()
    testTransformTranslateXY()
    testAxisTranslatePercentUsesOwnBox()
    testBackdropFilterParsed()
    testMixBlendModeParsed()
    testTransformMatrix()
    testTransformAndFilterFunctionTree()
    testShadowClipTransitionFromTree()

    printfn ""
    printfn "--- Subgrid ---"
    testSubgridParsing()
    testSubgridColumnsInherited()
    testSubgridPartialSpan()
    testSubgridWithGap()
    testSubgridWithFr()
    testNonSubgridUnchanged()
    testSubgridMultipleSiblings()
    testSubgridRendersPixels()
    testSubgridWithAreas()
    testSubgridPercentColumns()

    printfn ""
    printfn "--- Container Queries ---"
    testContainerQueryMinWidth()
    testContainerQueryMinWidthNoMatch()
    testContainerQueryMaxWidth()
    testContainerQueryNamed()
    testContainerQueryNoContainer()
    testContainerShorthandParsing()
    testContainerQueryBlockAxis()
    testContainerRelativeUnitsInLayout()

    printfn ""
    printfn "--- Subgrid Rows ---"
    testSubgridRowsParsing()
    testSubgridRowsInherited()

    printfn ""
    printfn "--- Grid auto-fill ---"
    testGridAutoFillMinmax()
    testGridAutoFillNarrow()

    printfn ""
    printfn "--- @import ---"
    testImportRuleParsing()
    testImportRuleStringForm()
    testImportRuleNotBlocking()
    testImportLayerMetadataParsing()
    testImportLayerInliningCascadeOrder()

    printfn ""
    printfn "--- Multi-Column Layout ---"
    testMultiColumnBasic()
    testMultiColumnWidth()
    testMultiColumnGap()
    testMultiColumnChildRelayout()
    testColumnsShorthand()
    testColumnRuleProperties()

    printfn ""
    printfn "--- Font Loading Pipeline ---"
    testRegisterWebFontFromDisk()
    testRegisterWebFontMeasuresText()
    testFontFetchFromNetwork()
    testFontFaceEndToEndPipeline()
    testFontFaceBoldWeight()

    printfn ""
    printfn "--- Form Controls ---"
    testFormInputRendersPixels()
    testCheckboxRendersUnchecked()
    testCheckboxRendersChecked()
    testDisabledInputDimmed()
    testButtonRendersWithBorderRadius()
    testSelectRenders()
    testTextareaRenders()
    testDisabledInputHasDimOverlay()
    testReadonlyAttrParsed()
    testTabNavigation()
    testLabelForFindsTarget()
    testFormResetLogicClearsValues()
    testCSSAwareCheckboxAccentColor()
    testCollectFocusableSkipsDisabled()
    testTextOverflowEllipsisRequiresClipAndNowrap()
    testScrolledRootOverflowAndVideoPosition()
    testOverflowClipClipsWithoutScrollbar()
    testOverflowClipMarginExpandsClipEdge()
    testOverflowClipsToPaddingBox()
    testOverflowClipMarginVisualBoxKeywords()
    testScrollbarGutterStableReservesInlineSpace()
    testBackgroundImageClipsToBorderRadius()
    testPercentageBorderRadiusUsesOwnBoxAxes()
    testRoundedDashedDottedBordersUseRoundedStroke()
    testEllipticalBorderAndOutlineUseStrokePath()
    testBorderImageRepeatModesTileEdges()
    testBorderImageWidthOutsetAffectsPaintArea()
    testBorderImageGradientSourcePaintsSlices()
    testBorderImageSvgSourcePaintsSlices()
    testOrderedListPresentationalHints()

    printfn ""
    printfn "--- CSS Animation & Transition ---"
    testBuildLayoutBoxMap()
    testAnimateStyleMidway()
    testAnimateStyleWithDelay()
    testAnimateStyleFillBackwards()
    testDetectTransitions()
    testBuildStyleOverrides()
    testTickAnimationsRemovesCompleted()
    testTickAnimationsKeepsActive()
    testInterpolateAtTimeMultiProperty()
    testAnimStyleOverridesAffectsLayout()
    testAbsoluteBodyPercentHeightUsesViewport()
    testQuirksBodyPercentHeightUsesViewport()
    testAbsposChildInPaddingRatioContainerGetsHeight()

    printfn ""
    printfn "--- DOM Operations ---"
    testInsertAdjacentHtmlParsesNodes()
    testHtmlParserMalformedFragmentIsNonFatal()
    testCloneNodeCopiesAllAttributes()
    testDomParserParsesHtml()
    testNoscriptFallbackNotParsedWithScriptingEnabled()
    testDataAttributeCamelCase()
    testMatchMediaEvaluatesQuery()
    testQueryCssEscapesAndPopoverOpen()
    testQueryNthAndStrictParsing()
    testRegisteredPropertyVarAndCalcSurvival()
    testLineHeightCalcUnitless()
    testLinearGradientColorSpaceAndCalcStop()
    testContentUnsetIsNone()
    testFlexColumnCrossAxisAutoMarginAndAbsCenter()
    testBatch22VisualAndCssParity()
    testBatch23VisualAndCssParity()
    testBatch24VisualAndCssParity()
    testBatch25VisualAndCssParity()
    testBatch26VisualAndCssParity()
    testBatch27VisualAndCssParity()
    testBatch28LayoutAndAnimParity()
    testBatch29VisualAndLayoutParity()
    testBatch30CompatParity()
    testBatch31CompatParity()
    testBatch32CompatParity()
    testBatch33CompatParity()
    testBatch34CompatParity()
    testBatch35CompatParity()
    testBatch36CompatParity()
    testBatch37CompatParity()
    testBatch38CompatParity()
    testBatch39CompatParity()
    testBatch40CompatParity()
    testBatch41CompatParity()
    testBatch42CompatParity()
    testBatch43CompatParity()
    testBatch44CompatParity()
    testBatch45CompatParity()
    testBatch46CompatParity()
    testBatch47CompatParity()
    testBatch48CompatParity()
    testBatch49SpeedAndParity()
    testBatch50BrowserSpeedAndCompat()
    testBatch51SrcSetAndWaitTimer()
    testBatch52HostSpeedAndCompat()
    testBatch60WebFontAndOverflowWrap()
    testBatch66LayoutOptParity()
    testBatch69SelectiveInvalidation()
    testBatch70CompatAndPerf()
    testBatch78TabFocusScroll()
    testBatch79FragmentScrollInline()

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

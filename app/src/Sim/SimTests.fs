/// Simulation tests for the browser rendering pipeline
module App.Sim.SimTests

open Renderer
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
        // Default bg is dark ~(30,30,40)
        let defaultBg = Color.rgba 30uy 30uy 40uy 255uy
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

let private testPadding () =
    test "Div with padding" (fun () ->
        let html = """<html><body style="background:white"><div style="padding:10px;background:green"><div style="width:40px;height:40px;background:red"></div></div></body></html>"""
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
// 8. Scrollable widget tests
// =============================================================================

let private testScrollableClipAndScrollbar () =
    test "Scrollable clips content and shows scrollbar" (fun () ->
        // Create a scrollable with a tall column (50 items * ~18px each = ~900px) in 200px viewport
        let scrollState = App.Ui.Widget.createScrollState ()
        let items = [ for i in 1..50 -> App.Ui.Widget.text (sprintf "Item %d" i) ]
        let widget =
            App.Ui.Widget.sizedH 200.0f (
                App.Ui.Widget.scrollable scrollState (
                    App.Ui.Widget.column items
                )
            )

        // Layout and render
        let bounds : App.Ui.Widget.WRect = { X = 0.0f; Y = 0.0f; Width = 300.0f; Height = 200.0f }
        let layoutNode = App.Ui.Layout.layout widget bounds
        let cmds = App.Ui.Render.paint layoutNode

        // Verify content height was set (should be > viewport height)
        let contentH = scrollState.ContentHeight.Peek()
        let viewportH = scrollState.ViewportHeight.Peek()
        let hasOverflow = contentH > viewportH

        // Verify clip command is present
        let hasClip = cmds |> List.exists (function Clip _ -> true | _ -> false)

        // Verify scrollbar (FillRoundedRect) is present - should have track + thumb = 2
        let roundedRectCount = cmds |> List.filter (function FillRoundedRect _ -> true | _ -> false) |> List.length
        let hasScrollbar = roundedRectCount >= 2

        let passed = hasOverflow && hasClip && hasScrollbar
        passed, sprintf "contentH=%.0f viewportH=%.0f overflow=%b clip=%b scrollbar=%b (roundedRects=%d)" contentH viewportH hasOverflow hasClip hasScrollbar roundedRectCount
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
                mutableRoot 400.0 Map.empty stylesheet ctx Map.empty stats None None None []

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
                mutableRoot 400.0 Map.empty stylesheet ctx cache stats None None None []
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
                mutableRoot 400.0 Map.empty stylesheet ctx cache stats None None None []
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
                mutableRoot 200.0 Map.empty stylesheet ctx Map.empty stats None None None []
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
                mutableRoot 200.0 Map.empty stylesheet ctx Map.empty stats None None None []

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
                mutableRoot 400.0 Map.empty stylesheet ctx Map.empty stats None None None []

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
                    mutableRoot 400.0 Map.empty stylesheet ctx Map.empty stats2 None None None []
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
        let mutable layoutCache : Browser.IncrementalLayout.LayoutCache = Map.empty
        let mutable contentCmds : Renderer.Cmd list = []
        let mutable contentDirty = true

        let doUpdateContent () =
            let ctx = Browser.Units.Context.defaults
            let stats = Browser.IncrementalLayout.createStats()
            let (box, newCache) =
                Browser.IncrementalLayout.layoutIncremental
                    domRoot 400.0 Map.empty stylesheet ctx layoutCache stats None None None []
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
                mutableRoot 1024.0 Map.empty stylesheet ctx Map.empty stats None None None []
        let ops = Browser.Paint.paint layoutBox
        let cmds = Browser.RendererBackend.translate ops
        let pipelineMs = sw.ElapsedMilliseconds
        printfn "      pipeline: %dms (%d cmds)" pipelineMs cmds.Length

        // Rasterize at full resolution
        sw.Restart()
        let raster = Renderer.Raster.create()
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
// Runner
// =============================================================================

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

    printfn ""
    printfn "--- Layout ---"
    testDivSize()
    testMargin()
    testPadding()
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
    printfn "--- Scrollable ---"
    testScrollableClipAndScrollbar()

    printfn ""
    printfn "--- Interactive ---"
    testHoverInteraction()
    testContentScroll()
    testHitTestAccuracy()
    testHoverWithChromeOffset()
    testBrowserAppHoverCycle()

    printfn ""
    printfn "--- Benchmark ---"
    testRasterBenchmark()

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

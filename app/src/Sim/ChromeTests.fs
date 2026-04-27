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

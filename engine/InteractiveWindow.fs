/// Interactive browser window with event loop
module Browser.InteractiveWindow

open System
open System.Drawing
open System.Windows.Forms
open SkiaSharp
open Browser
open Browser.MutableDom
open Browser.IncrementalLayout

/// Event types for the event queue
type BrowserEvent =
    | MouseMove of x: int * y: int
    | MouseDown of x: int * y: int * button: MouseButtons
    | MouseUp of x: int * y: int * button: MouseButtons
    | MouseWheel of x: int * y: int * delta: int
    | KeyDown of key: Keys * modifiers: Keys
    | KeyUp of key: Keys
    | KeyPress of char: char
    | Resize of width: int * height: int
    | TimerTick
    | Render

/// Browser state
type BrowserState = {
    mutable DomRoot: DomNode
    mutable LayoutRoot: MLayoutBox
    mutable LayoutCache: LayoutCache
    mutable Stylesheet: CssParser.StyleSheet
    mutable DrawOps: DrawOp.DrawOp list
    mutable Width: int
    mutable Height: int
    mutable NeedsRender: bool
    mutable MouseX: int
    mutable MouseY: int
    mutable ShowDebugBoxes: bool
    Factory: NodeFactory
    Stats: LayoutStats
    mutable SharedRegion: SharedMemory.SharedRegion option
    mutable Handles: NativeBridge.HandleTable option
}

/// Generate debug draw ops showing layout box boundaries
let rec debugBoxOps (box: MLayoutBox) (absX: float) (absY: float) : DrawOp.DrawOp list =
    let boxX = absX + box.x
    let boxY = absY + box.y
    // Only draw boxes for elements with valid nodeId (skip text runs)
    let thisBox =
        if box.nodeId > 0 then
            [ DrawOp.SetStrokeColor(DrawOp.Color.rgba 255uy 0uy 0uy 128uy); DrawOp.StrokeRect(boxX, boxY, box.width, box.height) ]
        else
            []
    let childBoxes = box.children |> List.collect (fun child -> debugBoxOps child boxX boxY)
    thisBox @ childBoxes

/// Create initial browser state from HTML/CSS
let createState (html: string) (css: string) (width: int) (height: int) =
    let dom = HtmlParser.parse html
    let stylesheet = CssParser.parse css
    let factory = createFactory()
    let mutableRoot = fromDomNode factory dom
    let ctx = Units.Context.defaults
    let stats = createStats()
    let (layoutBox, cache) = layoutRoot mutableRoot (float width) (float height) stylesheet ctx Map.empty stats
    let drawOps = Paint.paint layoutBox

    // Register all nodes once for hit testing
    Interactive.clearRegistry()
    Interactive.registerNode mutableRoot

    {
        DomRoot = mutableRoot
        LayoutRoot = layoutBox
        LayoutCache = cache
        Stylesheet = stylesheet
        DrawOps = drawOps
        Width = width
        Height = height
        NeedsRender = false
        MouseX = 0
        MouseY = 0
        ShowDebugBoxes = false
        Factory = factory
        Stats = stats
        SharedRegion = None
        Handles = None
    }

/// Re-layout and paint
let updateLayout (state: BrowserState) =
    Browser.Selection.setDomRoot state.DomRoot
    let ctx = Units.Context.defaults
    let (layoutBox, newCache) = layoutRoot state.DomRoot (float state.Width) (float state.Height) state.Stylesheet ctx state.LayoutCache state.Stats
    state.LayoutRoot <- layoutBox
    state.LayoutCache <- newCache
    state.DrawOps <- Paint.paint layoutBox

/// Dispatch a DOM event to JS listeners. Walks target→root for bubbling.
/// Returns true if any listener was notified.
let dispatchDomEvent
    (state: BrowserState)
    (targetNodeId: MutableDom.NodeId)
    (eventName: string)
    (sendFn: int -> bool)
    : bool =
    match state.SharedRegion, state.Handles with
    | Some _region, Some handles ->
        let mutable dispatched = false
        let rec bubble (nodeId: MutableDom.NodeId) =
            match Interactive.getNodeById nodeId with
            | Some node ->
                let listeners = MutableDom.getEventListeners node eventName
                if not listeners.IsEmpty then
                    match handles.TryGetHandle(node) with
                    | Some handle ->
                        sendFn handle |> ignore
                        dispatched <- true
                    | None -> ()
                match node.parent with
                | Some parent -> bubble parent.id
                | None -> ()
            | None -> ()
        bubble targetNodeId
        dispatched
    | _ -> false

/// Process a browser event
let processEvent (state: BrowserState) (event: BrowserEvent) =
    match event with
    | MouseMove (x, y) ->
        state.MouseX <- x
        state.MouseY <- y

        // Dispatch mousemove to JS listeners
        match Interactive.hitTest (float x) (float y) state.LayoutRoot 0.0 0.0 with
        | Some nodeId ->
            dispatchDomEvent state nodeId "mousemove" (fun handle ->
                NativeBridge.sendMouseEvent state.SharedRegion.Value
                    NativeBridge.MouseSubType.MouseMove handle (float32 x) (float32 y) 0us)
            |> ignore
        | None -> ()

        // Update selection if dragging
        if Browser.Selection.isActivelySelecting() then
            match Interactive.hitTestText (float x) (float y) state.LayoutRoot 0.0 0.0 with
            | Some (nodeId, charOffset) ->
                Browser.Selection.updateSelection { Browser.Selection.NodeId = nodeId; Browser.Selection.CharOffset = charOffset }
                state.NeedsRender <- true
            | None -> ()

        // Update hover state - only re-render if hover target changed
        let hoverChanged = Interactive.updateHoverState (float x) (float y) state.LayoutRoot state.DomRoot
        if hoverChanged then
            state.NeedsRender <- true

    | MouseDown (x, y, button) ->
        // Dispatch mousedown to JS listeners
        match Interactive.hitTest (float x) (float y) state.LayoutRoot 0.0 0.0 with
        | Some nodeId ->
            dispatchDomEvent state nodeId "mousedown" (fun handle ->
                NativeBridge.sendMouseEvent state.SharedRegion.Value
                    NativeBridge.MouseSubType.MouseDown handle (float32 x) (float32 y) (uint16 button))
            |> ignore
        | None -> ()

        // Track focus changes for blur/focus dispatch
        let oldFocus = Browser.Selection.focusedEditableId

        // Start text selection
        match Interactive.hitTestText (float x) (float y) state.LayoutRoot 0.0 0.0 with
        | Some (nodeId, charOffset) ->
            Browser.Selection.startSelection { Browser.Selection.NodeId = nodeId; Browser.Selection.CharOffset = charOffset }
            Browser.Selection.setEditFocus nodeId
        | None ->
            Browser.Selection.clearSelection ()
            Browser.Selection.clearEditFocus ()

        // Dispatch blur/focus if focus changed
        let newFocus = Browser.Selection.focusedEditableId
        if oldFocus <> newFocus then
            match oldFocus with
            | Some oldId ->
                dispatchDomEvent state oldId "blur" (fun handle ->
                    NativeBridge.sendFocusEvent state.SharedRegion.Value NativeBridge.FocusSubType.Blur handle)
                |> ignore
            | None -> ()
            match newFocus with
            | Some newId ->
                dispatchDomEvent state newId "focus" (fun handle ->
                    NativeBridge.sendFocusEvent state.SharedRegion.Value NativeBridge.FocusSubType.Focus handle)
                |> ignore
            | None -> ()

        Interactive.handleMouseDown (float x) (float y) state.LayoutRoot
        state.NeedsRender <- true

    | MouseUp (x, y, button) ->
        // Dispatch mouseup to JS listeners
        match Interactive.hitTest (float x) (float y) state.LayoutRoot 0.0 0.0 with
        | Some nodeId ->
            dispatchDomEvent state nodeId "mouseup" (fun handle ->
                NativeBridge.sendMouseEvent state.SharedRegion.Value
                    NativeBridge.MouseSubType.MouseUp handle (float32 x) (float32 y) (uint16 button))
            |> ignore
        | None -> ()

        Browser.Selection.endSelection ()
        Interactive.handleMouseUp (float x) (float y) state.LayoutRoot
        state.NeedsRender <- true

    | Resize (w, h) ->
        state.Width <- w
        state.Height <- h
        updateLayout state
        state.NeedsRender <- true

    | Render ->
        if state.NeedsRender then
            updateLayout state
            state.NeedsRender <- false

    | KeyDown (key, modifiers) ->
        // Dispatch keydown to JS listeners
        let keyTargetId =
            match Browser.Selection.focusedEditableId with
            | Some id -> id
            | None -> state.DomRoot.id
        dispatchDomEvent state keyTargetId "keydown" (fun handle ->
            NativeBridge.sendKeyboardEvent state.SharedRegion.Value
                NativeBridge.KeySubType.KeyDown handle (uint16 key) (key.ToString()))
        |> ignore

        // Ctrl+C to copy selected text
        if key = Keys.C && modifiers.HasFlag(Keys.Control) then
            match Browser.Selection.getSelection() with
            | Some sel ->
                let norm = Browser.Selection.normalize state.DomRoot sel
                let text = Browser.Selection.extractText state.DomRoot norm
                if text.Length > 0 then
                    Clipboard.SetText(text)
            | None -> ()
        elif key = Keys.X && modifiers.HasFlag(Keys.Control) then
            // Cut
            match Browser.Selection.cutSelection() with
            | Some text ->
                Clipboard.SetText(text)
                updateLayout state
                state.NeedsRender <- true
            | None -> ()
        elif key = Keys.V && modifiers.HasFlag(Keys.Control) then
            // Paste
            if Clipboard.ContainsText() then
                let text = Clipboard.GetText()
                if Browser.Selection.pasteText text then
                    updateLayout state
                    state.NeedsRender <- true
        elif key = Keys.Back then
            if Browser.Selection.deleteBackward() then
                updateLayout state
                state.NeedsRender <- true
        elif key = Keys.Delete then
            if Browser.Selection.deleteForward() then
                updateLayout state
                state.NeedsRender <- true
        elif key = Keys.Left then
            Browser.Selection.moveCaretLeft()
            state.NeedsRender <- true
        elif key = Keys.Right then
            Browser.Selection.moveCaretRight()
            state.NeedsRender <- true
        elif key = Keys.Home then
            Browser.Selection.moveCaretHome()
            state.NeedsRender <- true
        elif key = Keys.End then
            Browser.Selection.moveCaretEnd()
            state.NeedsRender <- true
        // Press D to toggle debug boxes (only when not editing)
        elif key = Keys.D && not (Browser.Selection.hasEditFocus()) then
            state.ShowDebugBoxes <- not state.ShowDebugBoxes
            state.NeedsRender <- true

    | KeyUp key ->
        // Dispatch keyup to JS listeners
        let keyUpTargetId =
            match Browser.Selection.focusedEditableId with
            | Some id -> id
            | None -> state.DomRoot.id
        dispatchDomEvent state keyUpTargetId "keyup" (fun handle ->
            NativeBridge.sendKeyboardEvent state.SharedRegion.Value
                NativeBridge.KeySubType.KeyUp handle (uint16 key) (key.ToString()))
        |> ignore

    | KeyPress ch ->
        // Dispatch keypress to JS listeners
        let keypressTargetId =
            match Browser.Selection.focusedEditableId with
            | Some id -> id
            | None -> state.DomRoot.id
        dispatchDomEvent state keypressTargetId "keypress" (fun handle ->
            NativeBridge.sendKeyboardEvent state.SharedRegion.Value
                NativeBridge.KeySubType.KeyPress handle (uint16 ch) (string ch))
        |> ignore

        // Existing insert logic
        let edited =
            if Browser.Selection.hasEditFocus() then
                Browser.Selection.insertText (string ch)
            else
                false
        if edited then
            updateLayout state
            state.NeedsRender <- true
            // Dispatch input event after successful text mutation
            dispatchDomEvent state keypressTargetId "input" (fun handle ->
                NativeBridge.sendInputEvent state.SharedRegion.Value handle (string ch))
            |> ignore

    | _ -> ()

/// Render to a SkiaSharp surface
let render (state: BrowserState) (width: int) (height: int) : SKBitmap =
    let bitmap = new SKBitmap(width, height)
    use canvas = new SKCanvas(bitmap)
    canvas.Clear(SKColors.White)

    use typeface = SKTypeface.FromFamilyName("Arial", SKFontStyle.Normal)
    use font = new SKFont(typeface, 16.0f)
    use paint = new SKPaint(IsAntialias = true, Color = SKColors.Black)

    let ctx = {
        SkiaBackend.Canvas = canvas
        SkiaBackend.Paint = paint
        SkiaBackend.Font = font
        SkiaBackend.Typeface = typeface
        SkiaBackend.FontCache = System.Collections.Generic.Dictionary<_,_>()
    }

    for op in state.DrawOps do
        SkiaBackend.execute ctx op

    // Draw debug boxes if enabled
    if state.ShowDebugBoxes then
        let debugOps = debugBoxOps state.LayoutRoot 0.0 0.0
        for op in debugOps do
            SkiaBackend.execute ctx op

    bitmap

/// Windows Forms browser window
type BrowserForm(html: string, css: string) as this =
    inherit Form()

    let mutable state = createState html css 800 600
    let mutable currentBitmap: Bitmap option = None
    let eventQueue = System.Collections.Concurrent.ConcurrentQueue<BrowserEvent>()
    let pictureBox = new PictureBox(Dock = DockStyle.Fill)

    // Timer for render loop (60 FPS)
    let timer = new Timer(Interval = 16)

    do
        this.Text <- "Browser Engine"
        this.Width <- 800
        this.Height <- 600
        this.DoubleBuffered <- true
        this.Controls.Add(pictureBox)

        // Wire up events
        pictureBox.MouseMove.Add(fun e ->
            eventQueue.Enqueue(MouseMove(e.X, e.Y)))
        pictureBox.MouseDown.Add(fun e ->
            eventQueue.Enqueue(MouseDown(e.X, e.Y, e.Button)))
        pictureBox.MouseUp.Add(fun e ->
            eventQueue.Enqueue(MouseUp(e.X, e.Y, e.Button)))
        pictureBox.MouseWheel.Add(fun e ->
            eventQueue.Enqueue(MouseWheel(e.X, e.Y, e.Delta)))
        this.Resize.Add(fun _ ->
            eventQueue.Enqueue(Resize(this.ClientSize.Width, this.ClientSize.Height)))
        this.KeyDown.Add(fun e ->
            eventQueue.Enqueue(KeyDown(e.KeyCode, e.Modifiers)))
        this.KeyUp.Add(fun e ->
            eventQueue.Enqueue(KeyUp(e.KeyCode)))
        this.KeyPress.Add(fun e ->
            eventQueue.Enqueue(KeyPress(e.KeyChar)))

        // Timer tick = process events and render
        timer.Tick.Add(fun _ -> this.ProcessFrame())
        timer.Start()

        // Initial render
        this.RenderFrame()

    /// Process one frame: drain event queue, render if needed
    member this.ProcessFrame() =
        // Process all pending events
        let mutable event = Unchecked.defaultof<BrowserEvent>
        while eventQueue.TryDequeue(&event) do
            processEvent state event

        // Tick caret blink
        if Browser.Selection.tickCaretBlink() && Browser.Selection.hasEditFocus() then
            state.NeedsRender <- true

        // Update cursor based on whether mouse is over text
        if Interactive.isOverText (float state.MouseX) (float state.MouseY) state.LayoutRoot then
            pictureBox.Cursor <- Cursors.IBeam
        else
            pictureBox.Cursor <- Cursors.Default

        // Update title with mouse position
        this.Text <- sprintf "Browser Engine - (%d, %d)" state.MouseX state.MouseY

        // Render if needed
        if state.NeedsRender then
            this.RenderFrame()
            state.NeedsRender <- false

    /// Render the current state to the picture box
    member this.RenderFrame() =
        let width = max 1 this.ClientSize.Width
        let height = max 1 this.ClientSize.Height

        // Update layout for current size
        state.Width <- width
        state.Height <- height
        updateLayout state

        // Render to SkiaSharp
        use skBitmap = render state width height

        // Convert to System.Drawing.Bitmap
        use skImage = SKImage.FromBitmap(skBitmap)
        use data = skImage.Encode(SKEncodedImageFormat.Png, 100)
        use stream = new IO.MemoryStream(data.ToArray())
        let newBitmap = new Bitmap(stream)

        // Swap bitmaps
        currentBitmap |> Option.iter (fun b -> b.Dispose())
        currentBitmap <- Some newBitmap
        pictureBox.Image <- newBitmap

    override this.Dispose(disposing) =
        if disposing then
            timer.Stop()
            timer.Dispose()
            currentBitmap |> Option.iter (fun b -> b.Dispose())
        base.Dispose(disposing)

/// Run the browser with given HTML and CSS
let run (html: string) (css: string) =
    Application.EnableVisualStyles()
    Application.SetCompatibleTextRenderingDefault(false)
    use form = new BrowserForm(html, css)
    Application.Run(form)

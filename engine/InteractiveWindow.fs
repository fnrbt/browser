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
    | KeyDown of key: Keys
    | KeyUp of key: Keys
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
    }

/// Re-layout and paint
let updateLayout (state: BrowserState) =
    let ctx = Units.Context.defaults
    let (layoutBox, newCache) = layoutRoot state.DomRoot (float state.Width) (float state.Height) state.Stylesheet ctx state.LayoutCache state.Stats
    state.LayoutRoot <- layoutBox
    state.LayoutCache <- newCache
    state.DrawOps <- Paint.paint layoutBox

/// Process a browser event
let processEvent (state: BrowserState) (event: BrowserEvent) =
    match event with
    | MouseMove (x, y) ->
        state.MouseX <- x
        state.MouseY <- y
        // Update hover state - only re-render if hover target changed
        let hoverChanged = Interactive.updateHoverState (float x) (float y) state.LayoutRoot state.DomRoot
        if hoverChanged then
            state.NeedsRender <- true

    | MouseDown (x, y, button) ->
        Interactive.handleMouseDown (float x) (float y) state.LayoutRoot
        state.NeedsRender <- true

    | MouseUp (x, y, button) ->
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

    | KeyDown key ->
        // Press D to toggle debug boxes
        if key = Keys.D then
            state.ShowDebugBoxes <- not state.ShowDebugBoxes
            state.NeedsRender <- true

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
            eventQueue.Enqueue(KeyDown(e.KeyCode)))
        this.KeyUp.Add(fun e ->
            eventQueue.Enqueue(KeyUp(e.KeyCode)))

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

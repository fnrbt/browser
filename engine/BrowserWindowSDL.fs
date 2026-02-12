open System
open SDL2
open SkiaSharp
open Browser

let width = 800
let height = 600

let loadContent () =
    let htmlPath = "test-hover.html"
    let html =
        if IO.File.Exists(htmlPath) then
            printfn "Loading: %s" htmlPath
            IO.File.ReadAllText(htmlPath)
        else
            printfn "test-hover.html not found, using inline demo"
            """
<div style="padding: 20px">
    <h1 style="color: #2c3e50; text-shadow: 2px 2px 4px rgba(0,0,0,0.3)">Visual Features Demo</h1>

    <div style="width: 250px; height: 80px; background: #3498db; box-shadow: 4px 4px 12px rgba(0,0,0,0.3); margin: 10px; padding: 15px; border-radius: 8px">
        <span style="color: white; font-size: 16px">Box with shadow</span>
    </div>

    <div style="width: 250px; height: 80px; background: #2ecc71; opacity: 0.8; margin: 10px; padding: 15px; border-radius: 8px">
        <span style="color: white; font-size: 16px">Box with opacity</span>
    </div>

    <div style="width: 250px; height: 80px; background: #e74c3c; box-shadow: 0 8px 20px rgba(0,0,0,0.4); margin: 10px; padding: 15px">
        <span style="color: white; font-size: 16px">Box with deep shadow</span>
    </div>

    <div style="margin: 20px; padding: 15px; background: #ecf0f1; border-radius: 8px">
        <p style="color: #34495e">Move your mouse around - position shown in title bar</p>
        <p style="color: #7f8c8d; font-size: 14px">Features: box-shadow, text-shadow, opacity, border-radius</p>
    </div>
</div>
"""

    try
        // Parse HTML
        let dom = HtmlParser.parse html

        // Parse CSS (empty stylesheet - using inline styles)
        let stylesheet = CssParser.parse ""

        // Convert to MutableDom and layout
        let factory = MutableDom.createFactory()
        let mutableRoot = MutableDom.fromDomElement factory dom
        let ctx = Units.Context.defaults
        let stats = IncrementalLayout.createStats()
        let (layoutBox, _) = IncrementalLayout.layoutIncremental mutableRoot (float width) Map.empty stylesheet ctx Map.empty stats None None None [] []

        // Paint
        let ops = Paint.paint layoutBox

        printfn "✓ Loaded content with %d draw operations" (List.length ops)
        ops
    with ex ->
        printfn "✗ Error: %s" ex.Message
        printfn "%s" ex.StackTrace
        []

let renderToSurface (surface: SKSurface) (ops: DrawOp.DrawOp list) =
    let canvas = surface.Canvas

    // White background
    canvas.Clear(SKColors.White)

    // Set up context
    use typeface = SKTypeface.FromFamilyName("Arial", SKFontStyle.Normal)
    use font = new SKFont(typeface, 16.0f)
    use paint = new SKPaint()
    paint.IsAntialias <- true
    paint.Color <- SKColors.Black

    let ctx = {
        SkiaBackend.Canvas = canvas
        SkiaBackend.Paint = paint
        SkiaBackend.Font = font
        SkiaBackend.Typeface = typeface
    }

    // Execute draw operations
    for op in ops do
        SkiaBackend.execute ctx op

[<EntryPoint>]
let main argv =
    printfn "Initializing SDL2..."

    if SDL.SDL_Init(SDL.SDL_INIT_VIDEO) < 0 then
        failwithf "SDL_Init failed: %s" (SDL.SDL_GetError())

    printfn "Creating window..."
    let window = SDL.SDL_CreateWindow(
        "Browser Engine - Visual Features",
        SDL.SDL_WINDOWPOS_CENTERED,
        SDL.SDL_WINDOWPOS_CENTERED,
        width,
        height,
        SDL.SDL_WindowFlags.SDL_WINDOW_SHOWN)

    if window = IntPtr.Zero then
        failwithf "SDL_CreateWindow failed: %s" (SDL.SDL_GetError())

    printfn "Loading content..."
    let mutable drawOps = loadContent()

    printfn "Creating renderer..."
    let renderer = SDL.SDL_CreateRenderer(window, -1, SDL.SDL_RendererFlags.SDL_RENDERER_ACCELERATED)

    if renderer = IntPtr.Zero then
        failwithf "SDL_CreateRenderer failed: %s" (SDL.SDL_GetError())

    printfn "Starting main loop..."
    let mutable running = true
    let mutable mouseX = 0
    let mutable mouseY = 0
    let event = ref (SDL.SDL_Event())

    // Create SkiaSharp surface
    use surface = SKSurface.Create(new SKImageInfo(width, height))

    while running do
        while SDL.SDL_PollEvent(event) <> 0 do
            match (!event).``type`` with
            | SDL.SDL_EventType.SDL_QUIT ->
                running <- false
            | SDL.SDL_EventType.SDL_MOUSEMOTION ->
                mouseX <- (!event).motion.x
                mouseY <- (!event).motion.y
                let title = sprintf "Browser Engine - Mouse: (%d, %d)" mouseX mouseY
                SDL.SDL_SetWindowTitle(window, title)
            | _ -> ()

        // Render to SkiaSharp surface
        renderToSurface surface drawOps

        // Get the image data
        use image = surface.Snapshot()
        use data = image.Encode(SKEncodedImageFormat.Png, 100)
        use stream = data.AsStream()

        // For now, just clear the SDL renderer
        SDL.SDL_SetRenderDrawColor(renderer, 255uy, 255uy, 255uy, 255uy) |> ignore
        SDL.SDL_RenderClear(renderer) |> ignore

        // TODO: Copy SkiaSharp surface to SDL texture
        // For now, we can at least show the window is working

        SDL.SDL_RenderPresent(renderer)
        SDL.SDL_Delay(16u) // ~60 FPS

    printfn "Cleaning up..."
    SDL.SDL_DestroyRenderer(renderer)
    SDL.SDL_DestroyWindow(window)
    SDL.SDL_Quit()
    0

open System
open OpenTK.Graphics.OpenGL4
open OpenTK.Windowing.Common
open OpenTK.Windowing.Desktop
open OpenTK.Windowing.GraphicsLibraryFramework
open SkiaSharp
open Browser

type BrowserWindow() =
    inherit GameWindow(
        GameWindowSettings.Default,
        NativeWindowSettings(
            Size = OpenTK.Mathematics.Vector2i(800, 600),
            Title = "Browser Engine - Visual Features - Move mouse to see effects!"
        ))

    let mutable drawOps : DrawOp.DrawOp list = []
    let mutable grContext : GRContext option = None
    let mutable surface : SKSurface option = None
    let mutable mouseX = 0
    let mutable mouseY = 0

    override this.OnLoad() =
        base.OnLoad()

        GL.ClearColor(1.0f, 1.0f, 1.0f, 1.0f)

        // Create SkiaSharp GL context
        let glInterface = GRGlInterface.CreateNativeGlInterface()
        let context = GRContext.CreateGl(glInterface)
        grContext <- Some context

        // Create GL surface
        let info = new GRBackendRenderTarget(800, 600, 0, 0, new GRGlFramebufferInfo(uint32 0, uint32 0x8058)) // GL_RGBA8
        let surf = SKSurface.Create(context, info, GRSurfaceOrigin.BottomLeft, SKColorType.Rgba8888)
        surface <- Some surf

        printfn "OpenGL context created"

        // Load content
        this.LoadContent()

    member this.LoadContent() =
        printfn "Loading visual features demo"
        let html = """
<div style="padding: 20px; background: #f5f5f5">
    <h1 style="color: #2c3e50; text-shadow: 2px 2px 4px rgba(0,0,0,0.3); font-size: 24px">CSS Visual Features Demo</h1>

    <div style="margin-top: 20px">
        <h2 style="color: #34495e; font-size: 18px">Box Shadows</h2>
        <div style="width: 250px; padding: 15px; margin: 10px; background: #3498db; color: white; border-radius: 8px; box-shadow: 0 2px 4px rgba(0,0,0,0.2)">
            <span>Light shadow</span>
        </div>
        <div style="width: 250px; padding: 15px; margin: 10px; background: #2ecc71; color: white; border-radius: 8px; box-shadow: 0 4px 12px rgba(0,0,0,0.3)">
            <span>Medium shadow</span>
        </div>
        <div style="width: 250px; padding: 15px; margin: 10px; background: #e74c3c; color: white; border-radius: 8px; box-shadow: 0 8px 20px rgba(0,0,0,0.4)">
            <span>Deep shadow (elevation)</span>
        </div>
    </div>

    <div style="margin-top: 20px">
        <h2 style="color: #34495e; font-size: 18px">Opacity & RGBA</h2>
        <div style="width: 200px; padding: 15px; margin: 10px; background: #9b59b6; color: white; opacity: 1.0">100% Opacity</div>
        <div style="width: 200px; padding: 15px; margin: 10px; background: #9b59b6; color: white; opacity: 0.7">70% Opacity</div>
        <div style="width: 200px; padding: 15px; margin: 10px; background: rgba(155, 89, 182, 0.4); color: #333">40% RGBA</div>
    </div>

    <div style="margin-top: 20px; padding: 15px; background: white; border-radius: 8px; box-shadow: 0 2px 8px rgba(0,0,0,0.1)">
        <p style="color: #34495e">✨ All rendered with SkiaSharp + OpenGL</p>
        <p style="color: #7f8c8d; font-size: 14px">Hardware-accelerated, anti-aliased output</p>
    </div>
</div>
"""

        try
            // Parse HTML
            let dom = HtmlParser.parse html

            // Parse CSS (empty for now - using inline styles)
            let stylesheet = CssParser.parse ""

            // Convert to MutableDom and layout
            let factory = MutableDom.createFactory()
            let mutableRoot = MutableDom.fromDomElement factory dom
            let ctx = Units.Context.defaults
            let stats = IncrementalLayout.createStats()
            let (layoutBox, _) = IncrementalLayout.layoutIncremental mutableRoot 800.0 Map.empty stylesheet ctx Map.empty stats None None None [] []

            // Paint
            drawOps <- Paint.paint layoutBox

            printfn "✓ Loaded content with %d draw operations" (List.length drawOps)
            printfn "  Features: box-shadow, text-shadow, opacity, RGBA, border-radius"
        with ex ->
            printfn "✗ Error: %s" ex.Message
            printfn "%s" ex.StackTrace

    override this.OnRenderFrame(args) =
        base.OnRenderFrame(args)

        GL.Clear(ClearBufferMask.ColorBufferBit)

        match surface with
        | Some surf ->
            let canvas = surf.Canvas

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
                SkiaBackend.FontCache = System.Collections.Generic.Dictionary<string * int * bool, SKFont>()
            }

            // Execute draw operations
            for op in drawOps do
                SkiaBackend.execute ctx op

            // Flush to GL
            canvas.Flush()
        | None -> ()

        this.SwapBuffers()

    override this.OnMouseMove(args) =
        base.OnMouseMove(args)
        mouseX <- int args.X
        mouseY <- int args.Y
        this.Title <- sprintf "Browser Engine - Mouse: (%d, %d)" mouseX mouseY

    override this.OnUnload() =
        base.OnUnload()
        surface |> Option.iter (fun s -> s.Dispose())
        grContext |> Option.iter (fun c -> c.Dispose())

[<EntryPoint>]
let main argv =
    printfn "Starting browser window with OpenGL + SkiaSharp..."
    use window = new BrowserWindow()
    window.Run()
    0

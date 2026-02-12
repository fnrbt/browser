open System
open System.IO
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.Media
open Avalonia.Media.Imaging
open Avalonia.Platform
open Avalonia.Threading
open SkiaSharp

open Browser

/// Custom control that renders browser content via bitmap
type BrowserControl() as this =
    inherit Image()

    let width = 800
    let height = 600
    let mutable drawOps : DrawOp.DrawOp list = []

    do
        this.Width <- float width
        this.Height <- float height
        this.Stretch <- Stretch.None

    member this.SetContent(ops: DrawOp.DrawOp list) =
        drawOps <- ops
        this.Render()

    member private this.Render() =
        // Create SkiaSharp surface
        use surface = SKSurface.Create(new SKImageInfo(width, height))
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
        for op in drawOps do
            SkiaBackend.execute ctx op

        // Convert to Avalonia bitmap
        use image = surface.Snapshot()
        use data = image.Encode(SKEncodedImageFormat.Png, 100)
        use stream = data.AsStream()
        stream.Seek(0L, IO.SeekOrigin.Begin) |> ignore

        let bitmap = new Avalonia.Media.Imaging.Bitmap(stream)
        this.Source <- bitmap

/// Main window
type MainWindow() as this =
    inherit Window()

    let browserControl = BrowserControl()

    do
        this.Title <- "Browser Engine - Visual Features Demo"
        this.Width <- 800.0
        this.Height <- 600.0
        this.Content <- browserControl

        // Mouse tracking (position shown in title)
        browserControl.PointerMoved.Add(fun e ->
            let pos = e.GetPosition(browserControl)
            this.Title <- sprintf "Browser Engine - Mouse: (%.0f, %.0f)" pos.X pos.Y
        )

        // Load content
        this.LoadContent()

    member this.LoadContent() =
        // Load test HTML file or use fallback
        let htmlPath = "test-hover.html"
        let html =
            if File.Exists(htmlPath) then
                printfn "Loading: %s" htmlPath
                File.ReadAllText(htmlPath)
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

            // Parse CSS (empty stylesheet for now - using inline styles)
            let stylesheet = CssParser.parse ""

            // Convert to MutableDom and layout
            let factory = MutableDom.createFactory()
            let mutableRoot = MutableDom.fromDomElement factory dom
            let ctx = Units.Context.defaults
            let stats = IncrementalLayout.createStats()
            let (layoutBox, _) = IncrementalLayout.layoutIncremental mutableRoot 800.0 Map.empty stylesheet ctx Map.empty stats None None None [] []

            // Paint
            let ops = Paint.paint layoutBox

            browserControl.SetContent(ops)
            printfn "✓ Window loaded with %d draw operations" (List.length ops)
            printfn "✓ Mouse tracking active (position shown in title)"
            printfn "✓ Close window to exit"
        with ex ->
            printfn "✗ Error: %s" ex.Message
            printfn "%s" ex.StackTrace

/// Application
type App() =
    inherit Avalonia.Application()

    override this.Initialize() =
        this.Styles.Add(Avalonia.Themes.Fluent.FluentTheme())
        this.RequestedThemeVariant <- Avalonia.Styling.ThemeVariant.Light

    override this.OnFrameworkInitializationCompleted() =
        match this.ApplicationLifetime with
        | :? Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime as desktop ->
            desktop.MainWindow <- MainWindow()
        | _ -> ()
        base.OnFrameworkInitializationCompleted()

[<EntryPoint>]
let main args =
    Avalonia.AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .LogToTrace()
        .StartWithClassicDesktopLifetime(args)

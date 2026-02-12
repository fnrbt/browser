open System
open System.Drawing
open System.Windows.Forms
open SkiaSharp
open Browser

type BrowserForm() as this =
    inherit Form()

    let mutable drawOps : DrawOp.DrawOp list = []
    let pictureBox = new PictureBox(Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Normal)
    let mutable currentBitmap : Bitmap option = None

    do
        this.Text <- "Browser Engine - Visual Features"
        this.Width <- 800
        this.Height <- 600
        this.Controls.Add(pictureBox)

        // Handle mouse move
        pictureBox.MouseMove.Add(fun e ->
            this.Text <- sprintf "Browser Engine - Mouse: (%d, %d)" e.X e.Y
        )

        // Handle resize
        this.Resize.Add(fun _ -> this.Render())

        // Load content
        this.LoadContent()
        this.Render()

    member this.LoadContent() =
        let htmlPath = "test-hover.html"
        let html =
            if IO.File.Exists(htmlPath) then
                IO.File.ReadAllText(htmlPath)
            else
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
            let dom = HtmlParser.parse html
            let stylesheet = CssParser.parse ""
            let factory = MutableDom.createFactory()
            let mutableRoot = MutableDom.fromDomElement factory dom
            let ctx = Units.Context.defaults
            let stats = IncrementalLayout.createStats()
            let (layoutBox, _) = IncrementalLayout.layoutIncremental mutableRoot 800.0 Map.empty stylesheet ctx Map.empty stats None None None [] []
            drawOps <- Paint.paint layoutBox
        with ex ->
            printfn "Error loading content: %s" ex.Message

    member this.Render() =
        let width = max 1 this.ClientSize.Width
        let height = max 1 this.ClientSize.Height

        use skBitmap = new SKBitmap(width, height)
        use canvas = new SKCanvas(skBitmap)

        canvas.Clear(SKColors.White)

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

        for op in drawOps do
            SkiaBackend.execute ctx op

        use skImage = SKImage.FromBitmap(skBitmap)
        use data = skImage.Encode(SKEncodedImageFormat.Png, 100)
        use stream = new IO.MemoryStream(data.ToArray())
        let newBitmap = new Bitmap(stream)

        currentBitmap |> Option.iter (fun b -> b.Dispose())
        currentBitmap <- Some newBitmap

        pictureBox.Image <- newBitmap

    override this.Dispose(disposing) =
        if disposing then
            currentBitmap |> Option.iter (fun b -> b.Dispose())
        base.Dispose(disposing)

[<EntryPoint>]
[<STAThread>]
let main argv =
    Application.EnableVisualStyles()
    Application.SetCompatibleTextRenderingDefault(false)
    Application.Run(new BrowserForm())
    0

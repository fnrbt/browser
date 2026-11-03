/// Installs the .NET host's answers to what paint asks (Browser.PaintHost) and the layout
/// measurer. Every .NET entry point that lays out or paints calls `install` once at start-up.
module Browser.EngineHost

let install () =
    Browser.FontCache.installLayoutMeasurer ()
    Browser.PaintHost.install
        { MeasureTextForStyle = Browser.FontCache.measureTextForStyle
          MetricsForStyle = Browser.FontCache.metricsForStyle
          GlyphsForStyle = Browser.FontCache.glyphsForStyle
          ShapeForRendering = Browser.FontCache.shapeForRendering
          IsSvgUrl = Browser.ImageLoader.isSvgUrl
          LoadSvgContent = Browser.ImageLoader.loadSvgContent
          LoadImage = fun url -> Browser.ImageLoader.loadImage url |> Result.map Browser.ImageHandles.ofFramebuffer
          GetImageSizeForLayout = Browser.ImageLoader.getImageSizeForLayout
          LoadIframeDocument = Browser.IframeLoader.loadDocument
          CanvasFrame = Browser.ImageHandles.canvasFrame
          VideoFrame = Browser.ImageHandles.videoFrame }

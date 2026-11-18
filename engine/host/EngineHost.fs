/// Installs the .NET host's answers to what paint asks (Browser.PaintHost: text only) and the
/// layout measurer. Images, iframe documents and canvas/video frames reach the engine as
/// completions (Browser.EngineResources.settle). Every .NET entry point that lays out or paints calls `install` once at start-up.
module Browser.EngineHost

let install () =
    Browser.FontCache.installLayoutMeasurer ()
    Browser.PaintHost.install
        { MeasureTextForStyle = Browser.FontCache.measureTextForStyle
          MetricsForStyle = Browser.FontCache.metricsForStyle
          GlyphsForStyle = Browser.FontCache.glyphsForStyle
          ShapeForRendering = Browser.FontCache.shapeForRendering }

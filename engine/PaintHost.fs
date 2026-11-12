/// What paint asks of the host: fonts, decoded images, iframe documents and the pixels of
/// canvas and video elements. This is the VM side of the VM boundary
/// (docs/ARCHITECTURE-BOUNDARY.md): paint produces the display list and the host answers
/// these queries. The .NET host installs its answers with `install` (Browser.EngineHost in
/// engine/host); a VM build installs its own. With nothing installed every query fails loudly.
module Browser.PaintHost

/// Scaled font metrics in pixel units
type ScaledMetrics = {
    Ascender: float
    Descender: float
    LineGap: float
    UnitsPerEm: float
}

/// Per-glyph position for caret/selection
type GlyphPosition = {
    XOffset: float
    Advance: float
    Cluster: int
}

/// Shaped glyph run with absolute positions for rendering
type ShapedGlyphRun = {
    GlyphIds: uint16[]
    Positions: (float * float)[]
    TotalAdvance: float
    UsedFontFamily: string
    /// Bold was requested but only a lighter face exists; caller should faux-bold.
    SyntheticBold: bool
}

/// Result of loading an iframe document
type IframeDocument = {
    Dom: Dom.Node
    Css: string
    /// Pre-resolved sheet for VM documents; the managed host may supply CSS text instead.
    Sheet: CssParser.StyleSheet option
    QuirksMode: int
}

/// The host's answers.
type Services = {
    MeasureTextForStyle: Browser.Style.Style -> string -> float
    MetricsForStyle: Browser.Style.Style -> ScaledMetrics
    GlyphsForStyle: Browser.Style.Style -> string -> GlyphPosition[]
    /// families, size, weight, italic, text, x, y
    ShapeForRendering: string list -> float -> int -> bool -> string -> float -> float -> ShapedGlyphRun option
    IsSvgUrl: string -> bool
    LoadSvgContent: string -> Result<string, string>
    LoadImage: string -> Result<DrawOp.ImageBitmap, string>
    GetImageSizeForLayout: string -> (int * int) option
    LoadIframeDocument: string -> Result<IframeDocument, string>
    /// The current pixels of a canvas element, if it has drawn any.
    CanvasFrame: Browser.MutableDom.NodeId -> DrawOp.ImageBitmap option
    /// The latest decoded frame of a video element.
    VideoFrame: Browser.MutableDom.NodeId -> DrawOp.ImageBitmap option
}

let private missing (what: string) : 'a =
    failwithf "PaintHost: no host installed (%s); the .NET host calls Browser.EngineHost.install ()" what

let mutable private services : Services =
    { MeasureTextForStyle = fun _ _ -> missing "MeasureTextForStyle"
      MetricsForStyle = fun _ -> missing "MetricsForStyle"
      GlyphsForStyle = fun _ _ -> missing "GlyphsForStyle"
      ShapeForRendering = fun _ _ _ _ _ _ _ -> missing "ShapeForRendering"
      IsSvgUrl = fun _ -> missing "IsSvgUrl"
      LoadSvgContent = fun _ -> missing "LoadSvgContent"
      LoadImage = fun _ -> missing "LoadImage"
      GetImageSizeForLayout = fun _ -> missing "GetImageSizeForLayout"
      LoadIframeDocument = fun _ -> missing "LoadIframeDocument"
      CanvasFrame = fun _ -> missing "CanvasFrame"
      VideoFrame = fun _ -> missing "VideoFrame" }

let install (s: Services) = services <- s

let measureTextForStyle (style: Browser.Style.Style) (text: string) : float = services.MeasureTextForStyle style text
let metricsForStyle (style: Browser.Style.Style) : ScaledMetrics = services.MetricsForStyle style
let glyphsForStyle (style: Browser.Style.Style) (text: string) : GlyphPosition[] = services.GlyphsForStyle style text
let shapeForRendering families size weight italic text x y : ShapedGlyphRun option =
    services.ShapeForRendering families size weight italic text x y
let isSvgUrl (url: string) : bool = services.IsSvgUrl url
let loadSvgContent (url: string) : Result<string, string> = services.LoadSvgContent url
let loadImage (url: string) : Result<DrawOp.ImageBitmap, string> = services.LoadImage url
let getImageSizeForLayout (url: string) : (int * int) option = services.GetImageSizeForLayout url
let loadIframeDocument (url: string) : Result<IframeDocument, string> = services.LoadIframeDocument url
let canvasFrame (node: Browser.MutableDom.NodeId) : DrawOp.ImageBitmap option = services.CanvasFrame node
let videoFrame (node: Browser.MutableDom.NodeId) : DrawOp.ImageBitmap option = services.VideoFrame node

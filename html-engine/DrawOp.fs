/// Portable 2D drawing operations (works with Canvas/SkiaSharp)
module Browser.DrawOp

type Color = { R: byte; G: byte; B: byte; A: byte }

module Color =
    let rgb r g b = { R = r; G = g; B = b; A = 255uy }
    let rgba r g b a = { R = r; G = g; B = b; A = a }
    let black = rgb 0uy 0uy 0uy
    let white = rgb 255uy 255uy 255uy
    let gray v = rgb v v v

type LineStyle =
    | Solid
    | Dashed
    | Dotted
    | Double
    | Wavy

type FillRule =
    | NonZero   // default winding rule
    | EvenOdd   // alternating fill

/// One independently filled silhouette, in the clipped element's user space.
type ClipFigure = {
    PathData: string
    Matrix: float * float * float * float * float * float
    Rule: FillRule
}

/// Filter effects for CSS filter property
type Filter =
    | FilterGrayscale of float   // 0.0 to 1.0
    | FilterSepia of float       // 0.0 to 1.0
    | FilterBrightness of float  // 0.0 = black, 1.0 = normal, 2.0 = double
    | FilterContrast of float    // 0.0 = gray, 1.0 = normal, 2.0 = double
    | FilterSaturate of float    // 0.0 = desaturated, 1.0 = normal
    | FilterInvert of float      // 0.0 = normal, 1.0 = fully inverted
    | FilterOpacity of float     // 0.0 to 1.0
    | FilterBlur of float        // blur radius in pixels
    | FilterHueRotate of float   // degrees

// Backend-specific image type (conditional compilation for pluggable backends)
#if FABLE_COMPILER
type ImageBitmap = Browser.Types.HTMLImageElement
#else
/// A decoded image as the display list names it: its size, and the host's handle for its pixels,
/// which paint never looks at (the .NET host puts the renderer's framebuffer there:
/// engine/host/ImageHandles.fs). The pixels stay on the host side of the VM boundary.
type ImageBitmap = { W: int; H: int; Pixels: obj }
#endif

type DrawOp =
    | Save
    | Restore
    | Translate of x: float * y: float
    | Rotate of degrees: float
    | Scale of x: float * y: float
    | Skew of x: float * y: float
    | ConcatMatrix of a: float * b: float * c: float * d: float * e: float * f: float  // CSS matrix(a,b,c,d,e,f)
    | SetFillColor of Color
    | SetStrokeColor of Color
    | SetLineWidth of float
    | SetStrokeCap of cap: string       // "butt", "round", "square"
    | SetStrokeJoin of join: string     // "miter", "round", "bevel"
    | SetStrokeDashArray of pattern: float list * offset: float
    | SetOpacity of float
    | SaveClip of x: float * y: float * w: float * h: float
    | SaveClipPath of pathData: string  // Clip with SVG path
    | RestoreClip
    | FillRect of x: float * y: float * w: float * h: float
    | StrokeRect of x: float * y: float * w: float * h: float
    | FillRoundRect of x: float * y: float * w: float * h: float * radius: float
    | FillRoundRectPerCorner of x: float * y: float * w: float * h: float * topLeft: float * topRight: float * bottomRight: float * bottomLeft: float
    | StrokeRoundRect of x: float * y: float * w: float * h: float * radius: float
    | DrawLine of x1: float * y1: float * x2: float * y2: float * style: LineStyle
    | FillCircle of x: float * y: float * radius: float
    | StrokeCircle of x: float * y: float * radius: float
    | FillEllipse of cx: float * cy: float * rx: float * ry: float
    | StrokeEllipse of cx: float * cy: float * rx: float * ry: float
    | FillPolygon of points: (float * float) list
    | StrokePolygon of points: (float * float) list
    | StrokePolyline of points: (float * float) list
    | FillPath of pathData: string * fillRule: FillRule  // SVG path d attribute
    | FillPathWithLinearGradient of pathData: string * fillRule: FillRule * x1: float * y1: float * x2: float * y2: float * stops: (float * Color) list * repeating: bool
    | FillPathWithRadialGradient of pathData: string * fillRule: FillRule * cx: float * cy: float * r: float * fx: float * fy: float * stops: (float * Color) list * repeating: bool
    | FillPathWithConicGradient of pathData: string * fillRule: FillRule * fromAngle: float * cx: float * cy: float * stops: (float * Color) list * repeating: bool
    | StrokePath of pathData: string
    | FillText of text: string * x: float * y: float
    /// Glyphs of one face, by the host's handle for it (Browser.Fonts), at absolute positions.
    /// `fontWeight` is the weight the face is drawn at: a variable face's outlines are those of
    /// `Fonts.weightCoordinate` (the host draws them so), the weight its advances were measured at.
    | DrawGlyphs of glyphIds: uint16[] * positions: (float * float)[] * face: int * fontSize: float * fontWeight: int * italic: bool * fallbackText: string
    | SetFont of families: string list * size: float * weight: int * italic: bool
    | DrawImage of x: float * y: float * w: float * h: float * bitmap: ImageBitmap
    | DrawImageNearest of x: float * y: float * w: float * h: float * bitmap: ImageBitmap
    /// Draw a sub-region (sx,sy,sw,sh) of the bitmap into the dest rect (dx,dy,dw,dh).
    /// Used for border-image 9-slice rendering.
    | DrawImageRegion of dx: float * dy: float * dw: float * dh: float * sx: float * sy: float * sw: float * sh: float * bitmap: ImageBitmap
    | DrawBoxShadow of x: float * y: float * w: float * h: float * offsetX: float * offsetY: float * blur: float * spread: float * color: Color * inset: bool * radius: float option
    | DrawTextShadow of text: string * x: float * y: float * offsetX: float * offsetY: float * blur: float * color: Color
    | DrawTextShadowGlyphs of glyphIds: uint16[] * positions: (float * float)[] * face: int * fontSize: float * fontWeight: int * italic: bool * offsetX: float * offsetY: float * blur: float * color: Color
    | FillLinearGradient of x: float * y: float * w: float * h: float * angle: float * stops: (float * Color) list * radius: float option * repeating: bool
    // cx/cy/r are the gradient geometry (center + outer radius, in px); radius is the box border-radius for clipping.
    | FillRadialGradient of x: float * y: float * w: float * h: float * cx: float * cy: float * r: float * stops: (float * Color) list * radius: float option * repeating: bool
    | FillConicGradient of x: float * y: float * w: float * h: float * fromAngle: float * atX: float * atY: float * stops: (float * Color) list * radius: float option * repeating: bool
    | SaveLayerWithFilters of x: float * y: float * w: float * h: float * filters: Filter list
    // SVG-specific operations
    | SaveLayerWithBlur of blurRadius: float  // feGaussianBlur
    | SaveBlendMode of mode: string
    | FillPathWithPattern of pathData: string * fillRule: FillRule * patternOps: DrawOp list * patternWidth: float * patternHeight: float
    | RestoreLayer
    | SaveClipPathUnion of ClipFigure list
    | SaveMask of maskOps: DrawOp list
    | SaveMaskLuminance of maskOps: DrawOp list
    /// Scroll-independent markers resolved on the host from viewport ScrollX/ScrollY.
    | TranslateViewportFixed
    | TranslateViewportSticky of baseX: float * baseY: float * boxW: float * boxH: float * left: float option * right: float option * top: float option * bottom: float option * cb: (float * float * float * float) option * portX: float * portY: float * portW: float * portH: float

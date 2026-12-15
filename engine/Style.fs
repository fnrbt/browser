/// CSS-like styling with computed values
module Browser.Style

open Browser.DrawOp
open Browser.BoxModel

/// CSS pixels reserved, painted and hit-tested for a classic scrollbar.
[<Literal>]
let ClassicScrollbarWidth = 15.0

// FlowRoot is block-level flow layout that establishes an independent block formatting
// context (display: flow-root); it lays out like Block but always creates a BFC.
type Display = Block | Inline | InlineBlock | Flex | InlineFlex | Grid | InlineGrid | Table | InlineTable | TableRow | TableCell | TableRowGroup | TableColumn | TableColumnGroup | TableCaption | ListItem | RunIn | FlowRoot | Contents | DisplayNone
type FlexDirection = Row | Column | RowReverse | ColumnReverse

// Flexbox container properties
type FlexWrap = NoWrap | Wrap | WrapReverse
type JustifyContent = JustifyFlexStart | JustifyFlexEnd | JustifyCenter | SpaceBetween | SpaceAround | SpaceEvenly
type AlignItems = AlignFlexStart | AlignFlexEnd | AlignCenter | AlignStretch | AlignBaseline
type AlignContent = AlignContentFlexStart | AlignContentFlexEnd | AlignContentCenter | AlignContentSpaceBetween | AlignContentSpaceAround | AlignContentSpaceEvenly | AlignContentStretch

/// A computed flex basis not yet resolved against its container's main size.
[<RequireQualifiedAccess>]
type FlexBasis =
    | Pixels of float
    | Percentage of float
    | Calculation of CssParser.CalcExpr

// Grid Layout
type GridTrackSize =
    | GridAuto
    | GridFr of float        // Fractional unit (1fr, 2fr)
    | GridPx of float        // Fixed pixel size
    | GridPercent of float   // Percentage
    | GridMinContent
    | GridMaxContent
    | GridMinMax of GridTrackSize * GridTrackSize  // minmax(min, max)
    | GridAutoFill of GridTrackSize list           // repeat(auto-fill, tracks) — expanded at layout
    | GridAutoFit of GridTrackSize list            // repeat(auto-fit, tracks) — expanded at layout

type GridAutoFlow = GridRow | GridColumn | GridRowDense | GridColumnDense

type GridPlacement = {
    Start: int option  // grid line number (1-based)
    End: int option    // grid line number or span
    Span: int option   // span N tracks
}

// CSS Positioning
type Position = Static | Relative | Absolute | Fixed | Sticky

// Overflow
type Overflow = Visible | Hidden | Scroll | Auto | Clip

let userScrollable = function
    | Some Scroll | Some Auto -> true
    | _ -> false

type ScrollbarGutter =
    | ScrollbarGutterAuto
    | ScrollbarGutterStable of bothEdges: bool

// Float Layout
type Float = FloatNone | FloatLeft | FloatRight
type Clear = ClearNone | ClearLeft | ClearRight | ClearBoth

// Visibility
type Visibility = VisibilityVisible | VisibilityHidden | VisibilityCollapse

// Table Properties
type BorderCollapse = Separate | Collapse
type BorderSpacing = {
    Horizontal: float
    Vertical: float
}
type TableLayout = TableAuto | TableFixed
/// Vertical alignment of an inline-level box. VLength is an explicit baseline
/// offset (value, unit) — positive raises, negative lowers; e.g. "-0.16em".
type VerticalAlign = Top | Middle | Bottom | Baseline | Sub | Super | TextTop | TextBottom | VLength of float * string
/// Intrinsic sizing keyword for width/height (CSS Sizing 3).
type IntrinsicSize = MinContent | MaxContent | FitContent
type EmptyCells = Show | Hide
type CaptionSide = CaptionTop | CaptionBottom

type FontWeight = Normal | Bold | Weight of int
type FontStyle = NormalStyle | Italic | Oblique

// Text decoration types
type TextDecorationLine = NoDecoration | Underline | LineThrough | Overline
type TextDecorationStyle = DecoSolid | DecoDashed | DecoDotted | DecoDouble | DecoWavy
type TextDecoration = {
    Line: TextDecorationLine
    Style: TextDecorationStyle
    Color: Color option        // None = use text color
    Thickness: float option    // None = auto (typically 1px)
}

type TextTransform = NoTransform | Uppercase | Lowercase | Capitalize
type TextOverflow = TextOverflowClip | TextOverflowEllipsis

// List style types
type ListStyleType =
    | Disc | Circle | Square | NoMarker
    | Decimal | DecimalLeadingZero
    | LowerAlpha | UpperAlpha
    | LowerRoman | UpperRoman
    | DisclosureClosed | DisclosureOpen

type ListStylePosition = Inside | Outside

// Shadow types
type BoxShadow = {
    OffsetX: float
    OffsetY: float
    BlurRadius: float
    SpreadRadius: float
    Color: Color
    Inset: bool
}

type TextShadow = {
    OffsetX: float
    OffsetY: float
    BlurRadius: float
    Color: Color
}

// CSS Transform functions
type TransformFunction =
    | Translate of x: float * y: float
    | TranslatePercent of xPct: float * yPct: float  // Percentage values (resolved at layout time against own box)
    | Rotate of degrees: float
    | Scale of x: float * y: float
    | Skew of x: float * y: float
    | Matrix of a: float * b: float * c: float * d: float * e: float * f: float
    | Translate3d of x: float * y: float * z: float
    | Scale3d of x: float * y: float * z: float
    | Perspective of d: float

type TransformOriginAxis =
    | OriginPercent of float
    | OriginPixels of float

// CSS Filter functions
type FilterFunction =
    | Grayscale of float       // 0.0 to 1.0 (100% = fully grayscale)
    | Sepia of float           // 0.0 to 1.0
    | Brightness of float      // 0.0 = black, 1.0 = normal, 2.0 = double
    | Contrast of float        // 0.0 = gray, 1.0 = normal, 2.0 = double
    | Saturate of float        // 0.0 = desaturated, 1.0 = normal, 2.0 = double
    | Invert of float          // 0.0 = normal, 1.0 = fully inverted
    | Opacity of float         // 0.0 to 1.0
    | Blur of float            // blur radius in pixels
    | HueRotate of float       // degrees

// Background properties
type BackgroundSize =
    | AutoSize
    | Cover
    | Contain
    | ExplicitSize of width: float option * height: float option

type BackgroundSizeComponent =
    | SizeAuto
    | SizePx of float
    | SizePercent of float

type BackgroundSizeValue = {
    Width: BackgroundSizeComponent
    Height: BackgroundSizeComponent
}

// Object-fit for images and replaced elements
type ObjectFit = ObjFill | ObjContain | ObjCover | ObjNone | ObjScaleDown

type BackgroundRepeat =
    | Repeat
    | RepeatX
    | RepeatY
    | NoRepeat
    | RepeatSpace
    | RepeatRound

type BackgroundPositionAxis = {
    Percent: float
    Offset: float
}

type BackgroundPositionValue = {
    X: BackgroundPositionAxis
    Y: BackgroundPositionAxis
}

type BackgroundClip =
    | ClipBorderBox     // Background extends to outer edge of border (default)
    | ClipPaddingBox    // Background extends to outer edge of padding
    | ClipContentBox    // Background is clipped to content box
    | ClipText          // Background is clipped to foreground text glyphs

type BackgroundAttachment =
    | AttachScroll      // Background scrolls with content (default)
    | AttachFixed       // Background fixed relative to viewport
    | AttachLocal       // Background scrolls with element's contents

// CSS Gradients
type GradientColorStop = {
    Color: Color
    Position: float option    // 0.0 to 1.0, None means auto
    PositionPx: float option  // length stop, resolved against the gradient line at paint
    InterpolationHint: float option  // bare percentage midpoint after this stop
}

type GradientDirection =
    | ToTop
    | ToBottom
    | ToLeft
    | ToRight
    | ToTopLeft
    | ToTopRight
    | ToBottomLeft
    | ToBottomRight
    | Angle of float  // degrees, 0 = to top, 90 = to right

type RadialShape =
    | Circle
    | Ellipse

type RadialSize =
    | ClosestSide
    | FarthestSide
    | ClosestCorner
    | FarthestCorner

type Gradient =
    | LinearGradient of direction: GradientDirection * stops: GradientColorStop list * repeating: bool
    // position is (atX%, atY%) of the box; radiusPx, when set, is an explicit
    // gradient extent in px (from a length color-stop or explicit size length).
    | RadialGradient of shape: RadialShape * size: RadialSize * position: (float * float) option * radiusPx: float option * stops: GradientColorStop list * repeating: bool
    | ConicGradient of fromAngle: float * atX: float * atY: float * stops: GradientColorStop list * repeating: bool

type BackgroundLayer =
    | BackgroundUrl of string
    | BackgroundGradient of Gradient

// CSS Transitions
type TransitionTiming =
    | Linear
    | Ease
    | EaseIn
    | EaseOut
    | EaseInOut
    | CubicBezier of p1x: float * p1y: float * p2x: float * p2y: float

type Transition = {
    Property: string  // "all", "opacity", "background-color", "width", etc.
    Duration: float   // milliseconds
    Timing: TransitionTiming
    Delay: float      // milliseconds
}

// CSS Animations
type AnimationDirection =
    | AnimationNormal
    | AnimationReverse
    | AnimationAlternate
    | AnimationAlternateReverse

type AnimationFillMode =
    | AnimationNone
    | AnimationForwards
    | AnimationBackwards
    | AnimationBoth

type AnimationPlayState =
    | AnimationRunning
    | AnimationPaused

// Scroll-driven animations: animation-timeline / animation-range.
type TimelineAxis = AxisBlock | AxisInline | AxisX | AxisY
type TimelineScroller = ScrollerNearest | ScrollerRoot | ScrollerSelf
type AnimationTimeline =
    | TimelineAuto                                       // default: document/time timeline
    | TimelineNone
    | TimelineScroll of TimelineScroller * TimelineAxis  // scroll(<scroller> <axis>)
    | TimelineView of TimelineAxis                       // view(<axis>) — element's progress through scrollport
    | TimelineNamed of string                            // a named scroll/view timeline
// A single endpoint of animation-range (resolved against the scroll range later).
type RangeBound =
    | RangeNormal
    | RangeLengthPx of float
    | RangePercent of float

type Animation = {
    Name: string
    Duration: float   // milliseconds
    Timing: TransitionTiming
    Delay: float      // milliseconds
    IterationCount: float option  // None = infinite
    Direction: AnimationDirection
    FillMode: AnimationFillMode
    PlayState: AnimationPlayState
    Timeline: AnimationTimeline
    RangeStart: RangeBound
    RangeEnd: RangeBound
}

// Pseudo-element content
type ContentValue =
    | ContentNone
    | ContentNormal
    | ContentString of string
    | ContentAttr of string        // attr(href)
    | ContentCounter of string     // counter(item-number)
    | ContentOpenQuote             // open-quote
    | ContentCloseQuote            // close-quote
    | ContentUrl of string         // url(image.png)
    | ContentMultiple of ContentValue list

type Style = {
    Display: Display
    Width: float option
    WidthKeyword: IntrinsicSize option   // width: min/max/fit-content (when set, Width is None)
    MinWidthKeyword: IntrinsicSize option
    MaxWidthKeyword: IntrinsicSize option
    Height: float option
    HeightKeyword: IntrinsicSize option  // height: min/max/fit-content (when set, Height is None)
    BoxModel: BoxModel.BoxModel
    Color: Color
    BackgroundColor: Color option
    BackgroundImage: string option       // first (top) raster layer, back-compat
    BackgroundImages: string list        // all raster image layers, source order (first paints on top)
    BackgroundLayers: BackgroundLayer list // all url/gradient layers, source order (first paints on top)
    // border-image (Backgrounds §6): URL or gradient source plus slice/width/outset/repeat
    // resolved at paint (9-slice). None source ⇒ no border image.
    BorderImageSource: string option
    BorderImageGradient: Gradient option
    BorderImageSlice: string option
    BorderImageWidth: string option
    BorderImageOutset: string option
    BorderImageRepeat: string option
    // Background gradient layers, in CSS source order (first layer paints on top).
    BackgroundGradients: Gradient list
    BackgroundSize: BackgroundSize option
    BackgroundSizes: BackgroundSize list         // per-layer sizes, source order
    BackgroundSizeValue: BackgroundSizeValue option
    BackgroundSizeValues: BackgroundSizeValue list
    BackgroundPosition: (float * float) option  // (x%, y%) — first layer, back-compat
    BackgroundPositions: (float * float) list    // per-layer positions, source order
    BackgroundPositionValue: BackgroundPositionValue option
    BackgroundPositionValues: BackgroundPositionValue list
    BackgroundRepeat: BackgroundRepeat option
    BackgroundRepeats: BackgroundRepeat list     // per-layer repeats, source order
    BackgroundClip: BackgroundClip option
    BackgroundClips: BackgroundClip list         // per-layer clips, source order
    /// background-origin: the positioning area for background-position/size.
    /// Reuses the BackgroundClip box values; None defaults to padding-box (per spec),
    /// unlike clip which defaults to border-box.
    BackgroundOrigin: BackgroundClip option
    BackgroundOrigins: BackgroundClip list       // per-layer origins, source order
    BackgroundAttachment: BackgroundAttachment option
    BorderRadius: float option
    BorderTopLeftRadius: float option
    BorderTopRightRadius: float option
    BorderBottomLeftRadius: float option
    BorderBottomRightRadius: float option
    // Vertical (y) radii for elliptical corners (the part after `/`). None = circular (= x radius).
    BorderRadiusY: float option
    BorderTopLeftRadiusY: float option
    BorderTopRightRadiusY: float option
    BorderBottomLeftRadiusY: float option
    BorderBottomRightRadiusY: float option
    // Unresolved percentage components, in top-left, top-right, bottom-right, bottom-left order.
    BorderRadiusPercentages:
        struct (struct (float voption * float voption) * struct (float voption * float voption) *
                struct (float voption * float voption) * struct (float voption * float voption)) option
    FontSize: float
    FontFamily: string list  // Fallback chain: ["Helvetica", "Arial", "sans-serif"]
    FontWeight: FontWeight
    FontStyle: FontStyle
    LineHeight: float option
    TextAlign: string option
    TextAlignLast: string option     // Alignment of last line (auto, left, center, right, justify)
    TextIndent: float option
    TextOverflow: TextOverflow option
    WhiteSpace: string option
    WordBreak: string option         // normal, break-all, keep-all, break-word
    OverflowWrap: string option      // normal, break-word, anywhere
    TextDecoration: TextDecoration
    TextTransform: TextTransform
    LetterSpacing: float option
    WordSpacing: float option

    // Flexbox container properties
    FlexDirection: FlexDirection option
    FlexWrap: FlexWrap option
    JustifyContent: JustifyContent option
    AlignItems: AlignItems option
    // Grid inline-axis item alignment (reuses the AlignItems enum). Default stretch.
    JustifyItems: AlignItems option
    AlignContent: AlignContent option
    Gap: float option
    RowGap: float option
    ColumnGap: float option

    // Flexbox item properties
    FlexGrow: float option
    FlexShrink: float option
    FlexBasis: FlexBasis option
    AlignSelf: AlignItems option
    JustifySelf: AlignItems option
    Order: int option

    // Grid container properties
    GridTemplateColumns: GridTrackSize list option
    GridTemplateRows: GridTrackSize list option
    GridAutoFlow: GridAutoFlow option
    GridAutoRows: GridTrackSize option
    GridAutoColumns: GridTrackSize option

    // Grid item properties
    GridColumn: GridPlacement option
    GridRow: GridPlacement option

    // Grid template areas
    GridTemplateAreas: Map<string, int * int * int * int> option  // name -> (rowStart, colStart, rowEnd, colEnd)
    GridArea: string option
    // Named lines of a grid container ([content-start] ...): name -> 1-based line number
    GridColumnLineNames: Map<string, int>
    GridRowLineNames: Map<string, int>
    // A grid item's placement given by line names (grid-column: content; grid-row: a / b)
    GridColumnStartName: string option
    GridColumnEndName: string option
    GridRowStartName: string option
    GridRowEndName: string option

    // Subgrid: inherit parent grid tracks instead of defining own
    SubgridColumns: bool
    SubgridRows: bool

    // Multi-column layout
    ColumnCount: int option
    ColumnWidth: float option
    ColumnRuleWidth: float option
    ColumnRuleStyle: string option
    ColumnRuleColor: Color option

    // Container queries
    ContainerType: string option   // "inline-size", "size", "normal"
    ContainerName: string option

    // CSS Positioning
    Position: Position
    Top: float option
    Right: float option
    Bottom: float option
    Left: float option
    ZIndex: int option

    // Overflow
    OverflowX: Overflow option
    OverflowY: Overflow option
    ScrollbarWidth: float
    ScrollbarGutter: ScrollbarGutter option
    ScrollbarColor: (Color * Color) option
    OverflowClipMargin: float option
    OverflowClipBox: BackgroundClip option
    ClipRect: BoxModel.Sides<float option> option

    // Float Layout
    Float: Float
    Clear: Clear

    // Visual Effects
    BoxShadow: BoxShadow list option
    TextShadow: TextShadow list option
    Opacity: float option
    Visibility: Visibility option

    // CSS Transforms
    Transform: TransformFunction list option
    TransformOrigin: (TransformOriginAxis * TransformOriginAxis) option
    Filter: FilterFunction list option
    BackdropFilter: FilterFunction list option
    MixBlendMode: string option
    /// The color a ::placeholder rule gives an input's or textarea's placeholder text (None: the
    /// UA's dark gray). Set by layout for a control with a placeholder, not by valueToStyle.
    PlaceholderColor: Color option

    // CSS Transitions
    Transition: Transition list option

    // CSS Animations
    Animation: Animation list option

    // Pseudo-element content
    Content: ContentValue option

    // Table Properties
    BorderCollapse: BorderCollapse option
    BorderSpacing: BorderSpacing option
    TableLayout: TableLayout option
    VerticalAlign: VerticalAlign option
    EmptyCells: EmptyCells option
    CaptionSide: CaptionSide option

    // Outline (doesn't affect layout, rendered outside border)
    OutlineWidth: float option
    OutlineStyle: string option      // none, solid, dashed, dotted, double
    OutlineColor: Color option
    OutlineOffset: float option      // distance from border edge

    // List styles
    ListStyleType: ListStyleType option
    ListStylePosition: ListStylePosition option

    // Image/replaced element properties
    ObjectFit: ObjectFit option
    ObjectPosition: (float * float) option  // (x%, y%) position within object-fit container
    AspectRatio: (float * float) option  // width / height ratio

    // Cursor
    Cursor: string option

    // Resize
    Resize: string option              // none, both, horizontal, vertical

    // Text
    TabSize: int option                // Number of spaces for tab character

    // User interaction
    UserSelect: string option          // auto, text, none, all
    PointerEvents: string option       // auto, none

    // Input styling
    CaretColor: Color option           // Color of text cursor
    AccentColor: Color option          // Color for form control accents

    // Touch & scroll
    TouchAction: string option         // auto, none, pan-x, pan-y, manipulation
    ScrollBehavior: string option      // auto, smooth
    OverscrollBehavior: string option  // auto, contain, none

    // Text & content
    Hyphens: string option             // none, manual, auto
    Orphans: int option                // Minimum lines at bottom of page
    Widows: int option                 // Minimum lines at top of page
    Quotes: string option              // Quote characters
    ContentVisibility: string option   // visible, auto, hidden

    // Writing & direction
    Direction: string option           // ltr, rtl
    WritingMode: string option         // horizontal-tb, vertical-rl, vertical-lr
    TextOrientation: string option     // mixed, upright, sideways
    UnicodeBidi: string option         // normal, embed, isolate, bidi-override
    Isolation: string option           // auto, isolate

    // Performance & rendering hints
    WillChange: string option          // auto, scroll-position, contents, or property names
    BackfaceVisibility: string option  // visible, hidden (for 3D transforms)

    // Theming
    ColorScheme: string option         // light, dark, light dark
    Appearance: string option          // none, auto (for form control styling)
}

let transformOrigin (style: Style) width height =
    let resolve size = function
        | OriginPercent percent -> size * percent / 100.0
        | OriginPixels pixels -> pixels
    match style.TransformOrigin with
    | Some (x, y) -> resolve width x, resolve height y
    | None -> width * 0.5, height * 0.5

// CSS2 rect() offsets are all measured from the top-left border edge.
let positionedClip (style: Style) width height =
    match style.Position, style.ClipRect with
    | (Absolute | Fixed), Some rect ->
        ValueSome (struct (defaultArg rect.Left 0.0, defaultArg rect.Top 0.0,
                           defaultArg rect.Right width, defaultArg rect.Bottom height))
    | _ -> ValueNone

let insidePositionedClip style width height x y =
    match positionedClip style width height with
    | ValueSome (struct (l,t,r,b)) -> x >= l && x < r && y >= t && y < b
    | ValueNone -> true

module Style =
    let defaults = {
        Display = Block
        Width = None
        WidthKeyword = None
        MinWidthKeyword = None
        MaxWidthKeyword = None
        Height = None
        HeightKeyword = None
        BoxModel = BoxModel.BoxModel.defaults
        Color = Color.black
        BackgroundColor = None
        BackgroundImage = None
        BorderImageSource = None
        BorderImageGradient = None
        BorderImageSlice = None
        BorderImageWidth = None
        BorderImageOutset = None
        BorderImageRepeat = None
        BackgroundImages = []
        BackgroundLayers = []
        BackgroundGradients = []
        BackgroundSize = None
        BackgroundSizes = []
        BackgroundSizeValue = None
        BackgroundSizeValues = []
        BackgroundPosition = None
        BackgroundPositions = []
        BackgroundPositionValue = None
        BackgroundPositionValues = []
        BackgroundRepeat = None
        BackgroundRepeats = []
        BackgroundClip = None
        BackgroundClips = []
        BackgroundOrigin = None
        BackgroundOrigins = []
        BackgroundAttachment = None
        BorderRadius = None
        BorderTopLeftRadius = None
        BorderTopRightRadius = None
        BorderBottomLeftRadius = None
        BorderBottomRightRadius = None
        BorderRadiusY = None
        BorderTopLeftRadiusY = None
        BorderTopRightRadiusY = None
        BorderBottomLeftRadiusY = None
        BorderBottomRightRadiusY = None
        BorderRadiusPercentages = None
        FontSize = 16.0
        FontFamily = ["sans-serif"]  // Default fallback chain
        FontWeight = Normal
        FontStyle = NormalStyle
        LineHeight = None
        TextAlign = None
        TextAlignLast = None
        TextIndent = None
        TextOverflow = None
        WhiteSpace = None
        WordBreak = None
        OverflowWrap = None
        TextDecoration = { Line = NoDecoration; Style = DecoSolid; Color = None; Thickness = None }
        TextTransform = NoTransform
        LetterSpacing = None
        WordSpacing = None
        FlexDirection = None
        FlexWrap = None
        JustifyContent = None
        AlignItems = None
        JustifyItems = None
        AlignContent = None
        Gap = None
        RowGap = None
        ColumnGap = None
        FlexGrow = None
        FlexShrink = None
        FlexBasis = None
        JustifySelf = None
        AlignSelf = None
        Order = None
        GridTemplateColumns = None
        GridTemplateRows = None
        GridAutoFlow = None
        GridAutoRows = None
        GridAutoColumns = None
        GridColumn = None
        GridRow = None
        GridTemplateAreas = None
        GridArea = None
        GridColumnLineNames = Map.empty
        GridRowLineNames = Map.empty
        GridColumnStartName = None
        GridColumnEndName = None
        GridRowStartName = None
        GridRowEndName = None
        SubgridColumns = false
        SubgridRows = false
        ColumnCount = None
        ColumnWidth = None
        ColumnRuleWidth = None
        ColumnRuleStyle = None
        ColumnRuleColor = None
        ContainerType = None
        ContainerName = None
        Position = Static
        Top = None
        Right = None
        Bottom = None
        Left = None
        ZIndex = None
        OverflowX = None
        OverflowY = None
        ScrollbarWidth = ClassicScrollbarWidth
        ScrollbarGutter = None
        ScrollbarColor = None
        OverflowClipMargin = None
        OverflowClipBox = None
        ClipRect = None
        Float = FloatNone
        Clear = ClearNone
        BoxShadow = None
        TextShadow = None
        Opacity = None
        Visibility = None
        Transform = None
        TransformOrigin = None
        Filter = None
        BackdropFilter = None
        MixBlendMode = None
        PlaceholderColor = None
        Transition = None
        Animation = None
        Content = None
        BorderCollapse = None
        BorderSpacing = None
        TableLayout = None
        VerticalAlign = None
        EmptyCells = None
        CaptionSide = None
        OutlineWidth = None
        OutlineStyle = None
        OutlineColor = None
        OutlineOffset = None
        ListStyleType = None
        ListStylePosition = None
        ObjectFit = None
        ObjectPosition = None
        AspectRatio = None
        Cursor = None
        Resize = None
        TabSize = None
        UserSelect = None
        PointerEvents = None
        CaretColor = None
        AccentColor = None
        TouchAction = None
        ScrollBehavior = None
        OverscrollBehavior = None
        Hyphens = None
        Orphans = None
        Widows = None
        Quotes = None
        ContentVisibility = None
        Direction = None
        WritingMode = None
        TextOrientation = None
        UnicodeBidi = None
        Isolation = None
        WillChange = None
        BackfaceVisibility = None
        ColorScheme = None
        Appearance = None
    }

    /// Parse style from element attributes (legacy inline style support)
    let fromAttrs (attrs: (string * string) list) (parent: Style) =
        let get key = attrs |> List.tryPick (fun (k, v) -> if k = key then Some v else None)
        let parseFloat (s: string) = match System.Double.TryParse(s) with | (true, v) -> Some v | _ -> None

        let style : Style = parent
        let style = match get "display" with
                    | Some "block" -> { style with Display = Block }
                    | Some "inline" -> { style with Display = Inline }
                    | Some "inline-block" -> { style with Display = InlineBlock }
                    | Some "flex" -> { style with Display = Flex; FlexDirection = Some Row }
                    | Some "inline-grid" -> { style with Display = InlineGrid }
                    | Some "inline grid" -> { style with Display = InlineGrid }
                    | Some "inline-table" -> { style with Display = InlineTable }
                    | Some "inline table" -> { style with Display = InlineTable }
                    | Some "table" -> { style with Display = Table }
                    | Some "run-in" -> { style with Display = RunIn }
                    | Some "contents" -> { style with Display = Contents }
                    | _ -> style
        let style = match get "width" |> Option.bind parseFloat with
                    | Some w -> { style with Width = Some w }
                    | None -> style
        let style = match get "height" |> Option.bind parseFloat with
                    | Some h -> { style with Height = Some h }
                    | None -> style

        let style = match get "padding" |> Option.bind parseFloat with
                    | Some p -> { style with BoxModel = { style.BoxModel with Padding = BoxModel.Sides.uniform p } }
                    | None -> style
        let style = match get "margin" |> Option.bind parseFloat with
                    | Some m -> { style with BoxModel = { style.BoxModel with Margin = BoxModel.Sides.uniform m } }
                    | None -> style

        let style = match get "font-size" |> Option.bind parseFloat with
                    | Some fs -> { style with FontSize = fs }
                    | None -> style
        let style = match get "background" with
                    | Some "gray" -> { style with BackgroundColor = Some (Color.gray 200uy) }
                    | Some "white" -> { style with BackgroundColor = Some Color.white }
                    | _ -> style
        style

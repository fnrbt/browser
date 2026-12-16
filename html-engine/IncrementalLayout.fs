/// Incremental layout engine: caches layout by node ID, skips clean subtrees
module Browser.IncrementalLayout

open System
open System.Diagnostics
open Browser.MutableDom
open Browser.Style
open Browser.DrawOp
open Browser.TextLayout
open Browser.CssParser
open Browser.Cascade
open Browser.Units
open Browser.BoxModel

/// The intrinsic size (width, height) of an image, once the host has delivered it
/// (ResourceStore); looking it up requests the image.
let private imageSizeOf (url: string) : (int * int) option = ResourceStore.imageSize url

/// A subgrid shares a run of its parent's tracks. Nested grids measured during
/// the same pass must not consume the tracks meant for the direct child.
type private SubgridAxis = {
    Owner: NodeId
    Tracks: float[]
    First: int
    Span: int
    Gutter: float
}
let mutable private parentGridColumns: SubgridAxis option = None
let mutable private parentGridRows: SubgridAxis option = None
/// Container query context: list of ancestor containers (nearest first)
let mutable private containerStack: Cascade.ContainerInfo list = []
/// A collapsible space in the sense of CSS Text 4.1: space, tab, line feed, carriage return, form
/// feed. Not U+00A0 (Char.IsWhiteSpace is true for it): Wikipedia's dates are
/// 23<span>&nbsp;</span>July, and each lone no-break space got a collapsible space drawn on both
/// sides of it ("23  July  2009").
/// A select's display size (its size attribute, when a positive integer).
let listBoxSize (attrs: Map<string, string>) : int option =
    match attrs.TryFind "size" with
    | Some v ->
        let v = v.Trim()
        let mutable n = 0
        let mutable ok = v.Length > 0 && v.Length < 7
        for c in v do
            if c >= '0' && c <= '9' then n <- n * 10 + int c - int '0' else ok <- false
        if ok && n > 0 then Some n else None
    | None -> None

/// Whether a select renders as a list box (HTML §15.5.15): multiple, or a display size above 1.
let isListBoxSelect (attrs: Map<string, string>) =
    attrs.ContainsKey "multiple" || (match listBoxSize attrs with Some n -> n > 1 | None -> false)

/// The height of one row of a list box.
let listBoxRowHeight (fontSize: float) = System.Math.Ceiling(fontSize * 1.25)

let private isCollapsibleSpace (c: char) =
    c = ' ' || c = '\t' || c = '\n' || c = '\r' || c = '\012'

let private queryContainerWidth () =
    containerStack
    |> List.tryFind (fun c -> c.ContainerType = "inline-size" || c.ContainerType = "size")
    |> Option.map (fun c -> c.Width)
let private queryContainerHeight () =
    containerStack
    |> List.tryFind (fun c -> c.ContainerType = "size")
    |> Option.map (fun c -> c.Height)
/// Animation/transition style overrides: applied during layout for layout-affecting properties
let mutable private animStyleOverrides: Map<MutableDom.NodeId, Style.Style> = Map.empty
let setAnimStyleOverrides (s: Map<MutableDom.NodeId, Style.Style>) = animStyleOverrides <- s
/// Set once per layout root: does the document's CSS use `display: contents`? When
/// false (the overwhelming common case) the child-hoist is skipped entirely.
let mutable private docUsesDisplayContents = false

let private envFlag name =
    match Environment.GetEnvironmentVariable(name) with
    | "1"
    | "true"
    | "True"
    | "TRUE" -> true
    | _ -> false

let private elapsedTicks startTicks =
    Stopwatch.GetTimestamp() - startTicks

let private ticksToMs ticks =
    int64 ((float ticks * 1000.0) / float Stopwatch.Frequency)

/// One preparation per source string and its most recently used typography during a layout.
/// Retain line positions only when neither breaking nor alignment reads the available width.
type PreparedSegments = {
    Style: Style.Style
    Fonts: Browser.Fonts.Store
    Generation: int
    HasHardNewline: bool
    Segments: MeasuredSegment list
    mutable UnwrappedLeft: (float option * TextLayout.TextLine list) option
    mutable NormalSingleLineLeft: (float option * float * TextLayout.TextLine list) option
    mutable LastLayout: (float * TextAlign * TextAlign * WhiteSpace * float option * WordBreak * OverflowWrap * bool * TextLayout.TextLine list) option
}
type TextPreparationCache = System.Collections.Generic.Dictionary<string, PreparedSegments>

let createTextPreparationCache () : TextPreparationCache =
    System.Collections.Generic.Dictionary<string, PreparedSegments>()

let mutable private segmentMemo : TextPreparationCache option = None

let withTextPreparationCache (cache: TextPreparationCache) run =
    let previous = segmentMemo
    segmentMemo <- Some cache
    try run ()
    finally segmentMemo <- previous

let withTextPreparation run =
    withTextPreparationCache (createTextPreparationCache ()) run

let private sameMeasurementStyle (a: Style.Style) (b: Style.Style) =
    obj.ReferenceEquals(a,b) ||
    (a.FontSize = b.FontSize && a.FontWeight = b.FontWeight && a.FontStyle = b.FontStyle &&
     a.FontFamily = b.FontFamily && a.LetterSpacing = b.LetterSpacing && a.LineHeight = b.LineHeight &&
     a.TextTransform = b.TextTransform && a.TabSize = b.TabSize &&
     a.WhiteSpace = b.WhiteSpace && a.WordBreak = b.WordBreak)

let private prepareSegments (style: Style.Style) text whiteSpace wordBreak =
    let transformed = applyTextTransform text style.TextTransform
    let layoutText =
        match whiteSpace with
        | Pre | PreWrap | BreakSpaces -> expandTabs style.TabSize transformed
        | _ -> transformed
    breakWordsWithBreak layoutText whiteSpace wordBreak |> List.map (measureSegment style)

/// Text lines are prepared by layout, including standalone text and pseudo boxes.
let private textLines (style: Style.Style) (text: string) (availWidth: float) : TextLayout.TextLine list =
    let whiteSpace = parseWhiteSpace style.WhiteSpace
    let isRtl = (style.Direction = Some "rtl")
    let textAlign = parseTextAlignDir style.TextAlign isRtl
    let textAlignLast =
        parseTextAlignLastDir style.TextAlignLast isRtl
        |> Option.defaultValue (if textAlign = Justify then Left else textAlign)
    let wordBreak = parseWordBreak style.WordBreak
    let overflowWrap = parseOverflowWrap style.OverflowWrap
    let layout segments =
        let defaultHeight = style.FontSize * (style.LineHeight |> Option.defaultValue 1.15)
        layoutSegmentsWithBreak segments availWidth textAlign whiteSpace style.WordSpacing defaultHeight wordBreak overflowWrap (Some style)
    match segmentMemo with
    | Some memo when not (TextMetrics.hasCustomMeasurer ()) ->
        let fonts = Fonts.installed ()
        let entry =
            match memo.TryGetValue text with
            | true, e when obj.ReferenceEquals(e.Fonts, fonts) && e.Generation = fonts.Generation &&
                           sameMeasurementStyle e.Style style -> e
            | _ ->
                if memo.Count >= 4096 then memo.Clear()
                let hasNewline = text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0
                let e = { Style = style; Fonts = fonts; Generation = fonts.Generation
                          HasHardNewline = hasNewline
                          Segments = prepareSegments style text whiteSpace wordBreak
                          UnwrappedLeft = None
                          NormalSingleLineLeft = None
                          LastLayout = None }
                memo.[text] <- e
                e
        let computeAndCache () =
            match entry.LastLayout with
            | Some (w, ta, tal, ws, wsp, wb, ow, rtl, lines)
                when w = availWidth && ta = textAlign && tal = textAlignLast && ws = whiteSpace
                     && wsp = style.WordSpacing && wb = wordBreak && ow = overflowWrap && rtl = isRtl ->
                lines
            | _ ->
                let lines = layout entry.Segments
                entry.LastLayout <- Some (availWidth, textAlign, textAlignLast, whiteSpace, style.WordSpacing, wordBreak, overflowWrap, isRtl, lines)
                if whiteSpace = Normal && textAlign = Left && textAlignLast = Left && not isRtl && not entry.HasHardNewline then
                    match lines with
                    | [] -> entry.NormalSingleLineLeft <- Some (style.WordSpacing, 0.0, lines)
                    | [ single ] when single.Width <= availWidth + TextLayout.lineFitTolerance ->
                        entry.NormalSingleLineLeft <- Some (style.WordSpacing, single.Width, lines)
                    | _ -> ()
                lines
        // Pre and nowrap break only on hard newlines. Both ordinary and final
        // lines must start at the left edge: even a single centered word moves on resize.
        if (whiteSpace = Pre || whiteSpace = Nowrap) && textAlign = Left && textAlignLast = Left then
            match entry.UnwrappedLeft with
            | Some (spacing, lines) when spacing = style.WordSpacing -> lines
            | _ ->
                let lines = layout entry.Segments
                entry.UnwrappedLeft <- Some (style.WordSpacing, lines)
                lines
        elif whiteSpace = Normal && textAlign = Left && textAlignLast = Left && not isRtl && not entry.HasHardNewline then
            match entry.NormalSingleLineLeft with
            | Some (spacing, minWidth, lines) when spacing = style.WordSpacing && minWidth <= availWidth + TextLayout.lineFitTolerance -> lines
            | _ -> computeAndCache ()
        else computeAndCache ()
    | _ -> layout (prepareSegments style text whiteSpace wordBreak)

let private textLineSize (lines: TextLayout.TextLine list) : float * float =
    let mutable width = 0.0
    let mutable height = 0.0
    for line in lines do
        width <- max width line.Width
        height <- height + line.Height
    width, height

/// Rebase the positions produced by the single line breaker from its wrap
/// constraint to the box's final inline size, without breaking or measuring
/// words again. For justified lines the difference is distributed over the
/// existing positive inter-word gaps; the last line uses text-align-last.
let private rebaseTextLines (style: Style.Style) (sourceWidth: float) (targetWidth: float)
                            (lines: TextLayout.TextLine list) =
    let align = parseTextAlignDir style.TextAlign (style.Direction = Some "rtl")
    let lastAlign = parseTextAlignLastDir style.TextAlignLast (style.Direction = Some "rtl")
    if targetWidth = sourceWidth || (align = Left && (lastAlign.IsNone || lastAlign = Some Left)) then lines
    else
        let lastIndex = lines.Length - 1
        lines |> List.mapi (fun i line ->
            let effectiveAlign =
                if i = lastIndex then lastAlign |> Option.defaultValue (if align = Justify then Left else align)
                else align
            match effectiveAlign with
            | Center | Right ->
                let shift = if effectiveAlign = Center then (targetWidth - sourceWidth) / 2.0 else targetWidth - sourceWidth
                if shift = 0.0 then line
                else { line with Words = line.Words |> List.map (fun (word, x) -> word, x + shift) }
            | Justify ->
                let mutable previousEnd = 0.0
                let mutable seen = false
                let mutable gaps = 0
                for (word, x) in line.Words do
                    if seen && x > previousEnd + 0.01 then gaps <- gaps + 1
                    previousEnd <- x + word.Width
                    seen <- true
                if gaps = 0 then line
                else
                    let changePerGap = (targetWidth - sourceWidth) / float gaps
                    previousEnd <- 0.0
                    seen <- false
                    let mutable shift = 0.0
                    let words = line.Words |> List.map (fun (word, x) ->
                        if seen && x > previousEnd + 0.01 then shift <- shift + changePerGap
                        previousEnd <- x + word.Width
                        seen <- true
                        word, x + shift)
                    { line with Words = words }
            | Left -> line)

let private preparedTextLines (style: Style.Style) (text: string) (availWidth: float) =
    let lines = textLines style text availWidth
    let width, height = textLineSize lines
    rebaseTextLines style availWidth width lines, width, height

/// Measure text and return (width, height)
let measureText (style: Style.Style) (text: string) (availWidth: float) : float * float =
    textLines style text availWidth |> textLineSize

let private inlineSpaceAdvance (style: Style.Style) : float =
    let measured = Browser.TextMetrics.measureTextForStyle style " "
    let baseAdvance = if measured > 0.0 then measured else style.FontSize * 0.25
    baseAdvance + (style.WordSpacing |> Option.defaultValue 0.0)

/// Containing block for absolute/fixed positioning
type ContainingBlock = {
    X: float       // Absolute X position
    Y: float       // Absolute Y position
    Width: float   // Content width
    Height: float  // Content height
}

module ContainingBlock =
    let viewport w h = { X = 0.0; Y = 0.0; Width = w; Height = h }

/// Paint provenance is explicit: a positioned fragment needs no second line break,
/// while a standalone text box carries the lines measured by layout.
type TextPaintLayout =
    | PositionedText
    | MeasuredText of lines: TextLayout.TextLine list * wrapWidth: float
    | NoText

/// For manually produced text boxes, prepare paint lines without asking Paint
/// to run line layout. Their zero-width SVG fallback used to paint unwrapped.
let paintLinesForText (style: Style.Style) (text: string) (width: float) : TextPaintLayout =
    let measuredStyle = if width = 0.0 then { style with WhiteSpace = Some "nowrap" } else style
    MeasuredText (textLines measuredStyle text width, width)

/// Layout result for a mutable node
type MLayoutBox = {
    nodeId: NodeId
    tag: string             // Element tag or "text"
    text: string option     // Content (for text nodes)
    attrs: Map<string, string>  // Element attributes (for img src, etc.)
    computed: Map<string, Value>
    style: Style.Style
    x: float
    y: float
    width: float
    height: float
    children: MLayoutBox list
    textPaint: TextPaintLayout
    recomputed: bool        // True if freshly computed this frame (not cache hit)
}

/// Back-to-front sibling order for both painting and pointer targeting.
let childStackLayer (parent: MLayoutBox) (child: MLayoutBox) =
    let applies =
        child.style.Position <> Style.Static ||
        (child.style.ZIndex.IsSome &&
         (match parent.style.Display with
          | Style.Flex | Style.InlineFlex | Style.Grid | Style.InlineGrid -> true
          | _ -> false))
    if not applies then struct (0, 0)
    else
        match child.style.ZIndex with
        | Some z when z < 0 -> struct (-1, z)
        | Some z when z > 0 -> struct (2, z)
        | _ -> struct (1, 0)

type StackedChild = {
    Box: MLayoutBox
    ParentTag: string
    SourceIndex: int
    OffsetX: float
    OffsetY: float
}

type StackingPlan = System.Collections.Generic.Dictionary<obj, StackedChild list>

let private stackFence (parent: MLayoutBox) (box: MLayoutBox) =
    let style = box.style
    let layer = childStackLayer parent box
    let clips = function None | Some Visible -> false | _ -> true
    // Effects establish a stacking context, or need their full subtree in the
    // same paint group so its clip and scroll state remain in force.
    (style.ZIndex.IsSome && layer <> struct (0, 0))
    || style.Position = Fixed || style.Position = Sticky
    || (style.Opacity |> Option.exists (fun opacity -> opacity < 1.0))
    || style.Transform.IsSome || style.Filter.IsSome || style.BackdropFilter.IsSome
    || style.MixBlendMode.IsSome || style.Isolation = Some "isolate"
    || style.ClipRect.IsSome || clips style.OverflowX || clips style.OverflowY
    || Map.containsKey "contain" box.computed || Map.containsKey "clip-path" box.computed
    || Map.containsKey "mask" box.computed || Map.containsKey "mask-image" box.computed
    || Map.containsKey "-webkit-mask" box.computed || Map.containsKey "-webkit-mask-image" box.computed

let private stacksAcrossAncestors parent (box: MLayoutBox) =
    let struct (_, z) = childStackLayer parent box
    z <> 0 && box.style.Display <> ListItem && box.style.Display <> DisplayNone

/// Explicit nonzero stacking contexts belong to the nearest enclosing paint group,
/// not the nearest positioned ancestor. Retain the physical tree for geometry and
/// DOM queries; record only the affected child lists, using offsets across the
/// transparent ancestors that a layer passes through.
let stackingPlan (root: MLayoutBox) : StackingPlan =
    let plan = StackingPlan(HashIdentity.Reference)
    let entry (parent: MLayoutBox) index x y child =
        { Box = child; ParentTag = parent.tag; SourceIndex = index; OffsetX = x; OffsetY = y }
    let semanticGroup (box: MLayoutBox) =
        box.tag = "svg" || box.tag = "math" || box.tag = "ruby" || box.style.Display = DisplayNone
    let rec scope (root: MLayoutBox) =
        if not root.children.IsEmpty && not (semanticGroup root) then
            let mutable lifted: ResizeArray<struct (int * int) * int * int * StackedChild> option = None
            let rec walk (parent: MLayoutBox) isRoot branch x y =
                let mutable removed = false
                let mutable index = 0
                for child in parent.children do
                    if stacksAcrossAncestors parent child then
                        scope child
                        if not isRoot then
                            let children =
                                match lifted with
                                | Some existing -> existing
                                | None ->
                                    let created = ResizeArray()
                                    lifted <- Some created
                                    created
                            children.Add(childStackLayer parent child, branch, children.Count + 1, entry parent index x y child)
                            removed <- true
                    elif not child.children.IsEmpty && not (semanticGroup child) then
                        if stackFence parent child then scope child
                        else walk child false (if isRoot then index else branch) (x + child.x) (y + child.y)
                    index <- index + 1
                if removed then
                    plan.[box parent] <-
                        parent.children
                        |> List.mapi (fun i child -> i, child)
                        |> List.filter (fun (_, child) -> not (stacksAcrossAncestors parent child))
                        |> List.sortBy (fun (i, child) -> childStackLayer parent child, i)
                        |> List.map (fun (i, child) -> entry parent i 0.0 0.0 child)
            walk root true 0 0.0 0.0
            match lifted with
            | Some children ->
                root.children |> List.iteri (fun i child ->
                    children.Add(childStackLayer root child, i, 0, entry root i 0.0 0.0 child))
                plan.[box root] <-
                    children |> Seq.sortBy (fun (layer, branch, order, _) -> layer, branch, order)
                    |> Seq.map (fun (_, _, _, child) -> child) |> List.ofSeq
            | None -> ()
    scope root
    plan

let scrollContentSize (box: MLayoutBox) =
    let mutable width, height = box.width, box.height
    let rootPropagatesBody =
        box.tag = "html"
        && (box.style.OverflowX |> Option.defaultValue Visible) = Visible
        && (box.style.OverflowY |> Option.defaultValue Visible) = Visible
    let rec includeChildren isRootLevel ax ay propagateX propagateY (children: MLayoutBox list) =
        for child in children do
            if child.style.Position <> Fixed then
                let x, y = ax + child.x, ay + child.y
                if propagateX then width <- max width (x + child.width)
                if propagateY then height <- max height (y + child.height)
                let propagateBody = isRootLevel && rootPropagatesBody && child.tag = "body"
                let visibleX = propagateX && (propagateBody || (child.style.OverflowX |> Option.defaultValue Visible) = Visible)
                let visibleY = propagateY && (propagateBody || (child.style.OverflowY |> Option.defaultValue Visible) = Visible)
                if visibleX || visibleY then includeChildren false x y visibleX visibleY child.children
    includeChildren true 0.0 0.0 true true box.children
    width, height

/// Width assignments to standalone text must reflow its prepared lines here,
/// not leave stale paint geometry from its earlier containing width.
let private withTextWidth (box: MLayoutBox) (width: float) : MLayoutBox =
    match box.textPaint, box.text with
    | MeasuredText (lines, wrapWidth), _ when wrapWidth = width && box.width <> width ->
        // Intrinsic ink width differs from the wrapping constraint; only
        // alignment offsets change, never line membership or measured words.
        let lines = rebaseTextLines box.style box.width width lines
        { box with width = width; textPaint = MeasuredText (lines, width) }
    | MeasuredText (_, wrapWidth), Some text when wrapWidth <> width ->
        let lines = textLines box.style text width
        let _, height = textLineSize lines
        { box with width = width; height = height; textPaint = MeasuredText (lines, width) }
    | _ -> if box.width = width then box else { box with width = width }

let private remeasureTextBox (box: MLayoutBox) (availWidth: float) : MLayoutBox =
    let lines, width, height = preparedTextLines box.style (box.text |> Option.defaultValue "") availWidth
    let paint =
        match box.textPaint, lines with
        | PositionedText, [_] -> PositionedText
        | _ -> MeasuredText (lines, availWidth)
    { box with width = width; height = height; textPaint = paint }

/// Cache entry: result + the context it was computed under
type CacheEntry = {
    box: MLayoutBox
    computedMap: Map<string, Value>  // Passed to children as parent computed style
    availableWidth: float            // Must match current context for cache hit
    assignedHeight: float voption     // Definite border-box height assigned by a parent
    blockifiedAsItem: bool            // Flex/grid-item blockification affects computed display
    parentComputed: Map<string, Value>  // Full parent style (used only when non-inherited parent properties are read)
    parentInherited: Map<string, Value> // Canonical inherited + custom-property layer from parent
    readsNonInheritedParent: bool       // True when this element read border/padding/etc. via `inherit` or PendingShorthand
    stylesheet: StyleSheet            // By identity: a replaced sheet invalidates everything
    pass: int                         // The layout pass that computed it
    layoutContext: Units.Context      // Includes the percentage reference for an assigned flex width
    containers: Cascade.ContainerInfo list // Enclosing CSS query containers for @container queries
    fontGeneration: int               // Browser.Fonts.generation (): fonts that arrived since invalidate it
    usesPositionedCB: bool            // True if node is absolute or a static ancestor of one
    alternates: CacheEntry list       // The same node at other widths
}

type LayoutCache = Map<NodeId, CacheEntry>

/// A flex item is laid out at its intrinsic width and then at its final width, and so is every
/// flex item inside it: with one entry per node each level evicts the other's result and a depth
/// of n costs 2^n. An entry therefore keeps a few widths.
let private maxCachedWidthsPerNode = 8

let mutable private layoutPass = 0

/// A persistent document keeps this epoch with its cache: VM entry initialization
/// otherwise restarts the counter and makes last tick's dirty entries look current.
let captureLayoutPass () = layoutPass
let restoreLayoutPass pass = layoutPass <- pass

let private layoutContextKey assignedWidthReference (ctx: Units.Context) : Units.Context =
    { ctx with ContainingWidth = assignedWidthReference }

let private cacheEntry box computedMap parentComputed parentInherited readsNonInherited stylesheet availWidth assignedHeight blockified assignedWidthReference ctx usesPositionedCB =
    { box = box; computedMap = computedMap; availableWidth = availWidth; assignedHeight = assignedHeight
      blockifiedAsItem = blockified; parentComputed = parentComputed; parentInherited = parentInherited
      readsNonInheritedParent = readsNonInherited; stylesheet = stylesheet
      pass = layoutPass; layoutContext = layoutContextKey assignedWidthReference ctx
      containers = containerStack
      fontGeneration = Browser.Fonts.generation (); usesPositionedCB = usesPositionedCB; alternates = [] }

/// True while laying out inside a changed node (or under a sibling of one, if selectors can see
/// siblings): selectors reach across nodes, so a clean descendant is not known to be unchanged.
let mutable private styleInvalidated = false
let mutable private slottedSelfInvalidated = false
let mutable private flexMeasureDepth = 0
let mutable private subtreeUsesPositionedCB = false

let private sameMeasureContext (a: Units.Context) (b: Units.Context) =
    obj.ReferenceEquals(a, b) ||
    (if a.PositionedContainingSize = b.PositionedContainingSize then a = b
     else { a with PositionedContainingSize = b.PositionedContainingSize } = b)

let private sameLayoutContext (usesPositionedCB: bool) (a: Units.Context) (b: Units.Context) =
    if usesPositionedCB then a = b else sameMeasureContext a b

type FlexCacheDelta =
    | DeltaEmpty
    | DeltaOne of NodeId * CacheEntry * keepClean: bool
    | DeltaGroup of int * FlexCacheDelta[]

let mutable private flexDeltaLog : ResizeArray<FlexCacheDelta> = ResizeArray()
let mutable private nextFlexDeltaGroupId = 0

/// <img> elements laid out before their size was known. No DOM change announces the decode.
let mutable private imagesAwaitingSize : (DomNode * string) list = []

let private recordImageAwaitingSize (node: DomNode) (url: string) =
    if not (imagesAwaitingSize |> List.exists (fun (n, u) -> n.id = node.id && u = url)) then
        imagesAwaitingSize <- (node, url) :: imagesAwaitingSize

/// Add `entry`, keeping the entries for other widths and contexts that this pass computed.
let private storeCacheEntryCore (keepClean: bool) (recordDelta: bool) (nodeId: NodeId) (entry: CacheEntry) (cache: LayoutCache) : LayoutCache =
    // Both fresh entries and replayed deltas arrive without alternates. Keep
    // the same record in the log and the map until there is another width.
    if recordDelta && flexMeasureDepth > 0 then
        flexDeltaLog.Add(DeltaOne (nodeId, entry, keepClean))
    let alternates =
        match Map.tryFind nodeId cache with
        | Some previous when previous.pass = layoutPass ->
            ({ previous with alternates = [] } :: previous.alternates)
            |> List.filter (fun e ->
                e.availableWidth <> entry.availableWidth || e.assignedHeight <> entry.assignedHeight
                || e.blockifiedAsItem <> entry.blockifiedAsItem
                || e.usesPositionedCB <> entry.usesPositionedCB
                || not (sameLayoutContext (entry.usesPositionedCB || e.usesPositionedCB) e.layoutContext entry.layoutContext)
                || e.containers <> entry.containers)
            |> List.truncate (maxCachedWidthsPerNode - 1)
        | Some previous when keepClean
                             && previous.fontGeneration = entry.fontGeneration
                             && obj.ReferenceEquals(previous.stylesheet, entry.stylesheet)
                             && (if previous.readsNonInheritedParent || entry.readsNonInheritedParent then
                                     obj.ReferenceEquals(previous.parentComputed, entry.parentComputed)
                                     || previous.parentComputed = entry.parentComputed
                                 else
                                     obj.ReferenceEquals(previous.parentInherited, entry.parentInherited)
                                     || previous.parentInherited = entry.parentInherited) ->
            ({ previous with pass = layoutPass; alternates = [] } :: (previous.alternates |> List.map (fun a -> { a with pass = layoutPass })))
            |> List.filter (fun e ->
                e.availableWidth <> entry.availableWidth || e.assignedHeight <> entry.assignedHeight
                || e.blockifiedAsItem <> entry.blockifiedAsItem
                || e.usesPositionedCB <> entry.usesPositionedCB
                || not (sameLayoutContext (entry.usesPositionedCB || e.usesPositionedCB) e.layoutContext entry.layoutContext)
                || e.containers <> entry.containers)
            |> List.truncate (maxCachedWidthsPerNode - 1)
        | _ -> []
    Map.add nodeId (if alternates.IsEmpty then entry else { entry with alternates = alternates }) cache

let private storeCacheEntry (nodeId: NodeId) (entry: CacheEntry) (cache: LayoutCache) : LayoutCache =
    storeCacheEntryCore false true nodeId entry cache

let rebindCacheSheet (oldSheet: StyleSheet) (newSheet: StyleSheet) (cache: LayoutCache) : LayoutCache =
    let rec rebindEntry (e: CacheEntry) =
        let sheet' = if obj.ReferenceEquals(e.stylesheet, oldSheet) then newSheet else e.stylesheet
        if e.alternates.IsEmpty then
            if obj.ReferenceEquals(sheet', e.stylesheet) then e else { e with stylesheet = sheet' }
        else
            { e with stylesheet = sheet'; alternates = List.map rebindEntry e.alternates }
    cache |> Map.map (fun _ entry -> rebindEntry entry)

let private replayFlexCacheDelta (delta: FlexCacheDelta) (cache: LayoutCache) : LayoutCache =
    let visited = System.Collections.Generic.HashSet<int>()
    let mutable c = cache
    let rec go d =
        match d with
        | DeltaEmpty -> ()
        | DeltaOne (id, entry, keepClean) ->
            let current = if entry.pass = layoutPass then entry else { entry with pass = layoutPass }
            c <- storeCacheEntryCore keepClean false id current c
        | DeltaGroup (gid, items) ->
            if visited.Add gid then
                for i = 0 to items.Length - 1 do
                    go items.[i]
    go delta
    c

/// Inline formatting context types
type InlineBox =
    | TextRun of text: string * style: Style.Style * width: float * height: float * baseline: float * sourceNodeId: NodeId * paint: TextPaintLayout
    | InlineElement of box: MLayoutBox * baseline: float
    | LineBreak

type LineBox = {
    Boxes: (InlineBox * float) list  // (box, xOffset) pairs
    Width: float
    Height: float
    Baseline: float  // Distance from top to baseline
}

/// Float exclusion zone for wrapping inline content around floats
type FloatExclusion = {
    Side: Float       // FloatLeft or FloatRight
    Top: float        // Top of float (relative to containing block)
    Bottom: float     // Bottom of float
    Width: float      // Width of the float
}

/// Find active float exclusions at a given Y position
let activeFloatsAt (floats: FloatExclusion list) (y: float) (lineHeight: float) : FloatExclusion list =
    floats |> List.filter (fun f -> f.Top < y + lineHeight && f.Bottom > y)

/// Calculate available width and left offset given active floats
let availableWidthWithFloats (floats: FloatExclusion list) (containerWidth: float) : float * float =
    let leftExclusion =
        floats
        |> List.filter (fun f -> f.Side = FloatLeft)
        |> List.map (fun f -> f.Width)
        |> List.fold max 0.0
    let rightExclusion =
        floats
        |> List.filter (fun f -> f.Side = FloatRight)
        |> List.map (fun f -> f.Width)
        |> List.fold max 0.0
    let availWidth = containerWidth - leftExclusion - rightExclusion
    (availWidth, leftExclusion)  // (available width, left offset)

/// Convert mutable node to a Dom.Node for cascade selector matching.
/// Selectors such as :has() need descendant structure, so this cannot be shallow.
let rec private toCascadeElement includeDescendants (node: DomNode) : Dom.Node =
    match node.kind with
    | TextNode text -> Dom.Text text
    | CommentNode text -> Dom.Comment text
    | ElementNode (tag, attrs, _, _) ->
        let children =
            if includeDescendants then
                MutableDom.effectiveChildren node |> List.map (toCascadeElement true)
            else
                []
        Dom.Element (tag, node.namespaceKind, Map.toList (MutableDom.selectorAttrs node attrs), children)

let nodeMatchesDeltaSubjects (subjects: (Cascade.HasAnchorKey * CssParser.Selector) list) (node: DomNode) : bool =
    match node.kind with
    | ElementNode (tag, attrs, _, _) when MutableDom.nodeKind node = 1 ->
        let keyFits (key: Cascade.HasAnchorKey) =
            match key with
            | Cascade.AnchorTag t -> System.String.Equals(t, tag, System.StringComparison.OrdinalIgnoreCase)
            | Cascade.AnchorId id -> attrs.TryFind "id" = Some id
            | Cascade.AnchorClass cls ->
                match attrs.TryFind "class" with
                | Some classes -> classes.Split([| ' '; '\t'; '\r'; '\n'; '\u000C' |], System.StringSplitOptions.RemoveEmptyEntries) |> Array.contains cls
                | None -> false
            | Cascade.AnchorAttr attr ->
                attrs |> Map.exists (fun k _ -> System.String.Equals(k, attr, System.StringComparison.OrdinalIgnoreCase))
            | Cascade.AnchorUniversal -> true
        let mutable elemOpt : Dom.Node option = None
        subjects |> List.exists (fun (key, sel) ->
            if not (keyFits key) then false
            else
                let elem =
                    match elemOpt with
                    | Some e -> e
                    | None ->
                        let e = toCascadeElement false node
                        elemOpt <- Some e
                        e
                Cascade.mayMatchAnchorElement elem sel)
    | _ -> false

/// Intrinsic boxes never enter the document's published layout cache. Measurements
/// can persist across layout sessions on a document and are reused for clean subtrees
/// (`not n.dirty && not n.subtreeDirty && not childStyleInv && not childSlottedInv`).
type FlexMeasurement = {
    Box: MLayoutBox
    mutable MinContentInlineSize: float voption
    Context: Units.Context
    Parent: Map<string, Value>
    Sheet: StyleSheet
    Containers: Cascade.ContainerInfo list
    FontGeneration: int
    UsesPositionedCB: bool
    UnsafeReason: string option
    Session: int
    Canonical: bool
    StyleInvalidated: bool
    SlottedSelfInvalidated: bool
}

type FlexFinalEntry = {
    Box: MLayoutBox
    AvailableWidth: float
    AssignedWidthReference: float option
    AssignedHeight: float voption
    BlockifiedAsItem: bool
    StyleInvalidated: bool
    Context: Units.Context
    Parent: Map<string, Value>
    Sheet: StyleSheet
    Containers: Cascade.ContainerInfo list
    FontGeneration: int
    UsesPositionedCB: bool
    UnsafeReason: string option
    CacheDelta: FlexCacheDelta
    Session: int
    Canonical: bool
}

type LayoutSelectors = {
    Deep: System.Collections.Generic.Dictionary<int, Dom.Node>
    Cascades: System.Collections.Generic.Dictionary<int, Map<string, Value>>
    ContainerCascades: System.Collections.Generic.Dictionary<int, Cascade.ContainerInfo list * Map<string, Value>>
    FlexMeasurements: System.Collections.Generic.Dictionary<NodeId, FlexMeasurement>
    FlexFinalMemo: System.Collections.Generic.Dictionary<NodeId, FlexFinalEntry list>
    Session: int
    // One synchronous document layout, with the same viewport (not containing-block width).
    mutable RootMetrics: (float * float) option
}

let mutable private nextSelectorSession = 0

let layoutSelectorsWithFlexCaches cascades flexMeasurements flexFinalMemo =
    nextSelectorSession <- nextSelectorSession + 1
    { Deep = System.Collections.Generic.Dictionary(); Cascades = cascades
      ContainerCascades = System.Collections.Generic.Dictionary()
      FlexMeasurements = flexMeasurements
      FlexFinalMemo = flexFinalMemo
      Session = nextSelectorSession
      RootMetrics = None }

let layoutSelectorsWithCaches cascades flexMeasurements =
    layoutSelectorsWithFlexCaches cascades flexMeasurements (System.Collections.Generic.Dictionary())

let layoutSelectorsWithCascades cascades =
    layoutSelectorsWithFlexCaches cascades (System.Collections.Generic.Dictionary()) (System.Collections.Generic.Dictionary())

let layoutSelectors () =
    layoutSelectorsWithCascades (System.Collections.Generic.Dictionary())

let rec private projectDeep memo (node: DomNode) =
    match memo.Deep.TryGetValue node.id with
    | true, elem -> elem
    | _ ->
        let elem =
            match node.kind with
            | ElementNode (tag, attrs, _, _) ->
                Dom.Element (tag, node.namespaceKind, Map.toList (MutableDom.selectorAttrs node attrs), MutableDom.effectiveChildren node |> List.map (projectDeep memo))
            | _ -> toCascadeElement false node
        memo.Deep.[node.id] <- elem
        elem

/// Layout statistics for debugging
type LayoutStats = {
    mutable cacheHits: int
    mutable layoutsComputed: int
    mutable selectors: LayoutSelectors option
    mutable matchReuses: int
    mutable candidateTrace: Cascade.CandidateTrace option
    mutable styleWork: Cascade.StyleCacheWork option
    mutable traceEvaluation: (DomNode -> bool -> bool -> unit) option
    mutable traceMiss: (DomNode -> string -> unit) option
    mutable traceDependent: (DomNode -> string -> unit) option
    mutable traceShadowSheet: (string -> unit) option
    mutable traceProfile: bool
    mutable cascadeTicks: int64
    mutable styleResolveTicks: int64
    mutable styleTicks: int64
    mutable pseudoTicks: int64
    mutable shadowIndexTicks: int64
}

let createStats () =
    {
        cacheHits = 0
        layoutsComputed = 0
        selectors = None
        matchReuses = 0
        candidateTrace = None
        styleWork = None
        traceEvaluation = None
        traceMiss = None
        traceDependent = None
        traceShadowSheet = None
        traceProfile = envFlag "BROWSER_TRACE_LAYOUT_PROFILE"
        cascadeTicks = 0L
        styleResolveTicks = 0L
        styleTicks = 0L
        pseudoTicks = 0L
        shadowIndexTicks = 0L
    }

/// Clear recomputed flags on entire tree (call before storing as prevRoot)
let rec clearRecomputed (box: MLayoutBox) : MLayoutBox =
    { box with recomputed = false; children = box.children |> List.map clearRecomputed }

/// Check if a layout box should participate in inline formatting
let isInlineLevel (box: MLayoutBox) : bool =
    // Out-of-flow boxes (absolute/fixed) are never inline-level: they must not be
    // placed in line boxes (which would advance the inline pen / inflate the line's
    // height). They are positioned separately by positionAbsoluteElements.
    match box.style.Position with
    | Absolute | Fixed -> false
    | _ ->
        match box.style.Display with
        | Inline | InlineBlock | InlineFlex | InlineGrid | InlineTable -> true
        | _ -> box.tag = "text"  // Text nodes are always inline

/// Check if a text node contains only whitespace
let isWhitespaceOnly (box: MLayoutBox) : bool =
    box.tag = "text" &&
    (match box.text with
     | Some t -> t |> Seq.forall isCollapsibleSpace   // a no-break space is content
     | None -> true)

let private anonymousTableRowFromCells (source: MLayoutBox) (cells: MLayoutBox list) =
    let rowHeight = cells |> List.map (fun cell -> cell.height) |> List.fold max 0.0
    let rowWidth = cells |> List.sumBy (fun cell -> cell.width)
    { source with
        style = { source.style with Display = TableRow }
        width = rowWidth
        height = rowHeight
        children = cells }

let private tableRowCellsFromChildren (children: MLayoutBox list) =
    children
    |> List.choose (fun child ->
        if child.style.Display = DisplayNone || child.tag = "comment" || isWhitespaceOnly child then
            None
        elif child.style.Display = TableCell then
            Some child
        else
            Some { child with style = { child.style with Display = TableCell } })

let private isHtmlTableSemanticTag tag =
    match tag with
    | "table" | "thead" | "tbody" | "tfoot" | "tr" | "td" | "th" | "col" | "colgroup" | "caption" -> true
    | _ -> false

let private anonymousTableCellFromMisparentedChild (child: MLayoutBox) =
    if child.style.Display = DisplayNone || child.tag = "comment" || isWhitespaceOnly child then
        None
    else
        match child.style.Display with
        | TableCell -> Some child
        | TableRow | TableRowGroup | TableColumn | TableColumnGroup | TableCaption -> None
        | _ ->
            if isHtmlTableSemanticTag child.tag then None
            else Some { child with style = { child.style with Display = TableCell } }

let private anonymousTableCellsFromCellOnlyWrapper (wrapper: MLayoutBox) =
    let rec containsRowLike (box: MLayoutBox) =
        box.children
        |> List.exists (fun child ->
            child.style.Display = TableRow
            || child.style.Display = TableRowGroup
            || containsRowLike child)

    let rec collect (box: MLayoutBox) =
        if box.style.Display = DisplayNone || box.style.Position = Absolute || box.style.Position = Fixed || box.tag = "comment" || isWhitespaceOnly box then
            Some []
        else
            match box.style.Display with
            | TableCell -> Some [box]
            | TableRow
            | TableRowGroup
            | TableColumn
            | TableColumnGroup
            | TableCaption -> None
            | _ when isHtmlTableSemanticTag box.tag -> None
            | _ when containsRowLike box -> None
            | _ ->
                match box.children with
                | [] -> anonymousTableCellFromMisparentedChild box |> Option.map List.singleton
                | children ->
                    let collected = ResizeArray<MLayoutBox>()
                    let mutable ok = true
                    for child in children do
                        match collect child with
                        | Some cells ->
                            for cell in cells do collected.Add(cell)
                        | None -> ok <- false
                    if ok then Some (collected |> List.ofSeq) else None

    collect wrapper

let private anonymousTableColumnsFromColumnOnlyWrapper (wrapper: MLayoutBox) =
    let rec collect (box: MLayoutBox) =
        if box.style.Display = DisplayNone || box.style.Position = Absolute || box.style.Position = Fixed || box.tag = "comment" || isWhitespaceOnly box then
            Some []
        else
            match box.style.Display with
            | TableColumn
            | TableColumnGroup -> Some [box]
            | TableCell
            | TableRow
            | TableRowGroup
            | TableCaption -> None
            | _ when isHtmlTableSemanticTag box.tag -> None
            | _ ->
                match box.children with
                | [] -> None
                | children ->
                    let collected = ResizeArray<MLayoutBox>()
                    let mutable ok = true
                    for child in children do
                        match collect child with
                        | Some columns ->
                            for column in columns do collected.Add(column)
                        | None -> ok <- false
                    if ok && collected.Count > 0 then Some (collected |> List.ofSeq) else None

    collect wrapper

let private tableColumnsFromChildOrWrapper (child: MLayoutBox) =
    match child.style.Display with
    | TableColumn
    | TableColumnGroup -> [child]
    | _ ->
        anonymousTableColumnsFromColumnOnlyWrapper child
        |> Option.defaultValue []

let private tableColumnsFromChildOrDescendantWrapper (child: MLayoutBox) =
    let rec collect (box: MLayoutBox) =
        if box.style.Display = DisplayNone || box.tag = "comment" || isWhitespaceOnly box then
            []
        else
            match box.style.Display with
            | TableColumn
            | TableColumnGroup -> [box]
            | TableCell
            | TableRow
            | TableRowGroup
            | TableCaption -> []
            | _ when isHtmlTableSemanticTag box.tag -> []
            | _ -> box.children |> List.collect collect

    collect child

let private anonymousTableCaptionsFromCaptionOnlyWrapper (wrapper: MLayoutBox) =
    let rec collect (box: MLayoutBox) =
        if box.style.Display = DisplayNone || box.style.Position = Absolute || box.style.Position = Fixed || box.tag = "comment" || isWhitespaceOnly box then
            Some []
        else
            match box.style.Display with
            | TableCaption -> Some [box]
            | TableCell
            | TableRow
            | TableRowGroup
            | TableColumn
            | TableColumnGroup -> None
            | _ when isHtmlTableSemanticTag box.tag -> None
            | _ ->
                match box.children with
                | [] -> None
                | children ->
                    let collected = ResizeArray<MLayoutBox>()
                    let mutable ok = true
                    for child in children do
                        match collect child with
                        | Some captions ->
                            for caption in captions do collected.Add(caption)
                        | None -> ok <- false
                    if ok && collected.Count > 0 then Some (collected |> List.ofSeq) else None

    collect wrapper

let private tableCaptionsFromChildOrWrapper (child: MLayoutBox) =
    match child.style.Display with
    | TableCaption -> [child]
    | _ ->
        anonymousTableCaptionsFromCaptionOnlyWrapper child
        |> Option.defaultValue []

let private tableCaptionsFromChildOrDescendantWrapper (child: MLayoutBox) =
    let rec collect (box: MLayoutBox) =
        if box.style.Display = DisplayNone || box.tag = "comment" || isWhitespaceOnly box then
            []
        else
            match box.style.Display with
            | TableCaption -> [box]
            | TableCell
            | TableRow
            | TableRowGroup
            | TableColumn
            | TableColumnGroup -> []
            | _ when isHtmlTableSemanticTag box.tag -> []
            | _ -> box.children |> List.collect collect

    collect child

let private tableColumnWidthHints (columns: MLayoutBox list) =
    let hints = ResizeArray<float option>()
    let tryParseSpan (box: MLayoutBox) =
        box.attrs
        |> Map.tryFind "span"
        |> Option.bind (fun s ->
            match System.Int32.TryParse s with
            | true, n -> Some n
            | _ -> None)
        |> Option.defaultValue 1
        |> max 1
    let addCols span (box: MLayoutBox) =
        for _ in 1 .. span do hints.Add(box.style.Width)
    for column in columns do
        match column.style.Display with
        | TableColumn ->
            addCols (tryParseSpan column) column
        | TableColumnGroup ->
            let childColumns =
                column.children
                |> List.filter (fun child -> child.style.Display = TableColumn)
            if childColumns.IsEmpty then
                addCols (tryParseSpan column) column
            else
                for childColumn in childColumns do
                    addCols (tryParseSpan childColumn) childColumn
        | _ -> ()
    hints |> List.ofSeq

let private isUnicodeBidiOverride (style: Style.Style) =
    match style.UnicodeBidi with
    | Some "bidi-override"
    | Some "isolate-override" -> true
    | _ -> false

/// Replaced (atomic) inline tags: they carry intrinsic content and have no text
/// baseline of their own — their baseline is the bottom margin edge.
let isReplacedTag (tag: string) =
    tag = "img" || tag = "svg" || tag = "input" || tag = "iframe"
    || tag = "canvas" || tag = "video" || tag = "math"
    || tag = "object" || tag = "embed"

/// Flatten inline tree into word-level boxes for proper inline flow.
/// In a real browser, text from nested inline elements flows together in line boxes.
/// This function "unboxes" inline elements and splits text into individual words,
/// so the line box builder can wrap text across element boundaries.
let rec flattenInlineContent (children: MLayoutBox list) : MLayoutBox list =
    // Zero-width whitespace signal node — triggers pending space in line builder
    // without being placed itself (handled by buildLineBoxesWithFloats line 385)
    let spaceSignal (template: MLayoutBox) =
        { template with text = Some " "; width = 0.0; textPaint = PositionedText }

    children |> List.collect (fun child ->
        if child.tag = "comment" then
            []  // Comment nodes generate no box and don't affect inline flow.
        elif child.style.Position = Absolute || child.style.Position = Fixed then
            [child]
        elif child.tag = "text" then
            let text = child.text |> Option.defaultValue ""
            let whiteSpace = TextLayout.parseWhiteSpace child.style.WhiteSpace
            let wordBreak = TextLayout.parseWordBreak child.style.WordBreak
            let segmentToken tok =
                TextLayout.breakWordsWithBreak tok TextLayout.Normal wordBreak
                |> List.map (fun seg -> seg.Text)
            match whiteSpace with
            | TextLayout.Nowrap ->
                // Collapse whitespace but keep as a single box (no wrapping)
                let words = text.Split([|' '; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
                if words.Length = 0 then
                    if text.Length > 0 then [spaceSignal child]
                    elif child.width > 0.0 then [child]
                    else []
                else
                    let hasLeadingSpace = text.Length > 0 && isCollapsibleSpace text.[0]
                    let hasTrailingSpace = text.Length > 0 && isCollapsibleSpace text.[text.Length - 1]
                    let collapsed = System.String.Join(" ", words)
                    let (mw, mh) = measureText child.style collapsed 100000.0
                    let result = ResizeArray<MLayoutBox>()
                    if hasLeadingSpace then result.Add(spaceSignal child)
                    let paint =
                        if TextLayout.parseTextAlignDir child.style.TextAlign (child.style.Direction = Some "rtl") = TextLayout.Justify then
                            match child.textPaint with
                            | MeasuredText ([line], _) when line.Text = TextLayout.applyTextTransform collapsed child.style.TextTransform ->
                                child.textPaint
                            | _ -> PositionedText
                        else PositionedText
                    result.Add({ child with text = Some collapsed; width = mw; height = mh; textPaint = paint })
                    if hasTrailingSpace then result.Add(spaceSignal child)
                    result |> List.ofSeq
            | TextLayout.Normal ->
                let words = text.Split([|' '; '\t'; '\n'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
                if words.Length = 0 then
                    // Whitespace-only text node — emit as zero-width space signal
                    if text.Length > 0 then [spaceSignal child]
                    elif child.width > 0.0 then [child]  // Preserve margin spacer nodes
                    else []
                else
                    let hasLeadingSpace = text.Length > 0 && isCollapsibleSpace text.[0]
                    let hasTrailingSpace = text.Length > 0 && isCollapsibleSpace text.[text.Length - 1]
                    let result = ResizeArray<MLayoutBox>()
                    if hasLeadingSpace then result.Add(spaceSignal child)
                    for i in 0 .. words.Length - 1 do
                        if i > 0 then result.Add(spaceSignal child)
                        for part in segmentToken words.[i] do
                            let (mw, mh) = measureText child.style part 100000.0
                            result.Add({ child with text = Some part; width = mw; height = mh; textPaint = PositionedText })
                    if hasTrailingSpace then result.Add(spaceSignal child)
                    result |> List.ofSeq
            | TextLayout.Pre ->
                // pre: preserve all whitespace, NO soft-wrapping. Newlines become <br>;
                // each inter-newline run stays a single (non-breaking) word box.
                let parts = (TextLayout.expandTabs child.style.TabSize text).Split('\n')
                if parts.Length <= 1 then [child]
                else
                    let result = ResizeArray<MLayoutBox>()
                    for i in 0 .. parts.Length - 1 do
                        let part = parts.[i]
                        if part.Length > 0 then
                            let (mw, mh) = measureText child.style part 100000.0
                            result.Add({ child with text = Some part; width = mw; height = mh; textPaint = PositionedText })
                        if i < parts.Length - 1 then
                            result.Add({ child with tag = "br"; text = None; width = 0.0; height = 0.0; children = []; style = { child.style with Display = Inline } })
                    result |> List.ofSeq
            | TextLayout.PreWrap ->
                // pre-wrap: preserve whitespace AND soft-wrap. Newlines become <br>; each
                // inter-newline run is tokenized into maximal space / non-space runs, each a
                // separate box. Spaces stay rendered (own boxes), and the line builder breaks
                // between boxes on overflow — so indentation is kept and long lines wrap.
                // The space advance is derived as width("x x")-width("xx") because measureText
                // strips whitespace-only tokens to zero under pre-wrap.
                let parts = (TextLayout.expandTabs child.style.TabSize text).Split('\n')
                let result = ResizeArray<MLayoutBox>()
                let lh = child.style.FontSize * (child.style.LineHeight |> Option.defaultValue 1.15)
                let baseSpace = max 0.0 (Browser.TextMetrics.measureTextForStyle child.style "x x" - Browser.TextMetrics.measureTextForStyle child.style "xx")
                let spaceAdvance = baseSpace + (child.style.WordSpacing |> Option.defaultValue 0.0)
                for i in 0 .. parts.Length - 1 do
                    let line = parts.[i]
                    let mutable k = 0
                    while k < line.Length do
                        let isSp = line.[k] = ' ' || line.[k] = '\t'
                        let start = k
                        while k < line.Length && ((line.[k] = ' ' || line.[k] = '\t') = isSp) do k <- k + 1
                        let tok = line.Substring(start, k - start)
                        let w = if isSp then float tok.Length * spaceAdvance
                                else fst (measureText child.style tok 100000.0)
                        if isSp then
                            result.Add({ child with text = Some tok; width = w; height = lh; textPaint = PositionedText })
                        else
                            for part in segmentToken tok do
                                result.Add({ child with text = Some part; width = fst (measureText child.style part 100000.0); height = lh; textPaint = PositionedText })
                    if i < parts.Length - 1 then
                        result.Add({ child with tag = "br"; text = None; width = 0.0; height = 0.0; children = []; style = { child.style with Display = Inline } })
                result |> List.ofSeq
            | TextLayout.BreakSpaces ->
                // break-spaces: like pre-wrap, but each preserved space is its own
                // breakable box, so soft wrapping can occur after every space.
                let parts = (TextLayout.expandTabs child.style.TabSize text).Split('\n')
                let result = ResizeArray<MLayoutBox>()
                let lh = child.style.FontSize * (child.style.LineHeight |> Option.defaultValue 1.15)
                let baseSpace = max 0.0 (Browser.TextMetrics.measureTextForStyle child.style "x x" - Browser.TextMetrics.measureTextForStyle child.style "xx")
                let spaceAdvance = baseSpace + (child.style.WordSpacing |> Option.defaultValue 0.0)
                for i in 0 .. parts.Length - 1 do
                    let line = parts.[i]
                    let mutable k = 0
                    while k < line.Length do
                        if line.[k] = ' ' then
                            result.Add({ child with text = Some " "; width = spaceAdvance; height = lh; textPaint = PositionedText })
                            k <- k + 1
                        else
                            let start = k
                            while k < line.Length && line.[k] <> ' ' do k <- k + 1
                            let tok = line.Substring(start, k - start)
                            for part in segmentToken tok do
                                let (mw, _) = measureText child.style part 100000.0
                                result.Add({ child with text = Some part; width = mw; height = lh; textPaint = PositionedText })
                    if i < parts.Length - 1 then
                        result.Add({ child with tag = "br"; text = None; width = 0.0; height = 0.0; children = []; style = { child.style with Display = Inline } })
                result |> List.ofSeq
            | TextLayout.PreLine ->
                // pre-line: collapse whitespace runs to a single space, preserve newlines,
                // soft-wrap. Newlines become <br>; within each line emit word boxes separated
                // by a real single-space box (a zero-width signal would not render here because
                // the builder's pending-space path only fires for white-space:normal). The
                // builder breaks between boxes on overflow.
                let parts = text.Split('\n')
                let result = ResizeArray<MLayoutBox>()
                let lh = child.style.FontSize * (child.style.LineHeight |> Option.defaultValue 1.15)
                let baseSpace = max 0.0 (Browser.TextMetrics.measureTextForStyle child.style "x x" - Browser.TextMetrics.measureTextForStyle child.style "xx")
                let spaceAdvance = baseSpace + (child.style.WordSpacing |> Option.defaultValue 0.0)
                for i in 0 .. parts.Length - 1 do
                    let words = parts.[i].Split([|' '; '\t'; '\r'|], System.StringSplitOptions.RemoveEmptyEntries)
                    for j in 0 .. words.Length - 1 do
                        if j > 0 then result.Add({ child with text = Some " "; width = spaceAdvance; height = lh; textPaint = PositionedText })
                        for part in segmentToken words.[j] do
                            let (mw, mh) = measureText child.style part 100000.0
                            result.Add({ child with text = Some part; width = mw; height = mh; textPaint = PositionedText })
                    if i < parts.Length - 1 then
                        result.Add({ child with tag = "br"; text = None; width = 0.0; height = 0.0; children = []; style = { child.style with Display = Inline } })
                result |> List.ofSeq
        elif child.style.Display = Style.Contents then
            flattenInlineContent child.children
        elif isReplacedTag child.tag then
            // The outer line contains the viewport, not the SVG shapes inside it.
            [child]
        elif child.style.Display = Style.Inline && not child.children.IsEmpty && child.tag <> "br" then
            // If the inline element has box decoration (background, border-radius, non-zero border),
            // keep it as a unit so Paint can render its background/border correctly.
            // Preformatted content needs flattening for internal line breaks, unless it
            // is a single token, e.g. a padded inline code label inside pre-wrap prose.
            let hasBorder = child.style.BoxModel.Border.Top.Width > 0.0 || child.style.BoxModel.Border.Left.Width > 0.0
            // A border radius alone draws nothing (it rounds a background or border, counted
            // here already); it is Some 0.0 on every element, so counting it kept every span and
            // link as one box: Wikipedia's citation notice, a span with a <br>, was laid out as a
            // block of its own and its links lost the words they wrapped.
            let hasBoxDecoration = child.style.BackgroundColor.IsSome || hasBorder || child.style.BackgroundImage.IsSome || not child.style.BackgroundGradients.IsEmpty || not child.style.BackgroundLayers.IsEmpty
            let isPreFormatted = match child.style.WhiteSpace with Some "pre" | Some "pre-wrap" | Some "pre-line" | Some "break-spaces" -> true | _ -> false
            let keepDecoration =
                hasBoxDecoration &&
                (not isPreFormatted ||
                 match child.children with
                 | [token] when token.tag = "text" ->
                     match token.text with
                     | Some text -> text.Length > 0 && not (text |> Seq.exists System.Char.IsWhiteSpace)
                     | None -> false
                 | _ -> false)
            if keepDecoration then
                [child]  // Keep as inline box to preserve background/border styling
            else
                // Flatten inline container: extract children recursively, preserving margins
                let marginL = child.style.BoxModel.Margin.Left + child.style.BoxModel.Padding.Left + child.style.BoxModel.Border.Left.Width
                let marginR = child.style.BoxModel.Margin.Right + child.style.BoxModel.Padding.Right + child.style.BoxModel.Border.Right.Width
                let inner = flattenInlineContent child.children
                let spacer w = { child with tag = "text"; text = Some ""; width = w; height = 0.0; children = []; textPaint = PositionedText }
                (if marginL <> 0.0 then [spacer marginL] else [])
                @ inner
                @ (if marginR <> 0.0 then [spacer marginR] else [])
        else
            [child])

/// Check if all children are inline-level (ignoring whitespace-only text nodes
/// that appear between block elements - they don't affect formatting context)
let hasOnlyInlineChildren (children: MLayoutBox list) : bool =
    let significant = children |> List.filter (fun c ->
        c.tag <> "comment" && not (isWhitespaceOnly c) && c.style.Display <> DisplayNone)
    significant.IsEmpty || significant |> List.forall isInlineLevel

/// Check if a style establishes a new Block Formatting Context (BFC)
/// Elements that create BFC prevent margin collapse with children
/// Collapse two adjacent margins per CSS 2.1 §8.3.1: the result is the larger of the
/// positive margins plus the smaller (most negative) of the negative margins.
let collapseMargins (a: float) (b: float) : float =
    (max (max a 0.0) (max b 0.0)) + (min (min a 0.0) (min b 0.0))

let createsBFC (style: Style.Style) : bool =
    // Root element always creates BFC (handled at top level)
    // Float creates BFC
    style.Float <> FloatNone ||
    // Absolutely positioned elements create BFC
    style.Position = Absolute || style.Position = Fixed ||
    // Inline-block creates BFC
    style.Display = InlineBlock || style.Display = InlineTable ||
    // flow-root exists precisely to establish an independent BFC
    style.Display = FlowRoot ||
    // Table cells create BFC
    style.Display = TableCell ||
    // Flex and Grid containers create BFC
    style.Display = Flex || style.Display = InlineFlex || style.Display = Grid || style.Display = InlineGrid ||
    // Overflow other than visible creates BFC
    (style.OverflowX |> Option.exists (fun o -> o <> Visible)) ||
    (style.OverflowY |> Option.exists (fun o -> o <> Visible))

let private blockifyFlexGridItemStyle (style: Style.Style) : Style.Style =
    let display =
        match style.Display with
        | Inline | InlineBlock -> Block
        | InlineFlex -> Flex
        | InlineGrid -> Grid
        | InlineTable -> Table
        | RunIn -> Block
        | Contents -> Contents
        | other -> other
    if display = style.Display then style else { style with Display = display }

let private displayBlockifiesChildren (display: Style.Display) : bool =
    match display with
    | Flex | InlineFlex | Grid | InlineGrid -> true
    | _ -> false

let private reservedScrollbarGutterWidth isRoot (style: Style.Style) =
    let canReserve =
        isRoot ||
        (match style.OverflowY with
         | Some Style.Scroll | Some Style.Auto | Some Style.Hidden -> true
         | _ -> false)
    match style.ScrollbarGutter, canReserve with
    | Some (Style.ScrollbarGutterStable bothEdges), true ->
        if bothEdges then style.ScrollbarWidth * 2.0 else style.ScrollbarWidth
    | _ -> 0.0

/// Check if parent margin can collapse with first child margin
let canCollapseTopMargin (padding: BoxModel.Sides<float>) (border: BoxModel.Sides<BoxModel.Border>) (style: Style.Style) : bool =
    padding.Top = 0.0 &&
    border.Top.Width = 0.0 &&
    not (createsBFC style) &&
    // Inline elements forced into block layout (block-inside-inline) don't collapse margins
    style.Display <> Inline

/// Check if parent margin can collapse with last child margin
let canCollapseBottomMargin (padding: BoxModel.Sides<float>) (border: BoxModel.Sides<BoxModel.Border>) (style: Style.Style) : bool =
    padding.Bottom = 0.0 &&
    border.Bottom.Width = 0.0 &&
    not (createsBFC style) &&
    style.Display <> Inline

let rec canSelfCollapseEmptyBlockMargins (box: MLayoutBox) : bool =
    let padding = box.style.BoxModel.Padding
    let border = box.style.BoxModel.Border
    let childIsEmptyForMarginCollapse child =
        isWhitespaceOnly child || canSelfCollapseEmptyBlockMargins child
    let empty =
        box.height = 0.0 &&
        box.text.IsNone &&
        (box.children |> List.forall childIsEmptyForMarginCollapse)
    empty &&
    padding.Top = 0.0 && padding.Bottom = 0.0 &&
    border.Top.Width = 0.0 && border.Bottom.Width = 0.0 &&
    (box.style.Height.IsNone || box.style.Height = Some 0.0) &&
    (box.style.BoxModel.MinHeight.IsNone || box.style.BoxModel.MinHeight = Some 0.0) &&
    not (createsBFC box.style) &&
    box.style.Display <> Inline

/// Check if writing mode is vertical
let isVerticalWritingMode (style: Style.Style) : bool =
    match style.WritingMode with
    | Some "vertical-rl" | Some "vertical-lr" -> true
    | _ -> false

/// Get inline and block dimensions based on writing mode
/// Returns (inlineSize, blockSize) where inline is the text flow direction
let getLogicalDimensions (style: Style.Style) (width: float) (height: float) : float * float =
    if isVerticalWritingMode style then
        (height, width)  // In vertical mode, height is inline, width is block
    else
        (width, height)  // In horizontal mode, width is inline, height is block

/// Convert logical dimensions back to physical
let toPhysicalDimensions (style: Style.Style) (inlineSize: float) (blockSize: float) : float * float =
    if isVerticalWritingMode style then
        (blockSize, inlineSize)  // width, height
    else
        (inlineSize, blockSize)

/// Convert ContentValue to string text for pseudo-elements
let rec contentValueToString (content: Style.ContentValue) (attrs: Map<string, string>) : string =
    match content with
    | Style.ContentNone | Style.ContentNormal -> ""
    | Style.ContentString s -> s
    | Style.ContentAttr attrName -> attrs |> Map.tryFind attrName |> Option.defaultValue ""
    | Style.ContentCounter _ -> ""  // Counter support would require state tracking
    | Style.ContentOpenQuote -> "\u201C"   // Left double quote
    | Style.ContentCloseQuote -> "\u201D"  // Right double quote
    | Style.ContentUrl _ -> ""  // URL content would be an image
    | Style.ContentMultiple parts ->
        parts |> List.map (fun p -> contentValueToString p attrs) |> String.concat ""

/// Create a pseudo-element layout box for ::before or ::after content
/// A `content:""` pseudo generates a box only if it actually paints something or is
/// positioned (e.g. a decorative `position:absolute; background:...` overlay). Empty
/// pseudos with no visual (clearfix-style `content:"";display:table`) generate nothing,
/// so we don't bloat layout with phantom zero-size boxes.
let private pseudoIsVisible (style: Style.Style) : bool =
    // Require something that actually paints. A bare positioned-but-transparent pseudo
    // (e.g. a `position:absolute` hover hit-area with no background) paints nothing, so
    // generating a box for it is pointless and risks perturbing layout.
    (match style.BackgroundColor with Some c when c.A > 0uy -> true | _ -> false)
    || style.BackgroundImage.IsSome
    || not style.BackgroundGradients.IsEmpty
    || style.BoxModel.Border.Top.Width > 0.0 || style.BoxModel.Border.Right.Width > 0.0
    || style.BoxModel.Border.Bottom.Width > 0.0 || style.BoxModel.Border.Left.Width > 0.0

/// Keep the percentage geometry that positioning resolves against the final
/// containing block, not the size available when cascading the pseudo-element.
let private pseudoPositionComputed position (computed: Map<string, Value>) : Map<string, Value> =
    let mutable kept = Map.empty
    for property in [ "top"; "right"; "bottom"; "left"; "mask"; "mask-image"; "-webkit-mask"; "-webkit-mask-image"; "clip-path" ] do
        match Map.tryFind property computed with
        | Some value ->
            let resolved =
                match value with
                | CssParser.Unresolved _ | CssParser.WithUrlBase _ -> Cascade.resolveVarFor property computed value
                | _ -> value
            kept <- Map.add property resolved kept
        | None -> ()
    match position with
    | Absolute | Fixed ->
        for property in [ "width"; "height"; "min-width"; "max-width"; "min-height"; "max-height" ] do
            match Map.tryFind property computed with
            | Some (Length (_, "%") as value) -> kept <- Map.add property value kept
            | _ -> ()
    | _ -> ()
    kept

let createPseudoElementBox (pseudoStyle: Style.Style) (computed: Map<string, Value>) (text: string) (availWidth: float) (nodeId: int) : MLayoutBox option =
    let isEmpty = System.String.IsNullOrEmpty(text)
    if isEmpty && not (pseudoIsVisible pseudoStyle) then
        None
    else
        let lines, rawTextWidth, rawTextHeight =
            if isEmpty then [], 0.0, 0.0
            else preparedTextLines pseudoStyle text availWidth
        let bm = pseudoStyle.BoxModel
        let hEdges = bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width
        let vEdges = bm.Padding.Top + bm.Padding.Bottom + bm.Border.Top.Width + bm.Border.Bottom.Width
        let toBorderW v = if bm.BoxSizing = ContentBox then v + hEdges else v
        let toBorderH v = if bm.BoxSizing = ContentBox then v + vEdges else v
        let autoW = if isEmpty then hEdges else rawTextWidth
        let autoH = if isEmpty then vEdges else rawTextHeight
        let rawW = pseudoStyle.Width |> Option.map toBorderW |> Option.defaultValue autoW
        let minW = bm.MinWidth |> Option.map toBorderW |> Option.defaultValue 0.0
        let maxW = bm.MaxWidth |> Option.map toBorderW |> Option.defaultValue Double.MaxValue
        let rawH = pseudoStyle.Height |> Option.map toBorderH |> Option.defaultValue autoH
        let minH = bm.MinHeight |> Option.map toBorderH |> Option.defaultValue 0.0
        let maxH = bm.MaxHeight |> Option.map toBorderH |> Option.defaultValue Double.MaxValue
        let textWidth = max minW (min maxW rawW)
        let textHeight = max minH (min maxH rawH)
        Some {
            nodeId = nodeId
            tag = "pseudo"
            text = if isEmpty then None else Some text
            attrs = Map.empty
            computed = pseudoPositionComputed pseudoStyle.Position computed
            style = pseudoStyle
            x = 0.0
            y = 0.0
            width = textWidth
            height = textHeight
            children = []
            recomputed = true
            textPaint = if isEmpty then NoText else MeasuredText (lines, availWidth)
        }

/// Calculate baseline for a text box (distance from line-box top to baseline).
/// The font's ascent+descent box is centred within the line height (leading is
/// split half above the ascent and half below the descent), so the baseline sits
/// half a leading below the top — matching Paint's text baseline. Half-leading is
/// negative when the font is taller than the line height.
let textBaseline (style: Style.Style) : float =
    let metrics = Browser.TextMetrics.metricsForStyle style
    let fontHeight = metrics.Ascender + abs metrics.Descender
    let lineHeight = style.FontSize * (style.LineHeight |> Option.defaultValue 1.15)
    metrics.Ascender + (lineHeight - fontHeight) / 2.0

let private flexMainEdges isRow (item: MLayoutBox) =
    let bm = item.style.BoxModel
    if isRow then bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width
    else bm.Padding.Top + bm.Padding.Bottom + bm.Border.Top.Width + bm.Border.Bottom.Width

let private flexBorderBox isRow (item: MLayoutBox) size =
    let edges = flexMainEdges isRow item
    if item.style.BoxModel.BoxSizing = ContentBox then size + edges else max edges size

// The declared ratio uses the same box-sizing as the cross-size properties.
let private flexRatioMainSize isRow (item: MLayoutBox) rw rh crossSize =
    let projected = if isRow then crossSize * rw / rh else crossSize * rh / rw
    flexBorderBox isRow item projected

let private flexRatioCrossLimits isRow (item: MLayoutBox) =
    let bm = item.style.BoxModel
    if isRow then bm.MinHeight, bm.MaxHeight else bm.MinWidth, bm.MaxWidth

let private flexTransferredMainSize isRow (item: MLayoutBox) rw rh =
    let cross = if isRow then item.style.Height else item.style.Width
    match cross with
    | Some size ->
        let minCross, maxCross = flexRatioCrossLimits isRow item
        let clamped = max (minCross |> Option.defaultValue 0.0) (min (maxCross |> Option.defaultValue size) size)
        Some (flexRatioMainSize isRow item rw rh clamped)
    | None -> None

let private flexNaturalMainSize isRow (item: MLayoutBox) natural =
    match item.style.AspectRatio with
    | Some (rw, rh) ->
        let mainAuto =
            if isRow then item.style.Width.IsNone && item.style.WidthKeyword.IsNone
            else item.style.Height.IsNone && item.style.HeightKeyword.IsNone
        if mainAuto then flexTransferredMainSize isRow item rw rh |> Option.defaultValue natural
        else natural
    | None -> natural

// Flexbox §9.9.3: cap/floor an intrinsic contribution in a direction in
// which the item cannot flex.
let private flexContribution grow shrink basis size =
    let upper = if grow = 0.0 then min basis size else size
    if shrink = 0.0 then max basis upper else upper

let private intrinsicFlexBasis isRow (item: MLayoutBox) natural =
    // A basis that depends on the container's main size uses content here.
    match item.style.FlexBasis with
    | Some (FlexBasis.Pixels px) -> flexBorderBox isRow item px
    | _ -> natural

let private intrinsicWidthAtZero (ctx: Units.Context) (box: MLayoutBox) property =
    match box.computed.TryFind property |> Option.map (Cascade.resolveVar box.computed) with
    | Some (Length (_, "%")) -> Some 0.0
    | Some (Calc _ as value) ->
        let fontSize = box.style.FontSize
        let selfCtx = { ctx with FontSize = fontSize; LineHeight = fontSize * (box.style.LineHeight |> Option.defaultValue 1.15) }
        if (Units.resolveWithPercentageBase None selfCtx value).IsNone then
            Units.resolveWithPercentageBase (Some 0.0) selfCtx value |> Option.map (max 0.0)
        else None
    | _ -> None

/// Explicit fixed tracks (including empty tracks) contribute in parallel to a grid's
/// intrinsic inline size. The descendant-content estimate alone can only see the
/// widest item; use the fixed track bases/limits and gutters as a lower bound.
let private gridFixedTrackFloor maximum (ctx: Units.Context) (b: MLayoutBox) =
    let style = b.style
    match style.Display, style.GridTemplateColumns with
    | (Grid | InlineGrid), Some tracks when not style.SubgridColumns ->
        let rec breadth track =
            match track with
            | Style.GridPx px -> px
            | Style.GridMinMax (lower, upper) ->
                let baseSize = breadth lower
                if maximum then max baseSize (breadth upper) else baseSize
            | _ -> 0.0
        let mutable width = 0.0
        let mutable count = 0
        for track in tracks do
            match track with
            | Style.GridAutoFill _ | Style.GridAutoFit _ -> ()
            | _ ->
                width <- width + breadth track
                count <- count + 1
        if count < 2 then width
        else
            let gap =
                match intrinsicWidthAtZero ctx b "column-gap" with
                | Some px -> px
                | None -> style.ColumnGap |> Option.defaultValue 0.0
            width + float (count - 1) * gap
    | _ -> 0.0

/// Approximate min-content block size for column flex automatic minimum size.
/// The subtree has already been laid out, so the used block size is the best local
/// evidence we have without a separate intrinsic relayout pass.
let rec minContentBlockSize (b: MLayoutBox) : float =
    if b.style.Height.IsNone || isReplacedTag b.tag then
        b.height
    else
        let padding = b.style.BoxModel.Padding
        let border = b.style.BoxModel.Border
        let vEdges = padding.Top + padding.Bottom + border.Top.Width + border.Bottom.Width
        let inFlow =
            b.children
            |> List.filter (fun c ->
                c.style.Display <> DisplayNone
                && c.style.Position <> Absolute
                && c.style.Position <> Fixed
                && c.tag <> "comment"
                && not (isWhitespaceOnly c))
        if inFlow.IsEmpty then
            min b.height vEdges
        else
            let isFlexCol =
                (b.style.Display = Flex || b.style.Display = InlineFlex)
                && (b.style.FlexDirection = Some Column || b.style.FlexDirection = Some ColumnReverse)
            if b.style.Display = Block || isFlexCol then
                let mutable total = vEdges
                for c in inFlow do
                    let cm = c.style.BoxModel.Margin
                    total <- total + minContentBlockSize c + cm.Top + cm.Bottom
                if isFlexCol then
                    let gap = b.style.RowGap |> Option.orElse b.style.Gap |> Option.defaultValue 0.0
                    total <- total + gap * float (max 0 (inFlow.Length - 1))
                min b.height total
            else
                let mutable maxBottom = vEdges
                for c in inFlow do
                    let cb = c.y + minContentBlockSize c + c.style.BoxModel.Margin.Bottom + padding.Bottom + border.Bottom.Width
                    if cb > maxBottom then maxBottom <- cb
                min b.height maxBottom

/// Resolve a `vertical-align: <length>` offset to pixels. Positive raises the
/// box above the baseline, negative lowers it. em/rem resolve against font-size;
/// % is relative to the line height.
let verticalAlignOffsetPx (style: Style.Style) (v: float) (unit: string) : float =
    match unit with
    | "em" -> v * style.FontSize
    | "rem" -> v * 16.0
    | "%" -> v / 100.0 * (style.FontSize * (style.LineHeight |> Option.defaultValue 1.15))
    | _ -> v  // px / unitless

/// Line box with position info (for float wrapping)
type LineBoxWithPosition = {
    LineBox: LineBox
    Y: float           // Y position of the line
    LeftOffset: float  // Left offset due to floats
}

/// Build line boxes from inline content, accounting for float exclusions
/// Returns lines with their Y positions and left offsets
/// Split an over-wide text word box into character-chunk boxes that each fit `maxW`,
/// for `word-break: break-all` / `overflow-wrap: break-word|anywhere`. Greedy by character
/// (CSS Text §6 forbids breaking before the first char). No-op for ≤1-char text.
let private charBreakTextBox (box: MLayoutBox) (maxW: float) : MLayoutBox list =
    let text = box.text |> Option.defaultValue ""
    let measure (s: string) = Browser.TextMetrics.measureTextForStyle box.style s
    // Shared with the pure-text path (TextLayout.splitAtCharBoundaries) so break-all behaves
    // identically in both line engines.
    match TextLayout.splitAtCharBoundaries measure text maxW with
    | [_] -> [box]
    | chunks -> chunks |> List.map (fun s -> { box with text = Some s; width = measure s; textPaint = PositionedText })

/// Split an over-wide text word at UAX #14 break opportunities — after a hyphen-minus or a
/// solidus (`/`) and after allowed manual soft hyphens — so a long hyphenated word or URL wraps
/// at sensible points under normal `white-space` instead of overflowing.
let private breakAtOpportunities (box: MLayoutBox) : MLayoutBox list =
    let text = box.text |> Option.defaultValue ""
    // Shared with the pure-text path (TextLayout.splitAtBreakOpportunities) so UAX #14
    // hyphen/solidus/soft-hyphen breaking matches in both line engines.
    match TextLayout.splitAtBreakOpportunities box.style.Hyphens text with
    | [piece] when not piece.DiscretionaryHyphenAfter ->
        [{ box with text = Some piece.Text; width = Browser.TextMetrics.measureTextForStyle box.style piece.Text; textPaint = PositionedText }]
    | pieces ->
        pieces
        |> List.map (fun piece ->
            let attrs =
                if piece.DiscretionaryHyphenAfter then
                    box.attrs |> Map.add "__browser-discretionary-hyphen-after" "1"
                else
                    box.attrs |> Map.remove "__browser-discretionary-hyphen-after"
            { box with
                text = Some piece.Text
                attrs = attrs
                width = Browser.TextMetrics.measureTextForStyle box.style piece.Text
                textPaint = PositionedText })

let buildLineBoxesWithFloatsAndLast
    (children: MLayoutBox list)
    (containerWidth: float)
    (startY: float)
    (floats: FloatExclusion list)
    (textAlign: TextLayout.TextAlign)
    (textAlignLast: TextLayout.TextAlign option)
    : LineBoxWithPosition list =

    // word-break:break-all / overflow-wrap: pre-split text words wider than the line so the
    // wrapper below can break them across lines instead of overflowing. Skipped in
    // shrink-to-fit/intrinsic mode (sentinel width), where there is no real wrap width.
    let children =
        if containerWidth >= 50000.0 then children
        else
            children |> List.collect (fun c ->
                if c.tag <> "text" || c.width <= containerWidth then [c]
                else
                    let wb = TextLayout.parseWordBreak c.style.WordBreak
                    let ow = TextLayout.parseOverflowWrap c.style.OverflowWrap
                    let shouldBreak =
                        wb = TextLayout.BreakAll || wb = TextLayout.BreakWord ||
                        ow = TextLayout.OverflowWrapBreakWord || ow = TextLayout.OverflowWrapAnywhere
                    if shouldBreak then charBreakTextBox c containerWidth
                    else breakAtOpportunities c)

    // ---- Per-item preparation. Each surviving child is measured into one
    // TextLayout.BreakItem; the shared breaker then decides line membership, x,
    // and float placement. The opaque payload is the InlineBox the formatter
    // emits. (Break DECISION + running x/line-height/whitespace-collapse now live
    // once, in TextLayout.breakIntoLines, shared with the measurement path.)
    let items =
        children |> List.choose (fun child ->
            // Skip display:none children entirely — they shouldn't break whitespace collapsing
            if child.style.Display = DisplayNone then None
            elif child.style.Position = Absolute || child.style.Position = Fixed then
                Some { TextLayout.breakItem 0.0 0.0 0.0 (InlineElement (child, 0.0)) with IsOutOfFlow = true }
            else

            let childWidth = child.width
            let childHeight = child.height
            let hasVerticalMargins =
                child.tag <> "text" && (isReplacedTag child.tag || child.style.Display <> Inline)
            let marginTop = if hasVerticalMargins then child.style.BoxModel.Margin.Top else 0.0
            let marginBottom = if hasVerticalMargins then child.style.BoxModel.Margin.Bottom else 0.0
            let marginBoxHeight = childHeight + marginTop + marginBottom
            // An atomic inline-level box (replaced element, or an inline-block/empty
            // inline with no text inside) has no text baseline of its own — its
            // baseline is the bottom margin edge. An inline box wrapping text (e.g.
            // <a>) aligns by its inner text baseline so it sits with the surrounding
            // text. img/svg are display:inline, so distinguish on tag + text content,
            // not on Display alone.
            let isWhitespaceOnlyBox (b: MLayoutBox) =
                match b.text with
                | None -> true
                | Some t ->
                    let mutable i = 0
                    let mutable allWs = true
                    while i < t.Length && allWs do
                        let ch = t.[i]
                        if ch <> ' ' && ch <> '\t' && ch <> '\n' && ch <> '\r' then allWs <- false
                        i <- i + 1
                    allWs
            let overflowHidesBaseline =
                child.style.Display = InlineBlock
                && child.style.OverflowY.IsSome
                && child.style.OverflowY <> Some Visible
            let innerBaseline =
                if child.tag = "text" || overflowHidesBaseline || isReplacedTag child.tag then None
                else
                    let rec findBaseline (isRootChild: bool) (accY: float) (box: MLayoutBox) =
                        if box.style.Display = DisplayNone || box.style.Position = Absolute || box.style.Position = Fixed then None
                        elif box.tag = "text" && not (isWhitespaceOnlyBox box) then Some (accY + textBaseline box.style)
                        elif box.tag = "pseudo" && (box.text |> Option.exists (fun t -> t <> "")) then Some (accY + textBaseline box.style)
                        elif not isRootChild && isReplacedTag box.tag then Some (accY + box.height + box.style.BoxModel.Margin.Bottom)
                        else box.children |> List.tryPick (fun c -> findBaseline false (accY + c.y) c)
                    findBaseline true 0.0 child
            // A box carrying its own text directly (e.g. ::before/::after pseudo
            // boxes, tag="pseudo") aligns on the text baseline like a text node.
            let hasOwnText = child.tag <> "text" && not overflowHidesBaseline && (child.text |> Option.exists (fun t -> t <> ""))
            let isAtomic = child.tag <> "text" && (isReplacedTag child.tag || (innerBaseline.IsNone && not hasOwnText))
            let childBaseline =
                if child.tag = "text" then textBaseline child.style
                elif isAtomic then marginBoxHeight  // bottom margin edge rests on the baseline
                else marginTop + (match innerBaseline with Some b -> b | None -> textBaseline child.style)
            // How far this child extends above and below the line's baseline.
            let (baseAbove, baseBelow) =
                if isAtomic then (marginBoxHeight, 0.0)  // baseline/top/bottom: rests on the baseline
                else (childBaseline, max 0.0 (marginBoxHeight - childBaseline))
            let (childAbove, childBelow) =
                match child.style.VerticalAlign with
                | Some Browser.Style.TextTop ->
                    let textTopAbove = textBaseline child.style
                    (textTopAbove, max 0.0 (marginBoxHeight - textTopAbove))
                | Some Browser.Style.TextBottom ->
                    let lineHeight = child.style.FontSize * (child.style.LineHeight |> Option.defaultValue 1.15)
                    let textBottomBelow = max 0.0 (lineHeight - textBaseline child.style)
                    (max 0.0 (marginBoxHeight - textBottomBelow), textBottomBelow)
                | Some Browser.Style.Middle when child.tag <> "text" ->
                    // Match the x-height approximation used to position the box,
                    // including inline-blocks with text and multiple lines.
                    let xh = 0.5 * child.style.FontSize
                    (marginBoxHeight / 2.0 + xh / 2.0, max 0.0 (marginBoxHeight / 2.0 - xh / 2.0))
                | Some (Browser.Style.VLength (v, u)) ->
                    // Explicit baseline offset: raise (positive) shifts both edges up.
                    let off = verticalAlignOffsetPx child.style v u
                    (max 0.0 (baseAbove + off), max 0.0 (baseBelow - off))
                | Some Browser.Style.Super ->
                    let off = 0.33 * child.style.FontSize
                    (max 0.0 (baseAbove + off), max 0.0 (baseBelow - off))
                | Some Browser.Style.Sub ->
                    let off = -0.2 * child.style.FontSize
                    (max 0.0 (baseAbove + off), max 0.0 (baseBelow - off))
                | Some Browser.Style.Top | Some Browser.Style.Bottom when child.tag <> "text" ->
                    // Aligned to the line box edge, not the baseline (CSS 2.1 §10.8.1): no
                    // ascent or descent. Counting it as resting on the baseline added the
                    // strut's descent below a box already as tall as the line (a 20px top-
                    // aligned inline-block in a 20px line made a 25.2px line).
                    (0.0, 0.0)
                | _ -> (baseAbove, baseBelow)
            let (topAligned, bottomAligned) =
                match child.style.VerticalAlign with
                | Some Browser.Style.Top when child.tag <> "text" -> (marginBoxHeight, 0.0)
                | Some Browser.Style.Bottom when child.tag <> "text" -> (0.0, marginBoxHeight)
                | _ -> (0.0, 0.0)

            // Inline elements have horizontal margins
            let marginLeft = if child.tag <> "text" then child.style.BoxModel.Margin.Left else 0.0
            let marginRight = if child.tag <> "text" then child.style.BoxModel.Margin.Right else 0.0

            // Leading whitespace — for inline elements, look into the first text descendant
            let leadingSpace =
                if child.tag = "text" then
                    let originalText = child.text |> Option.defaultValue ""
                    let whiteSpace = child.style.WhiteSpace |> Option.defaultValue ""
                    let isNormal = whiteSpace = "" || whiteSpace = "normal"
                    if isNormal && originalText.Length > 0 && isCollapsibleSpace originalText.[0] then
                        inlineSpaceAdvance child.style
                    else 0.0
                elif child.style.Display = Inline then
                    let rec findFirstText (box: MLayoutBox) =
                        if box.tag = "text" then Some box
                        else box.children |> List.tryPick findFirstText
                    match findFirstText child with
                    | Some textNode ->
                        let originalText = textNode.text |> Option.defaultValue ""
                        let whiteSpace = textNode.style.WhiteSpace |> Option.defaultValue ""
                        let isNormal = whiteSpace = "" || whiteSpace = "normal"
                        if isNormal && originalText.Length > 0 && isCollapsibleSpace originalText.[0] then
                            inlineSpaceAdvance textNode.style
                        else 0.0
                    | None -> 0.0
                else 0.0

            // Trailing whitespace — for inline elements, look into the last text descendant
            let trailingSpace =
                if child.tag = "text" then
                    let originalText = child.text |> Option.defaultValue ""
                    let whiteSpace = child.style.WhiteSpace |> Option.defaultValue ""
                    let isNormal = whiteSpace = "" || whiteSpace = "normal"
                    if isNormal && originalText.Length > 0 && isCollapsibleSpace originalText.[originalText.Length - 1] then
                        inlineSpaceAdvance child.style
                    else 0.0
                elif child.style.Display = Inline then
                    let rec findLastText (box: MLayoutBox) =
                        if box.tag = "text" then Some box
                        else box.children |> List.rev |> List.tryPick findLastText
                    match findLastText child with
                    | Some textNode ->
                        let originalText = textNode.text |> Option.defaultValue ""
                        let whiteSpace = textNode.style.WhiteSpace |> Option.defaultValue ""
                        let isNormal = whiteSpace = "" || whiteSpace = "normal"
                        if isNormal && originalText.Length > 0 && isCollapsibleSpace originalText.[originalText.Length - 1] then
                            inlineSpaceAdvance textNode.style
                        else 0.0
                    | None -> 0.0
                else 0.0

            let itemNoWrap =
                match child.style.WhiteSpace with
                | Some "pre" | Some "nowrap" -> true
                | _ -> false
            if child.tag = "br" then
                // Forced line break. An otherwise-empty <br> line still reserves a
                // line-height's worth of space (BrAscent/BrDefaultHeight).
                let defaultH = child.style.FontSize * (child.style.LineHeight |> Option.defaultValue 1.15)
                // The break stays in the output as a zero-size br box, so laying the line boxes out
                // again (a table cell at its column width) breaks there again: Wikipedia's
                // "Level 1<sup>[2]</sup><br>November 9, 2018" lost its break in the infobox.
                let brBox = { child with tag = "br"; text = None; width = 0.0; height = 0.0; children = []; style = { child.style with Display = Inline } }
                Some { TextLayout.breakItem 0.0 0.0 0.0 (InlineElement (brBox, childBaseline)) with
                         IsBr = true; BrAscent = textBaseline child.style; BrDefaultHeight = defaultH }
            elif child.tag = "text" && childWidth = 0.0 && leadingSpace > 0.0 then
                // Whitespace-only text node that collapsed to zero width: keep it as a
                // zero-width signal node so it survives relayout, and record the space.
                let signalBox = TextRun (" ", child.style, 0.0, 0.0, childBaseline, child.nodeId, PositionedText)
                Some { TextLayout.breakItem 0.0 0.0 0.0 signalBox with IsSignal = true; NoWrap = itemNoWrap; LeadingSpace = leadingSpace }
            else
                let textContent = child.text |> Option.defaultValue "" |> TextLayout.stripSoftHyphens
                let inlineBox =
                    if child.tag = "text" then
                        TextRun (textContent, child.style, childWidth, childHeight, childBaseline, child.nodeId, child.textPaint)
                    else
                        InlineElement (child, childBaseline)
                // Every line box reserves the font "strut". A line whose only content
                // is a baseline-resting atomic box otherwise gets zero descent, so the
                // element sits too low in e.g. align-items:end; fold the strut in.
                let (strutAbove, strutBelow) =
                    if isAtomic then
                        let strutH = child.style.FontSize * (child.style.LineHeight |> Option.defaultValue 1.15)
                        let strutAsc = textBaseline child.style
                        (strutAsc, max 0.0 (strutH - strutAsc))
                    else (0.0, 0.0)
                let breakSuffix =
                    if child.tag = "text" && child.attrs |> Map.containsKey "__browser-discretionary-hyphen-after" then
                        let hyphenWidth = Browser.TextMetrics.measureTextForStyle child.style "-"
                        Some (TextRun ("-", child.style, hyphenWidth, childHeight, childBaseline, child.nodeId, PositionedText), hyphenWidth)
                    else None
                Some { Width = childWidth; MarginLeft = marginLeft; MarginRight = marginRight
                       Above = childAbove; Below = childBelow
                       StrutAbove = strutAbove; StrutBelow = strutBelow
                       TopAlignedHeight = topAligned; BottomAlignedHeight = bottomAligned
                       LeadingSpace = leadingSpace; TrailingSpace = trailingSpace
                       IsSignal = false; IsOutOfFlow = false; IsBr = false; NoWrap = itemNoWrap; BrAscent = 0.0; BrDefaultHeight = 0.0
                       BreakSuffixWidth = breakSuffix |> Option.map snd |> Option.defaultValue 0.0
                       BreakSuffixPayload = breakSuffix |> Option.map fst
                       Payload = inlineBox })

    // Float-aware available-width band, and drop-below-shortest-float, for the breaker.
    let widthAt y h =
        let active = activeFloatsAt floats y h
        availableWidthWithFloats active containerWidth
    let dropBelow y =
        let active = activeFloatsAt floats y 1.0
        if List.isEmpty active then None
        else Some ((active |> List.minBy (fun f -> f.Bottom)).Bottom)

    let lines = TextLayout.breakIntoLines items widthAt dropBelow startY
    lines
    |> List.mapi (fun i bl ->
        let lineWidth = bl.Width
        let isLastLine = i = lines.Length - 1
        let effectiveTextAlign =
            if isLastLine then
                textAlignLast |> Option.defaultValue (if textAlign = TextLayout.Justify then TextLayout.Left else textAlign)
            else
                textAlign
        // text-align within the available width. In shrink-to-fit mode (sentinel
        // avail width) align against the content, not the sentinel, so center/right
        // don't push text far off-screen.
        let alignWidth = if bl.AvailWidth > 50000.0 then lineWidth else bl.AvailWidth
        let xOffset =
            match effectiveTextAlign with
            | TextLayout.Right -> alignWidth - lineWidth
            | TextLayout.Center -> (alignWidth - lineWidth) / 2.0
            | _ -> 0.0
        let inlineBoxWidth = function
            | TextRun (_, _, width, _, _, _, _) -> width
            | InlineElement (box, _) -> box.width
            | LineBreak -> 0.0
        let hasInkOrAdvance = function
            | TextRun (text, _, width, _, _, _, _) -> width > 0.0 && text <> ""
            | InlineElement (box, _) ->
                box.style.Position <> Absolute && box.style.Position <> Fixed
                && (box.width > 0.0 || box.height > 0.0)
            | LineBreak -> false
        let countJustifyGaps (items: (InlineBox * float) list) =
            let mutable previousEnd = 0.0
            let mutable seen = false
            let mutable gaps = 0
            for (box, x) in items do
                if hasInkOrAdvance box then
                    if seen && x > previousEnd + 0.01 then
                        gaps <- gaps + 1
                    previousEnd <- x + inlineBoxWidth box
                    seen <- true
            gaps
        let alignedBoxes =
            if effectiveTextAlign = TextLayout.Justify && alignWidth > lineWidth then
                let gapCount = countJustifyGaps bl.Items
                if gapCount <= 0 then
                    bl.Items |> List.map (fun (box, x) -> (box, x + xOffset))
                else
                    let extraPerGap = (alignWidth - lineWidth) / float gapCount
                    let mutable previousEnd = 0.0
                    let mutable seen = false
                    let mutable extraOffset = 0.0
                    bl.Items
                    |> List.map (fun (box, x) ->
                        if hasInkOrAdvance box then
                            if seen && x > previousEnd + 0.01 then
                                extraOffset <- extraOffset + extraPerGap
                            previousEnd <- x + inlineBoxWidth box
                            seen <- true
                        (box, x + xOffset + extraOffset))
            else
                bl.Items |> List.map (fun (box, x) -> (box, x + xOffset))
        { LineBox = { Boxes = alignedBoxes; Width = lineWidth; Height = bl.Height; Baseline = bl.Baseline }
          Y = bl.Y; LeftOffset = bl.LeftOffset })

let buildLineBoxesWithFloats
    (children: MLayoutBox list)
    (containerWidth: float)
    (startY: float)
    (floats: FloatExclusion list)
    (textAlign: TextLayout.TextAlign)
    : LineBoxWithPosition list =
    buildLineBoxesWithFloatsAndLast children containerWidth startY floats textAlign None

/// Build line boxes from inline content (no float exclusions - backward compatible)
let buildLineBoxes (children: MLayoutBox list) (availWidth: float) (textAlign: TextLayout.TextAlign) : LineBox list =
    let linesWithPos = buildLineBoxesWithFloats children availWidth 0.0 [] textAlign
    linesWithPos |> List.map (fun lwp -> lwp.LineBox)

/// Content that makes no line box of its own (CSS 2 §9.4.2): collapsible white space and
/// non-replaced inline elements with no horizontal margin, border or padding holding only such
/// content. A run of nothing else is zero-height: `<span></span>` before a block was a whole
/// empty line (reddit's fixed header sat 18px low).
let rec private isPhantomInline (box: MLayoutBox) : bool =
    if box.tag = "text" then
        isWhitespaceOnly box
        // flattenInlineContent's spacer for an inline's margin, border and padding
        && not (box.text = Some "" && box.width <> 0.0)
        && (match box.style.WhiteSpace with
            | None | Some "normal" | Some "nowrap" -> true
            | Some _ -> false)
    // A shadow host's <style> (display:none) and slots (display:contents) make no box of their
    // own: reddit's empty Lit hosts each made an 18px line.
    elif box.style.Display = DisplayNone then true
    elif box.style.Display = Contents then List.forall isPhantomInline box.children
    else
        let bm = box.style.BoxModel
        box.style.Display = Inline
        && box.tag <> "br" && box.tag <> "pseudo" && box.tag <> "wbr"
        && not (isReplacedTag box.tag)
        && box.style.Position <> Absolute && box.style.Position <> Fixed
        && box.style.Float = FloatNone
        && box.text.IsNone
        && bm.Margin.Left = 0.0 && bm.Margin.Right = 0.0
        && bm.Padding.Left = 0.0 && bm.Padding.Right = 0.0
        && bm.Border.Left.Width = 0.0 && bm.Border.Right.Width = 0.0
        && List.forall isPhantomInline box.children

let layoutInlineFormattingContextWithFloatsAndLast
    (children: MLayoutBox list)
    (availWidth: float)
    (padding: BoxModel.Sides<float>)
    (textAlign: TextLayout.TextAlign)
    (textAlignLast: TextLayout.TextAlign option)
    (floats: FloatExclusion list)
    : float * float * MLayoutBox list =

    let linesWithPos = buildLineBoxesWithFloatsAndLast children availWidth padding.Top floats textAlign textAlignLast
    let mutable maxWidth = 0.0
    let mutable maxY = padding.Top
    let mutable lineIdx = 0
    let positionedItems = ResizeArray<MLayoutBox>()

    for lineWithPos in linesWithPos do
        let line = lineWithPos.LineBox
        let lineY = lineWithPos.Y
        let leftOffset = lineWithPos.LeftOffset
        let firstIndent =
            if lineIdx = 0 then
                match line.Boxes with
                | (TextRun (_, s, _, _, _, _, _), _) :: _ -> s.TextIndent |> Option.defaultValue 0.0
                | (InlineElement (c, _), _) :: _ -> c.style.TextIndent |> Option.defaultValue 0.0
                | _ -> 0.0
            else 0.0

        // Position each box in the line with vertical alignment
        for (inlineBox, xOffset) in line.Boxes do
            match inlineBox with
            | TextRun (text, style, width, height, baseline, sourceNodeId, textPaint) ->
                // Align to line baseline
                let yOffset = line.Baseline - baseline
                let box = {
                    nodeId = sourceNodeId
                    tag = "text"
                    text = Some text
                    attrs = Map.empty
                    computed = Map.empty
                    style = style
                    x = padding.Left + leftOffset + xOffset
                    y = lineY + yOffset
                    width = width
                    height = height
                    children = []
                    recomputed = true
                    textPaint = textPaint
                }
                positionedItems.Add(box)
            | InlineElement (child, baseline) ->
                // Vertical alignment relative to the line's baseline (line.Baseline
                // is the distance from line top to the baseline).
                let hasVerticalMargins =
                    child.tag <> "text" && (isReplacedTag child.tag || child.style.Display <> Inline)
                let marginTop = if hasVerticalMargins then child.style.BoxModel.Margin.Top else 0.0
                let marginBottom = if hasVerticalMargins then child.style.BoxModel.Margin.Bottom else 0.0
                let marginBoxHeight = child.height + marginTop + marginBottom
                let yOffset =
                    match child.style.VerticalAlign with
                    | _ when child.style.Position = Absolute || child.style.Position = Fixed -> 0.0
                    | Some va when va = Browser.Style.Top -> marginTop
                    | Some va when va = Browser.Style.Bottom -> line.Height - child.height - marginBottom
                    | Some va when va = Browser.Style.TextTop ->
                        line.Baseline - textBaseline child.style + marginTop
                    | Some va when va = Browser.Style.TextBottom ->
                        let lineHeight = child.style.FontSize * (child.style.LineHeight |> Option.defaultValue 1.15)
                        let textBottomBelow = max 0.0 (lineHeight - textBaseline child.style)
                        line.Baseline + textBottomBelow - child.height - marginBottom
                    | Some va when va = Browser.Style.Middle ->
                        // Center the margin box at baseline + x-height/2 of the parent font.
                        let xh = 0.5 * child.style.FontSize
                        line.Baseline - xh / 2.0 - marginBoxHeight / 2.0 + marginTop
                    | Some (Browser.Style.VLength (v, u)) ->
                        // Baseline-aligned, then raised (positive) / lowered (negative).
                        (line.Baseline - baseline) - verticalAlignOffsetPx child.style v u + marginTop
                    | Some va when va = Browser.Style.Super ->
                        (line.Baseline - baseline) - 0.33 * child.style.FontSize + marginTop
                    | Some va when va = Browser.Style.Sub ->
                        (line.Baseline - baseline) + 0.2 * child.style.FontSize + marginTop
                    | _ -> line.Baseline - baseline + marginTop  // Baseline: border-box top = baseline - margin-box baseline + marginTop
                // Apply position: relative offsets
                let (relX, relY) =
                    match child.style.Position with
                    | Relative ->  // sticky handled below (natural pos at rest)
                        let l = child.style.Left |> Option.defaultValue 0.0
                        let t = child.style.Top |> Option.defaultValue 0.0
                        (l, t)
                    | _ -> (0.0, 0.0)
                let positioned = { child with x = padding.Left + leftOffset + xOffset + relX; y = lineY + yOffset + relY }
                positionedItems.Add(positioned)
            | LineBreak -> ()

        maxY <- max maxY (lineY + line.Height)
        let effectiveLineWidth = if firstIndent < 0.0 then max 0.0 (line.Width + firstIndent) else line.Width
        maxWidth <- max maxWidth (effectiveLineWidth + leftOffset)
        lineIdx <- lineIdx + 1

    let contentWidth = maxWidth + padding.Left + padding.Right
    // Out-of-flow boxes take no room in a line: a run of collapsible spaces, empty inlines and
    // a position:fixed / absolute box makes no line (reddit's alert outlets between its blocks
    // each made a 21px line).
    let contentHeight =
        let noLine (c: MLayoutBox) =
            isPhantomInline c || c.style.Position = Absolute || c.style.Position = Fixed
        if not children.IsEmpty && List.forall noLine children then padding.Top + padding.Bottom
        else maxY + padding.Bottom
    (contentWidth, contentHeight, positionedItems |> List.ofSeq)

/// Layout inline formatting context with float exclusions, returning positioned children and dimensions
let layoutInlineFormattingContextWithFloats
    (children: MLayoutBox list)
    (availWidth: float)
    (padding: BoxModel.Sides<float>)
    (textAlign: TextLayout.TextAlign)
    (floats: FloatExclusion list)
    : float * float * MLayoutBox list =
    layoutInlineFormattingContextWithFloatsAndLast children availWidth padding textAlign None floats

/// Layout inline formatting context, returning positioned children and dimensions (backward compatible)
let layoutInlineFormattingContext
    (children: MLayoutBox list)
    (availWidth: float)
    (padding: BoxModel.Sides<float>)
    (textAlign: TextLayout.TextAlign) : float * float * MLayoutBox list =
    layoutInlineFormattingContextWithFloats children availWidth padding textAlign []

let layoutInlineFormattingContextWithLast
    (children: MLayoutBox list)
    (availWidth: float)
    (padding: BoxModel.Sides<float>)
    (textAlign: TextLayout.TextAlign)
    (textAlignLast: TextLayout.TextAlign option)
    : float * float * MLayoutBox list =
    layoutInlineFormattingContextWithFloatsAndLast children availWidth padding textAlign textAlignLast []

/// An inline run whose flattening exposed block-level boxes (block-in-inline, CSS 2.1 §9.2.1.1):
/// the inline content around each block makes line boxes of its own and the block sits between
/// them. Laid out as inline items, each block (full width, often empty) filled a line of its own:
/// reddit's 13 empty partials made 273px of blank page.
let layoutInlineRunWithBlocks
    (flat: MLayoutBox list)
    (availWidth: float)
    (padding: BoxModel.Sides<float>)
    (textAlign: TextLayout.TextAlign)
    (textAlignLast: TextLayout.TextAlign option)
    : float * float * MLayoutBox list =
    let isBlockInRun (c: MLayoutBox) =
        c.tag <> "text" && not (isInlineLevel c)
        && c.style.Position <> Absolute && c.style.Position <> Fixed && c.style.Display <> DisplayNone
    if not (List.exists isBlockInRun flat) then
        layoutInlineFormattingContextWithLast flat availWidth padding textAlign textAlignLast
    else
        let items = ResizeArray<MLayoutBox>()
        let run = ResizeArray<MLayoutBox>()
        let mutable y = padding.Top
        let mutable maxWidth = 0.0
        let linePadding = { padding with Top = 0.0; Bottom = 0.0 }
        let flush () =
            if run.Count > 0 then
                let (w, h, placed) = layoutInlineFormattingContextWithLast (List.ofSeq run) availWidth linePadding textAlign textAlignLast
                for item in placed do items.Add({ item with y = item.y + y })
                y <- y + h
                maxWidth <- max maxWidth w
                run.Clear()
        for c in flat do
            if isBlockInRun c then
                flush ()
                let m = c.style.BoxModel.Margin
                y <- y + m.Top
                items.Add({ c with x = padding.Left + m.Left; y = y })
                y <- y + c.height + m.Bottom
                maxWidth <- max maxWidth (padding.Left + m.Left + c.width + m.Right + padding.Right)
            else run.Add c
        flush ()
        (maxWidth, y + padding.Bottom, List.ofSeq items)

let private absolutePercentage (child: MLayoutBox) property basis =
    match Map.tryFind property child.computed with
    | Some (Length (pct, "%")) -> Some (basis * pct / 100.0)
    | _ -> None

let private absoluteLength child property basis resolved =
    match absolutePercentage child property basis with
    | Some px -> Some px
    | None -> resolved

let private absolutePercentageSize (child: MLayoutBox) horizontal basis =
    let bm = child.style.BoxModel
    let property = if horizontal then "width" else "height"
    match absolutePercentage child property basis with
    | None -> None
    | Some size ->
        let minSize, maxSize =
            if horizontal then
                absoluteLength child "min-width" basis bm.MinWidth,
                absoluteLength child "max-width" basis bm.MaxWidth
            else
                absoluteLength child "min-height" basis bm.MinHeight,
                absoluteLength child "max-height" basis bm.MaxHeight
        let size = max (Option.defaultValue 0.0 minSize) (min (Option.defaultValue size maxSize) size)
        let edges =
            if horizontal then bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width
            else bm.Padding.Top + bm.Padding.Bottom + bm.Border.Top.Width + bm.Border.Bottom.Width
        Some (if bm.BoxSizing = ContentBox then size + edges else max edges size)

let private absoluteAxis origin available leading trailing leadingMargin trailingMargin leadingAuto trailingAuto
                         measuredSize percentageSize hasPreferredSize =
    let size = Option.defaultValue measuredSize percentageSize
    match leading, trailing with
    | Some start, Some finish ->
        // An explicit (including intrinsic keyword) size wins over stretching.
        let available = available - start - finish
        if hasPreferredSize || percentageSize.IsSome then
            let slack = available - size
            let margin =
                if leadingAuto && trailingAuto then max 0.0 (slack / 2.0)
                elif leadingAuto then slack - trailingMargin
                else leadingMargin
            Some (origin + start + margin), percentageSize
        else
            Some (origin + start + leadingMargin), Some (max 0.0 (available - leadingMargin - trailingMargin))
    | Some start, None -> Some (origin + start + leadingMargin), percentageSize
    | None, Some finish -> Some (origin + available - finish - trailingMargin - size), percentageSize
    | None, None -> None, percentageSize

/// An out-of-flow child aligns as the only flex item of its used size. Its
/// static-position rectangle uses the flex parent's content box, not its
/// absolute containing block (which may belong to a different ancestor).
let private absoluteFlexStaticPosition (parent: MLayoutBox) (child: MLayoutBox) width height =
    let p = parent.style.BoxModel
    let m = child.style.BoxModel.Margin
    let left = p.Border.Left.Width + p.Padding.Left
    let top = p.Border.Top.Width + p.Padding.Top
    let freeX = parent.width - left - p.Border.Right.Width - p.Padding.Right - width - m.Left - m.Right
    let freeY = parent.height - top - p.Border.Bottom.Width - p.Padding.Bottom - height - m.Top - m.Bottom
    let isRow, reversed =
        match parent.style.FlexDirection with
        | Some RowReverse -> true, true
        | Some Column -> false, false
        | Some ColumnReverse -> false, true
        | _ -> true, false
    let rtl = parent.style.Direction = Some "rtl"
    let mainReversed = reversed <> (isRow && rtl)
    let crossReversed = (parent.style.FlexWrap = Some WrapReverse) <> (not isRow && rtl)
    let mainFree, crossFree = if isRow then freeX, freeY else freeY, freeX
    let main =
        match parent.style.JustifyContent with
        | Some JustifyCenter -> mainFree / 2.0
        | Some (SpaceAround | SpaceEvenly) when mainFree >= 0.0 -> mainFree / 2.0
        | Some JustifyFlexEnd -> if mainReversed then 0.0 else mainFree
        | _ -> if mainReversed then mainFree else 0.0
    let cross =
        match child.style.AlignSelf |> Option.orElse parent.style.AlignItems with
        | Some AlignCenter -> crossFree / 2.0
        | Some AlignFlexEnd -> if crossReversed then 0.0 else crossFree
        | _ -> if crossReversed then crossFree else 0.0
    let x, y = if isRow then main, cross else cross, main
    left + x + m.Left, top + y + m.Top

/// Resolve percentages and insets after the containing block's used size is known.
let private computeAbsolutePosition (parent: MLayoutBox) (child: MLayoutBox) (containingBlock: ContainingBlock)
                                    absX absY viewportWidth viewportHeight =
    let cbX, cbY, cbWidth, cbHeight =
        if child.style.Position = Fixed then 0.0, 0.0, viewportWidth, viewportHeight
        else containingBlock.X, containingBlock.Y, containingBlock.Width, containingBlock.Height
    let style = child.style
    let bm = style.BoxModel
    let x, newWidth =
        absoluteAxis cbX cbWidth
            (absoluteLength child "left" cbWidth style.Left) (absoluteLength child "right" cbWidth style.Right)
            bm.Margin.Left bm.Margin.Right bm.MarginLeftAuto bm.MarginRightAuto child.width
            (absolutePercentageSize child true cbWidth) (style.Width.IsSome || style.WidthKeyword.IsSome)
    let y, newHeight =
        absoluteAxis cbY cbHeight
            (absoluteLength child "top" cbHeight style.Top) (absoluteLength child "bottom" cbHeight style.Bottom)
            bm.Margin.Top bm.Margin.Bottom bm.MarginTopAuto bm.MarginBottomAuto child.height
            (absolutePercentageSize child false cbHeight) (style.Height.IsSome || style.HeightKeyword.IsSome)
    let staticX, staticY =
        if (x.IsNone || y.IsNone) && (parent.style.Display = Flex || parent.style.Display = InlineFlex) then
            absoluteFlexStaticPosition parent child (Option.defaultValue child.width newWidth) (Option.defaultValue child.height newHeight)
        else child.x, child.y
    Option.defaultValue (absX + staticX) x, Option.defaultValue (absY + staticY) y, newWidth, newHeight

let private outOfFlowChildrenCache =
    System.Collections.Generic.Dictionary<obj, bool>(HashIdentity.Reference)
let private outOfFlowChildrenCacheLimit = 16384

let rec private positionAbsCore (box: MLayoutBox) (containingBlock: ContainingBlock) (parentAbsX: float) (parentAbsY: float) (viewportWidth: float) (viewportHeight: float) : struct (MLayoutBox * bool) =
    if box.children.IsEmpty then
        struct (box, false)
    else
        match outOfFlowChildrenCache.TryGetValue((box.children :> obj)) with
        | true, false -> struct (box, false)
        | _ ->
            // Compute this box's absolute position
            let absX = parentAbsX + box.x
            let absY = parentAbsY + box.y

            // Check if this box creates a new containing block (is positioned)
            let isPositioned =
                match box.style.Position with
                | Relative | Absolute | Fixed | Sticky -> true
                | Static -> false

            // A positioned ancestor establishes an absolute containing block at its
            // padding edges. The layout box itself includes its borders.
            let newContainingBlock =
                if isPositioned then
                    let b = box.style.BoxModel.Border
                    { X = absX + b.Left.Width; Y = absY + b.Top.Width
                      Width = max 0.0 (box.width - b.Left.Width - b.Right.Width)
                      Height = max 0.0 (box.height - b.Top.Width - b.Bottom.Width) }
                else
                    containingBlock

            let mutable anyChanged = false
            let mutable anyOutOfFlow = false
            let mutable processedRev : MLayoutBox list = []
            for child in box.children do
                let nextChild =
                    match child.style.Position with
                    | Absolute | Fixed ->
                        anyOutOfFlow <- true
                        anyChanged <- true
                        let (desiredAbsX, desiredAbsY, newWidth, newHeight) =
                            computeAbsolutePosition box child newContainingBlock absX absY viewportWidth viewportHeight
                        // Convert to local coordinates (relative to this box)
                        let localX = desiredAbsX - absX
                        let localY = desiredAbsY - absY
                        let w = newWidth |> Option.defaultValue child.width
                        let h = newHeight |> Option.defaultValue child.height
                        let resized =
                            match child.textPaint with
                            | MeasuredText _ -> withTextWidth child w
                            | _ -> child
                        // Its lines were laid out at the shrink-to-fit width; left + right widen the box
                        // here without laying it out again. Inline content aligned center / right moves
                        // by the share of the extra width that alignment gives it (every line was
                        // aligned within the old width, so this is exact): TodoMVC's centered filters
                        // (position:absolute; left:0; right:0) sat at the left over the item count.
                        let resized =
                            let extra = w - child.width
                            let shift =
                                match child.style.TextAlign with
                                | Some ("center" | "-webkit-center") -> extra / 2.0
                                | Some ("right" | "end" | "-webkit-right") -> extra
                                | _ -> 0.0
                            let inFlow c = c.style.Position <> Absolute && c.style.Position <> Fixed
                            let flowChildren = resized.children |> List.filter inFlow
                            if newWidth.IsSome && shift > 0.0 && not flowChildren.IsEmpty
                               && flowChildren |> List.forall isInlineLevel then
                                { resized with
                                    children = resized.children |> List.map (fun c -> if inFlow c then { c with x = c.x + shift } else c) }
                            else resized
                        // A single flex row centers/end-aligns against its used cross size,
                        // including a percentage height resolved only in this positioning pass.
                        let resized =
                            let extraHeight = h - child.height
                            let s = child.style
                            if extraHeight <> 0.0 && (s.Display = Flex || s.Display = InlineFlex)
                               && s.FlexDirection <> Some Column && s.FlexDirection <> Some ColumnReverse
                               && (s.FlexWrap |> Option.defaultValue NoWrap) = NoWrap then
                                let align = s.AlignItems |> Option.defaultValue AlignStretch
                                let children = resized.children |> List.map (fun item ->
                                    if item.style.Position = Absolute || item.style.Position = Fixed then item
                                    else
                                        match item.style.AlignSelf |> Option.defaultValue align with
                                        | AlignCenter -> { item with y = item.y + extraHeight / 2.0 }
                                        | AlignFlexEnd -> { item with y = item.y + extraHeight }
                                        | _ -> item)
                                { resized with children = children }
                            elif newHeight.IsSome && extraHeight <> 0.0 && (s.Display = Flex || s.Display = InlineFlex)
                                 && s.FlexDirection = Some Column
                                 && (s.FlexWrap |> Option.defaultValue NoWrap) = NoWrap then
                                let dy =
                                    match s.JustifyContent with
                                    | Some JustifyCenter -> extraHeight / 2.0
                                    | Some JustifyFlexEnd -> extraHeight
                                    | _ -> 0.0
                                if dy <> 0.0 then
                                    let children = resized.children |> List.map (fun item ->
                                        if item.style.Position = Absolute || item.style.Position = Fixed then item
                                        else { item with y = item.y + dy })
                                    { resized with children = children }
                                else resized
                            else resized
                        let positioned = { resized with x = localX; y = localY; width = w
                                                        height = if newHeight.IsSome then h else resized.height }
                        // The positioned element's absolute position is now (desiredAbsX, desiredAbsY)
                        // Its children see it as their parent at (desiredAbsX, desiredAbsY)
                        // But since positioned.x/y are local, absX for children = absX + localX = desiredAbsX
                        let struct (resChild, _) =
                            positionAbsCore positioned newContainingBlock absX absY viewportWidth viewportHeight
                        resChild
                    | _ ->
                        // Regular element - just recurse
                        let struct (resChild, childHasOutOfFlow) =
                            positionAbsCore child newContainingBlock absX absY viewportWidth viewportHeight
                        if childHasOutOfFlow then anyOutOfFlow <- true
                        if not (obj.ReferenceEquals(resChild, child)) then anyChanged <- true
                        resChild
                processedRev <- nextChild :: processedRev

            if outOfFlowChildrenCache.Count >= outOfFlowChildrenCacheLimit then
                outOfFlowChildrenCache.Clear()
            outOfFlowChildrenCache.[(box.children :> obj)] <- anyOutOfFlow
            if not anyChanged then
                struct (box, anyOutOfFlow)
            else
                let result = { box with children = List.rev processedRev }
                outOfFlowChildrenCache.[(result.children :> obj)] <- anyOutOfFlow
                struct (result, anyOutOfFlow)

/// Recursively position absolute/fixed elements in a layout tree.
/// Tracks absolute coordinates through recursion since the layout tree uses local coordinates.
let positionAbsoluteElements (box: MLayoutBox) (containingBlock: ContainingBlock) (parentAbsX: float) (parentAbsY: float) (viewportWidth: float) (viewportHeight: float) : MLayoutBox =
    let struct (res, _) = positionAbsCore box containingBlock parentAbsX parentAbsY viewportWidth viewportHeight
    res

/// Main incremental layout: walks tree, uses cache, skips clean subtrees.
///
/// Cache hit conditions:
///   1. Node not dirty
///   2. Subtree not dirty
///   3. Available width (from parent) unchanged
///
/// If any condition fails, re-layout this node. Children may still hit cache.
///
/// Optional optimization parameters:
///   - indexed: Pre-indexed stylesheet for O(1) selector lookup
///   - styleCache: Cache for deduplicating Style records
///   - ancestors: List of ancestor elements for descendant/child selectors
/// Relayouts of the children of display: contents elements, by nodeId. Those children are items of
/// the nearest box ancestor (a grid or flex container) but were laid out by the contents element,
/// with its style, ancestors and siblings; the container uses these to lay one out again at its
/// cell size (MDN's main.layout__content is display: contents around its grid's header and body).
type ContentsRelayoutEntry = {
    Canonical: bool
    Bidi: (bool * string option) option
    Context: Units.Context
    Parent: Map<string, Value>
    Sheet: StyleSheet
    Relayout: LayoutStats -> Cascade.StyleCache option -> float option -> float -> float voption -> LayoutCache -> MLayoutBox * LayoutCache
}
type ContentsRelayout = Map<int, ContentsRelayoutEntry>
let mutable private contentsChildRelayout : ContentsRelayout = Map.empty

/// The callback context belongs to the cache of the pass that laid out the contents wrapper.
let withContentsRelayout callbacks run =
    let previous = contentsChildRelayout
    contentsChildRelayout <- callbacks
    try
        let result = run ()
        result, contentsChildRelayout
    finally
        contentsChildRelayout <- previous

/// Hoisted contents and ambient subgrid tracks are not safely keyed by image-owner entries.
let mutable private selectiveImageUnsafe = false
/// What made this layout unsafe (the first site, with its node): for the layout trace.
let mutable private selectiveImageUnsafeReason = ""
let selectiveImageUnsafeThisLayout () = selectiveImageUnsafe
let selectiveImageUnsafeReasonThisLayout () = selectiveImageUnsafeReason
let private markSelectiveImageUnsafe (reason: string) =
    if not selectiveImageUnsafe then selectiveImageUnsafeReason <- reason
    selectiveImageUnsafe <- true

// CSS Grid 8.5: transpose the axes for column flow. The resulting cells are
// shared by track sizing, subgrid inheritance, and final item layout.
// CSS Grid 5.4 permits a limit on tracks added by authored indices.
// Resolve negative lines against the explicit grid before adding implicit tracks.
let private resolveGridLine line numTracks =
    let limit = max 1000 (numTracks + 1)
    let n = max (-limit) (min limit line)
    if n < 0 then numTracks + n + 1 else n - 1

// Resolve either axis's named and numeric edges before using it for
// track sizing or placement. The area-like form X prefers X-start
// / X-end, falling back to a line named X.
let private gridAxisPlacement lineNames startName endName (placement: Style.GridPlacement option) trackCount =
    let edge suffix name number =
        let named =
            name |> Option.bind (fun n ->
                match Map.tryFind (n + suffix) lineNames with
                | Some l -> Some l
                | None -> Map.tryFind n lineNames)
        match named with
        | Some l -> Some (l - 1)
        | None -> number |> Option.filter ((<>) 0) |> Option.map (fun n -> resolveGridLine n trackCount)
    let first = edge "-start" startName (placement |> Option.bind (fun p -> p.Start))
    let last = edge "-end" endName (placement |> Option.bind (fun p -> p.End))
    let span = placement |> Option.bind (fun p -> p.Span) |> Option.defaultValue 1 |> max 1 |> min (max 1000 trackCount)
    match first, last with
    | Some a, Some b -> Some (min a b), max 1 (abs (b - a))
    | Some a, None -> Some a, span
    | None, Some b -> Some (b - span), span
    | None, None -> None, span

/// The columns and rows named by grid-template-areas.
let private gridAreaExtent (style: Style.Style) =
    match style.GridTemplateAreas with
    | Some areas ->
        areas |> Map.fold (fun (cols, rows) _ (_, _, re, ce) -> max cols (ce - 1), max rows (re - 1)) (0, 0)
    | None -> 0, 0

/// An item's authored (column, column span, row, row span) before auto-placement.
let private gridItemPlacement (style: Style.Style) (item: Style.Style) explicitCols explicitRows =
    let area =
        match item.GridArea, style.GridTemplateAreas with
        | Some name, Some areas -> Map.tryFind name areas
        | _ -> None
    match area with
    | Some (rs, cs, re, ce) -> Some (cs - 1), max 1 (ce - cs), Some (rs - 1), max 1 (re - rs)
    | None ->
        let col, colSpan =
            gridAxisPlacement style.GridColumnLineNames item.GridColumnStartName item.GridColumnEndName item.GridColumn explicitCols
        let row, rowSpan =
            gridAxisPlacement style.GridRowLineNames item.GridRowStartName item.GridRowEndName item.GridRow explicitRows
        col, colSpan, row, rowSpan

let private placeGridItems flow explicitCols explicitRows subgridCols subgridRows
                           (items: (int option * int * int option * int)[]) =
    let columnFlow, dense =
        match flow with
        | Some GridAutoFlow.GridColumn -> true, false
        | Some GridAutoFlow.GridColumnDense -> true, true
        | Some GridAutoFlow.GridRowDense -> false, true
        | _ -> false, false
    let explicitMajor, explicitMinor =
        if columnFlow then explicitCols, explicitRows else explicitRows, explicitCols
    let oriented =
        if columnFlow then items
        else items |> Array.map (fun (col, colSpan, row, rowSpan) -> row, rowSpan, col, colSpan)
    let positions = Array.zeroCreate<int * int * int * int> items.Length
    let mutable firstMajor = 0
    let mutable firstMinor = 0
    let mutable endMajor = explicitMajor
    let mutable endMinor = explicitMinor
    let mutable widestAuto = 0
    for major, majorSpan, minor, minorSpan in oriented do
        match major with
        | Some start ->
            firstMajor <- min firstMajor start
            endMajor <- max endMajor (start + majorSpan)
        | None -> ()
        match minor with
        | Some start ->
            firstMinor <- min firstMinor start
            endMinor <- max endMinor (start + minorSpan)
        | None -> widestAuto <- max widestAuto minorSpan

    // Store intervals by major track, not one entry per spanned cell.
    let occupied = System.Collections.Generic.Dictionary<int, ResizeArray<int * int>>()
    let place index major majorSpan minor minorSpan =
        positions.[index] <- (major, majorSpan, minor, minorSpan)
        endMajor <- max endMajor (major + majorSpan)
        endMinor <- max endMinor (minor + minorSpan)
        for track in major .. major + majorSpan - 1 do
            let intervals =
                match occupied.TryGetValue track with
                | true, ranges -> ranges
                | _ ->
                    let ranges = ResizeArray<int * int>()
                    occupied.[track] <- ranges
                    ranges
            let last = intervals.Count - 1
            if last >= 0 && snd intervals.[last] = minor then
                intervals.[last] <- (fst intervals.[last], minor + minorSpan)
            else
                intervals.Add((minor, minor + minorSpan))
    let skipOccupied major majorSpan minor minorSpan =
        let mutable next = minor
        for track in major .. major + majorSpan - 1 do
            match occupied.TryGetValue track with
            | true, ranges ->
                for low, high in ranges do
                    if low < minor + minorSpan && high > next then next <- high
            | _ -> ()
        next

    // Fully positioned items reserve cells first, and may overlap one another.
    for i in 0 .. oriented.Length - 1 do
        match oriented.[i] with
        | Some major, majorSpan, Some minor, minorSpan -> place i major majorSpan minor minorSpan
        | _ -> ()

    // Items locked to a major track can extend the grid along the minor axis.
    let lockedEnd = System.Collections.Generic.Dictionary<int, int>()
    for i in 0 .. oriented.Length - 1 do
        match oriented.[i] with
        | Some major, majorSpan, None, minorSpan ->
            let mutable minor = firstMinor
            if not dense then
                match lockedEnd.TryGetValue major with
                | true, endTrack -> minor <- endTrack
                | _ -> ()
            let mutable next = skipOccupied major majorSpan minor minorSpan
            while next > minor do
                minor <- next
                next <- skipOccupied major majorSpan minor minorSpan
            place i major majorSpan minor minorSpan
            if not dense then lockedEnd.[major] <- minor + minorSpan
        | _ -> ()

    // Establish the minor extent before advancing the cursor. A span that
    // doesn't fit at the cursor wraps instead of extending into another track.
    endMinor <- max endMinor (firstMinor + widestAuto)
    let mutable major = firstMajor
    let mutable minor = firstMinor
    for i in 0 .. oriented.Length - 1 do
        match oriented.[i] with
        | None, majorSpan, givenMinor, minorSpan ->
            if dense then
                major <- firstMajor
                minor <- firstMinor
            match givenMinor with
            | Some start ->
                if start < minor then major <- major + 1
                minor <- start
                while skipOccupied major majorSpan minor minorSpan > minor do
                    major <- major + 1
            | None ->
                let mutable found = false
                while not found do
                    if minor + minorSpan > endMinor then
                        major <- major + 1
                        minor <- firstMinor
                    else
                        let next = skipOccupied major majorSpan minor minorSpan
                        found <- next = minor
                        minor <- next
            place i major majorSpan minor minorSpan
        | _ -> ()

    let firstCol, endCol, firstRow, endRow =
        if columnFlow then firstMajor, endMajor, firstMinor, endMinor
        else firstMinor, endMinor, firstMajor, endMajor
    // A subgrid cannot grow implicit tracks. On normal axes we just translate
    // indices past any implicit tracks before the first explicit track.
    let normalize inheritedCount first start span =
        if inheritedCount = 0 then start - first, span
        else
            let index = max 0 (min (inheritedCount - 1) start)
            let last = max (index + 1) (min inheritedCount (start + span))
            index, last - index
    for i in 0 .. positions.Length - 1 do
        let major, majorSpan, minor, minorSpan = positions.[i]
        let col, colSpan, row, rowSpan =
            if columnFlow then major, majorSpan, minor, minorSpan else minor, minorSpan, major, majorSpan
        let x, w = normalize subgridCols firstCol col colSpan
        let y, h = normalize subgridRows firstRow row rowSpan
        positions.[i] <- (x, w, y, h)
    firstCol, endCol, firstRow, endRow, positions

let private gridTracks firstTrack endTrack implicitTrack (explicitTracks: Style.GridTrackSize list) =
    let tracks = Array.create (endTrack - firstTrack) (implicitTrack |> Option.defaultValue Style.GridAuto)
    let mutable idx = -firstTrack
    for track in explicitTracks do
        tracks.[idx] <- track
        idx <- idx + 1
    tracks

/// The grid lines stay aligned when a subgrid sets its own gap: split the
/// difference equally across the two track edges at each internal gutter.
let private subgridTracks (axis: SubgridAxis) gap =
    let edge = (axis.Gutter - gap) / 2.0
    if edge = 0.0 && axis.Span = axis.Tracks.Length then axis.Tracks
    else
        Array.init axis.Span (fun i ->
            let before = if i = 0 then 0.0 else edge
            let after = if i + 1 = axis.Span then 0.0 else edge
            max 0.0 (axis.Tracks.[axis.First + i] + before + after))

/// Maximize non-flexible tracks before distributing fr. Redistribute the
/// unused part of each share as tracks reach their growth limits.
let private growGridTracks (sizes: float[]) (limits: float[]) freeSpace =
    let mutable free = freeSpace
    while free > 0.01 do
        let mutable count = 0
        for i in 0 .. sizes.Length - 1 do
            if sizes.[i] < limits.[i] - 0.01 then count <- count + 1
        if count = 0 then free <- 0.0
        else
            let share = free / float count
            for i in 0 .. sizes.Length - 1 do
                if sizes.[i] < limits.[i] - 0.01 then
                    let add = min share (limits.[i] - sizes.[i])
                    sizes.[i] <- sizes.[i] + add
                    free <- free - add

let private gridTrackOffsets (sizes: float[]) =
    let offsets = Array.zeroCreate<float> (sizes.Length + 1)
    for i in 0 .. sizes.Length - 1 do
        offsets.[i + 1] <- offsets.[i] + sizes.[i]
    offsets

let private gridTrackSpan (offsets: float[]) gap start span =
    offsets.[start + span] - offsets.[start] + gap * float (span - 1)

/// Min-content inline size of a grid's columns (CSS Grid 11.5 under a min-content
/// constraint): the items are placed as layout places them, each column takes its
/// widest single-column item, a spanning item widens the last column it spans
/// when the spanned columns and gutters are narrower, and the gutters are added.
/// An automatic repetition counts once; a fixed track keeps its size.
let private gridMinContentColumns (ctx: Units.Context) (b: MLayoutBox) (items: ResizeArray<MLayoutBox * float>) =
    let style = b.style
    let templateCount tracks =
        tracks |> List.sumBy (function Style.GridAutoFill pattern | Style.GridAutoFit pattern -> List.length pattern | _ -> 1)
    let colTemplate = style.GridTemplateColumns |> Option.defaultValue []
    let areaCols, areaRows = gridAreaExtent style
    let explicitCols = max (templateCount colTemplate) areaCols
    let explicitRows = max (templateCount (style.GridTemplateRows |> Option.defaultValue [])) areaRows
    let placements =
        Array.init items.Count (fun i -> gridItemPlacement style (fst items.[i]).style explicitCols explicitRows)
    let firstCol, endCol, _, _, positions = placeGridItems style.GridAutoFlow explicitCols explicitRows 0 0 placements
    let sizes = Array.zeroCreate<float> (max 0 (endCol - firstCol))
    let mutable index = -firstCol
    for track in colTemplate do
        match track with
        | Style.GridAutoFill pattern | Style.GridAutoFit pattern -> index <- index + List.length pattern
        | _ ->
            let rec fixedBase t =
                match t with
                | Style.GridPx px -> px
                | Style.GridMinMax (lower, _) -> fixedBase lower
                | _ -> 0.0
            if index >= 0 && index < sizes.Length then sizes.[index] <- fixedBase track
            index <- index + 1
    let gap =
        match intrinsicWidthAtZero ctx b "column-gap" with
        | Some px -> px
        | None -> style.ColumnGap |> Option.defaultValue 0.0
    for i in 0 .. items.Count - 1 do
        let col, span, _, _ = positions.[i]
        if span = 1 && col >= 0 && col < sizes.Length then sizes.[col] <- max sizes.[col] (snd items.[i])
    for i in 0 .. items.Count - 1 do
        let col, span, _, _ = positions.[i]
        if span > 1 && col >= 0 && col + span <= sizes.Length then
            let spanned = Array.sum sizes.[col .. col + span - 1] + gap * float (span - 1)
            let outer = snd items.[i]
            if outer > spanned then sizes.[col + span - 1] <- sizes.[col + span - 1] + outer - spanned
    Array.sum sizes + gap * float (max 0 (sizes.Length - 1))

/// Border-box min-content inline size, excluding the box's own preferred width.
let rec private minContentInlineSize (selectors: LayoutSelectors option) (ctx: Units.Context) (b: MLayoutBox) : float =
    // A row's automatic minimum is needed again when its parent is assigned
    // a width. Ancestors also ask recursively, through positioned copies of
    // the measured boxes. A node id alone is not a size key: a final layout
    // can have different line breaks, percentage bases or replaced sizes.
    match selectors with
    | Some memo when not b.children.IsEmpty && not (isReplacedTag b.tag) && b.tag <> "text" ->
        match memo.FlexMeasurements.TryGetValue b.nodeId with
        | true, m when (obj.ReferenceEquals(m.Box, b) ||
                        (obj.ReferenceEquals(m.Box.children, b.children) &&
                         obj.ReferenceEquals(m.Box.style, b.style) &&
                         obj.ReferenceEquals(m.Box.computed, b.computed) && m.Box.tag = b.tag))
                       && m.FontGeneration = Fonts.generation () && sameMeasureContext m.Context ctx ->
            match m.MinContentInlineSize with
            | ValueSome width -> width
            | ValueNone ->
                let width = computeMinContentInlineSize selectors ctx b
                m.MinContentInlineSize <- ValueSome width
                width
        | _ -> computeMinContentInlineSize selectors ctx b
    | _ -> computeMinContentInlineSize selectors ctx b

and private hasInlineSizeContainment (b: MLayoutBox) : bool =
    match b.style.ContainerType with
    | Some ct when ct = "inline-size" || ct = "size" -> true
    | _ ->
        match Map.tryFind "contain" b.computed with
        | Some (Keyword s) ->
            s.Split([| ' '; '\t'; '\r'; '\n' |], System.StringSplitOptions.RemoveEmptyEntries)
            |> Array.exists (fun t ->
                let lt = t.ToLowerInvariant()
                lt = "size" || lt = "inline-size" || lt = "strict")
        | _ -> false

and private computeMinContentInlineSize selectors (ctx: Units.Context) (b: MLayoutBox) : float =
    if b.tag = "text" then
        let indent = b.style.TextIndent |> Option.defaultValue 0.0
        match b.text with
        | Some text when b.style.WhiteSpace = Some "nowrap" ->
            let w = Browser.TextMetrics.measureTextForStyle b.style (TextLayout.applyTextTransform text b.style.TextTransform)
            if indent < 0.0 then max 0.0 (w + indent) else w
        | Some text ->
            let transformed = TextLayout.applyTextTransform text b.style.TextTransform
            if indent < 0.0 && Browser.TextMetrics.measureTextForStyle b.style transformed + indent <= 0.0 then
                0.0
            else
                let words = transformed.Split([| ' '; '\t'; '\n'; '\r' |], System.StringSplitOptions.RemoveEmptyEntries)
                words |> Array.fold (fun acc w -> max acc (Browser.TextMetrics.measureTextForStyle b.style w)) 0.0
        | None -> 0.0
    elif isReplacedTag b.tag then b.width
    elif hasInlineSizeContainment b then flexMainEdges true b
    else
        let flexRow =
            (b.style.Display = Flex || b.style.Display = InlineFlex)
            && b.style.FlexDirection <> Some Column && b.style.FlexDirection <> Some ColumnReverse
        let singleLine = flexRow && (b.style.FlexWrap |> Option.defaultValue NoWrap) = NoWrap
        // A grid's items sit in columns side by side: each column takes its widest item.
        let grid = (b.style.Display = Grid || b.style.Display = InlineGrid) && not b.style.SubgridColumns
        let gap = b.style.ColumnGap |> Option.orElse b.style.Gap |> Option.defaultValue 0.0
        let mutable size = 0.0
        let mutable first = true
        let gridItems = if grid then Some (ResizeArray<MLayoutBox * float>()) else None
        for c in b.children do
            if c.style.Display <> DisplayNone && c.style.Position <> Absolute && c.style.Position <> Fixed
               && c.tag <> "comment" && not ((flexRow || grid) && isWhitespaceOnly c) then
                let bm = c.style.BoxModel
                let replaced = isReplacedTag c.tag
                let relativeWidth = intrinsicWidthAtZero ctx c "width"
                let borderBox w = max (flexMainEdges true c) (flexBorderBox true c w)
                // CSS Sizing §5.2: cyclic percentages in a replaced box's
                // preferred/max width resolve against zero for min-content.
                let replacedWidth = if replaced then relativeWidth |> Option.map borderBox else None
                let preferred =
                    if relativeWidth.IsSome then replacedWidth
                    else c.style.Width |> Option.map (flexBorderBox true c)
                let contribution =
                    let isScrollContainer =
                        c.style.OverflowX |> Option.exists (fun o -> o <> Visible && o <> Clip)
                    if flexRow then
                        let content =
                            match replacedWidth with
                            | Some w -> w
                            | None when isScrollContainer && bm.MinWidth.IsNone && preferred.IsNone -> flexMainEdges true c
                            | None -> minContentInlineSize selectors ctx c
                        let natural = max content (preferred |> Option.defaultValue 0.0)
                        let basis = intrinsicFlexBasis true c (preferred |> Option.defaultValue natural)
                        flexContribution (c.style.FlexGrow |> Option.defaultValue 0.0)
                            (c.style.FlexShrink |> Option.defaultValue 1.0) basis natural
                    else
                        match preferred with
                        | Some w -> w
                        | None when grid && isScrollContainer && bm.MinWidth.IsNone -> flexMainEdges true c
                        | None -> minContentInlineSize selectors ctx c
                let maxWidth =
                    if replaced then intrinsicWidthAtZero ctx c "max-width" |> Option.orElse bm.MaxWidth
                    elif (intrinsicWidthAtZero ctx c "max-width").IsSome then None
                    else bm.MaxWidth
                let bounded = match maxWidth with Some w -> min contribution (borderBox w) | None -> contribution
                let minWidth = intrinsicWidthAtZero ctx c "min-width" |> Option.orElse bm.MinWidth
                let outer = (match minWidth with Some w -> max bounded (borderBox w) | None -> bounded) + bm.Margin.Left + bm.Margin.Right
                // §9.9.1.2/3: nowrap needs all items on the same line. A wrapping
                // row can place each on a line by itself.
                if grid then gridItems.Value.Add((c, outer))
                else size <- if singleLine then size + outer + (if first then 0.0 else gap) else max size outer
                first <- false
        if grid then size <- gridMinContentColumns ctx b gridItems.Value
        max size (gridFixedTrackFloor false ctx b) + flexMainEdges true b

let private intrinsicFlexWidth = 100000.0

// Box, grow, shrink, basis, minimum and maximum main size.
type private FlexItemMetrics = MLayoutBox * float * float * float * float * float

/// A row's first layout is definitive for out-of-flow or filtered children.
/// Normal items are measured, then published by their assigned-width layout.
/// A column fit-content probe only asks for a width and never publishes.
type private LayoutChildAtSize = float option -> float -> float voption -> LayoutCache -> MLayoutBox * LayoutCache

let private measureFlexChild (selectors: LayoutSelectors option) (canonical: bool)
                             (bidi: (bool * string option) option) (ctx: Units.Context)
                             (parent: Map<string, Value>) (sheet: StyleSheet) (id: NodeId)
                             (nodeOpt: DomNode option) (childStyleInv: bool) (childSlottedInv: bool)
                             (isMeasurement: MLayoutBox -> bool) (layout: LayoutChildAtSize) (published: LayoutCache) =
    let canMemo =
        bidi.IsNone && parentGridColumns.IsNone &&
        parentGridRows.IsNone && animStyleOverrides.IsEmpty
    let cached =
        match selectors with
        | Some memo when canMemo ->
            match memo.FlexMeasurements.TryGetValue id with
            | true, m when m.Canonical = canonical
                           && m.FontGeneration = Fonts.generation ()
                           && sameLayoutContext m.UsesPositionedCB m.Context ctx
                           && obj.ReferenceEquals(m.Sheet, sheet)
                           && (obj.ReferenceEquals(m.Containers, containerStack) || m.Containers = containerStack)
                           && (obj.ReferenceEquals(m.Parent, parent) || m.Parent = parent)
                           && ((m.Session = memo.Session && m.StyleInvalidated = childStyleInv && m.SlottedSelfInvalidated = childSlottedInv)
                               || (match nodeOpt with
                                   | Some n -> not n.dirty && not n.subtreeDirty && not childStyleInv && not childSlottedInv
                                   | None -> false)) -> ValueSome m
            | _ -> ValueNone
        | _ -> ValueNone
    match cached with
    | ValueSome m when isMeasurement m.Box ->
        if m.UsesPositionedCB then subtreeUsesPositionedCB <- true
        m.UnsafeReason |> Option.iter markSelectiveImageUnsafe
        m.Box, published
    | _ ->
        let savedPosCb = subtreeUsesPositionedCB
        subtreeUsesPositionedCB <- false
        let unsafeBefore = selectiveImageUnsafe
        // A display:contents grid item also publishes its relayout callback.
        // Keep that side table transactional alongside the persistent box map.
        let callbacks = contentsChildRelayout
        let mutable publish = false
        let deltaStart = flexDeltaLog.Count
        flexMeasureDepth <- flexMeasureDepth + 1
        try
            let box, writes = layout None intrinsicFlexWidth ValueNone published
            let itemUsesPosCB = subtreeUsesPositionedCB
            if not (isMeasurement box) then
                match selectors with
                | Some memo -> memo.FlexMeasurements.Remove id |> ignore
                | None -> ()
                publish <- true
                let writes =
                    if flexMeasureDepth = 1 && flexDeltaLog.Count > deltaStart then
                        let mutable c = writes
                        for i = deltaStart to flexDeltaLog.Count - 1 do
                            match flexDeltaLog.[i] with
                            | DeltaGroup _ as g -> c <- replayFlexCacheDelta g c
                            | DeltaEmpty | DeltaOne _ -> ()
                        flexDeltaLog.RemoveRange(deltaStart, flexDeltaLog.Count - deltaStart)
                        c
                    else writes
                box, writes
            else
                match selectors with
                | Some memo when canMemo ->
                    let unsafeReason =
                        if not unsafeBefore && selectiveImageUnsafe then Some selectiveImageUnsafeReason
                        else None
                    if memo.FlexMeasurements.Count >= 4096 && not (memo.FlexMeasurements.ContainsKey id) then
                        memo.FlexMeasurements.Clear()
                    memo.FlexMeasurements.[id] <- { Box = box; MinContentInlineSize = ValueNone; Context = ctx; Parent = parent; Sheet = sheet
                                                    Containers = containerStack
                                                    FontGeneration = Fonts.generation (); UsesPositionedCB = itemUsesPosCB; UnsafeReason = unsafeReason
                                                    Session = memo.Session; Canonical = canonical
                                                    StyleInvalidated = childStyleInv; SlottedSelfInvalidated = childSlottedInv }
                | Some memo ->
                    memo.FlexMeasurements.Remove id |> ignore
                | _ -> ()
                box, published
        finally
            flexMeasureDepth <- flexMeasureDepth - 1
            subtreeUsesPositionedCB <- savedPosCb || subtreeUsesPositionedCB
            if not publish then
                contentsChildRelayout <- callbacks
                if flexDeltaLog.Count > deltaStart then
                    flexDeltaLog.RemoveRange(deltaStart, flexDeltaLog.Count - deltaStart)

type private SelectorProjection = Shallow | SiblingChildren | Deep

/// The style context of each shadow host's own tree, by shadow root id, recorded when layout
/// enters the shadow tree: the nodes assigned to a slot of that tree are styled by the host's
/// tree (CSS Scoping §3.2), not by the shadow root's sheets.
let private hostTreeStyles =
    System.Collections.Generic.Dictionary<int, StyleSheet * Cascade.IndexedStylesheet option * Cascade.StyleCache option * SelectorProjection * bool * bool * bool>()

/// Per shadow root, its host's cascade element: the object in its shadow tree's ancestor
/// lists, which :host matches (Cascade.MatchContext.ShadowHost).
let private shadowHostElements = System.Collections.Generic.Dictionary<int, Dom.Element>()

let private shadowHostOf (node: DomNode) =
    match MutableDom.shadowRootOf node with
    | Some root ->
        match shadowHostElements.TryGetValue root.id with
        | true, host -> Some host
        | _ -> None
    | None -> None

let private selectorProjection sheet =
    if Cascade.stylesheetUsesHas sheet then Deep
    elif Cascade.siblingReadsChildren sheet then SiblingChildren
    else Shallow

/// A shadow root's style sheet (its <style> children, then adopted sheets), indexed. Components repeat the same
/// style text in every instance (reddit: hundreds of Lit hosts), so the parsed and indexed sheet
/// is shared by text; the index does not depend on the viewport (media rules are matched later).
type private ShadowSheet =
    { Sheet: StyleSheet; Indexed: Cascade.IndexedStylesheet; Projection: SelectorProjection
      /// The ::slotted() selectors of the sheet's rules: (selector before ::slotted, its
      /// argument, the selector's specificity, the rule's declarations), in rule order.
      Slotted: (CssParser.Selector * CssParser.Selector * Cascade.Specificity * CssParser.Declaration list) list
      /// Pre-filtered :host / :host() / :host-context() rules from authored NormalRules.
      HostRules: (CssParser.Selector list * CssParser.Declaration list) list
      Features: Cascade.SelectorFeatures }

let rec private isHostSelector (sel: CssParser.Selector) =
    match sel with
    | CssParser.WithPseudoClass (_, (CssParser.Host | CssParser.HostFn _ | CssParser.HostContext _)) -> true
    | CssParser.WithPseudoClass (base', _) -> isHostSelector base'
    | _ -> false

let private hostRulesOf (authored: StyleSheet) =
    authored |> List.choose (fun item ->
        match item with
        | CssParser.NormalRule rule ->
            let hostSels = rule.Selectors |> List.filter isHostSelector
            if hostSels.IsEmpty then None
            else Some (hostSels, rule.Declarations)
        | _ -> None)

let rec private trySplitSlotted = function
    | CssParser.WithPseudoElement (prefix, CssParser.Slotted argument) -> Some (prefix, argument)
    | CssParser.Combined (left, comb, right) ->
        match trySplitSlotted right with
        | Some (rightPrefix, argument) -> Some (CssParser.Combined (left, comb, rightPrefix), argument)
        | None -> None
    | _ -> None

let private slottedRulesOf (sheet: StyleSheet) =
    sheet |> List.collect (fun item ->
        match item with
        | CssParser.NormalRule rule ->
            rule.Selectors |> List.choose (fun sel ->
                match trySplitSlotted sel with
                | Some (prefix, argument) ->
                    Some (prefix, argument, Cascade.specificity sel, rule.Declarations)
                | None -> None)
        | _ -> [])

let private parsedStyleByText = System.Collections.Generic.Dictionary<string, StyleSheet>(System.StringComparer.Ordinal)
let private shadowSheetsByText = System.Collections.Generic.Dictionary<string, ShadowSheet>()

/// The user-agent rules, which apply in every tree (a shadow tree's sheet is its <style>
/// elements and these; without them `style`, `[hidden]` and the rest kept their initial display).
let mutable private shadowUaRules : CssParser.StyleSheet option = None
let private userAgentRules () =
    match shadowUaRules with
    | Some rules -> rules
    | None ->
        let rules = CssParser.parse UserAgentCss.css
        shadowUaRules <- Some rules
        rules

let private shadowSheetOfWithTrace (traceOpt: (string -> unit) option) (root: DomNode) : ShadowSheet =
    match root.shadowStyles with
    | Some cached -> cached :?> ShadowSheet
    | None ->
        let inlineParts =
            root.children |> List.choose (fun child ->
                match MutableDom.inlineStyleText child with
                | Some text when text <> "" ->
                    let media =
                        match MutableDom.getAttribute child "media" with
                        | Some media when media <> "" && media.ToLowerInvariant() <> "all" -> Some media
                        | _ -> None
                    Some (text, media)
                | _ -> None)
        let parts =
            match MutableDom.adoptedStyleSources root with
            | [] -> inlineParts
            | adopted -> inlineParts @ adopted
        let key = parts |> List.map (fun (text, media) -> (defaultArg media "") + "\u0001" + text) |> String.concat "\u0000"
        let shared =
            match shadowSheetsByText.TryGetValue key with
            | true, found -> found
            | _ ->
                let t0 = if traceOpt.IsSome then Stopwatch.GetTimestamp() else 0L
                let authored =
                    parts |> List.collect (fun (text, media) ->
                        let rules =
                            match parsedStyleByText.TryGetValue text with
                            | true, parsed -> parsed
                            | _ ->
                                let parsed = CssParser.parse text
                                if parsedStyleByText.Count > 4096 then parsedStyleByText.Clear()
                                parsedStyleByText.[text] <- parsed
                                parsed
                        match media with
                        | Some media -> [ CssParser.MediaRule { Query = media; Items = rules } ]
                        | None -> rules)
                let tParse = if traceOpt.IsSome then Stopwatch.GetTimestamp() else 0L
                let ua = userAgentRules ()
                let sheet = ua @ authored
                let indexed = Cascade.indexStylesheetWithOrigins sheet ua.Length 0
                let tIndex = if traceOpt.IsSome then Stopwatch.GetTimestamp() else 0L
                let projection = selectorProjection sheet
                let features = Cascade.stylesheetSelectorFeatures sheet
                let made = { Sheet = sheet; Indexed = indexed; Projection = projection
                             Slotted = slottedRulesOf authored; HostRules = hostRulesOf authored
                             Features = features }
                let tEnd = if traceOpt.IsSome then Stopwatch.GetTimestamp() else 0L
                match traceOpt with
                | Some trace ->
                    let totalMs = float (tEnd - t0) * 1000.0 / float Stopwatch.Frequency
                    if totalMs >= 5.0 then
                        let totalChars = parts |> List.sumBy (fun (t, _) -> t.Length)
                        let parseMs = float (tParse - t0) * 1000.0 / float Stopwatch.Frequency
                        let indexMs = float (tIndex - tParse) * 1000.0 / float Stopwatch.Frequency
                        let featuresMs = float (tEnd - tIndex) * 1000.0 / float Stopwatch.Frequency
                        trace (sprintf "shadow-sheet root=#%d styles=%d chars=%d rules=%d parseMs=%.1f indexMs=%.1f featuresMs=%.1f"
                            root.id parts.Length totalChars authored.Length parseMs indexMs featuresMs)
                | None -> ()
                if shadowSheetsByText.Count > 4096 then shadowSheetsByText.Clear()
                shadowSheetsByText.[key] <- made
                made
        if shared.Features.HostContextAttrs.Count > 0 then
            for a in shared.Features.HostContextAttrs do root.hooks.hostContextAttrs.Add a |> ignore
        if shared.Features.HostContextUsesDefined then root.hooks.hostContextUsesDefined <- true
        if shared.Features.HostContextUsesStyle then root.hooks.hostContextUsesStyle <- true
        root.shadowStyles <- Some (box shared)
        shared

let private shadowSheetOf (root: DomNode) : ShadowSheet =
    shadowSheetOfWithTrace None root

let shadowSheetFeatures (sr: DomNode) : Cascade.SelectorFeatures option =
    if sr.shadowStyles.IsSome then Some (shadowSheetOf sr).Features
    else None

let shadowRootMayAffectProperty (sr: DomNode) (forHost: bool) (propName: string) : bool =
    let sheet = shadowSheetOf sr
    let declMatches (decls: CssParser.Declaration list) =
        decls |> List.exists (fun d ->
            let p = d.Property.ToLowerInvariant()
            p = propName || p = "all"
            || (propName.StartsWith("--") && p.StartsWith("--"))
            || (propName.StartsWith("overflow-") && p = "overflow")
            || (propName.StartsWith("flex-") && p = "flex"))
    if forHost then
        sheet.HostRules |> List.exists (fun (_, decls) -> declMatches decls)
    else
        sheet.Slotted |> List.exists (fun (_, _, _, decls) -> declMatches decls)

let rec private layoutNodeInContext canonical projection
    (node: DomNode)
    (assignedWidthReference: float option)
    (availWidth: float)
    (assignedHeight: float voption)
    (parentComputed: Map<string, Value>)
    (stylesheet: StyleSheet)
    (ctx: Units.Context)
    (cache: LayoutCache)
    (stats: LayoutStats)
    (siblingCtx: Cascade.SiblingContext option)
    (indexed: Cascade.IndexedStylesheet option)
    (styleCache: Cascade.StyleCache option)
    (ancestors: Dom.Element list)
    (precedingSiblings: Dom.Element list)
    (followingSiblings: Dom.Element list)
    (ancestorSibCtxs: Cascade.AncestorSiblings list)
    (ancestorBloomLo: int64)
    (ancestorBloomHi: int64)
    (blockifyAsFlexGridItem: bool)
    (bidiOverrideContext: (bool * string option) option)
    (hostLightInvalidated: bool)
    (hostSlottedInvalidated: bool) : MLayoutBox * LayoutCache =

    // --- Cache check ---
    let cached = Map.tryFind node.id cache
    let targetLayoutCtx = layoutContextKey assignedWidthReference ctx
    let forThisWidth (entry: CacheEntry) =
        entry :: entry.alternates
        |> List.tryFind (fun e -> e.availableWidth = availWidth && e.assignedHeight = assignedHeight
                                  && e.blockifiedAsItem = blockifyAsFlexGridItem
                                  && sameLayoutContext e.usesPositionedCB e.layoutContext targetLayoutCtx
                                  && e.containers = containerStack)
    let animated = Map.containsKey node.id animStyleOverrides
    // Inputs a subtree reads that live outside the key: see `thisPass`.
    let moduleStateInUse = parentGridColumns.IsSome || parentGridRows.IsSome
    let keepCleanForStore = not node.dirty && not node.subtreeDirty && not styleInvalidated && not slottedSelfInvalidated && not animated && not moduleStateInUse
    let registrations =
        match indexed with
        | Some idx -> idx.CustomProperties
        | None -> Map.empty
    let curParentInherited =
        if parentComputed.IsEmpty then parentComputed
        else Cascade.inheritedLayerOf registrations parentComputed
    let sameEntryParent (entry: CacheEntry) =
        if entry.readsNonInheritedParent then
            obj.ReferenceEquals(entry.parentComputed, parentComputed) || entry.parentComputed = parentComputed
        else
            obj.ReferenceEquals(entry.parentInherited, curParentInherited) || entry.parentInherited = curParentInherited
    let unchanged =
        if not node.dirty && not node.subtreeDirty && not animated && not styleInvalidated && not slottedSelfInvalidated && not moduleStateInUse then
            match cached |> Option.bind forThisWidth with
            | Some entry when entry.fontGeneration = Browser.Fonts.generation ()
                              && obj.ReferenceEquals(entry.stylesheet, stylesheet)
                              && sameEntryParent entry -> Some entry
            | _ -> None
        else None
    // Within a pass a result stands even on a dirty node: nothing changes between the calls.
    // Container and subgrid sizes reach the subtree through module state, not through the key.
    let thisPass =
        if unchanged.IsSome || animated || moduleStateInUse then None
        else
            match cached with
            | Some current when current.pass = layoutPass -> forThisWidth current
            | _ -> None
    let canMemoFinal =
        bidiOverrideContext.IsNone && not moduleStateInUse && not animated && not slottedSelfInvalidated
    let flexFinalHit =
        if unchanged.IsSome || thisPass.IsSome || not canMemoFinal then None
        else
            match stats.selectors with
            | Some memo ->
                let fontGen = Browser.Fonts.generation ()
                match memo.FlexFinalMemo.TryGetValue node.id with
                | true, entries ->
                    entries |> List.tryFind (fun e ->
                        e.AvailableWidth = availWidth
                        && e.AssignedWidthReference = assignedWidthReference
                        && e.AssignedHeight = assignedHeight
                        && e.BlockifiedAsItem = blockifyAsFlexGridItem
                        && e.FontGeneration = fontGen
                        && obj.ReferenceEquals(e.Sheet, stylesheet)
                        && (obj.ReferenceEquals(e.Containers, containerStack) || e.Containers = containerStack)
                        && (obj.ReferenceEquals(e.Parent, parentComputed) || e.Parent = parentComputed)
                        && ((e.Session = memo.Session
                             && e.StyleInvalidated = styleInvalidated
                             && (if flexMeasureDepth > 0 then sameMeasureContext e.Context ctx else sameLayoutContext e.UsesPositionedCB e.Context ctx))
                            || (flexMeasureDepth > 0
                                && e.Canonical = canonical
                                && not node.dirty && not node.subtreeDirty
                                && not styleInvalidated && not slottedSelfInvalidated
                                && sameLayoutContext e.UsesPositionedCB e.Context ctx)))
                | _ -> None
            | None -> None
    match unchanged, thisPass, flexFinalHit with
    | Some entry, _, _ ->
        // Cache hit! Skip entire subtree.
        stats.cacheHits <- stats.cacheHits + 1
        if entry.usesPositionedCB then subtreeUsesPositionedCB <- true
        // Debug: printfn "  #%d: CACHE HIT" node.id
        ({ entry.box with recomputed = false }, cache)
    | None, Some entry, _ ->
        stats.cacheHits <- stats.cacheHits + 1
        if entry.usesPositionedCB then subtreeUsesPositionedCB <- true
        (entry.box, cache)
    | None, None, Some entry ->
        if entry.UsesPositionedCB then subtreeUsesPositionedCB <- true
        entry.UnsafeReason |> Option.iter markSelectiveImageUnsafe
        stats.cacheHits <- stats.cacheHits + 1
        let outCache =
            if flexMeasureDepth > 0 then
                flexDeltaLog.Add(entry.CacheDelta)
                cache
            else
                replayFlexCacheDelta entry.CacheDelta cache
        (entry.Box, outCache)
    | None, None, None ->
        stats.layoutsComputed <- stats.layoutsComputed + 1
        match stats.traceMiss with
        | None -> ()
        | Some trace ->
            // First blocker, not mutually exclusive causes. An absent entry cannot
            // have been rescued by more precise selector invalidation.
            let reason =
                if cached.IsNone then "absent"
                elif node.dirty then "dirty"
                elif styleInvalidated then "ancestor"
                elif slottedSelfInvalidated then "slotted"
                elif node.subtreeDirty then "descendant"
                elif animated then "animated"
                elif moduleStateInUse then "container/subgrid"
                else
                    match forThisWidth cached.Value with
                    | None ->
                        let hasOtherCtx =
                            cached.Value :: cached.Value.alternates
                            |> List.exists (fun e -> e.availableWidth = availWidth && e.assignedHeight = assignedHeight
                                                     && e.blockifiedAsItem = blockifyAsFlexGridItem
                                                     && e.containers = containerStack
                                                     && e.layoutContext.ContainingWidth = assignedWidthReference)
                        if hasOtherCtx then "context" else "width/blockify"
                    | Some entry when entry.fontGeneration <> Browser.Fonts.generation () -> "font"
                    | Some entry when not (obj.ReferenceEquals(entry.stylesheet, stylesheet)) -> "sheet"
                    | _ -> "inheritance"
            trace node reason

        let isComment =
            match node.kind with
            | CommentNode _ -> true
            | _ -> false
        let includeSelectorDescendants = projection = Deep

        // Compute style - use indexed/cached path if available
        let elem =
            match node.kind with
            | CommentNode _ -> Unchecked.defaultof<Dom.Element>
            | TextNode text -> Dom.Text text
            | ElementNode _ ->
                match stats.selectors with
                | Some memo when includeSelectorDescendants -> projectDeep memo node
                | _ -> toCascadeElement includeSelectorDescendants node
        // Selectors-4 :empty — significant children only: whitespace-only text and
        // comments do not prevent a match. (ChildCount feeds only the :empty pseudo.)
        let isRoot = ancestors.IsEmpty && siblingCtx.IsNone
        let nodeShadowHost = shadowHostOf node
        let matchContext () =
            let children = MutableDom.effectiveChildren node
            let significant c =
                match c.kind with
                | MutableDom.CommentNode _ -> false
                | MutableDom.TextNode t -> not (System.String.IsNullOrWhiteSpace t)
                | _ -> true
            Some {
                Cascade.Ancestors = ancestors
                Cascade.AncestorSiblingCtxs = ancestorSibCtxs
                Cascade.PrecedingSiblings = precedingSiblings
                Cascade.FollowingSiblings = followingSiblings
                Cascade.SiblingCtx = siblingCtx
                Cascade.ChildCount = if children |> List.exists significant then 1 else 0
                Cascade.IsRoot = isRoot
                Cascade.HasFocusedDescendant = node.focusedDescendants <> 0
                Cascade.ShadowHost = nodeShadowHost
                Cascade.AncestorBloom = if nodeShadowHost.IsSome then ValueNone else ValueSome (ancestorBloomLo, ancestorBloomHi)
            }
        // Update context with containing width for percentage resolution and the
        // nearest eligible query-container sizes for cq* units.
        let ctxWithContaining =
            { ctx with
                // The intrinsic-measuring sentinel is no containing width: a percentage of an
                // indefinite size behaves as auto (CSS Sizing 3, cyclic percentages). Resolving
                // width:100% against it made a flex item 100000px wide while measuring.
                ContainingWidth =
                    match assignedWidthReference with
                    | Some _ -> assignedWidthReference
                    | None -> if availWidth >= 50000.0 then None else Some availWidth
                QueryContainerWidth = queryContainerWidth ()
                QueryContainerHeight = queryContainerHeight () }
        let styleStart = if stats.traceProfile then Stopwatch.GetTimestamp() else 0L
        let mutable nodeReadsNonInherited = false
        let (style, computedMap) =
            if isComment then
                (Style.Style.defaults, parentComputed)
            else
                match indexed, styleCache with
                | Some idx, Some sc when (match elem with Dom.Text _ -> true | _ -> false) ->
                    // No selector projection, sibling context, or match-cache entry for text.
                    let resolveStart = if stats.traceProfile then Stopwatch.GetTimestamp() else 0L
                    let res = Cascade.resolveCascadedCached ctxWithContaining idx elem parentComputed sc Map.empty
                    if stats.traceProfile then stats.styleResolveTicks <- stats.styleResolveTicks + elapsedTicks resolveStart
                    res
                | Some idx, Some sc ->
                    let select () =
                        match stats.traceEvaluation with
                        | Some record -> record node canonical (not idx.ContainerRules.IsEmpty && not containerStack.IsEmpty)
                        | None -> ()
                        Cascade.cascadeIndexedElementTraced stats.candidateTrace ctxWithContaining idx elem (Some node.interactiveState) siblingCtx (matchContext ()) containerStack
                    let cascadeStart = if stats.traceProfile then Stopwatch.GetTimestamp() else 0L
                    let cascaded =
                        match stats.selectors with
                        | Some memo when canonical && (idx.ContainerRules.IsEmpty || containerStack.IsEmpty) ->
                            match memo.Cascades.TryGetValue node.id with
                            | true, prior ->
                                stats.matchReuses <- stats.matchReuses + 1
                                prior
                            | _ ->
                                let result = select ()
                                memo.Cascades.[node.id] <- result
                                result
                        | Some memo when canonical ->
                            match memo.ContainerCascades.TryGetValue node.id with
                            | true, (priorContainers, prior)
                                when obj.ReferenceEquals(priorContainers, containerStack) || priorContainers = containerStack ->
                                stats.matchReuses <- stats.matchReuses + 1
                                prior
                            | _ ->
                                let result = select ()
                                memo.ContainerCascades.[node.id] <- (containerStack, result)
                                result
                        | _ -> select ()
                    if stats.traceProfile then stats.cascadeTicks <- stats.cascadeTicks + elapsedTicks cascadeStart
                    if Cascade.readsNonInheritedParent cascaded then nodeReadsNonInherited <- true
                    let resolveStart = if stats.traceProfile then Stopwatch.GetTimestamp() else 0L
                    let res = Cascade.resolveCascadedCached ctxWithContaining idx elem parentComputed sc cascaded
                    if stats.traceProfile then stats.styleResolveTicks <- stats.styleResolveTicks + elapsedTicks resolveStart
                    res
                | _ ->
                    // Standard path: full cascade
                    nodeReadsNonInherited <- true
                    Cascade.computeElementStyleResolved ctxWithContaining stylesheet elem parentComputed (Some node.interactiveState) siblingCtx (matchContext ())
        if stats.traceProfile then
            stats.styleTicks <- stats.styleTicks + elapsedTicks styleStart

        // Declarations of a shadow tree's rules that reach this element from outside its own tree
        // (:host, ::slotted()) override the UA defaults; the element's own tree (its author rules
        // and style attribute) wins over them unless the declaration is !important (CSS Scoping 1
        // §3.3: the inner context loses for normal declarations).
        let mergeShadowRules rules (style, computedMap) =
            let matched =
                rules
                |> List.collect (fun (spec, decls: CssParser.Declaration list) -> decls |> List.map (fun d -> spec, d))
                |> List.mapi (fun i (spec, d: CssParser.Declaration) ->
                    { Cascade.Property = d.Property; Cascade.Value = d.Value
                      Cascade.Specificity = spec; Cascade.Order = i
                      Cascade.Important = d.Important; Cascade.LayerOrder = -1; Cascade.Origin = Cascade.Author })
            if matched.IsEmpty then (style, computedMap)
            else
                let cascaded = Cascade.cascade matched
                if Cascade.readsNonInheritedParent cascaded then nodeReadsNonInherited <- true
                let outerDeclared =
                    match indexed with
                    | Some idx ->
                        Cascade.authorDeclaredIndexed ctxWithContaining idx elem (Some node.interactiveState) siblingCtx (matchContext ()) containerStack
                    | None -> Map.empty
                let important = matched |> List.filter (fun d -> d.Important) |> List.map (fun d -> d.Property) |> Set.ofList
                let merged =
                    Map.fold (fun acc k v ->
                        match Map.tryFind k outerDeclared with
                        | Some _ when not (Set.contains k important) -> acc
                        | _ -> Map.add k v acc) computedMap cascaded
                let computed =
                    Cascade.computeStyle merged parentComputed (Dom.Node.tagName elem) (Some elem)
                    |> Cascade.resolvePendingShorthands parentComputed |> Cascade.canonicalizeFontSize ctx |> Cascade.canonicalizeLineHeight ctx
                (Cascade.valueToStyle ctx computed, computed)

        // Apply :host styles from shadow stylesheet if this element has a shadow root
        let (style, computedMap) =
            match node.shadowRoot with
            | Some sr ->
                let shadowSheet = shadowSheetOfWithTrace stats.traceShadowSheet sr
                // The host's rules are matched with the host as :host (its arguments and any
                // other pseudo-class of the compound count) and keep their specificity.
                let hostRules =
                    if shadowSheet.HostRules.IsEmpty then []
                    else
                        let hostCtx = matchContext () |> Option.map (fun c -> { c with Cascade.ShadowHost = Some elem })
                        shadowSheet.HostRules |> List.choose (fun (hostSels, decls) ->
                            hostSels
                            |> List.filter (Cascade.matches elem (Some node.interactiveState) siblingCtx hostCtx)
                            |> List.map Cascade.specificity
                            |> function
                                | [] -> None
                                | specs -> Some (List.fold Cascade.Specificity.max Cascade.Specificity.zero specs, decls))
                mergeShadowRules hostRules (style, computedMap)
            | None -> (style, computedMap)

        // ::slotted() rules of every shadow tree the element is slotted into, along its flattened
        // slot chain (a slot assigned to a slot of another host), innermost tree first: an outer
        // tree's rules then win over an inner one's. A slot is never matched itself: flattening
        // replaces it by what is assigned to it.
        let (style, computedMap) =
            match node.kind, node.parent with
            | ElementNode ("slot", _, _, _), _ when node.namespaceKind = Dom.HTML -> (style, computedMap)
            | ElementNode _, Some parent when parent.shadowRoot.IsSome ->
                let rec chain (current: DomNode) acc =
                    match MutableDom.assignedSlot current with
                    | Some slot -> chain slot (slot :: acc)
                    | None -> acc
                chain node []
                |> List.fold (fun state slot ->
                    match MutableDom.shadowRootOf slot with
                    | Some root ->
                        let slotted = (shadowSheetOf root).Slotted
                        if slotted.IsEmpty then state
                        else
                            let slotElem = toCascadeElement false slot
                            let hostOpt =
                                match shadowHostElements.TryGetValue root.id with
                                | true, hostElem -> Some hostElem
                                | _ -> None
                            let rec shadowAncestors (cur: DomNode option) =
                                match cur with
                                | None -> []
                                | Some n when obj.ReferenceEquals(n, root) -> Option.toList hostOpt
                                | Some n ->
                                    match n.kind with
                                    | ElementNode _ -> toCascadeElement false n :: shadowAncestors n.parent
                                    | _ -> shadowAncestors n.parent
                            let slotMatchCtx : Cascade.MatchContext = {
                                Cascade.Ancestors = shadowAncestors slot.parent
                                Cascade.AncestorSiblingCtxs = []
                                Cascade.PrecedingSiblings = []
                                Cascade.FollowingSiblings = []
                                Cascade.SiblingCtx = None
                                Cascade.ChildCount = 0
                                Cascade.IsRoot = false
                                Cascade.HasFocusedDescendant = false
                                Cascade.ShadowHost = hostOpt
                                Cascade.AncestorBloom = ValueNone
                            }
                            let rules =
                                slotted |> List.choose (fun (prefix, argument, spec, decls) ->
                                    if Cascade.matches elem (Some node.interactiveState) siblingCtx (matchContext ()) argument
                                       && Cascade.matches slotElem None None (Some slotMatchCtx) prefix then Some (spec, decls)
                                    else None)
                            mergeShadowRules rules state
                    | None -> state) (style, computedMap)
            | _ -> (style, computedMap)

        let style =
            match node.kind with
            | ElementNode _ when blockifyAsFlexGridItem -> blockifyFlexGridItemStyle style
            | _ -> style
        // The ::placeholder color of a text control with a placeholder, for its painting.
        let style =
            match node.kind, indexed with
            | ElementNode (("input" | "textarea"), attrs, _, _), Some idx when node.namespaceKind = Dom.HTML && Map.containsKey "placeholder" attrs ->
                let matchesSubject subject =
                    Cascade.matches elem (Some node.interactiveState) siblingCtx (matchContext ()) subject
                match Cascade.placeholderColorIndexed ctxWithContaining idx elem computedMap matchesSubject with
                | Some color -> { style with PlaceholderColor = Some color }
                | None -> style
            | _ -> style

        // Apply animation/transition overrides (layout-affecting properties like width/height/margin)
        let cascadedStyle =
            match Map.tryFind node.id animStyleOverrides with
            | Some s -> s
            | None -> style
        // Solve over-constrained auto sizes before visiting descendants. Expanding
        // only the outer box in the positioning pass leaves flex/grid tracks laid
        // out at the shrink-to-fit measuring width and an indefinite height.
        let cascadedStyle =
            let stretchBasis =
                match cascadedStyle.Position, ctx.PositionedContainingSize with
                | Fixed, _ ->
                    let vw = if ctx.ViewportWidth > 0.0 then Some ctx.ViewportWidth else None
                    let vh = if ctx.ViewportHeight > 0.0 then Some ctx.ViewportHeight else None
                    ValueSome (vw, vh)
                | Absolute, basis -> basis
                | _ -> ValueNone
            match stretchBasis with
            | ValueSome (width, height) ->
                let bm = cascadedStyle.BoxModel
                let stretch basis start finish margins edges =
                    match basis, start, finish with
                    | Some size, Some leading, Some trailing ->
                        let borderBox = size - leading - trailing - margins
                        Some (max 0.0 (if bm.BoxSizing = ContentBox then borderBox - edges else borderBox))
                    | _ -> None
                let width =
                    if cascadedStyle.Width.IsSome || cascadedStyle.WidthKeyword.IsSome then cascadedStyle.Width
                    else stretch width cascadedStyle.Left cascadedStyle.Right (bm.Margin.Left + bm.Margin.Right)
                                    (bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width)
                let height =
                    if cascadedStyle.Height.IsSome || cascadedStyle.HeightKeyword.IsSome then cascadedStyle.Height
                    else stretch height cascadedStyle.Top cascadedStyle.Bottom (bm.Margin.Top + bm.Margin.Bottom)
                                    (bm.Padding.Top + bm.Padding.Bottom + bm.Border.Top.Width + bm.Border.Bottom.Width)
                if width = cascadedStyle.Width && height = cascadedStyle.Height then cascadedStyle
                else { cascadedStyle with Width = width; Height = height }
            | _ -> cascadedStyle
        // A stretched item's used block size is definite for its own layout, but
        // does not change its computed height for subsequent parent measurements.
        let assignedContentHeight =
            match assignedHeight with
            | ValueSome h ->
                let bm = cascadedStyle.BoxModel
                ValueSome (max 0.0 (h - bm.Padding.Top - bm.Padding.Bottom - bm.Border.Top.Width - bm.Border.Bottom.Width))
            | ValueNone -> ValueNone
        let style =
            match assignedHeight with
            | ValueNone -> cascadedStyle
            | ValueSome h ->
                let cssHeight = if cascadedStyle.BoxModel.BoxSizing = ContentBox then assignedContentHeight.Value else h
                { cascadedStyle with Height = Some cssHeight }
        let ownUsesPositionedCB = cascadedStyle.Position = Absolute || style.Position = Absolute
        let nodeStopsPositionedCB = style.Position <> Static && style.Display <> Contents

        // Context for laying out THIS element's children: their em/ex/ch units and their
        // own font-size:em resolve against this element's computed font-size, not the root.
        // (valueToStyle already resolves an element's font-size:em against the incoming
        // ctx.FontSize — i.e. the parent's — and its other em props against its own size.)
        //
        // Containing height for child percentage-height resolution (CSS 2.1 §10.5): a child's
        // `%` height resolves against THIS element's height only when that height is definite.
        // When this element's height is auto, children get None so their `%` height computes
        // to auto instead of leaking a distant ancestor's (ultimately the viewport's) height
        // down an auto-height chain. (Abspos % heights are handled by the separate positioning
        // pass and are unaffected.) Aspect-ratio-derived heights are applied per-branch below.
        let childCtx =
            let ownLineHeight = style.FontSize * (style.LineHeight |> Option.defaultValue 1.15)
            let c =
                if style.FontSize = ctx.FontSize && ownLineHeight = ctx.LineHeight then ctx
                else { ctx with FontSize = style.FontSize; LineHeight = ownLineHeight }
            let forceQuirksRootBodyHeightBasis =
                isRoot
                && ctx.QuirksMode = 1
                && (match node.kind with | ElementNode (tag, _, _, _) -> tag = "html" | _ -> false)
                && style.Height.IsNone
            if style.Display = Contents then c
            else
                match assignedContentHeight, style.Height with
                | ValueSome h, _ -> { c with ContainingHeight = Some h }
                | _, None when forceQuirksRootBodyHeightBasis ->
                    { c with ContainingHeight = Some ctx.ViewportHeight }
                | _, Some _ when c.ContainingHeight = style.Height -> c
                | _, h -> { c with ContainingHeight = h }

        match node.kind with
        | CommentNode _ ->
            // JS-created comments should never participate in nodeId-keyed
            // render bookkeeping.
            let box = {
                nodeId = 0; tag = "comment"; text = None; attrs = Map.empty
                computed = computedMap
                style = style; x = 0.0; y = 0.0; width = 0.0; height = 0.0
                children = []; recomputed = true
                textPaint = NoText
            }
            (box, cache)

        | TextNode rawTextContent ->
            // Reorder to visual (display) order via the Unicode Bidi Algorithm so RTL
            // text and mixed LTR/RTL runs render correctly when painted left-to-right.
            // A no-op for text with no RTL characters in an LTR context, so LTR-only
            // pages are unaffected. (Paragraph-level: reordering happens per text node,
            // before line breaking — correct for a single visual line.)
            let unicodeBidi =
                match style.UnicodeBidi with
                | Some s when s <> "normal" -> Some s
                | _ ->
                    match Map.tryFind "unicode-bidi" parentComputed with
                    | Some (CssParser.Keyword s) when s <> "normal" -> Some s
                    | _ -> None
            let textContent =
                match bidiOverrideContext with
                | Some (isRtl, unicodeBidi) -> TextLayout.toVisualOrder rawTextContent isRtl unicodeBidi
                | None -> TextLayout.toVisualOrder rawTextContent (style.Direction = Some "rtl") unicodeBidi
            // Keep the measured line geometry with standalone text. Inline
            // formatting replaces it with positioned fragments when it splits words.
            let lines, measuredWidth, measuredHeight = preparedTextLines style textContent availWidth
            let textWidth, textHeight =
                if isVerticalWritingMode style then measuredHeight, measuredWidth
                else measuredWidth, measuredHeight
            let box = {
                nodeId = node.id; tag = "text"; text = Some textContent; attrs = Map.empty
                computed = computedMap
                style = style; x = 0.0; y = 0.0; width = textWidth; height = textHeight
                children = []; recomputed = true
                textPaint = MeasuredText (lines, availWidth)
            }
            // Cache stores with recomputed=false (for future cache hits)
            subtreeUsesPositionedCB <- false
            let entry = cacheEntry box computedMap parentComputed curParentInherited false stylesheet availWidth assignedHeight blockifyAsFlexGridItem assignedWidthReference ctx false
            (box, storeCacheEntryCore keepCleanForStore true node.id entry cache)

        | ElementNode (tag, attrs, _, _) ->
            // Preserve hidden <svg> <symbol>/<defs> subtrees so Paint.lookupSvgId
            // can resolve <use href="#..."> even when the sprite <svg> is display:none.
            let rec hasHiddenSvgResource (n: DomNode) =
                match n.kind with
                | ElementNode ("svg", _, _, _) ->
                    let rec hasRes (c: DomNode) =
                        match c.kind with
                        | ElementNode (ct, ca, _, _) ->
                            ct = "symbol" || ct = "defs" || ca.ContainsKey "id" || List.exists hasRes c.children
                        | _ -> false
                    List.exists hasRes n.children
                | ElementNode _ -> List.exists hasHiddenSvgResource n.children
                | _ -> false
            let rec buildHiddenSvgTree (inSvg: bool) (parentComp: Map<string, CssParser.Value>) (n: DomNode) : MLayoutBox list =
                match n.kind with
                | ElementNode (t, a, _, _) ->
                    let el = toCascadeElement false n
                    let comp = Cascade.computeElementStyle ctxWithContaining stylesheet el parentComp (Some n.interactiveState) None None
                    let st = Cascade.valueToStyle ctxWithContaining comp
                    if inSvg then
                        let childInSvg = t <> "foreignObject"
                        [ {
                            nodeId = n.id; tag = t; text = None; attrs = a
                            computed = comp
                            style = st; x = 0.0; y = 0.0; width = 0.0; height = 0.0
                            children = if childInSvg then n.children |> List.collect (buildHiddenSvgTree true comp) else []
                            recomputed = false; textPaint = NoText
                        } ]
                    elif t = "svg" && hasHiddenSvgResource n then
                        [ {
                            nodeId = n.id; tag = "svg"; text = None; attrs = a
                            computed = comp
                            style = { st with Display = DisplayNone }
                            x = 0.0; y = 0.0; width = 0.0; height = 0.0
                            children = n.children |> List.collect (buildHiddenSvgTree true comp)
                            recomputed = false; textPaint = NoText
                        } ]
                    else
                        n.children |> List.collect (buildHiddenSvgTree false comp)
                | TextNode txt when inSvg ->
                    [ {
                        nodeId = n.id; tag = "text"; text = Some txt; attrs = Map.empty
                        computed = Map.empty
                        style = Style.defaults; x = 0.0; y = 0.0; width = 0.0; height = 0.0
                        children = []; recomputed = false; textPaint = NoText
                    } ]
                | _ -> []
            // Skip invisible elements — display:none or known non-rendered tags
            if style.Display = DisplayNone || tag = "style" || tag = "script" || tag = "head" || tag = "title" || tag = "meta" || tag = "link" then
                let hiddenChildren =
                    if tag = "svg" then node.children |> List.collect (buildHiddenSvgTree true computedMap)
                    elif style.Display = DisplayNone && hasHiddenSvgResource node then node.children |> List.collect (buildHiddenSvgTree false computedMap)
                    else []
                let hiddenAttrs = if tag = "svg" then attrs else Map.empty
                let box = {
                    nodeId = node.id; tag = tag; text = None; attrs = hiddenAttrs
                    computed = computedMap
                    style = style; x = 0.0; y = 0.0; width = 0.0; height = 0.0
                    children = hiddenChildren; recomputed = true
                    textPaint = NoText
                }
                // This subtree no longer participates in layout. Do not leave its
                // last visible boxes in the cache as current CSSOM/geometry results.
                let remaining =
                    match cached with
                    | None -> cache
                    | Some _ ->
                        let rec evict acc (descendant: DomNode) =
                            let acc = List.fold evict (Map.remove descendant.id acc) descendant.children
                            match descendant.shadowRoot with
                            | Some shadow -> evict acc shadow
                            | None -> acc
                        evict cache node
                (box, remaining)
            else

            // For <select> without a `value` attribute, derive the displayed
            // text from the selected <option> child (or the first one if none
            // explicitly selected). Our UA stylesheet hides <option> elements
            // so the select chrome must paint the chosen text itself.
            // A form control renders its state (value, checkedness), not its default.
            let attrs = MutableDom.renderedAttrs node attrs
            // A list box (multiple, or a size above 1) shows its options: " listbox" holds one
            // line per option, "1" or "0" (selectedness) and the option's text.
            let attrs =
                if tag = "select" && isListBoxSelect attrs then
                    let rec optionText (n: DomNode) : string =
                        n.children |> List.fold (fun acc c ->
                            match c.kind with
                            | TextNode t -> acc + t
                            | _ -> acc + optionText c) ""
                    let rec options (n: DomNode) : DomNode list =
                        (MutableDom.effectiveChildren n) |> List.collect (fun c ->
                            match c.kind with
                            | ElementNode (t, _, _, _) when t = "option" -> [ c ]
                            | ElementNode (t, _, _, _) when t = "optgroup" -> options c
                            | _ -> [])
                    let lines =
                        options node |> List.map (fun o ->
                            (if MutableDom.isSelected o then "1" else "0") + (optionText o).Trim().Replace("\n", " "))
                    Map.add " listbox" (String.concat "\n" lines) attrs
                else attrs
            let attrs =
                if tag = "select" && not (Map.containsKey "value" attrs) then
                    let rec optionText (n: DomNode) : string =
                        n.children |> List.fold (fun acc c ->
                            match c.kind with
                            | TextNode t -> acc + t
                            | _ -> acc + optionText c) ""
                    let options =
                        (MutableDom.effectiveChildren node)
                        |> List.choose (fun c ->
                            match c.kind with
                            | ElementNode (t, a, _, _) when t = "option" -> Some (a, c)
                            | _ -> None)
                    let chosen =
                        options |> List.tryFind (fun (_, o) -> MutableDom.isSelected o)
                        |> Option.orElseWith (fun () -> List.tryHead options)
                    match chosen with
                    | Some (_, optNode) -> Map.add "value" ((optionText optNode).Trim()) attrs
                    | None -> attrs
                elif tag = "img" then
                    // Responsive images: the layout, the paint and the loader all read "src", so
                    // the box carries the source chosen from srcset / sizes / <picture>.
                    let selected =
                        match node.imageStatus, node.imageCurrentKey with
                        | 1, Some url -> Some (url, node.imageCurrentDensity)
                        | _ -> ImageSource.selectWithDensityForNode node
                    match selected with
                    | Some (url, density) ->
                        let withSrc = if Map.tryFind "src" attrs <> Some url then Map.add "src" url attrs else attrs
                        if density <> 1.0 then Map.add ImageSource.densityAttr (string density) withSrc else withSrc
                    | None -> attrs
                else attrs
            let padding = style.BoxModel.Padding
            let border = style.BoxModel.Border
            let borderH = border.Left.Width + border.Right.Width
            let borderV = border.Top.Width + border.Bottom.Width
            // Inset = padding + border: the total offset from box edge to content area
            let inset : BoxModel.Sides<float> = {
                Top = padding.Top + border.Top.Width
                Right = padding.Right + border.Right.Width
                Bottom = padding.Bottom + border.Bottom.Width
                Left = padding.Left + border.Left.Width
            }
            ignore ()

            // If element has explicit width, use that to compute available width for children
            // Otherwise use parent's available width minus own margins, padding, and border
            // Absolute/fixed elements without explicit width use shrink-to-fit sizing
            let margin = style.BoxModel.Margin
            // An absolutely positioned block of auto width with a max-width (a modal dialog, a
            // tooltip) or a floated auto-width block (CSS 2.1 §10.3.5) is shrink-to-fit: its
            // children are measured at max-content first, then laid out again at the limit only
            // when they exceed it.
            let hasAbsShrinkLimit =
                match style.Width, style.Position, style.BoxModel.MaxWidth with
                | None, (Absolute | Fixed), Some _ when style.Display = Block -> true
                | _ -> false
            let shrinkChildLimit =
                match style.Width, style.Position, style.BoxModel.MaxWidth with
                | None, (Absolute | Fixed), Some maxW when style.Display = Block ->
                    match style.BoxModel.BoxSizing with
                    | ContentBox -> Some (max 0.0 maxW)
                    | BorderBox -> Some (max 0.0 (maxW - padding.Left - padding.Right - borderH))
                | _ -> None
            let ownWidth =
                let raw =
                    match assignedWidthReference, style.Width with
                    | Some _, _ -> availWidth - padding.Left - padding.Right - borderH
                    | None, Some w ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w
                        | BorderBox -> w - padding.Left - padding.Right - borderH
                    | None, None ->
                        match style.Position with
                        // left and right both set: the width is what the containing block leaves
                        // (CSS 2 §10.3.7), and a fixed box's containing block is the viewport, known
                        // now. Laying it out shrink-to-fit and widening it afterwards left its
                        // block children at their max-content width (reddit's header).
                        | Fixed when style.Left.IsSome && style.Right.IsSome ->
                            max 0.0 (ctx.ViewportWidth - style.Left.Value - style.Right.Value
                                     - margin.Left - margin.Right - padding.Left - padding.Right - borderH)
                        | Absolute | Fixed -> 100000.0  // Shrink-to-fit
                        // A <button>'s auto width is fit-content whatever its display (HTML
                        // rendering, "the button element"): a display:flex button lays out its
                        // items packed, not across the whole line.
                        | _ when tag = "button" -> 100000.0
                        | _ -> availWidth - margin.Left - margin.Right - padding.Left - padding.Right - borderH
                // Clamp by max-width so children are constrained properly, then floor at 0:
                // a border-box width smaller than padding+border yields a negative content
                // width, which must not flow negative available space to children.
                let clamped =
                    match style.BoxModel.MaxWidth with
                    | Some _ when assignedWidthReference.IsSome || hasAbsShrinkLimit -> raw
                    | Some _ when style.MinWidthKeyword = Some Style.FitContent || style.MinWidthKeyword = Some Style.MaxContent -> raw
                    | Some maxW ->
                        let maxContent =
                            match style.BoxModel.BoxSizing with
                            | ContentBox -> maxW
                            | BorderBox -> maxW - padding.Left - padding.Right - borderH
                        let c = min raw maxContent
                        match style.BoxModel.MinWidth with
                        | Some minW ->
                            let minContent =
                                match style.BoxModel.BoxSizing with
                                | ContentBox -> minW
                                | BorderBox -> minW - padding.Left - padding.Right - borderH
                            max c minContent
                        | None -> c
                    | None -> raw
                max 0.0 clamped

            // For flex row containers, children need intrinsic sizing (not constrained to parent width)
            // This allows flex items to size to their content, then flex algorithm distributes space
            let scrollbarGutterReserve = min ownWidth (reservedScrollbarGutterWidth (tag = "html") style)
            let ownWidthForChildren = max 0.0 (ownWidth - scrollbarGutterReserve)
            let shrinkChildLimit =
                match shrinkChildLimit with
                | Some _ -> shrinkChildLimit
                | None when style.Float <> FloatNone && style.Width.IsNone && ownWidthForChildren < 50000.0 ->
                    Some ownWidthForChildren
                | None -> None
            let isFlexRow =
                (style.Display = Flex || style.Display = InlineFlex) &&
                (match style.FlexDirection with Some Column | Some ColumnReverse -> false | _ -> true)

            let childAvailWidth =
                if style.Display = Contents then
                    // display:contents generates no principal box; its own width/padding/border
                    // do not constrain descendants.
                    availWidth
                elif isFlexRow then
                    // Use large value to get intrinsic width, but not infinity
                    intrinsicFlexWidth
                elif style.Float <> FloatNone && style.Width.IsNone then
                    // Floated elements use shrink-to-fit: measure children at intrinsic width
                    100000.0
                elif (style.Display = InlineBlock || style.Display = InlineFlex || style.Display = InlineGrid || style.Display = InlineTable) && style.Width.IsNone then
                    // Inline-block / inline-flex / inline-table without explicit width use shrink-to-fit
                    // so they don't expand to fill the parent's content area.
                    100000.0
                else
                    ownWidthForChildren

            let childBidiOverrideContext =
                if isUnicodeBidiOverride style then
                    Some (style.Direction = Some "rtl", style.UnicodeBidi)
                else
                    bidiOverrideContext

            // If this element is a container, push it onto the container stack for descendants
            let isContainer = style.ContainerType.IsSome && style.ContainerType.Value <> "normal"
            let savedContainerStack = containerStack
            if isContainer then
                // For container-type: size, use explicit height if set (containment means
                // height doesn't depend on content). For inline-size, height queries won't match.
                let containerHeight =
                    if style.ContainerType = Some "size" then
                        style.Height |> Option.defaultValue 0.0
                    else 0.0
                let info : Cascade.ContainerInfo = {
                    Name = style.ContainerName
                    ContainerType = style.ContainerType.Value
                    Width = ownWidth
                    Height = containerHeight
                }
                containerStack <- info :: containerStack

            // childCtx already carries the containing height for the definite/auto cases
            // (set where childCtx is built). One refinement needs the resolved width: when
            // height is auto but fixed by aspect-ratio, the box has a definite height, so
            // percentage-height children (e.g. an object-fit:cover img with height:100% in an
            // aspect-ratio thumbnail) should resolve against it rather than computing to auto.
            let childCtx =
                if style.Display = Contents then
                    childCtx
                else
                    match style.Height, style.AspectRatio with
                    | None, Some (rw, rh) when rw > 0.0 && rh > 0.0 ->
                        let rawH = ownWidth * rh / rw
                        let paddingV = padding.Top + padding.Bottom
                        let contentBound v =
                            if style.BoxModel.BoxSizing = BorderBox then max 0.0 (v - borderV - paddingV) else v
                        let clampedH =
                            let h1 = match style.BoxModel.MaxHeight with Some maxH -> min rawH (contentBound maxH) | None -> rawH
                            match style.BoxModel.MinHeight with Some minH -> max h1 (contentBound minH) | None -> h1
                        { childCtx with ContainingHeight = Some clampedH }
                    | _ -> childCtx

            let positionedWidth, positionedHeight, childCtx =
                if style.Position = Static || style.Display = Contents then None, None, childCtx
                else
                    let pw =
                        if ownWidth < 50000.0 then Some (ownWidth + padding.Left + padding.Right)
                        else None
                    let ph =
                        match assignedContentHeight, style.Height, childCtx.ContainingHeight with
                        | ValueSome h, _, _ -> Some (h + padding.Top + padding.Bottom)
                        | _, Some h, _ when style.BoxModel.BoxSizing = BorderBox -> Some (max 0.0 (h - borderV))
                        | _, _, Some h -> Some (h + padding.Top + padding.Bottom)
                        | _ -> None
                    pw, ph, { childCtx with PositionedContainingSize = ValueSome (pw, ph) }

            // Layout children incrementally (each child may hit its own cache)
            let mutable cache = cache
            let childBoxes = ResizeArray<MLayoutBox>()
            let nodeChildren =
                // Canvas, video, and audio fallback content remains in the DOM without layout boxes.
                if (tag = "canvas" || tag = "video" || tag = "audio") && node.namespaceKind = Dom.HTML then []
                else MutableDom.effectiveChildren node
            let totalChildren = nodeChildren.Length

            // Shadow DOM CSS isolation: if this node has a shadow root,
            // swap to shadow-scoped stylesheet for children
            let ownStylesheet = stylesheet
            let stylesheet, indexed, styleCache, projection, childCanonical, childStyleInvalidated, childSlottedInvalidated =
                match node.shadowRoot with
                | Some sr ->
                    hostTreeStyles.[sr.id] <- (stylesheet, indexed, styleCache, projection, canonical, hostLightInvalidated, hostSlottedInvalidated)
                    shadowHostElements.[sr.id] <- elem
                    let shadowIndexStart = if stats.traceProfile then Stopwatch.GetTimestamp() else 0L
                    let shadow = shadowSheetOfWithTrace stats.traceShadowSheet sr
                    if stats.traceProfile then
                        stats.shadowIndexTicks <- stats.shadowIndexTicks + elapsedTicks shadowIndexStart
                    // The pass's style cache is keyed by computed values, not by sheet: shared.
                    let shadowCache =
                        match styleCache with
                        | Some _ -> styleCache
                        | None -> Some (Cascade.createStyleCacheWithTrace stats.styleWork)
                    (shadow.Sheet, Some shadow.Indexed, shadowCache, shadow.Projection, canonical, styleInvalidated, false)
                | None when MutableDom.slotShowsAssigned node ->
                    match MutableDom.shadowRootOf node with
                    | Some root ->
                        match hostTreeStyles.TryGetValue root.id with
                        | true, (outerSheet, outerIdx, outerSc, outerProj, outerCanon, hostLightInv, hostSlottedInv) ->
                            (outerSheet, outerIdx, outerSc, outerProj, outerCanon, hostLightInv, hostSlottedInv || slottedSelfInvalidated)
                        | _ -> (stylesheet, indexed, styleCache, projection, canonical, styleInvalidated, slottedSelfInvalidated)
                    | None -> (stylesheet, indexed, styleCache, projection, canonical, styleInvalidated, slottedSelfInvalidated)
                | None -> (stylesheet, indexed, styleCache, projection, canonical, styleInvalidated, false)

            // Precompute tag names and type counts for nth-of-type selectors
            let getTagName (n: MutableDom.DomNode) =
                match n.kind with
                | MutableDom.ElementNode (t, _, _, _) -> t
                | MutableDom.TextNode _ -> "#text"
                | MutableDom.CommentNode _ -> "#comment"
            let children = List.toArray nodeChildren
            let childTags = Array.map getTagName children
            let tagCounts =
                childTags
                |> Array.fold (fun acc t ->
                    match Map.tryFind t acc with
                    | Some n -> Map.add t (n + 1) acc
                    | None -> Map.add t 1 acc) Map.empty

            // <details> without open attribute: only show <summary> children
            let isClosedDetails = tag = "details" && not (attrs |> Map.containsKey "open")

            // Count element-only children for nth-child (CSS nth-child ignores text/comment nodes)
            let totalElementChildren =
                nodeChildren |> List.sumBy (fun c ->
                    match c.kind with MutableDom.ElementNode _ -> 1 | _ -> 0)

            let mutable typeIndexMap = Map.empty<string, int>
            let mutable prevSiblings : Dom.Element list = []
            let mutable elementIdx = 0
            let blockifyChildrenAsItems = displayBlockifiesChildren style.Display

            // Selector-facing element view of the children (reused below for preceding siblings) and
            // O(n) following-sibling suffixes (shared tails): followingSuffixes.[i] holds the
            // children at indices > i, nearest first, for :has(+ sel)/:has(~ sel).
            let projectSibling =
                if projection = Deep then
                    match stats.selectors with Some memo -> projectDeep memo | None -> toCascadeElement true
                elif projection = SiblingChildren then
                    // :empty on a preceding sibling needs only its own children,
                    // never a deep projection of every sibling subtree.
                    fun n ->
                        match n.kind with
                        | ElementNode (tag, attrs, _, _) ->
                            Dom.Element (tag, n.namespaceKind, Map.toList (MutableDom.selectorAttrs n attrs), MutableDom.effectiveChildren n |> List.map (toCascadeElement false))
                        | _ -> toCascadeElement false n
                else toCascadeElement false
            let cascadeChildren = nodeChildren |> List.map projectSibling |> Array.ofList
            let followingSuffixes : Dom.Element list [] = Array.create (cascadeChildren.Length + 1) []
            for i = cascadeChildren.Length - 1 downto 0 do
                followingSuffixes.[i] <- cascadeChildren.[i] :: followingSuffixes.[i + 1]

            // Reflow a direct child at an assigned size with its original selector context.
            let relayoutChildAt =
                System.Collections.Generic.Dictionary<int, LayoutChildAtSize>()
            let absRelayoutAt =
                System.Collections.Generic.Dictionary<int, Units.Context -> LayoutCache -> MLayoutBox * LayoutCache>()
            let itemRelayout (callStats: LayoutStats) (callStyleCache: Cascade.StyleCache option) (nodeId: NodeId) : LayoutChildAtSize voption =
                if nodeId <= 0 then ValueNone
                else
                    match relayoutChildAt.TryGetValue nodeId with
                    | true, direct -> ValueSome direct
                    | _ ->
                        match Map.tryFind nodeId contentsChildRelayout with
                        | Some entry -> ValueSome (entry.Relayout callStats callStyleCache)
                        | None -> ValueNone
            let relayoutItemAtHeight (item: MLayoutBox) (widthReference: float option) (availableHeight: float) : MLayoutBox =
                let bm = item.style.BoxModel
                let lower = flexBorderBox false item (bm.MinHeight |> Option.defaultValue 0.0)
                let upper = bm.MaxHeight |> Option.map (flexBorderBox false item) |> Option.defaultValue Double.MaxValue
                let height = max lower (min upper availableHeight)
                if height = item.height then item
                else
                    match itemRelayout stats styleCache item.nodeId with
                    | ValueSome relayout ->
                        let width =
                            match widthReference with
                            | Some _ -> item.width
                            | None -> item.width + bm.Margin.Left + bm.Margin.Right
                        let relaid, writes = relayout widthReference width (ValueSome height) cache
                        cache <- writes
                        relaid
                    | ValueNone -> { item with height = height }
            let relayoutItemAtWidth (item: MLayoutBox) (widthReference: float option) (availableWidth: float) (height: float) : MLayoutBox =
                let bm = item.style.BoxModel
                let lower = flexBorderBox true item (bm.MinWidth |> Option.defaultValue 0.0)
                let upper = bm.MaxWidth |> Option.map (flexBorderBox true item) |> Option.defaultValue Double.MaxValue
                let targetWidth = max lower (min upper availableWidth)
                if abs (targetWidth - item.width) < 0.01 && abs (height - item.height) < 0.01 then item
                else
                    match itemRelayout stats styleCache item.nodeId with
                    | ValueSome relayout ->
                        let effRef = Some (Option.defaultValue targetWidth widthReference)
                        let width = targetWidth
                        let relaid, writes = relayout effRef width (ValueSome height) cache
                        cache <- writes
                        if relaid.width = targetWidth then relaid else { relaid with width = targetWidth }
                    | ValueNone ->
                        let resized =
                            match item.textPaint with
                            | MeasuredText _ -> withTextWidth item targetWidth
                            | _ -> item
                        { resized with width = targetWidth }

            let rec isTableInternalChildOrWrapper (child: MLayoutBox) =
                match child.style.Display with
                | TableColumn
                | TableColumnGroup
                | TableCaption
                | TableCell
                | TableRow
                | TableRowGroup -> true
                | _ when isHtmlTableSemanticTag child.tag -> false
                | _ ->
                    let rec check seen (remaining: MLayoutBox list) =
                        match remaining with
                        | [] -> seen
                        | grandchild :: rest ->
                            if grandchild.style.Display = DisplayNone || grandchild.tag = "comment" || isWhitespaceOnly grandchild then
                                check seen rest
                            elif isTableInternalChildOrWrapper grandchild then check true rest
                            else false
                    check false child.children
            let canonicalChild = childCanonical
            let childAncestors = elem :: ancestors
            let ebLo, ebHi = Cascade.elementBloom elem
            let childAncestorBloomLo = ancestorBloomLo ||| ebLo
            let childAncestorBloomHi = ancestorBloomHi ||| ebHi
            let childAncestorSibCtxs = (siblingCtx, precedingSiblings, followingSiblings) :: ancestorSibCtxs
            let measuredRowItem (b: MLayoutBox) =
                b.style.Position <> Absolute && b.style.Position <> Fixed && b.style.Display <> DisplayNone &&
                b.style.Display <> Contents && b.tag <> "comment" && not (isWhitespaceOnly b) &&
                not (isTableInternalChildOrWrapper b)
            for idx = 0 to children.Length - 1 do
                let child = children.[idx]
                let childTag = childTags.[idx]
                let isElement = childTag <> "#text" && childTag <> "#comment"
                let typeIdx = typeIndexMap |> Map.tryFind childTag |> Option.defaultValue 0
                typeIndexMap <- Map.add childTag (typeIdx + 1) typeIndexMap
                let typeCount = Map.find childTag tagCounts

                let childSiblingCtx = Some {
                    Cascade.Index = if isElement then elementIdx else idx
                    Cascade.TotalSiblings = if isElement then totalElementChildren else totalChildren
                    Cascade.TypeIndex = typeIdx
                    Cascade.TypeCount = typeCount
                    Cascade.TagName = childTag
                }
                // <details> without open: skip children other than <summary>
                if isClosedDetails && childTag <> "summary" && childTag <> "#text" then
                    ()  // Skip this child
                else

                let precedingHere = prevSiblings
                let childSlottedForChild =
                    match child.kind with
                    | MutableDom.ElementNode _ -> childSlottedInvalidated
                    | _ -> false
                let layoutChildWithCtx overrideCtx callStats callStyleCache widthReference width height c =
                    let prevStyleInv = styleInvalidated
                    let prevSlottedInv = slottedSelfInvalidated
                    styleInvalidated <- childStyleInvalidated
                    slottedSelfInvalidated <- childSlottedForChild
                    try
                        layoutIncrementalWithBidi canonicalChild projection child widthReference width height computedMap stylesheet overrideCtx c callStats childSiblingCtx indexed callStyleCache childAncestors precedingHere followingSuffixes.[idx + 1] childAncestorSibCtxs childAncestorBloomLo childAncestorBloomHi blockifyChildrenAsItems childBidiOverrideContext
                    finally
                        styleInvalidated <- prevStyleInv
                        slottedSelfInvalidated <- prevSlottedInv
                let layoutChild = layoutChildWithCtx childCtx
                let layoutAt = layoutChild stats styleCache
                let childBox, newCache =
                    if isFlexRow then
                        measureFlexChild stats.selectors canonicalChild childBidiOverrideContext childCtx computedMap stylesheet child.id (Some child) childStyleInvalidated childSlottedForChild measuredRowItem layoutAt cache
                    else layoutAt None childAvailWidth ValueNone cache
                cache <- newCache
                childBoxes.Add(childBox)
                if childBox.nodeId > 0 then relayoutChildAt.[childBox.nodeId] <- layoutAt
                if nodeStopsPositionedCB && (positionedWidth.IsNone || positionedHeight.IsNone) && childBox.style.Position = Absolute then
                    absRelayoutAt.[childBox.nodeId] <- (fun updatedCtx c -> layoutChildWithCtx updatedCtx stats styleCache None childAvailWidth ValueNone c)
                if style.Display = Contents then
                    contentsChildRelayout <-
                        Map.add childBox.nodeId
                            { Canonical = canonicalChild
                              Bidi = childBidiOverrideContext
                              Context = childCtx
                              Parent = computedMap
                              Sheet = stylesheet
                              Relayout = layoutChild }
                            contentsChildRelayout
                // Track preceding siblings for sibling combinators (~ and +)
                let childElem = cascadeChildren.[idx]
                prevSiblings <- childElem :: prevSiblings
                if isElement then elementIdx <- elementIdx + 1

            // A shrink-to-fit box with an available width limit (abspos max-width or float
            // containing width) measured its children with no limit: wider than the limit, they
            // are laid out again at it so inline runs wrap and blocks constrain cleanly.
            let ownWidth, childAvailWidth =
                match shrinkChildLimit with
                | Some limit when childAvailWidth >= 50000.0 && not isFlexRow ->
                    let mutable measured = 0.0
                    let mutable inlineSum = 0.0
                    let flushInlineSum () =
                        if inlineSum > 0.0 then
                            measured <- max measured inlineSum
                            inlineSum <- 0.0
                    for b in childBoxes do
                        if b.style.Position = Absolute || b.style.Position = Fixed
                           || b.style.Display = DisplayNone || b.tag = "comment" then
                            ()
                        elif isInlineLevel b && b.style.Float = FloatNone then
                            inlineSum <- inlineSum + b.width + b.style.BoxModel.Margin.Left + b.style.BoxModel.Margin.Right
                        else
                            flushInlineSum ()
                            measured <- max measured (b.width + b.style.BoxModel.Margin.Left + b.style.BoxModel.Margin.Right)
                    flushInlineSum ()
                    if measured > limit + 0.5 then
                        for i in 0 .. childBoxes.Count - 1 do
                            let b = childBoxes.[i]
                            if b.nodeId > 0 then
                                match relayoutChildAt.TryGetValue b.nodeId with
                                | true, relayout ->
                                    let relaid, newCache = relayout None limit ValueNone cache
                                    cache <- newCache
                                    childBoxes.[i] <- relaid
                                | _ -> ()
                        (limit, limit)
                    else (ownWidth, childAvailWidth)
                | _ -> (ownWidth, childAvailWidth)

            // Generate ::before and ::after pseudo-elements if they have content
            let pseudoStart = if stats.traceProfile then Stopwatch.GetTimestamp() else 0L
            let matchesSubject subject =
                Cascade.matches elem (Some node.interactiveState) siblingCtx (matchContext ()) subject
            let computePseudoStyle pseudoElem =
                match indexed with
                | Some indexedStylesheet ->
                    Cascade.computePseudoElementStyleIndexedResolved ctx indexedStylesheet elem computedMap pseudoElem matchesSubject
                | None ->
                    Cascade.computePseudoElementStyleResolved ctx stylesheet computedMap pseudoElem matchesSubject

            let beforeBox =
                match computePseudoStyle CssParser.Before with
                | Some (pseudoStyle, pseudoComputed) ->
                    match pseudoStyle.Content with
                    | Some content ->
                        let text = contentValueToString content attrs
                        createPseudoElementBox pseudoStyle pseudoComputed text childAvailWidth (-node.id - 1000)
                    | None -> None
                | None -> None

            let afterBox =
                match computePseudoStyle CssParser.After with
                | Some (pseudoStyle, pseudoComputed) ->
                    match pseudoStyle.Content with
                    | Some content ->
                        let text = contentValueToString content attrs
                        createPseudoElementBox pseudoStyle pseudoComputed text childAvailWidth (-node.id - 2000)
                    | None -> None
                | None -> None
            if stats.traceProfile then
                stats.pseudoTicks <- stats.pseudoTicks + elapsedTicks pseudoStart

            // Combine: ::before + children + ::after
            let allChildBoxes =
                let beforeList = beforeBox |> Option.toList
                let afterList = afterBox |> Option.toList
                let childList =
                    if not docUsesDisplayContents && not (childBoxes |> Seq.exists (fun b -> b.style.Display = Contents)) then
                        childBoxes |> List.ofSeq
                    else
                        let rec flattenContentsBox (box: MLayoutBox) =
                            if box.style.Display = Contents then
                                box.children |> List.collect flattenContentsBox
                            else [box]
                        childBoxes |> Seq.toList |> List.collect flattenContentsBox
                beforeList @ childList @ afterList

            let significantTableInternalChildren =
                allChildBoxes
                |> List.filter (fun child ->
                    child.style.Display <> DisplayNone &&
                    child.tag <> "comment" &&
                    not (isWhitespaceOnly child))
            let rec hasTableColumnOrCaptionChildOrWrapper (child: MLayoutBox) =
                match child.style.Display with
                | TableColumn
                | TableColumnGroup
                | TableCaption -> true
                | TableCell
                | TableRow
                | TableRowGroup -> false
                | _ when isHtmlTableSemanticTag child.tag -> false
                | _ -> child.children |> List.exists hasTableColumnOrCaptionChildOrWrapper
            let isTransparentTableInternalWrapper =
                style.Display <> Contents &&
                not (isHtmlTableSemanticTag tag) &&
                tag <> "html" &&
                tag <> "body" &&
                (match style.Display with
                 | Table
                 | InlineTable
                 | TableColumn
                 | TableColumnGroup
                 | TableCell
                 | TableRow
                 | TableRowGroup
                 | TableCaption -> false
                 | _ -> true) &&
                not significantTableInternalChildren.IsEmpty &&
                (significantTableInternalChildren
                 |> List.exists hasTableColumnOrCaptionChildOrWrapper) &&
                (significantTableInternalChildren
                 |> List.forall isTableInternalChildOrWrapper)

            if style.Display = Contents || isTransparentTableInternalWrapper then
                if isContainer then
                    containerStack <- savedContainerStack
                let box = {
                    nodeId = node.id; tag = tag; text = None; attrs = attrs
                    computed = computedMap
                    style = style; x = 0.0; y = 0.0; width = 0.0; height = 0.0
                    children = allChildBoxes; recomputed = true
                    textPaint = NoText
                }
                let entry = cacheEntry box computedMap parentComputed curParentInherited nodeReadsNonInherited ownStylesheet availWidth assignedHeight blockifyAsFlexGridItem assignedWidthReference ctx (ownUsesPositionedCB || subtreeUsesPositionedCB)
                subtreeUsesPositionedCB <- ownUsesPositionedCB || subtreeUsesPositionedCB
                (box, storeCacheEntryCore keepCleanForStore true node.id entry cache)
            else

            // Margin-collapse transfer-out (CSS 2.1 §8.3.1): when a block collapses its top/
            // bottom margin with its first/last in-flow child, the COLLAPSED margin belongs on
            // this block's own outer box so the parent positions it by max(own, child) — instead
            // of discarding the child's margin. The block layout updates these; other layout
            // modes leave them as the element's own margins. They feed the returned box's style.
            let mutable outerMarginTop = style.BoxModel.Margin.Top
            let mutable outerMarginBottom = style.BoxModel.Margin.Bottom

            // Determine layout mode
            let (contentWidth, contentHeight, positionedBoxes) =
                match style.Display with
                | Flex | InlineFlex ->
                    // Use flexbox layout with wrap support (inline-flex lays out its
                    // children identically to flex; it only differs in outer display,
                    // which is handled by the shrink-to-fit width path above).
                    let flexDir = style.FlexDirection |> Option.defaultValue Row
                    let isRow = match flexDir with Row | RowReverse -> true | Column | ColumnReverse -> false
                    let isReverse = match flexDir with RowReverse | ColumnReverse -> true | _ -> false
                    // gap shorthand splits into row-gap/column-gap. The main-axis
                    // (between items) uses column-gap for a row, row-gap for a column;
                    // the cross-axis (between wrapped lines) is the reverse. Fall back
                    // to the legacy single Gap.
                    let mainGap = (if isRow then style.ColumnGap else style.RowGap) |> Option.orElse style.Gap |> Option.defaultValue 0.0
                    let crossGap = (if isRow then style.RowGap else style.ColumnGap) |> Option.orElse style.Gap |> Option.defaultValue 0.0
                    let gap = mainGap
                    let justifyContent = style.JustifyContent |> Option.defaultValue JustifyFlexStart
                    let alignItems = style.AlignItems |> Option.defaultValue AlignStretch
                    let alignContent = style.AlignContent |> Option.defaultValue AlignContentStretch
                    let flexWrap = style.FlexWrap |> Option.defaultValue NoWrap

                    // Sort children by order property (default 0).
                    // Filter out whitespace-only text nodes — they don't become flex items.
                    // Also filter out absolute/fixed children — they're out of flow and must
                    // not participate in flex layout (otherwise their static positions advance
                    // the main axis and bloat the container's content size).
                    let indexedAll = allChildBoxes |> List.mapi (fun i c -> (i, c))
                    let outOfFlowIndexed =
                        indexedAll
                        |> List.filter (fun (_, c) ->
                            c.style.Position = Absolute || c.style.Position = Fixed)
                    // Filter display:none, comments, and out-of-flow boxes before coalescing
                    // contiguous text nodes so comment-separated DOM text (e.g. `v<!-- -->4.3`)
                    // forms a single anonymous flex item rather than receiving `gap` between pieces.
                    let candidateInFlow =
                        indexedAll
                        |> List.filter (fun (_, c) ->
                            c.style.Display <> DisplayNone
                            && c.tag <> "comment"
                            && not (c.style.Position = Absolute || c.style.Position = Fixed))
                    let coalescedIndexed = ResizeArray<int * MLayoutBox>()
                    let textRun = ResizeArray<int * MLayoutBox>()
                    let flushTextRun () =
                        if textRun.Count = 1 then
                            let (domIdx, box) = textRun.[0]
                            if not (isWhitespaceOnly box) then coalescedIndexed.Add((domIdx, box))
                        elif textRun.Count > 1 then
                            let sb = System.Text.StringBuilder()
                            for (_, b) in textRun do
                                sb.Append(b.text |> Option.defaultValue "") |> ignore
                            let (firstIdx, firstBox) = textRun.[0]
                            // Clear nodeId so itemRelayout treats the synthetic merged box as anonymous
                            // and preserves the concatenated text rather than re-laying out the first DOM node alone.
                            let merged = { firstBox with nodeId = 0; text = Some (sb.ToString()) }
                            if not (isWhitespaceOnly merged) then
                                coalescedIndexed.Add((firstIdx, remeasureTextBox merged childAvailWidth))
                        textRun.Clear()
                    for (i, c) in candidateInFlow do
                        if c.tag = "text" then textRun.Add((i, c))
                        else
                            flushTextRun ()
                            coalescedIndexed.Add((i, c))
                    flushTextRun ()
                    let inFlowDomIndex = System.Collections.Generic.Dictionary<int, int>()
                    let inFlowAnonIndices = ResizeArray<int>()
                    for (i, c) in coalescedIndexed do
                        if c.nodeId > 0 then
                            if not (inFlowDomIndex.ContainsKey c.nodeId) then inFlowDomIndex.[c.nodeId] <- i
                        else
                            inFlowAnonIndices.Add(i)
                    let childList =
                        coalescedIndexed
                        |> Seq.map snd
                        |> Seq.sortBy (fun c -> c.style.Order |> Option.defaultValue 0)
                        |> List.ofSeq
                    // CSS Flexbox 9.4 / 9.8: in a column, an auto-width item that is not
                    // stretched (align-self center / start / end / baseline) is sized
                    // fit-content, min(max-content, available), then aligned. Laid out at the
                    // container's width it filled the line, so center / end had nothing to move
                    // (react.dev's hero: the h1 and the button row stayed at the left).
                    let childList =
                        if isRow || childAvailWidth >= 50000.0 then childList
                        else
                            childList |> List.map (fun item ->
                                let align = item.style.AlignSelf |> Option.defaultValue alignItems
                                // Auto width only: a percentage width (react.dev's w-full) is not in
                                // style.Width, it resolves against the container.
                                let autoWidth =
                                    match item.computed |> Map.tryFind "width" with
                                    | None | Some (Keyword "auto") -> true
                                    | _ -> false
                                let fitsContent =
                                    align <> AlignStretch && autoWidth && item.style.Width.IsNone && item.style.WidthKeyword.IsNone
                                    && item.tag <> "text" && not (item.style.BoxModel.MarginLeftAuto || item.style.BoxModel.MarginRightAuto)
                                match relayoutChildAt.TryGetValue item.nodeId with
                                | true, relayout when fitsContent ->
                                    let m = item.style.BoxModel.Margin
                                    let measured, _ =
                                        measureFlexChild stats.selectors canonicalChild childBidiOverrideContext childCtx computedMap stylesheet item.nodeId None false false (fun _ -> true) relayout cache
                                    let outer = measured.width + m.Left + m.Right
                                    if outer >= item.width + m.Left + m.Right - 0.01 then item
                                    else
                                        // Lay out again at that width, so the item's own blocks fill it.
                                        // (0.01px over: at exactly the measured width rounding can wrap the text.)
                                        let (fitted, c2) = relayout None (outer + 0.01) ValueNone cache
                                        cache <- c2
                                        fitted
                                | _ -> item)
                    let contentBoxHeight h =
                        match style.BoxModel.BoxSizing with
                        | BorderBox -> max 0.0 (h - inset.Top - inset.Bottom)
                        | ContentBox -> h

                    // Use actual container size for distributing flex items
                    // Block-level flex containers use their resolved width (ownWidth), not shrink-to-fit
                    let containerMainSize =
                        if isRow && style.Width.IsNone && assignedWidthReference.IsNone && ownWidth < 50000.0
                           && (style.Display = InlineFlex || style.WidthKeyword = Some Style.FitContent) then
                            // An inline-flex with auto width or a fit-content flex row takes
                            // min(available, max-content) before distributing its items.
                            // Its items were measured at their intrinsic size, so the max-content
                            // main size is theirs plus gaps. Laid out across the whole line it took
                            // its max-width (Wikipedia's icon buttons: 448px, the icon centred in it).
                            // Web-compatible intrinsic sizing (§9.9.1.2) sums each item's
                            // max-content contribution; it does not use a common flex fraction.
                            let outer (c: MLayoutBox) =
                                let m = c.style.BoxModel.Margin
                                let natural = flexNaturalMainSize true c c.width
                                let basis = intrinsicFlexBasis true c natural
                                let contribution = flexContribution (c.style.FlexGrow |> Option.defaultValue 0.0) (c.style.FlexShrink |> Option.defaultValue 1.0) basis natural
                                let bounded = match c.style.BoxModel.MaxWidth with Some w -> min contribution (flexBorderBox true c w) | None -> contribution
                                let size = match c.style.BoxModel.MinWidth with Some w -> max bounded (flexBorderBox true c w) | None -> bounded
                                size + m.Left + m.Right
                            let intrinsic =
                                (childList |> List.sumBy outer) + mainGap * float (max 0 (childList.Length - 1))
                            // min-width counts before the items are placed: a 20px icon in a
                            // min-width: 32px, justify-content: center button sits in its middle.
                            let minInner =
                                match style.BoxModel.MinWidth with
                                | Some w ->
                                    match style.BoxModel.BoxSizing with
                                    | BorderBox -> w - inset.Left - inset.Right
                                    | ContentBox -> w
                                | None -> 0.0
                            min ownWidth (max intrinsic minInner)
                        elif isRow then ownWidth
                        else
                            // Flex column main-axis = container height. Without an
                            // explicit Height, shrink-to-fit. We do NOT fall back to
                            // ctx.ContainingHeight here — that is set by every
                            // ancestor with an explicit height (and ultimately by
                            // the viewport at the root), so using it would inflate
                            // every flex-column container without an explicit height
                            // to the viewport, making nested floats huge.
                            match style.Height with
                            | Some h -> contentBoxHeight h
                            | None -> 100000.0  // shrink-to-fit

                    let columnMaxMainSize =
                        if not isRow && style.Height.IsNone then
                            style.BoxModel.MaxHeight |> Option.map contentBoxHeight
                        else None

                    // Resolve percentage-dependent bases against the actual inner main size,
                    // never the intrinsic-measure placeholder.
                    // flex-basis: auto uses the item's width. A percentage width was measured as auto (the
                    // measuring pass has no containing width); against a definite row it is that
                    // fraction of the container (react.dev's w-full header row).
                    let percentWidthBasis (item: MLayoutBox) =
                        if not isRow || containerMainSize >= 50000.0 then None
                        else
                            match item.computed |> Map.tryFind "width" with
                            | Some (Length (pct, "%")) ->
                                Some (flexBorderBox true item (pct / 100.0 * containerMainSize))
                            | Some (Calc _ as value) ->
                                let itemCtx =
                                    { childCtx with
                                        FontSize = item.style.FontSize
                                        LineHeight = item.style.FontSize * (item.style.LineHeight |> Option.defaultValue 1.15) }
                                Units.resolveWithPercentageBase (Some containerMainSize) itemCtx value
                                |> Option.map (fun px -> flexBorderBox true item (max 0.0 px))
                            | _ -> None
                    let mainEdges = flexMainEdges isRow
                    let outerMainSize = flexBorderBox isRow
                    let naturalFlexMainSize item natural = flexNaturalMainSize isRow item natural
                    let resolveFlexBasis (item: MLayoutBox) (naturalSize: float) =
                        match item.style.FlexBasis with
                        | Some (FlexBasis.Pixels px) -> outerMainSize item px
                        | Some (FlexBasis.Percentage p) when containerMainSize < 50000.0 ->
                            outerMainSize item (p / 100.0 * containerMainSize)
                        | Some (FlexBasis.Calculation expr) when containerMainSize < 50000.0 ->
                            match Units.evalCalcTypedWithPercentageBase (Some containerMainSize) Units.Context.defaults expr with
                            | Some (px, Units.CalcLengthPercentageValue) -> outerMainSize item (max 0.0 px)
                            | _ -> naturalSize
                        | Some _ -> naturalSize
                        | None ->
                            match percentWidthBasis item with
                            | Some preferred -> preferred
                            | None -> naturalFlexMainSize item naturalSize

                    let rowWidthReference =
                        if isRow && containerMainSize < 50000.0 then Some containerMainSize else None

                    // Cyclic width limits left unresolved by intrinsic measurement
                    // take their percentage base from the definite flex container.
                    let resolveRowWidthLimit (item: MLayoutBox) property measured =
                        match measured, rowWidthReference with
                        | None, Some reference ->
                            match Map.tryFind property item.computed with
                            | Some (Length (pct, "%")) -> Some (pct / 100.0 * reference)
                            | Some (Calc _ as value) ->
                                let itemCtx =
                                    { childCtx with
                                        FontSize = item.style.FontSize
                                        LineHeight = item.style.FontSize * (item.style.LineHeight |> Option.defaultValue 1.15)
                                        QueryContainerWidth = queryContainerWidth ()
                                        QueryContainerHeight = queryContainerHeight () }
                                Units.resolveWithPercentageBase rowWidthReference itemCtx value
                            | _ -> None
                        | _ -> measured

                    let mainMargin (c: MLayoutBox) =
                        let m = c.style.BoxModel.Margin
                        if isRow then m.Left + m.Right else m.Top + m.Bottom
                    let mainLimits (c: MLayoutBox) =
                        let bm = c.style.BoxModel
                        let maxSize = if isRow then resolveRowWidthLimit c "max-width" bm.MaxWidth else bm.MaxHeight
                        let mx = maxSize |> Option.map (outerMainSize c) |> Option.defaultValue System.Double.MaxValue
                        let mn =
                            match (if isRow then resolveRowWidthLimit c "min-width" bm.MinWidth else bm.MinHeight) with
                            | Some v -> outerMainSize c v
                            | None ->
                                let nonScrollable o = o = Visible || o = Clip
                                if (c.style.OverflowX |> Option.forall nonScrollable) && (c.style.OverflowY |> Option.forall nonScrollable) then
                                    // Flexbox §4.5 combines content and transferred
                                    // suggestions differently for replaced items.
                                    let content = if isRow then minContentInlineSize stats.selectors childCtx c else minContentBlockSize c
                                    let contentMinimum =
                                        match c.style.AspectRatio with
                                        | Some (rw, rh) ->
                                            let minCross, maxCross = flexRatioCrossLimits isRow c
                                            let project = flexRatioMainSize isRow c rw rh
                                            let clamped = min content (maxCross |> Option.map project |> Option.defaultValue content)
                                            let clamped = max clamped (minCross |> Option.map project |> Option.defaultValue clamped)
                                            match flexTransferredMainSize isRow c rw rh with
                                            | Some transferred ->
                                                if isReplacedTag c.tag then min clamped transferred else max clamped transferred
                                            | None -> clamped
                                        | None -> content
                                    let preferred =
                                        if isRow then percentWidthBasis c |> Option.orElseWith (fun () -> c.style.Width |> Option.map (outerMainSize c))
                                        else c.style.Height |> Option.map (outerMainSize c)
                                    // A preferred size caps the minimum; the flex basis does not.
                                    min mx (max (mainEdges c) (min contentMinimum (preferred |> Option.defaultValue contentMinimum)))
                                else mainEdges c
                        mn, mx
                    // Line breaking and flexible length resolution use the same
                    // bases and limits, including the recursive automatic minimum.
                    let measureItem (item: MLayoutBox) =
                        let basis = resolveFlexBasis item (if isRow then item.width else item.height)
                        let mn, mx = mainLimits item
                        (item, item.style.FlexGrow |> Option.defaultValue 0.0,
                         item.style.FlexShrink |> Option.defaultValue 1.0, basis, mn, mx)

                    // Wrap children into lines based on flex-wrap
                    let wrapChildren (items: FlexItemMetrics list) =
                        match flexWrap with
                        | NoWrap ->
                            if items.IsEmpty then []
                            else [items]  // Single line
                        | Wrap | WrapReverse ->
                            // Split into lines based on hypothetical main size
                            let rec splitIntoLines (remaining: FlexItemMetrics list) (currentLine: FlexItemMetrics list) (currentLineSize: float) =
                                match remaining with
                                | [] ->
                                    if currentLine.IsEmpty then []
                                    else [List.rev currentLine]
                                | ((box, _, _, basis, mn, mx) as item) :: rest ->
                                    let itemSize = max mn (min mx basis) + mainMargin box
                                    let gapSize = if currentLine.IsEmpty then 0.0 else gap
                                    let newLineSize = currentLineSize + itemSize + gapSize

                                    if currentLine.IsEmpty || newLineSize <= containerMainSize then
                                        // Item fits on current line
                                        splitIntoLines rest (item :: currentLine) newLineSize
                                    else
                                        // Start new line
                                        let completedLine = List.rev currentLine
                                        completedLine :: splitIntoLines rest [item] itemSize
                            splitIntoLines items [] 0.0

                    let lines = childList |> List.map measureItem |> wrapChildren
                    let reverseCross = flexWrap = WrapReverse
                    let lines = if reverseCross then List.rev lines else lines

                    let flexItemBaseline (box: MLayoutBox) =
                        let rec firstTextOffset accY (b: MLayoutBox) =
                            if b.tag = "text" then Some (accY, b)
                            else b.children |> List.tryPick (fun child -> firstTextOffset (accY + child.y) child)
                        if isReplacedTag box.tag then box.height
                        else
                            match firstTextOffset 0.0 box with
                            | Some (textY, textBox) -> textY + textBaseline textBox.style
                            | None -> box.height

                    // Layout each line and compute line sizes
                    let layoutLine (lineItems: FlexItemMetrics list) : (MLayoutBox * float) list * float =
                        // §9.7 distributes only space not occupied by gaps or margins.
                        let arr = List.toArray lineItems
                        let n = arr.Length
                        let hyp b mn mx = max mn (min mx b)
                        let sumHyp = arr |> Array.sumBy (fun (_,_,_,b,mn,mx) -> hyp b mn mx)
                        let gapsAndMargins = gap * float (max 0 (n - 1)) + Array.sumBy (fun (c,_,_,_,_,_) -> mainMargin c) arr
                        let effectiveMainSize =
                            if containerMainSize >= 50000.0 then
                                match columnMaxMainSize with
                                | Some maxH when sumHyp + gapsAndMargins > maxH -> maxH
                                | _ -> containerMainSize
                            else containerMainSize
                        let available = effectiveMainSize - gapsAndMargins
                        let clampedItems =
                            if n = 0 then []
                            elif effectiveMainSize >= 50000.0 then
                                arr
                                |> Array.map (fun (c, g, s, basis, mn, mx) ->
                                    let contribution = flexContribution g s basis (if isRow then c.width else c.height)
                                    c, max mn (min mx contribution))
                                |> Array.toList
                            else
                                let useGrow = available > sumHyp
                                let target = Array.zeroCreate n
                                let frozen = Array.zeroCreate n
                                // Freeze inflexible items up-front (zero factor, or hypothetical already
                                // past the basis in the direction we'd flex).
                                for i in 0 .. n - 1 do
                                    let (_,g,s,b,mn,mx) = arr.[i]
                                    let factor = if useGrow then g else s
                                    let h = hyp b mn mx
                                    if factor = 0.0 || (useGrow && b > h) || (not useGrow && b < h) then
                                        frozen.[i] <- true
                                        target.[i] <- h
                                let mutable initialFree = available
                                for i in 0 .. n - 1 do
                                    let (_,_,_,basis,_,_) = arr.[i]
                                    initialFree <- initialFree - (if frozen.[i] then target.[i] else basis)
                                let weight c g s b = if useGrow then g else s * max 0.0 (b - mainEdges c)
                                let mutable cont = true
                                while cont do
                                    let unfrozen = [ for i in 0 .. n - 1 do if not frozen.[i] then yield i ]
                                    if List.isEmpty unfrozen then cont <- false
                                    else
                                        let mutable free = available
                                        let mutable factors = 0.0
                                        let mutable weights = 0.0
                                        for i in 0 .. n - 1 do
                                            let (c,g,s,b,_,_) = arr.[i]
                                            free <- free - (if frozen.[i] then target.[i] else b)
                                            if not frozen.[i] then
                                                factors <- factors + (if useGrow then g else s)
                                                weights <- weights + weight c g s b
                                        if factors < 1.0 && abs (initialFree * factors) < abs free then
                                            free <- initialFree * factors
                                        for i in unfrozen do
                                            let (c,g,s,b,_,_) = arr.[i]
                                            target.[i] <- b + (if weights > 0.0 then free * weight c g s b / weights else 0.0)
                                        let mutable totalViolation = 0.0
                                        let flags = Array.zeroCreate n
                                        for i in unfrozen do
                                            let (_,_,_,_,mn,mx) = arr.[i]
                                            let unclamped = max 0.0 target.[i]
                                            let clamped = max mn (min mx unclamped)
                                            flags.[i] <- (if clamped > unclamped then -1 elif clamped < unclamped then 1 else 0)
                                            totalViolation <- totalViolation + (clamped - unclamped)
                                            target.[i] <- clamped
                                        if abs totalViolation < 0.01 then cont <- false
                                        elif totalViolation > 0.0 then for i in unfrozen do (if flags.[i] = -1 then frozen.[i] <- true)
                                        else for i in unfrozen do (if flags.[i] = 1 then frozen.[i] <- true)
                                arr |> Array.mapi (fun i (c,_,_,_,_,_) -> (c, target.[i])) |> Array.toList

                        if not isRow then
                            let crossSize =
                                clampedItems |> List.map (fun (c, _) ->
                                    let m = c.style.BoxModel.Margin
                                    c.width + (m.Left + m.Right)) |> List.max
                            clampedItems, crossSize
                        else
                            // The row's cross size comes from the final boxes, not the
                            // intrinsic ones. Reflow text here only if no layout replaces it.
                            let needsTextReflow =
                                clampedItems |> List.exists (fun (c, w) ->
                                    match c.textPaint with
                                    | MeasuredText (_, wrapWidth) -> wrapWidth <> w
                                    | _ -> false)
                            let newItems = clampedItems |> List.map (fun (box, mainSize) ->
                                // A text reflow assigns all the line's item widths.
                                let keepMeasured =
                                    containerMainSize >= 50000.0 && flexMeasureDepth > 0
                                    && (needsTextReflow || abs (box.width - mainSize) < 0.01) && box.style.AspectRatio.IsNone
                                match (if keepMeasured then ValueNone else itemRelayout stats styleCache box.nodeId) with
                                | ValueSome relayout ->
                                    // A final flex width is already a border-box size. Keep
                                    // the parent's percentage reference separate so descendants
                                    // lay out at that size rather than at a percentage of it.
                                    let relayoutWidth =
                                        match rowWidthReference with
                                        | Some _ -> mainSize
                                        | None ->
                                            let m = box.style.BoxModel.Margin
                                            mainSize + m.Left + m.Right
                                    let newBox, nc = relayout rowWidthReference relayoutWidth ValueNone cache
                                    cache <- nc
                                    (newBox, mainSize)
                                | ValueNone ->
                                    (if needsTextReflow then withTextWidth box mainSize else box), mainSize)
                            let crossSize = newItems |> List.fold (fun height (c, _) ->
                                let m = c.style.BoxModel.Margin
                                max height (c.height + m.Top + m.Bottom)) 0.0
                            newItems, crossSize

                    let laidOutLines = lines |> List.map layoutLine

                    // CSS Flexbox 9.4 step 15: a single-line container with a definite cross size
                    // has a line that is exactly that size. A column's cross size is its width:
                    // definite when the container fills its containing block (not inline-flex /
                    // float / abspos / button, which lay their children out at the 100000
                    // sentinel). Taking the widest item instead shrank react.dev's hero column to
                    // its widest line once its centred items were fit-content.
                    let laidOutLines =
                        match laidOutLines with
                        | [ (items, _) ] when flexWrap = NoWrap && isRow && style.Height.IsSome ->
                            [ (items, contentBoxHeight style.Height.Value) ]
                        | [ (items, _) ] when flexWrap = NoWrap && not isRow && childAvailWidth < 50000.0 ->
                            [ (items, childAvailWidth) ]
                        | _ -> laidOutLines

                    let lineCrossSizes = laidOutLines |> List.map snd
                    let totalCrossSize = (lineCrossSizes |> List.sum) + crossGap * float (max 0 (lines.Length - 1))

                    // Calculate cross-axis start position based on align-content
                    // A row's cross size is at least its min-height (CSS Flexbox 9.4 step 15 clamps a
                    // single line to the container's min / max cross size): Wikipedia's tabs are inline-flex,
                    // align-items: center, min-height: 32px, and their text sat at the top.
                    let containerCrossSize =
                        if isRow then
                            match style.Height with
                            | Some h -> contentBoxHeight h
                            | None ->
                                let atLeast = style.BoxModel.MinHeight |> Option.map contentBoxHeight |> Option.defaultValue 0.0
                                max atLeast totalCrossSize
                        elif childAvailWidth < 50000.0 then childAvailWidth
                        else totalCrossSize
                    let crossFreeSpace = containerCrossSize - totalCrossSize

                    let (crossStartOffset, crossLineSpacing) =
                        match alignContent with
                        // Lines are in physical order above. Reversal also swaps
                        // which edge is flex-start, even when there is only one line.
                        | AlignContentFlexStart -> ((if reverseCross then crossFreeSpace else 0.0), crossGap)
                        | AlignContentFlexEnd -> ((if reverseCross then 0.0 else crossFreeSpace), crossGap)
                        | AlignContentCenter -> (crossFreeSpace / 2.0, crossGap)
                        | AlignContentSpaceBetween ->
                            if lines.Length > 1 then (0.0, crossGap + crossFreeSpace / float (lines.Length - 1))
                            else (0.0, crossGap)
                        | AlignContentSpaceAround ->
                            let space = crossFreeSpace / float lines.Length
                            (space / 2.0, crossGap + space)
                        | AlignContentSpaceEvenly ->
                            let space = crossFreeSpace / float (lines.Length + 1)
                            (space, crossGap + space)
                        | AlignContentStretch -> (0.0, crossGap)

                    // Position items in each line
                    let positionedItems = ResizeArray<MLayoutBox>()
                    let mutable crossPos = (if isRow then inset.Top else inset.Left) + crossStartOffset

                    // Check if we're in shrink-to-fit mode (container will shrink to content)
                    let shrinkToFitMode = containerMainSize > 50000.0

                    // For align-content: stretch, distribute extra cross space to lines
                    let stretchedLineCrossSizes =
                        if alignContent = AlignContentStretch && crossFreeSpace > 0.0 && lines.Length > 0 then
                            let extraPerLine = crossFreeSpace / float lines.Length
                            lineCrossSizes |> List.map (fun lcs -> lcs + extraPerLine)
                        else
                            lineCrossSizes

                    for (lineIdx, (lineItemsWithSize, _)) in laidOutLines |> List.indexed do
                        let lineCrossSize = stretchedLineCrossSizes.[lineIdx]
                        let lineBaseline =
                            if isRow then
                                let baselineItems =
                                    lineItemsWithSize
                                    |> List.choose (fun (c, _) ->
                                        if (c.style.AlignSelf |> Option.defaultValue alignItems) = AlignBaseline then
                                            Some (c.style.BoxModel.Margin.Top + flexItemBaseline c)
                                        else None)
                                if baselineItems.IsEmpty then None else Some (baselineItems |> List.max)
                            else None
                        // Apply justify-content for this line (include margins in total)
                        let lineMainSize =
                            (lineItemsWithSize |> List.sumBy (fun (c, sz) ->
                                let m = c.style.BoxModel.Margin
                                sz + (if isRow then m.Left + m.Right else m.Top + m.Bottom)))
                            + gap * float (max 0 (lineItemsWithSize.Length - 1))
                        // In shrink-to-fit mode, container shrinks to content so no free space for justify
                        let lineFreeSpace = if shrinkToFitMode then 0.0 else containerMainSize - lineMainSize

                        let basePadding = if isRow then inset.Left else inset.Top
                        // CSS Flexbox §8.1: positive free space is first absorbed by main-axis
                        // auto margins (distributed equally); if any auto margin takes space,
                        // justify-content is ignored. Only the row main axis tracks auto-ness
                        // (MarginLeft/RightAuto); column main-axis autos are not yet modeled.
                        let autoMarginCount =
                            lineItemsWithSize |> List.sumBy (fun (c, _) ->
                                if isRow then
                                    (if c.style.BoxModel.MarginLeftAuto then 1 else 0)
                                    + (if c.style.BoxModel.MarginRightAuto then 1 else 0)
                                else
                                    (if c.style.BoxModel.MarginTopAuto then 1 else 0)
                                    + (if c.style.BoxModel.MarginBottomAuto then 1 else 0))
                        let hasAutoMargins = autoMarginCount > 0 && lineFreeSpace > 0.0
                        let autoMarginExtra = if hasAutoMargins then lineFreeSpace / float autoMarginCount else 0.0
                        // For row-reverse/column-reverse the main-start and main-end are
                        // swapped: lay items out in reverse order and flip flex-start <-> flex-end
                        // (space-* are symmetric under reversal). This yields correct packing in
                        // both resolved and shrink-to-fit modes (where lineFreeSpace is 0).
                        let effectiveJustify =
                            if isReverse then
                                match justifyContent with
                                | JustifyFlexStart -> JustifyFlexEnd
                                | JustifyFlexEnd -> JustifyFlexStart
                                | other -> other
                            else justifyContent
                        let (mainStartOffset, mainItemSpacing) =
                            if hasAutoMargins then (basePadding, gap)
                            else
                            match effectiveJustify with
                            | JustifyFlexStart -> (basePadding, gap)
                            | JustifyFlexEnd -> (basePadding + lineFreeSpace, gap)
                            | JustifyCenter -> (basePadding + lineFreeSpace / 2.0, gap)
                            | SpaceBetween ->
                                if lineItemsWithSize.Length > 1 then
                                    (basePadding, gap + lineFreeSpace / float (lineItemsWithSize.Length - 1))
                                else
                                    (basePadding, gap)
                            | SpaceAround ->
                                let space = lineFreeSpace / float lineItemsWithSize.Length
                                (basePadding + space / 2.0, gap + space)
                            | SpaceEvenly ->
                                let space = lineFreeSpace / float (lineItemsWithSize.Length + 1)
                                (basePadding + space, gap + space)

                        let mutable mainPos = mainStartOffset

                        let orderedLineItems = if isReverse then List.rev lineItemsWithSize else lineItemsWithSize
                        for (childBox, mainSize) in orderedLineItems do
                            let bm = childBox.style.BoxModel
                            let childMargin = bm.Margin

                            // Apply align-items for cross axis positioning (CSS Flexbox §8.1: cross-axis
                            // auto margins absorb free space and override align-self / stretch).
                            // crossOffset is the offset of the item's MARGIN box within the line cross size;
                            // the border box then sits crossMarginStart inside it (added below).
                            let childCrossSize = if isRow then childBox.height else childBox.width
                            let childCrossMargin =
                                if isRow then childMargin.Top + childMargin.Bottom else childMargin.Left + childMargin.Right
                            let childOuterCross = childCrossSize + childCrossMargin
                            let crossLeadAuto = if isRow then bm.MarginTopAuto else bm.MarginLeftAuto
                            let crossTrailAuto = if isRow then bm.MarginBottomAuto else bm.MarginRightAuto
                            let align = childBox.style.AlignSelf |> Option.defaultValue alignItems
                            let crossOffset =
                                if crossLeadAuto && crossTrailAuto then max 0.0 ((lineCrossSize - childOuterCross) / 2.0)
                                elif crossLeadAuto then max 0.0 (lineCrossSize - childOuterCross)
                                elif crossTrailAuto then 0.0
                                else
                                    match align with
                                    | AlignFlexStart -> 0.0
                                    | AlignFlexEnd -> lineCrossSize - childOuterCross
                                    | AlignCenter -> (lineCrossSize - childOuterCross) / 2.0
                                    | AlignBaseline ->
                                        match lineBaseline with
                                        | Some baseline when isRow -> baseline - (childMargin.Top + flexItemBaseline childBox)
                                        | _ -> 0.0
                                    | AlignStretch -> 0.0

                            // Apply relative/sticky positioning offset
                            let (xOffset, yOffset) =
                                match childBox.style.Position with
                                | Relative ->  // sticky handled below (natural pos at rest)
                                    let left = childBox.style.Left |> Option.defaultValue 0.0
                                    let top = childBox.style.Top |> Option.defaultValue 0.0
                                    (left, top)
                                | _ -> (0.0, 0.0)

                            // Add leading margin before item. A main-axis auto margin
                            // (row left/right) additionally absorbs its share of free space.
                            let leadingAuto = if isRow then bm.MarginLeftAuto else bm.MarginTopAuto
                            let trailingAuto = if isRow then bm.MarginRightAuto else bm.MarginBottomAuto
                            let mainMarginStart = (if isRow then childMargin.Left else childMargin.Top) + (if leadingAuto then autoMarginExtra else 0.0)
                            let mainMarginEnd = (if isRow then childMargin.Right else childMargin.Bottom) + (if trailingAuto then autoMarginExtra else 0.0)
                            let crossMarginStart = if isRow then childMargin.Top else childMargin.Left
                            mainPos <- mainPos + mainMarginStart

                            let finalBox =
                                if isRow then
                                    let resized =
                                        match childBox.textPaint with
                                        | MeasuredText _ -> withTextWidth childBox mainSize
                                        | _ -> childBox
                                    let stretched =
                                        match align with
                                        | AlignStretch when not crossLeadAuto && not crossTrailAuto && childBox.style.Height.IsNone && childBox.style.HeightKeyword.IsNone ->
                                            // The used cross size is definite for laying out descendants
                                            // (Flexbox §9.4); resizing only the outer box misses free space
                                            // in a nested column, as well as percentage heights.
                                            let assigned = if resized.width = mainSize then resized else { resized with width = mainSize }
                                            relayoutItemAtHeight assigned rowWidthReference (lineCrossSize - childCrossMargin)
                                        | _ -> resized
                                    { stretched with x = mainPos + xOffset; y = crossPos + crossOffset + crossMarginStart + yOffset
                                                     width = mainSize }
                                else
                                    if align = AlignStretch && not crossLeadAuto && not crossTrailAuto && childBox.style.Width.IsNone then
                                        let stretched = relayoutItemAtWidth childBox rowWidthReference (lineCrossSize - childCrossMargin) mainSize
                                        { stretched with x = crossPos + crossOffset + crossMarginStart + xOffset; y = mainPos + yOffset
                                                         height = mainSize }
                                    else
                                        let resized0 =
                                            if abs (mainSize - childBox.height) > 0.01 then
                                                relayoutItemAtHeight childBox rowWidthReference mainSize
                                            else
                                                childBox
                                        let resized =
                                            match resized0.textPaint with
                                            | MeasuredText _ -> withTextWidth resized0 resized0.width
                                            | _ -> resized0
                                        { resized with x = crossPos + crossOffset + crossMarginStart + xOffset; y = mainPos + yOffset
                                                       width = resized.width; height = mainSize }

                            positionedItems.Add(finalBox)
                            mainPos <- mainPos + mainSize + mainMarginEnd + mainItemSpacing

                        crossPos <- crossPos + lineCrossSize + crossLineSpacing

                    // For shrink-to-fit mode (large containerMainSize), use actual content size.
                    // When positionedItems is empty (no children, or all children produced zero-size
                    // boxes), the main-axis size collapses to just the insets — NEVER fall back to
                    // containerMainSize, since that is the 100000 placeholder and would inflate the
                    // container to ~100k pixels.
                    let shrinkToFit = containerMainSize > 50000.0
                    let (cWidth, cHeight) =
                        if shrinkToFit then
                            if isRow then
                                let width = laidOutLines |> List.fold (fun widest (items, _) ->
                                    let size = (items |> List.sumBy (fun (c, w) -> w + mainMargin c)) + gap * float (max 0 (items.Length - 1))
                                    max widest size) 0.0
                                (width + inset.Left + inset.Right, totalCrossSize + inset.Top + inset.Bottom)
                            else
                                let items = positionedItems |> List.ofSeq
                                let maxBottom =
                                    if items.IsEmpty then inset.Top
                                    else max inset.Top (items |> List.map (fun b -> b.y + b.height + b.style.BoxModel.Margin.Bottom) |> List.max)
                                (containerCrossSize + inset.Left + inset.Right, maxBottom + inset.Bottom)
                        else
                            let w = if isRow then containerMainSize + inset.Left + inset.Right
                                    else containerCrossSize + inset.Left + inset.Right
                            let h = if isRow then totalCrossSize + inset.Top + inset.Bottom
                                    else containerMainSize + inset.Top + inset.Bottom
                            (w, h)
                    // Re-attach out-of-flow children preserving DOM document order relative to
                    // in-flow flex items (their static position is at container content origin
                    // until positionAbsoluteElements resolves them).
                    if outOfFlowIndexed.IsEmpty then
                        (cWidth, cHeight, positionedItems |> List.ofSeq)
                    else
                        let mutable anonCursor = 0
                        let tagged = ResizeArray<int * MLayoutBox>(positionedItems.Count + outOfFlowIndexed.Length)
                        for item in positionedItems do
                            let domIdx =
                                if item.nodeId > 0 then
                                    match inFlowDomIndex.TryGetValue item.nodeId with
                                    | true, idx -> idx
                                    | _ -> 0
                                else
                                    let idx = if anonCursor < inFlowAnonIndices.Count then inFlowAnonIndices.[anonCursor] else 0
                                    anonCursor <- anonCursor + 1
                                    idx
                            let ord = max -1000 (min 1000 (item.style.Order |> Option.defaultValue 0))
                            tagged.Add((ord * 1_000_000 + domIdx, item))
                        for (domIdx, oof) in outOfFlowIndexed do
                            tagged.Add((domIdx, { oof with x = inset.Left; y = inset.Top }))
                        let sorted = tagged |> List.ofSeq |> List.sortBy fst |> List.map snd
                        (cWidth, cHeight, sorted)

                | Grid | InlineGrid ->
                    let collected = ResizeArray<MLayoutBox * int>()
                    let mutable outOfFlow = []
                    let mutable gridDomIdx = 0
                    let mutable hasNonZeroOrder = false
                    for child in allChildBoxes do
                        if child.style.Display <> DisplayNone && child.tag <> "comment" && not (isWhitespaceOnly child) then
                            if child.style.Position = Absolute || child.style.Position = Fixed then
                                outOfFlow <- (gridDomIdx, child) :: outOfFlow
                            else
                                if (child.style.Order |> Option.defaultValue 0) <> 0 then hasNonZeroOrder <- true
                                collected.Add((child, gridDomIdx))
                        gridDomIdx <- gridDomIdx + 1
                    // CSS Grid §5.1: auto-placement and track sizing traverse grid items
                    // in `order`-modified document order.
                    let orderedCollected =
                        if hasNonZeroOrder then
                            collected
                            |> Seq.sortBy (fun (c, di) -> (c.style.Order |> Option.defaultValue 0, di))
                            |> Seq.toArray
                        else
                            collected.ToArray()
                    let childList = ResizeArray<MLayoutBox>(orderedCollected.Length)
                    let childDomIndices = ResizeArray<int>(orderedCollected.Length)
                    for (c, di) in orderedCollected do
                        childList.Add(c)
                        childDomIndices.Add(di)
                    let useSubgridColumns = style.SubgridColumns && parentGridColumns.IsSome && parentGridColumns.Value.Owner = node.id
                    let useSubgridRows = style.SubgridRows && parentGridRows.IsSome && parentGridRows.Value.Owner = node.id
                    // Cascade expands gap into both longhands. Only the current
                    // axis matters: normal uses the parent gutter on a shared
                    // axis and zero on an independent axis. Explicit zero wins.
                    let colGap = style.ColumnGap |> Option.defaultValue (if useSubgridColumns then parentGridColumns.Value.Gutter else 0.0)
                    let rowGap = style.RowGap |> Option.defaultValue (if useSubgridRows then parentGridRows.Value.Gutter else 0.0)

                    // Parse track sizes
                    let rawColTracks = style.GridTemplateColumns |> Option.defaultValue []
                    let rowTracks = style.GridTemplateRows |> Option.defaultValue []

                    // Expand auto-fill/auto-fit: calculate how many repetitions fit
                    let expandAutoRepeat (tracks: Style.GridTrackSize list) (avail: float) (gap: float) =
                        let rec minSize (t: Style.GridTrackSize) =
                            match t with
                            | Style.GridPx px -> px
                            | Style.GridPercent pct -> avail * pct / 100.0
                            | Style.GridMinMax(minT, _) -> minSize minT
                            | Style.GridMinContent -> 0.0
                            | _ -> 0.0  // fr/auto: no fixed minimum
                        let result = ResizeArray<Style.GridTrackSize>()
                        for t in tracks do
                            match t with
                            | Style.GridAutoFill pattern | Style.GridAutoFit pattern ->
                                // Sum the minimum width of one repetition of the pattern
                                let patternMinWidth = pattern |> List.sumBy minSize
                                if patternMinWidth > 0.0 then
                                    // How many repetitions fit? n*min + (n-1)*gap <= avail
                                    let n = max 1 (int (floor ((avail + gap) / (patternMinWidth + gap))))
                                    for _ in 1..n do
                                        for p in pattern do result.Add(p)
                                else
                                    // No fixed minimum, default to 1 repetition
                                    for p in pattern do result.Add(p)
                            | other -> result.Add(other)
                        result |> Seq.toList

                    let colTracks = expandAutoRepeat rawColTracks childAvailWidth colGap

                    let areaCols, areaRows = gridAreaExtent style
                    let subgridCols = if useSubgridColumns then parentGridColumns.Value.Span else 0
                    let subgridRows = if useSubgridRows then parentGridRows.Value.Span else 0
                    let explicitCols = if useSubgridColumns then subgridCols else max colTracks.Length areaCols
                    let explicitRows = if useSubgridRows then subgridRows else max rowTracks.Length areaRows
                    let placements =
                        Array.init childList.Count (fun idx -> gridItemPlacement style childList.[idx].style explicitCols explicitRows)
                    let firstCol, endCol, firstRow, endRow, gridPositions =
                        placeGridItems style.GridAutoFlow explicitCols explicitRows subgridCols subgridRows placements
                    let rowTracks = if useSubgridRows then [||] else gridTracks firstRow endRow style.GridAutoRows rowTracks

                    // Calculate column widths
                    let rec resolveTrackSize (track: Style.GridTrackSize) (available: float) (frTotal: float) (frUnit: float) : float =
                        match track with
                        | Style.GridAuto -> 0.0  // Will be sized by content
                        | Style.GridFr f -> f * frUnit
                        | Style.GridPx px -> px
                        | Style.GridPercent pct -> available * pct / 100.0
                        | Style.GridMinContent -> 0.0  // TODO: measure content
                        | Style.GridMaxContent -> available  // TODO: measure content
                        | Style.GridMinMax(minT, maxT) ->
                            let minV = resolveTrackSize minT available frTotal frUnit
                            let maxV = resolveTrackSize maxT available frTotal frUnit
                            max minV maxV
                        | Style.GridAutoFill _ | Style.GridAutoFit _ -> 0.0  // already expanded

                    let rec trackFr = function
                        | Style.GridFr f -> f
                        | Style.GridMinMax (_, maxTrack) -> trackFr maxTrack
                        | _ -> 0.0
                    let autoMaximum = function
                        | Style.GridAuto | Style.GridMinMax (_, Style.GridAuto) -> true
                        | _ -> false
                    let distributeGridFr (tracks: Style.GridTrackSize[]) (sizes: float[]) space =
                        let mutable inflexibleTotal = 0.0
                        let mutable active = []
                        for i in 0 .. tracks.Length - 1 do
                            let fr = trackFr tracks.[i]
                            if fr > 0.0 then active <- (i, fr) :: active
                            else inflexibleTotal <- inflexibleTotal + sizes.[i]
                        let mutable remaining = space - inflexibleTotal
                        while not active.IsEmpty do
                            let frSum = active |> List.sumBy snd
                            let fraction = max 0.0 remaining / max 1.0 frSum
                            let mutable frozen = false
                            for i, fr in active do
                                if sizes.[i] > fr * fraction then
                                    remaining <- remaining - sizes.[i]
                                    frozen <- true
                            if frozen then
                                active <- active |> List.filter (fun (i, fr) -> sizes.[i] <= fr * fraction)
                            else
                                for i, fr in active do sizes.[i] <- fr * fraction
                                active <- []

                    let columnWidths =
                        if useSubgridColumns then subgridTracks parentGridColumns.Value colGap
                        else
                            let tracks = gridTracks firstCol endCol style.GridAutoColumns colTracks
                            if tracks.Length = 0 && childAvailWidth < 50000.0 then [| childAvailWidth |]
                            else
                                let colGapsTotal' = colGap * float (max 0 (tracks.Length - 1))
                                // Start tracks at their fixed or intrinsic minimums, grow
                                // inflexible tracks toward their limits, then distribute fr.
                                // A grid item's automatic minimum contributes only to tracks
                                // with an intrinsic minimum. A definite min-width (including
                                // zero) and scrollable overflow override that minimum.
                                let columnItems = Array.init tracks.Length (fun _ -> ResizeArray<MLayoutBox>())
                                for i in 0 .. childList.Count - 1 do
                                    let start, span, _, _ = gridPositions.[i]
                                    if span = 1 then columnItems.[start].Add(childList.[i])
                                // A width that does not depend on the grid area (no percentage), border box.
                                let definite (c: MLayoutBox) property resolved =
                                    match Map.tryFind property c.computed with
                                    | Some (Length (_, "%")) -> None
                                    | Some (Calc _ as value) when (Units.resolveWithPercentageBase None childCtx value).IsNone -> None
                                    | _ -> resolved |> Option.map (flexBorderBox true c)
                                let outerMinimum (c: MLayoutBox) =
                                    let bm = c.style.BoxModel
                                    let edges = bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width
                                    let minimum =
                                        match bm.MinWidth with
                                        | Some w -> if bm.BoxSizing = ContentBox then w + edges else w
                                        | None ->
                                            let visible =
                                                c.style.OverflowX |> Option.forall (fun o -> o = Visible)
                                            if not visible then 0.0
                                            else
                                                // The content-based minimum (CSS Grid 2 §6.6): the smaller of the
                                                // specified size suggestion (a definite width) and the content
                                                // size suggestion (min-content, clamped by a definite max-width).
                                                let content = minContentInlineSize stats.selectors childCtx c
                                                let content =
                                                    match definite c "max-width" bm.MaxWidth with
                                                    | Some maxWidth -> min content maxWidth
                                                    | None -> content
                                                match definite c "width" c.style.Width with
                                                | Some width -> min width content
                                                | None -> content
                                    minimum + bm.Margin.Left + bm.Margin.Right
                                let outerMinContent (c: MLayoutBox) =
                                    let bm = c.style.BoxModel
                                    let definite = definite c
                                    // A preferred width contributes its used size, not the
                                    // item's automatic minimum (which can be its longest word).
                                    let preferred =
                                        match definite "width" c.style.Width with
                                        | Some w -> w
                                        | None -> minContentInlineSize stats.selectors childCtx c
                                    let bounded = min preferred (definite "max-width" bm.MaxWidth |> Option.defaultValue preferred)
                                    let minimum = definite "min-width" bm.MinWidth |> Option.defaultValue 0.0
                                    max bounded minimum + bm.Margin.Left + bm.Margin.Right
                                let contentMinimum i =
                                    columnItems.[i] |> Seq.fold (fun n c -> max n (outerMinimum c)) 0.0
                                let rec maxContent (c: MLayoutBox) =
                                    let bm = c.style.BoxModel
                                    let edges = bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width
                                    match c.style.Width with
                                    | Some w -> if bm.BoxSizing = ContentBox then w + edges else w
                                    | None when c.tag = "text" && c.textPaint = PositionedText -> c.width
                                    | None when c.tag = "text" ->
                                        let w =
                                            c.text
                                            |> Option.map (fun text -> Browser.TextMetrics.measureTextForStyle c.style (TextLayout.applyTextTransform text c.style.TextTransform))
                                            |> Option.defaultValue 0.0
                                        match c.style.TextIndent with
                                        | Some ti when ti < 0.0 -> max 0.0 (w + ti)
                                        | _ -> w
                                    | None when isReplacedTag c.tag -> c.width
                                    | None when hasInlineSizeContainment c -> edges
                                    | None ->
                                        let children = c.children
                                        let content =
                                            if hasOnlyInlineChildren children then children |> List.sumBy maxContent
                                            else children |> List.fold (fun n child -> max n (maxContent child)) 0.0
                                        max content (gridFixedTrackFloor true childCtx c) + edges
                                let contentMaximum i =
                                    columnItems.[i] |> Seq.fold (fun n c ->
                                        let m = c.style.BoxModel.Margin
                                        max n (maxContent c + m.Left + m.Right)) 0.0
                                let trackMinimum i = function
                                    | Style.GridAuto | Style.GridFr _ | Style.GridMinMax (Style.GridAuto, _) ->
                                        contentMinimum i
                                    | Style.GridMinContent | Style.GridMinMax (Style.GridMinContent, _) ->
                                        columnItems.[i] |> Seq.fold (fun n c -> max n (outerMinContent c)) 0.0
                                    | Style.GridMaxContent | Style.GridMinMax (Style.GridMaxContent, _) ->
                                        contentMaximum i
                                    | _ -> 0.0
                                let fixedOf (t: Style.GridTrackSize) =
                                    match t with
                                    | Style.GridAuto | Style.GridFr _ | Style.GridMaxContent -> 0.0
                                    | _ -> resolveTrackSize t childAvailWidth 0.0 0.0
                                let baseOf (t: Style.GridTrackSize) =
                                    match t with
                                    | Style.GridMinMax (minT, _) -> fixedOf minT
                                    | Style.GridFr _ | Style.GridAuto -> 0.0
                                    | _ -> fixedOf t
                                let limitOf i (t: Style.GridTrackSize) =
                                    match t with
                                    | Style.GridMinMax (minT, maxT) when trackFr maxT = 0.0 ->
                                        match maxT with
                                        | Style.GridAuto -> baseOf t
                                        | Style.GridMaxContent -> max (fixedOf minT) (contentMaximum i)
                                        | _ -> max (fixedOf minT) (fixedOf maxT)
                                    | Style.GridMaxContent -> contentMaximum i
                                    | _ -> baseOf t
                                let sizes = tracks |> Array.mapi (fun i t -> max (baseOf t) (trackMinimum i t))
                                // Spanning items (CSS Grid 2 §11.5.1): Steps 3 & 4.
                                // Distinguish non-flex intrinsic tracks from flexible (`fr`) tracks so a
                                // span crossing both bounded non-flex tracks (e.g. `minmax(0, 80px)`) and
                                // `1fr` gutters accounts for the non-flex tracks' growth limits before
                                // inflating the `fr` tracks.
                                let flexTrackMask =
                                    tracks |> Array.map (fun t -> trackFr t > 0.0)
                                let nonFlexIntrinsicMask =
                                    tracks |> Array.map (function
                                        | Style.GridAuto | Style.GridMinContent -> true
                                        | Style.GridMinMax ((Style.GridAuto | Style.GridMinContent), maxT) -> trackFr maxT = 0.0
                                        | _ -> false)
                                let minContentOnlyMask =
                                    tracks |> Array.map (function
                                        | Style.GridMinContent | Style.GridMinMax (Style.GridMinContent, _) -> true
                                        | _ -> false)
                                let spanningItems =
                                    [ for i in 0 .. childList.Count - 1 do
                                        let start, span, _, _ = gridPositions.[i]
                                        if span > 1 then yield (span, start, childList.[i]) ]
                                    |> List.sortBy (fun (span, _, _) -> span)
                                for (span, start, item) in spanningItems do
                                    let endIdx = min (tracks.Length - 1) (start + span - 1)
                                    let flexIndices =
                                        [ for idx in start .. endIdx do if flexTrackMask.[idx] then yield idx ]
                                    if flexIndices.IsEmpty then
                                        let intrinsicIndices =
                                            [ for idx in start .. endIdx do if nonFlexIntrinsicMask.[idx] then yield idx ]
                                        if not intrinsicIndices.IsEmpty then
                                            let mutable current = colGap * float (max 0 (endIdx - start))
                                            for idx in start .. endIdx do current <- current + sizes.[idx]
                                            let allMinContent = intrinsicIndices |> List.forall (fun idx -> minContentOnlyMask.[idx])
                                            let needed = if allMinContent then outerMinContent item else outerMinimum item
                                            if needed > current + 0.01 then
                                                let extra = (needed - current) / float intrinsicIndices.Length
                                                for idx in intrinsicIndices do sizes.[idx] <- sizes.[idx] + extra
                                    else
                                        let mutable spannedCapacity = colGap * float (max 0 (endIdx - start))
                                        for idx in start .. endIdx do
                                            if flexTrackMask.[idx] then spannedCapacity <- spannedCapacity + sizes.[idx]
                                            else spannedCapacity <- spannedCapacity + max sizes.[idx] (limitOf idx tracks.[idx])
                                        let needed = outerMinimum item
                                        if needed > spannedCapacity + 0.01 then
                                            let totalFlex = flexIndices |> List.sumBy (fun idx -> trackFr tracks.[idx])
                                            if totalFlex > 0.0 then
                                                let extra = needed - spannedCapacity
                                                for idx in flexIndices do
                                                    sizes.[idx] <- sizes.[idx] + extra * (trackFr tracks.[idx] / totalFlex)
                                let space = childAvailWidth - colGapsTotal'
                                // If there is just one growable track and it stretches, its final
                                // width is the remainder, regardless of its max-content limit.
                                // Don't walk (or remeasure) an entire article for that value.
                                let autoTracks = [ for i in 0 .. tracks.Length - 1 do if autoMaximum tracks.[i] then yield i ]
                                let loneStretch =
                                    autoTracks.Length = 1 && childAvailWidth < 50000.0 &&
                                    (tracks |> Array.forall (function Style.GridPx _ | Style.GridPercent _ | Style.GridMinContent | Style.GridAuto -> true | _ -> false))
                                let free = space - Array.sum sizes
                                if free > 0.01 && not loneStretch then
                                    let limits = tracks |> Array.mapi (fun i t -> if autoMaximum t then max sizes.[i] (contentMaximum i) else limitOf i t)
                                    for (span, start, item) in spanningItems do
                                        let endIdx = min (tracks.Length - 1) (start + span - 1)
                                        let growIndices =
                                            [ for idx in start .. endIdx do if autoMaximum tracks.[idx] then yield idx ]
                                        if not growIndices.IsEmpty then
                                            let mutable currentLimit = colGap * float (max 0 (endIdx - start))
                                            for idx in start .. endIdx do currentLimit <- currentLimit + limits.[idx]
                                            let m = item.style.BoxModel.Margin
                                            let itemMax = maxContent item + m.Left + m.Right
                                            if itemMax > currentLimit + 0.01 then
                                                let extra = (itemMax - currentLimit) / float growIndices.Length
                                                for idx in growIndices do limits.[idx] <- limits.[idx] + extra
                                    growGridTracks sizes limits free
                                if childAvailWidth < 50000.0 then
                                    distributeGridFr tracks sizes space
                                else
                                    let mutable flexFraction = 0.0
                                    for i in 0 .. tracks.Length - 1 do
                                        let fr = trackFr tracks.[i]
                                        if fr > 0.0 then
                                            flexFraction <- max flexFraction (max sizes.[i] (contentMaximum i) / fr)
                                    if flexFraction > 0.0 then
                                        for i in 0 .. tracks.Length - 1 do
                                            let fr = trackFr tracks.[i]
                                            if fr > 0.0 then
                                                sizes.[i] <- max sizes.[i] (fr * flexFraction)
                                // Auto maximums stretch equally with any remaining space, but
                                // only after flexible tracks have taken their share.
                                let remaining = max 0.0 (space - Array.sum sizes)
                                if childAvailWidth < 50000.0 && not autoTracks.IsEmpty && remaining > 0.0 then
                                    let share = remaining / float autoTracks.Length
                                    for i in autoTracks do sizes.[i] <- sizes.[i] + share
                                sizes

                    let colOffsets = gridTrackOffsets columnWidths
                    let colGapsTotal = colGap * float (max 0 (columnWidths.Length - 1))

                    // Reflow in the item's original selector context. Columns are
                    // known before row measurement; a later row pass must still
                    // supply them when the item is a subgrid on both axes.
                    let hasColumnSubgrid (b: MLayoutBox) =
                        (b.style.Display = Grid || b.style.Display = InlineGrid) && b.style.SubgridColumns
                    let relayoutSubgrid idx (item: MLayoutBox) width rows =
                        match itemRelayout stats styleCache item.nodeId with
                        | ValueNone -> item // generated box, no DOM node
                        | ValueSome relayout ->
                            let col, cols, row, rowCount = gridPositions.[idx]
                            let prevCols, prevRows = parentGridColumns, parentGridRows
                            markSelectiveImageUnsafe ("subgrid " + string item.nodeId)
                            try
                                parentGridColumns <-
                                    if hasColumnSubgrid item then
                                        Some { Owner = item.nodeId; Tracks = columnWidths; First = col; Span = cols; Gutter = colGap }
                                    else None
                                parentGridRows <- rows |> Option.map (fun tracks ->
                                    { Owner = item.nodeId; Tracks = tracks; First = row; Span = rowCount; Gutter = rowGap })
                                let relaid, writes = relayout None width ValueNone cache
                                cache <- writes
                                relaid
                            finally
                                parentGridColumns <- prevCols
                                parentGridRows <- prevRows
                    for idx in 0 .. childList.Count - 1 do
                        let item = childList.[idx]
                        if hasColumnSubgrid item then
                            let col, span, _, _ = gridPositions.[idx]
                            childList.[idx] <- relayoutSubgrid idx item (gridTrackSpan colOffsets colGap col span) None

                    let verticalTrackEdges = inset.Top + inset.Bottom
                    let gridContentHeight h =
                        if style.BoxModel.BoxSizing = BorderBox then max 0.0 (h - verticalTrackEdges)
                        else h
                    let definiteRowHeight = style.Height |> Option.map gridContentHeight
                    let rec hasIntrinsicRowMinimum = function
                        // With an indefinite block size, a flexible or intrinsic
                        // maximum needs the content height even above a zero base.
                        | Style.GridMinMax (_, (Style.GridFr _ | Style.GridAuto | Style.GridMaxContent | Style.GridMinContent))
                            when definiteRowHeight.IsNone -> true
                        | Style.GridMinMax (minTrack, _) -> hasIntrinsicRowMinimum minTrack
                        | Style.GridPx _ -> false
                        | Style.GridPercent _ -> definiteRowHeight.IsNone
                        | _ -> true
                    let rec rowMinimum = function
                        | Style.GridMinMax (minTrack, _) -> rowMinimum minTrack
                        | Style.GridPx px -> px
                        | Style.GridPercent pct -> (Option.defaultValue 0.0 definiteRowHeight) * pct / 100.0
                        | _ -> 0.0
                    let rowHeights =
                        if useSubgridRows then subgridTracks parentGridRows.Value rowGap
                        else Array.map rowMinimum rowTracks

                    let positionedItems = ResizeArray<MLayoutBox>()
                    let gridJustify = style.JustifyItems |> Option.defaultValue AlignStretch
                    let relativeGridOffset (item: MLayoutBox) start finish basis leading trailing =
                        if item.style.Position <> Relative then 0.0
                        else
                            match absoluteLength item start basis leading with
                            | Some offset -> offset
                            | None -> -(absoluteLength item finish basis trailing |> Option.defaultValue 0.0)
                    for idx in 0 .. childList.Count - 1 do
                        let childBox = childList.[idx]
                        let colIdx, colSpan, rowIdx, rowSpan = gridPositions.[idx]
                        let xPos = inset.Left + colOffsets.[colIdx] + colGap * float colIdx
                        let spanWidth = gridTrackSpan colOffsets colGap colIdx colSpan

                        // Stretch only the automatic inline size. Percentages and calculations
                        // resolve against the grid area, and fit-content can depend on its width.
                        let itemJustify = childBox.style.JustifySelf |> Option.defaultValue gridJustify
                        let relativeWidth =
                            match Map.tryFind "width" childBox.computed with
                            | Some (Length (_, "%") | Calc _) -> true
                            | _ -> false
                        let itemStyle = childBox.style
                        let autoWidth = itemStyle.Width.IsNone && itemStyle.WidthKeyword.IsNone && not relativeWidth
                        // Auto margins take the free space before alignment (CSS Grid §11.2): an
                        // item with one does not stretch, and its margins place it.
                        let autoMarginLeft = itemStyle.BoxModel.MarginLeftAuto
                        let autoMarginRight = itemStyle.BoxModel.MarginRightAuto
                        let stretch = itemJustify = AlignStretch && autoWidth && not (autoMarginLeft || autoMarginRight)
                        let fit =
                            itemStyle.WidthKeyword = Some Style.FitContent
                            || (autoWidth && not stretch && childBox.tag <> "text" && not (isReplacedTag childBox.tag))
                        // The initial pass already measured max-content when its width was
                        // indefinite. An indefinite grid area needs no constrained pass either.
                        let measuredIntrinsic = childAvailWidth >= 50000.0
                        let resolveFit = fit && (not measuredIntrinsic || spanWidth < 50000.0)
                        let childBox =
                            if (resolveFit || ((relativeWidth || stretch) && abs (spanWidth - childAvailWidth) > 0.01))
                               && not (hasColumnSubgrid childBox) then
                                let layoutItem (selectors: LayoutSelectors option) itemCanonical itemBidi itemCtx itemParent itemSheet (at: LayoutChildAtSize) =
                                    let relaid, writes =
                                        if resolveFit then
                                            let measured =
                                                if measuredIntrinsic then childBox
                                                else
                                                    let box, _ =
                                                        measureFlexChild selectors itemCanonical itemBidi itemCtx itemParent itemSheet childBox.nodeId None false false (fun _ -> true) at cache
                                                    box
                                            let m = measured.style.BoxModel.Margin
                                            let room = max 0.0 (spanWidth - m.Left - m.Right)
                                            let target =
                                                if measured.width <= room then measured.width
                                                else max room (min measured.width (minContentInlineSize selectors itemCtx measured))
                                            if target = childBox.width && spanWidth = childAvailWidth then childBox, cache
                                            else at (Some spanWidth) target ValueNone cache
                                        else at None spanWidth ValueNone cache
                                    cache <- writes
                                    relaid
                                match relayoutChildAt.TryGetValue childBox.nodeId with
                                | true, direct -> layoutItem stats.selectors canonicalChild childBidiOverrideContext childCtx computedMap stylesheet direct
                                | _ ->
                                    // Contents wrappers supply their own cascade context.
                                    match Map.tryFind childBox.nodeId contentsChildRelayout with
                                    | Some entry -> layoutItem stats.selectors entry.Canonical entry.Bidi entry.Context entry.Parent entry.Sheet (entry.Relayout stats styleCache)
                                    | None -> childBox
                            else childBox
                        let margin = childBox.style.BoxModel.Margin
                        let availableBorderWidth = max 0.0 (spanWidth - margin.Left - margin.Right)
                        let childBox =
                            match childBox.textPaint with
                            | MeasuredText _ ->
                                let targetWidth = if stretch then availableBorderWidth else min childBox.width availableBorderWidth
                                withTextWidth childBox targetWidth
                            | _ -> childBox

                        // Update row height based on content (skip for subgrid rows — inherited). An item
                        // that spans rows is sized against all of them after the loop.
                        // A grid item's margins are part of what its row holds (they do not collapse
                        // with the grid): MDN's body section starts with an h2 whose top margin
                        // collapses through the item, and the article lost the space above that heading.
                        if not useSubgridRows && rowSpan <= 1 && hasIntrinsicRowMinimum rowTracks.[rowIdx] then
                            let m = childBox.style.BoxModel.Margin
                            rowHeights.[rowIdx] <- max rowHeights.[rowIdx] (childBox.height + m.Top + m.Bottom)

                        let itemWidth =
                            if stretch then
                                let bm = childBox.style.BoxModel
                                let edges =
                                    if bm.BoxSizing = ContentBox then
                                        bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width
                                    else 0.0
                                let lower = bm.MinWidth |> Option.map (fun w -> w + edges) |> Option.defaultValue edges
                                let upper = bm.MaxWidth |> Option.map (fun w -> w + edges) |> Option.defaultValue Double.MaxValue
                                max lower (min upper availableBorderWidth)
                            elif autoWidth && not fit then min childBox.width availableBorderWidth
                            else childBox.width
                        let xOffset =
                            if autoMarginLeft && autoMarginRight then max 0.0 ((availableBorderWidth - itemWidth) / 2.0)
                            elif autoMarginLeft then max 0.0 (availableBorderWidth - itemWidth)
                            elif autoMarginRight then 0.0
                            else
                            match itemJustify with
                            | AlignCenter -> max 0.0 ((availableBorderWidth - itemWidth) / 2.0)
                            | AlignFlexEnd -> max 0.0 (availableBorderWidth - itemWidth)
                            | _ -> 0.0
                        let relX = relativeGridOffset childBox "left" "right" spanWidth childBox.style.Left childBox.style.Right
                        positionedItems.Add({ childBox with x = xPos + margin.Left + xOffset + relX; width = itemWidth })

                    // CSS Grid §11.5 steps 3 & 4: size row-spanning items in ascending span order,
                    // first for non-flex spans, then for flex-crossing spans (keeping auto 1fr in 1fr
                    // while splitting symmetric 1fr 1fr / auto auto deficits evenly).
                    if not useSubgridRows then
                        let isFlexRowTrack = function
                            | Style.GridFr _ -> true
                            | Style.GridMinMax (_, Style.GridFr _) -> true
                            | _ -> false
                        let spanningItems =
                            positionedItems
                            |> Seq.indexed
                            |> Seq.choose (fun (idx, item) ->
                                let (_, _, first, rowSpan) = gridPositions.[idx]
                                if rowSpan > 1 then Some (item, first, rowSpan) else None)
                            |> Seq.sortBy (fun (_, _, rowSpan) -> rowSpan)
                            |> Seq.toArray
                        let distributeSpanPass wantFlex =
                            for (item, first, rowSpan) in spanningItems do
                                let last = min (rowTracks.Length - 1) (first + rowSpan - 1)
                                if last >= first then
                                    let mutable crossesFlex = false
                                    let mutable spanned = rowGap * float (last - first)
                                    for r in first .. last do
                                        if isFlexRowTrack rowTracks.[r] then crossesFlex <- true
                                        spanned <- spanned + rowHeights.[r]
                                    if crossesFlex = wantFlex then
                                        let m = item.style.BoxModel.Margin
                                        let outer = item.height + m.Top + m.Bottom
                                        let deficit = outer - spanned
                                        if deficit > 0.0 then
                                            if not wantFlex then
                                                let mutable growCount = 0
                                                for r in first .. last do
                                                    if hasIntrinsicRowMinimum rowTracks.[r] then growCount <- growCount + 1
                                                if growCount > 0 then
                                                    let share = deficit / float growCount
                                                    for r in first .. last do
                                                        if hasIntrinsicRowMinimum rowTracks.[r] then
                                                            rowHeights.[r] <- rowHeights.[r] + share
                                            else
                                                let mutable targetCount = 0
                                                for r in first .. last do
                                                    if hasIntrinsicRowMinimum rowTracks.[r] && isFlexRowTrack rowTracks.[r] then
                                                        targetCount <- targetCount + 1
                                                if targetCount > 0 then
                                                    let share = deficit / float targetCount
                                                    for r in first .. last do
                                                        if hasIntrinsicRowMinimum rowTracks.[r] && isFlexRowTrack rowTracks.[r] then
                                                            rowHeights.[r] <- rowHeights.[r] + share
                                                else
                                                    let mutable fallbackCount = 0
                                                    for r in first .. last do
                                                        if hasIntrinsicRowMinimum rowTracks.[r] then
                                                            fallbackCount <- fallbackCount + 1
                                                    if fallbackCount > 0 then
                                                        let share = deficit / float fallbackCount
                                                        for r in first .. last do
                                                            if hasIntrinsicRowMinimum rowTracks.[r] then
                                                                rowHeights.[r] <- rowHeights.[r] + share
                        distributeSpanPass false
                        distributeSpanPass true

                    if not useSubgridRows then
                        let gaps = rowGap * float (max 0 (rowHeights.Length - 1))
                        let targetContentH =
                            match definiteRowHeight, style.AspectRatio with
                            | Some height, _ -> height
                            | None, Some (rw, rh) when rw > 0.0 ->
                                (colOffsets.[columnWidths.Length] + colGapsTotal) * rh / rw
                            | _ -> 0.0
                        let minH = style.BoxModel.MinHeight |> Option.map gridContentHeight |> Option.defaultValue 0.0
                        let space = max targetContentH minH - gaps
                        let fixedRowLimit = function
                            | Style.GridMinMax (_, Style.GridPx _) -> true
                            | Style.GridMinMax (_, Style.GridPercent _) -> definiteRowHeight.IsSome
                            | _ -> false
                        if Array.exists fixedRowLimit rowTracks then
                            let rowLimit i track =
                                match track with
                                | Style.GridMinMax (_, upper) when fixedRowLimit track -> max rowHeights.[i] (rowMinimum upper)
                                | _ -> rowHeights.[i]
                            if definiteRowHeight.IsNone && targetContentH = 0.0 then
                                // With indefinite space, maximize up to the fixed limits.
                                for i in 0 .. rowTracks.Length - 1 do
                                    rowHeights.[i] <- rowLimit i rowTracks.[i]
                            else
                                let free = space - Array.sum rowHeights
                                if free > 0.01 then growGridTracks rowHeights (Array.mapi rowLimit rowTracks) free
                        if space > 0.0 then
                            distributeGridFr rowTracks rowHeights space
                            if (style.AlignContent |> Option.defaultValue AlignContentStretch) = AlignContentStretch then
                                let extra = space - Array.sum rowHeights
                                if extra > 0.0 then
                                    // Only tracks with an auto maximum stretch. Fixed
                                    // tracks keep their dimensions even with unused space.
                                    let mutable count = 0
                                    for track in rowTracks do
                                        if autoMaximum track then count <- count + 1
                                    if count > 0 then
                                        let share = extra / float count
                                        for i in 0 .. rowTracks.Length - 1 do
                                            if autoMaximum rowTracks.[i] then rowHeights.[i] <- rowHeights.[i] + share

                    let rowOffsets = gridTrackOffsets rowHeights
                    let finalItems = ResizeArray<MLayoutBox>()
                    let gridAlign = style.AlignItems |> Option.defaultValue AlignStretch
                    for (idx, item) in positionedItems |> Seq.indexed do
                        let (colIdx, colSpan, rowIdx, rowSpan) = gridPositions.[idx]
                        let item =
                            if item.style.SubgridRows && (item.style.Display = Grid || item.style.Display = InlineGrid) then
                                let relaid = relayoutSubgrid idx item item.width (Some rowHeights)
                                { relaid with x = item.x }
                            else item
                        let yPos = inset.Top + rowOffsets.[rowIdx] + rowGap * float rowIdx
                        let cellHeight = gridTrackSpan rowOffsets rowGap rowIdx rowSpan
                        let relY = relativeGridOffset item "top" "bottom" cellHeight item.style.Top item.style.Bottom
                        let verticalOffset =
                            match childList.[idx].style.VerticalAlign with
                            | Some va when va = Style.VerticalAlign.Middle -> (cellHeight - item.height) / 2.0
                            | Some va when va = Style.VerticalAlign.Bottom -> cellHeight - item.height
                            | _ -> 0.0  // Top or Baseline defaults to top

                        // align-items / align-self on the block (row) axis. Default is
                        // stretch (fill the row height). For start/center/end, the item
                        // keeps its own height (e.g. an aspect-ratio thumbnail stays 4:3
                        // instead of being stretched to a tall content row) and is aligned
                        // within the cell.
                        let itemAlign = childList.[idx].style.AlignSelf |> Option.defaultValue gridAlign
                        // The item's margin box sits in the cell.
                        let m = item.style.BoxModel.Margin
                        match itemAlign with
                        | AlignStretch when item.style.Height.IsNone && item.style.HeightKeyword.IsNone ->
                            let height = cellHeight - m.Top - m.Bottom
                            let resized =
                                if hasColumnSubgrid item || item.style.SubgridRows then { item with height = height }
                                else relayoutItemAtHeight item (Some (gridTrackSpan colOffsets colGap colIdx colSpan)) height
                            finalItems.Add({ resized with x = item.x; y = yPos + m.Top + verticalOffset + relY })
                        | _ ->
                            let outerHeight = item.height + m.Top + m.Bottom
                            let alignOff =
                                match itemAlign with
                                | AlignFlexEnd -> max 0.0 (cellHeight - outerHeight)
                                | AlignCenter -> max 0.0 ((cellHeight - outerHeight) / 2.0)
                                | _ -> 0.0  // start / baseline: top of the cell
                            finalItems.Add({ item with y = yPos + m.Top + alignOff + relY })

                    // Re-attach out-of-flow children preserving DOM order relative to grid items.
                    let finalOrderedItems =
                        if outOfFlow.IsEmpty then finalItems |> List.ofSeq
                        else
                            let tagged = ResizeArray<int * MLayoutBox>(finalItems.Count + outOfFlow.Length)
                            for i = 0 to finalItems.Count - 1 do
                                let item = finalItems.[i]
                                let di = if i < childDomIndices.Count then childDomIndices.[i] else i
                                let ord = max -1000 (min 1000 (item.style.Order |> Option.defaultValue 0))
                                tagged.Add((ord * 1_000_000 + di, item))
                            for (di, child) in List.rev outOfFlow do
                                tagged.Add((di, { child with x = inset.Left; y = inset.Top }))
                            tagged |> List.ofSeq |> List.sortBy fst |> List.map snd

                    let totalWidth = colOffsets.[columnWidths.Length] + colGapsTotal + inset.Left + inset.Right
                    let totalHeight = rowOffsets.[rowHeights.Length] + rowGap * float (max 0 (rowHeights.Length - 1)) + inset.Top + inset.Bottom

                    (totalWidth, totalHeight, finalOrderedItems)

                | Table | InlineTable ->
                    // CSS Table layout with colspan and rowspan support
                    let childList = allChildBoxes
                    // CSS 2.1 §17.6.1: initial value of border-spacing is 0.
                    let borderSpacingH =
                        match style.BorderSpacing with
                        | Some bs -> bs.Horizontal
                        | None -> 0.0
                    let borderSpacingV =
                        match style.BorderSpacing with
                        | Some bs -> bs.Vertical
                        | None -> 0.0
                    let borderCollapse = style.BorderCollapse |> Option.defaultValue Separate
                    let tableLayout = style.TableLayout |> Option.defaultValue TableAuto
                    let borderSpacing = if borderCollapse = Collapse then 0.0 else borderSpacingH
                    let borderSpacingVert = if borderCollapse = Collapse then 0.0 else borderSpacingV

                    let isTableRow (box: MLayoutBox) =
                        box.style.Display = TableRow
                    let isTableCell (box: MLayoutBox) =
                        box.style.Display = TableCell
                    let isTableRowGroup (box: MLayoutBox) =
                        box.style.Display = TableRowGroup
                    let isTableColumn (box: MLayoutBox) =
                        box.style.Display = TableColumn
                    let isTableColumnGroup (box: MLayoutBox) =
                        box.style.Display = TableColumnGroup
                    // Build grid structure from rows
                    // Flatten through <thead>/<tbody>/<tfoot> row groups to find <tr> elements
                    // Keep row elements for height style access
                    // A row (or row group) with visibility:collapse is removed from the
                    // table: it occupies no height and its cells don't render (CSS 2.1 §17.5.5).
                    let isCollapsed (b: MLayoutBox) = b.style.Visibility = Some Browser.Style.VisibilityCollapse
                    let rowsWithElements =
                        let allRows = ResizeArray<MLayoutBox option * MLayoutBox list>()

                        let rec hasTableInternalRowContent (box: MLayoutBox) =
                            box.children
                            |> List.exists (fun child ->
                                isTableCell child
                                || isTableRow child
                                || isTableRowGroup child
                                || hasTableInternalRowContent child)

                        let canSynthesizeAnonymousTableWrapper (box: MLayoutBox) =
                            not (isCollapsed box)
                            && not (isHtmlTableSemanticTag box.tag)
                            && match box.style.Display with
                               | DisplayNone
                               | Flex
                               | InlineFlex
                               | Grid
                               | InlineGrid
                               | TableCell
                               | Table
                               | InlineTable
                               | TableRow
                               | TableRowGroup
                               | TableColumn
                               | TableColumnGroup
                               | TableCaption -> false
                               | _ -> hasTableInternalRowContent box

                        let rec collectRows (anonymousRowSource: MLayoutBox option) (children: MLayoutBox list) =
                            let directCells = ResizeArray<MLayoutBox>()
                            let flushDirectCells () =
                                if directCells.Count > 0 then
                                    let cells = directCells |> List.ofSeq
                                    let row =
                                        anonymousRowSource
                                        |> Option.map (fun source -> anonymousTableRowFromCells source cells)
                                    allRows.Add(row, cells)
                                    directCells.Clear()

                            for child in children do
                                if child.style.Display = DisplayNone || child.tag = "comment" || isWhitespaceOnly child then
                                    ()
                                elif isTableCell child then
                                    if not (isCollapsed child) then directCells.Add(child)
                                elif isTableRow child then
                                    flushDirectCells ()
                                    if not (isCollapsed child) then
                                        allRows.Add(Some child, tableRowCellsFromChildren child.children)
                                elif isTableRowGroup child then
                                    flushDirectCells ()
                                    if not (isCollapsed child) then
                                        collectRows (Some child) child.children
                                elif not (tableCaptionsFromChildOrWrapper child).IsEmpty then
                                    flushDirectCells ()
                                elif not (tableColumnsFromChildOrWrapper child).IsEmpty then
                                    flushDirectCells ()
                                elif canSynthesizeAnonymousTableWrapper child then
                                    match anonymousTableCellsFromCellOnlyWrapper child with
                                    | Some cells when not cells.IsEmpty ->
                                        for cell in cells do
                                            if not (isCollapsed cell) then directCells.Add(cell)
                                    | _ ->
                                        flushDirectCells ()
                                        collectRows (Some child) child.children
                                else
                                    match anonymousTableCellFromMisparentedChild child with
                                    | Some cell ->
                                        if not (isCollapsed cell) then directCells.Add(cell)
                                    | None -> flushDirectCells ()
                            flushDirectCells ()

                        collectRows None childList
                        if allRows.Count = 0 then
                            [(None, childList |> List.choose anonymousTableCellFromMisparentedChild)]
                        else
                            allRows |> List.ofSeq

                    let rows = rowsWithElements |> List.map snd
                    let numRows = rows.Length

                    // Helper to parse int attributes
                    let tryParseInt s = try Some (int s) with _ -> None
                    let getSpan attr (cell: MLayoutBox) =
                        cell.attrs |> Map.tryFind attr |> Option.bind tryParseInt |> Option.defaultValue 1 |> max 1
                    let specifiedWidthPercent (box: MLayoutBox) =
                        match box.computed |> Map.tryFind "width" with
                        | Some (Length (pct, "%")) -> Some pct
                        | Some (Keyword s) when s.Trim().EndsWith("%", StringComparison.Ordinal) ->
                            match Double.TryParse(s.Trim().TrimEnd('%')) with
                            | true, pct -> Some pct
                            | _ -> None
                        | _ -> None
                    let absoluteStyleWidth (box: MLayoutBox) =
                        match specifiedWidthPercent box with
                        | Some _ -> None
                        | None -> box.style.Width

                    // <col>/<colgroup> width hints (CSS Tables §4). A <col span=N> contributes
                    // a width hint for N columns; a <colgroup> uses its <col> children, or its
                    // own span when it has none. Empty when the table has no column elements, so
                    // tables without <col>/<colgroup> are completely unaffected.
                    let colWidthHints =
                        let hints = ResizeArray<float option * float option>()
                        let addCols span (box: MLayoutBox) =
                            let hint = (absoluteStyleWidth box, specifiedWidthPercent box)
                            for _ in 1 .. max 1 span do hints.Add(hint)
                        for child in childList do
                            for column in tableColumnsFromChildOrDescendantWrapper child do
                                if isTableColumn column then
                                    addCols (getSpan "span" column) column
                                elif isTableColumnGroup column then
                                    let cols = column.children |> List.filter isTableColumn
                                    if cols.IsEmpty then addCols (getSpan "span" column) column
                                    else for c in cols do addCols (getSpan "span" c) c
                        hints
                    let colWidthAt col = if col >= 0 && col < colWidthHints.Count then fst colWidthHints.[col] else None
                    let colWidthPercentAt col = if col >= 0 && col < colWidthHints.Count then snd colWidthHints.[col] else None

                    // Build cell grid with rowspan/colspan tracking
                    // occupancy.(row, col) = Some (originRow, originCol, cell) if occupied
                    let maxCols =
                        let mutable maxC = 0
                        let mutable occupied = Map.empty<int, int>  // col -> until row
                        for rowIdx in 0 .. numRows - 1 do
                            let row = rows.[rowIdx]
                            let mutable col = 0
                            for cell in row do
                                // Skip columns occupied by rowspan from above
                                while Map.tryFind col occupied |> Option.map (fun r -> r > rowIdx) |> Option.defaultValue false do
                                    col <- col + 1
                                let colspan = getSpan "colspan" cell
                                let rowspan = getSpan "rowspan" cell
                                // Mark columns as occupied for rowspan
                                for c in col .. col + colspan - 1 do
                                    if rowspan > 1 then
                                        occupied <- Map.add c (rowIdx + rowspan) occupied
                                col <- col + colspan
                            maxC <- max maxC col
                        maxC

                    let numCols = maxCols

                    // Build complete grid: (rowIdx, colIdx) -> (cell, colspan, rowspan, originRow, originCol)
                    // Using tuple: (Cell, Colspan, Rowspan, OriginRow, OriginCol)
                    let grid : (MLayoutBox * int * int * int * int) option [,] = Array2D.create numRows numCols None

                    // Fill grid
                    for rowIdx in 0 .. numRows - 1 do
                        let row = rows.[rowIdx]
                        let mutable col = 0
                        for cell in row do
                            // Skip occupied columns
                            while col < numCols && grid.[rowIdx, col].IsSome do
                                col <- col + 1
                            if col < numCols then
                                let colspan = getSpan "colspan" cell
                                let rowspan = getSpan "rowspan" cell
                                let info = (cell, colspan, rowspan, rowIdx, col)
                                // Mark all spanned cells
                                for r in rowIdx .. min (rowIdx + rowspan - 1) (numRows - 1) do
                                    for c in col .. min (col + colspan - 1) (numCols - 1) do
                                        grid.[r, c] <- Some info
                                col <- col + colspan

                    // Replaced elements (img, svg, input, etc.) have intrinsic sizes
                    // from HTML attributes even without CSS width — don't treat them
                    // as empty block wrappers that should return 0.
                    let isReplacedElement (tag: string) =
                        tag = "img" || tag = "svg" || tag = "input" || tag = "iframe"
                        || tag = "canvas" || tag = "video" || tag = "math"

                    // Compute intrinsic content width of a cell, looking through
                    // block-level wrappers that stretch to fill available width.
                    // Block elements without explicit width stretch to fill their
                    // container, so we recurse to find actual content width.
                    // Inline elements containing block children also get inflated.
                    let rec cellIntrinsicWidth (box: MLayoutBox) : float =
                        let isBlock =
                            match box.style.Display with
                            | Block | Flex | TableCell -> true
                            | _ -> false
                        match box.children with
                        | [] ->
                            // Text nodes and leaf elements with content: use actual width
                            // Empty block wrappers (div, center) without explicit width: 0
                            // Replaced elements always use their intrinsic width
                            if isBlock && box.style.Width.IsNone && box.text.IsNone && not (isReplacedElement box.tag) then 0.0
                            else box.width
                        | children ->
                            let definiteNonCellW =
                                if box.style.Display <> TableCell && box.style.Display <> Inline then
                                    match absoluteStyleWidth box with
                                    | Some w ->
                                        let bm = box.style.BoxModel
                                        match bm.BoxSizing with
                                        | BoxModel.BorderBox -> Some w
                                        | BoxModel.ContentBox -> Some (w + bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width)
                                    | None -> None
                                else None
                            match definiteNonCellW with
                            | Some w -> w
                            | None ->
                            let pad = box.style.BoxModel.Padding
                            let childMax =
                                children
                                |> List.map cellIntrinsicWidth
                                |> List.fold max 0.0
                            if isBlock then
                                childMax + pad.Left + pad.Right
                            else
                                // For inline elements, use the smaller of own width
                                // and computed children width (own width may be inflated
                                // by block children stretching inside inline context)
                                min box.width (childMax + pad.Left + pad.Right)

                    // Min-content width: narrowest a column can be (widest word)
                    let rec cellMinContentWidth (box: MLayoutBox) : float =
                        let isBlock =
                            match box.style.Display with
                            | Block | Flex | TableCell -> true
                            | _ -> false
                        match box.children with
                        | [] ->
                            match box.text with
                            | Some t ->
                                let words = t.Split([|' '; '\t'|], System.StringSplitOptions.RemoveEmptyEntries)
                                if words.Length = 0 then 0.0
                                else words |> Array.map (fun w -> fst (measureText box.style w 999999.0)) |> Array.max
                            | None ->
                                if (specifiedWidthPercent box).IsSome then
                                    let bm = box.style.BoxModel
                                    let minW = bm.MinWidth |> Option.defaultValue 0.0
                                    match bm.BoxSizing with
                                    | BoxModel.BorderBox -> minW
                                    | BoxModel.ContentBox -> minW + bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width
                                elif isBlock && box.style.Width.IsNone && not (isReplacedElement box.tag) then 0.0
                                else box.width
                        | children ->
                            let definiteNonCellW =
                                if box.style.Display <> TableCell && box.style.Display <> Inline then
                                    match absoluteStyleWidth box with
                                    | Some w ->
                                        let bm = box.style.BoxModel
                                        match bm.BoxSizing with
                                        | BoxModel.BorderBox -> Some w
                                        | BoxModel.ContentBox -> Some (w + bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width)
                                    | None -> None
                                else None
                            match definiteNonCellW with
                            | Some w -> w
                            | None ->
                            let pad = box.style.BoxModel.Padding
                            let childMax =
                                children
                                |> List.map (fun c ->
                                    if c.style.Position = Absolute || c.style.Position = Fixed then 0.0
                                    elif isInlineLevel c then cellMinContentWidth c
                                    else cellMinContentWidth c + c.style.BoxModel.Margin.Left + c.style.BoxModel.Margin.Right)
                                |> List.fold max 0.0
                            let ownW =
                                match absoluteStyleWidth box with
                                | Some w ->
                                    let bm = box.style.BoxModel
                                    match bm.BoxSizing with
                                    | BoxModel.BorderBox -> w
                                    | BoxModel.ContentBox -> w + bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width
                                | None -> 0.0
                            let minContent = childMax + pad.Left + pad.Right
                            if box.style.Display <> TableCell && box.style.Display <> Inline
                               && (box.style.OverflowX = Some Style.Hidden || box.style.OverflowX = Some Style.Clip)
                               && (absoluteStyleWidth box).IsSome then
                                ownW
                            elif isBlock then max minContent ownW
                            else min box.width (max minContent ownW)

                    let isCollapsedSpace (box: MLayoutBox) =
                        box.tag = "text" && box.width = 0.0
                        && (box.text |> Option.exists (fun t -> t.Length > 0 && t.Trim().Length = 0))

                    // Max-content width: widest a column wants (no wrapping)
                    let rec cellMaxContentWidth (box: MLayoutBox) : float =
                        let isBlock =
                            match box.style.Display with
                            | Block | Flex | TableCell -> true
                            | _ -> false
                        match box.children with
                        | [] ->
                            if isBlock && box.style.Width.IsNone && box.text.IsNone && not (isReplacedElement box.tag) then 0.0
                            else box.width
                        | children ->
                            let definiteNonCellW =
                                if box.style.Display <> TableCell && box.style.Display <> Inline then
                                    match absoluteStyleWidth box with
                                    | Some w ->
                                        let bm = box.style.BoxModel
                                        match bm.BoxSizing with
                                        | BoxModel.BorderBox -> Some w
                                        | BoxModel.ContentBox -> Some (w + bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width)
                                    | None -> None
                                else None
                            match definiteNonCellW with
                            | Some w -> w
                            | None ->
                            let pad = box.style.BoxModel.Padding
                            if isBlock then
                                if hasOnlyInlineChildren children && not children.IsEmpty then
                                    // Inline children: max-content is sum (all on one line)
                                    let childSum = cellInlineMaxContent true children
                                    childSum + pad.Left + pad.Right
                                else
                                    // Mixed block + inline children: mirror relayoutMixedChildren
                                    // by summing each contiguous inline run and folding max across
                                    // runs and in-flow block/float children (+ horizontal margins).
                                    let mutable childMax = 0.0
                                    let inlineRun = ResizeArray<MLayoutBox>()
                                    let flushInline () =
                                        if inlineRun |> Seq.exists (fun c -> not (isWhitespaceOnly c)) then
                                            childMax <- max childMax (cellInlineMaxContent true (List.ofSeq inlineRun))
                                        inlineRun.Clear()
                                    for c in children do
                                        if isWhitespaceOnly c then
                                            if inlineRun.Count > 0 then inlineRun.Add(c)
                                        elif c.style.Position = Absolute || c.style.Position = Fixed then
                                            flushInline ()
                                        elif isInlineLevel c && c.style.Float = FloatNone then
                                            inlineRun.Add(c)
                                        else
                                            flushInline ()
                                            childMax <- max childMax (cellMaxContentWidth c + c.style.BoxModel.Margin.Left + c.style.BoxModel.Margin.Right)
                                    flushInline ()
                                    childMax + pad.Left + pad.Right
                            else
                                let childSum = cellInlineMaxContent false children
                                childSum + pad.Left + pad.Right

                    and cellInlineMaxContent (lineEnds: bool) (children: MLayoutBox list) : float =
                        TextLayout.inlineMaxContentWidth lineEnds
                            isCollapsedSpace (fun box -> inlineSpaceAdvance box.style) leadingTextSpace cellMaxContentWidth children

                    // A text box that starts with a collapsible space: the space is drawn before it
                    // (the line breaker's LeadingSpace), not inside its width.
                    and leadingTextSpace (box: MLayoutBox) : float =
                        match box.tag, box.text with
                        | "text", Some t when box.width > 0.0 && t.Length > 0 && isCollapsibleSpace t.[0] ->
                            let whiteSpace = box.style.WhiteSpace |> Option.defaultValue ""
                            if whiteSpace = "" || whiteSpace = "normal" || whiteSpace = "nowrap" then inlineSpaceAdvance box.style else 0.0
                        | _ -> 0.0

                    // Re-layout cell content for a new cell width.
                    // Cells are initially laid out with the table's full available width.
                    // After column widths are determined, we re-layout cell content
                    // to fit the actual column width (text alignment, wrapping, etc.)
                    let relayoutCellContent (cell: MLayoutBox) (newWidth: float) : MLayoutBox =
                        // columnWidths may represent content widths (from cell.style.Width) or
                        // box widths (from cellIntrinsicWidth). Skip relayout if the new width
                        // matches either the old box width or old content width, since re-running
                        // layout at the same content width would destroy anonymous block box positioning.
                        let cellPadW = cell.style.BoxModel.Padding.Left + cell.style.BoxModel.Padding.Right
                        let oldContentW = cell.width - cellPadW
                        let sameWidth = abs (cell.width - newWidth) < 0.5 || abs (oldContentW - newWidth) < 0.5
                        // The first layout aligned inline content against the table's whole
                        // available width, so a cell aligned off the start is stale at any width.
                        let startAligned =
                            parseTextAlignDir cell.style.TextAlign (cell.style.Direction = Some "rtl") = TextLayout.Left
                        if sameWidth && (startAligned || not (hasOnlyInlineChildren cell.children)) then
                            { cell with width = newWidth }
                        else
                        let newWidth = if sameWidth then cell.width else newWidth
                        let cellPad = cell.style.BoxModel.Padding
                        let contentWidth = newWidth - cellPad.Left - cellPad.Right
                        if cell.children.IsEmpty then
                            // Empty cells can still have an explicit CSS height and paint a
                            // background/border. Relayout should only update the resolved column
                            // width, not collapse the already-computed cell height to padding.
                            { cell with width = newWidth; height = max cell.height (cell.style.Height |> Option.defaultValue 0.0) }
                        elif hasOnlyInlineChildren cell.children then
                            // Re-run inline formatting context with correct width
                            let flatChildren = flattenInlineContent cell.children
                            let textAlign = parseTextAlignDir cell.style.TextAlign (cell.style.Direction = Some "rtl")
                            let textAlignLast = TextLayout.parseTextAlignLastDir cell.style.TextAlignLast (cell.style.Direction = Some "rtl")
                            let (_, ch, newChildren) = layoutInlineFormattingContextWithLast flatChildren contentWidth cellPad textAlign textAlignLast
                            { cell with width = newWidth; children = newChildren; height = ch }
                        else
                            // Check for mixed float + inline content (e.g. <img align="left"> + text)
                            let floatChildren = cell.children |> List.filter (fun c -> c.style.Float <> FloatNone)
                            let nonFloatChildren = cell.children |> List.filter (fun c -> c.style.Float = FloatNone)
                            let significantNonFloat = nonFloatChildren |> List.filter (fun c -> not (isWhitespaceOnly c))
                            let hasInlineContent = significantNonFloat |> List.forall isInlineLevel && not significantNonFloat.IsEmpty
                            if hasInlineContent && not floatChildren.IsEmpty then
                                // Float + inline: position floats and wrap text around them
                                let textAlign = parseTextAlignDir cell.style.TextAlign (cell.style.Direction = Some "rtl")
                                let textAlignLast = TextLayout.parseTextAlignLastDir cell.style.TextAlignLast (cell.style.Direction = Some "rtl")
                                let floatExclusions = ResizeArray<FloatExclusion>()
                                let positionedItems = ResizeArray<MLayoutBox>()
                                let mutable floatY = cellPad.Top
                                for fc in floatChildren do
                                    let fx =
                                        match fc.style.Float with
                                        | FloatRight -> contentWidth - fc.width + cellPad.Left
                                        | _ -> cellPad.Left
                                    let positioned = { fc with x = fx; y = floatY }
                                    positionedItems.Add(positioned)
                                    floatExclusions.Add({
                                        Side = if fc.style.Float = FloatRight then FloatRight else FloatLeft
                                        Top = floatY; Bottom = floatY + fc.height
                                        Width = fc.width
                                    })
                                let flatChildren = flattenInlineContent nonFloatChildren
                                let (_, ch, inlineItems) =
                                    layoutInlineFormattingContextWithFloatsAndLast flatChildren contentWidth cellPad textAlign textAlignLast (floatExclusions |> List.ofSeq)
                                positionedItems.AddRange(inlineItems |> List.map (fun item -> item))
                                let maxH = max ch (floatChildren |> List.map (fun f -> f.height + cellPad.Top) |> List.fold max 0.0)
                                { cell with width = newWidth; children = positionedItems |> List.ofSeq; height = maxH + cellPad.Bottom }
                            else
                                // Block children: adjust positions, widths, and re-layout content
                                let rec relayoutMixedChildren
                                    (parentStyle: Style.Style)
                                    (isCellRoot: bool)
                                    (children: MLayoutBox list)
                                    (availW: float)
                                    (inset: BoxModel.Sides<float>)
                                    : MLayoutBox list * float =
                                    let textAlign = parseTextAlignDir parentStyle.TextAlign (parentStyle.Direction = Some "rtl")
                                    let textAlignLast = TextLayout.parseTextAlignLastDir parentStyle.TextAlignLast (parentStyle.Direction = Some "rtl")
                                    let parentCollapsesTop =
                                        not isCellRoot && canCollapseTopMargin parentStyle.BoxModel.Padding parentStyle.BoxModel.Border parentStyle
                                    let parentCollapsesBottom =
                                        not isCellRoot && canCollapseBottomMargin parentStyle.BoxModel.Padding parentStyle.BoxModel.Border parentStyle
                                    let positioned = ResizeArray<MLayoutBox>()
                                    let inlineRun = ResizeArray<MLayoutBox>()
                                    let mutable y = inset.Top
                                    let mutable isFirstFlow = true
                                    let mutable prevMarginBottom = 0.0
                                    let flushInlineRun () =
                                        if inlineRun |> Seq.exists (fun c -> not (isWhitespaceOnly c)) then
                                            if not isFirstFlow then
                                                y <- y + prevMarginBottom
                                            let flatRun = flattenInlineContent (inlineRun |> List.ofSeq)
                                            let inlinePad = { BoxModel.Sides.Top = 0.0; Bottom = 0.0; Left = inset.Left; Right = inset.Right }
                                            let (_, rh, items) = layoutInlineFormattingContextWithLast flatRun availW inlinePad textAlign textAlignLast
                                            for item in items do
                                                positioned.Add({ item with y = item.y + y })
                                            y <- y + rh
                                            isFirstFlow <- false
                                            prevMarginBottom <- 0.0
                                        inlineRun.Clear()
                                    for child in children do
                                        if isWhitespaceOnly child then
                                            if inlineRun.Count > 0 then inlineRun.Add(child)
                                        elif child.style.Position = Absolute || child.style.Position = Fixed then
                                            flushInlineRun ()
                                            positioned.Add(child)
                                        elif isInlineLevel child && child.style.Float = FloatNone then
                                            inlineRun.Add(child)
                                        else
                                            flushInlineRun ()
                                            let chMargin = child.style.BoxModel.Margin
                                            let childW =
                                                match child.style.Display with
                                                | Block when child.style.Width.IsNone -> max 0.0 (availW - chMargin.Left - chMargin.Right)
                                                | Table | InlineTable when child.style.Width.IsNone -> min child.width availW
                                                | _ -> child.width
                                            let relaid = relayoutBlock child childW
                                            let gap =
                                                if isFirstFlow && parentCollapsesTop then 0.0
                                                elif isFirstFlow then chMargin.Top
                                                else collapseMargins prevMarginBottom chMargin.Top
                                            y <- y + gap
                                            positioned.Add({ relaid with x = inset.Left + chMargin.Left; y = y })
                                            y <- y + relaid.height
                                            prevMarginBottom <- chMargin.Bottom
                                            isFirstFlow <- false
                                    flushInlineRun ()
                                    let contentEnd = if parentCollapsesBottom then y else y + prevMarginBottom
                                    (positioned |> List.ofSeq, contentEnd + inset.Bottom)
                                and relayoutBlock (block: MLayoutBox) (newW: float) : MLayoutBox =
                                    if abs (block.width - newW) < 0.5 then { block with width = newW }
                                    else
                                    let pad = block.style.BoxModel.Padding
                                    let cw = max 0.0 (newW - pad.Left - pad.Right)
                                    if hasOnlyInlineChildren block.children && not block.children.IsEmpty then
                                        let flatChildren = flattenInlineContent block.children
                                        let textAlign = parseTextAlignDir block.style.TextAlign (block.style.Direction = Some "rtl")
                                        let textAlignLast = TextLayout.parseTextAlignLastDir block.style.TextAlignLast (block.style.Direction = Some "rtl")
                                        let (_, ch, newCh) = layoutInlineFormattingContextWithLast flatChildren cw pad textAlign textAlignLast
                                        { block with width = newW; children = newCh; height = ch }
                                    else
                                        let (newCh, newH) = relayoutMixedChildren block.style false block.children cw pad
                                        { block with width = newW; children = newCh; height = newH }
                                let (newChildren, newHeight) = relayoutMixedChildren cell.style true cell.children contentWidth cellPad
                                { cell with width = newWidth; children = newChildren; height = newHeight }

                    let cellMinCssWidth (cell: MLayoutBox) : float =
                        match cell.style.BoxModel.MinWidth with
                        | Some mw ->
                            let bm = cell.style.BoxModel
                            match bm.BoxSizing with
                            | BoxModel.BorderBox -> mw
                            | BoxModel.ContentBox -> mw + bm.Padding.Left + bm.Padding.Right + bm.Border.Left.Width + bm.Border.Right.Width
                        | None -> 0.0

                    let cellRequiredWidth measureContent (cell: MLayoutBox) : float =
                        let baseW =
                            match absoluteStyleWidth cell with
                            | Some cssW -> max cssW (measureContent cell)
                            | None -> measureContent cell
                        max baseW (cellMinCssWidth cell)

                    // Calculate column widths
                    let columnWidths =
                        if numCols = 0 then [||]
                        else
                            match tableLayout with
                            | TableFixed ->
                                Array.init numCols (fun col ->
                                    // Find cell at this column in first row (that starts here).
                                    // A <col> width is a fallback when the cell sets none.
                                    match grid.[0, col] with
                                    | Some (cell, _, _, originRow, originCol) when originRow = 0 && originCol = col ->
                                        absoluteStyleWidth cell |> Option.orElse (colWidthAt col) |> Option.defaultValue (childAvailWidth / float numCols)
                                    | _ -> colWidthAt col |> Option.defaultValue (childAvailWidth / float numCols))
                            | TableAuto ->
                                let widths =
                                    Array.init numCols (fun col ->
                                        let mutable maxW = 0.0
                                        for rowIdx in 0 .. numRows - 1 do
                                            match grid.[rowIdx, col] with
                                            | Some (cell, 1, _, _, originCol) when originCol = col ->
                                                // Per CSS Tables: width/min-width on a cell is a minimum — column
                                                // must expand if content is wider
                                                maxW <- max maxW (cellRequiredWidth cellMaxContentWidth cell)
                                            | _ -> ()
                                        // A <col> width is an additional preferred/minimum width hint.
                                        match colWidthAt col with Some cw -> max maxW cw | None -> maxW)
                                // CSS Tables: a colspan>1 cell whose width exceeds the sum of its
                                // spanned columns (plus the spacing between them) widens those
                                // columns so the spanning content fits, distributing the excess
                                // equally. No-op when the table has no spanning cells.
                                for rowIdx in 0 .. numRows - 1 do
                                    for col in 0 .. numCols - 1 do
                                        match grid.[rowIdx, col] with
                                        | Some (cell, colspan, _, originRow, originCol)
                                                when colspan > 1 && originRow = rowIdx && originCol = col ->
                                            let endCol = min (col + colspan) numCols
                                            let required = cellRequiredWidth cellMaxContentWidth cell
                                            let spacingInside = borderSpacing * float (max 0 (endCol - col - 1))
                                            let mutable curSum = spacingInside
                                            for c in col .. endCol - 1 do curSum <- curSum + widths.[c]
                                            if required > curSum && endCol > col then
                                                let per = (required - curSum) / float (endCol - col)
                                                for c in col .. endCol - 1 do widths.[c] <- widths.[c] + per
                                        | _ -> ()
                                widths

                    // Min-content widths per column (for CSS Tables Level 3 interpolation)
                    let colMinWidths =
                        if numCols = 0 then [||]
                        else
                            match tableLayout with
                            | TableFixed -> columnWidths // Fixed layout doesn't interpolate
                            | TableAuto ->
                                let widths = Array.init numCols (fun col ->
                                    let mutable maxW = 0.0
                                    for rowIdx in 0 .. numRows - 1 do
                                        match grid.[rowIdx, col] with
                                        | Some (cell, 1, _, _, originCol) when originCol = col ->
                                            maxW <- max maxW (cellRequiredWidth cellMinContentWidth cell)
                                        | _ -> ()
                                    maxW)
                                for rowIdx in 0 .. numRows - 1 do
                                    for col in 0 .. numCols - 1 do
                                        match grid.[rowIdx, col] with
                                        | Some (cell, colspan, _, originRow, originCol)
                                                when colspan > 1 && originRow = rowIdx && originCol = col ->
                                            let endCol = min (col + colspan) numCols
                                            let required = cellRequiredWidth cellMinContentWidth cell
                                            let spacingInside = borderSpacing * float (max 0 (endCol - col - 1))
                                            let mutable curSum = spacingInside
                                            for c in col .. endCol - 1 do curSum <- curSum + widths.[c]
                                            if required > curSum && endCol > col then
                                                let per = (required - curSum) / float (endCol - col)
                                                for c in col .. endCol - 1 do widths.[c] <- widths.[c] + per
                                        | _ -> ()
                                widths

                    // Track which columns have explicit CSS widths
                    let colHasExplicitWidth = Array.init numCols (fun col ->
                        if (colWidthAt col).IsSome || (colWidthPercentAt col).IsSome then true else
                        let mutable hasExplicit = false
                        for rowIdx in 0 .. numRows - 1 do
                            match grid.[rowIdx, col] with
                            | Some (cell, colspan, _, _, originCol) when originCol = col && colspan = 1 ->
                                if (absoluteStyleWidth cell).IsSome || (specifiedWidthPercent cell).IsSome then hasExplicit <- true
                            | _ -> ()
                        hasExplicit)

                    // Distribute remaining space using CSS Tables Level 3 interpolation
                    let spacingWidth = borderSpacing * float (max 0 (numCols + 1))
                    let sumMin = colMinWidths |> Array.sum
                    let sumMax = columnWidths |> Array.sum
                    // Tables with width:auto size to content (shrink-to-fit)
                    // Apply max-width constraint before column distribution
                    let maxWConstraint =
                        match style.BoxModel.MaxWidth with
                        | Some mw -> mw
                        | None -> System.Double.MaxValue
                    let captionBox =
                        childList
                        |> List.tryPick (fun child -> tableCaptionsFromChildOrDescendantWrapper child |> List.tryHead)
                    let captionWidthContribution =
                        match captionBox with
                        | Some caption ->
                            match absoluteStyleWidth caption with
                            | Some w -> w
                            | None -> cellMaxContentWidth caption
                        | None -> 0.0
                    // An auto-width table is max(min-content, min(max-content, available)) wide, and
                    // fills the available width when a column has a percentage width (CSS 2.1 17.5.2.2).
                    // It took its max-content: Wikipedia's citation notice (margin: 0 10%, a
                    // width: 100% text cell) ran 1300px past the page. The available width is the
                    // table's own, inside its margins; while measuring it is the 100000 sentinel.
                    let hasPercentColumn =
                        Seq.exists id (seq {
                            for col in 0 .. numCols - 1 do
                                if (colWidthPercentAt col).IsSome then yield true
                                for rowIdx in 0 .. numRows - 1 do
                                    match grid.[rowIdx, col] with
                                    | Some (cell, colspan, _, _, originCol) when originCol = col && colspan = 1 ->
                                        if (specifiedWidthPercent cell).IsSome then yield true
                                    | _ -> () })
                    let tableWidth =
                        match style.Width with
                        | Some w -> min w maxWConstraint
                        | None ->
                            let maxContent = max (sumMax + spacingWidth + inset.Left + inset.Right) captionWidthContribution
                            let minContent = sumMin + spacingWidth + inset.Left + inset.Right
                            let fitted =
                                if ownWidth < 50000.0 then
                                    let available = ownWidth + inset.Left + inset.Right
                                    if hasPercentColumn then max minContent available
                                    else max minContent (min maxContent available)
                                else maxContent
                            min fitted maxWConstraint
                    let availableForCols = tableWidth - spacingWidth - inset.Left - inset.Right
                    let percentColumnWidths =
                        Array.init numCols (fun col ->
                            let mutable pct = colWidthPercentAt col
                            for rowIdx in 0 .. numRows - 1 do
                                match grid.[rowIdx, col] with
                                | Some (cell, colspan, _, _, originCol) when originCol = col && colspan = 1 ->
                                    match specifiedWidthPercent cell, pct with
                                    | Some p, Some cur -> pct <- Some (max cur p)
                                    | Some p, None -> pct <- Some p
                                    | _ -> ()
                                | _ -> ()
                            pct |> Option.map (fun p -> max 0.0 availableForCols * p / 100.0))
                    let columnWidths =
                        Array.init numCols (fun i ->
                            match percentColumnWidths.[i] with
                            | Some w -> max columnWidths.[i] w
                            | None -> columnWidths.[i])
                    let sumMin = colMinWidths |> Array.sum
                    let sumMax = columnWidths |> Array.sum
                    let columnWidths =
                        if availableForCols <= sumMin then
                            colMinWidths
                        elif availableForCols >= sumMax then
                            // Beyond max-content: start at max, distribute excess proportionally
                            let excess = availableForCols - sumMax
                            let autoCols =
                                [| for i in 0 .. numCols - 1 do
                                    if not colHasExplicitWidth.[i] then i |]
                            let autoMaxTotal = autoCols |> Array.sumBy (fun i -> columnWidths.[i])
                            if autoMaxTotal > 0.0 then
                                Array.init numCols (fun i ->
                                    if colHasExplicitWidth.[i] then columnWidths.[i]
                                    else columnWidths.[i] + (columnWidths.[i] / autoMaxTotal) * excess)
                            elif autoCols.Length > 0 then
                                let perAuto = excess / float autoCols.Length
                                Array.init numCols (fun i ->
                                    if colHasExplicitWidth.[i] then columnWidths.[i]
                                    else columnWidths.[i] + perAuto)
                            else
                                // All explicit: distribute proportionally to explicit widths
                                if sumMax > 0.0 then
                                    let scale = availableForCols / sumMax
                                    columnWidths |> Array.map (fun w -> w * scale)
                                else columnWidths
                        else
                            // Between min and max: interpolate
                            let range = sumMax - sumMin
                            if range > 0.0 then
                                let factor = (availableForCols - sumMin) / range
                                Array.init numCols (fun i ->
                                    colMinWidths.[i] + (columnWidths.[i] - colMinWidths.[i]) * factor)
                            else columnWidths

                    // Re-layout cells with actual column widths
                    // Cells were initially laid out with the table's full available width.
                    // Now re-layout them with their actual column width for correct
                    // text alignment, wrapping, and child positioning.
                    let relaidGrid : (MLayoutBox * int * int * int * int) option [,] = Array2D.create numRows numCols None
                    for rowIdx in 0 .. numRows - 1 do
                        for colIdx in 0 .. numCols - 1 do
                            match grid.[rowIdx, colIdx] with
                            | Some (cell, colspan, rowspan, originRow, originCol) when originRow = rowIdx && originCol = colIdx ->
                                let cellWidth =
                                    [colIdx .. min (colIdx + colspan - 1) (numCols - 1)]
                                    |> List.sumBy (fun c -> columnWidths.[c])
                                    |> (+) (borderSpacing * float (colspan - 1))
                                let relaid = relayoutCellContent cell cellWidth
                                let info = (relaid, colspan, rowspan, originRow, originCol)
                                for r in originRow .. min (originRow + rowspan - 1) (numRows - 1) do
                                    for c in originCol .. min (originCol + colspan - 1) (numCols - 1) do
                                        relaidGrid.[r, c] <- Some info
                            | _ -> ()

                    // Calculate row heights (considering rowspan) using re-laid cells
                    // Initialize with row element's CSS height if specified (for spacer rows)
                    let rowHeights = Array.init numRows (fun i ->
                        match fst rowsWithElements.[i] with
                        | Some rowElem -> rowElem.style.Height |> Option.defaultValue 0.0
                        | None -> 0.0)
                    // First pass: set heights from cells with rowspan=1
                    for rowIdx in 0 .. numRows - 1 do
                        for colIdx in 0 .. numCols - 1 do
                            match relaidGrid.[rowIdx, colIdx] with
                            | Some (cell, _, rowspan, originRow, originCol) when originRow = rowIdx && originCol = colIdx && rowspan = 1 ->
                                rowHeights.[rowIdx] <- max rowHeights.[rowIdx] cell.height
                            | _ -> ()
                    // Second pass: distribute rowspan cell heights
                    for rowIdx in 0 .. numRows - 1 do
                        for colIdx in 0 .. numCols - 1 do
                            match relaidGrid.[rowIdx, colIdx] with
                            | Some (cell, _, rowspan, originRow, originCol) when originRow = rowIdx && originCol = colIdx && rowspan > 1 ->
                                let spannedRows = min rowspan (numRows - rowIdx)
                                let currentTotal =
                                    [rowIdx .. rowIdx + spannedRows - 1]
                                    |> List.sumBy (fun r -> rowHeights.[r])
                                    |> (+) (borderSpacingVert * float (spannedRows - 1))
                                if cell.height > currentTotal then
                                    // Distribute extra height evenly
                                    let extra = (cell.height - currentTotal) / float spannedRows
                                    for r in rowIdx .. rowIdx + spannedRows - 1 do
                                        rowHeights.[r] <- rowHeights.[r] + extra
                            | _ -> ()

                    let cellContentBaseline (cell: MLayoutBox) =
                        let rec firstTextOffset accY (b: MLayoutBox) =
                            if b.tag = "text" then Some (accY, b)
                            else b.children |> List.tryPick (fun child -> firstTextOffset (accY + child.y) child)
                        match firstTextOffset 0.0 cell with
                        | Some (textY, textBox) -> textY + textBaseline textBox.style
                        | None -> cell.height

                    let isCellBaselineAligned (cell: MLayoutBox) =
                        match cell.style.VerticalAlign with
                        | None | Some Browser.Style.Baseline -> true
                        | _ -> false

                    // CSS table cells default to vertical-align:baseline. Align origin cells
                    // within each row on their first text baseline, and grow the row if the
                    // shared baseline plus the deepest descent needs more space. Rowspan
                    // baseline participation is left to the rowspan height pass above.
                    let rowBaselines : float option [] =
                        Array.init numRows (fun rowIdx ->
                            let baselines = ResizeArray<float>()
                            let descents = ResizeArray<float>()
                            for colIdx in 0 .. numCols - 1 do
                                match relaidGrid.[rowIdx, colIdx] with
                                | Some (cell, _, rowspan, originRow, originCol)
                                        when originRow = rowIdx && originCol = colIdx && rowspan = 1 && isCellBaselineAligned cell ->
                                    let b = cellContentBaseline cell
                                    baselines.Add(b)
                                    descents.Add(max 0.0 (cell.height - b))
                                | _ -> ()
                            if baselines.Count = 0 then None
                            else
                                let rowBaseline = baselines |> Seq.max
                                let requiredHeight = rowBaseline + (descents |> Seq.max)
                                rowHeights.[rowIdx] <- max rowHeights.[rowIdx] requiredHeight
                                Some rowBaseline)

                    // A <caption> renders above (default) or below the grid, spanning the table
                    // width. Re-lay-it-out at the table width so its (UA-centered) text is placed
                    // correctly — it was initially laid out as a generic block at a different width.
                    let relaidCaption =
                        captionBox |> Option.map (fun c -> relayoutCellContent c tableWidth)
                    // caption-side is set on the caption element (it's an inherited property),
                    // not the table, so read it from the caption's own style.
                    let captionAtBottom =
                        match relaidCaption with
                        | Some c -> (match c.style.CaptionSide with Some Style.CaptionBottom -> true | _ -> false)
                        | None -> false
                    let captionHeight = match relaidCaption with Some c -> c.height | None -> 0.0
                    let captionTopOffset = match relaidCaption with Some _ when not captionAtBottom -> captionHeight | _ -> 0.0

                    // Position cells
                    let positionedItems = ResizeArray<MLayoutBox>()
                    let rowYPositions = Array.create numRows 0.0
                    let mutable y = inset.Top + captionTopOffset + borderSpacingVert
                    for rowIdx in 0 .. numRows - 1 do
                        rowYPositions.[rowIdx] <- y
                        y <- y + rowHeights.[rowIdx] + borderSpacingVert

                    // Place each cell (only at its origin position)
                    for rowIdx in 0 .. numRows - 1 do
                        for colIdx in 0 .. numCols - 1 do
                            match relaidGrid.[rowIdx, colIdx] with
                            | Some (cell, colspan, rowspan, originRow, originCol) when originRow = rowIdx && originCol = colIdx ->
                                // Calculate x position
                                let x =
                                    inset.Left + borderSpacing +
                                    ([0 .. colIdx - 1] |> List.sumBy (fun c -> columnWidths.[c] + borderSpacing))

                                // Calculate cell width (colspan)
                                let cellWidth =
                                    [colIdx .. min (colIdx + colspan - 1) (numCols - 1)]
                                    |> List.sumBy (fun c -> columnWidths.[c])
                                    |> (+) (borderSpacing * float (colspan - 1))

                                // Calculate cell height (rowspan)
                                let lastRow = min (rowIdx + rowspan - 1) (numRows - 1)
                                let cellHeight =
                                    [rowIdx .. lastRow]
                                    |> List.sumBy (fun r -> rowHeights.[r])
                                    |> (+) (borderSpacingVert * float (lastRow - rowIdx))

                                // Vertical alignment of cell *content* — NOT of the
                                // cell box itself. The cell box occupies the full
                                // rowspan height; only its inner content shifts.
                                // Applying the offset to the box's y (as we used
                                // to) pushed rowspan cells down by half the extra
                                // row height, leaving the top of the rowspan area
                                // unpainted.
                                let contentVerticalOffset =
                                    match cell.style.VerticalAlign with
                                    | Some va when va = Browser.Style.Middle -> (cellHeight - cell.height) / 2.0
                                    | Some va when va = Browser.Style.Bottom -> cellHeight - cell.height
                                    | None | Some Browser.Style.Baseline ->
                                        match rowBaselines.[rowIdx] with
                                        | Some rowBaseline when rowspan = 1 -> max 0.0 (rowBaseline - cellContentBaseline cell)
                                        | _ -> 0.0
                                    | _ -> 0.0
                                let shiftedChildren =
                                    if contentVerticalOffset <> 0.0 then
                                        cell.children
                                        |> List.map (fun c -> { c with y = c.y + contentVerticalOffset })
                                    else
                                        cell.children

                                // For border-collapse: collapse, every shared edge
                                // must render as ONE full-width line. Each cell owns
                                // its top + left edges fully; right + bottom are
                                // drawn only when the cell sits on the table edge.
                                // (Previous impl halved right/bottom AND zeroed
                                // top/left of inner cells, yielding ½ + 0 = ½ on
                                // every shared seam — visibly missing at 1px.)
                                let baseCell =
                                    if borderCollapse = Collapse then
                                        let border = cell.style.BoxModel.Border
                                        let isLastRow = rowIdx + rowspan >= numRows
                                        let isLastCol = colIdx + colspan >= numCols
                                        // CSS 2.1 §17.6.2.1 border-conflict resolution at each shared
                                        // edge: `hidden` suppresses; else the wider border wins; on
                                        // equal width the higher style priority wins
                                        // (double>solid>dashed>dotted>ridge>outset>groove>inset); on a
                                        // full tie the earlier (top/left) cell wins. Each cell draws
                                        // its top+left (resolved against the neighbour above/left); the
                                        // neighbour's bottom/right is suppressed except on the table edge.
                                        let stylePriority (s: BoxModel.BorderStyle) =
                                            match s with
                                            | BoxModel.Double -> 8 | BoxModel.Solid -> 7
                                            | BoxModel.Dashed -> 6 | BoxModel.Dotted -> 5
                                            | BoxModel.Ridge -> 4 | BoxModel.Outset -> 3
                                            | BoxModel.Groove -> 2 | BoxModel.Inset -> 1
                                            | BoxModel.NoBorder | BoxModel.Hidden -> 0
                                        let resolve (first: BoxModel.Border) (second: BoxModel.Border) =
                                            if first.Style = BoxModel.Hidden || second.Style = BoxModel.Hidden then
                                                { first with Width = 0.0; Style = BoxModel.Hidden }
                                            elif first.Width <> second.Width then
                                                (if first.Width > second.Width then first else second)
                                            elif stylePriority first.Style <> stylePriority second.Style then
                                                (if stylePriority first.Style > stylePriority second.Style then first else second)
                                            else first
                                        let neighbourBorder r c (pick: BoxModel.Sides<BoxModel.Border> -> BoxModel.Border) =
                                            if r >= 0 && r < numRows && c >= 0 && c < numCols then
                                                match relaidGrid.[r, c] with
                                                | Some (nc, _, _, _, _) -> Some (pick nc.style.BoxModel.Border)
                                                | None -> None
                                            else None
                                        let topResolved =
                                            match neighbourBorder (rowIdx - 1) colIdx (fun b -> b.Bottom) with
                                            | Some above -> resolve above border.Top
                                            | None -> border.Top
                                        let leftResolved =
                                            match neighbourBorder rowIdx (colIdx - 1) (fun b -> b.Right) with
                                            | Some lft -> resolve lft border.Left
                                            | None -> border.Left
                                        let newBorder = {
                                            Top = topResolved
                                            Left = leftResolved
                                            Right = if isLastCol then border.Right else { border.Right with Width = 0.0 }
                                            Bottom = if isLastRow then border.Bottom else { border.Bottom with Width = 0.0 }
                                        }
                                        let newBoxModel = { cell.style.BoxModel with Border = newBorder }
                                        { cell with style = { cell.style with BoxModel = newBoxModel } }
                                    else
                                        cell
                                // empty-cells:hide — in separate-border mode, an empty cell (no
                                // text/replaced content) draws neither border nor background.
                                let adjustedCell =
                                    let rec hasContent (b: MLayoutBox) =
                                        (b.tag = "text" && (b.text |> Option.map (fun t -> t.Trim().Length > 0) |> Option.defaultValue false))
                                        || isReplacedTag b.tag
                                        || (b.children |> List.exists hasContent)
                                    let cellIsEmpty = not (cell.children |> List.exists hasContent)
                                    if borderCollapse = Separate && cellIsEmpty && cell.style.EmptyCells = Some Browser.Style.Hide then
                                        let bm = baseCell.style.BoxModel
                                        let b = bm.Border
                                        let noBorder =
                                            { Top = { b.Top with Width = 0.0 }; Left = { b.Left with Width = 0.0 }
                                              Right = { b.Right with Width = 0.0 }; Bottom = { b.Bottom with Width = 0.0 } }
                                        { baseCell with style = { baseCell.style with BackgroundColor = None; BackgroundImage = None; BackgroundImages = []; BoxModel = { bm with Border = noBorder } } }
                                    else baseCell

                                let positioned = {
                                    adjustedCell with
                                        x = x
                                        y = rowYPositions.[rowIdx]
                                        width = cellWidth
                                        height = cellHeight
                                        children = shiftedChildren
                                }
                                positionedItems.Add(positioned)
                            | _ -> ()

                    // Place the caption above (default) or below the grid.
                    match relaidCaption with
                    | Some cap ->
                        let capY = if captionAtBottom then y else inset.Top
                        positionedItems.Add({ cap with x = inset.Left; y = capY })
                    | None -> ()
                    let totalHeight = (if captionAtBottom then y + captionHeight else y) + inset.Bottom
                    (tableWidth, totalHeight, positionedItems |> List.ofSeq)

                | TableRow ->
                    // Table rows just contain their children horizontally
                    // The parent table handles actual positioning
                    let childList = tableRowCellsFromChildren allChildBoxes
                    let mutable x = 0.0
                    let maxHeight = childList |> List.map (fun c -> c.height) |> List.fold max 0.0
                    let positionedItems =
                        childList |> List.map (fun child ->
                            let pos = { child with x = x; y = 0.0 }
                            x <- x + child.width
                            pos)
                    let totalWidth = x
                    (totalWidth, maxHeight, positionedItems)

                | TableCell ->
                    // Table cells establish a block formatting context.
                    // Flatten inline wrappers, then check if content is still purely inline.
                    let childList = allChildBoxes
                    let flatChildren =
                        if hasOnlyInlineChildren childList && not childList.IsEmpty then
                            flattenInlineContent childList
                        else childList
                    if hasOnlyInlineChildren flatChildren && not flatChildren.IsEmpty then
                        let textAlign = parseTextAlignDir style.TextAlign (style.Direction = Some "rtl")
                        let textAlignLast = TextLayout.parseTextAlignLastDir style.TextAlignLast (style.Direction = Some "rtl")
                        layoutInlineFormattingContextWithLast flatChildren childAvailWidth inset textAlign textAlignLast
                    else
                        // Mixed content after flattening (e.g. <font> wrapping <table> and text).
                        // Use anonymous block boxes to properly handle block + inline runs.
                        let mutable y = inset.Top
                        let mutable maxWidth = 0.0
                        let positionedItems = ResizeArray<MLayoutBox>()
                        // Group consecutive inline children into anonymous IFCs
                        let currentInlineRun = ResizeArray<MLayoutBox>()
                        let flushInlineRun () =
                            if currentInlineRun.Count > 0 then
                                let flatRun = flattenInlineContent (currentInlineRun |> List.ofSeq)
                                let textAlign = parseTextAlignDir style.TextAlign (style.Direction = Some "rtl")
                                let textAlignLast = TextLayout.parseTextAlignLastDir style.TextAlignLast (style.Direction = Some "rtl")
                                let (_, rh, rChildren) = layoutInlineRunWithBlocks flatRun childAvailWidth { BoxModel.Sides.Top = 0.0; Bottom = 0.0; Left = inset.Left; Right = inset.Right } textAlign textAlignLast
                                for rc in rChildren do
                                    positionedItems.Add({ rc with y = rc.y + y })
                                y <- y + rh
                                currentInlineRun.Clear()
                        for child in flatChildren do
                            if isWhitespaceOnly child then
                                if currentInlineRun.Count > 0 then currentInlineRun.Add(child)
                            elif isInlineLevel child then
                                currentInlineRun.Add(child)
                            elif child.style.Position = Absolute || child.style.Position = Fixed then
                                // Absolute/fixed elements are out of flow: don't advance y, but
                                // record the static position for positionAbsoluteElements.
                                flushInlineRun ()
                                positionedItems.Add({ child with x = inset.Left; y = y })
                            else
                                flushInlineRun ()
                                let childMargin = child.style.BoxModel.Margin
                                y <- y + childMargin.Top
                                let positioned = { child with x = inset.Left; y = y }
                                positionedItems.Add(positioned)
                                y <- y + child.height + childMargin.Bottom
                                maxWidth <- max maxWidth child.width
                        flushInlineRun ()
                        let cWidth = maxWidth + inset.Left + inset.Right
                        let cHeight = y + inset.Bottom
                        (cWidth, cHeight, positionedItems |> List.ofSeq)

                | _ ->
                    // Check if this block establishes an inline formatting context
                    let childList = allChildBoxes

                    // Check for multi-column layout
                    let isMultiColumn = style.ColumnCount.IsSome || style.ColumnWidth.IsSome

                    if isMultiColumn && not childList.IsEmpty then
                        // Multi-column layout
                        let colGap = style.ColumnGap |> Option.defaultValue 0.0

                        // Calculate column count and width
                        let (numCols, colWidth) =
                            match style.ColumnCount, style.ColumnWidth with
                            | Some count, None ->
                                let w = (childAvailWidth - colGap * float (count - 1)) / float count
                                (count, w)
                            | None, Some width ->
                                let count = max 1 (int ((childAvailWidth + colGap) / (width + colGap)))
                                let w = (childAvailWidth - colGap * float (count - 1)) / float count
                                (count, w)
                            | Some count, Some _ ->
                                // column-count takes precedence when both specified
                                let w = (childAvailWidth - colGap * float (count - 1)) / float count
                                (count, w)
                            | None, None ->
                                (1, childAvailWidth)  // shouldn't happen

                        // Re-layout children at column width so text wraps correctly
                        let reLayoutedChildren =
                            childList |> List.mapi (fun idx child ->
                                if child.tag = "text" then
                                    let remeasured = remeasureTextBox child colWidth
                                    withTextWidth remeasured colWidth
                                else
                                    match nodeChildren |> List.tryFind (fun c -> c.id = child.nodeId) with
                                    | Some childNode ->
                                        let (reChild, newCache') =
                                            layoutIncrementalWithBidi false projection childNode None colWidth ValueNone computedMap stylesheet childCtx cache stats siblingCtx indexed styleCache ancestors precedingSiblings [] ancestorSibCtxs ancestorBloomLo ancestorBloomHi false childBidiOverrideContext
                                        cache <- newCache'
                                        reChild
                                    | None -> withTextWidth child colWidth)

                        // Calculate total child height for balancing
                        let totalChildHeight =
                            reLayoutedChildren |> List.sumBy (fun c -> c.height + c.style.BoxModel.Margin.Top + c.style.BoxModel.Margin.Bottom)
                        let targetHeight = totalChildHeight / float numCols

                        // Distribute children into columns
                        let columns = Array.init numCols (fun _ -> ResizeArray<MLayoutBox>())
                        let mutable currentCol = 0
                        let mutable colHeight = 0.0

                        for child in reLayoutedChildren do
                            if isWhitespaceOnly child then () else
                            let childMargin = child.style.BoxModel.Margin
                            let childTotalHeight = child.height + childMargin.Top + childMargin.Bottom

                            // Move to next column if current is full (but not last column)
                            if colHeight > 0.0 && colHeight + childTotalHeight > targetHeight && currentCol < numCols - 1 then
                                currentCol <- currentCol + 1
                                colHeight <- 0.0

                            columns.[currentCol].Add(child)
                            colHeight <- colHeight + childTotalHeight

                        // Position children within columns
                        let positionedItems = ResizeArray<MLayoutBox>()
                        let columnHeights = Array.create numCols 0.0

                        for colIdx in 0 .. numCols - 1 do
                            let colX = inset.Left + float colIdx * (colWidth + colGap)
                            let mutable y = inset.Top

                            for child in columns.[colIdx] do
                                let childMargin = child.style.BoxModel.Margin
                                y <- y + childMargin.Top
                                let positioned = { child with x = colX; y = y; width = colWidth }
                                positionedItems.Add(positioned)
                                y <- y + child.height + childMargin.Bottom

                            columnHeights.[colIdx] <- y

                        // Content size is max column height
                        let maxColHeight = columnHeights |> Array.max
                        let contentWidth = float numCols * colWidth + colGap * float (numCols - 1) + inset.Left + inset.Right
                        let contentHeight = maxColHeight + inset.Bottom
                        (contentWidth, contentHeight, positionedItems |> List.ofSeq)

                    else
                        // Inline ancestors do not contain floats; a float exposed by
                        // flattening must wrap the surrounding inline content here.
                        let onlyInline = not childList.IsEmpty && hasOnlyInlineChildren childList
                        let flattened = onlyInline && style.Display <> Inline
                        let exposed = if flattened then flattenInlineContent childList else childList
                        let floatChildren = exposed |> List.filter (fun c -> c.style.Float <> FloatNone)
                        let nonFloatChildren = if floatChildren.IsEmpty then exposed else exposed |> List.filter (fun c -> c.style.Float = FloatNone)
                        let onlyInlineOrFloats =
                            not childList.IsEmpty
                            && childList |> List.forall (fun c ->
                                c.tag = "comment" || isWhitespaceOnly c || c.style.Display = DisplayNone
                                || isInlineLevel c || c.style.Float <> FloatNone)

                        if style.Display = Inline && onlyInlineOrFloats && not floatChildren.IsEmpty then
                            // An inline element does not establish a block formatting context:
                            // keep its inline and floated children in DOM order so the enclosing
                            // block lays them out with float exclusions in document order.
                            let nonFloats = childList |> List.filter (fun c -> c.style.Float = FloatNone)
                            let (w, h, _) =
                                if nonFloats.IsEmpty then (inset.Left + inset.Right, inset.Top + inset.Bottom, [])
                                else layoutInlineFormattingContextWithLast nonFloats childAvailWidth inset TextLayout.Left None
                            (w, h, childList)
                        elif onlyInline && (floatChildren.IsEmpty || style.Display = Inline) then
                            let flatChildren = exposed
                            // text-align only applies at block container level, not within inline elements
                            let textAlign =
                                if style.Display = Inline then TextLayout.Left
                                else parseTextAlignDir style.TextAlign (style.Direction = Some "rtl")
                            // After flattening, block elements may be exposed (block-in-inline).
                            // Re-check and use anonymous block boxes if needed.
                            if hasOnlyInlineChildren flatChildren then
                                let textAlignLast =
                                    if style.Display = Inline then None
                                    else TextLayout.parseTextAlignLastDir style.TextAlignLast (style.Direction = Some "rtl")
                                layoutInlineFormattingContextWithLast flatChildren childAvailWidth inset textAlign textAlignLast
                            else
                                // Mixed content after flattening: anonymous block boxes
                                let mutable y = inset.Top
                                let mutable maxWidth = 0.0
                                let positionedItems = ResizeArray<MLayoutBox>()
                                let currentInlineRun = ResizeArray<MLayoutBox>()
                                let flushInlineRun () =
                                    if currentInlineRun.Count > 0 then
                                        let flatRun = currentInlineRun |> List.ofSeq
                                        let inlinePad = { BoxModel.Sides.Top = 0.0; Bottom = 0.0; Left = inset.Left; Right = inset.Right }
                                        let textAlignLast = TextLayout.parseTextAlignLastDir style.TextAlignLast (style.Direction = Some "rtl")
                                        let (rw, rh, rChildren) = layoutInlineFormattingContextWithLast flatRun childAvailWidth inlinePad textAlign textAlignLast
                                        for rc in rChildren do
                                            positionedItems.Add({ rc with y = rc.y + y })
                                        y <- y + rh
                                        maxWidth <- max maxWidth rw
                                        currentInlineRun.Clear()
                                for child in flatChildren do
                                    if isWhitespaceOnly child then
                                        if currentInlineRun.Count > 0 then currentInlineRun.Add(child)
                                    elif isInlineLevel child then
                                        currentInlineRun.Add(child)
                                    elif child.style.Position = Absolute || child.style.Position = Fixed then
                                        // Out of flow: don't advance y, but record static position
                                        flushInlineRun ()
                                        positionedItems.Add({ child with x = inset.Left; y = y })
                                    else
                                        flushInlineRun ()
                                        let childMargin = child.style.BoxModel.Margin
                                        y <- y + childMargin.Top
                                        let positioned = { child with x = inset.Left; y = y }
                                        positionedItems.Add(positioned)
                                        y <- y + child.height + childMargin.Bottom
                                        maxWidth <- max maxWidth (inset.Left + childMargin.Left + child.width + childMargin.Right + inset.Right)
                                flushInlineRun ()
                                let cWidth = max (inset.Left + inset.Right) maxWidth
                                let cHeight = y + inset.Bottom
                                (cWidth, cHeight, positionedItems |> List.ofSeq)
                        elif not floatChildren.IsEmpty
                             && not (let isIgnored (c: MLayoutBox) = c.tag = "comment" || c.style.Display = DisplayNone || isWhitespaceOnly c
                                     match exposed |> List.tryFind (fun c -> not (isIgnored c)) with
                                     | Some firstChild when firstChild.style.Float = FloatNone ->
                                         floatChildren |> List.exists (fun fc ->
                                             let fm = fc.style.BoxModel.Margin
                                             fc.width + fm.Left + fm.Right >= childAvailWidth - 1.0)
                                     | _ -> false)
                             && (nonFloatChildren |> List.exists (fun c -> not (c.tag = "comment" || c.style.Display = DisplayNone || isWhitespaceOnly c)))
                             && (nonFloatChildren |> List.forall (fun c -> c.tag = "comment" || c.style.Display = DisplayNone || isWhitespaceOnly c || isInlineLevel c)) then
                            // Mixed: floats + inline content - inline content wraps around floats
                            let textAlign = parseTextAlignDir style.TextAlign (style.Direction = Some "rtl")
                            let positionedItems = ResizeArray<MLayoutBox>()
                            let floatExclusions = ResizeArray<FloatExclusion>()
                            let visibleNonFloat = nonFloatChildren |> List.filter (fun c -> c.tag <> "comment" && c.style.Display <> DisplayNone)
                            let flatNonFloat = if flattened then visibleNonFloat else flattenInlineContent visibleNonFloat
                            let inlineWidth =
                                if childAvailWidth < 50000.0 then childAvailWidth
                                else
                                    let textWidth =
                                        buildLineBoxesWithFloats flatNonFloat childAvailWidth 0.0 [] TextLayout.Left
                                        |> List.fold (fun w line -> max w line.LineBox.Width) 0.0
                                    textWidth + (floatChildren |> List.sumBy (fun c ->
                                        c.width + c.style.BoxModel.Margin.Left + c.style.BoxModel.Margin.Right))
                            // First pass: position floats in DOM order and collect exclusion zones
                            let precedingInline = ResizeArray<MLayoutBox>()
                            let mutable hasPrecedingNonWs = false
                            for child in exposed do
                                if child.style.Float <> FloatNone then
                                    let floatMargin = child.style.BoxModel.Margin
                                    let outerWidth = child.width + floatMargin.Left + floatMargin.Right
                                    let mutable floatY = inset.Top + floatMargin.Top
                                    if hasPrecedingNonWs then
                                        let precLines =
                                            buildLineBoxesWithFloats (List.ofSeq precedingInline) inlineWidth inset.Top (List.ofSeq floatExclusions) textAlign
                                        match List.tryLast precLines with
                                        | Some lastLine ->
                                            let activeAtLast =
                                                activeFloatsAt (List.ofSeq floatExclusions) lastLine.Y lastLine.LineBox.Height
                                            let (availAtLast, _) = availableWidthWithFloats activeAtLast inlineWidth
                                            if lastLine.LineBox.Width + outerWidth <= availAtLast + 0.5 then
                                                floatY <- max floatY (lastLine.Y + floatMargin.Top)
                                            else
                                                floatY <- max floatY (lastLine.Y + lastLine.LineBox.Height + floatMargin.Top)
                                        | None -> ()
                                    let activeAtFloat = activeFloatsAt (List.ofSeq floatExclusions) floatY (max 1.0 child.height)
                                    let floatX =
                                        if child.style.Float = FloatRight then
                                            let usedRight = activeAtFloat |> List.filter (fun f -> f.Side = FloatRight) |> List.sumBy (fun f -> f.Width)
                                            inset.Left + inlineWidth - usedRight - outerWidth + floatMargin.Left
                                        else
                                            let usedLeft = activeAtFloat |> List.filter (fun f -> f.Side = FloatLeft) |> List.sumBy (fun f -> f.Width)
                                            inset.Left + usedLeft + floatMargin.Left

                                    let positioned = { child with x = floatX; y = floatY }
                                    positionedItems.Add(positioned)

                                    // Create exclusion zone
                                    floatExclusions.Add({
                                        Side = child.style.Float
                                        Top = floatY
                                        Bottom = floatY + child.height
                                        Width = outerWidth
                                    })
                                elif child.tag <> "comment" && child.style.Display <> DisplayNone then
                                    if not (isWhitespaceOnly child) then
                                        hasPrecedingNonWs <- true
                                    if flattened then
                                        precedingInline.Add(child)
                                    else
                                        precedingInline.AddRange(flattenInlineContent [child])

                            // Calculate minimum available width for floats active at top
                            let floatExclusionList = floatExclusions |> List.ofSeq
                            let topFloats = floatExclusionList |> List.filter (fun f -> f.Top <= inset.Top + 0.5)
                            let (minAvailWidth, _) =
                                if topFloats.IsEmpty then (inlineWidth, 0.0)
                                else availableWidthWithFloats topFloats inlineWidth

                            // Re-layout text nodes with float-adjusted width so they wrap properly
                            let relaidOutChildren =
                                flatNonFloat |> List.map (fun child ->
                                    if child.tag = "text" then
                                        // Re-measure text with narrower available width
                                        remeasureTextBox child minAvailWidth
                                    else
                                        child)

                            // Second pass: layout inline content with float exclusions
                            let (_, contentHeight, inlineItems) =
                                let textAlignLast = TextLayout.parseTextAlignLastDir style.TextAlignLast (style.Direction = Some "rtl")
                                layoutInlineFormattingContextWithFloatsAndLast
                                    relaidOutChildren inlineWidth inset textAlign textAlignLast
                                    floatExclusionList

                            for item in inlineItems do
                                positionedItems.Add(item)

                            // Container height must encompass floats
                            let floatMaxY = floatExclusions |> Seq.map (fun f -> f.Bottom) |> Seq.fold max 0.0
                            let cWidth = inlineWidth + inset.Left + inset.Right
                            (cWidth, max contentHeight (floatMaxY + inset.Bottom), positionedItems |> List.ofSeq)
                        else
                        // Block layout (vertical stacking) with float support and margin collapse
                        let mutable y = inset.Top
                        let mutable maxWidth = 0.0
                        let mutable leftFloatMaxY = 0.0
                        let mutable rightFloatMaxY = 0.0
                        let floatExclusions = ResizeArray<FloatExclusion>()
                        let mutable prevMarginBottom = 0.0  // For margin collapse
                        let mutable isFirstChild = true
                        let positionedItems = ResizeArray<MLayoutBox>()

                        let canReceiveRunIn (box: MLayoutBox) =
                            box.style.Position <> Absolute
                            && box.style.Position <> Fixed
                            && match box.style.Display with
                               | Block | FlowRoot | ListItem -> true
                               | _ -> false

                        let inlineRunInBox (box: MLayoutBox) =
                            { box with x = 0.0; y = 0.0; style = { box.style with Display = Inline } }

                        let prependRunInsToBlock (runIns: MLayoutBox list) (block: MLayoutBox) =
                            if runIns.IsEmpty || not (canReceiveRunIn block) then block
                            else
                                let mergedChildren = (runIns |> List.map inlineRunInBox) @ block.children
                                if not (hasOnlyInlineChildren mergedChildren) then block
                                else
                                    let flatChildren = flattenInlineContent mergedChildren
                                    if not (hasOnlyInlineChildren flatChildren) then block
                                    else
                                        let pad = block.style.BoxModel.Padding
                                        let contentWidth = max 0.0 (block.width - pad.Left - pad.Right)
                                        let textAlign = parseTextAlignDir block.style.TextAlign (block.style.Direction = Some "rtl")
                                        let textAlignLast = TextLayout.parseTextAlignLastDir block.style.TextAlignLast (block.style.Direction = Some "rtl")
                                        let (_, mergedHeight, mergedItems) =
                                            layoutInlineFormattingContextWithLast flatChildren contentWidth pad textAlign textAlignLast
                                        { block with children = mergedItems; height = max block.height mergedHeight }

                        let isCollapsed (box: MLayoutBox) =
                            box.style.Visibility = Some Browser.Style.VisibilityCollapse

                        // Anonymous table boxes wrap table-internal boxes whose parent is wrong (CSS 2.1
                        // §17.2.1): the box's own children, seen through display:contents. Looking at all
                        // descendants made a <td> inside any real table turn the whole page into one
                        // anonymous table row (Wikipedia rendered blank, its columns side by side off-screen).
                        let rec hasTableInternalRowContent (box: MLayoutBox) =
                            box.children
                            |> List.exists (fun child ->
                                child.style.Display = TableCell
                                || child.style.Display = TableRow
                                || child.style.Display = TableRowGroup
                                || (child.style.Display = Contents && hasTableInternalRowContent child))

                        let canSynthesizeAnonymousTableWrapper (box: MLayoutBox) =
                            not (isCollapsed box)
                            && not (isHtmlTableSemanticTag box.tag)
                            && match box.style.Display with
                               | DisplayNone
                               | Flex
                               | InlineFlex
                               | Grid
                               | InlineGrid
                               | TableCell
                               | Table
                               | InlineTable
                               | TableRow
                               | TableRowGroup
                               | TableColumn
                               | TableColumnGroup
                               | TableCaption -> false
                               | _ -> hasTableInternalRowContent box

                        let rowsFromRowGroup (group: MLayoutBox) =
                            let rows = ResizeArray<MLayoutBox>()

                            let rec collectRows (anonymousRowSource: MLayoutBox) (children: MLayoutBox list) =
                                let directCells = ResizeArray<MLayoutBox>()
                                let flushDirectCells () =
                                    if directCells.Count > 0 then
                                        rows.Add(anonymousTableRowFromCells anonymousRowSource (directCells |> List.ofSeq))
                                        directCells.Clear()
                                for child in children do
                                    if child.style.Display = DisplayNone || child.tag = "comment" || isWhitespaceOnly child then
                                        ()
                                    elif child.style.Display = TableRow then
                                        flushDirectCells ()
                                        if not (isCollapsed child) then rows.Add(child)
                                    elif child.style.Display = TableRowGroup then
                                        flushDirectCells ()
                                        if not (isCollapsed child) then collectRows child child.children
                                    elif not (tableCaptionsFromChildOrWrapper child).IsEmpty then
                                        flushDirectCells ()
                                    elif not (tableColumnsFromChildOrWrapper child).IsEmpty then
                                        flushDirectCells ()
                                    elif canSynthesizeAnonymousTableWrapper child then
                                        match anonymousTableCellsFromCellOnlyWrapper child with
                                        | Some cells when not cells.IsEmpty ->
                                            for cell in cells do
                                                if not (isCollapsed cell) then directCells.Add(cell)
                                        | _ ->
                                            flushDirectCells ()
                                            collectRows child child.children
                                    else
                                        match anonymousTableCellFromMisparentedChild child with
                                        | Some cell ->
                                            if not (isCollapsed cell) then directCells.Add(cell)
                                        | None -> flushDirectCells ()
                                flushDirectCells ()

                            collectRows group group.children
                            rows |> List.ofSeq

                        // Group children into anonymous block boxes for mixed inline/block content:
                        // Consecutive inline children form an anonymous inline formatting context,
                        // consecutive table-cell children form one anonymous table row, consecutive
                        // table-row/row-group children share anonymous table columns, while block
                        // children are laid out individually.
                        let groupedChildren =
                            let groups = ResizeArray<Choice<MLayoutBox list, MLayoutBox, MLayoutBox list * MLayoutBox list, MLayoutBox list * MLayoutBox list>>()
                            let currentInlineRun = ResizeArray<MLayoutBox>()
                            let currentTableColumnRun = ResizeArray<MLayoutBox>()
                            let currentTableCellRun = ResizeArray<MLayoutBox>()
                            let currentTableRowRun = ResizeArray<MLayoutBox>()
                            let pendingRunIns = ResizeArray<MLayoutBox>()
                            let flushInlineRun () =
                                if currentInlineRun.Count > 0 then
                                    groups.Add(Choice1Of4 (currentInlineRun |> List.ofSeq))
                                    currentInlineRun.Clear()
                            let flushTableCellRun () =
                                if currentTableCellRun.Count > 0 then
                                    groups.Add(Choice3Of4 (currentTableCellRun |> List.ofSeq, currentTableColumnRun |> List.ofSeq))
                                    currentTableCellRun.Clear()
                                    currentTableColumnRun.Clear()
                            let flushTableRowRun () =
                                if currentTableRowRun.Count > 0 then
                                    groups.Add(Choice4Of4 (currentTableRowRun |> List.ofSeq, currentTableColumnRun |> List.ofSeq))
                                    currentTableRowRun.Clear()
                                    currentTableColumnRun.Clear()
                                elif currentTableColumnRun.Count > 0 then
                                    currentTableColumnRun.Clear()
                            let flushTableRowRunPreservingColumnHints () =
                                if currentTableRowRun.Count > 0 then
                                    groups.Add(Choice4Of4 (currentTableRowRun |> List.ofSeq, currentTableColumnRun |> List.ofSeq))
                                    currentTableRowRun.Clear()
                                    currentTableColumnRun.Clear()
                            let flushRunInsAsBlocks () =
                                if pendingRunIns.Count > 0 then
                                    for runIn in pendingRunIns do groups.Add(Choice2Of4 runIn)
                                    pendingRunIns.Clear()
                            for child in allChildBoxes do
                                if child.style.Display = DisplayNone then
                                    ()  // Skip display:none elements entirely
                                elif child.tag = "comment" then
                                    ()  // Comment nodes generate no box and don't break the inline run
                                elif isWhitespaceOnly child then
                                    // Keep whitespace in inline runs (might be inter-element space)
                                    if currentInlineRun.Count > 0 then currentInlineRun.Add(child)
                                elif child.style.Display = TableColumn || child.style.Display = TableColumnGroup then
                                    flushRunInsAsBlocks ()
                                    flushInlineRun ()
                                    flushTableCellRun ()
                                    currentTableColumnRun.Add(child)
                                elif not (tableColumnsFromChildOrWrapper child).IsEmpty then
                                    flushRunInsAsBlocks ()
                                    flushInlineRun ()
                                    flushTableCellRun ()
                                    for column in tableColumnsFromChildOrWrapper child do
                                        currentTableColumnRun.Add(column)
                                elif child.style.Display = TableCell then
                                    flushRunInsAsBlocks ()
                                    flushInlineRun ()
                                    flushTableRowRunPreservingColumnHints ()
                                    currentTableCellRun.Add(child)
                                elif child.style.Display = TableRow && style.Display <> TableRowGroup then
                                    flushRunInsAsBlocks ()
                                    flushInlineRun ()
                                    flushTableCellRun ()
                                    currentTableRowRun.Add(child)
                                elif child.style.Display = TableRowGroup then
                                    let rows = rowsFromRowGroup child
                                    if rows.IsEmpty then
                                        flushInlineRun ()
                                        flushTableCellRun ()
                                        flushTableRowRun ()
                                        flushRunInsAsBlocks ()
                                        groups.Add(Choice2Of4 child)
                                    else
                                        flushRunInsAsBlocks ()
                                        flushInlineRun ()
                                        flushTableCellRun ()
                                        for row in rows do currentTableRowRun.Add(row)
                                elif canSynthesizeAnonymousTableWrapper child then
                                    match anonymousTableCellsFromCellOnlyWrapper child with
                                    | Some cells when not cells.IsEmpty ->
                                        flushRunInsAsBlocks ()
                                        flushInlineRun ()
                                        flushTableRowRunPreservingColumnHints ()
                                        for cell in cells do currentTableCellRun.Add(cell)
                                    | _ ->
                                        let rows = rowsFromRowGroup child
                                        if rows.IsEmpty then
                                            flushInlineRun ()
                                            flushTableCellRun ()
                                            flushRunInsAsBlocks ()
                                            flushTableRowRun ()
                                            groups.Add(Choice2Of4 child)
                                        else
                                            flushRunInsAsBlocks ()
                                            flushInlineRun ()
                                            flushTableCellRun ()
                                            for row in rows do currentTableRowRun.Add(row)
                                elif child.style.Display = RunIn then
                                    flushInlineRun ()
                                    flushTableCellRun ()
                                    flushTableRowRun ()
                                    pendingRunIns.Add(child)
                                elif isInlineLevel child then
                                    flushRunInsAsBlocks ()
                                    flushTableCellRun ()
                                    flushTableRowRun ()
                                    currentInlineRun.Add(child)
                                else
                                    flushInlineRun ()
                                    flushTableCellRun ()
                                    flushTableRowRun ()
                                    if pendingRunIns.Count > 0 && canReceiveRunIn child then
                                        let merged = prependRunInsToBlock (pendingRunIns |> List.ofSeq) child
                                        pendingRunIns.Clear()
                                        groups.Add(Choice2Of4 merged)
                                    else
                                        flushRunInsAsBlocks ()
                                        groups.Add(Choice2Of4 child)
                            flushInlineRun ()
                            flushTableCellRun ()
                            flushTableRowRun ()
                            flushRunInsAsBlocks ()
                            groups |> List.ofSeq

                        let mutable groupIdx = 0
                        for group in groupedChildren do
                          match group with
                          | Choice1Of4 inlineChildren ->
                            // Anonymous inline formatting context for consecutive inline children
                            let flatChildren = flattenInlineContent inlineChildren
                            let textAlign = parseTextAlignDir style.TextAlign (style.Direction = Some "rtl")
                            let zeroPad = { BoxModel.Sides.Top = 0.0; Right = 0.0; Bottom = 0.0; Left = 0.0 }
                            let prevY = y
                            let (anonWidth, anonHeight, anonItems) =
                                let textAlignLast = TextLayout.parseTextAlignLastDir style.TextAlignLast (style.Direction = Some "rtl")
                                layoutInlineRunWithBlocks flatChildren childAvailWidth zeroPad textAlign textAlignLast
                            // Position inline items at current Y
                            for item in anonItems do
                                let positioned = { item with x = item.x + inset.Left; y = item.y + y }
                                positionedItems.Add(positioned)
                            y <- y + anonHeight
                            maxWidth <- max maxWidth anonWidth
                            isFirstChild <- false
                            groupIdx <- groupIdx + 1
                          | Choice3Of4 (tableCells, tableColumns) ->
                            // CSS Tables anonymous object fixup, narrow block-flow slice:
                            // consecutive table-cell boxes without an explicit table/table-row
                            // parent generate an anonymous row instead of stacking vertically.
                            let columnHints = tableColumnWidthHints tableColumns
                            let rowY = y
                            let mutable rowX = inset.Left
                            let mutable rowHeight = 0.0
                            let mutable rowWidth = 0.0
                            for cellIndex, cell in tableCells |> List.indexed do
                                let columnHint =
                                    if cellIndex < columnHints.Length then columnHints.[cellIndex]
                                    else None
                                let cellWidth =
                                    columnHint
                                    |> Option.defaultValue cell.width
                                    |> max cell.width
                                let positioned = { cell with x = rowX; y = rowY; width = cellWidth }
                                positionedItems.Add(positioned)
                                rowX <- rowX + cellWidth
                                rowWidth <- rowWidth + cellWidth
                                rowHeight <- max rowHeight cell.height
                            y <- y + rowHeight
                            maxWidth <- max maxWidth rowWidth
                            prevMarginBottom <- 0.0
                            isFirstChild <- false
                            groupIdx <- groupIdx + 1
                          | Choice4Of4 (tableRows, tableColumns) ->
                            // CSS Tables anonymous object fixup, narrow block-flow slice:
                            // consecutive table-row boxes without an explicit table parent share
                            // column widths instead of laying out each row independently.
                            let columnHints = tableColumnWidthHints tableColumns
                            let numCols =
                                max
                                    (tableRows
                                     |> List.map (fun row -> row.children.Length)
                                     |> List.fold max 0)
                                    columnHints.Length
                            let columnWidths = Array.zeroCreate numCols
                            columnHints
                            |> List.iteri (fun i hint ->
                                match hint with
                                | Some w -> columnWidths.[i] <- max columnWidths.[i] w
                                | None -> ())
                            for row in tableRows do
                                row.children
                                |> List.iteri (fun i cell -> columnWidths.[i] <- max columnWidths.[i] cell.width)
                            let tableWidth = columnWidths |> Array.sum
                            let mutable rowY = y
                            for row in tableRows do
                                let rowHeight =
                                    row.children
                                    |> List.map (fun cell -> cell.height)
                                    |> List.fold max row.height
                                let mutable cellX = 0.0
                                let alignedChildren =
                                    row.children
                                    |> List.mapi (fun i cell ->
                                        let w = columnWidths.[i]
                                        let positioned = { cell with x = cellX; y = 0.0; width = w; height = rowHeight }
                                        cellX <- cellX + w
                                        positioned)
                                positionedItems.Add({ row with x = inset.Left; y = rowY; width = tableWidth; height = rowHeight; children = alignedChildren })
                                rowY <- rowY + rowHeight
                            y <- rowY
                            maxWidth <- max maxWidth tableWidth
                            prevMarginBottom <- 0.0
                            isFirstChild <- false
                            groupIdx <- groupIdx + 1
                          | Choice2Of4 childBox ->
                            groupIdx <- groupIdx + 1

                            // Skip whitespace-only text nodes in block formatting context
                            if isWhitespaceOnly childBox then () else

                            let childMargin = childBox.style.BoxModel.Margin

                            // Handle clear property
                            match childBox.style.Clear with
                            | ClearLeft -> y <- max y leftFloatMaxY
                            | ClearRight -> y <- max y rightFloatMaxY
                            | ClearBoth -> y <- max y (max leftFloatMaxY rightFloatMaxY)
                            | ClearNone -> ()

                            // Absolute/fixed elements are out-of-flow: don't advance y, but
                            // record the static position (where they would have gone in flow)
                            // so positionAbsoluteElements can fall back to it when no offset is set.
                            if childBox.style.Position = Absolute || childBox.style.Position = Fixed then
                                let staticPositioned = { childBox with x = inset.Left; y = y }
                                positionedItems.Add(staticPositioned)
                            else

                            // Handle floats
                            match childBox.style.Float with
                            | FloatLeft | FloatRight as side ->
                                let outerW = childBox.width + childMargin.Left + childMargin.Right
                                let mutable floatY = y + childMargin.Top
                                let mutable leftW = 0.0
                                let mutable rightW = 0.0
                                let mutable placing = true
                                let mutable guard = 0
                                while placing && guard <= floatExclusions.Count do
                                    guard <- guard + 1
                                    leftW <- 0.0
                                    rightW <- 0.0
                                    let mutable minNextBottom = System.Double.MaxValue
                                    for f in floatExclusions do
                                        if f.Bottom > floatY then
                                            if f.Side = FloatLeft then leftW <- leftW + f.Width
                                            elif f.Side = FloatRight then rightW <- rightW + f.Width
                                            if f.Bottom < minNextBottom then minNextBottom <- f.Bottom
                                    if childAvailWidth < 50000.0 && (leftW > 0.0 || rightW > 0.0) && leftW + rightW + outerW > childAvailWidth + 0.5 && minNextBottom < System.Double.MaxValue && minNextBottom > floatY then
                                        floatY <- minNextBottom
                                    else
                                        placing <- false
                                let floatX =
                                    if side = FloatLeft then inset.Left + leftW + childMargin.Left
                                    else max inset.Left (inset.Left + childAvailWidth - rightW - childMargin.Right - childBox.width)
                                let positioned = { childBox with x = floatX; y = floatY }
                                positionedItems.Add(positioned)
                                let floatBottom = floatY + childBox.height + childMargin.Bottom
                                if side = FloatLeft then leftFloatMaxY <- max leftFloatMaxY floatBottom
                                else rightFloatMaxY <- max rightFloatMaxY floatBottom
                                floatExclusions.Add({
                                    Side = side
                                    Top = floatY - childMargin.Top
                                    Bottom = floatBottom
                                    Width = outerW
                                })
                                maxWidth <- max maxWidth (leftW + rightW + outerW)
                                // Don't update prevMarginBottom - floats don't participate in margin collapse
                            | FloatNone ->
                                // Normal block element with margin collapse
                                // Check if parent can collapse margins with first/last child
                                // The root element's margins never collapse with its children
                                // (CSS 2.1 §8.3.1): the child's margin stays inside it. Collapsing it
                                // out onto the root lost it (the viewport places the root at 0), so
                                // body > first-child margin-top vanished.
                                let isRootElement = ancestors.IsEmpty && siblingCtx.IsNone
                                let parentCollapsesTop =
                                    not (isRootElement || blockifyAsFlexGridItem) && canCollapseTopMargin padding border style
                                let childSelfCollapses = canSelfCollapseEmptyBlockMargins childBox
                                let childTopMargin =
                                    if childSelfCollapses then collapseMargins childMargin.Top childMargin.Bottom
                                    else childMargin.Top
                                let childBottomMargin =
                                    if childSelfCollapses then 0.0
                                    else childMargin.Bottom

                                // Margin collapse (handles negative margins, not just max).
                                let collapsedMargin =
                                    if isFirstChild && parentCollapsesTop then
                                        // The first child's top margin collapses with the parent's
                                        // and transfers OUT onto the parent's own outer top margin,
                                        // so the parent positions by max(own, child) — not 0.
                                        outerMarginTop <- collapseMargins outerMarginTop childTopMargin
                                        0.0
                                    elif isFirstChild then
                                        childTopMargin  // First child but parent has padding/border
                                    else
                                        collapseMargins prevMarginBottom childTopMargin  // Collapse with previous sibling

                                // Subtract the previous margin (already added) and add collapsed margin
                                let effectiveTopMargin =
                                    if isFirstChild then collapsedMargin
                                    else collapsedMargin - prevMarginBottom

                                y <- y + effectiveTopMargin

                                // Apply relative/sticky positioning offset
                                let (xOffset, yOffset) =
                                    match childBox.style.Position with
                                    | Relative ->  // sticky handled below (natural pos at rest)
                                        let left = childBox.style.Left |> Option.defaultValue 0.0
                                        let top = childBox.style.Top |> Option.defaultValue 0.0
                                        (left, top)
                                    | _ -> (0.0, 0.0)

                                // Handle margin: auto for horizontal centering
                                // Use ownWidth (element's content width) for centering calculations
                                let hasExplicitWidth = childBox.style.Width.IsSome || childBox.style.BoxModel.MaxWidth.IsSome
                                let xPos =
                                    if childBox.style.BoxModel.MarginLeftAuto && childBox.style.BoxModel.MarginRightAuto &&
                                       hasExplicitWidth && ownWidth < 50000.0 && childBox.width < ownWidth then
                                        // Center the element
                                        inset.Left + (ownWidth - childBox.width) / 2.0 + xOffset
                                    elif childBox.style.BoxModel.MarginLeftAuto && not childBox.style.BoxModel.MarginRightAuto &&
                                         hasExplicitWidth && ownWidth < 50000.0 && childBox.width < ownWidth then
                                        // margin-left: auto pushes element to the right
                                        inset.Left + (ownWidth - childBox.width - childMargin.Right) + xOffset
                                    else
                                        inset.Left + childMargin.Left + xOffset

                                let positioned = { childBox with x = xPos; y = y + yOffset }

                                // Check if this block child overlaps with active floats
                                // If so, re-layout its inline content to wrap around the floats
                                let activeFloats =
                                    floatExclusions |> Seq.filter (fun f ->
                                        f.Bottom > positioned.y && f.Top < positioned.y + childBox.height)
                                    |> List.ofSeq

                                let finalChild =
                                    if not activeFloats.IsEmpty && createsBFC childBox.style
                                       && hasOnlyInlineChildren (childBox.children |> List.filter (fun c -> not (isWhitespaceOnly c))) && not childBox.children.IsEmpty then
                                        // CSS 2.1 §9.5: a block formatting context next to a float does NOT
                                        // overlap it — its border box shortens and shifts into the band beside
                                        // the float (the classic "media object" / float + overflow:hidden column).
                                        let (bandWidth, leftOff) = availableWidthWithFloats activeFloats ownWidth
                                        let childInset : BoxModel.Sides<float> =
                                            { Top = childBox.style.BoxModel.Padding.Top + childBox.style.BoxModel.Border.Top.Width
                                              Right = childBox.style.BoxModel.Padding.Right + childBox.style.BoxModel.Border.Right.Width
                                              Bottom = childBox.style.BoxModel.Padding.Bottom + childBox.style.BoxModel.Border.Bottom.Width
                                              Left = childBox.style.BoxModel.Padding.Left + childBox.style.BoxModel.Border.Left.Width }
                                        // Auto-width shrinks to the band; an explicit width is respected.
                                        let newOuterWidth =
                                            match childBox.style.Width with
                                            | Some _ -> childBox.width
                                            | None -> max 0.0 (bandWidth - childMargin.Left - childMargin.Right)
                                        let newContentWidth = max 0.0 (newOuterWidth - childInset.Left - childInset.Right)
                                        let textAlign = parseTextAlignDir childBox.style.TextAlign (childBox.style.Direction = Some "rtl")
                                        let textAlignLast = TextLayout.parseTextAlignLastDir childBox.style.TextAlignLast (childBox.style.Direction = Some "rtl")
                                        let flatChildren = flattenInlineContent childBox.children
                                        let remeasured =
                                            flatChildren |> List.map (fun c ->
                                                if c.tag = "text" then
                                                    remeasureTextBox c newContentWidth
                                                else c)
                                        // No float exclusions: the whole BFC box lives in the band.
                                        let (_, newHeight, newItems) =
                                            layoutInlineFormattingContextWithLast remeasured newContentWidth childInset textAlign textAlignLast
                                        { childBox with
                                            x = inset.Left + leftOff + childMargin.Left + xOffset
                                            y = y + yOffset
                                            width = newOuterWidth
                                            height = newHeight + childInset.Top + childInset.Bottom
                                            children = newItems }
                                    elif not activeFloats.IsEmpty && hasOnlyInlineChildren (childBox.children |> List.filter (fun c -> not (isWhitespaceOnly c))) && not childBox.children.IsEmpty then
                                        // Translate float exclusions to child's coordinate space
                                        let translatedFloats =
                                            activeFloats |> List.map (fun f ->
                                                { f with Top = f.Top - positioned.y; Bottom = f.Bottom - positioned.y })

                                        let childPadding = childBox.style.BoxModel.Padding
                                        let childBorder = childBox.style.BoxModel.Border
                                        let childInset : BoxModel.Sides<float> = {
                                            Top = childPadding.Top + childBorder.Top.Width
                                            Right = childPadding.Right + childBorder.Right.Width
                                            Bottom = childPadding.Bottom + childBorder.Bottom.Width
                                            Left = childPadding.Left + childBorder.Left.Width
                                        }
                                        let childContentWidth = childBox.width - childInset.Left - childInset.Right
                                        let textAlign = parseTextAlignDir childBox.style.TextAlign (childBox.style.Direction = Some "rtl")
                                        let textAlignLast = TextLayout.parseTextAlignLastDir childBox.style.TextAlignLast (childBox.style.Direction = Some "rtl")

                                        // Flatten and re-measure text nodes with float-narrowed width so wrapping works
                                        let flatChildren = flattenInlineContent childBox.children
                                        let (minWidth, _) = availableWidthWithFloats translatedFloats childContentWidth
                                        let remeasuredChildren =
                                            flatChildren |> List.map (fun c ->
                                                if c.tag = "text" then
                                                    remeasureTextBox c (max 0.0 minWidth)
                                                else c)

                                        let (_, newHeight, newItems) =
                                            layoutInlineFormattingContextWithFloatsAndLast
                                                remeasuredChildren childContentWidth childInset textAlign textAlignLast
                                                translatedFloats

                                        { positioned with height = newHeight; children = newItems }
                                    else
                                        positioned

                                positionedItems.Add(finalChild)

                                y <- y + finalChild.height
                                if childSelfCollapses && isFirstChild && parentCollapsesTop then
                                    // Empty self-collapsing leading child already collapsed its margins into
                                    // outerMarginTop; keep y unchanged and keep isFirstChild = true so the next
                                    // sibling also collapses with the parent's top margin (CSS 2.1 §8.3.1).
                                    prevMarginBottom <- 0.0
                                else
                                    let pendingBottomMargin =
                                        if childSelfCollapses then collapsedMargin
                                        else childBottomMargin
                                    prevMarginBottom <- pendingBottomMargin
                                    y <- y + (if childSelfCollapses then 0.0 else pendingBottomMargin)
                                    isFirstChild <- false
                                maxWidth <- max maxWidth (childBox.width + childMargin.Left + childMargin.Right)

                        // Handle bottom margin collapse: if parent can collapse with last child,
                        // remove the last child's bottom margin from container height. This must
                        // transfer both positive and negative margins out; leaving a negative
                        // bottom margin inside the height makes following siblings overlap too far.
                        let parentCollapsesBottom =
                            not (blockifyAsFlexGridItem || (ancestors.IsEmpty && siblingCtx.IsNone)) && canCollapseBottomMargin padding border style
                        let adjustedY =
                            if parentCollapsesBottom then
                                y - prevMarginBottom  // Last child's margin collapses with parent
                            else
                                y
                        // The last child's bottom margin collapses with the parent's and transfers
                        // OUT onto the parent's outer bottom margin (it was removed from height above).
                        if parentCollapsesBottom then
                            outerMarginBottom <- collapseMargins style.BoxModel.Margin.Bottom prevMarginBottom

                        if childAvailWidth >= 50000.0 then
                            for i in 0 .. positionedItems.Count - 1 do
                                let item = positionedItems.[i]
                                if item.style.Float = FloatRight && item.style.Position <> Absolute && item.style.Position <> Fixed && item.x > inset.Left + maxWidth then
                                    let shifted = max inset.Left (item.x - (childAvailWidth - maxWidth))
                                    positionedItems.[i] <- { item with x = shifted }

                        // Container height must encompass floats
                        let finalHeight = max adjustedY (max leftFloatMaxY rightFloatMaxY)
                        let cWidth = maxWidth + inset.Left + inset.Right
                        let cHeight = finalHeight + inset.Bottom

                        (cWidth, cHeight, positionedItems |> List.ofSeq)

            let contentWidth = contentWidth + scrollbarGutterReserve

            let parseAttrFloat (name: string) : float option =
                attrs.TryFind name |> Option.bind (fun s ->
                    let s = s.TrimEnd('p', 'x', 'e', 'm', '%')
                    try Some (float s) with _ -> None)

            let horizontalEdges = padding.Left + padding.Right + borderH
            let verticalEdges = padding.Top + padding.Bottom + borderV
            let declaredRatioWidth h rw rh =
                if style.BoxModel.BoxSizing = ContentBox then h * rw / rh + horizontalEdges
                else max horizontalEdges (h * rw / rh)
            let contentHeightFromCss h =
                if style.BoxModel.BoxSizing = ContentBox then h else max 0.0 (h - verticalEdges)
            let svgNaturalWidth, svgNaturalHeight =
                if tag = "svg" && (style.Width.IsNone || style.Height.IsNone) then
                    let dimension name =
                        attrs.TryFind name
                        |> Option.bind (fun value -> Units.resolveWithPercentageBase None childCtx (CssParser.parseValue value))
                    dimension "width", dimension "height"
                else None, None
            let svgNaturalRatio () =
                match svgNaturalWidth, svgNaturalHeight with
                | Some w, Some h when w > 0.0 && h > 0.0 -> Some (w, h)
                | _ ->
                    match attrs.TryFind "viewBox" |> Option.bind Browser.Svg.parseViewBox with
                    | Some vb when vb.Width > 0.0 && vb.Height > 0.0 -> Some (vb.Width, vb.Height)
                    | _ -> None
            let videoWidth, videoHeight =
                if tag = "video" then parseAttrFloat "width", parseAttrFloat "height"
                else None, None
            let videoAutoWidth = assignedWidthReference.IsNone && style.Width.IsNone && videoWidth.IsNone
            let videoAutoHeight = assignedHeight.IsNone && style.Height.IsNone && videoHeight.IsNone
            let videoSize =
                if tag <> "video" || not (videoAutoWidth || videoAutoHeight) then None
                else
                    match ResourceStore.videoSize node.id with
                    | Some _ as size -> size
                    | None ->
                        match attrs.TryFind "poster" with
                        | Some url when url <> "" ->
                            let size = ResourceStore.imageSizeForLayout url node
                            if size.IsNone && ResourceStore.needsIntrinsicDirtyRetry node then
                                recordImageAwaitingSize node url
                            size
                        | _ -> None

            // Calculate final width based on box-sizing
            // SVG, iframe, and input elements get intrinsic size from width/height attributes
            let rawWidth =
                if assignedWidthReference.IsSome then availWidth
                elif tag = "input" then
                    let inputType = attrs.TryFind "type" |> Option.defaultValue "text" |> fun t -> t.ToLowerInvariant()
                    match style.Width with
                    | Some w ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None ->
                        if inputType = "checkbox" || inputType = "radio" then
                            16.0 + padding.Left + padding.Right + borderH
                        elif inputType = "submit" || inputType = "button" || inputType = "reset" then
                            let label = attrs.TryFind "value" |> Option.defaultValue (if inputType = "reset" then "Reset" elif inputType = "submit" then "Submit" else "")
                            let textW = Browser.TextMetrics.measureTextForStyle style label
                            textW + 16.0 + padding.Left + padding.Right + borderH
                        elif inputType = "color" then
                            50.0 + padding.Left + padding.Right + borderH
                        elif inputType = "range" then
                            129.0 + padding.Left + padding.Right + borderH
                        elif inputType = "file" then
                            // The "Browse…" button and the status text beside it (Paint draws both).
                            let buttonW = Browser.TextMetrics.measureTextForStyle style "Browse\u2026" + 16.0
                            let statusW = Browser.TextMetrics.measureTextForStyle style "No files selected."
                            buttonW + 6.0 + statusW + padding.Left + padding.Right + borderH
                        elif inputType = "image" then
                            match parseAttrFloat "width" with
                            | Some w -> w + padding.Left + padding.Right + borderH
                            | None ->
                                let alt = attrs.TryFind "alt" |> Option.defaultValue ""
                                Browser.TextMetrics.measureTextForStyle style alt + 8.0 + padding.Left + padding.Right + borderH
                        else
                            // Default intrinsic width for text/password/etc: ~173px
                            173.0 + padding.Left + padding.Right + borderH
                elif tag = "button" then
                    match style.Width with
                    | Some w ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None -> contentWidth
                elif tag = "textarea" then
                    match style.Width with
                    | Some w ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None ->
                        let cols = attrs.TryFind "cols" |> Option.bind (fun s -> try Some (float s) with _ -> None) |> Option.defaultValue 20.0
                        let charW = Browser.TextMetrics.measureTextForStyle style "m"
                        cols * charW + padding.Left + padding.Right + borderH
                elif tag = "select" then
                    match style.Width with
                    | Some w ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None ->
                        173.0 + padding.Left + padding.Right + borderH
                elif tag = "svg" then
                    // SVG dimensions are presentation hints, but still supply intrinsic
                    // dimensions when the winning CSS requests auto sizing.
                    match style.Width with
                    | Some w ->
                        if style.BoxModel.BoxSizing = ContentBox then w + horizontalEdges else w
                    | None ->
                        match style.Height, style.AspectRatio with
                        | Some h, Some (rw, rh) -> declaredRatioWidth h rw rh
                        | cssHeight, _ ->
                            let givenHeight = cssHeight |> Option.map contentHeightFromCss |> Option.orElse svgNaturalHeight
                            let contentWidth =
                                match givenHeight with
                                | Some h ->
                                    match svgNaturalRatio () with
                                    | Some (rw, rh) -> h * rw / rh
                                    | None -> svgNaturalWidth |> Option.defaultValue 300.0
                                | None ->
                                    match svgNaturalWidth with
                                    | Some w -> w
                                    // A viewBox supplies a ratio, not a natural size.
                                    // Fit the definite containing width, as for an
                                    // outer SVG in a fixed-width icon wrapper.
                                    | None when ownWidth < 50000.0 && (svgNaturalRatio ()).IsSome -> ownWidth
                                    | None -> 300.0
                            contentWidth + horizontalEdges
                elif tag = "iframe" then
                    // HTML5 spec default for iframe: 300x150
                    // Check CSS width first, then attribute, then default
                    match style.Width with
                    | Some w ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None ->
                        let attrWidth = parseAttrFloat "width" |> Option.defaultValue 300.0
                        attrWidth + padding.Left + padding.Right + borderH
                elif tag = "img" then
                    // HTML5 spec: replaced element with intrinsic size from attributes
                    match style.Width, style.Height, style.AspectRatio with
                    | Some w, _, _ ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None, Some h, Some (rw, rh) -> declaredRatioWidth h rw rh
                    | None, _, _ ->
                        // Check for percentage width (e.g., width="100%")
                        match attrs.TryFind "width" with
                        | Some s when s.TrimEnd().EndsWith("%") ->
                            match System.Double.TryParse(s.TrimEnd().TrimEnd('%')) with
                            | true, pct -> (pct / 100.0) * availWidth
                            | _ -> 300.0 + padding.Left + padding.Right + borderH
                        | _ ->
                            // No width given: the natural width, or a given height times the
                            // natural ratio (HTML, replaced elements). 300px is only for an image
                            // whose size is not known yet: docs.python.org's 16x16 SVG logo was
                            // drawn 300px wide.
                            let natural, hasExplicitSize =
                                match attrs.TryFind "src" with
                                | Some url ->
                                    // the natural size of an image chosen at density d is natural / d
                                    let density =
                                        match attrs.TryFind ImageSource.densityAttr with
                                        | Some t ->
                                            match System.Double.TryParse(t) with
                                            | (true, d) when d > 0.0 -> d
                                            | _ -> 1.0
                                        | None -> 1.0
                                    let size, hasExplicit = ResourceStore.imageSizeAndExplicitForLayout url node
                                    // Not arrived yet: lay the image out again when it does.
                                    if size.IsNone && ResourceStore.needsIntrinsicDirtyRetry node then
                                        recordImageAwaitingSize node url
                                    let scaled =
                                        size
                                        |> Option.map (fun (nw, nh) ->
                                            if density = 1.0 then (nw, nh)
                                            else (int (System.Math.Round(float nw / density)), int (System.Math.Round(float nh / density))))
                                    scaled, hasExplicit
                                | _ -> None, false
                            let givenHeight =
                                style.Height |> Option.map contentHeightFromCss |> Option.orElseWith (fun () -> parseAttrFloat "height")
                            let attrWidth =
                                match style.Height, givenHeight with
                                | Some _, Some h ->
                                    match natural with
                                    | Some (nw, nh) when nw > 0 && nh > 0 -> h * float nw / float nh
                                    | _ ->
                                        match parseAttrFloat "width", parseAttrFloat "height" with
                                        | Some aw, Some ah when aw > 0.0 && ah > 0.0 -> h * aw / ah
                                        | _ -> parseAttrFloat "width" |> Option.defaultValue 300.0
                                | _ ->
                                    match parseAttrFloat "width" with
                                    | Some w -> w
                                    | None ->
                                        match natural, hasExplicitSize, givenHeight with
                                        | Some (nw, nh), _, Some h when nw > 0 && nh > 0 -> h * float nw / float nh
                                        | Some (nw, _), true, None when nw > 0 -> float nw
                                        | Some (nw, nh), false, None when nw > 0 && nh > 0 ->
                                            if ownWidth < 50000.0 then ownWidth else 300.0
                                        | _ -> 300.0
                            attrWidth + padding.Left + padding.Right + borderH
                elif tag = "math" then
                    match style.Width with
                    | Some w ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None ->
                        let (mw, _) = Browser.MathLayout.measure node style
                        mw + padding.Left + padding.Right + borderH
                elif tag = "video" then
                    match style.Width, videoWidth with
                    | Some w, _ -> if style.BoxModel.BoxSizing = ContentBox then w + horizontalEdges else w
                    | None, Some w -> w + horizontalEdges
                    | _ ->
                        let givenHeight =
                            match assignedHeight with ValueSome h -> Some (max 0.0 (h - verticalEdges)) | ValueNone -> None
                        let givenHeight = givenHeight |> Option.orElseWith (fun () -> style.Height |> Option.map contentHeightFromCss)
                        let givenHeight = givenHeight |> Option.orElse videoHeight
                        match style.Height, style.AspectRatio with
                        | Some h, Some (rw, rh) -> declaredRatioWidth h rw rh
                        | _ ->
                            let naturalWidth =
                                match videoSize, givenHeight with
                                | Some (w, h), Some usedHeight when h > 0 -> usedHeight * float w / float h
                                | Some (w, _), _ -> float w
                                | _ -> 300.0
                            naturalWidth + horizontalEdges
                elif tag = "canvas" then
                    match style.Width with
                    | Some w ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None ->
                        let attrWidth = float (MutableDom.parseHtmlNonNegativeInt 300L (Map.tryFind "width" attrs))
                        attrWidth + padding.Left + padding.Right + borderH
                else
                    match style.Width with
                    | Some w ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None ->
                        // Block elements fill available width; other displays shrink-to-fit
                        // Exceptions that use shrink-to-fit:
                        // 1. availWidth is very large (e.g., from flex parent wanting intrinsic size)
                        // 2. Element is absolutely or fixed positioned (taken out of flow)
                        // 3. Element is floated (floats always shrink-to-fit)
                        let shrinkToFitMode = availWidth > 50000.0
                        let isOutOfFlow = style.Position = Absolute || style.Position = Fixed
                        let isFloated = style.Float <> FloatNone
                        match style.WidthKeyword with
                        // Intrinsic sizing (CSS Sizing 3). contentWidth is the content measured at
                        // the available width, so this is exact for non-wrapping content and an
                        // approximation otherwise (true max/min-content need an unconstrained relayout).
                        | Some Style.MaxContent | Some Style.MinContent -> contentWidth
                        | Some Style.FitContent -> min contentWidth availWidth
                        | None ->
                            match style.Display with
                            | Block when not shrinkToFitMode && not isOutOfFlow && not isFloated ->
                                availWidth - margin.Left - margin.Right
                            | _ -> min contentWidth availWidth

            // Apply min/max width constraints
            let width =
                let availBox = if availWidth < 50000.0 then max 0.0 (availWidth - margin.Left - margin.Right) else contentWidth
                let minW =
                    match style.BoxModel.MinWidth, style.MinWidthKeyword with
                    | Some w, _ ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None, Some Style.MaxContent -> contentWidth
                    | None, Some (Style.FitContent | Style.MinContent) -> min contentWidth availBox
                    | None, None -> 0.0
                let maxW =
                    match style.BoxModel.MaxWidth, style.MaxWidthKeyword with
                    | Some w, _ ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> w + padding.Left + padding.Right + borderH
                        | BorderBox -> w
                    | None, Some Style.MaxContent -> contentWidth
                    | None, Some (Style.FitContent | Style.MinContent) -> min contentWidth availBox
                    | None, None -> System.Double.MaxValue
                // max(minW, min(maxW, w)) — min-width wins when min > max (CSS 2.1 §10.4)
                rawWidth |> min maxW |> max minW

            // A shrink-to-fit box (inline-block, float, absolutely positioned) lays its content out
            // with no width limit, then takes min(max-content, available). When that clamps it, its
            // inline content wraps at the box's width: lay the lines out again there. MDN's contents
            // links (inline-block, one line each) ran past the 240px column and were clipped.
            let (positionedBoxes, contentHeight) =
                let contentBoxWidth = width - padding.Left - padding.Right - borderH
                let clamped =
                    childAvailWidth >= 50000.0 && availWidth < 50000.0 && style.Width.IsNone
                    && style.Display <> Inline && contentWidth > width + 0.5 && contentBoxWidth > 0.0
                if clamped && not positionedBoxes.IsEmpty && hasOnlyInlineChildren positionedBoxes then
                    let textAlign = parseTextAlignDir style.TextAlign (style.Direction = Some "rtl")
                    let textAlignLast = TextLayout.parseTextAlignLastDir style.TextAlignLast (style.Direction = Some "rtl")
                    let (_, relaidHeight, relaid) =
                        layoutInlineFormattingContextWithLast (flattenInlineContent positionedBoxes) contentBoxWidth inset textAlign textAlignLast
                    (relaid, relaidHeight)
                else (positionedBoxes, contentHeight)
            let positionedBoxes =
                match style.ScrollbarGutter with
                | Some (Style.ScrollbarGutterStable true) when scrollbarGutterReserve > 0.0 ->
                    let leftGutter = scrollbarGutterReserve / 2.0
                    positionedBoxes |> List.map (fun child -> { child with x = child.x + leftGutter })
                | _ -> positionedBoxes

            // Calculate final height based on box-sizing and aspect-ratio
            // SVG, iframe, and input elements get intrinsic size from width/height attributes
            let rawHeight =
                if assignedHeight.IsSome then assignedHeight.Value
                elif tag = "input" then
                    let inputType = attrs.TryFind "type" |> Option.defaultValue "text" |> fun t -> t.ToLowerInvariant()
                    match style.Height with
                    | Some h ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> h + padding.Top + padding.Bottom + borderV
                        | BorderBox -> h
                    | None ->
                        if inputType = "checkbox" || inputType = "radio" || inputType = "range" then
                            16.0 + padding.Top + padding.Bottom + borderV
                        elif inputType = "image" && (parseAttrFloat "height").IsSome then
                            (parseAttrFloat "height").Value + padding.Top + padding.Bottom + borderV
                        else
                            let inputHeight =
                                match style.LineHeight with
                                | Some lh when lh > 0.0 -> style.FontSize * lh
                                | _ -> System.Math.Round(style.FontSize * 1.15)
                            inputHeight + padding.Top + padding.Bottom + borderV
                elif tag = "button" then
                    match style.Height with
                    | Some h ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> h + padding.Top + padding.Bottom + borderV
                        | BorderBox -> h
                    | None ->
                        match style.AspectRatio with
                        | Some (ratioW, ratioH) when ratioW > 0.0 ->
                            match style.BoxModel.BoxSizing with
                            | BorderBox -> width * ratioH / ratioW
                            | ContentBox ->
                                let contentW = width - padding.Left - padding.Right - borderH
                                (contentW * ratioH / ratioW) + padding.Top + padding.Bottom + borderV
                        | _ -> contentHeight
                elif tag = "textarea" then
                    match style.Height with
                    | Some h ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> h + padding.Top + padding.Bottom + borderV
                        | BorderBox -> h
                    | None ->
                        let rows = attrs.TryFind "rows" |> Option.bind (fun s -> try Some (float s) with _ -> None) |> Option.defaultValue 2.0
                        let lineH = style.FontSize * 1.5
                        rows * lineH + 4.0 + padding.Top + padding.Bottom + borderV
                elif tag = "select" then
                    match style.Height with
                    | Some h ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> h + padding.Top + padding.Bottom + borderV
                        | BorderBox -> h
                    | None ->
                        if isListBoxSelect attrs then
                            // A list box shows its display size in rows (HTML §15.5.15: 4 when multiple).
                            let rows = match listBoxSize attrs with Some n -> n | None -> 4
                            float rows * listBoxRowHeight style.FontSize + 4.0 + padding.Top + padding.Bottom + borderV
                        else
                            let selectHeight = style.FontSize * 1.5 + 4.0
                            selectHeight + padding.Top + padding.Bottom + borderV
                elif tag = "svg" then
                    match style.Height with
                    | Some h ->
                        if style.BoxModel.BoxSizing = ContentBox then h + verticalEdges else h
                    | None ->
                        let contentWidth = max 0.0 (width - horizontalEdges)
                        match style.AspectRatio with
                        | Some (rw, rh) ->
                            if style.BoxModel.BoxSizing = ContentBox then contentWidth * rh / rw + verticalEdges
                            else max verticalEdges (width * rh / rw)
                        | None ->
                            let contentHeight =
                                match svgNaturalRatio () with
                                | Some (rw, rh) -> contentWidth * rh / rw
                                | None -> svgNaturalHeight |> Option.defaultValue 150.0
                            contentHeight + verticalEdges
                elif tag = "iframe" then
                    // HTML5 spec default for iframe: 300x150
                    // Check CSS height first, then attribute, then default
                    match style.Height with
                    | Some h ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> h + padding.Top + padding.Bottom + borderV
                        | BorderBox -> h
                    | None ->
                        let attrHeight = parseAttrFloat "height" |> Option.defaultValue 150.0
                        attrHeight + padding.Top + padding.Bottom + borderV
                elif tag = "img" then
                    // HTML5 spec: replaced element with intrinsic size from attributes
                    match style.Height, style.AspectRatio with
                    | Some h, _ ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> h + padding.Top + padding.Bottom + borderV
                        | BorderBox -> h
                    | None, Some (rw, rh) when rw > 0.0 && rh > 0.0 ->
                        // A declared ratio uses the box selected by box-sizing;
                        // the natural ratio below always sizes the content box.
                        match style.BoxModel.BoxSizing with
                        | BorderBox -> max (padding.Top + padding.Bottom + borderV) (width * rh / rw)
                        | ContentBox ->
                            let contentW = width - padding.Left - padding.Right - borderH
                            contentW * rh / rw + padding.Top + padding.Bottom + borderV
                    | None, _ ->
                        // height:auto — derive the height from the aspect ratio applied
                        // to the *used* width, NOT from the raw height attribute. The
                        // width/height attributes only establish the intrinsic ratio;
                        // using the height attribute as the used height stretches the
                        // image whenever CSS constrains the width (e.g. a square photo
                        // with width:min(300px,100%) and height:auto). Ratio source:
                        // the width+height attributes when both are present, else the
                        // decoded bitmap's intrinsic size.
                        let contentW = width - padding.Left - padding.Right - borderH
                        let ratio =
                            match parseAttrFloat "width", parseAttrFloat "height" with
                            | Some aw, Some ah when aw > 0.0 && ah > 0.0 -> Some (aw, ah)
                            | _ ->
                                match attrs.TryFind "src" with
                                | Some url ->
                                    let intrinsic = ResourceStore.imageSizeForLayout url node
                                    match intrinsic with
                                    | Some (imgW, imgH) when imgW > 0 && imgH > 0 -> Some (float imgW, float imgH)
                                    | _ ->
                                        if ResourceStore.needsIntrinsicDirtyRetry node then
                                            recordImageAwaitingSize node url
                                        None
                                | _ -> None
                        let contentH =
                            match ratio with
                            | Some (rw, rh) -> contentW * rh / rw
                            | None -> parseAttrFloat "height" |> Option.defaultValue (parseAttrFloat "width" |> Option.defaultValue 150.0)
                        contentH + padding.Top + padding.Bottom + borderV
                elif tag = "math" then
                    match style.Height with
                    | Some h ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> h + padding.Top + padding.Bottom + borderV
                        | BorderBox -> h
                    | None ->
                        let (_, mh) = Browser.MathLayout.measure node style
                        mh + padding.Top + padding.Bottom + borderV
                elif tag = "video" then
                    match style.Height, videoHeight, style.AspectRatio with
                    | Some h, _, _ -> if style.BoxModel.BoxSizing = ContentBox then h + verticalEdges else h
                    | None, Some h, _ -> h + verticalEdges
                    | None, None, Some (rw, rh) ->
                        if style.BoxModel.BoxSizing = ContentBox then max 0.0 (width - horizontalEdges) * rh / rw + verticalEdges
                        else max verticalEdges (width * rh / rw)
                    | _ ->
                        let contentHeight =
                            match videoSize with
                            | Some (w, h) when w > 0 -> max 0.0 (width - horizontalEdges) * float h / float w
                            | _ -> 150.0
                        contentHeight + verticalEdges
                elif tag = "canvas" then
                    match style.Height with
                    | Some h ->
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> h + padding.Top + padding.Bottom + borderV
                        | BorderBox -> h
                    | None ->
                        let attrHeight = float (MutableDom.parseHtmlNonNegativeInt 150L (Map.tryFind "height" attrs))
                        attrHeight + padding.Top + padding.Bottom + borderV
                elif tag = "ruby" then
                    // Ruby needs extra height for annotation (furigana)
                    // Annotation is ~50% of base font size, plus some line height
                    let annotationHeight = style.FontSize * 0.5 * 1.2
                    let baseHeight = contentHeight
                    annotationHeight + baseHeight + padding.Top + padding.Bottom + borderV
                else
                    match style.Height with
                    | Some h ->
                        // Visible overflow contributes to scrollable extents, not the box's
                        // used height or the placement of normal-flow siblings.
                        match style.BoxModel.BoxSizing with
                        | ContentBox -> h + verticalEdges
                        | BorderBox -> h
                    | None ->
                        match style.HeightKeyword with
                        // Approximate intrinsic block sizes from the measured content height.
                        // True min-content needs a separate constrained relayout, matching the
                        // current width-keyword approximation.
                        | Some Style.MaxContent | Some Style.MinContent | Some Style.FitContent ->
                            contentHeight
                        | None ->
                            // If aspect-ratio is set and we have a width, calculate height from it
                            match style.AspectRatio with
                            | Some (ratioW, ratioH) when ratioW > 0.0 ->
                                let contentW = width - padding.Left - padding.Right - borderH
                                let computedH = contentW * ratioH / ratioW
                                computedH + padding.Top + padding.Bottom + borderV
                            | _ -> contentHeight

            // Apply min/max height constraints
            let height =
                match assignedHeight with
                | ValueSome h -> h
                | ValueNone ->
                    let minH = style.BoxModel.MinHeight |> Option.defaultValue 0.0
                    let maxH = style.BoxModel.MaxHeight |> Option.defaultValue System.Double.MaxValue
                    // max(minH, min(maxH, h)) — min-height wins when min > max (CSS 2.1 §10.4)
                    // A border-box size smaller than its edges floors the content box at zero.
                    max verticalEdges (rawHeight |> min maxH |> max minH)

            // A <button> centers its content vertically in a taller box (HTML §15.5.13: the
            // anonymous button content box), unless it lays its children out as flex or grid.
            let positionedBoxes =
                let centered =
                    tag = "button" && node.namespaceKind = Dom.HTML
                    && (match style.Display with
                        | Flex | InlineFlex | Grid | InlineGrid -> false
                        | _ -> true)
                if centered && height > contentHeight + 0.5 then
                    let shift = (height - contentHeight) / 2.0
                    positionedBoxes |> List.map (fun child ->
                        match child.style.Position with
                        | Absolute | Fixed -> child
                        | _ -> { child with y = child.y + shift })
                else positionedBoxes

            let positionedBoxes =
                if childAvailWidth >= 50000.0 && width < 50000.0 && (style.Display = InlineBlock || style.Float <> FloatNone) then
                    let finalContentW = max 0.0 (width - padding.Left - padding.Right - borderH)
                    if finalContentW > 0.0 then
                        positionedBoxes |> List.map (fun child ->
                            if child.style.Position = Absolute || child.style.Position = Fixed then child
                            else
                                let childWOpt =
                                    if child.style.Width.IsSome then None
                                    else
                                        match Map.tryFind "width" child.computed with
                                        | Some (CssParser.Length (_, "%") as wVal)
                                        | Some (CssParser.Calc _ as wVal) ->
                                            Units.resolveWithPercentageBase (Some finalContentW) { ctx with FontSize = child.style.FontSize } wVal
                                        | _ -> None
                                let resolvedW =
                                    match childWOpt with
                                    | Some rawW ->
                                        let cbPad = child.style.BoxModel.Padding.Left + child.style.BoxModel.Padding.Right + child.style.BoxModel.Border.Left.Width + child.style.BoxModel.Border.Right.Width
                                        let boxW =
                                            match child.style.BoxModel.BoxSizing with
                                            | ContentBox -> rawW + cbPad
                                            | BorderBox -> max cbPad rawW
                                        let minW = child.style.BoxModel.MinWidth |> Option.defaultValue 0.0
                                        let maxW = child.style.BoxModel.MaxWidth |> Option.defaultValue System.Double.MaxValue
                                        max minW (min maxW boxW)
                                    | None -> child.width
                                let newX =
                                    match Map.tryFind "margin-left" child.computed with
                                    | Some (CssParser.Length (mlPct, "%")) -> inset.Left + (finalContentW * mlPct / 100.0)
                                    | _ -> child.x
                                if resolvedW <> child.width || newX <> child.x then
                                    { child with width = resolvedW; x = newX }
                                else child)
                    else positionedBoxes
                else positionedBoxes

            let positionedBoxes =
                if nodeStopsPositionedCB && absRelayoutAt.Count > 0 then
                    let finalPosW =
                        if width < 50000.0 then Some (max 0.0 (width - borderH))
                        else positionedWidth
                    let finalPosH = Some (max 0.0 (height - borderV))
                    if finalPosW <> positionedWidth || finalPosH <> positionedHeight then
                        let updatedChildCtx = { childCtx with PositionedContainingSize = ValueSome (finalPosW, finalPosH) }
                        positionedBoxes |> List.map (fun child ->
                            if child.style.Position = Absolute then
                                match absRelayoutAt.TryGetValue child.nodeId with
                                | true, fn ->
                                    let relaid, writes = fn updatedChildCtx cache
                                    cache <- writes
                                    { relaid with x = child.x; y = child.y }
                                | _ -> child
                            else child)
                    else positionedBoxes
                else positionedBoxes

            // Restore container stack after laying out children
            if isContainer then
                containerStack <- savedContainerStack

            // Carry any margin transferred out by parent/child collapse on the outer box, so the
            // parent positions this block by the collapsed margin (no-op when unchanged).
            let outerStyle =
                if outerMarginTop = style.BoxModel.Margin.Top && outerMarginBottom = style.BoxModel.Margin.Bottom then cascadedStyle
                else { cascadedStyle with BoxModel = { style.BoxModel with Margin = { style.BoxModel.Margin with Top = outerMarginTop; Bottom = outerMarginBottom } } }
            let hiddenSvgChildren =
                allChildBoxes
                |> List.filter (fun c -> c.style.Display = DisplayNone && not c.children.IsEmpty)
            let finalChildren =
                if hiddenSvgChildren.IsEmpty then positionedBoxes
                else
                    let missing =
                        hiddenSvgChildren
                        |> List.filter (fun h -> not (positionedBoxes |> List.exists (fun p -> p.nodeId = h.nodeId)))
                    if missing.IsEmpty then positionedBoxes
                    else positionedBoxes @ missing
            let box = {
                nodeId = node.id; tag = tag; text = None; attrs = attrs
                computed = computedMap
                style = outerStyle; x = 0.0; y = 0.0; width = width; height = height
                children = finalChildren; recomputed = true
                textPaint = NoText
            }
            // Cache stores with recomputed=false (for future cache hits)
            let nodeUsesPosCB = ownUsesPositionedCB || (not nodeStopsPositionedCB && subtreeUsesPositionedCB)
            subtreeUsesPositionedCB <- nodeUsesPosCB
            let entry = cacheEntry box computedMap parentComputed curParentInherited nodeReadsNonInherited ownStylesheet availWidth assignedHeight blockifyAsFlexGridItem assignedWidthReference ctx nodeUsesPosCB
            (box, storeCacheEntryCore keepCleanForStore true node.id entry cache)

and private hasDirtySlotInShadow (n: DomNode) =
    let isSlot (c: DomNode) =
        c.namespaceKind = Dom.HTML && (match c.kind with ElementNode ("slot", _, _, _) -> true | _ -> false)
    let ownDirty = n.dirty && isSlot n
    let spliced =
        match n.beforeSplice with
        | Some old -> List.exists isSlot old || List.exists isSlot n.children
        | None -> false
    ownDirty || spliced || (n.subtreeDirty && (n.children |> List.exists hasDirtySlotInShadow))

/// Selectors make an element's style depend on other nodes than itself and its ancestors. For each
/// changed node N, mark dirty (so they and their subtrees are restyled) the elements whose matching
/// can change:
/// - with + or ~ selectors (`siblings`), the elements after N in its parent;
/// - with :has() (`hasAnchors`: Some anchor keys; inside, None means any element), N, its ancestors,
///   and the elements before one of those in its parent (:has(+ / ~ ...)), when their key fits an
///   anchor of a :has().
/// Selectors read the DOM, not styles, so marking once, from the changed nodes, is enough.
and private markSelectorDependentsOfChanges (stats: LayoutStats) (stylesheet: StyleSheet) (siblings: Cascade.SiblingDependency list) (hasAnchors: Cascade.HasAnchor list option option) (root: DomNode) =
    let anchors = hasAnchors |> Option.defaultValue (Some [])
    let features = Cascade.stylesheetSelectorFeatures stylesheet
    let dirtyMayAffectSelectors (n: DomNode) =
        n.beforeSplice.IsSome
        || (n.dirtyFlags &&& MutableDom.DirtyFull) <> 0
        || ((n.dirtyFlags &&& MutableDom.DirtyDefined) <> 0 && features.UsesDefined)
        || ((n.dirtyFlags &&& MutableDom.DirtyInlineStyle) <> 0 && features.UsesStyleAttr)
        || ((n.dirtyFlags &&& MutableDom.DirtyAttr) <> 0 && (n.dirtyAttrs |> List.exists features.Attributes.Contains))
    let dirtyMayAffectSiblingSource (n: DomNode) (dep: Cascade.SiblingDependency) =
        (n.dirtyFlags &&& MutableDom.DirtyFull) <> 0
        || ((n.dirtyFlags &&& MutableDom.DirtyHas) <> 0 && dep.SourceUsesState)
        || ((n.dirtyFlags &&& MutableDom.DirtySiblingChain) <> 0 && dep.SourceChained)
        || ((n.dirtyFlags &&& MutableDom.DirtyDefined) <> 0 && dep.SourceUsesDefined)
        || ((n.dirtyFlags &&& MutableDom.DirtyInlineStyle) <> 0 && (dep.SourceAttrs |> List.contains "style"))
        || ((n.dirtyFlags &&& MutableDom.DirtyAttr) <> 0 && (n.dirtyAttrs |> List.exists (fun a -> dep.SourceAttrs |> List.contains a)))
    let keyFits (key: Cascade.HasAnchorKey) (n: DomNode) =
        match n.kind with
        | ElementNode (tag, attrs, _, _) ->
            match key with
            | Cascade.AnchorTag t -> System.String.Equals(t, tag, System.StringComparison.OrdinalIgnoreCase)
            | Cascade.AnchorId id -> attrs.TryFind "id" = Some id
            | Cascade.AnchorClass cls ->
                match attrs.TryFind "class" with
                | Some classes -> classes.Split([| ' '; '\t'; '\r'; '\n'; '\u000C' |], System.StringSplitOptions.RemoveEmptyEntries) |> Array.contains cls
                | None -> false
            | Cascade.AnchorAttr attr ->
                attrs |> Map.exists (fun k _ -> System.String.Equals(k, attr, System.StringComparison.OrdinalIgnoreCase))
            | Cascade.AnchorUniversal -> true
        | _ -> false
    // Snapshot the changes before marking dependents. For each affected parent
    // the union for +/~ is a suffix; for sibling-relative :has it is a prefix.
    let path = System.Collections.Generic.HashSet<int>()
    let parents = System.Collections.Generic.Dictionary<int, DomNode>()
    let changedTags = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
    let changedIds = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
    let changedClasses = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
    let changedAttrs = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
    if hasAnchors.IsSome then
        for t in root.hooks.splicedTags do changedTags.Add t |> ignore
        for id in root.hooks.splicedIds do changedIds.Add id |> ignore
        for cls in root.hooks.splicedClasses do changedClasses.Add cls |> ignore
        for attr in root.hooks.splicedAttrs do changedAttrs.Add attr |> ignore
    let addClassTokens (classes: string) =
        if not (System.String.IsNullOrEmpty classes) then
            let mutable i = 0
            let len = classes.Length
            while i < len do
                while i < len && (let c = classes.[i] in c = ' ' || c = '\t' || c = '\r' || c = '\n' || c = '\u000C') do
                    i <- i + 1
                let start = i
                while i < len && (let c = classes.[i] in c <> ' ' && c <> '\t' && c <> '\r' && c <> '\n' && c <> '\u000C') do
                    i <- i + 1
                if i > start then
                    changedClasses.Add(classes.Substring(start, i - start)) |> ignore
    let addNodeKeys (n: DomNode) =
        match n.kind with
        | ElementNode (tag, attrs, _, _) when MutableDom.nodeKind n = 1 ->
            changedTags.Add(tag.ToLowerInvariant()) |> ignore
            for KeyValue(k, v) in attrs do
                changedAttrs.Add(k.ToLowerInvariant()) |> ignore
                if k.Equals("id", System.StringComparison.OrdinalIgnoreCase) then
                    changedIds.Add v |> ignore
                elif k.Equals("class", System.StringComparison.OrdinalIgnoreCase) then
                    addClassTokens v
        | _ -> ()
    let innerKeyChanged = function
        | Cascade.AnchorTag t -> changedTags.Contains t
        | Cascade.AnchorId id -> changedIds.Contains id
        | Cascade.AnchorClass cls -> changedClasses.Contains cls
        | Cascade.AnchorAttr attr -> changedAttrs.Contains attr
        | Cascade.AnchorUniversal -> true
    let rec collect (n: DomNode) =
        if n.dirty && dirtyMayAffectSelectors n then
            if n.beforeSplice.IsNone && not siblings.IsEmpty && not (obj.ReferenceEquals(n, root)) then
                match n.parent with Some p -> parents.[p.id] <- p | None -> ()
            if hasAnchors.IsSome then
                if n.beforeSplice.IsNone then addNodeKeys n
                else parents.[n.id] <- n
                let mutable current = Some n
                while current.IsSome do
                    let c = current.Value
                    if path.Add c.id then
                        if not (obj.ReferenceEquals(c, root)) then
                            match c.parent with Some p -> parents.[p.id] <- p | None -> ()
                            current <- c.parent
                        else current <- None
                    else current <- None
        if n.subtreeDirty || n.dirty then
            for c in n.children do collect c
    collect root
    let ancestorFits (key: Cascade.HasAnchorKey) (n: DomNode) =
        let mutable cur = if obj.ReferenceEquals(n, root) then None else n.parent
        let mutable found = false
        while cur.IsSome && not found do
            let anc = cur.Value
            if keyFits key anc then
                found <- true
            if obj.ReferenceEquals(anc, root) then cur <- None
            else cur <- anc.parent
        found
    let fitsAnchorScope (siblingOnly: bool) (n: DomNode) =
        match n.kind, anchors with
        | ElementNode _, None -> 2
        | ElementNode _, Some list ->
            let mutable elemOpt : Dom.Element option = None
            let getElem () =
                match elemOpt with
                | Some e -> e
                | None ->
                    let e = toCascadeElement false n
                    elemOpt <- Some e
                    e
            let mutable scope = 0
            for a in list do
                if scope < 2
                   && (not siblingOnly || a.SiblingRelative)
                   && keyFits a.Key n
                   && (match a.InnerKeys with
                       | None -> true
                       | Some keys -> keys |> List.exists innerKeyChanged)
                   && (match a.ParentKey with
                       | None -> true
                       | Some parentKey ->
                           not (obj.ReferenceEquals(n, root)) &&
                           (n.parent |> Option.exists (fun p -> keyFits parentKey p)))
                   && (match a.AncestorKey with
                       | None -> true
                       | Some ancKey -> ancestorFits ancKey n)
                   && Cascade.mayMatchAnchorElement (getElem ()) a.AnchorSelector then
                    scope <- if a.InvalidatesDescendants then 2 else max scope 1
            scope
        | _ -> 0
    let markDependent n reason flags =
        MutableDom.markDirtyWith flags n
        match stats.traceDependent with Some trace -> trace n reason | None -> ()
    let markAnchor (siblingOnly: bool) n =
        if not n.dirty || n.beforeSplice.IsSome then
            match fitsAnchorScope siblingOnly n with
            | 2 -> markDependent n ":has" (MutableDom.DirtyFull ||| MutableDom.DirtyHas)
            | 1 -> markDependent n ":has" (MutableDom.DirtySelfOnly ||| MutableDom.DirtyHas)
            | _ -> ()
    if path.Contains root.id then markAnchor false root
    let sourceTagMatches (sourceTag: string option) (n: DomNode) =
        match sourceTag, n.kind with
        | None, _ -> true
        | Some t, ElementNode (tag, _, _, _) -> System.String.Equals(t, tag, System.StringComparison.OrdinalIgnoreCase)
        | _ -> false
    for KeyValue(_, p) in parents do
        let applicable =
            if siblings.IsEmpty then [||] else
            let parent = toCascadeElement false p
            siblings |> List.filter (fun dep -> Cascade.matches parent None None None dep.Parent) |> Array.ofList
        let oldIds =
            match p.beforeSplice with
            | Some old ->
                let ids = System.Collections.Generic.HashSet<int>()
                for o in old do
                    match o.kind with
                    | ElementNode _ when MutableDom.nodeKind o = 1 -> ids.Add o.id |> ignore
                    | _ -> ()
                Some ids
            | None -> None
        let mutable last = -1
        // A removal can leave no dirty child at the old sibling boundary.
        let spliced = p.beforeSplice.IsSome
        if hasAnchors.IsSome then
            if path.Contains p.id then markAnchor false p
            for c in p.children do
                if path.Contains c.id then last <- c.id
        let generalActive = Array.create applicable.Length false
        let adjacentActive = Array.create applicable.Length false
        for c in p.children do
            if last = c.id then last <- -1
            if hasAnchors.IsSome && (spliced || last >= 0 || path.Contains c.id) then
                markAnchor (not (path.Contains c.id)) c
            match c.kind with
            | ElementNode _ when MutableDom.nodeKind c = 1 ->
                let mutable elemOpt : Dom.Element option = None
                let getElem () =
                    match elemOpt with
                    | Some e -> e
                    | None ->
                        let e = toCascadeElement false c
                        elemOpt <- Some e
                        e
                if (not c.dirty || c.beforeSplice.IsSome || (c.dirtyFlags &&& MutableDom.DirtyFull) = 0) && applicable.Length > 0 then
                    let elem = getElem ()
                    let mutable triggered = false
                    let mutable needsFull = false
                    let mutable needsChain = false
                    let mutable i = 0
                    while i < applicable.Length && not (needsFull && needsChain) do
                        let dep = applicable.[i]
                        if (if dep.Adjacent then adjacentActive.[i] else generalActive.[i]) &&
                           Cascade.matches elem None None None dep.Target then
                            triggered <- true
                            if dep.InvalidatesDescendants then needsFull <- true
                            if dep.ChainsToSibling then needsChain <- true
                        i <- i + 1
                    if triggered then
                        let baseFlags = if needsFull then MutableDom.DirtyFull else MutableDom.DirtySelfOnly
                        let flags = if needsChain then baseFlags ||| MutableDom.DirtySiblingChain else baseFlags
                        if not c.dirty || c.beforeSplice.IsSome || (flags &&& ~~~c.dirtyFlags) <> 0 then
                            markDependent c "sibling" flags
                for i = 0 to adjacentActive.Length - 1 do adjacentActive.[i] <- false
                // Newly affected elements can in turn be the source of a chained
                // sibling relation. A pure child splice (beforeSplice.IsSome) whose
                // :empty/:focus-within/:has state did not flip cannot affect siblings.
                if c.dirty && c.beforeSplice.IsNone && applicable.Length > 0 then
                    let isBrandNew = match oldIds with Some ids -> not (ids.Contains c.id) | None -> false
                    for i = 0 to applicable.Length - 1 do
                        let dep = applicable.[i]
                        let triggers =
                            if isBrandNew then Cascade.mayMatchAnchorElement (getElem ()) dep.Source
                            else sourceTagMatches dep.SourceTag c && dirtyMayAffectSiblingSource c dep
                        if triggers then
                            if dep.Adjacent then adjacentActive.[i] <- true
                            else generalActive.[i] <- true
            | _ -> ()

/// Lay out `node`, marking a changed subtree for the calls below it.
and private layoutIncrementalWithBidi canonical projection
    (node: DomNode)
    (assignedWidthReference: float option)
    (availWidth: float)
    (assignedHeight: float voption)
    (parentComputed: Map<string, Value>)
    (stylesheet: StyleSheet)
    (ctx: Units.Context)
    (cache: LayoutCache)
    (stats: LayoutStats)
    (siblingCtx: Cascade.SiblingContext option)
    (indexed: Cascade.IndexedStylesheet option)
    (styleCache: Cascade.StyleCache option)
    (ancestors: Dom.Element list)
    (precedingSiblings: Dom.Element list)
    (followingSiblings: Dom.Element list)
    (ancestorSibCtxs: Cascade.AncestorSiblings list)
    (ancestorBloomLo: int64)
    (ancestorBloomHi: int64)
    (blockifyAsFlexGridItem: bool)
    (bidiOverrideContext: (bool * string option) option) : MLayoutBox * LayoutCache =
    let outer = styleInvalidated
    let hadShadowStyles = match node.shadowRoot with Some sr -> sr.shadowStyles.IsSome | None -> false
    let lightNodeInvalidates =
        if not node.dirty then false
        elif not canonical then true
        elif node.beforeSplice.IsSome then false
        elif (node.dirtyFlags &&& MutableDom.DirtyFull) <> 0 then true
        else
            let features = Cascade.stylesheetSelectorFeatures stylesheet
            let definedInvalidates () =
                node.hooks.hostContextUsesDefined
                || (features.DescendantUsesDefined
                    && (match features.DescendantDefinedSelectors with
                        | Some sels ->
                            let cascadeElem = toCascadeElement false node
                            sels |> List.exists (Cascade.mayMatchAnchorElement cascadeElem)
                        | None -> true))
            let styleAttrInvalidates () =
                node.hooks.hostContextUsesStyle
                || (features.DescendantUsesStyleAttr
                    && (match features.DescendantStyleSelectors with
                        | Some sels ->
                            let cascadeElem = toCascadeElement false node
                            sels |> List.exists (Cascade.mayMatchAnchorElement cascadeElem)
                        | None -> true))
            ((node.dirtyFlags &&& MutableDom.DirtyDefined) <> 0 && definedInvalidates ())
            || ((node.dirtyFlags &&& MutableDom.DirtyInlineStyle) <> 0 && styleAttrInvalidates ())
            || ((node.dirtyFlags &&& MutableDom.DirtyAttr) <> 0 && (node.dirtyAttrs |> List.exists (fun a -> features.DescendantAttributes.Contains a || node.hooks.hostContextAttrs.Contains a)))
    let shadowOnlyInvalidates =
        match node.shadowRoot with
        | None -> false
        | Some sr ->
            if sr.shadowStyles.IsNone || hasDirtySlotInShadow sr then true
            elif not node.dirty then false
            elif not canonical then true
            elif (node.dirtyFlags &&& MutableDom.DirtyShadowAttach) <> 0 then true
            elif node.beforeSplice.IsSome then false
            else
                let sf = (shadowSheetOf sr).Features
                ((node.dirtyFlags &&& MutableDom.DirtyDefined) <> 0 && sf.UsesDefined)
                || ((node.dirtyFlags &&& MutableDom.DirtyInlineStyle) <> 0 && sf.UsesStyleAttr)
                || ((node.dirtyFlags &&& MutableDom.DirtyAttr) <> 0 && (node.dirtyAttrs |> List.exists sf.Attributes.Contains))
    let lightSubtreeInvalidated = outer || lightNodeInvalidates
    let nextStyleInvalidated = lightSubtreeInvalidated || shadowOnlyInvalidates
    let slottedMayChange =
        match node.shadowRoot with
        | Some sr when shadowOnlyInvalidates && not lightSubtreeInvalidated ->
            if not hadShadowStyles && (node.dirtyFlags &&& MutableDom.DirtyShadowAttach) = 0 then true
            else not (shadowSheetOf sr).Slotted.IsEmpty
        | _ -> false
    if nextStyleInvalidated then
        styleInvalidated <- true
    let savedPosCb = subtreeUsesPositionedCB
    subtreeUsesPositionedCB <- false
    try
        let canMemoFinal =
            flexMeasureDepth > 0 && bidiOverrideContext.IsNone
            && parentGridColumns.IsNone && parentGridRows.IsNone && animStyleOverrides.IsEmpty
            && not slottedSelfInvalidated
        let computedBefore = stats.layoutsComputed
        let unsafeBefore = selectiveImageUnsafe
        let deltaStart = flexDeltaLog.Count
        let (box, outCache) =
            layoutNodeInContext canonical projection
                node assignedWidthReference availWidth assignedHeight parentComputed stylesheet ctx cache stats siblingCtx indexed styleCache
                ancestors precedingSiblings followingSiblings ancestorSibCtxs ancestorBloomLo ancestorBloomHi blockifyAsFlexGridItem bidiOverrideContext lightSubtreeInvalidated slottedMayChange
        let nodeUsesPosCB = subtreeUsesPositionedCB
        match stats.selectors with
        | Some memo when canMemoFinal && stats.layoutsComputed > computedBefore
                         && box.style.Display <> Contents ->
            let unsafeReason =
                if not unsafeBefore && selectiveImageUnsafe then Some selectiveImageUnsafeReason
                else None
            let deltaCount = flexDeltaLog.Count - deltaStart
            let cacheDelta =
                if deltaCount <= 0 then DeltaEmpty
                elif deltaCount = 1 then flexDeltaLog.[deltaStart]
                else
                    nextFlexDeltaGroupId <- nextFlexDeltaGroupId + 1
                    let arr = Array.init deltaCount (fun i -> flexDeltaLog.[deltaStart + i])
                    DeltaGroup (nextFlexDeltaGroupId, arr)
            let entry : FlexFinalEntry = {
                Box = box
                AvailableWidth = availWidth
                AssignedWidthReference = assignedWidthReference
                AssignedHeight = assignedHeight
                BlockifiedAsItem = blockifyAsFlexGridItem
                StyleInvalidated = styleInvalidated
                Context = ctx
                Parent = parentComputed
                Sheet = stylesheet
                Containers = containerStack
                FontGeneration = Fonts.generation ()
                UsesPositionedCB = nodeUsesPosCB
                UnsafeReason = unsafeReason
                CacheDelta = cacheDelta
                Session = memo.Session
                Canonical = canonical
            }
            if memo.FlexFinalMemo.Count >= 8192 && not (memo.FlexFinalMemo.ContainsKey node.id) then
                memo.FlexFinalMemo.Clear()
            let existing =
                match memo.FlexFinalMemo.TryGetValue node.id with
                | true, l ->
                    if node.dirty || node.subtreeDirty || styleInvalidated then
                        l |> List.filter (fun e -> e.Session = memo.Session)
                    else l
                | _ -> []
            memo.FlexFinalMemo.[node.id] <- entry :: (List.truncate 3 existing)
        | Some memo when flexMeasureDepth > 0 && (node.dirty || node.subtreeDirty || styleInvalidated) ->
            memo.FlexFinalMemo.Remove node.id |> ignore
        | _ -> ()
        (box, outCache)
    finally
        styleInvalidated <- outer
        subtreeUsesPositionedCB <- savedPosCb || subtreeUsesPositionedCB

/// A child-list edit changes layout, but is not an attribute/state edit on the
/// parent. Compare pre-batch and current sibling inputs before consulting caches.
let private prepareSplices root stylesheet (siblings: Cascade.SiblingDependency list) =
    let focused (n: DomNode) = n.interactiveState.IsFocused || n.focusedDescendants <> 0
    let significant (n: DomNode) =
        match n.kind with
        | CommentNode _ -> false
        | TextNode s -> not (System.String.IsNullOrWhiteSpace s)
        | _ -> true
    let positions nodes visit =
        let tag (n: DomNode) =
            match n.kind with ElementNode(t,_,_,_) -> t | TextNode _ -> "#text" | CommentNode _ -> "#comment"
        let counts = nodes |> List.countBy tag |> Map.ofList
        let total = nodes |> List.sumBy (fun n -> match n.kind with ElementNode _ -> 1 | _ -> 0)
        let rawCount = List.length nodes
        let mutable types = Map.empty
        let mutable ei = 0
        nodes |> List.iteri (fun i n ->
            let t = tag n
            let ti = types |> Map.tryFind t |> Option.defaultValue 0
            types <- Map.add t (ti + 1) types
            let index = match n.kind with ElementNode _ -> ei | _ -> i
            let count = match n.kind with ElementNode _ -> total | _ -> rawCount
            visit n { Cascade.Index = index; Cascade.TotalSiblings = count; Cascade.TypeIndex = ti; Cascade.TypeCount = counts.[t]; Cascade.TagName = t }
            match n.kind with ElementNode _ -> ei <- ei + 1 | _ -> ())
    let isElementChild (n: DomNode) =
        match n.kind with
        | ElementNode _ -> MutableDom.nodeKind n = 1
        | _ -> false
    let rec sameNodeIdList (xs: DomNode list) (ys: DomNode list) =
        match xs, ys with
        | [], [] -> true
        | x :: xr, y :: yr -> x.id = y.id && sameNodeIdList xr yr
        | _ -> false
    let rec walk (n: DomNode) =
        match n.beforeSplice with
        | Some old when n.dirtyFlags = MutableDom.DirtySplice && sameNodeIdList old n.children ->
            n.beforeSplice <- None
            n.dirty <- false
            n.dirtyFlags <- 0
        | Some old ->
            let current = n.children
            if (old |> List.exists significant) <> (current |> List.exists significant) ||
               (match n.kind with ElementNode("picture",_,_,_) -> true | _ -> false) then
                MutableDom.markDirty n
            let oldElems = old |> List.filter isElementChild |> Array.ofList
            let currentElems = current |> List.filter isElementChild |> Array.ofList
            let mutable elemsSame = oldElems.Length = currentElems.Length
            let mutable k = 0
            while elemsSame && k < oldElems.Length do
                if oldElems.[k].id <> currentElems.[k].id then elemsSame <- false
                k <- k + 1
            if not elemsSame then
                let applicable =
                    if siblings.IsEmpty then [||]
                    else
                        let parentElem = toCascadeElement false n
                        siblings |> List.filter (fun dep -> Cascade.matches parentElem None None None dep.Parent) |> Array.ofList
                if applicable.Length > 0 then
                    let oldIdSet = System.Collections.Generic.HashSet<int>()
                    for o in oldElems do oldIdSet.Add o.id |> ignore
                    let mutable oldIdx = 0
                    let mutable removedBefore = false
                    let mutable justChangedAdjacent = false
                    let generalActive = Array.create applicable.Length false
                    for c in currentElems do
                        if not (oldIdSet.Contains c.id) then
                            justChangedAdjacent <- true
                            let elem = toCascadeElement false c
                            for i = 0 to applicable.Length - 1 do
                                if not applicable.[i].Adjacent && not generalActive.[i] &&
                                   Cascade.mayMatchAnchorElement elem applicable.[i].Source then
                                    generalActive.[i] <- true
                        else
                            while oldIdx < oldElems.Length && oldElems.[oldIdx].id <> c.id do
                                removedBefore <- true
                                justChangedAdjacent <- true
                                oldIdx <- oldIdx + 1
                            if oldIdx < oldElems.Length && oldElems.[oldIdx].id = c.id then
                                oldIdx <- oldIdx + 1
                            else
                                removedBefore <- true
                                justChangedAdjacent <- true
                            if not c.dirty || c.beforeSplice.IsSome || (c.dirtyFlags &&& MutableDom.DirtyFull) = 0 then
                                let elem = toCascadeElement false c
                                let mutable triggered = false
                                let mutable needsFull = false
                                let mutable needsChain = false
                                let mutable i = 0
                                while i < applicable.Length && not (needsFull && needsChain) do
                                    let dep = applicable.[i]
                                    let active = if dep.Adjacent then justChangedAdjacent else (removedBefore || generalActive.[i])
                                    if active && Cascade.matches elem None None None dep.Target then
                                        triggered <- true
                                        if dep.InvalidatesDescendants then needsFull <- true
                                        if dep.ChainsToSibling then needsChain <- true
                                    i <- i + 1
                                if triggered then
                                    let baseFlags = if needsFull then MutableDom.DirtyFull else MutableDom.DirtySelfOnly
                                    let flags = if needsChain then baseFlags ||| MutableDom.DirtySiblingChain else baseFlags
                                    if not c.dirty || c.beforeSplice.IsSome || (flags &&& ~~~c.dirtyFlags) <> 0 then
                                        MutableDom.markDirtyWith flags c
                            justChangedAdjacent <- false
                let positional = Cascade.positionalSelectorsWithScope stylesheet
                if not positional.IsEmpty then
                    let oldElemList = List.ofArray oldElems
                    let currentElemList = List.ofArray currentElems
                    let previous = System.Collections.Generic.Dictionary<int, Cascade.SiblingContext>()
                    positions oldElemList (fun c pos -> previous.[c.id] <- pos)
                    positions currentElemList (fun c pos ->
                        if not c.dirty || c.beforeSplice.IsSome || (c.dirtyFlags &&& MutableDom.DirtyFull) = 0 then
                            match previous.TryGetValue c.id with
                            | true, prior when prior <> pos ->
                                let elem = toCascadeElement false c
                                let mutable flipped = false
                                let mutable needsFull = false
                                let mutable needsChain = false
                                for (s, inAncestor, inSibling) in positional do
                                    if not (needsFull && needsChain) &&
                                       Cascade.matches elem None (Some prior) None s <> Cascade.matches elem None (Some pos) None s then
                                        flipped <- true
                                        if inAncestor then needsFull <- true
                                        if inSibling then needsChain <- true
                                if flipped then
                                    let baseFlags = if needsFull then MutableDom.DirtyFull else MutableDom.DirtySelfOnly
                                    let flags = if needsChain then baseFlags ||| MutableDom.DirtySiblingChain else baseFlags
                                    if not c.dirty || c.beforeSplice.IsSome || (flags &&& ~~~c.dirtyFlags) <> 0 then
                                        MutableDom.markDirtyWith flags c
                            | _ -> ())
            // Moving focus into or out of a subtree may flip :focus-within on
            // its ancestors, even when an affected ancestor's computed map is unchanged.
            if (old |> List.exists (fun c -> not (c.parent |> Option.exists (fun p -> p.id = n.id)) && focused c)) ||
               (current |> List.exists (fun c -> c.dirty && focused c)) then
                let mutable p = Some n
                while p.IsSome do
                    let ancestor = p.Value
                    MutableDom.markDirty ancestor
                    p <- ancestor.parent
        | None -> ()
        if n.subtreeDirty then
            for c in n.children do
                if c.subtreeDirty then walk c
    walk root

let rec private prepareShadowChanges (n: DomNode) (stats: LayoutStats) =
    if n.dirty || n.subtreeDirty then
        match n.shadowRoot with
        | Some sr when sr.shadowStyles.IsSome && (sr.dirty || sr.subtreeDirty) ->
            let shadow = shadowSheetOf sr
            let siblings = Cascade.stylesheetSiblingDependencies shadow.Sheet
            let usesHas = Cascade.stylesheetUsesHas shadow.Sheet
            prepareSplices sr shadow.Sheet siblings
            if usesHas || not siblings.IsEmpty then
                markSelectorDependentsOfChanges stats shadow.Sheet siblings (if usesHas then Some (Cascade.stylesheetHasAnchors shadow.Sheet) else None) sr
            prepareShadowChanges sr stats
        | _ -> ()
        for c in n.children do
            if c.dirty || c.subtreeDirty then prepareShadowChanges c stats

let private prepareLayoutChanges (node: DomNode) stylesheet (cache: LayoutCache) stats =
    if not cache.IsEmpty && (node.dirty || node.subtreeDirty) then
        let siblings = Cascade.stylesheetSiblingDependencies stylesheet
        let usesHas = Cascade.stylesheetUsesHas stylesheet
        prepareSplices node stylesheet siblings
        if usesHas || not siblings.IsEmpty then
            markSelectorDependentsOfChanges stats stylesheet siblings (if usesHas then Some (Cascade.stylesheetHasAnchors stylesheet) else None) node
        prepareShadowChanges node stats
    let awaiting = imagesAwaitingSize
    imagesAwaitingSize <- []
    for (image, url) in awaiting do
        match imageSizeOf url with
        | Some _ -> MutableDom.markDirty image
        | None -> imagesAwaitingSize <- (image, url) :: imagesAwaitingSize

let layoutIncremental
    (node: DomNode)
    (availWidth: float)
    (parentComputed: Map<string, Value>)
    (stylesheet: StyleSheet)
    (ctx: Units.Context)
    (cache: LayoutCache)
    (stats: LayoutStats)
    (siblingCtx: Cascade.SiblingContext option)
    (indexed: Cascade.IndexedStylesheet option)
    (styleCache: Cascade.StyleCache option)
    (ancestors: Dom.Element list)
    (precedingSiblings: Dom.Element list)
    (followingSiblings: Dom.Element list)
    (ancestorSibCtxs: Cascade.AncestorSiblings list) : MLayoutBox * LayoutCache =
    if siblingCtx.IsNone && ancestors.IsEmpty && precedingSiblings.IsEmpty && followingSiblings.IsEmpty && ancestorSibCtxs.IsEmpty then
        docUsesDisplayContents <- Cascade.stylesheetUsesDisplayContents stylesheet
    prepareLayoutChanges node stylesheet cache stats
    styleInvalidated <- false
    slottedSelfInvalidated <- false
    subtreeUsesPositionedCB <- false
    layoutPass <- layoutPass + 1
    let installedSelectors =
        if stats.selectors.IsNone then
            stats.selectors <- Some (layoutSelectors ())
            true
        else false
    let savedFlexDepth = flexMeasureDepth
    let savedDeltaLog = flexDeltaLog
    flexMeasureDepth <- 0
    flexDeltaLog <- ResizeArray()
    let mutable initialBloomLo = 0L
    let mutable initialBloomHi = 0L
    if not ancestors.IsEmpty then
        for a in ancestors do
            let lo, hi = Cascade.elementBloom a
            initialBloomLo <- initialBloomLo ||| lo
            initialBloomHi <- initialBloomHi ||| hi
    try
        layoutIncrementalWithBidi false (selectorProjection stylesheet)
            node None availWidth ValueNone parentComputed stylesheet ctx cache stats siblingCtx indexed styleCache
            ancestors precedingSiblings followingSiblings ancestorSibCtxs initialBloomLo initialBloomHi false None
    finally
        flexMeasureDepth <- savedFlexDepth
        flexDeltaLog <- savedDeltaLog
        if installedSelectors then stats.selectors <- None

let private rootMatchContextForMetrics =
    Some {
        Cascade.Ancestors = []
        Cascade.AncestorSiblingCtxs = []
        Cascade.PrecedingSiblings = []
        Cascade.FollowingSiblings = []
        Cascade.SiblingCtx = None
        Cascade.ChildCount = 0
        Cascade.IsRoot = true
        Cascade.HasFocusedDescendant = false
        Cascade.ShadowHost = None
        Cascade.AncestorBloom = ValueNone
    }

let private rootFontAndLineHeight
    (ctx: Units.Context)
    (stylesheet: StyleSheet)
    (indexed: Cascade.IndexedStylesheet option)
    memo (root: DomNode) : float * float =
    match root.kind with
    | MutableDom.ElementNode _ ->
        let deep = Cascade.stylesheetUsesHas stylesheet
        let elem =
            match memo with
            | Some selectors when deep -> projectDeep selectors root
            | _ -> toCascadeElement deep root
        let computed =
            match indexed with
            | Some idx -> Cascade.computeElementStyleIndexed ctx idx elem Map.empty None None rootMatchContextForMetrics []
            | None -> Cascade.computeElementStyle ctx stylesheet elem Map.empty None None rootMatchContextForMetrics
        let style = Cascade.valueToStyle ctx computed
        let rootFontSize = style.FontSize
        let rootLineHeight = rootFontSize * (style.LineHeight |> Option.defaultValue 1.15)
        (rootFontSize, rootLineHeight)
    | _ ->
        (ctx.RootFontSize, ctx.RootLineHeight)

/// Layout the entire tree from the root, including absolute/fixed positioning
let layoutRoot
    (root: DomNode)
    (viewportWidth: float)
    (viewportHeight: float)
    (stylesheet: StyleSheet)
    (ctx: Units.Context)
    (cache: LayoutCache)
    (stats: LayoutStats) : MLayoutBox * LayoutCache =

    // First pass: normal flow layout (no optimization)
    docUsesDisplayContents <- Cascade.stylesheetUsesDisplayContents stylesheet
    ImageSource.setViewport viewportWidth viewportHeight
    let metricsCtx = { ctx with ViewportWidth = viewportWidth; ViewportHeight = viewportHeight }
    let (rootFontSize, rootLineHeight) = rootFontAndLineHeight metricsCtx stylesheet None None root
    let rootCtx =
        { ctx with
            ViewportWidth = viewportWidth
            ViewportHeight = viewportHeight
            RootFontSize = rootFontSize
            RootLineHeight = rootLineHeight
            ContainingHeight = Some viewportHeight
            PositionedContainingSize = ValueSome (Some viewportWidth, Some viewportHeight) }
    let (layoutBox, newCache) = layoutIncremental root viewportWidth Map.empty stylesheet rootCtx cache stats None None None [] [] [] []

    // Second pass: position absolute/fixed elements
    let rootContainingBlock = ContainingBlock.viewport viewportWidth viewportHeight
    let finalBox = positionAbsoluteElements layoutBox rootContainingBlock 0.0 0.0 viewportWidth viewportHeight
    let finalBox = { finalBox with height = max finalBox.height viewportHeight }
    animStyleOverrides <- Map.empty
    MutableDom.clearFlags root
    root.hooks.splicedTags.Clear()
    root.hooks.splicedIds.Clear()
    root.hooks.splicedClasses.Clear()
    root.hooks.splicedAttrs.Clear()

    (finalBox, newCache)

/// Paired caches describe different widths of the same DOM. Expand changes once,
/// but keep their flags until both widths have consumed them.
type ViewportPass = Standalone | ScrollbarProbe | ScrollbarCommit

let finishViewportLayout (root: DomNode) =
    animStyleOverrides <- Map.empty
    MutableDom.clearFlags root
    root.hooks.splicedTags.Clear()
    root.hooks.splicedIds.Clear()
    root.hooks.splicedClasses.Clear()
    root.hooks.splicedAttrs.Clear()

/// Optimized layout with indexed stylesheet and style caching
/// Returns the indexed stylesheet and style cache for reuse in subsequent layouts
let layoutViewportPassWithStyleCache
    (existingStyleCache: Cascade.StyleCache option)
    pass
    (root: DomNode)
    (availableWidth: float)
    (viewportHeight: float)
    (stylesheet: StyleSheet)
    (ctx: Units.Context)
    (layoutCache: LayoutCache)
    (stats: LayoutStats) : MLayoutBox * LayoutCache * Cascade.IndexedStylesheet * Cascade.StyleCache =

    let traceProfile = envFlag "BROWSER_TRACE_LAYOUT_PROFILE"
    let sw = if traceProfile then Stopwatch.StartNew() else null
    let mutable lastMs = 0L
    let phase () =
        if traceProfile then
            let now = sw.ElapsedMilliseconds
            let delta = now - lastMs
            lastMs <- now
            delta
        else 0L

    selectiveImageUnsafe <- false
    selectiveImageUnsafeReason <- ""

    let installedSelectors =
        if stats.selectors.IsNone then
            stats.selectors <- Some (layoutSelectors ())
            true
        else false
    let savedFlexDepth = flexMeasureDepth
    let savedDeltaLog = flexDeltaLog
    flexMeasureDepth <- 0
    flexDeltaLog <- ResizeArray()
    try
        // Index the stylesheet for faster matching (can be reused across frames). Origin-aware:
        // The leading documentUaRuleCount rules are user-agent; the following
        // documentUserRuleCount rules are user origin.
        let indexed =
            Cascade.indexStylesheetWithOriginsReused
                stylesheet
                Cascade.documentUaRuleCount
                Cascade.documentUserRuleCount
        docUsesDisplayContents <- Cascade.stylesheetUsesDisplayContents stylesheet
        let indexMs = phase()
        let styleCache, reusedStyleCache = Cascade.prepareStyleCacheForPass existingStyleCache stats.styleWork
        if not reusedStyleCache then Cascade.resetInheritedBaseCache ()
        let cacheCreateMs = phase()

        // Resolve root metrics so `rem` and `rlh` use the root element's computed values.
        // CSS media queries and responsive resources use the viewport including
        // its scrollbar; only the initial containing block loses the gutter.
        ImageSource.setViewport ctx.ViewportWidth viewportHeight
        let rootFontSize, rootLineHeight =
            match stats.selectors with
            | Some memo ->
                match memo.RootMetrics with
                | Some metrics -> metrics
                | None ->
                    let metrics = rootFontAndLineHeight ctx stylesheet (Some indexed) (Some memo) root
                    memo.RootMetrics <- Some metrics
                    metrics
            | None -> rootFontAndLineHeight ctx stylesheet (Some indexed) None root
        // First pass: normal flow layout with indexed matching and style caching
        let rootCtx =
            { ctx with
                ViewportHeight = viewportHeight
                RootFontSize = rootFontSize
                RootLineHeight = rootLineHeight
                ContainingHeight = Some viewportHeight
                PositionedContainingSize = ValueSome (Some availableWidth, Some viewportHeight) }
        if pass <> ScrollbarCommit then prepareLayoutChanges root stylesheet layoutCache stats
        styleInvalidated <- false
        slottedSelfInvalidated <- false
        subtreeUsesPositionedCB <- false
        layoutPass <- layoutPass + 1
        let (layoutBox, newLayoutCache) =
            layoutIncrementalWithBidi true (selectorProjection stylesheet) root None availableWidth ValueNone Map.empty stylesheet rootCtx layoutCache stats None
                (Some indexed) (Some styleCache) [] [] [] [] 0L 0L false None
        let flowMs = phase()

        // Second pass: position absolute/fixed elements
        let rootContainingBlock = ContainingBlock.viewport availableWidth viewportHeight
        let finalBox = positionAbsoluteElements layoutBox rootContainingBlock 0.0 0.0 availableWidth viewportHeight
        let finalBox = { finalBox with height = max finalBox.height viewportHeight }
        let absMs = phase()
        if pass <> ScrollbarProbe then finishViewportLayout root

        if traceProfile then
            let hits, misses, count = Cascade.styleCacheStats styleCache
            eprintfn
                "[layout-profile] rootOptimized total=%dms index=%dms cacheCreate=%dms flow=%dms absolute=%dms nodes=%d cacheHits=%d styleMs=%d pseudoMs=%d shadowIndexMs=%d styleHits=%d styleMisses=%d styleCount=%d stylesheetRules=%d layoutCacheIn=%d layoutCacheOut=%d"
                sw.ElapsedMilliseconds
                indexMs
                cacheCreateMs
                flowMs
                absMs
                stats.layoutsComputed
                stats.cacheHits
                (ticksToMs stats.styleTicks)
                (ticksToMs stats.pseudoTicks)
                (ticksToMs stats.shadowIndexTicks)
                hits
                misses
                count
                stylesheet.Length
                layoutCache.Count
                newLayoutCache.Count

        (finalBox, newLayoutCache, indexed, styleCache)
    finally
        flexMeasureDepth <- savedFlexDepth
        flexDeltaLog <- savedDeltaLog
        if installedSelectors then stats.selectors <- None

let layoutViewportPass pass root availableWidth viewportHeight stylesheet ctx layoutCache stats =
    layoutViewportPassWithStyleCache None pass root availableWidth viewportHeight stylesheet ctx layoutCache stats

let layoutInViewport root availableWidth viewportHeight stylesheet ctx cache stats =
    layoutViewportPass Standalone root availableWidth viewportHeight stylesheet ctx cache stats

let layoutRootOptimized root viewportWidth viewportHeight stylesheet (ctx: Units.Context) layoutCache stats =
    layoutInViewport root viewportWidth viewportHeight stylesheet
        { ctx with ViewportWidth = viewportWidth; ViewportHeight = viewportHeight } layoutCache stats

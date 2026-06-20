module Browser.FcsHtmlLayoutBench

open Browser

let private htmlA =
    "<main id=\"app\" class=\"page\"><section class=\"card\"><div class=\"thumb\" style=\"width:64px;height:40px\"></div><div class=\"bar\"></div></section><section class=\"grid\"><div class=\"tile\"></div><div class=\"tile wide\"></div></section></main>"

let private htmlB =
    "<main id=\"app\" class=\"page compact\"><section class=\"card\"><div class=\"thumb\" style=\"width:48px;height:36px\"></div><div class=\"bar wide\"></div></section><section class=\"grid\"><div class=\"tile wide\"></div><div class=\"tile\"></div><div class=\"tile\"></div></section></main>"

let private cssFixture =
    "main{display:block;width:360px;padding:12px;margin:0;border:2px solid #224466}.compact{width:300px;padding:8px}.card{display:block;width:180px;margin:6px;padding:4px;border:1px solid #336699}.thumb{display:block;background:#cc8844;margin-bottom:3px}.bar{display:block;width:120px;height:18px;margin-left:5px;background:#44aa99}.bar.wide{width:160px}.grid{display:block;width:260px;margin:4px;padding:3px}.tile{display:block;width:70px;height:22px;margin:2px;border:1px solid #222}.tile.wide{width:110px}"

let private scaled value =
    int64 (value * 10.0)

let private scoreString (text: string) =
    let mutable score = int64 text.Length * 13L
    for c in text do
        score <- score + int64 (int c)
    score

let rec private scoreDom node =
    match node with
    | Dom.Text text ->
        101L + scoreString text * 3L
    | Dom.Comment text ->
        211L + scoreString text * 5L
    | Dom.Element (tag, _, attrs, children) ->
        307L
        + scoreString tag * 7L
        + int64 attrs.Length * 17L
        + scoreDomChildren 1 children

and private scoreDomChildren index nodes =
    match nodes with
    | [] -> 0L
    | node :: rest ->
        int64 index * 401L + scoreDom node + scoreDomChildren (index + 1) rest

let private scoreDomRoot node =
    match node with
    | Dom.Element (tag, ns, _attrs, _children) ->
        let nsScore =
            match ns with
            | Dom.HTML -> 3L
            | Dom.SVG -> 5L
            | Dom.MathML -> 7L
        307L + scoreString tag * 7L + nsScore
    | Dom.Text text ->
        101L + scoreString text * 3L
    | Dom.Comment text ->
        211L + scoreString text * 5L

let private scoreDomRootLengthOnly node =
    match node with
    | Dom.Element (tag, _, attrs, children) ->
        int64 tag.Length * 31L
        + int64 attrs.Length * 17L
        + int64 children.Length * 19L
    | Dom.Text text ->
        int64 text.Length
    | Dom.Comment text ->
        int64 text.Length

let private scoreDomRootCaseOnly node =
    match node with
    | Dom.Element _ -> 307L
    | Dom.Text _ -> 101L
    | Dom.Comment _ -> 211L

let private scoreDomRootTagLengthOnly node =
    match node with
    | Dom.Element (tag, _, _, _) ->
        int64 tag.Length * 31L
    | Dom.Text text ->
        int64 text.Length
    | Dom.Comment text ->
        int64 text.Length

let private scoreConstructedDomRootLengthOnly iteration =
    let attrs =
        if iteration % 2 = 0 then
            ["id", "app"; "class", "page"]
        else
            ["id", "app"]
    let children =
        if iteration % 3 = 0 then
            [Dom.Text "x"]
        else
            []
    Dom.Element("main", Dom.HTML, attrs, children)
    |> scoreDomRootLengthOnly

let private scoreDomRootListPresence node =
    match node with
    | Dom.Element (_, _, attrs, children) ->
        307L
        + (if attrs.IsEmpty then 0L else 17L)
        + (if children.IsEmpty then 0L else 19L)
    | Dom.Text _
    | Dom.Comment _ ->
        0L

let rec private countList values =
    match values with
    | [] -> 0
    | _ :: rest -> 1 + countList rest

let rec private scoreDomAttrLength node =
    match node with
    | Dom.Element (_, _, attrs, children) ->
        attrs.Length + scoreDomAttrLengthChildren children
    | Dom.Text _
    | Dom.Comment _ ->
        0

and private scoreDomAttrLengthChildren nodes =
    match nodes with
    | [] -> 0
    | node :: rest -> scoreDomAttrLength node + scoreDomAttrLengthChildren rest

let rec private scoreDomAttrCount node =
    match node with
    | Dom.Element (_, _, attrs, children) ->
        countList attrs + scoreDomAttrCountChildren children
    | Dom.Text _
    | Dom.Comment _ ->
        0

and private scoreDomAttrCountChildren nodes =
    match nodes with
    | [] -> 0
    | node :: rest -> scoreDomAttrCount node + scoreDomAttrCountChildren rest

let rec private scoreMutableDom (node: MutableDom.DomNode) =
    let kindScore =
        match node.kind with
        | MutableDom.TextNode text ->
            101L + scoreString text * 3L
        | MutableDom.CommentNode text ->
            211L + scoreString text * 5L
        | MutableDom.ElementNode (tag, attrs, styles, listeners) ->
            307L
            + scoreString tag * 7L
            + int64 attrs.Count * 17L
            + int64 styles.Count * 19L
            + int64 listeners.Length * 23L
    int64 node.id * 29L
    + kindScore
    + (if node.dirty then 31L else 0L)
    + (if node.subtreeDirty then 37L else 0L)
    + scoreMutableDomChildren 1 node.children

and private scoreMutableDomChildren index nodes =
    match nodes with
    | [] -> 0L
    | node :: rest ->
        int64 index * 503L + scoreMutableDom node + scoreMutableDomChildren (index + 1) rest

let private scoreMutableDomRootOnly (node: MutableDom.DomNode) =
    let kindScore =
        match node.kind with
        | MutableDom.TextNode text ->
            101L + int64 text.Length
        | MutableDom.CommentNode text ->
            211L + int64 text.Length
        | MutableDom.ElementNode (tag, attrs, styles, listeners) ->
            307L
            + int64 tag.Length * 7L
            + int64 attrs.Count * 11L
            + int64 styles.Count * 13L
            + int64 listeners.Length * 17L
    int64 node.id * 19L
    + kindScore
    + int64 node.children.Length * 23L
    + (if node.dirty then 29L else 0L)
    + (if node.subtreeDirty then 31L else 0L)

let rec private scoreMutableDomShape (node: MutableDom.DomNode) =
    let kindScore =
        match node.kind with
        | MutableDom.TextNode _ -> 101L
        | MutableDom.CommentNode _ -> 211L
        | MutableDom.ElementNode (_, attrs, styles, listeners) ->
            307L
            + int64 attrs.Count * 11L
            + int64 styles.Count * 13L
            + int64 listeners.Length * 17L
    int64 node.id * 19L
    + kindScore
    + int64 node.children.Length * 23L
    + (if node.dirty then 29L else 0L)
    + (if node.subtreeDirty then 31L else 0L)
    + scoreMutableDomShapeChildren 1 node.children

and private scoreMutableDomShapeChildren index nodes =
    match nodes with
    | [] -> 0L
    | node :: rest ->
        int64 index * 503L + scoreMutableDomShape node + scoreMutableDomShapeChildren (index + 1) rest

let rec private scoreMutableDomAttrs (node: MutableDom.DomNode) =
    let current =
        match node.kind with
        | MutableDom.ElementNode (_, attrs, _, _) ->
            int64 attrs.Count * 17L
            + (Map.tryFind "id" attrs |> Option.map scoreString |> Option.defaultValue 0L)
            + (Map.tryFind "class" attrs |> Option.map scoreString |> Option.defaultValue 0L)
            + (Map.tryFind "style" attrs |> Option.map scoreString |> Option.defaultValue 0L)
        | MutableDom.TextNode _
        | MutableDom.CommentNode _ ->
            0L
    current + scoreMutableDomAttrsChildren node.children

and private scoreMutableDomAttrsChildren nodes =
    match nodes with
    | [] -> 0L
    | node :: rest -> scoreMutableDomAttrs node + scoreMutableDomAttrsChildren rest

let rec private scoreMutableDomStyles (node: MutableDom.DomNode) =
    let current =
        match node.kind with
        | MutableDom.ElementNode (_, _, styles, _) ->
            int64 styles.Count * 19L
            + (Map.tryFind "width" styles |> Option.map scoreString |> Option.defaultValue 0L)
            + (Map.tryFind "height" styles |> Option.map scoreString |> Option.defaultValue 0L)
        | MutableDom.TextNode _
        | MutableDom.CommentNode _ ->
            0L
    current + scoreMutableDomStylesChildren node.children

and private scoreMutableDomStylesChildren nodes =
    match nodes with
    | [] -> 0L
    | node :: rest -> scoreMutableDomStyles node + scoreMutableDomStylesChildren rest

let rec private scoreBox (box: IncrementalLayout.MLayoutBox) =
    int64 box.nodeId * 17L
    + int64 box.tag.Length * 31L
    + scaled box.x * 3L
    + scaled box.y * 5L
    + scaled box.width * 7L
    + scaled box.height * 11L
    + (if box.recomputed then 13L else 0L)
    + scoreChildren 1 box.children

and private scoreChildren index boxes =
    match boxes with
    | [] -> 0L
    | child :: rest ->
        int64 index * 997L + scoreBox child + scoreChildren (index + 1) rest

let private scoreRootBoxShallow (box: IncrementalLayout.MLayoutBox) =
    int64 box.nodeId * 17L
    + int64 box.tag.Length * 31L
    + scaled box.x * 3L
    + scaled box.y * 5L
    + scaled box.width * 7L
    + scaled box.height * 11L
    + int64 box.children.Length * 41L
    + (if box.recomputed then 13L else 0L)

let private scoreRootBoxIdentity (box: IncrementalLayout.MLayoutBox) =
    int64 box.nodeId * 17L
    + int64 box.tag.Length * 31L
    + (if box.recomputed then 13L else 0L)

let private scoreRootBoxGeometry (box: IncrementalLayout.MLayoutBox) =
    scaled box.x * 3L
    + scaled box.y * 5L
    + scaled box.width * 7L
    + scaled box.height * 11L

let private scoreRootBoxChildrenAndStats (box: IncrementalLayout.MLayoutBox) (stats: IncrementalLayout.LayoutStats) =
    int64 box.children.Length * 41L
    + int64 stats.layoutsComputed * 101L
    + int64 stats.cacheHits * 103L

let private displayCode display =
    match display with
    | Style.Block -> 1L
    | Style.Inline -> 2L
    | Style.InlineBlock -> 3L
    | Style.Flex -> 4L
    | Style.InlineFlex -> 5L
    | Style.Grid -> 6L
    | Style.Table -> 7L
    | Style.TableRow -> 8L
    | Style.TableCell -> 9L
    | Style.DisplayNone -> 10L

let private scoreFloatOption value =
    match value with
    | Some v -> 100000L + scaled v
    | None -> 0L

let private shallowElementFromMutable (node: MutableDom.DomNode) =
    match node.kind with
    | MutableDom.TextNode text -> Dom.Text text
    | MutableDom.CommentNode text -> Dom.Comment text
    | MutableDom.ElementNode (tag, attrs, _, _) ->
        Dom.Element(tag, Dom.HTML, Map.toList attrs, [])

let private scoreRootCascadeStyleParts
    (root: MutableDom.DomNode)
    (stylesheet: CssParser.StyleSheet)
    (ctx: Units.Context) =
    let childCount = root.children.Length
    let matchCtx =
        Some {
            Cascade.Ancestors = []
            Cascade.PrecedingSiblings = []
            Cascade.SiblingCtx = None
            Cascade.ChildCount = childCount
            Cascade.IsRoot = true
            Cascade.HasFocusedDescendant = false
        }
    let indexed = Cascade.indexStylesheet stylesheet
    let style, _computed =
        Cascade.computeElementStyleIndexedCached
            ctx
            indexed
            (shallowElementFromMutable root)
            Map.empty
            (Some root.interactiveState)
            None
            matchCtx
            (Cascade.createStyleCache ())
            []
    let box = style.BoxModel
    let displayAndChildren =
        displayCode style.Display * 1000L + int64 childCount
    let widthAndHeight =
        scoreFloatOption style.Width * 1000L + scoreFloatOption style.Height
    let spacing =
        scaled box.Padding.Top * 3L
        + scaled box.Padding.Right * 5L
        + scaled box.Padding.Bottom * 7L
        + scaled box.Padding.Left * 11L
        + scaled box.Border.Top.Width * 13L
        + scaled box.Border.Right.Width * 17L
        + scaled box.Border.Bottom.Width * 19L
        + scaled box.Border.Left.Width * 23L
        + scaled box.Margin.Top * 29L
        + scaled box.Margin.Right * 31L
        + scaled box.Margin.Bottom * 37L
        + scaled box.Margin.Left * 41L
    displayAndChildren * 1000000000000L + widthAndHeight * 1000000L + spacing

let private runHtmlLayoutRootStyleParts html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let ctx : Units.Context =
        {
            RootFontSize = 16.0
            FontSize = 16.0
            ViewportWidth = viewportWidth
            ViewportHeight = viewportHeight
            ContainingWidth = Some viewportWidth
            ContainingHeight = Some viewportHeight
            ChRatio = 0.5
            ExRatio = 0.5
        }
    scoreRootCascadeStyleParts root stylesheet ctx

let private parsedDomForIteration iteration =
    let html = if iteration % 2 = 0 then htmlA else htmlB
    HtmlParser.parse html

let private mutableDomForIteration iteration =
    let parsed = parsedDomForIteration iteration
    let factory = MutableDom.createFactory ()
    MutableDom.fromDomNode factory parsed

let private scoreStylesheet iteration =
    let stylesheet = CssParser.parse cssFixture
    int64 stylesheet.Length * 101L + int64 (iteration % 7) * 17L

let private runHtmlLayout html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let (layoutBox, _layoutCache, _indexed, _styleCache) =
        IncrementalLayout.layoutRootOptimized
            root
            viewportWidth
            viewportHeight
            stylesheet
            ctx
            Map.empty
            stats
    scoreBox layoutBox
    + int64 stats.layoutsComputed * 101L
    + int64 stats.cacheHits * 103L

let private runHtmlLayoutShallow html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let (layoutBox, _layoutCache, _indexed, _styleCache) =
        IncrementalLayout.layoutRootOptimized
            root
            viewportWidth
            viewportHeight
            stylesheet
            ctx
            Map.empty
            stats
    scoreRootBoxShallow layoutBox
    + int64 stats.layoutsComputed * 101L
    + int64 stats.cacheHits * 103L

let private runHtmlLayoutShallowParts html viewportWidth viewportHeight =
    let parsed = HtmlParser.parse html
    let factory = MutableDom.createFactory ()
    let root = MutableDom.fromDomNode factory parsed
    let stylesheet = CssParser.parse cssFixture
    let ctx =
        {
            Units.Context.defaults with
                ViewportWidth = viewportWidth
                ViewportHeight = viewportHeight
                ContainingWidth = Some viewportWidth
                ContainingHeight = Some viewportHeight
        }
    let stats = IncrementalLayout.createStats ()
    let (layoutBox, _layoutCache, _indexed, _styleCache) =
        IncrementalLayout.layoutRootOptimized
            root
            viewportWidth
            viewportHeight
            stylesheet
            ctx
            Map.empty
            stats
    let identity = scoreRootBoxIdentity layoutBox
    let geometry = scoreRootBoxGeometry layoutBox
    let childrenAndStats = scoreRootBoxChildrenAndStats layoutBox stats
    identity * 1000000000000L + geometry * 1000000L + childrenAndStats

let private runBench iterations runOne =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + runOne i
        i <- i + 1
    checksum

let htmlLayoutDomBench (iterations: int) =
    runBench iterations (fun i -> parsedDomForIteration i |> scoreDom)

let htmlLayoutDomRootBench (iterations: int) =
    runBench iterations (fun i -> parsedDomForIteration i |> scoreDomRoot)

let htmlLayoutDomRootDirectBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + (parsedDomForIteration i |> scoreDomRoot)
        i <- i + 1
    checksum

let htmlLayoutDomRootLengthOnlyBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + (parsedDomForIteration i |> scoreDomRootLengthOnly)
        i <- i + 1
    checksum

let htmlLayoutDomRootCaseOnlyBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + (parsedDomForIteration i |> scoreDomRootCaseOnly)
        i <- i + 1
    checksum

let htmlLayoutDomParseDiscardBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        let _node = parsedDomForIteration i
        checksum <- checksum + 1L
        i <- i + 1
    checksum

let htmlLayoutDomRootTagLengthOnlyBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + (parsedDomForIteration i |> scoreDomRootTagLengthOnly)
        i <- i + 1
    checksum

let htmlLayoutDomConstructedRootLengthOnlyBench (iterations: int) =
    let mutable checksum = 0L
    let mutable i = 0
    while i < iterations do
        checksum <- checksum + scoreConstructedDomRootLengthOnly i
        i <- i + 1
    checksum

let htmlLayoutDomRootListPresenceBench (iterations: int) =
    runBench iterations (fun i -> parsedDomForIteration i |> scoreDomRootListPresence)

let htmlLayoutDomAttrLengthBench (iterations: int) =
    runBench iterations (fun i -> parsedDomForIteration i |> scoreDomAttrLength |> int64)

let htmlLayoutDomAttrCountBench (iterations: int) =
    runBench iterations (fun i -> parsedDomForIteration i |> scoreDomAttrCount |> int64)

let htmlLayoutMutableDomBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDom)

let htmlLayoutMutableDomRootOnlyBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomRootOnly)

let htmlLayoutMutableDomShapeBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomShape)

let htmlLayoutMutableDomAttrsBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomAttrs)

let htmlLayoutMutableDomStylesBench (iterations: int) =
    runBench iterations (fun i -> mutableDomForIteration i |> scoreMutableDomStyles)

let htmlLayoutCssBench (iterations: int) =
    runBench iterations scoreStylesheet

let htmlLayoutShallowBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutShallow html width 640.0)

let htmlLayoutShallowPartsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutShallowParts html width 640.0)

let htmlLayoutRootStylePartsBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayoutRootStyleParts html width 640.0)

let htmlLayoutBench (iterations: int) =
    runBench iterations (fun i ->
        let html = if i % 2 = 0 then htmlA else htmlB
        let width = if i % 3 = 0 then 420.0 else 360.0
        runHtmlLayout html width 640.0)
